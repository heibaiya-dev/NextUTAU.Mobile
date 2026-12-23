using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using OpenUtau.Core.Editing;

namespace OpenUtauMobile.NextTuning;

/// <summary>两张数据图共用的主题画刷、单指捕获以及键盘微调。</summary>
public abstract class SingingSurface : Control
{
    public static readonly StyledProperty<IBrush?> InkProperty =
        AvaloniaProperty.Register<SingingSurface, IBrush?>(nameof(Ink));
    public static readonly StyledProperty<IBrush?> SecondaryInkProperty =
        AvaloniaProperty.Register<SingingSurface, IBrush?>(nameof(SecondaryInk));
    public static readonly StyledProperty<IBrush?> PaperProperty =
        AvaloniaProperty.Register<SingingSurface, IBrush?>(nameof(Paper));

    public IBrush? Ink { get => GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public IBrush? SecondaryInk { get => GetValue(SecondaryInkProperty); set => SetValue(SecondaryInkProperty, value); }
    public IBrush? Paper { get => GetValue(PaperProperty); set => SetValue(PaperProperty, value); }
    protected SingingSession? Source { get; private set; }
    protected abstract Rect Plot { get; }

    private IPointer? _pointer;
    private IPointer? _pendingTap;
    private Point _pressedAt;

    static SingingSurface() =>
        AffectsRender<SingingSurface>(InkProperty, SecondaryInkProperty, PaperProperty, IsFocusedProperty);

    /// <summary>切换音符或面板关闭时释放指针，保持已记录的草稿。</summary>
    internal void SetSession(SingingSession? session)
    {
        Release();
        Source = session;
        InvalidateVisual();
    }

    private void Release()
    {
        IPointer? pointer = _pointer;
        _pointer = _pendingTap = null;
        if (pointer?.Captured == this) pointer.Capture(null);
    }

    protected static double DistanceSquared(Point a, Point b)
    {
        Vector delta = a - b;
        return delta.X * delta.X + delta.Y * delta.Y;
    }

    protected abstract bool BeginDrag(SingingSession session, Point point, bool touch);
    protected abstract void Drag(SingingSession session, Point point);
    protected virtual void Tap(SingingSession session, Point point) { }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_pointer != null || Source is not { } session ||
            (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)) return;
        if (_pendingTap != null && _pendingTap != e.Pointer)
        {
            _pendingTap = null;
            return;
        }
        _pendingTap = null;
        Point position = e.GetPosition(this);
        if (!Plot.Inflate(9).Contains(position)) return;
        _pressedAt = position;
        bool touch = e.Pointer.Type == PointerType.Touch;
        if (!BeginDrag(session, position, touch))
        {
            // 空白区域的手指滑动交给外层滚动容器，只有原地轻点才添点。
            if (touch && Plot.Contains(position)) _pendingTap = e.Pointer;
            return;
        }
        Focus();
        e.PreventGestureRecognition();
        _pointer = e.Pointer;
        _pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer == _pendingTap && DistanceSquared(e.GetPosition(this), _pressedAt) > 64)
            _pendingTap = null;
        if (e.Pointer != _pointer || Source is not { } session) return;
        e.PreventGestureRecognition();
        Drag(session, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer == _pendingTap)
        {
            _pendingTap = null;
            if (Source is { } session && DistanceSquared(e.GetPosition(this), _pressedAt) <= 64)
            {
                Focus();
                Tap(session, _pressedAt);
                e.Handled = true;
            }
        }
        else if (e.Pointer == _pointer)
        {
            e.PreventGestureRecognition();
            if (Source is { } current) Drag(current, e.GetPosition(this));
            Release();
            e.Handled = true;
        }
        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer) _pointer = null;
        if (e.Pointer == _pendingTap) _pendingTap = null;
        base.OnPointerCaptureLost(e);
    }

    protected abstract bool HandleKey(SingingSession session, Key key, int step);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Source is not { } session || _pointer != null ||
            (e.KeyModifiers & ~KeyModifiers.Shift) != 0) return;
        e.Handled = HandleKey(session, e.Key, e.KeyModifiers == KeyModifiers.Shift ? 10 : 1);
    }

    protected static (int X, int Y) Arrow(Key key, int step) => key switch
    {
        Key.Left => (-step, 0),
        Key.Right => (step, 0),
        Key.Up => (0, step),
        Key.Down => (0, -step),
        _ => (0, 0)
    };

    /// <summary>透明背景保证空白处可接收输入，聚焦时用主题色描边。</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Source == null) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        if (IsFocused && Ink != null)
        {
            using (context.PushOpacity(.65)) context.DrawRectangle(null, new Pen(Ink, 1), Plot.Inflate(6), 5, 5);
        }
    }

    /// <summary>高亮活动点。描边和实体圆心可在浅色、深色背景上区分。</summary>
    protected void Marker(DrawingContext context, Point location, double radius, bool selected)
    {
        if (Ink == null) return;
        if (selected)
        {
            using (context.PushOpacity(.2)) context.DrawEllipse(Ink, null, location, radius + 5, radius + 5);
            context.DrawEllipse(Ink, new Pen(Paper, 1.5), location, radius, radius);
            context.DrawEllipse(Paper, null, location, 2.1, 2.1);
        }
        else context.DrawEllipse(Paper, new Pen(Ink, 2), location, radius, radius);
    }
}

