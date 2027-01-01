import { api } from '../api.js';
import { COLLECTIONS, PROVIDERS, PROVIDER_ORDER, Latest, deployment, syncPriority, originalLabel, installedProviders, matchesFilters, inCollection, isBuiltInProtocol, skillKey, targetIssues, slugify, tagSlug, rankByQuery } from '../state.js';
import { icon, PROVIDER_NAMES } from '../icons.js';
import { highlighted } from '../markdown.js';
import { appearanceFor, skillBadge } from '../skillBadge.js';
import { h, button, field, select, modal, confirmAction, errorText, notify, busy, copy, bundleBadge, autoLoadMore, responsivePlaceholder, cappedList, helpButton } from '../ui.js';
import { copySkillPrompt, doctorTone, reviewUpdate, reviewUpdates } from './skillInsights.js';
import { createBudgetMeter, showLibraryAudit, showTriggerTester, scopeBadge, applyScope, SCOPES } from './libraryHealth.js';

const STATUSES = { synced: 'Synced', issue: 'Needs attention', disabled: 'Disabled', pending: 'Pending or undeployed', catalog: 'Catalog' };
const EMPTY_FILTERS = { tags: [], tagMode: 'all', origin: '', provider: '', status: '' };
const FACETS = ['origin', 'provider', 'status'];
const RESERVED_TAGS = new Set(['system', 'skilldial', 'meta-skill']);
const SYNC_NAMES = { ...PROVIDER_NAMES, codex: 'ChatGPT / Codex', gemini: 'Gemini & Antigravity' };

