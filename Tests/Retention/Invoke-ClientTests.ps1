#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$SPTPath,
    [Parameter(Mandatory)][string]$ClientAssembly,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_.-]+$')][string]$PluginId,
    [Parameter(Mandatory)][string]$Scenario,
    [ValidatePattern('^[a-zA-Z0-9_.-]+$')][string]$TestAssemblyName = 'Retention.Tests',
    [string[]]$Companion = @()
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SPTPath).Path
$scenarioFile = (Get-Item -LiteralPath $Scenario).FullName
$assembly = Get-Item -LiteralPath $ClientAssembly
$project = Split-Path (Split-Path $scenarioFile)
$parent = (New-Item -ItemType Directory -Path (Join-Path $project 'obj') -Force).FullName
$copy = (New-Item -ItemType Directory -Path (Join-Path $parent "retention-$([guid]::NewGuid().ToString('N'))")).FullName
$plugins = Join-Path $copy 'BepInEx\plugins'
$report = Join-Path $copy 'retention.txt'
$loader = Join-Path $copy 'BepInEx\LogOutput.log'

function Read-ProbeLog([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return '' }
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

try {
    # A fresh client for this build only. Never copy profiles, launcher settings,
    # user plugins or prior reports. These are the files needed by the boot scene.
    $inputs = @(
        'EscapeFromTarkov.exe','UnityPlayer.dll','GameAssembly.dll','baselib.dll','winhttp.dll','version.dll',
        'dstorage.dll','dstoragecore.dll','D3D12','doorstop_config.ini','dotnet'
        foreach ($name in 'il2cpp_data','Resources','Plugins','boot.config','app.info','globalgamemanagers',
            'globalgamemanagers.assets','level0','sharedassets0.assets','ScriptingAssemblies.json','RuntimeInitializeOnLoads.json') {
            "EscapeFromTarkov_Data\$name"
        }
        'BepInEx\core','BepInEx\interop','BepInEx\patchers','BepInEx\plugins\sptushonka'
    )
    foreach ($relative in $inputs) {
        $destination = Split-Path (Join-Path $copy $relative)
        $null = New-Item -ItemType Directory -Path $destination -Force
        Copy-Item -LiteralPath (Join-Path $source $relative) -Destination $destination -Recurse -Force
    }
    $null = New-Item -ItemType Directory -Path "$copy\BepInEx\config" -Force
    Set-Content -LiteralPath "$copy\BepInEx\config\BepInEx.cfg" -Value @(
        '[IL2CPP]', 'UpdateInteropAssemblies = false', '[Logging.Console]', 'Enabled = false',
        '[Logging.Disk]', 'Enabled = true', 'LogLevels = Fatal, Error, Warning, Message, Info'
    )
    Copy-Item -LiteralPath $assembly.FullName -Destination $plugins
    foreach ($file in $Companion) { Copy-Item -LiteralPath $file -Destination $plugins }

    # Compile against the selected build, outside the plugin and release targets.
    $sdk = (dotnet --list-sdks | Where-Object { $_ -match '^10\.' } | Select-Object -Last 1) -replace '^([^ ]+) \[([^\]]+)\]$', '$2\$1'
    if (!$sdk) { throw 'Install the .NET 10 SDK to run the client tests.' }
    $packs = Join-Path (Split-Path (Split-Path $sdk)) 'packs\Microsoft.NETCore.App.Ref'
    $pack = Get-ChildItem -LiteralPath $packs -Directory -Filter '10.*' | Sort-Object { [version]$_.Name } | Select-Object -Last 1
    $refs = @(Get-ChildItem -LiteralPath "$($pack.FullName)\ref\net10.0" -Filter '*.dll' | ForEach-Object { "/reference:$($_.FullName)" })
    foreach ($name in 'BepInEx.Core','BepInEx.Unity.IL2CPP','0Harmony','Il2CppInterop.Runtime','Il2CppInterop.Common') {
        $refs += "/reference:$copy\BepInEx\core\$name.dll"
    }
    foreach ($name in 'UnityEngine.CoreModule','UnityEngine','Il2Cppmscorlib','Assembly-CSharp','Assembly-CSharp-firstpass',
        'Comfort','BSG.GameSettings','ItemComponent.Types','ItemTemplate.Types','PlayerEnums','Sirenix.Serialization',
        'UnityEngine.UI','UnityEngine.UIModule','Unity.TextMeshPro','Diz.Jobs','CoreServices','UnityEngine.IMGUIModule','Comfort.Unity') {
        $refs += "/reference:$copy\BepInEx\interop\$name.dll"
    }
    $refs += "/reference:$plugins\sptushonka\SPTushonka.Reflection.dll"
    $refs += "/reference:$plugins\$($assembly.Name)"
    $target = Join-Path $copy 'TestTarget.cs'
    Set-Content -LiteralPath $target -Value ('internal static class TestTarget { internal const string Id = "' + $PluginId + '"; }')
    dotnet "$sdk\Roslyn\bincore\csc.dll" /unsafe /nologo /nowarn:1701 /nullable:enable /nostdlib+ /target:library "/out:$plugins\$TestAssemblyName.dll" @refs $target "$PSScriptRoot\ClientProbe.cs" "$PSScriptRoot\Retention.cs" $scenarioFile
    if ($LASTEXITCODE) { throw "Could not compile the $PluginId retention tests." }

    $client = Start-Process "$copy\EscapeFromTarkov.exe" -WorkingDirectory $copy -WindowStyle Hidden -PassThru -ArgumentList '-batchmode','-nographics','-retention-tests','-logFile','unity.log'
    try {
        $deadline = [datetime]::UtcNow.AddSeconds(120)
        do {
            Start-Sleep -Milliseconds 300
            $result = Read-ProbeLog $report
            $log = Read-ProbeLog $loader
            if ($result -match '(?m)^FAILED$' -or $client.HasExited) { break }
            if ($log -match 'Chainloader startup complete') { break }
        } while ([datetime]::UtcNow -lt $deadline)
        # The chainloader runs plugins synchronously. Read once more after it finishes.
        $result = Read-ProbeLog $report
        if ($result -notmatch '(?m)^COMPLETE$' -or $log -notmatch 'Chainloader startup complete' -or
            $log -match 'Native crash|During invoking native->managed trampoline|Unhandled exception, the process is ending|Error loading plugin') {
            throw "Client retention tests failed for $PluginId. $result"
        }
        $result.TrimEnd()
    } finally {
        if (!$client.HasExited) { $client.Kill(); $client.WaitForExit() }
        $client.Dispose()
    }
} finally {
    $resolved = (Resolve-Path -LiteralPath $copy).Path
    if ((Split-Path $resolved) -cne $parent -or (Split-Path $resolved -Leaf) -cnotmatch '^retention-[a-f0-9]{32}$' -or
        (Get-Item -LiteralPath $resolved).LinkType) { throw 'Unexpected disposable client path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
