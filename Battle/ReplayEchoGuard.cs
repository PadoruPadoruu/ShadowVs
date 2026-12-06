using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 出牌回放（PLAY_HAND / PLAY_HAND_SELECT）的「一定回 Echo」保证 + 异常兜底 + 定位诊断。
///
/// 一、这一类缺陷长什么样（2026-10-16 葬送局确诊）
///
/// 接收端重放对手的出牌时，<c>PlayHandCardReflection.ReadySetting</c>(Assembly-CSharp:158626)
/// 会先把 <c>NetworkBattleData.isEchoWait</c> 置 **true**，随后靠
/// <c>PlayHandCardReflection.SendEcho(receivedCard, actionType)</c>(158756) 把它清掉 ——
/// 这是「这一手回放结束、可以继续消费下一条消息」的**唯一信号**
/// （<c>IsPlayReceiveDataOk()</c>(171333) 在它为 true 时拒绝消费队列里的任何消息）。
///
/// 而 158756 的实现是：
///
///     networkBattleManagerBase.SendEcho(receivedCard.Index, actionType);   // ← 卡对象为 null 就空引用
///     _networkBattleData.isEchoWait = false;                               // ← 永远走不到
///
/// 也就是说：**只要卡对象为 null（或 SendEcho 内部抛异常），isEchoWait 就永远是 true**
/// —— 该客户端从此静默不消费任何消息，呈现为「对手不动 / 自己完全卡死」。
/// 实测（房间 786951，双端 sha f6da770f，客机 VM）：
///
///     [HiddenDiag] IsOperateReceive result=True, actionType=PLAY_HAND_SELECT, playIdx=6, …
///     （此后客机 15 秒内没有任何日志、Player.log 里也没有任何异常）
///     [EchoWaitGuard] isEchoWait 已连续卡住 15 秒（… playCardIndex=6）
///     [EchoWaitGuard] 补发 Echo 失败: Object reference not set to an instance of an object
///
/// 同一条链上还有一个**独立的**必然失败点：<c>SendCardDataMaker.MakeEchoData</c>(167141)
/// 在 <c>playCardIdx == -1</c> 时把 <c>playCardObj</c> 留成 null 再交给
/// <c>InsertionTransformData</c>(167602)，后者第 5 行就写 <c>playCardObj.CardId</c> ——
/// 只要本手带 keyAction 且不是「只有一个 BurialRate」，就**必然**空引用。
/// 这正是 <c>EchoWaitGuard</c> 原先用 <c>SendEcho(-1, …)</c> 补发时失败的原因：
/// 它的兜底 Echo 从来没有真正发出去过。
///
/// 二、修法（全部只动「回放是否结束」这一件簿记，不动任何卡牌效果）
///
///   1. <b>Flag 先清、再谈别的</b>：<see cref="SendEchoPrefix"/> 在任何判断之前就清掉
///      <c>isEchoWait</c>。原来「先发 Echo、后清标志」的顺序只要发送环节抛异常，
///      标志就永远留着；换成先清标志后，清标志这件事与卡对象是否存在彻底解耦。
///      正常对局下标志本来就该在这一刻清掉，所以行为零变化。
///   2. <b>null 卡不再空引用</b>：卡对象为 null 时不再走原实现，改用真实出牌索引
///      （<c>_cardIdx</c>）通过官方通道把 Echo 补出去，然后跳过原实现。
///   3. <b>回放抛异常不再吞掉整个对局</b>：<see cref="Rescue"/> 挂在
///      <c>PlayMove</c> / <c>PlayActionMove</c> 的 Finalizer 上。异常时高声打出
///      **类型 + 消息 + 堆栈**（下一轮实测即可直接定位根因），然后清标志、补 Echo、
///      吞掉异常，把「永久卡死」降级为「跳过这一手动画」。这与 <c>EchoWaitGuard</c>
///      的既有权衡一致，只是从「15 秒后才发现」提前到「抛出的那一刻」。
///
/// 三、诊断
///
/// <see cref="PlayActionMovePrefix"/> 在本手回放真正开始前把「解析到的卡 / 解析到的目标 /
/// keyAction / burialRateList / 激奏-变形字段」整条打出来。这一手是 PLAY_HAND_SELECT
/// （葬送、抉择一类）专用的入口，所以日志量天然很小。786951 局就是因为**缺少这一行**，
/// 才只能靠「客机没有 [SummonDiag]」这样的间接证据反推「效果没执行」。
///
/// 四、安全边界
///
/// · 只在联机对局（<c>GameMgr.IsNetworkBattle</c>）生效；本地对局 / 回放一字不改；
/// · Finalizer 只在**确实抛了异常**时介入，且兜底自身失败时把原异常原样抛回；
/// · 所有反射取字段失败都只记 Debug，绝不因为取不到而改变对局行为。
/// </summary>
internal static class ReplayEchoGuard
{
    private const int MaxLoudLogs = 40;

