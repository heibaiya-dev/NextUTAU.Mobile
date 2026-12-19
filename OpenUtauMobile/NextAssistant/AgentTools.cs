using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.NextAssistant;

/// <summary>仅本地编辑预览可以提供确认操作；对话服务无法创建或执行操作。</summary>
internal sealed record ToolResult(string Title, string Text, Func<ToolResult>? Apply = null);

/// <summary>在编辑器线程上读取当前工程。只有确认预览后才向工程提交命令。</summary>
internal sealed class AgentTools(EditorViewModel editor) : PopupViewModelBase
{
    private readonly UProject project = DocManager.Inst.Project;
    private const string SelectHint = "请先在钢琴卷帘中选中音符，再打开 Agent。";

    internal bool IsReady => ReferenceEquals(project, DocManager.Inst.Project) && !editor.IsLoadingProject &&
        editor.CanEditProject && !PianoRollViewModel.IsBatchEditRunning && !DocManager.Inst.HasOpenUndoGroup;

    internal int SelectionCount => editor.PianoRollViewModel.SelectedNotes.Count;

    /// <summary>允许分享的摘要只有数值，独立于包含歌词、别名等信息的本地报告。</summary>
    internal string AnonymousSummary()
    {
        UVoicePart[] voices = [.. project.parts.OfType<UVoicePart>()];
        return $"{project.tracks.Count} 条轨道 · {voices.Length} 个声乐片段 · {project.parts.OfType<UWavePart>().Count()} 个音频片段\n" +
            $"{voices.Sum(part => part.notes.Count)} 个音符 · 已选 {SelectionCount} 个 · 起始速度 {project.tempos.FirstOrDefault()?.bpm:0.##} BPM";
    }

    internal ToolResult InspectProject()
    {
        int overlaps = 0, blank = 0, unavailable = 0;
        string? firstOverlap = null;
        foreach (UVoicePart part in project.parts.OfType<UVoicePart>())
        {
            if (part.notes.Count == 0) continue;
            if (project.tracks.ElementAtOrDefault(part.trackNo)?.Singer is not { Found: true, Loaded: true }) unavailable++;
            int end = int.MinValue;
            foreach (UNote note in part.notes)
            {
                if (note.position < end)
                {
                    overlaps++;
                    firstOverlap ??= Location(part, note.position);
                }
                end = Math.Max(end, note.End);
                if (string.IsNullOrWhiteSpace(note.lyric)) blank++;
            }
        }
        StringBuilder report = new(AnonymousSummary());
        if (overlaps > 0) report.Append($"\n\n{overlaps} 个音符与前音重叠，首处在{firstOverlap}。请检查前音时长。");
        if (blank > 0) report.Append($"\n\n{blank} 个音符没有歌词，请检查发音。");
        if (unavailable > 0) report.Append($"\n\n{unavailable} 个声乐片段的声库尚未加载，请检查轨道设置。");
        if (overlaps + blank + unavailable == 0)
        {
            report.Append(project.parts.OfType<UVoicePart>().Any(p => p.notes.Count > 0)
                ? "\n\n未发现音符重叠、空歌词或声库未加载问题。" : "\n\n工程中还没有音符。");
        }
        return new("工程概览", report.ToString());
    }

    internal ToolResult InspectSelection()
    {
        UVoicePart? part = editor.EditingVoicePart;
        if (part == null || SelectionCount == 0) return new("未选择音符", SelectHint);
        HashSet<UNote> selected = [.. editor.PianoRollViewModel.SelectedNotes];
        UNote[] notes = [.. part.notes.Where(selected.Contains)];
        if (notes.Length != selected.Count) return new("选区已变化", SelectHint);
        int overlaps = notes.Count(n => n.Prev?.End > n.position || n.Next?.position < n.End);
        int gaps = notes.Count(n => n.Next != null && CanFill(n, n.Next));
        string range = $"{MusicMath.GetToneName(notes.Min(n => n.tone))} – {MusicMath.GetToneName(notes.Max(n => n.tone))}";
        return new($"已选 {notes.Length} 个音符 · {range}",
            $"起点：{Location(part, notes[0].position)}\n时长：{notes.Min(n => n.duration)} – {notes.Max(n => n.duration)} tick\n" +
            $"与相邻音符重叠：{overlaps} 个\n音符后方的短间隙：{gaps} 处\n\n" +
            (overlaps > 0 ? "请先修整重叠时值，避免吞音。" : gaps > 0 ? "如需连唱，可预览补间隙；换气处建议保留停顿。" : "相邻音符没有重叠或短间隙。"));
    }

