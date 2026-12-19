using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BackstagePass.ChartEditor.Model;

/// <summary>
/// Maps ticks of one chart onto another: source tick -> source seconds (source tempo map) -> + shift
/// (source delay - target delay + alignment offset) -> target tick (target tempo map). Results that are
/// within <see cref="SnapTolSec"/> of the target's 1/64 or 1/48 grid are snapped to it, otherwise the exact
/// (rounded) tick is kept.
/// </summary>
public sealed class TimeRemap
{
    readonly TempoMap _from;
    readonly EditChart _to;
    readonly long[] _steps;
    public readonly double ShiftSec;
    public readonly double SnapTolSec;

    public TimeRemap(TempoMap from, EditChart to, double shiftSec, double snapTolSec = 0.003)
    {
        _from = from; _to = to; ShiftSec = shiftSec; SnapTolSec = snapTolSec;
        long r = to.Resolution;
        _steps = new[] { r / 16, r / 12 }.Where(s => s > 0).Distinct().ToArray();
    }

    public double Exact(long tick) => _to.Map.SecToTick(_from.TickToSec(tick) + ShiftSec);

    public long Tick(long tick)
    {
        double t = Exact(tick);
        long r = (long)Math.Round(t);
        if (Math.Abs(t - r) < 0.01) return r; // lands on a tick already (identical maps, integer ratios)
        double sec = _to.Map.TickToSec(t);
        long best = r; double bestErr = double.MaxValue;
        foreach (var st in _steps)
        {
            long g = _to.Snap(t, st);
            double err = Math.Abs(_to.Map.TickToSec(g) - sec);
            if (err < bestErr) { bestErr = err; best = g; }
        }
        return bestErr <= SnapTolSec ? best : r;
    }

    /// <summary>Maps a [tick, tick+len) span; the end is mapped separately so tempo differences are respected.</summary>
    public (long Tick, long Len) Span(long tick, long len)
    {
        long a = Tick(tick);
        if (len <= 0) return (a, 0);
        long b = Tick(tick + len);
        return (a, Math.Max(0, b - a));
    }
}

public static class Align
{
    public struct Result
    {
        public double OffsetSec;
        public double Confidence;     // 0..1
        public int Matched, Total;
        public double Ambiguity;      // second-best peak / best peak (lower is better)
        public string Basis;
        public bool Ok => Total > 0;
        public override string ToString() => !Ok ? "no result" :
            $"{OffsetSec * 1000:+0;-0} ms, confidence {Confidence * 100:0}% ({Matched}/{Total} {Basis}), next-best peak {Ambiguity * 100:0}% of best";
    }

    /// <summary>Chord start times (seconds) of a track.</summary>
    public static List<double> Onsets(EditChart c, Track t)
    {
        var l = new List<double>();
        long last = long.MinValue;
        foreach (var n in t.Notes) if (n.Tick != last) { l.Add(c.Map.TickToSec(n.Tick)); last = n.Tick; }
        return l;
    }

