param([string[]]$Case, [ValidateRange(1,2147483647)][int]$Jobs = 4)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$dotnet = Join-Path $repo '.local-tools/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$out = Join-Path $repo ('Source/obj/FoundationTopologyRegression/Run-' + [guid]::NewGuid().ToString('N'))
$caseArgs = @("--jobs=$Jobs") + @(foreach ($name in $Case) { "--case=$name" })
& $dotnet run --artifacts-path $out --project "$PSScriptRoot/FoundationTopologyRegression.csproj" -c Release -- @caseArgs
exit $LASTEXITCODE
