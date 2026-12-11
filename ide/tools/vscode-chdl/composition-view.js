'use strict';
const crypto = require('node:crypto');
const { ServiceError } = require('./service-client');
const html = value => String(value).replace(/[&<>"']/g,c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

class CompositionView {
  constructor(controller, host) { this.controller = controller; this.host = host || require('vscode'); this.token = crypto.randomBytes(20).toString('hex'); this.epoch = 0; this.lastRendered = null; this.readbacks = new Map(); this.invocations = new Map(); }
  open() {
    if (this.panel) { this.panel.reveal(); return; }
    const host = this.host, nonce = crypto.randomBytes(16).toString('hex');
    this.panel = host.window.createWebviewPanel('chdl.composition.selection','C# HDL Registered Composition',host.ViewColumn.Beside,{enableScripts:true,retainContextWhenHidden:true,localResourceRoots:[]});
    this.panel.onDidDispose(() => { this.panel = null; this.epoch++; for (const table of [this.readbacks,this.invocations]) {for (const pending of table.values()) {clearTimeout(pending.timer);pending.reject(new ServiceError('R2ViewClosed','The actual composition view closed.'));}table.clear();} });
    this.panel.webview.onDidReceiveMessage(async message => {
      if (!message || message.token !== this.token || message.epoch !== this.epoch || Buffer.byteLength(JSON.stringify(message)) > 65536) return;
      const invocation = this.invocations.get(message.invocation);
      try {
        if(message.kind==='ui-failure'){if(invocation){this.invocations.delete(message.invocation);clearTimeout(invocation.timer);invocation.reject(new ServiceError('R2ControlSelection',String(message.argument?.message||'Actual control selection unavailable.')));}return;}
        if(message.invocation && (!invocation || invocation.kind!==message.kind))throw new ServiceError('R2ControlCorrelation','Foreign actual UI action.');
        if(message.kind==='dom-readback'){const pending=this.readbacks.get(message.argument?.requestId);if(!pending)return;this.readbacks.delete(message.argument.requestId);clearTimeout(pending.timer);pending.resolve(message.argument);return;}
        const a = message.argument || {}, c = this.controller;
        if (message.kind === 'evaluate') await c.evaluate(a.variant);
        else if (message.kind === 'open') await c.open(a.scenarioId);
        else if (message.kind === 'advance') await c.advance(a.selector);
        else if (message.kind === 'resume') await c.resume();
        else if (message.kind === 'pause') await c.pause();
        else if (message.kind === 'select') await c.select(a.position);
        else if (message.kind === 'window') await c.window(a.fromFrame,2,a.signalIds);
        else if (message.kind === 'cancel') await c.cancel();
        else if (message.kind === 'ready') { await this.update(c.state()); return; }
        else if (message.kind === 'rendered') { this.lastRendered = message.argument; return; }
        else throw new ServiceError('R2Action','Unsupported composition view action.');
        await this.update(c.state());
        if(invocation){this.invocations.delete(message.invocation);clearTimeout(invocation.timer);invocation.resolve(c.state());}
      } catch (error) { if(invocation){this.invocations.delete(message.invocation);clearTimeout(invocation.timer);invocation.reject(error);}await this.panel?.webview.postMessage({kind:'error',token:this.token,message:error.message,code:error.code || 'CompositionView'}); }
    });
    this.panel.webview.html = `<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-${nonce}'; style-src 'nonce-${nonce}'; base-uri 'none'; object-src 'none'"><title>composition native selection</title><style nonce="${nonce}">
body{font:13px var(--vscode-font-family);color:var(--vscode-foreground);background:var(--vscode-editor-background);padding:12px}button,select,input{margin:4px;padding:4px;color:inherit;background:var(--vscode-input-background);border:1px solid var(--vscode-input-border)}table{border-collapse:collapse;width:100%;margin:8px 0}td,th{border:1px solid var(--vscode-panel-border);padding:4px;text-align:left}pre{white-space:pre-wrap;overflow-wrap:anywhere}.muted{opacity:.75}.error{color:var(--vscode-errorForeground)}.row{display:flex;flex-wrap:wrap;align-items:center}select{max-width:90%}h2{font-size:15px}</style></head><body>
<h1>composition native selection</h1><div id="status">Opening the registered current-source service…</div><div id="error" class="error"></div>
<div class="row"><label>Variant <select id="variant"></select></label><button id="evaluate">Evaluate saved sources</button><label>Scenario <select id="scenario"></select></label><button id="open">Open native session</button><button id="cancel">Cancel session</button></div>
<h2>Actual clock roots and realized domains</h2><div id="domains"></div><div class="row"><label>Domain <select id="domain"></select></label><label>Canonical root <select id="clock"></select></label><button id="edge">Next rising frame for domain</button></div>
<h2>Paused native bank</h2><pre id="frame"></pre><div class="row"><button id="next">Next observation</button><button id="resume" hidden>Resume</button><button id="pause" hidden>Pause</button><button id="pre">Next PreCommit</button><button id="settled">Next Settled</button><label>Exact time fs <input id="time" placeholder="optional decimal fs"></label><label>Exact delta <input id="delta" placeholder="optional integer"></label></div>
<h2>Concrete instance and storage</h2><div class="row"><label>Instance <select id="instance"></select></label><label>Signal <select id="signal"></select></label><label>Binding <select id="binding"></select></label><button id="source">Select exact native sample in source</button></div><div id="value"></div>
<h2>Captured frame history</h2><div class="row"><input id="fromFrame" value="0" size="8"><button id="window">Read two captured frames</button><select id="history"></select></div><pre id="selection"></pre><h2>Current C# / baseline provenance</h2><div id="sources"></div>
<script nonce="${nonce}">
const api=acquireVsCodeApi(),token=${JSON.stringify(this.token)};let epoch=${this.epoch},state=null,chosenFrame=null,invocation=null;
const el=id=>document.getElementById(id), text=(id,value)=>{el(id).textContent=value}, send=(kind,argument={})=>api.postMessage({token,epoch,kind,argument,invocation});
function options(id,rows,label,value){const p=el(id),old=p.value;p.replaceChildren();for(const r of rows){const o=document.createElement('option');o.value=String(value(r));o.textContent=label(r);p.appendChild(o)}if([...p.options].some(o=>o.value===old))p.value=old}
function currentFrame(){return chosenFrame||state?.session?.frame}function signal(){return state?.description?.signals.find(s=>s.storageId===el('signal').value&&s.instanceId===el('instance').value)}
function signalChanged(){const s=signal(),f=currentFrame();options('binding',[{domainId:'',clockId:'',role:'No domain focus'},...(s?.domainBindings||[])],b=>b.role+' '+b.domainId+' '+b.clockId,b=>b.domainId);const captured=f?.samples?.find(v=>v.storageId===s?.storageId&&v.instanceId===s?.instanceId),selected=state?.selection;const sample=captured||(selected?.position.frameOrdinal===f?.frameOrdinal&&selected?.sample.storageId===s?.storageId?selected.sample:null);text('value',sample?sample.value.bits+' · '+sample.value.domain+'/'+sample.value.width+' · native sample '+sample.sampleOrdinal:'Value not in this bounded page; exact selection asks the owner for that native sample.');}
function instanceChanged(){const rows=state?.description?.signals.filter(s=>s.instanceId===el('instance').value)||[];options('signal',rows,s=>(s.label||s.key||s.storageId)+' · '+s.source.path+' @'+s.source.start,s=>s.storageId);signalChanged()}
function render(){const d=state?.description,f=currentFrame();document.body.dataset.contextId=state?.contextId||'';document.body.dataset.epoch=String(state?.epoch);document.body.dataset.sessionId=state?.session?.sessionId||'';document.body.dataset.version=state?.session?.version||'';text('status',!d?'Current authority unavailable: evaluate saved source.':(state.evaluated?'Current selection':'Evaluate saved source before execution')+' · '+state.mode+' · '+d.selectionKind+' · '+d.hierarchy.length+' actual instances · '+d.domains.length+' realized domains / '+d.clocks.length+' canonical clocks · generation '+d.generation);if(!d){text('frame','No paused session.');text('value','');text('selection','');return;}
el('resume').hidden=el('pause').hidden=d.selectionKind!=='sustained-composition';
options('variant',state.variants||[d.variant],v=>v,v=>v);options('scenario',d.scenarios,s=>s.scenarioId,s=>s.scenarioId);options('domain',d.domains,x=>x.instancePath+' / '+x.key+' ['+x.domainId+']',x=>x.domainId);options('clock',d.clocks,x=>x.clockId,x=>x.clockId);const focusedDomain=d.domains.find(x=>x.domainId===el('domain').value);if(focusedDomain)el('clock').value=focusedDomain.clockId;
el('domains').replaceChildren();for(const domain of d.domains){const row=document.createElement('div');row.textContent=domain.instancePath+' · '+domain.key+' → '+domain.clockId;el('domains').appendChild(row)}
options('instance',d.hierarchy,i=>i.path+' ['+i.instanceId+'] · '+i.source.path,i=>i.instanceId);instanceChanged();text('frame',f?JSON.stringify({frameOrdinal:f.frameOrdinal,runtimeObservationOrdinal:f.runtimeObservationOrdinal,timeFs:f.timeFs,phase:f.phase,delta:f.delta,isComplete:f.isComplete,episodeComplete:f.episodeComplete,activeDomainIds:f.activeDomainIds,clockIds:f.clockIds,fullSampleCount:f.fullSampleCount,selectedSamplesOnly:f.selectedSamplesOnly},null,2):'No paused session.');
options('history',state.history||[],x=>'frame '+x.frameOrdinal+' · '+x.timeFs+' fs · '+x.phase,x=>x.frameOrdinal);text('selection',state.selection?JSON.stringify(state.selection,null,2):'No source selection. A shared source span never chooses an instance.');
el('sources').replaceChildren();for(const file of d.sourceFiles){const row=document.createElement('div');row.textContent=file.path+' · current '+file.language+' · baseline '+file.originalLanguage+' · '+(file.editedSinceBaseline?'edited since migration':'unchanged baseline bytes');el('sources').appendChild(row)}
api.postMessage({token,epoch,kind:'rendered',argument:{contextId:d.contextId,domainCount:d.domains.length,clockCount:d.clocks.length,frame:f?{frameOrdinal:f.frameOrdinal,timeFs:f.timeFs,phase:f.phase,delta:f.delta}:null,instanceId:el('instance').value,storageId:el('signal').value}})}
const selector=(kind,phase=null)=>({kind,timeFs:el('time').value||null,phase,delta:kind==='position'&&el('delta').value!==''?Number(el('delta').value):null,domainId:null,clockId:null,edge:null});
el('evaluate').onclick=()=>{chosenFrame=null;send('evaluate',{variant:el('variant').value})};el('open').onclick=()=>{chosenFrame=null;send('open',{scenarioId:el('scenario').value})};el('cancel').onclick=()=>send('cancel');
el('resume').onclick=()=>{chosenFrame=null;send('resume')};el('pause').onclick=()=>send('pause');
el('next').onclick=()=>{chosenFrame=null;send('advance',{selector:{...selector('observation'),timeFs:null}})};el('pre').onclick=()=>{chosenFrame=null;send('advance',{selector:selector('position','PreCommit')})};el('settled').onclick=()=>{chosenFrame=null;send('advance',{selector:selector('position','Settled')})};
el('domain').onchange=()=>{const d=state.description.domains.find(d=>d.domainId===el('domain').value);if(d)el('clock').value=d.clockId};el('edge').onclick=()=>{chosenFrame=null;send('advance',{selector:{kind:'domain-edge',timeFs:null,phase:null,delta:null,domainId:el('domain').value,clockId:el('clock').value,edge:'rising'}})};
el('instance').onchange=instanceChanged;el('signal').onchange=signalChanged;el('source').onclick=()=>{const s=signal(),f=currentFrame(),a=f?.sampleAddresses?.find(a=>a.storageId===s?.storageId&&a.instanceId===s?.instanceId),b=s?.domainBindings?.find(b=>b.domainId===el('binding').value);if(!a){text('error','No actual captured address exists for this storage.');return}send('select',{position:{frameOrdinal:f.frameOrdinal,sampleOrdinal:a.sampleOrdinal,timeFs:f.timeFs,phase:f.phase,delta:f.delta,instanceId:a.instanceId,storageId:a.storageId,domainId:b?.domainId||null,clockId:b?.clockId||null}})};
el('window').onclick=()=>send('window',{fromFrame:Number(el('fromFrame').value),signalIds:state.description.signals.slice(0,6).map(s=>s.storageId)});el('history').onchange=()=>{chosenFrame=state.history.find(f=>String(f.frameOrdinal)===el('history').value)||null;render()};
function domReadback(requestId){const controls={};for(const id of ['variant','scenario','domain','clock','instance','signal','binding','history']){const control=el(id);controls[id]={value:control.value,label:control.selectedOptions[0]?.textContent||'',options:[...control.options].map(o=>({value:o.value,text:o.textContent}))}}send('dom-readback',{requestId,contextId:document.body.dataset.contextId,epoch:Number(document.body.dataset.epoch),sessionId:document.body.dataset.sessionId,version:document.body.dataset.version,documentVisible:document.visibilityState==='visible',width:innerWidth,height:innerHeight,statusText:el('status').textContent,frameText:el('frame').textContent,valueText:el('value').textContent,selectionText:el('selection').textContent,domainRows:[...el('domains').children].map(x=>x.textContent),sourceRows:[...el('sources').children].map(x=>x.textContent),controls});}
function setControl(id,value){el(id).value=String(value??'');if(el(id).value!==String(value??''))throw Error('Actual '+id+' control has no such option.');}
function invokeControl(m){invocation=m.requestId;try{const a=m.argument||{};let button;
if(m.action==='evaluate'){setControl('variant',a.variant);button='evaluate'}
else if(m.action==='open'){setControl('scenario',a.scenarioId);button='open'}
else if(m.action==='cancel')button='cancel';
else if(m.action==='pause')button='pause';
else if(m.action==='window'){el('fromFrame').value=String(a.fromFrame??0);button='window'}
else if(m.action==='advance'){const s=a.selector;el('time').value=s.timeFs??'';el('delta').value=s.delta??'';if(s.kind==='observation')button='next';else if(s.kind==='position'&&['PreCommit','Settled'].includes(s.phase))button=s.phase==='PreCommit'?'pre':'settled';else if(s.kind==='domain-edge'&&s.edge==='rising'){setControl('domain',s.domainId);setControl('clock',s.clockId);button='edge'}else throw Error('Select an available native step button.');}
else if(m.action==='select'){const p=a.position;setControl('instance',p.instanceId);instanceChanged();setControl('signal',p.storageId);signalChanged();chosenFrame=p.frameOrdinal===state.session?.frame?.frameOrdinal?null:state.history.find(f=>f.frameOrdinal===p.frameOrdinal);const f=currentFrame(),address=f?.sampleAddresses?.find(x=>x.instanceId===p.instanceId&&x.storageId===p.storageId);if(!f||f.frameOrdinal!==p.frameOrdinal||f.timeFs!==p.timeFs||f.phase!==p.phase||f.delta!==p.delta||address?.sampleOrdinal!==p.sampleOrdinal)throw Error('The actual frame/sample controls differ.');setControl('binding',p.domainId);const b=signal()?.domainBindings?.find(x=>x.domainId===p.domainId);if((b?.clockId||null)!==p.clockId)throw Error('The actual domain/root binding differs.');button='source';}
else throw Error('Unsupported actual UI action.');el(button).click();}catch(error){send('ui-failure',{message:error.message})}finally{invocation=null}}
addEventListener('message',e=>{const m=e.data;if(m.token!==token)return;if(m.kind==='invoke-ui'){invokeControl(m);return}if(m.kind==='dom-readback'){domReadback(m.requestId);return}if(m.kind==='error'){text('error',m.code+': '+m.message);return}if(m.kind==='state'){epoch=m.epoch;if(state?.epoch!==m.state.epoch||!m.state.history?.some(f=>f.frameOrdinal===chosenFrame?.frameOrdinal))chosenFrame=null;state=m.state;text('error','');render()}});send('ready');
</script></body></html>`;
  }
  async update(state) { if (!this.panel) return; const value = {...state,variants:this.controller.registration.variants}; if (Buffer.byteLength(JSON.stringify(value)) > 262144) throw new ServiceError('R2ViewLimit','The bounded composition view state exceeds256KiB.'); await this.panel.webview.postMessage({kind:'state',token:this.token,epoch:this.epoch,state:value}); }
  async invoke(kind,argument) {
    if(!this.panel?.visible||this.invocations.size)throw new ServiceError('R2ControlUnavailable','One actual visible composition control action is required.');
    const requestId=crypto.randomUUID();await this.update(this.controller.state());
    return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{this.invocations.delete(requestId);reject(new ServiceError('R2ControlTimeout','The actual UI action did not complete.'));},65000);this.invocations.set(requestId,{kind,resolve,reject,timer});void this.panel.webview.postMessage({kind:'invoke-ui',token:this.token,requestId,action:kind,argument}).then(ok=>{if(!ok){clearTimeout(timer);this.invocations.delete(requestId);reject(new ServiceError('R2ControlUnavailable','The actual view closed.'));}},reject);});
  }
  async inspect() {
    if(!this.panel?.visible)throw new ServiceError('R2ViewUnavailable','Open the actual visible composition view.');
    if(this.readbacks.size)throw new ServiceError('R2ReadbackBusy','One actual DOM readback at a time.');
    const snapshot=this.controller.state();await this.update(snapshot);const requestId=crypto.randomUUID();
    const observed=await new Promise((resolve,reject)=>{const timer=setTimeout(()=>{this.readbacks.delete(requestId);reject(new ServiceError('R2ViewReadbackTimeout','The actual DOM did not acknowledge its rendered state.'));},3000);this.readbacks.set(requestId,{resolve,reject,timer});void this.panel.webview.postMessage({kind:'dom-readback',token:this.token,requestId}).then(ok=>{if(!ok){clearTimeout(timer);this.readbacks.delete(requestId);reject(new ServiceError('R2ViewReadbackUnavailable','The actual view did not receive readback.'));}},reject);});
    const current=this.controller.state();if(current.epoch!==snapshot.epoch||current.contextId!==snapshot.contextId||current.session?.version!==snapshot.session?.version||observed.contextId!==(snapshot.contextId||'')||observed.epoch!==snapshot.epoch||observed.sessionId!==(snapshot.session?.sessionId||'')||observed.version!==(snapshot.session?.version||''))throw new ServiceError('StaleR2ViewReadback','The actual owner changed during DOM readback.');
    return {viewType:'chdl.composition.selection',visible:!!this.panel?.visible,dom:observed,rendered:this.lastRendered,state:current};
  }
  dispose() { this.panel?.dispose(); }
}
module.exports = { CompositionView };
