# Pre-tip timer: dispatches a slate run 25 minutes before each of today's tip-offs (US Eastern day).
#
# GitHub's cron started runs 12 to 23 hours late from Nov 30 to Dec 2, 2026. The old timer then took the wrong half of the
# evening and died at its six-hour limit while asleep, so Nov 30 was never priced and Dec 1 and 2 were priced early. Now:
#   - every start covers all of today's remaining tip-offs, whatever time it actually begins
#   - before its time runs out it dispatches a fresh copy of itself (manual dispatches do not wait in the cron queue) and keeps
#     working until that copy is really running: on Dec 7 a copy sat in GitHub's queue for good and the night went unpriced
#   - a start that finds an older timer already running exits, so extra starts cost nothing
#   - a tip-off counts as covered only when a slate run created in its window is running or succeeded; a failed one is retried
#   - after the last tip-off it starts the learning run a late scheduled one skipped (see Start-SkippedLearn)
#
# -DryRun replays a night on a pretend clock without sleeping or dispatching: ./cloud/timer.ps1 -DryRun -StartUtc 2026-12-02T16:20Z
# -LearnOnly runs only the skipped-learning check; with -DryRun and -FakePending <UTC time> it tests that check on a pretend note.
param([int]$LifetimeMinutes = 330, [int]$LeadMinutes = 25, [string]$HandoffFrom = '', [switch]$DryRun, [string]$StartUtc = '', [int]$FailFirst = 0,
      [switch]$LearnOnly, [string]$FakePending = '', [int]$StuckHandoffs = 0)   # -StuckHandoffs N: in a replay, the first N copies never start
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

# A scheduled learning run that starts late skips recalibrating while pre-tip runs are due, because recalibrating holds the run
# queue for hours, and leaves ledger/recal_pending.txt (cloud/daily.ps1). Once the night's last game has
# tipped nothing else needs the queue, so the timer starts a learning run, which recalibrates and removes the note.
# One try per skip: if any learning run was created after the skip, the next scheduled one is left to catch up.
function Start-SkippedLearn {
  if ($FakePending) { $note = $FakePending }
  else {
    git fetch -q --depth 1 origin main | Out-Host
    if ($LASTEXITCODE -ne 0) { Write-Line 'Could not fetch the repository: a skipped recalibration waits for the next learning run.'; return }
    git cat-file -e FETCH_HEAD:ledger/recal_pending.txt 2>$null
    if ($LASTEXITCODE -ne 0) { Write-Line 'No recalibration is waiting.'; return }
    $note = git show FETCH_HEAD:ledger/recal_pending.txt | Select-Object -First 1
  }
  try { $skipped = [DateTimeOffset]::Parse("$note".Trim().TrimStart([char]0xFEFF),[Globalization.CultureInfo]::InvariantCulture).UtcDateTime }
  catch { Write-Line "Could not read the skipped-recalibration note ($note)."; return }
  $busy = @()
  for ($i = 0; $i -lt 30; $i++) {
    $json = gh run list -w daily.yml -L 30 --json createdAt,displayTitle,status
    if ($LASTEXITCODE -ne 0 -or -not $json) { Write-Line 'Could not list the desk runs: a skipped recalibration waits for the next learning run.'; return }
    $runs = $json | ConvertFrom-Json
    $later = @($runs | Where-Object { "$($_.displayTitle)" -like 'learn*' -and ([DateTime]$_.createdAt).ToUniversalTime() -gt $skipped })
    if ($later.Count -gt 0) { Write-Line ("Recalibration skipped at {0:MM-dd HH:mm} UTC already has a learning run after it." -f $skipped); return }
    # a run waiting in the queue is cancelled when another is queued behind it, so start once the desk runs are idle
    $busy = @($runs | Where-Object { $_.status -ne 'completed' })
    if ($busy.Count -eq 0 -or $DryRun) { break }
    Write-Line 'Waiting for the desk run in progress to finish'
    Start-Sleep -Seconds 60
  }
  if ($DryRun) { Write-Line ("Would start a learning run for the recalibration skipped at {0:MM-dd HH:mm} UTC ({1} desk run(s) in progress)." -f $skipped, $busy.Count); return }
  gh workflow run daily.yml --ref main -f task=learn | Out-Host
  if ($LASTEXITCODE -eq 0) { Write-Line ("Started a learning run for the recalibration skipped at {0:MM-dd HH:mm} UTC." -f $skipped) }
  else { Write-Host '::warning::Could not start the skipped learning run; the next scheduled one catches up' }
}
if ($LearnOnly) { Start-SkippedLearn; exit 0 }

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

# has the copy this timer handed over to started (or already finished its work)?
function Test-NextRunning {
  if ($DryRun) { return $handoffs -gt $StuckHandoffs }
  $json = gh run list -w timer.yml -L 25 --json displayTitle,status,conclusion
  if ($LASTEXITCODE -ne 0 -or -not $json) { return $false }
  $runs = $json | ConvertFrom-Json
  return @($runs | Where-Object { "$($_.displayTitle)" -eq "timer (handed over from $env:GITHUB_RUN_ID)" -and ($_.status -eq 'in_progress' -or ($_.status -eq 'completed' -and $_.conclusion -eq 'success')) }).Count -gt 0
}

$handoffs = 0; $handedAt = $null   # copies started so far, and when the latest one was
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
    if ($left.Count -eq 0) { Write-Line "No tip-offs left on $date."; Start-SkippedLearn; exit 0 }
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

  # Time is nearly up: start a copy, but keep covering tip-offs until it is running. A copy that has not started after six
  # minutes is started again; the job itself is stopped 25 minutes after the deadline (timer.yml).
  if ($now -ge $deadline) {
    if ($handoffs -gt 0 -and (Test-NextRunning)) {
      Write-Line 'The next timer is running: handed over.'
      if ($DryRun) { $deadline = $now.AddMinutes($LifetimeMinutes); $handoffs = 0; $handedAt = $null; $StuckHandoffs = 0; continue }
      exit 0
    }
    if ($now -ge $deadline.AddMinutes(22)) { Write-Host '::error::No new timer started; the next scheduled start or desk run brings one back'; exit 1 }
    if ($null -eq $handedAt -or $now -ge $handedAt.AddMinutes(6)) {
      $sent = $true
      if (-not $DryRun) { gh workflow run timer.yml --ref main -f handoff_from=$env:GITHUB_RUN_ID | Out-Host; $sent = $LASTEXITCODE -eq 0 }
      if ($sent) { $handoffs++; $handedAt = $now; Write-Line "Time is nearly up: started a fresh timer (try $handoffs) and waiting for it to run." }
      else { Write-Line 'Could not start a fresh timer; trying again.' }
    }
    $wake = $now.AddSeconds(20)
    foreach ($t in $left) { $at = $t.AddMinutes(-$LeadMinutes); if ($at -gt $now -and $at -lt $wake) { $wake = $at } }
    Wait-Until $wake
    continue
  }

  # sleep until the next window opens; look again every 90 seconds while a window is open, every 30 minutes otherwise
  $wake = $(if ($due.Count -gt 0) { $now.AddSeconds(90) } else { $now.AddMinutes(30) })
  foreach ($t in $left) { $at = $t.AddMinutes(-$LeadMinutes); if ($at -gt $now -and $at -lt $wake) { $wake = $at } }
  if ($deadline -lt $wake) { $wake = $deadline }
  Wait-Until $wake
}
