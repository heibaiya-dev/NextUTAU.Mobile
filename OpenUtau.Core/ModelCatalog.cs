using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Analysis;

namespace OpenUtau.Core {
    public sealed record ModelResource(string Id, string Name, string Group, long Bytes, string Sha256,
            string Url, string LocalPath, bool IsPackage = false);

    /// <summary>Only this allowlist can be fetched automatically. No URLs are taken from a project or singer.</summary>
    public static class ModelCatalog {
        public const string Separation = "uvr-mdx";
        public const string Polish = "Plugins/DIFF_PL_phonemiser.dll";
        public const string Mel = "Classic/Data/mel.onnx";
        public const string Rhythmizer = "rhythmizer_zh_opencpop_strict";
        internal const string MdxFile = "UVR-MDX-NET-Inst_HQ_3.onnx";
        private const string Revision = "b517cb4d96e4a6ef43582257a86c9749b9f8968f";
        private const string Source = "https://raw.githubusercontent.com/heibaiya-dev/NEXTUTAU/" + Revision + "/";
        private const string Notes = "扒谱与音高识别";
        private const string Render = "声库渲染与节奏";
        private const string Lyrics = "多语言发音";

        static ModelResource Asset(string id, string name, string group, long bytes, string sha256) =>
            new(id, name, group, bytes, sha256, Source + (id == Polish ? "OpenUtau/" : "OpenUtau.Core/") + id,
                "model-assets/" + id);

        static ModelResource G2p(string code, string name, long bytes, string sha256) =>
            Asset($"G2p/Data/g2p-{code}.zip", name, Lyrics, bytes, sha256);

        static ModelResource Package(string id, string name, string group, long bytes, string sha256, string release) =>
            new(id, name, group, bytes, sha256, "https://github.com/" + release, id, true);

