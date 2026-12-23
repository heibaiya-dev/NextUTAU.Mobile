// 单个 WebView 只服务一个已确认的程序。宿主按编号提供短期二进制流，不暴露本地文件 URL。
(() => {
    'use strict';
    let state = 'starting', output = null;
    const fail = message => { state = 'error:' + String(message || 'WebView 启动失败').slice(0, 320); };
    window.readState = () => state;
    window.onerror = fail;
    window.onunhandledrejection = e => fail(e.reason);
    const worker = new Worker('/worker.js');
    worker.onerror = e => fail(e.message);
    worker.onmessageerror = () => fail('无法接收转译器返回的音频。');
    worker.onmessage = ({data}) => {
        if (data.type === 'ready') state = 'ready';
        if (data.type === 'unsupported') state = 'unsupported';
        if (data.type === 'error') fail(data.message);
        if (data.type === 'result') {
            output = new Uint8Array(data.output);
            state = 'wav:' + output.byteLength;
        }
    };
    async function load(id) {
        const response = await fetch('/job/' + id, {cache: 'no-store', credentials: 'omit', redirect: 'error'});
        if (!response.ok) throw new Error('无法读取本次重采样数据。');
        return response.arrayBuffer();
    }
    window.submit = (program, names, args) => {
        if (state !== 'ready') return false;
        state = 'busy';
        (async () => {
            const input = await load(0), files = [];
            for (const [i, name] of names.entries()) files.push({name, bytes: await load(i + 1)});
            worker.postMessage({type: 'render', program, files, input, args}, [input, ...files.map(f => f.bytes)]);
        })().catch(e => fail(e.message));
        return true;
    };
    // 分块返回，避免单个 WebView 回调越过 Android IPC 上限。最后一块释放缓冲。
    window.readChunk = offset => {
        const end = Math.min(output.length, offset + 49152);
        let text = '';
        for (let i = offset; i < end; i += 8192)
            text += String.fromCharCode(...output.subarray(i, Math.min(end, i + 8192)));
        if (end === output.length) { output = null; state = 'ready'; }
        return btoa(text);
    };
})();
