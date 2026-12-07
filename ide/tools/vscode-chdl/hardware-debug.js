'use strict';
// VS Code owns the adapter process. Runtime/connection paths are operator configuration only.
const vscode = require('vscode'), fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { TextDecoder } = require('node:util');
const { strictJson, ServiceError } = require('./service-client');
const TYPE = 'csharphdl-hardware', FILE = '.chdl-m26-debug.json', MAX = 262144;
const PHASES = ['Before', 'Stimulus', 'IntakeSettle', 'PreCommit', 'Evaluate', 'Commit', 'Propagate', 'Settled', 'StartupSettled'];
const digest = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const hash = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const text = value => typeof value === 'string' && value.length > 0 && value.length <= 192 && !/[\x00-\x1f\x7f]/.test(value);
function need(ok, code) { if (!ok) throw new ServiceError(code, 'Hardware debug is unavailable (' + code + '). Check the registered profile.', 'InvalidRequest'); }
function closed(value, keys, optional = []) { need(value && typeof value === 'object' && !Array.isArray(value) && keys.every(k => Object.hasOwn(value, k)) && Object.keys(value).every(k => keys.includes(k) || optional.includes(k)), 'ClosedDebugConfiguration'); }
function copy(value) { const raw = Buffer.from(JSON.stringify(value)); need(raw.length <= MAX, 'DebugDataLimit'); return strictJson(raw, MAX); }
function codeOf(error) { return [error?.code, error?.message].find(code => typeof code === 'string' && /^[A-Za-z][A-Za-z0-9]{0,95}$/.test(code)) || 'AdapterRequestFailed'; }
function ordinary(file, directory = false) {
  need(typeof file === 'string' && path.isAbsolute(file) && path.normalize(file) === file, 'OperatorPath');
  let current = path.parse(file).root;
  for (const part of file.slice(current.length).split(path.sep).filter(Boolean)) { need(fs.readdirSync(current).includes(part), 'OperatorPathCase'); current = path.join(current, part); need(!fs.lstatSync(current).isSymbolicLink(), 'LinkedOperatorPath'); }
  need(directory ? fs.statSync(file).isDirectory() : fs.statSync(file).isFile(), 'OrdinaryOperatorPath'); return file;
}
function read(file, limit = 65536) {
  ordinary(file); const fd = fs.openSync(file, 'r');
  try {
    const before = fs.fstatSync(fd, { bigint: true }); need(before.size > 0n && before.size <= BigInt(limit), 'OperatorFileLimit');
    const bytes = Buffer.alloc(Number(before.size) + 1); let count = 0, n;
    while (count < bytes.length && (n = fs.readSync(fd, bytes, count, bytes.length - count, null)) !== 0) count += n;
    const after = fs.fstatSync(fd, { bigint: true }), actual = fs.lstatSync(file, { bigint: true }); ordinary(file);
    need(BigInt(count) === before.size && [after, actual].every(s => s.dev === before.dev && s.ino === before.ino && s.size === before.size && s.mtimeNs === before.mtimeNs), 'OperatorFileChanged');
    return bytes.subarray(0, count);
  } finally { fs.closeSync(fd); }
}
function sourcePath(root, source) {
  closed(source, ['path', 'hash', 'sourceUtf16Length', 'start', 'length']);
  need(typeof source.path === 'string' && source.path.length <= 1024 && !/[\\:\x00-\x1f\x7f]/.test(source.path) && !source.path.startsWith('/') && source.path.split('/').every(p => p && p !== '.' && p !== '..') && hash(source.hash) && Number.isSafeInteger(source.sourceUtf16Length) && Number.isSafeInteger(source.start) && Number.isSafeInteger(source.length) && source.start >= 0 && source.length > 0 && source.start + source.length <= source.sourceUtf16Length, 'SourceWitness');
  const file = path.join(root, ...source.path.split('/')); need(file.startsWith(root + path.sep), 'ForeignSource');
  const raw = read(file, 1048576), value = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(raw);
  need(digest(raw) === source.hash && value.length === source.sourceUtf16Length, 'StaleSource'); return { file, value };
}

