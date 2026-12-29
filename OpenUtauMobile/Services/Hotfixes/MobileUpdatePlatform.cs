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
}
