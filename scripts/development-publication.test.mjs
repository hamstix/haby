import { test } from 'node:test';
import assert from 'node:assert/strict';
import { authorize, checkTags } from './development-publication.mjs';

const source = 'd'.repeat(40);
const context = { repository: 'hamstix/haby', ref: 'refs/heads/main', event: 'workflow_dispatch',
  source, selected: source, main: source, permission: 'maintain', attempt: '1', publish: 'true' };

test('only an explicit fresh selection of current main can publish', () => {
  authorize(context);
  for (const change of [{ repository: 'fork/haby' }, { ref: 'refs/tags/main' }, { event: 'push' },
    { source: 'a'.repeat(40) }, { selected: 'main' }, { main: 'b'.repeat(40) }, { permission: 'read' }, { permission: 'write' },
    { attempt: '2' }, { publish: 'false' }]) assert.throws(() => authorize({ ...context, ...change }));
});

test('reject overwriting a version or moving dev backwards', () => {
  const version = '0.0.0-dev.42.1';
  checkTags([['dev', '0.0.0-dev.9.2']], version);
  assert.throws(() => checkTags([['dev'], ['0.0.0-dev.9.2']], version));
  assert.throws(() => checkTags([[version]], version));
  assert.throws(() => checkTags([['0.0.0-dev.100.1']], version));
  assert.throws(() => checkTags(['dev'], version));
  assert.throws(() => checkTags(null, version));
});