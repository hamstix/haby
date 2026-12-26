import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { copyFileSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';

const targets = ['linux-x64', 'win-x64'];
const products = { server: ['haby-server'], tools: ['habyctl', 'habydev'] };
const archive = (product, target) => 'haby-' + product + '-' + target + (target === 'win-x64' ? '.zip' : '.tar.gz');
const files = targets.flatMap(target => Object.keys(products).map(product => ({ target, name: archive(product, target) })));
export const archiveNames = files.map(file => file.name);
const manifest = 'build-manifest.json', sums = 'checksums.sha256';

const sample = 'haby-orders-source.tar.gz';
const orderFiles = [
  'Directory.Build.props',
  'Directory.Packages.props',
  'LICENSE',
  'examples/orders/Dockerfile',
  'examples/orders/NuGet.Config',
  'examples/orders/OrderStore.cs',
  'examples/orders/Orders.csproj',
  'examples/orders/Program.cs',
  'examples/orders/README.md',
  'examples/orders/application.json',
  'examples/orders/packages.lock.json',
  'global.json',
  'src/Haby.Configuration.Client/AssemblyInfo.cs',
  'src/Haby.Configuration.Client/ExactConfigurationClient.cs',
  'src/Haby.Configuration.Client/Haby.Configuration.Client.csproj',
  'src/Haby.Configuration.Client/ProjectedCredentialFile.cs',
  'src/Haby.Configuration.Client/RuntimeBootstrapChannel.cs',
  'src/Haby.Configuration.Client/RuntimeStartupClient.cs',
  'src/Haby.Configuration.Client/RuntimeStartupDocuments.cs',
  'src/Haby.Configuration.Client/RuntimeStartupOptions.cs',
  'src/Haby.Configuration.Client/packages.lock.json',
  'src/Haby.Configuration.Contracts/DeliverConfigurationReply.Diagnostics.cs',
  'src/Haby.Configuration.Contracts/Haby.Configuration.Contracts.csproj',
  'src/Haby.Configuration.Contracts/RuntimeBootstrap.cs',
  'src/Haby.Configuration.Contracts/RuntimeDeliveryReasons.cs',
  'src/Haby.Configuration.Contracts/configuration_delivery.proto',
  'src/Haby.Configuration.Contracts/packages.lock.json',
];

function gitBlob(source, name) {
  return execFileSync('git', ['cat-file', 'blob', source + ':' + name]);
}

export function verifyOrders(archive, source, extracted) {
  const list = flags => execFileSync('tar', [flags, archive], { encoding: 'utf8' }).replace(/\r?\n$/, '').split(/\r?\n/);
  assert.deepEqual(list('-tzf').sort(), orderFiles);
  const modes = list('-tvzf');
  assert.ok(modes.length === orderFiles.length && modes.every(entry => entry.startsWith('-')));
  mkdirSync(extracted);
  execFileSync('tar', ['-xzf', archive, '-C', extracted]);
  for (const name of orderFiles) {
    const file = join(extracted, name);
    const stat = lstatSync(file);
    assert.ok(stat.isFile() && stat.nlink === 1);
    assert.deepEqual(readFileSync(file), gitBlob(source, name));
  }
}

function packageOrders(dir, source, extracted) {
  assert.ok(extracted, 'Fresh extraction directory required');
  const git = (...args) => execFileSync('git', args, { encoding: 'utf8' }).trimEnd();
  assert.equal(git('rev-parse', 'HEAD'), source, 'Expected the selected commit');
  const tracked = git('ls-tree', '-r', source, '--', ...orderFiles).split(/\r?\n/);
  assert.deepEqual(tracked.map(line => {
    assert.match(line, /^100644 blob [a-f0-9]{40}\t/);
    return line.split('\t')[1];
  }), orderFiles);
  const stage = mkdtempSync(join(tmpdir(), 'orders-'));
  const archive = resolve(dir, sample);
  try {
    for (const name of orderFiles) {
      const file = join(stage, name);
      mkdirSync(dirname(file), { recursive: true });
      writeFileSync(file, gitBlob(source, name));
    }
    execFileSync('tar', ['-czf', archive, ...orderFiles], { cwd: stage });
  } finally {
    rmSync(stage, { recursive: true });
  }
  verifyOrders(archive, source, extracted);
}

export function buildIdentity(source, run, number, attempt) {
  assert.match(source, /^[0-9a-f]{40}$/);
  for (const id of [run, number, attempt]) assert.match(id, /^[1-9][0-9]*$/);
  return { version: '0.0.0-dev.' + number + '.' + attempt, source, run, attempt };
}

function contents(dir, identity, digest) {
  const image = { repository: 'ghcr.io/hamstix/haby', platform: 'linux/amd64', tag: identity.version, digest };
  const json = JSON.stringify({ ...identity, files, sample: { name: sample, source: identity.source }, image }, null, 2) + '\n';
  const checksums = [...archiveNames, sample, manifest].map(name => {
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

export function seal(dir, identity, digest, extracted) {
  assert.match(digest, /^sha256:[0-9a-f]{64}$/);
  exactDirectory(dir, archiveNames);
  packageOrders(dir, identity.source, extracted);
  const { json, checksums } = contents(dir, identity, digest);
  writeFileSync(join(dir, manifest), json);
  writeFileSync(join(dir, sums), checksums);
}

export function verify(dir, identity, digest) {
  assert.match(digest, /^sha256:[0-9a-f]{64}$/);
  exactDirectory(dir, [...archiveNames, sample, manifest, sums]);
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
    if (mode === 'seal') seal(dir, id, IMAGE_DIGEST, target);
    else verify(dir, id, IMAGE_DIGEST);
  }
}