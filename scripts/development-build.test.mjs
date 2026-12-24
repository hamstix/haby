import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { buildIdentity, archiveNames, seal, verify } from './development-build.mjs';

const sha = 'a'.repeat(40);
const digest = 'sha256:' + 'b'.repeat(64);

test('development identity pins the full source, run and attempt', () => {
  const identity = buildIdentity(sha, '41000', '42', '1');
  assert.equal(identity.version, '0.0.0-dev.42.1');
  assert.throws(() => buildIdentity(sha.slice(0, 8), '41000', '42', '1'));
  assert.throws(() => buildIdentity(sha, '41000', '42', '0'));
  assert.throws(() => buildIdentity(sha, '41000', '42', '1\n'));
  assert.deepEqual(archiveNames, ['haby-server-linux-x64.tar.gz', 'haby-tools-linux-x64.tar.gz',
    'haby-server-win-x64.zip', 'haby-tools-win-x64.zip']);
});

test('reject other runs, substituted image, missing assets, changed bytes and extra files', t => {
  const dir = mkdtempSync(join(tmpdir(), 'haby-build-'));
  t.after(() => rmSync(dir, { recursive: true }));
  const id = buildIdentity(sha, '41000', '42', '1');
  assert.throws(() => seal(dir, id, digest));
  for (const name of archiveNames) writeFileSync(join(dir, name), name);
  assert.throws(() => seal(dir, id, 'latest'));
  seal(dir, id, digest);
  verify(dir, id, digest);
  assert.throws(() => verify(dir, buildIdentity(sha, '41001', '42', '1'), digest));
  assert.throws(() => verify(dir, id, 'sha256:' + 'c'.repeat(64)));
  mkdirSync(join(dir, 'unreviewed'));
  assert.throws(() => verify(dir, id, digest));
  rmSync(join(dir, 'unreviewed'), { recursive: true });
  writeFileSync(join(dir, archiveNames[1]), 'other');
  assert.throws(() => verify(dir, id, digest));
});