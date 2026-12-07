'use strict';
const fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const { strictJson, ServiceError } = require('./service-client');
const RESOURCE = 'm29-r1-workflow-v1';
function need(ok, message) { if (!ok) throw new ServiceError('WorkflowProtocol', message, 'InvalidRequest'); }
function file(value, expected) {
  need(typeof value === 'string' && path.isAbsolute(value) && fs.existsSync(value) && fs.statSync(value).isFile(), 'Explicit installed workflow file required.');
  for (let p = value; ; p = path.dirname(p)) {
    need(!fs.lstatSync(p).isSymbolicLink(), 'Workflow registration must not redirect through links.');
    if (path.dirname(p) === p) break;
  }
  if (expected) need(crypto.createHash('sha256').update(fs.readFileSync(value)).digest('hex') === expected, 'Registered workflow file changed.');
  return value;
}
const quote = word => "'" + word.replace(/'/g, "'\\''") + "'";

class WorkflowClient {
  constructor(registration, onFailure = () => {}) {
    this.pending = null; this.queue = Promise.resolve(); this.buffer = Buffer.alloc(0); this.retired = new Set();
    this.sequence = 0; this.owner = crypto.randomUUID(); this.stderrBytes = 0; this.stopping = false; this.closed = false;
    this.exitObserved = false; this.transportCloseObserved = false; this.spawnFailed = false;
    this.onFailure = onFailure; this.droppedReplies = 0; this.route = registration.kind;
    const env = { ...process.env }; let executable, args;
    if (registration.kind === 'local') {
      executable = file(registration.dotnetPath, registration.dotnetSha256);
      args = [file(registration.servicePath, registration.serviceSha256), '--config', file(registration.serviceConfigPath)];
      env.DOTNET_ROOT = path.dirname(executable); env.DOTNET_ROOT_X64 = env.DOTNET_ROOT;
    } else {
      need(registration.kind === 'ssh' && /^[A-Za-z0-9.-]{1,253}$/.test(registration.host) && /^[A-Za-z0-9._-]{1,64}$/.test(registration.user), 'Explicit registered SSH destination required.');
      executable = file(registration.sshPath, registration.sshSha256);
      const known = file(registration.knownHostsPath, registration.knownHostsSha256);
      need(Array.isArray(registration.workerArgv) && registration.workerArgv.length >= 3 && registration.workerArgv.length <= 8 &&
        registration.workerArgv.every(s => typeof s === 'string' && s.length > 0 && s.length <= 4096 && !/[\x00-\x1f\x7f]/.test(s)), 'Fixed operator-owned worker command required.');
      args = ['-T', '-o', 'StrictHostKeyChecking=yes', '-o', 'HostKeyAlgorithms=ssh-ed25519',
        '-o', 'UserKnownHostsFile=' + known, '-o', 'GlobalKnownHostsFile=' + (process.platform === 'win32' ? 'NUL' : '/dev/null'),
        '-o', 'ConnectTimeout=5', '-o', 'ServerAliveInterval=5', '-o', 'ServerAliveCountMax=2', '-o', 'ControlMaster=no'];
      if (registration.identityPath) args.push('-o', 'BatchMode=yes', '-o', 'IdentitiesOnly=yes', '-i', file(registration.identityPath));
      else if (registration.askpassPath) {
        env.SSH_ASKPASS = file(registration.askpassPath, registration.askpassSha256); env.SSH_ASKPASS_REQUIRE = 'force';
        env.DISPLAY = env.DISPLAY || ':0';
        args.push('-o', 'BatchMode=no', '-o', 'PubkeyAuthentication=no', '-o', 'PreferredAuthentications=password', '-o', 'NumberOfPasswordPrompts=1');
      } else args.push('-o', 'BatchMode=yes');
      args.push(registration.user + '@' + registration.host, 'exec ' + registration.workerArgv.map(quote).join(' '));
    }
    if (registration.auditPath) {
      need(path.isAbsolute(registration.auditPath) && !fs.existsSync(registration.auditPath), 'Select a fresh private workflow audit file.');
      file(path.dirname(registration.auditPath) + path.sep + '.audit-owner');
      this.auditFile = fs.openSync(registration.auditPath, 'wx', 0o600); this.auditBytes = 0;
    }
    this.process = spawn(executable, args, { shell: false, windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'], env });
    this.exit = new Promise(resolve => { this.resolveExit = resolve; });
    this.transportClose = new Promise(resolve => { this.resolveTransportClose = resolve; });
    this.process.once('error', () => { this.spawnFailed = !this.process.pid; this.closed = true; this.resolveExit(); this.fail(new ServiceError('WorkflowUnavailable', 'The selected workflow route could not start.')); });
    this.process.once('exit', (code, signal) => {
      this.exitObserved = true; this.closed = true; this.exitCode = code; this.exitSignal = signal; this.resolveExit();
      if (!this.stopping) this.fail(new ServiceError('WorkflowExited', 'The selected workflow route stopped.'));
    });
    this.process.once('close', () => { this.transportCloseObserved = true; this.resolveTransportClose(); });
    this.process.stdout.on('data', data => this.receive(data));
    this.process.stdout.on('end', () => { if (!this.stopping) this.fail(new ServiceError('WorkflowEof', 'The selected workflow route closed.')); });
    this.process.stderr.on('data', data => { this.stderrBytes += data.length; if (this.stderrBytes > 1048576) this.fail(new ServiceError('WorkflowOutputLimit', 'Workflow diagnostics exceeded the bound.')); });
    this.process.stdin.on('error', () => { if (!this.stopping) this.fail(new ServiceError('WorkflowInput', 'The workflow route could not receive the request.')); });
  }

  receive(chunk) {
    try {
      need(this.buffer.length + chunk.length <= 524290, 'Bounded workflow response buffer required.');
      this.buffer = Buffer.concat([this.buffer, chunk]);
      for (;;) {
        const end = this.buffer.indexOf(10);
        if (end < 0) { need(this.buffer.length <= 262144, 'Workflow response exceeds256KiB.'); break; }
        const raw = this.buffer.subarray(0, end); this.buffer = this.buffer.subarray(end + 1);
        const reply = strictJson(raw);
        this.audit('reply', reply);
        need(reply && reply.schema === 'chdl.services.m29.reply.v1' && reply.resourceId === RESOURCE, 'Exact workflow response required.');
        if (this.retired.delete(reply.requestId)) { this.droppedReplies++; continue; }
        const pending = this.pending;
        need(pending && reply.requestId === pending.id, 'Workflow request correlation differs.');
        need(typeof reply.outcome === 'string' && (reply.contextId === null || typeof reply.contextId === 'string'), 'Typed workflow outcome required.');
        if (!pending.guard()) { this.pending = null; clearTimeout(pending.timer); this.droppedReplies++; pending.reject(new ServiceError('Canceled', 'The source context was retired.', 'Canceled')); continue; }
        if (reply.outcome === 'Succeeded') {
          need(reply.error === null && reply.data && typeof reply.data === 'object', 'Complete successful workflow response required.');
          if (pending.context !== null) need(reply.contextId === pending.context, 'Workflow context correlation differs.');
        } else need(reply.data === null && reply.error && typeof reply.error.code === 'string', 'Typed workflow refusal required.');
        this.pending = null; clearTimeout(pending.timer);
        if (reply.outcome === 'Succeeded') pending.resolve(reply);
        else pending.reject(new ServiceError(reply.error.code, String(reply.error.message).slice(0, 400), reply.outcome));
      }
    } catch (error) { this.fail(new ServiceError('WorkflowProtocol', 'The workflow route returned invalid, foreign or oversized data.')); }
  }

  request(operation, parameters = {}, context = null, guard = () => true, milliseconds = 60000, cleanup = false) {
    const send = () => {
      if (this.closed || this.stopping) throw new ServiceError('WorkflowUnavailable', 'The selected workflow route is stopped.');
      if (!guard()) throw new ServiceError('Canceled', 'The source context was retired.', 'Canceled');
      need(!this.pending && milliseconds > 0 && milliseconds <= 65000, 'One bounded workflow request required.');
      const id = this.owner + '/' + ++this.sequence;
      const raw = Buffer.from(JSON.stringify({ schema: 'chdl.services.m29.request.v1', requestId: id, operation,
        resourceId: RESOURCE, expectedContextId: context, parameters }), 'utf8');
      need(raw.length <= 65536, 'Workflow request exceeds64KiB.');
      this.audit('request', JSON.parse(raw));
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => this.fail(new ServiceError('WorkflowTimeout', 'The workflow request timed out.', 'Incomplete')), milliseconds);
        this.pending = { id, context, guard, timer, resolve, reject, cleanup };
        this.process.stdin.write(Buffer.concat([raw, Buffer.from('\n')]), error => { if (error) this.fail(new ServiceError('WorkflowInput', 'The workflow route did not receive the request.')); });
      });
    };
    const result = this.queue.then(send, send); this.queue = result.catch(() => {}); return result;
  }
  cancelPending(includeCleanup = false) {
    const pending = this.pending; if (!pending) return;
    if (pending.cleanup && !includeCleanup) return;
    this.pending = null; clearTimeout(pending.timer); this.retired.add(pending.id);
    if (this.retired.size > 64) this.retired.delete(this.retired.values().next().value);
    pending.reject(new ServiceError('Canceled', 'The source context was retired.', 'Canceled'));
  }
  audit(direction, value) {
    if (this.auditFile === undefined) return;
    const bytes = Buffer.from(JSON.stringify({ direction, value }) + '\n', 'utf8');
    need(this.auditBytes + bytes.length <= 33554432, 'Private workflow audit exceeds32MiB.');
    let offset = 0;
    while (offset < bytes.length) { const count = fs.writeSync(this.auditFile, bytes, offset, bytes.length - offset); need(count > 0, 'The private workflow audit could not be written.'); offset += count; }
    this.auditBytes += bytes.length;
  }
  fail(error) {
    this.failure ||= error;
    if (this.stopping) return;
    const pending = this.pending; this.pending = null;
    if (pending) { clearTimeout(pending.timer); pending.reject(error); }
    try { this.onFailure(error); }
    catch (notification) { this.notificationFailure ||= { code: 'WorkflowObserver', message: String(notification.message).slice(0, 400) }; }
    finally { void this.stop().catch(() => {}); }
  }
  stop() {
    if (this.stopPromise) return this.stopPromise;
    this.stopping = true; this.cancelPending(true);
    const attempt = (async () => {
      if (!this.closed) this.process.stdin.end();
      const wait = ms => new Promise(resolve => { const timer = setTimeout(() => resolve(false), ms); this.transportClose.then(() => { clearTimeout(timer); resolve(true); }); });
      if (!await wait(30000) || !this.spawnFailed && !this.exitObserved)
        throw new ServiceError('WorkflowStopUnconfirmed', 'The selected workflow transport has not confirmed exit and stream closure.');
      if (this.auditFile !== undefined) { fs.closeSync(this.auditFile); this.auditFile = undefined; }
      const receipt = { transportExitObserved: this.exitObserved, transportCloseObserved: this.transportCloseObserved,
        processStarted: !!this.process.pid, spawnFailed: this.spawnFailed, incompleteReplyBytes: this.buffer.length,
        exitCode: this.exitCode ?? null, exitSignal: this.exitSignal ?? null,
        notificationFailure: this.notificationFailure || null,
        remoteWorkerAbsence: this.route === 'ssh' ? 'RequiresIndependentObservation' : 'LocalChildExitObserved' };
      this.stopReceipt = receipt;
      if (this.buffer.length) this.failure ||= new ServiceError('WorkflowProtocol', 'The workflow route ended with an incomplete reply frame.');
      if (this.failure) throw this.failure;
      return receipt;
    })();
    this.stopPromise = attempt;
    void attempt.catch(() => { if (this.stopPromise === attempt) this.stopPromise = null; });
    return attempt;
  }
}
module.exports = { WorkflowClient };
