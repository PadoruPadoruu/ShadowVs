using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 手牌 / 牌堆私有「费用变更」的跨端申报。
///
/// 一、这一类为什么会丢
///
/// 原生把「费用变更」设计成 <c>RegisterCostChangeCard</c>(:161457)：
/// 载荷 <c>{type:"add", idx:[…], isSelf:1, cost:"a-4", attachTarget:…}</c>，
/// 走 <c>orderList</c> 上行给服务器。`orderList` 是**纯上行**通道
/// （只有 <c>NetworkBattleSenderDefine.SendCommonParameter.orderList</c>，接收端从不解析），
/// 官方服务器消费它、再把结果写进 <c>knownList</c> 的 <c>cost</c> 字段下发。
///
/// 但 <c>NetworkSkill_cost_change.IsSend()</c>(:70141) 有一道门：
///
///     if ((ownerCard.FinalMetamorphoseCard ?? ownerCard).IsInHand
///         && skill.OnWhenReturnStart == 0 && skill.OnWhenFusion == 0 && !IsOpen())
///         return false;          // ← 手牌里的自减费，**一条寄存器都不发**
///
/// 官方服务器自己跑游戏逻辑，所以不需要 client 告诉它；我们是转发式服务器，
/// 于是这类减费**永远不为人所知**，只能拿卡表基值投影：
///
///   死冥狩魂者（721541021，基值 13）：「自己的回合中，自己的从者进化时，
///   使自己手牌中的这张卡片消费-4」。两次进化后真实费用 5，我们投影 13 ⇒
///   接收端 <c>OperateReceiveChecker.IsPlayCard</c>(:107813) 拿 Pp=6 与 13 比
///   ⇒ 判「PP 不足」⇒ **整条 PlayActions 被静默丢弃** ⇒ 一端执行、另一端不执行
///   ⇒ 此后永久分叉（2026-10-17 房间 551371 实测：host 打出的从者上了场、
///   guest 的手牌里那张牌一直留着）。
///
/// 二、修法
///
/// <c>Skill_cost_change</c>(:84613) 是**整款游戏里唯一**给卡加费用修正的技能类
/// （全库 <c>AddCostModifier</c> 只有 6 个调用点，技能驱动的只有 :84721 这一处，
/// 另几处是建卡/接收端投影），所以只要挂钩它的 <c>Start</c>，就覆盖了全部费用机制：
/// 自减费、随机手牌减费、牌堆减费、进化触发减费……不需要逐个卡建模。
///
/// 载荷沿用同一条原生通道，只把值换成**绝对值** <c>"s"+Cost</c>：
///   · 幂等 —— 同一次减费被报两遍也只收敛到同一个数；
///   · 抗丢包 —— 漏掉一条不会永久错拍（下一条覆盖）；
///   · 服务端 <c>HiddenAlterBridge.ApplyCostOperation</c> 早已支持 <c>s</c> 前缀，
///     投影进 <c>knownList.cost</c> 后，接收端 <c>ReplaceReceivedCard</c> 用
///     <c>CostSetModifier</c> 落成绝对值 —— 接收端零改动。
///
/// 三、只由真持有者申报
///
/// 要求 <c>ownerCard.IsPlayer</c> 且目标卡 <c>IsPlayer</c>：接收端回放对手技能时
/// 两者都是 false，天然不会反向污染服务端账本。
/// </summary>
internal static class HiddenCostSync
{
    private const int MaxLogs = 60;
    private const int MaxTracked = 512;
    private static int _logs;

    /// <summary>
    /// 每个 (索引,卡号) 上一次申报过的费用 —— 同值不重复发。
    ///
    /// 这张表同时是 <see cref="PrivateStateAutoSync"/> 的判据：出站自检读同一份
    /// 记账，已经由本补丁报过的费用不会被重复补报。
    /// </summary>
    private static readonly Dictionary<long, int> LastReported = new Dictionary<long, int>();

    internal static long Key(int index, int cardId)
    {
        return ((long)index << 32) ^ (uint)cardId;
    }

