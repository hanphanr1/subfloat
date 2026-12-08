#!/usr/bin/env python3
"""
Regenerates src/SubFloat.Core/Asr/Data/common-english-prefixes.dat from
Alan Beale's Public Domain 12Dicts word list (2of12full.txt).

Provenance:
  - Source: Alan Beale's 12Dicts (Public Domain, http://wordlist.aspell.net/12dicts/)
  - File:   2of12full.txt (en-wl/wordlist mirror)
  - SHA256: 76dc8ed76ada4d4d0a67ffc2b81499a5c8a25f3f741df2f3a3d9bb438bf6eaf2

Selection & binary format:
  - Keeps lowercase ASCII alphabetic words (len >= 3) appearing in all 12 core
    American English dictionaries (col1 == 12 and col2 == 12).
  - Extracts unique sorted 24-bit folded FNV-1a hashes:
      h32 = fnv1a_32(word.encode("ascii"))
      h24 = (h32 ^ (h32 >> 24)) & 0xFFFFFF
    for:
      1) 5-letter prefixes of words with len >= 5 (prefix5)
      2) exact 3- and 4-letter words (short34)
  - Binary layout (strictly <= 25 KiB):
      [0..4)  uint32 LE: len(prefix5)
      [4..8)  uint32 LE: len(short34)
      [8..)   3-byte LE entries for prefix5, followed by 3-byte LE entries for short34
"""

from __future__ import annotations

import argparse
import hashlib
import os
import struct
import sys
import urllib.request
from pathlib import Path

SOURCE_URL = "https://raw.githubusercontent.com/en-wl/wordlist/master/alt12dicts/2of12full.txt"
EXPECTED_SHA256 = "76dc8ed76ada4d4d0a67ffc2b81499a5c8a25f3f741df2f3a3d9bb438bf6eaf2"
MAX_OUTPUT_BYTES = 25 * 1024


def fnv1a_24(text: str) -> int:
    h = 2166136261
    for b in text.encode("ascii"):
        h = ((h ^ b) * 16777619) & 0xFFFFFFFF
    return (h ^ (h >> 24)) & 0xFFFFFF


def load_source_bytes(input_path: Path | None) -> bytes:
    if input_path is not None:
        raw = input_path.read_bytes()
    else:
        with urllib.request.urlopen(SOURCE_URL, timeout=30) as resp:
            raw = resp.read()

    actual = hashlib.sha256(raw).hexdigest()
    if actual != EXPECTED_SHA256:
        raise ValueError(
            f"SHA-256 mismatch for 2of12full.txt: expected {EXPECTED_SHA256}, got {actual}"
        )
    return raw


def build_table(raw: bytes) -> tuple[bytes, int, int, int]:
    prefix5: set[int] = set()
    short34: set[int] = set()
    word_count = 0

    for line in raw.decode("ascii").splitlines():
        parts = line.split()
        if len(parts) < 6:
            continue
        if parts[0].rstrip(":") != "12" or parts[1] != "12":
            continue
        word = parts[5]
        if len(word) < 3 or not (word.isascii() and word.isalpha() and word.islower()):
            continue
        word_count += 1
        if len(word) >= 5:
            prefix5.add(fnv1a_24(word[:5]))
        else:
            short34.add(fnv1a_24(word))

    if word_count < 10_000:
        raise ValueError(f"Unexpectedly few core words parsed ({word_count}); check input format")

    p5_sorted = sorted(prefix5)
    s34_sorted = sorted(short34)

    buf = bytearray(struct.pack("<II", len(p5_sorted), len(s34_sorted)))
    for h in p5_sorted:
        buf.extend((h & 0xFF, (h >> 8) & 0xFF, (h >> 16) & 0xFF))
    for h in s34_sorted:
        buf.extend((h & 0xFF, (h >> 8) & 0xFF, (h >> 16) & 0xFF))

    if len(buf) > MAX_OUTPUT_BYTES:
        raise ValueError(
            f"Output size {len(buf)} bytes exceeds {MAX_OUTPUT_BYTES}-byte budget"
        )

    return bytes(buf), word_count, len(p5_sorted), len(s34_sorted)


def main() -> int:
    repo_root = Path(__file__).resolve().parents[2]
    default_out = repo_root / "src" / "SubFloat.Core" / "Asr" / "Data" / "common-english-prefixes.dat"

    parser = argparse.ArgumentParser(description="Generate common-english-prefixes.dat")
    parser.add_argument("--input", type=Path, default=None, help="Local path to 2of12full.txt")
    parser.add_argument("--output", type=Path, default=default_out, help="Destination .dat path")
    args = parser.parse_args()

    raw = load_source_bytes(args.input)
    payload, words, p5_count, s34_count = build_table(raw)

    args.output.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = args.output.with_suffix(args.output.suffix + ".tmp")
    tmp_path.write_bytes(payload)
    os.replace(tmp_path, args.output)

    print(
        f"Wrote {args.output}: {len(payload)} bytes "
        f"({words} core words -> {p5_count} prefix5 + {s34_count} short34, "
        f"sha256={hashlib.sha256(payload).hexdigest()})"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
