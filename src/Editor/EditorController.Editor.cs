using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using BackstagePass.ChartEditor.Audio;
using BackstagePass.ChartEditor.Model;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

internal sealed partial class EditorController
{
    EditSession _s;
    AudioPlayer _audio;
    double _viewSec;            // chart time (seconds) at the cursor / strike line
    float _pps = 320;           // pixels per second
    bool _playing;
    float _speed = 1f;
    readonly Stopwatch _silentClock = new();
    double _silentBase;

    static readonly int[] SnapDivs = { 1, 2, 4, 8, 12, 16, 24, 32, 48, 64, 0 };
    int _snapIdx = 5; // 1/16

    string _bpmText = "120", _tsNum = "4", _tsDen = "4", _sectionName = "";
    readonly List<double> _taps = new();

    enum Drag { None, Sustain, Box, Seek, VMove, VLen, VBox }
    Drag _drag;
    long _dragTick; Vector2 _dragStart, _dragNow; bool _dragMoved, _dragAdd;

    // layout (virtual units)
    const float TopH = 40, PanelW = 350, RightW = 240, LaneW = 62, NoteH = 16;
    float _hx, _hw, _hy0, _hy1, _strikeY;
    int _lanes;
    Rect _seekR;

    static readonly Color[] GuitarCol =
    {
        new(0.72f, 0.35f, 0.95f), new(0.15f, 0.85f, 0.25f), new(0.95f, 0.2f, 0.2f),
        new(0.98f, 0.88f, 0.15f), new(0.2f, 0.5f, 1f), new(1f, 0.55f, 0.1f),
    };
    static readonly Color[] Drum4Col =
    {
        new(1f, 0.55f, 0.1f), new(0.95f, 0.2f, 0.2f), new(0.98f, 0.88f, 0.15f), new(0.2f, 0.5f, 1f), new(0.15f, 0.85f, 0.25f), new(0.15f, 0.85f, 0.25f),
    };
    static readonly Color[] Drum5Col =
    {
        new(1f, 0.55f, 0.1f), new(0.95f, 0.2f, 0.2f), new(0.98f, 0.88f, 0.15f), new(0.2f, 0.5f, 1f), new(1f, 0.55f, 0.1f), new(0.15f, 0.85f, 0.25f),
    };
    static readonly string[] GuitarLaneNames = { "Open", "G", "R", "Y", "B", "O" };
    static readonly string[] Drum4LaneNames = { "Kick", "R", "Y", "B", "G", "G" };
    static readonly string[] Drum5LaneNames = { "Kick", "R", "Y", "B", "O", "G" };

    long SnapStep
    {
        get
        {
            int div = SnapDivs[_snapIdx];
            return div <= 0 ? 1 : Math.Max(1, _s.Chart.Resolution * 4 / div);
        }
    }
    string SnapLabel => SnapDivs[_snapIdx] <= 0 ? "free" : $"1/{SnapDivs[_snapIdx]}" + (SnapDivs[_snapIdx] % 3 == 0 ? " (triplet)" : "");

    TempoMap Map => _s.Chart.Map;
    long CursorTick => _s.Chart.Snap(Map.SecToTick(_viewSec), SnapStep);
    double _chartEndSec; int _chartEndVersion = -1; EditSession _chartEndSession;
    double SongLengthSec
    {
        get
        {
            if (_s == null) return 30;
            if (_chartEndVersion != _s.Version || _chartEndSession != _s)
            {
                _chartEndSec = Map.TickToSec(_s.Chart.LastTick()) + 4;
                _chartEndVersion = _s.Version; _chartEndSession = _s;
            }
            return Math.Max(30, Math.Max(_audio?.LengthSec ?? 0, _chartEndSec));
        }
    }

    float YOf(double sec) => (float)(_strikeY - (sec - _viewSec) * _pps);
    double SecAt(float y) => _viewSec + (_strikeY - y) / _pps;

    // ------------------------------------------------------------------ main

    void DrawEditor(Event e)
    {
        if (_s == null) { _mode = Mode.Browser; return; }
        bool input = !ModalOpen && !_help;
        Layout();
        bool vox = VMode;
        if (vox) VLayout();

        if (input && e.type == EventType.KeyDown && e.keyCode != KeyCode.None) HandleKey(e);
        // the tab character must not reach the lyric field (Tab moves to the next note there)
        if (vox && e.type == EventType.KeyDown && e.character == '\t') e.Use();
        if (vox && input && e.type == EventType.KeyUp && e.keyCode == KeyCode.Y && _tapMode) { TapRelease(); e.Use(); }
        if (input && e.isMouse || input && e.type == EventType.ScrollWheel) { if (vox) HandleVocalMouse(e); else HandleMouse(e); }

        vox = VMode; // a key may have switched views
        if (vox) VLayout();
        if (e.type == EventType.Repaint) { if (vox) DrawVocals(e); else DrawHighway(e); }
        DrawTopBar(input);
        if (vox) DrawVocalPanel(input, e);
        else if (_merge != null) DrawMergePanel(input); else DrawPanel(input);
        if (e.type == EventType.Repaint) DrawSeekBar();
    }

    void Layout()
    {
        _lanes = _s.IsDrums ? _s.MaxLane + 1 : 6;
        _hw = _lanes * LaneW;
        float avail = W - PanelW - RightW - 80;
        _hx = PanelW + 80 + Math.Max(0, (avail - _hw) / 2);
        _hy0 = TopH + 8;
        _hy1 = H - 74;
        _strikeY = _hy0 + (_hy1 - _hy0) * 0.8f;
        _seekR = new Rect(PanelW + 20, _hy1 + 12, W - PanelW - 40, 16);
    }

    // ------------------------------------------------------------------ playback / navigation

    void TogglePlay()
    {
        if (_s == null) return;
        if (!_playing)
        {
            if (_viewSec >= SongLengthSec - 0.05) _viewSec = 0;
            if (_audio != null && _audio.Stems.Count > 0) _audio.Play(_viewSec);
            else { _silentBase = _viewSec; _silentClock.Restart(); }
            _playing = true;
        }
        else
        {
            if (_audio != null && _audio.Stems.Count > 0) { _viewSec = _audio.Position; _audio.Pause(); }
            _playing = false;
            SnapView();
        }
    }

    void SnapView() { if (_s != null) _viewSec = Map.TickToSec(CursorTick); }

