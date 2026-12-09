# SubFloat — Realtime Caption and Translation Design

This document records how SubFloat turns continuous audio into captions and translations without waiting for pauses, which designs it borrows from, and which it rejects. It is the reference for the speech engines (`src/SubFloat.Core/Pipeline`, `src/SubFloat.Core/Captions/Engine`), the translation scheduler (`src/SubFloat.Core/Translation/Scheduling`) and the caption presenter (`src/SubFloat.Core/Captions/Presentation`).

The product bar: speech over a music bed with no pause is captioned and translated continuously. Nothing in the path waits for silence, nothing grows without bound, and an idle machine spends no CPU on captions.

---

## 1. Survey

### 1.1 Windows 11 Live Captions

Windows 11 (22H2 and later) ships an on-device captioner. Third-party tools such as [LiveCaptions-Translator](https://github.com/SakiRinn/LiveCaptions-Translator) start `LiveCaptions.exe`, find its caption text element through UI Automation, read the text on a timer, and translate what they read.

What that approach implies for SubFloat:

- **Polling.** The caption text is read on a timer whether or not anyone is speaking. SubFloat's idle budget is no timers and no wake-ups while nothing is heard.
- **Screen space.** Live Captions docks as an AppBar and reserves part of the desktop work area; maximised windows shrink. Hiding it requires moving or minimising another application's window.
- **Undocumented tree.** The element names and structure are not a public API and have differed between Windows builds (22H2 to 24H2). An update can break the integration with no notice.
- **First-run dialogs.** The first start shows a consent prompt and may download a speech pack; neither can be driven reliably from another process.
- **One source only.** Live Captions captions system output (and optionally the microphone) as a whole. SubFloat's per-application and microphone sources cannot be honoured.
- **Untestable in CI.** Headless build agents have no Live Captions, so the integration could only be verified by hand.

### 1.2 WhisperLive

[WhisperLive](https://github.com/collabora/WhisperLive) streams audio to a server that re-decodes a growing buffer with Whisper and returns segments. Each decode covers the whole unconfirmed buffer, and a VAD in front of it decides what is decoded. Two lessons: re-decoding a growing buffer costs more with every step, so the buffer must be capped; and VAD gating makes captions wait for speech boundaries.

### 1.3 whisper_streaming and LocalAgreement-2

[whisper_streaming](https://github.com/ufal/whisper_streaming) decodes a sliding window repeatedly and commits the longest prefix on which two consecutive hypotheses agree (LocalAgreement-2). Committed text never changes; the window is trimmed behind the last committed sentence. This gives stable text from a model that was not trained for streaming, at the cost of re-decoding the window on every step.

### 1.4 sherpa-onnx streaming transducers

[sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) runs streaming Zipformer transducers: audio is consumed in fixed chunks, each decoded exactly once, and the hypothesis only grows. SubFloat ships the LibriSpeech + GigaSpeech Zipformer (`sherpa-onnx-streaming-zipformer-en-2023-06-21`, Apache-2.0) by default; the smaller LibriSpeech-only `2023-06-26` model remains in the catalog as the Light option. Decoding uses `modified_beam_search` (4 active paths) with BPE contextual biasing (hotwords) so technical terms and user glossary sources are recognised without slowing down single-thread streaming. Its endpoint detector has three rules: rule 1 ends an utterance after a long stretch of trailing silence with no text, rule 2 after a shorter trailing silence once text exists, and rule 3 when the utterance reaches a maximum length. SubFloat counts unchanged model chunks instead of measuring silence, so the rules hold under music.

### 1.5 Moonshine, Parakeet and 2-pass

[Moonshine](https://github.com/usefulsensors/moonshine) is an encoder-decoder model whose compute scales with the input length instead of a fixed 30 s window, aimed at short live segments. It is a candidate for a future non-English streaming path; SubFloat does not ship it today.

A 2-pass architecture (streaming Zipformer pass 1 followed by an offline Parakeet-TDT-110M re-decode pass 2) was evaluated and rejected for the default profile: re-decoding short word chunks loses accuracy compared with full utterances, while endpoint utterance re-decode adds +170–320 MB of resident RAM on top of the streaming encoder. It may be revisited only as an opt-in high-RAM mode.

### 1.6 Simultaneous translation

Published simultaneous-translation work (wait-k and prefix-to-prefix decoding) and the live translated captions offered by video-meeting products share one idea: translate a stable source prefix while the speaker continues, and replace the translation as the prefix grows, instead of waiting for the sentence to end. The cost is retranslation; the benefit is that a translation is on screen while the sentence is still being spoken.

---

## 2. Decision: Windows Live Captions is deferred

SubFloat does not read Windows Live Captions in v0.1. The polling cost, the AppBar work-area reservation, the undocumented and build-dependent UI Automation tree, the consent and speech-pack dialogs, the inability to honour application and microphone sources, and the lack of any automated test path each fail a product rule on their own.

An optional, off-by-default integration may be prototyped later. It ships only if every one of these holds:

1. Text changes arrive through UI Automation events, or polling is adaptive at no more than 4 Hz while text changes and drops to 0 Hz when it stops.
2. Live Captions runs in its floating mode, so no AppBar space is reserved.
3. Starting or stopping it never takes focus from the foreground window.
4. A SubFloat crash or exit leaves no hidden Live Captions window behind.
5. The source is labelled "system audio only" in the UI, and the application and microphone sources are unavailable while it is used.

---

## 3. Architecture

```
capture → AudioPath (bounded ring, every frame) ─┬─> speech engine ──> partials / committed prefixes / finals
                                                   └─> SpeechSegmenter (Speaking state and onsets only)
speech engine ──> CaptionPipeline notices ──> TranslationScheduler ──> CaptionPresenter ──> overlay
```

### 3.1 No VAD gating

Every captured frame is fed to the speech engine. The energy VAD and `SpeechSegmenter` only drive the "speaking" indicator and segment onset times; they never decide what is decoded. Music, crowd noise and speech over a bed are all heard.

The only gate is digital silence: `DigitalSilenceDetector` treats audio below an RMS of 3e-4 for 2 s as silence, stops feeding the model, and keeps a 320 ms pre-roll so the first syllable after silence is not lost. While silent, nothing is decoded and no timer runs.

The energy VAD's noise floor follows the windowed minimum of frame energy while idle, and its rise during speech is capped by the minimum over the last 10 s, so a steady music bed cannot lift the floor above the speech it carries.

### 3.2 Streaming engine (English)

`StreamingCaptionEngine` drives a streaming Zipformer transducer. Each 320 ms chunk is decoded once on CPU using `SherpaOnnxStreamingOptions.ResolveAutoThreads(physicalCores) = Math.Clamp(physicalCores / 2, 1, 2)` ONNX Runtime threads by default (1–4 override via `Asr.Threads`, Advanced settings) with ONNX Runtime intra/inter-op thread-pool spinning disabled via an atomic 2-line config file (`Provider = "cpu:<asciiSafeConfigPath>"`, falling back safely to `"cpu"` with a warning if no ASCII-safe path exists). On Windows, `AppController` also opts out of process EcoQoS power throttling (`ProcessPowerThrottling`, `StateMask = 0`) while captions run and restores default scheduling on pause/stop.

- **Decoding:** `modified_beam_search`, 4 active paths, BPE contextual biasing with up to 200 hotwords (45 built-in technical terms + prefix-guarded user `Glossary.Entries[].Source`, buffer `≤ 8 KB`), score `2.5` for `≤ 60` terms and `2.0` above. Glossary-derived terms are filtered at build time against an embedded 24,017-byte (`<= 25 KB`) Public Domain folded 24-bit FNV-1a common-English prefix-collision hash table (`HotwordList.PassesPrefixCollisionGuard`, regenerated by `tools/scripts/gen-prefix-guard.py` from Alan Beale's 12Dicts `2of12full.txt` with strict stream bounds + strictly ascending sort-order validation and count-only rejection trace logging) so common-word prefixes (e.g. `TRANSFORMER`/`transportation`, `DATASET`/`data`, `NEXT`) cannot distort everyday speech. If `bpe.vocab` is absent or fails conversion from `bpe.model`, the recognizer automatically falls back to `greedy_search` without hotwords so captions still start.
- **Display stabilization:** `StreamingDisplayStabilizer` applies word-level LocalAgreement-2 to keep committed words append-only for the life of a segment and hold the unstable tail to at most 3 words. Any beam revision of an already-committed word is ignored during partials and preserved across endpoint finalization so viewers never see committed text rewrite.
- **Word-completion hold & glue suffix rendering:** The newest hypothesis word is held back from the displayed tail until another word follows it or it stays unchanged for one chunk (still counting for LocalAgreement-2 and flushed immediately on endpoint/`EndAudio`), except when holding would leave an empty segment completely blank (so the first opening word surfaces immediately on chunk 1 to preserve ~320 ms TTFT). When a beam revision merges the last committed word with the first tail token (e.g. `buzz` + `word` → `buzzword`), `DisplayStabilizerSnapshot.TailAttached` propagates through `PartialUpdatedEvent` and `CaptionLineLayouter` so committed and tail join with zero space, and `BuildFinalText` glues the suffix directly onto the committed prefix while preserving strict character-prefix stability — unless the last committed word already carries trailing punctuation (e.g. `buzz,`), in which case the suffix stays space-separated so punctuation is never glued mid-word (`buzz,word`).
- **Filler filter:** Behind `Asr.HideFillers` (default `true`), `StreamingCaptionText.RemoveFillers` drops standalone English hesitation fillers (`um`, `uh`, `er`, `ah`, `hmm`, `mm`, case-insensitive with attached punctuation, preserving sentence capitalization, transferring any terminal `.`/`?`/`!` from a dropped filler onto the previous kept word, and leaving words like `umbrella` untouched) from committed text (before translation keying) and finals, never touching the live changing tail.
- **Honest decode telemetry:** Flush decodes (`recent: false`) are tracked separately (`Flushes`, `FlushTime`) and excluded from `LastRealTimeFactor` and `AverageRealTimeFactor`; a fixed zero-allocation 64-slot ring reports live chunk `ChunkMsP95` and `ChunkMsMax` in the session health log (`RTF avg X last Y; chunk p95 Z ms max W ms; flushes N`).

| Rule | Value |
|---|---|
| Display commit | word identical across ≥ 2 consecutive decoded chunks and not among the last 2 words (tail ≤ 3 words); newest growing word held ≤ 1 chunk when non-blank |
| Prefix commit | punctuation-aware: bounded punctuation runs BEFORE filler filtering and `SimultaneousPrefixPolicy.Evaluate` whenever committed words grew by ≥ 2, or by ≥ 1 once `1.5 s` dwell elapsed or committed text reached 15 chars (so a period the punctuator only places after seeing the next word is found before that word is published; strictly ≤ 1 call/chunk; skipped on warm-split re-seed), preferring clause/sentence punctuation with ≥ 3 new words; fallback every ≥ 6 new stabilized words or ≥ 1.5 s with ≥ 2 new words |
| Soft endpoint (rule 2) | ≥ 3 unchanged chunks after text → publish sentence final; sessions `< 12 s` (`SoftResetSamples`) stay warm and slice subsequent raw text zero-alloc via span core-character alignment (falling back to core-character count on interior substitutions); sessions `≥ 12 s` flush and reset cleanly at the pause so long streams never drift into mid-sentence rollovers |
| Warm soft split (continuous speech) | During pause-free speech, a zero-shrink sentence-terminal boundary once committed text has ≥ 3 words and ≥ 15 chars (`SoftSplitSentenceMinWords` / `SoftSplitSentenceMinChars`) when the segment began at a sentence start (start of an utterance or after a sentence-end split), or ≥ 80 chars (`SoftSplitContinuationSentenceMinChars`) when it began mid-sentence after a cap or rollover, so Rule 1 keeps short continuation fragments together during continuous speech (a pause or end-of-input may finalize a shorter fragment); or the 200-char committed segment cap (`MaxCommittedSegmentChars`; deferred up to +30 chars, i.e. `< 230` chars, while the last committed word is mid-glue) publishes a bounded final and re-seeds the next segment with remaining tail words (carrying half the dwell interval, with formatting deferred until the next eligible chunk, which may still have the same raw hypothesis) WITHOUT resetting the native ASR stream, preserving full 20/24 s ASR context |
| Reset (rule 1) | ≥ 8 unchanged chunks with no text → silent reset |
| Maximum utterance | after 20 s of continuous speech without a pause, the first chunk that adds no word (a gap between words) → final, native reset, and a continuation segment |
| Hard cap | 24 s → final and a fresh model session before more audio is accepted, even when the text stopped changing (native state stays bounded) |

Abbreviations: the sentence-start split trusts the punctuator's period, so a punctuator that writes `dr.` would split `Yesterday I met dr. | Smith at the new clinic …` once the slice has 3 words and 15 chars. The risk is low in practice because the streaming English model spells such tokens out ("doctor", "three point one four"), and the split never reorders or drops words; the next segment just carries the rest of that sentence.

A dropped capture buffer commits what is on screen and resets the model state without ending the "speaking" state, so a short overflow does not split the caption visually.

#### 3.2.1 Punctuation and casing

The default English streaming path pairs Zipformer with an optional CNN-BiLSTM online punctuation and true-casing model (`sherpa-online-punct-en`, `Edge-Punct-Casing`, Apache-2.0, ~7.5 MB int8 ONNX, 1 thread, ORT spinning off).

- **Bare-word input sanitizing & casing guard:** `SherpaOnnxPunctuator.Restore` strips attached punctuation and lowercases both `committedText` and `leftContext` before invoking the model so re-punctuating never stacks repeated marks (`sure..`, `,,,,`). `PunctuationGuard.ValidateAndExtract` rejects any token with more than one trailing punctuation character and allows ALL-CAPS only for allowlisted acronyms (`HotwordList`, user glossary 2–5-letter ALL-CAPS tokens, and `StreamingCaptionText` rewrites; words like `us`, `it`, `um` are never upper-cased).
- **Formatting freeze:** `StreamingDisplayStabilizer` freezes committed words older than `FormatWindow = 4` (`i < CommittedWordCount - 4`). Both live prefix punctuation (at ≥ 2 committed-word cadence, at most 1 call per decoded chunk) and `FormatFinalUtterance` send only the unfrozen suffix plus bounded bare left context (`≤ 2` prior sentences + frozen prefix, `≤ 400` chars), keeping frozen words verbatim with no second-pass re-punctuation at endpoint.
- Single-pass committed-prefix rewrites normalize spelled-out acronyms (`O N N X` → `ONNX`, `C U D A` → `CUDA`, `NODE J S` → `Node.js`, `POSTGRES Q L` → `PostgreSQL`) and canonical technical/glossary casing without regular expressions on the hot path.
- Lazy-loaded when English captions start and disposed on stop (followed by native heap trim). If the punctuation pack is missing or fails to load, the engine falls back cleanly to rule-based sentence/glossary casing without interrupting captions.

### 3.3 Windowed Whisper engine (other languages, auto-detect)

`CaptionEngine` decodes a sliding window with Whisper and stabilises it with LocalAgreement-2.

- The window is fed continuously and never exceeds 8 s; text is committed at 6 s (at a word boundary when the model gives word timings, otherwise at the window edge).
- Partial decodes run every `max(1 s, 1.3 × last decode time)`, capped at 2.5 s. There is no exponential back-off.
- At most one final waits behind the decode in flight. A second final is merged into the waiting one instead of queueing (the merged final covers at most 16 s of audio), so a slow model falls behind by one window, not by a growing backlog.
- Committed LocalAgreement-2 prefixes are reported with each partial, so translation can start before the window ends.

**Auto-detect.** The spoken language is identified once: two agreeing detections, or one confident long window, pin it. While only music is heard, decoding continues provisionally in English (unless the target is English) and detection retries on the first window with text. When the pinned language is English and the streaming model is installed, the run restarts on the streaming engine. The user's "auto-detect" setting is kept; only the running session is locked, and it lasts until captions are stopped, the audio source changes or the languages change. Pause and resume keep it.

### 3.4 Fresh install

Setup preselects English as the spoken language, the default LibriSpeech + GigaSpeech streaming English model (`sherpa-zipformer-en-giga-int8`), and the online English punctuation pack (`sherpa-online-punct-en`). On machines with less than 8 GB of RAM when local Opus-MT translation is active, `AsrModelAdvisor` automatically selects the lower-RAM Light streaming model (`sherpa-zipformer-en-int8`), and existing installations that already have only the Light pack continue working without interruption. Auto-detect stays one click away. An auto-detect source that was never chosen by the user (older versions preselected it) moves to English once the streaming model is installed. At start the log records one line such as `ASR engine active: StreamingZipformer (sherpa-zipformer-en-giga-int8); source en.`

Setup recommends MiniMax Cloud for live Vietnamese translation when connected. Enter a key and optionally test it before confirming. The app saves the key in the Windows secret store and sends recognized caption text to the MiniMax API. Audio stays on the PC. With a downloaded offline pack, translation can continue locally when the remote request fails or stalls. Skip or continue without a key to use offline translation: Offline (Standard) on PCs with at least 8 GB of RAM, Offline (Light) below that; the skip button names the tier it will use.

While captions translate offline and no online key is saved, a short localized hint suggests pasting a MiniMax key in three places: under the Offline choice in setup, as a tray item that opens the Translation page, and once per app run as an 8 s overlay badge on caption start. The badge uses one one-shot timer that exists only while it shows, never takes focus and keeps the overlay click-through. Every surface hides as soon as a key is saved, the mode shows source only, or captions stop. A translation-unavailable badge takes precedence over the hint.

### 3.5 Translation

The local and remote translators receive committed source prefixes while the speaker continues. The scheduler keeps one pending prefix and one pending final. A pending final merges with the next final when both use the same language, the pending text is at most 800 ms old, and the joined text fits in 180 characters. Otherwise the latest final takes the slot. Pending work older than 1.2 s expires when a newer segment exists. The pipeline reports dropped and merged work in its metrics.

Local translation uses one in-flight call and a zero minimum pacing interval. The measured local call time guides prefix pacing. A final covering the same words as a completed prefix reuses its translation.

Remote providers use up to three concurrent requests. Two accommodate overlapping live segments and the third absorbs a burst or an idle-capacity refinement. A fresh streaming result can advance the overlay before an earlier request completes. Earlier completions remain available in history.

MiniMax uses a compact subtitle prompt with up to three recent bilingual pairs and only glossary entries matched in the current text. User terms take precedence over the built-in technical glossary. The client requests low reasoning effort, split reasoning, and a 256-token completion limit. With an installed fallback pack, the primary gets 1.8 s to produce its first visible text and a 5 s total streaming window.

English-to-Vietnamese Opus-MT inference replaces up to eight glossary terms and version identifiers with short placeholders per input sentence. The decoder runs greedily with per-token cancellation. The adapter restores technical spellings and removes duplicate placeholder echoes before validation.

The offline English-to-Vietnamese leg follows a RAM policy. Automatic selection uses the Standard pack (`opus-mt-tc-big-en-vi`) on PCs with at least 8 GB of physical RAM and the Light pack (`opus-mt-en-vi`) below that. The user can pick Standard or Light explicitly. A Standard pack that is missing or fails to load falls back to Light and logs a warning; it never blocks captions. The translator loads on caption start, unloads on stop, and runs with at most 2 intra-op threads next to the 2-thread speech model.

Marian models stop at the first end-of-sentence token, so a single decode of `"Okay. So today we test…"` loses the second sentence. An input that fits one segment (400 characters, which covers every live prefix and local refinement) and holds an inner sentence end is split into sentences; titles such as `Dr.`, dotted abbreviations such as `U.S.` or `e.g.`, and single-letter initials are not sentence ends. Completed leading sentences come from a 16-entry cache; the rest are decoded as separate segments of one native batch, so a prefix still costs one native call. The trailing sentence is still being spoken and is never served from the cache. Longer inputs keep the packed sentence segmentation.

A finished sentence that spans multiple committed chunks can be translated again on spare capacity. Streaming finals report whether they end a sentence, so a sentence-ending final triggers refinement even when it carries no terminal punctuation. The scheduler keeps just one refinement pending, expires stale work, and uses local refinement only at idle with a smoothed call time of 1.2 s or less (local refinements are capped at 300 characters, consistent with the 1.5 s p95 budget). Every skipped refinement is counted in the dropped-refinement metric. A same-segment local provisional translation shorter than 55% of the visible preview is held back, so live Vietnamese never visibly shrinks.

Every 30 s while captions run, the session log writes a numbers-only health line: translations by kind (prefix, final, refine) with stale and refinement drops, commit-to-translation p50/p95/last, final-to-translation p50/last, failures, and the translator label with the offline tier. It never contains transcript text.

### 3.6 Presentation

- **2-line roll-up model:** `CaptionLineLayouter` appends committed words to the active bottom line without re-wrapping previously placed committed words. When the next committed word overflows, the bottom line rolls up into the top line (a single 150 ms vertical translate animation with no opacity flash) and a new empty bottom line begins. Once rolled, the top line is immutable.
- **Measured wrapping and steady geometry:** Line breaks use a cached per-word glyph-advance measurer (`GlyphTypeface.AdvanceWidths`, bounded to 512 entries on WPF, with cell-width fallback in headless core tests). Text is drawn left-aligned inside a centred fixed-width block so appending words never shifts earlier words sideways. `FitScale` stays `1.0` for fitted lines and scales down only a single unbreakable token wider than the block.
- **Calm unstable tail:** The unstable tail (`≤ 3` words) is drawn at a constant `0.75` opacity. Promoting a tail word to committed changes its brush directly with `CaptionMotionKind.None` (no per-chunk opacity snap or settle pulse).
- **In-place punctuation refinement:** A case/punctuation-only update on committed words re-measures only the bottom line (never the rolled top line). Live translation emission is keyed by `(segmentId, committedWordCount)`, so casing/punctuation-only updates do not re-trigger partial translation; the sentence-end final carries the punctuated text to sentence refinement.
- **Translation mode is never blank.** If a segment has no translation 600 ms after its source first appeared, its source text is shown dimmed in the translation line and swapped in place when the translation arrives.
- A newer translation replaces a provisional line within a single snapshot. If a provisional translation fails without a replacement, the presenter retracts it.
- In Dual mode, live translation advances as soon as matching text is ready and accepts recent translations within the display expiry. Late results behind the live watermark are written to history.
- A sentence refinement can replace the visible final once if it fits the current lines. A refinement that needs fewer lines keeps every line ID and clears the trailing slot, which the next text fills without scrolling. The presenter publishes a zero-scroll update, the overlay uses `CaptionMotionKind.None` for the text change, and history receives the refined translation patch.

---

## 4. Resource bounds

| Resource | Bound |
|---|---|
| Captured audio waiting for the engine | the `AudioPath` ring (2 s); overflow is counted and skipped, never buffered |
| Whisper window | 8 s |
| Whisper finals waiting | 1 (merged, at most 16 s of audio) |
| Streaming ASR model (`sherpa-zipformer-en-giga-int8`) | ≈ 240 MB RSS on Linux (Source-mode private working set `≤ 400 MB`, Dual + local Opus-MT private working set `≤ 550 MB` enforced on Windows CI) |
| Offline translation pack | Light (`opus-mt-en-vi`, below 8 GB RAM, with the same 512 MiB reporting slack as the speech-model tier): Dual `≤ 550 MB` private; Standard (`opus-mt-tc-big-en-vi`, 8 GB or more): Dual `≤ 650 MB` private. The Windows CI overlay gate installs both packs, runs the tier the runner's RAM selects and applies that tier's ceiling; unloaded on stop (post-stop release `≥ 150 MB`) |
| Local sentence cache | 16 entries (source `≤ 400` chars, translation `≤ 800` chars), guarded by the model gate, cleared when the loaded packs change and on unload or dispose |
| Commit-to-translation telemetry | 16 pending commits + one fixed sample ring of the tracker window (256 samples); zero allocations while recording |
| Offline hint timer | one one-shot 8 s timer, alive only while the overlay hint shows, at most once per app run |
| Online punctuation model (`sherpa-online-punct-en`) | ≈ 8 MB RSS; `≤ 2` sentences / `400` chars left context; disposed on stop |
| Contextual biasing hotwords | `≤ 200` terms (`≤ 8 KB` UTF-8 buffer), rebuilt only on session start; 24,017 B (`<= 25 KB`) Public Domain 24-bit prefix-collision hash table |
| Display stabilizer (`StreamingDisplayStabilizer`) | fixed `128`-word pre-allocated arrays for a `≤ 24 s` utterance; `FormatWindow = 4` unfrozen words; zero allocations on settled unchanged chunks |
| Streaming utterance | 12 s soft-reset pause cap, 20 s word-gap rollover, 24 s hard cap; warm soft splits bound live translation segments at ≥ 3-word / ≥ 15-char sentence ends (≥ 80 chars in a segment that began mid-sentence) or 200 chars (`< 230` chars if mid-glue) without resetting the native stream (`≤ 256` published raw words) |
| Live chunk decode latency ring | fixed `long[64]` ring + pre-allocated scratch (zero hot-path allocations); flush decodes excluded from live RTF |
| Pending live work | 1 final and 1 prefix |
| In-flight translations | 1 local or 3 remote |
| Coalesced final request | 180 characters |
| Pending sentence refinement | 1 |
| Sentence buffer | 4 chunks and 600 characters (local refinements skipped above 300 characters so the single local slot never stalls) |
| Bilingual prompt context | 3 completed pairs |
| Translations shown in Dual mode | last 4 segments |

The audio hot path (`FeedAudio`, `DigitalSilenceDetector`, `SimultaneousPrefixPolicy`) allocates no managed memory per frame. Timers are armed only for a pending deadline and disarmed when idle, so a silent session has no active timers. Events are raised outside locks.

---

## 5. Verification

Tests run on fake clocks with no sleeps and are deterministic across repeated runs. They cover: continuous speech over music with no pause producing prefix translations before any final; endpoint, reset, rollover and hard-cap rules; buffer overflow without losing the speaking state; the fixed Whisper step and the single merged final; one-shot language identification and the lock to the streaming engine; the unified prefix scheduling rules for local and remote translators; never-blank Translation mode; late translations in Dual mode; the fresh-install Setup path; zero hot-path allocations; and no active timers when idle.

The translation lag gate measures time from committed English to matching Vietnamese at the presenter snapshot. Its fake-clock budget is 1.5 s at p95. Stall tests verify one pending final and exercise drop and merge counters. Streaming tests check remote overlap and late-history delivery. The refinement tests check line identity, scroll delta, and history patches. A 30-segment English-to-Vietnamese corpus covers technical terms and five chunked sentences. The Opus-MT gate checks term preservation, validation failures, and output integrity when the native pack is available.

The Windows CI overlay proof gate (`OverlayRealtimeProofGateTests`) verifies the end-to-end streaming English path (`sherpa-zipformer-en-giga-int8` + beam 4 + hotwords + `sherpa-online-punct-en`) through the real capture resampler, pipeline, presenter, and overlay view model:

- **Google FLEURS 3-clip real human speech** (peak-normalised to `−3 dBFS`, clean and `−16 dB` continuous music bed): clean WER `< 12%`, music-bed WER `< 18%`, and Source-mode private working set `≤ 400 MB`.
- **4-minute continuous talk + `−16 dB` music bed** (Dual + local Opus-MT): first overlay text `≤ 1000 ms`, max overlay update gap `≤ 1500 ms`, `0` coverage holes `> 3 s`, `0` committed-text rewrites, Dual + Opus-MT private working set `≤ 550 MB`, and post-unload private memory `≤ 200 MB`.
- **Fresh-install setup & auto-detect lock:** verifies first-run defaults (`sherpa-zipformer-en-giga-int8`, `sherpa-online-punct-en`, `opus-mt-en-vi`) and single-switch English lock on `source=auto`.
