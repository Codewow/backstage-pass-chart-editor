// Round-trip test: source chart (notes.mid / notes.chart) -> editor model -> notes.chart (temp dir)
// -> re-parsed with the Backstage Pass loader. The game-ready output of the loader's
// ChartProcessor must match between the original file and the written one.
// Reads the song library only; writes only into a temp directory.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BackstagePass.ChartEditor.Model;
using BackstagePass.Charts;

var root = args.Length > 0 ? args[0] : (Environment.GetEnvironmentVariable("SONGS_DIR") ?? throw new ArgumentException("Pass the songs folder as the first argument or set SONGS_DIR"));
int perKind = args.Length > 1 ? int.Parse(args[1]) : 25;
var tmpRoot = Path.Combine(Path.GetTempPath(), "BackstagePassChartEditorTest");
Directory.CreateDirectory(tmpRoot);

int failures = 0;
void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("  FAIL " + what); } }

// ---- 1. synthetic chart built through the editor model ----
{
    var c = EditChart.CreateNew();
    var g = c.Get(Inst.Guitar, 3);
    g.Put(new Note(0, 1)); g.Put(new Note(64, 2)); g.Put(new Note(192, 3, 96)); g.Put(new Note(192, 4, 96));
    g.Put(new Note(384, 0)); g.Put(new Note(480, 5, 0, NoteFlags.Forced)); g.Put(new Note(576, 2, 0, NoteFlags.Tap));
    g.StarPower.Add(new Phrase(0, 200));
    var d = c.Get(Inst.Drums, 3);
    d.Put(new Note(0, 0)); d.Put(new Note(0, 2, 0, NoteFlags.Cymbal)); d.Put(new Note(96, 1)); d.Put(new Note(192, 0, 0, NoteFlags.DoubleKick)); d.Put(new Note(192, 3));
    c.Tempos.Add(new TempoEv(768, 150000)); c.TimeSigs.Add(new TsEv(768, 3, 2)); c.Sections.Add(new SectionEv(0, "Intro"));
    c.Normalize();
    var path = Path.Combine(tmpRoot, "synthetic.chart");
    File.WriteAllText(path, ChartIO.Write(c));
    var m = ChartFileReader.Read(path);
    var pc = ChartProcessor.Process(m, new ChartOptions());
    var ex = pc.Guitar.Diffs[3].Notes;
    Console.WriteLine("synthetic: " + string.Join(" ", ex.Select(n => $"{n.Tick}:{n.Mask:X2}/{n.Style}")));
    Check(ex.Count == 6, "synthetic guitar chord count");
    Check(ex[1].Style == 1, "natural hopo at 64");
    Check(ex[2].Mask == 0x18 && ex[2].SustainCount == 1, "chord with sustain");
    Check(ex[3].Mask == 0x01, "open note");
    Check(ex[4].Style == 1, "forced (flipped strum->hopo) at 480");
    Check(ex[5].Style == 2, "tap at 576");
    var dr = pc.Drums.Diffs[3];
    Console.WriteLine("synthetic drums: " + string.Join(" ", dr.Select(n => $"{n.Tick}:{n.Lanes:X2}/{n.Flags}")));
    Check(dr.Count == 3 && dr[0].Lanes == (byte)(DrumHit.Kick | DrumHit.YellowCymbal) && dr[2].Flags == 1, "drums kick+cymbal / 2x kick");
    Check(m.Tempos.Count == 2 && m.TimeSigs.Count == 2 && m.Sections.Count == 1 && pc.Guitar.StarPower.Count == 1, "sync/sections/sp");
}

