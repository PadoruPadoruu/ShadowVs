using System;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 用**游戏自带**的一致性校验（<c>battleCode</c>）做双端交叉仲裁。
    ///
    /// <para><b>这个机制本来就在。</b></para>
    ///
    /// 原生 <c>NetworkConsistency.SetupConsistency</c>(152182) 对**双方各算 3 个值**，
    /// 随**每一条**发送报文外发（<c>SendCommonParameter.battleCode</c>:166810/166843）：
    ///
    /// · <c>key1</c> = 生命 + 墓地×2 + 牌堆×3 + EP×4 + PpTotal×5
    /// · <c>key2</c> = Σ(序号 × 手牌.Index)
    /// · <c>key3</c> = Σ(战场卡：CardId + 序号×Index + Atk×2 + Life×3 + 进化×4 + 守护×5
    ///              + 不能被指定×6 + 无视守护×7 + 不能攻击×8 + 必杀×9 + 吸血×10 + 吟唱×11)
    ///
    /// 其中 <c>key1..key3</c> 是「我自己」，<c>key4..key6</c> 是「我看到的对手」。
    /// 它**不含任何隐藏信息**（手牌只用 Index、不用卡号），所以两端在状态一致时
    /// 这 6 个值必须完全相等。
    ///
    /// <para><b>为什么必须由服务器来做。</b></para>
    ///
    /// 现在的比对发生在**接收端**（<c>BattleConsistencyGuard</c>）：等消息到了，
    /// 本地自算一遍再比。而 <b>服务器是唯一同时持有双方 battleCode 的一方</b>
    /// ——它在一方报文到达的那一刻就能拿到「A 看到的 B」和「B 看到的自己」，
    /// 于是可以做原生做不到的交叉验证：
    ///
    ///   host.self(key1..3) ≡ guest.oppo(key4..6)
    ///   host.oppo(key4..6) ≡ guest.self(key1..3)
    ///
    /// 任一对不相等，就是**此刻**已经分叉，而且差值能直接定位到是哪一维
    /// （状态量 / 手牌 / 战场卡）。
    ///
    /// <para><b>三条边界（与既有原则一致）。</b></para>
    /// · 不改卡牌交互：只读报文里本来就有的字段，不写回、不改任何效果；
    /// · 不改联机感知：不加 URI、不加字段、不加延迟，接收端零改动；
    /// · 最底层：把「分叉检测」从接收端的事后自算，上移成服务器用双方上报值做的
    ///   交叉仲裁——这是只有服务器站的位置才能做的判断。
    /// </summary>
    internal sealed class ConsistencyArbiter
    {
        private readonly long[] _host = new long[6];
        private readonly long[] _guest = new long[6];
        private bool _hostSeen;
        private bool _guestSeen;
        private string _hostStamp = "?";
        private string _guestStamp = "?";
        private string _hostUri = "?";
        private string _guestUri = "?";

        /// <summary>
        /// 「状态推进」计数器：每收到一条带 battleCode 的战斗报文 +1。
        ///
        /// 这是判断两份 battleCode 能不能比的关键。两端的 playSeq 是**各自的下行投递
        /// 序号**，天然不同（实测 host=Judge#18 vs guest=Judge#14），只比「同类边界」
        /// 完全不够 —— 中间可能隔了 4 条动作报文，状态早变了几轮。首版就是这样刷出
        /// 34 条全是时机差的告警（房间 607084），而两端接收端的 [Consistency] 一次都
        /// 没报 —— 说明状态其实一致，纯粹是拿不同时刻的两份快照在比。
        ///
        /// 改成「两条报文之间没有任何别的状态推进」才比：只有紧邻的两份快照才有可比性。
        /// </summary>
        private int _sequence;
        private int _hostSequence = -1;
        private int _guestSequence = -1;

        /// <summary>「label + 差值向量」→ 出现次数。同义告警只 Warning 一次。</summary>
        private readonly System.Collections.Generic.Dictionary<string, int> _reportCounts =
            new System.Collections.Generic.Dictionary<string, int>();

        /// <summary>
        /// 只有双方停在同一类回合边界时才比对。
        ///
        /// 两端是各报各的：host 在 Judge#13 报一次，guest 在 TurnEnd#17 报一次，
        /// 中间隔着好几手动作，状态本就该不同。首版不做这个过滤，实测刷出十几条
        /// 全是时机差的告警（房间 465274），真正的分叉反而被淹没了。
        /// 回合边界（Judge / TurnStart / TurnEnd / TurnEndActions）是两端都会经过的
        /// 同步点，只在同类边界上比，才有可比性。
        /// </summary>
        private static bool IsTurnBoundary(string uri)
        {
            return uri == "Judge" || uri == "TurnStart" ||
                   uri == "TurnEnd" || uri == "TurnEndActions";
        }

        /// <summary>
        /// 记录一方上报的 battleCode，并与另一方最近一次上报做交叉验证。
        /// </summary>
        internal void Observe(JObject message, bool sourceIsHost, string roomId, string uri)
        {
            if (message == null)
                return;

            JObject battleCode = message["battleCode"] as JObject;
            if (battleCode == null)
                return;

            long[] values = new long[6];
            for (int i = 0; i < 6; i++)
            {
                JToken token = battleCode["key" + (i + 1)];
                if (token == null || !long.TryParse(token.ToString(), out values[i]))
                    return;
            }

            // 每条带 battleCode 的报文都代表一次状态推进（battleCode 本身就是
            // 发送端在「这一刻」的快照）。
            _sequence++;

            string stamp = uri + "#" + (message["playSeq"] ?? message["pubSeq"]);
            if (sourceIsHost)
            {
                Array.Copy(values, _host, 6);
                _hostSeen = true;
                _hostStamp = stamp;
                _hostUri = uri;
                _hostSequence = _sequence;
            }
            else
            {
                Array.Copy(values, _guest, 6);
                _guestSeen = true;
                _guestStamp = stamp;
                _guestUri = uri;
                _guestSequence = _sequence;
            }

            if (!_hostSeen || !_guestSeen)
                return;

            // 时机过滤一：只在回合边界（Judge / TurnStart / TurnEnd / TurnEndActions）
            // 上比 —— 那里两端都会经过，是最接近的同步点。
            if (!IsTurnBoundary(_hostUri) || !IsTurnBoundary(_guestUri))
                return;

            // 时机过滤一·补（2026-10-17 二次修正）：两端的边界**必须是同一类**。
            //
            // 只判「是边界」远远不够：TurnEnd 是「我这边的回合结束那一刻」的快照，
            // Judge 是「我收到对面结束回合、把结束效果跑完之后」的快照 —— 两者之间
            // 隔着一整套 TurnEndActions（回合结束触发效果、墓地/牌堆/手牌的结算）。
            // 拿它们相比，差值必然存在，且必然不是分叉。
            //
            // 实测（房间 253514）：20 条告警、10 组取样点，**全部**是
            // host=TurnEnd#N / guest=Judge#M 的错位组合，一组 Judge vs Judge 都
            // 没有出现过；同局接收端 [Consistency]（同一报文内的严格比对）0 条。
            // 也就是说这 20 条 100% 是「拿两个不同阶段的快照在比」。
            if (!string.Equals(_hostUri, _guestUri, StringComparison.Ordinal))
            {
                Plugin.Logger.LogDebug(
                    $"[Arbiter] 跳过比对（边界类型不同：host={_hostUri} guest={_guestUri}" +
                    $" —— TurnEnd 与 Judge 之间隔着整套结束效果结算）：" +
                    $"host={_hostStamp} guest={_guestStamp}");
                return;
            }

            // 时机过滤二（更硬）：两份快照之间不能夹任何别的状态推进。
            // 紧邻的一条报文最多差 1（自己这一条），差 2 以上说明中间有动作，
            // 状态本就该不同 —— 那不是分叉，是取样点不同。
            int gap = Math.Abs(_hostSequence - _guestSequence);
            if (gap > 1)
            {
                Plugin.Logger.LogDebug(
                    $"[Arbiter] 跳过比对（取样点相隔 {gap} 条报文，状态本就不同）：" +
                    $"host={_hostStamp} guest={_guestStamp}");
                return;
            }

            // host 看到的 guest（host 的 key4..6）应等于 guest 自己（guest 的 key1..3）
            Compare(roomId, "host 眼中的 guest vs guest 自己",
                Oppo(_host), Self(_guest));
            // guest 看到的 host（guest 的 key4..6）应等于 host 自己（host 的 key1..3）
            Compare(roomId, "guest 眼中的 host vs host 自己",
                Oppo(_guest), Self(_host));
        }

        private void Compare(string roomId, string label, long[] a, long[] b)
        {
            if (a == null || b == null)
                return;
            if (a[0] == b[0] && a[1] == b[1] && a[2] == b[2])
                return;

            // 去重按「label + 差值向量」：真正的分叉会**稳定重复**出现同一个差值，
            // 只需要在第一次出现时提醒一次（后续换成 Debug 计数），否则一场对局能刷
            // 出几十条同义 Warning，把真正的分叉淹掉。
            string signature = label + "|" + (a[0] - b[0]) + "," + (a[1] - b[1]) + "," + (a[2] - b[2]);
            if (_reportCounts.TryGetValue(signature, out int seen))
            {
                _reportCounts[signature] = seen + 1;
                Plugin.Logger.LogDebug(
                    $"[Arbiter] 同一差值第 {seen + 1} 次出现（{label}，差 " +
                    $"{a[0] - b[0]}/{a[1] - b[1]}/{a[2] - b[2]}）");
                return;
            }
            _reportCounts[signature] = 1;

            StringBuilder text = new StringBuilder();
            text.Append($"[Arbiter] 房间 {roomId} 双端状态不一致（{label}）：");
            text.Append($"A=[{Join(a)}] B=[{Join(b)}]");
            for (int i = 0; i < 3; i++)
            {
                if (a[i] == b[i])
                    continue;
                text.Append($" | key{i + 1} 差 {a[i] - b[i]}（{DescribeKey(i + 1)}）");
            }
            text.Append($" | 取样点 host={_hostStamp} guest={_guestStamp}");
            text.Append("（两份快照之间无其它状态推进，取样点可比 ⇒ 这不是时机差）；");
            text.Append("差值稳定复现即为真分叉，请对照接收端 [Consistency] 行。");

            Plugin.Logger.LogWarning(text.ToString());
        }

        private static string DescribeKey(int key)
        {
            switch (key)
            {
                case 1:
                    return "生命/墓地/牌堆/EP/PP 合成量";
                case 2:
                    return "手牌索引集合";
                default:
                    return "战场逐卡（卡号/攻防/进化/守护/吟唱）";
            }
        }

        private static long[] Self(long[] v)
        {
            return new[] { v[0], v[1], v[2] };
        }

        private static long[] Oppo(long[] v)
        {
            return new[] { v[3], v[4], v[5] };
        }

        private static string Join(long[] v)
        {
            return v[0] + "," + v[1] + "," + v[2];
        }

        internal void Reset()
        {
            _hostSeen = false;
            _guestSeen = false;
            _hostUri = "?";
            _guestUri = "?";
            _reportCounts.Clear();
            _sequence = 0;
            _hostSequence = -1;
            _guestSequence = -1;
            Array.Clear(_host, 0, 6);
            Array.Clear(_guest, 0, 6);
        }
    }
}
