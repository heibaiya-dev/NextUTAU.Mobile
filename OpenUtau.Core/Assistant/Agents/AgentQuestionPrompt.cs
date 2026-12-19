using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Assistant.Agents {
    public sealed record AgentQuestionOption(string Label, string Description);
    public sealed record AgentQuestionItem(string Header, string Question, IReadOnlyList<AgentQuestionOption> Options, bool Multiple);
    public sealed record AgentQuestionAnswer(IReadOnlyList<int> Choices, string Text);

    // Each displayed card owns one completion; a late submit cannot answer a newer question.
    public sealed class AgentQuestionPrompt {
        public const int MaxQuestions = 6, MaxOptions = 8, MaxAnswerLength = 2000;
        readonly TaskCompletionSource<AgentQuestionAnswer[]?> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<AgentQuestionItem> Questions { get; }
        public string Summary => string.Join("\n\n", Questions.Select(item => item.Options.Count == 0 ? item.Question
            : item.Question + "\n" + string.Join("\n", item.Options.Select(option => "• " + option.Label))));

        AgentQuestionPrompt(IReadOnlyList<AgentQuestionItem> questions) => Questions = questions;

        internal static AgentQuestionPrompt Parse(JsonElement args) {
            static string Read(JsonElement obj, string key, int limit, bool required = false) {
                if (!obj.TryGetProperty(key, out var element)) {
                    if (required) throw new AssistantToolException($"{key} 不能为空。");
                    return "";
                }
                if (element.ValueKind != JsonValueKind.String) throw new AssistantToolException($"{key} 必须是文本。");
                string text = element.GetString()!.Trim();
                if (required && text.Length == 0) throw new AssistantToolException($"{key} 不能为空。");
                if (text.Length > limit) throw new AssistantToolException($"{key} 最长 {limit} 字符。");
                return text;
            }
            var items = new List<AgentQuestionItem>();
            bool legacy = !args.TryGetProperty("questions", out var questions);
            if (!legacy && (questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() is < 1 or > MaxQuestions))
                throw new AssistantToolException($"questions 必须包含 1–{MaxQuestions} 个问题。");
            foreach (var item in legacy ? new[] { args } : questions.EnumerateArray().ToArray()) {
                if (item.ValueKind != JsonValueKind.Object) throw new AssistantToolException("每个问题必须是 JSON 对象。");
                var options = new List<AgentQuestionOption>();
                if (item.TryGetProperty("options", out var opts)) {
                    if (opts.ValueKind != JsonValueKind.Array || opts.GetArrayLength() > MaxOptions)
                        throw new AssistantToolException($"每题最多 {MaxOptions} 个选项。");
                    foreach (var opt in opts.EnumerateArray()) {
                        if (legacy && opt.ValueKind == JsonValueKind.String && opt.GetString()?.Trim() is { Length: > 0 and <= 100 } label)
                            options.Add(new(label, ""));
                        else if (opt.ValueKind == JsonValueKind.Object)
                            options.Add(new(Read(opt, "label", 100, true), Read(opt, "description", 300)));
                        else throw new AssistantToolException("每个选项都需要非空 label。");
                    }
                }
                bool multiple = false;
                if (item.TryGetProperty("multiple", out var flag)) {
                    if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AssistantToolException("multiple 必须为布尔值。");
                    multiple = flag.GetBoolean();
                }
                var header = Read(item, "header", 60);
                items.Add(new(header.Length == 0 ? "需要你确认" : header, Read(item, "question", 1200, true), options.AsReadOnly(), multiple));
            }
            return new(items.AsReadOnly());
        }

        public bool TryAnswer(IReadOnlyList<AgentQuestionAnswer> answers) {
            if (answers.Count != Questions.Count) return false;
            var snapshot = new AgentQuestionAnswer[answers.Count];
            for (int i = 0; i < answers.Count; i++) {
                var item = Questions[i]; var answer = answers[i];
                var choices = answer.Choices.Distinct().OrderBy(index => index).ToArray();
                string text = answer.Text.Trim();
                if ((!item.Multiple && choices.Length > 1) || choices.Any(index => index < 0 || index >= item.Options.Count)
                    || text.Length > MaxAnswerLength || (choices.Length == 0 && text.Length == 0)) return false;
                snapshot[i] = new(choices, text);
            }
            return response.TrySetResult(snapshot);
        }
        public bool Skip() => response.TrySetResult(null);

        internal async Task<AssistantToolResult> WaitAsync(CancellationToken token) {
            using var registration = token.Register(() => response.TrySetCanceled(token));
            var answers = await response.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (answers == null) return AssistantToolResult.Success("用户跳过了提问；未提供答案。不要据此猜测或视为授权。", "{\"status\":\"skipped\"}");
            var items = Questions.Select((question, i) => new {
                question = question.Question, selected = answers[i].Choices.Select(index => question.Options[index].Label).ToArray(),
                text = answers[i].Text,
            }).ToArray();
            var detail = JsonSerializer.Serialize(new { status = "answered", answers = items }, new JsonSerializerOptions {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
            });
            return AssistantToolResult.Success("已收到用户回答：\n" + string.Join("\n", items.Select(item =>
                string.Join("；", item.selected.Append(item.text).Where(value => value.Length > 0)))), detail);
        }
    }
}
