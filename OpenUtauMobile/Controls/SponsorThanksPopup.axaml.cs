using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Hotfixes;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Controls;

/// <summary>只展示包内图片和固定致谢，不从热更新包读取界面或执行指令。</summary>
public sealed partial class SponsorThanksPopup : PopupDialogControl
{
    /// <summary>按钮与系统返回键都只关闭致谢弹窗。</summary>
    private sealed class ThanksState : PopupViewModelBase { }

    private static bool showing;

    public SponsorThanksPopup()
    {
        InitializeComponent();
    }

    /// <summary>横屏时为正文和操作区预留空间，窄屏由图片自身的等比缩放约束宽度。</summary>
    protected override void UpdateResponsiveSize(TopLevel host)
    {
        base.UpdateResponsiveSize(host);
        Portrait.MaxHeight = Math.Clamp(MaxHeight - 214, 60, 340);
    }

    /// <summary>构造或打开失败不计入已展示；实际加载到前台后才记录。</summary>
    internal static async Task ShowAsync()
    {
        if (showing) return;
        showing = true;
        try
        {
            SponsorThanksPopup popup = new();
            ThanksState state = new();
            popup.Acknowledge.Click += (_, _) => state.RequestBack();
            popup.Loaded += (_, _) =>
            {
                if (HotfixService.Current.CanScan && popup.IsEffectivelyVisible && popup.Bounds is { Width: > 0, Height: > 0 })
                    _ = HotfixService.Current.MarkSponsorThanksShownAsync();
                else state.RequestBack();
            };
            await PopupService.Show<object>(popup, state);
        }
        catch (Exception error)
        {
            Log.Warning(error, "致谢弹窗未能打开");
        }
        finally { showing = false; }
    }
}
