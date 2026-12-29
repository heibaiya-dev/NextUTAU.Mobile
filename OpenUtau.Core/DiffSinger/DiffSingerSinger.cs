using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Classic;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using Microsoft.ML.OnnxRuntime;

namespace OpenUtau.Core.DiffSinger {
    class DiffSingerSinger : USinger {
        public override string Id => voicebank.Id;
        public override string Name => voicebank.Name;
        public override Dictionary<string, string> LocalizedNames => voicebank.LocalizedNames;
        public override IList<string> SearchTerms => voicebank.SearchTerms;
        public override USingerType SingerType => voicebank.SingerType;
        public override string BasePath => voicebank.BasePath;
        public override string Author => voicebank.Author;
        public override string Voice => voicebank.Voice;
        public override string Location => Path.GetDirectoryName(voicebank.File);
        public override string Web => voicebank.Web;
        public override string Version => voicebank.Version;
        public override string OtherInfo => voicebank.OtherInfo;
        public override IList<string> Errors => errors;
        public override string Avatar => voicebank.Image == null ? null : Path.Combine(Location, voicebank.Image);
        public override byte[] AvatarData => avatarData;
        public override string Portrait => voicebank.Portrait == null ? null : Path.Combine(Location, voicebank.Portrait);
        public override float PortraitOpacity => voicebank.PortraitOpacity;
        public override int PortraitHeight => voicebank.PortraitHeight;
        public override string Sample => voicebank.Sample == null ? null : Path.Combine(Location, voicebank.Sample);
        public override string DefaultPhonemizer => voicebank.DefaultPhonemizer;
        public override Encoding TextFileEncoding => voicebank.TextFileEncoding;
        public override IList<USubbank> Subbanks => subbanks;
        public override IList<UOto> Otos => otos;

        Voicebank voicebank;
        List<string> errors = new List<string>();
        Dictionary<string, string[]> table = new Dictionary<string, string[]>();
        public byte[] avatarData;
        List<USubbank> subbanks = new List<USubbank>();
        List<UOto> otos = new List<UOto>();
        Dictionary<string, UOto> otoMap = new Dictionary<string, UOto>();
        public List<string> phonemes = new List<string>();
        Dictionary<string, int> phonemeTokens;
        public Dictionary<string, int> languageIds = new Dictionary<string, int>();
        public DsConfig dsConfig;
        public ulong acousticHash;
        public InferenceSession acousticSession = null;
        public DsVocoder vocoder = null;
        private DsPitch? pitchPredictor;
        public DiffSingerSpeakerEmbedManager speakerEmbedManager = null;
        private DsVariance? variancePredictor;
        // 独立预测可以与声学渲染交错，不能通过更新预测器预算使声学会话也被标记为已更新。
        internal PerformanceProfile.SessionBudget RenderBudget { get; private set; }
        private PerformanceProfile.SessionBudget predictorBudget;
        /// <summary>
        /// Guards the lazily created native models above: building one, using one and freeing one
        /// are mutually exclusive per singer. Locking the model instances themselves cannot do
        /// that, because the instance to lock does not exist until it has been built and is set to
        /// null when it is freed — so two threads could build the same model at once, or one could
        /// go on using a model a concurrent <see cref="FreeMemory"/> had already disposed. The
        /// result was an access violation inside onnxruntime rather than a managed exception.
        /// </summary>
        public object SessionLock { get; } = new object();
        public bool HasPitchPredictor => File.Exists(Path.Join(Location, "dspitch", "dsconfig.yaml"));
        public bool HasVariancePredictor => File.Exists(Path.Join(Location,"dsvariance", "dsconfig.yaml"));

        public DiffSingerSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            //Load Avatar
            if (Avatar != null && File.Exists(Avatar)) {
                try {
                    using (var stream = new FileStream(Avatar, FileMode.Open, FileAccess.Read)) {
                        using (var memoryStream = new MemoryStream()) {
                            stream.CopyTo(memoryStream);
                            avatarData = memoryStream.ToArray();
                        }
                    }
                } catch (Exception e) {
                    avatarData = null;
                    Log.Error(e, "Failed to load avatar data.");
                }
            } else {
                avatarData = null;
                Log.Information("Avatar not found");
            }

            subbanks.Clear();
            subbanks.AddRange(voicebank.Subbanks
                .Select(subbank => new USubbank(subbank)));

