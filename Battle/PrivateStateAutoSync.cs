using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 手牌私有状态的**出站自检**：报文组装前，把「本端手牌的真实状态」与
/// 「已经申报过的状态」对一遍，把所有没报上去的差异补成 alter 寄存器。
///
/// 一、为什么需要这一层
///
/// 原生协议把「对手看不到的卡」的状态变更，全部压在同一条上行通道上：
///
///     RegisterAlter 家族 → orderList → 官方服务器 → knownList → 接收端重构
///
/// 而每个字段各自有一个「要不要发」的判定：
///
///   · <c>RegisterAttach</c>（atk/life/clan/tribe/附着）—— 由
///     <c>NetworkBattleSetupCardEvent</c> 在 <c>OnSkillEnd</c> 上统一挂，覆盖完整；
///   · <c>RegisterSpellboost</c> —— <c>AddSettingExecOrder</c>(:162016) 无条件构造；
///   · <c>RegisterCostChangeCard</c> —— 走 <c>NetworkSkill_cost_change.IsSend()</c>(:70143)，
///     **手牌未公开时直接 return false**；
///   · <c>RegisterChangeUnionBurstCount</c> —— 构造函数显式跳过
///     <c>SkillTargetHandSelfFilter</c>(:69828)，即「手牌自身」的连携递减不发；
///   · skyboundArt / superSkyboundArt / chant —— **协议里连寄存器类都没有**。
///
/// 这几处缺失的共同理由是同一句话：**官方服务器自己跑游戏逻辑，不需要客户端告诉它**。
/// 我们是转发式服务器，服务器不跑对局逻辑，于是这些字段在对手端永远停在基值。
///
/// 逐字段补通道能解决今天已知的五个字段，但解决不了「下一次又是哪张卡」——
/// 缺口的成因是**没有一处代码对「手牌状态」负总责**。本类补的就是这个总责：
/// 不管状态是被哪个技能、哪条异步回调、哪次内部 modifier 改的，只要
/// **出站这一刻它和上次申报的不一样**，就会被补报。
///
/// 二、为什么挂在 MakePlayActionsSendCardData
///
/// <c>SendCardDataMaker.MakePlayActionsSendCardData</c>(:167128) 是**唯一**的非 Echo
/// 出站组装入口（全库两个 <c>MakeCommonSendAndEchoCardData</c> 调用点之一，另一个
/// 是 Echo）。它在方法末尾调 <c>ClearRegisterCards()</c>，说明「进这个方法时补的
/// 寄存器」一定会被本条报文的 <c>OrderListCreate</c>(:167353) 收走、随后清空——
/// 正是「本条动作的附带状态」该有的生命周期。
///
/// 不挂 <c>MakeCommonSendAndEchoCardData</c>：那会把 Echo 也覆盖进来，而 Echo 是
/// 纯回执（已在 <c>SocketIoServer.NonRelayedClientUris</c> 里被服务端消费掉、不下发），
/// 给它补寄存器纯属噪声。
///
/// 三、语义与逐字段补丁完全一致
///
/// 全部用**绝对值**（服务端 <c>HiddenAlterBridge</c> 的 <c>s</c> 前缀），因此
///   · 幂等：同一条被两个通道各报一次也只收敛到同一个数；
///   · 抗丢包：漏掉一条不会永久错拍，下一条覆盖；
///   · 与接收端的 modifier 逐字对齐：
///       cost        → CostSetModifier(值)                     （绝对费用）
///       chant       → ChantCountSetModifier(值)               （当前吟唱值）
///       unionburst  → UnionBurstCountAddModifier(-值)         （累计减少量）
///       skyboundArt → Skybound/SuperSkyboundArtCountAddModifier(-值)（累计减少量）
///
/// 四、只扫「本方手牌」
///
/// 接收端只在「这张卡本端看不见」时才需要服务端补值。手牌是唯一的这种区域：
/// 场上双方都看得见（接收端自己回放技能即可算出同样的攻防），牌堆双方都看不见
/// 但**牌堆里的费用对出牌判定无意义**——一张牌被抽到手时其真实费用会重新计算，
/// 下一个动作的出站自检就会把它补上。所以扫 Hand 足够，也不会给对手端塞 40 条
/// 无意义条目。
///
/// 要求 <c>card.IsPlayer</c>：接收端回放对手技能时本方手牌里没有对手的卡，
/// 天然不会反向污染；对手自己的手牌由对手进程自己申报。
/// </summary>
internal static class PrivateStateAutoSync
{
    private const int MaxLogs = 30;
    private static int _logs;

    /// <summary>一局内已经处理过的差异总数，用于确认自检真的在工作。</summary>
    private static int _filled;

