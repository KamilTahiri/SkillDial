<div align="center">

<img src="docs/brand/skillhub-logo.svg" alt="SkillHub logo" width="96" height="96">

# SkillHub

**Control what your AI agents load into every chat, and keep one set of skills in step across Claude, Codex and Gemini.**

Built natively for Windows 11 · .NET 8 + WebView2 · local-first: no account, no cloud, no telemetry

![SkillHub demo: the always-loaded token budget drops when a skill moves to Project-only, and the Trigger tester shows it still loads inside a project](docs/screenshots/demo.gif)

</div>

## What it does

- **Shows your always-loaded token budget.** Every globally installed skill puts its description into *every* conversation. SkillHub measures that cost per skill and pack (its own bootstrap skill included), warns before your AI agents start shortening or dropping descriptions, and moves niche packs to Project-only in one click.
- **Tests triggers and finds collisions.** Type a prompt into **Test triggers** and see which skills would load, ranked, with the words that matched. **Run Library Audit** runs Skill Doctor on every skill: descriptions that compete for the same prompts, missing companion skills, over-long descriptions. Fix the overlap before your agent picks the wrong skill.
- **Scopes skills without duplicates.** Each skill is Global, Project-only or Off. Projects and umbrella folders get their own skill sets. Each skill is written once, at the highest scope that needs it, so no tool lists it twice.
- **Keeps projects in step with tags.** Subscribe a project to a tag such as `#backend`: every skill with that tag syncs there, including ones you tag later, and untagging withdraws them. Need the same set in several places? **+ Add directory** links more folders (umbrellas included) to one project. Moved or renamed a project folder? SkillHub follows it on the same drive; for another drive, **Relocate folder…** keeps its skills and settings.
- **Reviews community skills before install.** Explore searches skills.sh and GitHub and flags scripts *before* anything is written.
- **Syncs both ways safely.** Edit a skill in SkillHub or in any tool's folder; the others follow. SkillHub never overwrites a copy you edited: it becomes a side-by-side review.
- **Works from chat.** A local MCP server (14 tools, about 3k tokens) lets your assistant search, preview, import, create and place skills.

## Why not just `npx skills` or symlinks?

`npx skills` is a great installer (SkillHub links what it installed to upstream). The difference is what happens after install:

| | `npx skills` | Symlinks | SkillHub |
|---|---|---|---|
| Always-loaded token cost per skill and pack | Not shown | Not shown | Measured, with Global / Project-only / Off |
| Which skill a prompt triggers; colliding descriptions | Not shown | Not shown | Trigger tester and library audit |
| One skill in several tools and projects, no duplicate listings | Copies per agent folder | Yes, while every tool keeps the link | Yes, highest scope wins |
| Scripts in a community skill | You read the repository | You read the repository | Listed and confirmed before install |
| An edit made inside one tool | Stays in that tool | Shared (if the editor keeps the link) | Synced; conflicting edits wait for review |

## Install

1. Download `SkillHub-Setup.exe` and `SkillHub-Setup.exe.sha256` from the [latest release](https://github.com/KamilTahiri/SkillHub/releases/latest). It installs per user (no admin) into `%LOCALAPPDATA%\SkillHub`, lives in the tray, and uses the WebView2 runtime built into Windows 11.
2. **The first launch is Inspect-only.** SkillHub reads your existing skills and shows their token budget, duplicates and conflicts, plus exactly what syncing would write. Nothing touches your AI tool folders until you click **Enable sync**.
3. Connect your tools in the welcome guide, then ask: *"Use SkillHub to find a skill for Playwright tests in this repo and preview the best three."*

### Unsigned installer, verifiable build

The installer is not code-signed yet, so SmartScreen shows *unknown publisher*. The `.sha256` file proves the download matches the release (not who built it):

```powershell
(Get-FileHash .\SkillHub-Setup.exe -Algorithm SHA256).Hash -eq (Get-Content .\SkillHub-Setup.exe.sha256).Split(' ')[0]
```

Or build it yourself with the .NET 8 SDK:

```powershell
git clone https://github.com/KamilTahiri/SkillHub; cd SkillHub
dotnet publish src/SkillSync.Daemon -c Release -o out
.\out\SkillHub.exe
```

## A tour

<table>
<tr>
<td width="50%"><img src="docs/screenshots/inspect.png" alt="Inspect-only first launch"><br><b>Inspect-only first launch</b>: your existing skills, their token cost, duplicates, and what Enable sync will do.</td>
<td width="50%"><img src="docs/screenshots/projects.png" alt="Projects"><br><b>Projects</b>: per-repository and umbrella skill sets, linked directories, Auto-sync tags, never duplicating a Global skill.</td>
</tr>
<tr>
<td width="50%"><img src="docs/screenshots/explore.png" alt="Explore preview"><br><b>Explore</b>: skills.sh and GitHub in one search, with a script review before import.</td>
<td width="50%"><img src="docs/screenshots/editor.png" alt="Editor"><br><b>Editor</b>: live preview, the exact file each tool receives, and Skill Doctor checks as you type.</td>
</tr>
</table>

## Supported tools

| Tool | Skills SkillHub writes | MCP |
|---|---|---|
| Claude Code & Claude Desktop (Code tab) | `~/.claude/skills` | Automatic |
| ChatGPT / OpenAI Codex | `~/.agents/skills` | Automatic |
| Gemini CLI & Antigravity | `~/.gemini/skills` and the Antigravity folders | Automatic |
| Cursor, GitHub Copilot | Read the Claude / Codex folders above | Cursor automatic, Copilot manual |

Claude Desktop's chat *Skills* screen is synced from your claude.ai account and cannot be filled from disk; SkillHub prepares upload-ready ZIPs instead. Exact paths: [docs/reference.md](docs/reference.md#supported-tools-and-paths).

## Privacy

Everything stays in plain files under `~/.skillhub`. SkillHub contacts GitHub and skills.sh only when you browse or import. AI clients connect through a per-user named pipe. Edited config files are backed up first; deleted skills go to a restorable trash.

## More

- [User guide](docs/reference.md): token budget, project scopes, trigger testing, importing from skills.sh, MCP tools
- [Architecture](docs/architecture.md): sync engine, loop prevention, state files, upgrades, building and testing
- [Releases](https://github.com/KamilTahiri/SkillHub/releases) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Apache 2.0](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
