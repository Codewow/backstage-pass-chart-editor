using System;
using System.Collections.Generic;
using System.Linq;
using BackstagePass.ChartEditor.Model;

namespace BackstagePass.ChartEditor.Editor;

/// <summary>Editing state and operations for one open song. Independent of Unity.</summary>
public partial class EditSession
{
    public SongFolder Song;
    public EditChart Chart;
    public string SourcePath;
    public Dictionary<string, string> Ini;
    public SongOptions Opt;
    public Inst Inst = Inst.Guitar;
    public int Diff = 3;
    public bool Dirty;
    public int Version; // bumped on every change (render caches key off it)
    public bool NewDrumCymbal; // new yellow/blue/green drum notes are cymbals

    public readonly HashSet<(long Tick, int Lane)> Selection = new();
    readonly List<Snapshot> _undo = new(), _redo = new();
    List<Note> _clipboard = new();
    const int MaxUndo = 200;

    public Track Track => Chart.Get(Inst, Diff);
    public bool IsDrums => Inst == Inst.Drums;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;
    public string RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;

    public EditSession(SongFolder song, EditChart chart, string source)
    {
        Song = song; Chart = chart; SourcePath = source;
        Ini = song.ReadIni();
        Opt = SongOptions.FromIni(Ini);
        // Open on the first instrument that has notes.
        for (int i = 0; i < InstInfo.Count; i++)
            if (Chart.Get((Inst)i, 3).Notes.Count > 0) { Inst = (Inst)i; break; }
        if (Enumerable.Range(0, InstInfo.Count).All(i => Chart.Get((Inst)i, 3).Notes.Count == 0) && Chart.Vocals.Notes.Count > 0) VocalMode = true;
    }

    int _maxLane, _maxLaneVersion = -1; Track _maxLaneTrack;
    public int MaxLane
    {
        get
        {
            if (!IsDrums) return 5;
            if (_maxLaneVersion != Version || _maxLaneTrack != Track)
            {
                _maxLane = Opt.FiveLaneDrums || Track.Notes.Any(n => n.Lane == 5) ? 5 : 4;
                _maxLaneVersion = Version; _maxLaneTrack = Track;
            }
            return _maxLane;
        }
    }

    public long HopoThreshold => Opt.HopoThreshold(Chart.Resolution, false);

    NoteStyle[] _styles; int _stylesVersion = -1; Track _stylesTrack;
    public NoteStyle[] Styles()
    {
        if (_styles == null || _stylesVersion != Version || _stylesTrack != Track)
        {
            _styles = NoteTypes.Compute(Track, HopoThreshold);
            _stylesVersion = Version; _stylesTrack = Track;
        }
        return _styles;
    }

    public void SwitchTrack(Inst inst, int diff)
    {
        Inst = inst; Diff = Math.Clamp(diff, 0, 3);
        Selection.Clear();
        VocalMode = false;
    }

    // ------------------------------------------------------------------ undo

    class Snapshot
    {
        public string Label;
        public Inst Inst; public int Diff;
        public Track Track;
        public List<TempoEv> Tempos; public List<TsEv> TimeSigs; public List<SectionEv> Sections;
        public HashSet<(long, int)> Selection;
        public Track[,] All;                     // whole-chart edits (merge)
        public List<TickLine> EventsExtra, SyncExtra;
        public VocalTrack Vocals; public HashSet<long> VocalSel; public bool VocalMode;
    }

    Snapshot Take(string label) => new()
    {
        Label = label, Inst = Inst, Diff = Diff, Track = Track.Clone(),
        Tempos = new(Chart.Tempos), TimeSigs = new(Chart.TimeSigs), Sections = new(Chart.Sections),
        Selection = new(Selection),
        Vocals = Chart.Vocals.Clone(), VocalSel = new(VocalSel), VocalMode = VocalMode,
    };

