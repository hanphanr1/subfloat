# SubFloat v0.1.0 — Manual Windows QA Checklist

> **Run status:** **Not yet run on physical Windows hardware.**  
> Every Pass/Fail checkbox and Notes cell below is intentionally blank for the human tester to complete on a real Windows machine. SubFloat v0.1.0 ships on automated CI evidence (`windows-latest` build, unit tests, UI smoke tests, screenshots, and packaging checks); any row not yet verified on physical hardware is tracked as a known v0.1.0 verification item. File any failure discovered during this run as a `0.1.x` fix item and record the completed run summary in the release notes or issue tracker.

**Estimated time:** ~10 minutes for the quick smoke subset (with pre-downloaded models), ~20 minutes for the core functional pass, and ~45–60 minutes for the full pass (plus an optional 30–60 minute stability soak).

---

## Quick ~10-Minute Smoke Subset (First Low-RAM Windows Check)

If you have ~10 minutes for an initial low-RAM sanity check on Windows (assuming models are pre-downloaded, or adding download time on first run), run these rows first in order:

1. **Package & Portable sanity:** `M-01` (verify `SHA256SUMS.txt`) and `M-03` (extract portable zip, run `current\SubFloat.exe --self-test`, then launch root `SubFloat.exe`).
2. **Idle RAM & CPU baseline:** record the **Idle (Subtitles Off)** row in the [RAM, CPU & Stability](#2-ram-cpu--stability-measurements-priority-1) table (target: ~30–60 MB working set, ~0% CPU).
3. **First run + Live captions:** `M-04` -> `M-07` (setup flow + model download) and `M-08` (system audio playback of a synthetic/own speech clip in Dual mode); record **Active** RAM/CPU and the [Overview Latency Readout](#3-overview-page-latency-readout).
4. **Stop & Resource release:** click **Stop** in Overview and record the **Stopped / Off** RAM row (verify RAM drops back toward idle and CPU returns to ~0%).
5. **Click-through & Hotkeys:** `M-20` (locked overlay click-through without focus theft), `M-24` (`Ctrl+Alt+P` and `Ctrl+Alt+L` from another focused app), and `M-38` (clean Quit with zero lingering processes).

---

## Prerequisites & Test Material

- **Audio material (synthetic / self-authored only):** Prepare a short English speech clip and a short Vietnamese speech clip that you own or generated synthetically (for example, the committed WAV clips under `tests/fixtures/speech/` played through a local browser tab or media player). Do not use copyrighted media.
- **Operating system:** Windows 10 version 2004 (build 19041) or later, or Windows 11 x64. (Optional: test `M-13` on an older Windows 10 build < 19041 to verify the graceful unsupported message for single-app capture.)
- **Optional hardware for extended rows:** A second monitor with 150% DPI scaling (`M-22`), a USB or Bluetooth headset (`M-17`, `M-18`), a Vulkan-capable GPU (`M-28`), and a local OpenAI-compatible HTTP server bound to `http://127.0.0.1:<port>/v1` (`M-30`, `M-33`).
- **How to mark results:** Mark each row `[x] Pass`, `[x] Fail`, or `[x] Skip` (with reason in Notes). If a check fails, capture the exact error text using Overview's **Copy details** button (which excludes transcripts) and note the relevant log file under `%LOCALAPPDATA%\SubFloat\logs` (or `current\data\logs` in portable mode).

### Quick PowerShell Helpers (Optional)

Verify release checksums:

```powershell
Get-FileHash -Algorithm SHA256 .\SubFloat-0.1.0-win-x64-Setup.exe, .\SubFloat-0.1.0-win-x64-Portable.zip
Get-Content .\SHA256SUMS.txt
```

Sample `SubFloat` memory (Working Set / Private Bytes) and handle count:

```powershell
Get-Process SubFloat | Select-Object Name, Id,
    @{n='WorkingSetMB';e={[math]::Round($_.WorkingSet64/1MB,1)}},
    @{n='PrivateMB';e={[math]::Round($_.PrivateMemorySize64/1MB,1)}},
    Handles, Threads
```

---

## 1. Test Environment & Hardware

Fill this table once before starting the checklist.

| Field | Value |
|---|---|
| Tester & Date (UTC / local) | |
| Windows Edition, Version & Build (`winver`) | |
| CPU Model & Cores / Threads | |
| Total System RAM (GB) | |
| GPU Model & Driver Version (Vulkan support) | |
| Monitors & DPI Scaling % (e.g., 1080p @ 100%, 1440p @ 150%) | |
| Audio Devices (Playback, Mic, Hot-swap USB/BT/HDMI) | |
| SubFloat Package Version | `0.1.0` |
| `SHA256SUMS.txt` Verified (Setup.exe & Portable.zip) | `[ ] Yes` / `[ ] No` |
| ASR Model & Translator Tested | Default: `whisper-small-q5_1` + `opus-mt-en-vi` (CT2 int8) |

---

## 2. RAM, CPU & Stability Measurements (Priority #1)

SubFloat's top priority is low RAM/CPU footprint and multi-hour stability. Measure using Task Manager (**Details** tab: Memory / Active private working set, CPU, Handles) or the PowerShell snippet above.

> **Lifecycle note:** **Pause** (`Ctrl+Alt+P`) stops decoding (CPU drops to ~0%) while keeping models loaded so resume is instant. **Stop** (Overview **Stop** button) switches captions off and disposes the speech model, translator, audio source, and pipeline so RAM returns toward the idle baseline.

| Measurement Stage | Target / Expected | Working Set (MB) | Private Bytes (MB) | CPU % | Handles | Pass/Fail | Notes |
|---|---|---:|---:|---:|---:|---|---|
| **Idle (Subtitles Off)** — fresh start, models installed on disk but captions not started | ~30–60 MB working set, ~0% CPU over 30 s (no polling timers) | | | | | `[ ]` | |
| **Active (Live speech + local translation)** — `whisper-small-q5_1` + Opus-MT CT2 int8 in Dual mode | Bounded RAM; smooth captions; no UI stutter or audio glitch | | | | | `[ ]` | |
| **Paused (`Ctrl+Alt+P`)** — measured 10 s after pausing active captions | CPU drops to ~0%; models stay loaded for instant resume | | | | | `[ ]` | |
| **Stopped / Off** — click **Stop** in Overview; measure 10 s after stop | Models unloaded; Working Set returns within `<= +40 MB` of **Idle** after 10 s (fail if `> +100 MB`; see [PERF.md](PERF.md)); CPU ~0% | | | | | `[ ]` | |
| **Continuous Stability Soak (30–60 min)** — live captions running continuously | Flat/bounded RAM (disk-backed JSONL history, bounded queues & 512-entry LRU cache), no handle climb, 0 crashes/hangs | Start: / Mid: / End: | Start: / Mid: / End: | Avg: | Start: / End: | `[ ]` | |

---

## 3. Overview Page Latency Readout

After running at least 10 speech segments on live system audio (Section 4.3), record the exact values shown in **Overview -> Latency** (tabular figures). Always pair latency numbers with the hardware named in Section 1.

| Overview Latency Row | Target / Reference | Median (p50) | Tail (p95) | Latest | Notes |
|---|---|---:|---:|---:|---|
| **First partial** (`OnsetToFirstPartial`) | Product target p50 <= 1.5 s; hard bound <= 2.5 s | | | | |
| **Final caption** (`OnsetToFinal`) | Recorded with hardware + model named | | | | |
| **Translation** (`FinalToTranslation`) | Recorded with translator named | | | | |
| **Speech to translation** (`OnsetToTranslation`) | Recorded end-to-end | | | | |

- **Segments measured (`N segments measured`):** `____________`
- **Compute backend active:** `[ ] CPU` / `[ ] Vulkan GPU`
- **Slow-decode hint triggered?** `[ ] No` / `[ ] Yes` (if yes, note model & CPU load): `________________________`

---

## 4. Functional & Windows Edge-Case Checklist

### 4.1 Install, Checksums & Portable Mode

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-01` | Release checksums & notices | Compare `Get-FileHash -Algorithm SHA256` of `SubFloat-0.1.0-win-x64-Setup.exe` and `SubFloat-0.1.0-win-x64-Portable.zip` against `SHA256SUMS.txt`. Open the portable zip and check root contents. | Both SHA-256 hashes match `SHA256SUMS.txt` exactly. `THIRD_PARTY_NOTICES.md` is present at the zip root and next to the app binary. | `[ ]` | |
| `M-02` | Installer (`Setup.exe`) & single instance | Run `SubFloat-0.1.0-win-x64-Setup.exe`. (Unsigned SmartScreen prompt is expected in v0.1: choose **More info -> Run anyway**.) Launch SubFloat again while it is already running. | Installs per-user into `%LOCALAPPDATA%\SubFloat.App` with no administrator UAC prompt. Second launch brings the existing window forward instead of creating a duplicate tray icon/process. | `[ ]` | |
| `M-03` | Portable zip & `portable.flag` isolation | Extract `SubFloat-0.1.0-win-x64-Portable.zip` to a clean writable folder. Run `current\SubFloat.exe --self-test` in a terminal (the Velopack stub sits at the archive root; the app binary is under `current\`), then start root `SubFloat.exe` normally and change a setting (e.g. theme). Check `%APPDATA%\SubFloat` and `%LOCALAPPDATA%\SubFloat`. | `current\SubFloat.exe --self-test` exits `0`. `current\portable.flag` keeps `settings.json`, `models\`, `history\`, and `logs\` strictly inside `current\data\`; no files are written to `%APPDATA%\SubFloat` or `%LOCALAPPDATA%\SubFloat`. | `[ ]` | |

### 4.2 First Run, Setup Flow & Model Downloads (AC17)

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-04` | First-run Setup & one-click language switch | Start SubFloat with an empty data folder (or `--data-dir <empty-temp-dir>`). On Setup Step 1 (**Language**), verify defaults, then click the one-click **Vietnamese (Tiếng Việt) <-> English (Tiếng Anh)** switch and switch back. | Setup opens automatically in Vietnamese (`vi`) with target language `vi` by default. One click switches all visible UI text between `vi` and `en` immediately without restarting. | `[ ]` | |
| `M-05` | Model selection & licence gate | Proceed to Setup Step 2 (**Models**). Inspect `whisper-small-q5_1` (~190 MB, MIT) and the required Opus-MT translation pack (`opus-mt-en-vi`, ~76 MB, Apache-2.0). Click a licence link, and verify the **Download models** button before checking the licence box. | Sizes, licences, and licence links display clearly. Nothing downloads and the primary download button remains disabled until licence acceptance is explicitly checked. | `[ ]` | |
| `M-06` | Download progress, pause/resume & SHA-256 verify | Accept licences and start download on Setup Step 3 (**Download**). Mid-download, click **Pause**, wait 2 s, then click **Resume**. Let the download finish. | Progress bar, downloaded/total bytes, speed, and ETA update with tabular figures (no horizontal jitter). Resume continues from the `.part` file without restarting from 0 bytes. Each file runs a visible **Verifying file…** SHA-256 check before marking installed. | `[ ]` | |
| `M-07` | Progressive start & zero-restart completion (AC17) | Observe transition from Setup Step 3 -> Step 4 (**Listening test**) -> Step 5 (**Ready**) while the translation pack is still downloading (or right after). | Captions start as soon as the speech model is verified while the translation pack continues downloading in the background. Finishing Setup leaves live captions running with zero app restart required. | `[ ]` | |

### 4.3 System Audio Loopback & Caption Readability

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-08` | System audio loopback (browser speech clip) | Keep **System audio** selected and **Dual** mode active (`auto` or `en` -> `vi`). Play an own/synthetic English speech video or audio clip in a browser. Inspect overlay captions and Overview latency table. | Source line appears muted above (`#D4D4D8`, Medium) and Vietnamese translation appears primary below (`#FAFAFA`, SemiBold). Vietnamese tone marks render cleanly in Be Vietnam Pro without clipping. Overview latency table populates (record values in Section 3). | `[ ]` | |
| `M-09` | Mode switching, zero layout jump & line stability | While speech is playing, switch modes **Dual -> Source -> Translation -> Dual**. Observe 2-line wrapping, unstable tail settling, and pause/silence expiry. | Overlay height depends only on mode and font size (zero vertical jump across updates). Committed words never retract or jump from line 1 back to line 2. Unstable tail settles smoothly without whole-line flicker; captions expire cleanly during silence. | `[ ]` | |
| `M-10` | Same-language skip | Play a Vietnamese speech clip with spoken language `vi` (or `auto`) and target language `vi`. | Overlay renders source-only with no redundant translation call or duplicate translated line. | `[ ]` | |

### 4.4 Microphone Capture

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-11` | Audio page level meter & auto-stop | Open **Audio** page, select **Microphone**, choose an active mic, and speak. Then leave the page open idle for > 60 s (and separately minimize the window). | Input level meter responds cleanly without layout shifts or UI lag. Meter capture stops automatically after ~60 s or when minimizing/leaving the page so idle CPU returns to ~0%. | `[ ]` | |
| `M-12` | Live captions from microphone | Start live captions with **Microphone** selected and speak several English and Vietnamese sentences. *(Optional: deny Windows Microphone privacy permission to test error handling, then re-enable.)* | Live captions appear promptly from mic input. If microphone access is blocked by Windows privacy settings, SubFloat surfaces `AudioAccessDenied` with clear copy and an **Open privacy settings** fix action (no crash). | `[ ]` | |

### 4.5 Application Capture (Process Loopback)

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-13` | Single-app isolation & self-exclusion | On Windows 10 2004/22H2 (build >= 19041) or Windows 11, open **Audio** -> **Application**. Play audio in two apps (e.g., browser + local media player), inspect the app picker, and select one app. *(On Windows < 19041, verify the unsupported notice instead.)* | Picker lists active audio sessions and **excludes SubFloat itself**. Captions follow only the selected app (including its child processes) and ignore audio from the other app. On builds < 19041, Application capture is unavailable with clear fallback guidance to System audio. | `[ ]` | |
| `M-14` | Target application exit mid-speech | While actively captioning the selected application, close that application abruptly mid-sentence. | Remaining buffered audio flushes cleanly; SubFloat transitions to `SourceEnded` (**"The audio source has ended"**) with a **Choose audio source** recovery action. No crash, hang, or CPU spike. | `[ ]` | |
| `M-15` | Elevated / restricted target process | Attempt to capture audio from an application launched **Run as administrator** (or another restricted/other-session process). | SubFloat does not crash or hang; surfaces `AppCaptureBlocked` (**"This app runs as administrator"**) with actionable fix guidance to switch to System audio or another app. | `[ ]` | |
| `M-16` | Switch back to System audio | From the error or active Application capture state, switch audio source back to **System audio** without restarting SubFloat. | Audio capture swaps cleanly to default playback loopback and resumes live captions immediately. | `[ ]` | |

### 4.6 Audio Device-Change Resilience

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-17` | Default playback switch mid-captions | With **System audio** active and speech playing, switch the Windows default playback device (e.g., Speakers -> Headphones or HDMI monitor). | Capture follows the new default device automatically without crashing, deadlocking, or stalling in permanent silence. | `[ ]` | |
| `M-18` | Headset / HDMI disconnect & reconnect | Mid-captions, unplug a USB headset, power off a Bluetooth headset, or disable the active audio device. Then reconnect/re-enable it. | SubFloat either recovers onto the fallback default device or transitions cleanly to `NoDevice` / `AudioDeviceLost` with a clear fix action (no crash or silence hang). Reconnecting recovers cleanly without restarting the app. | `[ ]` | |

### 4.7 Overlay Over Games/Players, Multi-Monitor & 150% DPI

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-19` | Always-on-top over borderless game / fullscreen player | Open a borderless-windowed game or a fullscreen browser video player with captions running. | Overlay remains visible on top of the borderless/fullscreen window. *(Exclusive-fullscreen graphics hooks are out of scope for v0.1.)* | `[ ]` | |
| `M-20` | Locked click-through & zero focus theft (AC10) | With overlay **Locked**, click and drag directly through the caption plate onto video/game controls underneath (play/pause, timeline scrub, UI buttons). | No border or drag chrome is visible. Every click passes cleanly to the app underneath (`WS_EX_TRANSPARENT`) and the underlying window never loses focus (`WS_EX_NOACTIVATE`). | `[ ]` | |
| `M-21` | Unlocked drag, resize & 8 px magnetic snap | Unlock overlay (`Ctrl+Alt+L` or Overview). Drag near screen edges and horizontal/vertical centre, resize width using corner grips, and click the bar's **Lock position** button. | 1 px dashed amber frame, corner grips, **"Drag to move"** / **"Kéo để di chuyển"** bar, and lock button appear without stealing focus. Window snaps smoothly within 8 px DIPs of edges/centre, width resizes cleanly while height remains owned by caption lines, and locking restores click-through. | `[ ]` | |
| `M-22` | Two monitors, 150% DPI scaling & presets | On a 2-monitor setup with one monitor at **150% scaling**, drag the unlocked overlay onto the 150% monitor, lock it, quit and relaunch SubFloat. Also test **Position presets** on the **Captions** page (and optional monitor disconnect). | Overlay scales crisply (Per-Monitor-V2 DPI) with zero clipped Vietnamese diacritics, remembers its per-monitor placement across restarts, honours non-drag position presets, and falls back to primary bottom-centre if a saved monitor is disconnected. | `[ ]` | |
| `M-23` | Plate opacity < 70% forced-outline readability | Open **Captions** page, drag plate opacity below `70%` (e.g., `50%` and `0%`), and view live captions over dark, pure-white, and busy moving backdrops. | Forced-outline safety notice appears below `70%` and the text outline stays forced on so both lines remain legible across dark, white, and busy backgrounds. | `[ ]` | |

### 4.8 Global Hotkeys & System Tray

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-24` | Default global hotkeys from another focused app | Focus another app (browser or Notepad) and press: `Ctrl+Alt+C` (show/hide), `Ctrl+Alt+L` (lock/unlock), `Ctrl+Alt+M` (cycle Source -> Translation -> Dual), `Ctrl+Alt+P` (pause/resume). | All four hotkeys trigger instantly with no animation delay and without stealing focus from the foreground app. | `[ ]` | |
| `M-25` | Rebind & recording isolation | Open **Hotkeys** page, click to record a new shortcut for one action, press an existing SubFloat hotkey while recording, then bind a new free shortcut and test it globally. Finish by clicking **Restore defaults**. | Global hotkeys do **not** fire while recording a new binding. New shortcut saves and triggers globally; **Restore defaults** restores the original four bindings cleanly. | `[ ]` | |
| `M-26` | Hotkey conflict reporting | Assign a shortcut already registered by another running Windows app (or try assigning a duplicate of another SubFloat action). | Conflict is reported clearly on the Hotkeys page and in the tray menu/tooltip, **without** overwriting or breaking the previously working shortcut. | `[ ]` | |
| `M-27` | Tray icon shapes, left/right click & menu | Observe tray icon across Idle, Listening, Paused, Loading, and Error/Warning states. Left-click the tray icon; right-click and test every menu item. | Tray icon states differ by shape (not colour alone). Left-click opens/focuses the main window. Right-click menu exposes Start/Pause, Show overlay, Lock position, Mode, Audio source, Source language, Target language, History, Settings, and Quit with zero inert items. | `[ ]` | |

### 4.9 GPU Probe & Compute Mode

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-28` | Vulkan GPU probe on GPU-equipped PC | On a PC with a Vulkan-capable GPU, run `SubFloat.exe --probe-gpu` in a terminal and inspect exit code + stdout. Then run live captions with compute set to **Auto** and **GPU**, and compare latency with **CPU**. | `--probe-gpu` exits `0` with `SUBFLOAT_GPU_PROBE_OK:` line. Captions run stably on Vulkan GPU without crashing; `settings.json` records `gpuProbe.result = "Passed"` with runtime fingerprint so subsequent starts skip redundant probes. | `[ ]` | |
| `M-29` | Clean CPU fallback (unsupported/failed probe) | On a PC without Vulkan (or with compute set to **CPU**, or if probe returns a non-zero code), start live captions. | SubFloat falls back cleanly to CPU with a clear user-visible reason, never crash-loops, and never leaves GPU enabled after a failed probe. | `[ ]` | |

### 4.10 Remote OpenAI-Compatible Endpoint & Privacy

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-30` | Localhost OpenAI-compatible endpoint (`127.0.0.1`) | Run a local OpenAI-compatible server on `http://127.0.0.1:<port>/v1`. On **Translation** page, choose **OpenAI-compatible API**, enter URL + model, save, click **Test connection**, and run live captions. | Plain `http` is permitted for loopback (`127.0.0.1`), **Test connection** reports **Connected**, no external consent banner is needed for loopback, and live captions translate via the local server with no outbound internet traffic. | `[ ]` | |
| `M-31` | Non-loopback HTTPS rule, consent & remote indicator | Enter `http://example.com/v1` and try to save/test. Then enter an `https://` non-loopback endpoint: decline the consent dialog once, then accept and inspect main window + tray tooltip. Switch back to **On this PC**. | Non-loopback plain `http` is refused. Non-loopback `https` requires one-time explicit consent; declining saves nothing and sends nothing. Accepting shows persistent **"Text leaves this device"** indicator in both the main window and tray tooltip; switching back to **On this PC** removes it. | `[ ]` | |
| `M-32` | DPAPI API key storage & redaction | Save a test API key on **Translation** page, restart SubFloat, inspect UI, `settings.json`, `secrets.dat`, and `logs\`. Then click **Remove key**. | UI shows **Saved** state only and never echoes the key back. `settings.json` contains no key field. `secrets.dat` is encrypted via Windows DPAPI (not plaintext). Log files contain neither the API key nor transcript text. **Remove key** deletes the stored secret cleanly. | `[ ]` | |
| `M-33` | Test Connection error states | Against your local test server, verify: (a) 401 unauthorized response, (b) unreachable/stalled port timeout, and (c) clicking **Stop test** (**Dừng kiểm tra**) mid-probe. | 401 shows **"The server refused the key. Check it or save a new one."** (**"Máy chủ từ chối khóa. Hãy kiểm tra hoặc lưu khóa mới."**) immediately without retrying; stalled port times out cleanly within ~10 s with **"No answer within 10 seconds. Check the address and that the server is running."** (**"Không có phản hồi trong 10 giây. Hãy kiểm tra địa chỉ và xem máy chủ có đang chạy không."**); **Stop test** cancels immediately (**"Test stopped."** / **"Đã dừng kiểm tra."**). | `[ ]` | |

### 4.11 History, Search & Export (AC12)

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-34` | Session recording & search | Open **History** (**Lịch sử**) page after captioning at least two short sessions. Scroll entries and type a keyword (including Vietnamese text with diacritics) into the **"Search spoken or translated lines…"** (**"Tìm lời nói hoặc bản dịch…"**) box. | Sessions appear newest-first with tabular timestamps; scrolling is smooth; search filters matching entries promptly without UI freeze. | `[ ]` | |
| `M-35` | Export SRT / VTT / TXT (all content variants) | Click **Export…** (**Xuất…**) on a bilingual session and export **SubRip (.srt)**, **WebVTT (.vtt)**, and **Plain text (.txt)** across **Original text only** (**Chỉ nguyên bản**), **Translation only** (**Chỉ bản dịch**), and **Bilingual (source and translation)** (**Song ngữ (nguyên bản và bản dịch)**). Open each exported file in a UTF-8 text editor and a subtitle-capable media player. | Vietnamese diacritics/tones are intact (UTF-8). `SRT` has 1-based cue numbers and `HH:MM:SS,mmm --> HH:MM:SS,mmm` timestamps with no overlaps. `VTT` starts with `WEBVTT` and uses `HH:MM:SS.mmm`. `TXT` uses `[HH:MM:SS]` prefixes. | `[ ]` | |
| `M-36` | Delete single session & delete all | Click **Delete session** (**Xóa phiên**) on one session, then click **Delete all** (**Xóa tất cả**). Click **Keep history** (**Giữ lại**) once to cancel on confirmation, then confirm. | Both **Delete session** and **Delete all** require explicit confirmation. Clicking **Keep history** preserves data; confirming removes the session(s) and displays the clean empty state (**"No saved sessions yet"** / **"Chưa có phiên nào được lưu"**). | `[ ]` | |
| `M-37` | History-off switch | Turn **Save history** (**Lưu lịch sử**) off, run live captions for several sentences, and inspect both the **History** page and the `history\` folder on disk. | History page displays **"History is turned off"** (**"Lịch sử đang tắt"**), and zero new session files or entries are written while disabled. | `[ ]` | |

### 4.12 Clean Exit & Uninstall

| ID | Area | Steps | Expected result | Pass/Fail | Notes |
|---|---|---|---|---|---|
| `M-38` | Clean exit & resource cleanup | Right-click the tray icon and choose **Quit**. Check Task Manager and test one of the default hotkeys in another app. | Tray icon disappears promptly, zero `SubFloat.exe` processes remain, and global hotkeys are released cleanly. | `[ ]` | |
| `M-39` | Clean uninstall (`Setup.exe` install) | Uninstall SubFloat via Windows **Settings -> Apps -> Installed apps**. Inspect Start Menu, Desktop, Task Manager, `%LOCALAPPDATA%\SubFloat.App`, and `%APPDATA%\SubFloat` / `%LOCALAPPDATA%\SubFloat`. | Uninstaller completes cleanly with no errors; shortcuts and `%LOCALAPPDATA%\SubFloat.App` binaries are removed; zero background processes remain. User data in `%APPDATA%\SubFloat` and `%LOCALAPPDATA%\SubFloat` is intentionally preserved unless manually removed. | `[ ]` | |

---

## 5. Run Sign-Off & Defect Summary

| Summary Metric | Count / Value |
|---|---|
| Total rows (`M-01`–`M-39` + RAM/CPU rows) | 44 |
| Passed | |
| Failed | |
| Skipped | |
| Overall Sign-Off (`PASS` / `PASS WITH FOLLOW-UPS` / `FAIL`) | |

### Failures & Follow-up Items Filed (`0.1.x`)

| Row ID | Severity (`blocker` / `major` / `minor`) | Symptom & Reproduction Notes | Filed Issue / Fix Item |
|---|---|---|---|
| | | | |
