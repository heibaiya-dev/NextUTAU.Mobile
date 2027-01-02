using System;
using System.Numerics;
using System.Security.Cryptography;

namespace NextUTAU.Watermarks;

/// <summary>音频水印 v1。两端和离线读取器使用同一载荷布局和固定的交织序列。</summary>
internal static class AudioMarkFormat
{
    internal const int ChipRate = 12000;
    internal const int Period = 8192;
    internal const int CodeBytes = 16;
    internal const int LinkBytes = 4;
    internal const int CheckBytes = 6;
    internal const int MessageBytes = CodeBytes + LinkBytes + CheckBytes;
    internal const int Memory = 6;
    internal const int Steps = MessageBytes * 8 + Memory;
    internal const int Rate = 4;
    internal const int CodedBits = Steps * Rate;

    internal readonly record struct Chip(int Bit, int Sign);
    internal static readonly Chip[] Layout = Interleave();

    // 每 1024 码片包含一次交织后的完整码字，剩余位置用作盲同步导频。
    private static Chip[] Interleave()
    {
        Chip[] result = new Chip[Period];
        uint state = 0x193DAF87;
        for (int i = 0; i < Period; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            int bit = i % 1024;
            int j = i - bit + (int)(state % (uint)(bit + 1));
            result[i] = result[j];
            result[j] = new Chip(bit < CodedBits ? bit : -1, (state >> 31) == 0 ? 1 : -1);
        }
        return result;
    }

    /// <summary>约束长度 7 的卷积码，字节内低位在前，末尾补六个零。</summary>
    internal static int Parity(int register)
    {
        static int P(int value) => BitOperations.PopCount((uint)value) & 1;
        return P(register & 0x79) | P(register & 0x5B) << 1 | P(register & 0x75) << 2 | P(register & 0x4F) << 3;
    }

    /// <summary>只用于检测误码，不证明来源。截短的截图摘要仅便于人工比对。</summary>
    internal static void Checksum(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        ReadOnlySpan<byte> prefix = "NEXTUTAU/audio-mark/v1/"u8;
        Span<byte> input = stackalloc byte[prefix.Length + CodeBytes + LinkBytes];
        prefix.CopyTo(input);
        payload.CopyTo(input[prefix.Length..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        hash[..CheckBytes].CopyTo(destination);
    }

    internal static float[] Encode(string code, string? screenTarget)
    {
        byte[] bytes = Convert.FromHexString(code.Replace("-", ""));
        if (bytes.Length != CodeBytes) throw new FormatException("应用设备码长度无效。");
        Span<byte> message = stackalloc byte[MessageBytes];
        bytes.CopyTo(message);
        var link = message.Slice(CodeBytes, LinkBytes);
        link.Clear();
        if (screenTarget != null) Convert.FromHexString(screenTarget[..(LinkBytes * 2)]).CopyTo(link);
        Checksum(message[..^CheckBytes], message[^CheckBytes..]);

        Span<int> symbols = stackalloc int[Steps];
        int register = 0;
        for (int i = 0; i < Steps; i++)
        {
            int bit = i < MessageBytes * 8 ? (message[i / 8] >> (i % 8)) & 1 : 0;
            register = ((register << 1) | bit) & 127;
            symbols[i] = Parity(register);
        }
        Span<float> chips = stackalloc float[Period];
        for (int i = 0; i < Period; i++)
        {
            var (bit, sign) = Layout[i];
            // 短拼接片段上优先恢复导频相位。
            chips[i] = bit < 0 ? 1.4f * sign
                : (symbols[bit / Rate] & (1 << (bit % Rate))) != 0 ? sign : -sign;
        }
        // 适当减弱低频，与人声基频错开；重复首点供流式插值。
        float[] wave = new float[Period + 1];
        for (int i = 0; i < Period; i++)
        {
            wave[i] = chips[i] - 0.25f * (chips[(i - 1) & (Period - 1)] + chips[(i + 1) & (Period - 1)]);
        }
        wave[Period] = wave[0];
        return wave;
    }
}