        // Pinned OpenUtau SVS Index packages, plus the two legacy OpenUtau releases which
        // predate the registry. A fresh installation also works if the index is unreachable.
        public static IReadOnlyList<ModelResource> All { get; } = [
            new(Separation, "UVR-MDX · 人声与伴奏", "音频分离", 66759214,
                "317554b07fe1ea5279a77f2b1520a41ea4b93432560c4ffd08792c30fddf9adc",
                "https://github.com/TRvlvr/model_repo/releases/download/all_public_uvr_models/" + MdxFile, $"uvr-mdx/{MdxFile}"),
            Package("rmvpe", "RMVPE · 音高提取", Notes, 334213506,
                "186194e1fdfbf7c19366b90d79642caef0f785f12f56b2ec54994a364c494682",
                "yqzhishen/RMVPE/releases/download/230917/rmvpe.oudep"),
            Package("game", "GAME · 音符识别", Notes, 179775029,
                "d7bda232352ee5cf275e54e58950401357902a99a8fb54e4dbb9b26ee63752e3",
                "openvpi/GAME/releases/download/oudep/GAME-1.0.3-medium.oudep"),
            Package("some", "SOME · 另一种扒谱算法", "备用扒谱算法", 435782034,
                "b98a350b60740e3a153b15e137ed025832956d918c44853048bec93af657f478",
                "xunmengshe/OpenUtau/releases/download/0.0.0.0/some-0.0.1.oudep"),
            Asset("Analysis/Crepe/tiny.onnx", "CREPE · 采样音高分析", Notes, 1955909,
                "3eb8c63ea074542ac09d47eec366b4f5817441fbaa563107a764cc3b0be8a9d7"),
            Package(Hnsep.PackageId, "HN-SEP · 谐波分离", Render, 54934878,
                "8f8c1046d0cacd40363e6f71d48bc1663e06a01d4625af0569055648d771ff92",
                "stakira/vocal-remover/releases/download/hnsep_240512-oudep/hnsep_240512.oudep"),
            Package(HifiVocoder.PackageId, "PC-NSF-HiFiGAN · 声码器", Render, 52760610,
                "ba7d43142d41f6900c8264b5662ca7125a50feb8760bb8b9615c61a8f5e6902e",
                "openvpi/vocoders/releases/download/pc-nsf-hifigan-44.1k-hop512-128bin-2025.02/pc_nsf_hifigan_44.1k_hop512_128bin_2025.02.oudep"),
            Package(Rhythmizer, "Rhythmizer · 中文节奏", Render, 51644761,
                "483a4a0e3b049844987434a4bc93b8071cc944b7bf37fa7b4bf9e6128353b58a",
                "xunmengshe/OpenUtau/releases/download/0.0.0.0/rhythmizer_zh_opencpop_strict.oudep"),
            Asset(Mel, "WORLDLINE · 梅尔频谱", Render, 85404, "1493ffc868c6fb8b66104e2c6a2902cbf1a8c02bb09215db014f02e9d0e82f94"),
            Asset("Vogen/Data/f0.man.onnx", "Vogen 普通话音高", "Vogen", 27075, "bfb1d74a03b0d6a011321dd9892fc20e464616052c463eac68e3f5e198cbd710"),
            Asset("Vogen/Data/f0.yue.onnx", "Vogen 粤语音高", "Vogen", 27055, "c6ecf7688e0418f8b2bbd5d300df76ed3087f6edc2e746434fe558de9179d4ef"),
            Asset("Vogen/Data/g2p.man.onnx", "Vogen 普通话发音", "Vogen", 11010, "e8e811c841da71ee9ff276603055a899bf8a1cfd05ac094f653824216e4293ff"),
            Asset("Vogen/Data/g2p.yue.onnx", "Vogen 粤语发音", "Vogen", 10799, "a6ebcb79e373fd3c325c9405e22f5e039ed3a3de8d3f2c10186c06a1dddc0b15"),
            Asset("Vogen/Data/po.man.onnx", "Vogen 普通话时长", "Vogen", 30930, "313b350cc9d130e1cfac669cb2084521086a256041fd2282750994606517c592"),
            Asset("Vogen/Data/po.yue.onnx", "Vogen 粤语时长", "Vogen", 30936, "91eb1a6e202e0c88eaed0a7c5748b5e697fcbc3a2544c1b86b7246ff131b641b"),
            G2p("arpabet", "英语 ARPAbet", 2459789, "23312a3ec764bce8f3e6411db4e26a240f218a0c1c8ec4dbf95726634ed34575"),
            G2p("arpabet-plus", "英语 ARPAbet+", 4327034, "9fc73c72a112084820cccbe1ddecdd36b8c20a757428c16f0a8bacf758f88733"),
            G2p("brapa", "葡萄牙语 BRAPA", 1421700, "6deb42065d747ea6c7a310eea509c596b2e882454b70caa59ffab705f1f91b12"),
            G2p("de", "德语", 1887996, "632de5830101038765de92679a3fddfcc216c1ad068ff8df7220c1d44bf811ac"),
            G2p("de-marzipan", "德语 Marzipan", 1667265, "a991a6aefb2de24e326d186c4dfae4bb7b8c871ae58d29fc379133acc642595c"),
            G2p("es", "西班牙语", 1777613, "8ad48d9ca68a14c3ce684011c1a1f79db253dabc69878d75dcd208cbf2adad92"),
            G2p("fil", "菲律宾语", 1786083, "f32319b4ec5958d1f107d11cc45fac9f4a39f415c6c86c28f4eb1ae49b3f565f"),
            G2p("fr", "法语", 1772222, "7820256e7361f9f0469e0ad9e553db67cd4f083011c0e83ecae5cb978c7e9e71"),
            G2p("fr-millefeuille", "法语 Millefeuille", 2894529, "fb78c6a933a6bd6ea0f13efc1c97adcd93bfb3629345277df6c6a032d918eaef"),
            G2p("it", "意大利语", 1692595, "9571d89dbfdf5ac40abc67e4fc2fda3768ed00bb37b7f465c847cb6b6fde6017"),
            G2p("ko", "韩语", 1996861, "6e3953f5fbfafcc6e784942b98f6d83b1e34bbdeaf08026394b97b07c4fa4016"),
            G2p("pt", "葡萄牙语", 1679178, "0b53a47165be26b1186bf30553289e4025d01e5e279f057d94ee0c71b1e8f217"),
            G2p("ru", "俄语", 2593982, "79401a621546794c6a3db09a3870f6ab210b32019b66e60230c9cb4ab340da77"),
            G2p("th", "泰语", 13548525, "abd03e3d76f3e7e484147804709b6916dd87e97820657eb8dd45147c0137f3c4"),
            G2p("uk", "乌克兰语", 2079261, "64d85795496c1ce38dba66d40cd4ee706c41250b45adc655424ef7f8cc899343"),
            Asset(Polish, "波兰语 DiffSinger 音素器组件", Lyrics, 1654272, "abd537698baed86b226203912c7e7ffbca19cb603cb2c34f06c2197b49f68cec"),
        ];

        static readonly Dictionary<string, ModelResource> byId = All.ToDictionary(r => r.Id, StringComparer.Ordinal);
        public static bool Contains(string id) => byId.ContainsKey(id);
        public static ModelResource Get(string id) => byId.TryGetValue(id, out var resource)
            ? resource : throw new ArgumentException("未知模型资源。", nameof(id));
    }
}
