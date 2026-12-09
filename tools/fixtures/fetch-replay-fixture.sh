#!/usr/bin/env bash
set -euo pipefail

# Fetches the pinned continuous real-audio replay sources (NASA Ep. 424 Public Domain speech
# + Kevin MacLeod "Wallpaper" CC BY 4.0 music bed), renders the 224.30 s 48 kHz stereo float32
# mix into ${SUBFLOAT_FIXTURE_DIR:-$HOME/work/_tools/subfloat-fixtures}/replay/, and verifies
# exact source SHA-256s, exact frame count (10,766,400), overall full-clip RMS (+/- 0.05 dB),
# and per-second RMS envelope (+/- 0.25 dB; covers measured 0.111 dB FFmpeg 9.1 vs git-master
# MP3 decoder priming offset).
# Compatible with Linux bash and Git Bash on Windows CI runners.

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd -P)"

MANIFEST_PATH="${REPO_ROOT}/tests/fixtures/replay/replay-manifest.json"
REF_TEXT_PATH="${REPO_ROOT}/tests/fixtures/replay/nasa424_ref.txt"
ENVELOPE_PATH="${REPO_ROOT}/tests/fixtures/replay/nasa424_envelope.json"

DEFAULT_BASE="${SUBFLOAT_FIXTURE_DIR:-${HOME}/work/_tools/subfloat-fixtures}"
OUT_DIR="${DEFAULT_BASE}/replay"
VERIFY_ONLY=0
UPDATE_ENVELOPE=0
FORCE_RENDER=0

usage() {
    cat <<'EOF'
Usage: tools/fixtures/fetch-replay-fixture.sh [options]

Options:
  --out-dir <dir>      Cache/output directory (default: ${SUBFLOAT_FIXTURE_DIR:-$HOME/work/_tools/subfloat-fixtures}/replay)
  --verify             Fetch/render if missing and verify source SHA-256s, reference text, frame count, and RMS envelope
  --update-envelope    Recompute and write tests/fixtures/replay/nasa424_envelope.json from the rendered WAV
  --force              Re-render nasa424_music_48k.wav even if it already exists
  -h, --help           Show this help message
EOF
}

while (( $# > 0 )); do
    case "$1" in
        --out-dir)
            if (( $# < 2 )); then
                printf 'Missing value for --out-dir\n' >&2
                exit 2
            fi
            OUT_DIR="$2"
            shift 2
            ;;
        --verify)
            VERIFY_ONLY=1
            shift
            ;;
        --update-envelope)
            UPDATE_ENVELOPE=1
            shift
            ;;
        --force)
            FORCE_RENDER=1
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

PYTHON_BIN=""
if command -v python3 >/dev/null 2>&1; then
    PYTHON_BIN="python3"
elif command -v python >/dev/null 2>&1; then
    PYTHON_BIN="python"
else
    printf 'fetch-replay-fixture: required tool not found: python3 or python\n' >&2
    exit 1
fi

for cmd in curl sha256sum; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        printf 'fetch-replay-fixture: required tool not found: %s\n' "$cmd" >&2
        exit 1
    fi
done

OUT_DIR="${OUT_DIR//\\//}"
mkdir -p -- "$OUT_DIR"

# Read pinned values from replay-manifest.json so manifest and script never drift.
eval "$("$PYTHON_BIN" - "$MANIFEST_PATH" <<'PY' | tr -d '\r'
import json, shlex, sys
with open(sys.argv[1], "r", encoding="utf-8") as fh:
    m = json.load(fh)
s = m["sources"]["speech"]
mu = m["sources"]["music"]
r = m["render"]
ref = m["referenceTranscript"]
vals = {
    "SPEECH_FILE": s["fileName"],
    "SPEECH_URL": s["url"],
    "SPEECH_BYTES": str(s["bytes"]),
    "SPEECH_SHA256": s["sha256"],
    "SPEECH_START": str(s["startSeconds"]),
    "SPEECH_DUR": str(s["durationSeconds"]),
    "MUSIC_FILE": mu["fileName"],
    "MUSIC_URL": mu["url"],
    "MUSIC_BYTES": str(mu["bytes"]),
    "MUSIC_SHA256": mu["sha256"],
    "OUT_WAV_NAME": r["outputFile"],
    "TARGET_SR": str(r["sampleRateHz"]),
    "TARGET_CH": str(r["channels"]),
    "TARGET_FRAMES": str(r["frameCount"]),
    "SPEECH_TARGET_PEAK": str(r["speechTargetPeakDbfs"]),
    "MUSIC_REL_DB": str(r["musicRelativeToSpeechMeanDb"]),
    "TOLERANCE_DB": str(m["envelopeToleranceDb"]),
    "OVERALL_TOLERANCE_DB": str(m["overallRmsToleranceDb"]),
    "REF_BYTES": str(ref["bytes"]),
    "REF_SHA256": ref["sha256"],
    "REF_WORDS": str(ref["wordCount"]),
}
for k, v in vals.items():
    print(f"{k}={shlex.quote(v)}")
