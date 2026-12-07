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

Setup preselects English as the spoken language and the streaming English model, and queues the English → target translation pack with it. Captions start once both are installed, so the first caption a new user sees is already translated. Auto-detect stays one click away. An auto-detect source that was never chosen by the user (older versions preselected it) moves to English once the streaming model is installed. At start the log records one line such as `ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.`

### 3.5 Translation: one prefix path for every translator

`TranslationScheduler` treats the local Opus-MT translator and remote providers the same way: committed source prefixes are translated while the speaker continues, and finals replace them.

**Local (one model instance):**

- One prefix in flight and one pending; a newer prefix replaces the pending one (latest wins).
- A local prefix call is never cancelled; its result is still the best translation available when it lands.
- Prefix calls start no closer together than `max(1.5 s, 1.25 × average call time)`, measured from live call times.

**Remote:**

- Tokens are streamed to the overlay as they arrive.
- An in-flight prefix is cancelled for a newer one only if it has produced no tokens and is younger than 400 ms.
- The second concurrent slot is reserved for finals.

**Finals:**

- Translated in order. Two or more queued finals are coalesced into one request of at most 400 characters.
- A final whose text matches the last translated prefix reuses that translation without a call.
- A new final does not cancel the prefix translation that is producing output for it.
- A failure reported for a segment older than one already showing its translation raises no "translation unavailable" badge.

There is no partial-translation latency budget, no throughput gate and no debounce: pacing comes from the in-flight limit and the interval above.

### 3.6 Presentation

- **Translation mode is never blank.** If a segment has no translation 600 ms after its source first appeared, its source text is shown dimmed in the translation line and swapped in place when the translation arrives.
- **Provisional translations are replaced, never duplicated.** A provisional translation, streamed or from the local model, is retracted before a later segment's translation (or a final covering both segments) is shown, and when its own final fails.
- **Dual mode** accepts translations for the last four segments that are still within the display expiry; a late translation of an older segment is placed before the live one.
- **Monotonic per segment.** A translation never replaces a newer translation of the same segment.

---

## 4. Resource bounds

| Resource | Bound |
|---|---|
| Captured audio waiting for the engine | the `AudioPath` ring (2 s); overflow is counted and skipped, never buffered |
| Whisper window | 8 s |
| Whisper finals waiting | 1 (merged, at most 16 s of audio) |
| Streaming utterance | 10 s hard cap |
| Prefix translations | 1 in flight + 1 pending (local) |
| Coalesced final request | 400 characters |
| Translations shown in Dual mode | last 4 segments |

The audio hot path (`FeedAudio`, `DigitalSilenceDetector`, `SimultaneousPrefixPolicy`) allocates no managed memory per frame. Timers are armed only for a pending deadline and disarmed when idle, so a silent session has no active timers. Events are raised outside locks.

---

## 5. Verification

Tests run on fake clocks with no sleeps and are deterministic across repeated runs. They cover: continuous speech over music with no pause producing prefix translations before any final; endpoint, reset, rollover and hard-cap rules; buffer overflow without losing the speaking state; the fixed Whisper step and the single merged final; one-shot language identification and the lock to the streaming engine; the unified prefix scheduling rules for local and remote translators; never-blank Translation mode; late translations in Dual mode; the fresh-install Setup path; zero hot-path allocations; and no active timers when idle.
