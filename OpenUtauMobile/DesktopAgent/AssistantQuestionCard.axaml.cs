using System;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class AssistantQuestionCard : UserControl {
        private readonly WineFoxQuestions form;
        private int renderedPage = -1;
        bool rendering;

        public AssistantQuestionCard(AgentQuestionPrompt prompt) : this(new WineFoxQuestions(prompt)) { }

        /// <summary>与酒狐小窗共享同一份分题草稿。离开可视树时解除订阅。</summary>
        internal AssistantQuestionCard(WineFoxQuestions form) {
            this.form = form;
            InitializeComponent();
            QuestionInput.MaxLength = AgentQuestionPrompt.MaxAnswerLength;
            QuestionInput.AddHandler(KeyDownEvent, OnAnswerKey, RoutingStrategies.Tunnel);
            AttachedToVisualTree += (_, _) => { form.Changed += UpdateChoices; UpdateChoices(); };
            DetachedFromVisualTree += (_, _) => form.Changed -= UpdateChoices;
            RenderQuestion();
        }

        public void SizeForSidebar(double height) => QuestionScroll.MaxHeight = Math.Clamp((height - 260) * .55, 80, 218);

        public void FocusAnswer() => Dispatcher.UIThread.Post(() => {
            if (!IsEffectivelyVisible || !IsEnabled) return;
            if (QuestionOptions.Children.FirstOrDefault() is Control option) option.Focus();
            else QuestionInput.Focus();
        }, DispatcherPriority.Input);

        void RenderQuestion() {
            rendering = true;
            int page = renderedPage = form.Page;
            var item = form.Item;
            QuestionTitle.Text = item.Multiple && item.Options.Count > 0 ? item.Header + " · 可多选" : item.Header;
            QuestionPage.Text = $"{page + 1}/{form.Count}";
            QuestionText.Text = item.Question;
            QuestionInput.PlaceholderText = form.Placeholder;
            QuestionInput.Text = form.Text;
            QuestionBack.IsVisible = page > 0;
            QuestionNext.Content = form.NextLabel;
            QuestionOptions.Children.Clear();
            for (int i = 0; i < item.Options.Count; i++) {
                int answerIndex = i; var option = item.Options[i];
                var label = new TextBlock { Text = option.Label, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold };
                var body = new StackPanel { Spacing = 2, Children = { label } };
                if (option.Description.Length != 0) {
                    var detail = new TextBlock { Text = option.Description, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                    detail.Classes.Add("agentMeta"); body.Children.Add(detail);
                }
                var button = new ToggleButton { Content = body, IsChecked = form.Selected(i) };
                button.Classes.Add("questionOption");
                AutomationProperties.SetName(button, option.Label);
                AutomationProperties.SetHelpText(button, option.Description);
                button.Click += (_, _) => form.Toggle(page, answerIndex);
                QuestionOptions.Children.Add(button);
            }
            QuestionScroll.Offset = default;
            rendering = false;
            UpdateChoices();
        }

        void UpdateChoices() {
            if (form.Page != renderedPage) { RenderQuestion(); return; }
            IsEnabled = !form.Completed;
            if (QuestionInput.Text != form.Text) {
                rendering = true;
                QuestionInput.Text = form.Text;
                QuestionInput.CaretIndex = form.Text.Length;
                rendering = false;
            }
            for (int i = 0; i < QuestionOptions.Children.Count; i++) ((ToggleButton)QuestionOptions.Children[i]).IsChecked = form.Selected(i);
            QuestionNext.IsEnabled = form.CanAdvance;
        }

        void OnAnswerChanged(object? sender, TextChangedEventArgs e) {
            if (rendering) return;
            form.Edit(renderedPage, QuestionInput.Text ?? "");
        }

        void OnAnswerKey(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || !QuestionNext.IsEnabled ||
                OpenUtauMobile.Controls.DialogShell.IsTextInputComposing(QuestionInput)) return;
            Advance(); e.Handled = true;
        }
        void OnNext(object? sender, RoutedEventArgs e) => Advance();
        void Advance() {
            if (!IsEnabled || !form.CanAdvance) return;
            form.Advance(renderedPage);
            if (!form.Completed) FocusAnswer();
        }
        void OnBack(object? sender, RoutedEventArgs e) { form.Back(renderedPage); FocusAnswer(); }
        void OnSkip(object? sender, RoutedEventArgs e) => form.Skip();
    }
}
