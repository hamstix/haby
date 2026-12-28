import { createHash } from 'node:crypto';
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

export const configuredContourContract = 'isolated-configured-v1';
export const documentContourContract = 'isolated-configured-v2';
const directTargetContourContract = 'isolated-configured-v3';
const legacyModes = ['history', 'update', 'staged', 'direct', 'previous'];
export function configuredModes(contract) {
  if (contract === undefined) return [];
  if (contract === configuredContourContract) return legacyModes;
  if (contract === documentContourContract) return [...legacyModes, 'document'];
  if (contract === directTargetContourContract) return ['history', 'update', 'staged', 'direct', 'document'];
  throw new Error('Invalid configured contour: unsupported contract.');
}
const documentProof = 'Diagnostic workload: configured corrective document verified';
const configuredGate = 'kubernetes-configured-deployment';
const method = 'Haby.Kubernetes.Qualification.ConfiguredDeploymentCases.Run';
const historyIds = 'C01 C02 C03 C04 C05 C06 C13 C07 C12 R01 R04 R06 R05 A01 B01 B02 B03 B04 C08 A02 R02 C09 R03 C10 C11 A03 R07 R08'.split(' ');
const updateIds = Array.from({ length: 12 }, (_, i) => 'U' + String(i + 1).padStart(2, '0'));
const migrationProof = {
  direct: 'PASS mixed direct adoption stage, real delivery, unchanged identities and Applied',
  previous: 'PASS mixed previous-source adoption, authenticated same-UID successor and Applied'
};
const directTargetProof = 'PASS mixed direct target adoption, old-to-new rollout, same Deployment UID, authorized delivery and persisted Applied';
const hash = data => createHash('sha256').update(data).digest('hex');
const member = mode => `contours/${mode}.txt`;
const check = (condition, name) => { if (!condition) throw new Error(`Invalid configured contour: ${name}.`); };
const count = (lines, expected) => lines.filter(line => line === expected).length;

const settingsReceipts = [
  'Q422 adopted Deployment and Service verified',
  'Q422 original Pod delivery verified',
  'Q422 Plan and Commit verified in-place delivery reuse',
  'Q422 lost PATCH reply recovered after restart with one write',
  'Q422 distinct retained and new Pods verified unchanged delivery',
  'Q422 Applied with unchanged Deployment template and Service',
  'Q422 namespace and owned catalog cleanup verified',
];

const replacementReceipts = [
  'Q459 fresh startup settings mounts and both routes verified',
  'Q459 replacement committed exact scoped approval',
  'Q459 interrupted after deletion and resumed without duplicate writes',
  'Q459 replacement startup settings mounts and both routes verified',
  'Q459 Deployment changed Services and storage retained',
  'Q459 namespaces claims and volumes absent',
  'Q459 owned catalog cleanup verified',
];

