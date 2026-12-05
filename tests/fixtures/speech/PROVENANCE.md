# Synthetic Speech Fixtures Provenance

All WAV files in this directory are **synthetic speech** generated from original, self-authored sentences created specifically for SubFloat's automated test suite. No third-party media recordings, copyrighted scripts, real brands, or logos are included.

## Language scope

Only English (`en`) and Vietnamese (`vi`) speech fixtures are committed. Japanese (`ja`), Korean (`ko`), and Chinese (`zh`) speech audio is intentionally omitted because publicly available Piper voices for those languages use non-commercial or unclear dataset licences; those languages are tested at the text level only.

The `>= 35 s` long-speech test input is **not** committed to the repository. It is assembled in memory at test time by `tests/SubFloat.Core.Tests/Fixtures/FixtureAudio.cs` by concatenating the committed English utterances.

## Synthesis toolchain

Piper is a build-time fixture-generation tool only; neither Piper nor any voice model weights are shipped with SubFloat or committed to this repository.

- **Synthesiser:** `piper-tts==1.9.0` (invoked via `uvx`, GPL-3.0-or-later; build-time tool only)
- **Resampling:** `ffmpeg` (`-ar 16000 -ac 1 -f s16le -acodec pcm_s16le`) from native 22,050 Hz mono to canonical 16,000 Hz mono PCM16 RIFF/WAVE
- **Inference flag:** `--noise-w-scale 0` for deterministic phoneme duration; leading silence 240 ms, trailing silence 300 ms, inter-segment pause 1,200 ms for the segmentation fixture
- **Regeneration script:** `tools/fixtures/make-speech-fixtures.sh`

### Exact regeneration commands

Regenerate WAV files in place and refresh `scripts.json`:

```bash
./tools/fixtures/make-speech-fixtures.sh --update-manifest
```

Verify reproducible duration (`+/- 50 ms`) from a clean temporary cache without modifying the working tree:

```bash
TMP_OUT="$(mktemp -d)"
./tools/fixtures/make-speech-fixtures.sh --out-dir "$TMP_OUT" --verify
rm -rf "$TMP_OUT"
```

## Pinned voice models

Voices are fetched by pinned commit SHA from `https://huggingface.co/rhasspy/piper-voices` at revision `0e65c26a78e9a841beb05f417d0240aca74d38cb` (repository licence: MIT). Every downloaded voice file is SHA-256 verified by `tools/fixtures/make-speech-fixtures.sh` before synthesis.

| Voice | File | Bytes | SHA-256 | Training dataset & licence |
|---|---|---:|---|---|
| `en_US-ljspeech-medium` | `en/en_US/ljspeech/medium/en_US-ljspeech-medium.onnx` | 63,531,379 | `6f52a751e2349abe7a76735eb09dc1875298c77ea2342ffd2fef79ff81b87f22` | LJ Speech Dataset — Public Domain |
| `en_US-ljspeech-medium` | `en/en_US/ljspeech/medium/en_US-ljspeech-medium.onnx.json` | 4,972 | `141d612cc0a95ed7efc1ca936b845c2364967f2e9217c5dbfcf69fc4d6c65860` | LJ Speech Dataset — Public Domain |
| `vi_VN-vais1000-medium` | `vi/vi_VN/vais1000/medium/vi_VN-vais1000-medium.onnx` | 63,221,984 | `0567643f67b8329a46b3f0b549befc58e1e7e21ef558677768068d23a41d8471` | VAIS-1000 Vietnamese Speech Synthesis Corpus — CC BY 4.0 |
| `vi_VN-vais1000-medium` | `vi/vi_VN/vais1000/medium/vi_VN-vais1000-medium.onnx.json` | 6,197 | `19240ab1eb13e5eb9c7dd00f9d1de5db08ff88d591c5008cbd24f1a25f51e13a` | VAIS-1000 Vietnamese Speech Synthesis Corpus — CC BY 4.0 |

## Licences and CC BY 4.0 attribution

