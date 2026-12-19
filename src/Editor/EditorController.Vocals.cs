using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackstagePass.ChartEditor.Audio;
using BackstagePass.ChartEditor.Model;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

/// <summary>Vocals view: a piano roll (time left to right, pitch bottom to top) with lyrics, phrases and percussion.</summary>
internal sealed partial class EditorController
{
    bool VMode => _s != null && _s.VocalMode;

    const float VRulerW = 54;
    float _vx0, _vx1, _vStrikeX, _vMarkY, _vPhraseY, _vRy0, _vRy1, _vRowH, _vNoPitchY, _vLyricY, _vPercY, _vBottom;
    int _vLo = 36, _vHi = 84, _vRangeVersion = -1; bool _vFit = true; EditSession _vRangeSession; bool _vRangeFit;

    // lyric field of the selected note
    string _lyricText = ""; long _lyricTick = -1; bool _lyricFocus, _lyricDirty, _focusLyric;

    // lyric entry / tap mode
    string _entryText = "", _gapText = "1.0";
    bool _tapMode, _tapHeld, _tapSnap = true, _tapGuidePitch = true;
    List<(string Syl, bool LineStart)> _tapQueue = new();
    int _tapNext; double _tapDownSec; long _tapLineStart = -1, _tapLineEnd = -1;
    readonly Stack<(long Start, long End)> _tapHistory = new();

    // pitch guide (detected pitch of the vocal stem, one value per 10 ms)
    float[] _guide; string _guideStatus; volatile bool _guideBusy;
    volatile object _guideResult; // (EditSession, float[], string) or an error string

    // solo vocals
    bool _soloVox; readonly Dictionary<AudioPlayer.Stem, bool> _soloPrev = new();

    // dragging
    VocalTrack _vDragOrig; List<long> _vDragSel; long _vDragTick0; int _vDragPitch0; bool _vDragNew;

    static readonly Color VNoteCol = new(0.35f, 0.85f, 0.45f), VTalkCol = new(0.95f, 0.6f, 0.25f), VSpCol = new(0.6f, 0.9f, 1f), VNoPitchCol = new(0.65f, 0.65f, 0.7f);

    void ResetVocalUi()
    {
        _guide = null; _guideStatus = null; _guideResult = null;
        _tapMode = false; _tapHeld = false; _tapQueue.Clear(); _tapHistory.Clear();
        _soloVox = false; _soloPrev.Clear();
        _lyricTick = -1; _lyricText = ""; _lyricDirty = false; _lyricFocus = false;
    }

    // ------------------------------------------------------------------ layout / coordinates

    void VLayout()
    {
        _vx0 = PanelW + 10 + VRulerW; _vx1 = W - 16;
        _vStrikeX = _vx0 + (_vx1 - _vx0) * 0.25f;
        _vMarkY = TopH + 30; _vPhraseY = _vMarkY + 20; _vRy0 = _vPhraseY + 20;
        _vBottom = _hy1;
        _vPercY = _vBottom - 22; _vLyricY = _vPercY - 46; _vNoPitchY = _vLyricY - 22; _vRy1 = _vNoPitchY - 4;
        UpdateRange();
        _vRowH = (_vRy1 - _vRy0) / (_vHi - _vLo + 1);
    }

    void UpdateRange()
    {
        if (_vRangeVersion == _s.Version && _vRangeSession == _s && _vRangeFit == _vFit) return;
        _vRangeVersion = _s.Version; _vRangeSession = _s; _vRangeFit = _vFit;
        int lo = VocalNote.MinPitch, hi = VocalNote.MaxPitch;
        if (_vFit)
        {
            int mn = int.MaxValue, mx = int.MinValue;
            foreach (var n in _s.Vox.Notes) if (n.Pitched) { mn = Math.Min(mn, n.Pitch); mx = Math.Max(mx, n.Pitch); }
            if (mn == int.MaxValue) { mn = 52; mx = 72; }
            lo = mn - 2; hi = mx + 2;
            while (hi - lo < 18) { lo--; hi++; }
            if (lo < VocalNote.MinPitch) { hi += VocalNote.MinPitch - lo; lo = VocalNote.MinPitch; }
            if (hi > VocalNote.MaxPitch) { lo -= hi - VocalNote.MaxPitch; hi = VocalNote.MaxPitch; }
            lo = Math.Max(VocalNote.MinPitch, lo);
        }
        _vLo = lo; _vHi = hi;
    }

    float XOf(double sec) => (float)(_vStrikeX + (sec - _viewSec) * _pps);
    double SecAtX(float x) => _viewSec + (x - _vStrikeX) / _pps;
    float XOfTick(long t) => XOf(Map.TickToSec(t));
    long MouseTickX(float x) => _s.Chart.Snap(Map.SecToTick(SecAtX(x)), SnapStep);
    float RowY(int p) => _vRy0 + (_vHi - p) * _vRowH;
    int PitchAtY(float y) => Math.Clamp(_vHi - (int)Math.Floor((y - _vRy0) / _vRowH), _vLo, _vHi);

    Rect VNoteRect(VocalNote n)
    {
        float a = XOfTick(n.Tick), b = n.Len > 0 ? XOfTick(n.End) : a + 4;
        if (b - a < 4) b = a + 4;
        if (!n.Pitched) return new Rect(a, _vNoPitchY + 3, b - a, 14);
        int p = Math.Clamp(n.Pitch, _vLo, _vHi);
        return new Rect(a, RowY(p) + 1, b - a, Math.Max(3, _vRowH - 2));
    }

    Rect ClipX(Rect r)
    {
        float x0 = Math.Max(r.x, _vx0), x1 = Math.Min(r.xMax, _vx1);
        return x1 <= x0 ? new Rect(0, 0, 0, 0) : new Rect(x0, r.y, x1 - x0, r.height);
    }

    int VisibleStart(double tickL) => _s.Vox.LowerBound(Math.Max(0, (long)tickL - 16 * _s.Chart.Resolution));

    // ------------------------------------------------------------------ drawing

