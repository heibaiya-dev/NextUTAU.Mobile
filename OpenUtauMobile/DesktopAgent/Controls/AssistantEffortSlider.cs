using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.App.Views;

namespace OpenUtau.App.Controls {
    // Keep Slider's range and automation semantics, but draw the compact track instead of using the Fluent template.
    public sealed class AssistantEffortSlider : Slider {
        static readonly Easing Settle = new SplineEasing(.34, 1.56, .64, 1);
        static readonly Easing Drag = new SplineEasing(.22, 1, .36, 1);
        static readonly IBrush TrackDark = Brush.Parse("#52525B"), TrackLight = Brush.Parse("#CFD4DF"),
            Blue = Brush.Parse("#3298F0"), Tick = Brush.Parse("#68FFFFFF"), Halo = Brush.Parse("#26FFFFFF"),
            Shadow = Brush.Parse("#32000000"), Star = Brush.Parse("#CCF1DEFF");
        static readonly IPen FocusRing = new Pen(Brush.Parse("#60A5FA"), 2);
        static readonly IBrush Ultra = new LinearGradientBrush {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops { new(Color.Parse("#286EE7"), 0), new(Color.Parse("#6477ED"), .27),
                new(Color.Parse("#A45FEA"), .57), new(Color.Parse("#E07BE9"), .82), new(Color.Parse("#8F6DF0"), 1) },
        };
        static readonly IBrush Shine = new LinearGradientBrush {
            GradientStops = new GradientStops { new(Avalonia.Media.Colors.Transparent, 0), new(Color.Parse("#62FFFFFF"), .54), new(Avalonia.Media.Colors.Transparent, 1) },
        };
        readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        readonly Stopwatch motion = new(), frameClock = new();
        bool attached, reducedMotion, keyAdjusting, draggingMotion, keyboardFocus;
        int hovered = -1;
        double from, displayed, target, hoverStart = -1000;
        IPointer? pointer;
        public event EventHandler? AdjustmentEnded;
        public event EventHandler? AdjustmentCancelled;
        public bool IsAdjusting => pointer != null || keyAdjusting;
        public bool IsMaximum => Maximum > Minimum && Value >= Maximum;

