using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BackstagePass.ChartEditor.Model;

/// <summary>One MIDI event with an absolute tick. Msg holds the status byte followed by its payload:
/// channel events: status, d1[, d2]; meta: FF, type, data...; sysex: F0|F7, data... (lengths are re-encoded).</summary>
public struct MEv
{
    public long Tick;
    public byte[] Msg;
    public MEv(long tick, byte[] msg) { Tick = tick; Msg = msg; }

    public bool IsMeta => Msg[0] == 0xFF;
    public int MetaType => IsMeta ? Msg[1] : -1;
    public bool IsSysex => Msg[0] == 0xF0 || Msg[0] == 0xF7;
    public bool IsNoteOn => (Msg[0] & 0xF0) == 0x90 && Msg.Length > 2 && Msg[2] > 0;
    public bool IsNoteOff => ((Msg[0] & 0xF0) == 0x80) || ((Msg[0] & 0xF0) == 0x90 && Msg.Length > 2 && Msg[2] == 0);
    public bool IsNote => IsNoteOn || IsNoteOff;
    public int Note => Msg[1];
    public string Text => IsMeta ? Encoding.UTF8.GetString(Msg, 2, Msg.Length - 2) : null;

    public static MEv Meta(long tick, int type, byte[] data)
    {
        var m = new byte[data.Length + 2]; m[0] = 0xFF; m[1] = (byte)type; Array.Copy(data, 0, m, 2, data.Length);
        return new MEv(tick, m);
    }
    public static MEv TextEv(long tick, int type, string s) => Meta(tick, type, Encoding.UTF8.GetBytes(s));
}

/// <summary>A chunk of a MIDI file, kept byte-for-byte so it can be written back unchanged.</summary>
public sealed class MidiChunk
{
    public string Id;
    public byte[] Raw;          // whole chunk: id + length + data
    public string Name;         // MTrk track name (first FF 03), or null
    List<MEv> _events;
    public long EndTick;

    public bool IsTrack => Id == "MTrk";

    public List<MEv> Events
    {
        get
        {
            if (_events == null) { _events = MidiFile.ParseEvents(Raw, 8, Raw.Length, out var end); EndTick = end; }
            return _events;
        }
    }
}

public sealed class MidiFile
{
    public int Format = 1;
    public int Division = 480;
    public List<MidiChunk> Chunks = new();

    public IEnumerable<MidiChunk> Tracks { get { foreach (var c in Chunks) if (c.IsTrack) yield return c; } }

