'use strict';
// Genuine local hardware observations. A source binding is not a CLR instruction pointer.
const fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const { fileURLToPath, pathToFileURL } = require('node:url');
const { strictJson } = require('../../vscode-chdl/service-client.js');
const INPUT = 65536, OUTPUT = 262144, MAX_PENDING = 8, RESOURCE = 'm26-r1-live-v1';
const phases = ['Before', 'Stimulus', 'IntakeSettle', 'PreCommit', 'Evaluate', 'Commit', 'Propagate', 'Settled', 'StartupSettled'];
class Failure extends Error { constructor(code, outcome = 'InvalidRequest') { super(code); this.code = code; this.outcome = outcome; } }
function need(value, code) { if (!value) throw new Failure(code); }
function object(value) { return value !== null && typeof value === 'object' && !Array.isArray(value); }
function closed(value, required, optional = []) {
  need(object(value) && required.every(k => Object.hasOwn(value, k)) && Object.keys(value).every(k => required.includes(k) || optional.includes(k)), 'ClosedArguments');
}
function text(value, maximum = 192) { return typeof value === 'string' && value.length > 0 && value.length <= maximum && !/[\u0000-\u001f\u007f]/.test(value); }
function canonical(value) {
  if (Array.isArray(value)) return '[' + value.map(canonical).join(',') + ']';
  if (object(value)) return '{' + Object.keys(value).sort().map(k => JSON.stringify(k) + ':' + canonical(value[k])).join(',') + '}';
  return JSON.stringify(value);
}
function same(a, b) { return canonical(a) === canonical(b); }
function hash(bytes) { return crypto.createHash('sha256').update(bytes).digest('hex'); }
function regular(full, directory = false) {
  need(path.isAbsolute(full), 'AbsoluteOperatorPath');
  let current = path.parse(full).root;
  for (const part of full.slice(current.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, part); const info = fs.lstatSync(current);
    need(!info.isSymbolicLink(), 'LinkedPath');
  }
  need(directory ? fs.statSync(full).isDirectory() : fs.statSync(full).isFile(), 'OrdinaryFileRequired');
}
function readBounded(full, limit) {
  regular(full); const fd = fs.openSync(full, fs.constants.O_RDONLY | (fs.constants.O_NOFOLLOW || 0));
  try {
    const before = fs.fstatSync(fd, { bigint: true }); need(before.size >= 0n && before.size <= BigInt(limit), 'FileLimit');
    const bytes = Buffer.alloc(Number(before.size) + 1); let count = 0;
    while (count < bytes.length) { const n = fs.readSync(fd, bytes, count, bytes.length - count, null); if (!n) break; count += n; }
    const after = fs.fstatSync(fd, { bigint: true }), actual = fs.lstatSync(full, { bigint: true });
    need(count === Number(before.size) && after.size === before.size && after.mtimeNs === before.mtimeNs &&
      actual.ino === before.ino && actual.dev === before.dev && actual.size === before.size && actual.mtimeNs === before.mtimeNs && !actual.isSymbolicLink(), 'FileChanged');
    return bytes.subarray(0, count);
  } finally { fs.closeSync(fd); }
}

