using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BackstagePass.ChartEditor.Model;

/// <summary>What a chart looked like when it was imported from notes.mid (used to write it back losslessly).</summary>
public sealed class MidiOrigin
{
    public MidiFile File;
    public Track[,] Imported = new Track[InstInfo.Count, 4];
    public List<TempoEv> Tempos;
    public List<TsEv> TimeSigs;
    public List<SectionEv> Sections;
    public Dictionary<(long Tick, long MilliBpm), int> TempoUs = new();   // exact original µs/quarter
    public bool HasKeysTrack;
    public VocalTrack Vocals;

    public static MidiOrigin Capture(MidiFile f, EditChart c, IList<(long Tick, long Us)> origTempos)
    {
        var o = new MidiOrigin { File = f, Tempos = new(c.Tempos), TimeSigs = new(c.TimeSigs), Sections = new(c.Sections) };
        for (int i = 0; i < InstInfo.Count; i++) for (int d = 0; d < 4; d++) o.Imported[i, d] = c.Tracks[i, d].Clone();
        o.Vocals = c.Vocals.Clone();
        int n = Math.Min(origTempos.Count, c.Tempos.Count);
        for (int k = 0; k < c.Tempos.Count; k++)
        {
            var t = c.Tempos[k];
            var src = origTempos.LastOrDefault(x => x.Tick == t.Tick);
            if (src.Us > 0) o.TempoUs[(t.Tick, t.MilliBpm)] = (int)src.Us;
        }
        o.HasKeysTrack = f.Tracks.Any(t => string.Equals(t.Name, "PART KEYS", StringComparison.OrdinalIgnoreCase));
        return o;
    }
}

/// <summary>
/// Writes notes.mid: edited 5-fret / drum tracks plus tempo map and EVENTS sections are regenerated from the
/// editor model (translated to Rock Band / Clone Hero MIDI conventions); every other track - vocals, harmonies,
/// venue, keys, pro parts, animations - and every non-gameplay event inside a regenerated track (hand
/// positions, drum animations, mix/idle text events, ...) is copied unchanged. Tracks that were not edited
/// are copied byte-for-byte.
/// </summary>
public static class MidiWriter
{
    public sealed class Result { public byte[] Bytes; public List<string> Warnings = new(); public List<string> Regenerated = new(); }

    static readonly string[] TrackNames = { "PART GUITAR", "PART BASS", "PART RHYTHM", "PART KEYS", "PART DRUMS" };

