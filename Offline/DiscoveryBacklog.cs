using BepInEx;
using Cute;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine.SceneManagement;

namespace Shadowbus
{
    public enum DiscoveryQueryClassification
    {
        NEW_QUERY,
        OFFLINE_PARSE_ERROR,
        BOSSRUSH_ERROR,
        ONLINE_TASK_FAILURE
    }

    /// <summary>
    /// Classifies unhandled or failing Shadowverse <see cref="NetworkTask"/> queries at runtime
    /// and persists a structured backlog under <c>Mods/DiscoveryBacklog/</c> so new EoS features
    /// (Grand Prix, Guild, Ranked, Open 6, etc.) can be discovered while exploring the game and
    /// later implemented offline or via custom servers.
    /// </summary>
    public static class DiscoveryBacklog
    {
        private const int MaxSampleRequestsPerTask = 5;
        private const int MaxSerializedParamChars = 4096;

        private static readonly object Sync = new object();
        private static readonly JsonSerializerSettings SafeJsonSettings = new JsonSerializerSettings
        {
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            NullValueHandling = NullValueHandling.Include,
            Error = (_, args) => { args.ErrorContext.Handled = true; },
            Formatting = Formatting.Indented
        };

        private static readonly JsonSerializerSettings CompactJsonSettings = new JsonSerializerSettings
        {
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            NullValueHandling = NullValueHandling.Ignore,
            Error = (_, args) => { args.ErrorContext.Handled = true; },
            Formatting = Formatting.None
        };

        private static bool _initialized;
        private static BacklogDocument _document = new BacklogDocument();

        public static bool Enabled { get; private set; } = true;
        public static bool InterceptUnhandledOffline { get; private set; } = true;
        public static bool UnlockMenusForDiscovery { get; private set; } = false;

        public static string BacklogIndexPath =>
            Path.Combine(PathHelper.DiscoveryBacklogPath, "backlog.json");

        public static string EventsLogPath =>
            Path.Combine(PathHelper.DiscoveryBacklogPath, "events.jsonl");

        public static string BepInExLogPath =>
            Path.Combine(Paths.BepInExRootPath, "LogOutput.log");

        public static void Configure(
            bool enabled,
            bool interceptUnhandledOffline,
            bool unlockMenusForDiscovery)
        {
            lock (Sync)
            {
                Enabled = enabled;
                InterceptUnhandledOffline = interceptUnhandledOffline;
                UnlockMenusForDiscovery = unlockMenusForDiscovery;

                if (Enabled)
                {
                    EnsureLoadedLocked();
                }
            }

            Plugin.Logger?.LogInfo(
                $"[Discovery] Enabled={Enabled}, InterceptUnhandledOffline={InterceptUnhandledOffline}, " +
                $"UnlockMenusForDiscovery={UnlockMenusForDiscovery}");
            Plugin.Logger?.LogInfo(
                $"[Discovery] LogOutput: {BepInExLogPath}");
            Plugin.Logger?.LogInfo(
                $"[Discovery] BacklogDir: {PathHelper.DiscoveryBacklogPath}");
        }

        public static DiscoveryRecord RecordNewQuery(NetworkTask task)
        {
            return RecordInternal(
                task,
                DiscoveryQueryClassification.NEW_QUERY,
                "Unhandled NetworkTask (no local Offline/Online/BossRush handler or OfflinizedTasks JSON).",
                null);
        }

        public static DiscoveryRecord RecordTaskError(
            NetworkTask task,
            DiscoveryQueryClassification classification,
            Exception exception,
            string detail = null)
        {
            string message = detail;
            if (exception != null)
            {
                string exText = $"{exception.GetType().Name}: {exception.Message}";
                message = string.IsNullOrEmpty(message) ? exText : $"{message} ({exText})";
            }

            return RecordInternal(task, classification, message, exception);
        }