    /// <summary>
    /// Offset that best lines up <paramref name="src"/> onsets with <paramref name="tgt"/> onsets
    /// (src + offset ≈ tgt): a histogram of all pairwise differences within ±maxShift, peak refined by the median.
    /// </summary>
    public static Result ByOnsets(List<double> src, List<double> tgt, double maxShift = 10, double tol = 0.015)
    {
        var res = new Result { Total = Math.Min(src.Count, tgt.Count), Basis = "onsets" };
        if (src.Count < 8 || tgt.Count < 8) { res.Total = 0; return res; }
        const double bin = 0.005;
        int nb = (int)(2 * maxShift / bin) + 1;
        var hist = new int[nb];
        int j0 = 0;
        foreach (var s in src)
        {
            while (j0 < tgt.Count && tgt[j0] < s - maxShift) j0++;
            for (int j = j0; j < tgt.Count && tgt[j] <= s + maxShift; j++)
                hist[(int)Math.Round((tgt[j] - s + maxShift) / bin)]++;
        }
        // smooth over ±1 bin and find the two best separated peaks
        var sm = new double[nb];
        for (int i = 0; i < nb; i++) sm[i] = hist[i] + (i > 0 ? hist[i - 1] : 0) + (i + 1 < nb ? hist[i + 1] : 0);
        int best = 0; for (int i = 1; i < nb; i++) if (sm[i] > sm[best]) best = i;
        double second = 0; for (int i = 0; i < nb; i++) if (Math.Abs(i - best) > 10 && sm[i] > second) second = sm[i];
        double guess = best * bin - maxShift;

        // refine: median of nearest differences around the peak
        var diffs = new List<double>();
        foreach (var s in src)
        {
            double d = Nearest(tgt, s + guess) - s;
            if (Math.Abs(d - guess) <= 0.012) diffs.Add(d);
        }
        if (diffs.Count > 0) { diffs.Sort(); guess = diffs[diffs.Count / 2]; }
        int matched = 0;
        foreach (var s in src) if (Math.Abs(Nearest(tgt, s + guess) - (s + guess)) <= tol) matched++;
        res.OffsetSec = guess; res.Matched = matched;
        res.Confidence = matched / (double)res.Total;
        res.Ambiguity = sm[best] > 0 ? second / sm[best] : 1;
        return res;
    }

    static double Nearest(List<double> sorted, double x)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo < hi) { int m = (lo + hi) >> 1; if (sorted[m] < x) lo = m + 1; else hi = m; }
        double b = sorted[lo];
        if (lo > 0 && Math.Abs(sorted[lo - 1] - x) < Math.Abs(b - x)) b = sorted[lo - 1];
        return b;
    }

    /// <summary>Tries every part both charts have on Expert (falling back to lower difficulties) and returns the most confident result.</summary>
    public static Result ByNotes(EditChart src, EditChart tgt, double baseShiftSec)
    {
        var best = new Result();
        foreach (var inst in new[] { Inst.Drums, Inst.Guitar, Inst.Bass, Inst.Rhythm, Inst.Keys })
            for (int d = 3; d >= 0; d--)
            {
                var a = src.Get(inst, d); var b = tgt.Get(inst, d);
                if (a.Notes.Count < 16 || b.Notes.Count < 16) continue;
                var r = ByOnsets(Onsets(src, a).Select(x => x + baseShiftSec).ToList(), Onsets(tgt, b));
                r.Basis = $"{InstInfo.Names[(int)inst]} {InstInfo.DiffNames[d]} onsets";
                if (r.Ok && (!best.Ok || r.Confidence * (1 - r.Ambiguity) > best.Confidence * (1 - best.Ambiguity))) best = r;
                break; // highest shared difficulty per instrument is enough
            }
        return best;
    }

    /// <summary>Onset strength (positive log-energy change) from a frame energy envelope, normalised to zero mean / unit variance.</summary>
    public static float[] OnsetStrength(float[] energy)
    {
        var o = new float[energy.Length];
        double prev = Math.Log(1e-9 + (energy.Length > 0 ? energy[0] : 0));
        for (int i = 0; i < energy.Length; i++)
        {
            double l = Math.Log(1e-9 + energy[i]);
            o[i] = (float)Math.Max(0, l - prev);
            prev = l;
        }
        double mean = o.Length > 0 ? o.Average(x => (double)x) : 0, var = 0;
        foreach (var x in o) var += (x - mean) * (x - mean);
        double sd = Math.Sqrt(var / Math.Max(1, o.Length));
        for (int i = 0; i < o.Length; i++) o[i] = (float)(sd > 0 ? (o[i] - mean) / sd : 0);
        return o;
    }

    /// <summary>
    /// Cross-correlates two onset-strength envelopes (frames of <paramref name="hopSec"/>) and returns the lag
    /// where src + offset ≈ tgt. Confidence is the normalised correlation at the peak.
    /// </summary>
    public static Result ByEnvelope(float[] srcOnset, float[] tgtOnset, double hopSec, double maxShift = 10)
    {
        var res = new Result { Basis = "audio frames" };
        int maxLag = (int)(maxShift / hopSec);
        if (srcOnset.Length < 100 || tgtOnset.Length < 100) return res;
        var corr = new double[2 * maxLag + 1];
        for (int L = -maxLag; L <= maxLag; L++)
        {
            double sum = 0, ea = 0, eb = 0;
            int i0 = Math.Max(0, -L), i1 = Math.Min(srcOnset.Length, tgtOnset.Length - L);
            for (int i = i0; i < i1; i++) { double a = srcOnset[i], b = tgtOnset[i + L]; sum += a * b; ea += a * a; eb += b * b; }
            corr[L + maxLag] = ea > 0 && eb > 0 ? sum / Math.Sqrt(ea * eb) : 0;
        }
        int best = 0; for (int i = 1; i < corr.Length; i++) if (corr[i] > corr[best]) best = i;
        double second = 0; for (int i = 0; i < corr.Length; i++) if (Math.Abs(i - best) > 5 && corr[i] > second) second = corr[i];
        // parabolic refinement between frames
        double frac = 0;
        if (best > 0 && best < corr.Length - 1)
        {
            double y0 = corr[best - 1], y1 = corr[best], y2 = corr[best + 1], den = y0 - 2 * y1 + y2;
            if (Math.Abs(den) > 1e-12) frac = Math.Clamp(0.5 * (y0 - y2) / den, -0.5, 0.5);
        }
        res.OffsetSec = (best - maxLag + frac) * hopSec;
        res.Confidence = Math.Max(0, corr[best]);
        res.Ambiguity = corr[best] > 0 ? Math.Max(0, second) / corr[best] : 1;
        res.Total = srcOnset.Length; res.Matched = (int)(res.Confidence * res.Total);
        return res;
    }
}

