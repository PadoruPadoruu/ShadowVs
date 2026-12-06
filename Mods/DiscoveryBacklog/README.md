# DiscoveryBacklog (`v1.0.0 / 2.8.1`)

When exploring Shadowverse offline, any unhandled or failing `NetworkTask` is automatically classified, logged to `BepInEx/LogOutput.log`, and saved here so we can construct offline/custom-server handlers without losing request details.

## Generated Files

- `backlog.json` — Deduplicated master index of every discovered query (`task_name`, `full_type`, `domain`, `classification`, `url`, `hit_count`, `scenes`, `expected_parse_keys`, `sample_requests`, `last_error`, `stub_file`).
- `events.jsonl` — Append-only chronological timeline of every discovery hit.
- `tasks/<TaskName>.json` — Auto-generated scaffold stub pre-populated with valid `data_headers` and placeholder keys extracted from `Parse()` IL at runtime. Existing stub files are never overwritten.

## Classifications in `BepInEx/LogOutput.log`

Search `BepInEx/LogOutput.log` for `[Discovery]`:

- `[Discovery][NEW_QUERY]` — Unhandled `NetworkTask` not yet implemented in `OnlineTaskRouter`, `BossRushOfflineData`, `Offline/*`, or `Mods/OfflinizedTasks/`.
- `[Discovery][OFFLINE_PARSE_ERROR]` — Existing offline JSON/provider threw an exception during `Parse()` (e.g., missing JSON key).
- `[Discovery][BOSSRUSH_ERROR]` — Boss Rush task failed during response synthesis or parsing.
- `[Discovery][ONLINE_TASK_FAILURE]` — Online fallback failed (when `InterceptUnhandledOffline = false`).

## Config (`BepInEx/config/08c8e386-a794-442f-a98c-aec65a183898.cfg`)

```ini
[Discovery]
Enabled = true
InterceptUnhandledOffline = true
UnlockMenusForDiscovery = false
```

Set `UnlockMenusForDiscovery = true` to temporarily unhide/undim Guild, Ranked, Free Match, Missions, Gifts, Battle Pass, Shop, and TimeSlip menus so you can click them and harvest their `NetworkTask` queries into this backlog.

## Quick Prototype Workflow

1. Click an unimplemented feature in-game.
2. Open `Mods/DiscoveryBacklog/tasks/<TaskName>.json` and check `backlog.json` for `expected_parse_keys` and `sample_requests`.
3. Fill in realistic values under `"data"` and copy the file to `Mods/OfflinizedTasks/<TaskName>.json`.
4. Re-trigger the feature in-game — `FakeConnect` picks up `Mods/OfflinizedTasks/<TaskName>.json` automatically without restarting or recompiling!
