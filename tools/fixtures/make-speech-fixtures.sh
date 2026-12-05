#!/usr/bin/env bash
set -euo pipefail

# Regenerates synthetic 16 kHz mono PCM16 speech fixtures under tests/fixtures/speech/
# using pinned Piper voices and writes/verifies metadata against scripts.json.
# Build-time developer tool only; neither Piper nor voice models are shipped.

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd -P)"

PIPER_TTS_VERSION="1.9.0"
VOICES_REPO="https://huggingface.co/rhasspy/piper-voices"
VOICES_REVISION="0e65c26a78e9a841beb05f417d0240aca74d38cb"

EN_VOICE_NAME="en_US-ljspeech-medium"
EN_ONNX_REL="en/en_US/ljspeech/medium/en_US-ljspeech-medium.onnx"
EN_ONNX_SHA256="6f52a751e2349abe7a76735eb09dc1875298c77ea2342ffd2fef79ff81b87f22"
EN_JSON_REL="en/en_US/ljspeech/medium/en_US-ljspeech-medium.onnx.json"
EN_JSON_SHA256="141d612cc0a95ed7efc1ca936b845c2364967f2e9217c5dbfcf69fc4d6c65860"

VI_VOICE_NAME="vi_VN-vais1000-medium"
VI_ONNX_REL="vi/vi_VN/vais1000/medium/vi_VN-vais1000-medium.onnx"
VI_ONNX_SHA256="0567643f67b8329a46b3f0b549befc58e1e7e21ef558677768068d23a41d8471"
VI_JSON_REL="vi/vi_VN/vais1000/medium/vi_VN-vais1000-medium.onnx.json"
VI_JSON_SHA256="19240ab1eb13e5eb9c7dd00f9d1de5db08ff88d591c5008cbd24f1a25f51e13a"

OUT_DIR="${REPO_ROOT}/tests/fixtures/speech"
MANIFEST_REF="${REPO_ROOT}/tests/fixtures/speech/scripts.json"
CACHE_DIR=""
UPDATE_MANIFEST=0
VERIFY_ONLY=0
TOLERANCE_MS=50
CLEANUP_CACHE=0

usage() {
    cat <<'EOF'
Usage: tools/fixtures/make-speech-fixtures.sh [options]

Options:
  --out-dir <dir>        Output directory for generated WAV files (default: tests/fixtures/speech)
  --cache-dir <dir>      Temporary cache for Piper and downloaded voices (default: ephemeral dir under TMPDIR)
  --manifest <path>      Reference scripts.json for verification (default: tests/fixtures/speech/scripts.json)
  --update-manifest      Write measured durations, onsets, sizes, and SHA-256 hashes into <out-dir>/scripts.json
  --verify               Verify generated WAV durations against --manifest within +/- tolerance
  --tolerance-ms <ms>    Allowed duration drift in milliseconds for --verify (default: 50)
  -h, --help             Show this help message
EOF
}

while (( $# > 0 )); do
    case "$1" in
        --out-dir)
            OUT_DIR="$2"
            shift 2
            ;;
        --cache-dir)
            CACHE_DIR="$2"
            shift 2
            ;;
        --manifest)
            MANIFEST_REF="$2"
            shift 2
            ;;
        --update-manifest)
            UPDATE_MANIFEST=1
            shift
            ;;
        --verify)
            VERIFY_ONLY=1
            shift
            ;;
        --tolerance-ms)
            TOLERANCE_MS="$2"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            printf 'Unknown option: %s\n' "$1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

for cmd in curl sha256sum uvx ffmpeg python3; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        printf 'make-speech-fixtures: required tool not found: %s\n' "$cmd" >&2
        exit 1
    fi
done

WORK_TMP="$(mktemp -d "${TMPDIR:-/tmp}/subfloat-fixtures-work.XXXXXXXX")"
if [[ -z "$CACHE_DIR" ]]; then
    CACHE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/subfloat-fixtures-cache.XXXXXXXX")"
    CLEANUP_CACHE=1
