using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 出站前的「可接收性预检」——服务器在把报文发出去**之前**，先自己走一遍
    /// 接收端 <c>OperateReceiveChecker.IsOperateReceive</c>(158056) 会走的那几道闸门。
    ///
    /// <para><b>为什么必须有这一层。</b></para>
    ///
    /// 原生协议里，官方服务器是隐藏信息的**唯一权威**：客户端从不自己写
    /// <c>knownList</c>，那是官方服务器在揭示时补的；客户端拿到的每一条动作，
    /// 官方服务器都已保证它按自己本地状态能原样重放。所以客户端的那个
    /// <c>IsOperateReceive</c> 在官方环境下**永远不会返回 false** —— 它只是防御性检查。
    ///
    /// 我们的服务器一开始只做了「转发 + 按场景补几个字段」，把「接收端能不能
    /// 重放这一手」这件事留给了接收端自己的本地模拟去碰运气。于是每次实测
    /// 暴露一个缺口（先是崩溃、再是缺卡、再是缺目标），就补一个——那是打补丁，
    /// 不是服务器该有的样子：服务器自己从不知道这一手发出去会不会被拒。
    ///
    /// <para><b>这一层做的事。</b></para>
    ///
    /// 用服务器自己的权威账本（身份账本 + 区域账本 + 已声明账本）复算每一道闸门，
    /// 把「接收端此刻能不能通过」这件事**变成服务器自己可观测的事实**：
    ///
    /// 1. 打出卡在不在接收端的卡宇宙里（已声明？服务器认不认识？）；
    /// 2. 它在权威账本里的区域是不是 Hand（:158124 的硬要求）；
    /// 3. 每个目标归属谁、服务器认不认识、在哪个区域。
    ///
    /// 只要有任何一项不具备，就打一条 Warning 把**缺的是哪一项**说出来。
    /// 它是纯诊断：不改报文、不改行为，只把「接收端会静默丢弃」提前成
    /// 「服务器在发送前就已经知道」。
    ///
    /// <para><b>三条边界。</b></para>
    /// · 不改卡牌交互：不碰任何技能 / 数值 / 效果；
    /// · 不改联机感知：不加 URI、不加字段、不加延迟，接收端零改动；
    /// · 最底层：把「接收端能否重放」从接收端的本地猜测，上移成服务器用权威
    ///   状态做的裁决——这正是官方服务器在补 knownList 时承担的角色。
    /// </summary>
    internal static class ReceivabilityAudit
    {
        /// <summary>
        /// 预检一条出站报文。返回不具备的项数（0 = 全部具备）。
        /// </summary>
        internal static int Audit(
            JObject message,
            string uri,
            bool sourceIsHost,
            CardIdentityRegistry identities,
            string roomId)
        {
            if (message == null || identities == null)
                return 0;
            if (!string.Equals(uri, "PlayActions", StringComparison.Ordinal))
                return 0;

            string side = sourceIsHost ? "host" : "guest";
            List<string> parts = new List<string>();
            int gaps = 0;

            // 闸门 1 + 2：打出卡。IsOperateReceive(:158118) 要求它在接收端存在，
            // :158124 要求它的区域是 Hand。
            if (BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) &&
                playIndex > 0)
            {
                bool declared = identities.IsDeclaredIndex(sourceIsHost, playIndex);
                bool known = identities.TryGetZone(
                    sourceIsHost, playIndex, out var zone);
                parts.Add(
                    $"playIdx={playIndex}[" +
                    (declared ? "已声明" : "未声明") + "," +
                    (known ? "服务器区域=" + zone : "服务器不认识") + "]");
                if (!declared)
                    gaps++;
                if (known && zone != NetworkBattleDefine.NetworkCardPlaceState.Hand)
                {
                    // 注意：这里**不算缺口**。服务器的区域账本记的是这一手**执行之后**
                    // 的归属（打出后随从进战场、激奏进墓地），而接收端 :158124 检查的是
                    // **执行之前**「这张牌还在不在手牌」——两者本就不该相等。
                    // 2026-10-17 房间 465274 实测：结晶打出后账本=Field 而接收端照常
                    // result=True，把它算成缺口只会淹没真正的缺口。
                    parts.Add($"打出后归属={zone}（接收端执行前要求 Hand，属预期差异）");
                }
            }

            // 闸门 3：目标。IsSelectSkillCheck(:158184) 要能按索引解析出卡对象，
            // 且该对象要落在本地算出的可选集合里。归属靠 isSelf 判定——
            // 两端卡组索引是各自独立编号的（都是 1..40），同一个索引号在两侧
            // 指向不同的卡。
            JArray targets = message["targetList"] as JArray ??
                             message["oppoTargetList"] as JArray;
            for (int i = 0; targets != null && i < targets.Count; i++)
            {
                JObject target = targets[i] as JObject;
                if (target == null)
                    continue;
                if (!BattleMessageSemantics.TryGetInt(target["targetIdx"], out int index) ||
                    index <= 0)
                {
                    continue;
                }

                bool self = !BattleMessageSemantics.TryGetInt(target["isSelf"], out int isSelf) ||
                            isSelf != 0;

                // 目标是接收端自己的卡（isSelf=0）：它手里有真卡，服务器不该插手，
                // 也不必为它操心——但归属一旦判错，接收端就会拿自己一侧的同号卡
                // 去比对，必然不匹配，所以这里要把归属显式记下来。
                string owner = self ? "属发送方" : "属接收方";
                if (self)
                {
                    bool declared = identities.IsDeclaredIndex(sourceIsHost, index);
                    bool known = identities.TryGetZone(sourceIsHost, index, out var zone);
                    parts.Add(
                        $"目标 idx={index}[{owner}," +
                        (declared ? "已声明" : "未声明") + "," +
                        (known ? "服务器区域=" + zone : "服务器不认识") + "]");
                    if (!declared)
                        gaps++;
                }
                else
                {
                    parts.Add($"目标 idx={index}[{owner},接收端自有]");
                }
            }

            if (parts.Count == 0)
                return 0;

            string detail = string.Join(" ", parts.ToArray());
            if (gaps > 0)
            {
                Plugin.Logger.LogWarning(
                    $"[Receivable] 房间 {roomId} {uri} 来自 {side}：可接收性预检有 {gaps} 项不具备" +
                    $" —— {detail}。" +
                    "接收端 IsOperateReceive 会据此判 false 并静默丢弃整条动作。");
            }
            else
            {
                Plugin.Logger.LogDebug(
                    $"[Receivable] 房间 {roomId} {uri} 来自 {side}：可接收性预检全部具备 —— {detail}");
            }
            return gaps;
        }
    }
}
