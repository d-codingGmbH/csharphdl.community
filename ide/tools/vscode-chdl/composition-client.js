'use strict';
const fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const { strictJson, ServiceError } = require('./service-client');
const RESOURCE = 'm32-r2-selection-v1';
function need(ok, message) { if (!ok) throw new ServiceError('R2Protocol', message, 'InvalidRequest'); }
function route(value) {
  const optional = ['auditPath','auditDirectory'];
  const local = ['kind','dotnetPath','dotnetSha256','servicePath','serviceSha256','serviceConfigPath'];
  const ssh = ['kind','host','user','sshPath','sshSha256','knownHostsPath','knownHostsSha256','workerArgv'];
  const required = value?.kind === 'local' ? local : ssh, allowed = [...required,...optional,...(value?.kind === 'ssh' ? ['identityPath','askpassPath','askpassSha256'] : [])];
  need(value && ['local','ssh'].includes(value.kind) && required.every(k=>Object.hasOwn(value,k)) && Object.keys(value).every(k=>allowed.includes(k)) &&
    (!value.auditPath || !value.auditDirectory) && required.filter(k=>k.endsWith('Sha256')).every(k=>typeof value[k]==='string'&&/^[0-9a-f]{64}$/.test(value[k])), 'Closed, pinned composition transport registration required.');
  if(value.kind==='ssh')need(!(value.identityPath&&value.askpassPath)&&(!value.askpassPath||/^[0-9a-f]{64}$/.test(value.askpassSha256)), 'One fixed SSH authentication route required.');
  return value;
}
function file(value, expected) {
  need(typeof value === 'string' && path.isAbsolute(value) && fs.existsSync(value) && fs.statSync(value).isFile(), 'Explicit installed composition file required.');
  for (let p = value; ; p = path.dirname(p)) {
    need(!fs.lstatSync(p).isSymbolicLink(), 'composition registration must not redirect through links.');
    if (path.dirname(p) === p) break;
  }
  if (expected) need(crypto.createHash('sha256').update(fs.readFileSync(value)).digest('hex') === expected, 'Registered composition file changed.');
  return value;
}
const quote = word => "'" + word.replace(/'/g, "'\\''") + "'";

class CompositionClient {
  constructor(registration, onFailure = () => {}) {
    route(registration);
    this.pending = null; this.queue = Promise.resolve(); this.buffer = Buffer.alloc(0); this.retired = new Set();
    this.sequence = 0; this.owner = crypto.randomUUID(); this.stderrBytes = 0; this.stopping = false; this.closed = false;
    this.stdoutBytes = 0; this.exitObserved = false; this.stdioClosed = false; this.spawnFailed = false;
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
    if (registration.auditDirectory) {
      need(!registration.auditPath && path.isAbsolute(registration.auditDirectory) && fs.statSync(registration.auditDirectory).isDirectory(), 'One existing private composition audit directory required.');
      file(path.join(registration.auditDirectory, '.audit-owner'));
      registration = { ...registration, auditPath: path.join(registration.auditDirectory, 'r2-' + this.owner + '.ndjson') };
    }
    if (registration.auditPath) {
      need(path.isAbsolute(registration.auditPath) && !fs.existsSync(registration.auditPath), 'Select a fresh private composition audit file.');
      file(path.dirname(registration.auditPath) + path.sep + '.audit-owner');
      this.auditPath = registration.auditPath; this.auditFile = fs.openSync(registration.auditPath, 'wx', 0o600); this.auditBytes = 0;
    }
    this.process = spawn(executable, args, { shell: false, windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'], env });
    this.exit = new Promise(resolve => { this.resolveExit = resolve; });
    this.process.once('error', () => { this.closed = true; this.spawnFailed = true; this.fail(new ServiceError('R2Unavailable', 'The selected composition route could not start.')); });
    this.process.once('exit', (code, signal) => {
      this.closed = true; this.exitObserved = true; this.exitCode = code; this.exitSignal = signal;
      if (!this.stopping) this.fail(new ServiceError('R2Exited', 'The selected composition route stopped.'));
    });
    // Only close guarantees that stdout/stderr have drained. Exit alone must
    // neither close the audit nor turn a failed spawn into a clean receipt.
    this.process.once('close', () => { this.stdioClosed = true; this.resolveExit(); });
    this.process.stdout.on('data', data => this.receive(data));
    this.process.stdout.on('end', () => { if (!this.stopping) this.fail(new ServiceError('R2Eof', 'The selected composition route closed.')); });
    this.process.stderr.on('data', data => { this.stderrBytes += data.length; if (this.stderrBytes > 1048576) this.fail(new ServiceError('R2OutputLimit', 'composition diagnostics exceeded the bound.')); });
    this.process.stdin.on('error', () => { if (!this.stopping) this.fail(new ServiceError('R2Input', 'The composition route could not receive the request.')); });
  }

  receive(chunk) {
    this.stdoutBytes += chunk.length;
    try {
      need(this.buffer.length + chunk.length <= 524290, 'Bounded composition response buffer required.');
      this.buffer = Buffer.concat([this.buffer, chunk]);
      for (;;) {
        const end = this.buffer.indexOf(10);
        if (end < 0) { need(this.buffer.length <= 262144, 'composition response exceeds256KiB.'); break; }
        const raw = this.buffer.subarray(0, end); this.buffer = this.buffer.subarray(end + 1);
        const reply = strictJson(raw);
        this.audit('reply', reply);
        need(reply && reply.schema === 'chdl.services.m32.reply.v1' && reply.resourceId === RESOURCE, 'Exact composition response required.');
        if (this.retired.delete(reply.requestId)) { this.droppedReplies++; continue; }
        const pending = this.pending;
        need(pending && reply.requestId === pending.id, 'composition request correlation differs.');
        need(typeof reply.outcome === 'string' && (reply.contextId === null || typeof reply.contextId === 'string'), 'Typed composition outcome required.');
        if (!pending.guard()) { this.pending = null; clearTimeout(pending.timer); this.droppedReplies++; pending.reject(new ServiceError('Canceled', 'The source context was retired.', 'Canceled')); continue; }
        if (reply.outcome === 'Succeeded') {
          need(reply.error === null && reply.data && typeof reply.data === 'object', 'Complete successful composition response required.');
          if (pending.operation === 'm32.evaluate') {
            need(/^[0-9a-f]{64}$/.test(reply.contextId) && reply.data.contextId === reply.contextId &&
              typeof reply.data.ownerId === 'string' && /^[1-9][0-9]{0,18}$/.test(reply.data.generation) &&
              (!this.authority || reply.data.ownerId === this.authority.ownerId && BigInt(reply.data.generation) > BigInt(this.authority.generation)), 'composition evaluation owner/generation correlation differs.');
          } else if (pending.context !== null) need(reply.contextId === pending.context, 'composition context correlation differs.');
          if (pending.operation === 'm32.describe' || pending.operation === 'm32.evaluate') {
            need(reply.data.contextId === reply.contextId && typeof reply.data.ownerId === 'string' && /^[1-9][0-9]{0,18}$/.test(reply.data.generation), 'composition source authority is missing.');
            this.authority = { contextId:reply.contextId, ownerId:reply.data.ownerId, generation:reply.data.generation };
            this.idleLeaseMilliseconds = reply.data.capabilities?.includes('m32.session.renew') ? reply.data.limits?.idleLeaseMilliseconds : null;
          }
          this.trackLease(pending.operation, reply);
        } else need(reply.data === null && reply.error && typeof reply.error.code === 'string', 'Typed composition refusal required.');
        this.pending = null; clearTimeout(pending.timer);
        if (reply.outcome === 'Succeeded') pending.resolve(reply);
        else pending.reject(new ServiceError(reply.error.code, String(reply.error.message).slice(0, 400), reply.outcome));
      }
    } catch (error) { this.fail(new ServiceError('R2Protocol', 'The composition route returned invalid, foreign or oversized data.')); }
  }

  clearLease() {
    clearTimeout(this.leaseTimer);
    this.lease = null;
  }

  trackLease(operation, reply) {
    if (['m32.evaluate', 'm32.session.close', 'm32.session.cancel'].includes(operation)) this.clearLease();
    const idle = this.idleLeaseMilliseconds;
    if (!Number.isSafeInteger(idle) || idle < 5000 || idle > 300000 ||
        !['m32.session.open', 'm32.session.advance', 'm32.session.pause', 'm32.session.renew'].includes(operation)) return;
    const { session } = reply.data;
    this.clearLease();
    need(session && typeof session.sessionId === 'string' && typeof session.version === 'string' &&
      /^[1-9][0-9]{0,18}$/.test(session.version), 'Exact composition lease cursor required.');
    if (session.nativeDisposed) return;
    const lease = this.lease = { sessionId:session.sessionId, expectedVersion:session.version };
    this.leaseTimer = setTimeout(() => {
      const current = () => this.lease === lease && !this.closed && !this.stopping;
      if (!current()) return;
      void this.request('m32.session.renew', lease, reply.contextId, current, 5000).catch(() => {
        // The next explicit request reports the actual expired or stale session.
        if (this.lease === lease) this.clearLease();
      });
    }, Math.floor(idle / 5));
    this.leaseTimer.unref();
  }

  request(operation, parameters = {}, context = null, guard = () => true, milliseconds = 60000, cleanup = false) {
    const send = () => {
      if (this.closed || this.stopping) throw new ServiceError('R2Unavailable', 'The selected composition route is stopped.');
      if (!guard()) throw new ServiceError('Canceled', 'The source context was retired.', 'Canceled');
      need(!this.pending && milliseconds > 0 && milliseconds <= 65000, 'One bounded composition request required.');
      const id = this.owner + '/' + ++this.sequence;
      const raw = Buffer.from(JSON.stringify({ schema: 'chdl.services.m32.request.v1', requestId: id, operation,
        resourceId: RESOURCE, expectedContextId: context, parameters }), 'utf8');
      need(raw.length <= 65536, 'composition request exceeds64KiB.');
      this.audit('request', JSON.parse(raw));
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => this.fail(new ServiceError('R2Timeout', 'The composition request timed out.', 'Incomplete')), milliseconds);
        this.pending = { id, operation, context, guard, timer, resolve, reject, cleanup };
        this.process.stdin.write(Buffer.concat([raw, Buffer.from('\n')]), error => { if (error) this.fail(new ServiceError('R2Input', 'The composition route did not receive the request.')); });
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
    need(this.auditBytes + bytes.length <= 33554432, 'Private composition audit exceeds32MiB.');
    let offset = 0;
    while (offset < bytes.length) { const count = fs.writeSync(this.auditFile, bytes, offset, bytes.length - offset); need(count > 0, 'The private composition audit could not be written.'); offset += count; }
    this.auditBytes += bytes.length;
  }
  fail(error) {
    if (this.stopping) return;
    const pending = this.pending; this.pending = null;
    if (pending) { clearTimeout(pending.timer); pending.reject(error); }
    this.onFailure(error); void this.stop().catch(() => {});
  }
  async stop(milliseconds = 5000) {
    if (this.stopPromise) return this.stopPromise;
    milliseconds = Math.min(5000, Math.max(1, Number.isSafeInteger(milliseconds) ? milliseconds : 5000));
    this.stopping = true; this.clearLease(); this.cancelPending(true);
    this.stopPromise = (async () => {
      if (!this.closed) this.process.stdin.end();
      const wait = ms => new Promise(resolve => { const timer = setTimeout(() => resolve(false), ms); this.exit.then(() => { clearTimeout(timer); resolve(true); }); });
      const began = Date.now(), natural = Math.min(3000, milliseconds);
      if (!this.stdioClosed && !await wait(natural)) {
        if (!this.exitObserved && !this.spawnFailed) this.process.kill('SIGINT');
        if (!await wait(Math.max(1, milliseconds - (Date.now() - began)))) throw new ServiceError('R2StopUnconfirmed', 'The selected composition transport has not confirmed exit within five seconds.');
      }
      if (this.auditFile !== undefined) { fs.closeSync(this.auditFile); this.auditFile = undefined; }
      const receipt = { schema: 'chdl.services.m32.client-exit.v1', ownerId: this.owner, transportExitObserved: this.exitObserved,
        stdioClosed: this.stdioClosed, spawnFailed: this.spawnFailed, completeStdoutFrames: this.buffer.length === 0,
        stdoutBytes: this.stdoutBytes, stderrBytes: this.stderrBytes, exitCode: this.exitCode ?? null, exitSignal: this.exitSignal ?? null,
        remoteWorkerAbsence: this.route === 'ssh' ? 'RequiresIndependentObservation' : 'LocalChildExitObserved' };
      if (this.auditPath) {
        receipt.audit = { path: this.auditPath, bytes: fs.statSync(this.auditPath).size, sha256: crypto.createHash('sha256').update(fs.readFileSync(this.auditPath)).digest('hex') };
        fs.writeFileSync(this.auditPath + '.exit.json', JSON.stringify(receipt) + '\n', { flag: 'wx', mode: 0o600 });
      }
      if (!this.exitObserved || !this.stdioClosed || this.spawnFailed || this.buffer.length !== 0)
        throw new ServiceError('R2StopUnconfirmed', 'Actual process exit and complete stream closure were not both confirmed.');
      return receipt;
    })();
    return this.stopPromise;
  }
}
module.exports = { CompositionClient, validateCompositionRoute:route };
