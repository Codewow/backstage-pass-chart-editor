using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BackstagePass.ChartEditor.Model;

/// <summary>
/// One vocal note or lyric. Pitched notes (MIDI 36..84) are sung notes; <see cref="NoPitch"/> marks a lyric
/// without a note (Len 0: a bare MIDI lyric / .chart lyric) or a syllable whose pitch has not been charted yet.
/// The lyric is kept raw, with the Rock Band symbols ('-' joins the next syllable, '+' pitch slide, '#' / '^'
/// talkie, '$' hidden, '=' literal hyphen, '§' joined vowels).
/// </summary>
public struct VocalNote
{
    public const int NoPitch = -1, MinPitch = 36, MaxPitch = 84;
    public long Tick, Len;
    public int Pitch;
    public string Lyric;
    /// <summary>Original MIDI lyric event (FF type text...), reused when the lyric is unchanged so its exact bytes
    /// and meta type survive a save. Null for new lyrics.</summary>
    public byte[] LyricEv;

    public VocalNote(long tick, long len, int pitch, string lyric) { Tick = tick; Len = len; Pitch = pitch; Lyric = lyric ?? ""; LyricEv = null; }
    public bool Pitched => Pitch >= MinPitch && Pitch <= MaxPitch;
    public long End => Tick + Len;
}

/// <summary>Vocal percussion (MIDI 96 = shown, 97 = hidden).</summary>
public struct PercNote
{
    public long Tick, Len; public bool Hidden;
    public PercNote(long t, long l, bool hidden) { Tick = t; Len = l; Hidden = hidden; }
}

/// <summary>PART VOCALS: notes + lyrics, phrase markers (105), star power phrases (116) and percussion.</summary>
public class VocalTrack
{
    public List<VocalNote> Notes = new();   // sorted by Tick, unique Tick
    public List<Phrase> Phrases = new();
    public List<Phrase> StarPower = new();
    public List<PercNote> Percussion = new(); // sorted by Tick, unique Tick

    public bool IsEmpty => Notes.Count == 0 && Phrases.Count == 0 && StarPower.Count == 0 && Percussion.Count == 0;
    public int PitchedCount { get { int n = 0; foreach (var v in Notes) if (v.Pitched) n++; return n; } }

    public VocalTrack Clone() => new()
    {
        Notes = new(Notes), Phrases = new(Phrases), StarPower = new(StarPower), Percussion = new(Percussion),
    };

    public void Sort()
    {
        Notes.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        for (int i = Notes.Count - 1; i > 0; i--) if (Notes[i].Tick == Notes[i - 1].Tick) Notes.RemoveAt(i);
        Percussion.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        for (int i = Percussion.Count - 1; i > 0; i--) if (Percussion[i].Tick == Percussion[i - 1].Tick) Percussion.RemoveAt(i);
        Phrases.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Len.CompareTo(b.Len));
        StarPower.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Len.CompareTo(b.Len));
    }

    public int LowerBound(long tick)
    {
        int lo = 0, hi = Notes.Count;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (Notes[mid].Tick < tick) lo = mid + 1; else hi = mid; }
        return lo;
    }

    public int Find(long tick) { int i = LowerBound(tick); return i < Notes.Count && Notes[i].Tick == tick ? i : -1; }

    public void Put(VocalNote n)
    {
        int i = LowerBound(n.Tick);
        if (i < Notes.Count && Notes[i].Tick == n.Tick) Notes[i] = n; else Notes.Insert(i, n);
    }

    public bool Remove(long tick) { int i = Find(tick); if (i < 0) return false; Notes.RemoveAt(i); return true; }

    public int PercAt(long tick) { for (int i = 0; i < Percussion.Count; i++) if (Percussion[i].Tick == tick) return i; return -1; }

    /// <summary>Index of the phrase containing <paramref name="tick"/> (start inclusive, end exclusive), or -1.</summary>
    public static int SpanAt(List<Phrase> l, long tick)
    {
        for (int i = 0; i < l.Count; i++)
            if (tick >= l[i].Tick && tick < Math.Max(l[i].End, l[i].Tick + 1)) return i;
        return -1;
    }

    public long LastTick()
    {
        long last = 0;
        foreach (var n in Notes) last = Math.Max(last, n.End);
        foreach (var p in Phrases) last = Math.Max(last, p.End);
        foreach (var p in StarPower) last = Math.Max(last, p.End);
        foreach (var p in Percussion) last = Math.Max(last, p.Tick + p.Len);
        return last;
    }

    /// <summary>Notes whose start lies inside the span [a, b).</summary>
    public IEnumerable<VocalNote> In(long a, long b)
    {
        for (int i = LowerBound(a); i < Notes.Count && Notes[i].Tick < b; i++) yield return Notes[i];
    }
}