public enum PartMode { Replace, FillMissing }

/// <summary>What to import from a source copy into the open (target) chart.</summary>
public class MergePlan
{
    public EditChart Source;
    public SongOptions SourceOpt = new(), TargetOpt = new();
    public double SourceDelaySec, TargetDelaySec, OffsetSec;
    public readonly bool[,] Parts = new bool[InstInfo.Count, 4];
    public readonly PartMode[] Mode = new PartMode[InstInfo.Count];
    public readonly bool[] Extras = { true, true, true, true, true }; // star power, solos, drum fills/flams
    public bool Sections, TempoMap;
    public double SnapTolSec = 0.003;

    public double ShiftSec => SourceDelaySec - TargetDelaySec + OffsetSec;
}

public static class Merger
{
    public static bool TempoMapsEqual(EditChart a, EditChart b)
    {
        if (a.Tempos.Count != b.Tempos.Count || a.TimeSigs.Count != b.TimeSigs.Count) return false;
        for (int i = 0; i < a.Tempos.Count; i++)
            if (a.Tempos[i].Tick * b.Resolution != b.Tempos[i].Tick * a.Resolution || a.Tempos[i].MilliBpm != b.Tempos[i].MilliBpm) return false;
        return true;
    }

    public static List<string> Preview(EditChart tgt, MergePlan p)
    {
        var l = new List<string>();
        l.Add($"time shift {p.ShiftSec * 1000:+0.#;-0.#;0} ms (source delay {p.SourceDelaySec * 1000:0}, target delay {p.TargetDelaySec * 1000:0}, offset {p.OffsetSec * 1000:+0.#;-0.#;0}); " +
              $"resolution {p.Source.Resolution} -> {tgt.Resolution}; tempo maps {(TempoMapsEqual(p.Source, tgt) ? "identical" : "different")}");
        if (p.TempoMap) l.Add(Math.Abs(p.ShiftSec) > 0.001 ? "tempo map: NOT possible with a non-zero time shift" : $"tempo map: replace ({tgt.Tempos.Count} -> {p.Source.Tempos.Count} tempo changes); existing target notes keep their timing");
        if (p.Sections) l.Add($"sections: replace ({tgt.Sections.Count} -> {p.Source.Sections.Count})");
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 3; d >= 0; d--)
            {
                if (!p.Parts[i, d]) continue;
                int s = p.Source.Tracks[i, d].Notes.Count, t = tgt.Tracks[i, d].Notes.Count;
                string what = p.Mode[i] == PartMode.FillMissing && t > 0 ? $"skip (target already has {t} notes)"
                    : t == 0 ? $"add {s} notes" : $"replace {t} -> {s} notes";
                l.Add($"{InstInfo.Names[i]} {InstInfo.DiffNames[d]}: {what}{(p.Extras[i] ? "" : " (keep target star power/markers)")}");
            }
        return l;
    }

    /// <summary>Applies the plan to <paramref name="tgt"/>. Never touches the source chart. Returns a summary.</summary>
    public static List<string> Apply(EditChart tgt, MergePlan p)
    {
        var log = new List<string>();
        var src = p.Source;
        if (p.TempoMap)
        {
            if (Math.Abs(p.ShiftSec) > 0.001) log.Add("tempo map not imported: it needs a zero time shift");
            else ImportTempoMap(tgt, src, log);
        }
        var remap = new TimeRemap(src.Map, tgt, p.ShiftSec, p.SnapTolSec);
        long srcHopo = p.SourceOpt.HopoThreshold(src.Resolution, false), tgtHopo = p.TargetOpt.HopoThreshold(tgt.Resolution, false);
        long srcCut = p.SourceOpt.SustainCut(src.Resolution, false);
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 0; d < 4; d++)
            {
                if (!p.Parts[i, d]) continue;
                var cur = tgt.Tracks[i, d];
                if (p.Mode[i] == PartMode.FillMissing && cur.Notes.Count > 0) { log.Add($"{InstInfo.Names[i]} {InstInfo.DiffNames[d]}: kept target"); continue; }
                var nt = RemapTrack(src.Tracks[i, d], remap, (Inst)i == Inst.Drums, srcHopo, tgtHopo, srcCut, out int dropped);
                if (!p.Extras[i])
                {
                    nt.StarPower = new List<Phrase>(cur.StarPower);
                    nt.Extra = new List<TickLine>(cur.Extra);
                }
                tgt.Tracks[i, d] = nt;
                log.Add($"{InstInfo.Names[i]} {InstInfo.DiffNames[d]}: {nt.Notes.Count} notes" + (dropped > 0 ? $" ({dropped} before the song start dropped)" : ""));
            }
        if (p.Sections)
        {
            tgt.Sections.Clear();
            foreach (var s in src.Sections) { long t = remap.Tick(s.Tick); if (t >= 0) tgt.Sections.Add(new SectionEv(t, s.Name)); }
            log.Add($"sections: {tgt.Sections.Count}");
        }
        tgt.Normalize();
        return log;
    }

    /// <summary>Re-times every vocal note, phrase and percussion hit (start and end separately).</summary>
    public static void RemapVocals(VocalTrack v, Func<long, long> tick)
    {
        for (int i = 0; i < v.Notes.Count; i++)
        {
            var n = v.Notes[i]; long a = tick(n.Tick), b = n.Len > 0 ? tick(n.End) : a;
            n.Tick = a; n.Len = Math.Max(0, b - a); v.Notes[i] = n;
        }
        for (int i = 0; i < v.Percussion.Count; i++)
        {
            var p = v.Percussion[i]; long a = tick(p.Tick), b = p.Len > 0 ? tick(p.Tick + p.Len) : a;
            v.Percussion[i] = new PercNote(a, Math.Max(0, b - a), p.Hidden);
        }
        foreach (var l in new[] { v.Phrases, v.StarPower })
            for (int i = 0; i < l.Count; i++) { long a = tick(l[i].Tick), b = tick(l[i].End); l[i] = new Phrase(a, Math.Max(0, b - a)); }
        v.Sort();
    }

    static void ImportTempoMap(EditChart tgt, EditChart src, List<string> log)
    {
        var oldMap = tgt.Map;
        double ratio = tgt.Resolution / (double)src.Resolution;
        tgt.Tempos.Clear();
        foreach (var t in src.Tempos) tgt.Tempos.Add(new TempoEv((long)Math.Round(t.Tick * ratio), t.MilliBpm));
        tgt.TimeSigs.Clear();
        foreach (var t in src.TimeSigs) tgt.TimeSigs.Add(new TsEv((long)Math.Round(t.Tick * ratio), t.Num, t.DenExp));
        tgt.Normalize();
        // keep everything already in the target at the same time position
        var keep = new TimeRemap(oldMap, tgt, 0, 0.0005);
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 0; d < 4; d++)
                tgt.Tracks[i, d] = RemapTrack(tgt.Tracks[i, d], keep, (Inst)i == Inst.Drums, -1, -1, 0, out _, keepFlags: true);
        for (int k = 0; k < tgt.Sections.Count; k++) tgt.Sections[k] = new SectionEv(keep.Tick(tgt.Sections[k].Tick), tgt.Sections[k].Name);
        for (int k = 0; k < tgt.EventsExtra.Count; k++) tgt.EventsExtra[k] = new TickLine(keep.Tick(tgt.EventsExtra[k].Tick), tgt.EventsExtra[k].Text);
        RemapVocals(tgt.Vocals, keep.Tick);
        tgt.SyncExtra.RemoveAll(x => x.Text.StartsWith("A ")); // anchors refer to the old tempo map
        log.Add($"tempo map imported ({tgt.Tempos.Count} tempo changes); existing notes re-timed to keep their position");
    }

    /// <summary>Remaps one track. Guitar strum/HOPO/tap results are preserved by recomputing forced flags for the target's HOPO rules.</summary>
    public static Track RemapTrack(Track s, TimeRemap r, bool drums, long srcHopo, long tgtHopo, long srcCut, out int dropped, bool keepFlags = false)
    {
        dropped = 0;
        var t = new Track();
        var desired = new Dictionary<long, NoteStyle>();
        NoteStyle[] styles = !drums && !keepFlags ? NoteTypes.Compute(s, srcHopo) : null;
        for (int i = 0; i < s.Notes.Count; i++)
        {
            var n = s.Notes[i];
            long len = n.Len;
            if (!drums && srcCut > 0 && len <= srcCut) len = 0;
            var (tick, l) = r.Span(n.Tick, len);
            if (tick < 0) { dropped++; continue; }
            var m = n; m.Tick = tick; m.Len = drums ? n.Len : l;
            if (styles != null) { m.Flags &= ~(NoteFlags.Forced | NoteFlags.Tap); desired.TryAdd(tick, styles[i]); }
            t.Notes.Add(m);
        }
        foreach (var p in s.StarPower)
        {
            var (tick, l) = r.Span(p.Tick, p.Len);
            if (tick >= 0) t.StarPower.Add(new Phrase(tick, l));
        }
        foreach (var x in s.Extra)
        {
            long tick = r.Tick(x.Tick);
            if (tick < 0) continue;
            var parts = x.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string text = x.Text;
            if (parts.Length == 3 && parts[0] == "S" && long.TryParse(parts[2], out var sl) && sl > 0)
                text = $"S {parts[1]} {r.Span(x.Tick, sl).Len.ToString(CultureInfo.InvariantCulture)}";
            t.Extra.Add(new TickLine(tick, text));
        }
        t.Sort();
        if (styles != null) NoteTypes.Apply(t, desired, tgtHopo);
        return t;
    }
}
