'use strict';
const vscode = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { TextDecoder } = require('node:util');
const { ServiceClient, ServiceError, strictJson } = require('./service-client');
const { HardwareTests } = require('./hardware-tests');
const { WaveformViews } = require('./waveform-view');
const { SourceNavigation } = require('./source-navigation');
const { HardwareDebug } = require('./hardware-debug');
const { activateWorkflow } = require('./workflow-extension');
const { activateComposition } = require('./composition-extension');
const { activateCompositionDebug } = require('./composition-debug');
const RESOURCE = 'm25-r1-investigation-v1';
const hash = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
const identity = value => typeof value === 'string' && value.length > 0 && value.length <= 192 && !/[\x00-\x1f\x7f]/.test(value);
function need(value, message) { if (!value) throw new ServiceError('ProjectData', message, 'InvalidRequest'); }
function local(file) {
  need(typeof file === 'string' && path.isAbsolute(file), 'Configure absolute local project service paths.');
  for (let current = file; ; current = path.dirname(current)) {
    if (fs.existsSync(current)) need(!fs.lstatSync(current).isSymbolicLink(), 'Project service paths must not use symbolic links.');
    if (path.dirname(current) === current) break;
  }
  return path.normalize(file);
}
function relative(file) { return typeof file === 'string' && file.length > 0 && file.length <= 1024 && !/[\x00-\x1f\x7f:\\]/.test(file) && !path.isAbsolute(file) && !file.split('/').some(part => part === '' || part === '.' || part === '..'); }
function span(source) {
  need(source && relative(source.path) && hash(source.hash) && Number.isSafeInteger(source.sourceUtf16Length) &&
    Number.isSafeInteger(source.start) && Number.isSafeInteger(source.length) && source.start >= 0 && source.length >= 0 &&
    source.start + source.length <= source.sourceUtf16Length, 'Exact bounded source metadata is required.');
}
function validate(reply) {
  const data = reply.data, project = data?.project;
  const paged = data?.schema === 'chdl.services.r1.discovery.v2';
  need(hash(reply.contextId) && (paged || data?.schema === 'chdl.services.r1.discovery.v1') && project?.resourceId === RESOURCE &&
    identity(project.projectId) && project.contextId === reply.contextId && project.sourceStatus === 'Current' && typeof project.sourceGeneration === 'string' && /^[1-9][0-9]{0,18}$/.test(project.sourceGeneration) &&
    hash(project.contentHash) && hash(project.sourceCatalogHash) && hash(project.projectFileHash), 'The project context does not match its source view.');
  need(Array.isArray(data.hierarchy) && data.hierarchy.length > 0 && data.hierarchy.length <= (paged ? 8192 : 1024) && Array.isArray(data.tests) && data.tests.length <= (paged ? 4096 : 256) &&
    Array.isArray(data.sourceFiles) && data.sourceFiles.length > 0 && data.sourceFiles.length <= (paged ? 4098 : 66) && data.sourceFiles.every(relative) && new Set(data.sourceFiles).size === data.sourceFiles.length, 'The bounded project inventory is invalid.');
  const ids = new Set(), paths = new Set();
  for (const item of data.hierarchy) {
    need(identity(item.instanceId) && !ids.has(item.instanceId) && relative(item.path) && !paths.has(item.path) && typeof item.type === 'string', 'Repeated instances must retain distinct identities.');
    ids.add(item.instanceId); paths.add(item.path); span(item.source);
  }
  for (const item of data.hierarchy) need(item.parentPath === null || item.parentPath === '' || paths.has(item.parentPath), 'An instance parent is unavailable.');
  const byPath = new Map(data.hierarchy.map(item => [item.path, item]));
  for (const item of data.hierarchy) {
    const seen = new Set(); let current = item;
    while (current) { need(!seen.has(current.path), 'The instance hierarchy contains a cycle.'); seen.add(current.path); current = current.parentPath ? byPath.get(current.parentPath) : null; }
  }
  const tests = new Set(), byId = new Map(data.hierarchy.map(item => [item.instanceId, item]));
  for (const item of data.tests) {
    const instance = byId.get(item.instanceId);
    need(identity(item.id) && !tests.has(item.id) && typeof item.label === 'string' && item.label.length <= 512 && instance && instance.path === item.instancePath &&
      identity(item.signalId) && typeof item.time === 'string' && /^(0|[1-9][0-9]{0,38})$/.test(item.time) &&
      BigInt(item.time) <= (1n << 128n) - 1n && ['Before', 'Stimulus', 'IntakeSettle', 'PreCommit', 'Evaluate', 'Commit', 'Propagate', 'Settled', 'StartupSettled'].includes(item.phase), 'A test declaration belongs to another instance or time.');
    tests.add(item.id); span(item.definitionSource);
  }
  need(Number.isSafeInteger(data.counters?.nativeSessionsStarted) && data.counters.nativeSessionsStarted >= 0 &&
    data.counters?.hdlBuildsStarted === 0, 'The project execution counters are invalid.');
  return data;
}

