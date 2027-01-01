import { icon } from './icons.js';

/** Text boxes never offer browser autocomplete history; search boxes are not spell-checked either. */
function inputDefaults(attributes) {
  const type = String(attributes.type ?? 'text');
  if (!['text', 'search'].includes(type)) return attributes;
  return { autocomplete: 'off', ...(type === 'search' ? { spellcheck: 'false' } : {}), ...attributes };
}

export function h(tag, attributes = {}, ...children) {
  const element = document.createElement(tag);
  if (tag === 'input') attributes = inputDefaults(attributes);
  for (const [key, value] of Object.entries(attributes)) {
    if (value === undefined || value === null || value === false) continue;
    if (key.startsWith('on')) element.addEventListener(key.slice(2).toLowerCase(), value);
    else if (key === 'value' || key === 'checked') element[key] = value;
    else element.setAttribute(key, value === true ? '' : String(value));
  }
  const append = child => {
    if (Array.isArray(child)) child.forEach(append);
    else if (child instanceof Node) element.append(child);
    else if (child !== null && child !== undefined && child !== false) element.append(document.createTextNode(String(child)));
  };
  children.forEach(append);
  return element;
}

/** Replaces an element's children, skipping null, undefined and false the way h() does (native replaceChildren prints them). */
export function fill(element, ...children) {
  element.replaceChildren(...h('div', {}, ...children).childNodes);
  return element;
}

/** "just now", "5 minutes ago", "3 days ago"; falls back to the date for anything older than a month. */
export function relativeTime(value) {
  const time = new Date(value).getTime();
  if (!Number.isFinite(time)) return 'at an unknown time';
  const seconds = Math.round((Date.now() - time) / 1000);
  if (seconds < 45) return 'just now';
  const format = new Intl.RelativeTimeFormat('en-US', { numeric: 'auto' });
  if (seconds < 3600) return format.format(-Math.round(seconds / 60), 'minute');
  if (seconds < 86400) return format.format(-Math.round(seconds / 3600), 'hour');
  if (seconds < 30 * 86400) return format.format(-Math.round(seconds / 86400), 'day');
  return new Date(time).toLocaleDateString('en-US', { dateStyle: 'medium' });
}

const SCRIPT_FILE = /\.(py|sh|bash|zsh|ps1|psm1|bat|cmd|js|mjs|cjs|ts|tsx|jsx|rb|go|rs|java|kt|php|pl|lua)$/i;
const DOC_FILE = /\.(md|mdx|markdown|txt|rst|adoc)$/i;

/** "2 scripts + 1 doc" for a list of companion file paths. */
export function describeCompanions(paths = []) {
  const scripts = paths.filter(path => SCRIPT_FILE.test(path)).length;
  const docs = paths.filter(path => !SCRIPT_FILE.test(path) && DOC_FILE.test(path)).length;
  const other = paths.length - scripts - docs;
  const part = (count, one, many) => count > 0 && count + ' ' + (count === 1 ? one : many);
  return [part(scripts, 'script', 'scripts'), part(docs, 'doc', 'docs'), part(other, 'other file', 'other files')].filter(Boolean).join(' + ');
}

/**
 * Says plainly whether a skill is a single SKILL.md or a bundle. `count` is the number of companion files besides SKILL.md.
 * With `verbose`, a bundle also says what it contains: "📦 Bundle · 4 files: SKILL.md + 3 scripts".
 */
export function bundleBadge(count, { known = true, paths, verbose = false, main = 'SKILL.md' } = {}) {
  if (!known) return h('span', { class: 'files-badge unknown', title: 'Open the preview to see every file in this skill' }, 'Files listed in preview');
  const companions = Math.max(0, Number(count) || 0);
  if (companions === 0) return h('span', { class: 'files-badge single', title: 'This skill is a single ' + main + ' file with no companion files' }, '1 file (' + main + ')');
  const total = companions + 1;
  const detail = paths?.length ? describeCompanions(paths) : companions + (companions === 1 ? ' companion file' : ' companion files');
  return h('span', { class: 'files-badge bundle', title: main + ' + ' + detail + (paths?.length ? ': ' + paths.join(', ') : '') },
    '📦 Bundle · ' + total + ' files' + (verbose ? ': ' + main + ' + ' + detail : ''));
}

