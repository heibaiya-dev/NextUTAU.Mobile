using System;
using System.Buffers;
using System.Numerics;
using System.Security.Cryptography;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>两层共用同一载荷。保留原像素色差层，另用低频亮度层抵抗色度抽样和缩小。</summary>
internal static class ScreenMarkCodec
{
    // 旧版 64×64 平铺的相位和极性不可随新层改变。
    internal const int Size = 64;
    internal const int Side = Size / 2;
    internal const int IdentifierBytes = 16;
    internal const int CheckBytes = 8;
    internal const int BitCount = (IdentifierBytes + CheckBytes) * 8;
    internal const int Pilot = -1;

    /// <summary>导频只使用极性；数据位按字节内低位在前排列，置位时保持极性。</summary>
    internal readonly record struct Cell(int Bit, int Polarity);

    private static readonly Cell[] Cells = CreateLayout();
    internal static ReadOnlySpan<Cell> Layout => Cells;

    internal const int Chip = 8;
    internal const int TileSize = Chip * Side;
    internal const int Memory = 6;
    internal const int Steps = BitCount + Memory;
    internal const int Rate = 4;
    internal const int CodedBits = Steps * Rate;
    private static readonly Cell[] LumaCells = CreateLumaLayout();
    internal static ReadOnlySpan<Cell> LumaLayout => LumaCells;

    /// <summary>约束长度 7 的卷积码；每个输入位输出四位，末尾补零使终态确定为零。</summary>
    internal static int Parity(int register)
    {
        static int P(int value) => BitOperations.PopCount((uint)value) & 1;
        return P(register & 0x79) | P(register & 0x5B) << 1 | P(register & 0x75) << 2 | P(register & 0x4F) << 3;
    }

    /// <summary>均匀打散连续符号和 232 个已知导频，让局部裁剪和界面边缘表现为分散的擦除。</summary>
    private static Cell[] CreateLumaLayout()
    {
        Cell[] layout = new Cell[Side * Side];
        uint state = 0x365C2B1D;
        for (int i = 0; i < layout.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            int j = (int)(state % (uint)(i + 1));
            layout[i] = layout[j];
            layout[j] = new(i < CodedBits ? i : Pilot, (state >> 31) == 0 ? -1 : 1);
        }
        return layout;
    }

    /// <summary>将 32 位无分隔符的应用专属标识符编码为可平铺的预乘 BGRA8888 像素。</summary>
    internal static byte[] Encode(string identifier)
    {
        Span<byte> message = stackalloc byte[IdentifierBytes + CheckBytes];
        if (identifier is not { Length: IdentifierBytes * 2 } ||
            Convert.FromHexString(identifier, message[..IdentifierBytes], out _, out _) != OperationStatus.Done)
        {
            throw new FormatException("水印标识符格式无效。");
        }
        TargetHash(message[..IdentifierBytes]).AsSpan(0, CheckBytes).CopyTo(message[IdentifierBytes..]);

        Span<int> symbols = stackalloc int[Steps];
        int register = 0;
        for (int i = 0; i < Steps; i++)
        {
            int bit = i < BitCount ? (message[i / 8] >> (i % 8)) & 1 : 0;
            register = ((register << 1) | bit) & 0x7F;
            symbols[i] = Parity(register);
        }

        // 同一张预乘位图一次绘制。相邻格之间柔化过渡，2×2 微块内保持等亮，不抵消旧层。
        const int contrast = 8;
        Span<byte> luma = stackalloc byte[Side * Side];
        for (int i = 0; i < luma.Length; i++)
        {
            Cell chip = LumaCells[i];
            bool high = chip.Bit == Pilot || (symbols[chip.Bit / Rate] & (1 << (chip.Bit % Rate))) != 0;
            luma[i] = high == (chip.Polarity > 0) ? (byte)contrast : (byte)0;
        }
        byte[] pixels = new byte[TileSize * TileSize * 4];
        for (int y = 0; y < TileSize; y++)
        {
            for (int x = 0; x < TileSize; x++)
            {
                int row = y / Chip * Side, column = x / Chip;
                int nearRow = Neighbor(y) * Side, nearColumn = Neighbor(x);
                int light = (9 * luma[row + column] + 3 * luma[row + nearColumn] +
                    3 * luma[nearRow + column] + luma[nearRow + nearColumn] + 8) / 16;
                Cell cell = Cells[(y % Size / 2) * Side + x % Size / 2];
                bool set = cell.Bit == Pilot || (message[cell.Bit / 8] & (1 << (cell.Bit % 8))) != 0;
                bool magenta = (set == (cell.Polarity > 0)) ^ (((x ^ y) & 1) != 0);
                int offset = (y * TileSize + x) * 4;
                pixels[offset] = pixels[offset + 2] = (byte)(light + (magenta ? 4 : 0));
                pixels[offset + 1] = (byte)(light + (magenta ? 0 : 2));
                pixels[offset + 3] = contrast + 4;
            }
        }
        return pixels;

        static int Neighbor(int pixel)
        {
            int x = pixel % Chip;
            int delta = x < 2 ? -1 : x >= Chip - 2 ? 1 : 0;
            return (pixel / Chip + delta + Side) % Side;
        }
    }

    /// <summary>水印专用目标散列，前 64 位兼作校验；不生成标识符字符串。</summary>
    internal static byte[] TargetHash(ReadOnlySpan<byte> identifier)
    {
        ReadOnlySpan<byte> prefix = "NEXTUTAU/screen-target/v1/"u8;
        Span<byte> input = stackalloc byte[prefix.Length + IdentifierBytes * 2];
        prefix.CopyTo(input);
        if (identifier.Length != IdentifierBytes || !Convert.TryToHexString(identifier, input[prefix.Length..], out _))
        {
            throw new ArgumentException("水印标识符长度无效。");
        }
        return SHA256.HashData(input);
    }

    /// <summary>四份独立交织的副本各占一组对角分区，覆盖横、竖条；每位两正两负，另留 256 个导频。</summary>
    private static Cell[] CreateLayout()
    {
        // 固定算法和种子，不依赖不同运行时的 Random 实现。
        uint state = 0xD87A41C3;
        int Next(int count)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (int)(state % (uint)count);
        }

        ReadOnlySpan<int> balanced = [3, 5, 6, 9, 10, 12];
        Span<int> signs = stackalloc int[BitCount];
        for (int bit = 0; bit < BitCount; bit++)
        {
            signs[bit] = balanced[Next(balanced.Length)];
        }
        Cell[] layout = new Cell[Side * Side];
        // 每行、每列的四个 8×8 分区恰好含有完整消息，避免窄条只留下部分位。
        Span<Cell> block = stackalloc Cell[64];
        for (int region = 0; region < 16; region++)
        {
            int row = region / 4;
            int column = region % 4;
            int group = (row + column) % 4;
            for (int i = 0; i < block.Length; i++)
            {
                int bit = i * 4 + group;
                block[i] = bit < BitCount ? new(bit, (signs[bit] & (1 << row)) != 0 ? 1 : -1)
                    : new(Pilot, (i & 1) == 0 ? 1 : -1);
                int j = Next(i + 1);
                (block[i], block[j]) = (block[j], block[i]);
            }
            for (int i = 0; i < block.Length; i++)
            {
                int y = row * 8 + (i / 8);
                int x = column * 8 + (i % 8);
                layout[y * Side + x] = block[i];
            }
        }
        return layout;
    }
}
