#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$out = Join-Path $repo "Source/obj/RimBridge/checks/$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $out
function Require([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
foreach ($file in @('run.ps1','summarize.ps1','check.ps1')) {
    $tokens = $null; $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $file), [ref]$tokens, [ref]$errors)
    Require ($errors.Count -eq 0) "$file has syntax errors: $errors"
}
. "$PSScriptRoot/run.ps1"
$script:OutputDirectory = $out
$script:Catalog = Get-Content -Raw "$PSScriptRoot/tests.json" | ConvertFrom-Json -AsHashtable
$script:Tests = @('smoke','baseline-3600')
$script:PlayerLog = Join-Path $out 'fixture.log'
$script:LaunchLog = ''
$script:RequestId = 0
$script:LogCursor = 0
$script:Tick = 1
$script:Map = 0
$script:Sequence = 0
$script:Calls = [Collections.Generic.List[object]]::new()
$script:Running = $false
$script:FailPlay = $false
$script:KeepOpen = $false
$script:ReviewAllAttention = $false
$script:PendingAttention = $false
$script:KnownAttention = $false
$script:ShotUtc = [datetime]::UtcNow
$script:StartCount = 0
$script:StopCount = 0
'' | Set-Content $script:PlayerLog

# Replace only transport, never contact a game. Exercise the real suite lifecycle and evidence writer.
function Send-Mcp([string]$Name, [hashtable]$Arguments, [int]$Seconds = 30) {
    $script:Calls.Add(@{name=$Name; arguments=$Arguments})
    switch ($Name) {
        'games_status' { return @{structuredContent=@{status=$(if ($script:Running) {'running'} else {'stopped'}); toolCount=136}} }
        'games_start' { $script:Running=$true; $script:StartCount++; return @{structuredContent=@{processStarted=$true}} }
        'games_stop' { $script:Running=$false; $script:StopCount++; return @{structuredContent=@{code='terminated'}} }
        'games_tool_names' { return @{structuredContent=@{tools=@()}} }
        'games_tool_detail' { return @{structuredContent=@{inputSchema=@{}}} }
        'games_get_attention' { return @{structuredContent=@{blocking=$script:PendingAttention; attention=$(if ($script:PendingAttention) { @{attentionId='fixture'; blocking=$true; totalUrgentEntries=1; diagnosticsCursor=0} } else { $null })}} }
        'games_ack_attention' { $script:PendingAttention=$false; return @{structuredContent=@{success=$true}} }
        'games_call_tool' {
            $tool = $Arguments.tool
            if ($script:PendingAttention -and $tool -eq 'rimworld_rimworld_play_for') { return @{isError=$true; structuredContent=@{status='blocked_by_attention';executed=$false}} }
            $state = @{programState='Playing'; playable=$true; longEventPending=$false; inEntryScene=$false; tick=$script:Tick}
            switch ($tool) {
                'rimworld_rimbridge_get_bridge_status' { $value=@{success=$true;state=$state} }
                'rimworld_rimworld_search_debug_actions' {
                    $value=@{success=$true;matches=@($script:Catalog.actions.Values | ForEach-Object { @{node=@{label=$_};path="Actions\$_"} })}
                }
                'rimworld_rimworld_execute_debug_action' {
                    $oldMap = $script:Map
                    if ($Arguments.arguments.path -match 'Create two-ship') { $script:Map++ }
                    $value=@{success=$true; stateBefore=@{currentMapId="Map_$oldMap"}; stateAfter=@{currentMapId="Map_$script:Map"};effects=@{logs=@(@{message="ship 'Player ship'; ship 'Enemy ship'"})}}
                }
                'rimworld_rimworld_step_game_ticks' { $script:Tick += $Arguments.arguments.ticks; $script:ShotUtc=[datetime]::UtcNow; $value=@{success=$true;state=@{tick=$script:Tick}} }
                'rimworld_rimworld_play_for' {
                    if ($script:FailPlay) { return @{isError=$true;structuredContent=@{success=$false;message='fixture playback failure'}} }
                    Start-Sleep -Milliseconds 5
                    $script:Tick += 878; $script:ShotUtc=[datetime]::UtcNow; $value=@{success=$true;advancedTicks=878}
                }
                'rimworld_rimbridge_list_logs' {
                    $logRows = @()
                    foreach ($ship in @('Player ship','Enemy ship')) {
                        $script:Sequence++
                        $message="[DeltaV:Combat] test launched from '$ship'"
                        $now=$script:ShotUtc
                        $logRows += @{Sequence=$script:Sequence;EntryId="log$script:Sequence";Level='info';RepeatCount=1;TimestampUtc=$now.ToString('o');Message=$message}
                        "$($now.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss.fff')) INFO [Verse] $message" | Add-Content $script:PlayerLog
                    }
                    if ($script:PendingAttention) {
                        $message=if ($script:KnownAttention) { "Grammar unresolvable. Root 'r_deityType' DeityTypeMaker_RatkinKingdom memeConcept" } else { 'Unrelated unknown failure' }
                        $logRows += @{Level='error';RepeatCount=1;Message=$message;Sequence=999;StackTrace='fixture'}
                    }
                    $value=@{logs=$logRows}
                }
                default { $value=@{success=$true} }
            }
            return @{structuredContent=$value}
        }
        default { throw "Unexpected MCP tool: $Name" }
    }
}

