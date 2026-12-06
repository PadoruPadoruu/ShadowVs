#!/usr/bin/env python3
"""
Split large Shadowbus localization files (chs.json / cht.json) into
Git- and sandbox-friendly JSON chunks with SHA-256 manifest verification.

Each input file has the Shadowbus CnTextOverrides schema:
    { "<table_name>": { "<key>": "<value>", ... }, ... }

Output layout (example for language "chs"):
    <output_dir>/chs/
        manifest.json
        <small_table>.json                -> { "<table_name>": { ... } }
        <large_table>.part001.json        -> { "<table_name>": { ... } }
        <large_table>.part002.json        -> { "<table_name>": { ... } }

Usage:
    python3 _tools/split_text_json.py --input-dir Resources/text --output-dir Resources/text --max-kb 512 --verify
    python3 _tools/split_text_json.py --file Resources/text/chs.json --output-dir Resources/text/chs --max-kb 512
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Tuple


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def canonical_json_bytes(obj: Dict[str, Dict[str, str]]) -> bytes:
    """Deterministic UTF-8 JSON bytes used for cross-platform round-trip verification."""
    text = json.dumps(obj, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    return text.encode("utf-8")


def dump_pretty_bytes(obj: object) -> bytes:
    text = json.dumps(obj, ensure_ascii=False, indent=2, sort_keys=True) + "\n"
    return text.encode("utf-8")


def sanitize_filename(name: str) -> str:
    safe = "".join(c if (c.isalnum() or c in ("-", "_", ".")) else "_" for c in name)
    return safe or "unnamed_table"


def split_table_entries(
    table_name: str,
    entries: Dict[str, str],
    max_bytes: int,
) -> List[Dict[str, str]]:
    """
    Split a single table's key/value dictionary into ordered slices so each
    serialized chunk `{ table_name: slice }` stays <= max_bytes (except if a
    single key/value entry alone exceeds max_bytes, which is placed alone).
    """
    full_bytes = dump_pretty_bytes({table_name: entries})
    if len(full_bytes) <= max_bytes or len(entries) <= 1:
        return [entries]

    sorted_keys = sorted(entries.keys())
    chunks: List[Dict[str, str]] = []
    current: Dict[str, str] = {}

    # Base wrapper overhead for `{\n  "<table_name>": {\n  }\n}\n`
    wrapper_overhead = len(dump_pretty_bytes({table_name: {}}))
    current_size = wrapper_overhead

    for key in sorted_keys:
        value = entries[key]
        # Estimate entry size with indentation + comma + newline
        pair_bytes = len(
            json.dumps({key: value}, ensure_ascii=False, indent=2).encode("utf-8")
        )
        # Subtract outer `{}` (4 bytes) and add indent + comma safety margin (+8 bytes)
        est_add = max(1, pair_bytes - 4) + 8

        if current and (current_size + est_add > max_bytes):
            # Confirm exact serialized size before splitting
            if len(dump_pretty_bytes({table_name: current})) + est_add > max_bytes:
                chunks.append(current)
                current = {}
                current_size = wrapper_overhead

        current[key] = value
        current_size += est_add

    if current:
        chunks.append(current)

    return chunks


def split_language_file(
    input_file: Path,
    output_lang_dir: Path,
    language: str,
    max_kb: int,
    clean: bool,
    verify: bool,
) -> Tuple[int, int, int]:
    if not input_file.is_file():
        raise FileNotFoundError(f"Input file not found: {input_file}")

    raw_text = input_file.read_text(encoding="utf-8-sig")
    data = json.loads(raw_text)
    if not isinstance(data, dict):
        raise ValueError(f"Expected top-level JSON object in {input_file}")

    normalized: Dict[str, Dict[str, str]] = {}
    for table_name, table_val in data.items():
        if not isinstance(table_val, dict):
            raise ValueError(
                f"Expected object for table '{table_name}' in {input_file}, got {type(table_val).__name__}"
            )
        normalized[str(table_name)] = {str(k): str(v) for k, v in table_val.items()}

    max_bytes = max(16 * 1024, max_kb * 1024)
    output_lang_dir.mkdir(parents=True, exist_ok=True)

    if clean:
        for old_file in output_lang_dir.glob("*.json"):
            old_file.unlink()

    manifest_chunks = []
    total_entries = 0

    for table_name in sorted(normalized.keys()):
        entries = normalized[table_name]
        total_entries += len(entries)
        slices = split_table_entries(table_name, entries, max_bytes)
        safe_table = sanitize_filename(table_name)

        for idx, part in enumerate(slices, start=1):
            if len(slices) == 1:
                filename = f"{safe_table}.json"
            else:
                filename = f"{safe_table}.part{idx:03d}.json"

            payload = dump_pretty_bytes({table_name: part})
            chunk_path = output_lang_dir / filename
            chunk_path.write_bytes(payload)

            manifest_chunks.append(
                {
                    "file": filename,
                    "table": table_name,
                    "part": idx,
                    "parts_total": len(slices),
                    "entries": len(part),
                    "bytes": len(payload),
                    "sha256": sha256_bytes(payload),
                }
            )

    canonical_hash = sha256_bytes(canonical_json_bytes(normalized))
    manifest = {
        "format_version": 1,
        "language": language,
        "source_filename": input_file.name,
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        "max_chunk_kb": max_kb,
        "table_count": len(normalized),
        "entry_count": total_entries,
        "chunk_count": len(manifest_chunks),
        "canonical_sha256": canonical_hash,
        "chunks": manifest_chunks,
    }

    manifest_path = output_lang_dir / "manifest.json"
    manifest_path.write_bytes(dump_pretty_bytes(manifest))

    if verify:
        reconstructed: Dict[str, Dict[str, str]] = {}
        for item in manifest_chunks:
            chunk_path = output_lang_dir / item["file"]
            raw = chunk_path.read_bytes()
            if sha256_bytes(raw) != item["sha256"]:
                raise RuntimeError(f"Checksum mismatch on written chunk {chunk_path}")
            parsed = json.loads(raw.decode("utf-8"))
            for tbl, kv in parsed.items():
                reconstructed.setdefault(tbl, {}).update(kv)

        re_hash = sha256_bytes(canonical_json_bytes(reconstructed))
        if re_hash != canonical_hash:
            raise RuntimeError(
                f"Round-trip verification FAILED for {language}: expected {canonical_hash}, got {re_hash}"
            )

    return len(normalized), total_entries, len(manifest_chunks)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Split large Shadowbus chs.json / cht.json files into Git/sandbox-friendly chunks."
    )
    parser.add_argument(
        "--file",
        type=Path,
        help="Single monolithic JSON file to split (e.g. Resources/text/chs.json).",
    )
    parser.add_argument(
        "--input-dir",
        type=Path,
        default=Path("Resources/text"),
        help="Directory containing chs.json and/or cht.json (default: Resources/text).",
    )
    parser.add_argument(
        "--output-dir",
        type=Path,
        default=Path("Resources/text"),
        help="Base directory where <lang>/ chunk folders will be written (default: Resources/text).",
    )
    parser.add_argument(
        "--languages",
        nargs="+",
        default=["chs", "cht"],
        help="Language stems to split when using --input-dir (default: chs cht).",
    )
    parser.add_argument(
        "--max-kb",
        type=int,
        default=512,
        help="Maximum target size per chunk file in KB (default: 512).",
    )
    parser.add_argument(
        "--no-clean",
        action="store_true",
        help="Do not delete existing *.json files in the target chunk folder before writing.",
    )
    parser.add_argument(
        "--verify",
        action="store_true",
        default=True,
        help="Verify lossless round-trip SHA-256 after splitting (default: True).",
    )
    args = parser.parse_args()

    targets: List[Tuple[str, Path, Path]] = []
    if args.file:
        lang = args.file.stem
        out_dir = args.output_dir
        if out_dir.name.lower() != lang.lower():
            out_dir = out_dir / lang
        targets.append((lang, args.file, out_dir))
    else:
        for lang in args.languages:
            src = args.input_dir / f"{lang}.json"
            if src.is_file():
                targets.append((lang, src, args.output_dir / lang))
            else:
                print(f"[skip] Not found: {src}")

    if not targets:
        print(
            "Error: no input files found. Specify --file <path/to/chs.json> or --input-dir <dir>.",
            file=sys.stderr,
        )
        return 1

    for lang, src, dst in targets:
        tables, entries, chunks = split_language_file(
            input_file=src,
            output_lang_dir=dst,
            language=lang,
            max_kb=args.max_kb,
            clean=not args.no_clean,
            verify=args.verify,
        )
        size_mb = src.stat().st_size / (1024 * 1024)
        print(
            f"[ok] Split {src} ({size_mb:.2f} MB) -> {dst}/ "
            f"({tables} tables, {entries} entries, {chunks} chunk files, <= {args.max_kb} KB target, SHA-256 verified)"
        )

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