// ---- 1b. editing operations + save/backup behaviour in a throwaway song folder ----
var sw = Stopwatch.StartNew();
var all = SongFolder.Scan(root);
var scanMs = sw.ElapsedMilliseconds;
{
    var folder = Path.Combine(tmpRoot, "FakeSong");
    if (Directory.Exists(folder)) Directory.Delete(folder, true);
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(folder, "song.ini"), "[song]\nname = Fake\nartist = Tester\ncharter = me\n");
    var song = SongFolder.Scan(tmpRoot).Single(s => s.Folder == folder);
    var chart = ChartFiles.Load(song, out var src);
    Check(src == null && chart.Tempos.Count == 1 && chart.Tempos[0].MilliBpm == 120000, "new chart defaults");
    var es = new BackstagePass.ChartEditor.Editor.EditSession(song, chart, src);
    es.ToggleNote(0, 1); es.ToggleNote(0, 2); es.ToggleNote(192, 0); es.ToggleNote(192, 3); // fret replaces open
    Check(es.Track.Notes.Count == 3 && es.Track.Find(192, 0) < 0, "open/fret exclusivity");
    es.SelectRange(0, 0, 0, 5, false);
    Check(es.Selection.Count == 2, "box select");
    es.ToggleChordFlag(NoteFlags.Forced, 0);
    Check(es.Track.Notes.Where(n => n.Tick == 0).All(n => n.Has(NoteFlags.Forced)), "forced on chord");
    Check(es.Copy() == 2 && es.Paste(768) == 2 && es.Track.Notes.Count == 5, "copy/paste");
    es.SetChordSustain(768, 960, true);
    Check(es.Track.Notes.Where(n => n.Tick == 768).All(n => n.Len == 192), "chord sustain");
    Check(es.MoveSelection(96, 0).StartsWith("moved") && es.Track.Find(864, 1) >= 0, "move selection");
    es.ToggleStarPower(0);
    Check(es.Track.StarPower.Count == 1 && es.Track.StarPower[0].Tick == 864, "star power from selection");
    es.SetTempo(768, 140); es.SetTimeSig(768, 7, 8); es.AddSection(0, "Intro");
    int before = es.Track.Notes.Count;
    es.Undo(); es.Undo(); es.Undo();
    Check(es.Chart.Tempos.Count == 1 && es.Chart.TimeSigs.Count == 1 && es.Chart.Sections.Count == 0, "undo sync edits");
    es.Redo();
    Check(es.Chart.Tempos.Count == 2 && es.Chart.Map.TickToSec(768) == 2.0, "redo tempo");
    es.SwitchTrack(Inst.Drums, 3); es.NewDrumCymbal = true;
    es.ToggleNote(0, 0); es.ToggleNote(0, 2); es.ToggleDrumFlag(NoteFlags.DoubleKick, 0);
    Check(es.Track.Notes.Count == 2 && es.Track.Notes[1].Has(NoteFlags.Cymbal) && es.Track.Notes[0].Has(NoteFlags.DoubleKick), "drum note flags");
    es.Undo();
    Check(es.Inst == Inst.Drums && !es.Track.Notes[0].Has(NoteFlags.DoubleKick), "undo drum flag");

    // save #1 creates notes.chart without backup; save #2 backs up first
    var msg1 = ChartFiles.Save(song, es.Chart, false);
    var msg2 = ChartFiles.Save(song, es.Chart, false);
    var baks = Directory.GetFiles(folder, "notes.chart.bak-*");
    Check(File.Exists(song.ChartPath) && baks.Length == 1 && !msg1.Contains("backup") && msg2.Contains("backup"), $"backup on overwrite ({msg1} | {msg2})");
    Check(File.ReadAllText(baks[0]) == File.ReadAllText(song.ChartPath), "backup content");
    Check(!Directory.GetFiles(folder, "*.tmp-editor").Any(), "no temp files left");
    // notes.mid is renamed (never deleted) only when asked
    var someMid = all.FirstOrDefault(s => s.HasMid);
    if (someMid != null)
    {
        File.Copy(SongFolder.FindFile(someMid.Folder, "notes.mid"), Path.Combine(folder, "notes.mid"));
        song.Refresh();
        ChartFiles.Save(song, es.Chart, false);
        Check(File.Exists(Path.Combine(folder, "notes.mid")), "mid kept when not asked");
        var msg3 = ChartFiles.Save(song, es.Chart, true);
        Check(!File.Exists(Path.Combine(folder, "notes.mid")) && Directory.GetFiles(folder, "notes.mid.bak-*").Length == 1, "mid moved to backup: " + msg3);
    }
    var reread = ChartFiles.Load(song, out _);
    Check(reread.Get(Inst.Guitar, 3).Notes.Count == before && reread.Get(Inst.Drums, 3).Notes.Count == 2, "reload saved chart");
    var pcs = ChartProcessor.Process(ChartFileReader.Read(song.ChartPath), new ChartOptions());
    Check(pcs.Guitar.Diffs[3].Notes.Count == 3 && pcs.Guitar.StarPower.Count == 1, "saved chart readable by loader");
    Console.WriteLine($"edit/save tests done ({Directory.GetFiles(folder).Length} files in temp song folder)");
}

