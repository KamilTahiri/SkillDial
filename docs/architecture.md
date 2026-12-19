# SkillDial architecture

SkillDial is a single .NET 8 Windows process: a WinForms window hosting WebView2, a tray icon, a loopback REST API, a named-pipe MCP server and a file watcher, all around one sync engine. There is no database: skills, the ledger, history, backups and project records are plain files under `~/.skilldial`.

```text
 AI tools (Claude, Codex, Gemini, Antigravity; Cursor and Copilot read their folders)
        │  read/write their own folders            │  MCP over stdio
        ▼                                            ▼
 MultiRootFileWatcher ──► SyncEngine ◄── SkillDial.exe mcp-stdio ──named pipe──► McpJsonRpcHandler
   (debounced saves,        │   ▲                                                 (14 tools, prompts,
    ignores *.skillsync-tmp)│   │ transpilers: Canonical · Claude · Gemini · Codex  resources)
                            ▼   │
             ~/.skilldial/skills/<name>/  ← single source of truth (SKILL.md + bundle files)
             ~/.skilldial/.sync-ledger.json, sync-mode.json, history/, conflicts/, trash/, workspaces/
                            ▲
 WinForms + WebView2 window ┘ REST API on 127.0.0.1 (desktop session token) · vanilla ES module UI
```

## Sync engine

- **One queue.** Every change to the library or a tool folder runs through one serialized command queue in `SyncEngine`, so two writers never race. While SkillDial is Inspect-only, that queue refuses writing commands (`ReadOnlyModeException`) and the watcher's sync passes only re-read the tool folders.
- **Ownership ledger.** SkillDial records the hash of every file it writes. It only overwrites or deletes copies that still match that hash; anything else is someone's edit and becomes a review with a diff and a safety backup.
- **Non-destructive transpilers.** One canonical skill becomes Claude frontmatter (with `allowed-tools`), Gemini's single-line description or Codex's short summary. An edit arriving from a tool that cannot express some field is merged onto the canonical skill, so that field survives.
- **Bundles.** Every safe text file in a skill folder (`reference.md`, `scripts/run.py`, `rules/*.md`) travels with the skill. Hidden paths, `node_modules`, virtual environments and binary files are excluded.

- **Adopted originals.** When sync is enabled, a skill found in one tool is copied into the library, but that tool's file stays *provider-owned* (ledger state `external`, not owned): SkillDial writes the other tools' copies and never overwrites the original. The REST and MCP destination payloads mark it `"original": true` (a copy kept after a review instead carries no flag), and the Library shows the tool as present with an *original copy* tooltip.

## Loop prevention

1. **Pre-registered hash.** Before a temp file is renamed into place, the engine registers its normalized SHA-256 (BOM stripped, CRLF → LF), so the watcher recognizes SkillDial's own write.
2. **Semantic hash.** Formatting-only differences never trigger a write.
3. **Debounce.** The watcher ignores `*.skillsync-tmp` files and coalesces editor saves over 150 ms per skill.

## Projects

`WorkspaceService` writes a project's skill set into its tool folders and keeps a per-project owned-hash ledger in `~/.skilldial/workspaces/<id>.json`. A sync pass compares each desired file with the disk, writes what changed and deletes owned copies that are no longer wanted (unless edited). Project copies can always be regenerated from the library, so they skip the flush-to-disk that canonical writes use, and each folder is checked for reparse points once per pass. A no-change pass over an umbrella with 4,000 copies takes about 2 seconds.

## State files

Everything SkillDial keeps lives under `~/.skilldial` as plain files:

| Path | What it holds |
|---|---|
| `skills/<name>/` | The canonical library: `SKILL.md` plus bundle files |
| `.sync-ledger.json` | Ownership ledger (format v3): per skill and destination, the hash SkillDial last wrote, its state (`synced`, `external`, `conflict`, `missing`, …) and the applied revision |
| `sync-mode.json` | `inspect` or `active` (see below). A missing file means `active` |
| `history/<name>/*.json` | 30 revisions per skill |
| `conflicts/`, `trash/` | Safety backups of replaced copies and deleted skills |
| `workspaces/<id>.json` | Project and umbrella records with their owned-hash ledgers |
| `tags.json` | Tags you created that no skill uses yet |
| `appearance/` | Custom skill badges (never stored in the skill itself) |
| `cache/github/`, `cache/skills-sh/` | Repository indexes and skills.sh answers (6 hours, served stale when offline) |
| `github-auth.json` | Optional GitHub token, DPAPI-encrypted |
| `retired-copies.json` | Copies under folders retired in 2.0 that you had edited (see below) |

