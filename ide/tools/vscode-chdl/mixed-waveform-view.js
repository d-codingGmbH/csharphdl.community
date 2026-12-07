'use strict';

const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {ServiceError} = require('./service-client');

const tokenPattern = /^[a-f0-9]{32}$/;
const shaPattern = /^[a-f0-9]{64}$/;
const timePattern = /^(0|[1-9][0-9]{0,38})$/;
const sequencePattern = /^q[1-9][0-9]{0,8}$/;
const mixedProfiles = new Set(['mixed-original-trace-v1', 'mixed-solver-originals-v1']);
const identity = (value, limit = 192) => typeof value === 'string' && value.length > 0 &&
  value.length <= limit && !/[\x00-\x1f\x7f]/.test(value);
const bounded = (value, maximum) => Buffer.byteLength(JSON.stringify(value), 'utf8') <= maximum;

function need(condition, message, code = 'MixedWaveform') {
  if (!condition) throw new ServiceError(code, message);
}

function descriptor(value, recordingId) {
  need(value?.recordingId === recordingId && identity(value.label, 120) && tokenPattern.test(value.viewId) &&
    mixedProfiles.has(value.profile) && shaPattern.test(value.artifactId) &&
    value.sourceMode === 'CurrentCatalogVerified' && value.origin &&
    ['sourceSha256', 'modelSha256', 'configurationSha256'].every(key => shaPattern.test(value.origin[key])) &&
    timePattern.test(value.fromTimeFs) && timePattern.test(value.toTimeFs) &&
    BigInt(value.fromTimeFs) <= BigInt(value.toTimeFs) && typeof value.complete === 'boolean' &&
    Array.isArray(value.signals) && value.signals.length >= 1 && value.signals.length <= 32 &&
    value.signals.every(item => identity(item?.key?.instanceId) && identity(item?.key?.signalId)) && bounded(value, 32768),
  'An exact trace from the current project is required.');
  return value;
}