            //Load diffsinger config of a voicebank
            string configPath = Path.Combine(Location, "dsconfig.yaml");
            bool dsConfigLoaded = false;
            if(configPath != null && File.Exists(configPath)){
                try {
                    dsConfig = Core.Yaml.DefaultDeserializer.Deserialize<DsConfig>(
                        File.ReadAllText(configPath, Encoding.UTF8));
                    dsConfigLoaded = true;
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load dsconfig.yaml for {Name} from {configPath}");
                    errors.Add($"Failed to load dsconfig.yaml: {e.Message}");
                    dsConfig = new DsConfig();
                }
            } else {
                Log.Error($"dsconfig.yaml not found for {Name} at {configPath}");
                errors.Add($"dsconfig.yaml not found at {configPath}");
                dsConfig = new DsConfig();
            }

            if(dsConfigLoaded) {
                //Load phoneme tokens for acoustic model (render-time tokenization)
                string phonemesPath = Path.Combine(Location, dsConfig.phonemes);
                if(phonemesPath != null && File.Exists(phonemesPath)){
                    try {
                        phonemeTokens = DiffSingerUtils.LoadPhonemes(phonemesPath);
                        phonemes = phonemeTokens.Keys.ToList();
                    } catch (Exception e){
                        Log.Error(e, $"Failed to load phoneme tokens for {Name} from {phonemesPath}");
                        errors.Add($"Failed to load phoneme tokens: {e.Message}");
                        phonemeTokens = new Dictionary<string, int>();
                    }
                } else {
                    Log.Error($"phonemes file not found for {Name} at {phonemesPath}");
                    errors.Add($"Phonemes file not found at {phonemesPath}");
                    phonemeTokens = new Dictionary<string, int>();
                }

                //Load language Id if needed
                if(dsConfig.use_lang_id){
                    if(dsConfig.languages == null){
                        Log.Error("\"languages\" field is not specified in dsconfig.yaml");
                        errors.Add("\"languages\" field is not specified in dsconfig.yaml but use_lang_id is true");
                    } else {
                        var langIdPath = Path.Join(Location, dsConfig.languages);
                        try {
                            languageIds = DiffSingerUtils.LoadLanguageIds(langIdPath);
                        } catch (Exception e) {
                            Log.Error(e, $"failed to load language id from {langIdPath}");
                            errors.Add($"Failed to load language IDs: {e.Message}");
                        }
                    }
                }
            }

            var dummyOtoSet = new UOtoSet(new OtoSet(), Location);
            foreach (var phone in phonemes) {
                var uOto = UOto.OfDummy(phone);
                if (!otoMap.ContainsKey(uOto.Alias)) {
                    otos.Add(uOto);
                    otoMap.Add(uOto.Alias, uOto);
                } else {
                    //Errors.Add($"oto conflict {Otos[oto.Alias].Set}/{oto.Alias} and {otoSet.Name}/{oto.Alias}");
                }
            }

            found = true;
            loaded = true;
        }

