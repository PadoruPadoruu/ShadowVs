using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 手牌视图列表的「空视图」护栏 —— 兜住「视图条目的 GameObject 已经没了」这一类残留。
///
/// 一、这类残留长什么样、为什么致命（2026-10-16 双端确诊）
///
/// 手牌重排的实现（<c>HandControlEnemy.RearrangeHand</c>(Assembly-CSharp:100366) /
/// <c>HandControlPlayer.RearrangeHand</c>(100265)）是：
///
///     List&lt;IBattleCardView&gt; list = battleCardViewList.Where(c =&gt; !c._hasCardEnteredPlayQueue).ToList();
///     list = list.FindAll(cardView =&gt; !cardView.isHiddenFromHandView);   // ← 唯一的排除机制
///     foreach (IBattleCardView item in list) {
///         GameObject gameObject = item.GameObject;    // ← 可能是「已销毁」的对象
///         iTween.Stop(gameObject);                    // ← 对已销毁对象抛 NullReferenceException
///
/// 引擎自己靠的是 <c>isHiddenFromHandView</c> 这一位来排除「没有实体 GameObject 的占位视图」。
/// 一旦某个视图条目的 GameObject 被 <c>DestroyImmediate</c> 掉而条目还留在列表里，重排就会
/// 在 <c>iTween.Stop</c> 抛 NRE，把 <c>OperateMgr.PlayCard</c> 整条动作炸断 —— 表现就是
/// **葬送/召唤这类效果永远不结算**，随后两端状态永久分叉（<c>[Consistency] 检测到失步</c>）。
///
/// 实测（房间 320371，本机=客机 / VM=房主，双端 sha f154d43e）：
///
///     [MirrorGuard] 卡 idx=40(720521011) 声明 from=牌堆，但镜像把它放在「手牌」——已搬回牌堆…
///     [ReplayGuard] PlayActionMove（PLAY_HAND_SELECT 回放开始）： cardIdx=5 解析卡=5:115514011
///                   目标条目=1 解析目标=1[40:720521011] keyAction=[BurialRate] burialRate=[40]
///     [ReplayGuard] PlayActionMove 回放抛异常 … 根因：NullReferenceException:
///       at UnityEngine.GameObject.GetComponentsInternal(…)
///       at iTween.Stop(UnityEngine.GameObject target)
///       at HandControlEnemy.RearrangeHand(…, List`1 battleCardViewList, …)
///       at EnemyHandView.RearrangeHand(…)
///       at HandViewBase.RemoveCardFromView(IBattleCardView cardViewToRemove, Single deckRearrangeTime)
///       at BattlePlayerBase.&lt;SetupActionProcessorEvent&gt;b__876_0(…)
///       at ActionProcessor.PlayCard(…)  ← 出牌动作在这里被炸断
///
/// 之后**每一次**手牌重排都会再炸一次（列表里的坏条目一直在），所以同一局里第二次葬送、
/// 甚至普通出牌（<c>PlayMove</c>）都会跟着失败。
///
/// 源头（把坏条目放进列表的那一步）已由 <see cref="BattleReceiveMirrorGuard"/> 修掉：
/// 改判区域时**连同手牌视图条目一起搬**。本类只是同一条链上的**第二道护栏** ——
/// 任何其它路径（引擎自身的 DestroyImmediate 分支、Recovery 变体、将来新增的路径）再
/// 留下同类条目时，重排跳过它而不是抛异常。
///
/// 二、修法（只标隐藏位，不删条目、不改任何游戏状态）
///
/// 引擎的过滤器就是 <c>isHiddenFromHandView</c>：把「GameObject 已经没了」的视图按
/// **同一语义**标成隐藏即可 —— 它本来就无法渲染、无法布局，跳过它是正确的。
/// 不删除条目，是为了不破坏引擎自己的簿记（移除/取消隐藏时引擎会把这一位重置回 false，
/// 本护栏是幂等的，下一次重排会再判一次）。
///
/// · GameObject 为 null 与「Unity 已销毁对象」都能被 <c>== null</c> 覆盖
///   （UnityEngine.Object 重载了 ==，已销毁对象与 null 相等）；
/// · 只在联机对局生效（与本体其它护栏一致，绝不改离线表现）；
/// · 全程 try/catch，异常只记 Debug；
/// · 命中时打印肇事视图的类型 / 卡号 / 索引 —— 下一次实测一眼就能看出是哪张牌。
/// </summary>
internal static class HandViewNullGuard
{
    private const int MaxLogs = 8;

