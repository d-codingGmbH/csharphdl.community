"""Private live session leader for an explicitly owned tool process group."""
import json,os,signal,subprocess,sys

# The live leader prevents PID/session reuse until the parent has killed the group.
# A separate inherited FD carries only guardian status; the tool never inherits it.
status=int(sys.argv[2])
try:
    with open(sys.argv[1],encoding='utf-8') as stream:argv=json.load(stream)
    try:
        worker=subprocess.Popen(argv,stdin=subprocess.DEVNULL,close_fds=True)
    except OSError:
        message={'startError':True}
    else:
        message={'returncode':worker.wait()}
    os.write(status,json.dumps(message,separators=(',',':')).encode('ascii')+b'\n');os.close(status)
    os.close(1);os.close(2)
    sys.stdin.buffer.read(1)  # EOF also cleans up if the owning parent disappears.
finally:
    os.killpg(os.getpid(),signal.SIGKILL)
