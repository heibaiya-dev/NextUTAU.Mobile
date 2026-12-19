using System;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtauMobile.Android.Services;

/// <summary>AndroidKeyStore 中的不可导出 AES 密钥，偏好中仅存放 IV 和带认证标签的密文。</summary>
internal static class AgentKeys
{
    private const string Alias = "org.nextutau.mobile.agent.v1";
    private static readonly object Gate = new();
    internal static void Initialize() => AgentSecretProtection.PlatformTransform = Crypt;

    private static byte[] Crypt(byte[] input, bool encrypt)
    {
        lock (Gate)
        {
            using var store = KeyStore.GetInstance("AndroidKeyStore")!;
            store.Load(null, null);
            if (!store.ContainsAlias(Alias))
            {
                if (!encrypt) throw new InvalidOperationException("密钥已失效。");
                using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
                using var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                    .SetKeySize(256)!.SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding")!.Build()!;
                generator.Init(spec);
                generator.GenerateKey()?.Dispose();
            }
            using var key = store.GetKey(Alias, null)!;
            using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            if (encrypt)
            {
                cipher.Init(CipherMode.EncryptMode, key);
                byte[] iv = cipher.GetIV()!;
                if (iv.Length != 12) throw new InvalidOperationException();
                return [.. iv, .. cipher.DoFinal(input)!];
            }
            if (input.Length < 28) throw new InvalidOperationException();
            using var parameters = new GCMParameterSpec(128, input[..12]);
            cipher.Init(CipherMode.DecryptMode, key, parameters);
            return cipher.DoFinal(input[12..])!;
        }
    }
}
