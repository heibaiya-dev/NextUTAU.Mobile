using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using ReactiveUI;
using Serilog;

namespace NextUtau.PerformanceUI;

/// <summary>升级提示和设置共用的性能弹窗；新手引导复用同一份草稿与提交逻辑。</summary>
internal sealed class PerformanceDialog : PopupDialogControl
{
    private enum Result { Unavailable, Skipped, Confirmed }

    /// <summary>区分用户明确返回和宿主未能打开弹窗，后者不能消耗升级提示。</summary>
    private sealed class State : PopupViewModelBase
    {
        public override void RequestBack() => RaiseClose(Result.Skipped);
        internal void Confirm() => RaiseClose(Result.Confirmed);
    }

    private static bool showing;
    private readonly State state = new();
    private readonly PerformancePicker picker = CreatePicker();
    protected override PopupDialogWidthPreset WidthPreset => PopupDialogWidthPreset.Wide;

    private static bool Chinese => LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans";
    internal static string Title => Chinese ? "调节性能" : "Adjust performance";
    internal static string ScheduleTitle => Chinese ? "性能调度" : "Performance";
    internal static string Summary => $"{ScheduleTitle} · {CurrentLevel}";
    internal static string SettingsHint => Chinese
        ? "可随时在「设置 → 渲染与性能」中更改。"
        : "You can change this anytime in Settings → Render & Performance.";
    internal static string CurrentLevel => PerformanceProfile.Level switch
    {
        0 => Chinese ? "节能" : "Eco",
        2 => Chinese ? "性能" : "Fast",
        3 => Chinese ? "狂暴" : "Turbo",
        4 => "AstraBoost",
        _ => Chinese ? "普通" : "Normal"
    };

    private PerformanceDialog(bool startup)
    {
        Classes.Add("PopupDialogRoot");
        Content = new DialogShell
        {
            Header = Title,
            CloseCommand = ReactiveCommand.Create(state.RequestBack),
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new StackPanel
                {
                    Margin = new Thickness(12, 4, 12, 8), Spacing = 8,
                    Children =
                    {
                        picker,
                        new TextBlock { Classes = { "DialogSubtitle" }, Text = SettingsHint, IsVisible = startup }
                    }
                }
            },
            // 操作区固定在滚动区外，横屏和大字体下也可随时取消或应用。
            Footer = new DialogActionRow
            {
                Children =
                {
                    new Button
                    {
                        Classes = { "DialogAction" }, Content = L.S(startup ? "Common.Skip" : "Common.Cancel"),
                        Command = ReactiveCommand.Create(state.RequestBack)
                    },
                    new Button
                    {
                        Classes = { "DialogAction", "DialogPrimary" }, Content = L.S("Common.Apply"),
                        Command = ReactiveCommand.Create(state.Confirm)
                    }
                }
            }
        };
    }

    /// <summary>每次进入新的选择流程都从已保存档位开始，不复用上次的授权勾选。</summary>
    internal static PerformancePicker CreatePicker() => new()
    {
        Level = PerformanceProfile.Level, FullProjectBoost = Preferences.Default.FullProjectBoost,
        MaxWidth = 530, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    /// <summary>拖动只更改草稿。仅在明确应用最高档后，才转交本次 Android 授权请求。</summary>
    internal static void Apply(PerformancePicker selection)
    {
        int level = selection.Level;
        bool requestRoot = OperatingSystem.IsAndroid() && level == 4 && selection.RequestRoot;
        if (!PerformanceProfile.Apply(level))
            ToastService.Enqueue(Chinese ? "无法保存档位，仅本次运行有效。" : "Could not save the profile. It will apply only for this session.");
        if (Preferences.Default.FullProjectBoost != selection.FullProjectBoost)
        {
            Preferences.Default.FullProjectBoost = selection.FullProjectBoost;
            Preferences.Save();
            if (OpenUtau.Core.DocManager.Inst.Project != null)
                OpenUtau.Core.DocManager.Inst.ExecuteCmd(new OpenUtau.Core.PreRenderNotification());
        }
        if (requestRoot) PerformanceProfile.RequestRootBoost();
    }

    /// <summary>只有升级入口的跳过、关闭和系统返回会记录提示已读；设置取消不写入。</summary>
    internal static async Task ShowAsync(bool startup)
    {
        if (showing) return;
        showing = true;
        try
        {
            if ((startup && !PerformanceProfile.NeedsSetup) || PopupService.IsOpen) return;
            PerformanceDialog dialog = new(startup);
            Result result = await PopupService.Show<Result>(dialog, dialog.state);
            if (result == Result.Confirmed) Apply(dialog.picker);
            else if (startup && result == Result.Skipped) PerformanceProfile.Dismiss();
        }
        catch (Exception error)
        {
            Log.Error(error, "打开或保存性能设置失败");
            ToastService.Enqueue(Chinese ? "无法打开或保存性能设置" : "Could not open or save performance settings.");
        }
        finally { showing = false; }
    }
}
