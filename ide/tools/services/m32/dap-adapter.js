'use strict';
// Actual M31 observation debugging. A hardware frame is not a CLR instruction pointer.
const fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { TextDecoder } = require('node:util');
const { strictJson } = require('../../vscode-chdl/service-client');
const { CompositionClient } = require('../../vscode-chdl/composition-client');
const INPUT = 65536, OUTPUT = 262144, THREAD = 1;
const digest = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
class Failure extends Error { constructor(code, outcome = 'InvalidRequest') { super(code); this.code = code; this.outcome = outcome; } }
const need = (ok, code) => { if (!ok) throw new Failure(code); };
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
function closed(value, required, optional = []) {
  need(object(value) && required.every(k => Object.hasOwn(value, k)) && Object.keys(value).every(k => required.includes(k) || optional.includes(k)), 'ClosedArguments');
}
function canonical(value) {
  if (Array.isArray(value)) return '[' + value.map(canonical).join(',') + ']';
  if (object(value)) return '{' + Object.keys(value).sort().map(k => JSON.stringify(k) + ':' + canonical(value[k])).join(',') + '}';
  return JSON.stringify(value);
}
function ordinary(file) {
  need(typeof file === 'string' && path.isAbsolute(file), 'AbsoluteOperatorPath');
  for (let p = file; ; p = path.dirname(p)) { need(!fs.lstatSync(p).isSymbolicLink(), 'LinkedOperatorPath'); if (path.dirname(p) === p) break; }
  need(fs.statSync(file).isFile(), 'OrdinaryOperatorFile'); return file;
}
function read(file, maximum = INPUT) {
  ordinary(file); const fd = fs.openSync(file, 'r');
  try {
    const before = fs.fstatSync(fd, { bigint: true }); need(before.size > 0n && before.size <= BigInt(maximum), 'OperatorFileLimit');
    const bytes = Buffer.alloc(Number(before.size) + 1); let n = 0, count;
    while (n < bytes.length && (count = fs.readSync(fd, bytes, n, bytes.length - n, null)) > 0) n += count;
    const after = fs.fstatSync(fd, { bigint: true }), current = fs.lstatSync(file, { bigint: true });
    need(BigInt(n) === before.size && [after, current].every(s => s.dev === before.dev && s.ino === before.ino && s.size === before.size && s.mtimeNs === before.mtimeNs), 'OperatorFileChanged');
    return bytes.subarray(0, n);
  } finally { fs.closeSync(fd); }
}

