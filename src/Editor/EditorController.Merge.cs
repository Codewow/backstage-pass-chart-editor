using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BackstagePass.ChartEditor.Audio;
using BackstagePass.ChartEditor.Model;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

internal sealed partial class EditorController
{
    sealed class MergeUi
    {
        public SongFolder SourceSong;
        public EditChart Source;
        public CopySummary SourceSum;
        public MergePlan Plan;
        public string OffsetText = "0";
        public string Search = "";
        public bool ShowSearch;
        public string NoteAlign, AudioAlign;
        public double? NoteAlignSec, AudioAlignSec;
        public volatile bool AudioBusy;
        public bool Ghost = true;
        public List<string> Applied;
        public bool CoveredAfterApply;
        // ghost cache
        public double GhostShift = double.NaN; public Inst GhostInst; public int GhostDiff = -1; public int GhostVersion = -1;
        public List<Note> GhostNotes = new();
    }

    MergeUi _merge;
    readonly ConcurrentDictionary<SongFolder, CopySummary> _summaries = new();
    readonly HashSet<SongFolder> _summaryRequested = new();

    void RequestSummaries(IEnumerable<SongFolder> songs)
    {
        var todo = songs.Where(s => _summaryRequested.Add(s)).ToList();
        if (todo.Count == 0) return;
        Task.Run(() => { foreach (var s in todo) _summaries[s] = CopySummary.Of(s); });
    }

    void OpenMerge()
    {
        if (_s == null) return;
        _merge = new MergeUi();
        if (_s.Song.Copies != null) RequestSummaries(_s.Song.Copies.Where(c => c != _s.Song));
    }

    void SelectMergeSource(SongFolder src)
    {
        try
        {
            var chart = ChartFiles.Load(src, out var path);
            if (path == null) { SetStatus($"{src.Name} has no chart to import", true); return; }
            var ini = src.ReadIni();
            var plan = new MergePlan
            {
                Source = chart,
                SourceOpt = SongOptions.FromIni(ini),
                TargetOpt = _s.Opt,
                SourceDelaySec = src.DelayMs / 1000.0,
                TargetDelaySec = _s.Song.DelayMs / 1000.0,
            };
            // default: tick every part the target does not have yet
            for (int i = 0; i < InstInfo.Count; i++)
                for (int d = 0; d < 4; d++)
                    plan.Parts[i, d] = chart.Tracks[i, d].Notes.Count > 0 && _s.Chart.Tracks[i, d].Notes.Count == 0;
            _merge.SourceSong = src; _merge.Source = chart; _merge.Plan = plan;
            _merge.SourceSum = CopySummary.Of(src, chart);
            _merge.NoteAlign = _merge.AudioAlign = null; _merge.NoteAlignSec = _merge.AudioAlignSec = null;
            _merge.Applied = null; _merge.OffsetText = "0";
            _merge.GhostVersion = -1;
            SetStatus($"merge source: {src.RelPath}");
        }
        catch (Exception e) { SetStatus($"could not load {src.Name}: {e.Message}", true); }
    }

    void SetMergeOffset(double sec)
    {
        _merge.Plan.OffsetSec = Math.Round(sec, 4);
        _merge.OffsetText = (_merge.Plan.OffsetSec * 1000).ToString("0.#", CultureInfo.InvariantCulture);
    }

    void RunNoteAlign()
    {
        var p = _merge.Plan;
        var r = Align.ByNotes(p.Source, _s.Chart, p.SourceDelaySec - p.TargetDelaySec);
        _merge.NoteAlign = r.Ok ? r.ToString() : "no shared part with enough notes";
        _merge.NoteAlignSec = r.Ok ? r.OffsetSec : null;
    }