    void SeekTo(double sec)
    {
        _viewSec = Math.Clamp(sec, 0, SongLengthSec);
        if (_playing)
        {
            if (_audio != null && _audio.Stems.Count > 0) _audio.Seek(_viewSec);
            else { _silentBase = _viewSec; _silentClock.Restart(); }
        }
    }

    void SeekTick(long tick) => SeekTo(Map.TickToSec(Math.Max(0, tick)));

    void StepCursor(int dir)
    {
        long cur = CursorTick, step = SnapStep;
        long next = _s.Chart.Snap(cur + dir * step, step);
        if (next == cur) next = cur + dir * step;
        SeekTick(next);
    }

    void StepMeasure(int dir)
    {
        long cur = CursorTick;
        var ts = _s.Chart.TimeSigAt(cur);
        long mt = _s.Chart.MeasureTicks(ts);
        long start = ts.Tick + (cur - ts.Tick) / mt * mt;
        long next = dir > 0 ? start + mt : (cur == start ? start - _s.Chart.MeasureTicks(_s.Chart.TimeSigAt(Math.Max(0, start - 1))) : start);
        SeekTick(Math.Max(0, next));
    }

    void SetSpeed(float s)
    {
        _speed = (float)Math.Round(Math.Clamp(s, 0.25f, 2f), 2);
        if (_audio != null) _audio.SetSpeed(_speed);
        if (_playing && (_audio == null || _audio.Stems.Count == 0)) { _silentBase = _viewSec; _silentClock.Restart(); }
    }

    void Zoom(float f) => _pps = Math.Clamp(_pps * f, 40, 3000);

    // ------------------------------------------------------------------ keyboard

    void HandleKey(Event e)
    {
        bool ctrl = e.control || e.command, shift = e.shift;
        var k = e.keyCode;

        if (TextFocused())
        {
            if (VMode && _lyricFocus && k == KeyCode.Tab) { LyricTab(shift ? -1 : 1); e.Use(); return; }
            if (VMode && _lyricFocus && k == KeyCode.Escape) _lyricDirty = false; // Esc drops the typed lyric
            if (k == KeyCode.Escape || k == KeyCode.Return || k == KeyCode.KeypadEnter) { GUIUtility.keyboardControl = 0; e.Use(); }
            else if (ctrl && k == KeyCode.S) { if (VMode) CommitLyric(); Save(); e.Use(); }
            return; // let the text field have everything else
        }
        if (VMode) { HandleVocalKey(e); return; }

        long cur = CursorTick, step = SnapStep;
        bool used = true;
        int digit = k >= KeyCode.Alpha0 && k <= KeyCode.Alpha9 ? k - KeyCode.Alpha0
                  : k >= KeyCode.Keypad0 && k <= KeyCode.Keypad9 ? k - KeyCode.Keypad0 : -1;
        if (digit >= 0 && !ctrl)
        {
            if (digit > _s.MaxLane) SetStatus($"lane {digit} not available on {InstInfo.Names[(int)_s.Inst]}");
            else
            {
                bool added = _s.ToggleNote(cur, digit);
                SetStatus($"{(added ? "added" : "removed")} {LaneNames()[digit]} at {Where(cur)}");
            }
            e.Use();
            return;
        }

        switch (k)
        {
            case KeyCode.Space: TogglePlay(); break;
            case KeyCode.UpArrow:
                if (ctrl) SetStatus(_s.MoveSelection(step, 0));
                else if (shift) SetStatus(_s.AdjustSustain(step, cur));
                else StepCursor(1);
                break;
            case KeyCode.DownArrow:
                if (ctrl) SetStatus(_s.MoveSelection(-step, 0));
                else if (shift) SetStatus(_s.AdjustSustain(-step, cur));
                else StepCursor(-1);
                break;
            case KeyCode.LeftArrow: SetStatus(_s.MoveSelection(0, -1)); break;
            case KeyCode.RightArrow: SetStatus(_s.MoveSelection(0, 1)); break;
            case KeyCode.PageUp: StepMeasure(1); break;
            case KeyCode.PageDown: StepMeasure(-1); break;
            case KeyCode.Home: SeekTo(0); break;
            case KeyCode.End: SeekTick(_s.Chart.LastTick()); break;
            case KeyCode.Delete:
            case KeyCode.Backspace:
                SetStatus($"deleted {_s.DeleteSelection()} note(s)"); break;
            case KeyCode.Escape: _s.Selection.Clear(); break;
            case KeyCode.F1: _help = true; break;
            case KeyCode.Tab:
                if (shift) _s.SwitchTrack(_s.Inst, (_s.Diff + 3) % 4);
                else _s.SwitchTrack((Inst)(((int)_s.Inst + 1) % InstInfo.Count), _s.Diff);
                SetStatus($"{InstInfo.Names[(int)_s.Inst]} {InstInfo.DiffNames[_s.Diff]}");
                break;
            case KeyCode.LeftBracket: _snapIdx = Math.Max(0, _snapIdx - 1); break;
            case KeyCode.RightBracket: _snapIdx = Math.Min(SnapDivs.Length - 1, _snapIdx + 1); break;
            case KeyCode.Comma: SetSpeed(_speed - 0.05f); break;
            case KeyCode.Period: SetSpeed(_speed + 0.05f); break;
            case KeyCode.Equals: case KeyCode.KeypadPlus: Zoom(1.2f); break;
            case KeyCode.Minus: case KeyCode.KeypadMinus: Zoom(1 / 1.2f); break;
            case KeyCode.A: if (ctrl) { _s.SelectAll(); SetStatus($"selected {_s.Selection.Count} notes"); } else used = false; break;
            case KeyCode.C:
                if (ctrl) SetStatus($"copied {_s.Copy()} note(s)");
                else SetStatus(_s.ToggleDrumFlag(NoteFlags.Cymbal, cur));
                break;
            case KeyCode.X:
                if (ctrl) SetStatus($"cut {_s.Cut()} note(s)");
                else SetStatus(_s.ToggleDrumFlag(NoteFlags.DoubleKick, cur));
                break;
            case KeyCode.V: if (ctrl) SetStatus($"pasted {_s.Paste(cur)} note(s) at {Where(cur)}"); else used = false; break;
            case KeyCode.Z:
                if (ctrl) { var l = shift ? _s.Redo() : _s.Undo(); SetStatus(l == null ? "nothing to " + (shift ? "redo" : "undo") : (shift ? "redo " : "undo ") + l); }
                else used = false;
                break;
            case KeyCode.Y: if (ctrl) { var l = _s.Redo(); SetStatus(l == null ? "nothing to redo" : "redo " + l); } else used = false; break;
            case KeyCode.S: if (ctrl) Save(); else used = false; break;
            case KeyCode.O: if (ctrl) { _mode = Mode.Browser; _focusSearch = true; } else used = false; break;
            case KeyCode.F: SetStatus(_s.ToggleChordFlag(NoteFlags.Forced, cur)); break;
            case KeyCode.T: SetStatus(_s.ToggleChordFlag(NoteFlags.Tap, cur)); break;
            case KeyCode.P: SetStatus(_s.ToggleStarPower(cur)); break;
            case KeyCode.B: ApplyBpm(cur); break;
            case KeyCode.Q: TapTempo(); break;
            case KeyCode.M: if (ctrl) OpenMerge(); else AddSection(cur); break;
            default: used = false; break;
        }
        if (used) e.Use();
    }

