using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Wizard;
using Wizard.DeckCardEdit;

namespace Shadowbus
{
    /// <summary>
    /// 卡牌去重（**只隐藏、不删除**）。
    ///
    /// 规则（用户定的）：**职业、卡名、卡牌效果、卡面文本、卡图** 都一样就是同一张卡，
    /// 同组保留**卡号最小**的那张，其余在所有卡牌列表里隐藏。
    ///   · 卡图按**真正的卡图资源号**（`ResourceCardId`）比，不按包；
    ///   · **闪卡标记参与分组** → 每张卡各留普卡一张、闪卡一张。
    ///
    /// 状态是**全局唯一**的：在卡组编辑里切到「关闭去重」，卡牌一览/分解界面也是关闭状态；
    /// 并且写进 `Mods/DedupState.json`，重启游戏后保持。
    /// 默认**开启**。
    /// </summary>
    internal static class CardDedupFilter
    {
        private static readonly string StatePath = Path.Combine("Mods", "DedupState.json");

        internal static readonly HashSet<int> Hidden = [];

        private static bool _enabled = true;
        private static bool _loaded;

        internal static bool Enabled
        {
            get
            {
                EnsureLoaded();
                return _enabled;
            }
        }

        internal static bool IsHidden(int cardId)
        {
            if (cardId <= 0)
            {
                return false;
            }

            EnsureLoaded();
            return _enabled && Hidden.Contains(cardId);
        }

        /// <summary>第一次用到时读盘（默认开启）。</summary>
        /// <summary>
        /// Remove hidden (de-duplicated) card ids from a list produced by the engine.
        /// Sorting/filtering alone is not enough - the list itself has to be stripped, and it has to
        /// happen in the method that PRODUCES the ids: UIBase_CardManager.SelectAllCardIDInConditionMask
        /// (the only caller of which is CardAllListUI.GetFilteringIDList).
        /// </summary>
        internal static void Strip(IList<int> ids)
        {
            if (ids == null || ids.Count == 0)
            {
                return;
            }

            EnsureLoaded();
            if (!_enabled || Hidden.Count == 0)
            {
                return;
            }

            try
            {
                for (int i = ids.Count - 1; i >= 0; i--)
                {
                    if (Hidden.Contains(ids[i]))
                    {
                        ids.RemoveAt(i);
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Dedup] 剥离失败：{exception.Message}");
            }
        }
        private static void EnsureLoaded()
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                if (File.Exists(StatePath))
                {
                    string text = File.ReadAllText(StatePath).Trim();
                    _enabled = text != "0" && !text.Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Dedup] 读取去重开关失败（按开启处理）：{exception.Message}");
            }

            if (_enabled)
            {
                BuildHiddenSet();
            }
        }

        internal static void SetEnabled(bool enabled)
        {
            EnsureLoaded();

            if (enabled == _enabled)
            {
                // 「已经是这个状态」＝无变化，重复调用会重复打：降为 Debug。
                Plugin.Logger.LogDebug($"[Dedup] 去重已经是「{(enabled ? "开启" : "关闭")}」状态。");
                return;
            }

            _enabled = enabled;
            Hidden.Clear();

            if (enabled)
            {
                BuildHiddenSet();
            }

            try
            {
                File.WriteAllText(StatePath, enabled ? "1" : "0");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Dedup] 保存去重开关失败：{exception.Message}");
            }

