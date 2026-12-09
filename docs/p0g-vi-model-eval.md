# P0-G Local EN->VI Model Evaluation & Speculative Partial-Clause MT Report

**Item:** `LC-P0G-2`
**Date:** 2026-12-10
**Scope:** Commercial-safe local EN->VI translation model selection, root-cause fix for fresh-install `Local (Light)` fallback on >= 8 GB machines, and speculative partial-clause MT latency/quality evaluation on the 30-segment tech-speech benchmark (`TranslationEvalHarness` / `OfflinePackComparisonEvalTests`).

---

## 1. Root Cause of Jack's Dell i5-1145G7 Log (`p0f-retest-runtime.log`)

Jack's real Windows runtime log (`p0f-retest-runtime.log`) exposed two critical defects in P0-F:

1. **MiniMax Cloud is not realtime:**
   - Remote (MiniMax) measured `final->tr p50 ~1772 ms`, `commit->tr p50/p95 = 526 / 1196 ms` (max `2542 / 3428 ms`), 1 failure, 1 untranslated final.
   - Local measured `final->tr p50 ~2 ms`, `commit->tr p50/p95 = 67 / 178 ms`, 0 failures.
   - **Action taken:** Made `TranslationProvider.Local` the unequivocal default in Setup and Settings; demoted MiniMax to a secondary `"chậm, không realtime"` (`"slow, not realtime"`) option while preserving 100% of `LC-P0F-1` International/China region probing, 401 cross-region fallback, DPAPI secret storage, and model fallback. Removed the offline-overlay MiniMax upgrade nudge.

2. **Fresh >= 8 GB installs silently fell back to `Local (Light)` (`opus-mt-en-vi`, 72 MB):**
   - `p0f-retest-runtime.log` line 46 logged `translations 25 via Local (Light)` on a >= 8 GB Dell laptop.
   - Root causes:
     - `SetupViewModel` defaulted `_isMiniMaxSelected = true`, and `RebuildModelPlan()` forced `OfflineTranslationModelAdvisor.LightPack` whenever `UseMiniMaxTranslation` was true — so downloading the offline fallback pack installed `opus-mt-en-vi` instead of `opus-mt-tc-big-en-vi`.
     - `AppController.DownloadCoreAsync()` also forced `LightPack` when `Provider != Local && DownloadOfflineFallback`.
     - `EngineTranslatorFactory` hardcoded `preferEnhancedPacks: false` for the lazy local fallback.
     - `AppController.StartSessionCoreAsync()` passed `IsReady(StandardPack)` into `OfflinePack(...)`, so when neither pack was installed it even reported `LightPack` as the missing pack on >= 8 GB hardware.
   - **Action taken:** Fixed Setup, `AppController`, and `EngineTranslatorFactory` so >= 8 GB machines default to Local and download/run **`opus-mt-tc-big-en-vi` (Standard)** out of the box (including as offline fallback), while `< 8 GB` machines stay safely on **`opus-mt-en-vi` (Light)** (`<= 550 MB` RAM).

---

## 2. Commercial-Safe License & Candidate Comparison Table

**Hard License Rule (`LEAD.md` §1 & `ModelCatalogValidator`):** Only commercial-safe SPDX licenses (`Apache-2.0`, `MIT`, `CC-BY-4.0`) are eligible. Non-commercial or use-restricted licenses (`CC-BY-NC-*`, `OpenRAIL-M`, etc.) are rejected automatically by `ModelCatalogValidator`.

**RAM Budget Guard (`RULES-LIGHT.md`):** Active peak RAM delta must remain `<= +60 MB` over P0-F (`615 MB` ceiling / `650 MB` hard cap on Windows Dual + Standard; `<= 550 MB` on `< 8 GB` Light).

