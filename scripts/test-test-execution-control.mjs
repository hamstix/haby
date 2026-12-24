import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtempSync,readFileSync,writeFileSync,rmSync,existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { peerFailure,reconcile,execute } from './test-execution-control.mjs';
const repository='example/project', candidate='a'.repeat(40);
const failed={id:7,run_attempt:1,repository:{full_name:repository},path:'.github/workflows/build.yml',
 event:'pull_request',display_title:`Haby tests ${candidate} merge`,jobs:[{id:9,name:'Native AOT (linux-x64)',status:'completed',conclusion:'failure'}]};
test('development release tracks only the exact main dispatch, including its mandatory peers',async()=>{
 const {snapshot}=await import('./test-execution-control.mjs');
 const time='2026-12-24T00:00:00Z';
 const own={...failed,path:'.github/workflows/development-build.yml',display_title:'Haby tests '+candidate+' release',
   run_started_at:time,updated_at:time,event:'workflow_dispatch',head_branch:'main',head_sha:candidate};
 const workflow=readFileSync(new URL('../.github/workflows/development-build.yml',import.meta.url),'utf8');
 assert.ok(workflow.includes('run-name: Haby tests ${{ github.sha }} release'));
 const check=run=>snapshot(repository,'test',candidate,run.id,async url=>Response.json(
   url.endsWith('/jobs?per_page=100')?{jobs:run.jobs}:url.includes('created=')?{workflow_runs:[run]}:run));
 assert.equal(peerFailure(repository,candidate,await check(own)).jobId,9);
 for(const change of [{head_branch:'other'},{head_sha:'b'.repeat(40)},{event:'pull_request'},
   {path:'.github/workflows/not-development-build.yml'},{display_title:'Haby tests '+candidate+' merge'}]){
   const wrong={...own,...change};
   await assert.rejects(check(wrong));
   assert.equal(peerFailure(repository,candidate,[wrong]),null);
 }
});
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
 assert.equal(starts,0);
 assert.deepEqual(JSON.parse(readFileSync(options.evidencePath)),{repository,candidate,outcome:'monitor-unavailable',
   monitorStage:'peer-read',monitorCategory:'unclassified',cleanup:'not-started'});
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

test('real controller retains reconciliation token while spawned PR test child receives neither token',async()=>{
 const {spawnSync}=await import('node:child_process');
 const {fileURLToPath,pathToFileURL}=await import('node:url');
 const root=mkdtempSync(join(tmpdir(),'haby-token-isolation-'));
 try {
  const marker=join(root,'controller-read.txt'),hook=join(root,'fetch.mjs');
  writeFileSync(hook,`
import {writeFileSync} from 'node:fs';
const run={id:88,run_attempt:1,repository:{full_name:'example/project'},path:'.github/workflows/build.yml',event:'pull_request',display_title:'Haby tests ${candidate} merge',run_started_at:'2026-12-01T10:00:00Z',updated_at:'2026-12-01T10:00:00Z'};
globalThis.fetch=async (url,options)=>{
 if(options.headers.authorization!=='Bearer synthetic-controller-token'||process.env.GH_TOKEN!=='synthetic-controller-token')throw Error('Controller credential unavailable');
 writeFileSync(${JSON.stringify(marker)},'controller authenticated');
 return new Response(JSON.stringify(url.includes('/jobs?')?{total_count:0,jobs:[]}:url.includes('actions/runs?')?{total_count:1,workflow_runs:[run]}:run),{status:200,headers:{'content-type':'application/json'}});
};`);
  const result=spawnSync(process.execPath,[fileURLToPath(new URL('./test-execution-control.mjs',import.meta.url)),process.execPath,'-e',
   "if(Object.keys(process.env).some(key=>['GH_TOKEN','GITHUB_TOKEN'].includes(key.toUpperCase())))process.exit(7);if(process.env.HABY_TEST_NON_SECRET!=='preserved')process.exit(8);"],
   {cwd:root,encoding:'utf8',timeout:20000,env:{...process.env,GH_TOKEN:'synthetic-controller-token',GITHUB_TOKEN:'synthetic-defensive-token',
    HABY_TEST_NON_SECRET:'preserved',HABY_TEST_PEER_CONTROL:'required',HABY_TEST_PURPOSE:'merge',HABY_TEST_CANDIDATE:candidate,
    GITHUB_REPOSITORY:repository,GITHUB_RUN_ID:'88',GITHUB_RUN_ATTEMPT:'1',GITHUB_JOB:'token-test',NODE_OPTIONS:'--import '+pathToFileURL(hook).href}});
  assert.equal(result.status,0,'Spawned test child must receive neither GitHub token');
  assert.equal(readFileSync(marker,'utf8'),'controller authenticated');
 } finally {rmSync(root,{recursive:true,force:true});}
});


