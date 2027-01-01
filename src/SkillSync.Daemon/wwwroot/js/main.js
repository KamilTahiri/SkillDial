import { api } from './api.js';
import { Latest, PROVIDERS, PROVIDER_LABELS, READERS, deployment, installedProviders, skillKey, tagSlug } from './state.js';
import { icon } from './icons.js';
import { busy, button, confirmAction, h, modal, notify } from './ui.js';
import { createLibrary } from './components/skillList.js';
import { createReader } from './components/skillReader.js';
import { createEditor } from './components/skillEditor.js';
import { createExplore } from './components/explore.js';
import { showDestinationReview } from './components/destinationReview.js';
import { createSettings } from './components/statusBar.js';
import { openPalette } from './components/palette.js';
import { createWorkspaces } from './components/workspaces.js';
import { showOnboarding } from './components/onboarding.js';
import { enableSync, promptEnableSync, showInspection } from './components/inspect.js';

// Before any component reads its stored preferences (function declarations are hoisted).
migrateStorageKeys();

const views = Object.fromEntries(['library', 'reader', 'editor', 'explore', 'projects', 'settings']
  .map(name => [name, document.getElementById(name + '-screen')]));
const nav = document.getElementById('primary-nav');
const status = document.getElementById('connection-status');
const providerNames = PROVIDER_LABELS;
const providerButton = document.getElementById('provider-overview');
const themeButton = document.getElementById('quick-theme');
const updateBanner = document.getElementById('update-banner');
const inspectBanner = document.getElementById('inspect-banner');
const modeBadge = document.getElementById('mode-badge');
let mode = 'active';
let online = false;
for (const tab of nav.querySelectorAll('button')) { tab.prepend(icon(tab.dataset.route)); tab.title = tab.textContent.trim(); }
const snapshotJob = new Latest();
const detailJob = new Latest();
const systemTheme = matchMedia('(prefers-color-scheme: dark)');
let route = 'library';
let theme = 'system';
let detail;
let selectedKey;
let refreshTimer;
let guardPending = false;
let projectReturn;
let loaded = false;
let snapshot = { skills: [], tags: [], providers: [], appearance: {} };
let resolveFirstSnapshot;
const firstSnapshot = new Promise(resolve => { resolveFirstSnapshot = resolve; });
let lastEvent = 0;

const app = {
  updates: new Map(),
  setTheme,
  get theme() { return theme; },
  get snapshot() { return snapshot; },
  refresh,
  navigate,
  get fromProject() { return !!projectReturn; },
  showConnections: () => navigate('settings', { section: 'Connections' }),
  read,
  async openHistory(name, revision) {
    if (await read(name) && selectedKey === name && route === 'reader') reader.openHistory(revision);
  },
  edit: (data, { clone = false } = {}) => openEditor(data, clone),
  newSkill: () => openEditor(),
  cancelEditor: key => key ? read(key) : navigate('library'),
  updateDetail,
  review: (skill, target) => showDestinationReview(app, skill, target),
  refreshDiagnostics: () => { if (route === 'settings') settings.refreshDiagnostics(); },
  exploreCatalog: () => navigate('explore', { catalog: true }),
  showOnboarding: () => showOnboarding(app),
  directImport: () => explore.directImport(),
  applyUpdate,
  get mode() { return mode; },
  setMode,
  showInspection: () => showInspection(app, { onEnabled: afterEnable })
};

