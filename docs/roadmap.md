# Roadmap

Candidates for after 3.0. They are ideas, not promises: each one names what SkillDial already does, what is missing,
and what has to stay true (local-first, no database, nothing written without review). Order is not priority.

## 1. Static security and prompt-injection scan

**Goal:** flag a skill that tries to steer an agent or exfiltrate data *before* it reaches any AI tool folder.

- **Today:** Skill Doctor lists the scripts in a skill and flags risky commands in them (`curl … | sh`,
  `Invoke-Expression`/`eval`, encoded commands, recursive deletes, `sudo`, reads of `.ssh`/`.aws/credentials`, network
  sends) plus leaked secrets. Explore shows that list before import and asks once when a skill ships scripts.
- **Missing:**
  - Hidden or invisible Unicode in SKILL.md and companion files: zero-width characters, bidi overrides (`U+202A–202E`,
    `U+2066–2069`), tag characters (`U+E0000` block), homoglyphs in commands.
  - Prompt-injection phrasing in instructions ("ignore previous instructions", requests to hide actions from the user,
    to disable confirmations, or to send files elsewhere).
  - `.env`, SSH-key and browser-profile exfiltration patterns in Markdown code fences, not only in script files.
  - Suspicious external URLs: raw IPs, URL shorteners, paste sites, `http://` downloads, domains that differ from the
    skill's source repository.
- **Where:** the Explore/GitHub/skills.sh import preview (block or confirm per finding), `.skillpack.zip` import review,
  and Library Audit (`audit` over MCP) for skills already installed.
- **Constraints:** pure function over the skill's files, like `SkillDoctor`; no network; findings explain the exact line;
  no false sense of safety ("no findings" is not "safe").

## 2. Upstream update check with diff for imported skills

**Goal:** an imported skill tells you when its source changed, shows what changed, and never loses your own edits.

- **Today:** imports record `import_source`, `import_path`, `import_revision`, `import_hash` and `import_content_hash`.
  The update inbox resolves the upstream HEAD, shows a diff, notices local edits (`localModified`) and can ignore a
  revision. Skills installed with `npx skills add` are linked to their upstream when first adopted.
- **Missing:**
  - Three-way merge (base = imported revision, theirs = upstream, ours = local) instead of "take upstream" or "keep
    mine", with conflicts shown side by side like provider conflicts are today.
  - Companion files in the diff (scripts, references), with new scripts flagged by the scan from item 1.
  - A scheduled background check with a quiet badge, cached like Explore (respecting the anonymous GitHub limit).
  - skills.sh entries that resolve to the same repository shown as one source.
- **Constraints:** an update is a normal canonical write (history revision, hash-checked projections); never applied
  without review.

## 3. Backup and multi-device sync via a user-owned Git repo or full library export

**Goal:** the same library on a second PC, and a backup you own, without a SkillDial server.

- **Today:** `.skillpack.zip` exports one skill, a selection or a backup of canonical skills; import reviews name
  conflicts and scripts.
- **Missing:**
  - A full export that also carries tags, scopes, Auto-sync tag subscriptions and skill badges, and leaves out
    machine-specific state: project paths, `folder_id`s, `owned` hashes, linked directories, caches, the ledger.
  - Optional sync with a Git repository the user owns: SkillDial commits `skills/` plus a portable manifest, pulls on
    request, and turns a concurrent edit into the existing conflict review. Credentials stay with Git (`gh auth`,
    Git Credential Manager).
  - On the receiving PC, projects are re-linked by name or folder picker instead of copying paths.
- **Constraints:** 100% local-first; no hosted service; the file system stays the only persistence layer; nothing
  syncs until the user turns it on.

## 4. Free open-source code signing via SignPath Foundation

**Goal:** remove the SmartScreen *unknown publisher* warning without paying for a certificate.

- **Today:** `build-installer.ps1 -SignCommand` (or `SKILLDIAL_SETUP_SIGN_COMMAND`) signs setup and the uninstaller;
  releases ship `SkillDial-Setup.exe` with a `.sha256` that the in-app updater requires. The cold-test kit
  (`tests/packaging/cold-test`) records what SmartScreen shows today.
- **Missing:**
  - Apply to the SignPath Foundation open-source program (public repository, OSI license: Apache 2.0).
  - `release.yml`: on a `v*` tag push, build on GitHub Actions from a clean checkout, run the tests, and hand the
    artifacts to SignPath (builds must come from CI for the program).
  - Two-pass signing: first the payload (`SkillDial.exe`, `SkillDial.dll`, `SkillDial.Core.dll`), then the Inno
    installer and uninstaller built from the signed payload; recompute `.sha256` after signing.
  - A signing policy page in the repository (who can trigger a signed release, which files are signed) as the
    program requires.
  - Re-run the cold test to confirm SmartScreen shows the publisher.
- **Constraints:** keep `verify.yml` artifact uploads small (Actions storage quota); the updater keeps refusing
  installers without a matching checksum.
