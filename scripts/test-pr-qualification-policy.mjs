import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { qualificationFixture } from './qualification-test-fixture.mjs';
import { artifactNames, assertJobs, validateEvidence } from './final-qualification.mjs';
const names = ['build / validate','build / Native AOT (win-x64)','build / Native AOT (linux-x64)',
  'api / qualification','workloads / configured-deployment','workloads / durable-actions','workloads / deployment-kernel'];
test('merge requires every non-PG job and no PostgreSQL job', () => {
  const jobs = names.map(name => ({name,status:'completed',conclusion:'success'}));
  assertJobs(jobs, 'merge');
  for (const name of names) assert.throws(() => assertJobs(jobs.filter(job => job.name !== name), 'merge'));
  for (const conclusion of ['failure','timed_out','cancelled','skipped',null])
    assert.throws(() => assertJobs(jobs.map((job,index) => index ? job : {...job,conclusion}), 'merge'));
  assert.throws(() => assertJobs(jobs));
});
test('merge validates all retained artifacts without PostgreSQL or composition; release still requires both', () => {
  const f = qualificationFixture({merge:'c'.repeat(40)});
  f.artifacts.delete(f.names.postgresql); f.artifacts.delete(f.names.composition);
  assert.equal(validateEvidence(f.identity,f.plan,f.artifacts,1,null,'merge').length,7);
  assert(!('postgresql' in artifactNames(f.identity,1,'merge')));
  assert.throws(() => validateEvidence(f.identity,f.plan,f.artifacts,1));
  for (const key of ['fast','windows','linux','provider','configured','durable','kernel']) {
    const bad = new Map(f.artifacts); bad.delete(f.names[key]);
    assert.throws(() => validateEvidence(f.identity,f.plan,bad,1,null,'merge'));
  }
  f.put('fast','counts.json',{total:0,passed:0,failed:0,skipped:0});
  assert.throws(() => validateEvidence(f.identity,f.plan,f.artifacts,1,null,'merge'));
});
test('all Build callers explicitly declare purpose; no PR or merge selector/fallback exists', () => {
  const read = name => readFileSync(new URL('../.github/workflows/'+name+'.yml',import.meta.url),'utf8');
  const build = read('build');
  assert(!build.includes('postgresql-selection'));
  assert(build.includes("github.event_name != 'pull_request'"));
  assert(build.includes("inputs.purpose == 'nightly'"));
  assert(build.includes("inputs.purpose == 'release'"));
  assert(build.includes("inputs.purpose == 'block'"));
  for (const [file,purpose] of [['merge-qualification','merge'],['final-qualification','release'],['nightly-postgresql','nightly']])
    assert(read(file).includes('purpose: '+purpose));
  assert(!read('merge-qualification').includes('postgresql-selection'));
});

test('PR purpose condition covers code/shared/migration/unknown changes and rejects every full-purpose override on PR', () => {
  const build=readFileSync(new URL('../.github/workflows/build.yml',import.meta.url),'utf8');
  const condition=build.split('  postgresql-integration:')[1].match(/    if: (.+)/)[1];
  function route(event,purpose,candidate,full) {
    const values={'github.event_name':event,'inputs.purpose':purpose,'inputs.candidate':candidate,'needs.validate.outputs.runtime':full};
    const expression=condition.replace(/github\.event_name|inputs\.purpose|inputs\.candidate|needs\.validate\.outputs\.runtime/g,key=>JSON.stringify(values[key]));
    return Function('return ('+expression+')')();
  }
  for(const changed of ['code','migrations','shared','mixed','unknown','docs-only']) {
    for(const purpose of ['merge','nightly','release','block','unknown',''])
      assert.equal(route('pull_request',purpose,'c'.repeat(40),changed==='docs-only'?'false':'true'),false);
    assert.equal(route('workflow_dispatch','merge','c'.repeat(40),'true'),false);
  }
  for(const purpose of ['nightly','release','block']) {
    assert.equal(route('workflow_dispatch',purpose,'c'.repeat(40),'true'),true);
    assert.equal(route('workflow_dispatch',purpose,'','true'),false);
    assert.equal(route('workflow_dispatch',purpose,'c'.repeat(40),'false'),false);
  }
  assert.equal(route('push','','','true'),false);
  assert(build.includes("throw Error('Unknown execution purpose.')"));
});
test('large block declares four issues once and retains exact full report; no one-issue dispatch scope', () => {
 const workflow=readFileSync(new URL('../.github/workflows/block-postgresql.yml',import.meta.url),'utf8');
 const blocks=JSON.parse(readFileSync(new URL('../docs/development/postgresql-blocks.json',import.meta.url),'utf8'));
 assert.deepEqual(blocks['workload-adoption-328-331'].issues,[328,329,330,331]);
 for(const required of ['purpose: block','refs/heads/main','expected_head','declaration === process.env.EXPECTED_HEAD','merge-base','nightly-postgresql.mjs','if: always()']) assert(workflow.includes(required));
 assert(!workflow.includes('testcase:')); assert(!workflow.includes('testgroup:'));
});

