using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace BackstagePass.ChartEditor.Audio;

/// <summary>
/// Plays a song's stems in sync through the game's FMOD core system, in a private channel group.
/// All calls must be made from the Unity main thread.
/// </summary>
internal sealed class AudioPlayer : IDisposable
{
    public sealed class Stem
    {
        public string Name, Path;
        public IntPtr Sound, Channel;
        public bool Muted;
        public uint LengthMs;
    }

    readonly IntPtr _system;
    IntPtr _group;
    public readonly List<Stem> Stems = new();
    public double LengthSec { get; private set; }
    public bool Playing { get; private set; }
    public float Speed { get; private set; } = 1f;
    public float Volume { get; private set; } = 0.8f;
    public string Error { get; private set; }

    double _pausedPos;
    double _clockBase;
    readonly Stopwatch _clock = new();
    Stem _clockStem;

    readonly List<IntPtr> _mutedOthers = new();

    public AudioPlayer(IntPtr coreSystem) { _system = coreSystem; }

    public void Open(List<string> files)
    {
        int r = Fmod.CreateChannelGroup(_system, "BackstagePass.ChartEditor", out _group);
        if (r != Fmod.OK) { Error = $"FMOD createChannelGroup failed ({r})"; _group = IntPtr.Zero; return; }
        Fmod.GroupSetVolume(_group, Volume);
        var errs = new List<string>();
        foreach (var f in files)
        {
            r = Fmod.CreateSound(_system, f, Fmod.MODE_CREATESTREAM | Fmod.MODE_2D | Fmod.MODE_LOOP_OFF | Fmod.MODE_ACCURATETIME, out var snd);
            if (r != Fmod.OK || snd == IntPtr.Zero) { errs.Add($"{System.IO.Path.GetFileName(f)} (FMOD {r})"); continue; }
            Fmod.SoundGetLength(snd, out uint ms, Fmod.TIMEUNIT_MS);
            var s = new Stem { Name = System.IO.Path.GetFileNameWithoutExtension(f), Path = f, Sound = snd, LengthMs = ms };
            Stems.Add(s);
            if (_clockStem == null || ms > _clockStem.LengthMs) _clockStem = s;
            LengthSec = Math.Max(LengthSec, ms / 1000.0);
        }
        if (errs.Count > 0) Error = "could not open: " + string.Join(", ", errs);
        if (Stems.Count == 0) Error ??= "no audio stems found";
    }

    public double Position
    {
        get
        {
            if (!Playing) return _pausedPos;
            return _clockBase + _clock.Elapsed.TotalSeconds * Speed;
        }
    }

    public void Play(double fromSec)
    {
        if (_group == IntPtr.Zero || Stems.Count == 0) return;
        fromSec = Math.Max(0, fromSec);
        StopChannels();
        if (fromSec >= LengthSec) { _pausedPos = LengthSec; return; }
        Fmod.GroupSetPaused(_group, 1);
        foreach (var s in Stems)
        {
            if (fromSec * 1000 >= s.LengthMs) continue; // shorter stem already finished
            if (Fmod.PlaySound(_system, s.Sound, _group, 0, out var ch) != Fmod.OK) continue;
            s.Channel = ch;
            Fmod.ChannelSetPosition(ch, (uint)(fromSec * 1000), Fmod.TIMEUNIT_MS);
            Fmod.ChannelSetMute(ch, s.Muted ? 1 : 0);
        }
        Fmod.GroupSetPitch(_group, Speed);
        Fmod.GroupSetPaused(_group, 0);
        Playing = true;
        _clockBase = fromSec;
        _clock.Restart();
    }

    public void Pause()
    {
        if (!Playing) return;
        _pausedPos = Math.Min(Position, LengthSec);
        StopChannels();
        Playing = false;
    }

    public void Seek(double sec)
    {
        if (Playing) Play(sec);
        else _pausedPos = Math.Clamp(sec, 0, LengthSec);
    }

    /// <summary>Call once per frame: keeps the smoothed clock locked to FMOD and detects the end of the song.</summary>
    public void Update()
    {
        if (!Playing) return;
        var clock = _clockStem?.Channel ?? IntPtr.Zero;
        if (clock == IntPtr.Zero) { if (Position >= LengthSec) Pause(); return; }
        if (Fmod.ChannelIsPlaying(clock, out int playing) != Fmod.OK || playing == 0)
        {
            Playing = false;
            _pausedPos = LengthSec;
            StopChannels();
            return;
        }
        if (Fmod.ChannelGetPosition(clock, out uint ms, Fmod.TIMEUNIT_MS) == Fmod.OK)
        {
            double fmod = ms / 1000.0, est = Position;
            double diff = fmod - est;
            if (Math.Abs(diff) > 0.08) { _clockBase = fmod; _clock.Restart(); }
            else { _clockBase += diff * 0.05; }
        }
    }

    public void SetSpeed(float speed)
    {
        double pos = Position;
        Speed = Math.Clamp(speed, 0.25f, 2f);
        if (_group != IntPtr.Zero) Fmod.GroupSetPitch(_group, Speed);
        if (Playing) { _clockBase = pos; _clock.Restart(); }
    }

    public void SetVolume(float v)
    {
        Volume = Math.Clamp(v, 0f, 1f);
        if (_group != IntPtr.Zero) Fmod.GroupSetVolume(_group, Volume);
    }

    public void SetMuted(Stem s, bool muted)
    {
        s.Muted = muted;
        if (s.Channel != IntPtr.Zero) Fmod.ChannelSetMute(s.Channel, muted ? 1 : 0);
    }

    /// <summary>Mutes every other channel group under the master group (the game's own music/SFX buses).</summary>
    public void MuteGameAudio(bool mute)
    {
        if (mute)
        {
            if (_mutedOthers.Count > 0) return;
            if (Fmod.GetMasterChannelGroup(_system, out var master) != Fmod.OK) return;
            if (Fmod.GroupGetNumGroups(master, out int n) != Fmod.OK) return;
            for (int i = 0; i < n; i++)
            {
                if (Fmod.GroupGetGroup(master, i, out var g) != Fmod.OK || g == _group || g == IntPtr.Zero) continue;
                if (Fmod.GroupGetMute(g, out int m) == Fmod.OK && m == 0 && Fmod.GroupSetMute(g, 1) == Fmod.OK) _mutedOthers.Add(g);
            }
        }
        else
        {
            foreach (var g in _mutedOthers) Fmod.GroupSetMute(g, 0);
            _mutedOthers.Clear();
        }
    }

    void StopChannels()
    {
        if (_group != IntPtr.Zero) Fmod.GroupStop(_group);
        foreach (var s in Stems) s.Channel = IntPtr.Zero;
    }

    public void Dispose()
    {
        MuteGameAudio(false);
        StopChannels();
        Playing = false;
        foreach (var s in Stems) if (s.Sound != IntPtr.Zero) Fmod.SoundRelease(s.Sound);
        Stems.Clear();
        if (_group != IntPtr.Zero) Fmod.GroupRelease(_group);
        _group = IntPtr.Zero;
    }
}