    Snapshot TakeAll(string label)
    {
        var sn = Take(label);
        sn.All = new Track[InstInfo.Count, 4];
        for (int i = 0; i < InstInfo.Count; i++) for (int d = 0; d < 4; d++) sn.All[i, d] = Chart.Tracks[i, d].Clone();
        sn.EventsExtra = new(Chart.EventsExtra); sn.SyncExtra = new(Chart.SyncExtra);
        return sn;
    }

    void Restore(Snapshot s)
    {
        if (s.All != null)
        {
            for (int i = 0; i < InstInfo.Count; i++) for (int d = 0; d < 4; d++) Chart.Tracks[i, d] = s.All[i, d];
            Chart.EventsExtra.Clear(); Chart.EventsExtra.AddRange(s.EventsExtra);
            Chart.SyncExtra.Clear(); Chart.SyncExtra.AddRange(s.SyncExtra);
        }
        else Chart.Tracks[(int)s.Inst, s.Diff] = s.Track;
        Chart.Tempos.Clear(); Chart.Tempos.AddRange(s.Tempos);
        Chart.TimeSigs.Clear(); Chart.TimeSigs.AddRange(s.TimeSigs);
        Chart.Sections.Clear(); Chart.Sections.AddRange(s.Sections);
        Chart.RebuildTempoMap();
        Inst = s.Inst; Diff = s.Diff;
        Selection.Clear(); foreach (var x in s.Selection) Selection.Add(x);
        Chart.Vocals = s.Vocals.Clone();
        VocalSel.Clear(); foreach (var x in s.VocalSel) VocalSel.Add(x);
        VocalMode = s.VocalMode;
        Dirty = true; Version++;
    }

    /// <summary>Records an undo point. Call before mutating the current track / tempo map / sections.</summary>
    public void Begin(string label)
    {
        _undo.Add(Take(label));
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
        Dirty = true; Version++;
    }

    void Changed() { Version++; Dirty = true; }

    public string Undo()
    {
        if (_undo.Count == 0) return null;
        var s = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        var cur = s.All != null ? TakeAll(s.Label) : Take(s.Label);
        // the redo snapshot must describe the track the undo touches
        cur.Inst = s.Inst; cur.Diff = s.Diff; cur.Track = Chart.Tracks[(int)s.Inst, s.Diff].Clone();
        _redo.Add(cur);
        Restore(s);
        return s.Label;
    }

    public string Redo()
    {
        if (_redo.Count == 0) return null;
        var s = _redo[^1]; _redo.RemoveAt(_redo.Count - 1);
        var cur = s.All != null ? TakeAll(s.Label) : Take(s.Label);
        cur.Inst = s.Inst; cur.Diff = s.Diff; cur.Track = Chart.Tracks[(int)s.Inst, s.Diff].Clone();
        _undo.Add(cur);
        Restore(s);
        return s.Label;
    }

    /// <summary>Imports parts from another copy of the song as one undoable edit. The source chart is not modified.</summary>
    public List<string> ApplyMerge(MergePlan plan)
    {
        _undo.Add(TakeAll("merge"));
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
        Selection.Clear();
        var log = Merger.Apply(Chart, plan);
        Changed();
        return log;
    }

    // ------------------------------------------------------------------ notes

    /// <summary>Adds a note respecting open/fret exclusivity and the chord's existing flags.</summary>
    void PutNote(Track t, Note n)
    {
        if (!IsDrums)
        {
            if (n.Lane == 0) RemoveWhere(t, n.Tick, l => l != 0);
            else t.Remove(n.Tick, 0);
            // a new gem joins the chord's forced/tap state
            for (int i = t.LowerBound(n.Tick); i < t.Notes.Count && t.Notes[i].Tick == n.Tick; i++)
                n.Flags |= t.Notes[i].Flags & (NoteFlags.Forced | NoteFlags.Tap);
        }
        t.Put(n);
    }

    static void RemoveWhere(Track t, long tick, Func<int, bool> lane)
    {
        for (int i = t.LowerBound(tick); i < t.Notes.Count && t.Notes[i].Tick == tick;)
            if (lane(t.Notes[i].Lane)) t.Notes.RemoveAt(i); else i++;
    }

