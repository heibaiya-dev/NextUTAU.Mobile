using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views {
    public partial class AssistantQuestionCard : UserControl {
        sealed class Draft {
            public string Text = "";
            public readonly HashSet<int> Choices = new();
            public bool HasAnswer => Choices.Count != 0 || !string.IsNullOrWhiteSpace(Text);
        }
        readonly AgentQuestionPrompt prompt;
        readonly Draft[] drafts;
        int currentIndex;
        bool rendering;

        public AssistantQuestionCard(AgentQuestionPrompt prompt) {
            this.prompt = prompt;
            drafts = [.. prompt.Questions.Select(_ => new Draft())];
            InitializeComponent();
            QuestionInput.MaxLength = AgentQuestionPrompt.MaxAnswerLength;
            QuestionInput.AddHandler(KeyDownEvent, OnAnswerKey, RoutingStrategies.Tunnel);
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
            var item = prompt.Questions[currentIndex]; var draft = drafts[currentIndex];
            QuestionTitle.Text = item.Multiple && item.Options.Count > 0 ? item.Header + " · 可多选" : item.Header;
            QuestionPage.Text = $"{currentIndex + 1}/{drafts.Length}";
            QuestionText.Text = item.Question;
            QuestionInput.PlaceholderText = item.Options.Count == 0 ? "输入回答" : item.Multiple ? "补充说明（可选）" : "或输入自定义回答";
            QuestionInput.Text = draft.Text;
            QuestionBack.IsVisible = currentIndex > 0;
            QuestionNext.Content = currentIndex + 1 == drafts.Length ? "提交答案" : "下一题";
            QuestionOptions.Children.Clear();
            for (int i = 0; i < item.Options.Count; i++) {
                int answerIndex = i; var option = item.Options[i];
                var label = new TextBlock { Text = option.Label, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold };
                var body = new StackPanel { Spacing = 2, Children = { label } };
                if (option.Description.Length != 0) {
                    var detail = new TextBlock { Text = option.Description, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                    detail.Classes.Add("agentMeta"); body.Children.Add(detail);
                }
                var button = new ToggleButton { Content = body, IsChecked = draft.Choices.Contains(i) };
                button.Classes.Add("questionOption");
                AutomationProperties.SetName(button, option.Label);
                AutomationProperties.SetHelpText(button, option.Description);
                button.Click += (_, _) => {
                    if (!item.Multiple) draft.Choices.Clear();
                    if (button.IsChecked == true) draft.Choices.Add(answerIndex);
                    else draft.Choices.Remove(answerIndex);
                    if (!item.Multiple && draft.Choices.Count != 0) QuestionInput.Text = "";
                    UpdateChoices();
                };
                QuestionOptions.Children.Add(button);
            }
            QuestionScroll.Offset = default;
            rendering = false;
            UpdateChoices();
        }

        void UpdateChoices() {
            var draft = drafts[currentIndex];
            for (int i = 0; i < QuestionOptions.Children.Count; i++) ((ToggleButton)QuestionOptions.Children[i]).IsChecked = draft.Choices.Contains(i);
            QuestionNext.IsEnabled = draft.HasAnswer;
        }

        void OnAnswerChanged(object? sender, TextChangedEventArgs e) {
            if (rendering) return;
            var draft = drafts[currentIndex];
            draft.Text = QuestionInput.Text ?? "";
            if (!prompt.Questions[currentIndex].Multiple && !string.IsNullOrWhiteSpace(draft.Text)) draft.Choices.Clear();
            UpdateChoices();
        }

        void OnAnswerKey(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || !QuestionNext.IsEnabled ||
                OpenUtauMobile.Controls.DialogShell.IsTextInputComposing(QuestionInput)) return;
            Advance(); e.Handled = true;
        }
        void OnNext(object? sender, RoutedEventArgs e) => Advance();
        void Advance() {
            if (!IsEnabled || !drafts[currentIndex].HasAnswer) return;
            if (currentIndex + 1 < drafts.Length) { currentIndex++; RenderQuestion(); FocusAnswer(); return; }
            if (prompt.TryAnswer([.. drafts.Select(draft => new AgentQuestionAnswer([.. draft.Choices], draft.Text))])) IsEnabled = false;
        }
        void OnBack(object? sender, RoutedEventArgs e) { if (currentIndex > 0) { currentIndex--; RenderQuestion(); FocusAnswer(); } }
        void OnSkip(object? sender, RoutedEventArgs e) { if (prompt.Skip()) IsEnabled = false; }
    }
}
