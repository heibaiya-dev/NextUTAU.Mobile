#ifndef NEXTUTAU_TOOL_H
#define NEXTUTAU_TOOL_H

/* NEXTUTAU 原生工具接口 v1。只需实现所提供的角色，导出名区分大小写。
 * Android 使用与进程同架构的 NDK 共享库；Linux 使用同架构 ELF；Windows
 * 可使用本机 PE 动态库或由 WSL 调用的 Linux ELF。不同平台应使用相同文件名。
 * 入口为同步 C 调用；成功返回 0，失败返回非零。禁止 exit、跨边界抛异常、
 * 在返回后保留指针或后台线程。每次调用可以重新加载库，不依赖全局状态。
 * argv[0] 是引擎绝对路径，argv[argc] == NULL；字符串为 UTF-8，数值用小数点。
 * 输出非空的 44100 Hz 单声道 WAV（推荐 PCM16）。应在返回前关闭所有文件。
 * 兼容同签名的 utau_<角色>_main、<角色>_main 和 main，按该顺序回退。
 */
#ifdef _WIN32
#define NEXTUTAU_API __declspec(dllexport) int __cdecl
#else
#define NEXTUTAU_API __attribute__((visibility("default"))) int
#endif
#ifdef __cplusplus
extern "C" {
#endif

/* argc=3: 输入 JSON 路径、输出 WAV 路径。返回含前置音的整句干声，宿主应用力度。
 * JSON: version=1, sampleRate=44100, positionMs, leadingMs, durationMs,
 * pitches[] (音分，MIDI 60 为 6000), pitchMs[] (对应工程绝对毫秒), phones[]。
 * 每个 phone: file (音源绝对路径), phoneme, tone, positionMs, durationMs,
 * preutterMs, overlapMs, durCorrectionMs, adjustedTempo, velocity, volume,
 * modulation, direct, offset, consonant, cutoff, preutter, flags, envelope[][]。
 * velocity/volume/modulation 为倍率；envelope 为 [相对毫秒, 百分比] 的点列。 */
NEXTUTAU_API nextutau_renderer_main(int argc, char **argv);

/* argc=14: 输入 WAV、输出 WAV、音名、速度、flags（可为空）、offset、
 * 所需长度、consonant、cutoff、音量、调制、!BPM、UTAU 12 位音高串。 */
NEXTUTAU_API nextutau_resampler_main(int argc, char **argv);

/* argc=16: 输出 WAV、输入 WAV、STP、时长、p1、p2、p3、v1、v2、v3、v4、
 * overlap、p4、p5、v5。按音素顺序向同一文件追加；也可写 .whd 和 .dat。
 * 时长为 ticks@BPM±修正毫秒；直通音素传入原音、offset 和十进制毫秒。 */
NEXTUTAU_API nextutau_wavtool_main(int argc, char **argv);

#ifdef __cplusplus
}
#endif
#endif