- **LJ Speech Dataset (English voice `en_US-ljspeech-medium`):** Public Domain (<https://keithito.com/LJ-Speech-Dataset/>). Voice model package published in `rhasspy/piper-voices` under MIT.
- **VAIS-1000 Vietnamese Speech Synthesis Corpus (Vietnamese voice `vi_VN-vais1000-medium`):** Licensed under Creative Commons Attribution 4.0 International (**CC BY 4.0**, <https://creativecommons.org/licenses/by/4.0/>). Source dataset: *VAIS-1000: Vietnamese Speech Synthesis Corpus* (<https://ieee-dataport.org/documents/vais-1000-vietnamese-speech-synthesis-corpus>), finetuned in `rhasspy/piper-voices` from the U.S. English `hifi_tts_92` base model (Hi-Fi TTS reader 92, Cori Samuel, CC BY 4.0). The committed Vietnamese fixture WAVs (`vi_morning_market.wav` and `vi_train_station.wav`) are synthetic outputs generated from `vi_VN-vais1000-medium`, trimmed of excess silence, padded, and resampled to 16 kHz mono PCM16.

## Committed fixture files

All files are 16 kHz mono PCM16 RIFF/WAVE, each under 1 MB, total 1,722,612 bytes (1.723 MB, within the 2.5 MB budget).

| File | Lang | Role | Voice | Duration (ms) | Onset (ms) | Bytes | SHA-256 |
|---|---|---|---|---:|---:|---:|---|
| `en_weather_forecast.wav` | `en` | `utterance` | `en_US-ljspeech-medium` | 10530 | 260 | 337,004 | `731236a767ca300bebd3aafa74d37074647173a140a9c03be8f196a33293d86f` |
| `en_kitchen_recipe.wav` | `en` | `utterance` | `en_US-ljspeech-medium` | 10000 | 240 | 320,044 | `9fc5c229586e5ec802da6faea5c94bfb8967f787fdd3569a819333dcc0bbf270` |
| `en_library_schedule.wav` | `en` | `utterance` | `en_US-ljspeech-medium` | 10400 | 240 | 332,844 | `628f41d30e73746c45707a353eb15498686786a43907b81b6591960359fe0cba` |
| `en_pauses_segments.wav` | `en` | `segmentation` | `en_US-ljspeech-medium` | 9050 | 260 | 289,644 | `aa80730a00e0859718d1dedb670e0ed1ffce636e661195eb668cc97f97aa23be` |
| `vi_morning_market.wav` | `vi` | `utterance` | `vi_VN-vais1000-medium` | 6960 | 260 | 222,776 | `4bd201566779b2e52c7f6f2634e5153fba201addd8b67be0b23c475e5b5d4ec8` |
| `vi_train_station.wav` | `vi` | `utterance` | `vi_VN-vais1000-medium` | 6883 | 240 | 220,300 | `914be8deac775f786e2f1bc529839d00dd29aa7e4183e0eca641875312dcea35` |

### Verbatim fixture texts

- `en_weather_forecast.wav`: Good evening everyone. Tomorrow morning brings clear skies across the northern valley, followed by light afternoon rain near the coast and mild winds by sunset.
- `en_kitchen_recipe.wav`: Before starting the soup, rinse the fresh carrots and slice the ginger into thin strips. Simmer the broth gently for twenty minutes so the herbs blend evenly.
- `en_library_schedule.wav`: The community reading room opens at nine every weekday and stays quiet until eight in the evening. Visitors may borrow up to five books using a standard card.
- `en_pauses_segments.wav`: First, check the water level. Second, tighten every wooden handle. Finally, store the basket indoors. (Three segments separated by 1,200 ms digital silence.)
- `vi_morning_market.wav`: Sáng nay trời mát mẻ và có nắng nhẹ, tôi đi chợ sớm mua rau xanh, cà chua chín đỏ và một bó hoa cúc vàng mang về nhà.
- `vi_train_station.wav`: Chuyến tàu buổi chiều khởi hành lúc ba giờ mười lăm phút tại sân ga số hai. Hành khách vui lòng kiểm tra vé trước khi lên toa.