PY
)"

hash_file_sha256() {
    # Read via stdin redirection so GNU sha256sum never emits a leading '\' escape on Windows paths.
    sha256sum < "$1" | awk '{print $1}' | tr -d '\\\r'
}

verify_file() {
    local path="$1"
    local expected_bytes="$2"
    local expected_sha="$3"
    if [[ ! -f "$path" ]]; then
        return 1
    fi
    local actual_bytes actual_sha
    actual_bytes="$(wc -c < "$path" | tr -d '[:space:]')"
    if [[ "$actual_bytes" != "$expected_bytes" ]]; then
        return 1
    fi
    actual_sha="$(hash_file_sha256 "$path")"
    [[ "$actual_sha" == "$expected_sha" ]]
}

download_verified() {
    local label="$1"
    local url="$2"
    local dest="$3"
    local expected_bytes="$4"
    local expected_sha="$5"

    if verify_file "$dest" "$expected_bytes" "$expected_sha"; then
        printf 'Verified cached %s (%s bytes, SHA-256 %s)\n' "$label" "$expected_bytes" "${expected_sha:0:12}"
        return 0
    fi

    local part="${dest}.part"
    printf 'Downloading %s (%s bytes)...\n' "$label" "$expected_bytes"
    curl -sSfL -C - --retry 3 --retry-delay 2 -m 900 -o "$part" "$url"

    local actual_bytes actual_sha
    actual_bytes="$(wc -c < "$part" | tr -d '[:space:]')"
    actual_sha="$(hash_file_sha256 "$part")"
    if [[ "$actual_bytes" != "$expected_bytes" || "$actual_sha" != "$expected_sha" ]]; then
        rm -f -- "$part"
        printf 'Verification failed for %s:\n  expected: %s bytes / %s\n  actual:   %s bytes / %s\n' \
            "$label" "$expected_bytes" "$expected_sha" "$actual_bytes" "$actual_sha" >&2
        exit 1
    fi

    mv -f -- "$part" "$dest"
    printf 'Downloaded & verified %s (%s bytes, SHA-256 %s)\n' "$label" "$actual_bytes" "${actual_sha:0:12}"
}

# 1. Verify committed reference transcript.
if ! verify_file "$REF_TEXT_PATH" "$REF_BYTES" "$REF_SHA256"; then
    printf 'Reference transcript verification failed: %s\n' "$REF_TEXT_PATH" >&2
    exit 1
fi
printf 'Verified reference transcript (%s words, %s bytes, SHA-256 %s)\n' "$REF_WORDS" "$REF_BYTES" "${REF_SHA256:0:12}"

# 2. Fetch and verify pinned upstream audio sources.
SPEECH_MP3="${OUT_DIR}/${SPEECH_FILE}"
MUSIC_MP3="${OUT_DIR}/${MUSIC_FILE}"
OUT_WAV="${OUT_DIR}/${OUT_WAV_NAME}"
TMP_CLIP="${OUT_DIR}/.nasa_clip.tmp.$$.wav"
TMP_OUT="${OUT_DIR}/.${OUT_WAV_NAME}.tmp.$$.wav"

cleanup() {
    rm -f -- "$TMP_CLIP" "$TMP_OUT"
}
trap cleanup EXIT

download_verified "$SPEECH_FILE" "$SPEECH_URL" "$SPEECH_MP3" "$SPEECH_BYTES" "$SPEECH_SHA256"
download_verified "$MUSIC_FILE" "$MUSIC_URL" "$MUSIC_MP3" "$MUSIC_BYTES" "$MUSIC_SHA256"