        private static DiscoveryRecord RecordInternal(
            NetworkTask task,
            DiscoveryQueryClassification classification,
            string errorSummary,
            Exception exception)
        {
            if (task == null)
            {
                return null;
            }

            Type taskType = task.GetType();
            string taskName = taskType.Name;
            string fullTypeName = taskType.FullName ?? taskName;
            string url = SafeGetUrl(task);
            string scene = SafeGetActiveSceneName();
            string domain = ClassifyDomain(fullTypeName, url);
            string requestParamsJson = CaptureRequestParams(task);
            List<string> parseKeys = ExtractParseStringHints(taskType);
            string nowUtc = DateTime.UtcNow.ToString("o");
            string stubFile = Path.Combine(PathHelper.DiscoveryBacklogTasksPath, $"{taskName}.json");

            DiscoveryRecord entry = null;
            bool isFirstDiscovery = false;

            if (Enabled)
            {
                lock (Sync)
                {
                    EnsureLoadedLocked();

                    entry = _document.Queries.FirstOrDefault(
                        q => string.Equals(q.TaskName, taskName, StringComparison.Ordinal));
                    if (entry == null)
                    {
                        isFirstDiscovery = true;
                        entry = new DiscoveryRecord
                        {
                            TaskName = taskName,
                            FullTypeName = fullTypeName,
                            Domain = domain,
                            Classification = classification.ToString(),
                            Url = url,
                            FirstSeenUtc = nowUtc,
                            LastSeenUtc = nowUtc,
                            HitCount = 0,
                            StubFile = Path.Combine("Mods", "DiscoveryBacklog", "tasks", $"{taskName}.json"),
                            ExpectedParseKeys = parseKeys
                        };
                        _document.Queries.Add(entry);
                    }

                    entry.HitCount++;
                    entry.LastSeenUtc = nowUtc;
                    entry.Classification = classification.ToString();
                    if (!string.IsNullOrEmpty(url))
                    {
                        entry.Url = url;
                    }
                    if (!string.IsNullOrEmpty(domain) && entry.Domain == "Unknown")
                    {
                        entry.Domain = domain;
                    }
                    if (!string.IsNullOrEmpty(errorSummary))
                    {
                        entry.LastError = errorSummary;
                    }
                    if (!string.IsNullOrEmpty(scene) && !entry.Scenes.Contains(scene))
                    {
                        entry.Scenes.Add(scene);
                    }
                    if (parseKeys.Count > 0 && entry.ExpectedParseKeys.Count == 0)
                    {
                        entry.ExpectedParseKeys = parseKeys;
                    }
                    if (!string.IsNullOrEmpty(requestParamsJson) &&
                        !entry.SampleRequests.Contains(requestParamsJson) &&
                        entry.SampleRequests.Count < MaxSampleRequestsPerTask)
                    {
                        entry.SampleRequests.Add(requestParamsJson);
                    }

                    _document.UpdatedUtc = nowUtc;
                    _document.PluginVersion = ShadowbusBuildInfo.Version;
                    _document.LocalRelease = ShadowbusBuildInfo.LocalReleaseTag;
                    _document.Queries.Sort((a, b) =>
                        string.Compare(b.LastSeenUtc, a.LastSeenUtc, StringComparison.Ordinal));

                    PersistBacklogLocked(entry, stubFile, nowUtc, scene, requestParamsJson, errorSummary, exception);
                }
            }

            LogClassifiedDiscovery(
                taskName,
                fullTypeName,
                domain,
                classification,
                url,
                scene,
                entry != null ? entry.HitCount : 1,
                isFirstDiscovery,
                requestParamsJson,
                parseKeys,
                errorSummary,
                stubFile);

            return entry;
        }

