using System;
using System.Collections.Generic;
using System.Linq;
using BackstagePass.ChartEditor.Model;

namespace BackstagePass.ChartEditor.Editor;

/// <summary>Vocal editing: notes with pitch and lyric, phrases, star power, percussion. Every change is one undo step.</summary>
public partial class EditSession
{
    public bool VocalMode;
    public readonly HashSet<long> VocalSel = new();
    List<VocalNote> _vclip = new();

    public VocalTrack Vox => Chart.Vocals;

    public void SwitchToVocals() { VocalMode = true; Selection.Clear(); }

    /// <summary>Pitch for a new note: the previous pitched note's, else the next one's, else middle C.</summary>
    public int DefaultPitch(long tick)
    {
        var v = Vox;
        for (int i = Math.Min(v.LowerBound(tick), v.Notes.Count - 1); i >= 0; i--) if (v.Notes[i].Pitched && v.Notes[i].Tick <= tick) return v.Notes[i].Pitch;
        for (int i = v.LowerBound(tick); i < v.Notes.Count; i++) if (v.Notes[i].Pitched) return v.Notes[i].Pitch;
        return 60;
    }

    /// <summary>Index of the note starting at, or sounding over, <paramref name="tick"/>; -1 if none.</summary>
    public int VocalAt(long tick)
    {
        var v = Vox;
        int i = v.LowerBound(tick);
        if (i < v.Notes.Count && v.Notes[i].Tick == tick) return i;
        if (i > 0 && v.Notes[i - 1].End > tick) return i - 1;
        return -1;
    }

    /// <summary>Selected notes, or else the note at the cursor.</summary>
    List<int> VTargets(long cursor)
    {
        var v = Vox; var r = new List<int>();
        if (VocalSel.Count > 0) { for (int i = 0; i < v.Notes.Count; i++) if (VocalSel.Contains(v.Notes[i].Tick)) r.Add(i); }
        else { int k = VocalAt(cursor); if (k >= 0) r.Add(k); }
        return r;
    }

    /// <summary>Inserts a note; vocal notes do not overlap, so the previous one is shortened and this one ends at the next.</summary>
    void InsertVocal(VocalNote n)
    {
        var v = Vox;
        int i = v.LowerBound(n.Tick);
        if (i < v.Notes.Count && v.Notes[i].Tick == n.Tick)
        {
            if (string.IsNullOrEmpty(n.Lyric)) { n.Lyric = v.Notes[i].Lyric; n.LyricEv = v.Notes[i].LyricEv; }
            v.Notes.RemoveAt(i);
        }
        if (i > 0 && v.Notes[i - 1].End > n.Tick) { var p = v.Notes[i - 1]; p.Len = n.Tick - p.Tick; v.Notes[i - 1] = p; }
        if (i < v.Notes.Count && n.End > v.Notes[i].Tick) n.Len = v.Notes[i].Tick - n.Tick;
        n.Lyric ??= "";
        v.Notes.Insert(i, n);
    }

    public string AddVocalNote(long tick, long len, int pitch, string lyric = null)
    {
        if (tick < 0) return "cannot add before the start";
        Begin("add vocal note");
        InsertVocal(new VocalNote(tick, Math.Max(0, len), pitch, lyric ?? ""));
        VocalSel.Clear(); VocalSel.Add(tick);
        var n = Vox.Notes[Vox.Find(tick)];
        return $"added {Lyric.PitchName(n.Pitch)} ({n.Len} ticks)";
    }

    public int DeleteVocalSelection()
    {
        if (VocalSel.Count == 0) return 0;
        Begin("delete vocal notes");
        int n = Vox.Notes.RemoveAll(x => VocalSel.Contains(x.Tick));
        VocalSel.Clear();
        return n;
    }

    public bool DeleteVocal(long tick)
    {
        if (Vox.Find(tick) < 0) return false;
        Begin("delete vocal note");
        Vox.Remove(tick); VocalSel.Remove(tick);
        return true;
    }