// Exercise the installed reducer itself, not just its individual validators.
test('installed Merge reducer succeeds without PG, then refuses stale or incomplete non-PG evidence', async () => {
 const {reduce}=await import('./merge-qualification.mjs');
 const {mkdtempSync,mkdirSync,writeFileSync,rmSync}=await import('node:fs');
 const {tmpdir}=await import('node:os');const {join}=await import('node:path');
 const sha=c=>c.repeat(40);
 const identity={repository:'example/project',control:sha('b'),pr:17,head:sha('a'),base:sha('b'),merge:sha('c'),tree:sha('d'),purpose:'merge',postgresql:'not-run-by-policy',scope:'full',classification:{before:sha('b'),after:sha('c'),tree:sha('d'),route:'full',changedEntries:1,documentation:'passed'}};
 const f=qualificationFixture(identity), root=mkdtempSync(join(tmpdir(),'haby-337-reduction-'));
 try {
  const kept=artifactNames(identity,1,'merge');
  for(const name of Object.values(kept)) for(const [path,bytes] of f.artifacts.get(name)) {
   const target=join(root,name,path);mkdirSync(join(target,'..'),{recursive:true});writeFileSync(target,bytes);
  }
  let stale=false,missing=false;
  const listJobs=()=>{},listArtifacts=()=>{};
  const github={rest:{actions:{listJobsForWorkflowRunAttempt:listJobs,listWorkflowRunArtifacts:listArtifacts},
   pulls:{get:async()=>({data:{state:'open',number:17,head:{sha:stale?sha('e'):identity.head},base:{ref:'main',repo:{full_name:identity.repository}},merge_commit_sha:identity.merge}})},
   git:{getCommit:async()=>({data:{sha:identity.merge,tree:{sha:identity.tree},parents:[{sha:identity.base},{sha:identity.head}]}})},
   repos:{getBranch:async()=>({data:{commit:{sha:identity.base}}})}},
   paginate:async fn=>fn===listJobs?names.map(name=>({name,status:'completed',conclusion:'success'})):
    missing?[]:Object.values(kept).map(name=>({name,expired:false,size_in_bytes:1})),request:async()=>({data:f.plan})};
  const run=()=>reduce(github,identity,{build:'success',api:'success',workloads:'success'},root,42,1,join(root,'summary.json'));
  const good=await run();assert.equal(good.outcome,'verified');assert.equal(good.scope,'merge-non-postgresql');assert.equal(good.postgresqlScope,'not-run-by-policy');
  stale=true;assert.equal((await run()).outcome,'failure');stale=false;
  missing=true;assert.equal((await run()).outcome,'failure');missing=false;
  writeFileSync(join(root,kept.fast,'counts.json'),JSON.stringify({total:1,passed:0,failed:0,skipped:1}));
  assert.equal((await run()).outcome,'failure');
 } finally {rmSync(root,{recursive:true,force:true});}
});