// Inspect-only first launch: a badge in the header and a strip under it until the user enables sync.
function setMode(next) {
  mode = next === 'inspect' ? 'inspect' : 'active';
  document.documentElement.dataset.mode = mode;
  const inspecting = mode === 'inspect';
  modeBadge.hidden = !inspecting;
  inspectBanner.hidden = !inspecting;
  if (!inspecting) { inspectBanner.replaceChildren(); return; }
  const enable = button([icon('sync'), 'Enable sync'], () => busy(enable, async () => { await enableSync(app); afterEnable(); }), 'primary small',
    { 'data-inspect-action': 'enable' });
  inspectBanner.replaceChildren(h('div', { class: 'update-strip-inner' },
    h('span', { class: 'update-strip-icon', 'aria-hidden': 'true' }, icon('info')),
    h('p', { class: 'update-strip-text' }, h('strong', {}, 'Inspect-only'),
      h('span', { class: 'muted' }, ' · SkillDial shows the skills already on this PC and has not written to any AI tool folder.')),
    h('div', { class: 'update-strip-actions' },
      button('What will sync do?', () => app.showInspection(), 'quiet small', { 'data-inspect-action': 'review' }), enable)));
}
function afterEnable() {
  setMode('active');
  api.preferences().then(data => { if (data.onboarding_completed === false) showOnboarding(app); }).catch(() => {});
}
modeBadge.addEventListener('click', () => app.showInspection());
window.addEventListener('skilldial:read-only', () => promptEnableSync(app));

// Self-update: checked a few seconds after start and every six hours. A slim strip under the header names the new
// version; "Later" hides it until a newer one appears (Settings › Updates and the command palette still offer it).
let updateInfo;
const DISMISSED_UPDATE = 'skilldial_dismissed_update';
const updateVersion = info => info?.latest_version ? 'v' + info.latest_version : (info?.latest_commit ?? '').slice(0, 7);
function dismissedUpdate() { try { return localStorage.getItem(DISMISSED_UPDATE); } catch { return null; } }
function showUpdate(info) {
  updateInfo = info?.update_available ? info : undefined;
  const version = updateVersion(updateInfo);
  updateBanner.hidden = !updateInfo || dismissedUpdate() === version;
  if (updateBanner.hidden) { updateBanner.replaceChildren(); return; }
  const apply = button([icon('download'), 'Update & Restart'], () => applyUpdate(), 'primary small',
    { 'data-update-action': 'apply', title: 'Install ' + version + ' and reopen SkillDial' });
  const later = button([icon('close')], () => {
    try { localStorage.setItem(DISMISSED_UPDATE, version); } catch { /* Storage blocked: hide for this session only. */ }
    updateBanner.hidden = true;
    document.getElementById('workspace').focus({ preventScroll: true });
  }, 'quiet small icon-only', { 'data-update-action': 'dismiss', 'aria-label': 'Hide this update notice until the next version', title: 'Later' });
  updateBanner.replaceChildren(h('div', { class: 'update-strip-inner' },
    h('span', { class: 'update-strip-icon', 'aria-hidden': 'true' }, icon('sync')),
    h('p', { class: 'update-strip-text' }, h('strong', {}, 'Update available: ' + version),
      info.current_version && h('span', { class: 'muted' }, ' · You have v' + info.current_version)),
    h('div', { class: 'update-strip-actions' }, apply, later)));
}
// Full-height screens (Explore) subtract the strip, so showing it never adds a page scrollbar.
const strips = new ResizeObserver(() => document.documentElement.style.setProperty('--update-strip-height',
  updateBanner.offsetHeight + inspectBanner.offsetHeight + 'px'));
strips.observe(updateBanner);
strips.observe(inspectBanner);
async function checkSkillDialUpdate(refresh) {
  try { showUpdate(await api.updateStatus(refresh)); } catch { /* Offline: try again later. */ }
}
async function applyUpdate(info = updateInfo) {
  if (!await confirmAction('Update SkillDial', (info?.summary ?? 'A newer SkillDial is available.') + ' SkillDial closes, installs the update and opens again.', 'Update & Restart', false)) return;
  const apply = updateBanner.querySelector('[data-update-action=apply]');
  if (apply) apply.disabled = true;
  try {
    const result = await api.applyUpdate();
    notify(result.message, { tone: result.started ? 'success' : 'warning', duration: 12000 });
  } catch (error) {
    notify(error.message, { tone: 'error' });
  } finally { if (apply) apply.disabled = false; }
}
setTimeout(() => checkSkillDialUpdate(true), 5000);
setInterval(() => checkSkillDialUpdate(true), 6 * 60 * 60_000);
const library = createLibrary(views.library, app);
const reader = createReader(views.reader, app);
const editor = createEditor(views.editor, app);
const explore = createExplore(views.explore, app);
const settings = createSettings(views.settings, app);
const workspaces = createWorkspaces(views.projects, app);

