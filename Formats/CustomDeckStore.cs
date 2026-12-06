using LitJson;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wizard;

namespace Shadowbus
{
    internal static class CustomDeckStore
    {
        internal static void MigrateLegacyDeckFilenames()
        {
            Directory.CreateDirectory(PathHelper.UnlimitedDeckPath);
            string[] files = Directory.GetFiles(
                PathHelper.UnlimitedDeckPath,
                "*.json",
                SearchOption.TopDirectoryOnly);
            var usedDeckNos = new HashSet<int>();
            foreach (string file in files)
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (deck.IsObject && deck.Keys.Contains("deck_no"))
                    {
                        int deckNo = deck["deck_no"].ToInt();
                        if (deckNo > 0)
                        {
                            usedDeckNos.Add(deckNo);
                        }
                    }
                }
                catch
                {
                    // The normal loader reports malformed deck files with more context.
                }
            }

            int nextDeckNo = usedDeckNos.Count == 0 ? 1 : usedDeckNos.Max() + 1;
            foreach (string sourceFile in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(sourceFile));
                    if (!deck.IsObject || !deck.Keys.Contains("deck_no"))
                    {
                        continue;
                    }

                    int deckNo = deck["deck_no"].ToInt();
                    if (deckNo <= 0)
                    {
                        continue;
                    }

                    string targetFile = GetDeckPath(deckNo);
                    if (PathsEqual(sourceFile, targetFile))
                    {
                        continue;
                    }

                    if (!File.Exists(targetFile))
                    {
                        File.Move(sourceFile, targetFile);
                        Plugin.Logger.LogInfo(
                            $"[CustomFormats] 已迁移卡组文件 {Path.GetFileName(sourceFile)}" +
                            $"至 {Path.GetFileName(targetFile)}。");
                        continue;
                    }

