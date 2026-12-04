# Pre-tip timer: dispatches a slate run 25 minutes before each of today's tip-offs (US Eastern day).
#
# GitHub's cron started runs 12 to 23 hours late from Nov 30 to Dec 2, 2026. The old timer then took the wrong half of the
# evening and died at its six-hour limit while asleep, so Nov 30 was never priced and Dec 1 and 2 were priced early. Now:
#   - every start covers all of today's remaining tip-offs, whatever time it actually begins
#   - before its time runs out it dispatches a fresh copy of itself (manual dispatches do not wait in the cron queue)
#   - a start that finds an older timer already running exits, so extra starts cost nothing
#   - a tip-off counts as covered only when a slate run created in its window is running or succeeded; a failed one is retried
#
# -DryRun replays a night on a pretend clock without sleeping or dispatching: ./cloud/timer.ps1 -DryRun -StartUtc 2026-12-02T16:20Z
param([int]$LifetimeMinutes = 330, [int]$LeadMinutes = 25, [string]$HandoffFrom = '', [switch]$DryRun, [string]$StartUtc = '', [int]$FailFirst = 0)
$ErrorActionPreference = 'Continue'
$script:offset = [TimeSpan]::Zero
if ($StartUtc) { $script:offset = [DateTimeOffset]::Parse($StartUtc, [Globalization.CultureInfo]::InvariantCulture).UtcDateTime - [DateTime]::UtcNow }
$script:fakeRuns = New-Object System.Collections.ArrayList
$script:fails = $FailFirst
$script:tipCache = @{}

function Get-Clock { [DateTime]::UtcNow + $script:offset }
function Write-Line([string]$text) { Write-Host ("{0:MM-dd HH:mm} UTC  {1}" -f (Get-Clock), $text) }
function Wait-Until([DateTime]$when) {
  $s = ($when - (Get-Clock)).TotalSeconds
  if ($s -le 0) { return }
  if ($DryRun) { $script:offset += [TimeSpan]::FromSeconds($s) } else { Start-Sleep -Seconds ([int][Math]::Ceiling($s)) }
}

# today's tip-offs that have not started; the last good answer is reused if ESPN does not respond
function Get-Tips([string]$ymd) {
  for ($i = 0; $i -lt 3; $i++) {
    try {
      $sb = Invoke-RestMethod "https://site.api.espn.com/apis/site/v2/sports/basketball/nba/scoreboard?dates=$ymd" -TimeoutSec 30
      # a replay looks at past nights, where every game is already final
      $tips = @($sb.events | Where-Object { $DryRun -or $_.status.type.state -eq 'pre' } | ForEach-Object { ([DateTime]$_.date).ToUniversalTime() } | Sort-Object -Unique)
      $script:tipCache[$ymd] = $tips
      return ,$tips   # the comma keeps an empty list (no games today) from becoming null (no answer)
    } catch { Write-Line "ESPN did not answer ($($_.Exception.Message))"; if (-not $DryRun) { Start-Sleep -Seconds 20 } }
  }
  if ($script:tipCache.ContainsKey($ymd)) { return ,$script:tipCache[$ymd] }
  return $null
}

# is a slate run created in this tip-off's window queued, running or successful?
function Test-Covered([DateTime]$at) {
  if ($DryRun) { return @($script:fakeRuns | Where-Object { $_.Created -ge $at.AddMinutes(-2) -and $_.Ok }).Count -gt 0 }
  $json = gh run list -w daily.yml -L 25 --json createdAt,displayTitle,status,conclusion
  if ($LASTEXITCODE -ne 0 -or -not $json) { return $false }
  $runs = $json | ConvertFrom-Json
  foreach ($r in $runs) {
    if ("$($r.displayTitle)" -notlike 'slate*') { continue }
    if (([DateTime]$r.createdAt).ToUniversalTime() -lt $at.AddMinutes(-2)) { continue }
    if ($r.status -ne 'completed' -or $r.conclusion -eq 'success') { return $true }
  }
  return $false
}

function Start-Slate([string]$date) {
  if ($DryRun) { $ok = $script:fails -le 0; if (-not $ok) { $script:fails-- }; [void]$script:fakeRuns.Add([pscustomobject]@{ Created = Get-Clock; Ok = $ok }); return $true }
  gh workflow run daily.yml --ref main -f task=slate -f date=$date | Out-Host
  return ($LASTEXITCODE -eq 0)
}

