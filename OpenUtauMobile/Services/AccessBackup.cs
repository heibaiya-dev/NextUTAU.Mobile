using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.ViewModels;

namespace OpenUtauMobile.Services;

/// <summary>从禁用页导出本机工程和歌姬；不调用保存事务，不改变原文件、保存点或恢复记录。</summary>
internal static class AccessBackup
{
    internal const string SnapshotName = "Unsaved.ustx";
    private const int BufferSize = 128 * 1024;

    /// <summary>在界面线程调用。取消返回空值，无内容返回零；仅在 ZIP 及目标流均已关闭后返回文件数。</summary>
    internal static async Task<int?> ExportAsync(TopLevel owner, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        try
        {
            token.ThrowIfCancellationRequested();
            MainViewModel? main = App.ActivityMainView?.DataContext as MainViewModel ?? owner.DataContext as MainViewModel;
            UProject? snapshot = null;
            string current = string.Empty;
            if (main?.ActiveEditor is { } editor)
            {
                DocManager doc = DocManager.Inst;
                if (editor.IsLoadingProject || doc.HasOpenUndoGroup) throw new InvalidOperationException();
                current = doc.Project.FilePath;
                // 刚从外部临时副本或模板导入时未必有撤销记录，原临时文件却可能已被删除。
                if (!doc.Project.Saved || !doc.ChangesSaved) snapshot = ProjectSaveSnapshot.Capture(doc.Project, template: false);
            }
            string[] projects = [current, Preferences.Default.RecoveryPath, .. Preferences.Default.RecentFiles];
            string additional = PathManager.Inst.AdditionalSingersPath;
            string[] singers = string.IsNullOrWhiteSpace(additional) ? [] :
                [.. SingerManager.Inst.Singers.Values.Select(singer => singer.Location)];
            bool external = !OperatingSystem.IsAndroid() || ServiceHub.ExternalStorageService?.HasAccess == true;
            AccessBackupFiles files = new(external, token);
            // 系统选择器可能在工作区或歌姬目录中新建文档。先固定清单，避免将输出本身打入 ZIP。
            await Task.Run(() => files.Collect(projects, additional, singers, snapshot), token);
            token.ThrowIfCancellationRequested();
            if (files.Entries.Count == 0 && snapshot == null) return 0;

            IStorageProvider provider = owner.StorageProvider;
            if (!provider.CanSave) throw new IOException(L.S("Sandbox.TransferUnavailable"));
            using IStorageFile? destination = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.S("Sandbox.SaveToDevice"),
                SuggestedFileName = $"NextUTAU-Backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                DefaultExtension = "zip",
                FileTypeChoices = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"], MimeTypes = ["application/zip"] }],
                ShowOverwritePrompt = true,
            });
            if (destination == null) return null;
            token.ThrowIfCancellationRequested();
            await Task.Run(() => WriteAsync(destination, files, snapshot, token), token);
            token.ThrowIfCancellationRequested();
            return files.Entries.Count + (snapshot == null ? 0 : 1);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>直接写入系统文档流，支持不可定位的 Android 文档提供方，不需要第二份整包空间。</summary>
    private static async Task WriteAsync(IStorageFile destination, AccessBackupFiles files, UProject? snapshot,
        CancellationToken token)
    {
        // content URI 不一定能还原为本地路径。无法辨明时也不允许覆盖与源文件同名的文档。
        string name = destination.Name;
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        if (files.Entries.Keys.Any(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Backup destination conflicts with a source file.");
        token.ThrowIfCancellationRequested();
        await using Stream output = await destination.OpenWriteAsync();
        token.ThrowIfCancellationRequested();
        if (output.CanSeek)
        {
            output.SetLength(0);
            output.Position = 0;
        }
        await using (ZipArchive archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, token))
        {
            if (snapshot != null)
            {
                token.ThrowIfCancellationRequested();
                ZipArchiveEntry entry = archive.CreateEntry(SnapshotName, CompressionLevel.Fastest);
                await using Stream target = await entry.OpenAsync(token);
                await using StreamWriter writer = new(target, leaveOpen: true);
                new Yaml().Serialize(writer, snapshot);
                await writer.FlushAsync(token);
            }
            foreach ((string source, string relative) in files.Entries)
            {
                token.ThrowIfCancellationRequested();
                await using FileStream input = files.Open(source);
                long length = input.Length;
                ZipArchiveEntry entry = archive.CreateEntry(relative, CompressionLevel.Fastest);
                await using Stream target = await entry.OpenAsync(token);
                await input.CopyToAsync(target, BufferSize, token);
                if (input.Position != length || input.Length != length) throw new IOException();
            }
        }
        await output.FlushAsync(token);
    }
}