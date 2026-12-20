using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>每一位代表一个可自动更新的模型字段。</summary>
    [Flags]
    public enum ModelProfileFieldsAuto {
        None = 0, Name = 1, Context = 2, Output = 4, Efforts = 8, DefaultEffort = 16,
    }

    /// <summary>本地模型能力快照。仅用于推荐参数，不改写服务返回的实际模型 ID。</summary>
    public sealed partial record AgentModelProfile(string Name, int ContextWindow, int MaxOutputTokens, string[] ReasoningEfforts) {
        static readonly Lazy<Dictionary<string, AgentModelProfile>> profiles = new(Load);

        static Dictionary<string, AgentModelProfile> Load() {
            using var stream = typeof(AgentModelProfile).Assembly.GetManifestResourceStream("Assistant.ModelProfiles.json")!;
            using var document = JsonDocument.Parse(stream);
            return new(document.RootElement.GetProperty("Models").Deserialize<Dictionary<string, AgentModelProfile>>()!,
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>优先完整型号，允许渠道前缀、日期、路由后缀及站点已知别名，避免子串误匹配。</summary>
        public static AgentModelProfile? Find(string model) {
            string id = model.Trim();
            if (id.Length == 0 || id.Length > 512) return null;
            id = id[(id.LastIndexOf('/') + 1)..];
            var map = current ?? profiles.Value;
            if (map.TryGetValue(id, out var exact)) return exact;
            id = Regex.Replace(id, @"(?i)(?::(?:free|online|nitro|exacto|floor|extended)|\[(?:fast|thinking)\])$", "");
            bool variant = id.EndsWith("-abliterated", StringComparison.OrdinalIgnoreCase);
            if (variant) id = id[..^"-abliterated".Length];
            if (!map.TryGetValue(id, out var match)) {
                id = Regex.Replace(id, @"-20\d{2}-?\d{2}-?\d{2}$", "");
                id = id.ToLowerInvariant() switch {
                    "deepseek-v4-1-flash" => "deepseek-v4.1-flash",
                    "qwen4-35b" => "qwen4-35b-a3b",
                    "claude-sonnet-4-5" => "claude-sonnet-4.5",
                    "deepseek-r1" => "deepseek-r1-0528",
                    _ => id,
                };
                if (!map.TryGetValue(id, out match)) return null;
            }
            return variant ? match with { Name = match.Name + " (Abliterated)" } : match;
        }

        /// <summary>优先适中的档位，再选低档。不向未声明强度的模型发送推理参数。</summary>
        public string? DefaultEffort => ReasoningEfforts.Contains("medium") ? "medium" :
            ReasoningEfforts.Contains("low") ? "low" : ReasoningEfforts.FirstOrDefault(e => e != "none");

        /// <summary>只在首次选择时推荐已知对话模型，刷新时不替换用户选定的模型。</summary>
        public static string? Suggest(IReadOnlyList<string> models) => models.FirstOrDefault(id => Find(id) != null);

        /// <summary>旧版引导只保存过模型 ID。使用时补全空白配置，不批量改写用户偏好。</summary>
        internal static AgentModelConfiguration FillLegacy(AgentModelConfiguration model) {
            if (model.AutomaticFields != ModelProfileFieldsAuto.None) return Fill(model);
            return !model.ProfileConfigured && model.ContextWindow == 0 && model.MaxOutputTokens == 0 &&
                model.ReasoningEfforts.Count == 0 && !model.HasOutputOverride ? Fill(model) : model;
        }

        /// <summary>保留渠道预设以及已填写的值，缺失的能力信息从本地目录取得。</summary>
        public static AgentModelConfiguration Fill(AgentModelConfiguration draft) {
            var profile = Find(draft.Model);
            if (profile == null) {
                if (draft.ProfileConfigured || draft.ContextWindow != 0 || draft.MaxOutputTokens != 0 ||
                        !string.IsNullOrEmpty(draft.DisplayName) || draft.ReasoningEfforts.Count > 0 ||
                        !string.IsNullOrEmpty(draft.ReasoningEffort) || draft.HasOutputOverride) return draft;
                // 新型号稍后进入目录时，仍允许补齐未手动填写的字段。
                return draft with {
                    AutomaticFields = ModelProfileFieldsAuto.Name | ModelProfileFieldsAuto.Context |
                        ModelProfileFieldsAuto.Output | ModelProfileFieldsAuto.Efforts | ModelProfileFieldsAuto.DefaultEffort
                };
            }
            var fields = draft.AutomaticFields;
            if (fields == ModelProfileFieldsAuto.None && !draft.ProfileConfigured) {
                if (string.IsNullOrWhiteSpace(draft.DisplayName)) fields |= ModelProfileFieldsAuto.Name;
                if (draft.ContextWindow == 0) fields |= ModelProfileFieldsAuto.Context;
                if (draft.MaxOutputTokens == 0 && !draft.HasOutputOverride) fields |= ModelProfileFieldsAuto.Output;
                if (draft.ReasoningEfforts.Count == 0 && string.IsNullOrEmpty(draft.ReasoningEffort))
                    fields |= ModelProfileFieldsAuto.Efforts | ModelProfileFieldsAuto.DefaultEffort;
            }
            int context = fields.HasFlag(ModelProfileFieldsAuto.Context) ? profile.ContextWindow : draft.ContextWindow;
            int output = fields.HasFlag(ModelProfileFieldsAuto.Output) ? profile.MaxOutputTokens : draft.MaxOutputTokens;
            if (context > 0 && output > context) {
                if (fields.HasFlag(ModelProfileFieldsAuto.Output)) output = context;
                else context = draft.ContextWindow;
            }
            var levels = fields.HasFlag(ModelProfileFieldsAuto.Efforts) ? profile.ReasoningEfforts : draft.ReasoningEfforts;
            string? effort = fields.HasFlag(ModelProfileFieldsAuto.DefaultEffort) ? profile.DefaultEffort : draft.ReasoningEffort;
            if (!string.IsNullOrEmpty(effort) && !levels.Contains(effort)) levels = draft.ReasoningEfforts;
            return draft with {
                DisplayName = fields.HasFlag(ModelProfileFieldsAuto.Name) ? profile.Name : draft.DisplayName,
                AutomaticFields = fields, ContextWindow = context, MaxOutputTokens = output,
                ReasoningEfforts = levels, ReasoningEffort = effort,
            };
        }
    }
}
