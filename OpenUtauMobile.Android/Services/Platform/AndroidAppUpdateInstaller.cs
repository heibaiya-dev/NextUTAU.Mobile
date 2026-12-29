using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Android.Systems;
using Avalonia.Threading;
using OpenUtauMobile.Android.Services.Storage;
using OpenUtauMobile.Services.Hotfixes;
using AndroidUri = Android.Net.Uri;

namespace OpenUtauMobile.Android.Services.Platform;

/// <summary>后台核对本应用的升级包，只由前台用户操作调起系统安装界面。</summary>
internal sealed class AndroidAppUpdateInstaller : IAppUpdateInstaller
{
    private const string ApkMimeType = "application/vnd.android.package-archive";
    private volatile ApkFile? verified;

    private static PackageManager Packages => Application.Context.PackageManager
        ?? throw new InvalidOperationException("无法访问 Android 包管理器。");
    private static string PackageName => Application.Context.PackageName
        ?? throw new InvalidOperationException("无法读取当前应用包名。");

    private static readonly Lazy<long> ProcessVersionCode = new(ReadInstalledVersionCode);

    /// <summary>界面刷新复用本进程的版本代码；读取失败以 0 表示未知，不影响界面加载。</summary>
    public long InstalledVersionCode => ProcessVersionCode.Value;

    private static long ReadInstalledVersionCode()
    {
        try
        {
            using PackageInfo installed = GetInstalledPackage(0);
            return GetVersionCode(installed);
        }
        catch (Exception)
        {
            // 仅用于展示和筛选。真正校验时重新查询包管理器，查询失败则拒绝安装。
            return 0;
        }
    }

