package org.nextutau.compat;

import com.caoccao.javet.enums.JSRuntimeType;
import com.caoccao.javet.interop.V8Host;
import com.caoccao.javet.interop.V8Runtime;
import com.caoccao.javet.interop.loader.IJavetLibLoadingListener;
import com.caoccao.javet.interop.loader.JavetLibLoader;
import com.caoccao.javet.values.reference.V8ValueArrayBuffer;
import java.io.File;
import java.io.FileInputStream;
import java.nio.ByteBuffer;
import java.nio.channels.FileChannel;
import java.security.SecureRandom;

/** 本地 Worker 只接收预先校验的代码、模型和工作数据，脚本环境不暴露 Java 调用接口。 */
public final class EmbeddedWorker {
    private V8Runtime runtime;

    public EmbeddedWorker(String directory) throws Exception {
        JavetLibLoader.setLibLoadingListener(new IJavetLibLoadingListener() {
            public File getLibPath(JSRuntimeType kind) { return new File(directory); }
            public boolean isDeploy(JSRuntimeType kind) { return false; }
        });
        V8Host host = V8Host.getV8Instance();
        if (!host.isLibraryLoaded() && !host.loadLibrary()) throw host.getLastException();
        runtime = host.createV8Runtime();
    }

    private void execute(String source) throws Exception {
        runtime.getExecutor(source).executeVoid();
    }

    private void put(String key, byte[] bytes) throws Exception {
        try (V8ValueArrayBuffer buffer = runtime.createV8ValueArrayBuffer(bytes.length)) {
            if (bytes.length > 0) buffer.fromBytes(bytes);
            runtime.getGlobalObject().set(key, buffer);
        }
    }

    /** 将 Wine 文件系统只读映射到工作线程，避免在托管堆、Java 堆和 V8 间复制整张虚拟盘。 */
    public void boot(String shim, String worker, String glue, byte[] wasm, String disk) throws Exception {
        try (FileInputStream stream = new FileInputStream(disk)) {
            FileChannel channel = stream.getChannel();
            ByteBuffer mapped = channel.map(FileChannel.MapMode.READ_ONLY, 0, channel.size());
            try (V8ValueArrayBuffer buffer = runtime.createV8ValueArrayBuffer(mapped)) {
                runtime.getGlobalObject().set("diskData", buffer);
                diskMapping = mapped;
            }
        }
        runtime.getGlobalObject().set("engineSource", glue);
        put("wasmData", wasm);
        refillEntropy();
        execute(shim);
        execute(worker);
    }

    private ByteBuffer diskMapping;
    private final SecureRandom random = new SecureRandom();

    private void refillEntropy() throws Exception {
        byte[] bytes = new byte[65536];
        random.nextBytes(bytes);
        put("entropy", bytes);
        runtime.getGlobalObject().set("entropyOffset", 0);
    }

    /** 每次调用后归还控制权，由宿主在轮次之间处理超时和取消。 */
    public String poll() throws Exception {
        if (runtime.getExecutor("entropyOffset").executeInteger() > 32768) refillEntropy();
        return runtime.getExecutor("pump()").executeString();
    }

    public void addFile(String name, byte[] data) throws Exception {
        runtime.getGlobalObject().set("entryName", name);
        put("entryData", data);
        execute("(globalThis.jobFiles ??= []).push({name:entryName,bytes:entryData}); entryData=null;");
    }

    public void submit(String name, String arguments, byte[] input) throws Exception {
        runtime.getGlobalObject().set("programName", name);
        runtime.getGlobalObject().set("parameters", arguments);
        put("inputAudio", input);
        execute("submitJob(programName,JSON.parse(parameters),globalThis.jobFiles || [],inputAudio);globalThis.jobFiles=[];inputAudio=null;");
    }

    public byte[] takeResult() throws Exception {
        try (V8ValueArrayBuffer data = runtime.getExecutor("audioResult").execute()) {
            if (data.getByteLength() > 67108864) throw new IllegalStateException("WAV too large");
            byte[] output = data.toBytes();
            execute("audioResult=null;");
            return output;
        }
    }

    public void shutdown() throws Exception {
        if (runtime != null) {
            runtime.close();
            runtime = null;
            diskMapping = null;
        }
    }
}
