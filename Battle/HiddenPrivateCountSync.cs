using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 手牌私有计数的跨端申报（奥义 / 解放奥义倒计时、吟唱计数）。
///
/// 一、这类计数为什么会丢
///
/// 原生联机里，卡的私有计数靠两套机制跨端：
///   ① <c>RegisterAlter</c> 家族（spellboost / unionburst / cost / atk / life / fusion / attach）
///      —— 客户端申报、服务器中转、对手端重建时投影；
///   ② 双端各自执行同一个技能 —— 只要两边都有这张卡的真对象，算出来就一样。
///
/// 但对手手牌里的卡在接收端只是 dummy（<c>DUMMY_CARD_ID = 100011010</c> 哥布林占位），
/// 机制 ② 没有对象可执行，机制 ① 又缺对应的寄存器类，于是计数在对手端永远停在基值：
///
///   · <c>Skill_change_skybound_art_count</c>（Assembly-CSharp:84179，基值 10）
///     / <c>Skill_change_super_skybound_art_count</c>（:84211，基值 15）
///     —— 有 <c>NetworkSkill_change_super_skybound_art_count</c>(:71424)，但它只调
///     <c>CallOnChangeUnionBurstAndSkyboundArt</c> 刷 UI，**不发任何寄存器**；
///   · <c>Skill_chant_count_change</c>（:84342）—— 连 Network 变体都没有。
///
/// 对照 <c>NetworkSkill_change_union_burst_count</c>(:69821)：它在构造函数里挂
/// <c>OnSkillEnd</c>，条件满足时 <c>RegisterChangeUnionBurstCount</c>——
/// 这就是原生为「对手看不到的卡的计数变化」准备的那一格。skybound / chant 缺的正是它。
///
/// 二、修法（不新增协议概念）
///
/// 补上两个与 <c>RegisterChangeUnionBurstCount</c>(:161296) **完全同构**的寄存器，
/// 载荷沿用原生 <c>type=add</c> + 一个键：
///
///     {"type":"add", "skyboundArt":"s&lt;累计减少次数&gt;", "attachTarget":…, "idx":[…]}
///     {"type":"add", "setChantCount":"s&lt;当前吟唱值&gt;",  "attachTarget":…, "idx":[…]}
///
/// 服务端折叠进 knownList 条目（<c>HiddenAlterBridge</c>），接收端用**原生字段**
/// <c>NetworkParameter.skyboundArt</c>(:154939) / <c>setChantCount</c>(:154933)
/// 读取，走 <c>InheritedSkillValue</c>(:160178) 的 modifier 路径 —— 客户端零改动。
///
/// 为什么用绝对值（`s` 前缀）而不是增量：register 在 <c>OrderListCreate</c> 时才随下一条
/// 报文化，期间可能跨多条消息；绝对值让「后到覆盖先到」天然幂等，不会因为丢一条就永久错拍。
///
/// 三、只由真持有者申报
///
/// 两个补丁都要求 <c>ownerCard.IsPlayer == true</c> 且目标卡 <c>IsPlayer == true</c>。
/// 接收端回放对手的卡时 <c>IsPlayer</c> 为 false，因此不会反向污染服务端账本；
/// 对手自己的卡由对手进程自己申报。
/// </summary>
internal static class HiddenPrivateCountSync
{
    private const int MaxLogs = 40;
    private const int MaxTracked = 512;
    private static int _logs;

    // ── 已申报值（同一份记账也供 PrivateStateAutoSync 出站自检使用） ──────────
    //
    // 语义与接收端逐字对齐：
    //   skyboundArt = 累计减少次数（SkyboundArtCountAddModifier(-value)）
    //   chant       = 当前吟唱值（ChantCountSetModifier(value)）
    //   unionburst  = 累计减少次数（UnionBurstCountAddModifier(-value)）

    private static readonly Dictionary<long, int> LastSkybound = new Dictionary<long, int>();
    private static readonly Dictionary<long, int> LastChant = new Dictionary<long, int>();
    private static readonly Dictionary<long, int> LastUnionburst = new Dictionary<long, int>();

    private static long Key(int index, int cardId)
    {
        return ((long)index << 32) ^ (uint)cardId;
    }

    internal static bool TryGetReportedSkybound(int index, int cardId, out int ticks)
    {
        return LastSkybound.TryGetValue(Key(index, cardId), out ticks);
    }

    internal static bool TryGetReportedChant(int index, int cardId, out int value)
    {
        return LastChant.TryGetValue(Key(index, cardId), out value);
    }

    internal static bool TryGetReportedUnionburst(int index, int cardId, out int ticks)
    {
        return LastUnionburst.TryGetValue(Key(index, cardId), out ticks);
    }

