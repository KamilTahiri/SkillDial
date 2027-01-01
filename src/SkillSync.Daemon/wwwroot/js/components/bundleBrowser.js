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
    for (const row of tree.querySelectorAll('[data-file]')) row.setAttribute('aria-pressed', String(row.dataset.file === path));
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
  const collapsed = new Set();
  function render() {
    const query = search.value.trim().toLowerCase();
    const matches = paths.filter(path => path.toLowerCase().includes(query));
    const branch = () => ({ folders: new Map(), files: [] });
    const index = branch();
    for (const path of matches) {
      const parts = path.split('/');
      const name = parts.pop();
      let node = index;
      for (const folder of parts) {
        if (!node.folders.has(folder)) node.folders.set(folder, branch());
        node = node.folders.get(folder);
      }
      node.files.push(button([fileIcon(path), h('span', {}, name)], () => open(path, true),
        'quiet bundle-file', { 'data-file': path, title: path }));
    }
    function rows(node, prefix) {
      const folders = [];
      for (const [name, child] of node.folders) {
        const dir = prefix + name;
        const children = h('div', { class: 'bundle-children', hidden: !query && collapsed.has(dir) }, rows(child, dir + '/'));
        const toggle = button([icon('chevron'), icon('folder'), name], () => {
          children.hidden = !children.hidden;
          toggle.setAttribute('aria-expanded', String(!children.hidden));
          if (children.hidden) collapsed.add(dir);
          else collapsed.delete(dir);
        }, 'quiet bundle-folder', { title: dir, 'aria-expanded': String(!children.hidden) });
        folders.push(toggle, children);
      }
      return [...node.files, ...folders];
    }
    tree.replaceChildren(...rows(index, ''));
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