    string[] LaneNames() => !_s.IsDrums ? GuitarLaneNames : _s.MaxLane >= 5 ? Drum5LaneNames : Drum4LaneNames;

    string Where(long tick)
    {
        var (m, b) = _s.Chart.MeasureBeat(tick);
        return $"M{m} beat {b:0.##}";
    }

    void ApplyBpm(long tick)
    {
        if (!double.TryParse(_bpmText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var bpm) || bpm < 10 || bpm > 1000)
        { SetStatus("BPM must be a number between 10 and 1000", true); return; }
        _s.SetTempo(tick, bpm);
        SeekTick(tick);
        SetStatus($"tempo {bpm:0.###} BPM at {Where(tick)}");
    }

    void TapTempo()
    {
        double t = Now;
        if (_taps.Count > 0 && t - _taps[^1] > 2.0) _taps.Clear();
        _taps.Add(t);
        if (_taps.Count > 9) _taps.RemoveAt(0);
        var bpm = TappedBpm();
        SetStatus(bpm > 0 ? $"tap tempo: {bpm:0.0} BPM ({_taps.Count} taps) - press 'Use' to copy it to the BPM field" : "tap tempo: keep tapping (Q)");
    }

    double TappedBpm() => _taps.Count < 2 ? 0 : 60.0 * (_taps.Count - 1) / (_taps[^1] - _taps[0]);

    void AddSection(long tick)
    {
        var name = string.IsNullOrWhiteSpace(_sectionName) ? $"Section {_s.Chart.Sections.Count + 1}" : _sectionName.Trim();
        _s.AddSection(tick, name);
        SetStatus($"section '{name}' at {Where(tick)}");
    }

    // ------------------------------------------------------------------ mouse

    int ColumnAt(float x) => Math.Clamp((int)Math.Floor((x - _hx) / LaneW), 0, _lanes - 1);
    bool InHighway(Vector2 p) => p.x >= _hx && p.x < _hx + _hw && p.y >= _hy0 && p.y < _hy1;

    (long Tick, int Lane)? HitTest(Vector2 p)
    {
        var t = _s.Track;
        double s0 = SecAt(p.y + NoteH * 0.7f), s1 = SecAt(p.y - NoteH * 0.7f);
        long t0 = (long)Math.Floor(Map.SecToTick(s0)), t1 = (long)Math.Ceiling(Map.SecToTick(s1));
        int col = ColumnAt(p.x);
        (long, int)? bar = null, best = null;
        float bestD = float.MaxValue;
        for (int i = t.LowerBound(t0); i < t.Notes.Count && t.Notes[i].Tick <= t1; i++)
        {
            var n = t.Notes[i];
            float d = Math.Abs(YOf(Map.TickToSec(n.Tick)) - p.y);
            if (n.Lane == col && d < bestD) { best = (n.Tick, n.Lane); bestD = d; }
            else if (n.Lane == 0) bar ??= (n.Tick, 0);
        }
        return best ?? bar;
    }

    long MouseTick(float y) => _s.Chart.Snap(Map.SecToTick(SecAt(y)), SnapStep);

    void HandleMouse(Event e)
    {
        var p = e.mousePosition;
        var type = e.type;
        bool ctrl = e.control || e.command;

        if (type == EventType.ScrollWheel)
        {
            if (p.x < PanelW) return;
            if (ctrl) Zoom(e.delta.y < 0 ? 1.15f : 1 / 1.15f);
            else StepCursor(e.delta.y < 0 ? 1 : -1);
            e.Use();
            return;
        }

        if (type == EventType.MouseDown)
        {
            if (_seekR.Contains(p) || new Rect(_seekR.x, _seekR.y - 6, _seekR.width, _seekR.height + 12).Contains(p))
            {
                _drag = Drag.Seek;
                SeekTo((p.x - _seekR.x) / _seekR.width * SongLengthSec);
                e.Use();
                return;
            }
            if (!InHighway(p)) return;
            GUIUtility.keyboardControl = 0;
            var hit = HitTest(p);
            if (e.button == 0)
            {
                if (e.shift && hit == null)
                {
                    _drag = Drag.Box; _dragStart = _dragNow = p; _dragAdd = true;
                }
                else if (hit is (long ht, int hl))
                {
                    if (e.shift || ctrl)
                    {
                        if (!_s.Selection.Remove((ht, hl))) _s.Selection.Add((ht, hl));
                    }
                    else if (!_s.Selection.Contains((ht, hl))) { _s.Selection.Clear(); _s.Selection.Add((ht, hl)); }
                    _drag = Drag.Sustain; _dragTick = ht; _dragStart = p; _dragMoved = false;
                }
                else
                {
                    long tick = MouseTick(p.y);
                    int lane = ColumnAt(p.x);
                    if (lane > _s.MaxLane) return;
                    _s.AddNote(tick, lane);
                    _s.Selection.Clear();
                    SetStatus($"added {LaneNames()[lane]} at {Where(tick)}");
                }
            }
            else if (e.button == 1)
            {
                if (hit is (long ht, int hl)) { _s.DeleteNote(ht, hl); SetStatus($"deleted {LaneNames()[hl]} at {Where(ht)}"); }
                else _s.Selection.Clear();
            }
            e.Use();
            return;
        }

        if (type == EventType.MouseDrag)
        {
            switch (_drag)
            {
                case Drag.Seek: SeekTo(Math.Clamp((p.x - _seekR.x) / _seekR.width, 0, 1) * SongLengthSec); e.Use(); break;
                case Drag.Box: _dragNow = p; e.Use(); break;
                case Drag.Sustain:
                    if (_s.IsDrums) break;
                    if (!_dragMoved && (p - _dragStart).magnitude > 5) { _dragMoved = true; _s.Begin("sustain"); }
                    if (_dragMoved)
                    {
                        long end = Math.Max(_dragTick, MouseTick(p.y));
                        _s.SetChordSustain(_dragTick, end, false);
                    }
                    e.Use();
                    break;
            }
            return;
        }

        if (type == EventType.MouseUp)
        {
            if (_drag == Drag.Box)
            {
                long a = (long)Math.Floor(Map.SecToTick(SecAt(Math.Max(_dragStart.y, _dragNow.y))));
                long b = (long)Math.Ceiling(Map.SecToTick(SecAt(Math.Min(_dragStart.y, _dragNow.y))));
                int la = ColumnAt(Math.Min(_dragStart.x, _dragNow.x)), lb = ColumnAt(Math.Max(_dragStart.x, _dragNow.x));
                _s.SelectRange(a, b, la, lb, _dragAdd);
                SetStatus($"{_s.Selection.Count} note(s) selected");
            }
            if (_drag != Drag.None) e.Use();
            _drag = Drag.None;
        }
    }

