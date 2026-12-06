using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 协议语义判据的**唯一来源**（single source of truth）。
    ///
    /// 为什么存在：2026-10-09~10 的激奏 cost 投影事故，根因不是「某处逻辑写错」，
    /// 而是**同一语义的判据散落多处、且与游戏自身的解析语义不等价**——
    ///   · 揭示侧用 OR 判据、费用侧只查 keyAction；
    ///   · 而且比较方式用 `type == "Accelerated"`（只认枚举名），
    ///     而游戏序列化的是**数字**（KeyActionType: Accelerated=2/Crystallize=3），
    ///     接收端用 `Enum.Parse`（名字/数字都认）→ 判据永远不命中。
    ///
    /// 结论：凡是「与游戏协议字段语义相关」的判据，一律**集中在这里**，
    /// 每个方法都注明它对照游戏反编译的哪个方法，避免再次各写一份、慢慢漂移。
    /// </summary>
    internal static class BattleMessageSemantics
    {
        internal static bool TryGetInt(JToken value, out int result)
        {
            result = 0;
            return value != null && int.TryParse(value.ToString(), out result);
        }

        /// <summary>
        /// 枚举一个寄存器/条目里的索引集合。规则必须与**接收端**一致：
        /// <c>NetworkBattleReceiver.MakeReceiveCardData</c> 是
        /// <c>if (idx) … else if (idxList) …</c> —— **idx 优先、idxList 兜底**。
        ///
        /// ⚠️ 2026-10-10 复核发现：本方法原来写成 <c>idxList ?? idx</c>（**优先级相反**）。
        /// 当时无实害，因为两种键从不共存——<c>MakeUList:208</c> 只写 idxList，
        /// <c>RegisterActionBase.MakeSendData:141</c> 只写 idx。但一旦某条条目同时带上两者，
        /// mod 与接收端就会**取到不同的索引** → 静默失步。故改为与接收端同序。
        /// </summary>
        internal static IEnumerable<int> EnumerateIndexes(JObject entry)
        {
            return EnumerateIndexToken(entry["idx"] ?? entry["idxList"]);
        }

        /// <summary>
        /// 从一段 JToken（数组或标量）里枚举正整数索引。数组里 &lt;=0 的元素
        /// （如 MakeUList 牌堆不足时追加的 -99 哨兵）与不可解析的分组字符串都被跳过。
        /// </summary>
        internal static IEnumerable<int> EnumerateIndexToken(JToken indexes)
        {
            if (indexes == null)
                yield break;

            if (indexes is JArray array)
            {
                for (int i = 0; i < array.Count; i++)
                {
                    if (TryGetInt(array[i], out int index) && index > 0)
                        yield return index;
                }
                yield break;
            }

            if (TryGetInt(indexes, out int single) && single > 0)
                yield return single;
        }

        /// <summary>
        /// 条目是否「发送方自己的牌」：<c>isSelf</c> 缺省或 != 0。
        /// isSelf=0 表示对手（即接收方自己的牌，接收方本来就认识），不需要补身份。
        /// </summary>
        internal static bool IsSenderOwned(JObject entry)
        {
            return !TryGetInt(entry["isSelf"], out int side) || side != 0;
        }

        /// <summary>
        /// 本条消息是不是「激奏 / 结晶打出」。
        ///
        /// ⚠️ 判据必须与接收端**逐字等价**：接收端是
        /// <c>(KeyActionType)Enum.Parse(typeof(KeyActionType), value.ToString())</c>，
        /// 而 <c>Enum.Parse</c> **同时接受「枚举名」与「数字」**。游戏序列化的是**数字**
        /// （<c>SendKeyActionDataManager.KeyActionType</c>：None=0, Choice=1,
        /// Accelerated=2, Crystallize=3）——所以这里必须用 <c>Enum.TryParse</c>，
        /// 绝不能用 <c>type == "Accelerated"</c> 的纯字符串比较（只认名字 → 永不命中）。
        /// </summary>
        internal static bool IsAcceleratedOrCrystallizePlay(JObject message)
        {
            JArray actions = message?["keyAction"] as JArray;
            for (int i = 0; actions != null && i < actions.Count; i++)
            {
                JObject action = actions[i] as JObject;
                if (action == null)
                    continue;
                string type = action["type"]?.ToString();
                if (string.IsNullOrEmpty(type))
                    continue;
                if (Enum.TryParse(type, out SendKeyActionDataManager.KeyActionType keyActionType) &&
                    (keyActionType == SendKeyActionDataManager.KeyActionType.Accelerated ||
                     keyActionType == SendKeyActionDataManager.KeyActionType.Crystallize))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