    public static Result Write(EditChart c, SongOptions opt, bool forceRegenerate = false)
    {
        var o = c.Origin;
        var res = new Result();
        var file = new MidiFile { Format = 1, Division = (int)c.Resolution };
        if (o != null)
        {
            file.Format = o.File.Format;
            if (o.File.Division != c.Resolution) throw new InvalidOperationException("resolution differs from the original MIDI");
            if (o.File.Format == 0) throw new InvalidOperationException("type-0 MIDI files cannot be written back; save as notes.chart");
        }
        opt ??= new SongOptions();

        bool syncChanged = o == null || forceRegenerate || !c.Tempos.SequenceEqual(o.Tempos) || !c.TimeSigs.SequenceEqual(o.TimeSigs);
        bool sectionsChanged = o == null || forceRegenerate || !SectionsEqual(c.Sections, o.Sections);
        var instChanged = new bool[InstInfo.Count];
        for (int i = 0; i < InstInfo.Count; i++)
            instChanged[i] = o == null || forceRegenerate || Enumerable.Range(0, 4).Any(d => !TrackEquals(c.Tracks[i, d], o.Imported[i, d]));
        if (o != null && o.HasKeysTrack && instChanged[(int)Inst.Keys] && Enumerable.Range(0, 4).Any(d => c.Tracks[(int)Inst.Keys, d].Notes.Count > 0 || o.Imported[(int)Inst.Keys, d].Notes.Count > 0))
        {
            res.Warnings.Add("PART KEYS in the original MIDI is kept unchanged (keys edits are only saved to notes.chart)");
            instChanged[(int)Inst.Keys] = false;
        }

        bool vocalsChanged = o == null || forceRegenerate || !VocalIO.Equal(c.Vocals, o.Vocals);
        bool vocalsDone = false;
        var done = new bool[InstInfo.Count];
        bool first = true, haveEvents = false;
        foreach (var ch in o?.File.Chunks ?? new List<MidiChunk>())
        {
            if (!ch.IsTrack) { file.Chunks.Add(ch); continue; }
            if (first)
            {
                first = false;
                file.Chunks.Add(syncChanged ? RebuildTempo(ch, c, o, res) : ch);
                continue;
            }
            var name = (ch.Name ?? "").ToUpperInvariant();
            if (name == "EVENTS")
            {
                haveEvents = true;
                file.Chunks.Add(sectionsChanged ? RebuildEvents(ch, c, o, res) : ch);
                continue;
            }
            if (name == "PART VOCALS")
            {
                file.Chunks.Add(vocalsChanged ? RebuildVocals(ch, c.Vocals, res, generate: !vocalsDone) : ch);
                vocalsDone = true;
                continue;
            }
            int inst = name == "T1 GEMS" ? 0 : Array.IndexOf(TrackNames, name);
            if (inst < 0 || !instChanged[inst] || (inst == (int)Inst.Keys && o.HasKeysTrack)) { file.Chunks.Add(ch); continue; }
            // A regenerated instrument: the first track of that name gets the notes, duplicates lose their gameplay notes.
            file.Chunks.Add(RebuildInst(ch, c, (Inst)inst, opt, res, generate: !done[inst]));
            done[inst] = true;
        }

        if (o == null)
        {
            // brand new file: tempo track first
            file.Chunks.Insert(0, RebuildTempo(null, c, null, res));
        }
        for (int i = 0; i < InstInfo.Count; i++)
        {
            if (done[i] || !instChanged[i] || (i == (int)Inst.Keys && o?.HasKeysTrack == true)) continue;
            if (Enumerable.Range(0, 4).All(d => c.Tracks[i, d].IsEmpty)) continue;
            file.Chunks.Add(RebuildInst(null, c, (Inst)i, opt, res, generate: true));
        }
        if (!vocalsDone && vocalsChanged && !c.Vocals.IsEmpty) file.Chunks.Add(RebuildVocals(null, c.Vocals, res, generate: true));
        if (!haveEvents && c.Sections.Count > 0) file.Chunks.Add(RebuildEvents(null, c, o, res));
        res.Bytes = file.Encode();
        return res;
    }

    public static bool TrackEquals(Track a, Track b)
    {
        if (b == null) return a.IsEmpty;
        if (a.Notes.Count != b.Notes.Count || a.StarPower.Count != b.StarPower.Count || a.Extra.Count != b.Extra.Count) return false;
        for (int i = 0; i < a.Notes.Count; i++)
        {
            var x = a.Notes[i]; var y = b.Notes[i];
            if (x.Tick != y.Tick || x.Lane != y.Lane || x.Len != y.Len || x.Flags != y.Flags) return false;
        }
        for (int i = 0; i < a.StarPower.Count; i++) if (a.StarPower[i].Tick != b.StarPower[i].Tick || a.StarPower[i].Len != b.StarPower[i].Len) return false;
        for (int i = 0; i < a.Extra.Count; i++) if (a.Extra[i].Tick != b.Extra[i].Tick || a.Extra[i].Text != b.Extra[i].Text) return false;
        return true;
    }

    static bool SectionsEqual(List<SectionEv> a, List<SectionEv> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Tick == p.Second.Tick && p.First.Name == p.Second.Name);

    // ------------------------------------------------------------------ event assembly

    /// <summary>Generated event with an ordering class: 0 note-off, 1 meta/sysex, 2 note-on, 3 off of a zero-length note.</summary>
    struct Gen { public MEv E; public int Pri; }

