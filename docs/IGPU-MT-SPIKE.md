# iGPU Intel Iris Xe MT Acceleration Spike — OpenVINO vs. ONNX Runtime DirectML

**Item:** `LC-P0H-2`
**Date:** 2026-12-10
**Target Hardware:** Intel Core i5-1145G7 (Tiger Lake-UP3, 4C/8T, AVX-512 VNNI, 8 MB L3, 15–28 W TDP) with **Intel Iris Xe Graphics (80 EU, up to 1.30 GHz, unified shared system RAM)**
**Target Model:** `opus-mt-tc-big-en-vi` (`Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav`, Apache-2.0, currently CTranslate2 `4.9.2` `int8`)
**Scope:** Engineering feasibility, hardware-roofline latency model, installer/RAM footprint audit (against `RULES-LIGHT.md`), stability/fallback analysis, secondary Zipformer ASR assessment, and GO / NO-GO recommendation. **Zero production code or NuGet dependencies were added to `src/`.**

> **Labeling Convention:** Every number in this report is explicitly marked as **[Measured]** (directly observed from local binaries, NuGet package metadata, runtime logs, or CI runs) or **[Analytical / Estimated]** (derived from hardware roofline math, published vendor specs, or documented runtime behavior — never fabricated benchmarks).

---

## Executive Summary & Verdict

