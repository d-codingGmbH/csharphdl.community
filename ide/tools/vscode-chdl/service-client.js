'use strict';
const { spawn } = require('node:child_process');
const { TextDecoder } = require('node:util');
const REQUEST = 65536, REPLY = 262144, STDERR = 1048576;
class ServiceError extends Error {
  constructor(code, message, outcome = 'Unavailable') { super(message); this.code = code; this.outcome = outcome; }
}
function need(value, message) { if (!value) throw new ServiceError('Protocol', message, 'InvalidRequest'); }
function strictJson(raw, limit = REPLY, fractionalNumbers = false) {
  need(raw.length <= limit, 'Service message exceeds its byte limit.');
  const text = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(raw); let at = 0;
  const white = () => { while (at < text.length && ' \t\r\n'.includes(text[at])) at++; };
  function string() {
    const start = at; need(text[at++] === '"', 'JSON string required.');
    while (at < text.length) {
      const c = text[at++]; if (c === '\\') at++; else if (c === '"') {
        const value = JSON.parse(text.slice(start, at));
        for (let i = 0; i < value.length; i++) {
          const unit = value.charCodeAt(i);
          if (unit >= 0xd800 && unit <= 0xdbff) { const low = value.charCodeAt(++i); need(low >= 0xdc00 && low <= 0xdfff, 'Invalid Unicode string.'); }
          else need(unit < 0xdc00 || unit > 0xdfff, 'Invalid Unicode string.');
        }
        return value;
      }
    }
    throw new ServiceError('Protocol', 'Truncated JSON string.');
  }
  function value(depth) {
    need(depth <= 32, 'Service JSON nesting exceeds its limit.'); white(); const c = text[at];
    if (c === '"') return string();
    if (c === '{') {
      at++; const result = Object.create(null), keys = new Set(); white(); if (text[at] === '}') { at++; return result; }
      while (true) {
        white(); const key = string(); need(!keys.has(key), 'Duplicate service JSON field.'); keys.add(key);
        white(); need(text[at++] === ':', 'JSON property separator required.'); result[key] = value(depth + 1); white();
        if (text[at] === '}') { at++; return result; } need(text[at++] === ',', 'JSON object separator required.');
      }
    }
    if (c === '[') {
      at++; const result = []; white(); if (text[at] === ']') { at++; return result; }
      while (true) { result.push(value(depth + 1)); white(); if (text[at] === ']') { at++; return result; } need(text[at++] === ',', 'JSON array separator required.'); }
    }
    for (const [literal, result] of [['true', true], ['false', false], ['null', null]]) {
      if (text.startsWith(literal, at)) { at += literal.length; return result; }
    }
    const token = text.slice(at).match(fractionalNumbers ? /^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?/ : /^-?(?:0|[1-9][0-9]*)/); need(token, 'Canonical JSON value required.');
    at += token[0].length; const result = Number(token[0]);
    // Native renderer timing observations can be fractional. Service replies keep
    // the default exact-integer contract; all physical coordinates remain strings.
    need(fractionalNumbers ? Number.isFinite(result) && Math.abs(result) <= Number.MAX_SAFE_INTEGER : Number.isSafeInteger(result) && String(result) === token[0], 'Exact bounded JSON number required.'); return result;
  }
  const result = value(0); white(); need(at === text.length, 'Trailing JSON data.'); return result;
}

