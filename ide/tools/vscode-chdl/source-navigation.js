'use strict';
const fs=require('node:fs'),path=require('node:path'),crypto=require('node:crypto');
const {TextDecoder}=require('node:util');
const M=require('./waveform-model'),{ServiceError}=require('./service-client');
const SCHEMA='chdl.services.m25.source-intent.v1';
function need(ok,code,message,outcome='InvalidRequest'){if(!ok)throw new ServiceError(code,message,outcome);}
const hash=bytes=>crypto.createHash('sha256').update(bytes).digest('hex');
const spanOf=source=>Object.fromEntries(['path','hash','sourceUtf16Length','start','length'].map(key=>[key,source[key]]));
class SourceNavigation{
  constructor(state,hardware,waveforms,host){this.host=host||require('vscode');this.state=state;this.hardware=hardware;this.waveforms=waveforms;this.generation=0;this.sequence=0;this.lastNavigation=null;this.lastAttempt=null;this.sourceStatus='None';this.pending=false;this.status=this.host.window.createStatusBarItem(this.host.StatusBarAlignment.Right,10);this.status.name='C# HDL source context';}
  invalidate(){this.generation++;this.lastNavigation=null;this.sourceStatus='Stale';this.status.hide();}
  clearView(viewId){if(this.lastNavigation?.viewId===viewId){this.generation++;this.lastNavigation=null;this.sourceStatus='None';this.status.hide();}}
  dispose(){if(this.disposed)return;this.disposed=true;this.invalidate();this.status.dispose();}
  current(entry,ticket){
    need(!entry.closed,'ClosedView','The source link belongs to a closed view.','ForeignContext');
    if(ticket){need(Date.now()<=ticket.deadline,'SourceDeadline','Source navigation exceeded 15 seconds.','ResourceLimit');need(this.generation===ticket.generation&&entry.epoch===ticket.epoch&&entry.selectionGeneration===ticket.selectionGeneration&&M.same(this.cursors(entry),ticket.cursors),'StaleSelection','The source or exact waveform selection changed during navigation.','Stale');}
    if(entry.view.kind==='recording'&&M.isWide(entry.view)){
      const state=this.state();
      need(this.waveforms.live(entry)&&!state.disposed&&state.status==='Current'&&state.owner===entry.owner&&state.client===entry.client&&state.generation===entry.generation,
        'StaleSource','The recording workspace changed.','Stale');
      return;
    }
    need(entry.view.kind==='native','HistoricalSource','Historical recordings do not grant current source navigation.','Unsupported');
    need(this.waveforms.nativeCurrent(entry)&&!this.state().disposed,'StaleSource','The native capture, current sources or retained parent changed.','Stale');
    const result=this.hardware.retained?.result||this.hardware.retained?.job?.result,p=entry.view.provenance;
    need(result&&result.contextId===entry.facadeContext&&result.requestIdentity===p.requestIdentity&&result.traceToken===p.traceToken&&result.archiveIdentity===p.archiveIdentity&&result.mapIdentity===p.mapIdentity&&result.sourceGeneration===String(entry.generation),'ForeignTrace','The source link is not bound to the retained native closure.','ForeignContext');
    return result;
  }
  cursors(entry){return {activeCursor:entry.renderer?.activeCursor||null,A:entry.renderer?.cursors?.A?.sample.ordinal||null,B:entry.renderer?.cursors?.B?.sample.ordinal||null};}
  intent(entry,raw){
    need(raw&&Object.keys(raw).sort().join(',')==='caseId,contextId,kind,record,resourceId,schema,viewId'&&Buffer.byteLength(JSON.stringify(raw))<=65536,'SourceIntent','Closed bounded source intent required.');
    need(raw.schema===SCHEMA&&['source','expectation'].includes(raw.kind)&&raw.viewId===entry.view.viewId&&raw.resourceId===entry.view.resourceId&&raw.contextId===entry.view.contextId,'ForeignSource','Source intent belongs to another view/context.','ForeignContext');
    need(raw.kind==='source'?raw.caseId===null:typeof raw.caseId==='string'&&raw.caseId.length<=192,'SourceIntent','A separate authored case ID is required.');
    const record=raw.record;
    need(record&&Object.keys(record).sort().join(',')==='actualRootClockId,canonicalCellId,enumLabel,nativePosition,role,sample','SourceIntent','An exact retained projection/native coordinate pair is required.');
    try{M.source(record.sample?.source);M.time(record.sample?.ordinal,false);M.time(record.sample?.time);}catch(_){throw new ServiceError('ForeignSource','Source paths, hashes and exact coordinates must match this view.','ForeignContext');}
    const signal=entry.view.header.signals.find(s=>s.signalId===record.sample.signalId);
    need(signal&&signal.instanceId===record.sample.instanceId&&M.same(signal.source,record.sample.source)&&['InWindow','CarriedIn'].includes(record.role),'ForeignSource','Signal, source span and concrete instance differ.','ForeignContext');
    if(entry.view.kind==='recording')need(raw.kind==='source'&&record.actualRootClockId===null&&record.nativePosition===null,'ForeignPosition','Select an exact retained recording position.','ForeignContext');
    else need(record.actualRootClockId===entry.view.provenance.domainMapping.actualRootClockId&&record.nativePosition?.isComplete===true,'ForeignPosition','A complete original native position and canonical root clock are required.','ForeignContext');
    const retained=[...(entry.renderer?.rows||[]).map(row=>row.record),...Object.values(entry.renderer?.cursors||{})].filter(Boolean);
    need(retained.some(candidate=>M.same(candidate,record)),'NotRetainedSelection','This exact source occurrence is no longer in the current retained rows or two cursors.','NotCaptured');
    return M.copy(raw);
  }
  async shared(entry,operation,parameters,ticket){this.current(entry,ticket);return entry.client.request({owner:entry.owner,generation:entry.generation,sequence:'source/'+(++this.sequence),operation,parameters,resourceId:entry.view.resourceId,contextId:entry.view.contextId,shared:true,timeoutMilliseconds:15000,isCurrent:()=>{try{this.current(entry,ticket);return true;}catch(_){return false;}}});}
  async prove(entry,intent,ticket){
    this.current(entry,ticket);const sample=intent.record.sample,wide=M.isWide(entry.view);
    const slice=wide?{bitOffset:sample.value.bitOffset,bitCount:sample.value.bits.length}:{};
    const query=M.validateQuery(entry.view,{from:sample.time,to:sample.time,signalIds:[sample.signalId],limit:96,cursor:null,carryIn:true,phase:sample.phase,...slice});
    const wire={...query,instanceId:sample.instanceId,clockDomainId:sample.clockDomainId};
    const reply=await this.shared(entry,'trace.window',wire,ticket),window=M.validateWindow(entry.view,query,reply);
    need(!window.hasMore&&window.selectionComplete,'NotCaptured','The exact selected occurrence is not completely captured in this bounded window.','NotCaptured');
    const actual=window.records.find(r=>r.sample.ordinal===sample.ordinal);
    need(actual&&M.same(actual.sample,sample)&&actual.canonicalCellId===intent.record.canonicalCellId&&actual.enumLabel===intent.record.enumLabel,'ForeignSelection','The requested projection row differs from the current owned window.','ForeignContext');
    let binding={nativePosition:null,actualRootClockId:null};
    if(entry.view.kind==='native'){
      const joined=await this.waveforms.facade(entry.client,entry.facadeContext,'r1.wave.positions',{viewId:entry.view.viewId,ordinals:[actual.sample.ordinal]},()=>{try{this.current(entry,ticket);return true;}catch(_){return false;}});
      [binding]=M.validatePositions(entry.view,[actual],joined);
      need(M.same(binding.nativePosition,intent.record.nativePosition)&&binding.actualRootClockId===intent.record.actualRootClockId,'ForeignPosition','The original native frame/sample address differs.','ForeignContext');
    }
    const p=actual.sample.source,parameters={sourceId:p.path,sourceHash:p.hash,sourceGeneration:entry.view.context.identity.sourceGeneration,mode:entry.view.kind==='recording'?'historical':'current',instanceId:actual.sample.instanceId,signalId:actual.sample.signalId};
    const resolved=await this.shared(entry,'source.resolve',parameters,ticket),data=resolved.data;
    need(resolved.contextId===entry.view.contextId&&data&&Object.keys(data).sort().join(',')==='instanceId,signalId,sourceId,span'&&data.sourceId===p.path&&data.instanceId===sample.instanceId&&data.signalId===sample.signalId&&M.same(data.span,p),'ForeignSource','The unchanged shared source resolver did not confirm this exact instance/signal/span.','ForeignContext');
    this.current(entry,ticket);return {...M.copy(actual),nativePosition:M.copy(binding.nativePosition),actualRootClockId:binding.actualRootClockId};
  }
  target(entry,intent){
    const result=this.current(entry),record=intent.record;
    if(intent.kind==='source')return {source:record.sample.source,caseId:null,origin:'signal-declaration'};
    const authored=result.cases.find(c=>c.id===intent.caseId),declaration=this.state().model?.tests.find(c=>c.id===intent.caseId);
    need(authored&&declaration&&authored.instanceId===record.sample.instanceId&&M.capturedSignal(result,authored)===record.sample.signalId&&authored.time===record.sample.time&&authored.phase===record.sample.phase&&M.same(authored.position,record.nativePosition)&&M.same(authored.definitionSource,declaration.definitionSource),'ForeignAssertion','The authored expectation differs from this owned concrete test occurrence.','ForeignContext');
    return {source:authored.definitionSource,caseId:authored.id,origin:'authored-expectation'};
  }
  physical(source){
    const vscode=this.host;
    try{M.source(source);}catch(_){throw new ServiceError('ForeignSource','Only a checked logical source span is allowed.','ForeignContext');}
    const folder=this.state().folder,root=folder?.uri.fsPath;
    need(typeof root==='string'&&path.isAbsolute(root),'MissingWorkspace','The current source workspace is unavailable.','NotFound');
    const candidate=path.resolve(root,source.path);
    need(candidate.startsWith(path.resolve(root)+path.sep),'InvalidPath','Source is outside the selected workspace.','ForeignContext');
    const rejectLinks=()=>{for(let current=candidate;;current=path.dirname(current)){const info=fs.lstatSync(current);need(!info.isSymbolicLink(),'InvalidPath','Linked source paths are not admitted.','ForeignContext');if(path.dirname(current)===current)break;}};
    let raw;
    try{
      rejectLinks();const fd=fs.openSync(candidate,'r');try{const before=fs.fstatSync(fd,{bigint:true});need(before.isFile()&&before.size>0n&&before.size<=8388608n,'SourceLimit','Source must be an ordinary file of at most 8 MiB.','ResourceLimit');const bytes=Buffer.alloc(Number(before.size)+1);let count=0,read;while(count<bytes.length&&(read=fs.readSync(fd,bytes,count,bytes.length-count,null))!==0)count+=read;const after=fs.fstatSync(fd,{bigint:true}),current=fs.statSync(candidate,{bigint:true});rejectLinks();need(BigInt(count)===before.size&&[after,current].every(s=>s.dev===before.dev&&s.ino===before.ino&&s.size===before.size&&s.mtimeNs===before.mtimeNs),'StaleSource','Source changed while reading.','Stale');raw=bytes.subarray(0,count);}finally{fs.closeSync(fd);}
    }catch(error){if(error instanceof ServiceError)throw error;throw new ServiceError(error.code==='ENOENT'?'MissingSource':'SourceUnavailable','The declared physical source is unavailable.',error.code==='ENOENT'?'NotFound':'Unavailable');}
    let text;try{text=new TextDecoder('utf-8',{fatal:true,ignoreBOM:true}).decode(raw);}catch(_){throw new ServiceError('StaleSource','The source is not the retained UTF8 text.','Stale');}
    need(hash(raw)===source.hash&&text.length===source.sourceUtf16Length,'StaleSource','The physical source hash or UTF16 length changed.','Stale');
    const uri=vscode.Uri.file(candidate);need(uri.scheme==='file'&&vscode.workspace.getWorkspaceFolder(uri)?.uri.toString()===folder.uri.toString(),'ForeignSource','The editor URI is outside the selected workspace.','ForeignContext');
    return {candidate,uri,text,selectedText:text.slice(source.start,source.start+source.length)};
  }
  buffer(document,physical,source,version){need(!document.isClosed&&!document.isDirty&&document.uri.scheme==='file'&&document.uri.fsPath===physical.candidate,'DirtySource','Save the unchanged current source buffer before navigating.','Stale');const text=document.getText();need((version===undefined||document.version===version)&&text===physical.text&&text.length===source.sourceUtf16Length&&hash(Buffer.from(text,'utf8'))===source.hash,'StaleSource','The current editor buffer/version differs from the retained source.','Stale');return {text,version:document.version};}
  async navigate(viewId,raw){
    const vscode=this.host;
    need(!this.pending,'NavigationBusy','Another source navigation is active.','ResourceLimit');this.pending=true;const began=Date.now();let entry,previous,editor,touched=false;
    try{
      entry=this.waveforms.views.get(viewId);need(entry,'ClosedView','The source link belongs to a closed waveform.','ForeignContext');this.current(entry);const intent=this.intent(entry,raw),ticket={generation:this.generation,epoch:entry.epoch,selectionGeneration:entry.selectionGeneration,cursors:this.cursors(entry),deadline:began+15000};
      const target=this.target(entry,intent);await this.prove(entry,intent,ticket);const physical=this.physical(target.source);this.current(entry,ticket);
      const document=await vscode.workspace.openTextDocument(physical.uri),admitted=this.buffer(document,physical,target.source);await this.prove(entry,intent,ticket);this.buffer(document,physical,target.source,admitted.version);this.current(entry,ticket);
      previous=vscode.window.activeTextEditor;const oldSelections=previous?.selections.map(selection=>new vscode.Selection(selection.anchor,selection.active)),oldTarget=vscode.window.visibleTextEditors.find(item=>item.document.uri.toString()===physical.uri.toString()),oldTargetSelections=oldTarget?.selections.map(selection=>new vscode.Selection(selection.anchor,selection.active)),oldTabs=new Set(vscode.window.tabGroups.all.flatMap(group=>group.tabs)),previousPanelColumn=entry.panel.viewColumn;
      editor=await vscode.window.showTextDocument(document,{viewColumn:vscode.ViewColumn.One,preserveFocus:false,preview:false});touched=true;
      try{
        this.current(entry,ticket);this.buffer(document,physical,target.source,admitted.version);this.physical(target.source);
        const start=document.positionAt(target.source.start),end=document.positionAt(target.source.start+target.source.length);
        need(document.offsetAt(start)===target.source.start&&document.offsetAt(end)===target.source.start+target.source.length,'SourceSpanMismatch','Exact UTF16 offsets are not addressable in this editor.','Stale');
        editor.selection=new vscode.Selection(start,end);editor.revealRange(new vscode.Range(start,end),vscode.TextEditorRevealType.InCenterIfOutsideViewport);
        await this.prove(entry,intent,ticket);this.buffer(document,physical,target.source,admitted.version);this.physical(target.source);this.current(entry,ticket);
        need(vscode.window.activeTextEditor===editor&&document.getText(editor.selection)===physical.selectedText&&document.offsetAt(editor.selection.start)===target.source.start&&document.offsetAt(editor.selection.end)-target.source.start===target.source.length,'SourceSpanMismatch','Actual editor selection differs from the verified source slice.','Stale');
        const selectedText=physical.selectedText.length<=4096?physical.selectedText:null;
        const instancePath=entry.view.header.instances.find(i=>i.instanceId===intent.record.sample.instanceId).path;
        this.lastNavigation={schema:'chdl.services.m25.source-navigation.v1',status:'Current',origin:target.origin,caseId:target.caseId,viewId,resourceId:entry.view.resourceId,contextId:entry.view.contextId,facadeContextId:entry.facadeContext,sourceGeneration:String(entry.generation),jobId:entry.view.provenance.jobId,requestIdentity:entry.view.provenance.requestIdentity,traceToken:entry.view.provenance.traceToken,archiveIdentity:entry.view.provenance.archiveIdentity,mapIdentity:entry.view.provenance.mapIdentity,instanceId:intent.record.sample.instanceId,instancePath,signalId:intent.record.sample.signalId,projectionOrdinal:intent.record.sample.ordinal,nativePosition:M.copy(intent.record.nativePosition),actualRootClockId:intent.record.actualRootClockId,source:M.copy(target.source),selectedText,selectedTextHash:hash(Buffer.from(physical.selectedText,'utf8')),selectedUtf16Length:physical.selectedText.length,bufferVersion:document.version,line:start.line,character:start.character,endLine:end.line,endCharacter:end.character,actualStart:document.offsetAt(editor.selection.start),actualLength:document.offsetAt(editor.selection.end)-document.offsetAt(editor.selection.start),elapsedMilliseconds:Date.now()-began};
        const status=entry.view.kind==='recording'?'Recorded':'Current',p=intent.record.nativePosition;
        this.lastNavigation.status=status;this.sourceStatus=status;this.lastAttempt={status,code:null,origin:target.origin,viewId};entry.navigation=M.copy(this.lastNavigation);entry.sourceStatus=status;
        this.status.text='$(symbol-field) '+instancePath+(p?' · frame '+p.frameOrdinal+'/'+p.sampleOrdinal:' · recorded source');this.status.tooltip=target.origin+' · '+intent.record.sample.time+' fs · δ'+intent.record.sample.delta+' · '+intent.record.sample.phase+' · '+target.source.path;this.status.show();this.pending=false;return this.inspect();
      }catch(error){
        if(touched){if(oldTargetSelections&&!oldTarget.document.isClosed)oldTarget.selections=oldTargetSelections;for(const tab of vscode.window.tabGroups.all.flatMap(group=>group.tabs))if(!oldTabs.has(tab)&&!tab.isDirty&&tab.input instanceof vscode.TabInputText&&tab.input.uri.toString()===physical.uri.toString())await vscode.window.tabGroups.close(tab,true);
          if(previous&&!previous.document.isClosed){const restored=await vscode.window.showTextDocument(previous.document,{viewColumn:previous.viewColumn,preserveFocus:false,preview:false});restored.selections=oldSelections;}
          else if(!entry.closed)entry.panel.reveal(previousPanelColumn,false);
        }throw error;
      }
    }catch(error){this.lastNavigation=null;this.status.hide();const code=error.code||'SourceUnavailable',outcome=error.outcome||'Unavailable';if(outcome==='Stale'&&entry?.view.kind==='native')this.waveforms.invalidateNative();this.sourceStatus=code==='HistoricalSource'?'Historical':outcome==='Stale'?'Stale':outcome==='NotFound'?'Missing':outcome==='ForeignContext'?'Foreign':outcome==='NotCaptured'?'NotCaptured':'Unavailable';this.lastAttempt={status:this.sourceStatus,code,outcome,message:String(error.message).slice(0,400),viewId};if(entry){entry.navigation=null;entry.sourceStatus=this.sourceStatus;}throw error;}
    finally{this.pending=false;}
  }
  async openFailure(caseId){
    const vscode=this.host;
    const state=this.state(),retained=this.hardware.retained;need(retained&&this.hardware.current(retained)&&retained.job?.state==='Completed','StaleRun','Run the current hardware test before opening its failed occurrence.','Stale');
    const result=retained.result||retained.job.result,authored=result.cases.find(c=>c.id===caseId);need(authored&&authored.status==='Failed','NotFailedCase','Select a failed test in the current owned result.','NotFound');
    const signalId=M.capturedSignal(result,authored);need(signalId,'ForeignAssertion','The failed case has no unique captured storage binding.','ForeignContext');
    let entry=[...this.waveforms.views.values()].find(e=>e.view.kind==='native'&&this.waveforms.nativeCurrent(e)&&e.view.provenance.jobId===retained.job.jobId);
    if(!entry){const opened=await this.waveforms.open({kind:'native'});entry=this.waveforms.views.get(opened.viewId);}
    entry.panel.reveal(entry.panel.viewColumn||vscode.ViewColumn.One,false);
    await this.waveforms.act(entry.view.viewId,{kind:'window',from:authored.time,to:authored.time,signalIds:[signalId]});
    const records=entry.renderer.records.filter(r=>r.role==='InWindow'&&r.sample.signalId===signalId&&r.sample.instanceId===authored.instanceId&&r.sample.time===authored.time&&r.sample.phase===authored.phase&&r.sample.delta===authored.position.delta);
    need(records.length===1,'NotCaptured','The exact failed occurrence is not uniquely present in this bounded page.','NotCaptured');await this.waveforms.act(entry.view.viewId,{kind:'select',ordinal:records[0].sample.ordinal,cursor:'B'});
    const selected=entry.renderer.cursors.B;need(M.same(selected.nativePosition,authored.position)&&selected.actualRootClockId===entry.view.provenance.domainMapping.actualRootClockId&&selected.sample.instanceId===authored.instanceId,'ForeignPosition','The selected waveform does not retain the failed original native pair.','ForeignContext');
    const intent={schema:SCHEMA,kind:'source',viewId:entry.view.viewId,resourceId:entry.view.resourceId,contextId:entry.view.contextId,record:selected,caseId:null};const ticket={generation:this.generation,epoch:entry.epoch,selectionGeneration:entry.selectionGeneration,cursors:this.cursors(entry),deadline:Date.now()+15000};await this.prove(entry,this.intent(entry,intent),ticket);
    entry.failure={caseId,instanceId:authored.instanceId,signalId,projectionOrdinal:selected.sample.ordinal,nativePosition:M.copy(authored.position)};return this.waveforms.inspect(entry.view.viewId);
  }
  inspect(){const result={schema:'chdl.services.m25.source-navigation-state.v1',sourceStatus:this.sourceStatus,pending:this.pending,generation:this.generation,lastNavigation:this.lastNavigation,lastAttempt:this.lastAttempt};need(Buffer.byteLength(JSON.stringify(result))<=65536,'SourceLimit','Navigation inspection exceeds64KiB.','ResourceLimit');return M.copy(result);}
}
module.exports={SourceNavigation};