    /// <summary>Moves the pitch of the targeted notes. Notes without a pitch get the neighbouring pitch first.</summary>
    public string ShiftPitch(int delta, long cursor, long defaultLen)
    {
        var idx = VTargets(cursor);
        if (idx.Count == 0) return "select a vocal note first";
        var v = Vox;
        if (idx.All(i => v.Notes[i].Pitched && (v.Notes[i].Pitch + delta < VocalNote.MinPitch || v.Notes[i].Pitch + delta > VocalNote.MaxPitch))) return "pitch range is C2..C6";
        Begin("pitch");
        foreach (var i in idx)
        {
            var n = v.Notes[i];
            n.Pitch = n.Pitched ? Math.Clamp(n.Pitch + delta, VocalNote.MinPitch, VocalNote.MaxPitch) : DefaultPitch(n.Tick);
            if (n.Len <= 0) n.Len = MaxLenAt(i, defaultLen);
            v.Notes[i] = n;
        }
        return idx.Count == 1 ? $"pitch {Lyric.PitchName(v.Notes[idx[0]].Pitch)}" : $"pitch {(delta > 0 ? "+" : "")}{delta} on {idx.Count} notes";
    }

    long MaxLenAt(int i, long want)
    {
        var v = Vox;
        long len = want;
        if (i + 1 < v.Notes.Count) len = Math.Min(len, v.Notes[i + 1].Tick - v.Notes[i].Tick);
        return Math.Max(1, len);
    }

    /// <summary>Sets absolute pitches (e.g. from the pitch guide) in one undo step.</summary>
    public int SetPitches(IReadOnlyDictionary<long, int> pitches, long defaultLen)
    {
        var v = Vox; var hits = new List<int>();
        for (int i = 0; i < v.Notes.Count; i++) if (pitches.ContainsKey(v.Notes[i].Tick)) hits.Add(i);
        if (hits.Count == 0) return 0;
        Begin("pitch from guide");
        foreach (var i in hits)
        {
            var n = v.Notes[i];
            n.Pitch = Math.Clamp(pitches[n.Tick], VocalNote.MinPitch, VocalNote.MaxPitch);
            if (n.Len <= 0) n.Len = MaxLenAt(i, defaultLen);
            v.Notes[i] = n;
        }
        return hits.Count;
    }

    public void SetVocalPitch(long tick, int pitch, bool recordUndo)
    {
        int i = Vox.Find(tick); if (i < 0) return;
        pitch = Math.Clamp(pitch, VocalNote.MinPitch, VocalNote.MaxPitch);
        if (Vox.Notes[i].Pitch == pitch) return;
        if (recordUndo) Begin("pitch"); else Changed();
        var n = Vox.Notes[i]; n.Pitch = pitch; Vox.Notes[i] = n;
    }

    /// <summary>Sets a note's end (drag). It cannot reach past the next note.</summary>
    public void SetVocalEnd(long tick, long end, bool recordUndo)
    {
        int i = Vox.Find(tick); if (i < 0) return;
        if (recordUndo) Begin("vocal length"); else Changed();
        var n = Vox.Notes[i];
        long len = Math.Max(1, end - tick);
        if (i + 1 < Vox.Notes.Count) len = Math.Min(len, Vox.Notes[i + 1].Tick - tick);
        n.Len = len; Vox.Notes[i] = n;
    }

    public string AdjustVocalLength(long delta, long cursor)
    {
        var idx = VTargets(cursor);
        if (idx.Count == 0) return "select a vocal note first";
        Begin("vocal length");
        var v = Vox;
        foreach (var i in idx)
        {
            var n = v.Notes[i];
            long len = Math.Max(1, n.Len + delta);
            if (i + 1 < v.Notes.Count) len = Math.Min(len, v.Notes[i + 1].Tick - n.Tick);
            n.Len = len; v.Notes[i] = n;
        }
        return $"length {(delta > 0 ? "+" : "")}{delta} ticks on {idx.Count} note(s)";
    }

