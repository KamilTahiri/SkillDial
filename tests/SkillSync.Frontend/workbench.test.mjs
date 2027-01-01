import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';

const root = new URL('../../src/SkillSync.Daemon/wwwroot/', import.meta.url);
const browser = process.env.SKILLDIAL_BROWSER ??
  ['C:/Program Files/Google/Chrome/Application/chrome.exe',
    'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'].find(existsSync);
const sample = {
  name: 'fixture', title: 'Fixture', revision: 1, source_category: 'user', origin_provider: 'Personal',
  description: 'A test skill', tags: ['one', 'two', 'three', 'four', 'five', 'system'],
  targets: { codex: { enabled: false }, claude: { enabled: false }, gemini: { enabled: false } },
  destinations: [], supporting_files: { 'references/notes.md': 'Supporting notes' }, x_passthrough: { external: 'retained' },
  scope: 'global', always_loaded_tokens: 40,
  instructions_markdown: '# Fixture\n\n#### Fourth\n##### Fifth\n###### Sixth\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n\n- Parent\n  - Child\n\n[Search here](https://example.com/?q=fixture&mode=2)'
};
const installed = [
  { provider: 'canonical', is_installed: true },
  { provider: 'codex', is_installed: true, skills_root: '/codex' },
  { provider: 'gemini', is_installed: true, skills_root: '/gemini' },
  { provider: 'claude', is_installed: false },
  { provider: 'cursor', is_installed: false }
];
const destination = (provider, state, path = '/' + provider) => ({ provider, state, path, applied_revision: 1 });
const healthy = { ...sample, name: 'mirrored', title: 'Mirrored', tags: ['two', 'three'],
  targets: { codex: { enabled: true }, gemini: { enabled: true }, claude: { enabled: true } },
  destinations: [destination('codex', 'synced', '/codex'), destination('codex', 'synced', '/agents'),
    destination('gemini', 'synced'), destination('claude', 'missing')] };
const needsAttention = { ...healthy, name: 'conflicted', title: 'Conflicted', tags: ['three'],
  destinations: [destination('codex', 'synced'), destination('gemini', 'conflict')] };
const allProviders = ['codex', 'gemini', 'claude'];
const everyProvider = [{ provider: 'canonical', is_installed: true }, ...allProviders.map(provider => ({ provider, is_installed: true, skills_root: '/' + provider }))];
const everywhere = { ...sample, name: 'everywhere', title: 'Everywhere', tags: [],
  targets: Object.fromEntries(allProviders.map(id => [id, { enabled: true }])), destinations: allProviders.map(id => destination(id, 'synced')) };
// Adopted after Enable sync: Claude keeps the original (state "external", untouched), SkillDial wrote the Codex and Gemini copies.
const adopted = { ...everywhere, name: 'adopted', title: 'Adopted', origin_provider: 'Claude',
  destinations: [{ ...destination('claude', 'external'), original: true }, destination('codex', 'synced'), destination('gemini', 'synced')] };
const template = { ...sample, name: 'template', catalog_id: 'fixture-template', source_category: 'template',
  is_catalog_only: true, tags: ['workflow'] };
const system = { ...sample, name: 'bootstrap', source_category: 'system', tags: ['system', 'skilldial', 'meta-skill'] };
const item = name => ({ slug: name.toLowerCase(), title: name, description: name, repo: 'fixture/repo',
  path: name + '/SKILL.md', git_ref: 'main', kind: name === 'Skill 29' ? 'doc' : 'skill', group: name === 'Skill 29' ? 'docs' : 'skills',
  file_count: name === 'Fast' ? 1 : 0, stars: name === 'Fast' ? 18400 : undefined,
  // Skill 3 is already in the library (an empty checkbox slot keeps it aligned); Skill 5 is an offline catalog skill, pickable too.
  is_installed: name === 'Skill 3', ...(name === 'Skill 5' ? { repo: 'local/catalog', source: 'local/catalog/skill-5', git_ref: 'LOCAL' } : {}) });

async function fixtureServer() {
  let releaseSlow;
  const slowPreview = new Promise(resolve => { releaseSlow = resolve; });
  const inspection = { mode: 'inspect', skill_count: 3,
    budget: { tokens: 2600, characters: 10400, global_skills: 3, project_only_skills: 0, off_skills: 0, safe_tokens: 2000, limit_tokens: 4000,
      state: 'warning', message: 'About 2.6k tokens of skill descriptions load into every chat.', packs: [] },
    tools: [{ provider: 'claude', display_name: 'Claude', installed: true, skills_found: 2, copies_to_write: 1 },
      { provider: 'codex', display_name: 'ChatGPT / Codex', installed: true, skills_found: 1, copies_to_write: 2 },
      { provider: 'gemini', display_name: 'Gemini & Antigravity', installed: false, skills_found: 0, copies_to_write: 0 }],
    findings: [{ kind: 'differs', skill: 'pdf-forms', message: '2 tools have a skill named pdf-forms with different text.', paths: ['/a', '/b'] },
      { kind: 'codex-twice', skill: 'react-testing', message: 'Codex lists this skill twice.', paths: ['/c', '/d'] }],
    enable_sync: { skills_to_adopt: 3, copies_to_write: 3, reviews_needed: 1, bootstrap_tools: ['Claude', 'ChatGPT / Codex'], library_path: '/lib',
      steps: ['Copy 3 skills into your SkillDial library at /lib.', 'Write 3 missing copies so each installed tool has the same skills.'] } };
  const fixture = { mode: 'active', enabled: false, appearance: {}, appearanceRequests: [], manyProviders: false, scopeRequests: [], triggerPrompts: [], updateApplied: false, onboarded: true, workspaces: [], workspaceUpdate: null, tagBatches: [], relocated: null, packUpload: null, packApply: null, releaseSlow, slowFinished: false, theme: 'dark', tray: true, startup: true, reviewed: null, applied: null, preparing: new Map(), prefetched: new Map(), skillsShPages: [], events: null, reads: 0 };
  const server = createServer(async (req, res) => {
    const url = new URL(req.url, 'http://localhost');
    const send = (value, status = 200) => {
      res.writeHead(status, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(value));
    };
    if (url.pathname === '/api/v1/events') {
      res.writeHead(200, { 'Content-Type': 'text/event-stream' });
      res.write('event: connected\ndata: {}\n\n');
      fixture.events = res;
      return;
    }
    if (url.pathname.startsWith('/api/v1/')) {
      const route = url.pathname.slice('/api/v1'.length);
      let body = '';
      for await (const chunk of req) body += chunk;
      const data = body ? JSON.parse(body) : {};
      if (route === '/sync-mode') return send({ mode: fixture.mode, inspection: fixture.mode === 'inspect' ? inspection : null });
      if (route === '/sync-mode/enable' && req.method === 'POST') { fixture.mode = 'active'; fixture.enabled = true; return send({ mode: 'active', report: null }); }
      // The daemon refuses changes while SkillDial only inspects (preferences and reads stay allowed).
      if (fixture.mode === 'inspect' && req.method !== 'GET' && !route.startsWith('/preferences'))
        return send({ error: 'SkillDial is in Inspect-only mode.', code: 'read_only' }, 409);
      if (route === '/skills') {
        fixture.reads++;
        return send([sample, healthy, needsAttention, template, system, ...(fixture.manyProviders ? [everywhere, adopted] : [])]);
      }
      if (route === '/skill-appearance' && req.method === 'POST') {
        fixture.appearanceRequests.push(data);
        if (data.reset) delete fixture.appearance[data.key];
        else fixture.appearance[data.key] = data.image ? { image: data.image } : { icon: data.icon };
        return send({ key: data.key });
      }
      if (route === '/skill-appearance') return send({ skills: fixture.appearance });
      if (route === '/doctor/scores') return send({ fixture: 20, mirrored: 88, conflicted: 96 });
      if (route === '/skills/fixture/history') return send({ revisions: [1, 0].map(revision =>
        ({ id: 'v' + revision, revision, file_count: 1, saved_at: '2026-01-01T10:00:00Z' })) });
      if (route.startsWith('/skills/fixture/history/')) return send({
        markdown: route.endsWith('v1') ? sample.instructions_markdown : 'Prior text', files: sample.supporting_files });
      if (route === '/skills/fixture') return send({ skill: sample });
      if (route === '/skills/conflicted') return send({ skill: needsAttention });
      if (route === '/skills/conflicted/destination-review') {
        if (req.method === 'POST') {
          fixture.reviewed = data;
          return send({ skill: needsAttention });
        }
        return send({ issue: { title: 'Conflicted' }, reason: 'different', version: 'review-hash',
          files: [{ path: 'SKILL.md', change: 'Different', skill_dial: '---\nname: skill\n---\nOld body',
            provider: '---\nname: skill\n---\nNew body' }], actions: ['keep', 'accept', 'copy', 'leave'] });
      }
      if (route === '/context-budget') return send({ tokens: 6000, provider_tokens: { claude: 6000, gemini: 3000, codex: 1200 }, characters: 24000, always_loaded_bodies_tokens: 0, global_skills: 40,
        project_only_skills: 0, off_skills: 0, safe_tokens: 2000, limit_tokens: 4000, state: 'over',
        message: 'About 6.0k tokens of skill descriptions load into every chat.',
        packs: [{ pack: 'acme/storefront', label: 'acme/storefront', kind: 'imported', tokens: 3000, global_skills: 2, project_only_skills: 0, off_skills: 0,
          skills: [{ name: 'storefront-ui', title: 'Storefront UI', tokens: 1600, provider_tokens: { claude: 1600, gemini: 0, codex: 400 }, scope: 'global' }, { name: 'storefront-audio', title: 'Storefront Audio', tokens: 1400, scope: 'global' }] },
        { pack: 'personal', label: 'Personal skills', kind: 'personal', tokens: 1500, global_skills: 1, project_only_skills: 0, off_skills: 0,
          skills: [{ name: 'fixture', title: 'Fixture', tokens: 1500, scope: 'global' }] }] });
      if (route === '/skills/scope' && req.method === 'POST') {
        fixture.scopeRequests.push(data);
        return send({ result: { scope: data.scope, changed: data.names ?? ['storefront-ui', 'storefront-audio'], unchanged: [], skipped: [] },
          budget: { tokens: 1500, state: 'ok' } });
      }
      if (route === '/doctor') return send({ score: 100, findings: [], scripts: [],
        provider_tokens: { claude: 11, gemini: 14, codex: data.summary_short ? 4 : 11 } });
      if (route === '/doctor/library') return send({ score: 71, skills_checked: 3, errors: 1, warnings: 2,
        budget: { tokens: 6000, state: 'over', message: 'Too many tokens.' },
        collisions: [{ skills: ['portal-ui-ux', 'storefront-ui', 'storefront-ui-layout'], shared_terms: ['navbar', 'ui'], max_similarity: 0.41, all_global: true }],
        missing_references: [{ skill: 'storefront-ui-layout', missing: ['storefront-ui-genre-scifi'] }],
        skills: [{ name: 'storefront-ui-layout', title: 'Storefront UI Layout', scope: 'global', pack: 'acme/storefront', score: 59,
          findings: [{ code: 'description-length', severity: 'error', message: 'Description is 1042 characters.' }] }] });
      if (route === '/trigger-test' && req.method === 'POST') {
        fixture.triggerPrompts.push(data);
        return send({ prompt: data.prompt, collision: true, project_only_matches: [],
          summary: 'Collision: storefront-ui and portal-ui-ux score within 15% of each other, so the agent may load any of them.',
          candidates: [{ name: 'storefront-ui', title: 'Storefront UI', scope: 'global', score: 4.2, relative: 1, verdict: 'tie', matched_terms: ['storefront', 'navbar'] },
            { name: 'portal-ui-ux', title: 'Portal UI UX', scope: 'global', score: 3.9, relative: 0.93, verdict: 'tie', matched_terms: ['navbar'] }] });
      }
      if (route === '/tags') return send(['one', 'system', 'skilldial', 'meta-skill'].map(tag => ({ tag, skill_count: 1 })));
      if (route === '/providers') return send(fixture.manyProviders ? everyProvider : installed);
      if (route === '/preferences/theme' && req.method === 'PATCH') {
        fixture.theme = data.theme;
        return send({ theme: fixture.theme });
      }
      if (route === '/status') return send({ install: { mcp_clients: [
        { client_id: 'claude-desktop', display_name: 'Claude Desktop', app_running: true, detected: false },
        { client_id: 'gemini-cli', display_name: 'Gemini CLI', detected: true, is_registered: true }
      ] } });
      if (route === '/github-auth' && req.method === 'GET') return send({ mode: 'anonymous', token_saved: false, use_gh_cli: false, can_store_token: true, rate_limit: 60, rate_remaining: 58 });
      if (route === '/github-auth' && req.method === 'POST') { fixture.githubAuth = data; return send({ mode: 'gh-cli', token_saved: false, use_gh_cli: true, can_store_token: true, rate_limit: 5000, rate_remaining: 4999 }); }
      if (route === '/diagnostics') return send({ watcher: { running: true, roots: 1, last_error: null,
          folders: [{ path: '/codex', provider: 'codex', label: 'ChatGPT / Codex', purpose: 'Picks up edits you make to skills inside this tool.' }] },
        conflicts: [{ id: 'fixture/20261113-093739918-a.json', skill: 'fixture', destination: '/gemini/fixture/SKILL.md', revision: 'r1',
          can_undo: false, saved_at: '2026-11-13T09:37:39Z', reason: 'The skill was edited in SkillDial and in this tool at the same time.',
          provider: 'gemini', file_count: 1, skill_exists: true }],
        issues: [{ title: 'Conflicted', label: 'Gemini', state: 'conflict', path: '/gemini', skill: 'conflicted' }],
        recent_activity: [{ event_type: 'synced', timestamp_utc: '2026-11-13T12:00:00Z', details: 'Applied a projection' },
          { action: 'error', skill_slug: 'demo', source: 'gemini', revision: 3, details: '2/3 synced · 1 failed',
            timestamp_utc: '2026-11-13T12:00:00Z', destinations: ['failed', 'synced', 'synced'].map((outcome, index) =>
              ({ destination: '/test/folder' + index, outcome, action: index ? 'synced' : 'error', details: 'Permission denied' })) }],
        trash: [{ name: 'missing', title: 'Missing fixture', revision: 'r1', state: 'missing', restore_targets: [] },
          { name: 'valid', title: 'Project fixture', revision: 'r2', state: 'ready', scope: 'project', restore_targets: [] }] });
      if (route === '/preferences/tray' || route === '/preferences/startup') {
        const key = route.split('/').at(-1);
        fixture[key] = data.enabled;
        return send({ enabled: fixture[key] });
      }
      if (route === '/preferences') {
        if (req.method === 'PUT') fixture.theme = data.theme;
        return send({ theme: fixture.theme, close_to_tray: fixture.tray, auto_start: fixture.startup, onboarding_completed: fixture.onboarded });
      }
      if (route === '/updates/skilldial') return send({ current_version: '1.4.0', current_commit: 'a'.repeat(40), latest_version: '1.4.1',
        latest_commit: 'b'.repeat(40), update_available: true, method: 'installer', source: 'github-api', summary: 'SkillDial 1.4.1 is available (you have 1.4.0).' });
      if (route === '/updates/skilldial/apply') { fixture.updateApplied = true; return send({ started: true, method: 'installer', message: 'Installing SkillDial 1.4.1.' }); }
      if (route === '/preferences/onboarding') { fixture.onboarded = data.enabled; return send({ enabled: data.enabled }); }
      if (route === '/workspaces' && req.method === 'GET') return send({ workspaces: fixture.workspaces,
        targets: ['claude', 'codex', 'gemini'].map(id => ({ id, label: id + ' folder' })) });
      if (route === '/workspaces' && req.method === 'POST' && data.follows) {
        // + Add directory: a linked folder that carries a copy of its project's selection (WorkspaceService.AddDirectoryAsync).
        const project = fixture.workspaces.find(item => item.id === data.follows);
        const linked = { ...project, id: 'ws2', follows: project.id, path: data.path, umbrella: data.umbrella, children: data.umbrella ? ['inventory'] : null,
          file_count: 6, git_repo: false, issues: [], moved_from: undefined, folder_state: 'ok', exists: true };
        fixture.workspaces.push(linked);
        fixture.directoryAdded = data;
        return send(linked);
      }
      if (route === '/workspaces/ws2/detach' && req.method === 'POST') {
        const linked = fixture.workspaces.find(item => item.id === 'ws2');
        Object.assign(linked, { follows: undefined, name: linked.path.split('/').at(-1) });
        fixture.detached = 'ws2';
        return send(linked);
      }
      if (route === '/workspaces/ws2' && req.method === 'DELETE') {
        fixture.removedDirectory = url.searchParams.get('directory');
        fixture.workspaces = fixture.workspaces.filter(item => item.id !== 'ws2');
        return send({ kept: [] });
      }
      if (route === '/workspaces' && req.method === 'POST') {
        const created = { id: 'ws1', name: data.name ?? data.path.split('/').at(-1), path: data.path, exists: true, skills: [],
          targets: ['claude', 'codex'], file_count: 0, last_synced_at: null, issues: [], missing_skills: [],
          keep_local: true, git_repo: true, also_global: [], off_skills: [] };
        fixture.workspaces.push(created);
        return send(created);
      }
      if (route === '/workspaces/ws1' && req.method === 'PUT') {
        const current = fixture.workspaces[0];
        // Followed tags deliver every managed skill that has them (minus exclusions), as WorkspaceService.EffectiveSkills does.
        const tags = data.tags ?? current.tags ?? [], exclude = data.exclude ?? current.exclude ?? [];
        const by = Object.fromEntries(data.skills.map(name => [name, ['manual']]));
        for (const skill of [sample, healthy, needsAttention]) {
          const via = (skill.tags ?? []).filter(tag => tags.includes(tag)).map(tag => '#' + tag);
          if (via.length && (!exclude.includes(skill.name) || data.skills.includes(skill.name))) by[skill.name] = [...(by[skill.name] ?? []), ...via];
        }
        const delivered = Object.keys(by).sort();
        Object.assign(current, { skills: data.skills, targets: data.targets, file_count: delivered.length * data.targets.length, tags, exclude, delivered, delivered_by: by,
          last_synced_at: '2026-11-15T10:00:00Z', keep_local: data.keep_local, also_global: delivered.filter(name => name === 'fixture'),
          umbrella: data.umbrella === true, children: data.umbrella ? ['billing', 'inventory'] : null });
        fixture.workspaceUpdate = data;
        return send(current);
      }
      if (route === '/workspaces/ws1/relocate-preview') return send({ path: url.searchParams.get('path'), owned_files: 4, found: 3, edited: 1, umbrella: false, children: null });
      if (route === '/workspaces/ws1/relocate' && req.method === 'POST') {
        const current = fixture.workspaces[0];
        fixture.relocated = data;
        Object.assign(current, { moved_from: current.path, moved_at: '2026-11-15T11:00:00Z', path: data.path, exists: true, folder_state: 'ok', issues: [] });
        return send(current);
      }
      if (route === '/workspaces/ws1/dismiss-move' && req.method === 'POST') { delete fixture.workspaces[0].moved_from; return send(fixture.workspaces[0]); }
      if (route === '/skills/tags/batch' && req.method === 'POST') {
        fixture.tagBatches.push(data);
        return send({ changed: data.names, unchanged: [], skipped: [] });
      }
      if (route === '/skillpacks/preview') {
        fixture.packUpload = data;
        return send({ pack_id: 'pack1', file_name: data.file_name, created_by: 'SkillDial 1.3.0', created_at: '2026-11-15T10:00:00Z', skipped: [],
          skills: [{ name: 'fixture', title: 'Fixture', description: 'From a pack', files: ['scripts/run.sh'], name_exists: true,
            same_as_existing: false, suggested_name: 'fixture-2', instructions_markdown: 'Pack body',
            scripts: [{ path: 'scripts/run.sh', language: 'shell', concerns: ['downloads and runs code'] }], providers: [] }] });
      }
      if (route === '/skillpacks/pack1/apply') { fixture.packApply = data; return send({ imported: ['fixture-2'], replaced: [], skipped: [] }); }
      if (route === '/community/repos') return send({ repositories: [{ repo: 'featured/all', title: 'Featured' }] });
      if (route === '/community/skills' && url.searchParams.get('repo') === 'skills.sh') {
        // The live skills.sh directory, paged on the server: 95 matches, served in the requested slices.
        const offset = Number(url.searchParams.get('offset') ?? 0);
        const limit = Number(url.searchParams.get('limit') ?? 40);
        fixture.skillsShPages.push(offset);
        const all = Array.from({ length: 95 }, (_, index) => ({ slug: 'remote-' + index, title: 'Remote ' + index, repo: 'acme/remote' + index,
          git_ref: 'HEAD', path: 'remote-' + index, source: 'skills.sh', description: '', installs: 1000 - index, files_known: false, group: 'skills' }));
        return send({ skills: all.slice(offset, offset + limit), repository: null, pending_sources: [], offset, total: all.length });
      }
      if (route === '/community/skills') return send({ skills: ['Slow', 'Fast', 'Broken',
        ...Array.from({ length: 70 }, (_, index) => 'Skill ' + index)].map(item),
        repository: { repo: 'fixture/repo', sha: 'f'.repeat(40), mode: 'tarball', readme_excerpt: '# Fixture\n\nFixture readme text.',
          license_path: 'LICENSE', counts: { skills: 72, docs: 1 }, truncated: false, pinned: false } });
      if (route === '/community/preview') {
        const path = url.searchParams.get('path');
        fixture.prefetched.set(path, (fixture.prefetched.get(path) ?? 0) + 1);
        if (path === 'remote-0') await delay(700);
        if (path.startsWith('Slow')) { await slowPreview; fixture.slowFinished = true; }
        if (path.startsWith('Broken')) { await delay(200); return send({ error: 'Upstream unavailable' }, 503); }
        const title = path.split('/')[0];
        return send({ title: title + ' review', revision: title + '-commit', repo: 'fixture/repo', source: 'fixture/repo',
          path, license: 'MIT', slug: 'fixture-import', description: 'Skill frontmatter',
          instructions_markdown: 'Reviewed body\n\n' + 'A long document.\n\n'.repeat(80) + '~~~\n' + 'line\n'.repeat(70) + '~~~',
          supporting_paths: ['references/notes.md'] });
      }
      if (route === '/community/preview-file') return send({ text: 'The pinned supporting file.' });
      if (route === '/imports/prepare') {
        fixture.preparing.set(data.path, data.git_ref);
        const title = data.path.split('/')[0];
        if (fixture.scriptBatch) return send({ name: 'review-batch', plan_id: title + '-plan', revision: title + '-commit',
          skipped_files: ['logo.png · binary file extension'], scripts: [{ path: 'scripts/run.py', concerns: [] }] });
        return send({ plan_id: title + '-plan', revision: title + '-commit', skipped_files: [] });
      }
      if (route.endsWith('/apply')) {
        fixture.applied = { route, data };
        return send({ skill: sample });
      }
      return send({ error: 'Unexpected request ' + route }, 404);
    }
    const path = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
    const mime = path.endsWith('.js') ? 'text/javascript' : path.endsWith('.css') ? 'text/css' : path.endsWith('.svg') ? 'image/svg+xml' : 'text/html';
    try {
      const file = await readFile(new URL(path, root));
      res.writeHead(200, { 'Content-Type': mime });
      res.end(file);
    } catch {
      res.writeHead(404).end();
    }
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return { fixture, server, url: 'http://127.0.0.1:' + server.address().port };
}

async function until(check, message, timeoutMs = 5000) {
  const deadline = Date.now() + timeoutMs;
  do {
    const value = await check();
    if (value) return value;
    await delay(30);
  } while (Date.now() < deadline);
  throw new Error(message);
}

async function devTools(endpoint) {
  const socket = new WebSocket(endpoint);
  const responses = new Map();
  const pageErrors = [];
  let sequence = 0;
  await new Promise((resolve, reject) => {
    socket.addEventListener('open', resolve, { once: true });
    socket.addEventListener('error', reject, { once: true });
  });
  socket.addEventListener('message', event => {
    const reply = JSON.parse(event.data);
    if (reply.method === "Runtime.exceptionThrown") pageErrors.push(reply.params.exceptionDetails.exception?.description);
    const callback = responses.get(reply.id);
    if (callback) {
      responses.delete(reply.id);
      callback(reply);
    }
  });
  const send = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++sequence;
    responses.set(id, reply => reply.error ? reject(new Error(reply.error.message)) : resolve(reply.result));
    socket.send(JSON.stringify({ id, method, params }));
  });
  const evaluate = async expression => {
    const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? result.exceptionDetails.text);
    return result.result.value;
  };
  await send("Runtime.enable");
  return { socket, send, evaluate, pageErrors };
}

