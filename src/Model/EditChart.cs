using System;
using System.Collections.Generic;

namespace BackstagePass.ChartEditor.Model;

// Editor-side representation of a Clone Hero .chart file. Everything is in ticks.
// Unknown content (other sections, solo/flam/fill markers, lyrics...) is kept verbatim so
// that loading and re-saving a chart never silently drops data the editor does not model.

public enum Inst { Guitar = 0, Bass = 1, Rhythm = 2, Keys = 3, Drums = 4 }

public static class InstInfo
{
    public const int Count = 5;
    public static readonly string[] Suffix = { "Single", "DoubleBass", "DoubleRhythm", "Keyboard", "Drums" };
    public static readonly string[] Names = { "Guitar", "Bass", "Rhythm", "Keys", "Drums" };
    public static readonly string[] DiffNames = { "Easy", "Medium", "Hard", "Expert" };
    public static bool IsDrums(Inst i) => i == Inst.Drums;
}

[Flags]
public enum NoteFlags : byte
{
    None = 0,
    Forced = 1,     // guitar: N 5 (flips natural strum/HOPO state of the chord)
    Tap = 2,        // guitar: N 6
    Cymbal = 4,     // drums: N 66/67/68 on yellow/blue/green
    DoubleKick = 8, // drums: N 32 (expert+ kick)
}

/// <summary>
/// One gem. Guitar lanes: 0 = open, 1..5 = green..orange. Drum lanes: 0 = kick, 1 = red,
/// 2 = yellow, 3 = blue, 4 = green (4-lane) / orange (5-lane), 5 = green (5-lane only).
/// </summary>
public struct Note
{
    public long Tick;
    public long Len;
    public int Lane;
    public NoteFlags Flags;

    public Note(long tick, int lane, long len = 0, NoteFlags flags = NoteFlags.None) { Tick = tick; Lane = lane; Len = len; Flags = flags; }
    public bool Has(NoteFlags f) => (Flags & f) != 0;
}

public struct Phrase { public long Tick, Len; public Phrase(long t, long l) { Tick = t; Len = l; } public long End => Tick + Len; }
public struct TickLine { public long Tick; public string Text; public TickLine(long t, string s) { Tick = t; Text = s; } }
public struct TempoEv { public long Tick; public long MilliBpm; public TempoEv(long t, long m) { Tick = t; MilliBpm = m; } public double Bpm => MilliBpm / 1000.0; }
public struct TsEv { public long Tick; public int Num, DenExp; public TsEv(long t, int n, int d) { Tick = t; Num = n; DenExp = d; } public int Den => 1 << DenExp; }
public struct SectionEv { public long Tick; public string Name; public SectionEv(long t, string n) { Tick = t; Name = n; } }

public class Track
{
    public List<Note> Notes = new();      // sorted by Tick then Lane, (Tick, Lane) unique
    public List<Phrase> StarPower = new(); // S 2
    public List<TickLine> Extra = new();   // preserved, unedited lines (E solo, N 109, S 64, ...)

    public bool IsEmpty => Notes.Count == 0 && StarPower.Count == 0 && Extra.Count == 0;

    public Track Clone() => new Track { Notes = new List<Note>(Notes), StarPower = new List<Phrase>(StarPower), Extra = new List<TickLine>(Extra) };

