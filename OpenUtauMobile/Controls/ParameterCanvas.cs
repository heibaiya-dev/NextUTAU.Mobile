using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.NextTuning;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime;
using OpenUtauMobile.Themes.OpenUtauMobile.Runtime.Resources;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Controls;

/// <summary>
/// 参数曲线与表情画布：支持普通曲线、掩码曲线以及逐音素表情参数的绘制与擦除。
/// 顶部留有安全边距避开上方分割手柄。
/// </summary>
public class ParameterCanvas : Control, ICmdSubscriber
{
    public event Action<Point>? RequestMagnifierOpen;
    public event Action<Point>? RequestMagnifierUpdate;
    public event Action? RequestMagnifierClose;

    public static readonly StyledProperty<UVoicePart?> PartProperty =
        AvaloniaProperty.Register<ParameterCanvas, UVoicePart?>(nameof(Part));

    public static readonly StyledProperty<double> TickWidthProperty =
        AvaloniaProperty.Register<ParameterCanvas, double>(nameof(TickWidth), 0.1);

    public static readonly StyledProperty<double> TickOffsetProperty =
        AvaloniaProperty.Register<ParameterCanvas, double>(nameof(TickOffset));

    public static readonly StyledProperty<string> PrimaryKeyProperty =
        AvaloniaProperty.Register<ParameterCanvas, string>(nameof(PrimaryKey), "vel");

    public static readonly StyledProperty<string> SecondaryKeyProperty =
        AvaloniaProperty.Register<ParameterCanvas, string>(nameof(SecondaryKey), string.Empty);

    public static readonly StyledProperty<bool> IsEraseModeProperty =
        AvaloniaProperty.Register<ParameterCanvas, bool>(nameof(IsEraseMode));

    /// <summary>参数画布独立的锚点开关，不切换钢琴卷帘的编辑工具。</summary>
    public static readonly StyledProperty<bool> IsAnchorModeProperty =
        AvaloniaProperty.Register<ParameterCanvas, bool>(nameof(IsAnchorMode));

    /// <summary>仅主参数为普通曲线时显示锚点入口。</summary>
    public static readonly DirectProperty<ParameterCanvas, bool> CanEditAnchorsProperty =
        AvaloniaProperty.RegisterDirect<ParameterCanvas, bool>(nameof(CanEditAnchors), canvas => canvas.CanEditAnchors);

    public static readonly DirectProperty<ParameterCanvas, bool> HasDrivenValuesProperty =
        AvaloniaProperty.RegisterDirect<ParameterCanvas, bool>(nameof(HasDrivenValues), canvas => canvas.HasDrivenValues);

    private bool _hasDrivenValues;
    private bool _pendingDrivenValues;
    private bool _drivenNoticeUpdateQueued;
    public bool HasDrivenValues
    {
        get => _hasDrivenValues;
        private set => SetAndRaise(HasDrivenValuesProperty, ref _hasDrivenValues, value);
    }

    private void UpdateDrivenNotice(bool value)
    {
        _pendingDrivenValues = value;
        if (_drivenNoticeUpdateQueued || value == HasDrivenValues) return;
        _drivenNoticeUpdateQueued = true;
        // 图例绑定会触发布局；合并到绘制结束后发布，不能在 Render 中改变布局。
        Dispatcher.UIThread.Post(() =>
        {
            _drivenNoticeUpdateQueued = false;
            HasDrivenValues = _pendingDrivenValues;
        });
    }

    public UVoicePart? Part
    {
        get => GetValue(PartProperty);
        set => SetValue(PartProperty, value);
    }

    public double TickWidth
    {
        get => GetValue(TickWidthProperty);
        set => SetValue(TickWidthProperty, value);
    }

    public double TickOffset
    {
        get => GetValue(TickOffsetProperty);
        set => SetValue(TickOffsetProperty, value);
    }

    public string PrimaryKey
    {
        get => GetValue(PrimaryKeyProperty);
        set => SetValue(PrimaryKeyProperty, value);
    }

    public string SecondaryKey
    {
        get => GetValue(SecondaryKeyProperty);
        set => SetValue(SecondaryKeyProperty, value);
    }

    public bool IsEraseMode
    {
        get => GetValue(IsEraseModeProperty);
        set => SetValue(IsEraseModeProperty, value);
    }

    /// <summary>在绘制和擦除模式下改为编辑普通曲线的控制点。</summary>
    public bool IsAnchorMode
    {
        get => GetValue(IsAnchorModeProperty);
        set => SetValue(IsAnchorModeProperty, value);
    }

    private bool _canEditAnchors;

    /// <summary>当前可见的主参数是否支持锚点编辑。</summary>
    public bool CanEditAnchors => _canEditAnchors;

    /// <summary>随分片和参数配置更新入口，离开普通曲线时恢复默认工具。</summary>
    private void UpdateAnchorAvailability()
    {
        bool available = IsVisible && Part is { } part && DocManager.Inst.Project is { } project &&
            part.trackNo >= 0 && part.trackNo < project.tracks.Count && !string.IsNullOrEmpty(PrimaryKey) &&
            project.tracks[part.trackNo].TryGetExpDescriptor(project, PrimaryKey, out UExpressionDescriptor? descriptor) &&
            descriptor is { type: UExpressionType.Curve } && descriptor.max > descriptor.min &&
            Math.Ceiling(descriptor.min) <= Math.Floor(descriptor.max);
        SetAndRaise(CanEditAnchorsProperty, ref _canEditAnchors, available);
        if (!available && IsAnchorMode) SetCurrentValue(IsAnchorModeProperty, false);
    }

    private const double TopMargin = 14.0;
    private const double BottomMargin = 6.0;

    /// <summary>一次按压只修改曲线副本，保留按下位置到实际锚点的偏移。</summary>
    private sealed record AnchorEdit(UVoicePart Part, UCurve Preview, int Index, Vector Offset, double Radius);
    private AnchorEdit? _anchorEdit;