    void RunAudioAlign()
    {
        if (_merge.AudioBusy) return;
        var errors = new List<string>();
        float[] tgt, src;
        try
        {
            var sys = FMODUnity.RuntimeManager.CoreSystem.handle;
            SetStatus("decoding audio of both copies...");
            tgt = AudioAnalysis.Energy(sys, _s.Song.AudioStems(), 900, errors);
            src = AudioAnalysis.Energy(sys, _merge.SourceSong.AudioStems(), 900, errors);
        }
        catch (Exception e) { _merge.AudioAlign = "audio decode failed: " + e.Message; return; }
        if (tgt == null || src == null) { _merge.AudioAlign = "could not decode audio" + (errors.Count > 0 ? ": " + string.Join("; ", errors) : ""); return; }
        var m = _merge;
        m.AudioBusy = true;
        m.AudioAlign = "analysing...";
        Task.Run(() =>
        {
            try
            {
                var r = Align.ByEnvelope(Align.OnsetStrength(src), Align.OnsetStrength(tgt), AudioAnalysis.Hop);
                // audio offset is between the recordings; the note offset must also undo the delays
                m.AudioAlignSec = r.Ok ? r.OffsetSec - (m.Plan.SourceDelaySec - m.Plan.TargetDelaySec) : null;
                m.AudioAlign = r.Ok ? $"audio: {r.OffsetSec * 1000:+0;-0} ms between recordings, correlation {r.Confidence:0.00}, next-best peak {r.Ambiguity * 100:0}% of best" + (errors.Count > 0 ? $" ({errors.Count} stem(s) skipped)" : "") : "audio too short to compare";
            }
            catch (Exception e) { m.AudioAlign = "analysis failed: " + e.Message; }
            finally { m.AudioBusy = false; }
        });
    }

    void ApplyMergePlan()
    {
        var m = _merge;
        if (m?.Plan == null) return;
        bool any = false;
        foreach (var b in m.Plan.Parts) any |= b;
        if (!any && !m.Plan.Sections && !m.Plan.TempoMap) { SetStatus("nothing selected to merge", true); return; }
        m.Applied = _s.ApplyMerge(m.Plan);
        foreach (var l in m.Applied) Plugin.L.LogInfo("merge: " + l);
        var tgtSum = CopySummary.Of(_s.Song, _s.Chart);
        m.CoveredAfterApply = m.SourceSum != null && m.SourceSum.CoveredBy(tgtSum);
        SetStatus($"merged from {m.SourceSong.RelPath} (Ctrl+Z to undo). Save to write it.");
    }

    // ------------------------------------------------------------------ panel

