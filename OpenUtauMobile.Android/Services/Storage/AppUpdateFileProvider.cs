using System.IO;
using Android.App;
using Android.Content;
using AndroidX.Core.Content;

namespace OpenUtauMobile.Android.Services.Storage;

/// <summary>更新安装专用的文件入口，不复用文档树的授权或路径。</summary>
[ContentProvider(["${applicationId}" + AppUpdateFileProvider.AuthoritySuffix], Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/apk_update_paths")]
public sealed class AppUpdateFileProvider : FileProvider
{
    internal const string AuthoritySuffix = ".apkupdates";

    /// <summary>与 apk_update_paths.xml 的 cache-path 一致，不跟随缓存目录自身的符号链接。</summary>
    internal static string DirectoryPath
    {
        get
        {
            using Java.IO.File cache = Application.Context.CacheDir ?? throw new IOException("无法读取应用缓存目录。");
            using Java.IO.File parent = cache.ParentFile ?? throw new IOException("无法定位应用数据目录。");
            return Path.Combine(parent.CanonicalPath!, cache.Name!, "apk-updates");
        }
    }
}