    // 绘制与触摸交互状态
    private bool _isDrawing;
    private IPointer? _drawingDevice;
    private MouseButton _drawingButton;
    private bool _strokeErase;
    private bool EffectiveErase => _isDrawing ? _strokeErase : IsEraseMode;
    private bool _isMagnifierOpen;
    private int _lastTick;
    private float _lastValue;
    private Point? _drawingPointer;

    private readonly Geometry _pointGeometry = new EllipseGeometry(new Rect(-3.0, -3.0, 6.0, 6.0));
    private readonly Geometry _circleGeometry = new EllipseGeometry(new Rect(-4.0, -4.0, 8.0, 8.0));

    private PianoRollViewModel? _viewModel;
    private IDisposable? _renderViewSubscription;
    private PianoRollViewModel? ViewModel => _viewModel ?? (DataContext as PianoRollViewModel);

    public ParameterCanvas()
    {
        ClipToBounds = true;
        // 桌面端右键即擦除（ParameterCanvas 按下即处理右键），需屏蔽气泡到谱面网格的右键菜单。
        ContextRequested += (_, e) =>
        {
            if (ViewModel?.UseDesktopMouseInput == true)
            {
                e.Handled = true;
            }
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        EndStroke();
        base.OnDataContextChanged(e);
        if (_viewModel != null)
        {
            _viewModel.RequestInvalidateVisual -= InvalidateVisual;
        }

        _viewModel = DataContext as PianoRollViewModel;

        if (_viewModel != null)
        {
            _viewModel.RequestInvalidateVisual += InvalidateVisual;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DocManager.Inst.AddSubscriber(this);
        UpdateAnchorAvailability();
        _renderViewSubscription?.Dispose();
        _renderViewSubscription = RenderView.Inst.Observe(projection =>
        {
            if (ReferenceEquals(projection.Part, Part)) InvalidateVisual();
        });
        if (DataContext is PianoRollViewModel vm)
        {
            if (_viewModel != null)
            {
                _viewModel.RequestInvalidateVisual -= InvalidateVisual;
            }
            _viewModel = vm;
            _viewModel.RequestInvalidateVisual += InvalidateVisual;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndStroke();
        base.OnDetachedFromVisualTree(e);
        DocManager.Inst.RemoveSubscriber(this);
        _renderViewSubscription?.Dispose();
        _renderViewSubscription = null;
        UpdateDrivenNotice(false);
        if (_viewModel != null)
        {
            _viewModel.RequestInvalidateVisual -= InvalidateVisual;
            _viewModel = null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        bool targetChanged = change.Property == PartProperty || change.Property == PrimaryKeyProperty;
        bool viewportChanged = change.Property == TickWidthProperty || change.Property == TickOffsetProperty;
        if (targetChanged || change.Property == IsAnchorModeProperty ||
            (_anchorEdit != null && (viewportChanged || change.Property == BoundsProperty ||
                change.Property == IsVisibleProperty || change.Property == IsEraseModeProperty || change.Property == SecondaryKeyProperty)))
        {
            EndStroke();
        }
        if (targetChanged || change.Property == IsVisibleProperty) UpdateAnchorAvailability();
        if (targetChanged || viewportChanged || change.Property == IsAnchorModeProperty ||
            change.Property == SecondaryKeyProperty || change.Property == IsEraseModeProperty)
        {
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Part == null || Bounds.Width <= 0 || Bounds.Height <= 0 || DocManager.Inst.Project == null)
        {
            UpdateDrivenNotice(false);
            return;
        }

        IBrush bgBrush = ThemeResources.GetBrush("Sem.Color.SurfaceContainerLow");
        using (context.PushOpacity(0.6))
        {
            context.DrawRectangle(bgBrush, null, new Rect(0, 0, Bounds.Width, Bounds.Height));
        }
        UProject project = DocManager.Inst.Project;
        if (Part.trackNo < 0 || Part.trackNo >= project.tracks.Count)
        {
            UpdateDrivenNotice(false);
            return;
        }

        UTrack track = project.tracks[Part.trackNo];
        // 与音高画布共用结果发布通知；不缓存或自行计算图输出。
        _ = RenderView.Inst.Current(Part);
        bool hasDrivenValues = false;

        // 1. 绘制背景次要参数（低不透明度）
        if (!string.IsNullOrEmpty(SecondaryKey) && SecondaryKey != PrimaryKey)
        {
            if (track.TryGetExpDescriptor(project, SecondaryKey, out UExpressionDescriptor? secDesc))
            {
                using (context.PushOpacity(0.28))
                {
                    RenderExpression(context, project, track, secDesc, false);
                    hasDrivenValues |= RenderDrivenExpression(context, secDesc, false);
                }
            }
        }

        // 2. 绘制主参数
        if (!string.IsNullOrEmpty(PrimaryKey))
        {
            if (track.TryGetExpDescriptor(project, PrimaryKey, out UExpressionDescriptor? priDesc))
            {
                RenderExpression(context, project, track, priDesc, true);
                hasDrivenValues |= RenderDrivenExpression(context, priDesc, true);
            }
        }

        UpdateDrivenNotice(hasDrivenValues);

        // 3. 绘制触点光标
        if (_isDrawing && _drawingPointer.HasValue)
        {
            Point center = _drawingPointer.Value;
            IBrush haloBrush = ThemeResources.GetBrush(EffectiveErase ? "Sem.Color.Error" : "Sem.Color.Primary");
            using (context.PushOpacity(0.25))
            {
                context.DrawEllipse(haloBrush, null, center, 10.0, 10.0);
            }
            context.DrawEllipse(haloBrush, null, center, 3.5, 3.5);
        }
    }

    private void RenderExpression(
        DrawingContext context,
        UProject project,
        UTrack track,
        UExpressionDescriptor descriptor,
        bool isPrimary)
    {
        if (descriptor.max <= descriptor.min || Part == null || TickWidth <= 0)
        {
            return;
        }

        double partLeft = (Part.position - TickOffset) * TickWidth;
        double partRight = (Part.End - TickOffset) * TickWidth;
        double clipLeft = Math.Clamp(partLeft, 0, Bounds.Width);
        double clipRight = Math.Clamp(partRight, 0, Bounds.Width);
        if (clipRight <= clipLeft)
        {
            return;
        }

        using IDisposable partClip = context.PushClip(
            new Rect(clipLeft, 0, clipRight - clipLeft, Bounds.Height));

        double leftTick = TickOffset - 480;
        double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
        double canvasHeight = Bounds.Height;
        double usableHeight = Math.Max(16.0, canvasHeight - TopMargin - BottomMargin);
        double valueRange = descriptor.max - descriptor.min;

        IPen primaryEditedPen = ThemeResources.GetPen("Sem.Color.Primary", 2.0); // 已编辑的主参数
        IPen primaryDefaultPen = ThemeResources.GetPen("Sem.Color.Primary", 0.5); // 未编辑的主参数
        IPen faintPen = ThemeResources.GetPen("Sem.Color.OutlineVariant"); // 参考线
        IBrush fillBrush = isPrimary ? 
            ThemeResources.GetBrush("Sem.Color.Primary") : ThemeResources.GetBrush("Sem.Color.Secondary");

        if (descriptor.type == UExpressionType.MaskedCurve)
        {
            RenderMaskedCurve(context, descriptor, usableHeight, isPrimary);
            return;
        }

        // ── 曲线类型 ─────────────────────────────────────────────────────────
        if (descriptor.type == UExpressionType.Curve)
        {
            UCurve? curve = Part.curves.FirstOrDefault(c => c.descriptor == descriptor || c.abbr == descriptor.abbr);
            double defaultHeight = Math.Round(TopMargin + usableHeight * (1.0 - (descriptor.defaultValue - descriptor.min) / valueRange));
            double partStartX = (Part.position - TickOffset) * TickWidth;
            double partEndX = (Part.End - TickOffset) * TickWidth;

            if (curve != null)
            {
                RenderRealCurve(context, curve, usableHeight, isPrimary);
            }
            // 只替换主曲线的可编辑点列；实参仍从原曲线读取。
            if (isPrimary && _anchorEdit != null) curve = _anchorEdit.Preview;

            // 仅正在编辑的参数绘制默认值参考基线
            if (isPrimary)
            {
                context.DrawLine(faintPen, new Point(partStartX, defaultHeight), new Point(partEndX, defaultHeight));
            }

            // 没有任何编辑
            if (curve == null || curve.xs.Count == 0)
            {
                context.DrawLine(primaryDefaultPen, new Point(partStartX, defaultHeight), new Point(partEndX, defaultHeight));
                return;
            }

            double leftPartTick = Math.Max(0, leftTick - Part.position);
            double rightPartTick = Math.Min(Part.duration, rightTick - Part.position);
            int lTick = (int)Math.Floor(leftPartTick / 5) * 5; // 分片内屏幕左边界
            int rTick = (int)Math.Ceiling(rightPartTick / 5) * 5; // 分片内屏幕右边界

            int index = curve.xs.BinarySearch(lTick); // 运气很好，屏幕左边缘恰好有一个点
            if (index < 0)
            {
                index = ~index; // 得到第一个大于 lTick 的曲线点索引
                if (index == 0) // 补充从屏幕左侧至第一个点的默认值线
                {
                    double firstCurveX = Math.Clamp(
                        (Part.position + curve.xs[0] - TickOffset) * TickWidth,
                        partStartX,
                        partEndX);
                    context.DrawLine(
                        primaryDefaultPen,
                        new Point(partStartX, defaultHeight),
                        new Point(firstCurveX, defaultHeight));
                }
            }
            index = Math.Max(0, index - 1); // 向前移动一个其实索引，确保横跨左边界的曲线段也能被绘制

            while (index < curve.xs.Count - 1)
            {
                float tick1 = index < 0 ? lTick : curve.xs[index];
                float val1 = index < 0 ? descriptor.defaultValue : curve.ys[index];
                double x1 = (Part.position + tick1 - TickOffset) * TickWidth;
                double y1 = TopMargin + usableHeight * (1.0 - (val1 - descriptor.min) / valueRange);

                float tick2 = index == curve.xs.Count - 1 ? 
                    rTick : curve.xs[index + 1];
                float val2 = index == curve.xs.Count - 1 ? 
                    descriptor.defaultValue : curve.ys[index + 1];
                double x2 = (Part.position + tick2 - TickOffset) * TickWidth;
                double y2 = TopMargin + usableHeight * (1.0 - (val2 - descriptor.min) / valueRange);
                
                bool overridden = curve.ys[index] != descriptor.defaultValue || curve.ys[index + 1] != descriptor.defaultValue; // 是否是默认值

                context.DrawLine(overridden ? primaryEditedPen : primaryDefaultPen, new Point(x1, y1), new Point(x2, y2));

                index++;
                if (tick2 >= rTick) // 剪枝
                {
                    break;
                }
            }

            // 绘制曲线末端的默认值延伸线
            if (curve.xs[^1] < rTick)
            {
                double lastCurveX = Math.Clamp(
                    (Part.position + curve.xs[^1] - TickOffset) * TickWidth,
                    partStartX,
                    partEndX);
                context.DrawLine(
                    primaryDefaultPen,
                    new Point(lastCurveX, defaultHeight),
                    new Point(partEndX, defaultHeight));
            }

            if (isPrimary && IsAnchorMode)
            {
                (int start, int end) = AnchorRange(Part, curve, 0, Bounds.Width);
                IBrush center = ThemeResources.GetBrush("Sem.Color.SurfaceContainerLow");
                for (int i = start; i < end; i++)
                {
                    context.DrawEllipse(center, primaryEditedPen, AnchorPoint(Part, descriptor, curve, i), 3.5, 3.5);
                }
            }
            return;
        }

        // ── 数值与选项类型（逐音素显示） ──────────────────────────────────────────
        double optionHeight = descriptor.type == UExpressionType.Options && descriptor.options != null && descriptor.options.Length > 0
            ? usableHeight / descriptor.options.Length
            : 0;

        foreach (UPhoneme phoneme in Part.phonemes)
        {
            if (phoneme.Parent == null || phoneme.Error)
            {
                continue;
            }

            double phonemeAbsStart = Part.position + phoneme.position;
            double phonemeAbsEnd = Part.position + phoneme.End;

            if (phonemeAbsEnd < leftTick || phonemeAbsStart > rightTick)
            {
                continue;
            }

            double x1 = (phonemeAbsStart - TickOffset) * TickWidth;
            double x2 = (phonemeAbsEnd - TickOffset) * TickWidth;
            (float value, bool overridden) = phoneme.GetExpression(project, track, descriptor.abbr);

            if (descriptor.type == UExpressionType.Numerical)
            {
                double valY = Math.Round(TopMargin + usableHeight * (1.0 - (value - descriptor.min) / valueRange));
                double zeroY = Math.Round(TopMargin + usableHeight * (1.0 - (0f - descriptor.min) / valueRange));

                context.DrawLine(primaryEditedPen, new Point(x1 + 0.5, zeroY), new Point(x1 + 0.5, valY));
                context.DrawLine(primaryEditedPen, new Point(x1, valY), new Point(Math.Max(x1 + 4.0, x2 - 2.0), valY));

                using (context.PushTransform(Matrix.CreateTranslation(x1 + 0.5, valY)))
                {
                    context.DrawGeometry(overridden ? fillBrush : Brushes.Transparent, primaryEditedPen, _pointGeometry);
                }
            }
            else if (descriptor.type == UExpressionType.Options && descriptor.options != null)
            {
                for (int i = 0; i < descriptor.options.Length; i++)
                {
                    double y = TopMargin + optionHeight * (descriptor.options.Length - 1 - i + 0.5);
                    using (context.PushTransform(Matrix.CreateTranslation(x1 + 6.0, y)))
                    {
                        if ((int)value == i)
                        {
                            context.DrawGeometry(overridden ? fillBrush : Brushes.Transparent, primaryEditedPen, _circleGeometry);
                        }
                        else
                        {
                            context.DrawGeometry(null, faintPen, _circleGeometry);
                        }
                    }
                }
            }
        }

        // 绘制选项文字标签
        if (descriptor.type == UExpressionType.Options && descriptor.options != null && isPrimary)
        {
            IBrush labelBrush = ThemeResources.GetBrush("Sem.Color.OnSurfaceVariant");
            for (int i = 0; i < descriptor.options.Length; i++)
            {
                string optionName = descriptor.options[i];
                if (string.IsNullOrEmpty(optionName))
                {
                    optionName = $"[{i}]";
                }
                TextLayout textLayout = TextLayoutCache.Get(optionName, labelBrush, 10, false);
                double y = TopMargin + optionHeight * (descriptor.options.Length - 1 - i + 0.5) - textLayout.Height * 0.5;
                using (context.PushTransform(Matrix.CreateTranslation(6.0, y)))
                {
                    textLayout.Draw(context, new Point(0, 0));
                }
            }
        }
    }

    private bool RenderDrivenExpression(DrawingContext context, UExpressionDescriptor descriptor, bool isPrimary)
    {
        if (Part == null || TickWidth <= 0 || descriptor.max <= descriptor.min
            || descriptor.type is not (UExpressionType.Curve or UExpressionType.Numerical)) return false;

        double clipLeft = Math.Clamp((Part.position - TickOffset) * TickWidth, 0, Bounds.Width);
        double clipRight = Math.Clamp((Part.End - TickOffset) * TickWidth, 0, Bounds.Width);
        if (clipRight <= clipLeft) return false;
        using IDisposable clip = context.PushClip(new Rect(clipLeft, 0, clipRight - clipLeft, Bounds.Height));
        double leftTick = TickOffset - Part.position;
        double rightTick = leftTick + Bounds.Width / TickWidth;
        double usableHeight = Math.Max(16.0, Bounds.Height - TopMargin - BottomMargin);
        double Y(float value) => TopMargin + usableHeight * (1 - (value - descriptor.min) / (descriptor.max - descriptor.min));
        double X(double tick) => (Part.position + tick - TickOffset) * TickWidth;
        Pen pen = new(ThemeResources.GetBrush(isPrimary ? "Sem.Color.Tertiary" : "Sem.Color.Secondary"),
            1.5, new DashStyle(new double[] { 3, 2 }, 0));
        bool drawn = false;
        lock (Part)
        {
            if (descriptor.type == UExpressionType.Curve)
            {
                foreach (RenderPhrase phrase in Part.renderPhrases)
                {
                    if (phrase.drivenCurves == null || !phrase.drivenCurves.TryGetValue(descriptor.abbr, out float[]? values)
                        || values.Length == 0 || phrase.position - Part.position > rightTick
                        || phrase.end - Part.position < leftTick) continue;
                    int start = phrase.position - phrase.leading - Part.position;
                    int first = (int)Math.Clamp(Math.Floor((leftTick - start) / 5), 0, values.Length);
                    int last = (int)Math.Clamp(Math.Ceiling((rightTick - start) / 5) + 1, 0, values.Length);
                    if (first >= last) continue;
                    // 每个乐句独立成线，不能跨越乐句之间的空白。
                    StreamGeometry geometry = new();
                    using (StreamGeometryContext path = geometry.Open())
                    {
                        path.BeginFigure(new Point(X(start + first * 5), Y(values[first])), false);
                        for (int i = first + 1; i < last; i++) path.LineTo(new Point(X(start + i * 5), Y(values[i])));
                        path.EndFigure(false);
                    }
                    context.DrawGeometry(null, pen, geometry);
                    drawn = true;
                }
            }
            else
            {
                // 与桌面一致，按分片内音素位置匹配图计算结果和可编辑音素。
                Dictionary<int, float> values = [];
                foreach (RenderPhrase phrase in Part.renderPhrases)
                foreach (RenderPhone phone in phrase.phones)
                {
                    if (phone.drivenExpressions != null && phone.drivenExpressions.TryGetValue(descriptor.abbr, out float value))
                        values[phrase.position - Part.position + phone.position] = value;
                }
                foreach (UPhoneme phoneme in Part.phonemes)
                {
                    if (phoneme.Parent == null || phoneme.Error || phoneme.End < leftTick || phoneme.position > rightTick
                        || !values.TryGetValue(phoneme.position, out float value)) continue;
                    double y = Y(value);
                    context.DrawLine(pen, new Point(X(phoneme.position), y), new Point(X(phoneme.End), y));
                    drawn = true;
                }
            }
        }
        return drawn;
    }

    private void RenderMaskedCurve(DrawingContext context, UExpressionDescriptor descriptor, double usableHeight, bool isPrimary)
    {
        UMaskedCurve? curve = Part?.maskedCurves.FirstOrDefault(c => c.abbr == descriptor.abbr);
        if (curve == null || Part == null) return;

        double leftTick = TickOffset - Part.position;
        double rightTick = leftTick + Bounds.Width / TickWidth;
        IPen pen = ThemeResources.GetPen(isPrimary ? "Sem.Color.Primary" : "Sem.Color.Secondary", 2.0);
        // 覆盖段按时间排列且互不相交，直接定位第一个可能可见的段。
        int lo = 0, hi = curve.runs.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (curve.runs[mid].End < leftTick) lo = mid + 1;
            else hi = mid;
        }
        for (int r = lo; r < curve.runs.Count; r++)
        {
            UMaskedRun run = curve.runs[r];
            if (run.x > rightTick) break;
            if (run.ys.Length == 0 || run.End < leftTick) continue;
            int first = (int)Math.Clamp(Math.Floor((leftTick - run.x) / UMaskedCurve.interval), 0, run.ys.Length - 1);
            int last = (int)Math.Clamp(Math.Ceiling((rightTick - run.x) / UMaskedCurve.interval), 0, run.ys.Length - 1);
            StreamGeometry geometry = new();
            using (StreamGeometryContext path = geometry.Open())
            {
                Point At(int i) => new((Part.position + run.x + i * UMaskedCurve.interval - TickOffset) * TickWidth,
                    TopMargin + usableHeight * (1 - (run.ys[i] - descriptor.min) / (descriptor.max - descriptor.min)));
                Point start = At(first);
                path.BeginFigure(start, false);
                for (int i = first + 1; i <= last; i++) path.LineTo(At(i));
                // 单个采样点也可见；每段单独绘制，不跨空白连线。
                if (first == last) path.LineTo(start + new Vector(1, 0));
                path.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
        }
    }

    private void RenderRealCurve(DrawingContext context, UCurve curve, double usableHeight, bool isPrimary)
    {
        if (Part == null || curve.realXs.Count < 2 || curve.realXs.Count != curve.realYs.Count)
        {
            return;
        }

        // 实参使用分片内的时间坐标，数值按桌面端约定的 0–1000 映射。
        double leftTick = TickOffset - Part.position;
        double rightTick = leftTick + Bounds.Width / TickWidth;
        int startIndex = curve.realXs.BinarySearch((int)Math.Floor(leftTick));
        startIndex = Math.Max(0, (startIndex < 0 ? ~startIndex : startIndex) - 1);
        int endIndex = curve.realXs.BinarySearch((int)Math.Ceiling(rightTick));
        endIndex = Math.Min(curve.realXs.Count, (endIndex < 0 ? ~endIndex : endIndex) + 1);

        Color color = ThemeResources.GetColor(isPrimary ? "Sem.Color.Primary" : "Sem.Color.Secondary");
        LinearGradientBrush brush = new()
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromArgb(128, color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1),
            },
        };
        double bottom = TopMargin + usableHeight;
        int offset = startIndex;
        while (offset < endIndex)
        {
            // 负值标记不同语句之间的断点，填充不能跨过这些空隙。
            while (offset < endIndex && curve.realYs[offset] < 0)
            {
                offset++;
            }
            int start = offset;
            while (offset < endIndex && curve.realYs[offset] >= 0)
            {
                offset++;
            }
            if (offset - start < 2)
            {
                continue;
            }

            StreamGeometry geometry = new();
            using (StreamGeometryContext path = geometry.Open())
            {
                double firstX = (Part.position + curve.realXs[start] - TickOffset) * TickWidth;
                path.BeginFigure(new Point(firstX, bottom), true);
                for (int i = start; i < offset; i++)
                {
                    double x = (Part.position + curve.realXs[i] - TickOffset) * TickWidth;
                    double y = TopMargin + usableHeight * (1 - curve.realYs[i] / 1000.0);
                    path.LineTo(new Point(x, y));
                }
                double lastX = (Part.position + curve.realXs[offset - 1] - TickOffset) * TickWidth;
                path.LineTo(new Point(lastX, bottom));
                path.EndFigure(true);
            }
            context.DrawGeometry(brush, null, geometry);
        }
    }

    /// <summary>二分定位当前分片与屏幕横向区间相交的点，返回左闭右开的索引范围。</summary>
    private (int Start, int End) AnchorRange(UVoicePart part, UCurve curve, double left, double right)
    {
        double origin = TickOffset - part.position;
        double first = Math.Max(0, origin + Math.Max(0, left) / TickWidth);
        double last = Math.Min(part.duration, origin + Math.Min(Bounds.Width, right) / TickWidth);
        if (first > last) return (0, 0);
        int start = curve.xs.BinarySearch((int)Math.Ceiling(first));
        int end = curve.xs.BinarySearch((int)Math.Floor(last));
        return (start < 0 ? ~start : start, end < 0 ? ~end : end + 1);
    }

    /// <summary>绘制、命中测试和拖动光标共用主曲线的坐标映射。</summary>
    private Point AnchorPoint(UVoicePart part, UExpressionDescriptor descriptor, UCurve curve, int index)
    {
        double height = Math.Max(16.0, Bounds.Height - TopMargin - BottomMargin);
        double ratio = (curve.ys[index] - descriptor.min) / (double)(descriptor.max - descriptor.min);
        return new Point((part.position + curve.xs[index] - TickOffset) * TickWidth, TopMargin + height * (1 - ratio));
    }

    /// <summary>按最近的分片内整数刻度定位，避免往返转换后锚点左移。</summary>
    private int AnchorTick(UVoicePart part, double x) =>
        (int)Math.Clamp(Math.Round(x / TickWidth + TickOffset - part.position), 0, part.duration);

    /// <summary>普通曲线的锚点值必须落在参数范围内且为整数。</summary>
    private int AnchorValue(UExpressionDescriptor descriptor, double y) =>
        Math.Clamp((int)CalculateValueFromY(y, descriptor), (int)Math.Ceiling(descriptor.min), (int)Math.Floor(descriptor.max));

    /// <summary>在触点附近选取最近的锚点；擦除未命中时不创建副本，也不回退到手绘擦除。</summary>
    private AnchorEdit? BeginAnchorEdit(UVoicePart part, UExpressionDescriptor descriptor, Point pos, bool erase, double radius)
    {
        UCurve? source = part.curves.Find(curve => curve.abbr == descriptor.abbr);
        int index = -1;
        Vector offset = default;
        if (source != null)
        {
            (int start, int end) = AnchorRange(part, source, pos.X - radius, pos.X + radius);
            double nearest = radius * radius;
            for (int i = start; i < end; i++)
            {
                Point candidate = AnchorPoint(part, descriptor, source, i);
                Vector delta = new(candidate.X - pos.X, candidate.Y - pos.Y);
                double distance = delta.X * delta.X + delta.Y * delta.Y;
                if (distance > nearest) continue;
                nearest = distance;
                index = i;
                offset = delta;
            }
        }
        if (erase && index < 0) return null;

        UCurve preview = source?.Clone() ?? new UCurve(descriptor);
        if (erase)
        {
            preview.xs.RemoveAt(index);
            preview.ys.RemoveAt(index);
        }
        else if (index < 0)
        {
            int tick = AnchorTick(part, pos.X);
            int value = AnchorValue(descriptor, pos.Y);
            index = preview.xs.BinarySearch(tick);
            if (index < 0)
            {
                index = ~index;
                preview.xs.Insert(index, tick);
                preview.ys.Insert(index, value);
            }
            else
            {
                // 纵向离原点较远但落在同一刻度，只更新原点的值。
                preview.ys[index] = value;
            }
        }
        return new AnchorEdit(part, preview, index, offset, radius);
    }

    /// <summary>拖动始终基于按下时的偏移，邻点之间即便只剩一个刻度也允许纵向调整。</summary>
    private void MoveAnchor(AnchorEdit edit, Point pos)
    {
        Point center = pos + edit.Offset;
        if (_strokeErase)
        {
            // 擦除只接受点按，拖离原点就撤销删除预览。
            if (_drawingPointer is { } hit)
            {
                Vector delta = new(center.X - hit.X, center.Y - hit.Y);
                if (delta.Length > edit.Radius) EndStroke();
            }
            return;
        }
        UCurve curve = edit.Preview;
        int index = edit.Index;
        int min = index == 0 ? 0 : Math.Max(0, curve.xs[index - 1] + 1);
        int max = index == curve.xs.Count - 1 ? edit.Part.duration : Math.Min(edit.Part.duration, curve.xs[index + 1] - 1);
        if (min > max) return;
        int tick = Math.Clamp(AnchorTick(edit.Part, center.X), min, max);
        int value = AnchorValue(curve.descriptor, center.Y);
        if (curve.xs[index] == tick && curve.ys[index] == value) return;
        curve.xs[index] = tick;
        curve.ys[index] = value;
        Point point = AnchorPoint(edit.Part, curve.descriptor, curve, index);
        _drawingPointer = point;
        RequestMagnifierUpdate?.Invoke(point);
        UpdateEditingTip(curve.descriptor, edit.Part.position + tick, value);
        InvalidateVisual();
    }

    /// <summary>只有正常释放且点列发生变化才创建撤销组，整个手势仅提交一次。</summary>
    private void CommitAnchor(AnchorEdit edit)
    {
        if (!IsAnchorMode || !CanEditAnchors || Part != edit.Part || PrimaryKey != edit.Preview.abbr) return;
        UCurve? source = edit.Part.curves.Find(curve => curve.abbr == edit.Preview.abbr);
        if (TuningCurves.Same(source, edit.Preview)) return;
        DocManager.Inst.StartUndoGroup(deferValidate: true);
        try
        {
            DocManager.Inst.ExecuteCmd(new ReplaceTuningCurveCommand(edit.Part, edit.Preview));
        }
        finally
        {
            DocManager.Inst.EndUndoGroup();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_isDrawing) { e.Handled = true; return; }
        PointerPointProperties buttons = e.GetCurrentPoint(this).Properties;
        bool right = e.Pointer.Type == PointerType.Mouse && buttons.PointerUpdateKind == PointerUpdateKind.RightButtonPressed;
        if (e.Pointer.Type == PointerType.Mouse && !right && buttons.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (Part == null || DocManager.Inst.Project == null || string.IsNullOrEmpty(PrimaryKey))
        {
            return;
        }

        UProject project = DocManager.Inst.Project;
        if (Part.trackNo < 0 || Part.trackNo >= project.tracks.Count)
        {
            return;
        }

        UTrack track = project.tracks[Part.trackNo];
        if (!track.TryGetExpDescriptor(project, PrimaryKey, out UExpressionDescriptor? descriptor) || descriptor == null)
        {
            return;
        }

        Point pos = e.GetPosition(this);
        if (!TryGetPartTick(pos.X, false, out int tick))
        {
            return;
        }

        bool erase = right || IsEraseMode;
        if (IsAnchorMode && descriptor.type == UExpressionType.Curve)
        {
            e.Handled = true;
            if (!CanEditAnchors) return;
            double radius = e.Pointer.Type == PointerType.Mouse ? 8 : 14;
            _anchorEdit = BeginAnchorEdit(Part, descriptor, pos, erase, radius);
            if (_anchorEdit == null) return;
            pos += _anchorEdit.Offset;
        }

        _isDrawing = true;
        _drawingDevice = e.Pointer;
        _drawingButton = right ? MouseButton.Right : MouseButton.Left;
        _strokeErase = erase;
        _drawingPointer = pos;
        e.Pointer.Capture(this);
        if (!_isDrawing) return;
        if (_anchorEdit != null)
        {
            _isMagnifierOpen = true;
            RequestMagnifierOpen?.Invoke(pos);
            UpdateEditingTip(descriptor, tick, CalculateValueFromY(pos.Y, descriptor));
            InvalidateVisual();
            return;
        }

        // 连续绘制和擦除共享一次校验，避免每个指针采样都重建声部。
        DocManager.Inst.StartUndoGroup(deferValidate: true);

        float value = CalculateValueFromY(pos.Y, descriptor);

        _lastTick = tick;
        _lastValue = value;

        if (descriptor.type is UExpressionType.Curve or UExpressionType.MaskedCurve)
        {
            _isMagnifierOpen = true;
            RequestMagnifierOpen?.Invoke(pos);
        }

        ApplyEditAt(project, track, descriptor, tick, value, tick, value);
        UpdateEditingTip(descriptor, tick, value);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDrawing || e.Pointer != _drawingDevice || Part == null || DocManager.Inst.Project == null || string.IsNullOrEmpty(PrimaryKey))
        {
            return;
        }
        if (_anchorEdit != null)
        {
            MoveAnchor(_anchorEdit, e.GetPosition(this));
            e.Handled = true;
            return;
        }

        UProject project = DocManager.Inst.Project;
        if (Part.trackNo < 0 || Part.trackNo >= project.tracks.Count)
        {
            return;
        }

        UTrack track = project.tracks[Part.trackNo];
        if (!track.TryGetExpDescriptor(project, PrimaryKey, out UExpressionDescriptor? descriptor) || descriptor == null)
        {
            return;
        }

        Point pos = e.GetPosition(this);
        _drawingPointer = pos;
        if (_isMagnifierOpen)
        {
            RequestMagnifierUpdate?.Invoke(pos);
        }

        if (!TryGetPartTick(pos.X, true, out int tick))
        {
            return;
        }

        float value = CalculateValueFromY(pos.Y, descriptor);

        ApplyEditAt(project, track, descriptor, tick, value, _lastTick, _lastValue);
        UpdateEditingTip(descriptor, tick, value);

        _lastTick = tick;
        _lastValue = value;

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDrawing || e.Pointer != _drawingDevice) return;
        PointerUpdateKind kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (e.Pointer.Type == PointerType.Mouse && kind != (_drawingButton == MouseButton.Right
                ? PointerUpdateKind.RightButtonReleased : PointerUpdateKind.LeftButtonReleased)) return;
        if (_anchorEdit != null) MoveAnchor(_anchorEdit, e.GetPosition(this));
        EndStroke(commitAnchor: true);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drawingDevice == e.Pointer) EndStroke();
    }