    // 反射取 SendCardDataMaker 的两个私有字段。FieldRefAccess 一次缓存，热路径无反射开销。
    private static readonly AccessTools.FieldRef<SendCardDataMaker, NetworkBattleManagerBase> BattleMgrRef =
        AccessTools.FieldRefAccess<SendCardDataMaker, NetworkBattleManagerBase>("_battleMgr");

    private static readonly AccessTools.FieldRef<SendCardDataMaker, RegisterActionManager> RegisterRef =
        AccessTools.FieldRefAccess<SendCardDataMaker, RegisterActionManager>("_registerActionManager");

    // ── 寄存器：与原生 RegisterAlter 同构，只是不带 attachTarget ──────────────
    //
    // 原生 RegisterAlter.MakeAttachTarget(:161063) 写的是「这个技能的发布序号」，
    // 接收端用它重建「这张卡身上附着着哪些技能」。出站自检是**事后补值**，没有
    // 对应的技能实例，硬塞一个序号会让接收端去挂一个并不存在的技能——所以这里
    // 直接不写 attachTarget。接收端 MakeReceiveCardData(:154921) 对该字段是
    // 可选消费，缺省即跳过。

    private sealed class AutoAlter : RegisterAlter
    {
        private readonly string _key;
        private readonly string _value;

        internal AutoAlter(List<BattleCardBase> cards, string key, string value)
            : base(cards, null)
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

            IsSelf = true;
            _key = key;
            _value = value;
        }

