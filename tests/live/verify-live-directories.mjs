// Checks linked directories (2.2) in the REAL SkillDial window: + Add directory, the Directories rows, Remove directory and
// Detach, with the copies verified on disk. Run it through tests/live/run-hidden.mjs (temp --home, hidden desktop, debugging
// port in SKILLDIAL_DEBUG_PORT). The project folders live in a temp folder that is deleted afterwards.
//
//   SKILLDIAL_SHOTS=<folder> node tests/live/verify-live-directories.mjs
import { existsSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const port = process.env.SKILLDIAL_DEBUG_PORT ?? '9333';
const shots = process.env.SKILLDIAL_SHOTS;
if (shots) mkdirSync(shots, { recursive: true });
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let targets = [];
for (let attempt = 0; attempt < 60 && !targets.some(t => t.type === 'page' && t.url.startsWith('http://127.0.0.1:')); attempt++) {
  if (attempt > 0) await delay(1000);
  try { targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json(); } catch { /* not ready */ }
}
const page = targets.find(t => t.type === 'page' && t.url.startsWith('http://127.0.0.1:'));
if (!page) { console.error('No SkillDial page found on the debugging port.'); process.exit(2); }
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(resolve => socket.addEventListener('open', resolve, { once: true }));
let id = 0;
const pending = new Map();
const errors = [];
socket.addEventListener('message', event => {
  const message = JSON.parse(event.data);
  if (message.method === 'Runtime.exceptionThrown') errors.push(message.params.exceptionDetails.exception?.description ?? 'exception');
  pending.get(message.id)?.(message);
});
const send = (method, params = {}) => new Promise(resolve => {
  const requestId = ++id;
  pending.set(requestId, resolve);
  socket.send(JSON.stringify({ id: requestId, method, params }));
});
const evaluate = async expression => {
  const message = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
  if (message.result?.exceptionDetails) throw new Error(message.result.exceptionDetails.exception?.description ?? 'evaluation failed');
  return message.result?.result?.value;
};
const until = async (expression, label, timeout = 60000) => {
  const end = Date.now() + timeout;
  while (Date.now() < end) { if (await evaluate(expression)) return; await delay(300); }
  throw new Error('Timed out waiting for ' + label);
};
const untilFile = async (path, present, label, timeout = 30000) => {
  const end = Date.now() + timeout;
  while (Date.now() < end) { if (existsSync(path) === present) return true; await delay(300); }
  return false;
};
const shot = async name => {
  if (!shots) return;
  await delay(350);
  const { result } = await send('Page.captureScreenshot', { format: 'png' });
  writeFileSync(join(shots, name + '.png'), Buffer.from(result.data, 'base64'));
};
const failures = [];
const check = (condition, message) => { console.log((condition ? 'PASS ' : 'FAIL ') + message); if (!condition) failures.push(message); };
const js = value => JSON.stringify(value);
// The newest open dialog (a fresh profile may also show the onboarding guide underneath).
const dialog = '[...document.querySelectorAll("dialog[open]")].at(-1)';
const lastDialogButton = `[...${dialog}.querySelectorAll("button")].at(-1).click()`;

const root = join(tmpdir(), 'skilldial-live-dirs-' + process.pid);
const primary = join(root, 'Clientwork');
const portals = join(root, 'Projects', 'Portals');
const child = join(portals, 'billing');
for (const folder of [primary, child]) mkdirSync(folder, { recursive: true });
const copy = folder => join(folder, '.claude', 'skills', 'live-check', 'SKILL.md');

try {
  await send('Runtime.enable');
  await send('Page.enable');
  await send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });
  await until('!!document.querySelector("[data-route=projects]")', 'the app shell');
  // A fresh profile opens the onboarding guide: skip it, as a first-time user would.
  await until('document.querySelector("dialog.onboarding[open] [aria-label=Close]")', 'the onboarding guide');
  await evaluate('document.querySelector("dialog.onboarding[open] [aria-label=Close]").click()');
  await until('!document.querySelector("dialog.onboarding[open]")', 'the onboarding guide to close');
  // A Project-only skill in a project folder, set up through the app's own API module.
  await evaluate(`(async () => {
    const { api } = await import('/js/api.js');
    await api.setScope({ scope: 'project', names: ['live-check'] });
    const project = await api.addWorkspace(${js(primary)}, 'Clientwork');
    await api.updateWorkspace(project.id, { skills: ['live-check'], targets: ['claude', 'codex', 'gemini'] });
  })()`);
  check(await untilFile(copy(primary), true), 'the project folder received live-check');

  await evaluate('document.querySelector("[data-route=library]").click()');
  await evaluate('document.querySelector("[data-route=projects]").click()');
  await until('[...document.querySelectorAll("#projects-screen .workspace-tab")].some(b => b.textContent.includes("Clientwork"))', 'the Clientwork project');
  await evaluate('[...document.querySelectorAll("#projects-screen .workspace-tab")].find(b => b.textContent.includes("Clientwork")).click()');
  await until('document.querySelector("#projects-screen [data-directories] [data-add-directory]")', 'the Folder section with + Add directory');
  check(await evaluate('document.querySelector("#projects-screen [data-directories-toggle] strong").textContent') === 'Folder', 'a single-folder project shows Folder');
  check(await evaluate('!!(document.querySelector("#projects-screen [data-directories]").compareDocumentPosition(document.querySelector("#projects-screen [data-active-group]")) & Node.DOCUMENT_POSITION_FOLLOWING)'),
    'Directories sit above the skills list');
  check(await evaluate('document.querySelector("#projects-screen [data-directories] .directories-body").hidden'), 'the Directories panel starts folded');
  check(await evaluate('document.querySelector("#projects-screen [data-directories] .directories-alerts").textContent') === '', 'a healthy bar shows no alert text');
  await evaluate('document.querySelector("#projects-screen [data-directories-toggle]").click()');
  await until('!document.querySelector("#projects-screen [data-directories] .directories-body").hidden', 'the Directories panel to open');
  // Say it once: the header shows the single folder's path and file count, so the opened panel repeats neither.
  const singleBody = await evaluate('document.querySelector("#projects-screen [data-directories] .directories-body").textContent');
  check(!singleBody.includes(primary) && !/files written/.test(singleBody), 'the opened Folder panel repeats neither the path nor the file count');
  check(/files written/.test(await evaluate('document.querySelector("#projects-screen .workspace-head [data-project-summary]")?.textContent ?? ""')), 'the header shows the file count');

  // + Add directory: an umbrella folder elsewhere gets the same skills in each subfolder.
  await evaluate('document.querySelector("#projects-screen [data-add-directory]").click()');
  await until('document.querySelector("dialog[open][data-add-directory-dialog] [data-add-directory-path]")', 'the Add directory dialog');
  await evaluate(`(() => { const box = document.querySelector("[data-add-directory-path]"); box.value = ${js(portals)}; box.dispatchEvent(new Event("input")); })()`);
  await evaluate('document.querySelector("[data-add-directory-umbrella]").click()');
  await shot('dir-1-add-dialog');
  await evaluate('document.querySelector("[data-add-directory-apply]").click()');
  await until('document.querySelectorAll("#projects-screen [data-directories] [data-directory]").length === 2', 'two directory rows');
  check(await untilFile(copy(child), true), 'the linked umbrella wrote live-check into its subfolder billing');
  check(!existsSync(copy(portals)), 'the umbrella folder itself received no copy');
  check(await evaluate('document.querySelectorAll("#projects-screen .workspace-tab").length') === 1, 'the linked folder is not listed as a project of its own');
  check(/2 directories/.test(await evaluate('document.querySelector("#projects-screen .workspace-tab small").textContent')), 'the project tab says 2 directories');
  check(/Directories \(2\)/.test(await evaluate('document.querySelector("#projects-screen [data-directories-toggle]").textContent')), 'the bar says Directories (2)');
  check(!/directories/.test(await evaluate('document.querySelector("#projects-screen .workspace-head [data-project-summary]")?.textContent ?? ""')),
    'the header leaves the directory count to the bar');
  check(await evaluate('!document.querySelector("#projects-screen [data-directories] .directories-body details:not(.directory-menu)")'), 'subfolders are not behind a second toggle');
  check(/1 subfolder gets the skills.*billing/.test(await evaluate('document.querySelector("#projects-screen [data-directories] [data-directory]:last-child [data-umbrella-children]")?.textContent ?? ""')),
    'the linked directory lists its umbrella subfolder');
  check(await evaluate('[...document.querySelectorAll("#projects-screen [data-umbrella-children] .chip")].every(chip => chip.checkVisibility())'),
    'umbrella subfolders show as soon as the panel is open');
  check(await evaluate('getComputedStyle(document.querySelector("#projects-screen [data-umbrella-children] .chips")).maxHeight') === '220px',
    'the subfolder list scrolls inside a capped area');
  check(await evaluate('[...document.querySelectorAll("#projects-screen [data-detach-directory]")].every(b => !b.checkVisibility())'), 'Detach stays inside the ⋯ menu');
  check(await evaluate('document.documentElement.scrollWidth <= innerWidth'), 'Projects has no horizontal overflow');
  await evaluate('window.scrollTo(0, 0)');
  await shot('dir-2-directories');

  // Remove project warns about every directory; cancel.
  await evaluate('document.querySelector("#projects-screen [data-remove-project]").click()');
  await until(`${dialog}?.textContent.includes("all 2 of its directories")`, 'the Remove project warning');
  await shot('dir-3-remove-project');
  await evaluate(`[...${dialog}.querySelectorAll("button")].find(b => b.textContent === "Cancel").click()`);
  await until('!document.querySelector("dialog[open]")', 'the dialog to close');

  // Remove directory on the linked folder: only its copies go.
  await evaluate('document.querySelector("#projects-screen [data-directories] [data-directory]:last-child [data-remove-directory]").click()');
  await until(`${dialog}?.textContent.includes("1 other directory keeps the skills")`, 'the Remove directory confirmation');
  await evaluate(lastDialogButton);
  await until('document.querySelectorAll("#projects-screen [data-directories] [data-directory]").length === 1', 'one directory row');
  check(await untilFile(copy(child), false), 'Remove directory deleted the linked folder\'s copy');
  check(existsSync(copy(primary)), 'the primary folder kept its copy');

  // Detach: the folder becomes its own project and keeps its copies.
  await evaluate('document.querySelector("#projects-screen [data-add-directory]").click()');
  await until('document.querySelector("dialog[open][data-add-directory-dialog] [data-add-directory-path]")', 'the Add directory dialog');
  await evaluate(`(() => { const box = document.querySelector("[data-add-directory-path]"); box.value = ${js(portals)}; box.dispatchEvent(new Event("input")); })()`);
  await evaluate('document.querySelector("[data-add-directory-umbrella]").click()');
  await evaluate('document.querySelector("[data-add-directory-apply]").click()');
  await until('document.querySelectorAll("#projects-screen [data-directories] [data-directory]").length === 2', 'two directory rows again');
  await evaluate('document.querySelector("#projects-screen [data-directories] [data-directory]:last-child [data-directory-menu]").click()');
  await until('[...document.querySelectorAll("#projects-screen [data-detach-directory]")].some(b => b.checkVisibility())', 'the ⋯ menu');
  await shot('dir-4-menu');
  await evaluate('[...document.querySelectorAll("#projects-screen [data-detach-directory]")].find(b => b.checkVisibility()).click()');
  await until(`${dialog}?.textContent.includes("becomes its own project")`, 'the Detach confirmation');
  await evaluate(lastDialogButton);
  await until('document.querySelectorAll("#projects-screen .workspace-tab").length === 2', 'the detached project in the list');
  check(await evaluate('[...document.querySelectorAll("#projects-screen .workspace-tab")].some(b => b.textContent.includes("Portals"))'), 'the detached folder is the project Portals');
  check(existsSync(copy(child)), 'Detach kept the copies');
  check(errors.length === 0, 'No uncaught page errors' + (errors.length ? ': ' + errors.join(' | ') : ''));
} catch (error) {
  failures.push(error.message);
  console.log('FAIL ' + error.message);
} finally {
  socket.close();
  try { rmSync(root, { recursive: true, force: true }); } catch { /* the app may still hold a handle */ }
}
console.log(failures.length ? `\n${failures.length} linked-directory check(s) failed` : '\nAll linked-directory checks passed');
process.exit(failures.length ? 1 : 0);
