# Real Human Speech Fixtures Provenance

All WAV files in this directory are **real (non-synthetic) human English speech** recordings of technology and science prose sourced from the **Google FLEURS** dataset (`en_us` test split) and committed strictly for SubFloat's automated speech-recognition and overlay verification suite. These fixtures are not shipped with the application binary.

## Upstream source and licence

- **Dataset:** `google/fleurs` — Alexis Conneau, Min Ma, Simran Khanuja, Yu Zhang, Vera Axelrod, Siddharth Dalmia, Jason Riesa, Clara Rivera, and Ankur Bapna, *"FLEURS: Few-shot Learning Evaluation of Universal Representations of Speech"*, IEEE SLT 2022 (<https://huggingface.co/datasets/google/fleurs>, <https://arxiv.org/abs/2205.12446>).
- **Licence:** Creative Commons Attribution 4.0 International (**CC BY 4.0**, <https://creativecommons.org/licenses/by/4.0/>).
- **Pinned revision:** `70bb2e84b976b7e960aa89f1c648e09c59f894dd`
- **Verified upstream URLs:**
  - Transcripts TSV (SHA-256 `74c046239374deeb60fa63f258f907388093a32bcaa3140965f70ef05c79f7ca`): `https://huggingface.co/datasets/google/fleurs/resolve/70bb2e84b976b7e960aa89f1c648e09c59f894dd/data/en_us/test.tsv`
  - Audio archive (`289,851,356` bytes, SHA-256 `d9c2e37b41aacd41bc283554a0a82b5476b36887049774ecb2819dcaaa55a356`): `https://huggingface.co/datasets/google/fleurs/resolve/70bb2e84b976b7e960aa89f1c648e09c59f894dd/data/en_us/audio/test.tar.gz`
- **Changes made (per CC BY 4.0):** Three technology/science utterances were extracted from the `en_us/test` archive without altering content, sample rate (16,000 Hz mono), or duration. Because upstream FLEURS WAVs are stored as unnormalized 32-bit IEEE Float32 (including quiet recordings at `-45 dBFS` peak), each clip was deterministically peak-normalized to `-3 dBFS` (uniform scalar gain preserving waveform dynamics) and converted to canonical 16-bit signed PCM (`PCM16`) RIFF/WAVE so every file stays under 1 MB and matches SubFloat's canonical 16 kHz mono PCM16 test format.

## Reproducible fetch and verification

Script: `tools/fixtures/fetch-real-speech-fixtures.sh`

Verify bit-exact reproducibility against `scripts.json` without modifying the working tree (defaults to an ephemeral temp directory when `--out-dir` is omitted):

```bash
./tools/fixtures/fetch-real-speech-fixtures.sh --verify
```

Refresh files and `scripts.json` in place:

```bash
./tools/fixtures/fetch-real-speech-fixtures.sh --update-manifest
```

## Committed fixture files

All files are 16 kHz mono PCM16 RIFF/WAVE, each strictly under 1,000,000 bytes, total 1,455,492 bytes (1.455 MB, 45.48 s total human speech).

| File | FLEURS ID & source file | Duration (ms) | Onset (ms) | Bytes | SHA-256 |
|---|---|---:|---:|---:|---|
| `fleurs_en_ai_cs.wav` | `1901` (`7053482366261158.wav`) | 16080 | 880 | 514,604 | `3c828ccadc8bc3c7dcb20aaa0f60bdba37b923a49fcf6a7c434eb5ae90107ca8` |
| `fleurs_en_tech_determinism.wav` | `1743` (`17837018222808398366.wav`) | 16440 | 20 | 526,124 | `dc002a38501e756247fa061a1f6ac7486ff75d12ea07defff71cb7c5e896cd88` |
| `fleurs_en_space_telescopes.wav` | `1714` (`3005219570158977238.wav`) | 12960 | 0 | 414,764 | `0ebdf44f942acf6f7e89cc1db3a4e6ef63ef49749b70808266f689fb774c2843` |

### Verbatim ground-truth transcripts (`en_us/test.tsv`)

- `fleurs_en_ai_cs.wav`: Although AI has a strong connotation of science fiction, AI forms a very important branch of computer science, dealing with behavior, learning and intelligent adaptation in a machine.
- `fleurs_en_tech_determinism.wav`: Most interpretations of technological determinism share two general ideas: that the development of technology itself follows a path largely beyond cultural or political influence, and that technology in turn has "effects" on societies that are inherent, rather than socially conditioned.
- `fleurs_en_space_telescopes.wav`: The satellite was sent into space by a rocket. Scientists use telescopes in space because the Earth’s atmosphere distorts some of our light and view.