async function readInventory(reply, client, request, began) {
  const data = reply.data;
  if (data?.schema !== 'chdl.services.r1.discovery.v2') return validate(reply);
  const limits = { hierarchy: 8192, tests: 4096, sourceFiles: 4098 };
  for (const [collection, maximum] of Object.entries(limits)) {
    const total = data.counts?.[collection], collected = [];
    need(Number.isSafeInteger(total) && total >= 0 && total <= maximum, 'The project page count exceeds its bound.');
    while (collected.length < total) {
      const offset = collected.length, remaining = 60000 - (Date.now() - began);
      need(remaining > 0, 'Project inventory did not finish within its time limit.');
      const page = await client.request({ ...request, sequence: request.sequence + '/' + collection + '/' + offset,
        timeoutMilliseconds: remaining, contextId: reply.contextId, operation: 'r1.project.page', parameters: { collection, offset } });
      const row = page.data;
      need(page.contextId === reply.contextId && row?.contextId === reply.contextId && row.sourceGeneration === data.project.sourceGeneration &&
        row.collection === collection && row.offset === offset && row.total === total && Array.isArray(row.items) &&
        row.items.length >= 1 && row.items.length <= 128 && offset + row.items.length <= total, 'Project page differs from its committed generation or count.');
      collected.push(...row.items);
      need(row.nextOffset === (collected.length === total ? null : collected.length), 'Project inventory has a missing or overlapping page.');
    }
    data[collection] = collected;
  }
  return validate(reply);
}

