using System;
using System.Linq;
using HarmonyLib;
using BackstagePass.ChartEditor.Editor;

namespace BackstagePass.ChartEditor.Game;

/// <summary>
/// Keeps the game's menus from reacting to keyboard/controller input while the editor is open.
/// Every menu action (MenuInputs.StartInput/EndInput/held repeats, UI presses) goes through
/// InputManager.SendMenuInput(int, InputControl, double, MenuAction, MenuInputState). The prefix takes
/// no parameters, so no argument marshalling/boxing happens in the hook.
/// </summary>
internal static class InputBlock
{
    public static void Apply(Harmony h)
    {
        var t = AccessTools.TypeByName("RebirthClient.Common.Input.InputManager");
        if (t == null) { Plugin.L.LogWarning("InputManager not found; game menus will still react while editing"); return; }
        int n = 0;
        foreach (var m in AccessTools.GetDeclaredMethods(t).Where(m => m.Name == "SendMenuInput" || m.Name == "SendMenuPressFromUI"))
        {
            try { h.Patch(m, prefix: new HarmonyMethod(typeof(InputBlock), nameof(Prefix))); n++; }
            catch (Exception e) { Plugin.L.LogWarning($"hook {m.Name} failed: {e.Message}"); }
        }
        Plugin.L.LogInfo($"Menu input block installed on {n} method(s)");
    }

    static bool Prefix() => !(EditorController.IsOpen && Plugin.BlockGameInput.Value);
}
