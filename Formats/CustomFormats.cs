using LitJson;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Wizard;

namespace Shadowbus
{
    internal static class CustomFormats
    {
        internal const string UnlimitedId = "unlimited";
        internal const string ModernId = "modern";

        /// <summary>编辑 / 保存卡组时，张数允许超过赛制上限的张数（用户要求 15 张）。</summary>
        internal const int DeckSizeEditOvershoot = 15;

        private static readonly Dictionary<string, CustomFormatDefinition> Definitions =
            new Dictionary<string, CustomFormatDefinition>(StringComparer.OrdinalIgnoreCase);
        private static readonly JsonSerializerSettings FileJsonSettings =
            new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                NullValueHandling = NullValueHandling.Include
            };

        internal static IReadOnlyList<CustomFormatDefinition> All => Definitions.Values
            .OrderBy(definition => definition.Id == UnlimitedId ? 0 :
                definition.Id == ModernId ? 1 : 2)
            .ThenBy(definition => definition.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(definition => definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        internal static CustomFormatDefinition Unlimited => Get(UnlimitedId);

        internal static void Initialize()
        {
            Directory.CreateDirectory(PathHelper.FormatPath);
            // 无限赛制是兜底赛制，不可删除：文件缺失时每次启动自动生成。
            // 其余赛制一律以 Mods/Format 里真实存在的 JSON 为准——内置默认
            // 不再自动重建（此前「摩登赛制」被删除后每次启动都会复活，就是
            // 这里的重建 + Reload 里的 EnsureBuiltIn 双重兜底造成的）。
            WriteDefaultIfMissing(CreateUnlimitedDefinition());
            Reload();
            CustomDeckStore.MigrateLegacyModernDecks();
            CustomDeckStore.MigrateLegacyDeckFilenames();
        }

        internal static void Reload()
        {
            Dictionary<string, CustomFormatDefinition> loadedDefinitions =
                new Dictionary<string, CustomFormatDefinition>(
                    StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(
                PathHelper.FormatPath,
                "*.json",
                SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    CustomFormatDefinition definition = JsonConvert.DeserializeObject<CustomFormatDefinition>(
                        File.ReadAllText(file),
                        FileJsonSettings);
                    definition = Normalize(definition);
                    loadedDefinitions[definition.Id] = definition;
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 加载赛制文件 {file} 失败：{ex.Message}");
                }
            }

            // 列表严格等于磁盘上真实存在的赛制文件：内存不做任何内置兜底
            // （删除的赛制立刻消失；无限赛制由 Initialize 在每次启动时补回）。
            // Get() 对未知 id 的兜底不受影响——引用了已删赛制的卡组按无限制
            // 处理，LoadDeckList 会把这个迁移落盘。
            // 联机赛制以本地文件为最高权威：热重载后不再把房内快照装回内存，
            // 房间判定一律走本地定义（进房/建房时双方已按名字+内容指纹核对）。
            Definitions.Clear();
            foreach (KeyValuePair<string, CustomFormatDefinition> item in loadedDefinitions)
            {
                Definitions[item.Key] = item.Value;
            }
            Plugin.Logger.LogDebug(
                $"[CustomFormats] 已从 " +
                $"{PathHelper.FormatPath} 加载 {Definitions.Count} 个赛制定义。");
        }

        internal static bool ReloadForUi(string uiName)
        {
            try
            {
                Reload();
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[CustomFormats] 为 {uiName} 重新加载赛制文件失败，" +
                    $"保留当前定义：{ex}");
                return false;
            }
        }

        internal static CustomFormatDefinition Get(string id)
        {
            if (!string.IsNullOrWhiteSpace(id) && Definitions.TryGetValue(id, out var definition))
            {
                return definition;
            }
            if (Definitions.TryGetValue(UnlimitedId, out definition))
            {
                return definition;
            }
            return CreateUnlimitedDefinition();
        }

        internal static bool TryGet(string id, out CustomFormatDefinition definition)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                definition = null;
                return false;
            }
            return Definitions.TryGetValue(id, out definition);
        }

        /// <summary>
        /// 赛制内容指纹（SHA-256 前 16 位 hex）：联机握手用它核对双方本地
        /// Mods/Format 文件是否同一版本。不含 Id——「名字一致」由 Id 比对承担，
        /// 指纹只管其余全部字段；CardLimits 键排序，与文件内键顺序无关。
        /// </summary>
        internal static string Fingerprint(CustomFormatDefinition definition)
        {
            if (definition == null)
                return null;
            var sb = new StringBuilder();
            sb.Append(definition.DisplayName ?? string.Empty).Append('\u001f')
                .Append(definition.DeckSizeLimit?.ToString() ?? "-").Append('\u001f')
                .Append(definition.SameCardLimit?.ToString() ?? "-").Append('\u001f')
                .Append(definition.TokenCardTotalLimit?.ToString() ?? "-").Append('\u001f')
                .Append(definition.TokenSameCardLimit?.ToString() ?? "-").Append('\u001f')
                .Append(definition.MaxClassCount?.ToString() ?? "-").Append('\u001f')
                .Append(definition.OffClassCardLimit?.ToString() ?? "-").Append('\u001f')
                .Append(definition.MaxLife?.ToString() ?? "-").Append('\u001f')
                .Append(definition.FirstPlayerEpCompensation?.ToString() ?? "-").Append('\u001f')
                .Append(definition.StartPp?.ToString() ?? "-").Append('\u001f')
                .Append(definition.SecondPlayerPpCompensation?.ToString() ?? "-").Append('\u001f');
            if (definition.CardLimits != null)
            {
                foreach (KeyValuePair<int, int> item in definition.CardLimits.OrderBy(item => item.Key))
                    sb.Append('C').Append(item.Key).Append('=').Append(item.Value).Append(';');
            }

            using (System.Security.Cryptography.SHA256 sha =
                System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        internal static bool IsDeckCompliant(
            JsonData deck,
            CustomFormatDefinition definition,
            out string reason)
        {
            if (deck == null || !deck.IsObject || !deck.Keys.Contains("card_id_array") ||
                !deck["card_id_array"].IsArray)
            {
                reason = "card_id_array is missing";
                return false;
            }

            return IsDeckCompliant(
                deck["card_id_array"].Cast<JsonData>().Select(card => card.ToInt()),
                definition,
                ReadDeckClassId(deck),
                out reason);
        }

        /// <summary>卡组 JSON 里的主职业（class_id，1-8）；读不到或越界返回 0。</summary>
        internal static int ReadDeckClassId(JsonData deck)
        {
            try
            {
                if (deck != null && deck.IsObject && deck.Keys.Contains("class_id"))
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
                    "[CustomFormats] 无法读取卡组 class_id：" + ex.Message);
            }
            return 0;
        }

        internal static bool IsDeckCompliant(
            IEnumerable<int> cardIds,
            CustomFormatDefinition definition,
            out string reason)
        {
            return IsDeckCompliant(cardIds, definition, 0, out reason);
        }

        /// <summary>
        /// P2P 房间选牌校验：按当前生效的房间规则（<see cref="IsDeckAllowedInRoom"/>
        /// 内解析快照）判定卡组能否选入。空卡组放行（交给原版流程）。
        /// </summary>
        internal static bool IsDeckAllowedInRoom(
            DeckData deck,
            out CustomFormatDefinition definition,
            out CustomFormatViolation violation)
        {
            var rules = Server.OnlineRuntime.EffectiveRules;
            definition = rules?.CustomFormat ??
                Get(rules?.CustomFormatId ?? UnlimitedId);
            if (!Server.OnlineRuntime.IsEnabled || deck == null || deck.IsNoCard())
            {
                violation = null;
                return true;
            }

            return IsDeckCompliant(
                deck.GetCardIdList(),
                definition,
                deck.GetDeckClassID(),
                CardMaster.GetInstanceForBattle(),
                out violation);
        }

        /// <param name="exactDeckSize">true（默认）= 卡组张数必须正好等于
        /// deckSizeLimit（使用卡组时的语义）；false = 只限制上限（编辑/保存时的
        /// 语义，允许先凑一部分）。</param>
        internal static bool IsDeckCompliant(
            IEnumerable<int> cardIds,
            CustomFormatDefinition definition,
            int deckClassId,
            out string reason,
            bool exactDeckSize = true)
        {
            definition = definition ?? Unlimited;
            bool needsCardData = definition.SameCardLimit.HasValue ||
                definition.TokenCardTotalLimit.HasValue ||
                definition.TokenSameCardLimit.HasValue ||
                definition.MaxClassCount.HasValue ||
                definition.OffClassCardLimit.HasValue ||
                (definition.CardLimits != null && definition.CardLimits.Count > 0);
            bool compliant = IsDeckCompliant(
                cardIds,
                definition,
                deckClassId,
                needsCardData ? CardMaster.GetInstanceForBattle() : null,
                out CustomFormatViolation violation,
                exactDeckSize);
            reason = violation?.ToLogMessage();
            return compliant;
        }

        /// <param name="deckClassId">卡组自身记录的职业（创建/编辑卡组时选定，
        /// 存于卡组 JSON 的 class_id；1-8，读不到为 0——此时跳过副职业判定）。</param>
        /// <param name="exactDeckSize">true = 张数必须正好等于上限；false = 只限上限。</param>
        internal static bool IsDeckCompliant(
            IEnumerable<int> cardIds,
            CustomFormatDefinition definition,
            int deckClassId,
            CardMaster cardMaster,
            out CustomFormatViolation violation,
            bool exactDeckSize = true)
        {
            List<CustomFormatViolation> violations = CollectViolations(
                cardIds,
                definition,
                deckClassId,
                cardMaster,
                exactDeckSize);
            violation = violations.Count > 0 ? violations[0] : null;
            return violations.Count == 0;
        }

        /// <summary>
        /// 收集卡组的**全部**违规（按固定顺序：张数 → 卡表不可用 → 特殊卡总量 →
        /// 职业数 → 副职业 → 逐卡同名），给「一次性列出所有问题」的界面用。
        /// 判定分支与 IsDeckCompliant 完全同源。
        /// </summary>
        internal static List<CustomFormatViolation> CollectViolations(
            IEnumerable<int> cardIds,
            CustomFormatDefinition definition,
            int deckClassId,
            CardMaster cardMaster,
            bool exactDeckSize = true)
        {
            var violations = new List<CustomFormatViolation>();
            definition = definition ?? Unlimited;
            List<int> cards = cardIds?.ToList() ?? new List<int>();
            if (definition.DeckSizeLimit.HasValue &&
                (exactDeckSize
                    ? cards.Count != definition.DeckSizeLimit.Value
                    : cards.Count > definition.DeckSizeLimit.Value + DeckSizeEditOvershoot))
            {
                violations.Add(new CustomFormatViolation(
                    CustomFormatRule.DeckSize,
                    0,
                    cards.Count,
                    definition.DeckSizeLimit.Value));
            }

            bool needsCardData = definition.SameCardLimit.HasValue ||
                definition.TokenCardTotalLimit.HasValue ||
                definition.TokenSameCardLimit.HasValue ||
                definition.MaxClassCount.HasValue ||
                definition.OffClassCardLimit.HasValue ||
                (definition.CardLimits != null && definition.CardLimits.Count > 0);
            if (!needsCardData)
            {
                return violations;
            }
            if (cardMaster == null)
            {
                violations.Add(new CustomFormatViolation(
                    CustomFormatRule.CardDataUnavailable,
                    0,
                    0,
                    0));
                return violations;
            }

            var resolvedCards = new List<KeyValuePair<int, CardParameter>>(cards.Count);
            foreach (int cardId in cards)
            {
                CardParameter parameter = cardMaster.GetCardParameterFromId(cardId);
                if (parameter == null)
                {
                    // 同类问题只记一次（文案是通用的「暂时无法读取卡牌数据」）。
                    if (!violations.Any(item =>
                        item.Rule == CustomFormatRule.CardDataUnavailable))
                    {
                        violations.Add(new CustomFormatViolation(
                            CustomFormatRule.CardDataUnavailable,
                            cardId,
                            0,
                            0));
                    }
                    continue;
                }
                resolvedCards.Add(
                    new KeyValuePair<int, CardParameter>(cardId, parameter));
            }

            Dictionary<int, int> individualLimits = new Dictionary<int, int>();
            foreach (KeyValuePair<int, int> item in
                definition.CardLimits ?? new Dictionary<int, int>())
            {
                CardParameter parameter = cardMaster.GetCardParameterFromId(item.Key);
                int baseCardId = parameter?.BaseCardId ?? item.Key;
                if (!individualLimits.TryGetValue(baseCardId, out int currentLimit) ||
                    item.Value < currentLimit)
                {
                    individualLimits[baseCardId] = item.Value;
                }
            }

            // 特殊卡总量只统计未登记 cardLimits 的特殊卡：登记过的特殊卡由
            // 自己的单卡限额接管（开口子——即使总量为 0 也允许登记的那几张，
            // 其余未登记的特殊卡照常受总量约束）。
            int tokenTotal = resolvedCards.Count(item =>
                item.Value.IsTokenCard &&
                !individualLimits.ContainsKey(item.Value.BaseCardId));
            if (definition.TokenCardTotalLimit.HasValue &&
                tokenTotal > definition.TokenCardTotalLimit.Value)
            {
                violations.Add(new CustomFormatViolation(
                    CustomFormatRule.TokenCardTotal,
                    0,
                    tokenTotal,
                    definition.TokenCardTotalLimit.Value));
            }

            // 职业统计（中立 ALL=0 与 NONE=10 不算职业）。主职业一律用
            // 传入的 deckClassId（卡组自身记录的职业：运行时 DeckData 与
            // Mods/UnlimitedDecks 的 class_id 同源，不做任何内容推断——
            // 推导方案已按用户要求移除）。主职业读不到（0）时跳过副职业
            // 判定，只打警告，绝不猜一个职业。
            bool hasMainClass = deckClassId >= 1 && deckClassId <= 8;
            if (definition.MaxClassCount.HasValue || definition.OffClassCardLimit.HasValue)
            {
                HashSet<int> classes = new HashSet<int>();
                int offClassCount = 0;
                foreach (KeyValuePair<int, CardParameter> item in resolvedCards)
                {
                    int clan = (int)item.Value.Clan;
                    if (clan >= 1 && clan <= 8)
                    {
                        classes.Add(clan);
                        if (hasMainClass && clan != deckClassId)
                        {
                            offClassCount++;
                        }
                    }
                }
                int classCount = classes.Count;
                if (definition.MaxClassCount.HasValue &&
                    classCount > definition.MaxClassCount.Value)
                {
                    violations.Add(new CustomFormatViolation(
                        CustomFormatRule.MaxClassCount,
                        0,
                        classCount,
                        definition.MaxClassCount.Value));
                }
                if (definition.OffClassCardLimit.HasValue &&
                    hasMainClass &&
                    offClassCount > definition.OffClassCardLimit.Value)
                {
                    violations.Add(new CustomFormatViolation(
                        CustomFormatRule.OffClassCard,
                        deckClassId,
                        offClassCount,
                        definition.OffClassCardLimit.Value));
                }
                if (!hasMainClass && definition.OffClassCardLimit.HasValue)
                {
                    Plugin.Logger.LogWarning(
                        "[CustomFormats] 已跳过 offClassCardLimit：该卡组没有有效主职业。");
                }
            }

            foreach (IGrouping<int, KeyValuePair<int, CardParameter>> group in
                resolvedCards.GroupBy(item => item.Value.BaseCardId))
            {
                int count = group.Count();
                int baseCardId = group.Key;
                bool isToken = group.First().Value.IsTokenCard;
                // cardLimits 登记过的卡完全按单卡限额接管——可高于
                // sameCardLimit / tokenSameCardLimit 的总体限制（放宽），
                // 总体同名检查对它跳过。
                if (individualLimits.TryGetValue(baseCardId, out int individualLimit))
                {
                    if (count > individualLimit)
                    {
                        violations.Add(new CustomFormatViolation(
                            CustomFormatRule.IndividualCard,
                            baseCardId,
                            count,
                            individualLimit));
                    }
                    continue;
                }
                if (isToken && definition.TokenSameCardLimit.HasValue &&
                    count > definition.TokenSameCardLimit.Value)
                {
                    violations.Add(new CustomFormatViolation(
                        CustomFormatRule.TokenSameCard,
                        baseCardId,
                        count,
                        definition.TokenSameCardLimit.Value));
                }
                if (!isToken && definition.SameCardLimit.HasValue &&
                    count > definition.SameCardLimit.Value)
                {
                    violations.Add(new CustomFormatViolation(
                        CustomFormatRule.SameCard,
                        baseCardId,
                        count,
                        definition.SameCardLimit.Value));
                }
            }

            return violations;
        }

        private static void WriteDefaultIfMissing(CustomFormatDefinition definition)
        {
            string file = GetDefinitionPath(definition.Id);
            if (File.Exists(file))
            {
                return;
            }
            File.WriteAllText(
                file,
                JsonConvert.SerializeObject(definition, FileJsonSettings),
                new UTF8Encoding(false));
        }

        private static string GetDefinitionPath(string id)
        {
            return Path.Combine(PathHelper.FormatPath, id + ".json");
        }

        private static CustomFormatDefinition Normalize(CustomFormatDefinition definition)
        {
            if (definition == null)
            {
                throw new InvalidDataException("The format definition is empty.");
            }

            string id = (definition.Id ?? string.Empty).Trim().ToLowerInvariant();
            if (id.Length == 0 || id.Any(character =>
                !(character >= 'a' && character <= 'z') &&
                !(character >= '0' && character <= '9') &&
                character != '-' && character != '_'))
            {
                throw new InvalidDataException(
                    "Format IDs may contain only lowercase ASCII letters, digits, '-' and '_'.");
            }

            ValidateLimit(definition.DeckSizeLimit, "deckSizeLimit");
            ValidateLimit(definition.SameCardLimit, "sameCardLimit");
            ValidateLimit(definition.TokenCardTotalLimit, "tokenCardTotalLimit");
            ValidateLimit(definition.TokenSameCardLimit, "tokenSameCardLimit");
            if (definition.MaxLife.HasValue &&
                (definition.MaxLife.Value < 1 || definition.MaxLife.Value > 999))
            {
                throw new InvalidDataException("maxLife must be between 1 and 999.");
            }
            if (definition.MaxClassCount.HasValue &&
                (definition.MaxClassCount.Value < 1 || definition.MaxClassCount.Value > 8))
            {
                throw new InvalidDataException("maxClassCount must be between 1 and 8.");
            }
            ValidateLimit(definition.OffClassCardLimit, "offClassCardLimit");
            ValidateStartPp(definition.StartPp, "startPp");

            // 旧字段迁移（firstPlayerStartPp/secondPlayerStartPp/firstPlayerExtraEp
            // → startPp/secondPlayerPpCompensation/firstPlayerEpCompensation）。
            // 只读迁移，不写回文件：后攻 = 先攻 + 1 → 补偿开启；后攻 = 先攻 → 关闭；
            // 其余组合无法精确表达，按「后攻更高则开」就近处理并打警告。
            if (!definition.StartPp.HasValue &&
                (definition.LegacyFirstPlayerStartPp.HasValue ||
                    definition.LegacySecondPlayerStartPp.HasValue))
            {
                int legacyFirst = definition.LegacyFirstPlayerStartPp ??
                    definition.LegacySecondPlayerStartPp.Value;
                int legacySecond = definition.LegacySecondPlayerStartPp ?? legacyFirst;
                definition.StartPp = legacyFirst;
                definition.SecondPlayerPpCompensation = legacySecond == legacyFirst + 1;
                if (legacySecond != legacyFirst && legacySecond != legacyFirst + 1)
                {
                    Plugin.Logger.LogWarning(
                        $"[CustomFormats] 赛制 {id}：旧版 firstPlayerStartPp/" +
                        $"secondPlayerStartPp（{legacyFirst}/{legacySecond}）无法" +
                        "精确表达；后攻方现在从 startPp 或 " +
                        "startPp + 1 开始。");
                }
            }
            if (definition.SecondPlayerPpCompensation.HasValue == false)
            {
                definition.SecondPlayerPpCompensation = false;
            }
            if (definition.FirstPlayerEpCompensation.HasValue == false)
            {
                definition.FirstPlayerEpCompensation =
                    definition.LegacyFirstPlayerExtraEp == true;
            }

            Dictionary<int, int> cardLimits = definition.CardLimits ??
                new Dictionary<int, int>();
            if (cardLimits.Any(item => item.Key <= 0 || item.Value < 0))
            {
                throw new InvalidDataException(
                    "cardLimits requires positive card IDs and non-negative limits.");
            }

            definition.Id = id;
            definition.DisplayName = string.IsNullOrWhiteSpace(definition.DisplayName)
                ? id
                : definition.DisplayName.Trim();
            definition.CardLimits = new Dictionary<int, int>(cardLimits);
            return definition;
        }

        private static void ValidateLimit(int? value, string name)
        {
            if (value.HasValue && value.Value < 0)
            {
                throw new InvalidDataException(name + " cannot be negative.");
            }
        }

        private static void ValidateStartPp(int? value, string name)
        {
            if (value.HasValue && (value.Value < 1 || value.Value > 9))
            {
                throw new InvalidDataException(name + " must be between 1 and 9.");
            }
        }

        private static CustomFormatDefinition CreateUnlimitedDefinition()
        {
            return new CustomFormatDefinition
            {
                Id = UnlimitedId,
                DisplayName = "\u65e0\u9650\u8d5b\u5236",
                StartPp = null,
                SecondPlayerPpCompensation = false,
                FirstPlayerEpCompensation = false
            };
        }

    }

    public enum CustomFormatRule
    {
        DeckSize,
        SameCard,
        TokenCardTotal,
        TokenSameCard,
        IndividualCard,
        CardDataUnavailable,
        MaxClassCount,
        OffClassCard
    }

    public sealed class CustomFormatViolation
    {
        public CustomFormatViolation(
            CustomFormatRule rule,
            int cardId,
            int actualCount,
            int limit)
        {
            Rule = rule;
            CardId = cardId;
            ActualCount = actualCount;
            Limit = limit;
        }

        public CustomFormatRule Rule { get; }
        public int CardId { get; }
        public int ActualCount { get; }
        public int Limit { get; }

        internal string ToLogMessage()
        {
            switch (Rule)
            {
                case CustomFormatRule.DeckSize:
                    return $"deck size {ActualCount} does not equal {Limit}";
                case CustomFormatRule.TokenCardTotal:
                    return $"token card count {ActualCount} exceeds {Limit}";
                case CustomFormatRule.CardDataUnavailable:
                    return CardId > 0
                        ? $"card {CardId} is missing from the card master"
                        : "card master is unavailable for format validation";
                case CustomFormatRule.MaxClassCount:
                    return $"deck uses {ActualCount} classes, exceeds {Limit}";
                case CustomFormatRule.OffClassCard:
                    return $"off-class card count {ActualCount} exceeds {Limit}";
                default:
                    return $"card {CardId} count {ActualCount} exceeds {Limit}";
            }
        }
    }

    internal static class CustomFormatViolationText
    {
        internal static string Describe(
            CustomFormatViolation violation,
            CardMaster cardMaster)
        {
            if (violation == null)
            {
                return string.Empty;
            }

            switch (violation.Rule)
            {
                case CustomFormatRule.DeckSize:
                    return $"卡组限定为 {violation.Limit} 张卡牌（当前 {violation.ActualCount} 张）。";
                case CustomFormatRule.SameCard:
                    return
                        $"同名卡牌「{GetCardName(cardMaster, violation.CardId)}」" +
                        $"最多只能放入 {violation.Limit} 张。";
                case CustomFormatRule.TokenCardTotal:
                    return $"特殊卡牌总数最多只能为 {violation.Limit} 张。";
                case CustomFormatRule.TokenSameCard:
                    return
                        $"同名特殊卡牌「{GetCardName(cardMaster, violation.CardId)}」" +
                        $"最多只能放入 {violation.Limit} 张。";
                case CustomFormatRule.IndividualCard:
                    return
                        $"卡牌「{GetCardName(cardMaster, violation.CardId)}」" +
                        $"最多只能放入 {violation.Limit} 张。";
                case CustomFormatRule.MaxClassCount:
                    return $"卡组最多只能包含 {violation.Limit} 个职业（中立卡不计入）。";
                case CustomFormatRule.OffClassCard:
                    return
                        $"副职业卡牌最多只能放入 {violation.Limit} 张" +
                        $"（主职业「{GetClassName(violation.CardId)}」和中立卡不计入）。";
                default:
                    return "暂时无法读取卡牌数据，请稍后重试。";
            }
        }

        private static string GetCardName(CardMaster cardMaster, int cardId)
        {
            CardParameter parameter = cardMaster?.GetCardParameterFromId(cardId);
            return string.IsNullOrEmpty(parameter?.CardName)
                ? cardId.ToString()
                : parameter.CardName;
        }

        private static string GetClassName(int classId)
        {
            if (classId < 1 || classId > 8)
            {
                return classId.ToString();
            }
            try
            {
                string name = GameMgr.GetIns().GetDataMgr().GetClanNameByKey(classId);
                return string.IsNullOrEmpty(name) ? classId.ToString() : name;
            }
            catch (Exception)
            {
                return classId.ToString();
            }
        }
    }

    internal static class CustomFormatContext
    {
        private static string deckEditFormatId = CustomFormats.UnlimitedId;
        private static string roomFormatId = CustomFormats.UnlimitedId;

        internal static string DeckEditFormatId
        {
            get => deckEditFormatId;
            set => deckEditFormatId = CustomFormats.Get(value).Id;
        }

        internal static string RoomFormatId
        {
            get => roomFormatId;
            set => roomFormatId = CustomFormats.Get(value).Id;
        }

        internal static CustomFormatDefinition DeckEditFormat =>
            CustomFormats.Get(DeckEditFormatId);

        internal static CustomFormatDefinition RoomFormat =>
            CustomFormats.Get(RoomFormatId);
    }
}
