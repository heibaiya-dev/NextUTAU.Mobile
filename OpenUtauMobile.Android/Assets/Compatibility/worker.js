// 仅支持 @ai-ecoverse/wasm-boxedwine 26.1.0-2 的单线程 host-exec 接口。
// WebView 仅映射三个已校验的本地资源。一个 Worker 的生命周期只绑定一个重采样器。
(() => {
    'use strict';

    const home = '/home/username';
    const directory = `${home}/.wine/drive_c/nextutau`;
    const wine = '/opt/wine/bin/wine';
    const environment = [
        `HOME=${home}`, 'USER=username', 'LOGNAME=username', 'DISPLAY=:0',
        'PATH=/bin:/usr/bin:/usr/local/bin:/opt/wine/bin', 'LANG=en_US.UTF-8', 'LC_ALL=en_US.UTF-8',
        'WINELOADERNOEXEC=1', 'WINEDLLOVERRIDES=winemenubuilder.exe=d', 'WINEDEBUG=-all'
    ];
    const upgrade = '当前 WebView 不支持此转译器，请将 Android System WebView 更新至 137 或更高版本。';
    const encoder = new TextEncoder();
    let runtime, running, program;
    let nextId = 1;
    let busy = true;
    let stopped = false;

    // 除启动加载的本地资源外，不向来宾程序提供网络、宿主目录或任意命令接口。
    function fatal(message) {
        if (stopped) return;
        stopped = true;
        self.postMessage({ type: 'error', message });
        self.close();
    }

    function describe(error) {
        const text = error?.message || String(error);
        return /CompileError|WebAssembly|wasm validation/i.test(text) ? upgrade : text.slice(0, 240);
    }

    self.onerror = (message, source, line, column, error) => fatal(describe(error || message));
    self.onunhandledrejection = event => fatal(describe(event.reason));

    // 无窗口构建的 SDL 初始化仍会探测少数浏览器接口。MessageChannel 避免定时器节流。
    function prepareWorker() {
        const tasks = [];
        const channel = new MessageChannel();
        channel.port1.onmessage = () => tasks.shift()();
        self.setImmediate = callback => {
            tasks.push(callback);
            channel.port2.postMessage(null);
        };
        self.window = self;
        self.screen = { width: 640, height: 480 };
        self.document = { addEventListener() {}, removeEventListener() {}, getElementById() { return null; } };
        self.AudioContext = class {
            sampleRate = 44100;
            destination = {};
            createScriptProcessor() { return { connect() {}, disconnect() {} }; }
        };
    }

    async function local(path) {
        const response = await fetch(path, { mode: 'same-origin', credentials: 'omit', redirect: 'error', cache: 'no-store' });
        if (!response.ok) throw new Error(`无法读取本机转译器资源 ${path}，请重新安装兼容层。`);
        return response;
    }

    async function boot() {
        self.postMessage({ type: 'status', message: '正在检查 Windows 转译器…' });
        const wasm = await (await local('/boxedwine.wasm')).arrayBuffer();
        if (!self.WebAssembly || !WebAssembly.validate(wasm)) throw new Error(upgrade);
        const disk = await (await local('/wine.zip')).blob();
        prepareWorker();
        self.postMessage({ type: 'status', message: '正在启动 Wine，首次加载需要一些时间…' });
        await new Promise(resolve => {
            runtime = self.Module = {
                wasmBinary: new Uint8Array(wasm),
                arguments: ['-root', '/root', '-zip', '/zips/wine.zip', '-novideo', '-nosound',
                    '/opt/wine/bin/wineserver', '-p', '-f'],
                boxedwineNetworking: { enabled: false },
                preRun: [() => {
                    const fs = runtime.FS;
                    fs.mkdir('/root');
                    fs.mkdir('/zips');
                    fs.mount(runtime.WORKERFS, { blobs: [{ name: 'wine.zip', data: disk }] }, '/zips');
                }],
                boxedwineHost: {
                    exit(id, code, signal) {
                        if (running?.id !== id) return;
                        const { finish } = running;
                        running = null;
                        finish({ code, signal });
                    }
                },
                print() {},
                printErr() {},
                onAbort: reason => fatal(`转译器已中止。${describe(reason)}`),
                // 在 Emscripten 运行 main、启动常驻 wineserver 之后再启动第一个 Wine 进程。
                onRuntimeInitialized: () => setTimeout(resolve, 0)
            };
            importScripts('/boxedwine.js');
        });
        const { code, signal } = await execute(home, ['cmd', '/c', 'exit 0']);
        if (code || signal) throw new Error(`Wine 启动失败，退出码 ${code}，信号 ${signal}。`);
        busy = false;
        self.postMessage({ type: 'ready' });
    }

    // 字符串用 UTF-8 和 NUL 分隔，保留空 flags 参数。原生接口在调用期间复制所有数据。
    function withBytes(bytes, use) {
        const ptr = runtime._malloc(Math.max(1, bytes.length));
        if (!ptr) throw new Error('兼容层可用内存不足。');
        try {
            runtime.HEAPU8.set(bytes, ptr);
            return use(ptr);
        } finally {
            runtime.HEAPU8.fill(0, ptr, ptr + bytes.length);
            runtime._free(ptr);
        }
    }

    const strings = values => encoder.encode(values.join('\0') + '\0');

    function write(name, bytes) {
        const result = withBytes(strings([`${directory}/${name}`]), path =>
            withBytes(bytes, data => runtime._boxedwine_host_write(path, data, bytes.length)));
        if (result !== 0) throw new Error(`写入虚拟磁盘失败，错误码 ${result}。`);
    }

    function execute(cwd, args) {
        const id = nextId++;
        const argv = [wine, ...args];
        return new Promise(finish => {
            const pid = withBytes(strings([cwd]), dir => withBytes(strings(argv), command =>
                withBytes(strings(environment), env => runtime._boxedwine_host_spawn(
                    id, dir, command, argv.length, env, environment.length))));
            if (pid < 0) throw new Error(`无法启动 Windows 进程，错误码 ${pid}。`);
            running = { id, finish };
            runtime._boxedwine_host_end_input(id);
        });
    }

    function install(name, files) {
        if (program) {
            if (program !== name || files.length) throw new Error('切换重采样器时需要重新启动兼容层。');
            return;
        }
        const names = new Set(['input.wav', 'out.wav']);
        for (const file of files) {
            if (!file.name || /[<>:"/\\|?*\x00-\x1F]|[. ]$/.test(file.name) || names.has(file.name.toLowerCase()) ||
                !(file.bytes instanceof ArrayBuffer)) throw new Error('重采样器文件名无效或重复。');
            names.add(file.name.toLowerCase());
        }
        const exe = files.find(file => file.name === name);
        if (!exe || !/\.exe$/i.test(name)) throw new Error('未找到所选 Windows 重采样器。');
        const view = new DataView(exe.bytes);
        const pe = view.byteLength >= 64 && view.getUint16(0, true) === 0x5a4d ? view.getUint32(60, true) : 0;
        if (!pe || pe + 26 > view.byteLength || view.getUint32(pe, true) !== 0x4550 ||
            view.getUint16(pe + 4, true) !== 0x14c || view.getUint16(pe + 24, true) !== 0x10b) {
            throw new Error('此兼容层只支持 32 位 x86 Windows 程序。');
        }
        // 部分写入后虚拟目录可能已有 DLL，禁止再将此实例交给其他程序。
        try {
            for (const file of files) write(file.name, new Uint8Array(file.bytes));
            program = name;
        } catch (error) {
            fatal(describe(error));
            throw error;
        }
    }

    async function render({ program: name, files, input, args }) {
        if (!(input instanceof ArrayBuffer) || !input.byteLength || !Array.isArray(args) ||
            !args.every(x => Number.isFinite(x) || (typeof x === 'string' && !x.includes('\0')))) {
            throw new Error('重采样音频或参数无效。');
        }
        install(name, files ?? []);
        const source = new Uint8Array(input);
        const empty = new Uint8Array();
        try {
            write('input.wav', source);
            write('out.wav', empty);
            const { code, signal } = await execute(directory, [`${directory}/${program}`, 'input.wav', 'out.wav', ...args]);
            if (code || signal) throw new Error(`Windows 重采样失败，退出码 ${code}，信号 ${signal}。`);
            const path = `/root${directory}/out.wav`;
            const size = runtime.FS.stat(path).size;
            if (size < 44 || size > 64 * 1024 * 1024) throw new Error('重采样器未生成有效大小的 WAV 音频。');
            const result = runtime.FS.readFile(path);
            const header = new DataView(result.buffer, result.byteOffset, result.byteLength);
            if (header.getUint32(0) !== 0x52494646 || header.getUint32(8) !== 0x57415645) throw new Error('输出不是 WAV 音频。');
            return result.buffer;
        } finally {
            // 读出的结果是独立副本。截断来宾文件，避免后续失败时返回上一次的音频。
            source.fill(0);
            write('input.wav', empty);
            write('out.wav', empty);
        }
    }

    self.onmessage = async ({ data }) => {
        if (data?.type !== 'render' || stopped) return;
        if (busy) {
            self.postMessage({ type: 'error', message: '请等待兼容层准备完毕或当前重采样完成。' });
            return;
        }
        busy = true;
        try {
            const output = await render(data);
            self.postMessage({ type: 'result', output }, [output]);
        } catch (error) {
            if (!stopped) self.postMessage({ type: 'error', message: describe(error) });
        } finally {
            busy = false;
        }
    };
    boot().catch(error => fatal(describe(error)));
})();
