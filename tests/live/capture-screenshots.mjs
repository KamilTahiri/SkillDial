// Captures the README screenshots from a REAL SkillDial window that runs against a throwaway demo profile.
//
//   node tests/live/capture-screenshots.mjs <path to SkillDial.exe> [output folder]
//
// demo-harness.mjs seeds the profile, runs the app on a hidden desktop (ghostspawn) and checks every screenshot for your
// user name, your home path and the names of your real skills before it is saved; a match aborts without saving.
import { existsSync } from 'node:fs';
import { mkdir, rm, writeFile } from 'node:fs/promises';
import { join, resolve } from 'node:path';
import { delay, forbidden, startDemoApp } from './demo-harness.mjs';

const exe = process.argv[2] && resolve(process.argv[2]);
const out = resolve(process.argv[3] ?? join(process.cwd(), 'docs', 'screenshots'));
if (!exe || !existsSync(exe)) { console.error('Usage: node tests/live/capture-screenshots.mjs <SkillDial.exe> [output folder]'); process.exit(2); }

const app = await startDemoApp(exe);
const { home, send, evaluate, until, click, textButton, assertPrivate, enableDemoLibrary } = app;
try {
  const shot = async name => {
    await evaluate('document.activeElement?.blur?.()');
    await delay(500);
    await assertPrivate(name + '.png');
    const { data } = await send('Page.captureScreenshot', { format: 'png' });
    await writeFile(join(out, name + '.png'), Buffer.from(data, 'base64'));
    console.log('saved ' + name + '.png (checked against ' + forbidden.length + ' personal terms)');
  };
  await mkdir(out, { recursive: true });
  await send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });

  // 1. Inspect-only first launch.
  await until('document.querySelector("dialog.inspect-sheet[open] .inspect-steps")', 'inspect sheet');
  await delay(800);
  await shot('inspect');

  // Enable sync, then set up a small realistic library.
  await enableDemoLibrary();

  // 2. Library: personal skills, budget and help buttons.
  await click('[data-route=library]');
  await click('[data-control=category-user]');
  await delay(1000);
  await shot('library');

  // 3. Projects: a project with two linked directories that hand-picks skills and follows #testing, plus an umbrella project.
  await evaluate(`(async () => {
    const { api } = await import('/js/api.js');
    await api.batchTags(['playwright-e2e', 'react-testing'], ['testing'], []);
    const web = await api.addWorkspace(${JSON.stringify(join(home, 'Projects', 'acme-web'))}, 'acme-web');
    await api.updateWorkspace(web.id, { skills: ['terraform-plan', 'pdf-forms'], tags: ['testing'], targets: ['claude', 'codex', 'gemini'] });
    await api.addDirectory(web.id, ${JSON.stringify(join(home, 'Projects', 'acme-api'))}, false);
    const studio = await api.addWorkspace(${JSON.stringify(join(home, 'Projects', 'agency-work'))}, 'agency-work');
    await api.updateWorkspace(studio.id, { skills: ['incident-runbook'], targets: ['claude', 'codex'], umbrella: true });
    return web.id;
  })()`);
  await click('[data-route=projects]');
  await until('[...document.querySelectorAll("#projects-screen .workspace-tab")].some(b => b.textContent.includes("acme-web"))', 'projects');
  await evaluate('[...document.querySelectorAll("#projects-screen .workspace-tab")].find(b => b.textContent.includes("acme-web")).click()');
  await until('document.querySelectorAll("#projects-screen .workspace-card").length >= 3', 'project cards');
  await until('document.querySelector("#projects-screen [data-followed-tag=testing]")', 'auto-sync chip');
  await until('document.querySelectorAll("#projects-screen [data-directory]").length === 2', 'two directories');
  await evaluate('document.querySelector("#projects-screen [data-directories-toggle]").click()');
  await until('!document.querySelector("#projects-screen [data-directories] .directories-body").hidden', 'Directories open');
  await delay(800);
  await shot('projects');

  // 3b. A project whose folder disappeared: SkillDial keeps the record and offers Relocate folder…
  const gone = join(home, 'Projects', 'old-api');
  await mkdir(gone, { recursive: true });
  await evaluate(`(async () => {
    const { api } = await import('/js/api.js');
    const old = await api.addWorkspace(${JSON.stringify(gone)}, 'old-api');
    await api.updateWorkspace(old.id, { skills: ['api-docs', 'sql-review'], targets: ['claude', 'codex'] });
  })()`);
  await rm(gone, { recursive: true, force: true });
  await evaluate('location.reload()');
  await until('document.readyState === "complete" && document.querySelector("[data-route=projects]")', 'reload');
  await evaluate('document.querySelector("dialog[open]")?.close()');
  await click('[data-route=projects]');
  await until('[...document.querySelectorAll("#projects-screen .workspace-tab")].some(b => b.textContent.includes("old-api"))', 'old-api tab');
  await evaluate('[...document.querySelectorAll("#projects-screen .workspace-tab")].find(b => b.textContent.includes("old-api")).click()');
  await until('document.querySelector("#projects-screen [data-folder-missing]")', 'folder missing notice');
  await delay(800);
  await shot('projects-missing');

  // 4. Explore: a public repository with a bundle preview open.
  await click('[data-route=explore]');
  await until('[...(document.querySelector("#explore-screen select")?.options ?? [])].some(o => o.value === "anthropics/skills")', 'explore sources');
  await evaluate(`(() => { const select = document.querySelector("#explore-screen select"); select.value = "anthropics/skills"; select.dispatchEvent(new Event("change", { bubbles: true })); })()`);
  await until('document.querySelectorAll("#explore-screen .result-row").length > 5', 'repository');
  await evaluate(`[...document.querySelectorAll("#explore-screen .result-button")].find(row => /skill.creator/i.test(row.textContent))?.click()`);
  await until('document.querySelector("#explore-preview .file-tabs, #explore-preview .file-picker")', 'bundle preview');
  await delay(1000);
  await shot('explore');

  // 5. Editor on a demo skill.
  await click('[data-route=library]');
  await click('[data-control=category-user]');
  await until('document.querySelector("[data-control=row-pdf-forms]")', 'pdf-forms');
  await click('[data-control=row-pdf-forms]');
  await until('[...document.querySelectorAll("#reader-screen button")].some(b => b.textContent.trim() === "Edit skill")', 'reader');
  await textButton('Edit skill');
  await until('document.querySelector(".editor-workspace .editor-toolbar")', 'editor');
  await delay(1200);
  await shot('editor');
  await send('Emulation.clearDeviceMetricsOverride').catch(() => {});
} finally {
  await app.close();
}
