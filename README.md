# SubFloat

Lightweight real-time subtitles and translation for any audio on Windows. Offline by default, low RAM.

[![CI Windows](https://github.com/hanphanr1/subfloat/actions/workflows/ci-windows.yml/badge.svg)](https://github.com/hanphanr1/subfloat/actions/workflows/ci-windows.yml)
[![CI Linux](https://github.com/hanphanr1/subfloat/actions/workflows/ci-linux.yml/badge.svg)](https://github.com/hanphanr1/subfloat/actions/workflows/ci-linux.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

> **Status:** SubFloat is a `v0.1` preview. Real Windows screenshots and recordings will be added alongside the `v0.1.0` release.

## Features

- **Audio capture:** system audio (WASAPI loopback), microphone, and per-application capture (Windows 10 2004+ / Windows 11).
- **Floating caption overlay:** always on top, click-through lock mode, drag / resize / snap, per-monitor placement, Dual / Source-only / Translation-only modes, customizable font (`Be Vietnam Pro` bundled), size and background opacity, with a text outline forced on at low opacity.
- **Offline speech recognition:** `whisper.cpp` via `Whisper.net`, with an optional Vulkan GPU backend that falls back to CPU.
- **Offline neural translation:** Helsinki-NLP Opus-MT models via CTranslate2 (`int8`).
- **Optional remote translation:** any OpenAI-compatible endpoint, with explicit one-time consent for non-loopback hosts and the API key stored with Windows DPAPI.
- **Vietnamese-first, bilingual:** Vietnamese and English UI, clean rendering of Vietnamese diacritics, and CJK font fallback.
- **Everyday controls:** system tray menu, customizable global hotkeys, and searchable local transcript history with `.txt`, `.srt` and `.vtt` export.

## Architecture

```mermaid
flowchart LR
    capture["WASAPI Loopback / Mic / Per-App Audio"] --> resample["16 kHz Mono Resampler"]
    resample --> vad["Energy VAD & Segmenter"]
    vad --> asr["Whisper.net ASR (CPU / Vulkan)"]
    asr --> presenter["Caption Presenter & Floating WPF Overlay"]
    asr --> local["Opus-MT CTranslate2 int8"]
    asr -.-> remote["OpenAI-Compatible Remote API (optional)"]
    local --> presenter
    remote -.-> presenter
    presenter -.-> history["History Store (local JSONL, optional)"]
```

## System requirements and measured performance

- **OS:** Windows 10 (build 19041 / version 2004 or newer for per-application capture) or Windows 11, x64.
- **Package size** (measured by the CI Windows packaging job for `0.1.0`): `SubFloat-<version>-win-x64-Setup.exe` ~96.3 MiB, `SubFloat-<version>-win-x64-Portable.zip` ~89.1 MiB.
- **Models** are downloaded on demand on first run. They are never committed to this repository or bundled in the installer.

Measured with `SubFloat.Bench` on a Linux KVM VPS (Intel Xeon, Skylake, 4 logical / 2 physical cores, CPU only), playing 6 speech fixtures (53.82 s of audio) at 1.00x real time:

| Configuration | First partial p50 / p95 | Final to translation p50 / p95 | Streaming RTF | RSS baseline / loaded / active peak | RSS after unload |
|---|---|---|---|---|---|
| `whisper-tiny`, source only | 630.2 / 771.8 ms | - | 0.740 | 45.3 / 132.8 / 383.0 MB | - |
| `whisper-tiny` + local `opus-mt-ct2` (`en->vi`, `int8`) | 647.2 / 795.8 ms | 435.7 / 674.8 ms | 0.758 | 45.4 / 224.3 / 329.6 MB | 78.6 MB |
| `whisper-base`, source only | 921.8 / 1041.2 ms | - | 0.952 | - / - / 442.1 MB | - |

Windows desktop idle RAM and GPU (Vulkan) latency have not been measured on physical Windows hardware yet. Method, hardware details and full verbatim runs are in [docs/PERF.md](docs/PERF.md).

## Install

Pre-built packages will be published on the [GitHub Releases](https://github.com/hanphanr1/subfloat/releases) page starting with `v0.1.0`: a per-user `Setup.exe`, a `Portable.zip`, and `SHA256SUMS.txt`. No public release has been published yet.

- **Windows SmartScreen:** early releases are not code-signed, so Windows Defender SmartScreen may show a warning. Choose **More info -> Run anyway** to continue, and verify the download against `SHA256SUMS.txt` first (for example with `Get-FileHash <file> -Algorithm SHA256` in PowerShell).
- **Portable mode:** the portable zip ships a `portable.flag` file next to `SubFloat.exe`, which keeps settings, models, history and logs under `.\data\` beside the executable. Any install can also be started with `--data-dir <folder>` to choose the data folder.

## Quick start

1. Launch SubFloat and pick the UI language (Vietnamese or English).
2. In Setup, choose and download a speech model, plus an optional translation pack.
3. Start captions and play any audio or video.
4. Use the tray icon or the hotkeys below to show, lock, or switch the caption mode.

## Hotkeys

| Default | Action |
|---|---|
| `Ctrl+Alt+C` | Show / hide the caption overlay |
| `Ctrl+Alt+L` | Lock / unlock the overlay (click-through toggle) |
| `Ctrl+Alt+M` | Cycle display mode (Dual / Source / Translation) |
| `Ctrl+Alt+P` | Pause / resume live capture |

All hotkeys can be changed in **Settings -> Hotkeys**.

## Privacy

- **Offline by default:** speech recognition and local Opus-MT translation run on your device. SubFloat makes no network calls at startup; the network is used only when you download a model or enable a remote endpoint.
- **No telemetry:** no analytics and no automatic crash uploads.
- **Transcripts stay local:** transcript text is excluded from log files and crash reports unless you explicitly turn on transcript logging for a bug report. Transcript history is stored only on your PC (30-day retention by default) and can be turned off in Settings.
- **Remote translation is opt-in:** the OpenAI-compatible endpoint is disabled by default, requires explicit one-time consent for non-loopback hosts, shows an active-remote indicator in the tray tooltip and UI, and keeps the API key encrypted with Windows DPAPI (never in `settings.json` or logs).

## Models and licenses

Model files are listed with pinned revisions, sizes and SHA-256 hashes in [`catalog.json`](src/SubFloat.Core/Catalog/catalog.json) and are verified after download. Translation packs are hosted on the [subfloat-models](https://github.com/hanphanr1/subfloat-models) mirror.

| Model | Role | Download size | License |
|---|---|---:|---|
| `whisper-tiny` | Speech recognition | 74.1 MiB | MIT |
| `whisper-base` | Speech recognition | 141.1 MiB | MIT |
| `whisper-small-q5_1` (default) | Speech recognition | 181.3 MiB | MIT |
| `whisper-small-q8_0` | Speech recognition | 252.2 MiB | MIT |
| `whisper-small` | Speech recognition | 465.0 MiB | MIT |
| `whisper-large-v3-turbo-q5` | Speech recognition | 547.4 MiB | MIT |
| `opus-mt-en-vi` (default) | Translation, CTranslate2 `int8` | 72.7 MiB | Apache-2.0 |
| `opus-mt-vi-en` | Translation, CTranslate2 `int8` | 72.7 MiB | Apache-2.0 |
| `opus-mt-ja-en` | Translation, CTranslate2 `int8` | 76.4 MiB | Apache-2.0 |
| `opus-mt-ko-en` | Translation, CTranslate2 `int8` | 78.8 MiB | Apache-2.0 |
| `opus-mt-zh-en` | Translation, CTranslate2 `int8` | 78.7 MiB | CC BY 4.0 |

- Whisper GGML models (converted by `whisper.cpp`): MIT License.
- Opus-MT packs (Language Technology Research Group, University of Helsinki), converted to CTranslate2 and quantized to `int8`: Apache-2.0, except `opus-mt-zh-en` (CC BY 4.0).
- Bundled caption font `Be Vietnam Pro`: SIL Open Font License 1.1.

Full attributions and license texts are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Build from source

**Prerequisites**

- .NET 10 SDK (version pinned in [`global.json`](global.json)).
- Optional: CMake and a C++ toolchain to build the local translator library in [`native/subfloat-ct2`](native/subfloat-ct2/CMakeLists.txt), or use the binary built by the `Native CT2` workflow.
- Windows packaging (`Publish`, `Pack`) needs PowerShell 7.

**Windows** (full solution, including the WPF app):

```powershell
./build.ps1 -Task Build
./build.ps1 -Task Test
./build.ps1 -Task Publish
./build.ps1 -Task Pack
./build.ps1 -Task Bench
```

**Linux** (core, engines, tests and benchmark via `SubFloat.Linux.slnf`):

```bash
make build
make test
make lint
make bench
```

## Known limitations

- `v0.1` preview: real-time streaming latency and coverage, and overlay translation routing, are still being refined before the `v0.1.0` release.
- Early Windows installers and zips are not code-signed, so Windows Defender SmartScreen shows a warning.
- The always-on-top overlay works over windowed and borderless fullscreen apps, not over exclusive fullscreen DirectX / Vulkan games.
- Vulkan GPU acceleration is experimental and depends on driver support.
- Per-application audio capture requires Windows 10 version 2004 (build 19041) or newer.
- Physical Windows desktop idle RAM and GPU latency have not been benchmarked yet; current numbers come from Linux CPU runs of `SubFloat.Bench`.
- The compact offline Opus-MT models trade some translation nuance for a small footprint and speed.

## Roadmap

- `v0.1.0` release with installer and portable zip, plus real-time latency and overlay polish.
- Benchmarks on physical Windows desktops, including Vulkan GPU.
- Additional offline language pairs.
- Code-signed releases.

## License and acknowledgements

SubFloat is released under the [MIT License](LICENSE).

It builds on `whisper.cpp` and `Whisper.net`, CTranslate2, Helsinki-NLP Opus-MT, WPF-UI, NAudio, H.NotifyIcon, Velopack and the Be Vietnam Pro typeface. Synthetic test fixtures use voices derived from the VAIS-1000 and Hi-Fi TTS datasets. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the complete list.