/**
 * Infinite scroll for long result lists. A sentinel after `list` loads the next page as it scrolls into view; the
 * sentinel is also a real button, so keyboard and screen reader users can load more without scrolling.
 * `append(pageSize)` adds rows and returns the index of the first new row.
 */
export function autoLoadMore(container, total, shown, append, list, noun = 'results', pageSize = 50) {
  const remaining = () => total - shown();
  if (remaining() <= 0) return null;
  const label = () => 'Show ' + Math.min(pageSize, remaining()) + ' more ' + noun + ' (' + remaining() + ' left)';
  const more = h('button', { type: 'button', class: 'btn quiet load-more' }, label());
  const sentinel = h('div', { class: 'load-more-sentinel' }, more);
  let observer;
  let loading = false;
  // append() may return the index of the first new row, or a promise of it when the next page comes from the server.
  const load = async focus => {
    if (remaining() <= 0 || loading) return;
    loading = true;
    more.disabled = true;
    more.textContent = 'Loading ' + Math.min(pageSize, remaining()) + ' more ' + noun + '…';
    let index;
    try { index = await append(pageSize); }
    catch (error) { more.textContent = 'Could not load more ' + noun + ': ' + error.message + ' Click to retry.'; return; }
    finally { loading = false; more.disabled = false; }
    if (!sentinel.isConnected) return;
    if (remaining() <= 0) { observer?.disconnect(); sentinel.remove(); }
    else {
      more.textContent = label();
      // Still on screen (a short page): keep filling until the list reaches past the viewport.
      requestAnimationFrame(() => {
        const box = sentinel.getBoundingClientRect();
        if (sentinel.isConnected && box.top < (container.getBoundingClientRect().bottom || innerHeight) + 200) load(false);
      });
    }
    if (focus) list.querySelectorAll(':scope > li')[index]?.querySelector('button, input')?.focus();
  };
  more.addEventListener('click', () => load(true));
  list.after(sentinel);
  if ('IntersectionObserver' in window) {
    // The list scrolls inside its container on wide layouts and with the page on narrow ones.
    const scrolls = getComputedStyle(container).overflowY !== 'visible';
    container.loadMoreObserver?.disconnect();
    observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting) && sentinel.isConnected) load(false);
      if (!sentinel.isConnected) observer.disconnect();
    }, { root: scrolls ? container : null, rootMargin: '0px 0px 600px 0px' });
    observer.observe(sentinel);
    container.loadMoreObserver = observer;
  }
  return sentinel;
}

/** Uses a shorter placeholder on compact windows so it never reads as cut off. */
/** Shows the full placeholder while it fits the input's own width, otherwise the compact one (never a clipped sentence). */
export function responsivePlaceholder(input, full, compact) {
  const canvas = document.createElement('canvas').getContext('2d');
  const apply = () => {
    const width = input.clientWidth;
    if (!width) return;
    const style = getComputedStyle(input);
    canvas.font = style.font || (style.fontSize + ' ' + style.fontFamily);
    const room = width - parseFloat(style.paddingLeft || '0') - parseFloat(style.paddingRight || '0') - 8;
    input.placeholder = canvas.measureText(full).width <= room ? full : compact;
  };
  input.placeholder = full;
  new ResizeObserver(apply).observe(input);
  return input;
}

export const button = (label, run, kind = '', extra = {}) =>
  h('button', { type: 'button', class: ('btn ' + kind).trim(), onclick: run, ...extra }, kind.split(' ').includes('danger') && icon('trash'), label);
export const field = (label, control, hint) => h('label', { class: 'field' }, h('span', {}, label), control, hint && h('small', { class: 'field-help' }, hint));
export const heading = (title, actions, extra) => h('header', { class: 'page-heading' },
  h('div', {}, h('h1', { tabindex: '-1' }, title), extra), actions);
export const panel = (...children) => h('div', { class: 'panel stack' }, children);
export const disclosure = (label, ...children) => h('details', { class: 'disclosure' }, h('summary', {}, label), children);
export const errorText = message => h('p', { class: 'error', role: 'alert' }, message);
export const select = (entries, value, attrs = {}) => {
  const node = h('select', { class: 'select', ...attrs }, entries.map(([key, label]) => h('option', { value: key }, label)));
  node.value = value;
  return node;
};
export const optionPairs = object => Object.entries(object);

/**
 * A small "?" button that explains a feature in plain language: what it does and when to use it. The popover opens on
 * click (and Enter/Space), closes on Esc, on a second click or a click elsewhere, and returns focus to the button.
 */
