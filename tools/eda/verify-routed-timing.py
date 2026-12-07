#!/usr/bin/env python3
"""Explicit offline native witness for the passive routed timing C# adapter.

Fresh own fixtures, exact prepared closures, owned bounded processes; no USB or
programmer. The independent raw graph oracle does not consume model bounds.
"""
import argparse
import copy
from decimal import Decimal
from functools import lru_cache
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tarfile
import tempfile

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('chdl_sta_verify', ROOT/'tools/eda/verify-opensta.py')
sta_verify = importlib.util.module_from_spec(spec); spec.loader.exec_module(sta_verify)
from migration.process import execute, ProcessFailure
FIX = ROOT/'specs/eda/routed-timing'
LIMITS = dict(maxToolMilliseconds=60000, maxTerminateMilliseconds=5000, maxToolStdoutBytes=4194304, maxToolStderrBytes=1048576)
ARCHIVE_SHA = 'bb0be778d91691bec8406bd7c090db3ebbdbc05d09e52cf8f01a7f560808e1d9'
DB_SHA = 'adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1'

def sha(p):
    h = hashlib.sha256()
    with p.open('rb') as f:
        for b in iter(lambda:f.read(1048576), b''): h.update(b)
    return h.hexdigest()

def text_hash(t): return hashlib.sha256(t.encode()).hexdigest()
def canonical(v): return json.dumps(v, sort_keys=True, separators=(',', ':'), ensure_ascii=False)
def identity(v): return text_hash(canonical(v))

def verify_suite(archive, suite):
    if archive.stat().st_size != 525260512 or sha(archive) != ARCHIVE_SHA: raise ValueError('OSS archive identity differs')
    seen = set(); files = links = 0
    with tarfile.open(archive, 'r:gz') as tar:
        for m in tar:
            parts = Path(m.name).parts
            if parts[0] != 'oss-cad-suite' or '..' in parts: raise ValueError('archive path differs')
            if len(parts) == 1: continue
            relative = '/'.join(parts[1:]); p = suite/relative
            if relative in seen: raise ValueError('duplicate archive member')
            seen.add(relative)
            s = p.lstat()
            # macOS extraction created links with mode 0755; link permissions
            # are not target permissions. Verify that exact local link mode,
            # plus its archive-bound target and the target's own file mode.
            expected_mode = 0o755 if m.issym() else m.mode
            if stat.S_IMODE(s.st_mode) != expected_mode: raise ValueError('runtime mode differs: '+relative)
            if m.isfile():
                if not stat.S_ISREG(s.st_mode) or s.st_size != m.size: raise ValueError('runtime file differs')
                h = hashlib.sha256()
                f = tar.extractfile(m)
                for b in iter(lambda:f.read(1048576), b''): h.update(b)
                if sha(p) != h.hexdigest(): raise ValueError('runtime hash differs: '+relative)
                files += 1
            elif m.issym():
                if not p.is_symlink() or os.readlink(p) != m.linkname or not p.resolve().is_relative_to(suite.resolve()): raise ValueError('runtime symlink differs')
                links += 1
            elif not m.isdir() or not stat.S_ISDIR(s.st_mode): raise ValueError('unsupported runtime member')
    actual = {p.relative_to(suite).as_posix() for p in suite.rglob('*')}
    if seen != actual or files != 20015 or links != 403: raise ValueError('runtime members differ')
    return dict(archiveSha256=ARCHIVE_SHA, members=len(seen), files=files, symlinks=links, allMembersVerified=True)

def sexpr(text):
    tokens = re.findall(r'\(|\)|"(?:\\.|[^"\\])*"|(?:\\.|[^\s()])+', text)
    if len(tokens) > 200000: raise ValueError('oracle token limit')
    def read(i, depth=0):
        if depth > 32: raise ValueError('oracle depth limit')
        if tokens[i] != '(': raise ValueError('oracle list required')
        a = []; i += 1
        while tokens[i] != ')':
            if tokens[i] == '(': v, i = read(i, depth+1); a.append(v)
            else: a.append(re.sub(r'\\(.)', r'\1', tokens[i].strip('"'))); i += 1
        return a, i+1
    a, i = read(0)
    if i != len(tokens): raise ValueError('oracle trailing input')
    return a