    sealed class Builder
    {
        public readonly List<Gen> Items = new();
        public void Note(long tick, long len, int note, bool zeroAllowed = false)
        {
            if (len <= 0 && !zeroAllowed) len = 1;
            Items.Add(new Gen { E = new MEv(tick, new byte[] { 0x90, (byte)note, 100 }), Pri = 2 });
            Items.Add(new Gen { E = new MEv(tick + Math.Max(0, len), new byte[] { 0x80, (byte)note, 0 }), Pri = len <= 0 ? 3 : 0 });
        }
        public void Meta(MEv e) => Items.Add(new Gen { E = e, Pri = 1 });
        public void Sysex(long tick, byte[] data)
        {
            var m = new byte[data.Length + 1]; m[0] = 0xF0; data.CopyTo(m, 1);
            Items.Add(new Gen { E = new MEv(tick, m), Pri = 1 });
        }
    }

    /// <summary>Merges preserved events (original order) with generated ones. At equal ticks: generated
    /// note-offs, preserved events, generated meta/sysex, generated note-ons, generated zero-length offs.</summary>
    static MidiChunk Assemble(List<MEv> preserved, Builder gen, long origEnd, string name, MEv? nameEv)
    {
        var g = gen.Items.Select((x, i) => (x, i)).OrderBy(p => p.x.E.Tick).ThenBy(p => p.x.Pri).ThenBy(p => p.i).Select(p => p.x).ToList();
        var outList = new List<MEv>(preserved.Count + g.Count + 1);
        if (nameEv.HasValue) outList.Add(nameEv.Value);
        int pi = 0, gi = 0;
        while (pi < preserved.Count || gi < g.Count)
        {
            long tick = Math.Min(pi < preserved.Count ? preserved[pi].Tick : long.MaxValue, gi < g.Count ? g[gi].E.Tick : long.MaxValue);
            while (gi < g.Count && g[gi].E.Tick == tick && g[gi].Pri == 0) outList.Add(g[gi++].E);
            while (pi < preserved.Count && preserved[pi].Tick == tick) outList.Add(preserved[pi++]);
            while (gi < g.Count && g[gi].E.Tick == tick) outList.Add(g[gi++].E);
        }
        long end = origEnd;
        foreach (var e in outList) end = Math.Max(end, e.Tick);
        return MidiFile.BuildTrack(outList, end, name);
    }

    // ------------------------------------------------------------------ tempo track

    static MidiChunk RebuildTempo(MidiChunk ch, EditChart c, MidiOrigin o, Result res)
    {
        var origTs = new Dictionary<(long, int, int), MEv>();
        var preserved = new List<MEv>();
        if (ch != null)
            foreach (var e in ch.Events)
            {
                if (e.IsMeta && e.MetaType == 0x51) continue;
                if (e.IsMeta && e.MetaType == 0x58 && e.Msg.Length >= 4) { origTs.TryAdd((e.Tick, e.Msg[2], e.Msg[3]), e); continue; }
                if (e.IsMeta && e.MetaType == 0x2F) continue;
                preserved.Add(e);
            }
        var b = new Builder();
        foreach (var t in c.TimeSigs)
            b.Meta(origTs.TryGetValue((t.Tick, t.Num, t.DenExp), out var ev) ? ev : MEv.Meta(t.Tick, 0x58, new byte[] { (byte)t.Num, (byte)t.DenExp, 24, 8 }));
        foreach (var t in c.Tempos)
        {
            int us = o != null && o.TempoUs.TryGetValue((t.Tick, t.MilliBpm), out var u) ? u : (int)Math.Round(60_000_000_000.0 / Math.Max(1, t.MilliBpm));
            b.Meta(MEv.Meta(t.Tick, 0x51, new byte[] { (byte)(us >> 16), (byte)(us >> 8), (byte)us }));
        }
        res.Regenerated.Add("tempo map");
        MEv? nameEv = ch == null ? MEv.TextEv(0, 0x03, "notes") : null;
        return Assemble(preserved, b, ch?.EndTick ?? 0, ch?.Name ?? "notes", nameEv);
    }

