#!/usr/bin/env bash
set -euo pipefail

# Fetches the curated real human English tech/science speech fixtures from the pinned
# Google FLEURS (CC BY 4.0) revision into tests/fixtures/real-speech/, verifies the
# archive SHA-256, extracts only the 3 target WAV files, and writes or verifies scripts.json.
# The downloaded archive lives only in an ephemeral temp directory and is removed on exit.

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd -P)"

FLEURS_REPO="https://huggingface.co/datasets/google/fleurs"
FLEURS_REVISION="70bb2e84b976b7e960aa89f1c648e09c59f894dd"
FLEURS_TSV_URL="${FLEURS_REPO}/resolve/${FLEURS_REVISION}/data/en_us/test.tsv"
FLEURS_TSV_SHA256="74c046239374deeb60fa63f258f907388093a32bcaa3140965f70ef05c79f7ca"
FLEURS_ARCHIVE_URL="${FLEURS_REPO}/resolve/${FLEURS_REVISION}/data/en_us/audio/test.tar.gz"
FLEURS_ARCHIVE_SHA256="d9c2e37b41aacd41bc283554a0a82b5476b36887049774ecb2819dcaaa55a356"

OUT_DIR="${REPO_ROOT}/tests/fixtures/real-speech"
OUT_DIR_SPECIFIED=0
MANIFEST_REF="${REPO_ROOT}/tests/fixtures/real-speech/scripts.json"
UPDATE_MANIFEST=0
VERIFY_ONLY=0

usage() {
    cat <<'EOF'
Usage: tools/fixtures/fetch-real-speech-fixtures.sh [options]

Options:
  --out-dir <dir>        Output directory for extracted WAV files (default: tests/fixtures/real-speech)
  --manifest <path>      Reference scripts.json for verification (default: tests/fixtures/real-speech/scripts.json)
  --update-manifest      Write measured durations, sizes, transcripts, and SHA-256 hashes into <out-dir>/scripts.json
  --verify               Verify extracted WAV SHA-256 hashes and metadata against --manifest
  -h, --help             Show this help message
EOF
}

