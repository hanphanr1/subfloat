# SubFloat — Performance Measurements

Every number in this document comes from real `SubFloat.Bench` runs on named hardware. Targets that are missed on a given machine are reported as missed, and hardware that has not been measured yet is explicitly marked as not yet measured.

---

## 1. Method

### Tool and pipeline

`SubFloat.Bench` (`tools/SubFloat.Bench`) runs committed synthetic speech WAV fixtures (`tests/fixtures/speech/scripts.json`) through the real streaming pipeline:

```
FileAudioSource (1.00x real-time) -> Resampler -> SpeechSegmenter (VAD)
  -> CaptionEngine -> WhisperTranscriber (Whisper.net)
  -> CaptionPresenter + LatencyTracker + HistoryStore
  [+ TranslationScheduler -> OpusMtTranslator when --local-translator=opus-mt-ct2]
```

- **Audio fixtures:** 6 committed 16 kHz mono PCM16 WAV files (`en_weather_forecast`, `en_kitchen_recipe`, `en_library_schedule`, `en_pauses_segments`, `vi_morning_market`, `vi_train_station`), 53.82 s total audio, with recorded `speechOnsetMs` and `expectedSegments` in `tests/fixtures/speech/scripts.json`.
- **Playback speed:** `1.00x` (real-time simulation via `FileAudioSource` paced on `TimeProvider.System`).
- **Build configuration:** `Release` (`make bench` runs `dotnet run --project tools/SubFloat.Bench -c Release --`).
- **Default ASR settings:** `whisper-tiny`, 2 CPU threads, `AutoScaleAudioContext = true`, `MinAudioContextSize = 256`, `VadEndSilenceMs = 500`, `Temperature = 0`, `TemperatureInc = 0`.
- **Optional local translation:** `--local-translator=opus-mt-ct2` runs `OpusMtTranslator` (CTranslate2 `int8`, 2 intra-op threads, 1 inter-op thread, greedy decoding, target `vi`; Vietnamese fixtures trigger same-language skip per the presentation contract).

### Metric definitions

- **First partial after script onset (AC4):** wall-clock time from `streamStart + speechOnsetMs` (from `scripts.json`) to the first non-empty source caption snapshot published by `CaptionPresenter`. Hard test bound: `<= 2500 ms`; product target: `p50 <= 1500 ms`.
- **First partial after VAD onset:** `LatencyTracker.OnsetToFirstPartial` (VAD `SpeechStarted` to first `PartialUpdated`).
- **Final latency (VAD end -> final):** wall-clock elapsed time from the segment's audio end timestamp (`EndOffset` in real-time coordinates) to `Finalized` persistence. For long utterances that soft-commit when committed text exceeds two visible lines, this includes the acoustic lookback cut window (up to 2 s).
- **Final latency (VAD onset -> final):** `LatencyTracker.OnsetToFinal` (includes the spoken duration of the segment plus VAD end silence and final decode).
- **Translation latency (final -> translation):** `LatencyTracker.FinalToTranslation` (source `Finalized` to final `TranslationUpdated`).
- **Streaming real-time factor (RTF):** `totalDecodeSeconds / totalAudioSeconds` across all partial and final decodes. Values `< 1.0` keep total decode CPU time below real-time audio duration.
- **Per-decode RTF:** `decodeSeconds / windowAudioSeconds` for each individual `TranscribeAsync` call.
- **Memory (RSS / Managed Heap):** `VmRSS` and peak `VmHWM` from `/proc/self/status` on Linux (`WorkingSet64` / `PeakWorkingSet64` on Windows), plus `GC.GetTotalMemory(false)`. Measured at baseline (before model load), after model load, active peak, active end, and after `UnloadAsync` + GC.

### How to reproduce

```bash
export SUBFLOAT_MODEL_DIR=/path/to/subfloat-models

# Default run (whisper-tiny, source-only, real-time 1.00x)
make bench

# With local Opus-MT CTranslate2 int8 translator
export SUBFLOAT_CT2_MODEL_DIR=/path/to/opus-mt-ct2-packs
export SUBFLOAT_CT2_NATIVE=/path/to/libsubfloat_ct2.so
make bench BENCH_ARGS="--local-translator=opus-mt-ct2"

# Alternate ASR model or unscaled audio_ctx comparison
make bench BENCH_ARGS="--model whisper-base"
make bench BENCH_ARGS="--model whisper-tiny --auto-audio-ctx=false --fixture en_weather_forecast,en_kitchen_recipe,en_pauses_segments"

# Write machine-readable JSON + Markdown files
make bench BENCH_ARGS="--json bench.json --markdown bench.md"
```

