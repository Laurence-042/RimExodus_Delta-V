#requires -Version 7.0
[CmdletBinding()]
param(
    [uri]$Endpoint = 'http://localhost:8080/mcp',
    [string]$GameId = 'rimworld',
    [string[]]$Tests = @('smoke'),
    [string]$OutputDirectory = '',
    [string]$PlayerLog = (Join-Path $env:USERPROFILE 'AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios/Logs/Player.log'),
    [string]$LaunchLog = (Join-Path $PSScriptRoot '../../Source/obj/RimBridge/gabs/rimworld/launch.log'),
    [ValidateRange(1,86400)][int]$StartupSeconds = 300,
    [ValidateRange(1,86400)][int]$TestSeconds = 330,
    [ValidateRange(1,300)][int]$ExitSeconds = 30,
    [switch]$KeepOpen,
    [switch]$ReviewAllAttention
)
$ErrorActionPreference = 'Stop'

function Write-RunRecord([string]$File, $Value) {
    $Value | ConvertTo-Json -Depth 100 -Compress | Add-Content -LiteralPath (Join-Path $script:OutputDirectory $File) -Encoding utf8
}

function Get-ToolData($Result) {
    if ($null -ne $Result.structuredContent) { return $Result.structuredContent }
    foreach ($part in $Result.content) {
        if ($part.type -eq 'text') {
            try { return ($part.text | ConvertFrom-Json -AsHashtable) } catch { }
        }
    }
    return @{}
}