| Question | Answer |
|---|---|
| **Can ONNX Runtime DirectML (`Option B`) bring `opus-mt-tc-big-en-vi` to `<= 450 ms p95` on Dell Iris Xe?** | **NO.** DirectML is in Microsoft maintenance mode (stuck at ORT `1.24.4`, colliding with `sherpa-onnx`'s bundled `onnxruntime.dll` `1.28.2`), struggles with dynamic KV-cache shapes and dynamic INT8 ops, and runs reliably only in FP16 (`295.5 MB/step` weight traffic). Expected Dell `commit->tr p95` is **`~430–720+ ms`** while adding **`+35.2 MiB` DLLs** and **`+280–450 MB` RAM+VRAM** (`~890–1,060 MB` total, breaching the `650 MB` ceiling). **Verdict: `NO-GO`.** |
| **Can OpenVINO Intel GPU (`Option A`) bring `opus-mt-tc-big-en-vi` to `<= 450 ms p95` on Dell Iris Xe?** | **Borderline YES only with NNCF INT8/INT4 + static/stateful KV-cache** (`~240–430 ms p95` on LPDDR4x-4267; `~280–470 ms p95` on DDR4-3200; **NO** in FP16 at `~360–590 ms p95`), **BUT** it directly violates `RULES-LIGHT.md` on RAM (`730–860 MB` INT8 / `950–1,100 MB` FP16 vs `650 MB` hard cap, plus `50–120 MB` `igc64.dll` unload retention risk), installer size (`+49.7 MiB` uncompressed / `+17.3 MiB` zip stripped; `+220 MiB / +76.8 MiB` unstripped), second model pack (`~250 MB` IR alongside `233 MiB` CT2 fallback), Intel-only coverage, and `5–20 s` first-run/post-driver-update OpenCL kernel compile stalls. **Verdict: `NO-GO NOW (CONDITIONAL DEFER)`.** |
| **Why is iGPU slower than expected for `opus-mt-tc-big-en-vi`?** | **`batch=1` autoregressive Marian decoding is 50×+ memory-bandwidth-bound, not compute-bound**, and Iris Xe shares the **exact same system DRAM** as the CPU (`~36–48 GB/s` sustained). Meanwhile, SubFloat's existing `subfloat_ct2.dll` **already runs Intel oneDNN `v3.1.1` JIT AVX-512 VNNI INT8 GEMM (`u8s8s32`)** on Tiger Lake. Moving `batch=1` decode to iGPU trades AVX-512 VNNI + 8 MB L3 cache for OpenCL/DX12 per-step host-sync overhead over the same DRAM bus. |
| **Highest-ROI Immediate Path (`Option C`)** | Exhaust **zero-dependency CPU/CT2 wins** first: (1) `LC-P0H-1` clause-boundary gating (cuts the measured `96` prefix calls/session & concurrency-1 queue wait), (2) **newly discovered LM-head vocabulary shortlist (`vmap` / target-only projection)** — direct `model.bin` inspection proved **59.1% of the 57,538 output rows are unreachable for Vietnamese**, cutting per-token weight traffic by **`23.4%`** with `0 B` installer delta and `-0` to `-35 MB` RAM, and (3) testing `intra_threads = 3..4` on 4C/8T laptops where Zipformer ASR averages only `0.136 RTF`. Reopen an OpenVINO iGPU `DECISION` gate **only** if these CPU levers still fail to reach `<= 450 ms p95` on Dell-class hardware. |
| **Secondary Assessment: Zipformer EN ASR on iGPU?** | **HARD `NO-GO`.** Zipformer already runs at `RTF avg 0.136 / p95 0.296` (`42.5 / 94.5 ms` per `320 ms` chunk, `WER 2.68%`) on 2 CPU threads; stateful transducer caches + `beam(4)` joiner + INT8 op gaps risk regressions and crashes for zero perceptible gain. |

---

## 1. Baseline & Target Recap

### 1.1 Exact Inspected Architecture of Shipped `opus-mt-tc-big-en-vi` **[Measured]**

Direct binary inspection of `opus-mt-tc-big-en-vi` in the shared model cache (`SUBFLOAT_MODEL_DIR/opus-mt-tc-big-en-vi/`, converted by `tools/scripts/export-opus-mt-tc-big-en-vi.py` from `Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav@aec137963e3ab577a43692b5f0ebbefa285898c3`, Apache-2.0, CTranslate2 `4.9.2` `int8`):

| Property | Measured Value |
|---|---:|
| Pack total size on disk (5 files) | `244,099,635 B` (`232.79 MiB`) |
| `model.bin` (`TransformerSpec` rev 7, CT2 binary v6, 278 tensors) | `241,076,707 B` (`229.91 MiB`) |
| `shared_vocabulary.json` / `source.spm` / `target.spm` / `config.json` | `1.27 MiB` / `0.77 MiB` / `0.85 MiB` / `223 B` |
| Encoder / Decoder depth | **6 encoder layers + 6 decoder layers** (post-norm, ReLU) |
| Model width / FFN width / Attention heads | `d_model = 1024`, `d_ff = 4096`, `num_heads = 16` (`d_head = 64`), emb scale `32.0` |
| Shared vocabulary (`shared_vocabulary.json`) | **`57,538` tokens** (tied: `encoder/embeddings_0/weight` & `decoder/projection/weight` alias `decoder/embeddings/weight`) |
| Total non-scale parameters (tied) | **`236,382,418`** (`~236.4M`; untied equivalent `~354.2M`) |
| Tensor payload by dtype | `int8`: `224.19 MiB` (`235.08 MB`) · `float32` (biases, LN, scales, pos enc): `5.70 MiB` (`5.98 MB`) |

#### Per-Component Tensor Breakdown (`model.bin`) **[Measured]**

| Component | Non-Scale Params | INT8 + Scales Size | FP16 Equivalent | Executed When? |
|---|---:|---:|---:|---|
| Encoder (6 layers: self-attn + FFN) | `75,577,344` | `72.52 MiB` | `144.2 MiB` | Once per utterance |
| Decoder self-attention (6 layers) | `25,202,688` | `24.23 MiB` | `48.1 MiB` | **Every decode token** |
| Decoder cross-attention (6 layers: Q/O + cached K/V) | `25,202,688` | `24.23 MiB` | `48.1 MiB` | K/V once (`12.1 MiB`); **Q/O every token (`12.1 MiB`)** |
| Decoder FFN (6 layers) | `50,374,656` | `48.28 MiB` | `96.1 MiB` | **Every decode token** |
| Tied embeddings / LM head (`[57538, 1024]` + bias) | `58,976,450` | `56.63 MiB` | `112.6 MiB` | **LM head `[57538, 1024]` every decode token!** |
| Sinusoidal position encodings (`[1024, 1024]` FP32) | `1,048,576` | `4.00 MiB` | `2.0 MiB` | Indexed lookup |

#### Critical Unpruned-Vocabulary Finding **[Measured]**

Inspecting `shared_vocabulary.json` (`57,538` entries) against `source.spm` (`32,000` pieces) and `target.spm` (`32,000` pieces) revealed a major hidden bottleneck in the current unpruned multilingual pack:

- Only **`32,000 / 57,538` (`55.6%`)** of the output projection rows exist in `target.spm`; **`25,377` rows (`44.1%`)** are source-only (German/French/Portuguese/Spanish/English tokens).
- Because upstream `aav` targets multiple Austroasiatic languages, **`8,437` pieces inside `target.spm`** are Khmer script (`U+1780..U+17FF`), leaving only **`~23,563` (`40.9%`)** non-Khmer target pieces.
- Without a CTranslate2 `vmap` (vocabulary shortlist), **every single decode token multiplies `[1, 1024] × [1024, 57538]` = `58.92 MB` (INT8) / `117.84 MB` (FP16)** — **`40.1%` of total per-step decoder weight traffic** (`58.92M / 147.00M` matrix weights), of which **59.0%** is spent scoring unreachable non-Vietnamese tokens.

#### Token Length Distribution on SubFloat's 30-Segment Eval Set **[Measured]**

Tokenizing `tests/fixtures/eval/en-vi-tech-youtube-eval.json` (`n = 30`) directly with `opus-mt-tc-big-en-vi/{source.spm,target.spm}`:

| Sequence | Min | p50 | Mean | p90 | p95 | Max |
|---|---:|---:|---:|---:|---:|---:|
| Source tokens (incl. `>>vie<<` + `</s>`) | 7 | **29** | 27.9 | 35 | **36** | 38 |
| Target VI tokens (incl. `</s>`) | 9 | **29** | 27.6 | 35 | **35** | 38 |
| Source / Target words | 4 / 8 | 18 / 23 | 16.8 / 21.3 | 20 / 26 | 20 / 26 | 22 / 30 |

Long unsplit run-on streaming segments on live speech reach **`~40–45` target tokens** at p95/tail.

### 1.2 Current Dell i5-1145G7 Baseline vs. Target **[Measured]**

From real Windows runtime telemetry (`p0g-dell-retest.log`, `main@7749d93`, ~250 s Dual EN→VI session on Dell Core i5-1145G7, `processorCount = 8`, 2-thread Zipformer ASR + 2-thread CTranslate2 `int8` greedy `beam=1`):

| Metric | Measured Dell Baseline (`7749d93`) | Windows CI Baseline (`48212524639`) | P0-H Dell-Class Target |
|---|---:|---:|---:|
| `commit->tr` p50 / p95 / max | **`308 / 724 / 1,208 ms`** (`n=129`) | `220 / 839 / 1,353 ms` | **`p95 <= 450 ms`** |
| `final->tr` p50 / p95 / max | **`395 / 801 / 1,208 ms`** (`n=34`) | — | **`p95 <= 550 ms`** |
| MT call mix | `137` total (`prefix=96, final=34, refine=7`) | — | Reduce prefix churn (`LC-P0H-1`) |
| EN ASR (`sherpa-zipformer-en-giga-int8`, 2T) | `RTF avg 0.136 / p95 0.296`; chunk `42.5/94.5/124.8 ms` | `maxChunksBehind = 1` | Keep `WER <= 3.34%` Win, no regression |
| MT model load time | `516 ms` | — | Fast cold/warm load |
| Active Dual + Standard Private RAM | *(not sampled in log; post-unload `ws=3.8 / priv=159.7 MB`)* | **`609.9 MB`** (releases `506.3 MB`) | **`<= 650 MB` hard cap (`40.1 MB` headroom!)** |

**Crucial Architecture Fact Checked in `native/subfloat-ct2/CMakeLists.txt` [Measured]:**
SubFloat's existing CPU translator (`subfloat_ct2.dll`) is **already heavily optimized for Intel Tiger Lake**: it compiles CTranslate2 `v4.9.2` statically with **Intel oneDNN `v3.1.1`** (`WITH_DNNL=ON`, `ENABLE_CPU_DISPATCH=ON`, patched `dnnl_threadpool_interop_gemm_u8s8s32` over CTranslate2's non-spinning 2-thread pool, `beam_size = 1` greedy). On Core i5-1145G7, oneDNN JIT-dispatches **AVX-512 VNNI** INT8 matrix kernels natively.

---

## 2. Roofline Physics of `opus-mt-tc-big-en-vi` on Intel Iris Xe (80 EU) **[Analytical]**