    void DrawVocals(Event e)
    {
        var chart = _s.Chart; var v = _s.Vox;
        Fill(new Rect(PanelW + 10, TopH + 8, W - PanelW - 26, _vBottom - TopH - 8), new Color(0.08f, 0.08f, 0.1f, 0.95f));
        double secL = SecAtX(_vx0), secR = SecAtX(_vx1);
        double tickL = Math.Max(0, Map.SecToTick(Math.Max(0, secL))), tickR = Map.SecToTick(Math.Max(0, secR));

        // pitch rows and the note-name ruler
        for (int p = _vLo; p <= _vHi; p++)
        {
            float y = RowY(p);
            int pc = p % 12;
            bool black = pc == 1 || pc == 3 || pc == 6 || pc == 8 || pc == 10;
            if (black) Fill(new Rect(_vx0, y, _vx1 - _vx0, _vRowH), new Color(0, 0, 0, 0.28f));
            if (pc == 0) Fill(new Rect(_vx0, y + _vRowH - 1, _vx1 - _vx0, 1), new Color(1, 1, 1, 0.16f));
            if (_vRowH >= 13 || pc == 0 || pc == 7)
                Text(new Rect(PanelW + 10, y, VRulerW - 6, Math.Max(12, _vRowH)), Lyric.PitchName(p), _lblRight, pc == 0 ? new Color(0.95f, 0.95f, 1f) : new Color(0.6f, 0.6f, 0.65f));
        }
        Fill(new Rect(_vx0, _vNoPitchY, _vx1 - _vx0, 20), new Color(1, 1, 1, 0.04f));
        Text(new Rect(PanelW + 10, _vNoPitchY, VRulerW - 6, 20), "no pitch", _lblRight, new Color(0.6f, 0.6f, 0.65f));
        Fill(new Rect(_vx0, _vLyricY, _vx1 - _vx0, 44), new Color(1, 1, 1, 0.03f));
        Text(new Rect(PanelW + 10, _vLyricY, VRulerW - 6, 44), "lyrics", _lblRight, new Color(0.6f, 0.6f, 0.65f));
        Text(new Rect(PanelW + 10, _vPercY, VRulerW - 6, 20), "perc", _lblRight, new Color(0.6f, 0.6f, 0.65f));

        // phrases: shaded bands over the roll, bars in the phrase strip
        for (int k = 0; k < v.Phrases.Count; k++)
        {
            var ph = v.Phrases[k];
            if (ph.End < tickL || ph.Tick > tickR) continue;
            bool sp = v.StarPower.Any(s => s.Tick < Math.Max(ph.End, ph.Tick + 1) && s.End > ph.Tick);
            var r = ClipX(new Rect(XOfTick(ph.Tick), _vRy0, Math.Max(2, XOfTick(ph.End) - XOfTick(ph.Tick)), _vRy1 - _vRy0));
            Fill(r, sp ? new Color(0.55f, 0.85f, 1f, 0.08f) : new Color(1, 1, 1, k % 2 == 0 ? 0.035f : 0.065f));
            var bar = new Rect(r.x, _vPhraseY + 2, r.width, 16);
            Fill(bar, sp ? new Color(0.4f, 0.8f, 1f, 0.75f) : new Color(0.55f, 0.45f, 0.85f, 0.7f));
            if (bar.width > 40) Text(new Rect(bar.x + 4, bar.y - 1, bar.width - 6, 18), Lyric.Line(v.In(ph.Tick, Math.Max(ph.End, ph.Tick + 1))), _lblSmall, Color.white);
        }
        foreach (var s in v.StarPower)
        {
            if (VocalTrack.SpanAt(v.Phrases, s.Tick) >= 0 || s.End < tickL || s.Tick > tickR) continue;
            Fill(ClipX(new Rect(XOfTick(s.Tick), _vPhraseY + 14, Math.Max(2, XOfTick(s.End) - XOfTick(s.Tick)), 4)), new Color(0.4f, 0.8f, 1f, 0.9f));
        }

        // grid
        long step = SnapStep;
        float gy0 = _vMarkY, gy1 = _vPercY + 20;
        for (int i = 0; i < chart.TimeSigs.Count; i++)
        {
            var ts = chart.TimeSigs[i];
            long end = i + 1 < chart.TimeSigs.Count ? chart.TimeSigs[i + 1].Tick : long.MaxValue;
            if (end < tickL || ts.Tick > tickR) continue;
            long beat = chart.BeatTicks(ts), measure = chart.MeasureTicks(ts);
            long from = Math.Max(ts.Tick, ts.Tick + (long)Math.Floor((tickL - ts.Tick) / step) * step);
            float gridPx = (float)(step * (Map.TickToSec(ts.Tick + beat) - Map.TickToSec(ts.Tick)) / beat * _pps);
            for (long t = from; t <= tickR && t < end; t += step)
            {
                float x = XOfTick(t);
                if (x < _vx0 || x > _vx1) continue;
                long rel = t - ts.Tick;
                if (rel % measure == 0)
                {
                    Fill(new Rect(x - 1, gy0, 2, gy1 - gy0), new Color(1, 1, 1, 0.4f));
                    Text(new Rect(x + 3, _vMarkY, 40, 18), chart.MeasureBeat(t).Measure.ToString(), _lblSmall, new Color(0.8f, 0.8f, 0.85f));
                }
                else if (rel % beat == 0) Fill(new Rect(x, _vRy0, 1, gy1 - _vRy0), new Color(1, 1, 1, 0.16f));
                else if (gridPx >= 6) Fill(new Rect(x, _vRy0, 1, _vRy1 - _vRy0), new Color(1, 1, 1, 0.05f));
            }
        }
        foreach (var tp in chart.Tempos)
        {
            float x = XOfTick(tp.Tick); if (x < _vx0 || x > _vx1) continue;
            Text(new Rect(x + 30, _vMarkY, 100, 18), $"{tp.Bpm:0.##} BPM", _lblSmall, new Color(1f, 0.7f, 0.4f));
        }
        foreach (var sec in chart.Sections)
        {
            float x = XOfTick(sec.Tick); if (x < _vx0 || x > _vx1) continue;
            Fill(new Rect(x, _vMarkY, 2, _vRy0 - _vMarkY), new Color(0.4f, 1f, 0.5f, 0.7f));
            Text(new Rect(x + 120, _vMarkY, 220, 18), sec.Name, _lblSmall, new Color(0.5f, 1f, 0.6f));
        }

        // pitch guide
        if (_guide != null)
        {
            int g0 = Math.Max(0, (int)(Math.Max(0, secL) / PitchTrack.Hop)), g1 = Math.Min(_guide.Length, (int)(Math.Max(0, secR) / PitchTrack.Hop) + 1);
            int stride = Math.Max(1, (g1 - g0) / (int)Math.Max(1, (_vx1 - _vx0) / 2));
            var gc = new Color(1f, 0.55f, 0.2f, 0.75f);
            for (int i = g0; i < g1; i += stride)
            {
                float g = _guide[i];
                if (float.IsNaN(g) || g < _vLo - 0.5f || g > _vHi + 0.5f) continue;
                float y = _vRy0 + (_vHi + 0.5f - g) * _vRowH;
                Fill(new Rect(XOf(i * PitchTrack.Hop), y - 1, 2, 2), gc);
            }
        }

        // notes
        int i0 = VisibleStart(tickL);
        VocalNote prev = default; bool havePrev = false;
        if (i0 > 0) { prev = v.Notes[i0 - 1]; havePrev = true; }
        for (int i = i0; i < v.Notes.Count && v.Notes[i].Tick <= tickR; i++)
        {
            var n = v.Notes[i];
            var r = VNoteRect(n);
            bool sel = _s.VocalSel.Contains(n.Tick);
            bool talk = Lyric.IsTalkie(n.Lyric), hidden = Lyric.IsHidden(n.Lyric), slide = Lyric.IsSlide(n.Lyric);
            bool sp = VocalTrack.SpanAt(v.StarPower, n.Tick) >= 0;
            var c = !n.Pitched ? VNoPitchCol : talk ? VTalkCol : sp ? VSpCol : VNoteCol;
            if (hidden) c.a = 0.5f;
            if (slide && havePrev && prev.Pitched && n.Pitched)
            {
                // slide: a line from the end of the previous note to this one
                float xa = XOfTick(prev.End), ya = RowY(Math.Clamp(prev.Pitch, _vLo, _vHi)) + _vRowH / 2, xb = r.x, yb = r.center.y;
                for (int s = 0; s <= 10; s++)
                {
                    float px = xa + (xb - xa) * s / 10f, py = ya + (yb - ya) * s / 10f;
                    if (px >= _vx0 && px <= _vx1) Fill(new Rect(px - 1, py - 1, 3, 3), new Color(c.r, c.g, c.b, 0.8f));
                }
            }
            var cr = ClipX(r);
            if (cr.width > 0)
            {
                if (sel) Fill(ClipX(new Rect(r.x - 2, r.y - 2, r.width + 4, r.height + 4)), new Color(0.3f, 0.95f, 1f));
                Fill(cr, c);
                if (talk && cr.height >= 6) Fill(new Rect(cr.x, cr.center.y - 1, cr.width, 2), new Color(0, 0, 0, 0.6f));
                if (n.Len == 0) Fill(new Rect(cr.x, cr.y - 3, 2, cr.height + 6), c);
            }
            prev = n; havePrev = true;
        }

        // lyrics strip: two rows so close syllables do not overlap
        float last0 = float.MinValue, last1 = float.MinValue;
        for (int i = i0; i < v.Notes.Count && v.Notes[i].Tick <= tickR; i++)
        {
            var n = v.Notes[i];
            if (string.IsNullOrEmpty(n.Lyric)) continue;
            float x = XOfTick(n.Tick);
            if (x < _vx0 - 2) continue;
            float tw = 7.2f * n.Lyric.Length + 8;
            int row = x >= last0 ? 0 : x >= last1 ? 1 : 0;
            if (row == 0) last0 = x + tw; else last1 = x + tw;
            bool sel = _s.VocalSel.Contains(n.Tick);
            var col = sel ? new Color(1f, 0.9f, 0.3f) : Lyric.IsTalkie(n.Lyric) ? VTalkCol : Lyric.IsHidden(n.Lyric) ? new Color(0.6f, 0.6f, 0.6f) : Lyric.IsSlide(n.Lyric) ? new Color(0.6f, 0.75f, 0.6f) : new Color(0.92f, 0.92f, 0.95f);
            Fill(new Rect(x, _vLyricY + row * 22 + 3, 1, 16), new Color(col.r, col.g, col.b, 0.5f));
            Text(new Rect(x + 3, _vLyricY + row * 22, Math.Min(tw, _vx1 - x - 3), 22), n.Lyric, _lblSmall, col);
        }

        // percussion
        foreach (var pn in v.Percussion)
        {
            if (pn.Tick < tickL || pn.Tick > tickR) continue;
            float x = XOfTick(pn.Tick);
            var r = new Rect(x - 5, _vPercY + 4, 10, 12);
            if (pn.Hidden) Outline(r, new Color(1f, 0.85f, 0.3f), 2); else Fill(r, new Color(1f, 0.85f, 0.3f));
        }

        // ghost note and pitch read-out under the mouse
        var mp = e.mousePosition;
        if (_drag == Drag.None && !ModalOpen && !_help && mp.x >= _vx0 && mp.x <= _vx1 && mp.y >= _vRy0 && mp.y < _vRy1)
        {
            long gt = MouseTickX(mp.x); int gp = PitchAtY(mp.y);
            float gx = XOfTick(gt);
            Fill(ClipX(new Rect(gx, RowY(gp) + 1, Math.Max(4, XOfTick(gt + step) - gx), Math.Max(3, _vRowH - 2))), new Color(0.35f, 0.85f, 0.45f, 0.3f));
            Text(new Rect(mp.x + 14, mp.y - 22, 80, 18), Lyric.PitchName(gp), _lblSmall, new Color(0.9f, 0.9f, 0.95f));
        }

        // strike line and cursor
        Fill(new Rect(_vStrikeX - 1.5f, _vMarkY, 3, gy1 - _vMarkY), new Color(1f, 0.85f, 0.2f, 0.9f));
        long cur = CursorTick;
        float cx = XOfTick(cur);
        if (!_playing && Math.Abs(cx - _vStrikeX) > 1 && cx >= _vx0 && cx <= _vx1) Fill(new Rect(cx - 1, _vRy0, 2, gy1 - _vRy0), new Color(1f, 0.85f, 0.2f, 0.4f));

        if (_drag == Drag.VBox)
        {
            var r = Rect.MinMaxRect(Math.Min(_dragStart.x, _dragNow.x), _vRy0, Math.Max(_dragStart.x, _dragNow.x), gy1);
            Fill(r, new Color(0.3f, 0.8f, 1f, 0.12f));
            Outline(r, new Color(0.3f, 0.8f, 1f, 0.8f), 1);
        }

        // header
        int k2 = VocalTrack.SpanAt(v.Phrases, cur);
        string line = k2 >= 0 ? "  -  \"" + Lyric.Line(v.In(v.Phrases[k2].Tick, v.Phrases[k2].End)) + "\"" : "";
        Text(new Rect(_vx0, TopH + 8, _vx1 - _vx0, 20),
            $"Vocals  -  {v.Notes.Count} notes ({v.PitchedCount} pitched), {v.Phrases.Count} phrases  -  {FormatTime(_viewSec)}  {Where(cur)}{line}",
            _lblSmall, new Color(0.9f, 0.9f, 0.95f));

        if (_tapMode)
        {
            var r = new Rect(_vx0 + 10, _vRy0 + 6, 520, 28);
            Fill(r, new Color(0, 0, 0, 0.7f));
            string next = _tapNext < _tapQueue.Count ? _tapQueue[_tapNext].Syl : "(done)";
            Text(new Rect(r.x + 8, r.y, r.width - 16, r.height), _tapHeld ? $"TAP: singing '{next}'..." : $"TAP MODE: hold Y for '{next}'  ({_tapNext + 1}/{_tapQueue.Count})", _lbl, new Color(1f, 0.9f, 0.4f));
        }
    }