    /// <summary>Moves the selected notes in time and/or pitch.</summary>
    public string MoveVocalSelection(long dt, int dp, bool recordUndo = true)
    {
        if (VocalSel.Count == 0) return "nothing selected";
        var v = Vox;
        var moving = v.Notes.Where(n => VocalSel.Contains(n.Tick)).ToList();
        if (moving.Any(n => n.Tick + dt < 0)) return "cannot move before the start";
        if (dp != 0 && moving.Where(n => n.Pitched).Any(n => n.Pitch + dp < VocalNote.MinPitch || n.Pitch + dp > VocalNote.MaxPitch)) return "pitch range is C2..C6";
        if (recordUndo) Begin("move vocal notes"); else Changed();
        v.Notes.RemoveAll(n => VocalSel.Contains(n.Tick));
        VocalSel.Clear();
        foreach (var n0 in moving)
        {
            var n = n0; n.Tick += dt; if (n.Pitched) n.Pitch += dp;
            InsertVocal(n); VocalSel.Add(n.Tick);
        }
        return $"moved {moving.Count} vocal note(s)";
    }

    /// <summary>Puts back a copy of the vocals (used while dragging, so a drag is one undo step).</summary>
    public void RestoreVocals(VocalTrack t, IEnumerable<long> sel)
    {
        Chart.Vocals = t.Clone();
        VocalSel.Clear(); foreach (var x in sel) VocalSel.Add(x);
        Changed();
    }

    public void BeginVocalEdit(string label) => Begin(label);

    public string SetLyric(long tick, string text)
    {
        int i = Vox.Find(tick);
        if (i < 0) return "no note there";
        text = (text ?? "").Replace("\t", "").Replace("\r", "").Replace("\n", " ").Trim();
        if (Vox.Notes[i].Lyric == text) return null;
        Begin("lyric");
        var n = Vox.Notes[i]; n.Lyric = text; Vox.Notes[i] = n;
        return $"lyric '{text}'";
    }

    static string SymName(Lyric.Sym s) => s switch { Lyric.Sym.Talkie => "talkie (#)", Lyric.Sym.Hidden => "hidden ($)", Lyric.Sym.Joined => "joined (-)", _ => "slide (+)" };

    /// <summary>Sets or clears a lyric symbol on the selection (or the note at the cursor).</summary>
    public string ToggleLyricSym(Lyric.Sym sym, long cursor)
    {
        var idx = VTargets(cursor);
        if (idx.Count == 0) return "select a vocal note first";
        var v = Vox;
        bool all = idx.All(i => Lyric.Has(v.Notes[i].Lyric, sym));
        Begin(SymName(sym));
        foreach (var i in idx) { var n = v.Notes[i]; n.Lyric = Lyric.With(n.Lyric, sym, !all); v.Notes[i] = n; }
        return $"{(all ? "cleared" : "set")} {SymName(sym)} on {idx.Count} note(s)";
    }

    // ------------------------------------------------------------------ phrases

    /// <summary>Rebuilds phrases from gaps between notes: a new phrase starts where the silence before a note is at
    /// least <paramref name="gapSec"/>. Works on the selected range, or the whole song.</summary>
    public string AutoPhrases(double gapSec)
    {
        var v = Vox;
        if (v.Notes.Count == 0) return "no vocal notes";
        long a = 0, b = long.MaxValue;
        if (VocalSel.Count > 0) { a = VocalSel.Min(); int last = v.Find(VocalSel.Max()); b = last >= 0 ? Math.Max(v.Notes[last].End, v.Notes[last].Tick + 1) : VocalSel.Max() + 1; }
        var map = Chart.Map;
        var spans = new List<Phrase>();
        long start = -1, end = -1;
        foreach (var n in v.In(a, b))
        {
            long nEnd = Math.Max(n.End, n.Tick + 1);
            if (start >= 0 && map.TickToSec(n.Tick) - map.TickToSec(end) >= gapSec) { spans.Add(new Phrase(start, end - start)); start = -1; }
            if (start < 0) start = n.Tick;
            end = Math.Max(end, nEnd);
        }
        if (start >= 0) spans.Add(new Phrase(start, end - start));
        long ra = spans[0].Tick, rb = spans[^1].End;
        Begin("auto phrases");
        v.Phrases.RemoveAll(p => p.Tick < rb && p.End > ra);
        v.Phrases.AddRange(spans);
        v.Sort();
        return $"{spans.Count} phrase(s) from gaps of {gapSec:0.##} s" + (VocalSel.Count > 0 ? " (selected range)" : "");
    }

