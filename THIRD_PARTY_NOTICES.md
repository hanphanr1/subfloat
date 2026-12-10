# Third-party notices

SubFloat is licensed under the MIT License (Copyright (c) 2026 hanphanr1; see `LICENSE`).
This file lists third-party NuGet packages, native libraries, bundled fonts, downloadable models,
and synthetic test speech datasets used by SubFloat, together with their licences and copyright notices.
Model weights are never committed or redistributed in this repository; they are installed at runtime.

## Shipped NuGet packages

Direct and transitive packages resolved across `src/SubFloat.App`, `src/SubFloat.Audio.Windows`,
`src/SubFloat.Core`, `src/SubFloat.Engines`, and `tools/SubFloat.Bench` (including Windows Vulkan runtimes).

| Package | Version | Licence | Copyright / Authors | Source |
|---|---|---|---|---|
| `CommunityToolkit.Mvvm` | 8.4.2 | MIT | Copyright (c) .NET Foundation and Contributors | https://github.com/CommunityToolkit/dotnet |
| `H.GeneratedIcons.System.Drawing` | 2.4.1 | MIT | Copyright (c) havendv | https://github.com/HavenDV/H.NotifyIcon |
| `H.NotifyIcon` | 2.4.1 | MIT | Copyright (c) havendv | https://github.com/HavenDV/H.NotifyIcon |
| `H.NotifyIcon.Wpf` | 2.4.1 | MIT | Copyright (c) havendv | https://github.com/HavenDV/H.NotifyIcon |
| `Microsoft.Extensions.AI.Abstractions` | 10.2.0 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.Binder` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.CommandLine` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.EnvironmentVariables` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.FileExtensions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.Json` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Configuration.UserSecrets` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.DependencyInjection` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Diagnostics` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Diagnostics.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.FileProviders.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.FileProviders.Physical` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.FileSystemGlobbing` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Hosting` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Hosting.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.Configuration` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.Console` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.Debug` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.EventLog` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Logging.EventSource` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Options` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Options.ConfigurationExtensions` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Extensions.Primitives` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.Win32.SystemEvents` | 10.0.0 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `NAudio` | 3.3.0 | MIT | Copyright (c) 2026 Mark Heath and Contributors | https://naudio.github.io/NAudio/ |
| `NAudio.Core` | 3.3.0 | MIT | Copyright (c) 2026 Mark Heath | https://naudio.github.io/NAudio/ |
| `NAudio.Midi` | 3.3.0 | MIT | Copyright (c) 2026 Mark Heath | https://naudio.github.io/NAudio/ |
| `NAudio.Wasapi` | 3.3.0 | MIT | Copyright (c) 2026 Mark Heath | https://naudio.github.io/NAudio/ |
| `NAudio.WinMM` | 3.3.0 | MIT | Copyright (c) 2026 Mark Heath | https://naudio.github.io/NAudio/ |
| `org.k2fsa.sherpa.onnx` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.android-arm64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.android-x64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.linux-arm64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.linux-x64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.osx-arm64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.osx-x64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.win-arm64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.win-x64` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `org.k2fsa.sherpa.onnx.runtime.win-x86` | 1.13.8 | Apache-2.0 | Copyright 2019-2023 Xiaomi Corporation (The Next-gen Kaldi development team) | https://github.com/k2-fsa/sherpa-onnx |
| `SharpZipLib` | 1.4.2 | MIT | Copyright (c) 2000-2026 AlphaSierraPapa for the SharpDevelop Team | https://github.com/icsharpcode/SharpZipLib |
| `System.Diagnostics.EventLog` | 10.0.15 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `System.Drawing.Common` | 10.0.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/dotnet/winforms |
| `System.Numerics.Tensors` | 9.0.0 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Velopack` | 1.2.161 | MIT | Copyright (c) Velopack Ltd | https://github.com/velopack/velopack |
| `Whisper.net` | 1.9.1 | MIT | Copyright (c) 2024 Sandro Hanea | https://github.com/sandrohanea/whisper.net |
| `Whisper.net.Runtime` | 1.9.1 | MIT | Copyright (c) 2024 Sandro Hanea | https://github.com/sandrohanea/whisper.net |
| `Whisper.net.Runtime.Metal` | 1.9.1 | MIT | Copyright (c) 2024 Sandro Hanea | https://github.com/sandrohanea/whisper.net |
| `Whisper.net.Runtime.Vulkan` | 1.9.1 | MIT | Copyright (c) 2024 Sandro Hanea | https://github.com/sandrohanea/whisper.net |
| `WPF-UI` | 4.3.0 | MIT | Copyright (c) 2021-2026 Leszek Pomianowski and WPF UI Contributors | https://github.com/lepoco/wpfui |
| `WPF-UI.Abstractions` | 4.3.0 | MIT | Copyright (c) 2021-2026 Leszek Pomianowski and WPF UI Contributors | https://github.com/lepoco/wpfui |

## Test and tooling NuGet packages

Used only in automated test suites (`tests/**`) and build-time packaging (`.config/dotnet-tools.json`, `vpk` 1.2.161, MIT); not redistributed with the application binary.

| Package | Version | Licence | Copyright / Authors | Source |
|---|---|---|---|---|
| `FlaUI.Core` | 5.0.0 | MIT | Copyright (c) 2016-2024 Roman Baeriswyl (Roemer) | https://github.com/FlaUI/FlaUI |
| `FlaUI.UIA3` | 5.0.0 | MIT | Copyright (c) 2016-2024 Roman Baeriswyl (Roemer) | https://github.com/FlaUI/FlaUI |
| `Interop.UIAutomationClient` | 10.19041.0 | MIT | Copyright (c) 2019-2020 Roman Baeriswyl (Roemer) | https://github.com/Roemer/UIAutomation-Interop |
| `Microsoft.ApplicationInsights` | 2.23.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/ApplicationInsights-dotnet |
| `Microsoft.Bcl.AsyncInterfaces` | 6.0.0 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `Microsoft.CodeCoverage` | 18.12.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/vstest |
| `Microsoft.NET.Test.Sdk` | 18.12.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/vstest |
| `Microsoft.Testing.Extensions.Telemetry` | 2.5.2 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/testfx |
| `Microsoft.Testing.Extensions.TrxReport.Abstractions` | 2.5.2 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/testfx |
| `Microsoft.Testing.Platform` | 2.5.2 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/testfx |
| `Microsoft.Testing.Platform.MSBuild` | 2.5.2 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/testfx |
| `Microsoft.TestPlatform.ObjectModel` | 18.12.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/vstest |
| `Microsoft.TestPlatform.TestHost` | 18.12.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/microsoft/vstest |
| `Microsoft.Win32.Registry` | 5.0.0 | MIT | Copyright (c) Microsoft Corporation | https://github.com/dotnet/runtime |
| `System.Management` | 8.0.0 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `System.Security.AccessControl` | 6.0.1 | MIT | Copyright (c) Microsoft Corporation | https://dot.net/ |
| `xunit.analyzers` | 2.3.0 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit.analyzers |
| `xunit.runner.visualstudio` | 4.0.1 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/visualstudio.xunit |
| `xunit.v3` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.assert` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.common` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.core.mtp-v2` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.extensibility.core` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.mtp-v2` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.runner.common` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.v3.runner.inproc.console` | 4.0.3 | Apache-2.0 | Copyright (c) .NET Foundation | https://github.com/xunit/xunit |

## Native library `subfloat_ct2`

Built from source by `native/subfloat-ct2/build.sh` at pinned upstream tags, statically linked into one library with
no further runtime DLLs (no OpenMP, TBB or MKL runtime). The following projects are compiled into the library:

| Project | Version | Licence | Copyright |
|---|---|---|---|
| [CTranslate2](https://github.com/OpenNMT/CTranslate2) | v4.9.2 (`270f605ba80d3c4dc5a73e6a40351420b3deab25`), with `native/subfloat-ct2/patches/ctranslate2-dnnl-threadpool.patch` applied | MIT | Copyright (c) 2018- SYSTRAN; Copyright (c) 2019- The OpenNMT Authors |
| [oneDNN](https://github.com/uxlfoundation/oneDNN) | v3.1.1 (`64f6bcbcbab628e96f33a62c3e975f8535a7bde4`) | Apache-2.0 | Copyright 2016-2023 Intel Corporation |
| [Xbyak](https://github.com/herumi/xbyak) (vendored in oneDNN) | as vendored in oneDNN v3.1.1 | BSD-3-Clause | Copyright (c) 2007 MITSUNARI Shigeo |
| [SentencePiece](https://github.com/google/sentencepiece) | v0.2.1 (`31646a467d2051eb904e0b45de3a73e91fe1c1e3`) | Apache-2.0 | Copyright Google LLC |
| [cpu_features](https://github.com/google/cpu_features) (CTranslate2 submodule) | pinned by CTranslate2 v4.9.2 | Apache-2.0 | Copyright Google LLC |
| [spdlog](https://github.com/gabime/spdlog) (CTranslate2 submodule, header-only) | pinned by CTranslate2 v4.9.2 | MIT | Copyright (c) 2016 Gabi Melman |
| Protocol Buffers lite (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | BSD-3-Clause | Copyright 2008 Google Inc. |
| Abseil subset (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | Apache-2.0 | Copyright The Abseil Authors |
| Darts-clone (vendored in SentencePiece) | as vendored in SentencePiece v0.2.1 | BSD-2-Clause | Copyright (c) 2008-2011 Susumu Yata |

The full licence texts ship in the `LICENSE` files of each upstream source tree at the pinned revision and in the
**Full licence texts** section below. oneDNN is built with only its GEMM, convolution and reorder code (inference
workload, `THREADPOOL` CPU runtime, ITT/VTune instrumentation off), so its other third-party components are not
compiled in. Its `hash_combine` helper in `src/common/primitive_hashing.hpp` is derived from the Boost C++ Libraries
(Copyright 2005-2014 Daniel James, Boost Software License 1.0, which requires no notice for machine-executable object
code); the licence text is reproduced in oneDNN's `THIRD-PARTY-PROGRAMS` file at the pinned revision.

## Native library `sherpa-onnx` and ONNX Runtime

The `org.k2fsa.sherpa.onnx.runtime.*` packages ship prebuilt native libraries. SubFloat copies only the `win-x64`
(`sherpa-onnx-c-api.dll`, `onnxruntime.dll`, 22.4 MB) and `linux-x64` builds; they load only when English captions
start on the streaming speech model.

| Project | Version | Licence | Copyright |
|---|---|---|---|
| [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) (`sherpa-onnx-c-api`) | v1.13.8 | Apache-2.0 | Copyright (c) 2022-2026 Xiaomi Corporation and the sherpa-onnx contributors |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) (`onnxruntime`), as built for sherpa-onnx v1.13.8 | as bundled in sherpa-onnx v1.13.8 | MIT | Copyright (c) Microsoft Corporation |
| [kaldi-native-fbank](https://github.com/csukuangfj/kaldi-native-fbank) (compiled into `sherpa-onnx-c-api`) | as pinned by sherpa-onnx v1.13.8 | Apache-2.0 | Copyright (c) 2022 Xiaomi Corporation |

## Bundled fonts

| Font | Version | Licence | Copyright / Provenance | Source |
|---|---|---|---|---|
| `Be Vietnam Pro` | Medium, SemiBold & Bold (`beb9d301cb48781efa4443109be639bd0615ab8c`) | SIL OFL 1.1 | Copyright 2021 The Be Vietnam Pro Project Authors | https://github.com/bettergui/BeVietnamPro |
| `Inter` | v4.1 Medium, SemiBold & Bold (`e3a3d4c57d5ecc01453a575621882a384c1995a3`) | SIL OFL 1.1 | Copyright (c) 2016 The Inter Project Authors | https://github.com/rsms/inter |
| `Nunito Sans` | Medium, SemiBold & Bold (`058bd7a2f33d6ad5ef1df985b3db403622016a8c`) | SIL OFL 1.1 | Copyright 2016 The Nunito Sans Project Authors | https://github.com/googlefonts/NunitoSans |

The bundled static TrueType font files (`BeVietnamPro-{Medium,SemiBold,Bold}.ttf`, `Inter-{Medium,SemiBold,Bold}.ttf`,
and `NunitoSans-{Medium,SemiBold,Bold}.ttf`) are redistributed under the SIL Open Font License, Version 1.1; the full
licence texts are committed beside them in `src/SubFloat.App/Assets/Fonts/{OFL.txt,OFL-Inter.txt,OFL-NunitoSans.txt}`
and reproduced below. UI chrome and CJK fallback fonts (`Segoe UI Variable Text`, `Segoe UI`, `Yu Gothic UI`,
`Malgun Gothic`, `Microsoft YaHei UI`) are provided by Windows and are not bundled by SubFloat.

## Downloadable models

Model weights are never committed to this repository or bundled in the installer; they are downloaded on demand at
runtime from pinned revisions listed in `src/SubFloat.Core/Catalog/catalog.json`.

### Speech recognition models: Whisper

Converted to ggml format by `ggml-org/whisper.cpp` (`ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1`).

| Model | Upstream revision | Licence | Attribution | Source |
|---|---|---|---|---|
| `whisper-tiny` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-base` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-small-q5_1` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-small-q8_0` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-small` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-large-v3-turbo-q5` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-tiny.en-q5_1` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-base.en-q5_1` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |
| `whisper-small.en-q5_1` | `ggerganov/whisper.cpp` @ `5359861c739e955e79d9a303bcbc70fb988958b1` | MIT | Whisper model weights (MIT) converted by ggml-org/whisper.cpp | https://spdx.org/licenses/MIT.html |

### Speech recognition models: streaming Zipformer (English)

Streaming Zipformer transducers trained with [k2-fsa/icefall](https://github.com/k2-fsa/icefall) on LibriSpeech +
GigaSpeech (default) and LibriSpeech (Light) and exported to int8 ONNX by the sherpa-onnx project (The Next-gen Kaldi
team). Files are downloaded unchanged from pinned Hugging Face revisions.

| Model | Upstream revision | Licence | Attribution | Source |
|---|---|---|---|---|
| `sherpa-zipformer-en-giga-int8` | `csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21` @ `9a65b6ea94c311ca770c2bf895b30f456a22d703` | Apache-2.0 | Streaming Zipformer English, LibriSpeech + GigaSpeech by the Next-gen Kaldi team (k2-fsa/icefall, sherpa-onnx) | https://spdx.org/licenses/Apache-2.0.html |
| `sherpa-zipformer-en-int8` | `csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-26` @ `672fbf1b30579d6585301139bb363f42a0ad4a24` | Apache-2.0 | Streaming Zipformer English Light by the Next-gen Kaldi team (k2-fsa/icefall, sherpa-onnx) | https://spdx.org/licenses/Apache-2.0.html |

### Online punctuation and true-casing model (English)

CNN-BiLSTM online English punctuation and true-casing model (`frankyoujian/Edge-Punct-Casing`) exported to int8 ONNX
and packaged by the sherpa-onnx project.

| Model | Upstream revision | Licence | Attribution | Source |
|---|---|---|---|---|
| `sherpa-online-punct-en` | `frankyoujian/Edge-Punct-Casing` @ `bde453bde24b544f38ffdd56398bfadcd22ce935` (`k2-fsa/sherpa-onnx` release `punctuation-models`, `sherpa-onnx-online-punct-en-2024-08-06.tar.bz2`) | Apache-2.0 | Edge-Punct-Casing by frankyoujian, packaged for sherpa-onnx by the Next-gen Kaldi team | https://spdx.org/licenses/Apache-2.0.html |

### Translation models: OPUS-MT

The translation packs are the OPUS-MT models by the Language Technology Research Group at the University of Helsinki
(Jörg Tiedemann and the OPUS-MT contributors), published as `Helsinki-NLP/opus-mt-*`.

| Pack | Upstream model and revision | Licence | Attribution | Source |
|---|---|---|---|---|
| `opus-mt-en-vi` | `Helsinki-NLP/opus-mt-en-vi` @ `989c9fb9ec63987901022baf0182dcec3e149be6` | Apache-2.0 | Language Technology Research Group, University of Helsinki | https://spdx.org/licenses/Apache-2.0.html |
| `opus-mt-vi-en` | `Helsinki-NLP/opus-mt-vi-en` @ `c8d2853e77f5fae31124d993e0b35176b1c8914e` | Apache-2.0 | Language Technology Research Group, University of Helsinki | https://spdx.org/licenses/Apache-2.0.html |
| `opus-mt-ja-en` | `Helsinki-NLP/opus-mt-ja-en` @ `0770961a39ba6bd66305b149c3f4110bcafca2e6` | Apache-2.0 | Language Technology Research Group, University of Helsinki | https://spdx.org/licenses/Apache-2.0.html |
| `opus-mt-ko-en` | `Helsinki-NLP/opus-mt-ko-en` @ `e42d1f41b66194e6d10512f8a27bebc1f4f5097e` | Apache-2.0 | Language Technology Research Group, University of Helsinki | https://spdx.org/licenses/Apache-2.0.html |
| `opus-mt-zh-en` | `Helsinki-NLP/opus-mt-zh-en` @ `cf109095479db38d6df799875e34039d4938aaa6` | CC-BY-4.0 | Language Technology Research Group, University of Helsinki | https://creativecommons.org/licenses/by/4.0/ |
| `opus-mt-tc-big-en-vi` | `Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav` @ `aec137963e3ab577a43692b5f0ebbefa285898c3` | Apache-2.0 | Language Technology Research Group, University of Helsinki; supported by the EU HPLT project (Horizon Europe grant No 101070350) | https://spdx.org/licenses/Apache-2.0.html |

Attribution (CC BY 4.0, <https://creativecommons.org/licenses/by/4.0/>): "OPUS-MT" models © Language Technology
Research Group at the University of Helsinki. Changes made: the original weights were converted to the CTranslate2
format and quantised to int8; the SentencePiece models are used unchanged. Reference: Jörg Tiedemann and Santhosh
Thottingal, "OPUS-MT — Building open translation services for the World", EAMT 2020.

`opus-mt-tc-big-en-vi` is the multilingual tc-bible-big model (released 2024-05-29), converted unpruned by
`tools/scripts/export-opus-mt-tc-big-en-vi.py`; SubFloat selects its Vietnamese output with the `>>vie<<` token.
Reference: Jörg Tiedemann et al., "Democratizing neural machine translation with OPUS-MT", Language Resources and
Evaluation 58, 713–755 (2023). The work is supported by the HPLT project, funded by the European Union's Horizon Europe
research and innovation programme under grant agreement No 101070350.

### Optional GGUF translation models (catalog entries)

| Model | Upstream revision | Licence | Attribution | Source |
|---|---|---|---|---|
| `qwen2.5-1.5b-instruct-q4km` | `Qwen/Qwen2.5-1.5B-Instruct-GGUF` @ `91cad51170dc346986eccefdc2dd33a9da36ead9` | Apache-2.0 | Qwen2.5-1.5B-Instruct by Alibaba Cloud Qwen Team | https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/blob/91cad51170dc346986eccefdc2dd33a9da36ead9/LICENSE |
| `qwen3-4b-q4km` | `Qwen/Qwen3-4B-GGUF` @ `bc640142c66e1fdd12af0bd68f40445458f3869b` | Apache-2.0 | Qwen3-4B by Alibaba Cloud Qwen Team | https://huggingface.co/Qwen/Qwen3-4B-GGUF/blob/bc640142c66e1fdd12af0bd68f40445458f3869b/LICENSE |

## Voice dataset attributions (synthetic test fixtures)

Synthetic speech WAV fixtures under `tests/fixtures/speech/` are used solely by the automated test suite and are not
shipped with the application binary. Build-time synthesis uses `piper-tts` (GPL-3.0-or-later) and pinned voices from
`rhasspy/piper-voices` (MIT, revision `0e65c26a78e9a841beb05f417d0240aca74d38cb`); neither Piper nor voice weights are
committed or redistributed.

| Dataset | Voice / Scope | Licence | Attribution | Source |
|---|---|---|---|---|
| `VAIS-1000` | `vi_VN-vais1000-medium` (Vietnamese test fixtures) | CC BY 4.0 | VAIS-1000: Vietnamese Speech Synthesis Corpus; finetuned in rhasspy/piper-voices from Hi-Fi TTS reader 92 (Cori Samuel, CC BY 4.0) | https://ieee-dataport.org/documents/vais-1000-vietnamese-speech-synthesis-corpus |
| `Hi-Fi TTS` | `hifi_tts_92` base voice (reader 92, Cori Samuel) | CC BY 4.0 | Hi-Fi Multi-Speaker English TTS Dataset (Bakhturina et al., 2021; reader 92 Cori Samuel) | https://creativecommons.org/licenses/by/4.0/ |
| `LJ Speech Dataset` | `en_US-ljspeech-medium` (English test fixtures) | Public Domain | Keith Ito and Linda Johnson; voice model package in rhasspy/piper-voices (MIT) | https://keithito.com/LJ-Speech-Dataset/ |
| `Google FLEURS` | `en_us/test` (3 real human English test fixtures under `tests/fixtures/real-speech/`) | CC BY 4.0 | Conneau et al., FLEURS: Few-shot Learning Evaluation of Universal Representations of Speech (IEEE SLT 2022) | https://huggingface.co/datasets/google/fleurs |

Attribution (CC BY 4.0, <https://creativecommons.org/licenses/by/4.0/>):
- **VAIS-1000 Vietnamese Speech Synthesis Corpus** (<https://ieee-dataport.org/documents/vais-1000-vietnamese-speech-synthesis-corpus>),
  licensed under Creative Commons Attribution 4.0 International (CC BY 4.0), finetuned in `rhasspy/piper-voices`
  from the U.S. English `hifi_tts_92` base model (**Hi-Fi TTS** reader 92, Cori Samuel, CC BY 4.0).
  Changes made: synthetic speech utterances (`vi_morning_market.wav`, `vi_train_station.wav`) were generated from
  original test sentences, trimmed of excess silence, padded, and resampled to 16 kHz mono PCM16.
- **Google FLEURS** (`google/fleurs`, `en_us/test` @ `70bb2e84b976b7e960aa89f1c648e09c59f894dd`, <https://huggingface.co/datasets/google/fleurs>),
  licensed under Creative Commons Attribution 4.0 International (CC BY 4.0), by Alexis Conneau et al. (Google Research).
  Changes made: three English clips (`fleurs_en_ai_cs.wav`, `fleurs_en_tech_determinism.wav`, `fleurs_en_space_telescopes.wav`)
  were extracted for automated testing only (not shipped with the application binary), peak-normalized to `-3 dBFS`
  with uniform scalar gain, and converted from 16 kHz mono IEEE Float32 to 16 kHz mono PCM16 RIFF/WAVE.
- **LJ Speech Dataset** (<https://keithito.com/LJ-Speech-Dataset/>): Public Domain.

## Full licence texts

### MIT License

```text
MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Apache License, Version 2.0

```text
Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS

   APPENDIX: How to apply the Apache License to your work.

      To apply the Apache License to your work, attach the following
      boilerplate notice, with the fields enclosed by brackets "[]"
      replaced with your own identifying information. (Don't include
      the brackets!)  The text should be enclosed in the appropriate
      comment syntax for the file format. We also recommend that a
      file or class name and description of purpose be included on the
      same "printed page" as the copyright notice for easier
      identification within third-party archives.

   Copyright [yyyy] [name of copyright owner]

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```

### BSD 2-Clause License

```text
BSD 2-Clause License

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE, ARISING FROM, OUT OF OR IN ANY WAY
OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH
DAMAGE.
```

### BSD 3-Clause License

```text
BSD 3-Clause License

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE, ARISING FROM, OUT OF OR IN ANY WAY
OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH
DAMAGE.
```

### SIL Open Font License, Version 1.1 (Be Vietnam Pro, Inter, Nunito Sans)

```text
Copyright 2021 The Be Vietnam Pro Project Authors (https://github.com/bettergui/BeVietnamPro),
Copyright (c) 2016 The Inter Project Authors (https://github.com/rsms/inter),
Copyright 2016 The Nunito Sans Project Authors (https://github.com/Fonthausen/NunitoSans),

This Font Software is licensed under the SIL Open Font License, Version 1.1.
This license is copied below, and is also available with a FAQ at:
http://scripts.sil.org/OFL


-----------------------------------------------------------
SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007
-----------------------------------------------------------

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded,
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to promote, endorse or advertise any
Modified Version, except to acknowledge the contribution(s) of the
Copyright Holder(s) and the Author(s) or with their explicit written
permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
INCLUDING ANY GENERAL, SPECIAL, INDIRECT, INCIDENTAL, OR CONSEQUENTIAL
DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF THE USE OR INABILITY TO USE THE FONT SOFTWARE OR FROM
OTHER DEALINGS IN THE FONT SOFTWARE.
```

### Creative Commons Attribution 4.0 International (CC BY 4.0)

Components licensed under Creative Commons Attribution 4.0 International (including `opus-mt-zh-en`, `VAIS-1000`, and
`Hi-Fi TTS`) require appropriate credit, a link to the licence (<https://creativecommons.org/licenses/by/4.0/>),
and an indication of any changes made. The complete legal code is published at
<https://creativecommons.org/licenses/by/4.0/legalcode>.