# 3. Render the 48 kHz stereo float32 mix if missing, forced, or updating envelope.
check_wav() {
    "$PYTHON_BIN" - "$OUT_WAV" "$ENVELOPE_PATH" "$TARGET_SR" "$TARGET_CH" "$TARGET_FRAMES" "$TOLERANCE_DB" "$OVERALL_TOLERANCE_DB" "$1" <<'PY'
import array, json, math, struct, sys

wav_path, env_path, sr_s, ch_s, frames_s, tol_s, overall_tol_s, mode = sys.argv[1:9]
target_sr = int(sr_s)
target_ch = int(ch_s)
target_frames = int(frames_s)
tol_db = float(tol_s)
overall_tol_db = float(overall_tol_s)

with open(wav_path, "rb") as fh:
    riff = fh.read(12)
    if len(riff) < 12 or riff[:4] != b"RIFF" or riff[8:12] != b"WAVE":
        raise RuntimeError(f"Not a RIFF/WAVE file: {wav_path}")

    fmt_tag = channels = sample_rate = bits_per_sample = None
    data_offset = data_size = None
    while True:
        hdr = fh.read(8)
        if len(hdr) < 8:
            break
        cid, csize = struct.unpack("<4sI", hdr)
        if cid == b"fmt ":
            fbytes = fh.read(csize)
            if len(fbytes) < 16:
                raise RuntimeError("Truncated fmt chunk")
            fmt_tag, channels, sample_rate, _, _, bits_per_sample = struct.unpack_from("<HHIIHH", fbytes, 0)
        elif cid == b"data":
            data_offset = fh.tell()
            data_size = csize
            fh.seek(csize, 1)
        else:
            fh.seek(csize, 1)
        if csize & 1:
            fh.seek(1, 1)

    if fmt_tag != 3 or bits_per_sample != 32 or channels != target_ch or sample_rate != target_sr:
        raise RuntimeError(
            f"WAV format mismatch: tag={fmt_tag} bits={bits_per_sample} ch={channels} sr={sample_rate}"
        )
    frame_bytes = channels * 4
    if data_offset is None or data_size is None or data_size % frame_bytes != 0:
        raise RuntimeError("Missing or misaligned data chunk")
    actual_frames = data_size // frame_bytes
    if actual_frames != target_frames:
        raise RuntimeError(f"Frame count mismatch: actual={actual_frames}, expected={target_frames}")

    fh.seek(data_offset)
    frames_per_sec = target_sr
    rms_db = []
    total_sq = 0.0
    total_samples = 0
    remaining = actual_frames
    while remaining > 0:
        bucket_frames = min(frames_per_sec, remaining)
        raw = fh.read(bucket_frames * frame_bytes)
        samples = array.array("f")
        samples.frombytes(raw)
        if sys.byteorder != "little":
            samples.byteswap()
        acc = 0.0
        for s in samples:
            acc += s * s
        total_sq += acc
        total_samples += len(samples)
        mean_sq = acc / len(samples)
        db = 20.0 * math.log10(math.sqrt(mean_sq)) if mean_sq > 1e-20 else -200.0
        rms_db.append(round(db, 3))
        remaining -= bucket_frames

overall_mean_sq = total_sq / total_samples
overall_rms_db = round(
    20.0 * math.log10(math.sqrt(overall_mean_sq)) if overall_mean_sq > 1e-20 else -200.0,
    3,
)

if mode == "update":
    payload = {
        "schemaVersion": 1,
        "file": "nasa424_music_48k.wav",
        "sampleRateHz": target_sr,
        "channels": target_ch,
        "frameCount": actual_frames,
        "bucketSeconds": 1.0,
        "toleranceDb": tol_db,
        "overallToleranceDb": overall_tol_db,
        "overallRmsDbfs": overall_rms_db,
        "rmsDbfsPerSecond": rms_db,
    }
    with open(env_path, "w", encoding="utf-8", newline="\n") as out:
        json.dump(payload, out, indent=2)
        out.write("\n")
    print(
        f"Updated RMS envelope ({len(rms_db)} buckets, overall={overall_rms_db:.3f} dBFS, "
        f"min={min(rms_db):.3f} dBFS, max={max(rms_db):.3f} dBFS): {env_path}"
    )
    sys.exit(0)

with open(env_path, "r", encoding="utf-8") as efh:
    env_data = json.load(efh)
    expected = env_data["rmsDbfsPerSecond"]
    expected_overall = float(env_data["overallRmsDbfs"])

if len(rms_db) != len(expected):
    raise RuntimeError(f"Envelope bucket count mismatch: actual={len(rms_db)}, expected={len(expected)}")

overall_diff = round(abs(overall_rms_db - expected_overall), 6)
if overall_diff > overall_tol_db:
    raise RuntimeError(
        f"Overall full-clip RMS mismatch: actual={overall_rms_db:.3f} dBFS, "
        f"expected={expected_overall:.3f} dBFS (diff={overall_diff:.3f} dB > {overall_tol_db} dB)"
    )

max_diff = 0.0
worst_sec = 0
diffs = []
for i, (a, e) in enumerate(zip(rms_db, expected)):
    diff = round(abs(a - e), 6)
    diffs.append((diff, i, a, e))
    if diff > max_diff:
        max_diff = diff
        worst_sec = i

if max_diff > tol_db:
    top = sorted(diffs, reverse=True)[:5]
    detail = "; ".join(f"s={i}: actual={a:.3f} expected={e:.3f} diff={d:.3f}" for d, i, a, e in top)
    raise RuntimeError(
        f"Envelope RMS mismatch (max diff {max_diff:.3f} dB > {tol_db} dB): {detail}"
    )

print(
    f"Verified WAV: {actual_frames} frames ({actual_frames / target_sr:.2f} s, {target_sr} Hz, {target_ch} ch float32); "
    f"overall RMS {overall_rms_db:.3f} dBFS (diff {overall_diff:.4f} dB <= {overall_tol_db} dB); "
    f"{len(rms_db)}/225 RMS buckets within +/-{tol_db} dB (max diff {max_diff:.4f} dB at s={worst_sec})"
)
PY
}