    // ------------------------------------------------------------------ highway rendering

    void DrawHighway(Event e)
    {
        var chart = _s.Chart;
        var track = _s.Track;
        var hwR = new Rect(_hx, _hy0, _hw, _hy1 - _hy0);
        Fill(hwR, new Color(0.08f, 0.08f, 0.1f, 0.95f));
        for (int l = 1; l < _lanes; l++) Fill(new Rect(_hx + l * LaneW, _hy0, 1, _hy1 - _hy0), new Color(1, 1, 1, 0.07f));

        double secTop = SecAt(_hy0), secBot = SecAt(_hy1);
        double tickTop = Map.SecToTick(secTop), tickBot = Math.Max(0, Map.SecToTick(secBot));

        // star power phrases: band on the left edge + faint highway tint
        foreach (var ph in track.StarPower)
        {
            if (ph.End < tickBot || ph.Tick > tickTop) continue;
            float ya = YOf(Map.TickToSec(ph.Tick)), yb = YOf(Map.TickToSec(ph.End));
            var r = ClipY(new Rect(_hx - 10, yb, 7, ya - yb));
            Fill(r, new Color(0.55f, 0.85f, 1f, 0.9f));
            Fill(ClipY(new Rect(_hx, yb, _hw, ya - yb)), new Color(0.55f, 0.85f, 1f, 0.06f));
        }

        // grid, beats, measures
        long step = SnapStep;
        for (int i = 0; i < chart.TimeSigs.Count; i++)
        {
            var ts = chart.TimeSigs[i];
            long end = i + 1 < chart.TimeSigs.Count ? chart.TimeSigs[i + 1].Tick : long.MaxValue;
            if (end < tickBot || ts.Tick > tickTop) continue;
            long beat = chart.BeatTicks(ts), measure = chart.MeasureTicks(ts);
            long from = Math.Max(ts.Tick, ts.Tick + (long)Math.Floor((tickBot - ts.Tick) / step) * step);
            float gridPx = (float)(step * (Map.TickToSec(ts.Tick + beat) - Map.TickToSec(ts.Tick)) / beat * _pps);
            for (long t = from; t <= tickTop && t < end; t += step)
            {
                float y = YOf(Map.TickToSec(t));
                long rel = t - ts.Tick;
                if (rel % measure == 0)
                {
                    Fill(new Rect(_hx, y - 1, _hw, 2), new Color(1, 1, 1, 0.55f));
                    var (mn, _) = chart.MeasureBeat(t);
                    Text(new Rect(_hx - 76, y - 10, 60, 20), mn.ToString(), _lblRight, new Color(0.8f, 0.8f, 0.85f));
                }
                else if (rel % beat == 0) Fill(new Rect(_hx, y, _hw, 1), new Color(1, 1, 1, 0.22f));
                else if (gridPx >= 6) Fill(new Rect(_hx, y, _hw, 1), new Color(1, 1, 1, 0.07f));
            }
        }

        // markers on the right: tempo, time signature, sections
        float mx = _hx + _hw + 14;
        foreach (var tp in chart.Tempos)
        {
            if (tp.Tick < tickBot || tp.Tick > tickTop) continue;
            float y = YOf(Map.TickToSec(tp.Tick));
            Fill(new Rect(_hx + _hw, y - 1, 10, 2), new Color(1f, 0.6f, 0.3f));
            Text(new Rect(mx, y - 18, 110, 18), $"{tp.Bpm:0.###} BPM", _lblSmall, new Color(1f, 0.7f, 0.4f));
        }
        foreach (var ts in chart.TimeSigs)
        {
            if (ts.Tick < tickBot || ts.Tick > tickTop) continue;
            float y = YOf(Map.TickToSec(ts.Tick));
            Text(new Rect(mx, y, 110, 18), $"{ts.Num}/{ts.Den}", _lblSmall, new Color(0.6f, 0.9f, 1f));
        }
        foreach (var sec in chart.Sections)
        {
            if (sec.Tick < tickBot || sec.Tick > tickTop) continue;
            float y = YOf(Map.TickToSec(sec.Tick));
            Fill(new Rect(_hx, y - 1, _hw + 120, 2), new Color(0.4f, 1f, 0.5f, 0.6f));
            Text(new Rect(mx + 110, y - 18, RightW - 120, 18), sec.Name, _lblSmall, new Color(0.5f, 1f, 0.6f));
        }

        // notes
        var notes = track.Notes;
        var styles = _s.IsDrums ? null : _s.Styles();
        long maxLen = 0;
        if (!_s.IsDrums) foreach (var n in notes) if (n.Len > maxLen) maxLen = n.Len;
        int i0 = track.LowerBound((long)Math.Floor(tickBot) - maxLen - 1);
        int iEnd = track.LowerBound((long)Math.Ceiling(tickTop) + 1);
        var cols = !_s.IsDrums ? GuitarCol : _s.MaxLane >= 5 ? Drum5Col : Drum4Col;

        if (!_s.IsDrums)
            for (int i = i0; i < iEnd; i++)
            {
                var n = notes[i];
                if (n.Len <= 0) continue;
                float ya = YOf(Map.TickToSec(n.Tick)), yb = YOf(Map.TickToSec(n.Tick + n.Len));
                var c = cols[n.Lane]; c.a = 0.75f;
                if (n.Lane == 0) Fill(ClipY(new Rect(_hx + 6, yb, _hw - 12, ya - yb)), new Color(c.r, c.g, c.b, 0.25f));
                else Fill(ClipY(new Rect(_hx + n.Lane * LaneW + LaneW / 2 - 5, yb, 10, ya - yb)), c);
            }

        // kicks / opens first so pads/frets draw on top
        for (int pass = 0; pass < 2; pass++)
            for (int i = i0; i < iEnd; i++)
            {
                var n = notes[i];
                if (n.Tick < tickBot - 1 || (n.Lane == 0) != (pass == 0)) continue;
                float y = YOf(Map.TickToSec(n.Tick));
                bool sel = _s.Selection.Contains((n.Tick, n.Lane));
                bool sp = track.PhraseAt(n.Tick) >= 0;
                DrawGem(n, y, cols, styles == null ? NoteStyle.Strum : styles[i], sel, sp, 1f);
            }

        DrawMergeGhost(tickBot, tickTop, cols);

        // ghost note under the mouse
        var mp = e.mousePosition;
        if (_drag == Drag.None && InHighway(mp) && !ModalOpen && !_help)
        {
            int lane = ColumnAt(mp.x);
            if (lane <= _s.MaxLane)
            {
                long gt = MouseTick(mp.y);
                var ghost = new Note(gt, lane, 0, _s.IsDrums && _s.NewDrumCymbal && lane >= 2 && lane <= 4 ? NoteFlags.Cymbal : NoteFlags.None);
                DrawGem(ghost, YOf(Map.TickToSec(gt)), cols, NoteStyle.Strum, false, false, 0.35f);
            }
        }

        // strike line / cursor
        Fill(new Rect(_hx - 14, _strikeY - 1.5f, _hw + 28, 3), new Color(1f, 0.85f, 0.2f, 0.9f));
        var cur = CursorTick;
        float cy = YOf(Map.TickToSec(cur));
        if (!_playing && Math.Abs(cy - _strikeY) > 1) Fill(new Rect(_hx, cy - 1, _hw, 2), new Color(1f, 0.85f, 0.2f, 0.4f));

        // lane labels at the bottom
        var names = LaneNames();
        for (int l = 0; l < _lanes; l++)
            Text(new Rect(_hx + l * LaneW, _hy1 - 20, LaneW, 18), names[l], _lblCenter, cols[l]);

        if (_drag == Drag.Box)
        {
            var r = Rect.MinMaxRect(Math.Min(_dragStart.x, _dragNow.x), Math.Min(_dragStart.y, _dragNow.y), Math.Max(_dragStart.x, _dragNow.x), Math.Max(_dragStart.y, _dragNow.y));
            Fill(r, new Color(0.3f, 0.8f, 1f, 0.12f));
            Outline(r, new Color(0.3f, 0.8f, 1f, 0.8f), 1);
        }

        // header line above the highway
        Text(new Rect(_hx - 76, _hy0 + 2, _hw + 152, 20),
            $"{InstInfo.Names[(int)_s.Inst]} {InstInfo.DiffNames[_s.Diff]}  -  {notes.Count} notes  -  {FormatTime(_viewSec)}  {Where(cur)}",
            _lblCenter, new Color(0.9f, 0.9f, 0.95f));
    }

