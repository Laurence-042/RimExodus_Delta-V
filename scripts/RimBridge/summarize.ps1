#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RunDirectory)
$ErrorActionPreference = 'Stop'
$run = Get-Content -Raw -LiteralPath (Join-Path $RunDirectory 'result.json') | ConvertFrom-Json -AsHashtable
$path = Join-Path $RunDirectory 'Player.log'
$available = Test-Path -LiteralPath $path
$lines = if ($available) { @(Get-Content -LiteralPath $path) } else { @() }
$rows = [Collections.Generic.List[object]]::new()
foreach ($line in $lines) {
    if ($line -notmatch '^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+)\s+.*?(?<message>\[DeltaV:[^\]]+\].*)$') { continue }
    $time = [datetime]::ParseExact($Matches.time, 'yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)
    $utc = [TimeZoneInfo]::ConvertTimeToUtc($time, [TimeZoneInfo]::Local)
    $rows.Add(@{utc=$utc; message=$Matches.message})
}
$tests = foreach ($test in $run.tests) {
    if (-not $test.measurementStartUtc -or -not $test.measurementEndUtc) { continue }
    $start = ([datetimeoffset]$test.measurementStartUtc).UtcDateTime
    $end = ([datetimeoffset]$test.measurementEndUtc).UtcDateTime
    $selected = @($rows | Where-Object { $_.utc -ge $start -and $_.utc -le $end })
    $launches = @($selected | Where-Object message -Match 'launched from')
    $windows = [Collections.Generic.List[object]]::new()
    foreach ($row in $selected) {
        if ($row.message -notmatch '^\[DeltaV:Performance\]') { continue }
        $fields = @{}
        foreach ($m in [regex]::Matches($row.message, '(?:^|\s)([A-Za-z][A-Za-z0-9]*)=([^\s]+)')) { $fields[$m.Groups[1].Value] = $m.Groups[2].Value }
        if (-not $fields.ticks -or [int]$fields.ticks -le 0) { continue }
        $seconds = [double]::Parse(($fields.window -replace 's$',''), [Globalization.CultureInfo]::InvariantCulture)
        # Exclude windows straddling preparation/measurement; never label window percentiles as tick percentiles.
        if ($row.utc.AddSeconds(-$seconds) -lt $start) { continue }
        $stages = @{}
        foreach ($name in @('tick','controls','controlVolley','pointDefense','pdPrune','pdCandidates','pdSearch','collision','collisionSchedule','npc','autopilot','update')) {
            if ($fields[$name] -match '^([\d.]+)/([\d.]+)ms$') {
                $stages[$name] = @{averageMs=[double]::Parse($Matches[1],[Globalization.CultureInfo]::InvariantCulture); maximumMs=[double]::Parse($Matches[2],[Globalization.CultureInfo]::InvariantCulture)}
            }
        }
        $windows.Add(@{utc=$row.utc.ToString('o'); seconds=$seconds; ticks=[int]$fields.ticks; fps=$fields.fps; tps=$fields.tps; speed=$fields.speed; projectilesMax=$fields.projectilesMax; objectsMax=$fields.objectsMax; shots=$fields.shots; stages=$stages})
    }
    $ticks = ($windows | Measure-Object ticks -Sum).Sum
    $cpu = 0.0
    foreach ($window in $windows) { $cpu += $window.stages.tick.averageMs * $window.ticks }
    @{
        name=$test.name; mode=$test.mode; measuredTicks=($test.endTick - $test.startTick)
        playerLaunches=@($launches | Where-Object message -Match "from 'Player ship'").Count
        enemyLaunches=@($launches | Where-Object message -Match "from 'Enemy ship'").Count
        shieldIntercepts=@($selected | Where-Object message -Match 'shield intercept:').Count
        completeWindows=$windows.ToArray(); completeWindowTicks=$ticks
        deltaVTickAverageMs= $(if ($ticks -gt 0) { $cpu / $ticks } else { $null })
        note='CPU is Delta-V probe scope, not whole-game CPU. Nested stages must not be added. No allocation/GC or tick percentile estimate. Step mode is one tick per render frame, not Normal/6x throughput. Native timestamps use the runner local timezone.'
    }
}
@{nativeLogAvailable=$available; tests=@($tests); evidence='Native log launch rows; bridge journal coalesces repeated messages and is not an exact shot counter.'}
