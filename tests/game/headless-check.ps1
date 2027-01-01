<#
Runs the built panel with a test copy of an SPT server and two real headless clients on this computer: makes them over
the panel's routes, waits until Fika lists both, restarts SPT, ends one game, removes one client and closes the panel.
Needs Windows, a game of the same SPT version, 80 GB on an NTFS drive and about 8 GB of free memory. Takes some minutes.

Use a copy of a server, never one that people play on. Its Fika must listen on 127.0.0.1:6969 and have its webhook off.

    dotnet publish src/Manager.Web -c Release -o artifacts/panel
    pwsh tests/game/headless-check.ps1 -Server D:\test\server -Game D:\SPT5 -Folder D:\test\headless -Work D:\test\panel
#>
param(
    [Parameter(Mandatory)][string]$Server, [Parameter(Mandatory)][string]$Game,
    [Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory)][string]$Work,
    [int]$Port = 8095, [int]$CopyMinutes = 30,
    [switch]$KeepRunning) # Leaves the panel open, for a look at it or a raid.
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$dll = "$repo\artifacts\panel\Manager.Web.dll"
$failed = 0
function Check($text, $good) { if ($good) { "ok    $text" } else { $script:failed++; "FAIL  $text" } }
function Get-Shared { Get-ChildItem "$Folder\shared" -Recurse -File | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" } }
function Get-Games { Get-Process EscapeFromTarkov -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Folder\clients\*" } }
function Wait-For($what, $seconds, [scriptblock]$ask) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $seconds) {
        try { if (& $ask) { return Check "$what (after $([int]$watch.Elapsed.TotalSeconds) s)" $true } } catch { $last = $_.Exception.Message }
        if ($panel.HasExited) { break }
        Start-Sleep 1
    }
    Check "$what. $last" $false
}

$fika = Get-Content "$Server\user\mods\fika-server\assets\configs\fika.jsonc" -Raw
if ($fika -notmatch '"ip"\s*:\s*"127\.0\.0\.1"\s*,\s*"port"\s*:\s*6969') { throw 'This server does not listen on 127.0.0.1:6969 only. Is it a test copy?' }
if ($fika -notmatch '"webhook"\s*:\s*\{\s*"enabled"\s*:\s*false') { throw "Turn off Fika's webhook in the test copy first." }
if (Get-NetTCPConnection -State Listen -LocalPort 6969, $Port -ErrorAction SilentlyContinue) { throw "Port 6969 or $Port is in use." }

