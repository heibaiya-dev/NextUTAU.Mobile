using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtauMobile.NextTuning;

/// <summary>按当前渲染器和音源实际接受的参数生成选区命令；只在 Commit 中写入工程。</summary>
internal sealed class SelectionTuning(UProject project, UVoicePart part, UTrack track, UNote[] notes)
{
    private readonly List<UCommand> _changes = [];

    /// <summary>移动版未公开歌手内部配置，使用和加载器相同的强类型配置与 YAML 解析器。</summary>
    internal static DsConfig? ReadConfig(string directory)
    {
        try
        {
            using StreamReader reader = File.OpenText(Path.Combine(directory, "dsconfig.yaml"));
            return Yaml.DefaultDeserializer.Deserialize<DsConfig>(reader);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "无法确认音源支持的表情参数");
            return null;
        }
    }

    /// <summary>过滤描述符范围错误、音源不支持和仅由渲染器声明但模型未启用的表情。</summary>
    internal static UExpressionDescriptor? Supported(UProject project, UTrack track, string key, DsConfig? config)
    {
        if (key is Expr.TENC or Expr.BREC or Expr.VOIC or Expr.GENC &&
            OpenUtau.Core.Editing.PitchCapabilities.UsesExternalResampler(track)) return null;
        UExpressionType kind = key is Expr.NORM or Expr.VOL ? UExpressionType.Numerical : UExpressionType.Curve;
        if (!track.TryGetExpDescriptor(project, key, out UExpressionDescriptor descriptor) || descriptor.type != kind ||
            !float.IsFinite(descriptor.min) || !float.IsFinite(descriptor.max) || !float.IsFinite(descriptor.defaultValue) ||
            !float.IsFinite(descriptor.CustomDefaultValue) || descriptor.min < -100_000 || descriptor.max > 100_000 ||
            Math.Ceiling(descriptor.min) >= Math.Floor(descriptor.max) ||
            track.RendererSettings?.Renderer is not { } renderer || !renderer.SupportsExpression(descriptor)) return null;
        if (key is not (Expr.PITD or Expr.DYN) &&
            (renderer is SineRenderer || track.Singer is not { Found: true, Loaded: true })) return null;
        if (track.Singer?.SingerType == USingerType.DiffSinger && renderer is DiffSingerRenderer)
        {
            bool enabled = key switch
            {
                Expr.BREC => config?.useBreathinessEmbed == true,
                Expr.TENC => config?.useTensionEmbed == true,
                Expr.VOIC => config?.useVoicingEmbed == true,
                Expr.GENC => config?.useKeyShiftEmbed == true,
                DiffSingerUtils.ENE => config?.useEnergyEmbed == true,
                DiffSingerUtils.VELC => config?.useSpeedEmbed == true,
                _ => true
            };
            if (!enabled) return null;
        }
        return descriptor;
    }

    /// <summary>跳过等价写入，避免反复应用预设时污染撤销栈。</summary>
    internal void Curve(UCurve curve, UExpressionDescriptor descriptor)
    {
        curve.descriptor = descriptor;
        UCurve? current = part.curves.Find(c => c.abbr == curve.abbr);
        if (!TuningCurves.Same(current, curve)) _changes.Add(new ReplaceTuningCurveCommand(part, curve));
    }

    /// <summary>对每个连通区间分别画斜线；起止值相同时即为恒值写入。</summary>
    internal void Ramp(UExpressionDescriptor descriptor, int startValue, int endValue)
    {
        int min = (int)Math.Ceiling(descriptor.min), max = (int)Math.Floor(descriptor.max);
        startValue = Math.Clamp(startValue, min, max);
        endValue = Math.Clamp(endValue, min, max);
        UCurve? before = part.curves.Find(c => c.abbr == descriptor.abbr);
        List<CurveShape> shapes = [];
        foreach ((int start, int end) in TuningCurves.Intervals(notes, part.Duration))
        {
            if (startValue == endValue && (before?.IsEmptyBetween(start, end - 1, startValue) ??
                startValue == (int)descriptor.defaultValue)) continue;
            shapes.Add(new CurveShape(start, end, [(start, startValue), (end - 1, endValue)]));
        }
        if (shapes.Count > 0) Curve(TuningCurves.Overlay(descriptor, before, shapes), descriptor);
    }

    /// <summary>以轨道默认值为基准，强度 100 时沿用桌面耳语配比；只有显式补偿的 VOL 做增量。</summary>
    internal void Whisper(IEnumerable<UExpressionDescriptor> supported, int strength, int boost)
    {
        foreach (UExpressionDescriptor descriptor in supported)
        {
            string key = descriptor.abbr;
            if (key == Expr.VOL && boost == 0) continue;
            float baseline = descriptor.CustomDefaultValue;
            float limit = key == Expr.BREC ? descriptor.max : descriptor.min;
            float ratio = (key == Expr.VOIC ? .25f : .20f) * strength / 100f;
            int target = (int)MathF.Round(baseline + (limit - baseline) * ratio);
            if (key is Expr.NORM or Expr.VOL)
            {
                SetPhonemesCommand command = new(part, notes, descriptor, target, boost);
                if (command.HasChanges) _changes.Add(command);
            }
            else if (key is Expr.VOIC or Expr.BREC or Expr.TENC)
            {
                Ramp(descriptor, target, target);
            }
        }
    }

    /// <summary>以实际毫秒长度筛选长音，保留原本的相位、漂移及音量联动。</summary>
    internal void Vibrato(int minimumMs, int length, int depth, int period, bool replace)
    {
        foreach (UNote note in notes)
        {
            if ((!replace && note.vibrato.length > 0) ||
                project.timeAxis.MsBetweenTickPos(part.position + note.position, part.position + note.End) < minimumMs) continue;
            UVibrato vibrato = note.vibrato.Clone();
            if (vibrato.length == length && vibrato.depth == depth && vibrato.period == period) continue;
            vibrato.length = length;
            vibrato.depth = depth;
            vibrato.period = period;
            _changes.Add(new SetVibratoCommand(part, note, vibrato));
        }
    }

    /// <summary>不移动任何音符，仅为相邻音符设置平滑滑音。默认保留手绘的多点音高。</summary>
    internal void Portamento(int leadMs, int tailMs, bool replace)
    {
        foreach (UNote note in notes)
        {
            if (note.Prev is not { } previous || previous.End != note.position || previous.AdjustedTone == note.AdjustedTone ||
                (!replace && (note.pitch.data.Count > 2 || !note.pitch.snapFirst))) continue;
            float lead = (float)Math.Min(leadMs, previous.DurationMs / 2);
            float tail = (float)Math.Min(tailMs, note.DurationMs / 2);
            if (lead + tail <= 0) continue;
            UPitch pitch = new();
            pitch.AddPoint(new PitchPoint(-lead, (previous.AdjustedTone - note.AdjustedTone) * 10));
            pitch.AddPoint(new PitchPoint(tail, 0));
            if (note.pitch.snapFirst && note.pitch.data.Select(p => (p.X, p.Y, p.shape))
                .SequenceEqual(pitch.data.Select(p => (p.X, p.Y, p.shape)))) continue;
            _changes.Add(new SetPitchPointsCommand(part, note, pitch));
        }
    }

    /// <summary>以音分设置或平移原有的音符微调，遵循移动端音符属性的范围。</summary>
    internal void FineTune(int cents, bool relative)
    {
        int[] values = [.. notes.Select(n => relative ? Math.Clamp(n.tuning + cents, -100, 100) : cents)];
        if (!values.SequenceEqual(notes.Select(n => n.tuning))) _changes.Add(new ChangeNoteTuningCommand(part, notes, values));
    }

    /// <summary>一次操作只占一个撤销步骤。命令执行失败时回滚本次修改，不接管其他编辑中的撤销组。</summary>
    internal bool Commit(DocManager doc)
    {
        if (_changes.Count == 0) return false;
        if (doc.HasOpenUndoGroup || doc.Project != project || !project.parts.Contains(part) ||
            (uint)part.trackNo >= (uint)project.tracks.Count || project.tracks[part.trackNo] != track ||
            notes.Any(n => !part.notes.Contains(n))) return false;
        doc.StartUndoGroup("command.batch.note", deferValidate: true);
        try
        {
            foreach (UCommand command in _changes) doc.ExecuteCmd(command);
        }
        catch
        {
            doc.RollBackUndoGroup();
            throw;
        }
        finally
        {
            doc.EndUndoGroup();
        }
        return true;
    }

    /// <summary>仅修改实际音素的目标表达式，保留缺省、稀疏索引和未生成音素时的撤销语义。</summary>
    private sealed class SetPhonemesCommand : ExpCommand
    {
        private readonly List<(UNote Note, UExpression[] Before, UExpression[] After)> _edits = [];
        internal bool HasChanges => _edits.Count > 0;

        internal SetPhonemesCommand(UVoicePart part, UNote[] notes, UExpressionDescriptor descriptor, int target, int boost) : base(part)
        {
            Key = descriptor.abbr;
            foreach (UNote note in notes)
            {
                UExpression[] before = [.. note.phonemeExpressions.Where(e => e.abbr == Key)];
                List<UExpression> after = [.. before];
                foreach (int index in note.phonemeIndexes.Prepend(0).Distinct())
                {
                    float current = before.FirstOrDefault(e => e.index == index)?.value ??
                        note.phonemizerExpressions.FirstOrDefault(e => e.abbr == Key && e.index == index)?.value ??
                        descriptor.CustomDefaultValue;
                    float value = Math.Clamp(Key == Expr.VOL ? current + boost : target, descriptor.min, descriptor.max);
                    if (value == current) continue;
                    after.RemoveAll(e => e.index == index);
                    after.Add(new UExpression(descriptor) { index = index, value = value });
                }
                if (!before.SequenceEqual(after)) _edits.Add((note, before, [.. after]));
            }
        }

        public override string ToString() => $"Whisper expression {Key}";
        public override void Execute() => Apply(false);
        public override void Unexecute() => Apply(true);

        private void Apply(bool undo)
        {
            foreach ((UNote note, UExpression[] before, UExpression[] after) in _edits)
            {
                note.phonemeExpressions.RemoveAll(e => e.abbr == Key);
                note.phonemeExpressions.AddRange(undo ? before : after);
            }
        }
    }
}
