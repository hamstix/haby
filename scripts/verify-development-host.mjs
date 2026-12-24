// Run from the extracted download with no checkout. Only a new loopback cluster is eligible.
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { once } from 'node:events';
import { existsSync, mkdtempSync, rmSync, writeFileSync, unlinkSync } from 'node:fs';
import { connect, createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const [version, pgBin, image] = process.argv.slice(2);
assert.match(version, /^0\.0\.0-dev\.[1-9]\d*\.[1-9]\d*$/);
const windows = process.platform === 'win32';
const extension = windows ? '.exe' : '';
const loopback = '127.0.0.1';
const executable = resolve('server', 'haby-server' + extension);
const env = { ...process.env };
for (const key of Object.keys(env)) if (/^(Haby__|PG|DOTNET_|ASPNETCORE_|GITHUB_|ACTIONS_)/i.test(key)) delete env[key];
const options = { env, windowsHide: true, timeout: 60000, stdio: ['ignore', 'pipe', 'ignore'], encoding: 'utf8' };
const docker = args => execFileSync('docker', args, options);
const pg = (cmd, args, extra = {}) => execFileSync(join(pgBin, cmd + extension), args, {
  ...options, env: { ...env, ...extra }, stdio: cmd === 'psql' ? options.stdio : 'ignore'
});
// The runner may have an SDK. Give the downloaded binaries neither SDK lookup nor a usable runtime root.
const target = Object.fromEntries(Object.entries(env).filter(([key]) =>
  /^(home|userprofile|localappdata|appdata|systemroot|windir|systemdrive|temp|tmp|tmpdir|lang)$/i.test(key)));
target.DOTNET_ROOT = target.DOTNET_ROOT_X64 = resolve('empty');
target.DOTNET_MULTILEVEL_LOOKUP = '0';
target.PATH = resolve('empty');

async function freePort() {
  const listener = createServer().listen(0, loopback);
  await once(listener, 'listening');
  const port = listener.address().port;
  listener.close();
  await once(listener, 'close');
  return String(port);
}

async function reachable(port) {
  const socket = connect(Number(port), loopback);
  try { await once(socket, 'connect'); return true; }
  catch { return false; }
  finally { socket.destroy(); }
}

if (image) {
  assert.equal(image, 'haby-development:verified');
  assert.equal(docker(['run', '--rm', image, '--version']).trim(), version);
} else {
  for (const name of ['habyctl', 'habydev', 'haby-server']) {
    const file = name === 'haby-server' ? executable : resolve('tools', name + extension);
    const run = arg => execFileSync(file, [arg], { ...options, env: target }).trim();
    assert.equal(run('--version'), version);
    if (name !== 'haby-server') assert.match(run('--help'), /--help/);
    console.log(name + ' version verified');
  }
}

const root = mkdtempSync(join(tmpdir(), 'haby-rehearsal-'));
const data = join(root, 'data'), pw = join(root, 'pw');
const secret = randomBytes(32).toString('hex');
const pgPort = await freePort();
const sql = query => pg('psql', ['-XAtqw', '-h', loopback, '-p', pgPort, '-U', 'postgres', '-d', 'postgres',
  '-v', 'ON_ERROR_STOP=1', '-c', query], { PGPASSWORD: secret, PGCONNECT_TIMEOUT: '3' }).trim();
let started = false;
try {
  writeFileSync(pw, secret + '\n', { mode: 0o600, flag: 'wx' });
  try {
    pg('initdb', ['-D', data, '--username=postgres', '--auth=scram-sha-256', '--pwfile=' + pw, '--encoding=UTF8', '--locale=C']);
  } finally { unlinkSync(pw); }
  // Debian's shared socket directory can require service-account privileges.
  const listen = '-h 127.0.0.1 -p ' + pgPort + (windows ? '' : ' -c unix_socket_directories=');
  pg('pg_ctl', ['start', '-D', data, '-l', join(root, 'server.log'), '-o', listen, '-w', '-t', '30']);
  started = true;
  assert.equal(resolve(sql('SHOW data_directory')), resolve(data));
  assert.equal(sql('SHOW listen_addresses'), loopback);
  const port = await freePort();
  const config = { Haby__Port: port, Haby__Tls__Enabled: 'false', Haby__ListenAddress: loopback,
    Haby__PostgreSql__ConnectionString: 'Host=127.0.0.1;Port=' + pgPort + ';Database=postgres;Username=postgres;Password=' + secret };
  let container, child;
  try {
    if (image) {
      container = execFileSync('docker', ['run', '-d', '--network', 'host', ...Object.keys(config).flatMap(k => ['-e', k]), image],
        { ...options, env: { ...env, ...config } }).trim();
      assert.match(container, /^[0-9a-f]{64}$/);
    } else {
      child = spawn(executable, [], { env: { ...target, ...config }, windowsHide: true, stdio: 'ignore' });
      await once(child, 'spawn');
    }
    for (let i = 0; i < 120 && !await reachable(port); i++) {
      if (child?.exitCode != null) throw new Error('Host exited before readiness');
      await delay(500);
    }
    assert.ok(await reachable(port), 'Host did not listen after migration');
    assert.ok(Number(sql('SELECT count(*) FROM "__EFMigrationsHistory"')) > 0);
    if (container) assert.equal(docker(['inspect', '-f', '{{.State.Running}}', container]).trim(), 'true');
    else assert.equal(child.exitCode, null);
    console.log('Host listening on loopback with migrated disposable catalog');
  } finally {
    if (container) { docker(['stop', container]); docker(['rm', container]); }
    if (child?.pid && child.exitCode === null && child.signalCode === null) {
      const exited = once(child, 'exit');
      child.kill('SIGTERM');
      await exited;
    }
  }
} finally {
  if (started || existsSync(join(data, 'postmaster.pid'))) {
    pg('pg_ctl', ['stop', '-D', data, '-m', 'fast', '-w', '-t', '30']);
    assert.ok(!existsSync(join(data, 'postmaster.pid')));
    rmSync(root, { recursive: true });
    console.log('Owned cluster stopped and removed');
  }
}