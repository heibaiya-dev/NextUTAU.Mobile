using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Assistant {
    /// <summary>Where a transcription should land once it finishes.</summary>
    public enum TranscribeTarget {
        /// <summary>Create a fresh track named after the audio file.</summary>
        NewTrack,
        /// <summary>Append to the selected voice part's track.</summary>
        SelectedTrack,
        /// <summary>Create a new part on the selected track.</summary>
        NewPartOnSelectedTrack,
    }

    public sealed record AssistantTranscribeRequest {
        public string AudioPath { get; init; } = string.Empty;
        /// <summary>Seconds to add to every note position.</summary>
        public double OffsetSeconds { get; init; }
        /// <summary>Reject notes shorter than this after slicing.</summary>
        public double MinNoteMs { get; init; } = 80;
        /// <summary>Pitch jump (semitones) that forces a new note.</summary>
        public double SplitSemitones { get; init; } = 0.7;
        /// <summary>Shortest silence (ms) between two notes.</summary>
        public double MinGapMs { get; init; } = 40;
        /// <summary>Snap note starts and durations to the grid.</summary>
        public bool Quantize { get; init; } = true;
        /// <summary>Grid resolution as a fraction of a beat denominator, e.g. 16 = 1/16.</summary>
        public int QuantizeDivisor { get; init; } = 16;
        /// <summary>Lyric written into every generated note before the user edits it.</summary>
        public string DefaultLyric { get; init; } = "a";
        public TranscribeTarget Target { get; init; } = TranscribeTarget.NewTrack;
        /// <summary>0 keeps the pitch curve straight; &gt;0 traces the detected f0 onto pitch points.</summary>
        public double PitchCurveAmount { get; init; } = 0.0;
        /// <summary>
        /// 修正相邻音符之间的八度误判：仅当两音相差 12±0.75 半音、且谐波能量多数窗口支持时，
        /// 才把后一个音符挪 12 个半音。真正的八度大跳不会被改。默认开启，给用户留退路。
        /// Correct clear octave errors between neighbouring notes; see OctaveJumpFixer.
        /// </summary>
        public bool FixOctaveJumps { get; init; } = true;
    }

    public sealed record AssistantTranscribedNote(
        int Position,
        int Duration,
        int Tone,
        double Confidence);

    public sealed record AssistantTranscribeResult(
        bool Ok,
        string Summary,
        IReadOnlyList<AssistantTranscribedNote> Notes,
        string? Detail = null) {
        public Transcribe.RmvpeFrameTrack? PitchTrack { get; init; }
    }

    /// <summary>
    /// Audio to notes. NEXTUTAU uses a locally installed RMVPE model for pitch tracking and
    /// its own segmentation on top; no lyric model is involved.
    /// </summary>
    public interface IAssistantTranscriber {
        bool IsAvailable { get; }
        string Algorithm { get; }

        System.Threading.Tasks.Task<AssistantTranscribeResult> RunAsync(
            AssistantTranscribeRequest request,
            IProgress<double>? progress,
            System.Threading.CancellationToken cancellationToken);
    }
}
