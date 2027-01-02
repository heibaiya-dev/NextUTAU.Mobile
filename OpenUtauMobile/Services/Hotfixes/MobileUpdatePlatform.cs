using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>仅提供 Android 应用自身的更新操作；没有安装桥的平台不提供整包更新。</summary>
public interface IAppUpdateInstaller
{
    long InstalledVersionCode { get; }
    string DownloadDirectory { get; }
    bool CanRequestInstalls { get; }

    /// <summary>由用户点击打开本应用的安装来源设置。</summary>
    void OpenInstallSettings();

    /// <summary>在系统安装前验证应用身份、安装证书和版本。</summary>
    Task VerifyAsync(string filePath, long versionCode, string versionName, CancellationToken token);

    /// <summary>仅发起系统安装请求，最终由用户确认。</summary>
    void RequestInstall(string filePath);
}

/// <summary>由平台入口注册，不从补丁中加载可执行代码。</summary>
public static class MobileUpdatePlatform
{
    public static IAppUpdateInstaller? Installer { get; set; }

    /// <summary>命中使用限制时收回独立于主视图的原生悬浮窗。</summary>
    public static Action? CloseOverlay { get; set; }

    internal static string? ScreenIdentifier { get; private set; }
    internal static string? ScreenTarget { get; private set; }

    /// <summary>热更新设备码的未分组摘要，与画面标识独立派生，不保存系统原值。</summary>
    internal static string? HotfixDeviceHex { get; private set; }

    /// <summary>系统标识缺失或是已知共享值时不生成画面标识，热更新回退到随机安装码。</summary>
    public static void ConfigureScreenIdentity(string? androidId)
    {
        ScreenIdentifier = ScreenTarget = HotfixDeviceHex = null;
        if (androidId is not { Length: > 0 and <= 16 } ||
            !ulong.TryParse(androidId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value) ||
            value is 0 or ulong.MaxValue or 0x9774d56d682e549c) return;
        HotfixDeviceHex = Convert.ToHexString(SHA256.HashData(
            Encoding.ASCII.GetBytes($"org.nextutau.mobile/hotfix-device/v1/{value:X16}")), 0, 16);
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes($"org.nextutau.mobile/screen-id/v1/{value:X16}"));
        ScreenIdentifier = Convert.ToHexString(hash, 0, ScreenMarkCodec.IdentifierBytes);
        ScreenTarget = Convert.ToHexStringLower(ScreenMarkCodec.TargetHash(hash.AsSpan(0, ScreenMarkCodec.IdentifierBytes)));
    }
}
