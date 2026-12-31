# SurfaceKeyboard

An iPad-styled, Gboard-gesture **Windows 11 x64** touch keyboard designed for Surface tablets (tested on Surface Go 2). It removes desktop keyboard clutter (`Ctrl`, `Alt`, `Win`, `F1–F12`, and a dedicated number row) in favor of spacious, thumb-friendly keys, page switching, fluid touch gestures, a built-in contextual Zhuyin (Bopomofo) IME, and one-tap Traditional/Simplified Chinese conversion.

## Features

- **Adaptive Landscape & Portrait Layouts**:
  - **Landscape**: Full-width bottom docking with large keys for tabletop or two-handed typing.
  - **Portrait**: Defaults to a **split edge-docked layout** for comfortable thumb typing, with a one-tap toolbar toggle to switch between split and full-width.
  - **Live Layout Customizer**: Open from the tray menu or the `⚙` toolbar button to adjust landscape/portrait height ratios, split width, top bar height, key gap, corner radius, font scale, bottom inset, and hold delay in real time.
- **Built-in Contextual Zhuyin (Bopomofo) IME**:
  - Standard Daqian 4-row layout powered by the MIT-licensed [McBopomofo](https://github.com/openvanilla/McBopomofo) lexicon (172k+ entries).
  - Clause-level 2D beam Viterbi disambiguation, cross-comma correlative awareness, continuous punctuation handling, and personal bigram learning persisted locally.
  - Sends Unicode text directly into any Windows app without requiring IME switching; you can also switch back to the system **Microsoft Bopomofo** mode at any time.
- **Traditional ↔ Simplified Chinese Conversion**:
  - One-tap `繁` / `简` toggle on the top bar (and in the tray menu) powered by native Windows `LCMapStringEx` with zero external dependencies.
  - Keeps internal Zhuyin lexicon and contextual learning in Traditional Chinese while converting previews, candidates, and committed output seamlessly.
  - Tray menu includes **Clipboard Conversion** actions (`Traditional → Simplified`, `Simplified → Traditional`, and convert-and-paste shortcuts).
- **Touch Gestures & Visual Polish**:
  - **Spacebar swipe left/right**: Move the text cursor smoothly.
  - **Backspace hold / swipe left**: Repeat delete or delete whole words.
  - **English key flick down**: Quickly enter the secondary digit or symbol shown on each key.
  - **Zhuyin long-press + swipe left/right**: Insert uppercase/lowercase Latin letters and symbols without leaving Zhuyin mode.
  - **Double-tap Shift**: Toggle Caps Lock (`⇪`).
  - **Key preview popups** and automatic **Windows light/dark theme** matching.
- **Smart Touch Auto-Invocation & System Search Awareness**:
  - Monitors Surface Type Cover posture (`SM_CONVERTIBLESLATEMODE`) so auto-show only triggers in tablet mode (with manual force/auto/off overrides in the tray menu).
  - Opens on a clean stationary single-finger tap (`0–600 ms`, `< 24 DIP` drift) inside editable text fields while ignoring swipes, scrolls, multi-finger gestures, mouse clicks, and programmatic focus changes.
  - Uses HID Raw Input parsing with automatic lift-off residual handling and a promoted-touch fallback when HID frames are absent.
  - Automatically docks **above the taskbar** when Windows Search, Start, or taskbar surfaces take focus so the forced-topmost taskbar never covers the bottom row (`Enter`).
  - Reserves a bottom AppBar and lifts overlapping floating windows in full-width mode (safely restoring only windows that remain at their lifted bounds).
  - Outside-tap auto-hide is **disabled by default** to prevent accidental dismissal (can be re-enabled from the tray menu).

## Quick Start

1. Download **`SurfaceKeyboard.exe`** from the [GitHub Releases](https://github.com/wukaikao/SurfaceKeyboard/releases) page (self-contained single-file executable for Windows 11 x64 — no separate .NET runtime required).
2. Run `SurfaceKeyboard.exe --show` to launch directly with the keyboard visible, or run `SurfaceKeyboard.exe` to start in the system tray.
3. Click the tray icon to toggle visibility manually, or right-click to access the **Layout Customizer**, **Touch Acceptance & Diagnostics**, **Zhuyin / Simplified Chinese options**, **Clipboard Conversion**, **Docking & Theme settings**, and a shortcut to **Windows Touch Keyboard Settings** (set system touch keyboard to *Never* if you want SurfaceKeyboard to replace auto-invocation).

## Build from Source

Requires the **.NET 10 SDK** on Windows x64:

```powershell
dotnet publish cs/GlideKey.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o release
```

### Automated Tests

```powershell
.\release\SurfaceKeyboard.exe --tablet-test
.\release\SurfaceKeyboard.exe --tablet-test --logic-only
.\release\SurfaceKeyboard.exe --smoke
.\release\SurfaceKeyboard.exe --unittest
```

- `--tablet-test`: Layout rules, Zhuyin contextual disambiguation, Chinese conversion, settings migration, docking/lift math, HID touch tracker logic, and pane gesture smoke checks.
- `--tablet-test --logic-only`: Runs only the headless logic assertions without creating windows.
- `--smoke` / `--unittest`: Core GlideKey smoke and swipe/layout unit test suites.

## License & Acknowledgments

Released under the [MIT License](LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for full upstream attributions.

- Built on the input-injection core of [GlideKey](https://github.com/Apposite245/glidekey) by Apposite245 (MIT License).
- Built-in Zhuyin lexicon data (`cs/assets/zhuyin.tsv.gz`) from [openvanilla/McBopomofo](https://github.com/openvanilla/McBopomofo) by Mengjuei Hsieh et al. (MIT License).