    public bool ToggleNote(long tick, int lane)
    {
        if (lane < 0 || lane > MaxLane) return false;
        var t = Track;
        if (t.Find(tick, lane) >= 0)
        {
            Begin("delete note");
            t.Remove(tick, lane);
            Selection.Remove((tick, lane));
            return false;
        }
        Begin("add note");
        var flags = NoteFlags.None;
        if (IsDrums && NewDrumCymbal && lane >= 2 && lane <= 4) flags |= NoteFlags.Cymbal;
        PutNote(t, new Note(tick, lane, 0, flags));
        return true;
    }

    public void AddNote(long tick, int lane)
    {
        if (lane < 0 || lane > MaxLane || Track.Find(tick, lane) >= 0) return;
        ToggleNote(tick, lane);
    }

    public void DeleteNote(long tick, int lane)
    {
        if (Track.Find(tick, lane) < 0) return;
        Begin("delete note");
        Track.Remove(tick, lane);
        Selection.Remove((tick, lane));
    }

    public int DeleteSelection()
    {
        if (Selection.Count == 0) return 0;
        Begin("delete");
        int n = 0;
        foreach (var (tick, lane) in Selection) if (Track.Remove(tick, lane)) n++;
        Selection.Clear();
        return n;
    }

    /// <summary>Notes the flag/sustain tools act on: the selection, or else every note at <paramref name="cursorTick"/>.</summary>
    List<int> Targets(long cursorTick)
    {
        var t = Track; var res = new List<int>();
        if (Selection.Count > 0)
        {
            for (int i = 0; i < t.Notes.Count; i++) if (Selection.Contains((t.Notes[i].Tick, t.Notes[i].Lane))) res.Add(i);
        }
        else
        {
            for (int i = t.LowerBound(cursorTick); i < t.Notes.Count && t.Notes[i].Tick == cursorTick; i++) res.Add(i);
        }
        return res;
    }

    /// <summary>Toggles forced (N5) or tap (N6) for whole chords containing the targeted notes.</summary>
    public string ToggleChordFlag(NoteFlags flag, long cursorTick)
    {
        if (IsDrums) return "only for guitar-type tracks";
        var t = Track;
        var ticks = Targets(cursorTick).Select(i => t.Notes[i].Tick).Distinct().ToList();
        if (ticks.Count == 0) return "no notes selected or at cursor";
        bool allSet = ticks.All(tk => AllAt(t, tk, flag));
        Begin(flag == NoteFlags.Forced ? "toggle forced" : "toggle tap");
        foreach (var tk in ticks)
            for (int i = t.LowerBound(tk); i < t.Notes.Count && t.Notes[i].Tick == tk; i++)
            {
                var n = t.Notes[i];
                n.Flags = allSet ? n.Flags & ~flag : n.Flags | flag;
                t.Notes[i] = n;
            }
        return $"{(allSet ? "cleared" : "set")} {(flag == NoteFlags.Forced ? "forced" : "tap")} on {ticks.Count} chord(s)";
    }

    static bool AllAt(Track t, long tick, NoteFlags f)
    {
        for (int i = t.LowerBound(tick); i < t.Notes.Count && t.Notes[i].Tick == tick; i++) if (!t.Notes[i].Has(f)) return false;
        return true;
    }

    /// <summary>Drums: toggles cymbal on yellow/blue/green or 2x kick on kicks.</summary>
    public string ToggleDrumFlag(NoteFlags flag, long cursorTick)
    {
        if (!IsDrums) return "only for drums";
        var t = Track;
        var idx = Targets(cursorTick).Where(i => flag == NoteFlags.Cymbal ? t.Notes[i].Lane >= 2 && t.Notes[i].Lane <= 4 : t.Notes[i].Lane == 0).ToList();
        if (idx.Count == 0) return flag == NoteFlags.Cymbal ? "no yellow/blue/green notes targeted" : "no kick targeted";
        bool allSet = idx.All(i => t.Notes[i].Has(flag));
        Begin(flag == NoteFlags.Cymbal ? "toggle cymbal" : "toggle 2x kick");
        foreach (var i in idx) { var n = t.Notes[i]; n.Flags = allSet ? n.Flags & ~flag : n.Flags | flag; t.Notes[i] = n; }
        return $"{(allSet ? "cleared" : "set")} {(flag == NoteFlags.Cymbal ? "cymbal" : "2x kick")} on {idx.Count} note(s)";
    }