fi

cleanup() {
    rm -rf -- "$WORK_TMP"
    if (( CLEANUP_CACHE == 1 )); then
        rm -rf -- "$CACHE_DIR"
    fi
}
trap cleanup EXIT

mkdir -p -- "$OUT_DIR" "$CACHE_DIR/voices/$VOICES_REVISION" "$CACHE_DIR/uv"
export UV_CACHE_DIR="$CACHE_DIR/uv"

fetch_verified() {
    local rel_path="$1"
    local expected_sha="$2"
    local dest="$CACHE_DIR/voices/$VOICES_REVISION/$(basename -- "$rel_path")"
    local url="${VOICES_REPO}/resolve/${VOICES_REVISION}/${rel_path}"

    if [[ ! -f "$dest" ]]; then
        printf 'Downloading %s @ %s...\n' "$(basename -- "$rel_path")" "${VOICES_REVISION:0:12}"
        local tmp_file="${dest}.part.$$"
        curl -sSfL --retry 3 --retry-delay 2 -o "$tmp_file" "$url"
        mv -f -- "$tmp_file" "$dest"
    fi

    local actual_sha
    actual_sha="$(sha256sum -- "$dest" | awk '{print $1}')"
    if [[ "$actual_sha" != "$expected_sha" ]]; then
        printf 'SHA-256 mismatch for %s:\n  expected: %s\n  actual:   %s\n' \
            "$dest" "$expected_sha" "$actual_sha" >&2
        rm -f -- "$dest"
        exit 1
    fi
}

fetch_verified "$EN_ONNX_REL" "$EN_ONNX_SHA256"
fetch_verified "$EN_JSON_REL" "$EN_JSON_SHA256"
fetch_verified "$VI_ONNX_REL" "$VI_ONNX_SHA256"
fetch_verified "$VI_JSON_REL" "$VI_JSON_SHA256"

VOICES_DIR="$CACHE_DIR/voices/$VOICES_REVISION"

synthesize_raw_16k() {
    local voice_name="$1"
    local text="$2"
    local sentence_silence="$3"
    local out_pcm="$4"

    local raw_wav="$WORK_TMP/raw.wav"
    local model_path="$VOICES_DIR/${voice_name}.onnx"
    local config_path="$VOICES_DIR/${voice_name}.onnx.json"

    printf '%s\n' "$text" | uvx --from "piper-tts==${PIPER_TTS_VERSION}" piper \
        --model "$model_path" \
        --config "$config_path" \
        --sentence-silence "$sentence_silence" \
        --noise-w-scale 0 \
        --output-file "$raw_wav" >/dev/null

    ffmpeg -hide_banner -loglevel error -y \
        -i "$raw_wav" \
        -ar 16000 -ac 1 -f s16le -acodec pcm_s16le \
        "$out_pcm"
    rm -f -- "$raw_wav"
}

export VOICES_DIR WORK_TMP OUT_DIR MANIFEST_REF UPDATE_MANIFEST VERIFY_ONLY TOLERANCE_MS
export PIPER_TTS_VERSION VOICES_REVISION EN_VOICE_NAME VI_VOICE_NAME

