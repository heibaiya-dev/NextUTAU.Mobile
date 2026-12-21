using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;
using OpenUtauMobile.AgentExtensions;

namespace OpenUtauMobile.AgentModels;

/// <summary>在手机端编辑桌面 Agent 的同一份渠道、模型与槽位配置。</summary>
public sealed class ModelPanel : StudioPanel
{
    private readonly TextBlock syncStatus = Text("", 13);
    private ModelPanel() : base("模型服务与扩展")
    {
        AttachedToVisualTree += (_, _) =>
        {
            syncStatus.Text = AgentModelSync.Status;
            AgentModelSync.Updated += OnModelsUpdated;
        };
        DetachedFromVisualTree += (_, _) => AgentModelSync.Updated -= OnModelsUpdated;
        Library();
    }

    private void OnModelsUpdated() => Avalonia.Threading.Dispatcher.UIThread.Post(() => syncStatus.Text = AgentModelSync.Status);
    public static Task ShowAsync() => new ModelPanel().Open();

    private void Library()
    {
        Body.Children.Clear(); Top();
        var all = AgentModelCatalog.Models.Where(m => m.IsValid).ToList();
        Add(Text("对话模型", 18, true), Text("发送后，指令、必要的工程信息及工具结果会交给所选服务。没有密钥仍可使用工程操作和本地扒谱。", 13),
            syncStatus, Action("野狗 API · 官方 API 站推荐", OpenYegou, true),
            Action("自定义渠道", () => Edit(new(AgentModelCatalog.NewChannelId(), "", ""), null, "")));
        foreach (var channel in AgentModelCatalog.Channels)
        {
            var models = AgentModelCatalog.ChannelModels(channel.Id);
            string state = !channel.Enabled ? " · 已停用" : !YegouApi.IsManaged(channel) ? "" :
                YegouApi.IsConnectedChannel(channel) ? " · 已授权" : " · 需连接对应账号";
            Add(Text(channel.Name + state, 17, true), Text(channel.Endpoint, 12));
            foreach (var m in models) Add(Action($"{m.Name}   ·   {(m.Enabled ? "编辑" : "停用中")}", () => Edit(channel, m, m.Model)));
            Add(Row(Action("编辑渠道", () => Edit(channel, null, "", channelOnly: true)), Action("＋ 模型", () => {
                if (YegouApi.IsManaged(channel)) OpenYegou();
                else Edit(channel, null, "");
            }), ButtonFor("移除渠道", async () => {
                if (!await Confirm("移除渠道", $"删除 {channel.Name} 和其 {models.Count} 个模型？这不会删除会话。", "移除")) return;
                AgentModelCatalog.RemoveChannel(channel.Id); Library();
            })));
        }
        if (all.Count > 0)
        {
            string[] labels = [.. all.Select(m => $"{m.Provider} · {m.Name}")];
            ComboBox main = Choices(labels, Math.Max(0, all.FindIndex(m => m.Id == Preferences.Default.AssistantSelectedModelId)));
            ComboBox summary = Choices(["跟随会话", .. labels], all.FindIndex(m => m.Id == AgentModelCatalog.SummaryModelId) + 1);
            Add(Text("模型分工", 17, true), Text("新会话默认模型", 13), main, Text("摘要与上下文压缩", 13), summary,
                Text("子代理候选", 15, true), Text("不指定候选时沿用会话模型。允许委派需要在权限页单独开启。", 13));
            List<(CheckBox Choice, TextBox Role, string Id)> rows = [];
            foreach (var entry in all)
            {
                var existing = AgentModelCatalog.SubAgentChoices.FirstOrDefault(m => m.ModelId == entry.Id);
                var choice = Check(entry.Provider + " · " + entry.Name, existing != null);
                var role = Field(existing?.Description ?? "", "用途，例如和声编写、音素检查");
                role.IsVisible = existing != null;
                choice.IsCheckedChanged += (_, _) => role.IsVisible = choice.IsChecked == true;
                rows.Add((choice, role, entry.Id)); Add(choice, role);
            }
            Add(Action("保存模型分工", () => {
                if (main.SelectedIndex < 0) return;
                AgentModelCatalog.SetModelSlots(all[main.SelectedIndex].Id, summary.SelectedIndex > 0 ? all[summary.SelectedIndex-1].Id : "",
                    rows.Where(row => row.Choice.IsChecked == true).Select(row => new AgentSubAgentModelChoice(row.Id, row.Role.Text?.Trim() ?? "")));
                Info("已保存。已有会话可在输入框下切换模型。");
            }, true));
        }
        Add(ButtonFor("技能、记忆、网页权限与 MCP", ExtensionsPanel.ShowAsync));
    }