function Send-Mcp([string]$Name, [hashtable]$Arguments, [int]$Seconds = 30) {
    $script:RequestId++
    $body = @{ jsonrpc='2.0'; id=$script:RequestId; method='tools/call'; params=@{name=$Name; arguments=$Arguments} }
    Write-RunRecord 'calls.jsonl' @{utc=[datetime]::UtcNow.ToString('o'); event='request'; id=$script:RequestId; tool=$Name; arguments=$Arguments}
    # Official GABS HTTP /mcp transport; no separate protocol client or game host.
    $headers = @{}
    if ($env:GABS_API_KEY) { $headers.Authorization = "Bearer $env:GABS_API_KEY" }
    try {
        $reply = Invoke-RestMethod -Uri $script:Endpoint -Method Post -ContentType 'application/json' -Headers $headers `
            -Body ($body | ConvertTo-Json -Depth 100 -Compress) -TimeoutSec $Seconds
        $reply = $reply | ConvertTo-Json -Depth 100 | ConvertFrom-Json -AsHashtable
        Write-RunRecord 'calls.jsonl' @{utc=[datetime]::UtcNow.ToString('o'); event='response'; id=$script:RequestId; response=$reply}
        if ($reply.error) { throw "MCP error: $($reply.error | ConvertTo-Json -Compress)" }
        if ($null -eq $reply.result) { throw 'MCP response has no result.' }
        return $reply.result
    } catch {
        Write-RunRecord 'calls.jsonl' @{utc=[datetime]::UtcNow.ToString('o'); event='transport-error'; id=$script:RequestId; message=$_.Exception.Message}
        throw
    }
}

function Read-BridgeLogs([long]$After = 0) {
    $reply = Send-Mcp 'games_call_tool' @{gameId=$script:GameId; tool='rimworld_rimbridge_list_logs'; arguments=@{limit=2000; minimumLevel='info'; afterSequence=$After}} 30
    if ($reply.isError) { throw 'Official bridge log query failed; see calls.jsonl.' }
    $data = Get-ToolData $reply
    $rows = @($data.logs | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 100 -Compress })
    if ($rows.Count) { Add-Content -LiteralPath (Join-Path $script:OutputDirectory 'bridge-logs.jsonl') -Value $rows -Encoding utf8 }
    if ($data.logs.Count -gt 0) { $script:LogCursor = [long](($data.logs | Measure-Object Sequence -Maximum).Maximum) }
    return $data
}

function Test-KnownTextAttention($Attention, $Logs, $State) {
    if (-not $State.playable -or $State.longEventPending -or $State.programState -ne 'Playing') { return $false }
    $errors = @($Logs | Where-Object { $_.Level -in @('error','fatal') })
    if ($errors.Count -eq 0 -or @($errors | Where-Object Level -eq 'fatal').Count) { return $false }
    # Inspect the complete journal entries, not the truncated attention sample.
    # Missing/evicted urgent entries require manual review, never blanket acknowledgement.
    $observed = ($errors | Measure-Object -Property RepeatCount -Sum).Sum
    if ($observed -lt $Attention.totalUrgentEntries) { return $false }
    $grammarFound = $false
    foreach ($entry in $errors) {
        if ($entry.Message -match "^Grammar unresolvable\. Root 'r_deityType'" -and
            $entry.Message -match 'DeityTypeMaker(?:_RatkinKingdom|Corunan)' -and $entry.Message -match 'memeConcept') {
            $grammarFound = $true
        } elseif ($entry.Message.Trim() -eq 'Failed to resolve text. Trying again with English.' -and
                  $entry.StackTrace -match 'IdeoFoundation_Deity.FillDeity') { }
        else { return $false }
    }
    return $grammarFound
}

function Resolve-Attention {
    $reply = Send-Mcp 'games_get_attention' @{gameId=$script:GameId} 15
    if ($reply.isError) { throw 'Cannot inspect attention; game retained.' }
    $data = Get-ToolData $reply
    if (-not $data.blocking -and -not $data.attention.blocking) { return }
    $attention = $data.attention
    $logs = Read-BridgeLogs ([long]$attention.diagnosticsCursor)
    $statusReply = Send-Mcp 'games_call_tool' @{gameId=$script:GameId; tool='rimworld_rimbridge_get_bridge_status'; arguments=@{}} 30
    $status = Get-ToolData $statusReply
    $known = -not $statusReply.isError -and (Test-KnownTextAttention $attention $logs.logs $status.state)
    $decision = if ($known -and -not $script:ReviewAllAttention) { 'acknowledge-known-text-error' } else { 'human-review-required' }
    Write-RunRecord 'calls.jsonl' @{utc=[datetime]::UtcNow.ToString('o'); event='attention-decision'; attentionId=$attention.attentionId; decision=$decision; state=$status.state}
    if ($decision -eq 'human-review-required') { throw "Attention $($attention.attentionId) requires review; game retained. $($attention.summary)" }
    $ack = Send-Mcp 'games_ack_attention' @{gameId=$script:GameId; attentionId=$attention.attentionId} 15
    if ($ack.isError) { throw 'Attention acknowledgement failed; game retained.' }
}

function Invoke-GameTool([string]$Tool, [hashtable]$Arguments = @{}, [int]$Seconds = 30) {
    $argsForTool = @{gameId=$script:GameId; tool=$Tool; arguments=$Arguments; timeout=$Seconds}
    $reply = Send-Mcp 'games_call_tool' $argsForTool ($Seconds + 5)
    $data = Get-ToolData $reply
    if ($data.status -eq 'blocked_by_attention' -and $data.executed -eq $false) {
        Resolve-Attention
        # Only retry a call that the official server explicitly did not execute.
        $reply = Send-Mcp 'games_call_tool' $argsForTool ($Seconds + 5)
        $data = Get-ToolData $reply
    }
    if ($reply.isError -or ($data.ContainsKey('success') -and -not $data.success)) {
        throw "Official tool failed: $Tool. See calls.jsonl; no restart or close requested."
    }
    return $data
}

function Connect-TestSession {
    $reply = Send-Mcp 'games_status' @{gameId=$script:GameId}
    if ($reply.isError) { throw 'Official game status failed.' }
    $state = Get-ToolData $reply
    if ($state.status -in @('stopped','stale-runtime-cleaned')) {
        $reply = Send-Mcp 'games_start' @{gameId=$script:GameId; timeout=$script:StartupSeconds} ($script:StartupSeconds + 5)
        $start = Get-ToolData $reply
        if ($reply.isError) { throw 'Official game start failed.' }
        $script:StartedHere = [bool]$start.processStarted
    } elseif ($state.status -eq 'running-disconnected') {
        $reply = Send-Mcp 'games_connect' @{gameId=$script:GameId} ($script:StartupSeconds + 5)
        if ($reply.isError) { throw 'Official game connect failed.' }
    }
    do {
        $reply = Send-Mcp 'games_status' @{gameId=$script:GameId}
        $state = Get-ToolData $reply
        if ($reply.isError) { throw 'Official game status failed.' }
        if ($state.status -eq 'running' -and $state.toolCount -gt 0) { return }
        if ($state.status -in @('stopped','stale-runtime-cleaned')) { throw 'Game stopped before bridge connection.' }
        if ($script:StartupClock.Elapsed.TotalSeconds -ge $script:StartupSeconds) { throw 'Startup budget expired; instance retained for inspection.' }
        Start-Sleep -Seconds 2
    } while ($true)
}

function Invoke-Scene {
    $scene = Invoke-GameTool 'rimworld_rimworld_execute_debug_action' @{path=$script:ActionPaths.scene}
    $deadline = [datetime]::UtcNow.AddSeconds(80)
    do {
        $null = Invoke-GameTool 'rimworld_rimbridge_wait_for_long_event_idle' @{timeoutMs=75000; pollIntervalMs=100} 80
        $dump = Invoke-GameTool 'rimworld_rimworld_execute_debug_action' @{path=$script:ActionPaths.dump}
        $message = ($dump.effects.logs | ForEach-Object message) -join "`n"
        if ($dump.stateAfter.currentMapId -ne $scene.stateBefore.currentMapId -and
            $message -match "'Player ship'" -and $message -match "'Enemy ship'") { break }
        if ([datetime]::UtcNow -ge $deadline) { throw 'Scene generation not confirmed within budget; game retained.' }
        Start-Sleep -Milliseconds 250
    } while ($true)
    $null = Invoke-GameTool 'rimworld_rimworld_execute_debug_action' @{path=$script:ActionPaths.arm}
}

