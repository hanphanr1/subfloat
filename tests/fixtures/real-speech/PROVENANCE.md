# Real Human Speech Fixtures Provenance

All WAV files in this directory are **real (non-synthetic) human English speech** recordings sourced from two pinned **CC BY 4.0** corpora — **Google FLEURS** (`en_us` test split, narrated technology and science prose) and the **AMI Meeting Corpus** (`ihm` test split, multi-speaker conversational product-design utterances) — and committed strictly for SubFloat's automated speech-recognition and overlay verification suite. These fixtures are not shipped with the application binary.

## Upstream sources and licences

### 1. Google FLEURS (`fleurs` and `narrated-tech` suites)

- **Dataset:** `google/fleurs` — Alexis Conneau, Min Ma, Simran Khanuja, Yu Zhang, Vera Axelrod, Siddharth Dalmia, Jason Riesa, Clara Rivera, and Ankur Bapna, *"FLEURS: Few-shot Learning Evaluation of Universal Representations of Speech"*, IEEE SLT 2022 (<https://huggingface.co/datasets/google/fleurs>, <https://arxiv.org/abs/2205.12446>).
- **Licence:** Creative Commons Attribution 4.0 International (**CC BY 4.0**, <https://creativecommons.org/licenses/by/4.0/>).
- **Pinned revision:** `70bb2e84b976b7e960aa89f1c648e09c59f894dd`
- **Verified upstream URLs:**
  - Transcripts TSV (SHA-256 `74c046239374deeb60fa63f258f907388093a32bcaa3140965f70ef05c79f7ca`): `https://huggingface.co/datasets/google/fleurs/resolve/70bb2e84b976b7e960aa89f1c648e09c59f894dd/data/en_us/test.tsv`
  - Audio archive (`289,851,356` bytes, SHA-256 `d9c2e37b41aacd41bc283554a0a82b5476b36887049774ecb2819dcaaa55a356`): `https://huggingface.co/datasets/google/fleurs/resolve/70bb2e84b976b7e960aa89f1c648e09c59f894dd/data/en_us/audio/test.tar.gz`
- **Changes made (per CC BY 4.0):** Seven disjoint technology/science utterances (3 baseline `fleurs` clips and 4 additional `narrated-tech` clips) were extracted from the `en_us/test` archive without altering content, sample rate (16,000 Hz mono), or duration. Because upstream FLEURS WAVs are stored as unnormalized 32-bit IEEE Float32 (including quiet recordings at `-45 dBFS` peak), each clip was deterministically peak-normalized to `-3 dBFS` (uniform scalar gain preserving waveform dynamics) and converted to canonical 16-bit signed PCM (`PCM16`) RIFF/WAVE so every file stays under 1 MB and matches SubFloat's canonical 16 kHz mono PCM16 test format.

### 2. AMI Meeting Corpus (`ami-conversational` stress suite)

- **Dataset:** `edinburghcstr/ami` — Jean Carletta et al., *"The AMI Meeting Corpus: A Pre-Announcement"*, MLMI 2005, University of Edinburgh (<https://huggingface.co/datasets/edinburghcstr/ami>, <https://groups.inf.ed.ac.uk/ami/corpus/>).
- **Licence:** Creative Commons Attribution 4.0 International (**CC BY 4.0**, <https://creativecommons.org/licenses/by/4.0/>).
- **Pinned revision:** `46f28f2503e2ec48f8867a84eef356c70476beab` (`ihm/test` split)
- **Changes made (per CC BY 4.0):** Four multi-speaker individual-headset-microphone (`ihm/test`) conversational utterances covering programming, software menus, and hardware/system design were extracted from the pinned revision without altering speech content, sample rate (16,000 Hz mono), or duration. Each clip was deterministically peak-normalized to `-3 dBFS` (uniform scalar gain preserving waveform dynamics) and encoded as canonical 16-bit signed PCM (`PCM16`) RIFF/WAVE. Reference transcripts are stored verbatim from `ihm/test`; conversational stress WER scoring strips standard disfluency fillers (`uh`, `um`, `mm`, `hmm`, etc.) from both reference and hypothesis tokens.

## Reproducible fetch and verification

Script (base FLEURS clips): `tools/fixtures/fetch-real-speech-fixtures.sh`

Verify bit-exact reproducibility of the base FLEURS clips without modifying the working tree:

```bash
./tools/fixtures/fetch-real-speech-fixtures.sh --verify
```

Refresh base files in place:

```bash
./tools/fixtures/fetch-real-speech-fixtures.sh --update-manifest
```

## Committed fixture files

All 11 files are 16 kHz mono PCM16 RIFF/WAVE, each strictly under 1,000,000 bytes, total 3,838,884 bytes (3.839 MB, 119.95 s total human speech across 3 suites).

### Suite `fleurs` (3 clips, 45.48 s, 1,455,492 bytes)

| File | FLEURS ID & source file | Duration (ms) | Onset (ms) | Bytes | SHA-256 |
|---|---|---:|---:|---:|---|
| `fleurs_en_ai_cs.wav` | `1901` (`7053482366261158.wav`) | 16080 | 880 | 514,604 | `3c828ccadc8bc3c7dcb20aaa0f60bdba37b923a49fcf6a7c434eb5ae90107ca8` |
| `fleurs_en_tech_determinism.wav` | `1743` (`17837018222808398366.wav`) | 16440 | 20 | 526,124 | `dc002a38501e756247fa061a1f6ac7486ff75d12ea07defff71cb7c5e896cd88` |
| `fleurs_en_space_telescopes.wav` | `1714` (`3005219570158977238.wav`) | 12960 | 0 | 414,764 | `0ebdf44f942acf6f7e89cc1db3a4e6ef63ef49749b70808266f689fb774c2843` |

### Suite `narrated-tech` (4 clips, 39.56 s, 1,266,096 bytes)

| File | FLEURS ID & source file | Duration (ms) | Onset (ms) | Bytes | SHA-256 |
|---|---|---:|---:|---:|---|
| `fleurs_tech_scaffolding.wav` | `1785` (`9833173223298420094.wav`) | 15300 | 620 | 489,644 | `fb339e6bd110291fa79a4912e367aca2d98badfe56a91944b2b9466ce8a77d2b` |
| `fleurs_tech_experimentation.wav` | `1681` (`9951576861356531238.wav`) | 11340 | 120 | 362,924 | `63383ad392e1f643ea73ec08f9b24ff1c4443e8ef8e84270d259b821a13a77aa` |
| `fleurs_tech_telescopes.wav` | `1890` (`14472713183013529731.wav`) | 7200 | 180 | 230,444 | `e19bf31e17916818b4f43e1bca12003704910b7e0b6059811abd4bd57acb47a1` |
| `fleurs_tech_internet.wav` | `1802` (`1042003289011443756.wav`) | 5720 | 1220 | 183,084 | `bd145d72fe9e2caf01ee0ab2cc4904827e75dc675a244c594dc166820f364004` |

### Suite `ami-conversational` (4 clips, 34.91 s, 1,117,296 bytes)

| File | AMI row & utterance ID (`ihm/test`) | Duration (ms) | Onset (ms) | Bytes | SHA-256 |
|---|---|---:|---:|---:|---|
| `ami_parallel_programming.wav` | row `1330` (`AMI_EN2002a_H02_FEO072_0153901_0154781.wav`) | 8800 | 20 | 281,644 | `3afb4c989f91b36d865caac163396412bfed129acf2b33f4f46e023fd412a9b5` |
| `ami_menus_programme.wav` | row `3444` (`AMI_EN2002c_H03_MEE073_0206558_0207407.wav`) | 8490 | 20 | 271,724 | `346cdcb3b439dc5325572b526db71b5eec5e56779c9cea88b6b414de75f68836` |
| `ami_volume_channels.wav` | row `7056` (`AMI_ES2004d_H02_MEE014_0037058_0038061.wav`) | 10030 | 20 | 321,004 | `fe5361a9f2efbbe5503f443f4955b83d3762f6a093f91195becc833aaf7b8a45` |
| `ami_heating_system.wav` | row `8012` (`AMI_IS1009a_H01_FIO087_0047914_0048673.wav`) | 7590 | 0 | 242,924 | `1f8651c771f8e6d6e605a5a2c2c178667567d02d0751dc72644cbf57cc895259` |

### Verbatim ground-truth transcripts

#### `google/fleurs` (`en_us/test.tsv`)

- `fleurs_en_ai_cs.wav`: Although AI has a strong connotation of science fiction, AI forms a very important branch of computer science, dealing with behavior, learning and intelligent adaptation in a machine.
- `fleurs_en_tech_determinism.wav`: Most interpretations of technological determinism share two general ideas: that the development of technology itself follows a path largely beyond cultural or political influence, and that technology in turn has "effects" on societies that are inherent, rather than socially conditioned.
- `fleurs_en_space_telescopes.wav`: The satellite was sent into space by a rocket. Scientists use telescopes in space because the Earth’s atmosphere distorts some of our light and view.
- `fleurs_tech_scaffolding.wav`: Scaffolding is not a method of learning but rather an aid that provides support to individuals whom are undergoing a new learning experience such as using a new computer program or beginning a new project.
- `fleurs_tech_experimentation.wav`: It isn’t alone though, experimentation, and an experiment is a test that is used to eliminate one or more of the possible hypotheses, asking questions, and making observations also guide scientific research.
- `fleurs_tech_telescopes.wav`: Most modern research telescopes are enormous facilities in remote areas with favorable atmospheric conditions.
- `fleurs_tech_internet.wav`: The Internet combines elements of both mass and interpersonal communication.

#### `edinburghcstr/ami` (`ihm/test`)

- `ami_parallel_programming.wav`: AND THEN THEN I'M DOING PARALLEL PROGRAMMING LANGUAGES AND SYSTEMS WHICH WE HAD ONE EXERCISE AS WELL AND THAT'S IN LIKE FRIDAY
- `ami_menus_programme.wav`: JUST 'CAUSE THEY DON'T WANT PEOPLE TO HAVE TO GO THROUGH ALL THE MENUS AND SEARCH THEMSELVES AND JUST LIKE DO COMMONLY USED TASKS OR JUST EXIT AND JUST LET ME USE THE PROGRAMME
- `ami_volume_channels.wav`: LIKE THE VO VOLUME UP AND DOWN CHANNEL UP AND DOWN POWER ON AND OFF AND UH THINGS TO THAT EFFECT
- `ami_heating_system.wav`: LIKE CONTROLLING THE UH TEMPERATURE INSIDE THE HOUSE OR FOR AIR CONDITIONERS OR FOR HEATING SYSTEM
