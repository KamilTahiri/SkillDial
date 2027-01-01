// Runs the live UI checks against the INSTALLED SkillDial on a hidden desktop, beside the user's own running SkillDial.
//
//   node tests/live/run-hidden.mjs [path to SkillDial.exe] [-- verify-live-ui.mjs verify-live-dom.mjs verify-live-directories.mjs]
//
// The app starts through ghostspawn with --home <temp folder> (its own ~/.skilldial, AI tool folders, WebView2 profile,
// single-instance lock and MCP pipe) and WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=<free port>.
// The verifiers drive it over that port (CDP works across desktops; mouse and keyboard input would not). The window
// never appears on screen, the user's library and running SkillDial are never touched, and the temp home is deleted.
// The home is seeded with one canonical skill, so SkillDial starts in active mode (an empty home starts Inspect-only).
import { spawn, spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { mkdir, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

// The hidden-desktop launcher: ghostspawn (ghostrun was its earlier name). SKILLDIAL_GHOST overrides it.
const ghost = process.env.SKILLDIAL_GHOST ??
  (['ghostspawn', 'ghostrun'].find(name => spawnSync('where', [name], { stdio: 'ignore', windowsHide: true }).status === 0) ?? 'ghostspawn');

const here = dirname(fileURLToPath(import.meta.url));
const dash = process.argv.indexOf('--');
const positional = dash < 0 ? process.argv.slice(2) : process.argv.slice(2, dash);
const scripts = dash < 0 ? ['verify-live-ui.mjs', 'verify-live-dom.mjs', 'verify-live-directories.mjs'] : process.argv.slice(dash + 1);
const exe = resolve(positional[0] ?? join(process.env.LOCALAPPDATA ?? '', 'SkillDial', 'SkillDial.exe'));
if (!existsSync(exe)) { console.error(`SkillDial.exe not found: ${exe}`); process.exit(2); }

const home = join(tmpdir(), 'skilldial-live-' + process.pid);
if (!resolve(home).startsWith(resolve(tmpdir()) + sep)) throw new Error('The live-test home must live in the temp folder.');
const port = await new Promise(done => { const s = createServer().listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => done(String(p))); }); });

const skill = (name, description, body) => `---\nname: ${name}\ndescription: ${description}\n---\n\n# ${name}\n\n${body}\n`;
const seed = {
  '.skilldial/skills/live-check/SKILL.md': skill('live-check', 'Check the live SkillDial window. Use when verifying the installed app end to end.', 'Open the Library, read a skill, open the editor and cancel.'),
  '.claude/skills/pdf-forms/SKILL.md': skill('pdf-forms', 'Fill and check PDF forms. Use when a task mentions a PDF form or AcroForm fields.', 'Read every field first, then fill them in order.'),
  '.agents/skills/sql-review/SKILL.md': skill('sql-review', 'Review SQL migrations. Use when a migration or schema change is in a diff.', 'Check locks, defaults on large tables and rollback steps.')
};
for (const [relative, content] of Object.entries(seed)) {
  const path = join(home, ...relative.split('/'));
  await mkdir(dirname(path), { recursive: true });
  await writeFile(path, content);
}

console.log(`SkillDial ${exe}\nhidden desktop via ${ghost}, --home ${home}, debugging port ${port}`);
const app = spawn(ghost, ['-t', '1200', '--', exe, '--home', home], {
  env: { ...process.env, WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=' + port }, stdio: 'ignore'
});
let failed = 0;
try {
  for (const script of scripts) {
    console.log(`\n=== ${script}`);
    const code = await new Promise(done => spawn(process.execPath, [join(here, script)], {
      env: { ...process.env, SKILLDIAL_DEBUG_PORT: port, SKILLDIAL_LIVE_HOME: home, SKILLDIAL_EXE: exe }, stdio: 'inherit'
    }).on('exit', done));
    if (code !== 0) failed++;
  }
} finally {
  app.kill(); // ends ghostspawn; its job takes the app and WebView2 with it
  await new Promise(done => app.exitCode !== null ? done() : app.on('exit', done));
  for (let attempt = 0; attempt < 10; attempt++) {
    try { await rm(home, { recursive: true, force: true }); break; } catch { await new Promise(r => setTimeout(r, 500)); }
  }
}
console.log(failed ? `\n${failed} live script(s) failed` : '\nAll live scripts passed (hidden desktop)');
process.exit(failed ? 1 : 0);