class Backend {
  constructor(config) {
    this.sequence = 0; this.pending = null; this.buffer = Buffer.alloc(0); this.stderr = 0; this.stopping = false; this.exited = false;
    this.remote = config.schema === 'chdl.services.m26.dap-remote-registration.v1';
    this.process = spawn(this.remote ? config.pythonPath : config.dotnetPath,
      this.remote ? [config.clientPath, '--registration', config.remoteRegistrationPath] : [config.servicePath, '--config', config.serviceConfigPath],
      { shell: false, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    this.exit = new Promise(resolve => { this.resolveExit = resolve; });
    this.process.once('error', () => { this.exited = true; this.resolveExit(); this.fail('BackendUnavailable'); });
    this.process.once('exit', code => {
      this.exited = true; this.exitCode = code; this.resolveExit();
      if (!this.stopping) { this.fail('BackendExited'); this.onUnexpectedExit?.(); }
    });
    this.process.stdout.on('data', chunk => this.receive(chunk));
    this.process.stderr.on('data', chunk => { this.stderr += chunk.length; if (this.stderr > 1048576) this.fail('BackendStderrLimit'); });
    this.process.stdin.on('error', () => { if (!this.stopping) this.fail('BackendInput'); });
  }
  fail(code) {
    const pending = this.pending; this.pending = null;
    if (pending) { clearTimeout(pending.timer); pending.reject(new Failure(code, 'Unavailable')); }
    this.failed = code;
  }
  receive(chunk) {
    if (this.stopping) return;
    try {
      let offset = 0;
      while (offset < chunk.length) {
        const end = chunk.indexOf(10, offset), next = end < 0 ? chunk.length : end;
        need(this.buffer.length + next - offset <= OUTPUT, 'BackendReplyLimit');
        this.buffer = Buffer.concat([this.buffer, chunk.subarray(offset, next)]); offset = next + 1;
        if (end < 0) return;
        const reply = strictJson(this.buffer, OUTPUT), pending = this.pending; this.buffer = Buffer.alloc(0);
        closed(reply, ['schema', 'requestId', 'outcome', 'contextId', 'data', 'error']);
        need(pending && reply.schema === 'chdl.services.m26.reply.v1' && reply.requestId === pending.id && /^[a-f0-9]{64}$/.test(reply.contextId), 'BackendCorrelation');
        need(pending.context === null || reply.contextId === pending.context || this.remote && reply.outcome === 'ForeignContext', 'BackendContext');
        if (reply.outcome === 'Succeeded') {
          need(reply.error === null && object(reply.data), 'BackendReplyShape');
          this.pending = null; clearTimeout(pending.timer); pending.resolve(reply);
        } else {
          need(reply.data === null && object(reply.error) && text(reply.error.code), 'BackendFailureShape');
          const error = new Failure(reply.error.code, reply.outcome);
          error.contextChanged = pending.context !== null && reply.contextId !== pending.context;
          this.pending = null; clearTimeout(pending.timer); pending.reject(error);
        }
      }
    } catch { this.fail('BackendProtocol'); }
  }
  call(operation, parameters, context) {
    need(!this.pending && !this.stopping && !this.exited && !this.failed, 'BackendUnavailable');
    const id = 'dap/' + (++this.sequence), request = { schema: 'chdl.services.m26.request.v1', requestId: id, operation, resourceId: RESOURCE, expectedContextId: context, parameters };
    const bytes = Buffer.from(JSON.stringify(request)); need(bytes.length <= INPUT, 'BackendRequestLimit');
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.fail('BackendDeadline'); }, operation === 'm26.describe' ? 30000 : operation === 'm26.live.continue' ? 15000 : 15000);
      this.pending = { id, context, timer, resolve, reject };
      this.process.stdin.write(Buffer.concat([bytes, Buffer.from('\n')]), error => { if (error) this.fail('BackendInput'); });
    });
  }
  async stop() {
    if (this.stopPromise) return this.stopPromise;
    this.stopping = true; this.fail('BackendClosed');
    this.stopPromise = (async () => {
      if (this.exited) {
        if (this.remote && this.exitCode !== undefined && this.exitCode !== 0) throw new Failure('RemoteStopUnconfirmed', 'Unavailable');
        need(this.exitCode === undefined || this.exitCode === 0, 'BackendExit'); return;
      }
      const wait = ms => Promise.race([this.exit.then(() => true), new Promise(resolve => { const timer = setTimeout(() => resolve(false), ms); timer.unref(); })]);
      this.process.stdin.end(); if (await wait(3000)) {
        if (this.remote && (this.exitCode !== 0 || this.buffer.length !== 0)) throw new Failure('RemoteStopUnconfirmed', 'Unavailable');
        need(this.exitCode === 0 && this.buffer.length === 0, 'BackendExit'); return;
      }
      this.process.kill('SIGINT'); if (await wait(500)) throw new Failure('BackendForcedStop', 'Unavailable');
      this.process.kill('SIGKILL'); await wait(250); throw new Failure(this.exited ? 'BackendForcedStop' : 'BackendStopUnconfirmed', 'Unavailable');
    })();
    return this.stopPromise;
  }
}