# Fixture definitions (100% original sentences; English and Vietnamese only).
read -r -d '' FIXTURE_SPEC_JSON <<'EOF' || true
[
  {
    "id": "en_weather_forecast",
    "file": "en_weather_forecast.wav",
    "language": "en",
    "role": "utterance",
    "voice": "en_US-ljspeech-medium",
    "text": "Good evening everyone. Tomorrow morning brings clear skies across the northern valley, followed by light afternoon rain near the coast and mild winds by sunset.",
    "expectedKeywords": ["evening", "tomorrow", "clear", "valley", "afternoon", "rain", "coast", "sunset"],
    "expectedSegments": 1,
    "sentenceSilence": "0.12"
  },
  {
    "id": "en_kitchen_recipe",
    "file": "en_kitchen_recipe.wav",
    "language": "en",
    "role": "utterance",
    "voice": "en_US-ljspeech-medium",
    "text": "Before starting the soup, rinse the fresh carrots and slice the ginger into thin strips. Simmer the broth gently for twenty minutes so the herbs blend evenly.",
    "expectedKeywords": ["soup", "carrots", "ginger", "strips", "simmer", "broth", "twenty", "minutes", "herbs"],
    "expectedSegments": 1,
    "sentenceSilence": "0.12"
  },
  {
    "id": "en_library_schedule",
    "file": "en_library_schedule.wav",
    "language": "en",
    "role": "utterance",
    "voice": "en_US-ljspeech-medium",
    "text": "The community reading room opens at nine every weekday and stays quiet until eight in the evening. Visitors may borrow up to five books using a standard card.",
    "expectedKeywords": ["community", "reading", "opens", "nine", "weekday", "quiet", "visitors", "borrow", "books"],
    "expectedSegments": 1,
    "sentenceSilence": "0.12"
  },
  {
    "id": "en_pauses_segments",
    "file": "en_pauses_segments.wav",
    "language": "en",
    "role": "segmentation",
    "voice": "en_US-ljspeech-medium",
    "text": "First, check the water level. Second, tighten every wooden handle. Finally, store the basket indoors.",
    "segments": [
      "First, check the water level.",
      "Second, tighten every wooden handle.",
      "Finally, store the basket indoors."
    ],
    "pauseDurationMs": 1200,
    "expectedKeywords": ["first", "water", "level", "second", "wooden", "handle", "finally", "basket", "indoors"],
    "expectedSegments": 3,
    "sentenceSilence": "0.10"
  },
  {
    "id": "vi_morning_market",
    "file": "vi_morning_market.wav",
    "language": "vi",
    "role": "utterance",
    "voice": "vi_VN-vais1000-medium",
    "text": "Sáng nay trời mát mẻ và có nắng nhẹ, tôi đi chợ sớm mua rau xanh, cà chua chín đỏ và một bó hoa cúc vàng mang về nhà.",
    "expectedKeywords": ["sáng", "trời", "nắng", "chợ", "rau", "cà chua", "hoa", "nhà"],
    "expectedSegments": 1,
    "sentenceSilence": "0.12"
  },
  {
    "id": "vi_train_station",
    "file": "vi_train_station.wav",
    "language": "vi",
    "role": "utterance",
    "voice": "vi_VN-vais1000-medium",
    "text": "Chuyến tàu buổi chiều khởi hành lúc ba giờ mười lăm phút tại sân ga số hai. Hành khách vui lòng kiểm tra vé trước khi lên toa.",
    "expectedKeywords": ["tàu", "chiều", "khởi hành", "sân ga", "hành khách", "kiểm tra", "vé", "toa"],
    "expectedSegments": 1,
    "sentenceSilence": "0.12"
  }
]
EOF

printf '%s\n' "$FIXTURE_SPEC_JSON" > "$WORK_TMP/spec.json"

# Generate raw 16 kHz mono PCM16 clips for each fixture or segment.
mapfile -t JOBS < <(python3 - "$WORK_TMP/spec.json" <<'PY'
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as fh:
    specs = json.load(fh)
for item in specs:
    segs = item.get("segments")
    if segs:
        for idx, seg in enumerate(segs):
            print(f"{item['id']}__seg{idx}\t{item['voice']}\t{item['sentenceSilence']}\t{seg}")
    else:
        print(f"{item['id']}\t{item['voice']}\t{item['sentenceSilence']}\t{item['text']}")
PY
)

for job in "${JOBS[@]}"; do
    IFS=$'\t' read -r clip_key voice_name sentence_silence clip_text <<< "$job"
    printf 'Synthesizing %s (%s)...\n' "$clip_key" "$voice_name"
    synthesize_raw_16k "$voice_name" "$clip_text" "$sentence_silence" "$WORK_TMP/${clip_key}.pcm"