    /// <summary>只在应用内部缓存中创建安装包专用目录。</summary>
    public string DownloadDirectory
    {
        get
        {
            string path = AppUpdateFileProvider.DirectoryPath;
            using Java.IO.File directory = new(path);
            if (directory.CanonicalPath != path) throw new IOException("安装包缓存目录不能是符号链接。");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    /// <summary>每次重新读取用户对本应用的授权；旧版系统由安装器检查全局策略。</summary>
    public bool CanRequestInstalls => !OperatingSystem.IsAndroidVersionAtLeast(26) || Packages.CanRequestPackageInstalls();

    /// <summary>仅在用户主动请求时打开本应用的安装来源设置，不跳转到全局授权列表。</summary>
    public void OpenInstallSettings()
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
            MainActivity activity = RequireActivity();
            using Intent intent = new(Settings.ActionManageUnknownAppSources, AndroidUri.Parse($"package:{PackageName}"));
            StartSystemActivity(activity, intent);
        });
    }

    /// <summary>在工作线程解析最终 APK，精确匹配清单、当前应用身份和全部现用签名。</summary>
    public Task VerifyAsync(string filePath, long versionCode, string versionName, CancellationToken token)
    {
        verified = null;
        return Task.Run(() =>
        {
            ApkFile file = InspectFile(filePath);
            PackageInfoFlags flags = OperatingSystem.IsAndroidVersionAtLeast(28)
                ? PackageInfoFlags.SigningCertificates
                : PackageInfoFlags.Signatures;
            using PackageInfo installed = GetInstalledPackage(flags);
            token.ThrowIfCancellationRequested();
            using PackageInfo archive = Packages.GetPackageArchiveInfo(filePath, flags)
                ?? throw new InvalidDataException("Android 无法验证此安装包。");
            token.ThrowIfCancellationRequested();
            if (archive.PackageName != PackageName) throw new InvalidDataException("安装包不属于当前应用。");
            if (GetVersionCode(archive) != versionCode || string.IsNullOrWhiteSpace(versionName) || archive.VersionName != versionName)
                throw new InvalidDataException("安装包版本与更新清单不一致。");
            if (versionCode <= GetVersionCode(installed)) throw new InvalidDataException("只能安装更高版本的应用。");
            if (!GetSigners(installed).SetEquals(GetSigners(archive)))
                throw new InvalidDataException("安装包签名与当前应用不一致。");
            if (file != InspectFile(filePath)) throw new InvalidDataException("校验期间安装包已被修改。");
            token.ThrowIfCancellationRequested();
            verified = file;
        }, token);
    }

    /// <summary>同步转到主线程发起安装确认，权限不足和界面缺失等异常交给调用方处理。</summary>
    public void RequestInstall(string filePath)
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            MainActivity activity = RequireActivity();
            if (!CanRequestInstalls) throw new InvalidOperationException("请先允许本应用请求安装更新。");
            if (verified == null || verified != InspectFile(filePath))
                throw new InvalidDataException("安装包未通过校验或已变更，请重新校验。");
            using Java.IO.File file = new(filePath);
            using AndroidUri uri = AppUpdateFileProvider.GetUriForFile(activity, PackageName + AppUpdateFileProvider.AuthoritySuffix, file)
                ?? throw new IOException("无法生成安装包的临时读取地址。");
            using Intent intent = new(Intent.ActionView);
            intent.SetDataAndType(uri, ApkMimeType);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartSystemActivity(activity, intent);
        });
    }

    private static PackageInfo GetInstalledPackage(PackageInfoFlags flags) => Packages.GetPackageInfo(PackageName, flags)
        ?? throw new InvalidOperationException("无法读取已安装应用的信息。");

    private static long GetVersionCode(PackageInfo package) => OperatingSystem.IsAndroidVersionAtLeast(28)
        ? package.LongVersionCode : package.VersionCode;

    /// <summary>仅比较签署本次 APK 内容的证书，不接受轮换历史中的旧证书。</summary>
    private static HashSet<string> GetSigners(PackageInfo package)
    {
        IEnumerable<Signature> signers;
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            using SigningInfo? signing = package.SigningInfo;
            signers = signing?.GetApkContentsSigners() ?? [];
        }
        else
        {
            signers = package.Signatures ?? [];
        }
        HashSet<string> certificates = [];
        foreach (Signature signer in signers)
        {
            if (signer?.ToCharsString() is not { Length: > 0 } certificate)
                throw new InvalidDataException("安装包签名证书无效。");
            certificates.Add(certificate);
        }
        if (certificates.Count == 0) throw new InvalidDataException("未找到安装包签名证书。");
        return certificates;
    }

    /// <summary>校验前后和交给安装器前都检查同一普通文件，拒绝目录穿越、链接和同名替换。</summary>
    private static ApkFile InspectFile(string path)
    {
        using Java.IO.File file = new(path);
        if (Path.GetDirectoryName(path) != AppUpdateFileProvider.DirectoryPath || file.CanonicalPath != path ||
            !string.Equals(Path.GetExtension(path), ".apk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("只能安装专用缓存目录中的 APK 文件。");
        using StructStat stat = Os.Lstat(path) ?? throw new FileNotFoundException("安装包不存在。");
        if (!OsConstants.S_ISREG(stat.StMode) || stat.StNlink != 1 || stat.StSize <= 0)
            throw new InvalidDataException("安装包必须是独立的非空文件。");
        return new ApkFile(path, stat.StIno, stat.StSize, File.GetLastWriteTimeUtc(path));
    }

    private static MainActivity RequireActivity() => MainActivity.CurrentActivity is
        { IsForegroundActivity: true, IsFinishing: false, IsDestroyed: false, IsChangingConfigurations: false } activity
        ? activity : throw new InvalidOperationException("请返回应用前台后重试。");

    /// <summary>显式选定系统组件，避免将安装包读取权限交给第三方 Intent 处理程序。</summary>
    private static void StartSystemActivity(MainActivity activity, Intent intent)
    {
        const PackageInfoFlags flags = PackageInfoFlags.MatchDefaultOnly | PackageInfoFlags.MatchSystemOnly;
        foreach (ResolveInfo handler in Packages.QueryIntentActivities(intent, flags) ?? [])
        {
            if (handler.ActivityInfo is not { Exported: true, PackageName: { } package, Name: { } name }) continue;
            intent.SetClassName(package, name);
            activity.StartActivity(intent);
            return;
        }
        throw new InvalidOperationException("此设备没有可用的系统安装或授权界面。");
    }

    private sealed record ApkFile(string Path, long Inode, long Size, DateTime LastWriteUtc);
}