    void DrawMergePanel(bool input)
    {
        float x = 12, w = PanelW - 24, y = TopH + 10;
        Fill(new Rect(0, TopH, PanelW, H - TopH), new Color(0.07f, 0.07f, 0.09f, 0.97f));
        Text(new Rect(x, y, w - 70, 24), "MERGE FROM ANOTHER COPY", _lblBold, new Color(0.5f, 0.85f, 1f));
        if (Button(new Rect(x + w - 66, y, 66, 24), "Close") && input) { _merge = null; return; }
        y += 28;
        var m = _merge;

        if (m.Source == null)
        {
            var copies = _s.Song.Copies?.Where(c => c != _s.Song).ToList() ?? new List<SongFolder>();
            Text(new Rect(x, y, w, 20), copies.Count > 0 ? $"Detected copies of this song ({copies.Count}):" : "No copies detected. Search the library:", _lblSmall); y += 22;
            var list = copies;
            if (copies.Count == 0 || m.ShowSearch)
            {
                var ns = Field(new Rect(x, y, w, 26), m.Search, "cs_mergesearch"); if (input) m.Search = ns;
                y += 30;
                var terms = m.Search.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                list = terms.Length == 0 || _songs == null ? copies
                    : _songs.Where(s => s != _s.Song && terms.All(t => s.SearchKey.Contains(t))).Take(8).ToList();
                RequestSummaries(list);
            }
            foreach (var c in list)
            {
                if (y > H - 90) break;
                _summaries.TryGetValue(c, out var sum);
                if (Button(new Rect(x, y, w, 26), c.RelPath.Length > 46 ? "..." + c.RelPath.Substring(c.RelPath.Length - 44) : c.RelPath) && input) SelectMergeSource(c);
                y += 27;
                Text(new Rect(x + 6, y, w - 6, 18), sum == null ? "reading..." : sum.Error ?? $"{sum.Format} res {sum.Resolution}, {sum.DurationSec:0}s, delay {c.DelayMs}  {sum.Charter}", _lblSmall, new Color(0.75f, 0.75f, 0.8f)); y += 18;
                if (sum != null && sum.Error == null) { Text(new Rect(x + 6, y, w - 6, 18), sum.PartsText(), _lblSmall, new Color(0.6f, 0.9f, 0.7f)); y += 22; }
            }
            if (copies.Count > 0 && !m.ShowSearch)
            {
                if (Button(new Rect(x, y + 4, w, 24), "Search other songs...") && input) m.ShowSearch = true;
            }
            return;
        }

        var p = m.Plan;
        Text(new Rect(x, y, w, 20), m.SourceSong.RelPath, _lblSmall, new Color(1f, 0.9f, 0.5f)); y += 20;
        Text(new Rect(x, y, w, 20), $"{m.SourceSum.Format}, res {p.Source.Resolution} -> {_s.Chart.Resolution}, tempo maps {(Merger.TempoMapsEqual(p.Source, _s.Chart) ? "identical" : "differ")}", _lblSmall); y += 20;
        Text(new Rect(x, y, w, 20), $"delay: source {p.SourceDelaySec * 1000:0} ms, this song {p.TargetDelaySec * 1000:0} ms", _lblSmall); y += 20;
        if (Button(new Rect(x, y, w, 22), "Choose another copy") && input) { m.Source = null; return; }
        y += 26;

        Header(ref y, "ALIGNMENT OFFSET (ms, + = later)");
        var nt = Field(new Rect(x, y, 70, 26), m.OffsetText, "cs_mergeoffset");
        if (input && nt != m.OffsetText)
        {
            m.OffsetText = nt;
            if (double.TryParse(nt.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)) p.OffsetSec = ms / 1000.0;
        }
        float bx = x + 76;
        foreach (var (label, d) in new[] { ("-10", -10), ("-1", -1), ("+1", 1), ("+10", 10) })
        {
            if (Button(new Rect(bx, y, 40, 26), label) && input) SetMergeOffset(p.OffsetSec + d / 1000.0);
            bx += 42;
        }
        if (Button(new Rect(bx, y, x + w - bx, 26), m.Ghost ? "Ghost on" : "Ghost off", m.Ghost) && input) m.Ghost = !m.Ghost;
        y += 30;
        if (Button(new Rect(x, y, 160, 26), "Auto: from notes") && input) RunNoteAlign();
        if (Button(new Rect(x + 164, y, 158, 26), m.AudioBusy ? "Analysing..." : "Auto: from audio", false, !m.AudioBusy) && input) RunAudioAlign();
        y += 28;
        if (m.NoteAlign != null)
        {
            Text(new Rect(x, y, w - 50, 34), m.NoteAlign, _lblSmall, new Color(0.85f, 0.9f, 1f));
            if (m.NoteAlignSec.HasValue && Button(new Rect(x + w - 46, y + 4, 46, 24), "Use") && input) SetMergeOffset(m.NoteAlignSec.Value);
            y += 36;
        }
        if (m.AudioAlign != null)
        {
            Text(new Rect(x, y, w - 50, 34), m.AudioAlign, _lblSmall, new Color(0.85f, 0.9f, 1f));
            if (m.AudioAlignSec.HasValue && Button(new Rect(x + w - 46, y + 4, 46, 24), "Use") && input) SetMergeOffset(m.AudioAlignSec.Value);
            y += 36;
        }

        Header(ref y, "PARTS (source note count; click to toggle)");
        string[] dn = { "E", "M", "H", "X" };
        for (int i = 0; i < InstInfo.Count; i++)
        {
            bool has = Enumerable.Range(0, 4).Any(d => p.Source.Tracks[i, d].Notes.Count > 0);
            if (!has) continue;
            Text(new Rect(x, y, 56, 24), InstInfo.Names[i], _lblSmall);
            for (int d = 3; d >= 0; d--)
            {
                int cnt = p.Source.Tracks[i, d].Notes.Count, tc = _s.Chart.Tracks[i, d].Notes.Count;
                var r = new Rect(x + 56 + (3 - d) * 55, y, 53, 24);
                string label = cnt > 0 ? $"{dn[d]} {cnt}" : $"{dn[d]} -";
                if (Button(r, label, p.Parts[i, d], cnt > 0) && input) p.Parts[i, d] = !p.Parts[i, d];
                if (tc > 0) Fill(new Rect(r.x + 2, r.yMax - 3, r.width - 4, 2), new Color(1f, 0.6f, 0.3f)); // target already has this part
            }
            if (Button(new Rect(x + 278, y, 44, 24), p.Mode[i] == PartMode.Replace ? "repl" : "fill") && input)
                p.Mode[i] = p.Mode[i] == PartMode.Replace ? PartMode.FillMissing : PartMode.Replace;
            y += 26;
        }
        Text(new Rect(x, y, w, 18), "orange bar = this song already has the part; repl/fill = replace or only fill empty parts", _lblSmall, new Color(0.65f, 0.65f, 0.7f)); y += 20;
        bool extras = p.Extras.All(e => e);
        if (Button(new Rect(x, y, 106, 24), extras ? "SP/solos: on" : "SP/solos: off", extras) && input) for (int i = 0; i < p.Extras.Length; i++) p.Extras[i] = !extras;
        if (Button(new Rect(x + 108, y, 106, 24), p.Sections ? "Sections: on" : "Sections: off", p.Sections) && input) p.Sections = !p.Sections;
        if (Button(new Rect(x + 216, y, 106, 24), p.TempoMap ? "Tempo: on" : "Tempo: off", p.TempoMap) && input) p.TempoMap = !p.TempoMap;
        y += 28;

        Header(ref y, "PREVIEW");
        foreach (var line in Merger.Preview(_s.Chart, p).Skip(1))
        {
            if (y > H - 130) { Text(new Rect(x, y, w, 18), "...", _lblSmall); y += 18; break; }
            Text(new Rect(x, y, w, 18), line, _lblSmall, new Color(0.85f, 0.85f, 0.9f)); y += 18;
        }
        y += 4;
        if (Button(new Rect(x, y, w, 30), "Apply merge (undoable)") && input) ApplyMergePlan();
        y += 34;
        if (m.Applied != null)
        {
            Text(new Rect(x, y, w, 18), $"merged: {m.Applied.Count} item(s); see log for details", _lblSmall, new Color(0.6f, 1f, 0.6f)); y += 18;
            if (m.CoveredAfterApply)
                Text(new Rect(x, y, w, 36), $"Every part of this copy is now in '{_s.Song.Name}'. Removing the duplicate folder is up to you.", _lblSmall, new Color(0.6f, 1f, 0.6f));
        }
    }