/// <summary>横轴是当前音符内的位置，纵轴为相对谱面音高的音分。拖动保留按下时的偏移。</summary>
public sealed class SingingPitchSurface : SingingSurface
{
    public static readonly StyledProperty<IBrush?> ManualInkProperty =
        AvaloniaProperty.Register<SingingPitchSurface, IBrush?>(nameof(ManualInk));

    public IBrush? ManualInk { get => GetValue(ManualInkProperty); set => SetValue(ManualInkProperty, value); }
    internal bool ShowManual { get; set; }
    internal int Extent { get; private set; } = 100;
    protected override Rect Plot => new(42, 12, Math.Max(1, Bounds.Width - 58), Math.Max(1, Bounds.Height - 38));

    private Vector _offset;
    private int _dragIndex;
    private IBrush? _labelInk;
    private FormattedText[] _labels = [];

    static SingingPitchSurface() => AffectsRender<SingingPitchSurface>(ManualInkProperty);

    internal void SetRange(int extent)
    {
        if (Extent == extent) return;
        Extent = extent;
        _labels = [];
        InvalidateVisual();
    }

    /// <summary>绘图、命中测试和指针回算均使用相同的时间端点。</summary>
    private Point Location(int duration, int tick, double cents)
    {
        Rect plot = Plot;
        return new Point(plot.Left + tick * plot.Width / Math.Max(1, duration - 1),
            plot.Center.Y - cents * plot.Height / (2 * Extent));
    }

    private SingingAnchor AnchorAt(int duration, Point point)
    {
        Rect plot = Plot;
        int tick = (int)Math.Round(Math.Clamp((point.X - plot.Left) / plot.Width, 0, 1) * (duration - 1));
        int cents = (int)Math.Round(Math.Clamp(2 * (plot.Center.Y - point.Y) / plot.Height, -1, 1) * Extent);
        return new SingingAnchor(tick, cents);
    }

    protected override void Tap(SingingSession session, Point point)
    {
        SingingAnchor target = AnchorAt(session.Duration, point);
        session.AddAnchor(target.Tick, target.Cents);
    }

    /// <summary>优先选择最近的可见点。触屏给手指留出比鼠标更大的命中半径。</summary>
    protected override bool BeginDrag(SingingSession session, Point point, bool touch)
    {
        double nearest = touch ? 22 * 22 : 10 * 10;
        int hit = -1;
        for (int i = 0; i < session.Anchors.Count; i++)
        {
            SingingAnchor anchor = session.Anchors[i];
            if (Math.Abs(anchor.Cents) > Extent) continue;
            double distance = DistanceSquared(point, Location(session.Duration, anchor.Tick, anchor.Cents));
            if (distance > nearest) continue;
            nearest = distance;
            hit = i;
        }
        if (hit >= 0) session.SelectAnchor(hit);
        else
        {
            if (touch || !Plot.Contains(point)) return false;
            Tap(session, point);
        }
        _dragIndex = session.SelectedAnchor;
        if ((uint)_dragIndex >= (uint)session.Anchors.Count) return false;
        SingingAnchor selected = session.Anchors[_dragIndex];
        _offset = point - Location(session.Duration, selected.Tick, selected.Cents);
        return true;
    }

    protected override void Drag(SingingSession session, Point point)
    {
        if (session.SelectedAnchor != _dragIndex || (uint)_dragIndex >= (uint)session.Anchors.Count) return;
        SingingAnchor next = AnchorAt(session.Duration, point - _offset);
        if (next == session.Anchors[_dragIndex]) return;
        session.MoveAnchor(next.Tick, next.Cents);
    }