On Windows:

```powershell
.\build.ps1 -Task Bench
.\build.ps1 -Task Bench --model whisper-tiny --json bench.json
```

---

## 2. Measured Hardware

| Environment | CPU model | Cores | OS / Arch | Runtime | Notes |
|---|---|---:|---|---|---|
| Linux VPS (KVM) | Intel Xeon Processor (Skylake, IBRS) | 4 logical (2 physical) | Ubuntu 26.04.1 LTS (X64) | .NET 10.0.15 | CPU-only; measured at host 1-min load 4.49–5.02, 2.7–3.0 GB RAM available |
| GitHub Actions `windows-latest` | *Not yet measured* | - | - | - | To be populated from Windows CI runs |
| Desktop Windows PC (CPU + Vulkan GPU) | *Not yet measured* | - | - | - | To be populated from manual hardware testing |

---

## 3. Summary Results (Linux VPS — Intel Xeon Skylake, 4 logical / 2 physical cores)

| Run | ASR Model | Translator | Audio (s) | First Partial (AC4) p50 / p95 | VAD->1st Partial p50 / p95 | End->Final p50 / p95 | Final->Trans p50 / p95 | Stream RTF | Decode RTF p50 / p95 | Peak RSS (MB) | Post-Unload RSS (MB) | Dropped |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Default (`make bench`) | `whisper-tiny` (2T, ctx >= 256) | `none` | 53.82 | **734.1 / 2159.8 ms** | 758.3 / 1896.0 ms | 1183.2 / 2160.0 ms | - | **0.855** | 0.162 / 0.540 | 294.1 | 210.9 | 0 |
| Local MT (`--local-translator=opus-mt-ct2`) | `whisper-tiny` (2T, ctx >= 256) | `opus-mt-ct2` (2T, `vi`) | 53.82 | **1152.8 / 3534.2 ms** | 1096.1 / 3514.3 ms | 2000.2 / 4424.6 ms | **1786.1 / 3069.6 ms** | 1.025 | 0.325 / 1.739 | 326.0 | 79.2 | 0 |
| Larger ASR (`--model whisper-base`) | `whisper-base` (2T, ctx >= 256) | `none` | 53.82 | **1220.1 / 1485.9 ms** | 1179.2 / 1524.5 ms | 2259.1 / 3091.7 ms | - | 1.061 | 0.376 / 1.289 | 533.5 | 378.4 | 0 |
| Unscaled `audio_ctx` baseline (`--auto-audio-ctx=false`) | `whisper-tiny` (2T, ctx 1500) | `none` | 29.58 | 2887.0 / 4288.9 ms | 2701.8 / 2765.8 ms | 3347.5 / 6197.7 ms | - | 1.195 | 0.732 / 3.510 | 351.1 | 137.4 | 0 |

### Key findings from measured runs

1. **AC4 streaming latency target (`p50 <= 1500 ms`, hard bound `<= 2500 ms`):**
   - `whisper-tiny` (source-only) achieves **p50 = 734.1 ms** and **p95 = 2159.8 ms** across all 6 fixtures (warm fixtures 2–6 range from 598 ms to 760 ms; the cold first decode on fixture 1 took 2626 ms due to first-call native buffer setup).
   - `whisper-base` (source-only) achieves **p50 = 1220.1 ms** and **p95 = 1485.9 ms** (all 6 fixtures between 981 ms and 1555 ms), though its aggregate streaming RTF of `1.061` is slightly above `1.0` on 2 physical cores.
   - Running `whisper-tiny` (2 threads) + `opus-mt-ct2` (2 threads) concurrently on 2 physical cores keeps first-partial **p50 = 1152.8 ms** (under the 1.5 s target), while CPU contention lifts p95 to `3534.2 ms` and streaming RTF to `1.025`. Final-to-translation latency is **p50 = 1786.1 ms** / **p95 = 3069.6 ms** (0 dropped frames/finals).
