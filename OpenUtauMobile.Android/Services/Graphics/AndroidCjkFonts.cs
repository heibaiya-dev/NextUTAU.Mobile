using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Serilog;

namespace OpenUtauMobile.Android.Services.Graphics;

/// <summary>部分 Android 设备按字体名查找汉字时会返回拉丁字体，直接注册系统字库作为回退。</summary>
internal sealed class AndroidCjkFonts : FontCollectionBase
{
    private const string FontPath = "/system/fonts/NotoSansCJK-Regular.ttc";
    private static readonly Uri CollectionKey = new("fonts:android-cjk");
    private readonly Lazy<string?> _family;
    public override Uri Key => CollectionKey;

    private AndroidCjkFonts()
    {
        _family = new(LoadFamily);
    }

    /// <summary>只在有对应系统字体的设备启用，不改变拉丁字母和图标所用的字体。</summary>
    internal static AppBuilder Configure(AppBuilder builder)
    {
        if (!File.Exists(FontPath)) return builder;
        FontFallback fallback = new()
        {
            FontFamily = new FontFamily($"{CollectionKey}#CJK"),
            UnicodeRange = new UnicodeRange([new(0x2E80, 0x9FFF), new(0xF900, 0xFAFF), new(0xFF00, 0xFFEF)])
        };
        // FontCollectionBase 构造时需要平台字体服务，必须等到 ConfigureFonts 回调才能实例化。
        return builder.With(new FontManagerOptions { FontFallbacks = [fallback] })
            .ConfigureFonts(static manager => manager.AddFontCollection(new AndroidCjkFonts()));
    }

    /// <summary>首次遇到中日韩文字才读取字库，使用真实字体名解析不同字重。</summary>
    public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
        FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        glyphTypeface = null;
        return _family.Value is string name && base.TryGetGlyphTypeface(name, style, weight, stretch, out glyphTypeface);
    }

    private string? LoadFamily()
    {
        try
        {
            using FileStream stream = File.OpenRead(FontPath);
            return TryAddGlyphTypeface(stream, out GlyphTypeface? face) ? face.FamilyName : null;
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法加载系统中日韩字体，改用平台默认字体");
            return null;
        }
    }
}
