#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RunDirectory)
$ErrorActionPreference = 'Stop'
$run = Get-Content -Raw -LiteralPath (Join-Path $RunDirectory 'result.json') | ConvertFrom-Json -AsHashtable
$path = Join-Path $RunDirectory 'Player.log'
$available = Test-Path -LiteralPath $path
$lines = if ($available) { @(Get-Content -LiteralPath $path) } else { @() }
$rows = [Collections.Generic.List[object]]::new()
function Number([string]$Value) { [double]::Parse($Value, [Globalization.CultureInfo]::InvariantCulture) }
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
        foreach ($m in [regex]::Matches($row.message, '(\w+)=\{unit=(tick|frame|solve|call) avgMs=([\d.]+|n/a) callAvgUs=([\d.]+) callMaxUs=([\d.]+) calls=(\d+) totalMs=([\d.]+)\}')) {
            $stages[$m.Groups[1].Value] = @{unit=$m.Groups[2].Value; averageMs=$(if ($m.Groups[3].Value -ne 'n/a') { Number $m.Groups[3].Value } else { $null }); maximumCallUs=(Number $m.Groups[5].Value); calls=[long]$m.Groups[6].Value; totalMs=(Number $m.Groups[7].Value); estimatedTotal=$false}
        }
        # Existing evidence predates explicit units. Old main-stage totals are estimates
        # from rounded per-tick/frame/solve averages; old detail already has totals/calls.
        foreach ($m in [regex]::Matches($row.message, '(?:^|\s)(\w+)=([\d.]+)/([\d.]+)ms(?=\s|$)')) {
            $name=$m.Groups[1].Value
            $unit=if ($name -in @('update','grid','exhaust','shells','foreground')) { 'frame' } elseif ($name -eq 'mpcSolve') { 'solve' } else { 'tick' }
            $count= switch ($unit) { 'frame' { [long]$fields.frames } 'solve' { [long]$fields.mpcSolves } default { [long]$fields.ticks } }
            $average=Number $m.Groups[2].Value
            $stages[$name]=@{unit=$unit; averageMs=$average; maximumCallUs=(1000 * (Number $m.Groups[3].Value)); calls=$null; totalMs=($average * $count); estimatedTotal=$true}
        }
        foreach ($m in [regex]::Matches($row.message, '(?:^|\s)(\w+)=([\d.]+)/([\d.]+)/(\d+)/([\d.]+)(?=\s|$)')) {
            if ($m.Groups[1].Value -eq 'CollisionSchedule' -or [long]$m.Groups[4].Value -eq 0) { continue }
            $stages[$m.Groups[1].Value]=@{unit='call'; averageMs=((Number $m.Groups[2].Value)/1000); maximumCallUs=(Number $m.Groups[3].Value); calls=[long]$m.Groups[4].Value; totalMs=(Number $m.Groups[5].Value); estimatedTotal=$false}
        }
        $windows.Add(@{utc=$row.utc.ToString('o'); seconds=$seconds; ticks=[int]$fields.ticks; frames=[int]$fields.frames; solves=[int]$fields.mpcSolves; fps=$fields.fps; tps=$fields.tps; speed=$fields.speed; projectilesMax=$fields.projectilesMax; objectsMax=$fields.objectsMax; shots=$fields.shots; stages=$stages})
    }
    $ticks = ($windows | Measure-Object ticks -Sum).Sum
    $cpu = 0.0
    foreach ($window in $windows) { $cpu += $window.stages.tick.totalMs }
    $stageTotals = @{}
    foreach ($window in $windows) {
        foreach ($name in $window.stages.Keys) {
            $stage = $window.stages[$name]
            if (-not $stageTotals.ContainsKey($name)) { $stageTotals[$name]=@{name=$name;unit=$stage.unit;totalMs=0.0;calls=0L;maximumCallUs=0.0;estimatedTotal=$false;callsAvailable=$true} }
            $total=$stageTotals[$name]
            $total.totalMs += $stage.totalMs
            $total.calls += $stage.calls
            $total.maximumCallUs = [Math]::Max($total.maximumCallUs, $stage.maximumCallUs)
            if ($null -eq $stage.calls) { $total.callsAvailable=$false }
            $total.estimatedTotal = $total.estimatedTotal -or $stage.estimatedTotal
        }
    }
    foreach ($total in $stageTotals.Values) {
        $units=switch ($total.unit) { 'tick' { $ticks } 'frame' { ($windows | Measure-Object frames -Sum).Sum } 'solve' { ($windows | Measure-Object solves -Sum).Sum } 'call' { $total.calls } }
        $total.averageMs = if ($units -gt 0) { $total.totalMs / $units } else { $null }
        $total.averageCallUs = if ($total.callsAvailable -and $total.calls -gt 0) { 1000 * $total.totalMs / $total.calls } else { $null }
        if (-not $total.callsAvailable) { $total.calls=$null }
    }
    @{
        name=$test.name; mode=$test.mode; measuredTicks=($test.endTick - $test.startTick)
        playerLaunches=@($launches | Where-Object message -Match "from 'Player ship'").Count
        enemyLaunches=@($launches | Where-Object message -Match "from 'Enemy ship'").Count
        shieldIntercepts=@($selected | Where-Object message -Match 'shield intercept:').Count
        completeWindows=$windows.ToArray(); completeWindowTicks=$ticks
        deltaVTickAverageMs= $(if ($ticks -gt 0) { $cpu / $ticks } else { $null })
        stagesByTotalMs=@($stageTotals.Values | Where-Object totalMs -GT 0 | Sort-Object -Property @{Expression='totalMs';Descending=$true},name)
        note='Timings are elapsed time in Delta-V main-thread scopes, not OS thread CPU or whole-game/GPU time. Nested stages must not be added. Calls count timing records; object drive/drift/archive records aggregate a tick batch. No allocation/GC or tick percentile estimate. Step mode is one tick per render frame, not Normal/6x throughput. Native timestamps use the runner local timezone.'
    }
}
@{nativeLogAvailable=$available; tests=@($tests); evidence='Native log launch rows; bridge journal coalesces repeated messages and is not an exact shot counter.'}
