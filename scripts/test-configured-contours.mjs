import { readFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import assert from 'node:assert/strict';
import test from 'node:test';
import { peerFailure } from './test-execution-control.mjs';
import { qualificationFixture } from './qualification-test-fixture.mjs';
import { validateEvidence } from './final-qualification.mjs';
import { configuredContourContract, configuredModes, documentContourContract, verifyConfiguredContours } from './configured-contours.mjs';

const source = 'a'.repeat(40);
const runId = 42;
const attempt = 1;
const method = 'Haby.Kubernetes.Qualification.ConfiguredDeploymentCases.Run';
const plan = JSON.parse(readFileSync(new URL('../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json', import.meta.url)));
plan.configuredContourContract = configuredContourContract;
const knownCases = readFileSync(new URL('kubernetes-qualification-diagnostics.ps1', import.meta.url), 'utf8');
const caseById = new Map(Array.from(knownCases.matchAll(/'PASS configured-([CRBAU][0-9]{2}-[a-zA-Z0-9-]+)'/g),
  match => [match[1].slice(0, 3), `PASS configured-${match[1]}`]));
const historical = 'C01 C02 C03 C04 C05 C06 C13 C07 C12 R01 R04 R06 R05 A01 B01 B02 B03 B04 C08 A02 R02 C09 R03 C10 C11 A03 R07 R08'.split(' ');
const updates = Array.from({ length: 12 }, (_, i) => 'U' + String(i + 1).padStart(2, '0'));
const cleanup = ['Diagnostic workload: valid', 'PASS configured-owned-catalog-cleanup'];
const staged = ['PASS staged protected observation, restart, exact Kubernetes submit, authenticated startup, retirement and Applied',
  'PASS staged owned catalog cleanup', 'Staged harness exit code: 0'];

const document = 'Diagnostic workload: configured corrective document verified';
const documentPlan = { ...plan, configuredContourContract: documentContourContract };

function fixture(withDocument = false) {
  const members = new Map();
  function add(mode, ordinal, lines) {
    const evidence = ['Evidence ID: ' + String(ordinal).repeat(32), 'Run ID: haby179-' + String(ordinal).repeat(12), `Source: ${source}`,
      'Dirty: False', ...lines, 'Harness: PASS', 'Run-owned container and 4 anonymous volumes absent.', 'Run-owned private directory removed.'];
    members.set(`contours/${mode}.txt`, Buffer.from(evidence.join('\n')));
  }
  add('history', 1, [...historical.map(id => caseById.get(id)), ...cleanup]);
  add('update', 2, [caseById.get('B03'), ...updates.map(id => caseById.get(id)), ...cleanup,
    'Diagnostic workload: configured retirement FinalWaitRemaining 101614']);
  add('staged', 5, staged);
  for (const [mode, ordinal, proof] of [
    ['direct', 3, 'PASS mixed direct adoption stage, real delivery, unchanged identities and Applied'],
    ['previous', 4, 'PASS mixed previous-source adoption, authenticated same-UID successor and Applied']
  ]) add(mode, ordinal, [proof, `Migration ${mode} exit: 0`, `PASS migration-${mode}-owned-catalog-cleanup`]);
  if (withDocument) add('document', 6, [document, ...cleanup]);
  return members;
}

test('configured contours bind disjoint proof and cleanup to each member and digest', () => {
  const files = fixture();
  const { cases, receipt } = verifyConfiguredContours(files, plan, source, runId, attempt);
  assert.equal(cases.length, 40);
  assert.equal(new Set(cases.map(row => row.case)).size, 40);
  assert.equal(receipt.runId, runId);
  assert.equal(receipt.attempt, attempt);
  assert.equal(receipt.contours.length, 5);
  for (const row of receipt.contours) {
    assert.equal(row.sha256, createHash('sha256').update(files.get(`contours/${row.mode}.txt`)).digest('hex'));
  }
});

for (const [name, mode, old, replacement] of [
  ['foreign source', 'update', source, 'b'.repeat(40)],
  ['foreign run reuse', 'update', `Run ID: haby179-${'2'.repeat(12)}`, `Run ID: haby179-${'1'.repeat(12)}`],
  ['duplicate case', 'update', caseById.get('U12'), caseById.get('U11')],
  ['missing B03', 'update', caseById.get('B03'), ''],
  ['failed cleanup', 'staged', staged[1], 'cleanup: FAIL'],
  ['wrong migration mode', 'direct', 'Migration direct exit: 0', 'Migration previous exit: 0'],
  ['missing migration cleanup', 'previous', 'PASS migration-previous-owned-catalog-cleanup', ''],
  ['missing node cleanup', 'previous', 'Run-owned private directory removed.', '']
]) test(`configured contours reject ${name}`, () => {
  const members = fixture();
  const key = `contours/${mode}.txt`;
  const content = members.get(key).toString();
  assert.ok(content.includes(old));
  members.set(key, Buffer.from(content.replace(old, replacement)));
  assert.throws(() => verifyConfiguredContours(members, plan, source, runId, attempt), /Invalid configured contour/);
});

test('configured contours reject missing members and unsupported receipt routes', () => {
  const members = fixture();
  members.delete('contours/update.txt');
  assert.throws(() => verifyConfiguredContours(members, plan, source, runId, attempt), /Invalid configured contour/);
  assert.throws(() => verifyConfiguredContours(fixture(), { ...plan, configuredContourContract: null }, source, runId, attempt), /Invalid configured contour/);
  assert.throws(() => verifyConfiguredContours(fixture(), plan, source, runId, 0), /Invalid configured contour/);
});

test('configured routing preserves the marker-free and five-member states', () => {
  assert.deepEqual(configuredModes(undefined), []);
  assert.deepEqual(configuredModes(configuredContourContract), ['history', 'update', 'staged', 'direct', 'previous']);
  assert.deepEqual(configuredModes(documentContourContract), [...configuredModes(configuredContourContract), 'document']);
  for (const bad of [null, '', 'isolated-configured-v3']) assert.throws(() => configuredModes(bad), /Invalid configured contour/);
  assert.throws(() => verifyConfiguredContours(fixture(true), plan, source, runId, attempt), /inventory/);
  const old = verifyConfiguredContours(fixture(), plan, source, runId, attempt);
  const activated = verifyConfiguredContours(fixture(true), documentPlan, source, runId, attempt);
  assert.deepEqual(activated.cases, old.cases);
  assert.equal(activated.receipt.contract, documentContourContract);
  assert.equal(activated.receipt.contours.length, 6);
  assert.throws(() => verifyConfiguredContours(fixture(), documentPlan, source, runId, attempt), /document/);
});

for (const [name, old, replacement] of [
  ['missing proof', document, ''],
  ['duplicate proof', document, `${document}\n${document}`],
  ['failed harness', 'Harness: PASS', 'Harness: FAIL'],
  ['missing catalog cleanup', cleanup[1], ''],
  ['foreign source', source, 'b'.repeat(40)],
  ['duplicate owner', 'haby179-' + '6'.repeat(12), 'haby179-' + '1'.repeat(12)]
]) test(`document contour rejects ${name}`, () => {
  const members = fixture(true);
  const key = 'contours/document.txt';
  const content = members.get(key).toString();
  assert.ok(content.includes(old));
  members.set(key, Buffer.from(content.replace(old, replacement)));
  assert.throws(() => verifyConfiguredContours(members, documentPlan, source, runId, attempt), /document/);
});

test('document proof cannot also appear on History in the six-member contract', () => {
  const members = fixture(true);
  const key = 'contours/history.txt';
  members.set(key, Buffer.concat([members.get(key), Buffer.from(`\n${document}`)]));
  assert.throws(() => verifyConfiguredContours(members, documentPlan, source, runId, attempt), /history/);
});

for (const [withDocument, candidatePlan] of [[false, plan], [true, documentPlan]])
test(`installed Merge and Final bind split receipt digest or invocation (${candidatePlan.configuredContourContract})`, () => {
  const members = fixture(withDocument);
  const { cases, receipt } = verifyConfiguredContours(members, candidatePlan, source, runId, attempt);
  for (const purpose of ['merge', 'release']) {
    const full = qualificationFixture({ merge: source });
    full.plan.configuredContourContract = candidatePlan.configuredContourContract;
    full.plan.entries = full.plan.entries.filter(row => row.gate !== 'kubernetes-configured-deployment')
      .concat(plan.entries.filter(row => row.gate === 'kubernetes-configured-deployment'));
    const configured = full.artifacts.get(full.names.configured);
    for (const [file, contents] of members) configured.set(file, contents);
    configured.set('evidence.txt', members.get('contours/history.txt'));
    full.put('configured', 'cases.json', cases);
    full.put('configured', 'gate.json', { source, status: 'complete', gate: 'kubernetes-configured-deployment', cases: 40, dirty: false });
    full.put('configured', 'contours.json', receipt);
    assert.ok(validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId)
      .some(gate => gate.gate === 'kubernetes-configured-deployment' && gate.cases === 40));
    assert.throws(() => validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId + 1), /contour assurance failed/);
    full.put('configured', 'contours.json', { ...receipt, attempt: attempt + 1 });
    assert.throws(() => validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId), /contour assurance failed/);
    full.put('configured', 'contours.json', receipt);
    const requiredMember = withDocument ? 'contours/document.txt' : 'contours/update.txt';
    configured.delete(requiredMember);
    assert.throws(() => validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId), /contour assurance failed/);
    configured.set(requiredMember, members.get(requiredMember));
    const changed = structuredClone(receipt);
    changed.contours.at(-1).sha256 = 'f'.repeat(64);
    full.put('configured', 'contours.json', changed);
    assert.throws(() => validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId), /contour assurance failed/);
  }
});
test('only exact configured mandatory members can stop same-candidate peers', () => {
  const repository = 'example/project';
  const base = { id: runId, run_attempt: attempt, path: '.github/workflows/kubernetes-deployment-kernel.yml',
    repository: { full_name: repository }, event: 'pull_request', display_title: `Haby tests ${source} merge` };
  for (const mode of configuredModes(documentContourContract)) {
    const job = { id: 5, name: `workloads / configured-${mode}`, status: 'completed', conclusion: 'failure' };
    const run = { ...base, jobs: [job] };
    assert.equal(peerFailure(repository, source, [run])?.gate, `configured-${mode}`);
    assert.equal(peerFailure(repository, 'b'.repeat(40), [run]), null);
    assert.equal(peerFailure(repository, source, [{ ...run, jobs: [{ ...job, name: 'Focused configured UPDATE diagnostic' }] }]), null);
  }
});
test('marker-free Merge and Final retain the original configured cleanup contract', () => {
  for (const purpose of ['merge', 'release']) {
    const full = qualificationFixture({ merge: source });
    assert.ok(validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId)
      .some(gate => gate.gate === 'kubernetes-configured-deployment'));
    const original = full.artifacts.get(full.names.configured).get('evidence.txt').toString();
    for (const line of ['Diagnostic workload: configured retirement DrainComplete',
      'PASS configured-owned-namespace-absent', 'PASS configured-owned-catalog-cleanup',
      'Run-owned private directory removed.', 'Run-owned container and 4 anonymous volumes absent.']) {
      assert.ok(original.includes(line));
      full.put('configured', 'evidence.txt', original.replace(line, ''));
      assert.throws(() => validateEvidence(full.identity, full.plan, full.artifacts, attempt, null, purpose, runId), /cleanup|lifecycle member/);
    }
  }
});