while (( $# > 0 )); do
    case "$1" in
        --out-dir)
            OUT_DIR="$2"
            OUT_DIR_SPECIFIED=1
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

for cmd in curl sha256sum tar python3; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        printf 'fetch-real-speech-fixtures: required tool not found: %s\n' "$cmd" >&2
        exit 1
    fi
done

WORK_TMP="$(mktemp -d "${TMPDIR:-/tmp}/subfloat-real-speech.XXXXXXXX")"
cleanup() {
    rm -rf -- "$WORK_TMP"
}
trap cleanup EXIT

# Plain --verify never overwrites committed fixtures when --out-dir was not explicitly requested.
if (( VERIFY_ONLY == 1 && UPDATE_MANIFEST == 0 && OUT_DIR_SPECIFIED == 0 )); then
    OUT_DIR="$WORK_TMP/verify-out"
fi

mkdir -p -- "$OUT_DIR"

TSV_PATH="$WORK_TMP/test.tsv"
ARCHIVE_PATH="$WORK_TMP/test.tar.gz"

printf 'Downloading FLEURS en_us test.tsv @ %s...\n' "${FLEURS_REVISION:0:12}"
curl -sSfL --retry 3 --retry-delay 2 -o "$TSV_PATH" "$FLEURS_TSV_URL"

ACTUAL_TSV_SHA="$(sha256sum -- "$TSV_PATH" | awk '{print $1}')"
if [[ "$ACTUAL_TSV_SHA" != "$FLEURS_TSV_SHA256" ]]; then
    printf 'SHA-256 mismatch for test.tsv:\n  expected: %s\n  actual:   %s\n' \
        "$FLEURS_TSV_SHA256" "$ACTUAL_TSV_SHA" >&2
    exit 1
fi
printf 'Verified test.tsv SHA-256: %s\n' "$ACTUAL_TSV_SHA"

printf 'Downloading FLEURS en_us audio/test.tar.gz @ %s...\n' "${FLEURS_REVISION:0:12}"
curl -sSfL --retry 3 --retry-delay 2 -o "$ARCHIVE_PATH" "$FLEURS_ARCHIVE_URL"

ACTUAL_ARCHIVE_SHA="$(sha256sum -- "$ARCHIVE_PATH" | awk '{print $1}')"
if [[ "$ACTUAL_ARCHIVE_SHA" != "$FLEURS_ARCHIVE_SHA256" ]]; then
    printf 'SHA-256 mismatch for test.tar.gz:\n  expected: %s\n  actual:   %s\n' \
        "$FLEURS_ARCHIVE_SHA256" "$ACTUAL_ARCHIVE_SHA" >&2
    exit 1
fi
printf 'Verified test.tar.gz SHA-256: %s\n' "$ACTUAL_ARCHIVE_SHA"

EXTRACT_DIR="$WORK_TMP/extracted"
mkdir -p -- "$EXTRACT_DIR"

# Extract only the 3 curated tech/science clips and remove the 290 MB archive immediately.
tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR" \
    "test/7053482366261158.wav" \
    "test/17837018222808398366.wav" \
    "test/3005219570158977238.wav"
rm -f -- "$ARCHIVE_PATH"

python3 - "$TSV_PATH" "$EXTRACT_DIR" "$OUT_DIR" "$MANIFEST_REF" "$UPDATE_MANIFEST" "$VERIFY_ONLY" "$FLEURS_REVISION" "$FLEURS_ARCHIVE_SHA256" <<'PY'
import array
import hashlib
import json
import math
import os
import struct
import sys
import wave

SAMPLE_RATE = 16000
FRAME_SIZE = 320  # 20 ms at 16 kHz
SPEECH_RMS_THRESHOLD = 0.01
TARGET_PEAK = 10.0 ** (-3.0 / 20.0)  # -3 dBFS uniform peak normalization before PCM16 quantization
MAX_SINGLE_BYTES = 1_000_000
MAX_TOTAL_BYTES = 2_000_000

(
    tsv_path,
    extract_dir,
    out_dir,
    manifest_ref,
    update_flag,
    verify_flag,
    fleurs_revision,
    archive_sha256,
) = (
    sys.argv[1],
    sys.argv[2],
    sys.argv[3],
    sys.argv[4],
    int(sys.argv[5]),
    int(sys.argv[6]),
    sys.argv[7],
    sys.argv[8],
)

CLIPS = [
    {
        "id": "fleurs_en_ai_cs",
        "file": "fleurs_en_ai_cs.wav",
        "fleursId": "1901",
        "sourceFile": "7053482366261158.wav",
        "topic": "AI and computer science",
    },
    {
        "id": "fleurs_en_tech_determinism",
        "file": "fleurs_en_tech_determinism.wav",
        "fleursId": "1743",
        "sourceFile": "17837018222808398366.wav",
        "topic": "Technological determinism",
    },
    {
        "id": "fleurs_en_space_telescopes",
        "file": "fleurs_en_space_telescopes.wav",
        "fleursId": "1714",
        "sourceFile": "3005219570158977238.wav",
        "topic": "Space telescopes",
    },
]

tsv_rows = {}
with open(tsv_path, "r", encoding="utf-8") as fh:
    for line in fh:
        parts = line.rstrip("\r\n").split("\t")
        if len(parts) < 4:
            continue
        fleurs_id, file_name, raw_text = parts[0], parts[1], parts[2]
        tsv_rows[(fleurs_id, file_name)] = raw_text

def frame_rms(samples: array.array, start: int, length: int) -> float:
    acc = 0.0
    for i in range(start, start + length):
        v = samples[i] / 32768.0
        acc += v * v
    return math.sqrt(acc / length)

def measure_onset_ms(samples: array.array) -> int:
    for offset in range(0, len(samples) - FRAME_SIZE + 1, FRAME_SIZE):
        if frame_rms(samples, offset, FRAME_SIZE) >= SPEECH_RMS_THRESHOLD:
            return int(round(offset * 1000.0 / SAMPLE_RATE))
    raise RuntimeError("Clip contains no audible speech.")

def read_wav_as_pcm16(path: str) -> array.array:
    """Reads a 16 kHz mono RIFF/WAVE file (IEEE Float32 or PCM16) and converts deterministically to PCM16."""
    with open(path, "rb") as fh:
        data = fh.read()
    if len(data) < 12 or data[:4] != b"RIFF" or data[8:12] != b"WAVE":
        raise RuntimeError(f"Not a RIFF/WAVE file: {path}")

    pos = 12
    fmt_tag = None
    channels = None
    sample_rate = None
    bits_per_sample = None
    raw_audio = None

    while pos + 8 <= len(data):
        chunk_id = data[pos : pos + 4]
        chunk_size = struct.unpack_from("<I", data, pos + 4)[0]
        payload_start = pos + 8
        payload_end = payload_start + chunk_size
        if payload_end > len(data):
            raise RuntimeError(f"Truncated chunk {chunk_id!r} in {path}")
        if chunk_id == b"fmt ":
            if chunk_size < 16:
                raise RuntimeError(f"Invalid fmt chunk size {chunk_size} in {path}")
            fmt_tag, channels, sample_rate, _, _, bits_per_sample = struct.unpack_from("<HHIIHH", data, payload_start)
        elif chunk_id == b"data":
            raw_audio = data[payload_start:payload_end]
        pos = payload_end + (chunk_size & 1)

    if raw_audio is None or fmt_tag is None:
        raise RuntimeError(f"Missing fmt or data chunk in {path}")
    if channels != 1 or sample_rate != SAMPLE_RATE:
        raise RuntimeError(f"Expected 16 kHz mono WAV in {path}, got {sample_rate} Hz / {channels} ch")

    if fmt_tag == 1 and bits_per_sample == 16:
        raw_pcm = array.array("h")
        raw_pcm.frombytes(raw_audio)
        if sys.byteorder != "little":
            raw_pcm.byteswap()
        floats = [s / 32768.0 for s in raw_pcm]
    elif fmt_tag == 3 and bits_per_sample == 32:
        raw_floats = array.array("f")
        raw_floats.frombytes(raw_audio)
        if sys.byteorder != "little":
            raw_floats.byteswap()
        floats = [s if math.isfinite(s) else 0.0 for s in raw_floats]
    else:
        raise RuntimeError(f"Unsupported WAV encoding in {path}: fmt={fmt_tag}, bits={bits_per_sample}")

    peak = max((abs(s) for s in floats), default=0.0)
    if peak <= 0.0:
        raise RuntimeError(f"Clip contains zero signal: {path}")

    gain = TARGET_PEAK / peak
    pcm = array.array("h", [0] * len(floats))
    for i, sample in enumerate(floats):
        norm = sample * gain
        if norm >= 1.0:
            scaled = 32767
        elif norm <= -1.0:
            scaled = -32768
        else:
            v = norm * 32768.0
            scaled = int(math.floor(v + 0.5)) if v >= 0.0 else int(math.ceil(v - 0.5))
            if scaled > 32767:
                scaled = 32767
            elif scaled < -32768:
                scaled = -32768
        pcm[i] = scaled
    return pcm


def write_pcm16_wav(path: str, samples: array.array) -> None:
    out = array.array("h", samples)
    if sys.byteorder != "little":
        out.byteswap()
    with wave.open(path, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(out.tobytes())


entries = []
total_bytes = 0

for clip in CLIPS:
    key = (clip["fleursId"], clip["sourceFile"])
    if key not in tsv_rows:
        raise RuntimeError(f"Could not find FLEURS row for id={clip['fleursId']} file={clip['sourceFile']}")
    transcript = tsv_rows[key]

    src_wav = os.path.join(extract_dir, "test", clip["sourceFile"])
    if not os.path.isfile(src_wav):
        raise RuntimeError(f"Extracted WAV not found: {src_wav}")

    samples = read_wav_as_pcm16(src_wav)
    dest_wav = os.path.join(out_dir, clip["file"])
    write_pcm16_wav(dest_wav, samples)

    with open(dest_wav, "rb") as fh:
        raw_bytes = fh.read()
    size_bytes = len(raw_bytes)
    total_bytes += size_bytes
    if size_bytes >= MAX_SINGLE_BYTES:
        raise RuntimeError(f"{clip['file']} size {size_bytes} bytes >= {MAX_SINGLE_BYTES}")

    sha256_hex = hashlib.sha256(raw_bytes).hexdigest()

    with wave.open(dest_wav, "rb") as wf:
        channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        nframes = wf.getnframes()
        comptype = wf.getcomptype()

    if channels != 1 or sampwidth != 2 or framerate != SAMPLE_RATE or comptype != "NONE":
        raise RuntimeError(
            f"{clip['file']} format mismatch: {framerate} Hz, {channels} ch, width={sampwidth}, comp={comptype}"
        )

    duration_ms = int(round(nframes * 1000.0 / SAMPLE_RATE))
    onset_ms = measure_onset_ms(samples)

    entry = {
        "id": clip["id"],
        "file": clip["file"],
        "language": "en",
        "topic": clip["topic"],
        "sourceDataset": "google/fleurs",
        "sourceSplit": "en_us/test",
        "fleursId": clip["fleursId"],
        "sourceFile": clip["sourceFile"],
        "licence": "CC-BY-4.0",
        "text": transcript,
        "speechOnsetMs": onset_ms,
        "durationMs": duration_ms,
        "sampleCount": nframes,
        "sizeBytes": size_bytes,
        "sha256": sha256_hex,
    }
    entries.append(entry)
    print(
        f"  {entry['file']:32s}  {duration_ms:5d} ms  onset={onset_ms:4d} ms  "
        f"{size_bytes:7d} B  sha256={sha256_hex}"
    )
    print(f"    transcript: {transcript}")

if total_bytes > MAX_TOTAL_BYTES:
    raise RuntimeError(f"Total WAV size {total_bytes} bytes > {MAX_TOTAL_BYTES} bytes")

print(f"Total real-speech WAV size: {total_bytes} bytes ({total_bytes / 1_000_000:.3f} MB)")

if update_flag:
    manifest = {
        "schemaVersion": 1,
        "dataset": {
            "name": "google/fleurs",
            "split": "en_us/test",
            "revision": fleurs_revision,
            "archiveSha256": archive_sha256,
            "licence": "CC-BY-4.0",
        },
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
    for e in entries:
        expected = ref_by_id[e["id"]]
        if e["sha256"] != expected["sha256"]:
            raise RuntimeError(
                f"SHA-256 mismatch for {e['file']}: actual={e['sha256']} expected={expected['sha256']}"
            )
        if e["text"] != expected["text"]:
            raise RuntimeError(f"Transcript mismatch for {e['file']}")
    print("Verification passed: all 3 real-speech WAVs match pinned SHA-256 hashes and transcripts.")
PY