    private static int _logs;

    [HarmonyPatch(typeof(HandControlEnemy), nameof(HandControlEnemy.RearrangeHand))]
    [HarmonyPrefix]
    private static void EnemyRearrangeHandPrefix(List<Wizard.Battle.View.IBattleCardView> battleCardViewList)
    {
        Quarantine(battleCardViewList, "对手手牌");
    }

    [HarmonyPatch(typeof(HandControlPlayer), nameof(HandControlPlayer.RearrangeHand))]
    [HarmonyPrefix]
    private static void PlayerRearrangeHandPrefix(List<Wizard.Battle.View.IBattleCardView> battleCardViewList)
    {
        Quarantine(battleCardViewList, "我方手牌");
    }

    [HarmonyPatch(typeof(HandControlEnemy), nameof(HandControlEnemy.HideHand))]
    [HarmonyPrefix]
    private static void EnemyHideHandPrefix(List<Wizard.Battle.View.IBattleCardView> battleCardViewList)
    {
        Quarantine(battleCardViewList, "对手手牌(HideHand)");
    }

    [HarmonyPatch(typeof(HandControlPlayer), nameof(HandControlPlayer.HideHand))]
    [HarmonyPrefix]
    private static void PlayerHideHandPrefix(List<Wizard.Battle.View.IBattleCardView> battleCardViewList)
    {
        Quarantine(battleCardViewList, "我方手牌(HideHand)");
    }

    /// <summary>
    /// 把「GameObject 已经没了」的视图按引擎自身的隐藏语义排除掉。
    /// 传进来的就是 <c>HandViewBase._battleCardViewList</c> 本体（按引用），
    /// 所以标记会留到后续所有重排。
    /// </summary>
    private static void Quarantine(List<Wizard.Battle.View.IBattleCardView> views, string side)
    {
        try
        {
            if (views == null || !IsNetworkBattle())
                return;

            for (int i = 0; i < views.Count; i++)
            {
                var view = views[i];
                if (view == null)
                    continue;

                UnityEngine.GameObject gameObject;
                try
                {
                    gameObject = view.GameObject;
                }
                catch
                {
                    // 取 GameObject 本身抛异常（实现差异）：按「没有实体」处理。
                    gameObject = null;
                }

                // UnityEngine.Object 重载了 ==：已销毁对象在这里同样判为 null。
                if (gameObject != null)
                    continue;
                if (view.isHiddenFromHandView)
                    continue;

                // 引擎的过滤器就是这一位 —— 标上就等于「跳过它」，不删条目、不动状态。
                view.isHiddenFromHandView = true;

                if (_logs++ >= MaxLogs)
                    continue;

                int cardId = -1;
                int index = -1;
                bool isPlayer = false;
                try
                {
                    var info = view.CardInfo;
                    if (info != null)
                    {
                        cardId = info.CardId;
                        index = info.Index;
                        isPlayer = info.IsPlayer;
                    }
                }
                catch
                {
                    // 占位视图可能没有 CardInfo，正常。
                }

                Plugin.Logger.LogWarning(
                    $"[HandViewGuard] {side}视图列表里有「GameObject 已失效」的条目：" +
                    $"type={view.GetType().Name}, cardId={cardId}, index={index}, isPlayer={isPlayer}。" +
                    "已按引擎自身的隐藏语义（isHiddenFromHandView=true）排除 —— " +
                    "否则它会在下一次手牌重排的 iTween.Stop 抛 NullReferenceException，" +
                    "把整条出牌动作炸断（葬送/召唤等效果永不结算）。" +
                    "请把本行连同前面的 [MirrorGuard] / [ReplayGuard] 行一起上报。");
            }
        }
        catch (Exception ex)
        {
            // 护栏绝不影响对局。
            Plugin.Logger.LogDebug("[HandViewGuard] 巡检异常（忽略）：" + ex.Message);
        }
    }

    private static bool IsNetworkBattle()
    {
        try
        {
            return GameMgr.GetIns() != null && GameMgr.GetIns().IsNetworkBattle;
        }
        catch
        {
            return false;
        }
    }
}
