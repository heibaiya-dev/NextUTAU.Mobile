using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Assistant.Extensions;
using OpenUtau.Core.Util;
using OpenUtauMobile.AgentModels;
using OpenUtauMobile.Storage;

namespace OpenUtauMobile.AgentExtensions;

public sealed class ExtensionsPanel : StudioPanel
{
    private readonly AgentSkillRegistry skills = new();
    private readonly AgentMemoryStore memory = new();
    private readonly AgentMcpStore servers = AgentMcpStore.Default;
    private ExtensionsPanel() : base("技能与扩展") { Permissions(); }
    public static Task ShowAsync() => new ExtensionsPanel().Open();

    private void Tabs()
    {
        Body.Children.Clear(); Top();
        Add(Row(Action("权限", Permissions), Action("技能", Skills), Action("记忆", Memory), Action("MCP", Mcp)));
    }

    private void Permissions()
    {
        Tabs(); var p = Preferences.Default;
        var custom = Field(p.AssistantCustomInstructions, "例如：只修改选中的音符"); custom.AcceptsReturn = true; custom.MinHeight = 80;
        var team = Check("允许模型分派子代理（额外调用计费）", p.AssistantAllowSubAgents);
        var remember = Check("允许读取及新增本地记忆", p.AssistantMemoryEnabled);
        var create = Check("允许通过确认创建技能", p.AssistantAllowSkillCreation);
        var fetch = Check("允许读取公开网页", p.AssistantFetchEnabled);
        var web = AgentWebSearchSettings.Load(p);
        var search = Check("允许网页搜索", web.Enabled);
        var provider = Choices(Enum.GetNames<AgentWebSearchProvider>(), (int)web.Provider);
        var mode = Choices(["搜索 API", "Bing HTML"], (int)web.Mode);
        var key = Field("", "搜索 API Key · 留空保留", true);
        var clear = Check("清除此搜索渠道已保存的密钥", false);
        var url = Field(web.CustomUrl, "自定义 HTTPS 地址");
        var protocol = Choices(Enum.GetNames<AgentSearchApiProtocol>(), (int)web.CustomProtocol);
        provider.SelectionChanged += (_, _) => { key.Text = ""; clear.IsChecked = false; };
        Add(Text("自定义指令", 17, true), custom, team, remember, create, Text("网页与权限", 17, true),
            Text("开启后，搜索词或请求地址会发送至对应服务。修改后请保存，再切换页面。", 13), search, fetch,
            mode, provider, key, clear, Text("自建服务 · 协议与地址", 13), protocol, url,
            Action("保存权限和指令", () => {
                if ((AgentWebSearchProvider)provider.SelectedIndex == AgentWebSearchProvider.Custom &&
                    (AgentWebSearchMode)mode.SelectedIndex == AgentWebSearchMode.Api && !AgentModelCatalog.IsChannelEndpoint(url.Text ?? ""))
                    throw new ArgumentException("自定义搜索服务须使用 HTTPS。");
                if (web.Provider == AgentWebSearchProvider.Custom && web.CustomUrl != url.Text && clear.IsChecked != true &&
                    web.ApiKey.Length != 0 && string.IsNullOrWhiteSpace(key.Text)) throw new ArgumentException("地址变化后请清除或重新填写密钥。");
                AgentWebSearchSettings.Save(p, search.IsChecked == true, (AgentWebSearchMode)mode.SelectedIndex,
                    (AgentWebSearchProvider)provider.SelectedIndex, key.Text ?? "", clear.IsChecked == true,
                    url.Text ?? "", (AgentSearchApiProtocol)protocol.SelectedIndex, web.HtmlEndpoint);
                p.AssistantAllowSubAgents = team.IsChecked == true; p.AssistantAllowSkillCreation = create.IsChecked == true;
                p.AssistantFetchEnabled = fetch.IsChecked == true; p.AssistantMemoryEnabled = remember.IsChecked == true;
                p.AssistantCustomInstructions = custom.Text?.Trim() ?? ""; Preferences.Save(); key.Text = "";
                Info("设置已保存，将用于下一轮请求。");
            }, true));
    }

    private void Skills()
    {
        Tabs(); var importer = new AgentSkillImporter(skills); var address = Field("", "公开 GitHub 或 GitLab 仓库 HTTPS 地址");
        Add(Text("本机技能", 17, true), Text("只导入技能说明，新技能默认停用。核对内容后再启用。", 13),
            ButtonFor("导入 Markdown / ZIP", async () => {
                var provider = StorageProviderFactory.GetStorageProvider() ?? throw new IOException("文件选择器不可用。");
                using var file = (await provider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择技能", AllowMultiple = false })).FirstOrDefault();
                if (file == null) return;
                await using var input = await file.OpenReadAsync();
                var result = await importer.ImportStreamAsync(input, file.Name); Skills(); Info($"新导入 {result.Imported.Count} 项，跳过 {result.Skipped.Count} 项。");
            }), address, ButtonFor("从公开仓库导入", async () => {
                if (!await Confirm("下载技能", "将联网读取所填公开仓库的技能说明，是否继续？", "下载")) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var result = await importer.ImportGitAsync(address.Text ?? "", timeout.Token); Skills(); Info($"导入 {result.Imported.Count} 项。");
            }));
        foreach (var item in skills.GetSkills())
        {
            Add(Text(item.Name + (item.BuiltIn ? " · 内置" : ""), 16, true), Text(item.Description, 13),
                Row(Action("查看", () => { Tabs(); Add(Text(item.Name, 17, true), Text(skills.Read(item.Name)), Action("返回列表", Skills)); }),
                    Action(item.Enabled ? "停用" : "启用", () => { skills.SetEnabled(item.Name, !item.Enabled); Skills(); })));
            if (!item.BuiltIn) Add(ButtonFor("删除技能", async () => { if (await Confirm("删除技能", item.Name, "删除")) { skills.Remove(item.Name); Skills(); } }));
        }
    }

    private void Memory()
    {
        Tabs(); var text = Field("", "要让后续会话记住的偏好");
        Add(Text("本地记忆", 17, true), Text("启用记忆时，这些内容会随请求发给对话模型。不要存放密钥。", 13), text,
            Action("添加记忆", () => { memory.Add(text.Text?.Trim() ?? ""); Memory(); }));
        foreach (string note in memory.List()) Add(Text(note), Action("忘记此条", () => { memory.Forget(note); Memory(); }));
    }

    private void Mcp()
    {
        Tabs(); var name = Field("", "名称"); var url = Field("", "https://…/mcp");
        AgentMcpServer Draft() => new() { Transport = AgentMcpTransport.Http, Name = name.Text ?? "", Url = url.Text ?? "", Enabled = false };
        Add(Text("远程 MCP", 17, true), Text("仅支持无需凭据的 HTTPS 服务。新建后默认关闭，启用后会话可向它请求工具。不在手机上启动本地进程。", 13), name, url,
            Row(ButtonFor("测试连接", async () => {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var result = await AgentMcpManager.TestAsync(Draft(), timeout.Token); Info(result.Message + " " + string.Join("、", result.ToolNames.Take(6)));
            }), Action("添加服务", () => { servers.Save(Draft()); Mcp(); }, true)));
        foreach (var server in servers.List())
            Add(Text(server.Name, 16, true), Text(server.Url, 13), Row(Action(server.Enabled ? "停用" : "启用", () => {
                servers.Save(server with { Enabled = !server.Enabled }); Mcp();
            }), ButtonFor("移除", async () => { if (await Confirm("移除 MCP", server.Name, "移除")) { servers.Remove(server.Id); Mcp(); } })));
    }
}
