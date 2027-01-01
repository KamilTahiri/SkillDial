import { api } from '../api.js';
import { Latest, PROVIDER_LABELS as LABELS, READERS, deployment, installedProviders } from '../state.js';
import { icon } from '../icons.js';
import { h, button, heading, panel, field, select, disclosure, confirmAction, errorText, busy, notify, copy, fill, modal, download, relativeTime as when } from '../ui.js';
import { renderDiff } from '../diff.js';
import { exportPack, exportPicker, reviewPack } from './skillPacks.js';

const REAPPLY_HINT = 'Re-applies SkillDial’s MCP connection in this tool’s config file if an update overwrote it.';
// Tools whose MCP settings SkillDial does not write, and how to add SkillDial by hand.
const MANUAL_MCP = {
  copilot: 'Copilot reads MCP servers from VS Code’s mcp.json or the Copilot CLI settings. Add a server with the command SkillDial.exe and the argument mcp-stdio.'
};
const PROVIDER_LABELS = { ...LABELS, canonical: 'SkillDial' };
const PROVIDER_ICONS = { codex: 'codex', gemini: 'gemini', claude: 'claude', canonical: 'library', home: 'explore' };
// Engine activity kinds, shown as plain-language badges in Recent Operations.
const ACTIVITY = {
  synced: { label: 'Synced', icon: 'sync', tone: 'ok' },
  ingested: { label: 'Imported', icon: 'download', tone: 'info' },
  auto_updated: { label: 'Auto-updated', icon: 'sync', tone: 'ok' },
  updated: { label: 'Updated', icon: 'edit', tone: 'info' },
  conflict: { label: 'Copy saved', icon: 'info', tone: 'muted' },
  review: { label: 'Reviewed', icon: 'check', tone: 'ok' },
  recognized: { label: 'Linked', icon: 'check', tone: 'ok' },
  withdrawn: { label: 'Removed copy', icon: 'unplug', tone: 'muted' },
  deleted: { label: 'Moved to Trash', icon: 'close', tone: 'muted' },
  error: { label: 'Problem', icon: 'close', tone: 'warn' },
  default: { label: 'Activity', icon: 'info', tone: 'muted' }
};
const CLIENT_PROVIDERS = { codex: 'codex', 'gemini-cli': 'gemini', antigravity: 'gemini', 'antigravity-ide': 'gemini', 'claude-code': 'claude', 'claude-desktop': 'claude', cursor: 'cursor' };

