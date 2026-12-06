#!/usr/bin/env bash
set -euo pipefail

max_bytes=1000000
large_file_allowlist=(
    # Add exact repository-relative paths for approved large assets.
)

home_path="(^|[^[:alnum:]_.~/-]|file://)(/(home|Users|root|var/root)/[^[:space:]]+|[A-Za-z]:[\\\\/]+Users[\\\\/]+[^[:space:]]+)"
private_key='-----BEGIN ([A-Z0-9]+ )*PRIVATE KEY( BLOCK)?-----'
token='gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,}|(AKIA|ASIA)[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9-]{16,}|sk-[A-Za-z0-9_-]{24,}|(sk|rk)_(live|test)_[A-Za-z0-9]{16,}'
credential_literal="(api[_-]?key|access[_-]?token|client[_-]?secret)[\"']?[[:blank:]]*[:=][[:blank:]]*[\"'][A-Za-z0-9_./+=-]{24,}[\"']"

is_large_file_allowed() {
    local path=$1
    local allowed
    for allowed in "${large_file_allowlist[@]}"; do
        if [[ "$path" == "$allowed" ]]; then
            return 0
        fi
    done
    return 1
}

check_files() {
    local path normalized_path index_size worktree_size status=0
    while IFS= read -r -d '' path; do
        normalized_path=${path,,}
        case "${normalized_path##*/}" in
            .env*)
                echo 'check-repo: environment file is tracked.' >&2
                status=1
                continue
                ;;
        esac

        case "$normalized_path" in
            *.bin|*.ggml|*.gguf|*.onnx|*.safetensors|*.pt|*.pth|*.ckpt|*.tflite|*.weights)
                printf 'check-repo: model weight extension: %q\n' "$path" >&2
                status=1
                ;;
        esac

        if is_large_file_allowed "$path"; then
            continue
        fi

        index_size=$(git cat-file -s ":$path") || return 1
        worktree_size=0
        if [[ -f "$path" && ! -L "$path" ]]; then
            worktree_size=$(wc -c < "$path") || return 1
        fi
        if (( index_size > max_bytes || worktree_size > max_bytes )); then
            printf 'check-repo: tracked file exceeds 1 MB: %q\n' "$path" >&2
            status=1
        fi
    done
    return "$status"
}

scan_content() {
    local description=$1 pattern=$2
    shift 2

    local status=0
    git grep "$@" -aliE -e "$pattern" -- ':(exclude,icase,glob)**/.env*' >&2 || status=$?
    case "$status" in
        0) printf 'check-repo: %s in the files listed above.\n' "$description" >&2; return 1 ;;
        1) return 0 ;;
        *) return "$status" ;;
    esac
}

self_test() (
    local checker temp_root scratch git_variables git_variable
    checker="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/$(basename -- "${BASH_SOURCE[0]}")"
    temp_root=$(cd -- "${TMPDIR:-/tmp}" && pwd -P)
    scratch=$(mktemp -d "$temp_root/repo-check.XXXXXXXX")
    trap 'rm -rf -- "$scratch"' EXIT

    git_variables=$(git rev-parse --local-env-vars)
    while IFS= read -r git_variable; do
        unset "$git_variable"
    done <<< "$git_variables"

    cd "$scratch"
    git init --quiet --template=

    expect_scan() {
        local label=$1 expected=$2 output status=0
        output=$(bash "$checker" 2>&1) || status=$?
        if [[ -z "$expected" && "$status" == 0 ]] ||
           [[ -n "$expected" && "$status" == 1 && "$output" == *"$expected"* ]]; then
            return 0
        fi
        printf 'check-repo: self-test failed for %s (exit %s).\n%s\n' "$label" "$status" "$output" >&2
        return 1
    }

    check_text() {
        local label=$1 expected=$2 content=$3
        printf '%s\n' "$content" > fixture.txt
        git add --force -- fixture.txt
        expect_scan "$label" "$expected"
    }

    # Assemble path fixtures so scanners can check this script as well.
    local home_component=home
    local unix_home="/$home_component/fictional/fixture.txt"
    local windows_home='C:\''Users\fictional\fixture.txt'
    local home_diagnostic='absolute home path (--cached)'
    local credential_diagnostic='possible credential (--cached)'

    check_text 'plain home path' "$home_diagnostic" "path $unix_home"
    check_text 'file URI' "$home_diagnostic" "file://$unix_home"
    check_text 'XML home path' "$home_diagnostic" "<HintPath>$unix_home</HintPath>"
    check_text 'Markdown code span' "$home_diagnostic" "$(printf '\x60%s\x60' "$unix_home")"
    check_text 'bracketed home path' "$home_diagnostic" "[$unix_home]"
    check_text 'Windows XML home path' "$home_diagnostic" "<P>$windows_home</P>"

    check_text 'web URL' '' "https://example.com/$home_component/page"
    check_text 'relative path' '' "a/$home_component/b"
    check_text 'tilde path' '' '~/work/x'
    printf '[%s]\n' "$unix_home" > fixture.txt
    expect_scan 'unstaged home path' 'absolute home path (--no-cached)'

    : > fixture.txt
    truncate -s 1000000 fixture.txt
    git add --force -- fixture.txt
    expect_scan '1 MB file' ''
    truncate -s 1000001 fixture.txt
    git add --force -- fixture.txt
    expect_scan 'oversized file' 'tracked file exceeds 1 MB'
    git rm -f --quiet -- fixture.txt

    touch fixture.gguf
    git add --force -- fixture.gguf
    expect_scan 'weight extension' 'model weight extension'
    git rm -f --quiet -- fixture.gguf

    check_text 'private key header' "$credential_diagnostic" "$(printf '%s%s' '-----BEGIN ' 'PRIVATE KEY-----')"
    check_text 'token prefix' "$credential_diagnostic" "$(printf 'ghp_%036d' 0)"
    check_text 'credential literal' "$credential_diagnostic" "$(printf 'client_secret = "%024d"' 0)"
    git rm -f --quiet -- fixture.txt
    expect_scan 'clean repository' ''
    if [[ -f "$(dirname -- "$checker")/check-notices.sh" ]]; then bash "$(dirname -- "$checker")/check-notices.sh" --self-test; fi

    echo 'check-repo: self-test OK'
)

if [[ "${1:-}" == --self-test && $# == 1 ]]; then
    self_test
    exit
fi
if (( $# > 0 )); then
    echo 'Usage: check-repo.sh [--self-test]' >&2
    exit 2
fi

cd "$(git rev-parse --show-toplevel)"

status=0
git ls-files -z | check_files || status=1
for scope in --cached --no-cached; do
    scan_content "absolute home path ($scope)" "$home_path" "$scope" || status=1
    scan_content "possible credential ($scope)" "$private_key|$token|$credential_literal" "$scope" || status=1
done
if [[ -f tools/check-notices.sh ]]; then bash tools/check-notices.sh || status=1; fi

if (( status == 0 )); then
    echo 'check-repo: OK'
fi
exit "$status"