    protected override bool HandleKey(SingingSession session, Key key, int step)
    {
        int selected = session.SelectedAnchor;
        int count = session.Anchors.Count;
        if (key == Key.Space)
        {
            // 键盘添点优先放到最宽的空白段，不碰已有约束。
            int width = -1, middle = 0;
            int spacing = OpenUtau.Core.Ustx.UCurve.interval * 2;
            for (int i = 0; i <= count; i++)
            {
                int left = i == 0 ? 0 : session.Anchors[i - 1].Tick + spacing;
                int right = i == count ? session.Duration - 1 : session.Anchors[i].Tick - spacing;
                if (right - left <= width) continue;
                width = right - left;
                middle = left + width / 2;
            }
            if (width >= 0) session.AddAnchor(middle, 0);
            return true;
        }
        if (count == 0) return false;
        switch (key)
        {
            case Key.Home: session.SelectAnchor(0); return true;
            case Key.End: session.SelectAnchor(count - 1); return true;
            case Key.PageUp: session.SelectAnchor(Math.Max(0, selected - 1)); return true;
            case Key.PageDown: session.SelectAnchor(Math.Min(count - 1, selected + 1)); return true;
            case Key.Delete:
                if (selected >= 0) session.DeleteAnchor();
                return true;
        }
        (int x, int y) = Arrow(key, step);
        if (x == 0 && y == 0) return false;
        if ((uint)selected >= (uint)count) session.SelectAnchor(0);
        else
        {
            SingingAnchor point = session.Anchors[selected];
            session.MoveAnchor(point.Tick + x, point.Cents + y);
        }
        return true;
    }

    /// <summary>仅当主题画刷或量程变化时重新排版刻度文字。</summary>
    private void DrawAxes(DrawingContext context, Rect plot, IBrush labels)
    {
        if (_labels.Length == 0 || !ReferenceEquals(_labelInk, labels))
        {
            _labelInk = labels;
            FormattedText Label(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface.Default, 11, labels);
            _labels = [Label($"+{Extent}"), Label("0"), Label($"−{Extent}"), Label("0%"), Label("50%"), Label("100%")];
        }
        for (int i = 0; i < 3; i++)
        {
            FormattedText y = _labels[i], x = _labels[3 + i];
            context.DrawText(y, new Point(plot.Left - y.Width - 7, plot.Top + (plot.Height * i - y.Height) / 2));
            context.DrawText(x, new Point(plot.Left + (plot.Width - x.Width) * i / 2, plot.Bottom + 6));
        }
        Pen grid = new(labels, 1);
        using (context.PushOpacity(.23))
        {
            for (int i = 0; i <= 8; ++i)
            {
                double x = plot.Left + plot.Width * i / 8;
                context.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
                if (i % 2 != 0 || i == 4) continue;
                double y = plot.Top + plot.Height * i / 8;
                context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            }
        }
        using (context.PushOpacity(.65))
            context.DrawLine(grid, new Point(plot.Left, plot.Center.Y), new Point(plot.Right, plot.Center.Y));
    }

