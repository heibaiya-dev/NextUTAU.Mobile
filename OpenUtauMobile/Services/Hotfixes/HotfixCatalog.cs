using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>仅接受二次散列的设备目标；空白名单不放行，黑名单优先。</summary>
internal sealed record HotfixAudience(string[]? Allow = null, string[]? Deny = null)
{
    /// <summary>新旧设备码共用一次判定，任一目标命中黑名单均不放行。普通名单不识别画面标识。</summary>
    internal bool Includes(HotfixDevice device)
    {
        bool Matches(string[] list) => list.Contains(device.Target) ||
            device.LegacyTarget is { } legacy && list.Contains(legacy);
        return (Deny == null || !Matches(Deny)) && (Allow == null || Matches(Allow));
    }

    internal void Validate()
    {
        if ((Allow ?? []).Concat(Deny ?? []).Any(hash => !HotfixCatalog.IsHash(hash)))
            throw new InvalidDataException("设备名单只能包含目标散列。");
    }
}

/// <summary>清单中的大小和散列绑定下发的原始文件。</summary>
internal sealed record HotfixBundle(int Size, string Sha256);

/// <summary>签名索引不接受内联指令、安装包或自定义地址。</summary>
internal sealed record HotfixEntry(string Id, string Title, string Kind, string From, string Rid, HotfixBundle Bundle,
    string? MinVersion = null, string[]? Requires = null, HotfixAudience? Devices = null, HotfixRollout? Rollout = null);

/// <summary>用已签名正文而不是外层 JSON 空白和签名值识别同一修订。</summary>
internal sealed record SignedCatalog(HotfixCatalog Catalog, byte[] Envelope, string Digest, int Source);

/// <summary>扩展参数只放在受摘要保护的包体里，旧客户端仍能解析签名索引。</summary>
internal sealed record HotfixAction(string Id, string Action, AndroidPackage? AndroidPackage = null, HotfixLayout? Layout = null,
    string? Reason = null);

/// <summary>预生成元数据以支持裁剪和 iOS 的静态编译。</summary>
[JsonSerializable(typeof(HotfixCatalog))]
[JsonSerializable(typeof(HotfixAction))]
[JsonSerializable(typeof(HotfixSettings))]
internal partial class HotfixJson : JsonSerializerContext;