class HardwareDebug {
  constructor(context) {
    this.sessions = new Map(); this.breakpoints = new Map(); this.resolved = new Map(); this.disposed = false;
    this.status = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 9); this.status.name = 'C# HDL hardware debug';
    this.subscriptions = [this.status,
      vscode.debug.registerDebugConfigurationProvider(TYPE, {
        provideDebugConfigurations: folder => this.configuration(folder).profiles.map(p => ({ type: TYPE, request: 'launch', name: p.label, runManifestId: p.runManifestId })),
        resolveDebugConfiguration: async (folder, configuration) => this.resolve(folder, configuration)
      }),
      vscode.debug.registerDebugAdapterDescriptorFactory(TYPE, { createDebugAdapterDescriptor: session => this.descriptor(session) }),
      vscode.debug.registerDebugAdapterTrackerFactory(TYPE, { createDebugAdapterTracker: session => this.tracker(session) }),
      vscode.debug.onDidTerminateDebugSession(session => { const entry = this.sessions.get(session.id); if (entry) { entry.sessionEnded = true; entry.closed = true; if (entry.state !== 'Stale') entry.state = 'Closed'; entry.resolveClosed(); this.paint(); } }),
      vscode.workspace.onDidChangeTextDocument(event => { if (event.contentChanges.length) this.invalidate(event.document.uri); }),
      vscode.workspace.onDidSaveTextDocument(document => this.invalidate(document.uri)),
      vscode.workspace.onDidDeleteFiles(event => { for (const uri of event.files) this.invalidate(uri); })];
    const commands = {
      'chdl.hardware.start': id => this.start(id),
      'chdl.hardware.stepObservation': () => this.step({ kind: 'observation', phase: null, delta: null, edge: null }),
      'chdl.hardware.stepPhase': async () => { const phase = await vscode.window.showQuickPick(PHASES, { placeHolder: 'Next actual hardware phase' }); if (phase) return this.step({ kind: 'phase', phase, delta: null, edge: null }); },
      'chdl.hardware.stepDelta': async () => { const phase = await vscode.window.showQuickPick(['IntakeSettle', 'Propagate'], { placeHolder: 'Actual settling phase' }); if (!phase) return; const raw = await vscode.window.showInputBox({ prompt: 'Absolute delta (1–64)', validateInput: v => /^(?:[1-9]|[1-5][0-9]|6[0-4])$/.test(v) ? null : 'Enter 1–64.' }); if (raw) return this.step({ kind: 'delta', phase, delta: Number(raw), edge: null }); },
      'chdl.hardware.stepClock': async () => { const edge = await vscode.window.showQuickPick(['rising', 'falling', 'either'], { placeHolder: 'Next actual canonical clock edge' }); if (edge) return this.step({ kind: 'clock', phase: null, delta: null, edge }); },
      'chdl.hardware.conditionalBreakpoint': () => this.conditionPrompt(),
      'chdl.hardware.buildPlan': () => this.planBuild(), 'chdl.hardware.buildStart': () => this.startBuild(),
      'chdl.hardware.buildStatus': () => this.statusBuild(), 'chdl.hardware.buildCancel': () => this.cancelBuild(),
      'chdl.hardware.buildRelease': () => this.releaseBuild(), 'chdl.hardware.cancelNative': () => this.cancelNative(),
      'chdl.hardware.disconnect': () => this.disconnect()
    };
    for (const [id, action] of Object.entries(commands)) this.subscriptions.push(vscode.commands.registerCommand(id, async (...args) => {
      try { return await action(...args); } catch (error) { const code = codeOf(error); void vscode.window.showErrorMessage('Hardware debug unavailable (' + code + '). Check the selected registered profile.'); throw error; }
    }));
    context.subscriptions.push({ dispose: () => { void this.dispose().catch(() => {}); } });
  }
  configuration(folder) {
    need(!this.disposed && vscode.workspace.isTrusted, 'TrustedWorkspaceRequired');
    const candidates = (vscode.workspace.workspaceFolders || []).filter(f => fs.existsSync(path.join(f.uri.fsPath, FILE)));
    need(candidates.length === 1 && (!folder || folder.uri.toString() === candidates[0].uri.toString()), 'RegisteredWorkspaceRequired');
    folder = candidates[0]; ordinary(folder.uri.fsPath, true);
    const raw = read(path.join(folder.uri.fsPath, FILE)), config = strictJson(raw, 65536);
    closed(config, ['schema', 'nodePath', 'adapterPath', 'profiles']);
    need(config.schema === 'chdl.services.m26.vscode-registration.v1' && Array.isArray(config.profiles) && config.profiles.length >= 1 && config.profiles.length <= 8, 'DebugRegistration');
    ordinary(config.nodePath); ordinary(config.adapterPath); const ids = new Set(), manifests = new Set();
    for (const profile of config.profiles) {
      closed(profile, ['id', 'label', 'registrationPath', 'runManifestId']);
      need(text(profile.id) && text(profile.label) && hash(profile.runManifestId) && !ids.has(profile.id) && !manifests.has(profile.runManifestId), 'DebugProfileIdentity');
      ids.add(profile.id); manifests.add(profile.runManifestId);
      const registration = strictJson(read(profile.registrationPath), 65536);
      need(['chdl.services.m26.dap-registration.v1', 'chdl.services.m26.dap-remote-registration.v1'].includes(registration.schema) && registration.workspaceRoot === folder.uri.fsPath && registration.runManifestId === profile.runManifestId, 'DebugProfileBinding');
    }
    return { ...config, folder, configurationHash: digest(raw) };
  }
  async resolve(folder, value) {
    const configuration = this.configuration(folder);
    closed(value, [], ['type', 'request', 'name', 'runManifestId', 'noDebug', '__configurationTarget', '__sessionId']);
    need((value.type === undefined || value.type === TYPE) && (value.request === undefined || value.request === 'launch') && value.noDebug !== true, 'HardwareLaunchOnly');
    let selected = configuration.profiles.find(p => p.runManifestId === value.runManifestId);
    if (value.runManifestId !== undefined) need(selected, 'UnknownRunManifest');
    if (!selected) selected = await vscode.window.showQuickPick(configuration.profiles.map(p => ({ label: p.label, profile: p })), { placeHolder: 'Select registered hardware debug profile' }).then(v => v?.profile);
    if (!selected) return undefined;
    need(!this.live().length, 'HardwareSessionBusy'); this.clean(configuration.folder);
    this.resolved.set(selected.runManifestId, configuration.configurationHash);
    return { type: TYPE, request: 'launch', name: selected.label, runManifestId: selected.runManifestId };
  }
  descriptor(session) {
    const configuration = this.configuration(session.workspaceFolder), profile = configuration.profiles.find(p => p.runManifestId === session.configuration.runManifestId);
    need(profile && this.resolved.get(profile.runManifestId) === configuration.configurationHash && this.live().every(e => e.id === session.id), 'DebugProfileBinding'); this.clean(configuration.folder);
    const entry = this.entry(session); entry.profileId = profile.id; entry.label = profile.label; entry.runManifestId = profile.runManifestId;
    entry.root = configuration.folder.uri.fsPath; entry.configurationHash = configuration.configurationHash;
    return new vscode.DebugAdapterExecutable(configuration.nodePath, [configuration.adapterPath, '--registration', profile.registrationPath]);
  }
  entry(session) {
    if (this.sessions.has(session.id)) return this.sessions.get(session.id);
    for (const [id, old] of this.sessions) if (old.closed && this.sessions.size >= 2) this.sessions.delete(id);
    need(this.sessions.size < 2, 'DebugSessionLimit');
    const entry = { id: session.id, session, state: 'Starting', sourceStatus: 'Current', closed: false, sessionEnded: false, exited: false, retired: false, pending: new Map(), description: null, snapshot: null, lastStop: null, lastBuild: null, lastPlan: null, lastError: null, exitCode: null, exitSignal: null, disconnectConfirmed: false, stopUnconfirmed: false };
    entry.closedPromise = new Promise(resolve => { entry.resolveClosed = resolve; });
    entry.exitedPromise = new Promise(resolve => { entry.resolveExited = resolve; }); this.sessions.set(session.id, entry); return entry;
  }
  tracker(session) {
    const entry = this.entry(session);
    return {
      onWillReceiveMessage: message => { if (message.type === 'request' && entry.pending.size < 8) entry.pending.set(message.seq, message.command); },
      onDidSendMessage: message => {
        try {
          need(Buffer.byteLength(JSON.stringify(message)) <= MAX, 'DebugDataLimit');
          if (message.type === 'response') {
            const command = entry.pending.get(message.request_seq); entry.pending.delete(message.request_seq);
            if (command === 'disconnect' && message.command === 'disconnect' && message.success === true) {
              closed(message.body, ['chdl']); closed(message.body.chdl, ['ownedBackendStopped']);
              need(message.body.chdl.ownedBackendStopped === true, 'DisconnectConfirmation'); entry.disconnectConfirmed = true;
            }
            if (message.success === false) { entry.lastError = codeOf({ message: message.message }); if (!['StaleFrame', 'StaleVariables'].includes(entry.lastError) && /Stale|SourceChanged|ForeignContext/.test(entry.lastError)) { entry.state = 'Stale'; entry.sourceStatus = 'Stale'; entry.retired = true; entry.description = null; entry.snapshot = null; entry.lastStop = null; } }
            if (message.success === false && /Unconfirmed/.test(entry.lastError || '')) entry.stopUnconfirmed = true;
            if (!entry.retired && message.success && message.body?.chdl && !['initialize', 'disconnect'].includes(command)) this.admit(entry, message.body.chdl, command);
          } else if (message.type === 'event' && !entry.retired) {
            if (message.event === 'stopped') { this.admit(entry, message.body?.chdl, 'stopped'); entry.lastStop = copy(message.body); entry.state = 'Stopped'; }
            else if (message.event === 'continued') entry.state = 'Running';
            else if (message.event === 'terminated') { if (message.body?.chdl) this.admit(entry, message.body.chdl, 'terminated'); entry.state = 'Terminated'; }
          }
          this.paint();
        } catch (error) { entry.lastError = codeOf(error); entry.retired = true; entry.state = 'Unavailable'; this.paint(); void vscode.debug.stopDebugging(session); }
      },
      onError: () => {
        entry.lastError ||= 'AdapterUnavailable'; entry.state = 'Unavailable'; entry.retired = true;
        entry.description = null; entry.snapshot = null; entry.lastStop = null; entry.pending.clear(); this.paint();
        void vscode.debug.stopDebugging(session).catch(() => { entry.lastError = 'StopUnconfirmed'; });
      },
      onExit: (code, signal) => { entry.exitCode = code ?? null; entry.exitSignal = signal ?? null; entry.exited = true; entry.closed = true; if (entry.state !== 'Stale') entry.state = 'Closed'; entry.resolveExited(); this.paint(); }
    };
  }
  admit(entry, value, command) {
    need(value && value.runManifestId === entry.runManifestId && hash(value.contextId), 'DebugReplyBinding');
    need(!entry.contextId || entry.contextId === value.contextId, 'DebugContextChanged');
    entry.contextId = value.contextId;
    if (value.sessionId !== null && value.sessionId !== undefined) { need(text(value.sessionId) && (!entry.sessionId || entry.sessionId === value.sessionId), 'DebugSessionChanged'); entry.sessionId = value.sessionId; }
    if (value.version !== null && value.version !== undefined) { need(typeof value.version === 'string' && /^(0|[1-9][0-9]*)$/.test(value.version), 'DebugVersion'); entry.version = value.version; }
    if (value.description) { need(Array.isArray(value.description.signals) && value.description.signals.length >= 1 && value.description.signals.length <= 32, 'DebugSignalLimit'); entry.description = copy(value.description); }
    if (value.snapshot === null) entry.snapshot = null;
    else if (value.snapshot) { need(Array.isArray(value.snapshot.signals) && value.snapshot.signals.length <= 32 && PHASES.includes(value.snapshot.phase) && typeof value.snapshot.time === 'string', 'DebugSnapshot'); entry.snapshot = copy(value.snapshot); }
    if (command === 'chdlBuild') { entry.lastBuild = copy(value.build); if (value.build?.schema === 'chdl.services.m26.build-plan.v1') entry.lastPlan = copy(value.build); }
    if (command === 'launch') entry.state = 'Configuring';
  }
  live() { return [...this.sessions.values()].filter(e => !e.sessionEnded || !e.exited); }
  current() { const entries = this.live(); need(entries.length === 1 && !entries[0].retired && ['Configuring', 'Stopped'].includes(entries[0].state) && entries[0].description && entries[0].snapshot, 'CurrentHardwareSessionRequired'); this.clean(entries[0].session.workspaceFolder); return entries[0]; }
  clean(folder) { need(folder && !vscode.workspace.textDocuments.some(d => d.isDirty && this.selected(folder.uri.fsPath, d.uri)), 'DirtyHardwareSource'); }
  selected(root, uri) { return uri.scheme === 'file' && uri.fsPath.startsWith(root + path.sep) && (/\.(?:cs|cs\.txt|csproj)$/.test(uri.fsPath) || uri.fsPath === path.join(root, FILE)); }
  invalidate(uri) {
    for (const entry of this.live()) if (entry.root && this.selected(entry.root, uri) && !entry.retired) {
      entry.retired = true; entry.sourceStatus = 'Stale'; entry.state = 'Stale'; entry.lastError = 'SourceChanged';
      entry.description = null; entry.snapshot = null; entry.lastStop = null; entry.pending.clear(); this.paint();
      void vscode.debug.stopDebugging(entry.session).catch(() => { entry.lastError = 'StopUnconfirmed'; });
    }
  }
  paint() {
    const entry = this.live()[0]; if (!entry) { this.status.hide(); return; }
    const point = entry.snapshot;
    this.status.text = '$(debug) ' + (entry.label || 'Hardware') + ' · ' + entry.state + (point ? ' · ' + point.time + ' fs ' + point.phase + ' δ' + point.absoluteDelta : '');
    this.status.tooltip = 'Actual hardware observation; source bindings are not CLR instruction pointers.'; this.status.show();
  }
  async start(profileId) {
    const configuration = this.configuration(); need(!this.live().length, 'HardwareSessionBusy');
    let profile = configuration.profiles.find(p => p.id === profileId);
    if (profileId !== undefined) need(profile, 'UnknownHardwareProfile');
    if (!profile) profile = await vscode.window.showQuickPick(configuration.profiles.map(p => ({ label: p.label, profile: p })), { placeHolder: 'Select registered hardware debug profile' }).then(v => v?.profile);
    if (!profile) return this.inspect(); this.clean(configuration.folder);
    need(await vscode.debug.startDebugging(configuration.folder, { type: TYPE, request: 'launch', name: profile.label, runManifestId: profile.runManifestId }), 'HardwareLaunchRejected'); return this.inspect();
  }
  async request(command, parameters) {
    const entry = this.current(); need(Buffer.byteLength(JSON.stringify(parameters)) <= 65536, 'DebugRequestLimit');
    try { const body = await entry.session.customRequest(command, parameters); need(!entry.retired && (!entry.closed || command === 'cancel'), 'StaleHardwareReply'); return copy(body); }
    catch (error) { entry.lastError = codeOf(error); throw error; }
  }
  step(selector) { closed(selector, ['kind', 'phase', 'delta', 'edge']); return this.request('chdlStep', { selector }); }
  cancelNative() { return this.request('cancel', {}); }
  async conditionPrompt() {
    const entry = this.current();
    const chosen = await vscode.window.showQuickPick(entry.description.signals.map(s => ({ label: s.label, description: s.instancePath + ' · ' + s.type.domain + '/' + s.type.width, signal: s })), { placeHolder: 'Concrete hardware signal instance' }); if (!chosen) return;
    const phase = await vscode.window.showQuickPick(PHASES, { placeHolder: 'Hardware phase for the condition' }); if (!phase) return;
    const predicate = await vscode.window.showQuickPick(['eq', 'notEq', 'changed', 'isUnknown', 'eq + changed'], { placeHolder: 'Exact four-state predicate' }); if (!predicate) return;
    let value = null;
    if (predicate.startsWith('eq') || predicate === 'notEq') { value = await vscode.window.showInputBox({ prompt: 'Exact ' + chosen.signal.type.width + '-bit 01XZ value', validateInput: v => /^[01XZ]+$/.test(v) && v.length === chosen.signal.type.width ? null : 'Enter the exact width using 0, 1, X and Z.' }); if (value === undefined) return; }
    const time = await vscode.window.showInputBox({ prompt: 'Exact femtosecond time (blank for any time)', validateInput: v => v === '' || /^(0|[1-9][0-9]{0,38})$/.test(v) && BigInt(v) <= (1n << 128n) - 1n ? null : 'Enter a canonical UInt128 decimal time.' }); if (time === undefined) return;
    return this.addCondition({ label: chosen.signal.label, phase, time: time || null, delta: null, predicate: predicate === 'eq + changed' ? 'eq' : predicate, value, changed: predicate === 'eq + changed' });
  }
  async addCondition(options) {
    closed(options, ['label', 'phase', 'time', 'delta', 'predicate', 'value'], ['changed']); const entry = this.current();
    const rows = entry.description.signals.filter(s => s.label === options.label); need(rows.length === 1, 'ConcreteSignalRequired'); const signal = rows[0];
    need(PHASES.includes(options.phase) && (options.delta === null || Number.isSafeInteger(options.delta) && options.delta >= 0 && options.delta <= 64) && (options.time === null || typeof options.time === 'string' && /^(0|[1-9][0-9]{0,38})$/.test(options.time) && BigInt(options.time) <= (1n << 128n) - 1n), 'HardwareConditionPosition');
    need(['eq', 'notEq', 'changed', 'isUnknown'].includes(options.predicate) && (options.changed === undefined || typeof options.changed === 'boolean'), 'HardwareConditionPredicate');
    need(['eq', 'notEq'].includes(options.predicate) ? typeof options.value === 'string' && /^[01XZ]+$/.test(options.value) && options.value.length === signal.type.width : options.value === null, 'HardwareConditionValue');
    const bound = sourcePath(entry.root, signal.source), uri = vscode.Uri.file(bound.file), document = await vscode.workspace.openTextDocument(uri);
    need(!entry.retired && !document.isDirty && document.getText() === bound.value, 'StaleHardwareSource'); sourcePath(entry.root, signal.source);
    const location = new vscode.Location(uri, new vscode.Range(document.positionAt(signal.source.start), document.positionAt(signal.source.start + signal.source.length)));
    const term = predicate => ({ signalId: signal.signalId, instanceId: signal.instanceId, type: signal.type, predicate, value: ['eq', 'notEq'].includes(predicate) ? options.value : null, enumTypeId: null, enumMember: null });
    const binding = { kind: 'signal', source: signal.source, instanceId: signal.instanceId, signalId: signal.signalId, canonicalCellId: signal.canonicalCellId, processId: null, clockId: entry.description.domain.clockId, domainId: entry.description.domain.domainId, phase: options.phase, delta: options.delta, time: options.time };
    const all = [term(options.predicate)]; if (options.changed && options.predicate !== 'changed') all.push(term('changed'));
    const condition = JSON.stringify({ binding, condition: { all } }), key = uri.toString() + ':' + signal.source.start + ':' + signal.source.length;
    const previous = this.breakpoints.get(key); if (previous) vscode.debug.removeBreakpoints([previous]);
    const breakpoint = new vscode.SourceBreakpoint(location, true, condition); this.breakpoints.set(key, breakpoint); vscode.debug.addBreakpoints([breakpoint]);
    return copy({ breakpointId: breakpoint.id, instanceId: signal.instanceId, signalId: signal.signalId, source: signal.source, condition: { binding, condition: { all } } });
  }
  async build(operation, parameters) { const body = await this.request('chdlBuild', { operation, parameters }); return body.chdl.build; }
  planBuild(targetId = 'reference') { return this.build('m26.build.plan', { targetId, stage: 'synthesis', options: { family: 'ecp5' }, constraints: {} }); }
  startBuild(planIdentity, idempotencyKey) { const entry = this.current(); need(hash(planIdentity || entry.lastPlan?.planIdentity), 'HardwareBuildPlanRequired'); return this.build('m26.build.start', { planIdentity: planIdentity || entry.lastPlan.planIdentity, idempotencyKey: idempotencyKey || 'vscode/' + crypto.randomBytes(16).toString('hex') }); }
  jobId(jobId) { const entry = this.current(); const id = jobId || entry.lastBuild?.job?.jobId; need(text(id), 'HardwareBuildJobRequired'); return id; }
  statusBuild(jobId) { return this.build('m26.build.status', { jobId: this.jobId(jobId) }); }
  cancelBuild(jobId) { return this.build('m26.build.cancel', { jobId: this.jobId(jobId) }); }
  releaseBuild(jobId) { return this.build('m26.build.release', { jobId: this.jobId(jobId) }); }
  async disconnect() {
    const entries = this.live();
    const confirmed = entry => entry.sessionEnded && entry.exited && entry.exitSignal === null && !entry.stopUnconfirmed && !/Unconfirmed/.test(entry.lastError || '') && (entry.exitCode === 0 || entry.exitCode === null && entry.disconnectConfirmed);
    if (!entries.length) { const last = [...this.sessions.values()].at(-1); need(!last || confirmed(last), 'StopUnconfirmed'); }
    for (const entry of entries) {
      let timer;
      try {
        await Promise.race([(async () => { await vscode.debug.stopDebugging(entry.session); await Promise.all([entry.closedPromise, entry.exitedPromise]); })(), new Promise((_, reject) => { timer = setTimeout(() => reject(new ServiceError('StopUnconfirmed', 'The owned debug session did not confirm termination.')), 5000); })]);
        need(confirmed(entry), 'StopUnconfirmed');
      }
      finally { clearTimeout(timer); }
    }
    return this.inspect();
  }
  inspect() {
    const active = this.live()[0]; return copy({ schema: 'chdl.services.m26.vscode-state.v1', activeSessionId: active?.id || null,
      ownedBreakpoints: [...this.breakpoints.values()].map(b => b.id), sessions: [...this.sessions.values()].map(e => ({ id: e.id, profileId: e.profileId || null, runManifestId: e.runManifestId || null, state: e.state, sourceStatus: e.sourceStatus, contextId: e.contextId || null, sessionId: e.sessionId || null, version: e.version || null, description: e.description, snapshot: e.snapshot, lastStop: e.lastStop, lastBuild: e.lastBuild, lastError: e.lastError, exitCode: e.exitCode, exitSignal: e.exitSignal, disconnectConfirmed: e.disconnectConfirmed, adapterExited: e.exited, sessionEnded: e.sessionEnded })) });
  }
  async dispose() {
    if (this.disposePromise) return this.disposePromise;
    this.disposePromise = (async () => { try { await this.disconnect(); } finally { this.disposed = true; vscode.debug.removeBreakpoints([...this.breakpoints.values()]); this.breakpoints.clear(); for (const item of this.subscriptions) item.dispose(); } })(); return this.disposePromise;
  }
}
module.exports = { HardwareDebug };