def oracle(net, sdf_text, db, context):
    """Backward memoized min/max arrival, separately authored from the C# forward DP."""
    m = net['modules'][context['topModule']]; cells = m['cells']; names = sorted(cells)
    rename = {name:'c'+str(i) for i,name in enumerate(names)}
    ports = {name:'p'+str(i) for i,name in enumerate(sorted(m['ports']))}
    rows = db['SLOGICB']
    cq = [r for r in rows if r['type']=='IOPath' and r['from_pin']=='CLK' and r['to_pin'] in ['Q0','Q1']]
    checks = [r for r in rows if r['type']=='SetupHold' and r['pin'] in ['DI0','DI1']]
    seed = {}; constraints = {}; edges = []; cell_count = route_count = 0
    for name,c in cells.items():
        if c['type']=='TRELLIS_FF':
            seed[name+'/Q'] = (min(min(r[k]) for r in cq for k in ['rising','falling']), max(max(r[k]) for r in cq for k in ['rising','falling']))
            data='DI' if c['parameters']['SD'].strip()=='1' else 'M'
            selected=[r for r in rows if r['type']=='SetupHold' and r['pin'] in [data+'0',data+'1']]
            constraints[name+'/'+data] = (max(max(r['setup']) for r in selected), max(max(r['hold']) for r in selected))
    for p in context['ports']:
        if p['role']=='SyncDataInput':seed[p['name']]=(Decimal(p['minimumPs']),Decimal(p['maximumPs']))
    def both(a,b):
        v = [Decimal(s) for t in [a,b] for s in t[0].split(':')]; return min(v),max(v)
    for c in sexpr(sdf_text)[1:]:
        if not isinstance(c,list) or c[0]!='CELL': continue
        inst = next(x for x in c if isinstance(x,list) and x[0]=='INSTANCE'); name = inst[1] if len(inst)>1 else ''
        for delay in [x for x in c if isinstance(x,list) and x[0]=='DELAY']:
            for d in delay[1][1:]:
                lo,hi = both(d[3],d[4])
                if d[0]=='INTERCONNECT': edges.append((d[1],d[2],lo,hi)); route_count += 1
                elif cells[name]['type']!='TRELLIS_FF': edges.append((name+'/'+d[1],name+'/'+d[2],lo,hi)); cell_count += 1
                else: cell_count += 1
    for name,c in cells.items():
        if c['type']=='TRELLIS_IO':
            inp = c['parameters']['DIR']=='INPUT'; a,b = ('PAD','PADDI') if inp else ('PADDO','PAD')
            r, = [r for r in db['PIO:IOTYPE=LVCMOS33'] if r['type']=='IOPath' and r['from_pin']==a and r['to_pin']==b]
            edges.append((name+('/B' if inp else '/I'),name+('/O' if inp else '/B'), min(min(r[k]) for k in ['rising','falling']),max(max(r[k]) for k in ['rising','falling']))); cell_count += 1
    for name,p in m['ports'].items():
        ios = [n for n,c in cells.items() if c['type']=='TRELLIS_IO' and c['connections']['B']==p['bits']]
        io, = ios; edges.append((name,io+'/B',0,0) if p['direction']=='input' else (io+'/B',name,0,0))
    incoming = {}
    for a,b,lo,hi in edges: incoming.setdefault(b,[]).append((a,Decimal(lo),Decimal(hi)))
    work = 0
    @lru_cache(None)
    def arrival(pin):
        nonlocal work
        work += 1
        if work > 65536: raise ValueError('oracle graph budget')
        if pin in seed: return tuple(Decimal(v) for v in seed[pin])
        v = [(arrival(a),lo,hi) for a,lo,hi in incoming.get(pin,[])]
        v = [(t[0]+lo,t[1]+hi) for t,lo,hi in v if t is not None]
        return (min(a for a,b in v),max(b for a,b in v)) if v else None
    clock=context['clock']; result={}
    for pin,(setup,hold) in constraints.items():
        lo,hi=arrival(pin); name,p=pin.rsplit('/',1)
        result[rename[name]+'/'+p]=(Decimal(clock['periodPs'])-Decimal(clock['setupUncertaintyPs'])-setup-hi,lo-Decimal(clock['holdUncertaintyPs'])-hold)
    for p in context['ports']:
        if p['role']=='SyncDataOutput':
            lo,hi=arrival(p['name']);result[ports[p['name']]]=(Decimal(clock['periodPs'])-Decimal(clock['setupUncertaintyPs'])-Decimal(p['maximumPs'])-hi,lo+Decimal(p['minimumPs'])-Decimal(clock['holdUncertaintyPs']))
    return result, {'cell arcs':cell_count,'internal net arcs':route_count,'net arcs from primary inputs':sum(p['direction']=='input' for p in m['ports'].values()),'net arcs to primary outputs':1,'cell setup arcs':len(constraints),'cell hold arcs':len(constraints)}