                    while (usedDeckNos.Contains(nextDeckNo) ||
                        File.Exists(GetDeckPath(nextDeckNo)))
                    {
                        nextDeckNo++;
                    }
                    int previousDeckNo = deckNo;
                    deckNo = nextDeckNo++;
                    usedDeckNos.Add(deckNo);
                    deck["deck_no"] = deckNo;
                    targetFile = GetDeckPath(deckNo);
                    File.WriteAllText(targetFile, deck.ToJson());
                    File.Delete(sourceFile);
                    Plugin.Logger.LogWarning(
                        $"[CustomFormats] 卡组编号 {previousDeckNo} 重复；" +
                        $"已将 {Path.GetFileName(sourceFile)} 保留为卡组 {deckNo}。");
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 迁移卡组文件 {sourceFile} 失败：{ex.Message}");
                }
            }
        }

        internal static void MigrateLegacyModernDecks()
        {
            string sourceDirectory = Path.Combine(
                PathHelper.LegacyCustomFormatPath,
                CustomFormats.ModernId,
                "Decks");
            if (!Directory.Exists(sourceDirectory))
            {
                return;
            }

            Directory.CreateDirectory(PathHelper.UnlimitedDeckPath);
            var usedDeckNos = new HashSet<int>();
            var importedLegacyFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string currentFile in EnumerateDeckFiles())
            {
                try
                {
                    JsonData current = JsonMapper.ToObject(File.ReadAllText(currentFile));
                    if (current.IsObject && current.Keys.Contains("deck_no"))
                    {
                        usedDeckNos.Add(current["deck_no"].ToInt());
                    }
                    if (current.IsObject && current.Keys.Contains("legacy_source_file"))
                    {
                        importedLegacyFiles.Add(current["legacy_source_file"].ToString());
                    }
                    else if (Path.GetFileName(currentFile).StartsWith(
                        "legacy_modern_",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        string sourceName = Path.GetFileName(currentFile)
                            .Substring("legacy_modern_".Length);
                        current["legacy_source_file"] = sourceName;
                        File.WriteAllText(currentFile, current.ToJson());
                        importedLegacyFiles.Add(sourceName);
                    }
                }
                catch
                {
                    // The normal loader reports malformed active deck files.
                }
            }

            foreach (string sourceFile in Directory.GetFiles(
                sourceDirectory,
                "*.json",
                SearchOption.TopDirectoryOnly))
            {
                string sourceName = Path.GetFileName(sourceFile);
                if (importedLegacyFiles.Contains(sourceName))
                {
                    continue;
                }
                string targetFile = Path.Combine(
                    PathHelper.UnlimitedDeckPath,
                    "legacy_modern_" + sourceName);
                if (File.Exists(targetFile))
                {
                    continue;
                }

                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(sourceFile));
                    if (!deck.IsObject || !deck.Keys.Contains("deck_no") ||
                        !deck.Keys.Contains("card_id_array") ||
                        !deck["card_id_array"].IsArray ||
                        deck["card_id_array"].Count == 0)
                    {
                        continue;
                    }

                    int deckNo = deck["deck_no"].ToInt();
                    while (usedDeckNos.Contains(deckNo))
                    {
                        deckNo++;
                    }
                    deck["deck_no"] = deckNo;
                    deck["format_id"] = CustomFormats.ModernId;
                    deck["legacy_source_file"] = sourceName;
                    File.WriteAllText(targetFile, deck.ToJson());
                    usedDeckNos.Add(deckNo);
                    importedLegacyFiles.Add(sourceName);
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 导入旧版 Modern 卡组失败 " +
                        $"{sourceFile}：{ex.Message}");
                }
            }
        }

        internal static JsonData LoadDeckList()
        {
            Directory.CreateDirectory(PathHelper.UnlimitedDeckPath);
            MigrateLegacyDeckFilenames();
            var loadedDecks = new List<JsonData>();
            EnsureNewDeckPlaceholder();

            foreach (string file in EnumerateDeckFiles())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (!deck.IsObject || !deck.Keys.Contains("deck_no") ||
                        !deck.Keys.Contains("card_id_array") ||
                        !deck["card_id_array"].IsArray)
                    {
                        throw new InvalidDataException("Required deck fields are missing.");
                    }
                    string formatIdOnDisk = deck.Keys.Contains("format_id")
                        ? deck["format_id"].ToString()
                        : null;
                    EnsureFormatId(deck);
                    // 引用了已删除赛制的卡组自动转为无限制（EnsureFormatId 里
                    // 未知 id 会归一成 unlimited），并把迁移写回磁盘——否则每次
                    // 读列表都靠运行时兜底，编辑保存前文件里还是旧赛制 id。
                    string formatIdNow = deck["format_id"].ToString();
                    if (!string.Equals(formatIdOnDisk, formatIdNow, StringComparison.Ordinal))
                    {
                        File.WriteAllText(file, deck.ToJson());
                        Plugin.Logger.LogInfo(
                            $"[CustomFormats] 卡组 {deck["deck_no"].ToInt()} 的赛制 " +
                            $"{formatIdOnDisk ?? "(none)"} 已不存在，已迁移为 " +
                            $"{formatIdNow}。");
                    }
                    DropUnknownCards(file, deck);
                    loadedDecks.Add(deck);
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 从 {file} 加载卡组失败：{ex.Message}");
                }
            }

            // 不自动补占位空卡组：新建卡组一律走原版「新建 → 职业选择页」，
            // 职业在新建时选定；不保存的卡组不落任何文件（用户指令）。
            // 唯一的固定占位是 deck_0（EnsureNewDeckPlaceholder）。
            return ToDeckList(loadedDecks);
        }

        /// <summary>
        /// 恒定的「新建卡组」占位（deck_0，用户要求：不可删除、每次启动自动生成）。
        /// 列表里点它 → 原版空卡组行为（DeckCreateMenuUI 新建菜单）→ 职业选择页；
        /// 真正保存的卡组从 1 号起另立文件，deck_0 本身永远保持空。
        /// </summary>
        private static void EnsureNewDeckPlaceholder()
        {
            string file = GetDeckPath(NewDeckPlaceholderNo);
            if (File.Exists(file))
            {
                return;
            }

            string json = "{\r\n" +
                $"  \"deck_no\": {NewDeckPlaceholderNo},\r\n" +
                "  \"class_id\": 1,\r\n" +
                "  \"sleeve_id\": 3000011,\r\n" +
                "  \"leader_skin_id\": 0,\r\n" +
                "  \"deck_name\": \"\\uFF0B\\u65B0\\u5EFA\\u724C\\u7EC4\",\r\n" +
                "  \"format_id\": \"unlimited\",\r\n" +
                "  \"card_id_array\": [],\r\n" +
                "  \"is_complete_deck\": 0,\r\n" +
                "  \"restricted_card_exists\": false,\r\n" +
                "  \"is_available_deck\": 1,\r\n" +
                "  \"maintenance_card_ids\": [],\r\n" +
                "  \"is_include_un_possession_card\": false,\r\n" +
                "  \"is_random_leader_skin\": 0,\r\n" +
                "  \"leader_skin_id_list\": [0],\r\n" +
                "  \"order_num\": 0,\r\n" +
                "  \"create_deck_time\": null\r\n" +
                "}";
            File.WriteAllText(file, json);
        }

        /// <summary>「新建卡组」占位的固定编号（0 号；真实卡组从 1 号起）。</summary>
        internal const int NewDeckPlaceholderNo = 0;

        /// <summary>已经报过「卡组里有不存在的卡号」的卡组（按卡号集合去重，免得每次读盘都刷屏）。</summary>
        private static readonly HashSet<string> ReportedUnknownCards = new HashSet<string>();

        /// <summary>已经报过「卡表还没就绪，暂时不校验卡号」的卡组（同样按卡号集合去重）。</summary>
        private static readonly HashSet<string> ReportedNotReadyDecks = new HashSet<string>();

        /// <summary>
        /// 卡组里引用了**当前卡表里已经不存在的卡号**时，游戏那条链是直接解引用的：
        ///
        ///   DeckData.ParseCardIdList → UIBase_CardManager.SortIDList
        ///   → orderby new ComparableCard(card.CardId, …)   // card == null → NullReferenceException
        ///
        /// 典型场景：自制卡的 json 被删掉/改名（比如把某个卡文件夹删了），旧卡组还存着它的卡号。
        /// 结果是**整份本地卡组都注入不进去**（DeckInfoTask 直接报错、卡组列表打不开）。
        /// 这里在交给游戏之前把这些卡号剔掉，并打一行日志说清是哪份卡组、少了哪些卡号 ——
        /// 卡组还能打开编辑，只是少了几张已经没了的卡。
        ///
        /// **但是**：卡表本身没就绪时（`CardMaster` 还没加载 / 还没应用 `CardMaster` mod），
        /// 任何卡号都会查不到。早期版本在这种情况下会把**整副牌所有卡**都当成"不存在"剔掉
        /// （实测日志里每份卡组都报 "uses 40/100 card id(s) that are not in the card master"，
        /// 而那些卡在 `Reference/card_skills.csv` 里明明都在）。所以现在先确认卡表可用：
        /// 只有当至少一套卡表**确实装着卡**时才做剔除，否则原样放行。
        /// </summary>
        private static void DropUnknownCards(string file, JsonData deck)
        {
            try
            {
                JsonData cardIds = deck["card_id_array"];
                if (cardIds == null || !cardIds.IsArray || cardIds.Count == 0)
                {
                    return;
                }

                // 卡表是否可用只决定「能不能剔掉不存在的卡号」；
                // **去重换算必须无条件先做**：卡组列表第一次读盘时卡表往往还没就绪
                // （`LoadDetail` 后处理早于 `CardMaster` 应用），那时直接返回的话，
                // 卡组里那些已被去重注销的卡号会一直带下去（实测：[Cards] 警告 + 组编卡组空引用崩溃）。
                bool mastersReady = TryGetUsableCardMasters(out List<CardMaster> masters);
                if (!mastersReady)
                {
                    string key = Path.GetFileName(file);
                    if (ReportedNotReadyDecks.Add(key))
                    {
                        Plugin.Logger.LogDebug(
                            $"[CustomFormats] {key}：卡牌主数据尚未加载，因此未知卡牌 id" +
                            "保持原样（去重后的 id 仍会重映射）。");
                    }
                }

                List<int> unknown = null;
                bool remappedAny = false;
                var kept = new List<int>(cardIds.Count);
                for (int i = 0; i < cardIds.Count; i++)
                {
                    int cardId = cardIds[i].ToInt();

                    // 卡表去重（`[CardDedup]`）会把「完全相同的重复卡」注销掉，并把引用改到保留的那张。
                    // 卡组里存的旧卡号也要跟着改，否则组编卡组时会拿一个已不存在的卡号去查卡表
                    // （`DataMgr.GetPossessionBaseCardNum` 空引用，实测崩溃）。
                    if (CardMasterPatcher.TryRemapDeduplicatedCardId(cardId, out int remapped))
                    {
                        cardId = remapped;
                        remappedAny = true;
                    }

                    if (!mastersReady || IsKnownCard(masters, cardId))
                    {
                        kept.Add(cardId);
                    }
                    else
                    {
                        (unknown ??= []).Add(cardId);
                    }
                }

                if (remappedAny)
                {
                    deck["card_id_array"] = ToJsonArray(kept);
                }

                if (unknown == null)
                {
                    return;
                }

                deck["card_id_array"] = ToJsonArray(kept);
                unknown.Sort();
                string unknownKey = string.Join(",", unknown.Distinct());
                if (!ReportedUnknownCards.Add(unknownKey))
                {
                    return;
                }

                string name = deck.Keys.Contains("deck_name") ? deck["deck_name"].ToString() : null;
                int deckNo = deck.Keys.Contains("deck_no") ? deck["deck_no"].ToInt() : 0;
                Plugin.Logger.LogWarning(
                    $"[CustomFormats] 卡组 {deckNo}" +
                    (string.IsNullOrEmpty(name) ? "" : $" '{name}'") +
                    $"（{Path.GetFileName(file)}）使用了 {unknown.Count} 个不在卡牌主数据中的 id：" +
                    $"{string.Join(", ", unknown.Distinct())} — 已将其移除，以便卡组列表能加载。" +
                    "请把卡牌文件放回（Mods/CardMaster/<卡文件夹>/），或修复/删除此卡组。");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[CustomFormats] 无法检查 {file} 中的未知卡牌：{ex.Message}");
            }
        }

        /// <summary>
        /// 取当前可用的卡表（`Default` 与对战用的那套）。**只有真的装着卡的卡表才算可用**：
        /// 卡表对象存在但 `GetAllCardIds()` 为空，说明还没加载，这时任何卡号都查不到，
        /// 拿它做存在性判断只会把整副牌误剔。
        /// </summary>
        private static bool TryGetUsableCardMasters(out List<CardMaster> masters)
        {
            masters = new List<CardMaster>(2);
            AddIfUsable(masters, CardMaster.CardMasterId.Default);
            try
            {
                AddIfUsable(masters, CardMaster.BatttleCardMasterId);
            }
            catch (Exception)
            {
            }

            return masters.Count > 0;
        }

        /// <summary>
        /// 已经确认"装着卡"的卡表实例（按 id 记）。热重载 / `DeleteAllInstance` 会把实例换掉，
        /// 所以每次都要先比一下实例是不是同一个：**换了实例就重新判一次就绪**，
        /// 免得拿着旧卡表去判"这张卡不存在"，把刚加进来的自制卡剔掉。
        /// </summary>
        private static readonly Dictionary<CardMaster.CardMasterId, CardMaster> ReadyCardMasters =
            new Dictionary<CardMaster.CardMasterId, CardMaster>();

        private static void AddIfUsable(List<CardMaster> masters, CardMaster.CardMasterId id)
        {
            try
            {
                CardMaster master = CardMaster.GetInstance(id);
                if (master == null || masters.Contains(master))
                {
                    return;
                }

                if (!ReferenceEquals(GetReadyMaster(id), master))
                {
                    List<int> ids = master.GetAllCardIds();
                    if (ids == null || ids.Count == 0)
                    {
                        return;
                    }

                    ReadyCardMasters[id] = master;
                }

                masters.Add(master);
            }
            catch (Exception)
            {
            }
        }

        private static CardMaster GetReadyMaster(CardMaster.CardMasterId id)
        {
            return ReadyCardMasters.TryGetValue(id, out CardMaster master) ? master : null;
        }

        /// <summary>这张卡号在已就绪的卡表里能不能查到（查不到才会被剔掉，保守处理）。</summary>
        private static bool IsKnownCard(List<CardMaster> masters, int cardId)
        {
            if (cardId <= 0 || masters == null)
            {
                return false;
            }

            foreach (CardMaster master in masters)
            {
                try
                {
                    if (master.GetCardParameterFromId(cardId) != null)
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }

            return false;
        }

        private static JsonData ToJsonArray(IEnumerable<int> values)
        {
            JsonData array = new JsonData();
            array.SetJsonType(JsonType.Array);
            foreach (int value in values)
            {
                array.Add(value);
            }

            return array;
        }

        internal static IEnumerable<string> EnumerateDeckFiles()
        {
            Directory.CreateDirectory(PathHelper.UnlimitedDeckPath);
            return Directory.GetFiles(
                PathHelper.UnlimitedDeckPath,
                "*.json",
                SearchOption.TopDirectoryOnly);
        }

        internal static string GetDeckPath(int deckNo)
        {
            if (deckNo < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deckNo));
            }
            return Path.Combine(PathHelper.UnlimitedDeckPath, $"deck_{deckNo}.json");
        }

        /// <summary>
        /// 给新建卡组分配 deck_no（现有文件里最大号 + 1，从 1 起）。新建卡组
        /// 只在保存时才落盘，所以这里的分配只决定内存对象的编号。
        /// </summary>
        internal static int AllocateNewDeckNo()
        {
            int maxDeckNo = 0;
            foreach (string file in EnumerateDeckFiles())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (deck.IsObject && deck.Keys.Contains("deck_no"))
                    {
                        maxDeckNo = Math.Max(maxDeckNo, deck["deck_no"].ToInt());
                    }
                }
                catch
                {
                    // 坏文件不参与编号统计（正常加载路径会报告它）。
                }
            }
            return maxDeckNo + 1;
        }

        internal static void SaveDeck(JsonData deck, string previousPath = null)
        {
            if (deck == null || !deck.IsObject || !deck.Keys.Contains("deck_no"))
            {
                throw new InvalidDataException("Cannot save a deck without deck_no.");
            }

            string targetPath = GetDeckPath(deck["deck_no"].ToInt());
            File.WriteAllText(targetPath, deck.ToJson());
            if (!string.IsNullOrEmpty(previousPath) &&
                !PathsEqual(previousPath, targetPath) &&
                File.Exists(previousPath))
            {
                File.Delete(previousPath);
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static string GetDeckFormatId(int deckNo)
        {
            foreach (string file in EnumerateDeckFiles())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (deck.IsObject && deck.Keys.Contains("deck_no") &&
                        deck["deck_no"].ToInt() == deckNo)
                    {
                        return ReadFormatId(deck);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning(
                        $"[CustomFormats] 无法检查 {file} 中的卡组元数据：{ex.Message}");
                }
            }
            return CustomFormats.UnlimitedId;
        }

        /// <summary>
        /// 按卡牌内容匹配本地卡组的赛制：「当前玩家卡组」选项没有自己的编号
        /// （内容是主页面装备的卡组），只能拿卡号列表与本地文件逐一比对，
        /// 完全一致才继承它的 format_id；匹配不到按无限制处理。
        /// </summary>
        internal static string MatchFormatIdByCardIds(IEnumerable<int> cardIds)
        {
            if (cardIds == null || !cardIds.Any())
            {
                return CustomFormats.UnlimitedId;
            }
            List<int> target = new List<int>(cardIds);
            target.Sort();

            foreach (string file in EnumerateDeckFiles())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (!deck.IsObject || !deck.Keys.Contains("card_id_array") ||
                        !deck["card_id_array"].IsArray)
                    {
                        continue;
                    }
                    List<int> candidate = new List<int>();
                    foreach (JsonData cardId in deck["card_id_array"])
                    {
                        candidate.Add(cardId.ToInt());
                    }
                    candidate.Sort();
                    if (candidate.SequenceEqual(target))
                    {
                        return ReadFormatId(deck);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning(
                        $"[CustomFormats] 无法匹配 {file} 中的卡组内容：{ex.Message}");
                }
            }
            return CustomFormats.UnlimitedId;
        }

        internal static string ReadFormatId(JsonData deck)
        {
            if (deck != null && deck.IsObject && deck.Keys.Contains("format_id"))
            {
                return CustomFormats.Get(deck["format_id"].ToString()).Id;
            }
            return CustomFormats.UnlimitedId;
        }

        /// <summary>
        /// 卡组自己的主职业（创建卡组时选定并写盘，1-8）。运行时 DeckData 与
        /// 存储 class_id 同源；读不到返回 0。
        /// </summary>
        internal static int GetDeckClassId(int deckNo)
        {
            foreach (string file in EnumerateDeckFiles())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (deck.IsObject && deck.Keys.Contains("deck_no") &&
                        deck["deck_no"].ToInt() == deckNo &&
                        deck.Keys.Contains("class_id"))
                    {
                        int classId = deck["class_id"].ToInt();
                        if (classId >= 1 && classId <= 8)
                        {
                            return classId;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning(
                        $"[CustomFormats] 无法检查 {file} 中的卡组元数据：{ex.Message}");
                }
            }
            return 0;
        }

        internal static void EnsureFormatId(JsonData deck)
        {
            deck["format_id"] = ReadFormatId(deck);
        }

        private static JsonData ToDeckList(IEnumerable<JsonData> decks)
        {
            JsonData deckList = new JsonData();
            foreach (JsonData deck in decks
                .OrderBy(item => item["card_id_array"].Count == 0 ? 1 : 0)
                .ThenBy(GetOrderNumber)
                .ThenBy(item => item["deck_no"].ToInt()))
            {
                deckList.Add(deck);
            }
            return deckList;
        }

        private static int GetOrderNumber(JsonData deck)
        {
            if (deck.Keys.Contains("order_num"))
            {
                int order = deck["order_num"].ToInt();
                if (order > 0)
                {
                    return order;
                }
            }
            return int.MaxValue;
        }
    }
}