NEED_RENDER=0
if (( FORCE_RENDER == 1 || UPDATE_ENVELOPE == 1 )); then
    NEED_RENDER=1
elif [[ ! -f "$OUT_WAV" ]]; then
    NEED_RENDER=1
elif [[ -f "$ENVELOPE_PATH" ]]; then
    if ! check_wav verify >/dev/null 2>&1; then
        printf 'Existing %s failed verification; re-rendering...\n' "$OUT_WAV_NAME"
        NEED_RENDER=1
    fi
fi

if (( NEED_RENDER == 1 )); then
    if ! command -v ffmpeg >/dev/null 2>&1; then
        printf 'fetch-replay-fixture: required tool not found for rendering: ffmpeg\n' >&2
        exit 1
    fi

    read -r START_SAMPLE END_SAMPLE <<< "$("$PYTHON_BIN" - "$SPEECH_START" "$SPEECH_DUR" <<'PY' | tr -d '\r'
import sys
s0, dur = map(float, sys.argv[1:3])
start = int(round(s0 * 44100))
end = start + int(round(dur * 44100))
print(f"{start} {end}")
PY
)"
    printf 'Extracting speech excerpt (%s s + %s s, samples %s..%s) -> temporary clip...\n' \
        "$SPEECH_START" "$SPEECH_DUR" "$START_SAMPLE" "$END_SAMPLE"
    ffmpeg -hide_banner -loglevel error -y -i "$SPEECH_MP3" \
        -af "atrim=start_sample=${START_SAMPLE}:end_sample=${END_SAMPLE},asetpts=PTS-STARTPTS" \
        -c:a pcm_f32le "$TMP_CLIP"

    SPEECH_VOL="$(ffmpeg -hide_banner -i "$TMP_CLIP" -af volumedetect -f null - 2>&1 | tr -d '\r')"
    SPEECH_MAX="$(printf '%s\n' "$SPEECH_VOL" | awk '/max_volume:/ {print $(NF-1)}')"
    SPEECH_MEAN="$(printf '%s\n' "$SPEECH_VOL" | awk '/mean_volume:/ {print $(NF-1)}')"

    MUSIC_VOL="$(ffmpeg -hide_banner -i "$MUSIC_MP3" -af volumedetect -f null - 2>&1 | tr -d '\r')"
    MUSIC_MEAN="$(printf '%s\n' "$MUSIC_VOL" | awk '/mean_volume:/ {print $(NF-1)}')"

    read -r SGAIN MGAIN <<< "$("$PYTHON_BIN" - "$SPEECH_MAX" "$SPEECH_MEAN" "$MUSIC_MEAN" "$SPEECH_TARGET_PEAK" "$MUSIC_REL_DB" <<'PY' | tr -d '\r'
import sys
smax, smean, mmean, target_peak, music_rel = map(float, sys.argv[1:6])
sgain = target_peak - smax
mgain = (smean + sgain) + music_rel - mmean
print(f"{sgain:.4f} {mgain:.4f}")
PY
)"

    printf 'Rendering %s (speech gain %s dB, music gain %s dB, resampler=swr)...\n' \
        "$OUT_WAV_NAME" "$SGAIN" "$MGAIN"
    ffmpeg -hide_banner -loglevel error -y \
        -i "$TMP_CLIP" -stream_loop -1 -i "$MUSIC_MP3" \
        -filter_complex "[0:a]aresample=${TARGET_SR}:resampler=swr,asetpts=PTS-STARTPTS,volume=${SGAIN}dB[s];[1:a]aresample=${TARGET_SR}:resampler=swr,asetpts=PTS-STARTPTS,volume=${MGAIN}dB[m];[s][m]amix=inputs=2:duration=first:normalize=0,atrim=end_sample=${TARGET_FRAMES},asetpts=PTS-STARTPTS[o]" \
        -map "[o]" -ac "$TARGET_CH" -ar "$TARGET_SR" -c:a pcm_f32le "$TMP_OUT"

    rm -f -- "$TMP_CLIP"
    mv -f -- "$TMP_OUT" "$OUT_WAV"
fi

if (( UPDATE_ENVELOPE == 1 )); then
    check_wav update
fi

if (( VERIFY_ONLY == 1 || UPDATE_ENVELOPE == 0 )); then
    check_wav verify
fi

printf 'Replay fixture ready: %s\n' "$OUT_WAV"