def main():
    p=argparse.ArgumentParser();p.add_argument('--suite',type=Path,required=True);p.add_argument('--archive',type=Path,required=True);p.add_argument('--sta',type=Path,required=True);p.add_argument('--output',type=Path,required=True);args=p.parse_args()
    out=args.output.resolve()
    if not out.is_relative_to(ROOT/'artifacts') or out.exists(): raise SystemExit('new owned output under artifacts required')
    out.mkdir(parents=True); suite=args.suite.resolve(); candidate=args.sta.resolve(); commands=[]; cases=[]; controls=[]
    closure=verify_suite(args.archive.resolve(),suite); sta=sta_verify.candidate(candidate)
    dbpath=suite/'share/trellis/database/ECP5/timing/speed_6/cells.json'
    if sha(dbpath)!=DB_SHA: raise ValueError('selected database differs')
    dotnet=ROOT/'artifacts/toolchains/dotnet/dotnet'; probe=ROOT/'tests/CSharpHDL.Eda.TimingProbe/bin/Debug/net10.0/CSharpHDL.Eda.TimingProbe.dll'
    inputs={str(f.relative_to(ROOT)):sha(f) for f in [Path(__file__),*FIX.glob('*'),*sorted((ROOT/'src/CSharpHDL.Eda').glob('*.cs')),*sorted((ROOT/'tests/CSharpHDL.Eda.TimingProbe').glob('*.cs')),ROOT/'tests/CSharpHDL.Eda.TimingProbe/CSharpHDL.Eda.TimingProbe.csproj',ROOT/'tests/CSharpHDL.Eda.TimingProbe/packages.lock.json'] if f.is_file()}
    def run(label,argv,work,env=None):
        code=0;state='Completed'
        try: streams=execute([str(x) for x in argv],work,LIMITS,environment=env or {})
        except ProcessFailure as e:code=e.exit_code;state=e.status;streams=dict(stdout=e.stdout,stderr=e.stderr)
        for channel,raw in streams.items():
            data=raw.replace(str(work).encode(),b'<work>').replace(str(ROOT).encode(),b'<repo>');(out/(label+'-'+channel+'.txt')).write_bytes(data)
        commands.append(dict(label=label,argv=[str(x).replace(str(work),'<work>').replace(str(ROOT),'<repo>') for x in argv],exitCode=code,lifecycle=state))
        (out/'attempt.json').write_text(json.dumps(dict(complete=False,commands=commands,inputs=inputs),indent=2)+'\n')
        return code, (streams['stdout']+streams['stderr']).decode(errors='replace')
    with tempfile.TemporaryDirectory(prefix='chdl-routed-timing-native-') as temp:
        work=Path(temp)
        feed=work/'empty-feed';feed.mkdir()
        env=dict(DOTNET_ROOT=str(dotnet.parent),DOTNET_CLI_HOME=str(work),NUGET_PACKAGES=str(Path.home()/'.nuget/packages'),DOTNET_CLI_TELEMETRY_OPTOUT='1',DOTNET_NOLOGO='true',DOTNET_CLI_USE_MSBUILD_SERVER='0')
        project=ROOT/'tests/CSharpHDL.Eda.TimingProbe/CSharpHDL.Eda.TimingProbe.csproj'
        for label,argv in [('restore',[dotnet,'restore',project,'--source',feed,'--locked-mode']),('build',[dotnet,'build',project,'--no-restore','-p:UseSharedCompilation=false','-nodeReuse:false','-m:1','-warnaserror'])]:
            code,_=run(label,argv,work,env)
            if code:raise ValueError('offline probe build failed')
        assemblies={p.name:sha(p) for p in probe.parent.glob('*.dll')}
        for fixture in ['counter','lut-feedback','io-feedback']:
            w=work/fixture;w.mkdir();shutil.copyfile(FIX/(fixture+'.v'),w/'fixture.v');shutil.copyfile(FIX/'fixture.lpf',w/'fixture.lpf');(w/'root.sdc').write_text('create_clock -name root -period 40 [get_ports clk]\n')
            if fixture=='io-feedback':
                with (w/'fixture.lpf').open('a') as f:f.write('LOCATE COMP "din" SITE "J17";\nIOBUF PORT "din" IO_TYPE=LVCMOS33;\n')
            code,_=run(fixture+'-synth',[suite/'bin/yosys','-Q','-T','-p','read_verilog fixture.v; synth_ecp5 -top timing_fixture -json synth.json; check -assert'],w)
            if code:raise ValueError('native synthesis failed')
            code,_=run(fixture+'-route',[suite/'bin/nextpnr-ecp5','--45k','--package','CABGA381','--speed','6','--seed','1','--json','synth.json','--lpf','fixture.lpf','--sdc','root.sdc','--textcfg','routed.config','--write','routed.json','--sdf','routed.sdf'],w)
            if code:raise ValueError('native routing failed')
            for filename in ['routed.json','routed.sdf','routed.config','synth.json']:
                shutil.copyfile(w/filename,out/(fixture+'-'+filename))
            raw=(w/'routed.json').read_text();sdf=(w/'routed.sdf').read_text();database=dbpath.read_text();net=json.loads(raw);db=json.loads(database);top,=net['modules']
            for label,period,su,hu,sync in [('conditional',40000,600,505,False),('uniform-600',40000,600,600,False),('short-period',1000,600,600,False),('large-hold',40000,3000,3000,False),('external-output',40000,600,505,True)]:
                h=identity({'fixture':fixture,'label':label})
                context=dict(sourceHash=sha(w/'fixture.v'),modelHash=h,goalHash=h,constraintsHash=h,toolProfileHash=ARCHIVE_SHA,databaseHash=DB_SHA,stageHash=text_hash(raw),adapterHash=inputs['src/CSharpHDL.Eda/Ecp5RoutedTiming.cs'],boardBindingHash=h,topModule=top,target=dict(device='LFE5U-45F',package='CABGA381',speedGrade='6'),clock=dict(id='root',port='clk',periodPs=str(period),setupUncertaintyPs=str(su),holdUncertaintyPs=str(hu),assumptionsHash=h),ports=[dict(name='clk',direction='input',role='RootClock',requirementId='root',minimumPs=None,maximumPs=None,rationaleHash=None),dict(name='led',direction='output',role='SyncDataOutput' if sync else 'AsyncObservation',requirementId='external-output' if sync else 'unqualified-observation',minimumPs='0' if sync else None,maximumPs='1000' if sync else None,rationaleHash=None if sync else h)])
                if fixture=='io-feedback':context['ports'].append(dict(name='din',direction='input',role='SyncDataInput',requirementId='external-input',minimumPs='1000',maximumPs='2000',rationaleHash=None))
                inp=dict(version='chdl.eda.ecp5-timing-input.v1',context=context,netlistJson=raw,sdf=sdf,cellDatabaseJson=database)
                expected=dict(contextHash=identity(dict(version=inp['version'],profile='ecp5-45f-bg381-speed6-routed-v1',context=context)),netlistHash=text_hash(raw),sdfHash=text_hash(sdf),databaseHash=DB_SHA)
                (w/'input.json').write_text(json.dumps(inp));(w/'expected.json').write_text(json.dumps(expected));name=fixture+'-'+label
                code,output=run(name+'-model',[dotnet,probe,w/'input.json',w/'expected.json',w/'model.json'],w)
                if code:raise ValueError(name+' model rejected: '+output)
                model=json.loads((w/'model.json').read_text()); own,counts=oracle(net,sdf,db,context)
                observed={b['endpoint']:(Decimal(b['setupSlackPs']),Decimal(b['holdSlackPs'])) for b in model['bounds']}
                if observed!=own:raise ValueError('C# versus independent raw graph mismatch')
                for f in model['files']:(w/f['name']).write_text(f['content'])
                script='read_liberty mapped.lib\nread_verilog mapped.v\nlink_design top\nread_sdf mapped.sdf\nread_sdc mapped.sdc\nputs "COVERAGE [check_setup -verbose]"\nreport_annotated_delay -cell -net -from_in_ports -to_out_ports -constant_arcs -report_unannotated\nreport_annotated_check -setup -hold -report_unannotated\n'
                for endpoint in own:
                    selector='[get_pins '+endpoint+']' if '/' in endpoint else '[get_ports '+endpoint+']'
                    for mode,kind in [('max','setup'),('min','hold')]:
                        script+='set p [find_timing_paths -to '+selector+' -path_delay '+mode+' -group_path_count 1]\nif {[llength $p]!=1} {error "endpoint missing"}\nputs "BOUND '+endpoint+' '+kind+' [get_property [lindex $p 0] slack]"\n'
                script+='puts "DONE"\n';(w/'run.tcl').write_text(script)
                code,output=run(name+'-sta',[candidate/'prefix/bin/sta','-no_init','-no_splash','-exit','run.tcl'],w,{'TCL_LIBRARY':str(candidate/'prefix/lib/tcl8.6')})
                metrics={}
                for ep,kind,val in re.findall(r'^BOUND (\S+) (setup|hold) ([-+0-9.eE]+)$',output,re.M):metrics[(ep,kind)]=Decimal(val)
                tables=re.findall(r'^\s*(cell arcs|internal net arcs|net arcs from primary inputs|net arcs to primary outputs|cell setup arcs|cell hold arcs)\s+(\d+)\s+(\d+)\s+(\d+)\s*$',output,re.M)
                annotation=len(tables)==6 and all(int(total)==counts[k] and int(total)==int(annotated) and int(missing)==0 for k,total,annotated,missing in tables)
                comparison=len(metrics)==2*len(own) and all(abs(metrics.get((ep,k),Decimal('Infinity'))-v)<Decimal('0.01') for ep,pair in own.items() for k,v in zip(['setup','hold'],pair))
                passed=code==0 and 'DONE' in output and annotation and comparison and not model['qualified'] and not model['startAllowed']
                if not passed:raise ValueError(name+' native comparison/annotation failed')
                cases.append(dict(name=name,passed=passed,contextHash=expected['contextHash'],rawHashes={k:v for k,v in expected.items() if k!='contextHash'},modelIntegrity=model['recordIntegrity']['payloadHash'],fileHashes={f['name']:f['sha256'] for f in model['files']},bounds={ep:list(map(str,pair)) for ep,pair in own.items()},nativeBounds={ep:{k:str(metrics[(ep,k)]) for k in ['setup','hold']} for ep in own},annotationTable=tables,completeNativeCoverage='COVERAGE 1' in output,physicalQualified=False,startAllowed=False))
                print(json.dumps(dict(name=name,passed=passed,bounds=cases[-1]['bounds'])),flush=True)
            # Corrupt real native inputs, retaining independent context for stale
            # cases and deliberately updating byte receipts for semantic faults.
            for fault in ['clock','check','route','selector','io','io-db','register-db','mode','target','unclassified','stale']:
                bad=copy.deepcopy(inp);badnet=json.loads(raw);baddb=json.loads(database)
                first_ff=next(c for c in badnet['modules'][top]['cells'].values() if c['type']=='TRELLIS_FF')
                if fault=='clock':bad['context']['clock']['port']='absent'
                elif fault=='check':bad['sdf']=re.sub(r'\(SETUPHOLD \(negedge \w+\) \(posedge CLK\) \([^)]*\) \([^)]*\)\)', '', sdf, count=1)
                elif fault=='route':bad['sdf']=re.sub(r'\(INTERCONNECT [^()]+\([^)]*\) \([^)]*\)\)', '', sdf, count=1)
                elif fault=='selector':bad['sdf']=re.sub(r'(INTERCONNECT )\S+', r'\1absent/Q', sdf, count=1)
                elif fault=='io':next(c for c in badnet['modules'][top]['cells'].values() if c['type']=='TRELLIS_IO')['attributes']['IO_TYPE']='LVCMOS18'
                elif fault=='io-db':del baddb['PIO:IOTYPE=LVCMOS33']
                elif fault=='register-db':baddb['SLOGICB']=[r for r in baddb['SLOGICB'] if not (r['type']=='IOPath' and r['to_pin']=='Q1')]
                elif fault=='mode':first_ff['parameters']['CEMUX']='CE'
                elif fault=='target':bad['context']['target']['speedGrade']='8'
                elif fault=='unclassified':bad['context']['ports'][1]['role']='Unknown'
                else:bad['context']['clock']['setupUncertaintyPs']='601'
                bad['netlistJson']=json.dumps(badnet);bad['cellDatabaseJson']=json.dumps(baddb)
                bad['context']['databaseHash']=text_hash(bad['cellDatabaseJson'])
                retained=dict(contextHash=identity(dict(version=bad['version'],profile='ecp5-45f-bg381-speed6-routed-v1',context=bad['context'])),netlistHash=text_hash(bad['netlistJson']),sdfHash=text_hash(bad['sdf']),databaseHash=text_hash(bad['cellDatabaseJson'])) if fault!='stale' else expected
                (w/'bad.json').write_text(json.dumps(bad));(w/'retained.json').write_text(json.dumps(retained));target=w/'rejected-model.json'
                if target.exists():target.unlink()
                before=len(commands)
                code,output=run(fixture+'-reject-'+fault,[dotnet,probe,w/'bad.json',w/'retained.json',target],w)
                passed=code==42 and output.startswith('REJECT ') and not target.exists() and len(commands)==before+1
                controls.append(dict(name=fixture+'-'+fault,passed=passed,exitCode=code,diagnostic=output.strip(),timingToolLaunches=0))
                if not passed:raise ValueError('real corrupted input did not reject: '+fault)
            # Downstream artifact corruption must fail annotation admission even
            # if native exit and remaining timing paths look successful.
            original=(w/'mapped.sdf').read_text();partial=re.sub(r'\(IOPATH [^()]+\([^)]*\) \([^)]*\)\)', '', original, count=1)
            if partial==original:raise ValueError('partial annotation mutation did not apply')
            (w/'mapped.sdf').write_text(partial)
            code,output=run(fixture+'-partial-annotation',[candidate/'prefix/bin/sta','-no_init','-no_splash','-exit','run.tcl'],w,{'TCL_LIBRARY':str(candidate/'prefix/lib/tcl8.6')})
            rows=re.findall(r'^\s*(cell arcs|internal net arcs|net arcs from primary inputs|net arcs to primary outputs|cell setup arcs|cell hold arcs)\s+(\d+)\s+(\d+)\s+(\d+)\s*$',output,re.M)
            rejected=code==0 and len(rows)==6 and any(int(missing)>0 for _,_,_,missing in rows)
            controls.append(dict(name=fixture+'-partial-annotation',passed=rejected,exitCode=code,annotationTable=rows,analysisAccepted=False))
            if not rejected:raise ValueError('partial annotation was not detected')
    report=dict(schema='chdl-ecp5-routed-timing-native-witness-v1',ticket='routed timing',passed=all(c['passed'] for c in cases+controls) and len(cases)==15 and len(controls)==36,cases=cases,controls=controls,commands=commands,limits=LIMITS,inputs=inputs,assemblies=assemblies,sdkExecutableSha256=sha(dotnet),ossClosure=closure,staClosureSha256=sta['closureSha256'],databaseSha256=DB_SHA,hardwareAccess=False,temporaryWorkspaceRemoved=True,qualified=False,startAllowed=False)
    if any(sha(ROOT/p)!=h for p,h in inputs.items()):raise ValueError('witness inputs changed during execution')
    (out/'report.json').write_text(json.dumps(report,indent=2)+'\n')
    (out/'attempt.json').unlink()
    return 0 if report['passed'] else 1

if __name__=='__main__':raise SystemExit(main())