    private void EndStroke(bool commitAnchor = false)
    {
        if (!_isDrawing) return;
        _isDrawing = false;
        _drawingPointer = null;
        IPointer? pointer = _drawingDevice;
        _drawingDevice = null;
        AnchorEdit? anchor = _anchorEdit;
        _anchorEdit = null;
        if (anchor == null) DocManager.Inst.EndUndoGroup();
        if (pointer?.Captured == this) pointer.Capture(null);
        if (ViewModel != null) ViewModel.EditingTip = string.Empty;
        CloseMagnifier();
        InvalidateVisual();
        if (commitAnchor && anchor != null) CommitAnchor(anchor);
    }

    private void CloseMagnifier()
    {
        if (!_isMagnifierOpen)
        {
            return;
        }

        _isMagnifierOpen = false;
        RequestMagnifierClose?.Invoke();
    }

    private void UpdateEditingTip(UExpressionDescriptor descriptor, int tick, float value)
    {
        if (ViewModel == null)
        {
            return;
        }

        if (descriptor.type == UExpressionType.MaskedCurve)
        {
            ViewModel.EditingTip = $"{descriptor.name}: {(EffectiveErase ? L.S("PhonemePanel.Param.ClearValue") : value.ToString("0.##"))}";
            return;
        }

        if (descriptor.type == UExpressionType.Curve)
        {
            if (EffectiveErase)
            {
                ViewModel.EditingTip = _anchorEdit != null
                    ? $"{descriptor.name}: {L.S("PhonemePanel.Mode.Erase")}"
                    : $"{descriptor.name}: Erase (Default: {descriptor.defaultValue:F0})";
            }
            else
            {
                ViewModel.EditingTip = $"{descriptor.name}: {value:+0;-0;0}";
            }
            return;
        }

        UPhoneme? phoneme = FindPhonemeAtTick(tick);
        string phonemePrefix = phoneme != null
            ? $"[{(string.IsNullOrEmpty(phoneme.phonemeMapped) ? phoneme.phoneme : phoneme.phonemeMapped)}] "
            : string.Empty;

        if (descriptor.type == UExpressionType.Numerical)
        {
            if (EffectiveErase)
            {
                ViewModel.EditingTip = $"{phonemePrefix}{descriptor.name}: Reset (Default: {descriptor.defaultValue:F0})";
            }
            else
            {
                ViewModel.EditingTip = $"{phonemePrefix}{descriptor.name}: {value}";
            }
        }
        else if (descriptor.type == UExpressionType.Options)
        {
            string optName = (descriptor.options != null && value >= 0 && value < descriptor.options.Length)
                ? descriptor.options[(int)value]
                : value.ToString();
            if (EffectiveErase)
            {
                ViewModel.EditingTip = $"{phonemePrefix}{descriptor.name}: Reset";
            }
            else
            {
                ViewModel.EditingTip = $"{phonemePrefix}{descriptor.name}: {optName}";
            }
        }
    }

