'use strict';
// Fixed native host adapter. All source reads, edits and navigation return to
// the real editor. The shared application owns execution and tool capabilities.
const fs = require('node:fs');
const path = require('node:path');
const { strictJson } = require('../../vscode-chdl/service-client');
const { WorkflowController } = require('../../vscode-chdl/workflow-controller');
if (process.argv.length !== 4 || process.argv[2] !== '--registration' || !path.isAbsolute(process.argv[3])) process.exit(2);
const raw = fs.readFileSync(process.argv[3]);
if (raw.length > 65536) process.exit(2);
const registration = strictJson(raw);
let sequence = 0, buffer = Buffer.alloc(0), commands = 0, stopping = false;
const pending = new Map();
const send = value => {
  const wire = Buffer.from(JSON.stringify(value) + '\n', 'utf8');
  if (wire.length > 262145) throw Error('Native workflow adapter output limit');
  return new Promise((resolve, reject) => process.stdout.write(wire, error => error ? reject(error) : resolve()));
};
function editor(method, argument) {
  if (stopping || pending.size >= 4) return Promise.reject(Error('Native editor unavailable'));
  const id = 'editor/' + ++sequence;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { pending.delete(id); reject(Error('Native editor response deadline')); }, 15000);
    pending.set(id, { resolve, reject, timer });
    void send({ kind: 'editor', id, method, argument }).catch(reject);
  });
}
const workflow = new WorkflowController(registration, {
  readSources: () => editor('readSources', null), repair: value => editor('repair', value), navigate: value => editor('navigate', value)
});
const operations = {
  open: () => workflow.connect(), evaluate: () => workflow.evaluate(), repair: () => workflow.repair(),
  test: () => workflow.test(), failingTest: () => workflow.test('intentional-uart-start-high'),
  inspect: () => workflow.inspect(), export: () => workflow.export(), plan: () => workflow.planBuild(), build: () => workflow.build(),
  retire: argument => workflow.sourceChanged(argument?.reason || 'dirty'), cancel: () => workflow.cancel(), state: () => workflow.inspectState(), close: () => workflow.stop()
};
async function dispatch(value) {
  if (value.kind === 'editorReply') {
    const held = pending.get(value.id); if (!held) throw Error('Foreign native editor reply');
    pending.delete(value.id); clearTimeout(held.timer);
    if (value.error) held.reject(Error('The native editor rejected the operation')); else held.resolve(value.data);
    return;
  }
  if (value.kind !== 'command' || typeof value.id !== 'string' || value.id.length > 100 || !Object.hasOwn(operations, value.operation) || ++commands > 2000)
    throw Error('Closed native workflow command required');
  try {
    const data = await operations[value.operation](value.argument);
    await send({ kind: 'reply', id: value.id, outcome: 'Succeeded', data: data ?? null, error: null });
  } catch (error) {
    await send({ kind: 'reply', id: value.id, outcome: error.outcome || 'Unavailable', data: null,
      error: { code: error.code || 'NativeWorkflow', message: String(error.message).slice(0, 400) },
      workflowState: workflow.inspectState() });
  }
}
process.stdin.on('data', chunk => {
  try {
    if (buffer.length + chunk.length > 524290) throw Error('Native input limit');
    buffer = Buffer.concat([buffer, chunk]);
    for (;;) {
      const end = buffer.indexOf(10);
      if (end < 0) { if (buffer.length > 262144) throw Error('Native frame limit'); break; }
      const frame = buffer.subarray(0, end); buffer = buffer.subarray(end + 1);
      void dispatch(strictJson(frame)).catch(() => { void close(); });
    }
  } catch { void close(); }
});
async function close() {
  if (stopping) return; stopping = true;
  for (const held of pending.values()) { clearTimeout(held.timer); held.reject(Error('Native editor closed')); } pending.clear();
  try { await workflow.stop(); } catch { process.exitCode = 1; }
}
process.stdin.on('end', () => { void close(); });
process.stdin.on('error', () => { void close(); });
process.stdout.on('error', () => { void close(); });
