using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackstagePass.ChartEditor.Audio;
using BackstagePass.ChartEditor.Model;
using UnityEngine;

namespace BackstagePass.ChartEditor.Editor;

internal sealed partial class EditorController
{
    List<SongFolder> _songs;
    volatile bool _scanning;
    volatile int _scanCount;
    string _scanError;
    string _search = "";
    string _filterKey;
    bool _onlyUncharted, _onlyCopies;
    volatile int _dupGroups;
    List<SongFolder> _filtered = new();
    int _browserTop, _browserSel;
    bool _focusSearch = true;
    const float RowH = 30;

    void StartScan()
    {
        var root = Plugin.SongsFolder.Value;
        _scanning = true; _scanCount = 0; _scanError = null;
        Task.Run(() =>
        {
            try
            {
                var list = SongFolder.Scan(root, n => _scanCount = n);
                try { _dupGroups = Duplicates.Find(list).Count; } catch (Exception e) { Plugin.L.LogWarning("duplicate search: " + e.Message); }
                if (list.Count == 0) _scanError = Directory.Exists(root) ? $"No song.ini found under {root}" : $"Songs folder not found: {root} (set SongsFolder in the config)";
                _songs = list;
            }
            catch (Exception e) { _scanError = e.Message; _songs = new List<SongFolder>(); }
            finally { _filterKey = null; _scanning = false; }
        });
    }

    void RefilterIfNeeded()
    {
        var key = _search + "|" + _onlyUncharted + "|" + _onlyCopies + "|" + (_songs?.Count ?? -1);
        if (key == _filterKey || _songs == null) return;
        _filterKey = key;
        var terms = _search.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _filtered = _songs.Where(s => (!_onlyUncharted || (!s.HasChart && !s.HasMid)) && (!_onlyCopies || s.Copies != null) && terms.All(t => s.SearchKey.Contains(t))).ToList();
        _browserSel = Math.Clamp(_browserSel, 0, Math.Max(0, _filtered.Count - 1));
        _browserTop = 0;
    }