    // ------------------------------------------------------------------ EVENTS

    static bool IsSectionText(MEv e, out string name)
    {
        name = null;
        if (!e.IsMeta || (e.MetaType != 0x01 && e.MetaType != 0x06)) return false;
        var s = e.Text.Trim().TrimStart('[').TrimEnd(']');
        if (s.StartsWith("section ", StringComparison.OrdinalIgnoreCase)) { name = s.Substring(8).Trim(); return true; }
        if (s.StartsWith("prc_", StringComparison.OrdinalIgnoreCase)) { name = s.Substring(4).Replace('_', ' '); return true; }
        return false;
    }

    static MidiChunk RebuildEvents(MidiChunk ch, EditChart c, MidiOrigin o, Result res)
    {
        var preserved = new List<MEv>();
        var orig = new List<(long Tick, string Name, MEv E)>();
        if (ch != null)
            foreach (var e in ch.Events)
            {
                if (e.IsMeta && e.MetaType == 0x2F) continue;
                if (IsSectionText(e, out var n)) orig.Add((e.Tick, n, e)); else preserved.Add(e);
            }
        var b = new Builder();
        var used = new bool[orig.Count];
        foreach (var s in c.Sections)
        {
            int k = orig.FindIndex(x => x.Tick == s.Tick && x.Name == s.Name);
            while (k >= 0 && used[k]) { int next = orig.FindIndex(k + 1, x => x.Tick == s.Tick && x.Name == s.Name); k = next; }
            if (k >= 0) { used[k] = true; b.Meta(orig[k].E); }
            else b.Meta(MEv.TextEv(s.Tick, 0x01, $"[section {s.Name}]"));
        }
        res.Regenerated.Add("sections");
        return Assemble(preserved, b, ch?.EndTick ?? 0, "EVENTS", ch == null ? MEv.TextEv(0, 0x03, "EVENTS") : null);
    }

    // ------------------------------------------------------------------ instrument tracks

    static readonly int[] Bases = { 60, 72, 84, 96 };

    static bool IsPs(MEv e, params int[] types) =>
        e.IsSysex && e.Msg.Length >= 8 && e.Msg[1] == 0x50 && e.Msg[2] == 0x53 && e.Msg[3] == 0 && e.Msg[4] == 0 && Array.IndexOf(types, (int)e.Msg[6]) >= 0;

    static bool GuitarModeled(MEv e, bool enhanced)
    {
        if (IsPs(e, 1, 4)) return true;
        if (!e.IsNote) return false;
        int n = e.Note;
        foreach (var b in Bases) { if (n >= b && n <= b + 6) return true; if (enhanced && n == b - 1) return true; }
        return n == 104 || n == 116 || n == 103;
    }

    static bool DrumModeled(MEv e)
    {
        if (!e.IsNote) return false;
        int n = e.Note;
        foreach (var b in Bases) if (n >= b && n <= b + 5) return true;
        return n == 95 || n == 110 || n == 111 || n == 112 || n == 109 || n == 116 || n == 103 || n == 120;
    }

    static MidiChunk RebuildInst(MidiChunk ch, EditChart c, Inst inst, SongOptions opt, Result res, bool generate)
    {
        bool drums = inst == Inst.Drums;
        bool enhanced = ch != null && ch.Events.Any(e => e.IsMeta && (e.MetaType == 0x01 || e.MetaType == 0x06) && e.Text.Contains("ENHANCED_OPENS"));
        var preserved = new List<MEv>();
        if (ch != null)
            foreach (var e in ch.Events)
            {
                if (e.IsMeta && e.MetaType == 0x2F) continue;
                if (drums ? DrumModeled(e) : GuitarModeled(e, enhanced)) continue;
                preserved.Add(e);
            }
        var b = new Builder();
        if (generate)
        {
            if (drums) GenDrums(b, c, opt, res); else GenGuitar(b, c, inst, opt, enhanced, res);
            res.Regenerated.Add(InstInfo.Names[(int)inst]);
        }
        string name = ch?.Name ?? TrackNames[(int)inst];
        return Assemble(preserved, b, ch?.EndTick ?? 0, name, ch == null ? MEv.TextEv(0, 0x03, name) : null);
    }