// ---- 2. library sample ----
Console.WriteLine($"\nScanned {all.Count} song folders in {scanMs} ms (chart={all.Count(s => s.HasChart)} mid={all.Count(s => s.HasMid)} none={all.Count(s => !s.HasChart && !s.HasMid)})");

List<SongFolder> Pick(IEnumerable<SongFolder> src)
{
    var l = src.ToList();
    if (l.Count <= perKind) return l;
    double step = l.Count / (double)perKind;
    return Enumerable.Range(0, perKind).Select(i => l[(int)(i * step)]).ToList();
}
var mids = Pick(all.Where(s => s.HasMid));
var charts = Pick(all.Where(s => s.HasChart && !s.HasMid));

int ok = 0, songFail = 0; long notesCompared = 0;
foreach (var (song, isMid) in mids.Select(s => (s, true)).Concat(charts.Select(s => (s, false))))
{
    int before = failures;
    try
    {
        var ini = song.ReadIni();
        var opt = SongOptions.FromIni(ini);
        var co = new ChartOptions { HopoThresholdTicks = opt.HopoFrequency, EighthNoteHopo = opt.EighthNoteHopo, SustainCutoffTicks = opt.SustainCutoff, ProDrums = opt.ProDrums, FiveLaneDrums = opt.FiveLaneDrums };
        var srcPath = isMid ? SongFolder.FindFile(song.Folder, "notes.mid") : SongFolder.FindFile(song.Folder, "notes.chart");
        var srcModel = isMid ? MidiReader.Read(srcPath) : ChartFileReader.Read(srcPath);
        var a = ChartProcessor.Process(srcModel, co);

        var edit = isMid ? MidiImport.Load(srcPath, ini) : ChartIO.Read(srcPath);
        var text = ChartIO.Write(edit);
        var outPath = Path.Combine(tmpRoot, "out.chart");
        File.WriteAllText(outPath, text);
        var outModel = ChartFileReader.Read(outPath);
        var b = ChartProcessor.Process(outModel, co);

        string tag = $"[{(isMid ? "mid" : "chart")}] {song.RelPath}";
        notesCompared += CompareAll(a, b, tag);

        // Writer idempotence: write -> read -> write gives identical text.
        var text2 = ChartIO.Write(ChartIO.Parse(text.Split("\r\n")));
        Check(text == text2, $"{tag}: write/read/write not idempotent");

        if (failures == before) ok++; else songFail++;
    }
    catch (Exception e) { failures++; songFail++; Console.WriteLine($"  FAIL {song.RelPath}: {e.GetType().Name}: {e.Message}"); }
}
Console.WriteLine($"\nRound trip: {ok} ok, {songFail} with differences, {mids.Count} mid + {charts.Count} chart sources, {notesCompared} notes compared, total check failures={failures}");

