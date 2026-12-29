using System;
using System.Linq;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>只允许调整已有首页模块，不能注入控件、命令或绑定。</summary>
internal sealed record HotfixLayout(string Navigation, string[] Actions, string[] Destinations,
    int RailWidth, int RailBreakpoint, string Density)
{
    internal bool Valid => Navigation is "auto" or "bottom" or "rail" &&
        Density is "auto" or "compact" or "comfortable" && RailWidth is >= 184 and <= 280 &&
        RailBreakpoint is >= 600 and <= 1200 &&
        Actions.Length == 2 && Actions.Contains("new") && Actions.Contains("open") &&
        Destinations.Length == 3 && Destinations.Contains("recent") && Destinations.Contains("templates") &&
        Destinations.Contains("singers");
}

/// <summary>附件名只能是一段路径，下载来源由客户端固定。</summary>
internal sealed record AndroidAsset(string FileName, long Size, string Sha256)
{
    internal bool Valid => FileName.Length is > 4 and <= 180 && char.IsAsciiLetterOrDigit(FileName[0]) &&
        FileName.EndsWith(".apk", StringComparison.Ordinal) && !FileName.Contains("..", StringComparison.Ordinal) &&
        FileName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
        Size is > 0 and <= 1073741824 && HotfixCatalog.IsHash(Sha256);
}

/// <summary>Android 覆盖安装以系统 versionCode 为准，显示名称也必须和清单一致。</summary>
internal sealed record AndroidPackage(long VersionCode, string VersionName, AndroidAsset Full)
{
    internal bool Valid => VersionCode is >= 1 and <= 2100000000 && !string.IsNullOrWhiteSpace(VersionName) &&
        VersionName.Length <= 120 && !VersionName.Any(char.IsControl) && Full.Valid;
}

/// <summary>候选升级与已生效的补丁分开；复核时比较签名绑定的标识和完整元数据。</summary>
internal sealed record AndroidOffer(string Id, string Title, AndroidPackage Package);