        public override Dictionary<string, object> MakeSendData()
        {
            Dictionary<string, object> data = base.MakeSendData();
            data.Add(ActionBaseParameter.type.ToString(), ActionBaseParameter.add.ToString());
            data.Add(_key, _value);
            return data;
        }
    }

    // ── 补丁 ────────────────────────────────────────────────────────────────

    [HarmonyPatch(typeof(SendCardDataMaker), "MakePlayActionsSendCardData")]
    [HarmonyPrefix]
    private static void OutboundPrefix(SendCardDataMaker __instance)
    {
        try
        {
            FillMissing(__instance);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[PrivateStateAutoSync] 出站自检异常（忽略）：" + ex.Message);
        }
    }

    private static void FillMissing(SendCardDataMaker maker)
    {
        if (maker == null)
            return;

        NetworkBattleManagerBase mgr = BattleMgrRef(maker);
        if (mgr == null || mgr.IsVirtualBattle)
            return;

        RegisterActionManager registers = RegisterRef(maker);
        if (registers == null)
            return;

        BattlePlayerBase player = mgr.BattlePlayer;
        if (player == null || player.HandCardList == null)
            return;

        // 按「字段+值」分组，同一值的多张卡合成一条寄存器。
        var groups = new Dictionary<string, List<BattleCardBase>>(StringComparer.Ordinal);
        var stamp = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < player.HandCardList.Count; i++)
        {
            BattleCardBase card = player.HandCardList[i];
            if (card == null || !card.IsPlayer || card.CardId <= 0)
                continue;

            CollectCost(card, groups, stamp);
            CollectChant(card, groups, stamp);
            CollectUnionburst(card, groups, stamp);
            CollectSkybound(card, groups, stamp);
        }

        if (groups.Count == 0)
            return;

        int added = 0;
        foreach (KeyValuePair<string, List<BattleCardBase>> pair in groups)
        {
            int split = pair.Key.IndexOf('=');
            if (split <= 0)
                continue;
            string key = pair.Key.Substring(0, split);
            string value = pair.Key.Substring(split + 1);
            registers.Add(new AutoAlter(pair.Value, key, value));
            added++;
        }

        _filled += added;
        Log($"出站自检补报 {added} 条：{string.Join(",", Describe(groups))}（本局累计 {_filled}）");
    }

    // ── 各字段的读取与比对 ──────────────────────────────────────────────────

    private static void CollectCost(
        BattleCardBase card, Dictionary<string, List<BattleCardBase>> groups,
        Dictionary<string, int> stamp)
    {
        int cost = card.Cost;
        if (cost < 0)
            return;

        bool reported = HiddenCostSync.TryGetReportedCost(card.Index, card.CardId, out int last);
        if (reported && last == cost)
            return;

        // 从未申报过、且当前值就是卡表基值 ⇒ 这张牌没被任何机制改过费用，
        // 服务端按基值投影本来就对，不必给它塞一条 s<基值> 的费用操作
        // （那会让服务端账本为每张手牌都长出一条无意义记录）。
        if (!reported && cost == card.BaseParameter.Cost)
            return;

        HiddenCostSync.MarkReportedCost(card.Index, card.CardId, cost);
        Add(groups, stamp, "cost", cost, card, "s");
    }

    private static void CollectChant(
        BattleCardBase card, Dictionary<string, List<BattleCardBase>> groups,
        Dictionary<string, int> stamp)
    {
        // 只对**真正的吟唱卡**申报。非吟唱卡的 ChantCount 恒为 0，报上去虽然
        // 只是又一条「设成 0」的幂等指令，但会给对手端的 knownList 塞满无意义字段，
        // 也会让诊断日志失去信噪比。BaseParameter.ChantCount 是「是否吟唱」的
        // 唯一判据（Grid 上的吟唱数字也读它）。
        int baseChant;
        try
        {
            baseChant = card.BaseParameter.ChantCount;
        }
        catch (Exception)
        {
            return;
        }
        if (baseChant <= 0)
            return;

        int value = card.ChantCount;
        if (value < 0)
            return;

        bool reported = HiddenPrivateCountSync.TryGetReportedChant(card.Index, card.CardId, out int last);
        if (reported && last == value)
            return;

        // 从未申报过、且仍是初始吟唱值 ⇒ 没有发生任何变更，不必投一次。
        if (!reported && value == baseChant)
            return;

        HiddenPrivateCountSync.MarkReportedChant(card.Index, card.CardId, value);
        Add(groups, stamp, "setChantCount", value, card, "s");
    }

    private static void CollectUnionburst(
        BattleCardBase card, Dictionary<string, List<BattleCardBase>> groups,
        Dictionary<string, int> stamp)
    {
        if (!card.HasUnionBurst)
            return;

        int ticks;
        try
        {
            ticks = Skill_change_union_burst_count.DEFAULT_UNION_BURST_COUNT
                    - card.SkillApplyInformation.UnionBurstCount;
        }
        catch (Exception)
        {
            return;
        }

        if (ticks <= 0)
            return;

        if (HiddenPrivateCountSync.TryGetReportedUnionburst(card.Index, card.CardId, out int reported) && reported == ticks)
            return;

        HiddenPrivateCountSync.MarkReportedUnionburst(card.Index, card.CardId, ticks);
        Add(groups, stamp, "unionburst", ticks, card, "s");
    }

    private static void CollectSkybound(
        BattleCardBase card, Dictionary<string, List<BattleCardBase>> groups,
        Dictionary<string, int> stamp)
    {
        int ticks;
        try
        {
            if (card.HasSuperSkyboundArt)
            {
                ticks = Skill_change_super_skybound_art_count.DEFAULT_SUPER_SKYBOUND_ART_COUNT
                        - card.SkillApplyInformation.SuperSkyboundArtCount;
            }
            else if (card.HasSkyboundArt)
            {
                ticks = Skill_change_skybound_art_count.DEFAULT_SKYBOUND_ART_COUNT
                        - card.SkillApplyInformation.SkyboundArtCount;
            }
            else
            {
                return;
            }
        }
        catch (Exception)
        {
            return;
        }

        if (ticks <= 0)
            return;

        if (HiddenPrivateCountSync.TryGetReportedSkybound(card.Index, card.CardId, out int reported) && reported == ticks)
            return;

        HiddenPrivateCountSync.MarkReportedSkybound(card.Index, card.CardId, ticks);
        Add(groups, stamp, "skyboundArt", ticks, card, "s");
    }

    private static void Add(
        Dictionary<string, List<BattleCardBase>> groups,
        Dictionary<string, int> stamp,
        string key,
        int value,
        BattleCardBase card,
        string prefix)
    {
        string groupKey = key + "=" + value;
        if (!groups.TryGetValue(groupKey, out List<BattleCardBase> list))
        {
            list = new List<BattleCardBase>();
            groups[groupKey] = list;
            stamp[groupKey] = value;
        }
        list.Add(card);
        // prefix 目前恒为 "s"（绝对值）。留参数是为了与原生 "a" 增量语义对照时不必重写签名。
        _ = prefix;
    }

    private static IEnumerable<string> Describe(Dictionary<string, List<BattleCardBase>> groups)
    {
        foreach (KeyValuePair<string, List<BattleCardBase>> pair in groups)
            yield return pair.Key + "×" + pair.Value.Count;
    }

    /// <summary>新的一局重置（每局手牌索引重新使用，旧记账必须作废）。</summary>
    internal static void Reset()
    {
        _filled = 0;
        _logs = 0;
        HiddenCostSync.ResetReporting();
        HiddenPrivateCountSync.ResetReporting();
    }

    private static void Log(string message)
    {
        if (_logs >= MaxLogs)
            return;
        _logs++;
        Plugin.Logger.LogInfo("[PrivateStateAutoSync] " + message);
    }
}