### 2.1 Hardware Specifications (Intel Core i5-1145G7 / Tiger Lake-UP3)

Per official Intel ARK specifications for Core i5-1145G7:
- **CPU:** 4C/8T Willow Cove, 8 MB L3 Smart Cache, AVX-512 + AVX-512 VNNI, 15–28 W configurable package TDP.
- **iGPU:** **Intel Iris Xe Graphics, 80 EUs** (640 ALU pipelines), max dynamic boost **1.30 GHz** (~1.10 GHz sustained under 15–28 W combined CPU+GPU package TDP):
  - **FP32:** `1.41 TFLOPS` (1.10 GHz sustained) / `1.66 TFLOPS` (1.30 GHz boost)
  - **FP16:** `2.82 TFLOPS` (sustained) / `3.33 TFLOPS` (boost)
  - **INT8 (DP4a):** `5.63 TOPS` (sustained) / `6.66 TOPS` (boost)
- **Unified Shared Memory (CPU + iGPU share the same 2 channels):**
  - **DDR4-3200** (common in business Dell Latitude 5420/5520): `51.2 GB/s` theoretical peak -> **`~36 GB/s`** sustained effective iGPU bandwidth while 2T ASR + DWM compositor are active.
  - **LPDDR4x-4267** (ultrabook Dell Latitude 7420 / XPS 13): `68.3 GB/s` theoretical peak -> **`~48 GB/s`** sustained effective iGPU bandwidth under concurrent ASR + desktop video playback.

### 2.2 Why `batch=1` Autoregressive Decoding Cannot Use Iris Xe's TFLOPS

1. **Encoder (runs ONCE per utterance, `L_src = 29..36` tokens):**
   - `75.50M` matrix weights (`72.5 MiB` INT8 / `144.2 MiB` FP16); `~5.47 GFLOPs` at `L_src = 36`.
   - Arithmetic intensity: `~36–72 FLOPs/byte` (compute/mixed regime). Iris Xe runs the encoder in **`~4–10 ms`** vs **`~15–30 ms`** on 2T CPU.
   - **Impact:** Encoder is only **`~5–10%`** of end-to-end translation time.
2. **Autoregressive Decoder (runs `L_tgt = 29..45` SEQUENTIAL steps at `batch=1`, KV-cached):**
   - Cross-attention K/V (`12.58M` weights) are computed once on step 0 (`~0.91 GFLOPs`, `~1–2 ms`) and cached.
   - Every single decode token executes GEMVs over **`146,999,296` matrix weights (`147.00M`)**:
     - 6 × self-attn (`25.17M`) + 6 × cross-attn Q/O (`12.58M`) + 6 × FFN (`50.33M`) + LM head (`58.92M`).
   - Per-step FLOPs = `2 × 147.00M = 0.2940 GFLOPs`.
   - **Arithmetic intensity at `batch=1`:** **`1.0 FLOP/byte` (FP16)** or **`2.0 FLOPs/byte` (INT8)** — **58× to 69× below Iris Xe's compute ridge point** (`58.7–69.3 FLOPs/byte` FP16 and `117.3–138.7 OPS/byte` INT8 at `48 GB/s`).
   - **Consequence:** Iris Xe's 80 EUs sit >95% stalled waiting on shared system DRAM and host command-queue synchronization.

#### Pure Shared-DRAM Bandwidth Floor per Utterance (Before Any GPU Dispatch/Sync Overhead) **[Analytical]**

*(Verified programmatically in `tests/SubFloat.Engines.Tests/Compute/IgpuMtRooflineTests.cs`; includes `1.5 MB/step` for biases, LayerNorm, scales, and KV-cache reads.)*

| Weight Precision | Weight Traffic / Token | Sustained DRAM BW | Pure DRAM Floor / Token | 29 Tokens (`p50`) | 35 Tokens (`p95`) | 45 Tokens (Long Tail) |
|---|---:|---:|---:|---:|---:|---:|
| **FP16 (2 B/w)** | `295.50 MB` | `36 GB/s` (DDR4-3200) | `8.21 ms` | `238.0 ms` | `287.3 ms` | `369.4 ms` |
| **FP16 (2 B/w)** | `295.50 MB` | `48 GB/s` (LPDDR4x-4267) | `6.16 ms` | `178.5 ms` | `215.5 ms` | `277.0 ms` |
| **INT8 (1 B/w)** | `148.50 MB` | `36 GB/s` (DDR4-3200) | `4.12 ms` | `119.6 ms` | `144.4 ms` | `185.6 ms` |
| **INT8 (1 B/w)** | `148.50 MB` | `48 GB/s` (LPDDR4x-4267) | `3.09 ms` | `89.7 ms` | `108.3 ms` | `139.2 ms` |
| **W4A16 + INT8 LM head** | `108.86 MB` | `36 GB/s` (DDR4-3200) | `3.02 ms` | `87.7 ms` | `105.8 ms` | `136.1 ms` |
| **W4A16 + INT8 LM head** | `108.86 MB` | `48 GB/s` (LPDDR4x-4267) | `2.27 ms` | `65.8 ms` | `79.4 ms` | `102.1 ms` |

---

## 3. Option A — OpenVINO (Intel Priority) on Intel Iris Xe

### 3.1 Model Export Path (MarianMT -> OpenVINO IR)

- **Exportability:** **YES (supported, non-trivial runtime plumbing).** `Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav` (`MarianMTModel`) is supported by Hugging Face `optimum-intel` (`OVModelForSeq2SeqLM`), which exports three IR graphs (`encoder_model.xml/.bin`, `decoder_model.xml/.bin`, `decoder_with_past_model.xml/.bin` — or stateful `ReadValue`/`Assign` KV-cache IR in newer Optimum Intel / OpenVINO `2024.4+`).
- **Precision options via NNCF (`nncf.compress_weights`):**
  - **FP16:** Lossless quality, `~475 MB` IR on disk, `295.5 MB/step` traffic (too slow and blows RAM).
  - **INT8 (`W8A16` weight compression):** `~245–270 MB` IR on disk, `148.5 MB/step` traffic; preserves Vietnamese diacritic/fact quality closely to CT2 `int8` (still requires full 30-seg eval validation).
  - **INT4 (`W4A16` on decoder blocks + `INT8` LM head):** `~165–185 MB` IR on disk, `~108.9 MB/step` traffic; highest speed potential, **unverified Vietnamese quality** on a 236M multilingual seq2seq model (INT4 on small encoder-decoder models frequently degrades rare terms/diacritics and increases `OpusMtFactGuard` rejections).