    private UPhoneme? FindPhonemeAtTick(int tick)
    {
        if (Part == null)
        {
            return null;
        }

        double partRelativeTick = tick - Part.position;
        foreach (UPhoneme phoneme in Part.phonemes)
        {
            if (partRelativeTick >= phoneme.position && partRelativeTick <= phoneme.End)
            {
                return phoneme;
            }
        }

        return null;
    }

    private float CalculateValueFromY(double y, UExpressionDescriptor descriptor)
    {
        double usableHeight = Math.Max(16.0, Bounds.Height - TopMargin - BottomMargin);
        if (descriptor.type == UExpressionType.Options && descriptor.options != null && descriptor.options.Length > 0)
        {
            double optionHeight = usableHeight / descriptor.options.Length;
            int optionIndex = descriptor.options.Length - 1 - (int)Math.Clamp(Math.Floor((y - TopMargin) / optionHeight), 0, descriptor.options.Length - 1);
            return optionIndex;
        }

        double ratio = Math.Clamp(1.0 - (y - TopMargin) / usableHeight, 0.0, 1.0);
        float val = descriptor.min + (float)(ratio * (descriptor.max - descriptor.min));
        // 掩码曲线保存浮点值；擦除时由清除命令删除取值，不写默认值。
        if (descriptor.type == UExpressionType.MaskedCurve) return val;
        if (EffectiveErase)
        {
            return (int)descriptor.defaultValue;
        }
        return (int)Math.Round(val);
    }

