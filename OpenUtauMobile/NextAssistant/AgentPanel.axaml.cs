using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using ReactiveUI;

namespace OpenUtauMobile.NextAssistant;

/// <summary>编辑器内的移动版助手，使用应用的模态弹窗、返回键和视口约束。</summary>
public partial class AgentPanel : PopupDialogControl
{
    protected override PopupDialogWidthPreset WidthPreset => PopupDialogWidthPreset.Wide;

    /// <summary>初始化触控布局，横竖屏切换时保留当前结果。</summary>
    public AgentPanel()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            // 横屏软键盘会挤压高度，页签移到左边，为输入和操作保留整行触控空间。
            bool compact = e.NewSize.Height < 220 && e.NewSize.Width > 400;
            Pages.TabStripPlacement = compact ? Dock.Left : Dock.Top;
            Pages.Margin = compact ? new Thickness(8, 0) : new Thickness(16, 0, 16, 16);
        };
        Workspace.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 480;
            Grid.SetColumnSpan(Toolbox, wide ? 1 : 2);
            Grid.SetColumnSpan(Report, wide ? 1 : 2);
            Grid.SetRow(Report, wide ? 0 : 1);
            Grid.SetColumn(Report, wide ? 1 : 0);
        };
    }

    /// <summary>在当前编辑器中打开助手，等待用户关闭弹窗。</summary>
    public static async Task ShowAsync(EditorViewModel editor)
    {
        AgentTools tools = new(editor);
        AgentPanel panel = new();
        panel.Connect(tools);
        panel.ConnectChat(tools);
        try
        {
            await PopupService.Show<object>(panel, tools);
        }
        finally
        {
            panel.ClearChat();
        }
    }

    private void Connect(AgentTools tools)
    {
        Func<ToolResult>? pending = null;
        AgentShell.CloseCommand = ReactiveCommand.Create(tools.RequestBack);
        CheckProject.Click += (_, _) => Run(tools.InspectProject);
        CheckSelection.Click += (_, _) => Run(tools.InspectSelection);
        CheckPhonemes.Click += (_, _) => Run(tools.InspectPhonemes);
        Grid16.Click += (_, _) => Run(() => tools.Preview(16));
        Grid32.Click += (_, _) => Run(() => tools.Preview(32));
        Legato.Click += (_, _) => Run(() => tools.Preview(0));
        CancelEdit.Click += (_, _) => Run(tools.InspectSelection);
        ConfirmEdit.Click += (_, _) =>
        {
            if (pending != null) Run(pending);
        };
        Run(tools.InspectProject, scroll: false);

        void Run(Func<ToolResult> action, bool scroll = true)
        {
            pending = null;
            ToolResult result;
            try
            {
                result = tools.IsReady ? action() : new("工程暂不可用", "请等工程准备完成后重新打开助手。");
            }
            catch (Exception)
            {
                result = new("操作未完成", "请返回编辑器检查工程和选区后重试。");
            }
            Edits.IsEnabled = tools.IsReady && tools.SelectionCount > 0;
            SelectionHint.Text = tools.SelectionCount == 0 ? "在钢琴卷帘选中音符后可修整" : $"修整选区 · 已选 {tools.SelectionCount} 个 · 先预览";
            ReportTitle.Text = result.Title;
            ReportText.Text = result.Text;
            pending = result.Apply;
            PreviewActions.IsVisible = pending != null;
            if (scroll) Dispatcher.UIThread.Post(() => ToolScroll.Offset = new Vector(0, Report.Bounds.Y), DispatcherPriority.Loaded);
        }
    }
}
