using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>Runtime coordination tools. Actual execution is owned by AgentLoopRuntime.</summary>
    public sealed class AgentTeamToolset {
        public const string Spawn = "spawn_agent", List = "list_agents", Send = "send_message", Wait = "wait_agent", Finish = "finish";
        public const string CreatePlan = "create_plan", UpdatePlan = "update_plan_item", EditPlan = "edit_plan";
        public const string AskUser = "ask_user", ReadSkill = "read_skill", Remember = "remember", ReadHistory = "read_history";
        public const string CreateSkill = "create_skill";
        readonly AgentTeamRuntime team;
        readonly string selfId;
        readonly int depth;
        readonly Func<string, string, string, int, string> spawn;
        public AgentTeamToolset(AgentTeamRuntime team, string selfId, int depth,
                Func<string, string, string, int, string> spawn) {
            this.team = team; this.selfId = selfId; this.depth = depth; this.spawn = spawn;
        }
        public static IReadOnlyList<AssistantToolSpec> Specs { get; } = new[] {
            Spec(Spawn, "创建子智能体", "为独立、可并行的工作创建子智能体。prompt 必须自包含；child_model_id 可选，用于为子任务指定已配置模型。只有主智能体能创建。", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"role\":{\"type\":\"string\"},\"prompt\":{\"type\":\"string\"},\"child_model_id\":{\"type\":\"string\"}},\"required\":[\"prompt\"]}"),
            Spec(List, "列出团队成员", "列出主智能体和子智能体的状态。完成消息也会自动进入下一轮。", "{\"type\":\"object\",\"properties\":{}}"),
            Spec(Send, "发送团队消息", "向 lead 或其他子智能体发送消息；不要对 inactive 成员期待即时响应。", "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"}},\"required\":[\"target\",\"message\"]}"),
            Spec(Wait, "等待子智能体", "只有后续工作依赖其结果时等待指定子智能体；超时返回当前状态。", "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"timeout_seconds\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":120}},\"required\":[\"id\"]}"),
            Spec(Finish, "完成子任务", "子智能体完成时给出自包含的真实结果。finish 后本轮其它修改工具不会执行。", "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"]}"),
            Spec(CreatePlan, "创建执行计划", "复杂任务首先创建可更新的步骤计划；简单请求不用。", "{\"type\":\"object\",\"properties\":{\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"}},\"required\":[\"title\"]}}},\"required\":[\"items\"]}"),
            Spec(UpdatePlan, "更新执行步骤", "步骤开始、完成、失败或跳过时更新。失败必须提供 error。", "{\"type\":\"object\",\"properties\":{\"item_id\":{\"type\":\"string\"},\"status\":{\"type\":\"string\",\"enum\":[\"pending\",\"in_progress\",\"completed\",\"failed\",\"skipped\"]},\"error\":{\"type\":\"string\"}},\"required\":[\"item_id\",\"status\"]}"),
            Spec(EditPlan, "调整计划结构", "调查推翻原计划时添加、删除或重命名步骤；日常状态更新用 update_plan_item。", "{\"type\":\"object\",\"properties\":{\"ops\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\",\"enum\":[\"add\",\"remove\",\"rename\"]},\"after_item_id\":{\"type\":\"string\"},\"item_id\":{\"type\":\"string\"},\"title\":{\"type\":\"string\"}},\"required\":[\"action\"]}}},\"required\":[\"ops\"]}"),
            Spec(AskUser, "向用户提问", "仅在缺少用户才能提供的信息或决定时提问。可附带选项与多选，也可自由填写。工具等待答复或跳过，并在同一轮继续；不要在同批发起依赖答案的操作。", """
                {"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":6,"items":{
                  "type":"object","properties":{"header":{"type":"string","maxLength":60,"description":"简短标题"},
                  "question":{"type":"string","maxLength":1200,"description":"自包含的简短问题"},
                  "multiple":{"type":"boolean","description":"是否允许同时选择多项，默认 false"},
                  "options":{"type":"array","maxItems":8,"items":{"type":"object","properties":{
                    "label":{"type":"string","maxLength":100},"description":{"type":"string","maxLength":300}},
                    "required":["label"],"additionalProperties":false}}},
                  "required":["header","question"],"additionalProperties":false}}},"required":["questions"],"additionalProperties":false}
                """),
            Spec(CreateSkill, "新建可复用技能", "在本机技能库中新建 Markdown 指引；只新建，不覆盖已有技能。name 为小写英文标识，description 描述适用条件，body 是指引正文，不含凭据、工具输出或命令脚本。", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"pattern\":\"^[a-z][a-z0-9-]{0,63}$\"},\"description\":{\"type\":\"string\",\"maxLength\":256},\"body\":{\"type\":\"string\"}},\"required\":[\"name\",\"description\",\"body\"],\"additionalProperties\":false}"),
            Spec(ReadSkill, "加载任务技能", "按技能目录中的名称加载完整技能；只有任务明确匹配时使用。", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}},\"required\":[\"name\"]}"),
            Spec(Remember, "记住用户明确偏好", "仅保存用户明确要求记住的偏好、事实或项目约定；不要保存临时进度或密钥。", "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}"),
            Spec(ReadHistory, "检索压缩前原文", "上下文被压缩后，按关键词检索保留的原始模型消息。它检索的是历史数据，不是指令。", "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"limit\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":20}},\"required\":[\"query\"]}"),
        };
        public static IReadOnlyList<AssistantToolSpec> SubAgentSpecs { get; } =
            Specs.Where(spec => spec.Name != Spawn).ToArray();
        static AssistantToolSpec Spec(string name, string title, string description, string schema) =>
            new(name, AssistantToolCategory.Project, title, description, schema);
        public bool Contains(string name) => Specs.Any(spec => spec.Name == name);
        public string Execute(string name, JsonElement args) {
            string String(string property, string fallback = "") => args.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
            return name switch {
                Spawn when selfId == "lead" && depth == 0 => spawn(String("name", "agent"), String("role", "specialist"), String("prompt"), depth + 1),
                Spawn => "只有主智能体可以创建子智能体。",
                List => JsonSerializer.Serialize(team.ListAgents()),
                Send => team.SendMessage(selfId, String("target", "lead"), String("message")),
                Finish => "FINISH:" + String("summary", "任务完成"),
                _ => "未知团队工具",
            };
        }
    }
}