- **Dual-format packaging penalty:** OpenVINO **cannot** read SubFloat's existing CTranslate2 `model.bin`. Supporting OpenVINO GPU requires converting, pinning, SHA-256-verifying, and hosting a **second ~250 MB model pack** per language pair on `hanphanr1/subfloat-models` — and if GPU fails at runtime, seamless CPU fallback still requires the `232.8 MiB` CT2 pack on disk (**~480–500 MB** combined user disk).

### 3.2 C# / .NET 10 Integration Path

- **Bindings:** `OpenVINO.CSharp.API` (`2025.4.0`, `0.45 MiB`, Apache-2.0) or a custom minimal P/Invoke wrapper directly over `openvino_c.dll` (`0.22 MiB`, Apache-2.0) to avoid third-party binding lag (`OpenVINO.CSharp.API` lags `OpenVINO.runtime.win 2026.5.0` by ~11 months on NuGet).
- **Missing pieces CTranslate2 currently gives us for free:** OpenVINO IR only executes raw tensor forward passes. SubFloat would have to re-implement and maintain in C#/C++:
  1. SentencePiece (`source.spm` / `target.spm`) tokenization + `>>vie<<` prefix prepending (or reuse SentencePiece from `subfloat_ct2.dll`),
  2. The autoregressive greedy decode loop, KV-cache buffer ping-ponging (6 layers × 4 tensors = 24 KV tensors), `no_repeat_ngram_size = 3`, `repetition_penalty = 1.2`, per-step cancellation, and `max_decoding_length` capping,
  3. **Static-padded or stateful KV-cache reshaping** — leaving `past_sequence_length` fully dynamic on `GPU` forces per-step dynamic-shape kernel dispatch overhead (`+2.5–5.0 ms/step`) and much longer first-run compilation.

### 3.3 Concrete Latency Analysis on Intel Iris Xe (80 EU) **[Analytical / Estimated]**

Adding realistic host-device command-queue dispatch, logits argmax/sync, and SentencePiece overhead on top of the §2.2 DRAM floor (`~1.5–3.0 ms/step` with static/stateful KV-cache; `~2.5–5.0 ms/step` with dynamic KV-cache; plus `~6–12 ms` encoder + tokenize):

| OpenVINO GPU Configuration | Per-Token Estimate (DRAM + Dispatch) | Single-Shot p50 (29 tok) | Single-Shot p95 (35–45 tok) | Expected Dell `commit->tr p95` (with `LC-P0H-1` gating) | Hits `<= 450 ms p95`? |
|---|---:|---:|---:|---:|:---:|
| **OpenVINO GPU FP16** (LPDDR4x / DDR4) | `8.5–13.0 ms/tok` | `260–390 ms` | `310–590 ms` | **`360–620 ms`** | **NO** (barely matches or loses to 2T CPU) |
| **OpenVINO GPU INT8 (`W8A16`, static/stateful KV)** — LPDDR4x | `5.0–7.5 ms/tok` | `155–230 ms` | `185–350 ms` | **`240–430 ms`** | **Borderline YES** (~1.7–2.2× vs current 724 ms) |
| **OpenVINO GPU INT8 (`W8A16`, static/stateful KV)** — DDR4-3200 | `6.0–8.5 ms/tok` | `185–260 ms` | `220–395 ms` | **`280–470 ms`** | **Marginal / Risky** (DDR4 laptops can miss 450 ms) |
| **OpenVINO GPU INT4 (`W4A16` + INT8 head)** | `4.0–6.5 ms/tok` | `125–200 ms` | `150–305 ms` | **`190–360 ms`** | **YES (speed)** — **Unverified VI quality** |

- **Concurrent ASR & Shared Package TDP Caveat:** Offloading MT frees the 2 CPU cores/L3 cache currently shared with Zipformer ASR (`0.136 RTF`). However, Tiger Lake-UP3 enforces a **shared 15–28 W package TDP** across CPU + Iris Xe: driving 80 EUs at `1.1–1.3 GHz` consumes `~8–12 W`, which can reduce CPU turbo frequency during sustained sessions (a mild partial offset, though ASR has ample headroom at `0.136 RTF`).

### 3.4 Exact Footprint, RAM/VRAM & Stability Audit (`RULES-LIGHT.md`)

#### Verified Native Binary / Installer Size Delta **[Measured from NuGet ZIP Central Directory]**

Querying `OpenVINO.runtime.win 2026.5.0` (Apache-2.0, published `2026-12-03`, `76.80 MiB` compressed `.nupkg`, 49 entries) directly via NuGet metadata:

| File (`runtimes/win-x64/native/`) | Uncompressed | Compressed (Zip) | Needed for GPU-Only IR? |
|---|---:|---:|:---:|
| `openvino_intel_npu_compiler.dll` (+ NPU plugin/loader/vm) | `105.35 MiB` | `40.30 MiB` | No (strip!) |
| `openvino_intel_cpu_plugin.dll` | `44.74 MiB` | `11.99 MiB` | No (unless OV CPU fallback) |
| `openvino_intel_gpu_plugin.dll` | **`32.20 MiB`** | **`11.34 MiB`** | **Yes** |
| `openvino.dll` | **`16.19 MiB`** | **`5.46 MiB`** | **Yes** |
| Non-IR frontends (ONNX/TF/PyTorch/GGUF/Paddle/TFLite) + auto/hetero | `19.34 MiB` | `6.98 MiB` | No (strip!) |
| `openvino_ir_frontend.dll` | **`0.49 MiB`** | **`0.21 MiB`** | **Yes** |
| `tbb12.dll` + `tbbbind_2_5.dll` + `tbbmalloc.dll` | **`0.63 MiB`** | **`0.25 MiB`** | **Yes** |
| `openvino_c.dll` | **`0.22 MiB`** | **`0.08 MiB`** | **Yes** |
| **Subtotal — Unstripped `OpenVINO.runtime.win`** | **`~220 MiB`** | **`76.80 MiB`** | Unacceptable |
| **Subtotal — Aggressively Stripped GPU-Only Minimal Set** | **`49.73 MiB`** | **`17.34 MiB`** | (+ `0.45 MiB` managed wrapper if used) |

