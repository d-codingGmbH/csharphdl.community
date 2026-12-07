#!/usr/bin/env python3
"""Bounded real OpenSTA semantics and coverage-failure qualification.

Only synthetic independently authored inputs; no ECP5 authority or hardware.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import platform
import re
import shutil
import stat
import sys
import tempfile
import time

sys.dont_write_bytecode=True
ROOT=Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location('chdl_prepare_sta',ROOT/'tools/eda/prepare-opensta.py')
prepare=importlib.util.module_from_spec(spec);spec.loader.exec_module(prepare)
from migration.process import execute,ProcessFailure
FIXTURES=ROOT/'specs/eda/sta/fixtures'
LIMITS=dict(maxToolMilliseconds=15000,maxTerminateMilliseconds=5000,maxToolStdoutBytes=1048576,maxToolStderrBytes=1048576)

def candidate(path):
    if path.is_symlink() or not path.resolve().is_relative_to(ROOT/'artifacts'):
        raise ValueError('candidate must be an owned local artifact directory')
    report=json.loads((path/'preparation.json').read_text())
    if report.get('complete') is not True:raise ValueError('candidate preparation incomplete')
    for p,h in prepare.SOURCE_INPUTS.items():
        if report.get('inputs',{}).get(p)!=h:raise ValueError('candidate preparation inputs differ')
    if prepare.sha(path/'closure.json')!=report['closureSha256']:raise ValueError('closure manifest differs')
    expected=json.loads((path/'closure.json').read_text());actual=prepare.manifest(path/'prefix')
    if actual!=expected:raise ValueError('runtime closure differs')
    if prepare.sha(path/'prefix/bin/sta')!=report['runtimeExecutableSha256']:raise ValueError('runtime executable differs')
    return report

def main():
    parser=argparse.ArgumentParser();parser.add_argument('--candidate',type=Path,required=True);parser.add_argument('--output',type=Path,required=True);args=parser.parse_args()
    selected=args.candidate.absolute();out=args.output.resolve()
    if platform.system()!='Darwin' or platform.machine()!='arm64':raise SystemExit('macOS arm64 required')
    if not out.is_relative_to(ROOT/'artifacts') or out.exists():raise SystemExit('new owned output under artifacts required')
    prepared=candidate(selected);prefix=selected/'prefix';out.mkdir(parents=True);results=[]
    pins=json.loads(prepare.PIN_FILE.read_text());source_revision=next(a['version'] for a in pins['archives'] if a['name']=='opensta')
    oracle=json.loads((FIXTURES/'expectations.json').read_text());base={n:r['expected'] for n,r in oracle['main'].items()}
    source_inputs={str(p.relative_to(ROOT)):prepare.sha(p) for p in [Path(__file__),*sorted(FIXTURES.iterdir())] if p.is_file()}
    def check(label,changes=None,expected=None,rejection=None,annotation=True):
        began=time.monotonic();code=0;state='Completed';metrics={};notes=[]
        with tempfile.TemporaryDirectory(prefix='chdl-opensta-sta-') as name:
            work=Path(name)
            for p in FIXTURES.iterdir():
                if p.is_file():shutil.copyfile(p,work/p.name)
            for filename,data in (changes or {}).items():(work/filename).write_text(data)
            script='set mode {'+label+'}\nsource probe.tcl\n';(work/'run.tcl').write_text(script)
            try:streams=execute([str(prefix/'bin/sta'),'-no_init','-no_splash','-exit','run.tcl'],work,LIMITS,environment={'TCL_LIBRARY':str(prefix/'lib/tcl8.6')})
            except ProcessFailure as error:
                code=error.exit_code;state=error.status;streams=dict(stdout=error.stdout,stderr=error.stderr)
            combined=(streams['stdout']+streams['stderr']).decode(errors='replace')
            for key,value in re.findall(r'^CHDL_METRIC (\w+) ([-+0-9.eE]+)$',combined,re.M):
                if key in metrics:notes.append('duplicate metric')
                metrics[key]=float(value)
            observed_git=re.findall(r'^CHDL_TOOL_GIT (\S+)$',combined,re.M)
            warnings=bool(re.search(r'^(?:Warning|Error):',combined,re.M))
            missing_annotation=False;tables=[]
            if annotation and 'CHDL_NATIVE_DONE' in combined:
                # Native table columns are inspected below; every relevant row
                # must have zero unannotated arcs, including external port nets.
                tables=re.findall(r'^\s*(cell arcs|internal net arcs|net arcs from primary inputs|net arcs to primary outputs|cell setup arcs|cell hold arcs)\s+(\d+)\s+(\d+)\s+(\d+)\s*$',combined,re.M)
                required={'cell arcs':3,'internal net arcs':2,'net arcs from primary inputs':3,'net arcs to primary outputs':1,'cell setup arcs':2,'cell hold arcs':2}
                missing_annotation=len(tables)!=len(required) or {row[0] for row in tables}!=set(required) or any(int(total)!=required[kind] or int(total)!=int(annotated)+int(missing) or int(missing)!=0 for kind,total,annotated,missing in tables)
            admitted=code==0 and state=='Completed' and 'CHDL_NATIVE_DONE' in combined and observed_git==[source_revision] and not warnings and not missing_annotation and not notes
            timing_passed=admitted and all(value>=0 for key,value in metrics.items() if key.endswith(('Setup','Hold')))
            if rejection:
                passed=(rejection in combined and code==42) if rejection!='ANNOTATION_REQUIRED' else code==0 and missing_annotation
                passed=passed and not admitted
            else:
                passed=admitted and timing_passed==(label not in ['setup-violation','hold-violation','uncertainty-violation'])
                if set(metrics)!=set(expected or {}):passed=False;notes.append('independent metric inventory mismatch')
                for key,value in (expected or {}).items():
                    if key not in metrics or abs(metrics[key]-value)>oracle['toleranceNs']:passed=False;notes.append('independent metric mismatch: '+key)
            retained={}
            for channel,raw in streams.items():
                data=raw.replace(str(work).encode(),b'<work>').replace(str(ROOT).encode(),b'<repo>');p=out/(label+'-'+channel+'.txt');p.write_bytes(data)
                retained[channel]=dict(file=p.name,bytes=len(data),sha256=prepare.sha(p))
            case_inputs={p.name:prepare.sha(p) for p in sorted(work.iterdir()) if p.is_file()}
            results.append(dict(label=label,expectedRejection=rejection,expectedMetrics=expected,observedMetrics=metrics,exitCode=code,lifecycle=state,observedGit=observed_git,warnings=warnings,missingAnnotation=missing_annotation,annotationTable=tables,analysisAccepted=admitted,timingPassed=timing_passed,notes=notes,passed=passed,elapsedSeconds=round(time.monotonic()-began,3),command=['sta','-no_init','-no_splash','-exit','run.tcl'],inputs=case_inputs,streams=retained))
            print(json.dumps(dict(label=label,passed=passed,exitCode=code,metrics=metrics,notes=notes,missingAnnotation=missing_annotation)),flush=True)
    sdc=(FIXTURES/'timing.sdc').read_text();sdf=(FIXTURES/'timing.sdf').read_text()
    check('baseline',expected=base)
    check('setup-violation',{'timing.sdc':sdc.replace('-period 10','-period 3')},expected={**base,'regSetup':oracle['setupViolation'],'inputSetup':.3,'outputSetup':.9})
    fast=sdf.replace('(0.1:0.15:0.2)','(0:0.15:0.2)').replace('(0.2:0.4:0.6)','(0.1:0.4:0.6)').replace('(0.7:0.9:1.2)','(0:0.9:1.2)')
    check('hold-violation',{'timing.sdf':fast},expected={**base,'regHold':oracle['holdViolation']})
    check('uncertainty',{'timing.sdc':sdc.replace('-setup 0.2','-setup 0.5')},expected={**base,'regSetup':oracle['increasedUncertaintySetup'],'inputSetup':7.0,'outputSetup':7.6})
    check('uncertainty-violation',{'timing.sdc':sdc.replace('-setup 0.2','-setup 7.2')},expected={**base,'regSetup':-.1,'inputSetup':.3,'outputSetup':.9})
    check('multicycle',expected={**base,'regSetup':oracle['multicycleSetup'],'regHold':oracle['multicycleHold']})
    check('false-path',expected={**{k:v for k,v in base.items() if not k.startswith('reg')},'regPathCount':0})
    generated='''create_clock -name root -period 10 [get_ports clk]
create_generated_clock -name divided -source [get_ports clk] -divide_by 2 [get_pins divider/Q]
set_clock_uncertainty -setup 0.2 [get_clocks *]
set_clock_uncertainty -hold 0 [get_clocks *]
set_input_delay -clock root -min 1 [get_ports din]
set_input_delay -clock root -max 2 [get_ports din]
set_output_delay -clock divided -min 0.1 [get_ports dout]
set_output_delay -clock divided -max 2 [get_ports dout]
'''
    check('generated',{'timing.sdc':generated},expected={'generatedPeriod':oracle['generatedPeriod'],'isGenerated':1,'generatedOutputSetup':oracle['generatedOutputSetup']},annotation=False)
    check('missing-clock',{'timing.sdc':''},rejection='SELECTOR_REQUIRED:CLOCK_REQUIRED')
    for edge in ['setup','hold']:
        changed='\n'.join(line for line in sdc.splitlines() if not line.startswith('set_clock_uncertainty -'+edge))+'\n'
        check('missing-uncertainty-'+edge,{'timing.sdc':changed},rejection='UNCERTAINTY_REQUIRED:-'+edge)
    for kind in ['input','output']:
        for edge in ['min','max']:
            changed='\n'.join(line for line in sdc.splitlines() if not line.startswith('set_'+kind+'_delay') or '-'+edge not in line)+'\n'
            check('missing-'+kind+'-'+edge,{'timing.sdc':changed},rejection='IO_REQUIRED:'+kind+':-'+edge)
    check('unresolved-selector',rejection='SELECTOR_REQUIRED:absent_register/D')
    check('broad-exception',rejection='SELECTOR_REQUIRED:BROAD_EXCEPTION')
    check('unsupported-exception',rejection='invalid command name "chdl_unsupported_exception"')
    partial=sdf.replace('(IOPATH A Y (0.7:0.9:1.2) (0.7:0.9:1.2))','')
    check('missing-annotation',{'timing.sdf':partial},rejection='ANNOTATION_REQUIRED')
    leaked=(FIXTURES/'timing.v').read_text().replace('output dout','output dout, output leaked').replace('  wire q0, b;','  wire q0, b;\n  assign leaked=q0;')
    check('unclassified-endpoint',{'timing.v':leaked},rejection='NATIVE_COVERAGE_REQUIRED')
    # Actual file corruption on a private complete copy must reject before spawn.
    with tempfile.TemporaryDirectory(prefix='chdl-opensta-closure-',dir=ROOT/'artifacts') as name:
        copy=Path(name);shutil.copytree(prefix,copy/'prefix',symlinks=True)
        for f in ['preparation.json','closure.json']:shutil.copyfile(selected/f,copy/f)
        candidate(copy)
        target=copy/'prefix/bin/sta';target.write_bytes(target.read_bytes()+b'changed')
        try:candidate(copy);tamper=False
        except ValueError as error:tamper=str(error)=='runtime closure differs'
        results.append(dict(label='changed-runtime-before-spawn',passed=tamper,nativeProcessStarted=False))
        shutil.copyfile(prefix/'bin/sta',target)
        (copy/'closure.json').write_bytes((copy/'closure.json').read_bytes()+b' ')
        try:candidate(copy);tamper=False
        except ValueError as error:tamper=str(error)=='closure manifest differs'
        results.append(dict(label='changed-manifest-before-spawn',passed=tamper,nativeProcessStarted=False))
        shutil.copyfile(selected/'closure.json',copy/'closure.json')
        p=json.loads((copy/'preparation.json').read_text());p['inputs']['specs/eda/sta/toolchain.json']='0'*64;(copy/'preparation.json').write_text(json.dumps(p))
        try:candidate(copy);tamper=False
        except ValueError as error:tamper=str(error)=='candidate preparation inputs differ'
        results.append(dict(label='changed-pins-before-spawn',passed=tamper,nativeProcessStarted=False))
    candidate(selected)
    if any(prepare.sha(ROOT/p)!=h for p,h in source_inputs.items()):raise ValueError('verification inputs changed during run')
    report=dict(schema='chdl-opensta-semantics-qualification-v1',ticket='OpenSTA',passed=all(r['passed'] for r in results),cases=results,limits=LIMITS,inputs=source_inputs,preparationSha256=prepare.sha(selected/'preparation.json'),closureSha256=prepared['closureSha256'],executableSha256=prepared['runtimeExecutableSha256'],hardwareAccess=False,actualEcp5ProfileQualified=False,temporaryWorkspacesRemoved=True)
    (out/'qualification.json').write_text(json.dumps(report,indent=2)+'\n')
    print(json.dumps(dict(passed=report['passed'],cases=len(results),actualEcp5ProfileQualified=False)),flush=True)
    return 0 if report['passed'] else 1

if __name__=='__main__':
    try:raise SystemExit(main())
    except (ValueError,RuntimeError) as error:
        print(json.dumps(dict(passed=False,error=str(error))),file=sys.stderr);raise SystemExit(1)