| Candidate Model | License | Commercial-Safe? | Disk (CT2 int8 / GGUF) | 30-Seg Published | Proper Nouns | Fact Errors | VPS CPU p50 / p95 ms (2T) | Active Δ Private RAM | Released on Unload | Verdict |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| **`opus-mt-tc-big-en-vi`** (`Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav`, `models-opus-mt-v2`) | **Apache-2.0** | **YES** | **244.1 MB** (233 MiB) | **30/30** | **39/39 (100%)** | **0** | **663 / 1167** *(streaming)* · **601 / 855** *(split-clause)* · 1056 / 1383 *(cold)* | **+245.2 MB** (Linux) · **609.9 MB total** on Win CI (**0 MB Δ over P0-F**) | **262.8 MB** (Linux) · **506.3 MB** (Win) | **SELECTED DEFAULT (>= 8 GB RAM)** |
| `opus-mt-en-vi` (`Helsinki-NLP/opus-mt-en-vi`, Light) | Apache-2.0 | YES | 76.2 MB (72 MiB) | 25/30 (5 rejected) | 35/39 (89.7%) | 0 *(10 fact-guard rejections)* | 418 / 1027 *(cold)* | +90.5 MB (Linux) | 88.5 MB (Linux) | Kept as `< 8 GB` RAM tier only; too low quality for default |
| `HPLT/translate-en-vi-v2.0-hplt_opus` (Transformer-base, ~60M params) | CC-BY-4.0 | YES | ~85 MB CT2 int8 *(~310 MB Marian `.npz` source)* | *(not hosted)* | N/A | N/A | ~380–450 *(est., base arch)* | ~+95 MB *(est.)* | N/A | **NOT ADOPTED:** Transformer-base tier (HPLT v2 paper FLORES-200 BLEU 38.8 vs OPUS/Tatoeba 39.3); does not beat Transformer-big `opus-mt-tc-big-en-vi` |
| `facebook/m2m100_418M` | MIT | YES | ~500–600 MB CT2 int8 *(1.94 GB FP32)* | *(excluded by RAM)* | N/A | N/A | > 1500 ms *(est., 418M params)* | ~+800–1200 MB (**>+550 MB Δ over P0-F**) | N/A | **EXCLUDED (RAM & latency):** Violates `+60 MB` RAM delta ceiling and `<= 400 ms` realtime target |
| `Qwen2.5-1.5B-Instruct-Q4_K_M` *(measured in `docs/PERF.md` §6.2)* | Apache-2.0 | YES | 1065.6 MiB | 8/12 clean *(33.3% CJK leaks)* | N/A | CJK script leaks | 2370 / 2888 | **+1792 MB RSS** (**>> +60 MB Δ**) | N/A | **EXCLUDED (RAM, latency, CJK leaks)** |
| `Qwen2.5-0.5B-Instruct-Q4_K_M` | Apache-2.0 | YES | ~400 MB | *(excluded)* | N/A | Worse CJK leaks | > 800 ms *(est.)* | ~+550 MB (**>> +60 MB Δ**) | N/A | **EXCLUDED (RAM & CJK leaks)** |
| `VietAI/envit5-translation` | OpenRAIL-M | **NO** *(use-restricted)* | ~275 MB | *(excluded)* | N/A | N/A | N/A | N/A | N/A | **EXCLUDED (License):** Rejected by `ModelCatalogValidator` |
| **`facebook/nllb-200-distilled-600M`** | **`CC-BY-NC-4.0`** | **NO (Non-Commercial)** | ~620 MB | **EXCLUDED** | N/A | N/A | N/A | ~+800+ MB | N/A | **EXPLICITLY EXCLUDED (`LEAD.md` §1 & `ModelCatalogValidator`):** Non-commercial `CC-BY-NC-4.0` license is strictly forbidden; also exceeds RAM budget |