/// <summary>与发布器共用签名协议；每次从网络或缓存读取都校验原始正文。</summary>
internal sealed record HotfixCatalog(int Schema, long Revision, DateTimeOffset PublishedAt, DateTimeOffset ExpiresAt,
    HotfixEntry[] Patches, HotfixAudience? Devices = null)
{
    internal const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQrE1dWFuX6e44fRgkJ1BqLU08VEz0YjyN+bT4tweJdV2/P4U/uujTIIduC3tgQTyahsYdrj3uUrBXF8B4uI1Ng==";
    internal const string AccessGroup = "android-access-v1";
    internal const int MaxBytes = 128 * 1024;
    internal const int BundleLimit = 16 * 1024;
    internal static readonly HotfixJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 10
    });

    internal bool IsCurrent(DateTimeOffset now) => PublishedAt <= now.AddMinutes(5) && now < ExpiresAt;

    /// <summary>直接取 catalog 值在输入中的字节区间，不重排或重新编码 JSON。</summary>
    internal static SignedCatalog Verify(byte[] envelope, string publicKey, int source = 0)
    {
        if (envelope.Length is 0 or > MaxBytes) throw new InvalidDataException("清单大小无效。");
        Utf8JsonReader reader = new(envelope, new JsonReaderOptions { MaxDepth = 10 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        ReadOnlySpan<byte> raw = default;
        byte[]? signature = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string? name = reader.GetString();
            if (!reader.Read()) throw new JsonException();
            if (name == "catalog" && raw.IsEmpty && reader.TokenType == JsonTokenType.StartObject)
            {
                int start = (int)reader.TokenStartIndex;
                reader.Skip();
                raw = envelope.AsSpan(start, (int)reader.BytesConsumed - start);
            }
            else if (name == "signature" && signature == null && reader.TokenType == JsonTokenType.String &&
                reader.TryGetBytesFromBase64(out byte[]? bytes) && bytes.Length == 64)
            {
                signature = bytes;
            }
            else throw new JsonException();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || raw.IsEmpty || signature == null)
            throw new InvalidDataException("缺少完整的签名清单。");
        using ECDsa verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        if (!verifier.VerifyData(raw, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("签名无效。");
        HotfixCatalog catalog = JsonSerializer.Deserialize(raw, Json.HotfixCatalog) ?? throw new JsonException();
        catalog.Validate();
        return new(catalog, envelope, Convert.ToHexStringLower(SHA256.HashData(raw)), source);
    }

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static bool ValidId(string? id) => id is { Length: > 7 and <= 71 } && id.StartsWith("Hotfix-", StringComparison.Ordinal) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private void Validate()
    {
        if (Schema != 1 || Revision < 1 || ExpiresAt <= PublishedAt || ExpiresAt - PublishedAt > TimeSpan.FromDays(366) ||
            Patches.Length > 128) throw new InvalidDataException("清单版本、有效期或数量无效。");
        Devices?.Validate();
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (HotfixEntry entry in Patches)
        {
            if (entry == null || !ValidId(entry.Id) || !ids.Add(entry.Id) ||
                entry.Rid.Length is 0 or > 120 || !char.IsAsciiLetterOrDigit(entry.Rid[0]) ||
                entry.Rid.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
                string.IsNullOrWhiteSpace(entry.Title) || entry.Title.Length > 120 || entry.Title.Any(char.IsControl) ||
                entry.Kind is not ("fix" or "feature" or "beta") || entry.Bundle.Size is <= 0 or > BundleLimit ||
                !IsHash(entry.Bundle.Sha256) || (entry.From != "any" && !HotfixVersion.Valid(entry.From)) ||
                (entry.MinVersion != null && !HotfixVersion.Valid(entry.MinVersion)) ||
                (entry.Kind == "beta" && entry.MinVersion == null && entry.Requires is not { Length: > 0 }) ||
                entry.Requires is { Length: > 32 } || entry.Requires?.Any(id => !ValidId(id) || id == entry.Id) == true)
                throw new InvalidDataException("补丁条目无效。");
            entry.Devices?.Validate();
            entry.Rollout?.Validate();
        }
    }

    /// <summary>先验证文件再解析；桌面安装包、未知动作和额外字段均不执行。</summary>
    internal static HotfixAction ReadAction(HotfixEntry entry, byte[] bytes)
    {
        if (bytes.Length != entry.Bundle.Size || bytes.Length > BundleLimit ||
            Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Bundle.Sha256)
            throw new InvalidDataException("补丁完整性校验失败。");
        HotfixAction body = JsonSerializer.Deserialize(bytes, Json.HotfixAction) ?? throw new JsonException();
        if (body.Id != entry.Id) throw new InvalidDataException("补丁标识不匹配。");
        bool newProtocol = entry.MinVersion != null && HotfixVersion.Compare(entry.MinVersion, HotfixVersion.UpgradeBaseline) >= 0;
        bool mobileOnly = entry.Rid switch
        {
            "any" => entry.Rollout?.Systems is { Length: > 0 } systems && systems.All(s => s is "android" or "ios"),
            "android-arm" or "android-arm64" or "android-x86" or "android-x64" => entry.Rollout?.Systems?.Contains("android") != false,
            "ios-arm64" or "iossimulator-arm64" or "iossimulator-x64" => entry.Rollout?.Systems?.Contains("ios") != false,
            _ => false
        };
        if ((body.Action == "android-access-denied") != (body.Reason != null) ||
            (body.Action == "android-access-denied") != (entry.Rollout?.Group == AccessGroup))
            throw new InvalidDataException("仅设备使用限制可携带原因。");
        bool valid = (body.Action, body.AndroidPackage, body.Layout) switch
        {
            // 不能把普通黑名单、空目标、地区或比例灰度解释为禁止使用。
            ("android-access-denied", null, null) => entry.Kind == "feature" && entry.From == "any" &&
                entry.Rid == "any" && entry.Requires == null && entry.Devices is { Allow.Length: > 0, Deny: null } &&
                entry.Rollout is { Systems: ["android"], Percent: 0 or 100, Languages: null, Regional: false, Group: AccessGroup } &&
                entry.MinVersion != null && HotfixVersion.Compare(entry.MinVersion, HotfixVersion.AccessBaseline) >= 0 &&
                body.Reason is { Length: > 0 and <= 240 } reason && reason.Trim() == reason && !reason.Any(char.IsControl),
            ("recent-search", null, null) => entry.Kind is "feature" or "beta",
            ("mobile-https-links", null, null) => entry.Kind == "fix" && mobileOnly,
            ("sponsor-thanks", null, null) => entry.Kind == "feature" && entry.Id == "Hotfix-00004",
            ("mobile-layout", null, { Valid: true }) => newProtocol && mobileOnly && entry.Kind is "feature" or "beta" &&
                entry.Rollout?.Systems?.All(s => s is "android" or "ios") != false,
            ("android-package", { Valid: true }, null) => newProtocol && entry.Rid is "android-arm64" or "android-x64" &&
                entry.Rollout?.Systems is null or ["android"],
            _ => false
        };
        return valid ? body : throw new InvalidDataException("补丁动作、目标或参数不受支持。");
    }
}
