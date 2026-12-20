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

    private static readonly string[] Efforts = ["low", "high", "max"];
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
            Yegou.Clear();
            await ModelPanel.ShowAsync();
            if (!closed) FillServices();
        }
        catch (Exception) { if (!closed) ShowError(Text("ServiceError")); }
        finally { Shell.Opacity = 1; }
    }

    /// <summary>保留原先选择，首次设置默认推荐野狗 API。</summary>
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
        Yegou.IsVisible = NewService;
        ExistingModels.IsVisible = !NewService;
        ResetTest();
        if (NewService)
        {
            Yegou.Prepare();
            return;
        }
        Yegou.Clear();
        updating = true;
        try
        {
            Choice[] models = [.. AgentModelCatalog.Models
                .Where(model => model.IsValid).Select(model => new Choice(model.Id, $"{model.Provider} / {model.Name}"))];
            string? selected = AgentModelCatalog.Selected?.Id;
            ModelBox.ItemsSource = models;
            ModelBox.SelectedItem = models.FirstOrDefault(model => model.Id == selected) ?? models.FirstOrDefault();
        }
        finally { updating = false; }
        FillEfforts();
    }

    /// <summary>授权和目录更新期间允许取消，不使用过期的选择测试或保存。</summary>
    private void UpdateYegouActions()
    {
        if (closed || page != Page.Setup || !NewService) return;
        ResetTest();
        ServiceBox.IsEnabled = ProvidersButton.IsEnabled = !Yegou.Busy;
        TestButton.IsEnabled = NextButton.IsEnabled = Yegou.Ready;
    }

    private void FillEfforts()
    {
        ResetTest();
        AgentModelConfiguration? current = ModelBox.SelectedItem is Choice model
            ? AgentModelCatalog.Find(model.Id) : null;
        IReadOnlyList<string> levels = current?.ReasoningEfforts ?? [];
        Choice[] choices =
        [
            new("", Text("Default")),
            .. levels.Select(level => new Choice(level, Efforts.Contains(level) ? Text(level) : AgentModelCatalog.EffortLabel(level)))
        ];
        string? active = current?.ReasoningEffort;
        EffortBox.ItemsSource = choices;
        EffortBox.SelectedItem = choices.FirstOrDefault(item => item.Id == active) ?? choices[0];
        EffortBox.IsEnabled = levels.Count > 0;
        TestButton.IsEnabled = NextButton.IsEnabled = current?.IsValid == true;
    }

    private void ResetTest()
    {
        if (closed || page != Page.Setup) return;
        Problem.IsVisible = false;
        TestResult.Text = Text("Cost");
    }

    private AgentModelConfiguration ExistingSelection()
    {
        if (ModelBox.SelectedItem is not Choice model) throw new ArgumentException(Text("Unavailable"));
        string? effort = EffortBox.SelectedItem is Choice { Id.Length: > 0 } item ? item.Id : null;
        AgentModelConfiguration? existing = AgentModelCatalog.Find(model.Id);
        if (existing?.IsValid != true) throw new ArgumentException(Text("Unavailable"));
        return existing with { ReasoningEffort = effort };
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
            using AgentModelClient client = new(NewService ? Yegou.Draft() : ExistingSelection());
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

    /// <summary>只保存用户选定的模型，已配置的其他服务保持不变。</summary>
    private async Task SaveServiceAsync()
    {
        saving = true;
        Setup.IsEnabled = Actions.IsEnabled = false;
        try
        {
            AgentModelConfiguration draft = NewService ? Yegou.SaveModel() : ExistingSelection();
            if (!NewService) AgentModelCatalog.SetEffort(draft.Id, draft.ReasoningEffort);
            if (AgentModelCatalog.Select(draft.Id) == null) throw new ArgumentException(Text("Unavailable"));
            Yegou.Clear();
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