done

# Trim, pad, assemble canonical 16 kHz mono PCM16 WAVs, and update or verify manifest.
python3 - "$WORK_TMP/spec.json" "$WORK_TMP" "$OUT_DIR" "$MANIFEST_REF" "$UPDATE_MANIFEST" "$VERIFY_ONLY" "$TOLERANCE_MS" <<'PY'
import array
import hashlib
import json
import math
import os
import sys
import wave

SAMPLE_RATE = 16000
FRAME_SIZE = 320  # 20 ms at 16 kHz
SPEECH_RMS_THRESHOLD = 0.01
TRIM_WINDOW_SAMPLES = 80  # 5 ms at 16 kHz for stable silence trimming
TRIM_RMS_THRESHOLD = 0.003
TRIM_PAD_SAMPLES = 320  # 20 ms
LEAD_SILENCE_SAMPLES = 240 * SAMPLE_RATE // 1000  # 240 ms
TRAIL_SILENCE_SAMPLES = 300 * SAMPLE_RATE // 1000  # 300 ms
MAX_SINGLE_BYTES = 1_000_000
MAX_TOTAL_BYTES = 2_500_000
MAX_DURATION_MS = 12_000

spec_path, work_dir, out_dir, manifest_ref, update_flag, verify_flag, tolerance_ms = (
    sys.argv[1],
    sys.argv[2],
    sys.argv[3],
    sys.argv[4],
    int(sys.argv[5]),
    int(sys.argv[6]),
    int(sys.argv[7]),
)

def load_pcm16(path: str) -> array.array:
    data = array.array("h")
    with open(path, "rb") as fh:
        raw = fh.read()
    data.frombytes(raw)
    if sys.byteorder != "little":
        data.byteswap()
    return data

def frame_rms(samples: array.array, start: int, length: int) -> float:
    acc = 0.0
    for i in range(start, start + length):
        v = samples[i] / 32768.0
        acc += v * v
    return math.sqrt(acc / length)

def trim_speech(samples: array.array) -> array.array:
    first = -1
    last_end = -1
    for offset in range(0, len(samples) - TRIM_WINDOW_SAMPLES + 1, TRIM_WINDOW_SAMPLES):
        if frame_rms(samples, offset, TRIM_WINDOW_SAMPLES) >= TRIM_RMS_THRESHOLD:
            if first < 0:
                first = offset
            last_end = offset + TRIM_WINDOW_SAMPLES
    if first < 0:
        raise RuntimeError("Synthesized clip contains no audible speech.")
    start = max(0, first - TRIM_PAD_SAMPLES)
    end = min(len(samples), last_end + TRIM_PAD_SAMPLES)
    return samples[start:end]

def measure_onset_ms(samples: array.array) -> int:
    for offset in range(0, len(samples) - FRAME_SIZE + 1, FRAME_SIZE):
        if frame_rms(samples, offset, FRAME_SIZE) >= SPEECH_RMS_THRESHOLD:
            return int(round(offset * 1000.0 / SAMPLE_RATE))
    raise RuntimeError("Assembled clip contains no audible speech.")

