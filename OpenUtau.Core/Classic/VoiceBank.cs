using System.Collections.Generic;
using System.Text;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Classic {
    public class Voicebank {
        public string BasePath;
        public string File;
        public string Name;
        public Dictionary<string, string> LocalizedNames = new Dictionary<string, string>();
        public List<string> SearchTerms = new List<string>();
        public string Image;
        public string Portrait;
        public float PortraitOpacity;
        public int PortraitHeight;
        public string Author;
        public string Voice;
        public string Web;
        public string Version;
        public string Sample;
        public string OtherInfo;
        public string DefaultPhonemizer;
        public Encoding TextFileEncoding;
        /// <summary>旧安装器把默认编码写入所有文件，读取旧包时允许探测实际为 UTF-8 的 OTO。</summary>
        internal bool ProbeLegacyOtos = true;
        public USingerType SingerType = USingerType.Classic;
        public List<OtoSet> OtoSets = new List<OtoSet>();
        public List<Subbank> Subbanks = new List<Subbank>();
        public string Id;
        public bool? UseFilenameAsAlias = null;

        public void Reload() {
            Name = null;
            LocalizedNames.Clear();
            SearchTerms.Clear();
            Image = null;
            Portrait = null;
            PortraitOpacity = 0;
            PortraitHeight = 0;
            Author = null;
            Voice = null;
            Web = null;
            Version = null;
            Sample = null;
            OtherInfo = null;
            TextFileEncoding = null;
            SingerType = USingerType.Classic;
            OtoSets.Clear();
            Subbanks.Clear();
            Id = null;
            UseFilenameAsAlias = null;
            VoicebankLoader.LoadVoicebank(this);
        }

        public override string ToString() {
            return Name;
        }
    }

    public class OtoSet {
        public string File;
        public string Name;
        /// <summary>保留单个 OTO 的解码方式和显式声明，以便编辑后原样写回。</summary>
        internal Encoding? SourceEncoding;
        internal bool HasCharsetHeader;
        public List<Oto> Otos = new List<Oto>();

        public override string ToString() {
            return Name;
        }
    }

    public class Oto {
        public string Alias;
        public string Phonetic;
        public string Wav;

        // Wav layout:
        // |-offset-|-consonant-(fixed)-|-stretched-|-cutoff-|
        // |        |-preutter-----|
        // |        |-overlap-|
        // Note position:
        // ... ----------prev-note-|-this-note-- ...
        // Phoneme overlap:
        // ... --prev-phoneme-\
        //          /-this-phoneme-------------- ...

        // Length of left offset.
        public double Offset;
        // Length of unstretched consonant in wav, AKA fixed.
        public double Consonant;
        // Length of right cutoff, AKA end blank. If negative, length of (consonant + stretched). 
        public double Cutoff;
        // Length before note start, usually within consonant range.
        public double Preutter;
        // Length overlap with previous note, usually within consonant range.
        public double Overlap;

        public bool IsValid;
        public string Error = string.Empty;
        public FileTrace? FileTrace;

        public override string ToString() {
            return Alias;
        }
    }
}
