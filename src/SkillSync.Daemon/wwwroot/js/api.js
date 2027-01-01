export class ApiError extends Error {
  constructor(message, status) { super(message); this.status = status; }
}

export async function request(path, { method = 'GET', data, signal } = {}) {
  const response = await fetch('/api/v1' + path, {
    method, signal, cache: 'no-store',
    ...(data === undefined ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) })
  });
  if (!response.ok) {
    let detail;
    try { detail = await response.json(); } catch { /* The host can return a response without a JSON body. */ }
    // Inspect-only first launch: the app offers to enable sync instead of showing a bare error.
    if (detail?.code === 'read_only') window.dispatchEvent(new CustomEvent('skilldial:read-only'));
    throw new ApiError(detail?.error ?? detail?.detail ?? ('Request failed (' + response.status + ').'), response.status);
  }
  return response.status === 204 ? null : response.json();
}

const encode = encodeURIComponent;
const pathFor = name => '/skills/' + encode(name);
export const api = {
  reviewDestination: (name, path, signal) => request(pathFor(name) + '/destination-review?' + new URLSearchParams({ path }), { signal }),
  resolveDestination: (name, path, version, action) => request(pathFor(name) + '/destination-review', { method: 'POST', data: { path, version, action } }),
  setPreference: (key, enabled) => request('/preferences/' + key, { method: 'PATCH', data: { enabled } }),
  status: signal => request('/status', { signal }),
  syncMode: signal => request('/sync-mode', { signal }),
  enableSync: () => request('/sync-mode/enable', { method: 'POST' }),
  githubAuth: signal => request('/github-auth', { signal }),
  setGithubAuth: data => request('/github-auth', { method: 'POST', data }),
  providers: signal => request('/providers', { signal }),
  tags: signal => request('/tags', { signal }),
  appearance: signal => request('/skill-appearance', { signal }),
  setAppearance: data => request('/skill-appearance', { method: 'POST', data }),
  skills: (query, signal) => request('/skills' + (query ? '?query=' + encode(query) : ''), { signal }),
  detail: (name, signal) => request(pathFor(name), { signal }),
  save: (draft, cloneId) => request(cloneId ? '/catalog/' + encode(cloneId) + '/clone'
    : draft.revision ? pathFor(draft.name) : '/skills', { method: draft.revision && !cloneId ? 'PUT' : 'POST', data: draft }),
  preview: (draft, signal) => request('/preview', { method: 'POST', data: draft, signal }),
  doctorScores: (catalog, signal) => request('/doctor/scores?catalog=' + catalog, { signal }),
  doctor: (draft, signal) => request('/doctor', { method: 'POST', data: draft, signal }),
  skillDoctor: (name, signal) => request(pathFor(name) + '/doctor', { signal }),
  history: (name, signal) => request(pathFor(name) + '/history', { signal }),
  revision: (name, id, signal) => request(pathFor(name) + '/history/' + encode(id), { signal }),
  restoreRevision: (name, id, revision) => request(pathFor(name) + '/history/' + encode(id) + '/restore', { method: 'POST', data: { revision } }),
  checkSkillUpdates: () => request('/updates/check', { method: 'POST' }),
  applySkillUpdates: data => request('/updates/apply', { method: 'POST', data }),
  updatePreferences: () => request('/updates/preferences'),
  autoUpdate: (name, enabled, local_revision) => request(pathFor(name) + '/auto-update', { method: 'POST', data: { enabled, local_revision } }),
  updates: (force, signal) => request('/updates' + (force ? '?force=true' : ''), { signal }),
  updateDiff: (name, signal) => request(pathFor(name) + '/update', { signal }),
  resolveUpdate: (name, action, revision, local_revision, approvals) => request(pathFor(name) + '/update', { method: 'POST', data: { action, revision, local_revision, ...approvals } }),
  activate: id => request('/catalog/' + encode(id) + '/activate', { method: 'POST' }),
  remove: name => request(pathFor(name), { method: 'DELETE' }),
  restore: (name, revision) => request(pathFor(name) + '/restore?revision=' + encode(revision), { method: 'POST' }),
  removeReviewed: (trash, items) => request('/diagnostics/' + (trash ? 'trash' : 'conflicts') + '/remove', {
    method: 'POST', data: items.map(item => ({ id: trash ? item.name : item.id, revision: item.revision }))
  }),
  provider: (name, provider, enabled) => request(pathFor(name) + '/providers/' + encode(provider), { method: 'PATCH', data: { enabled } }),
  repair: (name, provider) => request(pathFor(name) + '/providers/' + encode(provider) + '/repair', { method: 'POST' }),
  skillTag: (name, tag, add) => request(pathFor(name) + '/tags', { method: 'PATCH', data: { tag, add } }),
  batchTags: (names, add, remove) => request('/skills/tags/batch', { method: 'POST', data: { names, add, remove } }),
  createTag: tag => request('/tags', { method: 'POST', data: { tag } }),
  renameTag: (oldTag, newTag) => request('/tags/rename', { method: 'POST', data: { old_tag: oldTag, new_tag: newTag } }),
  deleteTag: tag => request('/tags/delete', { method: 'POST', data: { tag } }),
  undoTag: id => request('/tags/undo/' + encode(id), { method: 'POST' }),
  repositories: signal => request('/community/repos', { signal }),
  pinSource: repo => request('/community/sources', { method: 'POST', data: { repo } }),
  unpinSource: repo => request('/community/sources/remove', { method: 'POST', data: { repo } }),
  community: (repo, q, signal, page = {}) => request('/community/skills?' + new URLSearchParams({ repo, q,
    ...(page.offset != null ? { offset: page.offset } : {}), ...(page.limit != null ? { limit: page.limit } : {}) }), { signal }),
  communityPreview: ({ repo, path, git_ref }, signal) =>
    request('/community/preview?' + new URLSearchParams({ repo, path, git_ref }), { signal }),
  previewFile: ({ repo, path, revision }, file, signal) =>
    request('/community/preview-file?' + new URLSearchParams({ repo, path, revision, file }), { signal }),
  prepare: (selection, signal) => request('/imports/prepare', { method: 'POST', data: selection, signal }),
  import: (plan, name, providers, approvals) => request('/imports/' + encode(plan.plan_id) + '/apply', {
    method: 'POST', data: { revision: plan.revision, name, providers, ...approvals }
  }),
  client: (id, action) => request('/mcp-clients/' + encode(id), { method: 'POST', data: { action } }),
  theme: value => request('/preferences/theme', { method: 'PATCH', data: { theme: value } }),
  preferences: (data, signal) => request('/preferences', data ? { method: 'PUT', data } : { signal }),
  diagnostics: signal => request('/diagnostics', { signal }),
  resync: () => request('/resync', { method: 'POST' }),
  undoConflict: (id, revision) => request('/diagnostics/conflicts/undo', { method: 'POST', data: { id, revision } }),
  conflict: (id, revision) => request('/diagnostics/conflicts/recover', { method: 'POST', data: { id, revision } }),
  restoreConflict: (id, revision) => request('/diagnostics/conflicts/restore', { method: 'POST', data: { id, revision } }),
  conflictPreview: id => request('/diagnostics/conflicts/preview?id=' + encodeURIComponent(id)),
  openFolder: path => request('/diagnostics/folders/open', { method: 'POST', data: { path } }),
  updateStatus: refresh => request('/updates/skilldial' + (refresh ? '?refresh=true' : '')),
  applyUpdate: () => request('/updates/skilldial/apply', { method: 'POST' }),
  restartClaude: () => request('/mcp-clients/claude-desktop/restart-apply', { method: 'POST' }),
  onboarding: completed => request('/preferences/onboarding', { method: 'PATCH', data: { enabled: completed } }),
  workspaces: signal => request('/workspaces', { signal }),
  addWorkspace: (path, name) => request('/workspaces', { method: 'POST', data: { path, name } }),
  updateWorkspace: (id, data) => request('/workspaces/' + encode(id), { method: 'PUT', data }),
  syncWorkspace: id => request('/workspaces/' + encode(id) + '/sync', { method: 'POST' }),
  relocatePreview: (id, path) => request('/workspaces/' + encode(id) + '/relocate-preview?path=' + encodeURIComponent(path)),
  relocate: (id, path) => request('/workspaces/' + encode(id) + '/relocate', { method: 'POST', data: { path } }),
  dismissMove: id => request('/workspaces/' + encode(id) + '/dismiss-move', { method: 'POST' }),
  removeWorkspace: (id, removeFiles) => request('/workspaces/' + encode(id) + '?remove_files=' + Boolean(removeFiles), { method: 'DELETE' }),
  // Linked directories (2.2): another folder of the same project, sharing its skills, tags and exclusions.
  addDirectory: (projectId, path, umbrella) => request('/workspaces', { method: 'POST', data: { path, follows: projectId, umbrella: Boolean(umbrella) } }),
  detachDirectory: id => request('/workspaces/' + encode(id) + '/detach', { method: 'POST' }),
  removeDirectory: id => request('/workspaces/' + encode(id) + '?remove_files=true&directory=true', { method: 'DELETE' }),
  contextBudget: signal => request('/context-budget', { signal }),
  setScope: ({ scope, names, tag, source }) => request('/skills/scope', { method: 'POST', data: { scope, names, tag, source } }),
  libraryDoctor: signal => request('/doctor/library', { signal }),
  triggerTest: (prompt, includeProjectOnly, signal) => request('/trigger-test', { method: 'POST', data: { prompt, include_project_only: Boolean(includeProjectOnly) }, signal }),
  previewPack: (fileName, data) => request('/skillpacks/preview', { method: 'POST', data: { file_name: fileName, data } }),
  applyPack: (id, choices, keepSyncSettings) => request('/skillpacks/' + encode(id) + '/apply', { method: 'POST', data: { choices, keep_sync_settings: keepSyncSettings } }),
  async exportPack(names) {
    const response = await fetch('/api/v1/skillpacks/export', { method: 'POST', cache: 'no-store',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ names }) });
    if (!response.ok) {
      let detail;
      try { detail = await response.json(); } catch { /* No JSON body. */ }
      throw new ApiError(detail?.error ?? 'Could not export the skill pack.', response.status);
    }
    const disposition = response.headers.get('Content-Disposition') ?? '';
    const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)?.[1] ?? 'skills.skillpack.zip';
    return { name: decodeURIComponent(name), blob: await response.blob() };
  }
};
