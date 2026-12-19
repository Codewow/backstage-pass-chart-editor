using System;
using System.Collections.Generic;
using System.Diagnostics;
using BackstagePass.ChartEditor.Audio;
using BackstagePass.ChartEditor.Model;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

/// <summary>
/// The editor: an IMGUI overlay drawn with GUI.* calls and explicit rects only (GUILayout, Toggle,
/// sliders and scroll views may be stripped from the IL2CPP build, so none are used).
/// </summary>
internal sealed partial class EditorController
{
    public static volatile bool IsOpen;

    enum Mode { Browser, Editor }
    Mode _mode = Mode.Browser;
    bool _help;

    // virtual canvas (1080 units high), scaled to the screen with GUI.matrix
    float _scale = 1, W = 1920, H = 1080;

    Texture2D _white;
    GUIStyle _lbl, _lblSmall, _lblRight, _lblCenter, _lblBold, _lblTitle;
    KeyCode _toggleKey = KeyCode.F8;
    double _lastToggle = -10;
    readonly Stopwatch _time = Stopwatch.StartNew();
    double Now => _time.Elapsed.TotalSeconds;

    // modal dialog
    string _modalText;
    List<(string Label, Action Act)> _modalButtons;
    bool ModalOpen => _modalText != null;

    string _status = "";
    double _statusTime;
    bool _statusError;

    string _lastGuiError;
    UnityEngine.EventSystems.EventSystem _disabledEventSystem;

    public EditorController()
    {
        if (Enum.TryParse<KeyCode>(Plugin.ToggleKey.Value, true, out var k)) _toggleKey = k;
        else Plugin.L.LogWarning($"Unknown ToggleKey '{Plugin.ToggleKey.Value}', using F8");
    }

    // ------------------------------------------------------------------ lifecycle

    void Toggle()
    {
        if (Now - _lastToggle < 0.3) return; // the key can arrive both via Input System and IMGUI
        _lastToggle = Now;
        if (IsOpen) Close(); else Open();
    }

    internal void OpenExternal() { if (IsOpen) return; _lastToggle = Now; Open(); }

