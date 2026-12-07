'use strict';
// VS Code owns one explicitly registered composition adapter; the adapter owns its native session.
const vscode = require('vscode'), fs = require('node:fs'), path = require('node:path'), crypto = require('node:crypto');
const { strictJson, ServiceError } = require('./service-client');
const TYPE = 'csharphdl-composition', FILE = '.chdl-m32-debug.json';
const hash = raw => crypto.createHash('sha256').update(raw).digest('hex');
const need = (ok, code) => { if (!ok) throw new ServiceError(code, 'composition debug unavailable (' + code + '). Check the explicitly registered current project.', 'InvalidRequest'); };
function closed(value, keys, optional = []) { need(value && typeof value === 'object' && !Array.isArray(value) && keys.every(k => Object.hasOwn(value, k)) && Object.keys(value).every(k => keys.includes(k) || optional.includes(k)), 'ClosedR2DebugRegistration'); }
function file(name, maximum = 65536) {
  need(typeof name === 'string' && path.isAbsolute(name), 'AbsoluteR2DebugPath');
  for (let p = name; ; p = path.dirname(p)) { need(!fs.lstatSync(p).isSymbolicLink(), 'LinkedR2DebugPath'); if (path.dirname(p) === p) break; }
  const fd = fs.openSync(name, 'r');
  try {
    const before = fs.fstatSync(fd, { bigint: true }); need(before.isFile() && before.size > 0n && before.size <= BigInt(maximum), 'R2DebugFileLimit');
    const bytes = Buffer.alloc(Number(before.size) + 1); let at = 0, n;
    while (at < bytes.length && (n = fs.readSync(fd, bytes, at, bytes.length - at, null)) > 0) at += n;
    const after = fs.fstatSync(fd, { bigint: true }), actual = fs.lstatSync(name, { bigint: true });
    need(BigInt(at) === before.size && [after, actual].every(s => s.dev === before.dev && s.ino === before.ino && s.size === before.size && s.mtimeNs === before.mtimeNs), 'R2DebugFileChanged');
    return bytes.subarray(0, at);
  } finally { fs.closeSync(fd); }
}
function logical(value) { need(typeof value === 'string' && value.length > 0 && !/[\\:\x00-\x1f]/.test(value) && value.split('/').every(p => p && p !== '.' && p !== '..'), 'R2LogicalSource'); return value; }