function Invoke-Steps([int]$Ticks, $Clock) {
    $remaining = $Ticks
    while ($remaining -gt 0) {
        if ($Clock.Elapsed.TotalSeconds -ge $script:TestSeconds) { throw 'Test budget expired; game retained.' }
        $batch = [Math]::Min(600, $remaining)
        $waitSeconds = [Math]::Min(60, [Math]::Max(1, [int]($script:TestSeconds - $Clock.Elapsed.TotalSeconds)))
        $null = Invoke-GameTool 'rimworld_rimworld_step_game_ticks' @{ticks=$batch; timeoutMs=($waitSeconds * 1000); pollIntervalMs=10; pauseFirst=$true; playSound=$false} ($waitSeconds + 2)
        $remaining -= $batch
        $null = Read-BridgeLogs $script:LogCursor
        # Journal is bounded and coalesces repeats. Native Player.log remains the count authority.
        Resolve-Attention
    }
}

function Invoke-TestCase([string]$Name, $Case, $Clock) {
    if ($null -eq $Clock) { $Clock = [Diagnostics.Stopwatch]::StartNew() }
    $entry = [ordered]@{name=$Name; status='running'; mode=$Case.mode; startedUtc=[datetime]::UtcNow.ToString('o'); warmupTicks=$Case.warmupTicks}
    $script:RunResult.tests.Add($entry)
    if ($Case.clearNativeLog) { Clear-NativeLog }
    if ($Case.warmupTicks -gt 0) {
        Invoke-Scene
        Invoke-Steps $Case.warmupTicks $clock
        if ($Case.clearNativeLog) { Clear-NativeLog }
    }
    Invoke-Scene
    if ($Case.performanceLogsOnly) {
        $settings = Invoke-GameTool 'rimworld_rimworld_get_mod_settings' @{modId='DeltaV.DeltaVMod';maxDepth=1}
        $script:TestLogSettings = @{}
        $quiet = @{}
        foreach ($field in $settings.root.children) {
            if ($field.name -like 'log*' -and $field.valueKind -eq 'boolean') {
                $script:TestLogSettings[$field.path] = $field.value
                $quiet[$field.path] = ($field.name -eq 'logPerformance')
            }
        }
        if (-not $quiet.ContainsKey('logCombat') -or -not $quiet.ContainsKey('logPerformance')) { throw 'Required log settings unavailable.' }
        $entry.originalLogSettings = $script:TestLogSettings.Clone()
        $proofSettings = $quiet.Clone(); $proofSettings.logCombat = $true
        $null = Invoke-GameTool 'rimworld_rimworld_update_mod_settings' @{modId='DeltaV.DeltaVMod';values=$proofSettings;write=$false;maxDepth=1}
        Clear-NativeLog
        $proofStart = [datetime]::UtcNow
        $entry.fireVerification = Invoke-GameTool 'rimworld_rimworld_play_for' @{durationMs=2000;speed='Ultrafast';pollIntervalMs=25;forceRequestedSpeed=$true} 12
        $proof = Read-BridgeLogs $script:LogCursor
        $launches = @($proof.logs | Where-Object { $_.Message -match 'launched from' -and [datetimeoffset]$_.TimestampUtc -ge $proofStart })
        $entry.playerLaunchEvidence = @($launches | Where-Object Message -Match "from 'Player ship'").Count
        $entry.enemyLaunchEvidence = @($launches | Where-Object Message -Match "from 'Enemy ship'").Count
        if (-not $entry.playerLaunchEvidence -or -not $entry.enemyLaunchEvidence) { throw 'Bilateral firing not confirmed before timed measurement.' }
        $null = Invoke-GameTool 'rimworld_rimworld_update_mod_settings' @{modId='DeltaV.DeltaVMod';values=$quiet;write=$false;maxDepth=1}
        $entry.measurementLogSettings = $quiet
        Clear-NativeLog
    }
    $entry.measurementStartUtc = [datetime]::UtcNow.ToString('o')
    $before = Invoke-GameTool 'rimworld_rimbridge_get_bridge_status'
    $entry.startTick = $before.state.tick
    if ($Case.mode -eq 'play') {
        $entry.requestedSpeed = if ($Case.speed) { $Case.speed } else { 'Normal' }
        $entry.forceRequestedSpeed = [bool]$Case.forceRequestedSpeed
        $entry.playbacks = [Collections.Generic.List[object]]::new()
        $entry.playCallSeconds = 0.0
        $playClock = [Diagnostics.Stopwatch]::StartNew()
        $started = [datetime]::UtcNow.ToString('o')
        $play = Invoke-GameTool 'rimworld_rimworld_play_for' @{durationMs=$Case.durationMs; speed=$entry.requestedSpeed; pollIntervalMs=25; forceRequestedSpeed=$entry.forceRequestedSpeed} ([int][Math]::Ceiling($Case.durationMs / 1000) + 10)
        $playClock.Stop()
        $entry.playCallSeconds = $playClock.Elapsed.TotalSeconds
        $entry.playbacks.Add(@{startedUtc=$started; finishedUtc=[datetime]::UtcNow.ToString('o'); result=$play})
        $entry.playback = $play
        $entry.playedTicks = ($entry.playbacks.result | Measure-Object advancedTicks -Sum).Sum
        $entry.playedMilliseconds = ($entry.playbacks.result | Measure-Object elapsedMs -Sum).Sum
        if ($entry.playedMilliseconds -gt 0) { $entry.actualTicksPerSecond = 1000.0 * $entry.playedTicks / $entry.playedMilliseconds }
    } else { Invoke-Steps $Case.ticks $clock }
    $after = Invoke-GameTool 'rimworld_rimbridge_get_bridge_status'
    $entry.endTick = $after.state.tick
    if ($Case.mode -eq 'play') {
        $entry.observedTicksPerCallSecond = ($entry.endTick - $entry.startTick) / $entry.playCallSeconds
    }
    $entry.measurementEndUtc = [datetime]::UtcNow.ToString('o')
    $entry.elapsedSeconds = $clock.Elapsed.TotalSeconds
    if ($clock.Elapsed.TotalSeconds -gt $script:TestSeconds) { throw 'Test budget expired; game retained.' }
    if ($Case.mode -eq 'step' -and ($entry.endTick - $entry.startTick) -ne $Case.ticks) { throw 'Official tick range differs from requested measurement; game retained.' }
    $null = Read-BridgeLogs $script:LogCursor
    if (-not $Case.performanceLogsOnly) {
        $logs = Get-Content -LiteralPath (Join-Path $script:OutputDirectory 'bridge-logs.jsonl') | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable }
        $launches = @($logs | Where-Object { $_.Message -match 'launched from' -and [datetimeoffset]$_.TimestampUtc -ge [datetimeoffset]$entry.measurementStartUtc })
        $entry.playerLaunchEvidence = @($launches | Where-Object Message -Match "from 'Player ship'").Count
        $entry.enemyLaunchEvidence = @($launches | Where-Object Message -Match "from 'Enemy ship'").Count
    }
    Resolve-Attention
    if (-not $entry.playerLaunchEvidence -or -not $entry.enemyLaunchEvidence) { throw 'Bilateral firing not confirmed in retained journal; review native log. Game retained.' }
    if (Test-Path -LiteralPath $script:PlayerLog) {
        $stream = [IO.File]::Open($script:PlayerLog, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        $reader = [IO.StreamReader]::new($stream)
        try { $native = $reader.ReadToEnd() } finally { $reader.Dispose() }
        foreach ($match in [regex]::Matches($native, '(?m)^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}).*Reached max messages limit')) {
            $stamp = [datetime]::ParseExact($match.Groups[1].Value, 'yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture).ToUniversalTime()
            if ($stamp -ge ([datetimeoffset]$entry.measurementStartUtc).UtcDateTime -and $stamp -le ([datetimeoffset]$entry.measurementEndUtc).UtcDateTime) {
                $entry.performanceValidity = 'invalid-native-log-limit'
                throw 'Native logging stopped during measurement; performance evidence invalid, game retained.'
            }
        }
        $entry.performanceValidity = 'no-native-log-limit-observed'
    } else { $entry.performanceValidity = 'native-log-unavailable' }
    $entry.status = 'passed'
}

function Clear-NativeLog {
    # Clear only the native in-memory message limit while paused; Player.log remains intact.
    Resolve-Attention
    $null = Invoke-GameTool 'rimworld_rimworld_open_window_by_type' @{windowType='LudeonTK.EditWindow_Log'}
    $layout = Invoke-GameTool 'rimworld_rimworld_get_ui_layout'
    $buttons = @($layout.surfaces | Where-Object type -eq 'LudeonTK.EditWindow_Log' | ForEach-Object { $_.elements } | Where-Object { $_.actionable -and $_.label -eq 'Clear' })
    if ($buttons.Count -ne 1) { throw 'Cannot identify native log Clear button; game retained.' }
    $null = Invoke-GameTool 'rimworld_rimworld_click_ui_target' @{targetId=$buttons[0].targetId}
    $null = Invoke-GameTool 'rimworld_rimworld_close_window' @{windowType='LudeonTK.EditWindow_Log'}
}

function Save-Evidence {
    foreach ($pair in @(@($script:PlayerLog,'Player.log'), @($script:LaunchLog,'launch.log'))) {
        if ($pair[0] -and (Test-Path -LiteralPath $pair[0])) {
            Copy-Item -LiteralPath $pair[0] -Destination (Join-Path $script:OutputDirectory $pair[1])
        }
    }
    $script:RunResult | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $script:OutputDirectory 'result.json') -Encoding utf8
}

