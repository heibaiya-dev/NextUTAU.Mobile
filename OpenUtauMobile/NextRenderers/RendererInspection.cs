using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Services;
using Serilog;

namespace OpenUtauMobile.NextRenderers;

/// <summary>仅解析 PE 与 ECMA-335 元数据；不会加载候选程序集、构造特性或运行插件代码。</summary>
internal static class RendererInspection
{
    internal const string WrongFormat = "请选择适用于本应用的 .NET 10 托管渲染器 DLL 或单 DLL ZIP。Windows EXE 请改用 Windows 兼容层。此入口不支持原生 DLL 或 SO。";
    private const string InvalidRenderer = "没有找到兼容的渲染器。需要公开、非抽象的 [Renderer] 类，实现 OpenUtau.Core.Render.IRenderer，并具有公共无参构造函数。";
    private static readonly AssemblyName Core = typeof(IRenderer).Assembly.GetName();

    /// <summary>校验当前进程架构、目标框架、公开入口以及与已登记或待重启插件的 ID 冲突。</summary>
    internal static string Validate(string path, CancellationToken token)
    {
        using FileStream stream = File.OpenRead(path);
        using PEReader pe = new(stream);
        CheckImage(pe);
        MetadataReader reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) throw new InvalidDataException(WrongFormat);
        CheckFramework(reader);
        Dictionary<string, USingerType> ids = ReadEntries(reader, token, validate: true);
        if (ids.Count == 0) throw new InvalidDataException(InvalidRenderer);

