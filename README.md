# SamaLcd

**A fast, reliable open source replacement for the SAMA software that drives SAMA's AIO-cooler and case LCD screens.**

> [!IMPORTANT]
> This project was primarily made using Claude Opus 5.5 assistance for my own personal use.
> If using an AI assistanced program is something you don't want then here's your official warning. 

If you own a SAMA AIO with the round screen or a SAMA case with the 8" screen, you probably know the
problems with the official software: the screens stutter every second, custom themes freeze after a
few hours, and the screens stop turning off after the first time your PC sleeps. SamaLcd talks to the
screens directly and fixes all of that, with a proper theme editor on top.

![Theme editor with the case demo theme](docs/images/editor-case.png)

> Unofficial project. Not affiliated with, endorsed by, or supported by SAMA or TURZX.
> Use at your own risk.

---

## Contents

- [Supported hardware](#supported-hardware)
- [What's fixed compared to SAMA's software](#whats-fixed-compared-to-samas-software)
- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
- [Using SamaLcd](#using-samalcd)
- [The theme editor](#the-theme-editor)
- [Theme scripts](#theme-scripts)
- [Files and settings](#files-and-settings)
- [Troubleshooting](#troubleshooting)
- [How it works](#how-it-works)
- [Building and development](#building-and-development)
- [Credits](#credits)

---

## Supported hardware

| Screen | USB ID | Resolution | Status |
|---|---|---|---|
| SAMA AIO pump-head screen (2.1", round) | `1D6B:0121` | 480 × 480 | Tested |
| SAMA case screen (8") | `1D6B:A080` | 800 × 1280 (used as 1280 × 800) | Tested |

Both screens are small Linux boards made by TURZX and connected over USB. Other TURZX-based screens
using the same protocol (2.4", 2.8", 3.4" and 4" models) are listed in the code but **untested**.

> [!NOTE]
> I can only test devices I own other devices would need testing on their own. If you have one feel free to open a pull request if you added support.

## What's fixed compared to SAMA's software

| Problem in SAMA's software | What SamaLcd does |
|---|---|
| **Everything stutters once a second.** SAMA redraws the whole theme and streams it to the screens every second, on its UI thread. | Draws in the background and sends **only the pixels that changed**, and only when something actually changed. No stutter, in the app or the screens. |
| **Screens only turn off the first time the PC sleeps.** After waking, Windows keeps a broken USB connection to the screens, and SAMA's recovery doesn't work reliably. | Blanks the screens on **every** sleep (and optionally when your monitors turn off), and on wake detects the broken connection, restarts the USB device and reconnects. |
| **Custom themes with GIFs or videos freeze or loop incorrectly after a few hours.** The screens' built-in video player wears out when it has to restart a short clip many times a second. | Short clips are repeated into a ~30-second file before uploading, so the screen loops far less often. A **watchdog** notices when the video stops and restarts it, or restarts the screen if needed. |
| **Screens get stuck showing a frozen image** (updates are accepted but never drawn). | Every connection starts with a soft restart of the screen, so it always starts from a clean state. |
| **The theme editor is cramped and awkward.** The preview isn't live, case themes don't fit in it, and controls are scattered. | A full visual editor with a live preview, drag/resize, snapping, alignment and undo. [See below](#the-theme-editor). |
| **CPU/GPU usage doesn't match Task Manager.** | Uses the same Windows counters Task Manager uses. |

## Features

### Screens
- Runs in the system tray and starts with Windows (no UAC prompt at logon).
- Per screen: **clock**, **single image**, or **theme**; brightness; rotation; on/off.
- **Per-screen background override:** show any theme over your own color, image or video without editing the theme.
- **Video backgrounds** play on the screen itself, with the theme's readouts drawn on top. Your videos are converted automatically (scaled, cropped and rotated for the screen).
- Turns off with your monitors (optional), and recovers automatically from unplugging, sleep and screen freezes.

### Themes
- **Imports your existing SAMA themes** (`.turtheme`), including fonts, gauges, needles and video backgrounds, with readable English layer names.
- Elements: text, live values, images, animated GIFs, bars, arcs, needles (analog gauges and clock hands), history charts, **shapes** (rectangle, ellipse, line, triangle, polygon, star), **text grids** (rows and columns of text in one layer, with live values in cells) and a **weather icon**.
- Gradients, rounded caps, segmented bars/arcs, **text outlines**, letter spacing, rotation and opacity.
- **Theme scripts** (optional `script.js`): blink, show/hide, move or relabel elements on timers, react to sensors.
- Themes are plain folders (`theme.json` + images), easy to share.

### Data sources
- **CPU:** usage, temperature, clock, power, voltage, fan, model
- **GPU:** usage, temperature, clock, power, voltage, fan, memory, model
- **Memory:** usage, used/free/total
- **Cooling:** pump and case fans (MSI boards with Nuvoton chips mapped automatically)
- **Storage:** drive usage per letter, disk temperatures
- **Network:** upload/download speed
- **Games:** **FPS and frame time** of the game in front, with no RivaTuner or overlay needed
- **Weather:** temperature, feels-like, high/low, humidity, wind, condition (via Open-Meteo, no account needed)
- **Clock:** time and date in many formats, volume

## Requirements

- Windows 10 or 11 (64-bit)
- Administrator rights. SamaLcd asks for them itself; they're needed to restart the screens' USB device after sleep and to read some sensors.
- **For CPU temperature and motherboard fans:** the [PawnIO](https://pawnio.eu/) driver, which
  [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) uses. It's
  often installed already if you use LibreHardwareMonitor, FanControl or similar tools.
- **For your own video backgrounds:** `ffmpeg.exe`, either on your `PATH` or the copy that comes with SAMA
  (SamaLcd finds it automatically). Imported SAMA video themes work without it.
- **To import SAMA themes:** SAMA still installed (SamaLcd reads its theme folder), and .NET Framework 4.7.2,
  which is part of Windows 10/11.

## Installation

1. **Build it** (see [Building](#building-and-development)) or download a release, if one is published.
2. **Close SAMA completely** (right-click its tray icon → Exit). Only one program can talk to the screens at a time.
3. Start `SamaLcd.exe`. It appears in the tray and the screens switch over within a few seconds.
4. In the tray menu:
   - **Disable SAMA autostart**, if shown, so SAMA doesn't grab the screens at the next boot
   - **Start with Windows**
   - **Import SAMA themes**, if you want your old themes
5. Pick a theme for each screen under the screen's **Theme** submenu. Two demo themes are included.

You don't need to uninstall SAMA. Keeping it installed lets you import its themes, and SamaLcd uses
its `ffmpeg.exe` if you don't have your own.

## Using SamaLcd

Right-click the tray icon:

| Menu item | What it does |
|---|---|
| **AIO / Case ›** | Per screen: clock, image or theme; brightness; rotation; **Background** override; **Flip video 180°**; screen on/off |
| **Theme editor…** | Opens the visual editor |
| **Settings…** | Weather location and units |
| **Import SAMA themes** | Converts all of SAMA's themes for your screens |
| **Reset screens** | Soft-restarts both screens (rarely needed) |
| **Turn off with monitors** | Blank the screens when Windows turns the monitors off |
| **Start with Windows** | Logon task with highest privileges (no UAC prompt) |

Hover over the tray icon to see each screen's status, for example "connected", "uploading video 40%" or "sleeping".

**Weather:** open **Settings…**, search for your city, pick it, and choose °C or °F. Only your chosen
place's rounded coordinates are sent to [Open-Meteo](https://open-meteo.com/).

**FPS:** add a value with source **Games → FPS**. It reads Windows' own frame-present events (like
PresentMon), so it works for DirectX 9–12 games without RivaTuner and without hooking into the game. It
shows "--" when no game is in front.

## The theme editor

![Theme editor with the AIO demo theme](docs/images/editor-aio.png)

- **Live canvas:** the theme drawn by the same renderer the screens use, with real sensor values and
  playing background videos. AIO themes show a round guide for the visible area.
- **Drag to move, corner handles to resize.** Arrow keys nudge (Shift = 10 px).
- **Snapping** to the screen edges and center and to other elements, with guide lines (hold Alt to drag freely).
- **Multi-select** with Ctrl+click or Ctrl+A, then **align** (left/center/right/top/middle/bottom) or **space evenly**.
- **Groups:** put layers in folders (📁 or `Ctrl+G`). Folders collapse in the layer list. Clicking a member on the
  canvas selects the whole group, so it moves as one, and a double-click picks a single member. Double-click a folder to rename it;
  `Ctrl+Shift+G` ungroups.
- **Lock** layers (🔒 or `L`) so they can't be clicked or moved on the canvas, which is handy for backgrounds and frames.
  Locked layers can still be selected in the layer list to edit their properties.
- **Images and GIFs:** Fit / Fill / Stretch / 1:1 / Center buttons and an aspect-ratio lock.
- **Properties panel** for everything: fonts (in px or pt), a **color picker with opacity**, data source and format, ranges, outlines, gradients.
- **Background:** color, image (with Stretch/Fill/Fit) or video, set from the toolbar.
- **Undo/redo**, Save / Save as, and **Apply to screen**. Saving updates any screen showing the theme right away.

Shortcuts: `Ctrl+S` save · `Ctrl+Z`/`Ctrl+Y` undo/redo · `Ctrl+D` duplicate · `Ctrl+A` select all ·
`Del` delete · `Esc` deselect · `Ctrl+G` group · `Ctrl+Shift+G` ungroup · `L` lock.

## Theme scripts

A theme can include a `script.js` that animates it while it's shown: blinking lights, elements that
appear and disappear, moving bars, text computed from the date or sensors (a Star Trek stardate, say).
Click **Edit script** in the editor to create one from a commented starter. It opens in VS Code if
installed, otherwise Notepad. Saving the file updates the editor canvas and the screens within a couple of seconds.

```js
// blink the layer named "Status light" every 2 seconds
let on = true;
every(2000, () => {
  on = !on;
  el("Status light").fillColor = on ? "#FF9900" : "#663D00";
});

// red header when the GPU runs hot
every(1000, () => {
  el("Header bar").fillColor = sensor("GPUTEMP") > 80 ? "#CC3333" : "#9999FF";
});
```

| Function | What it does |
|---|---|
| `el("Layer name")` | An element by its layer name. Properties as in the editor: `text`, `x`, `y`, `hidden`, `opacity`, `rotation`, `fillColor`, `strokeColor`, `color`, `font.color`, `font.size`… |
| `group("Top")` | All elements in an editor group, e.g. `for (const e of group("Top")) e.hidden = true;` |
| `reset(el("X"))` / `reset(el("X"), "fillColor")` | Put a layer, or one property (`"font.color"` works too), back the way it is in the editor. Also takes a layer name or `group("Top")`. |
| `resetAll()` | Put every layer back the way it is in the editor |
| `every(ms, fn)` / `after(ms, fn)` | Run a function repeatedly / once (minimum 33 ms) |
| `sensor("CPUTEMP")` / `sensorText("CPUTEMP")` | A sensor's value / formatted text (any data source key) |
| `log("message")` | Write to `log.txt` |

**Text grids** (the editor's **+ Grid** layer) draw a whole table or LCARS-style number panel as one
layer: one line of text per row, cells separated by spaces. Columns line up automatically. Typing
`{CPULOAD}`, `{GPUTEMP}` or any other data source key in a cell shows that live value. **Highlight rows**
(e.g. `4-6, 9`) colors whole rows without a script. Scripts get extra functions on a grid (rows and
columns are numbered from 1):

| Grid function | What it does |
|---|---|
| `g.setRowColor(row, color)` | Color a whole row. `"#00000000"` hides it but keeps its space; `null` restores it. |
| `g.setCellColor(row, col, color)` | Color one cell |
| `g.setCell(row, col, value)` / `g.getCell(row, col)` | Change or read one cell |
| `g.scramble(count)` | New random digits in that many cells, keeping their length |
| `g.clearColors()`, `g.rows`, `g.columns` | Reset script colors; the grid's size |

```js
// highlight the next row every 1.5 s, scramble some numbers, show real CPU usage in the corner
const g = el("Text grid");
let row = 1;
every(1500, () => {
  g.setRowColor(row, null);
  row = row % g.rows + 1;
  g.setRowColor(row, "#FFFFFF");
  g.scramble(8);
  g.setCell(1, 1, sensor("CPULOAD")?.toFixed(0) ?? "--");
});
```

Scripts are JavaScript, run by [Jint](https://github.com/sebastienros/jint) in a **sandbox**: they can
only change the theme's elements and read sensors and the clock. They have no access to files, the
network or other programs, so a shared theme can't harm your PC. Each call is limited in time and
memory, and a broken script is stopped and logged (and shown in the editor's status bar) without
affecting the screens. Scripts change the theme only while it's displayed. `theme.json` is never modified.

Untick **Run script** in the editor to edit the plain layout without animations.

## Files and settings

Everything lives in `%APPDATA%\SamaLcd`:

| Path | Contents |
|---|---|
| `settings.json` | Per-screen choices, weather, sensor overrides, `FfmpegPath` |
| `themes\` | Your themes (one folder each). Demo themes are copied here on first start. |
| `cache\` | Converted videos. Cleaned automatically (unused for 30 days or over 2 GB). |
| `log.txt` | Connection, error and recovery log |
| `sensors.txt` | Every sensor found on your PC, useful for `SensorOverrides` |

**Sensor overrides:** if a fan or pump shows the wrong value, look up the right sensor's identifier in
`sensors.txt` and map it in `settings.json`:

```json
"SensorOverrides": { "WATERPUMP": "/lpc/nct6797d/0/fan/0" }
```

**Storage on the screens:** each screen keeps at most 4 of SamaLcd's videos (`samalcd_slot0–3.mp4`).
New videos replace the least recently used one.

## Troubleshooting

| Symptom | Fix |
|---|---|
| Screen status says "not connected" or "error, retrying" | Make sure SAMA isn't running (Task Manager → `SAMA.exe`). Then use **Reset screens**. |
| CPU temperature shows 0 or `--` | Install PawnIO (see [Requirements](#requirements)), and make sure SamaLcd runs as administrator. |
| A fan or pump reads the wrong value | See **Sensor overrides** above. |
| Video background shows only black | Check `log.txt` for "video problem". Your own videos need ffmpeg. |
| Screens stay dark after waking | Wait 10–20 s while the USB device is restarted; `log.txt` shows "recovering USB device". |

When reporting a problem, include `log.txt` and, for sensor issues, `sensors.txt`.

## How it works

The screens are USB "gadget" serial devices running Linux. SamaLcd talks to them with the same
protocol as SAMA's software, which was worked out by observing the traffic between SAMA and the
screens:

- 250-byte command packets (handshake, brightness, settings, play video, file upload…)
- full frames as raw BGRA, then **delta frames** that carry only changed pixel runs
- 3-byte packed pixels with a visibility mask (AIO) or 4-byte BGRA (case) for overlays on top of a video playing on the screen

Details, including the recovery tricks for the screens' quirks, are in [NOTES.md](NOTES.md). No code
from SAMA's software is included.

## Building and development

Requirements: **.NET 10 SDK** (and the .NET Framework 4.7.2 targeting pack, restored automatically
via NuGet, for the theme exporter).

```powershell
# build and publish to dist\SamaLcd
powershell -ExecutionPolicy Bypass -File tools\publish.ps1
```

If SamaLcd is running, `publish.ps1` stages the build in `dist\SamaLcd-update`. The running app notices
it within ~15 seconds, installs it and restarts itself.

| Project | Purpose |
|---|---|
| `src/SamaLcd.Core` | Screen protocol, frame encoders, device discovery, USB recovery |
| `src/SamaLcd.Themes` | Theme model, SkiaSharp renderer, sensors, weather, FPS, SAMA theme importer |
| `src/SamaLcd.App` | Tray app, power handling, video preparation, settings, theme editor |
| `src/SamaLcd.Cli` | `samalcd` test tool: `list`, `image`, `bright`, `clock`, `render`, `import` |
| `src/TurthemeExport` | .NET Framework helper that reads SAMA's `.turtheme` files |
| `SamaSpy` | Development tool that logs SAMA's traffic to the screens |

## Credits

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor): hardware sensors
- [SkiaSharp](https://github.com/mono/SkiaSharp): rendering
- [TraceEvent](https://github.com/microsoft/perfview): ETW for the FPS counter
- [Jint](https://github.com/sebastienros/jint): sandboxed JavaScript for theme scripts
- [Open-Meteo](https://open-meteo.com/): weather data
- [Harmony](https://github.com/pardeike/Harmony): used by the SamaSpy development tool

## License

MIT License