    public string SplitPhrase(long cursor)
    {
        var v = Vox;
        int k = VocalTrack.SpanAt(v.Phrases, cursor);
        if (k < 0) return "no phrase at the cursor";
        var p = v.Phrases[k];
        long at = cursor;
        var next = v.In(cursor, p.End).FirstOrDefault();
        if (next.Lyric != null) at = next.Tick;
        if (at <= p.Tick || at >= p.End) return "split point must be inside the phrase (after its first note)";
        Begin("split phrase");
        // end the first half at its last note
        long firstEnd = at;
        foreach (var n in v.In(p.Tick, at)) firstEnd = Math.Max(n.Tick + 1, Math.Min(at, n.End));
        v.Phrases[k] = new Phrase(p.Tick, firstEnd - p.Tick);
        v.Phrases.Add(new Phrase(at, p.End - at));
        int s = v.StarPower.FindIndex(x => x.Tick == p.Tick && x.End == p.End);
        if (s >= 0) { v.StarPower[s] = new Phrase(p.Tick, firstEnd - p.Tick); v.StarPower.Add(new Phrase(at, p.End - at)); }
        v.Sort();
        return "phrase split";
    }

    public string MergePhrase(long cursor)
    {
        var v = Vox;
        int k = VocalTrack.SpanAt(v.Phrases, cursor);
        if (k < 0) return "no phrase at the cursor";
        if (k + 1 >= v.Phrases.Count) return "no next phrase to merge with";
        var a = v.Phrases[k]; var b = v.Phrases[k + 1];
        Begin("merge phrases");
        v.Phrases[k] = new Phrase(a.Tick, b.End - a.Tick);
        v.Phrases.RemoveAt(k + 1);
        bool sp = v.StarPower.RemoveAll(x => x.Tick < b.End && x.End > a.Tick) > 0;
        if (sp) v.StarPower.Add(new Phrase(a.Tick, b.End - a.Tick));
        v.Sort();
        return "phrases merged" + (sp ? " (star power covers both)" : "");
    }

    public string DeletePhrase(long cursor)
    {
        var v = Vox;
        int k = VocalTrack.SpanAt(v.Phrases, cursor);
        if (k < 0) return "no phrase at the cursor";
        Begin("delete phrase");
        v.Phrases.RemoveAt(k);
        return "phrase removed";
    }

    /// <summary>Adds a phrase over [a, b), replacing phrases it overlaps.</summary>
    public void AddPhrase(long a, long b, bool recordUndo = true)
    {
        if (b <= a) return;
        if (recordUndo) Begin("phrase"); else Changed();
        Vox.Phrases.RemoveAll(p => p.Tick < b && p.End > a);
        Vox.Phrases.Add(new Phrase(a, b - a));
        Vox.Sort();
    }

    /// <summary>Selection: phrase over the selected notes. Otherwise toggles star power on the phrase at the cursor.</summary>
    public string ToggleVocalStarPower(long cursor)
    {
        var v = Vox;
        int k = VocalTrack.SpanAt(v.Phrases, cursor);
        if (k < 0) return "put the cursor inside a phrase";
        var p = v.Phrases[k];
        bool on = v.StarPower.Any(x => x.Tick < p.End && x.End > p.Tick);
        Begin(on ? "remove star power" : "star power");
        v.StarPower.RemoveAll(x => x.Tick < p.End && x.End > p.Tick);
        if (!on) v.StarPower.Add(p);
        v.Sort();
        return on ? "star power removed from the phrase" : "star power phrase";
    }

    public string MakePhraseFromSelection()
    {
        if (VocalSel.Count == 0) return "select notes first";
        var v = Vox;
        long a = VocalSel.Min(); int li = v.Find(VocalSel.Max());
        long b = li >= 0 ? Math.Max(v.Notes[li].End, v.Notes[li].Tick + 1) : a + 1;
        AddPhrase(a, b);
        return "phrase over the selection";
    }

