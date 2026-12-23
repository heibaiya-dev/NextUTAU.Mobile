// 内置 V8 的离线 Worker 环境。只接收宿主传入的已校验资源和当前重采样任务。
'use strict';
globalThis.self = globalThis;
globalThis.WorkerGlobalScope = true;
globalThis.location = { href: 'https://nextutau.invalid/worker.js', search: '' };
globalThis.performance = { now: () => Date.now() };
globalThis.entropyOffset = 0;
globalThis.crypto = {
    getRandomValues(array) {
        const n = array.byteLength;
        if (entropyOffset + n > entropy.byteLength) throw new Error('当前任务的随机数据不足。');
        new Uint8Array(array.buffer, array.byteOffset, n).set(new Uint8Array(entropy, entropyOffset, n));
        entropyOffset += n;
        return array;
    }
};
globalThis.console = { log() {}, error() {}, warn() {}, assert() {} };
globalThis.TextEncoder = class {
    encode(text) {
        const encoded = unescape(encodeURIComponent(text));
        return Uint8Array.from(encoded, ch => ch.charCodeAt(0));
    }
};
globalThis.FileReaderSync = class {
    readAsArrayBuffer(slice) { return slice; }
};
const timers = new Map();
let serial = 0;
globalThis.setTimeout = (fn, delay, ...args) => {
    timers.set(++serial, { fn, args, due: Date.now() + (delay || 0) });
    return serial;
};
globalThis.clearTimeout = id => timers.delete(id);
globalThis.setInterval = (fn, delay) => {
    const id = ++serial;
    const run = () => {
        timers.set(id, { fn: run, args: [], due: Date.now() + delay });
        fn();
    };
    timers.set(id, { fn: run, args: [], due: Date.now() + delay });
    return id;
};
globalThis.clearInterval = clearTimeout;
globalThis.MessageChannel = class {
    port1 = {};
    port2 = { postMessage: data => setTimeout(() => this.port1.onmessage({data}), 0) };
};
// 每轮只运行有限的回调，使宿主可及时检查取消和超时。
globalThis.pump = () => {
    for (let round = 0; round < 32 && state === 'busy'; ++round) {
        let fired = false;
        for (const [id, task] of timers) {
            if (task.due > Date.now()) continue;
            timers.delete(id);
            task.fn(...task.args);
            fired = true;
            break;
        }
        if (!fired) break;
    }
    return state;
};
globalThis.state = 'busy';
globalThis.postMessage = message => {
    if (message.type === 'unsupported') state = 'error:内置内核无法加载转译器。';
    if (message.type === 'error') state = 'error:' + message.message;
    if (message.type === 'ready') state = 'ready';
    if (message.type === 'result') {
        globalThis.audioResult = message.output;
        state = 'done';
    }
};
globalThis.close = () => {};
globalThis.fetch = async path => {
    if (path === '/boxedwine.wasm') return { ok: true, arrayBuffer: () => wasmData };
    if (path === '/wine.zip') return { ok: true, blob: () => ({
        size: diskData.byteLength, slice(a, b) {
            const bytes = diskData.slice(a, b);
            bytes.size = bytes.byteLength;
            return bytes;
        }
    }) };
    throw new Error('内置内核仅可读取当前任务的资源。');
};
globalThis.importScripts = name => {
    if (name !== '/boxedwine.js') throw new Error('未知脚本。');
    (0, eval)(engineSource);
    globalThis.engineSource = null;
};
globalThis.submitJob = (name, args, files, input) => {
    state = 'busy';
    self.onmessage({ data: { type: 'render', program: name, args, files, input } });
};
