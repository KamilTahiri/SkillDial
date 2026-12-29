import { api } from '../api.js';
import { PROVIDERS, PROVIDER_ORDER } from '../state.js';
import { icon } from '../icons.js';
import { h, button, field, modal, busy, notify, errorText } from '../ui.js';

/**
 * Library health: the always-loaded token meter, scope (Global / Project-only / Off) with bulk actions,
 * the library-wide Skill Doctor and the trigger tester.
 */
export const SCOPES = { global: 'Global', project: 'Project-only', off: 'Off' };
const SCOPE_HELP = {
  global: 'Synced to every AI tool’s global folder. Its description is in every chat.',
  project: 'Only written into projects that choose it. Costs nothing in other chats.',
  off: 'Not delivered anywhere.'
};
const formatTokens = tokens => tokens >= 1000 ? (tokens / 1000).toFixed(1) + 'k' : String(tokens);

export function scopeBadge(skill) {
  if (skill.is_catalog_only || !skill.scope || skill.scope === 'global') return null;
  return h('span', { class: 'scope-badge', 'data-scope': skill.scope, title: SCOPE_HELP[skill.scope] }, SCOPES[skill.scope]);
}

function peak(budget) {
  const values = budget.provider_tokens;
  return values ? Math.max(...PROVIDER_ORDER.map(id => values[id])) : budget.tokens;
}

/** Changes scope for names, a tag or a source, then refreshes the app and reports the new budget. */
export async function applyScope(app, selection, scope) {
  const result = await api.setScope({ scope, ...selection });
  const changed = result.result?.changed ?? [];
  const skipped = result.result?.skipped ?? [];
  notify(changed.length
    ? 'Set ' + changed.length + (changed.length === 1 ? ' skill' : ' skills') + ' to ' + SCOPES[scope] + '. Highest provider estimate: ~' + formatTokens(peak(result.budget)) + ' tokens per chat.'
    : 'Nothing to change' + (skipped.length ? ': ' + skipped.map(item => item.name + ' (' + item.reason + ')').join(', ') : '.'),
  { tone: changed.length ? 'success' : 'info' });
  await app.refresh();
  app.refreshBudget?.();
  return result;
}

export function createBudgetMeter(app) {
  const label = h('span', { class: 'ctx-label' }, 'Always-loaded: …');
  const bar = h('span', { class: 'ctx-bar', 'aria-hidden': 'true' }, h('span', { class: 'ctx-fill' }));
  const meter = button([label, bar], () => showBudget(app), 'ctx-meter', {
    id: 'context-budget-meter', 'data-state': 'loading', title: 'Global skill estimates. Click for costs by provider.'
  });
  let last;
  async function refresh() {
    try {
      last = await api.contextBudget();
      meter.dataset.state = last.state;
      label.textContent = 'Highest provider: ~' + formatTokens(peak(last)) + ' tokens';
      bar.firstChild.style.width = Math.min(100, Math.round(peak(last) / last.limit_tokens * 100)) + '%';
      meter.setAttribute('aria-label', label.textContent + '. ' + last.message);
    } catch {
      meter.dataset.state = 'error';
      label.textContent = 'Always-loaded: unavailable';
    }
  }
  app.refreshBudget = refresh;
  refresh();
  return { element: meter, refresh, get last() { return last; } };
}

export function providerBreakdown(costs) {
  if (!costs) return null;
  return h('div', { class: 'provider-costs' },
    PROVIDER_ORDER.map(id => h('span', {}, PROVIDERS[id] + ' ', h('strong', {}, costs[id] ? '~' + costs[id] : '0'))));
}

function providerGauge(data, id) {
  const count = data.provider_tokens[id];
  const limit = data.limit_tokens;
  const safe = data.safe_tokens;
  const tone = count > limit ? 'over' : count >= safe ? 'near' : 'ok';
  const label = PROVIDERS[id];
  return h('div', { class: 'provider-gauge', 'data-tone': tone },
    h('div', { class: 'spread' }, h('strong', {}, icon(id), label),
      h('strong', {}, '~' + count.toLocaleString('en-US') + ' tokens')),
    h('div', { class: 'gauge-track', role: 'meter', 'aria-label': label + ' global tokens',
      'aria-valuemin': 0, 'aria-valuemax': Math.max(limit, count), 'aria-valuenow': count,
      'aria-valuetext': count + ' tokens, recommended limit ' + limit },
      h('span', { style: 'width:' + Math.min(100, count / limit * 100) + '%' })));
}

export async function showBudget(app) {
  const body = h('div', { class: 'stack' }, h('p', { role: 'status' }, 'Measuring…'));
  const dialog = modal('Always-loaded context budget', body);
  dialog.classList.add('wide-dialog');
  try {
    const data = await api.contextBudget();
    if (!dialog.open) return;
    const summary = h('div', { class: 'budget-summary', style: '--safe:' + data.safe_tokens / data.limit_tokens * 100 + '%' },
      h('div', { class: 'spread' }, h('h3', {}, 'Global tokens per chat'),
        h('small', { class: 'muted' }, data.global_skills + ' global skills')),
      PROVIDER_ORDER.map(id => providerGauge(data, id)),
      h('div', { class: 'gauge-scale' }, '0', h('span', {}, formatTokens(data.safe_tokens) + ' comfortable'),
        h('span', {}, formatTokens(data.limit_tokens) + ' limit')),
      h('small', { class: 'muted' }, 'Above the limit, tools may shorten or drop descriptions. Estimates exclude project skills and instruction bodies.'));
    const largest = data.packs.filter(pack => pack.kind !== 'system').flatMap(pack => pack.skills)
      .filter(skill => skill.scope === 'global' && peak(skill) > 0)
      .sort((a, b) => peak(b) - peak(a)).slice(0, 5);
    const list = h('ol', { class: 'budget-skills' }, largest.map(skill => h('li', {},
      h('div', {}, h('strong', {}, skill.title || skill.name), providerBreakdown(skill.provider_tokens)),
      button([icon('edit'), 'Edit'], event => busy(event.currentTarget, async () => {
        const detail = await api.detail(skill.name);
        if (!dialog.open) return;
        dialog.close();
        app.edit(detail);
      }), 'small', { 'aria-label': 'Edit ' + skill.name }))));
    body.replaceChildren(summary, h('h3', {}, 'Largest global descriptions'),
      largest.length ? list : h('p', { class: 'muted' }, 'No editable global descriptions.'),
      h('small', { class: 'muted' }, 'Ranked by highest provider estimate. Shorten a description in the editor to reduce its cost.'));
  } catch (error) { body.replaceChildren(errorText(error.message)); }
}