    Rect ClipY(Rect r)
    {
        float y0 = Math.Max(r.y, _hy0), y1 = Math.Min(r.yMax, _hy1);
        return y1 <= y0 ? new Rect(0, 0, 0, 0) : new Rect(r.x, y0, r.width, y1 - y0);
    }

    void DrawGem(Note n, float y, Color[] cols, NoteStyle style, bool selected, bool starPower, float alpha)
    {
        if (y < _hy0 - NoteH || y > _hy1 + NoteH) return;
        var c = cols[Math.Clamp(n.Lane, 0, cols.Length - 1)];
        if (n.Lane == 0 && n.Has(NoteFlags.DoubleKick)) c = new Color(1f, 0.35f, 0.75f);
        c.a = alpha;
        Rect r;
        if (n.Lane == 0) r = new Rect(_hx + 3, y - 5, _hw - 6, 10);
        else
        {
            bool cym = _s.IsDrums && n.Has(NoteFlags.Cymbal);
            float w = cym ? LaneW - 18 : LaneW - 10;
            r = new Rect(_hx + n.Lane * LaneW + (LaneW - w) / 2, y - NoteH / 2, w, NoteH);
        }
        if (r.y < _hy0 || r.yMax > _hy1) return;

        if (selected) Fill(new Rect(r.x - 3, r.y - 3, r.width + 6, r.height + 6), new Color(0.3f, 0.95f, 1f, alpha));
        if (_s.IsDrums)
        {
            if (n.Lane != 0 && n.Has(NoteFlags.Cymbal))
            {
                Fill(r, new Color(1, 1, 1, alpha));
                Fill(Inset(r, 3), c);
            }
            else Fill(r, c);
        }
        else
        {
            switch (style)
            {
                case NoteStyle.Hopo:
                    Fill(r, new Color(1, 1, 1, alpha));
                    Fill(Inset(r, 3), c);
                    break;
                case NoteStyle.Tap:
                    Fill(r, c);
                    Fill(Inset(r, 4), new Color(0.05f, 0.05f, 0.05f, alpha));
                    break;
                default: Fill(r, c); break;
            }
        }
        if (starPower && alpha >= 1) Fill(new Rect(r.center.x - 3, r.center.y - 3, 6, 6), new Color(0.85f, 0.97f, 1f));
    }

    static Rect Inset(Rect r, float d) => new(r.x + d, r.y + d, Math.Max(0, r.width - 2 * d), Math.Max(0, r.height - 2 * d));