For reference, SubFloat's **entire existing win-x64 native stack** (`sherpa-onnx` `21.36 MiB` + `Whisper.net` CPU+Vulkan `57.21 MiB` + `subfloat_ct2.dll` `~6–8 MiB`) is **`~85 MiB` uncompressed**. Even stripped, OpenVINO GPU increases native DLL weight by **`+58%` (`+49.7 MiB` uncompressed / `+17.3 MiB` installer zip)**.

#### RAM + Shared VRAM Overhead, Cold Start & Stability **[Analytical / Estimated]**

- **Active Memory vs. `RULES-LIGHT.md` (`<= 650 MB` Dual + Standard hard cap; currently `609.9 MB` on Windows CI -> only `40.1 MB` headroom!):**
  - On Iris Xe (UMA), GPU memory **is** system RAM. OpenVINO GPU loads `openvino_intel_gpu_plugin.dll`, the Intel OpenCL/Level Zero runtime (`igdrcl64.dll`), and the Intel Graphics Compiler (`igc64.dll`), plus GPU weight allocations and CPU staging buffers.
  - Steady-state active delta over CTranslate2 `int8`: **`+120 to +250 MB` (INT8)** or **`+340 to +490 MB` (FP16)** -> **`~730–860 MB` (INT8)** or **`~950–1,100 MB` (FP16)** total Dual + Standard RAM+VRAM. **Both exceed the `650 MB` `RULES-LIGHT.md` ceiling.**
  - **Unload retention risk:** On Windows, `igc64.dll` / Intel OpenCL driver heaps frequently retain **`50–120 MB`** of committed private memory even after `ov_compiled_model_free` until process exit, threatening SubFloat's `<= 60 MB` idle / `>= 150 MB` post-unload release gate.