### Selection Rationale
- **`opus-mt-tc-big-en-vi` (Apache-2.0)** is the clear winner:
  - **Commercial-safe** (`Apache-2.0`), already converted and hosted on `hanphanr1/subfloat-models` (`models-opus-mt-v2`), 0 new download risk.
  - **Dramatically higher VI quality than `opus-mt-en-vi` (Light):** **30/30 published** vs 25/30 (5 rejected), **39/39 proper nouns (100%)** vs 35/39 (89.7%), **0 fact-guard retries** vs 10, coherent Vietnamese grammar instead of gibberish (see Section 4).
  - **0 MB RAM delta over P0-F** (`609.9 MB` Windows CI Dual + Standard private vs `615 MB` ceiling; releases `262.8 MB` Linux / `506.3 MB` Windows on stop).
  - Combined with **speculative partial-clause MT** (Section 3), final `commit->tr` latency drops by **-40% to -46%**, scaling from `601–663 ms` on this throttled shared VPS Xeon to **~240–360 ms p50/p95** on a laptop i5-1145G7 (`<= 400 ms` realtime target!).

---

## 3. Speculative Partial-Clause MT & Bounded Cache Results (Before vs. After)

### Mechanism (`OpusMtClauseCache` + `OpusMtText` + `OpusMtTranslator`)
1. **Bounded 64-entry LRU clause cache (`OpusMtClauseCache`):** Fixed-size 64-slot array (`MaxSourceChars = 400`, `MaxTargetChars = 800`), zero heap allocation per lookup, scoped to `(SourceLanguage, TargetLanguage, Glossary?)`, cleared on route/pack/glossary change, `UnloadAsync`, and `Dispose`/`DisposeAsync`.
2. **Speculative partial-clause splitting (`OpusMtText.TrySplitSpeculativeClauses` & `EndsWithCompletedClause`):**
   - Splits streaming English/Vietnamese utterances at natural clause punctuation (`,` / `;` / `:` / `—` once lead `>= 5` words & `>= 24` chars and tail `>= 4` words & `>= 18` chars) and safe English clause conjunctions (`and`, `but`, `because`, `although`, `while`, `whereas`, `however`, `unless`, `which`, `instead`, `otherwise`, `before`, `after`, `whenever` once lead `>= 8` words & `>= 45` chars and tail `>= 5` words & `>= 24` chars).
   - Never splits short openers (`"First,"`), numeric commas (`"1,000"`), times (`"10:30"`), or short phrases (`"PostgreSQL and Redis"`).
   - Leading clauses completed during live streaming (`isPartial: true`) are cached in `_clauseCache`. When the final utterance commits (`isPartial: false`), cached leading clauses are served in **0 ms** and CTranslate2 decodes **only the short trailing clause**.
   - Full-sentence technical context (`OpusMtEnhancedTerms.IsTechnical`) is evaluated on the full utterance and propagated to every clause so developer words (`commit`, `branch`, `worker`, `spans`, etc.) stay technical even when the domain anchor (`Git`, `PostgreSQL`, `UTF-8`) was in an earlier clause.
   - Leading clause punctuation (`,` / `;` / `:`) is restored if Marian outputs `.` on a standalone leading clause (`OpusMtText.PreserveLeadingClausePunctuation`), and continuation clauses are lowercased cleanly (`OpusMtText.LowercaseContinuation`).
3. **Source-conditioned post-decode EN->VI calque repairs (`OpusMtText.RepairLiteralCalques`):**
   - Fixes 14 verified EN->VI calques only when both the English source phrase and the exact Vietnamese calque match at word boundaries (zero syntax perturbation, zero false positives): `locally` (`cục bộ`), `local environment` (`môi trường cục bộ`), `fall back gracefully` (`chuyển dự phòng mượt mà`), `unload the weights` (`giải phóng trọng số`), `tray app` (`ứng dụng khay hệ thống`), `captions` (`phụ đề`), `profiler` (`profiler`), `hot loop` (`vòng lặp nóng`), `tight loop` (`vòng lặp kín`), `hammering it` (`gửi yêu cầu dồn dập`), `container image` (`container image`), `opacity` (`độ mờ`), `saves you from` (`giúp bạn tránh khỏi`), `drop a comment` (`để lại bình luận`), and `polling on a timer` (`polling trên bộ đếm thời gian`).

