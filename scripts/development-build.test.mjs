import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { linkSync, readFileSync, readdirSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { buildIdentity, archiveNames, seal, verify, verifyOrders } from './development-build.mjs';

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

test('CLI seals the exact Git sample and rejects missing, extra or changed assets and wrong identities', t => {
  const dir = mkdtempSync(join(tmpdir(), 'haby-build-'));
  t.after(() => rmSync(dir, { recursive: true }));
  const assets = join(dir, 'assets'), extracted = join(dir, 'extracted');
  mkdirSync(assets);
  const selected = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
  const id = buildIdentity(selected, '41000', '42', '1');
  const sample = 'haby-orders-source.tar.gz';
  assert.throws(() => seal(assets, id, digest, extracted));
  for (const name of archiveNames) writeFileSync(join(assets, name), name);
  assert.throws(() => seal(assets, id, 'latest', extracted));
  assert.throws(() => seal(assets, { ...id, source: sha }, digest, extracted), /selected commit/);
  const env = { ...process.env, GITHUB_SHA: selected, GITHUB_RUN_ID: id.run, GITHUB_RUN_NUMBER: '42',
    GITHUB_RUN_ATTEMPT: id.attempt, IMAGE_DIGEST: digest };
  execFileSync(process.execPath, ['scripts/development-build.mjs', 'seal', assets, extracted], { env });
  execFileSync(process.execPath, ['scripts/development-build.mjs', 'verify', assets], { env });
  const metadata = JSON.parse(readFileSync(join(assets, 'build-manifest.json')));
  assert.deepEqual(metadata.sample, { name: sample, source: selected });
  assert.equal(metadata.files.length, 4);
  assert.equal(readFileSync(join(assets, 'checksums.sha256'), 'utf8').trim().split('\n').length, 6);
  assert.throws(() => verify(assets, { ...id, run: '41001' }, digest));
  assert.throws(() => verify(assets, id, 'sha256:' + 'c'.repeat(64)));
  mkdirSync(join(assets, 'unreviewed'));
  assert.throws(() => verify(assets, id, digest));
  rmSync(join(assets, 'unreviewed'), { recursive: true });
  const bytes = readFileSync(join(assets, sample));
  rmSync(join(assets, sample));
  assert.throws(() => verify(assets, id, digest));
  writeFileSync(join(assets, sample), 'other');
  assert.throws(() => verify(assets, id, digest));
  writeFileSync(join(assets, sample), bytes);
  verify(assets, id, digest);
  writeFileSync(join(assets, archiveNames[1]), 'other');
  assert.throws(() => verify(assets, id, digest));

  const paths = readdirSync(extracted, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile());
  assert.equal(paths.length, 27);
  const original = execFileSync('git', ['show', selected + ':examples/orders/application.json']);
  const declaration = join(extracted, 'examples/orders/application.json');
  assert.deepEqual(readFileSync(declaration), original);
  const archive = join(dir, 'tampered.tar.gz');
  const names = execFileSync('tar', ['-tf', join(assets, sample)], { encoding: 'utf8' })
    .trimEnd().split(/\r?\n/);
  assert.ok(names.includes('LICENSE'));
  writeFileSync(join(extracted, 'extra.txt'), 'extra');
  function reject(label, entries) {
    execFileSync('tar', ['-czf', archive, ...entries], { cwd: extracted });
    assert.throws(() => verifyOrders(archive, selected, join(dir, label)), assert.AssertionError);
  }
  reject('missing', names.slice(1));
  reject('extra', [...names, 'extra.txt']);
  reject('duplicate', [...names, 'LICENSE']);
  reject('alias', names.map(name => name === 'LICENSE' ? './LICENSE' : name));
  writeFileSync(declaration, '{}');
  reject('changed', names);
  rmSync(declaration);
  linkSync(join(extracted, 'LICENSE'), declaration);
  reject('hardlink', names);
});