async function main() {
  need(process.argv.length === 4 && process.argv[2] === '--registration', 'RegistrationArguments');
  const registration = strictJson(read(process.argv[3]));
  closed(registration, ['schema', 'runManifestId', 'projectRegistrationPath', 'projectRegistrationSha256', 'scenarioId', 'variant']);
  need(registration.schema === 'chdl.services.m32.dap-registration.v1', 'RegistrationVersion');
  const { runManifestId, ...manifest } = registration;
  need(/^[0-9a-f]{64}$/.test(runManifestId) && digest(Buffer.from(canonical(manifest))) === runManifestId, 'RunManifestIdentity');
  const projectBytes = read(registration.projectRegistrationPath);
  need(digest(projectBytes) === registration.projectRegistrationSha256, 'ProjectRegistrationChanged');
  const project = strictJson(projectBytes);
  need(project.schema === 'chdl.services.m32.ide-registration.v1', 'ProjectRegistrationVersion');
  need(typeof registration.scenarioId === 'string' && registration.scenarioId.length <= 192 && project.variants.includes(registration.variant), 'RegisteredSelection');

  let backend = null, description = null, contextId = null, session = null, selected = null;
  let state = 'created', configured = false, closing = false, launchAttempted = false, shutdownPromise = null, initialStopReason = 'entry';
  let outputSequence = 0, handle = 0, frameHandle = 0, scopeHandle = 0;
  let outputQueue = Promise.resolve(), requestQueue = Promise.resolve(), pending = 0, requests = 0;
  let buffer = Buffer.alloc(0), expected = null; const sequences = new Set();
  const allSelector = () => ({ kind: 'observation', timeFs: null, phase: null, delta: null, domainId: null, clockId: null, edge: null });
  function emit(value) {
    const raw = Buffer.from(JSON.stringify({ seq: ++outputSequence, ...value })); need(raw.length <= OUTPUT, 'DapOutputLimit');
    const wire = Buffer.concat([Buffer.from('Content-Length: ' + raw.length + '\r\n\r\n'), raw]);
    outputQueue = outputQueue.then(() => new Promise((resolve, reject) => process.stdout.write(wire, error => error ? reject(error) : resolve())));
    return outputQueue;
  }
  const event = (name, body = {}) => emit({ type: 'event', event: name, body });
  const response = (r, body = {}) => emit({ type: 'response', request_seq: r.seq, command: r.command, success: true, body });
  const failure = (r, e) => emit({ type: 'response', request_seq: r.seq, command: r.command, success: false,
    message: e.code || 'R2RequestFailed', body: { error: { id: 3201, format: e.code || 'R2RequestFailed', showUser: true },
      chdl: { outcome: e.outcome || 'Unavailable', code: e.code || 'R2RequestFailed' } } });
  function invalidate() { frameHandle = scopeHandle = 0; selected = null; }
  function adopt(data) {
    // The service's session DTO is the single authority; never reconstruct a bank.
    need(data && data.ownerId === description.ownerId && data.generation === description.generation && data.contextId === contextId &&
      data.session && typeof data.session.sessionId === 'string' && typeof data.session.version === 'string' && data.session.frame &&
      Number.isSafeInteger(data.session.frame.frameOrdinal), 'ActualSessionRequired');
    session = data.session; invalidate(); frameHandle = ++handle; scopeHandle = ++handle;
  }
  async function call(operation, parameters = {}, context = contextId, cleanup = false) {
    need(backend && !closing, 'R2BackendUnavailable');
    const reply = await backend.request(operation, parameters, context, () => !closing, 60000, cleanup);
    need(reply.schema === 'chdl.services.m32.reply.v1' && reply.resourceId === 'm32-r2-selection-v1' && reply.outcome === 'Succeeded' && reply.data, 'R2Reply');
    if (operation === 'm32.describe' || operation === 'm32.evaluate') { description = reply.data; contextId = reply.contextId; }
    if (operation === 'm32.evaluate') { invalidate(); session = null; state = 'admitted'; }
    if (operation === 'm32.session.open' || operation === 'm32.session.advance') adopt(reply.data);
    if (operation === 'm32.session.inspect') {
      need(reply.data.sessionId === session.sessionId && reply.data.version === session.version &&
        reply.data.frame.frameOrdinal === session.frame.frameOrdinal, 'ForeignNativeInspection');
      session = { ...session, frame: reply.data.frame };
    }
    return reply;
  }
  async function current() {
    need(state === 'stopped' && session && frameHandle > 0, 'StoppedSessionRequired');
    const p = binding();
    await call('m32.session.inspect', { sessionId: session.sessionId, expectedVersion: session.version,
      position: p, signalIds: session.frame.samples.map(sample => sample.storageId) });
  }
  function position(sample, domain) {
    const frame = session.frame;
    return { frameOrdinal: frame.frameOrdinal, sampleOrdinal: sample.sampleOrdinal, timeFs: frame.timeFs, phase: frame.phase,
      delta: frame.delta, instanceId: sample.instanceId, storageId: sample.storageId,
      domainId: domain?.domainId ?? null, clockId: domain?.clockId ?? null };
  }
  function exactCurrentPosition(parameters, operation) {
    need(state === 'stopped' && session && frameHandle > 0, 'StoppedSessionRequired');
    closed(parameters, operation === 'm32.source.resolve'
      ? ['sessionId', 'expectedVersion', 'position', 'storageId', 'sourceHash']
      : ['sessionId', 'expectedVersion', 'position', 'signalIds']);
    need(parameters.sessionId === session.sessionId && parameters.expectedVersion === session.version, 'HistoricalDebugSelection');
    const p = parameters.position, frame = session.frame;
    closed(p, ['frameOrdinal', 'sampleOrdinal', 'timeFs', 'phase', 'delta', 'instanceId', 'storageId', 'domainId', 'clockId']);
    need(p.frameOrdinal === frame.frameOrdinal && p.timeFs === frame.timeFs && p.phase === frame.phase && p.delta === frame.delta &&
      Number.isSafeInteger(p.sampleOrdinal) && frame.sampleAddresses.some(a => a.storageId === p.storageId &&
        a.instanceId === p.instanceId && a.sampleOrdinal === p.sampleOrdinal), 'ForeignNativePosition');
    const signal = description.signals.find(s => s.storageId === p.storageId && s.instanceId === p.instanceId);
    need(signal && (p.domainId === null && p.clockId === null || signal.domainBindings.some(d => d.domainId === p.domainId && d.clockId === p.clockId)), 'ForeignNativeDomainClock');
    if (operation === 'm32.source.resolve') need(parameters.storageId === p.storageId && parameters.sourceHash === signal.source.hash, 'ForeignNativeSource');
  }
  function binding() {
    need(session?.frame?.samples?.length, 'ActualSamplesRequired');
    if (selected) return selected;
    const sample = session.frame.samples.find(s => s.instancePath !== 'top' && s.domainBindings.length === 1) || session.frame.samples[0];
    selected = position(sample, sample.domainBindings.length === 1 ? sample.domainBindings[0] : null); return selected;
  }
  function sourceFor(sample) {
    const source = sample.source;
    need(source && typeof source.path === 'string' && !/[\\:\x00-\x1f]/.test(source.path) && source.path.split('/').every(s => s && s !== '.' && s !== '..'), 'LogicalSource');
    const file = path.join(project.workspaceRoot, ...source.path.split('/'));
    need(file.startsWith(project.workspaceRoot + path.sep), 'ForeignSource');
    const bytes = read(file, 1048576), text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
    need(digest(bytes) === source.hash && text.length === source.sourceUtf16Length && source.start >= 0 && source.length > 0 && source.start + source.length <= text.length, 'StaleSource');
    const prefix = text.slice(0, source.start), end = text.slice(0, source.start + source.length);
    return { file, text, line: prefix.split('\n').length, column: source.start - prefix.lastIndexOf('\n'),
      endLine: end.split('\n').length, endColumn: end.length - end.lastIndexOf('\n') };
  }
  async function stopped(reason) {
    state = 'stopped'; await event('stopped', { reason, threadId: THREAD, allThreadsStopped: true,
      description: 'Actual R2 native observation; select its instance/domain in the R2 window.' });
  }
  function shutdown() {
    if (shutdownPromise) return shutdownPromise;
    const held = session;
    closing = true; invalidate(); state = 'closed';
    backend?.cancelPending(true);
    shutdownPromise = (async () => {
      try {
        if (backend) {
          // A pending compile/advance is retired immediately. Cleanup gets a
          // short independent deadline; it never waits behind a sixty-second query.
          if (held) {
            try { await backend.request('m32.session.close', { sessionId: held.sessionId }, contextId, () => true, 1000, true); }
            catch { /* EOF/disposal below still owns the exact backend process. */ }
          }
          const exit = await backend.stop();
          need(exit.transportExitObserved === true && exit.exitCode === 0 && exit.exitSignal === null, 'R2StopUnconfirmed');
        }
      } catch (error) { process.exitCode = 2; throw error; }
      finally { process.stdin.pause(); process.stdin.unref?.(); }
    })();
    return shutdownPromise;
  }
  async function handleRequest(r) {
    const a = r.arguments || {};
    if (r.command === 'initialize') {
      need(state === 'created', 'InitializeOnce'); state = 'initialized';
      // VS automatically resumes an "entry" stop; retain the actual hardware
      // boundary until the user explicitly selects a native operation.
      initialStopReason = a.clientID === 'visualstudio' ? 'pause' : 'entry';
      await response(r, { supportsConfigurationDoneRequest: true, supportsTerminateRequest: true,
        supportsEvaluateForHovers: true, supportsSetVariable: false, supportsStepBack: false,
        supportsConditionalBreakpoints: false, supportsFunctionBreakpoints: false, supportsRestartRequest: false });
      await event('initialized'); return;
    }
    if (r.command === 'launch') {
      need(state === 'initialized' && !launchAttempted && !backend, 'LaunchOrder');
      closed(a, ['runManifestId'], ['noDebug', 'type', 'request', 'name', '__configurationTarget', '__sessionId']);
      for (const key of ['type', 'request', 'name', '__sessionId']) if (Object.hasOwn(a, key))
        need(typeof a[key] === 'string' && a[key].length > 0 && a[key].length <= 192 && !/[\x00-\x1f\x7f]/.test(a[key]), 'LaunchMetadata');
      if (Object.hasOwn(a, '__configurationTarget')) need(typeof a.__configurationTarget === 'string' && a.__configurationTarget.length <= 192 ||
        Number.isSafeInteger(a.__configurationTarget) && a.__configurationTarget >= 0 && a.__configurationTarget <= 16, 'LaunchMetadata');
      if (Object.hasOwn(a, 'noDebug')) need(typeof a.noDebug === 'boolean', 'LaunchMetadata');
      need(a.runManifestId === runManifestId && a.noDebug !== true, 'RunManifestIdentity');
      launchAttempted = true;
      backend = new CompositionClient(project.route, () => { invalidate(); state = 'terminal'; });
      await call('m32.describe', {}, null);
      await call('m32.evaluate', { variant: registration.variant }, contextId);
      await call('m32.session.open', { scenarioId: registration.scenarioId });
      state = 'stopped'; await response(r); if (configured) await stopped(initialStopReason); return;
    }
    if (r.command === 'configurationDone') {
      closed(a, []); configured = true; await response(r); if (session) await stopped(initialStopReason); return;
    }
    if (r.command === 'disconnect' || r.command === 'terminate') {
      closed(a, [], ['restart', 'terminateDebuggee', 'suspendDebuggee']); await shutdown(); await response(r); await event('exited', { exitCode: 0 }); await event('terminated'); return;
    }
    if (r.command === 'cancel') { await shutdown(); await response(r); await event('terminated'); return; }
    if (r.command === 'chdlR2') {
      if (a.operation === 'state') { closed(a, ['operation', 'argument']); closed(a.argument, []);
        need(backend && description && state !== 'closed' && state !== 'terminal', 'R2DebuggerRetired');
        if (session) await current(); else await call('m32.describe', {}, contextId);
        await response(r, { description, contextId, session, position: selected }); return; }
      closed(a, ['operation', 'parameters', 'expectedContextId']);
      need(typeof a.operation === 'string' && a.operation.startsWith('m32.'), 'R2Operation');
      if (['m32.session.inspect', 'm32.source.resolve'].includes(a.operation)) {
        exactCurrentPosition(a.parameters, a.operation); await current();
      }
      if (['m32.evaluate', 'm32.session.open', 'm32.session.advance'].includes(a.operation)) {
        invalidate(); state = 'running';
      }
      const reply = await call(a.operation, a.parameters, a.expectedContextId);
      if (['m32.session.inspect', 'm32.source.resolve'].includes(a.operation)) {
        if (canonical(selected) !== canonical(a.parameters.position)) { frameHandle = ++handle; scopeHandle = ++handle; }
        selected = a.parameters.position;
      }
      if (a.operation === 'm32.session.cancel' || a.operation === 'm32.session.close') { invalidate(); state = 'terminal'; }
      await response(r, reply);
      if (a.operation === 'm32.session.advance' || a.operation === 'm32.session.open') await stopped('step');
      return;
    }
    if (r.command === 'setExceptionBreakpoints') { closed(a, ['filters'], ['filterOptions', 'exceptionOptions']); need(Array.isArray(a.filters) && a.filters.length === 0, 'ExceptionsUnsupported'); await response(r, { breakpoints: [] }); return; }
    if (r.command === 'setBreakpoints') {
      closed(a, ['source'], ['breakpoints', 'sourceModified', 'lines']);
      need(Array.isArray(a.breakpoints || []) && (a.breakpoints || []).length <= 64, 'BreakpointLimit');
      await response(r, { breakpoints: (a.breakpoints || []).map(() => ({ verified: false,
        message: 'A source-only location cannot select an R2 hardware instance. Select the concrete native instance in the R2 window.' })) }); return;
    }
    // A retired DAP address cannot trigger a fresh current-bank read first.
    if (r.command === 'scopes') { closed(a, ['frameId']); need(frameHandle > 0 && a.frameId === frameHandle, 'StaleFrame'); }
    if (r.command === 'variables') { closed(a, ['variablesReference'], ['filter', 'start', 'count', 'format']); need(scopeHandle > 0 && a.variablesReference === scopeHandle, 'StaleVariables'); }
    if (r.command === 'evaluate') { closed(a, ['expression'], ['frameId', 'context', 'format']); need(a.frameId === undefined || frameHandle > 0 && a.frameId === frameHandle, 'StaleFrame'); }
    await current();
    if (r.command === 'threads') { closed(a, []); await response(r, { threads: [{ id: THREAD, name: 'R2 atomic multi-domain bank' }] }); return; }
    if (r.command === 'stackTrace') {
      closed(a, ['threadId'], ['startFrame', 'levels', 'format']); need(a.threadId === THREAD && (a.startFrame === undefined || a.startFrame === 0), 'ThreadOrFrame');
      const p = binding(), sample = session.frame.samples.find(s => s.storageId === p.storageId && s.sampleOrdinal === p.sampleOrdinal);
      need(sample, 'SelectedSampleNotProjected'); const source = sourceFor(sample);
      await response(r, { stackFrames: [{ id: frameHandle, name: sample.instancePath + ' @ ' + p.timeFs + ' fs / ' + p.phase + ' / delta ' + p.delta,
        source: { name: path.basename(source.file), path: source.file, sourceReference: 0 }, line: source.line, column: source.column,
        endLine: source.endLine, endColumn: source.endColumn, chdl: { position: p, sample, sourceSemantics: 'Hardware observation, not a CLR instruction pointer.' } }], totalFrames: 1 }); return;
    }
    if (r.command === 'scopes') { closed(a, ['frameId']); need(a.frameId === frameHandle, 'StaleFrame'); await response(r, { scopes: [{ name: 'R2 actual native bank (read only)', variablesReference: scopeHandle, expensive: false }] }); return; }
    if (r.command === 'variables') {
      closed(a, ['variablesReference'], ['filter', 'start', 'count', 'format']);
      need(a.variablesReference === scopeHandle && (a.filter === undefined || a.filter === 'named'), 'StaleVariables');
      const start = a.start ?? 0, count = a.count ?? 64;
      need(Number.isSafeInteger(start) && start >= 0 && Number.isSafeInteger(count) && count >= 0 && count <= 64, 'VariableLimit');
      await response(r, { variables: session.frame.samples.slice(start, start + count).map(sample => ({ name: sample.instancePath + ' / ' + sample.storageId,
        value: sample.value.bits, type: sample.value.domain + '/' + sample.value.width, evaluateName: sample.storageId, variablesReference: 0,
        presentationHint: { attributes: ['readOnly'] }, chdl: { sample, frameOrdinal: session.frame.frameOrdinal, timeFs: session.frame.timeFs,
          phase: session.frame.phase, delta: session.frame.delta, contextId, sessionId: session.sessionId, version: session.version } })) }); return;
    }
    if (r.command === 'evaluate') {
      closed(a, ['expression'], ['frameId', 'context', 'format']); need(a.frameId === undefined || a.frameId === frameHandle, 'StaleFrame');
      const sample = session.frame.samples.find(s => s.storageId === a.expression); need(sample, 'ExactReadOnlyStorageRequired');
      await response(r, { result: sample.value.bits, type: sample.value.domain + '/' + sample.value.width, variablesReference: 0,
        presentationHint: { attributes: ['readOnly'] }, chdl: { sample, frameOrdinal: session.frame.frameOrdinal, contextId } }); return;
    }
    if (r.command === 'next' || r.command === 'stepIn') {
      closed(a, ['threadId'], ['singleThread', 'granularity']); need(a.threadId === THREAD, 'Thread');
      invalidate(); state = 'running';
      await call('m32.session.advance', { sessionId: session.sessionId, expectedVersion: session.version, selector: allSelector() });
      await response(r); await stopped('step'); return;
    }
    throw new Failure('UnsupportedR2DebugRequest', 'Unsupported');
  }
  async function fatal(code) {
    if (closing) return; process.exitCode = 2;
    try { await event('output', { category: 'stderr', output: code + '\n' }); } catch { }
    try { await shutdown(); } catch { process.exitCode = 2; }
  }
  function enqueue(r) {
    closed(r, ['seq', 'type', 'command'], ['arguments']);
    need(r.type === 'request' && Number.isSafeInteger(r.seq) && r.seq > 0 && r.seq <= 2147483647 && !sequences.has(r.seq) &&
      typeof r.command === 'string' && /^[A-Za-z][A-Za-z0-9]{0,63}$/.test(r.command) && (r.arguments === undefined || object(r.arguments)), 'DapRequest');
    sequences.add(r.seq); need(++requests <= 4096 && pending < 8, 'DapRequestLimit'); pending++;
    const execute = async () => {
      if (closing) { pending--; return; }
      try { await handleRequest(r); }
      catch (error) {
        if (['Stale', 'Canceled', 'Unavailable', 'Incomplete', 'ResourceLimit'].includes(error.outcome)) { invalidate(); state = 'terminal'; }
        await failure(r, error);
      } finally { pending--; }
    };
    // Cancellation belongs to this owned process even while a normal request
    // is waiting for its native provider; controls must not queue behind it.
    if (['cancel', 'disconnect', 'terminate'].includes(r.command)) void execute().catch(() => fatal('DapOutputFailure'));
    else requestQueue = requestQueue.then(execute).catch(() => fatal('DapOutputFailure'));
  }
  process.stdin.on('data', chunk => {
    if (closing) return;
    try {
      need(buffer.length + chunk.length <= 8 * (INPUT + 4096), 'DapInputLimit'); buffer = Buffer.concat([buffer, chunk]);
      for (;;) {
        if (expected === null) {
          const end = buffer.indexOf('\r\n\r\n'); if (end < 0) { need(buffer.length <= 4096, 'DapHeaderLimit'); break; }
          need(end <= 4096, 'DapHeaderLimit'); const header = buffer.subarray(0, end).toString('ascii');
          need(/^Content-Length: [1-9][0-9]{0,5}$/i.test(header), 'DapHeader'); expected = Number(header.split(':')[1]); need(expected <= INPUT, 'DapFrameLimit'); buffer = buffer.subarray(end + 4);
        }
        if (buffer.length < expected) break;
        const raw = buffer.subarray(0, expected); buffer = buffer.subarray(expected); expected = null; enqueue(strictJson(raw, INPUT));
      }
    } catch { void fatal('MalformedDapFrame'); }
  });
  process.stdin.on('end', () => { if (buffer.length || expected !== null) process.exitCode = 2; void shutdown().catch(() => { process.exitCode = 2; }); });
  process.stdin.on('error', () => { void fatal('DapInputFailure'); });
  process.stdout.on('error', () => { void fatal('DapOutputFailure'); });
  for (const name of ['SIGINT', 'SIGTERM']) process.on(name, () => { void shutdown().catch(() => { process.exitCode = 2; }); });
}
main().catch(() => { process.stderr.write('M32 DAP registration unavailable or malformed.\n'); process.exitCode = 2; });