export function createSettings(root, app) {
  let tab = 'Connections';
  const jobs = new Latest();
  const diagnosticsJob = new Latest();
  let diagnosticsTab = 'Needs Review';
  let diagnosticsFilter = 'all';
  let updateDiagnostics;
  const tabs = h('nav', { class: 'settings-tabs', 'aria-label': 'Settings sections' });
  const content = h('div', { class: 'stack' });
  root.append(heading('Settings'), tabs, content);
  function renderTabs() {
    tabs.replaceChildren(...['Connections', 'General', 'Diagnostics'].map(name =>
      button(name, () => { tab = name; renderTabs(); load(); }, '', { 'aria-pressed': String(name === tab) })));
  }

  async function load() {
    const job = jobs.begin();
    const current = tab;
    updateDiagnostics = undefined;
    content.replaceChildren(h('p', { role: 'status' }, 'Loading ' + current.toLowerCase() + '…'));
    try {
      const data = current === 'Connections' ? await api.status(job.signal)
        : current === 'General' ? await api.preferences(null, job.signal) : await api.diagnostics(job.signal);
      if (!job.current()) return;
      if (current === 'Connections') renderConnections(data);
      else if (current === 'General') renderPreferences(data);
      else renderDiagnostics(data);
    } catch (error) {
      if (job.current()) content.replaceChildren(panel(errorText(error.message), button('Retry', load)));
    }
  }

  function renderConnections(status) {
    const clients = status.install?.mcp_clients ?? [];
    const installed = installedProviders(app.snapshot.providers);
    const skills = app.snapshot.skills.filter(skill => skill.source_category !== 'system').map(skill => deployment(skill, installed));
    const groups = Object.entries(LABELS).map(([id, label]) => {
      const items = clients.filter(client => CLIENT_PROVIDERS[client.client_id] === id).map(client => ({
        client, available: Boolean(client.app_running || (client.detected ?? (client.file_exists || client.parent_exists)))
      }));
      const provider = app.snapshot.providers.find(item => item.provider === id);
      // Cursor and Copilot load the Claude and Codex folders: a skill reaches them when it is synced to one of those.
      const via = id in READERS ? provider?.reads_from ?? [] : [id];
      const synced = skills.filter(skill => via.some(source => skill.synced.includes(source) || skill.originals.includes(source))).length;
      const issues = skills.filter(skill => via.some(source => skill.issues.includes(source))).length;
      const rank = items.some(item => item.client.is_registered) ? 0
        : items.some(item => item.available) || provider?.is_installed ? 1 : 2;
      return { id, label, items, provider, synced, issues, rank };
    }).filter(group => group.items.length || group.provider);
    const active = groups.filter(group => group.rank < 2);
    const missing = groups.filter(group => group.rank === 2);
    fill(content,
      active.length ? h('div', { class: 'connection-list' }, active.map(connectionCard))
        : h('div', { class: 'empty' }, h('h2', {}, 'No AI tools detected'),
          h('p', { class: 'muted' }, 'Install Codex, Gemini CLI, Antigravity or Claude. SkillDial detects them automatically; Cursor and Copilot load the Claude and Codex folders.')),
      missing.length > 0 && h('details', { class: 'connections-other' },
        h('summary', {}, 'Other supported AI tools not installed on this device (' + missing.length + ')'),
        h('ul', {}, missing.map(group => h('li', { class: 'connection-other-row' },
          h('span', { class: 'provider-mark', 'data-provider': group.id }, icon(group.id)),
          h('div', {}, h('strong', {}, group.label),
            h('p', { class: 'muted' }, group.id in READERS && group.provider?.summary
              ? group.provider.summary
              : 'Install ' + group.label + ' and SkillDial can connect it from here.')))))),
      githubAccess());
  }

  // Optional GitHub sign-in for Explore. Browsing works anonymously (skills.sh, tarballs and raw files do not use the
  // GitHub API quota); a token only raises the limit for stars and fallbacks from 60 to 5,000 requests an hour.
  function githubAccess() {
    const body = h('div', { class: 'stack' }, h('p', { class: 'muted', role: 'status' }, 'Checking GitHub access…'));
    const card = h('section', { class: 'connection-card github-access', 'aria-label': 'GitHub access', id: 'github-access' },
      h('header', { class: 'connection-head' },
        h('span', { class: 'provider-mark' }, icon('plug')),
        h('div', { class: 'connection-title' }, h('h2', {}, 'GitHub access for Explore'),
          h('p', { class: 'muted' }, 'Optional. Explore reads skills without the GitHub API quota; signing in only lifts the limit for star counts and fallbacks from 60 to 5,000 requests an hour.'))),
      body);
    const render = status => {
      const signedIn = status.mode !== 'anonymous';
      const quota = status.rate_remaining != null && status.rate_limit != null
        ? status.rate_remaining + ' of ' + status.rate_limit + ' API requests left this hour' : 'No GitHub API request made yet';
      const token = h('input', { class: 'input', type: 'password', autocomplete: 'off', spellcheck: 'false', placeholder: 'ghp_… or github_pat_…', 'aria-label': 'GitHub token' });
      const cli = h('input', { type: 'checkbox', checked: status.use_gh_cli });
      const save = data => api.setGithubAuth(data).then(next => { render(next); notify('GitHub access updated.'); });
      fill(body,
        h('p', {}, h('span', { class: 'status-badge ' + (signedIn ? 'ok' : 'muted') }, h('span', { class: 'status-badge-dot', 'aria-hidden': 'true' }),
          status.mode === 'token' ? 'Signed in with a saved token' : status.mode === 'gh-cli' ? 'Using the GitHub CLI sign-in' : 'Anonymous'),
          ' ', h('span', { class: 'muted' }, quota)),
        status.gh_cli_error && errorText(status.gh_cli_error),
        h('label', { class: 'check-row' }, cli, h('span', {}, 'Use my GitHub CLI sign-in (', h('code', {}, 'gh auth token'), ')')),
        status.can_store_token && h('div', { class: 'settings-row' },
          field(status.token_saved ? 'Replace saved token' : 'Personal access token', token,
            'A fine-grained token with no permissions is enough. It is stored encrypted for your Windows account and only sent to api.github.com.'),
          h('div', { class: 'row' },
            button('Save token', event => busy(event.currentTarget, () => save({ token: token.value })), 'small', { id: 'github-token-save' }),
            status.token_saved && button('Remove token', async event => {
              const control = event.currentTarget;
              if (await confirmAction('Remove token?', 'Delete the saved GitHub token from this device?', 'Remove token'))
                busy(control, () => save({ clear_token: true }));
            }, 'small danger'))));
      cli.addEventListener('change', () => busy(cli, () => save({ use_gh_cli: cli.checked })));
    };
    api.githubAuth().then(render).catch(error => fill(body, errorText(error.message)));
    return card;
  }

  function groupState(group) {
    if (group.issues) return ['Sync needs review', 'warn'];
    if (group.items.some(item => item.client.error)) return ['MCP needs review', 'warn'];
    if (group.items.some(item => item.client.restart_required)) return ['Restart required', 'warn'];
    if (group.items.some(item => item.client.is_registered)) return ['MCP connected', 'ok'];
    if (group.synced > 0) return ['Skills synced', 'info'];
    return ['Detected', 'muted'];
  }

  // Folder sync and MCP registration are separate: skills reach a tool through its skills folder,
  // while the MCP connection lets that tool create and edit skills through SkillDial.
  function connectionCard(group) {
    const [state, tone] = groupState(group);
    const registered = group.items.filter(item => item.client.is_registered).map(item => item.client.display_name);
    const evidence = group.items.map(item => item.client.install_evidence).find(Boolean);
    const folder = group.provider?.skills_root;
    const reader = group.id in READERS;
    const skillsLine = h('li', { class: 'capability', 'data-state': group.issues ? 'warn' : group.synced > 0 ? 'ok' : 'muted' }, icon('library'),
      h('span', {}, h('strong', {}, 'File sync'), ' ',
        reader ? (group.provider?.summary ?? '') + ' ' + group.synced + (group.synced === 1 ? ' skill reaches it.' : ' skills reach it.')
        : group.synced > 0
          ? group.synced + (group.synced === 1 ? ' skill synced' : ' skills synced') + (folder ? ' to ' + folder.replace(/\\/g, '/').replace(/^.*?\/(\.[^/]+)/, '~/$1') : '')
          : 'No skills synced yet',
        group.issues > 0 && h('span', { class: 'warning' }, ' · ' + group.issues + (group.issues === 1 ? ' needs' : ' need') + ' review')));
    const mcpLine = h('li', { class: 'capability', 'data-state': group.items.some(item => item.client.error || item.client.restart_required) ? 'warn' : registered.length ? 'ok' : 'muted' }, icon('plug'),
      h('span', {}, h('strong', {}, 'SkillDial tools (MCP)'), ' ',
        MANUAL_MCP[group.id] ? MANUAL_MCP[group.id]
        : registered.length ? 'Connected in ' + registered.join(' and ')
          : 'Not connected. Connect below so ' + group.label.split(' ')[0] + ' can create and update skills through SkillDial.'));
    return h('section', { class: 'connection-card', 'data-state': tone, 'aria-label': group.label },
      h('header', { class: 'connection-head' },
        h('span', { class: 'provider-mark', 'data-provider': group.id }, icon(group.id)),
        h('div', { class: 'connection-title' }, h('h2', {}, group.label),
          evidence && h('p', { class: 'muted' }, evidence)),
        h('span', { class: 'status-badge ' + tone }, h('span', { class: 'status-badge-dot', 'aria-hidden': 'true' }), state)),
      h('ul', { class: 'capabilities' }, skillsLine, mcpLine),
      group.id === 'claude' && claudeSkillsNote(),
      group.items.length > 0 && h('ul', { class: 'connection-clients' }, group.items.map(item => clientRow(group, item))));
  }

  // Claude Desktop's Skills screen lists skills saved in the claude.ai account. The app downloads them into a cache folder
  // and deletes anything else it finds there, so SkillDial cannot add skills to that screen from disk.
  function claudeSkillsNote() {
    const skills = app.snapshot.skills.filter(skill => skill.source_category === 'user' && !skill.is_catalog_only);
    const feedback = h('div', { role: 'status' });
    const zips = button([icon('download'), 'Download ZIPs for Claude upload'], () => busy(zips, async () => {
      for (const skill of skills) {
        const response = await fetch('/api/v1/skills/' + encodeURIComponent(skill.name) + '/bundle?format=claude');
        if (!response.ok) throw new Error('Could not prepare ' + skill.name + '.');
        download(skill.name + '.zip', await response.blob(), 'application/zip');
        await new Promise(resolve => setTimeout(resolve, 250));
      }
      feedback.replaceChildren(h('p', { class: 'muted' }, 'Saved ' + skills.length + ' ZIP files to Downloads. In Claude Desktop open Settings › Capabilities › Skills › Upload skill and choose each file.'));
    }, error => feedback.replaceChildren(errorText(error.message))), 'small', { disabled: !skills.length });
    return h('div', { class: 'claude-skills-note' }, icon('info'),
      h('div', { class: 'stack' },
        h('strong', {}, 'Where Claude reads your skills'),
        h('ul', {},
          h('li', {}, h('strong', {}, 'Claude Code and the Code tab in Claude Desktop'), ' load ~/.claude/skills, which SkillDial keeps in sync.'),
          h('li', {}, h('strong', {}, 'The Skills screen in Claude Desktop chat'), ' shows skills saved in your claude.ai account. Claude downloads those into its own cache and removes anything else from it, so they cannot be synced from disk. Upload a skill there once to use it in chat.')),
        h('div', { class: 'actions wrap' }, zips), feedback));
  }

  function clientRow(group, { client, available }) {
    const feedback = h('div', { role: 'status' });
    const [state, tone] = client.error ? ['Needs attention', 'warn'] : client.restart_required ? ['Restart required', 'warn']
      : client.is_registered ? ['MCP connected', 'ok'] : available ? ['MCP not connected', 'muted'] : ['Not installed', 'muted'];
    const action = client.is_registered ? 'repair' : 'connect';
    const update = button([icon(client.is_registered ? 'wrench' : 'plug'), client.is_registered ? 'Re-apply connection' : 'Connect'],
      () => updateClient(client, action, update, feedback), client.is_registered ? 'small' : 'primary small',
      { disabled: !available && !client.is_registered, title: client.is_registered ? REAPPLY_HINT : 'Add SkillDial to this tool’s MCP config file.',
        'aria-label': (client.is_registered ? 'Re-apply SkillDial connection for ' : 'Connect ') + client.display_name });
    const folder = client.client_id === 'antigravity' && group.provider?.provider_root
      ? group.provider.provider_root + '/antigravity/skills'
      : client.client_id === 'antigravity-ide' && group.provider?.provider_root
        ? group.provider.provider_root + '/config/skills' : group.provider?.skills_root;
    const menu = h('details', { class: 'action-menu' },
      h('summary', { class: 'btn small icon-only', 'aria-label': 'More actions for ' + client.display_name, title: 'More actions' }, icon('more')),
      h('div', { class: 'action-menu-list' },
        button([icon('copy'), 'Copy config path'], () => { menu.open = false; copy(client.config_path); }, 'quiet small'),
        folder && button([icon('copy'), 'Copy skills folder'], () => { menu.open = false; copy(folder); }, 'quiet small'),
        client.is_registered && button([icon('unplug'), 'Disconnect'], () => {
          menu.open = false;
          updateClient(client, 'remove', update, feedback);
        }, 'quiet small')));
    menu.addEventListener('keydown', event => {
      if (event.key === 'Escape' && menu.open) { event.stopPropagation(); menu.open = false; menu.firstElementChild.focus(); }
    });
    menu.addEventListener('focusout', event => { if (!menu.contains(event.relatedTarget)) menu.open = false; });
    const restart = client.restart_required && !client.error && h('div', { class: 'restart-hint' }, icon('restart'),
      h('span', {}, 'Restart ' + client.display_name + ' so it loads SkillDial.'),
      button([icon('check'), 'Done'], event => busy(event.currentTarget, async () => {
        await api.client(client.client_id, 'acknowledge');
        await load();
      }, error => feedback.replaceChildren(errorText(error.message))), 'quiet small', { 'aria-label': 'I restarted ' + client.display_name }));
    // Claude Desktop rewrites its config while it runs; applying the change needs Claude closed first.
    const claudeRestart = client.client_id === 'claude-desktop' && client.app_running && (!client.is_registered || client.restart_required) &&
      button([icon('restart'), 'Restart Claude to apply'], async event => {
        const control = event.currentTarget;
        if (!await confirmAction('Restart Claude Desktop',
          'SkillDial will close Claude Desktop, add its MCP connection while Claude is closed, check it, and start Claude again. Your chats are saved in your account. Continue?',
          'Restart Claude', false)) return;
        busy(control, async () => {
          const result = await api.restartClaude();
          if (result.error) throw new Error(result.error);
          notify(result.registered ? 'SkillDial is connected to Claude Desktop' + (result.relaunched ? ' and Claude is starting again.' : '.') : 'Claude restarted, but the connection was not saved.',
            { tone: result.registered ? 'success' : 'warning' });
          await load();
        }, error => feedback.replaceChildren(errorText(error.message)));
      }, 'primary small', { title: 'Close Claude, write the MCP setting, and start Claude again' });
    const runningHint = client.client_id === 'claude-desktop' && client.app_running && !client.is_registered &&
      h('p', { class: 'field-help' }, 'Claude Desktop is running. It overwrites its config when it saves, so connect with “Restart Claude to apply”.');
    return h('li', { class: 'connection-client' },
      h('div', { class: 'connection-client-main' },
        h('div', { class: 'connection-client-name' }, h('strong', {}, client.display_name),
          h('span', { class: 'status-badge small ' + tone }, h('span', { class: 'status-badge-dot', 'aria-hidden': 'true' }), state),
          client.is_registered && h('small', { class: 'field-help' }, REAPPLY_HINT)),
        h('div', { class: 'actions' }, claudeRestart, claudeRestart && !client.is_registered ? null : update, menu)),
      runningHint, claudeRestart ? null : restart, client.error && errorText(client.error), feedback);
  }

  async function updateClient(client, action, control, feedback) {
    const label = { remove: 'Disconnect', repair: 'Re-apply connection', connect: 'Connect' }[action] ?? action;
    const text = action === 'remove'
      ? 'Remove SkillDial from the ' + client.display_name + ' configuration? Your skills stay in place. The file is backed up first.'
      : label + ' SkillDial in the ' + client.display_name + ' configuration? An existing file is backed up before a change.';
    if (!(await confirmAction(label + ' ' + client.display_name, text, label, false))) return;
    busy(control, async () => {
      const result = await api.client(client.client_id, action);
      if (result.error) throw new Error(result.error);
      if (tab === 'Connections' && root.isConnected && !root.hidden) await load();
      app.refresh();
    }, error => feedback.replaceChildren(errorText(error.message)));
  }

  // Updates: GitHub Releases, or origin/main when this build came from a source checkout.
  function updatesSection() {
    const status = h('div', { class: 'stack', role: 'status' }, h('p', { class: 'muted' }, 'Checking for updates…'));
    const show = info => {
      const install = info.update_available && button([icon('download'), 'Update & Restart'], () => app.applyUpdate(info), 'primary');
      fill(status,
        h('p', {}, h('strong', {}, 'SkillDial ' + info.current_version),
          info.error ? '' : info.update_available ? ' · Update available' : ' · Up to date'),
        info.error && h('p', { class: 'warning' }, info.error),
        disclosure('Build details',
          info.current_commit && h('p', { 'data-current-commit': '' }, 'Commit ' + info.current_commit + (info.current_dirty ? ' + uncommitted changes' : '')),
          h('p', { class: 'muted' }, info.summary),
          h('p', { class: 'field-help' }, info.source === 'source-checkout' ? 'Source checkout · updates follow origin/main (git pull + install.ps1).'
            : info.source === 'gh-cli' ? 'Checked through the GitHub CLI.' : 'Checked against GitHub Releases.')),
        h('div', { class: 'actions wrap' }, install, button([icon('sync'), 'Check now'], event => busy(event.currentTarget, async () => show(await api.updateStatus(true)),
          error => status.append(errorText(error.message))), 'small')));
    };
    api.updateStatus(false).then(show).catch(error => fill(status, errorText(error.message)));
    return h('section', { class: 'settings-group' }, h('h2', {}, 'Updates'), status);
  }

  function renderPreferences(data) {
    const backup = button([icon('download'), 'Back up library'], () => busy(backup, () => exportPack([]),
      error => notify(error.message, { tone: 'error' })), 'primary');
    const restoreFile = h('input', { type: 'file', accept: '.zip,application/zip', hidden: true, 'data-restore-file': '',
      onchange: () => {
        const file = restoreFile.files?.[0];
        restoreFile.value = '';
        if (file) busy(restore, () => reviewPack(file, app), error => notify(error.message, { tone: 'error' }));
      } });
    const restore = button([icon('upload'), 'Restore from backup…'], () => restoreFile.click());
    function toggle(label, name, value) {
      const status = h('span', { class: 'muted', role: 'status' });
      const control = h('input', { type: 'checkbox', checked: value, onchange: () => busy(control, async () => {
        status.textContent = 'Saving…';
        const result = await api.setPreference(name, control.checked);
        control.checked = result.enabled;
        status.textContent = result.enabled ? 'Enabled' : 'Disabled';
      }, error => {
        control.checked = !control.checked;
        status.replaceChildren(errorText(error.message));
      }) });
      return h('div', { class: 'settings-row spread' }, h('label', { class: 'actions' }, control, label), status);
    }
    content.replaceChildren(
      h('section', { class: 'settings-group' }, h('h2', {}, 'Startup and window behavior'),
        h('label', { class: 'settings-row actions' },
          h('input', { id: 'match-windows-theme', type: 'checkbox', checked: app.theme === 'system',
            onchange: event => app.setTheme(event.target.checked ? 'system' : document.documentElement.dataset.theme)
              .catch(error => notify(error.message)) }), 'Match Windows theme'),
        toggle('Start SkillDial when I sign in', 'startup', data.auto_start),
        toggle('Keep SkillDial running in the tray', 'tray', data.close_to_tray)),
      updatesSection(),
      h('section', { class: 'settings-group' }, h('h2', {}, 'Backup & skill packs'),
        h('p', { class: 'muted' }, 'Back up library saves every skill in My Skills with its tags, scope, sync choices and badge in one .skillpack.zip. ' +
          'Project folders, history and caches stay on this PC. Restore it here on any PC with SkillDial.'),
        h('div', { class: 'actions wrap' },
          backup, restore, restoreFile,
          button('Export selected skills…', () => exportPicker(app)),
          button('Import a skill pack…', () => app.navigate('explore').then(done => done && app.directImport?.())))),
      h('section', { class: 'settings-group' }, h('h2', {}, 'Welcome guide'),
        h('div', { class: 'settings-row spread' }, h('p', { class: 'muted' }, 'See which AI tools SkillDial found, what is in your library, and how to use it from chat.'),
          button('Run Welcome Guide', () => app.showOnboarding()))));
  }

  function renderDiagnostics(data) {
    const feedback = h('div', { role: 'status' });
    const body = h('div', { class: 'stack' });
    const subnav = h('nav', { class: 'settings-tabs', 'aria-label': 'Diagnostics sections' });
    let current = data;
    let showSnapshots = false;
    const selectedCopies = new Map();
    const protectedCopy = entry => entry.protected || entry.can_undo;
    const selection = () => (current.conflicts ?? []).filter(entry =>
      !protectedCopy(entry) && selectedCopies.get(entry.id) === entry.revision);
    const cleanupLabel = h('span', {}, 'Delete selected');
    const cleanup = button(cleanupLabel, event => removeEntries(event.currentTarget, selection(), false), 'small danger');
    function updateSelection() {
      const count = selection().length;
      cleanup.disabled = !count;
      cleanupLabel.textContent = count ? 'Delete selected (' + count + ')' : 'Delete selected';
    }
    async function removeEntries(control, entries, trash, empty = false) {
      if (!entries.length) return;
      const missing = trash && entries.every(item => item.state === 'missing');
      const action = empty ? 'Empty Trash' : missing ? 'Remove entry' : 'Delete permanently';
      const warning = missing ? 'Only missing entries will be cleared. No files will be deleted.'
        : trash ? 'All files in the listed Trash folders will be permanently deleted. Missing entries will be cleared.'
          : 'These recovery copies will be permanently deleted. Current skills and active Undo points are kept.';
      if (!await confirmAction(action + '?', [warning, h('ul', {}, entries.map(item =>
        h('li', { class: 'path' }, trash ? item.title + ' · ' + item.name : item.skill + ' · ' + item.id))),
        'This cannot be undone.'], action)) return;
      busy(control, async () => {
        const result = await api.removeReviewed(trash, entries);
        selectedCopies.clear();
        await refreshDiagnostics();
        if (result.errors.length) modal('Cleanup incomplete', result.errors.map(error => errorText(error)));
        else notify('Removed ' + result.removed + (result.removed === 1 ? ' entry.' : ' entries.'));
      });
    }
    const verify = button([icon('restart'), 'Verify & Sync All Folders'], () => busy(verify, async () => {
      const response = await api.resync();
      const report = response.report ?? {};
      const count = (value, one, many) => (value ?? 0) + ' ' + ((value ?? 0) === 1 ? one : many);
      feedback.replaceChildren(h('p', { class: 'muted' }, 'Checked every folder: ' + [count(report.projected, 'skill updated', 'skills updated'),
        count(report.syncedDestinations, 'copy in sync', 'copies in sync'), count(report.missingDestinations, 'missing copy restored', 'missing copies restored'),
        count(report.conflictedDestinations, 'needs review', 'need review'), count(report.failedDestinations, 'failed', 'failed')].join(' · ') + '.'));
      await refreshDiagnostics();
      app.refresh();
    }, error => feedback.replaceChildren(errorText(error.message))), 'primary');
    const sections = ['Needs Review', 'Recent Operations', 'Trash'];
    subnav.append(...sections.map(name => button(name, event => {
      diagnosticsTab = name;
      for (const tabButton of subnav.querySelectorAll('button')) tabButton.setAttribute('aria-pressed', String(tabButton === event.currentTarget));
      renderSection();
    }, '', { 'aria-pressed': String(name === diagnosticsTab) })));
    const watcher = data.watcher ?? {};
    const folders = watcher.folders ?? [];
    const folderList = folders.length > 0 && disclosure('Show the ' + folders.length + ' watched ' + (folders.length === 1 ? 'folder' : 'folders'),
      h('ul', { class: 'watched-folders' }, folders.map(folder => h('li', { class: 'watched-folder' },
        h('span', { class: 'provider-mark', 'data-provider': folder.provider }, icon(PROVIDER_ICONS[folder.provider] ?? 'library')),
        h('div', { class: 'watched-folder-text' }, h('strong', {}, folder.label),
          h('code', { class: 'path' }, folder.path), folder.purpose && h('small', { class: 'muted' }, folder.purpose)),
        h('div', { class: 'actions' },
          button([icon('copy'), 'Copy path'], () => copy(folder.path), 'quiet small', { 'aria-label': 'Copy ' + folder.path }),
          button('Open folder', event => busy(event.currentTarget, () => api.openFolder(folder.path),
            error => feedback.replaceChildren(errorText(error.message))), 'quiet small', { 'aria-label': 'Open ' + folder.path }))))));
    fill(content,
      h('section', { class: 'settings-group' },
        h('div', { class: 'spread' },
          h('div', {}, h('p', { class: 'muted' }, watcher.running
            ? 'Watching ' + (watcher.roots ?? folders.length) + ' folders' : 'The folder watcher is starting or offline'),
            h('small', { class: 'field-help' }, 'SkillDial notices edits in these folders and copies them to your other AI tools.')),
          h('div', { class: 'verify-action' }, verify,
            h('small', { class: 'field-help' }, 'Checks all AI tool folders on disk, repairs missing copies, and checks for external edits.'))),
        folderList),
      watcher.last_error && errorText('The folder watcher reported: ' + watcher.last_error), feedback, subnav, body);
    updateDiagnostics = next => { current = next; renderSection(); };

    function backupRow(entry) {
      const restoreReplace = entry.skill_exists !== false && button('Replace current skill', async event => {
        const control = event.currentTarget;
        if (!await confirmAction('Restore & replace ' + entry.skill,
          'Replace ' + entry.skill + ' with this copy? Your current sync settings apply. The previous version stays in History.',
          'Restore & replace', false)) return;
        busy(control, async () => {
          await api.restoreConflict(entry.id, entry.revision);
          notify('Restored the backup over ' + entry.skill + '.');
          app.refresh();
          await refreshDiagnostics();
        }, error => feedback.replaceChildren(errorText(error.message)));
      }, 'small');
      const restoreNew = button('Restore as copy', async event => {
        const control = event.currentTarget;
        if (!await confirmAction('Restore as a new skill', 'Save this backup as a separate skill in My Skills? It starts with sync turned off, and the current skill is not changed.', 'Restore as new skill', false)) return;
        busy(control, async () => {
          await api.conflict(entry.id, entry.revision);
          notify('Saved the backup as a new skill in My Skills.');
          app.refresh();
        }, error => feedback.replaceChildren(errorText(error.message)));
      }, 'small');
      const undo = entry.can_undo && button('Undo last replacement', async event => {
        const control = event.currentTarget;
        if (!await confirmAction('Undo replacement', 'Put this tool’s saved files back and stop SkillDial from overwriting this copy?', 'Undo replacement', false)) return;
        busy(control, async () => {
          await api.undoConflict(entry.id, entry.revision);
          notify('Restored the tool’s saved files.');
          app.refresh();
          await refreshDiagnostics();
        }, error => feedback.replaceChildren(errorText(error.message)));
      }, 'small quiet');
      const compare = button('Preview / Compare', event => busy(event.currentTarget, async () => {
        const preview = await api.conflictPreview(entry.id);
        const changed = [...new Set([...Object.keys(preview.backup_files ?? {}), ...Object.keys(preview.current_files ?? {})])]
          .filter(path => (preview.backup_files ?? {})[path] !== (preview.current_files ?? {})[path]);
        modal('Backup of ' + entry.skill, h('div', { class: 'stack' },
          h('p', { class: 'muted' }, (preview.provider ? (PROVIDER_LABELS[preview.provider] ?? preview.provider) + ' copy' : 'Tool copy') + ' saved ' + when(entry.saved_at) + '.'),
          preview.current_markdown == null
            ? h('div', { class: 'stack' }, h('p', { class: 'warning' }, 'The skill no longer exists in SkillDial. This is the full backup.'),
              h('pre', { class: 'diff-plain' }, preview.backup_markdown))
            : renderDiff(preview.current_markdown, preview.backup_markdown, { labels: ['Current skill', 'Backup'] }),
          changed.length > 0 && disclosure('Bundle files that differ (' + changed.length + ')', h('div', { class: 'stack' },
            changed.map(path => disclosure(path, renderDiff((preview.current_files ?? {})[path] ?? '', (preview.backup_files ?? {})[path] ?? '',
              { labels: ['Current skill', 'Backup'] })))))));
      }, error => feedback.replaceChildren(errorText(error.message))), 'primary small');
      const protect = protectedCopy(entry);
      const pick = h('input', { type: 'checkbox', disabled: protect, 'aria-label': 'Select recovery copy of ' + entry.skill,
        checked: !protect && selectedCopies.get(entry.id) === entry.revision, onchange: () => {
          if (pick.checked) selectedCopies.set(entry.id, entry.revision);
          else selectedCopies.delete(entry.id);
          updateSelection();
        } });
      const more = h('details', { class: 'copy-actions' }, h('summary', {}, 'More actions'),
        h('div', { class: 'actions wrap' }, undo, restoreNew, restoreReplace,
          !protect && button('Delete permanently', event => removeEntries(event.currentTarget, [entry], false), 'small danger')));
      return h('div', { class: 'backup-row' },
        h('div', { class: 'backup-text' },
          h('div', { class: 'backup-title' }, pick, h('strong', {}, entry.skill),
            protect && h('small', { class: 'muted' }, 'Protected for Undo'),
            entry.provider && h('span', { class: 'status-badge small muted' }, (PROVIDER_LABELS[entry.provider] ?? entry.provider) + ' copy'),
            h('small', { class: 'muted', title: entry.saved_at ? new Date(entry.saved_at).toLocaleString('en-US') : '' }, when(entry.saved_at))),
          h('p', {}, entry.reason ?? 'This tool’s copy differed from SkillDial’s version, so it was saved before syncing.'),
          h('p', { class: 'path muted' }, entry.destination + (entry.file_count > 1 ? ' · ' + entry.file_count + ' files' : ''))),
        h('div', { class: 'actions wrap recovery-actions' }, compare, more));
    }

    function activityRow(event) {
      const kind = ACTIVITY[event.action ?? event.event_type] ?? ACTIVITY.default;
      const provider = PROVIDER_LABELS[event.source];
      const slug = event.skill_slug;
      const skill = slug && app.snapshot.skills.find(item => item.name === slug);
      return h('li', { class: 'activity-row', 'data-tone': kind.tone },
        h('span', { class: 'activity-icon', 'aria-hidden': 'true' }, icon(kind.icon)),
        h('div', { class: 'activity-text' },
          h('div', { class: 'activity-head' },
            h('span', { class: 'status-badge small ' + kind.tone }, kind.label),
            slug ? (skill ? button(skill.title || slug, () => app.read(slug), 'link small') : h('strong', {}, slug)) : null,
            skill && event.action === 'auto_updated' && button([icon('undo'), 'History & restore'], () => app.openHistory(slug, event.revision - 1), 'small'),
            provider && h('span', { class: 'muted' }, (kind.label === 'Imported' ? 'from ' : '→ ') + provider)),
          event.destinations?.length > 1 ? h('details', { class: 'operation-paths' },
            h('summary', {}, event.details, h('small', { class: 'muted' }, ' · Revision ' + event.revision)),
            event.destinations.map(path => h('div', { class: 'operation-path', 'data-outcome': path.outcome },
              h('strong', {}, (ACTIVITY[path.action] ?? ACTIVITY.default).label),
              h('code', { class: 'path' }, path.destination),
              path.outcome === 'failed' && h('small', { class: 'activity-detail' }, path.details))))
            : event.details && h('small', { class: 'muted activity-detail' }, event.details)),
        h('time', { class: 'muted', datetime: event.timestamp_utc, title: new Date(event.timestamp_utc).toLocaleString('en-US') }, when(event.timestamp_utc)));
    }

    function renderSection() {
      const focused = body.contains(document.activeElement) ? document.activeElement.dataset.key : null;
      if (diagnosticsTab === 'Needs Review') {
        const issues = current.issues ?? [];
        body.replaceChildren(...issues.map(issue => h('div', { class: 'settings-row spread' },
          h('div', {}, h('strong', {}, issue.title), h('p', { class: 'warning' }, [issue.label, issue.state].filter(Boolean).join(' · '))),
          h('div', { class: 'actions' }, button('Open skill', () => app.read(issue.skill), 'quiet small'),
            button('Review ' + issue.label, () => app.review(issue.skill, issue), 'small', { 'data-key': issue.path })))));
        if (!issues.length) body.append(h('strong', { class: 'sync-clear' }, icon('check'), 'No current sync issues'));
        const backups = current.conflicts ?? [];
        if (backups.length) {
          updateSelection();
          const retained = h('details', { class: 'disclosure backups' },
            h('summary', {}, 'Saved recovery copies (' + backups.length + ')'),
            h('div', { class: 'spread recovery-tools' },
              h('p', { class: 'field-help' }, 'Earlier versions saved before a sync. Compare them with the current skill or select copies to remove.'), cleanup),
            h('div', { class: 'stack' }, backups.map(backupRow)));
          retained.open = showSnapshots;
          retained.addEventListener('toggle', () => { showSnapshots = retained.open; });
          body.append(retained);
        }
      } else if (diagnosticsTab === 'Recent Operations') {
        const all = current.recent_activity ?? [];
        const kindOf = event => event.action ?? event.event_type ?? 'activity';
        const kinds = [...new Set(all.map(kindOf))];
        const filter = select([['all', 'All activity'], ...kinds.map(kind => [kind, (ACTIVITY[kind] ?? ACTIVITY.default).label])], diagnosticsFilter, {
          'aria-label': 'Filter activity', 'data-key': 'operation-filter',
          onchange: event => { diagnosticsFilter = event.target.value; renderSection(); }
        });
        const events = all.filter(event => diagnosticsFilter === 'all' || kindOf(event) === diagnosticsFilter);
        body.replaceChildren(filter, events.length ? h('ul', { class: 'activity' }, events.map(activityRow)) : h('p', { class: 'muted' }, 'No matching activity yet.'));
      } else {
        const trash = current.trash ?? [];
        const removable = trash.filter(item => item.revision);
        body.replaceChildren(...trash.map(item => {
          const missing = item.state === 'missing';
          const ready = item.state === 'ready';
          const destinations = (item.restore_targets ?? []).map(key => PROVIDER_LABELS[key] ?? key);
          const impact = item.scope === 'project' ? 'Project-only · Returns to My Skills. No global sync.'
            : item.scope === 'off' ? 'Off · Returns to My Skills with sync disabled.'
              : 'Global · Returns to My Skills. ' + (destinations.length ? 'Syncs to ' + destinations.join(', ') + '.' : 'No active destinations.');
          const restore = ready && button('Restore', async () => {
            if (!await confirmAction('Restore ' + item.title + '?', impact, 'Restore', false)) return;
            busy(restore, async () => {
              await api.restore(item.name, item.revision);
              await refreshDiagnostics();
              app.refresh();
              subnav.lastElementChild.focus();
              notify('Restored ' + item.title + '.');
            });
          }, 'small primary');
          const issue = missing ? 'Files missing' : item.state === 'occupied' ? 'A skill folder already exists at the destination.'
            : item.state === 'invalid' ? 'Incomplete or invalid skill files.' : 'Folder unavailable. Check its location and permissions.';
          return h('div', { class: 'settings-row spread trash-row' }, h('div', {}, h('strong', {}, item.title),
            h('p', { class: 'muted' }, [item.origin, item.deleted_at && new Date(item.deleted_at).toLocaleString('en-US')].filter(Boolean).join(' · ')),
            h('p', { class: ready ? 'field-help' : 'muted' }, ready ? impact : issue)),
          h('div', { class: 'actions wrap' }, restore, item.revision && button(missing ? 'Remove entry' : 'Delete permanently',
            event => removeEntries(event.currentTarget, [item], true), 'small danger')));
        }));
        if (trash.length) body.prepend(h('div', { class: 'spread' },
          h('strong', {}, trash.length + (trash.length === 1 ? ' item' : ' items')),
          button('Empty Trash', event => removeEntries(event.currentTarget, removable, true, true), 'small danger', {
            disabled: trash.length !== removable.length, title: 'Permanently remove every listed item'
          })));
        if (!trash.length) body.append(h('p', { class: 'muted' }, 'Trash is empty.'));
      }
      if (focused) body.querySelector('[data-key="' + CSS.escape(focused) + '"]')?.focus({ preventScroll: true });
    }
    renderSection();
  }

  async function refreshDiagnostics() {
    if (tab !== 'Diagnostics' || !updateDiagnostics || root.hidden) return;
    const job = diagnosticsJob.begin();
    try {
      const next = await api.diagnostics(job.signal);
      if (job.current() && tab === 'Diagnostics') updateDiagnostics?.(next);
    } catch (error) { if (job.current()) notify(error.message); }
  }
  renderTabs();
  return {
    show(section = tab) {
      if (section !== tab) {
        tab = section;
        renderTabs();
      }
      return load();
    },
    refreshDiagnostics,
    leave() { jobs.cancel(); diagnosticsJob.cancel(); updateDiagnostics = undefined; }
  };
}