async function verifyContrast(evaluate) {
  const ratios = await evaluate(`
    (() => {
      const colors = getComputedStyle(document.documentElement);
      const luminance = value => {
        const raw = value.trim().slice(1);
        const hex = raw.length === 3 ? raw.split('').map(digit => digit + digit).join('') : raw;
        const channels = hex.match(/../g).map(pair => Number.parseInt(pair, 16) / 255);
        return channels.map(channel => channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4)
          .reduce((sum, channel, index) => sum + channel * [0.2126, 0.7152, 0.0722][index], 0);
      };
      const ratio = (text, surface) => {
        const pair = [text, surface].map(name => luminance(colors.getPropertyValue('--' + name))).sort((a, b) => b - a);
        return (pair[0] + 0.05) / (pair[1] + 0.05);
      };
      return Object.fromEntries(['surface', 'panel', 'raised'].flatMap(surface =>
        ['text', 'secondary', 'muted', 'ok', 'warn', 'error', 'accent'].map(text =>
          [text + '/' + surface, ratio(text, surface)])).concat([['accent-text/accent', ratio('accent-text', 'accent')]]));
    })()
  `);
  for (const [pair, ratio] of Object.entries(ratios)) assert.ok(ratio >= 4.5, pair + ' measured ' + ratio.toFixed(2));
}