        public AssistantEffortSlider() {
            ValueChanged += (_, _) => StartTransition();
            EffectiveViewportChanged += (_, _) => UpdateTimer();
            timer.Tick += (_, _) => Redraw();
        }
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            attached = true; reducedMotion = FluentMotion.ReducedMotion;
            frameClock.Restart(); displayed = target = Ratio();
            UpdateTimer(); InvalidateVisual();
        }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            attached = false; timer.Stop(); motion.Reset(); keyAdjusting = false;
            var capture = pointer; pointer = null; capture?.Capture(null);
            base.OnDetachedFromVisualTree(e);
        }
        double Ratio() => Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;
        void StartTransition() {
            double next = Ratio();
            if (next != target || !attached) {
                from = displayed; target = next;
                draggingMotion = IsAdjusting;
                if (!attached || reducedMotion) { displayed = target; motion.Reset(); }
                else motion.Restart();
            }
            UpdateTimer(); InvalidateVisual();
        }
        void UpdateTimer() {
            bool hoverSheen = frameClock.Elapsed.TotalMilliseconds - hoverStart < 900;
            // 切到下一页后滑块仍在可视树中，不让最高档的光效在后台持续刷新。
            if (attached && IsEffectivelyVisible && !reducedMotion && (motion.IsRunning || IsMaximum || hoverSheen)) timer.Start();
            else timer.Stop();
        }
        void Redraw() {
            if (motion.IsRunning) {
                double fraction = Math.Min(1, motion.Elapsed.TotalMilliseconds / (draggingMotion ? 90 : 260));
                displayed = from + (target - from) * (draggingMotion ? Drag : Settle).Ease(fraction);
                if (fraction >= 1) { displayed = target; motion.Reset(); }
            }
            UpdateTimer(); InvalidateVisual();
        }
        public override void Render(DrawingContext context) {
            double width = Bounds.Width, center = Bounds.Height / 2;
            if (width < 28 || Bounds.Height < 28) return;
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
            double x = 14 + (width - 28) * Math.Clamp(displayed, 0, 1);
            Rect rail = new(0, center - 12, width, 24);
            context.DrawRectangle(ActualThemeVariant == ThemeVariant.Dark ? TrackDark : TrackLight, null, rail, 12, 12);
            using (context.PushClip(new RoundedRect(rail, 12))) {
                double fill = x >= width - 14.01 ? width : Math.Max(20, x);
                context.DrawRectangle(IsMaximum ? Ultra : Blue, null, new Rect(0, rail.Y, fill, rail.Height), 12, 12);
                if (IsMaximum) {
                    for (int i = 1; i < 14; i++) {
                        double starX = width * (i * .069 + .015), sy = center + (i * 11 % 16 - 8);
                        context.DrawEllipse(Star, null, new Point(starX, sy), .65, .65);
                    }
                }
                double elapsed = frameClock.Elapsed.TotalMilliseconds;
                double t = IsMaximum ? elapsed % 2400 / 2400 : (elapsed - hoverStart) / 900;
                if (!reducedMotion && t is >= 0 and < 1) {
                    if (!IsMaximum) t = Drag.Ease(t);
                    context.DrawRectangle(Shine, null, new Rect(width * (-.38 + t * 1.8), rail.Y, width * .38, rail.Height));
                }
                int stops = Math.Clamp((int)(Maximum - Minimum), 0, 100);
                for (int i = 0; i <= stops; i++) {
                    var tick = new Point(14 + (stops == 0 ? 0 : (width - 28) * i / stops), center);
                    double r = i == hovered ? 2.3 : 1.5;
                    context.DrawEllipse(i == hovered ? Brushes.White : Tick, null, tick, r, r);
                }
            }
            double radius = IsAdjusting ? 14.65 : IsPointerOver ? 15 : 14;
            var thumb = new Point(x, center);
            if (IsPointerOver) context.DrawEllipse(Halo, null, thumb, radius + 2, radius + 2);
            context.DrawEllipse(Shadow, null, new Point(x, center + 1.1), radius + .35, radius + .35);
            context.DrawEllipse(Brushes.White, null, thumb, radius, radius);
            if (IsFocused && keyboardFocus) context.DrawEllipse(null, FocusRing, thumb, radius + 2, radius + 2);
        }
        int IndexAt(Point p) => (int)Math.Round(Math.Clamp((p.X - 14) / Math.Max(1, Bounds.Width - 28), 0, 1)
            * (Maximum - Minimum) + Minimum, MidpointRounding.AwayFromZero);
        protected override void OnPointerEntered(PointerEventArgs e) {
            base.OnPointerEntered(e); hoverStart = frameClock.Elapsed.TotalMilliseconds; UpdateTimer(); InvalidateVisual();
        }
        protected override void OnPointerExited(PointerEventArgs e) {
            base.OnPointerExited(e); hovered = -1; InvalidateVisual();
        }
        protected override void OnPointerPressed(PointerPressedEventArgs e) {
            base.OnPointerPressed(e);
            if (!IsEnabled || pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            keyboardFocus = false; Focus(NavigationMethod.Pointer);
            pointer = e.Pointer; pointer.Capture(this);
            Value = IndexAt(e.GetPosition(this)); InvalidateVisual(); e.Handled = true;
        }
        protected override void OnPointerMoved(PointerEventArgs e) {
            base.OnPointerMoved(e);
            hovered = IndexAt(e.GetPosition(this));
            if (ReferenceEquals(pointer, e.Pointer)) { Value = hovered; e.Handled = true; }
            InvalidateVisual();
        }
        protected override void OnPointerReleased(PointerReleasedEventArgs e) {
            base.OnPointerReleased(e);
            if (!ReferenceEquals(pointer, e.Pointer)) return;
            Value = IndexAt(e.GetPosition(this)); pointer = null; e.Pointer.Capture(null);
            AdjustmentEnded?.Invoke(this, EventArgs.Empty); InvalidateVisual(); e.Handled = true;
        }
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
            base.OnPointerCaptureLost(e);
            if (!ReferenceEquals(pointer, e.Pointer)) return;
            pointer = null; AdjustmentCancelled?.Invoke(this, EventArgs.Empty); InvalidateVisual();
        }
        static bool IsSliderKey(Key key) => key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;
        protected override void OnKeyDown(KeyEventArgs e) {
            if (!IsSliderKey(e.Key)) { base.OnKeyDown(e); return; }
            keyAdjusting = keyboardFocus = true;
            double next = e.Key switch {
                Key.Home => Minimum, Key.End => Maximum, Key.Left or Key.Down or Key.PageDown => Value - 1, _ => Value + 1,
            };
            Value = Math.Clamp(next, Minimum, Maximum); InvalidateVisual(); e.Handled = true;
        }
        protected override void OnKeyUp(KeyEventArgs e) {
            base.OnKeyUp(e);
            if (!IsSliderKey(e.Key) || !keyAdjusting) return;
            keyAdjusting = false; AdjustmentEnded?.Invoke(this, EventArgs.Empty); e.Handled = true;
        }
        protected override void OnGotFocus(FocusChangedEventArgs e) {
            base.OnGotFocus(e); keyboardFocus = e.NavigationMethod != NavigationMethod.Pointer; InvalidateVisual();
        }
        protected override void OnLostFocus(FocusChangedEventArgs e) {
            base.OnLostFocus(e);
            if (keyAdjusting) { keyAdjusting = false; AdjustmentEnded?.Invoke(this, EventArgs.Empty); }
            InvalidateVisual();
        }
    }
}
