using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.Core.Assistant.Agents;

namespace OpenUtauMobile.AgentModels;

/// <summary>编辑模型参数，记录用户改动的字段，避免后续自动匹配覆盖手动输入。</summary>
internal sealed class ModelProfileFields : StackPanel
{
    private readonly TextBox display = new() { Name = "ProfileDisplayName" };
    private readonly TextBox context = new() { Name = "ProfileContext", PlaceholderText = "0" };
    private readonly TextBox output = new() { Name = "ProfileOutput", PlaceholderText = "0" };
    private readonly TextBox efforts = new() { Name = "ProfileEfforts", PlaceholderText = "low, medium, high" };
    private readonly ComboBox selected = new() { Name = "ProfileEffort", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Opacity = 0.8 };
    private readonly HashSet<TextBox> edited = [];
    private readonly DispatcherTimer idle = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private bool updating;
    private bool effortEdited;
    private ModelProfileFieldsAuto automatic;
    private string? previous;
    private TextBox? modelId;
    private sealed record Option(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    internal event Action? Changed;
    private string? Effort => (selected.SelectedItem as Option)?.Id;

    private static string Label(string key) => OpenUtauMobile.Helpers.L.S("Profile." + key);

    internal ModelProfileFields()
    {
        Spacing = 7;
        Children.Add(hint);
        AddField(Label("Name"), display);
        AddField(Label("Context"), context);
        AddField(Label("Output"), output);
        AddField(Label("Efforts"), efforts);
        AddField(Label("Default"), selected);
        foreach (TextBox field in new[] { display, context, output, efforts })
        {
            field.PropertyChanged += (_, e) =>
            {
                if (updating || e.Property != TextBox.TextProperty) return;
                edited.Add(field);
                if (field == efforts) SetLevels(Effort);
                Changed?.Invoke();
            };
        }
        selected.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            effortEdited = true;
            Changed?.Invoke();
        };
        idle.Tick += (_, _) => Flush();
        DetachedFromVisualTree += (_, _) => idle.Stop();
    }

    private void AddField(string label, Control input)
    {
        Avalonia.Automation.AutomationProperties.SetName(input, label);
        Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        Children.Add(input);
    }

    private void SetLevels(string? preferred)
    {
        bool wasUpdating = updating;
        updating = true;
        string[] levels;
        try { levels = AgentModelCatalog.NormalizeEfforts(efforts.Text).Split('\n', StringSplitOptions.RemoveEmptyEntries); }
        catch (ArgumentException) { levels = []; }
        Option[] choices = [new(null, Label("Service")), .. levels.Select(level => new Option(level, level))];
        selected.ItemsSource = choices;
        selected.SelectedItem = choices.FirstOrDefault(option => option.Id == preferred) ?? choices[0];
        updating = wasUpdating;
    }

    /// <summary>手动录入时等待停顿，失焦、测试和保存时立即同步。</summary>
    internal void Bind(TextBox input, AgentModelConfiguration initial)
    {
        modelId = input;
        Load(initial);
        if (initial.Model.Length == 0)
        {
            if (initial.ContextWindow > 0) edited.Add(context);
            if (initial.ReasoningEfforts.Count > 0) edited.Add(efforts);
        }
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            idle.Stop();
            if (AgentModelProfile.Find(input.Text ?? "") != null) Flush();
            else idle.Start();
        };
        input.LostFocus += (_, _) => Flush();
    }

    internal void Flush()
    {
        idle.Stop();
        if (modelId == null || !modelId.IsVisible) return;
        string id = modelId.Text?.Trim() ?? "";
        if (id == previous) return;
        Load(AgentModelProfile.Fill(new("", id, "", true)), false);
    }

    /// <summary>从列表或已有配置加载，切换手输型号时仅更新尚未手动编辑的字段。</summary>
    internal void Load(AgentModelConfiguration draft, bool reset = true)
    {
        idle.Stop();
        previous = draft.Model;
        automatic = draft.AutomaticFields;
        if (reset)
        {
            edited.Clear();
            effortEdited = false;
        }
        updating = true;
        if (!edited.Contains(display)) display.Text = draft.DisplayName;
        if (!edited.Contains(context)) context.Text = Format(draft.ContextWindow);
        if (!edited.Contains(output)) output.Text = Format(draft.MaxOutputTokens);
        if (!edited.Contains(efforts)) efforts.Text = string.Join(", ", draft.ReasoningEfforts);
        SetLevels(effortEdited || edited.Contains(efforts) ? Effort : draft.ReasoningEffort);
        updating = false;
        hint.IsVisible = draft.Model.Length > 0 && !draft.ProfileConfigured;
        hint.Text = AgentModelProfile.Find(draft.Model) != null ? Label("Filled") : Label("Unknown");
        Changed?.Invoke();
    }

    private static string Format(int tokens) => tokens > 0 ? tokens.ToString(CultureInfo.InvariantCulture) : "";

    internal string Summary
    {
        get
        {
            List<string> parts = [string.IsNullOrWhiteSpace(display.Text) ? previous ?? "" : display.Text.Trim()];
            if (!string.IsNullOrWhiteSpace(context.Text)) parts.Add(Label("BriefContext") + " " + context.Text.Trim());
            if (!string.IsNullOrWhiteSpace(output.Text)) parts.Add(Label("BriefOutput") + " " + output.Text.Trim());
            if (Effort != null) parts.Add(Label("BriefEffort") + " " + Effort);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>输出、上下文和默认思考档位均先校验再用于测试或保存。</summary>
    internal AgentModelConfiguration Apply(AgentModelConfiguration draft)
    {
        Flush();
        static int Tokens(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count)) return count;
            throw new ArgumentException(Label("Invalid"));
        }
        int size = Tokens(context.Text), limit = Tokens(output.Text);
        if (size > 0 && limit > size && !draft.HasOutputOverride) throw new ArgumentException(Label("Invalid"));
        string[] levels = AgentModelCatalog.NormalizeEfforts(efforts.Text).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (edited.Contains(display)) automatic &= ~ModelProfileFieldsAuto.Name;
        if (edited.Contains(context)) automatic &= ~ModelProfileFieldsAuto.Context;
        if (edited.Contains(output) || draft.HasOutputOverride) automatic &= ~ModelProfileFieldsAuto.Output;
        if (edited.Contains(efforts)) automatic &= ~(ModelProfileFieldsAuto.Efforts | ModelProfileFieldsAuto.DefaultEffort);
        if (effortEdited) automatic &= ~ModelProfileFieldsAuto.DefaultEffort;
        return draft with
        {
            DisplayName = display.Text?.Trim() ?? "", ContextWindow = size,
            MaxOutputTokens = draft.HasOutputOverride ? 0 : limit,
            ReasoningEfforts = levels, ReasoningEffort = Effort, ProfileConfigured = true, AutomaticFields = automatic
        };
    }
}
