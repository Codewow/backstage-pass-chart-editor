using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BackstagePass.ChartEditor.Model;

/// <summary>A Clone Hero song folder (song.ini + audio, chart optional).</summary>
public class SongFolder
{
    public string Folder;
    public string RelPath;
    public string Name, Artist, Charter;
    public bool HasChart, HasMid;
    public string SearchKey;
    public long IniLengthMs;     // song.ini song_length (0 = unknown)
    public long DelayMs;         // song.ini delay
    /// <summary>Other folders that look like the same song (including this one), or null.</summary>
    public List<SongFolder> Copies;
    public string DupKey;

    public string ChartPath => Path.Combine(Folder, "notes.chart");
    public string MidPath => Path.Combine(Folder, "notes.mid");
    public string IniPath => Path.Combine(Folder, "song.ini");

    static readonly string[] AudioExts = { ".ogg", ".opus", ".mp3", ".wav" };
    static readonly HashSet<string> StemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "song", "guitar", "bass", "rhythm", "keys", "drums", "drums_1", "drums_2", "drums_3", "drums_4",
        "vocals", "vocals_1", "vocals_2", "crowd",
    };

    public void Refresh()
    {
        HasChart = FindFile(Folder, "notes.chart") != null;
        HasMid = FindFile(Folder, "notes.mid") != null;
    }

    /// <summary>Audio stems to play in the editor (one file per stem name; ogg preferred).</summary>
    public List<string> AudioStems()
    {
        var files = Directory.GetFiles(Folder).Where(f => AudioExts.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
        string Base(string f) => Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
        var stems = files.Where(f => StemNames.Contains(Base(f))).ToList();
        if (stems.Count == 0) stems = files.Where(f => Base(f) != "preview").ToList();
        return stems.GroupBy(Base)
            .Select(g => g.OrderBy(f => Array.IndexOf(AudioExts, Path.GetExtension(f).ToLowerInvariant())).First())
            .OrderBy(f => Base(f) == "song" ? 0 : 1).ThenBy(Base)
            .ToList();
    }

    public Dictionary<string, string> ReadIni()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(IniPath)) ReadIni(IniPath, d);
        return d;
    }

    // ------------------------------------------------------------------ scanning

    public static List<SongFolder> Scan(string root, Action<int> progress = null)
    {
        var list = new List<SongFolder>();
        if (!Directory.Exists(root)) return list;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true };
        foreach (var ini in Directory.EnumerateFiles(root, "song.ini", opts))
        {
            try
            {
                var folder = Path.GetDirectoryName(ini);
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                ReadIni(ini, d);
                var s = new SongFolder
                {
                    Folder = folder,
                    RelPath = Path.GetRelativePath(root, folder),
                    Name = Clean(d.GetValueOrDefault("name")) ?? Path.GetFileName(folder),
                    Artist = Clean(d.GetValueOrDefault("artist")) ?? "",
                    Charter = Clean(d.GetValueOrDefault("charter") ?? d.GetValueOrDefault("frets")) ?? "",
                };
                s.IniLengthMs = long.TryParse(d.GetValueOrDefault("song_length")?.Trim(), out var len) ? len : 0;
                s.DelayMs = long.TryParse(d.GetValueOrDefault("delay")?.Trim(), out var dl) ? dl : 0;
                s.Refresh();
                s.SearchKey = (s.Name + " " + s.Artist + " " + s.RelPath).ToLowerInvariant();
                list.Add(s);
                progress?.Invoke(list.Count);
            }
            catch { /* unreadable folder: skip */ }
        }
        list.Sort((a, b) =>
        {
            int c = string.Compare(a.Artist, b.Artist, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public static void ReadIni(string path, IDictionary<string, string> into)
    {
        bool inSong = false;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("[")) { inSong = line.Equals("[song]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSong) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            into[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
    }

    static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);
    static string Clean(string s) { if (string.IsNullOrWhiteSpace(s)) return null; s = Tags.Replace(s, "").Trim(); return s.Length == 0 ? null : s; }

    public static string FindFile(string folder, string name)
    {
        var p = Path.Combine(folder, name);
        if (File.Exists(p)) return p;
        return Directory.GetFiles(folder).FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Loading and saving charts in a song folder. Never deletes or blindly overwrites user files.</summary>
public static class ChartFiles
{
    public static EditChart Load(SongFolder s, out string source)
    {
        var ini = s.ReadIni();
        var chart = SongFolder.FindFile(s.Folder, "notes.chart");
        var mid = SongFolder.FindFile(s.Folder, "notes.mid");
        // The game loader plays notes.mid when both exist; but if notes.chart is newer it was most likely
        // saved by this editor ("save chart only"), so continue editing that.
        if (mid != null && (chart == null || File.GetLastWriteTimeUtc(mid) >= File.GetLastWriteTimeUtc(chart)))
        {
            source = mid;
            return MidiImport.Load(mid, ini);
        }
        if (chart != null)
        {
            source = chart;
            var c = ChartIO.Read(chart);
            if (c.SongProps.Count == 0) c.SongProps = ChartIO.DefaultSongProps(ini, c.Resolution);
            return c;
        }
        source = null;
        var n = EditChart.CreateNew();
        n.SongProps = ChartIO.DefaultSongProps(ini, n.Resolution);
        return n;
    }

    /// <summary>
    /// Writes notes.mid (edited tracks regenerated, all other tracks copied unchanged). An existing notes.mid
    /// is first copied to notes.mid.bak-&lt;timestamp&gt;.
    /// </summary>
    public static string SaveMid(SongFolder s, EditChart c, out List<string> warnings)
    {
        var opt = SongOptions.FromIni(s.ReadIni());
        if (c.Origin == null && SongFolder.FindFile(s.Folder, "notes.mid") != null)
            throw new InvalidOperationException("this song already has a notes.mid that is not the one open in the editor; it is left alone (save as notes.chart, or move it away first)");
        var r = MidiWriter.Write(c, opt);
        warnings = r.Warnings;
        var target = SongFolder.FindFile(s.Folder, "notes.mid") ?? s.MidPath;
        var tmp = target + ".tmp-editor";
        File.WriteAllBytes(tmp, r.Bytes);
        var msg = new StringBuilder();
        if (File.Exists(target))
        {
            var bak = BackupName(target);
            File.Copy(target, bak, false);
            msg.Append($"backup {Path.GetFileName(bak)}; ");
        }
        File.Move(tmp, target, true);
        if (c.Origin == null)
        {
            // a chart saved as MIDI for the first time: later saves keep every track of this file
            var tempos = c.Tempos.Select(t => (t.Tick, (long)Math.Round(60_000_000_000.0 / Math.Max(1, t.MilliBpm)))).ToList();
            c.Origin = MidiOrigin.Capture(MidiFile.Parse(r.Bytes), c, tempos);
        }
        msg.Append($"saved {Path.GetFileName(target)} (rewrote: {(r.Regenerated.Count == 0 ? "nothing" : string.Join(", ", r.Regenerated))}; all other tracks kept)");
        s.Refresh();
        return msg.ToString();
    }

    public static string BackupName(string path)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var b = $"{path}.bak-{stamp}";
        for (int i = 2; File.Exists(b); i++) b = $"{path}.bak-{stamp}-{i}";
        return b;
    }

    /// <summary>
    /// Writes notes.chart into the song folder. An existing notes.chart is first copied to
    /// notes.chart.bak-&lt;timestamp&gt;. When <paramref name="disableMid"/> is set an existing notes.mid
    /// (which games prefer over notes.chart) is renamed to notes.mid.bak-&lt;timestamp&gt; - never deleted.
    /// Returns a human readable summary.
    /// </summary>
    public static string Save(SongFolder s, EditChart c, bool disableMid)
    {
        var text = ChartIO.Write(c);
        var target = SongFolder.FindFile(s.Folder, "notes.chart") ?? s.ChartPath;
        var msg = new StringBuilder();

        // Write to a temp file first so a failure can never leave a truncated chart behind.
        var tmp = target + ".tmp-editor";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));

        if (File.Exists(target))
        {
            var bak = BackupName(target);
            File.Copy(target, bak, false);
            msg.Append($"backup {Path.GetFileName(bak)}; ");
        }
        File.Move(tmp, target, true);
        msg.Append($"saved {Path.GetFileName(target)}");

        if (disableMid)
        {
            var mid = SongFolder.FindFile(s.Folder, "notes.mid");
            if (mid != null)
            {
                var bak = BackupName(mid);
                File.Move(mid, bak, false);
                msg.Append($"; notes.mid moved to {Path.GetFileName(bak)}");
            }
        }
        s.Refresh();
        return msg.ToString();
    }
}
