using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BackstagePass.Charts;

namespace BackstagePass.ChartEditor.Model;

/// <summary>
/// Converts a notes.mid (parsed by the loader's MidiReader) to the editor model, translating MIDI
/// force-HOPO/strum ranges into .chart flip flags so the saved .chart plays identically.
/// </summary>
public static class MidiImport
{
    public static EditChart Load(string path, IDictionary<string, string> ini)
    {
        var bytes = File.ReadAllBytes(path);
        var m = MidiReader.Read(path);
        var c = Convert(m, SongOptions.FromIni(ini));
        c.SongProps = ChartIO.DefaultSongProps(ini, c.Resolution);
        try
        {
            var f = MidiFile.Parse(bytes);
            var vox = f.Tracks.FirstOrDefault(t => string.Equals(t.Name, "PART VOCALS", StringComparison.OrdinalIgnoreCase));
            if (vox != null) c.Vocals = VocalIO.ReadMidi(vox.Events);
            c.Origin = MidiOrigin.Capture(f, c, m.Tempos);
        }
        catch (Exception e) { c.ImportWarnings.Add("MIDI could not be indexed for lossless saving: " + e.Message); }
        foreach (var name in OtherTrackNames(path)) c.ImportWarnings.Add($"MIDI track '{name}' is not carried over to notes.chart");
        return c;
    }

    public static EditChart Convert(ChartModel m, SongOptions opt)
    {
        var c = new EditChart { Resolution = m.Resolution };
        ConvertTempos(m, c);
        foreach (var (tick, num, den) in m.TimeSigs)
            c.TimeSigs.Add(new TsEv(tick, Math.Max(1, num), den));
        foreach (var (tick, name) in m.Sections)
            c.Sections.Add(new SectionEv(tick, name));

        ConvertGuitar(c, Inst.Guitar, m.Guitar, m, opt);
        ConvertGuitar(c, Inst.Bass, m.Bass, m, opt);
        ConvertGuitar(c, Inst.Rhythm, m.Rhythm, m, opt);
        ConvertDrums(c, m.Drums, opt);
        c.Normalize();
        return c;
    }

    /// <summary>
    /// .chart stores tempo in milli-BPM, which cannot represent every MIDI tempo exactly. Pick each value
    /// so the accumulated position of the next tempo change stays as close as possible to the original
    /// (error diffusion) instead of letting rounding drift add up over a long song.
    /// </summary>
    static void ConvertTempos(ChartModel m, EditChart c)
    {
        var t = m.Tempos;
        double res = m.Resolution;
        long origPos = 0, newPos = 0;
        for (int i = 0; i < t.Count; i++)
        {
            var (tick, us) = t[i];
            us = Math.Max(1, us);
            long ideal = (long)Math.Round(60_000_000_000.0 / us);
            long best = ideal;
            if (i + 1 < t.Count)
            {
                long len = t[i + 1].Tick - tick;
                long origNext = origPos + (long)Math.Round(len * (double)us / res);
                long bestErr = long.MaxValue;
                for (long cand = ideal - 3; cand <= ideal + 3; cand++)
                {
                    if (cand <= 0) continue;
                    long u = (long)Math.Round(60_000_000_000.0 / cand);
                    long err = Math.Abs(newPos + (long)Math.Round(len * (double)u / res) - origNext);
                    if (err < bestErr || (err == bestErr && Math.Abs(cand - ideal) < Math.Abs(best - ideal))) { bestErr = err; best = cand; }
                }
                newPos += (long)Math.Round(len * (double)Math.Round(60_000_000_000.0 / best) / res);
                origPos = origNext;
            }
            c.Tempos.Add(new TempoEv(tick, best));
        }
    }

    static void ConvertGuitar(EditChart c, Inst inst, GuitarPart g, ChartModel m, SongOptions opt)
    {
        long res = m.Resolution;
        long midiHopo = opt.HopoThreshold(res, true), chartHopo = opt.HopoThreshold(res, false);
        long midiCut = opt.SustainCut(res, true), chartCut = opt.SustainCut(res, false);

        for (int d = 0; d < 4; d++)
        {
            var t = c.Tracks[(int)inst, d];
            var frets = g.Frets[d];
            int i = 0;
            int prevMask = 0; long prevTick = long.MinValue;     // for MIDI natural HOPO
            while (i < frets.Count)
            {
                long tick = frets[i].Tick;
                var lanes = new List<RawFret>();
                while (i < frets.Count && frets[i].Tick == tick) { lanes.Add(frets[i]); i++; }
                if (g.Open[d].Contains(tick))
                    for (int k = 0; k < lanes.Count; k++) if (lanes[k].Lane == 1) { var f = lanes[k]; f.Lane = 0; lanes[k] = f; }

                int mask = 0;
                var effective = lanes.Count > 1 && lanes.Any(l => l.Lane == 0) ? lanes.Where(l => l.Lane != 0) : lanes;
                foreach (var l in effective) mask |= 1 << l.Lane;

                // Style the game would give this chord when reading the MIDI.
                bool hopo = NoteTypes.Natural(mask, tick, prevMask, prevTick, midiHopo);
                if (g.ForceHopo[d].Contains(tick)) hopo = true;
                if (g.ForceStrum[d].Contains(tick)) hopo = false;
                bool tap = g.Tap[d].Contains(tick);
                // Natural style of the same chord under .chart rules; flip when they differ.
                bool chartNatural = NoteTypes.Natural(mask, tick, prevMask, prevTick, chartHopo);
                var flags = NoteFlags.None;
                if (!tap && hopo != chartNatural) flags |= NoteFlags.Forced;
                if (tap) flags |= NoteFlags.Tap;

                foreach (var l in lanes)
                {
                    long len = l.Length;
                    // MIDI sustains at/below the cutoff are played as plain notes; .chart has no default cutoff.
                    if (len <= midiCut && midiCut != chartCut) len = 0;
                    if (len < 0) len = 0;
                    t.Notes.Add(new Note(tick, l.Lane, len, flags));
                }
                prevMask = mask; prevTick = tick;
            }
        }

        // Star power / solos live on the Expert track (the loader reads them from Expert only).
        var ex = c.Tracks[(int)inst, 3];
        if (ex.Notes.Count == 0 && g.StarPower.Count == 0) return;
        foreach (var (s, e) in g.StarPower) ex.StarPower.Add(new Phrase(s, Math.Max(0, e - s)));
        foreach (var (s, e) in g.Solos)
        {
            ex.Extra.Add(new TickLine(s, "E solo"));
            ex.Extra.Add(new TickLine(e, "E soloend"));
        }
    }

