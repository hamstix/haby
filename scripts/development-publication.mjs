import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

export function authorize({ repository, ref, event, source, selected, main, permission, attempt, publish }) {
  assert.equal(repository, 'hamstix/haby');
  assert.equal(ref, 'refs/heads/main');
  assert.equal(event, 'workflow_dispatch');
  assert.match(source, /^[0-9a-f]{40}$/);
  assert.equal(source, selected);
  assert.equal(source, main);
  assert.ok(['maintain', 'admin'].includes(permission));
  assert.equal(attempt, '1', 'A new publication requires a new manual selection');
  assert.equal(publish, 'true');
}

export function checkTags(groups, version) {
  assert.ok(Array.isArray(groups) && groups.every(Array.isArray));
  const tags = groups.flat();
  assert.ok(Array.isArray(tags) && tags.every(t => typeof t === 'string'));
  const development = /^0\.0\.0-dev\.([1-9]\d*)\.([1-9]\d*)$/;
  const [, run, attempt] = version.match(development);
  const versions = tags.map(tag => tag.match(development)).filter(Boolean);
  for (const group of groups)
    if (group.includes('dev')) assert.ok(group.some(tag => development.test(tag)), 'Unknown dev provenance');
  for (const [, r, a] of versions)
    assert.ok(BigInt(r) < BigInt(run) || (r === run && BigInt(a) < BigInt(attempt)), 'Version exists or is stale');
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const env = process.env;
  const api = path => JSON.parse(execFileSync('gh', ['api', path], { encoding: 'utf8' }));
  const repo = 'repos/hamstix/haby';
  authorize({ repository: env.GITHUB_REPOSITORY, ref: env.GITHUB_REF, event: env.GITHUB_EVENT_NAME,
    source: env.GITHUB_SHA, selected: env.SELECTED, main: api(repo + '/git/ref/heads/main').object.sha,
    permission: api(repo + '/collaborators/' + encodeURIComponent(env.GITHUB_ACTOR) + '/permission').role_name,
    attempt: env.GITHUB_RUN_ATTEMPT, publish: env.PUBLISH });
}