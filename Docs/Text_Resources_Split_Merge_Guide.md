# Localization Text Split & Merge Procedure (`chs.json` / `cht.json`)

Shadowbus loads Chinese localization overrides from `<ResourceRoot>/text/chs.json` (Simplified Chinese) and `<ResourceRoot>/text/cht.json` (Traditional Chinese) via `UI/CnTextOverrides.cs`. Each monolithic file combines ~50–80 game text tables (`{ "table_name": { "key": "value" } }`) and can grow to several megabytes, which exceeds sandbox / Git / editor file-size limits.

This guide records the standard procedure to:
1. **Split** `chs.json` and `cht.json` into small, deterministic, SHA-256-verified JSON chunks for Git and sandbox environments.
2. **Merge** those chunks back into `chs.json` / `cht.json` and start the game after cloning the repository.

---

## Directory Layout

```text
Resources/
└─ text/
   ├─ chs/                        # Committed to Git (all files <= 512 KB by default)
   │  ├─ manifest.json            # Chunk list + per-chunk & canonical merged SHA-256
   │  ├─ titletext.json           # Small table: { "titletext": { ... } }
   │  ├─ cardtext.part001.json    # Large table auto-sharded across numbered parts
   │  └─ cardtext.part002.json
   ├─ cht/
   │  ├─ manifest.json
   │  └─ ...
   ├─ chs.json                    # Generated locally by merge script (ignored by Git)
   └─ cht.json                    # Generated locally by merge script (ignored by Git)
```

Every chunk file preserves the exact same top-level JSON schema (`{ "<table_name>": { "<key>": "<value>" } }`) as the monolithic file.

> **Automatic Runtime Fallback:** Starting from `v1.0.0 (2.8.1)`, `UI/CnTextOverrides.cs` checks for `<ResourceRoot>/text/<lang>.json` first. If it has not been merged yet, the plugin automatically loads and merges `<ResourceRoot>/text/<lang>/*.json` in memory. Merging into monolithic `chs.json` / `cht.json` is still recommended for faster game startup and compatibility with external tools.

---

## Part 1: Maintainer Procedure — Initial Split & Git Commit

Run this once on the machine that holds the original large `chs.json` and `cht.json`.

### Step 1: Split Both Files Into Size-Bounded Chunks

From the repository root, run `_tools/split_text_json.py`:

```bash
# Default: reads Resources/text/{chs,cht}.json and writes Resources/text/{chs,cht}/*.json (<= 512 KB each)
python3 _tools/split_text_json.py \
  --input-dir "Resources/text" \
  --output-dir "Resources/text" \
  --max-kb 512 \
  --verify
```

If your `Resources` folder sits outside the repo (for example `D:\Games\Shadowbus\Resources\text`):

```powershell
python _tools\split_text_json.py `
  --input-dir "D:\Games\Shadowbus\Resources\text" `
  --output-dir "Resources\text" `
  --max-kb 512 `
  --verify
```

To split a single file or tighten the chunk ceiling (for example `256 KB` for stricter sandbox/tool limits):

```bash
python3 _tools/split_text_json.py \
  --file "Resources/text/chs.json" \
  --output-dir "Resources/text/chs" \
  --max-kb 256 \
  --verify
```

What the script does automatically:
- Splits by top-level table name (`cardnametext`, `cardtext`, `commontext`, etc.).
- Automatically shards any individual table larger than `--max-kb` into sorted `.part001.json`, `.part002.json`, ... files.
- Writes `manifest.json` containing every chunk's entry count, byte size, SHA-256 digest, and the overall `canonical_sha256` of the entire dataset.
- Re-reads all written chunks immediately (`--verify`) to guarantee **100% lossless round-trip integrity**.

### Step 2: Verify Chunks Without Writing Output

```bash
python3 _tools/merge_text_json.py --chunks-dir "Resources/text" --verify-only
```

Expected output:
```text
[verified] Resources/text/chs/ (N chunks -> 81 tables, X entries, SHA-256 OK)
[verified] Resources/text/cht/ (N chunks -> 81 tables, Y entries, SHA-256 OK)
```

### Step 3: Commit Only the Split Chunks (Not the Huge Raw Files)