New-Item -ItemType Directory "$Work\data" -Force | Out-Null
@{ passwordHash = 'unused'; playerAddress = '127.0.0.1'; port = $Port; sptDir = $Server; ownsSpt = $false } | ConvertTo-Json | Set-Content "$Work\data\settings.json"
if (-not (Test-Path "$Work\data\mods.json")) { # As the setup page does when it takes over a server: the manager learns which files are Fika's.
    $files = @(Get-ChildItem "$Server\user\mods\fika-server" -Recurse -File | ForEach-Object {
        $path = $_.FullName.Substring("$Server\user\mods\".Length).Replace('\', '/')
        $own = $path -like '*.dll' -or $path -like 'fika-server/assets/database/*'
        @{ Path = $path; Sha256 = if ($own) { (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' } } })
    $version = (Get-Item "$Server\user\mods\fika-server\FikaServer.dll").VersionInfo.ProductVersion.Split('+')[0]
    ConvertTo-Json @(@{ ModId = 2357; Guid = ''; Name = 'Fika'; Version = $version; VersionId = 0; BuiltIn = $true; DependsOn = @(); ServerFiles = $files; ClientFiles = @() }) -Depth 5 |
        Set-Content "$Work\data\mods.json"
}
$password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(12))
$env:STANDALONE_DIR = $Work; $env:MANAGER_PASSWORD = $password
$panel = Start-Process dotnet "`"$dll`"" -WorkingDirectory $Work -WindowStyle Hidden -PassThru
$env:STANDALONE_DIR = $env:MANAGER_PASSWORD = $null

if ($KeepRunning) { "The panel is at http://localhost:$Port with the password $password (process $($panel.Id))." }
$api = "http://127.0.0.1:$Port/api"
function Post($path, $body = @{}) {
    Invoke-RestMethod "$api/$path" -Method Post -WebSession $web -Headers @{ 'X-Manager' = '1' } -ContentType 'application/json' -Body (ConvertTo-Json $body) -TimeoutSec 240
}
function Get-Page { Invoke-RestMethod "$api/headless" -WebSession $web }
function Get-Status { Invoke-RestMethod "$api/status" -WebSession $web }
function New-Client($name) { # Only Windows, so that nobody else can reach it.
    $page = Get-Page
    Post 'headless/create' @{ name = $name; place = 'windows'; address = '127.0.0.1'; port = $page.nextPort; startWithSpt = $true }
}
$web = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
try {
    Wait-For 'the panel answers' 60 { Post 'login' @{ password = $password }; $true }
    Wait-For 'the panel has started SPT' 240 { $s = Get-Status; -not $s.busy -and ($s.state -eq 'running' -or $s.lastError) }
    if ((Get-Status).state -ne 'running') { throw "SPT does not run. $((Get-Status).lastError)" }

    if (-not (Get-Page).copy.current) { $null = Post 'headless/game' @{ gameFolder = $Game; folder = $Folder } }
    Wait-For 'the game is copied' ($CopyMinutes * 60) { $copy = (Get-Page).copy; $copy.current -and -not $copy.copying -or $copy.error }
    if ((Get-Page).copy.error) { throw (Get-Page).copy.error }
    $before = Get-Shared

    foreach ($name in 'Check one', 'Check two') { if ($name -notin (Get-Page).clients.name) { $null = New-Client $name } }
    Wait-For 'both clients are connected' 300 { @((Get-Page).clients | Where-Object state -EQ 'ready').Count -eq 2 }
    if ($failed) { throw ((Get-Page).clients | Select-Object name, state, reason | ConvertTo-Json) }
    Check 'two games run' (@(Get-Games).Count -eq 2)

    $old = @(Get-Games).Id
    $null = Post 'server/restart'
    Check 'the games ended with SPT' (-not (Get-Games | Where-Object Id -In $old))
    Wait-For 'both are connected after a restart of SPT' 400 { @((Get-Page).clients | Where-Object state -EQ 'ready').Count -eq 2 }

    $one = @(Get-Games)[0]
    $one.Kill()
    Wait-For 'an ended game comes back' 300 { @((Get-Page).clients | Where-Object state -EQ 'ready').Count -eq 2 -and $one.Id -notin @(Get-Games).Id -and @(Get-Games).Count -eq 2 }

    $id = ((Get-Page).clients | Where-Object name -EQ 'Check two').id
    $null = Post 'headless/remove' @{ id = $id }
    Check 'one client is removed' (@((Get-Page).clients).Count -eq 1 -and @(Get-Games).Count -eq 1 -and -not (Test-Path "$Folder\clients\$($id.Replace('-', ''))"))
    Check 'the shared copy is unchanged' (-not (Compare-Object $before (Get-Shared)))
}
catch { Check "$($_.Exception.Message) $($_.ErrorDetails.Message)" $false }
finally {
    if ($KeepRunning -and -not $failed -and -not $panel.HasExited) { "The panel stays open (process $($panel.Id))." }
    elseif (-not $panel.HasExited) {
        # Ctrl+Break, as closing its window does. Only a program on the same console can send it, and that one ends too.
        $send = '$k = Add-Type -PassThru -Name K -MemberDefinition ''[DllImport("kernel32.dll")] public static extern bool FreeConsole(); [DllImport("kernel32.dll")] public static extern bool AttachConsole(uint id); [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);''; $null = $k::FreeConsole(); $null = $k::AttachConsole(ID); $null = $k::GenerateConsoleCtrlEvent(1, 0); Start-Sleep 2'.Replace('ID', $panel.Id)
        Start-Process pwsh '-NoProfile', '-EncodedCommand', ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($send))) -WindowStyle Hidden -Wait
        $closed = $panel.WaitForExit(90000)
        Check 'the panel closes' $closed
        Check 'nothing is left running' (-not (Get-Games) -and -not (Get-NetTCPConnection -State Listen -LocalPort 6969 -ErrorAction SilentlyContinue))
        if (-not $closed) { $panel.Kill($true) }
    }
}
if ($failed) { "FAIL ($failed)"; exit 1 }
'PASS'
