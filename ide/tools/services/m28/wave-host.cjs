'use strict';
// Native VS window transport around the same waveform/session/source application.
const fs=require('node:fs'),path=require('node:path'),crypto=require('node:crypto');
const {ServiceClient,ServiceError,strictJson}=require('../../vscode-chdl/service-client');
const {WaveformViews}=require('../../vscode-chdl/waveform-view');
const {SourceNavigation}=require('../../vscode-chdl/source-navigation');
const M=require('../../vscode-chdl/waveform-model');
const configurationPath=process.argv[2];
function need(value,message){if(!value)throw new ServiceError('NativeWindow',message);}
need(process.argv.length===3&&path.isAbsolute(configurationPath),'One trusted absolute operator configuration is required.');
const config=strictJson(fs.readFileSync(configurationPath),65536);
need(config.schema==='chdl.services.m28.wave-engine.v1','Unsupported native waveform registration.');
const bundle=path.resolve(__dirname,'../../..'),panels=new Map(),retiredPanels=new Set(),nativeReplies=new Map();
let counter=0,sequence=0,closed=false,output=Promise.resolve(),queuedBytes=0,commands=0;
function timeline(stage,data){if(config.captureTransport)fs.appendFileSync(path.join(path.dirname(config.exitReceiptPath),'host-timeline.ndjson'),JSON.stringify({stage,at:Date.now(),...data})+'\n');}
function emit(value){
  timeline('emit',{kind:value.kind,id:value.id,panelId:value.panelId});
  const bytes=Buffer.from(JSON.stringify(value)+'\n');need(bytes.length<=262144&&queuedBytes+bytes.length<=2097152,'Bounded native window output.');queuedBytes+=bytes.length;
  const written=output.then(()=>new Promise((resolve,reject)=>process.stdout.write(bytes,error=>{queuedBytes-=bytes.length;error?reject(error):resolve();})));
  output=written.catch(()=>{void close();});return written;
}
function nativeCall(operation,payload){
  const id='native-'+(++counter);
  return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{nativeReplies.delete(id);reject(new ServiceError('NativeTimeout','Current native source operation exceeded fifteen seconds.'));},15000);nativeReplies.set(id,{resolve,reject,timer});void emit({kind:'native',id,operation,payload});});
}
const themeKinds={light:1,dark:2,'high-contrast':3,'high-contrast-light':4},themeListeners=new Set();
let palette={theme:'dark',colors:{background:'#111a23',foreground:'#edf3fa',line:'#7295b2',accent:'#70d4ff',selection:'#193347'}};
const host={firstPaintMilliseconds:15000,waveformHostStyle:'visualstudio',ColorThemeKind:{Light:1,Dark:2,HighContrast:3,HighContrastLight:4},ViewColumn:{Active:-1,Beside:2,One:1},StatusBarAlignment:{Right:2},Uri:{file:full=>({fsPath:full,toString:()=>full})},window:{
  activeColorTheme:{kind:2},onDidChangeActiveColorTheme(callback){themeListeners.add(callback);return {dispose:()=>themeListeners.delete(callback)};},
  createStatusBarItem:()=>({show(){},hide(){},dispose(){}}),
  createWebviewPanel(type,title,column,options){
    need(panels.size<2,'At most two actual native webviews.');const id='panel-'+(++counter),listeners=new Set(),disposing=new Set();
    const panel={id,viewColumn:column,webview:{cspSource:'https://chdl-waveform.test',
      asWebviewUri(uri){const relative=path.relative(bundle,uri.fsPath);need(relative&&!relative.startsWith('..')&&!path.isAbsolute(relative),'Bundled renderer assets only.');return {toString:()=> 'https://chdl-waveform.test/'+relative.split(path.sep).map(encodeURIComponent).join('/')};},
      onDidReceiveMessage(callback){listeners.add(callback);return {dispose:()=>listeners.delete(callback)};},
      postMessage(message){return emit({kind:'browser',panelId:id,message}).then(()=>true);},
      set html(html){
        const nonce=html.match(/<script nonce="([A-Za-z0-9+/=]+)">globalThis\.(?:CHDL_M25_WAVE_BOOT|CHDL_MIXED_WAVE_BOOT)=/);
        need(nonce,'The shared bootstrap must carry its exact CSP nonce.');
        const shim="function nativeColors(data){if(!data||Object.keys(data).sort().join(',')!=='colors,schema'||data.schema!=='chdl.services.vs-wave-theme.v1'||!data.colors||Object.keys(data.colors).sort().join(',')!=='accent,background,foreground,line,selection'||!Object.values(data.colors).every(v=>typeof v==='string'&&/^#[0-9a-f]{6}$/.test(v)))return false;for(const [key,value]of Object.entries(data.colors))document.documentElement.style.setProperty('--chdl-host-'+key,value);return true;}nativeColors("+JSON.stringify({schema:'chdl.services.vs-wave-theme.v1',colors:palette.colors})+");globalThis.acquireVsCodeApi=()=>Object.freeze({postMessage:message=>chrome.webview.postMessage(message)});chrome.webview.addEventListener('message',event=>{if(!nativeColors(event.data))window.dispatchEvent(new MessageEvent('message',{data:event.data}));});";
        html=html.replace(nonce[0],'<script nonce="'+nonce[1]+'">'+shim+'</script>'+nonce[0]);
        need(Buffer.byteLength(html)<=196608,'Bounded native renderer bootstrap.');void emit({kind:'html',panelId:id,title,html});
      }
    },onDidDispose(callback){disposing.add(callback);return {dispose:()=>disposing.delete(callback)};},
    reveal(){void emit({kind:'reveal',panelId:id});},dispose(){if(!panels.has(id))return;panels.delete(id);retiredPanels.add(id);for(const callback of disposing)callback();void emit({kind:'panel-close',panelId:id});}};
    panels.set(id,{panel,listeners});return panel;
  }
}};
const state={owner:crypto.randomUUID(),generation:1,status:'Connecting',contextId:null,model:null,disposed:false,client:null};
need(!fs.existsSync(config.workspaceStatePath),'Use a fresh owned workspace state.');
fs.writeFileSync(config.workspaceStatePath,JSON.stringify({schema:'chdl.services.r1.workspace-state.v1',ownerId:state.owner,generation:1,dirty:false}));
const hardware={retained:null,current:run=>!closed&&state.status==='Current'&&run.owner===state.owner&&run.generation===state.generation&&run.contextId===state.contextId};
const client=new ServiceClient(config,error=>{state.status='Unavailable';void emit({kind:'status',outcome:'Unavailable',code:error.code,message:error.message});});state.client=client;
const captures=new Map();let captureTruncated=false;
if(config.captureTransport){
  const root=path.dirname(config.exitReceiptPath);
  function capture(name,chunk){let entry=captures.get(name);if(!entry){entry={fd:fs.openSync(path.join(root,name),'wx'),bytes:0};captures.set(name,entry);}if(entry.bytes+chunk.length>16777216){captureTruncated=true;return;}fs.writeSync(entry.fd,chunk);entry.bytes+=chunk.length;}
  const write=client.process.stdin.write.bind(client.process.stdin);
  client.process.stdin.write=(chunk,...args)=>{capture('service-input.ndjson',Buffer.isBuffer(chunk)?chunk:Buffer.from(chunk));return write(chunk,...args);};
  client.process.stdout.on('data',chunk=>capture('service-output.ndjson',chunk));
}
const waves=new WaveformViews(()=>state,hardware,host);
class NativeNavigation extends SourceNavigation{
  async navigate(viewId,raw){
    need(!this.pending,'One current source navigation at a time.');this.pending=true;let entry;
    try{
      entry=waves.views.get(viewId);need(entry,'Unknown native waveform.');this.current(entry);
      const intent=this.intent(entry,raw),ticket={generation:this.generation,epoch:entry.epoch,selectionGeneration:entry.selectionGeneration,cursors:this.cursors(entry),deadline:Date.now()+15000};
      await this.prove(entry,intent,ticket);const target=this.target(entry,intent);
      const selected=await nativeCall('navigate',{generation:state.generation,source:target.source,instanceId:intent.record.sample.instanceId,
        instancePath:entry.view.header.signals.find(s=>s.signalId===intent.record.sample.signalId).instancePath,caseId:target.caseId,origin:target.origin});
      this.current(entry,ticket);need(selected.instanceId===intent.record.sample.instanceId&&selected.path===target.source.path&&selected.start===target.source.start&&selected.length===target.source.length,'Actual native editor selection differs.');
      this.lastNavigation={schema:'chdl.services.m25.source-navigation.v1',status:'Current',viewId,resourceId:entry.view.resourceId,contextId:entry.view.contextId,
        facadeContextId:entry.facadeContext,sourceGeneration:String(entry.generation),jobId:entry.view.provenance.jobId,
        requestIdentity:entry.view.provenance.requestIdentity,traceToken:entry.view.provenance.traceToken,archiveIdentity:entry.view.provenance.archiveIdentity,mapIdentity:entry.view.provenance.mapIdentity,
        instanceId:selected.instanceId,instancePath:selected.instancePath,signalId:intent.record.sample.signalId,projectionOrdinal:intent.record.sample.ordinal,
        nativePosition:M.copy(intent.record.nativePosition),actualRootClockId:intent.record.actualRootClockId,
        source:target.source,caseId:target.caseId,origin:target.origin,selected,selectedText:selected.selectedText,selectedTextHash:selected.selectedTextSha256,
        selectedUtf16Length:selected.length,actualStart:selected.start,actualLength:selected.length};
      this.lastAttempt=null;this.sourceStatus='Current';entry.sourceStatus='Current';entry.navigation=M.copy(this.lastNavigation);return this.inspect();
    }catch(error){this.lastNavigation=null;this.sourceStatus=entry?.view.kind==='recording'?'Historical':'Stale';this.lastAttempt={code:error.code||'SourceUnavailable',outcome:error.outcome||'Unavailable',viewId};if(entry){entry.navigation=null;entry.sourceStatus=this.sourceStatus;}throw error;}
    finally{this.pending=false;}
  }
}
const navigation=new NativeNavigation(()=>state,hardware,waves,host);waves.navigation=navigation;
async function rpc(operation,parameters={},context=state.contextId,timeout=5000){return client.request({owner:state.owner,generation:state.generation,sequence:'native/'+(++sequence),operation,parameters,contextId:context,isCurrent:()=>!closed&&!client.closed&&!client.stopping,timeoutMilliseconds:timeout});}
async function prepare(){
  const reply=await client.discover(state.owner,state.generation,'native-open',()=>!closed,60000);
  need(reply.contextId&&reply.data?.tests?.length===2,'Exact passive R1 declarations required.');state.contextId=reply.contextId;state.model=reply.data;state.status='Current';return {model:state.model,contextId:state.contextId,generation:state.generation,serviceProcessId:client.process.pid};
}
async function run(){
  need(state.status==='Current'&&!hardware.retained,'Refresh before starting another retained capture.');
  const run={owner:state.owner,generation:state.generation,contextId:state.contextId,client,job:(await rpc('r1.test.start',{caseIds:state.model.tests.map(t=>t.id).sort()})).data.job};
  const deadline=Date.now()+60000;
  while(['Queued','Running','Canceling'].includes(run.job.state)){
    need(Date.now()<deadline,'Finite native run deadline.');await new Promise(resolve=>setTimeout(resolve,50));
    run.job=(await rpc('r1.test.status',{jobId:run.job.jobId})).data.job;
  }
  need(run.job.state==='Completed'&&run.job.result,'The native capture did not complete.');hardware.retained=run;return {job:run.job};
}
async function retire(){
  if(state.status!=='Current')return {retired:true,generation:state.generation};state.status='Stale';state.generation++;
  const temporary=config.workspaceStatePath+'.tmp';fs.writeFileSync(temporary,JSON.stringify({schema:'chdl.services.r1.workspace-state.v1',ownerId:state.owner,generation:state.generation,dirty:true}));fs.renameSync(temporary,config.workspaceStatePath);
  navigation.invalidate();waves.invalidateNative();await waves.mixed.invalidateClient(client);return {retired:true,generation:state.generation};
}
async function close(){
  if(closed)return;closed=true;state.disposed=true;
  for(const waiting of nativeReplies.values()){clearTimeout(waiting.timer);waiting.reject(new ServiceError('ClosedView','The native window closed.'));}nativeReplies.clear();
  try{await waves.dispose();}catch(_){}
  await client.stop();navigation.dispose();
  for(const entry of captures.values())fs.closeSync(entry.fd);
  fs.writeFileSync(config.exitReceiptPath,JSON.stringify({schema:'chdl.services.m28.wave-engine-exit.v1',backendProcessId:client.process.pid,backendExitCode:client.exitCode,backendExitSignal:client.exitSignal,closedViews:panels.size===0,captureTruncated}));
}
async function command(message){
  timeline('command',{operation:message.operation,id:message.id});
  need(message&&typeof message.id==='string'&&message.id.length<=64&&++commands<=2048,'Bounded command identity.');
  try{
    let data;
    switch(message.operation){
      case'theme':{
        const p=message.parameters;need(p&&Object.keys(p).sort().join(',')==='colors,theme'&&Object.hasOwn(themeKinds,p.theme)&&p.colors&&Object.keys(p.colors).sort().join(',')==='accent,background,foreground,line,selection'&&Object.values(p.colors).every(v=>typeof v==='string'&&/^#[0-9a-f]{6}$/.test(v)),'Closed native theme and five exact color tokens required.');
        palette=M.copy(p);host.window.activeColorTheme={kind:themeKinds[p.theme]};
        for(const id of panels.keys())await emit({kind:'browser',panelId:id,message:{schema:'chdl.services.vs-wave-theme.v1',colors:palette.colors}});
        for(const callback of themeListeners)callback(host.window.activeColorTheme);data={theme:palette.theme,colors:palette.colors};break;
      }
      case'prepare':data=await prepare();break;
      case'run':data=await run();break;
      case'open':data=await waves.open(message.parameters);break;
      case'mixed-list':data={recordings:await waves.mixed.list()};break;
      case'mixed-open':data=await waves.mixed.open(message.parameters.recordingId);break;
      case'mixed-inspect':data={views:waves.mixed.inspect(),generation:state.generation,status:state.status};break;
      case'close-panel':{
        const panelId=message.parameters.panelId;
        const mixed=[...waves.mixed.views.values()].find(entry=>entry.panel.id===panelId);
        const digital=[...waves.views.values()].find(entry=>entry.panel.id===panelId);
        need(mixed||digital,'Select a live waveform tab.');
        data=mixed?await waves.mixed.close(mixed.view.viewId):await waves.close(digital.view.viewId);break;
      }
      case'act':data=await waves.act(message.parameters.viewId,message.parameters.action);break;
      case'failure':data=await navigation.openFailure(message.parameters.caseId);break;
      case'inspect':{
        const id=message.parameters?.viewId||[...waves.views.keys()].at(-1),job=hardware.retained?.job;
        data={generation:state.generation,status:state.status,views:waves.inspect().openViews,view:id?waves.inspect(id):null,
          navigation:navigation.inspect(),job:job?{jobId:job.jobId,state:job.state,result:{outcome:job.result.outcome,cases:job.result.cases}}:null};break;
      }
      case'retire':data=await retire();break;
      case'close-view':data=await waves.close(message.parameters.viewId);break;
      case'close':await close();data={closed:true};break;
      default:throw new ServiceError('Unsupported','Unknown native waveform operation.');
    }
    await emit({kind:'reply',id:message.id,outcome:'Succeeded',data,error:null});
  }catch(error){await emit({kind:'reply',id:message.id,outcome:error.outcome||'Unavailable',data:null,error:{code:error.code||'NativeWindow',message:String(error.message).slice(0,400)}});}
}
let input=Buffer.alloc(0),pendingCommands=0;
process.stdin.on('data',chunk=>{
  try{
    need(input.length+chunk.length<=1048576,'Native input budget.');input=Buffer.concat([input,chunk]);let at;
    while((at=input.indexOf(10))>=0){
      const message=strictJson(input.subarray(0,at),262144,true);input=input.subarray(at+1);
      if(message.kind==='browser'){
        timeline('browser',{kind:message.message?.kind,panelId:message.panelId});
        if(config.captureTransport)fs.appendFileSync(path.join(path.dirname(config.exitReceiptPath),'browser-input.ndjson'),JSON.stringify({panelId:message.panelId,kind:message.message?.kind,received:Date.now()})+'\n');
        if(retiredPanels.has(message.panelId))continue;
        need(panels.has(message.panelId),'Foreign native browser.');for(const callback of panels.get(message.panelId).listeners)callback(message.message);
      }
      else if(message.kind==='native-reply'){const waiting=nativeReplies.get(message.id);need(waiting,'Foreign native source reply.');nativeReplies.delete(message.id);clearTimeout(waiting.timer);message.outcome==='Succeeded'?waiting.resolve(message.data):waiting.reject(new ServiceError(message.error?.code||'DirtySource',message.error?.message||'Current source refused.','Stale'));}
      else {need(pendingCommands<8,'At most eight pending native commands.');pendingCommands++;void command(message).finally(()=>pendingCommands--);}
    }
  }catch(error){timeline('input-error',{code:error.code,message:String(error.message).slice(0,400)});void close().finally(()=>{process.exitCode=2;process.stdin.pause();process.stdin.unref?.();});}
});
process.stdin.on('end',()=>{void close();});
process.stdout.on('error',()=>{void close();});
process.on('SIGTERM',()=>{void close();});
