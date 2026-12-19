import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { rankByQuery, searchRank } from '../../src/SkillSync.Daemon/wwwroot/js/state.js';

const skill = (name, extra = {}) => ({ name, title: extra.title ?? '', tags: extra.tags ?? [], description: extra.description ?? '', ...extra });

test('search ranks exact names, then prefixes, then contains, then tags, then prose, then the rest', () => {
  const skills = [
    skill('notes', { description: 'Mentions pdf in passing' }),
    skill('commit-messages', { tags: ['pdf'] }),
    skill('pdf'),
    skill('fill-pdf-forms'),
    skill('pdf-forms'),
    skill('body-only')
  ];
  const ordered = rankByQuery(skills, 'pdf').map(item => item.name);
  assert.deepEqual(ordered, ['pdf', 'pdf-forms', 'fill-pdf-forms', 'commit-messages', 'notes', 'body-only']);
});

test('a multi-word query matches the slug and the title, and system skills rank like any other', () => {
  assert.equal(searchRank(skill('pdf-forms'), 'PDF Forms'), 0);
  assert.equal(searchRank(skill('x', { title: 'PDF Forms' }), 'pdf forms'), 0);
  assert.equal(searchRank(skill('00-skilldial-bootstrap', { source_category: 'system' }), 'skilldial'), 2);
  assert.equal(searchRank(skill('00-skilldial-bootstrap'), '00-skilldial'), 1);
});

test('ties keep the caller order, and an empty query only applies that order', () => {
  const skills = [skill('b-api'), skill('a-api'), skill('api')];
  const byName = (a, b) => a.name.localeCompare(b.name);
  assert.deepEqual(rankByQuery(skills, 'api', byName).map(item => item.name), ['api', 'a-api', 'b-api']);
  assert.deepEqual(rankByQuery(skills, '  ', byName).map(item => item.name), ['a-api', 'api', 'b-api']);
});

test('search and text inputs default to no autocomplete; search inputs are not spell-checked', async () => {
  const source = await readFile(new URL('../../src/SkillSync.Daemon/wwwroot/js/ui.js', import.meta.url), 'utf8');
  assert.match(source, /if \(tag === 'input'\) attributes = inputDefaults\(attributes\)/);
  assert.match(source, /autocomplete: 'off'/);
  assert.match(source, /type === 'search' \? \{ spellcheck: 'false' \}/);
});
