'use strict';

(() => {
  const boot = globalThis.CHDL_MIXED_WAVE_BOOT;
  const native = globalThis.chrome?.webview;
  const bridge = native ?? acquireVsCodeApi();
  const messages = native ?? window;
  const waiting = new Map();
  let sequence = 0, renderer;
  const send = (kind, id, payload) => bridge.postMessage({kind, id, token: boot.token, payload});
  function stop(id) {
    const item = waiting.get(id);
    if (!item) return null;
    waiting.delete(id);
    clearTimeout(item.timer);
    item.signal.removeEventListener('abort', item.abort);
    return item;
  }
  function request(query, signal) {
    if (waiting.size >= 8) return Promise.reject(Object.assign(new Error('Too many pending trace requests.'), {code: 'PendingLimit'}));
    signal.throwIfAborted();
    const id = 'q' + ++sequence;
    return new Promise((resolve, reject) => {
      const abort = () => {
        if (!stop(id)) return;
        send('cancel', id, null);
        reject(signal.reason);
      };
      const timer = setTimeout(() => {
        if (!stop(id)) return;
        send('cancel', id, null);
        reject(Object.assign(new Error('The trace reply exceeded the browser deadline.'), {code: 'QueryTimeout'}));
      }, 8000);
      waiting.set(id, {resolve, reject, abort, signal, timer});
      signal.addEventListener('abort', abort, {once: true});
      send('query', id, query);
    });
  }
  messages.addEventListener('message', event => {
    const message = event.data;
    if (!message || message.token !== boot.token) return;
    if (message.kind === 'theme') renderer.setTheme(message.payload);
    else if (message.kind === 'invalidate') renderer.invalidate();
    else if (message.kind === 'result' || message.kind === 'error') {
      const item = stop(message.id);
      if (message.kind === 'result') item?.resolve(message.payload);
      else item?.reject(Object.assign(new Error(message.payload.message), {code: message.payload.code}));
    }
  });
  window.addEventListener('pagehide', () => renderer.dispose(), {once: true});
  renderer = ChdlMixedWaveform.mount(document.getElementById('mixed-waveform'), {
    view: boot.view, theme: boot.theme, request, onObserved(state) { send('observed', 'state', state); }
  });
})();
