// Round-trip test: source chart (notes.mid / notes.chart) -> editor model -> notes.chart (temp dir)
// -> re-parsed with the BackstagePass loader. The game-ready output of the loader's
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
var tmpRoot = Path.Combine(Path.GetTempPath(), "BackstagePass.ChartEditorTest");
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

// ---- 2. library sample ----
var sw = Stopwatch.StartNew();
var all = SongFolder.Scan(root);
Console.WriteLine($"\nScanned {all.Count} song folders in {sw.ElapsedMilliseconds} ms (chart={all.Count(s => s.HasChart)} mid={all.Count(s => s.HasMid)} none={all.Count(s => !s.HasChart && !s.HasMid)})");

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
