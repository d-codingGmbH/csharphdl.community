/* Explicit host-neutral entry point. Adapters supply validated local bytes and transport. */
(function(){'use strict';let active=null,generation=0;
  async function open(config){const current=++generation;active?.dispose();active=null;const root=config.root||document.getElementById('waveform');root.textContent='Checking explicit local trace…';
    try{const P=globalThis.WaveformProbe,codec=P.createCodec(config.schemas),files=Object.create(null),entries=Object.entries(config.files);if(entries.length>12)throw new P.Finding('CountLimit','At most12 input files are admitted.');let total=0;for(const [name,data] of entries){total+=data?.length||0;if(total>131072)throw new P.Finding('ByteLimit','Input exceeds128KiB.');if(data instanceof Uint8Array)files[name]=data;else {if(!Array.isArray(data)||data.length>131072||!data.every(v=>Number.isInteger(v)&&v>=0&&v<=255))throw new P.Finding('InvalidBytes','Expected bounded byte arrays.');files[name]=Uint8Array.from(data);}}
      const input=await codec.decode(files);if(current!==generation)throw new P.Finding('ClosedView','This open request was replaced.');active=ChdlRenderer.mount(root,{...config,codec,input});await active.ready;if(current!==generation)return null;return active;
    }catch(e){if(current===generation){root.replaceChildren();const p=document.createElement('p');p.setAttribute('role','alert');p.textContent=(e.code||'RendererFailure')+': '+e.message;root.append(p);}throw e;}}
  globalThis.ChdlWaveform=Object.freeze({open,close(){generation++;active?.dispose();active=null;},get current(){return active;}});
})();