test('child environment removes credential keys case-insensitively without mutating controller environment',async()=>{
 const {testChildEnvironment}=await import('./test-execution-control.mjs');
 const controller={GH_TOKEN:'synthetic',github_token:'synthetic',Gh_ToKeN:'synthetic',PATH:'preserved',HABY_TEST_CANDIDATE:candidate};
 assert.deepEqual(testChildEnvironment(controller),{PATH:'preserved',HABY_TEST_CANDIDATE:candidate});
 assert.equal(controller.GH_TOKEN,'synthetic');assert.equal(controller.github_token,'synthetic');assert.equal(controller.Gh_ToKeN,'synthetic');
});

test('monitor receipts distinguish snapshot and reconciliation failures without private data',async context=>{
 const {snapshot}=await import('./test-execution-control.mjs');
 const privateValue='private fixture sentinel';
 const time='2026-12-06T21:03:00Z';
 const own={...failed,id:88,run_started_at:time,updated_at:time};
 const response=data=>new Response(JSON.stringify(data));
 const broken=()=>{throw new Error(privateValue);};
 const variants=[
   ['peer-read','transport-unavailable',broken,{monitorRequest:'own-run',monitorBoundary:'fetch'}],
   ['peer-read','http-unavailable',async()=>new Response(privateValue,{status:503}),{monitorRequest:'own-run',monitorHttpStatus:503}],
   ['peer-read','http-unavailable',async url=>url.includes('/88')?response(own):new Response(privateValue,{status:429}),
     {monitorRequest:'run-inventory',monitorHttpStatus:429}],
   ['peer-read','http-unavailable',async url=>url.includes('/jobs?')?new Response(privateValue,{status:403}):
     url.includes('/88')?response(own):response({total_count:1,workflow_runs:[own]}),{monitorRequest:'peer-jobs',monitorHttpStatus:403}],
   ['peer-read','response-decode',async()=>new Response(privateValue),{monitorRequest:'own-run',monitorBoundary:'response-decode'}],
   ['peer-read','own-run-identity',async()=>response({...own,display_title:privateValue})],
   ['peer-read','run-inventory-limit',async url=>url.includes('/88')?response(own):response({total_count:101})],
   ['peer-read','job-inventory-limit',async url=>url.includes('/jobs?')?response({total_count:101}):
     url.includes('/88')?response(own):response({total_count:1,workflow_runs:[own]})],
   ['reconcile','reconciliation-failure',async url=>url.includes('/jobs?')?response({total_count:1,jobs:{unexpected:privateValue}}):
     url.includes('/88')?response(own):response({total_count:1,workflow_runs:[own]})],
 ];

 for (const monitorRequest of ['own-run','run-inventory','peer-jobs']) for (const monitorBoundary of ['fetch','response-decode']) {
   const controller=new AbortController();
   const budget=context.mock.method(AbortSignal,'timeout',ms=>{assert.equal(ms,15000);return controller.signal;});
   const requests=[];
   try {
     await fixture(async options=>{
       let starts=0;
       const fetcher=async (url,{signal})=>{
         assert.equal(signal,controller.signal);
         const request=url.includes('/jobs?')?'peer-jobs':url.includes('/88')?'own-run':'run-inventory';
         requests.push(request);
         if(request!==monitorRequest)return response(request==='own-run'?own:request==='run-inventory'?{total_count:1,workflow_runs:[own]}:{total_count:0,jobs:[]});
         if(monitorBoundary==='fetch'){controller.abort();return broken();}
         return {ok:true,status:200,headers:new Headers(),async json(){controller.abort();return broken();}};
       };
       assert.equal(await execute({...options,start:()=>{starts++;},terminate:async()=>assert.fail('unexpected kill'),
         readPeers:()=>snapshot(repository,privateValue,candidate,88,fetcher)}),125);
       assert.equal(starts,0);assert.equal(existsSync(options.statePath),false);
       assert.equal(requests.at(-1),monitorRequest);
       const raw=readFileSync(options.evidencePath,'utf8');
       assert(!raw.includes(privateValue));
       assert.deepEqual(JSON.parse(raw),{repository,candidate,outcome:'monitor-unavailable',monitorStage:'peer-read',
         monitorCategory:'read-deadline',monitorRequest,monitorBoundary,cleanup:'not-started'});
     });
   } finally { budget.mock.restore(); }
 }

 for(const [stage,category,fetcher,details] of variants) await check(stage,category,fetcher,details);
 const deadline=context.mock.method(AbortSignal,'timeout',()=>AbortSignal.abort());
 try { await check('peer-read','read-deadline',broken,{monitorRequest:'own-run',monitorBoundary:'fetch'}); }
 finally { deadline.mock.restore(); }

 await fixture(async options=>{
   let starts=0;
   assert.equal(await execute({...options,start:()=>{starts++;},
     readPeers:()=>snapshot(repository,privateValue,candidate,88,async()=>new Response(privateValue,{status:503}))}),125);
   assert.equal(starts,0);
   const raw=readFileSync(options.evidencePath,'utf8');
   assert(!raw.includes(privateValue));
   assert.deepEqual(JSON.parse(raw),{repository,candidate,outcome:'monitor-unavailable',monitorStage:'peer-read',
     monitorCategory:'http-unavailable',monitorRequest:'own-run',monitorHttpStatus:503,cleanup:'not-started'});
 });

 async function check(monitorStage,monitorCategory,fetcher,details){
   await fixture(async options=>{
     let reads=0,stops=0;
     const reports=[];
     const child=new EventEmitter();
     assert.equal(await execute({...options,clock:()=>0,start:()=>child,
       readPeers:()=>++reads===1?[]:snapshot(repository,privateValue,candidate,88,fetcher),
       terminate:async()=>{stops++;return true;},reportTerminal:category=>reports.push(category)}),125);
     assert.equal(stops,1);
     assert.deepEqual(reports,[`monitor-unavailable ${monitorStage} ${monitorCategory}`]);
     const raw=readFileSync(options.evidencePath,'utf8');
     assert(!raw.includes(privateValue));
     assert.deepEqual(JSON.parse(raw),{repository,candidate,outcome:'monitor-unavailable',primary:null,elapsedMs:0,
       cleanup:'unconfirmed',monitorStage,monitorCategory,...details,terminationConfirmed:true});
   });
 }
});