    void DrawSeekBar()
    {
        double len = SongLengthSec;
        Fill(_seekR, new Color(1, 1, 1, 0.1f));
        foreach (var sec in _s.Chart.Sections)
        {
            float x = _seekR.x + (float)(Map.TickToSec(sec.Tick) / len) * _seekR.width;
            Fill(new Rect(x, _seekR.y, 1, _seekR.height), new Color(0.4f, 1f, 0.5f, 0.6f));
        }
        float px = _seekR.x + (float)(_viewSec / len) * _seekR.width;
        Fill(new Rect(_seekR.x, _seekR.y, px - _seekR.x, _seekR.height), new Color(0.3f, 0.8f, 1f, 0.35f));
        Fill(new Rect(px - 1, _seekR.y - 3, 3, _seekR.height + 6), new Color(1f, 0.85f, 0.2f));
        Text(new Rect(_seekR.x, _seekR.yMax, 300, 20), $"{FormatTime(_viewSec)} / {FormatTime(len)}", _lblSmall, new Color(0.8f, 0.8f, 0.85f));
    }

    // ------------------------------------------------------------------ top bar

    void DrawTopBar(bool input)
    {
        Fill(new Rect(0, 0, W, TopH), new Color(0.1f, 0.1f, 0.13f, 1f));
        float x = 10;
        for (int i = 0; i < InstInfo.Count; i++)
        {
            int count = _s.NoteCount((Inst)i, _s.Diff);
            string label = InstInfo.Names[i] + (count > 0 ? $" ({count})" : "");
            if (Button(new Rect(x, 6, 118, 28), label, (int)_s.Inst == i && !_s.VocalMode) && input) _s.SwitchTrack((Inst)i, _s.Diff);
            x += 122;
        }
        int vc = _s.Vox.Notes.Count;
        if (Button(new Rect(x, 6, 118, 28), "Vocals" + (vc > 0 ? $" ({vc})" : ""), _s.VocalMode) && input) { _s.SwitchToVocals(); _merge = null; }
        x += 122;
        x += 10;
        for (int d = 3; d >= 0 && !_s.VocalMode; d--)
        {
            int count = _s.NoteCount(_s.Inst, d);
            if (Button(new Rect(x, 6, 92, 28), InstInfo.DiffNames[d] + (count > 0 ? "" : " -"), _s.Diff == d) && input) _s.SwitchTrack(_s.Inst, d);
            x += 96;
        }
        float rx = W - 10;
        rx -= 80; if (Button(new Rect(rx, 6, 76, 28), "Close") && input) Close();
        rx -= 84; if (Button(new Rect(rx, 6, 80, 28), "Help") && input) _help = true;
        rx -= 104; if (Button(new Rect(rx, 6, 100, 28), "Songs...") && input) { _mode = Mode.Browser; _focusSearch = true; }
        rx -= 104; if (Button(new Rect(rx, 6, 100, 28), "Merge...", _merge != null) && input) { if (_merge == null) { _s.VocalMode = false; OpenMerge(); } else _merge = null; }
        bool midSong = _s.Chart.Origin != null;
        if (midSong) { rx -= 114; if (Button(new Rect(rx, 6, 110, 28), "Save .chart") && input) SaveAsChart(); }
        else if (!_s.Vox.IsEmpty && !_s.Song.HasMid) { rx -= 114; if (Button(new Rect(rx, 6, 110, 28), "Save .mid") && input) DoSaveMid(); }
        rx -= 144; if (Button(new Rect(rx, 6, 140, 28), (midSong ? "Save .mid" : "Save") + (_s.Dirty ? " *" : ""), _s.Dirty) && input) Save();
    }

    // ------------------------------------------------------------------ side panel