    /// <summary>Sets the sustain of every note at <paramref name="tick"/> (chord) to end at <paramref name="endTick"/>.</summary>
    public void SetChordSustain(long tick, long endTick, bool recordUndo)
    {
        if (IsDrums) return;
        var t = Track;
        long len = Math.Max(0, endTick - tick);
        if (recordUndo) Begin("sustain"); else Changed();
        for (int i = t.LowerBound(tick); i < t.Notes.Count && t.Notes[i].Tick == tick; i++)
        {
            var n = t.Notes[i]; n.Len = len; t.Notes[i] = n;
        }
    }

    public string AdjustSustain(long delta, long cursorTick)
    {
        if (IsDrums) return "drums have no sustains";
        var t = Track; var idx = Targets(cursorTick);
        if (idx.Count == 0) return "no notes selected or at cursor";
        Begin("sustain");
        foreach (var i in idx) { var n = t.Notes[i]; n.Len = Math.Max(0, n.Len + delta); t.Notes[i] = n; }
        return $"sustain {(delta > 0 ? "+" : "")}{delta} ticks on {idx.Count} note(s)";
    }

    /// <summary>Moves the selection in time by <paramref name="delta"/> ticks (replacing notes at the destination).</summary>
    public string MoveSelection(long delta, int laneDelta)
    {
        if (Selection.Count == 0) return "nothing selected";
        var t = Track;
        var moving = t.Notes.Where(n => Selection.Contains((n.Tick, n.Lane))).ToList();
        int minLane = IsDrums ? 0 : 1;
        if (moving.Any(n => n.Tick + delta < 0)) return "cannot move before the start";
        if (laneDelta != 0 && moving.Any(n => n.Lane == 0 || n.Lane + laneDelta < Math.Max(1, minLane) || n.Lane + laneDelta > MaxLane)) return "cannot move lanes further";
        Begin("move");
        foreach (var n in moving) t.Remove(n.Tick, n.Lane);
        Selection.Clear();
        foreach (var n in moving)
        {
            var m = n; m.Tick += delta; m.Lane += laneDelta;
            if (IsDrums && (m.Lane < 2 || m.Lane > 4)) m.Flags &= ~NoteFlags.Cymbal;
            PutNote(t, m);
            Selection.Add((m.Tick, m.Lane));
        }
        return $"moved {moving.Count} note(s)";
    }

    // ------------------------------------------------------------------ selection / clipboard

    public void SelectRange(long t0, long t1, int lane0, int lane1, bool add)
    {
        if (!add) Selection.Clear();
        if (t1 < t0) (t0, t1) = (t1, t0);
        if (lane1 < lane0) (lane0, lane1) = (lane1, lane0);
        var t = Track;
        for (int i = t.LowerBound(t0); i < t.Notes.Count && t.Notes[i].Tick <= t1; i++)
        {
            var n = t.Notes[i];
            // open/kick bars span the whole highway: include them whenever the box touches any lane
            if ((n.Lane >= lane0 && n.Lane <= lane1) || n.Lane == 0) Selection.Add((n.Tick, n.Lane));
        }
    }

    public void SelectAll() { Selection.Clear(); foreach (var n in Track.Notes) Selection.Add((n.Tick, n.Lane)); }

    public int Copy()
    {
        _clipboard = Track.Notes.Where(n => Selection.Contains((n.Tick, n.Lane))).ToList();
        if (_clipboard.Count == 0) return 0;
        long min = _clipboard.Min(n => n.Tick);
        for (int i = 0; i < _clipboard.Count; i++) { var n = _clipboard[i]; n.Tick -= min; _clipboard[i] = n; }
        return _clipboard.Count;
    }

