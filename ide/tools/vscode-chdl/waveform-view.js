'use strict';
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const M = require('./waveform-model');
const {ServiceError} = require('./service-client');
const {MixedWaveformViews} = require('./mixed-waveform-view');
const SCHEMA='chdl.services.m25.wave-host.v1', LIMIT=262144;
const digest=value=>crypto.createHash('sha256').update(typeof value==='string'||Buffer.isBuffer(value)?value:JSON.stringify(value)).digest('hex');
class WaveformViews {
  constructor(state,hardware,host){this.host=host||require('vscode');this.state=state;this.hardware=hardware;this.views=new Map();this.retiredClients=new Set();this.sequence=0;this.opening=0;this.disposed=false;this.mixed=new MixedWaveformViews(this);this.transport=(client,request)=>client.request(request);this.themeSubscription=this.host.window.onDidChangeActiveColorTheme?.(()=>{this.mixed.setTheme(this.theme());for(const entry of this.views.values())if(entry.initialPaintMilliseconds&&!entry.closed)void this.act(entry.view.viewId,{kind:'theme',theme:this.theme()}).catch(error=>{if(!entry.closed)this.failure(entry,error);});});}
  theme(){const kind=this.host.window.activeColorTheme?.kind,K=this.host.ColorThemeKind;if(!K||kind===undefined)return 'dark';return kind===K.Light?'light':kind===K.HighContrast?'high-contrast':kind===K.HighContrastLight?'high-contrast-light':'dark';}
  revealLatest(kind,currentOnly=false){const entry=[...this.views.values()].reverse().find(e=>!e.closed&&(!kind||e.view.kind===kind)&&(!currentOnly||this.live(e)));if(!entry)return null;entry.panel.reveal(entry.panel.viewColumn,false);return this.inspect(entry.view.viewId);}
  async facade(client,context,operation,parameters,isCurrent=()=>!client.closed&&!client.stopping){const state=this.state();return client.request({owner:state.owner,generation:state.generation,sequence:'wave/'+(++this.sequence),operation,parameters,contextId:context,isCurrent,timeoutMilliseconds:5000});}
  async readCatalog(view,client,context,isCurrent){
    const instances=new Map(),types=new Map(),signals=[];
    const merge=(table,items,key)=>{for(const item of items){const id=item[key];M.need(!table.has(id)||M.same(table.get(id),item),'Catalog mapping changed between pages.','CatalogIntegrity');table.set(id,item);}};
    for(let offset=0;offset<view.header.signalCount;offset+=view.header.pageSize){
      const {data}=await this.facade(client,context,'r1.wave.catalog',{viewId:view.viewId,offset},isCurrent);
      const end=Math.min(offset+view.header.pageSize,view.header.signalCount);
      M.need(data?.indexIdentity===view.provenance.indexIdentity&&data.traceHash===view.provenance.traceHash&&data.catalogSha256===view.header.catalogSha256&&
        data.offset===offset&&data.next===(end<view.header.signalCount?end:null)&&Array.isArray(data.signals)&&data.signals.length===end-offset&&
        Array.isArray(data.instances)&&Array.isArray(data.types)&&data.instances.length<=data.signals.length&&data.types.length<=data.signals.length,
        'Catalog page differs from its owned index.','CatalogIntegrity');
      signals.push(...data.signals);merge(instances,data.instances,'instanceId');merge(types,data.types,'id');
    }
    return M.validateView({...view,header:{...view.header,sources:[],instances:[...instances.values()],types:[...types.values()],signals}},view.kind);
  }
  nativeCurrent(entry){const state=this.state(),job=this.hardware.retained?.job;return !entry.stale&&state.status==='Current'&&state.owner===entry.owner&&state.generation===entry.generation&&state.contextId===entry.facadeContext&&job?.state==='Completed'&&job.jobId===entry.view.provenance.jobId&&job.result?.traceToken===entry.view.provenance.traceToken;}
  live(entry){return !this.disposed&&!entry.closed&&!entry.client.closed&&!entry.client.stopping&&(entry.view.kind==='recording'||this.nativeCurrent(entry));}
  async open(options={kind:'native'}){
    const vscode=this.host;
    M.need(!this.disposed&&this.views.size+this.opening+this.mixed.count<2,'Close a waveform before opening another.','ViewLimit');
    M.need(options&&['native','recording'].includes(options.kind)&&Object.keys(options).every(k=>['kind','recordingId'].includes(k)),'Select a native capture or registered historical recording.');
    const state=this.state(),client=state.client,context=state.contextId;
    const firstPaintMilliseconds=this.host.firstPaintMilliseconds??5000;
    M.need(Number.isInteger(firstPaintMilliseconds)&&firstPaintMilliseconds>=1&&firstPaintMilliseconds<=15000,'Bounded host paint deadline required.');
    M.need(state.status==='Current'&&client&&!client.closed&&!client.stopping&&context,'Open a current project before opening its waveform.');
    let parameters;
    if(options.kind==='native'){const retained=this.hardware.retained;M.need(retained&&this.hardware.current(retained)&&retained.job?.state==='Completed','Run the selected hardware tests before opening their completed native capture.');parameters={kind:'native',jobId:retained.job.jobId,traceToken:retained.job.result.traceToken};}
    else {M.need(typeof options.recordingId==='string'&&options.recordingId.length>0&&options.recordingId.length<=192,'Choose a registered historical recording ID.');parameters={kind:'recording',recordingId:options.recordingId};}
    const owner=state.owner,generation=state.generation,began=Date.now();this.opening++;
    let admitted;
    try{
      const reply=await this.facade(client,context,'r1.wave.open',parameters,()=>!this.disposed&&this.state().client===client&&this.state().generation===generation);
      let view=M.validateView(reply.data?.view,options.kind);admitted=view;
      if(M.isWide(view))view=await this.readCatalog(view,client,context,()=>!this.disposed&&this.state().client===client&&this.state().generation===generation);
      M.need(this.state().generation===generation&&this.state().contextId===context,'Source changed while the waveform opened.','Stale');
      const from=view.coverage.from,to=(M.time(from)+1n<=M.time(view.coverage.to)?M.time(from)+1n:M.time(view.coverage.to)).toString();
      const rendererRoot=path.resolve(__dirname,'../waveform-probe'),webRoot=path.join(__dirname,'web'),nonce=crypto.randomBytes(18).toString('base64');
      const panel=vscode.window.createWebviewPanel('chdl.project.waveform',view.kind==='native'?'Waveform · Native capture':'Waveform · Historical recording',vscode.ViewColumn.Active,
        {enableScripts:true,retainContextWhenHidden:true,localResourceRoots:[vscode.Uri.file(rendererRoot),vscode.Uri.file(webRoot)]});
      const entry={view,client,owner,generation,facadeContext:context,panel,epoch:1,token:crypto.randomBytes(16).toString('hex'),pending:new Map(),actions:new Map(),closed:false,stale:false,ready:false,renderer:null,
        requestCount:0,ignoredReplies:0,selectionGeneration:0,canceledSelections:0,sequence:0,lastExchange:null,lastSourceIntent:null,sourceStatus:view.kind==='native'?'Unverified':'Historical',navigation:null,createdAt:began,subscriptions:[],readyPromise:null};
      entry.readyPromise=new Promise((resolve,reject)=>{entry.resolveReady=resolve;entry.rejectReady=reject;entry.readyTimer=setTimeout(()=>reject(new ServiceError('WaveformReady','The waveform did not paint its first bounded window within the selected host deadline. '+(entry.client.lastProtocolError||entry.renderer?.finding?.message||entry.error?.message||'No renderer finding was received.'))),Math.max(1,firstPaintMilliseconds-(Date.now()-began)));});
      entry.readyPromise.catch(()=>{});this.views.set(view.viewId,entry);
      entry.subscriptions.push(panel.webview.onDidReceiveMessage(message=>{void this.receive(entry,message).catch(error=>this.failure(entry,error));}),panel.onDidDispose(()=>{void this.finish(entry).catch(()=>{});}));
      const assets={codec:path.join(rendererRoot,'codec.js'),renderer:path.join(rendererRoot,'renderer/renderer.js'),style:path.join(rendererRoot,'renderer/renderer.css'),hostStyle:path.join(webRoot,this.host.waveformHostStyle==='visualstudio'?'visual-studio.css':'waveform.css'),client:path.join(webRoot,'waveform.js')};
      const pins={};for(const [key,file]of Object.entries(assets)){const info=fs.lstatSync(file);M.need(info.isFile()&&!info.isSymbolicLink()&&info.size<=262144,'Bounded local renderer assets required.');pins[key]=digest(fs.readFileSync(file));}
      const uri=file=>panel.webview.asWebviewUri(vscode.Uri.file(file)).toString(),script=file=>'<script nonce="'+nonce+'" src="'+uri(file)+'"></script>';
      const result=view.kind==='native'&&(this.hardware.retained.result||this.hardware.retained.job.result);
      const cases=result?.schema==='chdl.services.r1.test-result.v3'?result.cases.filter(c=>c.status==='Failed').slice(0,64):result?.cases||[];
      const assertions=cases.map(c=>{const signalId=M.capturedSignal(result,c);M.need(signalId,'The authored case must identify one exact captured storage binding.');return {...Object.fromEntries(['id','status','instanceId','instancePath','time','phase','position'].map(key=>[key,M.copy(c[key])])),signalId};});
      const boot={schema:SCHEMA,view,epoch:entry.epoch,token:entry.token,from,to,signalIds:view.header.signals.slice(0,32).map(s=>s.signalId),assertions,assetPins:pins,theme:this.theme()};
      panel.webview.html='<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; script-src \'nonce-'+nonce+'\'; style-src '+panel.webview.cspSource+'; base-uri \'none\'; object-src \'none\';"><title>C# HDL Waveform</title><link rel="stylesheet" href="'+uri(assets.style)+'"><link rel="stylesheet" href="'+uri(assets.hostStyle)+'"></head><body><main id="waveform">Loading a bounded captured window…</main><script nonce="'+nonce+'">globalThis.CHDL_M25_WAVE_BOOT='+JSON.stringify(boot).replaceAll('<','\\u003c')+';</script>'+script(assets.codec)+script(assets.renderer)+script(assets.client)+'</body></html>';
      await entry.readyPromise;if(this.theme()!==boot.theme)await this.act(view.viewId,{kind:'theme',theme:this.theme()});return this.inspect(view.viewId);
    }catch(error){if(admitted)try{if(this.views.has(admitted.viewId))await this.close(admitted.viewId);else await this.facade(client,context,'r1.wave.close',{viewId:admitted.viewId});}catch(_){}throw error;}
    finally{this.opening--;}
  }
  envelope(entry,kind,id,payload){return {schema:SCHEMA,viewId:entry.view.viewId,resourceId:entry.view.resourceId,contextId:entry.view.contextId,token:entry.token,epoch:entry.epoch,id,kind,payload};}
  async post(entry,kind,id,payload){const message=this.envelope(entry,kind,id,payload);M.need(Buffer.byteLength(JSON.stringify(message))<=LIMIT,'Waveform bridge reply exceeds 256 KiB.');return entry.panel.webview.postMessage(message);}
  async receive(entry,message){
    if(entry.closed)return;M.need(message&&Object.keys(message).sort().join(',')==='contextId,epoch,id,kind,payload,resourceId,schema,token,viewId'&&Buffer.byteLength(JSON.stringify(message))<=LIMIT,'Closed bounded waveform bridge message required.');
    M.need(message.schema===SCHEMA&&message.viewId===entry.view.viewId&&message.resourceId===entry.view.resourceId&&message.contextId===entry.view.contextId&&message.token===entry.token&&Number.isSafeInteger(message.epoch)&&typeof message.id==='string'&&/^[a-z]+-[1-9][0-9]{0,8}$/.test(message.id),'Foreign waveform bridge identity.');
    if(message.epoch!==entry.epoch){entry.ignoredReplies++;return;}
    if(message.kind==='ready'){M.need(!entry.ready,'Duplicate renderer readiness.');entry.ready=true;return;}
    if(message.kind==='cancel'){M.need(message.payload&&Object.keys(message.payload).length===0,'Closed selection cancellation required.');entry.selectionGeneration++;entry.canceledSelections++;return;}
    if(message.kind==='observed'||message.kind==='action-result'){
      const renderer=message.payload?.state;M.need(renderer?.schema==='chdl.services.m25.wave-renderer.v1'&&renderer.viewId===entry.view.viewId&&renderer.resourceId===entry.view.resourceId&&renderer.contextId===entry.view.contextId&&Array.isArray(renderer.records)&&renderer.records.length<=256&&renderer.recordCount===renderer.records.length&&renderer.pending<=8&&renderer.kind===entry.view.kind,'Malformed actual renderer acknowledgement.');
      if(!entry.renderer||renderer.revision>=entry.renderer.revision)entry.renderer=M.copy(renderer);
      if(!entry.initialPaintMilliseconds&&!renderer.stale&&renderer.integrity==='VerifiedWindow'){entry.initialPaintMilliseconds=Date.now()-entry.createdAt;clearTimeout(entry.readyTimer);entry.resolveReady();}
      if(message.kind==='action-result'){const waiting=entry.actions.get(message.id);M.need(waiting,'Unexpected waveform action acknowledgement.');entry.actions.delete(message.id);clearTimeout(waiting.timer);waiting.resolve(this.inspect(entry.view.viewId));}return;
    }
    if(message.kind==='action-error'){const error=new ServiceError(message.payload?.code||'WaveformAction',String(message.payload?.message||'Waveform action failed.').slice(0,400));const waiting=entry.actions.get(message.id);if(waiting){entry.actions.delete(message.id);clearTimeout(waiting.timer);waiting.reject(error);}else if(!entry.initialPaintMilliseconds){if(entry.client.lastProtocolError)error.message+=' '+entry.client.lastProtocolError;this.failure(entry,error);}return;}
    if(message.kind==='source-intent'){
      M.need(this.navigation&&message.payload?.viewId===entry.view.viewId&&message.payload.contextId===entry.view.contextId,'Foreign source intent.');entry.lastSourceIntent=M.copy(message.payload);
      try{const navigation=await this.navigation.navigate(entry.view.viewId,message.payload);if(!entry.closed)await this.post(entry,'source-result',message.id,{navigation});}
      catch(error){if(!entry.closed)await this.post(entry,'source-error',message.id,{code:error.code||'SourceUnavailable',outcome:error.outcome||'Unavailable',message:String(error.message).slice(0,400),navigation:this.navigation.inspect()});}return;
    }
    M.need(message.kind==='query','Unsupported waveform message.');
    const epoch=entry.epoch,began=Date.now();let selection=entry.selectionGeneration,request;
    try{
      M.need(message.payload&&Object.keys(message.payload).sort().join(',')==='operation,parameters'&&message.payload.operation==='window'&&entry.pending.size<8,'Unsupported or excessive waveform requests.');
      M.need(this.live(entry),'The native view is stale or its resource is closed.','Stale');const query=M.validateQuery(entry.view,message.payload.parameters);
      const wireQuery={...query,instanceId:null,clockDomainId:null};
      M.need(!entry.pending.has(message.id)&&entry.selectionGeneration<Number.MAX_SAFE_INTEGER,'Repeated or exhausted waveform selection.');
      const olderSelections=[...entry.pending.keys()];selection=++entry.selectionGeneration;entry.pending.set(message.id,epoch);
      for(const older of olderSelections)await this.post(entry,'query-error',older,{code:'Canceled',message:'A newer window selection replaced this request.',outcome:'Canceled'});
      if(entry.selectionGeneration!==selection){entry.ignoredReplies++;return;}
      const sequence='window/'+(++this.sequence);request={schema:'chdl.services.request.v1',requestId:entry.owner+'/'+entry.generation+'/'+sequence,operation:'trace.window',resourceId:entry.view.resourceId,expectedContextId:entry.view.contextId,parameters:wireQuery};
      const reply=await this.transport(entry.client,{owner:entry.owner,generation:entry.generation,sequence,operation:'trace.window',resourceId:entry.view.resourceId,contextId:entry.view.contextId,parameters:wireQuery,shared:true,timeoutMilliseconds:5000,isCurrent:()=>!entry.closed&&entry.epoch===epoch&&entry.selectionGeneration===selection&&this.live(entry)});
      if(entry.closed||entry.epoch!==epoch||entry.selectionGeneration!==selection||!this.live(entry)){entry.ignoredReplies++;return;}
      const window=M.validateWindow(entry.view,query,reply);let positions=[];
      if(entry.view.kind==='native'&&window.records.length){const joined=await this.facade(entry.client,entry.facadeContext,'r1.wave.positions',{viewId:entry.view.viewId,ordinals:window.records.map(r=>r.sample.ordinal)},()=>!entry.closed&&entry.epoch===epoch&&entry.selectionGeneration===selection&&this.live(entry));positions=M.validatePositions(entry.view,window.records,joined);}
      if(entry.closed||entry.epoch!==epoch||entry.selectionGeneration!==selection||!this.live(entry)){entry.ignoredReplies++;return;}
      entry.requestCount++;entry.lastExchange={request,reply:{schema:reply.schema,requestId:reply.requestId,resourceId:reply.resourceId,contextId:reply.contextId,outcome:reply.outcome,underlyingOutcome:reply.underlyingOutcome,recordCount:window.records.length,recordsHash:digest(window.records),hasMore:window.hasMore,selectionComplete:window.selectionComplete,readBytes:window.readBytes,cacheBytes:window.cacheBytes},elapsedMilliseconds:Date.now()-began};
      await this.post(entry,'result',message.id,{window,positions});
    }catch(error){if(!entry.closed&&entry.epoch===epoch&&entry.selectionGeneration===selection)await this.post(entry,'query-error',message.id,{code:error.code||'WindowFailure',message:String(error.message).slice(0,400),outcome:error.outcome||'Unavailable'});else entry.ignoredReplies++;}
    finally{entry.pending.delete(message.id);}
  }
  failure(entry,error){if(entry.closed)return;entry.error={code:error.code||'WaveformBridge',message:String(error.message).slice(0,400)};if(!entry.initialPaintMilliseconds){clearTimeout(entry.readyTimer);entry.rejectReady(error);}void this.post(entry,'failed','host-'+(++entry.sequence),entry.error).catch(()=>{});}
  async act(viewId,action){const entry=this.views.get(viewId);M.need(entry&&!entry.closed,'The waveform is closed.','ClosedView');M.validateAction(action);M.need(entry.actions.size<8,'Too many pending waveform actions.','PendingLimit');const id='action-'+(++entry.sequence);return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{entry.actions.delete(id);reject(new ServiceError('WaveformActionTimeout','The waveform action was not acknowledged.'));},['source','expectation'].includes(action.kind)?15000:5000);entry.actions.set(id,{resolve,reject,timer});void this.post(entry,'act',id,action).then(ok=>{if(!ok){clearTimeout(timer);entry.actions.delete(id);reject(new ServiceError('ClosedView','The waveform no longer accepts actions.'));}},reject);});}
  inspect(viewId){if(viewId===undefined)return {schema:'chdl.services.m25.wave-views.v1',extensionHostPID:process.pid,openViews:[...this.views.values()].map(e=>({viewId:e.view.viewId,kind:e.view.kind,resourceId:e.view.resourceId,stale:e.stale,ready:Boolean(e.initialPaintMilliseconds)})),retainedHistoricalServices:this.retiredClients.size};const entry=this.views.get(viewId);M.need(entry&&!entry.closed,'The waveform is closed.','ClosedView');const snapshot={schema:'chdl.services.m25.wave-view-state.v1',viewId:entry.view.viewId,kind:entry.view.kind,resourceId:entry.view.resourceId,contextId:entry.view.contextId,facadeContextId:entry.facadeContext,sourceGeneration:String(entry.generation),viewEpoch:entry.epoch,selectionGeneration:entry.selectionGeneration,canceledSelections:entry.canceledSelections,stale:entry.stale,closed:entry.closed,extensionHostPID:process.pid,serviceProcessPID:entry.client.process.pid,pending:entry.pending.size,pendingActions:entry.actions.size,requestCount:entry.requestCount,ignoredReplies:entry.ignoredReplies,initialPaintMilliseconds:entry.initialPaintMilliseconds??null,lastExchange:entry.lastExchange,renderer:entry.renderer,lastSourceIntent:entry.lastSourceIntent,sourceStatus:entry.sourceStatus,navigation:entry.navigation,failure:entry.failure||null,error:entry.error||null};M.need(Buffer.byteLength(JSON.stringify(snapshot))<=LIMIT,'Bounded waveform inspection exceeds 256 KiB.');return M.copy(snapshot);}
  invalidateNative(){this.navigation?.invalidate();for(const entry of this.views.values())if(entry.view.kind==='native'&&!entry.stale){entry.stale=true;entry.epoch++;entry.renderer=null;entry.lastSourceIntent=null;entry.navigation=null;entry.failure=null;entry.sourceStatus='Stale';for(const waiting of entry.actions.values()){clearTimeout(waiting.timer);waiting.reject(new ServiceError('Stale','Native sources or their owned capture changed.','Stale'));}entry.actions.clear();void this.post(entry,'invalidate','host-'+(++entry.sequence),{}).catch(()=>{});void this.closeRoute(entry).catch(error=>{entry.error={code:error.code||'ViewClose',message:error.message};});}}
  async closeRoute(entry){if(entry.closeRoutePromise)return entry.closeRoutePromise;entry.closeRoutePromise=(async()=>{if(entry.routeClosed||entry.client.closed||entry.client.stopping)return;try{const reply=await this.facade(entry.client,entry.facadeContext,'r1.wave.close',{viewId:entry.view.viewId});M.need(reply.data?.viewId===entry.view.viewId&&reply.data.closed===true,'Owned view close was not acknowledged.');entry.routeClosed=true;}catch(error){if(error.code==='UnknownView'&&entry.stale)entry.routeClosed=true;else throw error;}})();return entry.closeRoutePromise;}
  async retireClient(client){
    this.invalidateNative();
    await this.mixed.invalidateClient(client);
    for(const entry of this.views.values())if(entry.client===client&&entry.view.kind==='native')await this.closeRoute(entry);
    if([...this.views.values()].some(entry=>entry.client===client&&entry.view.kind==='recording'&&!entry.closed)){this.retiredClients.add(client);return true;}return false;
  }
  async finish(entry){if(entry.finishPromise)return entry.finishPromise;entry.finishPromise=(async()=>{entry.closed=true;entry.epoch++;clearTimeout(entry.readyTimer);entry.rejectReady(new ServiceError('ClosedView','The waveform was closed.'));for(const waiting of entry.actions.values()){clearTimeout(waiting.timer);waiting.reject(new ServiceError('ClosedView','The waveform was closed.'));}entry.actions.clear();entry.pending.clear();entry.renderer=null;entry.lastSourceIntent=null;entry.lastExchange=null;entry.navigation=null;entry.failure=null;this.navigation?.clearView(entry.view.viewId);entry.subscriptions.splice(0).forEach(item=>item.dispose());this.views.delete(entry.view.viewId);try{await this.closeRoute(entry);}finally{if(this.retiredClients.has(entry.client)&&![...this.views.values()].some(e=>e.client===entry.client&&!e.closed)){this.retiredClients.delete(entry.client);await entry.client.stop();}}})();return entry.finishPromise;}
  async close(viewId){const entry=this.views.get(viewId);M.need(entry,'The waveform is already closed.','ClosedView');entry.panel.dispose();await this.finish(entry);return {viewId,closed:true};}
  async dispose(){if(this.disposed)return;this.disposed=true;this.themeSubscription?.dispose();try{await this.mixed.dispose();}finally{for(const entry of [...this.views.values()])await this.close(entry.view.viewId);for(const client of this.retiredClients)await client.stop();this.retiredClients.clear();}}
}
module.exports={WaveformViews};
