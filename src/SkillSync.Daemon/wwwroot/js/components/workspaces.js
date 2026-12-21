import { api } from '../api.js';
import { Latest, rankByQuery, skillKey, tagSlug } from '../state.js';
import { icon } from '../icons.js';
import { h, button, heading, field, modal, busy, notify, errorText, confirmAction, copy, fill, relativeTime } from '../ui.js';
import { applyScope } from './libraryHealth.js';
import { appearanceFor, skillBadge } from '../skillBadge.js';

/**
 * Projects: give a repository its own skill set. SkillDial writes the chosen skills into the project's
 * .claude/skills, .agents/skills and .gemini/skills folders and keeps them current. Cursor and Copilot read those folders.
 * A project can also follow tags (2.1): every skill with a followed tag is delivered, including skills tagged later.
 * A project can have several directories (2.2): each linked folder gets the same selection and keeps its own folder settings.
 */
const tagsOf = skill => (skill.tags ?? []).map(tag => String(tag).trim().toLowerCase()).filter(Boolean);
const canFollow = skill => !skill.is_catalog_only && skill.source_category !== 'system';
const plural = (count, one, many) => count + ' ' + (count === 1 ? one : many);
const folderName = path => String(path).split(/[\\/]/).filter(Boolean).at(-1) ?? path;
const isMissing = item => !!item.folder_state && item.folder_state !== 'ok';
export function createWorkspaces(root, app) {
  const jobs = new Latest();
  let data = { workspaces: [], targets: [] };
  let selectedId = null;
  // Set when a project was just added, so its detail opens the + Add skills dialog once.
  let openPickerFor = null;
  // The Directories panel starts folded to its one-line bar; opening it stays open while the screen is in use.
  let directoriesOpen = false;
  const body = h('div', { class: 'stack' });
  const add = button([icon('plus'), 'Add project'], () => addProject(), 'primary');
  root.append(heading('Projects', h('div', { class: 'actions' }, add), [
    h('p', { class: 'muted page-subtitle', 'data-projects-subtitle': '' }, 'Folders that get their own skills: pick skills, or subscribe to tags so new ones arrive automatically.'),
    h('p', { class: 'muted', 'data-umbrella-note': '' }, 'Tip: for a folder that groups several projects (such as client-projects), add the umbrella folder once and turn on ' +
      'Umbrella folder: SkillDial then writes the skills into each project inside it, so IDE tools that stop at a project’s own .git still see them.')]),
  body);

  // Linked directories are records that follow a primary: the list shows projects, the detail lists their directories.
  const projects = () => data.workspaces.filter(item => !item.follows);
  const directoriesOf = project => [project, ...data.workspaces.filter(item => item.follows === project.id)];
  const rootOf = id => data.workspaces.find(item => item.id === id)?.follows ?? id;

  async function load(focusId) {
    const job = jobs.begin();
    if (!data.workspaces.length) body.replaceChildren(h('p', { role: 'status' }, 'Loading projects…'));
    try {
      const next = await api.workspaces(job.signal);
      if (!job.current()) return;
      data = next;
      if (focusId) selectedId = focusId;
      if (selectedId) selectedId = rootOf(selectedId);
      if (!projects().some(item => item.id === selectedId)) selectedId = projects()[0]?.id ?? null;
      render();
    } catch (error) {
      if (job.current()) body.replaceChildren(errorText(error.message), button('Retry', () => load()));
    }
  }

  function render() {
    // The empty state has its own button, so the header one would be a duplicate.
    add.hidden = !data.workspaces.length;
    if (!data.workspaces.length) {
      body.replaceChildren(h('div', { class: 'empty workspaces-empty' }, icon('library'),
        h('h2', {}, 'No projects yet'),
        h('p', { class: 'muted' }, 'Add a project folder, choose the skills it needs, and SkillDial writes them into ' +
          '.claude/skills, .agents/skills and .gemini/skills inside that project, which Cursor and Copilot also read. ' +
          'Niche packs work best as Project-only skills: they stay out of your other chats and appear only here.'),
        button([icon('plus'), 'Add your first project'], () => addProject(), 'primary')));
      return;
    }
    const list = h('nav', { class: 'workspace-list', 'aria-label': 'Projects' }, projects().map(item => {
      const directories = directoriesOf(item);
      return h('button', { type: 'button', class: 'workspace-tab', 'aria-pressed': String(item.id === selectedId), 'data-workspace': item.id,
        onclick: () => { selectedId = item.id; render(); } },
        h('strong', {}, item.name),
        h('small', { class: 'muted' }, plural((item.delivered ?? item.skills).length, 'skill', 'skills') +
          (item.tags?.length ? ' · ' + item.tags.map(tag => '#' + tag).join(' ') : '') +
          (directories.length > 1 ? ' · ' + plural(directories.length, 'directory', 'directories')
            : item.umbrella ? ' · umbrella, ' + plural(item.children?.length ?? 0, 'subfolder', 'subfolders') : '') +
          (directories.some(isMissing) ? ' · folder missing' : directories.some(dir => dir.issues.length) ? ' · needs attention' : '')));
    }));
    const current = projects().find(item => item.id === selectedId);
    body.replaceChildren(h('div', { class: 'workspace-layout' }, list, current ? detail(current) : null));
  }

  function detail(workspace) {
    const feedback = h('div', { role: 'status' });
    const library = app.snapshot.skills.filter(skill => skill.source_category !== 'system' || skill.name === '00-skilldial-bootstrap')
      .sort((a, b) => (a.title || a.name).localeCompare(b.title || b.name));
    const byKey = new Map(library.map(skill => [skillKey(skill), skill]));
    // Hand-picked skills, followed tags and skills excluded from those tags: the three things Save & sync writes.
    const chosen = new Set(workspace.skills);
    const followed = new Set(workspace.tags ?? []);
    const excluded = new Set(workspace.exclude ?? []);
    const targets = new Set(workspace.targets);
    let keepLocal = workspace.keep_local !== false;
    // Umbrella mode is per directory; skills, tags, exclusions and targets are the project's.
    const directories = directoriesOf(workspace);
    const multi = directories.length > 1;
    const umbrellas = new Map(directories.map(dir => [dir.id, dir.umbrella === true]));
    let bulk = null;
    let refreshDialog = null;
    const isGlobal = skill => (skill.always_loaded_tokens ?? 0) > 0;
    // What the project received at the last sync, and why ("manual", "#tag").
    const saved = new Set(workspace.delivered ?? workspace.skills);
    const savedVia = workspace.delivered_by ?? {};
    const servedGlobal = new Set(workspace.also_global ?? []);
    const servedByUmbrella = new Set(workspace.served_by_umbrella ?? []);
    // Skills an umbrella above this folder already writes here: shown for context, managed on the umbrella.
    const fromUmbrella = (workspace.shared_with ?? []).filter(item => item.relation === 'umbrella');
    const subprojects = (workspace.shared_with ?? []).filter(item => item.relation === 'subfolder_project');
    const umbrellaFor = key => fromUmbrella.find(parent => parent.skills.includes(key));
    const count = h('span', { class: 'muted workspace-count' });
    const activeList = h('ul', { class: 'workspace-cards', 'data-active-skills': '' });
    const activeSearch = h('input', { class: 'input', type: 'search', placeholder: 'Search active skills', 'data-active-search': '',
      'aria-label': 'Search skills active in ' + workspace.name });
    const tagFilter = h('select', { class: 'select', 'aria-label': 'Filter active skills by tag', 'data-active-tag': '' });
    const autoSync = h('div', { class: 'autosync', 'data-autosync': '' });
    const sameSet = (a, b) => [...a].sort().join() === [...b].sort().join();
    // Followed tags that deliver a skill right now (with the pending, unsaved choices).
    const viaTags = skill => canFollow(skill) ? tagsOf(skill).filter(tag => followed.has(tag)) : [];
    const deliveredByTags = key => { const skill = byKey.get(key); return !!skill && viaTags(skill).length > 0 && !excluded.has(key); };
    const isActive = key => chosen.has(key) || deliveredByTags(key);
    const current = () => new Set([...chosen, ...library.map(skillKey).filter(deliveredByTags)]);
    const dirty = () => {
      const changed = !sameSet(chosen, workspace.skills) || !sameSet(followed, workspace.tags ?? []) || !sameSet(excluded, workspace.exclude ?? []) ||
        !sameSet(targets, workspace.targets) || keepLocal !== (workspace.keep_local !== false) ||
        directories.some(dir => umbrellas.get(dir.id) !== (dir.umbrella === true));
      save.disabled = !changed;
      bulk?.refresh();
      const now = current();
      const pending = [...now].filter(key => !saved.has(key)).length + [...saved].filter(key => !now.has(key)).length +
        (sameSet(followed, workspace.tags ?? []) ? 0 : 1);
      count.textContent = plural(now.size, 'skill', 'skills') + (pending ? ' · ' + plural(pending, 'unsaved change', 'unsaved changes') : '');
      foot.dataset.pending = String(changed);
    };
    const scopeOf = skill => skill.is_catalog_only ? 'template' : skill.scope ?? 'global';
    const SCOPE_TEXT = { global: 'Global', project: 'Project-only', off: 'Off', template: 'Built-in template' };
    const SCOPE_TITLE = {
      global: 'Synced to every AI tool’s global folder and loaded in every chat, so this project already has it.',
      project: 'Only written into projects that choose it. Costs nothing in other chats.',
      off: 'Turned off: SkillDial does not write it anywhere until it is set to Project-only or Global.',
      template: 'A built-in starter. Adding it here writes a copy into this project only.'
    };
    const scopeChip = skill => h('span', { class: 'scope-badge', 'data-scope': scopeOf(skill), title: SCOPE_TITLE[scopeOf(skill)] }, SCOPE_TEXT[scopeOf(skill)]);
    const changed = () => { renderSkills(); renderAutoSync(); refreshDialog?.(); dirty(); };
    const toggle = (key, on) => {
      if (on) { chosen.add(key); excluded.delete(key); } else chosen.delete(key);
      changed();
    };
    const follow = (tag, on) => { if (on) followed.add(tag); else followed.delete(tag); changed(); };
    const label = skill => skill.title || skill.name;
    const matches = (skill, query) => {
      if (!query) return true;
      const text = (label(skill) + ' ' + skill.name + ' ' + (skill.description ?? '') + ' ' + (skill.when_to_use ?? '') + ' ' +
        (skill.tags ?? []).join(' ')).toLowerCase();
      return text.includes(query) || query.split(/\s+/).every(term => text.includes(term));
    };

    // Remove on a skill a followed tag delivers: stop following the tag, or exclude just this skill.
    function removeTagged(skill, tags) {
      const key = skillKey(skill);
      const choices = tags.map(tag => {
        const affected = library.filter(other => canFollow(other) && tagsOf(other).includes(tag) && isActive(skillKey(other))).length;
        return button('Stop syncing #' + tag + ' (removes ' + plural(affected, 'skill', 'skills') + ')', () => { dialog.close(); follow(tag, false); },
          '', { 'data-unfollow-tag': tag });
      });
      const exclude = button('Exclude only this skill', () => { dialog.close(); chosen.delete(key); excluded.add(key); changed(); }, 'primary',
        { 'data-exclude-skill': key });
      const dialog = modal('Remove ' + label(skill), [
        h('p', {}, label(skill) + ' reaches ' + workspace.name + ' because the project follows ' + tags.map(tag => '#' + tag).join(' and ') + '.'),
        h('p', { class: 'muted' }, 'Stop syncing a tag to remove all of its skills, or exclude just this one: the tag keeps syncing everything else, now and in the future.')],
      [...choices, exclude]);
      dialog.dataset.removeTaggedDialog = '';
    }

    // One active skill as a compact card: what it is, how it got here, where it is served from, and a real Remove button.
    function card(skill) {
      const key = skillKey(skill);
      const active = isActive(key);
      const isNew = active && !saved.has(key);
      const leaving = !active;
      const global = !skill.is_catalog_only && isGlobal(skill);
      const parent = !global && (servedByUmbrella.has(key) ? umbrellaFor(key) : null);
      const tags = viaTags(skill);
      const viaTagNow = tags.length > 0 && !excluded.has(key);
      const keep = () => {
        if (excluded.has(key)) { excluded.delete(key); changed(); return; }
        const before = (savedVia[key] ?? []).filter(reason => reason.startsWith('#')).map(reason => reason.slice(1));
        if (workspace.skills.includes(key) || !before.length) toggle(key, true);
        else { before.forEach(tag => followed.add(tag)); changed(); }
      };
      // Hand-picked first: removing that leaves the skill delivered by its tag; the next Remove offers the tag choices.
      const remove = () => chosen.has(key) ? toggle(key, false) : removeTagged(skill, tags);
      return h('li', { class: 'workspace-card' + (leaving ? ' is-leaving' : ''), 'data-row-skill': key },
        h('div', { class: 'workspace-card-head' },
          skillBadge(skill, appearanceFor(skill, app.snapshot.appearance), { className: 'small' }),
          h('div', { class: 'workspace-skill-text' }, h('strong', {}, label(skill),
            skill.is_catalog_only && h('small', { class: 'muted' }, ' · ' + (skill.origin_provider || 'Built-in'))),
            h('small', { class: 'muted' }, skill.description ?? '')),
          leaving
            ? button('Keep', keep, 'small', { 'data-keep-skill': key })
            : button([icon('close'), 'Remove'], remove, 'small workspace-remove',
              { 'aria-label': 'Remove ' + label(skill) + ' from ' + workspace.name, 'data-remove-skill': key })),
        h('div', { class: 'workspace-card-meta' }, scopeChip(skill),
          viaTagNow && tags.map(tag => h('span', { class: 'via-badge', 'data-via-tag': tag,
            title: 'Synced automatically because this project follows #' + tag + '.' }, 'via #' + tag)),
          chosen.has(key) && h('span', { class: 'via-badge manual', 'data-manual': key, title: 'Added to this project by hand.' }, 'Added manually'),
          isNew && h('span', { class: 'state-badge', 'data-state': 'new' }, 'New · Save & sync to apply'),
          leaving && h('span', { class: 'state-badge', 'data-state': 'leaving' }, excluded.has(key) ? 'Excluded · will be removed' : 'Will be removed'),
          parent && h('span', { class: 'state-badge', 'data-state': 'inherited', 'data-served-umbrella': key,
            title: 'The umbrella project ' + parent.name + ' already writes this skill into this folder, so it is synced once, from there.' },
            'Served by umbrella · ' + parent.name),
          flags(skill, global)));
    }

    // A Global skill is served from the tools' global folders, so SkillDial writes no project copy. Offer the two fixes.
    function flags(skill, global) {
      const key = skillKey(skill);
      const off = isActive(key) && skill.scope === 'off';
      if (!(global && isActive(key)) && !off) return null;
      return h('div', { class: 'workspace-skill-flags' },
        global && h('span', { class: 'redundant-badge', 'data-redundant': skill.name, 'data-served-global': key,
          title: 'Global skills load in every chat from the tools’ global folders, so SkillDial writes no second copy into this project.' }, 'Served from Global'),
        global && button('Make Project-only', event => busy(event.currentTarget, async () => {
          await applyScope(app, { names: [skill.name] }, 'project');
          await load(workspace.id);
        }), 'small', { 'data-make-project-only': skill.name, title: 'Load it only in projects that choose it' }),
        off && h('span', { class: 'redundant-badge' }, 'Off — not written'),
        off && button('Set to Project-only', event => busy(event.currentTarget, async () => {
          await applyScope(app, { names: [skill.name] }, 'project');
          await load(workspace.id);
        }), 'small'));
    }

    // Auto-sync tags: the project's subscriptions, right under its name, with + Add tag and the excluded skills.
    function renderAutoSync() {
      const known = [...new Set(library.filter(canFollow).flatMap(tagsOf))].sort();
      const counts = tag => library.filter(skill => canFollow(skill) && tagsOf(skill).includes(tag)).length;
      const chips = [...followed].sort().map(tag => h('span', { class: 'chip tag-chip autosync-chip', 'data-followed-tag': tag },
        '#' + tag, h('small', { class: 'muted', title: plural(counts(tag), 'skill has', 'skills have') + ' this tag' }, ' · ' + plural(counts(tag), 'skill', 'skills')),
        button([icon('close')], () => follow(tag, false), 'small icon-only quiet',
          { 'aria-label': 'Stop syncing #' + tag + ' to ' + workspace.name, title: 'Stop syncing #' + tag, 'data-unfollow': tag })));
      const listId = 'autosync-tags-' + workspace.id;
      const input = h('input', { spellcheck: 'false', class: 'input autosync-input', type: 'text', list: listId, placeholder: 'Tag name', 'aria-label': 'Tag to sync automatically',
        'data-follow-input': '', hidden: true });
      const options = h('datalist', { id: listId }, known.filter(tag => !followed.has(tag)).map(tag => h('option', { value: tag }, '#' + tag + ' · ' + plural(counts(tag), 'skill', 'skills'))));
      const commit = () => {
        const text = input.value.replace(/^#/, '').trim();
        if (!text) { input.hidden = true; addTag.hidden = false; return; }
        try { follow(tagSlug(text), true); } catch (error) { notify(error.message, { tone: 'error' }); }
      };
      input.addEventListener('keydown', event => {
        if (event.key === 'Enter') { event.preventDefault(); commit(); }
        if (event.key === 'Escape') { event.preventDefault(); input.value = ''; commit(); }
      });
      input.addEventListener('change', () => { if (known.includes(input.value.replace(/^#/, '').trim().toLowerCase())) commit(); });
      const addTag = button([icon('plus'), 'Add tag'], () => { addTag.hidden = true; input.hidden = false; input.focus(); }, 'small', { 'data-add-followed-tag': '' });
      const stale = [...excluded].filter(key => { const skill = byKey.get(key); return skill && viaTags(skill).length > 0; });
      fill(autoSync,
        h('div', { class: 'autosync-head' }, h('strong', {}, 'Auto-sync tags'),
          h('small', { class: 'muted' }, 'Any skill with these tags syncs here automatically, now and in the future.')),
        h('div', { class: 'chips autosync-chips' }, chips, input, options, addTag),
        !followed.size && h('small', { class: 'muted autosync-empty' }, 'No tags yet. Add one to keep this project in step with a tag, such as #backend.'),
        stale.length > 0 && h('details', { class: 'autosync-excluded', 'data-excluded': '' },
          h('summary', {}, plural(stale.length, 'skill excluded', 'skills excluded') + ' from auto-sync'),
          h('ul', {}, stale.map(key => h('li', {}, h('span', {}, label(byKey.get(key))),
            button('Restore', () => { excluded.delete(key); changed(); }, 'small quiet', { 'data-restore-skill': key }))))));
    }

    function renderTagOptions(active) {
      const value = tagFilter.value;
      const tags = [...new Set(active.flatMap(tagsOf))].sort();
      tagFilter.replaceChildren(h('option', { value: '' }, 'All tags'), ...tags.map(tag => h('option', { value: tag }, '#' + tag)));
      tagFilter.value = tags.includes(value) ? value : '';
      tagFilter.hidden = tags.length === 0;
    }

    function renderSkills() {
      const activeKeys = [...new Set([...saved, ...current()])];
      const active = activeKeys.map(key => byKey.get(key)).filter(Boolean).sort((a, b) => label(a).localeCompare(label(b)));
      renderTagOptions(active);
      const query = activeSearch.value.trim().toLowerCase();
      const tag = tagFilter.value;
      const visible = rankByQuery(active.filter(skill => matches(skill, query) && (!tag || tagsOf(skill).includes(tag))), query);
      const inherited = fromUmbrella.flatMap(parent => parent.skills.filter(key => !isActive(key)).map(key => ({ key, parent, skill: byKey.get(key) })))
        .filter(({ skill, key }) => (!query || (skill ? matches(skill, query) : key.includes(query))) && (!tag || (skill && tagsOf(skill).includes(tag))));
      activeList.replaceChildren(
        ...visible.map(card),
        ...workspace.missing_skills.map(missing => h('li', { class: 'workspace-card warning' }, missing + ' is no longer in your library.')),
        ...inherited.map(({ key, parent, skill }) => h('li', { class: 'workspace-card is-inherited', 'data-inherited-skill': key },
          h('div', { class: 'workspace-card-head' },
            skill ? skillBadge(skill, appearanceFor(skill, app.snapshot.appearance), { className: 'small' }) : h('span'),
            h('div', { class: 'workspace-skill-text' }, h('strong', {}, skill?.title || key), h('small', { class: 'muted' }, skill?.description ?? ''))),
          h('div', { class: 'workspace-card-meta' }, h('span', { class: 'state-badge', 'data-state': 'inherited',
            title: 'Written into this folder by the umbrella project ' + parent.name + '. Change it there.' }, 'From umbrella · ' + parent.name)))));
      if (!activeList.children.length) activeList.append(h('li', { class: 'workspace-empty-note muted' }, active.length || inherited.length
        ? 'No active skill matches this search.'
        : 'No skills in this project yet. Use + Add skills to choose some, or add a tag above to sync its skills automatically.'));
      activeSearch.closest('.workspace-active-tools')?.toggleAttribute('hidden', active.length + inherited.length < 2);
    }

    // + Add skills: the rest of the library in a dialog, so adding never means scrolling past every active skill.
    function openAddSkills() {
      const search = h('input', { class: 'input', type: 'search', placeholder: 'Search the library', autofocus: true,
        'aria-label': 'Search skills to add to ' + workspace.name });
      const scopeFilter = h('select', { class: 'select', 'aria-label': 'Filter by scope', 'data-scope-filter': '' },
        [['', 'Any scope'], ['project', 'Project-only'], ['off', 'Off'], ['global', 'Global'], ['template', 'Built-in templates']]
          .map(([value, text]) => h('option', { value }, text)));
      const list = h('ul', { class: 'workspace-skills workspace-available', 'data-available-skills': '' });
      const summary = h('small', { class: 'muted', role: 'status', 'data-add-summary': '' });
      const row = skill => {
        const key = skillKey(skill);
        const global = !skill.is_catalog_only && isGlobal(skill);
        return h('li', { class: 'workspace-row' + (global ? ' is-global' : ''), 'data-row-skill': key },
          h('div', { class: 'workspace-skill' },
            skillBadge(skill, appearanceFor(skill, app.snapshot.appearance), { className: 'small' }),
            h('span', { class: 'workspace-skill-text' }, h('strong', {}, label(skill),
              skill.is_catalog_only && h('small', { class: 'muted' }, ' · ' + (skill.origin_provider || 'Built-in'))),
              h('small', { class: 'muted' }, skill.description ?? ''))),
          h('div', { class: 'workspace-row-meta' }, scopeChip(skill),
            global && h('span', { class: 'state-badge', 'data-state': 'global', 'data-already-global': key,
              title: 'Global skills already load in every chat, including this project. Adding it here writes no copy.' }, 'Already active everywhere'),
            button(global ? 'Add anyway' : [icon('plus'), 'Add'], () => toggle(key, true), global ? 'small quiet' : 'small workspace-add-button',
              { 'aria-label': 'Add ' + label(skill) + ' to ' + workspace.name, 'data-add-skill': key })));
      };
      const render = () => {
        const activeKeys = new Set([...saved, ...current()]);
        const query = search.value.trim().toLowerCase();
        const wanted = scopeFilter.value;
        const order = { project: 0, off: 1, template: 2, global: 3 };
        const rest = library.filter(skill => !activeKeys.has(skillKey(skill)));
        const visible = rankByQuery(rest.filter(skill => (!wanted || scopeOf(skill) === wanted) && matches(skill, query)), query,
          (a, b) => order[scopeOf(a)] - order[scopeOf(b)] || label(a).localeCompare(label(b)));
        list.replaceChildren(...visible.map(row));
        if (!visible.length) list.append(h('li', { class: 'workspace-empty-note muted' }, rest.length ? 'No skills match this search.' : 'Every library skill is already in this project.'));
        const added = [...current()].filter(key => !saved.has(key)).length;
        summary.textContent = rest.length + ' in the library' + (added ? ' · ' + plural(added, 'skill', 'skills') + ' added, not saved yet' : '');
      };
      search.addEventListener('input', render);
      scopeFilter.addEventListener('change', render);
      bulk = bulkPicker(library, { chosen, followed, excluded }, changed);
      const saveNow = button([icon('check'), 'Save & sync'], () => { dialog.close(); save.click(); }, 'primary', { 'data-add-save': '' });
      const dialog = modal('Add skills to ' + workspace.name, [
        bulk?.node ?? '',
        h('div', { class: 'workspace-add-filters' }, search, scopeFilter),
        h('small', { class: 'field-help' }, 'Project-only skills are listed first. Global skills already load in every chat, so this project has them without adding.'),
        list], [summary, button('Done', () => dialog.close(), '', { 'data-add-done': '' }), saveNow]);
      dialog.classList.add('workspace-add-dialog');
      dialog.dataset.addSkillsDialog = '';
      refreshDialog = render;
      dialog.addEventListener('close', () => { bulk = null; refreshDialog = null; }, { once: true });
      render();
      search.focus();
    }

    activeSearch.addEventListener('input', renderSkills);
    tagFilter.addEventListener('change', renderSkills);
    const targetBoxes = h('div', { class: 'workspace-targets', role: 'group', 'aria-label': 'Project folders to write' },
      data.targets.map(target => h('label', { class: 'chip-toggle' },
        h('input', { type: 'checkbox', checked: targets.has(target.id), 'data-target': target.id,
          onchange: event => { if (event.target.checked) targets.add(target.id); else targets.delete(target.id); dirty(); } }),
        target.label)));
    const redundantAll = library.filter(skill => servedGlobal.has(skillKey(skill)) && !skill.is_catalog_only);
    const fixAll = redundantAll.length > 1 && button('Make all ' + redundantAll.length + ' Project-only', event => busy(event.currentTarget, async () => {
      await applyScope(app, { names: redundantAll.map(skill => skill.name) }, 'project');
      await load(workspace.id);
    }), 'small primary', { 'data-fix-all-redundant': '' });
    const gitRepo = directories.some(dir => dir.git_repo);
    const keepLocalBox = h('input', { type: 'checkbox', checked: keepLocal, disabled: !gitRepo, 'data-keep-local': '',
      onchange: event => { keepLocal = event.target.checked; dirty(); } });
    const save = button([icon('check'), 'Save & sync project'], () => busy(save, async () => {
      const next = await api.updateWorkspace(workspace.id, { skills: [...chosen], targets: [...targets], keep_local: keepLocal,
        umbrella: umbrellas.get(workspace.id), tags: [...followed].sort(), exclude: [...excluded].sort() });
      // The primary's save already wrote the selection into every directory; the others only need their own folder settings.
      const keepChanged = keepLocal !== (workspace.keep_local !== false);
      for (const dir of directories.slice(1)) {
        const change = {};
        if (umbrellas.get(dir.id) !== (dir.umbrella === true)) change.umbrella = umbrellas.get(dir.id);
        if (keepChanged && keepLocal !== (dir.keep_local !== false)) change.keep_local = keepLocal;
        if (Object.keys(change).length) await api.updateWorkspace(dir.id, change);
      }
      const total = (next.delivered ?? next.skills).length;
      notify('Synced ' + plural(total, 'skill', 'skills') + ' to ' + next.name + '.', { tone: 'success' });
      await load(workspace.id);
      // Library cards name the projects that use each Project-only skill.
      app.refresh?.();
    }, error => feedback.replaceChildren(errorText(error.message))), 'primary', { 'data-save-project': '' });
    const sync = button([icon('sync'), 'Sync now'], () => busy(sync, async () => {
      await api.syncWorkspace(workspace.id);
      await load(workspace.id);
      notify('Project files are up to date.');
    }, error => feedback.replaceChildren(errorText(error.message))));
    const remove = button('Remove project', async () => {
      const missing = directories.every(isMissing);
      const deleteFiles = await confirmAction('Remove ' + workspace.name, multi
        ? 'Stop managing this project and all ' + directories.length + ' of its directories (' + directories.map(dir => dir.path).join(', ') + ')? ' +
          'SkillDial deletes the unedited skill files it wrote in every directory. Files you edited stay. To stop syncing just one folder, use Remove directory instead.'
        : missing
          ? 'Stop managing this project? Its folder was not found, so there are no files to delete; SkillDial only forgets the project.'
          : 'Stop managing this project? SkillDial will delete the unedited skill files it wrote there. Files you edited in the project stay.',
        multi ? 'Remove project and ' + directories.length + ' directories' : 'Remove project');
      if (!deleteFiles) return;
      busy(remove, async () => {
        const result = await api.removeWorkspace(workspace.id, true);
        notify('Removed ' + workspace.name + (result.kept?.length ? '. ' + result.kept.length + ' edited files were kept.' : '.'));
        selectedId = null;
        await load();
      }, error => feedback.replaceChildren(errorText(error.message)));
    }, 'quiet danger', { 'data-remove-project': '' });
    const addSkills = button([icon('plus'), 'Add skills'], () => openAddSkills(), 'primary', { 'data-open-add-skills': '' });
    const foot = h('footer', { class: 'workspace-foot' }, feedback, save,
      h('small', { class: 'field-help' }, 'Edit skills in SkillDial; project copies update automatically. Copies edited inside the project are never overwritten.'));
    renderSkills();
    renderAutoSync();
    dirty();
    const missing = directories.every(isMissing);
    const filesWritten = directories.reduce((total, dir) => total + (dir.file_count ?? 0), 0);
    const synced = directories.map(dir => dir.last_synced_at).filter(Boolean).sort().at(-1);
    // Folder-level problems (missing, moved) show on their directory row; the rest are listed here, named by folder.
    const issues = directories.filter(dir => !isMissing(dir)).flatMap(dir => dir.issues.map(issue => ({ ...issue, dir })));
    const view = h('section', { class: 'workspace-detail', 'aria-label': workspace.name },
      h('header', { class: 'workspace-head' },
        h('div', { class: 'workspace-head-main' }, h('h2', {}, workspace.name),
          // The Directories bar below already names and counts the folders, so the header only adds what it cannot show.
          multi
            ? h('p', { class: 'muted', 'data-project-summary': '' },
              filesWritten + ' files written · ' + (synced ? 'synced ' + relativeTime(synced) : 'not synced yet'))
            : [h('p', { class: 'path muted' }, workspace.path, ' ', button([icon('copy')], () => copy(workspace.path), 'small icon-only quiet', { 'aria-label': 'Copy project path', title: 'Copy path' })),
              h('p', { class: 'muted', 'data-project-summary': '' }, workspace.exists ? workspace.file_count + ' files written' + (workspace.git_repo ? ' · Git' : '') + ' · ' +
                (workspace.last_synced_at ? 'synced ' + relativeTime(workspace.last_synced_at) : 'not synced yet') : 'The folder was not found.')]),
        h('div', { class: 'actions' }, addSkills, !missing && sync, remove),
        autoSync,
        directoriesPanel(workspace, directories, umbrellas, dirty)),
      !multi && isMissing(workspace) && folderMissing(workspace),
      !multi && workspace.moved_from && !isMissing(workspace) && moveNote(workspace),
      issues.length > 0 && h('div', { class: 'workspace-issues' }, h('strong', {}, 'Needs attention'),
        h('ul', {}, issues.map(issue => h('li', {}, multi && h('strong', {}, folderName(issue.dir.path) + ': '),
          h('code', { class: 'path' }, issue.path), ' — ', issue.problem)))),
      redundantAll.length > 0 && h('div', { class: 'workspace-note', 'data-redundant-summary': '' },
        h('strong', {}, redundantAll.length + (redundantAll.length === 1 ? ' skill is' : ' skills are') + ' served from Global'),
        h('p', { class: 'muted' }, 'Global skills already load in every chat, so SkillDial writes no second copy here. Make them Project-only to load them only in projects that choose them, or remove them from this project.'),
        fixAll || ''),
      h('div', { class: 'settings-group workspace-skill-group', 'data-active-group': '' },
        h('div', { class: 'spread' }, h('h3', {}, 'Active in this project'), count),
        subprojects.length > 0 && h('p', { class: 'field-help', 'data-subprojects': '' }, subprojects.map(item => item.name).join(', ') +
          (subprojects.length === 1 ? ' is' : ' are') + ' also registered as ' + (subprojects.length === 1 ? 'a project' : 'projects') +
          ' inside this umbrella. A skill both choose is synced once, from this umbrella; their other skills merge with these in that folder.'),
        h('div', { class: 'workspace-active-tools', role: 'search', 'aria-label': 'Active skills' }, activeSearch, tagFilter),
        activeList),
      h('div', { class: 'settings-group' }, h('h3', {}, 'Write skills to'), targetBoxes,
        h('small', { class: 'field-help' }, 'Claude, Codex/Antigravity and Gemini are written by default. Cursor and Copilot read the Claude and agents folders.')),
      h('div', { class: 'settings-group' }, h('h3', {}, 'Git'),
        h('label', { class: 'checkbox-row' }, keepLocalBox, ' Keep local (add generated skill folders to .git/info/exclude)'),
        h('small', { class: 'field-help' }, gitRepo
          ? (multi ? 'Applies to every directory. ' : '') + 'On: the skill folders stay out of commits, which suits solo work. ' +
            'Off: commit them so everyone who clones the repository gets the skills.'
          : 'This folder is not a Git repository, so there is nothing to exclude.')),
      foot);
    // A new project opens the picker straight away: choosing skills is the first thing to do.
    if (!workspace.skills.length && !followed.size && !fromUmbrella.length && openPickerFor === workspace.id) queueMicrotask(() => { if (view.isConnected) openAddSkills(); });
    openPickerFor = null;
    return view;
  }

  /** "Folder missing": the folder moved to another drive, was copied, or is in the Recycle Bin. One click to relocate. */
  function folderMissing(workspace) {
    const recycled = workspace.folder_state === 'recycled';
    const moved = workspace.folder_state === 'moved';
    return h('div', { class: 'workspace-missing', role: 'alert', 'data-folder-missing': workspace.folder_state },
      h('div', {}, h('strong', {}, recycled ? 'Folder in the Recycle Bin' : moved ? 'Folder moved' : 'Folder missing'),
        h('p', { class: 'muted' }, recycled
          ? 'The project folder was deleted. Restore it from the Recycle Bin to keep syncing, or remove this project.'
          : moved
            ? 'The folder is now at ' + workspace.moved_to + '. SkillDial follows it as soon as sync is turned on.'
            : 'SkillDial cannot find ' + workspace.path + '. If you moved it to another drive or copied it, point the project at its new folder. Its skills, tags and settings are kept.')),
      !moved && h('div', { class: 'actions' },
        button('Relocate folder…', () => relocate(workspace), 'primary small', { 'data-relocate': '' })));
  }

  function relocate(workspace) {
    const path = h('input', { class: 'input', type: 'text', placeholder: 'D:\\Projects\\' + workspace.name, autofocus: true, 'data-relocate-path': '' });
    const report = h('div', { role: 'status', class: 'relocate-report', 'data-relocate-report': '' });
    let checked = null;
    const check = button('Check folder', () => busy(check, async () => {
      checked = null;
      apply.disabled = true;
      const preview = await api.relocatePreview(workspace.id, path.value.trim());
      checked = preview.path;
      apply.disabled = false;
      fill(report, h('p', {}, preview.owned_files
        ? preview.found + ' of ' + preview.owned_files + ' SkillDial files found here' + (preview.edited ? ' (' + preview.edited + ' edited, which stay as they are)' : '') + '.'
        : 'This project had no SkillDial files yet.'),
        h('small', { class: 'muted' }, 'Relocating keeps the project’s skills, tags and settings, then syncs: missing copies are written again and edited ones are never overwritten.'));
    }, error => { checked = null; apply.disabled = true; fill(report, errorText(error.message)); }), '', { 'data-relocate-check': '' });
    const apply = button('Relocate', () => busy(apply, async () => {
      const next = await api.relocate(workspace.id, checked ?? path.value.trim());
      dialog.close();
      notify(next.name + ' now uses ' + next.path + '.', { tone: 'success' });
      await load(workspace.id);
    }, error => fill(report, errorText(error.message))), 'primary', { 'data-relocate-apply': '', disabled: true });
    path.addEventListener('input', () => { checked = null; apply.disabled = true; report.replaceChildren(); });
    path.addEventListener('keydown', event => { if (event.key === 'Enter') check.click(); });
    const dialog = modal('Relocate ' + workspace.name, [
      field('New folder', path, 'Paste the full path where the project lives now.'), report], [check, apply]);
    dialog.dataset.relocateDialog = '';
  }

  /**
   * "Add by tag / source" in + Add skills. A tag can be followed (Subscribe: skills that get the tag later arrive too) or
   * added once (today's skills, hand-picked from then on); a source pack is added or removed as a whole. It edits the
   * selection only; Save & sync writes it. Managed skills only, never catalog entries or SkillDial's own system skills.
   */
  function bulkPicker(library, { chosen, followed, excluded }, onChange) {
    const groups = packGroups(library);
    if (!groups.tags.length && !groups.sources.length) return null;
    const all = [...groups.tags, ...groups.sources];
    const option = group => h('option', { value: group.id }, group.label + ' · ' + plural(group.keys.length, 'skill', 'skills'));
    const select = h('select', { class: 'select', 'aria-label': 'Choose a tag or source', 'data-bulk-select': '' },
      h('option', { value: '' }, 'Choose a tag or source…'),
      groups.tags.length > 0 && h('optgroup', { label: 'Tags' }, groups.tags.map(option)),
      groups.sources.length > 0 && h('optgroup', { label: 'Sources' }, groups.sources.map(option)));
    const status = h('small', { class: 'muted bulk-status', role: 'status', 'aria-live': 'polite', 'data-bulk-status': '' });
    const help = h('small', { class: 'field-help bulk-help', 'data-bulk-help': '' });
    const current = () => all.find(group => group.id === select.value);
    const tagOf = group => group?.id.startsWith('tag:') ? group.id.slice(4) : null;
    const apply = adding => {
      const group = current();
      if (!group) return;
      const changed = group.keys.filter(key => chosen.has(key) !== adding);
      for (const key of changed) adding ? (chosen.add(key), excluded.delete(key)) : chosen.delete(key);
      onChange();
      status.textContent = changed.length
        ? (adding ? 'Added ' : 'Removed ') + plural(changed.length, 'skill', 'skills') + ' (' + group.label + '). Save & sync to apply.'
        : 'Nothing to change for ' + group.label + '.';
    };
    const subscribe = button([icon('sync'), 'Subscribe (auto-sync)'], () => {
      const tag = tagOf(current());
      if (!tag) return;
      const on = !followed.has(tag);
      if (on) followed.add(tag); else followed.delete(tag);
      onChange();
      status.textContent = on ? 'Following #' + tag + ': its skills sync now and whenever a skill gets the tag. Save & sync to apply.'
        : 'Stopped following #' + tag + '. Save & sync to apply.';
    }, 'small primary', { 'data-bulk-follow': '' });
    const addAll = button([icon('plus'), 'Add all'], () => apply(true), 'small', { 'data-bulk-add': '' });
    const removeAll = button('Remove all', () => apply(false), 'small quiet', { 'data-bulk-remove': '' });
    const refresh = () => {
      const group = current();
      const tag = tagOf(group);
      const inProject = group ? group.keys.filter(key => chosen.has(key)).length : 0;
      subscribe.hidden = !tag;
      if (tag) subscribe.lastChild.textContent = followed.has(tag) ? 'Unsubscribe' : 'Subscribe (auto-sync)';
      addAll.lastChild.textContent = tag ? 'Add current ' + (group.keys.length - inProject || group.keys.length) + ' once' : 'Add all';
      addAll.disabled = !group || inProject === group.keys.length;
      removeAll.disabled = !group || inProject === 0;
      addAll.title = group ? (group.keys.length - inProject) + ' of ' + group.keys.length + ' not in this project yet' : '';
      help.textContent = tag
        ? 'Subscribe keeps this project in step with #' + tag + ': skills that get the tag later arrive too. Add once copies today’s skills only.'
        : '';
      help.hidden = !tag;
    };
    select.addEventListener('change', () => { status.textContent = ''; refresh(); });
    refresh();
    const node = h('div', { class: 'bulk-picker', role: 'group', 'aria-label': 'Add by tag or source', 'data-bulk-picker': '' },
      h('span', { class: 'bulk-label' }, 'Add by tag / source'), select, subscribe, addAll, removeAll, help, status);
    return { node, refresh };
  }

  /** Tags and source packs of the managed library, each with the skill keys it selects. */
  function packGroups(library) {
    const tags = new Map();
    const sources = new Map();
    for (const skill of library) {
      if (skill.is_catalog_only || skill.source_category === 'system') continue;
      const key = skillKey(skill);
      for (const tag of new Set(tagsOf(skill))) {
        if (!tags.has(tag)) tags.set(tag, []);
        tags.get(tag).push(key);
      }
      const pack = skill.import_source || (skill.source_category === 'template' ? 'built-in:' + (skill.origin_provider || 'Built-in') : 'personal');
      if (!sources.has(pack)) sources.set(pack, []);
      sources.get(pack).push(key);
    }
    const byLabel = (a, b) => a.label.localeCompare(b.label);
    return {
      tags: [...tags].map(([tag, keys]) => ({ id: 'tag:' + tag, label: '#' + tag, keys })).sort(byLabel),
      sources: [...sources].map(([pack, keys]) => ({ id: 'source:' + pack, label: packLabel(pack), keys })).sort(byLabel)
    };
  }

  function packLabel(pack) {
    if (pack === 'personal') return 'Personal skills';
    if (pack.startsWith('built-in:')) return pack.slice('built-in:'.length) + ' (built-in)';
    return pack;
  }

  /** "Folder move followed" for one directory, with Dismiss. */
  function moveNote(dir) {
    return h('div', { class: 'workspace-note move-note', 'data-moved-from': '' },
      h('span', {}, icon('check'), h('strong', {}, ' Folder move followed. '),
        'This folder was at ', h('code', { class: 'path' }, dir.moved_from),
        dir.moved_at ? ' until ' + relativeTime(dir.moved_at) + '. ' : '. ',
        'SkillDial found it here automatically and kept its skills and settings.'),
      button('Dismiss', event => busy(event.currentTarget, async () => { await api.dismissMove(dir.id); await load(dir.id); }), 'small quiet',
        { 'data-dismiss-move': '' }));
  }

  /**
   * The project's folders, right under Auto-sync tags: a one-line bar (toggle, summary, alerts, + Add directory) that is
   * always visible, and rows that unfold on demand. With several folders each row has its path, state, Remove directory and a
   * small menu holding Detach; every row has the umbrella switch and its subfolders, listed at once in a capped scroll area.
   * Nothing the header or the bar already shows (path, file count, subfolder count of a single folder) is repeated here.
   */
  function directoriesPanel(workspace, directories, umbrellas, onChange) {
    const multi = directories.length > 1;
    const bodyId = 'directories-' + workspace.id;
    const row = dir => {
      const missing = isMissing(dir);
      const box = h('input', { type: 'checkbox', checked: umbrellas.get(dir.id), 'data-umbrella': '', 'data-umbrella-for': dir.id,
        onchange: event => { umbrellas.set(dir.id, event.target.checked); onChange(); } });
      const children = dir.children ?? [];
      const served = dir.served_by_umbrella ?? [];
      const menu = !multi ? null : h('details', { class: 'action-menu directory-menu' },
        h('summary', { class: 'btn small icon-only', 'aria-label': 'More actions for ' + dir.path, title: 'More actions', 'data-directory-menu': dir.id }, icon('more')),
        h('div', { class: 'action-menu-list' },
          button([icon('external'), 'Detach as its own project'], () => { menu.open = false; detach(workspace, directories, dir); }, 'quiet small',
            { 'data-detach-directory': dir.id, title: 'Turn this folder into a separate project with the skills it has now' })));
      menu?.addEventListener('focusout', event => { if (!menu.contains(event.relatedTarget)) menu.open = false; });
      menu?.addEventListener('keydown', event => {
        if (event.key === 'Escape' && menu.open) { event.stopPropagation(); menu.open = false; menu.firstElementChild.focus(); }
      });
      const state = missing ? 'Folder not found' : dir.file_count + ' files written' + (dir.git_repo ? ' · Git' : '');
      // A single folder's path, file count and notices are already in the project header, so its row holds only options.
      return h('li', { class: 'directory-row' + (multi ? '' : ' single'), 'data-directory': dir.id },
        multi && h('div', { class: 'directory-head' },
          h('span', { class: 'directory-icon' }, icon('projects')),
          h('div', { class: 'directory-main' },
            h('span', { class: 'directory-path' }, h('code', { class: 'path' }, dir.path), ' ',
              button([icon('copy')], () => copy(dir.path), 'small icon-only quiet', { 'aria-label': 'Copy path of ' + folderName(dir.path), title: 'Copy path' })),
            h('small', { class: 'muted' }, state)),
          h('div', { class: 'directory-actions' },
            button('Remove directory', () => removeDirectory(workspace, directories, dir), 'small quiet danger',
              { 'data-remove-directory': dir.id, 'aria-label': 'Remove directory ' + dir.path + ' from ' + workspace.name }),
            menu)),
        multi && missing && folderMissing(dir),
        multi && dir.moved_from && !missing && moveNote(dir),
        h('div', { class: 'directory-options' },
          h('label', { class: 'checkbox-row' }, box, ' Umbrella folder (sync into each direct subfolder)'),
          // Subfolders show as soon as the panel opens, in their own capped scroll area so dozens never push the skills down.
          // A single folder's bar already counts them; with several folders each row counts its own.
          dir.umbrella && (children.length
            ? h('div', { class: 'umbrella-children', 'data-umbrella-children': '' },
              multi && h('small', { class: 'muted' }, plural(children.length, 'subfolder gets', 'subfolders get') + ' the skills'),
              h('ul', { class: 'chips', 'aria-label': 'Subfolders of ' + folderName(dir.path) + ' that get the skills', tabindex: '0' },
                children.map(child => h('li', { class: 'chip' }, icon('projects'), child))))
            : h('small', { class: 'muted', 'data-umbrella-children': '' }, 'No subfolders yet: new ones get the skills automatically.'))),
        served.length > 0 && h('small', { class: 'field-help', 'data-served-in': dir.id,
          title: 'The umbrella project above this folder already writes them here, so they are synced once, from there.' },
          plural(served.length, 'skill comes', 'skills come') + ' from the umbrella above.'));
    };
    // Alerts stay on the bar, so a folded panel never hides a missing or moved folder.
    const missingCount = directories.filter(isMissing).length;
    const movedCount = directories.filter(dir => dir.moved_from && !isMissing(dir)).length;
    const alerts = [
      missingCount > 0 && h('span', { class: 'status-badge warn small', 'data-directories-alert': 'missing' },
        missingCount === directories.length && !multi ? 'Folder missing' : plural(missingCount, 'folder missing', 'folders missing')),
      movedCount > 0 && h('span', { class: 'status-badge info small', 'data-directories-alert': 'moved' }, multi ? plural(movedCount, 'folder moved', 'folders moved') : 'Folder moved')];
    const umbrellaCount = directories.filter(dir => dir.umbrella).length;
    const summary = multi
      ? directories.map(dir => folderName(dir.path)).join(', ')
      : umbrellaCount ? 'Umbrella · ' + plural(directories[0].children?.length ?? 0, 'subfolder', 'subfolders') : 'Single folder';
    const body = h('div', { class: 'directories-body', id: bodyId, hidden: !directoriesOpen },
      h('ul', { class: 'directory-list' }, directories.map(row)),
      h('small', { class: 'field-help' }, (multi
        ? 'Every directory gets the same skills, followed tags and exclusions. Umbrella mode is set per folder. '
        : 'Add a directory to give another folder exactly the same skills, followed tags and exclusions, managed here. ') +
        'An umbrella folder, such as client-projects, also covers new subfolders as they appear; the folder itself and hidden or tooling folders such as .git and node_modules get nothing.'));
    const toggle = h('button', { type: 'button', class: 'directories-toggle', 'aria-expanded': String(directoriesOpen), 'aria-controls': bodyId,
      'data-directories-toggle': '', onclick: () => {
        directoriesOpen = !directoriesOpen;
        toggle.setAttribute('aria-expanded', String(directoriesOpen));
        body.hidden = !directoriesOpen;
      } },
      icon('chevron'),
      h('strong', {}, multi ? 'Directories (' + directories.length + ')' : 'Folder'),
      h('small', { class: 'muted directories-summary', 'data-directories-summary': '' }, summary));
    return h('div', { class: 'directories-panel', 'data-umbrella-group': '', 'data-directories': '' },
      h('div', { class: 'directories-bar' }, toggle, h('span', { class: 'directories-alerts' }, alerts),
        button([icon('plus'), 'Add directory'], () => addDirectory(workspace), 'small', { 'data-add-directory': '' })),
      body);
  }

  function addDirectory(workspace) {
    const path = h('input', { class: 'input', type: 'text', placeholder: 'D:\\work\\backend-services', autofocus: true, 'data-add-directory-path': '' });
    const umbrellaBox = h('input', { type: 'checkbox', 'data-add-directory-umbrella': '' });
    const feedback = h('div', { role: 'status' });
    const create = button('Add directory', () => busy(create, async () => {
      const created = await api.addDirectory(workspace.id, path.value.trim(), umbrellaBox.checked);
      dialog.close();
      await load(workspace.id);
      notify(created.path + ' now gets the skills of ' + workspace.name + '.', { tone: 'success' });
      app.refresh?.();
    }, error => feedback.replaceChildren(errorText(error.message))), 'primary', { 'data-add-directory-apply': '' });
    path.addEventListener('keydown', event => { if (event.key === 'Enter') create.click(); });
    const dialog = modal('Add a directory to ' + workspace.name, [
      field('Folder', path, 'Paste the full path. It gets the same skills, followed tags and exclusions as ' + workspace.name + ', and stays in step when they change.'),
      h('label', { class: 'checkbox-row' }, umbrellaBox, ' Umbrella folder (sync into each direct subfolder)'),
      h('small', { class: 'field-help' }, 'Use this for a folder that groups several projects, each with its own .git.'), feedback], create);
    dialog.dataset.addDirectoryDialog = '';
  }

  /** Removes one folder from the project: its unedited copies and exclude entries go, the other directories keep their skills. */
  async function removeDirectory(workspace, directories, dir) {
    const others = directories.filter(item => item.id !== dir.id);
    const ok = await confirmAction('Remove directory ' + folderName(dir.path), (isMissing(dir)
      ? 'Stop syncing ' + dir.path + '? The folder was not found, so there are no files to delete.'
      : 'Stop syncing ' + dir.path + '? SkillDial deletes the unedited skill files it wrote in this folder and its .git/info/exclude entries. Files you edited stay.') +
      ' ' + plural(others.length, 'other directory keeps', 'other directories keep') + ' the skills of ' + workspace.name +
      (dir.id === workspace.id ? ', and the project keeps its name.' : '.'), 'Remove directory');
    if (!ok) return;
    try {
      const result = await api.removeDirectory(dir.id);
      notify('Removed ' + dir.path + ' from ' + workspace.name + (result.kept?.length ? '. ' + result.kept.length + ' edited files were kept.' : '.'));
      await load(others[0].id);
      app.refresh?.();
    } catch (error) { notify(error.message, { tone: 'error' }); }
  }

  /** Turns one folder into its own project with the skills it has now. No files change. */
  async function detach(workspace, directories, dir) {
    const name = folderName(dir.path);
    const ok = await confirmAction('Detach ' + name, dir.path + ' becomes its own project, ' + name + ', with the skills, tags and exclusions it has now. ' +
      'Later changes to ' + workspace.name + ' no longer reach it, and no files change.' +
      (dir.id === workspace.id ? ' ' + workspace.name + ' keeps its name and other directories.' : ''), 'Detach', false);
    if (!ok) return;
    try {
      const next = await api.detachDirectory(dir.id);
      notify(dir.path + ' is now the project ' + next.name + '.', { tone: 'success' });
      await load(directories.find(item => item.id !== dir.id).id);
    } catch (error) { notify(error.message, { tone: 'error' }); }
  }

  function addProject() {
    const path = h('input', { class: 'input', type: 'text', placeholder: 'C:\\Users\\you\\code\\my-project', autofocus: true });
    const name = h('input', { class: 'input', type: 'text', placeholder: 'Optional, defaults to the folder name' });
    const umbrellaBox = h('input', { type: 'checkbox', 'data-add-umbrella': '' });
    const feedback = h('div', { role: 'status' });
    const create = button('Add project', () => busy(create, async () => {
      let created = await api.addWorkspace(path.value.trim(), name.value.trim() || null);
      if (umbrellaBox.checked) created = await api.updateWorkspace(created.id, { umbrella: true });
      dialog.close();
      openPickerFor = created.id;
      await load(created.id);
      notify('Added ' + created.name + '. Choose its skills, then Save & sync.');
    }, error => feedback.replaceChildren(errorText(error.message))), 'primary');
    path.addEventListener('keydown', event => { if (event.key === 'Enter') create.click(); });
    const dialog = modal('Add a project', [field('Project folder', path, 'Paste the full path of the repository folder.'), field('Name', name),
      h('label', { class: 'checkbox-row' }, umbrellaBox, ' Umbrella folder (sync into each direct subfolder)'),
      h('small', { class: 'field-help' }, 'Use this for a folder that groups several projects, each with its own .git.'), feedback], create);
  }

  return {
    show: () => load(),
    leave: () => jobs.cancel(),
    addProject
  };
}
