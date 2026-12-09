# Real-Audio Continuous Replay Fixture Provenance

This directory contains lightweight metadata, reference text, and a per-second RMS verification envelope (`< 20 KB` total) for SubFloat's automated continuous real-audio replay proof gate. The upstream MP3 files and the rendered `~86 MB` 48 kHz stereo IEEE float32 WAV mix are **never committed to git**; they are fetched on demand into `${SUBFLOAT_FIXTURE_DIR:-~/work/_tools/subfloat-fixtures}/replay/` and verified by `tools/fixtures/fetch-replay-fixture.sh`. These test assets are not shipped with the application binary.

## Upstream sources and licences

### 1. Continuous human speech (`hwhap424.mp3` & `nasa424_ref.txt`)

- **Work:** NASA Johnson Space Center, *Houston We Have a Podcast*, Episode 424, *"AI at NASA"* (host Nilufar Ramji; guest Kevin Murphy, NASA Acting Chief Data and AI Officer; 44.1 kHz stereo MP3, 96 kbps).
- **Licence:** **Public Domain** — work of the United States federal government (17 U.S.C. §105; NASA Media Usage Guidelines, <https://www.nasa.gov/nasa-brand-center/images-and-media/>). The selected excerpt (`234.60 s` to `458.90 s`) contains speech only and excludes the podcast's intro/outro music stings.
- **Pinned audio URL:** `https://traffic.megaphone.fm/NATIONALAERONAUTICSANDSPACEADMINISTRATION8144252345.mp3` (`25,548,784` bytes, SHA-256 `b01e757dc9e3500c8827b05bd592c1f9d8a975946c0d84dc6907155bdd668b41`).
- **Official reference transcript:** <https://www.nasa.gov/podcasts/houston-we-have-a-podcast/ai-at-nasa/>.
  - Extracted span committed as `nasa424_ref.txt` (`598` words, `3,465` bytes, SHA-256 `c8d6902599520c124ee57824cd49da56d0046909d8b3cf84052ab4afed87a5af`): from `"Sure, artificial intelligence is typically used as a pretty broad term."` through `"…that model could only be used for understanding how burn scars looked in specific types of imagery."` with speaker-name headings stripped and whitespace collapsed.
  - **Reference caveat:** NASA's official transcript is lightly edited for readability (a few spoken disfluencies and repeated function words such as `"of of"` or `"and and"` are smoothed out). Replay-gate English WER is reported honestly against this official text without alteration.

### 2. Instrumental background music bed (`Wallpaper.mp3`)

- **Work:** *"Wallpaper"* by Kevin MacLeod (3:40, 44.1 kHz stereo MP3, 320 kbps).
- **Licence:** Creative Commons Attribution 4.0 International (**CC BY 4.0**, <https://creativecommons.org/licenses/by/4.0/>).
- **Required attribution:**
  > "Wallpaper" Kevin MacLeod (incompetech.com)
  > Licensed under Creative Commons: By Attribution 4.0 License
  > http://creativecommons.org/licenses/by/4.0/
- **Pinned audio URL:** `https://incompetech.com/music/royalty-free/mp3-royaltyfree/Wallpaper.mp3` (`8,804,339` bytes, SHA-256 `9fa810e5193c88f1b360537366f210f16c2588106d5292f0659e9957fa274f96`).
- **Changes made (per CC BY 4.0):** Resampled to 48,000 Hz stereo, looped seamlessly to match the `224.30 s` speech excerpt, attenuated to `15 dB` below the normalized speech mean level (`-20.1 dB`), and mixed with the speech excerpt solely for local automated speech-recognition testing.

## Exact render and verification procedure

`tools/fixtures/fetch-replay-fixture.sh` performs the following reproducible steps:

1. Downloads `hwhap424.mp3` and `Wallpaper.mp3` with resumable retries (`curl -sSfL -C - --retry 3 -m 900`) into `${SUBFLOAT_FIXTURE_DIR:-~/work/_tools/subfloat-fixtures}/replay/` and verifies both exact byte counts and SHA-256 digests against `replay-manifest.json`.
2. Extracts `234.60 s .. 458.90 s` (`224.30 s`) from `hwhap424.mp3` as temporary 44.1 kHz stereo float32 WAV (`nasa_clip.wav`), measures speech peak/mean and music mean with `ffmpeg -af volumedetect`, normalizes speech peak to `-3.0 dBFS`, and sets the music bed to `15.0 dB` below normalized speech mean.
3. Mixes speech and looped music at 48,000 Hz stereo IEEE float32 (`pcm_f32le`) using FFmpeg's portable built-in `swr` resampler (`aresample=48000:resampler=swr`), trimmed to exactly `10,766,400` frames (`224.30 s`), removes temporary `nasa_clip.wav`, and verifies both the overall full-clip RMS is within `±0.05 dB` and every per-second RMS bucket (`225` values) is within `±0.25 dB` of `nasa424_envelope.json` (accommodating the measured `0.111 dB` worst-second MP3 decoder priming offset between FFmpeg 9.1 and FFmpeg git-master while locking down full-clip gain/mix accuracy and catching any level, trim, or corruption error).

```bash
# Fetch, render (if needed), and verify source SHA-256s + frame count + RMS envelope:
bash tools/fixtures/fetch-replay-fixture.sh --verify
```
