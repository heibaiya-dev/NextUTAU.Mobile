using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>仅本地偏好兼容旧版的 enabled 字段；修复始终启用，内测默认不加入。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record HotfixSettings(bool Features, bool Beta)
{
    internal static readonly HotfixSettings Default = new(true, false);
}

/// <summary>可在关于页解释的内测门槛。</summary>
internal sealed record BetaRequirement(HotfixEntry Entry, bool NeedsVersion, string[] Missing);

/// <summary>将已验证的文件与当前资格求交；预览只用于规划请求，永远不能打开功能。</summary>
internal sealed record HotfixPlan(HotfixEntry[] Entries, BetaRequirement[] Blocked, bool RecentSearch, bool HttpsLinks,
    bool SponsorThanks, HotfixLayout? Layout = null, AndroidOffer? Update = null, string? DeniedReason = null)
{
    internal static readonly HotfixPlan Empty = new([], [], false, false, false);

    internal static HotfixPlan Select(HotfixCatalog catalog, HotfixDevice device, HotfixSettings settings,
        DateTimeOffset now, HotfixExit? exit, IReadOnlyDictionary<string, HotfixAction>? actions, bool previewRegion = false)
    {
        if (!catalog.IsCurrent(now) || catalog.Devices?.Includes(device) == false) return Empty;
        bool NeedsVersion(HotfixEntry entry) => entry.MinVersion != null && HotfixVersion.Compare(device.Version, entry.MinVersion) < 0;
        // 仅保留的使用限制组额外识别画面目标，且必须是非空白名单、无黑名单。
        bool MatchesDevice(HotfixEntry entry) => entry.Rollout?.Group == HotfixCatalog.AccessGroup
            ? device.System == "android" && entry.Devices is { Allow.Length: > 0, Deny: null } targets &&
              (targets.Includes(device) || device.ScreenTarget is { } screen && targets.Allow.Contains(screen))
            : entry.Devices?.Includes(device) != false;
        List<HotfixEntry> pending = [.. catalog.Patches.Where(entry =>
            (entry.Rid == "any" || entry.Rid == device.Rid) && (entry.From == "any" || entry.From == device.Version) &&
            (entry.Kind == "fix" || (entry.Kind == "feature" && settings.Features) || (entry.Kind == "beta" && settings.Beta)) &&
            MatchesDevice(entry) && entry.Rollout?.Matches(device, entry.Id, exit, previewRegion) != false)];
        Dictionary<string, HotfixEntry> active = [];
        AndroidOffer? update = null;
        // 完整安装包未安装时不能满足前置依赖；预览只有索引，仅用于计算请求范围。
        while (pending.RemoveAll(entry =>
        {
            if (NeedsVersion(entry) || entry.Requires?.All(active.ContainsKey) == false) return false;
            if (actions == null) active.Add(entry.Id, entry);
            else if (actions.TryGetValue(entry.Id, out HotfixAction? body))
            {
                if (body.AndroidPackage is not { } apk) active.Add(entry.Id, entry);
                else if (!previewRegion && device.System == "android" && apk.VersionCode > (update?.Package.VersionCode ?? 0))
                    update = new(entry.Id, entry.Title, apk);
            }
            return true;
        }) > 0) { }
        BetaRequirement[] blocked = [.. pending.Where(entry => entry.Kind == "beta").Select(entry =>
            new BetaRequirement(entry, NeedsVersion(entry), [.. (entry.Requires ?? []).Where(id => !active.ContainsKey(id))]))];
        if (actions == null || previewRegion) return new([.. active.Values], blocked, false, false, false);
        bool Has(string action) => active.Keys.Any(id => actions[id].Action == action);
        // 以签名清单的顺序为准，依赖遍历顺序不影响灰度覆盖。
        HotfixLayout? layout = catalog.Patches.Where(entry => active.ContainsKey(entry.Id))
            .Select(entry => actions[entry.Id].Layout).LastOrDefault(value => value != null);
        string? reason = catalog.Patches.Where(entry => active.ContainsKey(entry.Id))
            .Select(entry => actions[entry.Id].Reason).LastOrDefault(value => value != null);
        return new([.. active.Values], blocked, Has("recent-search"), Has("mobile-https-links"),
            Has("sponsor-thanks"), layout, update, reason);
    }
}
