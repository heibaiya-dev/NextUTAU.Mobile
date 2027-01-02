using System.Collections.Immutable;
using System.Globalization;
using OpenUtau.Core.Ustx;

namespace OpenUtauMobile.Plugin.Abstractions
{
    /// <summary>宿主配置的歌手根目录；读写能力由宿主提供。</summary>
    public sealed record SingerRoot(string Id, string Path, bool CanWrite);

    /// <summary>发现项的状态，独立于 USinger.Found/Loaded。</summary>
    public enum SingerAvailability
    {
        Ready,
        Unsupported,
        Invalid,
        MissingResources,
        Unavailable,
    }

    /// <summary>一次发现的条目；位置及状态用于宿主内部的安装定位和卸载，不携带用户诊断。</summary>
    public sealed record SingerDiscoveryEntry(
        string Location,
        string DisplayName,
        SingerAvailability Availability,
        USinger? Singer = null);

    /// <summary>提供方返回的发现条目；扫描诊断通过日志记录，不通过发现结果发布。</summary>
    public sealed record SingerDiscoveryResult(
        ImmutableArray<SingerDiscoveryEntry> Entries);

    /// <summary>发现阶段的进度；总量未知时 Total 为空。</summary>
    public sealed record SingerDiscoveryProgress(string Message, long Completed = 0, long? Total = null);

    /// <summary>发现上下文；具体扫描深度和目录结构由提供方决定。</summary>
    public sealed record SingerDiscoveryContext(
        ImmutableArray<SingerRoot> Roots,
        CultureInfo Culture,
        PluginStorageContext Storage,
        IPluginLog Log)
    {
        /// <summary>当前插件的用户通知入口。</summary>
        public IPluginNotifications Notifications => (IPluginNotifications)Log;
    }

    /// <summary>执行时重新读取根目录权限，不能沿用扫描时已过期的删除授权。</summary>
    public sealed record SingerDeletionContext(ImmutableArray<SingerRoot> Roots, IPluginLog Log)
    {
        /// <summary>当前插件的用户通知入口。</summary>
        public IPluginNotifications Notifications => (IPluginNotifications)Log;
    }

    /// <summary>列表式契约的独立接口槽。两代 DiscoverAsync 仅返回类型不同，不能写成同一接口的重载。</summary>
    public interface ISingerListProvider
    {
        /// <summary>旧插件不实现此槽，由其原有条目式方法直接处理发现。</summary>
        ValueTask<ImmutableArray<USinger>> DiscoverAsync(SingerDiscoveryContext context,
            IProgress<SingerDiscoveryProgress> progress, CancellationToken cancellationToken) =>
            ValueTask.FromException<ImmutableArray<USinger>>(new NotSupportedException("提供方没有实现歌手发现。"));
        /// <summary>列表式提供方以实际歌手实例判断删除权限。</summary>
        bool CanDelete(USinger singer) => false;
        /// <summary>只在宿主重新确认后调用。</summary>
        ValueTask DeleteAsync(USinger singer, SingerDeletionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromException(new NotSupportedException("此提供方不支持删除歌手。"));
    }

    /// <summary>提供歌手发现和可选删除能力，不直接修改宿主歌手字典。</summary>
    public interface ISingerProvider : ISingerListProvider
    {
        /// <summary>提供方稳定 ID，使用插件自己的命名空间。</summary>
        string Id { get; }
        /// <summary>该提供方可能返回的类型 ID。</summary>
        ImmutableArray<string> SingerTypeIds { get; }
        /// <summary>保留原条目式签名；仅未实现该方法的列表式插件走默认转换。</summary>
        new async ValueTask<SingerDiscoveryResult> DiscoverAsync(SingerDiscoveryContext context,
            IProgress<SingerDiscoveryProgress> progress, CancellationToken cancellationToken)
        {
            ImmutableArray<USinger> singers = await ((ISingerListProvider)this)
                .DiscoverAsync(context, progress, cancellationToken).ConfigureAwait(false);
            if (singers.IsDefaultOrEmpty) return new([]);
            ImmutableArray<SingerDiscoveryEntry>.Builder entries = ImmutableArray.CreateBuilder<SingerDiscoveryEntry>(singers.Length);
            foreach (USinger singer in singers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (singer == null) continue;
                entries.Add(new(singer.Location, singer.Name,
                    singer.Found ? SingerAvailability.Ready : SingerAvailability.Unavailable, singer));
            }
            return new(entries.ToImmutable());
        }
        /// <summary>没有歌手实例的条目不能转交给列表式接口删除。</summary>
        bool CanDelete(SingerDiscoveryEntry entry) => entry.Singer is { } singer && CanDelete(singer);
        /// <summary>执行已由宿主确认的删除，提供方重新校验范围并决定具体文件处理。</summary>
        ValueTask DeleteAsync(SingerDiscoveryEntry entry, SingerDeletionContext context, CancellationToken cancellationToken) =>
            entry.Singer is { } singer ? DeleteAsync(singer, context, cancellationToken) :
                ValueTask.FromException(new NotSupportedException("此提供方不支持删除歌手。"));
    }
}
