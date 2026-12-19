using System;
using System.Collections.Generic;

namespace BackstagePass.ChartEditor.Model;

/// <summary>
/// Monophonic pitch tracking (YIN) for the vocal pitch guide. Input is mono PCM at a low sample rate
/// (about 11-12 kHz is plenty for singing); output is one MIDI pitch (fractional) per hop, NaN where
/// nothing clear is sung.
/// </summary>
public static class PitchTrack
{
    public const double Hop = 0.01;

    public static float[] Detect(float[] x, int rate, Func<bool> cancelled = null)
    {
        int w = Math.Max(64, (int)(rate * 0.035));
        int tauMin = Math.Max(2, rate / 1100), tauMax = Math.Min(w - 1, rate / 62);
        int hop = Math.Max(1, (int)Math.Round(rate * Hop));
        int frames = Math.Max(0, (x.Length - w - tauMax) / hop);
        var res = new float[Math.Max(0, frames)];

        // silence gate relative to the loud parts of the track
        double global = 0; int gn = 0;
        for (int i = 0; i < x.Length; i += 7) { global += x[i] * (double)x[i]; gn++; }
        double gate = gn > 0 ? Math.Sqrt(global / gn) * 0.25 : 0;

        var d = new double[tauMax + 1];
        for (int k = 0; k < frames; k++)
        {
            if ((k & 255) == 0 && cancelled != null && cancelled()) return null;
            int s = k * hop;
            double e = 0;
            for (int j = 0; j < w; j += 2) e += x[s + j] * (double)x[s + j];
            if (Math.Sqrt(e / (w / 2)) < gate) { res[k] = float.NaN; continue; }

            // difference function (every other sample: plenty for an editor guide)
            for (int tau = 1; tau <= tauMax; tau++)
            {
                double sum = 0;
                for (int j = 0; j < w; j += 2) { double v = x[s + j] - x[s + j + tau]; sum += v * v; }
                d[tau] = sum;
            }
            // cumulative mean normalised difference
            double run = 0; int best = -1;
            d[0] = 1;
            for (int tau = 1; tau <= tauMax; tau++)
            {
                run += d[tau];
                d[tau] = run > 0 ? d[tau] * tau / run : 1;
            }
            for (int tau = tauMin; tau < tauMax; tau++)
            {
                if (d[tau] < 0.15)
                {
                    while (tau + 1 < tauMax && d[tau + 1] < d[tau]) tau++;
                    best = tau; break;
                }
            }
            if (best < 0) { res[k] = float.NaN; continue; }
            double t = best;
            double a = d[best - 1], b = d[best], c = d[best + 1], den = a - 2 * b + c;
            if (Math.Abs(den) > 1e-12) t += 0.5 * (a - c) / den;
            double f0 = rate / t;
            double midi = 69 + 12 * Math.Log2(f0 / 440.0);
            res[k] = midi >= 30 && midi <= 90 ? (float)midi : float.NaN;
        }
        return res;
    }

    /// <summary>Median detected pitch over [sec0, sec1), rounded to a semitone; null if too little is voiced.</summary>
    public static int? MedianPitch(float[] guide, double sec0, double sec1)
    {
        if (guide == null) return null;
        int a = Math.Max(0, (int)(sec0 / Hop)), b = Math.Min(guide.Length, (int)Math.Ceiling(sec1 / Hop));
        // skip the attack: the first 30% of a note (or 40 ms) is often a scoop
        int skip = Math.Min((b - a) * 3 / 10, 4);
        var l = new List<float>();
        for (int i = a + skip; i < b; i++) if (!float.IsNaN(guide[i])) l.Add(guide[i]);
        if (l.Count < Math.Max(2, (b - a - skip) / 3)) return null;
        l.Sort();
        float m = l[l.Count / 2];
        // octave errors: fold toward the median of the whole voiced part
        return Math.Clamp((int)Math.Round(m), VocalNote.MinPitch, VocalNote.MaxPitch);
    }
}
