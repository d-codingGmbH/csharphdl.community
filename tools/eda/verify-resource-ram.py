#!/usr/bin/env python3
"""Build and independently verify the fixed M35 ReadFirst RAM witness."""
import argparse
from collections import Counter
import copy
import hashlib
import json
from pathlib import Path
import runpy
import sys
import time

ROOT = Path(__file__).resolve().parents[2]
sys.dont_write_bytecode = True
sys.path.insert(0, str(ROOT / "tools/migration/verilog"))
from migration.process import execute, ProcessFailure

reference = runpy.run_path(ROOT / "tools/eda/verify-resource-contract.py")
mapping = runpy.run_path(ROOT / "tools/native/m16-independent-mapping.py")
timing_audit = runpy.run_path(ROOT / "tools/eda/verify-resource-timing.py")
require = timing_audit["require"]
load_json = mapping["loads"]
BOARD = "colorlight-i9-v71-45f-bg381-speed6-v1"
TOP = "chdl_m16_memory"
CORE = ("read_verilog memory.v\nsynth_ecp5 -top chdl_m16_memory -nolutram\n"
        "check -assert\ntee -o stats.json stat -json\nwrite_json mapped.json\n")
FIXTURE = ("read_verilog memory.v board.v\nsynth_ecp5 -top m35_memory_board -nolutram -flatten\n"
           "check -assert\ntee -o stats.json stat -json\nwrite_json mapped.json\n")
FALLBACK = CORE.replace("-nolutram", "-nobram -nolutram").replace(
    "check -assert\n", "check -assert\nsetattr -unset src\nrename -hide\nrename -enumerate\n")
ROUTE = ("--45k", "--package", "CABGA381", "--speed", "6", "--seed", "2", "--placer", "heap",
         "--router", "router1", "--json", "mapped.json", "--lpf", "pins.lpf", "--sdc", "root.sdc",
         "--write", "routed.json", "--textcfg", "routed.config", "--report", "native-timing.json",
         "--detailed-timing-report", "--sdf", "routed.sdf")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def json_file(path, value):
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n")


def resource_failures(counts, goal):
    banned = [name for name in counts if name in goal["forbidden"] or name.startswith("$mem")]
    failures = [f"Forbidden:{name}" for name in sorted(banned)]
    failures += [f"Exact:{name}" for name, count in goal["requiredExact"].items() if counts.get(name, 0) != count]
    normalized = {**counts, "allCells": sum(counts.values())}
    return failures + [f"Maximum:{name}" for name, count in goal["maximum"].items()
                       if normalized.get(name, 0) > count]


def validate_graph(document, stats, rows):
    counts, graph_checks = mapping["graph_goal"](document, stats, "ReadFirst", mapping["image"]())
    top = document["modules"][TOP]
    ram, = [cell for cell in top["cells"].values() if cell["type"] == "DP16KD"]
    parameters, pins = ram["parameters"], ram["connections"]
    require(all(pins[port] == ["0"] for port in ("CEB", "CLKB", "RSTB", "WEB")), "InactivePortB")
    image = []
    for group in range(64):
        words = int(parameters[f"INITVAL_{group:02X}"], 2)
        image.extend((words >> (20 * offset)) & 0x3ffff for offset in range(16))
    ram_inputs = {bit: (name, index) for name, port in top["ports"].items()
                  if name != "read_data" for index, bit in enumerate(port["bits"])}
    luts = {cell["connections"]["Z"][0]: cell for cell in top["cells"].values() if cell["type"] == "LUT4"}
    require(len(luts) == counts.get("LUT4", 0), "DuplicatedLutDriver")
    initial_image = list(image)
    trace, word = [], None
    for row in rows:
        stimulus = {"clk": row["edge"], "reset": row["reset"], "enable": int(row["enable"] and not row["stall"]),
                    "write": row["write"], "address": row["address"], "write_data": row["data"]}

        def read(bit):
            if bit in ("0", "1"):
                return int(bit)
            if bit in ram_inputs:
                name, index = ram_inputs[bit]
                return (stimulus[name] >> index) & 1
            lut = luts[bit]
            index = sum(read(lut["connections"][port][0]) << pos for pos, port in enumerate("ABCD"))
            return (int(lut["parameters"]["INIT"], 2) >> index) & 1

        def pin(name):
            return read(pins[name][0])

        if pin("CLKA"):
            if pin("RSTA"):
                word = 0
            elif pin("CEA"):
                address = sum(pin(f"ADA{i + 4}") << i for i in range(10))
                word = image[address]
                if pin("WEA"):
                    require(pin("ADA0") and pin("ADA1"), "PartialWrite")
                    image[address] = sum(pin(f"DIA{i}") << i for i in range(18))
        require(word == row["readData"], f"MappedReadDataMismatch:{row['index']}")
        trace.append({"index": row["index"], "readData": word})
    return counts, graph_checks, initial_image, trace


