using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Shadowbus;

/// <summary>
/// 接收端一致性校验 —— 把官方服务端的「失步检测」补回客户端。
///
/// 背景（反编译确诊）：原版协议内建一致性校验。发送端在
/// <c>NetworkBattleSender.SendTurnEnd</c> / <c>SendJudge</c> 里把
/// <c>battleCode = NetworkConsistency.GetConsistency()</c> 附到消息上——
/// 那是**整盘状态的摘要**：每个玩家 3 个数
/// （① 生命+墓地数×2+牌堆数×3+EP×4+PP×5；② 手牌索引加权和；③ 战场每张卡的
/// cardId/索引/攻/血/进化/守护/不可指定/无视守护/不可攻击/必杀/吸血/咏唱 的加权和），
/// 共 key1..key6（前 3 个=自己，后 3 个=对手）。
///
/// 官方服务端就是靠比对它来判定失步、并以 Judge(endType=JUDGE) 判负
/// （`NetworkOperationCollectionBase.JudgeEndTypeToLose` → `ReceiveConsistencyLose`）。
/// 但**接收端自己不读它**：`ConvertReceiveDataToMakeData` 的字段循环只认
/// `NetworkParameter` 枚举里的键，而 `battleCode` 是 `SendCommonParameter`，会被
/// 直接 `continue` 跳过。mod 的中转也没接这个校验 → 失步完全静默。
///
/// 本补丁在**接收端**补上：收到带 `battleCode` 的消息时，用本地 `NetworkConsistency`
/// 自算一份，与对方上报的比对。因为两边都描述整盘，且视角相反，所以采用
/// 「两侧半交换、两种朝向任一命中即视为一致」。不一致就精确报出两组 6 值。
///
/// **纯诊断**：Prefix 无返回值、不读取/改写任何战斗状态，不触发判负。
/// 逐条与「效果正确优先」原则一致——只把静默失步变成可见告警，绝不改变玩法。
/// </summary>
[HarmonyPatch(typeof(NetworkBattleReceiver), "ConvertReceiveDataToMakeData")]
internal static class BattleConsistencyGuard
{
    private static readonly FieldInfo BattleMgrField =
        AccessTools.Field(typeof(NetworkBattleReceiver), "networkBattleMgr");

    /// <summary>同一次不一致只报一次（避免每回合刷屏）。</summary>
    private static string _lastMismatch;

    /// <summary>是否已报告过「校验已启用」，便于从日志确认补丁生效。</summary>
    private static bool _reportedActive;