export async function showLibraryAudit(app) {
  const body = h('div', { class: 'stack' }, h('p', { role: 'status' }, 'Checking every skill…'));
  const dialog = modal('Library audit', body);
  dialog.classList.add('wide-dialog');
  try {
    const report = await api.libraryDoctor();
    const open = name => { dialog.close(); app.read(name); };
    const skillLink = name => button(name, () => open(name), 'link-button small');
    body.replaceChildren(
      h('div', { class: 'audit-score', 'data-state': report.score >= 85 ? 'ok' : report.score >= 65 ? 'warning' : 'over' },
        h('strong', {}, report.score + '/100'),
        h('span', {}, report.skills_checked + ' skills · ' + report.errors + ' errors · ' + report.warnings + ' warnings · ~' +
          formatTokens(peak(report.budget)) + ' tokens at the highest provider'),
        report.budget.state !== 'ok' && button('Fix the budget…', () => { dialog.close(); showBudget(app); }, 'small')),
      h('h3', {}, 'Trigger collisions'),
      report.collisions.length
        ? h('ul', { class: 'audit-list' }, report.collisions.map(cluster => h('li', {},
          h('div', { class: 'chips' }, cluster.skills.map(skillLink)),
          h('small', { class: 'muted' }, 'Shared triggers: ' + (cluster.shared_terms.join(', ') || '—') + (cluster.all_global ? '' : ' · some are not global')))))
        : h('p', { class: 'muted' }, 'No skills compete for the same requests.'),
      h('h3', {}, 'Missing companion skills'),
      report.missing_references.length
        ? h('ul', { class: 'audit-list' }, report.missing_references.map(item => h('li', {}, skillLink(item.skill),
          h('small', { class: 'muted' }, ' refers to ' + item.missing.join(', ')))))
        : h('p', { class: 'muted' }, 'Every referenced skill is installed.'),
      h('h3', {}, 'Skills with findings'),
      h('ul', { class: 'audit-list' }, report.skills.filter(skill => skill.findings.length).map(skill => h('li', {},
        h('div', { class: 'spread' }, skillLink(skill.name), h('span', { class: 'audit-skill-score' }, skill.score)),
        h('ul', {}, skill.findings.map(finding => h('li', { class: 'finding', 'data-severity': finding.severity }, finding.message)))))));
  } catch (error) {
    body.replaceChildren(errorText(error.message));
  }
}

export function showTriggerTester(app, initial = '') {
  const prompt = h('input', { class: 'input', type: 'search', value: initial, placeholder: 'Add an HTTP endpoint', 'aria-label': 'Sample prompt', autofocus: true });
  const projects = h('input', { type: 'checkbox' });
  const results = h('div', { class: 'stack', role: 'status', 'aria-live': 'polite' });
  let timer;
  let request = 0;
  async function run() {
    const text = prompt.value.trim();
    if (!text) { results.replaceChildren(h('p', { class: 'muted' }, 'Type a request to see which skills would load.')); return; }
    const id = ++request;
    try {
      const result = await api.triggerTest(text, projects.checked);
      if (id !== request) return;
      results.replaceChildren(h('p', { class: result.collision ? 'trigger-summary warning' : 'trigger-summary' }, result.summary),
        h('ol', { class: 'trigger-results' }, result.candidates.map(candidate => h('li', { 'data-verdict': candidate.verdict },
          h('div', { class: 'spread' },
            button(candidate.title, () => { dialog.close(); app.read(candidate.name); }, 'link-button'),
            h('span', { class: 'trigger-verdict' }, candidate.verdict + ' · ' + Math.round(candidate.relative * 100) + '%')),
          h('span', { class: 'trigger-bar', 'aria-hidden': 'true' }, h('span', { style: 'width:' + Math.round(candidate.relative * 100) + '%' })),
          h('small', { class: 'muted' }, candidate.name + (candidate.scope !== 'global' ? ' · ' + SCOPES[candidate.scope] : '') +
            ' · matched: ' + candidate.matched_terms.join(', '))))));
    } catch (error) {
      if (id === request) results.replaceChildren(errorText(error.message));
    }
  }
  const schedule = () => { clearTimeout(timer); timer = setTimeout(run, 180); };
  prompt.addEventListener('input', schedule);
  projects.addEventListener('change', run);
  const dialog = modal('Trigger tester', [
    field('Sample prompt', prompt, 'Ranks skills by how well their name, description and “when to use” match. Ties mean the agent may pick any of them.'),
    h('label', { class: 'checkbox-row' }, projects, ' Include Project-only skills (as inside a project that uses them)'),
    results]);
  dialog.classList.add('wide-dialog');
  run();
  return dialog;
}
