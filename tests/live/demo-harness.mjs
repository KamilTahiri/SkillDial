// Shared by capture-screenshots.mjs and capture-demo.mjs: a REAL SkillDial window running against a throwaway demo profile.
//
// The app starts with --home <temp folder>, which moves ~/.skilldial, every AI tool folder (~/.claude, ~/.agents,
// ~/.gemini, ~/.codex), AppData and the WebView2 profile into that folder, and gives it its own single-instance lock
// and MCP pipe. Your own library and running SkillDial are never read or touched. The window runs on a hidden desktop
// through ghostspawn and is driven over the DevTools protocol. assertPrivate() checks the visible page text for your user
// name, your home path and the names of the skills in your real ~/.skilldial/skills; every capture must call it first.
import { spawn, spawnSync } from 'node:child_process';
import { readdirSync } from 'node:fs';
import { mkdir, rm, writeFile } from 'node:fs/promises';
import { homedir, tmpdir, userInfo } from 'node:os';
import { join, resolve, sep } from 'node:path';

// The hidden-desktop launcher: ghostspawn (ghostrun was its earlier name). SKILLDIAL_GHOST overrides it.
const ghost = process.env.SKILLDIAL_GHOST ??
  (['ghostspawn', 'ghostrun'].find(name => spawnSync('where', [name], { stdio: 'ignore', windowsHide: true }).status === 0) ?? 'ghostspawn');

export const delay = ms => new Promise(done => setTimeout(done, ms));

// Words that must never appear in a capture. Only counted in the log, never printed.
// The library may still be in ~/.skillhub (before the 3.0 rename moved it), so both folders are read.
const realSkills = [...new Set(['.skilldial', '.skillhub'].flatMap(folder => {
  try {
    return readdirSync(join(homedir(), folder, 'skills'))
      .filter(name => !name.startsWith('.') && name.length > 3 && !['00-skilldial-bootstrap', '00-skillhub-bootstrap'].includes(name));
  } catch { return []; }
}))];
// The product name before 3.0 must not show in README captures either.
export const forbidden = [userInfo().username, homedir(), homedir().replaceAll('\\', '/'), 'SkillHub', ...realSkills].filter(Boolean);

// --- A generic demo profile -------------------------------------------------------------------------------------------
export const skill = (name, description, body) => `---\nname: ${name}\ndescription: ${description}\n---\n\n# ${name}\n\n${body}\n`;
const demo = {
  '.claude/skills/pdf-forms/SKILL.md': skill('pdf-forms', 'Fill and check PDF forms. Use when a task mentions a PDF form, AcroForm fields or a form to complete.', 'Read every field first, then fill them in order and verify the result.'),
  '.claude/skills/pdf-forms/reference.md': '# Field types\n\nText, checkbox, radio and signature fields.\n',
  '.claude/skills/react-testing/SKILL.md': skill('react-testing', 'Write React component tests. Use when adding or fixing tests for React components.', 'Test behaviour through the DOM with Testing Library.'),
  '.claude/skills/commit-messages/SKILL.md': skill('commit-messages', 'Write clear commit messages. Use before every git commit.', 'Imperative subject under 72 characters, then the why.'),
  '.claude/skills/incident-runbook/SKILL.md': skill('incident-runbook', 'Run a production incident. Use when an alert fires or a service is down.', 'Stabilize, communicate, then find the cause.'),
  '.claude/skills/api-docs/SKILL.md': skill('api-docs', 'Document HTTP APIs. Use when an endpoint is added or changed.', 'One example request and response per endpoint.'),
  '.agents/skills/react-testing/SKILL.md': skill('react-testing', 'Write React component tests. Use when adding or fixing tests for React components.', 'Use Vitest with jsdom and mock network calls.'),
  '.agents/skills/sql-review/SKILL.md': skill('sql-review', 'Review SQL migrations. Use when a migration or schema change is in a diff.', 'Check locks, defaults on large tables and rollback steps.'),
  '.agents/skills/terraform-plan/SKILL.md': skill('terraform-plan', 'Read Terraform plans. Use before applying infrastructure changes.', 'List every destroy and replace first.'),
  '.codex/skills/sql-review/SKILL.md': skill('sql-review', 'Review SQL migrations. Use when a migration or schema change is in a diff.', 'Check locks, defaults on large tables and rollback steps.'),
  '.gemini/skills/playwright-e2e/SKILL.md': skill('playwright-e2e', 'Write Playwright end-to-end tests. Use for browser flows such as sign-in or checkout.', 'Prefer role locators and web-first assertions.'),
  '.claude/projects/.keep': '',
  // README captures are always light, whatever theme Windows uses on the machine that takes them.
  '.skilldial/desktop.json': JSON.stringify({ Theme: 'light' }),
  'Projects/acme-web/README.md': '# acme-web\n',
  'Projects/acme-api/README.md': '# acme-api\n',
  'Projects/agency-work/billing-api/README.md': '# billing-api\n',
  'Projects/agency-work/web-portal/README.md': '# web-portal\n'
};