async function canLeave() {
  if (guardPending || (route === 'editor' && editor.isSaving) || (route === 'explore' && explore.isApplying)) return false;
  if (route !== 'editor' || !editor.isDirty) return true;
  guardPending = true;
  try {
    const discard = await confirmAction('Discard unsaved changes?', 'Your changes to this draft will be lost.', 'Discard changes');
    if (discard) editor.discard();
    return discard;
  } finally { guardPending = false; }
}

function activate(next, focus = true) {
  if (route !== next) {
    if (route === 'explore') explore.leave();
    if (route === 'settings') settings.leave();
    if (route === 'projects') workspaces.leave();
    if (route === 'reader') detailJob.cancel();
  }
  route = next;
  for (const [name, view] of Object.entries(views)) view.hidden = name !== next;
  for (const tab of nav.querySelectorAll('button')) {
    const parent = projectReturn ? 'projects' : 'library';
    const selected = tab.dataset.route === next || tab.dataset.route === parent && ['reader', 'editor'].includes(next);
    if (selected) tab.setAttribute('aria-current', 'page');
    else tab.removeAttribute('aria-current');
  }
  const hash = next === 'reader' && selectedKey ? 'skill/' + encodeURIComponent(selectedKey) : next === 'editor' ? 'library' : next;
  history.replaceState(null, '', '#' + hash);
  window.scrollTo(0, 0);
  if (focus) (views[next].querySelector('h1, input[type=search]') ?? document.getElementById('workspace')).focus({ preventScroll: true });
}

async function navigate(next, { focusSearch = false, catalog = false, section } = {}) {
  if (!await canLeave()) return false;
  const returning = route === 'reader' && next === 'library';
  const resume = route === 'reader' && next === 'projects' && projectReturn;
  projectReturn = undefined;
  if (next !== route) activate(next);
  if (resume) {
    // Keep the project form mounted, including unsaved selections, filters and scroll position.
    window.scrollTo(0, resume.scroll);
    resume.trigger?.focus({ preventScroll: true });
    return true;
  }
  if (next === 'library') {
    if (focusSearch) library.focusSearch();
    else if (returning) library.restore(selectedKey);
  }
  if (next === 'settings') settings.show(section);
  if (next === 'explore') explore.show(catalog);
  if (next === 'projects') workspaces.show();
  return true;
}

async function read(key, preloaded) {
  if (!await canLeave()) return false;
  if (route === 'library') library.remember(key);
  if (route === 'projects') projectReturn = { scroll: window.scrollY, trigger: document.activeElement };
  selectedKey = key;
  detail = undefined;
  reader.loading();
  activate('reader');
  if (preloaded) {
    updateDetail(preloaded);
    views.reader.querySelector('h1')?.focus({ preventScroll: true });
  } else await loadDetail(true);
  return true;
}

async function loadDetail(focus = false) {
  if (route !== 'reader' || !selectedKey) return;
  const job = detailJob.begin();
  try {
    const data = await api.detail(selectedKey, job.signal);
    if (!job.current() || route !== 'reader') return;
    detail = data;
    reader.render(data, snapshot, library.query);
    if (focus) views.reader.querySelector('h1')?.focus({ preventScroll: true });
  } catch (error) {
    if (job.current()) {
      if (detail && error.status !== 404) notify(error.message);
      else reader.failure(error.message);
    }
  }
}

function updateDetail(data) {
  if (route !== 'reader' || skillKey(data.skill) !== selectedKey && data.skill.name !== selectedKey) return;
  if ((detail?.skill?.revision ?? 0) > (data.skill.revision ?? 0)) return;
  detailJob.cancel();
  detail = data;
  reader.render(data, snapshot, library.query);
  refresh();
}

async function openEditor(data, clone) {
  if (!await canLeave()) return;
  editor.start(data, snapshot, clone);
  activate('editor');
}

