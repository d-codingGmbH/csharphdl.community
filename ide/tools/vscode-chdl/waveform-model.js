'use strict';
const crypto = require('node:crypto');
const { ServiceError } = require('./service-client');
const PHASES = new Set(['Before','Stimulus','IntakeSettle','PreCommit','Evaluate','Commit','Propagate','Settled','StartupSettled']);
const HASH = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const copy = value => JSON.parse(JSON.stringify(value));
const canonical = value => Array.isArray(value) ? value.map(canonical) : value && typeof value === 'object' ? Object.fromEntries(Object.keys(value).sort().map(key => [key, canonical(value[key])])) : value;
const same = (a,b) => JSON.stringify(canonical(a)) === JSON.stringify(canonical(b));
function need(ok,message,code='WindowContract') { if (!ok) throw new ServiceError(code,message,'InvalidRequest'); }
function closed(value,keys) { need(value && typeof value === 'object' && !Array.isArray(value) && Object.keys(value).sort().join(',') === [...keys].sort().join(','),'Closed waveform data required.'); }
function time(value,wide=true) { need(typeof value === 'string' && /^(0|[1-9][0-9]*)$/.test(value) && value.length <= (wide?39:20) && BigInt(value) <= (1n << (wide?128n:64n))-1n,'Exact bounded unsigned time/ordinal required.'); return BigInt(value); }
function id(value) { return typeof value === 'string' && value.length>0 && value.length<=192 && !/[\x00-\x20\x7f:\\]/.test(value) && !value.startsWith('/') && !value.split('/').some(p=>p==='.'||p==='..'||p===''); }
function source(value) { closed(value,['path','hash','sourceUtf16Length','start','length']); need(typeof value.path==='string' && value.path.length<=1024 && !value.path.startsWith('/') && !/[\x00-\x1f:\\]/.test(value.path) && !value.path.split('/').some(p=>!p||p==='.'||p==='..') && HASH(value.hash) && ['sourceUtf16Length','start','length'].every(k=>Number.isSafeInteger(value[k])&&value[k]>=0) && value.start+value.length<=value.sourceUtf16Length,'Exact source witness span required.'); }
const isWide = view => view.header?.schema === 'chdl.services.trace.catalog.v2';
function validateView(raw,kind) {
  need(raw?.schema==='chdl.services.r1.wave-view.v1' && raw.kind===kind && id(raw.viewId) && id(raw.resourceId) && HASH(raw.contextId),'Owned waveform view identity required.');
  need(raw.context?.schema==='chdl.services.context.v1' && raw.context.identity?.resourceId===raw.resourceId && raw.context.sourceMode===(kind==='native'?'current':'historical') &&
    crypto.createHash('sha256').update(JSON.stringify(canonical(raw.context))).digest('hex')===raw.contextId,'Shared view context hash differs.');
  need(raw.limits?.maxViews===2 && raw.limits.maxRecords===256 && raw.limits.maxSignals===32 && raw.limits.maxCacheBytes===4194304,'Frozen view limits required.');
  time(raw.coverage?.from);time(raw.coverage?.to);need(BigInt(raw.coverage.from)<=BigInt(raw.coverage.to),'Ordered captured range required.');
  const header=raw.header,wide=isWide(raw);need(header?.timeUnit==='fs'&&header.sourceWitnessOnly===true,'Exact recording header required.');
  if(kind==='native') need(raw.provenance?.kind==='native-owned'&&raw.provenance.nativeCompletion==='Completed' && raw.provenance.projection?.nativeAuthority===false && raw.provenance.projection.ordinalMeaning==='projection-row' &&
    ['Passed','AssertionFailed'].includes(raw.provenance.testOutcome) && HASH(raw.provenance.archiveIdentity) && HASH(raw.provenance.mapIdentity) && id(raw.provenance.domainMapping?.actualRootClockId),'Actual native closure and separate projected coordinates required.');
  if(wide) {
    need(HASH(header.catalogSha256)&&raw.context.identity.mapHash===header.catalogSha256&&
      Number.isInteger(header.signalCount)&&header.signalCount>=1&&header.signalCount<=2048&&header.pageSize===64,'Bounded catalog commitment required.');
    if(kind==='recording') need(raw.provenance?.kind==='recording'&&raw.provenance.sourceMode==='historical'&&raw.provenance.nativeAuthority===false&&
      raw.provenance.underlyingOutcome==='NotEvaluated','Bounded historical catalog commitment required.');
    if(header.signals===undefined)return copy(raw);
    need(header.signals.length===header.signalCount&&Buffer.byteLength(JSON.stringify(header))<=2097152,'Complete bounded catalog required.');
  } else need(header.schema==='chdl.services.trace.ndjson.v1'&&Buffer.byteLength(JSON.stringify(header))<=16384,'Bounded shared recording header required.');
  for(const key of ['signals','instances','types']) need(Array.isArray(header[key])&&header[key].length>0&&header[key].length<=(wide&&key==='signals'?2048:256),'Bounded declaration table required.');
  const instances=new Map(),types=new Map(),signals=new Map();
  for(const instance of header.instances){need(id(instance.instanceId)&&!instances.has(instance.instanceId)&&typeof instance.path==='string','Distinct instance identity required.');source(instance.source);instances.set(instance.instanceId,instance);}
  for(const type of header.types){need(id(type.id)&&!types.has(type.id)&&Number.isInteger(type.width)&&type.width>=1&&type.width<=(wide?16384:4096)&&typeof type.signed==='boolean'&&['Bits4','Logic4','Predicate'].includes(type.valueDomain),'Exact typed value layout required.');if(type.enumMembers)need(type.kind==='Enum'&&Array.isArray(type.enumMembers)&&type.enumMembers.length<=256&&type.enumMembers.every(m=>id(m.name)&&typeof m.encoding==='string'&&m.encoding.length===type.width&&/^[01]+$/.test(m.encoding)),'Bounded enum declaration required.');types.set(type.id,type);}
  for(const signal of header.signals){const type=types.get(signal.typeId),instance=instances.get(signal.instanceId);need(id(signal.signalId)&&!signals.has(signal.signalId)&&instance&&signal.instancePath===instance.path&&type&&signal.width===type.width&&signal.signed===type.signed&&signal.valueDomain===type.valueDomain&&(!wide||typeof signal.label==='string'&&signal.label.length<=96),'Signal type/instance identity differs.');source(signal.source);
    if(signal.clockId!==undefined||signal.clockDomainId!==undefined)need(wide&&id(signal.clockId)&&id(signal.clockDomainId),'Signal clock binding is incomplete.');
    signals.set(signal.signalId,signal);}
  need(raw.provenance?.kind===(kind==='native'?'native-owned':'recording'),'Explicit recording/native provenance required.');
  if(kind==='recording') need(raw.provenance.sourceMode==='historical'&&raw.provenance.underlyingOutcome==='NotEvaluated'&&raw.provenance.nativeAuthority===false,'Recording must remain explicitly historical.');
  return copy(raw);
}
function validateQuery(view,raw) {
  const slice=raw?.bitOffset!==undefined||raw?.bitCount!==undefined;
  closed(raw,['from','to','signalIds','phase','cursor','limit','carryIn',...(slice?['bitOffset','bitCount']:[])]);const from=time(raw.from),to=time(raw.to);
  need(from<=to&&from>=time(view.coverage.from)&&to<=time(view.coverage.to),'Window is outside captured coverage.','NotCaptured');
  need(Array.isArray(raw.signalIds)&&raw.signalIds.length>=1&&raw.signalIds.length<=32&&new Set(raw.signalIds).size===raw.signalIds.length&&raw.signalIds.every(id=>view.header.signals.some(s=>s.signalId===id))&&Number.isInteger(raw.limit)&&raw.limit>=1&&raw.limit<=96&&raw.carryIn===true,'Bounded captured signal selection required.');
  if(slice)need(isWide(view)&&raw.signalIds.length===1&&Number.isInteger(raw.bitOffset)&&raw.bitOffset>=0&&Number.isInteger(raw.bitCount)&&raw.bitCount>=1&&raw.bitCount<=256&&raw.bitOffset+raw.bitCount<=view.header.signals.find(s=>s.signalId===raw.signalIds[0]).width,'Use an exact slice within one captured signal.','SliceRange');
  need(raw.phase===null||PHASES.has(raw.phase),'Named phase required.');need(raw.cursor===null||typeof raw.cursor==='string'&&raw.cursor.length<=4096,'Bounded opaque continuation required.');return copy(raw);
}
function validateWindow(view,query,reply) {
  need(reply.schema==='chdl.services.reply.v1'&&reply.contextId===view.contextId&&reply.resourceId===view.resourceId&&reply.outcome==='Succeeded','Window reply does not match its shared context.');
  const data=reply.data,projection=view.provenance.projection||view.provenance;
  need(data?.integrity==='VerifiedWindow'&&data.indexIdentity===projection.indexIdentity&&data.traceHash===projection.traceHash&&data.sourceGeneration===view.context.identity.sourceGeneration&&
    Array.isArray(data.records)&&data.records.length<=query.limit&&typeof data.hasMore==='boolean'&&typeof data.selectionComplete==='boolean'&&
    (data.hasMore?typeof data.cursor==='string'&&data.cursor.length>0&&data.cursor.length<=4096:data.cursor===null),'Verified bounded window identity/continuation required.');
  for(const key of ['readBytes','cacheBytes','cacheHits','cacheEvictions'])need(Number.isSafeInteger(data[key])&&data[key]>=0,'Exact resource counter required.');
  need(data.readBytes<=16777216&&data.cacheBytes<=4194304,'Window exceeded frozen read/cache budget.');
  let prior=-1n;const wide=isWide(view);
  for(const record of data.records){closed(record,['sample','canonicalCellId','role','enumLabel']);const sample=record.sample;
    closed(sample,['schema','ordinal','time','clockDomainId','clockId','delta','phase','instanceId','signalId','typeId','value','source']);
    const ordinal=time(sample.ordinal,false),tick=time(sample.time),signal=view.header.signals.find(s=>s.signalId===sample.signalId),instance=view.header.instances.find(i=>i.instanceId===sample.instanceId);
    need(ordinal>prior&&signal&&query.signalIds.includes(sample.signalId)&&sample.schema===(wide?'chdl.services.sample.v2':'chdl.services.sample.v1')&&sample.instanceId===signal.instanceId&&sample.typeId===signal.typeId&&
      sample.clockDomainId===(signal.clockDomainId??instance?.clockDomainId)&&sample.clockId===(signal.clockId??instance?.clockId)&&sample.delta>=0&&Number.isSafeInteger(sample.delta)&&PHASES.has(sample.phase)&&(!query.phase||sample.phase===query.phase)&&
      record.canonicalCellId===signal.canonicalCellId&&same(sample.source,signal.source),'Window record source/type/clock/ordinal differs.');prior=ordinal;
    need(record.role==='InWindow'&&tick>=time(query.from)&&tick<=time(query.to)||record.role==='CarriedIn'&&tick<time(query.from),'Window/carry-in role differs from its exact time.');
    closed(sample.value,['width','signed','valueDomain','bits',...(wide?['bitOffset']:[])]);const value=sample.value;
    const count=wide?(query.bitCount??Math.min(128,signal.width)):signal.width;
    need(value.width===signal.width&&value.signed===signal.signed&&value.valueDomain===signal.valueDomain&&typeof value.bits==='string'&&value.bits.length===count&&(!wide||value.bitOffset===(query.bitOffset??0))&&/^[01XZ]+$/.test(value.bits)&&(value.valueDomain!=='Predicate'||/^[01]+$/.test(value.bits)),'Typed raw four-state value differs.');
    const type=view.header.types.find(t=>t.id===sample.typeId),label=type.enumMembers?.find(m=>m.encoding===value.bits)?.name||null;
    need(wide&&type.kind==='Enum'?(record.enumLabel===null||id(record.enumLabel)):record.enumLabel===label,'Enum label must match its declared exact raw encoding.');
  }
  return copy(data);
}
function validatePositions(view,records,reply) {
  const data=reply.data;need(data?.viewId===view.viewId&&data.resourceId===view.resourceId&&data.contextId===view.contextId&&Array.isArray(data.positions)&&data.positions.length===records.length,'Bounded native position join differs.');
  const seen=new Set();for(const binding of data.positions){const record=records.find(r=>r.sample.ordinal===binding.ordinal),p=binding.nativePosition;need(record&&!seen.has(binding.ordinal)&&binding.instanceId===record.sample.instanceId&&binding.signalId===record.sample.signalId&&binding.actualRootClockId===view.provenance.domainMapping.actualRootClockId&&p?.isComplete===true&&p.time===record.sample.time&&p.phase===record.sample.phase&&p.delta===record.sample.delta&&['frameOrdinal','sampleOrdinal','delta'].every(k=>Number.isSafeInteger(p[k])&&p[k]>=0),'Actual native frame/sample pair differs from the selected projection row.');seen.add(binding.ordinal);}
  return copy(data.positions);
}
const ACTIONS={window:['kind','from','to','signalIds'],slice:['kind','offset','count'],select:['kind','ordinal','cursor'],activeCursor:['kind','cursor'],radix:['kind','radix'],enum:['kind','enabled'],group:['kind','instanceId','collapsed'],signalSearch:['kind','text'],eventSearch:['kind','time','phase','delta'],pan:['kind','direction'],zoom:['kind','direction'],fit:['kind'],signal:['kind','signalId'],details:['kind','open'],theme:['kind','theme'],nextPage:['kind'],cancel:['kind'],source:['kind','signalId'],expectation:['kind','caseId']};
function validateAction(action){
  need(action&&ACTIONS[action.kind]&&Object.keys(action).every(k=>ACTIONS[action.kind].includes(k))&&Buffer.byteLength(JSON.stringify(action))<=65536,'Closed bounded waveform action required.');
  switch(action.kind){
    case'window':need(time(action.from)<=time(action.to),'Ordered exact window required.');if(action.signalIds!==undefined)need(Array.isArray(action.signalIds)&&action.signalIds.length>=1&&action.signalIds.length<=32&&new Set(action.signalIds).size===action.signalIds.length&&action.signalIds.every(id),'Select 1…32 distinct signal IDs.');break;
    case'slice':need(Number.isInteger(action.offset)&&action.offset>=0&&action.offset<=16383&&Number.isInteger(action.count)&&action.count>=1&&action.count<=256,'Enter a bit offset and select at most 256 bits.');break;
    case'select':time(action.ordinal,false);need(action.cursor===undefined||['A','B'].includes(action.cursor),'Select cursor A or B.');break;
    case'activeCursor':need(['A','B'].includes(action.cursor),'Select cursor A or B.');break;
    case'radix':need(['binary','hex','decimal'].includes(action.radix),'Select binary, hex or decimal.');break;
    case'enum':need(typeof action.enabled==='boolean','Enum visibility must be Boolean.');break;
    case'group':need(id(action.instanceId)&&typeof action.collapsed==='boolean','Select an exact instance and collapse state.');break;
    case'signalSearch':need(typeof action.text==='string'&&action.text.length<=128,'Signal search is limited to128 characters.');break;
    case'eventSearch':time(action.time);need(action.phase===undefined||PHASES.has(action.phase),'Use a named phase.');need(action.delta===undefined||Number.isSafeInteger(action.delta)&&action.delta>=0,'Use an exact nonnegative delta.');break;
    case'pan':case'zoom':need(action.direction===-1||action.direction===1,'Direction must be -1 or 1.');break;
    case'source':need(id(action.signalId),'Select an exact signal ID.');break;
    case'expectation':need(id(action.caseId),'Select an exact owned case ID.');break;
    case'signal':need(id(action.signalId),'Select an exact captured signal ID.');break;
    case'details':need(typeof action.open==='boolean','Inspector visibility must be Boolean.');break;
    case'theme':need(['dark','light','high-contrast','high-contrast-light'].includes(action.theme),'Select a supported host theme.');break;
  }
  return copy(action);
}
function capturedSignal(result, test) {
  if (result.schema === 'chdl.services.r1.test-result.v3') return test.signalId;
  const bindings = result.captureSignals.filter(s => s.instanceId === test.instanceId && (s.storageId === test.signalId || s.key === test.signalId));
  return bindings.length === 1 ? bindings[0].storageId : undefined;
}
module.exports={validateView,validateQuery,validateWindow,validatePositions,validateAction,need,time,HASH,copy,same,source,isWide,capturedSignal};
