"""Read and validate the memory-mapping data used by the RAM resource verifier."""

import collections

import hashlib

import itertools

import json

import stat

import time

MIB = 1048576

CAPS = {"DP16KD": 1, "LUT4": 128, "TRELLIS_FF": 64, "CCU2C": 16,
        "PFUMX": 128, "L6MUX21": 64, "VLO": 1, "VHI": 1}

MODES = {"ReadFirst": "READBEFOREWRITE", "WriteFirst": "WRITETHROUGH", "NoChange": "NORMAL"}

class AuditError(Exception):
    pass

def require(condition, code):
    if not condition:
        raise AuditError(code)

def sha(data):
    return hashlib.sha256(data).hexdigest()

def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "DuplicateJsonKey")
        result[key] = value
    return result

def loads(data):
    return json.loads(data, object_pairs_hook=unique,
                      parse_constant=lambda _: (_ for _ in ()).throw(AuditError("JsonConstant")))

def image():
    # Independently authored mathematical goal; never derived from a DUT value.
    return [format(5 if a == 0 else 9 if a == 1 else ((a * 37) ^ 0x15555) & 0x3ffff, "018b")
            for a in range(1024)]

def one(rows, code):
    require(len(rows) == 1, code)
    return rows[0]

class Reader:
    def __init__(self, repo, evidence, recorded_root=None):
        self.repo, self.evidence = repo, evidence
        self.recorded_root = recorded_root
        self.inputs = {}
        self.paths = {}
        self.started = time.monotonic()

    def check(self):
        require(time.monotonic() - self.started < 90, "AuditDeadline")

    def logical(self, path):
        try:
            return "@repo/" + str(path.relative_to(self.repo))
        except ValueError:
            try:
                return "@evidence/" + str(path.relative_to(self.evidence))
            except ValueError:
                require(self.recorded_root is not None, "InputOutsideDeclaredRoots")
                return "@recorded/" + str(path.relative_to(self.recorded_root))

    def regular(self, path, cap):
        self.check()
        info = path.lstat()
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_size <= cap,
                "RegularBoundedInput")
        return info.st_size

    def bind(self, path, cap):
        size = self.regular(path, cap)
        digest = hashlib.sha256()
        with path.open("rb") as stream:
            while block := stream.read(65536):
                self.check()
                digest.update(block)
        require(self.regular(path, cap) == size, "ChangedInput")
        row = {"path": self.logical(path), "bytes": size, "sha256": digest.hexdigest()}
        prior = self.inputs.setdefault(row["path"], row)
        require(prior == row, "ChangedInput")
        self.paths[row["path"]] = path
        return row

    def read(self, path, cap=2 * MIB):
        row = self.bind(path, cap)
        data = path.read_bytes()
        require(len(data) == row["bytes"] and sha(data) == row["sha256"], "ChangedInput")
        return data

    def document(self, path, cap=2 * MIB):
        return loads(self.read(path, cap))

def counts_and_stats(counts, stats):
    rows = [v for k, v in stats["modules"].items() if k.lstrip("\\") == "chdl_m16_memory"]
    require(len(rows) == 1, "StatisticsTop")
    for row in rows + ([stats["design"]] if "design" in stats else []):
        require(row["num_cells_by_type"] == dict(counts) and row["num_cells"] == sum(counts.values()), "StatisticsCounts")
        require(row["num_memories"] == row["num_processes"] == 0, "ResidualMemory")