let helpNumber = 0;
export function helpButton(topic, { what, when }) {
  const id = 'help-popover-' + (++helpNumber);
  const toggle = h('button', { type: 'button', class: 'help-button', 'aria-expanded': 'false', 'aria-controls': id,
    'aria-label': 'What is ' + topic + '?', title: 'What is ' + topic + '?', 'data-help': topic }, icon('help'));
  const popover = h('div', { class: 'help-popover', id, role: 'dialog', 'aria-label': topic, hidden: true },
    h('strong', {}, topic),
    h('p', {}, h('span', { class: 'help-label' }, 'What it does: '), what),
    h('p', {}, h('span', { class: 'help-label' }, 'When to use it: '), when));
  const wrap = h('span', { class: 'help-anchor' }, toggle, popover);
  const close = (focus = false) => {
    if (popover.hidden) return;
    popover.hidden = true;
    toggle.setAttribute('aria-expanded', 'false');
    document.removeEventListener('pointerdown', outside, true);
    document.removeEventListener('keydown', escape);
    if (focus) toggle.focus();
  };
  const outside = event => { if (!wrap.contains(event.target)) close(); };
  // Esc also closes the help when focus is elsewhere (a dialog or menu that handled Esc first wins), without moving focus.
  const escape = event => {
    if ((event.key === 'Escape' || event.key === 'Esc') && !event.defaultPrevented && !popover.hidden) {
      event.preventDefault();
      close(document.activeElement === document.body);
    }
  };
  toggle.addEventListener('click', event => {
    event.stopPropagation();
    if (!popover.hidden) { close(); return; }
    popover.hidden = false;
    toggle.setAttribute('aria-expanded', 'true');
    // Open towards the side with room, then nudge it so it never runs past either window edge.
    const box = toggle.getBoundingClientRect();
    popover.dataset.align = box.left > innerWidth / 2 ? 'end' : 'start';
    popover.style.translate = '';
    const placed = popover.getBoundingClientRect();
    const shift = placed.right > innerWidth - 8 ? innerWidth - 8 - placed.right : placed.left < 8 ? 8 - placed.left : 0;
    if (shift) popover.style.translate = Math.round(shift) + 'px 0';
    document.addEventListener('pointerdown', outside, true);
    document.addEventListener('keydown', escape);
  });
  // From inside, Esc closes only the help (not a dialog around it) and returns focus to "?".
  wrap.addEventListener('keydown', event => {
    if ((event.key === 'Escape' || event.key === 'Esc') && !popover.hidden) { event.preventDefault(); event.stopPropagation(); close(true); }
  });
  return wrap;
}

/**
 * Full-window reader for long files (SKILL.md and bundle files). `files` lists the paths to switch between ('' is the
 * main file); `render(path)` returns the nodes (or a promise of them) for one file. Esc or Close returns to the preview.
 */
export function openReader(title, { files = [''], active = '', label = path => path || 'SKILL.md', render }) {
  const opener = document.activeElement;
  const titleId = 'reader-title-' + (++dialogNumber);
  const body = h('div', { class: 'reader-body', tabindex: '0', role: 'region', 'aria-label': 'File content' });
  const picker = files.length > 1 && h('select', { class: 'select reader-picker', 'aria-label': 'File',
    onchange: event => show(event.target.value) }, files.map(path => h('option', { value: path }, label(path))));
  const dialog = h('dialog', { class: 'reader-dialog', 'aria-labelledby': titleId, 'aria-modal': 'true' },
    h('header', { class: 'dialog-head reader-head' },
      h('h2', { id: titleId }, title), picker,
      closeButton({ 'data-control': 'reader-close' })),
    body);
  let current;
  async function show(path) {
    current = path;
    if (picker) picker.value = path;
    body.replaceChildren(h('p', { class: 'preview-loading', role: 'status' }, h('span', { class: 'spinner', 'aria-hidden': 'true' }), 'Opening ' + label(path) + '…'));
    try {
      const nodes = await render(path);
      if (current !== path) return;
      body.replaceChildren(...[].concat(nodes).filter(Boolean));
      body.scrollTop = 0;
    } catch (error) {
      if (current === path) body.replaceChildren(errorText(error.message));
    }
  }
  dialog.addEventListener('close', () => returnFocus(dialog, opener), { once: true });
  document.body.append(dismissible(dialog));
  dialog.showModal();
  show(files.includes(active) ? active : files[0]);
  body.focus({ preventScroll: true });
  return dialog;
}