// Upstream update inbox for imported skills: checked at startup and every 30 minutes (ETag-revalidated on GitHub).
let updatesChecked = 0;
async function checkUpdates(force = false) {
  if (!force && Date.now() - updatesChecked < 30 * 60_000) return;
  updatesChecked = Date.now();
  try {
    const { updates, failures = [], automatic = [] } = !force && app.mode === 'active'
      ? await api.checkSkillUpdates() : await api.updates(force);
    for (const item of automatic) {
      if (item.error) notify(item.name + ' was not updated. ' + item.error, { tone: 'warning' });
      else notify('Auto-updated ' + item.name + '.', { tone: 'success', action: 'History', run: () => app.openHistory(item.name) });
    }
    if (automatic.some(item => !item.error)) await refresh();
    if (failures.length) notify('Could not check ' + failures.length + (failures.length === 1 ? ' source.' : ' sources.'), {
      tone: 'warning', duration: 15000, action: 'Details', run: () => modal('Source checks',
        failures.map(item => h('p', { class: 'path' }, item.title + ' · ' + item.repo + ' · ' + item.check_error)))
    });
    app.updates = new Map(updates.map(update => [update.name, update]));
    library.update(snapshot);
    if (route === 'reader') await loadDetail();
  } catch (error) {
    notify('Update check failed. ' + error.message, { tone: 'warning', action: 'Retry', run: () => checkUpdates(true) });
  }
}
setInterval(() => checkUpdates(), 10 * 60_000);
app.checkUpdates = checkUpdates;

async function refresh() {
  const job = snapshotJob.begin();
  try {
    // Badges are cosmetic: if they cannot load, skills still show their initials.
    const [skills, tags, providers, appearance] = await Promise.all([api.skills('', job.signal), api.tags(job.signal), api.providers(job.signal),
      api.appearance(job.signal).then(result => result.skills ?? {}, error => { if (error.name === 'AbortError') throw error; return snapshot.appearance ?? {}; })]);
    if (!job.current()) return;
    snapshot = { skills, tags, providers, appearance };
    const firstLoad = !loaded;
    loaded = true;
    if (firstLoad) resolveFirstSnapshot();
    if (firstLoad) setTimeout(() => checkUpdates(), 4000);
    renderProviderButton();
    library.update(snapshot);
    if (route === 'reader') await loadDetail();
    if (route === 'settings') settings.refreshDiagnostics();
  } catch (error) {
    if (job.current()) {
      if (!loaded) library.error(error.message);
      else notify('Could not refresh: ' + error.message);
    }
  }
}

function scheduleRefresh() {
  if (refreshTimer) return;
  refreshTimer = setTimeout(() => {
    refreshTimer = undefined;
    refresh();
  }, 160);
}
function renderProviderButton() {
  const providers = installedProviders(snapshot.providers);
  const count = providers.length;
  const issues = snapshot.skills.filter(skill => skill.source_category !== 'system' &&
    deployment(skill, providers).issues.length).length;
  const label = loaded ? count + (count === 1 ? ' AI Provider Connected' : ' AI Providers Connected') : 'Checking providers';
  const tooltip = label + (count ? ': ' + providers.map(id => providerNames[id]).join(', ') : '') +
    (issues ? ' · ' + issues + (issues === 1 ? ' skill needs' : ' skills need') + ' attention' : '') +
    (online ? '' : ' · Reconnecting to SkillDial');
  providerButton.disabled = !loaded;
  providerButton.classList.toggle('offline', !online);
  providerButton.classList.toggle('no-providers', !count);
  providerButton.classList.toggle('has-issues', online && count > 0 && issues > 0);
  providerButton.setAttribute('aria-label', tooltip);
  // At most three logos in the header; the rest collapse into "+N" (the tooltip and the dialog list every provider).
  const shown = providers.length > 3 ? providers.slice(0, 3) : providers;
  providerButton.querySelector('.provider-overview-icons').replaceChildren(...shown.map(icon),
    ...(providers.length > shown.length ? [h('span', { class: 'provider-overview-more' }, '+' + (providers.length - shown.length))] : []));
  providerButton.classList.toggle('has-overflow', providers.length > shown.length);
  providerButton.querySelector('.provider-overview-count').textContent = loaded ? count + (count === 1 ? ' tool' : ' tools') : '–';
  providerButton.title = tooltip;
}
function connection(connected) {
  online = connected;
  status.textContent = connected ? 'Connected to local SkillDial' : 'Reconnecting to SkillDial';
  renderProviderButton();
}

