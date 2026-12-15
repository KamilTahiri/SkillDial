// Records the README demo GIF from a REAL SkillHub window that runs against a throwaway demo profile.
//
//   node tests/live/capture-demo.mjs <path to SkillHub.exe> [output.gif] [preview.mp4]
//
// Needs ffmpeg on PATH (winget install Gyan.FFmpeg). Three captioned beats, about 17 seconds at 20 fps:
//   1/3 the always-loaded token budget, 2/3 a long-description skill moved to Project-only (the budget drops and
//   pulses), 3/3 the Trigger tester: no longer loaded in every chat, still the clear match inside a project.
// The pointer, the caption pill (bottom left, clear of the app's toasts) and the budget pulse are overlays drawn by this script, never part of the app.
//
// Smooth and deterministic: every frame is captured on its own and stamped 1/20 s (a pause is one frame with a longer
// duration), the pointer moves a fixed eased step per frame, and the page's animation clock is slowed to the capture
// speed (Animation.setPlaybackRate) so the app's own transitions play out evenly across frames.
// demo-harness.mjs runs the app on a hidden desktop with its own home; every frame is checked for your user name,
// home path and real skill names before it is written, and a match aborts the recording. The GIF (two-pass palette)
// and the preview MP4 (H.264, outside the repository by default) are encoded from the same frames and timing.
import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { mkdir, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { forbidden, skill, startDemoApp } from './demo-harness.mjs';

const exe = process.argv[2] && resolve(process.argv[2]);
const out = resolve(process.argv[3] ?? join(process.cwd(), 'docs', 'screenshots', 'demo.gif'));
const preview = resolve(process.argv[4] ?? join(tmpdir(), 'skillhub-demo-preview.mp4'));
if (!exe || !existsSync(exe)) { console.error('Usage: node tests/live/capture-demo.mjs <SkillHub.exe> [output.gif] [preview.mp4]'); process.exit(2); }
if (spawnSync('ffmpeg', ['-version'], { stdio: 'ignore' }).status !== 0) { console.error('ffmpeg is not on PATH (winget install Gyan.FFmpeg).'); process.exit(2); }

const FPS = 20;
const VIEW = { width: 1120, height: 700 };
const GIF_WIDTH = 960;
// Sorts first in My Skills, so nothing scrolls while the pointer reaches its menu. Its long description is typical of
// a thorough skill, and it is what makes the always-loaded budget visibly drop.
const SKILL = 'accessibility-audit';
const PROMPT = 'screen reader and keyboard support for the settings page';
const CAPTIONS = [
  '1/3 · See what every chat loads into context',
  '2/3 · Move a skill to Project-only → always-loaded budget drops',
  '3/3 · Test which skill triggers before starting a chat'
];
const extraFiles = {
  [`.claude/skills/${SKILL}/SKILL.md`]: skill(SKILL,
    'Audit web pages and components for accessibility against WCAG 2.2 AA. Use when a task mentions accessibility, a11y, ' +
    'screen readers, keyboard navigation, focus order, color contrast, ARIA roles or labels, alt text, form labels and ' +
    'error messages, or reduced motion, or when a page must pass an accessibility review or compliance check (ADA, EN 301 549). ' +
    'Also use before shipping a new page, dialog, menu or form, after a visual redesign, and when users report that something ' +
    'cannot be reached or read with assistive technology. Covers automated checks with axe-core, manual keyboard and ' +
    'screen-reader passes with NVDA and VoiceOver, and how to report each issue with its WCAG criterion, severity and fix.',
    'Run axe-core first, then a keyboard-only pass, then a screen-reader pass. Report every issue with its WCAG criterion.'),
  '.claude/skills/docker-compose/SKILL.md': skill('docker-compose',
    'Write and debug Docker Compose files. Use when a task touches compose.yaml, service dependencies, health checks, ' +
    'volumes, networks or environment files, or when containers fail to start or cannot reach each other.',
    'Add health checks and depends_on conditions before debugging timing.'),
  '.agents/skills/release-notes/SKILL.md': skill('release-notes',
    'Write release notes and changelog entries. Use when preparing a release, tagging a version or summarizing merged ' +
    'pull requests for users, grouped into features, fixes and breaking changes.',
    'Lead with what users notice; link each item to its pull request.')
};

const frames = join(tmpdir(), 'skillhub-demo-frames-' + process.pid);
await rm(frames, { recursive: true, force: true });
await mkdir(frames, { recursive: true });
const app = await startDemoApp(exe, { extraFiles });
const { send, evaluate, until, click, assertPrivate, enableDemoLibrary } = app;
const list = [];
const budgetText = () => evaluate('document.querySelector("#context-budget-meter .ctx-label").textContent');
let before, after;
try {
  await send('Emulation.setDeviceMetricsOverride', { ...VIEW, deviceScaleFactor: 1, mobile: false });
  await until('document.querySelector("dialog.inspect-sheet[open]")', 'inspect sheet');
  await enableDemoLibrary();
  await click('[data-route=library]');
  await click('[data-control=category-user]');
  await until(`document.querySelector("[data-control=row-${SKILL}]") && !document.querySelector("#context-budget-meter")?.textContent.includes("…")`, 'library and budget');
  await evaluate('document.activeElement?.blur?.(); scrollTo(0, 0)');

  // Overlays, as manual popovers so they can be raised above modal dialogs (top layer): the pointer, the caption pill
  // and a glow ring drawn around the budget meter. Every visual change is set per frame from here, never by a timer.
  await evaluate(`(() => {
    const layer = (id, css, html) => {
      const element = document.createElement('div');
      element.id = id;
      element.setAttribute('popover', 'manual');
      element.style.cssText = 'position:fixed;margin:0;padding:0;border:0;background:transparent;overflow:visible;pointer-events:none;' + css;
      element.innerHTML = html;
      document.body.append(element);
      element.showPopover();
      return element;
    };
    const glow = layer('demo-glow', 'inset:auto;left:0;top:0;width:0;height:0;border-radius:8px;opacity:0', '');
    const caption = layer('demo-caption', 'inset:auto;left:24px;bottom:22px;opacity:0',
      '<span style="display:block;white-space:nowrap;padding:9px 18px;border-radius:999px;background:rgba(17,24,39,.86);color:#fff;' +
      'font:600 15px/1.25 system-ui,-apple-system,Segoe UI,sans-serif;letter-spacing:.01em;box-shadow:0 6px 22px rgba(0,0,0,.28)"></span>');
    const pointer = layer('demo-pointer', 'inset:auto;left:0;top:0;width:26px;height:26px',
      '<span id="demo-ring" style="position:absolute;left:-14px;top:-14px;width:28px;height:28px;border-radius:50%;border:3px solid #14b8a6;opacity:0"></span>' +
      '<svg width="22" height="26" viewBox="0 0 22 26" style="position:absolute;left:-2px;top:-1px;filter:drop-shadow(0 1px 1.5px rgba(0,0,0,.45))">' +
      '<path d="M2 1.5 L2 20 L6.8 15.6 L10 23.5 L13.4 22 L10.3 14.4 L17 14.4 Z" fill="#fff" stroke="#111" stroke-width="1.4" stroke-linejoin="round"/></svg>');
    window.__demo = ({ x, y, ring, caption: text, captionOpacity, glow: strength }) => {
      pointer.style.left = x + 'px'; pointer.style.top = y + 'px';
      document.getElementById('demo-ring').style.opacity = String(ring);
      caption.firstChild.textContent = text;
      caption.style.opacity = String(captionOpacity);
      const meter = document.getElementById('context-budget-meter').getBoundingClientRect();
      Object.assign(glow.style, { left: meter.left - 3 + 'px', top: meter.top - 3 + 'px', width: meter.width + 6 + 'px', height: meter.height + 6 + 'px',
        opacity: String(strength > 0 ? 1 : 0),
        boxShadow: '0 0 0 ' + (2 + 3 * strength) + 'px rgba(20,184,166,' + (0.85 * strength) + '), 0 0 ' + (18 * strength) + 'px ' + (4 * strength) + 'px rgba(99,102,241,' + (0.45 * strength) + ')' });
    };
    // Pointer above caption above glow above any open dialog.
    window.__demoRaise = () => { for (const element of [glow, caption, pointer]) { element.hidePopover(); element.showPopover(); } };
  })()`);

  const state = { x: VIEW.width * 0.62, y: VIEW.height * 0.5, ring: 0, caption: CAPTIONS[0], captionOpacity: 0 };
  let glowFrames = [];
  const capture = async () => {
    await evaluate(`window.__demo(${JSON.stringify({ ...state, glow: glowFrames[0] ?? 0 })})`);
    await assertPrivate('frame ' + (list.length + 1));
    const { data } = await send('Page.captureScreenshot', { format: 'png' });
    return data;
  };
  /** One captured frame shown for `hold` frame slots (a still pause costs one image). */
  const frame = async (hold = 1) => {
    const data = await capture();
    const file = join(frames, String(list.length + 1).padStart(4, '0') + '.png');
    await writeFile(file, Buffer.from(data, 'base64'));
    list.push({ file, duration: hold / FPS });
    state.ring = Math.max(0, state.ring - 0.25);
    glowFrames = glowFrames.slice(1);
  };
  const frames_ = async count => { for (let i = 0; i < count; i++) await frame(); };
  const easeInOutCubic = t => t < 0.5 ? 4 * t * t * t : 1 - (-2 * t + 2) ** 3 / 2;
  /** A point inside the element: anchor is a fraction of its width and height (the centre by default). */
  const point = async (expression, anchor = { x: 0.5, y: 0.5 }) => {
    const box = await evaluate(`(() => { const element = ${expression}; if (!element) return null;
      const r = element.getBoundingClientRect(); return { x: r.left + r.width * ${anchor.x}, y: r.top + r.height * ${anchor.y} }; })()`);
    if (!box) throw new Error('Not found: ' + expression);
    return box;
  };
  const glideTo = async (to, steps) => {
    const from = { x: state.x, y: state.y };
    for (let step = 1; step <= steps; step++) {
      const t = easeInOutCubic(step / steps);
      state.x = from.x + (to.x - from.x) * t;
      state.y = from.y + (to.y - from.y) * t;
      await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: state.x, y: state.y });
      await frame();
    }
  };
  const moveTo = async (expression, steps = 16, anchor) => glideTo(await point(expression, anchor), steps);
  const press = async () => {
    for (const type of ['mousePressed', 'mouseReleased']) {
      await send('Input.dispatchMouseEvent', { type, x: state.x, y: state.y, button: 'left', clickCount: 1 });
    }
    state.ring = 1;
  };
  // The pill fades in once, then stays visible: each later caption replaces the previous one in place.
  const showCaption = async index => {
    state.caption = CAPTIONS[index];
    if (state.captionOpacity >= 1) return;
    for (let step = 1; step <= 4; step++) { state.captionOpacity = step / 4; await frame(); }
  };
  // A 0.8 s glow (16 frames at 20 fps): a quick rise, then a slower fade.
  const pulse = () => { glowFrames = Array.from({ length: 16 }, (_, i) => Math.sin(Math.PI * ((i + 1) / 17)) ** 0.7); };

  // Slow the page's animation clock to the measured capture speed, so CSS transitions span the frames evenly.
  let spent = 0;
  for (let i = 0; i < 5; i++) { const start = performance.now(); await capture(); spent += performance.now() - start; }
  const rate = Math.min(1, Math.max(0.1, (1000 / FPS) / (spent / 5)));
  await send('Animation.enable');
  await send('Animation.setPlaybackRate', { playbackRate: rate });
  console.log(`capture ~${Math.round(spent / 5)} ms/frame, page animations at ${rate.toFixed(2)}x`);

  const BAR = { x: 0.88, y: 0.62 };
  const row = `document.querySelector("[data-control=row-${SKILL}]").closest(".result-row, li, article")`;

  // 1/3 The library with its always-loaded budget (reading pause, then a pointer to the meter).
  before = await budgetText();
  await showCaption(0);
  await frame(30);
  await moveTo('document.querySelector("#context-budget-meter")', 14, BAR);
  pulse();
  await frames_(16);
  await frame(22);

  // 2/3 Move the long-description skill to Project-only: the budget drops and pulses.
  await showCaption(1);
  await moveTo(`${row}.querySelector("details.row-menu > summary")`, 15);
  await press();
  await frames_(6);
  await moveTo(`${row}.querySelector("[data-scope-action=project]")`, 10);
  await press();
  await frames_(3);
  await until(`${row}.querySelector("[data-scope=project]") && document.querySelector("#context-budget-meter .ctx-label").textContent !== ${JSON.stringify(before)}`, SKILL + ' set to Project-only', 10000);
  after = await budgetText();
  await moveTo('document.querySelector("#context-budget-meter")', 12, BAR);
  pulse();
  await frames_(16);
  await frame(30);

  // 3/3 Trigger tester: not loaded in every chat any more, but still the clear match inside a project.
  await showCaption(2);
  await moveTo('document.querySelector("#trigger-tester")', 14);
  await press();
  await until('document.querySelector("dialog[open] input[type=search]")', 'trigger tester');
  // The WebView's spell checker follows the machine's language: no red squiggles in the demo.
  await evaluate('window.__demoRaise(); document.querySelector("dialog[open] input[type=search]").spellcheck = false');
  await frames_(6);
  for (let i = 0; i < PROMPT.length; i += 3) {
    await send('Input.insertText', { text: PROMPT.slice(i, i + 3) });
    await frame();
  }
  await until(`document.querySelector("dialog[open] .trigger-summary")?.textContent.includes(${JSON.stringify(SKILL)})`, 'unticked summary', 10000);
  await frames_(3);
  await frame(24);
  await moveTo('document.querySelector("dialog[open] .checkbox-row input")', 12);
  await press();
  await until(`document.querySelector("dialog[open] .trigger-results li")?.textContent.includes(${JSON.stringify(SKILL)})`, 'project match', 10000);
  await frames_(3);
  // Glide aside along the checkbox line so the pointer does not cover the result it revealed, then hold 3 s.
  await glideTo({ x: state.x + 420, y: state.y - 14 }, 7);
  await frame(60);
} finally {
  await app.close();
}

