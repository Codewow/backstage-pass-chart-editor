using System;
using System.Runtime.InteropServices;
using System.Text;

namespace BackstagePass.ChartEditor.Audio;

/// <summary>
/// Direct bindings to the game's fmodstudio.dll core API (exported with the FMOD_ prefix).
/// Every entry point used here was checked against the DLL's export table.
/// </summary>
internal static class Fmod
{
    const string Lib = "fmodstudio";

    public const int OK = 0;
    public const uint MODE_LOOP_OFF = 0x1, MODE_2D = 0x8, MODE_CREATESTREAM = 0x80, MODE_ACCURATETIME = 0x4000;
    public const uint TIMEUNIT_MS = 1;

    [DllImport(Lib, EntryPoint = "FMOD_System_CreateSound")]
    static extern int CreateSoundRaw(IntPtr system, byte[] nameUtf8, uint mode, IntPtr exinfo, out IntPtr sound);
    public static int CreateSound(IntPtr system, string path, uint mode, out IntPtr sound) =>
        CreateSoundRaw(system, Encoding.UTF8.GetBytes(path + "\0"), mode, IntPtr.Zero, out sound);

    [DllImport(Lib, EntryPoint = "FMOD_System_CreateChannelGroup")]
    static extern int CreateChannelGroupRaw(IntPtr system, byte[] name, out IntPtr group);
    public static int CreateChannelGroup(IntPtr system, string name, out IntPtr group) =>
        CreateChannelGroupRaw(system, Encoding.UTF8.GetBytes(name + "\0"), out group);

    [DllImport(Lib, EntryPoint = "FMOD_System_PlaySound")] public static extern int PlaySound(IntPtr system, IntPtr sound, IntPtr group, int paused, out IntPtr channel);
    [DllImport(Lib, EntryPoint = "FMOD_System_GetMasterChannelGroup")] public static extern int GetMasterChannelGroup(IntPtr system, out IntPtr group);

    [DllImport(Lib, EntryPoint = "FMOD_Sound_Release")] public static extern int SoundRelease(IntPtr sound);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetLength")] public static extern int SoundGetLength(IntPtr sound, out uint length, uint unit);

    public const uint TIMEUNIT_PCMBYTES = 4;
    public const int FORMAT_PCM16 = 2, FORMAT_PCMFLOAT = 5;
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetFormat")] public static extern int SoundGetFormat(IntPtr sound, out int type, out int format, out int channels, out int bits);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetDefaults")] public static extern int SoundGetDefaults(IntPtr sound, out float frequency, out int priority);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_Lock")] public static extern int SoundLock(IntPtr sound, uint offset, uint length, out IntPtr ptr1, out IntPtr ptr2, out uint len1, out uint len2);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_Unlock")] public static extern int SoundUnlock(IntPtr sound, IntPtr ptr1, IntPtr ptr2, uint len1, uint len2);

    [DllImport(Lib, EntryPoint = "FMOD_Channel_SetPosition")] public static extern int ChannelSetPosition(IntPtr channel, uint position, uint unit);
    [DllImport(Lib, EntryPoint = "FMOD_Channel_GetPosition")] public static extern int ChannelGetPosition(IntPtr channel, out uint position, uint unit);
    [DllImport(Lib, EntryPoint = "FMOD_Channel_IsPlaying")] public static extern int ChannelIsPlaying(IntPtr channel, out int playing);
    [DllImport(Lib, EntryPoint = "FMOD_Channel_SetMute")] public static extern int ChannelSetMute(IntPtr channel, int mute);
    [DllImport(Lib, EntryPoint = "FMOD_Channel_Stop")] public static extern int ChannelStop(IntPtr channel);

    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_SetPaused")] public static extern int GroupSetPaused(IntPtr group, int paused);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_SetPitch")] public static extern int GroupSetPitch(IntPtr group, float pitch);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_SetVolume")] public static extern int GroupSetVolume(IntPtr group, float volume);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_Stop")] public static extern int GroupStop(IntPtr group);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_Release")] public static extern int GroupRelease(IntPtr group);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_GetNumGroups")] public static extern int GroupGetNumGroups(IntPtr group, out int count);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_GetGroup")] public static extern int GroupGetGroup(IntPtr group, int index, out IntPtr child);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_GetMute")] public static extern int GroupGetMute(IntPtr group, out int mute);
    [DllImport(Lib, EntryPoint = "FMOD_ChannelGroup_SetMute")] public static extern int GroupSetMute(IntPtr group, int mute);
}
