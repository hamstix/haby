import { readFileSync, writeFileSync, existsSync, mkdirSync, writeSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { spawn } from 'node:child_process';

const workflows = new Set(['build.yml','merge-qualification.yml','final-qualification.yml','kubernetes-qualification.yml','kubernetes-deployment-kernel.yml','block-postgresql.yml','infrastructure-qualification.yml']);
const mandatory = new Set(['validate','Native AOT (win-x64)','Native AOT (linux-x64)','postgresql-integration',
  'owned-infrastructure','qualification','configured-deployment','configured-history','configured-update',
  'configured-staged','configured-direct','configured-previous','configured-document','durable-actions','deployment-kernel']);
const title = /^Haby tests ([0-9a-f]{40}) (merge|release|block|nightly|infrastructure)$/;
function knownWorkflow(run, candidate) {
  if (run.path === '.github/workflows/development-build.yml')
    return run.event === 'workflow_dispatch' && run.head_branch === 'main' && run.head_sha === candidate &&
      run.display_title === 'Haby tests ' + candidate + ' release';
  return workflows.has((run.path ?? '').split('/').pop());
}
export function peerFailure(repository, candidate, runs) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository) || !/^[0-9a-f]{40}$/.test(candidate)) throw new Error('Invalid coordination identity.');
  for (const run of runs) {
    const match = title.exec(run.display_title ?? '');
    if (run.repository?.full_name !== repository || !match || match[1] !== candidate || match[2] === 'nightly' ||
      !knownWorkflow(run, candidate) || !['pull_request','workflow_dispatch'].includes(run.event) ||
      !Number.isSafeInteger(run.id) || !Number.isSafeInteger(run.run_attempt)) continue;
    for (const job of run.jobs ?? []) {
      const name = job.name?.replace(/^(build|api|workloads|regression) \/ /,'');
      if (mandatory.has(name) && job.status === 'completed' && ['failure','timed_out'].includes(job.conclusion)) {
        return { repository, candidate, runId:run.id, attempt:run.run_attempt, jobId:job.id, gate:name, outcome:job.conclusion };
      }
    }
  }
  return null;
}
export function reconcile(state, repository, candidate, runs) {
  if (state && (state.repository !== repository || state.candidate !== candidate)) throw new Error('Stale cancellation journal.');
  // Every continuation reads live state first. A recorded cancellation is terminal;
  // an uncertain prior kill is never retried against a new child/process id.
  const failure = peerFailure(repository,candidate,runs);
  return state?.outcome === 'cancelled-peer' ? state : failure ? {...failure,outcome:'cancelled-peer',primary:failure.outcome,cleanup:'unconfirmed'} : null;
}
const peerSnapshotErrors = new WeakMap();
function peerSnapshotError(monitorCategory, details) {
  const error = new Error('Coordination snapshot unavailable.');
  peerSnapshotErrors.set(error,{monitorCategory,...details});
  return error;
}
function peerReadDetails(error) {
  return peerSnapshotErrors.get(error) ?? {monitorCategory:'unclassified'};
}
const apiCache = new Map();
export async function snapshot(repository, token, candidate, runId, fetcher = fetch) {
  const deadline = AbortSignal.timeout(15000);
  const get = async (monitorRequest,path) => {
    const cached=apiCache.get(path);
    let response;
    try {
      response = await fetcher(`https://api.github.com/repos/${repository}/${path}`, {
        headers:{authorization:`Bearer ${token}`,accept:'application/vnd.github+json',
          ...(cached?.etag ? {'if-none-match':cached.etag} : {})},signal:deadline});
    } catch {
      throw peerSnapshotError(deadline.aborted ? 'read-deadline' : 'transport-unavailable',{monitorRequest,monitorBoundary:'fetch'});
    }
    if (response.status === 304 && cached) return cached.data;
    if (!response.ok) {
      const status = response.status;
      const monitorHttpStatus = Number.isInteger(status) && status >= 300 && status <= 599 ? status : undefined;
      throw peerSnapshotError('http-unavailable',{monitorRequest,monitorHttpStatus});
    }
    let data;
    try {
      data=await response.json();
    } catch {
      throw peerSnapshotError(deadline.aborted ? 'read-deadline' : 'response-decode',{monitorRequest,monitorBoundary:'response-decode'});
    }
    apiCache.set(path,{etag:response.headers.get('etag'),data});
    return data;
  };
  // Bound reads and reject truncation rather than silently miss a mandatory peer.
  const own = await get('own-run',`actions/runs/${runId}`);
  const ownTitle = title.exec(own.display_title ?? '');
  if (own.repository?.full_name !== repository || !ownTitle || ownTitle[1] !== candidate ||
    ownTitle[2] === 'nightly' || !knownWorkflow(own, candidate)) throw peerSnapshotError('own-run-identity');
  const earliest = new Date(new Date(own.run_started_at).getTime()-165*60000).toISOString();
  const data = await get('run-inventory','actions/runs?per_page=100&created='+encodeURIComponent('>='+earliest));
  if (data.total_count > 100) throw peerSnapshotError('run-inventory-limit');
  const recent = (data.workflow_runs ?? []).filter(run => {
    const match = title.exec(run.display_title ?? '');
    return match && match[1] === candidate && match[2] !== 'nightly' &&
      new Date(run.updated_at) >= new Date(own.run_started_at) &&
      knownWorkflow(run, candidate);
  });
  const runs = [];
  for (const run of recent) {
    const jobs = await get('peer-jobs',`actions/runs/${run.id}/attempts/${run.run_attempt}/jobs?per_page=100`);
    if (jobs.total_count > 100) throw peerSnapshotError('job-inventory-limit');
    runs.push({...run,jobs:jobs.jobs});
  }
  return runs;
}
export function testChildEnvironment(environment = process.env) {
  const child = {...environment};
  for (const key of Object.keys(child)) {
    if (['GH_TOKEN','GITHUB_TOKEN'].includes(key.toUpperCase())) delete child[key];
  }
  return child;
}
export async function execute({file,args,statePath,evidencePath,repository,candidate,readPeers,limitMs=7200000,
  clock=()=>Number(process.hrtime.bigint()/1000000n),start=()=>spawn(file,args,{stdio:'inherit',windowsHide:true,env:testChildEnvironment()}),pause,terminate,reportTerminal}) {
  const report = category => { try { reportTerminal?.(category); } catch { /* Diagnostics do not change terminal handling. */ } };
  if (!(limitMs > 0 && limitMs <= 7200000)) throw new Error('Invalid test execution limit.');
  mkdirSync(dirname(statePath),{recursive:true}); mkdirSync(dirname(evidencePath),{recursive:true});
  let state = existsSync(statePath) ? JSON.parse(readFileSync(statePath,'utf8')) : null;
  if (state && (state.candidate !== candidate || state.repository !== repository || !Number.isFinite(state.started))) throw new Error('Stale execution state.');
  let runs;
  try { runs = readPeers ? await readPeers() : []; }
  catch (error) {
    const details=peerReadDetails(error);
    report(`monitor-unavailable peer-read ${details.monitorCategory}`);
    writeFileSync(evidencePath,JSON.stringify({repository,candidate,outcome:'monitor-unavailable',
      monitorStage:'peer-read',...details,cleanup:'not-started'}));
    return 125;
  }
  const previous = reconcile(state?.cancellation,repository,candidate,runs);
  if (previous) { writeFileSync(evidencePath,JSON.stringify(previous)); return 130; }
  // Persist one execution start for all test processes in this job. Preparation
  // before the first process is excluded; suite/export intervals never reset it.
  const now = clock();
  state ??= {repository,candidate,started:now};
  writeFileSync(statePath,JSON.stringify(state));
  const remaining = limitMs - Math.max(0,now-state.started);
  const began = clock();
  let outcome = remaining <= 0 ? 'SuspectedHang' : null; let primary = null;
  const child = outcome ? null : start();
  let code = null; let endedAt = null; let child125 = null;
  child?.once('exit',value=>{code=value ?? 125;endedAt=clock();child125=value === null ? 'child-null-exit' : 'child-exit-125';});
  child?.once('error',()=>{code=125;child125='child-spawn-error';});
  let terminationRequested=false;
  let monitorFailure;
  try {
    while (child && code === null && !outcome) {
      if (clock()-began >= remaining) outcome='SuspectedHang';
      else if (readPeers) {
        let stage='peer-read';
        try {
          const peers = await readPeers();
          if (code === null) {
            stage='reconcile';
            primary = reconcile(null,repository,candidate,peers);
            if (primary) outcome='cancelled-peer';
          }
        } catch (error) {
          outcome='monitor-unavailable';
          monitorFailure={monitorStage:stage,...(stage==='reconcile' ? {monitorCategory:'reconciliation-failure'} : peerReadDetails(error))};
        }
      }
      if ((endedAt ?? clock())-began >= remaining) outcome='SuspectedHang';
      if (!outcome && code === null) {
        const delay=Math.min(15000,Math.max(1,remaining-(clock()-began)));
        if (pause) await pause(delay);
        else await new Promise(resolve=>{
          const done=()=>{clearTimeout(timer);child.removeListener('exit',done);resolve();};
          const timer=setTimeout(done,delay);child.once('exit',done);
        });
      }
    }
    if (!outcome) {
      if (code === 125) report(child125);
      return code;
    }
    const evidence = {repository,candidate,outcome,primary,elapsedMs:Math.max(0,clock()-began),cleanup:'unconfirmed'};
    if (outcome === 'monitor-unavailable') {
      report(`monitor-unavailable ${monitorFailure.monitorStage} ${monitorFailure.monitorCategory}`);
      Object.assign(evidence,monitorFailure);
    }
    // Only bounded identity/status evidence: never copy logs, test names or secrets.
    writeFileSync(evidencePath,JSON.stringify(evidence));
    if (outcome === 'cancelled-peer') { state.cancellation=primary; writeFileSync(statePath,JSON.stringify(state)); }
    if (child && code === null) {
      terminationRequested=true;
      const confirmed=await terminate(child); // Evidence and durable intent precede the sole kill.
      evidence.terminationConfirmed=confirmed !== false;
      writeFileSync(evidencePath,JSON.stringify(evidence));
    }
    return outcome === 'SuspectedHang' ? 124 : outcome === 'cancelled-peer' ? 130 : 125;
  } finally {
    if (child && code === null && !terminationRequested) {
      // Even an evidence I/O failure cannot abandon a live owned test tree.
      process.stderr.write('Test control incomplete; owned test stopped; cleanup unconfirmed.\n');
      terminationRequested=true;
      await terminate(child);
    }
  }
}
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const [file,...args] = process.argv.slice(2);
  const repository=process.env.GITHUB_REPOSITORY ?? 'local/checkout';
  const candidate=process.env.HABY_TEST_CANDIDATE;
  const job=(process.env.GITHUB_JOB ?? 'local').replace(/[^\w-]/g,'_');
  const root=resolve('.artifacts/test-control',`${process.env.GITHUB_RUN_ID ?? 'local'}-${process.env.GITHUB_RUN_ATTEMPT ?? '1'}-${job}`);
  const token=process.env.GH_TOKEN;
  let reported=false;
  const reportTerminal=category=>{
    if (reported) return;
    reported=true;
    try { writeSync(1,`Test control exit 125: ${category}\n`); } catch { /* Best effort only. */ }
  };
  try {
    if (process.env.HABY_TEST_PEER_CONTROL === 'required' && !token) throw new Error('Required peer monitoring credential unavailable.');
    process.exitCode = await execute({file,args,repository,candidate,statePath:root+'/state.json',evidencePath:root+'/outcome.json',reportTerminal,
      readPeers:token && !['nightly','diagnostic'].includes(process.env.HABY_TEST_PURPOSE) ? ()=>snapshot(repository,token,candidate,process.env.GITHUB_RUN_ID) : null,
      terminate:async child=>{
        const wait = (process, milliseconds) => new Promise(resolve=>{
          if (process.exitCode !== null || process.signalCode !== null) { resolve(true); return; }
          const done=value=>{clearTimeout(timer);process.removeListener('exit',exit);resolve(value);};
          const exit=()=>done(true);
          const timer=setTimeout(()=>done(false),milliseconds);
          process.once('exit',exit);
        });
        if (process.platform === 'win32') {
          const kill=spawn('taskkill',['/pid',String(child.pid),'/t','/f'],{stdio:'ignore',windowsHide:true,env:testChildEnvironment()});
          kill.once('error',()=>{});
          if (!await wait(kill,5000)) { try { kill.kill(); } catch { } }
        } else {
          // Child gets its own process group so grandchildren cannot outlive it.
          try { process.kill(-child.pid,'SIGINT'); } catch { }
          await wait(child,1000);
          try { process.kill(-child.pid,'SIGKILL'); } catch { }
        }
        const confirmed=await wait(child,5000);
        if (!confirmed) child.unref();
        return confirmed;
      },
      start:()=>spawn(file,args,{stdio:'inherit',windowsHide:true,detached:process.platform !== 'win32',env:testChildEnvironment()})});
  } catch {
    reportTerminal('wrapper-failure');
    process.stderr.write('Test execution control unavailable; no passing credit.\n');
    process.exitCode=125;
  }
}