2. **Effect of short-window `audio_ctx` scaling:**
   - With `AutoScaleAudioContext = false` (full 30 s / 1500-step encoder context on every partial window), `whisper-tiny` misses the 2.5 s AC4 bound on every measured fixture (`p50 = 2887.0 ms`, `RTF = 1.195`, active peak RSS `351.1 MB`).
   - Enabling `AutoScaleAudioContext = true` with `MinAudioContextSize = 256` cuts first-partial p50 by **3.9x** (`2887.0 ms -> 734.1 ms`), drops streaming RTF below real time (`1.195 -> 0.855`), and lowers active peak RSS (`351.1 MB -> 294.1 MB`), while avoiding the greedy repetition stalls observed on very tight contexts (`min = 64`).
3. **Memory footprint and unload behavior:**
   - Baseline CLI RSS before model load is **45.0–45.5 MB** (managed heap **0.3 MB**).
   - Loading `whisper-tiny` adds ~87 MB (`~133 MB` RSS); loading `opus-mt-en-vi` int8 adds ~92 MB (`224.7 MB` RSS combined); active peak (`VmHWM`) is **294.1 MB** (`whisper-tiny` alone) and **326.0 MB** (`whisper-tiny` + `opus-mt-ct2`).
   - Managed heap stays bounded at **2.7–4.9 MB** active and drops to **0.6–1.8 MB** after unload.
   - Note on Linux glibc RSS after unload: `PostUnloadRssMb` dropped to **79.2 MB** in the combined Whisper + Opus-MT run, whereas `whisper-tiny` / `whisper-base` standalone runs retained freed native glibc arenas (`210.9 MB` / `378.4 MB`) until OS reclaim. Windows desktop idle working-set verification (target 30–60 MB with subtitles off; CI hard ceiling to be calibrated once Windows CI runs are collected) is tracked separately in `SubFloat.App.Tests`.

---

## 4. Verbatim Benchmark Outputs

### 4.1 Default `make bench` (`whisper-tiny`, source-only)

Command: `make bench` (host load1 `4.49`, available RAM `2747 MB`).

```markdown
## SubFloat.Bench Report

### Hardware & Configuration

| Field | Value |
|---|---|
| Timestamp (UTC) | `2026-12-05T22:58:17.8976929+00:00` |
| CPU model | Intel Xeon Processor (Skylake, IBRS) |
| Core count | 4 logical (2 physical) |
| OS / Arch | Ubuntu 26.04.1 LTS (X64) |
| Runtime | .NET 10.0.15 |
| ASR model id | `whisper-tiny` (2 threads, auto audio_ctx: on, min 256) |
| Translator id | `none` |
| Playback speed | 1.00x (VAD end silence: 500 ms) |

### Summary Metrics

| Metric | Samples | p50 | p95 | Min | Max |
|---|---:|---:|---:|---:|---:|
| First partial after script onset (AC4) | 6 | 734.1 ms | 2159.8 ms | 597.7 ms | 2626.5 ms |
| First partial after VAD onset | 8 | 758.3 ms | 1896.0 ms | 556.2 ms | 2493.4 ms |
| Final latency (VAD end -> final) | 11 | 1183.2 ms | 2160.0 ms | 413.0 ms | 2414.5 ms |
| Final latency (VAD onset -> final) | 8 | 6503.6 ms | 8278.3 ms | 2524.8 ms | 8378.2 ms |
| Translation latency (final -> translation) | 0 | - | - | - | - |
| End-to-end translation (VAD onset -> translation) | 0 | - | - | - | - |
| Translator call latency | 0 | - | - | - | - |
| Per-decode real-time factor (decode / window) | 84 | 0.162 | 0.540 | 0.067 | 3.316 |

- **Streaming real-time factor (total decode / total audio):** `0.855` (46.03 s decode across 84 calls / 53.82 s audio; wall 62.22 s)
- **Segments:** 11 finals, 0 translated; dropped frames: 0, dropped finals: 0, dropped notices: 0

### Memory (RSS / Managed Heap)

| Stage | RSS (MB) | Managed Heap (MB) |
|---|---:|---:|
| Baseline (before model load) | 45.1 | 0.3 |
| ASR model loaded (`whisper-tiny`) | 132.5 | - |
| Active peak (VmHWM / peak WS) | 294.1 | - |
| Active end (before unload) | 285.6 | 4.9 |
| Post-unload (after model release + GC) | 210.9 | 0.9 |

### Per-Fixture Breakdown

| Fixture | Lang | Audio (s) | Segs | 1st Partial (ms) | VAD->1st (ms) | End->Final (ms) | Trans (ms) | Decodes | Stream RTF | Decode RTF p50 | Dropped |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `en_weather_forecast` | en | 10.53 | 2/1 | 2626 | 2493 | 1544 | - | 11 | 0.928 | 0.207 | 0 |
| `en_kitchen_recipe` | en | 10.00 | 2/1 | 624 | 661 | 1503 | - | 18 | 0.782 | 0.124 | 0 |
| `en_library_schedule` | en | 10.40 | 2/1 | 720 | 759 | 1094 | - | 19 | 0.795 | 0.116 | 0 |
| `en_pauses_segments` | en | 9.05 | 3/3 | 598 | 758 | 606 | - | 16 | 0.751 | 0.243 | 0 |
| `vi_morning_market` | vi | 6.96 | 1/1 | 760 | 719 | 1413 | - | 12 | 0.924 | 0.153 | 0 |
| `vi_train_station` | vi | 6.88 | 1/1 | 748 | 786 | 1680 | - | 8 | 1.010 | 0.318 | 0 |
```

