# Contributing to SubFloat

Thanks for helping improve SubFloat. This guide covers building, testing and the rules every change must follow.
By participating you agree to follow the [Code of Conduct](CODE_OF_CONDUCT.md). Report security issues privately as
described in [SECURITY.md](SECURITY.md), not in public issues.

## Build and test

Install the .NET 10 SDK (the exact version is pinned in [`global.json`](global.json)).

### Windows

`build.ps1` builds the full solution ([`SubFloat.slnx`](SubFloat.slnx)), including the WPF app:

```powershell
./build.ps1 -Task Build     # build everything
./build.ps1 -Task Test      # run the test suite
./build.ps1 -Task Bench     # run SubFloat.Bench (extra arguments are forwarded; use --help, not -h)
./build.ps1 -Task Publish   # self-contained win-x64 folder (PowerShell 7)
./build.ps1 -Task Pack      # Setup.exe, Portable.zip and SHA256SUMS.txt (PowerShell 7)
```

`Publish` and `Pack` need the win-x64 `subfloat_ct2.dll` local translator library: build it with
`native/subfloat-ct2/build.sh` (CMake and a C++ toolchain) or pass `-Ct2Native <path>` to a CI-built binary.

### Linux

The [`Makefile`](Makefile) targets the cross-platform projects in [`SubFloat.Linux.slnf`](SubFloat.Linux.slnf)
(core, engines, their tests and the benchmark):

```bash
make setup      # restore local tools and packages
make build
make test       # fast test suite (excludes device, GPU and large-model categories)
make test-all   # everything that can run on Linux
make lint       # formatting + repository checks
make bench      # SubFloat.Bench; pass options with BENCH_ARGS="..."
```

Benchmark usage and recorded results are documented in [docs/PERF.md](docs/PERF.md).

## Code style and checks

- Formatting follows [`.editorconfig`](.editorconfig). Run `dotnet format SubFloat.slnx` to fix and
  `dotnet format SubFloat.slnx --verify-no-changes` to check (`make lint` runs it).
- `tools/check-repo.sh` rejects tracked files over 1 MB, model weight files, `.env` files, absolute home paths and
  credential-like strings. It also runs `tools/check-notices.sh`.
- `tools/check-notices.sh` verifies that [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) lists every resolved NuGet
  package, every catalog model, the bundled font and the test dataset attributions.

Run `make lint` (or both scripts directly) before opening a pull request; CI runs the same checks.

## Repository rules

- Never commit model weights (`.bin`, `.gguf`, `.onnx`, `.safetensors` and similar). Models are downloaded at runtime
  from the pinned entries in `src/SubFloat.Core/Catalog/catalog.json`.
- Never commit secrets, API keys, tokens, `.env` files or local machine paths.
- Keep every tracked file at or below 1 MB.
- Update `THIRD_PARTY_NOTICES.md` whenever you add, remove or upgrade a NuGet package or change a catalog entry.
- Use only synthetic or openly licensed audio for test fixtures, and record its provenance and license
  (see `tests/fixtures/speech/PROVENANCE.md`). Never commit private recordings or transcripts.

## Pull requests

- Keep each pull request focused on one change, with tests added or updated for any behavior change.
- Use [Conventional Commits](https://www.conventionalcommits.org/) for commit messages, for example
  `fix(overlay): keep captions inside the work area` or `docs(readme): clarify portable mode`.
- Fill in the pull request template, including the verification commands you ran.

Checklist:

- [ ] `dotnet format SubFloat.slnx --verify-no-changes` passes
- [ ] `tools/check-repo.sh` and `tools/check-notices.sh` pass
- [ ] Tests pass (`./build.ps1 -Task Test` or `make test`)
- [ ] No model weights, secrets or files over 1 MB are committed
- [ ] `THIRD_PARTY_NOTICES.md` is updated if dependencies or catalog entries changed
