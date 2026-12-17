<#
.SYNOPSIS
    Helper for the manual cold-install test of a published SkillHub release on a temporary, empty Windows account.

.DESCRIPTION
    Run it inside the temporary account, never in your own:
        powershell -ExecutionPolicy Bypass -File C:\Users\Public\SkillHubColdTest\ColdTest.ps1 -Step Seed
    Steps:
        Seed     Writes a few generic demo skills into ~/.claude/skills and ~/.agents/skills (one duplicate, one
                 that differs) and a Claude Code config with an unrelated MCP server, so Inspect-only has something
                 to show and the uninstall check can prove unrelated settings survive.
        Verify   Checks the downloaded setup against the release's published SHA-256 and shows its Mark of the Web
                 (the zone that makes SmartScreen appear).  -Setup <path to SkillHub-Setup.exe>  -Version 2.2.0
        Status   Shows what SkillHub has registered: install, Apps & features entry, sign-in entry, MCP entries,
                 running processes and the skill library.
        Check    After uninstalling: fails loudly if anything SkillHub registered is left, and confirms the skill
                 library and unrelated settings are still there.
    It reads and writes only inside the current user's profile and HKCU.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Seed', 'Verify', 'Status', 'Check')] [string]$Step,
    [string]$Setup = (Join-Path $env:USERPROFILE 'Downloads\SkillHub-Setup.exe'),
    [string]$Version = '2.2.0'
)

$ErrorActionPreference = 'Stop'
$profileRoot = $env:USERPROFILE
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$install = Join-Path $env:LOCALAPPDATA 'SkillHub'
$mcpFiles = [ordered]@{
    'Claude Code'      = Join-Path $profileRoot '.claude.json'
    'Claude Desktop'   = Join-Path $env:APPDATA 'Claude\claude_desktop_config.json'
    'Gemini CLI'       = Join-Path $profileRoot '.gemini\settings.json'
    'Antigravity'      = Join-Path $profileRoot '.gemini\config\mcp_config.json'
    'Codex'            = Join-Path $profileRoot '.codex\config.toml'
    'Cursor'           = Join-Path $profileRoot '.cursor\mcp.json'
}

function Write-Result([bool]$ok, [string]$text) {
    Write-Host ($(if ($ok) { '  [ok]   ' } else { '  [FAIL] ' }) + $text) -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
    if (-not $ok) { $script:failed = $true }
}

function Get-ArpEntry {
    Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -eq '{989E9751-1C92-4424-B44B-90E4E4B25225}_is1' }
}

function Test-SkillHubMcp([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    $text = Get-Content -LiteralPath $path -Raw
    if ($path.EndsWith('.toml')) { return $text -match '\[mcp_servers\.skillhub\]' }
    try { return [bool]($text | ConvertFrom-Json).mcpServers.skillhub } catch { return $text -match '"skillhub"\s*:' }
}

function New-DemoSkill([string]$folder, [string]$name, [string]$description, [string]$body) {
    $dir = Join-Path $profileRoot "$folder\$name"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'SKILL.md') -Encoding utf8 -Value @"
---
name: $name
description: $description
---

# $name

$body
"@
}

