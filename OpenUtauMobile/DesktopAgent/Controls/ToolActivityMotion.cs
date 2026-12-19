using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Views;

namespace OpenUtau.App.Controls {
    static class ToolActivityMotion {
        public const double FoldMs = 280;
        public const double ArrivalMs = 260;
        public const double ArrivalOffset = 3;
        // Matches Marcel SSH's toolGroupReveal / toolCallSummary easing.
        public static readonly Easing Ease = new SplineEasing(.22, 1, .36, 1);
        public static bool Enabled => !FluentMotion.ReducedMotion;
    }

    /// <summary>A fixed-size, in-place activity indicator. Hidden or completed rows do not tick.</summary>
    public sealed class ToolRunIndicator : Control {
        public static readonly StyledProperty<IBrush?> ForegroundProperty =
            AvaloniaProperty.Register<ToolRunIndicator, IBrush?>(nameof(Foreground));
        public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

        private static readonly Geometry Arc = Geometry.Parse("M 7,1.8 A 5.2,5.2 0 0 1 11.5,9.6");
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private readonly Stopwatch time = new();
        private Pen? pen;
        private Visual[]? visibilityChain;
        private bool watchingAncestors;
        internal bool IsSpinnerActive => timer.IsEnabled;

        static ToolRunIndicator() => AffectsRender<ToolRunIndicator>(ForegroundProperty);

        public ToolRunIndicator() {
            IsHitTestVisible = false;
            timer.Tick += (_, _) => {
                if (!ToolActivityMotion.Enabled) UpdateAnimation();
                InvalidateVisual();
            };
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            visibilityChain = [.. this.GetVisualAncestors()];
            WatchAncestors(IsVisible);
            UpdateAnimation();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            WatchAncestors(false);
            visibilityChain = null;
            UpdateAnimation();
            base.OnDetachedFromVisualTree(e);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property != IsVisibleProperty || visibilityChain == null) return;
            WatchAncestors(IsVisible);
            UpdateAnimation();
        }

        private void WatchAncestors(bool watch) {
            if (visibilityChain == null || watch == watchingAncestors) return;
            watchingAncestors = watch;
            foreach (var visual in visibilityChain) {
                if (watch) visual.PropertyChanged += OnVisibilityChanged;
                else visual.PropertyChanged -= OnVisibilityChanged;
            }
        }

