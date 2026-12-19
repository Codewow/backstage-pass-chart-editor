using System;
using System.Collections.Generic;
using System.Globalization;

namespace BackstagePass.ChartEditor.Model;

/// <summary>song.ini settings that change how notes are interpreted.</summary>
public class SongOptions
{
    public long HopoFrequency = -1;      // hopo_frequency (ticks at 480 res)
    public bool EighthNoteHopo;          // eighthnote_hopo
    public long SustainCutoff = -1;      // sustain_cutoff_threshold (ticks at 480 res)
    public bool? ProDrums;               // pro_drums
    public bool FiveLaneDrums;           // five_lane_drums

    public static SongOptions FromIni(IDictionary<string, string> ini)
    {
        var o = new SongOptions();
        if (ini == null) return o;
        string V(string k) => ini.TryGetValue(k, out var v) ? v?.Trim() : null;
        bool? B(string k) => V(k) is string v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" : null;
        long L(string k) => long.TryParse(V(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : -1;
        o.HopoFrequency = L("hopo_frequency");
        o.EighthNoteHopo = B("eighthnote_hopo") == true;
        o.SustainCutoff = L("sustain_cutoff_threshold");
        o.ProDrums = B("pro_drums");
        o.FiveLaneDrums = B("five_lane_drums") == true;
        return o;
    }

    /// <summary>Natural HOPO distance in ticks (same rules as the Backstage Pass loader).</summary>
    public long HopoThreshold(long res, bool midi) =>
        HopoFrequency > 0 ? HopoFrequency * res / 480
        : EighthNoteHopo ? res / 2 + 1
        : midi ? res / 3 + 1 : 65 * res / 192;

    public long SustainCut(long res, bool midi) => SustainCutoff >= 0 ? SustainCutoff * res / 480 : (midi ? res / 3 : 0);
}

public enum NoteStyle : byte { Strum = 0, Hopo = 1, Tap = 2 }

public static class NoteTypes
{
    /// <summary>
    /// Resolved strum/HOPO/tap style for every note of a guitar-type track (.chart semantics:
    /// natural HOPO, N5 flips it, N6 makes it a tap). Result is indexed like <c>track.Notes</c>.
    /// </summary>
    public static NoteStyle[] Compute(Track t, long hopoThreshold)
    {
        var notes = t.Notes;
        var res = new NoteStyle[notes.Count];
        int i = 0;
        int prevMask = 0; long prevTick = long.MinValue;
        while (i < notes.Count)
        {
            long tick = notes[i].Tick;
            int start = i;
            int mask = 0; bool hasOpen = false, forced = false, tap = false; int count = 0;
            for (; i < notes.Count && notes[i].Tick == tick; i++)
            {
                count++;
                if (notes[i].Lane == 0) hasOpen = true; else mask |= 1 << notes[i].Lane;
                forced |= notes[i].Has(NoteFlags.Forced);
                tap |= notes[i].Has(NoteFlags.Tap);
            }
            if (hasOpen && count == 1) mask = 1; // open alone; open in a chord is dropped by the game
            var style = Natural(mask, tick, prevMask, prevTick, hopoThreshold) ? NoteStyle.Hopo : NoteStyle.Strum;
            if (forced) style = style == NoteStyle.Hopo ? NoteStyle.Strum : NoteStyle.Hopo;
            if (tap) style = NoteStyle.Tap;
            for (int k = start; k < i; k++) res[k] = style;
            prevMask = mask; prevTick = tick;
        }
        return res;
    }

    /// <summary>Sets forced/tap flags so each chord gets <paramref name="desired"/>[tick] under the given HOPO threshold.</summary>
    public static void Apply(Track t, IReadOnlyDictionary<long, NoteStyle> desired, long hopoThreshold)
    {
        var notes = t.Notes;
        int i = 0, prevMask = 0; long prevTick = long.MinValue;
        while (i < notes.Count)
        {
            long tick = notes[i].Tick; int start = i, mask = 0, count = 0; bool hasOpen = false;
            for (; i < notes.Count && notes[i].Tick == tick; i++) { count++; if (notes[i].Lane == 0) hasOpen = true; else mask |= 1 << notes[i].Lane; }
            if (hasOpen && count == 1) mask = 1;
            bool natural = Natural(mask, tick, prevMask, prevTick, hopoThreshold);
            if (desired.TryGetValue(tick, out var want))
            {
                var flags = want == NoteStyle.Tap ? NoteFlags.Tap : (want == NoteStyle.Hopo) != natural ? NoteFlags.Forced : NoteFlags.None;
                for (int k = start; k < i; k++) { var n = notes[k]; n.Flags = (n.Flags & ~(NoteFlags.Forced | NoteFlags.Tap)) | flags; notes[k] = n; }
            }
            prevMask = mask; prevTick = tick;
        }
    }

    public static bool Natural(int mask, long tick, int prevMask, long prevTick, long threshold) =>
        BitCount(mask) == 1
        && prevTick != long.MinValue
        && tick - prevTick <= threshold
        && mask != prevMask
        && !(BitCount(prevMask) > 1 && (prevMask & mask) != 0);

    public static int BitCount(int v) { int c = 0; while (v != 0) { c += v & 1; v >>= 1; } return c; }
}