providerButton.addEventListener('click', () => {
  const installed = installedProviders(snapshot.providers);
  const skills = snapshot.skills.filter(skill => skill.source_category !== 'system')
    .map(skill => deployment(skill, installed));
  const rows = Object.entries(PROVIDERS).map(([id, label]) => {
    const provider = snapshot.providers.find(item => item.provider === id);
    const detected = installed.includes(id);
    const synced = skills.filter(skill => skill.synced.includes(id) || skill.originals.includes(id)).length;
    const issues = skills.filter(skill => skill.issues.includes(id)).length;
    return h('li', { class: 'provider-overview-row' }, h('div', { class: 'provider-overview-name' }, icon(id), h('strong', {}, label)),
      h('p', { class: detected ? 'ok' : 'muted' }, detected ? 'Detected · ' + synced + (synced === 1 ? ' skill synced' : ' skills synced') : 'Not detected',
        issues > 0 && h('span', { class: 'warning' }, ' · ' + issues + ' need attention')),
      detected && provider.skills_root && h('code', { class: 'path' }, provider.skills_root));
  });
  // Cursor and Copilot get no copy of their own: they load the Claude and Codex folders.
  for (const [id, label] of Object.entries(READERS)) {
    const provider = snapshot.providers.find(item => item.provider === id);
    rows.push(h('li', { class: 'provider-overview-row' }, h('div', { class: 'provider-overview-name' }, icon(id), h('strong', {}, label)),
      h('p', { class: provider?.is_installed ? 'ok' : 'muted' }, (provider?.is_installed ? 'Detected · ' : 'Not detected · ') +
        (provider?.summary ?? 'Reads the Claude and Codex skill folders.'))));
  }
  const dialog = modal('AI providers', [
    !online && h('p', { class: 'warning' }, 'Reconnecting to SkillDial. Showing last detected providers.'),
    h('ul', { class: 'provider-overview-list' }, rows)
  ], button('Connection settings', () => {
    dialog.addEventListener('close', app.showConnections, { once: true });
    dialog.close();
  }, 'primary'));
});

function startEvents() {
  const events = new EventSource('/api/v1/events');
  events.addEventListener('connected', () => { connection(true); scheduleRefresh(); });
  events.addEventListener('activity', event => {
    const sequence = Number(event.lastEventId);
    if (lastEvent && sequence !== lastEvent + 1) scheduleRefresh();
    lastEvent = sequence;
    scheduleRefresh();
  });
  events.addEventListener('reset', () => { lastEvent = 0; scheduleRefresh(); });
  events.addEventListener('error', () => connection(false));
  window.addEventListener('pagehide', () => events.close(), { once: true });
}

function applyTheme(value) {
  theme = ['system', 'dark', 'light'].includes(value) ? value : 'system';
  const effective = theme === 'system' ? systemTheme.matches ? 'dark' : 'light' : theme;
  // Switch colors in one frame; per-control transitions would otherwise fade every surface separately.
  document.documentElement.classList.add('theme-switching');
  document.documentElement.dataset.theme = effective;
  requestAnimationFrame(() => requestAnimationFrame(() => document.documentElement.classList.remove('theme-switching')));
  const dark = effective === 'dark';
  themeButton.title = dark ? 'Switch to light theme' : 'Switch to dark theme';
  themeButton.setAttribute('aria-label', themeButton.title);
  themeButton.replaceChildren(icon(dark ? 'sun' : 'moon'));
  const match = document.getElementById('match-windows-theme');
  if (match) match.checked = theme === 'system';
  window.chrome?.webview?.postMessage(JSON.stringify({ type: 'theme', theme: effective }));
}
systemTheme.addEventListener('change', () => { if (theme === 'system') applyTheme(theme); });