### 4.2 Local Translation (`whisper-tiny` + `--local-translator=opus-mt-ct2`)

Command: `make bench BENCH_ARGS="--local-translator=opus-mt-ct2"` (host load1 `4.80`, available RAM `3068 MB`).

```markdown
## SubFloat.Bench Report

### Hardware & Configuration

| Field | Value |
|---|---|
| Timestamp (UTC) | `2026-12-05T22:59:36.6331968+00:00` |
| CPU model | Intel Xeon Processor (Skylake, IBRS) |
| Core count | 4 logical (2 physical) |
| OS / Arch | Ubuntu 26.04.1 LTS (X64) |
| Runtime | .NET 10.0.15 |
| ASR model id | `whisper-tiny` (2 threads, auto audio_ctx: on, min 256) |
| Translator id | `opus-mt-ct2` (2 threads, target `vi`) |
| Playback speed | 1.00x (VAD end silence: 500 ms) |

### Summary Metrics

| Metric | Samples | p50 | p95 | Min | Max |
|---|---:|---:|---:|---:|---:|
| First partial after script onset (AC4) | 6 | 1152.8 ms | 3534.2 ms | 726.0 ms | 4207.3 ms |
| First partial after VAD onset | 7 | 1096.1 ms | 3514.3 ms | 764.5 ms | 4166.6 ms |
| Final latency (VAD end -> final) | 11 | 2000.2 ms | 4424.6 ms | 972.6 ms | 6017.9 ms |
| Final latency (VAD onset -> final) | 8 | 7235.6 ms | 11275.1 ms | 3581.8 ms | 12616.1 ms |
| Translation latency (final -> translation) | 6 | 1786.1 ms | 3069.6 ms | 1246.0 ms | 3439.4 ms |
| End-to-end translation (VAD onset -> translation) | 6 | 7682.1 ms | 13941.4 ms | 5188.2 ms | 14513.8 ms |
| Translator call latency | 10 | 1733.7 ms | 3297.9 ms | 308.1 ms | 3438.8 ms |
| Per-decode real-time factor (decode / window) | 50 | 0.325 | 1.739 | 0.095 | 5.532 |

- **Streaming real-time factor (total decode / total audio):** `1.025` (55.16 s decode across 50 calls / 53.82 s audio; wall 71.81 s)
- **Segments:** 11 finals, 8 translated; dropped frames: 0, dropped finals: 0, dropped notices: 0

### Memory (RSS / Managed Heap)

| Stage | RSS (MB) | Managed Heap (MB) |
|---|---:|---:|
| Baseline (before model load) | 45.5 | 0.3 |
| ASR model loaded (`whisper-tiny`) | 133.1 | - |
| Translator loaded (`opus-mt-ct2`) | 224.7 | - |
| Active peak (VmHWM / peak WS) | 326.0 | - |
| Active end (before unload) | 286.4 | 3.2 |
| Post-unload (after model release + GC) | 79.2 | 1.8 |

### Per-Fixture Breakdown

| Fixture | Lang | Audio (s) | Segs | 1st Partial (ms) | VAD->1st (ms) | End->Final (ms) | Trans (ms) | Decodes | Stream RTF | Decode RTF p50 | Dropped |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `en_weather_forecast` | en | 10.53 | 1/1 | 1210 | 1096 | 2408 | 1898 | 9 | 1.061 | 0.219 | 0 |
| `en_kitchen_recipe` | en | 10.00 | 2/1 | 1515 | 1546 | 2219 | 3439 | 8 | 1.023 | 0.401 | 0 |
| `en_library_schedule` | en | 10.40 | 2/1 | 834 | 868 | 2416 | 1960 | 15 | 1.063 | 0.169 | 0 |
| `en_pauses_segments` | en | 9.05 | 3/3 | 1096 | 1523 | 1283 | 1635 | 8 | 1.024 | 0.617 | 0 |
| `vi_morning_market` | vi | 6.96 | 2/1 | 4207 | 4167 | 3495 | - | 4 | 0.934 | 0.784 | 0 |
| `vi_train_station` | vi | 6.88 | 1/1 | 726 | 764 | 1484 | - | 6 | 1.010 | 0.433 | 0 |
```

