import { button, copy, h } from '../ui.js';
import { icon } from '../icons.js';

function fileIcon(path) {
  if (/\.(json|toml|xml|ya?ml|csv)$/i.test(path)) return icon('data');
  return icon(/\.(js|ts|mjs|py|rb|sh|cs|ps1|bat|css|html)$/i.test(path) ? 'code' : 'document');
}

export function bundleBrowser(files, onSelect) {
  const paths = Object.keys(files).sort((a, b) => a.localeCompare(b, undefined, { numeric: true }));
  if (!paths.length) return h('p', { class: 'muted' }, 'No companion files. SKILL.md is shown under Instructions.');
  let current = paths[0];
  const tree = h('div', { class: 'bundle-tree', 'aria-label': 'Companion files' });
  const preview = h('div', { class: 'bundle-preview' });
  const search = h('input', { type: 'search', class: 'input', placeholder: 'Find a file', 'aria-label': 'Find a file', oninput: render });
  const root = h('div', { class: 'bundle-browser' },
    h('div', { class: 'bundle-index' }, paths.length >= 8 && search, tree), preview);
  function open(path, selected) {
    current = path;
    onSelect(path);
    for (const row of tree.querySelectorAll('button')) row.setAttribute('aria-pressed', String(row.dataset.file === path));
    const back = button('← Files', () => {
      delete root.dataset.reading;
      tree.querySelector('[aria-pressed=true]')?.focus();
    }, 'small bundle-back');
    const copyFile = button([icon('copy'), 'Copy file'], () => copy(files[path]), 'small');
    preview.replaceChildren(h('div', { class: 'bundle-toolbar' }, back, h('strong', { class: 'path' }, path), copyFile),
      h('pre', { class: 'file-code', tabindex: '0' }, files[path] || 'Empty file'));
    if (selected) {
      root.dataset.reading = 'true';
      if (back.offsetWidth) back.focus({ preventScroll: true });
    }
  }
  function render() {
    const matches = paths.filter(path => path.toLowerCase().includes(search.value.trim().toLowerCase()));
    const folders = new Map();
    for (const path of matches) {
      const split = path.lastIndexOf('/');
      const dir = split < 0 ? '' : path.slice(0, split);
      if (!folders.has(dir)) folders.set(dir, []);
      folders.get(dir).push(button([fileIcon(path), h('span', {}, path.slice(split + 1))], () => open(path, true),
        'quiet bundle-file', { 'data-file': path, title: path }));
    }
    tree.replaceChildren();
    for (const [dir, rows] of [...folders].sort(([a], [b]) => a.localeCompare(b))) {
      if (dir) tree.append(h('div', { class: 'bundle-folder' }, icon('projects'), dir));
      tree.append(...rows);
    }
    if (matches.length) open(matches.includes(current) ? current : matches[0], false);
    else {
      tree.append(h('p', { class: 'muted' }, 'No matching files.'));
      preview.replaceChildren();
      onSelect('');
    }
  }
  render();
  return root;
}
