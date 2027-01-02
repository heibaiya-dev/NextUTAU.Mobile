using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.NextRenderers;

/// <summary>仅登记从系统选择器确认并安装到私有目录的原生代码，启动时不执行库初始化函数。</summary>
internal static class NativeToolStore
{
    internal const string Renderer = "renderer";
    internal const string Resampler = "resampler";
    internal const string Wavtool = "wavtool";
    private static readonly string[] Roles = [Renderer, Resampler, Wavtool];
    private static string Root => Path.Combine(PathManager.Inst.DataPath, "NativeTools");
    private static readonly object Gate = new();

    internal static string Label(string role) => L.S(role switch
    {
        Renderer => "RendererSettings.Renderer",
        Resampler => "RendererSettings.Resampler",
        Wavtool => "RendererSettings.Wavtool",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    });

    /// <summary>备选操作分行显示，避免小屏幕上的确认按钮被挤出弹窗。</summary>
    internal static Task<string?> ChooseRoleAsync(string path)
    {
        OptionConfirmPopupViewModel model = new("选择 .so 用途",
            $"{Path.GetFileName(path)} · {RuntimeInformation.ProcessArchitecture}\n请选择工具提供的接口类型。",
            [.. Roles.Select(role => new[] { new OptionConfirmOption(Label(role), role) }),
             new[] { new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true) }]);
        return PopupService.Show<string>(new OptionConfirmPopup(), model);
    }

    /// <summary>只在用户授权之后调用系统动态链接器。发布前重新核对私有副本，避免安装失败覆盖旧工具。</summary>
    internal static void Install(string source, string role, byte[] fingerprint)
    {
        if (!OperatingSystem.IsAndroid() || !Roles.Contains(role)) throw new PlatformNotSupportedException();
        string folder = Path.Combine(Root, role);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileName(source);
        string path = Path.Combine(folder, name);
        string pending = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, pending);
            File.SetUnixFileMode(pending, UnixFileMode.UserRead);
            using (FileStream stream = File.OpenRead(pending))
                if (!SHA256.HashData(stream).AsSpan().SequenceEqual(fingerprint)) throw new IOException("文件已改变，请重新选择。");
            NativeTool.Validate(pending);
            NativeTool.CheckEntry(pending, role);
            lock (Gate)
            {
                if (File.Exists(path)) throw new IOException("同名工具已安装，请先在插件管理中移除或为新版改名。");
                File.WriteAllText(path + ".sha256", Convert.ToHexString(fingerprint));
                File.Move(pending, path);
            }
        }
        finally
        {
            File.Delete(pending);
        }
    }

    /// <summary>按目录限定用途，工程中的字符串只能匹配已登记的文件名。</summary>
    internal static List<(string Role, string Path)> ListFiles()
    {
        List<(string, string)> files = [];
        if (!OperatingSystem.IsAndroid()) return files;
        lock (Gate)
        {
            foreach (string role in Roles)
            {
                string folder = Path.Combine(Root, role);
                if (!Directory.Exists(folder)) continue;
                foreach (string file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
                    if (file.EndsWith(".so", StringComparison.OrdinalIgnoreCase)) files.Add((role, file));
            }
        }
        return files;
    }

    /// <summary>整批合并手机原生工具和其他平台重采样器，防止刷新其中一类时丢失另一类。</summary>
    internal static void Register(IEnumerable<IResampler> otherResamplers)
    {
        List<IRenderer> renderers = [];
        List<IResampler> resamplers = [.. otherResamplers];
        List<IWavtool> wavtools = [];
        foreach ((string role, string path) in ListFiles())
        {
            try
            {
                NativeTool.Validate(path);
                using FileStream stream = File.OpenRead(path);
                if (Convert.ToHexString(SHA256.HashData(stream)) != File.ReadAllText(path + ".sha256"))
                    throw new InvalidDataException("原生库已改变，请重新导入。");
                switch (role)
                {
                    case Renderer: renderers.Add(new NativeRenderer(Path.GetFileName(path), path)); break;
                    case Resampler: resamplers.Add(new NativeResampler(path)); break;
                    case Wavtool: wavtools.Add(new NativeWavtool(path)); break;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Skipping incompatible native tool {Path}", path);
            }
        }
        Renderers.SetPlatformRenderers(renderers);
        ToolsManager.Inst.SetPlatformResamplers(resamplers);
        ToolsManager.Inst.SetPlatformWavtools(wavtools);
    }

    /// <summary>只允许移除列表中的原生工具，禁止从工程或外部参数指定任意删除路径。</summary>
    internal static void Remove(string role, string path)
    {
        lock (Gate)
        {
            if (!ListFiles().Contains((role, path))) throw new FileNotFoundException("未找到已安装的工具。");
            string name = Path.GetFileName(path);
            if (DocManager.Inst.Project?.tracks.Any(t => role switch
                {
                    Renderer => t.RendererSettings.renderer == name,
                    Resampler => t.RendererSettings.resampler == name,
                    _ => t.RendererSettings.wavtool == name,
                }) == true) throw new InvalidOperationException("当前工程仍在使用该工具，请先切换轨道渲染设置。");
            File.Delete(path);
            File.Delete(path + ".sha256");
        }
    }
}
