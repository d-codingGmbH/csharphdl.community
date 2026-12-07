'use strict';

(function (root, factory) {
  const renderer = factory();
  if (typeof module === 'object' && module.exports) module.exports = renderer;
  else root.ChdlMixedWaveform = renderer;
})(globalThis, function () {
  const mixedProfiles = new Set(['mixed-original-trace-v1', 'mixed-solver-originals-v1']);
  const querySchema = 'chdl.trace.mixed.query.v1';
  const measurementSchema = 'chdl.trace.mixed.measurement.v1';
  const phases = ['StartupSettled', 'Before', 'Stimulus', 'Sample', 'IntakeSettle', 'PreCommit',
    'Evaluate', 'Commit', 'Propagate', 'Settled'];
  const signalKey = key => JSON.stringify([key.instanceId, key.signalId]);
  const addressKey = address => JSON.stringify([signalKey(address.key), address.timeFs, address.phase,
    address.delta, address.frameOrdinal, address.sampleOrdinal]);
  const originKey = origin => JSON.stringify([origin?.sourceSha256, origin?.modelSha256, origin?.configurationSha256]);
  const compare = (a, b) => a < b ? -1 : a > b ? 1 : 0;
  const time = value => BigInt(value);
  const clamp = (value, min, max) => value < min ? min : value > max ? max : value;

  function need(condition, message, code = 'MixedResponse') {
    if (!condition) throw Object.assign(new Error(message), {code});
  }

  function order(a, b) {
    return compare(time(a.timeFs), time(b.timeFs)) || compare(phases.indexOf(a.phase), phases.indexOf(b.phase)) ||
      compare(a.delta, b.delta) || compare(time(a.frameOrdinal), time(b.frameOrdinal)) ||
      compare(time(a.sampleOrdinal), time(b.sampleOrdinal));
  }

  function compareValue(a, b) {
    return compare(time(a.numerator) * time(b.denominator), time(b.numerator) * time(a.denominator));
  }

  function formatValue(value, unit) {
    if (!value) return '—';
    const number = value.denominator === '1' ? value.numerator : value.numerator + '/' + value.denominator;
    return number + (unit === 'binaryCode' ? ' code' : ' ' + visibleUnit(unit));
  }

  const visibleUnit = unit => unit === 'uV' ? 'µV' : unit;

  function coordinate(point) {
    const at = point.address;
    return at.timeFs + ' fs · ' + at.phase + ' Δ' + at.delta + ' · #' + at.frameOrdinal + '/' + at.sampleOrdinal;
  }

  function project(value, from, to, pixels) {
    if (to === from) return 0;
    return Number((clamp(value, from, to) - from) * BigInt(pixels) / (to - from));
  }

  function projectValue(value, min, max, height) {
    if (compareValue(min, max) === 0) return Math.floor(height / 2);
    const v = time(value.numerator), vd = time(value.denominator);
    const a = time(min.numerator), ad = time(min.denominator);
    const b = time(max.numerator), bd = time(max.denominator);
    return Number((v * ad - a * vd) * bd * BigInt(height) / ((b * ad - a * bd) * vd));
  }

  function gapBetween(gaps, from, to) {
    return gaps.some(gap => time(gap.fromTimeFs) <= to && time(gap.untilTimeFs) > from);
  }

  async function readWindow(view, selection, request, signal) {
    const {from, to, keys, unit = null, quantum = null, rows = null, preview = null} = selection;
    const records = [];
    let metadata, cursor = null;
    const cursors = new Set();
    for (let page = 1; page <= 256; page++) {
      signal.throwIfAborted();
      const reply = await request({
        schema: querySchema, profile: view.profile, artifactId: view.artifactId, sourceMode: view.sourceMode,
        fromTimeFs: from.toString(), toTimeFs: to.toString(), signals: keys, pageRecords: 128,
        pageBytes: 131072, cursor, displayUnit: unit, resolvedQuantum: quantum,
        interpolateTimeFs: preview, displayRows: rows
      }, signal);
      signal.throwIfAborted();
      need(reply?.schema === 'chdl.trace.mixed.result.v1' && reply.profile === view.profile && reply.artifactId === view.artifactId &&
        reply.sourceMode === view.sourceMode && originKey(reply.origin) === originKey(view.origin),
      'The window belongs to a different source or trace.', 'Stale');
      need(reply.page === page && reply.pageComplete === true && typeof reply.hasMore === 'boolean' &&
        (reply.status === 'Succeeded' && reply.completeSelection === true ||
          reply.status === 'Incomplete' && reply.completeSelection === false) &&
        Number.isInteger(reply.originalCount) && reply.originalCount >= 0 && reply.originalCount <= 4096 &&
        Array.isArray(reply.originals) && reply.originals.length <= 128 &&
        Array.isArray(reply.gaps) && reply.gaps.length <= 128 && Array.isArray(reply.signals) && reply.signals.length === keys.length,
      'The trace page is incomplete or exceeds the supported bounds.');
      const selectedKeys = new Set(keys.map(signalKey));
      need(new Set(reply.signals.map(item => signalKey(item.key))).size === keys.length &&
        reply.signals.every(item => selectedKeys.has(signalKey(item.key))) &&
        reply.gaps.every(gap => selectedKeys.has(signalKey(gap.key)) && time(gap.fromTimeFs) < time(gap.untilTimeFs)),
      'The window contains a different signal selection.');
      if (page === 1) metadata = reply;
      else need(metadata.originalCount === reply.originalCount && metadata.status === reply.status &&
        JSON.stringify(metadata.gaps) === JSON.stringify(reply.gaps) &&
        JSON.stringify(metadata.signals) === JSON.stringify(reply.signals) && !reply.reduction && !reply.interpolation,
      'Trace metadata changed during pagination.');
      for (const point of reply.originals) {
        const at = point.address;
        need(point.origin === 'Original' && selectedKeys.has(signalKey(at.key)) && phases.includes(at.phase) &&
          time(at.timeFs) >= from && time(at.timeFs) <= to &&
          (!records.length || order(records.at(-1).address, at) < 0),
        'Original addresses are missing or out of order.');
        records.push(point);
      }
      need(records.length <= metadata.originalCount, 'The original count was exceeded.');
      if (!reply.hasMore) {
        need(reply.nextCursor === null && records.length === metadata.originalCount, 'The original count is incomplete.');
        const addresses = new Set(records.map(point => addressKey(point.address)));
        let retained = addresses;
        if (metadata.reduction) {
          const reduction = metadata.reduction;
          need(metadata.completeSelection && rows !== null && reduction.origin === 'ReducedOriginalAddresses' &&
            reduction.originalPointCount === records.length && Array.isArray(reduction.addresses) &&
            reduction.retainedPointCount === reduction.addresses.length && reduction.retainedPointCount <= rows,
          'The display reduction does not match the captured window.');
          retained = new Set(reduction.addresses.map(addressKey));
          need(retained.size === reduction.retainedPointCount && [...retained].every(key => addresses.has(key)),
            'The display reduction contains an unknown or duplicate original address.');
        } else need(rows === null, 'The requested display reduction is missing.');
        return {metadata, records, retained};
      }
      cursor = reply.nextCursor;
      need(reply.originals.length > 0 && typeof cursor === 'string' && cursor.length > 0 && cursor.length <= 4096 &&
        !cursors.has(cursor), 'A trace page repeated or failed to make progress.');
      cursors.add(cursor);
    }
    need(false, 'The trace exceeded the supported page count.');
  }

  function mount(root, options) {
    const {view, request} = options;
    need(mixedProfiles.has(view?.profile) && /^[a-f0-9]{64}$/.test(view.artifactId) &&
      ['CurrentCatalogVerified', 'ArtifactBoundHistorical'].includes(view.sourceMode) &&
      [view.origin?.sourceSha256, view.origin?.modelSha256, view.origin?.configurationSha256].every(hash => /^[a-f0-9]{64}$/.test(hash)) &&
      Array.isArray(view.signals) && view.signals.length > 0 && view.signals.length <= 32 && typeof request === 'function',
    'Choose a registered mixed trace.');
    const first = time(view.fromTimeFs), last = time(view.toTimeFs);
    need(first >= 0n && first <= last, 'Choose an admitted trace span.');
    const doc = root.ownerDocument, win = doc.defaultView;
    const life = new AbortController();
    const keys = view.signals.map(item => item.key);
    const signalIds = keys.map(signalKey);
    need(new Set(signalIds).size === signalIds.length, 'Trace signals must be distinct.');
    const el = (tag, text, cls) => {
      const node = doc.createElement(tag);
      if (text) node.textContent = text;
      if (cls) node.className = cls;
      return node;
    };
    const on = (node, type, action) => node.addEventListener(type, action, {signal: life.signal});
    const range = el('div', '', 'mixed-range'), status = el('p', '', 'mixed-status');
    const startTime = el('span'), endTime = el('span');
    range.append(startTime, endTime);
    status.setAttribute('role', 'status');
    const bar = el('div', '', 'mixed-toolbar'), chart = el('div', '', 'mixed-chart');
    const strip = el('div', '', 'mixed-cursors'), details = el('details', '', 'mixed-details');
    const readout = el('output'), anchorLabels = {A: el('span'), B: el('span')};
    const selection = el('select');
    selection.setAttribute('aria-label', 'Original samples at selected position');
    const timeEntry = el('input');
    timeEntry.inputMode = 'numeric';
    timeEntry.maxLength = 39;
    timeEntry.setAttribute('aria-label', 'Interpolation time in femtoseconds');
    timeEntry.placeholder = 'Time (fs)';
    const derived = el('output');
    const resolution = el('input');
    resolution.maxLength = 80;
    resolution.placeholder = 'e.g. 1/100';
    resolution.setAttribute('aria-label', 'Requested resolution in the selected signal unit');
    const precision = el('output');
    const anchors = {A: null, B: null};
    const lanes = new Map();
    let from = first, to = last, active = 'A', selected = signalIds[0], windowData = null;
    let operation = null, measurement = null, preview = null, finding = null, stale = false, drawFrame = 0;
    let measureTask, previewTask;
    const state = () => ({
      artifactId: view.artifactId, fromTimeFs: from.toString(), toTimeFs: to.toString(), cursor: active,
      originalCount: windowData?.records.length ?? null, displayedCount: windowData?.retained.size ?? null,
      complete: windowData?.metadata.completeSelection ?? false, anchors, measurement, preview, finding, stale
    });
    function repaint() {
      if (drawFrame || life.signal.aborted) return;
      drawFrame = win.requestAnimationFrame(() => {
        drawFrame = 0;
        for (const lane of lanes.values()) draw(lane);
      });
    }
    function button(symbol, label, action) {
      const control = el('button', symbol);
      control.type = 'button';
      control.title = label;
      control.setAttribute('aria-label', label);
      on(control, 'click', action);
      return control;
    }
    const aButton = button('A', 'Select cursor A', () => setActive('A'));
    const bButton = button('B', 'Select cursor B', () => setActive('B'));
    const reduce = button('≋', 'Reduce displayed points', () => {
      reduce.setAttribute('aria-pressed', String(reduce.getAttribute('aria-pressed') !== 'true'));
      void load();
    });
    reduce.setAttribute('aria-pressed', 'false');
    bar.setAttribute('role', 'group');
    bar.setAttribute('aria-label', 'Waveform controls');
    bar.append(button('‹', 'Pan left', () => move('pan', -1)), button('›', 'Pan right', () => move('pan', 1)),
      button('−', 'Zoom out', () => move('zoom', -1)), button('+', 'Zoom in', () => move('zoom', 1)),
      button('⛶', 'Fit captured span', () => { from = first; to = last; void load(); }), aButton, bButton, reduce);
    strip.append(anchorLabels.A, anchorLabels.B, readout);
    const form = el('form');
    const interpolation = button('Preview', 'Preview linear interpolation', () => { void interpolate(); });
    form.append(timeEntry, interpolation);
    on(form, 'submit', event => { event.preventDefault(); void interpolate(); });
    const precisionForm = el('form');
    precisionForm.append(resolution, button('Check resolution', 'Check requested resolution', () => { void checkPrecision(); }));
    on(precisionForm, 'submit', event => { event.preventDefault(); void checkPrecision(); });
    details.append(el('summary', 'Samples and precision'), selection, form, derived, precisionForm, precision);
    root.replaceChildren(bar, range, chart, strip, details, status);
    root.classList.add('mixed-waveform');
    const observer = new win.ResizeObserver(repaint);
    for (const signal of view.signals) {
      const id = signalKey(signal.key), lane = el('div', '', 'mixed-lane'), label = el('div', '', 'mixed-label');
      const name = el('strong', signal.key.signalId);
      name.title = signal.key.instanceId + ' · ' + signal.key.signalId;
      const units = el('small', signal.unit ?? 'Logic');
      const canvas = el('canvas');
      canvas.tabIndex = 0;
      canvas.setAttribute('aria-label', name.title + '. Left and Right: sample. Up and Down: signal. Home and End: limits. A or B: cursor.');
      label.append(name, units);
      lane.append(label, canvas);
      chart.append(lane);
      const entry = {id, signal, canvas, units};
      lanes.set(id, entry);
      observer.observe(canvas);
      on(canvas, 'click', event => pick(entry, event));
      on(canvas, 'keydown', event => navigate(entry, event));
      on(canvas, 'focus', () => {
        if (selected !== id) {
          precision.textContent = '';
          previewTask?.abort();
        }
        selected = id;
      });
    }
    on(selection, 'change', () => {
      const item = windowData?.records.find(point => addressKey(point.address) === selection.value);
      if (item) anchor(item);
    });

    function inspect() {
      return JSON.parse(JSON.stringify(state()));
    }

    function show() {
      startTime.textContent = from + ' fs';
      startTime.title = from + ' fs (absolute start)';
      endTime.textContent = '+' + (to - from) + ' fs';
      endTime.title = to + ' fs (absolute end)';
      aButton.setAttribute('aria-pressed', String(active === 'A'));
      bButton.setAttribute('aria-pressed', String(active === 'B'));
      for (const label of ['A', 'B']) {
        const point = anchors[label];
        if (point) {
          const at = point.address;
          anchorLabels[label].replaceChildren(el('strong', label), el('span', at.timeFs + ' fs', 'mixed-time'),
            el('span', 'Original · ' + at.phase + ' Δ' + at.delta + ' · #' + at.frameOrdinal + '/' + at.sampleOrdinal),
            el('span', point.bits ?? formatValue(point.displayValue, point.displayUnit)));
        } else anchorLabels[label].textContent = label + ' —';
      }
      readout.textContent = measurement ? 'Δ ' + measurement.signedTimeDeltaFs + ' fs' +
        (measurement.signedValueDelta ? ' · ' + formatValue(measurement.signedValueDelta, measurement.displayUnit) : '') : '';
      derived.textContent = preview ? 'Interpolated · ' + preview.timeFs + ' fs · ' +
        formatValue(preview.value, preview.unit) + ' · ' + preview.leftOriginalAddress.timeFs +
        '–' + preview.rightOriginalAddress.timeFs + ' fs' : '';
      const count = windowData ? windowData.retained.size + ' displayed / ' + windowData.records.length + ' original samples' : '';
      const boundary = windowData && (!windowData.metadata.completeSelection ? 'Incomplete capture' :
        windowData.metadata.gaps.length === 1 ? '1 capture gap' :
          windowData.metadata.gaps.length ? windowData.metadata.gaps.length + ' capture gaps' : '');
      status.textContent = [finding ? finding.code + ' · ' + finding.message : '', count, boundary,
        operation && !windowData && !finding ? 'Loading capture…' : ''].filter(Boolean).join(' · ');
      repaint();
      options.onObserved?.(inspect());
    }

    function setActive(label) {
      active = label;
      show();
    }

    function failure(error) {
      finding = {code: error.code || 'MixedTrace', message: String(error.message || 'Trace request failed.').slice(0, 400)};
      if (['Stale', 'PayloadCommitment', 'OriginCommitment', 'PublicationCommitment'].includes(finding.code)) {
        stale = true;
        operation?.abort();
        measureTask?.abort();
        previewTask?.abort();
        windowData = measurement = preview = null;
        precision.textContent = '';
        anchors.A = anchors.B = null;
        selection.replaceChildren();
      }
    }

    async function load() {
      if (stale || life.signal.aborted) return;
      operation?.abort();
      previewTask?.abort();
      const controller = operation = new AbortController();
      windowData = preview = finding = null;
      precision.textContent = '';
      selection.replaceChildren();
      show();
      try {
        const rows = reduce.getAttribute('aria-pressed') === 'true' ? (options.displayRows ?? 64) : null;
        const result = await readWindow(view, {from, to, keys, rows}, request, controller.signal);
        controller.signal.throwIfAborted();
        windowData = result;
        for (const lane of lanes.values()) {
          const example = windowData.records.find(point => signalKey(point.address.key) === lane.id);
          lane.units.textContent = lane.signal.unit === null ? 'Logic · ' + lane.signal.width + ' bit' :
            (example?.displayUnit === 'binaryCode' ? 'Code' : visibleUnit(lane.signal.unit)) +
              (example ? ' · step ' + formatValue(example.retainedPrecision, example.displayUnit) : '');
          lane.units.title = lane.units.textContent;
        }
      } catch (error) {
        if (!controller.signal.aborted) failure(error);
      } finally {
        if (operation === controller) operation = null;
        if (!controller.signal.aborted || stale) show();
      }
    }

    function pointsFor(id) {
      return windowData?.records.filter(point => signalKey(point.address.key) === id) ?? [];
    }

    function gapsFor(id) {
      return windowData?.metadata.gaps.filter(gap => signalKey(gap.key) === id) ?? [];
    }

    function move(kind, direction) {
      if (stale) return;
      const span = to - from;
      if (kind === 'pan') {
        const offset = (span / 2n || 1n) * BigInt(direction);
        from = clamp(from + offset, first, last - span);
        to = from + span;
      } else {
        const next = clamp(direction > 0 ? span / 2n : (span || 1n) * 2n, last === first ? 0n : 1n, last - first);
        const point = anchors[active];
        const center = point && time(point.address.timeFs) >= from && time(point.address.timeFs) <= to ?
          time(point.address.timeFs) : from + span / 2n;
        from = clamp(center - next / 2n, first, last - next);
        to = from + next;
      }
      void load();
    }

    function navigate(lane, event) {
      if (event.altKey || event.ctrlKey || event.metaKey) return;
      const key = event.key;
      if (key === 'ArrowUp' || key === 'ArrowDown') {
        event.preventDefault();
        const index = signalIds.indexOf(lane.id) + (key === 'ArrowUp' ? -1 : 1);
        lanes.get(signalIds[index])?.canvas.focus();
      } else if (['a', 'A', 'b', 'B'].includes(key)) {
        event.preventDefault();
        setActive(key.toUpperCase());
      } else if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(key)) {
        event.preventDefault();
        const list = pointsFor(lane.id);
        if (!list.length) return;
        const prior = anchors[active];
        const at = prior ? list.findIndex(point => addressKey(point.address) === addressKey(prior.address)) : -1;
        const index = key === 'Home' ? 0 : key === 'End' ? list.length - 1 :
          Math.max(0, Math.min(list.length - 1, at + (key === 'ArrowLeft' ? -1 : 1)));
        anchor(list[index]);
      }
    }

    function pick(lane, event) {
      lane.canvas.focus();
      const rect = lane.canvas.getBoundingClientRect();
      const width = Math.max(1, Math.floor(rect.width) - 1);
      const x = Math.max(0, Math.min(width, Math.floor(event.clientX - rect.left)));
      const at = from + (BigInt(x) * (to - from) + BigInt(Math.floor(width / 2))) / BigInt(width);
      const list = pointsFor(lane.id);
      if (gapBetween(gapsFor(lane.id), at, at) || !list.length ||
        (!windowData.metadata.completeSelection && (at < time(list[0].address.timeFs) || at > time(list.at(-1).address.timeFs)))) {
        finding = {code: 'NotCaptured', message: 'This position has no captured sample.'};
        show();
        return;
      }
      let distance = Infinity, hits = [];
      for (const point of list) {
        const difference = Math.abs(project(time(point.address.timeFs), from, to, width) - x);
        if (difference < distance) { distance = difference; hits = []; }
        if (difference === distance) hits.push(point);
      }
      if (hits.length === 1) anchor(hits[0]);
      else {
        details.open = true;
        selection.replaceChildren(...hits.map(point => {
          const option = el('option', coordinate(point) + ' · ' + (point.bits ?? formatValue(point.displayValue, point.displayUnit)));
          option.value = addressKey(point.address);
          return option;
        }));
        selection.selectedIndex = -1;
        selection.focus();
        finding = null;
        show();
      }
    }

    function anchor(point) {
      anchors[active] = point;
      measurement = finding = null;
      measureTask?.abort();
      show();
      if (anchors.A && anchors.B) void measure(anchors.A, anchors.B);
    }

    async function measure(a, b) {
      const controller = measureTask = new AbortController();
      try {
        const result = await request({
          schema: measurementSchema, profile: view.profile, artifactId: view.artifactId, sourceMode: view.sourceMode,
          first: a.address, second: b.address, displayUnit: a.displayUnit ?? null, resolvedQuantum: null
        }, controller.signal);
        controller.signal.throwIfAborted();
        need(result?.schema === 'chdl.trace.mixed.measurement-result.v1' && result.status === 'Succeeded' &&
          result.artifactId === view.artifactId && result.sourceMode === view.sourceMode && result.origin === 'Original' &&
          result.exact === true && addressKey(result.first.address) === addressKey(a.address) &&
          addressKey(result.second.address) === addressKey(b.address) &&
          time(result.signedTimeDeltaFs) === time(b.address.timeFs) - time(a.address.timeFs),
        'The measurement does not match the selected originals.');
        measurement = result;
      } catch (error) {
        if (!controller.signal.aborted) failure(error);
      } finally {
        if (!controller.signal.aborted || stale) show();
      }
    }

    async function interpolate() {
      if (stale || !windowData) return;
      previewTask?.abort();
      const controller = previewTask = new AbortController(), lane = lanes.get(selected);
      const text = timeEntry.value.trim();
      preview = finding = null;
      try {
        need(/^(0|[1-9][0-9]{0,38})$/.test(text), 'Enter a whole femtosecond timestamp.', 'InvalidTime');
        const result = await readWindow(view, {from, to, keys: [lane.signal.key], preview: text}, request, controller.signal);
        controller.signal.throwIfAborted();
        const item = result.metadata.interpolation;
        need(item?.origin === 'Interpolated' && item.method === 'Linear' && item.timeFs === text &&
          signalKey(item.leftOriginalAddress.key) === lane.id && signalKey(item.rightOriginalAddress.key) === lane.id &&
          time(item.leftOriginalAddress.timeFs) < time(text) && time(item.rightOriginalAddress.timeFs) > time(text),
        'The interpolation does not match the selected axis.');
        preview = item;
      } catch (error) {
        if (!controller.signal.aborted) failure(error);
      } finally {
        if (!controller.signal.aborted || stale) show();
      }
    }

    async function checkPrecision() {
      if (stale || !windowData) return;
      previewTask?.abort();
      const controller = previewTask = new AbortController(), lane = lanes.get(selected);
      precision.textContent = '';
      finding = null;
      try {
        const parts = /^([1-9][0-9]{0,38})(?:\/([1-9][0-9]{0,38}))?$/.exec(resolution.value.trim());
        need(parts, 'Enter a positive reduced fraction in the selected signal unit.', 'InvalidResolution');
        const quantum = {numerator: parts[1], denominator: parts[2] ?? '1'};
        await readWindow(view, {from, to, keys: [lane.signal.key], quantum}, request, controller.signal);
        controller.signal.throwIfAborted();
        precision.textContent = 'Available resolution · ' + formatValue(quantum, lane.signal.unit);
      } catch (error) {
        if (!controller.signal.aborted) failure(error);
      } finally {
        if (!controller.signal.aborted || stale) show();
      }
    }

    function draw(lane) {
      const {canvas, id, signal} = lane;
      const rect = canvas.getBoundingClientRect();
      const width = Math.max(1, Math.floor(rect.width)), height = Math.max(1, Math.floor(rect.height));
      const ratio = Math.min(3, win.devicePixelRatio || 1);
      canvas.width = Math.ceil(width * ratio);
      canvas.height = Math.ceil(height * ratio);
      const ctx = canvas.getContext('2d');
      ctx.scale(ratio, ratio);
      const style = win.getComputedStyle(canvas);
      const color = key => style.getPropertyValue('--mixed-' + key).trim();
      const gaps = gapsFor(id), xFor = at => project(time(at), from, to, width - 1);
      const raw = pointsFor(id), points = raw.filter(point => windowData.retained.has(addressKey(point.address)));
      ctx.strokeStyle = color('grid');
      ctx.beginPath();
      for (let i = 1; i < 4; i++) {
        const x = Math.floor(width * i / 4) + 0.5;
        ctx.moveTo(x, 0);
        ctx.lineTo(x, height);
      }
      ctx.stroke();
      for (const gap of gaps) {
        const x = xFor(gap.fromTimeFs);
        ctx.fillStyle = color('gap');
        ctx.fillRect(x, 0, Math.max(2, xFor(gap.untilTimeFs) - x), height);
      }
      const line = (x1, y1, x2, y2, ink, dashed = false) => {
        ctx.strokeStyle = ink;
        ctx.setLineDash(dashed ? [3, 3] : []);
        ctx.beginPath();
        ctx.moveTo(x1, y1);
        ctx.lineTo(x2, y2);
        ctx.stroke();
      };
      let derivedY = null;
      if (points.length) {
        if (signal.quantity === 'digital') {
          const level = bits => bits === '0' ? height - 8 : bits === '1' ? 8 : Math.floor(height / 2);
          for (let i = 0; i < points.length; i++) {
            const point = points[i], x = xFor(point.address.timeFs);
            const next = points[i + 1], edge = level(point.bits);
            const ink = /[XZ]/.test(point.bits) ? color('unknown') : color('digital');
            const bus = signal.width > 1, unknown = /[XZ]/.test(point.bits);
            ctx.fillStyle = ink;
            ctx.fillRect(x, edge - 1, 3, 3);
            if (next && !gapBetween(gaps, time(point.address.timeFs), time(next.address.timeFs))) {
              const end = xFor(next.address.timeFs);
              if (bus) {
                line(x, edge - 6, end, edge - 6, ink, unknown);
                line(x, edge + 6, end, edge + 6, ink, unknown);
                if (next.bits !== point.bits) line(end, edge - 6, end, edge + 6, ink);
                if (point.bits.length <= 16) {
                  const text = unknown ? point.bits : '0x' + BigInt('0b' + point.bits).toString(16).toUpperCase();
                  ctx.font = '10px monospace';
                  if (ctx.measureText(text).width + 6 < end - x) ctx.fillText(text, x + 3, edge - 10);
                }
              } else {
                line(x, edge, end, edge, ink, unknown);
                line(end, edge, end, level(next.bits), ink);
              }
            }
          }
        } else {
          let min = raw[0].displayValue, max = min, previous = null;
          for (const point of raw) {
            if (compareValue(point.displayValue, min) < 0) min = point.displayValue;
            if (compareValue(point.displayValue, max) > 0) max = point.displayValue;
          }
          for (const point of points) {
            const x = xFor(point.address.timeFs), y = height - 6 - projectValue(point.displayValue, min, max, height - 12);
            const at = time(point.address.timeFs), ink = color('numeric');
            if (signal.continuous && previous && !gapBetween(gaps, previous.at, at)) {
              line(previous.x, previous.y, x, y, ink, windowData.retained.size !== windowData.records.length);
            }
            ctx.fillStyle = ink;
            ctx.fillRect(x - 1, y - 1, 3, 3);
            previous = {x, y, at};
          }
          if (preview && signalKey(preview.leftOriginalAddress.key) === id &&
            compareValue(preview.value, min) >= 0 && compareValue(preview.value, max) <= 0) {
            derivedY = height - 6 - projectValue(preview.value, min, max, height - 12);
          }
        }
      }
      if (derivedY !== null) {
        ctx.strokeStyle = color('unknown');
        ctx.setLineDash([2, 2]);
        ctx.beginPath();
        ctx.arc(xFor(preview.timeFs), derivedY, 5, 0, Math.PI * 2);
        ctx.stroke();
      }
      for (const label of ['A', 'B']) {
        const at = anchors[label]?.address;
        if (at && time(at.timeFs) >= from && time(at.timeFs) <= to) {
          const x = xFor(at.timeFs) + 0.5;
          line(x, 0, x, height, color(label.toLowerCase()), label === 'B');
        }
      }
    }

    function setTheme(theme) {
      need(['dark', 'light', 'high-contrast', 'high-contrast-light'].includes(theme), 'Choose a supported host theme.');
      root.dataset.theme = theme;
      repaint();
    }

    function invalidate() {
      if (stale || life.signal.aborted) return;
      failure({code: 'Stale', message: 'The current source or trace registration changed.'});
      show();
    }

    setTheme(options.theme ?? 'dark');
    const ready = load();
    return Object.freeze({ready, inspect, setTheme, invalidate, dispose() {
      if (life.signal.aborted) return;
      life.abort();
      operation?.abort();
      measureTask?.abort();
      previewTask?.abort();
      observer.disconnect();
      if (drawFrame) win.cancelAnimationFrame(drawFrame);
      root.replaceChildren();
      root.classList.remove('mixed-waveform');
      delete root.dataset.theme;
    }});
  }

  return Object.freeze({mount});
});