    // ------------------------------------------------------------------ hit testing

    int VocalHit(Vector2 p)
    {
        var v = _s.Vox;
        double tickL = Math.Max(0, Map.SecToTick(Math.Max(0, SecAtX(_vx0)))), tickR = Map.SecToTick(Math.Max(0, SecAtX(_vx1)));
        for (int i = VisibleStart(tickL); i < v.Notes.Count && v.Notes[i].Tick <= tickR; i++)
        {
            var r = VNoteRect(v.Notes[i]);
            if (new Rect(r.x - 2, r.y - 2, r.width + 4, r.height + 4).Contains(p)) return i;
        }
        return -1;
    }

    int LyricHit(Vector2 p)
    {
        var v = _s.Vox; int best = -1;
        for (int i = 0; i < v.Notes.Count; i++)
        {
            float x = XOfTick(v.Notes[i].Tick);
            if (x > p.x + 2) break;
            if (!string.IsNullOrEmpty(v.Notes[i].Lyric) && p.x - x < 7.2f * v.Notes[i].Lyric.Length + 10) best = i;
        }
        return best;
    }

    int PercHit(float x)
    {
        var v = _s.Vox;
        for (int i = 0; i < v.Percussion.Count; i++) if (Math.Abs(XOfTick(v.Percussion[i].Tick) - x) <= 7) return i;
        return -1;
    }

