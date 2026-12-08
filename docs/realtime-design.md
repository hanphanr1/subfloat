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

[sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) runs streaming Zipformer transducers: audio is consumed in fixed chunks, each decoded exactly once, and the hypothesis only grows. Its endpoint detector has three rules: rule 1 ends an utterance after a long stretch of trailing silence with no text, rule 2 after a shorter trailing silence once text exists, and rule 3 when the utterance reaches a maximum length. SubFloat counts unchanged model chunks instead of measuring silence, so the rules hold under music.

### 1.5 Moonshine

[Moonshine](https://github.com/usefulsensors/moonshine) is an encoder-decoder model whose compute scales with the input length instead of a fixed 30 s window, aimed at short live segments. It is a candidate for a future non-English streaming path; SubFloat does not ship it today.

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

`StreamingCaptionEngine` drives a streaming Zipformer transducer. Each 320 ms chunk is decoded once.

| Rule | Value |
|---|---|
| Prefix commit | every ≥ 6 new words, or ≥ 1.5 s with ≥ 2 new words, or at clause or sentence punctuation |
| Endpoint (rule 2) | ≥ 3 unchanged chunks after text → final |
| Reset (rule 1) | ≥ 8 unchanged chunks with no text → silent reset |
| Maximum utterance | after 6 s, the first chunk that adds no word (a gap between words) → final and a continuation segment |
| Forced rollover | 8 s → final and a continuation segment, even mid-word-stream |
| Hard cap | 10 s → final and a fresh model session before more audio is accepted, even when the text stopped changing |

A dropped capture buffer commits what is on screen and resets the model state without ending the "speaking" state, so a short overflow does not split the caption visually.

### 3.3 Windowed Whisper engine (other languages, auto-detect)

`CaptionEngine` decodes a sliding window with Whisper and stabilises it with LocalAgreement-2.

- The window is fed continuously and never exceeds 8 s; text is committed at 6 s (at a word boundary when the model gives word timings, otherwise at the window edge).
- Partial decodes run every `max(1 s, 1.3 × last decode time)`, capped at 2.5 s. There is no exponential back-off.
- At most one final waits behind the decode in flight. A second final is merged into the waiting one instead of queueing (the merged final covers at most 16 s of audio), so a slow model falls behind by one window, not by a growing backlog.
- Committed LocalAgreement-2 prefixes are reported with each partial, so translation can start before the window ends.

**Auto-detect.** The spoken language is identified once: two agreeing detections, or one confident long window, pin it. While only music is heard, decoding continues provisionally in English (unless the target is English) and detection retries on the first window with text. When the pinned language is English and the streaming model is installed, the run restarts on the streaming engine. The user's "auto-detect" setting is kept; only the running session is locked, and it lasts until captions are stopped, the audio source changes or the languages change. Pause and resume keep it.

### 3.4 Fresh install

Setup preselects English as the spoken language and the streaming English model. Auto-detect stays one click away. An auto-detect source that was never chosen by the user (older versions preselected it) moves to English once the streaming model is installed. At start the log records one line such as `ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.`

Setup recommends MiniMax Cloud for live Vietnamese translation when connected. Enter a key and optionally test it before confirming. The app saves the key in the Windows secret store and sends recognized caption text to the MiniMax API. Audio stays on the PC. With a downloaded offline pack, translation can continue locally when the remote request fails or stalls. Skip or continue without a key to use Offline (Basic) with the Opus-MT pack.

### 3.5 Translation

The local and remote translators receive committed source prefixes while the speaker continues. The scheduler keeps one pending prefix and one pending final. A pending final merges with the next final when both use the same language, the pending text is at most 800 ms old, and the joined text fits in 180 characters. Otherwise the latest final takes the slot. Pending work older than 1.2 s expires when a newer segment exists. The pipeline reports dropped and merged work in its metrics.

Local translation uses one in-flight call and a zero minimum pacing interval. The measured local call time guides prefix pacing. A final covering the same words as a completed prefix reuses its translation.

Remote providers use up to three concurrent requests. Two accommodate overlapping live segments and the third absorbs a burst or an idle-capacity refinement. A fresh streaming result can advance the overlay before an earlier request completes. Earlier completions remain available in history.

MiniMax uses a compact subtitle prompt with up to three recent bilingual pairs and only glossary entries matched in the current text. User terms take precedence over the built-in technical glossary. The client requests low reasoning effort, split reasoning, and a 256-token completion limit. With an installed fallback pack, the primary gets 1.8 s to produce its first visible text and a 5 s total streaming window.

English-to-Vietnamese Opus-MT inference replaces up to eight glossary terms and version identifiers with short placeholders per input sentence. The decoder runs greedily with per-token cancellation. The adapter restores technical spellings and removes duplicate placeholder echoes before validation.

A finished sentence that spans multiple committed chunks can be translated again on spare capacity. The scheduler keeps just one refinement pending, expires stale work, and uses local refinement only at idle with a measured mean call time of 450 ms or less.

### 3.6 Presentation

- **Translation mode is never blank.** If a segment has no translation 600 ms after its source first appeared, its source text is shown dimmed in the translation line and swapped in place when the translation arrives.
- A newer translation replaces a provisional line within a single snapshot. If a provisional translation fails without a replacement, the presenter retracts it.
- In Dual mode, live translation advances as soon as matching text is ready and accepts recent translations within the display expiry. Late results behind the live watermark are written to history.
- A sentence refinement can replace the visible final once if it fits the current lines. The presenter preserves the line IDs and publishes a zero-scroll update. The overlay uses `CaptionMotionKind.None` for the text change, and history receives the refined translation patch.

---

## 4. Resource bounds

| Resource | Bound |
|---|---|
| Captured audio waiting for the engine | the `AudioPath` ring (2 s); overflow is counted and skipped, never buffered |
| Whisper window | 8 s |
| Whisper finals waiting | 1 (merged, at most 16 s of audio) |
| Streaming utterance | 10 s hard cap |
| Pending live work | 1 final and 1 prefix |
| In-flight translations | 1 local or 3 remote |
| Coalesced final request | 180 characters |
| Pending sentence refinement | 1 |
| Sentence buffer | 4 chunks and 300 characters |
| Bilingual prompt context | 3 completed pairs |
| Translations shown in Dual mode | last 4 segments |

The audio hot path (`FeedAudio`, `DigitalSilenceDetector`, `SimultaneousPrefixPolicy`) allocates no managed memory per frame. Timers are armed only for a pending deadline and disarmed when idle, so a silent session has no active timers. Events are raised outside locks.

---

## 5. Verification

Tests run on fake clocks with no sleeps and are deterministic across repeated runs. They cover: continuous speech over music with no pause producing prefix translations before any final; endpoint, reset, rollover and hard-cap rules; buffer overflow without losing the speaking state; the fixed Whisper step and the single merged final; one-shot language identification and the lock to the streaming engine; the unified prefix scheduling rules for local and remote translators; never-blank Translation mode; late translations in Dual mode; the fresh-install Setup path; zero hot-path allocations; and no active timers when idle.

The translation lag gate measures time from committed English to matching Vietnamese at the presenter snapshot. Its fake-clock budget is 1.5 s at p95. Stall tests verify one pending final and exercise drop and merge counters. Streaming tests check remote overlap and late-history delivery. The refinement tests check line identity, scroll delta, and history patches. A 30-segment English-to-Vietnamese corpus covers technical terms and five chunked sentences. The Opus-MT gate checks term preservation, validation failures, and output integrity when the native pack is available.