/**
 * Shows at most `max` items, then a compact "+N" badge whose popover lists every item (on hover, focus or click), so
 * rows with many AI tools never crowd the layout. `render(item)` draws an inline item, `detail(item)` a popover line.
 */
let overflowNumber = 0;
export function cappedList(items, { max = 3, render, detail, title = 'All', noun = 'more' }) {
  if (items.length <= max) return items.map(render);
  const hidden = items.length - max;
  const id = 'overflow-pop-' + (++overflowNumber);
  const pop = h('span', { class: 'overflow-pop', id, role: 'tooltip' },
    h('span', { class: 'overflow-pop-title' }, title + ' · ' + items.length),
    h('span', { class: 'overflow-pop-list' }, items.map(item => h('span', { class: 'overflow-pop-item' }, detail(item)))));
  const trigger = h('button', { type: 'button', class: 'overflow-more-button', 'aria-expanded': 'false', 'aria-describedby': id,
    'aria-label': '+' + hidden + ' ' + noun + '. ' + title + ': ' + items.length }, '+' + hidden);
  const wrap = h('span', { class: 'overflow-more', 'data-overflow-count': hidden }, trigger, pop);
  const setOpen = open => trigger.setAttribute('aria-expanded', String(open));
  trigger.addEventListener('click', event => { event.stopPropagation(); setOpen(trigger.getAttribute('aria-expanded') !== 'true'); });
  wrap.addEventListener('focusout', event => { if (!wrap.contains(event.relatedTarget)) setOpen(false); });
  wrap.addEventListener('keydown', event => {
    if (event.key === 'Escape' && trigger.getAttribute('aria-expanded') === 'true') { event.stopPropagation(); event.preventDefault(); setOpen(false); }
  });
  return [...items.slice(0, max).map(render), wrap];
}

const MAX_TOASTS = 3;

/**
 * Shows a toast. Up to three stack in the corner; hovering pauses their timers.
 * options: { action: 'Undo', run: () => {}, tone: 'warning' | 'error' | 'success', duration: ms }
 */
export function notify(message, options = {}) {
  const region = document.getElementById('notifications');
  if (!region) return;
  const tone = options.tone ?? (/fail|could not|unavailable|error/i.test(message) ? 'error' : 'info');
  let remaining = options.duration ?? (tone === 'error' ? 8000 : 5200);
  let started = Date.now();
  let timer;
  // The same message again refreshes the toast already on screen; a new status message replaces the previous one.
  // Errors and toasts with an action (Undo) stay until they time out, so nothing the user may act on disappears.
  const transient = !options.action && tone !== 'error';
  for (const existing of [...region.children]) {
    const same = existing.querySelector('.notice-text')?.textContent === message;
    if (same || transient && existing.dataset.transient === 'true') existing.remove();
  }
  const toast = h('div', { class: 'notice', 'data-tone': tone, 'data-transient': String(transient) },
    h('span', { class: 'notice-text' }, message));
  const dismiss = () => {
    clearTimeout(timer);
    toast.classList.add('leaving');
    setTimeout(() => toast.remove(), 160);
  };
  if (options.action && options.run) {
    toast.append(h('button', { type: 'button', class: 'notice-action', onclick: () => { dismiss(); options.run(); } }, options.action));
  }
  toast.append(h('button', { type: 'button', class: 'notice-close', 'aria-label': 'Dismiss notification', onclick: dismiss }, '×'));
  const progress = h('span', { class: 'notice-progress', 'aria-hidden': 'true' });
  progress.style.animationDuration = remaining + 'ms';
  toast.append(progress);
  const schedule = () => { started = Date.now(); timer = setTimeout(dismiss, remaining); };
  toast.addEventListener('mouseenter', () => { clearTimeout(timer); remaining -= Date.now() - started; toast.classList.add('paused'); });
  toast.addEventListener('mouseleave', () => { toast.classList.remove('paused'); schedule(); });
  region.append(toast);
  while (region.children.length > MAX_TOASTS) region.firstElementChild.remove();
  schedule();
  return dismiss;
}

/**
 * Shared modal behaviour: Escape always closes (Chromium can skip the native "cancel" after repeated use), and a click
 * that starts and ends on the dimmed backdrop closes too. Background scrolling is locked in CSS for every open dialog.
 */
