# SAMA AIO / Case display — reverse engineering notes

## Project layout (SamaLcd)
- `src/SamaLcd.Core` — protocol, encoders, device session, discovery, USB recovery.
- `src/SamaLcd.Themes` — theme model (JSON), SkiaSharp renderer, sensors (LibreHardwareMonitor), SAMA importer.
- `src/SamaLcd.App` — tray app (workers, power handling, video prep, autostart, self-update) + `Editor/`.
- `src/SamaLcd.Cli` — `samalcd list|image|bright|clock|render|import` test tool.
- `src/TurthemeExport` — .NET Framework dumper for .turtheme (bundled in dist\SamaLcd\tools).
- `tools/publish.ps1` — build to dist\SamaLcd (or stage dist\SamaLcd-update while running → self-update).
- User data: `%APPDATA%\SamaLcd` (settings.json, themes\, cache\, log.txt, sensors.txt).

## Hardware
| Device | USB ID | COM (this PC) | Handshake reply | Resolution | Delta pixel format |
|---|---|---|---|---|---|
| AIO pump LCD (2.1" round) | `1D6B:0121` MI_00 (CDC) | COM4 | `chs_5inch.dev1_rom1.89` | 480x480 | 3-byte packed |
| Case LCD (8") | `1D6B:A080` | COM6 | `chs_8inch.dev1_rom1.90` | 800x1280 (portrait) | 4-byte BGRA |
| Helper MCUs (CH552) | `1A86:CA21` | COM3, COM5 | — (not used by SAMA in capture) | | |

Each display sits behind its own `1A40:0101` hub. The 1D6B devices are Linux boards (USB gadget serial)
that store and play media locally. Storage roots: AIO `/mnt/SDCARD/`, case `/mnt/UDISK/`.

## Software
- `C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2\SAMA.exe` = TURZX `UsbMonitorL` v3.1, .NET Fx 4.7.2 x64 WPF.
  Requires admin (refuses to start otherwise).
- Dotfuscator: renamed symbols (CJK names), control-flow flattening, string encryption.
  - `tools/decstr.py <src> <dst>` decodes `品.b(str, key)` calls in an ilspycmd project.
  - `tools/clean.py file.cs [from to]` collapses control-flow noise for reading.
- Per-device config: `config\config_<pnpId>.data` (BinaryFormatter `UsbMonitorL.AppConfig`).
- `SamaSpy/` = launcher that runs SAMA in an AppDomain with Harmony hooks on
  `RJCP.IO.Ports.SerialPortStream` and logs all traffic to `bin/SamaSpy/captures/`.
  `tools/analyze.py cap.bin` summarizes a capture.

## Serial framing
- 115200 8N1, DTR=1, RTS=1 (USB CDC; baud is nominal).
- Command packet: exactly 250 bytes, zero padded:
  `[cmd, 0xEF, 0x69, len(4, BE), flag, 0, 0, payload@10...]`
- Bulk data follows as 250-byte writes, each = **249 data bytes + 1 pad byte** (last write zero padded).
  Exception: file upload after `create_success` — verify chunking (looks the same).
- Replies: a single read (≤1024/10240 bytes) of NUL-terminated UTF-8 text.

## Commands (observed in capture)
| cmd | payload | reply | meaning |
|---|---|---|---|
| 1 | `C5` (+`D3`) | `chs_8inch.dev1_rom1.90` | handshake / identify |
| 121 | `00` | — | stop rendering (sent before 150) |
| 150 | `00` | `media_stop` | stop media playback |
| 129 | `02` | — | case only — orientation? (sent every init on COM6) |
| 123 | brightness byte | — | set brightness (0 = off). Seen 0x01..0xFF |
| 125 | `[bright, startMode, 0, imgFlip, sleepDelay]` | — | persist config |
| 134 | `00` + one 250-byte block of `0x2C` | — | enter image/sequence mode (?) |
| 135 | `00` | — | sent when SAMA leaves a device page / before re-init (release?) |
| 200 | len = w*h*4 | `full_png_sucess` | full frame, raw BGRA, sent twice |
| 202 | len = w*h*4 | `seq_png_init_sucess` | full overlay frame while a video plays |
| 204 | len, payload `[seq u32 BE, 0,0,0,0]` | — | delta frame (run-encoded, see below) + `EF 69` |
| 207 | `00` | `needReSend:0\|renderCnt:0` | poll after each 204 (if needReSend:1 → resend) |
| 208 | len | — | overlay delta while video plays (encoder `孙.品(rgba,w,h)`) |
| 100 | `00` | `total-used-free-?-?-?` (KB) | storage info |
| 101 | dir path | `result:dir:file:a.mp4/b.mp4/` | list directory |
| 110 | file path | size as text, `0` if missing | file size / exists |
| 111 | file path | `create_success` | create file, then stream bytes; device answers `file_rev_done` |
| 120 | file path, flag=1 | `play_video_success` / `play_video_err` | play stored video (loop) |
| 130 | `00` | — | after upload; SAMA re-handshakes ~2 s later (sync/remount?) |
| 0, 7 | none | — | seen once each (keepalive?) |

## Delta frame encoding (cmd 204 / SAMA `孙.喔` and `孙.品`)
Compare previous and current BGRA frames pixel by pixel; emit runs of changed pixels:
- Run header: `pos` (pixel index, 3 bytes BE) + `count` (2 bytes BE), then `count` pixels.
- If `count == 1`: set bit 7 of the first pos byte and omit the count field.
- Pixel = 4 bytes BGRA (case/"88inch"-class devices) **or** 3 bytes packed (AIO):
  `a4 = A >> 4; b0 = (B & 0xFC) | (a4 >> 2); b1 = (G & 0xFC) | (a4 & 3); b2 = R`.
- Max run 65000. Stream terminated by `EF 69`. Unchanged frame → 8-byte payload `[seq,0]` only.
- SAMA sends one 204 + one 207 per device **every second** forever while a theme is shown.

## Overlay on top of a stored video (AIO capture)
- After `120` play: `134` + comma block, `123`, then `202` (full BGRA overlay, mostly transparent) and
  `208` = visibility mask of that frame (mask records + `EF 69`); device replies `seq_png_init_sucess`.
- Subsequent `204` deltas carry an extra mask section: header u32 #2 = mask byte length, mask appended
  after the delta runs (before `EF 69`). Mask = 5-byte `[pos u24][count u16]` runs of pixels with alpha > 15.
- Verified: our `encode_mask` matches SAMA byte-for-byte (12/12 frames).

## Overlay on video — 4-byte models (8" case), verified 2026-11-23
- After `120` play: `134` + comma block, `123`, then ordinary `200` full frames (BGRA with alpha) and
  plain `204` 4-byte deltas without mask. The screen alpha-blends over the video itself.
  Sending 202/208 (AIO style) makes it answer `needReSend:1` forever and eventually stop reading
  (write timeouts, ERROR_SEM_TIMEOUT 121) until the USB device is restarted.
- `renderCnt` in the 207 reply = video frames rendered; climbs ~fps while a video plays.
- `125` config byte 3 = imgFlip: the screen rotates stored videos 180°. SAMA always sets 1 for the case;
  SAMA's case videos are encoded for it. UI frames are NOT affected by imgFlip.
- Uploads must be written one 250-byte chunk per write (separate USB transfers); the 8" firmware
  miscounts coalesced chunks (stored file grew by exactly N*249 bytes).
- SAMA video themes contain a full-screen opaque snapshot image (first GraphImage) that SAMA does not
  draw while the video plays; the importer hides it.

## Device profiles (SAMA `Version.cs`)
- 4-byte BGRA deltas for names `8inch`, `4inch`, `68inch`, `88inch`, `113inch`; others use 3-byte packed.
- `1D6B:0121` = "21/28inch" 480x480 round (handshake says `chs_5inch.dev1`, SAMA special-cases it).
- `1D6B:A080` = "8inch" 800x1280; mounted landscape in this case → frame (x,y) = landscape(1279-y, x),
  i.e. rotate landscape art 90° counter-clockwise. SAMA also sends `129 [02]` and imgFlip=1 for it.
- Live test (2026-11-23): colors correct on both (BGRA), deltas accepted, no resend requests.

## Stuck states and recovery (verified 2026-11-23)
- Device can get into a state where cmd 204 deltas are acked (`needReSend:0`) but never drawn; full
  frames still show. `130` (soft restart of the on-device service; COM port drops ~1-2 s) fixes it.
  SamaLcd sends 130 on every connect.
- After PC sleep/resume the USB CDC connection is stale: PnP says OK but opening the port fails with
  ERROR_GEN_FAILURE (31, "A device attached to the system is not functioning"). Fix: restart the USB
  device node (`pnputil /restart-device "USB\VID_1D6B&PID_A080\..."`; for 0121 the composite parent).
  Needs admin. SAMA does `devcon restart "@*VID_xxxx&PID_xxxx\*"` — this is why SAMA requires admin, and
  its failure is the "displays don't turn off after the first sleep" bug.
- SamaLcd (tray app, phase 2) passed two sleep/wake cycles: blank on suspend, recover + reconnect on resume.

## SAMA theme format (.turtheme) and import rules
- BinaryFormatter graph of `UsbMonitorL.Theme` (needs SAMA.exe loaded; .NET Framework only).
  `src/TurthemeExport` dumps to theme.raw.json + PNGs (`--preview` renders with SAMA's own draw code).
- `SamaLcd.Themes.SamaImporter` maps to SamaLcd themes. Rules verified against SAMA previews:
  text px = pt*4/3, GDI+ pad em/6, align index 0/1/2 around posX; arcs: rect(posX,posY,d,d) is the pen
  centerline, start = startPer*3.6° from 12 o'clock, solid pen only, blocks 15°+4° gap on fill only;
  bars: direction 0-3, vertical swaps w/h, gradient across, 20 segments; needles: translate(center),
  rotate(angle ± (rate-offset)*endAngle), image at (posX,posY) relative to pivot.
- SAMA's video folder (`video\<res>\`) already holds panel-encoded videos (case: 800x1280 portrait,
  H.264 24fps no B-frames) → imported as `backgroundVideoPanelNative`.
- SAMA's units are only shown when `ShowUnit`; many themes place unit glyphs as separate static text.

## Sensors (this PC, LibreHardwareMonitor 0.9.6 + PawnIO, elevated)
- Ryzen 7 3700X: temp "Core (Tctl/Tdie)", clocks "Core #n" (not "Effective").
- MSI MPG X570 GAMING EDGE WIFI, Nuvoton NCT6797D: Fan #1 = PUMP_FAN, Fan #2 = CPU_FAN, #3+ = SYS_FAN.
- Network: skip filter-driver pseudo adapters (names with Filter/QoS/Kernel Debugger).
- **Do not poll storage every second.** LHM storage updates (SMART) once a second made the Seagate
  HDDs (ST1000DM003 / ST4000DM004) seek+park audibly every ~2.5 s ("brr-tick"). Storage hardware is
  now updated every 5 min, drive-letter free space every 1 min (SensorHub.StorageInterval / DriveSpaceInterval).

## Load / FPS / weather sources (verified 2026-11-24)
- CPU usage = `\Processor Information(_Total)\% Processor Utility` (what Task Manager shows; LHM's
  "CPU Total" reads far lower).
- GPU usage = `\GPU Engine(*)\Utilization Percentage` read in bulk (ReadCategory), raw deltas per
  instance, summed per (luid, engtype), max engtype — Task Manager's method. LHM's D3D sensors stayed
  near 0 while a game ran the 3D engine at ~88%.
- FPS = ETW session "SamaLcd-FPS" (TraceEvent): DXGI 42, D3D9 1, DxgKrnl 184/215/168/252 (ID-filtered).
  Per process FPS = max count among sources over a 2 s window lagged 1.2 s, using event timestamps
  (ETW delivers in ~1 s batches). Foreground window's process; shell processes ignored.
- Weather = Open-Meteo forecast + geocoding (no key), 20 min refresh, values kept on failure.

## Video player robustness
- The screens' video player degrades with frequent loop restarts (0.4 s clip died after ~2 min) and the
  AIO can hang entirely after hours of playback. Mitigations: clips < 10 s are repeated to ~30 s
  (VideoPrep), watchdog on renderCnt (restart playback; full restart if the screen doesn't answer),
  device errors never mark a video "failed".

## Sleep behaviour (Monitor.cs PowerModeChanged handler)
- Suspend: `restartBySleep = true; SetBrightness(0)` (cmd 123, 0) for each monitor.
- Resume: `restartBySleep = true; SetBrightness(appConfig.Brightness)`.
- Resume log is level-0 (not written to debug.log), so only Suspend shows in the log.
