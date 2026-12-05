# Third-party notices

SubFloat is MIT-licensed. This file lists third-party software and models it uses, with their licences.
Model weights are never committed or redistributed in this repository; they are installed at runtime.

## Local translator (Opus-MT via CTranslate2)

### Native library `subfloat_ct2`

Built from source by `native/subfloat-ct2/build.sh` at pinned upstream tags. The following projects are compiled
into the library:

| Project | Version | Licence | Copyright |
|---|---|---|---|
| [CTranslate2](https://github.com/OpenNMT/CTranslate2) | v4.9.2 (`270f605ba80d3c4dc5a73e6a40351420b3deab25`) | MIT | Copyright (c) 2018- SYSTRAN; Copyright (c) 2019- The OpenNMT Authors |
| [SentencePiece](https://github.com/google/sentencepiece) | v0.2.1 (`31646a467d2051eb904e0b45de3a73e91fe1c1e3`) | Apache-2.0 | Copyright Google LLC |
| [Ruy](https://github.com/google/ruy) (CTranslate2 submodule) | pinned by CTranslate2 v4.9.2 | Apache-2.0 | Copyright Google LLC |
| [cpu_features](https://github.com/google/cpu_features) (CTranslate2 submodule) | pinned by CTranslate2 v4.9.2 | Apache-2.0 | Copyright Google LLC |
| [cpuinfo](https://github.com/pytorch/cpuinfo) (Ruy submodule) | pinned by Ruy | BSD-2-Clause | Copyright (c) 2019 Google LLC; (c) 2017-2018 Facebook Inc.; (C) 2012-2017 Georgia Institute of Technology; (C) 2010-2012 Marat Dukhan |
| [spdlog](https://github.com/gabime/spdlog) (CTranslate2 submodule, header-only) | pinned by CTranslate2 v4.9.2 | MIT | Copyright (c) 2016 Gabi Melman |
| Protocol Buffers lite (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | BSD-3-Clause | Copyright 2008 Google Inc. |
| Abseil subset (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | Apache-2.0 | Copyright The Abseil Authors |
| Darts-clone (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | BSD-2-Clause | Copyright (c) 2008-2011 Susumu Yata |

The full licence texts ship in the `LICENSE` files of each upstream source tree at the pinned revision.

### Translation models: OPUS-MT

The translation packs are the OPUS-MT models by the Language Technology Research Group at the University of Helsinki
(Jörg Tiedemann and the OPUS-MT contributors), published as `Helsinki-NLP/opus-mt-*`.

| Pack | Upstream model and revision | Licence |
|---|---|---|
| `opus-mt-en-vi` | `Helsinki-NLP/opus-mt-en-vi` @ `989c9fb9ec63987901022baf0182dcec3e149be6` | Apache-2.0 |
| `opus-mt-vi-en` | `Helsinki-NLP/opus-mt-vi-en` @ `c8d2853e77f5fae31124d993e0b35176b1c8914e` | Apache-2.0 |
| `opus-mt-ja-en` | `Helsinki-NLP/opus-mt-ja-en` @ `0770961a39ba6bd66305b149c3f4110bcafca2e6` | Apache-2.0 |
| `opus-mt-ko-en` | `Helsinki-NLP/opus-mt-ko-en` @ `e42d1f41b66194e6d10512f8a27bebc1f4f5097e` | Apache-2.0 |
| `opus-mt-zh-en` | `Helsinki-NLP/opus-mt-zh-en` @ `cf109095479db38d6df799875e34039d4938aaa6` | CC-BY-4.0 |

Attribution (CC BY 4.0, <https://creativecommons.org/licenses/by/4.0/>): "OPUS-MT" models © Language Technology
Research Group at the University of Helsinki. Changes made: the original weights were converted to the CTranslate2
format and quantised to int8; the SentencePiece models are used unchanged. Reference: Jörg Tiedemann and Santhosh
Thottingal, "OPUS-MT — Building open translation services for the World", EAMT 2020.
