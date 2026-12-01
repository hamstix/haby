import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtempSync,readFileSync,writeFileSync,rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { peerFailure,reconcile,execute } from './test-execution-control.mjs';
const repository='example/project', candidate='a'.repeat(40);
const failed={id:7,run_attempt:1,repository:{full_name:repository},path:'.github/workflows/build.yml',
 event:'pull_request',display_title:`Haby tests ${candidate} merge`,jobs:[{id:9,name:'Native AOT (linux-x64)',status:'completed',conclusion:'failure'}]};
test('terminal same-repository/candidate mandatory failure or timeout only',()=>{
 for(const conclusion of ['failure','timed_out']) assert(peerFailure(repository,candidate,[{...failed,jobs:[{...failed.jobs[0],conclusion}]}]));
 for(const delta of [{repository:{full_name:'else/project'}},{display_title:`Haby tests ${'b'.repeat(40)} merge`},
   {display_title:`Haby tests ${candidate} nightly`},{path:'.github/workflows/nightly-postgresql.yml'},
   {jobs:[{...failed.jobs[0],name:'publish'}]},{jobs:[{...failed.jobs[0],status:'in_progress'}]},
   ...['success','cancelled','skipped',null].map(conclusion=>({jobs:[{...failed.jobs[0],conclusion}]}))])
   assert.equal(peerFailure(repository,candidate,[{...failed,...delta}]),null);
 assert.equal(peerFailure(repository,candidate,[]),null);
 assert.throws(()=>peerFailure(repository,'main',[]));
});
test('restart preserves terminal intent after fresh read, never reuses stale candidate journal',()=>{
 const state=reconcile(null,repository,candidate,[failed]);
 assert.equal(state.outcome,'cancelled-peer');
 assert.deepEqual(reconcile(state,repository,candidate,[]),state);
 assert.throws(()=>reconcile(state,repository,'b'.repeat(40),[]));
});
async function fixture(fn) {
 const root=mkdtempSync(join(tmpdir(),'haby-test-control-'));
 try { await fn({statePath:join(root,'state.json'),evidencePath:join(root,'outcome.json'),repository,candidate}); }
 finally {rmSync(root,{recursive:true,force:true});}
}
test('bounded evidence precedes one owned termination; restart reads state and starts no child',async()=>fixture(async options=>{
 let reads=0,kills=0,starts=0;
 const child=new EventEmitter();
 const config={...options,clock:()=>0,start:()=>{starts++;return child;},pause:async()=>{},
  readPeers:async()=>++reads===1?[]:[failed],terminate:async()=>{kills++;assert.equal(JSON.parse(readFileSync(options.evidencePath)).outcome,'cancelled-peer');}};
 assert.equal(await execute(config),130); assert.equal(kills,1); assert.equal(starts,1);
 assert.equal(await execute(config),130); assert.equal(kills,1); assert.equal(starts,1); assert(reads>=3);
}));
test('one 120-minute maximum shared across children; expiry is SuspectedHang, never a pass',async()=>fixture(async options=>{
 let now=0,kills=0;
 const config={...options,clock:()=>now,start:()=>new EventEmitter(),pause:async()=>{now+=50;},limitMs:100,
 terminate:async()=>{kills++;assert.equal(JSON.parse(readFileSync(options.evidencePath)).outcome,'SuspectedHang');}};
 assert.equal(await execute(config),124); assert.equal(kills,1);
 assert.equal(await execute(config),124); assert.equal(kills,1);
 await assert.rejects(()=>execute({...config,limitMs:7200001}));
}));
test('normal process failures survive and unavailable monitoring never leaves an owned child',async()=>fixture(async options=>{
 const child=new EventEmitter();let reads=0,kills=0;
 assert.equal(await execute({...options,clock:()=>0,readPeers:async()=>{if(++reads>1)throw Error('private');return [];},
  start:()=>child,terminate:async()=>{kills++;}}),125);
 assert.equal(kills,1);assert(!readFileSync(options.evidencePath,'utf8').includes('private'));
}));
test('nonzero and successful child exits remain distinct',async()=>{
 for(const code of [0,7,130]) await fixture(async options=>{
   const child=new EventEmitter();
   assert.equal(await execute({...options,clock:()=>0,start:()=>child,pause:async()=>{child.emit('exit',code);},terminate:async()=>assert.fail('unexpected kill')}),code);
 });
});

test('monitor failure before first process records an unperformed failure and starts nothing',async()=>fixture(async options=>{
 let starts=0;
 assert.equal(await execute({...options,readPeers:async()=>{throw Error('private');},start:()=>{starts++;},terminate:async()=>assert.fail('unexpected kill')}),125);
 assert.equal(starts,0); assert.equal(JSON.parse(readFileSync(options.evidencePath)).cleanup,'not-started');
}));

test('completed child keeps its actual result when a slow peer read finishes after the deadline',async()=>fixture(async options=>{
 let now=0,reads=0; const child=new EventEmitter();
 assert.equal(await execute({...options,clock:()=>now,limitMs:100,start:()=>child,
  readPeers:async()=>{if(++reads>1){child.emit('exit',0);now=200;}return [];},terminate:async()=>assert.fail('completed child must not be killed')}),0);
}));

test('live reconciliation refuses stale owning identity and truncated jobs, with exact candidate read',async()=>{
 const {snapshot}=await import('./test-execution-control.mjs');
 const now='2026-12-01T10:00:00Z';
 const own={...failed,id:88,run_started_at:now,updated_at:now};
 let mode='valid';const requested=[];
 const fetcher=async url=>{
  requested.push(url);
  const data=url.includes('/88') ? {...own,display_title:mode==='stale'?`Haby tests ${'b'.repeat(40)} merge`:own.display_title}:
   url.includes('/jobs?')?{total_count:mode==='overflow'?101:1,jobs:failed.jobs}:
   {total_count:1,workflow_runs:[{...failed,updated_at:now}]};
  return {ok:true,status:200,headers:new Map(),json:async()=>data};
 };
 assert.equal(peerFailure(repository,candidate,await snapshot(repository,'fake',candidate,88,fetcher)).jobId,9);
 assert(requested.every(url=>url.startsWith('https://api.github.com/repos/example/project/')));
 mode='stale';await assert.rejects(()=>snapshot(repository,'fake',candidate,88,fetcher));
 mode='overflow';await assert.rejects(()=>snapshot(repository,'fake',candidate,88,fetcher));
});

test('manual infrastructure mandatory peer participates but focused and nightly never do',()=>{
 const run={...failed,path:'.github/workflows/infrastructure-qualification.yml',event:'workflow_dispatch',display_title:`Haby tests ${candidate} infrastructure`,jobs:[{...failed.jobs[0],name:'owned-infrastructure'}]};
 assert(peerFailure(repository,candidate,[run]));
 for(const purpose of ['diagnostic','nightly']) assert.equal(peerFailure(repository,candidate,[{...run,display_title:`Haby tests ${candidate} ${purpose}`}]),null);
});
