using System.Reflection.Metadata;

namespace OpenUtauMobile.Plugin.Abstractions;

/// <summary>安装和启动共用的只读检查，不为读取入口声明而执行插件代码。</summary>
public static class SingerPluginMetadata
{
    /// <summary>普通托管插件没有此声明；声明损坏或重复时不能退回普通插件加载。</summary>
    public static int? ReadContractVersion(MetadataReader reader)
    {
        int? version = null;
        foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            MemberReference constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            TypeReference type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (!reader.StringComparer.Equals(type.Name, nameof(SingerPluginAttribute)) ||
                !reader.StringComparer.Equals(type.Namespace, typeof(SingerPluginAttribute).Namespace!)) continue;

            BlobReader value = reader.GetBlobReader(attribute.Value);
            if (version.HasValue || type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
                !reader.StringComparer.Equals(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name,
                    typeof(SingerPluginAttribute).Assembly.GetName().Name!) ||
                value.ReadUInt16() != 1 || string.IsNullOrWhiteSpace(value.ReadSerializedString()))
                throw new BadImageFormatException("歌手插件的入口声明无效。");
            version = value.ReadInt32();
        }
        return version;
    }
}
