using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.NextTuning;

namespace OpenUtauMobile.NextHome;

/// <summary>桌面欢迎旋律的五个音符。只读写向导自己的示例，不加载声库或触碰当前工程。</summary>
public sealed class WelcomeScore : Control
{
    private const int Length = 2880;
    private readonly UProject project = Ustx.Create();
    private readonly UVoicePart part = new() { Duration = Length, trackNo = 0 };
    private readonly UNote[] notes;
    private readonly Color[] colors =
    [
        Color.Parse("#4486EF"), Color.Parse("#5176EF"), Color.Parse("#6963E8"),
        Color.Parse("#845DDC"), Color.Parse("#9762E6")
    ];
    private readonly IPen stroke;
    private int expression = -1;
    private double progress;
    private UCurve? pitch;

    public WelcomeScore()
    {
        project.timeAxis.BuildSegments(project);
        project.parts.Add(part);
        notes = [project.CreateNote(60, 0, 480), project.CreateNote(62, 480, 360),
            project.CreateNote(64, 840, 720), project.CreateNote(62, 1560, 360), project.CreateNote(65, 1920, 960)];
        foreach (UNote note in notes) part.notes.Add(note);
        LinearGradientBrush ink = new()
        {
            StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
            GradientStops = new GradientStops { new(colors[0], 0), new(colors[2], .48), new(colors[4], 1) }
        };
        stroke = new Pen(ink, 2.4) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        SetExpression(64);
    }

    /// <summary>固定种子，只让表现力改变演示曲线；动画帧不重复计算音高。</summary>
    internal void SetExpression(int value)
    {
        if (expression == value) return;
        expression = value;
        SmartPitch generator = new(project, part, notes, project.expressions[Ustx.PITD], new(42, expression));
        pitch = generator.Generate(CancellationToken.None).Curve;
        InvalidateVisual();
    }

    /// <summary>从左到右绘制的比例。</summary>
    internal double Progress
    {
        get => progress;
        set
        {
            progress = Math.Clamp(value, 0, 1);
            InvalidateVisual();
        }
    }

    /// <summary>在卷帘网格上叠加音符、音高偏移和指示点。</summary>
    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width, height = Bounds.Height;
        if (width < 40 || height < 30) return;
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        double left = Math.Max(12, width * .055);
        double X(double tick) => left + (width - 2 * left) * tick / Length;
        double Y(double tone) => height * (.5 - (tone - 62.5) * .112);
        Pen grid = new(new SolidColorBrush(dark ? Colors.White : Color.Parse("#385ABB"), .085));
        for (int i = 0; i <= 24; ++i)
        {
            double x = X(i * 120);
            context.DrawLine(grid, new Point(x, 0), new Point(x, height));
        }
        for (int i = 59; i < 67; ++i)
        {
            double y = Y(i - .5);
            context.DrawLine(grid, new Point(0, y), new Point(width, y));
        }
        for (int i = 0; i < notes.Length; ++i)
        {
            UNote note = notes[i];
            double amount = Math.Clamp((progress * 1.16 - (double)note.position / Length) * 5, 0, 1);
            double y = Y(note.tone) + (1 - amount) * 6;
            double h = height * .115;
            Rect rect = new(X(note.position) + 1.5, y - h / 2, Math.Max(1, X(note.duration) - left - 3), h);
            context.DrawRectangle(new SolidColorBrush(colors[i], .055 + amount * (dark ? .3 : .16)),
                new Pen(new SolidColorBrush(colors[i], .1 + amount * .35)), rect, 5, 5);
        }
        if (progress <= 0) return;
        // 在音符边界两侧平滑基准音高，再叠加以音分表示的 PITD。
        List<Point> points = new(241);
        int lastTick = (int)(progress * (Length - 1));
        int index = 0;
        for (int tick = 0; ; tick = Math.Min(lastTick, tick + 12))
        {
            while (index + 1 < notes.Length && tick >= notes[index + 1].position) ++index;
            UNote note = notes[index];
            double tone = note.tone;
            if (index > 0 && tick - note.position < 80)
                tone += (notes[index - 1].tone - note.tone) * Blend(tick - note.position);
            else if (index + 1 < notes.Length && note.End - tick < 80)
                tone += (notes[index + 1].tone - note.tone) * Blend(note.End - tick);
            points.Add(new Point(X(tick), Y(tone + (pitch?.Sample(tick) ?? 0) / 100d)));
            if (tick == lastTick) break;
        }
        if (points.Count > 1) context.DrawGeometry(null, stroke, new PolylineGeometry(points, false));
        Point tip = points[^1];
        IBrush marker = new SolidColorBrush(colors[index]);
        if (progress < 1) context.DrawLine(new Pen(marker), new Point(tip.X, 0), new Point(tip.X, height));
        context.DrawEllipse(new SolidColorBrush(colors[index], .16), null, tip, 10, 10);
        context.DrawEllipse(Brushes.White, new Pen(marker, 2.5), tip, 4, 4);
    }

    private static double Blend(int ticks) => (1 - Math.Sin(ticks * Math.PI / 160)) / 2;
}