let active;
function activate(context) {
  const stopCompositionDebug = activateCompositionDebug(context);
  const stopComposition = activateComposition(context);
  context.subscriptions.push({ dispose() { void stopComposition().catch(error => console.error('C# HDL composition close remains unconfirmed:', error.code || 'CompositionUnavailable')); } });
  const stopWorkflow = activateWorkflow(context);
  context.subscriptions.push({ dispose() { void stopWorkflow().catch(error => console.error('C# HDL workflow close remains unconfirmed:', error.code || 'WorkflowUnavailable')); } });
  const debug = new HardwareDebug(context);
  const change = new vscode.EventEmitter(), owner = crypto.randomBytes(16).toString('hex');
  const state = { owner, generation: 0, sequence: 0, status: 'Unavailable', pending: false, model: null, contextId: null,
    client: null, config: null, folder: null, tracked: new Set(), watchers: [], error: null, errorCode: null, wroteState: false, disposed: false };
  const controller = vscode.tests.createTestController('chdl.project.tests', 'C# HDL'), testMetadata = new Map(), observedSourceEvents = new Map();
  const hardware = new HardwareTests(controller, () => state, definitionLocation, () => invalidate());
  const waveforms = new WaveformViews(() => state, hardware);
  const navigation = new SourceNavigation(() => state, hardware, waveforms); waveforms.navigation = navigation;
  hardware.onInvalidated = () => { navigation.invalidate(); waveforms.invalidateNative(); };
  const tree = {
    onDidChangeTreeData: change.event,
    getChildren(node) {
      if (!node) return state.model ? [{ project: true }] : [];
      if (!state.model) return [];
      return state.model.hierarchy.filter(item => node.project ? !item.parentPath : item.parentPath === node.path).map(item=>({...item,contextId:state.contextId}));
    },
    getTreeItem(node) {
      const children = node.project || state.model?.hierarchy.some(item => item.parentPath === node.path);
      const item = new vscode.TreeItem(node.project ? state.folder?.name || 'C# HDL project' : node.path.split('/').at(-1), children ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.None);
      item.id = node.project ? 'chdl.project.project' : node.instanceId;
      item.description = node.project ? `${state.model.hierarchy.length} instances · ${state.model.tests.length} tests` : node.type.replaceAll('global::','');
      item.iconPath = new vscode.ThemeIcon(node.project ? 'project' : 'symbol-class');
      item.tooltip = node.project ? (state.error || `Sources: ${state.status}\nModel and parameter types are read from the current project.`) : `${node.type}\nInstance: ${node.path}\nSources: ${state.status}\n${node.source.path}`;
      if (!node.project && state.status === 'Current') item.command = {command:'chdl.project.openModelSource',title:'Go to model declaration',arguments:[{instanceId:node.instanceId,contextId:state.contextId}]};
      item.contextValue = node.project ? 'chdl.project.project' : 'chdl.project.instance'; return item;
    }
  };
  const treeView = vscode.window.createTreeView('chdl.project.hierarchy',{treeDataProvider:tree,showCollapseAll:true});
  context.subscriptions.push(change, controller, hardware.profile, hardware.diagnostics, treeView);
  function paint() {
    if (state.disposed) return;
    treeView.description = state.status;
    treeView.message = state.pending ? 'Discovering project models…' : state.status === 'Current' ? undefined : state.error || 'Open the configured project to discover its models. Discovery does not run simulation or EDA.';
    void vscode.commands.executeCommand('setContext','chdl.project.hasProject',Boolean(state.folder||(vscode.workspace.workspaceFolders||[]).some(folder=>fs.existsSync(path.join(folder.uri.fsPath,'.chdl-r1-host.json')))));
    controller.items.forEach(item => { item.description = `${state.status} · ${testMetadata.get(item.id) || ''}`; item.error = state.status === 'Current' ? undefined : (state.error || 'Sources changed. Save and refresh the project.'); });
    change.fire();
  }
  function dirty() {
    return vscode.workspace.textDocuments.some(document => document.isDirty && selected(document.uri));
  }
  function selected(uri) {
    if (uri.scheme !== 'file' || !state.folder) return false;
    const file = path.normalize(uri.fsPath);
    if (file === state.config?.workspaceStatePath || path.basename(file) === '.chdl-r1-host.json') return false;
    return state.tracked.size ? state.tracked.has(file) : file.startsWith(state.folder.uri.fsPath + path.sep) && /\.(?:cs|csproj|json)$/.test(file);
  }
  function writeState() {
    need(state.config && state.generation > 0 && Number.isSafeInteger(state.generation), 'Project source generation is unavailable.');
    const target = local(state.config.workspaceStatePath);
    if (state.wroteState && fs.existsSync(target)) {
      const existing = strictJson(fs.readFileSync(target), 4096);
      need(existing.ownerId === owner, 'Another project window owns the workspace state. Close that window before reopening.');
    }
    const bytes = Buffer.from(JSON.stringify({ schema: 'chdl.services.r1.workspace-state.v1', ownerId: owner, generation: state.generation, dirty: dirty() }));
    need(bytes.length <= 4096, 'Project state exceeds its bound.'); fs.mkdirSync(path.dirname(target), { recursive: true });
    const temporary = target + '.' + owner + '.tmp'; fs.writeFileSync(temporary, bytes, { flag: 'wx' });
    try { fs.renameSync(temporary, target); state.wroteState = true; } finally { if (fs.existsSync(temporary)) fs.unlinkSync(temporary); }
  }
  async function retire() {
    const client = state.client; if (!client) return;
    hardware.invalidate();
    try { await hardware.retire(client); }
    finally {
      let historical = false;
      try { historical = await waveforms.retireClient(client); }
      finally { if (!historical) { client.cancelPending(); await client.stop(); } if (state.client === client) state.client = null; }
    }
  }
  function fail(error) { if (state.disposed) return; hardware.invalidate(); state.pending = false; state.status = 'Stale'; state.errorCode = error.code || 'ServiceUnavailable'; state.error = error instanceof ServiceError ? error.message : 'The project service is unavailable. Check its local configuration, build explicitly if needed, then refresh.'; paint(); }
  function duplicateSourceEvent(uri) {
    if (!uri || uri.scheme !== 'file') return false;
    const file = path.normalize(uri.fsPath);
    if (!state.tracked.has(file)) return false;
    try {
      local(file); const fd = fs.openSync(file, 'r'); let raw;
      try {
        const before = fs.fstatSync(fd, { bigint: true });
        need(before.isFile() && before.size >= 0n && before.size <= 1048576n, 'Changed source exceeds its bound.');
        raw = Buffer.alloc(Number(before.size)); let count = 0, read;
        while (count < raw.length && (read = fs.readSync(fd, raw, count, raw.length - count, null)) !== 0) count += read;
        const after = fs.fstatSync(fd, { bigint: true }), current = fs.statSync(file, { bigint: true }); local(file);
        need(BigInt(count) === before.size && [after, current].every(info => info.dev === before.dev && info.ino === before.ino &&
          info.size === before.size && info.mtimeNs === before.mtimeNs), 'Changed source is unavailable or unstable.');
      } finally { fs.closeSync(fd); }
      const document = vscode.workspace.textDocuments.find(item => item.uri.scheme === 'file' && path.normalize(item.uri.fsPath) === file);
      const isDirty = Boolean(document?.isDirty); let fingerprint = crypto.createHash('sha256').update(raw).digest('hex') + ':' + isDirty;
      if (isDirty) {
        const text = document.getText(); need(Buffer.byteLength(text, 'utf8') <= 1048576, 'Changed buffer exceeds its bound.');
        fingerprint += ':' + crypto.createHash('sha256').update(text, 'utf16le').digest('hex');
      }
      if (observedSourceEvents.get(file) === fingerprint) return true;
      if (!observedSourceEvents.has(file) && observedSourceEvents.size >= 64) observedSourceEvents.delete(observedSourceEvents.keys().next().value);
      observedSourceEvents.set(file, fingerprint); return false;
    } catch (_) { observedSourceEvents.delete(file); return false; }
  }
  function invalidate(uri) {
    if (!state.config || state.disposed) return;
    if (uri && !selected(uri)) return;
    if (duplicateSourceEvent(uri)) return;
    hardware.invalidate();
    state.generation++; state.sequence++; state.pending = false; state.status = 'Stale'; state.errorCode = 'SourceChanged'; state.error = 'Sources changed. Save changes, rebuild explicitly if needed, then refresh.';
    try { writeState(); } catch (error) { state.error = error.message; }
    const sequence = state.sequence;
    paint(); void retire().catch(error => { if (sequence === state.sequence) fail(error); });
  }
  function definitionLocation(source, cache) {
    span(source);
    const root = local(state.folder.uri.fsPath), file = local(path.resolve(root, source.path));
    need(file.startsWith(root + path.sep), 'The authored test definition is outside the project workspace.');
    const cached = cache?.get(file);
    if (cached?.hash === source.hash && cached.length === source.sourceUtf16Length) return cached.location(source);
    const fd = fs.openSync(file, 'r'); let raw;
    try {
      const before = fs.fstatSync(fd, { bigint: true });
      const limit = state.model?.schema === 'chdl.services.r1.discovery.v2' ? 8388608n : 1048576n;
      need(before.isFile() && before.size > 0n && before.size <= limit, 'The authored test definition exceeds its source limit.');
      const bytes = Buffer.alloc(Number(before.size) + 1); let count = 0, read;
      while (count < bytes.length && (read = fs.readSync(fd, bytes, count, bytes.length - count, null)) !== 0) count += read;
      const after = fs.fstatSync(fd, { bigint: true }), current = fs.statSync(file, { bigint: true });
      local(file);
      need(BigInt(count) === before.size && [after, current].every(info => info.dev === before.dev && info.ino === before.ino &&
        info.size === before.size && info.mtimeNs === before.mtimeNs), 'The authored test definition changed during discovery.');
      raw = bytes.subarray(0, count);
    } finally { fs.closeSync(fd); }
    need(crypto.createHash('sha256').update(raw).digest('hex') === source.hash, 'The authored test definition no longer matches its exact source hash.');
    const text = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(raw);
    need(text.length === source.sourceUtf16Length, 'The authored test definition has a different UTF16 length.');
    const lineStarts = [0];
    for (let i = 0; i < text.length; i++) {
      if (text[i] === '\r' && text[i + 1] === '\n') i++;
      if (text[i] === '\n' || text[i] === '\r') lineStarts.push(i + 1);
    }
    function position(offset) {
      let low = 0, high = lineStarts.length;
      while (low + 1 < high) {
        const mid = Math.floor((low + high) / 2);
        if (lineStarts[mid] <= offset) low = mid; else high = mid;
      }
      return new vscode.Position(low, offset - lineStarts[low]);
    }
    const location = span => ({ uri: vscode.Uri.file(file), range: new vscode.Range(position(span.start), position(span.start + span.length)) });
    cache?.set(file, { hash: source.hash, length: text.length, location });
    return location(source);
  }
  function reconcile(data) {
    const cache = new Map();
    const resolved = data.tests.map(test => ({ test, location: definitionLocation(test.definitionSource, cache) }));
    testMetadata.clear();
    const items = resolved.map(({ test, location }) => {
      const id = state.contextId + '/' + test.id;
      const existing = controller.items.get(id);
      const item = existing?.uri?.toString() === location.uri.toString() ? existing : controller.createTestItem(id, test.label, location.uri);
      item.label = test.label; item.range = location.range;
      testMetadata.set(id, test.instancePath); item.description = `Current · ${test.instancePath}`; item.error = undefined;
      return item;
    });
    controller.items.replace(items);
    for (const watcher of state.watchers) watcher.dispose(); state.watchers = [];
    state.tracked = new Set(data.sourceFiles.map(file => path.normalize(path.join(state.folder.uri.fsPath, file))));
    for (const file of observedSourceEvents.keys()) if (!state.tracked.has(file)) observedSourceEvents.delete(file);
    for (const file of data.sourceFiles) {
      const glob = file.replace(/[?*\[\]{}]/g, character => '[' + character + ']');
      const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(state.folder, glob));
      watcher.onDidChange(invalidate); watcher.onDidCreate(invalidate); watcher.onDidDelete(invalidate); state.watchers.push(watcher);
    }
  }
  async function refresh(forceRestart = false) {
    if (hardware.active && forceRestart !== true) return inspect();
    if (forceRestart !== true && state.pending && state.refreshPromise && state.refreshSequence === state.sequence) return state.refreshPromise;
    const promise = performRefresh(forceRestart); state.refreshPromise = promise; state.refreshSequence = state.sequence;
    try { return await promise; } finally { if (state.refreshPromise === promise) state.refreshPromise = null; }
  }
  async function performRefresh(forceRestart = false) {
    const wasCurrent = state.status === 'Current', began = Date.now();
    const sequence = ++state.sequence; state.pending = true; state.status = 'Loading'; state.error = null; state.errorCode = null; paint();
    let reused = false;
    try {
      need(vscode.workspace.isTrusted, 'Trust the project workspace before opening C# HDL.');
      const candidates = (vscode.workspace.workspaceFolders || []).filter(folder => fs.existsSync(path.join(folder.uri.fsPath, '.chdl-r1-host.json')));
      need(candidates.length === 1, 'Open the project folder containing one .chdl-r1-host.json configuration.'); state.folder = candidates[0];
      const file = local(path.join(state.folder.uri.fsPath, '.chdl-r1-host.json')), info = fs.statSync(file);
      need(info.isFile() && info.size <= 65536, 'The local project configuration is missing or too large.');
      const configuration = strictJson(fs.readFileSync(file), 65536);
      need(Object.keys(configuration).sort().join(',') === 'dotnetPath,serviceConfigPath,servicePath,workspaceStatePath', 'The local project configuration must declare the four trusted paths.');
      for (const key of Object.keys(configuration)) configuration[key] = local(configuration[key]);
      need(configuration.servicePath.endsWith('.dll') && [configuration.dotnetPath, configuration.servicePath, configuration.serviceConfigPath].every(file => fs.statSync(file).isFile()), 'Build the configured project service explicitly before refreshing.');
      reused = forceRestart !== true && wasCurrent && state.client && !state.client.closed && !state.client.stopping &&
        !state.client.pending && state.config && Object.keys(configuration).every(key => configuration[key] === state.config[key]);
      if (!reused) { await retire(); if (sequence !== state.sequence || state.disposed) return; }
      state.config = configuration;
      need(!dirty(), 'Save changed project buffers before refreshing.');
      if (reused) {
        const current = strictJson(fs.readFileSync(configuration.workspaceStatePath), 4096);
        need(current.ownerId === owner && current.generation === state.generation && current.dirty === false, 'Workspace ownership or source generation changed. Reopen the project.');
      } else { state.generation++; writeState(); }
      const generation = state.generation;
      const csharp = vscode.extensions.getExtension('ms-dotnettools.csharp');
      need(csharp, 'Enable the installed C# extension to use the normal C# language service.');
      let timer;
      try { await Promise.race([csharp.activate(), new Promise((_, reject) => { timer = setTimeout(() => reject(new ServiceError('CSharpUnavailable', 'The C# language service did not become ready. Check the C# extension, then refresh.')), 15000); })]); }
      finally { clearTimeout(timer); }
      if (sequence !== state.sequence || generation !== state.generation || state.disposed) return;
      let client = state.client;
      if (!reused) { client = new ServiceClient(configuration, error => { if (state.client === client) fail(error); }); state.client = client; }
      need(fs.statSync(configuration.serviceConfigPath).size <= 65536, 'The service configuration exceeds its size limit.');
      const sdk = strictJson(fs.readFileSync(configuration.serviceConfigPath), 65536).sdkProject === true;
      const remaining = (reused && !sdk ? 2000 : 60000) - (Date.now() - began);
      if (remaining <= 0) throw new ServiceError('QueryTimeout', 'Project discovery exceeded its time limit. Refresh the project.', 'Incomplete');
      const isCurrent = () => !state.disposed && state.owner === owner && state.sequence === sequence && state.generation === generation;
      const reply = await client.discover(owner, generation, sequence, isCurrent, remaining, sdk);
      const data = await readInventory(reply, client, { owner, generation, sequence, isCurrent }, began);
      if (sequence !== state.sequence || generation !== state.generation || state.disposed) return;
      need(data.project.sourceGeneration === String(generation), 'The project reply belongs to another source generation.');
      state.tracked = new Set(data.sourceFiles.map(file => path.normalize(path.join(state.folder.uri.fsPath, file))));
      if (dirty()) { invalidate(); return inspect(); }
      if (state.contextId && state.contextId !== reply.contextId) hardware.invalidate();
      state.contextId = reply.contextId; state.model = data; state.status = 'Current'; state.pending = false; state.error = null;
      state.lastDiscoveryMilliseconds = Date.now() - began; state.lastDiscoveryCold = !reused;
      reconcile(data); paint(); return inspect();
    } catch (error) {
      if (sequence !== state.sequence || state.disposed) return;
      if (reused && error.outcome === 'Stale' && !dirty()) { state.status = 'Stale'; return refresh(true); }
      fail(error); void retire().catch(stopError => { if (sequence === state.sequence) fail(stopError); }); return inspect();
    }
  }
  function inspect() {
    const itemIds = []; controller.items.forEach(item => itemIds.push(item.id));
    const bounded = rows => (state.model?.schema === 'chdl.services.r1.discovery.v2' ? rows?.slice(0, 128) : rows) || [];
    const snapshot = { schema: 'chdl.services.m25.extension-state.v1', sourceStatus: state.status, contextId: state.contextId,
      clientGeneration: state.generation, ownerId: owner, requestSequence: state.sequence, pending: state.pending,
      hierarchyIds: bounded(state.model?.hierarchy).map(item => item.instanceId),
      hierarchyPaths: bounded(state.model?.hierarchy).map(item => item.path),
      testIds: bounded(itemIds), declaredTestIds: bounded(state.model?.tests).map(item => item.id),
      sourceFiles: bounded(state.model?.sourceFiles), counters: state.model?.counters || null,
      inventoryCounts: state.model?.counts,
      ownedProcessPID: state.client?.process.pid || null, lastError: state.error, lastErrorCode: state.errorCode,
      lastDiscoveryMilliseconds: state.lastDiscoveryMilliseconds ?? null, lastDiscoveryCold: state.lastDiscoveryCold ?? null,
      counterObservation: 'LastDiscovery', runProfilesCreated: 1, ...hardware.inspect() };
    need(Buffer.byteLength(JSON.stringify(snapshot), 'utf8') <= 262144, 'Project inspection exceeds its bounded snapshot.');
    return JSON.parse(JSON.stringify(snapshot));
  }
  async function openModelSource(selection) {
    const contextId=state.contextId,generation=state.generation;
    need(state.status==='Current'&&!dirty()&&selection?.contextId===contextId,'Save and refresh the current project before opening its model declaration.');
    const node=state.model.hierarchy.find(item=>item.instanceId===selection.instanceId);need(node,'The selected model is not in the current project.');
    const physical=navigation.physical(node.source),document=await vscode.workspace.openTextDocument(physical.uri),admitted=navigation.buffer(document,physical,node.source);
    need(state.status==='Current'&&state.contextId===contextId&&state.generation===generation&&!dirty(),'The model source changed before navigation.');
    const editor=await vscode.window.showTextDocument(document,{viewColumn:vscode.ViewColumn.One,preserveFocus:false,preview:false});
    navigation.buffer(document,physical,node.source,admitted.version);navigation.physical(node.source);
    need(state.status==='Current'&&state.contextId===contextId&&state.generation===generation&&!dirty(),'The model source changed while opening its declaration.');
    const start=document.positionAt(node.source.start),end=document.positionAt(node.source.start+node.source.length);editor.selection=new vscode.Selection(start,end);editor.revealRange(new vscode.Range(start,end),vscode.TextEditorRevealType.InCenterIfOutsideViewport);
    need(document.offsetAt(start)===node.source.start&&document.offsetAt(end)-node.source.start===node.source.length&&document.getText(editor.selection)===physical.selectedText,'The editor did not select the exact model declaration.');
    return {kind:'model-declaration',sourceStatus:'Current',contextId,instanceId:node.instanceId,source:node.source,selectedTextHash:crypto.createHash('sha256').update(Buffer.from(physical.selectedText,'utf8')).digest('hex')};
  }
  function registeredRecordings() {
    need(state.status==='Current'&&state.config,'Open the current project before selecting a recording.');
    const file=local(state.config.serviceConfigPath),info=fs.statSync(file);need(info.isFile()&&info.size<=65536,'The trusted recording registration exceeds its bound.');
    const configured=strictJson(fs.readFileSync(file),65536),list=configured.waveforms?.recordings||[];
    need(Array.isArray(list)&&list.length<=256&&list.every(item=>identity(item.recordingId))&&new Set(list.map(item=>item.recordingId)).size===list.length,'The registered recording list is invalid.');
    return list.map(item=>item.recordingId);
  }
  async function openRecording() {
    const entries=registeredRecordings().map(id=>({label:id,description:'Historical recording · no current-source authority',recordingId:id}));
    if(!entries.length){await vscode.window.showInformationMessage('This project has no registered historical recording. Completed native captures are available from hardware tests.');return;}
    const selected=await vscode.window.showQuickPick(entries,{title:'Open historical recording',placeHolder:'Choose a registered recording',ignoreFocusOut:true});
    if(selected)return waveforms.open({kind:'recording',recordingId:selected.recordingId});
  }
  async function openWaveform() {
    if (state.status !== 'Current') {
      const historical = waveforms.revealLatest('recording');
      if (historical) return historical;
      need(false, 'Open the current project before choosing a waveform.');
    }
    const mixed = await waveforms.mixed.list();
    if (!mixed.length) {
      const existing = waveforms.revealLatest();
      if (existing) return existing;
    }
    const entries=registeredRecordings().map(id=>({label:id,description:'Historical recording',recordingId:id}));
    entries.unshift(...mixed.map(item => ({label: item.label, description: 'Mixed trace', mixedId: item.recordingId})));
    if(hardware.retained?.job?.state==='Completed'&&hardware.current(hardware.retained))entries.unshift({label:'Latest native capture',description:'Completed hardware test capture',native:true});
    entries.push({label:'Open hardware tests',description:'Choose and run tests explicitly in Testing',testing:true});
    const selected=await vscode.window.showQuickPick(entries,{title:'Open waveform',placeHolder:'Choose a completed capture or registered trace',ignoreFocusOut:true});
    if(selected?.testing)return vscode.commands.executeCommand('workbench.view.testing');
    if(selected?.native)return waveforms.open({kind:'native'});
    if(selected?.mixedId)return waveforms.mixed.open(selected.mixedId);
    if(selected?.recordingId)return waveforms.open({kind:'recording',recordingId:selected.recordingId});
  }
  async function openFailure(selection) {
    let caseId = typeof selection === 'string' ? selection : selection?.id;
    const prefix = state.contextId + '/'; if (caseId?.startsWith(prefix)) caseId = caseId.slice(prefix.length);
    if (!caseId) { const failed = hardware.retained?.result?.cases.filter(item => item.status === 'Failed') || [];
      need(failed.length > 0, 'Run the current hardware tests before opening a failed occurrence.');
      const chosen = await vscode.window.showQuickPick(failed.map(item => ({label:item.instancePath,description:item.id,caseId:item.id})), {placeHolder:'Select the failed hardware test'}); if (!chosen) return; caseId = chosen.caseId;
    }
    return navigation.openFailure(caseId);
  }
  const api = { refresh, inspect, controller, diagnostics: hardware.diagnostics, waveforms, navigation, openFailure, debug,
    async runSelected(caseIds, cancellationToken) { await hardware.runSelected(caseIds, cancellationToken); return inspect(); }, async dispose() {
    await stopComposition();
    await stopCompositionDebug();
    await stopWorkflow();
    state.disposed = true; state.sequence++; for (const watcher of state.watchers) watcher.dispose();
    try { await debug.dispose(); } finally { try { await waveforms.dispose(); await hardware.dispose(); } finally { try { await retire(); } finally { navigation.dispose(); } } }
  } };
  active = api;
  context.subscriptions.push(vscode.commands.registerCommand('chdl.project.open', () => refresh(true)), vscode.commands.registerCommand('chdl.project.refresh', () => refresh()),
    vscode.commands.registerCommand('chdl.project.openFailure', openFailure),
    vscode.commands.registerCommand('chdl.project.openWaveforms', openWaveform),
    vscode.commands.registerCommand('chdl.project.openWaveform', () => waveforms.revealLatest('native',true)||waveforms.open({kind:'native'})),
    vscode.commands.registerCommand('chdl.project.openRecording', openRecording),
    vscode.commands.registerCommand('chdl.project.revealWaveform', () => waveforms.mixed.revealLatest()||waveforms.revealLatest()||openWaveform()),
    vscode.commands.registerCommand('chdl.project.openModelSource', openModelSource),
    vscode.commands.registerCommand('chdl.project.projectDetails', () => vscode.window.showQuickPick([{label:'Sources: '+state.status,description:state.error||'Current project context'},{label:'Instances: '+(state.model?.hierarchy.length||0)},{label:'Authored hardware tests: '+(state.model?.tests.length||0)},{label:'Configuration',description:'Readonly model and parameter types appear beside each instance.'}],{title:'C# HDL project details',ignoreFocusOut:true})),
    vscode.workspace.onDidChangeTextDocument(event => { if (selected(event.document.uri)) invalidate(event.document.uri); }),
    vscode.workspace.onDidSaveTextDocument(document => { if (selected(document.uri)) invalidate(document.uri); }),
    { dispose: () => { void api.dispose().catch(() => {}); } });
  paint();if ((vscode.workspace.workspaceFolders || []).some(folder => fs.existsSync(path.join(folder.uri.fsPath, '.chdl-r1-host.json')))) void refresh();
  return api;
}
async function deactivate() { if (active) await active.dispose(); }
module.exports = { activate, deactivate };
