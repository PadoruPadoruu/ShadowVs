using System;
using System.Collections.Generic;
using System.IO;
using Cute;
using HarmonyLib;
using Newtonsoft.Json;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// 简体 / 繁体两套文本，一个语言一个文件，按当前文本语言整个盖上去。
    ///
    /// 游戏里所有文本表（卡名 / 卡牌说明 / 卡面记述 / 能力关键词 / 表情台词 / 系统 UI …，
    /// 一共 50 张）都走同一个入口：
    /// <c>Master.LoadLocalizeJsonAndParseWithRegion(dic, region, fileName, isTrimKey)</c>
    /// —— 把某个语言区段的 JSON 灌进一张字典。区段名就是当前文本语言。
    ///
    /// 这里不碰任何素材包，只在解析完之后把所选语言那一份**盖上去**：
    ///
    /// <code>
    /// &lt;资源根&gt;\text\chs.json    ← 国服（网易）译文
    /// &lt;资源根&gt;\text\cht.json    ← 繁体（归档客户端的繁体词条；与国服同词的条目退回原版单机那一版）
    /// </code>
    ///
    /// 文件内容是 <c>{ "表名": { "键": "值" } }</c>，表名取自 <c>fileName</c> 的最后一段
    /// （<c>Master/text/cardnametext</c> → <c>cardnametext</c>）。
    /// 选哪个文件只看存档里的 <c>LANG_SETTING</c>（设置里选的文本语言），
    /// **不看**游戏正在解析哪个区段 —— 这个客户端切到繁体后仍然解析 <c>Chs</c> 区段，
    /// 只看区段的话繁体界面里会一直是简体数据。
    /// 键按游戏自己的规则 <c>Trim</c>（<c>isTrimKey</c> 为真时），否则查不到。
    ///
    /// 两份数据由 <c>_tools/build_text_sets.py</c> 生成；想让某个表回到游戏原样，
    /// 把那个表从文件里删掉即可（文件不存在则完全不覆盖）。
    /// </summary>
    internal static class CnTextOverrides
    {
        private static readonly object CacheLock = new object();

        /// <summary>语言码 → 那一整份数据（"表名" → "键 → 值"），读不到缓存成 null。</summary>
        private static readonly Dictionary<string, Dictionary<string, Dictionary<string, string>>> Cache =
            new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>已经汇报过的表，避免刷日志。</summary>
        private static readonly HashSet<string> Reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool _warnedAboutFile;

        private static bool _warned;

        [HarmonyPatch(typeof(Master), nameof(Master.LoadLocalizeJsonAndParseWithRegion))]
        [HarmonyPostfix]
        private static void Master_LoadLocalizeJsonAndParseWithRegion_Postfix(
            IDictionary<string, string> dic, string region, string fileName, bool isTrimKey)
        {
            try
            {
                if (dic == null || string.IsNullOrEmpty(fileName))
                {
                    return;
                }

                Apply(dic, fileName, isTrimKey);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[TextOverride] 应用 '{fileName}' 失败：{exception.Message}");
            }
        }

        /// <summary>
        /// SystemText.LoadAndParse 走的是 <c>Resources.Load("Json/Text/…") + LocalizeJson.Parse</c>，
        /// 不经过 Master.LoadLocalizeJsonAndParseWithRegion——loadtext/commontext/dialogtext/titletext
        /// 等 26 张 UI 表（含加载界面的教程词条）都在这条路上，单独挂一个钩子。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.SystemText), "LoadAndParse")]
        [HarmonyPostfix]
        private static void SystemText_LoadAndParse_Postfix(string tag, Dictionary<string, string> dic)
        {
            try
            {
                if (dic == null || string.IsNullOrEmpty(tag))
                {
                    return;
                }

                Apply(dic, tag, false);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[TextOverride] 应用 '{tag}' 失败：{exception.Message}");
            }
        }

        private static void Apply(IDictionary<string, string> dic, string fileName, bool isTrimKey)
        {
            string table = TableName(fileName);
            if (string.IsNullOrEmpty(table))
            {
                return;
            }

            ApplySet(dic, table, isTrimKey);

            // 文本覆盖之后再做修剪：某个语言没有覆盖文件时，原版文本同样要修。
            ScrubKnownTexts(dic, table);
        }

        /// <summary>把所选语言那一份文本盖到 <paramref name="dic"/> 上（没有文件就什么都不做）。</summary>
        private static void ApplySet(IDictionary<string, string> dic, string table, bool isTrimKey)
        {
            string language = ChosenLanguage();
            if (language == null)
            {
                return;
            }

            Dictionary<string, Dictionary<string, string>> set = LoadSet(language);
            if (set == null || !set.TryGetValue(table, out Dictionary<string, string> lines) ||
                lines == null || lines.Count == 0)
            {
                return;
            }

            int applied = 0;
            foreach (KeyValuePair<string, string> pair in lines)
            {
                string key = isTrimKey ? pair.Key.Trim() : pair.Key;
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                // 用索引器而不是 Add：这是覆盖，不是追加，重复键不能抛。
                dic[key] = pair.Value;
                applied++;
            }

            ReportApplied(language, table, applied);
        }

        /// <summary>牌组代码发行成功的提示（<c>Card_0128</c>）在 <c>cardtext</c> 表里。</summary>
        private const string DeckCodeIssuedTextKey = "Card_0128";

        /// <summary>
        /// 按需修剪少量文本（不看语言，简繁/日文同一套规则）：
        /// <list type="bullet">
        /// <item><c>Card_0128</c>：删掉「※…有效期间为发行后3分钟内」那一行——
        /// 单机没有服务器吊销卡组代码这回事，这句话只会误导人。</item>
        /// </list>
        /// </summary>
        private static void ScrubKnownTexts(IDictionary<string, string> dic, string table)
        {
            if (dic == null || !string.Equals(table, "cardtext", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!dic.TryGetValue(DeckCodeIssuedTextKey, out string text) || string.IsNullOrEmpty(text))
            {
                return;
            }

            string scrubbed = RemoveDeckCodeValidityLine(text);
            if (!string.Equals(scrubbed, text, StringComparison.Ordinal))
            {
                dic[DeckCodeIssuedTextKey] = scrubbed;
            }
        }

        /// <summary>去掉以 <c>※</c> 开头、且带「3 分」的说明行（简繁/日文都是这种写法）。</summary>
        private static string RemoveDeckCodeValidityLine(string text)
        {
            string[] lines = text
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n');

            List<string> kept = new List<string>(lines.Length);
            bool removed = false;
            foreach (string line in lines)
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("※", StringComparison.Ordinal) &&
                    trimmed.IndexOf("分", StringComparison.Ordinal) >= 0 &&
                    trimmed.IndexOf('3') >= 0)
                {
                    removed = true;
                    continue;
                }

                kept.Add(line);
            }

            if (!removed)
            {
                return text;
            }

            while (kept.Count > 0 && kept[kept.Count - 1].Trim().Length == 0)
            {
                kept.RemoveAt(kept.Count - 1);
            }

            return string.Join("\n", kept.ToArray());
        }

        /// <summary>
        /// 玩家选的文本语言码（小写）。来源是存档里的 <c>LANG_SETTING</c>——语言切换时
        /// 写进去的那一项，也是"设置里到底选了哪个"的唯一可靠来源
        /// （<c>CustomPreference.GetTextLanguage()</c> / <c>Data.SystemText.RegionCode</c>
        /// 在这个客户端上会停在旧值，不能用来判断）。读不出来按繁体兜底。
        /// </summary>
        internal static string ChosenLanguage()
        {
            return ChosenLanguageOrNull() ?? "cht";
        }

        /// <summary>
        /// 同 <see cref="ChosenLanguage"/>，但存档里的语言还读不出来时返回 <c>null</c>
        /// 而不是兜底值——给「要等语言确定再动手」的调用方用（字体重定向：启动瞬间
        /// 存档尚未加载，先猜一个只会让字体重切一次）。
        ///
        /// 只认存档里的 <c>LANG_SETTING</c>。**不要**拿 <c>CustomPreference.GetTextLanguage()</c>
        /// 兜底：实测它在本客户端停在旧值（玩家早已切到简中，它仍回 "Eng"），
        /// 用它兜底会把语言判错，进而在启动时白切一次字体、并去找并不存在的 eng.json。
        /// </summary>
        internal static string ChosenLanguageOrNull()
        {
            try
            {
                string saved = Toolbox.SavedataManager == null
                    ? null
                    : Toolbox.SavedataManager.GetString("LANG_SETTING");
                return LanguageCode(saved);
            }
            catch (Exception exception)
            {
                WarnOnce($"[TextOverride] 读取 LANG_SETTING 失败：{exception.Message}");
                return null;
            }
        }

        /// <summary>
        /// 当前选的文本语言是不是繁体（<c>cht</c>）。给「离线响应文本术语修正」用。
        /// </summary>
        internal static bool IsTraditionalTextSelected()
        {
            return string.Equals(ChosenLanguage(), "cht", StringComparison.Ordinal);
        }

        /// <summary>
        /// 当前选的文本语言是不是简体（<c>chs</c>）。给「界面烘焙字清扫」用：
        /// 只有简体界面才需要把预制体里烘焙的繁体骨架词转成简体。
        /// </summary>
        internal static bool IsSimplifiedTextSelected()
        {
            return string.Equals(ChosenLanguage(), "chs", StringComparison.Ordinal);
        }

        /// <summary>
        /// 插件自己写进 UI 的文本/按钮名，按当前语言选简繁两版。
        ///
        /// 规则和文本覆盖一致：**繁体 = 原版国际服繁体写法；简体 = 国服简体写法**。
        /// 插件新增的按钮（「卡牌去重」「关闭去重」「导出卡牌数据」…）如果只写死简中，
        /// 玩家把语言切到繁体时就会在一屏繁体里冒出几个简体字，所以一律走这里。
        ///
        /// 判定读的是存档里的 <c>LANG_SETTING</c>（见 <see cref="ChosenLanguage"/>）；
        /// 读不出来时按简体处理，与游戏内默认一致。
        /// </summary>
        internal static string Ui(string simplified, string traditional)
        {
            if (string.IsNullOrEmpty(traditional))
            {
                return simplified;
            }

            string language = ChosenLanguage();
            if (string.Equals(language, "cht", StringComparison.Ordinal))
            {
                return traditional;
            }

            if (string.Equals(language, "jpn", StringComparison.Ordinal))
            {
                // 日文模式：插件标签没有日文版，取繁体（汉字表记比简体更接近日文汉字）。
                return traditional;
            }

            return simplified;
        }

        /// <summary>只认纯小写字母的语言码（<c>Cht</c> → <c>cht</c>），否则返回 null（不覆盖）。</summary>
        private static string LanguageCode(string value)
        {
            string code = (value ?? string.Empty).Trim().ToLowerInvariant();
            if (code.Length == 0 || code.Length > 4)
            {
                return null;
            }

            foreach (char c in code)
            {
                if (c < 'a' || c > 'z')
                {
                    return null;
                }
            }

            return code;
        }

        /// <summary><c>Master/text/cardnametext</c> → <c>cardnametext</c>。</summary>
        private static string TableName(string fileName)
        {
            string normalized = fileName.Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static Dictionary<string, Dictionary<string, string>> LoadSet(string language)
        {
            lock (CacheLock)
            {
                if (Cache.TryGetValue(language, out Dictionary<string, Dictionary<string, string>> cached))
                {
                    return cached;
                }

                Dictionary<string, Dictionary<string, string>> loaded = ReadSet(language);
                // 资源根还没解析出来时路径是错的（这时拿不到文件），别把"没有"记死。
                if (loaded != null || !string.IsNullOrEmpty(ResourceRootPatches.ResourceRoot))
                {
                    Cache[language] = loaded;
                }

                return loaded;
            }
        }

        private static Dictionary<string, Dictionary<string, string>> ReadSet(string language)
        {
            string path = Path.Combine(PathHelper.LanguageTextPath, language + ".json");
            if (File.Exists(path))
            {
                try
                {
                    return JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, string>>>(
                        File.ReadAllText(path));
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogWarning($"[TextOverride] 读取 '{path}' 失败：{exception.Message}");
                    return null;
                }
            }

            // Fallback: if monolithic <lang>.json has not been merged yet, load split chunks from <LanguageTextPath>/<lang>/*.json.
            string chunkDir = Path.Combine(PathHelper.LanguageTextPath, language);
            if (Directory.Exists(chunkDir))
            {
                return ReadChunkDirectory(chunkDir, language);
            }

            if (!_warnedAboutFile)
            {
                _warnedAboutFile = true;
            }

            return null;
        }

        private static Dictionary<string, Dictionary<string, string>> ReadChunkDirectory(
            string chunkDir,
            string language)
        {
            try
            {
                string[] files = Directory.GetFiles(chunkDir, "*.json", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                int chunkCount = 0;

                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    if (string.Equals(fileName, "manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var chunk = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, string>>>(
                        File.ReadAllText(file));
                    if (chunk == null)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, Dictionary<string, string>> tablePair in chunk)
                    {
                        if (tablePair.Value == null)
                        {
                            continue;
                        }

                        if (!merged.TryGetValue(tablePair.Key, out Dictionary<string, string> target))
                        {
                            target = new Dictionary<string, string>(StringComparer.Ordinal);
                            merged[tablePair.Key] = target;
                        }

                        foreach (KeyValuePair<string, string> entry in tablePair.Value)
                        {
                            target[entry.Key] = entry.Value;
                        }
                    }

                    chunkCount++;
                }

                if (chunkCount == 0)
                {
                    return null;
                }

                Plugin.Logger.LogInfo(
                    $"[TextOverride] 已从分片目录 '{chunkDir}' 合并加载 {language}（{chunkCount} 个分片，{merged.Count} 张表）。");
                return merged;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[TextOverride] 读取分片目录 '{chunkDir}' 失败：{exception.Message}");
                return null;
            }
        }

        private static void ReportApplied(string language, string table, int applied)
        {
            string key = language + "/" + table;
            lock (CacheLock)
            {
                if (!Reported.Add(key))
                {
                    return;
                }
            }

            // 每表一行替换统计降为 Debug：81 张表启动时各打一行属于初始化噪音，查问题时开 Debug 看。
            Plugin.Logger.LogDebug($"[TextOverride] 在 '{key}' 中替换了 {applied} 行。");
        }

        private static void WarnOnce(string message)
        {
            lock (CacheLock)
            {
                if (_warned)
                {
                    return;
                }

                _warned = true;
            }

            Plugin.Logger.LogWarning(message);
        }
    }
}