    void DrawBrowser(Event e)
    {
        bool input = !ModalOpen && !_help;
        float x = 40, w = W - 80, y = 24;
        Text(new Rect(x, y, w, 32), "Chart editor - choose a song", _lblTitle);
        if (Button(new Rect(x + w - 90, y, 90, 30), "Help (F1)") && input) _help = true;
        if (_s != null && Button(new Rect(x + w - 300, y, 200, 30), "Back to editor") && input) _mode = Mode.Editor;
        y += 44;

        Text(new Rect(x, y, 70, 28), "Search", _lbl);
        var selSong = _filtered.Count > 0 ? _filtered[Math.Clamp(_browserSel, 0, _filtered.Count - 1)] : null;
        bool copiesBox = selSong?.Copies != null;
        float boxH = copiesBox ? 46 + Math.Min(5, selSong.Copies.Count) * 40 : 0;
        int rows = Math.Max(1, (int)((H - y - 120 - boxH) / RowH));
        RefilterIfNeeded();

        // keys first: the text field would otherwise eat Up/Down/Enter
        if (input && e.type == EventType.KeyDown)
        {
            int before = _browserSel;
            switch (e.keyCode)
            {
                case KeyCode.DownArrow: _browserSel++; e.Use(); break;
                case KeyCode.UpArrow: _browserSel--; e.Use(); break;
                case KeyCode.PageDown: _browserSel += rows; e.Use(); break;
                case KeyCode.PageUp: _browserSel -= rows; e.Use(); break;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    if (_filtered.Count > 0) RequestOpenSong(_filtered[Math.Clamp(_browserSel, 0, _filtered.Count - 1)]);
                    e.Use();
                    break;
                case KeyCode.F1: _help = true; e.Use(); break;
                case KeyCode.Escape:
                    if (_s != null) _mode = Mode.Editor;
                    e.Use();
                    break;
            }
            if (before != _browserSel) EnsureVisible(rows);
        }

        if (_focusSearch) { GUI.SetNextControlName("cs_search"); }
        var ns = GUI.TextField(new Rect(x + 70, y, 420, 28), _search ?? "");
        if (_focusSearch) { GUI.FocusControl("cs_search"); _focusSearch = false; }
        if (input) _search = ns;
        if (Button(new Rect(x + 500, y, 190, 28), _onlyUncharted ? "Only without chart: ON" : "Only without chart: off", _onlyUncharted) && input) _onlyUncharted = !_onlyUncharted;
        if (Button(new Rect(x + 696, y, 150, 28), _onlyCopies ? "Only with copies: ON" : "Only with copies: off", _onlyCopies) && input) _onlyCopies = !_onlyCopies;
        if (Button(new Rect(x + 852, y, 80, 28), "Rescan", false, !_scanning) && input) { _summaryRequested.Clear(); _summaries.Clear(); StartScan(); }
        string info = _scanning ? $"Scanning... {_scanCount}" : _songs == null ? "" : $"{_filtered.Count} of {_songs.Count} songs, {_dupGroups} with copies   ({Plugin.SongsFolder.Value})";
        Text(new Rect(x + 942, y, w - 942, 28), info, _lblSmall, new Color(0.75f, 0.75f, 0.8f));
        y += 40;

        if (_scanError != null) { Text(new Rect(x, y, w, 28), _scanError, _lbl, new Color(1f, 0.5f, 0.4f)); y += 30; }

        var listR = new Rect(x, y, w, rows * RowH);
        Fill(listR, new Color(1, 1, 1, 0.03f));
        if (input && e.type == EventType.ScrollWheel && listR.Contains(e.mousePosition))
        {
            _browserTop += e.delta.y > 0 ? 3 : -3;
            e.Use();
        }
        _browserTop = Math.Clamp(_browserTop, 0, Math.Max(0, _filtered.Count - rows));
        _browserSel = Math.Clamp(_browserSel, 0, Math.Max(0, _filtered.Count - 1));

        for (int i = 0; i < rows && _browserTop + i < _filtered.Count; i++)
        {
            int idx = _browserTop + i;
            var s = _filtered[idx];
            var r = new Rect(x, y + i * RowH, w, RowH - 2);
            bool sel = idx == _browserSel;
            if (sel) Fill(r, new Color(0.3f, 0.8f, 1f, 0.25f));
            else if (r.Contains(e.mousePosition)) Fill(r, new Color(1, 1, 1, 0.06f));
            string tag = s.HasMid ? "MID" : s.HasChart ? "CHART" : "NEW";
            var tagCol = s.HasMid ? new Color(1f, 0.8f, 0.4f) : s.HasChart ? new Color(0.5f, 1f, 0.6f) : new Color(0.6f, 0.8f, 1f);
            Text(new Rect(r.x + 8, r.y, 60, r.height), tag, _lblSmall, tagCol);
            if (s.Copies != null) Text(new Rect(r.x + 48, r.y, 24, r.height), "x" + s.Copies.Count, _lblSmall, new Color(1f, 0.6f, 0.3f));
            Text(new Rect(r.x + 70, r.y, w * 0.32f, r.height), s.Name, _lbl);
            Text(new Rect(r.x + 70 + w * 0.32f, r.y, w * 0.22f, r.height), s.Artist, _lbl, new Color(0.85f, 0.85f, 0.9f));
            Text(new Rect(r.x + 70 + w * 0.54f, r.y, w * 0.46f - 80, r.height), s.RelPath, _lblSmall, new Color(0.6f, 0.6f, 0.65f));
            if (input && e.type == EventType.MouseDown && e.button == 0 && r.Contains(e.mousePosition))
            {
                if (_browserSel == idx || e.clickCount >= 2) RequestOpenSong(s);
                _browserSel = idx;
                e.Use();
            }
        }
        if (_filtered.Count > rows)
        {
            // simple scroll indicator
            float frac = rows / (float)_filtered.Count;
            float pos = _browserTop / (float)Math.Max(1, _filtered.Count - rows);
            var bar = new Rect(listR.xMax - 6, listR.y + pos * listR.height * (1 - frac), 6, Math.Max(20, listR.height * frac));
            Fill(bar, new Color(1, 1, 1, 0.3f));
        }
        if (copiesBox) DrawCopiesBox(selSong, new Rect(x, listR.yMax + 6, w, boxH - 6));
        Text(new Rect(x, listR.yMax + boxH + 8, w, 24),
            "Click a selected song (or double-click / Enter) to open it. NEW = no chart yet: the editor starts an empty 120 BPM 4/4 chart. " +
            "Saving writes notes.chart into that song folder.", _lblSmall, new Color(0.7f, 0.7f, 0.75f));
    }

