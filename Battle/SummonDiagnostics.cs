using System.Collections.Generic;
using System.Text;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 幻狸（TN_宴楽 124141010）「banish 场上随从 + 从牌库随机召唤等量精灵随从」
/// 的「预期 vs 两端实际」对局诊断（2026-10-13）。
///
/// 背景：219851 局双端日志/回放显示协议层完全一致（uList 声明 idx10/17
/// Deck→Field、knownList 携带 cardId、ReplaceCard 双双成功、UListGuard 兜底后
/// 技能执行），但用户实测「使用方召唤正确、接收方不正确」。剩余未知 = 接收端
/// 场上实际落地的随从种类与顺序。
///
/// 本补丁只做观测、绝不改状态：
///   1. Postfix BattlePlayerBase.CallOnSummonCards —— 召唤事件在两端各自的
///      本地引擎都会触发（发送端真实执行、接收端重放），打印同一事件的两侧
///      视图即可逐卡比对（预期=发送端行，实际=接收端行）。
///   2. 每次召唤后 dump 双方场上 ClassAndInPlayCardList（IsInplay+IsUnit），
///      记录放置顺序 —— 「出场顺序不符」的直接证据位。
///
/// 复测判据：对局内每条 [SummonDiag] 在两端日志中逐字段一致（特别是
/// cardId 与顺序）。若有分叉，第一处不一致即根因所在。
/// </summary>
public static class SummonDiagnostics
{
    [HarmonyPatch(typeof(BattlePlayerBase), "CallOnSummonCards")]
    [HarmonyPostfix]
    public static void AfterCallOnSummonCards(
        BattlePlayerBase __instance,
        BattleCardBase card,
        List<BattleCardBase> cards,
        bool isSelf,
        bool isDeckSelf,
        bool isIgnoreVoice,
        bool isBurialRite)
    {
        try
        {
            if (GameMgr.GetIns() == null || !GameMgr.GetIns().IsNetworkBattle)
                return;

            var sb = new StringBuilder();
            sb.Append("[SummonDiag] 召唤事件 owner=");
            sb.Append(__instance != null && __instance.IsPlayer ? "self" : "oppo");
            sb.Append(", trigger=");
            sb.Append(card != null ? DescribeCard(card) : "null");
            sb.Append(", isDeckSelf=").Append(isDeckSelf);
            sb.Append(", isBurialRite=").Append(isBurialRite);
            sb.Append(", cards=[");

            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    if (i > 0)
                        sb.Append(" ");
                    sb.Append(i).Append(":").Append(DescribeCard(cards[i]));
                }
            }
            sb.Append("]");

            // 场上快照：双方各自的 ClassAndInPlayCardList（按当前放置顺序）。
            // 接收端对对手的隐藏卡 cardId 可能是 0/占位 —— 原样打印，那本身就是信息。
            sb.Append(", fieldSelf=[");
            sb.Append(DumpField(__instance));
            sb.Append("], fieldOppo=[");
            // BattlePlayerBase 没有公开的对手访问器，改从触发卡取
            // （BattleCardBase.OpponentBattlePlayer 指向对方玩家）。
            sb.Append(DumpField(card != null ? card.OpponentBattlePlayer : null));
            sb.Append("]");

            Plugin.Logger.LogInfo(sb.ToString());
        }
        catch (System.Exception e)
        {
            Plugin.Logger.LogWarning("[SummonDiag] 诊断异常（不影响对局）: " + e.Message);
        }
    }

    private static string DescribeCard(BattleCardBase c)
    {
        if (c == null)
            return "null";
        return "idx=" + c.Index + ",id=" + c.CardId +
            ",isPlayer=" + (c.IsPlayer ? "1" : "0") +
            ",inplay=" + (c.IsInplay ? "1" : "0");
    }

    private static string DumpField(BattlePlayerBase player)
    {
        if (player == null || player.ClassAndInPlayCardList == null)
            return "";
        var parts = new List<string>();
        foreach (BattleCardBase c in player.ClassAndInPlayCardList)
        {
            if (c == null || !c.IsInplay || !c.IsUnit)
                continue;
            parts.Add("idx=" + c.Index + ",id=" + c.CardId);
        }
        return string.Join(" ", parts.ToArray());
    }
}
