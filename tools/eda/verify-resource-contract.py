#!/usr/bin/env python3
"""Verify the fixed M35 resource intent and execute both reference interfaces."""

import argparse
from collections import Counter
import hashlib
import importlib.util
import json
from pathlib import Path
import subprocess


def identity(data):
    return hashlib.sha256(data).hexdigest()


def view(path):
    return json.loads(path.read_text())


def verified(root, reference):
    path = root / reference["path"]
    data = path.read_bytes()
    if len(data) != reference["bytes"] or identity(data) != reference["sha256"]:
        raise ValueError(f"ChangedBoundInput: {reference['path']}")
    return data


def ram_bench(rows):
    lines = ["`timescale 1ns/1ns", "module tb;", "reg clk,reset,enable,wr;", "reg [9:0] addr;",
             "reg [17:0] data; wire [17:0] rd;", "chdl_m16_memory dut(clk,reset,enable,wr,addr,data,rd);",
             "initial begin\nclk = 0;"]
    for r in rows:
        ce = int(r['enable'] and not r['stall'])
        lines.append(f"clk=0; reset={r['reset']}; enable={ce}; wr={r['write']}; addr=10'd{r['address']}; data=18'd{r['data']};")
        lines.append(f"#2; clk={r['edge']}; #2; $display(\"ROW {r['index']} %b\", rd);")
    return "\n".join(lines + ["$finish; end", "endmodule", ""])


def dsp_bench(rows):
    lines = ["`timescale 1ns/1ns", "module tb;", "reg clk,reset,reset_n,enable,stall;",
             "reg signed [17:0] sa,sb; reg [17:0] ua,ub; reg [7:0] la,lb;",
             "wire signed [35:0] signed_out; wire [35:0] unsigned_out; wire [7:0] high,low;",
             "registered_dsp_clock dut(clk,reset,reset_n,enable,stall,sa,sb,ua,ub,la,lb,signed_out,unsigned_out,high,low);",
             "initial begin\nclk=0;"]
    for r in rows:
        lines.append(f"clk=0; reset={r['reset']}; reset_n={r['resetN']}; enable={r['enable']}; stall={r['stall']};")
        lines.append(f"sa=18'h{r['signedA'] & 0x3ffff:x}; sb=18'h{r['signedB'] & 0x3ffff:x}; ua=18'd{r['unsignedA']}; ub=18'd{r['unsignedB']}; la=8'd{r['logicA']}; lb=8'd{r['logicB']};")
        lines.append(f"#2; clk={r['edge']}; #2; $display(\"ROW {r['index']} %b %b %b %b\",signed_out,unsigned_out,high,low);")
    lines += ["$finish; end", "endmodule", "module DCCA(input CLKI, input CE, output CLKO);",
              "assign CLKO = CE ? CLKI : 1'b0; endmodule", ""]
    return "\n".join(lines)


