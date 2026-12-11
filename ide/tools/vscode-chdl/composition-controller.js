'use strict';
const crypto = require('node:crypto');
const { CompositionClient } = require('./composition-client');
const { ServiceError } = require('./service-client');
const RESOURCE = 'm32-r2-selection-v1';
const PHASES = new Set(['Before','Stimulus','IntakeSettle','PreCommit','Evaluate','Commit','Propagate','Settled','StartupSettled']);
const copy = value => JSON.parse(JSON.stringify(value));
const ordered = value => Array.isArray(value) ? value.map(ordered) : value && typeof value === 'object' ? Object.fromEntries(Object.keys(value).sort().map(k => [k,ordered(value[k])])) : value;
const same = (a,b) => JSON.stringify(ordered(a)) === JSON.stringify(ordered(b));
const sourceInputs = snapshot => ({projectHash:snapshot.projectHash,sources:snapshot.sources.map(({path,hash,sourceUtf16Length})=>({path,hash,sourceUtf16Length})).sort((a,b)=>a.path<b.path?-1:a.path>b.path?1:0)});
const cursor = session => session ? {sessionId:session.sessionId,version:session.version,frame:session.frame ? {frameOrdinal:session.frame.frameOrdinal,runtimeObservationOrdinal:session.frame.runtimeObservationOrdinal,timeFs:session.frame.timeFs,phase:session.frame.phase,delta:session.frame.delta} : null} : null;
const hash = value => crypto.createHash('sha256').update(value).digest('hex');
const sha = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const id = value => typeof value === 'string' && value.length > 0 && value.length <= 512 && !/[\x00-\x1f\x7f]/.test(value);
const relative = value => id(value) && !/[:\\]/.test(value) && !value.startsWith('/') && !value.split('/').some(x => !x || x === '.' || x === '..');
function need(ok, code, message) { if (!ok) throw new ServiceError(code, message, /Stale|Dirty|Unsaved/.test(code) ? 'Stale' : 'InvalidRequest'); }
function fields(value, required, optional = []) { need(value && typeof value === 'object' && !Array.isArray(value) && required.every(k => Object.hasOwn(value,k)) && Object.keys(value).every(k => required.includes(k) || optional.includes(k)), 'R2Shape','Closed composition fields required.'); }
function source(value) { need(value && relative(value.path) && sha(value.hash) && Number.isSafeInteger(value.sourceUtf16Length) && Number.isSafeInteger(value.start) && Number.isSafeInteger(value.length) && value.start >= 0 && value.length > 0 && value.start + value.length <= value.sourceUtf16Length, 'R2Source','Exact current UTF16 source span required.'); }
function time(value) { need(typeof value === 'string' && /^(0|[1-9][0-9]{0,38})$/.test(value) && BigInt(value) <= (1n << 128n)-1n,'R2Time','Canonical exact femtoseconds required.'); return value; }
function registration(value) {
  fields(value,['schema','workspaceRoot','projectPath','sourceFiles','variants','route'],['nativeBridge']);
  need(value.schema === 'chdl.services.m32.ide-registration.v1' && id(value.workspaceRoot) && relative(value.projectPath) && Array.isArray(value.sourceFiles) && value.sourceFiles.length > 0 && value.sourceFiles.length <= 16 && value.sourceFiles.every(relative) && new Set(value.sourceFiles).size === value.sourceFiles.length && Array.isArray(value.variants) && value.variants.length > 0 && value.variants.length <= 8 && value.variants.every(id) && new Set(value.variants).size === value.variants.length, 'R2Registration','Explicit registered composition project, source roster and variants required.');
  return copy(value);
}
function description(data) {
  need(data?.schema === 'chdl.services.m32.description.v1' && id(data.ownerId) && typeof data.generation === 'string' && /^[1-9][0-9]{0,18}$/.test(data.generation) && sha(data.contextId) && data.sourceMode === 'current' && data.nativeProfile === 'm31-v1' && data.nativeSchema === 6 && ['composition','repeated-producer','sustained-composition'].includes(data.selectionKind), 'R2Description','Current source-verified native composition description required.');
  for (const key of ['sourceFiles','hierarchy','domains','clocks','signals','scenarios']) need(Array.isArray(data[key]) && data[key].length > 0 && data[key].length <= 256,'R2Description','Finite complete composition declaration tables required.');
  const identity = data.currentSourceIdentity;
  need(identity && ['modelId','contentHash','configurationHash','sourceCatalogHash','producerFingerprint','selectionBundleHash','projectHash'].every(k => sha(identity[k])) && relative(identity.projectPath),'R2Description','Exact source/model/project identity required.');
  const instances = new Map(), signals = new Set(), domains = new Map(), clocks = new Set();
  for (const row of data.hierarchy) { need(id(row.instanceId) && id(row.path) && !instances.has(row.instanceId),'R2Instance','Actual instance identities must be distinct even when source is shared.'); source(row.source); instances.set(row.instanceId,row); }
  for (const row of data.clocks) { need(id(row.clockId) && !clocks.has(row.clockId),'R2Clock','Distinct canonical clock roots required.'); clocks.add(row.clockId); }
  for (const row of data.domains) { need(id(row.domainId) && !domains.has(row.domainId) && clocks.has(row.clockId) && instances.has(row.instanceId),'R2Domain','Actual realized domains must bind declared instances and canonical roots.'); domains.set(row.domainId,row); }
  if (data.selectionKind === 'composition') need(data.domains.length === 4 && data.clocks.length === 2,'R2Domain','The selected composition must expose all four realized domains and two roots.');
  for (const row of data.signals) {
    need(id(row.storageId) && !signals.has(row.storageId) && instances.has(row.instanceId) && row.instancePath === instances.get(row.instanceId).path && (row.sampleOrdinal === null || Number.isSafeInteger(row.sampleOrdinal) && row.sampleOrdinal >= 0) && Array.isArray(row.domainBindings),'R2Signal','Concrete storage and full native sample index required.');
    for (const binding of row.domainBindings) need(domains.has(binding.domainId) && domains.get(binding.domainId).clockId === binding.clockId,'R2Domain','Signal binding must retain a real domain/root pair.');
    source(row.source); signals.add(row.storageId);
  }
  for (const file of data.sourceFiles) need(relative(file.path) && sha(file.hash) && Number.isSafeInteger(file.sourceUtf16Length),'R2Source','Exact current source catalogue required.');
  return copy(data);
}
function position(value) {
  fields(value,['frameOrdinal','sampleOrdinal','timeFs','phase','delta','instanceId','storageId','domainId','clockId']);
  need(['frameOrdinal','sampleOrdinal','delta'].every(k => Number.isSafeInteger(value[k]) && value[k] >= 0) && PHASES.has(value.phase) && id(value.instanceId) && id(value.storageId) && (value.domainId === null || id(value.domainId)) && (value.clockId === null || id(value.clockId)), 'R2Position','Exact original native frame/sample address required.'); time(value.timeFs); return copy(value);
}