// ---- 4. duplicates, time remap, auto-align, merge ----
{
    // 4a. grouping on the real library
    var swd = Stopwatch.StartNew();
    var groups = Duplicates.Find(all);
    Console.WriteLine($"\nDuplicates: {groups.Count} groups covering {groups.Sum(g => g.Count)} folders ({swd.ElapsedMilliseconds} ms)");
    var keyOnly = all.GroupBy(x => x.DupKey).Count(g => g.Count() > 1);
    Console.WriteLine($"  (name-only matches: {keyOnly} groups; length check split/removed {keyOnly - groups.Count} net)");
    foreach (var g in groups.OrderByDescending(g => g.Count).ThenBy(g => g[0].Name).Take(12))
    {
        Console.WriteLine($"  x{g.Count} {g[0].Artist} - {g[0].Name}");
        foreach (var c in g.Take(4))
        {
            var sum = CopySummary.Of(c);
            Console.WriteLine($"      {c.RelPath}  [{sum.Format} res {sum.Resolution}, {sum.DurationSec:0}s, delay {c.DelayMs}] {sum.PartsText()}");
        }
    }
    Check(Duplicates.Normalize("The Beatles") == Duplicates.Normalize("Beatles"), "norm: leading The");
    Check(Duplicates.Normalize("Motörhead") == Duplicates.Normalize("Motorhead"), "norm: diacritics");
    Check(Duplicates.Normalize("Song Name (Live)") == Duplicates.Normalize("song name"), "norm: suffix");
    Check(Duplicates.Normalize("Rock & Roll") == Duplicates.Normalize("Rock and Roll!"), "norm: & and punctuation");

    // 4b. remap
    var a = EditChart.CreateNew(192, 120);
    var same = EditChart.CreateNew(192, 120);
    var r1 = new TimeRemap(a.Map, same, 0);
    Check(Enumerable.Range(0, 5000).All(t => r1.Tick(t * 7) == t * 7), "remap identity");
    var hi = EditChart.CreateNew(480, 120);
    var r2 = new TimeRemap(a.Map, hi, 0);
    Check(r2.Tick(192) == 480 && r2.Tick(96) == 240 && r2.Tick(12) == 30, "remap 192->480");
    Check(r2.Tick(1) == 0, "1 tick off-grid (2.6 ms) snaps to the 480 grid within the 3 ms tolerance");
    var a240 = EditChart.CreateNew(192, 240); // 1 tick = 1.3 ms at 240 BPM -> 2.5 ticks at 480 = 1.3 ms < 3 ms
    Check(new TimeRemap(a240.Map, EditChart.CreateNew(480, 240), 0, 0.001).Tick(1) is 2 or 3, "no snap with a tight tolerance");
    Check(r2.Tick(64) == 160, "remap triplet 192->480");
    var slow = EditChart.CreateNew(192, 60);
    var r3 = new TimeRemap(a.Map, slow, 0);
    Check(r3.Tick(768) == 384 && r3.Tick(100) == 50, "remap 120->60 BPM");
    var r4 = new TimeRemap(a.Map, same, 0.5); // e.g. source delay 500 ms, target 0
    Check(r4.Tick(0) == 192 && r4.Tick(192) == 384, "remap with delay shift");
    var varTempo = EditChart.CreateNew(192, 120);
    varTempo.Tempos.Add(new TempoEv(768, 180000)); varTempo.Normalize();
    var r5 = new TimeRemap(a.Map, varTempo, 0);
    // 4 s at 120 BPM = tick 1536 in source; target: 2 s to tick 768, then 2 s at 180 BPM = 1152 ticks -> 1920
    Check(r5.Tick(1536) == 1920, $"remap across tempo change ({r5.Tick(1536)})");
    var odd = new TimeRemap(a.Map, same, 0.0013); // 1.3 ms: snaps back to the grid
    Check(odd.Tick(192) == 192, "snap within tolerance");
    var off = new TimeRemap(a.Map, same, 0.010);  // 10 ms: kept exact
    Check(off.Tick(192) == 196, $"no snap beyond tolerance ({off.Tick(192)})");

    // 4c. auto-align on synthetic offsets using a real chart's onsets
    var realChart = ChartFiles.Load(charts.First(c => ChartIO.Read(SongFolder.FindFile(c.Folder, "notes.chart")).Get(Inst.Guitar, 3).Notes.Count > 200), out _);
    var on = Align.Onsets(realChart, realChart.Get(Inst.Guitar, 3));
    var rng = new Random(1);
    foreach (var shift in new[] { 0.0, 0.237, -1.5, 4.321 })
    {
        var tgtOn = on.Where(_ => rng.NextDouble() > 0.1).Select(x => x + shift + (rng.NextDouble() - 0.5) * 0.006).ToList();
        var res = Align.ByOnsets(on, tgtOn);
        Console.WriteLine($"  align onsets, true {shift * 1000:+0;-0} ms -> {res}");
        Check(Math.Abs(res.OffsetSec - shift) < 0.004 && res.Confidence > 0.8, $"onset align {shift}");
    }
    // audio-envelope alignment on a synthetic click track
    {
        double len = 60, shift = 0.237; double hop = 0.01;
        var clicks = new List<double>(); double tt = 0.3; while (tt < len - 1) { clicks.Add(tt); tt += 0.12 + rng.NextDouble() * 0.5; }
        float[] Render(double sh)
        {
            var e = new float[(int)(len / hop)];
            for (int i = 0; i < e.Length; i++) e[i] = 0.001f * (float)rng.NextDouble();
            foreach (var c in clicks) { int k = (int)Math.Round((c + sh) / hop); if (k >= 0 && k + 3 < e.Length) { e[k] += 1; e[k + 1] += 0.5f; e[k + 2] += 0.25f; } }
            return e;
        }
        var res = Align.ByEnvelope(Align.OnsetStrength(Render(0)), Align.OnsetStrength(Render(shift)), hop);
        Console.WriteLine($"  align audio envelope, true +237 ms -> {res}");
        Check(Math.Abs(res.OffsetSec - shift) < 0.011, "envelope align");
    }

    // 4d. merge from a different-resolution/tempo copy with undo/redo
    var tgt = EditChart.CreateNew(480, 100);
    var srcC = EditChart.CreateNew(192, 120);
    var sg = srcC.Get(Inst.Guitar, 3);
    for (int k = 0; k < 64; k++) sg.Put(new Note(k * 96, 1 + k % 5, k % 8 == 0 ? 192 : 0, k % 7 == 3 ? NoteFlags.Forced : NoteFlags.None));
    sg.StarPower.Add(new Phrase(0, 768));
    srcC.Get(Inst.Drums, 3).Put(new Note(0, 0)); srcC.Get(Inst.Drums, 3).Put(new Note(96, 2, 0, NoteFlags.Cymbal));
    srcC.Sections.Add(new SectionEv(768, "Verse"));
    srcC.Normalize();
    var srcStyles = NoteTypes.Compute(sg, 65);
    var fake = new SongFolder { Folder = tmpRoot, Name = "merge-test" };
    var ses = new BackstagePass.ChartEditor.Editor.EditSession(fake, tgt, null);
    tgt.Get(Inst.Drums, 3).Put(new Note(0, 1));
    var plan = new MergePlan { Source = srcC, OffsetSec = 0.25, Sections = true };
    for (int d = 0; d < 4; d++) { plan.Parts[(int)Inst.Guitar, d] = true; plan.Parts[(int)Inst.Drums, d] = true; }
    plan.Mode[(int)Inst.Drums] = PartMode.FillMissing;
    foreach (var line in Merger.Preview(tgt, plan)) Console.WriteLine("  preview: " + line);
    var log = ses.ApplyMerge(plan);
    var tg = tgt.Get(Inst.Guitar, 3);
    Check(tg.Notes.Count == 64 && tgt.Get(Inst.Drums, 3).Notes.Count == 1, "merge counts / fill-missing kept target drums");
    // timing: every note keeps its absolute time (+250 ms)
    bool timesOk = true;
    for (int k = 0; k < 64; k++)
    {
        double want = srcC.Map.TickToSec(sg.Notes[k].Tick) + 0.25, got = tgt.Map.TickToSec(tg.Notes[k].Tick);
        if (Math.Abs(want - got) > 0.0016) timesOk = false;
    }
    Check(timesOk, "merged note times");
    var tgtStyles = NoteTypes.Compute(tg, 65 * 480 / 192);
    Check(Enumerable.Range(0, 64).All(k => tgtStyles[k] == srcStyles[k]), "strum/HOPO preserved across tempo/resolution change");
    Check(tg.StarPower.Count == 1 && tgt.Sections.Count == 1, "merged star power + sections");
    Check(Math.Abs(tgt.Map.TickToSec(tgt.Sections[0].Tick) - 2.25) < 0.002, "section time");
    ses.Undo();
    Check(tgt.Get(Inst.Guitar, 3).Notes.Count == 0 && tgt.Get(Inst.Drums, 3).Notes.Count == 1 && tgt.Sections.Count == 0, "merge undo");
    ses.Redo();
    Check(tgt.Get(Inst.Guitar, 3).Notes.Count == 64 && tgt.Sections.Count == 1, "merge redo");
    Check(srcC.Get(Inst.Guitar, 3).Notes.Count == 64 && srcC.Resolution == 192, "source untouched");
    // tempo-map import keeps existing target notes in place
    var t2 = EditChart.CreateNew(480, 100);
    t2.Get(Inst.Bass, 3).Put(new Note(4800, 2)); t2.Normalize();
    double bassSec = t2.Map.TickToSec(4800);
    var plan2 = new MergePlan { Source = srcC, TempoMap = true };
    plan2.Parts[(int)Inst.Guitar, 3] = true;
    Merger.Apply(t2, plan2);
    Check(t2.Tempos[0].MilliBpm == 120000 && Math.Abs(t2.Map.TickToSec(t2.Get(Inst.Bass, 3).Notes[0].Tick) - bassSec) < 0.001
          && t2.Get(Inst.Guitar, 3).Notes[1].Tick == 240, "tempo map import");

    // 4e. note-based auto-align across real duplicate copies (report only)
    int shown = 0;
    foreach (var g in groups)
    {
        if (shown >= 8) break;
        try
        {
            var A = ChartFiles.Load(g[0], out var sa); var B = ChartFiles.Load(g[1], out var sb);
            if (sa == null || sb == null) continue;
            var res = Align.ByNotes(A, B, (g[0].DelayMs - g[1].DelayMs) / 1000.0);
            if (!res.Ok) continue;
            shown++;
            Console.WriteLine($"  copies {g[0].Name}: {Path.GetFileName(Path.GetDirectoryName(g[0].Folder))} -> {Path.GetFileName(Path.GetDirectoryName(g[1].Folder))}: {res}");
        }
        catch { }
    }
}