export function createLibrary(root, app) {
  let collection = 'user';
  let allScope = false;
  let filters = { ...EMPTY_FILTERS };
  let snapshot = { skills: [], tags: [] };
  let installed = [];
  let health = new WeakMap();
  let query = '';
  let matches = [];
  let state = 'loading';
  let problem = '';
  let searchTimer;
  let limit = 50;
  let selectedKey;
  let savedScroll = 0;
  const searchJob = new Latest();
  const count = h('p', { class: 'sr-only', role: 'status' });
  const search = h('input', { type: 'search', id: 'library-search', class: 'input', 'aria-label': 'Search skills',
    placeholder: 'Search skills, tags, and instructions', oninput: () => scheduleSearch() });
  responsivePlaceholder(search, 'Search skills, tags, and instructions', 'Search skills… (/)');
  const tagsButton = panelButton('tags', 'Tags', 'tag');
  const filtersButton = panelButton('filters', 'Filters', 'filters');
  function panelButton(id, label, glyph) {
    return button([icon(glyph), label, h('span', { class: 'filter-count', hidden: true })],
      () => togglePanel(id), '', { id: 'library-' + id + '-toggle', 'aria-expanded': 'false', 'aria-controls': 'library-' + id });
  }
  const navigation = h('nav', { class: 'collections', 'aria-label': 'Skill collections' });
  const active = h('div', { class: 'chips active-filters', 'aria-label': 'Active filters' });
  const tagPanel = h('section', { class: 'library-filters', id: 'library-tags', 'aria-label': 'Tags', hidden: true });
  const filterPanel = h('section', { class: 'library-filters', id: 'library-filters', 'aria-label': 'Filters', hidden: true });
  const tagOptions = h('div', { class: 'chips tag-options', role: 'group', 'aria-label': 'Filter by tags' });
  const tagMode = select([['all', 'Match all tags'], ['any', 'Match any tag']], 'all', {
    'aria-label': 'Tag matching', onchange: event => setFilter('tagMode', event.target.value)
  });
  const tagSearch = h('input', { class: 'input', type: 'search', placeholder: 'Find a tag', 'aria-label': 'Find a tag',
    oninput: () => renderTags() });
  const scope = select([['collection', 'This collection'], ['all', 'All skills']], 'collection', {
    onchange: event => {
      allScope = event.target.value === 'all';
      loadScores();
      filters.tags = filters.tags.filter(tag => tagsForCollection().includes(tag));
      limit = 50;
      render();
    }
  });
  const origin = select([], '', { onchange: event => setFilter('origin', event.target.value) });
  const provider = select([], '', { onchange: event => setFilter('provider', event.target.value) });
  const status = select([], '', { onchange: event => setFilter('status', event.target.value) });
  const manage = button([icon('tag'), 'Manage tags'], () => showTagManager(app, snapshot.tags, tag => {
    if (filters.tags.includes(tag)) return;
    if (!tagsForCollection().includes(tag)) {
      const next = RESERVED_TAGS.has(tag) ? 'system' : 'all';
      if (!snapshot.skills.some(skill => inCollection(skill, next, syncFor(skill)) &&
        (skill.tags ?? []).some(value => slugify(value) === tag))) {
        notify('No skills in the library use #' + tag + '.');
        return;
      }
      if (next === 'system') collection = 'system';
      allScope = next === 'all';
      loadScores();
      filters = { ...EMPTY_FILTERS };
    }
    toggleTag(tag);
  }), 'small');
  tagPanel.append(h('div', { class: 'filter-tools' }, tagSearch, tagMode, manage), tagOptions);
  filterPanel.append(h('div', { class: 'filter-facets' },
    h('label', {}, 'Origin', origin), h('label', {}, 'Provider', provider),
    h('label', {}, 'Sync status', status), h('label', {}, 'Scope', scope)));
  const panels = { tags: [tagPanel, tagsButton], filters: [filterPanel, filtersButton] };
  for (const [id, [panel, trigger]] of Object.entries(panels)) {
    panel.addEventListener('keydown', event => {
      if (event.key === 'Escape') {
        event.preventDefault();
        togglePanel(id);
        trigger.focus();
      }
    });
  }
  const readSetting = (key, fallback) => { try { return localStorage.getItem(key) ?? fallback; } catch { return fallback; } };
  const writeSetting = (key, value) => { try { localStorage.setItem(key, value); } catch { /* Preferences are optional. */ } };
  let sortOrder = readSetting('skilldial.library.sort', 'name');
  let scores = {};
  const scoring = new Latest();
  async function loadScores() {
    const job = scoring.begin();
    try {
      const result = await api.doctorScores(allScope || !['user', 'synced'].includes(collection), job.signal);
      if (job.current()) { scores = result; render(); }
    } catch (error) {
      if (job.current()) notify('Could not load Skill Doctor scores. ' + error.message, { tone: 'warning' });
    }
  }
  const sorter = select([['name', 'Name'], ['issues', 'Sync issues & lowest scores'], ['synced', 'Most synced'], ['recent', 'Recently changed']],
    sortOrder, { class: 'select sort-select', 'aria-label': 'Sort skills', title: 'Sort skills', onchange: event => {
      sortOrder = event.target.value;
      writeSetting('skilldial.library.sort', sortOrder);
      render();
    } });
  // Select mode: checkboxes stay hidden until the user clicks Select, so the library list stays clean.
  let selecting = false;
  const selected = new Set();
  let selectableVisible = [];
  const selectable = skill => !skill.is_catalog_only && skill.source_category !== 'system';
  const selectButton = button([icon('check'), 'Select'], () => setSelecting(!selecting), '', {
    id: 'library-select', 'aria-pressed': 'false', title: 'Select several skills to change their scope, tags or projects at once' });
  const selectBar = h('div', { class: 'select-bar', hidden: true, role: 'region', 'aria-label': 'Selected skills', 'data-select-bar': '' });
  function setSelecting(on) {
    selecting = on;
    if (!on) selected.clear();
    selectButton.setAttribute('aria-pressed', String(on));
    selectButton.replaceChildren(icon(on ? 'close' : 'check'), on ? 'Done' : 'Select');
    root.classList.toggle('is-selecting', on);
    render();
  }
  root.addEventListener('keydown', event => {
    if (event.key === 'Escape' && selecting && !event.target.closest?.('dialog, input[type=text], input[type=search]')) {
      event.preventDefault();
      setSelecting(false);
      selectButton.focus();
    }
  });
  function renderSelectBar() {
    selectBar.hidden = !selecting;
    if (!selecting) { selectBar.replaceChildren(); return; }
    const names = [...selected];
    const none = names.length === 0;
    const allVisible = selectableVisible.length > 0 && selectableVisible.every(name => selected.has(name));
    const after = async message => { notify(message, { tone: 'success' }); await app.refresh(); app.refreshBudget?.(); };
    const tagInput = h('input', { spellcheck: 'false', class: 'input select-tag-input', type: 'text', placeholder: 'tag', 'aria-label': 'Tag for the selected skills',
      'data-select-tag': '', list: 'select-bar-tags' });
    const tagList = h('datalist', { id: 'select-bar-tags' }, tagsForCollection().map(tag => h('option', { value: tag })));
    const tagAction = adding => event => busy(event.currentTarget, async () => {
      const tag = tagSlug(tagInput.value.replace(/^#/, ''));
      const result = await api.batchTags(names, adding ? [tag] : [], adding ? [] : [tag]);
      await after((adding ? 'Tagged ' : 'Removed #' + tag + ' from ') + result.changed.length + (result.changed.length === 1 ? ' skill' : ' skills') +
        (adding ? ' #' + tag : '') + (result.skipped.length ? ' (' + result.skipped.length + ' skipped)' : '') + '.');
    });
    selectBar.replaceChildren(
      h('div', { class: 'select-bar-head' },
        h('strong', { role: 'status', 'data-select-count': '' }, names.length + ' selected'),
        button(allVisible ? 'Clear selection' : 'Select all ' + selectableVisible.length, () => {
          if (allVisible) selected.clear(); else selectableVisible.forEach(name => selected.add(name));
          render();
        }, 'quiet small', { 'data-select-all': '' })),
      h('div', { class: 'select-bar-actions' },
        h('span', { class: 'select-bar-group', role: 'group', 'aria-label': 'Scope' }, h('span', { class: 'muted' }, 'Scope'),
          ...Object.entries(SCOPES).map(([scope, label]) => button(label, event => busy(event.currentTarget, async () => {
            await applyScope(app, { names }, scope);
          }), 'small', { disabled: none, 'data-select-scope': scope }))),
        h('span', { class: 'select-bar-group', role: 'group', 'aria-label': 'Tags' }, h('span', { class: 'muted' }, 'Tag'), tagInput, tagList,
          button([icon('plus'), 'Add'], tagAction(true), 'small', { disabled: none, 'data-select-add-tag': '' }),
          button('Remove', tagAction(false), 'small quiet', { disabled: none, 'data-select-remove-tag': '' })),
        button([icon('projects'), 'Add to project…'], () => addSelectionToProject(names), 'small', { disabled: none, 'data-select-project': '' })));
  }
  async function addSelectionToProject(names) {
    // One entry per project: linked directories (follows) share their project's skills.
    const workspaces = (await api.workspaces()).workspaces.filter(project => !project.follows);
    if (!workspaces.length) { notify('Add a project first in the Projects tab.'); return; }
    const choice = select(workspaces.map(project => [project.id, project.name]), workspaces[0].id, { 'aria-label': 'Project', 'data-select-project-choice': '' });
    const feedback = h('div', { role: 'status' });
    const add = button('Add ' + names.length + (names.length === 1 ? ' skill' : ' skills'), () => busy(add, async () => {
      const project = workspaces.find(item => item.id === choice.value);
      const next = await api.updateWorkspace(project.id, { skills: [...new Set([...project.skills, ...names])] });
      dialog.close();
      notify('Added ' + names.length + (names.length === 1 ? ' skill' : ' skills') + ' to ' + next.name + '.', { tone: 'success' });
      await app.refresh();
    }, error => feedback.replaceChildren(errorText(error.message))), 'primary', { 'data-select-project-apply': '' });
    const dialog = modal('Add to a project', [field('Project', choice,
      'SkillDial writes the selected skills into that project’s AI folders. Global skills are already active everywhere, so no project copy is written for them.'), feedback], add);
  }
  const results = h('div', { id: 'library-results' });
  const summary = h('div', { class: 'sync-summary', hidden: true });
  const collectionView = h('div', { class: 'stack library-view' }, summary, results);
  collectionView.addEventListener('animationend', () => collectionView.classList.remove('collection-enter'));
  const budget = createBudgetMeter(app);
  const inbox = button([], () => reviewUpdates(app), 'small update-badge', { id: 'skill-updates', hidden: true });
  const healthRow = h('div', { class: 'library-health-row', role: 'group', 'aria-label': 'Library health' }, budget.element, inbox,
    h('span', { class: 'health-action split-button', role: 'group', 'aria-label': 'Run Library Audit' },
      button([icon('check'), 'Run Library Audit'], () => showLibraryAudit(app), 'small', { id: 'library-audit' }),
      helpButton('Run Library Audit', {
        what: 'Checks your whole library without calling any AI: skills whose triggers overlap so an agent cannot tell them apart, ' +
          'descriptions that summarize the rules instead of saying when to load the skill, descriptions over 1,024 characters ' +
          '(some tools cut them off), files a skill links to that are missing, and how many tokens your global skills add to every chat.',
        when: 'After importing or creating skills, after big edits, or when the context budget turns amber or red.'
      })),
    h('span', { class: 'health-action split-button', role: 'group', 'aria-label': 'Test triggers' },
      button([icon('search'), 'Test triggers'], () => showTriggerTester(app), 'small', { id: 'trigger-tester' }),
      helpButton('Test triggers', {
        what: 'Type a prompt you would give an AI, and SkillDial shows which skills an agent would most likely load for it, ranked by how ' +
          'well their descriptions match. It is a local simulation: no AI runs and no tokens are spent.',
        when: 'When an agent picks the wrong skill or ignores the right one, and after rewriting a description, to check it now triggers as intended.'
      })));
  const newSkill = button([icon('plus'), 'New skill'], () => app.newSkill(), 'primary', { id: 'new-skill' });
  const secondary = h('div', { class: 'library-secondary', id: 'library-secondary', hidden: true });
  const more = button(icon('more'), () => showSecondary(secondary.hidden), 'icon-only',
    { 'aria-label': 'More library actions', title: 'More library actions', 'aria-controls': secondary.id });
  const searchRow = h('div', { class: 'library-search-row', role: 'search', 'aria-label': 'Library' },
    h('div', { class: 'search-field' }, search), tagsButton, filtersButton, newSkill, more);
  root.append(h('div', { class: 'stack library-body' }, count, searchRow, secondary,
    healthRow, navigation, tagPanel, filterPanel, active, selectBar, collectionView));

  // Reparent the existing controls so selections, shortcuts and help keep their state.
  const smallWindow = matchMedia('(max-width: 600px)');
  const healthActions = [...healthRow.querySelectorAll('.health-action')];
  function showSecondary(open) {
    secondary.hidden = !open;
    more.setAttribute('aria-expanded', String(open));
  }
  function fitActions() {
    showSecondary(false);
    more.hidden = !smallWindow.matches;
    if (smallWindow.matches) secondary.append(sorter, selectButton, ...healthActions);
    else {
      newSkill.before(sorter, selectButton);
      healthRow.append(...healthActions);
    }
  }
  secondary.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !secondary.querySelector('.help-popover:not([hidden])')) {
      showSecondary(false);
      more.focus();
    }
  });
  smallWindow.addEventListener('change', fitActions);
  fitActions();

  function togglePanel(id) {
    for (const [key, [panel, trigger]] of Object.entries(panels)) {
      panel.hidden = key !== id || !panel.hidden;
      trigger.setAttribute('aria-expanded', String(!panel.hidden));
    }
    if (tagPanel.hidden) tagSearch.value = '';
    renderFilterPanel();
  }

  function setFilter(key, value) {
    filters[key] = value;
    limit = 50;
    render();
  }

  function toggleTag(tag) {
    setFilter('tags', filters.tags.includes(tag) ? filters.tags.filter(value => value !== tag) : [...filters.tags, tag]);
  }

  function tagsForCollection() {
    return [...new Set(snapshot.skills.filter(skill => inCollection(skill, allScope ? 'all' : collection, syncFor(skill)))
      .flatMap(skill => skill.tags ?? []).map(slugify)
      .filter(tag => tag && (collection === 'system' && !allScope || !RESERVED_TAGS.has(tag))))].sort();
  }

  function renderTags() {
    const tags = tagsForCollection();
    const available = tags.filter(tag => !filters.tags.includes(tag));
    const term = tagSearch.value.trim().toLowerCase();
    const pill = tag => button('#' + tag, () => {
      toggleTag(tag);
      active.querySelector('[data-control="active-tag-' + CSS.escape(tag) + '"]')?.focus({ preventScroll: true });
    }, 'filter-tag', { 'data-control': 'filter-tag-' + tag, 'data-tag': tag, 'aria-pressed': 'false' });
    const matching = available.filter(tag => tag.includes(term));
    tagOptions.replaceChildren(...matching.map(pill));
    if (!matching.length) tagOptions.append(h('p', { class: 'muted' }, term ? 'No matching tags' : 'No more tags'));
  }

  function renderFilterPanel() {
    renderTags();
    tagMode.value = filters.tagMode;
    tagMode.hidden = filters.tags.length < 2;
    const origins = [...new Set(snapshot.skills.filter(skill => inCollection(skill, allScope ? 'all' : collection, syncFor(skill)))
      .map(skill => skill.origin_provider).filter(Boolean))].sort();
    const replaceOptions = (control, entries, value) => {
      control.replaceChildren(h('option', { value: '' }, 'Any'), ...entries.map(([key, label]) => h('option', { value: key }, label)));
      if (value && !entries.some(([key]) => key === value)) control.append(h('option', { value }, value));
      control.value = value;
    };
    replaceOptions(origin, origins.map(value => [value, value]), filters.origin);
    replaceOptions(provider, installed.map(id => [id, PROVIDER_NAMES[id]]), filters.provider);
    replaceOptions(status, Object.entries(STATUSES), filters.status);
    scope.value = allScope ? 'all' : 'collection';
  }

  /** Tools a skill reaches: copies SkillDial wrote plus originals it keeps untouched. */
  const reach = sync => sync.synced.length + sync.originals.length;

  function syncFor(skill) {
    if (!health.has(skill)) health.set(skill, deployment(skill, installed));
    return health.get(skill);
  }

  function setCollection(next) {
    if (collection === next && !allScope) return;
    collection = next;
    allScope = false;
    loadScores();
    filters.tags = filters.tags.filter(tag => tagsForCollection().includes(tag));
    if (filters.origin && !snapshot.skills.some(skill => inCollection(skill, collection, syncFor(skill)) &&
      skill.origin_provider === filters.origin)) filters.origin = '';
    tagSearch.value = '';
    limit = 50;
    render();
    collectionView.classList.remove('collection-enter');
    requestAnimationFrame(() => collectionView.classList.add('collection-enter'));
  }

  function scheduleSearch() {
    clearTimeout(searchTimer);
    searchJob.cancel();
    query = search.value.trim();
    limit = 50;
    if (!query) {
      state = 'ready';
      matches = snapshot.skills;
      render();
      return;
    }
    state = 'searching';
    render();
    searchTimer = setTimeout(loadMatches, 130);
  }

  async function loadMatches() {
    const job = searchJob.begin();
    try {
      const data = await api.skills(query, job.signal);
      if (!job.current()) return;
      matches = data;
      state = 'ready';
      render();
    } catch (error) {
      if (!job.current()) return;
      state = 'error';
      problem = error.message;
      render();
    }
  }

  function render() {
    inbox.hidden = !app.updates.size;
    if (!inbox.hidden) inbox.replaceChildren(icon('sync'), 'Updates available (' + app.updates.size + ')');
    const focused = root.contains(document.activeElement) ? document.activeElement.dataset.control : null;
    const filtered = matches.filter(skill => matchesFilters(skill, filters, syncFor(skill)));
    const scoped = (skill, category) => inCollection(skill, category, syncFor(skill));
    const visible = filtered.filter(skill => scoped(skill, allScope ? 'all' : collection));
    count.textContent = state === 'loading' ? 'Loading skills…' : state === 'searching' ? 'Searching…'
      : state === 'error' ? 'Search unavailable' : visible.length + (visible.length === 1 ? ' skill' : ' skills');
    const totals = Object.fromEntries(Object.keys(COLLECTIONS).map(category => [category, 0]));
    for (const skill of filtered) {
      for (const category of Object.keys(totals)) if (scoped(skill, category)) totals[category]++;
    }
    navigation.replaceChildren(...Object.entries(COLLECTIONS).map(([key, label]) => button([
      label, h('span', { class: 'collection-count' }, state === 'ready' ? totals[key] : '–')
    ], () => setCollection(key), '', {
      'aria-pressed': String(!allScope && key === collection), 'data-control': 'category-' + key
    })));
    const syncView = collection === 'synced' && !allScope;
    summary.hidden = !syncView || state !== 'ready';
    if (!summary.hidden) {
      const categories = new Map();
      for (const skill of visible) {
        const label = isBuiltInProtocol(skill) ? 'Bootstrap' : ({ user: 'Personal', template: 'Templates', system: 'System',
          plugin: 'Plugins' })[skill.source_category] ?? 'Other';
        categories.set(label, 1 + (categories.get(label) ?? 0));
      }
      summary.replaceChildren(h('div', {}, h('strong', {}, count.textContent + ' with global scope'),
        h('span', {}, [...categories].map(([label, total]) => total + ' ' + label).join(' · '))),
        button('+ Enable a template', () => {
          filters = { ...EMPTY_FILTERS };
          search.value = '';
          scheduleSearch();
          setCollection('template');
          navigation.querySelector('[data-control="category-template"]').focus();
        }, 'quiet small'));
    }

    const current = FACETS.filter(key => filters[key]);
    const labels = { origin: filters.origin, provider: PROVIDERS[filters.provider], status: STATUSES[filters.status] };
    const hasFilters = Boolean(allScope || query || current.length || filters.tags.length);
    active.hidden = !hasFilters;
    const clear = () => {
      filters = { ...EMPTY_FILTERS };
      tagSearch.value = '';
      allScope = false;
      limit = 50;
      render();
      filtersButton.focus({ preventScroll: true });
    };
    const chip = (label, action) => h('button', { type: 'button', class: 'chip', 'aria-label': 'Remove filter ' + label,
      onclick: () => { action(); filtersButton.focus({ preventScroll: true }); } }, label, ' ×');
    active.replaceChildren(
      ...filters.tags.map(tag => h('button', { type: 'button', class: 'chip', 'aria-label': 'Remove filter #' + tag,
        'data-control': 'active-tag-' + tag, onclick: () => {
          toggleTag(tag);
          (root.querySelector('[data-control="filter-tag-' + CSS.escape(tag) + '"]') ?? tagsButton).focus({ preventScroll: true });
        } }, '#' + tag, ' ×')),
      ...current.map(key => chip(labels[key], () => setFilter(key, ''))),
      query && button('Clear search', () => { search.value = ''; scheduleSearch(); search.focus(); }, 'quiet small'),
      ...(allScope ? [chip('All skills', () => { allScope = false; render(); })] : []),
      ...(allScope || current.length || filters.tags.length ? [button('Clear filters', clear, 'quiet small', { 'data-control': 'clear-filters' })] : [])
    );
    for (const [trigger, total] of [[tagsButton, filters.tags.length], [filtersButton, current.length + Number(allScope)]]) {
      const badge = trigger.querySelector('.filter-count');
      badge.hidden = !total;
      badge.textContent = total ? String(total) : '';
    }
    if (!filterPanel.hidden || !tagPanel.hidden) renderFilterPanel();
    if (state === 'error') {
      results.replaceChildren(h('div', { class: 'empty' }, errorText(problem), button('Try again', loadMatches)));
    } else if (state === 'loading' || state === 'searching') {
      results.replaceChildren(h('p', { class: 'muted' }, state === 'loading' ? 'Loading the library…' : 'Finding matching skills…'));
    } else if (!visible.length) {
      results.replaceChildren(h('div', { class: 'empty' },
        h('h2', {}, hasFilters ? 'No matching skills' : 'No skills in this collection'),
        h('div', { class: 'actions' }, button('Browse Plugin Catalog', () => app.exploreCatalog()))));
    } else {
      const severity = skill => syncPriority(skill, installed);
      const score = skill => scores[skillKey(skill)] ?? 101;
      const serverOrder = new Map(visible.map((skill, index) => [skill, index]));
      // A search puts name matches first (searchRank); the chosen sort only orders skills within the same tier.
      const ordered = rankByQuery(visible, query, (a, b) =>
        sortOrder === 'name' ? serverOrder.get(a) - serverOrder.get(b)
          : sortOrder === 'issues' ? severity(a) - severity(b) || score(a) - score(b) || (a.title || a.name).localeCompare(b.title || b.name)
            : sortOrder === 'synced' ? reach(syncFor(b)) - reach(syncFor(a)) || (a.title || a.name).localeCompare(b.title || b.name)
              : (b.revision ?? 0) - (a.revision ?? 0) || (a.title || a.name).localeCompare(b.title || b.name));
      const libraryRow = skill => {
        const key = skillKey(skill);
        const sync = syncFor(skill);
        const tags = (skill.tags ?? []).filter(tag => collection === 'system' && !allScope || !RESERVED_TAGS.has(slugify(tag)));
        const issues = targetIssues(skill, installed);
        const companions = skill.file_count ?? Object.keys(skill.supporting_files ?? {}).length;
        const project = skill.scope === 'project';
        const metadata = h('div', { class: 'library-meta' },
          h('div', { class: 'chips' },
            h('span', { class: 'doctor-score-chip', 'data-tone': Number.isFinite(scores[key]) ? doctorTone(scores[key]) : null },
              Number.isFinite(scores[key]) ? 'Doctor ' + scores[key] : 'Doctor —'),
            builtInBadge(skill, false), projectScopeBadge(skill)),
          h('div', { class: 'chips' }, listingCost(skill),
            companions > 0 && bundleBadge(companions, { paths: skill.supporting_paths ?? Object.keys(skill.supporting_files ?? {}) }),
            tags.map(tag => h('button', { type: 'button', class: 'chip skill-tag',
              'aria-label': 'Filter by #' + tag, 'aria-pressed': String(filters.tags.includes(slugify(tag))),
              onclick: event => { event.stopPropagation(); toggleTag(slugify(tag)); } }, '#' + tag))));
        const row = h('button', { type: 'button', class: 'result-button', 'data-control': 'row-' + key,
          'aria-label': skill.title || skill.name, onclick: () => {
            app.read(key);
          } },
          skillBadge(skill, appearanceFor(skill, snapshot.appearance),
            { tint: sync.synced[0] ?? sync.originals[0] ?? (skill.is_catalog_only ? 'catalog' : skill.source_category) }),
          h('span', { class: 'result-title' }, highlighted(skill.title || skill.name, query)),
          h('span', { class: 'result-description' }, highlighted(skill.instruction_match ?? skill.description ?? '', query)));
        const primary = h('div', { class: 'library-primary' }, row, metadata);
        // The tool a skill was adopted from keeps its original copy: shown as present, with a tooltip saying SkillDial leaves it alone.
        const syncLabel = id => project ? SYNC_NAMES[id] + ' · Project-only in ' + skill.project_targets[id].join(', ')
          : sync.originals.includes(id) ? originalLabel(id, sync.original(id))
          : (sync.issues.includes(id) ? 'Partially synced to ' : 'Synced to ') + SYNC_NAMES[id];
        const present = PROVIDER_ORDER.filter(id => project ? skill.project_targets?.[id]?.length
          : sync.originals.includes(id) || sync.synced.includes(id));
        const showPills = syncView && !project;
        const providers = h('div', { class: 'result-providers' + (present.length && !showPills ? ' provider-icons' : '') },
          cappedList(present, { max: 3, title: project ? 'Project providers' : 'Synced to', noun: 'more AI tools',
            render: id => h('span', { class: 'provider-badge' + (showPills ? ' sync-pill' + (sync.issues.includes(id) ? ' partial' : '') : '') +
                (sync.originals.includes(id) ? ' original' : ''),
              title: syncLabel(id), 'aria-label': syncLabel(id), 'data-synced-provider': id,
              ...(sync.originals.includes(id) ? { 'data-original-provider': id } : {}) },
              showPills ? h('span', { class: 'sync-dot', 'aria-hidden': 'true' }) : icon(id),
              h('span', { class: showPills ? '' : 'sr-only' }, PROVIDER_NAMES[id])),
            detail: id => [icon(id), h('span', {}, SYNC_NAMES[id]), sync.issues.includes(id) && h('span', { class: 'warning' }, ' · needs review'),
              sync.originals.includes(id) && h('span', { class: 'muted' }, sync.original(id) ? ' · original copy' : ' · own copy')] }),
          !project && !present.length && !issues.length && h('span', { class: 'result-status muted' }, sync.label));
        const exceptions = issues.map(issue => button(issue.label + (issue.state === 'missing' ? ' copy missing' : ' needs review') + ' →',
          () => app.review(skill.name, issue), 'quiet small warning', { 'data-control': 'review-' + issue.path }));
        const readOnly = skill.source_category === 'system';
        const detailThen = (control, action) => busy(control, async () => action(await api.detail(key)));
        const menu = h('details', { class: 'action-menu row-menu' },
          h('summary', { class: 'btn small icon-only', 'aria-label': 'More actions for ' + (skill.title || skill.name), title: 'More actions' }, icon('more')),
          h('div', { class: 'action-menu-list' },
            button([icon('copy'), 'Copy instructions only'], event => { menu.open = false; detailThen(event.currentTarget, detail => copy(detail.skill.instructions_markdown)); }, 'quiet small'),
            button([icon('copy'), 'Copy name'], () => { menu.open = false; copy(skill.name); }, 'quiet small'),
            issues[0] && button([icon('sync'), 'Review ' + issues[0].label], () => { menu.open = false; app.review(skill.name, issues[0]); }, 'quiet small'),
            !readOnly && !skill.is_catalog_only && Object.entries(SCOPES).filter(([scope]) => scope !== (skill.scope ?? 'global')).map(([scope, label]) =>
              button([icon(scope === 'project' ? 'projects' : scope === 'off' ? 'close' : 'sync'), 'Scope: ' + label], event => {
                menu.open = false;
                busy(event.currentTarget, () => applyScope(app, { names: [skill.name] }, scope));
              }, 'quiet small', { 'data-scope-action': scope }))));
        menu.addEventListener('focusout', event => { if (!menu.contains(event.relatedTarget)) menu.open = false; });
        menu.addEventListener('keydown', event => {
          if (event.key === 'Escape' && menu.open) { event.stopPropagation(); menu.open = false; menu.firstElementChild.focus(); }
        });
        const update = app.updates?.get(skill.name);
        const quick = h('div', { class: 'row-actions' },
          button([icon('copy')], event => busy(event.currentTarget, () => copySkillPrompt(app, key)), 'small icon-only',
            { 'aria-label': 'Copy skill prompt for ' + (skill.title || skill.name), title: 'Copy skill prompt' }),
          button([icon('open')], () => app.read(key), 'small icon-only',
            { 'aria-label': 'Open ' + (skill.title || skill.name), title: 'Open' }),
          !readOnly && button([icon('edit')], event => detailThen(event.currentTarget, detail => app.edit(detail, { clone: skill.is_catalog_only })),
            'small icon-only', { 'aria-label': (skill.is_catalog_only ? 'Clone ' : 'Edit ') + (skill.title || skill.name),
              title: skill.is_catalog_only ? 'Clone to My Skills' : 'Edit' }),
          menu);
        const updateBadge = update && button([icon('sync'), 'Update'], () => reviewUpdate(app, skill), 'small update-badge',
          { title: update.repo + ' has a newer version', 'aria-label': 'Review the upstream update for ' + (skill.title || skill.name) });
        // In Select mode every row keeps a checkbox column; skills that cannot be changed keep an empty slot, so rows stay aligned.
        const pick = selecting && (selectable(skill)
          ? h('input', { type: 'checkbox', class: 'row-pick', checked: selected.has(skill.name), 'data-select-skill': skill.name,
            'aria-label': 'Select ' + (skill.title || skill.name), onchange: event => {
              if (event.target.checked) selected.add(skill.name); else selected.delete(skill.name);
              renderSelectBar();
            } })
          : h('span', { class: 'row-pick row-pick-spacer', 'aria-hidden': 'true', title: 'SkillDial’s own and built-in skills are not part of bulk actions' }));
        return h('li', { class: 'result-row library-row' + (selecting ? ' selecting' : '') }, pick, primary,
          h('div', { class: 'library-row-status' }, updateBadge, (!project || present.length > 0) && providers, exceptions), quick);
      };
      selectableVisible = ordered.filter(selectable).map(skill => skill.name);
      const list = h('ul', { class: 'results library-cards' }, ordered.slice(0, limit).map(libraryRow));
      // Templates stay out of provider sync (they would cost context in every chat): say so once above the list.
      const templateNote = collection === 'template' && !allScope && h('p', { class: 'collection-note', 'data-template-note': '' }, icon('info'),
        'Templates are starter blueprints: they are not synced to your AI tools until you add one to My Skills (Clone) or turn on its sync.');
      results.replaceChildren(...[templateNote, list].filter(Boolean));
      // More rows load automatically as the list scrolls; the sentinel button keeps this reachable by keyboard.
      autoLoadMore(results, visible.length, () => limit, more => {
        const index = limit;
        limit += more;
        list.append(...ordered.slice(index, limit).map(libraryRow));
        return index;
      }, list, 'skills');
    }
    if (state !== 'ready' || !visible.length) selectableVisible = [];
    renderSelectBar();
    if (focused) root.querySelector('[data-control="' + CSS.escape(focused) + '"]')?.focus({ preventScroll: true });
  }

  render();
  return {
    update(data) {
      snapshot = data;
      loadScores();
      budget.refresh();
      for (const name of [...selected]) if (!data.skills.some(skill => skill.name === name && selectable(skill))) selected.delete(name);
      installed = installedProviders(data.providers);
      health = new WeakMap();
      if (filters.provider && !installed.includes(filters.provider)) filters.provider = '';
      if (query) { clearTimeout(searchTimer); loadMatches(); }
      else { matches = snapshot.skills; state = 'ready'; render(); }
    },
    error(message) { state = 'error'; problem = message; render(); },
    focusSearch() { search.focus(); search.select(); },
    remember(key) { selectedKey = key; savedScroll = window.scrollY; },
    restore(key) {
      if (!selectedKey || key !== selectedKey) return;
      window.scrollTo(0, savedScroll);
      root.querySelector('[data-control="' + CSS.escape('row-' + selectedKey) + '"]')?.focus({ preventScroll: true });
      selectedKey = undefined;
    },
    get query() { return query; }
  };
}