    private bool TryGetPartTick(double x, bool clampToPart, out int tick)
    {
        tick = 0;
        if (Part == null || TickWidth <= 0)
        {
            return false;
        }

        double absoluteTick = x / TickWidth + TickOffset;
        if (!clampToPart && (absoluteTick < Part.position || absoluteTick > Part.End))
        {
            return false;
        }

        tick = (int)Math.Clamp(absoluteTick, Part.position, Part.End);
        return true;
    }

    private void ApplyEditAt(
        UProject project,
        UTrack track,
        UExpressionDescriptor descriptor,
        int tick,
        float value,
        int lastTick,
        float lastValue)
    {
        if (Part == null)
        {
            return;
        }

        if (descriptor.type == UExpressionType.MaskedCurve)
        {
            int partTick = tick - Part.position;
            int lastPartTick = lastTick - Part.position;
            DocManager.Inst.ExecuteCmd(EffectiveErase
                ? new ClearMaskedCurveCommand(Part, descriptor.abbr, lastPartTick, partTick)
                : new SetMaskedCurveCommand(Part, descriptor.abbr, lastPartTick, lastValue, partTick, value));
            return;
        }

        if (descriptor.type == UExpressionType.Curve)
        {
            int targetVal = EffectiveErase ? (int)descriptor.defaultValue : (int)value;
            int targetLastVal = EffectiveErase ? (int)descriptor.defaultValue : (int)lastValue;
            int partTick = Math.Clamp(tick - Part.position, 0, Part.duration);
            int lastPartTick = Math.Clamp(lastTick - Part.position, 0, Part.duration);
            if (descriptor.abbr == OpenUtau.Core.Format.Ustx.PITD)
            {
                DocManager.Inst.DrawPitchDeviation(Part, partTick, targetVal, lastPartTick, targetLastVal);
            }
            else
            {
                DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                    project, Part, descriptor.abbr, partTick, targetVal, lastPartTick, targetLastVal));
            }
            return;
        }

        // 数值或选项：找到触摸点对应的音素
        double partRelativeTick = tick - Part.position;
        foreach (UPhoneme phoneme in Part.phonemes)
        {
            if (partRelativeTick >= phoneme.position && partRelativeTick <= phoneme.End)
            {
                float? newVal = EffectiveErase ? null : (float?)value;
                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(project, track, Part, phoneme, descriptor.abbr, newVal));
                break;
            }
        }
    }

    public void OnNext(UCommand cmd, bool isUndo)
    {
        switch (cmd)
        {
            case ConfigureExpressionsCommand:
            case PartCommand:
            case TrackCommand:
            case LoadProjectNotification:
                if (cmd is ConfigureExpressionsCommand || _anchorEdit != null) EndStroke();
                UpdateAnchorAvailability();
                InvalidateVisual();
                break;
            case NoteCommand:
            case SetCurveCommand:
            case SetExpressionGraphsCommand:
            case ExpCommand:
                // 外部编辑或撤销可能已替换曲线，不能再用旧副本覆盖。
                if (_anchorEdit != null) EndStroke();
                InvalidateVisual();
                break;
            case RealCurvesUpdatedNotification updated when updated.part == Part:
            case RealCurveCoverageNotification coverage when coverage.part == Part:
            case PhonemizedNotification:
                InvalidateVisual();
                break;
        }
    }
}