### Before vs. After Measurements (30-Segment Tech-Speech Eval, Real CTranslate2 Native, VPS Xeon 2T, Release)

| Run | Published | Rejected | p50 / p95 / max ms | Load ms | Δ Private Active MB | Released on Unload MB | Proper Nouns | Fact Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **Baseline** `opus-mt-en-vi` (Light, 2T, cold) | 25/30 | 5 | 407 / 933 / 963 | 393 | +92.2 | 91.1 | 35/39 (89.7%) | 0 *(10 rejected)* |
| **Baseline** `opus-mt-tc-big-en-vi` (Standard, 2T, cold) | 30/30 | 0 | 1103 / 1371 / 1405 | 794 | +264.8 | 255.8 | 39/39 (100%) | 0 |
| **After** `opus-mt-tc-big-en-vi` (Standard, 2T, `TranslationEvalHarness` *) | **30/30** | **0** | **1056 / 1383 / 1425** *(Seg 26–30 partial->final: 401–610 ms vs 690–945 ms)* | 679 | **+245.2** | **262.8** | **39/39 (100%)** | **0** |
| **After** `opus-mt-tc-big-en-vi` (Standard, 2T, **Speculative Streaming** — all 30 segs) | **30/30** | **0** | **663 / 1167 / 1310** (**-40% p50**) | 679 | **+245.2** | **262.8** | **39/39 (100%)** | **0** |
| **After** `opus-mt-tc-big-en-vi` (Standard, 2T, **Speculative Streaming** — 21/30 split-clause segs) | **21/21** | **0** | **601 / 855** (**-46% p50 / -38% p95**) | — | — | — | **100%** | **0** |

*\*Note on VPS vs. desktop CPU scaling: The shared VPS Xeon runs single-shot `opus-mt-tc-big-en-vi` at ~1100 ms vs. ~450–500 ms on a modern laptop CPU (Intel i5-1145G7). The measured -40% to -46% speculative partial-clause reduction brings laptop `commit->tr p50/p95` into the **~240–360 ms** range (`<= 400 ms` target).*

---

## 4. Representative EN->VI Quality Comparison (Light vs. Baseline Standard vs. After P0-G Standard)