export function verifyConfiguredContours(files, plan, source, runId, attempt) {
  check(/^[0-9a-f]{40}$/.test(source) && Number.isSafeInteger(runId) && runId > 0 &&
    Number.isSafeInteger(attempt) && attempt > 0, 'identity');
  const contract = plan.configuredContourContract;
  const modes = configuredModes(contract);
  const directTarget = contract === directTargetContourContract;
  check(modes.length > 0, 'identity');
  const expected = plan.entries.filter(row => row.gate === configuredGate);
  check(expected.length === 40 && expected.every(row => row.method === method && row.suite === 'api-consumer'), 'ledger');
  const cases = [];
  const receipts = [];
  const runIds = new Set();
  const evidenceIds = new Set();
  for (const mode of modes) {
    const bytes = files.get(member(mode));
    check(Buffer.isBuffer(bytes) && bytes.length > 0 && bytes.length <= 1024 * 1024, mode);
    const lines = bytes.toString('utf8').split(/\r?\n/);
    const run = lines.filter(line => /^Run ID: haby179-[0-9a-f]{12}$/.test(line));
    const evidence = lines.filter(line => /^Evidence ID: [0-9a-f]{32}$/.test(line));
    check(run.length === 1 && evidence.length === 1 && !runIds.has(run[0]) && !evidenceIds.has(evidence[0]) &&
      lines.filter(line => line.startsWith('Source: ')).length === 1 && count(lines, `Source: ${source}`) === 1 &&
      lines.filter(line => line.startsWith('Dirty: ')).length === 1 && count(lines, 'Dirty: False') === 1 && count(lines, 'Harness: PASS') === 1 &&
      count(lines, 'Run-owned private directory removed.') === 1 &&
      lines.filter(line => /^Run-owned container and [0-9]+ anonymous volumes absent\.$/.test(line)).length === 1 &&
      !lines.some(line => /^(?:FAIL |Harness: FAIL|Failure:|.*cleanup: FAIL|.*stop: FAIL|Evidence write: FAIL)/.test(line)), mode);
    const settings = directTarget && mode === 'update' ? settingsReceipts : [];
    const cleanup = lines.indexOf('PASS configured-owned-catalog-cleanup');
    check(lines.filter(line => line.startsWith('Q422')).join('\n') === settings.join('\n') &&
      (!settings.length || lines.findIndex(line => line.startsWith('PASS configured-U12-')) < cleanup) &&
      settings.every(line => cleanup < lines.indexOf(line) && lines.indexOf('Diagnostic workload: valid') < lines.indexOf(line) &&
        lines.indexOf(line) < lines.indexOf('Harness: PASS')), mode);
    const expectedReplacement = directTarget && mode === 'staged' ? replacementReceipts : [];
    check(lines.filter(line => line.startsWith('Q459')).join('\n') === expectedReplacement.join('\n') &&
      expectedReplacement.every(line => lines.indexOf('Staged harness exit code: 0') < lines.indexOf(line) &&
        lines.indexOf(line) < lines.indexOf('Harness: PASS')), mode);
    runIds.add(run[0]);
    evidenceIds.add(evidence[0]);
    receipts.push({ mode, run: run[0].slice(8), evidence: evidence[0].slice(13), sha256: hash(bytes) });

    const ids = lines.flatMap(line => {
      const match = /^PASS configured-([CRBAU][0-9]{2}-[a-zA-Z0-9-]+)$/.exec(line);
      return match ? [match[1]] : [];
    });
    if (directTarget) {
      const expectedMigrationReceipts = mode === 'direct' ? 1 : 0;
      check((mode === 'direct' || count(lines, directTargetProof) === 0) &&
        count(lines, migrationProof.direct) === 0 && count(lines, migrationProof.previous) === 0 &&
        lines.filter(line => /^Migration (direct|previous) exit: /.test(line)).length === expectedMigrationReceipts &&
        lines.filter(line => /^PASS migration-(direct|previous)-owned-catalog-cleanup$/.test(line)).length === expectedMigrationReceipts, mode);
    }
    if ((contract === documentContourContract || directTarget) && mode !== 'document')
      check(count(lines, documentProof) === 0, mode);
    if (mode === 'document') {
      check(ids.length === 0 && ['Diagnostic workload: valid', documentProof,
        'PASS configured-owned-catalog-cleanup'].every(line => count(lines, line) === 1), mode);
    } else if (mode === 'history' || mode === 'update') {
      check(['Diagnostic workload: valid', 'PASS configured-owned-catalog-cleanup'].every(line => count(lines, line) === 1), mode);
      const exported = mode === 'update' ? ids.filter(id => id.startsWith('U')) : ids;
      const requiredIds = mode === 'history' ? historyIds : updateIds;
      check(exported.map(id => id.slice(0, 3)).join(' ') === requiredIds.join(' '), mode);
      if (mode === 'update') {
        check(ids.filter(id => id === 'B03-native-batch-complete-fresh-exact-generations-zero-extra-writes').length === 1 &&
          ids.findIndex(id => id.startsWith('B03-')) < ids.findIndex(id => id.startsWith('U01-')) &&
          lines.filter(line => /^Diagnostic workload: configured retirement FinalWaitRemaining [0-9]+$/.test(line)).length === 1, mode);
      }
      cases.push(...exported.map(id => ({ method, case: hash(`${method}\n${id}`), outcome: 'Passed' })));
    } else if (mode === 'staged') {
      check(ids.length === 0 && ['PASS staged protected observation, restart, exact Kubernetes submit, authenticated startup, retirement and Applied',
        'PASS staged owned catalog cleanup', 'Staged harness exit code: 0'].every(line => count(lines, line) === 1), mode);
    } else {
      check(ids.length === 0 && [directTarget ? directTargetProof : migrationProof[mode], `Migration ${mode} exit: 0`,
        `PASS migration-${mode}-owned-catalog-cleanup`].every(line => count(lines, line) === 1), mode);
    }
  }
  check([...files.keys()].filter(file => file.startsWith('contours/')).length === modes.length, 'member inventory');
  check(cases.map(row => row.case).sort().join(' ') === expected.map(row => row.case).sort().join(' '), 'ledger coverage');
  return { cases, receipt: { source, runId, attempt, contract, contours: receipts } };
}

function main([base, planPath, source, output, run, runAttempt]) {
  const runId = Number(run); const attempt = Number(runAttempt);
  check(/^\d+$/.test(run) && /^\d+$/.test(runAttempt), 'invocation');
  const plan = JSON.parse(readFileSync(planPath, 'utf8'));
  const directories = configuredModes(plan.configuredContourContract)
    .map(mode => [mode, `configured-member-${mode}-${runId}-${attempt}`]);
  check(readdirSync(base).sort().join(' ') === directories.map(([, directory]) => directory).sort().join(' '), 'invocation members');
  const files = new Map(directories.map(([mode, directory]) => [member(mode), readFileSync(join(base, directory, 'evidence.txt'))]));
  const { cases, receipt } = verifyConfiguredContours(files, plan, source, runId, attempt);
  mkdirSync(join(output, 'contours'), { recursive: true });
  for (const [file, bytes] of files) writeFileSync(join(output, file), bytes, { flag: 'wx' });
  writeFileSync(join(output, 'evidence.txt'), files.get(member('history')), { flag: 'wx' });
  writeFileSync(join(output, 'contours.json'), JSON.stringify(receipt), { flag: 'wx' });
  writeFileSync(join(output, 'cases.json'), JSON.stringify(cases), { flag: 'wx' });
  writeFileSync(join(output, 'gate.json'), JSON.stringify({ source, dirty: false, gate: configuredGate, cases: cases.length, status: 'complete' }), { flag: 'wx' });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv.slice(2));
