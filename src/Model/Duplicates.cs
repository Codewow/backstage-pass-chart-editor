using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BackstagePass.ChartEditor.Model;

/// <summary>Finds folders that hold the same song (e.g. the same track charted in several packs).</summary>
public static class Duplicates
{
    static readonly Regex Brackets = new(@"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}", RegexOptions.Compiled);
    static readonly Regex Feat = new(@"\s(feat\.?|ft\.?|featuring)\s.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex NonAlnum = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    public static string Normalize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var raw = s;
        s = s.ToLowerInvariant();
        // strip diacritics
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        s = sb.ToString().Normalize(NormalizationForm.FormC);
        var stripped = Brackets.Replace(s, " ");
        if (!string.IsNullOrWhiteSpace(NonAlnum.Replace(stripped, ""))) s = stripped; // "(untitled)" etc. keep
        s = Feat.Replace(s, "");
        s = s.Replace("&", " and ").Replace("+", " and ");
        s = s.Trim();
        if (s.StartsWith("the ")) s = s.Substring(4);
        s = NonAlnum.Replace(s, "");
        return s.Length > 0 ? s : NonAlnum.Replace(raw.ToLowerInvariant(), "");
    }

    public static string Key(SongFolder s) => Normalize(s.Artist) + "|" + Normalize(s.Name);

    /// <summary>Best-known song length in seconds (song.ini song_length, else the Ogg/Opus stem length), 0 if unknown.</summary>
    public static double DurationSec(SongFolder s)
    {
        if (s.IniLengthMs > 0) return s.IniLengthMs / 1000.0;
        try
        {
            long best = 0;
            foreach (var f in s.AudioStems()) best = Math.Max(best, BackstagePass.Library.AudioInfo.DurationMs(f));
            return best / 1000.0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Groups songs by normalised artist + title, then splits each group by length (copies more than
    /// <paramref name="toleranceSec"/> apart are different recordings, e.g. a live version). Sets
    /// <see cref="SongFolder.Copies"/> on every member of a group with at least two folders.
    /// </summary>
    public static List<List<SongFolder>> Find(List<SongFolder> songs, double toleranceSec = 8, Func<SongFolder, double> duration = null)
    {
        duration ??= DurationSec;
        var groups = new List<List<SongFolder>>();
        foreach (var s in songs) { s.Copies = null; s.DupKey = Key(s); }
        foreach (var g in songs.GroupBy(s => s.DupKey).Where(g => g.Count() > 1 && g.Key != "|"))
        {
            var withLen = g.Select(s => (S: s, D: duration(s))).OrderBy(x => x.D).ToList();
            var known = withLen.Where(x => x.D > 0).ToList();
            var unknown = withLen.Where(x => x.D <= 0).Select(x => x.S).ToList();
            var clusters = new List<List<SongFolder>>();
            double last = double.NegativeInfinity;
            foreach (var (s, d) in known)
            {
                if (clusters.Count == 0 || d - last > toleranceSec) clusters.Add(new List<SongFolder>());
                clusters[^1].Add(s); last = d;
            }
            if (clusters.Count == 0) clusters.Add(new List<SongFolder>());
            clusters[0].AddRange(unknown); // unknown length: assume the same recording
            foreach (var c in clusters.Where(c => c.Count > 1))
            {
                foreach (var s in c) s.Copies = c;
                groups.Add(c);
            }
        }
        return groups;
    }
}

/// <summary>What one copy of a song contains (for the copies list and merge dialog).</summary>
public class CopySummary
{
    public string Format = "none"; // mid / chart / none
    public long Resolution;
    public readonly int[,] Counts = new int[InstInfo.Count, 4];
    public string Charter;
    public List<string> Stems = new();
    public long DelayMs;
    public double DurationSec;
    public string Error;

    public bool Has(int inst, int diff) => Counts[inst, diff] > 0;

    public static CopySummary Of(SongFolder s, EditChart loaded = null)
    {
        var r = new CopySummary { Charter = s.Charter, DelayMs = s.DelayMs };
        try
        {
            r.Stems = s.AudioStems().Select(Path.GetFileNameWithoutExtension).ToList();
            r.DurationSec = Duplicates.DurationSec(s);
            string src = null;
            var c = loaded ?? ChartFiles.Load(s, out src);
            if (loaded != null) r.Format = c.Origin != null ? "mid" : "chart";
            else r.Format = src == null ? "none" : src.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ? "mid" : "chart";
            r.Resolution = c.Resolution;
            for (int i = 0; i < InstInfo.Count; i++) for (int d = 0; d < 4; d++) r.Counts[i, d] = c.Tracks[i, d].Notes.Count;
        }
        catch (Exception e) { r.Error = e.Message; }
        return r;
    }

    /// <summary>Compact "G:EMHX B:..X D:EMHX" description.</summary>
    public string PartsText()
    {
        var parts = new List<string>();
        string[] abbr = { "Gtr", "Bass", "Rhy", "Keys", "Drums" };
        for (int i = 0; i < InstInfo.Count; i++)
        {
            var sb = new StringBuilder();
            for (int d = 3; d >= 0; d--) if (Counts[i, d] > 0) sb.Append("XHME"[3 - d]);
            if (sb.Length > 0) parts.Add($"{abbr[i]} {sb} ({Counts[i, 3]})");
        }
        return parts.Count == 0 ? "no notes" : string.Join("  ", parts);
    }

    /// <summary>True when every part this copy has is also present in <paramref name="target"/>.</summary>
    public bool CoveredBy(CopySummary target)
    {
        for (int i = 0; i < InstInfo.Count; i++)
            for (int d = 0; d < 4; d++)
                if (Counts[i, d] > 0 && target.Counts[i, d] == 0) return false;
        return Error == null;
    }
}