try {
  // ffmpeg concat list: each captured frame with its own duration. The concat demuxer drops the last entry's duration,
  // so the last frame is listed once more and the output is cut at the exact timeline length (-t).
  const seconds = list.reduce((sum, item) => sum + item.duration, 0);
  const concat = [...list, { file: list.at(-1).file, duration: 1 / FPS }]
    .map(({ file, duration }) => `file '${file.replaceAll('\\', '/')}'\nduration ${duration.toFixed(4)}`).join('\n') + '\n';
  const listFile = join(frames, 'frames.txt');
  const palette = join(frames, 'palette.png');
  await writeFile(listFile, concat);
  await mkdir(dirname(out), { recursive: true });
  await mkdir(dirname(preview), { recursive: true });
  const input = ['-v', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', listFile];
  const length = ['-t', seconds.toFixed(3)];
  const scale = `fps=${FPS},scale=${GIF_WIDTH}:-2:flags=lanczos`;
  const ffmpeg = (args, label) => {
    const result = spawnSync('ffmpeg', args, { stdio: 'inherit' });
    if (result.status !== 0) throw new Error(label + ' failed (' + result.status + ').');
  };
  ffmpeg([...input, '-vf', `${scale},palettegen=max_colors=128:stats_mode=diff`, palette], 'GIF palette pass');
  ffmpeg([...input, '-i', palette, '-lavfi', `${scale}[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle`, '-loop', '0', ...length, out], 'GIF encode pass');
  ffmpeg([...input, '-vf', scale, '-c:v', 'libx264', '-preset', 'slow', '-crf', '18', '-pix_fmt', 'yuv420p', '-movflags', '+faststart', '-an', ...length, preview], 'MP4 encode');
  const size = async path => ((await stat(path)).size / 1024 / 1024).toFixed(2) + ' MB';
  console.log(`budget: ${before} -> ${after}`);
  console.log(`saved ${out}: ${await size(out)}, ${seconds.toFixed(2)} s at ${FPS} fps (${list.length} captured frames, every one checked against ${forbidden.length} personal terms)`);
  console.log(`saved ${preview}: ${await size(preview)}, same frames and timing`);
} finally {
  await rm(frames, { recursive: true, force: true });
}
