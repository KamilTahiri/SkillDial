import { reviewFiles } from './importReview.js';
import { api } from '../api.js';
import { icon } from '../icons.js';
import { renderDiff } from '../diff.js';
import { h, button, modal, errorText, busy, notify, copy, confirmAction, disclosure, fill } from '../ui.js';

/** The text pasted into any chat to make an assistant follow a skill, matching SkillDial's MCP prompt. */
export function skillPrompt(skill) {
  const parts = [`Follow the skill “${skill.title || skill.name}” for this request.`];
  if (skill.when_to_use?.trim()) parts.push('When to use: ' + skill.when_to_use.trim());
  parts.push((skill.instructions_markdown ?? '').trim());
  const files = Object.keys(skill.supporting_files ?? {});
  if (files.length) parts.push('Bundled files (in ~/.skilldial/skills/' + skill.name + '/):\n' + files.map(path => '- ' + path).join('\n'));
  return parts.join('\n\n') + '\n';
}

export async function copySkillPrompt(app, key) {
  const detail = await api.detail(key);
  await copy(skillPrompt(detail.skill));
}

const when = value => new Date(value).toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'short' });
export const doctorTone = score => score >= 80 ? 'ok' : score >= 60 ? 'near' : 'over';

/** Compact Skill Doctor summary for the Reader inspector. */
export function doctorPanel(skill) {
  const body = h('div', { class: 'doctor-mini', 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Checking…'));
  const panel = h('section', { class: 'doctor-panel', 'aria-label': 'Skill Doctor' }, h('h3', {}, 'Skill Doctor'), h('small', { class: 'muted' }, 'Content quality'), body);
  api.skillDoctor(skill.name).then(report => {
    const top = report.findings.filter(finding => finding.severity !== 'info').slice(0, 2);
    body.replaceChildren(...[
      h('div', { class: 'doctor-score small', 'data-tone': doctorTone(report.score) }, h('strong', {}, report.score),
        h('span', {}, report.findings.length ? report.findings.length + (report.findings.length === 1 ? ' finding' : ' findings') : 'No problems')),
      ...top.map(finding => h('p', { class: 'doctor-line', 'data-severity': finding.severity }, finding.message)),
      report.findings.length > 0 && button('Show all findings', () => modal('Skill Doctor · ' + (skill.title || skill.name),
        h('div', { class: 'stack' }, report.findings.map(finding => h('div', { class: 'doctor-finding', 'data-severity': finding.severity },
          icon(finding.severity === 'error' ? 'close' : finding.severity === 'warning' ? 'info' : 'check'),
          h('div', {}, h('p', {}, finding.message), finding.file && h('p', { class: 'muted path' }, finding.file + (finding.line ? ':' + finding.line : ''))))))),
        'quiet small')].filter(Boolean));
  }).catch(error => body.replaceChildren(h('p', { class: 'muted' }, error.message)));
  return panel;
}

/** History tab: saved revisions with a diff against the current version and one-click restore. */
export function historySection(app, detail, preferredRevision) {
  const skill = detail.skill;
  const current = detail.transpiled_previews?.canonical ?? skill.instructions_markdown ?? '';
  const list = h('div', { class: 'history-list' }, h('p', { class: 'muted' }, 'Loading history…'));
  const viewer = h('div', { class: 'history-viewer' });
  let request = 0;
  const readOnly = skill.is_catalog_only || skill.source_category === 'system';
  api.history(skill.name).then(({ revisions }) => {
    if (!revisions.length) {
      list.replaceChildren(h('p', { class: 'muted' }, 'No saved revisions yet. Every save from now on is kept here (up to 30).'));
      return;
    }
    list.replaceChildren(...revisions.map((revision, index) => {
      const row = h('button', { type: 'button', class: 'history-row', 'aria-pressed': 'false', onclick: () => open(revision, row) },
        h('strong', {}, index === 0 ? 'Current version' : when(revision.saved_at)),
        h('span', { class: 'muted' }, 'Revision ' + revision.revision + ' · ' + (revision.file_count + 1) + (revision.file_count === 0 ? ' file' : ' files') +
          (index === 0 ? ' · ' + when(revision.saved_at) : '')));
      return row;
    }));
    const index = revisions.findIndex(item => item.revision === preferredRevision);
    const first = list.querySelectorAll('.history-row')[index >= 0 ? index : Math.min(1, revisions.length - 1)];
    first?.click();
  }).catch(error => list.replaceChildren(errorText(error.message)));

  async function open(revision, row) {
    const id = ++request;
    for (const other of list.querySelectorAll('.history-row')) other.setAttribute('aria-pressed', String(other === row));
    viewer.replaceChildren(h('p', { class: 'muted' }, 'Loading revision…'));
    try {
      const snapshot = await api.revision(skill.name, revision.id);
      if (id !== request) return;
      const currentFiles = skill.supporting_files ?? {};
      const paths = [...new Set([...Object.keys(snapshot.files), ...Object.keys(currentFiles)])].sort();
      const fileChanges = paths.filter(path => snapshot.files[path] !== currentFiles[path]);
      const different = snapshot.markdown.replaceAll('\r\n', '\n') !== current.replaceAll('\r\n', '\n') || fileChanges.length > 0;
      const restore = !readOnly && revision.revision < skill.revision && different && button([icon('undo'), 'Restore this version'], async event => {
        const control = event.currentTarget;
        if (!await confirmAction('Restore this version', 'Replace the current skill with the version from ' + when(revision.saved_at) +
          '? The current version stays in History.' + (skill.x_passthrough?.import_source ? ' Restoring turns off auto-update for this skill.' : ''), 'Restore', false)) return;
        busy(control, async () => {
          const response = await api.restoreRevision(skill.name, revision.id, skill.revision);
          notify('Restored the version from ' + when(revision.saved_at) + '.', { tone: 'success' });
          await app.read(response.skill.name);
        });
      }, 'primary small');
      fill(viewer,
        h('div', { class: 'spread' }, h('h3', {}, 'Changes since ' + when(revision.saved_at)), restore),
        renderDiff(snapshot.markdown, current, { labels: ['This version', 'Current'] }),
        fileChanges.length > 0 && disclosure('Bundle files that differ (' + fileChanges.length + ')',
          h('div', { class: 'stack' }, fileChanges.map(path => disclosure(path,
            renderDiff(snapshot.files[path] ?? '', currentFiles[path] ?? '', { labels: ['This version', 'Current'] }))))));
    } catch (error) {
      if (id === request) viewer.replaceChildren(errorText(error.message));
    }
  }
  return h('div', { class: 'history-section' }, list, viewer);
}

/** Consent is local to this device and repository path. It never comes from the imported document. */
export function updateBanner(app, skill) {
  const origin = skill.x_passthrough ?? {};
  const update = app.updates?.get(skill.name);
  if (!update && (!origin.import_path || !/^[a-f0-9]{40}$/.test(origin.import_revision) ||
    !/^[a-z0-9-]+\/[a-z0-9_.-]+$/i.test(origin.import_source))) return null;
  const status = h('small', { class: 'muted', role: 'status' });
  const toggle = h('input', { type: 'checkbox', role: 'switch', disabled: true, 'data-auto-update': '' });
  const describe = enabled => {
    toggle.checked = enabled;
    toggle.disabled = app.mode === 'inspect';
    status.textContent = enabled && update && !update.safe
      ? 'Paused for this revision. ' + (update.review_reasons ?? []).join(' · ')
      : 'Only text changes with no local edits. Restore earlier versions in History.';
  };
  api.updatePreferences().then(({ enabled }) => describe(enabled.includes(skill.name)))
    .catch(() => { status.textContent = 'Could not load this preference.'; });
  toggle.onchange = async () => {
    const next = toggle.checked;
    toggle.disabled = true;
    try { describe((await api.autoUpdate(skill.name, next, skill.revision)).enabled); }
    catch (error) { describe(!next); notify(error.message, { tone: 'error' }); }
  };
  return h('div', { class: 'github-update' },
    update && h('div', { class: 'update-banner' }, icon('sync'),
      h('div', {}, h('strong', {}, update.safe ? 'Update available' : 'Update needs review'),
        h('p', { class: 'muted' }, update.repo + ' · ' + update.current_revision.slice(0, 7) + ' → ' + update.latest_revision.slice(0, 7),
          update.review_reasons?.length ? ' · ' + (update.review_reasons ?? []).join(' · ') : '')),
      button('Review update', () => reviewUpdate(app, skill), 'small primary')),
    h('div', { class: 'auto-update' },
      h('label', { class: 'checkbox-row' }, toggle, 'Auto-update when safe'), status));
}

export function reviewUpdates(app) {
  const updates = [...app.updates.values()];
  const selected = new Map();
  const rows = new Map();
  const summary = h('p', { class: 'muted', role: 'status' });
  const submit = button('Update selected', apply, 'primary', { 'data-update-selected': '' });
  const selection = item => ({ name: item.name, revision: item.latest_revision, local_revision: item.local_revision });
  function refreshCount() {
    submit.disabled = !selected.size || app.mode === 'inspect';
    submit.textContent = 'Update selected (' + selected.size + ')';
    summary.textContent = 'Each update saves a revision in History.';
  }
  function row(item) {
    const box = h('input', { type: 'checkbox', checked: item.safe, 'aria-label': item.title });
    const reason = h('small', { class: 'muted' }, item.review_reasons.join(' · ') || item.repo);
    const include = approvals => {
      selected.set(item.name, { ...selection(item), reviewed: true, ...approvals });
      box.checked = true;
      reason.textContent = 'Reviewed · ' + item.repo;
      refreshCount();
    };
    const inspect = () => reviewUpdate(app, item, include);
    if (item.safe) selected.set(item.name, selection(item));
    box.onchange = () => {
      if (!box.checked) {
        selected.delete(item.name);
        reason.textContent = item.review_reasons.join(' · ') || item.repo;
      } else if (item.safe) selected.set(item.name, selection(item));
      else { box.checked = false; inspect(); }
      refreshCount();
    };
    const line = h('div', { class: 'update-choice', 'data-update-name': item.name }, box,
      h('div', {}, h('strong', {}, item.title), reason), button(item.safe ? 'Diff' : 'Review', inspect, 'small'));
    rows.set(item.name, box);
    return line;
  }
  function group(safe) {
    const items = updates.filter(item => item.safe === safe);
    if (!items.length) return null;
    const title = safe ? 'Safe text-only updates' : 'Needs manual review';
    const list = h('div', { class: 'update-choices', 'data-safe': String(safe) }, items.map(row));
    const all = safe && button('Clear selection', () => {
      const check = items.some(item => !rows.get(item.name).checked);
      for (const item of items) {
        const box = rows.get(item.name);
        if (box.checked !== check) box.click();
      }
    }, 'quiet small');
    if (all) list.onchange = () => { all.textContent = items.every(item => rows.get(item.name).checked) ? 'Clear selection' : 'Select all safe'; };
    return h('section', { class: 'update-group' },
      h('div', { class: 'spread' }, h('h3', {}, title + ' (' + items.length + ')'), all),
      !safe && h('p', { class: 'muted' }, 'Review the diff and any scripts before including a skill.'), list);
  }
  const recheck = button([icon('sync'), 'Check again'], () => {
    dialog.close();
    app.checkUpdates(true);
  }, 'quiet');
  const dialog = modal('Updates available (' + updates.length + ')', [group(true), group(false), summary], [recheck, submit]);
  dialog.classList.add('updates-dialog');
  refreshCount();

  async function apply() {
    const body = dialog.querySelector('.dialog-body');
    body.inert = recheck.disabled = submit.disabled = true;
    submit.textContent = 'Updating…';
    try {
      const { results } = await api.applySkillUpdates([...selected.values()]);
      const failed = results.filter(item => item.error);
      const applied = results.filter(item => !item.error);
      for (const item of applied) app.updates.delete(item.name);
      dialog.close();
      if (applied.length) notify('Updated ' + applied.length + (applied.length === 1 ? ' skill.' : ' skills.'), {
        tone: 'success', action: 'History', run: () => app.openHistory(applied[0].name)
      });
      if (failed.length) modal('Updates that need attention', failed.map(item => h('p', {}, item.name + ' · ' + item.error)));
      await app.refresh();
      if (failed.length) await app.checkUpdates(true);
    } catch (error) {
      body.inert = recheck.disabled = false;
      refreshCount();
      summary.textContent = error.message;
    }
  }
}

export async function reviewUpdate(app, skill, include) {
  const body = h('div', { class: 'stack' }, h('p', { class: 'muted' }, 'Comparing with upstream…'));
  const apply = button(include ? 'Include in update' : 'Apply update', null, 'primary');
  const keep = button(include ? 'Cancel' : 'Keep local');
  const dialog = modal('Update ' + (skill.title || skill.name), body, [keep, apply]);
  dialog.classList.add('wide-dialog');
  apply.disabled = keep.disabled = true;
  try {
    const diff = await api.updateDiff(skill.name);
    if (!dialog.open) return;
    if (include && (diff.local_revision !== skill.local_revision || diff.update.latest_revision !== skill.latest_revision))
      throw new Error('This skill changed. Refresh the update list and review it again.');
    apply.disabled = keep.disabled = false;
    fill(body,
      h('p', {}, diff.update.repo, ' · ', h('code', {}, diff.update.path)),
      diff.clears_summary && h('p', { class: 'warning' }, 'The description changed. Applying clears the old short summary.'),
      diff.update.local_modified && h('p', { class: 'warning' }, 'You changed this skill since importing it. Applying replaces those edits. The current version stays in History.'),
      diff.scripts?.length > 0 && h('p', { class: 'warning path' }, 'Check these files before applying · ',
        diff.scripts.map(script => script.path).join(', ')),
      renderDiff(diff.local, diff.upstream, { labels: ['Current local', 'New upstream'] }),
      diff.files.length > 0 && disclosure('Bundle files (' + diff.files.length + ' changed)', h('div', { class: 'stack' },
        diff.files.map(change => disclosure(change.change + ' · ' + change.path,
          renderDiff(diff.local_files[change.path] ?? '', diff.upstream_files[change.path] ?? '', { labels: ['Current local', 'New upstream'] }))))));
    const resolve = action => async event => {
      busy(event.currentTarget, async () => {
        if (include && action === 'keep') { dialog.close(); return; }
        const approvals = action === 'apply' ? await reviewFiles(diff, [], true, !!include) : {};
        if (!approvals) return;
        if (include) { include(approvals); dialog.close(); return; }
        const response = await api.resolveUpdate(skill.name, action, diff.update.latest_revision, diff.local_revision, approvals);
        app.updates?.delete(skill.name);
        dialog.close();
        notify(action === 'apply' ? 'Updated ' + (skill.title || skill.name) + ' from upstream.' : 'Kept your local version.', { tone: 'success' });
        await app.read(response.skill.name);
      });
    };
    apply.addEventListener('click', resolve('apply'));
    keep.addEventListener('click', resolve('keep'));
  } catch (error) {
    body.replaceChildren(errorText(error.message));
  }
}