/**
 * Seeds a demo profile (plus extraFiles, home-relative paths to contents), starts the app on it under ghostspawn and
 * connects to its page. Returns the CDP helpers; call close() in a finally block to end the app and delete the profile.
 */
export async function startDemoApp(exe, { timeoutSeconds = 900, extraFiles = {} } = {}) {
  const home = join(tmpdir(), 'skilldial-demo-' + process.pid);
  if (!resolve(home).startsWith(resolve(tmpdir()) + sep)) throw new Error('The demo profile must live in the temp folder.');
  for (const [relative, content] of Object.entries({ ...demo, ...extraFiles })) {
    const path = join(home, ...relative.split('/'));
    await mkdir(join(path, '..'), { recursive: true });
    await writeFile(path, content);
  }
  const port = String(9400 + (process.pid % 400));
  const app = spawn(ghost, ['-t', String(timeoutSeconds), '--', exe, '--home', home], {
    env: { ...process.env, WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=' + port }, stdio: 'ignore'
  });
  let socket;
  const close = async () => {
    socket?.close();
    app.kill();
    await delay(1500);
    await rm(home, { recursive: true, force: true, maxRetries: 5, retryDelay: 500 });
  };
  try {
    let page;
    for (let attempt = 0; attempt < 90 && !page; attempt++) {
      try { page = (await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()).find(t => t.type === 'page' && t.url.startsWith('http://127.0.0.1:')); } catch { /* starting */ }
      if (!page) await delay(1000);
    }
    if (!page) throw new Error('The demo SkillDial window did not open.');
    socket = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise(done => socket.addEventListener('open', done, { once: true }));
  } catch (error) {
    await close();
    throw error;
  }
  let id = 0;
  const pending = new Map();
  socket.addEventListener('message', event => { const message = JSON.parse(event.data); pending.get(message.id)?.(message); });
  const send = (method, params = {}) => new Promise((done, fail) => {
    const requestId = ++id;
    pending.set(requestId, message => { pending.delete(requestId); message.error ? fail(new Error(message.error.message)) : done(message.result); });
    socket.send(JSON.stringify({ id: requestId, method, params }));
  });
  const evaluate = async expression => {
    const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? 'evaluation failed');
    return result.result.value;
  };
  const until = async (expression, label, timeout = 120000) => {
    const end = Date.now() + timeout;
    while (Date.now() < end) { if (await evaluate(expression)) return; await delay(300); }
    throw new Error('Timed out waiting for ' + label);
  };
  const click = selector => evaluate(`document.querySelector(${JSON.stringify(selector)})?.click()`);
  const textButton = text => evaluate(`[...document.querySelectorAll("button")].find(b => !b.closest("[hidden]") && b.textContent.trim() === ${JSON.stringify(text)})?.click()`);
  // The demo profile is the app's home folder: show it as ~ (both slash styles). A demo build may be newer or older
  // than the latest release: its update strip is not part of a capture.
  const tidy = () => evaluate(`(() => {
    const prefixes = ${JSON.stringify([home, home.replaceAll('\\', '/')])};
    const fix = text => prefixes.reduce((value, prefix) => value.split(prefix).join('~'), text);
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) { const next = fix(walker.currentNode.textContent); if (next !== walker.currentNode.textContent) walker.currentNode.textContent = next; }
    for (const input of document.querySelectorAll('input, textarea')) input.value = fix(input.value);
    for (const element of document.querySelectorAll('[title]')) element.title = fix(element.title);
    const banner = document.getElementById('update-banner');
    if (banner) banner.hidden = true;
  })()`);
  /** Throws, without saving anything, when a personal term is visible. */
  const assertPrivate = async name => {
    await tidy();
    const visible = await evaluate(`[document.body.innerText, ...[...document.querySelectorAll('input, textarea')].map(i => i.value),
      ...[...document.querySelectorAll('[title]')].map(e => e.title)].join('\\n').toLowerCase()`);
    const leaks = forbidden.filter(word => visible.includes(word.toLowerCase()));
    if (leaks.length) {
      if (process.env.SKILLDIAL_SHOW_LEAKS === '1') console.error('Matched: ' + leaks.join(', '));
      throw new Error(`Refusing to save ${name}: ${leaks.length} personal term(s) are visible (SKILLDIAL_SHOW_LEAKS=1 lists them).`);
    }
  };
  /** Leaves the inspect-only first launch and seeds a small realistic library (three niche skills Project-only). */
  const enableDemoLibrary = async () => {
    await evaluate(`(async () => {
      const { api } = await import('/js/api.js');
      await api.enableSync();
      await api.setScope({ scope: 'project', names: ['incident-runbook', 'terraform-plan', 'playwright-e2e'] });
      await api.onboarding(true);
    })()`);
    await evaluate('location.reload()');
    await until('document.readyState === "complete" && document.documentElement.dataset.mode === "active" && document.querySelector("#library-results .result-button")', 'library');
    await evaluate('document.querySelector("dialog[open]")?.close()');
  };
  return { home, send, evaluate, until, click, textButton, tidy, assertPrivate, enableDemoLibrary, close };
}