    void DrawPanel(bool input)
    {
        var chart = _s.Chart;
        float x = 12, w = PanelW - 24, y = TopH + 10;
        Fill(new Rect(0, TopH, PanelW, H - TopH), new Color(0.07f, 0.07f, 0.09f, 0.97f));

        DrawPanelHead(ref y, input);

        // tempo
        long cur = CursorTick;
        Header(ref y, "TEMPO / TIME SIGNATURE (at cursor)");
        var tempoHere = chart.Tempos.LastOrDefault(t => t.Tick <= cur);
        var tsHere = chart.TimeSigAt(cur);
        Text(new Rect(x, y, w, 20), $"{Where(cur)} (tick {cur}):  {tempoHere.Bpm:0.###} BPM, {tsHere.Num}/{tsHere.Den}", _lblSmall, new Color(0.85f, 0.85f, 0.9f)); y += 22;
        Text(new Rect(x, y, 40, 26), "BPM", _lblSmall);
        var nb = Field(new Rect(x + 40, y, 80, 26), _bpmText, "cs_bpm"); if (input) _bpmText = nb;
        if (Button(new Rect(x + 126, y, 110, 26), "Set here (B)") && input) ApplyBpm(cur);
        bool tempoAtCur = chart.Tempos.Any(t => t.Tick == cur && t.Tick != 0);
        if (Button(new Rect(x + 240, y, 82, 26), "Remove", false, tempoAtCur) && input) { _s.RemoveTempo(cur); SetStatus("tempo change removed"); }
        y += 30;
        Text(new Rect(x, y, 40, 26), "TS", _lblSmall);
        var nn = Field(new Rect(x + 40, y, 36, 26), _tsNum, "cs_tsnum"); if (input) _tsNum = nn;
        Text(new Rect(x + 78, y, 10, 26), "/", _lblSmall);
        var nd = Field(new Rect(x + 88, y, 36, 26), _tsDen, "cs_tsden"); if (input) _tsDen = nd;
        if (Button(new Rect(x + 126, y, 110, 26), "Set here") && input) ApplyTimeSig(cur);
        bool tsAtCur = chart.TimeSigs.Any(t => t.Tick == cur && t.Tick != 0);
        if (Button(new Rect(x + 240, y, 82, 26), "Remove", false, tsAtCur) && input) { _s.RemoveTimeSig(cur); SetStatus("time signature removed"); }
        y += 30;
        if (Button(new Rect(x, y, 96, 26), "Tap (Q)") && input) TapTempo();
        double tb = TappedBpm();
        Text(new Rect(x + 102, y, 140, 26), tb > 0 ? $"{tb:0.0} BPM ({_taps.Count})" : "-", _lblSmall);
        if (Button(new Rect(x + 240, y, 82, 26), "Use", false, tb > 0) && input) _bpmText = tb.ToString("0.##", CultureInfo.InvariantCulture);
        y += 32;

        // sections
        Header(ref y, "SECTIONS");
        var ns = Field(new Rect(x, y, 150, 26), _sectionName, "cs_section"); if (input) _sectionName = ns;
        if (Button(new Rect(x + 156, y, 80, 26), "Add (M)") && input) AddSection(cur);
        long half = Math.Max(1, SnapStep / 2);
        bool secHere = chart.Sections.Any(s => s.Tick >= cur - half && s.Tick <= cur + half);
        if (Button(new Rect(x + 240, y, 82, 26), "Remove", false, secHere) && input) { _s.RemoveSection(cur - half, cur + half); SetStatus("section removed"); }
        y += 30;
        if (Button(new Rect(x, y, 158, 26), "< Prev section") && input)
        {
            var prev = chart.Sections.LastOrDefault(s => s.Tick < cur);
            SeekTick(prev.Name != null ? prev.Tick : 0);
        }
        if (Button(new Rect(x + 164, y, 158, 26), "Next section >") && input)
        {
            var next = chart.Sections.FirstOrDefault(s => s.Tick > cur);
            if (next.Name != null) SeekTick(next.Tick);
        }
        y += 32;

        // notes
        Header(ref y, "NOTES");
        if (!_s.IsDrums)
        {
            if (Button(new Rect(x, y, 104, 26), "Forced (F)") && input) SetStatus(_s.ToggleChordFlag(NoteFlags.Forced, cur));
            if (Button(new Rect(x + 108, y, 104, 26), "Tap (T)") && input) SetStatus(_s.ToggleChordFlag(NoteFlags.Tap, cur));
        }
        else
        {
            if (Button(new Rect(x, y, 104, 26), "Cymbal (C)") && input) SetStatus(_s.ToggleDrumFlag(NoteFlags.Cymbal, cur));
            if (Button(new Rect(x + 108, y, 104, 26), "2x kick (X)") && input) SetStatus(_s.ToggleDrumFlag(NoteFlags.DoubleKick, cur));
        }
        if (Button(new Rect(x + 216, y, 106, 26), "Star pwr (P)") && input) SetStatus(_s.ToggleStarPower(cur));
        y += 30;
        if (_s.IsDrums)
        {
            if (Button(new Rect(x, y, w, 26), _s.NewDrumCymbal ? "New yellow/blue/green notes: CYMBAL" : "New yellow/blue/green notes: tom", _s.NewDrumCymbal) && input)
                _s.NewDrumCymbal = !_s.NewDrumCymbal;
            y += 30;
        }
        if (Button(new Rect(x, y, 104, 26), "Delete", false, _s.Selection.Count > 0) && input) SetStatus($"deleted {_s.DeleteSelection()} note(s)");
        if (Button(new Rect(x + 108, y, 104, 26), "Select all") && input) _s.SelectAll();
        if (Button(new Rect(x + 216, y, 106, 26), "Paste (^V)") && input) SetStatus($"pasted {_s.Paste(cur)} note(s)");
        y += 30;
        if (Button(new Rect(x, y, 158, 26), "Undo" + (_s.UndoLabel != null ? $" {_s.UndoLabel}" : ""), false, _s.CanUndo) && input) SetStatus("undo " + _s.Undo());
        if (Button(new Rect(x + 164, y, 158, 26), "Redo" + (_s.RedoLabel != null ? $" {_s.RedoLabel}" : ""), false, _s.CanRedo) && input) SetStatus("redo " + _s.Redo());
        y += 30;
        Text(new Rect(x, y, w, 20), $"{_s.Selection.Count} selected   (F1: all shortcuts)", _lblSmall, new Color(0.75f, 0.75f, 0.8f)); y += 24;

        // warnings
        var warn = Warnings();
        foreach (var wline in warn)
        {
            if (y > H - 60) break;
            Text(new Rect(x, y, w, 34), wline, _lblSmall, new Color(1f, 0.75f, 0.4f)); y += 34;
        }
    }

    void DrawPanelHead(ref float y, bool input)
    {
        var chart = _s.Chart;
        float x = 12, w = PanelW - 24;
        Text(new Rect(x, y, w, 24), _s.Song.Name, _lblBold); y += 22;
        Text(new Rect(x, y, w, 20), _s.Song.Artist, _lblSmall, new Color(0.8f, 0.8f, 0.85f)); y += 20;
        string src = _s.SourcePath == null ? "new chart" : Path.GetFileName(_s.SourcePath) + (_s.SourcePath.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ? " (saved as notes.chart)" : "");
        Text(new Rect(x, y, w, 20), $"{src}   res {chart.Resolution}", _lblSmall, new Color(0.7f, 0.7f, 0.75f)); y += 26;

        // playback
        Header(ref y, "PLAYBACK");
        if (Button(new Rect(x, y, 96, 28), _playing ? "Pause" : "Play") && input) TogglePlay();
        if (Button(new Rect(x + 100, y, 40, 28), "|<") && input) SeekTo(0);
        Text(new Rect(x + 148, y, w - 148, 28), FormatTime(_viewSec), _lbl); y += 32;
        Text(new Rect(x, y, 60, 26), "Speed", _lblSmall);
        if (Button(new Rect(x + 56, y, 30, 26), "-") && input) SetSpeed(_speed - 0.05f);
        Text(new Rect(x + 88, y, 50, 26), $"{_speed * 100:0}%", _lblCenter);
        if (Button(new Rect(x + 138, y, 30, 26), "+") && input) SetSpeed(_speed + 0.05f);
        if (_audio != null)
        {
            Text(new Rect(x + 180, y, 40, 26), "Vol", _lblSmall);
            if (Button(new Rect(x + 210, y, 30, 26), "-") && input) _audio.SetVolume(_audio.Volume - 0.1f);
            Text(new Rect(x + 242, y, 44, 26), $"{_audio.Volume * 100:0}%", _lblCenter);
            if (Button(new Rect(x + 288, y, 30, 26), "+") && input) _audio.SetVolume(_audio.Volume + 0.1f);
        }
        y += 30;
        if (_audio != null && _audio.Stems.Count > 0)
        {
            float bw = (w - 8) / 3;
            for (int i = 0; i < _audio.Stems.Count; i++)
            {
                var st = _audio.Stems[i];
                var r = new Rect(x + (i % 3) * (bw + 4), y + (i / 3) * 28, bw, 26);
                if (Button(r, st.Muted ? st.Name + " (off)" : st.Name, !st.Muted) && input) _audio.SetMuted(st, !st.Muted);
            }
            y += ((_audio.Stems.Count + 2) / 3) * 28 + 4;
            if (HasVocalStem)
            {
                if (Button(new Rect(x, y, w, 26), _soloVox ? "Solo vocals: ON (V in vocals view)" : "Solo vocals (mute the other stems)", _soloVox) && input) ToggleSoloVocals();
                y += 30;
            }
        }
        else { Text(new Rect(x, y, w, 22), "no audio (silent playback)", _lblSmall, new Color(1f, 0.6f, 0.5f)); y += 24; }

        // grid
        Header(ref y, "GRID");
        Text(new Rect(x, y, 40, 26), "Snap", _lblSmall);
        if (Button(new Rect(x + 40, y, 30, 26), "<") && input) _snapIdx = Math.Max(0, _snapIdx - 1);
        Text(new Rect(x + 72, y, 110, 26), SnapLabel, _lblCenter);
        if (Button(new Rect(x + 184, y, 30, 26), ">") && input) _snapIdx = Math.Min(SnapDivs.Length - 1, _snapIdx + 1);
        Text(new Rect(x + 222, y, 40, 26), "Zoom", _lblSmall);
        if (Button(new Rect(x + 258, y, 30, 26), "-") && input) Zoom(1 / 1.2f);
        if (Button(new Rect(x + 292, y, 30, 26), "+") && input) Zoom(1.2f);
        y += 30;

    }

