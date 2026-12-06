# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - Unreleased

First public release of SubFloat — live bilingual captions on Windows, Vietnamese-first and offline by default.

### Added

- **Audio capture:** system audio (WASAPI loopback with default-device switch resilience), microphone input with level
  meter, and per-application process loopback (Windows 10 version 2004 / build 19041 or newer, excluding SubFloat
  itself).
- **Streaming speech recognition:** offline `whisper.cpp` integration via `Whisper.net` with energy VAD, windowed
  short-context scaling, word-gap continuous-speech commits, monotonic LocalAgreement-2 stabilization, boundary
  deduplication, hallucination filtering, sustained RTF auto-downgrade to faster installed models, native heap release on
  unload, and optional experimental Vulkan GPU acceleration with isolated child-process probing and automatic CPU
  fallback.
- **Offline neural translation:** Helsinki-NLP Opus-MT models via CTranslate2 (`int8`) supporting direct `en <-> vi`
  and `ja`/`ko`/`zh` pivoted through `en`, with repetition/degeneration guards, LRU caching, custom glossary support,
  and on-demand load/unload lifecycle.
- **Optional remote translation:** OpenAI-compatible `/chat/completions` adapter enforcing HTTPS for public
  (non-private) hosts, explicit one-time consent dialog with persistent remote indicator for non-loopback hosts,
  connection testing, and Windows DPAPI (CurrentUser) encryption for API keys.
- **Floating bilingual WPF overlay:** always-on-top click-through locked mode without focus theft, unlocked drag/resize
  with 8 px magnetic snap, per-monitor placement (Per-Monitor-V2 DPI), Dual / Source-only / Translation-only modes,
  bundled Be Vietnam Pro typeface with full Vietnamese diacritic coverage and CJK fallback, forced text outline below
  70% plate opacity, and Dark, Light, and High-Contrast themes with reduced-motion support.
- **System tray and global hotkeys:** shape-differentiated tray status icons, tray menu, and rebindable
  global hotkeys (`Ctrl+Alt+C`, `Ctrl+Alt+L`, `Ctrl+Alt+M`, `Ctrl+Alt+P`) with conflict detection.
- **Lazy startup loading:** WPF-UI theme and control dictionaries, tray context menu resources, and speech-runtime
  setup are deferred until first window display, menu open, or caption start to keep tray-only idle memory low.
- **First-run setup and model manager:** one-click Vietnamese/English switching, license acceptance gate, resumable
  HTTPS downloads with progress/ETA and SHA-256 verification, and progressive caption startup.
- **Local history and export:** crash-safe disk-backed JSONL session storage with configurable retention (default 30
  days), live search, delete/delete-all confirmations, history-off switch, and `.srt`, `.vtt`, and `.txt` export
  (Bilingual, Translation-only, and Source-only).
- **Windows packaging and verification:** self-contained `win-x64` per-user `Setup.exe`, `Portable.zip` (with
  `portable.flag` isolation and `--data-dir` override), `SHA256SUMS.txt`, `--self-test`, and `THIRD_PARTY_NOTICES.md`.
- **Performance tooling:** `SubFloat.Bench` command-line benchmark measuring streaming latency, real-time factor, and
  memory footprint across synthetic speech fixtures, documented in `docs/PERF.md`.

[Unreleased]: https://github.com/hanphanr1/subfloat/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/hanphanr1/subfloat/releases/tag/v0.1.0
