'use strict';
const crypto = require('node:crypto');
const { WorkflowClient } = require('./workflow-client');
const { ServiceError } = require('./service-client');
const ordered = value => Array.isArray(value) ? value.map(ordered) : value && typeof value === 'object' ?
  Object.fromEntries(Object.keys(value).sort().map(k => [k, ordered(value[k])])) : value;
const hash = value => crypto.createHash('sha256').update(value).digest('hex');
const identity = value => hash(Buffer.from(JSON.stringify(ordered(value)), 'utf8'));
const sha = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
function need(ok, code, message) { if (!ok) throw new ServiceError(code, message, code.startsWith('Stale') || code === 'UnsavedSource' ? 'Stale' : 'InvalidRequest'); }
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));

// Shared intent/controller logic. Editor access belongs to each real host's
// callbacks. No webview or request chooses a host, executable, output path or tool.
class WorkflowController {
  constructor(registration, io, onChange = () => {}) {
    this.registration = registration; this.io = io; this.onChange = onChange;
    this.epoch = 0; this.current = null; this.jobs = new Map(); this.starts = new Set(); this.closed = false; this.closing = false; this.plan = null;
  }
  changed() {
    try { this.onChange(this.inspectState()); }
    catch (error) { this.notificationFailure ||= { code: 'WorkflowObserver', message: String(error.message).slice(0, 400) }; }
  }
  inspectState() {
    return { connected: !!this.client && !this.client.closed && !this.closing && !this.closed, route: this.registration.kind,
      closing: this.closing, closed: this.closed, shutdown: this.shutdown || null,
      notificationFailure: this.notificationFailure || null, unsettledStarts: [...this.starts],
      epoch: this.epoch, current: this.current ? { contextId: this.current.contextId, sourceIdentity: this.current.commonSourceIdentity } : null,
      capabilities: this.capabilities || null, plan: this.plan, jobs: [...this.jobs.values()].map(j => j.value),
      lastInspection: this.lastInspection || null, lastFailure: this.lastFailure || null };
  }
  async connect() {
    need(!this.closed && !this.closing && !this.client, 'WorkflowState', 'Open one selected workflow connection.');
    this.client = new WorkflowClient(this.registration, error => { this.lastFailure = { code: error.code, outcome: error.outcome }; this.current = null; this.plan = null; this.epoch++; this.changed(); });
    const reply = await this.client.request('m29.capabilities'); const data = reply.data;
    need(data.schema === 'chdl.services.m29.capabilities.v1' && typeof data.ownerId === 'string' &&
      Array.isArray(data.operations) && data.nativeProfile === 'm17-v1' && data.nativeSchema === 4, 'WorkflowCapabilities', 'The selected route has incompatible capabilities.');
    if (this.registration.applicationAssemblySha256)
      need(data.worker && data.worker.applicationAssemblySha256 === this.registration.applicationAssemblySha256, 'WorkflowProducer', 'The selected workflow application differs from its registration.');
    this.capabilities = data; this.changed(); return data;
  }
  async snapshot() {
    const value = await this.io.readSources();
    need(!value.dirty, 'UnsavedSource', 'Save all workflow sources and the project before evaluating them.');
    need(sha(value.projectHash) && Array.isArray(value.sources) && value.sources.length === 10, 'SourceInventory', 'Ten saved workflow sources and the evaluated project are required.');
    const names = new Set(); let bytes = 0;
    for (const source of value.sources) {
      need(/^h\/[bcefgkprtu]\.cs$/.test(source.path) && !names.has(source.path) && typeof source.text === 'string', 'SourceInventory', 'The selected project source inventory differs.');
      names.add(source.path); const raw = Buffer.from(source.text, 'utf8'); bytes += raw.length;
      need(sha(source.sha256) && hash(raw) === source.sha256 && bytes <= 65536, 'SourceIdentity', 'The saved source bytes differ from the declared inputs.');
    }
    return { projectHash: value.projectHash, sources: value.sources.slice().sort((a, b) => a.path.localeCompare(b.path)) };
  }
  async evaluate() {
    need(this.client && !this.closed && !this.closing, 'WorkflowState', 'Open the selected workflow first.');
    const before = await this.snapshot(); await this.retire('saved');
    const epoch = this.epoch, guard = () => !this.closed && this.epoch === epoch;
    const evaluation = { snapshot: before, epoch }; this.evaluating = evaluation;
    let reply;
    try { reply = await this.client.request('m29.evaluate', before, null, guard); }
    finally { if (this.evaluating === evaluation) this.evaluating = null; }
    const data = reply.data;
    need(data.schema === 'chdl.services.m29.current-project.v1' && sha(data.contextId) && sha(data.commonSourceIdentity) && data.current === true &&
      data.ownerId === this.capabilities.ownerId && data.commonSourceIdentity === identity(data.commonSource), 'WorkflowSource', 'The workflow did not prove the exact saved source authority.');
    const expected = new Map(before.sources.map(s => [s.path, s]));
    need(data.commonSource.projectHash === before.projectHash && Array.isArray(data.commonSource.sources) && data.commonSource.sources.length === 10 &&
      data.commonSource.sources.every(s => expected.has(s.path) && expected.get(s.path).sha256 === s.sha256 && Buffer.byteLength(expected.get(s.path).text, 'utf8') === s.bytes),
      'WorkflowSource', 'The selected route evaluated different source bytes or configuration.');
    const after = await this.snapshot(); need(identity(after) === identity(before) && guard(), 'StaleSource', 'Sources changed while the workflow was evaluating them.');
    this.current = { ...data, snapshot: before, epoch }; this.plan = null; this.changed(); return data;
  }
  async requireCurrent() {
    const current = this.current;
    need(current && !this.closed && !this.closing, 'StaleContext', 'Evaluate the saved workflow sources first.');
    const snapshot = await this.snapshot();
    if (identity(snapshot) !== identity(current.snapshot) || this.current !== current) {
      await this.retire('saved'); throw new ServiceError('StaleSource', 'The workflow sources changed. Evaluate the saved sources again.', 'Stale');
    }
    return current;
  }
  retire(reason = 'dirty') {
    const old = this.current; this.current = null; this.evaluating = null; this.plan = null; this.lastInspection = null; this.epoch++;
    if (this.client) this.client.cancelPending(); this.changed();
    const prior = this.retirement || Promise.resolve();
    this.retirement = (async () => {
      await prior;
      if (!old || !this.client || this.client.closed || this.closed) return;
      try { await this.client.request('m29.retire', { reason }, old.contextId, () => !this.closed, 60000, true); }
      catch (error) { if (!['StaleContext', 'Canceled', 'WorkflowUnavailable'].includes(error.code)) throw error; }
      for (const held of this.jobs.values()) if (held.context === old.contextId && ['Queued', 'Running', 'Canceling'].includes(held.value.state)) {
        await this.client.request('m29.job.cancel', { jobId: held.id }, held.context, () => !this.closed, 60000, true);
        const began = Date.now();
        for (;;) {
          const reply = await this.client.request('m29.job.status', { jobId: held.id }, held.context, () => !this.closed, 60000, true);
          const value = this.validateJob(reply.data.job, held);
          if (!['Queued', 'Running', 'Canceling'].includes(value.state)) {
            need(value.executionStopped === true, 'WorkflowStopUnconfirmed', 'The retired workflow has not confirmed its owned execution stop.'); break;
          }
          need(Date.now() - began < 20000, 'WorkflowStopUnconfirmed', 'The retired workflow has not confirmed its owned execution stop.');
          await pause(100);
        }
      }
      need([...this.jobs.values()].filter(held => held.context === old.contextId).every(held => held.value.executionStopped === true),
        'WorkflowStopUnconfirmed', 'The retired workflow retains an unconfirmed job stop.');
      // Retirement acknowledges invalidation/cancellation, not execution stop
      // for an admitted job whose response was lost. Such intent stays owned.
    })();
    return this.retirement;
  }
  async sourceChanged(reason) {
    if (reason === 'dirty') return this.retire('dirty');
    let observed;
    try { observed = await this.snapshot(); }
    catch { return this.retire('saved'); }
    const expected = this.current?.snapshot || this.evaluating?.snapshot;
    if (expected && identity(observed) !== identity(expected)) return this.retire('saved');
    // Duplicate saved-file notifications for the exact evaluated bytes do not
    // retire a fresh evaluation started by that same explicit editor save.
  }
  validateJob(value, held, notify = true) {
    need(value && value.schema === 'chdl.services.m29.job.v1' && value.jobId === held.id && value.ownerId === this.capabilities.ownerId &&
      value.contextId === held.context && value.sourceIdentity === held.source && value.requestIdentity === held.request && value.deviceActions === 0 &&
      value.retainedArtifactsGrantAuthority === false, 'WorkflowJob', 'The workflow returned a foreign or altered job binding.');
    need(['Queued', 'Running', 'Canceling', 'Completed', 'Failed', 'Canceled', 'TimedOut', 'Stale', 'StopUnconfirmed', 'Released'].includes(value.state), 'WorkflowJob', 'Unknown workflow job state.');
    held.value = value; if (notify) this.changed(); return value;
  }
  async start(operation, parameters, current) {
    need(!this.closed && !this.closing && this.current === current, 'WorkflowState', 'The selected workflow is closing.');
    const intent = { operation, context: current.contextId, idempotencyKey: crypto.randomUUID() };
    this.starts.add(intent);
    let reply;
    try {
      reply = await this.client.request(operation, { ...parameters, idempotencyKey: intent.idempotencyKey }, current.contextId,
        () => this.current === current && !this.closed);
    } catch (error) {
      // A correlated refusal while the same live source/route remains current
      // differs from losing the route before a job admission was observed.
      if (this.current === current && !this.closed && !this.closing && !this.client.closed && !this.client.stopping) this.starts.delete(intent);
      throw error;
    }
    const value = reply.data.job;
    need(value && /^[0-9a-f]{32}$/.test(value.jobId) && sha(value.requestIdentity), 'WorkflowJob', 'A genuine workflow job binding is required.');
    const held = { id: value.jobId, context: current.contextId, source: current.commonSourceIdentity, request: value.requestIdentity, value };
    this.validateJob(value, held, false); this.jobs.set(held.id, held); this.starts.delete(intent); this.changed(); return held;
  }
  async wait(held, current, maximum) {
    const began = Date.now();
    for (;;) {
      need(Date.now() - began <= maximum, 'WorkflowJobDeadline', 'The workflow exceeded its declared job deadline.');
      const reply = await this.client.request('m29.job.status', { jobId: held.id }, held.context,
        () => this.current === current && !this.closed);
      const value = this.validateJob(reply.data.job, held);
      if (!['Queued', 'Running', 'Canceling'].includes(value.state)) {
        need(value.state === 'Completed' && value.executionStopped === true, value.code || 'WorkflowJobFailed', 'The workflow job did not complete successfully.');
        return value;
      }
      await pause(150);
    }
  }
  async test(caseId = 'uart-start-low') {
    need(['uart-start-low', 'intentional-uart-start-high'].includes(caseId), 'WorkflowCase', 'Select a declared hardware assertion.');
    const current = await this.requireCurrent(), held = await this.start('m29.test.start', { caseId }, current);
    const result = await this.wait(held, current, 45000);
    need(result.result && result.result.caseId === caseId && ['Passed', 'Failed'].includes(result.result.outcome) &&
      result.result.sourceIdentity === current.commonSourceIdentity, 'WorkflowAssertion', 'The workflow returned an unrelated assertion.');
    this.lastTest = held.id; this.changed(); return result;
  }
  async inspect(jobId = this.lastTest) {
    const current = await this.requireCurrent(), held = this.jobs.get(jobId);
    need(held && held.context === current.contextId && held.value.kind === 'test', 'ForeignJob', 'Select a native test from this exact source context.');
    const reply = await this.client.request('m29.inspect', { jobId }, held.context, () => this.current === current && !this.closed);
    const data = reply.data, selection = data.selection;
    need(data.schema === 'chdl.services.m29.live-inspection.v1' && data.current === true && data.historical === false && data.sourceIdentity === current.commonSourceIdentity &&
      selection && /^h\/[bcefgkprtu]\.cs$/.test(selection.path), 'WorkflowInspection', 'The failure inspection is not current for these sources.');
    const source = current.snapshot.sources.find(s => s.path === selection.path);
    need(source && selection.sourceHash === source.sha256 && Number.isSafeInteger(selection.start) && Number.isSafeInteger(selection.length) &&
      selection.start >= 0 && selection.length > 0 && selection.start + selection.length <= source.text.length &&
      source.text.slice(selection.start, selection.start + selection.length) === selection.selectedText, 'SourceReadback', 'The selected source span differs.');
    const readback = await this.io.navigate(selection);
    need(this.current === current && readback && readback.path === selection.path && readback.sourceHash === selection.sourceHash && readback.start === selection.start &&
      readback.length === selection.length && readback.selectedText === selection.selectedText && !readback.dirty, 'SourceReadback', 'The real editor did not confirm the selected current source.');
    this.lastInspection = { ...data, editorReadback: readback }; this.changed(); return this.lastInspection;
  }
  async export() {
    const current = await this.requireCurrent(), held = await this.start('m29.export.start', {}, current);
    const result = await this.wait(held, current, 75000);
    need(result.result.manifestIdentity === identity(result.result.manifest) && result.result.manifest.source === current.commonSourceIdentity,
      'ExportManifest', 'The HDL export manifest differs from the current source.');
    return result;
  }
  async planBuild() {
    const current = await this.requireCurrent();
    const reply = await this.client.request('m29.build.plan', {}, current.contextId, () => this.current === current && !this.closed);
    const plan = reply.data;
    need(plan.commonManifestIdentity === identity(plan.commonManifest) && plan.planIdentity === identity(plan.binding) &&
      plan.binding.ownerId === this.capabilities.ownerId && plan.binding.contextId === current.contextId && plan.binding.commonManifestIdentity === plan.commonManifestIdentity &&
      plan.commonManifest.sourceIdentity === current.commonSourceIdentity && plan.commonManifest.deviceActions === 0,
      'BuildManifest', 'The common hardware-build manifest or its owner binding differs.');
    this.plan = plan; this.changed(); return plan;
  }
  async build() {
    const current = await this.requireCurrent(), plan = this.plan || await this.planBuild();
    const held = await this.start('m29.build.start', { planIdentity: plan.planIdentity, commonManifestIdentity: plan.commonManifestIdentity }, current);
    const result = await this.wait(held, current, 1210000);
    need(result.result.status === 'R1BuildVerified' && result.result.commonManifestIdentity === plan.commonManifestIdentity && result.result.planIdentity === plan.planIdentity,
      'BuildVerification', 'The actual hardware build did not verify the selected common manifest.');
    return result;
  }
  async repair() {
    const snapshot = await this.snapshot(), source = snapshot.sources.find(s => s.path === 'h/c.cs');
    need(source && source.text.split('[MemoryDepth(4)]').length === 2, 'RepairNotApplicable', 'The selected repair requires the declared UART4 fixture.');
    await this.retire('saved');
    await this.io.repair({ path: source.path, sourceHash: source.sha256, from: '[MemoryDepth(4)]', to: '[MemoryDepth(217)]' });
    const fresh = await this.snapshot();
    need(fresh.sources.find(s => s.path === source.path).text === source.text.replace('[MemoryDepth(4)]', '[MemoryDepth(217)]'),
      'RepairReadback', 'The real editor did not save the exact declared repair.');
    return this.evaluate();
  }
  async cancel() {
    need(this.client && !this.closed && !this.closing, 'WorkflowState', 'Open the registered workflow first.');
    const active = [...this.jobs.values()].filter(j => ['Queued', 'Running', 'Canceling'].includes(j.value.state));
    for (const held of active) {
      await this.client.request('m29.job.cancel', { jobId: held.id }, held.context, () => !this.closed, 60000, true);
      const began = Date.now();
      for (;;) {
        const reply = await this.client.request('m29.job.status', { jobId: held.id }, held.context, () => !this.closed, 60000, true);
        const value = this.validateJob(reply.data.job, held);
        if (!['Queued', 'Running', 'Canceling'].includes(value.state)) {
          need(value.executionStopped === true, 'WorkflowStopUnconfirmed', 'The canceled execution has not confirmed stop.'); break;
        }
        need(Date.now() - began < 20000, 'WorkflowStopUnconfirmed', 'The canceled execution has not confirmed stop.');
        await pause(100);
      }
    }
    need(this.starts.size === 0 && [...this.jobs.values()].every(held => held.value.executionStopped === true),
      'WorkflowStopUnconfirmed', 'The workflow retains an unconfirmed job stop.');
    return { canceledJobs: active.map(j => j.id), executionStopped: true };
  }
  stop() {
    if (this.stopPromise) return this.stopPromise;
    this.closing = true;
    const client = this.client;
    const attempt = (async () => {
      let transport = null, transportFailure = null;
      try { await this.retire('closed'); }
      catch (error) { this.retirementFailure ||= error; }
      finally {
        this.closed = true;
        try {
          transport = client ? await client.stop() : { transportExitObserved: false,
            transportCloseObserved: true, processStarted: false, exitCode: null };
        } catch (error) { transport = client.stopReceipt || null; transportFailure = error; }
      }
      if (!this.retirementFailure && (this.starts.size || [...this.jobs.values()].some(held => held.value.executionStopped !== true)))
        this.retirementFailure = new ServiceError('WorkflowStopUnconfirmed', 'The original workflow owner retains unconfirmed job execution or admission.', 'Unavailable');
      const failure = error => error ? { code: error.code || 'WorkflowUnavailable',
        outcome: error.outcome || 'Unavailable', message: String(error.message).slice(0, 400) } : null;
      this.shutdown = { retirementFailure: failure(this.retirementFailure), transport,
        transportFailure: failure(transportFailure), workerDispositionConfirmed: !this.retirementFailure &&
          this.starts.size === 0 && [...this.jobs.values()].every(held => held.value.executionStopped === true) };
      this.changed();
      if (this.retirementFailure) throw this.retirementFailure;
      if (transportFailure) throw transportFailure;
      return transport;
    })();
    this.stopPromise = attempt;
    void attempt.catch(() => { if (this.stopPromise === attempt) this.stopPromise = null; });
    return attempt;
  }
}
module.exports = { WorkflowController, workflowIdentity: identity };
