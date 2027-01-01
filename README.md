# Simple Recorder

Records one monitor, or one game or window, with desktop audio on track 1 and a chosen microphone on track 2 (or the other way round).

Made for PCs with two graphics cards, where the monitors are plugged into the weaker one to keep the stronger one's memory free for games.
You choose which GPU captures, the resolution, frame rate, encoder (NVIDIA, AMD or CPU; H.264, HEVC or AV1) and its settings.

## Install

1. Install [FFmpeg](https://ffmpeg.org) if you don't have it: `winget install Gyan.FFmpeg`
2. Download and run `SimpleRecorder-Setup.exe` from the [latest release](https://github.com/aidanmocke/simple-recorder/releases/latest).

Needs 64-bit Windows 11. The installer isn't signed, so Windows may warn about an unknown publisher.

## Build and use

Needs the .NET 10 SDK, and FFmpeg on PATH to record.

- Build: `dotnet publish -c Release -o app`, then run `app\SimpleRecorder.exe`.
- Installer (optional, needs Inno Setup 6): `ISCC.exe installer\SimpleRecorder.iss` makes `SimpleRecorder-Setup.exe`, for one user, without administrator rights.
  It fails in a very deep folder (260 character limit): build from a short path. The icon comes from `installer\make_icon.py`.
- "Edit quick setups…" saves the current picture, encoder and file type settings to a quick setup button.
- "Recording sign" is a small light and timer in a corner of the recorded monitor. Windows keeps it out of the recording (`SetWindowDisplayAffinity`).
  A game in exclusive full screen can hide it; borderless is fine.
- Settings: `%APPDATA%\SimpleRecorder\settings.json`.
- Command line: `SimpleRecorder.exe --list`, or `SimpleRecorder.exe --record settings.json 30`.

## How it works

`ScreenCapture` grabs the monitor with Windows Graphics Capture on the chosen GPU, and scales and converts it to NV12 there.
`RecordingSession` keeps the steady frame clock and feeds ffmpeg three pipes: video, desktop audio, microphone.
`Audio` places sound on that same clock by its timestamps. Recordings are MKV (they survive a crash); MP4 is made on stop.

## Measurements (Ryzen 9950X graphics + RTX 5080, both monitors on the AMD chip, 2026-12-31)

Three alternating 10 s runs on the SDR monitor, with other programs running:

| 4K60, AMD HEVC encoder | RTX memory | AMD chip load | New pictures |
|---|---|---|---|
| Captured on the RTX (Automatic) | about 220 MB | about 44% | 1560 of 1807 |
| Captured on the AMD chip | 0 MB | about 87% | 1364 of 1806 |

NVENC HEVC at 4K60 uses about 780 MB. On the HDR monitor the AMD chip managed only 129 new pictures of 358, the RTX 343 of 363.

- Recording one window (Windows Graphics Capture, no injection) is for leaving other things out of the picture, not for speed. A 4K60 test game
  full screen on the SDR monitor, AV1 NVENC: AMD chip 38–43% and 297–299 of 302 new pictures as a monitor, 61–77% and 211–276 as a window; RTX the same.
- "Higher quality" (two-pass, look-ahead, B-frames, adaptive quantisation, p5) raised NVENC load from about 40% to 53% at 4K60 AV1.
- `VideoUsage.OptimalQuality` overloads the AMD chip; `OptimalSpeed` gives the same colours.
- An HDR monitor must be captured as 16-bit float. As 8-bit, Windows ignores the SDR brightness setting and mid-tones come out far too bright.
- Encoder top speed at 4K: AMD HEVC about 89 fps, NVENC HEVC about 127 fps.

## License

[MIT](LICENSE). The libraries it uses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
