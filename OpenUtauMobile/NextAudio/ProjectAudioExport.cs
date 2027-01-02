using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.Wave;
using NextUTAU.Watermarks;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services;
using Serilog;

namespace OpenUtauMobile.NextAudio;

/// <summary>让内核只写入本次独占的目录。全部音频就绪后才在目标目录内逐个原子发布。</summary>
internal static class ProjectAudioExport
{
    /// <summary>分轨时核对内核的全部输出，只发布至少一个歌声分片含音符的未静音轨道。</summary>
    internal static async Task ExportAsync(UProject project, string exportPath, bool tracks)
    {
        string destination = Path.GetFullPath(exportPath);
        string directory = Path.GetDirectoryName(destination)!;
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("nextutau-export-");
        try
        {
            string renderPath = Path.Combine(scratch.FullName, Path.GetFileName(destination));
            Dictionary<string, bool> plan = tracks ? PlanTracks(project, renderPath) : new() { [renderPath] = true };
            RenderWatch watch = new(scratch.FullName);
            DocManager.Inst.AddSubscriber(watch);
            try
            {
                if (tracks) await PlaybackManager.Inst.RenderToFiles(project, renderPath);
                else await PlaybackManager.Inst.RenderMixdown(project, renderPath);

                // 内核会捕获异常并异步通知主线程。等本次通知出队，避免把已写出部分采样的 WAV 当作成品。
                TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                DocManager.Inst.PostOnUIThread(() => drained.TrySetResult());
                await drained.Task;
            }
            finally
            {
                DocManager.Inst.RemoveSubscriber(watch);
            }
            if (watch.Failure != null) throw new IOException("工程音频渲染失败。", watch.Failure);
            if (!ReferenceEquals(project, DocManager.Inst.Project)) throw new InvalidOperationException("导出期间已切换工程。");

            await Task.Run(async () =>
            {
                // 空轨也会产生 WAV 头。先逐个核对私有目录中的文件名，不能让空轨或多余文件顶替缺失的分轨。
                HashSet<string> files = tracks ? [.. Directory.EnumerateFiles(scratch.FullName, "*.wav")]
                    : File.Exists(renderPath) ? [renderPath] : [];
                if (files.Count != plan.Count)
                    throw new InvalidDataException($"工程音频输出不完整：预计 {plan.Count} 个文件，实际 {files.Count} 个。");
                if (!files.SetEquals(plan.Keys))
                    throw new InvalidDataException("工程音频输出的文件名与预期不符。");
                Directory.CreateDirectory(directory);
                Output[] outputs = [.. plan.Where(entry => entry.Value).Select(entry => new Output(entry.Key, directory))];
                await PublishAsync(outputs, MobileAudioMark.Current);
            });
        }
        finally
        {
            // 清理异常不能掩盖渲染错误，也不能把已提交的成品报告为导出失败。
            try { scratch.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning(error, "无法清理音频渲染目录 {Path}", scratch.FullName);
            }
        }
    }

    /// <summary>按轨汇总音符，并沿用内核的转义和重名编号，将每个临时文件映射到是否应发布。</summary>
    private static Dictionary<string, bool> PlanTracks(UProject project, string renderPath)
    {
        Dictionary<int, bool> hasNotes = [];
        foreach (UVoicePart part in project.parts.OfType<UVoicePart>())
        {
            if (project.tracks[part.trackNo].Muted) continue;
            hasNotes[part.trackNo] = part.notes.Count > 0 || hasNotes.GetValueOrDefault(part.trackNo);
        }
        if (!hasNotes.ContainsValue(true)) throw new InvalidOperationException("没有可导出的歌声轨。");

        // 即使冲突方是空轨，内核写出的文件头也可能覆盖正常分轨，必须在渲染前拦截。
        Dictionary<string, bool> plan = new(StringComparer.OrdinalIgnoreCase);
        foreach ((int number, bool publish) in hasNotes)
        {
            string path = PathManager.Inst.GetExportPath(renderPath, project.tracks[number]);
            if (!plan.TryAdd(path, publish))
                throw new IOException("分轨文件名冲突，无法安全覆盖。请先重命名轨道。");
        }
        return plan;
    }

