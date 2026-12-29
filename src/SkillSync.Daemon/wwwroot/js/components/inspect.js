import { byProvider } from '../state.js';
import { api } from '../api.js';
import { icon } from '../icons.js';
import { h, button, closeButton, busy, notify, errorText, dismissible } from '../ui.js';

const KIND = {
  differs: { label: 'Different text', tone: 'warn' },
  'codex-twice': { label: 'Listed twice in Codex', tone: 'warn' },
  'codex-legacy': { label: 'Old Codex folder', tone: 'muted' },
  unreadable: { label: 'Unreadable', tone: 'warn' },
  shared: { label: 'Already in several tools', tone: 'muted' }
};

const formatTokens = tokens => tokens >= 1000 ? (tokens / 1000).toFixed(1) + 'k' : String(tokens);

/** The always-loaded token cost of the skills found, against the comfortable and the hard limit. */
function budgetMeter(budget) {
  const ratio = budget.limit_tokens ? Math.min(budget.tokens / budget.limit_tokens, 1) : 0;
  const tone = budget.state === 'over' ? 'danger' : budget.state === 'warning' ? 'warning' : 'ok';
  return h('div', { class: 'inspect-budget', 'data-tone': tone },
    h('div', { class: 'inspect-budget-head' },
      h('strong', {}, formatTokens(budget.tokens) + ' tokens'),
      h('span', { class: 'muted' }, 'loaded into every conversation by ' + budget.global_skills + (budget.global_skills === 1 ? ' skill' : ' skills'))),
    h('span', { class: 'budget-track', role: 'meter', 'aria-valuemin': '0', 'aria-valuemax': String(budget.limit_tokens),
      'aria-valuenow': String(budget.tokens), 'aria-label': 'Always-loaded skill tokens' },
      h('span', { class: 'budget-fill', style: 'width:' + Math.round(ratio * 100) + '%' })),
    h('p', { class: 'muted small' }, budget.message));
}

/**
 * First launch on a PC without a SkillDial library: what SkillDial found in the AI tool folders, what it would cost in
 * context, what is duplicated, and exactly what Enable sync will do. Nothing has been written yet.
 */
export async function showInspection(app, { onEnabled } = {}) {
  document.querySelector('dialog.inspect-sheet')?.close();
  const dialog = h('dialog', { class: 'onboarding inspect-sheet', 'aria-modal': 'true', 'aria-labelledby': 'inspect-title' });
  const body = h('div', { class: 'onboarding-body' }, h('p', { role: 'status' }, 'Reading your AI tool folders…'));
  const feedback = h('div', { role: 'status' });
  const stay = button('Keep exploring read-only', () => dialog.close(), 'quiet');
  const enable = button([icon('sync'), 'Enable sync'], () => busy(enable, async () => {
    await enableSync(app);
    dialog.close();
    onEnabled?.();
  }, error => feedback.replaceChildren(errorText(error.message))), 'primary');
  dialog.append(
    h('header', { class: 'onboarding-head' },
      h('img', { class: 'brand-logo', src: '/img/skilldial-logo.svg', alt: '', width: 28, height: 28 }),
      h('h2', { id: 'inspect-title', tabindex: '-1' }, 'Inspect-only: nothing has been written'),
      h('span', { class: 'mode-badge' }, icon('info'), 'Read-only'), closeButton()),
    body, h('footer', { class: 'onboarding-foot' }, feedback, stay, enable));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dismissible(dialog));
  dialog.showModal();
  dialog.querySelector('h2').focus({ preventScroll: true });

  try {
    const { mode, inspection } = await api.syncMode();
    if (mode !== 'inspect' || !inspection) { dialog.close(); return; }
    body.replaceChildren(...render(inspection));
  } catch (error) {
    body.replaceChildren(errorText(error.message));
  }
  return dialog;
}

function render(report) {
  const preview = report.enable_sync;
  const tools = byProvider(report.tools).filter(tool => tool.installed || tool.skills_found);
  const findings = report.findings.filter(item => item.kind !== 'shared');
  const shared = report.findings.length - findings.length;
  return [
    h('p', { class: 'muted' }, 'SkillDial looked at the skill folders of your AI tools and changed nothing. ' +
      'Explore the library read-only for as long as you like; turn on sync when you are ready.'),
    h('h3', {}, 'Always-loaded context'),
    budgetMeter(report.budget),
    h('h3', {}, 'Found on this PC'),
    tools.length
      ? h('ul', { class: 'onboarding-tools' }, tools.map(tool => h('li', {},
        h('span', { class: 'provider-mark', 'data-provider': tool.provider }, icon(tool.provider)),
        h('strong', {}, tool.display_name),
        h('span', { class: 'muted' }, tool.skills_found + (tool.skills_found === 1 ? ' skill' : ' skills')))))
      : h('p', { class: 'muted' }, 'No AI tool folders were found yet. Install Claude, Codex or Gemini and SkillDial picks them up.'),
    h('h3', {}, findings.length ? 'Worth a look before syncing' : 'Duplicates and conflicts'),
    findings.length
      ? h('ul', { class: 'inspect-findings' }, findings.slice(0, 12).map(item => h('li', { 'data-tone': KIND[item.kind]?.tone ?? 'muted' },
        h('span', { class: 'status-badge small' }, KIND[item.kind]?.label ?? item.kind),
        h('strong', {}, item.skill),
        h('span', { class: 'muted' }, item.message))))
      : h('p', { class: 'muted' }, 'No conflicting copies or Codex duplicates.' +
        (shared ? ' ' + shared + (shared === 1 ? ' skill is' : ' skills are') + ' already copied into several tools; sync links those copies.' : '')),
    findings.length > 12 && h('p', { class: 'muted small' }, (findings.length - 12) + ' more in the library.'),
    h('h3', {}, 'What Enable sync will do'),
    h('ol', { class: 'inspect-steps' }, preview.steps.map(step => h('li', {}, step)))
  ];
}

/** Leaves Inspect-only mode and runs the first real sync. */
export async function enableSync(app) {
  const result = await api.enableSync();
  await app.refresh();
  app.setMode?.(result.mode);
  notify('Sync enabled. SkillDial now keeps your AI tools in step.', { tone: 'success' });
  return result;
}

/** Shown when a change is attempted while SkillDial only inspects. */
export function promptEnableSync(app) {
  if (document.querySelector('dialog.inspect-sheet, dialog.inspect-prompt')) return;
  const dialog = h('dialog', { class: 'inspect-prompt', 'aria-modal': 'true', 'aria-labelledby': 'inspect-prompt-title' });
  const feedback = h('div', { role: 'status' });
  const enable = button([icon('sync'), 'Enable sync'], () => busy(enable, async () => {
    await enableSync(app);
    dialog.close();
  }, error => feedback.replaceChildren(errorText(error.message))), 'primary');
  dialog.append(h('form', { method: 'dialog', class: 'dialog-body stack' },
    h('div', { class: 'spread' }, h('h2', { id: 'inspect-prompt-title' }, 'Enable sync to make changes'), closeButton()),
    h('p', {}, 'SkillDial is in Inspect-only mode, so it has not written to your AI tool folders. ' +
      'Turn on sync to edit, import or place skills; SkillDial then adopts the skills it found and keeps every tool in step.'),
    feedback,
    h('div', { class: 'actions' },
      button('What will change?', () => { dialog.close(); showInspection(app); }, 'quiet'),
      button('Not now', () => dialog.close(), 'quiet'), enable)));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dismissible(dialog));
  dialog.showModal();
}
