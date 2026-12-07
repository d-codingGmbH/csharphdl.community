/* Provisional M04 fixed-data boundary. No IDE, compiler, filesystem or process API. */
(function (root, factory) {
  const api = factory();
  if (typeof module === 'object' && module.exports) module.exports = api;
  else root.WaveformProbe = api;
})(globalThis, function () {
  'use strict';
  const MAX = (1n << 128n) - 1n;
  const MANIFEST = 'specs/waveform-probe/manifest.json';
  const TRACE = 'specs/waveform-probe/trace.json';
  const CATALOG = 'specs/waveform-probe/source-catalog.json';
  const EXPECTED_MANIFEST = '521d82b00b3db19bca3f227c5ddbb8a9a70dfbd10fa8e3539d743e1e39dcbe94';
  const PHASES = ['startup-settled', 'before', 'stimulus', 'intake-settle', 'pre-commit', 'evaluate', 'commit', 'propagate', 'settled'];
  const encoder = new TextEncoder();
  const decoder = new TextDecoder('utf-8', { fatal: true });
  class Finding extends Error {
    constructor(code, message) { super(message); this.name = 'WaveformFinding'; this.code = code; }
  }
  function need(condition, code, message) { if (!condition) throw new Finding(code, message); }
  function object(v) { return v !== null && typeof v === 'object' && !Array.isArray(v); }
  function equal(a, b) {
    if (a === b) return true;
    if (!a || !b || typeof a !== 'object' || typeof b !== 'object' || Array.isArray(a) !== Array.isArray(b)) return false;
    const keys = Object.keys(a);
    return keys.length === Object.keys(b).length && keys.every(k => Object.hasOwn(b, k) && equal(a[k], b[k]));
  }
  function freeze(v) {
    if (v && typeof v === 'object' && !Object.isFrozen(v)) { Object.values(v).forEach(freeze); Object.freeze(v); }
    return v;
  }
  function clone(v) { return JSON.parse(JSON.stringify(v)); }
  function time(v) {
    need(typeof v === 'string' && v.length <= 39 && /^(0|[1-9][0-9]*)$/.test(v), 'InvalidTime', 'Time must be a canonical unsigned decimal string.');
    const n = BigInt(v);
    need(n <= MAX, 'InvalidTime', 'Time exceeds UInt128.');
    return n;
  }
  function difference(v) {
    need(typeof v === 'string' && v.length <= 40 && /^(0|-?[1-9][0-9]*)$/.test(v), 'InvalidDifference', 'Difference must be a canonical signed decimal string.');
    const n = BigInt(v);
    need(n >= -MAX && n <= MAX, 'InvalidDifference', 'Difference magnitude exceeds UInt128.');
    return n;
  }
  function formatInteger(n, unit) {
    const digits = { fs: 0, ps: 3, ns: 6, us: 9, ms: 12, s: 15 }[unit];
    need(digits !== undefined, 'InvalidUnit', 'Unit must be fs, ps, ns, us, ms or s.');
    const sign = n < 0n ? '-' : '';
    const raw = (n < 0n ? -n : n).toString().padStart(digits + 1, '0');
    const fraction = digits ? raw.slice(-digits).replace(/0+$/, '') : '';
    return sign + (digits ? raw.slice(0, -digits) : raw) + (fraction ? '.' + fraction : '') + ' ' + unit;
  }
  const formatTime = (v, unit = 'fs') => formatInteger(time(v), unit);
  const formatDifference = (v, unit = 'fs') => formatInteger(difference(v), unit);
  const subtract = (a, b) => (time(b) - time(a)).toString();
  const compare = (a, b) => time(a) < time(b) ? -1 : time(a) > time(b) ? 1 : 0;

  // Bounded JSON reader rejects duplicate/unsafe object keys before JSON.parse can overwrite them.
  function parse(text, maxBytes = 262144) {
    need(typeof text === 'string' && text.length <= maxBytes && encoder.encode(text).length <= maxBytes, 'ByteLimit', 'JSON exceeds its byte budget.');
    let at = 0;
    function ws() { while (/[ \t\r\n]/.test(text[at] || '\0')) at++; }
    function str() {
      const start = at++;
      while (at < text.length) {
        const ch = text[at++];
        if (ch === '\\') { at++; continue; }
        if (ch === '"') {
          let value;
          try { value = JSON.parse(text.slice(start, at)); } catch { throw new Finding('InvalidJson', 'Invalid JSON string.'); }
          need(!/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/u.test(value), 'InvalidJson', 'Unpaired UTF-16 surrogate.');
          return value;
        }
      }
      throw new Finding('InvalidJson', 'Unterminated JSON string.');
    }
    function value(depth) {
      need(depth <= 24, 'DepthLimit', 'JSON nesting exceeds 24.'); ws();
      if (text[at] === '"') return str();
      if (text[at] === '{') {
        at++; const out = Object.create(null); ws();
        if (text[at] === '}') { at++; return out; }
        while (true) {
          ws(); need(text[at] === '"', 'InvalidJson', 'Object key is missing.'); const key = str();
          need(!Object.hasOwn(out, key), 'DuplicateKey', 'Duplicate JSON key.');
          need(!['__proto__', 'constructor', 'prototype'].includes(key), 'InvalidJson', 'Unsafe JSON key.');
          ws(); need(text[at++] === ':', 'InvalidJson', 'Object separator is missing.'); out[key] = value(depth + 1); ws();
          if (text[at] === '}') { at++; return out; }
          need(text[at++] === ',', 'InvalidJson', 'Object delimiter is missing.');
        }
      }
      if (text[at] === '[') {
        at++; const out = []; ws();
        if (text[at] === ']') { at++; return out; }
        while (true) {
          need(out.length < 2048, 'CountLimit', 'JSON array exceeds 2048 entries.'); out.push(value(depth + 1)); ws();
          if (text[at] === ']') { at++; return out; }
          need(text[at++] === ',', 'InvalidJson', 'Array delimiter is missing.');
        }
      }
      for (const [token, v] of [['true', true], ['false', false], ['null', null]]) {
        if (text.startsWith(token, at)) { at += token.length; return v; }
      }
      const match = /^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?/.exec(text.slice(at));
      need(match && match[0].length <= 64, 'InvalidJson', 'Invalid JSON value.'); at += match[0].length;
      const n = Number(match[0]); need(Number.isFinite(n), 'InvalidJson', 'Non-finite JSON number.'); return n;
    }
    const result = value(0); ws(); need(at === text.length, 'InvalidJson', 'Trailing or truncated JSON.'); return result;
  }
  function createValidator(schemaTexts) {
    need(object(schemaTexts) && Object.keys(schemaTexts).length <= 8, 'MissingSchema', 'Expected the bounded local schema set.');
    const schemas = Object.fromEntries(Object.entries(schemaTexts).map(([k, v]) => [k, freeze(parse(v, 65536))]));
    const keywords = new Set(['$schema', '$id', '$defs', '$ref', 'oneOf', 'type', 'properties', 'required', 'additionalProperties', 'propertyNames', 'maxProperties', 'items', 'minItems', 'maxItems', 'const', 'enum', 'minLength', 'maxLength', 'pattern', 'minimum', 'maximum']);
    function audit(s) {
      need(object(s) && Object.keys(s).every(k => keywords.has(k)), 'SchemaDefinition', 'Local schema uses an unsupported keyword.');
      if (s.type) need(['object', 'array', 'string', 'integer'].includes(s.type), 'SchemaDefinition', 'Local schema uses an unsupported type.');
      if (s.$ref) need(Object.keys(s).length === 1 && /^(?:[a-z0-9-]+\.schema\.json)?#?\/?(?:\$defs\/[A-Za-z0-9]+)?$/.test(s.$ref), 'SchemaDefinition', 'Expected a local schema reference without siblings.');
      for (const child of Object.values(s.$defs || {})) audit(child);
      for (const child of Object.values(s.properties || {})) audit(child);
      for (const child of s.oneOf || []) audit(child);
      for (const child of [s.items, s.propertyNames, s.additionalProperties]) if (object(child)) audit(child);
    }
    Object.values(schemas).forEach(audit);
    function validate(value, name) {
      need(Object.hasOwn(schemas, name), 'MissingSchema', 'Required local schema is absent.');
      function walk(v, s, document, path, depth) {
        need(depth < 40, 'Schema', 'Schema recursion exceeded.');
        if (s.$ref) {
          const [file, fragment = ''] = s.$ref.split('#');
          const doc = file ? schemas[file] : document;
          need(doc && (!fragment || fragment.startsWith('/$defs/')), 'MissingSchema', 'Unsupported schema reference.');
          const target = fragment ? fragment.slice(1).split('/').reduce((o, k) => o?.[k], doc) : doc;
          need(target, 'MissingSchema', 'Schema definition is absent.'); return walk(v, target, doc, path, depth + 1);
        }
        if (s.oneOf) {
          let matches = 0;
          for (const option of s.oneOf) { try { walk(v, option, document, path, depth + 1); matches++; } catch (e) { if (!(e instanceof Finding) || e.code !== 'Schema') throw e; } }
          need(matches === 1, 'Schema', path + ': expected exactly one schema variant.'); return;
        }
        if (Object.hasOwn(s, 'const')) need(equal(v, s.const), 'Schema', path + ': constant differs.');
        if (s.enum) need(s.enum.some(x => equal(v, x)), 'Schema', path + ': unknown enum value.');
        if (s.type === 'object') {
          need(object(v), 'Schema', path + ': expected object.');
          need(Object.keys(v).length <= (s.maxProperties ?? 128), 'Schema', path + ': too many properties.');
          for (const key of s.required || []) need(Object.hasOwn(v, key), 'Schema', path + ': missing ' + key + '.');
          for (const [key, item] of Object.entries(v)) {
            if (s.propertyNames) walk(key, s.propertyNames, document, path, depth + 1);
            const prop = s.properties?.[key];
            if (prop) walk(item, prop, document, path + '/' + key, depth + 1);
            else if (object(s.additionalProperties)) walk(item, s.additionalProperties, document, path + '/' + key, depth + 1);
            else need(s.additionalProperties !== false, 'Schema', path + ': unexpected property.');
          }
        } else if (s.type === 'array') {
          need(Array.isArray(v) && v.length >= (s.minItems || 0) && v.length <= s.maxItems, 'Schema', path + ': array bound/type.');
          v.forEach((x, i) => walk(x, s.items, document, path + '/' + i, depth + 1));
        } else if (s.type === 'string') {
          need(typeof v === 'string' && v.length >= (s.minLength || 0) && v.length <= s.maxLength && (!s.pattern || new RegExp(s.pattern).test(v)), 'Schema', path + ': string bound/syntax.');
        } else if (s.type === 'integer') need(Number.isSafeInteger(v) && v >= s.minimum && v <= s.maximum, 'Schema', path + ': integer bound/type.');
      }
      walk(value, schemas[name], schemas[name], '$', 0); return value;
    }
    return validate;
  }
  async function sha256(bytes) {
    need(globalThis.crypto?.subtle, 'MissingPrerequisite', 'Web Crypto SHA-256 is required.');
    return Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', bytes)), b => b.toString(16).padStart(2, '0')).join('');
  }
  function textOf(bytes) {
    try { return decoder.decode(bytes); } catch { throw new Finding('InvalidUtf8', 'Input must be strict UTF-8.'); }
  }
  function path(value) {
    need(typeof value === 'string' && /^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}$/.test(value) && value.split('/').every(x => x && x !== '.' && x !== '..'), 'InvalidPath', 'Expected a bounded normalized logical relative path.');
    return value;
  }
  function unique(items, key) {
    const found = new Set();
    for (const item of items) { need(!found.has(item[key]), 'DuplicateIdentity', 'Duplicate ' + key + '.'); found.add(item[key]); }
  }
  async function element(kind, instance, key) { return sha256(encoder.encode([kind, instance, key].map(x => x.length + ':' + x).join(''))); }

  function createCodec(schemaTexts) {
    const validate = createValidator(schemaTexts);
    const inputs = new WeakSet();
    const exactTicks = new WeakMap();
    function checkTrace(trace) {
      need(object(trace), 'Schema', 'Trace must be an object.');
      need(trace.schema === 'chdl-m04-fixed-trace-v1', 'UnknownVersion', 'Unsupported trace schema.');
      need(Array.isArray(trace.events) && trace.events.length > 0 && trace.events.length <= 128, 'CountLimit', 'Trace event count must be 1..128.');
      for (const e of trace.events) {
        need(object(e), 'Schema', 'Event must be an object.');
        time(e.timeFs);
        need(Number.isInteger(e.delta) && e.delta >= 0 && e.delta <= 32, 'InvalidDelta', 'Delta must be 0..32.');
        need(PHASES.includes(e.phase), 'InvalidPhase', 'Unknown or missing phase.');
        need(object(e.changes), 'Schema', 'Event changes must be an object.');
        for (const raw of Object.values(e.changes)) need(typeof raw === 'string' && raw.length > 0 && raw.length <= 1024 && /^[01XZ]+$/.test(raw), 'InvalidValue', 'Value must preserve the bounded four-state alphabet.');
      }
      validate(trace, 'trace-v1.schema.json');
      unique(trace.instances, 'id'); unique(trace.instances, 'path'); unique(trace.signals, 'id'); unique(trace.signals, 'key'); unique(trace.events, 'id');
      const instances = new Set(trace.instances.map(i => i.id));
      const signals = new Map(trace.signals.map(s => [s.id, s]));
      const state = Object.create(null); const samples = [];
      let prior = 0n;
      trace.instances.forEach(i => path(i.path));
      for (const s of trace.signals) {
        path(s.key); need(instances.has(s.instanceId), 'UnknownIdentity', 'Signal refers to an unknown instance.');
        need((s.sourceStatus === 'unmapped') === (s.source === null), 'SourceMismatch', 'Source mapping state differs.');
        need(s.domain !== 'Logic4' || s.width === 1, 'InvalidWidth', 'Logic4 must have width one.');
      }
      trace.events.forEach((e, index) => {
        const tick = time(e.timeFs);
        need(e.ordinal === index && tick >= prior, 'EventOrder', 'Events must retain exact time and contiguous ordinal order.'); prior = tick;
        for (const [id, raw] of Object.entries(e.changes)) {
          const signal = signals.get(id); need(signal, 'UnknownIdentity', 'Change refers to an unknown signal.');
          need(raw.length === signal.width && /^[01XZ]+$/.test(raw), 'InvalidValue', 'Value width or four-state alphabet differs.'); state[id] = raw;
        }
        need(Object.keys(state).length === signals.size, 'IncompleteTrace', 'First sample must initialize every signal.');
        samples.push({ id: e.id, ordinal: e.ordinal, timeFs: e.timeFs, delta: e.delta, phase: e.phase, values: { ...state } });
      });
      return samples;
    }
    async function decode(fileBytes, expectedManifestSha256 = EXPECTED_MANIFEST) {
      const start = performance.now();
      const deadline = () => need(performance.now() - start <= 10000, 'OperationTimeout', 'Decode exceeded 10 seconds.');
      const files = Object.create(null); let total = 0;
      need(object(fileBytes) && Object.keys(fileBytes).length <= 12, 'CountLimit', 'Expected at most 12 input files.');
      for (const [name, bytes] of Object.entries(fileBytes)) {
        path(name); need(bytes instanceof Uint8Array, 'InvalidBytes', 'File input must be Uint8Array.');
        total += bytes.byteLength; need(total <= 131072, 'ByteLimit', 'Fixture exceeds 128 KiB.'); files[name] = new Uint8Array(bytes);
      }
      need(files[MANIFEST], 'MissingManifest', 'Specimen manifest is missing.');
      need(/^[a-f0-9]{64}$/.test(expectedManifestSha256), 'ManifestMismatch', 'Explicit pinned manifest SHA-256 is required.');
      const manifestSha256 = await sha256(files[MANIFEST]);
      need(manifestSha256 === expectedManifestSha256, 'ManifestMismatch', 'Manifest differs from the pinned input.');
      const manifest = parse(textOf(files[MANIFEST]), 131072);
      need(manifest.schema === 'chdl-m04-specimen-manifest-v1', 'UnknownVersion', 'Unsupported manifest schema.');
      validate(manifest, 'manifest-v1.schema.json'); unique(manifest.files, 'path');
      const listed = new Set(manifest.files.map(f => path(f.path)));
      need(listed.has(TRACE) && listed.has(CATALOG) && !listed.has(MANIFEST), 'ManifestMismatch', 'Trace and catalog must be listed exactly once.');
      need(Object.keys(files).length === listed.size + 1 && Object.keys(files).every(p => p === MANIFEST || listed.has(p)), 'ManifestMismatch', 'Input file set differs from manifest.');
      const hashes = Object.create(null); const closure = [];
      for (const f of [...manifest.files].sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0)) {
        need(files[f.path], 'MissingSource', 'A manifest input is missing.');
        const hash = await sha256(files[f.path]); hashes[f.path] = hash;
        need(files[f.path].length === f.bytes && hash === f.sha256, 'ManifestMismatch', 'A manifest input hash or size differs.');
        closure.push(encoder.encode(f.path + '\n'), files[f.path], new Uint8Array([0])); deadline();
      }
      const trace = parse(textOf(files[TRACE]), 131072); const samples = checkTrace(trace);
      const catalog = parse(textOf(files[CATALOG]), 32768);
      need(catalog.schema === 'chdl-m04-source-catalog-v1', 'UnknownVersion', 'Unsupported source catalog schema.');
      validate(catalog, 'source-catalog-v1.schema.json'); unique(catalog.files, 'path');
      const sourceTexts = Object.create(null); let sourceBytes = 0;
      for (const f of catalog.files) {
        path(f.path); need(listed.has(f.path) && files[f.path], 'MissingSource', 'A catalog source is missing.');
        const bytes = files[f.path]; const text = textOf(bytes); sourceBytes += bytes.length;
        need(sourceBytes <= 32768, 'ByteLimit', 'Sources exceed 32 KiB.');
        need(f.inputBytes === bytes.length && f.inputByteHash === hashes[f.path] && f.hash === await sha256(encoder.encode(text)) && f.utf16Length === text.length, 'SourceMismatch', 'Source text, hash, byte length or UTF-16 length differs.');
        need((f.lineEnding === 'LF' && !text.includes('\r')) || (f.lineEnding === 'CRLF' && !/(^|[^\r])\n|\r(?!\n)/.test(text)), 'SourceMismatch', 'Source line ending differs.');
        sourceTexts[f.path] = text;
      }
      for (const i of trace.instances) need(i.id === await element('instance', i.path, i.declaration), 'IdentityMismatch', 'Instance ID differs from accepted native identity.');
      for (const s of trace.signals) {
        const i = trace.instances.find(i => i.id === s.instanceId);
        // Display keys (left/count, clk) are not native bound declaration keys.
        // The explicitly unmapped marker has no declaration key to reconstruct.
        if (s.source) need(s.id === await element('storage', i.path, s.source.declaration), 'IdentityMismatch', 'Signal ID differs from accepted native identity.');
      }
      const sourceTokens = Object.create(null);
      for (const item of [...trace.instances, ...trace.signals]) {
        if (!item.source) continue;
        const s = item.source; path(s.path); const f = catalog.files.find(f => f.path === s.path);
        need(f && s.hash === f.hash, 'SourceMismatch', 'Source reference differs from catalog.');
        const text = sourceTexts[s.path]; const token = s.declaration.split('.').at(-1);
        need(s.start + s.length <= text.length && text.slice(s.start, s.start + s.length) === token, 'SourceSpanMismatch', 'UTF-16 source span does not select its declaration token.');
        sourceTokens[item.id] = token;
      }
      const assignments = trace.events.reduce((n, e) => n + Object.keys(e.changes).length, 0);
      need(manifest.revision === trace.specimenId && equal(manifest.counts, { signals: trace.signals.length, instances: trace.instances.length, events: samples.length, valueAssignments: assignments, sourceFiles: catalog.files.length }), 'ManifestMismatch', 'Manifest identity or counts differ.');
      const bytes = new Uint8Array(closure.reduce((n, a) => n + a.length, 0)); let offset = 0;
      for (const a of closure) { bytes.set(a, offset); offset += a.length; }
      const identity = { specimenId: trace.specimenId, manifestSha256, traceSha256: hashes[TRACE], sourceCatalogSha256: hashes[CATALOG], corpusSha256: await sha256(bytes), nativeDigest: manifest.nativeContract.digest };
      const input = freeze({ identity, trace, catalog, samples, sourceTokens });
      exactTicks.set(input, Object.freeze(samples.map(s => time(s.timeFs)))); deadline(); inputs.add(input); return input;
    }
    function validInput(input) { need(inputs.has(input), 'InvalidInput', 'Input must be decoded by this codec.'); }
    function sample(input, id) {
      validInput(input); const found = input.samples.find(s => s.id === id); need(found, 'MissingSample', 'Sample is absent.'); return found;
    }
    function window(input, args) {
      validInput(input); const origin = time(args.originFs); const end = time(args.endFs);
      need(end >= origin, 'InvalidWindow', 'Window end precedes origin.');
      const ticks = exactTicks.get(input);
      const selected = input.samples.filter((s, i) => ticks[i] >= origin && ticks[i] <= end);
      need(selected.length <= args.limit, 'QueryLimit', 'Window would exceed requested result count; no partial result returned.');
      return { originFs: args.originFs, endFs: args.endFs, widthPx: args.widthPx, samples: selected.map(s => ({ ...s, pixel: Number((ticks[s.ordinal] - origin) * BigInt(args.widthPx) / (end - origin + 1n)) })) };
    }
    function resultSemantics(result) {
      validate(result, 'result-v1.schema.json');
      if (result.status !== 'success') return;
      const data = result.data;
      if (['sample', 'select'].includes(result.operation)) checkSample(data);
      if (result.operation === 'window') {
        const start = time(data.originFs); const end = time(data.endFs); need(end >= start, 'InvalidWindow', 'Invalid result window.');
        data.samples.forEach(checkSample);
        let ordinal = -1; let prior = start;
        for (const s of data.samples) {
          const tick = time(s.timeFs);
          need(tick >= prior && tick <= end && s.ordinal > ordinal && s.pixel === Number((tick - start) * BigInt(data.widthPx) / (end - start + 1n)), 'InvalidResult', 'Result window ordering or bucket differs.'); prior = tick; ordinal = s.ordinal;
        }
      }
      if (result.operation === 'difference') { difference(data.differenceFs); need(data.label === formatDifference(data.differenceFs), 'InvalidResult', 'Difference label differs.'); }
    }
    function checkSample(s) { time(s.timeFs); }
    function createSession(input, sessionId) {
      validInput(input); need(typeof sessionId === 'string' && /^[A-Za-z0-9_-]{1,80}$/.test(sessionId), 'InvalidSession', 'A fresh bounded session ID is required.');
      let open = true; let generation = 0; let pending = null;
      function live() { need(open, 'ClosedSession', 'Trace session is closed.'); }
      function request(operation, args, budgetMs = 1000) {
        live(); need(generation < 2147483647, 'GenerationLimit', 'Session request generation is exhausted.');
        const next = { schema: 'chdl-m04-query-v1', sessionId, generation: generation + 1, requestId: 'q' + (generation + 1), input: input.identity, operation, budgetMs, args: clone(args) };
        validate(next, 'request-v1.schema.json'); generation++; pending = freeze(next); return pending;
      }
      function matches(envelope) {
        need(envelope.sessionId === sessionId && equal(envelope.input, input.identity), 'ForeignReply', 'Session or immutable input identity differs.');
        need(pending && envelope.generation === pending.generation && envelope.requestId === pending.requestId && envelope.operation === pending.operation, 'StaleReply', 'Request generation, ID or operation is stale.');
      }
      function execute(rawRequest, clock = () => performance.now()) {
        live(); const req = parse(typeof rawRequest === 'string' ? rawRequest : JSON.stringify(rawRequest)); validate(req, 'request-v1.schema.json'); matches(req);
        need(equal(req, pending), 'ForeignRequest', 'Issued request arguments or budget differ.');
        const start = clock(); const envelope = { schema: 'chdl-m04-result-v1', sessionId, generation: req.generation, requestId: req.requestId, input: input.identity, operation: req.operation };
        let result;
        try {
          let data;
          switch (req.operation) {
            case 'sample': data = sample(input, req.args.sampleId); break;
            case 'select': data = input.samples.find(s => s.timeFs === req.args.timeFs && s.delta === req.args.delta && s.phase === req.args.phase && s.ordinal === req.args.ordinal); time(req.args.timeFs); need(data, 'MissingSample', 'Exact time/delta/phase/ordinal sample is absent.'); break;
            case 'window': data = window(input, req.args); break;
            case 'difference': { const a = sample(input, req.args.a); const b = sample(input, req.args.b); const fs = subtract(a.timeFs, b.timeFs); data = { ...req.args, differenceFs: fs, label: formatDifference(fs) }; break; }
            case 'catalog': data = { instances: input.trace.instances, signals: input.trace.signals }; break;
            case 'source': { const s = input.trace.signals.find(s => s.id === req.args.signalId); need(s, 'UnknownIdentity', 'Signal is absent.'); need(s.source, 'UnmappedSource', 'Recorded signal has no source declaration.'); data = { signalId: s.id, instanceId: s.instanceId, source: s.source, token: input.sourceTokens[s.id] }; break; }
          }
          need(clock() - start <= req.budgetMs, 'OperationTimeout', 'Query exceeded its requested time budget.');
          result = { ...envelope, status: 'success', complete: true, data };
        } catch (e) {
          if (!(e instanceof Finding)) throw e;
          result = { ...envelope, status: 'failure', complete: false, finding: { code: e.code, message: e.message } };
        }
        resultSemantics(result); need(encoder.encode(JSON.stringify(result)).length <= 262144, 'ByteLimit', 'Result exceeds message budget.'); return freeze(result);
      }
      function accept(rawResult) {
        live(); const result = parse(typeof rawResult === 'string' ? rawResult : JSON.stringify(rawResult)); resultSemantics(result); matches(result);
        // A correctly correlated but incomplete/forged success must not update a view.
        if (result.status === 'success') {
          const expected = execute(pending);
          need(expected.status === 'success' && equal(result.data, expected.data), 'InvalidResult', 'Result differs from the complete fixed query.');
        }
        pending = null; return freeze(result);
      }
      return Object.freeze({ request, execute, accept, close() { open = false; pending = null; }, get isOpen() { return open; } });
    }
    async function verifySource(input, signalId, currentText) {
      validInput(input); const signal = input.trace.signals.find(s => s.id === signalId);
      need(signal, 'UnknownIdentity', 'Signal is absent.'); need(signal.source, 'UnmappedSource', 'Recorded signal has no declaration.');
      need(typeof currentText === 'string', 'MissingSource', 'Current source buffer is missing.');
      need(encoder.encode(currentText).length <= 32768, 'ByteLimit', 'Current source exceeds 32 KiB.');
      const s = signal.source;
      need(await sha256(encoder.encode(currentText)) === s.hash, 'StaleSource', 'Current source buffer hash differs.');
      need(currentText.slice(s.start, s.start + s.length) === input.sourceTokens[signal.id], 'SourceSpanMismatch', 'Current UTF-16 span differs.');
      const prefix = currentText.slice(0, s.start); const line = prefix.split('\n').length; const last = prefix.lastIndexOf('\n');
      return freeze({ signalId, instanceId: signal.instanceId, source: s, token: input.sourceTokens[signal.id], line, columnUtf16: s.start - last });
    }
    return Object.freeze({ decode, validate, checkTrace, createSession, verifySource });
  }
  return Object.freeze({ Finding, MAX, MANIFEST, TRACE, CATALOG, EXPECTED_MANIFEST, parse, createCodec, time, difference, subtract, compare, formatTime, formatDifference, sha256 });
});