    private static int _loudLogs;

    private static readonly FieldInfo CardIdxField =
        AccessTools.Field(typeof(PlayHandCardReflection), "_cardIdx");

    private static readonly FieldInfo TargetListField =
        AccessTools.Field(typeof(PlayHandCardReflection), "_playHandTargetDataList");

    private static readonly FieldInfo NetworkBattleDataField =
        AccessTools.Field(typeof(PlayHandCardReflection), "_networkBattleData");

    private static readonly FieldInfo BattleMgrField =
        AccessTools.Field(typeof(PlayHandCardReflection), "_battleMgr");

    // ── 1. Echo 的清除与兜底 ────────────────────────────────────────────────

    /// <summary>
    /// <c>PlayHandCardReflection.SendEcho(BattleCardBase, PlayActionType)</c> —— 回放结束的
    /// 唯一出口。这里把「清 isEchoWait」提到最前面，并接管卡对象为 null 的情形。
    /// </summary>
    [HarmonyPatch(typeof(PlayHandCardReflection), "SendEcho",
        new Type[] { typeof(BattleCardBase), typeof(NetworkBattleDefine.PlayActionType) })]
    [HarmonyPrefix]
    private static bool SendEchoPrefix(
        PlayHandCardReflection __instance,
        BattleCardBase receivedCard,
        NetworkBattleDefine.PlayActionType actionType)
    {
        try
        {
            // 关键：清标志不许依赖任何别的东西成功。
            ClearEchoWait(__instance);

            if (receivedCard != null)
                return true; // 正常路径，交回原实现。

            if (Loud())
            {
                Plugin.Logger.LogWarning(
                    "[ReplayGuard] SendEcho 的卡对象为 null —— 原实现会在 receivedCard.Index " +
                    "空引用、isEchoWait 永远清不掉（= 永久卡死）。已用真实出牌索引补发 Echo。" +
                    DescribeContext(__instance));
            }

            EmitEcho(__instance, GetCardIdx(__instance), actionType);
            return false; // 原实现会空引用，跳过。
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[ReplayGuard] SendEcho 前置处理异常（忽略）：" + ex.Message);
            return true;
        }
    }

    // ── 2. 回放异常兜底 ────────────────────────────────────────────────────

    [HarmonyPatch(typeof(PlayHandCardReflection), "PlayMove")]
    [HarmonyFinalizer]
    private static Exception PlayMoveFinalizer(
        PlayHandCardReflection __instance,
        Exception __exception)
    {
        return Rescue(__instance, "PlayMove", __exception);
    }

    [HarmonyPatch(typeof(PlayHandCardReflection), "PlayActionMove")]
    [HarmonyFinalizer]
    private static Exception PlayActionMoveFinalizer(
        PlayHandCardReflection __instance,
        Exception __exception)
    {
        return Rescue(__instance, "PlayActionMove", __exception);
    }

