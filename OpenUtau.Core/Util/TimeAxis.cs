using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public class TimeAxis {
        class TimeSigSegment {
            public int barPos;
            public int barEnd = int.MaxValue;
            public int tickPos;
            public int tickEnd = int.MaxValue;

            public int beatPerBar;
            public int beatUnit;

            public int ticksPerBar;
            public int ticksPerBeat;
        }

        class TempoSegment {
            public int tickPos;
            public int tickEnd = int.MaxValue;

            public double bpm;
            public int beatPerBar;
            public int beatUnit;

            public double msPos;
            public double msEnd = double.MaxValue;
            public double msPerTick;
            public double ticksPerMs;

            public int Ticks => tickEnd - tickPos;
        }

        const double DefaultBpm = 120.0;
        const int DefaultBeatPerBar = 4;
        const int DefaultBeatUnit = 4;

        /// <summary>构造完成后只读。整组发布，音素器和渲染快照可以安全共享上一个版本。</summary>
        private sealed record Segments(List<TimeSigSegment> Signatures, List<TempoSegment> Tempos);
        private static readonly Segments Empty = new([], []);
        private volatile Segments segments = Empty;

        public long Timestamp { get; private set; }

        /// <summary>
        /// A bpm is only usable if it can be divided by. Zero, NaN or infinity turns
        /// msPerTick into infinity or NaN, which then poisons msPos of every following
        /// segment and every ms value derived from them.
        /// </summary>
        static bool IsValidBpm(double bpm) {
            return double.IsFinite(bpm) && bpm > 0;
        }

        public void BuildSegments(UProject project) {
            Timestamp = DateTime.Now.ToFileTimeUtc();
            List<TimeSigSegment> timeSigSegments = new(Math.Max(1, project.timeSignatures.Count));
            for (var i = 0; i < project.timeSignatures.Count; ++i) {
                var timesig = project.timeSignatures[i];
                var posTick = 0;
                if (i > 0) {
                    var lastBarPos = project.timeSignatures[i - 1].barPosition;
                    posTick = timeSigSegments[^1].tickPos
                        + timeSigSegments[^1].ticksPerBar * (timesig.barPosition - lastBarPos);
                } else {
                    if(timesig.barPosition != 0) {
                        throw new Exception("First time signature must be at bar 0.");
                    }
                }
                // A non-positive beat unit divides by zero here, and a non-positive
                // beat per bar makes ticksPerBar zero, which divides by zero later.
                var beatPerBar = timesig.beatPerBar > 0 ? timesig.beatPerBar : DefaultBeatPerBar;
                var beatUnit = timesig.beatUnit > 0 ? timesig.beatUnit : DefaultBeatUnit;
                timeSigSegments.Add(new TimeSigSegment {
                    barPos = timesig.barPosition,
                    tickPos = posTick,
                    beatPerBar = beatPerBar,
                    beatUnit = beatUnit,
                    ticksPerBar = project.resolution * 4 * beatPerBar / beatUnit,
                    ticksPerBeat = project.resolution * 4 / beatUnit,
                });
            }
            if (timeSigSegments.Count == 0) {
                // Without this a project with no time signature leaves every bar/beat
                // lookup with nothing to return, and leaves tempoSegments empty too.
                timeSigSegments.Add(new TimeSigSegment {
                    barPos = 0,
                    tickPos = 0,
                    beatPerBar = DefaultBeatPerBar,
                    beatUnit = DefaultBeatUnit,
                    ticksPerBar = project.resolution * 4 * DefaultBeatPerBar / DefaultBeatUnit,
                    ticksPerBeat = project.resolution * 4 / DefaultBeatUnit,
                });
            }
            for (var i = 0; i < timeSigSegments.Count - 1; ++i) {
                timeSigSegments[i].barEnd = timeSigSegments[i + 1].barPos;
                timeSigSegments[i].tickEnd = timeSigSegments[i + 1].tickPos;
            }

            // 工程校验通常已排序。对直接传入的乱序变速点稳定排序，保持同 tick 后写覆盖。
            List<UTempo> tempos = project.tempos;
            if (tempos.Count > 0 && tempos[0].position != 0)
            {
                throw new Exception("First tempo must be at tick 0.");
            }
            for (int i = 1; i < tempos.Count; i++)
            {
                if (tempos[i].position >= tempos[i - 1].position) continue;
                tempos = [.. tempos.OrderBy(t => t.position)];
                break;
            }
            // 线性合并拍号和速度，避免每个速度点从头搜索、在列表中间插入。
            List<TempoSegment> tempoSegments = new(timeSigSegments.Count + tempos.Count);
            int cursor = 0;
            for (int i = 0; i < timeSigSegments.Count; i++)
            {
                TimeSigSegment sig = timeSigSegments[i];
                TempoSegment current = new()
                {
                    tickPos = sig.tickPos,
                    beatPerBar = sig.beatPerBar,
                    beatUnit = sig.beatUnit,
                };
                tempoSegments.Add(current);
                while (cursor < tempos.Count)
                {
                    UTempo tempo = tempos[cursor];
                    if (tempo.position != sig.tickPos && i + 1 < timeSigSegments.Count && tempo.position >= sig.tickEnd) break;
                    if (tempo.position != current.tickPos)
                    {
                        current = new TempoSegment
                        {
                            tickPos = tempo.position,
                            beatPerBar = sig.beatPerBar,
                            beatUnit = sig.beatUnit,
                        };
                        tempoSegments.Add(current);
                    }
                    current.bpm = tempo.bpm;
                    cursor++;
                }
            }
            if (!IsValidBpm(tempoSegments[0].bpm)) {
                // No tempo at tick 0, or one that cannot be divided by. Everything
                // after inherits from here, so this segment must be valid.
                tempoSegments[0].bpm = DefaultBpm;
            }
            for (var i = 0; i < tempoSegments.Count - 1; ++i) {
                if (!IsValidBpm(tempoSegments[i + 1].bpm)) {
                    tempoSegments[i + 1].bpm = tempoSegments[i].bpm;
                }
                tempoSegments[i].tickEnd = tempoSegments[i + 1].tickPos;
            }
            for (var i = 0; i < tempoSegments.Count; ++i) {
                tempoSegments[i].msPerTick = 60.0 * 1000.0 / (tempoSegments[i].bpm * project.resolution);
                tempoSegments[i].ticksPerMs = tempoSegments[i].bpm * project.resolution / (60.0 * 1000.0);
                if (i > 0) {
                    tempoSegments[i].msPos = tempoSegments[i - 1].msPos + tempoSegments[i - 1].Ticks * tempoSegments[i - 1].msPerTick;
                    tempoSegments[i - 1].msEnd = tempoSegments[i].msPos;
                }
            }
            segments = new Segments(timeSigSegments, tempoSegments);
        }

        /// <summary>
        /// Finds the tempo segment containing a tick. Never throws: a tick past the
        /// last segment, or a NaN one, is clamped instead. These lookups run on the
        /// render thread, where an exception takes the whole app down.
        /// </summary>
        TempoSegment TempoSegmentAtTick(double tick) {
            List<TempoSegment> tempoSegments = segments.Tempos;
            // 音高曲线逐点查表。变速点属于后一段，NaN 和超出末尾的坐标仍取最后一段。
            int lo = 0, hi = tempoSegments.Count - 1;
            while (lo < hi) {
                int mid = lo + ((hi - lo) >> 1);
                var segment = tempoSegments[mid];
                if (tick == segment.tickPos || tick < segment.tickEnd) hi = mid;
                else lo = mid + 1;
            }
            return tempoSegments[lo];
        }

        /// <summary>
        /// Ms counterpart of <see cref="TempoSegmentAtTick"/>. Also never throws.
        /// </summary>
        TempoSegment TempoSegmentAtMsPos(double ms) {
            List<TempoSegment> tempoSegments = segments.Tempos;
            int lo = 0, hi = tempoSegments.Count - 1;
            while (lo < hi) {
                int mid = lo + ((hi - lo) >> 1);
                var segment = tempoSegments[mid];
                if (ms == segment.msPos || ms < segment.msEnd) hi = mid;
                else lo = mid + 1;
            }
            return tempoSegments[lo];
        }

        TimeSigSegment TimeSigSegmentAtTick(int tick) {
            List<TimeSigSegment> signatures = segments.Signatures;
            int lo = 0, hi = signatures.Count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                TimeSigSegment segment = signatures[mid];
                if (segment.tickPos == tick || segment.tickEnd > tick) hi = mid;
                else lo = mid + 1;
            }
            return signatures[lo];
        }

        TimeSigSegment TimeSigSegmentAtBar(int bar) {
            List<TimeSigSegment> signatures = segments.Signatures;
            int lo = 0, hi = signatures.Count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                TimeSigSegment segment = signatures[mid];
                if (segment.barPos == bar || segment.barEnd > bar) hi = mid;
                else lo = mid + 1;
            }
            return signatures[lo];
        }

        public double GetBpmAtTick(int tick) {
            var segment = TempoSegmentAtTick(tick);
            return segment.bpm;
        }

        public double TickPosToMsPos(double tick) {
            var segment = TempoSegmentAtTick(tick);
            return segment.msPos + segment.msPerTick * (tick - segment.tickPos);
        }

        public double MsPosToNonExactTickPos(double ms) {
            var segment = TempoSegmentAtMsPos(ms);
            double tickPos = segment.tickPos + (ms - segment.msPos) * segment.ticksPerMs;
            return tickPos;
        }

        public int MsPosToTickPos(double ms) {
            var segment = TempoSegmentAtMsPos(ms);
            double tickPos = segment.tickPos + (ms - segment.msPos) * segment.ticksPerMs;
            if (!double.IsFinite(tickPos)) {
                // Casting NaN or infinity saturates silently, which hides the bad
                // value. Fall back to the segment start instead.
                return segment.tickPos;
            }
            return (int)Math.Round(Math.Clamp(tickPos, int.MinValue, int.MaxValue));
        }

        /// <summary>将等间隔音频帧映射到工程 tick，保留逐帧换算的取整顺序。只在起点二分一次。</summary>
        public void SampleMsToTickPos(double startMs, double stepMs, Span<int> destination)
        {
            if (destination.IsEmpty) return;
            List<TempoSegment> tempos = segments.Tempos;
            if (tempos.Count == 0)
            {
                destination.Clear();
                return;
            }
            if (stepMs < 0 || !double.IsFinite(startMs) || !double.IsFinite(stepMs))
            {
                for (int i = 0; i < destination.Length; i++) destination[i] = MsPosToTickPos(startMs + i * stepMs);
                return;
            }
            int lo = 0, hi = tempos.Count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                TempoSegment candidate = tempos[mid];
                if (startMs == candidate.msPos || startMs < candidate.msEnd) hi = mid;
                else lo = mid + 1;
            }
            TempoSegment current = tempos[lo];
            for (int i = 0; i < destination.Length; i++)
            {
                double ms = startMs + i * stepMs;
                while (lo + 1 < tempos.Count && ms != current.msPos && ms >= current.msEnd)
                    current = tempos[++lo];
                double tick = current.tickPos + (ms - current.msPos) * current.ticksPerMs;
                destination[i] = double.IsFinite(tick)
                    ? (int)Math.Round(Math.Clamp(tick, int.MinValue, int.MaxValue)) : current.tickPos;
            }
        }

        public int TicksBetweenMsPos(double msPos, double msEnd) {
            return MsPosToTickPos(msEnd) - MsPosToTickPos(msPos);
        }

        public double MsBetweenTickPos(double tickPos, double tickEnd) {
            return TickPosToMsPos(tickEnd) - TickPosToMsPos(tickPos);
        }

        /// <summary>
        /// Convert ms duration to tick at a given reference tick position
        /// </summary>
        /// <param name="durationMs">Duration in ms, positive value means starting from refTickPos, negative value means ending at refTickPos</param>
        /// <param name="refTickPos">Reference tick position</param>
        /// <returns>Duration in ticks</returns>
        public int MsToTickAt(double offsetMs, int refTickPos) {
            double origin = TickPosToMsPos(refTickPos);
            return TicksBetweenMsPos(origin, origin + offsetMs);
        }

        public void TickPosToBarBeat(int tick, out int bar, out int beat, out int remainingTicks) {
            var segment = TimeSigSegmentAtTick(tick);
            bar = segment.barPos + (tick - segment.tickPos) / segment.ticksPerBar;
            int tickInBar = tick - segment.tickPos - segment.ticksPerBar * (bar - segment.barPos);
            beat = tickInBar / segment.ticksPerBeat;
            remainingTicks = tickInBar - beat * segment.ticksPerBeat;
        }

        public int BarBeatToTickPos(int bar, int beat) {
            var segment = TimeSigSegmentAtBar(bar);
            return segment.tickPos + segment.ticksPerBar * (bar - segment.barPos) + segment.ticksPerBeat * beat;
        }

        public void NextBarBeat(int bar, int beat, out int nextBar, out int nextBeat) {
            nextBar = bar;
            nextBeat = beat + 1;
            var segment = TimeSigSegmentAtBar(bar);
            if (nextBeat >= segment.beatPerBar) {
                nextBar++;
                nextBeat = 0;
            }
        }

        public UTempo[] TemposBetweenTicks(int start, int end) {
            // 每个音素都要查询带先行和不带先行的两个范围。只分配返回值。
            List<TempoSegment> tempos = segments.Tempos;
            int lo = 0, hi = tempos.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (tempos[mid].tickEnd <= start) lo = mid + 1;
                else hi = mid;
            }
            int stop = lo;
            while (stop < tempos.Count && tempos[stop].tickPos < end) stop++;
            if (lo == stop)
            {
                return [new UTempo(start, TempoSegmentAtTick(start).bpm)];
            }
            UTempo[] result = new UTempo[stop - lo];
            for (int i = lo; i < stop; i++)
            {
                TempoSegment segment = tempos[i];
                result[i - lo] = new UTempo(segment.tickPos, segment.bpm);
            }
            return result;
        }

        public UTimeSignature TimeSignatureAtTick(int tick) {
            var segment = TimeSigSegmentAtTick(tick);
            return new UTimeSignature {
                barPosition = segment.barPos,
                beatPerBar = segment.beatPerBar,
                beatUnit = segment.beatUnit,
            };
        }

        public UTimeSignature TimeSignatureAtBar(int bar) {
            var segment = TimeSigSegmentAtBar(bar);
            return new UTimeSignature {
                barPosition = segment.barPos,
                beatPerBar = segment.beatPerBar,
                beatUnit = segment.beatUnit,
            };
        }

        public TimeAxis Clone() {
            return new TimeAxis { segments = this.segments };
        }
    }
}
