using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using BackstagePass.ChartEditor.Editor;
using BackstagePass.ChartEditor.Game;
using UnityEngine;

namespace BackstagePass.ChartEditor;

[BepInPlugin(Guid, "Backstage Pass Chart Editor", "0.2.0")]
public class Plugin : BasePlugin
{
    public const string Guid = "local.backstagepass.charteditor";
    const string OldGuid = "local.backstagepass.charteditor";
    internal static ManualLogSource L;

    internal static ConfigEntry<string> SongsFolder;
    internal static ConfigEntry<string> ToggleKey;
    internal static ConfigEntry<float> UiScale;
    internal static ConfigEntry<bool> MuteGameAudio;
    internal static ConfigEntry<bool> BlockGameInput;
    internal static ConfigEntry<bool> BlockGameMouse;

    public override void Load()
    {
        L = Log;
        MigrateConfig();
        SongsFolder = Config.Bind("General", "SongsFolder", DefaultSongsFolder(),
            "Songs folder to browse (Clone Hero format: scanned recursively for song.ini). Defaults to the Backstage Pass loader setting.");
        ToggleKey = Config.Bind("General", "ToggleKey", "F8", "Key that opens/closes the editor (UnityEngine.KeyCode name).");
        UiScale = Config.Bind("General", "UiScale", 1.0f, "Extra UI scale on top of automatic scaling to the screen height (1080p = 1.0).");
        MuteGameAudio = Config.Bind("General", "MuteGameAudio", true, "Mute the game's own music/sounds while the editor is open.");
        BlockGameInput = Config.Bind("General", "BlockGameInput", true, "Stop the game's menus from reacting to input while the editor is open.");
        BlockGameMouse = Config.Bind("General", "BlockGameMouse", true, "Disable the game's UI EventSystem (mouse clicks) while the editor is open.");

        ClassInjector.RegisterTypeInIl2Cpp<EditorHost>();
        var go = new GameObject("BackstagePassChartEditor");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<EditorHost>();

        try { InputBlock.Apply(new Harmony(Guid)); }
        catch (Exception e) { L.LogWarning("Input blocking hooks failed: " + e.Message); }
        L.LogInfo($"Chart editor ready. Press {ToggleKey.Value} in the menus. Songs folder: {SongsFolder.Value}");
    }

    /// <summary>Carries settings over from the plugin's previous name (the old file is left in place).</summary>
    void MigrateConfig()
    {
        try
        {
            var newCfg = Path.Combine(Paths.ConfigPath, Guid + ".cfg");
            var oldCfg = Path.Combine(Paths.ConfigPath, OldGuid + ".cfg");
            if (!File.Exists(newCfg) && File.Exists(oldCfg))
            {
                File.Copy(oldCfg, newCfg);
                Config.Reload();
                L.LogInfo($"Copied settings from {OldGuid}.cfg");
            }
        }
        catch (Exception e) { L.LogWarning("Config migration failed: " + e.Message); }
    }

    static string DefaultSongsFolder()
    {
        // Reuse the loader plugin's configured folder when present.
        try
        {
            var cfg = Path.Combine(Paths.ConfigPath, "local.backstagepass.cfg");
            if (!File.Exists(cfg)) cfg = Path.Combine(Paths.ConfigPath, "local.backstagepass.cfg");
            if (File.Exists(cfg))
                foreach (var line in File.ReadLines(cfg))
                {
                    var l = line.Trim();
                    if (l.StartsWith("SongsFolder", StringComparison.Ordinal) && l.Contains('='))
                    {
                        var v = l.Substring(l.IndexOf('=') + 1).Trim();
                        if (v.Length > 0) return v;
                    }
                }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
    }
}
