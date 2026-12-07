'use strict';
const vscode = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { WorkflowController } = require('./workflow-controller');
const { strictJson, ServiceError } = require('./service-client');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
function need(ok, message) { if (!ok) throw new ServiceError('WorkflowEditor', message, 'InvalidRequest'); }

function activateWorkflow(context) {
  let workflow, root, registration, stopping, opening, generation = 0;
  const output = vscode.window.createOutputChannel('C# HDL Hardware Workflow');
  const diagnostics = vscode.window.createOutputChannel('C# HDL Hardware Workflow Diagnostics');
  context.subscriptions.push(output, diagnostics);
  let previousStatus;
  const contextState = state => {
    const connected = Boolean(state?.connected && !state.closed);
    void vscode.commands.executeCommand('setContext', 'chdl.workflow.connected', connected);
    void vscode.commands.executeCommand('setContext', 'chdl.workflow.exampleActions', connected &&
      vscode.workspace.getConfiguration('chdl.workflow').get('showExampleActions', false));
  };
  contextState(null);
  function presentState(state) {
    contextState(state);
    diagnostics.appendLine(JSON.stringify(state));
    const message = state.shutdown?.workerDispositionConfirmed === false ? 'Original worker disposition remains unconfirmed. See Workflow Diagnostics.' :
      state.lastFailure ? 'Workflow unavailable: ' + state.lastFailure.code :
      state.closed ? 'Local workflow closed.' : state.closing ? 'Closing workflow…' :
      !state.connected ? 'Workflow disconnected.' : state.current ? 'Saved sources are current.' : 'Evaluate saved sources to continue.';
    if (message !== previousStatus) { output.appendLine(message); previousStatus = message; }
  }
  function resultText(name, value) {
    const messages = { open: 'Workflow connected. Evaluate saved sources to begin.',
      evaluate: 'Saved sources evaluated.', repair: 'Example UART depth repaired and sources evaluated.',
      inspect: 'Opened the captured assertion occurrence in the source editor.',
      export: 'HDL export completed. The original manifest is in Workflow Diagnostics.',
      plan: 'Build plan prepared. Run Complete Build executes it explicitly.',
      build: 'Registered hardware build verified. The original build report is in Workflow Diagnostics.',
      cancel: 'Cancellation completed. Workflow execution stop confirmed.',
      close: 'Local workflow transport closed. Original shutdown evidence is retained in Workflow Diagnostics.' };
    if (name === 'test' || name === 'failingTest') return 'Assertion ' + value.result.outcome.toLowerCase() + ' · ' + value.result.caseId + '. Use Inspect in Source to open its occurrence.';
    if (name === 'state') return value.connected ? 'Workflow connected. See Workflow Diagnostics for its current state.' : 'Workflow disconnected. Original state is retained in Workflow Diagnostics.';
    return messages[name] || 'Workflow result available in Workflow Diagnostics.';
  }
  const names = ['b', 'c', 'e', 'f', 'g', 'k', 'p', 'r', 't', 'u'].map(n => 'h/' + n + '.cs');
  const selected = document => root && (document.uri.fsPath === path.join(root, 'R1Workflow.csproj') ||
    names.some(n => document.uri.fsPath === path.join(root, n)));
  const io = {
    async readSources() {
      need(root, 'Select the ordinary registered hardware workflow project.');
      const sources = names.map(name => {
        const bytes = fs.readFileSync(path.join(root, name));
        const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
        need(Buffer.from(text, 'utf8').equals(bytes), 'workflow sources require exact UTF-8 bytes.');
        return { path: name, sha256: hash(bytes), text };
      });
      return { dirty: vscode.workspace.textDocuments.some(d => selected(d) && d.isDirty), sources,
        projectHash: hash(fs.readFileSync(path.join(root, 'R1Workflow.csproj'))) };
    },
    async repair(change) {
      const document = await vscode.workspace.openTextDocument(vscode.Uri.file(path.join(root, change.path)));
      need(!document.isDirty && hash(Buffer.from(document.getText(), 'utf8')) === change.sourceHash, 'Save and evaluate the selected source before repairing it.');
      const start = document.getText().indexOf(change.from);
      need(start >= 0 && document.getText().indexOf(change.from, start + 1) < 0, 'The declared repair is unavailable.');
      const edit = new vscode.WorkspaceEdit();
      edit.replace(document.uri, new vscode.Range(document.positionAt(start), document.positionAt(start + change.from.length)), change.to);
      need(await vscode.workspace.applyEdit(edit) && await document.save(), 'The editor could not save the declared repair.');
    },
    async navigate(selection) {
      const document = await vscode.workspace.openTextDocument(vscode.Uri.file(path.join(root, selection.path)));
      const editor = await vscode.window.showTextDocument(document, { preview: false });
      const range = new vscode.Range(document.positionAt(selection.start), document.positionAt(selection.start + selection.length));
      editor.selection = new vscode.Selection(range.start, range.end); editor.revealRange(range);
      return { path: selection.path, sourceHash: hash(Buffer.from(document.getText(), 'utf8')),
        start: document.offsetAt(editor.selection.start), length: document.offsetAt(editor.selection.end) - document.offsetAt(editor.selection.start),
        selectedText: document.getText(editor.selection), dirty: document.isDirty };
    }
  };
  const stop = async (invalidateOpen = true) => {
    if (invalidateOpen) generation++;
    if (stopping) return stopping;
    stopping = (async () => {
      const old = workflow;
      const result = old ? await old.stop() : null;
      if (workflow === old) { workflow = null; contextState(null); }
      return result;
    })();
    try { return await stopping; } finally { stopping = null; }
  };
  function open() {
    if (opening) return opening;
    const selectedGeneration = ++generation;
    const attempt = (async () => {
    need(vscode.workspace.isTrusted, 'Trust the selected workspace before opening its registered workflow.');
    await stop(false);
    need(selectedGeneration === generation, 'The workflow opening was canceled by Close.');
    const folders = vscode.workspace.workspaceFolders || [];
    const candidates = folders.filter(f => fs.existsSync(path.join(f.uri.fsPath, '.chdl-r1-workflow.json')));
    need(candidates.length === 1, 'Open one ordinary registered hardware project with an explicit .chdl-r1-workflow.json registration.');
    root = candidates[0].uri.fsPath;
    const bytes = fs.readFileSync(path.join(root, '.chdl-r1-workflow.json'));
    need(bytes.length <= 65536, 'The workflow registration exceeds its limit.');
    registration = strictJson(bytes);
    workflow = new WorkflowController(registration, io, presentState);
    return workflow.connect();
    })();
    opening = attempt;
    const release = () => { if (opening === attempt) opening = null; };
    void attempt.then(release, release);
    return attempt;
  }
  const actions = {
    open, evaluate: () => workflow.evaluate(), repair: () => workflow.repair(),
    test: () => workflow.test(), failingTest: () => workflow.test('intentional-uart-start-high'),
    inspect: () => workflow.inspect(), export: () => workflow.export(), plan: () => workflow.planBuild(),
    build: () => workflow.build(), cancel: () => workflow.cancel(), close: stop,
    state: () => workflow ? workflow.inspectState() : { connected: false }
  };
  for (const [name, action] of Object.entries(actions)) {
    context.subscriptions.push(vscode.commands.registerCommand('chdl.workflow.' + name, async () => {
      try {
        need(name === 'open' || name === 'close' || name === 'state' || workflow, 'Open the registered hardware workflow first.');
        const result = await action(); diagnostics.appendLine(JSON.stringify({ action: name, result })); output.appendLine(resultText(name, result)); output.show(true); return result;
      } catch (error) {
        const failure = { code: error.code || 'WorkflowEditor', outcome: error.outcome || 'Unavailable', message: error.message };
        diagnostics.appendLine(JSON.stringify({ action: name, error: failure }));
        output.appendLine(failure.message);
        void vscode.window.showErrorMessage('C# HDL: ' + failure.message); throw error;
      }
    }));
  }
  const retire = reason => { if (workflow) void workflow.sourceChanged(reason).catch(error => diagnostics.appendLine(JSON.stringify({ error: error.code || 'WorkflowRetirement' }))); };
  context.subscriptions.push(vscode.workspace.onDidChangeTextDocument(e => { if (selected(e.document)) retire(e.document.isDirty ? 'dirty' : 'saved'); }),
    vscode.workspace.onDidSaveTextDocument(d => { if (selected(d)) retire('saved'); }),
    vscode.workspace.onDidChangeWorkspaceFolders(() => { void stop().catch(error => diagnostics.appendLine(JSON.stringify({ error: error.code || 'WorkflowRetirement' }))); }));
  context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(event => {
    if (event.affectsConfiguration('chdl.workflow.showExampleActions'))
      contextState(workflow?.inspectState());
  }));
  const watcher = vscode.workspace.createFileSystemWatcher('**/{R1Workflow.csproj,h/*.cs}');
  const watched = uri => root && (uri.fsPath === path.join(root, 'R1Workflow.csproj') || names.some(n => uri.fsPath === path.join(root, n)));
  context.subscriptions.push(watcher, watcher.onDidChange(uri => { if (watched(uri)) retire('saved'); }),
    watcher.onDidCreate(uri => { if (watched(uri)) retire('saved'); }), watcher.onDidDelete(uri => { if (watched(uri)) retire('saved'); }));
  return stop;
}
module.exports = { activateWorkflow };