    // ------------------------------------------------------------------ percussion

    public string TogglePercussion(long tick, bool hidden)
    {
        var v = Vox;
        int i = v.PercAt(tick);
        if (i >= 0 && v.Percussion[i].Hidden == hidden) { Begin("remove percussion"); v.Percussion.RemoveAt(i); return "percussion removed"; }
        Begin("percussion");
        if (i >= 0) v.Percussion[i] = new PercNote(tick, v.Percussion[i].Len, hidden);
        else v.Percussion.Add(new PercNote(tick, Math.Max(1, Chart.Resolution / 8), hidden));
        v.Sort();
        return hidden ? "hidden percussion (97)" : "percussion (96)";
    }

    // ------------------------------------------------------------------ lyric entry

    /// <summary>Places one tapped syllable over [a, b), replacing notes that start inside it.</summary>
    public void PlaceTapped(long a, long b, string syllable, int pitch)
    {
        Begin("tap lyric");
        Vox.Notes.RemoveAll(n => n.Tick >= a && n.Tick < b);
        InsertVocal(new VocalNote(a, Math.Max(1, b - a), pitch, syllable));
        VocalSel.Clear(); VocalSel.Add(a);
    }

    /// <summary>Writes syllables, in order, onto existing notes: the selection, or the notes from the cursor on.
    /// Slide notes ('+') keep their lyric.</summary>
    public string FillLyrics(List<(string Syl, bool LineStart)> syl, long cursor)
    {
        if (syl.Count == 0) return "type the lyrics first";
        var v = Vox;
        var idx = VocalSel.Count > 0
            ? Enumerable.Range(0, v.Notes.Count).Where(i => VocalSel.Contains(v.Notes[i].Tick)).ToList()
            : Enumerable.Range(v.LowerBound(cursor), v.Notes.Count - v.LowerBound(cursor)).ToList();
        idx = idx.Where(i => !Lyric.IsSlide(v.Notes[i].Lyric)).ToList();
        if (idx.Count == 0) return "no notes to fill (select notes or put the cursor before them)";
        int n = Math.Min(idx.Count, syl.Count);
        Begin("fill lyrics");
        for (int k = 0; k < n; k++) { var x = v.Notes[idx[k]]; x.Lyric = syl[k].Syl; v.Notes[idx[k]] = x; }
        return $"filled {n} note(s)" + (syl.Count > n ? $", {syl.Count - n} syllable(s) left over" : idx.Count > n ? $", {idx.Count - n} note(s) left without new lyric" : "");
    }

    // ------------------------------------------------------------------ selection / clipboard

    public void SelectVocalRange(long a, long b, bool add)
    {
        if (!add) VocalSel.Clear();
        if (b < a) (a, b) = (b, a);
        foreach (var n in Vox.In(a, b + 1)) VocalSel.Add(n.Tick);
    }

    public void SelectAllVocals() { VocalSel.Clear(); foreach (var n in Vox.Notes) VocalSel.Add(n.Tick); }

    public int CopyVocals()
    {
        _vclip = Vox.Notes.Where(n => VocalSel.Contains(n.Tick)).ToList();
        if (_vclip.Count == 0) return 0;
        long min = _vclip[0].Tick;
        for (int i = 0; i < _vclip.Count; i++) { var n = _vclip[i]; n.Tick -= min; _vclip[i] = n; }
        return _vclip.Count;
    }

    public int CutVocals() { int n = CopyVocals(); if (n > 0) DeleteVocalSelection(); return n; }

    public int PasteVocals(long at)
    {
        if (_vclip.Count == 0) return 0;
        Begin("paste vocals");
        VocalSel.Clear();
        long span = _vclip[^1].Tick + Math.Max(1, _vclip[^1].Len);
        Vox.Notes.RemoveAll(n => n.Tick >= at && n.Tick < at + span);
        foreach (var c in _vclip) { var n = c; n.Tick += at; InsertVocal(n); VocalSel.Add(n.Tick); }
        return _vclip.Count;
    }
}
