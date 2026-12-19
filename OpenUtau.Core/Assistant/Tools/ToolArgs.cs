using System;
using System.Globalization;
using System.Text.Json;
using Serilog;

namespace OpenUtau.Core.Assistant.Tools {
    /// <summary>
    /// 工具参数读取与范围校验。
    /// 类型上尽量宽容（数字与数字字符串都接受，LLM 常把 120 写成 "120"），
    /// 范围上严格（越界直接失败，绝不静默裁剪），所有失败都以
    /// <see cref="AssistantToolException"/> 抛出，由 <see cref="AssistantToolBase"/>
    /// 统一转成中文 Failure，不会漏到调用方。
    /// </summary>
    internal static class ToolArgs {
        public static bool Has(JsonElement arguments, string name) {
            return arguments.ValueKind == JsonValueKind.Object
                && arguments.TryGetProperty(name, out var value)
                && value.ValueKind != JsonValueKind.Null
                && value.ValueKind != JsonValueKind.Undefined;
        }

        public static double? GetDoubleOrNull(JsonElement arguments, string name) {
            if (!Has(arguments, name)) {
                return null;
            }
            var value = arguments.GetProperty(name);
            if (value.ValueKind == JsonValueKind.Number) {
                return value.GetDouble();
            }
            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed)) {
                return parsed;
            }
            throw new AssistantToolException($"参数 {name} 必须是数字");
        }

        public static double GetRequiredDouble(JsonElement arguments, string name, string display) {
            return GetDoubleOrNull(arguments, name)
                ?? throw new AssistantToolException($"缺少参数 {name}（{display}）");
        }

        public static int? GetIntOrNull(JsonElement arguments, string name) {
            var number = GetDoubleOrNull(arguments, name);
            if (number == null) {
                return null;
            }
            if (double.IsNaN(number.Value) || double.IsInfinity(number.Value)) {
                throw new AssistantToolException($"参数 {name} 必须是整数");
            }
            return (int)Math.Round(number.Value, MidpointRounding.AwayFromZero);
        }

        public static int GetRequiredInt(JsonElement arguments, string name, string display) {
            return GetIntOrNull(arguments, name)
                ?? throw new AssistantToolException($"缺少参数 {name}（{display}）");
        }

        public static bool? GetBoolOrNull(JsonElement arguments, string name) {
            if (!Has(arguments, name)) {
                return null;
            }
            var value = arguments.GetProperty(name);
            if (value.ValueKind == JsonValueKind.True) {
                return true;
            }
            if (value.ValueKind == JsonValueKind.False) {
                return false;
            }
            if (value.ValueKind == JsonValueKind.String
                && bool.TryParse(value.GetString(), out var parsed)) {
                return parsed;
            }
            throw new AssistantToolException($"参数 {name} 必须是 true 或 false");
        }

        public static bool GetBool(JsonElement arguments, string name, bool fallback) {
            return GetBoolOrNull(arguments, name) ?? fallback;
        }

        public static bool GetRequiredBool(JsonElement arguments, string name, string display) {
            return GetBoolOrNull(arguments, name)
                ?? throw new AssistantToolException($"缺少参数 {name}（{display}）");
        }

        public static string? GetStringOrNull(JsonElement arguments, string name) {
            if (!Has(arguments, name)) {
                return null;
            }
            var value = arguments.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String) {
                throw new AssistantToolException($"参数 {name} 必须是字符串");
            }
            return value.GetString()?.Trim();
        }

        public static string GetRequiredString(JsonElement arguments, string name, string display) {
            var text = GetStringOrNull(arguments, name);
            if (string.IsNullOrWhiteSpace(text)) {
                throw new AssistantToolException($"缺少参数 {name}（{display}）");
            }
            return text;
        }

        public static JsonElement? GetArrayOrNull(JsonElement arguments, string name) {
            if (!Has(arguments, name)) {
                return null;
            }
            var value = arguments.GetProperty(name);
            if (value.ValueKind != JsonValueKind.Array) {
                throw new AssistantToolException($"参数 {name} 必须是数组");
            }
            return value;
        }

        public static JsonElement GetRequiredArray(JsonElement arguments, string name, string display) {
            return GetArrayOrNull(arguments, name)
                ?? throw new AssistantToolException($"缺少参数 {name}（{display}）");
        }

        /// <summary>拒绝 NaN / 无穷，避免污染工程数据。</summary>
        public static double RequireFinite(double value, string display) {
            if (double.IsNaN(value) || double.IsInfinity(value)) {
                throw new AssistantToolException($"{display} 必须是有限数字");
            }
            return value;
        }

        /// <summary>校验闭区间，越界即失败（不裁剪）。</summary>
        public static double RequireRange(double value, double min, double max, string display) {
            RequireFinite(value, display);
            if (value < min || value > max) {
                throw new AssistantToolException(
                    $"{display} 必须在 {Format(min)} 到 {Format(max)} 之间（收到 {Format(value)}）");
            }
            return value;
        }

        public static int RequireIntRange(int value, int min, int max, string display) {
            if (value < min || value > max) {
                throw new AssistantToolException(
                    $"{display} 必须在 {min} 到 {max} 之间（收到 {value}）");
            }
            return value;
        }

        public static string Format(double value) {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 所有工具的共同外壳：把任何异常收敛成 <see cref="AssistantToolResult"/>。
    /// 工具的 <see cref="IAssistantTool.Invoke"/> 必须在 UI 线程被调用，
    /// 因为内部一律通过 <see cref="DocManager"/> 提交 <see cref="UCommand"/>。
    /// </summary>
    internal abstract class AssistantToolBase : IAssistantTool {
        public abstract AssistantToolSpec Spec { get; }

        public AssistantToolResult Invoke(JsonElement arguments) {
            try {
                return InvokeCore(arguments);
            } catch (AssistantToolException e) {
                return AssistantToolResult.Failure(e.Message);
            } catch (Exception e) {
                Log.Error(e, "Assistant tool {Tool} failed", Spec.Name);
                return AssistantToolResult.Failure(
                    $"「{Spec.Title}」执行失败：{e.Message}", e.ToString());
            }
        }

        protected abstract AssistantToolResult InvokeCore(JsonElement arguments);
    }
}