    // ------------------------------------------------------------------ PART VOCALS

    /// <summary>Regenerates the sung notes (36..84), lyrics, percussion (96/97), phrases (105) and star power (116);
    /// everything else in the track (text events such as [idle], range/lyric shifts, phrase 106...) is kept.</summary>
    static MidiChunk RebuildVocals(MidiChunk ch, VocalTrack v, Result res, bool generate)
    {
        var preserved = new List<MEv>();
        if (ch != null)
            foreach (var e in ch.Events)
            {
                if (e.IsMeta && e.MetaType == 0x2F) continue;
                if (e.IsNote && VocalIO.IsModeledNote(e.Note)) continue;
                if (VocalIO.IsLyricEvent(e)) continue;
                preserved.Add(e);
            }
        var b = new Builder();
        if (generate)
        {
            int unpitched = 0, noLyric = 0, prevPitch = 60;
            foreach (var n in v.Notes)
            {
                var lyric = n.Lyric ?? "";
                int pitch = n.Pitch;
                if (!n.Pitched && n.Len > 0)
                {
                    // a syllable placed without a pitch: sing it as a talkie at the previous pitch
                    pitch = prevPitch; unpitched++;
                    if (!Lyric.IsTalkie(lyric)) lyric = Lyric.With(lyric, Lyric.Sym.Talkie, true);
                }
                // an empty lyric event that came from the file is kept; new notes without lyric get none
                if (lyric.Length > 0 || (n.LyricEv != null && lyric == n.Lyric)) b.Meta(lyric == n.Lyric ? VocalIO.LyricEvent(n) : MEv.TextEv(n.Tick, 0x05, lyric));
                if (lyric.Length == 0 && pitch >= VocalNote.MinPitch) noLyric++;
                if (pitch >= VocalNote.MinPitch && pitch <= VocalNote.MaxPitch) { b.Note(n.Tick, n.Len, pitch, zeroAllowed: true); prevPitch = pitch; }
            }
            foreach (var p in v.Percussion) b.Note(p.Tick, p.Len, p.Hidden ? 97 : 96, zeroAllowed: true);
            foreach (var p in v.Phrases) b.Note(p.Tick, p.Len, 105, zeroAllowed: true);
            foreach (var p in v.StarPower) b.Note(p.Tick, p.Len, 116, zeroAllowed: true);
            if (unpitched > 0) res.Warnings.Add($"vocals: {unpitched} syllable(s) without a pitch were saved as talkies (#)");
            if (noLyric > 0) res.Warnings.Add($"vocals: {noLyric} note(s) have no lyric");
            if (v.Notes.Count > 0 && v.Phrases.Count == 0) res.Warnings.Add("vocals: no phrases - the game shows lyrics per phrase (use 'Auto phrases')");
            res.Regenerated.Add("Vocals");
        }
        return Assemble(preserved, b, ch?.EndTick ?? 0, ch?.Name ?? "PART VOCALS", ch == null ? MEv.TextEv(0, 0x03, "PART VOCALS") : null);
    }

