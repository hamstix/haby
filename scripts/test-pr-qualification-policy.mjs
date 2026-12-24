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
test('platform CRL keeps exactly two real rows outside default fast execution', () => {
  const method = 'Haby.Kubernetes.Tests.TlsRevocationTests.Local_CRL_proves_online_result_and_offline_never_fetches_or_falls_back';
  const read = path => readFileSync(new URL('../' + path, import.meta.url), 'utf8');
  const plan = JSON.parse(read('tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json'));
  const rows = plan.entries.filter(row => row.method === method || row.gate === 'platform-crl');
  assert.equal(rows.length, 2);
  assert(rows.every(row => row.method === method && row.gate === 'platform-crl' && row.suite === 'platform-crl'));
  assert(read('tests/Haby.Kubernetes.Tests/Haby.Kubernetes.Tests.csproj').includes('FullyQualifiedName!=' + method));
  const build = read('.github/workflows/build.yml');
  assert(build.includes('--filter FullyQualifiedName=' + method + ' '));
  const condition = build.match(/id: crl\s+if: ([^\r\n]+)/)[1];
  const development = 'example/project/.github/workflows/development-build.yml@refs/heads/main';
  const route = (purpose, ref, full = 'true') => {
    const values = { 'inputs.purpose': purpose, 'github.workflow_ref': ref, 'steps.routing.outputs.full': full };
    const expression = condition.replace("format('{0}/.github/workflows/development-build.yml@refs/heads/main', github.repository)", JSON.stringify(development))
      .replace(/inputs\.purpose|github\.workflow_ref|steps\.routing\.outputs\.full/g, key => JSON.stringify(values[key]));
    return Function('return (' + expression + ')')();
  };
  assert.equal(route('release', development), false);
  assert.equal(route('release', development.replace('main','topic')), true);
  assert.equal(route('release', development.replace('development-build','final-qualification')), true);
  assert.equal(route('nightly', 'nightly-postgresql'), true);
  for (const purpose of ['merge','block','']) assert.equal(route(purpose, 'build'), false);
  assert.equal(route('release', 'final-qualification', 'false'), false);
  assert(read('.github/workflows/development-build.yml').includes("attempt, null, 'development', context.runId"));
});

test('development keeps PostgreSQL while full Final rejects missing or invalid platform checks', () => {
  const f = qualificationFixture({merge:'c'.repeat(40)});
  assert(!('crl' in artifactNames(f.identity,1,'merge')));
  assert(!('crl' in artifactNames(f.identity,1,'development')));
  const reduced = new Map(f.artifacts);
  reduced.delete(f.names.crl);
  assert.equal(validateEvidence(f.identity,f.plan,reduced,1,null,'development').length,8);
  assert.throws(() => validateEvidence(f.identity,f.plan,reduced,1));
  reduced.delete(f.names.postgresql);
  assert.throws(() => validateEvidence(f.identity,f.plan,reduced,1,null,'development'));
  const rows = JSON.parse(f.artifacts.get(f.names.crl).get('cases.json'));
  for (const bad of [[rows[0]], [rows[1],rows[1]], [rows[0],{...rows[1],outcome:'Skipped'}]]) {
    f.put('crl','cases.json',bad);
    assert.throws(() => validateEvidence(f.identity,f.plan,f.artifacts,1));
  }
  f.put('crl','cases.json',rows);
  f.plan.entries.find(row => row.gate === 'platform-crl').case = '0'.repeat(64);
  rows[0].case = '0'.repeat(64);
  f.put('crl','cases.json',rows);
  assert.throws(() => validateEvidence(f.identity,f.plan,f.artifacts,1));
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

test('PR Build and Kubernetes bind title, checkout and peer candidate to the same synthetic merge SHA',()=>{
 for(const workflow of ['build','kubernetes-qualification','kubernetes-deployment-kernel']) {
  const source=readFileSync(new URL('../.github/workflows/'+workflow+'.yml',import.meta.url),'utf8');
  assert(source.includes('HABY_TEST_CANDIDATE: ${{ inputs.candidate || github.sha }}'));
  assert(!source.includes('pull_request.head.sha'));
  assert(source.includes('ref: ${{ inputs.candidate || github.sha }}'));
 }
});
test('manual full infrastructure has explicit peer control; optional and scheduled work stays separate',()=>{
 const source=readFileSync(new URL('../.github/workflows/infrastructure-qualification.yml',import.meta.url),'utf8');
 for(const required of ['GH_TOKEN: ${{ github.token }}','  actions: read','HABY_TEST_PEER_CONTROL: required','run-name: Haby tests']) assert(source.includes(required));
 assert(source.includes("'diagnostic'"));assert(source.includes("'nightly'"));
 const build=readFileSync(new URL('../.github/workflows/build.yml',import.meta.url),'utf8');
 assert(build.includes('HABY_TEST_PEER_CONTROL: required'));
});

test('actual block admission binds the selected definition to the prior declaration, without issue orchestration',()=>{
 const source=readFileSync(new URL('../.github/workflows/block-postgresql.yml',import.meta.url),'utf8');
 const program=source.match(/node --input-type=module -e "([\s\S]*?)"\r?\n/)[1].replace(/^\s*import .+;\r?$/gm,'');
 const admit=Function('process','appendFileSync','readFileSync','git',program);
 const key='workload-adoption-328-331', block={issues:[328,329,330,331],boundary:'one declared large block'};
 const run=(original,current=block)=>admit({env:{GITHUB_REF:'refs/heads/main',EXPECTED_HEAD:'c'.repeat(40),GITHUB_SHA:'c'.repeat(40),BLOCK:key}},()=>{},()=>JSON.stringify({[key]:current}),(_root,command)=>command==='log'?'b'.repeat(40):command==='show'?JSON.stringify(original?{[key]:original}:{}):command==='rev-parse'?'d'.repeat(40):'');
 run(block);
 assert.throws(()=>run(null));
 assert.throws(()=>run(block,{issues:[999,1000],boundary:'redefined per repair'}));
 assert(!source.includes('graphql'));assert(!source.includes('issues.get'));
});