    // ------------------------------------------------------------------ mouse

    void HandleVocalMouse(Event e)
    {
        var p = e.mousePosition; var type = e.type;
        bool ctrl = e.control || e.command;
        var v = _s.Vox;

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
            if (p.x < _vx0 || p.x > _vx1 || p.y < _vMarkY || p.y > _vPercY + 22) return;
            GUIUtility.keyboardControl = 0;
            long tick = MouseTickX(p.x);

            if (p.y >= _vPercY)
            {
                int k = PercHit(p.x);
                if (e.button == 1) { if (k >= 0) SetStatus(_s.TogglePercussion(v.Percussion[k].Tick, v.Percussion[k].Hidden)); }
                else if (e.button == 0) SetStatus(_s.TogglePercussion(k >= 0 ? v.Percussion[k].Tick : tick, e.shift));
                e.Use(); return;
            }
            if (p.y >= _vLyricY)
            {
                int k = LyricHit(p);
                if (k >= 0)
                {
                    _s.VocalSel.Clear(); _s.VocalSel.Add(v.Notes[k].Tick);
                    _focusLyric = true;
                }
                e.Use(); return;
            }
            if (p.y < _vRy0)
            {
                // phrase strip: select the phrase's notes
                int k = VocalTrack.SpanAt(v.Phrases, (long)Map.SecToTick(Math.Max(0, SecAtX(p.x))));
                if (k >= 0)
                {
                    if (!e.shift) _s.VocalSel.Clear();
                    foreach (var n in v.In(v.Phrases[k].Tick, Math.Max(v.Phrases[k].End, v.Phrases[k].Tick + 1))) _s.VocalSel.Add(n.Tick);
                    SetStatus($"phrase selected ({_s.VocalSel.Count} notes)");
                }
                e.Use(); return;
            }

            int hit = VocalHit(p);
            if (e.button == 0)
            {
                if (hit >= 0)
                {
                    var n = v.Notes[hit]; var r = VNoteRect(n);
                    if (e.shift || ctrl) { if (!_s.VocalSel.Remove(n.Tick)) _s.VocalSel.Add(n.Tick); }
                    else if (!_s.VocalSel.Contains(n.Tick)) { _s.VocalSel.Clear(); _s.VocalSel.Add(n.Tick); }
                    if (!(e.shift || ctrl) && p.x >= r.xMax - 6 && n.Len > 0) { _drag = Drag.VLen; _dragTick = n.Tick; _vDragNew = false; }
                    else if (!(e.shift || ctrl))
                    {
                        _drag = Drag.VMove; _vDragOrig = v.Clone(); _vDragSel = _s.VocalSel.ToList();
                        _vDragTick0 = MouseTickX(p.x); _vDragPitch0 = PitchAtY(p.y);
                    }
                    _dragStart = p; _dragMoved = false;
                }
                else if (e.shift) { _drag = Drag.VBox; _dragStart = _dragNow = p; _dragAdd = true; }
                else
                {
                    int pitch = p.y >= _vNoPitchY ? VocalNote.NoPitch : PitchAtY(p.y);
                    SetStatus(_s.AddVocalNote(tick, SnapStep, pitch));
                    _drag = Drag.VLen; _dragTick = tick; _vDragNew = true; _dragStart = p; _dragMoved = false;
                }
            }
            else if (e.button == 1)
            {
                if (hit >= 0) { var t = v.Notes[hit].Tick; _s.DeleteVocal(t); SetStatus($"deleted vocal note at {Where(t)}"); }
                else _s.VocalSel.Clear();
            }
            e.Use();
            return;
        }

        if (type == EventType.MouseDrag)
        {
            switch (_drag)
            {
                case Drag.Seek: SeekTo(Math.Clamp((p.x - _seekR.x) / _seekR.width, 0, 1) * SongLengthSec); e.Use(); break;
                case Drag.VBox: _dragNow = p; e.Use(); break;
                case Drag.VLen:
                    if (!_dragMoved && (p - _dragStart).magnitude > 4) { _dragMoved = true; if (!_vDragNew) _s.BeginVocalEdit("vocal length"); }
                    if (_dragMoved) _s.SetVocalEnd(_dragTick, Math.Max(_dragTick + 1, MouseTickX(p.x)), false);
                    e.Use();
                    break;
                case Drag.VMove:
                    if (!_dragMoved && (p - _dragStart).magnitude > 4) { _dragMoved = true; _s.BeginVocalEdit("move vocal notes"); }
                    if (_dragMoved)
                    {
                        long dt = MouseTickX(p.x) - _vDragTick0;
                        int dp = p.y >= _vNoPitchY || p.y < _vRy0 ? 0 : PitchAtY(p.y) - _vDragPitch0;
                        _s.RestoreVocals(_vDragOrig, _vDragSel);
                        _s.MoveVocalSelection(dt, dp, false);
                    }
                    e.Use();
                    break;
            }
            return;
        }

