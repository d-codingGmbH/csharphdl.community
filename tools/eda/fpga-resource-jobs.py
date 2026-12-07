#!/usr/bin/env python3
"""Local preflight and lifecycle for the exact, software-only FPGA resource jobs."""
import argparse
from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import runpy
import stat
import sys
import time
import uuid

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
POLICY_PATH = ROOT / "specs/eda/m35/resource-jobs-v1.json"
STORE_MARKER = "chdl.eda.fpga-resource-owned-store.v1"
DIGEST = re.compile(r"[0-9a-f]{64}")
JOB_ID = re.compile(r"[0-9a-f]{32}")
KEY = re.compile(r"[A-Za-z0-9_.-]{8,96}")
MAX_CONTROL_BYTES = 65536


class Refused(ValueError):
    pass


def check(value, code):
    if not value:
        raise Refused(code)


def canonical(document):
    return json.dumps(document, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")


def identity(document):
    return hashlib.sha256(canonical(document)).hexdigest()


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read(path):
    def pairs(fields):
        value = dict(fields)
        check(len(fields) == len(value), "DuplicateField")
        return value

    with path.open("rb") as stream:
        data = stream.read(MAX_CONTROL_BYTES + 1)
    check(len(data) <= MAX_CONTROL_BYTES, "ControlDocumentLimit")
    def invalid_number(_):
        raise Refused("InvalidNumber")

    return json.loads(data, object_pairs_hook=pairs, parse_constant=invalid_number)


def atomic(path, document):
    private = path.with_name(f".write-{uuid.uuid4().hex}")
    try:
        with private.open("xb") as stream:
            stream.write(canonical(document) + b"\n")
        private.replace(path)
    finally:
        private.unlink(missing_ok=True)


def verify_file(path, hash_value, changed, size=None, missing=None):
    check(path.is_file(), missing or changed)
    check((size is None or path.stat().st_size == size) and digest(path) == hash_value, changed)


def reference(entry, changed, missing=None):
    path = ROOT / entry["path"]
    verify_file(path, entry["sha256"], changed, entry["bytes"], missing)
    return path


def model_projection(path, code):
    full = ROOT / path
    check(full.is_file(), code)
    return {"role": full.name, "sha256": digest(full)}


def stage_roster():
    names = ("verify-resource-contract.py", "verify-resource-ram.py", "verify-resource-dsp.py",
             "verify-resource-timing.py", "verify-routed-timing.py", "verify-opensta.py", "fpga-resource-jobs.py")
    scripts = [f"tools/eda/{name}" for name in names]
    scripts += ["tools/native/m16-independent-mapping.py",
                "tools/migration/verilog/migration/process.py", "tools/migration/verilog/migration/_process_guardian.py"]
    return [model_projection(path, "MissingRuntimeAdapter") for path in scripts]


class Catalog:
    def __init__(self):
        self.policy = read(POLICY_PATH)
        self.goals = read(ROOT / "specs/eda/m35/resource-goals-v1.json")
        indexes = read(ROOT / "specs/eda/m35/profiles/index-v1.json")
        self.profiles = {name: read(reference(entry, "StaleBoardProfile")) for name, entry in indexes["profiles"].items()}
        self.board = next(name for name, row in self.profiles.items() if row["part"] == "LFE5U-45F-6BG381C")
        self.ip = read(reference(self.profiles[self.board]["ipBindings"], "StaleBinding", "MissingModel"))["roles"]
        self.toolset = {k: v["sha256"] for k, v in self.goals["toolRoles"].items()}
        self.simulators = read(ROOT / "specs/native/async-register-reset/qualification-tools-v1.json")["tools"]
        for name in ("iverilog", "vvp"):
            self.toolset[name] = self.simulators[name]["sha256"]
        self.toolset["python"] = self.policy["host"]["pythonLaunchSha256"]
        profile = self.goals["profiles"][self.board]
        self.constraints = {name: profile[name]["sha256"] for name in ("pinConstraints", "rootConstraints")}
        self.constraints["timing"] = identity(profile["timing"])
        self.tuples = {}
        runtime = stage_roster()
        for name, selected in self.policy["workloads"].items():
            goal = self.goals["workloads"][name]
            role = self.ip[selected["bindingId"]]
            models = [model_projection(path, "MissingModel") for path in selected["simulationInputs"]]
            receipt = read(ROOT / f"specs/eda/m35/{selected['witness']}-qualification-v1.json")
            wrapper = model_projection(selected["workloadFile"], "MissingModel")
            check(wrapper["sha256"] == receipt["boardSourceSha256"], "StaleOptions")
            if selected["witness"] == "dsp":
                check(models[-1]["sha256"] == receipt["modelSha256"], "StaleModels")
            bound = {"profileId": self.board, "device": profile["device"], "operation": name,
                     "toolRelease": profile["suite"], "toolsSha256": identity(self.toolset),
                     "constraintsSha256": identity(self.constraints), "modelsSha256": identity(models),
                     "optionsSha256": identity({"policy": self.policy, "goal": goal, "runtime": runtime,
                                                "wrapper": wrapper}),
                     "bindingId": selected["bindingId"], "resources": goal["resourceLimits"],
                     "simulation": {"modelKind": role["simulation"]["modelKind"], "inputs": models,
                                    "vendorPrimitiveModel": role["simulation"]["vendorPrimitiveModel"]},
                     "synthesis": {"cellTypes": role["synthesis"]["cells"],
                                   "models": [entry["sha256"] for entry in role["synthesis"]["files"]]},
                     "stages": selected["nativeStages"], "minWorkBytes": selected["minimumWorkBytes"],
                     "estimatedWallMs": selected["estimatedWallMs"],
                     "slotKey": self.policy["slotKey"], "vendorLicenseSlots": 0}
            self.tuples[name] = bound
        self.document = {"schema": self.policy["catalogSchema"], "availability": self.policy["availableAt"],
                         "profiles": [{"profileId": name, "device": row["part"],
                                       "reference": row["operations"]["reference"],
                                       "localOperations": list(self.tuples) if name == self.board else [],
                                       "unsupported": "GeneratedClocksDynamicGatesAndProgramming"}
                                      for name, row in sorted(self.profiles.items())],
                         "tuples": list(self.tuples.values()), "unavailable": indexes["deferred"],
                         "tools": self.toolset, "constraints": self.constraints,
                         "operations": self.policy["operations"], "lifecycle": self.policy["lifecycle"],
                         "metrics": self.policy["metrics"], "limits": self.goals["boundedJobs"],
                         "jobWallMs": self.policy["jobWallMs"], "localSlots": self.policy["slotCapacity"],
                         "resume": self.policy["resume"], "retry": self.policy["retry"]}
        self.catalog_hash = identity(self.document)

    def plan(self, request):
        required = {"schema", "profileId", "device", "operation", "toolRelease", "catalogSha256", "optionsSha256",
                    "modelsSha256", "constraintsSha256", "toolsSha256", "license", "maxWorkBytes"}
        check(isinstance(request, dict) and set(request) == required and
              request["schema"] == self.policy["requestSchema"], "RequestSchema")
        operation = request["operation"]
        check(isinstance(operation, str) and operation in self.tuples, "UnsupportedTuple")
        entry = self.tuples[operation]
        check(all(request[k] == entry[k] for k in ("profileId", "device")), "UnsupportedTuple")
        check(request["toolRelease"] == entry["toolRelease"] and request["toolsSha256"] == entry["toolsSha256"], "StaleTools")
        check(request["constraintsSha256"] == entry["constraintsSha256"], "StaleConstraints")
        check(request["modelsSha256"] is not None, "MissingModel")
        check(request["modelsSha256"] == entry["modelsSha256"], "StaleModels")
        check(request["catalogSha256"] == self.catalog_hash and request["optionsSha256"] == entry["optionsSha256"],
              "StaleOptions")
        policy = self.policy
        license_request = request["license"]
        check(isinstance(license_request, dict) and set(license_request) == {"acknowledgedNotices", "slotKey"}
              and license_request["acknowledgedNotices"] is True and license_request["slotKey"] == policy["slotKey"],
              "MissingLicense")
        cap = request["maxWorkBytes"]
        check(type(cap) is int and entry["minWorkBytes"] <= cap <= self.goals["boundedJobs"]["maxOwnedWorkBytesPerJob"],
              "WorkBudget")
        self.preflight(operation)
        result = {"schema": policy["planSchema"], "catalogSha256": self.catalog_hash,
                  "requestSha256": identity(request), "tuple": {key: entry[key] for key in
                      ("profileId", "device", "operation", "toolRelease", "optionsSha256", "modelsSha256",
                       "constraintsSha256", "toolsSha256", "bindingId", "slotKey")},
                  "estimate": {"wallMs": entry["estimatedWallMs"], "stageCeilingMs": self.goals["boundedJobs"]["stageTimeoutMs"],
                               "workspaceReservationBytes": cap, "nativeStages": entry["stages"]},
                  "jobLimits": {"wallMs": policy["jobWallMs"],
                                "confirmedTerminationMs": self.goals["boundedJobs"]["confirmedTerminationMs"],
                                "parallelJobs": policy["parallelJobs"], "localSlots": policy["slotCapacity"],
                                "vendorLicenseSlots": entry["vendorLicenseSlots"]}}
        return {**result, "planSha256": identity(result)}

    def preflight(self, operation):
        python = self.policy["host"]
        check((platform.system(), platform.machine(), platform.python_version()) ==
              (python["os"], python["architecture"], python["pythonVersion"]), "UnsupportedHost")
        verify_file(Path(sys.executable), python["pythonLaunchSha256"], "StaleTools")
        for bound in self.goals["toolRoles"].values():
            reference(bound, "StaleTools")
        for key in ("iverilog", "vvp"):
            install = ROOT / "artifacts/toolchains/hdl/icarus-13.0/icarus-verilog/13.0/bin" / key
            row = self.simulators[key]
            verify_file(install, row["sha256"], "StaleTools")
            for relative, expected in row["companions"].items():
                verify_file(install.parent / relative, expected, "StaleTools")
        profile = self.goals["profiles"][self.board]
        for name in ("pinConstraints", "rootConstraints"):
            reference(profile[name], "StaleConstraints")
        reference(self.goals["workloads"][operation]["source"], "StaleSource")
        selected = self.policy["workloads"][operation]
        ip = self.ip[selected["bindingId"]]
        for key in ("model", "oracle"):
            reference(ip["simulation"][key], "StaleModels", "MissingModel")
        for role in ip["synthesis"]["files"]:
            reference(role, "StaleModels", "MissingModel")
        suite = (ROOT / self.goals["toolRoles"]["yosys"]["path"]).parents[1]
        for file, sha in self.policy["licenseNoticeFiles"].items():
            verify_file(suite / file, sha, "MissingLicense")


class Store:
    def __init__(self, path, policy):
        artifacts = ROOT / "artifacts"
        self.path = path.absolute()
        check(self.path != artifacts and self.path.is_relative_to(artifacts) and
              self.path.resolve() == self.path, "OwnedStorePath")
        self.policy = policy

    def initialize(self):
        if not self.path.exists():
            try:
                self.path.mkdir()
            except FileExistsError:
                pass
        check(self.path.is_dir() and self.path.resolve() == self.path, "OwnedStorePath")

    @contextmanager
    def lock(self, name, busy="ResourceBusy"):
        path = self.path / name
        fd = os.open(path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
        try:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as error:
                raise Refused(busy) from error
            yield
        finally:
            os.close(fd)

    def store_access(self, create=False):
        if create:
            self.initialize()
        check(self.path.is_dir(), "NoOwnedStore")
        marker = self.path / "owner.json"
        if create and not marker.exists():
            with self.lock(".format", busy="StoreBusy"):
                if not marker.exists():
                    check(set(p.name for p in self.path.iterdir()) == {".format"}, "UnownedStore")
                    atomic(marker, {"schema": STORE_MARKER})
        check(not marker.is_symlink() and marker.is_file() and read(marker) == {"schema": STORE_MARKER}, "UnownedStore")

    def record(self, job):
        check(isinstance(job, str) and JOB_ID.fullmatch(job), "JobId")
        path = self.path / job
        check(path.is_dir() and not path.is_symlink(), "UnknownJob")
        file = path / "status.json"
        check(file.is_file() and not file.is_symlink(), "UnknownJob")
        data = read(file)
        check(data["jobId"] == job and data["schema"] == self.policy["statusSchema"], "ChangedJob")
        return path, data

    def watch(self, job, cancel=False):
        self.store_access()
        path, data = self.record(job)
        if cancel and data["lifecycle"] == "Running":
            request = path / "cancel"
            try:
                fd = os.open(request, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
            except FileExistsError:
                pass
            else:
                os.close(fd)
            data["cancelRequested"] = True
        data["cancelRequested"] |= (path / "cancel").exists()
        return data

    def run(self, plan, key, expected, previous=None):
        check(isinstance(key, str) and KEY.fullmatch(key), "IdempotencyKey")
        check(expected == plan["planSha256"], "StalePlan")
        self.store_access(create=True)
        with self.lock(ROOT / "artifacts/.fpga-resource-slot.lock"):
            policy = self.policy
            jobs = sorted(p.name for p in self.path.iterdir() if JOB_ID.fullmatch(p.name))
            key_hash = identity(key)
            retained = []
            for job in jobs:
                path, data = self.record(job)
                if data["lifecycle"] == "Running":
                    # The execution slot was acquired afresh. A persisted running
                    # record no longer owns it. Never replay that attempt.
                    data.update(lifecycle="Interrupted", code="OwnerLostNoResume")
                    atomic(path / "status.json", data)
                if data["keySha256"] == key_hash:
                    check(data["planSha256"] == expected and data["previousJobId"] == previous, "IdempotencyConflict")
                    return data
                retained.append(data)
            if previous is not None:
                _, prior = self.record(previous)
                check(prior["planSha256"] == expected and prior["lifecycle"] != "Running", "RetryIdentity")
            reserve = plan["estimate"]["workspaceReservationBytes"]
            check(len(retained) < policy["maxAttempts"], "RetentionLimit")
            check(sum(r["reservedWorkBytes"] for r in retained) + reserve <= policy["storeBytes"], "StoreBudget")
            job = uuid.uuid4().hex
            path = self.path / job
            path.mkdir()
            status = {"schema": policy["statusSchema"], "jobId": job, "attemptId": uuid.uuid4().hex,
                      "previousJobId": previous, "keySha256": key_hash, "planSha256": expected,
                      "tuple": plan["tuple"], "reservedWorkBytes": reserve, "nativeWorkerLaunches": 0,
                      "lifecycle": "Running", "code": "Admitted", "cancelRequested": False, "actualStages": [],
                      "estimate": plan["estimate"]}
            atomic(path / "plan.json", plan)
            atomic(path / "status.json", status)
            return self.execute_holding_slot(path, status)

    def execute_holding_slot(self, path, status):
        selected = self.policy["workloads"][status["tuple"]["operation"]]
        clock = time.monotonic()
        control = Control(path, status, clock + self.policy["jobWallMs"] / 1000)
        lifecycle, code = "Failed", "QualificationFailed"
        try:
            checked = runpy.run_path(ROOT / selected["runner"])["verify"](path / "work", control)
            expected = read(ROOT / f"specs/eda/m35/{selected['witness']}-qualification-v1.json")
            check(canonical(checked) == canonical(expected) and status["nativeWorkerLaunches"] == selected["nativeStages"],
                  "ChangedQualificationResult")
            if control.is_set():
                lifecycle, code = control.stop_outcome()
            else:
                lifecycle, code = "Completed", "Qualified"
                status["qualificationSha256"] = identity(checked)
                status["observed"] = {"resources": checked["routedCells"], "timing": checked["timing"],
                                      "traceRows": checked["rowsPerTrace"]}
        except (ValueError, KeyError, TypeError, OSError, RuntimeError) as error:
            if control.is_set():
                lifecycle, code = control.stop_outcome()
            elif getattr(error, "code", None) in {"TOOL_NONZERO_EXIT", "TOOL_DEADLINE", "TOOL_STDOUT_CAP", "TOOL_STDERR_CAP"}:
                code = error.code
            if lifecycle == "Failed":
                atomic(path / "failure.json", {"exception": type(error).__name__, "stageCode": getattr(error, "code", None)})
        status.update(lifecycle=lifecycle, code=code, cancelRequested=(path / "cancel").exists(),
                      elapsedMs=int((time.monotonic() - clock) * 1000),
                      retainedWorkBytes=control.work_bytes())
        atomic(path / "status.json", status)
        return status


class Control:
    def __init__(self, path, status, deadline):
        self.path, self.status, self.deadline = path, status, deadline
        self.work_limited = False

    def work_bytes(self):
        size = 0
        for file in (self.path / "work").rglob("*"):
            try:
                entry = file.stat(follow_symlinks=False)
            except FileNotFoundError:
                # Compiler scratch files can disappear while a native stage is active.
                continue
            if stat.S_ISREG(entry.st_mode):
                size += entry.st_size
        return size

    def is_set(self):
        self.work_limited = self.work_limited or self.work_bytes() > self.status["reservedWorkBytes"]
        return (self.path / "cancel").exists() or self.work_limited or time.monotonic() >= self.deadline

    def stop_outcome(self):
        if (self.path / "cancel").exists():
            return "Cancelled", "OwnedCancelled"
        return "Failed", "WorkBudgetExceeded" if self.work_limited else "JobDeadlineExceeded"

    def stage_finished(self, stage):
        self.status["nativeWorkerLaunches"] += int(stage["failure"] not in {"CANCELLED_BEFORE_START", "TOOL_START_FAILED"})
        self.status["actualStages"].append({key: stage[key] for key in
            ("stage", "job", "tool", "exit", "elapsedMs", "stdoutBytes", "stderrBytes", "failure")})
        atomic(self.path / "status.json", self.status)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("catalog", "plan", "run", "status", "cancel", "resume"))
    parser.add_argument("--store", type=Path)
    parser.add_argument("--request", type=Path)
    parser.add_argument("--plan-sha256")
    parser.add_argument("--key")
    parser.add_argument("--job")
    parser.add_argument("--previous")
    args = parser.parse_args()
    try:
        fields = {name for name in ("store", "request", "plan_sha256", "key", "job", "previous")
                  if getattr(args, name) is not None}
        expected = {"catalog": set(), "plan": {"request"}, "run": {"store", "request", "plan_sha256", "key"},
                    "status": {"store", "job"}, "cancel": {"store", "job"}, "resume": {"store", "job"}}[args.operation]
        check(fields == expected or args.operation == "run" and fields == expected | {"previous"}, "Arguments")
        if args.operation == "resume":
            raise Refused("CheckpointUnsupported")
        if args.operation in {"status", "cancel"}:
            result = Store(args.store, read(POLICY_PATH)).watch(args.job, args.operation == "cancel")
            print(canonical(result).decode("ascii"))
            return 0
        catalog = Catalog()
        if args.operation == "catalog":
            result = {**catalog.document, "catalogSha256": catalog.catalog_hash}
        elif args.operation == "plan":
            result = catalog.plan(read(args.request))
        else:
            check(DIGEST.fullmatch(args.plan_sha256), "StalePlan")
            result = Store(args.store, catalog.policy).run(
                catalog.plan(read(args.request)), args.key, args.plan_sha256, args.previous)
        print(canonical(result).decode("ascii"))
        return 0
    except Refused as error:
        print(canonical({"status": "Refused", "code": str(error), "nativeWorkerLaunches": 0}).decode("ascii"))
        return 42
    except (OSError, ValueError, KeyError, TypeError):
        print('{"status":"Refused","code":"HostInputOutput","nativeWorkerLaunches":0}')
        return 42


if __name__ == "__main__":
    sys.exit(main())
