using System.IO;
using System.Threading;
using OpenUtau.Core.Ustx;

namespace OpenUtauMobile.Services.Projects;

/// <summary>在移动端重连音频源，保留工程中每个片段各自的编辑信息。</summary>
internal static class ProjectAudio
{
    /// <summary>在工程交给编辑器或导入预览前，按原相对路径、工程同目录的顺序找回缺失音频。</summary>
    public static void RelinkMissing(UProject project, string projectPath, CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(projectPath)) return;
        string directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        for (int i = 0; i < project.parts.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (project.parts[i] is not UWavePart source || File.Exists(source.FilePath)) continue;

            // Android 和 iOS 不把反斜杠视作分隔符。找不到文件时也只显示文件名，保留原引用。
            string reference = string.IsNullOrEmpty(source.relativePath) ? source.FilePath : source.relativePath;
            if (string.IsNullOrEmpty(reference)) continue;
            string portable = reference.Replace('\\', '/');
            string fileName = Path.GetFileName(portable);
            if (string.IsNullOrEmpty(fileName) || fileName is "." or "..") continue;
            source.name = fileName;

            string candidate = Path.Combine(directory, fileName);
            if (reference != portable && !Path.IsPathRooted(portable) && !portable.Contains(':'))
            {
                string relative = Path.GetFullPath(portable, directory);
                if (File.Exists(relative)) candidate = relative;
            }
            if (!File.Exists(candidate)) continue;

            // 加载失败的片段会保留 Missing 状态，必须用新实例重新读取音频头和波形。
            UWavePart replacement = CreateReplacement(source, candidate);
            replacement.relativePath = Path.GetRelativePath(directory, candidate);
            replacement.Load(project);
            if (replacement.Duration > 0) project.parts[i] = replacement;
        }
    }

    /// <summary>导入时 Core 会按目标工程重新加载片段，固定来源路径，不复用已加载过波形的实例。</summary>
    public static UWavePart PrepareForImport(UWavePart source, bool missing)
    {
        string path = missing ? source.FilePath.Replace('\\', '/') : source.FilePath;
        UWavePart part = CreateReplacement(source, path);
        // 导入时暂用绝对路径，保存时再相对目标工程计算。缺失片段仍需原时长来定位裁切范围。
        part.relativePath = path;
        part.fileDurationMs = source.fileDurationMs;
        return part;
    }

    /// <summary>只替换音源；时长、采样和波形由新文件生成，裁切和淡入淡出沿用原工程的刻度。</summary>
    public static UWavePart CreateReplacement(UWavePart source, string filePath)
    {
        UWavePart replacement = new()
        {
            FilePath = filePath,
            trackNo = source.trackNo,
            position = source.position,
            comment = source.comment,
            skip = source.skip,
            trim = source.trim,
            fadein = source.fadein,
            fadeout = source.fadeout
        };
        if (!string.IsNullOrEmpty(source.name) && source.name != Path.GetFileName(source.FilePath?.Replace('\\', '/')))
            replacement.name = source.name;
        return replacement;
    }
}