    static void GenGuitar(Builder b, EditChart c, Inst inst, SongOptions opt, bool enhanced, Result res)
    {
        long r = c.Resolution;
        long chartHopo = opt.HopoThreshold(r, false), midiHopo = opt.HopoThreshold(r, true);
        var tapTicks = new HashSet<long>[4];
        var chordTicks = new HashSet<long>[4];
        for (int d = 0; d < 4; d++)
        {
            tapTicks[d] = new(); chordTicks[d] = new();
            var t = c.Tracks[(int)inst, d];
            var styles = NoteTypes.Compute(t, chartHopo);
            int B = Bases[d];
            var gems = new List<(long Tick, int Note, long Len)>();
            int i = 0, prevMask = 0; long prevTick = long.MinValue;
            while (i < t.Notes.Count)
            {
                long tick = t.Notes[i].Tick; int start = i;
                int mask = 0, count = 0; bool hasOpen = false;
                for (; i < t.Notes.Count && t.Notes[i].Tick == tick; i++) { count++; if (t.Notes[i].Lane == 0) hasOpen = true; else mask |= 1 << t.Notes[i].Lane; }
                bool openChord = hasOpen && count > 1;
                if (hasOpen && count == 1) mask = 1;
                chordTicks[d].Add(tick);
                var style = styles[start];
                bool midiNatural = NoteTypes.Natural(mask, tick, prevMask, prevTick, midiHopo);
                if (style == NoteStyle.Tap) tapTicks[d].Add(tick);
                else if ((style == NoteStyle.Hopo) != midiNatural) b.Note(tick, 1, B + (style == NoteStyle.Hopo ? 5 : 6));
                for (int k = start; k < i; k++)
                {
                    var n = t.Notes[k];
                    if (n.Lane == 0)
                    {
                        if (openChord) continue; // the game drops opens inside chords
                        if (enhanced) gems.Add((tick, B - 1, n.Len));
                        else
                        {
                            b.Sysex(tick, new byte[] { 0x50, 0x53, 0, 0, (byte)d, 1, 1, 0xF7 });
                            b.Sysex(tick + 1, new byte[] { 0x50, 0x53, 0, 0, (byte)d, 1, 0, 0xF7 });
                            gems.Add((tick, B, n.Len));
                        }
                    }
                    else gems.Add((tick, B + n.Lane - 1, n.Len));
                }
                prevMask = mask; prevTick = tick;
            }
            // A sustain may not run past the next gem on the same MIDI note (its note-off would end that gem).
            gems.Sort((x, y) => x.Note != y.Note ? x.Note.CompareTo(y.Note) : x.Tick.CompareTo(y.Tick));
            for (int k = 0; k < gems.Count; k++)
            {
                var gm = gems[k];
                long len = gm.Len;
                if (k + 1 < gems.Count && gems[k + 1].Note == gm.Note && gems[k + 1].Tick > gm.Tick)
                    len = Math.Min(len, gems[k + 1].Tick - gm.Tick);
                b.Note(gm.Tick, len, gm.Note);
            }
        }
        // Taps: note 104 when every difficulty with a chord there is a tap, otherwise per-difficulty sysex.
        foreach (var tick in tapTicks.SelectMany(x => x).Distinct().OrderBy(x => x))
        {
            bool all = Enumerable.Range(0, 4).All(d => !chordTicks[d].Contains(tick) || tapTicks[d].Contains(tick));
            if (all) b.Note(tick, 1, 104);
            else
                for (int d = 0; d < 4; d++)
                    if (tapTicks[d].Contains(tick))
                    {
                        b.Sysex(tick, new byte[] { 0x50, 0x53, 0, 0, (byte)d, 4, 1, 0xF7 });
                        b.Sysex(tick + 1, new byte[] { 0x50, 0x53, 0, 0, (byte)d, 4, 0, 0xF7 });
                    }
        }
        GenPhrases(b, c, inst, res);
    }