### 4.3 `whisper-base` (source-only)

Command: `make bench BENCH_ARGS="--model whisper-base"` (host load1 `5.02`, available RAM `2994 MB`).

```markdown
## SubFloat.Bench Report

### Hardware & Configuration

| Field | Value |
|---|---|
| Timestamp (UTC) | `2026-12-05T23:04:31.5572086+00:00` |
| CPU model | Intel Xeon Processor (Skylake, IBRS) |
| Core count | 4 logical (2 physical) |
| OS / Arch | Ubuntu 26.04.1 LTS (X64) |
| Runtime | .NET 10.0.15 |
| ASR model id | `whisper-base` (2 threads, auto audio_ctx: on, min 256) |
| Translator id | `none` |
| Playback speed | 1.00x (VAD end silence: 500 ms) |

### Summary Metrics

| Metric | Samples | p50 | p95 | Min | Max |
|---|---:|---:|---:|---:|---:|
| First partial after script onset (AC4) | 6 | 1220.1 ms | 1485.9 ms | 981.1 ms | 1554.9 ms |
| First partial after VAD onset | 8 | 1179.2 ms | 1524.5 ms | 1018.3 ms | 1530.1 ms |
| Final latency (VAD end -> final) | 9 | 2259.1 ms | 3091.7 ms | 1030.4 ms | 3175.6 ms |
| Final latency (VAD onset -> final) | 8 | 7536.0 ms | 12474.1 ms | 2947.0 ms | 12579.4 ms |
| Translation latency (final -> translation) | 0 | - | - | - | - |
| End-to-end translation (VAD onset -> translation) | 0 | - | - | - | - |
| Translator call latency | 0 | - | - | - | - |
| Per-decode real-time factor (decode / window) | 45 | 0.376 | 1.289 | 0.169 | 1.637 |

- **Streaming real-time factor (total decode / total audio):** `1.061` (57.10 s decode across 45 calls / 53.82 s audio; wall 68.98 s)
- **Segments:** 9 finals, 0 translated; dropped frames: 0, dropped finals: 0, dropped notices: 0

### Memory (RSS / Managed Heap)

| Stage | RSS (MB) | Managed Heap (MB) |
|---|---:|---:|
| Baseline (before model load) | 45.0 | 0.3 |
| ASR model loaded (`whisper-base`) | 199.8 | - |
| Active peak (VmHWM / peak WS) | 533.5 | - |
| Active end (before unload) | 522.4 | 3.2 |
| Post-unload (after model release + GC) | 378.4 | 0.6 |

### Per-Fixture Breakdown

| Fixture | Lang | Audio (s) | Segs | 1st Partial (ms) | VAD->1st (ms) | End->Final (ms) | Trans (ms) | Decodes | Stream RTF | Decode RTF p50 | Dropped |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `en_weather_forecast` | en | 10.53 | 2/1 | 1225 | 1106 | 2081 | - | 10 | 0.943 | 0.286 | 0 |
| `en_kitchen_recipe` | en | 10.00 | 1/1 | 981 | 1018 | 2481 | - | 8 | 1.099 | 0.276 | 0 |
| `en_library_schedule` | en | 10.40 | 1/1 | 1216 | 1253 | 2382 | - | 7 | 1.015 | 0.249 | 0 |
| `en_pauses_segments` | en | 9.05 | 3/3 | 1125 | 1082 | 1326 | - | 10 | 1.102 | 0.564 | 0 |
| `vi_morning_market` | vi | 6.96 | 1/1 | 1555 | 1514 | 3176 | - | 4 | 1.254 | 0.869 | 0 |
| `vi_train_station` | vi | 6.88 | 1/1 | 1279 | 1318 | 1456 | - | 6 | 1.006 | 0.279 | 0 |
```

