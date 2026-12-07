#!/usr/bin/env python3
"""Build and independently verify the M35 registered DSP, logic and clock witness."""
import argparse
from collections import Counter
import copy
import json
from pathlib import Path
import runpy

shared = runpy.run_path(Path(__file__).with_name("verify-resource-ram.py"))
ROOT = shared["ROOT"]
require, load_json, json_file, digest = (shared[key] for key in ("require", "load_json", "json_file", "digest"))
reference = shared["reference"]
BOARD = shared["BOARD"]
TOP = "registered_dsp_clock"
LOCAL = ("read_verilog dsp.v\nsynth_ecp5 -top registered_dsp_clock\ncheck -assert\n"
         "tee -o stats.json stat -json\nwrite_json mapped.json\nwrite_verilog -noattr -norename mapped.v\n")
FIXTURE = ("read_verilog dsp.v board.v\nsynth_ecp5 -top m35_dsp_board -flatten\n"
           "opt_merge -share_all t:DCCA\nopt_clean\ncheck -assert\n"
           "tee -o stats.json stat -json\nwrite_json mapped.json\n")
LIBRARY = {
    "common_sim.vh": "3d55fcb1b659f9a99e081d0e8cd3e0a74fb8d659644103db9ad10b04a64ce75d",
    "ccu2c_sim.vh": "178b1310b2e70768114e1c795118529055799df1ad650a09d0613b3856a81ccc",
    "cells_ff.vh": "9d3c49d7a470d87a8888ffef5312334f5a4b9567d71bffb33782f88a59c296f4",
    "cells_io.vh": "bbc7bb1406ed0d249ac588f1216c3c3964eb98a802816a4a21b14703d8dae62b",
}
DATABASE_SHA = "adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1"
FIELDS = (("signedProduct", 36), ("unsignedProduct", 36), ("logicHigh", 8), ("logicLow", 8))


def cells_and_counts(work, top):
    document = load_json((work / "mapped.json").read_bytes())
    module = document["modules"][top]
    cells = module["cells"]
    counts = Counter(cell["type"] for cell in cells.values())
    stats = load_json((work / "stats.json").read_bytes())
    for row in (stats["design"], stats["modules"][f"\\{top}"]):
        require(row["num_cells_by_type"] == counts and row["num_cells"] == sum(counts.values())
                and row["num_memories"] == row["num_processes"] == 0, "MappedStatistics")
    return module, dict(counts)


def validate_mapping(top):
    cells, ports = top["cells"], top["ports"]
    dcca, = [c for c in cells.values() if c["type"] == "DCCA"]
    root = dcca["connections"]
    require(not dcca["parameters"] and root["CLKI"] == ports["clk"]["bits"]
            and root["CE"] == ["1"], "ClockSelector")
    flops = {cell["connections"]["Q"][0]: cell for cell in cells.values() if cell["type"] == "TRELLIS_FF"}
    require(all(c["connections"]["CLK"] == root["CLKO"] for c in flops.values()), "ClockSelector")
    signed_modes = set()
    for cell in (c for c in cells.values() if c["type"] == "MULT18X18D"):
        pins = cell["connections"]
        require(not cell["parameters"] and pins["SOURCEA"] == pins["SOURCEB"] == ["0"]
                and pins["SIGNEDA"] == pins["SIGNEDB"] and pins["SIGNEDA"] in (["0"], ["1"]), "DspMode")
        mode = "signed" if pins["SIGNEDA"] == ["1"] else "unsigned"
        require(mode not in signed_modes, "DuplicateDspMode")
        signed_modes.add(mode)
        bound = {"SOURCEA", "SOURCEB", "SIGNEDA", "SIGNEDB"}
        for port in "AB":
            expected = ports[f"{mode}_{port.lower()}"]["bits"]
            require([pins[f"{port}{bit}"][0] for bit in range(18)] == expected, "DspOperandBitOrder")
            bound.update(f"{port}{bit}" for bit in range(18))
        bound.update(f"C{bit}" for bit in range(18))
        require(all(pins[f"C{bit}"] == ["0"] for bit in range(18)), "DspAccumulatorInput")
        for bit, out in enumerate(ports[f"{mode}_product"]["bits"]):
            pin = f"P{bit}"
            ff = flops[out]
            require(ff["connections"]["DI"] == pins[pin] and ff["connections"]["LSR"] == ports["reset"]["bits"]
                    and ff["parameters"]["SRMODE"] == "LSR_OVER_CE"
                    and ff["parameters"]["CEMUX"] == "CE", "DspProductPipeline")
            bound.add(pin)
        require(set(pins) == bound, "UnboundDspPort")
    require(signed_modes == {"signed", "unsigned"}, "DspCount")
    luts = {tuple(c["connections"]["Z"]): c for c in cells.values() if c["type"] == "LUT4"}
    common_enables = {tuple(c["connections"]["CE"]) for c in flops.values()}
    require(len(common_enables) == 1, "StallAndEnable")
    enable = luts[common_enables.pop()]
    require(enable["parameters"]["INIT"] == f"{0x00f0:016b}" and
            {pin: enable["connections"][pin] for pin in "ABCD"} ==
            {"A": ["0"], "B": ["0"], "C": ports["enable"]["bits"], "D": ports["stall"]["bits"]},
            "StallAndEnable")
    for out, initial in (("logic_high", 0x96), ("logic_low", 0)):
        for bit, net in enumerate(ports[out]["bits"]):
            ff = flops[net]
            params, pins = ff["parameters"], ff["connections"]
            require(params["SRMODE"] == "ASYNC" and params["LSRMUX"] == "LSR"
                    and params["REGSET"] == ("SET" if initial & (1 << bit) else "RESET")
                    and params["CEMUX"] == "CE", "AsynchronousLogicMode")
            if out == "logic_high":
                require(pins["LSR"] == ports["reset"]["bits"], "HighResetPolarity")
            else:
                inverter = luts[tuple(pins["LSR"])]
                require(inverter["parameters"]["INIT"] == f"{0x00ff:016b}" and
                        {pin: inverter["connections"][pin] for pin in "ABCD"} ==
                        {"A": ["0"], "B": ["0"], "C": ["0"], "D": ports["reset_n"]["bits"]}, "LowResetPolarity")
    require(len(flops) == 88, "MappedOutputRegisterCount")