    [HarmonyPrefix]
    private static void Prefix(NetworkBattleReceiver __instance, Dictionary<string, object> datas)
    {
        try
        {
            if (__instance == null || datas == null)
                return;
            if (!datas.TryGetValue("battleCode", out object raw) ||
                !(raw is Dictionary<string, object> remote) || remote.Count < 6)
                return;

            BattleManagerBase mgr = BattleMgrField?.GetValue(__instance) as BattleManagerBase;
            if (mgr == null)
                return;

            // 本地自算：与发送端用的是同一个 NetworkConsistency。
            var consistency = new NetworkConsistency(mgr);
            consistency.SetupConsistency();
            Dictionary<string, object> local = consistency.GetConsistency();
            if (local == null || local.Count < 6)
                return;

            string[] remoteSelf = Slice(remote, 1);
            string[] remoteOppo = Slice(remote, 4);
            string[] localSelf = Slice(local, 1);
            string[] localOppo = Slice(local, 4);
            if (remoteSelf == null || remoteOppo == null || localSelf == null || localOppo == null)
                return;

            if (!_reportedActive)
            {
                _reportedActive = true;
                Plugin.Logger.LogInfo(
                    "[Consistency] 一致性校验已启用（收到首条 battleCode；失步会被报为 Warning）。");
            }

            // 视角相反：对方[self] 应等于 本地[oppo]，反之亦然；两种朝向任一命中即一致。
            bool same =
                (Same(remoteSelf, localSelf) && Same(remoteOppo, localOppo)) ||
                (Same(remoteSelf, localOppo) && Same(remoteOppo, localSelf));
            if (same)
            {
                _lastMismatch = null;
                return;
            }

            string signature = Join(remoteSelf) + "|" + Join(remoteOppo);
            if (signature == _lastMismatch)
                return;
            _lastMismatch = signature;

            Plugin.Logger.LogWarning(
                "[Consistency] 检测到失步（收到的 battleCode 与本地自算不一致）：" +
                "对方[self:生命/墓地/牌堆/EP/PP + 手牌 + 战场]=" + Join(remoteSelf) +
                " 对方[oppo]=" + Join(remoteOppo) +
                " 本地[self]=" + Join(localSelf) +
                " 本地[oppo]=" + Join(localOppo) +
                "。逐位比对可定位是哪一维（牌堆数/手牌索引/战场卡）先分叉。");

            // 2026-10-16 加：把本地这一侧的 key1/key2 拆到分量再打一遍。
            // key1 是 生命+墓地×2+牌堆×3+EP×4+PpTotal×5 的**一个整数**，光看它
            // 只能知道「差 3 = 少一张牌堆」，知道不了到底是生命还是牌堆/墓地。
            // 这里把每个玩家的五个分量与手牌索引原样列出，下一轮直接对着看就能定位。
            Plugin.Logger.LogWarning(
                "[Consistency] 本地分项：" + DescribeLocalBreakdown(mgr));
        }
        catch (Exception ex)
        {
            // 诊断绝不影响对局：任何异常都吞掉，只留一行 Debug。
            Plugin.Logger.LogDebug("[Consistency] 校验异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>
    /// 把本地两侧的 key1/key2 拆成原始分量（只读，不改任何状态）。
    /// 字段与 <c>NetworkConsistency.SetupConsistency</c>(Assembly-CSharp:152182) 逐字对齐。
    /// </summary>
    private static string DescribeLocalBreakdown(BattleManagerBase mgr)
    {
        var parts = new List<string>(2);
        for (int i = 0; i < 2; i++)
        {
            bool isPlayer = i == 0;
            BattlePlayerBase player = mgr.GetBattlePlayer(isPlayer);
            if (player == null)
            {
                parts.Add((isPlayer ? "本机" : "对手") + "=null");
                continue;
            }

            string name = isPlayer ? "本机" : "对手";
            int life = player.Class != null ? player.Class.Life : -1;
            int cemetery = player.CemeteryList != null ? player.CemeteryList.Count : -1;
            int deck = player.DeckCardList != null ? player.DeckCardList.Count : -1;
            var handIndexes = new List<string>();
            if (player.HandCardList != null)
            {
                for (int h = 0; h < player.HandCardList.Count; h++)
                {
                    BattleCardBase card = player.HandCardList[h];
                    handIndexes.Add(card == null ? "?" : card.Index.ToString());
                }
            }
            var field = new List<string>();
            if (player.InPlayCards != null)
            {
                foreach (BattleCardBase card in player.InPlayCards)
                {
                    if (card == null)
                        continue;
                    field.Add(card.Index + ":" + card.CardId + "/" + card.Atk + "/" + card.Life);
                }
            }

            parts.Add(
                name + "{生命=" + life + ", 墓地=" + cemetery + ", 牌堆=" + deck +
                ", EP=" + player.CurrentEpCount + ", PpTotal=" + player.PpTotal +
                ", 手牌索引=[" + string.Join(",", handIndexes.ToArray()) + "]" +
                ", 战场=[" + string.Join(",", field.ToArray()) + "]}");
        }
        return string.Join(" ", parts.ToArray());
    }

    private static string[] Slice(Dictionary<string, object> dict, int start)
    {
        var result = new string[3];
        for (int i = 0; i < 3; i++)
        {
            if (!dict.TryGetValue("key" + (start + i), out object value) || value == null)
                return null;
            result[i] = value.ToString();
        }
        return result;
    }

    private static bool Same(string[] a, string[] b)
    {
        return a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
    }

    private static string Join(string[] values)
    {
        return "[" + string.Join(",", values) + "]";
    }
}
