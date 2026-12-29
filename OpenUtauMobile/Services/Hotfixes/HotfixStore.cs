using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>只保留当前决策和失去公网证明时的保守决策，不缓存地址或地区。</summary>
internal sealed record HotfixSnapshot(HotfixCatalog Catalog, HotfixPlan Plan, HotfixPlan LocalPlan, bool Regional, bool Incomplete);

/// <summary>沙箱内保存随机种子、偏好、修订下限和原始签名文件。所有同步由前台服务串行调用。</summary>
internal sealed class HotfixStore(string folder, HotfixSource source)
{
    private readonly string manifest = Path.Combine(folder, "manifest.json");
    private readonly string floor = Path.Combine(folder, "revision");
    private readonly string preferences = Path.Combine(folder, "settings.json");
    private readonly string sponsorThanks = Path.Combine(folder, "sponsor-thanks.shown");

    /// <summary>展示记录独立于补丁缓存、清单修订和热更新开关。</summary>
    internal bool SponsorThanksShown => File.Exists(sponsorThanks);

    /// <summary>仅在致谢弹窗显示后原子写入本机标志。</summary>
    internal void MarkSponsorThanksShown() => Replace(sponsorThanks, [1]);

    internal byte[] LoadSeed()
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "device.seed");
        if (!File.Exists(path)) Replace(path, RandomNumberGenerator.GetBytes(32));
        return Read(path, 32);
    }

    internal HotfixSettings LoadSettings()
    {
        if (!File.Exists(preferences)) return HotfixSettings.Default;
        try { return JsonSerializer.Deserialize(Read(preferences, 512), HotfixCatalog.Json.HotfixSettings) ?? throw new JsonException(); }
        catch (Exception error) when (HotfixSource.Recoverable(error))
        {
            // 配置损坏不能默认重开用户已关闭的联网功能。
            return new(false, true, false);
        }
    }

    internal void SaveSettings(HotfixSettings value) =>
        Replace(preferences, JsonSerializer.SerializeToUtf8Bytes(value, HotfixCatalog.Json.HotfixSettings));

    private static byte[] Read(string path, int limit)
    {
        using FileStream input = File.OpenRead(path);
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException("缓存文件长度无效。");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static void Replace(string path, byte[] bytes)
    {
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>独立的修订下限可在清单损坏、过期或更新写入中断后继续防回放。</summary>
    private (long Revision, string Digest) ReadFloor()
    {
        if (!File.Exists(floor)) return (0, string.Empty);
        string[] parts = Encoding.ASCII.GetString(Read(floor, 96)).Split(':');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long revision) ||
            revision < 1 || !HotfixCatalog.IsHash(parts[1])) throw new InvalidDataException("修订记录无效。");
        return (revision, parts[1]);
    }

    private static bool Acceptable(SignedCatalog signed, (long Revision, string Digest) minimum) =>
        signed.Catalog.Revision > minimum.Revision || (signed.Catalog.Revision == minimum.Revision && signed.Digest == minimum.Digest);

    private string BundlePath(HotfixEntry entry) => Path.Combine(folder, entry.Bundle.Sha256 + ".nuhtfx");

    private ConcurrentDictionary<string, HotfixAction> LoadActions(HotfixCatalog catalog)
    {
        ConcurrentDictionary<string, HotfixAction> result = new();
        foreach (HotfixEntry entry in catalog.Patches)
        {
            string path = BundlePath(entry);
            if (!File.Exists(path)) continue;
            try { result[entry.Id] = HotfixCatalog.ReadAction(entry, Read(path, entry.Bundle.Size)); }
            catch (Exception error) when (HotfixSource.Recoverable(error)) { /* 损坏或过时的文件不参与依赖解析。 */ }
        }
        return result;
    }

    /// <summary>先持久化撤回，再请求新文件。超时、取消或单包失败都不会恢复旧名单。</summary>
    internal async Task<HotfixSnapshot> SyncAsync(HotfixDevice device, HotfixSettings settings, bool refreshIndex,
        Action<HotfixSnapshot?> publish, Action<int, int> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!settings.Enabled) throw new InvalidOperationException("热更新已关闭。");
        Directory.CreateDirectory(folder);
        (long Revision, string Digest) minimum = ReadFloor();
        SignedCatalog? signed = null;
        if (File.Exists(manifest))
        {
            try
            {
                SignedCatalog cached = source.Verify(Read(manifest, HotfixCatalog.MaxBytes));
                if (Acceptable(cached, minimum))
                {
                    signed = cached;
                    minimum = (cached.Catalog.Revision, cached.Digest);
                }
            }
            catch (Exception error) when (HotfixSource.Recoverable(error)) { /* 使用单独的修订下限重新取回签名正文。 */ }
        }
        ConcurrentDictionary<string, HotfixAction> files = signed == null ? new() : LoadActions(signed.Catalog);
        HotfixSnapshot Select(HotfixCatalog catalog, HotfixExit? exit = null, bool incomplete = false)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            HotfixPlan local = HotfixPlan.Select(catalog, device, settings, now, null, files);
            HotfixPlan actual = exit == null ? local : HotfixPlan.Select(catalog, device, settings, now, exit, files);
            bool regional = HotfixPlan.Select(catalog, device, settings, now, null, null, previewRegion: true)
                .Entries.Any(entry => entry.Rollout?.Regional == true);
            return new(catalog, actual, local, regional, incomplete);
        }
        publish(signed == null ? null : Select(signed.Catalog));
        if (refreshIndex || signed == null || !signed.Catalog.IsCurrent(DateTimeOffset.UtcNow))
        {
            SignedCatalog next = await source.LatestAsync(token).ConfigureAwait(false);
            if (!Acceptable(next, minimum) || !next.Catalog.IsCurrent(DateTimeOffset.UtcNow))
                throw new InvalidDataException("清单已过期、回退或重用修订号。");
            if (signed?.Digest != next.Digest)
            {
                token.ThrowIfCancellationRequested();
                publish(null);
                string marker = FormattableString.Invariant($"{next.Catalog.Revision}:{next.Digest}");
                Replace(floor, Encoding.ASCII.GetBytes(marker));
                Replace(manifest, next.Envelope);
                files = LoadActions(next.Catalog);
                publish(Select(next.Catalog));
                foreach (string file in Directory.EnumerateFiles(folder, "*.nuhtfx"))
                {
                    if (HotfixCatalog.IsHash(Path.GetFileNameWithoutExtension(file)) &&
                        !next.Catalog.Patches.Any(entry => BundlePath(entry) == file)) File.Delete(file);
                }
            }
            signed = next;
        }

        HotfixCatalog catalog = signed.Catalog;
        HotfixPlan candidates = HotfixPlan.Select(catalog, device, settings, DateTimeOffset.UtcNow, null, null, previewRegion: true);
        HotfixRollout[] rules = [.. candidates.Entries.Select(entry => entry.Rollout).OfType<HotfixRollout>().Where(rule => rule.Regional)];
        bool country = rules.Any(rule => rule.Countries != null);
        bool region = rules.Any(rule => rule.Regions != null);
        HotfixExit? exit = rules.Length == 0 ? null : await source.LocateAsync(country, region, token).ConfigureAwait(false);
        bool unknown = rules.Length > 0 && (exit == null || (country && exit.Country == null) || (region && exit.Region == null));
        HotfixPlan allowed = HotfixPlan.Select(catalog, device, settings, DateTimeOffset.UtcNow, exit, null);
        HotfixEntry[] missing = [.. allowed.Entries.Where(entry => !files.ContainsKey(entry.Id))];
        int done = 0;
        if (missing.Length >= 3) progress(0, missing.Length);
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (entry, cancel) =>
            {
                try
                {
                    (byte[] bytes, HotfixAction action) = await source.BundleAsync(entry, signed.Source, cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    Replace(BundlePath(entry), bytes);
                    files[entry.Id] = action;
                }
                catch (Exception error) when (HotfixSource.Recoverable(error)) { cancel.ThrowIfCancellationRequested(); }
                if (missing.Length >= 3) progress(Interlocked.Increment(ref done), missing.Length);
            }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Select(catalog, exit, unknown || missing.Any(entry => !files.ContainsKey(entry.Id)));
    }
}
