using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;

namespace NextUtau.PerformanceUI;

/// <summary>五档性能预览。只收集本次选择，不提交设置，也不发起权限申请。</summary>
public sealed class PerformancePicker : UserControl
{
    private const int Boost = 4;
    private const double BoostWidth = 82;
    private static readonly string[] Accent = ["#099A77", "#3778ED", "#8253E1", "#E37317", "#ED3948"];
    private static readonly string[] LightInk = ["#046B50", "#195AC4", "#6838BE", "#A34805", "#BD1E35"];
    private static readonly string[] DarkInk = ["#6EE6C1", "#92C0FF", "#C6ACFF", "#FFB675", "#FF919A"];
    private readonly bool chinese = LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) == "zh-Hans";
    private readonly TypingFox fox = new();
    private readonly LevelRail rail = new();
    private readonly RadioButton[] choices = new RadioButton[5];
    private readonly Border[] highlights = new Border[5];
    private readonly TextBlock description = new()
    {
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 19
    };
    private readonly CheckBox fullProject = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 40, FontSize = 13
    };
    private readonly TextBlock fullProjectHint = new()
    {
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 16
    };
    private readonly CheckBox request = new()
    {
        IsChecked = false, HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 32, FontSize = 13
    };
    private readonly TextBlock notice = new()
    {
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 15
    };
    private int level = 1;

    /// <summary>0 节能，1 普通，2 性能，3 狂暴，4 AstraBoost。</summary>
    public int Level
    {
        get => level;
        set
        {
            int next = Math.Clamp(value, 0, Boost);
            if (level == next) return;
            level = next;
            request.IsChecked = false;
            rail.Value = next;
            Refresh();
            LevelChanged?.Invoke(next);
        }
    }

    /// <summary>仅在实际切换档位时通知，拖动过程中的同档采样不会重复触发。</summary>
    public event Action<int>? LevelChanged;

    /// <summary>仅在手机最高档提交取暖模式；预览其他档位不会立即改动已保存的设置。</summary>
    public bool FullProjectBoost
    {
        get => level == Boost && fullProject.IsVisible && fullProject.IsChecked == true;
        set => fullProject.IsChecked = value;
    }

    /// <summary>本次是否请求前台调度增强；Windows 对应管理员，Android 对应 Root。</summary>
    public bool RequestRoot => level == Boost && request.IsVisible && request.IsChecked == true;

    /// <summary>创建仅含预览和选项的内容区，标题与确认按钮由宿主提供。</summary>
    public PerformancePicker()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        string[] names = chinese ? ["节能", "普通", "性能", "狂暴", "AstraBoost"] : ["Eco", "Normal", "Fast", "Turbo", "AstraBoost"];
        Grid labels = new() { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*") };
        labels.ColumnDefinitions[Boost].MinWidth = BoostWidth;
        for (int index = 0; index <= Boost; index++)
        {
            int slot = index;
            Border chip = new()
            {
                Height = 30, MinWidth = 42, Padding = new Thickness(5, 0), CornerRadius = new CornerRadius(15),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = names[slot], VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center }
            };
            RadioButton choice = new()
            {
                Height = 40, MinWidth = 0, MinHeight = 0, Padding = default, Focusable = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
                Template = new FuncControlTemplate<RadioButton>((_, _) => new Border { Background = Brushes.Transparent, Child = chip })
            };
            AutomationProperties.SetName(choice, names[slot]);
            choice.Click += (_, _) => { Level = slot; rail.Focus(NavigationMethod.Pointer); };
            choice.PointerEntered += (_, _) => UpdateChoice(slot);
            choice.PointerExited += (_, _) => UpdateChoice(slot);
            choices[slot] = choice;
            highlights[slot] = chip;
            Grid.SetColumn(choice, slot);
            labels.Children.Add(choice);
        }

        fullProject.Content = chinese ? "手皮烫掉取暖模式" : "Hand warmer mode";
        fullProjectHint.Text = chinese
            ? "改一个音符也立即全速渲染整个工程，含静音轨。\n耗电和发热会增加，系统温控仍生效。"
            : "Every note edit renders the whole project at full speed, including muted tracks. Uses more battery and generates heat. Thermal limits stay on.";
        AutomationProperties.SetHelpText(fullProject, fullProjectHint.Text);
        request.Content = chinese ? "申请 Root 增强（可选）" : "Request Root boost (optional)";
        notice.Text = chinese
            ? "仅提升本应用前台线程优先级。\n将请求 Root 授权，拒绝也能用。"
            : "Only raises this app’s foreground thread priority.\nYou can decline Root and keep using the app.";
        AutomationProperties.SetHelpText(request, notice.Text);
        rail.ValueChanged += (_, e) => Level = (int)Math.Round(e.NewValue);
        Content = new StackPanel { Children = { fox, rail, labels, description, fullProject, fullProjectHint, request, notice } };
        ActualThemeVariantChanged += (_, _) => Refresh();
        Refresh();
    }

    private static Color Tint(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>档位与主题变动时统一更新文字、可访问名称、色调和授权入口。</summary>
    private void Refresh()
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        Color accent = Color.Parse(Accent[level]);
        rail.SetPalette(level, accent, dark);
        fox.ShowLevel(level, accent, dark);
        for (int i = 0; i <= Boost; i++) UpdateChoice(i);
        description.Text = (level, chinese) switch
        {
            (0, true) => "降低功耗，适合轻量编辑和外出使用。",
            (1, true) => "平衡速度与功耗，适合日常调校。",
            (2, true) => "优先响应速度，适合较复杂的工程。",
            (3, true) => "优先处理密集任务，功耗和发热会增加。",
            (_, true) => "全力运行，注意发热。不影响系统温控。",
            (0, _) => "Saves power during light editing.",
            (1, _) => "Balances speed and power for daily use.",
            (2, _) => "Favors responsiveness in larger projects.",
            (3, _) => "For heavy workloads. Uses more power.",
            _ => "Top performance. Thermal limits stay on."
        };
        description.Foreground = Brush.Parse(dark ? "#CFD4E1" : "#495368");
        fullProjectHint.Foreground = notice.Foreground = Brush.Parse(dark ? "#B9BFCD" : "#60697B");
        fullProject.IsVisible = fullProjectHint.IsVisible = level == Boost && (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS());
        request.IsVisible = notice.IsVisible = level == Boost && OperatingSystem.IsAndroid();
        description.Margin = fullProject.IsVisible ? new Thickness(0, 3, 0, 0) : new Thickness(0, 7, 0, 8);
        string? name = AutomationProperties.GetName(choices[level]);
        AutomationProperties.SetName(rail, (chinese ? "性能档位，" : "Performance, ") + name);
        AutomationProperties.SetHelpText(rail, description.Text);
    }

    private void UpdateChoice(int index)
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        bool active = level == index;
        RadioButton choice = choices[index];
        choice.IsChecked = active;
        TextBlock label = (TextBlock)highlights[index].Child!;
        label.FontSize = chinese && index != Boost ? 13 : 12;
        label.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        label.Foreground = Brush.Parse(active ? (dark ? DarkInk : LightInk)[index] : dark ? "#BCC3D3" : "#576177");
        highlights[index].Background = active
            ? new SolidColorBrush(Tint(Color.Parse(Accent[index]), dark ? (byte)47 : (byte)29))
            : choice.IsPointerOver ? Brush.Parse(dark ? "#18FFFFFF" : "#0F243048") : Brushes.Transparent;
    }

    /// <summary>保留原生 Slider 的键盘和无障碍范围语义；拖动时滑块跟手，放手吸附最近档位。</summary>
    private sealed class LevelRail : Slider
    {
        private IPointer? pointer;
        private double pointerX;
        private double grabOffset;
        private static readonly string[] Lead = ["#24BC94", "#39B7D7", "#467FEA", "#FFB52E", "#FF8F28"];
        private IBrush fill = Brushes.Transparent;
        private IBrush accent = Brushes.Transparent;
        private IBrush halo = Brushes.Transparent;
        private IBrush track = Brushes.Transparent;
        private IBrush tick = Brushes.Transparent;
        private Pen outline = new(Brushes.Transparent);

        public LevelRail()
        {
            Minimum = 0;
            Maximum = Boost;
            Value = 1;
            SmallChange = LargeChange = TickFrequency = 1;
            Focusable = true;
            FocusAdorner = null;
            Template = null;
            MinWidth = 0;
            Height = 44;
            Cursor = new Cursor(StandardCursorType.Hand);
            GotFocus += (_, _) => InvalidateVisual();
            LostFocus += (_, _) => InvalidateVisual();
            ValueChanged += (_, _) => InvalidateVisual();
        }

        public void SetPalette(int level, Color color, bool dark)
        {
            fill = new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft,
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = [new(Color.Parse(Lead[level]), 0), new(color, 1)]
            };
            accent = new SolidColorBrush(color);
            halo = new SolidColorBrush(Tint(color, dark ? (byte)68 : (byte)39));
            track = Brush.Parse(dark ? "#3E4555" : "#E1E6EF");
            tick = Brush.Parse(dark ? "#8991A6" : "#A1AAC0");
            outline = new Pen(accent, 1.5);
            InvalidateVisual();
        }

        // 保留最后一列的英文全称。窄屏下末段稍长，绘制与指针命中使用同一组中心点。
        private double Center(int step)
        {
            double width = Bounds.Width;
            double last = Math.Max(width / 5, Math.Min(width, BoostWidth));
            return step == Boost ? width - last / 2 : (step + 0.5) * (width - last) / Boost;
        }

        public override void Render(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
            double y = Bounds.Height / 2;
            double start = Center(0);
            double x = pointer == null ? Center((int)Math.Round(Value)) : pointerX;
            context.DrawRectangle(track, null, new Rect(start - 3, y - 3, Center(Boost) - start + 6, 6), 3, 3);
            context.DrawRectangle(fill, null, new Rect(start - 3, y - 3, x - start + 6, 6), 3, 3);
            for (int i = 0; i <= Boost; i++)
            {
                double px = Center(i);
                context.DrawEllipse(px <= x ? Brushes.White : tick, null, new Point(px, y), 2, 2);
            }
            Point knob = new(x, y);
            double radius = pointer == null ? 11 : 13;
            context.DrawEllipse(halo, IsFocused && pointer == null ? outline : null, knob, radius + 5, radius + 5);
            context.DrawEllipse(accent, null, knob, radius, radius);
            context.DrawEllipse(Brushes.White, null, knob, radius - 4, radius - 4);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            if (pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Focus(NavigationMethod.Pointer);
            e.PreventGestureRecognition();
            pointer = e.Pointer;
            pointer.Capture(this);
            double dx = e.GetPosition(this).X - Center((int)Value);
            grabOffset = Math.Abs(dx) <= 13 ? dx : 0;
            MoveThumb(e);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            if (pointer == e.Pointer) MoveThumb(e);
        }

        private void MoveThumb(PointerEventArgs e)
        {
            pointerX = Math.Clamp(e.GetPosition(this).X - grabOffset, Center(0), Center(Boost));
            int nearest = 0;
            while (nearest < Boost && pointerX >= (Center(nearest) + Center(nearest + 1)) / 2) nearest++;
            Value = nearest;
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            if (pointer != e.Pointer) return;
            MoveThumb(e);
            e.Pointer.Capture(null);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            pointer = null;
            InvalidateVisual();
            base.OnPointerCaptureLost(e);
        }
    }

    /// <summary>聊天框店员酒狐的原始工作循环。只播放已有图集，不创建或改变桌宠会话。</summary>
    private sealed class TypingFox : Control
    {
        private static readonly int[] FrameMs = [116, 80, 55, 38, 26];
        private readonly DispatcherTimer timer = new();
        private readonly ImageBrush silhouette = new() { Stretch = Stretch.Fill };
        private readonly RadialGradientBrush warmth = new()
        {
            GradientOrigin = new RelativePoint(0.5, 0.76, RelativeUnit.Relative),
            GradientStops = [new(Color.Parse("#FFFFE898"), 0), new(Color.Parse("#FBFFAC15"), 0.29),
                new(Color.Parse("#AEFF500A"), 0.57), new(Color.Parse("#00FF2411"), 1)]
        };
        private readonly IBrush heat = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new(Color.Parse("#76FF200E"), 0.25), new(Color.Parse("#1AFF4C0A"), 0.95)]
        };
        private readonly IBrush ember = Brush.Parse("#EDFF6615");
        private readonly IBrush shadow = Glow(Color.Parse("#532F324B"));
        private IBrush aura = Brushes.Transparent;
        private Bitmap? atlas;
        private Visual[] ancestors = [];
        private Window? host;
        private bool loading;
        private int mode;
        private int frame = 6;

        public TypingFox()
        {
            Height = 132;
            IsHitTestVisible = false;
            ClipToBounds = true;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.LowQuality);
            timer.Tick += (_, _) => { frame = (frame + 1) % 32; InvalidateVisual(); };
        }

        private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) UpdateClock();
        }

        private static RadialGradientBrush Glow(Color color) => new()
        {
            GradientStops = [new(color, 0), new(Tint(color, 0), 1)]
        };

        public void ShowLevel(int value, Color accent, bool dark)
        {
            mode = value;
            aura = Glow(Tint(accent, mode == Boost ? (byte)172 : dark ? (byte)106 : (byte)78));
            UpdateClock();
            InvalidateVisual();
        }

        protected override async void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            ancestors = [this, .. this.GetVisualAncestors()];
            foreach (Visual ancestor in ancestors) ancestor.PropertyChanged += VisibilityChanged;
            host = TopLevel.GetTopLevel(this) as Window;
            if (loading || atlas != null) return;
            loading = true;
            try
            {
                Uri resource = new($"avares://{typeof(PerformancePicker).Assembly.GetName().Name}/Assets/WineFox/performance-typing.png");
                using Stream input = AssetLoader.Open(resource);
                Bitmap decoded = await Task.Run(() => new Bitmap(input));
                if (ancestors.Length == 0)
                {
                    decoded.Dispose();
                    return;
                }
                atlas = decoded;
                silhouette.Source = atlas;
                UpdateClock();
                InvalidateVisual();
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
            {
                // 资源缺失或解码失败不应阻塞用户选择档位。
                System.Diagnostics.Trace.TraceWarning("WineFox: {0}", error.Message);
            }
            finally
            {
                loading = false;
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            foreach (Visual ancestor in ancestors) ancestor.PropertyChanged -= VisibilityChanged;
            ancestors = [];
            host = null;
            timer.Stop();
            silhouette.Source = null;
            atlas?.Dispose();
            atlas = null;
            base.OnDetachedFromVisualTree(e);
        }

        /// <summary>隐藏、卸载或启用减少动画时不唤醒计时器，保留可读的敲键姿势。</summary>
        private void UpdateClock()
        {
            if (atlas == null || !IsEffectivelyVisible || host?.WindowState == WindowState.Minimized || FluentMotion.ReducedMotion)
            {
                timer.Stop();
                frame = 6;
                return;
            }
            timer.Interval = TimeSpan.FromMilliseconds(FrameMs[mode]);
            timer.Start();
        }

        public override void Render(DrawingContext context)
        {
            if (atlas == null) return;
            double cx = Bounds.Width / 2;
            double spread = Math.Min(Bounds.Width, 360);
            context.DrawRectangle(aura, null, new Rect(cx - spread / 2, 0, spread, Bounds.Height));
            context.DrawRectangle(shadow, null, new Rect(cx - 99, 116, 198, 16));
            if (mode == Boost) DrawHeat(context, cx);

            // 原图第 72–103 帧单独排成 8 × 4，只解码敲键循环。每格保留 4 像素隔离带。
            Rect source = new(frame % 8 * 176 + 4, frame / 8 * 148 + 4, 168, 140);
            Rect target = new(Math.Round(cx) - 84, -16, 168, 140);
            context.DrawImage(atlas, source, target);
            if (mode != Boost) return;
            silhouette.SourceRect = new RelativeRect(source, RelativeUnit.Absolute);
            using (context.PushOpacityMask(silhouette, target))
            {
                context.DrawRectangle(heat, null, target);
            }
        }

        /// <summary>原图背后的热浪和上升余烬仅由渐变叠加，复用打字时钟，不生成贴图。</summary>
        private void DrawHeat(DrawingContext context, double cx)
        {
            double phase = frame / 32.0;
            for (int i = 0; i < 12; i++)
            {
                int side = i % 2 == 0 ? -1 : 1;
                double angle = phase * Math.Tau + i * 2.3;
                double x = cx + side * (42 + i * 5);
                double h = 94 - i * 4 + 18 * Math.Sin(angle) + 8 * Math.Sin(2 * angle);
                double w = 54 - i * 1.5;
                context.DrawRectangle(warmth, null, new Rect(x - w / 2, 126 - h, w, h));
                double lift = (phase + 0.39 * i) % 1;
                double flare = w * (1 - lift) * 0.75;
                double drift = 9 * Math.Sin(angle + lift * 3);
                context.DrawRectangle(warmth, null, new Rect(x + drift - flare / 2, 100 - flare - h * lift * 0.79, flare, 26 + flare));
                double size = (1 - lift) * 2.5;
                context.DrawEllipse(ember, null, new Point(x + side * (22 + lift * 15) + drift, 102 - 94 * lift), size, size * 1.8);
            }
        }
    }
}