test('workbench at desktop and docked sizes, with keyboard, themes, Markdown and pinned imports',
  { skip: !browser && 'Set SKILLDIAL_BROWSER to a Chromium executable.', timeout: 180000 }, async () => {
    const { server, fixture, url } = await fixtureServer();
    let chrome;
    let profile;
    let page;
    const stopBrowser = async () => {
      if (chrome && chrome.exitCode === null && chrome.signalCode === null && chrome.pid) {
        const closed = once(chrome, 'exit');
        chrome.kill();
        await closed;
      }
      if (profile) await rm(profile, { recursive: true, force: true, maxRetries: 8, retryDelay: 150 });
    };
    // A fresh headless Chromium on a CI runner occasionally hangs before DevTools is up (component updates, first-run
    // work). Background work is switched off, and a stalled launch is retried with a new profile.
    const launch = async () => {
      profile = await mkdtemp(join(tmpdir(), 'skilldial-browser-'));
      chrome = spawn(browser, ['--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
        '--disable-background-networking', '--disable-component-update', '--disable-sync', '--disable-extensions',
        '--disable-features=Translate,OptimizationHints,MediaRouter', '--enable-logging=stderr', '--v=0',
        '--remote-debugging-port=0', '--user-data-dir=' + profile, url], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] });
      let startupError = '';
      let browserLog = '';
      let stage = 'waiting for DevToolsActivePort';
      chrome.once('error', error => { startupError = error.message; });
      chrome.stderr.setEncoding('utf8').on('data', chunk => { browserLog = (browserLog + chunk).slice(-2000); });
      return until(async () => {
        if (startupError || chrome.exitCode !== null) throw new Error(startupError || 'Chromium exited with code ' + chrome.exitCode);
        try {
          const port = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0];
          stage = 'DevTools on port ' + port + ', waiting for the page target';
          const pages = await (await fetch('http://127.0.0.1:' + port + '/json/list', { signal: AbortSignal.timeout(1500) })).json();
          stage = 'targets: ' + pages.map(tab => tab.type + ' ' + tab.url).join(', ');
          return pages.find(tab => tab.type === 'page')?.webSocketDebuggerUrl;
        } catch { return null; }
      }, 'Chromium never opened DevTools', 25000).catch(error => {
        throw new Error(error.message + ' (' + stage + ')' + (browserLog ? '\n' + browserLog : ''));
      });
    };
    try {
      let endpoint;
      for (let attempt = 1; !endpoint; attempt++) {
        try { endpoint = await launch(); }
        catch (error) {
          await stopBrowser();
          if (attempt === 3) throw error;
          console.log('# Chromium launch ' + attempt + ' stalled, retrying: ' + error.message.split('\n')[0]);
        }
      }
      page = await devTools(endpoint);
      const { send, evaluate } = page;
      const wait = (expression, label = expression) => until(() => evaluate("Boolean(" + expression + ")"), label);
      const click = selector => evaluate('document.querySelector(' + JSON.stringify(selector) + ').click()');
      const textButton = text => evaluate('{ const b = [...document.querySelectorAll("button")].find(b => !b.closest("[hidden]") && b.textContent.trim() === ' +
        JSON.stringify(text) + '); b.focus(); b.click(); }');
      const key = async (value, modifiers = 0, code = value) => {
        const virtual = { Enter: 13, Escape: 27, k: 75 }[value];
        const args = { key: value, code, modifiers, windowsVirtualKeyCode: virtual };
        await send('Input.dispatchKeyEvent', { type: 'keyDown', ...args, ...(value === 'Enter' ? { text: '\r', unmodifiedText: '\r' } : {}) });
        await send('Input.dispatchKeyEvent', { type: 'keyUp', ...args });
      };
      const size = (width, height, deviceScaleFactor) =>
        send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor, mobile: false });

      await size(480, 600, 1.5);
      await wait('document.querySelector("#library-results .result-button") && document.documentElement.dataset.theme === "dark"')
        .catch(error => { throw new Error(error.message + '\\n' + page.pageErrors.join('\\n')); });
      assert.ok(await evaluate('document.documentElement.scrollWidth <= innerWidth'));
      assert.ok(await evaluate('document.querySelector(".result-button").getBoundingClientRect().top < innerHeight'));
      // One brand mark everywhere: the header logo and the favicon are the same SVG the .ico is generated from.
      await wait('document.querySelector(".brand-logo").complete && document.querySelector(".brand-logo").naturalWidth > 0', 'brand logo did not load');
      assert.deepEqual(await evaluate('[new URL(document.querySelector(".brand-logo").src).pathname, new URL(document.querySelector("link[rel=icon]").href).pathname]'),
        ['/img/skilldial-logo.svg', '/img/skilldial-logo.svg']);
      assert.equal(await evaluate('document.querySelector(".brand-mark")'), null);
      // Header at every width: tools stay inside the window, the brand never touches the tabs, the tabs never touch the tools.
      for (const width of [460, 540, 640, 720, 768, 850, 900, 1024, 1280, 1440]) {
        await size(width, 800, 1);
        await wait('innerWidth === ' + width);
        // The full placeholder only while it fits the field itself; otherwise the short one (never a clipped sentence).
        const fullFits = await evaluate(`(() => {
          const search = document.querySelector("#library-search"), style = getComputedStyle(search);
          const context = document.createElement("canvas").getContext("2d");
          context.font = style.font;
          return context.measureText("Search skills, tags, and instructions").width <= search.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight) - 8;
        })()`);
        const expectedPlaceholder = fullFits ? 'Search skills, tags, and instructions' : 'Search skills… (/)';
        await wait('document.querySelector("#library-search").placeholder === ' + JSON.stringify(expectedPlaceholder), 'placeholder at ' + width);
        assert.deepEqual(await evaluate('[...document.querySelectorAll("input[type=search]")].filter(input => input.autocomplete !== "off" || input.spellcheck).map(input => input.getAttribute("aria-label") ?? input.placeholder)'),
          [], 'search boxes offer no autocomplete history and no spellcheck');
        const header = await evaluate(`(() => {
          const rect = selector => document.querySelector(selector).getBoundingClientRect();
          const brand = rect('.brand'), nav = rect('#primary-nav'), tools = rect('.app-tools');
          const theme = rect('#quick-theme'), pill = rect('#provider-overview');
          const search = document.querySelector('#library-search');
          return {
            themeInside: theme.left >= 0 && theme.right <= innerWidth && theme.width > 0,
            pillInside: pill.left >= 0 && pill.right <= innerWidth && pill.width > 0,
            brandBeforeNav: brand.right <= nav.left,
            navBeforeTools: nav.right <= tools.left,
            noPageOverflow: document.documentElement.scrollWidth <= innerWidth,
            navNotClipped: document.querySelector('#primary-nav').scrollWidth <= document.querySelector('#primary-nav').clientWidth + 1,
            brandLabel: getComputedStyle(document.querySelector('.brand-label')).clipPath !== 'none',
            placeholder: search.placeholder,
            ellipsis: getComputedStyle(search).textOverflow
          };
        })()`);
        const compact = width <= 720;
        assert.deepEqual(header, { themeInside: true, pillInside: true, brandBeforeNav: true, navBeforeTools: true, noPageOverflow: true, navNotClipped: true,
          brandLabel: compact, placeholder: expectedPlaceholder, ellipsis: 'ellipsis' },
          'header at ' + width + 'px');
      }
      await size(480, 600, 1.5);
      await wait('innerWidth === 480');
      await verifyContrast(evaluate);
      await click('#new-skill');
      await wait('document.querySelectorAll(".budget-meter").length === 3');
      assert.equal(await evaluate('document.querySelector(".editor-workspace .doctor-score-chip").textContent'), 'Not assessed');
      await textButton('Cancel');
      await wait('!document.querySelector("#library-screen").hidden');
      assert.match(await evaluate('document.querySelector(".library-row").textContent'), /Disabled/);
      assert.equal(await evaluate('document.querySelectorAll(".library-row:first-child .skill-tag").length'), 5);
      await click('.library-row .skill-tag');
      await wait('document.querySelector(".active-filters .chip")?.textContent.includes("#one")');
      assert.equal(await evaluate('document.querySelector("#reader-screen").hidden'), true);
      await click('.active-filters .chip');
      const assertNoSerializedElements = async () =>
        assert.equal(await evaluate('document.body.textContent.includes("[object HTML")'), false);
      const rowCount = () => evaluate('document.querySelectorAll("#library-results .result-button").length');
      await assertNoSerializedElements();
      await wait('document.querySelectorAll(".library-row .doctor-score-chip[data-tone]").length === 3');
      assert.equal(await evaluate('document.querySelector(".library-row .doctor-score-chip[data-tone=ok]") !== null'), true);
      assert.equal(await evaluate('document.querySelectorAll(".collections button").length'), 4);
      assert.ok(await evaluate('[...document.querySelectorAll(".collections button")].every(tab => tab.getBoundingClientRect().width > 0)'));
      assert.equal(await evaluate('document.querySelectorAll("[data-route] svg").length'), 4);
      assert.equal(await evaluate('document.querySelector("#provider-overview .provider-overview-count").textContent'), '2 tools');
      assert.match(await evaluate('document.querySelector("#provider-overview").title'), /2 AI Providers Connected: ChatGPT \/ Codex, Gemini & Antigravity/);
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".collection-count")].map(tab => tab.textContent)'), ['3', '4', '1', '1']);
      assert.equal(await evaluate('document.querySelectorAll("#provider-overview svg").length'), 2);
      await click('#provider-overview');
      await wait('document.querySelector("dialog[open]")?.getAttribute("aria-modal") === "true"');
      assert.equal(await evaluate('document.querySelectorAll(".provider-overview-row").length'), 5);
      await key('Escape');
      await wait('!document.querySelector("dialog[open]")');
      await click('#quick-theme');
      await until(() => fixture.theme === 'light', 'Quick theme was not saved');
      await wait('!document.querySelector("#quick-theme").disabled');
      await click('#quick-theme');
      await until(() => fixture.theme === 'dark', 'Quick theme was not restored');

      assert.deepEqual(await evaluate('[...document.querySelectorAll(".library-primary:has([data-control=row-mirrored]) + div [data-synced-provider]")].map(e => e.textContent)'), ['Codex', 'Gemini']);
      assert.equal(await evaluate('document.querySelector(".library-primary:has([data-control=row-mirrored]) + div .warning")'), null);
      assert.match(await evaluate('document.querySelector(".library-primary:has([data-control=row-conflicted]) + div .warning").textContent'), /Gemini needs review/);
      await click('.library-primary:has([data-control=row-conflicted]) + div .warning');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("Frontmatter unchanged · Instructions changed")');
      await textButton('Leave provider-managed');
      await until(() => fixture.reviewed, 'Destination review action was not submitted');
      assert.deepEqual(fixture.reviewed, { path: '/gemini', version: 'review-hash', action: 'leave' });
      await wait('!document.querySelector("dialog[open]")');
      await click('[data-control="category-synced"]');
      assert.equal(await rowCount(), 4);
      assert.equal(await evaluate('document.querySelector(".sync-summary").hidden'), false);
      assert.match(await evaluate('document.querySelector(".sync-summary").textContent'), /3 Personal · 1 System/);
      assert.match(await evaluate('document.querySelector("[data-control=category-synced]").textContent'), /Global skills/);
      assert.ok(await evaluate('document.querySelectorAll(".sync-pill").length >= 3'));
      await click('[data-control="category-user"]');
      assert.equal(await evaluate('document.querySelector(".sync-summary").hidden'), true);
      assert.equal(await rowCount(), 3);
      await evaluate('const sort = document.querySelector(".sort-select"); sort.value="issues"; sort.dispatchEvent(new Event("change"))');
      await wait('document.querySelector(".library-row .result-button").dataset.control === "row-conflicted"');
      await wait('document.querySelectorAll(".library-row .result-button")[1].dataset.control === "row-fixture"');
      await evaluate('const sortBack = document.querySelector(".sort-select"); sortBack.value="name"; sortBack.dispatchEvent(new Event("change"))');

      await click('#library-tags-toggle');
      assert.equal(await evaluate('document.querySelector("dialog[open]")'), null);
      assert.equal(await evaluate('document.querySelectorAll("#library-tags .tag-options").length'), 1);
      assert.equal(await evaluate('document.querySelector("[data-tag=system], [data-tag=skilldial], [data-tag=meta-skill]")'), null);
      await click('[data-tag="one"]');
      assert.equal(await rowCount(), 1);
      await click('[data-tag="three"]');
      assert.equal(await rowCount(), 1);
      assert.equal(await evaluate('document.querySelectorAll(".active-filters button.chip").length'), 2);
      await evaluate('const mode = document.querySelector("[aria-label=\\"Tag matching\\"]"); mode.value = "any"; mode.dispatchEvent(new Event("change"));');
      assert.equal(await rowCount(), 3);
      await assertNoSerializedElements();
      assert.equal(await evaluate('document.querySelector("#library-tags-toggle .filter-count").textContent'), '2');
      await click('#library-filters-toggle');
      await evaluate('const facet = document.querySelector(".filter-facets select"); facet.selectedIndex = 1; facet.dispatchEvent(new Event("change"))');
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".filter-count")].map(e => e.textContent)'), ['2', '1']);
      await click('#library-tags-toggle');
      await textButton('Clear filters');
      assert.equal(await evaluate('document.querySelectorAll(".active-filters button.chip").length'), 0);
      await evaluate('document.querySelector("[data-tag=one]").focus()');
      await key('Escape');
      await wait('document.querySelector("#library-tags").hidden && document.activeElement.id === "library-tags-toggle"');

      await evaluate('document.querySelector(".result-button").focus()');
      await key('Enter');
      await wait('document.querySelector("#reader-screen h6")?.textContent === "Sixth"')
        .catch(async error => { throw new Error(error.message + '\\n' + await evaluate('location.hash + " " + document.querySelector("#reader-screen").innerText')); });
      assert.equal(await evaluate('document.querySelector("#reader-screen article h1") === null'), true);
      assert.equal(await evaluate('document.querySelectorAll("#reader-screen th").length'), 2);
      assert.equal(await evaluate('document.querySelectorAll("#reader-screen li li").length'), 1);
      assert.equal(await evaluate('document.querySelector("#reader-screen article a")?.href'), 'https://example.com/?q=fixture&mode=2');

      // 2.0 removed the proposals inbox: the reader shows no proposal banner.
      assert.equal(await evaluate('document.querySelector("#reader-screen .proposal-banner")'), null);
      assert.equal(await evaluate('document.querySelector(".trigger-text dt").textContent'), 'Description');
      assert.equal(await evaluate('document.querySelector(".reader-file-tabs")'), null);
      await textButton('History');
      await wait('document.querySelector(".history-viewer")?.textContent.includes("Restore this version")');
      assert.equal(await evaluate('document.querySelector(".reader-inspector").hidden'), true);
      assert.match(await evaluate('document.querySelector(".history-row").textContent'), /2 files/);
      await click('.history-row');
      await wait('!document.querySelector(".history-viewer").textContent.includes("Loading")');
      assert.doesNotMatch(await evaluate('document.querySelector(".history-viewer").textContent'), /Restore this version/);
      await textButton('Files');
      await textButton('notes.md');
      await wait('document.querySelector(".bundle-preview")?.textContent.includes("Supporting notes")');
      assert.equal(await evaluate('document.querySelector(".bundle-file").title'), 'references/notes.md');
      assert.deepEqual(await evaluate(`import('/js/components/bundleBrowser.js').then(({bundleBrowser}) => {
        const root = bundleBrowser({ 'a/sub/first.md': 'One', 'b/second.md': 'Two', 'root.md': 'Three' }, () => {});
        const dirs = [...root.querySelectorAll('.bundle-folder')];
        const child = root.querySelector('[data-file="a/sub/first.md"]');
        const initiallyOpen = dirs.every(d => d.getAttribute('aria-expanded') === 'true');
        dirs[0].click();
        const hidden = !!child.closest('[hidden]') && !root.querySelector('[data-file="b/second.md"]').closest('[hidden]');
        dirs[0].click();
        return [dirs.length, initiallyOpen, hidden, !child.closest('[hidden]'),
          bundleBrowser({'one.txt':'1'}, () => {}).querySelectorAll('.bundle-folder').length];
      })`), [3, true, true, true, 0]);
      await textButton('Destinations');
      await textButton('Instructions');
      await click('.reader-inspector summary');
      await textButton('Add tag');
      await wait('document.querySelector("dialog[open] input") === document.activeElement');
      await key('Escape');
      await wait('!document.querySelector("dialog[open]")');
      // Skill icon: initials by default, then a built-in icon, an uploaded image (resized to 128 px) and back to initials.
      assert.equal(await evaluate('document.querySelector("#reader-screen .skill-badge-button .skill-glyph").dataset.badge'), 'initials');
      assert.equal(await evaluate('document.querySelector("#reader-screen .skill-badge-button .skill-glyph").textContent'), 'F');
      await click('#reader-screen .skill-badge-button');
      await wait('document.querySelector("dialog.icon-picker[open]")');
      assert.ok(await evaluate('document.querySelectorAll("dialog.icon-picker .icon-choice").length >= 30'));
      await evaluate('{ const iconFilter = document.querySelector("[data-control=icon-filter]"); iconFilter.value = "termin"; iconFilter.dispatchEvent(new Event("input")); }');
      assert.deepEqual(await evaluate('[...document.querySelectorAll("dialog.icon-picker .icon-choice")].filter(choice => !choice.hidden).map(choice => choice.dataset.icon)'), ['terminal']);
      await evaluate('{ const iconFilter = document.querySelector("[data-control=icon-filter]"); iconFilter.value = "zzz"; iconFilter.dispatchEvent(new Event("input")); }');
      assert.equal(await evaluate('document.querySelector(".icon-picker-empty").hidden'), false);
      await evaluate('{ const iconFilter = document.querySelector("[data-control=icon-filter]"); iconFilter.value = ""; iconFilter.dispatchEvent(new Event("input")); }');
      assert.equal(await evaluate('document.querySelector("[data-control=save-icon]").disabled'), true);
      await click('dialog.icon-picker [data-icon="terminal"]');
      assert.equal(await evaluate('document.querySelector("dialog.icon-picker [data-icon=terminal]").getAttribute("aria-pressed")'), 'true');
      await click('[data-control=save-icon]');
      await until(() => fixture.appearanceRequests.length === 1, 'Icon choice was not saved');
      assert.deepEqual(fixture.appearanceRequests[0], { key: 'fixture', icon: 'terminal' });
      await wait('document.querySelector("#reader-screen .skill-badge-button .skill-glyph")?.dataset.badge === "icon"', 'reader badge did not show the icon');
      await wait('document.querySelector("#library-screen [data-control=row-fixture] .skill-glyph")?.dataset.badge === "icon"', 'library badge did not show the icon');
      // The custom icon also reaches the Ctrl+K palette.
      await key('k', 2, 'KeyK');
      await wait('document.querySelector("dialog.palette[open]")');
      await evaluate('{ const paletteSkill = document.querySelector(".palette-input"); paletteSkill.value = "Fixture"; paletteSkill.dispatchEvent(new Event("input")); }');
      await wait('document.querySelector(".palette-item .skill-glyph[data-badge=icon]")', 'palette did not show the custom icon');
      await key('Escape');
      await wait('!document.querySelector("dialog.palette")');
      await click('#reader-screen .skill-badge-button');
      await wait('document.querySelector("dialog.icon-picker[open]")');
      await evaluate(`(async () => {
        const canvas = document.createElement('canvas'); canvas.width = 400; canvas.height = 300;
        const context = canvas.getContext('2d'); context.fillStyle = '#e4572e'; context.fillRect(0, 0, 400, 300);
        const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
        const input = document.querySelector('dialog.icon-picker input[type=file]');
        const transfer = new DataTransfer(); transfer.items.add(new File([blob], 'logo.png', { type: 'image/png' }));
        input.files = transfer.files; input.dispatchEvent(new Event('change'));
      })()`);
      await wait('document.querySelector("dialog.icon-picker .icon-picker-preview img")', 'uploaded image was not previewed');
      assert.deepEqual(await evaluate(`new Promise(resolve => { const image = new Image(); image.onload = () => resolve([image.width, image.height]);
        image.src = document.querySelector("dialog.icon-picker .icon-picker-preview img").src; })`), [128, 128]);
      await click('[data-control=save-icon]');
      await until(() => fixture.appearanceRequests.length === 2, 'Image was not saved');
      assert.match(fixture.appearanceRequests[1].image, /^data:image\/(webp|png);base64,/);
      await wait('document.querySelector("#reader-screen .skill-badge-button .skill-glyph")?.dataset.badge === "image"', 'reader badge did not show the image');
      await click('#reader-screen .skill-badge-button');
      await wait('document.querySelector("dialog.icon-picker[open]")');
      await click('[data-control=reset-initials]');
      await click('[data-control=save-icon]');
      await until(() => fixture.appearanceRequests.length === 3, 'Reset was not saved');
      assert.deepEqual(fixture.appearanceRequests[2], { key: 'fixture', reset: true });
      await wait('document.querySelector("#reader-screen .skill-badge-button .skill-glyph")?.dataset.badge === "initials"', 'reader badge did not return to initials');
      assert.ok(await evaluate('[...document.querySelectorAll("#reader-screen button")].some(b => b.textContent.includes("Copy skill prompt"))'));
      await textButton('Edit skill');
      await wait('document.querySelector(".editor-workspace .doctor-score-chip")?.textContent === "100"');
      // Editor 2.0: write pane with toolbar and budget meters beside the live preview.
      await wait('document.querySelector(".editor-workspace .editor-toolbar") && document.querySelectorAll(".budget-meter").length === 3');
      await wait('document.querySelector(".editor-side .markdown")?.textContent.length > 0');
      await wait('document.querySelector(".budget-meters .provider-costs")?.textContent.includes("Codex ~11")');
      await evaluate(`(() => {
        const concise = document.querySelector('#editor-screen input[maxlength="1024"]');
        concise.value = 'Short';
        concise.dispatchEvent(new Event('input', { bubbles: true }));
      })()`);
      await wait('document.querySelector(".budget-meters .provider-costs")?.textContent.includes("Codex ~4")');
      await evaluate('const titleField = document.querySelector("#editor-screen label input"); titleField.value = "Edited"; titleField.dispatchEvent(new Event("input", { bubbles: true }));');
      // Ctrl+K opens the command palette; leaving the dirty editor from it still goes through the discard guard.
      await key('k', 2, 'KeyK');
      await wait('document.querySelector("dialog.palette[open]") && document.activeElement.classList.contains("palette-input")');
      await key('Escape');
      await wait('!document.querySelector("dialog.palette")');
      await key('k', 2, 'KeyK');
      await wait('document.querySelector("dialog.palette[open]")');
      await click('.palette [aria-label=Close]');
      await wait('!document.querySelector("dialog.palette")');
      await key('k', 2, 'KeyK');
      await wait('document.querySelector("dialog.palette[open]") && document.activeElement.classList.contains("palette-input")');
      await evaluate('const paletteInput = document.querySelector(".palette-input"); paletteInput.value = "srch lib"; paletteInput.dispatchEvent(new Event("input"));');
      await wait('document.querySelector(".palette-item[aria-selected=true] .palette-label")?.textContent === "Search the library"');
      await key('Enter');
      await wait('document.querySelector("dialog[open]") && document.activeElement.textContent === "Cancel"');
      await key('Enter');
      await wait('!document.querySelector("dialog") && !document.querySelector("#editor-screen").hidden');
      await key('k', 2, 'KeyK');
      await wait('document.querySelector("dialog.palette[open]")');
      await evaluate('const paletteAgain = document.querySelector(".palette-input"); paletteAgain.value = "Search the library"; paletteAgain.dispatchEvent(new Event("input"));');
      await key('Enter');
      await wait('document.querySelector("dialog[open]:not(.palette)")');
      await textButton('Discard changes');
      await wait('document.activeElement.id === "library-search"');

      await size(1280, 820, 1.25);
      await click('[data-route="explore"]');
      await wait('document.querySelector("#explore-screen .result-button")');
      await until(() => fixture.prefetched.has('Slow/SKILL.md'), 'Prefetch did not start');
      assert.match(await evaluate('document.querySelector(".repo-card h2").textContent'), /fixture\/repo/);
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".group-tabs .btn")].map(tab => tab.textContent)'), ['All73', 'Skills72', 'Docs1']);
      // A repository opens on the Skills tab so READMEs and docs do not crowd out actual skills.
      assert.equal(await evaluate('document.querySelector(".group-tabs [aria-pressed=true]").textContent'), 'Skills72');
      assert.match(await evaluate('document.querySelector(".result-row:nth-child(2) .files-badge").textContent'), /📦 Bundle · 2 files/);
      assert.match(await evaluate('document.querySelector(".result-row:nth-child(2) .stars-badge").textContent'), /★ 18[.,]4K/i);
      assert.equal(await evaluate('document.querySelector(".result-row:nth-child(30) .files-badge").textContent'), '1 file (SKILL.md)');
      // Infinite scroll: the first 50 rows render, more load as the sentinel scrolls into view, and the count stays pinned.
      assert.equal(await evaluate('document.querySelectorAll("#explore-screen .result-row").length'), 50);
      assert.ok(await evaluate('Boolean(document.querySelector(".load-more-sentinel button"))'));
      await evaluate('{ const list = document.querySelector(".explore-results"); list.scrollTop = list.scrollHeight; }');
      await wait('document.querySelectorAll("#explore-screen .result-row").length === 72 && !document.querySelector(".load-more-sentinel")',
        'more Explore rows load on scroll');
      const pinned = await evaluate(`(() => {
        const list = document.querySelector(".explore-results");
        list.scrollTop = list.scrollHeight;
        const summary = document.querySelector(".explore-summary").getBoundingClientRect();
        return { position: getComputedStyle(document.querySelector(".explore-summary")).position, scrolled: list.scrollTop,
          offset: Math.round(summary.top - list.getBoundingClientRect().top), height: summary.height };
      })()`);
      assert.ok(pinned.position === 'sticky' && pinned.scrolled > 0 && Math.abs(pinned.offset) <= 4 && pinned.height > 0,
        'the result count stays visible while scrolling ' + JSON.stringify(pinned));
      await evaluate('document.querySelector(".explore-results").scrollTop = 0');
      assert.equal(await evaluate('document.querySelector("[data-control=direct-import]").textContent'), 'Import from URL / File');
      // Selection checkboxes are real 24 px targets.
      assert.equal(await evaluate('[...document.querySelectorAll(".result-pick")].filter(box => box.offsetParent).map(box => { const r = box.getBoundingClientRect(); return Math.min(r.width, r.height); }).filter(size => size < 23.5).join() || true'), true);
      await evaluate('for (const box of [...document.querySelectorAll(".result-pick")].slice(3, 5)) box.click()');
      await wait('!document.querySelector(".batch-bar").hidden && document.querySelector(".batch-bar").textContent.includes("2 selected")');
      assert.equal(await evaluate('document.querySelector("[data-control=import-selected]").textContent'), 'Import 2 selected skills');
      assert.equal(await evaluate('document.querySelector("[data-control=deselect-all]").textContent'), 'Deselect all');
      await textButton('Deselect all');
      await wait('document.querySelector(".batch-bar").hidden');
      // Every row keeps the checkbox column: an installed skill gets an empty slot, an offline catalog skill a real checkbox.
      assert.deepEqual(await evaluate(`(() => {
        const rows = [...document.querySelectorAll("#explore-screen .result-row")];
        const row = title => rows.find(item => ["", " review"].some(end => item.querySelector(".result-title")?.textContent === title + end));
        const lefts = new Set(rows.slice(0, 8).map(item => Math.round(item.querySelector(".result-button").getBoundingClientRect().left)));
        return { slot: row("Skill 3").firstElementChild.matches("span.result-pick-spacer"), catalog: row("Skill 5").firstElementChild.matches("input.result-pick"),
          aligned: lefts.size, every: rows.every(item => item.firstElementChild.classList.contains("result-pick")) };
      })()`), { slot: true, catalog: true, aligned: 1, every: true });
      await wait('document.querySelector("#explore-screen .result-row:nth-child(2) .result-title")?.textContent === "Fast review"');
      assert.equal(fixture.preparing.size, 0);
      await click('#explore-screen .result-row:nth-child(1) button');
      await wait('document.querySelector(".preview-loading")');
      assert.equal(await evaluate(`(() => {
        document.querySelector("#explore-screen .result-row:nth-child(2) button").click();
        return document.querySelector("#explore-preview h2")?.textContent === "Fast review" && !document.querySelector(".preview-loading");
      })()`), true);
      for (const [width, height] of [[1280, 820], [1024, 660]]) {
        await size(width, height, 1);
        await wait('innerWidth === ' + width + ' && innerHeight === ' + height);
        assert.deepEqual(await evaluate(`(() => {
          const action = document.querySelector(".preview-actions .primary").getBoundingClientRect();
          const documentBody = document.querySelector(".import-document");
          const results = document.querySelector(".explore-results");
          const code = documentBody.querySelector("pre");
          return {
            outerFits: document.documentElement.scrollHeight === innerHeight && scrollY === 0,
            actionFits: action.height >= 29 && action.top >= 0 && action.bottom <= innerHeight && action.right <= innerWidth,
            documentScrolls: documentBody.scrollHeight > documentBody.clientHeight,
            resultsScroll: results.scrollHeight > results.clientHeight,
            codeOverflow: getComputedStyle(code).overflowY,
            backDisplay: getComputedStyle(document.querySelector(".explore-back")).display
          };
        })()`), { outerFits: true, actionFits: true, documentScrolls: true, resultsScroll: true,
          codeOverflow: 'visible', backDisplay: 'none' }, width + ' × ' + height);
      }
      await size(768, 660, 1);
      await wait('innerWidth === 768');
      assert.equal(await evaluate('getComputedStyle(document.querySelector(".explore-back")).display'), 'none');
      fixture.releaseSlow();
      await until(() => fixture.slowFinished, 'Slow preview never completed');
      await wait('document.querySelector("#explore-screen .result-row:nth-child(1) .result-title")?.textContent === "Slow review"');
      assert.equal(await evaluate('document.querySelector("#explore-preview h2").textContent'), 'Fast review');
      assert.equal(fixture.prefetched.get('Fast/SKILL.md'), 1);
      await size(480, 600, 1);
      await wait('innerWidth === 480');
      assert.equal(await evaluate('getComputedStyle(document.querySelector(".explore-results-column")).display'), 'none');
      await textButton('← Back to results');
      await click('#explore-screen .result-row:nth-child(3) button');
      await wait('document.querySelector("#explore-preview h2")?.textContent === "Preview unavailable"');
      assert.equal(await evaluate('document.querySelector(".preview-actions .primary")'), null);
      await textButton('← Back to results');
      await click('#explore-screen .result-row:nth-child(2) button');
      await wait('document.querySelector("#explore-preview h2")?.textContent === "Fast review"');
      assert.match(await evaluate('document.querySelector(".preview-trust")?.textContent ?? ""'), /★ 18[.,]4K stars/i);
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".deploy-chip")].filter(chip => chip.querySelector("input").checked).map(chip => chip.dataset.provider)'), ['codex', 'gemini']);
      // Bundle files open as tabs inside the preview instead of a modal.
      await click('.file-tab[data-path="references/notes.md"]');
      await wait('document.querySelector(".import-document")?.textContent.includes("The pinned supporting file.")');
      await click('.file-tab[data-path=""]');
      await wait('document.querySelector(".import-document")?.textContent.includes("Reviewed body")');
      // Expand opens a full-window reader on the same file; it can switch bundle files and Esc returns to the preview.
      await evaluate('document.querySelector("#explore-preview [data-control=expand-reader]").focus()');
      await click('#explore-preview [data-control=expand-reader]');
      await wait('document.querySelector("dialog.reader-dialog[open] .reader-body")?.textContent.includes("Reviewed body")', 'the reader did not open');
      assert.ok(await evaluate('(() => { const r = document.querySelector("dialog.reader-dialog[open]").getBoundingClientRect(); return r.width >= innerWidth * 0.88 && r.height >= innerHeight * 0.88; })()'),
        'the reader fills the window');
      await evaluate('{ const picker = document.querySelector("dialog.reader-dialog[open] .reader-picker"); picker.value = "references/notes.md"; picker.dispatchEvent(new Event("change")); }');
      await wait('document.querySelector("dialog.reader-dialog[open] .reader-body")?.textContent.includes("The pinned supporting file.")', 'the reader did not switch files');
      await key('Escape');
      await wait('!document.querySelector("dialog.reader-dialog")', 'Esc did not close the reader');
      assert.equal(await evaluate('document.activeElement?.dataset.control'), 'expand-reader', 'focus returns to Expand');
      await textButton('+ Add this skill');
      await until(() => fixture.applied, 'No import request received');
      assert.equal(fixture.preparing.get('Fast/SKILL.md'), 'Fast-commit');
      assert.deepEqual(fixture.applied, { route: '/imports/Fast-plan/apply', data: { revision: 'Fast-commit', name: 'fixture-import', providers: ['codex', 'gemini'] } });
      await wait('!document.querySelector("#reader-screen").hidden');
      await click('[data-route="explore"]');
      await wait('document.querySelector("#explore-screen .result-button")');
      fixture.scriptBatch = true;
      fixture.applied = null;
      await click('#explore-screen .result-button');
      await wait('document.querySelector(".review-footer")?.offsetHeight');
      await click('#explore-screen .result-pick');
      assert.equal(await evaluate('document.querySelector(".review-footer").offsetHeight'), 0);
      await click('[data-control=import-selected]');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("scripts/run.py")');
      await textButton('Continue review');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("logo.png")');
      assert.equal(fixture.applied, null);
      await textButton('Import available files');
      await until(() => fixture.applied, 'batch was not applied');
      assert.equal(fixture.applied.data.confirm_scripts, true);
      assert.equal(fixture.applied.data.confirm_skipped, true);
      fixture.scriptBatch = false;
      await wait('document.querySelector(".batch-bar").hidden');
      // Pasting `npx skills add owner/repo --skill name` lists the repository and opens that skill, with a copy action back.
      await evaluate('{ const pasted = document.querySelector("#explore-screen input[type=search]"); pasted.value = "npx skills add fixture/repo --skill fast"; pasted.dispatchEvent(new Event("input")); }');
      await wait('document.querySelector("#explore-preview h2")?.textContent === "Fast review"', 'the pasted npx command did not open the named skill');
      assert.equal(await evaluate('document.querySelector("#explore-preview [data-control=copy-npx]").title'), 'npx skills add fixture/repo --skill Fast');
      await evaluate('{ const pasted = document.querySelector("#explore-screen input[type=search]"); pasted.value = ""; pasted.dispatchEvent(new Event("input")); }');
      await wait('document.querySelector("#explore-preview .preview-empty") && document.querySelectorAll(".result-pick").length > 4 && !document.querySelector(".explore-results.is-stale")');
      // All skills.sh: the live directory in pages of 40, with an honest "Showing X of Y" line and more on scroll.
      await click('[data-mode="skills.sh"]');
      await wait('document.querySelectorAll("#explore-screen .result-row").length === 40 && !document.querySelector(".explore-results.is-stale")', 'the first skills.sh page did not load');
      assert.equal(await evaluate('document.querySelector("[data-mode=\'skills.sh\']").getAttribute("aria-pressed")'), 'true');
      assert.equal(await evaluate('document.querySelector(".explore-count-text").textContent'), 'Showing 40 of 95 featured skills from skills.sh — type to search the full directory');
      assert.equal(await evaluate('document.querySelector("#explore-screen .explore-toolbar select").closest(".field").hidden'), true, 'curated source picker is hidden');
      await wait(`(() => { scrollTo(0, 1e6); const list = document.querySelector(".explore-results"); list.scrollTop = list.scrollHeight;
        return document.querySelectorAll("#explore-screen .result-row").length === 95 && !document.querySelector(".load-more-sentinel"); })()`, 'skills.sh pages did not load on scroll');
      assert.equal(await evaluate('document.querySelector(".explore-count-text").textContent'), '95 featured skills from skills.sh — type to search the full directory');
      assert.deepEqual(fixture.skillsShPages, [0, 40, 80]);
      await click('.explore-results .result-button');
      await wait('document.querySelector(".preview-skeleton .skeleton-tabs")');
      await evaluate('document.querySelectorAll(".explore-results .result-button")[1].click()');
      await wait('document.querySelector("#explore-preview h2")?.textContent === "remote-1 review"');
      await delay(750);
      assert.equal(await evaluate('document.querySelector("#explore-preview h2").textContent'), 'remote-1 review');
      await click('[data-mode="curated"]');
      await wait('document.querySelector(".repo-card") && !document.querySelector(".explore-results.is-stale")', 'curated sources did not come back');
      await evaluate('scrollTo(0, 0)');

      await click('[data-route="settings"]');
      await wait('document.querySelector(".connection-card[aria-label^=Gemini]")');
      assert.equal(await evaluate('document.querySelector(".connection-card[aria-label^=Gemini] .status-badge").textContent'), 'Sync needs review');
      assert.match(await evaluate('document.querySelector(".connection-card[aria-label^=Gemini] .capabilities").textContent'), /File sync.*MCP.*Connected/);
      assert.doesNotMatch(await evaluate('document.querySelector(".connection-card[aria-label=Claude]").textContent'), /Not installed/);
      await textButton('General');
      await wait('document.querySelector("#settings-screen").textContent.includes("Build details")');
      assert.equal(await evaluate('!!document.querySelector("#settings-screen select")'), false);
      await click('#match-windows-theme');
      await until(() => fixture.theme === 'system', 'System theme was not saved');
      await click('#match-windows-theme');
      if (await evaluate('document.documentElement.dataset.theme === "dark"')) await click('#quick-theme');
      await wait('document.documentElement.dataset.theme === "light"');
      await verifyContrast(evaluate);
      assert.ok(await evaluate('document.documentElement.scrollWidth <= innerWidth'));
      await textButton('Diagnostics');
      await wait('document.querySelector("#settings-screen").textContent.includes("Watching 1 folders")');
      // Native replaceChildren would print null or undefined as text; nothing like that may reach the screen.
      assert.equal(await evaluate(`(() => {
        const walker = document.createTreeWalker(document.querySelector("#settings-screen"), NodeFilter.SHOW_TEXT);
        while (walker.nextNode()) if (/^(null|undefined|false)$/.test(walker.currentNode.textContent.trim())) return walker.currentNode.textContent;
        return "";
      })()`), '');
      assert.ok(await evaluate('[...document.querySelectorAll("#settings-screen button")].some(b => b.textContent.includes("Verify & Sync All Folders"))'));
      assert.match(await evaluate('document.querySelector("#settings-screen .watched-folder").textContent'), /ChatGPT \/ Codex.*\/codex/);
      assert.equal(await evaluate('document.querySelector("#settings-screen .backups").open'), false);
      await click('#settings-screen .backups summary');
      assert.match(await evaluate('document.querySelector("#settings-screen .backups summary").textContent'), /Saved recovery copies \(1\)/);
      assert.match(await evaluate('document.querySelector("#settings-screen .backup-row").textContent'),
        /edited in SkillDial and in this tool[\s\S]*Preview \/ Compare[\s\S]*More actions[\s\S]*Restore as copy[\s\S]*Replace current skill/);
      await click('.backup-row input[type=checkbox]');
      await textButton('Delete selected (1)');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("active Undo")');
      await textButton('Cancel');
      await textButton('Review Gemini');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("Frontmatter unchanged")');
      await key('Escape');
      await wait('!document.querySelector("dialog[open]")');
      await textButton('Recent Operations');
      await wait('document.querySelector("#settings-screen").textContent.includes("Applied a projection")');
      assert.equal(await evaluate('document.querySelector("#settings-screen .activity-row .status-badge").textContent'), 'Synced');
      assert.equal(await evaluate('document.querySelector(".operation-paths").closest("li").dataset.tone'), 'warn');
      await click('.operation-paths summary');
      assert.match(await evaluate('document.querySelector(".operation-paths").innerText'), /2\/3 synced · 1 failed[\s\S]*Permission denied/);
      assert.equal(await evaluate('document.querySelectorAll(".operation-path[data-outcome]").length'), 3);
      await textButton('Trash');
      await wait('!document.querySelector("#settings-screen").textContent.includes("Applied a projection")');
      assert.match(await evaluate('document.querySelector(".trash-row").textContent'), /Files missingRemove entry$/);
      assert.equal(await evaluate('document.querySelectorAll(".trash-row button").length'), 3);
      assert.match(await evaluate('document.querySelectorAll(".trash-row")[1].textContent'), /Project-only/);
      assert.equal(await evaluate('[...document.querySelectorAll(".trash-row .danger, .btn.danger")].filter(b => b.offsetWidth).every(b => b.querySelector("svg") && getComputedStyle(b).backgroundColor === "rgb(197, 37, 53)")'), true);
      await textButton('Empty Trash');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("permanently deleted")');
      assert.equal(await evaluate('document.querySelector("dialog[open] h2").textContent'), 'Empty Trash?');
      await textButton('Cancel');
      assert.equal(fixture.startup, true);
      assert.equal(fixture.tray, true);

      // The Updates section; 2.0 removed the continuous skill learning toggle.
      await textButton('General');
      await wait('document.querySelector("#settings-screen").textContent.includes("Updates")');
      assert.equal(await evaluate('document.querySelector("#settings-screen").textContent.includes("Continuous skill learning")'), false);
      await wait('document.querySelector("#settings-screen").textContent.includes("SkillDial 1.4.1 is available")');
      // The update notice is a slim strip under the header (not a dot in the crowded header) that stays tinted on hover.
      await wait('!document.querySelector("#update-banner").hidden');
      assert.match(await evaluate('document.querySelector("#update-banner").textContent'), /Update available: v1\.4\.1 · You have v1\.4\.0/);
      assert.ok(await evaluate('document.querySelector("#update-banner").getBoundingClientRect().top >= document.querySelector(".app-bar").getBoundingClientRect().bottom - 1'));
      assert.equal(await evaluate('document.querySelector(".app-tools [data-update-action]")'), null);
      const stripBefore = await evaluate('getComputedStyle(document.querySelector("#update-banner")).backgroundColor');
      { const box = await evaluate('(({ x, y, width, height }) => ({ x, y, width, height }))(document.querySelector(".update-strip-text").getBoundingClientRect())');
        await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: box.x + box.width / 2, y: box.y + box.height / 2 }); }
      assert.equal(await evaluate('getComputedStyle(document.querySelector("#update-banner")).backgroundColor'), stripBefore, 'the strip must not change on hover');
      assert.notEqual(stripBefore, await evaluate('getComputedStyle(document.querySelector("#update-banner [data-update-action=apply]")).backgroundColor'));
      // Explore fills the window below the header and the strip without a page scrollbar.
      await size(1280, 820, 1);
      await click('[data-route="explore"]');
      await wait('innerWidth === 1280 && document.querySelector("#explore-screen .result-button")');
      await wait('document.documentElement.scrollHeight === innerHeight', 'Explore overflows the window while the update strip is shown');
      await size(480, 600, 1);
      await click('[data-route="settings"]');
      await wait('innerWidth === 480 && !document.querySelector("#settings-screen").hidden');
      // Optional GitHub sign-in for Explore: anonymous by default with the live quota, the gh CLI sign-in is one switch.
      await textButton('Connections');
      await wait('document.querySelector("#github-access")?.textContent.includes("58 of 60 API requests left")', 'GitHub access card missing');
      assert.match(await evaluate('document.querySelector("#github-access").textContent'), /5,000 requests an hour.*Anonymous/s);
      assert.equal(await evaluate('document.querySelector("#github-access input[type=password]").autocomplete'), 'off');
      await click('#github-access .check-row input');
      await until(() => fixture.githubAuth, 'GitHub CLI sign-in was not sent');
      assert.deepEqual(fixture.githubAuth, { use_gh_cli: true });
      await wait('document.querySelector("#github-access").textContent.includes("Using the GitHub CLI sign-in")');
      assert.ok(await evaluate('document.documentElement.scrollWidth <= innerWidth'), 'GitHub access card overflows at 480 px');
      await click('#update-banner [data-update-action=apply]');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("Update & Restart")');
      await evaluate('[...document.querySelectorAll("dialog[open] button")].find(b => b.textContent === "Update & Restart").click()');
      await until(() => fixture.updateApplied, 'Update was not applied');
      await wait('!document.querySelector("dialog[open]")');
      await click('#update-banner [data-update-action=dismiss]');
      await wait('document.querySelector("#update-banner").hidden');
      assert.equal(await evaluate('localStorage.getItem("skilldial_dismissed_update")'), 'v1.4.1');
      await evaluate('localStorage.removeItem("skilldial_dismissed_update")');

      // Welcome guide: three steps, opened from Settings, marks onboarding done when closed.
      fixture.onboarded = false;
      await textButton('General');
      await wait('[...document.querySelectorAll("#settings-screen button")].some(b => b.textContent.includes("Back up library"))');
      assert.equal(await evaluate('[...document.querySelectorAll("#settings-screen button")].some(b => b.textContent.includes("Restore from backup"))'), true);
      assert.equal(await evaluate('document.querySelector("#settings-screen [data-restore-file]")?.type'), 'file');
      await textButton('Run Welcome Guide');
      await wait('document.querySelector("dialog.onboarding[open]")?.textContent.includes("Your AI tools")');
      assert.match(await evaluate('document.querySelector(".onboarding-body").textContent'), /SkillDial found 2 AI tools/);
      await click('.onboarding-foot .primary');
      await wait('document.querySelector(".onboarding-stats")');
      assert.match(await evaluate('document.querySelector(".onboarding-stats").textContent'), /personal skills/);
      await click('.onboarding-foot .primary');
      await wait('document.querySelectorAll(".onboarding-prompts li").length === 3');
      assert.match(await evaluate('document.querySelector(".onboarding-prompts").textContent'), /Use SkillDial to find or create a skill for/);
      await click('.onboarding-foot .primary');
      await wait('!document.querySelector("dialog.onboarding")');
      await until(() => fixture.onboarded === true, 'Onboarding was not marked complete');

      // Library health: the always-loaded meter, pack scope, library audit and trigger tester.
      await click('[data-route="library"]');
      await wait('document.querySelector("#context-budget-meter")?.dataset.state === "over"', 'Budget meter did not load');
      assert.match(await evaluate('document.querySelector("#context-budget-meter").textContent'), /Highest provider: ~6\.0k tokens/);
      // Modals lock the page behind them: no wheel scrolling, and a click on the dimmed backdrop closes them.
      await size(480, 360, 1);
      await wait('innerHeight === 360 && document.documentElement.scrollHeight > innerHeight + 100');
      await evaluate('window.scrollTo(0, 0)');
      const wheel = () => send('Input.dispatchMouseEvent', { type: 'mouseWheel', x: 12, y: 300, deltaX: 0, deltaY: 400 });
      await wheel();
      await wait('scrollY > 0', 'the page itself should scroll without a dialog');
      await evaluate('window.scrollTo(0, 0)');
      await click('#context-budget-meter');
      await wait('document.querySelector("dialog[open] .budget-summary")');
      assert.equal(await evaluate('getComputedStyle(document.documentElement).overflowY'), 'hidden');
      for (let turn = 0; turn < 3; turn++) await wheel();
      await delay(200);
      assert.equal(await evaluate('scrollY'), 0, 'background scrolled behind the budget dialog');
      await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: 4, y: 354, button: 'left', clickCount: 1 });
      await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: 4, y: 354, button: 'left', clickCount: 1 });
      await wait('!document.querySelector("dialog[open]")', 'a backdrop click did not close the dialog');
      assert.notEqual(await evaluate('getComputedStyle(document.documentElement).overflowY'), 'hidden');
      await size(480, 600, 1);
      await wait('innerHeight === 600');
      await click('#context-budget-meter');
      await wait('document.querySelector("dialog[open] .budget-skills")');
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".provider-gauge [role=meter]")].map(e => e.ariaValueNow)'), ['1200', '3000', '6000']);
      assert.match(await evaluate('document.querySelector(".gauge-scale").textContent'), /2\.0k comfortable4\.0k limit/);
      assert.match(await evaluate('document.querySelector(".budget-skills .provider-costs").textContent'), /Codex ~400Gemini and Antigravity 0Claude ~1600/);
      assert.equal(await evaluate('document.querySelector(".budget-skills button").ariaLabel'), 'Edit storefront-ui');
      assert.equal(await evaluate('document.querySelector("[data-pack-action]")'), null);
      assert.equal(await evaluate('document.querySelector(".dialog-head [title=Close]").textContent'), '');
      await evaluate('document.querySelector("dialog[open]").close()');
      await wait('!document.querySelector("dialog[open]")');
      assert.equal(await evaluate('document.querySelector("#library-secondary").hidden'), true);
      await click('[aria-controls=library-secondary]');
      await wait('document.querySelector("#library-audit").offsetWidth > 0');
      await click('#library-audit');
      await wait('document.querySelector("dialog[open] .audit-score")');
      const audit = await evaluate('document.querySelector("dialog[open]").textContent');
      assert.match(audit, /71\/100/);
      assert.match(audit, /portal-ui-ux[\s\S]*storefront-ui-layout/);
      assert.match(audit, /refers to storefront-ui-genre-scifi/);
      await evaluate('document.querySelector("dialog[open]").close()');
      await wait('!document.querySelector("dialog[open]")');
      await click('#trigger-tester');
      await wait('document.querySelector("dialog[open] input[type=search]")');
      await evaluate('const prompt = document.querySelector("dialog[open] input[type=search]"); prompt.value = "Make a Storefront navbar"; prompt.dispatchEvent(new Event("input"));');
      await wait('document.querySelectorAll("dialog[open] .trigger-results li[data-verdict=tie]").length === 2', 'Trigger tester did not show the tie');
      assert.equal(fixture.triggerPrompts.at(-1).prompt, 'Make a Storefront navbar');
      assert.match(await evaluate('document.querySelector("dialog[open] .trigger-summary").textContent'), /Collision/);
      // A dialog hands focus back to its opener only when focus was lost with it: its "close" event runs after close()
      // returns, and must not take focus from a control that was focused in between (here the library row that opened it).
      assert.equal(await evaluate('document.querySelector("dialog[open]").close(); document.querySelector("[data-help=\\"Test triggers\\"]").focus(); ' +
        'new Promise(done => setTimeout(() => done(document.activeElement?.dataset.help), 50))'), 'Test triggers', 'a closed dialog took focus back');
      await wait('!document.querySelector("dialog[open]")');
      // Esc closes an open help popover even when focus has moved elsewhere, and leaves that focus alone.
      await click('[data-help="Test triggers"]');
      await wait('!document.querySelector("[data-help=\\"Test triggers\\"] + .help-popover").hidden');
      await evaluate('document.querySelector("#library-audit").focus()');
      await key('Escape');
      await wait('document.querySelector("[data-help=\\"Test triggers\\"] + .help-popover").hidden', 'help did not close on Esc with focus elsewhere');
      assert.equal(await evaluate('document.activeElement?.id'), 'library-audit');
      // "?" help next to both health tools: what it does and when to use it, inside the window, closed by Esc or a click away.
      for (const [topic, what] of [['Run Library Audit', /1,024 characters/], ['Test triggers', /no tokens are spent/]]) {
        const selector = '[data-help="' + topic + '"]';
        await evaluate('document.querySelector(' + JSON.stringify(selector) + ').focus()');
        await click(selector);
        await wait('!document.querySelector(' + JSON.stringify(selector + ' + .help-popover') + ').hidden', topic + ' help did not open');
        const help = await evaluate('(() => { const p = document.querySelector(' + JSON.stringify(selector + ' + .help-popover') + '); const r = p.getBoundingClientRect(); ' +
          'return { text: p.textContent, inside: r.left >= 0 && r.right <= innerWidth + 0.5, expanded: document.querySelector(' + JSON.stringify(selector) + ').getAttribute("aria-expanded") }; })()');
        assert.match(help.text, what);
        assert.match(help.text, /When to use it/);
        assert.ok(help.inside, topic + ' help runs past the window edge');
        assert.equal(help.expanded, 'true');
        await key('Escape');
        await wait('document.querySelector(' + JSON.stringify(selector + ' + .help-popover') + ').hidden', topic + ' help did not close on Esc')
          .catch(async error => { throw new Error(error.message + ' (focus: ' + await evaluate('document.activeElement?.outerHTML.slice(0, 160)') + ')'); });
        assert.equal(await evaluate('document.activeElement?.dataset.help'), topic);
      }
      // Each "?" is the second half of its tool's split button: one shared frame, a divider, two separate click targets.
      assert.deepEqual(await evaluate(`["#library-audit", "#trigger-tester"].map(id => {
        const main = document.querySelector(id), group = main.parentElement, help = group.querySelector(".help-button");
        const frame = getComputedStyle(group), mainBox = main.getBoundingClientRect(), helpBox = help.getBoundingClientRect();
        return { split: group.classList.contains("split-button"), frame: frame.borderTopWidth + " " + frame.borderTopStyle,
          mainBorder: getComputedStyle(main).borderTopWidth, divider: getComputedStyle(help.parentElement).borderLeftWidth,
          touching: Math.abs(helpBox.left - mainBox.right) <= 1.5 && Math.abs(helpBox.top - mainBox.top) <= 1.5 && Math.abs(helpBox.height - mainBox.height) <= 1.5,
          separate: main !== help && !main.contains(help) };
      })`), [0, 1].map(() => ({ split: true, frame: '1px solid', mainBorder: '0px', divider: '1px', touching: true, separate: true })));
      await click('[data-help="Test triggers"]');
      await evaluate('document.querySelector("#library-search").dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }))');
      await wait('document.querySelector("[data-help=\'Test triggers\'] + .help-popover").hidden', 'a click elsewhere did not close the help');
      // My Skills are cards, and Project-only skills name their projects.
      assert.deepEqual(await evaluate(`(() => { const row = getComputedStyle(document.querySelector("#library-screen .library-row"));
        return { border: row.borderTopStyle, gap: getComputedStyle(document.querySelector("#library-screen .results")).rowGap, filled: row.backgroundColor !== "rgba(0, 0, 0, 0)" }; })()`),
        { border: 'solid', gap: '8px', filled: true });
      assert.deepEqual(await evaluate(`import("/js/components/skillList.js").then(list => [
        (() => { const badge = list.projectScopeBadge({ scope: "project", projects: ["Clientwork", "SkillDial"] });
          const more = badge.querySelector("button");
          more.click();
          return [badge.firstElementChild.textContent, more.textContent, more.getAttribute("aria-expanded")]; })(),
        list.projectScopeBadge({ scope: "project" }).textContent,
        list.projectScopeBadge({ scope: "off" }).textContent,
        list.projectScopeBadge({ scope: "global", projects: ["SkillDial"] })])`),
        [['Project-only · Clientwork', '+1', 'true'], 'Project-only · Unassigned', 'Off', null]);
      await click('[data-control="category-template"]');
      await wait('document.querySelector("[data-template-note]")', 'the Built-in & Templates note is missing');
      assert.match(await evaluate('document.querySelector("[data-template-note]").textContent'), /starter blueprints.*not synced/);
      await click('[data-control="category-user"]');
      await wait('!document.querySelector("[data-template-note]")');

      // Library Select mode: no checkboxes until Select is clicked; SkillDial's own and built-in skills keep an empty slot.
      assert.equal(await evaluate('document.querySelector("#library-screen .row-pick")'), null, 'checkboxes are hidden by default');
      await click('#library-select');
      await wait('document.querySelector("#library-screen [data-select-skill=fixture]") && !document.querySelector("[data-select-bar]").hidden');
      assert.equal(await evaluate('document.querySelector("#library-select").getAttribute("aria-pressed")'), 'true');
      assert.equal(await evaluate('document.querySelector("[data-select-add-tag]").disabled'), true, 'nothing selected yet');
      await click('[data-select-all]');
      await wait('/^3 selected/.test(document.querySelector("[data-select-count]").textContent)');
      await evaluate('(() => { const box = document.querySelector("[data-select-tag]"); box.value = "#Review"; })()');
      await click('[data-select-add-tag]');
      await until(() => fixture.tagBatches.length === 1, 'the batch tag request was not sent');
      assert.deepEqual([...fixture.tagBatches[0].names].sort(), ['conflicted', 'fixture', 'mirrored']);
      assert.deepEqual([fixture.tagBatches[0].add, fixture.tagBatches[0].remove], [['review'], []]);
      await click('[data-select-scope=project]');
      await until(() => fixture.scopeRequests.at(-1)?.names?.length === 3, 'bulk scope was not sent');
      await click('#library-select');
      await wait('!document.querySelector("#library-screen .row-pick") && document.querySelector("[data-select-bar]").hidden', 'Done did not leave Select mode');
      const scopesBeforeProjects = fixture.scopeRequests.length;

      // Projects: add a folder, choose skills and targets, save.
      await click('[data-route="projects"]');
      await wait('document.querySelector("#projects-screen .workspaces-empty")');
      assert.equal(await evaluate('document.querySelector("#projects-screen .page-heading .actions .btn").hidden'), true, 'empty Projects shows one add button');
      // A heading focused by navigation never draws an outline over the intro below it.
      assert.equal(await evaluate('(() => { const title = document.querySelector("#projects-screen h1"); title.focus(); return getComputedStyle(title).outlineStyle; })()'), 'none');
      await textButton('Add your first project');
      await wait('document.querySelector("dialog[open] input")');
      await evaluate('const projectPath = document.querySelector("dialog[open] input"); projectPath.value = "C:/code/demo-app"; projectPath.dispatchEvent(new Event("input"));');
      await evaluate('[...document.querySelectorAll("dialog[open] button")].find(b => b.textContent === "Add project").click()');
      await wait('document.querySelector(".workspace-detail h2")?.textContent === "demo-app"');
      assert.equal(await evaluate('document.querySelector(".workspace-foot .primary").disabled'), true);
      // A new project lists no active skills and opens + Add skills in a dialog, which shows every skill's scope
      // and marks Global skills as already active everywhere.
      await wait('document.querySelector("dialog[open][data-add-skills-dialog] [data-available-skills]")', 'the + Add skills dialog did not open for a new project');
      assert.match(await evaluate('document.querySelector("[data-active-skills]").textContent'), /No skills in this project yet/);
      assert.equal(await evaluate('document.querySelector("[data-available-skills] [data-row-skill=fixture] .scope-badge").textContent'), 'Global');
      assert.equal(await evaluate('document.querySelector("[data-available-skills] [data-row-skill=fixture] .state-badge")'), null);
      assert.equal(await evaluate('document.querySelector("[data-add-skill=fixture]").textContent'), 'Add anyway');
      await click('[data-add-skill="fixture"]');
      await wait('document.querySelector("[data-active-skills] [data-row-skill=fixture] [data-state=new]")', 'the chosen skill did not move to Active');
      assert.equal(await evaluate('document.querySelector("[data-available-skills] [data-row-skill=fixture]")'), null);
      assert.match(await evaluate('document.querySelector("[data-add-summary]").textContent'), /1 skill added, not saved yet/);
      await click('[data-add-done]');
      await wait('!document.querySelector("dialog[open]")');
      // The old checkbox list and the "Add skills" section at the bottom are gone.
      assert.equal(await evaluate('document.querySelector(".workspace-detail [data-add-skills], .workspace-detail .workspace-skill input[type=checkbox]")'), null);
      await click('.workspace-targets input[data-target="gemini"]');
      await click('.workspace-foot .primary');
      await until(() => fixture.workspaceUpdate, 'Workspace update was not sent');
      assert.deepEqual(fixture.workspaceUpdate, { skills: ['fixture'], targets: ['claude', 'codex', 'gemini'], keep_local: true, umbrella: false, tags: [], exclude: [] });
      await wait('document.querySelector(".workspace-detail")?.textContent.includes("3 files written")');
      // Detaching a skill is reversible and visually distinct from deleting a project.
      assert.deepEqual(await evaluate(`(() => { const remove = document.querySelector("[data-active-skills] .workspace-card[data-row-skill=fixture] [data-remove-skill=fixture]");
        const style = getComputedStyle(remove);
        return { button: remove.tagName, text: remove.textContent, border: style.borderTopWidth + " " + style.borderTopStyle, filled: style.backgroundColor !== "rgba(0, 0, 0, 0)",
          pending: !!document.querySelector("[data-active-skills] [data-state=new]") }; })()`),
        { button: 'BUTTON', text: 'Detach', border: '1px solid', filled: false, pending: false });
      assert.equal(await evaluate('document.querySelector("[data-remove-skill=fixture]").title'), 'Remove from this project (keeps skill in Library)');
      await click('[data-active-skills] [data-row-skill=fixture] .project-skill-link');
      await wait('!document.querySelector("#reader-screen").hidden && document.querySelector("#reader-screen [data-focus-key=actions]")');
      await textButton('← Projects');
      await wait('!document.querySelector("#projects-screen").hidden');
      // The chosen skill is Global: served from the global folders (no project copy), with a one-click switch to Project-only.
      await wait('document.querySelector(".workspace-skill-flags [data-served-global=fixture]")', 'Served from Global badge missing');
      assert.match(await evaluate('document.querySelector("[data-redundant-summary]").textContent'), /1 skill is served from Global/);
      assert.equal(await evaluate('document.querySelector("[data-keep-local]").checked'), true);
      await evaluate('window.__detailBeforeScope = document.querySelector(".workspace-detail")');
      await click('[data-make-project-only="fixture"]');
      await until(() => fixture.scopeRequests.length === scopesBeforeProjects + 1, 'Project-only switch was not sent');
      // The switch refreshes the library and then re-renders the project: wait for it, or the next click lands on the old view.
      await wait('document.querySelector(".workspace-detail") && document.querySelector(".workspace-detail") !== window.__detailBeforeScope', 'project did not re-render after the scope switch');
      assert.deepEqual(fixture.scopeRequests[scopesBeforeProjects], { scope: 'project', names: ['fixture'] });
      assert.doesNotMatch(await evaluate('document.querySelector("main").textContent'), /github\/instructions/);
      assert.equal(await evaluate('document.querySelector(".directory-options .help-popover").hidden'), true);
      assert.match(await evaluate('document.querySelector(".directory-options .help-popover").textContent'), /umbrella folder once/);
      assert.equal(await evaluate('document.querySelector("#projects-screen .page-heading .actions .btn").hidden'), false);
      // Custom icons and initials appear on the project's skill cards.
      assert.ok(await evaluate('document.querySelector(".workspace-card .skill-glyph")'), 'project skill cards show badges');
      // Umbrella folder mode: one switch, saved with the project, and the detected subfolders are listed.
      await click('[data-umbrella]');
      await click('.workspace-foot .primary');
      await until(() => fixture.workspaceUpdate?.umbrella === true, 'Umbrella mode was not sent');
      await wait('document.querySelectorAll("[data-umbrella-children] .chip").length === 2', 'umbrella children were not listed');
      // A single folder's bar already counts the subfolders, so the list itself carries only their names.
      assert.match(await evaluate('document.querySelector("[data-umbrella-children]").textContent'), /billing.*inventory/);
      assert.doesNotMatch(await evaluate('document.querySelector("[data-umbrella-children]").textContent'), /\d+ subfolders?/);
      // Directories sit at the top, beside Auto-sync tags, folded to one bar; opening it shows the subfolders at once.
      assert.equal(await evaluate('!!(document.querySelector("[data-directories]").compareDocumentPosition(document.querySelector("[data-active-group]")) & Node.DOCUMENT_POSITION_FOLLOWING)'), true,
        'Directories come before the skills list');
      assert.equal(await evaluate('!!document.querySelector(".workspace-head [data-directories] [data-add-directory]")'), true, '+ Add directory is on the bar');
      assert.equal(await evaluate('document.querySelector("[data-directories-toggle]").getAttribute("aria-expanded")'), 'false');
      assert.equal(await evaluate('document.querySelector("[data-directories] .directories-alerts").textContent'), '', 'no stray counts on a healthy bar');
      assert.equal(await evaluate('document.querySelector("[data-directories] .directories-body").hidden'), true, 'the panel starts folded');
      assert.match(await evaluate('document.querySelector("[data-directories-toggle]").textContent'), /Folder\s*Umbrella · 2 subfolders/);
      await click('[data-directories-toggle]');
      await wait('!document.querySelector("[data-directories] .directories-body").hidden && document.querySelector("[data-directories-toggle]").getAttribute("aria-expanded") === "true"');
      assert.equal(await evaluate('document.querySelector("[data-directories] .directories-body details")'), null, 'no second disclosure inside the panel');
      assert.equal(await evaluate('[...document.querySelectorAll("[data-umbrella-children] .chip")].every(chip => chip.checkVisibility())'), true,
        'subfolders show as soon as the panel opens');
      assert.deepEqual(await evaluate('(() => { const s = getComputedStyle(document.querySelector("[data-umbrella-children] .chips")); return [s.maxHeight, s.overflowY]; })()'),
        ['220px', 'auto'], 'a long subfolder list scrolls in its own capped area');
      // Say it once: the header holds the path, file count and Git state; the opened panel repeats none of them.
      const singleBody = await evaluate('document.querySelector("[data-directories] .directories-body").textContent');
      const singlePath = await evaluate('document.querySelector(".workspace-head .path").firstChild.textContent');
      assert.ok(!singleBody.includes(singlePath), 'the panel does not repeat the project path');
      assert.doesNotMatch(singleBody, /files written/);
      assert.match(await evaluate('document.querySelector(".workspace-head [data-project-summary]").textContent'), /files written/);
      assert.match(await evaluate('document.querySelector(".workspace-tab small").textContent'), /umbrella, 2 subfolders/);
      // Add by tag / source lives in the + Add skills dialog: one click selects every managed skill with a tag (or from a source).
      await click('[data-open-add-skills]');
      await wait('document.querySelector("dialog[open] [data-bulk-picker] [data-bulk-select]")', 'Add by tag / source picker missing');
      const bulkOptions = await evaluate('[...document.querySelectorAll("[data-bulk-select] option")].map(o => o.value).filter(Boolean)');
      assert.ok(bulkOptions.includes('tag:three') && bulkOptions.includes('source:personal'), 'tags and sources are offered: ' + bulkOptions);
      assert.ok(!bulkOptions.includes('tag:workflow') && !bulkOptions.includes('tag:skilldial'), 'catalog and system skills are never matched');
      assert.match(await evaluate('[...document.querySelectorAll("[data-bulk-select] option")].find(o => o.value === "tag:three").textContent'), /#three · 3 skills/);
      assert.equal(await evaluate('document.querySelector("[data-bulk-add]").disabled'), true, 'nothing to add before a choice');
      const chooseBulk = value => evaluate(`(() => { const s = document.querySelector("[data-bulk-select]"); s.value = ${JSON.stringify(value)}; s.dispatchEvent(new Event("change")); })()`);
      await chooseBulk('tag:three');
      await click('[data-bulk-add]');
      assert.match(await evaluate('document.querySelector("[data-bulk-status]").textContent'), /Added 2 skills \(#three\)/);
      assert.equal(await evaluate('document.querySelector("[data-bulk-add]").disabled'), true, 'every #three skill is now chosen');
      const activeKeys = () => evaluate('[...document.querySelectorAll("[data-active-skills] .workspace-card:not(.is-leaving) [data-remove-skill]")].map(b => b.dataset.removeSkill).sort()');
      assert.deepEqual(await activeKeys(), ['conflicted', 'fixture', 'mirrored']);
      await click('[data-add-done]');
      await wait('!document.querySelector("dialog[open]")');
      // Active skills: search and tag filter right above the cards, two columns on a wide window.
      await size(1280, 900, 1);
      await wait('innerWidth === 1280');
      assert.equal(await evaluate('getComputedStyle(document.querySelector("[data-active-skills]")).gridTemplateColumns.split(" ").length'), 2);
      const activeSearch = text => evaluate(`(() => { const box = document.querySelector("[data-active-search]"); box.value = ${JSON.stringify(text)}; box.dispatchEvent(new Event("input")); })()`);
      await activeSearch('mirror');
      assert.deepEqual(await evaluate('[...document.querySelectorAll("[data-active-skills] .workspace-card")].map(c => c.dataset.rowSkill)'), ['mirrored']);
      await activeSearch('zzz-nothing');
      assert.match(await evaluate('document.querySelector("[data-active-skills]").textContent'), /No active skill matches this search/);
      await activeSearch('');
      const tagOptions = await evaluate('[...document.querySelectorAll("[data-active-tag] option")].map(o => o.value)');
      assert.ok(tagOptions.includes('two'), 'tag filter lists the active skills\' tags: ' + tagOptions);
      await evaluate('(() => { const s = document.querySelector("[data-active-tag]"); s.value = "two"; s.dispatchEvent(new Event("change")); })()');
      const tagged = await evaluate('[...document.querySelectorAll("[data-active-skills] .workspace-card")].map(c => c.dataset.rowSkill).sort()');
      assert.ok(tagged.length >= 1 && tagged.length < 3, 'tag filter narrows the cards: ' + tagged);
      await evaluate('(() => { const s = document.querySelector("[data-active-tag]"); s.value = ""; s.dispatchEvent(new Event("change")); })()');
      // Remove marks the card as leaving with a Keep undo, until Save & sync.
      await click('[data-remove-skill="fixture"]');
      await wait('document.querySelector(".workspace-card.is-leaving[data-row-skill=fixture] [data-keep-skill=fixture]")', 'Remove did not mark the card');
      await click('[data-keep-skill="fixture"]');
      await wait('document.querySelector("[data-remove-skill=fixture]")');
      // An added skill that was never saved simply leaves again.
      await click('[data-remove-skill="mirrored"]');
      await wait('!document.querySelector("[data-active-skills] [data-row-skill=mirrored]")', 'an unsaved skill stayed after Remove');
      await click('[data-open-add-skills]');
      await wait('document.querySelector("dialog[open] [data-add-skill=mirrored]")');
      await click('[data-add-skill="mirrored"]');
      await click('[data-add-done]');
      await wait('!document.querySelector("dialog[open]")');
      await size(480, 600, 1.5);
      await wait('innerWidth === 480');
      await click('[data-open-add-skills]');
      await wait('document.querySelector("dialog[open] [data-bulk-select]")');
      await chooseBulk('tag:two');
      await click('[data-bulk-remove]');
      assert.match(await evaluate('document.querySelector("[data-bulk-status]").textContent'), /Removed 2 skills \(#two\)/);
      await click('[data-add-save]');
      await until(() => fixture.workspaceUpdate?.skills?.join() === 'conflicted', 'Tag selection was not saved: ' + JSON.stringify(fixture.workspaceUpdate));

      // Auto-sync tags: subscribe to #three from + Add skills; its skills arrive "via #three", next to the hand-picked one.
      await size(1280, 900, 1);
      await wait('innerWidth === 1280');
      assert.match(await evaluate('document.querySelector("[data-projects-subtitle]").textContent'), /subscribe to tags so new ones arrive automatically/);
      await wait('document.querySelector(".workspace-foot .primary")?.disabled && document.querySelector("[data-autosync]")', 'the project did not settle after saving');
      assert.match(await evaluate('document.querySelector("[data-autosync]").textContent'), /Auto-sync tags[\s\S]*No tags yet/);
      await click('[data-open-add-skills]');
      await wait('document.querySelector("dialog[open] [data-bulk-follow]")');
      await chooseBulk('tag:three');
      assert.match(await evaluate('document.querySelector("[data-bulk-add]").textContent'), /Add current \d+ once/);
      assert.match(await evaluate('document.querySelector("[data-bulk-help]").textContent'), /skills that get the tag later arrive too/);
      await click('[data-bulk-follow]');
      assert.match(await evaluate('document.querySelector("[data-bulk-status]").textContent'), /Following #three/);
      assert.equal(await evaluate('document.querySelector("[data-bulk-follow]").textContent'), 'Unsubscribe');
      await click('[data-add-save]');
      await until(() => fixture.workspaceUpdate?.tags?.join() === 'three', 'the followed tag was not saved: ' + JSON.stringify(fixture.workspaceUpdate));
      assert.deepEqual(fixture.workspaceUpdate.skills, ['conflicted']);
      await wait('document.querySelector("[data-autosync] [data-followed-tag=three]") && document.querySelector("[data-row-skill=mirrored] [data-via-tag=three]")', 'auto-sync chip or via badge missing');
      assert.ok(await evaluate('!document.querySelector("[data-row-skill=conflicted] [data-manual=conflicted]")'), 'direct additions have no redundant provenance badge');
      // The project list refreshes after the detail, so wait for its summary instead of reading it once.
      await wait('/#three/.test(document.querySelector(".workspace-tab.active, .workspace-tab[aria-current=true], .workspace-tab")?.textContent ?? "")',
        'the project tab does not show #three');
      // Removing a tag-delivered skill asks: stop syncing the tag, or exclude only this skill.
      await click('[data-remove-skill="mirrored"]');
      await wait('document.querySelector("dialog[open][data-remove-tagged-dialog] [data-unfollow-tag=three]")', 'the remove-tagged choice did not open');
      assert.match(await evaluate('document.querySelector("[data-unfollow-tag=three]").textContent'), /Stop syncing #three \(removes \d+ skills?\)/);
      await click('[data-exclude-skill="mirrored"]');
      await wait('document.querySelector(".workspace-card.is-leaving[data-row-skill=mirrored]")?.textContent.includes("Excluded")');
      await click('.workspace-foot .primary');
      await until(() => fixture.workspaceUpdate?.exclude?.join() === 'mirrored', 'the exclusion was not saved: ' + JSON.stringify(fixture.workspaceUpdate));
      await wait('document.querySelector("[data-excluded] [data-restore-skill=mirrored]")', 'excluded skills are listed with Restore');

      // Folder missing: Relocate folder… checks the new place, then keeps the project's skills and tags.
      Object.assign(fixture.workspaces[0], { exists: false, folder_state: 'missing' });
      await click('[data-route="library"]');
      await click('[data-route="projects"]');
      await wait('document.querySelector("[data-folder-missing=missing] [data-relocate]")', 'Folder missing notice did not appear');
      assert.match(await evaluate('document.querySelector(".workspace-tab small").textContent'), /folder missing/);
      assert.match(await evaluate('document.querySelector("[data-directories-alert=missing]")?.textContent ?? ""'), /Folder missing/, 'the folded bar shows the alert');
      await click('[data-relocate]');
      await wait('document.querySelector("dialog[open][data-relocate-dialog] [data-relocate-path]")');
      assert.equal(await evaluate('document.querySelector("[data-relocate-apply]").disabled'), true, 'Relocate waits for a check');
      await evaluate('(() => { const box = document.querySelector("[data-relocate-path]"); box.value = "D:/code/demo-app"; box.dispatchEvent(new Event("input")); })()');
      await click('[data-relocate-check]');
      await wait('/3 of 4 SkillDial files found here \\(1 edited/.test(document.querySelector("[data-relocate-report]").textContent)', 'relocate preview missing');
      await click('[data-relocate-apply]');
      await until(() => fixture.relocated?.path === 'D:/code/demo-app', 'relocate was not sent');
      await wait('document.querySelector("[data-moved-from]") && !document.querySelector("[data-folder-missing]")', 'the move note did not replace the missing notice');
      await click('[data-dismiss-move]');
      await wait('!document.querySelector("[data-moved-from]")', 'Dismiss did not hide the move note');

      // + Add directory: a second folder of the same project, listed under it (never as its own project) with its own umbrella switch.
      const addDirectory = async path => {
        await click('[data-add-directory]');
        await wait('document.querySelector("dialog[open][data-add-directory-dialog] [data-add-directory-path]")', 'the Add directory dialog did not open');
        await evaluate(`(() => { const box = document.querySelector("[data-add-directory-path]"); box.value = ${JSON.stringify(path)}; box.dispatchEvent(new Event("input")); })()`);
        await click('[data-add-directory-umbrella]');
        await click('[data-add-directory-apply]');
        await wait('document.querySelectorAll("[data-directories] [data-directory]").length === 2', 'the linked directory was not listed');
      };
      await addDirectory('D:/Projects/Portals');
      assert.deepEqual(fixture.directoryAdded, { path: 'D:/Projects/Portals', follows: 'ws1', umbrella: true });
      assert.equal(await evaluate('document.querySelectorAll(".workspace-tab").length'), 1, 'a linked directory is not a project of its own');
      assert.match(await evaluate('document.querySelector(".workspace-tab small").textContent'), /2 directories/);
      // The bar names and counts the directories, so the header shows only files and sync time.
      const multiSummary = await evaluate('document.querySelector(".workspace-head [data-project-summary]").textContent');
      assert.match(multiSummary, /files written/);
      assert.doesNotMatch(multiSummary, /directories/);
      assert.match(await evaluate('document.querySelector("[data-directories-toggle]").textContent'), /Directories \(2\)\s*demo-app, Portals/);
      assert.equal(await evaluate('document.querySelector("[data-directory=ws2] [data-umbrella-for=ws2]").checked'), true);
      assert.match(await evaluate('document.querySelector("[data-directory=ws2] [data-umbrella-children]").textContent'), /1 subfolder gets the skills.*inventory/);
      assert.equal(await evaluate('document.querySelector("[data-directories] .directories-body details:not(.directory-menu)")'), null, 'subfolders are never behind a second toggle');
      // Remove project names every directory; Cancel keeps everything.
      await click('[data-remove-project]');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("all 2 of its directories")', 'Remove project did not warn about every directory');
      assert.match(await evaluate('[...document.querySelectorAll("dialog[open] button")].at(-1).textContent'), /Remove project and 2 directories/);
      await textButton('Cancel');
      await wait('!document.querySelector("dialog[open]")');
      // Detach sits in a small menu, not on the row.
      assert.equal(await evaluate('document.querySelector("[data-detach-directory=ws2]").checkVisibility()'), false, 'Detach is hidden until the menu opens');
      // Remove directory removes only that folder (directory=true) and says the other directory keeps the skills.
      await click('[data-remove-directory=ws2]');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("1 other directory keeps the skills")', 'Remove directory did not explain its scope');
      await evaluate('[...document.querySelectorAll("dialog[open] button")].at(-1).click()');
      await until(() => fixture.removedDirectory === 'true', 'Remove directory was not sent for one folder');
      await wait('document.querySelectorAll("[data-directories] [data-directory]").length === 1 && document.querySelector("[data-directories-toggle] strong").textContent === "Folder"');
      await addDirectory('D:/Projects/Portals');
      await click('[data-directory-menu=ws2]');
      await wait('document.querySelector("[data-detach-directory=ws2]").checkVisibility()', 'the directory menu did not open');
      await click('[data-detach-directory=ws2]');
      await wait('document.querySelector("dialog[open]")?.textContent.includes("becomes its own project")');
      await evaluate('[...document.querySelectorAll("dialog[open] button")].find(button => button.textContent === "Detach").click()');
      await until(() => fixture.detached === 'ws2', 'Detach was not sent');
      await wait('document.querySelectorAll(".workspace-tab").length === 2', 'the detached folder did not become its own project');
      fixture.workspaces = fixture.workspaces.filter(item => item.id !== 'ws2');

      // Relative times are English whatever the system locale is.
      await send('Emulation.setLocaleOverride', { locale: 'de-DE' });
      assert.equal(await evaluate('import("/js/ui.js").then(ui => ui.relativeTime(new Date(Date.now() - 2 * 3600e3).toISOString()))'), '2 hours ago');
      assert.equal(await evaluate('import("/js/ui.js").then(ui => ui.relativeTime(new Date(Date.now() - 3 * 86400e3).toISOString()))'), '3 days ago');
      await send('Emulation.setLocaleOverride', {});
      // Project-only and Off skills are not "pending": they are never synced globally.
      assert.equal(await evaluate('import("/js/state.js").then(state => state.deployment({ scope: "project", targets: {}, destinations: [] }, ["codex"]).label)'),
        'Project-only \u00b7 not synced globally');
      // SkillDial's own protocol skill sits in My Skills with a Built-in badge and its token cost.
      assert.deepEqual(await evaluate(`import("/js/state.js").then(state => [
        state.inCollection({ name: "00-skilldial-bootstrap", source_category: "system" }, "user", { synced: [] }),
        state.inCollection({ name: "other-system", source_category: "system" }, "user", { synced: [] })])`), [true, false]);
      assert.deepEqual(await evaluate(`import("/js/components/skillList.js").then(list => list.builtInBadge({ name: "00-skilldial-bootstrap", source_category: "system", always_loaded_tokens: 120, provider_tokens: { claude: 120, gemini: 123, codex: 40 } })
        .filter(Boolean).map(node => node.textContent))`), ['Built-in', 'Codex ~40Gemini ~123Claude ~120']);
      // skills.sh commands and links.
      assert.deepEqual(await evaluate('import("/js/skillsCli.js").then(cli => ["npx skills add vercel-labs/agent-skills --skill frontend-design", "pnpm dlx skills add a/b@pdf", "https://skills.sh/acme/kit/lint", "npx skills add acme/kit", "react hooks", "owner/repo"].map(cli.parseSkillsCommand))'),
        [{ repo: 'vercel-labs/agent-skills', skill: 'frontend-design' }, { repo: 'a/b', skill: 'pdf' }, { repo: 'acme/kit', skill: 'lint' }, { repo: 'acme/kit', skill: null }, null, null]);
      assert.deepEqual(await evaluate('import("/js/skillsCli.js").then(cli => [cli.skillsAddCommand("acme/kit", "lint"), cli.skillsAddCommand("local/catalog", "x"), cli.skillFolderName("skills/lint/SKILL.md")])'),
        ['npx skills add acme/kit --skill lint', null, 'lint']);

      // Skill pack import: the review lists conflicts and scripts before anything is applied.
      await click('[data-route="explore"]');
      await wait('document.querySelector("#explore-screen .result-button")');
      await evaluate(`(async () => {
        const { reviewPack } = await import('/js/components/skillPacks.js');
        const file = new File([new Uint8Array([80, 75, 3, 4])], 'team.skillpack.zip', { type: 'application/zip' });
        await reviewPack(file, { refresh: async () => {}, read: () => {} });
      })()`);
      await wait('document.querySelector("dialog[open] .pack-skill")');
      assert.equal(fixture.packUpload.file_name, 'team.skillpack.zip');
      assert.match(await evaluate('document.querySelector("dialog[open] .pack-skill").textContent'), /Name in use: fixture[\s\S]*with warnings/);
      assert.equal(await evaluate('document.querySelector("dialog[open] .pack-rename input").value'), 'fixture-2');
      await evaluate('[...document.querySelectorAll("dialog[open] button")].find(b => b.textContent === "Import selected skills").click()');
      await until(() => fixture.packApply, 'Pack import was not applied');
      assert.deepEqual(fixture.packApply, { choices: [{ name: 'fixture', action: 'import', new_name: 'fixture-2' }], keep_sync_settings: false });
      await wait('!document.querySelector("dialog[open]")');
      await click('[data-route="settings"]');
      await textButton('Diagnostics');

      await delay(250);
      await size(1280, 820, 1.25);
      await verifyContrast(evaluate);
      await click('#quick-theme');
      await wait('document.documentElement.dataset.theme === "dark"');
      await verifyContrast(evaluate);
      const baseline = fixture.reads;
      for (let id = 1; id <= 8; id++) fixture.events.write('id: ' + id + '\nevent: activity\ndata: {}\n\n');
      await until(() => fixture.reads > baseline, 'Activity did not refresh the snapshot');
      await delay(250);
      assert.equal(fixture.reads, baseline + 1);
      await assertNoSerializedElements();

      // Every AI tool SkillDial writes to: the header and each row show all three logos and need no "+N" overflow.
      fixture.manyProviders = true;
      await click('[data-route="library"]');
      fixture.events.write('id: 9\nevent: activity\ndata: {}\n\n');
      await wait('document.querySelector("[data-control=row-everywhere]")', 'the every-provider skill did not appear');
      for (const width of [460, 768, 1440]) {
        await size(width, 800, 1);
        await wait('innerWidth === ' + width);
        const overflow = await evaluate(`(() => {
          const pill = document.querySelector('#provider-overview');
          const status = document.querySelector('.library-primary:has([data-control=row-everywhere]) + div');
          return { headerIcons: pill.querySelectorAll('.provider-overview-icons svg').length, headerMore: pill.querySelector('.provider-overview-more')?.textContent ?? null,
            count: pill.querySelector('.provider-overview-count').textContent, rowIcons: status.querySelectorAll('[data-synced-provider]').length,
            rowMore: status.querySelector('.overflow-more-button')?.textContent ?? null, pillInside: pill.getBoundingClientRect().right <= innerWidth,
            noPageOverflow: document.documentElement.scrollWidth <= innerWidth };
        })()`);
        assert.deepEqual(overflow, { headerIcons: 3, headerMore: null, count: '3 tools', rowIcons: 3, rowMore: null, pillInside: true, noPageOverflow: true }, 'overflow at ' + width);
        await evaluate('document.activeElement.blur()');
      }
      assert.match(await evaluate('document.querySelector("#provider-overview").title'), /3 AI Providers Connected: .*Claude/);

      // An adopted skill shows the tool it came from (original copy, left untouched) next to the tools SkillDial synced it to.
      const adoptedRow = await evaluate(`(() => {
        const status = document.querySelector('.library-primary:has([data-control=row-adopted]) + div');
        return { icons: [...status.querySelectorAll('[data-synced-provider]')].map(e => e.dataset.syncedProvider),
          original: [...status.querySelectorAll('[data-original-provider]')].map(e => e.title), pending: status.querySelector('.result-status')?.textContent ?? null };
      })()`);
      assert.deepEqual(adoptedRow, { icons: ['codex', 'gemini', 'claude'], original: ['Claude — original copy (kept untouched by SkillDial)'], pending: null });

      // The review pane never selects a local edit or script by default. Clearing the safe group is reversible.
      await evaluate(`import('/js/components/skillInsights.js').then(({reviewUpdates}) => {
        const updates = new Map(['docs', 'script', 'edited'].map((name, i) => [name, {
          name, title: name, repo: 'fixture/repo', safe: i === 0,
          review_reasons: [[], ['Scripts'], ['Local edits']][i], local_revision: 1, latest_revision: 'a'.repeat(40)
        }]));
        reviewUpdates({ updates });
      })`);
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".update-choice input")].map(box => box.checked)'), [true, false, false]);
      await click('.updates-dialog .update-group button');
      assert.equal(await evaluate('document.querySelector("[data-update-selected]").disabled'), true);
      await click('.updates-dialog .update-group button');
      assert.deepEqual(await evaluate('[...document.querySelectorAll(".update-choice input")].map(box => box.checked)'), [true, false, false]);
      await key('Escape');
      await wait('!document.querySelector("dialog[open]")');

      // Inspect-only first launch: the sheet shows the budget, findings and the sync preview; nothing is written until Enable sync.
      fixture.manyProviders = false;
      fixture.mode = 'inspect';
      await size(1280, 820, 1);
      await evaluate('location.reload()');
      await wait('document.querySelector("dialog.inspect-sheet[open] .inspect-steps")', 'the inspect sheet did not open');
      const sheet = await evaluate('document.querySelector("dialog.inspect-sheet").textContent');
      assert.match(sheet, /Inspect-only: nothing has been written/);
      assert.match(sheet, /2\.6k tokens/);
      assert.match(sheet, /Listed twice in Codex/);
      assert.match(sheet, /Write 3 missing copies/);
      assert.equal(await evaluate('document.querySelector("dialog.inspect-sheet .budget-fill").style.width'), '65%');
      await verifyContrast(evaluate);
      await textButton('Keep exploring read-only');
      await wait('!document.querySelector("dialog.inspect-sheet")');
      assert.equal(await evaluate('document.documentElement.dataset.mode'), 'inspect');
      assert.equal(await evaluate('document.querySelector("#mode-badge").hidden || document.querySelector("#inspect-banner").hidden'), false);
      assert.ok(await evaluate('document.querySelector("#library-results .result-button") !== null'), 'the library stays browsable read-only');
      assert.ok(await evaluate('document.documentElement.scrollWidth <= innerWidth'));
      // A change is refused by the daemon and the app offers to enable sync instead of a bare error.
      await evaluate('import("/js/api.js").then(module => module.api.createTag("blocked")).catch(() => {})');
      await wait('document.querySelector("dialog.inspect-prompt[open]")', 'the enable-sync prompt did not open');
      await evaluate('[...document.querySelectorAll("dialog.inspect-prompt button")].find(b => b.textContent.includes("Enable sync")).click()');
      await until(() => fixture.enabled, 'Enable sync was not requested');
      await wait('document.documentElement.dataset.mode === "active" && document.querySelector("#inspect-banner").hidden && document.querySelector("#mode-badge").hidden');
      await assertNoSerializedElements();
    } finally {
      fixture.releaseSlow();
      page?.socket.close();
      await stopBrowser();
      fixture.events?.end();
      server.closeAllConnections();
      server.close();
    }
  });
