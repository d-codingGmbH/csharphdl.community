/* The private VS Code API handle stays in this bounded host adapter. */
(function(){
  'use strict';
  const boot=globalThis.CHDL_M25_WAVE_BOOT,api=acquireVsCodeApi(),SCHEMA='chdl.services.m25.wave-host.v1',pending=new Map();
  let sequence=0,epoch=boot.epoch,disposed=false,view=null;
  const bytes=value=>new TextEncoder().encode(JSON.stringify(value)).length;
  function need(ok,message){if(!ok)throw new Error(message);}
  function envelope(kind,id,payload){return {schema:SCHEMA,viewId:boot.view.viewId,resourceId:boot.view.resourceId,contextId:boot.view.contextId,token:boot.token,epoch,id,kind,payload};}
  function post(kind,id,payload){const message=envelope(kind,id,payload);need(bytes(message)<=262144,'Renderer message exceeds 256 KiB.');api.postMessage(message);}
  function cancel(){for(const wait of pending.values()){clearTimeout(wait.timer);wait.reject(Object.assign(new Error('Selection canceled.'),{code:'Canceled'}));}pending.clear();}
  function request(operation,parameters){
    need(!disposed&&pending.size<8,'At most eight pending window requests are permitted.');const id='query-'+(++sequence);
    return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{pending.delete(id);reject(Object.assign(new Error('Bounded window reply timed out.'),{code:'WindowTimeout'}));},5000);pending.set(id,{resolve,reject,timer});post('query',id,{operation,parameters});});
  }
  function navigate(intent){need(!disposed&&pending.size<8,'Too many pending source/window requests.');const id='source-'+(++sequence);return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{pending.delete(id);reject(Object.assign(new Error('Current source navigation timed out.'),{code:'SourceTimeout'}));},15000);pending.set(id,{resolve,reject,timer});post('source-intent',id,intent);});}
  function observed(state){post('observed','observed-'+(++sequence),{state});}
  async function receive(event){
    const message=event.data;if(disposed||!message)return;
    try{
      need(Object.keys(message).sort().join(',')==='contextId,epoch,id,kind,payload,resourceId,schema,token,viewId'&&bytes(message)<=262144,'Closed bounded host message required.');
      need(message.schema===SCHEMA&&message.viewId===boot.view.viewId&&message.resourceId===boot.view.resourceId&&message.contextId===boot.view.contextId&&message.token===boot.token&&Number.isSafeInteger(message.epoch),'Foreign host message.');
      if(message.kind==='invalidate'){if(message.epoch<=epoch)return;epoch=message.epoch;cancel();view?.invalidate();return;}
      if(message.epoch!==epoch)return;
      if(message.kind==='result'||message.kind==='query-error'){
        const wait=pending.get(message.id);if(!wait)return;pending.delete(message.id);clearTimeout(wait.timer);
        if(message.kind==='result')wait.resolve(message.payload);else wait.reject(Object.assign(new Error(message.payload.message),{code:message.payload.code,outcome:message.payload.outcome}));return;
      }
      if(message.kind==='source-result'||message.kind==='source-error'){const wait=pending.get(message.id);if(!wait)return;pending.delete(message.id);clearTimeout(wait.timer);if(message.kind==='source-result')wait.resolve(message.payload.navigation);else wait.reject(Object.assign(new Error(message.payload.message),{code:message.payload.code,outcome:message.payload.outcome,navigation:message.payload.navigation}));return;}
      if(message.kind==='act'){
        try{const state=await view.act(message.payload);post('action-result',message.id,{state});}
        catch(error){post('action-error',message.id,{code:error.code||'ActionFailure',message:String(error.message).slice(0,400)});}return;
      }
      if(message.kind==='failed'){const status=document.createElement('p');status.setAttribute('role','alert');status.textContent=message.payload.code+': '+message.payload.message;document.getElementById('waveform').prepend(status);}
    }catch(error){post('action-error',message.id||'error-'+(++sequence),{code:'HostProtocol',message:String(error.message).slice(0,400)});}
  }
  window.addEventListener('message',receive);
  post('ready','ready-'+(++sequence),{engine:{userAgent:navigator.userAgent,bigInt:typeof BigInt==='function',canvas2D:true}});
  view=ChdlRenderer.mount(document.getElementById('waveform'),{mode:'service-window',view:boot.view,from:boot.from,to:boot.to,signalIds:boot.signalIds,assertions:boot.assertions,theme:boot.theme,request,cancel:()=>{cancel();post('cancel','cancel-'+(++sequence),{});},onObserved:observed,onIntent:navigate});
  view.ready.catch(error=>post('action-error','initial-'+(++sequence),{code:error.code||'InitialWindow',message:String(error.message).slice(0,400)}));
  window.addEventListener('unload',()=>{disposed=true;cancel();view?.dispose();window.removeEventListener('message',receive);},{once:true});
})();
