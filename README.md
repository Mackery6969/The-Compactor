# The Compactor

[![CI](https://github.com/Mackery6969/The-Compactor/actions/workflows/ci.yml/badge.svg)](https://github.com/Mackery6969/The-Compactor/actions/workflows/ci.yml)

Shrink any video, of any length, to a target file size while keeping as much quality as possible.
It works like 8mb.video, but locally: nothing gets uploaded, there are no length limits, and you can
run whole folders through it. ffmpeg does the encoding; The Compactor decides how to spend the bytes.

![The Compactor](docs/screenshot.png)

## Quick start

1. You need **ffmpeg** (`winget install Gyan.FFmpeg`, or put `ffmpeg.exe` + `ffprobe.exe` next to the app)
   and the **.NET 10 Desktop Runtime** (already there if you have the .NET 10 SDK).
2. Build it: `.\build.ps1` → `dist\TheCompactor.exe` (the app) and `dist\compactor.exe` (command line).
3. Optional: `.\install-shortcuts.ps1` adds it to the right-click **Send to** menu and the Start menu.

Drop videos or folders on the window, pick a size, press **Compress**. Results are saved next to the
original as `name_8MB.mp4` unless you choose an output folder. Settings are remembered.

## Options

| Option | What it does |
|---|---|
| **Target size** | 8 / 10 / 25 / 50 / 100 / 500 MB presets or any custom number. 1 MB = 1,000,000 bytes, so files also fit limits that count 1 MB as 1,048,576 bytes. |
| **Flexible size** ("If that would hurt quality, allow up to … MB") | Aim for the target, but if hitting it would drop below the quality you pick, let the file grow just enough to keep that quality, never past the max. Example: target 100 MB, max 500 MB, *Good quality*. A short clip stays ~100 MB; a long, busy one might end up at 340 MB. |
| **Quality floor** | *Decent* = at least 720p with light artifacts · *Good* = at least 1080p, clean · *High* = full resolution, near-transparent. (Never upscales: a 720p source stays 720p.) |
| **Encoder** | **H.264** plays everywhere (Discord embeds, phones, old PCs). **H.265** is ~30% more efficient but needs newer devices. **AV1** is the most efficient and slowest. |
| **Speed** | Fast / Balanced / Max quality: the encoder preset. Slower = slightly better quality at the same size. |
| **Use NVIDIA GPU** | NVENC is several times faster; it needs a bit more space for the same quality. H.264/H.265 only (AV1 on the GPU needs an RTX 40-series card). |
| **Resolution / Frame rate** | *Auto* picks them for you (see below), or you can force them. |
| **Audio** | Auto, or remove it entirely. |
| **Encode N at the same time** | Runs several videos in parallel; CPU threads are split between them. Most useful with lots of short clips or with the GPU encoder. |
| **Include subfolders** | When adding a folder, also take videos from its subfolders. With an output folder set, the folder structure is mirrored. Files this app made (`*_8MB.mp4`) are skipped. |

Right-click a finished row to show it in Explorer, play it, or compress it again with new settings.
Double-click a failed row to see why it failed.

## How it decides (the "tries its best" part)

1. **Analyze content.** A few 2-second samples get encoded at a fixed quality. Busy footage
   (games, sports, film grain) needs more bits than a talking head or a screen recording, so it
   gets treated accordingly.
2. **Split the budget.** Audio gets a share that grows as the budget shrinks, because bad sound is more
   annoying than soft video: AAC 128 kbps when there is room, down to Opus 8 kbps mono for
   hour-long videos at 8 MB. The MP4 container's own index (about 12 bytes per frame) is reserved up front;
   for long videos it really adds up.
3. **Pick resolution and frame rate.** It chooses the best-looking combination that still gets enough
   bits per pixel for the codec: for example 1080p → 720p rather than a blocky 1080p, and 60 → 30 fps
   (evenly, so motion stays smooth) when space is tight.
4. **Two-pass encode** to the exact bitrate (x264 / x265 / libaom), with adaptive quantization tuned to
   protect dark scenes from banding.
5. **Verify and retry.** The real file size is checked. If it's over, the bitrate is corrected and pass 2
   is re-run (pass 1 is reused). If the encoder physically can't go smaller, it steps down a resolution.
   If it came out well under, it spends the leftover space on quality.
6. **Don't waste space.** When the target is far more than the video needs, it encodes by quality
   instead, so the file comes out smaller than the target.

Also handled: phone videos with rotation flags, HDR (HLG/PQ) footage tone-mapped to normal colors,
odd frame rates and variable frame rate, 4K/high-fps sources (capped at 60 fps), stripping GPS/metadata,
files already under the target (skipped), and encodes stopping if the app is closed.

## Command line

```
compactor <video or folder> [more...] [options]

  -s, --size <MB>       Target size in MB (default 8)
  -m, --max <MB>        Flexible size: allow up to this much if the target would hurt quality
  -q, --floor <level>   decent | good | high (default good)
  -c, --codec <codec>   h264 | h265 | av1 (default h264)
      --speed <speed>   fast | balanced | quality (default balanced)
      --gpu             Use the NVIDIA GPU encoder
      --res <lines>     Force a resolution, e.g. 720
      --fps <mode>      auto | keep | 30 | 24
      --no-audio        Drop the audio track
  -j, --jobs <n>        Encode n videos at once
  -r, --recursive       Include subfolders
  -o, --out <path>      Output folder (or .mp4 file name for a single input)
```

```powershell
compactor clip.mp4
compactor "D:\Recordings" -r -s 100 -m 500 -q good -j 2 -o "D:\Compressed"
```

## Project layout

```
src/Compactor.Core      the engine: probing, planning, encoding, size verification
src/Compactor.App       Windows app (WinForms, dark theme)
src/Compactor.Cli       command-line tool
build.ps1               builds both into dist\  (-SelfContained to bundle .NET for other PCs)
tests/smoke-test.ps1    makes test videos, compresses them, checks sizes and playback
```

Run `.\tests\smoke-test.ps1` after `.\build.ps1` to check a build end to end (needs ffmpeg on PATH).

## CI and releases

Every push to `main` and every pull request is built and smoke-tested on Windows by GitHub Actions;
the exes are attached to the run. Dependabot opens weekly pull requests to keep the actions (and any
NuGet packages) up to date.

To publish a release, push a version tag:

```powershell
git tag v1.0.0
git push origin v1.0.0
```

That builds, tests and uploads two zips to a GitHub release: a small one that needs the .NET 10 Desktop
Runtime, and a standalone one that runs on any 64-bit Windows PC. A tag with a dash, like `v1.1.0-beta`,
becomes a pre-release.

## Sharing with friends

Send them the standalone zip from a release, or build it yourself with `.\build.ps1 -SelfContained`.
They also need ffmpeg: `winget install Gyan.FFmpeg`, or put `ffmpeg.exe` and `ffprobe.exe` in the same
folder as the app (or a `ffmpeg\` subfolder).
