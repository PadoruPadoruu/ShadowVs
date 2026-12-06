using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 重写管线的**阶段不变量**校验（纯诊断，不改行为）。
    ///
    /// 为什么要它：管线的正确性依赖若干**隐性契约**——它们此前只散落在各处的
    /// 注释里。一旦某次改动破坏了其中之一，症状是「接收端静默错效果」，极难定位
    /// （激奏 cost 投影事故就是典型：契约被破坏，但没有一处会报警）。
    /// 这里把契约显性化：管线跑完后逐条断言，破坏就打日志。
    ///
    /// 契约清单（每条都对应接收端的一处硬要求）：
    ///
    ///   I1 knownList 必须排在 uList 之前。
    ///      接收端 ConvertReceiveDataToMakeData 按「字典顺序」逐个 case；而
    ///      MakeReceiveCardDataList 里的激奏/结晶契约是一把**全局一次性锁**
    ///      （`!_isSettingMutationAfterCardId && IsAcceleratedOrCrystallize`）。
    ///      非空 uList 会先抢走这把锁，把 mutationAfterCardId 覆写成 uList 首条
    ///      CardId，随后 knownList 再解析时锁已被吃掉 → 激奏契约失效。
    ///      （对应 BattleSession.EnsureKnownListBeforeUList）
    ///
    ///   I2 每个 knownList / uList 条目必须**结构上**带 idx 或 idxList 键。
    ///      接收端 MakeReceiveCardData 两者都不存在才走
    ///      `Debug.LogError("BaseMakeReceiveCardData Not idx")` 并把条目丢弃。
    ///
    ///   I3 树中所有 isSelf 只能是 0 或 1。
    ///      FlipBattlePerspective 只翻转 0/1；其他值保持原样 → 接收端
    ///      `isOpponent = (isSelf != 1)` 会把视角判错。（targetList/oppoTargetList
    ///      内部是「行动方的目标相对视角」，本就不翻转，故跳过。）
    ///
    ///   I4 knownList 条目的 cardId 若存在必须 &gt; 0。
    ///      占位符泄漏检查：EnforceResolvedIdentities 应已清除所有「声明公开/打出、
    ///      但身份无法解析」的 CardId==0 占位符；漏网会让接收端带着一张身份不明的卡
    ///      把动作静默跑完。（CardId 字段**不存在**是允许的——匿名 spellboost 条目。）
    ///
    /// 注意：本类是**只读诊断**。它不修改 clone，不参与转发，异常全吞。
    /// </summary>
    internal static class BattlePipelineInvariants
    {
        // 同一 (uri, 契约) 只报一次，避免刷屏；进程内有效。
        private static readonly HashSet<string> _reported =
            new HashSet<string>(StringComparer.Ordinal);

        internal static void Verify(JObject clone, string uri, bool sourceIsHost)
        {
            if (clone == null)
                return;
            try
            {
                CheckKnownListBeforeUList(clone, uri, sourceIsHost);
                CheckEntryIndexes(clone, uri, sourceIsHost, "knownList");
                CheckEntryIndexes(clone, uri, sourceIsHost, "uList");
                CheckIsSelfValues(clone, uri, sourceIsHost);
                CheckKnownListCardIds(clone, uri, sourceIsHost);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[Invariant] 不变量校验异常（{uri}）：{exception.Message}");
            }
        }

        // I1：knownList 的 JProperty 顺序必须早于 uList。
        private static void CheckKnownListBeforeUList(
            JObject clone, string uri, bool sourceIsHost)
        {
            int knownOrder = -1;
            int uListOrder = -1;
            int order = 0;
            foreach (JProperty property in clone.Properties())
            {
                if (string.Equals(property.Name, "knownList", StringComparison.Ordinal))
                    knownOrder = order;
                else if (string.Equals(property.Name, "uList", StringComparison.Ordinal))
                    uListOrder = order;
                order++;
            }

            if (knownOrder >= 0 && uListOrder >= 0 && knownOrder > uListOrder)
            {
                Report(uri, sourceIsHost, "I1",
                    $"knownList(#{knownOrder}) 排在 uList(#{uListOrder}) 之后——" +
                    "接收端一次性激奏锁会被 uList 抢走，激奏契约可能失效");
            }
        }

        // I2：每个条目必须**结构上**带 idx 或 idxList 键。
        // 判据与接收端报错分支精确对应：MakeReceiveCardData 先看 idx 键、再看
        // idxList 键，两者都不存在才走 Debug.LogError("BaseMakeReceiveCardData Not idx")。
        // （不做「可解析为整数」的更严判据——分组字符串 idx 是协议允许的形态，
        //  接收端会用 ConvertToInt 处理，不属本契约范围。）
        private static void CheckEntryIndexes(
            JObject clone, string uri, bool sourceIsHost, string listName)
        {
            if (!(clone[listName] is JArray entries))
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                if (!(entries[i] is JObject entry))
                    continue;
                if (entry["idx"] != null || entry["idxList"] != null)
                    continue;

                Report(uri, sourceIsHost, "I2",
                    $"{listName}[{i}] 既无 idx 也无 idxList 键——" +
                    "接收端会 Debug.LogError(\"BaseMakeReceiveCardData Not idx\") 并丢弃该条目");
                return; // 同一消息同契约只报一次
            }
        }

        // I3：树中所有 isSelf 必须是 0/1（targetList/oppoTargetList 内部除外）。
        private static void CheckIsSelfValues(
            JObject clone, string uri, bool sourceIsHost)
        {
            WalkForIsSelf(clone, uri, sourceIsHost, 0);
        }

        private static void WalkForIsSelf(
            JToken token, string uri, bool sourceIsHost, int depth)
        {
            // 深度护栏：协议树很浅，超过 12 层说明结构异常，不再深入。
            if (token == null || depth > 12)
                return;

            if (token is JObject obj)
            {
                foreach (JProperty property in obj.Properties())
                {
                    if (string.Equals(property.Name, "targetList", StringComparison.Ordinal) ||
                        string.Equals(property.Name, "oppoTargetList", StringComparison.Ordinal))
                    {
                        continue; // 目标列表保留行动方视角，不参与翻转
                    }
                    if (string.Equals(property.Name, "isSelf", StringComparison.Ordinal))
                    {
                        if (BattleMessageSemantics.TryGetInt(property.Value, out int side) &&
                            side != 0 && side != 1)
                        {
                            Report(uri, sourceIsHost, "I3",
                                $"isSelf 出现非法值 {side}——" +
                                "视角翻转只处理 0/1，接收端会把视角判错");
                            return;
                        }
                        continue;
                    }
                    WalkForIsSelf(property.Value, uri, sourceIsHost, depth + 1);
                }
                return;
            }

            if (token is JArray array)
            {
                for (int i = 0; i < array.Count; i++)
                    WalkForIsSelf(array[i], uri, sourceIsHost, depth + 1);
            }
        }

        // I4：knownList 条目的 cardId 若存在必须 > 0。
        private static void CheckKnownListCardIds(
            JObject clone, string uri, bool sourceIsHost)
        {
            if (!(clone["knownList"] is JArray known))
                return;

            for (int i = 0; i < known.Count; i++)
            {
                if (!(known[i] is JObject entry))
                    continue;
                if (entry["cardId"] == null)
                    continue; // 匿名条目（如 spellboost 载体）合法
                if (!BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) ||
                    cardId <= 0)
                {
                    Report(uri, sourceIsHost, "I4",
                        $"knownList[{i}] 的 cardId 非正数——" +
                        "公开占位符泄漏，接收端会带着身份不明的卡静默跑完动作");
                    return;
                }
            }
        }

        private static void Report(string uri, bool sourceIsHost, string code, string detail)
        {
            string key = (uri ?? "<none>") + "|" + code;
            lock (_reported)
            {
                if (!_reported.Add(key))
                    return;
            }
            Plugin.Logger.LogWarning(
                $"[Invariant] 契约 {code} 被破坏（{uri} 来自 {(sourceIsHost ? "host" : "guest")}）：{detail}");
        }
    }
}
