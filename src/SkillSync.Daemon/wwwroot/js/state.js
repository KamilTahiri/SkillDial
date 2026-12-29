export class Latest {
  #generation = 0;
  #controller;

  cancel() {
    this.#generation++;
    this.#controller?.abort();
  }

  begin() {
    this.cancel();
    const generation = this.#generation;
    const controller = new AbortController();
    this.#controller = controller;
    return { signal: controller.signal, current: () => generation === this.#generation && !controller.signal.aborted };
  }
}

// Tools that receive skills in their own folders (ProviderRegistry on the server).
export const PROVIDERS = { codex: 'Codex', gemini: 'Gemini and Antigravity', claude: 'Claude' };
// Tools that load those folders themselves, so they never get a copy of their own.
export const READERS = { cursor: 'Cursor', copilot: 'GitHub Copilot' };
export const PROVIDER_ORDER = Object.keys(PROVIDERS);
export const PROVIDER_LABELS = { ...PROVIDERS, codex: 'ChatGPT / Codex', gemini: 'Gemini & Antigravity', ...READERS };

export function byProvider(items, key = item => item.provider) {
  const order = Object.keys(PROVIDER_LABELS);
  const rank = item => {
    const index = order.indexOf(key(item));
    return index < 0 ? order.length : index;
  };
  return [...items].sort((a, b) => rank(a) - rank(b));
}
export const COLLECTIONS = { user: 'My Skills', synced: 'Global skills', template: 'Built-in & Templates', system: 'System' };
export const skillKey = skill => skill.is_catalog_only ? skill.catalog_id ?? skill.name : skill.name;

export function slugify(value) {
  return value.trim().toLowerCase().replaceAll('c#', 'csharp').replaceAll('f#', 'fsharp')
    .replaceAll('c++', 'cpp').replaceAll('.net', 'dotnet').replace(/[^\p{L}\p{Nd}-]+/gu, '-')
    .replace(/-+/g, '-').replace(/^-|-$/g, '');
}

export function tagSlug(value) {
  const tag = slugify(value);
  if (!tag || tag.length > 64 || ['system', 'skilldial', 'meta-skill'].includes(tag)) {
    throw new Error('Use a tag of 1 to 64 letters, numbers, or hyphens. System tags are reserved.');
  }
  return tag;
}

export const destinationLabel = state => ({
  synced: 'Synced', disabled: 'Disabled', withdrawn: 'Disabled', missing: 'Missing · needs repair',
  conflict: 'Conflict · needs review', error: 'Deployment failed', external: 'Provider-owned', pending: 'Pending'
})[state] ?? 'Pending';

/** The reader's line for one destination: an adopted original says so instead of a bare "Provider-owned". */
export const destinationText = target => target.state === 'external'
  ? target.original ? 'Original copy · kept untouched by SkillDial' : 'Your version · kept as is by SkillDial'
  : destinationLabel(target.state);

export function installedProviders(providers) {
  return PROVIDER_ORDER.filter(id => providers.some(provider => provider.provider === id && provider.is_installed));
}

export const isTargetEnabled = (skill, id) => skill.targets?.[id]?.enabled ?? true;

export function targetIssues(skill, installed) {
  return (skill.destinations ?? []).filter(target => installed.includes(target.provider) &&
    isTargetEnabled(skill, target.provider) && ['error', 'conflict', 'missing'].includes(target.state))
    .map(target => ({ ...target, label: target.provider === 'gemini'
      ? (/[\\/]\.gemini[\\/]config[\\/]skills[\\/]/i.test(target.path) ? 'Antigravity IDE'
        : /[\\/]antigravity[\\/]/i.test(target.path) ? 'Antigravity' : 'Gemini') : PROVIDERS[target.provider] }));
}

/** Tooltip for a tool that keeps its own copy: the original SkillDial adopted, or a version kept after review. */
export const originalLabel = (id, original) => (PROVIDER_LABELS[id] ?? id) +
  (original ? ' — original copy (kept untouched by SkillDial)' : ' — its own copy (kept as is by SkillDial)');

export function deployment(skill, installed) {
  const synced = [];
  const issues = [];
  // Tools holding a copy SkillDial does not own (state "external"): present and in step, but never overwritten.
  const originals = [];
  if (skill.is_catalog_only) return { key: 'catalog', label: 'Catalog · not synced', synced, issues, originals };
  // Inspect-only first launch: the skill was found in a tool folder and is shown, not managed.
  const found = (skill.destinations ?? []).filter(target => target.state === 'found').map(target => target.provider);
  if (found.length) return { key: 'inspect', label: 'Found in ' + [...new Set(found)].map(id => PROVIDER_LABELS[id] ?? id).join(', ') + ' · read-only', synced, issues, originals };
  const enabled = installed.filter(id => isTargetEnabled(skill, id));
  const targets = (skill.destinations ?? []).filter(target => enabled.includes(target.provider));
  for (const id of enabled) {
    const destinations = targets.filter(target => target.provider === id);
    if (destinations.some(target => target.state === 'synced' && target.applied_revision === skill.revision)) synced.push(id);
    if (destinations.some(target => ['error', 'conflict', 'missing'].includes(target.state))) issues.push(id);
    else if (!synced.includes(id) && destinations.some(target => target.state === 'external')) originals.push(id);
  }
  const original = id => targets.some(target => target.provider === id && target.state === 'external' && target.original);
  const result = (key, label, tone) => ({ key, label, tone, synced, issues, originals, original });
  if (issues.length) return result('issue', 'Needs attention', 'warning');
  if (synced.length || originals.length) return result('synced', 'Synced', 'ok');
  // Project-only and Off skills are never written to the tools' global folders, so nothing is pending.
  if (skill.scope === 'project') return result('project', 'Project-only · not synced globally');
  if (skill.scope === 'off') return result('off', 'Off · not synced');
  if (Object.values(skill.targets ?? {}).every(target => target.enabled === false) || installed.length && !enabled.length)
    return result('disabled', 'Disabled');
  return result('pending', installed.length ? targets.length ? 'Pending sync' : 'Not deployed' : 'No providers detected');
}

export const BOOTSTRAP_SKILL = '00-skilldial-bootstrap';

/** SkillDial's own protocol skill: read-only and shipped with the app, but listed with the user's skills because it is always loaded. */
export const isBuiltInProtocol = skill => skill.source_category === 'system' && skill.name === BOOTSTRAP_SKILL;

export function inCollection(skill, collection, sync) {
  if (collection === 'all') return skill.source_category !== 'system' || isBuiltInProtocol(skill);
  if (collection === 'synced') return !skill.is_catalog_only && skill.scope === 'global';
  if (collection === 'user') return skill.source_category === 'user' || isBuiltInProtocol(skill);
  return skill.source_category === collection;
}

// Errors and conflicts outrank missing, stale and still-pending destinations.
export function syncPriority(skill, installed) {
  if (skill.is_catalog_only) return 2;
  const enabled = installed.filter(id => isTargetEnabled(skill, id));
  const targets = (skill.destinations ?? []).filter(target => enabled.includes(target.provider));
  if (targets.some(target => ['error', 'conflict'].includes(target.state))) return 0;
  if (skill.scope === 'project' || skill.scope === 'off') return 2;
  return enabled.some(id => !targets.some(target => target.provider === id)) ||
    targets.some(target => ['missing', 'pending'].includes(target.state) ||
      target.state === 'synced' && target.applied_revision !== skill.revision) ? 1 : 2;
}

export function matchesFilters(skill, filters, sync) {
  const tags = new Set(skill.tags?.map(slugify));
  const tagMatch = !filters.tags.length || (filters.tagMode === 'any'
    ? filters.tags.some(tag => tags.has(tag)) : filters.tags.every(tag => tags.has(tag)));
  return tagMatch &&
    (!filters.origin || skill.origin_provider === filters.origin) &&
    (!filters.provider || sync.synced.includes(filters.provider) || sync.issues.includes(filters.provider) || sync.originals?.includes(filters.provider)) &&
    (!filters.status || sync.key === filters.status);
}

/**
 * Search relevance tier for a skill (lower is better): 0 exact name, slug or title; 1 name or title starts with the
 * query; 2 name or title contains it; 3 a tag matches; 4 description or "when to use"; 5 anything else the server
 * matched (instructions, files). SyncEngine.SearchRank uses the same tiers so MCP list_skills agrees.
 */
export function searchRank(skill, query) {
  const text = String(query ?? '').trim().toLowerCase();
  if (!text) return 0;
  const slug = slugify(text);
  const names = [skill.name, skill.title].filter(Boolean).map(value => String(value).toLowerCase());
  if (names.some(name => name === text || name === slug)) return 0;
  if (names.some(name => name.startsWith(text) || (slug && name.startsWith(slug)))) return 1;
  if (names.some(name => name.includes(text) || (slug && name.includes(slug)))) return 2;
  const terms = text.split(/\s+/).filter(Boolean);
  const tags = (skill.tags ?? []).map(tag => String(tag).toLowerCase());
  if (tags.some(tag => tag.includes(text) || terms.every(term => tag.includes(term)))) return 3;
  const prose = [skill.description, skill.when_to_use].filter(Boolean).join(' ').toLowerCase();
  if (prose.includes(text) || (terms.length && terms.every(term => prose.includes(term)))) return 4;
  return 5;
}

/** Orders search results by searchRank, then by the caller's own order (stable). An empty query keeps that order. */
export function rankByQuery(items, query, compare = () => 0, skillOf = item => item) {
  if (!String(query ?? '').trim()) return [...items].sort(compare);
  const ranks = new Map(items.map(item => [item, searchRank(skillOf(item), query)]));
  return [...items].sort((a, b) => ranks.get(a) - ranks.get(b) || compare(a, b));
}
