"""Explicit owned POSIX process adapter with a live guardian; no shell or source commands."""
import json,os,selectors,signal,subprocess,sys,tempfile,time
from pathlib import Path

class ProcessFailure(ValueError):
    def __init__(self,status,code,stdout=b'',stderr=b'',exit_code=None):
        self.status=status;self.code=code;self.stdout=stdout;self.stderr=stderr;self.exit_code=exit_code;super().__init__(code)

def execute(command,work,limits,cancel=None,environment=None):
    if os.name!='posix':raise ProcessFailure('Unavailable','HOST_UNQUALIFIED')
    if cancel and cancel.is_set():raise ProcessFailure('Cancelled','CANCELLED_BEFORE_START')
    env=dict(PATH='/usr/bin:/bin',HOME=str(work),TMPDIR=str(work),LANG='C.UTF-8',LC_ALL='C.UTF-8',PYTHONHASHSEED='0',PYTHONNOUSERSITE='1',PYTHONDONTWRITEBYTECODE='1')
    env.update(environment or {});p=None;streams={'stdout':bytearray(),'stderr':bytearray(),'status':bytearray()};selector=selectors.DefaultSelector();began=time.monotonic();read_fd,write_fd=os.pipe();request=None;status=None;stopped=False
    def stop_owned_group():
        nonlocal stopped
        if p is None or stopped:return
        # Healthy guardian remains alive until this exact call. Its PID/session
        # cannot be reassigned to an unrelated process before the group is killed.
        try:os.killpg(p.pid,signal.SIGKILL)
        except ProcessLookupError:pass
        except PermissionError:
            # A failed guardian may already be a zombie in an otherwise empty
            # group; still retain its PID until it is reaped below.
            info=os.waitid(os.P_PID,p.pid,os.WEXITED|os.WNOHANG|os.WNOWAIT)
            if info is None or info.si_pid!=p.pid:raise
        p.wait(timeout=limits['maxTerminateMilliseconds']/1000);stopped=True
    try:
        with tempfile.NamedTemporaryFile(mode='w',encoding='utf-8',prefix='.migration-guard-',suffix='.json',dir=work,delete=False) as stream:json.dump(command,stream);request=Path(stream.name)
        try:p=subprocess.Popen([sys.executable,str(Path(__file__).with_name('_process_guardian.py')),str(request),str(write_fd)],cwd=work,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,start_new_session=True,pass_fds=(write_fd,))
        except OSError as error:raise ProcessFailure('Unavailable','TOOL_START_FAILED') from error
        os.close(write_fd);write_fd=None
        for name,stream in [('stdout',p.stdout),('stderr',p.stderr),('status',read_fd)]:
            fd=stream if isinstance(stream,int) else stream.fileno();os.set_blocking(fd,False);selector.register(fd,selectors.EVENT_READ,name)
        while selector.get_map():
            if cancel and cancel.is_set():raise ProcessFailure('Cancelled','CANCELLED')
            if (time.monotonic()-began)*1000>=limits['maxToolMilliseconds']:raise ProcessFailure('LimitExceeded','TOOL_DEADLINE')
            for key,_ in selector.select(.02):
                chunk=os.read(key.fd,65536)
                if not chunk:selector.unregister(key.fd);continue
                cap=64 if key.data=='status' else limits['maxToolStdoutBytes'] if key.data=='stdout' else limits['maxToolStderrBytes']
                if len(streams[key.data])+len(chunk)>cap:raise ProcessFailure('LimitExceeded','TOOL_'+key.data.upper()+'_CAP')
                streams[key.data].extend(chunk)
                if key.data=='status' and streams['status'].endswith(b'\n'):
                    status=json.loads(streams['status']);stop_owned_group()
        if status is None:raise ProcessFailure('Failed','TOOL_GUARDIAN_FAILED')
        if status.get('startError'):raise ProcessFailure('Unavailable','TOOL_START_FAILED')
        code=status['returncode']
        if code!=0:raise ProcessFailure('Failed','TOOL_NONZERO_EXIT',bytes(streams['stdout']),bytes(streams['stderr']),code)
        return {k:bytes(streams[k]) for k in ['stdout','stderr']}
    except ProcessFailure as error:
        # Retain only output already collected under the existing stream caps.
        # Deadline/cancellation/cap failures otherwise discard these diagnostics.
        error.stdout=bytes(streams['stdout']);error.stderr=bytes(streams['stderr'])
        raise
    finally:
        try:
            if p:
                try:stop_owned_group()
                finally:p.stdin.close();p.stdout.close();p.stderr.close()
        finally:
            selector.close();os.close(read_fd)
            if write_fd is not None:os.close(write_fd)
            if request is not None:request.unlink(missing_ok=True)
