using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// <c>NetworkBattleGenericTool.GetCardPlaceState</c>（Assembly-CSharp:150090）的
/// 「同索引多份」兜底。
///
/// 一、原生代码长什么样
///
/// <c>GetCardPlaceState(player, index)</c> 按区域逐个查这张牌在哪，但**用了两种
/// 截然不同的 LINQ**：
///
///     HandCardList.SingleOrDefault(...)            :150093   ← 会抛
///     DeckCardList.SingleOrDefault(...)            :150097   ← 会抛
///     ClassAndInPlayCardList.SingleOrDefault(...)  :150101   ← 会抛
///     CemeteryList.FirstOrDefault(...)             :150105   不抛
///     BanishList.FirstOrDefault(...)               :150109   不抛
///     FusionIngredientList.SingleOrDefault(...)    :150113   ← 会抛
///     UniteList.FirstOrDefault(...)                :150117   不抛
///
/// 原生这样写的前提是「同一玩家的同一索引在同一时刻只可能有一张卡」。
/// 一旦某个列表里同索引出现两份，<c>SingleOrDefault</c> 立刻抛
/// <c>Sequence contains more than one matching element</c>。
///
/// 二、这个前提为什么会破（2026-10-17 房间 827154 实测）
///
/// 引擎会**回收索引**：一张牌离场后，它的索引被重新分配给对局中新生成的牌
/// （token / 变身产物 / 检索生成的牌）。而接收端**旧的那张卡对象没被清走**，
/// 于是同一个 <c>HandCardList</c>（或 Deck / Field）里同时挂着两张 Index 相同的卡。
/// 实测的那一手：<c>playIdx=23</c> 打出 <c>106733011</c>，而 23 在开局卡组里是
/// <c>123141011</c> —— 索引被复用了。
///
/// 后果不是「这张牌显示不对」，是**整条管线断掉**：
///
///     EventRegisterLotCardStart → MakeRegisterLotAndRandomAdvance
///       → GetCardPlaceState → 抛
///       → OperateMgr.PlayCard 整条中断 → 这一手被整条跳过
///       → 少召唤一个随从 → [Consistency] 失步 → 回合开始超时判负
///
/// 三、修法（只在「确实重复」时接管）
///
/// 先判该玩家的四个「会抛」列表里有没有同索引两份：
///   · 没有 → <b>直接 return true 交回原实现</b>，行为逐字节不变（零开销、零风险）；
///   · 有   → 用与原生**完全相同的优先级**（Hand→Deck→Field→Cemetery→Banish→
///            FusionIngredient，Unite 最后覆盖）取第一个命中，写进 <c>__result</c>
///            并跳过原实现。
///
/// 也就是说：这不是「改判定规则」，只是把「抛异常中断整条出牌」降级成
/// 「取一个合理值、把这一手跑完」。唯一匹配时两者的返回值完全一致。
/// </summary>
internal static class PlaceStateGuard
{
    private const int MaxLogs = 40;
    private static int _logs;

    [HarmonyPatch(typeof(NetworkBattleGenericTool), "GetCardPlaceState")]
    [HarmonyPrefix]
    private static bool GetCardPlaceStatePrefix(
        BattlePlayerBase player,
        int index,
        ref NetworkBattleDefine.NetworkCardPlaceState __result)
    {
        try
        {
            if (player == null || !HasDuplicate(player, index))
                return true; // 正常情况：交回原实现，不介入。

            __result = ResolveFirst(player, index);
            Log(player, index);
            return false;    // 跳过原实现，避免 SingleOrDefault 打断整条出牌管线。
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug(
                "[PlaceStateGuard] 兜底判定异常（交回原实现）：" + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// 原生用 <c>SingleOrDefault</c> 的四个列表里，是否存在同索引两份。
    /// 不同列表各一份不会抛（各自只命中一次），所以这里不把它算作重复。
    /// </summary>
    private static bool HasDuplicate(BattlePlayerBase player, int index)
    {
        return CountMatches(player.HandCardList, index) > 1 ||
               CountMatches(player.DeckCardList, index) > 1 ||
               CountMatches(player.ClassAndInPlayCardList, index) > 1 ||
               CountMatches(player.FusionIngredientList, index) > 1;
    }

    /// <summary>与 :150090 完全相同的优先级，只把 Single 换成「取第一个」。</summary>
    private static NetworkBattleDefine.NetworkCardPlaceState ResolveFirst(
        BattlePlayerBase player, int index)
    {
        NetworkBattleDefine.NetworkCardPlaceState result =
            NetworkBattleDefine.NetworkCardPlaceState.None;

        if (FirstMatch(player.HandCardList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Hand;
        else if (FirstMatch(player.DeckCardList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Deck;
        else if (FirstMatch(player.ClassAndInPlayCardList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Field;
        else if (FirstMatch(player.CemeteryList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Cemetery;
        else if (FirstMatch(player.BanishList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Banish;
        else if (FirstMatch(player.FusionIngredientList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.FusionIngredient;

        // 原生这里是独立的 if（会覆盖上面的结果），保持一致。
        if (FirstMatch(player.UniteList, index) != null)
            result = NetworkBattleDefine.NetworkCardPlaceState.Unite;

        return result;
    }

    private static int CountMatches(List<BattleCardBase> list, int index)
    {
        if (list == null)
            return 0;

        int count = 0;
        for (int i = 0; i < list.Count; i++)
        {
            BattleCardBase card = list[i];
            if (card != null && card.Index == index)
                count++;
        }
        return count;
    }

    private static BattleCardBase FirstMatch(List<BattleCardBase> list, int index)
    {
        if (list == null)
            return null;

        for (int i = 0; i < list.Count; i++)
        {
            BattleCardBase card = list[i];
            if (card != null && card.Index == index)
                return card;
        }
        return null;
    }

    private static void Log(BattlePlayerBase player, int index)
    {
        if (_logs >= MaxLogs)
            return;
        _logs++;

        Plugin.Logger.LogWarning(
            $"[PlaceStateGuard] 索引 {index} 在 {(player != null && player.IsPlayer ? "我方" : "对手")}" +
            "的卡列表里有重复（索引被回收复用、旧卡对象未清理）——" +
            $"原生 GetCardPlaceState(:150090) 的 SingleOrDefault 会抛异常并中断整条 OperateMgr.PlayCard。" +
            $"已按原生优先级取第一个命中：{ResolveFirst(player, index)}。");
    }
}
