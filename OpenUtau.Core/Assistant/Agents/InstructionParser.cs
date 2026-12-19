using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>
    /// 中文指令的轻量解析器：把「负三」「降两个半音」「第 4 小节」「do re mi fa」
    /// 这一类说法抽成数字/索引/音高。刻意保持无状态，方便单测。
    /// </summary>
    internal static class InstructionParser {
        static readonly Regex NumberPattern = new Regex(
            @"(?<num>[-+]?\s*\d+(?:\.\d+)?|负\s*[零一二三四五六七八九十百两]+"
            + @"|[零一二三四五六七八九十百两]+|半)",
            RegexOptions.Compiled);

        static readonly Regex TrackIndexPattern = new Regex(
            @"第\s*(?<num>\d+|[一二三四五六七八九十]+)\s*(?:条|个)?\s*轨(?:道)?"
            + @"|轨(?:道)?\s*(?<num2>\d+)",
            RegexOptions.Compiled);

        static readonly Regex AnyTrackPattern = new Regex(
            @"(?<hint>[\u4e00-\u9fa5A-Za-z]{1,8})\s*轨", RegexOptions.Compiled);

        static readonly Regex BarPattern = new Regex(
            @"第\s*(?<num>\d+|[一二三四五六七八九十]+)\s*小节"
            + @"|(?<num2>\d+)\s*小节",
            RegexOptions.Compiled);

        static readonly Regex SolfegePattern = new Regex(
            @"(?<modifier>高音|低音)?\s*(?<syllable>sol|so|do|re|mi|fa|la|si|ti"
            + @"|哆|来|咪|发|梭|索|拉|西|希)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        static readonly Regex TimeSignaturePattern = new Regex(
            @"(?<beats>\d+)\s*/\s*(?<unit>\d+)", RegexOptions.Compiled);

        /// <summary>中文数字里合法出现的字符（含「两」「半」）。</summary>
        const string ChineseDigits = "零一二三四五六七八九十百两";

        /// <summary>量词/虚词里会混进中文数字的常见词，抽取轨道名时要排除。</summary>
        static readonly string[] TrackNameStopWords = {
            "所有", "全部", "每条", "这条", "那条", "该", "当", "前", "每", "同一",
            "一二", "二三", "一条", "两条", "三条", "四条", "五条", "六条", "七条",
            "八条", "九条", "十条",
        };

        /// <summary>常见轨道名的语义关键词，用于「主唱轨」这种写法。</summary>
        static readonly string[] KnownTrackHints = {
            "主唱", "主人声", "人声", "和声", "伴唱", "合唱", "鼓组", "鼓", "贝斯",
            "吉他", "钢琴", "弦乐", "伴奏", "合成器", "打击", "vocal", "lead",
            "harmony", "backing", "drums", "bass", "guitar", "piano", "synth",
        };

        public static string Normalize(string? text) {
            if (string.IsNullOrEmpty(text)) {
                return string.Empty;
            }
            var builder = new StringBuilder(text.Length);
            foreach (char c in text) {
                if (c >= '０' && c <= '９') {
                    builder.Append((char)('0' + (c - '０')));
                } else if (c == '％') {
                    builder.Append('%');
                } else if (c is '－' or '—' or '–' or '−' or '﹣') {
                    builder.Append('-');
                } else if (c == '　') {
                    builder.Append(' ');
                } else {
                    builder.Append(c);
                }
            }
            return builder.ToString();
        }

        public static bool HasAny(string text, params string[] words) {
            foreach (var word in words) {
                if (word.Length == 0) {
                    continue;
                }
                if (text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) {
                    return true;
                }
            }
            return false;
        }

        /// <summary>解析一个数字片段：支持 -3、负3、两、二十、半。</summary>
        public static bool TryNumber(string? token, out double value) {
            value = 0;
            if (string.IsNullOrWhiteSpace(token)) {
                return false;
            }
            string text = token.Trim().Replace(" ", string.Empty);
            bool negative = false;
            if (text.Length == 0) {
                return false;
            }
            if (text[0] is '负' or '-' or '－') {
                negative = true;
                text = text.Substring(1);
            }
            if (text.Length == 0) {
                return false;
            }
            if (text == "半") {
                value = negative ? -0.5 : 0.5;
                return true;
            }
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double parsed)) {
                value = negative ? -parsed : parsed;
                return true;
            }
            if (TryChineseInteger(text, out int integer)) {
                value = negative ? -integer : integer;
                return true;
            }
            return false;
        }

        /// <summary>解析「零」到「九百九十九」的中文整数。</summary>
        public static bool TryChineseInteger(string text, out int value) {
            value = 0;
            if (string.IsNullOrEmpty(text)) {
                return false;
            }
            int section = 0;
            int number = 0;
            bool any = false;
            foreach (char c in text) {
                int digit = c switch {
                    '零' => 0,
                    '一' => 1,
                    '二' => 2,
                    '两' => 2,
                    '三' => 3,
                    '四' => 4,
                    '五' => 5,
                    '六' => 6,
                    '七' => 7,
                    '八' => 8,
                    '九' => 9,
                    _ => -1,
                };
                if (digit >= 0) {
                    number = digit;
                    any = true;
                    continue;
                }
                if (c == '十') {
                    section += (number == 0 ? 1 : number) * 10;
                    number = 0;
                    any = true;
                } else if (c == '百') {
                    section += (number == 0 ? 1 : number) * 100;
                    number = 0;
                    any = true;
                } else {
                    return false;
                }
            }
            if (!any) {
                return false;
            }
            value = section + number;
            return true;
        }

        /// <summary>取文本里第一个数字；支持中文数字。</summary>
        public static bool TryFirstNumber(string text, out double value) =>
            TryFirstNumber(text, 0, out value);

        public static bool TryFirstNumber(string text, int startIndex, out double value) {
            value = 0;
            if (string.IsNullOrEmpty(text)) {
                return false;
            }
            int from = Math.Clamp(startIndex, 0, text.Length);
            foreach (Match match in NumberPattern.Matches(text)) {
                if (match.Index < from) {
                    continue;
                }
                return TryNumber(match.Groups["num"].Value, out value);
            }
            return false;
        }

        /// <summary>取锚点词之后的第一个数字（例如「音量 -3」取 -3）。</summary>
        public static bool TryNumberAfter(string text, string anchor, out double value) {
            value = 0;
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(anchor)) {
                return false;
            }
            int index = text.IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
            while (index >= 0) {
                if (TryFirstNumber(text, index + anchor.Length, out value)) {
                    return true;
                }
                index = text.IndexOf(anchor, index + 1, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        /// <summary>在若干锚点里挑一个最近的，取它后面的数字。</summary>
        public static bool TryNumberAfterAny(
                string text, out double value, out string? matchedAnchor,
                params string[] anchors) {
            value = 0;
            matchedAnchor = null;
            int best = int.MaxValue;
            foreach (var anchor in anchors) {
                int index = text.IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
                if (index < 0 || index + anchor.Length >= text.Length) {
                    continue;
                }
                if (!TryFirstNumber(text, index + anchor.Length, out double candidate)) {
                    continue;
                }
                if (index < best) {
                    best = index;
                    value = candidate;
                    matchedAnchor = anchor;
                }
            }
            return matchedAnchor != null;
        }

        /// <summary>解析百分比：返回 0..100 的数值，「20%」「百分之二十」都认。</summary>
        public static bool TryPercent(string text, out double percent) {
            percent = 0;
            if (string.IsNullOrEmpty(text)) {
                return false;
            }
            var percentPattern = new Regex(@"(?<num>[-+]?\d+(?:\.\d+)?|[负]?[零一二三四五六七八九十百两]+)\s*%");
            var match = percentPattern.Match(text);
            if (match.Success && TryNumber(match.Groups["num"].Value, out percent)) {
                return true;
            }
            int index = text.IndexOf("百分之", StringComparison.Ordinal);
            if (index >= 0 && TryFirstNumber(text, index + 3, out percent)) {
                return true;
            }
            return false;
        }

        /// <summary>取「第 2 轨」这类写法，返回 0-based 轨道索引。</summary>
        public static int? TrackIndex(string text) {
            if (string.IsNullOrEmpty(text)) {
                return null;
            }
            var match = TrackIndexPattern.Match(text);
            if (!match.Success) {
                return null;
            }
            string token = match.Groups["num"].Success
                ? match.Groups["num"].Value : match.Groups["num2"].Value;
            if (!TryNumber(token, out double number)) {
                return null;
            }
            int index = (int)Math.Round(number) - 1;
            return index >= 0 ? index : null;
        }

        /// <summary>从「主唱轨」「鼓组轨」里取轨道名线索。</summary>
        public static string? TrackNameHint(string text) {
            if (string.IsNullOrEmpty(text)) {
                return null;
            }
            foreach (var hint in KnownTrackHints) {
                if (text.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0) {
                    return hint;
                }
            }
            foreach (Match match in AnyTrackPattern.Matches(text)) {
                string hint = match.Groups["hint"].Value;
                if (hint.Length == 0) {
                    continue;
                }
                if (TrackNameStopWords.Any(stop =>
                        hint.Contains(stop, StringComparison.Ordinal))) {
                    continue;
                }
                if (hint.All(c => ChineseDigits.IndexOf(c) >= 0)) {
                    continue;
                }
                return hint;
            }
            return null;
        }

        /// <summary>取小节号（1-based）。</summary>
        public static int? BarNumber(string text) {
            if (string.IsNullOrEmpty(text)) {
                return null;
            }
            var match = BarPattern.Match(text);
            if (!match.Success) {
                return null;
            }
            string token = match.Groups["num"].Success
                ? match.Groups["num"].Value : match.Groups["num2"].Value;
            if (!TryNumber(token, out double number)) {
                return null;
            }
            int bar = (int)Math.Round(number);
            return bar > 0 ? bar : null;
        }

        /// <summary>取拍号，例如「3/4」「四四拍」。</summary>
        public static bool TryTimeSignature(string text, out int beats, out int unit) {
            beats = 0;
            unit = 0;
            if (string.IsNullOrEmpty(text)) {
                return false;
            }
            // 「4/4 改 3/4」里后一个才是目标拍号，所以取最后一个匹配。
            var matches = TimeSignaturePattern.Matches(text);
            if (matches.Count > 0) {
                var last = matches[matches.Count - 1];
                if (int.TryParse(last.Groups["beats"].Value, out beats)
                        && int.TryParse(last.Groups["unit"].Value, out unit)) {
                    return beats is > 0 and <= 32 && unit is > 0;
                }
            }
            var chinese = new Regex(@"(?<beats>[一二三四五六七八九十]+)分之(?<unit>[一二三四五六七八九十]+)");
            var cnMatch = chinese.Match(text);
            if (cnMatch.Success
                    && TryChineseInteger(cnMatch.Groups["beats"].Value, out int cnBeats)
                    && TryChineseInteger(cnMatch.Groups["unit"].Value, out int cnUnit)) {
                beats = cnBeats;
                unit = cnUnit;
                return beats is > 0 and <= 32 && unit is > 0;
            }
            return false;
        }

        /// <summary>取半音增量：「升高 2 个半音」「降八度」「加三个半音」。</summary>
        public static int? SemitoneDelta(string text) {
            if (string.IsNullOrEmpty(text)) {
                return null;
            }
            // 「降八度」「升两个八度」里的八度是单位，要先单独吃掉，否则会被当成半音数。
            var octaveMatch = new Regex(
                @"(?<dir>升高|提高|抬高|升|高|降低|压低|降|低)\s*(?<count>[一两二三四1-9])?\s*个?\s*八度")
                .Match(text);
            if (octaveMatch.Success) {
                int octaveSign = octaveMatch.Groups["dir"].Value is "降低" or "压低" or "降" or "低"
                    ? -1 : 1;
                double count = 1;
                if (octaveMatch.Groups["count"].Success) {
                    TryNumber(octaveMatch.Groups["count"].Value, out count);
                }
                if (count <= 0) {
                    count = 1;
                }
                return (int)Math.Round(octaveSign * count * 12);
            }
            var verbs = new (string Word, int Sign)[] {
                ("升高", 1), ("提高", 1), ("调高", 1), ("升调", 1), ("上升", 1), ("加高", 1),
                ("抬高", 1), ("升", 1), ("加", 1),
                ("降低", -1), ("调低", -1), ("降调", -1), ("下降", -1), ("压低", -1),
                ("低", -1), ("降", -1), ("减", -1),
            };
            int best = int.MaxValue;
            int sign = 0;
            int bestEnd = 0;
            foreach (var (word, verbSign) in verbs) {
                int index = text.IndexOf(word, StringComparison.Ordinal);
                if (index < 0 || index >= best) {
                    continue;
                }
                best = index;
                sign = verbSign;
                bestEnd = index + word.Length;
            }
            bool octave = HasAny(text, "八度");
            if (best == int.MaxValue) {
                // 没有方向词：只有明确带符号或「半音」时才认。
                if (!HasAny(text, "半音", "移调", "音高")) {
                    return null;
                }
                if (!TryFirstNumber(text, out double bare)) {
                    return null;
                }
                return (int)Math.Round(bare);
            }
            if (TryFirstNumber(text, bestEnd, out double number)) {
                if (octave && Math.Abs(number) <= 4) {
                    return (int)Math.Round(sign * Math.Abs(number) * 12);
                }
                return (int)Math.Round(sign * Math.Abs(number));
            }
            if (octave) {
                return sign * 12;
            }
            return null;
        }

        /// <summary>音高时值：返回 tick 数（四分音符 = 480）。</summary>
        public static int DurationTicks(string text) {
            if (string.IsNullOrEmpty(text)) {
                return 480;
            }
            if (HasAny(text, "全音符", "整个音符")) {
                return 1920;
            }
            if (HasAny(text, "二分音符")) {
                return 960;
            }
            if (HasAny(text, "四分音符")) {
                return 480;
            }
            if (HasAny(text, "八分音符")) {
                return 240;
            }
            if (HasAny(text, "十六分音符")) {
                return 120;
            }
            if (HasAny(text, "三十二分音符")) {
                return 60;
            }
            if (HasAny(text, "半拍")) {
                return 240;
            }
            if (HasAny(text, "一拍")) {
                return 480;
            }
            // 「两拍」「三拍半」这种带数量词的写法。
            var beatsMatch = new Regex(@"(?<num>\d+(?:\.\d+)?|[一两二三四五六七八九十半]+)\s*拍")
                .Match(text);
            if (beatsMatch.Success && TryNumber(beatsMatch.Groups["num"].Value, out double beats)) {
                return (int)Math.Round(Math.Abs(beats) * 480);
            }
            return 480;
        }

        /// <summary>从文本里按顺序抽出 do re mi fa 这样的唱名。</summary>
        public static IReadOnlyList<(int Offset, string Lyric)> Solfege(string text) {
            var result = new List<(int, string)>();
            if (string.IsNullOrEmpty(text)) {
                return result;
            }
            foreach (Match match in SolfegePattern.Matches(text)) {
                int offset = match.Groups["syllable"].Value.ToLowerInvariant() switch {
                    "do" or "哆" => 0,
                    "re" or "来" => 2,
                    "mi" or "咪" => 4,
                    "fa" or "发" => 5,
                    "sol" or "so" or "梭" or "索" => 7,
                    "la" or "拉" => 9,
                    "si" or "ti" or "西" or "希" => 11,
                    _ => -1,
                };
                if (offset < 0) {
                    continue;
                }
                // 拉丁唱名要挡住单词内部命中（例如 solo 里的 sol）。
                var syllableGroup = match.Groups["syllable"];
                if (syllableGroup.Value.All(c => c < 128)) {
                    int start = syllableGroup.Index;
                    int end = start + syllableGroup.Length;
                    if (start > 0 && char.IsLetterOrDigit(text[start - 1])
                            && text[start - 1] < 128) {
                        continue;
                    }
                    if (end < text.Length && char.IsLetterOrDigit(text[end]) && text[end] < 128) {
                        continue;
                    }
                }
                string modifier = match.Groups["modifier"].Value;
                if (modifier == "高音") {
                    offset += 12;
                } else if (modifier == "低音") {
                    offset -= 12;
                }
                result.Add((offset, match.Groups["syllable"].Value.ToLowerInvariant()));
            }
            return result;
        }

        /// <summary>「往后/右移」返回 true，「往前/左移」返回 false。</summary>
        public static bool IsBackward(string text) =>
            HasAny(text, "往后", "向后", "后移", "右移", "右边", "右侧", "往后推", "推迟");

        public static bool IsForward(string text) =>
            HasAny(text, "往前", "向前", "前移", "左移", "左边", "左侧", "提前");

        public static bool IsDownward(string text) =>
            HasAny(text, "降", "降低", "减少", "减", "低", "小", "衰减", "压低", "减弱");

        public static bool IsUpward(string text) =>
            HasAny(text, "升", "提高", "增加", "加", "高", "大", "增强", "抬高");

        /// <summary>去掉标点后的紧凑文本，用于关键词打分。</summary>
        public static string Compact(string text) =>
            new string(text.Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c)).ToArray());
    }
}