def expected_rows(rows, conventional_power_up):
    return [[str(row["index"]), *(reference["bits"](0 if conventional_power_up and row["index"] == 0
                   and row[key] is None else row[key], width) for key, width in FIELDS)] for row in rows]


def compare_rows(output, wanted):
    observed = [line.split()[1:] for line in output.splitlines() if line.startswith("ROW ")]
    require(len(observed) == len(wanted), "WrongDspTraceLength")
    return next((target[0] for actual, target in zip(observed, wanted) if actual != target), None)


def verify_dsp_arcs(sdf, database):
    tree = shared["timing_audit"]["sexpr"](sdf)
    native = [cell for cell in tree[1:] if cell[0] == "CELL" and cell[1] == ["CELLTYPE", "MULT18X18D"]]
    require(len(native) == 2, "UnboundDspDelayModel")
    stats = {row["from_pin"]: row for row in database["MULT18X18D:REGS=NONE"]}
    checked = 0
    for cell in native:
        arcs = next(section[1][1:] for section in cell if section[0] == "DELAY")
        for row in arcs:
            values = stats[row[1][0]]
            for clause, edge in zip(row[3:], ("rising", "falling")):
                require(shared["timing_audit"]["triple"](clause) == tuple(values[edge]), "ChangedDspDelayModel")
            checked += 1
    return checked


