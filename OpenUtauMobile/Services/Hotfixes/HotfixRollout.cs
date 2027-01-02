using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>Android 优先使用应用专属设备码，旧安装只保留兼容目标。名单和灰度均在本地匹配。</summary>
internal sealed record HotfixDevice(string Code, string Target, string System, string Rid, string Language, string Version,
    string? ScreenTarget = null, string? LegacyTarget = null)
{
    internal static HotfixDevice Create(byte[]? seed, string language)
    {
        string system = OperatingSystem.IsAndroid() ? "android" : OperatingSystem.IsIOS() ? "ios" :
            throw new PlatformNotSupportedException();
        string platform = system == "ios" && RuntimeInformation.RuntimeIdentifier.StartsWith("iossimulator-", StringComparison.Ordinal)
            ? "iossimulator" : system;
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return FromSeed(seed, system, $"{platform}-{arch}", language, HotfixVersion.Current, MobileUpdatePlatform.HotfixDeviceHex) with
        {
            ScreenTarget = system == "android" ? MobileUpdatePlatform.ScreenTarget : null
        };
    }

    /// <summary>设备码和目标散列沿用发布器协议；仅有稳定设备码时，安装种子才是可选的。</summary>
    internal static HotfixDevice FromSeed(byte[]? seed, string system, string rid, string language, string version,
        string? androidDeviceHex = null)
    {
        static string TargetOf(string hex) => Convert.ToHexStringLower(
            SHA256.HashData(Encoding.ASCII.GetBytes("NEXTUTAU/target/v1/" + hex)));

        string? installHex = null;
        if (seed is { Length: 32 })
        {
            string source = "NEXTUTAU/device/v1/" + Convert.ToHexStringLower(SHA256.HashData(seed));
            installHex = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(source)), 0, 16);
        }
        string? stableHex = system == "android" ? androidDeviceHex : null;
        string hex = stableHex ?? installHex ?? throw new InvalidDataException("本地种子无效。");
        string code = string.Join('-', Enumerable.Range(0, 4).Select(i => hex.Substring(i * 8, 8)));
        return new(code, TargetOf(hex), system, rid, language, version,
            LegacyTarget: stableHex != null && installHex != null ? TargetOf(installHex) : null);
    }
}

/// <summary>一次 HTTPS 观测的公网出口，不拼接不同路由的响应，也不回退到本机网卡。</summary>
internal sealed record HotfixExit(IPAddress Address, string? Country, string? Region)
{
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved = [.. new string[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse)];

    internal static bool IsPublic(IPAddress address) => (address.AddressFamily == AddressFamily.InterNetwork ||
        (GlobalV6.Contains(address) && address.ScopeId == 0)) && !Reserved.Any(net => net.Contains(address));

    internal static bool IsCountry(string? value) => value is { Length: 2 } && value.All(char.IsAsciiLetter) &&
        !value.Equals("XX", StringComparison.OrdinalIgnoreCase) && !value.Equals("ZZ", StringComparison.OrdinalIgnoreCase);

    internal static bool IsRegion(string? value) => value is { Length: >= 4 and <= 6 } && value[2] == '-' &&
        IsCountry(value[..2]) && value[3..].All(char.IsAsciiLetterOrDigit);

    internal static HotfixExit? Parse(byte[] bytes)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        JsonElement root = doc.RootElement;
        string? Get(string key) => root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim().ToUpperInvariant() : null;
        if (root.ValueKind != JsonValueKind.Object || (root.TryGetProperty("success", out JsonElement ok) && ok.ValueKind != JsonValueKind.True) ||
            Get("ip") is not string text || text.Contains('%') || !IPAddress.TryParse(text, out IPAddress? ip) ||
            (!text.Contains(':') && ip.ToString() != text)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!IsPublic(ip)) return null;
        string? country = Get("country_code");
        if (!IsCountry(country)) return new(ip, null, null);
        string? region = Get("region_code");
        if (region != null && !region.Contains('-')) region = $"{country}-{region}";
        if (!IsRegion(region) || !region!.StartsWith(country + "-", StringComparison.Ordinal)) region = null;
        return new(ip, country, region);
    }
}

/// <summary>未指定的条件不限，指定空数组则无人匹配；地域失败只关闭依赖该条件的补丁。</summary>
internal sealed record HotfixRollout(string[]? Systems = null, string[]? Languages = null, string[]? Networks = null,
    decimal Percent = 100, string? Group = null, string[]? Countries = null, string[]? Regions = null)
{
    internal bool Regional => Networks != null || Countries != null || Regions != null;

    internal void Validate()
    {
        static bool Invalid(string? value) => string.IsNullOrWhiteSpace(value) || value.Length > 64 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'));
        if (Percent is < 0 or > 100 || decimal.Round(Percent, 2) != Percent || (Group != null && Invalid(Group)) ||
            Systems?.Any(s => s is not ("android" or "ios" or "windows" or "macos" or "linux")) == true ||
            Languages?.Any(Invalid) == true || Countries?.Any(s => !HotfixExit.IsCountry(s)) == true ||
            Regions?.Any(s => !HotfixExit.IsRegion(s)) == true ||
            Networks?.Any(s => !IPNetwork.TryParse(s, out IPNetwork net) || !HotfixExit.IsPublic(net.BaseAddress)) == true)
            throw new InvalidDataException("灰度规则无效。");
    }

    internal bool Matches(HotfixDevice device, string id, HotfixExit? exit, bool previewRegion)
    {
        if (Systems?.Contains(device.System) == false || Networks is [] || Countries is [] || Regions is [] ||
            Languages?.Any(lang => device.Language.Equals(lang, StringComparison.OrdinalIgnoreCase) ||
                device.Language.StartsWith(lang + "-", StringComparison.OrdinalIgnoreCase)) == false) return false;
        if (Regional && !previewRegion && (exit == null || !HotfixExit.IsPublic(exit.Address) ||
            Networks?.Any(net => IPNetwork.Parse(net).Contains(exit.Address)) == false ||
            Countries?.Contains(exit.Country, StringComparer.OrdinalIgnoreCase) == false ||
            Regions?.Contains(exit.Region, StringComparer.OrdinalIgnoreCase) == false)) return false;
        // 已有安装沿用原来的百分比桶，升级和出口地址变化都不重抽。
        byte[] key = Encoding.UTF8.GetBytes($"NEXTUTAU/rollout/v1/{Group ?? id}/{device.LegacyTarget ?? device.Target}");
        return BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(key)) % 10000 < Percent * 100;
    }
}
