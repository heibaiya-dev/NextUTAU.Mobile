using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.AgentModels;

/// <summary>引导与设置共用授权入口，自动关联账号下的可用计费组。</summary>
public sealed partial class YegouSetup : UserControl
{
    private CancellationTokenSource? pending;
    private bool manual;
    private IReadOnlyDictionary<string, YegouGroup> routes = new Dictionary<string, YegouGroup>();
    private CancellationTokenSource? lookup;
    private IReadOnlyList<string> personalModels = [];
    internal event Action? AutoUseRequested;
    private readonly ModelProfileFields profile = new();
    internal event Action? Changed;
    internal bool Busy => pending != null;
    internal string StatusMessage => Status.Text ?? "";
    private YegouGroup? Group => manual ? null : routes.GetValueOrDefault(Model);
    private string Model => manual ? ModelId.Text?.Trim() ?? "" : Models.SelectedItem as string ?? "";
    internal bool Ready => !Busy && Model.Length > 0 &&
        (manual ? !string.IsNullOrWhiteSpace(KeyBox.Text) : YegouApi.IsConnected && Group != null);

    /// <summary>只绑定交互事件，进入设置后再读取目录。</summary>
    public YegouSetup()
    {
        InitializeComponent();
        Details.Content = profile;
        profile.Bind(ModelId, new("", "", "", true));
        profile.Changed += () =>
        {
            Summary.Text = L.S("Profile.Details") + "  ·  " + profile.Summary;
            Changed?.Invoke();
        };
        Models.SelectionChanged += (_, _) =>
        {
            if (manual && Models.SelectedItem is string id)
            {
                ModelId.Text = id;
                profile.Flush();
            }
            if (!manual && Group is { } group && group.Models.Contains(Model))
                profile.Load(YegouApi.CreateDraft(group, Model));
            Details.IsVisible = Model.Length > 0;
            Price.IsVisible = !manual && Group != null && Model.Length > 0;
            Price.Text = Price.IsVisible ? $"{Group} · {Group!.Price(Model)}" : "";
            Changed?.Invoke();
        };
        KeyBox.TextChanged += (_, _) =>
        {
            personalModels = [];
            SetModels([]);
            Message("");
            QueueLookup();
        };
        ModelId.TextChanged += (_, _) =>
        {
            if (Models.SelectedItem is string id && id != Model) Models.SelectedItem = null;
            if (manual) Details.IsVisible = Model.Length > 0;
            Changed?.Invoke();
        };
    }

    private static string Text(string key) => L.S("Guide." + key);

    /// <summary>关闭弹窗、跳过设置或切换到已有服务时清除临时输入。</summary>
    internal void Clear()
    {
        Cancel();
        personalModels = [];
        KeyBox.Text = ModelId.Text = "";
        Details.IsVisible = Details.IsExpanded = false;
        profile.Load(new("", "", "", true));
        routes = new Dictionary<string, YegouGroup>();
        SetModels([]);
        Message("");
    }

    internal void Cancel()
    {
        lookup?.Cancel();
        pending?.Cancel();
    }
    private void CancelAction(object? sender, RoutedEventArgs args) => Cancel();

    internal void Prepare(bool autoConnect = false)
    {
        StorageWarning.IsVisible = !AgentSecretProtection.Available;
        Fields.IsVisible = true;
        SetMode(false, autoConnect);
    }

    private void SwitchMode(object? sender, RoutedEventArgs args) => SetMode(!manual);

    private void SetMode(bool useKey, bool autoConnect = false)
    {
        Clear();
        manual = useKey;
        Manual.IsVisible = ModelId.IsVisible = manual;
        Account.IsVisible = !manual;
        KeyHelp.Text = Text("Protected") + "\n" + YegouApi.Endpoint;
        SwitchButton.IsVisible = AgentSecretProtection.Available;
        SwitchButton.Content = Text(manual ? "UseLogin" : "UseKey");
        UpdateAccount();
        if (Fields.IsVisible && !manual && YegouApi.IsConnected) _ = LoadAsync(refresh: false, autoConnect: autoConnect);
    }

