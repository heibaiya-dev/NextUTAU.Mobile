// NextUTAU Mobile 小型 UTAU 重采样器示例，按仓库的 Apache-2.0 许可分发。
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#define RATE 44100
#define ONE 16384
#define MAX_BYTES (RATE * 2 * 30 + 4096)
static BYTE wav[MAX_BYTES];
static short block[2048];
static WCHAR command[32768];
static WCHAR *args[14];
static BYTE header[44] = {
    'R','I','F','F',0,0,0,0,'W','A','V','E','f','m','t',' ',16,0,0,0,
    1,0,1,0,0x44,0xac,0,0,0x88,0x58,1,0,2,0,16,0,'d','a','t','a',0,0,0,0
};

// UTAU 的路径和标志可带引号，必须保留空的标志参数。
static int parse_args(void) {
    const WCHAR *p = GetCommandLineW();
    WCHAR *dest = command;
    int n = 0;
    while (*p && n < 14) {
        int quoted = 0;
        while (*p == ' ' || *p == '\t') ++p;
        if (!*p) break;
        args[n++] = dest;
        while (*p && (quoted || (*p != ' ' && *p != '\t'))) {
            if (*p == '"') quoted = !quoted;
            else *dest++ = *p;
            ++p;
        }
        *dest++ = 0;
    }
    return n;
}

// 毫秒和百分比取最近整数，大数限定在本示例支持的范围内。
static int number(const WCHAR *p) {
    int sign = *p == '-' ? -1 : 1, v = 0;
    if (*p == '-' || *p == '+') ++p;
    while (*p >= '0' && *p <= '9' && v < 30000) v = v * 10 + (*p++ - '0');
    if (*p == '.' && p[1] >= '5' && p[1] <= '9') ++v;
    return sign * min(v, 30000);
}

static int frames(int ms) { return ms * 441 / 10; }
static DWORD u32(const BYTE *p) {
    return p[0] | (p[1] << 8) | (p[2] << 16) | ((DWORD)p[3] << 24);
}
static void put32(BYTE *p, DWORD v) {
    for (int i = 0; i < 4; ++i) { p[i] = (BYTE)v; v >>= 8; }
}

// 读取单声道 PCM16，允许存在 LIST、JUNK 等附加块。
static int load(const WCHAR *name, const short **pcm) {
    HANDLE file = CreateFileW(name, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    DWORD size = 0;
    if (file == INVALID_HANDLE_VALUE) return 0;
    BOOL ok = ReadFile(file, wav, sizeof(wav), &size, NULL);
    CloseHandle(file);
    if (!ok || size < 44 || u32(wav) != 0x46464952 || u32(wav+8) != 0x45564157) return 0;
    int valid = 0;
    for (DWORD pos = 12; pos + 8 <= size; ) {
        DWORD tag = u32(wav + pos), len = u32(wav + pos + 4);
        pos += 8;
        if (len > size - pos) return 0;
        const BYTE *data = wav + pos;
        if (tag == 0x20746d66 && len >= 16)
            valid = u32(data) == 0x00010001 && u32(data+4) == RATE && u32(data+12) == 0x00100002;
        if (tag == 0x61746164 && valid) {
            *pcm = (const short *)data;
            return (int)(len / 2);
        }
        pos += len + (len & 1);
    }
    return 0;
}

// 在持续元音中寻找第一个低误差的周期；无稳定基频时按 C4 处理。
static int period(const short *x, int count) {
    if (count < 2048) return 169;
    x += (count - 2048) / 2;
    int level = 0, best = 169, error = 0x7fffffff;
    for (int i = 0; i < 1400; i += 4) level += x[i] < 0 ? -x[i] : x[i];
    for (int lag = 55; lag <= 630; ++lag) {
        int sum = 0;
        for (int i = 0; i < 1400; i += 4) {
            int d = x[i] - x[i + lag];
            sum += d < 0 ? -d : d;
        }
        if (sum < error) { error = sum; best = lag; }
        else if (error < level / 10) break;
    }
    return error < level / 2 ? best : 169;
}

// 以 Q14 定点数表示每个输出采样点消耗的输入采样点数。
static int pitch_step(const WCHAR *p, int cycle) {
    static const int tones[] = {9,11,0,2,4,5,7};
    static const int hz16[] = {4186,4435,4699,4978,5274,5588,5920,6272,6645,7040,7459,7902};
    if (*p < 'A' || *p > 'G') return 0;
    int tone = tones[*p++ - 'A'];
    if (*p == '#') { ++tone; ++p; }
    else if (*p == 'b') { --tone; ++p; }
    if (*p < '0' || *p > '8') return 0;
    int midi = (*p - '0' + 1) * 12 + tone;
    int f = hz16[midi % 12];
    int step = (cycle * f / 4) * 64 / 689;
    int oct = midi / 12 - 5;
    return oct >= 0 ? step << oct : step >> -oct;
}

static BOOL write_all(HANDLE file, const void *data, DWORD size) {
    DWORD n;
    return WriteFile(file, data, size, &n, NULL) && n == size;
}

static int run(void) {
    int argc = parse_args();
    if (argc < 10 || !*args[7]) return 1;
    const short *pcm;
    int size = load(args[1], &pcm);
    if (!size) return 2;
    int start = frames(number(args[6])), length = frames(number(args[7]));
    int fixed = frames(number(args[8])), cutoff = frames(number(args[9]));
    int end = cutoff < 0 ? start - cutoff : size - cutoff;
    if (start < 0 || end > size || end - start < 4 || length <= 0) return 3;
    int velocity = number(args[4]), volume = argc > 10 ? number(args[10]) : 100;
    velocity = max(0, min(200, velocity));
    volume = max(0, min(200, volume));
    int cycle = period(pcm + start, end - start);
    int step = pitch_step(args[3], cycle);
    if (!step) return 4;
    // 固定区按速度伸缩，尾部选取整数个周期回环，并在接缝交叉淡化。
    int attack = start + min(max(fixed, 0), (end - start) / 2);
    int loop = max(1, (end - attack) / 2 / cycle) * cycle;
    loop = min(loop, (end - start) / 2);
    int blend = min(cycle, loop / 2);
    put32(header+4, 36 + length * 2);
    put32(header+40, length * 2);
    HANDLE file = CreateFileW(args[2], GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) return 5;
    BOOL ok = write_all(file, header, sizeof(header));
    int pos = start, frac = 0, used = 0;
    for (int i = 0; ok && i < length; ++i) {
        while (pos >= end - 1) pos -= loop;
        int v = pcm[pos] + (pcm[pos+1] - pcm[pos]) * frac / ONE;
        int fade = pos - (end - 1 - blend);
        if (fade > 0) {
            int j = pos - loop;
            int alt = pcm[j] + (pcm[j+1] - pcm[j]) * frac / ONE;
            v += (alt - v) * fade / blend;
        }
        v = v * volume / 100;
        int edge = min(i, length - 1 - i);
        if (edge < 88) v = v * edge / 88;
        block[used++] = (short)max(-32768, min(32767, v));
        if (used == 2048 || i + 1 == length) {
            ok = write_all(file, block, used * 2);
            used = 0;
        }
        frac += pos < attack ? step * (100 + velocity) / 200 : step;
        pos += frac / ONE;
        frac %= ONE;
    }
    CloseHandle(file);
    return ok ? 0 : 6;
}

void start(void) { ExitProcess(run()); }
