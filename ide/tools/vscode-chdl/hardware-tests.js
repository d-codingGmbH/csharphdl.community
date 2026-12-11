'use strict';
const vscode = require('vscode');
const { ServiceError } = require('./service-client');
const TERMINAL = new Set(['Completed', 'Canceled', 'Errored', 'Stale', 'Released']);
const HASH = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
function need(value, message) { if (!value) throw new ServiceError('TestResult', message, 'InvalidRequest'); }
function same(left, right) { return JSON.stringify(left) === JSON.stringify(right); }
function value(sample) {
  return sample && Number.isInteger(sample.width) && sample.width >= 1 && sample.width <= 4096 && typeof sample.signed === 'boolean' &&
    ['Bits4', 'Logic4', 'Predicate'].includes(sample.domain) && (sample.domain === 'Bits4' || sample.width === 1 && !sample.signed) &&
    typeof sample.bits === 'string' && sample.bits.length === sample.width && /^[01XZ]+$/.test(sample.bits) && (sample.domain !== 'Predicate' || /^[01]+$/.test(sample.bits));
}
class HardwareTests {
  constructor(controller, state, location, onStale) {
    this.controller = controller; this.state = state; this.location = location; this.onStale = onStale;
    this.sequence = 0; this.active = null; this.retained = null; this.currentJob = null; this.lastRun = null;
    this.diagnostics = vscode.languages.createDiagnosticCollection('csharphdl.hardware.tests');
    this.profile = controller.createRunProfile('Run hardware tests', vscode.TestRunProfileKind.Run,
      (request, token) => this.execute(request, token), true);
  }
  current(run) {
    const state = this.state();
    return !state.disposed && !run.stale && state.status === 'Current' && state.owner === run.owner && state.generation === run.generation && state.contextId === run.contextId;
  }
  async rpc(run, operation, parameters) {
    const reply = await run.client.request({ owner: run.owner, generation: run.generation, sequence: 'test/' + (++this.sequence), operation,
      parameters, contextId: run.contextId, timeoutMilliseconds: 2000, isCurrent: () => !run.client.closed && !run.client.stopping });
    const job = reply.data?.job;
    need(job?.schema === 'chdl.services.r1.test-job.v1' && /^[0-9a-f]{32}$/.test(job.jobId) && HASH(job.requestIdentity) &&
      ['Queued', 'Running', 'Canceling', 'Completed', 'Canceled', 'Errored', 'Stale', 'Released'].includes(job.state) && typeof job.cancelRequested === 'boolean', 'Malformed owned hardware job.');
    if (run.job) need(job.jobId === run.job.jobId && job.requestIdentity === run.job.requestIdentity, 'Hardware job identity changed.');
    need(job.state === 'Completed' ? job.result && job.error === null : job.result === null,
      'Incomplete or failed jobs must not contain invented native cases.');
    run.job = job; this.currentJob = job; return job;
  }
  async cancel(run) {
    run.cancelRequested = true; run.cancelRequestedAt ??= Date.now();
    if (!run.job || TERMINAL.has(run.job.state)) return;
    if (!run.cancelPromise) {
      run.cancelPromise = this.rpc(run, 'r1.test.cancel', { jobId: run.job.jobId }).then(job => {
        run.cancelAcknowledgementMilliseconds = Date.now() - run.cancelRequestedAt;
        need((job.cancelRequested || TERMINAL.has(job.state)) && run.cancelAcknowledgementMilliseconds <= 250, 'Hardware cancellation was not acknowledged within its bound.');
        return job;
      });
    }
    return run.cancelPromise;
  }
  async drain(run) {
    if (run.drainPromise) return run.drainPromise;
    if (!run.job || TERMINAL.has(run.job.state)) return;
    if (!run.drainPromise) run.drainPromise = (async () => {
      await this.cancel(run); const began = run.cancelRequestedAt;
      while (!TERMINAL.has(run.job.state) && Date.now() - began < 2000) {
        await sleep(25); await this.rpc(run, 'r1.test.status', { jobId: run.job.jobId });
      }
      run.cancelStopMilliseconds = Date.now() - began;
      need(TERMINAL.has(run.job.state) && run.cancelStopMilliseconds <= 2000, 'The owned hardware job did not stop within its bound.');
      run.terminalState = run.job.state;
    })();
    return run.drainPromise;
  }
  async release(run) {
    if (run?.releasePromise) return run.releasePromise;
    if (!run?.job || run.job.state === 'Released') return;
    if (!run.releasePromise) run.releasePromise = (async () => {
      need(TERMINAL.has(run.job.state), 'An active native job must stop before release.');
      run.terminalState ??= run.job.state;
      if (!run.client.closed && !run.client.stopping) {
        const job = await this.rpc(run, 'r1.test.release', { jobId: run.job.jobId }); need(job.state === 'Released', 'Owned hardware result was not released.');
      }
      if (this.retained === run) this.retained = null;
      if (this.lastRun?.jobId === run.job.jobId) this.lastRun.traceAvailable = false;
    })();
    return run.releasePromise;
  }
  invalidate() {
    this.onInvalidated?.();
    try { this.diagnostics.clear(); this.controller.invalidateTestResults(); } catch (_) { /* Already disposed during host shutdown. */ }
    if (this.lastRun) { this.lastRun.sourceStatus = 'Stale'; this.lastRun.stale = true; this.lastRun.traceAvailable = false; }
    if (this.active) { const run = this.active; run.stale = true; void this.cancel(run).catch(error => { run.cleanupError = error.message; }); }
  }
  async retire(client) {
    const run = this.active;
    if (run?.client === client) { run.stale = true; await this.drain(run); await run.done; }
    if (this.retained?.client === client) await this.release(this.retained);
  }
  async result(run) {
    let result = run.job.result;
    need(['chdl.services.r1.test-result.v1', 'chdl.services.r1.test-result.v2', 'chdl.services.r1.test-result.v3'].includes(result?.schema) && result.contextId === run.contextId && result.sourceGeneration === String(run.generation) &&
      result.requestIdentity === run.job.requestIdentity && HASH(result.nativeRequestIdentity) && HASH(result.mapIdentity) && HASH(result.archiveIdentity) &&
      typeof result.traceToken === 'string' && result.traceToken.length > 0 && result.traceToken.length <= 192 && result.backend === 'interpreter', 'Native result identity is not the selected current request.');
    if (result.schema === 'chdl.services.r1.test-result.v2' || result.recording)
      need(result.recording?.complete === true && HASH(result.recording.traceHash) && HASH(result.recording.indexIdentity) &&
        Number.isSafeInteger(result.recording.samples) && result.recording.samples > 0, 'The indexed native recording is incomplete.');
    if (result.schema === 'chdl.services.r1.test-result.v3') {
      need(result.caseCount === run.cases.length && Number.isSafeInteger(result.assignmentCount) && result.assignmentCount > 0, 'SDK suite summary differs from its owned selection.');
      const cases = [];
      while (cases.length < result.caseCount) {
        const offset = cases.length;
        const { data } = await run.client.request({ owner: run.owner, generation: run.generation, sequence: 'test/' + (++this.sequence),
          operation: 'r1.test.page', parameters: { jobId: run.job.jobId, offset }, contextId: run.contextId, isCurrent: () => this.current(run) });
        need(data.contextId === run.contextId && data.sourceGeneration === String(run.generation) && data.collection === 'cases' &&
          data.offset === offset && data.total === result.caseCount && Array.isArray(data.items) && data.items.length >= 1 &&
          data.items.length <= 128 && offset + data.items.length <= result.caseCount, 'Owned SDK case page differs from its commitment.');
        cases.push(...data.items);
        need(data.nextOffset === (cases.length === result.caseCount ? null : cases.length), 'Owned SDK case page is missing or overlapping.');
      }
      need(cases.filter(item => item.status === 'Failed').length === result.failedCount, 'Owned SDK failure count differs from its result pages.');
      result = { ...result, cases };
    }
    need(Array.isArray(result.cases) && result.cases.length === run.cases.length && new Set(result.cases.map(item => item.id)).size === run.cases.length, 'Native result must include exactly the selected cases.');
    const declarations = new Map(run.cases.map(item => [item.id, item]));
    for (const item of result.cases) {
      const declaration = declarations.get(item.id), position = item.position;
      need(declaration && ['Passed', 'Failed'].includes(item.status) && item.instanceId === declaration.instanceId && item.instancePath === declaration.instancePath &&
        item.signalId === declaration.signalId && item.time === declaration.time && item.phase === declaration.phase && same(item.definitionSource, declaration.definitionSource) &&
        value(item.expected) && value(item.actual) && (item.status === 'Passed') === same(item.expected, item.actual) && position?.isComplete === true &&
        position.time === item.time && position.phase === item.phase && ['frameOrdinal', 'sampleOrdinal', 'delta'].every(key => Number.isSafeInteger(position[key]) && position[key] >= 0), 'Native case coordinates, values or completeness differ from the authored case.');
      need(item.status === 'Passed' ? item.diagnostic === null : item.diagnostic?.code === 'CHDL_ASSERTION' &&
        same(item.diagnostic.definitionSource, item.definitionSource) && same(item.diagnostic.relatedSource, item.signalSource) &&
        item.diagnostic.instanceId === item.instanceId && item.diagnostic.signalId === item.signalId, 'Authored assertion diagnostic is not bound to the native occurrence.');
    }
    need(result.outcome === (result.cases.every(item => item.status === 'Passed') ? 'Passed' : 'AssertionFailed'), 'Native aggregate outcome contradicts its cases.');
    return result;
  }
  publish(run, result) {
    const entries = new Map(), occurrences = new Set(), messages = new Map(), cache = new Map();
    for (const item of result.cases) {
      if (item.status === 'Passed') continue;
      const definition = this.location(item.definitionSource, cache), related = this.location(item.signalSource, cache);
      const text = `Authored expectation mismatch: expected ${item.expected.bits}, observed ${item.actual.bits} at ${item.instancePath}. Check the authored expected value; this is not a C# or RTL compiler diagnostic.`;
      const message = new vscode.TestMessage(text); message.location = new vscode.Location(definition.uri, definition.range);
      message.expectedOutput = item.expected.bits; message.actualOutput = item.actual.bits; messages.set(item.id, message);
      const key = [item.id, item.definitionSource.hash, item.definitionSource.start, item.definitionSource.length, 'CHDL_ASSERTION', item.instanceId,
        item.position.frameOrdinal, item.position.sampleOrdinal].join('/');
      if (occurrences.has(key)) continue; occurrences.add(key);
      const diagnostic = new vscode.Diagnostic(definition.range, text, vscode.DiagnosticSeverity.Error);
      diagnostic.code = 'CHDL_ASSERTION'; diagnostic.source = 'C# HDL hardware tests';
      diagnostic.relatedInformation = [new vscode.DiagnosticRelatedInformation(new vscode.Location(related.uri, related.range),
        `Observed ${item.instancePath} (${item.instanceId}), signal ${item.signalId}, time ${item.time}, ${item.phase}, delta ${item.position.delta}.`)];
      const uri = definition.uri.toString(); if (!entries.has(uri)) entries.set(uri, [definition.uri, []]); entries.get(uri)[1].push(diagnostic);
    }
    need(this.current(run), 'Sources changed before the native result could be published.');
    this.diagnostics.clear(); this.diagnostics.set([...entries.values()]);
    const items = new Map(run.items.map(item => [item.id, item]));
    for (const item of result.cases) {
      const native = items.get(run.contextId + '/' + item.id);
      if (item.status === 'Passed') run.native.passed(native); else run.native.failed(native, messages.get(item.id));
    }
  }
  async execute(request, token) {
    const native = this.controller.createTestRun(request, 'C# HDL hardware tests');
    const items = (request.include || this.items()).filter(item => !request.exclude?.some(excluded => excluded.id === item.id));
    const state = this.state();
    const selected = new Set(items.map(item => item.id));
    const run = { native, items, owner: state.owner, generation: state.generation, contextId: state.contextId, client: state.client,
      cases: (state.model?.tests || []).filter(test => selected.has(state.contextId + '/' + test.id)), cancelRequested: false, stale: false };
    run.done = new Promise(resolve => { run.resolveDone = resolve; });
    for (const item of items) native.enqueued(item);
    const subscriptions = []; let accepted = false;
    try {
      need(!this.active, 'Another hardware test run is active. Stop it before starting a new run.');
      need(this.current(run) && run.client && run.cases.length === items.length && items.length > 0, 'Save sources and refresh the current project before running its selected tests.');
      this.active = run; accepted = true; this.diagnostics.clear();
      if (this.retained) { this.onInvalidated?.(); await this.release(this.retained); }
      this.lastRun = { sourceStatus: 'Current', selectedCaseIds: run.cases.map(item => item.id), contextId: run.contextId, jobId: null,
        requestIdentity: null, terminalState: null, result: null, error: null, canceled: false, stale: false, traceAvailable: false };
      for (const cancellation of new Set([token, native.token].filter(Boolean))) {
        if (cancellation.isCancellationRequested) run.cancelRequested = true;
        subscriptions.push(cancellation.onCancellationRequested(() => { void this.cancel(run).catch(error => { run.cleanupError = error.message; }); }));
      }
      if (run.cancelRequested) { for (const item of items) native.skipped(item); this.lastRun.canceled = true; this.lastRun.terminalState = 'CanceledBeforeStart'; return; }
      for (const item of items) native.started(item);
      const all = state.model.schema === 'chdl.services.r1.discovery.v2' && run.cases.length === state.model.tests.length;
      await this.rpc(run, 'r1.test.start', all ? { all: true } : { caseIds: run.cases.map(item => item.id).sort() });
      this.lastRun.jobId = run.job.jobId; this.lastRun.requestIdentity = run.job.requestIdentity;
      const began = Date.now();
      while (!TERMINAL.has(run.job.state)) {
        if (!this.current(run)) run.stale = true;
        if (run.cancelRequested || run.stale) { await this.drain(run); break; }
        need(Date.now() - began <= 60000, 'Hardware test run exceeded its finite deadline.');
        await sleep(50); await this.rpc(run, 'r1.test.status', { jobId: run.job.jobId });
      }
      run.terminalState = run.job.state; this.lastRun.terminalState = run.job.state;
      if (run.job.state === 'Completed' && this.current(run)) {
        const result = await this.result(run); this.publish(run, result); run.result = result; this.retained = run;
        this.lastRun.result = Object.fromEntries(['schema', 'outcome', 'contextId', 'sourceGeneration', 'requestIdentity', 'nativeRequestIdentity', 'traceToken', 'mapIdentity', 'archiveIdentity', 'cases'].map(key => [key, result[key]]));
        if (result.schema === 'chdl.services.r1.test-result.v3') {
          this.lastRun.result.caseCount = result.caseCount;
          this.lastRun.result.failedCount = result.failedCount;
          this.lastRun.result.cases = result.cases.filter(item => item.status === 'Failed').slice(0, 4);
          this.lastRun.selectedCaseIds = this.lastRun.selectedCaseIds.slice(0, 128);
        }
        this.lastRun.traceAvailable = result.schema !== 'chdl.services.r1.test-result.v3' || Boolean(result.recording);
      } else if (run.stale || run.job.state === 'Stale') {
        this.lastRun.stale = true; this.lastRun.sourceStatus = 'Stale'; this.onStale();
        for (const item of items) native.skipped(item);
      } else if (run.job.state === 'Canceled') {
        this.lastRun.canceled = true; for (const item of items) native.skipped(item);
      } else {
        this.lastRun.error = run.job.error;
        for (const item of items) native.errored(item, new vscode.TestMessage(run.job.error?.message || 'The native hardware run could not complete.'));
      }
      native.appendOutput(`Hardware tests: ${run.job.result?.outcome || run.job.state}.\r\n`);
    } catch (error) {
      if (accepted && this.lastRun) this.lastRun.error = { code: error.code || 'TestRunError', message: error.message };
      if (run.stale || !this.current(run)) { for (const item of items) native.skipped(item); }
      else for (const item of items) native.errored(item, new vscode.TestMessage(error.message));
    } finally {
      for (const subscription of subscriptions) subscription.dispose();
      if (accepted && this.retained !== run) {
        try { await this.drain(run); await this.release(run); } catch (error) {
          this.lastRun.cleanupError = error.message;
          try { await run.client.stop(); } catch (stopError) { this.lastRun.cleanupError += ' ' + stopError.message; }
        }
      }
      if (accepted && this.lastRun) {
        this.lastRun.terminalState ??= run.terminalState || (TERMINAL.has(run.job?.state) ? run.job.state : null);
        this.lastRun.canceled ||= run.terminalState === 'Canceled' || run.cancelRequested && !run.job;
        this.lastRun.stale ||= run.stale; if (run.stale) this.lastRun.sourceStatus = 'Stale';
        this.lastRun.cancelAcknowledgementMilliseconds = run.cancelAcknowledgementMilliseconds ?? null;
        this.lastRun.cancelStopMilliseconds = run.cancelStopMilliseconds ?? null;
      }
      if (this.active === run) this.active = null;
      try { native.end(); } finally { run.resolveDone(); }
    }
  }
  items() { const items = []; this.controller.items.forEach(item => items.push(item)); return items; }
  async runSelected(caseIds, token) {
    need(Array.isArray(caseIds) && caseIds.length > 0 && new Set(caseIds).size === caseIds.length, 'Select distinct authored hardware tests.');
    const state = this.state(), items = caseIds.map(id => this.controller.items.get(state.contextId + '/' + id));
    need(items.every(Boolean), 'A selected hardware test is unknown or belongs to another source context.');
    await this.execute(new vscode.TestRunRequest(items, undefined, this.profile), token);
  }
  inspect() { return { currentJob: this.currentJob, activeJobId: this.active?.job?.jobId || null, lastRun: this.lastRun }; }
  async dispose() { this.invalidate(); await this.retire(this.state().client); this.profile.dispose(); this.diagnostics.dispose(); }
}
module.exports = { HardwareTests };