switch ($Step) {
    'Seed' {
        if (Test-Path (Join-Path $profileRoot '.skillhub')) { throw 'This profile already has a SkillHub library: use a fresh temporary account.' }
        New-DemoSkill '.claude\skills' 'pdf-forms' 'Fill and check PDF forms. Use when a task mentions a PDF form or AcroForm fields.' 'Read every field first, then fill them in order.'
        New-DemoSkill '.claude\skills' 'commit-messages' 'Write clear commit messages. Use before every git commit.' 'Imperative subject under 72 characters, then the why.'
        New-DemoSkill '.claude\skills' 'incident-runbook' 'Run a production incident. Use when an alert fires or a service is down.' 'Stabilize, communicate, then find the cause.'
        New-DemoSkill '.claude\skills' 'react-testing' 'Write React component tests. Use when adding or fixing tests for React components.' 'Test behaviour through the DOM.'
        New-DemoSkill '.agents\skills' 'react-testing' 'Write React component tests. Use when adding or fixing tests for React components.' 'Use Vitest with jsdom.'
        New-DemoSkill '.agents\skills' 'sql-review' 'Review SQL migrations. Use when a migration or schema change is in a diff.' 'Check locks and rollback steps.'
        $claudeCode = $mcpFiles['Claude Code']
        if (-not (Test-Path -LiteralPath $claudeCode)) {
            '{ "theme": "dark", "mcpServers": { "example-server": { "command": "npx", "args": ["-y", "example-mcp-server"] } } }' |
                Set-Content -LiteralPath $claudeCode -Encoding utf8
        }
        Write-Host 'Seeded 6 demo skills (react-testing exists in two tools with different text) and a Claude Code config.'
        Write-Host 'Next: download SkillHub-Setup.exe in Edge, then run -Step Verify.'
    }
    'Verify' {
        if (-not (Test-Path -LiteralPath $Setup)) { throw "Setup not found: $Setup" }
        $url = "https://github.com/KamilTahiri/SkillHub/releases/download/v$Version/SkillHub-Setup.exe.sha256"
        $expected = ((Invoke-WebRequest -Uri $url -UseBasicParsing).Content -split '\s+')[0].Trim().ToLowerInvariant()
        $actual = (Get-FileHash -LiteralPath $Setup -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Result ($expected -eq $actual) "SHA-256 matches the v$Version release ($actual)"
        $zone = Get-Content -LiteralPath $Setup -Stream Zone.Identifier -ErrorAction SilentlyContinue
        Write-Result ([bool]($zone -match 'ZoneId=3')) 'Mark of the Web present (ZoneId=3), so SmartScreen will judge this download'
        $signature = Get-AuthenticodeSignature -LiteralPath $Setup
        Write-Host "  [info] Authenticode: $($signature.Status)$(if ($signature.SignerCertificate) { ' - ' + $signature.SignerCertificate.Subject })"
    }
    'Status' {
        $arp = Get-ArpEntry
        Write-Host "Install folder      : $(if (Test-Path (Join-Path $install 'SkillHub.exe')) { $install } else { 'not installed' })"
        Write-Host "Apps & features     : $(if ($arp) { $arp.DisplayName + ' ' + $arp.DisplayVersion } else { 'none' })"
        $run = (Get-ItemProperty -LiteralPath $runKey -Name SkillHub -ErrorAction SilentlyContinue).SkillHub
        Write-Host "Sign-in entry       : $(if ($run) { $run } else { 'none' })"
        foreach ($entry in $mcpFiles.GetEnumerator()) {
            Write-Host ("MCP {0,-16}: {1}" -f $entry.Key, $(if (Test-SkillHubMcp $entry.Value) { 'registered' } else { '-' }))
        }
        $processes = @(Get-Process -Name SkillHub -ErrorAction SilentlyContinue)
        Write-Host "Running processes   : $($processes.Count)"
        $skills = Join-Path $profileRoot '.skillhub\skills'
        Write-Host "Skill library       : $(if (Test-Path $skills) { @(Get-ChildItem $skills -Directory).Count.ToString() + ' skill folder(s)' } else { 'none (Inspect-only writes nothing)' })"
    }
    'Check' {
        $script:failed = $false
        Write-Result (-not (Get-Process -Name SkillHub -ErrorAction SilentlyContinue)) 'No SkillHub process is running'
        Write-Result (-not (Test-Path (Join-Path $install 'SkillHub.exe'))) 'Program files removed'
        Write-Result (-not (Get-ArpEntry)) 'Apps & features entry removed'
        Write-Result (-not (Get-ItemProperty -LiteralPath $runKey -Name SkillHub -ErrorAction SilentlyContinue)) 'Sign-in (autostart) entry removed'
        foreach ($entry in $mcpFiles.GetEnumerator()) {
            if (Test-Path -LiteralPath $entry.Value) { Write-Result (-not (Test-SkillHubMcp $entry.Value)) "No SkillHub MCP entry in $($entry.Key)" }
        }
        $claudeCode = $mcpFiles['Claude Code']
        if (Test-Path -LiteralPath $claudeCode) {
            Write-Result ([bool]((Get-Content -LiteralPath $claudeCode -Raw | ConvertFrom-Json).mcpServers.'example-server')) 'Unrelated Claude Code MCP server kept'
        }
        $skills = Join-Path $profileRoot '.skillhub\skills'
        if (Test-Path $skills) { Write-Result $true "Skill library kept ($(@(Get-ChildItem $skills -Directory).Count) folder(s) in ~\.skillhub\skills)" }
        Write-Result (Test-Path (Join-Path $profileRoot '.claude\skills\pdf-forms\SKILL.md')) 'Your skills in ~\.claude\skills kept'
        if ($script:failed) { Write-Host "`nUninstall left something behind (see FAIL lines)." -ForegroundColor Red; exit 1 }
        Write-Host "`nUninstall is clean." -ForegroundColor Green
    }
}
