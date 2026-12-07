#!/usr/bin/env python3
"""Independent nominal timing audit of the selected routed ECP5 resource witness."""
from collections import Counter, defaultdict
from functools import cache
from pathlib import Path
import runpy
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "migration" / "verilog"))
sexpr = runpy.run_path(Path(__file__).with_name("verify-routed-timing.py"))["sexpr"]
EDGES = {"posedge", "negedge"}


def require(passes, code):
    if not passes:
        raise ValueError(code)


def unique(items, key):
    result = {}
    for item in items:
        name = key(item)
        require(name not in result, "DuplicateTimingEntry")
        result[name] = item
    return result


def triple(delay):
    require(len(delay) == 1, "DelayTuple")
    values = tuple(int(value) for value in delay[0].split(":"))
    require(len(values) == 3 and tuple(sorted(values)) == values, "DelayTuple")
    return values


def delay_range(record):
    require(len(record) == 5, "NativeDelayShape")
    rise, fall = map(triple, record[3:])
    require(min(rise[0], fall[0]) >= 0, "NegativePathDelay")
    return min(rise[0], fall[0]), max(rise[2], fall[2])


def routed_timing(netlist, native_sdf, profile, witness="ram"):
    """Cover both edges of all retained apertures in a fixed resource witness."""
    hard_cells = {"ram": ("DP16KD", 1), "dsp": ("MULT18X18D", 2)}
    hard_cell, expected_count = hard_cells[witness]
    timing = profile["timing"]
    require(not timing["generatedClocks"] and not timing["timingExceptions"], "UnsupportedClockScope")
    top = netlist["modules"]["top"]
    settings = top["settings"]
    require((settings["arch.name"], settings["arch.type"], settings["arch.package"], settings["arch.speed"])
            == ("ecp5", "lfe5u_45f", "CABGA381", "6"), "WrongRoutedDevice")
    cells, ports = top["cells"], top["ports"]
    kinds = Counter(cell["type"] for cell in cells.values())
    require(set(kinds) == {"TRELLIS_FF", "TRELLIS_COMB", hard_cell, "TRELLIS_IO", "DCCA", "GND", "VCC"}
            and all(kinds[key] == 1 for key in ("DCCA", "GND", "VCC"))
            and kinds[hard_cell] == expected_count, "UnsupportedRoutedCell")
    require(set(ports) == set(profile["designPins"]) and kinds["TRELLIS_IO"] == len(ports), "WrongPinSet")
    pins, drivers, sinks = {}, {}, {}
    for name, cell in cells.items():
        for port, bits in cell["connections"].items():
            if not bits:
                continue
            require(len(bits) == 1 and type(bits[0]) is int, "UnboundRoutedPin")
            node = f"{name}/{port}"
            pins[node] = net = bits[0]
            direction = cell["port_directions"][port]
            if direction == "input":
                sinks[node] = net
            elif direction == "output":
                require(net not in drivers, "MultipleRoutedDrivers")
                drivers[net] = node
            else:
                require(cell["type"] == "TRELLIS_IO" and port == "B" and direction == "inout", "UnknownInout")
    io = {}
    for port, expected in profile["designPins"].items():
        name, = [name for name, c in cells.items()
                 if c["type"] == "TRELLIS_IO" and c["connections"]["B"] == ports[port]["bits"]]
        io[port] = name
        cell = cells[name]
        require(cell["attributes"]["LOC"] == expected["site"] and cell["attributes"]["IO_TYPE"] == expected["standard"]
                and cell["parameters"]["DIR"] == ports[port]["direction"].upper(), "WrongPhysicalPin")
    require(len(set(io.values())) == len(ports) and ports["clk"]["direction"] == "input", "WrongPhysicalPin")
    require({row["port"] for row in profile["outputTimingExclusions"]
             if row["scope"] == "ExternalReceiverSetupHoldOnly"} == {port for port in ports if port != "clk"},
            "WrongOutputScope")

    tree = sexpr(native_sdf)
    require(tree[0] == "DELAYFILE", "NativeSdf")
    headers = [r for r in tree[1:] if r[0] != "CELL"]
    require(["TIMESCALE", "1ps"] in headers and ["DESIGN", "top"] in headers and ["PROGRAM", "nextpnr"] in headers,
            "NativeSdf")
    chunks = unique([r[1:] for r in tree[1:] if r[0] == "CELL"], lambda r: r[1][1] if len(r[1]) == 2 else "")
    require(set(chunks) == set(cells) | {""}, "RoutedTimingCellSet")
    links = {}
    require(chunks[""][:2] == [["CELLTYPE", "top"], ["INSTANCE"]], "NativeSdfTop")
    require(len(chunks[""]) == 3 and chunks[""][2][0] == "DELAY"
            and chunks[""][2][1][0] == "ABSOLUTE", "NativeSdfTop")
    for record in chunks[""][2][1][1:]:
        kind, start, end = record[:3]
        require(kind == "INTERCONNECT" and end in sinks and start == drivers.get(sinks[end]) and end not in links,
                "UnboundInterconnect")
        links[end] = (start, *delay_range(record))
    require(set(sinks) == set(links), "MissingInterconnect")

    root, = [name for name, c in cells.items() if c["type"] == "DCCA"]
    root_cell = cells[root]
    static_value = {f"{name}/F": int(c["type"] == "VCC") for name, c in cells.items() if c["type"] in {"VCC", "GND"}}
    covered_constants = set()
    enabled = not root_cell["connections"]["CE"]
    if witness == "dsp":
        ce = f"{root}/CE"
        enabled = ce in links and static_value.get(links[ce][0]) == 1
        covered_constants.add(ce)
    require(enabled and not root_cell["parameters"] and links[f"{root}/CLKI"][0] == f"{io['clk']}/O",
            "UnsupportedClockGate")
    # The input-to-buffer insertion is common to every launch and capture.
    common_clock = f"{root}/CLKO"
    endpoints, launches, combinational, static, covered_clocks = {}, {}, defaultdict(list), set(), set()
    unused_comb_sinks = set()
    for name, cell in cells.items():
        kind = cell["type"]
        declaration, instance, *sections = chunks[name]
        require(declaration == ["CELLTYPE", kind] and instance == ["INSTANCE", name], "NativeCellType")
        sections = unique(sections, lambda section: section[0])
        require(set(sections) <= {"DELAY", "TIMINGCHECK"}, "UnsupportedTimingSection")
        path_rows = sections.get("DELAY", ["DELAY", ["ABSOLUTE"]])[1]
        require(path_rows[0] == "ABSOLUTE" and all(row[0] == "IOPATH" for row in path_rows[1:]), "NativeCellDelay")
        paths = {key: delay_range(row) for key, row in unique(path_rows[1:], lambda r: tuple(r[1:3])).items()}
        checks = sections.get("TIMINGCHECK", [])[1:]
        if kind == "DCCA":
            require(paths == {("CLKI", "CLKO"): (0, 0)} and not checks, "NonIdealRootClock")
        elif kind == "TRELLIS_COMB":
            active = {port for port, bits in cell["connections"].items()
                      if bits and cell["port_directions"][port] == "input"}
            connected_outputs = {port for port, bits in cell["connections"].items()
                                 if bits and cell["port_directions"][port] == "output"}
            require(not checks and {end for _, end in paths} <= connected_outputs, "WrongCombinationalArcs")
            ordinary = active & {"A", "B", "C", "D"}
            mode = cell["parameters"].get("MODE", "LOGIC")
            require(mode in {"LOGIC", "CCU2"} and connected_outputs <= {"F", "FCO", "OFX"},
                    "UnsupportedLogicMode")
            for end in connected_outputs:
                required = active if end == "OFX" or mode == "CCU2" else ordinary
                require({src for src, dst in paths if dst == end} == required, "IncompleteCombinationalArcs")
            if not connected_outputs:
                unused_comb_sinks.update(f"{name}/{port}" for port in active)
            for (start, end), bounds in paths.items():
                target = f"{name}/{end}"
                require(target in pins and drivers.get(pins[target]) == target, "InvalidCombOutput")
                combinational[target].append((f"{name}/{start}", *bounds))
        elif kind == "MULT18X18D":
            params = {name: value.strip() for name, value in cell["parameters"].items()}
            require(params == {f"C{i}MUX": "0" for i in range(18)} and not checks, "UnsupportedDspPipeline")
            inputs = {f"{side}{i}" for side in "AB" for i in range(18)}
            outputs = {f"P{i}" for i in range(36)}
            constants = {"SIGNEDA", "SIGNEDB", "SOURCEA", "SOURCEB"}
            require({port for port, bits in cell["connections"].items() if bits} == inputs | outputs | constants
                    and set(paths) == {(start, end) for start in inputs for end in outputs}, "IncompleteDspArcs")
            for pin in constants:
                node = f"{name}/{pin}"
                require(links[node][0] in static_value, "DynamicDspMode")
                covered_constants.add(node)
            require(all(static_value[links[f"{name}/{pin}"][0]] == 0 for pin in ("SOURCEA", "SOURCEB"))
                    and static_value[links[f"{name}/SIGNEDA"][0]] == static_value[links[f"{name}/SIGNEDB"][0]],
                    "UnsupportedDspMode")
            for (start, end), bounds in paths.items():
                combinational[f"{name}/{end}"].append((f"{name}/{start}", *bounds))
        elif kind in {"TRELLIS_FF", "DP16KD"}:
            params = {key: value.strip() for key, value in cell["parameters"].items()}
            if kind == "TRELLIS_FF":
                modes = {"LSR_OVER_CE"} if witness == "ram" else {"LSR_OVER_CE", "ASYNC"}
                enables = {"1"} if witness == "ram" else {"1", "CE"}
                require(params["CLKMUX"] == "CLK" and params["GSR"] == "DISABLED"
                        and params["SD"] in {"0", "1"} and params["CEMUX"] in enables
                        and params.get("SRMODE", "LSR_OVER_CE") in modes
                        and params["LSRMUX"] in {"LSR", "INV"}, "UnsupportedSequentialMode")
                clock, outputs = "CLK", {"Q"}
                applicable = {"DI" if params["SD"] == "1" else "M"}
                if params["CEMUX"] == "CE":
                    applicable.add("CE")
                if witness == "dsp" and cell["connections"]["LSR"]:
                    applicable.add("LSR")
            else:
                require(all(params[key] == expected for key, expected in {
                    "CLKAMUX": "CLKA", "REGMODE_A": "NOREG", "RESETMODE": "SYNC", "DATA_WIDTH_A": "0"*27+"10010",
                    "WRITEMODE_A": "READBEFOREWRITE", "GSR": "DISABLED",
                }.items()), "UnsupportedRamTimingMode")
                clock, outputs = "CLKA", {f"DOA{i}" for i in range(18)}
                applicable = {"WEA", "CEA", "RSTA"} | {f"ADA{i}" for i in (*range(2), *range(4, 14))}
                applicable.update(f"DIA{i}" for i in range(18))
                require(all(not bits for port, bits in cell["connections"].items()
                            if cell["port_directions"][port] == "input" and
                            port not in applicable | {clock, "OCEA", "CSA0", "CSA1", "CSA2", "ADA2", "ADA3"}),
                        "UnexpectedActiveRamPort")
            require(links[f"{name}/{clock}"] == (common_clock, 0, 0), "WrongClockSink")
            covered_clocks.add(f"{name}/{clock}")
            for port in outputs:
                launches[f"{name}/{port}"] = paths[clock, port]
            active = {port for port, bits in cell["connections"].items()
                      if bits and cell["port_directions"][port] == "input"} - {clock}
            require(active <= applicable and (kind != "TRELLIS_FF" or active == applicable), "UnexpectedCaptureInput")
            if kind == "DP16KD":
                require(all(params.get(f"{port}MUX") in {"0", "1"} for port in applicable - active),
                        "UnaccountedRamInput")
            apertures = defaultdict(dict)
            for record in checks:
                check, data, capture, setup, hold = record
                require(check == "SETUPHOLD" and capture == ["posedge", clock] and len(data) == 2
                        and data[0] in EDGES and data[1] in active and data[0] not in apertures[data[1]],
                        "UnexpectedAperture")
                apertures[data[1]][data[0]] = (triple(setup)[2], triple(hold)[2])
            require(set(apertures) == active and all(set(edges) == EDGES for edges in apertures.values()),
                    "MissingAperture")
            for port, edges in apertures.items():
                endpoints[f"{name}/{port}"] = kind, edges
        else:
            require(not paths and not checks, "UnexpectedStaticTimingModel")
            if kind in {"GND", "VCC"}:
                static.add(f"{name}/F")

    require({end for end, (start, *_) in links.items() if start == common_clock} == covered_clocks,
            "IncompleteClockSinks")
    used_links = set()
    used_comb = set()

    visiting = set()

    @cache
    def arrival(node):
        require(node not in visiting, "TimingCycle")
        if node in launches:
            low, high = launches[node]
            return low, high, (node,), (node,)
        if node in static:
            return None
        if node in links:
            used_links.add(node)
            previous = [links[node]]
        else:
            require(node in combinational, "UnmodeledPath")
            used_comb.add(node)
            previous = combinational[node]
        rows = []
        visiting.add(node)
        try:
            for source, lo, hi in previous:
                bounds = arrival(source)
                if bounds is not None:
                    rows.append((bounds[0] + lo, bounds[1] + hi, (*bounds[2], node), (*bounds[3], node)))
        finally:
            visiting.remove(node)
        if not rows:
            return None
        shortest = min(rows, key=lambda row: (row[0], row[2]))
        longest = max(rows, key=lambda row: (row[1], row[3]))
        return shortest[0], longest[1], shortest[2], longest[3]

    # Validate that the exact externally observed outputs are driven by the same
    # covered root. Their receiver setup/hold is outside the frozen fixture.
    for port in profile["outputTimingExclusions"]:
        require(arrival(f"{io[port['port']]}/I") is not None, "UndrivenObservation")
    observations = []
    for node, (kind, apertures) in sorted(endpoints.items()):
        bounds = arrival(node)
        require(bounds is not None, "UnmodeledCapture")
        earliest, latest, short, long = bounds
        for edge, (setup, hold) in sorted(apertures.items()):
            observations.append(dict(endpoint=node, cellType=kind, edge=edge,
                                     setupPs=setup, holdPs=hold, earliestPs=earliest, latestPs=latest,
                                     setupSlackPs=timing["periodPs"] - timing["setupUncertaintyPs"] - setup - latest,
                                     holdSlackPs=earliest - timing["holdUncertaintyPs"] - hold,
                                     shortestPath=short, longestPath=long))
    for node in unused_comb_sinks:
        arrival(node)
    require(set(links) <= used_links | covered_clocks | covered_constants | {f"{root}/CLKI"},
            "UncoveredRoutedDataSink")
    require(bool(observations), "NoTimingObservations")
    return dict(observations=observations, endpoints=len(endpoints), clockSinks=len(covered_clocks),
                interconnects=len(links), evaluatedLogicOutputs=len(used_comb),
                commonInputInsertionPs=links[f"{root}/CLKI"][1:],
                minimumSetupSlackPs=min(r["setupSlackPs"] for r in observations),
                minimumHoldSlackPs=min(r["holdSlackPs"] for r in observations))
