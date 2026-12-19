using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 当前 Windows 用户的 DPAPI 保护，避免明文凭据落进配置 JSON。其他平台由调用方改用环境变量。
    /// </summary>
    public static class AgentSecretProtection {
        public static Func<byte[], bool, byte[]>? PlatformTransform { private get; set; }
        public static bool Available => OperatingSystem.IsWindows() || PlatformTransform != null;
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Size; public IntPtr Data; }
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved,
            IntPtr prompt, int flags, out Blob output);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
            IntPtr prompt, int flags, out Blob output);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

        public static string Protect(string text) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(text), true));
        public static string Unprotect(string text) {
            var bytes = Transform(Convert.FromBase64String(text), false);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        static byte[] Transform(byte[] bytes, bool protect) {
            if (PlatformTransform is { } transform) {
                try { return transform(bytes, protect); }
                catch (Exception e) { throw new CryptographicException("无法访问设备密钥，请重新填写凭据。", e); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此平台请使用环境变量提供 API Key。");
            var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
            Blob output = default;
            try {
                Marshal.Copy(bytes, 0, input.Data, bytes.Length);
                bool ok = protect ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
                if (!ok) throw new CryptographicException("无法读取或保护当前 Windows 用户的密钥。");
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            } finally {
                CryptographicOperations.ZeroMemory(bytes);
                Marshal.Copy(bytes, 0, input.Data, input.Size);
                Marshal.FreeHGlobal(input.Data);
                if (output.Data != IntPtr.Zero) {
                    if (!protect && output.Size > 0) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                    LocalFree(output.Data);
                }
            }
        }
    }
}
