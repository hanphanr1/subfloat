REPO_DIR := $(abspath $(dir $(lastword $(MAKEFILE_LIST))))
SOLUTION := SubFloat.slnx
LINUX_SOLUTION := SubFloat.Linux.slnf
CORE_TESTS := tests/SubFloat.Core.Tests
FAST_FILTER := Category!=LocalLlm&Category!=ModelBase&Category!=AudioDevice&Category!=OverlayRealtimeGate&Category!=ReplayGate&Category!=Gpu
LINUX_FILTER := Category!=AudioDevice&Category!=Gpu&Category!=ReplayGate
HYGIENE ?= scripts/hygiene.sh
BENCH_ARGS ?=
PWSH ?= pwsh
# Optional path to a prebuilt win-x64 subfloat_ct2.dll for publish/pack (default: native/subfloat-ct2 output).
CT2_NATIVE ?=

.PHONY: setup build build-win clean test test-fast test-all lint format hygiene bench publish pack
.DEFAULT_GOAL := build

setup:
	dotnet tool restore
	dotnet restore $(LINUX_SOLUTION)

build:
	dotnet build $(LINUX_SOLUTION)

build-win:
	dotnet build $(SOLUTION) -p:IncludeWindowsRuntimes=true

clean:
	cd "$(REPO_DIR)" && find -P src tests tools -type d \( -name bin -o -name obj \) -prune -exec rm -rf -- {} +

test:
	dotnet test $(LINUX_SOLUTION) --filter '$(FAST_FILTER)' --logger trx

test-fast:
	dotnet test $(CORE_TESTS)

test-all:
	dotnet test $(LINUX_SOLUTION) --filter '$(LINUX_FILTER)'

lint:
	dotnet format $(SOLUTION) --verify-no-changes
	./tools/check-repo.sh --self-test
	./tools/check-repo.sh

format:
	dotnet format $(SOLUTION)

hygiene:
	@script="$(HYGIENE)"; \
	if [ ! -f "$$script" ] && [ "$$script" = "scripts/hygiene.sh" ]; then \
		common_dir="$$(git rev-parse --git-common-dir 2>/dev/null || true)"; \
		if [ -n "$$common_dir" ] && [ -f "$$common_dir/../scripts/hygiene.sh" ]; then \
			script="$$common_dir/../scripts/hygiene.sh"; \
		fi; \
	fi; \
	if [ -f "$$script" ]; then \
		bash "$$script"; \
	else \
		printf '%s\n' "hygiene: FAILED - $$script not found (pass HYGIENE=<path>)" >&2; \
		exit 1; \
	fi

bench:
	dotnet run --project tools/SubFloat.Bench -c Release -- $(BENCH_ARGS)

# Release packaging (SPEC 4.8): output in artifacts/. Needs PowerShell 7 (pwsh); the smoke test runs on Windows only.
publish:
	$(PWSH) -NoLogo -NoProfile -File ./build.ps1 -Task Publish $(if $(CT2_NATIVE),-Ct2Native "$(CT2_NATIVE)")

pack:
	$(PWSH) -NoLogo -NoProfile -File ./build.ps1 -Task Pack $(if $(CT2_NATIVE),-Ct2Native "$(CT2_NATIVE)")
