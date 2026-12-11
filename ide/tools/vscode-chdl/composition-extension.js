'use strict';
const vscode = require('vscode');
const fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { TextDecoder } = require('node:util');
const { strictJson, ServiceError } = require('./service-client');
const { CompositionController, validateCompositionRegistration } = require('./composition-controller');
const { CompositionView } = require('./composition-view');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
function need(ok,message) { if (!ok) throw new ServiceError('R2Editor',message,'Stale'); }
function physical(root,relative) {
  need(typeof relative === 'string' && !path.isAbsolute(relative) && !relative.split(/[\\/]/).some(x => !x || x === '.' || x === '..'),'Canonical workspace source path required.');
  const file = path.resolve(root,relative); need(file.startsWith(path.resolve(root)+path.sep),'Source is outside the selected workspace.');
  for (let p = file;;p=path.dirname(p)) { need(!fs.lstatSync(p).isSymbolicLink(),'Linked editor/source inputs are unavailable.'); if (path.dirname(p) === p) break; } return file;
}
function activateComposition(context) {
  let controller,view,root,registration,watcher,stopping;
  const connected = value => { void vscode.commands.executeCommand('setContext', 'chdl.composition.connected', Boolean(value)); };
  connected(false);
  const output = vscode.window.createOutputChannel('C# HDL Registered Composition'); context.subscriptions.push(output);
  const selected = uri => root && uri.scheme === 'file' && [registration.projectPath,...registration.sourceFiles].some(p => path.normalize(path.join(root,p)) === path.normalize(uri.fsPath));
  const debug = () => vscode.debug.activeDebugSession?.type === 'csharphdl-composition' ? vscode.debug.activeDebugSession : null;
  async function ownedDebugSession() {
    const ownership = await vscode.commands.executeCommand('chdl.composition.debug.inspect');
    need(ownership?.schema === 'chdl.services.m32.vscode-debug-state.v1' && Array.isArray(ownership.sessions),'The actual composition debugger ownership ledger is required.');
    need(ownership.pendingLaunch === false,'The composition debugger launch is pending; wait for its actual stopped owner.');
    const session = debug(),live = ownership.sessions.filter(owner => owner.ended !== true || owner.adapterExited !== true);
    need(live.length <= 1,'Multiple composition debugger owners remain; confirm their exact exits before continuing.');
    if (!session) { need(live.length === 0,'The composition debugger still owns its backend; confirm its exit before opening a panel owner.'); return null; }
    const matching = ownership.sessions.filter(owner => owner.id === session.id);
    need(matching.length === 1,'The active composition debugger has no exact owned session identity.');
    const owner = matching[0];
    if (owner.ended === true && owner.adapterExited === true) {
      need(live.length === 0 && owner.exitCode === 0 && owner.exitSignal === null,'The exact completed composition debugger must confirm a clean exit before releasing its owner.');
      return null;
    }
    need(live.length === 1 && live[0].id === session.id && owner.retired === false && owner.ended === false && owner.adapterExited === false,'The active composition debugger owner is retired or has an incomplete lifecycle.');
    return session;
  }
  const io = {
    async readSources() {
      need(root && registration,'Open the registered composition workspace.');
      let total = 0; const sources = registration.sourceFiles.map(relative => { const file = physical(root,relative), raw = fs.readFileSync(file); total += raw.length; need(raw.length <= 65536 && total <= 65536,'Saved composition source closure exceeds64KiB.'); const text = new TextDecoder('utf-8',{fatal:true,ignoreBOM:true}).decode(raw); need(Buffer.from(text,'utf8').equals(raw),'Exact UTF8 source bytes required.'); return {path:relative,hash:hash(raw),sourceUtf16Length:text.length,text}; });
      const project = physical(root,registration.projectPath);need(fs.statSync(project).size <= 65536,'Saved composition project exceeds64KiB.');
      return {dirty:vscode.workspace.textDocuments.some(d => selected(d.uri) && d.isDirty),projectHash:hash(fs.readFileSync(project)),sources};
    },
    async debugState() {
      const session = await ownedDebugSession();
      return session ? session.customRequest('chdlR2',{operation:'state',argument:{}}) : null;
    },
    async serviceRequest(operation,parameters,expectedContextId) { const session = await ownedDebugSession(); need(session,'The actual owning composition debugger has ended.'); return session.customRequest('chdlR2',{operation,parameters,expectedContextId}); },
    async navigate(source) {
      const file = physical(root,source.path),raw = fs.readFileSync(file),saved = new TextDecoder('utf-8',{fatal:true,ignoreBOM:true}).decode(raw);
      need(hash(raw) === source.hash && saved.length === source.sourceUtf16Length,'Saved source differs from the selected native binding.');
      const document = await vscode.workspace.openTextDocument(vscode.Uri.file(file));need(!document.isDirty && document.getText() === saved,'Actual source buffer differs from saved bytes.'); const version = document.version;
      const editor = await vscode.window.showTextDocument(document,{preview:false,viewColumn:vscode.ViewColumn.One});
      need(!document.isDirty && document.version === version && document.getText() === saved && hash(fs.readFileSync(file)) === source.hash,'Source changed before selection.');
      const start = document.positionAt(source.start),end = document.positionAt(source.start+source.length);
      need(document.offsetAt(start) === source.start && document.offsetAt(end) === source.start+source.length,'Exact UTF16 source range is unavailable.');
      editor.selection = new vscode.Selection(start,end);editor.revealRange(new vscode.Range(start,end),vscode.TextEditorRevealType.InCenterIfOutsideViewport);
      need(vscode.window.activeTextEditor === editor && !document.isDirty && document.version === version && document.getText(editor.selection) === saved.slice(source.start,source.start+source.length) && hash(fs.readFileSync(file)) === source.hash,'The actual source selection changed.');
      return {path:source.path,sourceHash:source.hash,start:document.offsetAt(editor.selection.start),length:document.offsetAt(editor.selection.end)-document.offsetAt(editor.selection.start),selectedText:document.getText(editor.selection),dirty:document.isDirty,bufferVersion:document.version,position:source.position};
    }
  };
  async function stop() { if (stopping) return stopping; stopping = (async () => { const old=controller;const result=old ? await old.close() : null;if(controller===old){controller=null;connected(false);}watcher?.dispose();watcher=null;view?.dispose();view=null;return result; })();try{return await stopping}finally{stopping=null} }
  async function open() {
    need(vscode.workspace.isTrusted,'Trust the selected composition workspace.');await stop();
    const choices = (vscode.workspace.workspaceFolders || []).filter(f => fs.existsSync(path.join(f.uri.fsPath,'.chdl-r2-selection.json')));
    need(choices.length === 1,'Open one workspace with explicit .chdl-r2-selection.json registration.');root=choices[0].uri.fsPath;
    registration = validateCompositionRegistration(strictJson(fs.readFileSync(physical(root,'.chdl-r2-selection.json')),65536));need(path.normalize(registration.workspaceRoot) === path.normalize(root),'The registered composition workspace differs.');
    controller = new CompositionController(registration,io,state => { connected(state.connected); output.appendLine(JSON.stringify({contextId:state.contextId,mode:state.mode,epoch:state.epoch,session:state.session?.sessionId,version:state.session?.version})); void view?.update(state); });
    await controller.connect();view = new CompositionView(controller);view.open();
    watcher = vscode.workspace.createFileSystemWatcher('**/*');const changed = uri => { if(selected(uri))void controller?.sourceChanged('saved').catch(showError); };
    context.subscriptions.push(watcher,watcher.onDidChange(changed),watcher.onDidCreate(changed),watcher.onDidDelete(changed));return controller.state();
  }
  function showError(error) { output.appendLine(JSON.stringify({code:error.code || 'R2Editor',message:error.message}));void vscode.window.showErrorMessage('C# HDL Composition: '+error.message); }
  const actions = {open,close:stop,prepareDebug:stop,state:async()=>{if(!view)return {connected:false};await controller.refresh();return view.inspect();},evaluate:variant=>view.invoke('evaluate',{variant:variant || registration.variants[0]}),session:scenarioId=>view.invoke('open',{scenarioId:scenarioId || controller.description.scenarios[0].scenarioId}),advance:selector=>view.invoke('advance',{selector}),pause:()=>view.invoke('pause',{}),select:position=>view.invoke('select',{position}),window:(fromFrame=0)=>view.invoke('window',{fromFrame}),cancel:()=>view.invoke('cancel',{})};
  for (const [name,action] of Object.entries(actions)) context.subscriptions.push(vscode.commands.registerCommand('chdl.composition.'+name,async (...args) => { try { need(['open','close','state','prepareDebug'].includes(name) || controller,'Open the registered composition selection first.');return await action(...args); } catch(error) { showError(error);throw error; } }));
  context.subscriptions.push(vscode.debug.registerDebugAdapterTrackerFactory('csharphdl-composition',{createDebugAdapterTracker:()=>({
    onWillReceiveMessage(message){if(message.type==='request'&&['next','stepIn','continue','launch','disconnect','terminate'].includes(message.command))controller?.suspendDebugView();},
    onDidSendMessage(message){if(message.type==='event'&&message.event==='stopped')void controller?.refresh().catch(showError);},
    onExit(){controller?.suspendDebugView();}
  })}));
  context.subscriptions.push(vscode.workspace.onDidChangeTextDocument(e => {if(selected(e.document.uri))void controller?.sourceChanged(e.document.isDirty?'dirty':'saved').catch(showError);}),vscode.workspace.onDidSaveTextDocument(d=>{if(selected(d.uri))void controller?.sourceChanged('saved').catch(showError);}),vscode.workspace.onDidChangeWorkspaceFolders(()=>{void stop();}),{dispose(){void stop();}});
  return stop;
}
module.exports = { activateComposition };
