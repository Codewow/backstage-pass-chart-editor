# Backstage Pass Chart Editor

An in-game chart editor for your own Clone Hero-format songs, as a Backstage Pass mod. You chart against the song's
real audio, inside the game, and save `notes.chart` or `notes.mid`. MIT licensed (see `LICENSE`).

- **Parts:** guitar, bass, keys and drums (4-lane and pro) at every difficulty, plus vocals (pitches, lyrics, phrases,
  talkies, percussion).
- **Notes:** sustains, HOPO/forced/tap, cymbals, 2x kick and star power.
- **Song structure:** tempo (typed or tapped) and sections.
- **Playback:** variable speed, with a waveform and the song's stems.
- **Merging:** combines parts from duplicate copies of a song into one chart, with offset auto-detection.
  The song browser marks copies as x2, x3, ...
- **Saving:** saves into the song folder and backs up the old file first. MIDI songs keep their other tracks.

## Screenshots

![Guitar chart, Expert, with tempo and section tools on the left.](docs/screenshots/chart-editor-guitar.png)
*Guitar chart, Expert, with tempo and section tools on the left.*

![Vocals piano roll: pitched notes, lyrics and phrases, with stems you can solo.](docs/screenshots/chart-editor-vocals.png)
*Vocals piano roll: pitched notes, lyrics and phrases, with stems you can solo.*

## Install

1. Install the [Backstage Pass Mod Manager](https://github.com/Codewow/backstage-pass-mod-manager/releases/latest)
   and the [Backstage Pass song loader](https://github.com/Codewow/backstage-pass/releases) (the editor needs the loader).
2. Drop `backstagepass.charteditor-<version>.zip` from this repo's Releases, still zipped, into the game's `Mods` folder.
3. Start the game. Press **F8** to open the editor, or choose **Backstage → Chart Editor** on the Home Screen.

Settings are in `BepInEx/config/local.backstagepass.charteditor.cfg`, or in the game via F10 → Mods → Settings:
- `SongsFolder`: defaults to the song loader's folder.
- `ToggleKey`: F8 by default.
- `UiScale`.
- `MuteGameAudio`, `BlockGameInput`, `BlockGameMouse`.

## Controls

Press **F1** in the editor for the full list.

| Keys | Action |
|---|---|
| F8 | Open / close the editor (your work stays open in memory) |
| Ctrl+O, Ctrl+S, Ctrl+M | Song browser, save, merge from another copy |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Space, `,` `.` | Play / pause, playback speed |
| Up/Down, wheel, PgUp/PgDn | Move the cursor by grid step / measure |
| `[` `]`, Ctrl+wheel or `+` `-` | Grid snap, zoom |
| 0-5 | Guitar: open, then green to orange. Drums: kick, then red/yellow/blue/green (works while playing) |
| Click / right-click / Shift+drag | Add or select / delete / box select |
| Shift+Up/Down | Sustain length |
| F, T | Forced, tap |
| C, X | Cymbal, 2x kick |
| P | Star power over the selection |
| Tab / Shift+Tab | Next instrument / difficulty |
| B / Q / M | Set tempo / tap tempo / add section |
| Vocals | N new note, Enter edit lyric, T/G/H/J markers, Y tap-to-place while playing, V/D/R stem/pitch tools |

## Build

Requires the .NET 8 SDK and the game with BepInEx installed and started once (so `BepInEx/interop` exists).

1. Copy `local.props.example` to `local.props` and set `GameDir` (`local.props` is not committed).
2. `dotnet build src -c Release`
3. Offline tests (no game needed): `dotnet run --project test -c Release -- <songs folder>`, or set `SONGS_DIR`.
   They round-trip every chart in the folder through the reader and writers.
4. Package with the mod manager's `tools/pack-mod.ps1 -Manifest backstage-mod.json -Plugin src/bin/Release/net6.0/BackstagePass.ChartEditor.dll -Out dist`.

## Notes

- The editor only reads and writes your own song folders. It never touches the game's own songs or files.
- The game reads star power from Expert only. If a song has both `notes.mid` and `notes.chart`, `notes.mid` wins.

Unofficial community project, not affiliated with or endorsed by the game's developers or publishers.
