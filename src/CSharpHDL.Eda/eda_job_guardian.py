"""Private macOS session guardian for explicitly registered trusted local workers.

Not a sandbox for hostile executables. Workers must not escape their session.
The live session leader prevents PID reuse until the entire owned group dies.
"""
import json
import fcntl
import ctypes
import errno
import math
import os
from pathlib import Path
import resource
import select
import signal
import subprocess
import sys
import time

control = Path(sys.argv[1])
request = json.loads((control / 'command.json').read_text())
os.setsid()
session = (control.parent / '.session').open('r+b')
fcntl.flock(session, fcntl.LOCK_EX)
proc = ctypes.CDLL('/usr/lib/libproc.dylib', use_errno=True)
proc.proc_listpids.argtypes = [ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p, ctypes.c_int]
proc.proc_listpids.restype = ctypes.c_int
proc.proc_pidinfo.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_uint64, ctypes.c_void_p, ctypes.c_int]
proc.proc_pidinfo.restype = ctypes.c_int

def resources():
    # Darwin SDK sys/proc_info.h: PROC_PGRP_ONLY=2, PROC_PIDTASKINFO=4,
    # proc_taskinfo is 96 bytes; the second uint64 is resident bytes.
    pids = (ctypes.c_int * 64)()
    size = proc.proc_listpids(2, os.getpid(), pids, ctypes.sizeof(pids))
    if size <= 0 or size >= ctypes.sizeof(pids) or size % 4:
        raise RuntimeError('Owned process inventory unavailable or truncated')
    members = [p for p in pids[:size // 4] if p > 0]
    resident = 0
    for pid in members:
        usage = (ctypes.c_uint64 * 12)()
        got = proc.proc_pidinfo(pid, 4, 0, usage, ctypes.sizeof(usage))
        if got != ctypes.sizeof(usage):
            # A child can exit between inventory and task inspection. Our live
            # guardian must always remain observable, or monitoring fails closed.
            if pid == os.getpid() or ctypes.get_errno() != errno.ESRCH:
                raise RuntimeError('Live owned task observation unavailable')
            continue
        resident += usage[1]
    return len(members), resident

def publish(code, exit_code=None):
    temporary = control / 'exit.tmp'
    temporary.write_text(json.dumps({'code': code, 'exitCode': exit_code}))
    temporary.replace(control / 'exit.json')
    # The owner reads exit.json, then closes this pipe. Parent death does too.
    sys.stdin.buffer.read(1)

try:
    if select.select([sys.stdin], [], [], 0)[0] and not os.read(0, 1):
        sys.exit(0)  # Owner died before launch; never replay its command.
    limit = request['limits']
    resource.setrlimit(resource.RLIMIT_FSIZE, (limit['storageBytes'], limit['storageBytes']))
    resource.setrlimit(resource.RLIMIT_NOFILE, (64, 64))
    seconds = math.ceil(limit['wallTimeMs'] / 1000) + 2
    resource.setrlimit(resource.RLIMIT_CPU, (seconds, seconds))
    try:
        if 'environment' not in request:
            # Preserve the original synthetic-worker launch exactly.
            worker = subprocess.Popen(request['command'], stdin=subprocess.DEVNULL, close_fds=True)
        else:
            extra = request['environment'] or {}
            allowed = {'PATH','TMPDIR','TCL_LIBRARY','DOTNET_ROOT','DOTNET_CLI_HOME',
                       'DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_NOLOGO','DOTNET_EnableDiagnostics',
                       'XDG_CONFIG_HOME','XDG_CACHE_HOME','XDG_DATA_HOME','XDG_DATA_DIRS',
                       'XDG_CONFIG_DIRS','PYTHONHOME','QT_PLUGIN_PATH','SSL_CERT_FILE','TERMINFO'}
            if not isinstance(extra, dict) or len(extra) > 24 or any(
                    key not in allowed or not isinstance(value, str) or len(value) > 8192
                    or any(ord(c) < 32 or ord(c) == 127 for c in value)
                    for key, value in extra.items()):
                raise ValueError('unregistered worker environment')
            child_environment = dict(os.environ)
            child_environment.update(extra)
            worker = subprocess.Popen(request['command'], stdin=subprocess.DEVNULL,
                                      close_fds=True, env=child_environment)
    except OSError:
        publish('StartFailed')
    else:
        started = time.monotonic()
        while True:
            # EOF on the exclusive parent pipe also stops orphaned workers.
            if select.select([sys.stdin], [], [], 0)[0] and not os.read(0, 1):
                break
            if (time.monotonic() - started) * 1000 >= limit['wallTimeMs']:
                publish('WallLimit'); break
            if worker.poll() is not None:
                publish('Exited', worker.returncode); break
            count, resident = resources()
            if count > limit['processCount']:
                publish('ProcessLimit'); break
            if resident > limit['memoryBytes']:
                publish('MemoryLimit'); break
            time.sleep(.02)
except Exception as error:
    print('Guardian fault:', type(error).__name__, str(error), file=sys.stderr, flush=True)
    publish('GuardianFault')
finally:
    # Only this still-live session identity is ever terminated. No persisted PID.
    os.killpg(os.getpid(), signal.SIGKILL)