# An older timer that is really running does the work; the one that handed over to this run does not count. GitHub keeps
# showing a finished run as in progress for a few minutes, and extra starts finish within seconds, so a run only counts
# once it is 8 minutes old; younger ones are waited out. When in doubt this run stays: Test-Covered stops double pricing.
if (-not $DryRun -and $env:GITHUB_RUN_ID) {
  for ($i = 0; $i -lt 12; $i++) {
    $json = gh run list -w timer.yml -L 25 --status in_progress --json databaseId,createdAt
    if ($LASTEXITCODE -ne 0 -or -not $json) { break }
    $others = @(($json | ConvertFrom-Json) | Where-Object { [long]$_.databaseId -lt [long]$env:GITHUB_RUN_ID -and "$($_.databaseId)" -ne $HandoffFrom })
    if ($others.Count -eq 0) { break }
    $old = @($others | Where-Object { ([DateTime]::UtcNow - ([DateTime]$_.createdAt).ToUniversalTime()).TotalMinutes -ge 8 })
    if ($old.Count -gt 0) { Write-Line "Timer run $($old[0].databaseId) is already covering today. Nothing to do."; exit 0 }
    Write-Line "Waiting for timer run $($others[0].databaseId) to finish or settle"
    Start-Sleep -Seconds 45
  }
}

$deadline = (Get-Clock).AddMinutes($LifetimeMinutes)
$attempts = @{}
while ($true) {
  $now = Get-Clock
  $et = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTime]::SpecifyKind($now, 'Utc'), $(if ($env:OS -eq 'Windows_NT') { 'Eastern Standard Time' } else { 'America/New_York' }))
  $date = $et.ToString('yyyy-MM-dd')
  $tips = Get-Tips $et.ToString('yyyyMMdd')
  if ($null -eq $tips) {
    if ($now -lt $deadline) { Wait-Until $now.AddMinutes(5); continue }
    $left = @()   # no answer all run long: hand over below
  } else {
    $left = @($tips | Where-Object { $_ -gt $now })
    if ($left.Count -eq 0) { Write-Line "No tip-offs left on $date."; exit 0 }
  }

  $due = @($left | Where-Object { $_.AddMinutes(-$LeadMinutes) -le $now })
  $need = @($due | Where-Object { [int]$attempts[$_.Ticks] -lt 3 -and -not (Test-Covered $_.AddMinutes(-$LeadMinutes)) })
  if ($need.Count -gt 0) {
    foreach ($t in $need) { $attempts[$t.Ticks] = 1 + [int]$attempts[$t.Ticks] }
    $sent = Start-Slate $date
    Write-Line ("{0} slate run for the {1} UTC tip-off(s), try {2}" -f $(if ($sent) { 'Dispatched' } else { 'Could not dispatch' }), (($need | ForEach-Object { $_.ToString('HH:mm') }) -join ', '), $attempts[$need[0].Ticks])
    Wait-Until (Get-Clock).AddSeconds(60)
    continue
  }

  if ($now -ge $deadline) {
    Write-Line 'Time is nearly up: handing over to a fresh timer.'
    if ($DryRun) { $deadline = $now.AddMinutes($LifetimeMinutes); continue }
    for ($i = 0; $i -lt 3; $i++) {
      gh workflow run timer.yml --ref main -f handoff_from=$env:GITHUB_RUN_ID | Out-Host
      if ($LASTEXITCODE -eq 0) { exit 0 }
      Start-Sleep -Seconds 20
    }
    Write-Host '::error::Could not start the next timer'; exit 1
  }

  # sleep until the next window opens; look again every 90 seconds while a window is open, every 30 minutes otherwise
  $wake = $(if ($due.Count -gt 0) { $now.AddSeconds(90) } else { $now.AddMinutes(30) })
  foreach ($t in $left) { $at = $t.AddMinutes(-$LeadMinutes); if ($at -gt $now -and $at -lt $wake) { $wake = $at } }
  if ($deadline -lt $wake) { $wake = $deadline }
  Wait-Until $wake
}
