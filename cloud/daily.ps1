# Cloud runner for the NBA Quant Desk (GitHub Actions, Windows, clock set to US Eastern).
#   learn : grade yesterday (builds the game review), recalibrate on every completed game, validate, audit, data bank
#   slate : official injury report -> overrides, price today's slate (report, predictions, website data), four-leg tickets
#   ticket: price the custom parlays in overrides\tickets_DATE.txt (slate runs price them too)
#   test  : walk-forward backtest of the current settings plus each "--set Key=Value" variant passed in -Variants
#   ban / unban : -Team "CLE: reason" adds or removes a team in overrides\banned_teams.csv. Banned teams' games are not
#           simulated or priced anywhere (slates, tickets, stress tests, backtests); their data is still collected.
param([string]$Task = 'slate', [string]$Date = '', [string]$Variants = '', [string]$Team = '', [switch]$Scheduled)
$ErrorActionPreference = 'Continue'
Set-Location (Split-Path -Parent $PSScriptRoot)
$cli = Join-Path (Get-Location) 'nbaquant-cli.exe'
$now = Get-Date
if (-not $Date) { if ($Task -eq 'learn') { $Date = $now.AddDays(-1).ToString('yyyy-MM-dd') } else { $Date = $now.ToString('yyyy-MM-dd') } }
Write-Host "== $Task for $Date (runner clock $($now.ToString('yyyy-MM-dd HH:mm')) ET)"

function Step($label, [scriptblock]$body) {
  Write-Host "::group::$label"
  $sw = [Diagnostics.Stopwatch]::StartNew()
  & $body
  Write-Host ("{0} took {1:N1} min" -f $label, $sw.Elapsed.TotalMinutes)
  Write-Host "::endgroup::"
}