    internal static void MarkReportedSkybound(int index, int cardId, int ticks)
    {
        if (LastSkybound.Count > MaxTracked)
            LastSkybound.Clear();
        LastSkybound[Key(index, cardId)] = ticks;
    }

    internal static void MarkReportedChant(int index, int cardId, int value)
    {
        if (LastChant.Count > MaxTracked)
            LastChant.Clear();
        LastChant[Key(index, cardId)] = value;
    }

    internal static void MarkReportedUnionburst(int index, int cardId, int ticks)
    {
        if (LastUnionburst.Count > MaxTracked)
            LastUnionburst.Clear();
        LastUnionburst[Key(index, cardId)] = ticks;
    }

    internal static void ResetReporting()
    {
        LastSkybound.Clear();
        LastChant.Clear();
        LastUnionburst.Clear();
    }

    // ── 寄存器：与 RegisterChangeUnionBurstCount 同构 ────────────────────────

    /// <summary>
    /// 奥义 / 解放奥义累计减少次数。
    ///
    /// 接收端 <c>InheritedSkillValue</c>(:160178) 把同一个值**同时**减给
    /// <c>SkyboundArtCountAddModifier</c> 与 <c>SuperSkyboundArtCountAddModifier</c>，
    /// 所以这里只报一个数（两者基值差 5，但减少量恒等）。
    /// </summary>
    private sealed class RegisterChangeSkyboundArtCount : RegisterAlter
    {
        private readonly int _ticks;

        internal RegisterChangeSkyboundArtCount(
            List<BattleCardBase> cards, SkillBase skill, int ticks)
            : base(cards, skill)
        {
            base.IndexList = new List<int>();
            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    BattleCardBase card = cards[i];
                    if (card != null && !base.IndexList.Contains(card.Index))
                        base.IndexList.Add(card.Index);
                }
            }