    void Open()
    {
        IsOpen = true;
        if (Plugin.MuteGameAudio.Value) _audio?.MuteGameAudio(true);
        if (Plugin.BlockGameMouse.Value)
        {
            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es != null && es.enabled) { es.enabled = false; _disabledEventSystem = es; }
            }
            catch (Exception e) { Plugin.L.LogWarning("Could not disable EventSystem: " + e.Message); }
        }
        if (_songs == null && !_scanning) StartScan();
        Plugin.L.LogInfo("Chart editor opened");
    }

    void Close()
    {
        IsOpen = false;
        if (_playing) TogglePlay();
        _audio?.MuteGameAudio(false);
        try { if (_disabledEventSystem != null) _disabledEventSystem.enabled = true; } catch { }
        _disabledEventSystem = null;
        GUIUtility.keyboardControl = 0;
        Plugin.L.LogInfo("Chart editor closed");
    }

    public void Shutdown()
    {
        // The game is quitting: FMOD releases every sound/channel group with its system, and calling into
        // it here could race its own shutdown, so just drop the reference.
        IsOpen = false;
        _audio = null;
    }

    public void Update()
    {
        try
        {
            // Fallback toggle through the Input System in case IMGUI key events are not delivered.
            if (_toggleKey == KeyCode.F8)
            {
                var kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null && kb.f8Key.wasPressedThisFrame) Toggle();
            }
            if (!IsOpen) return;
            _audio?.Update();
            if (_playing)
            {
                if (_audio != null && _audio.Stems.Count > 0)
                {
                    _viewSec = _audio.Position;
                    if (!_audio.Playing) { _playing = false; SnapView(); }
                }
                else
                {
                    _viewSec = _silentBase + _silentClock.Elapsed.TotalSeconds * _speed;
                    if (_viewSec > SongLengthSec) { _playing = false; _viewSec = SongLengthSec; }
                }
            }
            if (_s != null) VocalUpdate();
        }
        catch (Exception e) { LogOnce("Update: " + e); }
    }

    public void OnGUI()
    {
        try
        {
            var e = Event.current;
            if (e == null) return;
            if (e.type == EventType.KeyDown && e.keyCode == _toggleKey) { Toggle(); e.Use(); return; }
            if (!IsOpen) return;

            EnsureResources();
            // a click anywhere drops text-field focus; a clicked text field re-takes it while drawing
            if (_mode == Mode.Editor && e.type == EventType.MouseDown) GUIUtility.keyboardControl = 0;
            _scale = Math.Max(0.5f, Screen.height / 1080f * Math.Clamp(Plugin.UiScale.Value, 0.5f, 3f));
            W = Screen.width / _scale; H = Screen.height / _scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1));

            Fill(new Rect(0, 0, W, H), new Color(0.04f, 0.04f, 0.06f, 0.92f));

            if (ModalOpen || _help)
            {
                // Only the dialog / help panel take input.
                if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { _modalText = null; _help = false; e.Use(); }
                else if (_help && e.type == EventType.KeyDown && e.keyCode == KeyCode.F1) { _help = false; e.Use(); }
                GUI.enabled = false;
            }

            if (_mode == Mode.Browser) DrawBrowser(e); else DrawEditor(e);

            GUI.enabled = true;
            if (_help) DrawHelp();
            if (ModalOpen) DrawModal();
            DrawStatus();

            // Swallow leftover input so nothing below the overlay sees it.
            if (e.type == EventType.KeyDown || e.type == EventType.MouseDown || e.type == EventType.ScrollWheel) e.Use();
        }
        catch (Exception ex) { LogOnce("OnGUI: " + ex); }
        finally { try { GUI.matrix = Matrix4x4.identity; GUI.color = Color.white; GUI.enabled = true; } catch { } }
    }

    void LogOnce(string msg)
    {
        if (msg == _lastGuiError) return;
        _lastGuiError = msg;
        Plugin.L.LogError(msg);
        SetStatus("internal error, see BepInEx log", true);
    }

    void EnsureResources()
    {
        if (_white == null)
        {
            _white = new Texture2D(1, 1);
            _white.SetPixel(0, 0, Color.white);
            _white.Apply();
            _white.hideFlags = HideFlags.HideAndDontSave;
        }
        if (_lbl == null)
        {
            _lbl = MakeStyle(14, TextAnchor.MiddleLeft, false);
            _lblSmall = MakeStyle(12, TextAnchor.MiddleLeft, false);
            _lblRight = MakeStyle(12, TextAnchor.MiddleRight, false);
            _lblCenter = MakeStyle(13, TextAnchor.MiddleCenter, false);
            _lblBold = MakeStyle(15, TextAnchor.MiddleLeft, true);
            _lblTitle = MakeStyle(20, TextAnchor.MiddleLeft, true);
        }
    }

    static GUIStyle MakeStyle(int size, TextAnchor anchor, bool bold)
    {
        var s = new GUIStyle(GUI.skin.label);
        s.fontSize = size;
        s.alignment = anchor;
        if (bold) s.fontStyle = FontStyle.Bold;
        s.normal.textColor = Color.white;
        return s;
    }

    // ------------------------------------------------------------------ drawing helpers

    void Fill(Rect r, Color c)
    {
        GUI.color = c;
        GUI.DrawTexture(r, _white);
        GUI.color = Color.white;
    }

    void Outline(Rect r, Color c, float t = 2)
    {
        Fill(new Rect(r.x, r.y, r.width, t), c);
        Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
        Fill(new Rect(r.x, r.y, t, r.height), c);
        Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
    }

    void Text(Rect r, string s, GUIStyle st = null, Color? c = null)
    {
        if (c.HasValue) GUI.color = c.Value;
        GUI.Label(r, s, st ?? _lbl);
        GUI.color = Color.white;
    }

    bool Button(Rect r, string label, bool active = false, bool enabled = true)
    {
        var prevEnabled = GUI.enabled;
        if (!enabled) GUI.enabled = false;
        GUI.backgroundColor = active ? new Color(0.3f, 0.8f, 1f) : Color.white;
        bool clicked = GUI.Button(r, label);
        GUI.backgroundColor = Color.white;
        GUI.enabled = prevEnabled;
        return clicked;
    }

    string Field(Rect r, string value, string name)
    {
        GUI.SetNextControlName(name);
        return GUI.TextField(r, value ?? "");
    }

    static bool TextFocused() => GUIUtility.keyboardControl != 0;

    void SetStatus(string s, bool error = false)
    {
        _status = s; _statusTime = Now; _statusError = error;
        if (error) Plugin.L.LogWarning(s); else Plugin.L.LogInfo(s);
    }

    void DrawStatus()
    {
        if (string.IsNullOrEmpty(_status)) return;
        var age = Now - _statusTime;
        if (age > 12 && !_statusError) return;
        var r = new Rect(8, H - 28, W - 16, 24);
        Fill(r, new Color(0, 0, 0, 0.6f));
        Text(new Rect(r.x + 8, r.y, r.width - 16, r.height), _status, _lbl, _statusError ? new Color(1f, 0.5f, 0.4f) : new Color(0.7f, 1f, 0.7f));
    }

    void ShowModal(string text, params (string, Action)[] buttons)
    {
        _modalText = text;
        _modalButtons = new List<(string, Action)>(buttons);
    }

    void DrawModal()
    {
        float w = 640, h = 200;
        var r = new Rect((W - w) / 2, (H - h) / 2, w, h);
        Fill(new Rect(0, 0, W, H), new Color(0, 0, 0, 0.5f));
        Fill(r, new Color(0.12f, 0.12f, 0.16f, 1f));
        Outline(r, new Color(0.3f, 0.8f, 1f));
        Text(new Rect(r.x + 20, r.y + 14, w - 40, h - 70), _modalText, _lbl);
        float bw = (w - 40 - (_modalButtons.Count - 1) * 10) / _modalButtons.Count;
        for (int i = 0; i < _modalButtons.Count; i++)
        {
            var (label, act) = _modalButtons[i];
            if (Button(new Rect(r.x + 20 + i * (bw + 10), r.yMax - 50, bw, 34), label))
            {
                _modalText = null;
                try { act?.Invoke(); } catch (Exception ex) { SetStatus(ex.Message, true); }
                break;
            }
        }
    }

    // (key, description); a null key marks a heading, an empty entry a blank line
    static readonly (string Key, string Desc)[] HelpLines =
    {
        (null, "GENERAL"),
        ("F8", "open / close the editor (your work stays open in memory)"),
        ("F1 / Ctrl+O", "this help / song browser"),
        ("Ctrl+S", "save: MIDI songs -> notes.mid (other tracks kept), others -> notes.chart; old file backed up first"),
        ("Ctrl+M", "merge parts from another copy of this song (browser shows copies as x2, x3...)"),
        ("Ctrl+Z / Ctrl+Y", "undo / redo (also Ctrl+Shift+Z)"),
        ("Esc", "clear selection, close dialog, leave a text field"),
        ("", ""),
        (null, "NAVIGATION"),
        ("Space", "play / pause          , and .  playback speed down / up"),
        ("Up / Down, wheel", "move one grid step          PgUp / PgDn  one measure"),
        ("Home / End", "song start / end          Ctrl+wheel or + / -  zoom"),
        ("[ / ]", "coarser / finer grid snap          click the bar below the highway to seek"),
        ("", ""),
        (null, "NOTES (at the yellow cursor line; also works while playing)"),
        ("0-5", "guitar: 1-5 green..orange, 0 open     drums: 0 kick, 1-4 red/yellow/blue/green"),
        ("Left click", "add a note on empty space / select a note (Shift+click adds to selection)"),
        ("Shift+drag", "box select          Left drag on a note: set the chord's sustain"),
        ("Right click", "delete note (on empty space: clear selection)"),
        ("Delete, Ctrl+A", "delete selection, select all"),
        ("Ctrl+C / X / V", "copy / cut / paste at the cursor"),
        ("Ctrl+Up/Down", "move selection one grid step          Left / Right: move selection one lane"),
        ("Shift+Up/Down", "lengthen / shorten sustains of the selection (or notes at the cursor)"),
        ("F / T", "guitar: forced (flips strum/HOPO) / tap, for whole chords"),
        ("C / X", "drums: cymbal on yellow/blue/green / 2x kick (expert+)"),
        ("P", "star power phrase over the selection; nothing selected: remove phrase at cursor"),
        ("", ""),
        (null, "TRACKS / SYNC"),
        ("Tab / Shift+Tab", "next instrument / next difficulty"),
        ("B / Q / M", "set tempo from the BPM field at cursor / tap tempo / add section at cursor"),
        ("", ""),
        (null, "VOCALS (top bar 'Vocals': piano roll, time runs left to right; lyrics below, percussion at the bottom)"),
        ("Mouse", "click: add note (drag = length) / select; drag a note: move in time + pitch; drag its right edge: length"),
        ("Up/Down (+Shift)", "pitch -/+1 (octave)     Left/Right: cursor     Ctrl+Left/Right: move     Shift+Left/Right: length"),
        ("N / Enter / Tab", "new note at cursor + type its lyric / edit the lyric / next note (Tab inside the lyric field too)"),
        ("T  G  H  J", "talkie (#), slide (+), hidden ($), joined to next syllable (-)      E / Shift+E: percussion / hidden"),
        ("P, Sh+P / K, Sh+K", "star power on the phrase at cursor, phrase from selection / split phrase at cursor, merge with next"),
        ("Y (tap mode)", "while the song plays, hold Y for each syllable of the typed lyrics: placed for as long as held"),
        ("V / D / R", "solo vocals stem / pitch of the selection from the pitch guide / pitch range fit or full"),
        ("", ""),
        (null, "Gems: plain = strum, white ring = HOPO, dark centre = tap. Drums: square = tom, ring = cymbal."),
        (null, "The game reads star power from Expert only. notes.mid takes priority over notes.chart."),
        (null, "Merge: pick a copy, set/auto-detect the offset (source notes show as outlines; play to check), tick parts, Apply. Undo with Ctrl+Z."),
    };

    void DrawHelp()
    {
        float w = Math.Min(1000, W - 40), h = Math.Min(HelpLines.Length * 20 + 64, H - 40);
        var r = new Rect((W - w) / 2, (H - h) / 2, w, h);
        Fill(r, new Color(0.08f, 0.08f, 0.11f, 0.98f));
        Outline(r, new Color(0.3f, 0.8f, 1f));
        Text(new Rect(r.x + 16, r.y + 8, 400, 26), "Chart editor - keyboard & mouse", _lblBold);
        if (Button(new Rect(r.xMax - 96, r.y + 8, 80, 26), "Close")) _help = false;
        for (int i = 0; i < HelpLines.Length; i++)
        {
            var (k, d) = HelpLines[i];
            float y = r.y + 42 + i * 20;
            if (k == null) Text(new Rect(r.x + 16, y, w - 32, 20), d, _lblSmall, new Color(0.5f, 0.85f, 1f));
            else
            {
                Text(new Rect(r.x + 24, y, 170, 20), k, _lblSmall, new Color(1f, 0.9f, 0.5f));
                Text(new Rect(r.x + 200, y, w - 216, 20), d, _lblSmall);
            }
        }
    }

    static string FormatTime(double sec)
    {
        if (sec < 0) sec = 0;
        int m = (int)(sec / 60);
        return $"{m}:{sec - m * 60:00.000}";
    }
}
