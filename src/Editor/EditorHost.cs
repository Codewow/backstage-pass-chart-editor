using System;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

/// <summary>
/// Minimal IL2CPP-injected MonoBehaviour. All logic lives in the plain C# <see cref="EditorController"/>
/// so the injected type only exposes Unity messages with no managed-only signatures.
/// </summary>
public class EditorHost : MonoBehaviour
{
    public EditorHost(IntPtr ptr) : base(ptr) { }

    static EditorController _controller;

    void Awake()
    {
        _controller ??= new EditorController();
        try { useGUILayout = false; } catch { }
    }

    /// <summary>Opens the editor (called from the Backstage menu on the main thread).</summary>
    public static void OpenFromHub() { _controller ??= new EditorController(); _controller.OpenExternal(); }

    void Update() => _controller?.Update();

    void OnGUI() => _controller?.OnGUI();

    void OnApplicationQuit() => _controller?.Shutdown();
}