// ---- 3. notes.mid writer: whole MIDI part of the library (or the sample with "sample" as 3rd arg) ----
{
    var midSet = args.Length > 2 && args[2] == "sample" ? mids : all.Where(s => s.HasMid).ToList();
    int same = 0, regenOk = 0, bad = 0, verbatimTracks = 0; long regenNotes = 0;
    int before3 = failures;
    var outMid = Path.Combine(tmpRoot, "out.mid");
    foreach (var song in midSet)
    {
        int f0 = failures;
        string tag = $"[mid-writer] {song.RelPath}";
        try
        {
            var ini = song.ReadIni();
            var opt = SongOptions.FromIni(ini);
            var co = new ChartOptions { HopoThresholdTicks = opt.HopoFrequency, EighthNoteHopo = opt.EighthNoteHopo, SustainCutoffTicks = opt.SustainCutoff, ProDrums = opt.ProDrums, FiveLaneDrums = opt.FiveLaneDrums };
            var path = SongFolder.FindFile(song.Folder, "notes.mid");
            var orig = File.ReadAllBytes(path);
            var edit = MidiImport.Load(path, ini);
            if (edit.Origin == null) { Check(false, tag + ": no origin"); continue; }
            if (edit.Origin.File.Format == 0) { Console.WriteLine($"  skip type-0 MIDI {song.RelPath}"); continue; }

            // a) nothing edited -> identical file (all chunks verbatim; header rebuilt the same way)
            var r0 = MidiWriter.Write(edit, opt);
            var origFile = MidiFile.Parse(orig);
            bool chunksSame = r0.Bytes.AsSpan(14).SequenceEqual(orig.AsSpan(8 + ((orig[4] << 24) | (orig[5] << 16) | (orig[6] << 8) | orig[7])));
            Check(chunksSame && r0.Regenerated.Count == 0, $"{tag}: unedited save not identical (regenerated: {string.Join(",", r0.Regenerated)})");
            if (r0.Bytes.AsSpan().SequenceEqual(orig)) same++;

            // b) every editable track regenerated -> same game data; other tracks byte-identical
            var r1 = MidiWriter.Write(edit, opt, forceRegenerate: true);
            File.WriteAllBytes(outMid, r1.Bytes);
            var a = ChartProcessor.Process(MidiReader.Read(path), co);
            var bm = MidiReader.Read(outMid);
            var b = ChartProcessor.Process(bm, co);
            regenNotes += CompareAll(a, b, tag);
            var va = a.Model.VenueText; var vb = bm.VenueText;
            Check(va.Count == vb.Count && va.Zip(vb).All(x => x.First == x.Second), $"{tag}: venue text {va.Count} vs {vb.Count}");
            var outFile = MidiFile.Parse(r1.Bytes);
            var editable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PART GUITAR", "T1 GEMS", "PART BASS", "PART RHYTHM", "PART DRUMS", "EVENTS" };
            var oc = origFile.Chunks; var nc = outFile.Chunks;
            int firstTrack = oc.FindIndex(c => c.IsTrack);
            for (int i = 0; i < oc.Count; i++)
            {
                if (i == firstTrack || (oc[i].IsTrack && editable.Contains(oc[i].Name ?? ""))) continue;
                if (i < nc.Count && oc[i].Raw.AsSpan().SequenceEqual(nc[i].Raw)) verbatimTracks++;
                else Check(false, $"{tag}: track '{oc[i].Name}' not byte-identical");
            }
            // regenerated tracks keep every non-gameplay event (animations, text events...)
            for (int i = 0; i < oc.Count; i++)
            {
                if (!oc[i].IsTrack || i >= nc.Count) continue;
                int keepA = oc[i].Events.Count(e => !e.IsNote && !e.IsSysex && !(e.IsMeta && e.MetaType is 0x2F or 0x51 or 0x58));
                int keepB = nc[i].Events.Count(e => !e.IsNote && !e.IsSysex && !(e.IsMeta && e.MetaType is 0x2F or 0x51 or 0x58));
                if (keepA != keepB) Check(false, $"{tag}: track '{oc[i].Name}' meta events {keepA} -> {keepB}");
            }
            if (failures == f0) regenOk++; else bad++;
        }
        catch (Exception e) { bad++; Check(false, $"{tag}: {e.GetType().Name}: {e.Message}"); }
    }
    Console.WriteLine($"\nMIDI writer: {midSet.Count} files; unedited save byte-identical: {same}; regenerated OK: {regenOk}, with differences: {bad}; {regenNotes} notes compared; {verbatimTracks} other tracks verified byte-identical");
}

