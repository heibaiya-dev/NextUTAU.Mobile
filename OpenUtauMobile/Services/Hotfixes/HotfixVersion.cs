using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>将移动端显示版本转换为发布器的三段包版本；不引用桌面安装框架。</summary>
internal static partial class HotfixVersion
{
    [GeneratedRegex(@"^(?<year>[1-9][0-9])\.(?<major>0|[1-9][0-9]{0,2})(?:\.(?<tail>0|[1-9][0-9]{0,2})){0,3}(?:-(?:(?<name>[A-Za-z][A-Za-z0-9]{0,31})-)?(?<channel>Alpha|Beta|Canary|Snapshot)V(?<iteration>[1-9][0-9]{0,8})(?:\.(?<fix>[1-9][0-9]{0,8}))?-?(?<variant>Fast|Flash|LTSC)?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DisplayPattern();

    [GeneratedRegex(@"^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();

    internal const string UpgradeBaseline = "26.1.0-canary.5.aurora.5.ltsc.2";

    internal const string AccessBaseline = "26.1.0-canary.5.aurora.5.ltsc.3";

    /// <summary>构建 66 新增 Android 设备定向使用限制，保留原有显示版本。</summary>
    internal static string Current
    {
        get
        {
            string version = Normalize(typeof(HotfixVersion).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                ?? throw new InvalidDataException("未找到移动应用版本。"));
            if (version != "26.1.0-canary.5.aurora.5.ltsc") return version;
            return OperatingSystem.IsAndroid() ? AccessBaseline : UpgradeBaseline;
        }
    }

    internal static bool Valid(string text) => text.Length <= 120 && PackagePattern().IsMatch(text) &&
        text.Split('-', 2).Skip(1).SelectMany(label => label.Split('.'))
            .All(part => part.Length == 1 || part[0] != '0' || !part.All(char.IsAsciiDigit));

    /// <summary>年、主版后的三段以千进制打包；预览版迭代号和修订号独立排序。</summary>
    internal static string Normalize(string display)
    {
        Match match = DisplayPattern().Match(display);
        if (!match.Success)
            return Valid(display) ? display : throw new InvalidDataException("无法识别移动应用版本。");
        GroupCollection groups = match.Groups;
        CaptureCollection tail = groups["tail"].Captures;
        int packed = 0;
        for (int i = 0; i < 3; i++)
            packed = packed * 1000 + (i < tail.Count ? int.Parse(tail[i].Value, CultureInfo.InvariantCulture) : 0);
        string result = FormattableString.Invariant($"{groups["year"]}.{groups["major"]}.{packed}");
        if (!groups["channel"].Success) return result;
        string[] labels = ["channel", "iteration", "name", "fix", "variant"];
        return result + "-" + string.Join('.', labels.Where(key => groups[key].Success)
            .Select(key => groups[key].Value.ToLowerInvariant()));
    }

    /// <summary>只比较已校验的包版本，数字标识按位数排序，正式版高于同号预览版。</summary>
    internal static int Compare(string left, string right)
    {
        string[] a = left.Split('-', 2);
        string[] b = right.Split('-', 2);
        int numeric = CompareParts(a[0], b[0]);
        if (numeric != 0) return numeric;
        if (a.Length == 1 || b.Length == 1) return b.Length.CompareTo(a.Length);
        return CompareParts(a[1], b[1]);
    }

    private static int CompareParts(string left, string right)
    {
        string[] a = left.Split('.');
        string[] b = right.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool numberA = a[i].All(char.IsAsciiDigit);
            bool numberB = b[i].All(char.IsAsciiDigit);
            if (numberA != numberB) return numberA ? -1 : 1;
            if (numberA && a[i].Length != b[i].Length) return a[i].Length.CompareTo(b[i].Length);
            int comparison = string.CompareOrdinal(a[i], b[i]);
            if (comparison != 0) return comparison;
        }
        return a.Length.CompareTo(b.Length);
    }
}