    /// <summary>授权后自动添加对话模型，可随后在这里管理授权。</summary>
    private void OpenYegou()
    {
        Body.Children.Clear();
        Top();
        YegouSetup setup = new();
        void Activate()
        {
            var added = setup.SaveModel();
            if (AgentModelCatalog.Select(added.Id) == null) throw new ArgumentException("请刷新模型目录后重试。");
            Library();
            Info($"已自动配置野狗 API，默认使用 {added.Name}。");
        }
        var save = Action("设为默认模型", Activate, true);
        setup.AutoUseRequested += () =>
        {
            try { Activate(); }
            catch (Exception) { Info("模型未能启用，请检查账号权限和本地设置。"); }
        };
        setup.Changed += () => save.IsEnabled = setup.Ready;
        setup.DetachedFromVisualTree += (_, _) => setup.Clear();
        Add(Action("‹ 返回渠道列表", Library), Text("野狗 API · 官方 API 站推荐", 17, true), setup, save);
        setup.Prepare();
    }

    private void Edit(AgentModelChannel source, AgentModelConfiguration? existing, string preset, bool channelOnly = false)
    {
        Body.Children.Clear(); Top();
        var channelName = Field(source.Name, "渠道名称");
        var address = Field(source.Endpoint, "https://服务地址/v1");
        var anonymous = Check("服务无需密钥", source.AllowAnonymous);
        var key = Field("", source.HasKey ? "已加密保存，留空保留" : "API Key", true);
        var enabled = Check("启用整个渠道", source.Enabled);
        var requestType = Choices(["自动识别", "Chat Completions", "Responses"],
            Enum.IsDefined(source.RequestType) ? (int)source.RequestType : 0);
        Avalonia.Automation.AutomationProperties.SetName(requestType, "请求类型");
        address.TextChanged += (_, _) => { if (address.Text != source.Endpoint) key.Text = ""; };
        anonymous.IsCheckedChanged += (_, _) => { if (anonymous.IsChecked == true) key.Text = ""; key.IsEnabled = anonymous.IsChecked != true; };
        key.IsEnabled = !source.AllowAnonymous;
        bool managed = YegouApi.IsManaged(source);
        key.IsVisible = anonymous.IsVisible = !managed;
        address.IsReadOnly = managed;
        AgentModelChannel Channel()
        {
            var draft = source with
            {
                Name = channelName.Text?.Trim() ?? "",
                Enabled = enabled.IsChecked == true,
                RequestType = (AgentRequestType)requestType.SelectedIndex,
            };
            if (managed) return draft;
            var endpoint = address.Text?.Trim().TrimEnd('/') ?? "";
            if (!AgentModelCatalog.IsChannelEndpoint(endpoint)) throw new ArgumentException("需填写不含凭据、查询参数和片段的 HTTPS Base URL。");
            draft = draft with { Endpoint = endpoint, AllowAnonymous = anonymous.IsChecked == true };
            if (draft.AllowAnonymous) return draft with { ProtectedKey = "", KeyEnvironment = "" };
            if (key.Text?.Trim() is { Length: > 0 } token)
            {
                if (token.Any(char.IsControl)) throw new ArgumentException("密钥中不能有换行或控制字符。");
                return draft.WithNewKey(token);
            }
            if (!draft.HasKey || endpoint != source.Endpoint) throw new ArgumentException("首次设置或更换服务地址后需重新输入密钥。");
            return draft;
        }
        Add(Action("‹ 返回渠道列表", Library), Text("服务渠道", 17, true), channelName, address);
        if (channelOnly || source.Endpoint.Length == 0) Add(Text("请求类型", 13), requestType);
        Add(key, anonymous, enabled, Text(managed ? "使用野狗 API 账号授权。添加模型或断开连接请返回渠道列表，选择野狗 API。"
            : "此处修改将作用于渠道下的所有模型。Android 使用设备密钥库加密保存 API Key。", 13));
        if (channelOnly)
        {
            Add(Action("保存渠道", () => {
                var draft = Channel();
                AgentModelCatalog.SaveChannel(draft, AgentModelCatalog.ChannelModels(draft.Id));
                key.Text = ""; Library(); Info("已保存渠道。");
            }, true));
            return;
        }

        var entry = existing ?? source.CreateModelDraft(preset);
        var model = Field(entry.Model, "模型 ID");
        model.IsReadOnly = managed;
        ModelProfileFields profile = new();
        profile.Bind(model, entry);
        var active = Check("启用此模型", entry.Enabled);
        var extra = Field(entry.ExtraBodyJson ?? "", "额外 JSON 请求参数（可选，不要填密钥）");
        var demote = Check("将中途系统消息转为用户消息", entry.DemoteNonLeadingSystem);
        var available = AgentModelSync.AvailableModels(source);
        var discovered = Choices([.. available], -1);
        discovered.IsVisible = available.Count > 0;
        discovered.PlaceholderText = "选择已同步的模型";
        discovered.SelectionChanged += (_, _) =>
        {
            if (discovered.SelectedItem is not string id) return;
            model.Text = id;
            profile.Flush();
        };
        AgentModelConfiguration Model()
        {
            var draft = profile.Apply(entry with
            {
                Model = model.Text?.Trim() ?? "", Enabled = active.IsChecked == true,
                ChannelId = source.Id, ExtraBodyJson = extra.Text?.Trim(), DemoteNonLeadingSystem = demote.IsChecked == true
            });
            if (!draft.HasValidReasoningEffort || !draft.HasValidExtraBody || draft.Model.Length == 0) throw new ArgumentException("请核对模型 ID、思考档位与 JSON 参数。");
            return draft;
        }
        if (!managed) Add(ButtonFor("从服务获取模型列表", async () => {
                var channel = Channel();
                using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
                using var req = new HttpRequestMessage(HttpMethod.Get, AgentModelConfiguration.BaseEndpoint(channel.Endpoint) + "/models");
                if (!channel.AllowAnonymous) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", channel.ResolveKey());
                using var response = await http.SendAsync(req); response.EnsureSuccessStatusCode();
                var ids = AgentModelDiscovery.Parse(await response.Content.ReadAsStringAsync());
                if (YegouApi.IsService(channel.Endpoint)) ids = [.. ids.Where(YegouApi.IsChatModel)];
                discovered.ItemsSource = ids; discovered.IsVisible = ids.Count > 0;
                Info(ids.Count == 0 ? "未返回模型，可手动填写。" : $"找到 {ids.Count} 个模型，请选择。");
            }), discovered);
        Add(Text("模型", 17, true), model, profile, active, extra, demote,
            Row(ButtonFor("测试连接", async () => {
                var channel = Channel(); var config = channel.Resolve(Model()); config.ThrowIfInvalid();
                if (!await Confirm("测试模型", $"向 {new Uri(channel.Endpoint).Host} 发送一条简短问候，可能产生费用，不发送工程内容。", "测试")) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                using var client = new AgentModelClient(config);
                await client.CompleteAsync([AgentMessage.User("请只回答 OK。")], [], timeout.Token);
                Info("模型已返回回复。工具调用能力需要在会话中验证。");
            }), Action("保存模型", () => {
                var draft = Channel(); var modelDraft = Model();
                var others = AgentModelCatalog.ChannelModels(draft.Id).Where(m => m.Id != modelDraft.Id).ToList();
                if (others.Any(m => m.Model == modelDraft.Model)) throw new ArgumentException("该渠道已存在同名模型。");
                AgentModelCatalog.SaveChannel(draft, others.Append(modelDraft));
                key.Text = ""; Library(); Info("已保存模型。可从输入框下方选择使用。");
            }, true)));
        if (existing != null) Add(ButtonFor("移除此模型", async () => {
            if (!await Confirm("移除模型", existing.Name, "移除")) return;
            AgentModelCatalog.SaveChannel(source, AgentModelCatalog.ChannelModels(source.Id).Where(m => m.Id != existing.Id)); Library();
        }));
    }
}
