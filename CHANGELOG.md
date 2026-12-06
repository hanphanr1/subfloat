# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

Planned for the first public release, `v0.1.0`.

### Added

- Audio capture from system audio (WASAPI loopback), microphone, and individual applications (Windows 10 2004+).
- Streaming speech recognition with Whisper.net, on CPU with an optional Vulkan GPU backend.
- Local offline translation with Opus-MT models (CTranslate2 `int8`) and an optional OpenAI-compatible remote
  translation endpoint with explicit consent for non-loopback hosts.
- Windows DPAPI secret store for the remote endpoint API key.
- Floating, always-on-top WPF caption overlay with click-through lock, drag / resize / snap, per-monitor placement,
  Dual / Source-only / Translation-only modes, the bundled Be Vietnam Pro font, and dark, light and high-contrast themes.
- System tray menu and customizable global hotkeys.
- Model manager and first-run setup with SHA-256 verified downloads.
- Searchable local transcript history with `.txt`, `.srt` and `.vtt` export.
- Windows packaging: per-user `Setup.exe`, `Portable.zip` and `SHA256SUMS.txt`.
- `SubFloat.Bench` command-line benchmark for latency, real-time factor and memory.

[Unreleased]: https://github.com/hanphanr1/subfloat/commits/main
