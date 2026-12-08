#!/usr/bin/env python3
"""Reproducible export of the `opus-mt-tc-big-en-vi` CTranslate2 int8 translation pack.

Source: Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav (Apache-2.0, University of Helsinki / EU HPLT),
downloaded at a pinned Hugging Face commit straight from the upstream repository (never a third-party repack).
The model is a multilingual transformer-big Marian model; Vietnamese output is selected with the source prefix token
`>>vie<<`, which the SubFloat native shim prepends (sf_ct2_translate_options.target_lang_token).

The vocabulary is kept UNPRUNED: every target piece stays reachable, so no `<unk>` risk on rare Vietnamese words.

Output (in --out):
    opus-mt-tc-big-en-vi/{config.json, model.bin, shared_vocabulary.json, source.spm, target.spm}
    MANIFEST.json  (upstream repo + commit, tool versions, bytes and SHA-256 of every pack file)

Usage:
    python tools/scripts/export-opus-mt-tc-big-en-vi.py --out DIR [--work-dir DIR] [--keep-download]

Requires ctranslate2==4.9.2 (the version subfloat_ct2 is built from), transformers, torch (CPU), sentencepiece,
safetensors and huggingface_hub. The download (~0.95 GB safetensors) goes to --work-dir and is deleted afterwards
unless --keep-download is passed.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
import tempfile
from pathlib import Path

UPSTREAM_REPO = "Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav"
UPSTREAM_COMMIT = "aec137963e3ab577a43692b5f0ebbefa285898c3"
UPSTREAM_LICENSE = "apache-2.0"
CTRANSLATE2_VERSION = "4.9.2"
PACK_ID = "opus-mt-tc-big-en-vi"
LANGUAGE_TOKEN = ">>vie<<"
PACK_FILES = ("config.json", "model.bin", "shared_vocabulary.json", "source.spm", "target.spm")
DOWNLOAD_PATTERNS = [
    "config.json",
    "generation_config.json",
    "model.safetensors",
    "source.spm",
    "target.spm",
    "special_tokens_map.json",
    "tokenizer_config.json",
    "vocab.json",
    "README.md",
]


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def download(work_dir: Path) -> Path:
    from huggingface_hub import HfApi, snapshot_download

    info = HfApi().model_info(UPSTREAM_REPO, revision=UPSTREAM_COMMIT)
    if info.sha != UPSTREAM_COMMIT:
        raise SystemExit(f"upstream resolved to {info.sha}, expected {UPSTREAM_COMMIT}")
    licence = (info.card_data or {}).get("license") if info.card_data is not None else None
    if licence != UPSTREAM_LICENSE:
        raise SystemExit(f"upstream licence is {licence!r}, expected {UPSTREAM_LICENSE!r}")

    target = work_dir / "upstream"
    snapshot_download(
        UPSTREAM_REPO,
        revision=UPSTREAM_COMMIT,
        allow_patterns=DOWNLOAD_PATTERNS,
        local_dir=target,
        cache_dir=work_dir / "hf-cache",
    )
    return target


def convert(upstream: Path, pack_dir: Path) -> None:
    import ctranslate2
    from ctranslate2.converters import TransformersConverter

    if ctranslate2.__version__ != CTRANSLATE2_VERSION:
        raise SystemExit(f"ctranslate2 {ctranslate2.__version__} found, {CTRANSLATE2_VERSION} required")

    if pack_dir.exists():
        shutil.rmtree(pack_dir)
    converter = TransformersConverter(str(upstream), low_cpu_mem_usage=True)
    converter.convert(str(pack_dir), quantization="int8", force=True)
    for name in ("source.spm", "target.spm"):
        shutil.copyfile(upstream / name, pack_dir / name)


def verify(pack_dir: Path) -> int:
    import sentencepiece

    names = sorted(p.name for p in pack_dir.iterdir())
    if names != sorted(PACK_FILES):
        raise SystemExit(f"unexpected pack files: {names}")

    vocabulary = json.loads((pack_dir / "shared_vocabulary.json").read_text(encoding="utf-8"))
    if LANGUAGE_TOKEN not in vocabulary:
        raise SystemExit(f"{LANGUAGE_TOKEN} is missing from the shared vocabulary")
    token_id = vocabulary.index(LANGUAGE_TOKEN)

    source = sentencepiece.SentencePieceProcessor(model_file=str(pack_dir / "source.spm"))
    pieces = source.encode("Hello world.", out_type=str)
    if not pieces or any(piece not in vocabulary for piece in pieces):
        raise SystemExit("source.spm pieces are not covered by the shared vocabulary")
    return token_id


def smoke(pack_dir: Path) -> str:
    import ctranslate2
    import sentencepiece

    source = sentencepiece.SentencePieceProcessor(model_file=str(pack_dir / "source.spm"))
    target = sentencepiece.SentencePieceProcessor(model_file=str(pack_dir / "target.spm"))
    translator = ctranslate2.Translator(str(pack_dir), device="cpu", compute_type="int8", intra_threads=2)
    tokens = [LANGUAGE_TOKEN] + source.encode("The container image is under fifty megabytes.", out_type=str) + ["</s>"]
    result = translator.translate_batch([tokens], beam_size=1, max_decoding_length=64)
    del translator
    return target.decode(result[0].hypotheses[0])


def write_manifest(out_dir: Path, pack_dir: Path, token_id: int) -> dict:
    import ctranslate2
    import sentencepiece
    import torch
    import transformers

    manifest = {
        PACK_ID: {
            "repo": UPSTREAM_REPO,
            "revision": UPSTREAM_COMMIT,
            "licence": "Apache-2.0",
            "attribution": "Helsinki-NLP OPUS-MT tc-bible-big deu+eng+fra+por+spa -> aav (Apache-2.0), "
            "Language Technology Research Group at the University of Helsinki and the EU HPLT project",
            "languageToken": LANGUAGE_TOKEN,
            "languageTokenId": token_id,
            "vocabulary": "unpruned",
            "ctranslate2": ctranslate2.__version__,
            "transformers": transformers.__version__,
            "torch": torch.__version__,
            "sentencepiece": sentencepiece.__version__,
            "quantization": "int8",
            "files": {
                name: {"bytes": (pack_dir / name).stat().st_size, "sha256": sha256(pack_dir / name)}
                for name in PACK_FILES
            },
        }
    }
    (out_dir / "MANIFEST.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return manifest


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, required=True, help="directory that receives the pack and MANIFEST.json")
    parser.add_argument("--work-dir", type=Path, help="scratch directory for the upstream download")
    parser.add_argument("--keep-download", action="store_true", help="keep the upstream download after converting")
    args = parser.parse_args()

    out_dir = args.out.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    work_dir = (args.work_dir or Path(tempfile.mkdtemp(prefix="tc-big-export-"))).resolve()
    work_dir.mkdir(parents=True, exist_ok=True)
    pack_dir = out_dir / PACK_ID
    try:
        upstream = download(work_dir)
        convert(upstream, pack_dir)
    finally:
        if not args.keep_download:
            shutil.rmtree(work_dir, ignore_errors=True)

    token_id = verify(pack_dir)
    print(f"smoke: {smoke(pack_dir)}")
    manifest = write_manifest(out_dir, pack_dir, token_id)
    json.dump(manifest, sys.stdout, indent=2)
    print()
    return 0


if __name__ == "__main__":
    sys.exit(main())