def fixture_mapping(document, stats, routed, image):
    mapped = document["modules"]["m35_memory_board"]
    counts = Counter(cell["type"] for cell in mapped["cells"].values())
    recorded = stats["modules"]["\\m35_memory_board"]
    require(recorded["num_cells_by_type"] == counts and recorded["num_cells"] == sum(counts.values())
            and recorded["num_memories"] == recorded["num_processes"] == 0, "BoardMappingStatistics")
    residual = [cell for cell in mapped["cells"].values() if cell["type"] == "$scopeinfo"]
    require(len(residual) == 1 and not residual[0]["connections"], "BoardFlatteningMetadata")
    del counts["$scopeinfo"]
    raw_routed = routed["modules"]["top"]["cells"]
    for bit in range(40):
        for cells, output, init in ((mapped["cells"], "Z", "INIT"), (raw_routed, "F", "INITVAL")):
            first, second = (cells[f"feedback[{bit}].{part}"] for part in ("first", "second"))
            for inverter in (first, second):
                require(inverter["type"] == ("LUT4" if output == "Z" else "TRELLIS_COMB")
                        and inverter["parameters"][init] == f"{0x5555:016b}"
                        and all(inverter["connections"][port] == (["0"] if output == "Z" else []) for port in "BCD"),
                        "FeedbackInverter")
            require(first["connections"][output] == second["connections"]["A"], "FeedbackInverterChain")
    for i, stage in enumerate((mapped["cells"], raw_routed)):
        ram, = [cell for cell in stage.values() if cell["type"] == "DP16KD"]
        params, pins = ram["parameters"], ram["connections"]
        for group in range(64):
            require(params[f"INITVAL_{group:02X}"] ==
                    "".join(f"{word:020b}" for word in reversed(image[group * 16:group * 16 + 16])),
                    "ChangedPhysicalRamImage")
        modes = {"REGMODE_A": "NOREG", "DATA_WIDTH_A": f"{18:032b}", "WRITEMODE_A": "READBEFOREWRITE",
                 "RESETMODE": "SYNC", "GSR": "DISABLED"}
        require(all(params[key].strip() == value for key, value in modes.items()), "ChangedPhysicalRamMode")
        # In this fixture, stimulus bit 26 is both write and data bit 12.
        # It is one on every write, so packing can eliminate the redundant data wire.
        require(pins["DIA12"] == (["1"] if i == 0 else []) and
                (i == 0 or params["DIA12MUX"].strip() == "1"), "ChangedFixtureDataOptimization")
        require(all(pins[f"DOA{index}"] for index in range(18)), "MissingPhysicalRamObservation")
        if i == 0:
            require(all(pins[port] == ["0"] for port in ("CEB", "CLKB", "RSTB", "WEB")), "InactivePortB")
        else:
            require(all(not pins[port] and params[f"{port}MUX"].strip() == "INV"
                        for port in ("CEB", "CLKB", "RSTB", "WEB")), "InactivePortB")
    return dict(counts), dict(Counter(cell["type"] for cell in raw_routed.values()))


def audit_controls(mapped, stats, rows, routed, sdf, profile):
    results = {}
    memory_name, = [name for name, cell in mapped["modules"][TOP]["cells"].items() if cell["type"] == "DP16KD"]
    for knob, replacement, expected in (
        ("WRITEMODE_A", "WRITETHROUGH", "MemoryMode"),
        ("REGMODE_A", "OUTREG", "MemoryLatencyReset"),
        ("INITVAL_00", "0" * 320, "InitializationBits"),
    ):
        changed = copy.deepcopy(mapped)
        changed["modules"][TOP]["cells"][memory_name]["parameters"][knob] = replacement
        try:
            validate_graph(changed, stats, rows)
        except mapping["AuditError"] as error:
            require(str(error) == expected, str(error))
            results[knob] = str(error)
        else:
            raise ValueError(f"ControlAccepted:{knob}")

    find = "      (SETUPHOLD (posedge WEA) (posedge CLKA)"
    lines = sdf.splitlines(keepends=True)
    matches = [line for line in lines if line.startswith(find)]
    require(len(matches) == 1, "MissingControlAnchor")
    try:
        timing_audit["routed_timing"](routed, sdf.replace(matches[0], "", 1), profile)
    except ValueError as error:
        require(str(error) == "MissingAperture", str(error))
        results["MissingRamAperture"] = str(error)
    else:
        raise ValueError("ControlAccepted:MissingRamAperture")

    changed = copy.deepcopy(routed)
    clock_name, = [name for name, cell in changed["modules"]["top"]["cells"].items() if cell["type"] == "DCCA"]
    changed["modules"]["top"]["cells"][clock_name]["parameters"]["CEINV"] = "1"
    try:
        timing_audit["routed_timing"](changed, sdf, profile)
    except ValueError as error:
        require(str(error) == "UnsupportedClockGate", str(error))
        results["ChangedClockMode"] = str(error)
    else:
        raise ValueError("ControlAccepted:ChangedClockMode")
    return results