    public void Sort()
    {
        Notes.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));
        // Merge duplicate gems at the same tick/lane (longest sustain, union of flags).
        for (int i = Notes.Count - 1; i > 0; i--)
        {
            var a = Notes[i - 1]; var b = Notes[i];
            if (a.Tick != b.Tick || a.Lane != b.Lane) continue;
            a.Len = Math.Max(a.Len, b.Len); a.Flags |= b.Flags;
            Notes[i - 1] = a; Notes.RemoveAt(i);
        }
        StarPower.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        StableSortByTick(Extra);
    }

    /// <summary>Index of the first note with Tick >= tick.</summary>
    public int LowerBound(long tick)
    {
        int lo = 0, hi = Notes.Count;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (Notes[mid].Tick < tick) lo = mid + 1; else hi = mid; }
        return lo;
    }

    public int Find(long tick, int lane)
    {
        for (int i = LowerBound(tick); i < Notes.Count && Notes[i].Tick == tick; i++)
            if (Notes[i].Lane == lane) return i;
        return -1;
    }

    /// <summary>Inserts or replaces the note at (Tick, Lane), keeping order.</summary>
    public void Put(Note n)
    {
        int i = LowerBound(n.Tick);
        while (i < Notes.Count && Notes[i].Tick == n.Tick && Notes[i].Lane < n.Lane) i++;
        if (i < Notes.Count && Notes[i].Tick == n.Tick && Notes[i].Lane == n.Lane) Notes[i] = n;
        else Notes.Insert(i, n);
    }

    public bool Remove(long tick, int lane)
    {
        int i = Find(tick, lane);
        if (i < 0) return false;
        Notes.RemoveAt(i);
        return true;
    }

    public int PhraseAt(long tick)
    {
        for (int i = 0; i < StarPower.Count; i++)
            if (tick >= StarPower[i].Tick && tick < Math.Max(StarPower[i].End, StarPower[i].Tick + 1)) return i;
        return -1;
    }

    internal static void StableSortByTick(List<TickLine> l)
    {
        var idx = new List<(TickLine L, int I)>(l.Count);
        for (int i = 0; i < l.Count; i++) idx.Add((l[i], i));
        idx.Sort((a, b) => a.L.Tick != b.L.Tick ? a.L.Tick.CompareTo(b.L.Tick) : a.I.CompareTo(b.I));
        for (int i = 0; i < l.Count; i++) l[i] = idx[i].L;
    }
}

public class EditChart
{
    public long Resolution = 192;
    /// <summary>[Song] key/value pairs in file order (values verbatim, including quotes).</summary>
    public List<KeyValuePair<string, string>> SongProps = new();
    public List<TempoEv> Tempos = new();
    public List<TsEv> TimeSigs = new();
    public List<SectionEv> Sections = new();
    public List<TickLine> SyncExtra = new();   // anchors (A) and anything unknown in [SyncTrack]
    public List<TickLine> EventsExtra = new(); // other global events (lyrics and phrase markers live in Vocals)
    public readonly Track[,] Tracks = new Track[InstInfo.Count, 4];
    /// <summary>PART VOCALS (from notes.mid) or the [Events] lyrics and phrases (from notes.chart).</summary>
    public VocalTrack Vocals = new();
    public List<(string Name, List<string> Lines)> UnknownSections = new();
    /// <summary>Notes about data that could not be kept when importing (e.g. MIDI vocals).</summary>
    public List<string> ImportWarnings = new();
    /// <summary>Set when the chart was imported from notes.mid: allows writing it back without losing other tracks.</summary>
    public MidiOrigin Origin;

    public TempoMap Map { get; private set; }