function showTagManager(app, initialTags, onUsage) {
  const body = h('div', { class: 'stack' });
  const input = h('input', { spellcheck: 'false', class: 'input', placeholder: 'New tag name', 'aria-label': 'New tag' });
  const outcome = h('div', { role: 'status' });
  const list = h('div', { class: 'stack' });
  let tags = initialTags;
  const search = h('input', { class: 'input', type: 'search', placeholder: 'Find a tag', 'aria-label': 'Search tags',
    oninput: () => render(tags) });
  const refresh = async () => {
    render(await api.tags());
    app.refresh();
  };
  const create = button('Create tag', () => busy(create, async () => {
    const response = await api.createTag(tagSlug(input.value));
    input.value = '';
    outcome.textContent = '#' + response.tag + ' saved.';
    await refresh();
  }, error => outcome.replaceChildren(errorText(error.message))));
  body.append(h('div', { class: 'tag-create' }, input, create), search, outcome, list);
  function render(values) {
    tags = values;
    const visible = tags.filter(item => item.tag.includes(search.value.trim().toLowerCase()));
    list.replaceChildren(...visible.map(({ tag, skill_count: count }) => h('div', { class: 'tag-row' },
      h('span', { title: '#' + tag }, '#' + tag),
      button(count + (count === 1 ? ' skill' : ' skills'), () => { manager.close(); onUsage(tag); }, 'quiet small', {
        'aria-label': 'Show skills tagged ' + tag
      }),
      h('div', { class: 'actions' },
        button([icon('edit'), 'Rename'], () => {
          const editor = h('input', { spellcheck: 'false', class: 'input', value: tag, autofocus: true });
          const feedback = h('div');
          const save = button('Rename tag', () => busy(save, async () => {
            const next = tagSlug(editor.value);
            if (next === tag) { dialog.close(); return; }
            const existing = tags.find(item => item.tag === next);
            const following = await subscribersOf(tag);
            const projectsNote = following.length ? ' Projects that auto-sync #' + tag + ' (' + following.map(item => item.name).join(', ') + ') follow #' + next + ' instead.' : '';
            if (!await confirmAction(existing ? 'Merge tags' : 'Rename tag', (existing
              ? 'Move #' + tag + ' to #' + next + ' on ' + count + ' skills. #' + next + ' already has ' + existing.skill_count + ' skills.'
              : 'Rename #' + tag + ' to #' + next + ' on ' + count + ' skills.') + projectsNote, existing ? 'Merge tags' : 'Rename tag', false)) return;
            const result = await api.renameTag(tag, next);
            dialog.close();
            await after(result);
          }, error => feedback.replaceChildren(errorText(error.message))), 'primary');
          const dialog = modal('Rename #' + tag, [field('New tag name', editor), feedback], save);
        }, 'small', { 'aria-label': 'Rename #' + tag }),
        button('Delete', async () => {
          const following = await subscribersOf(tag);
          const pin = following.length ? await confirmDeleteFollowed(tag, count, following) : await confirmAction('Delete #' + tag, 'Remove this tag from ' + count + ' skills?', 'Delete tag');
          if (pin === false) return;
          try {
            // Pinning first: those skills become hand-picked in each project, so deleting the tag removes nothing there.
            if (pin === 'pin') for (const project of following) {
              const viaTag = Object.entries(project.delivered_by ?? {}).filter(([, reasons]) => reasons.includes('#' + tag)).map(([key]) => key);
              await api.updateWorkspace(project.id, { skills: [...new Set([...project.skills, ...viaTag])] });
            }
            await after(await api.deleteTag(tag));
          } catch (error) { outcome.replaceChildren(errorText(error.message)); }
        }, 'small danger', { 'aria-label': 'Delete #' + tag })))));
  }
  async function subscribersOf(tag) {
    try { return (await api.workspaces()).workspaces.filter(project => !project.follows && (project.tags ?? []).includes(tag)); }
    catch { return []; }
  }
  /** Resolves 'pin' (keep the skills in the projects), true (delete and let them leave) or false (cancel). */
  function confirmDeleteFollowed(tag, count, following) {
    return new Promise(resolve => {
      let answer = false;
      const keep = h('input', { type: 'checkbox', checked: true, 'data-pin-followed': '' });
      const cancel = button('Cancel', () => dialog.close(), '', { autofocus: true });
      const accept = button('Delete tag', () => { answer = keep.checked ? 'pin' : true; dialog.close(); }, 'danger');
      const dialog = modal('Delete #' + tag, [
        h('p', {}, 'Remove this tag from ' + count + (count === 1 ? ' skill' : ' skills') + '?'),
        h('p', {}, (following.length === 1 ? 'The project ' : 'The projects ') + following.map(item => item.name).join(', ') +
          ' auto-sync #' + tag + '. Without the tag, its skills stop syncing there.'),
        h('label', { class: 'checkbox-row' }, keep, ' Keep these skills in ' + (following.length === 1 ? 'that project' : 'those projects') + ' (add them by hand)')],
      [cancel, accept]);
      dialog.dataset.deleteFollowedTag = '';
      dialog.addEventListener('close', () => resolve(answer), { once: true });
    });
  }
  async function after(result) {
    outcome.replaceChildren(h('p', {}, result.updated_skills + ' skills updated.' +
      (result.projects?.length ? ' Auto-sync updated in ' + result.projects.join(', ') + '.' : '')));
    if (result.undo_id) {
      const undo = button('Undo', () => busy(undo, async () => {
        await api.undoTag(result.undo_id);
        outcome.textContent = 'Tag change undone.';
        await refresh();
      }, error => notify(error.message)), 'small');
      outcome.append(undo);
    }
    await refresh();
  }
  render(initialTags);
  const manager = modal('Manage tags', body);
  manager.classList.add('tag-manager');
}

