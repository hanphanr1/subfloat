#!/usr/bin/env bash
set -euo pipefail

# Verifies that THIRD_PARTY_NOTICES.md documents every resolved NuGet package
# (direct and transitive across SubFloat.slnx, including Windows-conditioned
# runtimes via an isolated temporary restore), every catalog model, the bundled
# caption font, the synthetic speech dataset attributions, and real licence texts.

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel 2>/dev/null || (cd -- "$SCRIPT_DIR/.." && pwd -P))"
SOLUTION_FILE="$REPO_ROOT/SubFloat.slnx"
CATALOG_FILE="$REPO_ROOT/src/SubFloat.Core/Catalog/catalog.json"
PACKAGES_PROPS_FILE="$REPO_ROOT/Directory.Packages.props"
NOTICES_FILE="$REPO_ROOT/THIRD_PARTY_NOTICES.md"
SELF_TEST=0

usage() {
    echo 'Usage: check-notices.sh [--notices <path>] [--self-test]' >&2
}

while (( $# > 0 )); do
    case "$1" in
        --self-test)
            SELF_TEST=1
            shift
            ;;
        --notices)
            if (( $# < 2 )); then
                usage
                exit 2
            fi
            NOTICES_FILE=$2
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            usage
            exit 2
            ;;
    esac
done

get_global_packages_dir() {
    if ! command -v dotnet >/dev/null 2>&1; then
        return 0
    fi
    dotnet nuget locals global-packages --list 2>/dev/null | awk '{print $2}' || true
}

ensure_assets_present() {
    local missing=0 rel_path proj_dir
    while IFS= read -r rel_path; do
        [[ -z "$rel_path" ]] && continue
        proj_dir="$REPO_ROOT/$(dirname -- "$rel_path")"
        if [[ ! -f "$proj_dir/obj/project.assets.json" ]]; then
            missing=1
            break
        fi
    done < <(sed -n 's/.*<Project[[:space:]]\+Path="\([^"]*\)".*/\1/p' "$SOLUTION_FILE")

    if (( missing == 0 )); then
        return 0
    fi

    if ! command -v dotnet >/dev/null 2>&1; then
        echo 'check-notices: dotnet CLI not found and obj/project.assets.json files are missing.' >&2
        return 1
    fi

    local global_packages=""
    global_packages="$(get_global_packages_dir)"

    if [[ -n "$global_packages" && -d "$global_packages" ]]; then
        if MSBUILDDISABLENODEREUSE=1 dotnet restore "$SOLUTION_FILE" --source "$global_packages" -m:1 /p:BuildInParallel=false >/dev/null 2>&1; then
            return 0
        fi
    fi

    MSBUILDDISABLENODEREUSE=1 dotnet restore "$SOLUTION_FILE" -m:1 /p:BuildInParallel=false >/dev/null
}

extract_packages_from_assets_file() {
    local assets_path="$1"
    local tmp_out="$2"
    [[ -f "$assets_path" ]] || return 0

    if command -v python3 >/dev/null 2>&1; then
        python3 - "$assets_path" <<'PY' >> "$tmp_out"
import json
import sys

with open(sys.argv[1], encoding="utf-8") as afh:
    data = json.load(afh)
for key, meta in data.get("libraries", {}).items():
    if isinstance(meta, dict) and meta.get("type") == "package" and "/" in key:
        print(key.split("/", 1)[0])
PY
    else
        awk '
            /"libraries"[[:space:]]*:[[:space:]]*\{/ { in_libs = 1; next }
            in_libs && /^  \}/ { in_libs = 0; next }
            in_libs && /^    "[^"]+\/[^"]+"[[:space:]]*:[[:space:]]*\{/ {
                line = $0
                sub(/^    "/, "", line)
                sub(/\/.*/, "", line)
                candidate = line
            }
            in_libs && /"type"[[:space:]]*:[[:space:]]*"package"/ && candidate != "" {
                print candidate
                candidate = ""
            }
        ' "$assets_path" >> "$tmp_out"
    fi
}

collect_windows_conditioned_packages() {
    local work_dir="$1"
    local tmp_out="$2"

    if ! command -v dotnet >/dev/null 2>&1; then
        return 0
    fi

    local global_packages=""
    global_packages="$(get_global_packages_dir)"

    local idx=0 rel_path csproj_path win_obj
    while IFS= read -r rel_path; do
        [[ -z "$rel_path" ]] && continue
        csproj_path="$REPO_ROOT/$rel_path"
        [[ -f "$csproj_path" ]] || continue
        if ! grep -Fq 'IncludeWindowsRuntimes' "$csproj_path"; then
            continue
        fi

        idx=$((idx + 1))
        win_obj="$work_dir/win-obj-$idx"
        mkdir -p "$win_obj"

        local restored=0
        if [[ -n "$global_packages" && -d "$global_packages" ]]; then
            if MSBUILDDISABLENODEREUSE=1 dotnet restore "$csproj_path" \
                --no-dependencies \
                --source "$global_packages" \
                -p:IncludeWindowsRuntimes=true \
                -p:RestoreOutputPath="$win_obj/" \
                -m:1 /p:BuildInParallel=false >/dev/null 2>&1; then
                restored=1
            fi
        fi

        if (( restored == 0 )); then
            MSBUILDDISABLENODEREUSE=1 dotnet restore "$csproj_path" \
                --no-dependencies \
                -p:IncludeWindowsRuntimes=true \
                -p:RestoreOutputPath="$win_obj/" \
                -m:1 /p:BuildInParallel=false >/dev/null
        fi

        extract_packages_from_assets_file "$win_obj/project.assets.json" "$tmp_out"
    done < <(sed -n 's/.*<Project[[:space:]]\+Path="\([^"]*\)".*/\1/p' "$SOLUTION_FILE")
}

collect_resolved_packages() {
    local work_dir="$1"
    local tmp_out="$2"
    : > "$tmp_out"

    # 1. Resolved packages via `dotnet list package --include-transitive --no-restore`
    #    (tolerates non-zero exit if a project's assets were restored with extra conditional props
    #    such as -p:IncludeWindowsRuntimes=true; project.assets.json below covers all projects).
    if command -v dotnet >/dev/null 2>&1; then
        dotnet list "$SOLUTION_FILE" package --include-transitive --no-restore 2>/dev/null \
            | awk '/^[[:space:]]*>[[:space:]]+/ { print $2 }' >> "$tmp_out" || true
    fi

    # 2. Resolved packages from every solution project's obj/project.assets.json.
    local rel_path assets_path
    while IFS= read -r rel_path; do
        [[ -z "$rel_path" ]] && continue
        assets_path="$REPO_ROOT/$(dirname -- "$rel_path")/obj/project.assets.json"
        extract_packages_from_assets_file "$assets_path" "$tmp_out"
    done < <(sed -n 's/.*<Project[[:space:]]\+Path="\([^"]*\)".*/\1/p' "$SOLUTION_FILE")

    # 3. Isolated temporary restore for any Windows-conditioned projects (e.g. SubFloat.Engines
    #    with IncludeWindowsRuntimes=true) so Windows-only transitive packages such as
    #    LLamaSharp.Backend.Vulkan.Windows are always verified even in Linux restore states.
    collect_windows_conditioned_packages "$work_dir" "$tmp_out"

    # 4. Top-level centrally managed packages.
    if [[ -f "$PACKAGES_PROPS_FILE" ]]; then
        sed -n 's/.*<PackageVersion[[:space:]]\+Include="\([^"]*\)".*/\1/p' "$PACKAGES_PROPS_FILE" >> "$tmp_out"
    fi

    # Deduplicate case-insensitively while preserving canonical casing.
    awk '
        NF > 0 {
            k = tolower($0)
            if (!(k in seen)) {
                seen[k] = 1
                print $0
            }
        }
    ' "$tmp_out" | LC_ALL=C sort -f > "${tmp_out}.dedup"
    mv "${tmp_out}.dedup" "$tmp_out"
}

collect_catalog_models() {
    local tmp_out="$1"
    : > "$tmp_out"
    if [[ ! -f "$CATALOG_FILE" ]]; then
        return 0
    fi

    if command -v python3 >/dev/null 2>&1; then
        python3 - "$CATALOG_FILE" <<'PY' > "$tmp_out"
import json
import sys

with open(sys.argv[1], encoding="utf-8") as fh:
    data = json.load(fh)
for entry in data.get("entries", []):
    model_id = entry.get("id")
    if isinstance(model_id, str) and model_id.strip():
        print(model_id.strip())
PY
    else
        sed -n 's/^[[:space:]]*"id"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$CATALOG_FILE" > "$tmp_out"
    fi
}

parse_notices_tables() {
    local notices_path="$1"
    local valid_ids_out="$2"
    local nuget_ids_out="$3"
    local invalid_licences_out="$4"

    # Parse Markdown table rows and validate the licence column (column 3) against an explicit
    # SPDX / known-licence allowlist so placeholder or junk values (e.g. `?`) fail the gate.
    awk -F'|' \
        -v valid_out="$valid_ids_out" \
        -v nuget_out="$nuget_ids_out" \
        -v invalid_out="$invalid_licences_out" '
        function trim(s) {
            gsub(/^[[:space:]]+|[[:space:]]+$/, "", s)
            return s
        }
        function is_allowed_licence_atom(atom) {
            return atom == "MIT" \
                || atom == "Apache-2.0" \
                || atom == "BSD-2-Clause" \
                || atom == "BSD-3-Clause" \
                || atom == "SIL OFL 1.1" \
                || atom == "CC BY 4.0" \
                || atom == "CC-BY-4.0" \
                || atom == "Public Domain"
        }
        function is_valid_licence(lic,    n, i, parts, atom) {
            gsub(/^`|`$/, "", lic)
            lic = trim(lic)
            if (lic == "") return 0
            if (is_allowed_licence_atom(lic)) return 1
            gsub(/[[:space:]]+(OR|AND)[[:space:]]+/, "\034", lic)
            n = split(lic, parts, "\034")
            if (n < 2) return 0
            for (i = 1; i <= n; i++) {
                atom = trim(parts[i])
                if (!is_allowed_licence_atom(atom)) return 0
            }
            return 1
        }
        BEGIN {
            in_nuget_section = 0
            in_full_licences = 0
        }
        /^[[:space:]]*##[[:space:]]+/ {
            heading = tolower($0)
            if (heading ~ /full licen[cs]e/) {
                in_full_licences = 1
                in_nuget_section = 0
            } else {
                in_full_licences = 0
                in_nuget_section = (heading ~ /nuget packages/) ? 1 : 0
            }
            next
        }
        in_full_licences { next }
        /^[[:space:]]*\|/ {
            if (NF < 5) next
            col1 = trim($2)
            col3 = trim($4)
            if (col1 == "" || col1 ~ /^-+$/ || col1 ~ /^:?---/) next
            if (tolower(col1) ~ /^(package|pack|project|model|font|dataset|id)$/) next
            if (tolower(col3) ~ /^(licence|license)$/) next

            # Strip Markdown link syntax [label](url) -> label
            if (col1 ~ /^\[.*\]\(.*\)$/) {
                sub(/^\[/, "", col1)
                sub(/\]\(.*\)$/, "", col1)
            }
            gsub(/^`|`$/, "", col1)
            col1 = trim(col1)
            if (col1 == "") next

            if (!is_valid_licence(col3)) {
                printf "%s\t%s\n", col1, col3 >> invalid_out
                next
            }

            print tolower(col1) >> valid_out
            if (in_nuget_section) {
                print col1 >> nuget_out
            }
        }
    ' "$notices_path"

    touch "$valid_ids_out" "$nuget_ids_out" "$invalid_licences_out"
    LC_ALL=C sort -u -o "$valid_ids_out" "$valid_ids_out"
}

verify_notices_against_lists() {
    local notices_path="$1"
    local resolved_file="$2"
    local models_file="$3"
    local work_dir="$4"

    if [[ ! -f "$notices_path" ]]; then
        printf 'check-notices: notices file not found: %s\n' "$notices_path" >&2
        return 1
    fi

    local documented_file="$work_dir/documented-ids.txt"
    local nuget_documented_file="$work_dir/nuget-documented-ids.txt"
    local invalid_licences_file="$work_dir/invalid-licences.txt"
    : > "$documented_file"
    : > "$nuget_documented_file"
    : > "$invalid_licences_file"

    parse_notices_tables "$notices_path" "$documented_file" "$nuget_documented_file" "$invalid_licences_file"

    local pkg_count model_count
    pkg_count="$(wc -l < "$resolved_file" | tr -d '[:space:]')"
    model_count="$(wc -l < "$models_file" | tr -d '[:space:]')"

    if (( pkg_count == 0 )); then
        echo 'check-notices: failed to resolve any NuGet packages from SubFloat.slnx.' >&2
        return 1
    fi

    local status=0 missing_pkg=0 missing_model=0 invalid_lic=0 id lc_id bad_entry bad_lic

    while IFS=$'\t' read -r bad_entry bad_lic; do
        [[ -z "$bad_entry" ]] && continue
        printf 'check-notices: invalid or unlisted licence "%s" for entry: %s\n' "$bad_lic" "$bad_entry" >&2
        invalid_lic=$((invalid_lic + 1))
        status=1
    done < "$invalid_licences_file"

    while IFS= read -r id; do
        [[ -z "$id" ]] && continue
        lc_id="${id,,}"
        if ! grep -Fxq -- "$lc_id" "$documented_file"; then
            printf 'check-notices: missing NuGet package entry with valid licence: %s\n' "$id" >&2
            missing_pkg=$((missing_pkg + 1))
            status=1
        fi
    done < "$resolved_file"

    while IFS= read -r id; do
        [[ -z "$id" ]] && continue
        lc_id="${id,,}"
        if ! grep -Fxq -- "$lc_id" "$documented_file"; then
            printf 'check-notices: missing catalog model entry with valid licence: %s\n' "$id" >&2
            missing_model=$((missing_model + 1))
            status=1
        fi
    done < "$models_file"

    # Non-fatal warning for stale NuGet rows that are no longer in the resolved set.
    local resolved_lower="$work_dir/resolved-packages-lower.txt"
    awk '{ print tolower($0) }' "$resolved_file" > "$resolved_lower"
    while IFS= read -r id; do
        [[ -z "$id" ]] && continue
        lc_id="${id,,}"
        if ! grep -Fxq -- "$lc_id" "$resolved_lower"; then
            printf 'check-notices: warning: documented NuGet package not in resolved set: %s\n' "$id" >&2
        fi
    done < "$nuget_documented_file"

    # Required AC21 attributions and verbatim licence texts.
    local required_snippets=(
        'Be Vietnam Pro'
        'SIL OPEN FONT LICENSE Version 1.1'
        'VAIS-1000'
        'Hi-Fi TTS'
        'CC BY 4.0'
        'Permission is hereby granted, free of charge'
        'Version 2.0, January 2004'
        'BSD 2-Clause License'
        'BSD 3-Clause License'
    )
    local snippet
    for snippet in "${required_snippets[@]}"; do
        if ! grep -Fq -- "$snippet" "$notices_path"; then
            printf 'check-notices: missing required notice/licence text: %s\n' "$snippet" >&2
            status=1
        fi
    done

    if (( status == 0 )); then
        printf 'check-notices: OK (%d packages, %d catalog models verified)\n' "$pkg_count" "$model_count"
    else
        printf 'check-notices: FAILED (%d missing packages, %d missing catalog models, %d invalid licences)\n' \
            "$missing_pkg" "$missing_model" "$invalid_lic" >&2
    fi

    return "$status"
}

check_notices_file() {
    local notices_path="$1"
    local work_dir
    work_dir="$(mktemp -d "${TMPDIR:-/tmp}/check-notices.XXXXXXXX")"
    trap 'rm -rf -- "${work_dir:-}"' RETURN

    local resolved_file="$work_dir/resolved-packages.txt"
    local models_file="$work_dir/catalog-models.txt"

    ensure_assets_present
    collect_resolved_packages "$work_dir" "$resolved_file"
    collect_catalog_models "$models_file"

    verify_notices_against_lists "$notices_path" "$resolved_file" "$models_file" "$work_dir"
}

run_self_test() {
    local scratch
    scratch="$(mktemp -d "${TMPDIR:-/tmp}/check-notices-selftest.XXXXXXXX")"
    trap 'rm -rf -- "${scratch:-}"' RETURN

    local resolved_file="$scratch/resolved-packages.txt"
    local models_file="$scratch/catalog-models.txt"

    ensure_assets_present
    collect_resolved_packages "$scratch" "$resolved_file"
    collect_catalog_models "$models_file"

    # 1. Complete notices file must pass.
    if ! verify_notices_against_lists "$NOTICES_FILE" "$resolved_file" "$models_file" "$scratch" >/dev/null; then
        echo 'check-notices: self-test FAILED (complete notices file did not pass).' >&2
        return 1
    fi

    # 2. Removing a required NuGet package entry must fail.
    local missing_pkg_notices="$scratch/notices-missing-pkg.md"
    grep -v '`CommunityToolkit.Mvvm`' "$NOTICES_FILE" > "$missing_pkg_notices"
    local out="" rc=0
    out="$(verify_notices_against_lists "$missing_pkg_notices" "$resolved_file" "$models_file" "$scratch" 2>&1)" || rc=$?
    if (( rc == 0 )) || [[ "$out" != *'CommunityToolkit.Mvvm'* ]]; then
        printf 'check-notices: self-test FAILED (removing CommunityToolkit.Mvvm exited %d).\n%s\n' "$rc" "$out" >&2
        return 1
    fi

    # 3. Removing a Windows-only transitive package must fail even in a Linux restore state.
    local missing_win_pkg_notices="$scratch/notices-missing-win-pkg.md"
    grep -v '`LLamaSharp.Backend.Vulkan.Windows`' "$NOTICES_FILE" > "$missing_win_pkg_notices"
    out="" rc=0
    out="$(verify_notices_against_lists "$missing_win_pkg_notices" "$resolved_file" "$models_file" "$scratch" 2>&1)" || rc=$?
    if (( rc == 0 )) || [[ "$out" != *'LLamaSharp.Backend.Vulkan.Windows'* ]]; then
        printf 'check-notices: self-test FAILED (removing LLamaSharp.Backend.Vulkan.Windows exited %d).\n%s\n' "$rc" "$out" >&2
        return 1
    fi

    # 4. Replacing a package licence with an unlisted placeholder (`?`) must fail.
    local bad_licence_notices="$scratch/notices-bad-licence.md"
    sed 's/| `NAudio` | 3.3.0 | MIT |/| `NAudio` | 3.3.0 | ? |/' "$NOTICES_FILE" > "$bad_licence_notices"
    out="" rc=0
    out="$(verify_notices_against_lists "$bad_licence_notices" "$resolved_file" "$models_file" "$scratch" 2>&1)" || rc=$?
    if (( rc == 0 )) || [[ "$out" != *'NAudio'* ]]; then
        printf 'check-notices: self-test FAILED (replacing NAudio licence with ? exited %d).\n%s\n' "$rc" "$out" >&2
        return 1
    fi

    # 5. Removing a required catalog model entry must fail.
    local missing_model_notices="$scratch/notices-missing-model.md"
    grep -v '`whisper-small-q5_1`' "$NOTICES_FILE" > "$missing_model_notices"
    out="" rc=0
    out="$(verify_notices_against_lists "$missing_model_notices" "$resolved_file" "$models_file" "$scratch" 2>&1)" || rc=$?
    if (( rc == 0 )) || [[ "$out" != *'whisper-small-q5_1'* ]]; then
        printf 'check-notices: self-test FAILED (removing whisper-small-q5_1 exited %d).\n%s\n' "$rc" "$out" >&2
        return 1
    fi

    # 6. Removing Vietnamese voice dataset attribution must fail.
    local missing_vais_notices="$scratch/notices-missing-vais.md"
    grep -v 'VAIS-1000' "$NOTICES_FILE" > "$missing_vais_notices"
    out="" rc=0
    out="$(verify_notices_against_lists "$missing_vais_notices" "$resolved_file" "$models_file" "$scratch" 2>&1)" || rc=$?
    if (( rc == 0 )) || [[ "$out" != *'VAIS-1000'* ]]; then
        printf 'check-notices: self-test FAILED (removing VAIS-1000 exited %d).\n%s\n' "$rc" "$out" >&2
        return 1
    fi

    echo 'check-notices: self-test OK'
}

if (( SELF_TEST == 1 )); then
    run_self_test
else
    check_notices_file "$NOTICES_FILE"
fi
