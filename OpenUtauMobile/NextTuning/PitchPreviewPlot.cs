using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core.Editing;

namespace OpenUtauMobile.NextTuning {
    /// <summary>绘制第一个可处理音符的实际 PITD 偏移，固定纵向比例以便对比不同力度。</summary>
    public sealed class PitchPreviewPlot : Control {
        public static readonly StyledProperty<SmartPitchPreview?> PreviewProperty =
            AvaloniaProperty.Register<PitchPreviewPlot, SmartPitchPreview?>(nameof(Preview));
        public static readonly StyledProperty<IBrush?> InkProperty =
            AvaloniaProperty.Register<PitchPreviewPlot, IBrush?>(nameof(Ink));
        public static readonly StyledProperty<IBrush?> GridInkProperty =
            AvaloniaProperty.Register<PitchPreviewPlot, IBrush?>(nameof(GridInk));

        public SmartPitchPreview? Preview { get => GetValue(PreviewProperty); set => SetValue(PreviewProperty, value); }
        public IBrush? Ink { get => GetValue(InkProperty); set => SetValue(InkProperty, value); }
        public IBrush? GridInk { get => GetValue(GridInkProperty); set => SetValue(GridInkProperty, value); }

        static PitchPreviewPlot() => AffectsRender<PitchPreviewPlot>(PreviewProperty, InkProperty, GridInkProperty);

        /// <summary>只在曲线、尺寸或主题改变时重绘，图形不占用动画定时器。</summary>
        public override void Render(DrawingContext context) {
            double width = Bounds.Width, height = Bounds.Height, mid = height / 2;
            if (width < 10 || height < 10 || Ink is not { } ink || Preview is not { Points.Count: > 1 } preview) return;
            var grid = new Pen(GridInk ?? ink, 1);
            using (context.PushOpacity(.5)) {
                for (int i = 1; i < 8; i++) {
                    double x = width * i / 8;
                    context.DrawLine(grid, new Point(x, 1), new Point(x, height - 1));
                }
                context.DrawLine(grid, new Point(0, mid * .5), new Point(width, mid * .5));
                context.DrawLine(grid, new Point(0, mid * 1.5), new Point(width, mid * 1.5));
            }
            context.DrawLine(grid, new Point(0, mid), new Point(width, mid));

            int start = preview.Points[0].Tick, span = Math.Max(1, preview.Points[^1].Tick - start);
            double scale = (mid - 4) / Math.Max(80, preview.PeakCents);
            List<Point> line = new(preview.Points.Count);
            Point peak = default;
            foreach (var (tick, cents) in preview.Points) {
                var point = new Point(4 + (width - 8) * (tick - start) / span, mid - cents * scale);
                line.Add(point);
                if (Math.Abs(cents) == preview.PeakCents) peak = point;
            }
            var stroke = new Pen(ink, 2.2) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            context.DrawGeometry(null, stroke, new PolylineGeometry(line, false));
            if (preview.PeakCents > 0) {
                using (context.PushOpacity(.15)) context.DrawEllipse(ink, null, peak, 7, 7);
                context.DrawEllipse(ink, null, peak, 3.3, 3.3);
            }
        }
    }
}