        HashSet<string> occupied = new(StringComparer.OrdinalIgnoreCase);
        foreach (USingerType singer in Enum.GetValues<USingerType>()) occupied.UnionWith(Renderers.GetSupportedRenderers(singer));
        foreach (PluginFileEntry file in PluginManagementService.ListFiles())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using FileStream existing = File.OpenRead(Path.Combine(PathManager.Inst.PluginsPath, file.RelativePath));
                using PEReader installed = new(existing);
                if (installed.HasMetadata) occupied.UnionWith(ReadEntries(installed.GetMetadataReader(), token, validate: false).Keys);
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException)
            {
                Log.Debug(ex, "Skipping incompatible renderer metadata: {File}", file.RelativePath);
            }
        }
        foreach (string id in ids.Keys)
        {
            // 宿主会将 WORLDLINE 前缀映射到内置引擎，不能当作新外部 ID。
            if (id.StartsWith("WORLDLINE", StringComparison.OrdinalIgnoreCase) || occupied.Contains(id))
                throw new InvalidDataException($"渲染器 ID“{id}”已被占用。请检查插件管理，卸载旧版本并重启后再试。");
        }
        return string.Join("\n", ids.Select(item => $"{item.Key} · {item.Value}"));
    }

    private static void CheckImage(PEReader pe)
    {
        PEHeaders headers = pe.PEHeaders;
        if (!pe.HasMetadata || headers.CorHeader is not { } cor || !headers.IsDll ||
            (cor.Flags & CorFlags.ILOnly) == 0 || (cor.Flags & CorFlags.NativeEntryPoint) != 0 ||
            cor.ManagedNativeHeaderDirectory.Size != 0 || cor.EntryPointTokenOrRelativeVirtualAddress != 0)
            throw new InvalidDataException(WrongFormat);
        Architecture cpu = RuntimeInformation.ProcessArchitecture;
        bool compatible = headers.CoffHeader.Machine switch
        {
            Machine.I386 => (cor.Flags & CorFlags.Requires32Bit) == 0 || cpu == Architecture.X86,
            Machine.Amd64 => cpu == Architecture.X64,
            Machine.Arm64 => cpu == Architecture.Arm64,
            Machine.ArmThumb2 => cpu == Architecture.Arm,
            _ => false,
        };
        if (!compatible) throw new InvalidDataException($"此渲染器与当前设备架构 {cpu} 不兼容，请选择 AnyCPU 或对应架构的版本。");
    }

    private static void CheckFramework(MetadataReader reader)
    {
        bool supported = false;
        foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attr = reader.GetCustomAttribute(handle);
            if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
            EntityHandle parent = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            TypeReference type = reader.GetTypeReference((TypeReferenceHandle)parent);
            string name = reader.GetString(type.Name);
            if (reader.GetString(type.Namespace) == "System.Runtime.CompilerServices" && name == "ReferenceAssemblyAttribute")
                throw new InvalidDataException("这是仅用于编译的引用程序集，请选择发布目录中的渲染器 DLL。");
            if (reader.GetString(type.Namespace) != "System.Runtime.Versioning" ||
                name is not ("TargetFrameworkAttribute" or "TargetPlatformAttribute")) continue;
            BlobReader blob = reader.GetBlobReader(attr.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException();
            string? value = blob.ReadSerializedString();
            if (name == "TargetFrameworkAttribute") supported = value == ".NETCoreApp,Version=v10.0";
            else if (value == null || !value.StartsWith(OperatingSystem.IsAndroid() ? "Android" : "Windows", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("该 DLL 专用于其他操作系统，请选择跨平台 .NET 10 版本。");
        }
        if (!supported) throw new InvalidDataException("渲染器目标框架不匹配，请选择为 .NET 10 编译的托管 DLL。");
    }

    /// <summary>解析 RendererAttribute(string, USingerType) 的固定参数，拒绝无效或重复标识。</summary>
    private static Dictionary<string, USingerType> ReadEntries(MetadataReader reader, CancellationToken token, bool validate)
    {
        Dictionary<string, USingerType> entries = new(StringComparer.OrdinalIgnoreCase);
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            token.ThrowIfCancellationRequested();
            TypeDefinition type = reader.GetTypeDefinition(handle);
            bool decorated = false;
            foreach (CustomAttributeHandle attribute in type.GetCustomAttributes())
            {
                CustomAttribute attr = reader.GetCustomAttribute(attribute);
                if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
                MemberReference constructor = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                if (CoreType(reader, constructor.Parent) != "OpenUtau.Core.Render.RendererAttribute") continue;
                BlobReader signature = reader.GetBlobReader(constructor.Signature);
                if (decorated || reader.GetString(constructor.Name) != ".ctor" ||
                    signature.ReadByte() != 0x20 || signature.ReadCompressedInteger() != 2 || signature.ReadByte() != 1 ||
                    signature.ReadByte() != 0x0E || signature.ReadByte() != 0x11 ||
                    CoreType(reader, signature.ReadTypeHandle()) != "OpenUtau.Core.Ustx.USingerType" || signature.RemainingBytes != 0)
                    throw new InvalidDataException(InvalidRenderer);
                decorated = true;
                BlobReader blob = reader.GetBlobReader(attr.Value);
                if (blob.RemainingBytes > 1024 || blob.ReadUInt16() != 1) throw new InvalidDataException(InvalidRenderer);
                string? id = blob.ReadSerializedString();
                USingerType singer = (USingerType)blob.ReadInt32();
                if (string.IsNullOrWhiteSpace(id) || id != id.Trim() || id.Length > 100 ||
                    id.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
                    blob.ReadUInt16() != 0 || blob.RemainingBytes != 0 || entries.Count >= 64 || !entries.TryAdd(id, singer))
                    throw new InvalidDataException("渲染器 ID 为空、重复或格式不合法。");
                if (!validate) continue;
                if (!Enum.IsDefined(singer)) throw new InvalidDataException($"渲染器“{id}”指定的声库类型不受支持。");
                if (!IsPublicClass(reader, type) || !HasConstructor(reader, type) || !ImplementsRenderer(reader, handle))
                    throw new InvalidDataException(InvalidRenderer);
            }
        }
        return entries;
    }

    private static bool IsPublicClass(MetadataReader reader, TypeDefinition type)
    {
        if ((type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) != 0 || type.GetGenericParameters().Count != 0)
            return false;
        for (int depth = 0; depth < 64; depth++)
        {
            TypeAttributes visibility = type.Attributes & TypeAttributes.VisibilityMask;
            if (visibility == TypeAttributes.Public) return true;
            if (visibility != TypeAttributes.NestedPublic) return false;
            type = reader.GetTypeDefinition(type.GetDeclaringType());
        }
        return false;
    }

    private static bool HasConstructor(MetadataReader reader, TypeDefinition type)
    {
        foreach (MethodDefinitionHandle handle in type.GetMethods())
        {
            MethodDefinition method = reader.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) != MethodAttributes.Public ||
                reader.GetString(method.Name) != ".ctor" || method.RelativeVirtualAddress == 0) continue;
            BlobReader signature = reader.GetBlobReader(method.Signature);
            // 实例方法、无参数、返回 void。
            if (signature.Length == 3 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0 && signature.ReadByte() == 1) return true;
        }
        return false;
    }

    /// <summary>沿插件内的基类、接口查找真实 Core 契约；显式接受直接继承宿主渲染器的实现。</summary>
    private static bool ImplementsRenderer(MetadataReader reader, TypeDefinitionHandle type)
    {
        Stack<EntityHandle> pending = new();
        HashSet<EntityHandle> visited = [];
        pending.Push(type);
        while (pending.TryPop(out EntityHandle handle))
        {
            if (handle.IsNil || !visited.Add(handle)) continue;
            if (handle.Kind == HandleKind.TypeSpecification)
            {
                BlobReader spec = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (spec.ReadByte() == 0x15 && spec.ReadByte() == 0x12) pending.Push(spec.ReadTypeHandle());
            }
            else if (handle.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition definition = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                pending.Push(definition.BaseType);
                foreach (InterfaceImplementationHandle implemented in definition.GetInterfaceImplementations())
                    pending.Push(reader.GetInterfaceImplementation(implemented).Interface);
            }
            else if (CoreType(reader, handle) is "OpenUtau.Core.Render.IRenderer" or "OpenUtau.Core.Render.SineRenderer" or
                "OpenUtau.Classic.ClassicRenderer" or "OpenUtau.Classic.WorldlineRenderer" or "OpenUtau.Core.DiffSinger.DiffSingerRenderer" or
                "OpenUtau.Core.Vogen.VogenRenderer" or "OpenUtau.Core.Enunu.EnunuRenderer" or "OpenUtau.Core.Voicevox.VoicevoxRenderer")
                return true;
        }
        return false;
    }

    private static string? CoreType(MetadataReader reader, EntityHandle handle)
    {
        if (handle.Kind != HandleKind.TypeReference || handle.IsNil) return null;
        TypeReference type = reader.GetTypeReference((TypeReferenceHandle)handle);
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) return null;
        AssemblyReference assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
        if (reader.GetString(assembly.Name) != Core.Name || assembly.Version != Core.Version || !assembly.PublicKeyOrToken.IsNil) return null;
        return reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
    }
}