    /// <summary>这个 (索引,卡号) 上一次申报的费用；没有申报过返回 false。</summary>
    internal static bool TryGetReportedCost(int index, int cardId, out int cost)
    {
        return LastReported.TryGetValue(Key(index, cardId), out cost);
    }

    internal static void MarkReportedCost(int index, int cardId, int cost)
    {
        if (LastReported.Count > MaxTracked)
            LastReported.Clear();
        LastReported[Key(index, cardId)] = cost;
    }

    // ── 寄存器：与 RegisterCostChangeCard 同构，值取绝对值 ────────────────────

    private sealed class RegisterSetCardCost : RegisterAlter
    {
        private readonly int _cost;

        internal RegisterSetCardCost(
            List<BattleCardBase> cards, SkillBase skill, int cost)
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

            _cost = cost;
            IsSelf = skill != null && skill.SkillPrm != null && skill.SkillPrm.ownerCard.IsPlayer;
        }

        public override Dictionary<string, object> MakeSendData()
        {
            Dictionary<string, object> data = base.MakeSendData();
            data.Add(ActionBaseParameter.type.ToString(), ActionBaseParameter.add.ToString());
            // s = set 绝对值；服务端 HiddenAlterBridge.ApplyCostOperation 直接落成该值。
            data.Add("cost", "s" + _cost);
            return MakeAttachTarget(data);
        }
    }

    // ── 补丁：费用变更的唯一技能入口 ────────────────────────────────────────

    [HarmonyPatch(typeof(Skill_cost_change), "Start")]
    [HarmonyPostfix]
    private static void CostChangePostfix(SkillBase __instance, SkillBase.CallParameter parameter)
    {
        try
        {
            if (__instance == null || parameter == null)
                return;

            BattleManagerBase battleMgr = BattleManagerBase.GetIns();
            NetworkBattleManagerBase networkMgr = battleMgr as NetworkBattleManagerBase;
            if (networkMgr == null || battleMgr.IsVirtualBattle)
                return;

            BattleCardBase owner = __instance.SkillPrm == null ? null : __instance.SkillPrm.ownerCard;
            if (owner == null || !owner.IsPlayer)
                return; // 只有「自己的技能」需要申报；回放对手技能时 IsPlayer=false。

            IEnumerable<BattleCardBase> targets = parameter.targetCards;
            if (targets == null)
                return;

            // 逐卡一条（费用各不相同）。隐藏区（手牌/牌堆）才需要 —— 场上/墓地的
            // 卡在接收端本来就是公开的，费用由原生字段自带。
            var byCost = new Dictionary<int, List<BattleCardBase>>();
            int total = 0;
            foreach (BattleCardBase card in targets)
            {
                if (card == null || !card.IsPlayer || card.CardId <= 0)
                    continue;
                if (!card.IsInHand && !card.IsInDeck)
                    continue;

                int cost = card.Cost;
                if (cost < 0)
                    continue;

                long key = ((long)card.Index << 32) ^ (uint)card.CardId;
                if (LastReported.TryGetValue(key, out int previous) && previous == cost)
                    continue; // 这一手没有真的改变费用，不刷无意义条目。
                MarkReportedCost(card.Index, card.CardId, cost);

                if (!byCost.TryGetValue(cost, out List<BattleCardBase> group))
                {
                    group = new List<BattleCardBase>();
                    byCost[cost] = group;
                }
                group.Add(card);
                total++;
            }

            if (total == 0)
                return;

            foreach (KeyValuePair<int, List<BattleCardBase>> pair in byCost)
                networkMgr.RegisterActionManager.Add(
                    new RegisterSetCardCost(pair.Value, __instance, pair.Key));

            Log($"cost 申报：{total} 张，费用={string.Join(",", KeySet(byCost))}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[HiddenCostSync] cost 申报异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>新的一局清掉「已申报」记录，让每张牌都能重新申报一次。</summary>
    internal static void ResetReporting()
    {
        LastReported.Clear();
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
        Plugin.Logger.LogInfo("[HiddenCostSync] " + message);
    }
}
