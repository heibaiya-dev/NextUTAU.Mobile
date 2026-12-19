using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtauMobile.AgentModels;
using OpenUtauMobile.Services.Projects;

namespace OpenUtauMobile.NextHome;

public sealed partial class WelcomeGuide
{
    /// <summary>仅保存模型或档位标识，避免在下拉列表中保留明文凭据。</summary>
    private sealed record Choice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private const string Endpoint = "https://api.deepseek.com";
    private static readonly string[] Efforts = ["low", "high", "max"];
    private static readonly Choice[] Presets =
    [
        new("deepseek-flash", "DeepSeek Flash"), new("deepseek-v4-pro", "DeepSeek V4 Pro")
    ];
    private bool NewService => ServiceBox.SelectedIndex == 0;
    private string LessonEffort => Efforts[(int)Math.Round(LessonSlider.Value)];
    private bool updating, saving;
    private CancellationTokenSource? testing;

    private void UpdateEffortLesson()
    {
        EffortReadout.Text = Text(LessonEffort);
        EffortHelp.Text = Text(LessonEffort + "Hint");
    }

    private async void OpenProviders(object? sender, RoutedEventArgs args)
    {
        Shell.Opacity = 0;
        try
        {
            await ModelPanel.ShowAsync();
            if (!closed) FillServices();
        }
        catch (Exception) { if (!closed) ShowError(Text("ServiceError")); }
        finally { Shell.Opacity = 1; }
    }

    /// <summary>已有服务优先；仅在用户选择新渠道时显示密钥输入。</summary>
    private void FillServices()
    {
        updating = true;
        try
        {
            bool existing = AgentModelCatalog.Models.Any(model => model.IsValid);
            string[] options = existing ? [Text("Add"), Text("Existing")] : [Text("Add")];
            ServiceBox.ItemsSource = options;
            ServiceBox.SelectedIndex = existing ? 1 : 0;
        }
        finally { updating = false; }
        FillModels();
    }

    private void FillModels()
    {
        updating = true;
        try
        {
            KeySection.IsVisible = NewService;
            KeyBox.IsVisible = AgentSecretProtection.Available;
            KeyHelp.Text = AgentSecretProtection.Available ? Text("Protected") + "\n" + Endpoint : Text("NoStorage");
            if (!NewService) KeyBox.Text = string.Empty;
            Choice[] models = NewService ? Presets : [.. AgentModelCatalog.Models
                .Where(model => model.IsValid).Select(model => new Choice(model.Id, $"{model.Provider} / {model.Name}"))];
            string? selected = NewService ? null : AgentModelCatalog.Selected?.Id;
            ModelBox.ItemsSource = models;
            ModelBox.SelectedItem = models.FirstOrDefault(model => model.Id == selected) ?? models.FirstOrDefault();
        }
        finally { updating = false; }
        FillEfforts();
    }

    private void FillEfforts()
    {
        ResetTest();
        AgentModelConfiguration? current = !NewService && ModelBox.SelectedItem is Choice model
            ? AgentModelCatalog.Find(model.Id) : null;
        IReadOnlyList<string> levels = NewService ? Efforts : current?.ReasoningEfforts ?? [];
        Choice[] choices =
        [
            new("", Text("Default")),
            .. levels.Select(level => new Choice(level, Efforts.Contains(level) ? Text(level) : AgentModelCatalog.EffortLabel(level)))
        ];
        string? active = NewService ? LessonEffort : current?.ReasoningEffort;
        EffortBox.ItemsSource = choices;
        EffortBox.SelectedItem = choices.FirstOrDefault(item => item.Id == active) ?? choices[0];
        EffortBox.IsEnabled = levels.Count > 0;
        TestButton.IsEnabled = NextButton.IsEnabled = !NewService || AgentSecretProtection.Available;
    }

    private void ResetTest()
    {
        if (closed || page != Page.Setup) return;
        Problem.IsVisible = false;
        TestResult.Text = Text("Cost");
    }

    private AgentModelConfiguration Selection()
    {
        if (ModelBox.SelectedItem is not Choice model) throw new ArgumentException(Text("Unavailable"));
        string? effort = EffortBox.SelectedItem is Choice { Id.Length: > 0 } item ? item.Id : null;
        if (!NewService)
        {
            AgentModelConfiguration? existing = AgentModelCatalog.Find(model.Id);
            if (existing?.IsValid != true) throw new ArgumentException(Text("Unavailable"));
            return existing with { ReasoningEffort = effort };
        }
        string key = KeyBox.Text?.Trim() ?? "";
        if (key.Length == 0 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
            throw new ArgumentException(Text("InvalidKey"));
        return new AgentModelConfiguration(Endpoint, model.Id, key, true, effort)
        {
            ReasoningEfforts = Efforts,
            ExtraBodyJson = "{\"thinking\":{\"type\":\"enabled\"}}"
        };
    }

    /// <summary>用户明确测试时才发送短消息，不发送工程、选区或曲线。</summary>
    private async void TestService(object? sender, RoutedEventArgs args)
    {
        if (testing != null || closed || saving) return;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        testing = deadline;
        Setup.IsEnabled = Actions.IsEnabled = false;
        Problem.IsVisible = false;
        TestResult.Text = Text("Testing");
        try
        {
            using AgentModelClient client = new(Selection());
            await client.CompleteAsync([AgentMessage.User("Reply OK.")], [], deadline.Token);
            if (!closed) TestResult.Text = Text("Success");
        }
        catch (ArgumentException error) { if (!closed) TestResult.Text = error.Message; }
        catch (OperationCanceledException) { if (!closed) TestResult.Text = Text("Timeout"); }
        catch (Exception) { if (!closed) TestResult.Text = Text("Failed"); }
        finally
        {
            testing = null;
            if (!closed) Setup.IsEnabled = Actions.IsEnabled = true;
        }
    }

    /// <summary>只在保存时将新密钥交给系统保护，并把练习档位应用到所选模型。</summary>
    private async Task SaveServiceAsync()
    {
        saving = true;
        Setup.IsEnabled = Actions.IsEnabled = false;
        try
        {
            AgentModelConfiguration draft = Selection();
            if (NewService)
            {
                AgentModelChannel channel = new(AgentModelCatalog.NewChannelId(), "DeepSeek", Endpoint)
                {
                    DefaultModelReasoningEfforts = Efforts
                };
                channel = channel.WithNewKey(draft.ApiKey);
                AgentModelConfiguration[] models = [.. Presets.Select(item => channel.CreateModelDraft(item.Id) with
                {
                    DisplayName = item.Label,
                    ReasoningEffort = item.Id == draft.Model ? draft.ReasoningEffort : "high",
                    ExtraBodyJson = draft.ExtraBodyJson
                })];
                AgentModelCatalog.MigrateLegacyIfNeeded();
                AgentModelCatalog.SaveChannel(channel, models);
                draft = models.Single(model => model.Model == draft.Model);
            }
            else AgentModelCatalog.SetEffort(draft.Id, draft.ReasoningEffort);
            if (AgentModelCatalog.Select(draft.Id) == null) throw new ArgumentException(Text("Unavailable"));
            KeyBox.Text = string.Empty;
            await PreferencesWriter.Inst.FlushAsync();
            if (!closed) ShowPage(Page.Resources);
        }
        catch (ArgumentException error) { if (!closed) ShowError(error.Message); }
        catch (Exception) { if (!closed) ShowError(Text("ServiceError")); }
        finally
        {
            saving = false;
            if (!closed) Setup.IsEnabled = Actions.IsEnabled = true;
        }
    }
}