    public int Cut() { int n = Copy(); if (n > 0) { DeleteSelection(); } return n; }

    public int Paste(long atTick)
    {
        if (_clipboard.Count == 0) return 0;
        Begin("paste");
        Selection.Clear();
        int n = 0;
        foreach (var c in _clipboard)
        {
            var m = c; m.Tick += atTick;
            if (m.Lane > MaxLane) continue;
            if (IsDrums) { if (m.Lane < 2 || m.Lane > 4) m.Flags &= ~NoteFlags.Cymbal; }
            else m.Flags &= ~(NoteFlags.Cymbal | NoteFlags.DoubleKick);
            PutNote(Track, m);
            Selection.Add((m.Tick, m.Lane));
            n++;
        }
        return n;
    }

    // ------------------------------------------------------------------ star power

    public string ToggleStarPower(long cursorTick)
    {
        var t = Track;
        if (Selection.Count > 0)
        {
            long a = Selection.Min(s => s.Tick), b = Selection.Max(s => s.Tick);
            Begin("star power");
            t.StarPower.RemoveAll(p => p.Tick <= b && p.End > a);
            t.StarPower.Add(new Phrase(a, b - a + 1));
            t.StarPower.Sort((x, y) => x.Tick.CompareTo(y.Tick));
            return $"star power phrase {a}..{b}" + (Diff != 3 ? " (note: the game reads star power from Expert only)" : "");
        }
        int k = t.PhraseAt(cursorTick);
        if (k >= 0) { Begin("remove star power"); t.StarPower.RemoveAt(k); return "star power phrase removed"; }
        return "select notes to make a star power phrase (or put the cursor in one to remove it)";
    }

    // ------------------------------------------------------------------ tempo / time signature / sections

    public void SetTempo(long tick, double bpm)
    {
        Begin("tempo");
        Chart.Tempos.RemoveAll(t => t.Tick == tick);
        Chart.Tempos.Add(new TempoEv(tick, (long)Math.Round(bpm * 1000)));
        Chart.Normalize();
    }

    public bool RemoveTempo(long tick)
    {
        if (tick == 0 || !Chart.Tempos.Any(t => t.Tick == tick)) return false;
        Begin("remove tempo");
        Chart.Tempos.RemoveAll(t => t.Tick == tick);
        Chart.Normalize();
        return true;
    }

    public void SetTimeSig(long tick, int num, int den)
    {
        int exp = 0; while ((1 << exp) < den && exp < 6) exp++;
        Begin("time signature");
        Chart.TimeSigs.RemoveAll(t => t.Tick == tick);
        Chart.TimeSigs.Add(new TsEv(tick, Math.Clamp(num, 1, 64), exp));
        Chart.Normalize();
    }

    public bool RemoveTimeSig(long tick)
    {
        if (tick == 0 || !Chart.TimeSigs.Any(t => t.Tick == tick)) return false;
        Begin("remove time signature");
        Chart.TimeSigs.RemoveAll(t => t.Tick == tick);
        Chart.Normalize();
        return true;
    }

    public void AddSection(long tick, string name)
    {
        Begin("section");
        Chart.Sections.RemoveAll(s => s.Tick == tick);
        Chart.Sections.Add(new SectionEv(tick, name.Replace("\"", "'").Trim()));
        Chart.Sections.Sort((a, b) => a.Tick.CompareTo(b.Tick));
    }

    public bool RemoveSection(long fromTick, long toTick)
    {
        if (!Chart.Sections.Any(s => s.Tick >= fromTick && s.Tick <= toTick)) return false;
        Begin("remove section");
        Chart.Sections.RemoveAll(s => s.Tick >= fromTick && s.Tick <= toTick);
        return true;
    }

    public int NoteCount(Inst i, int d) => Chart.Get(i, d).Notes.Count;
}
