
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Setup,
    [string]$SourceWeb = (Join-Path $PSScriptRoot '..\..\src\SkillSync.Daemon\wwwroot')
)

$ErrorActionPreference = 'Stop'
$setupPath = (Resolve-Path -LiteralPath $Setup).Path
if ((Get-Item -LiteralPath $setupPath).VersionInfo.ProductName.Trim() -ne 'SkillDial Setup Smoke Test') {
    throw 'Build the test-identity installer with -TestPackage -OutputDirectory dist/setup-test.'
}
$SourceWeb = (Resolve-Path -LiteralPath $SourceWeb).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('skilldial-setup-test-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $work 'SkillDial'
$testHome = Join-Path $work 'home'
[IO.Directory]::CreateDirectory($testHome) | Out-Null

function Run-Setup($file, $argsToPass) {
    $proc = Start-Process -FilePath $file -ArgumentList $argsToPass -Wait -PassThru -WindowStyle Hidden
    if ($proc.ExitCode -ne 0) { throw "Setup operation failed ($($proc.ExitCode))." }
}

function Assert-Payload {
    $manifest = Get-Content -LiteralPath (Join-Path $install 'install-manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.files.Count -lt 20) { throw 'The manifest is incomplete.' }
    foreach ($file in $manifest.files) {
        $path = Join-Path $install $file.path
        if ((Get-FileHash -LiteralPath $path).Hash -ne $file.sha256) { throw "Installed hash mismatch: $($file.path)." }
    }
    $expected = @(Get-ChildItem -LiteralPath $SourceWeb -File -Recurse)
    $web = Join-Path $install 'wwwroot'
    if (@(Get-ChildItem -LiteralPath $web -File -Recurse).Count -ne $expected.Count) { throw 'Incorrect installed web file count.' }
    foreach ($file in $expected) {
        $relative = $file.FullName.Substring($SourceWeb.Length).TrimStart('\','/')
        if ((Get-FileHash -LiteralPath (Join-Path $web $relative)).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Installed web asset differs from source: $relative."
        }
    }
}

$flags = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOICONS',"/DIR=""$install""")
$daemon = $null
$plantedRun = $null
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
# The test package's uninstall cleanup runs with --home of this variable. Inno expands it when setup INSTALLS (the
# uninstall entry is recorded then), so it must be set before the first setup run.
$env:SKILLDIAL_SMOKE_HOME = $testHome
try {
    Run-Setup $setupPath $flags
    Assert-Payload
    $exe = Join-Path $install 'SkillDial.exe'
    $marker = Join-Path $install 'user-data-marker.txt'
    Set-Content -LiteralPath $marker -Value 'Keep user files'
    $symbols = 'SkillDial.pdb', 'SkillDial.Core.pdb'
    foreach ($symbol in $symbols) { Set-Content -LiteralPath (Join-Path $install $symbol) -Value 'Legacy symbols' }
    $damaged = Join-Path $install 'wwwroot\index.html'
    Set-Content -LiteralPath $damaged -Value 'Simulate a damaged earlier web asset'
    Run-Setup $setupPath $flags
    Assert-Payload
    foreach ($symbol in $symbols) {
        if (Test-Path -LiteralPath (Join-Path $install $symbol)) { throw "Upgrade left $symbol behind." }
    }
    if (-not (Test-Path -LiteralPath $marker)) { throw 'Upgrade lost an unowned file.' }

    $daemon = Start-Process -FilePath $exe -ArgumentList 'daemon','--background','--port','0','--home',('"' + $testHome + '"') -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $listener = Get-NetTCPConnection -OwningProcess $daemon.Id -State Listen -ErrorAction SilentlyContinue |
            Where-Object LocalAddress -eq '127.0.0.1' | Select-Object -First 1
        if ($listener) { break }
        if ($daemon.HasExited) { throw "The installed daemon exited ($($daemon.ExitCode))." }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $listener) { throw 'The installed daemon did not start its local listener.' }
    $response = Invoke-WebRequest -Uri "http://127.0.0.1:$($listener.LocalPort)/" -UseBasicParsing -TimeoutSec 10
    if ($response.StatusCode -ne 200 -or $response.Content -notmatch 'explore-screen') { throw 'The installed application did not serve the Workbench.' }

    # Registrations the uninstaller must clean up, in the test's own home: MCP entries that launch this copy, next to
    # one that launches another SkillDial copy (which must stay) and unrelated servers and settings.
    $elsewhere = 'C:\Elsewhere\SkillDial\SkillDial.exe'
    $claudeCode = Join-Path $testHome '.claude.json'
    $gemini = Join-Path $testHome '.gemini\settings.json'
    $codex = Join-Path $testHome '.codex\config.toml'
    foreach ($folder in @((Split-Path $gemini), (Split-Path $codex))) { [IO.Directory]::CreateDirectory($folder) | Out-Null }
    @{ theme = 'dark'; mcpServers = @{ github = @{ command = 'gh' }; skilldial = @{ command = $exe; args = @('mcp-stdio') } } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $claudeCode -Encoding utf8
    @{ mcpServers = @{ skilldial = @{ command = $elsewhere; args = @('mcp-stdio') } } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $gemini -Encoding utf8
    $tomlExe = $exe.Replace('\', '\\')
    Set-Content -LiteralPath $codex -Encoding utf8 -Value "[mcp_servers.node_repl]`ncommand = `"node`"`n`n[mcp_servers.skilldial]`ncommand = `"$tomlExe`"`nargs = [`"mcp-stdio`"]`n"

    # The sign-in entry lives in the real HKCU. Plant one for this copy only when the machine has none (CI); on a
    # machine with its own SkillDial entry, prove instead that uninstalling this copy leaves that entry untouched.
    $ownRun =(Get-ItemProperty -LiteralPath $runKey -Name 'SkillDial' -ErrorAction SilentlyContinue).SkillDial
    if (-not $ownRun) {
        # Some CI runner profiles have no Run key at all; a normal Windows profile always has it.
        if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey | Out-Null }
        $plantedRun = '"' + $exe + '" --background --port 45880'
        New-ItemProperty -LiteralPath $runKey -Name 'SkillDial' -Value $plantedRun -PropertyType String -Force | Out-Null
    }
    # Every other SkillDial process (for example the user's own app) must survive this uninstall.
    $others = @(Get-Process -Name 'SkillDial' -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $daemon.Id })

    # Uninstall while the app is still running: the cleanup step must stop it so its files can be deleted.
    $uninstall =Get-ChildItem -LiteralPath $install -Filter 'unins*.exe' | Select-Object -First 1
    Run-Setup $uninstall.FullName @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
    if (-not $daemon.WaitForExit(15000)) { throw 'Uninstall left the running application in place.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Test-Path -LiteralPath $exe) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (Test-Path -LiteralPath $exe) { throw 'Uninstall left the executable in place.' }
    if (-not (Test-Path -LiteralPath $marker)) { throw 'Uninstall removed an unowned file.' }
    foreach ($other in $others) {
        if ((Get-Process -Id $other.Id -ErrorAction SilentlyContinue) -eq $null) { throw "Uninstall stopped another SkillDial process ($($other.Id))." }
    }
    $run = (Get-ItemProperty -LiteralPath $runKey -Name 'SkillDial' -ErrorAction SilentlyContinue).SkillDial
    if ($ownRun -and $run -ne $ownRun) { throw "Uninstall changed another copy's sign-in entry." }
    if (-not $ownRun -and $run) { throw 'Uninstall left the sign-in entry of this copy.' }
    Write-Host $(if ($ownRun) { "Sign-in entry: this machine's own SkillDial entry was left untouched." }
        else { "Sign-in entry: the entry planted for this copy was removed (clean machine)." })
    $claudeServers = (Get-Content -LiteralPath $claudeCode -Raw | ConvertFrom-Json).mcpServers
    if ($claudeServers.skilldial) { throw 'Uninstall left the Claude Code MCP entry of this copy.' }
    if (-not $claudeServers.github) { throw 'Uninstall removed an unrelated Claude Code MCP server.' }
    $codexText = Get-Content -LiteralPath $codex -Raw
    if ($codexText -match '\[mcp_servers\.skilldial\]') { throw 'Uninstall left the Codex MCP entry of this copy.' }
    if ($codexText -notmatch '\[mcp_servers\.node_repl\]') { throw 'Uninstall removed an unrelated Codex MCP server.' }
    if ((Get-Content -LiteralPath $gemini -Raw | ConvertFrom-Json).mcpServers.skilldial.command -ne $elsewhere) {
        throw "Uninstall removed the MCP entry of another SkillDial copy."
    }
    Write-Host 'Setup install, asset verification, repair, startup, running-app uninstall and registration cleanup passed.'
}
finally {
    Remove-Item Env:SKILLDIAL_SMOKE_HOME -ErrorAction SilentlyContinue
    if ($daemon -and -not $daemon.HasExited) { Stop-Process -Id $daemon.Id; $daemon.WaitForExit() }
    if ($plantedRun -and (Get-ItemProperty -LiteralPath $runKey -Name 'SkillDial' -ErrorAction SilentlyContinue).SkillDial -eq $plantedRun) {
        Remove-ItemProperty -LiteralPath $runKey -Name 'SkillDial'
    }
    $resolved = [IO.Path]::GetFullPath($work)
    if ((Split-Path -Parent $resolved) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and
        (Split-Path -Leaf $resolved) -match '^skilldial-setup-test-[a-f0-9]{32}$' -and (Test-Path -LiteralPath $resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
