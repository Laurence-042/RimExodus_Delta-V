param(
    [string]$GameRoot = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [ValidateSet('Core','Full')][string]$Group = 'Core',
    [ValidateSet('none','load-error','missing-dependency','missing-resource','input-mutation','timeout','missing-report')][string]$Fault = 'none',
    [string]$RunName = ('native-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$game=[IO.Path]::GetFullPath($GameRoot)
$base=Join-Path $repo 'Source/obj/RigidGeometryExperiment/CombatRuntime'
if($RunName -notmatch '^[A-Za-z0-9_-]+$' -or $RunName -eq 'isolation'){throw 'Invalid run name.'}
$report=Join-Path $base $RunName
$executionRoot='C:\ProgramData\RimExodusDeltaVBench'
$run=Join-Path (Join-Path $executionRoot 'runs') $RunName
if(Test-Path -LiteralPath $report){throw "Historical report will not be overwritten: $report"}
if(Test-Path -LiteralPath $run){throw "Historical output will not be overwritten: $run"}
$identity=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $base 'isolation/identity.json') -Raw | ConvertFrom-Json
$protection=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $base 'isolation/protected.json') -Raw | ConvertFrom-Json
if($identity.sid -ne $protection.sid -or $protection.gameRoot -ne $game){throw 'Installation protection has not completed.'}
$sdk=Join-Path $repo '.local-tools/dotnet/dotnet.exe'
$controller=Join-Path $PSScriptRoot 'CombatRuntimeProcess.ps1'
$workshop=[IO.Path]::GetFullPath((Join-Path $game '../../workshop/content/294100'))
$framework=[IO.Path]::GetFullPath((Join-Path $repo '../RimExodusFramework'))
$modSources=[ordered]@{Harmony=(Join-Path $workshop '2009463077'); Test=(Join-Path $PSScriptRoot 'CombatRuntimeMod')}
if($Group -eq 'Full'){
    $modSources['ASF']=Join-Path $workshop '3033901359'
    $modSources['REF']=$framework
    $modSources['LaunchEmpty']=Join-Path $workshop '3532333408'
    $modSources['DeltaV']=$repo
}
function Write-Json([string]$Path,$Value){$Value | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $Path -Encoding UTF8}
function Assert-NoLinkedAncestors([string]$Path){
    $directory=[IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
    while($null -ne $directory){
        if(!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Missing or linked directory: $($directory.FullName)"}
        $directory=$directory.Parent
    }
}
function Get-Tree([string]$Root){
    $item=Get-Item -LiteralPath $Root -Force
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Frozen input root is a link: $Root"}
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($item.FullName)
    $item
    while($stack.Count){
        foreach($child in Get-ChildItem -LiteralPath $stack.Pop() -Force){
            $child
            if($child.PSIsContainer -and !($child.Attributes -band [IO.FileAttributes]::ReparsePoint)){$stack.Push($child.FullName)}
        }
    }
}
function Copy-Tree([string]$Source,[string]$Destination){
    foreach($item in Get-Tree $Source){
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Frozen input contains a link: $($item.FullName)"}
        $target=$Destination+$item.FullName.Substring($Source.TrimEnd('\').Length)
        if($item.PSIsContainer){$null=New-Item -ItemType Directory -Path $target -Force}
        else{Copy-Item -LiteralPath $item.FullName -Destination $target}
    }
}
function Hash-Tree([string]$Root){
    $table=@{}
    foreach($item in Get-Tree $Root){
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Hash input contains a link: $($item.FullName)"}
        if(!$item.PSIsContainer){$table[$item.FullName]=(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash}
    }
    $table
}
function Check-Hashes($Table){
    foreach($path in $Table.Keys){
        if(!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Table[$path]){throw "Input changed: $path"}
    }
}
function Add-SourceHashes([string]$Root,[hashtable]$Table){
    foreach($file in Get-ChildItem -LiteralPath $Root -File){
        if($file.Extension -in @('.cs','.csproj','.props','.targets','.ps1','.xml')){
            $Table[$file.FullName]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    foreach($directory in Get-ChildItem -LiteralPath $Root -Directory | Where-Object {$_.Name -notin @('obj','bin')}){
        if($directory.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Source input is a link: $($directory.FullName)"}
        Add-SourceHashes $directory.FullName $Table
    }
}
function Get-PlayerState {
    $root=Join-Path $env:USERPROFILE 'AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios'
    $table=@{}
    foreach($folder in @('Config','Logs')){
        $path=Join-Path $root $folder
        $table["directory:$path"]=[string](Test-Path -LiteralPath $path)
        if(Test-Path -LiteralPath $path){$hashes=Hash-Tree $path; foreach($key in $hashes.Keys){$table[$key]=$hashes[$key]}}
    }
    foreach($name in @('Player.log','Player-prev.log')){
        $path=Join-Path $root $name
        $table[$path]=if(Test-Path -LiteralPath $path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}else{'absent'}
    }
    $table
}
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $controller -Action PrepareDirectory -GameRoot $game
if($LASTEXITCODE -ne 0){throw 'Dedicated execution directory is not ready.'}
Assert-NoLinkedAncestors (Join-Path $executionRoot 'runs')
Assert-NoLinkedAncestors $base
$null=New-Item -ItemType Directory -Path $report
$null=New-Item -ItemType Directory -Path $run
foreach($folder in @('game','output','userdata/Config')){$null=New-Item -ItemType Directory -Path (Join-Path $run $folder)}
$stage='freeze'
$playerBefore=$null
$inputs=$null
$sourceInputs=$null
$status=@{passed=$false; runId=$RunName; stage=$stage; group=$Group; fault=$Fault; completeCombat=$false; executionRoot=$run; reportRoot=$report}
Push-Location $repo
try{
    $sourceInputs=@{}
    foreach($source in @("$repo/Source","$repo/build",$PSScriptRoot,"$repo/About","$repo/Common","$repo/1.6")){Add-SourceHashes $source $sourceInputs}
    if($Group -eq 'Full'){foreach($source in @("$framework/Source","$framework/build")){Add-SourceHashes $source $sourceInputs}}
    Write-Json "$run/source-inputs.json" $sourceInputs
    if($Group -eq 'Full'){
        # Same command as just build, including REF preparation and real 1.7 development output.
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File build/Build.ps1 -Version 1.7 *> "$run/output/build.log"
        if($LASTEXITCODE -ne 0){throw 'Standard 1.7 build failed.'}
        & $sdk build Source/DeltaV.csproj -c Release --no-incremental -p:RimWorldVersion=1.7 -p:UseSharedCompilation=false -p:NuGetAudit=false *> "$run/output/rebuild.log"
        if($LASTEXITCODE -ne 0){throw 'Source rebuild failed.'}
    }
    & $sdk build scripts/RigidGeometryExperiment/CombatRuntimeMod/CombatRuntimeMod.csproj -c Release --no-incremental -p:UseSharedCompilation=false *> "$run/output/test-mod-build.log"
    if($LASTEXITCODE -ne 0){throw 'Test Mod build failed.'}
    $snapshot=Join-Path $run 'game'
    # Copy original apphost, deps, runtimeconfig, CLR and packs byte-for-byte. No custom entry.
    foreach($file in Get-ChildItem -LiteralPath $game -File -Force){
        if($file.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Linked game input: $($file.FullName)"}
        Copy-Item -LiteralPath $file.FullName -Destination $snapshot
    }
    foreach($folder in @('Data','RimWorld_Data','runtimes','MonoBleedingEdge','vulkan')){
        $source=Join-Path $game $folder
        if(Test-Path -LiteralPath $source){Copy-Tree $source (Join-Path $snapshot $folder)}
    }
    $modRoot=Join-Path $snapshot 'Mods'
    $null=New-Item -ItemType Directory -Path $modRoot
    $folders=@('About','Assemblies','Defs','Patches','Textures','Languages','Sounds','Shaders','Bundles','Common','1.4','1.5','1.6','1.7')
    foreach($entry in $modSources.GetEnumerator()){
        $target=Join-Path $modRoot $entry.Key
        $null=New-Item -ItemType Directory -Path $target
        foreach($folder in $folders){
            $source=Join-Path $entry.Value $folder
            if(Test-Path -LiteralPath $source){Copy-Tree $source (Join-Path $target $folder)}
        }
        $loadFolders=Join-Path $entry.Value 'LoadFolders.xml'
        if(Test-Path -LiteralPath $loadFolders){Copy-Item -LiteralPath $loadFolders -Destination $target}
    }
    $null=New-Item -ItemType Directory -Path "$modRoot/Test/Assemblies" -Force
    Copy-Item -LiteralPath "$repo/Source/obj/RigidGeometryExperiment/CombatRuntimeMod/bin/DeltaV.CombatRuntime.Tests.dll" -Destination "$modRoot/Test/Assemblies"
    $ids=@('brrainz.harmony','ludeon.rimworld','ludeon.rimworld.odyssey','rimexodus.deltav.combatruntime.tests')
    if($Group -eq 'Full'){
        foreach($name in @('ASF','REF','LaunchEmpty','DeltaV')){
            [xml]$xml=Get-Content -Encoding UTF8 -LiteralPath "$modRoot/$name/About/About.xml"
            $ids+=$xml.ModMetaData.packageId.ToLowerInvariant()
        }
    }
    $config='<ModsConfigData><version>1.7</version><activeMods>'+ (($ids | ForEach-Object {"<li>$_</li>"}) -join '')+'</activeMods><knownExpansions><li>ludeon.rimworld.royalty</li><li>ludeon.rimworld.ideology</li><li>ludeon.rimworld.biotech</li><li>ludeon.rimworld.anomaly</li><li>ludeon.rimworld.odyssey</li></knownExpansions></ModsConfigData>'
    [IO.File]::WriteAllText("$run/userdata/Config/ModsConfig.xml",$config)
    Copy-Item -LiteralPath $controller -Destination "$run/controller.ps1"
    $inputs=Hash-Tree $snapshot
    $runtime=Get-Content -Encoding UTF8 -LiteralPath "$snapshot/RimWorld.runtimeconfig.json" -Raw | ConvertFrom-Json
    $manifest=@{runId=$RunName; runRoot=$run; gameRoot=$snapshot; group=$Group; fault=$Fault; sid=$identity.sid; profile=''; modIds=$ids; inputs=$inputs; runtimeVersion=$runtime.runtimeOptions.includedFrameworks[0].version}
    Write-Json "$run/manifest.json" $manifest
    $protectedPaths=@(Get-Tree $game | ForEach-Object FullName)
    Write-Json "$run/request.json" @{sid=$identity.sid; playerProfile=$env:USERPROFILE; snapshotExe="$snapshot/RimWorld.exe"; protectedPaths=$protectedPaths; fault=$Fault}
    $stage='process-isolation'
    $playerBefore=Get-PlayerState
    Write-Json "$run/player-before.json" $playerBefore
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $controller -Action Probe -RunRoot $run -GameRoot $game *> "$run/output/probe-controller.log"
    if($LASTEXITCODE -ne 0){throw 'Process-isolation gate failed; native game was not launched.'}
    $probe=Get-Content -Encoding UTF8 -LiteralPath "$run/output/isolation.json" -Raw | ConvertFrom-Json
    if(!$probe.passed){throw 'Isolation report failed.'}
    $manifest.profile=$probe.profile
    Write-Json "$run/manifest.json" $manifest
    $stage='native-boot'
    switch($Fault){
        'missing-dependency' {Remove-Item -LiteralPath "$modRoot/Harmony/About/About.xml"}
        'missing-resource' {Remove-Item -LiteralPath "$snapshot/Assets.zip"}
        'input-mutation' {Add-Content -LiteralPath "$modRoot/Test/About/About.xml" -Value '<!-- fault probe -->'}
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $controller -Action Run -RunRoot $run -GameRoot $game *> "$run/output/native-controller.log"
    if($LASTEXITCODE -ne 0){throw 'Native process failed or returned no report.'}
    $checks=Get-Content -Encoding UTF8 -LiteralPath "$run/output/checks.json" -Raw | ConvertFrom-Json
    if(!$checks.passed -or $checks.runId -ne $RunName -or !$checks.bootCompleted){throw 'Native startup/definition check failed.'}
    $log="$run/output/native-logs/Logs/Player.log"
    if(!(Test-Path -LiteralPath $log)){throw 'Native log missing; early startup cannot be certified.'}
    $errors=@(Select-String -LiteralPath $log -Pattern '^\d{4}-\d\d-\d\d .+ (ERROR| CRIT) ')
    if($errors.Count){throw "Native startup log contains $($errors.Count) error/critical entries."}
    if($Fault -ne 'none'){throw 'Fault probe unexpectedly reached successful completion.'}
    $status.passed=$true
}catch{
    $status.error=$_.ToString()
    Write-Host $_
}finally{
    try {
        $status.stage=$stage
        $integrity=@{passed=$true; checks=@(); errors=@()}
        foreach($entry in @(@{name='frozen'; table=$inputs},@{name='source'; table=$sourceInputs})){
            if($null -eq $entry.table){continue}
            try {Check-Hashes $entry.table; $integrity.checks+=@{name=$entry.name; count=$entry.table.Count}}
            catch {$integrity.passed=$false; $integrity.errors+=$_.ToString()}
        }
        Write-Json "$run/output/input-integrity.json" $integrity
        if(!$integrity.passed){$status.passed=$false; $status.integrityErrors=$integrity.errors}
        if($null -ne $playerBefore){
            $playerAfter=Get-PlayerState
            $unchanged=$playerBefore.Count -eq $playerAfter.Count
            foreach($key in $playerBefore.Keys){if(!$playerAfter.ContainsKey($key) -or $playerBefore[$key] -ne $playerAfter[$key]){$unchanged=$false}}
            Write-Json "$run/output/player-paths.json" @{unchanged=$unchanged; before=$playerBefore; after=$playerAfter}
            if(!$unchanged){$status.passed=$false; $status.playerPathError='Player config/log paths changed during test.'}
        }
    }catch{
        $status.passed=$false; $status.finalizationError=$_.ToString()
    }finally{
        try {
            Write-Json "$run/status.json" $status
            Assert-NoLinkedAncestors $run
            Assert-NoLinkedAncestors $report
            foreach($file in Get-ChildItem -LiteralPath $run -File -Force){
                if($file.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Report source is a link: $($file.FullName)"}
                Copy-Item -LiteralPath $file.FullName -Destination $report
            }
            foreach($folder in @('output','userdata')){Copy-Tree (Join-Path $run $folder) (Join-Path $report $folder)}
        }finally{Pop-Location}
    }
}
if(!$status.passed){exit 1}
Write-Host "Native environment/definitions gate passed: $report (execution: $run)"