async function main() {
  const args = process.argv.slice(2); need(args.length === 2 && args[0] === '--registration' && path.isAbsolute(args[1]), 'OperatorRegistration');
  const registration = strictJson(readBounded(path.normalize(args[1]), INPUT), INPUT);
  const remote = registration.schema === 'chdl.services.m26.dap-remote-registration.v1';
  need(remote || registration.schema === 'chdl.services.m26.dap-registration.v1', 'OperatorRegistration');
  const executionKeys = remote ? ['pythonPath', 'clientPath', 'remoteRegistrationPath'] : ['dotnetPath', 'servicePath', 'serviceConfigPath'];
  closed(registration, ['schema', ...executionKeys, 'workspaceRoot', 'runManifestId']);
  need(text(registration.runManifestId), 'OperatorRegistration');
  for (const key of executionKeys) { need(text(registration[key], 4096), 'OperatorPath'); regular(registration[key]); }
  need(text(registration.workspaceRoot, 4096), 'OperatorPath'); regular(registration.workspaceRoot, true);
  const workspace = path.resolve(registration.workspaceRoot);
  if (remote) {
    const gateway = strictJson(readBounded(registration.remoteRegistrationPath, 131072), 131072);
    need(gateway.schema === 'chdl.services.m26.remote-client-registration.v1' && gateway.workspaceRoot === workspace, 'RemoteWorkspaceBinding');
  }
  let backend = null, description = null, contextId = null, session = null, remoteRoute = null, state = 'new', outputSequence = 0, closing = false, sustained = false;
  let input = Buffer.alloc(0), expectedLength = null, pending = 0, requestCount = 0, requests = Promise.resolve(), writes = Promise.resolve(), outputBytes = 0;
  let lineBase = 1, columnBase = 1, pathFormat = 'path', nextHandle = 0, nextBreakpoint = 0, frame = null, scope = null, selected = null, stopEvidence = null, heartbeat = null;
  let initialStopReason = 'entry';
  let highestRequest = 0;
  const seen = new Set(), breakpoints = new Map(), signalPageCache = new Map();
  function send(message) {
    const bytes = Buffer.from(JSON.stringify({ seq: ++outputSequence, ...message })); need(bytes.length <= OUTPUT, 'DapReplyLimit');
    const packet = Buffer.concat([Buffer.from('Content-Length: ' + bytes.length + '\r\n\r\n'), bytes]); outputBytes += packet.length;
    need(outputBytes <= MAX_PENDING * (OUTPUT + 64), 'DapOutputLimit');
    const operation = () => new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Failure('DapOutputDeadline')), 5000);
      process.stdout.write(packet, error => { clearTimeout(timer); outputBytes -= packet.length; error ? reject(new Failure('DapOutputClosed')) : resolve(); });
    });
    const result = writes.then(operation); writes = result.catch(() => {}); return result;
  }
  const event = (name, body = {}) => send({ type: 'event', event: name, body });
  const response = (request, body = {}) => send({ type: 'response', request_seq: request.seq, command: request.command, success: true, body });
  const failure = (request, error) => send({ type: 'response', request_seq: request.seq, command: request.command, success: false,
    message: error.code || 'AdapterFailure', body: { error: { id: 1, format: error.code || 'AdapterFailure', showUser: true } } });
  function chdl(extra = {}) { return { contextId, sessionId: session?.sessionId || null, version: session?.version || null, runManifestId: registration.runManifestId, snapshot: session?.snapshot || null, ...extra }; }
  function invalidate() { frame = null; scope = null; }
  function stopped() { need(state === 'stopped' && session?.snapshot, 'NotStopped'); }
  async function call(operation, parameters) {
    need(backend && contextId, 'NotLaunched'); return (await backend.call(operation, parameters, contextId)).data;
  }
  async function current() {
    stopped();
    const ids = description.signals.map(s => s.signalId);
    if (sustained && selected?.signalId && !ids.includes(selected.signalId)) {
      if (ids.length >= 32) ids.pop();
      ids.push(selected.signalId);
    }
    const projection = { sessionId: session.sessionId, expectedVersion: session.version, projection: 'native-state', signalIds: ids };
    if (sustained && description.limits.previewBits &&
        ids.reduce((bits, id) => bits + knownSignal(id).type.width, 0) > description.limits.previewBits) {
      const width = description.limits.previewSignalBits;
      projection.slices = ids.filter(id => knownSignal(id).type.width > width).map(signalId => ({ signalId, bitOffset: 0, width }));
    }
    session = await call('m26.live.state', projection);
    need(session.snapshot && session.version === frame?.version, 'StalePosition'); return session.snapshot;
  }
  function parseLocal(value) {
    need(text(value, 4096), 'SourcePath'); let full;
    if (value.startsWith('file:')) { const uri = new URL(value); need(uri.protocol === 'file:' && !uri.hostname && !uri.search && !uri.hash, 'SourceUri'); full = fileURLToPath(uri); need(pathToFileURL(full).href === value, 'SourceUriEncoding'); }
    else { need(path.isAbsolute(value), 'SourcePath'); full = path.normalize(value); need(full === value, 'SourcePathEncoding'); }
    need(full.startsWith(workspace + path.sep), 'ForeignSource');
    let directory = workspace;
    for (const component of path.relative(workspace, full).split(path.sep)) { need(fs.readdirSync(directory).includes(component), 'SourceCase'); directory = path.join(directory, component); need(!fs.lstatSync(directory).isSymbolicLink(), 'LinkedSource'); }
    return full;
  }
  function source(span) {
    closed(span, ['path', 'hash', 'sourceUtf16Length', 'start', 'length']);
    need(text(span.path, 4096) && !span.path.includes('\\') && !span.path.startsWith('/') && path.posix.normalize(span.path) === span.path && !span.path.split('/').includes('..'), 'SourcePath');
    const full = parseLocal(path.join(workspace, ...span.path.split('/'))), bytes = readBounded(full, 1048576);
    const value = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
    need(hash(Buffer.from(value)) === span.hash && value.length === span.sourceUtf16Length && Number.isSafeInteger(span.start) && Number.isSafeInteger(span.length) &&
      span.start >= 0 && span.length > 0 && span.start + span.length <= value.length, 'SourceWitness');
    const position = index => { const prefix = value.slice(0, index), rows = prefix.split('\n'); return { line: rows.length - 1 + lineBase, column: rows[rows.length - 1].length + columnBase }; };
    const start = position(span.start), end = position(span.start + span.length);
    return { full, dap: { name: path.basename(full), path: pathFormat === 'uri' ? pathToFileURL(full).href : full, sourceReference: 0 }, ...start, endLine: end.line, endColumn: end.column };
  }
  async function mappedSource(span, instanceId) {
    const bound = source(span);
    if (remote) {
      const actual = await call('m26.remote.source.resolve', { source: span, instanceId, uri: pathToFileURL(bound.full).href });
      need(actual.current === true && actual.nativeContextId === contextId && actual.instanceId === instanceId &&
        same(actual.source, span) && actual.localUri === pathToFileURL(bound.full).href && actual.remoteLogicalPath === span.path, 'RemoteSourceBinding');
    }
    return bound;
  }
  function validateSelector(selector) {
    closed(selector, ['kind', 'phase', 'delta', 'edge']);
    need(['observation', 'phase', 'delta', 'clock', 'domain'].includes(selector.kind), 'UnsupportedSelector');
    if (selector.kind === 'observation') need(selector.phase === null && selector.delta === null && selector.edge === null, 'LiveSelector');
    else if (selector.kind === 'clock' || selector.kind === 'domain') need(selector.phase === null && selector.delta === null && ['rising', 'falling', 'either'].includes(selector.edge), 'LiveSelector');
    else {
      need(phases.includes(selector.phase) && selector.edge === null, 'LiveSelector');
      if (selector.kind === 'phase') need(selector.delta === null, 'LiveSelector');
      else need(['IntakeSettle', 'Propagate'].includes(selector.phase) && Number.isSafeInteger(selector.delta) && selector.delta >= 1 && selector.delta <= 64, 'LiveSelector');
    }
  }
  function chosenSignal() { return session.snapshot.signals.find(s => s.signalId === selected?.signalId) || session.snapshot.signals[0]; }
  function displayValue(signal) {
    const value = signal.value;
    return value.fullWidth === undefined ? value.bits : '[' + (value.bitOffset + value.width - 1) + ':' + value.bitOffset + '] ' + value.bits;
  }
  async function atStop(request, reason, evidence = null) {
    stopEvidence = evidence; state = 'stopped'; frame = { id: ++nextHandle, version: session.version }; scope = { id: ++nextHandle, version: session.version };
    const hits = evidence?.hitBreakpointIds || [], matched = [...breakpoints.values()].filter(b => hits.includes(b.backendId));
    if (matched.length) {
      selected = matched[0].binding;
      if (sustained && !session.snapshot.signals.some(signal => signal.signalId === selected.signalId)) await current();
    }
    const signal = chosenSignal(), coordinates = session.snapshot;
    await event('stopped', { reason, threadId: 1, allThreadsStopped: true, hitBreakpointIds: matched.map(b => b.id),
      description: signal.instancePath + ' @ ' + coordinates.time + ' ' + coordinates.phase + ' delta ' + coordinates.absoluteDelta,
      chdl: chdl({ stop: evidence, frameSemantics: 'Selected hardware observation and source binding; not a CLR instruction pointer.' }) });
  }
  function knownSignal(id) { return description.signals.find(signal => signal.signalId === id) || signalPageCache.get(id); }
  function queueContinuation() {
    setImmediate(() => {
      requests = requests.then(async () => {
        if (closing || state !== 'running') return;
        try {
          const ids = [...breakpoints.values()].map(item => item.backendId);
          const evidence = await call('m26.live.continue', { sessionId: session.sessionId, expectedVersion: session.version, breakpointIds: ids });
          session = evidence.session;
          if (evidence.stopReason === 'Yielded') queueContinuation();
          else await atStop(null, evidence.stopReason === 'BreakpointHit' ? 'breakpoint' : 'pause', evidence);
        } catch (error) { await lostSustained(error.code || 'BackendUnavailable'); }
      }).catch(() => fatal('DapOutputFailure'));
    });
  }
  async function lostSustained(code) {
    if (closing || state === 'terminal') return;
    const lastCommittedCoverage = session?.coverage || null;
    state = 'terminal'; invalidate(); clearInterval(heartbeat); session = null;
    await backend.stop().catch(() => {});
    await event('output', { category: 'stderr', output: code + '\n' });
    await event('terminated', { chdl: chdl({ code, lastCommittedCoverage, coverageStatus: 'LastAcknowledgedOnly' }) });
  }
  function validateCondition(value) {
    closed(value, ['all']); need(Array.isArray(value.all) && value.all.length >= 1 && value.all.length <= 16, 'ConditionLimit');
    for (const term of value.all) {
      closed(term, ['signalId', 'instanceId', 'type', 'predicate', 'value', 'enumTypeId', 'enumMember'], sustained ? ['slice'] : []);
      closed(term.type, ['width', 'signed', 'domain']);
      const signal = knownSignal(term.signalId);
      need(signal && signal.instanceId === term.instanceId && same(signal.type, term.type), 'ConditionType');
      let width = signal.type.width;
      if (term.slice !== undefined) {
        closed(term.slice, ['bitOffset', 'width']);
        const { bitOffset, width: sliceWidth } = term.slice;
        need(Number.isSafeInteger(bitOffset) && Number.isSafeInteger(sliceWidth) && bitOffset >= 0 &&
          sliceWidth > 0 && bitOffset <= width - sliceWidth, 'ConditionSlice');
        width = sliceWidth;
      }
      need(['eq', 'notEq', 'changed', 'isUnknown', 'enumEq'].includes(term.predicate), 'ConditionPredicate');
      if (term.predicate === 'eq' || term.predicate === 'notEq') need(typeof term.value === 'string' && /^[01XZ]+$/.test(term.value) && term.value.length === width && term.enumTypeId === null && term.enumMember === null, 'ConditionValue');
      else if (term.predicate === 'enumEq') throw new Failure('EnumMetadataUnavailable', 'Unsupported');
      else need(term.value === null && term.enumTypeId === null && term.enumMember === null, 'ConditionValue');
    }
  }
  function candidate(row, full) {
    closed(row, ['line'], ['column', 'condition', 'hitCondition', 'logMessage']);
    need(Number.isSafeInteger(row.line) && row.line >= lineBase && (row.column === undefined || Number.isSafeInteger(row.column) && row.column >= columnBase), 'SourcePosition');
    need(row.hitCondition === undefined && row.logMessage === undefined, 'UnsupportedStandardCondition');
    need(typeof row.condition === 'string' && Buffer.byteLength(row.condition) <= 8192, 'AmbiguousInstance');
    const spec = strictJson(Buffer.from(row.condition), 8192); closed(spec, ['binding', 'condition']);
    const b = spec.binding; closed(b, ['kind', 'source', 'instanceId', 'signalId', 'canonicalCellId', 'processId', 'clockId', 'domainId', 'phase', 'delta', 'time']);
    const signal = knownSignal(b.signalId);
    need(signal && signal.instanceId === b.instanceId && signal.canonicalCellId === b.canonicalCellId, 'UnknownConcreteSignal');
    if (b.kind === 'signal') need(b.processId === null && same(b.source, signal.source), 'SourceBinding');
    else { need(b.kind === 'process', 'BreakpointKind'); const process = (description.processes || []).find(p => p.processId === b.processId && p.instanceId === b.instanceId); need(process && same(process.source, b.source), 'ProcessBinding'); }
    need(b.clockId === description.domain.clockId && b.domainId === description.domain.domainId && phases.includes(b.phase), 'ClockPhaseBinding');
    need(b.delta === null || Number.isSafeInteger(b.delta) && b.delta >= 0 && b.delta <= 64, 'DeltaBinding');
    need(b.time === null || typeof b.time === 'string' && /^(0|[1-9][0-9]*)$/.test(b.time) && b.time.length <= 39 && BigInt(b.time) <= (1n << 128n) - 1n, 'TimeBinding');
    const bound = source(b.source); need(bound.full === full && bound.line === row.line && (row.column === undefined || bound.column === row.column), 'SourcePosition');
    validateCondition(spec.condition); return { spec, bound };
  }
  async function shutdown() {
    if (closing) return; closing = true; clearInterval(heartbeat); invalidate(); state = 'closed'; process.stdin.pause(); process.stdin.unref?.();
    if (sustained && backend?.exited) return;
    if (backend) { try { if (session && !backend.pending && !backend.failed && !backend.exited) await call('m26.live.close', { sessionId: session.sessionId }); } finally { await backend.stop(); } }
  }
  async function handle(request) {
    const a = request.arguments || {};
    if (request.command === 'initialize') {
      need(state === 'new', 'InitializeState'); need(a.linesStartAt1 === undefined || typeof a.linesStartAt1 === 'boolean', 'InitializeLines'); need(a.columnsStartAt1 === undefined || typeof a.columnsStartAt1 === 'boolean', 'InitializeColumns');
      need(a.pathFormat === undefined || ['path', 'uri'].includes(a.pathFormat), 'InitializePathFormat'); lineBase = a.linesStartAt1 === false ? 0 : 1; columnBase = a.columnsStartAt1 === false ? 0 : 1; pathFormat = a.pathFormat || 'path'; state = 'initialized';
      // VS automatically resumes an "entry" stop. This explicit hardware
      // boundary must remain paused until the user chooses an operation.
      initialStopReason = a.clientID === 'visualstudio' ? 'pause' : 'entry';
      await response(request, { supportsConfigurationDoneRequest: true, supportsConditionalBreakpoints: true, supportsEvaluateForHovers: true, supportsCancelRequest: false,
        supportsSetVariable: false, supportsStepBack: false, supportsSteppingGranularity: false, exceptionBreakpointFilters: [],
        chdl: { schema: 'chdl.services.m26.dap.v1', recorded: false, executionOccurred: false, boundaryCancelRequestSupported: true,
          customBuildRequest: 'chdlBuild', customStepRequest: 'chdlStep', customInspectRequest: 'chdlInspect', route: remote ? 'remote' : 'local',
          automaticBuild: false, buildAvailability: 'Explicit launch description from registered backend',
          cancellation: 'cancel{} stops an idle native boundary; requestId/in-flight cancellation is unsupported.', limits: { requestBytes: INPUT, replyBytes: OUTPUT, pendingRequests: MAX_PENDING } } }); return;
    }
    if (request.command === 'disconnect') { closed(a, [], ['restart', 'terminateDebuggee', 'suspendDebuggee']); need(a.restart !== true && a.suspendDebuggee !== true, 'UnsupportedDisconnect'); await shutdown(); await response(request, { chdl: { ownedBackendStopped: true } }); return; }
    if (request.command === 'launch') {
      need(state === 'initialized', 'LaunchState'); closed(a, ['runManifestId'], ['type', 'name', 'request', 'noDebug', '__sessionId']);
      need(a.runManifestId === registration.runManifestId && a.noDebug !== true, 'RunManifest');
      backend = new Backend(registration);
      try {
        if (remote) remoteRoute = (await backend.call('m26.remote.describe', {}, null)).data;
        const reply = await backend.call('m26.describe', {}, null); description = reply.data; contextId = reply.contextId;
        need(!remote || remoteRoute?.nativeContextId === contextId, 'RemoteNativeContextBinding');
        need(description.backend === 'interpreter' && description.liveAvailable === true && Array.isArray(description.signals) && description.signals.length >= 1 && description.signals.length <= 32 && description.domain.nativeProviderAssigned === false, 'LiveProfile');
        sustained = description.capabilities?.includes('m26.live.history') === true;
        if (sustained) {
          seen.clear();
          backend.onUnexpectedExit = () => {
            requests = requests.then(() => lostSustained('BackendExited')).catch(() => fatal('DapOutputFailure'));
          };
        }
        session = await call('m26.live.open', {}); need(session.snapshot && session.snapshot.nativeState === 'Ready', 'NativeOpen'); state = 'configuring'; selected = description.signals[0];
        heartbeat = setInterval(() => {
          if (closing || !session || !['configuring', 'stopped'].includes(state) || pending) return;
          requests = requests.then(async () => { if (!closing && ['configuring', 'stopped'].includes(state)) await call('m26.live.heartbeat', { sessionId: session.sessionId }); }).catch(async () => {
            if (sustained) await lostSustained('BackendHeartbeatFailed');
            else { invalidate(); state = 'terminal'; }
          });
        }, 5000); heartbeat.unref();
        await response(request, { chdl: chdl({ description, remoteRoute }) }); await event('initialized');
      } catch (error) { await backend.stop().catch(() => {}); state = 'terminal'; throw error; }
      return;
    }
    if (request.command === 'configurationDone') { closed(a, []); need(state === 'configuring', 'ConfigurationState'); await response(request); await atStop(request, initialStopReason); return; }
    if (request.command === 'setExceptionBreakpoints') { closed(a, ['filters'], ['filterOptions', 'exceptionOptions']); need(Array.isArray(a.filters) && a.filters.length === 0 && (!a.filterOptions || a.filterOptions.length === 0) && (!a.exceptionOptions || a.exceptionOptions.length === 0), 'UnsupportedExceptions'); await response(request, { breakpoints: [] }); return; }
    if (request.command === 'chdlBuild') {
      closed(a, ['operation', 'parameters']);
      need(backend && contextId && !closing && object(a.parameters) &&
        ['m26.build.plan', 'm26.build.capacity', 'm26.build.start', 'm26.build.status', 'm26.build.cancel', 'm26.build.artifacts', 'm26.build.release'].includes(a.operation), 'UnsupportedBuildOperation');
      try {
        const build = await call(a.operation, a.parameters);
        await response(request, { chdl: { contextId, runManifestId: registration.runManifestId, build } });
      } catch (error) {
        // A build-job quota/failure does not turn an independent paused native session terminal.
        if (error.outcome === 'Stale') { invalidate(); state = 'terminal'; }
        await failure(request, error);
      }
      return;
    }
    if (sustained && request.command === 'pause') {
      closed(a, ['threadId']); need(a.threadId === 1 && state === 'running', 'PauseState');
      session = await call('m26.live.pause', { sessionId: session.sessionId, expectedVersion: session.version });
      await response(request); await atStop(request, 'pause'); return;
    }
    if (sustained && request.command === 'cancel' && state === 'running') {
      closed(a, [], ['requestId', 'progressId']); need(a.requestId === undefined && a.progressId === undefined, 'UnsupportedInFlightCancellation');
      session = await call('m26.live.cancel', { sessionId: session.sessionId }); invalidate(); clearInterval(heartbeat); state = 'terminal';
      await response(request, { chdl: chdl({ session }) }); await event('terminated', { chdl: chdl({ session }) }); return;
    }
    need(['configuring', 'stopped'].includes(state), 'NotStopped');
    if (request.command === 'setBreakpoints') {
      closed(a, ['source', 'breakpoints'], ['sourceModified', 'lines']); closed(a.source, ['path'], ['name', 'sourceReference']); need(a.sourceModified !== true && (a.source.sourceReference === undefined || a.source.sourceReference === 0), 'ModifiedSource');
      need(Array.isArray(a.breakpoints) && a.breakpoints.length <= 16, 'BreakpointLimit');
      if (a.lines !== undefined) need(Array.isArray(a.lines) && a.lines.length === a.breakpoints.length &&
        a.lines.every((line, index) => Number.isSafeInteger(line) && line >= lineBase && object(a.breakpoints[index]) && line === a.breakpoints[index].line), 'BreakpointLines');
      const full = parseLocal(a.source.path), prepared = a.breakpoints.map(row => { try { return candidate(row, full); } catch (error) { return { error: error.code || 'MalformedCondition' }; } });
      if (remote) for (const row of prepared) if (!row.error) await mappedSource(row.spec.binding.source, row.spec.binding.instanceId);
      const retained = [...breakpoints.values()].filter(b => b.full !== full); need(retained.length + prepared.filter(b => !b.error).length <= 16, 'BreakpointLimit');
      for (const [id, old] of [...breakpoints]) if (old.full === full) { await call('m26.breakpoint.remove', { sessionId: session.sessionId, expectedVersion: session.version, breakpointId: old.backendId }); breakpoints.delete(id); }
      const answer = [];
      for (const row of prepared) {
        if (row.error) { answer.push({ verified: false, message: row.error }); continue; }
        try {
          const actual = await call('m26.breakpoint.add', { sessionId: session.sessionId, expectedVersion: session.version, breakpoint: row.spec });
          need(same(actual.binding, row.spec.binding) && same(actual.condition, row.spec.condition) && text(actual.breakpointId), 'BreakpointReply');
          const item = { id: ++nextBreakpoint, backendId: actual.breakpointId, full, binding: actual.binding, condition: actual.condition }; breakpoints.set(item.id, item);
          answer.push({ id: item.id, verified: true, source: row.bound.dap, line: row.bound.line, column: row.bound.column, endLine: row.bound.endLine, endColumn: row.bound.endColumn, chdl: actual });
        } catch (error) { answer.push({ verified: false, message: error.code || 'BreakpointRejected' }); }
      }
      await response(request, { breakpoints: answer, chdl: chdl() }); return;
    }
    if (request.command === 'cancel') {
      closed(a, [], ['requestId', 'progressId']); need(a.requestId === undefined && a.progressId === undefined, 'UnsupportedInFlightCancellation');
      session = await call('m26.live.cancel', { sessionId: session.sessionId }); invalidate(); clearInterval(heartbeat); state = 'terminal';
      await response(request, { chdl: chdl({ session }) }); await event('terminated', { chdl: chdl({ session }) }); return;
    }
    stopped();
    if (sustained && request.command === 'chdlSignals') {
      closed(a, ['offset', 'take']);
      const page = await call('m26.live.signalPage', a);
      for (const signal of page.signals) {
        if (!signalPageCache.has(signal.signalId) && signalPageCache.size >= 128)
          signalPageCache.delete(signalPageCache.keys().next().value);
        signalPageCache.set(signal.signalId, signal);
      }
      await response(request, { chdl: chdl({ page }) }); return;
    }
    if (sustained && request.command === 'chdlHistory') {
      closed(a, ['fromOrdinal', 'take', 'signalIds'], ['slices']);
      const page = await call('m26.live.history', { sessionId: session.sessionId, expectedVersion: session.version, ...a });
      await response(request, { chdl: chdl({ page }) }); return;
    }
    if (sustained && request.command === 'chdlReadSignals') {
      closed(a, ['signalIds'], ['slices']);
      const projection = await call('m26.live.state', { sessionId: session.sessionId, expectedVersion: session.version, projection: 'native-state', ...a });
      await response(request, { chdl: chdl({ projection }) }); return;
    }
    if (request.command === 'chdlInspect') {
      closed(a, []); await current();
      await response(request, { chdl: chdl({ description, session, remoteRoute, handles: { frameId: frame.id, variablesReference: scope.id, version: session.version } }) }); return;
    }
    if (request.command === 'chdlStep') {
      closed(a, ['selector']); validateSelector(a.selector);
      invalidate(); state = 'running';
      session = await call('m26.live.step', { sessionId: session.sessionId, expectedVersion: session.version,
        domainId: description.domain.domainId, clockId: description.domain.clockId, selector: a.selector });
      need(session?.snapshot, 'MissingActualStop');
      const evidence = { schema: 'chdl.services.m26.step-stop.v1', selector: a.selector, session };
      await response(request, { chdl: chdl({ session }) }); await atStop(request, 'step', evidence); return;
    }
    if (request.command === 'threads') { closed(a, []); await current(); await response(request, { threads: [{ id: 1, name: 'Hardware domain (derived single canonical clock)' }], chdl: chdl() }); return; }
    if (request.command === 'stackTrace') {
      closed(a, ['threadId'], ['startFrame', 'levels', 'format']); need(a.threadId === 1 && (a.startFrame === undefined || Number.isSafeInteger(a.startFrame) && a.startFrame >= 0) && (a.levels === undefined || Number.isSafeInteger(a.levels) && a.levels >= 0), 'ThreadOrFrame');
      await current(); const signal = chosenSignal(), bound = await mappedSource(selected?.source || signal.source, signal.instanceId);
      await response(request, { stackFrames: a.startFrame > 0 ? [] : [{ id: frame.id, name: signal.instancePath + ' @ ' + session.snapshot.time + ' ' + session.snapshot.phase + ' delta ' + session.snapshot.absoluteDelta,
        source: bound.dap, line: bound.line, column: bound.column, endLine: bound.endLine, endColumn: bound.endColumn, chdl: { signalId: signal.signalId, instanceId: signal.instanceId, source: selected?.source || signal.source } }], totalFrames: 1,
        chdl: chdl({ frameSemantics: 'Selected hardware observation and source binding; not a CLR instruction pointer.' }) }); return;
    }
    if (request.command === 'scopes') { closed(a, ['frameId']); need(a.frameId === frame.id && frame.version === session.version, 'StaleFrame'); await current(); await response(request, { scopes: [{ name: 'Native hardware (read only)', variablesReference: scope.id, expensive: false }], chdl: chdl() }); return; }
    if (request.command === 'variables') {
      closed(a, ['variablesReference'], ['filter', 'start', 'count', 'format']); need(a.variablesReference === scope.id && scope.version === session.version && (a.filter === undefined || a.filter === 'named') &&
        (a.start === undefined || Number.isSafeInteger(a.start) && a.start >= 0) && (a.count === undefined || Number.isSafeInteger(a.count) && a.count >= 0 && a.count <= 32), 'StaleVariables'); await current();
      const all = session.snapshot.signals, begin = a.start || 0, end = a.count ? begin + a.count : all.length;
      await response(request, { variables: all.slice(begin, end).map(signal => ({ name: signal.label, value: displayValue(signal), type: signal.type.domain + '/' + signal.type.width + (signal.type.signed ? '/signed' : '/unsigned'),
        evaluateName: signal.signalId, variablesReference: 0, presentationHint: { attributes: ['readOnly'] }, chdl: { signal, time: session.snapshot.time, phase: session.snapshot.phase, absoluteDelta: session.snapshot.absoluteDelta, version: session.version } })), chdl: chdl() }); return;
    }
    if (request.command === 'evaluate') {
      closed(a, ['expression'], ['frameId', 'context', 'format']); need(text(a.expression) && (a.frameId === undefined || a.frameId === frame.id && frame.version === session.version), 'StaleFrame');
      const byName = (s, name) => s.label === name || s.signalId === name;
      const regular = description.signals.find(s => byName(s, a.expression));
      let signal;
      if (regular) {
        await current();
        signal = session.snapshot.signals.find(s => s.signalId === regular.signalId);
      } else {
        const range = sustained && /^(.*)\[([0-9]{1,7}):([0-9]{1,7})\]$/.exec(a.expression);
        need(range, 'ReadOnlySignalExpression');
        const bound = description.signals.find(s => byName(s, range[1]));
        const high = Number(range[2]), bitOffset = Number(range[3]);
        need(bound && bitOffset <= high && high < bound.type.width, 'LiveSlice');
        const signalId = bound.signalId, width = high - bitOffset + 1;
        const reply = await call('m26.live.state', { sessionId: session.sessionId, expectedVersion: session.version,
          projection: 'native-state', signalIds: [signalId], slices: [{ signalId, bitOffset, width }] });
        signal = reply.snapshot.signals[0];
      }
      await response(request, { result: displayValue(signal), type: signal.type.domain + '/' + signal.type.width + (signal.type.signed ? '/signed' : '/unsigned'), variablesReference: 0, presentationHint: { attributes: ['readOnly'] }, chdl: chdl({ signal }) }); return;
    }
    if (['continue', 'next', 'stepIn'].includes(request.command)) {
      closed(a, ['threadId'], ['singleThread']); need(a.threadId === 1 && (a.singleThread === undefined || typeof a.singleThread === 'boolean'), 'Thread');
      if (sustained && request.command === 'continue') {
        invalidate(); state = 'running';
        await response(request, { allThreadsContinued: true, chdl: chdl() });
        await event('continued', { threadId: 1, allThreadsContinued: true });
        queueContinuation(); return;
      }
      const ids = [...breakpoints.values()].map(b => b.backendId); if (request.command === 'continue') need(ids.length > 0, 'NoVerifiedBreakpoints');
      invalidate(); state = 'running'; let evidence = null;
      if (request.command === 'continue') { evidence = await call('m26.live.continue', { sessionId: session.sessionId, expectedVersion: session.version, breakpointIds: ids }); session = evidence.session; }
      else session = await call('m26.live.step', { sessionId: session.sessionId, expectedVersion: session.version, domainId: description.domain.domainId, clockId: description.domain.clockId,
        selector: { kind: 'observation', phase: null, delta: null, edge: null } });
      need(session?.snapshot, 'MissingActualStop'); await response(request, request.command === 'continue' ? { allThreadsContinued: true, chdl: chdl({ stop: evidence }) } : { chdl: chdl() });
      await atStop(request, evidence?.stopReason === 'BreakpointHit' ? 'breakpoint' : request.command === 'continue' ? 'pause' : 'step', evidence); return;
    }
    throw new Failure('UnsupportedHardwareRequest', 'Unsupported');
  }
  async function fatal(code) {
    if (closing) return; process.exitCode = 2;
    try { await event('output', { category: 'stderr', output: code + '\n' }); } catch { }
    try { await shutdown(); } catch { process.exitCode = 2; }
  }
  function enqueue(request) {
    try {
      closed(request, ['seq', 'type', 'command'], ['arguments']); need(request.type === 'request' && Number.isSafeInteger(request.seq) && request.seq > 0 && request.seq <= 2147483647 &&
        typeof request.command === 'string' && /^[A-Za-z][A-Za-z0-9]{0,63}$/.test(request.command) && (request.arguments === undefined || object(request.arguments)), 'DapRequest');
      need(sustained ? request.seq > highestRequest : !seen.has(request.seq), 'DuplicateSequence');
      highestRequest = Math.max(highestRequest, request.seq);
      if (!sustained) { seen.add(request.seq); need(++requestCount <= 4096, 'DapRequestLimit'); }
      need(pending < MAX_PENDING, 'DapPendingLimit'); pending++;
      requests = requests.then(async () => {
        if (closing) return;
        try { await handle(request); }
        catch (error) {
          if (error.contextChanged || ['Stale', 'Canceled', 'ResourceLimit', 'Incomplete', 'Unavailable'].includes(error.outcome)) { invalidate(); state = 'terminal'; }
          if (initialStopReason === 'pause') {
            // VS can remain in its running state after a failed stepping
            // response. Retire this owned native session before publishing a
            // terminal failure, so the IDE can admit a fresh explicit launch.
            await shutdown(); process.exitCode = 2;
            await failure(request, error); await event('exited', { exitCode: 2 }); await event('terminated');
          } else await failure(request, error);
        }
        finally { pending--; }
      }).catch(() => fatal('DapOutputFailure'));
    } catch { void fatal('DapRequest'); }
  }
  process.stdin.on('data', chunk => {
    if (closing) return;
    try {
      need(input.length + chunk.length <= MAX_PENDING * (INPUT + 4096), 'DapInputLimit'); input = Buffer.concat([input, chunk]);
      while (!closing) {
        if (expectedLength === null) {
          const end = input.indexOf('\r\n\r\n'); if (end < 0) { need(input.length <= 4096, 'DapHeaderLimit'); break; }
          need(end <= 4096, 'DapHeaderLimit'); const fields = input.subarray(0, end).toString('ascii').split('\r\n');
          need(fields.length === 1 && /^Content-Length: [1-9][0-9]{0,5}$/i.test(fields[0]), 'DapHeader'); expectedLength = Number(fields[0].split(':')[1]); need(expectedLength <= INPUT, 'DapFrameLimit'); input = input.subarray(end + 4);
        }
        if (input.length < expectedLength) break;
        const raw = input.subarray(0, expectedLength); input = input.subarray(expectedLength); expectedLength = null; enqueue(strictJson(raw, INPUT));
      }
    } catch { void fatal('MalformedDapFrame'); }
  });
  process.stdin.on('end', () => { requests.then(async () => { const truncated = input.length > 0 || expectedLength !== null; if (truncated) process.exitCode = 2; try { await shutdown(); } catch { process.exitCode = 2; } }); });
  process.stdin.on('error', () => { void fatal('DapInputFailure'); });
  process.stdout.on('error', () => { void fatal('DapOutputClosed'); });
  for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => { requests.then(() => shutdown()).catch(() => { process.exitCode = 2; }); });
}
main().catch(() => { process.stderr.write('M26 DAP registration unavailable or malformed.\n'); process.exitCode = 2; });
