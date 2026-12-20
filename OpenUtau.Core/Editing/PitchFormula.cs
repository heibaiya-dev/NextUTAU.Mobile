using System;
using System.Globalization;

namespace OpenUtau.Core.Editing {
    /// <summary>一处采样的只读参数。时间来自工程变速表，原值来自写入之前的曲线。</summary>
    internal readonly record struct PitchSample(double T, double Seconds, double Duration, int Tick, int Previous,
        int Baseline, int Index = 0, int Count = 1, double? Tone = null);

    /// <summary>仅解析数值、运算符和白名单函数。每次调用解析一次，逐点求值时不解析字符串或执行脚本。</summary>
    internal sealed class PitchFormula {
        const int MaxLength = 512, MaxDepth = 24, MaxTerms = 128;
        readonly string text;
        readonly Func<PitchSample, double> root;
        int at, terms;

        internal PitchFormula(string formula) {
            text = formula;
            if (text.Length is 0 or > MaxLength) throw new ArgumentException($"公式长度应为 1–{MaxLength} 个字符。");
            root = Expression(0, 0);
            SkipSpace();
            if (at != text.Length) throw Error("存在多余字符或缺少运算符");
        }

        /// <summary>检查中间结果，避免无穷大或无效数值被外层函数掩盖。</summary>
        internal double Evaluate(PitchSample sample) {
            try {
                return Finite(root(sample));
            } catch (ArithmeticException error) {
                throw new ArgumentException($"公式在 tick {sample.Tick} 处无效，{error.Message}。");
            }
        }

        static double Finite(double value) => double.IsFinite(value)
            ? value : throw new ArithmeticException("请检查除数、函数定义域和数值范围");

        ArgumentException Error(string message) => new($"音高公式第 {at + 1} 个字符附近：{message}。");

        void SkipSpace() {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        }

        bool Take(char c) {
            SkipSpace();
            if (at >= text.Length || text[at] != c) return false;
            at++;
            return true;
        }

        void CountTerm() {
            if (++terms > MaxTerms) throw Error("公式过于复杂，请拆分");
        }

        // 幂运算右结合，优先级高于一元负号。其余二元运算左结合。
        Func<PitchSample, double> Expression(int minPriority, int depth) {
            if (depth > MaxDepth) throw Error("括号或运算嵌套过深");
            CountTerm();
            Func<PitchSample, double> result;
            if (Take('-')) {
                var operand = Expression(3, depth + 1);
                result = v => -operand(v);
            } else if (Take('+')) {
                result = Expression(3, depth + 1);
            } else if (Take('(')) {
                result = Expression(0, depth + 1);
                if (!Take(')')) throw Error("缺少右括号");
            } else {
                result = Atom(depth);
            }
            while (true) {
                SkipSpace();
                char op = at < text.Length ? text[at] : '\0';
                int priority = op switch { '+' or '-' => 1, '*' or '/' or '%' => 2, '^' => 4, _ => -1 };
                if (priority < minPriority) return result;
                at++;
                CountTerm();
                var left = result;
                var right = Expression(op == '^' ? priority : priority + 1, depth + 1);
                result = op switch {
                    '+' => v => Finite(left(v) + right(v)),
                    '-' => v => Finite(left(v) - right(v)),
                    '*' => v => Finite(left(v) * right(v)),
                    '/' => v => Finite(left(v) / right(v)),
                    '%' => v => Finite(left(v) % right(v)),
                    _ => v => Finite(Math.Pow(left(v), right(v))),
                };
            }
        }

        Func<PitchSample, double> Atom(int depth) {
            int start = at;
            if (at < text.Length && (char.IsAsciiDigit(text[at]) || text[at] == '.')) {
                while (at < text.Length && (char.IsAsciiDigit(text[at]) || text[at] == '.')) at++;
                if (at < text.Length && text[at] is 'e' or 'E') {
                    at++;
                    if (at < text.Length && text[at] is '+' or '-') at++;
                    while (at < text.Length && char.IsAsciiDigit(text[at])) at++;
                }
                if (!double.TryParse(text.AsSpan(start, at - start), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                    throw Error("需要有效的有限数字");
                return _ => number;
            }
            while (at < text.Length && char.IsAsciiLetter(text[at])) at++;
            if (start == at) throw Error("需要数字、变量或函数");
            string name = text[start..at].ToLowerInvariant();
            if (!Take('(')) {
                return name switch {
                    "t" => v => v.T, "s" => v => v.Seconds, "ms" => v => v.Seconds * 1000,
                    "duration" => v => v.Duration, "tick" => v => v.Tick, "p" => v => v.Previous,
                    "i" => v => v.Index, "n" => v => v.Count,
                    "tone" => v => v.Tone ?? throw new ArithmeticException("tone 只适用于音符选区、note_indices 或 all"),
                    "base" => v => v.Baseline, "pi" => _ => Math.PI, "tau" => _ => Math.Tau, "e" => _ => Math.E,
                    _ => throw Error($"未知变量 {name}，可用 t、s、ms、duration、tick、p、base、i、n、tone、pi、tau、e"),
                };
            }
            var a = Expression(0, depth + 1);
            var b = Take(',') ? Expression(0, depth + 1) : null;
            var c = b != null && Take(',') ? Expression(0, depth + 1) : null;
            if (!Take(')')) throw Error("缺少右括号或参数过多");
            if (b == null) {
                return name switch {
                    "sin" => v => Math.Sin(a(v)), "cos" => v => Math.Cos(a(v)),
                    "abs" => v => Math.Abs(a(v)), "sqrt" => v => Finite(Math.Sqrt(a(v))),
                    "exp" => v => Finite(Math.Exp(a(v))), "log" => v => Finite(Math.Log(a(v))),
                    "floor" => v => Math.Floor(a(v)), "ceil" => v => Math.Ceiling(a(v)),
                    "round" => v => Math.Round(a(v), MidpointRounding.AwayFromZero),
                    _ => throw Error($"未知函数或参数个数不符：{name}"),
                };
            }
            if (c == null) {
                return name switch {
                    "min" => v => Math.Min(a(v), b(v)), "max" => v => Math.Max(a(v), b(v)),
                    "pow" => v => Finite(Math.Pow(a(v), b(v))),
                    _ => throw Error($"未知函数或参数个数不符：{name}"),
                };
            }
            return name switch {
                "clamp" => v => Clamp(a(v), b(v), c(v)),
                "smoothstep" => v => SmoothStep(a(v), b(v), c(v)),
                "lerp" => v => Lerp(a(v), b(v), c(v)),
                _ => throw Error($"未知函数或参数个数不符：{name}"),
            };
        }

        static double Clamp(double value, double min, double max) => min <= max
            ? Math.Clamp(value, min, max) : throw new ArithmeticException("clamp 的下限不能高于上限");

        static double SmoothStep(double start, double end, double value) {
            if (start >= end) throw new ArithmeticException("smoothstep 的起点须小于终点");
            double t = Math.Clamp(Finite(Finite(value - start) / Finite(end - start)), 0, 1);
            return t * t * (3 - 2 * t);
        }

        static double Lerp(double a, double b, double t) => Finite(a + Finite(Finite(b - a) * t));
    }
}
