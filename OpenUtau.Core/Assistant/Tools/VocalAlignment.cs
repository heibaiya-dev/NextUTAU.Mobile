using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FftFlat;

namespace OpenUtau.Core.Assistant.Tools {
    internal static class VocalAlignment {
        const int StepMs = 10, MaxShiftMs = 500, ToleranceMs = 20;
        internal record Match(double ShiftMs, double VocalAnchorMs, int Matches);
        internal record MoveArgs(int part, int position, int expected_position);
        internal record Proposal(string status, string method, double shift_ms, int? matched_attacks, MoveArgs? move_args);
        readonly record struct Attack(double TimeMs, int PitchClass);

        internal static Match? Find(CompareAudioTool.Source backing, IReadOnlyList<CompareAudioTool.Source> vocal,
                double start, int duration, CancellationToken token) {
            double referenceStart = Math.Max(0, start - MaxShiftMs);
            int referenceDuration = (int)Math.Ceiling(start + duration + MaxShiftMs - referenceStart);
            var reference = Attacks(new[] {backing}, referenceStart, referenceDuration, token);
            var sung = Attacks(vocal, start, duration, token);
            if (sung.Count < 5 || reference.Count < 5) return null;

            var candidates = new List<(int Shift, double[] Deltas, int PitchClasses, double Error)>();
            for (int shift = -MaxShiftMs; shift <= MaxShiftMs; shift += StepMs) {
                token.ThrowIfCancellationRequested();
                var deltas = new List<double>();
                var pitches = new HashSet<int>();
                int previous = -1;
                double error = 0;
                foreach (var attack in sung) {
                    int best = -1;
                    double distance = ToleranceMs + 1;
                    for (int j = previous + 1; j < reference.Count; j++) {
                        double delta = reference[j].TimeMs - attack.TimeMs - shift;
                        if (delta > ToleranceMs) break;
                        if (reference[j].PitchClass == attack.PitchClass && Math.Abs(delta) < distance) {
                            best = j;
                            distance = Math.Abs(delta);
                        }
                    }
                    if (best < 0 || distance > ToleranceMs) continue;
                    previous = best;
                    deltas.Add(reference[best].TimeMs - attack.TimeMs);
                    pitches.Add(attack.PitchClass);
                    error += distance;
                }
                candidates.Add((shift, deltas.ToArray(), pitches.Count, error));
            }
            var bestFit = candidates.OrderByDescending(c => c.Deltas.Length).ThenBy(c => c.Error).First();
            if (bestFit.Deltas.Length < Math.Max(5, Math.Ceiling(sung.Count * .65)) || bestFit.PitchClasses < 3) return null;
            // A second nearly as good location means the melody may simply repeat there.
            if (candidates.Any(c => Math.Abs(c.Shift - bestFit.Shift) > 2 * ToleranceMs
                    && c.Deltas.Length >= bestFit.Deltas.Length - 1)) return null;
            Array.Sort(bestFit.Deltas);
            double median = bestFit.Deltas[bestFit.Deltas.Length / 2];
            return new Match(median, sung[0].TimeMs, bestFit.Deltas.Length);
        }

        static List<Attack> Attacks(IReadOnlyList<CompareAudioTool.Source> sources, double start, int duration, CancellationToken token) {
            var (left, right) = CompareAudioTool.ReadTimeline(sources, start, duration, token);
            const int hop = CompareAudioTool.SampleRate * StepMs / 1000, fftSize = 4096;
            var fft = new RealFourierTransform(fftSize);
            var buffer = new double[fftSize + 2];
            var hann = Enumerable.Range(0, fftSize).Select(i => .5 - .5 * Math.Cos(Math.Tau * i / (fftSize - 1))).ToArray();
            var attacks = new List<Attack>();
            double previous = 0;
            int lastAttack = -80;
            for (int i = 0, ms = 0; i + hop <= left.Length; i += hop, ms += StepMs) {
                token.ThrowIfCancellationRequested();
                double l = 0, r = 0;
                for (int j = i; j < i + hop; j++) {
                    l += left[j] * left[j];
                    r += right[j] * right[j];
                }
                double energy = Math.Max(l, r) / hop;
                if (ms > 0 && ms - lastAttack >= 80 && energy >= 0.00005 && energy > 3 * previous
                        && i + fftSize <= left.Length) {
                    var channel = l >= r ? left : right;
                    for (int j = 0; j < fftSize; j++) buffer[j] = channel[i + j] * hann[j];
                    var bins = fft.Forward(buffer);
                    int low = (int)Math.Ceiling(140d * fftSize / CompareAudioTool.SampleRate);
                    int high = (int)(1450d * fftSize / CompareAudioTool.SampleRate);
                    int peak = low;
                    double totalPower = 0;
                    for (int k = 1; k < bins.Length; k++) {
                        totalPower += bins[k].Magnitude * bins[k].Magnitude;
                        if (k >= low && k <= high && bins[k].Magnitude > bins[peak].Magnitude) peak = k;
                    }
                    double magnitude = bins[peak].Magnitude;
                    if (magnitude * magnitude > totalPower * .30) {
                        double a = bins[peak - 1].Magnitude, b = bins[peak + 1].Magnitude;
                        double denominator = a - 2 * magnitude + b;
                        double interpolated = peak + (denominator < 0 ? Math.Clamp(.5 * (a - b) / denominator, -.5, .5) : 0);
                        double hz = interpolated * CompareAudioTool.SampleRate / fftSize;
                        int note = (int)Math.Round(69 + 12 * Math.Log2(hz / 440));
                        int onset = previous < 0.00005 ? i - hop : i;
                        double threshold = Math.Max(.008, Math.Sqrt(energy) * .14);
                        while (onset < i + hop && Math.Abs(channel[onset]) < threshold) onset++;
                        if (onset < i + hop) attacks.Add(new(start + onset * 1000d / CompareAudioTool.SampleRate, note % 12));
                        lastAttack = ms;
                    }
                }
                previous = energy;
            }
            return attacks;
        }

        internal static Proposal Propose(TimeAxis axis, int part, int position, int end,
                IReadOnlyList<(int Start, int End)> neighbors, int[] tempoChanges, double shift, double anchor,
                string method, int? matches = null) {
            int oldAnchor = axis.MsPosToTickPos(anchor), newAnchor = axis.MsPosToTickPos(anchor + shift);
            long delta = (long)newAnchor - oldAnchor;
            long newPosition = position + delta, newEnd = end + delta;
            string status = newPosition < 0 || newEnd > 100_000_000 ? "out_of_range"
                : delta == 0 ? "already_aligned"
                : tempoChanges.Any(t => t > Math.Min(newPosition, position) && t <= Math.Max(newEnd, end)) ? "variable_tempo"
                : neighbors.Any(p => p.Start < newEnd && p.End > newPosition) ? "overlap"
                : "ready";
            return new(status, method, shift, matches, status == "ready" ? new(part, (int)newPosition, position) : null);
        }
    }
}
