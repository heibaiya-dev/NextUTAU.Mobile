using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using OpenUtau.Core.Editing;

namespace OpenUtauMobile.NextTuning;

/// <summary>每次只显示一个音符的草稿。所有演唱改动均由宿主在确认时统一提交。</summary>
public partial class SingingEditor : UserControl
{
    public static readonly StyledProperty<SingingSession?> SessionProperty =
        AvaloniaProperty.Register<SingingEditor, SingingSession?>(nameof(Session));

    /// <summary>宿主持有的选区草稿。卸载视图不销毁尚未提交的调整。</summary>
    public SingingSession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    private static readonly int[] Ranges = [0, 50, 100, 200, 400, 800, 1200];
    private SingingSession? _view;
    private int _shownIndex = -1;
    private bool _attached;
    private bool _syncing;

    public SingingEditor()
    {
        InitializeComponent();
        PreviousNote.Click += (_, _) =>
        {
            if (_view is { Index: > 0 } session) session.Index--;
        };
        NextNote.Click += (_, _) =>
        {
            if (_view is { } session && session.Index + 1 < session.NoteLabels.Length) session.Index++;
        };
        NotePicker.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _view is { } session && (uint)NotePicker.SelectedIndex < (uint)session.NoteLabels.Length)
                session.Index = NotePicker.SelectedIndex;
        };
        RangePicker.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _view is { } session) UpdateRange(session);
        };
        DeleteAnchorButton.Click += (_, _) => _view?.DeleteAnchor();
        ClearAnchorsButton.Click += (_, _) => _view?.ClearAnchors();
        CenterStyleButton.Click += (_, _) => _view?.SetPad(0, 0);
        LinkToneBox.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing && _view is { CanLinkTone: true } session)
                session.SetLinkTone(LinkToneBox.IsChecked == true);
        };
        CopyStyleButton.Click += (_, _) => _view?.CopyStyleToSelection();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_attached && change.Property == SessionProperty) ShowSession(Session);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ShowSession(Session);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ShowSession(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>只在可视树中订阅。切换草稿时先结束拖动，防止旧指针继续修改新音符。</summary>
    private void ShowSession(SingingSession? session)
    {
        if (ReferenceEquals(_view, session)) return;
        if (_view != null) _view.Changed -= Refresh;
        AnchorPlot.SetSession(null);
        StylePad.SetSession(null);
        _view = null;
        _shownIndex = -1;
        EditorBody.IsVisible = session != null && session.NoteLabels.Length > 0;
        if (session == null || session.NoteLabels.Length == 0)
        {
            NotePicker.ItemsSource = null;
            return;
        }

        bool zh = session.Chinese;
        PreviousNote.Content = zh ? "上一个" : "Prev";
        NextNote.Content = zh ? "下一个" : "Next";
        NotePicker.ItemsSource = session.NoteLabels;
        AutomationProperties.SetName(NotePicker, zh ? "当前音符" : "Current note");
        AutomationProperties.SetName(RangePicker, zh ? "纵轴音分范围" : "Vertical range in cents");
        RangePicker.ItemsSource = Array.ConvertAll(Ranges, range => range == 0
            ? (zh ? "自动量程" : "Auto scale") : (zh ? $"±{range} 音分" : $"±{range} ct"));
        RangePicker.SelectedIndex = 0;
        PitchHeading.Text = zh ? "音高约束" : "Pitch targets";
        Estimate.Text = zh ? "估算预览" : "Estimated preview";
        OriginalLabel.Text = zh ? "原始" : "Original";
        GuidedLabel.Text = zh ? "约束后" : "Guided";
        ManualLabel.Text = zh ? "叠加手绘" : "With edits";
        DeleteAnchorButton.Content = zh ? "删除选中点" : "Delete point";
        ClearAnchorsButton.Content = zh ? "清空本音约束" : "Clear targets";
        AutomationProperties.SetName(AnchorPlot, zh ? "当前音符的音高约束点" : "Pitch targets on this note");
        AutomationProperties.SetHelpText(AnchorPlot, zh
            ? "点按添加，拖动调整。空格键添加，翻页键选择，方向键微调，删除键移除。"
            : "Tap to add or drag a point. Space adds a point. Page Up and Page Down select it. Arrow keys move it. Delete removes it.");
        StyleHeading.Text = zh ? "二维演唱" : "Vocal expression";
        LowPrecision.Text = zh ? "自由" : "Free";
        HighPrecision.Text = zh ? "精准" : "Precise";
        LowEnergy.Text = zh ? "克制" : "Subtle";
        HighEnergy.Text = zh ? "饱满" : "Full";
        ToneLabel.Text = zh ? "联动张力和气声" : "Link tension and breath";
        CenterStyleButton.Content = zh ? "回到中心" : "Center";
        CopyStyleButton.Content = zh ? "复制风格到选区" : "Copy style to all";
        CopyStyleButton.IsVisible = session.NoteLabels.Length > 1;
        Grid.SetColumnSpan(CenterStyleButton, CopyStyleButton.IsVisible ? 1 : 2);
        AutomationProperties.SetName(StylePad, zh ? "演唱精准度与力度" : "Vocal precision and energy");
        AutomationProperties.SetHelpText(StylePad, zh
            ? "向右更精准，向上更饱满。方向键微调，按 Home 回到中心。"
            : "Move right for precision and up for energy. Use arrow keys to adjust and Home to center.");

        _view = session;
        session.Changed += Refresh;
        Refresh();
    }

    /// <summary>自动量程只在切换音符或手动选择自动时计算，防止拖动途中坐标系突变。</summary>
    private void UpdateRange(SingingSession session)
    {
        int index = RangePicker.SelectedIndex;
        if ((uint)index >= (uint)Ranges.Length) return;
        int extent = Ranges[index];
        if (extent == 0)
        {
            double peak = 80;
            foreach (SingingAnchor point in session.Anchors) peak = Math.Max(peak, Math.Abs(point.Cents));
            foreach (SingingSample sample in session.Preview().Points)
            {
                peak = Math.Max(peak, Math.Abs(sample.Original));
                peak = Math.Max(peak, Math.Abs(sample.Guided));
                peak = Math.Max(peak, Math.Abs(sample.WithManual));
            }
            extent = Ranges[^1];
            foreach (int scale in Ranges)
            {
                if (scale < peak) continue;
                extent = scale;
                break;
            }
        }
        AnchorPlot.SetRange(extent);
        UpdatePointStatus(session);
    }

    private static string Signed(int value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    /// <summary>状态和图例跟随当前音符。只在切换音符时更新选择器与量程。</summary>
    private void Refresh()
    {
        if (_view is not { } session || _syncing) return;
        _syncing = true;
        try
        {
            bool zh = session.Chinese;
            int count = session.NoteLabels.Length;
            if (_shownIndex != session.Index)
            {
                _shownIndex = session.Index;
                NotePicker.SelectedIndex = session.Index;
                PreviousNote.IsEnabled = session.Index > 0;
                NextNote.IsEnabled = session.Index + 1 < count;
                AnchorPlot.SetSession(session);
                StylePad.SetSession(session);
                Notice.Text = session.Notice;
                Notice.IsVisible = !string.IsNullOrWhiteSpace(session.Notice);
                // 手绘层与估算状态由打开时的快照决定。拖动只触发重绘，一帧内多次移动共用最后一次求解。
                SingingPreview preview = session.Preview();
                Estimate.IsVisible = preview.Estimated;
                bool manual = false;
                foreach (SingingSample sample in preview.Points)
                {
                    if (Math.Abs(sample.WithManual - sample.Guided) < .5f) continue;
                    manual = true;
                    break;
                }
                ManualLegend.IsVisible = AnchorPlot.ShowManual = manual;
                UpdateRange(session);
            }
            Scope.Text = zh ? $"单音编辑   ·   已改 {session.ChangedNotes} / {count} 个音符"
                : $"Editing one note   ·   {session.ChangedNotes} of {count} changed";
            UpdatePointStatus(session);
            StyleStatus.Text = zh ? $"精准度 {Signed(session.Precision)}   ·   力度 {Signed(session.Energy)}"
                : $"Precision {Signed(session.Precision)}   ·   Energy {Signed(session.Energy)}";
            CenterStyleButton.IsEnabled = session.Precision != 0 || session.Energy != 0;
            LinkToneBox.IsEnabled = session.CanLinkTone;
            LinkToneBox.IsChecked = session.CanLinkTone && session.LinkTone;
            ToneStatus.IsVisible = session.CanLinkTone && session.LinkTone;
            ToneStatus.Text = zh ? $"张力 {Signed(session.Tension)}   ·   气声 {Signed(session.Breath)}"
                : $"Tension {Signed(session.Tension)}   ·   Breath {Signed(session.Breath)}";
            AnchorPlot.InvalidateVisual();
            StylePad.InvalidateVisual();
        }
        finally { _syncing = false; }
    }

    /// <summary>高亮点使用实际落点读数，避免间距限制或边界裁剪造成读数与音高脱节。</summary>
    private void UpdatePointStatus(SingingSession session)
    {
        int selected = session.SelectedAnchor;
        int count = session.Anchors.Count;
        bool zh = session.Chinese;
        DeleteAnchorButton.IsEnabled = (uint)selected < (uint)count;
        ClearAnchorsButton.IsEnabled = count != 0;
        if ((uint)selected >= (uint)count)
        {
            int hiddenCount = 0;
            foreach (SingingAnchor anchor in session.Anchors)
                if (Math.Abs(anchor.Cents) > AnchorPlot.Extent) hiddenCount++;
            PointStatus.Text = hiddenCount > 0
                ? (zh ? $"{hiddenCount} 个点在量程外" : $"{hiddenCount} targets off scale")
                : (zh ? "点按添加约束点，拖动调整" : "Tap to add, drag to adjust");
            return;
        }
        SingingAnchor point = session.Anchors[selected];
        double time = point.Tick * 100d / Math.Max(1, session.Duration - 1);
        string hidden = Math.Abs(point.Cents) > AnchorPlot.Extent ? (zh ? " · 量程外" : " · Off scale") : "";
        PointStatus.Text = $"{selected + 1}/{count}  ·  {time:0.#}%  ·  {Signed(point.Cents)} " +
            (zh ? "音分" : "ct") + hidden;
    }
}