$ok = Invoke-Suite
Require $ok 'Successful suite failed.'
Require ($script:StartCount -eq 1 -and $script:StopCount -eq 1) 'Multiple tests must share exactly one start and one outer stop.'
Require ($script:RunResult.tests.Count -eq 2) 'Both selected tests must execute.'
Require ($script:RunResult.tests[1].endTick - $script:RunResult.tests[1].startTick -eq 3600) 'Warmup must not enter the formal tick range.'

$script:Running=$true; $script:StopCount=0; $script:Tests=@('smoke')
$ok=Invoke-Suite
Require ($ok -and $script:StopCount -eq 0) 'Borrowed instance must remain open after success.'
$script:Running=$false; $script:KeepOpen=$true
$ok=Invoke-Suite
Require ($ok -and $script:Running -and $script:StopCount -eq 0) 'KeepOpen must retain a newly started instance.'
$script:KeepOpen=$false; $script:FailPlay=$true
$ok=Invoke-Suite
Require (-not $ok -and $script:Running -and $script:StopCount -eq 0) 'Failure must retain game and write needs-review.'
Require ($script:RunResult.status -eq 'needs-review') 'Failure status must be explicit.'

$script:FailPlay=$false; $script:PendingAttention=$true
$beforeCalls=$script:Calls.Count
try { $null=Invoke-GameTool 'rimworld_rimworld_play_for' @{}; throw 'Unknown attention was ignored.' } catch {
    Require ($_.Exception.Message -match 'requires review') 'Unknown attention must request review.'
}
Require (@($script:Calls | Select-Object -Skip $beforeCalls | Where-Object name -eq 'games_ack_attention').Count -eq 0) 'Do not automatically acknowledge unknown errors.'
$script:KnownAttention=$true
$beforeCalls=$script:Calls.Count
$null=Invoke-GameTool 'rimworld_rimworld_play_for' @{}
$recovery=@($script:Calls | Select-Object -Skip $beforeCalls)
Require (@($recovery | Where-Object name -eq 'games_ack_attention').Count -eq 1) 'Known error must use the official acknowledgement.'
Require (@($recovery | Where-Object { $_.arguments.tool -eq 'rimworld_rimworld_play_for' }).Count -eq 2) 'Retry only the blocked unexecuted call once.'

$state=@{playable=$true;longEventPending=$false;programState='Playing'}
$known=@(@{Level='error';RepeatCount=1;Message="Grammar unresolvable. Root 'r_deityType' DeityTypeMaker_RatkinKingdom memeConcept"})
Require (Test-KnownTextAttention @{totalUrgentEntries=1} $known $state) 'Known deity text error should be reviewable.'
Require (-not (Test-KnownTextAttention @{totalUrgentEntries=2} $known $state)) 'Missing urgent evidence must not be auto-acknowledged.'
Require (-not (Test-KnownTextAttention @{totalUrgentEntries=1} $known @{playable=$false})) 'Unplayable game must not be treated as harmless text error.'
Require (-not (Test-KnownTextAttention @{totalUrgentEntries=2} ($known + @{Level='error';RepeatCount=1;Message='NullReferenceException'}) $state)) 'Mixed errors must not be blanket acknowledged.'

# Parser regression: identical launch lines are separate native events, not deduplicated journal rows.
$fixtureDir=Join-Path $out 'parser'; $null=New-Item -ItemType Directory $fixtureDir
$base=[datetime]::Now.AddMinutes(-2)
@{tests=@(@{name='parser';mode='play';startTick=1;endTick=601;measurementStartUtc=$base.ToUniversalTime().ToString('o');measurementEndUtc=$base.AddSeconds(20).ToUniversalTime().ToString('o')})} | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $fixtureDir 'result.json')
$stamp=$base.AddSeconds(10).ToString('yyyy-MM-dd HH:mm:ss.fff')
@("$stamp INFO [Verse] [DeltaV:Combat] missile launched from 'Player ship'", "$stamp INFO [Verse] [DeltaV:Combat] missile launched from 'Player ship'", "$stamp INFO [Verse] [DeltaV:Performance] window=5.0s frames=300 ticks=300 fps=60.0 tps=60.0 speed=Normal tick=2.00/9.00ms controlVolley=1.00/3.00ms") | Set-Content (Join-Path $fixtureDir 'Player.log')
$summary=& "$PSScriptRoot/summarize.ps1" -RunDirectory $fixtureDir
Require ($summary.tests[0].playerLaunches -eq 2) 'Native repeated shots must both be counted.'
Require ($summary.tests[0].deltaVTickAverageMs -eq 2 -and $summary.tests[0].completeWindowTicks -eq 300) 'Nested stages must not inflate total tick CPU.'
Write-Output "PASS: syntax, shared lifecycle, borrowed/retained sessions, failure preservation, attention classification, warmup exclusion, native-log parsing. Artifacts: $out"