class MixedWaveformViews {
  constructor(waveforms) {
    this.waveforms = waveforms;
    this.host = waveforms.host;
    this.views = new Map();
    this.opening = 0;
  }
  get count() {
    return this.views.size + this.opening;
  }
  revealLatest() {
    const entry = [...this.views.values()].reverse().find(item => !item.closed);
    if (!entry) return null;
    entry.panel.reveal(entry.panel.viewColumn);
    return this.inspect(entry.view.viewId);
  }
  current(entry) {
    const state = this.waveforms.state();
    return !this.waveforms.disposed && !entry.closed && !entry.stale && !entry.client.closed && !entry.client.stopping &&
      state.client === entry.client && state.status === 'Current' && state.generation === entry.generation &&
      state.contextId === entry.context;
  }
  async list() {
    const state = this.waveforms.state();
    const entry = {client: state.client, context: state.contextId, generation: state.generation};
    need(entry.client && this.current(entry), 'Open the current project before selecting a mixed waveform.', 'Stale');
    let reply;
    try {
      reply = await this.waveforms.facade(entry.client, entry.context, 'r1.wave.mixed.list', {}, () => this.current(entry));
    } catch (error) {
      if (error.code === 'UnsupportedOperation') return [];
      throw error;
    }
    const items = reply.data?.recordings;
    need(Array.isArray(items) && items.length <= 32 && items.every(item => identity(item.recordingId) && identity(item.label, 120)) &&
      new Set(items.map(item => item.recordingId)).size === items.length, 'The registered mixed waveform list is invalid.');
    return items;
  }
  async open(recordingId) {
    const existing = [...this.views.values()].find(entry => entry.view.recordingId === recordingId && this.current(entry));
    if (existing) { existing.panel.reveal(existing.panel.viewColumn); return this.inspect(existing.view.viewId); }
    const state = this.waveforms.state(), host = this.host;
    const entry = {client: state.client, context: state.contextId, generation: state.generation, pending: new Set(), subscriptions: []};
    need(identity(recordingId) && state.client && this.current(entry), 'Select a mixed trace from the current project.', 'Stale');
    need(this.count + this.waveforms.views.size + this.waveforms.opening < 2, 'Close a waveform before opening another.', 'ViewLimit');
    this.opening++;
    let admitted;
    try {
      const reply = await this.waveforms.facade(entry.client, entry.context, 'r1.wave.mixed.open', {recordingId}, () => this.current(entry));
      admitted = reply.data;
      entry.view = descriptor(admitted, recordingId);
      need(this.current(entry), 'The project changed while the mixed trace opened.', 'Stale');
      const renderer = path.resolve(__dirname, '../waveform-probe/renderer');
      const web = path.join(__dirname, 'web');
      const files = [path.join(renderer, 'mixed-trace.css'), path.join(renderer, 'mixed-trace.js'), path.join(web, 'mixed-waveform.js')];
      if (host.waveformHostStyle === 'visualstudio') files.push(path.join(web, 'visual-studio.css'));
      const assets = files.map(file => {
        const info = fs.lstatSync(file);
        need(info.isFile() && !info.isSymbolicLink() && info.size <= 262144, 'Bounded installed mixed waveform assets required.');
        return host.Uri.file(file);
      });
      const panel = entry.panel = host.window.createWebviewPanel('chdl.project.mixedWaveform', 'Waveform · ' + entry.view.label,
        host.ViewColumn.Beside, {enableScripts: true, retainContextWhenHidden: true, localResourceRoots: [host.Uri.file(renderer), host.Uri.file(web)]});
      const nonce = crypto.randomBytes(18).toString('base64');
      entry.token = crypto.randomBytes(16).toString('hex');
      this.views.set(entry.view.viewId, entry);
      const ready = new Promise((resolve, reject) => {
        entry.resolveReady = resolve;
        entry.rejectReady = reject;
        entry.timer = setTimeout(() => reject(new ServiceError('WaveformReady', 'The mixed waveform did not draw within its deadline.')), 12000);
      });
      entry.subscriptions.push(panel.webview.onDidReceiveMessage(message => {
        void this.receive(entry, message).catch(error => entry.rejectReady(error));
      }), panel.onDidDispose(() => { void this.finish(entry).catch(error => console.error('C# HDL mixed waveform:', error.code)); }));
      const [style, paint, bridge, hostStyle] = assets.map(uri => panel.webview.asWebviewUri(uri).toString());
      const boot = JSON.stringify({view: entry.view, token: entry.token, theme: this.waveforms.theme()}).replaceAll('<', '\\u003c');
      panel.webview.html = '<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">' +
        '<meta http-equiv="Content-Security-Policy" content="default-src \'none\'; script-src \'nonce-' + nonce +
        '\'; style-src ' + panel.webview.cspSource + '; base-uri \'none\'; object-src \'none\';">' +
        '<title>C# HDL Waveform</title><link rel="stylesheet" href="' + style + '">' +
        (hostStyle ? '<link rel="stylesheet" href="' + hostStyle + '">' : '') + '<main id="mixed-waveform">Loading capture…</main>' +
        '<script nonce="' + nonce + '">globalThis.CHDL_MIXED_WAVE_BOOT=' + boot + ';</script>' +
        '<script nonce="' + nonce + '" src="' + paint + '"></script><script nonce="' + nonce + '" src="' + bridge + '"></script>';
      await ready;
      clearTimeout(entry.timer);
      await this.post(entry, 'theme', 'theme', this.waveforms.theme());
      return this.inspect(entry.view.viewId);
    } catch (error) {
      if (entry.panel) {
        entry.panel.dispose();
        await this.finish(entry).catch(() => {});
      } else if (tokenPattern.test(admitted?.viewId)) {
        await this.waveforms.facade(entry.client, entry.context, 'r1.wave.mixed.close', {viewId: admitted.viewId}).catch(() => {});
      }
      throw error;
    } finally {
      this.opening--;
    }
  }
  post(entry, kind, id, payload) {
    if (entry.closed) return Promise.resolve(false);
    const message = {kind, id, token: entry.token, payload};
    need(bounded(message, 262144), 'The trace reply exceeded its bridge limit.', 'ResponseLimit');
    return entry.panel.webview.postMessage(message);
  }
  async receive(entry, message) {
    if (entry.closed) return;
    need(message && Object.keys(message).sort().join(',') === 'id,kind,payload,token' &&
      message.token === entry.token && bounded(message, 65536), 'Invalid mixed waveform bridge message.');
    if (message.kind === 'observed') {
      const snapshot = message.payload;
      need(message.id === 'state' && snapshot?.artifactId === entry.view.artifactId &&
        [snapshot.originalCount, snapshot.displayedCount].every(count => count === null || Number.isInteger(count) && count >= 0 && count <= 4096) &&
        typeof snapshot.complete === 'boolean' && typeof snapshot.stale === 'boolean' && bounded(snapshot, 16384),
      'Invalid mixed waveform observation.');
      if (entry.stale && !snapshot.stale) return;
      entry.snapshot = snapshot;
      if (snapshot.originalCount !== null) entry.resolveReady();
      else if (snapshot.finding) entry.rejectReady(new ServiceError(snapshot.finding.code, snapshot.finding.message));
      return;
    }
    need(typeof message.id === 'string' && sequencePattern.test(message.id), 'Invalid mixed waveform request identifier.');
    if (message.kind === 'cancel') {
      need(message.payload === null, 'Invalid mixed waveform cancellation.');
      entry.pending.delete(message.id);
      return;
    }
    const query = message.payload;
    need(message.kind === 'query' && query?.artifactId === entry.view.artifactId && query.sourceMode === entry.view.sourceMode &&
      query.profile === entry.view.profile &&
      typeof query.schema === 'string' && ['chdl.trace.mixed.query.v1', 'chdl.trace.mixed.measurement.v1'].includes(query.schema) &&
      !entry.pending.has(message.id) && entry.pending.size < 8, 'Invalid or excessive mixed waveform query.');
    entry.pending.add(message.id);
    const current = () => entry.pending.has(message.id) && this.current(entry);
    try {
      need(current(), 'The mixed trace registration is no longer current.', 'Stale');
      const reply = await this.waveforms.facade(entry.client, entry.context, 'r1.wave.mixed.query',
        {viewId: entry.view.viewId, query}, current);
      if (!current()) return;
      need(reply.contextId === entry.context && reply.data?.viewId === entry.view.viewId && reply.data.result?.artifactId === entry.view.artifactId,
        'The mixed trace reply belongs to a different project view.', 'Stale');
      await this.post(entry, 'result', message.id, reply.data.result);
    } catch (error) {
      if (entry.pending.has(message.id) && !entry.closed) {
        const code = error.outcome === 'Stale' ? 'Stale' : error.code || 'QueryFailure';
        const explanation = {
          PrecisionLimit: 'The requested resolution exceeds the retained sample precision.',
          IncompatibleAxis: 'The measurement requires matching axes.',
          NotCaptured: 'No continuous captured samples cover the selected interval.',
          RequiredRecordsExceedBudget: 'The view cannot reduce these points without losing a required edge or boundary.',
          Stale: 'The current source or registered artifact has changed.'
        }[code];
        await this.post(entry, 'error', message.id, {code, message: explanation || String(error.message).slice(0, 400)});
      }
    } finally {
      entry.pending.delete(message.id);
    }
  }
  inspect(id) {
    if (id === undefined) return [...this.views.values()].filter(entry => !entry.closed).map(entry => this.inspect(entry.view.viewId));
    const entry = this.views.get(id);
    need(entry && !entry.closed, 'The mixed waveform is closed.', 'ClosedView');
    return JSON.parse(JSON.stringify({view: entry.view, contextId: entry.context, stale: Boolean(entry.stale || entry.snapshot?.stale),
      renderer: entry.snapshot ?? null}));
  }
  setTheme(theme) {
    for (const entry of this.views.values()) void this.post(entry, 'theme', 'theme', theme).catch(() => {});
  }
  async invalidateClient(client) {
    const matching = [...this.views.values()].filter(entry => entry.client === client && !entry.stale);
    await Promise.all(matching.map(async entry => {
      entry.stale = true;
      entry.pending.clear();
      entry.rejectReady(new ServiceError('Stale', 'The current source or registered artifact has changed.'));
      await this.post(entry, 'invalidate', 'stale', null);
      await this.closeRoute(entry);
    }));
  }
  closeRoute(entry) {
    if (!entry.closeRoute) entry.closeRoute = (async () => {
      if (entry.client.closed || entry.client.stopping) return;
      const reply = await this.waveforms.facade(entry.client, entry.context, 'r1.wave.mixed.close', {viewId: entry.view.viewId});
      need(reply.data?.closed === true && reply.data.viewId === entry.view.viewId, 'The mixed waveform close was not acknowledged.');
    })();
    return entry.closeRoute;
  }
  finish(entry) {
    if (!entry.finish) entry.finish = (async () => {
      entry.closed = true;
      clearTimeout(entry.timer);
      entry.rejectReady(new ServiceError('ClosedView', 'The mixed waveform is closed.'));
      entry.pending.clear();
      for (const subscription of entry.subscriptions.splice(0)) subscription.dispose();
      this.views.delete(entry.view.viewId);
      await this.closeRoute(entry);
    })();
    return entry.finish;
  }
  async dispose() {
    await Promise.all([...this.views.values()].map(entry => {
      entry.panel.dispose();
      return this.finish(entry);
    }));
  }
  async close(id) {
    const entry = this.views.get(id);
    need(entry, 'The mixed waveform is closed.', 'ClosedView');
    entry.panel.dispose();
    await this.finish(entry);
    return {viewId: id, closed: true};
  }
}

module.exports = {MixedWaveformViews};
