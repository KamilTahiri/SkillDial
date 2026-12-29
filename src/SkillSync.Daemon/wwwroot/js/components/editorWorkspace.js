import { providerBreakdown } from './libraryHealth.js';
import { api } from '../api.js';
import { renderMarkdown } from '../markdown.js';
import { icon } from '../icons.js';
import { PROVIDERS, installedProviders } from '../state.js';
import { h, button, errorText } from '../ui.js';

const DESCRIPTION_LIMIT = 1536;
const BODY_TOKEN_GUIDE = 5000;
const DESCRIPTION_TOKEN_GUIDE = 256;
const tokens = text => Math.ceil(String(text ?? '').length / 4);
const PANES = [['preview', 'Live preview'], ['output', 'Provider output'], ['doctor', 'Skill Doctor']];

/**
 * Editor 2.0: a Write pane with a formatting toolbar and budget meters, beside Live preview, Provider output and
 * Skill Doctor tabs. Wide windows show both panes with synchronised scrolling; narrow windows switch with tabs.
 */
export function createEditorWorkspace({ isNew, instructions, description, trigger, title, getDraft, snapshot, concise, targets }) {
  let pane = 'preview';
  let narrowView = 'write';
  let outputProvider = installedProviders(snapshot.providers)[0] ?? 'claude';
  let pending;
  let request;
  const narrow = matchMedia('(width < 960px)');

  // ---- Toolbar ---------------------------------------------------------------------------------------------
  function wrap(before, after = before, placeholder = 'text') {
    const { selectionStart: start, selectionEnd: end, value } = instructions;
    const selected = value.slice(start, end) || placeholder;
    instructions.setRangeText(before + selected + after, start, end, 'end');
    instructions.selectionStart = start + before.length;
    instructions.selectionEnd = start + before.length + selected.length;
    changed();
  }
  function linePrefix(prefix) {
    const { selectionStart: start, selectionEnd: end, value } = instructions;
    const lineStart = value.lastIndexOf('\n', start - 1) + 1;
    const block = value.slice(lineStart, end);
    const updated = block.split('\n').map(line => prefix + line).join('\n');
    instructions.setRangeText(updated, lineStart, end, 'end');
    changed();
  }
  function insertBlock(text) {
    const { selectionStart: start, value } = instructions;
    const needsBreak = start > 0 && value[start - 1] !== '\n' ? '\n\n' : '';
    instructions.setRangeText(needsBreak + text, start, instructions.selectionEnd, 'end');
    changed();
  }
  function changed() {
    instructions.focus();
    instructions.dispatchEvent(new Event('input', { bubbles: true }));
  }
  const tool = (label, glyph, run, shortcut) => h('button', { type: 'button', class: 'editor-tool', title: label + (shortcut ? ' (' + shortcut + ')' : ''),
    'aria-label': label, onclick: run }, glyph);
  const toolbar = h('div', { class: 'editor-toolbar', role: 'toolbar', 'aria-label': 'Formatting' },
    tool('Heading', 'H', () => linePrefix('## ')),
    tool('Bold', h('strong', {}, 'B'), () => wrap('**'), 'Ctrl+B'),
    tool('Italic', h('em', {}, 'I'), () => wrap('_'), 'Ctrl+I'),
    tool('Inline code', h('code', {}, '`'), () => wrap('`', '`', 'code')),
    h('span', { class: 'editor-tool-gap', 'aria-hidden': 'true' }),
    tool('Bulleted list', '•', () => linePrefix('- ')),
    tool('Checklist', '☐', () => linePrefix('- [ ] ')),
    tool('Code block', '{ }', () => insertBlock('```bash\n' + (instructions.value.slice(instructions.selectionStart, instructions.selectionEnd) || 'command') + '\n```\n')),
    tool('Table', '▦', () => insertBlock('| Column | Notes |\n| --- | --- |\n| Value | Detail |\n')),
    tool('Link to a bundle file', '🔗', () => wrap('[', '](references/file.md)', 'link text')),
    tool('Variable placeholder', '{{x}}', () => wrap('{{', '}}', 'variable')));
  instructions.addEventListener('keydown', event => {
    if (!(event.ctrlKey || event.metaKey)) return;
    if (event.key.toLowerCase() === 'b') { event.preventDefault(); wrap('**'); }
    else if (event.key.toLowerCase() === 'i') { event.preventDefault(); wrap('_'); }
  });

  // ---- Budget meters --------------------------------------------------------------------------------------
  const meters = h('div', { class: 'budget-meters', 'aria-live': 'polite' });
  function meter(label, used, limit, unit, hint) {
    const ratio = Math.min(used / limit, 1.25);
    const tone = used > limit ? 'over' : used > limit * 0.8 ? 'near' : 'ok';
    return h('div', { class: 'budget-meter', 'data-tone': tone, title: hint },
      h('span', { class: 'budget-label' }, label),
      h('span', { class: 'budget-track' }, h('span', { class: 'budget-fill', style: 'width:' + Math.round(ratio / 1.25 * 100) + '%' })),
      h('span', { class: 'budget-value' }, used.toLocaleString('en-US') + ' / ' + limit.toLocaleString('en-US') + ' ' + unit));
  }
  let costs;
  let generation = 0;
  function updateMeters() {
    meters.replaceChildren(
      meter('Claude listing', (description.value.trim() + ' ' + trigger.value.trim()).trim().length, DESCRIPTION_LIMIT, 'chars', 'Combined description and trigger before Claude truncation.'),
      costs ? meter('Highest provider', Math.max(costs.claude, costs.gemini, costs.codex), DESCRIPTION_TOKEN_GUIDE, 'tokens', 'Estimated global tokens per chat. Project-only and disabled listings contribute zero.') : 'Estimating…',
      meter('Instructions', tokens(instructions.value), BODY_TOKEN_GUIDE, 'tokens', 'Loaded when the skill triggers. Move long reference material into bundle files.'),
      costs ? providerBreakdown(costs) : '');
  }

  // ---- Right pane -----------------------------------------------------------------------------------------
  const previewBody = h('article', { class: 'markdown editor-preview', 'aria-label': 'Live preview' });
  const outputSelect = h('select', { class: 'select', 'aria-label': 'Provider format', onchange: event => { outputProvider = event.target.value; refresh(); } },
    Object.entries(PROVIDERS).map(([id, label]) => h('option', { value: id }, label)));
  outputSelect.value = outputProvider;
  const outputPath = h('p', { class: 'path muted' });
  const outputCode = h('pre', { class: 'file-code output-code', tabindex: '0' });
  const outputBody = h('div', { class: 'stack' }, h('div', { class: 'spread' }, outputSelect, outputPath), outputCode);
  const doctorBody = h('div', { class: 'doctor-report', 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Checking…'));
  const bodies = { preview: previewBody, output: outputBody, doctor: doctorBody };
  const paneTabs = h('div', { class: 'editor-pane-tabs', role: 'tablist', 'aria-label': 'Editor views' });
  const writeTab = h('button', { type: 'button', role: 'tab', class: 'editor-pane-tab editor-write-tab', onclick: () => { narrowView = 'write'; layout(); } }, 'Write');
  const scoreChip = h('span', { class: 'doctor-score-chip', hidden: true });
  function renderTabs() {
    paneTabs.replaceChildren(writeTab, ...PANES.map(([id, label]) => h('button', {
      type: 'button', role: 'tab', class: 'editor-pane-tab', 'data-pane': id,
      'aria-selected': String(pane === id && (!narrow.matches || narrowView !== 'write')),
      onclick: () => { pane = id; narrowView = 'side'; layout(); refresh(); }
    }, id === 'doctor' ? [label, scoreChip] : label)));
    writeTab.setAttribute('aria-selected', String(narrow.matches && narrowView === 'write'));
  }
  const side = h('div', { class: 'editor-side' });
  const writePane = h('div', { class: 'editor-write' }, toolbar, instructions, meters);
  const element = h('section', { class: 'editor-workspace', 'aria-label': 'Instructions editor' }, paneTabs, writePane, side);
  function layout() {
    element.dataset.narrow = String(narrow.matches);
    element.dataset.view = narrowView;
    side.replaceChildren(bodies[pane]);
    renderTabs();
  }
  narrow.addEventListener('change', layout);

  // Synchronised scrolling between the source and the preview, by relative position.
  let syncing = false;
  instructions.addEventListener('scroll', () => {
    if (syncing || pane !== 'preview') return;
    const ratio = instructions.scrollTop / Math.max(1, instructions.scrollHeight - instructions.clientHeight);
    syncing = true;
    side.scrollTop = ratio * (side.scrollHeight - side.clientHeight);
    requestAnimationFrame(() => { syncing = false; });
  });
  side.addEventListener('scroll', () => {
    if (syncing || pane !== 'preview') return;
    const ratio = side.scrollTop / Math.max(1, side.scrollHeight - side.clientHeight);
    syncing = true;
    instructions.scrollTop = ratio * (instructions.scrollHeight - instructions.clientHeight);
    requestAnimationFrame(() => { syncing = false; });
  });

  function renderDoctor(report) {
    scoreChip.hidden = false;
    scoreChip.textContent = report.score;
    scoreChip.dataset.tone = report.score >= 85 ? 'ok' : report.score >= 60 ? 'near' : 'over';
    const grouped = ['error', 'warning', 'info'].map(severity => report.findings.filter(finding => finding.severity === severity));
    doctorBody.replaceChildren(...[
      h('div', { class: 'doctor-score', 'data-tone': report.score >= 85 ? 'ok' : report.score >= 60 ? 'near' : 'over' },
        h('strong', {}, report.score), h('span', {}, report.score >= 85 ? 'Looks healthy' : report.score >= 60 ? 'A few things to fix' : 'Needs work')),
      report.findings.length === 0 && h('p', { class: 'muted' }, 'No problems found: provider rules, links, overlap, secrets and scripts all check out.'),
      ...grouped.flat().map(finding => h('div', { class: 'doctor-finding', 'data-severity': finding.severity },
        icon(finding.severity === 'error' ? 'close' : finding.severity === 'warning' ? 'info' : 'check'),
        h('div', {}, h('p', {}, finding.message),
          finding.file && h('p', { class: 'muted path' }, finding.file + (finding.line ? ':' + finding.line : ''))))),
      report.scripts?.length > 0 && h('div', { class: 'doctor-scripts' }, h('h3', {}, 'Executable content'),
        report.scripts.map(script => h('p', {}, h('code', {}, script.path), ' · ', script.language,
          script.concerns.length ? h('span', { class: 'warning' }, ' · ' + script.concerns.join(', ')) : '')))].filter(Boolean));
  }

  async function refresh() {
    clearTimeout(pending);
    const current = ++generation;
    request?.abort();
    updateMeters();
    const empty = isNew && ![description, trigger, title, instructions, concise].some(input => input.value.trim());
    if (empty) {
      scoreChip.hidden = false;
      scoreChip.textContent = 'Not assessed';
      delete scoreChip.dataset.tone;
      doctorBody.replaceChildren(h('p', { class: 'muted' }, 'Start writing to assess this skill.'));
      if (pane === 'doctor') return;
    }
    if (pane === 'preview') {
      previewBody.replaceChildren(renderMarkdown(instructions.value, { title: title.value }));
      if (!instructions.value.trim()) previewBody.append(h('p', { class: 'muted' }, 'Start writing to see the preview.'));
      if (costs) return;
    }
    // Read provider costs from the same calculation as the cards and budget dialog.
    pending = setTimeout(async () => {
      request?.abort();
      request = new AbortController();
      let draft;
      let listingOnly = false;
      try { draft = getDraft(); }
      catch (error) {
        if (pane !== 'preview') { bodies[pane].replaceChildren(errorText(error.message)); return; }
        listingOnly = true;
        draft = getDraft(true);
      }
      try {
        if (!costs || pane === 'doctor') {
          const report = await api.doctor(draft, request.signal);
          if (current !== generation) return;
          costs = report.provider_tokens;
          updateMeters();
          if (!listingOnly && !empty) renderDoctor(report);
        }
        if (pane === 'output') {
          const result = await api.preview(draft, request.signal);
          const previews = result.transpiled_previews ?? {};
          const key = Object.keys(previews).find(name => name.toLowerCase() === outputProvider) ?? outputProvider;
          outputCode.textContent = previews[key] ?? 'This provider has no output for the current draft.';
          const paths = result.effective_paths ?? {};
          const pathKey = Object.keys(paths).find(name => name.toLowerCase() === outputProvider);
          outputPath.textContent = pathKey ? [].concat(paths[pathKey]).join(' · ') : '';
        }
      } catch (error) {
        if (current !== generation || error.name === 'AbortError') return;
        if (!costs) meters.replaceChildren(errorText('Provider estimates unavailable.'));
        if (pane !== 'preview') bodies[pane].replaceChildren(errorText(error.message));
      }
    }, current === 1 && !isNew ? 0 : pane === 'doctor' ? 650 : 450);
  }

  const refreshListing = () => { costs = null; refresh(); };
  for (const input of [description, trigger, title, instructions, concise, ...targets]) input.addEventListener('input', refreshListing);
  layout();
  refresh();
  return { element, refresh: refreshListing, focusWrite: () => instructions.focus() };
}