def graph_goal(document, stats, mode, words):
    modules = document["modules"]
    top = modules["chdl_m16_memory"]
    require(modules["DP16KD"]["attributes"].get("blackbox") in (1, "00000000000000000000000000000001"), "PrimitiveShadow")
    library = modules["DP16KD"]
    require(not library.get("processes") and not library.get("memories") and
            not any(c == "1" for c in str(library["attributes"].get("whitebox", "0"))), "PrimitiveShadow")
    # Pinned Yosys normalizes the installed black-box output declarations into
    # exactly one width-one constant-Z buffer per library output. These are
    # declaration placeholders, never a behavioral RAM implementation.
    outputs = {one(row["bits"], "LibraryOutput") for row in library["ports"].values() if row["direction"] == "output"}
    normalized = set()
    require(len(outputs) == len(library["cells"]) == 36, "PrimitiveShadow")
    for cell in library["cells"].values():
        require(cell["type"] == "$buf" and cell["parameters"] == {"WIDTH": "00000000000000000000000000000001"}
                and cell["port_directions"] == {"A": "input", "Y": "output"}
                and cell["connections"]["A"] == ["z"], "PrimitiveShadow")
        bit = one(cell["connections"]["Y"], "LibraryBufferOutput")
        require(bit in outputs and bit not in normalized and set(cell["connections"]) == {"A", "Y"}, "PrimitiveShadow")
        normalized.add(bit)
    require(normalized == outputs, "PrimitiveShadow")
    counts = collections.Counter(c["type"] for c in top["cells"].values())
    counts_and_stats(counts, stats)
    require(counts.get("DP16KD") == 1 and sum(counts.values()) <= 512 and all(k in CAPS and v <= CAPS[k] for k, v in counts.items()), "ResourceGoal")
    # The three authentic positives use only a black-box RAM and LUT4 control cones.
    require(set(counts) <= {"DP16KD", "LUT4"}, "AuditConeSubset")
    ram = one([c for c in top["cells"].values() if c["type"] == "DP16KD"], "PrimitiveCount")
    params, pins = ram["parameters"], ram["connections"]
    require(int(params["DATA_WIDTH_A"], 2) == int(params["DATA_WIDTH_B"], 2) == 18, "Geometry")
    require(params["REGMODE_A"] == params["REGMODE_B"] == "NOREG" and params["RESETMODE"] == params["ASYNC_RESET_RELEASE"] == "SYNC", "MemoryLatencyReset")
    require(params["WRITEMODE_A"] == MODES[mode], "MemoryMode")
    require(params["CSDECODE_A"] == params["CSDECODE_B"] == "0b000", "ChipSelectMode")
    for k, v in params.items():
        if k.endswith("MUX"):
            require(v.rstrip() == k[:-3], "PinNormalization")
    for group in range(64):
        bits = params["INITVAL_%02X" % group]
        expected = "".join("00" + words[a] for a in range(group * 16 + 15, group * 16 - 1, -1))
        require(bits == expected, "InitializationBits")
    ports = top["ports"]
    widths = {"clk": 1, "reset": 1, "enable": 1, "write": 1, "address": 10, "write_data": 18, "read_data": 18}
    require(set(ports) == set(widths), "RootPorts")
    atoms, drivers = {}, {}
    for name, width in widths.items():
        require(len(ports[name]["bits"]) == width and ports[name]["direction"] == ("output" if name == "read_data" else "input"), "RootPortShape")
        if name != "read_data":
            for i, bit in enumerate(ports[name]["bits"]):
                require(isinstance(bit, int) and bit not in atoms, "AliasedRootInput")
                atoms[bit] = name + ":" + str(i)
    for i in range(18):
        bit = one(pins["DOA" + str(i)], "MemoryOutputPin")
        require(isinstance(bit, int) and bit not in atoms, "MemoryOutputDriver")
        atoms[bit] = "q:" + str(i)
    for cell in top["cells"].values():
        if cell["type"] != "LUT4":
            continue
        bit = one(cell["connections"]["Z"], "LutOutput")
        require(bit not in drivers and bit not in atoms, "MultipleDriver")
        drivers[bit] = cell

    def support(bit, active=frozenset()):
        if bit in ("0", "1"):
            return set()
        require(bit not in active, "ConeCycle")
        if bit in atoms:
            return {atoms[bit]}
        require(bit in drivers, "UnknownActiveBit")
        cell = drivers[bit]
        result = set().union(*(support(one(cell["connections"][p], "LutPin"), active | {bit}) for p in "ABCD"))
        require(len(result) <= 8, "TruthTableSupport")
        return result

    def value(bit, assignment):
        if bit in ("0", "1"):
            return int(bit)
        if bit in atoms:
            return assignment[atoms[bit]]
        cell = drivers[bit]
        index = sum(value(one(cell["connections"][p], "LutPin"), assignment) << i for i, p in enumerate("ABCD"))
        return int(cell["parameters"]["INIT"], 2) >> index & 1

    checked = 0
    def prove(bit, required_names, expected, code):
        nonlocal checked
        names = sorted(support(bit) | set(required_names))
        require(len(names) <= 8, "TruthTableSupport")
        for row in itertools.product((0, 1), repeat=len(names)):
            assignment = dict(zip(names, row))
            require(value(bit, assignment) == expected(assignment), code)
        checked += 1

    def pin(name):
        return one(pins[name], "MemoryPin")

    def same(bit, name, code):
        prove(bit, [name], lambda a: a[name], code)

    same(pin("CLKA"), "clk:0", "Clock")
    same(pin("RSTA"), "reset:0", "Reset")
    # Compare effective enable/write predicates in all binary control combinations.
    def masked(bit, expected, code):
        nonlocal checked
        names = sorted(support(bit) | {"reset:0", "enable:0", "write:0"})
        for row in itertools.product((0, 1), repeat=len(names)):
            a = dict(zip(names, row))
            require((not a["reset:0"] and value(bit, a)) == expected(a), code)
        checked += 1
    masked(pin("CEA"), lambda a: bool(not a["reset:0"] and a["enable:0"]), "CommonEnable")
    def active_write(a): return bool(not a["reset:0"] and a["enable:0"] and a["write:0"])
    # WEA and byte lanes matter only on an enabled nonreset access.
    for name in ("WEA", "ADA0", "ADA1"):
        names = sorted(support(pin(name)) | {"reset:0", "enable:0", "write:0"})
        for row in itertools.product((0, 1), repeat=len(names)):
            a = dict(zip(names, row))
            if name == "WEA":
                require(bool(not a["reset:0"] and a["enable:0"] and value(pin(name), a)) == active_write(a), "WriteEnable")
            elif active_write(a):
                require(value(pin(name), a) == 1, "ByteEnable")
        checked += 1
    prove(pin("OCEA"), [], lambda _: 1, "OutputEnable")
    for i in range(3): prove(pin("CSA" + str(i)), [], lambda _: 0, "ChipSelect")
    for i in range(10): same(pin("ADA" + str(i + 4)), "address:" + str(i), "AddressOrder")
    for i in (2, 3): prove(pin("ADA" + str(i)), [], lambda _: 0, "AddressAlignment")
    for i in range(18):
        same(pin("DIA" + str(i)), "write_data:" + str(i), "DataOrder")
        same(ports["read_data"]["bits"][i], "q:" + str(i), "OutputOrderOrLatency")
    prove(pin("CEB"), [], lambda _: 0, "InactivePortB")
    require(checked == 59, "EndpointCount")
    return dict(counts), checked