test('terminal stdout distinguishes controller startup failure with unavailable evidence and a child exit 125',async()=>{
 const {spawnSync}=await import('node:child_process');
 const {mkdirSync}=await import('node:fs');
 const {fileURLToPath,pathToFileURL}=await import('node:url');
 const root=mkdtempSync(join(tmpdir(),'haby-terminal-output-'));
 try {
   const controller=fileURLToPath(new URL('./test-execution-control.mjs',import.meta.url));
   const hook=join(root,'fetch.mjs'),privateValue='private fixture exception';
   writeFileSync(hook,`globalThis.fetch=async()=>{throw new Error(${JSON.stringify(privateValue)});};`);
   mkdirSync(join(root,'.artifacts','test-control','88-1-stdout-test','outcome.json'),{recursive:true});
   const environment={...process.env,HABY_TEST_PEER_CONTROL:'required',HABY_TEST_PURPOSE:'merge',
     HABY_TEST_CANDIDATE:candidate,GITHUB_REPOSITORY:repository,GITHUB_RUN_ID:'88',
     GITHUB_RUN_ATTEMPT:'1',GITHUB_JOB:'stdout-test'};
   const run=(file,args,env)=>spawnSync(process.execPath,[controller,file,...args],
     {cwd:root,encoding:'utf8',timeout:20000,env});
   const monitor=run(process.execPath,['-e','console.log("unexpected child");process.exit(125)'],
     {...environment,GH_TOKEN:'synthetic',NODE_OPTIONS:'--import '+pathToFileURL(hook).href});
   assert.equal(monitor.status,125);
   assert.equal(monitor.stdout,'Test control exit 125: monitor-unavailable peer-read transport-unavailable\n');
   assert(!monitor.stderr.includes(privateValue));
   const childEnv={...environment,HABY_TEST_PEER_CONTROL:'',GH_TOKEN:'',NODE_OPTIONS:''};
   const child=run(process.execPath,['-e','process.exit(125)'],childEnv);
   assert.equal(child.status,125);
   assert.equal(child.stdout,'Test control exit 125: child-exit-125\n');
   const missing=run(join(root,'nonexistent-executable'),[],childEnv);
   assert.equal(missing.status,125);
   assert.equal(missing.stdout,'Test control exit 125: child-spawn-error\n');
   const success=run(process.execPath,['-e','process.exit(0)'],childEnv);
   assert.equal(success.status,0);
   assert.equal(success.stdout,'');
 } finally {rmSync(root,{recursive:true,force:true});}
});