    void DrawCopiesBox(SongFolder sel, Rect r)
    {
        Fill(r, new Color(1f, 0.6f, 0.3f, 0.06f));
        RequestSummaries(sel.Copies);
        Text(new Rect(r.x + 8, r.y + 2, r.width - 16, 22),
            $"{sel.Copies.Count} copies of this song (same artist/title, length within 8 s). Open the one to keep, then use Merge... (Ctrl+M) to pull parts from the others.",
            _lblSmall, new Color(1f, 0.75f, 0.45f));
        float y = r.y + 26;
        foreach (var c in sel.Copies.Take(5))
        {
            _summaries.TryGetValue(c, out var sum);
            bool me = c == sel;
            Text(new Rect(r.x + 8, y, r.width - 16, 20), (me ? "> " : "   ") + c.RelPath, _lblSmall, me ? Color.white : new Color(0.8f, 0.8f, 0.85f));
            string line = sum == null ? "reading..." : sum.Error != null ? "error: " + sum.Error
                : $"{sum.Format}  res {sum.Resolution}  {sum.DurationSec:0}s  delay {c.DelayMs} ms  charter {sum.Charter}  stems: {string.Join(",", sum.Stems)}    {sum.PartsText()}";
            Text(new Rect(r.x + 24, y + 18, r.width - 32, 20), line, _lblSmall, new Color(0.6f, 0.9f, 0.7f));
            y += 40;
        }
    }

    void EnsureVisible(int rows)
    {
        _browserSel = Math.Clamp(_browserSel, 0, Math.Max(0, _filtered.Count - 1));
        if (_browserSel < _browserTop) _browserTop = _browserSel;
        if (_browserSel >= _browserTop + rows) _browserTop = _browserSel - rows + 1;
    }

    void RequestOpenSong(SongFolder s)
    {
        if (_s != null && _s.Dirty)
        {
            ShowModal($"'{_s.Song.Name}' has unsaved changes. Open '{s.Name}' anyway and discard them?",
                ("Discard and open", () => OpenSong(s)), ("Cancel", null));
            return;
        }
        OpenSong(s);
    }

    void OpenSong(SongFolder s)
    {
        EditChart chart; string source;
        try
        {
            s.Refresh();
            chart = ChartFiles.Load(s, out source);
        }
        catch (Exception ex)
        {
            ShowModal($"Could not load the chart of '{s.Name}':\n{ex.Message}", ("OK", null));
            return;
        }

        if (_playing) TogglePlay();
        try { _audio?.Dispose(); } catch { }
        _audio = null;

        _s = new EditSession(s, chart, source);
        _merge = null;
        ResetVocalUi();
        _viewSec = 0;
        _mode = Mode.Editor;
        _bpmText = (chart.Tempos[0].MilliBpm / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        try
        {
            var stems = s.AudioStems();
            _audio = new AudioPlayer(FMODUnity.RuntimeManager.CoreSystem.handle);
            _audio.Open(stems);
            _audio.SetSpeed(_speed);
            if (Plugin.MuteGameAudio.Value && IsOpen) _audio.MuteGameAudio(true);
            if (_audio.Error != null) SetStatus("Audio: " + _audio.Error, true);
        }
        catch (Exception ex)
        {
            Plugin.L.LogError("audio: " + ex);
            SetStatus("Audio unavailable: " + ex.Message, true);
        }

        string what = source == null ? "new chart (120 BPM, 4/4)" : $"loaded {Path.GetFileName(source)}";
        if (_audio?.Error == null)
            SetStatus($"{s.Name}: {what}; audio: {(_audio == null ? "none" : string.Join(", ", _audio.Stems.Select(x => x.Name)))}");
        foreach (var w in chart.ImportWarnings) Plugin.L.LogInfo(w);
    }
}