    /// <summary>
    /// 回放抛异常时的统一善后：高声报出根因（下一步实测就靠这一行定位），
    /// 然后清 isEchoWait + 补发 Echo，吞掉异常让对局继续。
    /// 返回 null = 吞掉；返回原异常 = 原样抛出（非联机对局，或兜底自身失败）。
    /// </summary>
    private static Exception Rescue(
        PlayHandCardReflection instance,
        string method,
        Exception exception)
    {
        if (exception == null)
            return null; // 没异常，什么都不做。

        if (!IsNetworkBattle())
            return exception; // 本地对局 / 回放：保持原样。

        try
        {
            Plugin.Logger.LogError(
                $"[ReplayGuard] {method} 回放抛异常，已兜底「跳过这一手 + 补发 Echo」，" +
                $"避免 isEchoWait 永久卡死。根因：" +
                $"{exception.GetType().Name}: {exception.Message}\n" +
                exception.StackTrace +
                DescribeContext(instance));

            ClearEchoWait(instance);
            EmitEcho(instance, GetCardIdx(instance), GetActionType(instance));
            return null; // 吞掉，让整条操作链继续走完（StartOperate 之后还会 SendEcho()）。
        }
        catch (Exception inner)
        {
            Plugin.Logger.LogError(
                $"[ReplayGuard] {method} 兜底自身失败，按原样抛出：{inner.Message}");
            return exception;
        }
    }

    // ── 3. 诊断：本手回放真正开始前的完整现场 ──────────────────────────────

    /// <summary>
    /// <c>PlayActionMove</c> 只在 <c>PlayAction</c> 里被调用，而 <c>PlayAction</c> 只服务
    /// PLAY_HAND_SELECT（葬送 / 抉择一类）。所以这行日志天然只覆盖「带选择的手牌打出」，
    /// 不会淹没普通对局日志。
    /// </summary>
    [HarmonyPatch(typeof(PlayHandCardReflection), "PlayActionMove")]
    [HarmonyPrefix]
    private static void PlayActionMovePrefix(PlayHandCardReflection __instance)
    {
        try
        {
            if (!IsNetworkBattle() || !Loud())
                return;

            Plugin.Logger.LogInfo(
                "[ReplayGuard] PlayActionMove（PLAY_HAND_SELECT 回放开始）：" +
                DescribeContext(__instance));
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[ReplayGuard] PlayActionMove 诊断异常（忽略）：" + ex.Message);
        }
    }

    // ── 工具 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 把「这一手到底解析出了什么」打全：出牌索引、解析到的卡对象、参与者列表与解析出的
    /// 目标、keyAction / burialRateList / 激奏-变形字段。786951 局缺的就是这一维。
    /// </summary>
    private static string DescribeContext(PlayHandCardReflection instance)
    {
        var sb = new StringBuilder();
        try
        {
            int cardIdx = GetCardIdx(instance);
            BattleManagerBase mgr = GetBattleMgr(instance);
            sb.Append(" cardIdx=").Append(cardIdx);

            BattleCardBase card = null;
            if (mgr != null)
            {
                try
                {
                    card = NetworkBattleGenericTool.GetIndexToCardBase(
                        mgr, mgr.BattleEnemy, cardIdx);
                }
                catch (Exception ex)
                {
                    sb.Append(" 解析卡异常=").Append(ex.GetType().Name);
                }
            }
            sb.Append(" 解析卡=").Append(
                card == null ? "null（★回放必然空引用）" : card.Index + ":" + card.CardId);

            List<NetworkBattleReceiver.TargetData> rawTargets =
                TargetListField?.GetValue(instance) as List<NetworkBattleReceiver.TargetData>;
            sb.Append(" 目标条目=").Append(rawTargets == null ? -1 : rawTargets.Count);
            if (mgr != null && rawTargets != null && rawTargets.Count > 0)
            {
                try
                {
                    List<BattleCardBase> resolved =
                        NetworkBattleGenericTool.GetOpposingCardObjTarget(mgr, rawTargets);
                    var parts = new List<string>();
                    for (int i = 0; resolved != null && i < resolved.Count; i++)
                    {
                        BattleCardBase t = resolved[i];
                        parts.Add(t == null ? "null" : t.Index + ":" + t.CardId);
                    }
                    sb.Append(" 解析目标=").Append(resolved == null ? -1 : resolved.Count)
                      .Append("[").Append(string.Join(",", parts.ToArray())).Append("]");
                }
                catch (Exception ex)
                {
                    sb.Append(" 解析目标异常=").Append(ex.GetType().Name);
                }
            }

            NetworkBattleReceiver.ReceiveData data = GetReceiveData(instance);
            if (data == null)
            {
                sb.Append(" receiveData=null");
                return sb.ToString();
            }

            sb.Append(" uri=").Append(data.dataUri);
            sb.Append(" actionType=").Append(data.actionType);
            sb.Append(" playCardIndex=").Append(data.playCardIndex);
            sb.Append(" keyAction=[");
            if (data.keyActionType != null)
            {
                for (int i = 0; i < data.keyActionType.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append(data.keyActionType[i]);
                }
            }
            sb.Append("] burialRate=[");
            if (data.burialRateList != null)
            {
                for (int i = 0; i < data.burialRateList.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append(data.burialRateList[i]);
                }
            }
            sb.Append("] IsChoice=").Append(data.IsChoice);
            sb.Append(" accelerated=").Append(data.IsAcceleratedOrCrystallize);
            sb.Append(" transformBefore=").Append(data.transformBeforeCardId);
            sb.Append(" mutationAfter=").Append(data.mutationAfterCardId);
            sb.Append(" mutationSet=").Append(data._isSettingMutationAfterCardId);
        }
        catch (Exception ex)
        {
            sb.Append(" 诊断异常=").Append(ex.Message);
        }
        return sb.ToString();
    }

