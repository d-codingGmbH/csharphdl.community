'use strict';
// Native WPF adapter. Editor reads and exact navigation stay in the real IDE.
const fs = require('node:fs'), path = require('node:path');
const { strictJson } = require('../../vscode-chdl/service-client');
const { CompositionController, validateCompositionRegistration } = require('../../vscode-chdl/composition-controller');
if (process.argv.length !== 4 || process.argv[2] !== '--registration' || !path.isAbsolute(process.argv[3])) process.exit(2);
const registration = validateCompositionRegistration(strictJson(fs.readFileSync(process.argv[3]),65536));
let buffer = Buffer.alloc(0),sequence = 0,commands = 0,stopping = false;
const pending = new Map();
function send(value) { const raw = Buffer.from(JSON.stringify(value)+'\n'); if (raw.length > 262145) throw Error('R2 native bridge reply limit'); return new Promise((resolve,reject) => process.stdout.write(raw,error => error ? reject(error) : resolve())); }
function editor(method,argument) {
  if (stopping || pending.size >= 4) return Promise.reject(Error('Native R2 editor unavailable'));
  const id = 'editor/'+(++sequence);
  return new Promise((resolve,reject) => { const timer = setTimeout(() => {pending.delete(id);reject(Error('Native editor deadline'));},15000);pending.set(id,{resolve,reject,timer});void send({kind:'editor',id,method,argument}).catch(reject); });
}
const controller = new CompositionController(registration,{
  readSources:description => editor('readSources',description || null),navigate:source => editor('navigate',source),
  debugState:()=>editor('debugState',null),serviceRequest:(operation,parameters,expectedContextId)=>editor('serviceRequest',{operation,parameters,expectedContextId})
},state => { void send({kind:'state',id:'state',data:state}).catch(() => {void close();}); });
const operations = {
  open:()=>controller.connect(),evaluate:a=>controller.evaluate(a?.variant || registration.variants[0]),
  session:a=>controller.open(a?.scenarioId || controller.description.scenarios[0].scenarioId),advance:a=>controller.advance(a.selector),
  inspect:a=>controller.inspect(a.position,a.signalIds),select:a=>controller.select(a.position),
  window:a=>controller.window(a?.fromFrame || 0,2,a?.signalIds || controller.description.signals.slice(0,6).map(s=>s.storageId)),
  retire:a=>controller.sourceChanged(a?.reason || 'dirty'),cancel:()=>controller.cancel(),state:()=>controller.refresh(),'debug-running':()=>controller.suspendDebugView(),close:()=>controller.close()
};
async function dispatch(value) {
  if (value.kind === 'editorReply') { const held = pending.get(value.id);if(!held)throw Error('Foreign R2 editor reply');pending.delete(value.id);clearTimeout(held.timer);if(value.error)held.reject(Error(value.error.message || 'Native editor refused'));else held.resolve(value.data);return; }
  if (value.kind !== 'command' || typeof value.id !== 'string' || value.id.length > 100 || !Object.hasOwn(operations,value.operation) || ++commands > 2000) throw Error('Closed native R2 command required');
  try { const data = await operations[value.operation](value.argument);await send({kind:'reply',id:value.id,outcome:'Succeeded',data:data ?? null,error:null}); }
  catch(error) { await send({kind:'reply',id:value.id,outcome:error.outcome || 'Unavailable',data:null,error:{code:error.code || 'R2NativeEditor',message:String(error.message).slice(0,400)}}); }
}
process.stdin.on('data',chunk => { try { if(buffer.length+chunk.length>524290)throw Error('R2 native bridge input limit');buffer=Buffer.concat([buffer,chunk]);for(;;){const end=buffer.indexOf(10);if(end<0){if(buffer.length>262144)throw Error('R2 native bridge frame limit');break;}const frame=buffer.subarray(0,end);buffer=buffer.subarray(end+1);void dispatch(strictJson(frame)).catch(()=>{void close();});} }catch{void close();} });
async function close() { if(stopping)return;stopping=true;for(const p of pending.values()){clearTimeout(p.timer);p.reject(Error('Native R2 editor closed'));}pending.clear();try{await controller.close();}catch{process.exitCode=1;} }
process.stdin.on('end',()=>{void close();});process.stdin.on('error',()=>{void close();});process.stdout.on('error',()=>{void close();});