class ServiceClient {
  constructor(configuration, onFailure) {
    this.pending = null; this.retired = new Set(); this.buffer = Buffer.alloc(0); this.stderrBytes = 0;
    this.closed = false; this.stopping = false; this.onFailure = onFailure; this.droppedReplies = 0; this.queue = Promise.resolve();
    this.process = spawn(configuration.dotnetPath, [configuration.servicePath, '--config', configuration.serviceConfigPath],
      { shell: false, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    this.exit = new Promise(resolve => { this.resolveExit = resolve; });
    this.process.once('error', () => { this.closed = true; this.resolveExit(); this.fail(new ServiceError('ServiceUnavailable', 'The project service could not start. Check the configured local runtime and service.')); });
    this.process.once('exit', (code, signal) => {
      this.closed = true; this.exitCode = code; this.exitSignal = signal; this.resolveExit();
      if (!this.stopping) this.fail(new ServiceError('ServiceExited', 'The project service stopped. Save changes and refresh the project.'));
    });
    this.process.stdout.on('data', data => this.receive(data));
    this.process.stdout.on('end', () => { if (!this.stopping) this.fail(new ServiceError('ServiceEof', 'The project service closed its response stream. Refresh the project.')); });
    this.process.stderr.on('data', data => { this.stderrBytes += data.length; if (this.stderrBytes > STDERR) this.fail(new ServiceError('ServiceOutputLimit', 'The project service exceeded its diagnostic output limit.')); });
    this.process.stdin.on('error', () => { if (!this.stopping) this.fail(new ServiceError('ServiceInput', 'The project service is unavailable. Refresh the project.')); });
  }
  receive(data) {
    if (this.stopping) return;
    try {
      let at = 0;
      while (at < data.length) {
        const newline = data.indexOf(10, at), end = newline < 0 ? data.length : newline;
        need(this.buffer.length + end - at <= REPLY, 'Service response exceeds 256 KiB.');
        this.buffer = Buffer.concat([this.buffer, data.subarray(at, end)]);
        if (newline < 0) return;
        const raw = this.buffer; this.buffer = Buffer.alloc(0); at = newline + 1;
        const reply = strictJson(raw), pending = this.pending;
        if (this.retired.delete(reply.requestId)) { this.droppedReplies++; continue; }
        if (pending && !pending.shared && reply.schema === pending.replySchema && reply.requestId === null &&
            reply.contextId === null && reply.data === null && typeof reply.error?.code === 'string' &&
            ['InvalidRequest', 'Stale', 'Unavailable', 'ResourceLimit', 'IntegrityMismatch', 'ForeignContext', 'Unsupported'].includes(reply.outcome) &&
            Object.keys(reply).sort().join(',') === 'contextId,data,error,outcome,requestId,schema') {
          const messages = {
            AmbiguousRoot: 'Set rootMetadataName to the full name of the model you want to open.',
            UnknownRoot: 'The configured root does not occur in the compiled model catalog.',
            ProjectSelection: 'The authored test file belongs to a different root. Select the matching project and test file.'
          };
          this.pending = null; clearTimeout(pending.timer);
          pending.reject(new ServiceError(reply.error.code, messages[reply.error.code] || 'The project could not be opened. Check the configuration and rebuild after source changes.', reply.outcome));
          continue;
        }
        need(pending && reply.schema === pending.replySchema && reply.requestId === pending.requestId,
          'Unexpected or late project response: received '+String(reply.schema)+' / '+String(reply.requestId)+'; expected '+String(pending?.replySchema||'<none>')+' / '+String(pending?.requestId||'<none>')+'.');
        need(Object.keys(reply).sort().join(',') === (pending.shared ? 'contextId,continuation,data,error,outcome,requestId,resourceId,schema,underlyingOutcome' : 'contextId,data,error,outcome,requestId,schema'), 'Closed project reply required.');
        if (pending.shared) need(reply.resourceId === pending.resourceId && typeof reply.underlyingOutcome === 'string', 'Shared resource reply differs.');
        let failure;
        if (!pending.isCurrent()) { this.droppedReplies++; failure = new ServiceError('Canceled', 'Source changed during discovery.', 'Canceled'); }
        else if (reply.outcome !== 'Succeeded') {
          need(reply.data === null && reply.error && typeof reply.error.code === 'string', 'Structured project failure required.');
          failure = new ServiceError(reply.error.code, pending.shared ? String(reply.error.message).slice(0,400) : 'The project source is unavailable or stale. Save changes, rebuild explicitly if needed, then refresh.', reply.outcome);
        }
        // Keep the request reachable by fail() until reply validation has completed.
        this.pending = null; clearTimeout(pending.timer);
        if (failure) pending.reject(failure);
        else pending.resolve(reply);
      }
    } catch (error) { this.lastProtocolError = String(error.message).slice(0,400); this.fail(new ServiceError('Protocol', 'The project service returned malformed or oversized data. Refresh after checking the service.')); }
  }
  discover(owner, generation, sequence, isCurrent, timeoutMilliseconds = 60000, paged = false) {
    return this.request({ owner, generation, sequence, isCurrent, timeoutMilliseconds, operation: 'r1.discover', parameters: paged ? { paged: true } : {}, contextId: null });
  }
  request(options) {
    const operation = () => this.send(options);
    const result = this.queue.then(operation, operation); this.queue = result.catch(() => {}); return result;
  }
  send({ owner, generation, sequence, isCurrent, timeoutMilliseconds = 2000, operation, parameters, contextId, shared = false, resourceId = 'm25-r1-investigation-v1' }) {
    if (this.closed || this.stopping || this.pending) return Promise.reject(new ServiceError('ServiceUnavailable', 'A project query is already running or the service has stopped.'));
    if (!isCurrent()) return Promise.reject(new ServiceError('Canceled', 'The request belongs to a retired source or test run.', 'Canceled'));
    const requestId = owner + '/' + generation + '/' + sequence;
    const raw = Buffer.from(JSON.stringify({ schema: shared ? 'chdl.services.request.v1' : 'chdl.services.r1.request.v1', requestId, operation,
      resourceId, expectedContextId: contextId, parameters }), 'utf8');
    need(raw.length <= REQUEST, 'Project request exceeds 64 KiB.');
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.fail(new ServiceError('QueryTimeout', 'Project discovery timed out. Save changes and refresh.', 'Incomplete')); }, timeoutMilliseconds);
      this.pending = { requestId, resolve, reject, timer, isCurrent, shared, resourceId, replySchema: shared ? 'chdl.services.reply.v1' : 'chdl.services.r1.reply.v1' };
      this.process.stdin.write(Buffer.concat([raw, Buffer.from('\n')]), error => { if (error && !this.stopping) this.fail(new ServiceError('ServiceInput', 'The project service could not receive a request.')); });
    });
  }
  cancelPending() {
    const pending = this.pending; if (!pending) return;
    this.pending = null; clearTimeout(pending.timer); this.retired.add(pending.requestId);
    if (this.retired.size > 32) this.retired.delete(this.retired.values().next().value);
    pending.reject(new ServiceError('Canceled', 'Project discovery was canceled after source changes.', 'Canceled'));
  }
  fail(error) {
    if (this.stopping) return;
    const pending = this.pending; this.pending = null;
    if (pending) { clearTimeout(pending.timer); pending.reject(error); }
    this.onFailure(error); void this.stop().catch(() => {});
  }
  async stop() {
    if (this.closed) return;
    if (this.stopPromise) return this.stopPromise;
    this.stopping = true; this.cancelPending();
    this.stopPromise = (async () => {
      if (this.closed) return;
      this.process.stdin.end();
      const wait = ms => new Promise(resolve => { const timer = setTimeout(() => resolve(false), ms); this.exit.then(() => { clearTimeout(timer); resolve(true); }); });
      if (await wait(5000)) return;
      // Signal only this exact ChildProcess, asking the .NET console cancellation handler to exit.
      this.process.kill('SIGINT');
      if (!await wait(2000)) throw new ServiceError('ServiceStop', 'The owned project service did not stop. Close its project window before reopening.');
    })();
    return this.stopPromise;
  }
}
module.exports = { ServiceClient, ServiceError, strictJson };
