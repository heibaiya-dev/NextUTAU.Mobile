using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenUtauMobile.NextHome;

/// <summary>首页的只读钢琴卷帘，按实际四小节时值和音高缩放，每个声部使用不同明度。</summary>
public sealed class StarterScore : Control
{
    public static readonly StyledProperty<StarterProject?> ProjectProperty =
        AvaloniaProperty.Register<StarterScore, StarterProject?>(nameof(Project));
    public static readonly StyledProperty<IBrush> NoteBrushProperty =
        AvaloniaProperty.Register<StarterScore, IBrush>(nameof(NoteBrush), Brushes.Gray);

    /// <summary>和模板创建命令使用同一份乐谱。</summary>
    public StarterProject? Project { get => GetValue(ProjectProperty); set => SetValue(ProjectProperty, value); }

    /// <summary>由首页样式注入当前主题色。</summary>
    public IBrush NoteBrush { get => GetValue(NoteBrushProperty); set => SetValue(NoteBrushProperty, value); }

    static StarterScore() => AffectsRender<StarterScore>(ProjectProperty, NoteBrushProperty);

    /// <summary>纵向保留固定音域，使两份乐谱可直接比较。</summary>
    public override void Render(DrawingContext context)
    {
        if (Project is not { } score || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double bar = Bounds.Width / 4;
        double eighth = bar / (score.Beats * 2);
        double step = Bounds.Height / 20;
        using (context.PushOpacity(0.14))
        {
            for (int i = 1; i < 4; i++)
            {
                context.FillRectangle(NoteBrush, new Rect(Math.Round(i * bar), 0, 1, Bounds.Height));
                context.FillRectangle(NoteBrush, new Rect(0, Math.Round(i * Bounds.Height / 4), Bounds.Width, 1));
            }
        }
        for (int i = 0; i < score.Voices.Length; i++)
        {
            using IDisposable opacity = context.PushOpacity(i == 0 ? 1 : 0.55);
            int position = 0;
            foreach ((int tone, int length) in score.Voices[i].Notes)
            {
                Rect note = new(position * eighth, (72 - tone) * step, Math.Max(1, length * eighth - 1), Math.Max(2, step * 1.35));
                context.DrawRectangle(NoteBrush, null, note, 1.5, 1.5);
                position += length;
            }
        }
    }
}
