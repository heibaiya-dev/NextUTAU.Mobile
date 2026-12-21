using System;
using System.IO;
using System.Runtime.InteropServices;
using K4os.Hash.xxHash;

namespace OpenUtau.Core.Render {
    /// <summary>按原有 BinaryWriter 字节顺序增量计算渲染缓存键，不保留完整乐句或张量的副本。</summary>
    internal sealed class RenderHashStream : Stream {
        private readonly XXH64 hash = new();
        public ulong Digest() => hash.Digest();
        public override void Write(ReadOnlySpan<byte> buffer) {
            if (!buffer.IsEmpty) hash.Update(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));
        public override void WriteByte(byte value) => Write(new ReadOnlySpan<byte>(in value));

        /// <summary>常用平台直接读取数组字节。大端平台仍按 BinaryWriter 小端格式逐项写入。</summary>
        internal static void WriteCurve(BinaryWriter writer, float[] values) {
            if (BitConverter.IsLittleEndian) writer.Write(MemoryMarshal.AsBytes(values.AsSpan()));
            else foreach (float value in values) writer.Write(value);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