    public EditChart()
    {
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 0; d < 4; d++) Tracks[i, d] = new Track();
    }

    public Track Get(Inst i, int diff) => Tracks[(int)i, diff];

    public static EditChart CreateNew(long resolution = 192, double bpm = 120)
    {
        var c = new EditChart { Resolution = resolution };
        c.Tempos.Add(new TempoEv(0, (long)Math.Round(bpm * 1000)));
        c.TimeSigs.Add(new TsEv(0, 4, 2));
        c.Normalize();
        return c;
    }

    public void Normalize()
    {
        Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        DedupeByTick(Tempos, t => t.Tick);
        if (Tempos.Count == 0 || Tempos[0].Tick != 0) Tempos.Insert(0, new TempoEv(0, Tempos.Count > 0 ? Tempos[0].MilliBpm : 120000));
        TimeSigs.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        DedupeByTick(TimeSigs, t => t.Tick);
        if (TimeSigs.Count == 0 || TimeSigs[0].Tick != 0) TimeSigs.Insert(0, new TsEv(0, 4, 2));
        Sections.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        Track.StableSortByTick(SyncExtra);
        Track.StableSortByTick(EventsExtra);
        foreach (var t in Tracks) t.Sort();
        Vocals.Sort();
        RebuildTempoMap();
    }

    static void DedupeByTick<T>(List<T> l, Func<T, long> tick)
    {
        // keep the last event at a given tick
        for (int i = l.Count - 2; i >= 0; i--)
            if (tick(l[i]) == tick(l[i + 1])) l.RemoveAt(i);
    }

    public void RebuildTempoMap() => Map = new TempoMap(Resolution, Tempos);

    public long LastTick()
    {
        long last = 0;
        foreach (var t in Tracks)
        {
            if (t.Notes.Count > 0) foreach (var n in t.Notes) last = Math.Max(last, n.Tick + n.Len);
            foreach (var p in t.StarPower) last = Math.Max(last, p.End);
        }
        foreach (var s in Sections) last = Math.Max(last, s.Tick);
        last = Math.Max(last, Vocals.LastTick());
        foreach (var x in Tempos) last = Math.Max(last, x.Tick);
        return last;
    }

    // ---- time signature helpers ----

    public TsEv TimeSigAt(long tick)
    {
        var r = TimeSigs[0];
        foreach (var t in TimeSigs) { if (t.Tick <= tick) r = t; else break; }
        return r;
    }

    public long BeatTicks(TsEv ts) => Math.Max(1, Resolution * 4 / ts.Den);
    public long MeasureTicks(TsEv ts) => BeatTicks(ts) * Math.Max(1, ts.Num);

    /// <summary>Snaps a tick to a grid of <paramref name="step"/> ticks anchored at the governing time signature.</summary>
    public long Snap(double tick, long step)
    {
        if (tick < 0) tick = 0;
        if (step <= 1) return (long)Math.Round(tick);
        var ts = TimeSigAt((long)tick);
        double rel = tick - ts.Tick;
        long snapped = ts.Tick + (long)Math.Round(rel / step) * step;
        return Math.Max(0, snapped);
    }

    /// <summary>1-based measure number and beat (fractional) for display.</summary>
    public (int Measure, double Beat) MeasureBeat(long tick)
    {
        int measure = 1;
        for (int i = 0; i < TimeSigs.Count; i++)
        {
            var ts = TimeSigs[i];
            long end = i + 1 < TimeSigs.Count ? TimeSigs[i + 1].Tick : long.MaxValue;
            long mt = MeasureTicks(ts);
            if (tick < end)
            {
                long rel = tick - ts.Tick;
                return (measure + (int)(rel / mt), 1 + (rel % mt) / (double)BeatTicks(ts));
            }
            measure += (int)((end - ts.Tick + mt - 1) / mt);
        }
        return (measure, 1);
    }
}

/// <summary>Tick &lt;-&gt; seconds conversion for a tempo list.</summary>
public class TempoMap
{
    readonly long _res;
    readonly long[] _ticks;
    readonly double[] _secs;
    readonly double[] _secPerTick;

    public TempoMap(long resolution, List<TempoEv> tempos)
    {
        _res = Math.Max(1, resolution);
        int n = Math.Max(1, tempos.Count);
        _ticks = new long[n]; _secs = new double[n]; _secPerTick = new double[n];
        if (tempos.Count == 0) { _secPerTick[0] = 60.0 / 120 / _res; return; }
        for (int i = 0; i < tempos.Count; i++)
        {
            _ticks[i] = tempos[i].Tick;
            _secPerTick[i] = 60.0 / (Math.Max(1, tempos[i].MilliBpm) / 1000.0) / _res;
            if (i > 0) _secs[i] = _secs[i - 1] + (_ticks[i] - _ticks[i - 1]) * _secPerTick[i - 1];
        }
    }

    int IndexForTick(double tick)
    {
        int lo = 0, hi = _ticks.Length - 1;
        while (lo < hi) { int mid = (lo + hi + 1) >> 1; if (_ticks[mid] <= tick) lo = mid; else hi = mid - 1; }
        return lo;
    }

    int IndexForSec(double sec)
    {
        int lo = 0, hi = _secs.Length - 1;
        while (lo < hi) { int mid = (lo + hi + 1) >> 1; if (_secs[mid] <= sec) lo = mid; else hi = mid - 1; }
        return lo;
    }

    public double TickToSec(double tick)
    {
        int i = IndexForTick(tick);
        return _secs[i] + (tick - _ticks[i]) * _secPerTick[i];
    }

    public double SecToTick(double sec)
    {
        int i = IndexForSec(sec);
        return _ticks[i] + (sec - _secs[i]) / _secPerTick[i];
    }
}