/// <summary>Rock Band lyric conventions for editing (setting / clearing markers). Reading the flags agrees with the
/// loader's <c>BackstagePass.Charts.VocalLyrics.Parse</c>, which decides how the game treats a note.</summary>
public static class Lyric
{
    public enum Sym { Joined, Talkie, Hidden, Slide }

    /// <summary>Splits trailing symbols off: base text, join char ('-' / '=' or 0), talkie char ('#' / '^' or 0), hidden.</summary>
    public static (string Base, char Join, char Talkie, bool Hidden) Parse(string s)
    {
        s ??= "";
        char join = '\0', talk = '\0'; bool hidden = false;
        int end = s.Length;
        while (end > 0)
        {
            char c = s[end - 1];
            if (c == '$' && !hidden) hidden = true;
            else if ((c == '#' || c == '^' || c == '*') && talk == '\0') talk = c;
            else if ((c == '-' || c == '=') && join == '\0' && end > 1) join = c;
            else break;
            end--;
        }
        return (s.Substring(0, end), join, talk, hidden);
    }

    public static string Compose(string b, char join, char talk, bool hidden)
    {
        var sb = new StringBuilder(b ?? "");
        if (join != '\0') sb.Append(join);
        if (talk != '\0') sb.Append(talk);
        if (hidden) sb.Append('$');
        return sb.ToString();
    }

    public static bool IsSlide(string s) => Parse(s).Base == "+";
    public static bool IsTalkie(string s) => Parse(s).Talkie != '\0';
    public static bool IsHidden(string s) => Parse(s).Hidden;
    public static bool IsJoined(string s) { var p = Parse(s); return p.Join != '\0' || p.Base == "+"; }

    public static bool Has(string s, Sym sym) => sym switch
    {
        Sym.Joined => Parse(s).Join != '\0',
        Sym.Talkie => IsTalkie(s),
        Sym.Hidden => IsHidden(s),
        _ => IsSlide(s),
    };

    /// <summary>Sets or clears one symbol, keeping the others.</summary>
    public static string With(string s, Sym sym, bool on)
    {
        var (b, j, t, h) = Parse(s);
        switch (sym)
        {
            case Sym.Joined: j = on ? (j == '\0' ? '-' : j) : '\0'; break;
            case Sym.Talkie: t = on ? (t == '\0' ? '#' : t) : '\0'; break;
            case Sym.Hidden: h = on; break;
            case Sym.Slide: b = on ? "+" : (b == "+" ? "" : b); if (on) j = '\0'; break;
        }
        return Compose(b, j, t, h);
    }

    /// <summary>Text as the singer sees it (symbols removed, '=' shown as a hyphen).</summary>
    public static string Display(string s)
    {
        var (b, j, _, _) = Parse(s);
        if (b == "+") return "";
        b = b.Replace('§', '‿').Replace("=", "-");
        return j == '=' ? b + "-" : b;
    }

    /// <summary>The line of lyrics for a list of notes (joined syllables run together).</summary>
    public static string Line(IEnumerable<VocalNote> notes)
    {
        var sb = new StringBuilder();
        bool glue = true;
        foreach (var n in notes)
        {
            var d = Display(n.Lyric);
            if (d.Length == 0) continue;
            if (!glue) sb.Append(' ');
            sb.Append(d);
            glue = Parse(n.Lyric).Join == '-';
        }
        return sb.ToString();
    }