    static void ConvertDrums(EditChart c, DrumPart dp, SongOptions opt)
    {
        bool fiveLane = dp.FiveLane || opt.FiveLaneDrums;
        bool hasTom = dp.TomYellow.Count + dp.TomBlue.Count + dp.TomGreen.Count > 0;
        bool pro = opt.ProDrums ?? hasTom;

        for (int d = 0; d < 4; d++)
        {
            var t = c.Tracks[(int)Inst.Drums, d];
            var flamTicks = new HashSet<long>();
            foreach (var h in dp.Hits[d])
            {
                var n = new Note(h.Tick, h.Pad, 0);
                if (h.Pad == 0 && h.DoubleKick) n.Flags |= NoteFlags.DoubleKick;
                if (!fiveLane && pro && h.Pad >= 2 && h.Pad <= 4)
                {
                    var toms = h.Pad == 2 ? dp.TomYellow : h.Pad == 3 ? dp.TomBlue : dp.TomGreen;
                    if (!InRange(toms, h.Tick)) n.Flags |= NoteFlags.Cymbal;
                }
                t.Notes.Add(n);
                if (InRange(dp.Flams, h.Tick)) flamTicks.Add(h.Tick);
            }
            foreach (var ft in flamTicks) t.Extra.Add(new TickLine(ft, "N 109 0"));
            t.Sort();
            // A plain kick and a 2x kick on the same tick merge into a plain kick (same in game).
            for (int k = 0; k < t.Notes.Count; k++)
            {
                var n = t.Notes[k];
                if (n.Lane == 0 && n.Has(NoteFlags.DoubleKick) && HasPlainKick(dp.Hits[d], n.Tick)) { n.Flags &= ~NoteFlags.DoubleKick; t.Notes[k] = n; }
            }
        }
        var ex = c.Tracks[(int)Inst.Drums, 3];
        foreach (var (s, e) in dp.StarPower) ex.StarPower.Add(new Phrase(s, Math.Max(0, e - s)));
        foreach (var (s, e) in dp.Fills) ex.Extra.Add(new TickLine(s, $"S 64 {Math.Max(1, e - s)}"));
        foreach (var (s, e) in dp.Solos)
        {
            ex.Extra.Add(new TickLine(s, "E solo"));
            ex.Extra.Add(new TickLine(e, "E soloend"));
        }
    }

    static bool HasPlainKick(List<RawDrum> hits, long tick)
    {
        foreach (var h in hits) if (h.Tick == tick && h.Pad == 0 && !h.DoubleKick) return true;
        return false;
    }

    static bool InRange(List<(long Start, long End)> ranges, long tick)
    {
        foreach (var (s, e) in ranges)
            if (tick >= s && tick < Math.Max(e, s + 1)) return true;
        return false;
    }

    static readonly HashSet<string> Handled = new(StringComparer.OrdinalIgnoreCase)
        { "PART GUITAR", "T1 GEMS", "PART BASS", "PART RHYTHM", "PART DRUMS", "PART VOCALS", "EVENTS", "BEAT" };

    /// <summary>Names of MIDI tracks whose content is not converted (vocals, keys, venue...).</summary>
    static IEnumerable<string> OtherTrackNames(string path)
    {
        var res = new List<string>();
        try
        {
            var b = File.ReadAllBytes(path);
            int ntracks = (b[10] << 8) | b[11];
            int p = 8 + ((b[4] << 24) | (b[5] << 16) | (b[6] << 8) | b[7]);
            for (int t = 0; t < ntracks && p + 8 <= b.Length; t++)
            {
                int len = (b[p + 4] << 24) | (b[p + 5] << 16) | (b[p + 6] << 8) | b[p + 7];
                int start = p + 8, end = Math.Min(b.Length, start + len);
                for (int i = start; i + 3 < Math.Min(end, start + 256); i++)
                {
                    if (b[i] != 0xFF || b[i + 1] != 0x03) continue;
                    int n = b[i + 2];
                    if (i + 3 + n <= end)
                    {
                        var name = Encoding.UTF8.GetString(b, i + 3, n).Trim();
                        if (t > 0 && !Handled.Contains(name)) res.Add(name);
                    }
                    break;
                }
                p = end;
            }
        }
        catch { }
        return res;
    }
}