            Plugin.Logger.LogInfo(
                $"[Dedup] 去重已{(enabled ? "开启" : "关闭")}：" +
                (enabled ? $"隐藏 {Hidden.Count} 张重复卡（不删除）。" : "列表恢复显示全部卡。"));
        }

        /// <summary>算出「同组里除最小卡号以外」的卡号。</summary>
        private static void BuildHiddenSet()
        {
            try
            {
                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                List<CardParameter> cards = master?.GetAllParameters()?
                    .Where(card => card != null && card.CardId > 0)
                    .OrderBy(card => card.CardId)
                    .ToList();

                if (cards == null || cards.Count == 0)
                {
                    return;
                }

                Dictionary<string, int> smallest = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (CardParameter card in cards)
                {
                    string key = DedupKey(card);
                    if (key == null)
                    {
                        continue;
                    }

                    if (!smallest.TryGetValue(key, out int current) || card.CardId < current)
                    {
                        smallest[key] = card.CardId;
                    }
                }

                foreach (CardParameter card in cards)
                {
                    string key = DedupKey(card);
                    if (key != null && smallest.TryGetValue(key, out int keep) && keep != card.CardId)
                    {
                        Hidden.Add(card.CardId);
                    }
                }

                List<int> hiddenIds = new List<int>(Hidden);
                hiddenIds.Sort();
                Plugin.Logger.LogInfo(
                    $"[Dedup] 重复卡分组完成：隐藏 {hiddenIds.Count} 张" +
                    (hiddenIds.Count > 0
                        ? $"（样本 {string.Join(", ", hiddenIds.GetRange(0, Math.Min(8, hiddenIds.Count)))}）"
                        : string.Empty) +
                    "。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Dedup] 计算重复卡失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 分组键 = 职业 + 卡名 + 卡牌效果 + 卡面文本 + **真正的卡图资源号** + **闪卡标记**。
        /// 字段读不出来就返回 null（宁可不隐藏，也不误并）。
        /// </summary>
        private static string DedupKey(CardParameter card)
        {
            if (card == null || card.CardId <= 0)
            {
                return null;
            }

            try
            {
                StringBuilder key = new StringBuilder(320);
                void Add(string name, object value) =>
                    key.Append(name).Append('=').Append(value ?? string.Empty).Append('\u0001');

                Add("clan", card.Clan);
                Add("name", SafeText(() => card.CardName));
                Add("foil", card.IsFoil ? 1 : 0);          // 普卡/闪卡各留一张
                Add("art", card.ResourceCardId);           // 真正的卡图资源号
                // 卡面文本：先归一化掉版本角标再比。同一张卡的弹数复刻版文本只差
                // 「依露伽诺[3]」vs「依露伽诺[-]」这种排版记号（[-]=通用版，[n]=第 n 弹），
                // 语义完全相同——不归一的话复刻卡就因为一个角标并不到一起（810841010/810841140 实测漏网）。
                Add("text", NormalizeVersionTags(SafeText(() => card.SkillDescription)));
                Add("evoText", NormalizeVersionTags(SafeText(() => card.EvoSkillDescription)));
                Add("charType", card.CharType);
                Add("rarity", card.Rarity);
                Add("cost", card.Cost);
                Add("atk", card.Atk);
                Add("life", card.Life);
                Add("evoAtk", card.EvoAtk);
                Add("evoLife", card.EvoLife);
                Add("skill", card.Skill);
                Add("timing", card.SkillTiming);
                Add("condition", card.SkillCondition);
                Add("target", card.SkillTarget);
                // SkillOption 不进键：里面的 card_id 指向变身/召唤目标，复刻卡指向各自的 token 副本
                // （114641011→800644030 vs 810641201→800644120），比较它会把同名同图的复刻卡拆成两组。
                Add("preprocess", card.SkillPreprocess);
                Add("effects", string.Join("|", card.SkillEffectPath ?? Array.Empty<string>()));
                Add("se", string.Join("|", card.SkillSe ?? Array.Empty<string>()));
                Add("evoS", string.Join("|", card.EvoSkillEffectPath ?? Array.Empty<string>()));
                Add("evoSe", string.Join("|", card.EvoSkillSe ?? Array.Empty<string>()));

                return key.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string SafeText(Func<string> read)
        {
            try
            {
                return read() ?? string.Empty;
            }
            catch (Exception)
            {
                // 文本还没加载时原版 getter 会抛 KeyNotFoundException。
                return string.Empty;
            }
        }

        /// <summary>
        /// 归一化卡面文本里的版本角标：去掉「[-]」「[3]」这类弹数/通用版排版记号再比较。
        /// 只删紧跟在标记结构里的短方括号段（[n] 或 [-]），不碰真正的文本内容。
        /// </summary>
        private static string NormalizeVersionTags(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            return System.Text.RegularExpressions.Regex.Replace(text, @"\[(?:\d{1,2}|-)\]", string.Empty);
        }
    }

    /// <summary>
    /// 「分解」相关入口的变暗/禁用。做法就是游戏自己的**灰版对象**那套
    /// （<see cref="HomeMenuPatches.Dim"/>：同层找 `&lt;名字&gt;_grey`，找到就切过去，
    /// 找不到才退回 `SetObjectToGrey` + 关整棵子树的 BoxCollider + 清 onClick）。
    ///
    /// 定位方式用"按名字/文字扫描"（实测这种扫描**确实能到达**按钮；挂具体界面方法的钩子反而没生效）：
    ///   · 卡牌一览顶部的 `AnchorT/ButtonSellAll`（文字「分解卡牌」）
    ///   · 选择分解模式对话框里的「分解多余卡牌 / 分解选中卡牌」
    /// 另外把三个进入分解流程的方法直接拦掉（双保险）。
    /// </summary>
    internal static class CardUiPatches
    {
        private static float _nextSweepAt;

        private static readonly HashSet<int> Dimmed = [];

        internal static void Tick()
        {
            if (Time.realtimeSinceStartup < _nextSweepAt)
            {
                return;
            }

            _nextSweepAt = Time.realtimeSinceStartup + 0.5f;

            try
            {
                foreach (UIButton button in UnityEngine.Object.FindObjectsOfType<UIButton>())
                {
                    if (button == null)
                    {
                        continue;
                    }

                    // 提示浮层（Wizard.FirstTips）内部一律不压：那是「点哪里都翻页」的浮层，
                    // 按钮子树里就带着整页说明文字，只要文字里出现「分解」等关键词，
                    // 整棵子树就会被 SetObjectToGrey 关掉 collider —— 浮层看着变暗、点不动。
                    if (button.GetComponentInParent<Wizard.FirstTips>() != null)
                    {
                        continue;
                    }

                    string name = button.name;
                    UILabel label = button.GetComponentInChildren<UILabel>(true);
                    string text = label != null ? label.text : null;

                    bool isDestruct =
                        name.IndexOf("SellAll", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (!string.IsNullOrEmpty(text) && text.IndexOf("分解", StringComparison.Ordinal) >= 0);

                    // 「自动编成」点击后走 auto_deck/create 联机接口，离线必崩 —— 同样压暗禁点。
                    bool isAutoDeck =
                        name.IndexOf("AutoDeck", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (!string.IsNullOrEmpty(text) &&
                         (text.Contains("自动编成") || text.Contains("自動編成")));

                    // 「复制募集文章」：对战室每个玩家面板一个（RoomPlayerDisplayBase）+ 自订赛事邀请页
                    // （GatheringInvite），全是生成联机募集文案用的 —— 离线单机里没意义，全部压暗禁点。
                    bool isInviteCopy =
                        !string.IsNullOrEmpty(text) &&
                        (text.Contains("复制募集文章") || text.Contains("複製募集文章"));

                    if (!isDestruct && !isAutoDeck && !isInviteCopy)
                    {
                        continue;
                    }

                    // 已经压过的就不再重复（重复调用 Dim 幂等，但日志会刷）。
                    if (Dimmed.Add(button.GetInstanceID()))
                    {
                        Plugin.Logger.LogDebug($"[Dedup] 压暗禁用按钮「{button.name}」（原版 SetObjectToGrey）");
                    }

                    HomeMenuPatches.Dim(button);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[Dedup] 分解按钮扫描失败：{exception.Message}");
            }
        }

        internal static void DimDestruct(Transform start)
        {
            if (start != null)
            {
                HomeMenuPatches.Dim(start);
            }
        }

        internal static void DimDestructEverywhere()
        {
            Tick();
        }

        [HarmonyLib.HarmonyPatch(typeof(CardAllListUI), "OpenSelectDestructMode")]
        [HarmonyLib.HarmonyPrefix]
        public static bool CardAllListUI_OpenSelectDestructMode_Prefix()
        {
            return false;
        }

        [HarmonyLib.HarmonyPatch(typeof(CardAllListUI), "StartDestructAll")]
        [HarmonyLib.HarmonyPrefix]
        public static bool CardAllListUI_StartDestructAll_Prefix()
        {
            return false;
        }

        [HarmonyLib.HarmonyPatch(typeof(CardAllListUI), "OpenSellAllDialog")]
        [HarmonyLib.HarmonyPrefix]
        public static bool CardAllListUI_OpenSellAllDialog_Prefix()
        {
            return false;
        }

        /// <summary>「自动编成」的点击入口也直接拦掉（双保险：按钮没压到也点不动）。</summary>
        [HarmonyLib.HarmonyPatch(typeof(DeckCreateMenuUI), "OnClickAutoDeck")]
        [HarmonyLib.HarmonyPrefix]
        public static bool DeckCreateMenuUI_OnClickAutoDeck_Prefix()
        {
            return false;
        }

        /// <summary>对战室玩家面板上的「复制募集文章」点击入口直接拦掉（双保险）。</summary>
        [HarmonyLib.HarmonyPatch(typeof(Wizard.RoomMatch.RoomPlayerDisplayBase), "OnClickCopyInviteTextButton")]
        [HarmonyLib.HarmonyPrefix]
        public static bool RoomPlayerDisplayBase_OnClickCopyInviteTextButton_Prefix()
        {
            return false;
        }

        /// <summary>自订赛事邀请页的「复制募集文章」点击入口直接拦掉（双保险）。</summary>
        [HarmonyLib.HarmonyPatch(typeof(GatheringInvite), "CopyInviteText")]
        [HarmonyLib.HarmonyPrefix]
        public static bool GatheringInvite_CopyInviteText_Prefix()
        {
            return false;
        }

        /// <summary>列出前几个被隐藏的卡号（便于判断分组是否真的算出了重复）。</summary>
        private static string SampleHidden()
        {
            try
            {
                List<int> ids = new List<int>(CardDedupFilter.Hidden);
                ids.Sort();
                return ids.Count == 0 ? "（无）" : string.Join(", ", ids.GetRange(0, Math.Min(8, ids.Count)));
            }
            catch (Exception)
            {
                return "?";
            }
        }
    }
}