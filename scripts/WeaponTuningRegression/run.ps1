param([string]$GameRoot = 'D:/SteamLibrary/steamapps/common/RimWorld', [string]$DeltaVAssembly, [switch]$OutputAudit, [switch]$ShieldDurationAudit, [switch]$ThermalBalanceAudit, [switch]$RoleBalanceAudit, [switch]$EnergyImpulseAudit, [switch]$AutoWeaponAdaptationAudit, [string[]]$Case, [ValidateRange(1,2147483647)][int]$Jobs = 4)
$ErrorActionPreference = 'Stop'
$caseArgs = @("--jobs=$Jobs") + @(foreach ($name in $Case) { "--case=$name" })
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
if (!$DeltaVAssembly) { $DeltaVAssembly = "$repo/1.7/Assemblies/DeltaV.dll" }
$dotnet = "$repo/.local-tools/dotnet/dotnet.exe"
$sdk = Get-ChildItem "$repo/.local-tools/dotnet/sdk" -Directory | Sort-Object Name -Descending | Select-Object -First 1
$refs = Get-ChildItem "$repo/.local-tools/dotnet/packs/Microsoft.NETCore.App.Ref" -Directory | Sort-Object Name -Descending | Select-Object -First 1
$out = Join-Path $repo 'Source/obj/WeaponTuningRegression'
if (!($OutputAudit -or $ShieldDurationAudit -or $ThermalBalanceAudit -or $RoleBalanceAudit -or $EnergyImpulseAudit -or $AutoWeaponAdaptationAudit)) { $out = Join-Path $out ('Run-' + [guid]::NewGuid().ToString('N')) }
New-Item -ItemType Directory -Force $out | Out-Null
$lines = @('/nostdlib+', '/target:exe', '/optimize+', '/langversion:latest', ('/out:"' + "$out/WeaponTuningRegression.dll" + '"'))
$lines += Get-ChildItem "$($refs.FullName)/ref/net10.0" -Filter '*.dll' | ForEach-Object { '/r:"' + $_.FullName + '"' }
foreach ($path in @("$GameRoot/Assembly-CSharp.dll", "$GameRoot/UnityStubs.dll", "$GameRoot/Waylith.dll",
    "$GameRoot/Brutal.Core.Numerics.dll", $DeltaVAssembly, "$repo/References/REF/1.7/RimExodus.Maps.dll")) {
    Copy-Item -LiteralPath $path -Destination $out -Force
    $lines += '/r:"' + $path + '"'
}
$lines += Get-ChildItem $PSScriptRoot -Filter "*.cs" | ForEach-Object { '"' + $_.FullName + '"' }
if ($AutoWeaponAdaptationAudit) {
    # Audit the pure production resolver and the local report schema directly while impact physics comes from DeltaV.dll.
    $lines += '/nowarn:0436'
    $lines += '"' + (Join-Path $repo 'Source/Compatibility/AutoSpaceWeaponProfile.cs') + '"'
    $lines += '"' + (Join-Path $repo 'Source/Compatibility/AutoSpaceWeaponPolicy.cs') + '"'
    $lines += '"' + (Join-Path $repo 'Source/Compatibility/AutoSpaceAdaptationPolicy.cs') + '"'
}
$lines += '"' + "$repo/scripts/Shared/RegressionCaseRunner.cs" + '"'
$lines | Set-Content -LiteralPath "$out/build.rsp"
& $dotnet "$($sdk.FullName)/Roslyn/bincore/csc.dll" /noconfig "@$out/build.rsp"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
'{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' | Set-Content -LiteralPath "$out/WeaponTuningRegression.runtimeconfig.json"
if ($AutoWeaponAdaptationAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --auto-weapon-adaptation-audit @caseArgs
} elseif ($EnergyImpulseAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --energy-impulse-audit @caseArgs
} elseif ($RoleBalanceAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --role-balance-audit @caseArgs
} elseif ($ThermalBalanceAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --thermal-balance-audit @caseArgs
} elseif ($ShieldDurationAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --shield-duration-audit @caseArgs
} elseif ($OutputAudit) {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo --output-audit @caseArgs
} else {
    & $dotnet "$out/WeaponTuningRegression.dll" $GameRoot $repo @caseArgs
}
exit $LASTEXITCODE