export function dismissible(dialog) {
  let pressedOutside = false;
  const outside = event => {
    if (event.target !== dialog) return false;
    const box = dialog.getBoundingClientRect();
    return event.clientX < box.left || event.clientX > box.right || event.clientY < box.top || event.clientY > box.bottom;
  };
  dialog.addEventListener('pointerdown', event => { pressedOutside = outside(event); });
  dialog.addEventListener('click', event => {
    if (pressedOutside && outside(event)) dialog.close();
    pressedOutside = false;
  });
  dialog.addEventListener('cancel', event => { event.preventDefault(); dialog.close(); });
  dialog.addEventListener('keydown', event => {
    if ((event.key === 'Escape' || event.key === 'Esc') && !event.defaultPrevented) {
      event.preventDefault();
      dialog.close();
    }
  });
  return dialog;
}

/**
 * Removes a closed dialog and hands focus back to the control that opened it, but only when focus was lost with the
 * dialog. The "close" event runs after dialog.close() returns, so code (or a quick user) may already have focused
 * something else by then: taking focus back would send the next key, such as Esc, to the wrong control.
 */
function returnFocus(dialog, opener) {
  const active = document.activeElement;
  const lost = !active || active === document.body || dialog.contains(active);
  dialog.remove();
  if (lost && opener?.isConnected) opener.focus({ preventScroll: true });
}

export function closeButton(attributes = {}) {
  return button(icon('close'), event => event.currentTarget.closest('dialog').close(), 'quiet icon-only', { 'aria-label': 'Close', title: 'Close', ...attributes });
}

let dialogNumber = 0;
export function modal(title, body, footer) {
  const opener = document.activeElement;
  const titleId = 'dialog-title-' + (++dialogNumber);
  const dialog = h('dialog', { role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': titleId });
  const close = closeButton();
  dialog.append(h('header', { class: 'dialog-head spread' }, h('h2', { id: titleId }, title), close),
    h('div', { class: 'dialog-body stack' }, body));
  if (footer) dialog.append(h('footer', { class: 'dialog-foot actions' }, footer));
  dialog.addEventListener('close', () => returnFocus(dialog, opener), { once: true });
  document.body.append(dismissible(dialog));
  dialog.showModal();
  return dialog;
}

export function confirmAction(title, text, action, dangerous = true) {
  return new Promise(resolve => {
    let approved = false;
    const cancel = button('Cancel', () => dialog.close(), '', { autofocus: true });
    const accept = button(action, () => { approved = true; dialog.close(); }, dangerous === 'warning' ? 'warning' : dangerous ? 'danger' : 'primary');
    const dialog = modal(title, h('p', {}, text), [cancel, accept]);
    dialog.addEventListener('close', () => resolve(approved), { once: true });
    cancel.focus();
  });
}

export function busy(control, run, onError = error => notify(error.message, { tone: 'error' })) {
  if (control.disabled) return;
  control.disabled = true;
  // Keep the button's width while its label is replaced by a spinner.
  const width = control.getBoundingClientRect?.().width;
  if (width) control.style.minWidth = width + 'px';
  control.classList.add('is-loading');
  control.setAttribute('aria-busy', 'true');
  Promise.resolve().then(run).catch(onError).finally(() => {
    control.disabled = false;
    control.classList.remove('is-loading');
    control.removeAttribute('aria-busy');
    control.style.minWidth = '';
  });
}

export async function copy(text) {
  try {
    await navigator.clipboard.writeText(text);
    notify('Copied to clipboard.', { tone: 'success', duration: 2600 });
  } catch {
    notify('Clipboard access is unavailable. Select and copy the text.');
  }
}

export function download(name, content, type = 'text/plain') {
  const url = URL.createObjectURL(new Blob([content], { type }));
  const anchor = h('a', { href: url, download: name });
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** Opens an https link in the user's default browser through the desktop host, or copies it outside the app. */
export function openExternal(url) {
  let parsed;
  try { parsed = new URL(url); } catch { return; }
  if (parsed.protocol !== 'https:') { copy(url); return; }
  if (window.chrome?.webview) {
    window.chrome.webview.postMessage(JSON.stringify({ type: 'open-external', url: parsed.href }));
    notify('Opened ' + parsed.host + ' in your browser.', { tone: 'success', duration: 2600 });
  } else copy(url);
}
