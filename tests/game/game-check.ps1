<#
Starts the real game with Dynamic Maps and the client parts of src/ServerSettings, and looks in the log whether they work.
It has its own BepInEx folder in the temp directory. The plugins and settings of the SPT install are not touched.
Needs no server: the check is done while plugins load, then the game is closed.
    dotnet build src/ServerSettings/Patcher -c Release; dotnet build src/ServerSettings/Plugin -c Release
    dotnet build tests/game/probe -c Release
    pwsh tests/game/game-check.ps1
#>
param([string]$SptPath = 'H:\SPT5', [int]$TimeoutSeconds = 90)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$root = Join-Path ([IO.Path]::GetTempPath()) "server-settings-check-$PID"
$bep = "$root\BepInEx"
$expected = @(
    'PROBE loaded with bosses=false corner=BottomRight'                 # Written before Dynamic Maps read its file.
    'PROBE limited=3'                                                   # The rule says 9, the mod allows 0 to 3.
    'PROBE changed bosses=false corner=BottomLeft limited=3'            # The corner is a starting value.
    'PROBE late=7'
    'PROBE late changed=7'
)
$rules = @{
    Format = 1; Files = @()
    Settings = @(
        @{ File = 'com.mpstark.dynamicmaps.cfg'; Section = '2. Dynamic Markers'; Key = 'Show Boss Markers'; Value = 'false'; Always = $true; Round = 0 }
        @{ File = 'com.mpstark.dynamicmaps.cfg'; Section = '5. Mini-map'; Key = 'Mini-map position'; Value = 'BottomRight'; Always = $false; Round = 1 }
        @{ File = 'com.madmanbeavis.serversettings.probe.cfg'; Section = 'Probe'; Key = 'Limited'; Value = '9'; Always = $true; Round = 0 }
        @{ File = 'com.madmanbeavis.serversettings.probe.cfg'; Section = 'Probe'; Key = 'Late'; Value = '7'; Always = $true; Round = 0 }
    )
}

New-Item -ItemType Directory "$bep\plugins\ServerSettings", "$bep\patchers\ServerSettings", "$bep\config" | Out-Null
foreach ($part in 'core', 'interop', 'unity-libs', 'cache', 'patchers\sptushonka-prepatch.dll', 'plugins\sptushonka', 'plugins\mpstark-dynamicmaps', 'config\com.mpstark.dynamicmaps.cfg') {
    if (Test-Path "$SptPath\BepInEx\$part") { Copy-Item "$SptPath\BepInEx\$part" "$bep\$part" -Recurse }
}
Copy-Item "$repo\src\ServerSettings\Patcher\bin\Release\net10.0\ServerSettings.Patcher.dll" "$bep\patchers\ServerSettings"
Copy-Item "$repo\src\ServerSettings\Plugin\bin\Release\net10.0\ServerSettings.dll" "$bep\plugins\ServerSettings"
Copy-Item "$repo\tests\game\probe\bin\Release\net10.0\ServerSettings.Probe.dll" "$bep\plugins"
ConvertTo-Json $rules -Depth 4 | Set-Content "$bep\plugins\ServerSettings\rules.json"

$game = Start-Process "$SptPath\EscapeFromTarkov.exe" -WorkingDirectory $SptPath -PassThru -WindowStyle Minimized `
    -ArgumentList '--doorstop-target-assembly', "`"$bep\core\BepInEx.Unity.IL2CPP.dll`""
try {
    $end = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        Start-Sleep -Milliseconds 500
        $log = if (Test-Path "$bep\LogOutput.log") { Get-Content "$bep\LogOutput.log" -Raw } else { '' }
        $missing = @($expected | Where-Object { -not "$log".Contains($_) })
    } while ($missing -and -not $game.HasExited -and (Get-Date) -lt $end)
}
finally {
    if (-not $game.HasExited) { $game.Kill(); $game.WaitForExit(10000) | Out-Null }
}
"log: $bep\LogOutput.log"
Select-String "$bep\LogOutput.log" -Pattern 'PROBE|Server Settings|ServerSettings' | ForEach-Object Line
$notes = @(Select-String "$bep\LogOutput.log" -Pattern '"Limited" is set by the server').Count
if ($notes -gt 1) { $missing += "only one note about Limited, there are $notes" }
if ($missing) { $missing | ForEach-Object { "missing: $_" }; 'FAIL'; exit 1 } else { 'PASS' }
