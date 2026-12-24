import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { copyFileSync, lstatSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';

const targets = ['linux-x64', 'win-x64'];
const products = { server: ['haby-server'], tools: ['habyctl', 'habydev'] };
const archive = (product, target) => 'haby-' + product + '-' + target + (target === 'win-x64' ? '.zip' : '.tar.gz');
const files = targets.flatMap(target => Object.keys(products).map(product => ({ target, name: archive(product, target) })));
export const archiveNames = files.map(file => file.name);
const manifest = 'build-manifest.json', sums = 'checksums.sha256';

export function buildIdentity(source, run, number, attempt) {
  assert.match(source, /^[0-9a-f]{40}$/);
  for (const id of [run, number, attempt]) assert.match(id, /^[1-9][0-9]*$/);
  return { version: '0.0.0-dev.' + number + '.' + attempt, source, run, attempt };
}

function contents(dir, identity, digest) {
  assert.match(digest, /^sha256:[0-9a-f]{64}$/);
  const image = { repository: 'ghcr.io/hamstix/haby', platform: 'linux/amd64', tag: identity.version, digest };
  const json = JSON.stringify({ ...identity, files, image }, null, 2) + '\n';
  const checksums = [...archiveNames, manifest].map(name => {
    const bytes = name === manifest ? Buffer.from(json) : readFileSync(join(dir, name));
    assert.ok(bytes.length > 0);
    return createHash('sha256').update(bytes).digest('hex') + '  ' + name + '\n';
  }).join('');
  return { json, checksums };
}

function exactDirectory(dir, names) {
  assert.deepEqual(readdirSync(dir).sort(), [...names].sort());
  for (const name of names) assert.ok(lstatSync(join(dir, name)).isFile());
}

export function seal(dir, identity, digest) {
  exactDirectory(dir, archiveNames);
  const { json, checksums } = contents(dir, identity, digest);
  writeFileSync(join(dir, manifest), json);
  writeFileSync(join(dir, sums), checksums);
}

export function verify(dir, identity, digest) {
  exactDirectory(dir, [...archiveNames, manifest, sums]);
  const { json, checksums } = contents(dir, identity, digest);
  assert.equal(readFileSync(join(dir, manifest), 'utf8'), json);
  assert.equal(readFileSync(join(dir, sums), 'utf8'), checksums);
}

function packageOrExtract(mode, target, root, dir) {
  assert.ok(targets.includes(target));
  const windows = target === 'win-x64';
  assert.equal(windows, process.platform === 'win32');
  const ext = windows ? '.exe' : '';
  const published = { 'haby-server': 'Haby.Operator.Host', habyctl: 'habyctl', habydev: 'Haby.Developer' };
  for (const [product, tools] of Object.entries(products)) {
    const names = tools.map(name => name + ext);
    const stage = join(root, product);
    mkdirSync(stage);
    const path = resolve(dir, archive(product, target));
    if (mode === 'pack') {
      tools.forEach((name, i) => copyFileSync(join(root, published[name], published[name] + ext), join(stage, names[i])));
      execFileSync('tar', [windows ? '-acf' : '-czf', path, ...names], { cwd: stage });
    } else {
      const entries = execFileSync('tar', ['-tf', path], { encoding: 'utf8' }).trimEnd().split(/\r?\n/);
      assert.deepEqual(entries.sort(), [...names].sort());
      execFileSync('tar', ['-xf', path], { cwd: stage });
    }
    exactDirectory(stage, names);
    if (!windows) for (const name of names) assert.ok(lstatSync(join(stage, name)).mode & 0o111);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const [mode, dir, target, root] = process.argv.slice(2);
  if (mode === 'pack' || mode === 'extract') packageOrExtract(mode, target, root, dir);
  else {
    assert.ok(mode === 'seal' || mode === 'verify');
    const { GITHUB_SHA, GITHUB_RUN_ID, GITHUB_RUN_NUMBER, GITHUB_RUN_ATTEMPT, IMAGE_DIGEST } = process.env;
    const id = buildIdentity(GITHUB_SHA, GITHUB_RUN_ID, GITHUB_RUN_NUMBER, GITHUB_RUN_ATTEMPT);
    (mode === 'seal' ? seal : verify)(dir, id, IMAGE_DIGEST);
  }
}