    /// <summary>Splits typed text into syllables. Words are separated by spaces; "beau-ti-ful" gives "beau-", "ti-",
    /// "ful"; "+" stays a slide; "/" (or a new line) starts a new phrase.</summary>
    public static List<(string Syl, bool LineStart)> Syllables(string text)
    {
        var res = new List<(string, bool)>();
        bool lineStart = true;
        foreach (var raw in (text ?? "").Replace("\r", "").Replace("\n", " / ").Replace("|", " / ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == "/") { lineStart = true; continue; }
            var w = raw;
            int start = 0;
            for (int i = 1; i < w.Length - 1; i++)
            {
                if (w[i] != '-') continue;
                res.Add((w.Substring(start, i + 1 - start), lineStart)); lineStart = false;
                start = i + 1;
            }
            res.Add((w.Substring(start), lineStart)); lineStart = false;
        }
        return res;
    }

    public static string PitchName(int p)
    {
        if (p < 0) return "-";
        string[] n = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
        return n[p % 12] + (p / 12 - 1).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>Reads and writes PART VOCALS in MIDI events, and vocals as [Events] lyrics in .chart.</summary>
public static class VocalIO
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>Text of a MIDI text/lyric event; non-UTF-8 bytes are read as Latin-1.</summary>
    public static string DecodeText(byte[] msg)
    {
        try { return StrictUtf8.GetString(msg, 2, msg.Length - 2); }
        catch (DecoderFallbackException) { return Latin1.GetString(msg, 2, msg.Length - 2); }
    }

    /// <summary>True for events that carry a lyric: meta 0x05, or a plain text event (0x01) that is not a [bracketed] command.</summary>
    public static bool IsLyricEvent(MEv e)
    {
        if (!e.IsMeta) return false;
        if (e.MetaType == 0x05) return true;
        if (e.MetaType != 0x01) return false;
        var s = DecodeText(e.Msg).TrimStart();
        return s.Length > 0 && s[0] != '[';
    }

    public static bool IsModeledNote(int n) => (n >= VocalNote.MinPitch && n <= VocalNote.MaxPitch) || n == 96 || n == 97 || n == 105 || n == 116;

    public static VocalTrack ReadMidi(List<MEv> events)
    {
        var v = new VocalTrack();
        var open = new Dictionary<int, long>();
        var pitched = new Dictionary<long, (long Len, int Pitch)>();
        var lyrics = new List<(long Tick, string Text, byte[] Ev)>();
        var lyricTicks = new HashSet<long>();
        void Close(int note, long start, long end)
        {
            long len = Math.Max(0, end - start);
            if (note >= VocalNote.MinPitch && note <= VocalNote.MaxPitch) { if (!pitched.ContainsKey(start)) pitched[start] = (len, note); }
            else if (note == 96 || note == 97) v.Percussion.Add(new PercNote(start, len, note == 97));
            else if (note == 105) v.Phrases.Add(new Phrase(start, len));
            else if (note == 116) v.StarPower.Add(new Phrase(start, len));
        }
        foreach (var e in events)
        {
            if (e.IsNote && IsModeledNote(e.Note))
            {
                int n = e.Note;
                if (e.IsNoteOn)
                {
                    if (open.TryGetValue(n, out var s)) Close(n, s, e.Tick);
                    open[n] = e.Tick;
                }
                else if (open.TryGetValue(n, out var s)) { Close(n, s, e.Tick); open.Remove(n); }
                continue;
            }
            if (IsLyricEvent(e) && lyricTicks.Add(e.Tick)) lyrics.Add((e.Tick, DecodeText(e.Msg), e.Msg));
        }
        foreach (var (n, s) in open) Close(n, s, s); // unterminated: zero length
        foreach (var (tick, (len, pitch)) in pitched) v.Notes.Add(new VocalNote(tick, len, pitch, ""));
        v.Notes.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        foreach (var (tick, text, ev) in lyrics)
        {
            int i = v.Find(tick);
            if (i >= 0) { var n = v.Notes[i]; n.Lyric = text; n.LyricEv = ev; v.Notes[i] = n; }
            else v.Put(new VocalNote(tick, 0, VocalNote.NoPitch, text) { LyricEv = ev });
        }
        v.Sort();
        return v;
    }

    /// <summary>Encodes a lyric event, reusing the original bytes when the text did not change.</summary>
    public static MEv LyricEvent(VocalNote n)
    {
        if (n.LyricEv != null && DecodeText(n.LyricEv) == n.Lyric) return new MEv(n.Tick, n.LyricEv);
        return MEv.TextEv(n.Tick, 0x05, n.Lyric);
    }

    public static bool Equal(VocalTrack a, VocalTrack b)
    {
        if (b == null) return a.IsEmpty;
        if (a.Notes.Count != b.Notes.Count || a.Phrases.Count != b.Phrases.Count || a.StarPower.Count != b.StarPower.Count || a.Percussion.Count != b.Percussion.Count) return false;
        for (int i = 0; i < a.Notes.Count; i++)
        {
            var x = a.Notes[i]; var y = b.Notes[i];
            if (x.Tick != y.Tick || x.Len != y.Len || x.Pitch != y.Pitch || x.Lyric != y.Lyric) return false;
        }
        for (int i = 0; i < a.Phrases.Count; i++) if (a.Phrases[i].Tick != b.Phrases[i].Tick || a.Phrases[i].Len != b.Phrases[i].Len) return false;
        for (int i = 0; i < a.StarPower.Count; i++) if (a.StarPower[i].Tick != b.StarPower[i].Tick || a.StarPower[i].Len != b.StarPower[i].Len) return false;
        for (int i = 0; i < a.Percussion.Count; i++)
            if (a.Percussion[i].Tick != b.Percussion[i].Tick || a.Percussion[i].Len != b.Percussion[i].Len || a.Percussion[i].Hidden != b.Percussion[i].Hidden) return false;
        return true;
    }

    // ------------------------------------------------------------------ .chart

    /// <summary>Takes lyric / phrase_start / phrase_end lines out of the [Events] extras into <paramref name="v"/>.</summary>
    public static void ExtractChart(List<TickLine> events, VocalTrack v, long resolution)
    {
        var starts = new List<long>(); var ends = new List<long>();
        for (int i = 0; i < events.Count; i++)
        {
            var x = events[i];
            var t = x.Text.Trim();
            if (!t.StartsWith("E")) continue;
            var body = t.Substring(1).Trim();
            if (body.Length >= 2 && body[0] == '"' && body[^1] == '"') body = body.Substring(1, body.Length - 2);
            if (body.StartsWith("lyric ", StringComparison.Ordinal) || body == "lyric")
            {
                var text = body.Length > 6 ? body.Substring(6) : "";
                if (v.Find(x.Tick) >= 0) continue; // duplicate lyric at a tick: keep the line verbatim
                v.Put(new VocalNote(x.Tick, 0, VocalNote.NoPitch, text));
            }
            else if (body == "phrase_start") starts.Add(x.Tick);
            else if (body == "phrase_end") ends.Add(x.Tick);
            else continue;
            events.RemoveAt(i--);
        }
        starts.Sort(); ends.Sort();
        // pair each start with the first end after it, before the next start
        for (int k = 0; k < starts.Count; k++)
        {
            long s = starts[k], next = k + 1 < starts.Count ? starts[k + 1] : long.MaxValue;
            int e = ends.FindIndex(x => x > s && x <= next);
            long end;
            if (e >= 0) { end = ends[e]; ends.RemoveAt(e); }
            else if (next != long.MaxValue) end = next; // no phrase_end: up to the next phrase
            else
            {
                // the last phrase is open: one beat past its last lyric (as the loader reads it); none = no phrase
                long last = -1;
                foreach (var n in v.Notes) if (n.Tick >= s) last = Math.Max(last, n.Tick);
                if (last < 0) continue;
                end = last + Math.Max(1, resolution);
            }
            v.Phrases.Add(new Phrase(s, end - s));
        }
        v.Sort();
    }

    /// <summary>[Events] lines for the vocals: (tick, order, text).</summary>
    public static IEnumerable<(long Tick, int Order, string Text)> ChartLines(VocalTrack v)
    {
        foreach (var p in v.Phrases)
        {
            yield return (p.Tick, 2, "E \"phrase_start\"");
            yield return (p.End, 1, "E \"phrase_end\"");
        }
        foreach (var n in v.Notes)
            // a bare lyric event is written even when empty; a sung note without a lyric has nothing to write
            if (!string.IsNullOrEmpty(n.Lyric) || (!n.Pitched && n.Len == 0)) yield return (n.Tick, 3, $"E \"lyric {n.Lyric}\"");
    }
}