        private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
            if (e.Property == IsVisibleProperty) UpdateAnimation();
        }

        private void UpdateAnimation() {
            if (IsVisible && visibilityChain?.All(visual => visual.IsVisible) == true && ToolActivityMotion.Enabled) {
                if (!timer.IsEnabled) { time.Restart(); timer.Start(); }
            } else {
                timer.Stop();
                time.Reset();
            }
        }

        public override void Render(DrawingContext context) {
            if (Foreground is not { } foreground) return;
            if (pen == null || !ReferenceEquals(pen.Brush, foreground)) pen = new Pen(foreground, 1.5, lineCap: PenLineCap.Round);
            var center = new Point(7, 7);
            using (context.PushOpacity(0.25)) context.DrawEllipse(null, pen, center, 5.2, 5.2);
            double angle = time.Elapsed.TotalMilliseconds % 950 / 950 * Math.Tau;
            using (context.PushTransform(Matrix.CreateRotation(angle, center))) context.DrawGeometry(null, pen, Arc);
        }
    }

    /// <summary>One moving clip boundary for all rows in a tool group. Content is arranged at natural height.</summary>
    public sealed class ToolActivityFold : Decorator {
        public static readonly StyledProperty<bool> IsExpandedProperty =
            AvaloniaProperty.Register<ToolActivityFold, bool>(nameof(IsExpanded));
        public bool IsExpanded { get => GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
        readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        readonly Stopwatch time = new();
        bool attached, measured;
        double aperture, from, target, naturalHeight;
        static ToolActivityFold() => AffectsMeasure<ToolActivityFold>(IsExpandedProperty);
        public ToolActivityFold() {
            ClipToBounds = true;
            timer.Tick += (_, _) => {
                double progress = ToolActivityMotion.Enabled ? Math.Clamp(time.Elapsed.TotalMilliseconds / ToolActivityMotion.FoldMs, 0, 1) : 1;
                aperture = from + (target - from) * ToolActivityMotion.Ease.Ease(progress);
                if (progress >= 1) { aperture = target; timer.Stop(); }
                InvalidateMeasure();
            };
        }
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            attached = true;
            measured = false;
        }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            attached = false;
            timer.Stop();
            base.OnDetachedFromVisualTree(e);
        }
        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == IsExpandedProperty) {
                if (IsExpanded && Child != null) Child.IsVisible = true;
                IsHitTestVisible = IsExpanded;
            }
        }

        protected override Size MeasureOverride(Size available) {
            if (Child == null) return default;
            // Keep content available for one shared closing tween, then remove it from focus/layout.
            if (!IsExpanded && (!measured || !timer.IsEnabled && aperture <= 0)) {
                timer.Stop();
                target = aperture = naturalHeight = 0;
                Child.IsVisible = false;
                measured = true;
                return default;
            }
            Child.IsVisible = true;
            Child.Measure(new Size(available.Width, double.PositiveInfinity));
            naturalHeight = Child.DesiredSize.Height;
            double next = IsExpanded ? naturalHeight : 0;
            if (!measured || !attached || !ToolActivityMotion.Enabled) {
                timer.Stop();
                target = aperture = next;
            } else if (Math.Abs(next - target) > .25) {
                // A new model result or a second click can interrupt the tween. Keep the currently displayed height.
                bool animate = timer.IsEnabled || !IsExpanded || target <= 0;
                from = aperture;
                target = next;
                if (animate && Math.Abs(from - target) > .25) { time.Restart(); timer.Start(); }
                else aperture = next;
            }
            measured = true;
            return new Size(Child.DesiredSize.Width, aperture);
        }
        protected override Size ArrangeOverride(Size bounds) {
            if (Child?.IsVisible == true) Child.Arrange(new Rect(0, 0, bounds.Width, naturalHeight));
            return bounds;
        }
    }

    /// <summary>Stable inline tool counts with FLIP on reflow and a short vertical reveal for new labels.</summary>
    public sealed class ToolSummaryLayout : Panel {
        readonly Dictionary<Control, double> positions = new();
        readonly Dictionary<Control, Motion> moving = new();
        readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        readonly record struct Motion(double X, double Y, double Opacity, double Duration, long Started);
        bool attached;
        public ToolSummaryLayout() {
            ClipToBounds = true;
            timer.Tick += (_, _) => {
                KeyValuePair<Control, Motion>[] frames = [.. moving];
                foreach (var entry in frames) {
                    double ms = Stopwatch.GetElapsedTime(entry.Value.Started).TotalMilliseconds;
                    double t = ToolActivityMotion.Enabled ? Math.Clamp(ms / entry.Value.Duration, 0, 1) : 1;
                    double remain = 1 - ToolActivityMotion.Ease.Ease(t);
                    SetFrame(entry.Key, entry.Value.X * remain, entry.Value.Y * remain, 1 - (1 - entry.Value.Opacity) * remain);
                    if (t >= 1) moving.Remove(entry.Key);
                }
                if (moving.Count == 0) timer.Stop();
            };
        }
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); attached = true; }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            attached = false; timer.Stop();
            foreach (var item in moving.Keys) SetFrame(item, 0, 0, 1);
            moving.Clear(); positions.Clear();
            base.OnDetachedFromVisualTree(e);
        }
        protected override Size MeasureOverride(Size available) {
            double x = 0, height = 0;
            foreach (var child in Children) {
                child.Measure(new Size(Math.Max(0, available.Width - x), available.Height));
                x += child.DesiredSize.Width;
                height = Math.Max(height, child.DesiredSize.Height);
            }
            return new Size(x, height);
        }
        protected override Size ArrangeOverride(Size finalSize) {
            Control[] removed = [.. positions.Keys.Where(child => !Children.Contains(child))];
            foreach (var obsolete in removed) {
                positions.Remove(obsolete); moving.Remove(obsolete);
            }
            bool animated = attached && ToolActivityMotion.Enabled;
            double x = 0;
            foreach (var child in Children) {
                var width = Math.Min(child.DesiredSize.Width, Math.Max(0, finalSize.Width - x));
                child.Arrange(new Rect(x, 0, width, finalSize.Height));
                if (animated && width > 0) {
                    var current = child.RenderTransform as TranslateTransform;
                    if (positions.TryGetValue(child, out double previous)) {
                        if (Math.Abs(previous - x) > .25) Start(child, previous - x + (current?.X ?? 0), current?.Y ?? 0, child.Opacity, ToolActivityMotion.FoldMs);
                    } else Start(child, 0, ToolActivityMotion.ArrivalOffset, 0, ToolActivityMotion.ArrivalMs);
                }
                positions[child] = x;
                x += width;
            }
            return finalSize;
        }
        void Start(Control control, double x, double y, double opacity, double duration) {
            SetFrame(control, x, y, opacity);
            moving[control] = new(x, y, opacity, duration, Stopwatch.GetTimestamp());
            if (!timer.IsEnabled) timer.Start();
        }
        static void SetFrame(Control control, double x, double y, double opacity) {
            if (control.RenderTransform is not TranslateTransform transform) control.RenderTransform = transform = new TranslateTransform();
            transform.X = x; transform.Y = y; control.Opacity = opacity;
        }
    }
}