    /// <summary>不触发渲染和音素化，尚未就绪的片段不计入已检查范围。</summary>
    internal ToolResult InspectPhonemes()
    {
        const int limit = 12;
        int scanned = 0, pending = 0, missing = 0, errors = 0;
        StringBuilder details = new();
        foreach (UVoicePart part in project.parts.OfType<UVoicePart>())
        {
            if (part.notes.Count == 0) continue;
            if (!part.PhonemesUpToDate) { pending++; continue; }
            if (part.phonemes.Count == 0) { missing++; continue; }
            scanned++;
            foreach (UPhoneme phone in part.phonemes)
            {
                if (!phone.Error) continue;
                errors++;
                if (errors > limit) continue;
                string reason = phone.ErrorException?.Message switch
                {
                    "Singer is not loaded." => "声库未加载",
                    "Phoneme duration is not positive." => "音素时长无效",
                    string message when message.StartsWith("Oto not found", StringComparison.Ordinal) => "声库中找不到别名",
                    _ when phone.Parent?.OverlapError == true => "所属音符重叠",
                    _ => "请检查音素器与声库映射"
                };
                details.Append($"\n\n{Location(part, phone.position)}\n「{phone.Parent?.lyric}」 → {phone.phoneme ?? phone.rawPhoneme} · {reason}");
            }
        }
        string summary = scanned == 0 ? "没有可检查的已生成音素。" : $"已检查 {scanned} 个声乐片段。";
        if (pending > 0) summary += $"\n{pending} 个片段正在更新，请稍后复查。";
        if (missing > 0) summary += $"\n{missing} 个片段尚未生成音素。";
        if (errors > limit) summary += $"\n仅列出前 {limit} 处。";
        return new(scanned == 0 ? "音素检查" : $"错误音素 · {errors} 个", summary + details);
    }

    private string Location(UVoicePart part, int position)
    {
        int tick = part.position + position;
        if (tick < 0) return $"轨道 {part.trackNo + 1} · {tick} tick";
        project.timeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int offset);
        return $"轨道 {part.trackNo + 1} · 第 {bar + 1} 小节第 {beat + 1} 拍" + (offset == 0 ? "" : $" + {offset} tick");
    }

    private bool CanFill(UNote current, UNote next) => next.position > current.End && next.position - current.End <= project.resolution;

    /// <summary>按片段网格量化，或延长选中的前音。遍历整个片段以保护未选中音符。</summary>
    internal ToolResult Preview(int division)
    {
        UVoicePart? part = editor.EditingVoicePart;
        if (part == null || SelectionCount == 0) return new("未选择音符", SelectHint);
        if (SelectionCount > 256) return new("请分批修整", "每次最多修整 256 个音符，请缩小选区。");
        HashSet<UNote> selected = [.. editor.PianoRollViewModel.SelectedNotes];
        if (!project.parts.Contains(part) || !selected.All(part.notes.Contains)) return new("选区已变化", SelectHint);

        List<NoteCommand> changes = [];
        int grid = division == 0 ? 0 : project.resolution * 4 / division;
        int totalGap = 0, largestMove = 0;
        long end = long.MinValue, movedEnd = long.MinValue;
        foreach (UNote note in part.notes)
        {
            long start = note.position;
            if (selected.Contains(note))
            {
                if (grid != 0) start = (start + grid / 2) / grid * grid;
                else if (start >= end && note.Next is { } next && CanFill(note, next))
                {
                    totalGap += next.position - note.End;
                    changes.Add(new ResizeNoteCommand(part, note, next.position - note.End));
                }
            }
            long newEnd = start + note.duration;
            if (start < movedEnd || (start != note.position && (start < end || start < 0 || newEnd > int.MaxValue)))
            {
                return new("无法量化", "对齐后音符会重叠或越界。请缩小选区或使用更细的网格。工程未修改。");
            }
            if (start != note.position)
            {
                movedEnd = newEnd;
                int shift = (int)(start - note.position);
                largestMove = Math.Max(largestMove, Math.Abs(shift));
                changes.Add(new MoveNoteCommand(part, note, shift, 0));
            }
            end = Math.Max(end, newEnd);
        }
        if (changes.Count == 0) return new("无需修改", grid == 0 ? "没有可填补的短间隙。" : "选中的音符已对齐网格。");

        DocRevision revision = DocManager.Inst.Revision;
        string operation = grid == 0 ? "补间隙" : $"1/{division} 量化";
        string description = grid == 0
            ? $"共延长 {totalGap} tick 至下一音起点，跳过大于四分音符的间隙。"
            : $"起点对齐到片段内最近的 1/{division} 网格，最多移动 {largestMove} tick，保留时长。";
        return new($"预览 · {operation}", $"将调整 {changes.Count} 个音符。{description}\n确认后可在编辑器中整批撤销。", Apply);

        ToolResult Apply()
        {
            DocManager manager = DocManager.Inst;
            if (!IsReady || manager.Revision != revision || editor.EditingVoicePart != part || !project.parts.Contains(part) ||
                !selected.SetEquals(editor.PianoRollViewModel.SelectedNotes) || !selected.All(part.notes.Contains))
            {
                return new("预览已过期", "工程或选区已变化，请重新预览。没有写入修改。");
            }
            manager.StartUndoGroup("command.batch.note", deferValidate: true);
            try
            {
                foreach (NoteCommand change in changes) manager.ExecuteCmd(change);
            }
            catch
            {
                manager.RollBackUndoGroup();
                throw;
            }
            finally
            {
                manager.EndUndoGroup();
            }
            return new($"已完成 · {operation}", $"已调整 {changes.Count} 个音符。请试听效果，可在编辑器中点「撤销」整批还原。");
        }
    }
}
