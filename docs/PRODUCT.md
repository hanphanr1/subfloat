# SubFloat — Product Contract

SubFloat is a Windows tray application that listens to whatever the PC is playing, transcribes speech on-device, translates it live, and draws bilingual captions in an always-on-top, click-through overlay above any browser, media player, livestream, or borderless/windowed game.

It is Vietnamese-first, on-device by default, MIT-licensed, and distributed as a per-user installer (`Setup.exe`) and a portable zip that work without accounts, cloud keys, or administrator rights.

---

## 1. Who, job, and tone

### Primary users and jobs

| Who | Job | What "good" means |
|---|---|---|
| Vietnamese viewer of English, Japanese, Korean, or Chinese video, livestreams, and lectures | Understand speech as it happens, without waiting for someone to subtitle it | The Vietnamese line appears under the picture within a couple of seconds, stays readable on any background, and never blocks player controls (click-through) |
| Language learner | See the source line and the translation together | Dual mode with the muted source line above and the primary translation below; local history export (SRT, VTT, TXT) to review later |
| Viewer of content with no subtitles in their own language (Vietnamese audio to English/Japanese/Korean/Chinese, or same-language captions) | Read along for comprehension or accessibility | Source-only mode works with no translation model at all |
| Privacy-minded user | Keep all audio and text on the PC | The default path makes zero network calls after model download; any optional remote endpoint is opt-in, requires explicit consent, and is visibly indicated |

### Positioning

Existing options typically fall into one of four buckets: a local-file media player, an overlay with no Vietnamese interface, a Windows utility that requires a cloud key, or a wrapper around the operating system's built-in live captions.

SubFloat fills the gap between them:

- Vietnamese UI and Vietnamese target language by default (`vi`, `en`, `ja`, `ko`, `zh`, plus automatic source detection).
- Fully on-device by default for both speech recognition and translation.
- Works over anything playing on Windows — including live streams — via system audio loopback, microphone, or per-application audio capture (Windows 10 2004+).
- Permissive MIT licence with a per-user installer and portable zip that work out of the box.

### Voice and tone

**Viewer context:** A Vietnamese viewer mid-video. They want to keep watching, not manage software.

**Design mode:** **Operate** — precision and restraint. The overlay is the product and must disappear into the content.

**Tone:** Calm, exact, and a little warm.

- **Vietnamese copy:** Plain, everyday Vietnamese — no slang, no robotic word-for-word phrasing.
- **English copy:** Short sentence case.
- **Action buttons:** Always concrete verb phrases, never generic `"OK"` or `"Submit"`.
- **Zero emoji:** Never use emoji in UI chrome, tray labels, notifications, or documentation.

| Intent | Vietnamese example | English example |
|---|---|---|
| Primary download action | `Tải mô hình` | `Download model` |
| Resume after pause | `Tiếp tục nghe` | `Resume listening` |
| Lock overlay position | `Khóa vị trí` | `Lock position` |
| Drag hint (unlocked overlay) | `Kéo để di chuyển` | `Drag to move` |
| Model loading pill | `Đang nạp mô hình…` | `Loading model…` |
| Active listening label | `Đang nghe` | `Listening` |
| Paused pill | `Đã tạm dừng` | `Paused` |
| Slow decode recovery hint | `Chuyển sang mô hình nhẹ hơn` | `Switch to a smaller model` |
| Error details action (no transcript) | `Sao chép chi tiết` | `Copy details` |

---

## 2. Product principles

Priorities are strictly ordered: **resource lightness and stability come first**, and **visual craft comes second**. A feature that risks stability or memory footprint is cut or simplified rather than shipped.

### Principle 1 — Light on RAM and CPU, rock-stable first (Priority #1)

A tray application that runs alongside browsers, video players, and games must stay unobtrusive in memory and CPU and never interrupt playback.

- **On-demand model lifecycle:** Speech recognition and local offline translation models load only when captions are switched on, and release/unload when captions are switched off (or paused past idle release), disposing native memory and trimming the managed heap with GC conserve-memory (`System.GC.ConserveMemory=9`, workstation GC, `RetainVM=false`).
- **Idle RAM target:** **~30–60 MB** working set when captions are off (no model loaded), verified by automated RAM checks.
- **Lightweight default models:** Speech recognition defaults to a quantised small model (~190 MB on disk) for stronger Vietnamese accuracy than an unquantised base model at roughly half the RAM of an unquantised small model. Offline translation defaults to compact int8 pair packs (~50–80 MB per pair; direct `en↔vi` and `ja/ko/zh` pivoted through `en`), with no account or key required.
- **Bounded memory over multi-hour sessions:** Transcripts append directly to disk-backed JSON Lines (`JSONL`) files rather than accumulating in memory. The caption presenter keeps only the active visible lines (at most 2 + 2), the translation scheduler keeps only the previous 2 finalised lines plus a bounded 512-entry LRU cache, and audio capture feeds a bounded drop-oldest channel so capture never blocks.
- **CPU discipline:** The pipeline is event- and channel-driven with no busy loops and no idle polling timers (~0% CPU when idle). Only one speech decode runs at a time on the newest audio snapshot (intermediate snapshots are skipped, never queued). Hot audio, decode, and render paths avoid redundant work and extra allocations. The desktop app ships with ReadyToRun (`PublishReadyToRun=true`) for fast startup while keeping WPF untrimmed for runtime safety.
- **CPU-first, isolated GPU acceleration:** Execution defaults to CPU. Optional GPU acceleration is marked experimental in v0.1 and runs behind an isolated child-process probe once per runtime/driver change so a broken graphics driver cannot crash the main application.
- **Graceful recovery over crashes:** Every asynchronous path supports cancellation, disposal/stop never deadlocks, and runtime failures (missing audio device, corrupt model, refused endpoint, hotkey conflict, disk full) surface as designed states with a clear recovery action. The streaming engine recovers automatically on the next speech segment, and settings recover cleanly from damaged files with a sanitized `.bad` backup.