switch ($Task) {
  'learn' {
    Step "Grade $Date" { & $cli grade $Date }
    # nights a late or lost learning run left ungraded
    foreach ($i in 2..7) {
      $old = $now.AddDays(-$i).ToString('yyyy-MM-dd')
      if ($old -ne $Date -and (Test-Path "predictions\pred_$old.csv") -and -not (Test-Path "ledger\graded_$old.csv")) { Step "Grade $old (missed earlier)" { & $cli grade $old } }
    }
    # learning takes hours and holds the queue, so a late scheduled run only grades when a pre-tip run is due before it could
    # finish. It leaves ledger\recal_pending.txt (first line: when, in UTC), and the pre-tip timer starts a learning run once
    # the night's last game has tipped (cloud/timer.ps1). The time allowed is the last full run's length plus half, because some
    # runners are half again as slow, up to the job limit in daily.yml.
    if ($Scheduled) {
      $last = 150.0; if (Test-Path 'ledger\learn_minutes.txt') { try { $last = [double]::Parse((Get-Content 'ledger\learn_minutes.txt' -TotalCount 1), [Globalization.CultureInfo]::InvariantCulture) } catch { } }
      $room = [int][Math]::Min(350, [Math]::Max(180, 1.5 * $last)) + 25
      $until = [DateTime]::UtcNow.AddMinutes($room)
      try {
        $sbNow = Invoke-RestMethod "https://site.api.espn.com/apis/site/v2/sports/basketball/nba/scoreboard?dates=$($now.ToString('yyyyMMdd'))"
        $soon = @($sbNow.events | Where-Object { $_.status.type.state -eq 'pre' -and ([DateTime]$_.date).ToUniversalTime() -lt $until })
        if ($soon.Count -gt 0) {
          Set-Content -Path 'ledger\recal_pending.txt' -Encoding utf8 -Value @([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'), "Recalibration skipped by the scheduled learning run at $($now.ToString('yyyy-MM-dd HH:mm')) ET: $($soon.Count) game(s) tip off within $room minutes. The pre-tip timer starts a learning run after the last tip-off.")
          Write-Host "::warning::Recalibration skipped: $($soon.Count) game(s) tip off within $room minutes. The pre-tip timer starts a learning run after the last tip-off."
          break
        }
      } catch { Write-Host "Could not read today's tip-offs: $($_.Exception.Message)" }
    }
    Step 'Recalibrate (all completed games)' { & $cli recalibrate }
    # it finished (its report was rewritten during this run): clear the note a skipped one left for the timer
    if ((Test-Path 'ledger\recal_pending.txt') -and (Test-Path 'ledger\recalibration.txt') -and (Get-Item 'ledger\recalibration.txt').LastWriteTime -gt $now) { Remove-Item 'ledger\recal_pending.txt'; Write-Host 'Cleared the skipped-recalibration note' }
    if (Test-Path 'ledger\recalibration.txt') { Select-String -Path 'ledger\recalibration.txt' -Pattern 'Not tested today' | ForEach-Object { Write-Host "::warning::$($_.Line)" } }
    Step 'Validate with parlays' { & $cli validate }
    Step 'Audit' { & $cli audit }
    Step 'Data bank' { & $cli bank }
    if (Test-Path 'overrides\banned_teams.csv') { Step 'Banned teams watch (information only)' { & $cli banned } }
    Step 'Season trends (teams, players, absences, perfect records, referees)' { & $cli trends }
    # the next scheduled run reads this to decide whether a full run still fits before the first pre-tip run
    # (only when recalibration finished: one that stopped early says nothing about how long a full run takes) @(((Get-Date) - $now).TotalMinutes.ToString('0.0', [Globalization.CultureInfo]::InvariantCulture), "Minutes the learning run of $($now.ToString('yyyy-MM-dd HH:mm')) ET took, start to finish.") }
  }
  'ban'   { Step "Ban $Team" { & $cli ban $Team }; Step 'Banned teams watch (information only)' { & $cli banned } }
  'preview' {
    # website data and the season trends study for a date, uploaded as a run artifact; nothing is committed or published
    Step "Website data for $Date" { & $cli site $Date }
    Step 'Season trends' { & $cli trends }
  }
  'unban' { Step "Unban $Team" { & $cli unban $Team } }
  'slate' {
    # team form compares each team with the model's own pre-game margins; the walk-forward backtest writes them (learn does daily)
    if (-not (Test-Path 'data\static\model_margins.csv')) { Step 'Model margins for team form (walk-forward)' { & $cli validate } }
    Step 'Official injury report' { & $cli injuries $Date }
    Step "Price $Date" { & $cli run $Date }
    $ymd = $Date.Replace('-', '')
    $sb = Invoke-RestMethod "https://site.api.espn.com/apis/site/v2/sports/basketball/nba/scoreboard?dates=$ymd"
    $banned = @(); if (Test-Path 'overrides\banned_teams.csv') { $banned = @(Import-Csv 'overrides\banned_teams.csv' | ForEach-Object { "$($_.team)".Trim().ToUpper() } | Where-Object { $_ -and -not $_.StartsWith('#') }) }
    foreach ($e in $sb.events) {
      if ($e.status.type.state -ne 'pre') { continue }
      $c = $e.competitions[0]
      $hm = ($c.competitors | Where-Object homeAway -eq 'home').team.abbreviation
      $aw = ($c.competitors | Where-Object homeAway -eq 'away').team.abbreviation
      if ($banned -contains $hm -or $banned -contains $aw) { Write-Host "Four-leg tickets $aw@$hm skipped: banned team (information only)"; continue }
      Step "Four-leg tickets $aw@$hm" { & $cli sgp4 $Date "$aw@$hm" }
    }
    if (Test-Path "overrides\tickets_$Date.txt") { Step 'Custom tickets' { & $cli ticket $Date } }
  }
  'ticket' {
    # price only the parlays in overrides\tickets_DATE.txt, on the latest injury report
    Step 'Official injury report' { & $cli injuries $Date }
    Step 'Custom tickets' { & $cli ticket $Date }
  }
  'stress' {
    # -Variants carries the matchup, e.g. CHA@WSH
    Step "Stress test $Variants" { & $cli stress $Date $Variants --sims 50000 }
  }
  'test' {
    # -Variants "recalibrate Key=Value ..." tries a whole recalibration with those settings; like every test it commits nothing
    if ($Variants -match '^\s*recalibrate\b') {
      $a = @(); foreach ($kv in (($Variants -replace '^\s*recalibrate\b', '').Trim() -split '\s+' | Where-Object { $_ })) { $a += '--set'; $a += $kv }
      $keep = 'ledger\backtest_latest.csv'; $had = Test-Path $keep; if ($had) { Copy-Item $keep "$keep.keep" -Force }   # shared with later runs through the cache
      Step "Recalibration test: $Variants" { & $cli recalibrate @a }
      if ($had) { Move-Item "$keep.keep" $keep -Force } elseif (Test-Path $keep) { Remove-Item $keep }
      break
    }
    Step 'Backtest: current settings' { & $cli validate | Select-String -Pattern '^\s+(PROPS|ML|SPREAD|TOTAL|SGP|PTS|REB|AST|3PM|PRA|DD|Q3ALL|S_\w+|CHECK|PERIODS)\s|Reliability' }
    foreach ($v in ($Variants -split ';' | Where-Object { $_.Trim() })) {
      $a = @(); foreach ($kv in ($v.Trim() -split '\s+')) { $a += '--set'; $a += $kv }
      Step "Backtest: $v" { & $cli validate @a | Select-String -Pattern '^\s+(PROPS|ML|SPREAD|TOTAL|SGP|PTS|REB|AST|3PM|PRA|DD|Q3ALL|S_\w+|CHECK|PERIODS)\s|Reliability' }
    }
  }
}

# website for GitHub Pages: the page plus the same skeleton the claude.ai host adds
$pages = Join-Path (Get-Location) '_pages'
New-Item -ItemType Directory -Force $pages | Out-Null
if (Test-Path 'site\data.js') {
  $body = Get-Content 'site\index.html' -Raw -Encoding UTF8
  $html = '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover"><style>:root{color-scheme:light}body{margin:0;font:14px system-ui}img{max-width:100%}[hidden]{display:none!important}</style></head><body>' + $body + '</body></html>'
  [IO.File]::WriteAllText((Join-Path $pages 'index.html'), $html, (New-Object Text.UTF8Encoding $false))
  Copy-Item 'site\data.js' (Join-Path $pages 'data.js') -Force
}
exit 0
