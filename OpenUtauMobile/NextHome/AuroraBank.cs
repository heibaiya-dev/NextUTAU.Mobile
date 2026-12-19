using System;
using System.IO;
using Avalonia.Platform;
using OpenUtau.Core;
using Serilog;

namespace OpenUtauMobile.NextHome;

/// <summary>附带的纯合成元音库。只在初次启动时放入普通声库目录，删除后不再安装。</summary>
internal static class AuroraBank
{
    internal const string Id = "AuroraVowels";

    internal static void InstallOnce()
    {
        string marker = Path.Combine(PathManager.Inst.DataPath, ".aurora-vowels-v1");
        if (File.Exists(marker)) return;
        string destination = Path.Combine(PathManager.Inst.SingersPath, Id);
        string staging = Path.Combine(PathManager.Inst.DataPath, $".aurora-{Guid.NewGuid():N}");
        try
        {
            if (!Directory.Exists(destination))
            {
                Directory.CreateDirectory(staging);
                string[] assets = ["character.txt", "oto.ini", "README.txt", "nextutau.png", "a.wav", "i.wav", "u.wav", "e.wav", "o.wav"];
                foreach (string asset in assets)
                {
                    using Stream source = AssetLoader.Open(new Uri($"avares://OpenUtauMobile/Assets/{Id}/{asset}"));
                    using FileStream target = new(Path.Combine(staging, asset), FileMode.CreateNew, FileAccess.Write);
                    source.CopyTo(target);
                }
                Directory.CreateDirectory(PathManager.Inst.SingersPath);
                Directory.Move(staging, destination);
            }
            File.WriteAllText(marker, "1");
        }
        catch (Exception error)
        {
            // 试音库缺失时仍允许加载用户自己的歌手及工程。
            Log.Warning(error, "无法安装内置元音试唱声库");
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception cleanup) { Log.Warning(cleanup, "试音库临时文件清理失败"); }
        }
    }
}