    private void UpdateAccount()
    {
        bool connected = YegouApi.IsConnected;
        AccountActions.IsVisible = !connected;
        Connected.IsVisible = connected;
        LoginHelp.Text = connected ? Text("Connected") : string.Format(Text("LoginHint"), YegouApi.Affiliate);
        Changed?.Invoke();
    }

    private void Message(string message)
    {
        Status.Text = message;
        Status.IsVisible = message.Length > 0;
    }

    private string ReadKey()
    {
        string key = KeyBox.Text?.Trim() ?? "";
        if (key.Length == 0 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
            throw new ArgumentException(Text("InvalidKey"));
        return key;
    }

    private void SetModels(IReadOnlyList<string> models, string? selected = null, bool suggest = true)
    {
        Models.ItemsSource = models;
        Models.SelectedItem = string.IsNullOrEmpty(selected) ? (suggest ? AgentModelProfile.Suggest(models) : null) :
            models.Contains(selected) ? selected : null;
        Models.IsVisible = models.Count > 0;
        Changed?.Invoke();
    }

    private async void OpenKeys(object? sender, RoutedEventArgs args)
    {
        string link = YegouApi.Issuer + "/console/token";
        try
        {
            if (await OpenBrowserAsync(link)) return;
        }
        catch (Exception) { }
        Message(Text("OpenFailed") + " " + link);
    }

    private static async Task<bool> OpenBrowserAsync(string url) =>
        (await ExternalUrlService.OpenAsync(url)).Succeeded;

    /// <summary>仅在用户点击注册后打开含邀请码的注册链接。</summary>
    internal async Task OpenRegistrationAsync()
    {
        try
        {
            if (await OpenBrowserAsync(YegouApi.SignUpUrl))
            {
                Message(Text("AfterRegistration"));
                return;
            }
        }
        catch (Exception) { }
        Message(Text("OpenFailed") + " " + YegouApi.SignUpUrl);
    }
    private async void Register(object? sender, RoutedEventArgs args) => await OpenRegistrationAsync();
    internal Task AuthorizeAsync() => LoadAsync(login: !YegouApi.IsConnected);

    /// <summary>引导首页只连接账号，不使用返回上一步前输入的个人密钥。</summary>
    internal async Task<bool> AuthorizeFromGuideAsync()
    {
        if (Busy) return false;
        Clear();
        manual = false;
        await AuthorizeAsync();
        return Ready;
    }

    private async void Login(object? sender, RoutedEventArgs args) => await AuthorizeAsync();
    private async void Refresh(object? sender, RoutedEventArgs args) => await LoadAsync();

    /// <summary>等待个人密钥输入停止后自动获取列表，切换模式或关闭时取消。</summary>
    private async void QueueLookup()
    {
        lookup?.Cancel();
        if (!manual || Busy || KeyBox.Text?.Trim() is not { Length: >= 16 } key || key.Any(char.IsWhiteSpace)) return;
        using CancellationTokenSource delay = lookup = new();
        try
        {
            await Task.Delay(900, delay.Token);
            if (!delay.IsCancellationRequested && IsEffectivelyVisible && manual) await LoadAsync();
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(lookup, delay)) lookup = null; }
    }

