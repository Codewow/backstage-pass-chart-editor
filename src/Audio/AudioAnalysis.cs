using System;
using System.Collections.Generic;
using System.IO;

namespace BackstagePass.ChartEditor.Audio;

/// <summary>
/// Decodes audio files with the game's FMOD (whole file into a PCM sample, read through Sound_Lock because
/// Sound_ReadData is not exported) and reduces them to a frame-energy envelope for alignment.
/// Main thread only; decoding a song takes a moment.
/// </summary>
internal static class AudioAnalysis
{
    public const double Hop = 0.01;

    /// <summary>
    /// Decodes and mixes the given files to mono at roughly <paramref name="targetRate"/> (integer decimation by
    /// averaging). Returns the samples and the actual rate, or null.
    /// </summary>
    public static float[] DecodeMono(IntPtr system, List<string> files, int targetRate, double maxSec, List<string> errors, out int outRate)
    {
        float[] mix = null; outRate = 0;
        foreach (var f in files)
        {
            IntPtr snd = IntPtr.Zero;
            try
            {
                int r = Fmod.CreateSound(system, f, Fmod.MODE_2D | Fmod.MODE_LOOP_OFF, out snd);
                if (r != Fmod.OK || snd == IntPtr.Zero) { errors.Add($"{Path.GetFileName(f)}: FMOD {r}"); snd = IntPtr.Zero; continue; }
                Fmod.SoundGetFormat(snd, out _, out int fmt, out int ch, out _);
                Fmod.SoundGetDefaults(snd, out float rate, out _);
                bool isFloat = fmt == Fmod.FORMAT_PCMFLOAT;
                if ((fmt != Fmod.FORMAT_PCM16 && !isFloat) || ch < 1 || rate < 8000) { errors.Add($"{Path.GetFileName(f)}: format {fmt}/{ch}ch"); continue; }
                int dec = Math.Max(1, (int)(rate / targetRate));
                int thisRate = (int)Math.Round(rate / dec);
                if (outRate == 0) outRate = thisRate;
                else if (outRate != thisRate) { errors.Add($"{Path.GetFileName(f)}: sample rate differs, skipped"); continue; }
                Fmod.SoundGetLength(snd, out uint bytes, Fmod.TIMEUNIT_PCMBYTES);
                if (Fmod.SoundLock(snd, 0, bytes, out var p1, out var p2, out uint l1, out uint l2) != Fmod.OK) { errors.Add($"{Path.GetFileName(f)}: lock failed"); continue; }
                try
                {
                    int size = isFloat ? 4 : 2, bpf = size * ch;
                    long frames = (l1 + (long)l2) / bpf;
                    int nOut = (int)Math.Min(frames / dec, (long)(maxSec * thisRate));
                    mix ??= new float[nOut];
                    if (mix.Length < nOut) Array.Resize(ref mix, nOut);
                    float scale = 1f / (dec * ch);
                    unsafe
                    {
                        for (int k = 0; k < nOut; k++)
                        {
                            float acc = 0;
                            long f0 = (long)k * dec;
                            for (int i = 0; i < dec; i++)
                                for (int c = 0; c < ch; c++)
                                {
                                    long off = (f0 + i) * bpf + c * size;
                                    byte* q = off < l1 ? (byte*)p1 + off : (byte*)p2 + (off - l1);
                                    acc += isFloat ? *(float*)q : *(short*)q / 32768f;
                                }
                            mix[k] += acc * scale;
                        }
                    }
                }
                finally { Fmod.SoundUnlock(snd, p1, p2, l1, l2); }
            }
            catch (Exception e) { errors.Add($"{Path.GetFileName(f)}: {e.Message}"); }
            finally { if (snd != IntPtr.Zero) Fmod.SoundRelease(snd); }
        }
        return mix;
    }

    /// <summary>Summed energy per 10 ms frame of all given files (stems of one song), or null.</summary>
    public static float[] Energy(IntPtr system, List<string> files, double maxSec, List<string> errors)
    {
        float[] env = null;
        foreach (var f in files)
        {
            IntPtr snd = IntPtr.Zero;
            try
            {
                int r = Fmod.CreateSound(system, f, Fmod.MODE_2D | Fmod.MODE_LOOP_OFF, out snd);
                if (r != Fmod.OK || snd == IntPtr.Zero) { errors.Add($"{Path.GetFileName(f)}: FMOD {r}"); snd = IntPtr.Zero; continue; }
                Fmod.SoundGetFormat(snd, out _, out int fmt, out int ch, out _);
                Fmod.SoundGetDefaults(snd, out float rate, out _);
                bool isFloat = fmt == Fmod.FORMAT_PCMFLOAT;
                if ((fmt != Fmod.FORMAT_PCM16 && !isFloat) || ch < 1 || rate < 8000) { errors.Add($"{Path.GetFileName(f)}: format {fmt}/{ch}ch"); continue; }
                Fmod.SoundGetLength(snd, out uint bytes, Fmod.TIMEUNIT_PCMBYTES);
                if (Fmod.SoundLock(snd, 0, bytes, out var p1, out var p2, out uint l1, out uint l2) != Fmod.OK) { errors.Add($"{Path.GetFileName(f)}: lock failed"); continue; }
                try
                {
                    int size = isFloat ? 4 : 2, bpf = size * ch;
                    long frames = (l1 + (long)l2) / bpf;
                    int hop = Math.Max(1, (int)Math.Round(rate * Hop));
                    int nOut = (int)Math.Min(frames / hop, (long)(maxSec / Hop));
                    env ??= new float[nOut];
                    if (env.Length < nOut) Array.Resize(ref env, nOut);
                    unsafe
                    {
                        for (int k = 0; k < nOut; k++)
                        {
                            double e = 0;
                            long f0 = (long)k * hop;
                            for (int i = 0; i < hop; i += 2) // every other sample frame is plenty for an envelope
                            {
                                long off = (f0 + i) * bpf;
                                byte* q = off < l1 ? (byte*)p1 + off : (byte*)p2 + (off - l1);
                                float v = isFloat ? *(float*)q : *(short*)q / 32768f;
                                e += v * v;
                            }
                            env[k] += (float)e;
                        }
                    }
                }
                finally { Fmod.SoundUnlock(snd, p1, p2, l1, l2); }
            }
            catch (Exception e) { errors.Add($"{Path.GetFileName(f)}: {e.Message}"); }
            finally { if (snd != IntPtr.Zero) Fmod.SoundRelease(snd); }
        }
        return env;
    }
}
