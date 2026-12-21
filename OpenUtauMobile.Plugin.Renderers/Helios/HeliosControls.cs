using System;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Classic.Helios;

/// <summary>把工程曲线采样到乐句输出帧，音高单位为音分。</summary>

internal readonly record struct HeliosControls(double Pitch, double Natural = 35, double Legato = 65,
        double Articulation = 75, double Tension = 0, double Breath = 0, double Voicing = 100,
        double Gender = 0, double Opening = 50, double Growl = 0, double Prediction = 55) {
    public const string Nat = "nat", Leg = "leg", Art = "art", Neural = "ntr";

    public static HeliosControls[] SamplePhrase(RenderPhrase phrase, int frames) {
        float[]? Curve(string name) => phrase.curves.FirstOrDefault(c => c.Item1 == name)?.Item2;
        var natural = Curve(Nat);
        var opening = Curve("opec");
        var legato = Curve(Leg);
        var articulation = Curve(Art);
        var neural = Curve(Neural);
        var growl = Curve(Ustx.GRWC);
        var result = new HeliosControls[frames];
        for (int j = 0; j < frames; j++) {
            double timeMs = phrase.positionMs - phrase.leadingMs + (j + 0.5) * HeliosEngine.FrameMs;
            double tick = phrase.timeAxis.MsPosToNonExactTickPos(timeMs);
            double x = (tick - (phrase.position - phrase.leading)) / 5;
            double Read(float[]? curve, double def = 0) =>
                curve == null || curve.Length == 0 ? def : HeliosSource.Sample(curve, x);
            double pitch = Read(phrase.pitches, 6000);
            double deviation = Math.Abs(pitch - Read(phrase.pitchesBeforeDeviation, pitch));
            double strength = Read(natural, 35) * Math.Clamp(1 - deviation / 12, 0, 1);
            result[j] = new HeliosControls(
                pitch, strength, Read(legato, 65), Read(articulation, 75),
                Read(phrase.tension), Read(phrase.breathiness), Read(phrase.voicing, 100),
                Read(phrase.gender), Read(opening, 50), Read(growl), Read(neural, 55));
        }
        return result;
    }
}