Ensure `.gitignore` ignores the generated monolithic files (`Resources/text/chs.json` and `Resources/text/cht.json`) while allowing the chunk folders (`Resources/text/chs/` and `Resources/text/cht/`):

```bash
git add Resources/text/chs/ Resources/text/cht/
git status   # Confirm chs.json and cht.json are NOT staged
git commit -m "data(text): split chs.json and cht.json into verified chunks"
```

---

## Part 2: User Procedure — Clone, Merge & Start Game

When another user clones the repository from Git, they have three easy ways to reconstruct `chs.json` / `cht.json` and start the game.

### Option A: One-Click Windows Script (Recommended — No Python Required)

Double-click `_tools\merge_and_start.bat`, or run it from PowerShell / Command Prompt:

```powershell
# Default (uses <RepoRoot>\Resources\text and auto-detects Shadowverse.exe):
_tools\merge_and_start.bat

# Explicit paths:
_tools\merge_and_start.bat "Resources\text" "C:\Path\To\Shadowverse\Resources\text" "C:\Path\To\Shadowverse\Shadowverse.exe"
```

`_tools\merge_and_start.bat` automatically:
1. Uses `python` + `_tools/merge_text_json.py` if Python 3 is in `PATH`.
2. Falls back to built-in Windows PowerShell (`_tools/merge_text_json.ps1`) if Python is not installed.
3. Validates every chunk's SHA-256 against `manifest.json`.
4. Writes compact UTF-8 `chs.json` and `cht.json` into the target `Resources\text\` directory.
5. Starts `Shadowverse.exe` if found (or provided as the 3rd argument).

### Option B: Python CLI (Cross-Platform)

```bash
# Merge into Resources/text/chs.json and Resources/text/cht.json
python3 _tools/merge_text_json.py \
  --chunks-dir "Resources/text" \
  --output-dir "Resources/text"

# Merge directly into your game's external Resources folder and launch the game
python _tools\merge_text_json.py `
  --chunks-dir "Resources\text" `
  --output-dir "D:\Games\Shadowbus\Resources\text" `
  --launch "D:\Games\Shadowbus\Shadowverse\Shadowverse.exe"
```

Useful flags:
- `--verify-only` — Verify all chunk hashes and canonical merged hash without writing files.
- `--pretty` — Output indented JSON instead of compact JSON (compact is default because Unity parses it faster).
- `--languages chs` — Merge only one language.

### Option C: PowerShell Direct (Windows, Zero Dependencies)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File _tools\merge_text_json.ps1 `
  -ChunksDir "Resources\text" `
  -OutputDir "D:\Games\Shadowbus\Resources\text" `
  -Launch "D:\Games\Shadowbus\Shadowverse\Shadowverse.exe"
```

---

## Part 3: Editing Text Chunks Safely

If you edit a translation entry inside `Resources/text/chs/<table>.json`:

1. Re-merge to test locally (skip manifest hash mismatch during manual edits by regenerating `manifest.json` afterward, or temporarily removing `manifest.json` while iterating).
2. Re-run the split/manifest refresh so `manifest.json` stays accurate for other users:
   ```bash
   # Merge your edited chunks (without stale manifest check) -> re-split with fresh manifest
   rm Resources/text/chs/manifest.json
   python3 _tools/merge_text_json.py --chunks-dir Resources/text --languages chs
   python3 _tools/split_text_json.py --file Resources/text/chs.json --output-dir Resources/text/chs --max-kb 512 --verify
   ```

---

## Troubleshooting

- **Checksum mismatch on merge:** Re-pull the chunk directory (`git checkout -- Resources/text/chs Resources/text/cht`) or check if Git converted line endings (`CRLF` vs `LF`). Setting `*.json text eol=lf` in `.gitattributes` keeps chunk SHA-256 hashes identical across Windows, macOS, and Linux.
- **Game does not pick up merged text:** Confirm your `<ResourceRoot>` path in `BepInEx/LogOutput.log` (`[ResourceRoot]`), and verify `chs.json` / `cht.json` (or `chs/` / `cht/`) sits directly inside `<ResourceRoot>/text/`.
- **Single entry still large:** Lower `--max-kb` (for example `--max-kb 256`) when running `_tools/split_text_json.py`.