nav.addEventListener('click', event => {
  const destination = event.target.closest('button')?.dataset.route;
  if (destination) navigate(destination);
});
document.getElementById('brand-home').addEventListener('click', () => navigate('library'));
function paletteCommands() {
  const dark = document.documentElement.dataset.theme === 'dark';
  return [
    updateInfo && { group: 'Actions', label: 'Update SkillDial to ' + updateVersion(updateInfo), hint: 'Install the new version and restart', icon: 'download', run: () => applyUpdate() },
    { group: 'Actions', label: 'New skill', icon: 'plus', run: () => app.newSkill() },
    { group: 'Actions', label: 'Import from URL / File', hint: 'GitHub link, owner/repo, SKILL.md or .skillpack.zip', icon: 'download', run: () => navigate('explore').then(done => done && explore.directImport()) },
    { group: 'Actions', label: 'Search the library', icon: 'search', shortcut: '/', run: () => navigate('library', { focusSearch: true }) },
    { group: 'Actions', label: dark ? 'Switch to light theme' : 'Switch to dark theme', icon: dark ? 'sun' : 'moon', run: () => setTheme(dark ? 'light' : 'dark').catch(error => notify(error.message)) },
    { group: 'Actions', label: 'Verify & Sync All Folders', hint: 'Check every AI tool folder and repair missing copies', icon: 'sync', run: reconcile },
    { group: 'Actions', label: 'Back up library', hint: 'Download every skill with tags, scope and badges', icon: 'download', run: () => import('./components/skillPacks.js').then(module => module.exportPack([])).catch(error => notify(error.message, { tone: 'error' })) },
    { group: 'Actions', label: 'Add a project workspace', icon: 'plus', run: () => navigate('projects').then(done => done && workspaces.addProject()) },
    { group: 'Actions', label: 'Test skill triggers', hint: 'See which skill would load for a sample prompt', icon: 'search', run: () => import('./components/libraryHealth.js').then(module => module.showTriggerTester(app)) },
    { group: 'Actions', label: 'Run Library Audit', hint: 'Skill Doctor for every skill: collisions, missing companions, budget', icon: 'check', run: () => import('./components/libraryHealth.js').then(module => module.showLibraryAudit(app)) },
    { group: 'Actions', label: 'Context budget & scope', hint: 'Always-loaded tokens by pack; move packs to Project-only', icon: 'filters', run: () => import('./components/libraryHealth.js').then(module => module.showBudget(app)) },
    { group: 'Actions', label: 'Run Welcome Guide', icon: 'info', run: () => showOnboarding(app) },
    { group: 'Go to', label: 'Library', icon: 'library', run: () => navigate('library') },
    { group: 'Go to', label: 'Explore community skills', icon: 'explore', run: () => navigate('explore') },
    { group: 'Go to', label: 'Projects', icon: 'projects', run: () => navigate('projects') },
    { group: 'Go to', label: 'Settings › Connections', icon: 'settings', run: () => navigate('settings', { section: 'Connections' }) },
    { group: 'Go to', label: 'Settings › General', icon: 'settings', run: () => navigate('settings', { section: 'General' }) },
    { group: 'Go to', label: 'Settings › Diagnostics', icon: 'settings', run: () => navigate('settings', { section: 'Diagnostics' }) }
  ].filter(Boolean);
}

async function reconcile() {
  const dismiss = notify('Checking every AI tool folder…', { duration: 60000 });
  try {
    const report = (await api.resync()).report ?? {};
    dismiss();
    notify('Verified: ' + (report.syncedDestinations ?? 0) + ' synced, ' + (report.conflictedDestinations ?? 0) + ' conflicts, ' +
      (report.missingDestinations ?? 0) + ' missing.', { tone: report.conflictedDestinations || report.failedDestinations ? 'warning' : 'success' });
    refresh();
  } catch (error) {
    dismiss();
    notify(error.message, { tone: 'error' });
  }
}

