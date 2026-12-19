# Cold-install test (Windows 11 Home, about 5 minutes)

Windows Sandbox needs Pro or Enterprise. On Home, a temporary **standard** local account gives the same first-run
experience: an empty profile, no SkillDial, and a real browser download that SmartScreen judges.

## Prepare (your own account, once)

1. Copy `ColdTest.ps1` to `C:\Users\Public\SkillDialColdTest\` (a folder every account can read).
2. Settings → Accounts → Other users → **Add account** → *I don't have this person's sign-in information* →
   *Add a user without a Microsoft account*. Name it `skilldial-test` and keep it a **Standard user**.
3. Sign out (or Switch user) and sign in as `skilldial-test`. Let Windows finish setting up the profile.

## Test (inside `skilldial-test`)

Open PowerShell (not as administrator) and keep it open. Each step has a box to tick.

| # | Do | Expect |
|---|----|--------|
| 1 | `powershell -ExecutionPolicy Bypass -File C:\Users\Public\SkillDialColdTest\ColdTest.ps1 -Step Seed` | "Seeded 6 demo skills" |
| 2 | In **Edge**, open the release page `https://github.com/KamilTahiri/SkillDial/releases/tag/v3.1.0` and download `SkillDial-Setup.exe` | Edge may say the file is not commonly downloaded: choose *Keep* (note the exact wording) |
| 3 | `... ColdTest.ps1 -Step Verify` | SHA-256 matches; Mark of the Web present; Authenticode `NotSigned` (expected until signing) |
| 4 | Double-click the setup in Downloads | **SmartScreen**: "Windows protected your PC" → *More info* → *Run anyway*. Note the publisher shown (*Unknown publisher*). No UAC prompt (per-user install) |
| 5 | Finish setup with *Open SkillDial* ticked | Window opens. If WebView2 is missing, setup says so instead |
| 6 | First screen | **Inspect-only** sheet: the demo skills, their token cost and the two different `react-testing` copies; nothing written yet |
| 7 | `... ColdTest.ps1 -Step Status` | Apps & features `SkillDial 3.1.0`; skill library `none (Inspect-only writes nothing)`; no MCP entries |
| 8 | Click **Enable sync** | Library fills; note how the two `react-testing` copies are presented |
| 9 | Turn on **Start with Windows** and **Connect** Claude Code (Settings / Connections) | Both show as on |
| 10 | `... ColdTest.ps1 -Step Status` | Sign-in entry set; MCP Claude Code `registered`; 1+ running process |
| 11 | Leave SkillDial **running** (tray), then Settings → Apps → Installed apps → **SkillDial** → Uninstall | Listed as plain `SkillDial` (no "version 3.1.0"); uninstall finishes without a "close the app" prompt |
| 12 | `... ColdTest.ps1 -Step Check` | All `[ok]`: process stopped, files and Apps entry gone, sign-in entry gone, no SkillDial MCP entry, `example-server` and your skills kept → "Uninstall is clean." |

Write down anything that surprised you (wording, waits, missing explanations): that is the first-impression list.

## Clean up (your own account)

Settings → Accounts → Other users → `skilldial-test` → **Remove** → *Delete account and data*.
Then delete `C:\Users\Public\SkillDialColdTest`.