        private static void LogClassifiedDiscovery(
            string taskName,
            string fullTypeName,
            string domain,
            DiscoveryQueryClassification classification,
            string url,
            string scene,
            int hitCount,
            bool isFirstDiscovery,
            string requestParamsJson,
            List<string> parseKeys,
            string errorSummary,
            string stubFile)
        {
            if (Plugin.Logger == null)
            {
                return;
            }

            string badge = isFirstDiscovery ? "FIRST_SEEN" : $"HIT#{hitCount}";
            string keysPreview = parseKeys.Count > 0
                ? string.Join(", ", parseKeys.Take(20)) + (parseKeys.Count > 20 ? ", ..." : string.Empty)
                : "(none detected)";

            var sb = new StringBuilder();
            sb.Append($"[Discovery][{classification}][{badge}] ");
            sb.AppendLine($"New/unsettled query detected: '{taskName}' ({fullTypeName})");
            sb.AppendLine($"  Domain: {domain} | URL: {(string.IsNullOrEmpty(url) ? "(empty)" : url)} | Scene: {scene}");
            if (!string.IsNullOrEmpty(errorSummary))
            {
                sb.AppendLine($"  Reason: {errorSummary}");
            }
            if (!string.IsNullOrEmpty(requestParamsJson))
            {
                string compact = requestParamsJson.Length > 400
                    ? requestParamsJson.Substring(0, 400) + "..."
                    : requestParamsJson;
                sb.AppendLine($"  RequestParams: {compact}");
            }
            sb.AppendLine($"  ExpectedParseKeys: [{keysPreview}]");
            if (Enabled)
            {
                sb.AppendLine($"  BacklogIndex: {BacklogIndexPath}");
                sb.Append($"  TaskStub: {stubFile}");
            }

            Plugin.Logger.LogError(sb.ToString());
        }

