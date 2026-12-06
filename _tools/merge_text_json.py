#!/usr/bin/env python3
"""
Merge split Shadowbus localization chunks (<dir>/<lang>/*.json) back into
monolithic <output_dir>/<lang>.json files (chs.json / cht.json), with
optional SHA-256 manifest verification and game launch.

Usage:
    python3 _tools/merge_text_json.py --chunks-dir Resources/text --output-dir Resources/text
    python3 _tools/merge_text_json.py --chunks-dir Resources/text --verify-only
    python3 _tools/merge_text_json.py --chunks-dir Resources/text --output-dir Resources/text --launch Shadowverse.exe
"""

from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
import sys
from pathlib import Path
from typing import Dict, List, Optional, Tuple


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def canonical_json_bytes(obj: Dict[str, Dict[str, str]]) -> bytes:
    text = json.dumps(obj, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    return text.encode("utf-8")


def merge_language_dir(
    lang_dir: Path,
    output_file: Path,
    verify_only: bool = False,
    compact: bool = True,
) -> Tuple[int, int, int]:
    if not lang_dir.is_dir():
        raise FileNotFoundError(f"Chunk directory not found: {lang_dir}")

    manifest_path = lang_dir / "manifest.json"
    manifest: Optional[dict] = None
    chunk_files: List[Path] = []

    if manifest_path.is_file():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
        for item in manifest.get("chunks", []):
            p = lang_dir / item["file"]
            if not p.is_file():
                raise FileNotFoundError(f"Missing chunk listed in manifest: {p}")
            raw = p.read_bytes()
            expected_sha = item.get("sha256")
            if expected_sha and sha256_bytes(raw) != expected_sha:
                raise RuntimeError(
                    f"Checksum mismatch for {p}: expected {expected_sha}, got {sha256_bytes(raw)}"
                )
            chunk_files.append(p)
    else:
        chunk_files = sorted(
            p for p in lang_dir.glob("*.json") if p.name.lower() != "manifest.json"
        )

    if not chunk_files:
        raise FileNotFoundError(f"No chunk *.json files found in {lang_dir}")

    merged: Dict[str, Dict[str, str]] = {}
    for chunk_path in chunk_files:
        parsed = json.loads(chunk_path.read_text(encoding="utf-8-sig"))
        if not isinstance(parsed, dict):
            raise ValueError(f"Chunk {chunk_path} is not a JSON object.")
        for table_name, table_entries in parsed.items():
            if not isinstance(table_entries, dict):
                raise ValueError(
                    f"Table '{table_name}' in {chunk_path} is not a JSON object."
                )
            target = merged.setdefault(str(table_name), {})
            for k, v in table_entries.items():
                target[str(k)] = str(v)

    total_entries = sum(len(v) for v in merged.values())

    if manifest is not None:
        expected_hash = manifest.get("canonical_sha256")
        if expected_hash:
            actual_hash = sha256_bytes(canonical_json_bytes(merged))
            if actual_hash != expected_hash:
                raise RuntimeError(
                    f"Merged canonical SHA-256 mismatch for {lang_dir.name}: "
                    f"expected {expected_hash}, got {actual_hash}"
                )

    if not verify_only:
        output_file.parent.mkdir(parents=True, exist_ok=True)
        if compact:
            text = json.dumps(merged, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
        else:
            text = json.dumps(merged, ensure_ascii=False, indent=2, sort_keys=True) + "\n"
        output_file.write_text(text, encoding="utf-8")

    return len(merged), total_entries, len(chunk_files)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Merge split Shadowbus text JSON chunks back into chs.json / cht.json."
    )
    parser.add_argument(
        "--chunks-dir",
        type=Path,
        default=Path("Resources/text"),
        help="Directory containing <lang>/ chunk subfolders (default: Resources/text).",
    )
    parser.add_argument(
        "--output-dir",
        type=Path,
        default=None,
        help="Destination directory for merged <lang>.json files (default: same as --chunks-dir).",
    )
    parser.add_argument(
        "--languages",
        nargs="+",
        default=["chs", "cht"],
        help="Language folder names to merge (default: chs cht).",
    )
    parser.add_argument(
        "--pretty",
        action="store_true",
        help="Write indented JSON instead of compact JSON (compact loads faster in Unity).",
    )
    parser.add_argument(
        "--verify-only",
        action="store_true",
        help="Validate chunks and manifest SHA-256 without writing output files.",
    )
    parser.add_argument(
        "--launch",
        type=Path,
        default=None,
        help="Optional path to Shadowverse.exe (or start script) to run after merging.",
    )
    args = parser.parse_args()

    out_dir = args.output_dir if args.output_dir is not None else args.chunks_dir
    merged_any = False

    for lang in args.languages:
        lang_dir = args.chunks_dir / lang
        if not lang_dir.is_dir():
            print(f"[skip] Chunk directory not found: {lang_dir}")
            continue

        out_file = out_dir / f"{lang}.json"
        tables, entries, chunks = merge_language_dir(
            lang_dir=lang_dir,
            output_file=out_file,
            verify_only=args.verify_only,
            compact=not args.pretty,
        )
        merged_any = True
        if args.verify_only:
            print(
                f"[verified] {lang_dir}/ ({chunks} chunks -> {tables} tables, {entries} entries, SHA-256 OK)"
            )
        else:
            size_mb = out_file.stat().st_size / (1024 * 1024)
            print(
                f"[ok] Merged {lang_dir}/ ({chunks} chunks) -> {out_file} "
                f"({size_mb:.2f} MB, {tables} tables, {entries} entries, SHA-256 OK)"
            )

    if not merged_any:
        print(
            f"Error: no language chunk folders found under {args.chunks_dir} for {args.languages}.",
            file=sys.stderr,
        )
        return 1

    if args.launch and not args.verify_only:
        if not args.launch.exists():
            print(f"Error: launch target not found: {args.launch}", file=sys.stderr)
            return 1
        print(f"[launch] Starting {args.launch} ...")
        subprocess.Popen([str(args.launch)], cwd=str(args.launch.parent))

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
