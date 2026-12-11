/* One bounded renderer for both IDEs. No native host, network or filesystem API. */
(function(root,factory){const api=factory(root.WaveformProbe || (typeof require==='function'?require('../codec.js'):null));if(typeof module==='object'&&module.exports)module.exports=api;else root.ChdlRenderer=api;})(globalThis,function(P){
  'use strict';
  function need(ok,code,message){if(!ok)throw new P.Finding(code,message);}
  const copy=v=>JSON.parse(JSON.stringify(v));
  const brief=s=>({id:s.id,timeFs:s.timeFs,delta:s.delta,phase:s.phase,ordinal:s.ordinal});
  function bucket(time,origin,end,width){const a=P.time(origin),b=P.time(end),t=P.time(time);need(Number.isInteger(width)&&width>=1&&width<=4096&&b>=a&&t>=a&&t<=b,'InvalidWindow','Invalid bounded local coordinate.');return Number((t-a)*BigInt(width)/(b-a+1n));}
  function ticks(origin,end){const a=P.time(origin),b=P.time(end);need(b>=a,'InvalidWindow','Reversed time window.');return [...new Set([0n,1n,2n,3n,4n].map(i=>(a+(b-a)*i/4n).toString()))].map(timeFs=>({timeFs,label:P.formatTime(timeFs),offsetFs:(P.time(timeFs)-a).toString()}));}
  function groups(samples){const out=[];for(const s of samples){let g=out.at(-1);if(!g||g.pixel!==s.pixel){g={pixel:s.pixel,samples:[]};out.push(g);}g.samples.push(brief(s));}return out;}
  function mount(root,options){
    if(options.mode==='service-window')return mountService(root,options);
    need(root&&root.ownerDocument,'MissingView','A real document root is required.');
    const {codec,input,sessionId}=options;const session=codec.createSession(input,sessionId);
    const doc=root.ownerDocument, win=doc.defaultView, abort=new win.AbortController();
    let disposed=false,epoch=0,observer=null,frame=0,pendingResize=null;
    let viewport={originFs:'0',endFs:P.MAX.toString(),widthPx:768},sampleWindow=[],selected={A:input.samples[0].id,B:input.samples[0].id},activeCursor='B',lastFinding=null,theme='dark',revision=0;
    root.replaceChildren();root.className='chdl-wave';root.dataset.theme=theme;
    function el(tag,text,cls){const e=doc.createElement(tag);if(text!==undefined)e.textContent=text;if(cls)e.className=cls;return e;}
    const title=el('h1','Recorded waveform'),intro=el('p','Fixed feasibility trace · recorded samples only'),status=el('p','Loading identified samples…');status.setAttribute('role','status');
    const identity=el('p',input.identity.specimenId+' · '+input.identity.manifestSha256,'identity');
    const bar=el('div',undefined,'toolbar');const cursor=el('select');cursor.setAttribute('aria-label','Active cursor');for(const name of ['A','B']){const o=el('option','Cursor '+name);o.value=name;cursor.append(o);}cursor.value='B';
    const themeSelect=el('select');themeSelect.setAttribute('aria-label','Theme');for(const name of ['dark','light']){const o=el('option',name);o.value=name;themeSelect.append(o);}
    const bounds=el('div',undefined,'bounds mono'),cursors=el('div',undefined,'cursors mono'),form=el('form',undefined,'window-form');
    const origin=el('input'),end=el('input');for(const [name,field] of [['Origin fs',origin],['End fs',end]]){field.type='text';field.inputMode='numeric';field.maxLength=39;const label=el('label',name);label.append(field);form.append(label);}
    const apply=el('button','Apply exact window');apply.type='submit';form.append(apply);
    const timeline=el('div',undefined,'timeline'),rows=el('div',undefined,'rows'),plot=el('div',undefined,'plot'),canvas=el('canvas');canvas.tabIndex=0;canvas.setAttribute('aria-label','Waveform samples; Left/Right choose, Home/End jump, A/B choose cursor');canvas.setAttribute('role','img');
    const ctx=canvas.getContext('2d');need(ctx,'MissingCanvas','Canvas2D is required.');plot.append(canvas);timeline.append(rows,plot);
    const groupList=el('ul',undefined,'groups'),choice=el('select',undefined,'choice');choice.setAttribute('aria-label','Exact recorded sample');choice.size=6;
    const tickList=el('ul',undefined,'ticks'),legend=el('p','0 low ─  ·  1 high ─  ·  X crossed ×  ·  Z dashed - -  ·  multi-record columns use a hatched marker and an exact chooser','legend');
    const help=el('p','Focus the canvas: ←/→ select the previous/next recorded observation; Home/End select a boundary; A/B switch cursor. Group buttons list every co-located event. Source buttons emit an intent for the IDE.','help');
    const signalNodes=new Map();
    function listen(node,type,fn){node.addEventListener(type,fn,{signal:abort.signal});}
    function fail(e){if(disposed)return;lastFinding={code:e.code||'RendererFailure',message:String(e.message).slice(0,300)};status.setAttribute('role','alert');status.textContent=lastFinding.code+': '+lastFinding.message;}
    async function guarded(fn){try{return await fn();}catch(e){fail(e);return null;}}
    function button(text,fn){const b=el('button',text);b.type='button';listen(b,'click',()=>guarded(fn));return b;}
    bar.append(cursor,button('Pan ←',()=>pan(-1)),button('Pan →',()=>pan(1)),button('Zoom in',()=>zoom(1)),button('Zoom out',()=>zoom(-1)),themeSelect);
    const signalIds=new Set(input.trace.signals.map(s=>s.id));
    for(const signal of input.trace.signals){
      const row=el('div',undefined,'signal'),instance=input.trace.instances.find(i=>i.id===signal.instanceId),name=button(instance.path+' / '+signal.key.split('/').at(-1),()=>sourceIntent(signal.id));name.dataset.signalId=signal.id;name.title=signal.source?'Request verified source navigation':'No recorded source mapping';
      const raw=el('span','', 'raw');row.append(name,raw);rows.append(row);signalNodes.set(signal.id,raw);
    }
    root.append(title,intro,status,identity,bar,bounds,form,cursors,timeline,legend,el('h2','Recorded observations'),groupList,choice,help,el('h2','Exact ticks'),tickList);
    function sample(id){const s=input.samples.find(s=>s.id===id);need(s,'MissingSample','Recorded sample is absent.');return s;}
    async function query(operation,args){
      need(!disposed,'ClosedView','View has been disposed.');const request=session.request(operation,args);const ticket=++epoch;
      const reply=await (options.sendQuery?options.sendQuery(copy(request)):session.execute(request));
      if(disposed||ticket!==epoch)return null;
      const accepted=session.accept(reply);need(accepted.status==='success'&&accepted.complete,'QueryFailure',accepted.finding?.message||'Incomplete result.');return accepted.data;
    }
    function summary(s){return s.id+' · '+P.formatTime(s.timeFs)+' · δ'+s.delta+' · '+s.phase+' · #'+s.ordinal;}
    function state(){
      return {schema:'chdl-m04-renderer-state-v1',sessionId,input:copy(input.identity),disposed,revision,theme,viewport:{...viewport},activeCursor,cursors:{A:brief(sample(selected.A)),B:brief(sample(selected.B)),differenceFs:P.subtract(sample(selected.A).timeFs,sample(selected.B).timeFs),differenceLabel:P.formatDifference(P.subtract(sample(selected.A).timeFs,sample(selected.B).timeFs))},groups:groups(sampleWindow),ticks:ticks(viewport.originFs,viewport.endFs),rows:input.trace.signals.map(s=>({signalId:s.id,instanceId:s.instanceId,key:s.key,label:input.trace.instances.find(i=>i.id===s.instanceId).path+' / '+s.key.split('/').at(-1),width:s.width,raw:sample(selected[activeCursor]).values[s.id]})),finding:lastFinding?{...lastFinding}:null};
    }
    function stroke(x1,y1,x2,y2){ctx.beginPath();ctx.moveTo(x1,y1);ctx.lineTo(x2,y2);ctx.stroke();}
    function draw(){
      const width=viewport.widthPx,height=30+52*input.trace.signals.length,dpr=Math.min(3,Math.max(1,win.devicePixelRatio||1));canvas.width=Math.round(width*dpr);canvas.height=Math.round(height*dpr);canvas.style.width=width+'px';canvas.style.height=height+'px';ctx.setTransform(dpr,0,0,dpr,0,0);
      const styles=win.getComputedStyle(root),color=n=>styles.getPropertyValue(n).trim();ctx.fillStyle=color('--bg');ctx.fillRect(0,0,width,height);ctx.font='12px ui-monospace,monospace';ctx.lineWidth=1;
      const gs=groups(sampleWindow);for(const t of ticks(viewport.originFs,viewport.endFs)){const x=bucket(t.timeFs,viewport.originFs,viewport.endFs,width);ctx.strokeStyle=color('--line');stroke(x,20,x,height);ctx.fillStyle=color('--fg');ctx.fillText('+'+t.offsetFs,x+2,14);}
      input.trace.signals.forEach((signal,row)=>{
        const y=30+row*52,prior=input.samples.filter(s=>P.time(s.timeFs)<P.time(viewport.originFs)).at(-1);
        const segments=[];if(prior)segments.push({pixel:0,raw:prior.values[signal.id]});for(const g of gs)segments.push({pixel:g.pixel,raw:sample(g.samples.at(-1).id).values[signal.id]});
        segments.forEach((s,i)=>{const x=s.pixel,to=segments[i+1]?.pixel??width,raw=s.raw;if(to<=x)return;const len=to-x;ctx.strokeStyle=color('--accent');ctx.fillStyle=color('--fg');ctx.setLineDash([]);
          if(i>0&&raw.length===1&&/^[01]$/.test(raw)&&/^[01]$/.test(segments[i-1].raw)){stroke(x,y+(segments[i-1].raw==='0'?37:12),x,y+(raw==='0'?37:12));}
          if(raw.length===1&&raw==='0'){stroke(x,y+37,to,y+37);ctx.fillText('0',x+3,y+33);}
          else if(raw.length===1&&raw==='1'){stroke(x,y+12,to,y+12);ctx.fillText('1',x+3,y+29);}
          else {ctx.strokeStyle=color(raw.includes('X')?'--unknown':raw.includes('Z')?'--highz':'--accent');if(raw.includes('Z'))ctx.setLineDash([5,4]);ctx.strokeRect(x,y+10,len,28);ctx.setLineDash([]);ctx.save();ctx.beginPath();ctx.rect(x,y+10,len,28);ctx.clip();if(raw.includes('X'))for(let xx=x;xx<x+len;xx+=10){stroke(xx,y+10,xx+12,y+38);stroke(xx,y+38,xx+12,y+10);}ctx.fillStyle=color('--bg');ctx.fillRect(x+2,y+15,Math.min(len,raw.length*8+4),18);ctx.fillStyle=color('--fg');ctx.fillText(raw,x+4,y+29);ctx.restore();}
        });
        for(const g of gs.filter(g=>g.samples.length>1)){ctx.strokeStyle=color('--fg');ctx.setLineDash([2,2]);stroke(g.pixel,y+3,g.pixel,y+48);ctx.setLineDash([]);ctx.fillStyle=color('--fg');ctx.fillText('×'+g.samples.length,g.pixel+2,y+48);}
      });
      for(const name of ['A','B']){const s=sample(selected[name]);if(P.time(s.timeFs)>=P.time(viewport.originFs)&&P.time(s.timeFs)<=P.time(viewport.endFs)){const x=bucket(s.timeFs,viewport.originFs,viewport.endFs,width);ctx.strokeStyle=color('--fg');ctx.lineWidth=name===activeCursor?2:1;ctx.setLineDash(name==='A'?[7,3]:[]);stroke(x,0,x,height);ctx.fillStyle=color('--fg');ctx.fillText(name,x+2,28);ctx.setLineDash([]);}}
    }
    function render(){
      if(disposed)return;revision++;lastFinding=null;status.setAttribute('role','status');status.textContent=sampleWindow.length?sampleWindow.length+' recorded observations · exact selection ready':'No recorded observations in this exact window.';
      bounds.replaceChildren(el('div','Origin '+P.formatTime(viewport.originFs)),el('div','End '+P.formatTime(viewport.endFs)));origin.value=viewport.originFs;end.value=viewport.endFs;
      cursors.replaceChildren(el('div','A '+summary(sample(selected.A))),el('div','B '+summary(sample(selected.B))),el('strong','B − A = '+P.formatDifference(P.subtract(sample(selected.A).timeFs,sample(selected.B).timeFs))));cursor.value=activeCursor;
      for(const s of input.trace.signals){const raw=sample(selected[activeCursor]).values[s.id],node=signalNodes.get(s.id);node.textContent=s.width+' bits · '+raw;node.dataset.state=raw.includes('X')?'X':raw.includes('Z')?'Z':'binary';}
      // A bounded list is rebuilt, while event delegation keeps listener ownership constant.
      groupList.replaceChildren();for(const g of groups(sampleWindow)){const li=el('li'),b=el('button','pixel '+g.pixel+' · '+g.samples.length+' record'+(g.samples.length===1?'':'s'));b.type='button';b.dataset.pixel=String(g.pixel);b.title=g.samples.map(summary).join('\n');li.append(b);groupList.append(li);}
      choice.replaceChildren();for(const s of sampleWindow){const o=el('option',summary(s));o.value=s.id;o.selected=s.id===selected[activeCursor];choice.append(o);}
      tickList.replaceChildren(...ticks(viewport.originFs,viewport.endFs).map(t=>el('li','+'+t.offsetFs+' fs · '+t.label)));draw();
    }
    async function setWindow(next){const args={originFs:next.originFs,endFs:next.endFs,widthPx:next.widthPx,limit:128},data=await query('window',args);if(!data)return false;viewport={originFs:data.originFs,endFs:data.endFs,widthPx:data.widthPx};sampleWindow=data.samples;render();return true;}
    async function select(id,name=activeCursor){need(name==='A'||name==='B','InvalidCursor','Cursor must be A or B.');const data=await query('sample',{sampleId:id});if(!data)return false;selected={...selected,[name]:data.id};activeCursor=name;render();return true;}
    function hitTest(pixel){need(Number.isInteger(pixel)&&pixel>=0&&pixel<viewport.widthPx,'InvalidPixel','Pixel must be inside the bounded viewport.');return copy(groups(sampleWindow).find(g=>g.pixel===pixel)?.samples||[]);}
    async function pan(direction){need(direction===-1||direction===1,'InvalidDirection','Pan direction must be -1 or 1.');const a=P.time(viewport.originFs),b=P.time(viewport.endFs),span=b-a+1n,step=span/2n||1n;let start=a+BigInt(direction)*step;start=start<0n?0n:start;start=start+span-1n>P.MAX?P.MAX-span+1n:start;return setWindow({...viewport,originFs:start.toString(),endFs:(start+span-1n).toString()});}
    async function zoom(direction){need(direction===-1||direction===1,'InvalidDirection','Zoom direction must be -1 or 1.');const a=P.time(viewport.originFs),b=P.time(viewport.endFs),old=b-a+1n;let span=direction===1?(old/2n||1n):old*2n;span=span>P.MAX+1n?P.MAX+1n:span;let anchor=P.time(sample(selected[activeCursor]).timeFs);if(anchor<a||anchor>b)anchor=a+(b-a)/2n;let start=anchor-span/2n;start=start<0n?0n:start;start=start+span-1n>P.MAX?P.MAX-span+1n:start;return setWindow({...viewport,originFs:start.toString(),endFs:(start+span-1n).toString()});}
    function setTheme(value){need(!disposed,'ClosedView','View has been disposed.');need(['dark','light'].includes(value),'InvalidTheme','Use dark or light.');theme=value;root.dataset.theme=value;themeSelect.value=value;render();}
    async function sourceIntent(signalId){need(signalIds.has(signalId),'UnknownIdentity','Signal is absent.');const source=await query('source',{signalId});if(!source)return null;const intent={schema:'chdl-m04-renderer-intent-v1',kind:'source',sessionId,input:copy(input.identity),requestId:'intent-'+epoch,selection:brief(sample(selected[activeCursor])),...copy(source)};if(options.onIntent)await options.onIntent(copy(intent));return intent;}
    listen(form,'submit',e=>{e.preventDefault();guarded(()=>setWindow({...viewport,originFs:origin.value,endFs:end.value}));});
    listen(cursor,'change',()=>{activeCursor=cursor.value;render();});listen(themeSelect,'change',()=>guarded(()=>setTheme(themeSelect.value)));
    listen(choice,'change',()=>guarded(()=>select(choice.value)));
    listen(groupList,'click',e=>{const b=e.target.closest('button[data-pixel]');if(!b||!groupList.contains(b))return;const hits=hitTest(Number(b.dataset.pixel));choice.replaceChildren(...hits.map(s=>{const o=el('option',summary(s));o.value=s.id;return o;}));choice.selectedIndex=-1;choice.focus();status.textContent=hits.length+' exact records at pixel '+b.dataset.pixel+'; choose a phase/delta observation.';});
    listen(canvas,'click',e=>{const rect=canvas.getBoundingClientRect(),pixel=Math.min(viewport.widthPx-1,Math.max(0,Math.floor((e.clientX-rect.left)*viewport.widthPx/rect.width))),hits=hitTest(pixel);if(hits.length===1)guarded(()=>select(hits[0].id));else if(hits.length>1){const b=groupList.querySelector('[data-pixel="'+pixel+'"]');b.click();}});
    listen(canvas,'keydown',e=>{if(e.altKey||e.ctrlKey||e.metaKey)return;if(['a','b','A','B'].includes(e.key)){activeCursor=e.key.toUpperCase();render();e.preventDefault();return;}if(!['ArrowLeft','ArrowRight','Home','End'].includes(e.key)||!sampleWindow.length)return;e.preventDefault();const at=sampleWindow.findIndex(s=>s.id===selected[activeCursor]);const index=e.key==='Home'?0:e.key==='End'?sampleWindow.length-1:Math.min(sampleWindow.length-1,Math.max(0,at+(e.key==='ArrowRight'?1:-1)));guarded(()=>select(sampleWindow[index].id));});
    if(options.autoResize!==false){need(win.ResizeObserver,'MissingPrerequisite','ResizeObserver is required.');observer=new win.ResizeObserver(entries=>{const w=Math.max(1,Math.min(4096,Math.floor(entries[0].contentRect.width)));if(w===viewport.widthPx||disposed)return;pendingResize=w;if(frame)return;frame=win.requestAnimationFrame(()=>{frame=0;const width=pendingResize;guarded(()=>setWindow({...viewport,widthPx:width}));});});observer.observe(plot);}
    const ready=guarded(()=>setWindow(options.viewport||viewport));
    return Object.freeze({ready,setWindow,select,hitTest,pan,zoom,setTheme,sourceIntent,inspect(){const out=state();need(JSON.stringify(out).length<=262144,'ByteLimit','Inspection exceeds 256 KiB.');return copy(out);},dispose(){if(disposed)return;disposed=true;epoch++;session.close();abort.abort();observer?.disconnect();if(frame)win.cancelAnimationFrame(frame);root.replaceChildren(el('p','View closed.'));},get isDisposed(){return disposed;}});
  }
  // Service windows are a separate bounded model, never an M04 codec-decoded specimen.
  function mountService(root, options) {
    need(root && root.ownerDocument, 'MissingView', 'A real document root is required.');
    const doc=root.ownerDocument, win=doc.defaultView, abort=new win.AbortController(), view=options.view, header=view.header;
    const wide=header.schema==='chdl.services.trace.catalog.v2';
    const signalMap=new Map(header.signals.map(s=>[s.signalId,s])), instanceMap=new Map(header.instances.map(i=>[i.instanceId,i]));
    const ROW=32, RULER=28;
    let disposed=false, stale=false, epoch=0, revision=0, page=null, records=[], positions=new Map(), cursors={A:null,B:null};
    let activeCursor='B', radix='binary', enumEnabled=true, from=options.from, to=options.to, phase=null, bitSlice=null;
    let signalIds=options.signalIds||header.signals.slice(0,32).map(s=>s.signalId), scope={from,to}, finding=null, lastAction=Promise.resolve();
    let searchText='', collapsed=new Set(), pending=0, queries=0, paintMilliseconds=0, queryMilliseconds=0, navigation=null;
    let sourceStatus=view.kind==='native'?'Unverified':'Historical', selectedSignalId=signalIds[0], theme='dark', resizeFrame=0, observer;
    const signalButtons=new Map(), loadTickets=new Set();
    root.replaceChildren(); root.className='chdl-wave chdl-workspace';
    function el(tag,text,cls) { const n=doc.createElement(tag); if(text!==undefined)n.textContent=text; if(cls)n.className=cls; return n; }
    function listen(n,type,fn) { n.addEventListener(type,fn,{signal:abort.signal}); }
    function clearAuthority() { stale=true; epoch++; pending=0; finding=null; records=[]; page=null; positions.clear(); cursors={A:null,B:null}; navigation=null; sourceStatus='Stale'; }
    function perform(fn) {
      lastAction=(async()=>{try{return await fn();}catch(error){if(!disposed){
        if(error.code==='Stale'||error.outcome==='Stale')clearAuthority();
        finding={code:error.code||'WindowFailure',message:String(error.message).slice(0,400)}; render();
      }throw error;}})(); lastAction.catch(()=>{}); return lastAction;
    }
    function button(text,fn) { const n=el('button',text);n.type='button';listen(n,'click',()=>perform(fn));return n; }
    function field(label) { const box=el('label',label), input=el('input');input.type='text';box.append(input);return {box,input}; }
    function signalLabel(s) { const witness=header.sources.find(v=>v.path===s.source.path&&v.hash===s.source.hash);return s.label||witness?.text.slice(s.source.start,s.source.start+s.source.length)||s.signalId.split('/').at(-1); }
    function signalPath(s) { return (instanceMap.get(s.instanceId)?.path||s.instanceId)+' / '+signalLabel(s); }
    function icon(node,name,label) {
      const paths={left:'M10 3 5 8l5 5M5 8h9',right:'m6 3 5 5-5 5M2 8h9',zoomIn:'M10.5 10.5 14 14M6.5 3.5v6M3.5 6.5h6',zoomOut:'M10.5 10.5 14 14M3.5 6.5h6',fit:'M2 6V2h4M10 2h4v4M14 10v4h-4M6 14H2v-4',close:'m4 4 8 8M12 4l-8 8',next:'m5 3 5 5-5 5M13 3v10',options:'M2 4h12M2 8h12M2 12h12M5 2v4M11 6v4M6 10v4',inspect:'M2 2h12v12H2zM9 2v12',source:'M9 2H3v12h10V8M8 8l6-6M10 2h4v4'};
      const svg=doc.createElementNS('http://www.w3.org/2000/svg','svg');svg.setAttribute('viewBox','0 0 16 16');svg.setAttribute('aria-hidden','true');svg.setAttribute('focusable','false');
      if(name==='zoomIn'||name==='zoomOut'){const circle=doc.createElementNS(svg.namespaceURI,'circle');circle.setAttribute('cx','6.5');circle.setAttribute('cy','6.5');circle.setAttribute('r','4.5');svg.append(circle);}
      const path=doc.createElementNS(svg.namespaceURI,'path');path.setAttribute('d',paths[name]);svg.append(path);node.replaceChildren(svg);node.classList.add('wave-icon');node.title=label;node.setAttribute('aria-label',label);return node;
    }
    const heading=el('header',undefined,'wave-heading'),title=el('h1','Waveform');
    const provenance=el('span',view.kind==='native'?'Capture':'Archive','identity');
    provenance.title=view.kind==='native'?'Completed simulation capture · test '+view.provenance.testOutcome:wide?'Saved recording with source hashes':'Saved recording. Navigation to current source is unavailable.';
    heading.append(title,provenance);
    const status=el('p','Loading waveform…','wave-status');status.setAttribute('role','status');status.setAttribute('aria-live','polite');
    const bar=el('div',undefined,'toolbar wave-controls');bar.setAttribute('role','toolbar');bar.setAttribute('aria-label','Waveform actions');
    const cursorSelect=el('select');cursorSelect.setAttribute('aria-label','Active cursor');cursorSelect.title='Active measurement cursor · A / B';
    for(const name of ['A','B']){const n=el('option',name);n.value=name;cursorSelect.append(n);}
    const radixSelect=el('select');radixSelect.setAttribute('aria-label','Value radix');radixSelect.title='Signal value format';
    for(const [name,label]of [['binary','Bin'],['hex','Hex'],['decimal','Dec']]){const n=el('option',label);n.value=name;radixSelect.append(n);}
    const enumCheck=el('input');enumCheck.type='checkbox';const enumLabel=el('label','Show enum names');enumLabel.append(enumCheck);
    const panLeft=icon(button('',()=>move('pan',-1)),'left','Pan left'),panRight=icon(button('',()=>move('pan',1)),'right','Pan right');
    const zoomIn=icon(button('',()=>move('zoom',1)),'zoomIn','Zoom in'),zoomOut=icon(button('',()=>move('zoom',-1)),'zoomOut','Zoom out');
    const fit=icon(button('',()=>load({from:view.coverage.from,to:view.coverage.to,cursor:null,phase:null})),'fit','Fit captured range');
    const cancelButton=icon(button('',()=>{epoch++;pending=0;finding={code:'Canceled',message:'Selection canceled. The previous verified window is retained.'};options.cancel?.();render();}),'close','Cancel pending selection');
    const commandRow=el('div',undefined,'wave-command-row');commandRow.append(heading,bar);
    const cursorText=el('div',undefined,'wave-cursor-strip mono');cursorText.setAttribute('aria-label','Exact cursor measurements');
    const filters=el('div',undefined,'wave-filters'),signalField=field('Find signal'),groupBar=el('div',undefined,'wave-groups');
    signalField.input.maxLength=128;signalField.input.placeholder='Find signal';signalField.input.setAttribute('aria-label','Find signal');filters.append(signalField.box);
    const groupButtons=new Map();for(const instance of header.instances){
      const n=button(instance.path,()=>{if(collapsed.has(instance.instanceId))collapsed.delete(instance.instanceId);else collapsed.add(instance.instanceId);render();});
      n.dataset.instanceId=instance.instanceId;groupButtons.set(instance.instanceId,n);groupBar.append(n);
    }
    const timeline=el('div',undefined,'timeline wave-timeline'),rows=el('div',undefined,'rows'),plot=el('div',undefined,'plot'),canvas=el('canvas');
    const signalPanel=el('div',undefined,'wave-signal-panel');signalPanel.append(filters,rows);
    canvas.tabIndex=0;canvas.setAttribute('role','img');canvas.setAttribute('aria-label','Captured waveform. Up/Down choose signal; Left/Right choose event; Home/End boundaries; A/B active cursor.');
    const help=el('p','Up/Down: signal. Left/Right: event. Home/End: first/last event. A/B: measurement cursor. Exact event details and source navigation are in the inspector.','help wave-sr-only');
    help.id='chdl-wave-help-'+view.viewId.replace(/[^a-zA-Z0-9-]/g,'');canvas.setAttribute('aria-describedby',help.id);
    const ctx=canvas.getContext('2d');need(ctx,'MissingCanvas','Canvas2D is required.');plot.append(canvas);timeline.append(signalPanel,plot);
    const loss=el('p',undefined,'wave-loss');loss.setAttribute('role','status');
    const details=el('details',undefined,'wave-inspector'),summary=el('summary','Inspector');
    details.id='chdl-inspector-'+view.viewId.replace(/[^a-zA-Z0-9-]/g,'');
    const inspectorToggle=icon(button('',()=>{details.open=!details.open;if(details.open)summary.focus();}),'inspect','Toggle signal inspector');inspectorToggle.setAttribute('aria-controls',details.id);inspectorToggle.setAttribute('aria-expanded','false');
    const sourceQuick=icon(button('',()=>requestSource(selectedSignalId)),'source','Go to selected signal source');
    const inspectorBody=el('div',undefined,'wave-inspector-body'),selection=el('div',undefined,'wave-selection'),selectionTitle=el('h2'),selectionValue=el('p',undefined,'mono');
    const sourceButton=button('Open source',()=>requestSource(selectedSignalId));selection.append(selectionTitle,selectionValue,sourceButton);
    const navigationStatus=el('p',undefined,'wave-navigation');navigationStatus.setAttribute('role','status');
    const exactCursors=el('div',undefined,'cursors mono');exactCursors.setAttribute('aria-label','Absolute cursor time, phase and delta');
    const section=(label,...children)=>{const n=el('details',undefined,'wave-section');n.append(el('summary',label),...children);return n;};
    const form=el('form',undefined,'window-form'),startField=field('From · fs'),endField=field('To · fs'),apply=el('button','Apply range');apply.type='submit';
    startField.input.maxLength=endField.input.maxLength=39;form.append(startField.box,endField.box,apply);
    const signalSet=el('details',undefined,'wave-signal-set'),signalSelect=el('select');signalSelect.multiple=true;signalSelect.size=Math.min(8,header.signals.length);signalSelect.setAttribute('aria-label','Selected signals');
    for(const signal of header.signals){const n=el('option',signalPath(signal));n.value=signal.signalId;signalSelect.append(n);}
    signalSet.append(el('summary','Captured signals · up to 32'),signalSelect);
    const choice=el('select',undefined,'choice');choice.size=4;choice.setAttribute('aria-label','Exact recorded event');
    const nextButton=icon(button('',()=>load({cursor:page?.cursor},false)),'next','Next captured page');
    const searchForm=el('form',undefined,'window-form'),timeField=field('Event time · fs'),deltaField=field('Delta'),phaseSelect=el('select');phaseSelect.setAttribute('aria-label','Event phase');
    for(const name of ['', 'Before','Stimulus','IntakeSettle','PreCommit','Evaluate','Commit','Propagate','Settled','StartupSettled']){const n=el('option',name||'Any phase');n.value=name;phaseSelect.append(n);}
    const searchButton=el('button','Find event');searchButton.type='submit';searchForm.append(timeField.box,deltaField.box,phaseSelect,searchButton);
    const sliceForm=el('form',undefined,'window-form'),sliceStart=field('Low bit'),sliceCount=field('Bit count');
    const applySlice=el('button','Apply slice');applySlice.type='submit';
    sliceStart.input.value='0';sliceCount.input.value='16';sliceStart.input.inputMode=sliceCount.input.inputMode='numeric';
    sliceStart.input.maxLength=5;sliceCount.input.maxLength=3;
    sliceForm.append(sliceStart.box,sliceCount.box,applySlice);
    const assertionBar=el('div',undefined,'toolbar'),expectationButtons=new Map();
    for(const assertion of options.assertions||[]){
      const n=button('Expectation · '+assertion.instancePath,()=>{
        const record=[atCursor(assertion.signalId),...Object.values(cursors)].find(r=>r&&r.sample.signalId===assertion.signalId&&r.sample.instanceId===assertion.instanceId&&r.sample.time===assertion.time&&r.sample.phase===assertion.phase&&r.sample.delta===assertion.position.delta);
        need(record,'NotCaptured','Select this expectation’s event before opening its source.');return navigate('expectation',record,assertion.id);
      });n.dataset.caseId=assertion.id;expectationButtons.set(assertion.id,n);assertionBar.append(n);
    }
    const scopeText=el('p',undefined,'mono'),rawDetails=el('pre',undefined,'mono');
    const eventSection=section('Captured events',choice,searchForm,scopeText);
    inspectorBody.append(selection,navigationStatus,exactCursors,section('Exact time range',form),signalSet);
    if(wide)inspectorBody.append(section('Bit slice',sliceForm));
    inspectorBody.append(eventSection,assertionBar,section('Raw event',rawDetails));
    details.append(summary,inspectorBody);
    const optionsMenu=el('details',undefined,'wave-options'),optionsSummary=icon(el('summary'),'options','Display options');optionsSummary.setAttribute('aria-label','Display options');
    const optionsBody=el('div',undefined,'wave-options-body');optionsBody.append(enumLabel,el('span','Signal groups','wave-options-label'),groupBar);optionsMenu.append(optionsSummary,optionsBody);
    const divider=()=>{const n=el('span',undefined,'wave-divider');n.setAttribute('role','separator');return n;};
    bar.append(panLeft,panRight,zoomIn,zoomOut,fit,nextButton,cancelButton,divider(),cursorSelect,radixSelect,optionsMenu,sourceQuick,inspectorToggle);
    const workArea=el('div',undefined,'wave-workarea'),footer=el('footer',undefined,'wave-footer');workArea.append(timeline,details);footer.append(status,loss);
    root.append(commandRow,cursorText,workArea,footer,help);
    function exactRecord(record) { const binding=positions.get(record.sample.ordinal);return {...copy(record),nativePosition:copy(binding?.nativePosition||record.nativePosition||null),actualRootClockId:binding?.actualRootClockId||record.actualRootClockId||null}; }
    function coordinate(record) { return (record.role==='CarriedIn'?'Carry-in · ':'')+'row '+record.sample.ordinal+' · '+record.sample.time+' fs · δ'+record.sample.delta+' · '+record.sample.phase+' · '+signalPath(signalMap.get(record.sample.signalId)); }
    function visibleSignals() { return signalIds.map(id=>signalMap.get(id)).filter(s=>!collapsed.has(s.instanceId)&&(!searchText||(signalPath(s)+'/'+s.signalId).toLowerCase().includes(searchText))); }
    function atCursor(id) {
      const cursor=cursors[activeCursor];if(!cursor)return null;
      const pool=records.filter(r=>r.sample.signalId===id&&BigInt(r.sample.ordinal)<=BigInt(cursor.sample.ordinal));if(cursor.sample.signalId===id)pool.push(cursor);
      return pool.sort((a,b)=>BigInt(a.sample.ordinal)<BigInt(b.sample.ordinal)?-1:BigInt(a.sample.ordinal)>BigInt(b.sample.ordinal)?1:0).at(-1)||null;
    }
    function display(record) {
      if(!record)return 'NotCaptured';const value=record.sample.value,bits=value.bits;let text=bits;
      if(radix==='decimal') { if(/^[01]+$/.test(bits)){let n=BigInt('0b'+bits);if(value.signed&&bits[0]==='1'&&bits.length===value.width)n-=1n<<BigInt(value.width);text=n.toString();}else text='Not numeric ('+bits+')'; }
      if(radix==='hex') { const chunks=[];for(let i=bits.length;i>0;i-=4){const part=bits.slice(Math.max(0,i-4),i);chunks.unshift(/^[01]+$/.test(part)?parseInt(part,2).toString(16).toUpperCase():/^X+$/.test(part)?'X':/^Z+$/.test(part)?'Z':'['+part+']');}text='0x'+chunks.join(''); }
      if(bits.length!==value.width)text='['+(value.bitOffset+bits.length-1)+':'+value.bitOffset+'] '+text;
      return (enumEnabled&&record.enumLabel?record.enumLabel+' · ':'')+text;
    }
    function state() { const a=cursors.A,b=cursors.B;return {
      schema:'chdl.services.m25.wave-renderer.v1',viewId:view.viewId,resourceId:view.resourceId,contextId:view.contextId,kind:view.kind,disposed,stale,epoch,revision,from,to,scope:{...scope},phase,signalIds:[...signalIds],activeCursor,radix,enumEnabled,
      selectedSignalId,theme,detailsOpen:details.open,collapsedInstances:[...collapsed],signalSearch:searchText,records:copy(records),recordCount:records.length,cursors:copy(cursors),differenceFs:a&&b?P.subtract(a.sample.time,b.sample.time):null,
      rows:visibleSignals().map(s=>{const r=atCursor(s.signalId);return {signalId:s.signalId,instanceId:s.instanceId,instancePath:instanceMap.get(s.instanceId)?.path,width:s.width,signed:s.signed,valueDomain:s.valueDomain,typeId:s.typeId,raw:r?.sample.value.bits??null,display:display(r),status:r?'Captured':'NotCaptured',record:r?exactRecord(r):null};}),
      hasMore:page?.hasMore??false,selectionComplete:page?.selectionComplete??false,cursor:page?.cursor??null,integrity:page?.integrity??null,readBytes:page?.readBytes??0,cacheBytes:page?.cacheBytes??0,cacheHits:page?.cacheHits??0,cacheEvictions:page?.cacheEvictions??0,
      pending,inFlightRequests:loadTickets.size,queries,paintMilliseconds,queryMilliseconds,finding:copy(finding),sourceStatus,navigation:copy(navigation),provenance:copy(view.provenance)
    }; }
    function plotWidth() { return Math.max(1,Math.min(4096,Math.floor(plot.clientWidth||768))); }
    function loadedTail(width) {
      const last=records.filter(r=>r.role==='InWindow').at(-1);
      return page?.hasMore||page&&!page.selectionComplete?(last?bucket(last.sample.time,from,to,width):0):width;
    }
    function draw(signals) {
      const width=plotWidth(),height=Math.max(80,RULER+ROW*signals.length);
      // Never exceed the old 768px × DPR3 canvas pixel budget at a given height.
      const dpr=Math.min(2,Math.max(1,win.devicePixelRatio||1),Math.sqrt(6912/width));
      canvas.width=Math.floor(width*dpr);canvas.height=Math.floor(height*dpr);canvas.style.width=width+'px';canvas.style.height=height+'px';ctx.setTransform(dpr,0,0,dpr,0,0);
      const style=win.getComputedStyle(root),color=n=>style.getPropertyValue(n).trim();ctx.fillStyle=color('--bg');ctx.fillRect(0,0,width,height);ctx.font='12px ui-monospace,monospace';ctx.lineWidth=1;
      const line=(x,y,xx,yy)=>{ctx.beginPath();ctx.moveTo(x,y);ctx.lineTo(xx,yy);ctx.stroke();};
      for(const tick of ticks(from,to)) { const x=bucket(tick.timeFs,from,to,width);ctx.strokeStyle=color('--line');line(x,20,x,height);ctx.fillStyle=color('--fg');ctx.fillText('+'+tick.offsetFs,x+2,13); }
      const partial=Boolean(page?.hasMore||page&&!page.selectionComplete),tail=loadedTail(width);
      signals.forEach((signal,row)=>{
        const y=RULER+row*ROW,list=records.filter(r=>r.sample.signalId===signal.signalId);
        if(signal.signalId===selectedSignalId){ctx.fillStyle=color('--selection');ctx.fillRect(0,y,width,ROW);}
        for(let i=0;i<list.length;i++) {
          const r=list[i],time=P.time(r.sample.time);if(time>P.time(to))continue;
          const x=time<P.time(from)?0:bucket(r.sample.time,from,to,width),next=list[i+1];
          const right=Math.min(next&&P.time(next.sample.time)<=P.time(to)?bucket(next.sample.time,from,to,width):tail,tail);
          if(right<=x)continue;const raw=r.sample.value.bits;
          ctx.strokeStyle=color(raw.includes('X')?'--unknown':raw.includes('Z')?'--highz':'--accent');ctx.fillStyle=color('--fg');ctx.setLineDash(raw.includes('Z')?[5,4]:[]);
          if(i>0&&/^[01]$/.test(raw)&&/^[01]$/.test(list[i-1].sample.value.bits))line(x,y+(list[i-1].sample.value.bits==='0'?30:8),x,y+(raw==='0'?30:8));
          if(raw==='0'||raw==='1')line(x,y+(raw==='0'?30:8),right,y+(raw==='0'?30:8));else ctx.strokeRect(x,y+6,right-x,20);
          ctx.setLineDash([]);if(raw.includes('X')){line(x,y+6,Math.min(right,x+10),y+26);line(x,y+26,Math.min(right,x+10),y+6);}
          if(right-x>35)ctx.fillText(display(r).slice(0,48),x+3,y+21);
          if(list.filter(v=>v.sample.time===r.sample.time).length>1){ctx.setLineDash([2,2]);line(x,y+2,x,y+30);ctx.setLineDash([]);}
        }
      });
      if(partial) { ctx.strokeStyle=color('--line');ctx.setLineDash([2,4]);for(let x=tail;x<width;x+=16)line(x,RULER,x,height);ctx.setLineDash([]);ctx.fillStyle=color('--fg');ctx.fillText('More pages / incomplete coverage',Math.min(tail+4,Math.max(0,width-235)),height-3); }
      for(const name of ['A','B']) { const r=cursors[name];if(!r||P.time(r.sample.time)<P.time(from)||P.time(r.sample.time)>P.time(to))continue;const x=bucket(r.sample.time,from,to,width);ctx.strokeStyle=color('--fg');ctx.fillStyle=color('--fg');ctx.lineWidth=name===activeCursor?2:1;ctx.setLineDash(name==='A'?[7,3]:[]);line(x,0,x,height);ctx.setLineDash([]);ctx.fillText(name,x+2,27); }ctx.lineWidth=1;
    }
    function chooseSignal(id,focus=false) { need(signalIds.includes(id),'NotCaptured','Choose a signal in the captured selection.');selectedSignalId=id;render();if(focus)signalButtons.get(id)?.focus({preventScroll:true}); }
    function render() {
      if(disposed)return;const began=performance.now(),focused=doc.activeElement?.dataset?.selectSignal;revision++;
      const signals=visibleSignals(),current=atCursor(selectedSignalId);root.setAttribute('aria-busy',String(pending>0));
      root.dataset.state=stale?'stale':finding?'error':pending?'loading':!records.length?'empty':view.kind==='recording'?'historical':'native';
      status.setAttribute('role',finding?'alert':'status');
      status.textContent=stale?'Source changed · reconnect to inspect a new capture':finding?finding.message:pending?'Loading… previous verified data retained':!records.length?'No captured events in this range':records.length+' events'+(page?.hasMore?' · more available':'')+' · '+(view.kind==='recording'?'saved recording':'simulation capture');status.title=finding?finding.code+': '+finding.message:status.textContent;cancelButton.hidden=!pending;nextButton.hidden=Boolean(pending);
      startField.input.value=from;endField.input.value=to;cursorSelect.value=activeCursor;radixSelect.value=radix;enumCheck.checked=enumEnabled;nextButton.disabled=!page?.hasMore||stale||pending>0;
      for(const n of [panLeft,panRight,zoomIn,zoomOut,fit,apply,searchButton,signalSelect])n.disabled=stale;
      for(const [id,n]of groupButtons){n.hidden=!signalIds.some(signalId=>signalMap.get(signalId).instanceId===id);n.setAttribute('aria-expanded',String(!collapsed.has(id)));n.textContent=(collapsed.has(id)?'▸ ':'▾ ')+instanceMap.get(id).path;}
      for(const n of signalSelect.options){n.selected=signalIds.includes(n.value);n.hidden=Boolean(searchText&&!n.textContent.toLowerCase().includes(searchText));}
      cursorText.replaceChildren();exactCursors.replaceChildren();
      for(const name of ['A','B']) { const r=cursors[name],full=r?coordinate(r):'No selected observation',offset=r?P.subtract(from,r.sample.time):null,n=el('span',name+' '+(r?(offset.startsWith('-')?offset:'+'+offset)+' fs · #'+r.sample.ordinal+(r.role==='CarriedIn'?' · carry-in':''):'—'));n.title=name+' '+full;n.setAttribute('aria-label',name+' '+full);cursorText.append(n);exactCursors.append(el('div',name+' '+full)); }
      const difference=cursors.A&&cursors.B?P.subtract(cursors.A.sample.time,cursors.B.sample.time)+' fs':'—';cursorText.append(el('strong','B − A = '+difference));exactCursors.append(el('strong','B − A = '+difference));
      rows.replaceChildren();signalButtons.clear();
      for(const signal of signals) {
        const row=el('div',undefined,'signal'),record=atCursor(signal.signalId),label=button(signalPath(signal),()=>chooseSignal(signal.signalId,true));
        label.replaceChildren(el('span',signalLabel(signal),'signal-name'),el('span',instanceMap.get(signal.instanceId)?.path||signal.instanceId,'signal-path'));
        label.dataset.selectSignal=signal.signalId;label.setAttribute('aria-pressed',String(signal.signalId===selectedSignalId));label.title=signalPath(signal);row.dataset.selected=String(signal.signalId===selectedSignalId);
        const value=el('span',display(record),'raw');value.dataset.state=record?.sample.value.bits.includes('X')?'X':record?.sample.value.bits.includes('Z')?'Z':'binary';
        value.title=signal.width+' '+(signal.signed?'signed':'unsigned')+' '+signal.valueDomain+(record?' · '+coordinate(record):' · NotCaptured');
        label.setAttribute('aria-label',signalPath(signal)+' · '+value.title+' · value '+display(record));row.append(label,value);rows.append(row);signalButtons.set(signal.signalId,label);
        listen(label,'keydown',event=>{if(event.altKey||event.ctrlKey||event.metaKey||!['ArrowUp','ArrowDown','Home','End'].includes(event.key))return;event.preventDefault();const at=signals.indexOf(signal),i=event.key==='Home'?0:event.key==='End'?signals.length-1:Math.max(0,Math.min(signals.length-1,at+(event.key==='ArrowUp'?-1:1)));perform(()=>chooseSignal(signals[i].signalId,true));});
      }
      if(focused)signalButtons.get(focused)?.focus({preventScroll:true});
      selectionTitle.textContent=signalMap.has(selectedSignalId)?signalPath(signalMap.get(selectedSignalId)):'No selected signal';
      const selected=signalMap.get(selectedSignalId);selectionValue.textContent=selected?selected.width+' '+(selected.signed?'signed':'unsigned')+' '+selected.valueDomain+' · '+display(current)+(current?' · raw '+current.sample.value.bits:''):'';
      sourceButton.disabled=sourceQuick.disabled=stale||pending>0||(view.kind!=='native'&&!wide)||!current;
      sourceButton.title=sourceQuick.title=wide?'Open the matching recorded source':view.kind==='recording'?'Historical recording cannot authorize current source':!current?'No captured event for this signal':'Verify and open the exact current source occurrence';
      navigationStatus.textContent=(sourceStatus==='Historical'?(wide?'Saved recording':'Saved recording · current-source navigation unavailable'):'Source: '+sourceStatus)+(navigation?' · '+navigation.instancePath+(navigation.nativePosition?' · native frame '+navigation.nativePosition.frameOrdinal+' / sample '+navigation.nativePosition.sampleOrdinal:'')+' · '+navigation.origin+' · '+navigation.source.path+' '+navigation.actualStart+':'+navigation.actualLength:'');
      choice.replaceChildren(...records.filter(r=>r.role==='InWindow').map(r=>{const n=el('option',coordinate(r)+' · '+display(r));n.value=r.sample.ordinal;n.selected=cursors[activeCursor]?.sample.ordinal===r.sample.ordinal;return n;}));
      loss.hidden=!(page?.hasMore||page&&!page.selectionComplete);loss.textContent=page?.hasMore?'More events · hatched areas are not constant values':'Incomplete capture · missing data is not a constant value';
      scopeText.textContent='Search scope '+scope.from+'…'+scope.to+' fs. One bounded page per query; carry-in values are distinct from in-window events.';
      rawDetails.textContent=cursors[activeCursor]?JSON.stringify({projection:cursors[activeCursor].sample,nativePosition:cursors[activeCursor].nativePosition||null,enumLabel:cursors[activeCursor].enumLabel,canonicalCellId:cursors[activeCursor].canonicalCellId,role:cursors[activeCursor].role},null,2):'No captured event selected.';
      draw(signals);paintMilliseconds=Math.ceil((performance.now()-began)*1000)/1000;options.onObserved?.(state());
    }
    async function load(change={},newScope=true) {
      need(!disposed&&!stale,'ClosedView','The view is closed or stale.');need(loadTickets.size<8,'PendingLimit','At most eight window requests may be pending.');
      const next={from:change.from??from,to:change.to??to,signalIds:change.signalIds??signalIds,phase:Object.hasOwn(change,'phase')?change.phase:phase,cursor:change.cursor??null};
      const slice=Object.hasOwn(change,'slice')?change.slice:(next.signalIds.length===1&&next.signalIds[0]===signalIds[0]?bitSlice:null);
      const a=P.time(next.from),b=P.time(next.to);need(a<=b&&a>=P.time(view.coverage.from)&&b<=P.time(view.coverage.to),'NotCaptured','Window is outside captured coverage.');
      need(next.signalIds.length>=1&&next.signalIds.length<=32&&new Set(next.signalIds).size===next.signalIds.length&&next.signalIds.every(id=>signalMap.has(id)),'SignalLimit','Select 1…32 distinct captured signals.');
      const ticket=++epoch,began=performance.now();loadTickets.add(ticket);pending=1;finding=null;render();let result;
      try { result=await options.request('window',{...next,...slice,limit:96,carryIn:true}); }
      catch(error) { if(disposed||stale||ticket!==epoch)return false;throw error; }
      finally { loadTickets.delete(ticket);pending=loadTickets.has(epoch)?1:0; }
      if(disposed||stale||ticket!==epoch)return false;queries++;queryMilliseconds=Math.ceil((performance.now()-began)*1000)/1000;
      page=result.window;records=copy(page.records);positions=new Map((result.positions||[]).map(p=>[p.ordinal,p]));
      if(JSON.stringify(slice)!==JSON.stringify(bitSlice))cursors={A:null,B:null};
      bitSlice=slice;
      from=next.from;to=next.to;signalIds=[...next.signalIds];phase=next.phase;if(newScope)scope={from,to};
      if(!signalIds.includes(selectedSignalId))selectedSignalId=signalIds[0];
      for(const name of ['A','B'])if(!cursors[name]&&records.length)cursors[name]=exactRecord(records.find(r=>r.role==='InWindow')||records[0]);
      render();return true;
    }
    function select(ordinal,name=activeCursor) { need(!disposed&&!stale,'ClosedView','The view is closed or stale.');need(name==='A'||name==='B','InvalidCursor','Select cursor A or B.');const record=records.find(r=>r.sample.ordinal===ordinal)||Object.values(cursors).find(r=>r?.sample.ordinal===ordinal);need(record,'NotCaptured','Event is outside the retained page/cursors.');cursors={...cursors,[name]:exactRecord(record)};selectedSignalId=record.sample.signalId;activeCursor=name;finding=null;render(); }
    async function move(kind,direction) {
      need(direction===-1||direction===1,'Direction','Direction must be -1 or 1.');const a=P.time(from),b=P.time(to),old=b-a+1n,low=P.time(view.coverage.from),high=P.time(view.coverage.to);
      let span=kind==='pan'?old:direction===1?(old/2n||1n):old*2n;span=span>high-low+1n?high-low+1n:span;const selected=cursors[activeCursor];
      let start=kind==='pan'?a+BigInt(direction)*(old/2n||1n):(selected?P.time(selected.sample.time):a+(b-a)/2n)-span/2n;start=start<low?low:start;start=start+span-1n>high?high-span+1n:start;
      return load({from:start.toString(),to:(start+span-1n).toString(),cursor:null});
    }
    async function search() {
      const time=timeField.input.value;P.time(time);need(P.time(time)>=P.time(scope.from)&&P.time(time)<=P.time(scope.to),'SearchScope','Exact search is restricted to the declared window.');
      const delta=deltaField.input.value;need(delta===''||/^(0|[1-9][0-9]*)$/.test(delta)&&Number.isSafeInteger(Number(delta)),'Delta','Use an exact nonnegative delta.');
      const namedPhase=phaseSelect.value||null;await load({from:time,to:time,phase:namedPhase,cursor:null},false);
      const found=records.find(r=>r.role==='InWindow'&&(delta===''||r.sample.delta===Number(delta))&&(!namedPhase||r.sample.phase===namedPhase));
      if(found)select(found.sample.ordinal);else{finding={code:page.hasMore?'PartialSearch':'NotCaptured',message:page.hasMore?'No matching occurrence on this page; more bounded rows exist.':'No matching captured occurrence in this window.'};render();}
    }
    async function navigate(kind,record,caseId) {
      need(!disposed&&!stale&&!pending,'StaleSource','Source selection is stale, loading or closed.');const ticket=epoch;
      try { const result=await options.onIntent({schema:'chdl.services.m25.source-intent.v1',kind,viewId:view.viewId,resourceId:view.resourceId,contextId:view.contextId,record:exactRecord(record),caseId:caseId||null});if(disposed||stale||ticket!==epoch)return false;navigation=copy(result.lastNavigation);sourceStatus=result.sourceStatus;finding=null;render();return result; }
      catch(error) { if(disposed||stale||ticket!==epoch)return false;navigation=null;sourceStatus=error.navigation?.sourceStatus||(error.outcome==='Stale'?'Stale':'Unavailable');throw error; }
    }
    function requestSource(id) { const record=atCursor(id);need(record,'NotCaptured','No captured source occurrence at this selection.');return navigate('source',record,null); }
    function applyBits() {
      const offset=sliceStart.input.value,count=sliceCount.input.value;
      need(wide&&/^\d{1,5}$/.test(offset)&&/^\d{1,3}$/.test(count)&&Number(count)>0&&Number(count)<=256&&
        Number(offset)+Number(count)<=signalMap.get(selectedSignalId).width,'SliceRange','Enter a range of up to 256 bits within the selected signal.');
      return load({signalIds:[selectedSignalId],slice:{bitOffset:Number(offset),bitCount:Number(count)},cursor:null});
    }
    function setTheme(value) { need(!disposed,'ClosedView','The view is closed.');need(['dark','light','high-contrast','high-contrast-light'].includes(value),'InvalidTheme','Choose a supported host theme.');theme=value;root.dataset.theme=value;render(); }
    listen(form,'submit',event=>{event.preventDefault();perform(()=>load({from:startField.input.value,to:endField.input.value,signalIds:[...signalSelect.selectedOptions].map(n=>n.value),phase:null,cursor:null}));});
    if(wide)listen(sliceForm,'submit',event=>{event.preventDefault();perform(applyBits);});
    listen(searchForm,'submit',event=>{event.preventDefault();perform(search);});listen(choice,'change',()=>perform(()=>select(choice.value)));
    listen(cursorSelect,'change',()=>perform(()=>{activeCursor=cursorSelect.value;render();}));listen(radixSelect,'change',()=>perform(()=>{radix=radixSelect.value;render();}));listen(enumCheck,'change',()=>perform(()=>{enumEnabled=enumCheck.checked;render();}));
    listen(signalField.input,'input',()=>perform(()=>{searchText=signalField.input.value.toLowerCase().slice(0,128);render();}));listen(signalSelect,'change',()=>perform(()=>load({signalIds:[...signalSelect.selectedOptions].map(n=>n.value),cursor:null})));
    listen(canvas,'keydown',event=>{
      if(event.altKey||event.ctrlKey||event.metaKey)return;
      if(!['a','A','b','B','ArrowUp','ArrowDown','ArrowLeft','ArrowRight','Home','End'].includes(event.key))return;event.preventDefault();
      perform(()=>{need(!stale&&!disposed,'ClosedView','The view is closed or stale.');if(/^[ab]$/i.test(event.key)){activeCursor=event.key.toUpperCase();render();return;}
        const signals=visibleSignals();if(event.key==='ArrowUp'||event.key==='ArrowDown'){need(signals.length,'NotCaptured','No visible signal.');const at=signals.findIndex(s=>s.signalId===selectedSignalId),i=Math.max(0,Math.min(signals.length-1,at+(event.key==='ArrowUp'?-1:1)));chooseSignal(signals[i].signalId);return;}
        const list=records.filter(r=>r.role==='InWindow'&&r.sample.signalId===selectedSignalId);need(list.length,'NotCaptured','No retained in-window event for this signal.');const at=list.findIndex(r=>r.sample.ordinal===cursors[activeCursor]?.sample.ordinal),i=event.key==='Home'?0:event.key==='End'?list.length-1:Math.max(0,Math.min(list.length-1,at+(event.key==='ArrowRight'?1:-1)));select(list[i].sample.ordinal);
      });
    });
    listen(canvas,'click',event=>perform(()=>{
      need(!stale&&!disposed,'ClosedView','The view is closed or stale.');const rect=canvas.getBoundingClientRect(),width=plotWidth(),pixel=Math.max(0,Math.min(width-1,Math.floor((event.clientX-rect.left)*width/rect.width)));
      const signal=visibleSignals()[Math.floor((event.clientY-rect.top-RULER)/ROW)];if(signal)chooseSignal(signal.signalId);
      canvas.focus({preventScroll:true});
      const candidates=records.filter(r=>r.sample.signalId===selectedSignalId&&P.time(r.sample.time)<=P.time(to));
      const position=r=>P.time(r.sample.time)<P.time(from)?0:bucket(r.sample.time,from,to,width);
      need(pixel<=loadedTail(width),'NotCaptured','This area has not been loaded. Open the next captured page.');
      const before=candidates.filter(r=>position(r)<=pixel),target=before.length?Math.max(...before.map(position)):-1;
      const found=candidates.filter(r=>position(r)===target);
      if(found.length===1)select(found[0].sample.ordinal);else if(found.length>1){details.open=true;eventSection.open=true;choice.replaceChildren(...found.map(r=>{const n=el('option',coordinate(r));n.value=r.sample.ordinal;return n;}));choice.selectedIndex=-1;choice.focus();}
    }));
    listen(details,'toggle',()=>{inspectorToggle.setAttribute('aria-expanded',String(details.open));if(!details.open&&details.contains(doc.activeElement))inspectorToggle.focus();if(!disposed)options.onObserved?.(state());});
    listen(root,'keydown',event=>{if(event.key==='Escape'){if(optionsMenu.open){optionsMenu.open=false;optionsSummary.focus();event.preventDefault();}else if(details.open){details.open=false;inspectorToggle.focus();event.preventDefault();}}});
    listen(doc,'click',event=>{if(optionsMenu.open&&!optionsMenu.contains(event.target))optionsMenu.open=false;});
    async function act(action) {
      need(!disposed,'ClosedView','The view is closed.');const dispatch=(node,type)=>node.dispatchEvent(new win.Event(type,{bubbles:true,cancelable:true}));
      switch(action.kind) {
        case'window':startField.input.value=action.from;endField.input.value=action.to;if(action.signalIds)for(const n of signalSelect.options)n.selected=action.signalIds.includes(n.value);dispatch(form,'submit');break;
        case'slice':need(wide,'SliceRange','Select a wide recording.');sliceStart.input.value=String(action.offset);sliceCount.input.value=String(action.count);dispatch(sliceForm,'submit');break;
        case'select':if(action.cursor){cursorSelect.value=action.cursor;dispatch(cursorSelect,'change');}need([...choice.options].some(n=>n.value===action.ordinal),'NotCaptured','Select an event in the current exact chooser.');choice.value=action.ordinal;dispatch(choice,'change');break;
        case'activeCursor':need(['A','B'].includes(action.cursor),'InvalidCursor','Select A or B.');cursorSelect.value=action.cursor;dispatch(cursorSelect,'change');break;
        case'radix':need(['binary','hex','decimal'].includes(action.radix),'Radix','Unsupported radix.');radixSelect.value=action.radix;dispatch(radixSelect,'change');break;
        case'enum':enumCheck.checked=Boolean(action.enabled);dispatch(enumCheck,'change');break;
        case'group':need(groupButtons.has(action.instanceId),'Instance','Unknown instance.');if(collapsed.has(action.instanceId)!==action.collapsed)groupButtons.get(action.instanceId).click();break;
        case'signalSearch':signalField.input.value=action.text;dispatch(signalField.input,'input');break;
        case'eventSearch':timeField.input.value=action.time;deltaField.input.value=action.delta===undefined?'':String(action.delta);phaseSelect.value=action.phase||'';dispatch(searchForm,'submit');break;
        case'pan':(action.direction===-1?panLeft:panRight).click();break;
        case'zoom':(action.direction===1?zoomIn:zoomOut).click();break;
        case'fit':fit.click();break;
        case'nextPage':need(page?.hasMore,'NoContinuation','No next bounded page.');nextButton.click();break;
        case'cancel':cancelButton.click();break;
        case'signal':perform(()=>chooseSignal(action.signalId));break;
        case'details':perform(()=>{details.open=action.open;});break;
        case'theme':perform(()=>setTheme(action.theme));break;
        case'source':chooseSignal(action.signalId);details.open=true;perform(()=>requestSource(action.signalId));break;
        case'expectation':need(expectationButtons.has(action.caseId),'ForeignAssertion','This case is not owned by the capture.');expectationButtons.get(action.caseId).click();break;
        default:need(false,'Action','Unsupported waveform action.');
      }
      await lastAction;return state();
    }
    if(win.ResizeObserver) { observer=new win.ResizeObserver(()=>{if(disposed||resizeFrame)return;resizeFrame=win.requestAnimationFrame(()=>{resizeFrame=0;if(!disposed)render();});});observer.observe(plot); }
    theme=options.theme||'dark';need(['dark','light','high-contrast','high-contrast-light'].includes(theme),'InvalidTheme','Choose a supported host theme.');root.dataset.theme=theme;
    const ready=perform(()=>load());
    return Object.freeze({ready,act,setTheme,inspect:()=>copy(state()),invalidate(){if(disposed||view.kind!=='native')return;clearAuthority();render();},dispose(){if(disposed)return;disposed=true;epoch++;pending=0;abort.abort();observer?.disconnect();if(resizeFrame)win.cancelAnimationFrame(resizeFrame);records=[];page=null;positions.clear();cursors={A:null,B:null};navigation=null;signalButtons.clear();expectationButtons.clear();root.replaceChildren(el('p','View closed.'));},get isDisposed(){return disposed;}});
  }
  return Object.freeze({mount,bucket,ticks});
});
