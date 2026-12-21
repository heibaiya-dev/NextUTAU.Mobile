using System;
using System.IO;
using System.Text;
using UtfUnknown;

namespace OpenUtau.Classic
{
    /// <summary>文件内容、压缩包文件名和单个 OTO 的声明各自独立。已有声库只读探测，不改写用户文件。</summary>
    internal static class VoicebankEncoding
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        static VoicebankEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        internal static Encoding? Named(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            try { return Encoding.GetEncoding(name.Trim()); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException) { return null; }
        }

        /// <summary>优先检查 BOM 和 UTF-8 字节有效性，短文本再结合原声明和常用东亚编码判断。</summary>
        internal static Encoding? Detect(byte[] sample, Encoding? fallback = null)
        {
            ReadOnlySpan<byte> data = sample;
            if (!data.ContainsAnyExceptInRange((byte)0, (byte)127)) return null;
            if (data.StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8;
            if (data.StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode;
            if (data.StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode;
            try
            {
                StrictUtf8.GetCharCount(sample);
                return Encoding.UTF8;
            }
            catch (DecoderFallbackException) { }

            var guess = CharsetDetector.DetectFromBytes(sample).Detected;
            int preferred = guess?.Encoding?.CodePage switch
            {
                54936 => 936,
                51949 => 949,
                932 or 936 or 950 or 949 when guess.Confidence >= 0.6f => guess.Encoding.CodePage,
                _ => 0,
            };
            // 西文、Big5 和韩文的有效明确声明优先于日中短文本的启发式判断。
            if (fallback != null && fallback.CodePage is not (932 or 936 or 65001) &&
                TryDecode(fallback.CodePage, sample, out _)) return fallback;
            if (preferred != 0 && TryDecode(preferred, sample, out _)) return Encoding.GetEncoding(preferred);
            bool sjis = TryDecode(932, sample, out string japanese);
            bool gbk = TryDecode(936, sample, out string chinese);
            if (sjis && gbk)
            {
                int kana = 0, halfWidth = 0, han = 0, privateUse = 0;
                foreach (char ch in japanese)
                {
                    if (ch is >= '\u3041' and <= '\u30fa') kana++;
                    if (ch is >= '\uff61' and <= '\uff9f') halfWidth++;
                    if (ch is >= '\ue000' and <= '\uf8ff') privateUse++;
                }
                foreach (char ch in chinese) if (ch is >= '\u4e00' and <= '\u9fff') han++;
                if (kana > 0 && halfWidth == 0 && privateUse == 0) return Encoding.GetEncoding(932);
                if (han > 0 && (privateUse > 0 || halfWidth >= 2 && halfWidth > kana))
                    return Encoding.GetEncoding(936);
                if (fallback?.CodePage is 932 or 936) return fallback;
            }
            if (sjis) return Encoding.GetEncoding(932);
            if (gbk) return Encoding.GetEncoding(936);
            return fallback ?? Encoding.GetEncoding(932);
        }

        private static bool TryDecode(int page, byte[] bytes, out string text)
        {
            try
            {
                text = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback).GetString(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                text = "";
                return false;
            }
        }

        /// <summary>检测只读文件前缀，完整保留原流位置，不在多字节字符中间截断样本。</summary>
        internal static Encoding Probe(FileStream input, Encoding fallback, bool utf8Only = false)
        {
            long start = input.Position;
            try
            {
                int size = (int)Math.Min(input.Length - start, 16384);
                if (size <= 0) return fallback;
                byte[] prefix = new byte[size];
                input.ReadExactly(prefix);
                if (input.Position < input.Length)
                {
                    int end = Array.LastIndexOf(prefix, (byte)'\n') + 1;
                    if (end == 0) return fallback;
                    Array.Resize(ref prefix, end);
                }
                if (!utf8Only) return Detect(prefix, fallback) ?? fallback;
                if (!prefix.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)127)) return fallback;
                try
                {
                    StrictUtf8.GetCharCount(prefix);
                    return Encoding.UTF8;
                }
                catch (DecoderFallbackException) { return fallback; }
            }
            finally { input.Position = start; }
        }
    }
}