        private static void EnsureLoadedLocked()
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            try
            {
                Directory.CreateDirectory(PathHelper.DiscoveryBacklogPath);
                Directory.CreateDirectory(PathHelper.DiscoveryBacklogTasksPath);

                if (File.Exists(BacklogIndexPath))
                {
                    string existing = File.ReadAllText(BacklogIndexPath, Encoding.UTF8);
                    BacklogDocument loaded = JsonConvert.DeserializeObject<BacklogDocument>(existing);
                    if (loaded != null && loaded.Queries != null)
                    {
                        _document = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning($"[Discovery] Failed to load existing backlog index: {ex.Message}");
                _document = new BacklogDocument();
            }
        }

        private static void PersistBacklogLocked(
            DiscoveryRecord entry,
            string stubFile,
            string timestampUtc,
            string scene,
            string requestParamsJson,
            string errorSummary,
            Exception exception)
        {
            try
            {
                Directory.CreateDirectory(PathHelper.DiscoveryBacklogPath);
                Directory.CreateDirectory(PathHelper.DiscoveryBacklogTasksPath);

                string indexJson = JsonConvert.SerializeObject(_document, Formatting.Indented);
                File.WriteAllText(BacklogIndexPath, indexJson, Encoding.UTF8);

                var evt = new JObject
                {
                    ["timestamp_utc"] = timestampUtc,
                    ["classification"] = entry.Classification,
                    ["domain"] = entry.Domain,
                    ["task_name"] = entry.TaskName,
                    ["full_type"] = entry.FullTypeName,
                    ["url"] = entry.Url ?? string.Empty,
                    ["scene"] = scene ?? string.Empty,
                    ["hit_count"] = entry.HitCount,
                    ["error"] = errorSummary ?? string.Empty,
                    ["exception_type"] = exception?.GetType().FullName ?? string.Empty,
                    ["request_params"] = requestParamsJson ?? string.Empty
                };
                File.AppendAllText(
                    EventsLogPath,
                    evt.ToString(Formatting.None) + Environment.NewLine,
                    Encoding.UTF8);

                if (!File.Exists(stubFile))
                {
                    WriteTaskStub(stubFile, entry);
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning($"[Discovery] Failed to persist backlog for {entry.TaskName}: {ex.Message}");
            }
        }

        private static void WriteTaskStub(string stubFile, DiscoveryRecord entry)
        {
            var dataObject = new JObject();
            foreach (string key in entry.ExpectedParseKeys)
            {
                if (string.Equals(key, "data", StringComparison.Ordinal) ||
                    string.Equals(key, "data_headers", StringComparison.Ordinal) ||
                    string.Equals(key, "result_code", StringComparison.Ordinal))
                {
                    continue;
                }

                if (dataObject[key] == null)
                {
                    dataObject[key] = GuessPlaceholderValue(key);
                }
            }

            var stub = new JObject
            {
                ["_discovery_meta"] = new JObject
                {
                    ["task_name"] = entry.TaskName,
                    ["full_type"] = entry.FullTypeName,
                    ["domain"] = entry.Domain,
                    ["classification"] = entry.Classification,
                    ["url"] = entry.Url ?? string.Empty,
                    ["first_seen_utc"] = entry.FirstSeenUtc,
                    ["sample_requests"] = new JArray(entry.SampleRequests),
                    ["usage_hint"] =
                        $"Edit 'data' below and copy this file to Mods/OfflinizedTasks/{entry.TaskName}.json to prototype locally."
                },
                ["data_headers"] = new JObject
                {
                    ["short_udid"] = 0,
                    ["viewer_id"] = 0,
                    ["sid"] = string.Empty,
                    ["servertime"] = 0,
                    ["result_code"] = 1
                },
                ["data"] = dataObject
            };

            File.WriteAllText(stubFile, stub.ToString(Formatting.Indented), Encoding.UTF8);
        }

        private static JToken GuessPlaceholderValue(string key)
        {
            string lower = key.ToLowerInvariant();
            if (lower.EndsWith("_list") || lower.EndsWith("list") || lower == "members" || lower == "rewards" || lower == "periods")
            {
                return new JArray();
            }
            if (lower.StartsWith("is_") || lower.StartsWith("has_"))
            {
                return false;
            }
            if (lower.EndsWith("_id") || lower.EndsWith("_count") || lower.EndsWith("_num") ||
                lower.EndsWith("_point") || lower.EndsWith("_status") || lower == "rank" || lower == "id")
            {
                return 0;
            }
            if (lower.EndsWith("_time"))
            {
                return DateTime.UtcNow.ToString("o");
            }
            return string.Empty;
        }

        private static string SafeGetUrl(NetworkTask task)
        {
            try
            {
                return task.Url ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string SafeGetActiveSceneName()
        {
            try
            {
                return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string CaptureRequestParams(NetworkTask task)
        {
            try
            {
                object parameters = task.Params;
                if (parameters == null)
                {
                    return "{}";
                }

                string json = JsonConvert.SerializeObject(parameters, CompactJsonSettings);
                if (string.IsNullOrEmpty(json) || json == "{}")
                {
                    var bag = new Dictionary<string, object>(StringComparer.Ordinal);
                    Type paramType = parameters.GetType();
                    foreach (FieldInfo field in paramType.GetFields(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (field.Name.StartsWith("<", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        try
                        {
                            bag[field.Name] = field.GetValue(parameters);
                        }
                        catch
                        {
                        }
                    }

                    if (bag.Count > 0)
                    {
                        json = JsonConvert.SerializeObject(bag, CompactJsonSettings);
                    }
                }

                if (json != null && json.Length > MaxSerializedParamChars)
                {
                    return json.Substring(0, MaxSerializedParamChars) + "...";
                }

                return json ?? "{}";
            }
            catch (Exception ex)
            {
                return $"{{\"_param_capture_error\":\"{ex.GetType().Name}\"}}";
            }
        }

        /// <summary>
        /// Scans <c>Parse()</c> IL bytes of the runtime <see cref="NetworkTask"/> type for <c>ldstr</c>
        /// tokens to surface the JSON response keys the game client reads.
        /// </summary>
        private static List<string> ExtractParseStringHints(Type taskType)
        {
            var keys = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                MethodInfo parseMethod = taskType.GetMethod(
                    "Parse",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    ?? taskType.GetMethod(
                        "Parse",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (parseMethod == null)
                {
                    return keys;
                }

                MethodBody body = parseMethod.GetMethodBody();
                byte[] il = body?.GetILAsByteArray();
                if (il == null || il.Length < 5)
                {
                    return keys;
                }

                Module module = parseMethod.Module;
                for (int i = 0; i + 4 < il.Length; i++)
                {
                    // CIL ldstr opcode (0x72) + metadata UserString token (0x70xxxxxx)
                    if (il[i] == 0x72 && il[i + 4] == 0x70)
                    {
                        int token = BitConverter.ToInt32(il, i + 1);
                        try
                        {
                            string literal = module.ResolveString(token);
                            if (IsLikelyJsonKey(literal) && seen.Add(literal))
                            {
                                keys.Add(literal);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }

            return keys;
        }

        private static bool IsLikelyJsonKey(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 64)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool valid = (c >= 'a' && c <= 'z') ||
                             (c >= 'A' && c <= 'Z') ||
                             (c >= '0' && c <= '9') ||
                             c == '_';
                if (!valid)
                {
                    return false;
                }
            }

            return true;
        }

        internal static string ClassifyDomain(string fullTypeName, string url)
        {
            string haystack = (fullTypeName ?? string.Empty) + " " + (url ?? string.Empty);

            if (ContainsAny(haystack, "Competition", "Colosseum", "GrandPrix"))
                return "GrandPrix";
            if (ContainsAny(haystack, "Guild", "ChatAddDeck", "ChatAddReplay", "ChatDeckLog", "ChatReplay"))
                return "Guild";
            if (ContainsAny(haystack, "RankBattle", "FreeBattle", "Ranking", "GrandMaster", "MasterReset", "Crossover"))
                return "Ranked";
            if (ContainsAny(haystack, "TwoPick", "2Pick", "Arena"))
                return "ArenaTwoPick";
            if (ContainsAny(haystack, "Sealed"))
                return "Open6Sealed";
            if (ContainsAny(haystack, "BossRush"))
                return "BossRush";
            if (ContainsAny(haystack, "Story"))
                return "Story";
            if (ContainsAny(haystack, "Quest", "Mission", "Puzzle"))
                return "QuestPuzzle";
            if (ContainsAny(haystack, "Gathering", "Convention"))
                return "TournamentGathering";
            if (ContainsAny(haystack, "LeaderSkin", "Skin", "Emblem", "Sleeve", "Profile", "MyPage", "Degree"))
                return "LeaderCosmeticProfile";
            if (ContainsAny(haystack, "Deck", "Card", "Pack", "Gacha", "Shop", "Payment", "SpotCard", "ItemPurchase", "BuildDeck"))
                return "DeckCardShop";
            if (ContainsAny(haystack, "Friend", "Invite", "Room"))
                return "SocialRoom";

            return "Unknown";
        }

        private static bool ContainsAny(string text, params string[] needles)
        {
            foreach (string needle in needles)
            {
                if (text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public sealed class BacklogDocument
        {
            [JsonProperty("plugin_version")]
            public string PluginVersion { get; set; } = ShadowbusBuildInfo.Version;

            [JsonProperty("local_release")]
            public string LocalRelease { get; set; } = ShadowbusBuildInfo.LocalReleaseTag;

            [JsonProperty("updated_utc")]
            public string UpdatedUtc { get; set; } = string.Empty;

            [JsonProperty("queries")]
            public List<DiscoveryRecord> Queries { get; set; } = new List<DiscoveryRecord>();
        }

        public sealed class DiscoveryRecord
        {
            [JsonProperty("task_name")]
            public string TaskName { get; set; }

            [JsonProperty("full_type")]
            public string FullTypeName { get; set; }

            [JsonProperty("domain")]
            public string Domain { get; set; }

            [JsonProperty("classification")]
            public string Classification { get; set; }

            [JsonProperty("url")]
            public string Url { get; set; }

            [JsonProperty("first_seen_utc")]
            public string FirstSeenUtc { get; set; }

            [JsonProperty("last_seen_utc")]
            public string LastSeenUtc { get; set; }

            [JsonProperty("hit_count")]
            public int HitCount { get; set; }

            [JsonProperty("last_error")]
            public string LastError { get; set; }

            [JsonProperty("stub_file")]
            public string StubFile { get; set; }

            [JsonProperty("scenes")]
            public List<string> Scenes { get; set; } = new List<string>();

            [JsonProperty("expected_parse_keys")]
            public List<string> ExpectedParseKeys { get; set; } = new List<string>();

            [JsonProperty("sample_requests")]
            public List<string> SampleRequests { get; set; } = new List<string>();
        }
    }
}