return failures == 0 ? 0 : 1;

long CompareAll(ProcessedChart a, ProcessedChart b, string tag)
{
    long n = 0;
    void Fail(string what) => Check(false, $"{tag}: {what}");
    bool Near(long x, long y) => Math.Abs(x - y) <= 1000; // 1 ms (tempo is stored in milli-BPM in .chart)

    var ma = a.Model; var mb = b.Model;
    if (ma.Tempos.Count != mb.Tempos.Count || ma.Tempos.Zip(mb.Tempos).Any(p => p.First.Tick != p.Second.Tick)) Fail($"tempo ticks {ma.Tempos.Count} vs {mb.Tempos.Count}");
    if (ma.TimeSigs.Count != mb.TimeSigs.Count || ma.TimeSigs.Zip(mb.TimeSigs).Any(p => p.First != p.Second)) Fail($"time sigs {ma.TimeSigs.Count} vs {mb.TimeSigs.Count}");
    if (ma.Sections.Count != mb.Sections.Count || ma.Sections.Zip(mb.Sections).Any(p => p.First.Tick != p.Second.Tick || p.First.Name != p.Second.Name)) Fail($"sections {ma.Sections.Count} vs {mb.Sections.Count}");

    foreach (var (ga, gb, name) in new[] { (a.Guitar, b.Guitar, "guitar"), (a.Bass, b.Bass, "bass") })
    {
        for (int d = 0; d < 4; d++)
        {
            var da = ga.Diffs[d]; var db = gb.Diffs[d];
            if (da.Notes.Count != db.Notes.Count) { Fail($"{name}[{d}] note count {da.Notes.Count} vs {db.Notes.Count}"); continue; }
            int bad = 0; string first = null;
            for (int i = 0; i < da.Notes.Count; i++)
            {
                var x = da.Notes[i]; var y = db.Notes[i];
                bool same = x.Tick == y.Tick && x.Mask == y.Mask && x.Style == y.Style && x.SustainCount == y.SustainCount && Near(x.Us, y.Us);
                for (int k = 0; same && k < x.SustainCount; k++)
                {
                    var sx = da.Sustains[x.SustainIndex + k]; var sy = db.Sustains[y.SustainIndex + k];
                    same = sx.Mask == sy.Mask && sx.EndTick == sy.EndTick;
                }
                if (!same) { bad++; first ??= $"t={x.Tick} mask {x.Mask:X2}/{y.Mask:X2} style {x.Style}/{y.Style} sus {x.SustainCount}/{y.SustainCount}"; }
                n++;
            }
            if (bad > 0) Fail($"{name}[{d}] {bad} notes differ, first: {first}");
        }
        CompareRanges(ga.StarPower, gb.StarPower, $"{name} star power");
        CompareRanges(ga.Solos, gb.Solos, $"{name} solos");
    }
    for (int d = 0; d < 4; d++)
    {
        var da = a.Drums.Diffs[d]; var db = b.Drums.Diffs[d];
        if (da.Count != db.Count) { Fail($"drums[{d}] count {da.Count} vs {db.Count}"); continue; }
        int bad = 0; string first = null;
        for (int i = 0; i < da.Count; i++)
        {
            var x = da[i]; var y = db[i];
            if (x.Tick != y.Tick || x.Lanes != y.Lanes || x.Flags != y.Flags || !Near(x.Us, y.Us)) { bad++; first ??= $"t={x.Tick} lanes {x.Lanes:X2}/{y.Lanes:X2} flags {x.Flags}/{y.Flags}"; }
            n++;
        }
        if (bad > 0) Fail($"drums[{d}] {bad} differ, first: {first}");
    }
    CompareRanges(a.Drums.StarPower, b.Drums.StarPower, "drum star power");
    CompareRanges(a.Drums.Solos, b.Drums.Solos, "drum solos");
    CompareRanges(a.Drums.Activations, b.Drums.Activations, "drum fills");
    return n;

    void CompareRanges(List<(long StartUs, long EndUs)> x, List<(long StartUs, long EndUs)> y, string what)
    {
        if (x.Count != y.Count) { Fail($"{what} count {x.Count} vs {y.Count}"); return; }
        for (int i = 0; i < x.Count; i++)
            if (!Near(x[i].StartUs, y[i].StartUs) || !Near(x[i].EndUs, y[i].EndUs)) { Fail($"{what}[{i}] {x[i]} vs {y[i]}"); return; }
    }
}
