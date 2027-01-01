# SkillDial user guide

The [README](../README.md) is the 30-second version. This guide is organized by what you want to do. How SkillDial works inside, its state files and upgrade details are in [architecture.md](architecture.md).

- [Get started: inspect first, then enable sync](#get-started-inspect-first-then-enable-sync)
- [Control your token budget](#control-your-token-budget)
- [Scope skills to a project](#scope-skills-to-a-project)
- [Test triggers and fix conflicts](#test-triggers-and-fix-conflicts)
- [Find, inspect and import skills from skills.sh](#find-inspect-and-import-skills-from-skillssh)
- [Read the Library](#read-the-library)
- [Use SkillDial from chat: MCP tools](#use-skilldial-from-chat-mcp-tools)
- [Supported tools and paths](#supported-tools-and-paths)
- [Privacy and local access](#privacy-and-local-access)

## Get started: inspect first, then enable sync

On a PC where SkillDial has never run, the first launch is **Inspect-only**. Nothing is written to your AI tool folders yet:

- The Library lists every skill found in your Claude, Codex and Gemini/Antigravity folders, marked *Found in … · read-only*.
- You see their always-loaded token budget, skills with the same name but different text in two tools, and skills Codex lists twice.
- **What will sync do?** lists exactly what **Enable sync** would do: how many skills are copied into your library, which missing copies are written to which tools, and which tools receive the `00-skilldial-bootstrap` skill (with its token cost).

Click **Enable sync** when you are ready. Your existing files are never overwritten: a skill's original copy stays in the tool it came from, untouched (its card shows that tool's icon with *original copy*), and copies that differ wait for your review. Until then, chat assistants can read your skills through SkillDial but cannot change them.

## Control your token budget

Every Global skill puts its name and description into **every** chat of every tool, whether the skill is used or not. Claude Code shares a small listing budget with plugins: past it, descriptions are dropped and those skills stop triggering.

1. The meter at the top of the Library shows the always-loaded tokens, by pack (a repository you imported from, your personal skills, built-ins). SkillDial's own bootstrap skill is listed as *SkillDial system*, so its cost is never hidden.
2. Open the meter to see each skill's share. **Set pack to Project-only** moves a whole pack out of every chat in one click; the skills keep working in the projects that choose them.
3. Bulk actions change a selection or every skill with a tag. Each skill can also be set from its page: **Global**, **Project-only** or **Off**.
4. Shorter descriptions cost less. Skill Doctor (in the editor) flags descriptions that are too long or that summarize the rules instead of saying when to use the skill.

## Scope skills to a project

1. Open **Projects** and add a folder (usually a Git repository). Choose its skills, and which tool folders to write (`.claude/skills`, `.agents/skills`, `.gemini/skills`).
2. **Keep local** (on by default in Git repositories) lists those generated folders in `.git/info/exclude`, so they are never committed.
3. **Umbrella folders** (such as `client-projects\`) give every direct subfolder the same skill set, skip hidden and tooling folders, and pick up new subfolders automatically: the new folder gets its copies first, `SKILL.md` files before the rest, usually within seconds while SkillDial is running. Folders created while SkillDial was closed are filled when it starts, and a subfolder that runs `git init` later gets its exclude entries right away. A tool that is already open in a new folder may need a restart or its reload command (Claude Code: `/reload-skills`).
4. **+ Add directory** links another folder to the project, for example `client-projects\` and `work-repos\`: every directory gets the same skills, followed tags and exclusions, managed in one place, while umbrella mode and moved-folder tracking stay per folder. **Remove directory** stops syncing one folder (its unedited copies and `.git/info/exclude` entries go; the others keep their skills), **Remove project** removes every directory, and **Detach** (in the directory's ⋯ menu) turns a folder into its own project. Removing the first directory keeps the project's name.

Rules that keep tools from listing a skill twice:

- **Highest scope wins.** A Global skill chosen for a project shows *Served from Global*: no project copy is written.
- A skill chosen by both an umbrella and a project inside it is written once, by the umbrella.
- Edits you make inside a project's folders are never overwritten.

From chat: `inspect_projects` shows what each project receives and its `directories`; `configure_project` adds skills, a tag or a whole pack (`sources`), and `join_project` adds a folder as another directory of a project.

## Test triggers and fix conflicts

An agent only loads a skill when your prompt matches its description. Two skills with similar descriptions compete, and the wrong one may win.

- **Test triggers** (Library header, or Ctrl+K): type a prompt you would really write. SkillDial ranks the skills that would load and shows the words that matched. Project-only skills can be included.
- **Run Library Audit**: Skill Doctor on every skill. It groups **trigger collisions** (descriptions that overlap), lists **missing companions** (a skill that refers to one you do not have) and flags over-long or vague descriptions. It also flags risky commands and **hidden characters** (zero-width or direction-changing Unicode an agent reads but you cannot see).
- **Fix**: make each colliding description name what is specific to it, or move one of them to Project-only. Run the tester again to confirm the right skill comes first.
- **Conflicting copies**: when a tool's copy differs from your library, the card shows *needs review*. The review compares both side by side; keep either version. A safety backup is kept, and *Diagnostics* can restore it.

From chat: `test_skill_trigger` and `audit`.

## Find, inspect and import skills from skills.sh

1. Open **Explore** and search. Results come from the skills.sh directory, curated repositories and any `owner/repo`, GitHub link or `npx skills add owner/repo --skill name` command you paste.
2. Each row says `1 file (SKILL.md)` or `Bundle · N files`. Open a skill to preview **every file** before anything is written; scripts are flagged.
3. When a repository contains multiple skills with the same name, use the path buttons at the top of the preview. The selected path and commit determine what you import.
4. Choose the tools to sync it to and import. A skill that ships scripts asks once for confirmation.

### GitHub skill updates

Open **Updates available** in Library to review pending changes. SkillDial preselects text-only changes when it can verify that the local copy is unedited. Local edits, scripts, executable content and incomplete bundles require review. Open **Review** to compare files, then choose **Include in update** to add that revision to the batch. **Update selected** saves a separate History revision for each skill.

**Auto-update when safe** starts off for every skill. Enable it on an individual GitHub skill to apply eligible changes during the desktop app’s periodic checks. A revision that needs review stays pending. **Diagnostics → Recent Operations → History & restore** opens the version from before an automatic update. Restoring turns off auto-update for that skill to keep the restored version in place.

Skills you installed with `npx skills add` are linked to their upstream the first time SkillDial adopts them. Explore works without a GitHub account and stays off GitHub's anonymous API limit; if you browse a lot, sign in with a token (stored encrypted with Windows DPAPI, sent only to api.github.com) or let SkillDial use `gh auth token`.

## Read the Library

- **My Skills** (yours), **Global skills** (global scope, including pending syncs, with delivery shown on each card), **Built-in & Templates** (OpenAI, Anthropic and Google built-ins found on disk, read-only; copy one to make it yours) and **System**. Tags, filters, instruction search (name matches first, then tags, descriptions and instructions) and a Ctrl+K command palette.
- **Tool icons on a card** show where the skill is present. An icon with a dot is the tool the skill was adopted from: its *original copy*, which SkillDial keeps in step but never overwrites. Hover an icon for details.
- **History**: 30 revisions per skill with diff and restore. Deleted skills go to a restorable trash.
- **Library backup**: Settings › *Back up library* saves every personal skill with its tags, scope, sync choices and badge in one `.skillpack.zip`; *Restore from backup…* brings them back unchanged on any PC. Project folders, history and caches are not included.
- **Skill packs**: export one skill or a selection as `.skillpack.zip`; importing one reviews name conflicts, scripts and hidden characters first.
- **Diagnostics**: watched folders, *Verify & Sync All Folders*, conflict backups with compare and restore, and an activity log.

## Use SkillDial from chat: MCP tools

SkillDial connects to Claude, Codex, Gemini/Antigravity and Cursor automatically (Settings › Connections). Assistants get 16 tools with about 3.5k tokens of definitions. Every skill is also an MCP prompt and resource.

| Read-only (clients may auto-approve) | Writing |
|---|---|
| `list_skills`, `get_skill`, `list_tags`, `inspect_projects`, `find_community_skills`, `preview_community_skill`, `audit`, `test_skill_trigger`, `inspect_diagnostics`, `inspect_skill_updates` | `save_skill`, `delete_skill`, `set_skill_delivery`, `manage_tags`, `configure_project`, `import_skill` |

- `save_skill` needs the skill's current `expected_hash` to update it, so an assistant cannot overwrite an edit it has not seen.
- To change a badge, pass one `appearance` field to `save_skill`. Use `{"icon":"book"}`, `{"image":"<base64>"}` (PNG, JPEG or WebP up to 256 KiB), or `{"initials":true}` or `{"reset":true}` to return to the title initials. Badge-only changes leave the revision and exports intact.
- The `list_skills` filter `category=synced` still selects delivered skills. Use `scope=global` for the Library tab.
- `get_skill` includes `import_source`, `import_path`, `import_revision` and `local_modified` (null without an import baseline).
- `inspect_diagnostics` defaults to health. Request any combination with `{"sections":["health","activity","backups","trash"]}`. Activity groups destinations by operation. Check `can_restore` before recommending recovery.
- `inspect_skill_updates` checks GitHub imports, optionally filtered by `name`. Check both `local_modified` and `update_available` when local edits and an upstream change coincide. Review `changed_scripts` before applying updates in the app.
- The two inspections use the MCP client's permissions. The bootstrap keeps its existing Claude approvals. These read-only tools never apply updates. Permanently deleting recovery copies or Trash requires confirmation in the app.
- `import_skill` asks for confirmation when a skill ships scripts and returns the exact commit (`revision`); calling it again with that `revision` imports exactly what was previewed.
- The `00-skilldial-bootstrap` skill teaches assistants these rules and to use the tools instead of copying files between tool folders.

Try: *"Use SkillDial to find a skill for Playwright tests in this repo and preview the best three."*

## Supported tools and paths

| Tool | Global skills | MCP registration | Project folder |
|---|---|---|---|
| Claude Code, Claude Desktop (Code tab) | `~/.claude/skills`, `~/.claude/commands` | `~/.claude.json`, `claude_desktop_config.json` | `.claude/skills` |
| ChatGPT / OpenAI Codex | `~/.agents/skills` | `~/.codex/config.toml` | `.agents/skills` |
| Gemini CLI | `~/.gemini/skills` | `~/.gemini/settings.json` | `.gemini/skills` |
| Antigravity CLI & IDE | `~/.gemini/config/skills`, `~/.gemini/antigravity/skills` | `~/.gemini/config/mcp_config.json` | `.agents/skills` |
| Cursor | Reads `~/.claude/skills` and `~/.agents/skills` | `~/.cursor/mcp.json` | Reads the Claude / Codex project folders |
| GitHub Copilot | Reads `~/.claude/skills` | Manual: command `SkillDial.exe`, argument `mcp-stdio` | Reads `.claude/skills` |

- **Codex** lists both `~/.agents/skills` and its older `~/.codex/skills` without merging them, so SkillDial writes only `~/.agents/skills`.
- **Claude Desktop (Microsoft Store)** rewrites its config while running, so **Restart Claude to apply** in Settings › Connections closes Claude, writes the entry and starts it again. The chat *Skills* screen comes from your claude.ai account and cannot be filled from disk: SkillDial offers upload-ready ZIPs and lists Anthropic's built-in skills read-only.
- Windsurf, Cline and Roo Code are no longer supported (since 2.0). See [architecture.md](architecture.md#upgrading-from-1x) for what happened to old copies.

## Privacy and local access

- Skills and sync state stay in your user profile under `~/.skilldial`. Explore contacts GitHub and skills.sh only when you browse, search or import. No telemetry.
- AI clients connect through `SkillDial.exe mcp-stdio`, which talks only to your own user's named pipe. The optional HTTP MCP endpoint is off by default.
- Every config file SkillDial edits is backed up first.
- Uninstalling keeps your skills, backups and settings. Disconnect clients and turn off login startup in Settings first if you want those removed too.
