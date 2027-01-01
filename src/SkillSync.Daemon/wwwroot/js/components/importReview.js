import { byProvider } from '../state.js';
import { PROVIDER_NAMES } from '../icons.js';
import { confirmAction, h, modal, notify } from '../ui.js';

export async function reviewFiles(plan, targets, updating = false, selecting = false) {
  const approvals = {};
  const scripts = plan.scripts ?? [];
  const skipped = plan.skipped_files ?? [];
  const source = [plan.title ?? plan.update?.title ?? plan.name, plan.repository ?? plan.update?.repo ?? plan.source].filter(Boolean).join(' · ');
  const action = selecting ? 'Include in update' : updating ? 'Apply update' : targets.length ? 'Confirm, Import & Sync Now' : 'Confirm & Import';
  if (scripts.length) {
    const risk = scripts.some(script => script.concerns?.length);
    const files = scripts.map(script => h('li', { class: 'path' }, script.path,
      script.concerns?.length ? ' (' + script.concerns.join(', ') + ')' : ''));
    const placement = updating ? 'This replaces the current files.' : targets.length
      ? 'Sync to ' + byProvider(targets, id => id).map(id => PROVIDER_NAMES[id] ?? id).join(', ') + '.' : 'Save in your library only.';
    if (!await confirmAction(updating ? 'Review changed scripts and warnings' : 'Review scripts and warnings',
      [source, h('ul', {}, files), placement], skipped.length ? 'Continue review' : action, risk ? 'warning' : false)) return null;
    approvals.confirm_scripts = true;
  }
  if (skipped.length) {
    if (!await confirmAction('Continue without these files?',
      [source, h('ul', {}, skipped.map(item => h('li', { class: 'path' }, item)))],
      updating ? action : 'Import available files', false)) return null;
    approvals.confirm_skipped = true;
  }
  return approvals;
}

export function importReport(results, problems = []) {
  const saved = results.reduce((sum, item) => sum + (item.stored_files?.length ?? 0), 0);
  const skipped = results.reduce((sum, item) => sum + (item.skipped_files?.length ?? 0), 0);
  const label = results.length === 1 ? results[0].skill.title : results.length + ' skills';
  const details = () => modal('Import report', [
    ...problems.map(message => h('p', { class: 'warning' }, message)),
    ...results.map(result => h('section', { class: 'stack' }, h('strong', {}, result.skill.title),
      (result.stored_files ?? []).map(path => h('div', { class: 'path' }, 'Saved · ' + path)),
      (result.skipped_files ?? []).map(reason => h('div', { class: 'path warning' }, 'Skipped · ' + reason))))
  ]);
  if (problems.length) return details();
  notify('Imported ' + label + '. ' + saved + ' saved · ' + skipped + ' skipped.',
    { action: 'File report', run: details, duration: 12000 });
}