        public override bool TryGetOto(string phoneme, out UOto oto) {
            // We always return true here just not to let OTO get in our way.
            // Phonemizer and acoustic model work independently and both can report missing phonemes by their own,
            // so do other submodules.
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
            if (text != null) {
                text = text.ToLowerInvariant().Replace(" ", "");
            }
            bool all = string.IsNullOrEmpty(text);
            return table.Keys
                .Where(key => all || key.Contains(text))
                .ToDictionary(
                    key => key,
                    key => UOto.OfDummy(key)
                );
        }

        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(Portrait)
                ? null
                : File.ReadAllBytes(Portrait);
        }

        public InferenceSession getAcousticSession() {
            // DirectML session creation, Run and disposal must not overlap.
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if (acousticSession is null) {
                    var acousticPath = Path.Combine(Location, dsConfig.acoustic);
                    acousticSession = DiffSingerInference.Load(acousticPath, out acousticHash, budget: RenderBudget);
                }
                return acousticSession;
            }
        }

        /// <summary>渲染入口已持有生命周期锁和 DirectML 作用域，首句准备时不在会话锁内反向取锁。</summary>
        public DsVocoder getVocoder() {
            System.Diagnostics.Debug.Assert(System.Threading.Monitor.IsEntered(DiffSingerRenderer.LifecycleLock));
            lock (SessionLock) {
                if(vocoder is null) {
                    if(File.Exists(Path.Join(Location, "dsvocoder", "vocoder.yaml"))) {
                        // Voicebank bundles its own vocoder.
                        vocoder = new DsVocoder(Path.Join(Location, "dsvocoder"), RenderBudget);
                    } else if(!string.IsNullOrEmpty(dsConfig.vocoder)) {
                        // The author named a vocoder dependency; use it when installed.
                        var named = Path.Combine(PathManager.Inst.DependencyPath, dsConfig.vocoder);
                        if(File.Exists(Path.Combine(named, "vocoder.yaml"))) {
                            vocoder = new DsVocoder(named, RenderBudget);
                        } else {
                            // The named vocoder (e.g. an early "nsf_hifigan") is missing:
                            // fall back to the universal pc-nsf-hifigan so older voicebanks
                            // still render (and gain SHFC). If even that is absent, the install
                            // prompt offers it instead of a stack trace.
                            var pc = HifiVocoder.PackageId;
                            var pcPath = Path.Combine(PathManager.Inst.DependencyPath, pc);
                            if(File.Exists(Path.Combine(pcPath, "vocoder.yaml"))) {
                                vocoder = new DsVocoder(pcPath, RenderBudget);
                            } else {
                                throw new MissingPackageException(pc);
                            }
                        }
                    } else {
                        // No vocoder declared; keep the original "download a vocoder" hint.
                        vocoder = new DsVocoder(Path.Combine(PathManager.Inst.DependencyPath, dsConfig.vocoder), RenderBudget);
                    }
                }
                return vocoder;
            }
        }

        /// <summary>调用方先进入 DirectML 作用域，再持有会话锁直到音高预测结束。</summary>
        internal DsPitch? GetPitchPredictorLocked()
        {
            RefreshPredictorBudgetLocked(PerformanceProfile.CurrentBudget);
            if (pitchPredictor == null && HasPitchPredictor)
            {
                pitchPredictor = new DsPitch(Path.Join(Location, "dspitch"), predictorBudget);
            }
            return pitchPredictor;
        }

        public DiffSingerSpeakerEmbedManager getSpeakerEmbedManager(){
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if(speakerEmbedManager is null) {
                    speakerEmbedManager = new DiffSingerSpeakerEmbedManager(dsConfig, Location);
                }
                return speakerEmbedManager;
            }
        }

        /// <summary>主渲染、独立曲线预测和导出均在同一会话锁内检查预算并使用方差模型。</summary>
        internal DsVariance? GetVariancePredictorLocked()
        {
            RefreshPredictorBudgetLocked(PerformanceProfile.CurrentBudget);
            if (variancePredictor == null && HasVariancePredictor)
            {
                variancePredictor = new DsVariance(Path.Join(Location, "dsvariance"), predictorBudget);
            }
            return variancePredictor;
        }

        public int PhonemeTokenize(string phoneme){
            if(phonemeTokens == null || phonemeTokens.Count == 0){
                throw new Exception(
                    $"Phoneme vocabulary is not loaded for singer \"{Name}\". " +
                    "Please check that dsconfig.yaml and the phonemes file are valid.");
            }
            bool success = phonemeTokens.TryGetValue(phoneme, out int token);
            if(!success){
                throw new Exception($"Phoneme \"{phoneme}\" isn't supported by acoustic model. Please check {Path.Combine(Location, dsConfig.phonemes)}");
            }
            return token;
        }

        /// <summary>仅未命中 WAV 的渲染线程调用。外层已持有生命周期锁和 DirectML 作用域。</summary>
        internal PerformanceProfile.SessionBudget BeginPhrase()
        {
            System.Diagnostics.Debug.Assert(System.Threading.Monitor.IsEntered(DiffSingerRenderer.LifecycleLock));
            lock (SessionLock)
            {
                PerformanceProfile.SessionBudget budget = PerformanceProfile.CurrentBudget;
                if (RenderBudget != budget)
                {
                    ReleaseRenderSessionsLocked();
                    RenderBudget = budget;
                }
                RefreshPredictorBudgetLocked(budget);
                return budget;
            }
        }

        /// <summary>独立预测不取生命周期锁，也不释放乐句期间仍被引用的声学模型和声码器。</summary>
        private void RefreshPredictorBudgetLocked(PerformanceProfile.SessionBudget budget)
        {
            System.Diagnostics.Debug.Assert(System.Threading.Monitor.IsEntered(SessionLock));
            if (predictorBudget == budget) return;
            ReleasePredictorsLocked();
            predictorBudget = budget;
        }

        private void ReleasePredictorsLocked()
        {
            pitchPredictor?.Dispose();
            pitchPredictor = null;
            variancePredictor?.Dispose();
            variancePredictor = null;
        }

        private void ReleaseRenderSessionsLocked()
        {
            acousticSession?.Dispose();
            acousticSession = null;
            vocoder?.Dispose();
            vocoder = null;
        }

        public override void FreeMemory(){
            Log.Information($"Freeing memory for singer {Id}");
            // 与渲染入口保持相同加锁顺序。即使已经转到 CPU，也要等当前乐句释放输出张量。
            lock (DiffSingerRenderer.LifecycleLock) {
                using var dmlScope = Onnx.EnterDmlScope();
                lock (SessionLock) {
                    ReleaseRenderSessionsLocked();
                    ReleasePredictorsLocked();
                    // 仅显式卸载沿用原有取消语义；切档不干预排队中的曲线更新。
                    DiffSingerRealCurveScheduler.CancelAll();
                }
            }
        }
    }
}
