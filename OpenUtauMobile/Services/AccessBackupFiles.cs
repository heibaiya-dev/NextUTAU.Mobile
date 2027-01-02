using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services.Projects;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace OpenUtauMobile.Services;

/// <summary>一次导出的文件清单。只记录来源和归档相对路径，不在内存中保存文件内容。</summary>
internal sealed class AccessBackupFiles(bool external, CancellationToken token)
{
    private enum Scope { Workspace, Projects, Singer, SearchSingers }

    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly PathManager _paths = PathManager.Inst;
    private readonly HashSet<string> _excluded = new(Paths);
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _ustx = [];
    private readonly Dictionary<string, string> _externalFolders = new(Paths);
    internal Dictionary<string, string> Entries { get; } = new(Paths);

    /// <summary>工作区允许直接保存或自建子目录；附加歌姬路径和最近工程可能位于共享存储中。</summary>
    internal void Collect(string[] projects, string additional, string[] singers, UProject? snapshot)
    {
        _excluded.UnionWith([_paths.CachePath, _paths.LogsPath, _paths.PluginsPath, _paths.DependencyPath,
            _paths.ResamplersPath, _paths.WavtoolsPath, _paths.DictionariesPath, _paths.ThemesPath]);
        string[] privateFolders = ["Agents", "Cache", "PluginData", "PluginInfoCache", "WindowsPrograms",
            "NextUTAU-Boxedwine-A", "NextUTAU-Boxedwine-B", "NEXTUTAU/Hotfixes"];
        foreach (string name in privateFolders) _excluded.Add(Path.GetFullPath(name, _paths.DataPath));

        Scan(_paths.RootPath, "Workspace", Scope.Workspace);
        if (!Within(_paths.DataPath, _paths.RootPath)) Scan(_paths.DataPath, "Data", Scope.Workspace);
        if (!string.IsNullOrWhiteSpace(additional) && Path.IsPathFullyQualified(additional))
            ScanAdditional(Path.TrimEndingDirectorySeparator(Path.GetFullPath(additional)), singers);
        foreach (string source in projects)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) || !IsProject(source)) continue;
            string file = Path.GetFullPath(source);
            if (LocalName(file) != null || Entries.ContainsKey(file)) continue;
            string folder = Path.GetDirectoryName(file)!;
            if (!_externalFolders.TryGetValue(folder, out string? target))
                _externalFolders.Add(folder, target = $"External/{_externalFolders.Count + 1:D2}");
            IncludeProject(file, target);
            // 旧版自动保存和崩溃备份与原工程并列，不扫描整个外部目录。
            string stem = Path.GetFileNameWithoutExtension(file);
            IncludeProject(Path.Combine(folder, stem + "-autosave.ustx"), target);
            IncludeProject(Path.Combine(folder, stem + "-backup.ustx"), target);
        }
        foreach (string file in _ustx) CollectAudio(file);
        if (snapshot == null) return;

        ProjectSaveSnapshot.Prepare(snapshot, Path.Combine(_paths.RootPath, AccessBackup.SnapshotName));
        foreach (UWavePart wave in snapshot.parts.OfType<UWavePart>())
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(wave.FilePath)) continue;
            string file = Path.GetFullPath(wave.FilePath);
            if (IsAudio(file) && IsFile(file)) Add(file, LocalName(file) ?? "Audio/" + Path.GetFileName(file));
            // 快照放在 ZIP 根目录，直接指向最终去重后的条目，不改动活动工程中的波形引用。
            if (Entries.TryGetValue(file, out string? name)) wave.relativePath = name;
        }
    }

    /// <summary>外部路径也可能是公共目录，只选已发现的歌姬、可识别的音源目录和单文件歌姬。</summary>
    private void ScanAdditional(string root, string[] singers)
    {
        if (Inspect(root) is not { } attributes || !attributes.HasFlag(FileAttributes.Directory)) return;
        HashSet<string> known = new(Paths);
        foreach (string location in singers)
        {
            if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location)) continue;
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            if (Within(path, root)) known.Add(path);
        }
        // 不对设备根目录或应用数据的上级目录执行全盘搜索。
        if (Within(_paths.RootPath, root) || Path.GetPathRoot(root) == root ||
            root is "/sdcard" or "/storage" or "/storage/emulated" || Path.GetDirectoryName(root) == "/storage/emulated")
        {
            foreach (string path in known)
            {
                token.ThrowIfCancellationRequested();
                if (Paths.Equals(root, path) || Inspect(path) is not { } item) continue;
                string name = "AdditionalSingers/" + Path.GetRelativePath(root, path);
                if (item.HasFlag(FileAttributes.Directory)) Scan(path, name, Scope.Singer);
                else Add(path, name);
            }
            return;
        }
        Scan(root, "AdditionalSingers", Scope.SearchSingers, known);
    }

    /// <summary>按目录逐层决定范围，不跟随链接，不忽略选中目录的读盘错误。</summary>
    private void Scan(string root, string prefix, Scope initial, HashSet<string>? singers = null)
    {
        if (Inspect(root) == null) return;
        Stack<(DirectoryInfo Directory, Scope Scope)> pending = new();
        pending.Push((new DirectoryInfo(root), initial));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            (DirectoryInfo directory, Scope scope) = pending.Pop();
            string path = directory.FullName;
            if (scope == Scope.Workspace)
            {
                if (Paths.Equals(path, _paths.SingersPath) || Paths.Equals(path, _paths.SingersPathOld)) scope = Scope.Singer;
                else if (Paths.Equals(path, _paths.BackupsPath) || Paths.Equals(path, _paths.TemplatesPath) ||
                         Paths.Equals(path, Path.Combine(_paths.RootPath, "Projects")) ||
                         Paths.Equals(path, Path.Combine(_paths.DataPath, "Separated Audio"))) scope = Scope.Projects;
            }
            else if (scope == Scope.SearchSingers && (singers!.Contains(path) ||
                     File.Exists(Path.Combine(path, "character.txt")) || File.Exists(Path.Combine(path, "character.yaml")) ||
                     File.Exists(Path.Combine(path, "oto.ini")) || File.Exists(Path.Combine(path, "dsconfig.yaml")) ||
                     File.Exists(Path.Combine(path, "enuconfig.yaml")))) scope = Scope.Singer;

            foreach (FileSystemInfo item in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || _excluded.Contains(item.FullName) ||
                    item.Name.StartsWith(".opum-", StringComparison.Ordinal) || item.Name.StartsWith(".aurora-", StringComparison.Ordinal)) continue;
                if (item is DirectoryInfo child)
                {
                    pending.Push((child, scope));
                    continue;
                }
                if (scope == Scope.Workspace && !IsProject(item.Name)) continue;
                if (scope == Scope.SearchSingers && !singers!.Contains(item.FullName) &&
                    !item.Name.EndsWith(".vogeon", StringComparison.OrdinalIgnoreCase)) continue;
                if (item.Name.ToLowerInvariant() is "prefs.json" or "notepresets.json" or "log.txt" ||
                    item.Extension.ToLowerInvariant() is ".log" or ".tmp" ||
                    item.Name.StartsWith("NextUTAU-Backup-", StringComparison.OrdinalIgnoreCase) &&
                    item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                Add(item.FullName, prefix + "/" + Path.GetRelativePath(root, item.FullName));
                if (scope is Scope.Workspace or Scope.Projects && item.Extension.Equals(".ustx", StringComparison.OrdinalIgnoreCase))
                    _ustx.Add(item.FullName);
            }
        }
    }

    private void IncludeProject(string path, string folder)
    {
        if (Entries.ContainsKey(path) || !IsFile(path)) return;
        Add(path, folder + "/" + Path.GetFileName(path));
        if (path.EndsWith(".ustx", StringComparison.OrdinalIgnoreCase)) _ustx.Add(path);
    }

    /// <summary>只读取波形引用，不加载工程、音色或采样，不重写磁盘上的 USTX。</summary>
    private void CollectAudio(string project)
    {
        token.ThrowIfCancellationRequested();
        using FileStream stream = Open(project);
        using StreamReader reader = new(stream);
        Parser parser = new(reader);
        string directory = Path.GetDirectoryName(project)!;
        string target = Path.GetDirectoryName(Entries[project])!;
        int depth = 0;
        bool waves = false;
        try
        {
            while (parser.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                if (parser.Current is MappingStart or SequenceStart) depth++;
                else if (parser.Current is MappingEnd or SequenceEnd)
                {
                    if (--depth < 2 && waves) return;
                }
                else if (depth == 1 && parser.Current is Scalar { Value: "wave_parts" or "waveParts" }) waves = true;
                else if (waves && depth == 3 && parser.Current is Scalar { Value: "relative_path" or "relativePath" } &&
                         parser.MoveNext() && parser.Current is Scalar reference && IsAudio(reference.Value))
                {
                    if (reference.Value.Contains('\0')) continue;
                    string file = Path.GetFullPath(reference.Value.Replace('\\', '/'), directory);
                    // 不信任磁盘工程里的绝对路径和上级跳转：只允许同工程目录树，或同一应用工作区。
                    bool inFolder = Within(file, directory);
                    if ((!inFolder && (LocalName(project) == null || LocalName(file) == null)) || !IsFile(file))
                    {
                        // 与编辑器的丢失音频重连规则一致，最后尝试工程同目录的同名文件。
                        file = Path.Combine(directory, Path.GetFileName(file));
                        if (!IsFile(file)) continue;
                    }
                    Add(file, LocalName(file) ?? target + "/" + Path.GetRelativePath(directory, file));
                }
            }
        }
        catch (YamlException)
        {
            // 旧格式或已损坏的工程仍按原字节备份，文件打开及复制错误则必须上报。
        }
    }

    /// <summary>选择器返回后再次校验来源，链接替换、文件消失或读取失败均不能报告成功。</summary>
    internal FileStream Open(string path)
    {
        if (!IsFile(path)) throw new FileNotFoundException(null, path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private bool IsFile(string path) => Inspect(path) is { } attributes && !attributes.HasFlag(FileAttributes.Directory);

    /// <summary>忽略失效的最近记录；仅信任平台工作区上级和 Android 自身的 /sdcard 别名。</summary>
    private FileAttributes? Inspect(string path)
    {
        if (!external && LocalName(path) == null) return null;
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            {
                if (OperatingSystem.IsAndroid() && current == "/sdcard") break;
                if (_excluded.Contains(current) || (current == path ? attributes : File.GetAttributes(current))
                    .HasFlag(FileAttributes.ReparsePoint)) return null;
                if (Paths.Equals(current, _paths.RootPath) || Paths.Equals(current, _paths.DataPath)) break;
            }
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private string? LocalName(string file) => Within(file, _paths.RootPath) ? "Workspace/" + Path.GetRelativePath(_paths.RootPath, file)
        : Within(file, _paths.DataPath) ? "Data/" + Path.GetRelativePath(_paths.DataPath, file) : null;

    private static bool Within(string file, string root)
    {
        string relative = Path.GetRelativePath(root, file);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static bool IsProject(string file) => Path.GetExtension(file).ToLowerInvariant() is
        ".ustx" or ".ust" or ".vsqx" or ".mid" or ".midi" or ".ufdata" or ".musicxml" or ".svp";

    private static bool IsAudio(string file) => Path.GetExtension(file).ToLowerInvariant() is
        ".wav" or ".flac" or ".mp3" or ".aac" or ".m4a" or ".ogg" or ".aiff" or ".aif" or ".aifc" or ".opus";

    /// <summary>同一源文件只入包一次；为大小写不敏感的解压目标保留所有重名文件。</summary>
    private void Add(string path, string relative)
    {
        if (Entries.ContainsKey(path)) return;
        string name = relative.Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '_').Replace(':', '_');
        if (name.Split('/').Any(segment => segment is "" or "." or "..")) throw new InvalidDataException();
        string extension = Path.GetExtension(name);
        string unique = name;
        for (int index = 2; !_names.Add(unique); index++) unique = $"{name[..^extension.Length]} ({index}){extension}";
        Entries.Add(path, unique);
    }
}