- **Cold-Start Kernel Compilation:** First-ever load compiles OpenCL kernels for `encoder` + `decoder` + `decoder_with_past` via `igc64.dll` — typically **`5–20 seconds`** on Iris Xe (blocking first translation and spiking RAM by `+150–300 MB` during compile). Persisting `CACHE_DIR` (`%LocalAppData%\SubFloat\ov-cache\`, `~30–80 MB` on disk) drops warm loads to **`~0.8–2.0 s`** (vs `516 ms` measured for CT2), **but Windows Update Intel DCH graphics driver updates invalidate the cache and re-trigger the `5–20 s` stall**.
- **Stability & Fallback:** Intel-only (AMD Radeon iGPU, NVIDIA, headless/RDP, and CI VMs get zero benefit and must fall back to CPU CT2). Broken OEM Intel drivers or a >2 s GPU stall trigger Windows TDR (`DEVICE_LOST`) or a native access violation inside `igc64.dll`, crashing the process unless gated behind an out-of-process child probe (`SubFloat.exe --probe-gpu` pattern in `ComputeSelector.cs`).

---

## 4. Option B — ONNX Runtime DirectML (`Microsoft.ML.OnnxRuntime.DirectML`) on Windows DX12

### 4.1 Verified Footprint & Critical Ecosystem Blockers **[Measured]**

SubFloat already ships `org.k2fsa.sherpa.onnx.runtime.win-x64 1.13.8`, which bundles its own CPU-only `onnxruntime.dll`. Direct inspection of both NuGet packages revealed **two hard structural blockers**:

1. **Exact DLL & Maintenance-Mode Collision [Measured]:**
   - `org.k2fsa.sherpa.onnx.runtime.win-x64 1.13.8` ships `onnxruntime.dll` (`16.97 MiB` uncompressed), whose PE `FileVersion` is **`1.28.2`** (CPU-only).
   - `Microsoft.ML.OnnxRuntime.DirectML` latest on NuGet is **`1.24.4`** (published `2026-03-17`, four minor versions behind) — because Microsoft placed standalone DirectML / `Microsoft.ML.OnnxRuntime.DirectML` into **maintenance mode** (sustained engineering only; active Windows AI investment moved to Windows ML / `Microsoft.Windows.AI.MachineLearning`).
   - Adding `Microsoft.ML.OnnxRuntime.DirectML` directly into `SubFloat.Engines.csproj` causes a **filename/ABI collision on `runtimes/win-x64/native/onnxruntime.dll`**. Avoiding the collision requires either:
     - **Side-by-side native isolation** (separate subfolder + `NativeLibrary.SetDllImportResolver`): ships **TWO** copies of `onnxruntime.dll` (`16.97 MiB` + `16.53 MiB`) plus `DirectML.dll` (`17.67 MiB`), OR
     - **Forking & custom-compiling `sherpa-onnx-c-api.dll`** against ORT `1.24.4` DirectML — coupling ASR stability to a maintenance-mode ORT release and breaking upstream `org.k2fsa.sherpa.onnx` NuGet updates.
2. **Exact Verified Size Delta [Measured from NuGet ZIP Central Directories]:**
   - `Microsoft.ML.OnnxRuntime.DirectML 1.24.4` (`11.88 MiB` nupkg): `runtimes/win-x64/native/onnxruntime.dll` = **`16.53 MiB`** uncompressed / **`5.76 MiB`** zip.
   - `Microsoft.AI.DirectML 1.15.4` (`192.92 MiB` nupkg due to Xbox Scarlett/ARM64/x86/Debug payloads; build targets copy `x64-win` only): `bin/x64-win/DirectML.dll` = **`17.67 MiB`** uncompressed / **`8.90 MiB`** zip (required for Win10/11 op parity over older inbox `System32\DirectML.dll`).
   - `Microsoft.ML.OnnxRuntime.Managed`: **`~1.00 MiB`**.
   - **Total win-x64 side-by-side delta:** **`+35.20 MiB` uncompressed / `+15.0 MiB` zip** (plus **`~475 MB`** FP16 ONNX model pack on disk alongside the `232.8 MiB` CT2 fallback pack).

### 4.2 Engineering Reality Check: Autoregressive MarianMT on DirectML **[Analytical / Estimated]**

Even ignoring the DLL collision, DirectML is poorly suited to `batch=1` MarianMT encoder-decoder inference:

1. **Dynamic KV-Cache Shape Penalties:** Standard Optimum ONNX export of MarianMT (`decoder_with_past_model.onnx`) leaves `past_sequence_length` dynamic (`-1`). In `DmlExecutionProvider`, dynamic `Shape`/`Concat`/`Slice` subgraphs force CPU graph partitioning with per-step `MemcpyToHost`/`MemcpyFromHost` synchronization barriers and D3D12 metacommand re-evaluation as KV length grows (`1, 2, ..., 45`). Avoiding this requires hand-rewriting the ONNX export to a **static-padded KV-cache + IO Binding** (`onnxruntime-genai` automates this for decoder-only LLMs, **not** MarianMT encoder-decoder models).
2. **INT8 Op Coverage & CPU Ping-Pong:** Dynamic INT8 ONNX graphs (`DynamicQuantizeLinear` + `MatMulInteger`) frequently suffer partial CPU fallback on DirectML, causing host↔device ping-pong transfers that run **slower than CPU-only execution**. Reliable GPU-resident execution on DirectML therefore requires **FP16 weights** (`295.5 MB/step`, `~475 MB` model size).
3. **D3D12 Per-Step Command Submission Latency:** At `batch=1`, submitting a D3D12 command list + fence wait per token adds **`~3–8 ms/step`** on Iris Xe drivers on top of the **`6.16–8.21 ms/step`** FP16 DRAM floor -> **`~10–16 ms/token`**.
4. **Expected Dell Latency & Footprint:**
   - Single-shot p50 (29 tok): **`~300–475 ms`**; p95 (35–45 tok): **`~370–720+ ms`** (and **`> 900 ms`** if dynamic KV-cache triggers CPU fallback).
   - Expected Dell `commit->tr p95`: **`~430–720+ ms`** — **does NOT reliably beat 2T AVX-512 VNNI CPU (`724 ms`) and misses `<= 450 ms p95`**.
   - Active RAM + shared VRAM delta: **`+280 to +450 MB`** (FP16 weights `460 MiB` + D3D12 device/command buffers + static KV cache) -> **`~890–1,060 MB`** total Dual + Standard (severe `RULES-LIGHT.md` breach).
   - Cold-start D3D12 shader/metacommand compile: **`~2–6 s`** first run (`~1–2 s` warm via OS shader cache); cross-vendor DX12 support (Intel/AMD/NVIDIA) is its only advantage over OpenVINO, but does not offset the latency, RAM, collision, and maintenance-mode penalties.

---

## 5. Option C — Comparison Against CPU-Only Alternatives (Reference Context)

Before accepting `+17 MiB` installer bloat, `+120–250 MB` RAM over budget, dual model hosting, and GPU driver crash risk, **four CPU-only levers** deserve direct comparison:

### 5.1 `LC-P0H-1` Clause-Boundary Gating + Prefix Rate Reduction (In Progress — Zero Deps)
- In `p0g-dell-retest.log`, **`96` of `137` MT calls (`70%`) were speculative prefixes** (`1` call every `1.8 s`). Because local MT runs at concurrency `1`, a `final` arriving mid-prefix waits in queue (`final->tr p50 = 395 ms` vs `commit->tr p50 = 308 ms`; `max = 1,208 ms` = back-to-back queued decodes).
- `LC-P0H-1` blocks unstable short prefixes (also fixing the `"đại từ"` mistranslation), cutting MT call frequency by `~40–60%`, eliminating queue-wait spikes, and reducing CPU/thermal contention with Zipformer ASR — at **`0 B` installer delta** and **`0 MB` RAM delta**.

### 5.2 Newly Identified CTranslate2 Wins: Vocabulary Shortlist (`vmap`) + Thread Tuning (Zero New Deps!)
1. **LM-Head Vocabulary Shortlist (`vmap`) or Target-Only Projection:**
   - As measured in §1.1, **`59.0%` (`33,975 / 57,538`)** of `opus-mt-tc-big-en-vi`'s output projection rows are unreachable for Vietnamese (`25,377` source-only tokens + `8,437` Khmer tokens).
   - CTranslate2 `v4.9.2` (already compiled into `subfloat_ct2.dll`) natively supports `vocabulary_map` (`vmap`) / target-vocabulary shortlisting, or `export-opus-mt-tc-big-en-vi.py` can emit a `target.spm` / non-Khmer-filtered output projection.
   - **Analytical impact:** Cuts LM-head GEMV FLOPs by **`44.4%` (`target.spm` 32k) to `59.0%` (non-Khmer 23.6k)** and cuts total per-step INT8 weight memory traffic by **`17.6%` (`122.4 MB/step`) to `23.4%` (`113.7 MB/step`)** -> estimated **`~18–25%` CPU decode speedup** with **`0 B` installer delta** and **`0 MB` to `-35 MB` LESS RAM**!
2. **MT Thread Scaling (`intra_threads = 3` or `4` on 4C/8T CPUs):**
   - Currently `OpusMtTranslatorOptions.DefaultIntraThreads = 2` even on 4-physical-core / 8-thread laptops (`processorCount = 8`), leaving ~1.5–2 physical cores idle during MT bursts because Zipformer ASR averages only `0.136 RTF` (`~0.27` cores mean).
   - Because `subfloat_ct2.dll` uses a **non-spinning** oneDNN threadpool (workers sleep on a condition variable when idle), raising `intra_threads` to `3` (or `4` when `PhysicalCoreCount >= 4`) adds zero idle CPU and can shave another **`~15–25%`** off single-shot decode latency (to be empirically validated under the `LC-P0H-1` Dell-class contended replay gate).

### 5.3 OpenVINO CPU Plugin (AVX-512 VNNI) — Redundant vs. Existing `subfloat_ct2.dll`
- SubFloat's `subfloat_ct2.dll` (`~6–8 MiB`) **already links Intel oneDNN `v3.1.1`** with runtime AVX-512 VNNI dispatch (`dnnl_threadpool_interop_gemm_u8s8s32`) inside a tight C++ Marian loop.
- Switching CPU inference to `openvino_intel_cpu_plugin.dll` (`44.74 MiB` + `openvino.dll` `16.19 MiB` = **`+61 MiB` uncompressed / `+17.5 MiB` zip**) runs the same underlying Intel oneDNN AVX-512 VNNI GEMM kernels for **`~0–5%` difference** (often slightly slower on short seq2seq loops). **Verdict: `NO-GO`.**

### 5.4 Commercial-Safe Smaller / Distilled MT Models (Longer-Term v0.2 Option)
- **Hard license rule (`LEAD.md` §1 & `ModelCatalogValidator`):** Only `Apache-2.0`, `MIT`, or `CC-BY-4.0` models are allowed. **`facebook/nllb-200-*` (`CC-BY-NC-4.0`) and `VietAI/envit5-translation` (`OpenRAIL-M`) remain strictly banned.**
- Off-the-shelf `HPLT/translate-en-vi-v2.0-hplt_opus` (CC-BY-4.0, Transformer-base ~60M) was already evaluated in `docs/p0g-vi-model-eval.md` as below `opus-mt-tc-big-en-vi` quality; `opus-mt-en-vi` (Light, `2.08/5`) is unacceptable as default.
- **Highest-ROI cross-vendor architecture if CPU tuning still falls short in v0.2:** Knowledge-distilling `opus-mt-tc-big-en-vi` (Apache-2.0) into a **shallow-decoder student (`6 encoder layers / 2 decoder layers`, Bergamot/Firefox Translations pattern)** cuts autoregressive decoder weight reads by **~2.5×** on **EVERY** CPU (Intel, AMD, ARM) while **lowering** active RAM by `~100 MB` and adding **zero** new native DLLs.

---

## 6. Secondary Assessment — Moving Zipformer EN ASR onto iGPU Later

| Factor | Measured / Concrete Assessment |
|---|---|
| **Current CPU Performance [Measured]** | `sherpa-zipformer-en-giga-int8` (`187.8 MB` encoder + `0.54 MB` decoder + `0.26 MB` joiner) on Dell i5-1145G7 (2 CPU threads, `spin=off`): **`RTF avg 0.136 / p95 0.296`**, chunk decode **`42.5 ms p50 / 94.5 ms p95 / 124.8 ms max`** per `320 ms` chunk, `maxChunksBehind = 1`, `WER = 2.68%` (NASA+music). Already **~7× faster than real time**, using only ~7% of total 4C/8T CPU capacity. |
| **Architecture Fit for iGPU** | **Poor.** Streaming Zipformer passes ~30–40 small cached state tensors across every `320 ms` chunk, followed by an autoregressive `beam(4)` transducer joiner (`0.26 MB`) running dozens of tiny steps per chunk. |
| **Runtime & Op Risks** | Upstream `org.k2fsa.sherpa.onnx 1.13.8` NuGet is CPU-only (`-DSHERPA_ONNX_ENABLE_DIRECTML=ON` requires custom C++ builds). Both DirectML and OpenVINO EPs have documented issues with `int8` quantized streaming Zipformer ops, cached state tensor shapes, and subgraph CPU fallback ping-pong that frequently **increase** chunk latency while adding `+150–300 MB` RAM+VRAM and GPU driver crash risk directly onto the primary speech pipeline. |
| **Verdict** | **HARD `NO-GO`.** Keep Zipformer EN ASR on CPU (`2T spin=off`); it is already fast, rock-stable, and not the latency bottleneck. |

---

## 7. Concrete Verdict & Decision Matrix

### 7.1 Side-by-Side Decision Matrix

| Option | Expected Dell `commit->tr p95` *(vs `724 ms` baseline)* | Installer Size Delta *(Uncomp / Zip)* | Extra RAM + Shared VRAM *(vs `609.9 MB` / `650 MB` cap)* | Cold-Start Cost | Vendor Coverage & Risk / Stability | Verdict |
|---|---:|---:|---:|---:|---|---|
| **Baseline: CT2 `int8` CPU (2T, `7749d93`)** | **`724 ms`** *(Measured)* | `0 B` | `0 MB` (`609.9 MB` total) | `516 ms` *(Measured)* | All x64 CPUs · Rock-stable | Baseline (too slow at p95) |
| **Option C1: `LC-P0H-1` Gating + CT2 `vmap` Shortlist + `3–4T` CPU** | **`~360–460 ms`** *(Est.)* | **`0 B`** | **`-35 to 0 MB`** (`~575–610 MB`, **PASS**) | `~500 ms` | All x64 CPUs · Rock-stable · Zero new deps | **GO FIRST (Priority 1)** |
| **Option A1: OpenVINO Intel GPU (`INT8 W8A16`, static/stateful KV)** | **`240–430 ms`** (LPDDR4x) / **`280–470 ms`** (DDR4) *(Est.)* | **`+49.7 MiB / +17.3 MiB`** *(stripped)* + `~250 MB` IR pack | **`+120 to +250 MB`** (`~730–860 MB`, **BREACHES `650 MB`**; `50–120 MB` unload retention risk) | **`5–20 s`** first run & per driver update (`0.8–2.0 s` cached) | **Intel GPU only** · `igc64.dll`/TDR crash risk · Needs child probe + dual model packs | **`NO-GO NOW` (Conditional Defer)** |
| **Option A2: OpenVINO Intel GPU (`FP16`)** | **`360–620 ms`** *(Est.)* | `+49.7 MiB / +17.3 MiB` + `~475 MB` IR pack | **`+340 to +490 MB`** (`~950–1,100 MB`, **SEVERE BREACH**) | `5–20 s` first run | Intel GPU only · Same stability risk | **`NO-GO`** |
| **Option B: ONNX Runtime DirectML (`FP16`, Win DX12)** | **`430–720+ ms`** *(Est.; >900 ms if dyn-KV fallback)* | **`+35.2 MiB / +15.0 MiB`** *(side-by-side)* + `~475 MB` ONNX pack | **`+280 to +450 MB`** (`~890–1,060 MB`, **SEVERE BREACH**) | `2–6 s` first run (`1–2 s` warm) | Cross-vendor DX12 · **Maintenance mode (`1.24.4` vs sherpa `1.28.2` DLL collision)** · Dynamic KV/INT8 pitfalls | **`NO-GO`** |
| **Option C2: OpenVINO CPU (`INT8` AVX-512 VNNI)** | `~680–740 ms` *(Est.)* | `+61.4 MiB / +17.6 MiB` + `~250 MB` IR pack | `+60 to +120 MB` (`~670–730 MB`, **BREACH**) | `~1–2 s` | Redundant with `subfloat_ct2.dll` (already uses oneDNN `v3.1.1` AVX-512 VNNI) | **`NO-GO`** |
| **Option C3 (v0.2): Shallow-Decoder Distilled Student (`6e/2d` CT2 `int8`)** | **`~200–320 ms`** *(Est.)* | **`0 B`** (`~130 MB` model pack) | **`-100 MB`** (`~510 MB`, **PASS**) | `~350 ms` | All CPUs · Zero new deps · Needs offline distillation training + 30-seg judge | **Recommended v0.2 Track** |

### 7.2 Actionable Recommendation & Exact Decision Trigger

1. **Immediate Action (P0-H): DO NOT add OpenVINO or DirectML dependencies to `src/`.**
   - Reject **ONNX Runtime DirectML (`Option B`)** permanently for MarianMT: wrong precision regime (FP16 DRAM-bound), dynamic KV-cache overhead, maintenance-mode status, and `onnxruntime.dll` version collision (`1.24.4` vs `1.28.2`).
   - Defer **OpenVINO Intel GPU (`Option A`)**: the best-case INT8 speedup on Iris Xe does not justify violating `RULES-LIGHT.md` (`+120–250 MB` RAM over the `650 MB` ceiling, `+17.3 MiB` installer zip, `+250 MB` duplicate model pack, `5–20 s` first-run/driver-update compile stalls, Intel-only coverage, and `igc64.dll` unload retention/TDR crash risk) while major zero-dependency CPU gains remain untouched.
2. **Execute Next (Zero-Dependency CPU Path):**
   - Finish `LC-P0H-1` (clause-boundary gating + Dell-class constrained replay gate) and measure the real constrained `commit->tr p95` and `final->tr p95`.
   - If `LC-P0H-1` alone lands above `450 ms p95` on the Dell-class profile, run a small, zero-dependency follow-up slice implementing **CTranslate2 LM-head vocabulary shortlisting (`vmap` / target-only projection, cutting 59% unreachable rows -> `-23.4%` per-step memory reads)** + **`intra_threads = 3..4` tuning** on 4-core+ CPUs.
3. **Exact `DECISION` Trigger to Reopen OpenVINO Intel GPU:**
   - Reopen a formal `DECISION` wake for Lead/Product Owner **only if** all three conditions hold simultaneously:
     1. `LC-P0H-1` + CT2 `vmap` shortlist + `intra_threads` tuning still leaves Dell-class `commit->tr p95 > 450 ms` on `opus-mt-tc-big-en-vi`, **AND**
     2. Lead/Product Owner explicitly approves relaxing `RULES-LIGHT.md` for an opt-in Intel-GPU tier (`<= 850 MB` active RAM+VRAM ceiling, `+17.3 MiB` installer zip delta, `+250 MB` OpenVINO IR model pack, and `5–20 s` one-time shader compile UX), **AND**
     3. A real-hardware micro-benchmark on Dell i5-1145G7 confirms OpenVINO NNCF INT8 stateful-KV achieves `<= 380 ms p95` with `0` quality regression on the 30-seg eval set and clean post-unload memory release.
   - Otherwise, if further speed headroom is desired in v0.2 while staying 100% faithful to `RULES-LIGHT.md`, invest in a **6-encoder / 2-decoder distilled CT2 `int8` student** of `opus-mt-tc-big-en-vi` (works on every CPU, lowers RAM, zero extra DLLs).

---

## 8. Sources & Verification Notes

- **Local Binary & Model Inspection (Measured):**
  - `SUBFLOAT_MODEL_DIR/opus-mt-tc-big-en-vi/{config.json,model.bin,shared_vocabulary.json,source.spm,target.spm}` (`catalog.json` entry `opus-mt-tc-big-en-vi`, pinned `Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav@aec137963e3ab577a43692b5f0ebbefa285898c3`).
  - `tests/fixtures/eval/en-vi-tech-youtube-eval.json` (30 segments tokenized with real `source.spm` / `target.spm`).
  - `native/subfloat-ct2/{CMakeLists.txt,build.sh,patches/ctranslate2-dnnl-threadpool.patch}` (CTranslate2 `v4.9.2`, SentencePiece `v0.2.1`, static oneDNN `v3.1.1`).
  - `org.k2fsa.sherpa.onnx.runtime.win-x64 1.13.8` (`onnxruntime.dll` PE `FileVersion = 1.28.2`, `16.97 MiB`; `sherpa-onnx-c-api.dll`, `4.39 MiB`), `Whisper.net.Runtime.Vulkan 1.9.1` (`ggml-vulkan-whisper.dll`, `55.33 MiB`).
  - Dell runtime log (`p0g-dell-retest.log`, `main@7749d93`) and Windows CI measurements (`docs/PERF.md` §8.1.1, §8.5; `docs/p0g-vi-model-eval.md`).
- **NuGet Package Metadata & ZIP Central Directories (Measured, 2026-12-10):**
  - `OpenVINO.runtime.win 2026.5.0` (`76.80 MiB` nupkg, Apache-2.0) & `OpenVINO.CSharp.API 2025.4.0` (`0.45 MiB`).
  - `Microsoft.ML.OnnxRuntime.DirectML 1.24.4` (`11.88 MiB` nupkg, `win-x64/onnxruntime.dll` `16.53 MiB`) & `Microsoft.AI.DirectML 1.15.4` (`192.92 MiB` nupkg, `x64-win/DirectML.dll` `17.67 MiB`).
- **Hardware & Runtime Specifications (Cited):**
  - Intel ARK: Core i5-1145G7 (Tiger Lake-UP3, 4C/8T, 8 MB L3, AVX-512 VNNI, DDR4-3200 / LPDDR4x-4267 dual-channel, Iris Xe 80 EU up to 1.30 GHz).
  - OpenVINO / Optimum Intel (`OVModelForSeq2SeqLM`, `ov::cache_dir` / `CACHE_DIR`, Intel GPU plugin OpenCL kernel compilation & dynamic-shape overhead).
  - Microsoft DirectML / ONNX Runtime DirectML documentation (maintenance-mode transition to Windows ML, `DmlExecutionProvider` dynamic `Shape` CPU fallback, `DynamicQuantizeLinear` partitioning, IO Binding / static-shape recommendations).
  - `k2-fsa/sherpa-onnx` documentation (DirectML / OpenVINO EP build flags and streaming transducer quantized-op caveats).
- **Executable Arithmetic Verification:** `tests/SubFloat.Engines.Tests/Compute/IgpuMtRooflineTests.cs`.