    private static int GetCardIdx(PlayHandCardReflection instance)
    {
        try
        {
            object value = CardIdxField?.GetValue(instance);
            return value is int index ? index : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static BattleManagerBase GetBattleMgr(PlayHandCardReflection instance)
    {
        try
        {
            return BattleMgrField?.GetValue(instance) as BattleManagerBase;
        }
        catch
        {
            return null;
        }
    }

    private static NetworkBattleData GetNetworkBattleData(PlayHandCardReflection instance)
    {
        try
        {
            return NetworkBattleDataField?.GetValue(instance) as NetworkBattleData;
        }
        catch
        {
            return null;
        }
    }

    private static NetworkBattleReceiver.ReceiveData GetReceiveData(
        PlayHandCardReflection instance)
    {
        try
        {
            return GetNetworkBattleData(instance)?.GetReceiveData();
        }
        catch
        {
            return null;
        }
    }

    private static NetworkBattleDefine.PlayActionType GetActionType(
        PlayHandCardReflection instance)
    {
        NetworkBattleReceiver.ReceiveData data = GetReceiveData(instance);
        return data == null
            ? NetworkBattleDefine.PlayActionType.NONE
            : data.actionType;
    }

    /// <summary>
    /// 回放结束的标志 —— 与官方 158768 行写的是同一个字段，只是从「发送之后」提前到
    /// 「任何事情之前」，让它的清除不再依赖任何一步是否成功。
    /// </summary>
    private static void ClearEchoWait(PlayHandCardReflection instance)
    {
        try
        {
            NetworkBattleData data = GetNetworkBattleData(instance);
            if (data != null)
                data.isEchoWait = false;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[ReplayGuard] 清 isEchoWait 异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>
    /// 用官方通道把 Echo 补出去。⚠️ 索引必须是**真实出牌索引**：
    /// <c>SendCardDataMaker.MakeEchoData</c>(167141) 在 idx == -1 时会把 playCardObj 留成
    /// null，紧接着 <c>InsertionTransformData</c>(167602) 读 <c>playCardObj.CardId</c>
    /// 必然空引用——这就是旧兜底 `<c>SendEcho(-1, …)</c>` 从来没成功过的原因。
    /// </summary>
    private static void EmitEcho(
        PlayHandCardReflection instance,
        int playIndex,
        NetworkBattleDefine.PlayActionType actionType)
    {
        if (!(GetBattleMgr(instance) is NetworkBattleManagerBase manager))
            return;

        try
        {
            manager.SendEcho(playIndex, actionType);
        }
        catch (Exception first)
        {
            Plugin.Logger.LogWarning(
                $"[ReplayGuard] 以真实索引 {playIndex} 补发 Echo 失败：{first.Message}");
            if (playIndex == -1)
                return;
            try
            {
                manager.SendEcho(-1, actionType);
            }
            catch (Exception second)
            {
                Plugin.Logger.LogWarning(
                    $"[ReplayGuard] 以 -1 补发 Echo 也失败：{second.Message}");
            }
        }
    }

    private static bool Loud()
    {
        return _loudLogs++ < MaxLoudLogs;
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