    // ------------------------------------------------------------------ ghost notes on the highway

    List<Note> MergeGhost()
    {
        var m = _merge;
        if (m?.Source == null || !m.Ghost) return null;
        double shift = m.Plan.ShiftSec;
        if (m.GhostShift != shift || m.GhostInst != _s.Inst || m.GhostDiff != _s.Diff || m.GhostVersion != _s.Version)
        {
            var remap = new TimeRemap(m.Source.Map, _s.Chart, shift, m.Plan.SnapTolSec);
            var t = Merger.RemapTrack(m.Source.Tracks[(int)_s.Inst, _s.Diff], remap, _s.IsDrums, -1, -1, 0, out _, keepFlags: true);
            m.GhostNotes = t.Notes;
            m.GhostShift = shift; m.GhostInst = _s.Inst; m.GhostDiff = _s.Diff; m.GhostVersion = _s.Version;
        }
        return m.GhostNotes;
    }

    void DrawMergeGhost(double tickBot, double tickTop, Color[] cols)
    {
        var ghost = MergeGhost();
        if (ghost == null) return;
        foreach (var n in ghost)
        {
            if (n.Tick < tickBot - 1 || n.Tick > tickTop + 1 || n.Lane > _lanes - 1) continue;
            float y = YOf(Map.TickToSec(n.Tick));
            Rect r = n.Lane == 0 ? new Rect(_hx + 3, y - 4, _hw - 6, 8) : new Rect(_hx + n.Lane * LaneW + 3, y - NoteH / 2 - 2, LaneW - 6, NoteH + 4);
            if (r.y < _hy0 || r.yMax > _hy1) continue;
            var c = cols[Math.Clamp(n.Lane, 0, cols.Length - 1)];
            Outline(r, new Color(c.r, c.g, c.b, 0.85f), 2);
        }
    }
}
