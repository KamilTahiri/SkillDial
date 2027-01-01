// Verifies Explore over MCP. The hidden harness sets SKILLDIAL_LIVE_HOME to target its own isolated pipe.
// SkillDial.exe mcp-stdio forwards JSON-RPC over the named pipe to the live process. Only read-only tools are called:
// nothing is imported or changed.
//
//   node tests/live/verify-live-explore.mjs
import { spawn } from 'node:child_process';
import { join } from 'node:path';

const exe = process.env.SKILLDIAL_EXE ?? join(process.env.LOCALAPPDATA, 'SkillDial', 'SkillDial.exe');
const home = process.env.SKILLDIAL_LIVE_HOME;
const child = spawn(exe, ['mcp-stdio', ...(home ? ['--home', home] : [])], { stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true });
let buffer = '';
const waiting = new Map();
child.stdout.on('data', chunk => {
  buffer += chunk;
  let newline;
  while ((newline = buffer.indexOf('\n')) >= 0) {
    const line = buffer.slice(0, newline).trim();
    buffer = buffer.slice(newline + 1);
    if (!line) continue;
    const message = JSON.parse(line);
    waiting.get(message.id)?.(message);
    waiting.delete(message.id);
  }
});
let id = 0;
const rpc = (method, params) => new Promise((resolve, reject) => {
  const requestId = ++id;
  const timer = setTimeout(() => reject(new Error(method + ' timed out')), 240000);
  waiting.set(requestId, message => { clearTimeout(timer); message.error ? reject(new Error(JSON.stringify(message.error))) : resolve(message.result); });
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: requestId, method, params }) + '\n');
});
const tool = async (name, args) => {
  const result = await rpc('tools/call', { name, arguments: args });
  const text = result.content?.[0]?.text ?? '';
  if (result.isError) throw new Error(name + ': ' + text);
  return JSON.parse(text);
};

