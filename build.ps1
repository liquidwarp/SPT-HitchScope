param(
    [string]$SPTPath,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$InstallMod,
    [switch]$Test,
    [switch]$PackageRelease
)

$ErrorActionPreference = 'Stop'
if (-not $PSBoundParameters.ContainsKey('SPTPath')) {
    $SPTPath = dotnet msbuild "$PSScriptRoot\Directory.Build.props" -getProperty:SPTPath
    if ($LASTEXITCODE) { throw 'Could not read SPTPath from MSBuild.' }
}
if (-not $SPTPath) { throw 'Pass -SPTPath or define SPTPath in SPT.5.0.local.props above the repository.' }
if (-not (Test-Path -LiteralPath "$SPTPath\BepInEx\interop\UnityEngine.CoreModule.dll")) {
    throw 'Missing BepInEx/interop/UnityEngine.CoreModule.dll in the selected installation.'
}

$buildArgs = @(
    "$PSScriptRoot\HitchScope.slnx", '-c', $Configuration
    "-p:SPTPath=$((Resolve-Path -LiteralPath $SPTPath).Path)"
    "-p:InstallMod=$($InstallMod.IsPresent)"
    "-p:PackageRelease=$($PackageRelease.IsPresent)"
    '-p:NuGetAudit=false', '-tl:off'
)
dotnet build @buildArgs
if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }
if ($Test) {
    dotnet run --project "$PSScriptRoot\Tests\RecorderTests.csproj" -c $Configuration -p:NuGetAudit=false "-p:SPTPath=$((Resolve-Path -LiteralPath $SPTPath).Path)"
    if ($LASTEXITCODE) { throw "Recorder tests failed ($LASTEXITCODE)" }
    & "$PSScriptRoot/Tests/Retention/Invoke-ClientTests.ps1" -SPTPath $SPTPath `
        -ClientAssembly "$PSScriptRoot/bin/$Configuration/net10.0/Liquidwarp-HitchScope.dll" `
        -PluginId '000.net.liquidwarp.hitchscope' -Scenario "$PSScriptRoot/Tests/ClientRetentionTests.cs"
}