def admit_tools(root, contract, roles):
    for name in roles:
        bound = contract["toolRoles"][name]
        executable = root / bound["path"]
        require(executable.stat().st_size == bound["bytes"] and digest(executable) == bound["sha256"],
                f"ChangedToolIdentity:{name}")
    tools = {name: root / contract["toolRoles"][name]["path"] for name in ("yosys", "nextpnr")}
    simulator = load_json((root / "specs/native/async-register-reset/qualification-tools-v1.json").read_bytes())["tools"]
    for name in ("iverilog", "vvp"):
        tool = root / "artifacts/toolchains/hdl/icarus-13.0/icarus-verilog/13.0/bin" / name
        require(digest(tool) == simulator[name]["sha256"], f"ChangedSimulationTool:{name}")
        for path, sha in simulator[name]["companions"].items():
            require(digest(tool.parent / path) == sha, f"ChangedSimulationTool:{name}:{path}")
        tools[name] = tool
    return tools


def local_runner(out, contract, tools, control=None):
    limits = contract["boundedJobs"]
    process_limits = dict(maxToolMilliseconds=limits["stageTimeoutMs"], maxTerminateMilliseconds=limits["confirmedTerminationMs"],
                          maxToolStdoutBytes=limits["maxCombinedLogBytesPerStage"] // 2,
                          maxToolStderrBytes=limits["maxCombinedLogBytesPerStage"] // 2)
    commands = []

    def run(stage, tool, work, *argv):
        failure = None
        began = time.monotonic()
        try:
            streams = execute([str(tools[tool]), *argv], work, process_limits, cancel=control)
        except ProcessFailure as error:
            streams = {"stdout": error.stdout, "stderr": error.stderr}
            failure = error
        for stream, data in streams.items():
            (work / f"{stage}.{stream}").write_bytes(data)
        commands.append({"stage": stage, "job": work.name, "tool": tool, "arguments": argv,
                         "exit": failure.exit_code if failure else 0,
                         "failure": failure.code if failure else None})
        if control is not None:
            commands[-1]["elapsedMs"] = int((time.monotonic() - began) * 1000)
            commands[-1]["stdoutBytes"] = len(streams["stdout"])
            commands[-1]["stderrBytes"] = len(streams["stderr"])
            control.stage_finished(commands[-1])
        json_file(out / "commands.json", commands)
        require(sum(p.stat().st_size for p in work.rglob("*") if p.is_file()) <= limits["maxOwnedWorkBytesPerJob"],
                f"OwnedWorkBudget:{work.name}")
        if failure:
            raise failure
        return streams["stdout"].decode()

    return run


def verify(output, control=None):
    root, out = ROOT, output.resolve()
    require(out.is_relative_to(root / "artifacts") and not out.exists(), "FreshOwnedOutputRequired")
    goal_path = root / "specs/eda/m35/resource-goals-v1.json"
    contract = load_json(goal_path.read_bytes())
    profile = contract["profiles"][BOARD]
    goal = contract["workloads"]["ram-read-first"]
    tools = admit_tools(root, contract, ("yosys", "yosysCore", "nextpnr", "nextpnrCore", "ecp5Primitives", "trellisRamMap", "trellisRamRule"))
    source = reference["verified"](root, goal["source"])
    lpf = reference["verified"](root, profile["pinConstraints"])
    sdc = reference["verified"](root, profile["rootConstraints"])
    rows = load_json(reference["verified"](root, contract["references"]["resourceOracle"]))["ram"]
    require(len(rows) == goal["expectedTraceRows"], "WrongTraceRows")

    out.mkdir()
    run = local_runner(out, contract, tools, control)
    logic = source.replace(b'ram_style = "block"', b'ram_style = "logic"')
    require(logic != source and logic.replace(b'ram_style = "logic"', b'ram_style = "block"') == source
            and source.count(b'ram_style = "block"') == 1, "FallbackSourceDiffers")
    for folder, script, rtl in (("ram", CORE, source), ("fallback", FALLBACK, logic), ("board", FIXTURE, source)):
        work = out / folder
        work.mkdir()
        (work / "memory.v").write_bytes(rtl)
        (work / "synth.ys").write_text(script)
        if folder == "board":
            (work / "board.v").write_bytes((root / "specs/eda/m35/workloads/read-first-board.v").read_bytes())
            (work / "pins.lpf").write_bytes(lpf)
            (work / "root.sdc").write_bytes(sdc)
        else:
            (work / "tb.v").write_text(reference["ram_bench"](rows))
            run("compile-reference", "iverilog", work, "-g2001", "-s", "tb", "-o", "bench.vvp", "memory.v", "tb.v")
            actual = run("execute-reference", "vvp", work, "-N", "bench.vvp")
            wanted = [f"ROW {row['index']} {reference['bits'](row['readData'], 18)}" for row in rows]
            require([line for line in actual.splitlines() if line.startswith("ROW ")] == wanted, f"ReferenceTrace:{folder}")
        run("synth", "yosys", work, "-Q", "-s", "synth.ys")

    ram, fallback, board = (out / name for name in ("ram", "fallback", "board"))
    reader = mapping["Reader"](root, out)
    mapped = reader.document(ram / "mapped.json")
    stats = reader.document(ram / "stats.json")
    ram_cells, graph_checks, image, model = validate_graph(mapped, stats, rows)
    fallback_cells = mapping["stream_fallback"](fallback / "mapped.json", reader)
    mapping["counts_and_stats"](Counter(fallback_cells), reader.document(fallback / "stats.json"))
    fallback_failures = resource_failures(fallback_cells, goal["resourceLimits"])
    require("Exact:DP16KD" in fallback_failures and "Maximum:allCells" in fallback_failures, "FallbackResourceGate")
    require(not resource_failures(ram_cells, goal["resourceLimits"]), "CoreResourceBudget")
    run("route", "nextpnr", board, *ROUTE)
    routed = reader.document(board / "routed.json")
    mapped_board, routed_counts = fixture_mapping(reader.document(board / "mapped.json"),
                                                  reader.document(board / "stats.json"), routed, image)
    require(not resource_failures(mapped_board, goal["resourceLimits"]), "BoardResourceBudget")
    require(routed_counts["TRELLIS_COMB"] <= goal["resourceLimits"]["maximum"]["LUT4"]
            and not resource_failures(routed_counts, goal["resourceLimits"]), "RoutedResourceBudget")
    sdf = reader.read(board / "routed.sdf").decode()
    timing = timing_audit["routed_timing"](routed, sdf, profile)
    json_file(out / "timing-observations.json", timing)
    require(timing["minimumSetupSlackPs"] >= profile["timing"]["minimumSetupSlackPs"]
            and timing["minimumHoldSlackPs"] >= profile["timing"]["minimumHoldSlackPs"], "TimingGoal")
    controls = audit_controls(mapped, stats, rows, routed, sdf, profile)
    json_file(out / "mapped-trace.json", model)
    receipt = {"schema": "chdl.eda.m35-ram-proof.v1", "goalSha256": digest(goal_path),
               "boardSourceSha256": digest(board / "board.v"), "rowsPerTrace": len(rows),
               "actualRtlModelsPassed": 2, "mappedModelPassed": True, "initializedWords": len(image),
               "mappedGraphChecks": graph_checks, "coreCells": ram_cells, "boardMappedCells": mapped_board,
               "routedCells": routed_counts, "fallbackCells": fallback_cells, "fallbackRejected": fallback_failures,
               "timing": {key: value for key, value in timing.items() if key != "observations"},
               "timingObservations": len(timing["observations"]), "controls": controls,
               "applicability": {BOARD: "QualifiedNominalReadFirstBoundedBinary",
                                 "arty-a7-100-reve-xc7a100tcsg324-1": "OutsideSelectedRamProfile",
                                 "altera": "UnavailableQualifiedToolAndTarget",
                                 "sipeed": "UnavailableQualifiedToolAndTarget",
                                 "installedDP16KDSimulation": "BlackBoxIndependentBoundedModel"}}
    json_file(out / "receipt.json", receipt)
    json_file(out / "files.json", {p.relative_to(out).as_posix(): {"bytes": p.stat().st_size, "sha256": digest(p)}
                                  for p in sorted(out.rglob("*")) if p.is_file()})
    return receipt


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    print(json.dumps(verify(parser.parse_args().output), sort_keys=True))