def verify(output, control=None):
    out = output.resolve()
    require(out.is_relative_to(ROOT / "artifacts") and not out.exists(), "FreshOwnedOutputRequired")
    goal_path = ROOT / "specs/eda/m35/resource-goals-v1.json"
    contract = load_json(goal_path.read_bytes())
    profile = contract["profiles"][BOARD]
    goal = contract["workloads"]["dsp-logic-clock"]
    read = reference["verified"]
    source = read(ROOT, goal["source"])
    rows = load_json(read(ROOT, contract["references"]["resourceOracle"]))["dspLogicClock"]
    require(len(rows) == goal["expectedTraceRows"] and
            [row["index"] for row in rows if row["signedProduct"] is None or row["unsignedProduct"] is None] == [0],
            "UnexpectedPowerUpScope")
    tools = shared["admit_tools"](ROOT, contract, ("yosys", "yosysCore", "nextpnr", "nextpnrCore", "ecp5Primitives",
                                                  "ecp5Simulation", "trellisDspMap"))
    suite = tools["yosys"].parents[1]
    library = {name: suite / "share/yosys/lattice" / name for name in LIBRARY}
    for name, path in library.items():
        require(digest(path) == LIBRARY[name], f"ChangedSimulationLibrary:{name}")
    database = suite / "share/trellis/database/ECP5/timing/speed_6/cells.json"
    require(digest(database) == DATABASE_SHA, "ChangedDspDelayModel")
    out.mkdir()
    run = shared["local_runner"](out, contract, tools, control)
    workloads = ROOT / "specs/eda/m35/workloads"
    bench = reference["dsp_bench"](rows)
    for folder, script in (("mapped", LOCAL), ("fallback", LOCAL.replace("synth_ecp5 ", "synth_ecp5 -nodsp ")),
                           ("board", FIXTURE)):
        work = out / folder
        work.mkdir()
        (work / "dsp.v").write_bytes(source)
        (work / "synth.ys").write_text(script)
        if folder == "board":
            (work / "board.v").write_bytes((workloads / "dsp-logic-board.v").read_bytes())
            (work / "pins.lpf").write_bytes(read(ROOT, profile["pinConstraints"]))
            (work / "root.sdc").write_bytes(read(ROOT, profile["rootConstraints"]))
        else:
            (work / "tb.v").write_text(bench)
            (work / "dsp-model.v").write_bytes((workloads / "dsp-combinational-model.v").read_bytes())
            for name, path in library.items():
                (work / name).write_bytes(path.read_bytes())
        run("synth", "yosys", work, "-Q", "-s", "synth.ys")

    core, fallback, board = (out / name for name in ("mapped", "fallback", "board"))
    module, counts = cells_and_counts(core, TOP)
    validate_mapping(module)
    _, fallback_counts = cells_and_counts(fallback, TOP)
    physical, board_counts = cells_and_counts(board, "m35_dsp_board")
    marker, = [cell for cell in physical["cells"].values() if cell["type"] == "$scopeinfo"]
    require(not marker["connections"], "BoardFlatteningMetadata")
    del board_counts["$scopeinfo"]
    physical_clock, = [c for c in physical["cells"].values() if c["type"] == "DCCA"]
    require(not physical_clock["parameters"] and physical_clock["connections"]["CE"] == ["1"]
            and physical_clock["connections"]["CLKI"] == physical["ports"]["clk"]["bits"]
            and all(c["connections"]["CLK"] == physical_clock["connections"]["CLKO"]
                    for c in physical["cells"].values() if c["type"] == "TRELLIS_FF"), "ClockSelector")
    for graph, present in [(module, counts), (physical, board_counts)]:
        require(not shared["resource_failures"](present, goal["resourceLimits"]), "DspResourceBudget")
        measured = dict(present)
        measured["AsyncTRELLIS_FF"] = sum(c["type"] == "TRELLIS_FF" and c["parameters"].get("SRMODE") == "ASYNC"
                                        for c in graph["cells"].values())
        require(all(measured.get(cell, 0) >= limit for cell, limit in goal["resourceLimits"]["minimum"].items()),
                "DspResourceFloor")
    failures = shared["resource_failures"](fallback_counts, goal["resourceLimits"])
    require("Exact:MULT18X18D" in failures and "Maximum:allCells" in failures, "DspFallbackResourceGate")
    run("compile-reference", "iverilog", core, "-g2001", "-s", "tb", "-o", "reference.vvp", "dsp.v", "tb.v")
    actual = run("execute-reference", "vvp", core, "-N", "reference.vvp")
    require(compare_rows(actual, expected_rows(rows, False)) is None, "DspReferenceTrace")
    wanted = expected_rows(rows, True)
    libs = ("common_sim.vh", "ccu2c_sim.vh", "dsp-model.v")
    for work in (core, fallback):
        run("compile-mapped", "iverilog", work, "-g2001", "-I.", "-s", "tb", "-o", "mapped.vvp", "tb.v", "mapped.v", *libs)
        actual = run("execute-mapped", "vvp", work, "-N", "mapped.vvp")
        require(compare_rows(actual, wanted) is None, f"MappedDspTrace:{work.name}")
    # Execute a latency mutation on the real mapped netlist at the observation
    # boundary. The unchanged oracle must reject the first affected cycle.
    changed = bench.replace("wire signed [35:0] signed_out;", "reg signed [35:0] signed_out; wire signed [35:0] signed_wire;")
    changed = changed.replace("signed_out,unsigned_out", "signed_wire,unsigned_out", 1)
    changed = changed.replace("initial begin", "always @(posedge clk) signed_out <= signed_wire;\ninitial begin", 1)
    require(changed != bench and "signed_wire,unsigned_out" in changed, "LatencyMutationShape")
    (core / "tb-latency-fault.v").write_text(changed)
    run("compile-latency-fault", "iverilog", core, "-g2001", "-I.", "-s", "tb", "-o", "latency-fault.vvp",
        "tb-latency-fault.v", "mapped.v", *libs)
    bad_trace = run("execute-latency-fault", "vvp", core, "-N", "latency-fault.vvp")
    # Row zero differs because the inserted register is uninitialized. Recheck
    # after initialization and require a genuine readout error on an active cycle.
    latency_rows = [line for line in bad_trace.splitlines() if line.startswith("ROW ")]
    require(len(latency_rows) == len(wanted), "LatencyMutationTraceLength")
    latency = compare_rows("\n".join(latency_rows[1:]), wanted[1:])
    require(latency == "3", "LatencyControl")

    run("route", "nextpnr", board, *shared["ROUTE"])
    routed = load_json((board / "routed.json").read_bytes())
    sdf = (board / "routed.sdf").read_text()
    raw_timing = shared["timing_audit"]["routed_timing"]
    timing = raw_timing(routed, sdf, profile, witness="dsp")
    arcs = verify_dsp_arcs(sdf, load_json(database.read_bytes()))
    json_file(out / "timing-observations.json", timing)
    require(timing["minimumSetupSlackPs"] >= profile["timing"]["minimumSetupSlackPs"]
            and timing["minimumHoldSlackPs"] >= profile["timing"]["minimumHoldSlackPs"], "TimingGoal")
    raw_cells = routed["modules"]["top"]["cells"]
    routed_counts = Counter(c["type"] for c in raw_cells.values())
    require(routed_counts["TRELLIS_COMB"] <= goal["resourceLimits"]["maximum"]["LUT4"]
            and not shared["resource_failures"](routed_counts, goal["resourceLimits"]), "RoutedResourceBudget")
    root, = [name for name, c in raw_cells.items() if c["type"] == "DCCA"]
    changed = copy.deepcopy(routed)
    changed["modules"]["top"]["cells"][root]["parameters"]["CEINV"] = "1"
    try:
        raw_timing(changed, sdf, profile, witness="dsp")
    except ValueError as error:
        require(str(error) == "UnsupportedClockGate", str(error))
    else:
        raise ValueError("ClockControlAccepted")
    reported = load_json((board / "native-timing.json").read_bytes())["fmax"]
    require(len(reported) == 1 and next(iter(reported.values()))["constraint"] == 25, "ClockSelector")
    receipt = {"schema": "chdl.eda.m35-dsp-proof.v1", "goalSha256": digest(goal_path),
               "boardSourceSha256": digest(board / "board.v"), "modelSha256": digest(core / "dsp-model.v"),
               "rowsPerTrace": len(rows),
               "knownRowsPerMappedTrace": len(rows)-1, "mappedPowerUpRow": "BothArithmeticZeroLogic150And0",
               "rtlPassed": True, "mappedPassed": True, "fallbackTracePassed": True,
               "coreCells": counts, "boardMappedCells": board_counts, "routedCells": routed_counts,
               "fallbackCells": fallback_counts, "fallbackRejected": failures, "dspArcsBoundToDatabase": arcs,
               "timing": {key: value for key, value in timing.items() if key != "observations"},
               "timingObservations": len(timing["observations"]), "latencyMutationFirstKnownMismatch": int(latency),
               "clockControl": "UnsupportedClockGate", "nativeRootConstraintMHz": 25,
               "applicability": {BOARD: "QualifiedNominalRegisteredDspLogicStaticClock",
                                 "arty-a7-100-reve-xc7a100tcsg324-1": "OutsideSelectedDspProfile",
                                 "altera": "UnavailableQualifiedToolAndTarget",
                                 "sipeed": "UnavailableQualifiedToolAndTarget"}}
    json_file(out / "receipt.json", receipt)
    json_file(out / "files.json", {p.relative_to(out).as_posix(): {"bytes": p.stat().st_size, "sha256": digest(p)}
                                  for p in sorted(out.rglob("*")) if p.is_file()})
    return receipt


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    print(json.dumps(verify(parser.parse_args().output), sort_keys=True))