const failures = [];
const check = (condition, message) => { console.log((condition ? 'PASS ' : 'FAIL ') + message); if (!condition) failures.push(message); };
try {
  await rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'skilldial-live-verify', version: '1' } });
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');

  // 0. The MCP surface: 16 tools, read-only ones annotated, about 3.5k tokens of schema, no legacy names.
  const expected = ['list_skills', 'get_skill', 'save_skill', 'delete_skill', 'set_skill_delivery', 'list_tags', 'manage_tags', 'inspect_projects',
    'configure_project', 'find_community_skills', 'preview_community_skill', 'import_skill', 'audit', 'test_skill_trigger', 'inspect_diagnostics', 'inspect_skill_updates'];
  const readOnly = ['list_skills', 'get_skill', 'list_tags', 'inspect_projects', 'find_community_skills', 'preview_community_skill', 'audit', 'test_skill_trigger', 'inspect_diagnostics', 'inspect_skill_updates'];
  const listed = (await rpc('tools/list', {})).tools ?? [];
  const names = listed.map(item => item.name).sort();
  check(JSON.stringify(names) === JSON.stringify([...expected].sort()), `tools/list has the 16 tools (${names.length}: ${names.join(', ')})`);
  check(listed.every(item => (item.annotations?.readOnlyHint === true) === readOnly.includes(item.name)), 'readOnlyHint marks exactly the read-only tools');
  const schemaChars = JSON.stringify(listed).length;
  check(schemaChars < 13000, `tools/list is ${schemaChars} characters (~${Math.round(schemaChars / 3.6)} tokens)`);
  const audit = await tool('audit', {});
  check(typeof audit.score === 'number' && audit.budget?.state && Array.isArray(audit.status?.ai_tools),
    `audit: score ${audit.score}, budget ${audit.budget?.tokens} tokens (${audit.budget?.state}), ${audit.status?.ai_tools?.length} AI tools`);
  const tagAudit = await tool('list_tags', { include_skills: false });
  check(Array.isArray(tagAudit.tags), `list_tags: ${tagAudit.tag_count} tags`);
  const projects = await tool('inspect_projects', {});
  check(Array.isArray(projects.projects), `inspect_projects: ${projects.projects.length} projects`);
  const bootstrap = await tool('get_skill', { name: '00-skilldial-bootstrap' });
  const words = bootstrap.instructions_markdown.split(/\s+/).filter(Boolean).length;
  check(words < 500 && !bootstrap.instructions_markdown.includes('propose_skill_improvement'), `bootstrap is ${words} words, no proposals`);
  const legacy = await rpc('tools/call', { name: 'update_skill', arguments: {} }).then(result => result.content?.[0]?.text ?? '', error => error.message);
  check(legacy.includes('Unknown tool'), 'legacy update_skill is refused');

  // 1. Every Explore list row from the live daemon is a Markdown document.
  const sources = [['vercel-labs/agent-skills', ''], ['anthropics/skills', ''], ['github/awesome-copilot', ''], ['local/catalog', ''], ['skills.sh', 'python']];
  for (const [repo, query] of sources) {
    const result = await tool('find_community_skills', { repo, query });
    const rows = result.skills ?? result.results ?? [];
    const scripts = rows.filter(row => /\.(py|sh|ps1|js|ts|bat|cmd)$/i.test(row.path) || /\.(py|sh|ps1)$/i.test(row.title ?? ''));
    check(scripts.length === 0, `${repo}${query ? ' "' + query + '"' : ''}: ${rows.length} rows, ${scripts.length} script rows` +
      (scripts.length ? ' → ' + scripts.slice(0, 5).map(row => row.path).join(', ') : ''));
  }
  const search = await tool('find_community_skills', { query: 'python' });
  const searchRows = search.skills ?? search.results ?? [];
  check(searchRows.every(row => !/\.(py|sh|ps1|js|ts)$/i.test(row.path)), `keyword search "python": ${searchRows.length} rows, no script files`);

  // 2. react-best-practices keeps its rules/*.md and root reference document (AGENTS.md, now REFERENCE.md upstream) as companion files.
  const plan = await tool('preview_community_skill', { repo: 'vercel-labs/agent-skills', path: 'skills/react-best-practices/SKILL.md' });
  const files = plan.bundle?.companion_files ?? [];
  const rules = files.filter(path => path.startsWith('rules/'));
  const skipped = plan.bundle?.not_importable ?? [];
  console.log(`react-best-practices @ ${plan.revision?.slice(0, 7)}: ${files.length} supporting files, ${rules.length} in rules/, ${skipped.length} skipped`);
  console.log('  sample: ' + files.slice(0, 6).join(', '));
  check(rules.length >= 70, `rules/*.md included (${rules.length})`);
  check(['AGENTS.md', 'REFERENCE.md'].some(name => files.includes(name)), 'root reference document (AGENTS.md or REFERENCE.md) included');
  check(!skipped.some(item => /^rules\/|^(AGENTS|REFERENCE)\.md/.test(item)), 'no rules/ or AGENTS.md file is reported as not imported');
  const rule = await tool('preview_community_skill', { repo: 'vercel-labs/agent-skills', path: 'skills/react-best-practices/SKILL.md', file: 'rules/async-parallel.md' });
  check(rule.file?.text?.length > 0, 'rules/async-parallel.md has readable content');

  // 3. Script review on a bundle that ships Python scripts (anthropics/skills pdf).
  const pdf = await tool('preview_community_skill', { repo: 'anthropics/skills', path: 'skills/pdf/SKILL.md' });
  const scripts = pdf.script_review ?? [];
  console.log(`pdf scripts flagged: ${scripts.length} → ${scripts.slice(0, 4).map(script => script.path + (script.concerns.length ? ' [' + script.concerns.join(', ') + ']' : '')).join(', ')}`);
  check(scripts.some(script => script.path.endsWith('.py')), 'Python scripts are listed for review before import');

  // 4. Discovery tools an AI uses to recommend skills: browse any repo, preview a candidate, search skills.sh only.
  const browsed = await tool('find_community_skills', { repo: 'anthropics/skills', kind: 'skill' });
  const docx = (browsed.skills ?? []).find(row => row.path === 'skills/docx/SKILL.md');
  check(browsed.repository?.repo === 'anthropics/skills' && browsed.count > 5,
    `find_community_skills repo anthropics/skills: ${browsed.count} skills, ${browsed.bundles} bundles`);
  check(docx?.companion_files > 0, `docx lists its companion files in the repo listing (${docx?.companion_files})`);
  const previewed = await tool('preview_community_skill', { repo: 'anthropics/skills', path: 'skills/docx/SKILL.md', include_files: false });
  check(previewed.bundle?.companion_files?.length === docx?.companion_files && previewed.instructions_markdown?.length > 200,
    `preview_community_skill docx: ${previewed.bundle?.total_files} files, ${previewed.instructions_markdown?.length} chars of instructions`);
  const oneFile = previewed.bundle.companion_files.find(path => path.endsWith('.md') || path.endsWith('.py'));
  if (oneFile) {
    const withFile = await tool('preview_community_skill', { repo: 'anthropics/skills', path: 'skills/docx/SKILL.md', file: oneFile });
    check(withFile.file?.text?.length > 0, `preview_community_skill reads companion file ${oneFile}`);
  }
  const directory = await tool('find_community_skills', { query: 'testing', source: 'skills.sh', limit: 5 });
  check(directory.searched?.[0] === 'skills.sh' && directory.returned <= 5, `skills.sh-only search: ${directory.count} results, ${directory.returned} returned`);

  // 5. MCP prompts, resources and Skill Doctor on the live library (read-only).
  const prompts = (await rpc('prompts/list', {})).prompts ?? [];
  check(prompts.length > 0, `prompts/list exposes ${prompts.length} skills as prompts`);
  if (prompts.length) {
    const first = prompts[0].name;
    const got = await rpc('prompts/get', { name: first, arguments: { task: 'live check' } });
    check(got.messages?.[0]?.content?.text?.length > 50, `prompts/get returns the instructions of ${first}`);
    const read = await rpc('resources/read', { uri: 'skilldial://skills/' + first });
    check(read.contents?.[0]?.text?.includes('name:'), `resources/read returns the SKILL.md of ${first}`);
    const lint = await tool('audit', { skill: first });
    check(typeof lint.score === 'number', `audit scores ${first}: ${lint.score} with ${lint.findings.length} findings`);
  }
} catch (error) {
  failures.push(error.message);
  console.error(error);
} finally {
  child.stdin.end();
  child.kill();
}
console.log(failures.length ? `\n${failures.length} check(s) failed` : '\nAll live checks passed');
process.exit(failures.length ? 1 : 0);
