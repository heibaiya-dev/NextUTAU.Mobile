using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;

namespace OpenUtauMobile.NextAssistant;

/// <summary>仅驻留在当前弹窗的纯文本问答，不保留认证信息和附加摘要。</summary>
internal sealed record ChatTurn(string Question, string Answer, bool Shared);

public partial class AgentPanel
{
    private readonly ObservableCollection<ChatTurn> turns = [];
    private CancellationTokenSource? sending;

    /// <summary>唯一请求入口是用户点击授权发送，切换页面与编辑配置不联网。</summary>
    private void ConnectChat(AgentTools tools)
    {
        Transcript.ItemsSource = turns;
        Endpoint.TextChanging += (_, _) => ApiKey.Text = null;
        ResetChat.Click += (_, _) => ClearChat();
        Stop.Click += (_, _) => sending?.Cancel();
        ShareSummary.IsCheckedChanged += (_, _) =>
        {
            SummaryPreview.IsVisible = ShareSummary.IsChecked == true;
            SummaryPreview.Text = SummaryPreview.IsVisible && tools.IsReady ? tools.AnonymousSummary() : null;
        };
        Send.Click += async (_, _) => await SendAsync(tools);
    }

    private void ClearChat()
    {
        sending?.Cancel();
        Question.IsUndoEnabled = false;
        ApiKey.Text = Question.Text = null;
        Question.IsUndoEnabled = true;
        ShareSummary.IsChecked = false;
        turns.Clear();
        ServiceFields.IsVisible = true;
        ActiveService.IsVisible = ChatStatus.IsVisible = false;
    }

    private void Status(string message)
    {
        ChatStatus.Text = message;
        ChatStatus.IsVisible = true;
        Dispatcher.UIThread.Post(() => ChatScroll.Offset = new Vector(0, ChatScroll.Extent.Height), DispatcherPriority.Loaded);
    }

    private async Task SendAsync(AgentTools tools)
    {
        if (sending != null) return;
        string address = Endpoint.Text?.Trim().TrimEnd('/') ?? "";
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? service) || service.Scheme != Uri.UriSchemeHttps ||
            service.UserInfo.Length != 0 || service.Query.Length != 0 || service.Fragment.Length != 0)
        {
            Status("请填写 HTTPS 基址，不要包含账号、密钥、查询参数或片段标记。");
            return;
        }
        string model = Model.Text?.Trim() ?? "";
        string question = Question.Text?.Trim() ?? "";
        if (model.Length == 0 || question.Length == 0)
        {
            Status("请填写模型名称和问题。");
            return;
        }
        if (ContainsPath(model) || ContainsPath(question))
        {
            Status("请移除模型名称或问题中的本地路径后再发送。");
            return;
        }
        bool share = ShareSummary.IsChecked == true;
        if (share && (!tools.IsReady || SummaryPreview.Text != tools.AnonymousSummary()))
        {
            ShareSummary.IsChecked = false;
            Status("工程已变化，请重新勾选并核对摘要。");
            return;
        }

        using CancellationTokenSource cancellation = new();
        sending = cancellation;
        ServiceFields.IsEnabled = Composer.IsEnabled = ResetChat.IsEnabled = false;
        Stop.IsVisible = true;
        Status($"正在等待 {service.Host} 的回复…");
        try
        {
            string url = address.EndsWith("/chat/completions", StringComparison.Ordinal) ? address : address + "/chat/completions";
            string answer = await AskAsync(url, model, question, share ? SummaryPreview.Text : null, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            turns.Add(new(question, answer, share));
            if (turns.Count > 3) turns.RemoveAt(0);
            Question.Text = null;
            ShareSummary.IsChecked = false;
            ServiceFields.IsVisible = false;
            ServiceLabel.Text = $"{service.Host} · {model}";
            ActiveService.IsVisible = true;
            ChatStatus.IsVisible = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (turns.Count == 0) return;
                double top = Transcript.Bounds.Y + (Transcript.ContainerFromIndex(turns.Count - 1)?.Bounds.Y ?? 0);
                ChatScroll.Offset = new Vector(0, top);
            }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException)
        {
            Status(cancellation.IsCancellationRequested ? "已停止等待。" : "请求超时，请稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            Status(ex.StatusCode is { } code ? $"服务返回 HTTP {(int)code}，请检查地址、密钥和模型。" : "请求失败，请检查网络和服务地址。");
        }
        catch (Exception)
        {
            // 不记录异常、请求或响应，防止服务端错误内容回显认证信息。
            Status("没有收到可用的文本回复，请核对 Chat Completions 兼容性。");
        }
        finally
        {
            sending = null;
            Stop.IsVisible = false;
            ServiceFields.IsEnabled = Composer.IsEnabled = ResetChat.IsEnabled = true;
        }
    }

    // 工程路径不进入请求；额外拦截手动粘贴的常见设备路径。
    private static bool ContainsPath(string text) => Regex.IsMatch(text,
        @"(?i)(?<![a-z])[a-z]:[\\/]|\\\\|(?:file|content)://|/(?:sdcard|storage|data/user|users|home|private|var/mobile)/");

    /// <summary>凭据只用于此次请求头，不跟随重定向，不调用工具或上传本地文件。</summary>
    private async Task<string> AskAsync(string url, string model, string question, string? summary, CancellationToken token)
    {
        static JsonObject Message(string role, string text) => new() { ["role"] = role, ["content"] = text };
        JsonArray messages = [Message("system", "你是 NEXTUTAU 调音顾问，只用简体中文提供简洁的文字建议。你不能执行操作、读取文件或修改工程。")];
        foreach (ChatTurn turn in turns.Where(turn => !turn.Shared && !ContainsPath(turn.Answer)))
        {
            messages.Add(Message("user", turn.Question));
            messages.Add(Message("assistant", turn.Answer));
        }
        messages.Add(Message("user", summary == null ? question : $"{question}\n\n匿名工程摘要：\n{summary}"));
        JsonObject body = new() { ["model"] = model, ["messages"] = messages };
        using HttpRequestMessage request = new(HttpMethod.Post, url);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        string? key = ApiKey.Text?.Trim();
        if (!string.IsNullOrEmpty(key))
        {
            if (question.Contains(key) || model.Contains(key) || url.Contains(key)) throw new FormatException();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 256 * 1024
        };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using JsonDocument result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        string? answer = result.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(answer) || (!string.IsNullOrEmpty(key) && answer.Contains(key))) throw new JsonException();
        return answer.Trim();
    }
}
