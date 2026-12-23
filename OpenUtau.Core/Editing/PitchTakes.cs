using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Tools;
using OpenUtau.Core.Ustx;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core.Editing {
    /// <summary>片段内的音高版本。编号 0 表示不叠加生成的偏移，手绘 PITD 始终独立。</summary>
    public sealed record PitchTakeInfo(int Id, int Seed, string Source, bool Active) {
        public string Label(bool chinese) {
            if (Id == 0) return chinese ? "原曲线" : "Original";
            string source = Source switch {
                "model" => "DiffSinger",
                "mix" => chinese ? "选区合并" : "Comp",
                "retake" => chinese ? "重录" : "Retake",
                _ => chinese ? "本地" : "Local",
            };
            return (chinese ? $"版本 {Id}" : $"Take {Id}") + $" · {source}" +
                (Source is "model" or "mix" ? "" : $" · {Seed}");
        }
    }

    /// <summary>使用现有分段曲线保存片段相对的音分偏移，不注册新表情。只在渲染快照中读取已启用的版本。</summary>
    public static class PitchTakes {
        private const string Prefix = "nextutau.pitch.v1.";
        private const int Step = UMaskedCurve.interval;

        private static string Key(PitchTakeInfo item) =>
            FormattableString.Invariant($"{Prefix}{(item.Active ? "on" : "off")}.{item.Id}.{item.Seed}.{item.Source}");

        private static PitchTakeInfo? Parse(UMaskedCurve curve) {
            if (curve.abbr?.StartsWith(Prefix, StringComparison.Ordinal) != true) return null;
            string[] parts = curve.abbr[Prefix.Length..].Split('.');
            if (parts.Length != 4 || parts[0] is not ("on" or "off") ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0 ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int seed) ||
                parts[3] is not ("local" or "retake" or "model" or "mix")) return null;
            return new(id, seed, parts[3], parts[0] == "on");
        }

        /// <summary>按创建顺序列出所有版本，首项始终为原曲线。</summary>
        public static IReadOnlyList<PitchTakeInfo> List(UVoicePart part) {
            List<PitchTakeInfo> result = [new(0, 0, "", true)];
            foreach (var curve in part.maskedCurves) {
                if (Parse(curve) is not { } item) continue;
                if (item.Active) result[0] = result[0] with { Active = false };
                result.Add(item);
            }
            return result;
        }

        /// <summary>分片剪辑时只处理本程序识别的版本，其他分段曲线仍使用原有通道。</summary>
        public static bool IsVersion(UMaskedCurve c) => Parse(c) != null;
        internal static UMaskedCurve? Active(UVoicePart part) =>
            part.maskedCurves.Find(c => c.abbr?.StartsWith(Prefix + "on.", StringComparison.Ordinal) == true
                && Parse(c) is { Active: true });
        internal static bool HasVersions(UVoicePart part) => part.maskedCurves.Exists(IsVersion);

        /// <summary>调整片段左边界时平移所有版本。新建采样段外壳，保留撤销历史持有的原始位置。</summary>
        internal static void ShiftOrigin(UVoicePart part, int delta) {
            if (delta == 0) return;
            for (int i = 0; i < part.maskedCurves.Count; i++) {
                var curve = part.maskedCurves[i];
                if (!IsVersion(curve) && !SingingStore.Owns(curve)) continue;
                part.maskedCurves[i] = new UMaskedCurve(curve.abbr) {
                    runs = [.. curve.runs.Select(r => new UMaskedRun { x = r.x + delta, ys = r.ys })],
                };
            }
        }

        /// <summary>合并时按版本号拼接备选演唱。各片段选用了不同版本时，额外保存一条当前演唱。</summary>
        public static List<UMaskedCurve> MergeVersions(IEnumerable<UVoicePart> parts, int origin) {
            var sources = parts.OrderBy(p => p.position).Select(p => (
                Part: p, Active: Active(p), Versions: p.maskedCurves.Where(IsVersion)
                    .GroupBy(c => Parse(c)!.Id).ToDictionary(g => g.Key, g => g.First()))).ToList();
            int[] ids = [.. sources.SelectMany(s => s.Versions.Keys).Distinct().Order()];
            if (ids.Length == 0) return [];
            int[] active = [.. sources.Where(s => s.Versions.Count > 0)
                .Select(s => s.Active == null ? 0 : Parse(s.Active)!.Id).Distinct()];
            List<UMaskedCurve> versions = [];
            foreach (int id in ids) {
                var tags = sources.Where(s => s.Versions.ContainsKey(id))
                    .Select(s => Parse(s.Versions[id])! with { Active = false }).Distinct().ToList();
                var tag = tags.Count == 1 ? tags[0] : new PitchTakeInfo(id, 0, "mix", false);
                versions.Add(Combine(tag with { Active = active.Length == 1 && active[0] == id }, false));
            }
            if (active.Length > 1) versions.Add(Combine(new(NextId(ids), 0, "mix", true), true));
            return versions;

            UMaskedCurve Combine(PitchTakeInfo tag, bool useCurrent) {
                var output = new UMaskedCurve(Key(tag));
                foreach (var (part, selected, takes) in sources) {
                    var curve = useCurrent ? selected : takes.GetValueOrDefault(tag.Id);
                    int offset = part.position - origin;
                    if (curve == null) continue;
                    foreach (var r in curve.runs) {
                        if (r.ys.Length == 0) continue;
                        // 仅合并操作需要对齐不同片段的采样相位；空白区间不分配数组。
                        int first = (int)Math.Ceiling((offset + (double)Math.Max(0, r.x)) / Step) * Step;
                        int last = offset + Math.Min(part.Duration - 1, r.End);
                        if (first > last) continue;
                        int length = (last - first) / Step + 1;
                        var ys = new float[length];
                        int local = first - offset;
                        if ((local - r.x) % Step == 0) Array.Copy(r.ys, (local - r.x) / Step, ys, 0, length);
                        else for (int k = 0; k < length; ++k) curve.TrySample(local + k * Step, out ys[k]);
                        output.runs.Add(new UMaskedRun { x = first, ys = ys });
                    }
                }
                // 合并重叠片段时按时间较后的片段优先，保持查找所需的有序无重叠结构。
                if (output.runs.Zip(output.runs.Skip(1), (a, b) => (long)a.End + Step >= b.x).Any(overlap => overlap))
                    output.SetSteps(output.ToSteps());
                return output;
            }
        }

        private static int NextId(IEnumerable<int> current) {
            int max = current.Max();
            if (max < int.MaxValue) return max + 1;
            var used = current.ToHashSet();
            int id = 1;
            while (used.Contains(id)) id++;
            return id;
        }

        /// <summary>切换到指定版本或原曲线。删除当前版本后恢复原曲线，不隐式启用其它版本。</summary>
        public static AssistantToolResult Select(UVoicePart part, int id) => Change(part, id, false);
        public static AssistantToolResult Delete(UVoicePart part, int id) => Change(part, id, true);

        /// <summary>将另一版的选中音符拼入当前演唱，另存为新版。选原曲线时只清除选区的生成偏移。</summary>
        public static AssistantToolResult ApplyToSelection(UVoicePart part, int id, IReadOnlyCollection<UNote> notes) {
            var project = DocManager.Inst.Project;
            if (!project.parts.Contains(part) || notes.Count == 0 || notes.Any(n => !part.notes.Contains(n)))
                return PitchEditSnapshot.Stale();
            var source = id == 0 ? null : part.maskedCurves.Find(c => Parse(c)?.Id == id);
            if (source == null && id != 0) return AssistantToolResult.Failure("找不到该音高版本，请刷新。");
            var basis = Active(part);
            if (ReferenceEquals(basis, source)) return AssistantToolResult.Success("已在使用这个版本。");
            try { notes = PerformanceRetake.Targets(project, part, notes); }
            catch (ArgumentException e) { return AssistantToolResult.Failure(e.Message); }
            var spans = notes.Select(n => (n.position, n.End));
            var take = Overlay(basis, spans, tick =>
                source != null && source.TrySample(tick, out float value) ? value : 0);
            if (take == null) return AssistantToolResult.Success("选中音符的音高已经相同。");
            return ToolContext.Run(() => new ToolBuild($"已为 {notes.Count} 个音符应用所选音高并另存为新版本。",
                Create(part, take, id, "mix", notes.Min(n => n.position))));
        }

        private static AssistantToolResult Change(UVoicePart part, int id, bool remove) {
            if (!DocManager.Inst.Project.parts.Contains(part)) return PitchEditSnapshot.Stale();
            if (id < 0 || remove && id == 0) return AssistantToolResult.Failure("不能删除原曲线。");
            var list = List(part);
            var entry = list.FirstOrDefault(t => t.Id == id);
            if (entry == null) return AssistantToolResult.Failure("找不到该音高版本，请刷新。");
            if (!remove && entry.Active) return AssistantToolResult.Success("已在使用这个版本。");
            string summary = remove ? $"已删除音高版本 {id}。" : id == 0 ? "已恢复原曲线。" : $"已启用音高版本 {id}。";
            return ToolContext.Run(() => new ToolBuild(summary, new ChangePitchTakeCommand(part,
                remove ? null : id, remove ? id : null, null, 0)));
        }

        /// <summary>生成范围以外继承原激活版本。先按相邻音符合并范围，再保留非网格边缘的插值保护点。</summary>
        internal static UMaskedCurve? Overlay(UMaskedCurve? basis, IEnumerable<(int Start, int End)> coverage,
                Func<int, float?> sample, CancellationToken token = default) {
            token.ThrowIfCancellationRequested();
            var ranges = new List<(int Start, int End)>();
            foreach (var (start, end) in coverage.OrderBy(r => r.Start)) {
                if (end <= start) continue;
                if (ranges.Count != 0 && start <= ranges[^1].End)
                    ranges[^1] = (ranges[^1].Start, Math.Max(end, ranges[^1].End));
                else ranges.Add((start, end));
            }
            if (ranges.Count == 0) return null;
            int phase = basis?.runs.FirstOrDefault(r => r.ys.Length > 0)?.x % Step ?? 0;
            // 选区与旧曲线都是有序的。单调合并，避免为整首歌的每一个网格点分配树节点。
            UMaskedCurve result = new();
            List<float> values = [];
            int runStart = 0, run = 0, index = 0;
            long previousTick = long.MinValue;
            void Flush() {
                if (values.Count == 0) return;
                result.runs.Add(new UMaskedRun { x = runStart, ys = [.. values] });
                values.Clear();
            }
            void Append(int tick, float value) {
                if (previousTick + Step != tick) {
                    Flush();
                    runStart = tick;
                }
                previousTick = tick;
                values.Add(value);
            }
            long OldTick() {
                while (basis != null && run < basis.runs.Count) {
                    var r = basis.runs[run];
                    if (index < r.ys.Length) return (long)r.x + (long)index * Step;
                    run++;
                    index = 0;
                }
                return long.MaxValue;
            }
            void CopyUntil(long limit) {
                for (long tick = OldTick(); tick < limit; tick = OldTick()) {
                    token.ThrowIfCancellationRequested();
                    Append((int)tick, basis!.runs[run].ys[index++]);
                }
            }
            bool changed = false;
            foreach (var (start, end) in ranges) {
                // 仅修改插值支撑完全在选区中的点，保证选区外的非网格采样也不改变。
                long first = (long)Math.Ceiling(((double)start - phase) / Step) * Step + phase;
                for (long x = first; x < end; x += Step) {
                    token.ThrowIfCancellationRequested();
                    int tick = (int)x;
                    if (sample(tick) is not float value || !float.IsFinite(value)) continue;
                    CopyUntil(x);
                    if ((x - Step < start && previousTick == x - Step) ||
                        (x + Step > end && basis?.TrySample(x + Step, out _) == true)) continue;
                    float previous = OldTick() == x ? basis!.runs[run].ys[index++] : 0;
                    if (value != previous) changed = true;
                    Append(tick, value);
                }
            }
            if (!changed) return null;
            CopyUntil(long.MaxValue);
            Flush();
            return result;
        }

        internal static UCommand Create(UVoicePart part, UMaskedCurve data, int seed, string source, int start) {
            int id = NextId(List(part).Select(item => item.Id));
            var added = new UMaskedCurve(Key(new(id, seed, source, true))) { runs = data.runs };
            return new ChangePitchTakeCommand(part, id, null, added, start);
        }

        /// <summary>不复制其它版本的大数组。改动时替换外层对象，撤销时按原顺序还原。</summary>
        internal sealed class ChangePitchTakeCommand : ExpCommand {
            private readonly UMaskedCurve[] before;
            private readonly UMaskedCurve[] after;
            internal ChangePitchTakeCommand(UVoicePart part, int? activate, int? remove, UMaskedCurve? add, int start)
                : base(part) {
                Key = Expr.PITD;
                before = [.. part.maskedCurves.Where(IsVersion)];
                List<UMaskedCurve> next = [];
                foreach (var curve in before) {
                    var item = Parse(curve)!;
                    if (item.Id == remove) continue;
                    if (activate.HasValue && item.Active != (item.Id == activate)) {
                        next.Add(new UMaskedCurve(PitchTakes.Key(item with { Active = item.Id == activate })) {
                            runs = curve.runs,
                        });
                    } else next.Add(curve);
                }
                if (add != null) next.Add(add);
                after = [.. next];
            }
            public override ValidateOptions ValidateOptions => new() {
                Part = Part, SkipTiming = true, SkipPhoneme = true, SkipPhonemizer = true,
            };
            public override string ToString() => "切换音高版本";
            public override void Execute() => Apply(after);
            public override void Unexecute() => Apply(before);
            private void Apply(UMaskedCurve[] curves) {
                Part.maskedCurves.RemoveAll(IsVersion);
                Part.maskedCurves.AddRange(curves);
            }
        }
    }
}