        if (type == EventType.MouseUp)
        {
            if (_drag == Drag.VBox)
            {
                long a = (long)Math.Floor(Map.SecToTick(Math.Max(0, SecAtX(Math.Min(_dragStart.x, _dragNow.x)))));
                long b = (long)Math.Ceiling(Map.SecToTick(Math.Max(0, SecAtX(Math.Max(_dragStart.x, _dragNow.x)))));
                _s.SelectVocalRange(a, b, _dragAdd);
                SetStatus($"{_s.VocalSel.Count} vocal note(s) selected");
            }
            if (_drag == Drag.VMove && _dragMoved) SetStatus($"moved {_s.VocalSel.Count} vocal note(s)");
            if (_drag != Drag.None) e.Use();
            _drag = Drag.None; _vDragOrig = null;
        }
    }

    // ------------------------------------------------------------------ keyboard

    void HandleVocalKey(Event e)
    {
        bool ctrl = e.control || e.command, shift = e.shift;
        var k = e.keyCode;
        long cur = CursorTick, step = SnapStep;
        bool used = true;
        switch (k)
        {
            case KeyCode.Space: TogglePlay(); break;
            case KeyCode.LeftArrow:
                if (ctrl) SetStatus(_s.MoveVocalSelection(-step, 0));
                else if (shift) SetStatus(_s.AdjustVocalLength(-step, cur));
                else StepCursor(-1);
                break;
            case KeyCode.RightArrow:
                if (ctrl) SetStatus(_s.MoveVocalSelection(step, 0));
                else if (shift) SetStatus(_s.AdjustVocalLength(step, cur));
                else StepCursor(1);
                break;
            case KeyCode.UpArrow: SetStatus(_s.ShiftPitch(shift ? 12 : 1, cur, step)); break;
            case KeyCode.DownArrow: SetStatus(_s.ShiftPitch(shift ? -12 : -1, cur, step)); break;
            case KeyCode.PageUp: StepMeasure(1); break;
            case KeyCode.PageDown: StepMeasure(-1); break;
            case KeyCode.Home: SeekTo(0); break;
            case KeyCode.End: SeekTick(_s.Chart.LastTick()); break;
            case KeyCode.Delete:
            case KeyCode.Backspace: SetStatus($"deleted {_s.DeleteVocalSelection()} vocal note(s)"); break;
            case KeyCode.Escape: _s.VocalSel.Clear(); break;
            case KeyCode.F1: _help = true; break;
            case KeyCode.Tab: SelectNextVocal(shift ? -1 : 1); break;
            case KeyCode.Return:
            case KeyCode.KeypadEnter:
                if (_s.VocalSel.Count == 0) SelectNextVocal(1);
                _focusLyric = true;
                break;
            case KeyCode.Insert:
            case KeyCode.N:
                SetStatus(_s.AddVocalNote(cur, step, _s.DefaultPitch(cur)));
                _focusLyric = true;
                break;
            case KeyCode.LeftBracket: _snapIdx = Math.Max(0, _snapIdx - 1); break;
            case KeyCode.RightBracket: _snapIdx = Math.Min(SnapDivs.Length - 1, _snapIdx + 1); break;
            case KeyCode.Comma: SetSpeed(_speed - 0.05f); break;
            case KeyCode.Period: SetSpeed(_speed + 0.05f); break;
            case KeyCode.Equals: case KeyCode.KeypadPlus: Zoom(1.2f); break;
            case KeyCode.Minus: case KeyCode.KeypadMinus: Zoom(1 / 1.2f); break;
            case KeyCode.A: if (ctrl) { _s.SelectAllVocals(); SetStatus($"selected {_s.VocalSel.Count} vocal notes"); } else used = false; break;
            case KeyCode.C: if (ctrl) SetStatus($"copied {_s.CopyVocals()} vocal note(s)"); else used = false; break;
            case KeyCode.X: if (ctrl) SetStatus($"cut {_s.CutVocals()} vocal note(s)"); else used = false; break;
            case KeyCode.V:
                if (ctrl) SetStatus($"pasted {_s.PasteVocals(cur)} vocal note(s) at {Where(cur)}");
                else ToggleSoloVocals();
                break;
            case KeyCode.Z:
                if (ctrl) { var l = shift ? _s.Redo() : _s.Undo(); SetStatus(l == null ? "nothing to " + (shift ? "redo" : "undo") : (shift ? "redo " : "undo ") + l); }
                else used = false;
                break;
            case KeyCode.Y:
                if (ctrl) { var l = _s.Redo(); SetStatus(l == null ? "nothing to redo" : "redo " + l); }
                else if (_tapMode) TapPress();
                else used = false;
                break;
            case KeyCode.S: if (ctrl) Save(); else used = false; break;
            case KeyCode.O: if (ctrl) { _mode = Mode.Browser; _focusSearch = true; } else used = false; break;
            case KeyCode.T: SetStatus(_s.ToggleLyricSym(Lyric.Sym.Talkie, cur)); break;
            case KeyCode.G: SetStatus(_s.ToggleLyricSym(Lyric.Sym.Slide, cur)); break;
            case KeyCode.H: SetStatus(_s.ToggleLyricSym(Lyric.Sym.Hidden, cur)); break;
            case KeyCode.J: SetStatus(_s.ToggleLyricSym(Lyric.Sym.Joined, cur)); break;
            case KeyCode.P: SetStatus(shift ? _s.MakePhraseFromSelection() : _s.ToggleVocalStarPower(cur)); break;
            case KeyCode.K: SetStatus(shift ? _s.MergePhrase(cur) : _s.SplitPhrase(cur)); break;
            case KeyCode.E: SetStatus(_s.TogglePercussion(cur, shift)); break;
            case KeyCode.D: SnapSelectionToGuide(); break;
            case KeyCode.R: _vFit = !_vFit; SetStatus(_vFit ? "pitch range: fit to the song" : "pitch range: full (C2..C6)"); break;
            case KeyCode.B: ApplyBpm(cur); break;
            case KeyCode.Q: TapTempo(); break;
            case KeyCode.M: if (ctrl) SetStatus("merge works on the instrument parts: pick an instrument first"); else AddSection(cur); break;
            default: used = false; break;
        }
        if (used) e.Use();
    }

    void SelectNextVocal(int dir)
    {
        var v = _s.Vox;
        if (v.Notes.Count == 0) { SetStatus("no vocal notes yet"); return; }
        long from = _s.VocalSel.Count > 0 ? (dir > 0 ? _s.VocalSel.Max() : _s.VocalSel.Min()) : CursorTick;
        int i = v.Find(from);
        int j = i >= 0 ? i + dir : (dir > 0 ? v.LowerBound(from) : v.LowerBound(from) - 1);
        if (j < 0 || j >= v.Notes.Count) { SetStatus("no more vocal notes"); return; }
        var n = v.Notes[j];
        _s.VocalSel.Clear(); _s.VocalSel.Add(n.Tick);
        if (!_playing) SeekTick(n.Tick);
    }

    /// <summary>Tab in the lyric field: keep the typed lyric and move to the next (or previous) note.</summary>
    void LyricTab(int dir)
    {
        CommitLyric();
        if (_lyricTick >= 0) { _s.VocalSel.Clear(); _s.VocalSel.Add(_lyricTick); }
        SelectNextVocal(dir);
        GUIUtility.keyboardControl = 0;
        _focusLyric = true;
    }

    void CommitLyric()
    {
        if (_lyricDirty && _lyricTick >= 0)
        {
            var m = _s.SetLyric(_lyricTick, _lyricText);
            if (m != null) SetStatus(m);
        }
        _lyricDirty = false;
    }

    int PrimaryVocal()
    {
        if (_s.VocalSel.Count == 0) return -1;
        return _s.Vox.Find(_s.VocalSel.Min());
    }

    // ------------------------------------------------------------------ tap mode

    double AudioNow => _playing && _audio != null && _audio.Stems.Count > 0 ? _audio.Position : _viewSec;

    void StartTapMode()
    {
        CommitLyric();
        _tapQueue = Lyric.Syllables(_entryText);
        if (_tapQueue.Count == 0) { SetStatus("type or paste the lyrics into the field first", true); return; }
        _tapMode = true; _tapNext = 0; _tapHeld = false; _tapLineStart = -1; _tapLineEnd = -1; _tapHistory.Clear();
        SetStatus($"tap mode: {_tapQueue.Count} syllables. Play (Space) and hold Y while each syllable is sung.");
    }

    void StopTapMode()
    {
        if (_tapMode && _tapLineStart >= 0 && _tapLineEnd > _tapLineStart) { _s.AddPhrase(_tapLineStart, _tapLineEnd); }
        _tapMode = false; _tapHeld = false; _tapLineStart = -1;
    }

    void TapPress()
    {
        if (!_tapMode || _tapHeld) return;
        if (!_playing) { SetStatus("tap mode: start playback (Space) first, then hold Y for each syllable"); return; }
        if (_tapNext >= _tapQueue.Count) { StopTapMode(); SetStatus("all syllables placed"); return; }
        _tapHeld = true; _tapDownSec = AudioNow;
    }

    void TapRelease()
    {
        if (!_tapHeld) return;
        _tapHeld = false;
        PlaceTap(_tapDownSec, AudioNow);
    }

    void PlaceTap(double s0, double s1)
    {
        var chart = _s.Chart; long step = SnapStep;
        double t0 = Map.SecToTick(Math.Max(0, s0)), t1 = Map.SecToTick(Math.Max(0, s1));
        long a = _tapSnap ? chart.Snap(t0, step) : (long)Math.Round(t0);
        long b = _tapSnap ? chart.Snap(t1, step) : (long)Math.Round(t1);
        if (b <= a) b = a + (_tapSnap ? step : Math.Max(1, chart.Resolution / 16));
        var (syl, lineStart) = _tapQueue[_tapNext];
        int pitch = VocalNote.NoPitch;
        if (_tapGuidePitch && _guide != null) pitch = PitchTrack.MedianPitch(_guide, Map.TickToSec(a), Map.TickToSec(b)) ?? VocalNote.NoPitch;
        _tapHistory.Push((_tapLineStart, _tapLineEnd));
        _s.PlaceTapped(a, b, syl, pitch);
        // a new line closes the previous line's phrase (same undo step)
        if (lineStart && _tapLineStart >= 0 && _tapLineEnd > _tapLineStart) _s.AddPhrase(_tapLineStart, Math.Min(_tapLineEnd, a), recordUndo: false);
        if (lineStart || _tapLineStart < 0) _tapLineStart = a;
        _tapLineEnd = b;
        _tapNext++;
        if (_tapNext >= _tapQueue.Count)
        {
            _s.AddPhrase(_tapLineStart, _tapLineEnd, recordUndo: false);
            _tapMode = false; _tapLineStart = -1;
            SetStatus($"placed '{syl}' - all {_tapQueue.Count} syllables placed" + (_guide == null ? " (no pitches yet: use the pitch guide, or Up/Down)" : ""));
        }
        else SetStatus($"placed '{syl}' ({Lyric.PitchName(pitch)}); next '{_tapQueue[_tapNext].Syl}'");
    }

    void TapBack()
    {
        if (_tapNext == 0 || _tapHistory.Count == 0) return;
        var l = _s.Undo();
        _tapNext--;
        (_tapLineStart, _tapLineEnd) = _tapHistory.Pop();
        _tapMode = true;
        SetStatus($"undid '{_tapQueue[_tapNext].Syl}' ({l})");
    }

    void VocalUpdate()
    {
        // pitch guide results from the worker
        var res = _guideResult;
        if (res != null)
        {
            _guideResult = null;
            if (res is string err) _guideStatus = "pitch guide failed: " + err;
            else if (res is ValueTuple<EditSession, float[], string> t && t.Item1 == _s)
            {
                _guide = t.Item2;
                int voiced = _guide.Count(g => !float.IsNaN(g));
                _guideStatus = $"pitch guide {t.Item3}: {voiced * PitchTrack.Hop:0}s voiced";
                SetStatus(_guideStatus);
            }
        }
        if (!VMode || !_tapMode || _mode != Mode.Editor || ModalOpen || _help || TextFocused()) return;
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb == null) return;
        if (kb.yKey.wasPressedThisFrame) TapPress();
        if (kb.yKey.wasReleasedThisFrame) TapRelease();
    }

    // ------------------------------------------------------------------ audio: solo / pitch guide

    static bool IsVocalStem(AudioPlayer.Stem s) => s.Name.StartsWith("vocal", StringComparison.OrdinalIgnoreCase);
    bool HasVocalStem => _audio != null && _audio.Stems.Any(IsVocalStem);

    void ToggleSoloVocals()
    {
        if (!HasVocalStem) { SetStatus("this song has no separate vocals stem (vocals.ogg)"); return; }
        if (!_soloVox)
        {
            _soloPrev.Clear();
            foreach (var st in _audio.Stems) { _soloPrev[st] = st.Muted; _audio.SetMuted(st, !IsVocalStem(st)); }
            _soloVox = true;
            SetStatus("solo vocals: other stems muted");
        }
        else
        {
            foreach (var st in _audio.Stems) _audio.SetMuted(st, _soloPrev.TryGetValue(st, out var m) && m);
            _soloVox = false;
            SetStatus("all stems back");
        }
    }

    void AnalyzeGuide()
    {
        if (_guideBusy) return;
        var files = _s.Song.AudioStems();
        var vox = files.Where(f => Path.GetFileNameWithoutExtension(f).StartsWith("vocal", StringComparison.OrdinalIgnoreCase)).ToList();
        bool fullMix = vox.Count == 0;
        if (fullMix) vox = files;
        if (vox.Count == 0) { SetStatus("no audio to analyse", true); return; }
        var errors = new List<string>();
        float[] samples; int rate;
        try { samples = AudioAnalysis.DecodeMono(FMODUnity.RuntimeManager.CoreSystem.handle, vox, 11025, 1200, errors, out rate); }
        catch (Exception ex) { _guideStatus = "decode failed: " + ex.Message; return; }
        if (samples == null || rate <= 0) { _guideStatus = "decode failed" + (errors.Count > 0 ? ": " + errors[0] : ""); return; }
        _guideBusy = true;
        _guideStatus = "analysing pitch...";
        var session = _s;
        string what = fullMix ? "from the full mix (no vocals stem, rough)" : $"from {string.Join(", ", vox.Select(Path.GetFileNameWithoutExtension))}";
        Task.Run(() =>
        {
            try { _guideResult = (session, PitchTrack.Detect(samples, rate), what); }
            catch (Exception ex) { _guideResult = ex.Message; }
            finally { _guideBusy = false; }
        });
    }

    void SnapSelectionToGuide()
    {
        if (_guide == null) { SetStatus("analyse the vocals first (Pitch guide > Analyse)", true); return; }
        var v = _s.Vox;
        IEnumerable<VocalNote> targets = _s.VocalSel.Count > 0 ? v.Notes.Where(n => _s.VocalSel.Contains(n.Tick)) : (PrimaryAtCursor() is int i && i >= 0 ? new[] { v.Notes[i] } : Array.Empty<VocalNote>());
        var d = new Dictionary<long, int>(); int none = 0, total = 0;
        foreach (var n in targets)
        {
            total++;
            long end = n.Len > 0 ? n.End : n.Tick + SnapStep;
            var p = PitchTrack.MedianPitch(_guide, Map.TickToSec(n.Tick), Map.TickToSec(end));
            if (p.HasValue) d[n.Tick] = p.Value; else none++;
        }
        if (total == 0) { SetStatus("select vocal notes first"); return; }
        int c = _s.SetPitches(d, SnapStep);
        SetStatus($"pitch from guide on {c} note(s)" + (none > 0 ? $"; {none} without a clear pitch" : ""));
    }

    int PrimaryAtCursor() => _s.VocalAt(CursorTick);

    // ------------------------------------------------------------------ side panel

    void DrawVocalPanel(bool input, Event e)
    {
        float x = 12, w = PanelW - 24, y = TopH + 10;
        Fill(new Rect(0, TopH, PanelW, H - TopH), new Color(0.07f, 0.07f, 0.09f, 0.97f));
        DrawPanelHead(ref y, input);
        var v = _s.Vox; long cur = CursorTick;

        // ---- selected note + lyric
        Header(ref y, "VOCAL NOTE");
        int pi = PrimaryVocal();
        bool focused = TextFocused() && _lyricFocus;
        if (!focused)
        {
            if (_lyricDirty) CommitLyric();
            pi = PrimaryVocal();
            _lyricTick = pi >= 0 ? v.Notes[pi].Tick : -1;
            _lyricText = pi >= 0 ? v.Notes[pi].Lyric : "";
        }
        string info = pi < 0 ? "no note selected (click one, or N to add)" :
            $"{Lyric.PitchName(v.Notes[pi].Pitch)}  at {Where(v.Notes[pi].Tick)}  len {v.Notes[pi].Len}" + (_s.VocalSel.Count > 1 ? $"  (+{_s.VocalSel.Count - 1} more)" : "");
        Text(new Rect(x, y, w, 20), info, _lblSmall, new Color(0.85f, 0.85f, 0.9f)); y += 22;
        Text(new Rect(x, y, 44, 26), "Lyric", _lblSmall);
        var lr = new Rect(x + 44, y, 190, 26);
        if (e.type == EventType.MouseDown) _lyricFocus = lr.Contains(e.mousePosition) && pi >= 0;
        if (_focusLyric)
        {
            _focusLyric = false;
            if (pi >= 0) { GUI.FocusControl("cs_lyric"); _lyricFocus = true; }
        }
        if (pi >= 0)
        {
            var nt = Field(lr, _lyricText, "cs_lyric");
            if (input && nt != _lyricText) { _lyricText = nt.Replace("\t", ""); _lyricDirty = true; }
        }
        else Fill(lr, new Color(1, 1, 1, 0.05f));
        if (Button(new Rect(x + 240, y, 82, 26), "Next (Tab)", false, v.Notes.Count > 0) && input) LyricTab(1);
        y += 30;
        string ly = pi >= 0 ? v.Notes[pi].Lyric : "";
        float bw = (w - 12) / 4;
        if (Button(new Rect(x, y, bw, 26), "Talkie # (T)", Lyric.IsTalkie(ly)) && input) SetStatus(_s.ToggleLyricSym(Lyric.Sym.Talkie, cur));
        if (Button(new Rect(x + (bw + 4), y, bw, 26), "Slide + (G)", Lyric.IsSlide(ly)) && input) SetStatus(_s.ToggleLyricSym(Lyric.Sym.Slide, cur));
        if (Button(new Rect(x + 2 * (bw + 4), y, bw, 26), "Hide $ (H)", Lyric.IsHidden(ly)) && input) SetStatus(_s.ToggleLyricSym(Lyric.Sym.Hidden, cur));
        if (Button(new Rect(x + 3 * (bw + 4), y, bw, 26), "Join - (J)", Lyric.Has(ly, Lyric.Sym.Joined)) && input) SetStatus(_s.ToggleLyricSym(Lyric.Sym.Joined, cur));
        y += 30;
        long step = SnapStep;
        if (Button(new Rect(x, y, 44, 26), "-12") && input) SetStatus(_s.ShiftPitch(-12, cur, step));
        if (Button(new Rect(x + 48, y, 36, 26), "-1") && input) SetStatus(_s.ShiftPitch(-1, cur, step));
        if (Button(new Rect(x + 88, y, 36, 26), "+1") && input) SetStatus(_s.ShiftPitch(1, cur, step));
        if (Button(new Rect(x + 128, y, 44, 26), "+12") && input) SetStatus(_s.ShiftPitch(12, cur, step));
        if (Button(new Rect(x + 178, y, 70, 26), "Add (N)") && input) { SetStatus(_s.AddVocalNote(cur, step, _s.DefaultPitch(cur))); _focusLyric = true; }
        if (Button(new Rect(x + 252, y, 70, 26), "Delete", false, _s.VocalSel.Count > 0) && input) SetStatus($"deleted {_s.DeleteVocalSelection()} vocal note(s)");
        y += 32;

        // ---- phrases
        Header(ref y, "PHRASES / STAR POWER / PERCUSSION");
        Text(new Rect(x, y, 34, 26), "Gap", _lblSmall);
        var ng = Field(new Rect(x + 34, y, 44, 26), _gapText, "cs_gap"); if (input) _gapText = ng;
        Text(new Rect(x + 80, y, 16, 26), "s", _lblSmall);
        if (Button(new Rect(x + 96, y, 112, 26), "Auto phrases") && input)
        {
            if (double.TryParse(_gapText.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gap) && gap > 0.05 && gap < 30)
                SetStatus(_s.AutoPhrases(gap));
            else SetStatus("gap must be a number of seconds, e.g. 1.0", true);
        }
        if (Button(new Rect(x + 212, y, 110, 26), "From sel (Sh+P)", false, _s.VocalSel.Count > 0) && input) SetStatus(_s.MakePhraseFromSelection());
        y += 30;
        bool inPhrase = VocalTrack.SpanAt(v.Phrases, cur) >= 0;
        if (Button(new Rect(x, y, 76, 26), "Split (K)", false, inPhrase) && input) SetStatus(_s.SplitPhrase(cur));
        if (Button(new Rect(x + 80, y, 92, 26), "Merge (Sh+K)", false, inPhrase) && input) SetStatus(_s.MergePhrase(cur));
        if (Button(new Rect(x + 176, y, 60, 26), "Delete", false, inPhrase) && input) SetStatus(_s.DeletePhrase(cur));
        if (Button(new Rect(x + 240, y, 82, 26), "Star (P)", false, inPhrase) && input) SetStatus(_s.ToggleVocalStarPower(cur));
        y += 30;
        if (Button(new Rect(x, y, 158, 26), "Percussion (E)") && input) SetStatus(_s.TogglePercussion(cur, false));
        if (Button(new Rect(x + 164, y, 158, 26), "Hidden perc (Sh+E)") && input) SetStatus(_s.TogglePercussion(cur, true));
        y += 32;

        // ---- lyric entry
        Header(ref y, "LYRIC ENTRY ('-' splits syllables, '/' = new line)");
        var ne = Field(new Rect(x, y, w, 26), _entryText, "cs_entry"); if (input) _entryText = ne;
        y += 30;
        if (Button(new Rect(x, y, 158, 26), _tapMode ? "Stop tapping" : "Tap mode (hold Y)", _tapMode) && input) { if (_tapMode) StopTapMode(); else StartTapMode(); }
        if (Button(new Rect(x + 164, y, 158, 26), "Fill notes in order") && input) SetStatus(_s.FillLyrics(Lyric.Syllables(_entryText), cur));
        y += 30;
        if (Button(new Rect(x, y, 104, 26), "Snap taps", _tapSnap) && input) _tapSnap = !_tapSnap;
        if (Button(new Rect(x + 108, y, 140, 26), "Pitch from guide", _tapGuidePitch) && input) _tapGuidePitch = !_tapGuidePitch;
        if (Button(new Rect(x + 252, y, 70, 26), "Back", false, _tapNext > 0 && _tapHistory.Count > 0) && input) TapBack();
        y += 30;
        if (_tapMode)
        {
            var next = string.Join(" ", _tapQueue.Skip(_tapNext).Take(6).Select(q => (q.LineStart ? "/ " : "") + q.Syl));
            Text(new Rect(x, y, w, 20), $"next ({_tapNext + 1}/{_tapQueue.Count}): {next}", _lblSmall, new Color(1f, 0.9f, 0.4f)); y += 22;
        }

        // ---- pitch guide
        Header(ref y, "PITCH GUIDE");
        if (Button(new Rect(x, y, 120, 26), _guideBusy ? "Analysing..." : _guide != null ? "Re-analyse" : "Analyse vocals", false, !_guideBusy) && input) AnalyzeGuide();
        if (Button(new Rect(x + 124, y, 104, 26), "Snap (D)", false, _guide != null) && input) SnapSelectionToGuide();
        if (Button(new Rect(x + 232, y, 90, 26), _vFit ? "Range: fit" : "Range: full") && input) _vFit = !_vFit;
        y += 28;
        if (_guideStatus != null) { Text(new Rect(x, y, w, 20), _guideStatus, _lblSmall, new Color(0.8f, 0.8f, 0.85f)); y += 22; }

        if (Button(new Rect(x, y, 158, 26), "Undo" + (_s.UndoLabel != null ? $" {_s.UndoLabel}" : ""), false, _s.CanUndo) && input) SetStatus("undo " + _s.Undo());
        if (Button(new Rect(x + 164, y, 158, 26), "Redo" + (_s.RedoLabel != null ? $" {_s.RedoLabel}" : ""), false, _s.CanRedo) && input) SetStatus("redo " + _s.Redo());
        y += 32;

        foreach (var wline in VocalWarnings())
        {
            if (y > H - 60) break;
            Text(new Rect(x, y, w, 34), wline, _lblSmall, new Color(1f, 0.75f, 0.4f)); y += 34;
        }
    }

    List<string> VocalWarnings()
    {
        var l = new List<string>();
        var v = _s.Vox;
        if (_s.Chart.Origin == null && v.PitchedCount > 0) l.Add("notes.chart keeps lyrics and phrases only - 'Save .mid' keeps the pitches.");
        if (v.Notes.Count > 0 && v.Phrases.Count == 0) l.Add("No phrases yet: the game shows lyrics per phrase ('Auto phrases').");
        int noLyric = v.Notes.Count(n => n.Pitched && string.IsNullOrEmpty(n.Lyric));
        if (noLyric > 0) l.Add($"{noLyric} note(s) have no lyric (select one and type; Tab goes to the next).");
        int unp = v.Notes.Count(n => !n.Pitched && n.Len > 0);
        if (unp > 0) l.Add($"{unp} syllable(s) without pitch (Up/Down or the pitch guide; saved as talkies otherwise).");
        return l;
    }
}
