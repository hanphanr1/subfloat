#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"

max_bytes=1000000
large_file_allowlist=(
    # Add exact repository-relative paths for approved large assets.
)

home_path="(^|[[:space:]\"'=(:,]|file://)(/(home|Users|root|var/root)/[^[:space:]]+|[A-Za-z]:[\\\\/]+Users[\\\\/]+[^[:space:]]+)"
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

status=0
git ls-files -z | check_files || status=1
for scope in --cached --no-cached; do
    scan_content "absolute home path ($scope)" "$home_path" "$scope" || status=1
    scan_content "possible credential ($scope)" "$private_key|$token|$credential_literal" "$scope" || status=1
done

if (( status == 0 )); then
    echo 'check-repo: OK'
fi
exit "$status"