## Inspect-only mode

Only the desktop host decides the mode, once (`SyncModeFile.DecideOnFirstLaunch`): an empty home (no ledger, no canonical skills, no project records, no legacy `~/.skillsync`) is recorded as `inspect`, anything else as `active`. A missing mode file means `active`, so tests, the `SkillDial.exe install` command and upgraded installs behave as before.

**Upgrading from SkillHub (3.0).** Before that decision the desktop host copies a SkillHub library (`~/.skillhub`) to `~/.skilldial`: every file, hidden ones included, goes to a staging folder, is compared by SHA-256 and the folder is renamed into place in one step; caches and logs are rebuilt instead. The old folder stays as a backup with a `MOVED-TO-SKILLDIAL.txt` notice, and the copy never runs again. If it fails, SkillDial does not start and the old library is untouched. The same pass moves `skillhub` MCP entries and the `SkillHub` sign-in entry to SkillDial, the first sync retires `00-skillhub-bootstrap` and rewrites each project's `.git/info/exclude` blocks with the new markers, and Setup removes the old install with its own uninstaller.

In `inspect` mode:

- The engine's write queue throws `ReadOnlyModeException`; reads go through a separate read path, and a sync pass only rebuilds the in-memory library from the tool folders.
- Bootstrap seeding, ledger migration and project writes are skipped.
- REST calls other than `GET` answer `409` with `code: "read_only"`, except the few the inspect sheet needs (preferences, `sync-mode/enable`, import previews, destination reviews).
- The six writing MCP tools refuse before validating their arguments; the eight read-only tools keep working.
- Only SkillDial's own state is written: `sync-mode.json`, UI preferences, caches and the WebView profile.

`EnableSyncAsync` is the only way out. The inspected budget does not include the bootstrap skill (it is not on disk yet), so the *What will sync do?* step names its token cost; once active, it is counted in the `SkillDial system` pack.

## Upgrading from 1.x

2.0 removed the Cursor `.mdc`, Copilot, Windsurf, Cline and Roo Code adapters; Cursor and Copilot now read the Claude and Codex folders. On the first 2.0 start, the ledger migration to v3:

- moves untouched copies SkillDial had written under retired folders to `~/.skilldial/trash/retired-providers-*`,
- leaves copies you edited in place and lists them in `~/.skilldial/retired-copies.json` and in the `audit` MCP tool,
- deletes nothing else (`WithdrawRetiredAsync` only touches retired copies).

MCP calls that name only a retired provider fail with a pointer to `claude` or `codex`; calls mixing retired and current providers succeed with `notes`. The 1.x proposals inbox and learning footer are gone; `LearningFooter.Strip` still removes the footer from old copies.

## Repository layout

```text
src/SkillSync.Daemon/   desktop host, REST API (Api/), MCP server (Mcp/), watcher, engine (Core/), UI (wwwroot/)
src/SkillDial.Core/      the engine as a portable net8.0 library
tests/SkillSync.Tests/  xUnit: transpilers, sync safety, loop prevention, HTTP and MCP contracts, Inspect-only mode
tests/SkillSync.Frontend/  headless Chromium harness for the UI
tests/live/             checks against the running app
installer/              Inno Setup script
```

## Build and test

Requirements: .NET 8 SDK; Node.js 22+ with Chrome or Edge for UI tests; Inno Setup 6.7.4 for the installer (set `SKILLDIAL_ISCC` if it is not on `PATH`).

```powershell
dotnet test SkillSync.sln                              # engine, transpilers, sync safety, HTTP, MCP
node --test "tests/SkillSync.Frontend/*.test.mjs"      # headless Chromium UI harness
dotnet publish src/SkillSync.Daemon -c Release -o out  # run .\out\SkillDial.exe without installing
.\install.ps1                                          # build the installer, install for this user, verify, launch
```

`build-installer.ps1` produces `dist/SkillDial-Setup.exe` and its SHA-256 checksum. Pass `-SignCommand` (or set `SKILLDIAL_SETUP_SIGN_COMMAND`) to sign setup and the uninstaller. The opt-in umbrella benchmark runs with `SKILLDIAL_BENCH=1`.