class CompositionController {
  constructor(config, io, onChange = () => {}) { this.registration = registration(config); this.io = io; this.onChange = onChange; this.epoch = 0; this.closed = false; this.evaluated = false; this.selection = null; this.history = []; }
  state() { return copy({ schema:'chdl.services.m32.controller-state.v1', mode:this.proxy ? 'debug-owned' : 'panel-owned', connected:!this.closed && !!(this.client && !this.client.closed || this.proxy), epoch:this.epoch, evaluated:this.evaluated, description:this.description || null, contextId:this.contextId || null, session:this.session || null, selection:this.selection, history:this.history, lastError:this.lastError || null, stopUnconfirmed:this.stopUnconfirmed === true, transportExitReceipt:this.lastStopReceipt || null }); }
  changed() { this.onChange(this.state()); }
  async send(operation, parameters = {}, context = this.contextId || null, cleanup = false) {
    const epoch = this.epoch, guard = () => !this.closed && (cleanup || epoch === this.epoch);
    need(guard() && (this.client || this.proxy),'R2Closed','Open the registered composition connection first.');
    const reply = this.proxy ? await this.proxy(operation,parameters,context) : await this.client.request(operation,parameters,context,guard,cleanup ? 3000 : 60000,cleanup);
    need(guard(),'StaleR2Reply','The source/session selection changed while this reply was pending.');
    need(reply?.schema === 'chdl.services.m32.reply.v1' && reply.resourceId === RESOURCE,'R2Reply','Foreign service response.');
    if (reply.outcome !== 'Succeeded') throw new ServiceError(reply.error?.code || 'R2Refused',reply.error?.message || 'composition request refused.',reply.outcome);
    need(reply.data && (context === null || operation === 'm32.evaluate' || reply.contextId === context),'StaleR2Context','Foreign current composition context.'); return reply.data;
  }
  async connect() {
    need(!this.closed && !this.client && !this.proxy,'R2State','Open one composition connection.');
    const epoch = this.epoch;
    const snapshot = await this.io.readSources(); need(!snapshot.dirty,'UnsavedR2Source','Save the selected composition sources/project before opening.');
    need(!this.closed && this.epoch === epoch,'StaleR2Connection','The panel owner retired while source reads were pending.');
    const debug = this.io.debugState ? await this.io.debugState() : null;
    need(!this.closed && this.epoch === epoch,'StaleR2Connection','The panel owner retired while debugger discovery was pending.');
    if (debug) { this.attachDebug((op,p,c) => this.io.serviceRequest(op,p,c),debug); await this.verifySources(); return this.state(); }
    this.client = new CompositionClient(this.registration.route,error => { this.lastError = {code:error.code,message:error.message}; this.epoch++; this.description = null; this.contextId = null; this.session = null; this.selection = null; this.evaluated = false; this.changed(); });
    const data = await this.send('m32.describe',{},null); this.description = description(data); this.contextId = data.contextId;
    await this.verifySources(); this.changed(); return this.state();
  }
  attachDebug(proxy,state) {
    need(!this.client && typeof proxy === 'function' && state?.description,'R2DebuggerOwner','Attach to the existing actual DAP owner, without opening another service.');
    const data = description(state.description); need(state.contextId === data.contextId,'R2DebuggerOwner','Debugger context differs.');
    if (this.contextId && (this.contextId !== data.contextId || !same(cursor(this.session),cursor(state.session)))) { this.epoch++; this.selection = null; this.history = []; }
    this.proxy = proxy; this.description = data; this.contextId = data.contextId; this.session = state.session ? copy(state.session) : null; this.evaluated = true; this.changed(); return this.state();
  }
  async syncDebug() {
    if (this.proxy && this.io.debugState) {
      let state;
      try { state = await this.io.debugState(); need(state?.description,'StaleR2Debugger','The owning composition debugger has ended.'); }
      catch (error) { this.epoch++; this.session = null; this.selection = null; this.history = []; this.evaluated = false; this.changed(); throw error; }
      this.attachDebug(this.proxy,state);
    }
  }
  async refresh() { await this.syncDebug(); this.changed(); return this.state(); }
  suspendDebugView() { if (this.proxy) { this.epoch++; this.session = null; this.selection = null; this.history = []; this.changed(); } return this.state(); }
  async verifySources(expected = this.description) {
    need(expected,'R2State','Evaluate current saved sources first.'); const snapshot = await this.io.readSources(expected);
    need(!snapshot.dirty,'UnsavedR2Source','Save current composition source and project buffers.');
    need(snapshot.projectHash === expected.currentSourceIdentity.projectHash && this.registration.projectPath === expected.currentSourceIdentity.projectPath,'StaleR2Project','The real saved project differs from the service source authority.');
    const byPath = new Map(snapshot.sources.map(s => [s.path,s]));
    for (const file of expected.sourceFiles) { const actual = byPath.get(file.path); need(actual && actual.hash === file.hash && actual.sourceUtf16Length === file.sourceUtf16Length,'StaleR2Source','Saved editor/source bytes differ from the evaluated current catalogue.'); }
    return snapshot;
  }
  async current() { await this.syncDebug(); need(!this.closed && this.description && this.evaluated,'StaleR2Source','Explicitly evaluate current saved composition sources.'); await this.verifySources(); return this.contextId; }
  async evaluate(variant) {
    await this.syncDebug(); need(this.registration.variants.includes(variant),'R2Variant','Select a registered finite composition variant.');
    const snapshot = await this.io.readSources(); need(!snapshot.dirty,'UnsavedR2Source','Save source buffers before explicit evaluation.');
    const old = this.contextId || null; this.epoch++; this.selection = null; this.session = null; this.history = []; this.evaluated = false;
    const evaluation = {epoch:this.epoch,context:old,inputs:copy(sourceInputs(snapshot))}; this.pendingEvaluation = evaluation; this.changed();
    try {
      const data = await this.send('m32.evaluate',{variant},old); this.description = description(data); this.contextId = data.contextId;
      await this.verifySources();
      need(!this.closed && this.epoch === evaluation.epoch && this.pendingEvaluation === evaluation,'StaleR2Reply','The source context changed during evaluation verification.');
      this.evaluated = true; this.changed(); return this.state();
    } finally { if (this.pendingEvaluation === evaluation) this.pendingEvaluation = null; }
  }
  acceptSession(data) { need(data.ownerId === this.description.ownerId && data.contextId === this.contextId && data.generation === this.description.generation && data.session && id(data.session.sessionId),'R2Session','Foreign owner/generation/session.'); this.session = copy(data.session); this.selection = null; this.changed(); return this.state(); }
  async open(scenarioId) { await this.current(); need(this.description.scenarios.some(s => s.scenarioId === scenarioId),'R2Scenario','Select an actual declared scenario.'); this.epoch++; this.session = null; this.selection = null; this.history = []; this.changed(); return this.acceptSession(await this.send('m32.session.open',{scenarioId})); }
  async advance(selector) {
    await this.current(); need(this.session,'R2Session','Open a live native session.'); fields(selector,['kind','timeFs','phase','delta','domainId','clockId','edge']);
    const old = this.session; this.epoch++; this.session = null; this.selection = null; this.history = []; this.changed();
    try { return this.acceptSession(await this.send('m32.session.advance',{sessionId:old.sessionId,expectedVersion:old.version,selector})); }
    catch (error) { this.lastError = {code:error.code,message:error.message}; this.evaluated = false; this.changed(); throw error; }
  }
  async resume() {
    need(this.description?.selectionKind === 'sustained-composition' && !this.resumeTask,
      'R2Session', 'Select a paused sustained session.');
    const selector = {kind:'resume',timeFs:null,phase:null,delta:null,domainId:null,clockId:null,edge:null};
    this.resumeRequested = true;
    this.resumeTask = (async () => {
      do {
        await this.advance(selector);
      } while (this.resumeRequested && this.session?.disposition === 'SliceComplete' && this.session.pendingEvents > 0);
    })();
    try { await this.resumeTask; }
    finally { this.resumeRequested = false; this.resumeTask = null; }
    return this.state();
  }
  async pause() {
    this.resumeRequested = false;
    if (this.resumeTask) await this.resumeTask;
    await this.current(); need(this.session, 'R2Session', 'Open a live native session.');
    return this.acceptSession(await this.send('m32.session.pause', {sessionId:this.session.sessionId,expectedVersion:this.session.version}));
  }
  async inspect(rawPosition, signalIds) {
    await this.current(); need(this.session,'R2Session','Open a live session.'); const p = position(rawPosition);
    const data = await this.send('m32.session.inspect',{sessionId:this.session.sessionId,expectedVersion:this.session.version,position:p,signalIds});
    need(data.sessionId === this.session.sessionId && data.version === this.session.version && data.frame?.frameOrdinal === p.frameOrdinal,'R2Position','Inspection frame/session differs.'); return copy(data);
  }
  async window(fromFrame = 0, limit = 2, signalIds = []) {
    await this.current(); need(this.session,'R2Session','Open a live session.');
    const data = await this.send('m32.session.window',{sessionId:this.session.sessionId,expectedVersion:this.session.version,fromFrame,limit,signalIds});
    need(data.sessionId === this.session.sessionId && data.version === this.session.version && Array.isArray(data.frames),'R2Position','Foreign captured frame window.'); this.history = copy(data.frames); this.changed(); return copy(data);
  }
  makePosition(signal, frame = this.session?.frame, binding = null) {
    need(frame && signal,'R2Position','Actual current native frame and concrete signal required.');
    return position({frameOrdinal:frame.frameOrdinal,sampleOrdinal:(frame.sampleAddresses || []).find(a => a.storageId === signal.storageId && a.instanceId === signal.instanceId)?.sampleOrdinal,timeFs:frame.timeFs,phase:frame.phase,delta:frame.delta,instanceId:signal.instanceId,storageId:signal.storageId,domainId:binding?.domainId || null,clockId:binding?.clockId || null});
  }
  async select(rawPosition, storageId = rawPosition.storageId, sourceHash = null) {
    await this.current(); const p = position(rawPosition); const declared = this.description.signals.find(s => s.storageId === storageId && s.instanceId === p.instanceId);
    need(declared && storageId === p.storageId,'R2Position','Select an actual concrete native sample, never a source-only match.');
    const inspected = await this.inspect(p,[storageId]); const sample = inspected.frame.samples.find(s => s.sampleOrdinal === p.sampleOrdinal && s.storageId === storageId && s.instanceId === p.instanceId);
    need(sample && sample.source.hash === declared.source.hash,'R2Position','Actual original native sample is not present.');
    const binding = await this.send('m32.source.resolve',{sessionId:this.session.sessionId,expectedVersion:this.session.version,position:p,storageId,sourceHash:sourceHash || sample.source.hash});
    need(binding.sessionId === this.session.sessionId && binding.version === this.session.version && same(binding.position,p),'R2Source','Source binding differs from the selected native frame/sample.'); source(binding.source);
    const epoch = this.epoch, session = this.session.sessionId, version = this.session.version, ownerCursor = cursor(this.session), ownerContext = this.contextId;
    const navigation = await this.io.navigate({...copy(binding.source),position:p,instancePath:sample.instancePath});
    need(epoch === this.epoch && this.session?.sessionId === session && this.session.version === version,'StaleR2Selection','Native owner or cursor changed during source navigation.');
    need(navigation.path === binding.source.path && navigation.sourceHash === binding.source.hash && navigation.start === binding.source.start && navigation.length === binding.source.length && navigation.dirty === false,'StaleR2Source','The actual editor did not select the exact saved UTF16 source range.');
    await this.verifySources();
    if (this.proxy) {
      let actual;
      try { actual = await this.io.debugState(); }
      catch (error) { this.epoch++; this.session = null; this.selection = null; this.history = []; this.evaluated = false; this.changed(); throw error; }
      const unchanged = actual && actual.contextId === ownerContext && same(cursor(actual.session),ownerCursor);
      if (actual?.description) this.attachDebug(this.proxy,actual);
      else { this.epoch++; this.session = null; this.selection = null; this.history = []; this.evaluated = false; this.changed(); }
      need(unchanged,'StaleR2Selection','The actual debugger advanced during editor navigation.');
    }
    need(epoch === this.epoch && this.session?.sessionId === session && this.session.version === version,'StaleR2Selection','Native owner or cursor changed during source readback.');
    this.selection = {position:p,sample:copy(sample),source:copy(binding.source),navigation:copy(navigation)}; this.changed(); return this.state();
  }
  async sourceChanged(reason) {
    if (this.closed) return this.state();
    const epoch = this.epoch,contextId = this.contextId,expected = this.description,evaluation = this.pendingEvaluation;
    if (reason === 'saved') {
      try {
        if (evaluation && evaluation.epoch === epoch) {
          const snapshot = await this.io.readSources();
          if (this.closed || this.epoch !== epoch || this.contextId !== contextId) return this.state();
          if (!snapshot.dirty && same(sourceInputs(snapshot),evaluation.inputs)) return this.state();
        } else if (expected) { await this.verifySources(expected); return this.state(); }
      } catch (_) {}
      if (this.closed || this.epoch !== epoch || this.contextId !== contextId) return this.state();
    }
    this.resumeRequested = false;
    const old = this.session, context = this.contextId; this.epoch++; this.evaluated = false; this.session = null; this.selection = null; this.history = [];
    this.client?.cancelPending(); this.changed();
    if (old) await this.send('m32.session.close',{sessionId:old.sessionId},context,true); return this.state();
  }
  async cancel() {
    this.resumeRequested = false;
    if (this.resumeTask) await this.resumeTask;
    const owned = this.session, context = this.contextId;
    const epoch = ++this.epoch;
    this.session = null; this.selection = null; this.history = []; this.client?.cancelPending(); this.changed();
    if (owned) {
      const data = await this.send('m32.session.cancel',{sessionId:owned.sessionId},context,true);
      need(epoch === this.epoch,'StaleR2Cancellation','The owning selection changed while cancellation was pending.');
      return this.acceptSession(data);
    }
    return this.state();
  }
  async close() {
    this.resumeRequested = false;
    if (this.closed) { need(!this.stopUnconfirmed,'R2StopUnconfirmed','The previous owner stop remains unconfirmed; preserve its process and audit record.'); return this.state(); }
    if (this.proxy) { this.epoch++; this.closed = true; this.evaluated = false; this.proxy = null; this.session = null; this.selection = null; this.description = null; this.contextId = null; this.history = []; return this.state(); }
    const began = Date.now(), old = this.session, context = this.contextId; this.epoch++; this.evaluated = false; this.session = null; this.selection = null; this.client?.cancelPending();
    try { if (old && this.client && !this.client.closed) await this.client.request('m32.session.close',{sessionId:old.sessionId},context,()=>true,1500,true); }
    finally {
      this.closed = true;
      try {
        if (this.client) { this.lastStopReceipt = await this.client.stop(Math.max(1,5000-(Date.now()-began))); need(this.lastStopReceipt?.transportExitObserved === true && this.lastStopReceipt.exitCode === 0 && this.lastStopReceipt.exitSignal === null,'R2StopUnconfirmed','The owned service did not confirm complete successful exit; preserve its process and audit record.'); }
        this.description = null; this.contextId = null; this.history = [];
      } catch (error) { this.stopUnconfirmed = true; this.lastError = {code:error.code || 'R2StopUnconfirmed',message:error.message}; this.changed(); throw error; }
    }
    return this.state();
  }
}
module.exports = { CompositionController, R2_RESOURCE:RESOURCE, validateCompositionRegistration:registration, validateR2Description:description, validateR2Position:position };