    void Header(ref float y, string title)
    {
        Fill(new Rect(12, y + 2, PanelW - 24, 1), new Color(1, 1, 1, 0.15f));
        Text(new Rect(12, y + 3, PanelW - 24, 18), title, _lblSmall, new Color(0.5f, 0.85f, 1f));
        y += 22;
    }

    void ApplyTimeSig(long tick)
    {
        if (!int.TryParse(_tsNum.Trim(), out int num) || num < 1 || num > 64) { SetStatus("time signature numerator must be 1..64", true); return; }
        if (!int.TryParse(_tsDen.Trim(), out int den) || !new[] { 1, 2, 4, 8, 16, 32 }.Contains(den)) { SetStatus("denominator must be 1, 2, 4, 8, 16 or 32", true); return; }
        _s.SetTimeSig(tick, num, den);
        SetStatus($"time signature {num}/{den} at tick {tick}" + (_s.Chart.MeasureBeat(tick).Beat != 1 ? " (not on a measure start!)" : ""));
    }

    List<string> Warnings()
    {
        var l = new List<string>();
        if (_s.Chart.Origin != null) l.Add("MIDI song: Save writes notes.mid (vocals, venue and other tracks are kept).");
        else if (_s.Song.HasMid) l.Add("notes.mid exists: the game plays it instead of notes.chart (Save offers to back it up).");
        string iniKey = _s.Inst switch { Inst.Guitar => "diff_guitar", Inst.Bass => "diff_bass", Inst.Rhythm => "diff_rhythm", Inst.Keys => "diff_keys", _ => "diff_drums" };
        if (_s.Ini.TryGetValue(iniKey, out var v) && v.Trim() == "-1" && _s.Track.Notes.Count > 0)
            l.Add($"song.ini has {iniKey} = -1, which hides this part in the game. Edit song.ini to change it.");
        if (_s.Inst == Inst.Rhythm || _s.Inst == Inst.Keys)
            l.Add($"Note: the Backstage Pass loader currently plays {( _s.Inst == Inst.Rhythm ? "rhythm only when there is no bass part" : "no keys parts")}.");
        foreach (var w in _s.Chart.ImportWarnings.Take(2)) l.Add(w);
        if (_s.Chart.ImportWarnings.Count > 2) l.Add($"(+{_s.Chart.ImportWarnings.Count - 2} more MIDI tracks not carried over; see log)");
        return l;
    }

    // ------------------------------------------------------------------ saving

    void Save()
    {
        if (_s == null) return;
        if (_s.Chart.Origin != null) { DoSaveMid(); return; }
        _s.Song.Refresh();
        if (_s.Vox.PitchedCount > 0 && !_s.Song.HasMid)
        {
            ShowModal("notes.chart can store lyrics and phrases, but not vocal pitches.\n\nSave notes.mid instead? (Clone Hero and Backstage Pass play notes.mid in preference to notes.chart; later saves keep writing notes.mid.)",
                ("Save notes.mid", DoSaveMid), ("Save notes.chart (lyrics only)", SaveAsChart), ("Cancel", null));
            return;
        }
        SaveAsChart();
    }

    void DoSaveMid()
    {
        try
        {
            var msg = ChartFiles.SaveMid(_s.Song, _s.Chart, out var warnings);
            _s.Dirty = false;
            _s.SourcePath = SongFolder.FindFile(_s.Song.Folder, "notes.mid");
            SetStatus(msg);
            foreach (var w in warnings) Plugin.L.LogWarning("save notes.mid: " + w);
            if (warnings.Count > 0) ShowModal("Saved notes.mid, with notes:\n- " + string.Join("\n- ", warnings.Take(5)), ("OK", null));
        }
        catch (Exception ex)
        {
            Plugin.L.LogError("save mid: " + ex);
            ShowModal("Saving notes.mid failed:\n" + ex.Message + "\n\nYou can use 'Save .chart' instead.", ("OK", null));
        }
    }

    void SaveAsChart()
    {
        if (_s == null) return;
        _s.Song.Refresh();
        if (_s.Song.HasMid)
        {
            ShowModal("This song has a notes.mid. Clone Hero and Backstage Pass play notes.mid instead of notes.chart.\n\n" +
                      "Rename notes.mid to a timestamped backup (notes.mid.bak-...) so your notes.chart is used?\n" +
                      (_s.Chart.ImportWarnings.Count > 0 ? "Parts of the MIDI not shown in the editor (vocals, keys, ...) are not in notes.chart; the backup keeps them." : ""),
                ("Save + back up notes.mid", () => DoSave(true)), ("Save notes.chart only", () => DoSave(false)), ("Cancel", null));
            return;
        }
        DoSave(false);
    }

    void DoSave(bool disableMid)
    {
        try
        {
            var msg = ChartFiles.Save(_s.Song, _s.Chart, disableMid);
            _s.Dirty = false;
            _s.SourcePath = SongFolder.FindFile(_s.Song.Folder, "notes.chart");
            SetStatus(msg + "  (restart the game for the loader to pick up new songs)");
        }
        catch (Exception ex)
        {
            Plugin.L.LogError("save: " + ex);
            ShowModal("Saving failed:\n" + ex.Message, ("OK", null));
        }
    }
}