    /// <summary>三条线在绘图区域裁剪。超量程数据仍保留真实值，避免贴边伪造平段。</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Source is not { } session || Ink == null || SecondaryInk == null || Bounds.Width < 86) return;
        Rect plot = Plot;
        DrawAxes(context, plot, SecondaryInk);
        IReadOnlyList<SingingSample> samples = session.Preview().Points;
        using (context.PushClip(plot))
        {
            DrawCurve(context, session.Duration, samples, new Pen(SecondaryInk, 1.4), static p => p.Original);
            DrawCurve(context, session.Duration, samples, new Pen(Ink, 2.4) { LineJoin = PenLineJoin.Round }, static p => p.Guided);
            if (ShowManual && ManualInk != null)
                DrawCurve(context, session.Duration, samples, new Pen(ManualInk, 1.3, DashStyle.Dash), static p => p.WithManual);
        }
        Point? active = null;
        for (int i = 0; i < session.Anchors.Count; i++)
        {
            SingingAnchor anchor = session.Anchors[i];
            if (Math.Abs(anchor.Cents) > Extent) continue;
            Point p = Location(session.Duration, anchor.Tick, anchor.Cents);
            if (i == session.SelectedAnchor) active = p;
            else Marker(context, p, 4.2, false);
        }
        if (active is not { } selected) return;
        using (context.PushOpacity(.55))
            context.DrawLine(new Pen(Ink, 1, DashStyle.Dash), new Point(selected.X, plot.Top), new Point(selected.X, plot.Bottom));
        Marker(context, selected, 6, true);
    }

    private void DrawCurve(DrawingContext context, int duration, IReadOnlyList<SingingSample> samples,
        Pen pen, Func<SingingSample, float> read)
    {
        if (samples.Count < 2) return;
        Rect plot = Plot;
        double dx = plot.Width / Math.Max(1, duration - 1), dy = plot.Height / (2 * Extent);
        StreamGeometry geometry = new();
        using (StreamGeometryContext path = geometry.Open())
        {
            bool connected = false;
            foreach (SingingSample sample in samples)
            {
                float cents = read(sample);
                if (!float.IsFinite(cents))
                {
                    if (connected) path.EndFigure(false);
                    connected = false;
                    continue;
                }
                Point p = new(plot.Left + sample.Tick * dx, plot.Center.Y - cents * dy);
                if (connected) path.LineTo(p);
                else path.BeginFigure(p, false);
                connected = true;
            }
            if (connected) path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}

/// <summary>单个音符的演唱平面，两轴独立，边界和中心可直接命中。</summary>
public sealed class SingingPadSurface : SingingSurface
{
    protected override Rect Plot => new(12, 12, Math.Max(1, Bounds.Width - 24), Math.Max(1, Bounds.Height - 24));

    protected override bool BeginDrag(SingingSession session, Point point, bool touch)
    {
        Drag(session, point);
        return true;
    }

    /// <summary>将每个方向映射到 [-100, 100]，画面上方对应较高力度。</summary>
    protected override void Drag(SingingSession session, Point point)
    {
        Rect plot = Plot;
        int x = (int)Math.Round(200 * Math.Clamp((point.X - plot.Center.X) / plot.Width, -.5, .5));
        int y = (int)Math.Round(200 * Math.Clamp((plot.Center.Y - point.Y) / plot.Height, -.5, .5));
        session.SetPad(x, y);
    }

    protected override bool HandleKey(SingingSession session, Key key, int step)
    {
        if (key == Key.Home)
        {
            session.SetPad(0, 0);
            return true;
        }
        (int x, int y) = Arrow(key, step);
        if (x == 0 && y == 0) return false;
        session.SetPad(Math.Clamp(session.Precision + x, -100, 100), Math.Clamp(session.Energy + y, -100, 100));
        return true;
    }

    /// <summary>圆心为中性，投影线显示两个方向各自的增减量。</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Source is not { } session || Ink == null || SecondaryInk == null || Bounds.Width < 40) return;
        Rect plot = Plot;
        Point center = plot.Center;
        Point handle = new(center.X + session.Precision * plot.Width / 200, center.Y - session.Energy * plot.Height / 200);
        Pen axes = new(SecondaryInk, 1);
        using (context.PushOpacity(.055)) context.DrawRectangle(Ink, null, plot, 7, 7);
        using (context.PushOpacity(.3))
        {
            context.DrawRectangle(null, axes, plot, 7, 7);
            for (int x = 1; x < 8; ++x)
            {
                if (x == 4) continue;
                for (int y = 1; y < 4; y += 2)
                {
                    Point dot = new(plot.Left + plot.Width * x / 8, plot.Top + plot.Height * y / 4);
                    context.DrawEllipse(SecondaryInk, null, dot, 1.25, 1.25);
                }
            }
        }
        using (context.PushOpacity(.65))
        {
            context.DrawLine(axes, new Point(plot.Left, center.Y), new Point(plot.Right, center.Y));
            context.DrawLine(axes, new Point(center.X, plot.Top), new Point(center.X, plot.Bottom));
        }
        if (session.Precision != 0 || session.Energy != 0)
        {
            Pen guide = new(Ink, 1, DashStyle.Dash);
            using (context.PushOpacity(.5))
            {
                context.DrawLine(guide, handle, new Point(center.X, handle.Y));
                context.DrawLine(guide, handle, new Point(handle.X, center.Y));
            }
            context.DrawLine(new Pen(Ink, 1.6), center, handle);
            context.DrawEllipse(Ink, null, center, 2.6, 2.6);
        }
        Marker(context, handle, 7.5, true);
    }
}
