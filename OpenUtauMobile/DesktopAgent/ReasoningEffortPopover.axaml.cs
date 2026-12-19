using System;
using System.Linq;
using System.Threading;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Styling;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class ReasoningEffortPopover : UserControl {
        readonly AssistantChatViewModel chat;
        Button? selection;
        string[] levels = [];
        bool loadingSlider;
        CancellationTokenSource? entrance;
        static readonly IBrush NormalLight = Brush.Parse("#215EAF"), NormalDark = Brush.Parse("#60A5FA"),
            MaxLight = Brush.Parse("#7738B6"), MaxDark = Brush.Parse("#C084FC");
        public event EventHandler? HideRequested;

        /// <summary>横竖屏切换或弹出输入法时保留当前档位和模型列表，并约束到可见区域。</summary>
        internal void SizeForViewport(Size viewport) {
            Width = Math.Clamp(viewport.Width - 24, 160, 300);
            MaxHeight = Math.Clamp(viewport.Height - 68, 96, 392);
            ModelList.MaxHeight = Math.Clamp(MaxHeight - 82, 58, 286);
        }

        /// <summary>模型列表可先返回思考强度；无强度档位的模型直接收起菜单。</summary>
        internal bool TryHandleBack() {
            if (!chat.IsModelListOpen || !chat.CanChangeEffort) return false;
            ShowEfforts();
            QueueFocus();
            return true;
        }

        public ReasoningEffortPopover(AssistantChatViewModel chat) {
            this.chat = chat;
            InitializeComponent();
            DataContext = chat;
            EffortSlider.ValueChanged += (_, _) => {
                if (loadingSlider) return;
                UpdateSliderLabel();
                if (!EffortSlider.IsAdjusting) SaveEffort(SliderIndex);
            };
            EffortSlider.AdjustmentEnded += (_, _) => SaveEffort(SliderIndex);
            EffortSlider.AdjustmentCancelled += (_, _) => SyncSlider();
            if (chat.CanChangeEffort) ShowEfforts(); else ShowModels();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            UpdateSliderLabel();
            PlayEntrance();
            QueueFocus();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            entrance?.Cancel();
            base.OnDetachedFromVisualTree(e);
        }

        async void PlayEntrance() {
            if (FluentMotion.ReducedMotion) return;
            using var cancellation = new CancellationTokenSource(); entrance?.Cancel(); entrance = cancellation;
            EffortSurface.RenderTransformOrigin = new RelativePoint(.5, 0, RelativeUnit.Relative);
            EffortSurface.RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
            static KeyFrame At(double cue, double opacity, double y, double scale) => new() { Cue = new Cue(cue), Setters = {
                new Setter(OpacityProperty, opacity), new Setter(TranslateTransform.YProperty, y),
                new Setter(ScaleTransform.ScaleXProperty, scale), new Setter(ScaleTransform.ScaleYProperty, scale),
            } };
            try {
                await new Animation { Duration = TimeSpan.FromMilliseconds(220), Easing = new SplineEasing(.22, 1, .36, 1),
                    Children = { At(0, 0, -5, .965), At(.7, 1, 1, 1.008), At(1, 1, 0, 1) },
                }.RunAsync(EffortSurface, cancellation.Token);
            } catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(entrance, cancellation)) entrance = null; }
        }

        void QueueFocus() => Dispatcher.UIThread.Post(() => {
            Control target = chat.IsModelListOpen ? selection ?? BackToEffortButton : EffortSlider;
            if (target.IsEffectivelyVisible && target.Focus()) target.BringIntoView();
        }, DispatcherPriority.Input);

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                if (!TryHandleBack()) HideRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            } else base.OnKeyDown(e);
        }

        void OnModelListClick(object? sender, RoutedEventArgs e) { ShowModels(); QueueFocus(); }
        void OnBackToEffortClick(object? sender, RoutedEventArgs e) { ShowEfforts(); QueueFocus(); }

        void ShowEfforts() {
            chat.IsModelListOpen = false;
            selection = null;
            SyncSlider();
        }

        void SyncSlider() {
            loadingSlider = true;
            levels = [.. chat.CurrentEfforts];
            EffortSlider.Maximum = levels.Length;
            EffortSlider.Value = chat.EffortIndex;
            loadingSlider = false;
            UpdateSliderLabel();
        }

        int SliderIndex => (int)Math.Round(EffortSlider.Value);
        void UpdateSliderLabel() {
            int index = SliderIndex;
            string label = index <= 0 || index > levels.Length ? "默认" : AgentModelCatalog.EffortLabel(levels[index - 1]);
            bool dark = ActualThemeVariant == ThemeVariant.Dark;
            EffortReadout.Text = label;
            EffortReadout.Foreground = EffortSlider.IsMaximum ? (dark ? MaxDark : MaxLight) : (dark ? NormalDark : NormalLight);
            ToolTip.SetTip(EffortReadout, label);
            AutomationProperties.SetHelpText(EffortSlider, $"{label} · 第 {index + 1} 档，共 {levels.Length + 1} 档");
            ResetEffortButton.IsEnabled = chat.CanChangeEffort && chat.EffortIndex != 0;
        }

        void OnResetEffortClick(object? sender, RoutedEventArgs e) { SaveEffort(0); QueueFocus(); }
        void SaveEffort(int index) {
            if (index != chat.EffortIndex) chat.CommitEffort(index);
            SyncSlider();
        }

        void ShowModels() {
            chat.IsModelListOpen = true;
            ModelItems.Children.Clear();
            selection = null;
            foreach (var group in chat.Models.GroupBy(model => model.ChannelId)) {
                var category = new TextBlock { Text = group.First().Provider, Margin = new Thickness(9, 6, 9, 1) };
                category.Classes.Add("pickerCaption");
                ModelItems.Children.Add(category);
                foreach (var model in group) {
                    var option = Row(model.Name, model.IsEnabled ? null : "不可用", model.IsSelected);
                    option.IsEnabled = model.IsEnabled;
                    ToolTip.SetTip(option, model.Name);
                    if (model.IsEnabled && (selection == null || model.IsSelected)) selection = option;
                    option.Click += (_, _) => {
                        if (!chat.SelectModel(model.Id)) return;
                        if (chat.CanChangeEffort) { ShowEfforts(); QueueFocus(); }
                        else { ShowModels(); QueueFocus(); }
                    };
                    ModelItems.Children.Add(option);
                }
            }
        }

        Button Row(string label, string? detail, bool selected) {
            var title = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            if (detail == null) row.Children.Add(title);
            else {
                var description = new TextBlock { Text = detail };
                description.Classes.Add("pickerCaption");
                row.Children.Add(new StackPanel { Spacing = 2, Children = { title, description } });
            }
            var check = new PathIcon { Width = 13, Height = 13, Opacity = selected ? 1 : 0, IsHitTestVisible = false };
            if (this.TryFindResource("AgentIconCheck", out var data) && data is Geometry geometry) check.Data = geometry;
            check.Classes.Add("pickerCheck");
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
            var button = new Button { Content = row };
            button.Classes.Add("pickerRow");
            button.Classes.Set("selected", selected);
            AutomationProperties.SetName(button, selected ? label + "，已选中" : label);
            return button;
        }
    }
}