def stream_fallback(path, reader):
    """Strict pinned Yosys JSON writer layout; retain one <=64 KiB cell only."""
    reader.bind(path, 64 * MIB)
    top = cells = False
    buffer = []
    size = 0
    counts = collections.Counter()
    found = False
    with path.open("rb") as stream:
        while line := stream.readline(65537):
            reader.check()
            require(len(line) <= 65536, "FallbackLineLimit")
            if line == b'    "chdl_m16_memory": {\n':
                require(not found, "DuplicateTop")
                top = found = True
            elif top and line == b'      "cells": {\n':
                cells = True
            elif cells and not buffer and line.startswith(b'        "') and line.rstrip().endswith(b'{'):
                buffer = [line]
                size = len(line)
            elif buffer:
                size += len(line)
                require(size <= 65536, "FallbackCellLimit")
                buffer.append(line)
                if line in (b"        },\n", b"        }\n"):
                    raw = b"".join(buffer).strip().rstrip(b",")
                    cell = one(list(loads(b"{" + raw + b"}").values()), "FallbackCellShape")
                    kind = cell["type"]
                    require(kind in CAPS and sum(counts.values()) < 100000, "FallbackCellKindOrCount")
                    counts[kind] += 1
                    buffer, size = [], 0
            elif cells and line in (b"      },\n", b"      }\n"):
                cells = False
            elif top and line in (b"    },\n", b"    }\n"):
                top = False
    require(found and not buffer and not cells and sum(counts.values()) > 512, "FallbackIncomplete")
    return dict(counts)