function activateCompositionDebug(context) {
  const entries = new Map(), resolved = new Map(), subscriptions = [];
  let reservation = null;
  const busy = () => [...entries.values()].some(entry => !entry.ended || !entry.exited || !entry.auditSealed);
  async function bounded(promise, milliseconds, code) {
    let timer;
    try { return await Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(new ServiceError(code, 'The owned composition debugger did not confirm its bounded stop.')), milliseconds); })]); }
    finally { clearTimeout(timer); }
  }
  function current() {
    const session = vscode.debug.activeDebugSession, entry = session && entries.get(session.id);
    need(entry && !entry.retired && !entry.ended && !entry.exited, 'R2DebuggerOwner'); return entry;
  }
  function configuration(folder) {
    need(vscode.workspace.isTrusted, 'TrustedR2Workspace');
    const candidates = (vscode.workspace.workspaceFolders || []).filter(f => fs.existsSync(path.join(f.uri.fsPath, FILE)));
    need(candidates.length === 1 && (!folder || folder.uri.toString() === candidates[0].uri.toString()), 'OneR2Workspace');
    folder = candidates[0]; const configPath = path.join(folder.uri.fsPath, FILE), bytes = file(configPath), value = strictJson(bytes);
    closed(value, ['schema', 'nodePath', 'nodeSha256', 'adapterPath', 'adapterSha256', 'workRoot', 'profiles']);
    need(value.schema === 'chdl.services.m32.vscode-debug-registration.v1' && hash(file(value.nodePath, 134217728)) === value.nodeSha256 &&
      hash(file(value.adapterPath, 1048576)) === value.adapterSha256 && Array.isArray(value.profiles) && value.profiles.length > 0 && value.profiles.length <= 8,
      'R2DebugRegistration');
    file(path.join(value.workRoot, '.audit-owner'));
    const ids = new Set(), manifests = new Set();
    for (const profile of value.profiles) {
      closed(profile, ['id', 'label', 'registrationPath', 'runManifestId']);
      need(typeof profile.id === 'string' && typeof profile.label === 'string' && /^[0-9a-f]{64}$/.test(profile.runManifestId) && !ids.has(profile.id) && !manifests.has(profile.runManifestId), 'DistinctR2Profiles');
      ids.add(profile.id); manifests.add(profile.runManifestId);
      const adapter = strictJson(file(profile.registrationPath));
      need(adapter.schema === 'chdl.services.m32.dap-registration.v1' && adapter.runManifestId === profile.runManifestId, 'R2ManifestBinding');
      const projectBytes = file(adapter.projectRegistrationPath), project = strictJson(projectBytes);
      need(hash(projectBytes) === adapter.projectRegistrationSha256 && project.schema === 'chdl.services.m32.ide-registration.v1' && project.workspaceRoot === folder.uri.fsPath,
        'R2CurrentProjectBinding');
    }
    return { ...value, folder, configPath, configHash: hash(bytes) };
  }
  function sourceSnapshot(config, profile) {
    const adapter = strictJson(file(profile.registrationPath)), project = strictJson(file(adapter.projectRegistrationPath));
    const inputs = new Map();
    for (const name of [...project.sourceFiles, project.projectPath]) {
      const full = path.join(project.workspaceRoot, ...logical(name).split('/')); inputs.set(full, hash(file(full, 1048576)));
    }
    inputs.set(config.configPath, config.configHash);
    inputs.set(profile.registrationPath, hash(file(profile.registrationPath)));
    inputs.set(adapter.projectRegistrationPath, hash(file(adapter.projectRegistrationPath)));
    need(inputs.size <= 24, 'R2DebugSourceLimit');
    for (const document of vscode.workspace.textDocuments) need(!inputs.has(document.uri.fsPath) || !document.isDirty, 'UnsavedR2DebugSource');
    return inputs;
  }
  function audit(entry, direction, message) {
    const raw = Buffer.from(JSON.stringify({ direction, message }) + '\n');
    need(entry.auditBytes + raw.length <= 33554432, 'R2DebugAuditLimit'); entry.auditBytes += raw.length;
    fs.writeFileSync(entry.audit, raw, { flag: 'a', mode: 0o600 });
  }
  function sealAudit(entry) {
    // Process exit can precede the SDK's final disconnect/terminate requests.
    // onWillStopSession removes the tracker from the SDK's outbound registry;
    // session termination also follows its adapter stop path. Retain all
    // callbacks until both boundaries and the actual process exit occurred.
    if (!entry.exited || !entry.trackerStopped || !entry.ended || entry.auditSealed) return;
    const raw = fs.readFileSync(entry.audit);
    need(raw.length === entry.auditBytes, 'R2DebugAuditBytes');
    fs.writeFileSync(entry.audit + '.exit.json', JSON.stringify({ schema: 'chdl.services.m32.vscode-adapter-exit.v1', sessionId: entry.id,
      runManifestId: entry.profile.runManifestId, exitCode: entry.exitCode ?? null, exitSignal: entry.exitSignal ?? null,
      auditBytes: raw.length, auditSha256: hash(raw) }) + '\n', { flag: 'wx', mode: 0o600 });
    entry.auditSealed = true; entry.resolveAudit();
  }
  async function retire(entry, reason) {
    if (entry.retired || entry.ended) return;
    entry.retired = true; entry.state = 'Stale'; entry.retirementReason = reason;
    try { await bounded(entry.session.customRequest('cancel', {}), 1500, 'R2CancelUnconfirmed'); }
    catch (error) { entry.lastError = error.code || 'R2Retirement'; }
    finally {
      try { await bounded(vscode.debug.stopDebugging(entry.session), 3000, 'R2StopUnconfirmed'); }
      catch (error) { entry.lastError = error.code || 'R2StopUnconfirmed'; }
    }
  }
  function inspect() {
    return { schema: 'chdl.services.m32.vscode-debug-state.v1', pendingLaunch: reservation !== null || [...entries.values()].some(e => e.state === 'Launching' && !e.ended && !e.exited), sessions: [...entries.values()].map(e => ({ id: e.id, runManifestId: e.profile.runManifestId,
      state: e.state, retired: e.retired, retirementReason: e.retirementReason || null, ended: e.ended, adapterExited: e.exited,
      exitCode: e.exitCode ?? null, exitSignal: e.exitSignal ?? null, lastError: e.lastError || null, audit: e.audit })) };
  }
  subscriptions.push(vscode.debug.registerDebugConfigurationProvider(TYPE, {
    provideDebugConfigurations(folder) { const config = configuration(folder); return config.profiles.map(p => ({ type: TYPE, request: 'launch', name: p.label, runManifestId: p.runManifestId })); },
    async resolveDebugConfiguration(folder, launch) {
      const config = configuration(folder);
      closed(launch, [], ['type', 'request', 'name', 'runManifestId', 'noDebug', '__configurationTarget', '__sessionId']);
      need((launch.type === undefined || launch.type === TYPE) && (launch.request === undefined || launch.request === 'launch') && launch.noDebug !== true, 'R2LaunchOnly');
      need(!busy() && !reservation, 'R2DebuggerBusy');
      const token = crypto.randomUUID(); reservation = token;
      let profile = config.profiles.find(p => p.runManifestId === launch.runManifestId);
      try {
        if (launch.runManifestId !== undefined) need(profile, 'UnknownR2Manifest');
        if (!profile) profile = await vscode.window.showQuickPick(config.profiles.map(p => ({ label: p.label, profile: p })), { placeHolder: 'Select the explicitly registered composition native session' }).then(p => p?.profile);
        if (!profile) { reservation = null; return undefined; }
        need(reservation === token && !busy(), 'R2DebuggerBusy');
        await vscode.commands.executeCommand('chdl.composition.prepareDebug');
        need(reservation === token && !busy(), 'R2DebuggerBusy');
        const inputs = sourceSnapshot(config, profile);
        const expiry = setTimeout(() => { if (reservation === token) { reservation = null; resolved.delete(profile.runManifestId); } }, 60000); expiry.unref?.();
        resolved.set(profile.runManifestId, { config, profile, inputs, token, expiry });
        return { type: TYPE, request: 'launch', name: profile.label, runManifestId: profile.runManifestId };
      } catch (error) { if (reservation === token) reservation = null; throw error; }
    }
  }));
  function ensureEntry(session) {
      const existing = entries.get(session.id); if (existing) return existing;
      const selected = resolved.get(session.configuration.runManifestId);
      need(selected && reservation === selected.token && !busy(), 'ResolvedR2Manifest');
      need(hash(file(selected.config.configPath)) === selected.config.configHash && [...selected.inputs].every(([p, h]) => hash(file(p, 1048576)) === h), 'StaleR2DebugLaunch');
      const auditPath = path.join(selected.config.workRoot, 'r2-vscode-dap-' + crypto.randomUUID() + '.ndjson'); fs.writeFileSync(auditPath, '', { flag: 'wx', mode: 0o600 });
      const entry = { ...selected, session, id: session.id, state: 'Launching', retired: false, ended: false, exited: false, audit: auditPath, auditBytes: 0,
        descriptorCreated: false, trackerCreated: false, trackerStopped: false, auditSealed: false };
      entry.endedPromise = new Promise(resolve => { entry.resolveEnded = resolve; });
      entry.exitPromise = new Promise(resolve => { entry.resolveExit = resolve; });
      entry.auditPromise = new Promise(resolve => { entry.resolveAudit = resolve; });
      entries.set(session.id, entry); resolved.delete(session.configuration.runManifestId); clearTimeout(selected.expiry); reservation = null;
      return entry;
  }
  subscriptions.push(vscode.debug.registerDebugAdapterDescriptorFactory(TYPE, {
    createDebugAdapterDescriptor(session) {
      const entry = ensureEntry(session); need(!entry.descriptorCreated, 'R2AdapterOnce'); entry.descriptorCreated = true;
      return new vscode.DebugAdapterExecutable(entry.config.nodePath, [entry.config.adapterPath, '--registration', entry.profile.registrationPath],
        { env: { ELECTRON_RUN_AS_NODE: '1' } });
    }
  }));
  subscriptions.push(vscode.debug.registerDebugAdapterTrackerFactory(TYPE, {
    createDebugAdapterTracker(session) {
      const entry = ensureEntry(session); need(!entry.trackerCreated, 'R2TrackerOnce'); entry.trackerCreated = true;
      return {
        onWillReceiveMessage(message) { audit(entry, 'host-to-adapter', message); },
        onDidSendMessage(message) {
          audit(entry, 'adapter-to-host', message);
          if (message.type === 'event' && message.event === 'stopped' && !entry.retired) entry.state = 'Stopped';
          if (message.type === 'event' && message.event === 'continued' && !entry.retired) entry.state = 'Running';
          if (message.type === 'response' && message.success === false) entry.lastError = message.message || 'R2DebugRequest';
        },
        onWillStopSession() { entry.trackerStopped = true; sealAudit(entry); },
        onError(error) { entry.lastError = error.message; entry.state = 'Unavailable'; },
        onExit(code, signal) {
          entry.exited = true; entry.exitCode = code; entry.exitSignal = signal; entry.resolveExit();
          sealAudit(entry);
        }
      };
    }
  }));
  subscriptions.push(vscode.debug.onDidTerminateDebugSession(session => { const entry = entries.get(session.id); if (entry) { entry.ended = true; entry.resolveEnded(); if (!entry.retired) entry.state = 'Closed'; sealAudit(entry); } }));
  const changed = (uri, dirty) => {
    for (const entry of entries.values()) if (!entry.ended && entry.inputs.has(uri.fsPath)) {
      let differs = dirty;
      try { differs ||= hash(file(uri.fsPath, 1048576)) !== entry.inputs.get(uri.fsPath); } catch { differs = true; }
      if (differs) void retire(entry, dirty ? 'dirty-buffer' : 'saved-source-or-configuration').catch(error => { entry.lastError = error.code || 'R2StopUnconfirmed'; });
    }
  };
  subscriptions.push(vscode.workspace.onDidChangeTextDocument(e => { changed(e.document.uri, e.document.isDirty); }),
    vscode.workspace.onDidSaveTextDocument(d => changed(d.uri, d.isDirty)));
  const watcher = vscode.workspace.createFileSystemWatcher('**/*.{cs,csproj,json}');
  subscriptions.push(watcher, watcher.onDidChange(uri => changed(uri, false)), watcher.onDidCreate(uri => changed(uri, false)), watcher.onDidDelete(uri => changed(uri, true)));
  const monitor = setInterval(() => {
    for (const entry of entries.values()) if (!entry.ended && !entry.retired) {
      const workspaceChanged = !(vscode.workspace.workspaceFolders || []).some(folder => folder.uri.toString() === entry.config.folder.uri.toString());
      let stale = workspaceChanged;
      try { stale ||= [...entry.inputs].some(([p, expected]) => hash(file(p, 1048576)) !== expected); } catch { stale = true; }
      if (stale) void retire(entry, workspaceChanged ? 'workspace-changed' : 'saved-source-or-configuration').catch(error => { entry.lastError = error.code || 'R2StopUnconfirmed'; });
    }
  }, 150); monitor.unref?.();
  subscriptions.push({ dispose() { clearInterval(monitor); } }, vscode.workspace.onDidChangeWorkspaceFolders(() => {
    for (const entry of entries.values()) if (!entry.ended) void retire(entry, 'workspace-changed').catch(error => { entry.lastError = error.code || 'R2StopUnconfirmed'; });
  }));
  subscriptions.push(vscode.commands.registerCommand('chdl.composition.debug.start', async id => {
    const config = configuration(); const profile = config.profiles.find(p => p.id === id || p.runManifestId === id);
    need(id === undefined || profile, 'UnknownR2Profile');
    return vscode.debug.startDebugging(config.folder, { type: TYPE, request: 'launch', name: profile?.label || 'composition actual native observations', ...(profile ? { runManifestId: profile.runManifestId } : {}) });
  }));
  subscriptions.push(vscode.commands.registerCommand('chdl.composition.debug.request', async (operation, parameters, expectedContextId) =>
    current().session.customRequest('chdlR2', { operation, parameters, expectedContextId })));
  subscriptions.push(vscode.commands.registerCommand('chdl.composition.debug.state', async () => {
    const entry = current(); return entry.session.customRequest('chdlR2', { operation: 'state', argument: {} });
  }));
  subscriptions.push(vscode.commands.registerCommand('chdl.composition.debug.inspect', inspect));
  async function stop() {
    for (const entry of entries.values()) if (!entry.ended || !entry.exited || !entry.auditSealed) {
      await bounded((async () => { if (!entry.ended) await vscode.debug.stopDebugging(entry.session); await Promise.all([entry.endedPromise, entry.exitPromise, entry.auditPromise]); })(), 5000, 'R2StopUnconfirmed');
      need((entry.exitCode === 0 || entry.exitCode === undefined) && (entry.exitSignal === undefined || entry.exitSignal === null), 'R2AdapterFailed');
    }
    return inspect();
  }
  subscriptions.push(vscode.commands.registerCommand('chdl.composition.debug.stop', stop));
  context.subscriptions.push(...subscriptions);
  return stop;
}
module.exports = { activateCompositionDebug, R2_DEBUG_TYPE: TYPE };