    public static MidiFile Parse(byte[] b)
    {
        if (b.Length < 14 || Encoding.ASCII.GetString(b, 0, 4) != "MThd") throw new InvalidDataException("not a MIDI file");
        int hdrLen = BE32(b, 4);
        var f = new MidiFile { Format = (b[8] << 8) | b[9], Division = (b[12] << 8) | b[13] };
        int p = 8 + hdrLen;
        while (p + 8 <= b.Length)
        {
            var id = Encoding.ASCII.GetString(b, p, 4);
            int len = BE32(b, p + 4);
            int end = Math.Min(b.Length, p + 8 + Math.Max(0, len));
            var raw = new byte[end - p];
            Array.Copy(b, p, raw, 0, raw.Length);
            var c = new MidiChunk { Id = id, Raw = raw };
            if (c.IsTrack)
                foreach (var e in c.Events)
                    if (e.IsMeta && e.MetaType == 0x03) { c.Name = e.Text.Trim(); break; }
            f.Chunks.Add(c);
            p = end;
        }
        return f;
    }

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        int ntracks = 0; foreach (var c in Chunks) if (c.IsTrack) ntracks++;
        ms.Write(Encoding.ASCII.GetBytes("MThd"));
        WriteBE32(ms, 6);
        ms.WriteByte((byte)(Format >> 8)); ms.WriteByte((byte)Format);
        ms.WriteByte((byte)(ntracks >> 8)); ms.WriteByte((byte)ntracks);
        ms.WriteByte((byte)(Division >> 8)); ms.WriteByte((byte)Division);
        foreach (var c in Chunks) ms.Write(c.Raw);
        return ms.ToArray();
    }

    /// <summary>Builds an MTrk chunk from absolute-tick events (in the order given). Adds end-of-track.</summary>
    public static MidiChunk BuildTrack(List<MEv> events, long endTick, string name)
    {
        using var ms = new MemoryStream();
        long last = 0;
        foreach (var e in events)
        {
            if (e.IsMeta && e.MetaType == 0x2F) continue;
            long t = Math.Max(e.Tick, last);
            WriteVar(ms, t - last); last = t;
            var m = e.Msg;
            if (m[0] == 0xFF) { ms.WriteByte(0xFF); ms.WriteByte(m[1]); WriteVar(ms, m.Length - 2); ms.Write(m, 2, m.Length - 2); }
            else if (m[0] == 0xF0 || m[0] == 0xF7) { ms.WriteByte(m[0]); WriteVar(ms, m.Length - 1); ms.Write(m, 1, m.Length - 1); }
            else ms.Write(m);
        }
        WriteVar(ms, Math.Max(0, endTick - last));
        ms.WriteByte(0xFF); ms.WriteByte(0x2F); ms.WriteByte(0);
        var data = ms.ToArray();
        var raw = new byte[data.Length + 8];
        Encoding.ASCII.GetBytes("MTrk").CopyTo(raw, 0);
        raw[4] = (byte)(data.Length >> 24); raw[5] = (byte)(data.Length >> 16); raw[6] = (byte)(data.Length >> 8); raw[7] = (byte)data.Length;
        data.CopyTo(raw, 8);
        return new MidiChunk { Id = "MTrk", Raw = raw, Name = name };
    }

    internal static List<MEv> ParseEvents(byte[] b, int p, int end, out long endTick)
    {
        var list = new List<MEv>();
        long tick = 0; byte running = 0;
        while (p < end)
        {
            tick += ReadVar(b, ref p, end);
            if (p >= end) break;
            byte st = b[p];
            if (st == 0xFF)
            {
                if (p + 2 > end) break;
                byte type = b[p + 1]; p += 2;
                int len = (int)ReadVar(b, ref p, end);
                len = Math.Max(0, Math.Min(len, end - p));
                var m = new byte[len + 2]; m[0] = 0xFF; m[1] = type; Array.Copy(b, p, m, 2, len); p += len;
                list.Add(new MEv(tick, m));
                if (type == 0x2F) break;
                continue;
            }
            if (st == 0xF0 || st == 0xF7)
            {
                p++;
                int len = (int)ReadVar(b, ref p, end);
                len = Math.Max(0, Math.Min(len, end - p));
                var m = new byte[len + 1]; m[0] = st; Array.Copy(b, p, m, 1, len); p += len;
                list.Add(new MEv(tick, m));
                continue;
            }
            if ((st & 0x80) != 0) { running = st; p++; }
            else if (running == 0) { p++; continue; }
            int kind = running & 0xF0;
            int n = (kind == 0xC0 || kind == 0xD0) ? 1 : 2;
            if (p + n > end) break;
            var msg = new byte[n + 1]; msg[0] = running; Array.Copy(b, p, msg, 1, n); p += n;
            list.Add(new MEv(tick, msg));
        }
        endTick = tick;
        return list;
    }

    static long ReadVar(byte[] b, ref int p, int end)
    {
        long v = 0;
        for (int i = 0; i < 4 && p < end; i++) { byte c = b[p++]; v = (v << 7) | (uint)(c & 0x7F); if ((c & 0x80) == 0) break; }
        return v;
    }

    static void WriteVar(Stream s, long v)
    {
        if (v < 0) v = 0;
        Span<byte> buf = stackalloc byte[5]; int n = 0;
        buf[n++] = (byte)(v & 0x7F);
        while ((v >>= 7) > 0) buf[n++] = (byte)((v & 0x7F) | 0x80);
        for (int i = n - 1; i >= 0; i--) s.WriteByte(buf[i]);
    }

    static int BE32(byte[] b, int p) => (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];
    static void WriteBE32(Stream s, int v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
}