function Invoke-Suite {
    $script:StartedHere = $false
    $script:TestLogSettings = $null
    $script:StartupClock = [Diagnostics.Stopwatch]::StartNew()
    $script:RunResult = [ordered]@{status='running'; tests=[Collections.Generic.List[object]]::new(); startedUtc=[datetime]::UtcNow.ToString('o'); gameId=$script:GameId; budgetSeconds=@{startup=$script:StartupSeconds; perTest=$script:TestSeconds; exit=$script:ExitSeconds}; definition=$script:Catalog; coverage=$script:Catalog.coverage}
    try {
        Connect-TestSession
        $script:RunResult.startupSeconds = $script:StartupClock.Elapsed.TotalSeconds
        $null = Send-Mcp 'games_tool_names' @{gameId=$script:GameId; brief=$true; limit=200}
        foreach ($tool in @('rimworld_rimworld_start_debug_game_ready','rimworld_rimworld_execute_debug_action','rimworld_rimworld_search_debug_actions','rimworld_rimworld_play_for','rimworld_rimworld_step_game_ticks','rimworld_rimbridge_get_bridge_status','rimworld_rimbridge_list_logs','rimworld_rimbridge_wait_for_long_event_idle')) {
            $detail = Send-Mcp 'games_tool_detail' @{gameId=$script:GameId; tool=$tool}
            if ($detail.isError) { throw "Official tool unavailable: $tool" }
        }
        if (@($script:Tests | Where-Object { $script:Catalog.tests[$_].clearNativeLog }).Count) {
            foreach ($tool in @('rimworld_rimworld_open_window_by_type','rimworld_rimworld_get_ui_layout','rimworld_rimworld_click_ui_target','rimworld_rimworld_close_window')) {
                $detail = Send-Mcp 'games_tool_detail' @{gameId=$script:GameId; tool=$tool}
                if ($detail.isError) { throw "Official tool unavailable: $tool" }
            }
        }
        if (@($script:Tests | Where-Object { $script:Catalog.tests[$_].performanceLogsOnly }).Count) {
            foreach ($tool in @('rimworld_rimworld_get_mod_settings','rimworld_rimworld_update_mod_settings')) {
                $detail = Send-Mcp 'games_tool_detail' @{gameId=$script:GameId;tool=$tool}
                if ($detail.isError) { throw "Official tool unavailable: $tool" }
            }
        }
        $firstTestClock = [Diagnostics.Stopwatch]::StartNew()
        $state = Invoke-GameTool 'rimworld_rimbridge_get_bridge_status'
        if ($state.state.inEntryScene) {
            $null = Invoke-GameTool 'rimworld_rimworld_start_debug_game_ready' @{timeoutMs=180000; pollIntervalMs=50; readiness='playable'; pauseIfNeeded=$true} 190
        }
        Resolve-Attention
        $actions = Invoke-GameTool 'rimworld_rimworld_search_debug_actions' @{query='Delta-V'; limit=100; supportedOnly=$true}
        $script:ActionPaths = @{}
        foreach ($key in $script:Catalog.actions.Keys) {
            $match = @($actions.matches | Where-Object { $_.node.label -eq $script:Catalog.actions[$key] })
            if ($match.Count -ne 1) { throw "Cannot resolve official debug action: $key" }
            $script:ActionPaths[$key] = $match[0].path
        }
        foreach ($name in $script:Tests) {
            try { Invoke-TestCase $name $script:Catalog.tests[$name] $firstTestClock }
            finally {
                if ($script:TestLogSettings) {
                    $null = Invoke-GameTool 'rimworld_rimworld_update_mod_settings' @{modId='DeltaV.DeltaVMod';values=$script:TestLogSettings;write=$false;maxDepth=1}
                    $script:TestLogSettings = $null
                }
            }
            $firstTestClock = $null
        }
        $script:RunResult.status = 'passed'
        Save-Evidence
        $summary = & "$PSScriptRoot/summarize.ps1" -RunDirectory $script:OutputDirectory
        $script:RunResult.summary = $summary
        if (-not $summary.nativeLogAvailable) { throw 'Native Player.log missing; evidence incomplete, game retained.' }
        foreach ($measured in $summary.tests) {
            if ($script:Catalog.tests[$measured.name].performanceLogsOnly) {
                # Invoke-TestCase already requires bilateral firing before disabling Combat.
                $measured.launchEvidenceScope = 'pre-measurement journal; timed per-ship shot logs intentionally disabled'
                continue
            }
            if (-not $measured.playerLaunches -or -not $measured.enemyLaunches) { throw "Native log does not confirm both shooters for $($measured.name); game retained." }
        }
        # Only the successful outer suite owns shutdown. Borrowed games stay open.
        if ($script:StartedHere -and -not $script:KeepOpen) {
            $script:RunResult.gameDisposition = 'close-requested-unverified';
            $stop = Send-Mcp 'games_stop' @{gameId=$script:GameId} $script:ExitSeconds
            $script:RunResult.stop = Get-ToolData $stop
            if ($stop.isError -or $script:RunResult.stop.code -ne 'terminated') { throw 'Official shutdown was not verified; no kill/retry requested.' }
            $script:RunResult.gameDisposition = 'closed-by-successful-suite'
        } else { $script:RunResult.gameDisposition = 'retained-paused' }
    } catch {
        $script:RunResult.status = 'needs-review'
        $script:RunResult.error = $_.Exception.Message
        if (-not $script:RunResult.gameDisposition) { $script:RunResult.gameDisposition = 'no-close-requested-on-error' }
        foreach ($test in $script:RunResult.tests) { if ($test.status -eq 'running') { $test.status = 'needs-review' } }
        Write-Warning $_.Exception.Message
    } finally {
        $script:RunResult.finishedUtc = [datetime]::UtcNow.ToString('o')
        Save-Evidence
    }
    return ($script:RunResult.status -eq 'passed')
}

if ($MyInvocation.InvocationName -ne '.') {
    $script:Catalog = Get-Content -Raw -LiteralPath "$PSScriptRoot/tests.json" | ConvertFrom-Json -AsHashtable
    $script:Tests = @($Tests | ForEach-Object { $_ -split ',' } | ForEach-Object Trim)
    foreach ($name in $script:Tests) { if (-not $script:Catalog.tests.ContainsKey($name)) { throw "Unknown test '$name'. Available: $($script:Catalog.tests.Keys -join ', ')" } }
    if (-not $OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "../../Source/obj/RimBridge/logs/ci-$([datetime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff'))" }
    $script:OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
    if (Test-Path -LiteralPath $script:OutputDirectory) { throw 'Choose a new output directory to preserve earlier evidence.' }
    $null = New-Item -ItemType Directory -Path $script:OutputDirectory
    $script:RequestId = 0
    $script:LogCursor = 0
    if (-not (Invoke-Suite)) { exit 2 }
}
