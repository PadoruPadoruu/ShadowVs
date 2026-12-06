using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// 卡组编辑 / 卡牌一览的搜索框支持直接搜卡号：关键词拆分后全部是纯数字时，
    /// 改按卡号匹配——每个数字段都要求是卡号或本体卡号（BaseCardId）的子串；
    /// 只要有一个含非数字字符就走原版的名称/技能文本搜索。
    /// </summary>
    internal static class CardNumberSearch
    {
        [HarmonyPatch(
            typeof(UIBase_CardManager),
            nameof(UIBase_CardManager.SelectCardIDInConditionMask))]
        [HarmonyPostfix]
        private static void UIBase_CardManager_SelectCardIDInConditionMask_NumericPostfix(
            IList<int> idList,
            UIBase_CardManager.FilterParameter filterParam,
            IFormatBehavior formatBehaviour,
            ref IList<int> __result)
        {
            string[] tokens = ExtractNumericTokens(filterParam?.Word);
            if (tokens == null)
            {
                return;
            }

            CardMaster cardMaster = formatBehaviour != null
                ? CardMaster.GetInstance(formatBehaviour.CardMasterId)
                : CardMaster.GetInstance(CardMaster.CardMasterId.Default);

            // 与 DeckEdit 的「卡牌范围」筛选同一套逻辑：范围模式选中的时候，
            // 纯数字搜索的结果也要遵守，避免搜出当前范围之外的卡。
            bool modeKnown = DeckCardAvailabilityFilter.TryGetParameterMode(
                filterParam, out DeckCardAvailabilityMode mode);

            List<int> matched = new List<int>();
            foreach (int cardId in idList ?? (IList<int>)Array.Empty<int>())
            {
                CardParameter card = cardMaster?.GetCardParameterFromId(cardId);
                if (card == null)
                {
                    continue;
                }
                if (modeKnown && mode != DeckCardAvailabilityMode.All)
                {
                    bool include = mode == DeckCardAvailabilityMode.Special
                        ? card.IsTokenCard
                        : !card.IsTokenCard;
                    if (!include)
                    {
                        continue;
                    }
                }
                string idText = cardId.ToString();
                string baseText = card.BaseCardId.ToString();
                if (tokens.All(token =>
                    idText.IndexOf(token, StringComparison.Ordinal) >= 0 ||
                    baseText.IndexOf(token, StringComparison.Ordinal) >= 0))
                {
                    matched.Add(cardId);
                }
            }

            __result = matched;
            Plugin.Logger.LogInfo(
                $"[CardNumberSearch] 数字搜索 '{filterParam.Word}' -> {matched.Count} 张卡牌。");
        }

        /// <summary>
        /// 全部词都是纯数字（至少一个词）时返回这些词；否则返回 null 表示走原版搜索。
        /// </summary>
        private static string[] ExtractNumericTokens(string word)
        {
            if (string.IsNullOrWhiteSpace(word))
            {
                return null;
            }
            string[] tokens = word.Trim()
                .Replace('\u3000', ' ')
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens.Any(token => !token.All(char.IsDigit)))
            {
                return null;
            }
            return tokens;
        }
    }
}