            _ticks = ticks;
            IsSelf = skill != null && skill.SkillPrm != null && skill.SkillPrm.ownerCard.IsPlayer;
        }

        public override Dictionary<string, object> MakeSendData()
        {
            Dictionary<string, object> data = base.MakeSendData();
            data.Add(ActionBaseParameter.type.ToString(), ActionBaseParameter.add.ToString());
            // s = set 绝对值；服务端 HiddenAlterBridge 解析后写进 knownList.skyboundArt。
            data.Add("skyboundArt", "s" + _ticks);
            return MakeAttachTarget(data);
        }
    }

    /// <summary>
    /// 吟唱计数（绝对值）。接收端 <c>NetworkParameter.setChantCount</c> →
    /// <c>CardDataModel.SetChantCount</c> → <c>ChantCountSetModifier</c>，语义就是「设成多少」。
    /// </summary>
    private sealed class RegisterChangeChantCount : RegisterAlter    {
        private readonly int _value;

        internal RegisterChangeChantCount(
            List<BattleCardBase> cards, SkillBase skill, int value)
            : base(cards, skill)
        {
            base.IndexList = new List<int>();
            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    BattleCardBase card = cards[i];
                    if (card != null && !base.IndexList.Contains(card.Index))
                        base.IndexList.Add(card.Index);
                }
            }

            _value = value;
            IsSelf = skill != null && skill.SkillPrm != null && skill.SkillPrm.ownerCard.IsPlayer;
        }

        public override Dictionary<string, object> MakeSendData()
        {
            Dictionary<string, object> data = base.MakeSendData();
            data.Add(ActionBaseParameter.type.ToString(), ActionBaseParameter.add.ToString());
            data.Add("setChantCount", "s" + _value);
            return MakeAttachTarget(data);
        }
    }

    /// <summary>
    /// 连携（union burst）累计减少次数（绝对值）。
    ///
    /// 原生 <c>RegisterChangeUnionBurstCount</c>(:161296) 是存在的，但**只在目标不是
    /// 手牌自身**时才发（<c>NetworkSkill_change_union_burst_count</c> 构造函数：
    /// <c>if (!(ApplyingTargetFilter is SkillTargetHandSelfFilter) && …)</c>）。
    /// 而「这张卡在手中，每使用一张卡连携计数-1」恰恰就是 <c>SkillTargetHandSelfFilter</c>
    /// —— 和费用、解放奥义一样的「官方服务器自己算，不需要客户端上报」假设，
    /// 在转发式服务器下必然丢失。这里补一条绝对值申报，与服务端 <c>s</c> 前缀对齐。
    /// </summary>
    private sealed class RegisterChangeUnionBurstAbsolute : RegisterAlter
    {
        private readonly int _ticks;

        internal RegisterChangeUnionBurstAbsolute(
            List<BattleCardBase> cards, SkillBase skill, int ticks)
            : base(cards, skill)
        {
            base.IndexList = new List<int>();
            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    BattleCardBase card = cards[i];
                    if (card != null && !base.IndexList.Contains(card.Index))
                        base.IndexList.Add(card.Index);
                }
            }

            _ticks = ticks;
            IsSelf = skill != null && skill.SkillPrm != null && skill.SkillPrm.ownerCard.IsPlayer;
        }

        public override Dictionary<string, object> MakeSendData()
        {
            Dictionary<string, object> data = base.MakeSendData();
            data.Add(ActionBaseParameter.type.ToString(), ActionBaseParameter.add.ToString());
            data.Add("unionburst", "s" + _ticks);
            return MakeAttachTarget(data);
        }
    }

    // ── 补丁 1 / 2：奥义、解放奥义 ──────────────────────────────────────────

    [HarmonyPatch(typeof(Skill_change_skybound_art_count), "Start")]
    [HarmonyPostfix]
    private static void SkyboundArtPostfix(SkillBase __instance, SkillBase.CallParameter parameter)
    {
        ReportSkybound(__instance, parameter);
    }

    [HarmonyPatch(typeof(NetworkSkill_change_super_skybound_art_count), "Start")]
    [HarmonyPostfix]
    private static void SuperSkyboundArtPostfix(SkillBase __instance, SkillBase.CallParameter parameter)
    {
        ReportSkybound(__instance, parameter);
    }

    // ── 补丁 3：吟唱 ────────────────────────────────────────────────────────

    [HarmonyPatch(typeof(Skill_chant_count_change), "Start")]
    [HarmonyPostfix]
    private static void ChantCountPostfix(SkillBase __instance, SkillBase.CallParameter parameter)
    {
        ReportChant(__instance, parameter);
    }

    // ── 补丁 4：连携（union burst） ──────────────────────────────────────────

    // NetworkSkill_change_union_burst_count 覆写了 Start 但第一句就是 base.Start(parameter)，
    // 因此挂在基类上即可同时覆盖两个变体（基类方法体被调用时同样会走 Postfix）。
    [HarmonyPatch(typeof(Skill_change_union_burst_count), "Start")]
    [HarmonyPostfix]
    private static void UnionBurstPostfix(SkillBase __instance, SkillBase.CallParameter parameter)
    {
        ReportUnionBurst(__instance, parameter);
    }

    // ── 申报 ────────────────────────────────────────────────────────────────

    private static void ReportSkybound(SkillBase skill, SkillBase.CallParameter parameter)
    {
        try
        {
            NetworkBattleManagerBase mgr = GetReporter(skill, parameter);
            if (mgr == null)
                return;

            // 每张卡的减少量可能不同 —— 按 ticks 分组，一组一条寄存器。
            var byTicks = new Dictionary<int, List<BattleCardBase>>();
            int total = 0;
            foreach (BattleCardBase card in parameter.targetCards)
            {
                if (card == null || !card.IsPlayer)
                    continue;

                int ticks = GetSkyboundTicks(card);
                if (ticks <= 0)
                    continue; // 没减过就不用申报，别给对手端塞无意义条目。

                if (TryGetReportedSkybound(card.Index, card.CardId, out int previous) && previous == ticks)
                    continue; // 本条链路已经报过同一个值。

                MarkReportedSkybound(card.Index, card.CardId, ticks);

                if (!byTicks.TryGetValue(ticks, out List<BattleCardBase> group))
                {
                    group = new List<BattleCardBase>();
                    byTicks[ticks] = group;
                }
                group.Add(card);
                total++;
            }

            if (total == 0)
                return;

            foreach (KeyValuePair<int, List<BattleCardBase>> pair in byTicks)
            {
                mgr.RegisterActionManager.Add(
                    new RegisterChangeSkyboundArtCount(pair.Value, skill, pair.Key));
            }

            Log($"skyboundArt 申报：{total} 张，减少量={string.Join(",", KeySet(byTicks))}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[HiddenCountSync] skybound 申报异常（忽略）：" + ex.Message);
        }
    }

    private static void ReportChant(SkillBase skill, SkillBase.CallParameter parameter)
    {
        try
        {
            NetworkBattleManagerBase mgr = GetReporter(skill, parameter);
            if (mgr == null)
                return;

            // 吟唱值逐卡不同，一张一条（同值的合并）。
            var byValue = new Dictionary<int, List<BattleCardBase>>();
            int total = 0;
            foreach (BattleCardBase card in parameter.targetCards)
            {
                if (card == null || !card.IsPlayer)
                    continue;

                int value = card.ChantCount;
                if (value < 0)
                    continue;

                if (TryGetReportedChant(card.Index, card.CardId, out int previous) && previous == value)
                    continue;

                MarkReportedChant(card.Index, card.CardId, value);

                if (!byValue.TryGetValue(value, out List<BattleCardBase> group))
                {
                    group = new List<BattleCardBase>();
                    byValue[value] = group;
                }
                group.Add(card);
                total++;
            }

            if (total == 0)
                return;

            foreach (KeyValuePair<int, List<BattleCardBase>> pair in byValue)
            {
                mgr.RegisterActionManager.Add(
                    new RegisterChangeChantCount(pair.Value, skill, pair.Key));
            }

            Log($"setChantCount 申报：{total} 张，吟唱值={string.Join(",", KeySet(byValue))}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[HiddenCountSync] chant 申报异常（忽略）：" + ex.Message);
        }
    }

    private static void ReportUnionBurst(SkillBase skill, SkillBase.CallParameter parameter)
    {
        try
        {
            NetworkBattleManagerBase mgr = GetReporter(skill, parameter);
            if (mgr == null)
                return;

            var byTicks = new Dictionary<int, List<BattleCardBase>>();
            int total = 0;
            foreach (BattleCardBase card in parameter.targetCards)
            {
                if (card == null || !card.IsPlayer)
                    continue;

                int ticks;
                try
                {
                    ticks = Skill_change_union_burst_count.DEFAULT_UNION_BURST_COUNT
                            - card.SkillApplyInformation.UnionBurstCount;
                }
                catch (Exception)
                {
                    continue;
                }

                if (ticks <= 0)
                    continue; // 没减过就不用申报。

                if (TryGetReportedUnionburst(card.Index, card.CardId, out int previous) && previous == ticks)
                    continue;

                MarkReportedUnionburst(card.Index, card.CardId, ticks);

                if (!byTicks.TryGetValue(ticks, out List<BattleCardBase> group))
                {
                    group = new List<BattleCardBase>();
                    byTicks[ticks] = group;
                }
                group.Add(card);
                total++;
            }

            if (total == 0)
                return;

            foreach (KeyValuePair<int, List<BattleCardBase>> pair in byTicks)
            {
                mgr.RegisterActionManager.Add(
                    new RegisterChangeUnionBurstAbsolute(pair.Value, skill, pair.Key));
            }

            Log($"unionburst 申报：{total} 张，减少量={string.Join(",", KeySet(byTicks))}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[HiddenCountSync] unionburst 申报异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>
    /// 申报前置：必须是真的联机对局 + 本方持有者 + 非虚拟战斗。
    /// 接收端回放（<c>ownerCard.IsPlayer == false</c>）在这里被挡掉，不会反向污染。
    /// </summary>
    private static NetworkBattleManagerBase GetReporter(
        SkillBase skill, SkillBase.CallParameter parameter)
    {
        if (skill == null || parameter == null)
            return null;

        BattleManagerBase battleMgr = BattleManagerBase.GetIns();
        NetworkBattleManagerBase networkMgr = battleMgr as NetworkBattleManagerBase;
        if (networkMgr == null || battleMgr.IsVirtualBattle)
            return null;

        BattleCardBase owner = skill.SkillPrm == null ? null : skill.SkillPrm.ownerCard;
        if (owner == null || !owner.IsPlayer)
            return null;

        return networkMgr;
    }

    private static int GetSkyboundTicks(BattleCardBase card)
    {
        try
        {
            if (card.HasSuperSkyboundArt)
            {
                int remain = card.SkillApplyInformation.SuperSkyboundArtCount;
                int ticks = Skill_change_super_skybound_art_count.DEFAULT_SUPER_SKYBOUND_ART_COUNT - remain;
                return ticks > 0 ? ticks : 0;
            }

            if (card.HasSkyboundArt)
            {
                int remain = card.SkillApplyInformation.SkyboundArtCount;
                int ticks = Skill_change_skybound_art_count.DEFAULT_SKYBOUND_ART_COUNT - remain;
                return ticks > 0 ? ticks : 0;
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[HiddenCountSync] 读取 skybound 计数失败：" + ex.Message);
        }

        return 0;
    }

    private static IEnumerable<string> KeySet(Dictionary<int, List<BattleCardBase>> map)
    {
        foreach (KeyValuePair<int, List<BattleCardBase>> pair in map)
            yield return pair.Key.ToString();
    }

    private static void Log(string message)
    {
        if (_logs >= MaxLogs)
            return;
        _logs++;
        Plugin.Logger.LogInfo("[HiddenCountSync] " + message);
    }
}