/** Keep the first project visible and disclose the complete list on demand. */
export function projectScopeBadge(skill) {
  if (skill.is_catalog_only || !skill.scope || skill.scope === 'global') return null;
  if (skill.scope === 'off') return scopeBadge(skill);
  const projects = skill.projects ?? [];
  return h('span', { class: 'project-identity' },
    cappedList(projects.length ? projects : ['Unassigned'], { max: 1, title: 'Projects', noun: 'more projects',
      render: name => h('span', { class: 'scope-badge project-scope-badge', 'data-scope': 'project',
        'data-project-scope': '', 'data-unassigned': projects.length ? null : '', title: name }, 'Project-only · ' + name),
      detail: name => name }));
}

function listingCost(skill) {
  const project = skill.scope === 'project';
  const costs = project ? skill.project_provider_tokens : skill.provider_tokens;
  if (!costs) return skill.always_loaded_tokens > 0
    ? h('span', { class: 'chip token-chip' }, '~' + skill.always_loaded_tokens + ' tokens before formatting') : null;
  if (!(costs.claude || costs.gemini || costs.codex)) return null;
  return h('span', { class: 'token-chip', 'data-project-cost': project, title: project
    ? 'Estimated description tokens per chat only in linked projects using each provider. Zero global cost.'
    : 'Estimated global tokens per chat. Gemini includes Antigravity.' },
    project && h('small', {}, 'In project'),
    PROVIDER_ORDER.map(id => h('span', { class: 'chip' }, PROVIDER_NAMES[id] + ' ' + (costs[id] ? '~' + costs[id] : '0'))));
}

/** "Built-in" chip and always-loaded token cost for SkillDial's own protocol skill (read-only, updated with SkillDial releases). */
export function builtInBadge(skill, includeCost = true) {
  if (!isBuiltInProtocol(skill)) return null;
  return [h('span', { class: 'builtin-badge', 'data-builtin': '', title: 'Ships with SkillDial. Read-only and protected from deletion; SkillDial updates it with new releases.' }, 'Built-in'),
    includeCost && listingCost(skill)];
}