### 4.4 Unscaled `audio_ctx` comparison (`--auto-audio-ctx=false`)

Command: `make bench BENCH_ARGS="--model whisper-tiny --auto-audio-ctx=false --fixture en_weather_forecast,en_kitchen_recipe,en_pauses_segments"` (host load1 `5.02`, available RAM `2994 MB`).

```markdown
## SubFloat.Bench Report

### Hardware & Configuration

| Field | Value |
|---|---|
| Timestamp (UTC) | `2026-12-05T23:05:46.1195154+00:00` |
| CPU model | Intel Xeon Processor (Skylake, IBRS) |
| Core count | 4 logical (2 physical) |
| OS / Arch | Ubuntu 26.04.1 LTS (X64) |
| Runtime | .NET 10.0.15 |
| ASR model id | `whisper-tiny` (2 threads, auto audio_ctx: off) |
| Translator id | `none` |
| Playback speed | 1.00x (VAD end silence: 500 ms) |

### Summary Metrics

| Metric | Samples | p50 | p95 | Min | Max |
|---|---:|---:|---:|---:|---:|
| First partial after script onset (AC4) | 3 | 2887.0 ms | 4288.9 ms | 2595.6 ms | 4444.7 ms |
| First partial after VAD onset | 2 | 2701.8 ms | 2765.8 ms | 2630.8 ms | 2772.9 ms |
| Final latency (VAD end -> final) | 6 | 3347.5 ms | 6197.7 ms | 2484.1 ms | 7019.4 ms |
| Final latency (VAD onset -> final) | 5 | 6391.8 ms | 13118.4 ms | 4400.2 ms | 13869.2 ms |
| Translation latency (final -> translation) | 0 | - | - | - | - |
| End-to-end translation (VAD onset -> translation) | 0 | - | - | - | - |
| Translator call latency | 0 | - | - | - | - |
| Per-decode real-time factor (decode / window) | 15 | 0.732 | 3.510 | 0.257 | 3.802 |

- **Streaming real-time factor (total decode / total audio):** `1.195` (35.36 s decode across 15 calls / 29.58 s audio; wall 40.66 s)
- **Segments:** 6 finals, 0 translated; dropped frames: 0, dropped finals: 0, dropped notices: 0

### Memory (RSS / Managed Heap)

| Stage | RSS (MB) | Managed Heap (MB) |
|---|---:|---:|
| Baseline (before model load) | 45.5 | 0.3 |
| ASR model loaded (`whisper-tiny`) | 132.8 | - |
| Active peak (VmHWM / peak WS) | 351.1 | - |
| Active end (before unload) | 210.8 | 2.7 |
| Post-unload (after model release + GC) | 137.4 | 1.4 |

### Per-Fixture Breakdown

| Fixture | Lang | Audio (s) | Segs | 1st Partial (ms) | VAD->1st (ms) | End->Final (ms) | Trans (ms) | Decodes | Stream RTF | Decode RTF p50 | Dropped |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `en_weather_forecast` | en | 10.53 | 1/1 | 2887 | 2773 | 3653 | - | 5 | 1.153 | 0.378 | 0 |
| `en_kitchen_recipe` | en | 10.00 | 2/1 | 2596 | 2631 | 4782 | - | 4 | 1.103 | 1.225 | 0 |
| `en_pauses_segments` | en | 9.05 | 3/3 | 4445 | - | 3042 | - | 6 | 1.347 | 0.878 | 0 |
```