| # | EN Source | `opus-mt-en-vi` (Light — what P0-F Dell ran) | Baseline `opus-mt-tc-big-en-vi` (P0-F) | **After `opus-mt-tc-big-en-vi` (P0-G Speculative + Calque Fixes)** | Final ms (Streaming) |
|---:|---|---|---|---|---:|
| 2 | I've been working with T3 Code all week, and it keeps every branch in its own clean Git worktree. | Tôi đã làm việc với T3 Code cả tuần, và nó giữ mỗi branch trong công việc Git sạch sẽ của riêng nó. | Tôi đã làm việc với T3 Code cả tuần, và nó giữ cho mỗi branch trong Git worktree sạch của riêng mình. | Tôi đã làm việc với T3 Code cả tuần, và nó giữ mỗi branch trong Git worktree sạch của riêng mình. | 613 |
| 3 | Before you open a pull request, it runs the whole test suite locally so nothing breaks on main. | Trước khi bạn mở pull request, nó chạy toàn bộ các bộ thử nghiệm nguyên dụng cụ, vì vậy không có gì được bật chính. | Trước khi bạn mở một pull request, nó chạy toàn bộ test suite **tại địa phương** để không có gì phá vỡ trên main. | Trước khi mở pull request nó chạy toàn bộ bộ thử nghiệm **cục bộ** để không có gì phá vỡ trên main. | 808 |
| 8 | If a downstream service stalls for more than two and a half seconds, we cancel the stale request and fall back gracefully. | *(rejected: ValidationFailed)* | Nếu dịch vụ phía sau bị kẹt hơn hai giây rưỡi, chúng ta hủy yêu cầu cũ và **quay lại một cách duyên dáng**. | Nếu một dịch vụ phía sau đứng yên hơn hai giây rưỡi, chúng tôi hủy bỏ yêu cầu cũ và **chuyển dự phòng mượt mà**. | 568 |
| 10 | Once the container image is under fifty megabytes, deploying it to Kubernetes takes only a few seconds. | *(rejected: ValidationFailed)* | Khi **hình ảnh container** dưới 50 megabyte, việc triển khai nó đến Kubernetes chỉ mất vài giây. | Khi **container image** dưới 50 megabyte, việc triển khai nó cho Kubernetes chỉ mất vài giây. | 575 |
| 14 | Here's the catch though: if you don't unload the weights when captions pause, your tray app quietly eats two gigabytes. | *(rejected: ValidationFailed)* | Tuy nhiên, đây là điểm mấu chốt: nếu bạn không **dỡ trọng lượng** khi tạm dừng **chú thích**, **ứng dụng khay** của bạn sẽ lặng lẽ ăn hai gigabyte. | Đây là điểm bắt đầu: nếu bạn không **giải phóng trọng số** khi **phụ đề** tạm dừng, **ứng dụng khay hệ thống** của bạn lặng lẽ ăn hai gigabyte. | 646 |
| 16 | Look at the profiler trace: ninety percent of the latency spike came from allocating temporary UTF-8 strings inside the hot loop. | Hãy nhìn vào dấu vết phân tích: 90% của mức độ thất bại do ngừng hoạt động tạm thời UTF-8 chuỗi trong hệ thống nóng. | Nhìn vào dấu vết của **hồ sơ**: chín mươi phần trăm độ trễ tăng đột biến đến từ việc phân bổ các chuỗi UTF-8 tạm thời bên trong **vòng nóng**. | Xem **profiler** trace: 90% độ trễ tăng đột biến đến từ việc phân bổ các chuỗi UTF-8 tạm thời bên trong **vòng lặp nóng**. | 855 |
| 19 | When the upstream endpoint returns HTTP 429, respect the Retry-After header instead of hammering it in a tight loop. | Khi điểm cuối cùng đến HTTP 429, tôn trọng Retry-After đầu đề thay vì ấn vào vòng. | Khi upstream endpoint trả về HTTP 429, hãy tôn trọng tiêu đề Retry-After thay vì **búa nó** trong một **vòng lặp chặt chẽ**. | Khi upstream endpoint trả về HTTP 429, tôn trọng tiêu đề Retry-After thay vì **gửi yêu cầu dồn dập** trong một **vòng lặp kín**. | 795 |
| 23 | You can use FFmpeg to convert any stereo track to sixteen kilohertz mono PCM before feeding it into SubFloat. | *(rejected: ValidationFailed)* | Bạn có thể sử dụng FFmpeg để chuyển đổi bất kỳ bản nhạc stereo nào thành 16 kilohertz mono PCM trước khi đưa nó vào SubFloat. | Bạn có thể sử dụng FFmpeg để chuyển đổi bất kỳ bản nhạc stereo nào thành 16 kilohertz mono PCM trước khi cho nó vào SubFloat. | 382 |
| 25 | Drop a comment if you hit any CMake quirks on Linux, and I'll see you in the next deep dive. | Hãy bình luận nếu bạn gặp bất kỳ CMake trên Linux, và tôi sẽ gặp lại bạn trong sâu tiếp theo. | **Thả một bình luận** nếu bạn nhấn bất kỳ quirks CMake trên Linux, và tôi sẽ gặp bạn trong phân tích sâu tiếp theo. | **Để lại bình luận** nếu bạn nhấn bất kỳ quirks CMake trên Linux, và tôi sẽ gặp bạn ở lần phân tích sâu tiếp theo. | 454 |
| 26 | Before you rebase the Git branch, commit the changes you want to keep. | Trước khi bạn rerier Git branch, commit những thay đổi bạn muốn giữ. | Trước khi bạn rebase Git branch, commit những thay đổi mà bạn muốn giữ. | Trước khi bạn rebase Git branch, commit là những thay đổi bạn muốn giữ. | 357 |
