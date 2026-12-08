#!/usr/bin/env bash
# Builds the subfloat_ct2 native library (libsubfloat_ct2.so / subfloat_ct2.dll) from pinned upstream
# source tags of CTranslate2, SentencePiece and oneDNN. No prebuilt third-party binaries are used.
#
# Usage: native/subfloat-ct2/build.sh [--work-dir DIR] [--out-dir DIR] [--jobs N]
#   --work-dir  holds the upstream checkouts and the CMake build tree (default: native/subfloat-ct2/out/work)
#   --out-dir   receives the built library (default: native/subfloat-ct2/out/<rid>)
#   --jobs      parallel compile jobs (default: 2, keeps peak RAM low)
# Requires git, cmake >= 3.24, and a C++17 compiler (GCC/Clang on Linux, MSVC on Windows).
set -euo pipefail

CT2_REPO=https://github.com/OpenNMT/CTranslate2.git
CT2_TAG=v4.9.2
CT2_COMMIT=270f605ba80d3c4dc5a73e6a40351420b3deab25
SPM_REPO=https://github.com/google/sentencepiece.git
SPM_TAG=v0.2.1
SPM_COMMIT=31646a467d2051eb904e0b45de3a73e91fe1c1e3
DNNL_REPO=https://github.com/uxlfoundation/oneDNN.git
DNNL_TAG=v3.1.1
DNNL_COMMIT=64f6bcbcbab628e96f33a62c3e975f8535a7bde4

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
case "$(uname -s)" in
    Linux*) rid=linux-x64; lib_name=libsubfloat_ct2.so ;;
    MINGW* | MSYS* | CYGWIN*) rid=win-x64; lib_name=subfloat_ct2.dll ;;
    *) echo "build.sh: unsupported OS $(uname -s)" >&2; exit 1 ;;
esac

work_dir="$script_dir/out/work"
out_dir="$script_dir/out/$rid"
jobs=2
while (( $# > 0 )); do
    case "$1" in
        --work-dir) work_dir=$2; shift 2 ;;
        --out-dir) out_dir=$2; shift 2 ;;
        --jobs) jobs=$2; shift 2 ;;
        --print-pins) echo "ctranslate2 $CT2_TAG $CT2_COMMIT"; echo "sentencepiece $SPM_TAG $SPM_COMMIT"; echo "onednn $DNNL_TAG $DNNL_COMMIT"; exit 0 ;;
        *) echo "build.sh: unknown argument $1" >&2; exit 2 ;;
    esac
done

# Clones (or reuses) a shallow checkout and fails unless HEAD is exactly the pinned commit.
fetch() {
    local repo=$1 tag=$2 commit=$3 dir=$4
    if [[ ! -d "$dir/.git" ]]; then
        # LF checkouts on every OS, so patches/ applies on Windows runners (core.autocrlf=true) too.
        git -c advice.detachedHead=false clone --config core.autocrlf=false --quiet --depth 1 --branch "$tag" "$repo" "$dir"
    fi
    local head
    head=$(git -C "$dir" rev-parse HEAD)
    if [[ "$head" != "$commit" ]]; then
        echo "build.sh: $dir is at $head, expected $tag ($commit)" >&2
        exit 1
    fi
}

mkdir -p "$work_dir"
ct2_dir="$work_dir/ctranslate2"
spm_dir="$work_dir/sentencepiece"
dnnl_dir="$work_dir/onednn"
fetch "$CT2_REPO" "$CT2_TAG" "$CT2_COMMIT" "$ct2_dir"
fetch "$SPM_REPO" "$SPM_TAG" "$SPM_COMMIT" "$spm_dir"
fetch "$DNNL_REPO" "$DNNL_TAG" "$DNNL_COMMIT" "$dnnl_dir"
# Submodule revisions are pinned by the gitlinks of the pinned superproject commit.
git -C "$ct2_dir" submodule update --quiet --init --depth 1 third_party/cpu_features third_party/spdlog

# Local patch: run oneDNN GEMMs on CTranslate2's own thread pool (oneDNN THREADPOOL runtime, no OpenMP DLL).
ct2_patch="$script_dir/patches/ctranslate2-dnnl-threadpool.patch"
if ! git -C "$ct2_dir" apply --reverse --check "$ct2_patch" 2> /dev/null; then
    git -C "$ct2_dir" apply "$ct2_patch"
fi

generator=()
if [[ "$rid" == linux-x64 ]] && command -v ninja > /dev/null; then
    generator=(-G Ninja)
fi

# cmake.exe needs Windows paths, not the MSYS form Git Bash uses.
cmake_path() {
    if [[ "$rid" == win-x64 ]]; then cygpath -m "$1"; else printf '%s' "$1"; fi
}

build_dir="$work_dir/build-$rid"
cmake -S "$(cmake_path "$script_dir")" -B "$(cmake_path "$build_dir")" "${generator[@]}" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_POLICY_VERSION_MINIMUM=3.5 \
    -DSUBFLOAT_CT2_SOURCE_DIR="$(cmake_path "$ct2_dir")" \
    -DSUBFLOAT_SPM_SOURCE_DIR="$(cmake_path "$spm_dir")" \
    -DSUBFLOAT_DNNL_SOURCE_DIR="$(cmake_path "$dnnl_dir")"
cmake --build "$(cmake_path "$build_dir")" --config Release --target subfloat_ct2 --parallel "$jobs"

built=$(find "$build_dir" -name "$lib_name" -type f -print -quit)
if [[ -z "$built" ]]; then
    echo "build.sh: $lib_name not found under $build_dir" >&2
    exit 1
fi

mkdir -p "$out_dir"
cp -f "$built" "$out_dir/$lib_name"
if [[ "$rid" == linux-x64 ]]; then
    strip --strip-unneeded "$out_dir/$lib_name"
fi
echo "build.sh: built $out_dir/$lib_name"