    /// <summary>只观察内核的导出错误和没有路径的渲染错误，不截获或修改原有错误通知。</summary>
    private sealed class RenderWatch(string directory) : ICmdSubscriber
    {
        internal Exception? Failure { get; private set; }

        public void OnNext(UCommand cmd, bool isUndo)
        {
            if (cmd is ErrorMessageNotification { e: MessageCustomizableException error } &&
                (error.TranslatableMessage.Contains(directory, StringComparison.Ordinal) ||
                 error.TranslatableMessage == "<translate:errors.failed.render>"))
                Failure = error.SubstanceException;
        }
    }

    /// <summary>只保留本次成品、暂存路径和替换时产生的原件，不改动其他同名开头的文件。</summary>
    private sealed class Output(string source, string directory)
    {
        internal readonly string Source = source;
        internal readonly string Destination = Path.Combine(directory, Path.GetFileName(source));
        internal readonly string Staging = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        internal string? Original;
    }

    /// <summary>内核已输出 PCM16。仅在有标记时分块读入并再次量化一次，否则原样搬运。</summary>
    private static void Stage(Output output, AudioMark? mark)
    {
        using (FileStream stream = File.OpenRead(output.Source))
        using (WaveFileReader reader = new(stream))
        {
            WaveFormat format = reader.WaveFormat;
            // 此时流位于 PCM 起点；无标记时不读取采样，也要核实文件确实包含声明的数据长度。
            if (format.Encoding != WaveFormatEncoding.Pcm || format.BitsPerSample != 16 || format.SampleRate <= 0 ||
                format.Channels is not (1 or 2) || format.BlockAlign != format.Channels * sizeof(short) ||
                reader.Length <= 0 || reader.Length % format.BlockAlign != 0 || reader.Length > stream.Length - stream.Position)
                throw new InvalidDataException($"导出音频无效：{Path.GetFileName(output.Source)}");
            if (mark != null)
            {
                WaveFileWriter.CreateWaveFile16(output.Staging, mark.Wrap(reader.ToSampleProvider()));
                if (reader.Position != reader.Length) throw new EndOfStreamException("未能完整读取导出音频。");
            }
        }
        if (mark == null) File.Move(output.Source, output.Staging);
        else File.Delete(output.Source);
    }

    /// <summary>全部分轨暂存成功后再提交。若后续文件或存储同步失败，反向恢复已替换的原件。</summary>
    private static async Task PublishAsync(Output[] outputs, AudioMark? mark)
    {
        int published = 0;
        bool committed = false;
        try
        {
            foreach (Output output in outputs)
            {
                if (File.Exists(output.Destination)) output.Original = output.Staging + ".old";
                Stage(output, mark);
            }
            foreach (Output output in outputs)
            {
                if (output.Original != null) File.Replace(output.Staging, output.Destination, output.Original);
                else File.Move(output.Staging, output.Destination);
                published++;
            }
            await ServiceHub.FlushFileSystemAsync();
            committed = true;
        }
        catch (Exception error)
        {
            // 替换操作本身也可能在原件移走后失败；此时连当前文件一起恢复。
            if (published < outputs.Length && File.Exists(outputs[published].Original)) published++;
            List<Exception> failures = [error];
            for (int i = published - 1; i >= 0; i--)
            {
                Output output = outputs[i];
                try
                {
                    if (output.Original != null)
                    {
                        File.Move(output.Original, output.Destination, overwrite: true);
                        Clean(output.Original);
                    }
                    else File.Delete(output.Destination);
                }
                catch (Exception restoreError)
                {
                    // 极端情况下保留无法恢复的原件，并向用户报告位置，不在清理阶段删除它。
                    failures.Add(new IOException($"无法恢复 {output.Destination}，原件：{output.Original}", restoreError));
                }
            }
            if (failures.Count > 1) throw new AggregateException(failures);
            throw;
        }
        finally
        {
            foreach (Output output in outputs)
            {
                Clean(output.Staging);
                if (committed && output.Original != null) Clean(output.Original);
            }
        }
    }

    private static void Clean(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning(error, "无法清理导出暂存文件 {Path}", path);
        }
    }
}
