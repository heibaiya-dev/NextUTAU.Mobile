using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 离线配方规划器：关键词 + 正则把中文指令翻译成工具调用，不联网、不依赖模型。
    /// 每条 <see cref="Recipe"/> 只管一个指令族，数组顺序就是优先级，先命中先返回。
    /// 工具名以 AssistantToolRegistry 的清单为准（全小写 + 下划线）。
    /// </summary>
    public sealed class RecipePlanner : IAssistantPlanner {
        readonly IAgentToolPort? tools;
        static readonly Recipe[] Recipes = CreateRecipes();

        public RecipePlanner(IAgentToolPort? tools = null) {
            this.tools = tools;
        }

        public string Id => "recipe";

        public string Name => "离线配方";

        public bool CanHandle(string instruction, AssistantContext context) {
            string text = InstructionParser.Normalize(instruction);
            if (text.Length == 0) {
                return false;
            }
            foreach (var recipe in Recipes) {
                if (recipe.Matches(text)) {
                    return true;
                }
            }
            return false;
        }

        public Task<AssistantPlan> PlanAsync(
                string instruction,
                AssistantContext context,
                CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Plan(instruction, context));
        }

        /// <summary>同步规划入口，UI 或测试可以直接调用。</summary>
        public AssistantPlan Plan(string instruction, AssistantContext context) {
            instruction ??= string.Empty;
            string text = InstructionParser.Normalize(instruction);
            if (text.Length == 0) {
                return AssistantPlan.Empty("请先说一条指令，例如「第2轨音量 -3dB」。");
            }
            var ctx = new RecipeContext(text, context ?? AssistantContext.Empty, tools);
            foreach (var recipe in Recipes) {
                if (!recipe.Matches(text)) {
                    continue;
                }
                AssistantPlan? plan;
                try {
                    plan = recipe.Build(ctx);
                } catch (Exception e) {
                    plan = AssistantPlan.Empty($"解析「{instruction.Trim()}」时出错：{e.Message}");
                }
                if (plan == null) {
                    continue;
                }
                if (plan.Steps.Count > 0 || !string.IsNullOrWhiteSpace(plan.Summary)) {
                    return plan;
                }
            }
            return Unsupported(instruction);
        }

        // ─────────────────────────── 配方表 ───────────────────────────

        static Recipe[] CreateRecipes() => new[] {
            // 扒谱：工具层没有转写工具，明确告知走侧边栏转写流程。
            R("transcribe",
                new Regex(@"扒谱|扒成谱|扒个谱|转谱|转写|识别音高|音高识别|rmvpe|音频转音符"),
                Transcribe,
                "把 xxx.wav 扒成谱", "用 RMVPE 扒这个音频"),

            // ── 轨道 ──────────────────────────────────────────────
            R("remove_track",
                new Regex(@"(删除|删掉|移除|去掉)\s*.{0,8}轨"),
                RemoveTrack,
                "删除第 2 轨", "把和声轨删掉"),
            R("rename_track",
                new Regex(@"重命名|改名|换成名字|名字改成"),
                RenameTrack,
                "重命名第 1 轨为 Lead"),
            R("add_track",
                new Regex(@"(新建|创建|添加|增加|加|插入)\s*.{0,6}轨"),
                AddTrack,
                "新建一条轨叫和声", "加一条贝斯轨"),
            R("set_track_singer",
                new Regex(@"音源|歌手|singer", RegexOptions.IgnoreCase),
                SetSinger,
                "把第 2 轨换成 XX 音源", "第 1 轨用 洛天依 音源"),
            R("set_track_color",
                new Regex(@"颜色|染色|变个色|换个色|改成.{0,3}(红|蓝|绿|黄|橙|紫|粉)"),
                SetColor,
                "第 1 轨改成红色"),
            R("set_track_phonemizer",
                new Regex(@"音素器|发音器|发音方案|phonemizer", RegexOptions.IgnoreCase),
                SetPhonemizer,
                "第 1 轨音素器换成 VCV"),

            // ── 工程 ──────────────────────────────────────────────
            R("get_project_info",
                new Regex(@"工程概况|项目概况|工程信息|项目信息|工程状态|工程情况|有几条轨|有哪些轨|看看工程"),
                ProjectInfo,
                "告诉我工程概况"),
            R("set_bpm",
                new Regex(@"bpm|节拍数|曲速|tempo", RegexOptions.IgnoreCase),
                SetBpm,
                "BPM 改 138"),
            R("set_time_signature",
                new Regex(@"拍号|\d\s*/\s*\d|分之[一二三四六八十]+"),
                SetTimeSignature,
                "4/4 改 3/4"),

            // ── 调教 ──────────────────────────────────────────────
            R("reset_pitch",
                new Regex(@"重置.{0,6}音高|重置.{0,6}曲线|清空.{0,6}音高|恢复默认音高|音高归零|曲线归零"),
                ResetPitch,
                "重置音高曲线"),
            R("clear_vibrato",
                new Regex(@"(关掉|关闭|去掉|取消|不要|清除).{0,4}颤音|颤音.{0,4}(关掉|关闭|去掉|取消)"),
                ClearVibrato,
                "把颤音关掉"),
            R("set_vibrato",
                new Regex(@"颤音|vibrato", RegexOptions.IgnoreCase),
                SetVibrato,
                "给选中的音加颤音", "颤音深度 25，周期 150ms"),
            R("set_pitch_curve",
                new Regex(@"下滑|上滑|前滑|后滑|滑音|しゃくり|scoop|fall|上扬|翘音",
                    RegexOptions.IgnoreCase),
                SetPitchCurve,
                "最后一个音加下滑 35 音分"),
            R("set_expression",
                new Regex(@"(?<![a-z])(dyn|pitd|clr|vel|vol|atk|dec|bre|tenc|eng)(?![a-z])"
                    + @"|力度|表情参数|音量参数|参数设|参数调",
                    RegexOptions.IgnoreCase),
                SetExpression,
                "把这个乐句 dyn 抬 8", "速度参数 vel 设 130"),
            R("clear_phoneme_timing",
                new Regex(@"清除.{0,6}(音素|发音)|音素.{0,6}(重置|恢复默认|清空)"),
                ClearPhonemeTiming,
                "清除音素时长调整"),
            R("set_phoneme_timing",
                new Regex(@"前置|重叠|辅音速度|发音时长|音素时长"),
                SetPhonemeTiming,
                "前置 60ms，重叠 20ms"),

            // ── 混音 ──────────────────────────────────────────────
            R("apply_mix_preset",
                new Regex(@"预设|空气感|温暖感|电台感|干净一点|大厅|小房间|板式|耳语"),
                ApplyMixPreset,
                "人声预设：空气感"),
            R("set_mix_fx_eq",
                new Regex(@"eq|均衡|高频|中频|低频|齿音|浑浊", RegexOptions.IgnoreCase),
                SetEq,
                "给这条轨开 EQ，高频 +4"),
            R("set_mix_fx_reverb",
                new Regex(@"混响|reverb|湿声|空间感|尾音", RegexOptions.IgnoreCase),
                SetReverb,
                "混响湿声降到 20%"),
            R("set_mix_fx_comp",
                new Regex(@"压缩|comp|压限|动态控制", RegexOptions.IgnoreCase),
                SetCompressor,
                "压缩比调到 4"),
            R("set_track_volume",
                new Regex(@"音量|响度|分贝|推子|fader|db", RegexOptions.IgnoreCase),
                SetVolume,
                "第2轨音量 -3dB", "所有轨音量降 2 dB"),
            R("set_track_pan",
                new Regex(@"声像|声相|pan|左右位置|偏左|偏右|左移|右移", RegexOptions.IgnoreCase),
                SetPan,
                "把主唱声像左移20%"),
            R("set_track_mute",
                new Regex(@"静音|mute|哑音|闭麦|关掉声音", RegexOptions.IgnoreCase),
                SetMute,
                "静音鼓组轨"),
            R("set_track_solo",
                new Regex(@"独奏|solo", RegexOptions.IgnoreCase),
                SetSolo,
                "第 2 轨独奏"),

            // ── 音符 ──────────────────────────────────────────────
            R("delete_notes",
                new Regex(@"(删除|删掉|去掉|清空|抹掉).{0,8}(音符|音)|删除选中|删掉选中"),
                DeleteNotes,
                "删除选中的音"),
            R("duplicate_notes",
                new Regex(@"(复制|拷贝|再复制).{0,8}(音|音符)|复制一下|再复制一份"),
                DuplicateNotes,
                "复制的音往后挪一拍"),
            R("move_notes",
                new Regex(@"(挪|移动|推).{0,8}(音|音符|拍)|把.{0,12}(往后|往前).{0,4}挪"),
                MoveNotes,
                "把选中的音往后挪一拍"),
            R("resize_notes",
                new Regex(@"(拉长|加长|延长|缩短|变长|变短).{0,8}音"),
                ResizeNotes,
                "把选中的音拉长一拍"),
            R("add_notes",
                new Regex(@"(写|添加|加|画|输入|插入).{0,12}(音符|音)|小节"),
                AddNotes,
                "在第 4 小节写 do re mi fa 四个四分音符"),
            R("transpose_notes",
                new Regex(@"升高|降低|移调|升调|降调|升半音|降半音|高八度|低八度|半音"),
                TransposeNotes,
                "把选中的音整体升高 2 个半音"),
            R("set_lyrics",
                new Regex(@"歌词"),
                SetLyrics,
                "把歌词改成 la"),
        };

        static Recipe R(
                string key, Regex shape, Func<RecipeContext, AssistantPlan?> build,
                params string[] examples) =>
            new Recipe(key, shape, build, examples);

        // ─────────────────────────── 各指令族 ───────────────────────────

        static AssistantPlan? Transcribe(RecipeContext ctx) {
            if (!ctx.HasTool("transcribe_audio") && !ctx.HasTool("transcribe")) {
                return AssistantPlan.Empty(
                    "扒谱不在工具层里：请用侧边栏的「音频扒谱」流程把音频转成音符，"
                    + "再回来让我做音量、颤音或音高这类编辑。");
            }
            string? path = Regex.Match(ctx.Text, @"[\w\-./\\:]+\.(wav|mp3|flac|ogg|m4a)",
                RegexOptions.IgnoreCase) is { Success: true } pathMatch ? pathMatch.Value : null;
            var tool = ctx.Tool("transcribe_audio", "transcribe");
            var args = new ToolArgs().Set("path", path);
            string? algorithm = InstructionParser.HasAny(ctx.Text, "rmvpe", "RMVPE") ? "rmvpe" : null;
            args.Set("algorithm", algorithm);
            return ctx.Plan($"把音频扒成谱{(algorithm == null ? "" : $"（{algorithm}）")}",
                ctx.S(tool, args));
        }

        static AssistantPlan? RemoveTrack(RecipeContext ctx) {
            int? index = ctx.ResolveTrack();
            if (index == null) {
                return null;
            }
            return ctx.Plan($"删除第 {index.Value + 1} 轨",
                ctx.S(ctx.Tool("remove_track"), new ToolArgs().Set("track", index.Value)));
        }

        static AssistantPlan? RenameTrack(RecipeContext ctx) {
            string? name = ExtractName(ctx.Text);
            if (string.IsNullOrWhiteSpace(name)) {
                return null;
            }
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("name", name);
            return ctx.Plan($"把{ctx.TrackLabel(index)}重命名为「{name}」",
                ctx.S(ctx.Tool("rename_track"), args));
        }

        static AssistantPlan? AddTrack(RecipeContext ctx) {
            string? name = ExtractName(ctx.Text);
            var args = new ToolArgs().Set("name", name);
            return ctx.Plan($"新建轨道{(string.IsNullOrWhiteSpace(name) ? "" : $"「{name}」")}",
                ctx.S(ctx.Tool("add_track"), args));
        }

        static AssistantPlan? SetSinger(RecipeContext ctx) {
            var match = Regex.Match(ctx.Text,
                @"(?:换成|改成|改用|换成|用|设为|设置为|调成|使用)\s*(?<name>.+?)(?:音源|歌手|$)",
                RegexOptions.IgnoreCase);
            string? singer = match.Success ? CleanName(match.Groups["name"].Value) : null;
            if (string.IsNullOrWhiteSpace(singer)) {
                return null;
            }
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("singer", singer);
            return ctx.Plan($"把{ctx.TrackLabel(index)}的音源换成「{singer}」",
                ctx.S(ctx.Tool("set_track_singer"), args));
        }

        static readonly string[] ColorNames = {
            "Pink", "Red", "Orange", "Yellow", "Green", "Blue", "Purple",
        };

        static AssistantPlan? SetColor(RecipeContext ctx) {
            string? color = null;
            var table = new (string Key, string Value)[] {
                ("粉", "Pink"), ("红", "Red"), ("橙", "Orange"), ("黄", "Yellow"),
                ("浅绿", "Light Green"), ("绿", "Green"), ("浅蓝", "Light Blue"),
                ("蓝", "Blue"), ("紫", "Purple"),
            };
            foreach (var (key, value) in table) {
                if (ctx.Text.IndexOf(key, StringComparison.Ordinal) >= 0) {
                    color = value;
                    break;
                }
            }
            if (color == null) {
                foreach (var english in ColorNames) {
                    if (ctx.Text.IndexOf(english, StringComparison.OrdinalIgnoreCase) >= 0) {
                        color = english;
                        break;
                    }
                }
            }
            if (color == null) {
                return null;
            }
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("color", color);
            return ctx.Plan($"把{ctx.TrackLabel(index)}的颜色改成 {color}",
                ctx.S(ctx.Tool("set_track_color"), args));
        }

        static AssistantPlan? SetPhonemizer(RecipeContext ctx) {
            var match = Regex.Match(ctx.Text,
                @"(?:换成|改成|改用|用|设为|设置为)\s*(?<name>[^\s，,。;；]+)");
            string? name = match.Success ? CleanName(match.Groups["name"].Value) : null;
            if (string.IsNullOrWhiteSpace(name) || name == "音素器") {
                return null;
            }
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("phonemizer", name);
            return ctx.Plan($"把{ctx.TrackLabel(index)}的音素器换成「{name}」",
                ctx.S(ctx.Tool("set_track_phonemizer"), args));
        }

        static AssistantPlan? ProjectInfo(RecipeContext ctx) =>
            ctx.Plan("查看工程概况", ctx.S(ctx.Tool("get_project_info"), new ToolArgs()));

        static AssistantPlan? SetBpm(RecipeContext ctx) {
            if (!InstructionParser.TryNumberAfterAny(ctx.Text, out double bpm, out _,
                    "bpm", "BPM", "节拍数", "曲速", "tempo", "改成", "调到", "设为", "设为")) {
                if (!InstructionParser.TryFirstNumber(ctx.Text, out bpm)) {
                    return null;
                }
            }
            bpm = Math.Clamp(Math.Round(bpm), 10, 1000);
            return ctx.Plan($"BPM 设为 {bpm:0.##}",
                ctx.S(ctx.Tool("set_bpm"), new ToolArgs().Set("bpm", bpm)));
        }

        static AssistantPlan? SetTimeSignature(RecipeContext ctx) {
            if (!InstructionParser.TryTimeSignature(ctx.Text, out int beats, out int unit)) {
                return null;
            }
            unit = unit is 1 or 2 or 4 or 8 or 16 or 32 or 64 ? unit : 4;
            var args = new ToolArgs().Set("beat_per_bar", beats).Set("beat_unit", unit);
            return ctx.Plan($"拍号改为 {beats}/{unit}",
                ctx.S(ctx.Tool("set_time_signature"), args));
        }

        static AssistantPlan? ResetPitch(RecipeContext ctx) =>
            ctx.Plan("重置音高曲线", ctx.S(ctx.Tool("reset_pitch"), new ToolArgs()));

        static AssistantPlan? ClearVibrato(RecipeContext ctx) =>
            ctx.Plan("关闭颤音", ctx.S(ctx.Tool("clear_vibrato"), new ToolArgs()));

        static AssistantPlan? SetVibrato(RecipeContext ctx) {
            double? depth = InstructionParser.TryNumberAfterAny(ctx.Text, out double d, out _,
                "深度", "depth") ? d : null;
            double? period = InstructionParser.TryNumberAfterAny(ctx.Text, out double p, out _,
                "周期", "period", "速度") ? p : null;
            double? length = InstructionParser.TryNumberAfterAny(ctx.Text, out double l, out _,
                "长度", "占比", "持续", "length") ? l : null;
            if (depth == null && period == null && length == null) {
                // 「加颤音」：给一组保守默认值，让结果可预期。
                depth = 30;
                period = 180;
                length = 90;
            }
            var args = new ToolArgs()
                .Set("length", (double?)ClampNullable(length ?? 90, 0, 100))
                .Set("depth", (double?)ClampNullable(depth ?? 30, 0, 120))
                .Set("period", (double?)ClampNullable(period ?? 180, 60, 300));
            return ctx.Plan(
                $"设置颤音：深度 {args["depth"]:0.#}、周期 {args["period"]:0.#}ms、"
                + $"持续 {args["length"]:0.#}%",
                ctx.S(ctx.Tool("set_vibrato"), args));
        }

        static AssistantPlan? SetPitchCurve(RecipeContext ctx) {
            bool upward = InstructionParser.HasAny(ctx.Text,
                "上滑", "前滑", "scoop", "上扬", "翘", "しゃくり");
            string preset = upward ? "scoop" : "fall";
            double cents = 35;
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double value, out _,
                    "音分", "下滑", "上滑", "前滑", "后滑", "滑音")) {
                cents = Math.Abs(value);
            }
            double amount = upward ? cents : -cents;
            var args = new ToolArgs().Set("preset", preset).Set("amount_cents", amount);
            return ctx.Plan(
                $"添加{(upward ? "上滑" : "下滑")} {cents:0.#} 音分",
                ctx.S(ctx.Tool("set_pitch_curve"), args));
        }

        static AssistantPlan? SetExpression(RecipeContext ctx) {
            string? abbr = ResolveAbbr(ctx.Text);
            if (abbr == null) {
                return null;
            }
            if (!InstructionParser.TryNumberAfterAny(ctx.Text, out double value, out _,
                    abbr, abbr.ToUpperInvariant(), "设", "调到", "改成", "为", "抬", "加", "降", "减")) {
                if (!InstructionParser.TryFirstNumber(ctx.Text, out value)) {
                    return null;
                }
            }
            bool downward = InstructionParser.IsDownward(ctx.Text)
                && !InstructionParser.IsUpward(ctx.Text);
            double target = downward ? -Math.Abs(value) : value;
            bool phrase = InstructionParser.HasAny(ctx.Text,
                "乐句", "整句", "整段", "全部音", "所有音", "全段", "这句");
            string tool = ctx.Tool(phrase ? "set_phrase_expression" : "set_note_expression");
            var args = new ToolArgs().Set("abbr", abbr).Set("value", target);
            return ctx.Plan(
                $"{(phrase ? "整句" : "音符")} {abbr} 设为 {target:0.##}",
                ctx.S(tool, args));
        }

        static AssistantPlan? ClearPhonemeTiming(RecipeContext ctx) =>
            ctx.Plan("清除音素时长调整",
                ctx.S(ctx.Tool("clear_phoneme_timing"), new ToolArgs()));

        static AssistantPlan? SetPhonemeTiming(RecipeContext ctx) {
            var args = new ToolArgs();
            bool any = false;
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double preutter, out _,
                    "前置", "预前置", "preutter")) {
                args.Set("preutter_ms", (double?)ClampNullable(preutter, 0, 500));
                any = true;
            }
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double overlap, out _,
                    "重叠", "overlap")) {
                args.Set("overlap_ms", (double?)ClampNullable(overlap, -200, 500));
                any = true;
            }
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double attack, out _,
                    "辅音速度", "attack")) {
                args.Set("attack_ms", (double?)ClampNullable(attack, 0, 500));
                any = true;
            }
            if (!any) {
                return null;
            }
            return ctx.Plan($"调整音素时长（{string.Join("，", args.Keys)}）",
                ctx.S(ctx.Tool("set_phoneme_timing"), args));
        }

        static AssistantPlan? ApplyMixPreset(RecipeContext ctx) {
            string? preset = MatchPreset(ctx.Text);
            if (preset == null) {
                preset = InstructionParser.HasAny(ctx.Text, "人声", "唱") ? "vocal_air" : null;
            }
            if (preset == null) {
                return null;
            }
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("preset", preset);
            return ctx.Plan($"给{ctx.TrackLabel(index)}套用混音预设 {preset}",
                ctx.S(ctx.Tool("apply_mix_preset"), args));
        }

        static AssistantPlan? SetEq(RecipeContext ctx) {
            var args = new ToolArgs().Set("track", ctx.ResolveTrack());
            bool any = false;
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double high, out _,
                    "高频", "高频段", "高音段")) {
                args.Set("eq_high_db", (double?)ClampNullable(high, -24, 24));
                any = true;
            }
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double low, out _,
                    "低频", "低频段", "低音段")) {
                args.Set("eq_low_db", (double?)ClampNullable(low, -24, 24));
                any = true;
            }
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double mid, out _,
                    "中频", "中频段")) {
                args.Set("eq_mid_db", (double?)ClampNullable(mid, -24, 24));
                any = true;
            }
            string? preset = MatchEqPreset(ctx.Text);
            if (preset != null) {
                args.Set("eq_preset", preset);
                any = true;
            }
            if (!any) {
                return null;
            }
            args.Set("eq_enabled", true);
            return ctx.Plan($"调整{ctx.TrackLabel(ctx.ResolveTrack())}的 EQ",
                ctx.S(ctx.Tool("set_mix_fx"), args));
        }

        static AssistantPlan? SetReverb(RecipeContext ctx) {
            var args = new ToolArgs().Set("track", ctx.ResolveTrack());
            bool any = false;
            if (InstructionParser.TryPercent(ctx.Text, out double wet)
                    || InstructionParser.TryNumberAfterAny(ctx.Text, out wet, out _,
                        "湿声", "湿度", "湿量", "wet")) {
                args.Set("reverb_wet", (double?)ClampNullable(wet, 0, 100));
                any = true;
            }
            string? preset = MatchReverbPreset(ctx.Text);
            if (preset != null) {
                args.Set("reverb_preset", preset);
                any = true;
            }
            if (InstructionParser.HasAny(ctx.Text, "关掉混响", "关闭混响", "去掉混响", "不要混响")) {
                args.Set("reverb_enabled", false);
                any = true;
            } else if (any) {
                args.Set("reverb_enabled", true);
            }
            if (!any) {
                return null;
            }
            return ctx.Plan($"调整{ctx.TrackLabel(ctx.ResolveTrack())}的混响",
                ctx.S(ctx.Tool("set_mix_fx"), args));
        }

        static AssistantPlan? SetCompressor(RecipeContext ctx) {
            var args = new ToolArgs().Set("track", ctx.ResolveTrack());
            bool any = false;
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double ratio, out _,
                    "压缩比", "ratio")) {
                args.Set("comp_ratio", (double?)ClampNullable(ratio, 1, 20));
                any = true;
            }
            if (InstructionParser.TryNumberAfterAny(ctx.Text, out double threshold, out _,
                    "阈值", "threshold")) {
                args.Set("comp_threshold_db", (double?)ClampNullable(threshold, -60, 0));
                any = true;
            }
            string? preset = MatchCompPreset(ctx.Text);
            if (preset != null) {
                args.Set("comp_preset", preset);
                any = true;
            }
            if (!any) {
                return null;
            }
            args.Set("comp_enabled", true);
            return ctx.Plan($"调整{ctx.TrackLabel(ctx.ResolveTrack())}的压缩",
                ctx.S(ctx.Tool("set_mix_fx"), args));
        }

        static AssistantPlan? SetVolume(RecipeContext ctx) {
            string text = ctx.Text;
            // 「音量参数」属于表达式族，交给 set_note_expression。
            if (InstructionParser.HasAny(text, "参数", "expression")) {
                return null;
            }
            bool all = InstructionParser.HasAny(text, "所有", "全部", "全轨", "每条轨", "每条音轨");
            bool hasNumber = InstructionParser.TryNumberAfterAny(text, out double number, out _,
                "音量", "响度", "分贝", "推子", "fader", "db", "dB", "推到", "调到", "设为", "改成");
            if (!hasNumber) {
                return null;
            }
            bool relative = Regex.IsMatch(text,
                @"(降|降低|减少|减|升|提高|增加|加|调高|调低)\s*[-+]?\s*[0-9零一二三四五六七八九十百两半]");
            int sign = relative && InstructionParser.IsDownward(text) ? -1 : 1;
            double delta = relative ? Math.Abs(number) * sign : number;

            if (all && relative) {
                var tracks = ctx.Context.Project?.tracks;
                if (tracks != null && tracks.Count > 0) {
                    var steps = new List<StepSpec>();
                    for (int i = 0; i < tracks.Count; i++) {
                        double target = Math.Clamp(tracks[i].Volume + delta, -24, 24);
                        steps.Add(ctx.S(ctx.Tool("set_track_volume"),
                            new ToolArgs().Set("track", i).Set("db", target)));
                    }
                    return ctx.Plan(
                        $"所有 {tracks.Count} 条轨音量{(sign < 0 ? "降" : "升")} "
                        + $"{Math.Abs(delta):0.#} dB（逐轨计算）",
                        steps.ToArray());
                }
            }

            int? index = ctx.ResolveTrack();
            double value;
            if (relative) {
                double baseValue = ctx.TrackVolume(index) ?? 0;
                value = baseValue + delta;
            } else {
                value = number;
            }
            value = Math.Clamp(value, -24, 24);
            var args = new ToolArgs()
                .Set("track", all ? null : index)
                .Set("db", value)
                .Set("all_tracks", all ? true : null);
            string label = all ? "所有轨" : ctx.TrackLabel(index);
            return ctx.Plan($"{label}音量设为 {value:0.#} dB",
                ctx.S(ctx.Tool("set_track_volume"), args));
        }

        static AssistantPlan? SetPan(RecipeContext ctx) {
            int? index = ctx.ResolveTrack();
            double amount;
            if (InstructionParser.TryPercent(ctx.Text, out double percent)) {
                amount = percent / 100;
            } else if (InstructionParser.TryNumberAfterAny(ctx.Text, out double number, out _,
                    "声像", "声相", "pan", "左", "右", "偏")) {
                amount = Math.Abs(number) > 1 ? Math.Abs(number) / 100 : Math.Abs(number);
            } else {
                return null;
            }
            bool left = InstructionParser.HasAny(ctx.Text, "左", "left");
            int sign = left ? -1 : 1;
            bool relative = InstructionParser.HasAny(ctx.Text, "左移", "右移", "偏左", "偏右");
            double current = ctx.TrackPan(index) ?? 0;
            double value = relative ? current + sign * amount : sign * amount;
            if (amount == 0 && !relative) {
                return null;
            }
            value = Math.Clamp(value, -1, 1);
            var args = new ToolArgs().Set("track", index).Set("pan", value);
            string side = value < 0 ? "偏左" : value > 0 ? "偏右" : "居中";
            return ctx.Plan(
                $"声像 {side} {Math.Abs(value) * 100:0.#}%（pan {value:0.##}）",
                ctx.S(ctx.Tool("set_track_pan"), args));
        }

        static AssistantPlan? SetMute(RecipeContext ctx) {
            bool unmute = InstructionParser.HasAny(ctx.Text,
                "取消静音", "解除静音", "恢复", "打开", "开麦", "取消", "不要再静音");
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("mute", !unmute);
            return ctx.Plan($"{ctx.TrackLabel(index)}{(unmute ? "取消静音" : "静音")}",
                ctx.S(ctx.Tool("set_track_mute"), args));
        }

        static AssistantPlan? SetSolo(RecipeContext ctx) {
            bool off = InstructionParser.HasAny(ctx.Text, "取消独奏", "不要独奏", "关掉独奏", "解除");
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("solo", !off);
            return ctx.Plan($"{ctx.TrackLabel(index)}{(off ? "取消独奏" : "独奏")}",
                ctx.S(ctx.Tool("set_track_solo"), args));
        }

        static AssistantPlan? DeleteNotes(RecipeContext ctx) {
            // 「删除第 2 轨」由 remove_track 接管；只有明确说「音符」时才按音符处理。
            if (!InstructionParser.HasAny(ctx.Text, "音符") && InstructionParser.HasAny(ctx.Text, "轨")) {
                return null;
            }
            bool all = InstructionParser.HasAny(ctx.Text, "所有", "全部", "整个", "全段", "整段");
            var args = new ToolArgs().Set("all", all ? true : null);
            return ctx.Plan(all ? "删除整段音符" : "删除选中的音符",
                ctx.S(ctx.Tool("delete_notes"), args));
        }

        static AssistantPlan? DuplicateNotes(RecipeContext ctx) {
            double beats = InstructionParser.TryNumberAfterAny(ctx.Text, out double value, out _,
                "挪", "移", "推") ? Math.Abs(value) : 1;
            if (InstructionParser.HasAny(ctx.Text, "半拍")) {
                beats = 0.5;
            }
            int offset = (int)Math.Round(beats * 480);
            if (InstructionParser.HasAny(ctx.Text, "往前", "前移", "左移")) {
                offset = -offset;
            }
            if (offset == 0) {
                offset = 480;
            }
            var args = new ToolArgs().Set("offset_ticks", offset);
            return ctx.Plan($"复制音符并偏移 {offset} tick",
                ctx.S(ctx.Tool("duplicate_notes"), args));
        }

        static AssistantPlan? MoveNotes(RecipeContext ctx) {
            if (InstructionParser.HasAny(ctx.Text, "移调", "复制")) {
                return null;
            }
            double beats = InstructionParser.TryNumberAfterAny(ctx.Text, out double value, out _,
                "挪", "移", "推") ? Math.Abs(value) : 1;
            if (InstructionParser.HasAny(ctx.Text, "半拍")) {
                beats = 0.5;
            }
            int delta = (int)Math.Round(beats * 480);
            if (InstructionParser.IsForward(ctx.Text)) {
                delta = -delta;
            }
            if (delta == 0) {
                delta = 480;
            }
            var args = new ToolArgs().Set("delta_ticks", delta);
            return ctx.Plan($"音符整体偏移 {delta} tick",
                ctx.S(ctx.Tool("move_notes"), args));
        }

        static AssistantPlan? ResizeNotes(RecipeContext ctx) {
            bool longer = InstructionParser.HasAny(ctx.Text, "拉长", "加长", "延长", "变长");
            double beats = InstructionParser.TryNumberAfterAny(ctx.Text, out double value, out _,
                "长", "拍") ? Math.Abs(value) : 1;
            double delta = longer ? beats : -beats;
            if (delta == 0) {
                return null;
            }
            var args = new ToolArgs().Set("delta_beats", delta);
            return ctx.Plan($"音符时值{(longer ? "增加" : "减少")} {Math.Abs(delta):0.##} 拍",
                ctx.S(ctx.Tool("resize_notes"), args));
        }

        static AssistantPlan? AddNotes(RecipeContext ctx) {
            var syllables = InstructionParser.Solfege(ctx.Text);
            if (syllables.Count == 0) {
                return null;
            }
            int bar = InstructionParser.BarNumber(ctx.Text) ?? 1;
            int duration = InstructionParser.DurationTicks(ctx.Text);
            int beatsPerBar = ctx.BeatsPerBar;
            var notes = new List<Dictionary<string, object?>>();
            for (int i = 0; i < syllables.Count; i++) {
                int noteBar = bar + i / beatsPerBar;
                int beat = 1 + i % beatsPerBar;
                notes.Add(new Dictionary<string, object?> {
                    ["bar"] = noteBar,
                    ["beat"] = beat,
                    ["duration"] = duration,
                    ["tone"] = 60 + syllables[i].Offset,
                    ["lyric"] = syllables[i].Lyric,
                });
            }
            var lyrics = string.Join(" ", syllables.Select(s => s.Lyric));
            int? index = ctx.ResolveTrack();
            var args = new ToolArgs().Set("track", index).Set("notes", notes);
            return ctx.Plan(
                $"在第 {bar} 小节写入 {syllables.Count} 个音符（{lyrics}）",
                ctx.S(ctx.Tool("add_notes"), args));
        }

        static AssistantPlan? TransposeNotes(RecipeContext ctx) {
            int? delta = InstructionParser.SemitoneDelta(ctx.Text);
            if (delta == null || delta.Value == 0) {
                return null;
            }
            var args = new ToolArgs().Set("semitones", delta.Value);
            return ctx.Plan($"整体{(delta.Value > 0 ? "升高" : "降低")} {Math.Abs(delta.Value)} 个半音",
                ctx.S(ctx.Tool("transpose_notes"), args));
        }

        static AssistantPlan? SetLyrics(RecipeContext ctx) {
            var match = Regex.Match(ctx.Text,
                @"(?:改成|换成|设为|写成|写作|填入)\s*(?<lyric>[^\s，,。;；]+)");
            if (!match.Success) {
                return null;
            }
            string lyric = CleanName(match.Groups["lyric"].Value);
            if (lyric.Length == 0) {
                return null;
            }
            var args = new ToolArgs().Set("lyric", lyric);
            return ctx.Plan($"歌词统一改成「{lyric}」",
                ctx.S(ctx.Tool("set_lyrics"), args));
        }

        // ─────────────────────────── 未识别 ───────────────────────────

        static AssistantPlan Unsupported(string instruction) {
            var suggestions = Suggest(instruction);
            var builder = new StringBuilder();
            builder.Append("没听懂「").Append(instruction.Trim()).Append('」');
            if (suggestions.Count > 0) {
                builder.Append("。可以试试：");
                for (int i = 0; i < suggestions.Count; i++) {
                    if (i > 0) {
                        builder.Append("；");
                    }
                    builder.Append(i + 1).Append(") ").Append(suggestions[i]);
                }
            } else {
                builder.Append("，也没找到相近的操作。");
            }
            return AssistantPlan.Empty(builder.ToString());
        }

        /// <summary>按字符二元组重合度挑 3 条最像的示例。</summary>
        static IReadOnlyList<string> Suggest(string instruction) {
            string compact = InstructionParser.Compact(
                InstructionParser.Normalize(instruction));
            var scored = new List<(string Example, int Score)>();
            foreach (var recipe in Recipes) {
                int shapeBonus = recipe.Shape != null && recipe.Shape.IsMatch(compact) ? 50 : 0;
                foreach (var example in recipe.Examples) {
                    int score = shapeBonus + Overlap(compact,
                        InstructionParser.Compact(example));
                    scored.Add((example, score));
                }
            }
            return scored
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .Select(item => item.Example)
                .Distinct()
                .Take(3)
                .ToList();
        }

        static int Overlap(string left, string right) {
            if (left.Length < 2 || right.Length < 2) {
                return 0;
            }
            var grams = new HashSet<string>();
            for (int i = 0; i + 1 < right.Length; i++) {
                grams.Add(right.Substring(i, 2));
            }
            int hits = 0;
            for (int i = 0; i + 1 < left.Length; i++) {
                if (grams.Contains(left.Substring(i, 2))) {
                    hits++;
                }
            }
            return hits;
        }

        // ─────────────────────────── 小工具 ───────────────────────────

        /// <summary>
        /// 抽取「…叫 X」「…改为 X」「…重命名为 X」里的 X。
        /// 取**最后一个**引导词，避免「重命名第 1 轨为 Lead」被开头的「命名为」截错。
        /// </summary>
        static string? ExtractName(string text) {
            var separators = new[] {
                "重命名为", "改名为", "命名为", "名字叫", "名字是", "改成", "改为", "叫", "为",
            };
            int best = -1;
            string? matched = null;
            foreach (var separator in separators) {
                int index = text.LastIndexOf(separator, StringComparison.Ordinal);
                if (index > best) {
                    best = index;
                    matched = separator;
                }
            }
            if (best < 0 || matched == null) {
                return null;
            }
            string tail = text.Substring(best + matched.Length);
            // 「为和声轨」这种尾巴把无意义的「轨」去掉，但别动真正的名字。
            string name = CleanName(tail).TrimEnd('轨', '的');
            return name.Length == 0 ? null : name;
        }

        static string CleanName(string name) {
            var trimmed = name.Trim().Trim('"', '\'', '「', '」', '《', '》', '：', ':');
            return trimmed.Trim();
        }

        static double ClampNullable(double value, double min, double max) =>
            Math.Clamp(value, min, max);

        static readonly (string[] Keys, string Preset)[] MixPresets = {
            (new[] { "空气", "air" }, "vocal_air"),
            (new[] { "干净", "清爽", "clean" }, "clean"),
            (new[] { "温暖", "暖", "warm" }, "warm"),
            (new[] { "电台", "广播", "broadcast" }, "broadcast"),
            (new[] { "小房间", "小室", "small_room" }, "small_room"),
            (new[] { "人声板", "板式", "plate" }, "vocal_plate"),
            (new[] { "大厅", "厅堂", "hall" }, "hall"),
            (new[] { "环境", "氛围", "ambient" }, "ambient"),
            (new[] { "力量", "有力", "power" }, "power"),
            (new[] { "耳语", "气声", "whisper" }, "whisper"),
            (new[] { "关掉预设", "取消预设", "预设关", "off" }, "off"),
        };

        static string? MatchPreset(string text) {
            foreach (var (keys, preset) in MixPresets) {
                if (InstructionParser.HasAny(text, keys)) {
                    return preset;
                }
            }
            return null;
        }

        static string? MatchEqPreset(string text) {
            var table = new (string[] Keys, string Preset)[] {
                (new[] { "空气感", "空气" }, "vocal_air"),
                (new[] { "温暖", "暖" }, "warm"),
                (new[] { "去浑浊", "浑浊", "闷" }, "demud"),
                (new[] { "电话", "telephone" }, "telephone"),
                (new[] { "eq 关", "关闭 eq", "关掉 eq", "旁通" }, "off"),
            };
            foreach (var (keys, preset) in table) {
                if (InstructionParser.HasAny(text, keys)) {
                    return preset;
                }
            }
            return null;
        }

        static string? MatchReverbPreset(string text) {
            var table = new (string[] Keys, string Preset)[] {
                (new[] { "小房间", "小室", "small_room" }, "small_room"),
                (new[] { "板式", "人声板", "plate" }, "vocal_plate"),
                (new[] { "大厅", "厅堂", "hall" }, "hall"),
                (new[] { "环境", "氛围", "ambient" }, "ambient"),
                (new[] { "关掉混响", "关闭混响", "不要混响", "off" }, "off"),
            };
            foreach (var (keys, preset) in table) {
                if (InstructionParser.HasAny(text, keys)) {
                    return preset;
                }
            }
            return null;
        }

        static string? MatchCompPreset(string text) {
            var table = new (string[] Keys, string Preset)[] {
                (new[] { "轻一点", "温柔", "gentle" }, "gentle"),
                (new[] { "流行", "pop" }, "pop"),
                (new[] { "限制", "limit", "压死" }, "limit"),
                (new[] { "关掉压缩", "关闭压缩", "不要压缩", "off" }, "off"),
            };
            foreach (var (keys, preset) in table) {
                if (InstructionParser.HasAny(text, keys)) {
                    return preset;
                }
            }
            return null;
        }

        static string? ResolveAbbr(string text) {
            var match = Regex.Match(text,
                @"(?<![a-z])(dyn|pitd|clr|vel|vol|atk|dec|bre|tenc|eng)(?![a-z])",
                RegexOptions.IgnoreCase);
            if (match.Success) {
                return match.Groups[1].Value.ToLowerInvariant();
            }
            if (InstructionParser.HasAny(text, "力度")) {
                return "dyn";
            }
            if (InstructionParser.HasAny(text, "音量参数")) {
                return "vol";
            }
            if (InstructionParser.HasAny(text, "音高参数", "音高曲线参数")) {
                return "pitd";
            }
            return null;
        }

        // ─────────────────────────── 类型 ───────────────────────────

        sealed class Recipe {
            public Recipe(string key, Regex? shape, Func<RecipeContext, AssistantPlan?> build,
                    IReadOnlyList<string> examples) {
                Key = key;
                Shape = shape;
                Build = build;
                Examples = examples;
            }

            public string Key { get; }
            public Regex? Shape { get; }
            public Func<RecipeContext, AssistantPlan?> Build { get; }
            public IReadOnlyList<string> Examples { get; }

            public bool Matches(string text) =>
                Shape == null || Shape.IsMatch(text);
        }

        /// <summary>一步工具调用（工具名尚未解析成注册表里的实际名字）。</summary>
        internal readonly record struct StepSpec(string Tool, object Args, string? Label = null);

        /// <summary>
        /// 单次规划用到的上下文：指令文本、编辑器快照、工具名解析、计划构造。
        /// 无状态之外的东西都放这里，配方函数因此都写成静态方法。
        /// </summary>
        internal sealed class RecipeContext {
            readonly IAgentToolPort? tools;

            public RecipeContext(string text, AssistantContext context, IAgentToolPort? tools) {
                Text = text;
                Context = context;
                this.tools = tools;
            }

            public string Text { get; }
            public AssistantContext Context { get; }

            /// <summary>没有工具层时（纯单测）也按清单里的名字生成，乐观处理。</summary>
            public string Tool(params string[] names) {
                if (tools == null) {
                    return names.Length > 0 ? names[0] : string.Empty;
                }
                return tools.Resolve(names) ?? names[0];
            }

            public bool HasTool(string name) => tools == null || tools.Has(name);

            public StepSpec S(string tool, object args, string? label = null) =>
                new(tool, args, label);

            public AssistantPlan Plan(string summary, params StepSpec[] steps) {
                var built = steps
                    .Where(step => !string.IsNullOrWhiteSpace(step.Tool))
                    .Select(step => new AssistantStep(
                        step.Tool,
                        JsonSerializer.SerializeToElement(step.Args, AssistantJson.Options),
                        step.Label))
                    .ToArray();
                return new AssistantPlan(summary, built);
            }

            public int BeatsPerBar {
                get {
                    var signatures = Context.Project?.timeSignatures;
                    if (signatures != null && signatures.Count > 0) {
                        int beats = signatures[0].beatPerBar;
                        if (beats > 0) {
                            return beats;
                        }
                    }
                    return 4;
                }
            }

            public int? ResolveTrack() {
                int? explicitIndex = InstructionParser.TrackIndex(Text);
                if (explicitIndex != null) {
                    return explicitIndex;
                }
                string? hint = InstructionParser.TrackNameHint(Text);
                if (hint != null) {
                    int? found = FindTrack(hint);
                    if (found != null) {
                        return found;
                    }
                }
                if (InstructionParser.HasAny(Text, "这条轨", "当前轨", "这轨", "该轨", "本轨", "当前轨道")) {
                    return Context.Part?.trackNo;
                }
                return null;
            }

            int? FindTrack(string hint) {
                var tracks = Context.Project?.tracks;
                if (tracks == null) {
                    return null;
                }
                for (int i = 0; i < tracks.Count; i++) {
                    if (tracks[i].TrackName?.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0) {
                        return i;
                    }
                }
                for (int i = 0; i < tracks.Count; i++) {
                    if (tracks[i].Singer?.Name?.IndexOf(hint,
                            StringComparison.OrdinalIgnoreCase) >= 0) {
                        return i;
                    }
                }
                return null;
            }

            public UTrack? TrackAt(int? index) {
                var tracks = Context.Project?.tracks;
                if (index == null || tracks == null
                        || index.Value < 0 || index.Value >= tracks.Count) {
                    return null;
                }
                return tracks[index.Value];
            }

            public double? TrackVolume(int? index) => TrackAt(index)?.Volume;

            public double? TrackPan(int? index) => TrackAt(index)?.Pan;

            public string TrackLabel(int? index) =>
                index == null ? "当前轨" : $"第 {index.Value + 1} 轨";
        }

        /// <summary>工具参数容器：null 值不落进 JSON，避免把工具可选参数写成 null。</summary>
        internal sealed class ToolArgs : Dictionary<string, object?> {
            public ToolArgs Set(string key, object? value) {
                if (value != null) {
                    this[key] = value;
                }
                return this;
            }
        }
    }
}