### Principle 2 — Premium craft that disappears into the content (Priority #2)

- **Zero layout jumps:** Overlay height depends solely on caption mode (Source, Translation, Dual) and font size, never on text content. Committed words never retract within a segment or jump back from line 1 to line 2.
- **Guaranteed legibility on any backdrop:** Captions sit on a quiet dark plate with measured worst-case contrast and an automatic text outline safety floor when the plate becomes translucent.
- **Every state designed:** Setup, downloading, loading, listening, silence, paused, slow decode, translation unavailable, and error states each have bilingual copy, a shape-distinct icon, and a direct next step.
- **Keyboard-first control:** Four rebindable global hotkeys (`Ctrl+Alt+C` show/hide, `Ctrl+Alt+L` lock/unlock, `Ctrl+Alt+M` cycle mode, `Ctrl+Alt+P` pause/resume) apply instantly without animation. Every drag interaction has a non-drag settings preset.

### Principle 3 — Vietnamese-first, bilingual by design

- Vietnamese is the default UI language and default translation target.
- The bundled caption typeface (`Be Vietnam Pro`) and system chrome font (`Segoe UI Variable Text` / `Segoe UI`) are verified to cover all 134 precomposed Vietnamese uppercase and lowercase letters with every tone mark, with clean fallback for Japanese, Korean, and Chinese scripts.
- Every UI string ships in both Vietnamese and English with automated parity checks — no missing keys and no untranslated English left in the Vietnamese interface.

### Principle 4 — Local-first and private by default

- Once models are downloaded, default operation opens zero outbound network connections, listens on no sockets, and requires no elevation.
- Models are never bundled in the repository; downloads happen only after the user reviews and accepts the model's licence, with streamed SHA-256 verification and resumable transfers.
- Optional remote translation uses an **OpenAI-compatible API** only when the user configures their own endpoint and key. API keys are stored encrypted with Windows DPAPI (CurrentUser) in a separate secret store — never inside `settings.json` and never written to logs. Non-loopback endpoints require `https`, explicit one-time user consent, and display a persistent indicator in the main window and tray tooltip that text leaves the device.
- Rolling log files never include audio or transcript text by default (opt-in bug-report toggle, off by default). Caption history is local-only, defaults to 30-day retention, and provides both a delete-all control and an off switch.

### Principle 5 — Honest numbers and transparent limits

- Latency and RAM are measured and reported alongside hardware and model details rather than promised blindly. The streaming pipeline enforces a ≤ 2.5 s hard test bound to first partial, with a product target of p50 ≤ 1.5 s; actual measured results are reported candidly, including any missed targets.
- Known v0.1 limitations — unsigned binaries, borderless/windowed games only (no exclusive-fullscreen hooks), experimental GPU support, non-speech hallucination limits on music or sound effects, and per-application capture requiring Windows 10 2004+ — are stated plainly to users.

---

## 3. What we refuse to be

### Category default vs SubFloat

The category default for Windows subtitle utilities is a bare grey settings dialog paired with white text inside a harsh black box. Its predictable over-correction is glowing translucent "gamer" neon glass with rainbow accents and bouncy motion.

SubFloat is neither:

- **One accent:** Classic subtitle amber (`#F2B84B` dark / `#8A5A00` light), used once per view.
- **Flat dark neutral chrome:** Elevation comes from subtle surface lightness steps, never heavy drop shadows or frosted blur-heavy decoration.
- **Quiet, reliable caption plate:** Guaranteed contrast on dark, white, and busy video without obscuring controls.

### Explicit refusals and v0.1 non-goals

SubFloat intentionally refuses to become:

- **A background resource hog:** Never holds multi-gigabyte model weights in RAM when captions are off, never polls in idle loops, and does not bundle multi-hundred-megabyte GPU toolkits or heavy embedded browser runtimes.
- **A cloud wrapper or telemetry collector:** No user accounts, no cloud sync, no bundled API keys, no analytics or telemetry of any kind, and no silent background update pings in v0.1.
- **A sprawling productivity suite (out of scope for v0.1):** No meeting notes or summaries, no voice interpreting (speech output), no screen OCR, no speaker diarisation, no caption editing, and no subtitle-file playback.
- **A fragile system hook:** No exclusive-fullscreen game injection, no administrator elevation, and no macOS/Linux desktop GUI or ARM64 build in v0.1.
- **A restrictive-licence catalogue:** No non-commercial or territory-restricted models are shipped or listed as default catalogue entries.
- **Noisy or vague UI copy:** No emoji in chrome or strings, no `"OK"` / `"Submit"` buttons, no colour-only status indicators, and no dead-end error dialogs without a clear fix action.