def bits(value, width):
    return 'x' * width if value is None else format(value & ((1 << width) - 1), f'0{width}b')


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--iverilog", type=Path, required=True)
    p.add_argument("--vvp", type=Path, required=True)
    a = p.parse_args()
    root = Path(__file__).resolve().parents[2]
    contract_path = root / 'specs/eda/m35/resource-goals-v1.json'
    goals = view(contract_path)
    if goals['schema'] != 'chdl.eda.fpga-resource-goals.v1' or len(goals['profiles']) != 2:
        raise ValueError('Wrong frozen resource schema or board scope')
    out = a.output.resolve()
    out.mkdir()
    for group in ('references', 'toolRoles', 'rawFeasibility'):
        for entry in goals[group].values():
            verified(root, entry)
    for profile in goals['profiles'].values():
        verified(root, profile['baseline'])
        for role in ('pinConstraints', 'rootConstraints', 'selection'):
            if role in profile:
                verified(root, profile[role])
    pin = view(root / 'specs/native/async-register-reset/qualification-tools-v1.json')['tools']
    for tool in ('iverilog', 'vvp'):
        candidate = getattr(a, tool).resolve()
        assert identity(candidate.read_bytes()) == pin[tool]['sha256']
        assert all(identity((candidate.parent / relative).read_bytes()) == sha for relative, sha in pin[tool]['companions'].items())
    doc = goals['references']['referenceProgram']
    spec = importlib.util.spec_from_file_location('reference_oracle', root / doc['path'])
    reference = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(reference)
    oracle = reference.document()
    assert oracle == json.loads(verified(root, goals['references']['resourceOracle']))
    workloads = goals['workloads']
    ram_goal = workloads['ram-read-first']
    dsp_goal = workloads['dsp-logic-clock']
    raw_ram = json.loads(verified(root, ram_goal['baselineMapped']))['modules']['chdl_m16_memory']['cells']
    counts_ram = dict(Counter(cell['type'] for cell in raw_ram.values()))
    assert counts_ram == {'DP16KD': 1, 'LUT4': 1}
    ram = next(cell for cell in raw_ram.values() if cell['type'] == 'DP16KD')
    assert ram['parameters']['WRITEMODE_A'] == 'READBEFOREWRITE' and ram['parameters']['REGMODE_A'] == 'NOREG'
    raw_dsp = json.loads(verified(root, goals['rawFeasibility']['equalInitMapping']))['modules']['registered_dsp_clock']
    count_dsp = dict(Counter(cell['type'] for cell in raw_dsp['cells'].values()))
    assert count_dsp == goals['feasibility']['algebra']['cells']
    reset = [cell for cell in raw_dsp['cells'].values() if cell['type'] == 'TRELLIS_FF' and cell['parameters']['SRMODE'] == 'ASYNC']
    assert len(reset) == 16 and Counter(cell['parameters']['REGSET'] for cell in reset) == {'SET': 4, 'RESET': 12}
    assert verified(root, goals['rawFeasibility']['distinctInitProcessExit']) == b'1\n'
    assert b'unsupported initial value and async reset value combination' in verified(root, goals['rawFeasibility']['distinctInitRefusal'])
    clock, = [c for c in raw_dsp['cells'].values() if c['type'] == 'DCCA']
    assert clock['connections']['CLKI'] == raw_dsp['ports']['clk']['bits'] and clock['connections']['CE'] == ['1']
    assert all(c['connections']['CLK'] == clock['connections']['CLKO'] for c in raw_dsp['cells'].values() if c['type'] == 'TRELLIS_FF')
    commands = []

    def run(label, tool, *argv, work):
        executable = tool.resolve()
        result = subprocess.run([str(executable), *argv], cwd=work, capture_output=True, timeout=30)
        for stream, data in [('stdout', result.stdout), ('stderr', result.stderr)]:
            (work / f'{label}.{stream}').write_bytes(data)
        command = dict(label=label, executable=executable.name, arguments=list(argv), exit=result.returncode)
        commands.append(command)
        (out/'commands.json').write_text(json.dumps(commands, indent=2)+'\n')
        if result.returncode:
            raise RuntimeError(f'{label} exit {result.returncode} in {work.name}')
        return result.stdout.decode()

    for label, selection, rows, builder, value_fields in [
        ('ram', ram_goal, oracle['ram'], ram_bench, [('readData', 18)]),
        ('dsp-logic-clock', dsp_goal, oracle['dspLogicClock'], dsp_bench,
         [('signedProduct',36), ('unsignedProduct',36), ('logicHigh',8), ('logicLow',8)]),
    ]:
        work = out/label
        work.mkdir()
        (work/'dut.v').write_bytes(verified(root, selection['source']))
        (work/'tb.v').write_text(builder(rows))
        run('compile', a.iverilog, '-g2001', '-s', 'tb', '-o', 'bench.vvp', 'dut.v', 'tb.v', work=work)
        observations = run('execute', a.vvp, '-N', 'bench.vvp', work=work)
        observed = [line.split()[1:] for line in observations.splitlines() if line.startswith('ROW ')]
        assert len(observed) == len(rows) == selection['expectedTraceRows']
        for row, actual in zip(rows, observed):
            expected = [str(row['index']), *(bits(row[key], width) for key, width in value_fields)]
            if expected != actual:
                raise AssertionError(f'{label} row {row["index"]}: {actual} differs from {expected}')
    receipt = {'schema':'chdl.eda.resource-contract-proof.v1', 'goalsSha256':identity(contract_path.read_bytes()),
               'ramRows':workloads['ram-read-first']['expectedTraceRows'],'dspLogicRows':workloads['dsp-logic-clock']['expectedTraceRows'],
               'retainedRamMappedCounts':counts_ram,'feasibilityMappedCounts':count_dsp,'asynchronousFabricBits':len(reset),
               'unsupportedInitializationControl':'ObservedMapperRefusal', 'physicalTiming':'FrozenForSubsequentJobs'}
    (out/'receipt.json').write_text(json.dumps(receipt, sort_keys=True, indent=2)+'\n')
    print(json.dumps(receipt, sort_keys=True))


if __name__ == '__main__':
    main()
