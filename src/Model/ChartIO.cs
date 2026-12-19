using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace BackstagePass.ChartEditor.Model;

/// <summary>Reads and writes Clone Hero / Moonscraper .chart files.</summary>
public static class ChartIO
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ reading

    public static EditChart Read(string path) => Parse(File.ReadAllLines(path));

    public static EditChart Parse(IEnumerable<string> lines)
    {
        var c = new EditChart();
        string section = null;
        List<string> unknown = null;
        // per-track flag markers collected while reading, applied once the section is complete
        var pendingFlags = new Dictionary<(int, int), List<(long Tick, int N, string Raw)>>();

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                section = line.Substring(1, line.Length - 2).Trim();
                unknown = null;
                if (section != "Song" && section != "SyncTrack" && section != "Events" && TrackKey(section) == null)
                {
                    unknown = new List<string>();
                    c.UnknownSections.Add((section, unknown));
                }
                continue;
            }
            if (line == "{" || line == "}") continue;
            if (section == null) continue;
            if (unknown != null) { unknown.Add(line); continue; }

            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line.Substring(0, eq).Trim();
            var val = line.Substring(eq + 1).Trim();

            if (section == "Song")
            {
                c.SongProps.Add(new KeyValuePair<string, string>(key, val));
                if (key == "Resolution" && long.TryParse(val.Trim('"'), NumberStyles.Integer, Inv, out var r) && r > 0) c.Resolution = r;
                continue;
            }
            if (!long.TryParse(key, NumberStyles.Integer, Inv, out var tick)) continue;
            var p = val.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;

            if (section == "SyncTrack")
            {
                if (p[0] == "B" && p.Length > 1 && long.TryParse(p[1], NumberStyles.Integer, Inv, out var mbpm) && mbpm > 0)
                    c.Tempos.Add(new TempoEv(tick, mbpm));
                else if (p[0] == "TS" && p.Length > 1 && int.TryParse(p[1], NumberStyles.Integer, Inv, out var num) && num > 0)
                    c.TimeSigs.Add(new TsEv(tick, num, p.Length > 2 && int.TryParse(p[2], NumberStyles.Integer, Inv, out var de) ? de : 2));
                else c.SyncExtra.Add(new TickLine(tick, val));
                continue;
            }
            if (section == "Events")
            {
                if (p[0] == "E")
                {
                    var text = val.Substring(1).Trim();
                    var unq = text.Trim('"').Trim();
                    if (unq.StartsWith("section ", StringComparison.OrdinalIgnoreCase)) { c.Sections.Add(new SectionEv(tick, unq.Substring(8).Trim())); continue; }
                }
                c.EventsExtra.Add(new TickLine(tick, val));
                continue;
            }

            var tk = TrackKey(section).Value;
            var track = c.Tracks[(int)tk.Inst, tk.Diff];
            bool drums = tk.Inst == Inst.Drums;
            if (p[0] == "N" && p.Length >= 3 && int.TryParse(p[1], NumberStyles.Integer, Inv, out var n) && long.TryParse(p[2], NumberStyles.Integer, Inv, out var len))
            {
                if (len < 0) len = 0;
                if (!drums)
                {
                    if (n >= 0 && n <= 4) AddNote(track, new Note(tick, n + 1, len));
                    else if (n == 7) AddNote(track, new Note(tick, 0, len));
                    else if (n == 5 || n == 6) Pending(pendingFlags, tk, tick, n, val);
                    else track.Extra.Add(new TickLine(tick, val));
                }
                else
                {
                    if (n >= 0 && n <= 5) AddNote(track, new Note(tick, n, len));
                    else if (n == 32) Pending(pendingFlags, tk, tick, n, val); // resolved after plain kicks are known
                    else if (n >= 66 && n <= 68) Pending(pendingFlags, tk, tick, n, val);
                    else track.Extra.Add(new TickLine(tick, val));
                }
            }
            else if (p[0] == "S" && p.Length >= 3 && p[1] == "2" && long.TryParse(p[2], NumberStyles.Integer, Inv, out var spLen))
                track.StarPower.Add(new Phrase(tick, Math.Max(0, spLen)));
            else
                track.Extra.Add(new TickLine(tick, val));
        }

        // Resolve per-tick flag markers.
        foreach (var ((inst, diff), list) in pendingFlags)
        {
            var t = c.Tracks[inst, diff];
            t.Sort();
            foreach (var (tick, n, rawVal) in list)
            {
                bool applied = false;
                if (n == 32)
                {
                    int k = t.Find(tick, 0);
                    if (k < 0) { t.Put(new Note(tick, 0, 0, NoteFlags.DoubleKick)); applied = true; }
                    else applied = true; // plain kick already there: identical result in game
                    continue;
                }
                var flag = n == 5 ? NoteFlags.Forced : n == 6 ? NoteFlags.Tap : NoteFlags.Cymbal;
                int lane = n == 66 ? 2 : n == 67 ? 3 : n == 68 ? 4 : -1;
                for (int i = t.LowerBound(tick); i < t.Notes.Count && t.Notes[i].Tick == tick; i++)
                {
                    if (lane >= 0 && t.Notes[i].Lane != lane) continue;
                    var nn = t.Notes[i]; nn.Flags |= flag; t.Notes[i] = nn; applied = true;
                }
                if (!applied) t.Extra.Add(new TickLine(tick, rawVal)); // orphan marker: keep verbatim
            }
        }

        VocalIO.ExtractChart(c.EventsExtra, c.Vocals, c.Resolution);
        c.Normalize();
        return c;
    }

    static void Pending(Dictionary<(int, int), List<(long, int, string)>> d, (Inst Inst, int Diff) tk, long tick, int n, string raw)
    {
        var key = ((int)tk.Inst, tk.Diff);
        if (!d.TryGetValue(key, out var l)) d[key] = l = new();
        l.Add((tick, n, raw));
    }

    static void AddNote(Track t, Note n)
    {
        // Duplicate gem at the same tick/lane: keep the longer sustain.
        t.Notes.Add(n);
    }

    public static (Inst Inst, int Diff)? TrackKey(string section)
    {
        for (int d = 0; d < 4; d++)
        {
            var dn = InstInfo.DiffNames[d];
            if (!section.StartsWith(dn, StringComparison.Ordinal)) continue;
            var rest = section.Substring(dn.Length);
            for (int i = 0; i < InstInfo.Count; i++)
                if (rest == InstInfo.Suffix[i]) return ((Inst)i, d);
        }
        return null;
    }

    // ------------------------------------------------------------------ writing

    public static string Write(EditChart c)
    {
        var sb = new StringBuilder(1 << 16);
        const string NL = "\r\n";

        // [Song]
        sb.Append("[Song]").Append(NL).Append('{').Append(NL);
        bool wroteRes = false;
        foreach (var kv in c.SongProps)
        {
            var v = kv.Value;
            if (kv.Key == "Resolution") { v = c.Resolution.ToString(Inv); wroteRes = true; }
            sb.Append("  ").Append(kv.Key).Append(" = ").Append(v).Append(NL);
        }
        if (!wroteRes) sb.Append("  Resolution = ").Append(c.Resolution.ToString(Inv)).Append(NL);
        sb.Append('}').Append(NL);

        // [SyncTrack]: TS before B at the same tick (Moonscraper order), then preserved lines.
        sb.Append("[SyncTrack]").Append(NL).Append('{').Append(NL);
        var sync = new List<(long Tick, int Order, string Text)>();
        foreach (var t in c.TimeSigs) sync.Add((t.Tick, 0, t.DenExp == 2 ? $"TS {t.Num}" : $"TS {t.Num} {t.DenExp}"));
        foreach (var x in c.SyncExtra) sync.Add((x.Tick, 1, x.Text));
        foreach (var t in c.Tempos) sync.Add((t.Tick, 2, "B " + t.MilliBpm.ToString(Inv)));
        WriteSorted(sb, sync);
        sb.Append('}').Append(NL);

        // [Events]
        sb.Append("[Events]").Append(NL).Append('{').Append(NL);
        var ev = new List<(long, int, string)>();
        foreach (var s in c.Sections) ev.Add((s.Tick, 0, $"E \"section {s.Name}\""));
        foreach (var x in c.EventsExtra) ev.Add((x.Tick, 1, x.Text));
        foreach (var (tick, order, text) in VocalIO.ChartLines(c.Vocals)) ev.Add((tick, 1 + order, text));
        WriteSorted(sb, ev);
        sb.Append('}').Append(NL);

        // Tracks, in the conventional order (Expert first).
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 3; d >= 0; d--)
            {
                var t = c.Tracks[i, d];
                if (t.IsEmpty) continue;
                sb.Append('[').Append(InstInfo.DiffNames[d]).Append(InstInfo.Suffix[i]).Append(']').Append(NL).Append('{').Append(NL);
                WriteSorted(sb, TrackLines(t, (Inst)i == Inst.Drums));
                sb.Append('}').Append(NL);
            }

        foreach (var (name, lines) in c.UnknownSections)
        {
            sb.Append('[').Append(name).Append(']').Append(NL).Append('{').Append(NL);
            foreach (var l in lines) sb.Append("  ").Append(l).Append(NL);
            sb.Append('}').Append(NL);
        }
        return sb.ToString();
    }

    static List<(long, int, string)> TrackLines(Track t, bool drums)
    {
        var l = new List<(long, int, string)>(t.Notes.Count + 16);
        long flagTick = long.MinValue;
        bool forced = false, tap = false;
        void FlushFlags()
        {
            if (flagTick == long.MinValue) return;
            if (forced) l.Add((flagTick, 1, "N 5 0"));
            if (tap) l.Add((flagTick, 1, "N 6 0"));
            forced = tap = false;
        }
        foreach (var n in t.Notes)
        {
            if (!drums)
            {
                if (n.Tick != flagTick) { FlushFlags(); flagTick = n.Tick; }
                int num = n.Lane == 0 ? 7 : n.Lane - 1;
                l.Add((n.Tick, 0, $"N {num} {n.Len}"));
                forced |= n.Has(NoteFlags.Forced);
                tap |= n.Has(NoteFlags.Tap);
            }
            else
            {
                int num = n.Lane == 0 && n.Has(NoteFlags.DoubleKick) ? 32 : n.Lane;
                l.Add((n.Tick, 0, $"N {num} {n.Len}"));
                if (n.Has(NoteFlags.Cymbal) && n.Lane >= 2 && n.Lane <= 4) l.Add((n.Tick, 1, $"N {64 + n.Lane} 0"));
            }
        }
        FlushFlags();
        foreach (var p in t.StarPower) l.Add((p.Tick, 2, $"S 2 {p.Len}"));
        foreach (var x in t.Extra) l.Add((x.Tick, 3, x.Text));
        return l;
    }

    static void WriteSorted(StringBuilder sb, List<(long Tick, int Order, string Text)> items)
    {
        // stable sort by (tick, order)
        var idx = items.Select((x, i) => (x, i)).OrderBy(p => p.x.Tick).ThenBy(p => p.x.Order).ThenBy(p => p.i);
        foreach (var (x, _) in idx) sb.Append("  ").Append(x.Tick.ToString(Inv)).Append(" = ").Append(x.Text).Append("\r\n");
    }

    /// <summary>[Song] properties for a chart created in the editor (metadata mirrors song.ini).</summary>
    public static List<KeyValuePair<string, string>> DefaultSongProps(IDictionary<string, string> ini, long resolution)
    {
        string Q(string k, string def) => "\"" + (ini != null && ini.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Replace("\"", "'") : def) + "\"";
        return new List<KeyValuePair<string, string>>
        {
            new("Name", Q("name", "Unknown")),
            new("Artist", Q("artist", "Unknown")),
            new("Charter", Q("charter", "Unknown")),
            new("Album", Q("album", "")),
            new("Year", Q("year", "")),
            new("Offset", "0"),
            new("Resolution", resolution.ToString(Inv)),
            new("Player2", "bass"),
            new("Difficulty", "0"),
            new("PreviewStart", "0"),
            new("PreviewEnd", "0"),
            new("Genre", Q("genre", "rock")),
            new("MediaType", "\"cd\""),
        };
    }
}