def write_wav(path: str, samples: array.array) -> None:
    out_samples = array.array("h", samples)
    if sys.byteorder != "little":
        out_samples.byteswap()
    with wave.open(path, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(out_samples.tobytes())

with open(spec_path, "r", encoding="utf-8") as fh:
    specs = json.load(fh)

entries = []
total_bytes = 0

for item in specs:
    assembled = array.array("h", [0] * LEAD_SILENCE_SAMPLES)
    segs = item.get("segments")
    if segs:
        pause_samples = int(item["pauseDurationMs"]) * SAMPLE_RATE // 1000
        for idx in range(len(segs)):
            if idx > 0:
                assembled.extend([0] * pause_samples)
            clip = load_pcm16(os.path.join(work_dir, f"{item['id']}__seg{idx}.pcm"))
            assembled.extend(trim_speech(clip))
    else:
        clip = load_pcm16(os.path.join(work_dir, f"{item['id']}.pcm"))
        assembled.extend(trim_speech(clip))

    assembled.extend([0] * TRAIL_SILENCE_SAMPLES)

    wav_path = os.path.join(out_dir, item["file"])
    write_wav(wav_path, assembled)

    with open(wav_path, "rb") as fh:
        raw_bytes = fh.read()

    size_bytes = len(raw_bytes)
    total_bytes += size_bytes
    sha256_hex = hashlib.sha256(raw_bytes).hexdigest()
    sample_count = len(assembled)
    duration_ms = int(round(sample_count * 1000.0 / SAMPLE_RATE))
    onset_ms = measure_onset_ms(assembled)

    if size_bytes >= MAX_SINGLE_BYTES:
        raise RuntimeError(f"{item['file']} size {size_bytes} bytes >= {MAX_SINGLE_BYTES}")
    if duration_ms > MAX_DURATION_MS:
        raise RuntimeError(f"{item['file']} duration {duration_ms} ms > {MAX_DURATION_MS} ms")

    entry = {
        "id": item["id"],
        "file": item["file"],
        "language": item["language"],
        "role": item["role"],
        "voice": item["voice"],
        "text": item["text"],
        "expectedKeywords": item["expectedKeywords"],
        "expectedSegments": item["expectedSegments"],
        "speechOnsetMs": onset_ms,
        "durationMs": duration_ms,
        "sampleCount": sample_count,
        "sizeBytes": size_bytes,
        "sha256": sha256_hex,
    }
    if segs:
        entry["segments"] = segs
        entry["pauseDurationMs"] = int(item["pauseDurationMs"])

    entries.append(entry)
    print(
        f"  {entry['file']:28s}  {duration_ms:5d} ms  onset={onset_ms:3d} ms  "
        f"{size_bytes:7d} B  sha256={sha256_hex[:12]}"
    )

if total_bytes > MAX_TOTAL_BYTES:
    raise RuntimeError(f"Total WAV size {total_bytes} bytes > {MAX_TOTAL_BYTES} bytes")

print(f"Total WAV size: {total_bytes} bytes ({total_bytes / 1_000_000:.3f} MB)")

if update_flag:
    manifest = {
        "schemaVersion": 1,
        "format": {
            "sampleRateHz": SAMPLE_RATE,
            "channels": 1,
            "encoding": "pcm16",
        },
        "fixtures": entries,
    }
    manifest_out = os.path.join(out_dir, "scripts.json")
    with open(manifest_out, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(manifest, fh, indent=2, ensure_ascii=False)
        fh.write("\n")
    print(f"Updated manifest: {manifest_out}")

if verify_flag:
    with open(manifest_ref, "r", encoding="utf-8") as fh:
        ref = json.load(fh)
    ref_by_id = {e["id"]: e for e in ref["fixtures"]}
    if set(ref_by_id.keys()) != {e["id"] for e in entries}:
        raise RuntimeError("Fixture ID set mismatch against reference scripts.json")

    max_drift = 0
    for e in entries:
        expected_ms = int(ref_by_id[e["id"]]["durationMs"])
        drift = abs(e["durationMs"] - expected_ms)
        max_drift = max(max_drift, drift)
        print(
            f"  verify {e['file']:28s}: actual={e['durationMs']} ms "
            f"expected={expected_ms} ms drift={drift} ms (limit +/-{tolerance_ms} ms)"
        )
        if drift > tolerance_ms:
            raise RuntimeError(
                f"Duration drift {drift} ms for {e['file']} exceeds +/-{tolerance_ms} ms"
            )
    print(f"Verification passed: max duration drift = {max_drift} ms (<= {tolerance_ms} ms)")
PY