document.getElementById('palette-button').addEventListener('click', () => openPalette(app, paletteCommands()));

document.addEventListener('keydown', event => {
  if (event.defaultPrevented || document.querySelector('dialog[open]')) return;
  const key = event.key.toLowerCase();
  const editable = event.target.closest?.('input, textarea, select, [contenteditable="true"]');
  if ((event.ctrlKey || event.metaKey) && key === 'k') {
    event.preventDefault();
    openPalette(app, paletteCommands());
  } else if (key === '/' && !editable && !event.ctrlKey && !event.metaKey) {
    event.preventDefault();
    navigate('library', { focusSearch: true });
  } else if ((event.ctrlKey || event.metaKey) && key === 's' && route === 'editor') {
    event.preventDefault();
    editor.save();
  }
});
window.addEventListener('beforeunload', event => {
  if (route === 'editor' && editor.isDirty) event.preventDefault();
});

// 3.0: SkillHub was renamed to SkillDial. The desktop profile (drafts, list preferences) is copied over by the app;
// move its "skillhub…" keys to the matching "skilldial…" names once, keeping any value already stored under the new name.
function migrateStorageKeys() {
  try {
    const legacy = [];
    for (let index = 0; index < localStorage.length; index++) {
      const key = localStorage.key(index);
      if (key?.startsWith('skillhub')) legacy.push(key);
    }
    for (const key of legacy) {
      const renamed = 'skilldial' + key.slice('skillhub'.length);
      if (localStorage.getItem(renamed) === null) localStorage.setItem(renamed, localStorage.getItem(key));
      localStorage.removeItem(key);
    }
  } catch { /* Storage blocked: preferences start fresh. */ }
}

async function migrateTags() {
  let previous;
  try { previous = JSON.parse(localStorage.getItem('skilldial_custom_tags') ?? '[]'); } catch { return; }
  if (!Array.isArray(previous) || !previous.length) return;
  const valid = [];
  for (const tag of previous) {
    try { valid.push(tagSlug(tag)); } catch { /* Invalid legacy tags were never accepted by the daemon. */ }
  }
  try {
    for (const tag of new Set(valid)) await api.createTag(tag);
    localStorage.removeItem('skilldial_custom_tags');
  } catch { /* Leave the old copy available for retry on next startup. */ }
}
let themeWrites = 0;
let confirmedTheme = theme;
let themeQueue = Promise.resolve();
function setTheme(next) {
  const id = ++themeWrites;
  applyTheme(next);
  const operation = themeQueue.then(() => api.theme(next)).then(result => {
    confirmedTheme = result.theme;
    if (id === themeWrites) applyTheme(confirmedTheme);
  }).catch(error => {
    if (id === themeWrites) applyTheme(confirmedTheme);
    throw error;
  });
  themeQueue = operation.catch(() => {});
  return operation;
}
themeButton.addEventListener('click', () => {
  const dark = document.documentElement.dataset.theme === 'dark';
  setTheme(dark ? 'light' : 'dark').catch(error => notify(error.message));
});
applyTheme('system');
api.preferences().then(data => {
  if (!themeWrites) applyTheme(confirmedTheme = data.theme);
  // First launch: Inspect-only shows what SkillDial found first; the welcome sheet follows once sync is enabled.
  api.syncMode().then(state => {
    setMode(state.mode);
    if (state.mode === 'inspect') firstSnapshot.then(() => app.showInspection());
    else if (data.onboarding_completed === false) firstSnapshot.then(() => showOnboarding(app));
  }).catch(() => { if (data.onboarding_completed === false) firstSnapshot.then(() => showOnboarding(app)); });
}).catch(() => {}).finally(() => { themeButton.disabled = false; });
migrateTags().finally(() => {
  refresh();
  startEvents();
});
const initialRoute = location.hash.slice(1);
if (['explore', 'settings', 'projects'].includes(initialRoute)) navigate(initialRoute);
if (initialRoute.startsWith('skill/')) {
  try { read(decodeURIComponent(initialRoute.slice(6))); } catch { navigate('library'); }
}
