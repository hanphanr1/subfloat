# Contributing to SubFloat

Thanks for helping improve SubFloat. This guide covers building, testing, synthetic fixtures, repository checks, and
public-wording standards every change must follow. By participating, you agree to abide by the
[Code of Conduct](CODE_OF_CONDUCT.md). Please report security issues privately via [SECURITY.md](SECURITY.md) rather
than in public issues.

## Build, test, lint, and benchmark

Install the .NET 10 SDK (exact version pinned in [`global.json`](global.json)).

### Windows

`build.ps1` builds and tests the full solution ([`SubFloat.slnx`](SubFloat.slnx)), including the WPF desktop app:

```powershell
./build.ps1 -Task Build     # compile all projects
./build.ps1 -Task Test      # run unit and app test suites
./build.ps1 -Task Bench     # run SubFloat.Bench (extra args forwarded; use --help, not -h)
./build.ps1 -Task Publish   # self-contained win-x64 publish folder (PowerShell 7)
./build.ps1 -Task Pack      # Setup.exe, Portable.zip, and SHA256SUMS.txt (PowerShell 7)
```

`Publish` and `Pack` require the `win-x64` `subfloat_ct2.dll` native translator library. Build it from source with
[`native/subfloat-ct2/build.sh`](native/subfloat-ct2/build.sh) (CMake + C++ toolchain) or pass `-Ct2Native <path>` to a
CI-built binary.

### Linux

The [`Makefile`](Makefile) targets the cross-platform projects in [`SubFloat.Linux.slnf`](SubFloat.Linux.slnf) (core,
engines, tests, and benchmark CLI):

```bash
make setup      # restore local dotnet tools and NuGet packages
make build      # compile cross-platform projects
make build-win  # compile-check Windows projects via EnableWindowsTargeting
make test       # fast test suite (excludes device, GPU, and large-model categories)
make test-all   # all tests runnable on Linux
make lint       # dotnet format verification + repository & notices checks
make bench      # run SubFloat.Bench (pass extra flags via BENCH_ARGS="...")
```

Benchmark methodology and recorded results live in [docs/PERF.md](docs/PERF.md).

## Synthetic test fixtures policy

- **Synthetic or openly licensed audio only:** never commit copyrighted recordings, real-world third-party media,
  personal voice recordings, or private transcripts.
- **Provenance and attribution:** every committed speech fixture under `tests/fixtures/speech/` must use original test
  sentences synthesized with pinned voices and document its voice model, revision hash, license, and required
  attribution in [`tests/fixtures/speech/PROVENANCE.md`](tests/fixtures/speech/PROVENANCE.md) and
  [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Procedural UI captures:** screenshots and animations must use procedural backdrops with no third-party brands,
  logos, or copyrighted media.

## Repository checks and public-wording rules

Run `make lint` before opening a pull request (CI enforces the same checks):

- **Formatting:** code style follows [`.editorconfig`](.editorconfig). Run `dotnet format SubFloat.slnx` to format and
  `dotnet format SubFloat.slnx --verify-no-changes` to verify.
- **Repository check (`tools/check-repo.sh`):** rejects tracked files exceeding 1 MB, model weight extensions (`.bin`,
  `.ggml`, `.gguf`, `.onnx`, `.safetensors`, `.pt`, `.pth`, `.ckpt`, `.tflite`, `.weights`), `.env*` files, absolute
  home/user paths, and credential-like strings. It also invokes `tools/check-notices.sh`.
- **Third-party notices check (`tools/check-notices.sh`):** verifies that [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
  covers every resolved NuGet package, every model entry in [`src/SubFloat.Core/Catalog/catalog.json`](src/SubFloat.Core/Catalog/catalog.json),
  bundled fonts, and synthetic test voice dataset attributions.
- **Permissive licensing:** SubFloat is MIT-licensed. New dependencies and catalog models must use permissive
  MIT/Apache-2.0/BSD/OFL/CC-BY-class licenses — never non-commercial or territory-restricted licenses. Never commit
  model weights; models are downloaded at runtime with pinned URLs and SHA-256 hashes.
- **Public documentation and claims:** keep documentation, commit messages, and pull requests accurate and grounded in
  verified measurements (`SubFloat.Bench`, CI runs, or completed manual test passes). Avoid unverified performance
  claims, machine-specific paths, or unrelated third-party branding; refer to external compatible endpoints neutrally
  as `"OpenAI-compatible"` and keep upstream attributions accurate in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Pull requests

- Keep each pull request focused on a single change, with automated tests covering any new behavior or bug fix.
- Write clear [Conventional Commits](https://www.conventionalcommits.org/) messages (for example
  `fix(overlay): keep captions inside work area` or `docs(readme): update measured latency table`).
- Complete the pull request template and include the exact verification commands you ran.

Pre-PR checklist:

- [ ] `dotnet format SubFloat.slnx --verify-no-changes` passes
- [ ] `tools/check-repo.sh` and `tools/check-notices.sh` pass
- [ ] Tests pass (`./build.ps1 -Task Test` or `make test`)
- [ ] No model weights, secrets, absolute home paths, or files over 1 MB are committed
- [ ] [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) is updated if packages, models, fonts, or fixtures changed
