# Cold-install test (Windows 11 Home, about 5 minutes)

Windows Sandbox needs Pro or Enterprise. On Home, a temporary **standard** local account gives the same first-run
experience: an empty profile, no SkillHub, and a real browser download that SmartScreen judges.

## Prepare (your own account, once)

1. Copy `ColdTest.ps1` to `C:\Users\Public\SkillHubColdTest\` (a folder every account can read).
2. Settings → Accounts → Other users → **Add account** → *I don't have this person's sign-in information* →
   *Add a user without a Microsoft account*. Name it `skillhub-test` and keep it a **Standard user**.
3. Sign out (or Switch user) and sign in as `skillhub-test`. Let Windows finish setting up the profile.

## Test (inside `skillhub-test`)

Open PowerShell (not as administrator) and keep it open. Each step has a box to tick.

| # | Do | Expect |
|---|----|--------|
| 1 | `powershell -ExecutionPolicy Bypass -File C:\Users\Public\SkillHubColdTest\ColdTest.ps1 -Step Seed` | "Seeded 6 demo skills" |
| 2 | In **Edge**, open the release page `https://github.com/KamilTahiri/SkillHub/releases/tag/v2.2.0` and download `SkillHub-Setup.exe` | Edge may say the file is not commonly downloaded: choose *Keep* (note the exact wording) |
| 3 | `... ColdTest.ps1 -Step Verify` | SHA-256 matches; Mark of the Web present; Authenticode `NotSigned` (expected until signing) |
| 4 | Double-click the setup in Downloads | **SmartScreen**: "Windows protected your PC" → *More info* → *Run anyway*. Note the publisher shown (*Unknown publisher*). No UAC prompt (per-user install) |
| 5 | Finish setup with *Open SkillHub* ticked | Window opens. If WebView2 is missing, setup says so instead |
| 6 | First screen | **Inspect-only** sheet: the demo skills, their token cost and the two different `react-testing` copies; nothing written yet |
| 7 | `... ColdTest.ps1 -Step Status` | Apps & features `SkillHub 2.2.0`; skill library `none (Inspect-only writes nothing)`; no MCP entries |
| 8 | Click **Enable sync** | Library fills; note how the two `react-testing` copies are presented |
| 9 | Turn on **Start with Windows** and **Connect** Claude Code (Settings / Connections) | Both show as on |
| 10 | `... ColdTest.ps1 -Step Status` | Sign-in entry set; MCP Claude Code `registered`; 1+ running process |
| 11 | Leave SkillHub **running** (tray), then Settings → Apps → Installed apps → **SkillHub** → Uninstall | Listed as plain `SkillHub` (no "version 2.2.0"); uninstall finishes without a "close the app" prompt |
| 12 | `... ColdTest.ps1 -Step Check` | All `[ok]`: process stopped, files and Apps entry gone, sign-in entry gone, no SkillHub MCP entry, `example-server` and your skills kept → "Uninstall is clean." |

Write down anything that surprised you (wording, waits, missing explanations): that is the first-impression list.

## Clean up (your own account)

Settings → Accounts → Other users → `skillhub-test` → **Remove** → *Delete account and data*.
Then delete `C:\Users\Public\SkillHubColdTest`.