    static void GenPhrases(Builder b, EditChart c, Inst inst, Result res)
    {
        var ex = c.Tracks[(int)inst, 3];
        foreach (var p in ex.StarPower) b.Note(p.Tick, p.Len, 116, zeroAllowed: true);
        for (int d = 0; d < 3; d++)
            if (c.Tracks[(int)inst, d].StarPower.Count > 0 && !c.Tracks[(int)inst, d].StarPower.SequenceEqual(ex.StarPower))
            { res.Warnings.Add($"{InstInfo.Names[(int)inst]}: MIDI has one star power set; only Expert's phrases are saved"); break; }
        long soloStart = -1; int dropped = 0;
        foreach (var x in ex.Extra)
        {
            var p = x.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2 && p[0] == "E" && p[1] == "solo") soloStart = x.Tick;
            else if (p.Length >= 2 && p[0] == "E" && p[1] == "soloend" && soloStart >= 0) { b.Note(soloStart, x.Tick - soloStart, 103, zeroAllowed: true); soloStart = -1; }
            else if (inst == Inst.Drums && p.Length >= 3 && p[0] == "S" && p[1] == "64" && long.TryParse(p[2], out var fl)) b.Note(x.Tick, Math.Max(1, fl), 120);
            else if (inst == Inst.Drums && p.Length >= 2 && p[0] == "N" && p[1] == "109") { } // flams handled per difficulty
            else dropped++;
        }
        if (dropped > 0) res.Warnings.Add($"{InstInfo.Names[(int)inst]}: {dropped} .chart-only marker(s) have no MIDI equivalent and were not saved");
    }

    static void GenDrums(Builder b, EditChart c, SongOptions opt, Result res)
    {
        var tracks = Enumerable.Range(0, 4).Select(d => c.Tracks[(int)Inst.Drums, d]).ToArray();
        bool fiveLane = opt.FiveLaneDrums || tracks.Any(t => t.Notes.Any(n => n.Lane == 5));
        bool anyCym = tracks.Any(t => t.Notes.Any(n => n.Has(NoteFlags.Cymbal)));
        bool markers = !fiveLane && (anyCym || opt.ProDrums == true);
        var toms = new[] { new HashSet<long>(), new HashSet<long>(), new HashSet<long>() };
        var colorTicks = new[] { new HashSet<long>(), new HashSet<long>(), new HashSet<long>() };
        var flams = new HashSet<long>();
        int conflicts = 0;
        for (int d = 0; d < 4; d++)
        {
            int B = Bases[d];
            foreach (var n in tracks[d].Notes)
            {
                if (n.Lane == 0 && n.Has(NoteFlags.DoubleKick) && d == 3) b.Note(n.Tick, 1, 95);
                else b.Note(n.Tick, 1, B + n.Lane);
                if (n.Lane >= 2 && n.Lane <= 4)
                {
                    colorTicks[n.Lane - 2].Add(n.Tick);
                    if (!n.Has(NoteFlags.Cymbal)) toms[n.Lane - 2].Add(n.Tick);
                }
            }
            foreach (var x in tracks[d].Extra) if (x.Text.StartsWith("N 109")) flams.Add(x.Tick);
        }
        if (markers)
        {
            for (int k = 0; k < 3; k++)
                for (int d = 0; d < 4; d++)
                    foreach (var n in tracks[d].Notes)
                        if (n.Lane == k + 2 && n.Has(NoteFlags.Cymbal) && toms[k].Contains(n.Tick)) conflicts++;
            for (int k = 0; k < 3; k++) foreach (var t in toms[k]) b.Note(t, 1, 110 + k);
            if (opt.ProDrums != true && toms.All(s => s.Count == 0))
            {
                // Without any tom marker the chart reads as non-pro (all toms); add one where it changes nothing.
                for (long t = 0; ; t++)
                    if (!colorTicks[0].Contains(t)) { b.Note(t, 1, 110); res.Warnings.Add("added a harmless tom marker so the drums read as pro (set pro_drums = True in song.ini to avoid it)"); break; }
            }
            if (conflicts > 0) res.Warnings.Add($"drums: {conflicts} cymbal(s) share a tick with a tom of the same colour on another difficulty; MIDI tom markers cover all difficulties, so they became toms");
        }
        foreach (var t in flams) b.Note(t, 1, 109);
        GenPhrases(b, c, Inst.Drums, res);
    }
}