    /// <summary>授权后合并账号目录，个人密钥模式只读取当前密钥可用的模型。</summary>
    private async Task LoadAsync(bool login = false, bool refresh = true, bool autoConnect = false)
    {
        lookup?.Cancel();
        bool autoUse = false;
        await RunAsync(async token =>
        {
            string selected = Model;
            if (manual)
            {
                string key;
                try { key = ReadKey(); }
                catch (ArgumentException) { Message(Text("InvalidKey")); return; }
                IReadOnlyList<string> models = await YegouApi.GetModelsAsync(key, token);
                token.ThrowIfCancellationRequested();
                personalModels = models;
                SetModels(models, selected);
                Message(models.Count == 0 ? Text("ModelId") : "");
                return;
            }
            if (login)
            {
                Message(Text("Waiting"));
                await YegouApi.LoginAsync(OpenBrowserAsync, token);
                Message(Text("Loading"));
            }
            IReadOnlyList<YegouGroup> groups = await YegouApi.GetGroupsAsync(token, refresh);
            token.ThrowIfCancellationRequested();
            bool needsSetup = !AgentModelCatalog.Models.Any(m => m.IsValid);
            routes = AgentModelCatalog.ImportAuthorizedModels(groups);
            string? choice = YegouApi.ChooseModel(routes, selected);
            SetModels([.. routes.Keys], choice, suggest: false);
            Message(choice == null ? Text("NoChatModels") : string.Format(Text("ModelsAdded"), routes.Count));
            autoUse = choice != null && (login || autoConnect || needsSetup);
        });
        if (autoUse && Ready && IsEffectivelyVisible) AutoUseRequested?.Invoke();
    }

    private async void Disconnect(object? sender, RoutedEventArgs args)
    {
        if (await OptionConfirmPopupService.ShowAsync(Text("Disconnect"), Text("DisconnectHint"),
            [new OptionConfirmOption(L.S("Common.Cancel"), "no", isDefault: true),
                new OptionConfirmOption(Text("Disconnect"), "yes", isDestructive: true)]) != "yes") return;
        await RunAsync(async token =>
        {
            bool confirmed = await YegouApi.DisconnectAsync(token);
            routes = new Dictionary<string, YegouGroup>();
            SetModels([]);
            Message(confirmed ? "" : Text("RevokeFailed"));
        });
    }

    /// <summary>同一时间仅允许一个操作，不显示或记录请求网址、密钥及原始异常。</summary>
    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (Busy) return;
        using CancellationTokenSource source = new();
        pending = source;
        Fields.IsEnabled = false;
        CancelButton.IsVisible = true;
        Message(Text("Loading"));
        Changed?.Invoke();
        try { await operation(source.Token); }
        catch (OperationCanceledException) { Message(Text("AuthCancelled")); }
        catch (InvalidOperationException e) when (e.Message.Contains("野狗 API", StringComparison.Ordinal))
        {
            Message(e.Message);
        }
        catch (Exception) { Message(Text("Failed")); }
        finally
        {
            pending = null;
            Fields.IsEnabled = true;
            CancelButton.IsVisible = false;
            UpdateAccount();
        }
    }

    /// <summary>测试不保存凭证，托管模型由网络层按分组领取临时密钥。</summary>
    internal AgentModelConfiguration Draft()
    {
        if (!Ready || !YegouApi.IsChatModel(Model)) throw new ArgumentException(Text("Unavailable"));
        return profile.Apply(manual ? new AgentModelConfiguration(YegouApi.Endpoint, Model, ReadKey(), true)
            : YegouApi.CreateDraft(Group!, Model));
    }

    /// <summary>个人密钥使用普通加密渠道，授权渠道只保存分组与模型标识。</summary>
    internal AgentModelConfiguration SaveModel()
    {
        AgentModelConfiguration draft = Draft();
        AgentModelCatalog.MigrateLegacyIfNeeded();
        if (!manual) return YegouApi.SaveModel(Group!, draft.Model, draft);
        AgentModelChannel channel = new AgentModelChannel(AgentModelCatalog.NewChannelId(), "野狗 API", YegouApi.Endpoint)
            .WithNewKey(draft.ApiKey);
        AgentModelConfiguration model = profile.Apply(channel.CreateModelDraft(draft.Model));
        YegouApi.SaveChannelModels(channel, model, personalModels);
        return model;
    }
}
