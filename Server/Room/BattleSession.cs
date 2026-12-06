using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Shadowbus.Server.SocketIO;
using Wizard;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// Keeps the logical battle streams for one room. The game uses the
    /// sender's pubSeq for ACK/retry, while every receiver has its own
    /// playSeq. A session therefore owns one independent bridge per
    /// direction and per Socket.IO event stream.
    /// </summary>
    public sealed class BattleSession
    {
        private readonly object _sync = new object();
        private readonly Dictionary<StreamKey, SequenceBridge> _bridges =
            new Dictionary<StreamKey, SequenceBridge>();
        private readonly Dictionary<string, InitRoomBattleState> _initStates =
            new Dictionary<string, InitRoomBattleState>(StringComparer.Ordinal);
        private readonly CardIdentityRegistry _identities = new CardIdentityRegistry();

        // 双端状态交叉仲裁：用游戏自带的 battleCode 做「A 眼中的 B vs B 自己」比对。
        // 详见 ConsistencyArbiter 注释——这是只有服务器站的位置才能做的判断。
        private readonly ConsistencyArbiter _arbiter = new ConsistencyArbiter();

        /// <summary>
        /// 当前活跃对局的登记表（主机进程内）。客户端侧的「牌堆索引交换」观测补丁
        /// （<c>BattleDeckShuffleTracker</c>）通过它把交换对回写到服务端模型——因为
        /// 主机客户端会同时模拟双方牌堆，所以主机进程一个挂钩即可覆盖两边。
        /// 开战（TryBeginMatched）时登记；仅主机进程有非空值。
        /// </summary>
        internal static CardIdentityRegistry ActiveIdentities;
        private readonly HiddenCardStateRegistry _hiddenCardStates =
            new HiddenCardStateRegistry();
        private bool _matchedSent;
        private bool _battleStartSent;
        private bool _dealSent;
        private bool _readySent;
        private string _hostPlayerId;
        private string _guestPlayerId;
        private int _battleSeed;
        private int _battleFieldId;
        private bool _hostFirst;
        private int[] _hostCards;
        private int[] _guestCards;
        private MulliganState _hostMulligan;
        private MulliganState _guestMulligan;
        // 洗牌种子（XorShift「索引变更」）：官方服务端开战时为双方各生成一个
        // idxChangeSeed，随 Deal/Ready 下发；客户端据此对牌堆做确定性洗牌
        // （BattlePlayerBase.AddToDeckCardIndexChange → XorShift.GetChangeInt）。
        // 下发后，服务端必须同步镜像这次索引交换（见 CardIdentityRegistry.ApplyIndexPermutation
        // 与 BattleDeckShuffleTracker）。XorShift(seed=-1) 表示不激活，故种子必须非 -1。
        private int _hostIdxChangeSeed;
        private int _guestIdxChangeSeed;
        private string _lastPlayPlayerId;
        private string _lastTurnEndActionsPlayerId;
        private string _turnTransitionPlayerId;
        private DateTime _turnTransitionUtc;

        private string _lastTurnEndPlayerId;
        private string _lastTurnEndFinalPlayerId;
        private string _lastDeckoutPlayerId;
        private string _lastSpecialWinPlayerId;
        // ═══ 追加回合（orderList 寄存器 exTurn）的服务端模型（第八版，2026-10-16）═══
        //
        // 协议事实（反编译确认）：
        //   · `RegisterExtraTurn.MakeSendData()`(161877) 序列化成
        //         { exTurn: { count: 追加次数, isSelf: 0/1 } }
        //     进 orderList；`isSelf` 由 `NetworkSkill_extra_turn`(70325) 用
        //     `ownerCard.IsPlayer` 填 ⇒ **按发送端自己的视角**：
        //        isSelf=1 ⇒ 「本回合结束后追加 count 次自己的回合」归发送者本人
        //                    （次元超越一类，也是唯一需要服务端插手的一族）；
        //        isSelf=0 ⇒ 归对手（grant 类）。
        //   · 该寄存器全程序集**只发不收**（接收端只自己重放技能），而
        //     `extraTurnCount` 只有 `ControlTurnStart`(116905) 的两条分支会消费
        //     ⇒ 「谁还欠几次自己的回合」只能由服务端按报文自己记。
        //
        // 这份记账只有两个用途（都在 SocketIoServer）：
        //   ① 回声：持有者结束回合时，把他的 TurnEnd 回声给**他本人**；
        //   ② Judge 闸门：追加回合链上把**非持有者**的 Judge 丢掉。
        // 为什么必须这样做、以及为什么第八版改掉了第七版的「回声即消费」，见
        // `SocketIoServer` 的 TurnEnd / Judge 两处注释（那里有完整的消息轨迹推演）。
        //
        // 核心不变量（第八版）：`Owed` = 该玩家**还欠自己几次追加回合**，
        //   · 只在观测到「施法者本人」的 `exTurn{isSelf=1, count}` 时累加；
        //   · 只在观测到**持有者自己的 TurnStart**（= 一格追加回合真的开出来了）时减一；
        //   · 归零即删除记录（链结束）。
        // 「消费点是 TurnStart 而不是回声」是这一版的关键：回声与非持有者的 Judge 是
        // TurnEnd 之后同一时刻的两条并发分支，而持有者的 TurnStart 要等「回声 → 持有者
        // 自己 SendJudge → loopback → 开回合动画」之后才到，中间隔着一个往返；若回声即
        // 消费，k=1 时非持有者的 Judge 到达时 Owed 已是 0 ⇒ 闸门放行 ⇒ 见 SocketIoServer。
        private sealed class ExtraTurnLedger
        {
            /// <summary>该玩家还欠自己几次追加回合（&gt;0 时记录才存在）。</summary>
            public int Owed;

            /// <summary>最后一次授予/消费时刻（兜底超时，见 <see cref="ExtraTurnWindowSeconds"/>）。</summary>
            public DateTime Utc;

            /// <summary>
            /// 最近一次计入欠账的 pubSeq。客户端 ack 丢失时原生可靠层会用**同一个
            /// pubSeq** 重发同一条报文（`EmitMsgUriPack` 的 fixedSeqNumber 分支，172328）；
            /// 不挡的话一次授予会被记两格 ⇒ 持有者多打一个回合 + 非持有者被多丢一条 Judge。
            /// </summary>
            public int LastCreditSeq;
        }

        private readonly Dictionary<string, ExtraTurnLedger> _extraTurns =
            new Dictionary<string, ExtraTurnLedger>(StringComparer.Ordinal);

        /// <summary>
        /// 单个玩家的追加回合欠账上限（畸形/重放报文的兜底）。正常数值是个位数
        /// （一张次元超越 = 1，同回合两张 = 2）；给到 16 是为了**绝不截断合法叠加**
        /// ——欠账被截断会让回声少发一次，持有者那一侧就再也开不出那一格追加回合
        /// （客户端 `extraTurnCount` 还在，服务端却不再回声 ⇒ 双方各等一个回合）。
        /// </summary>
        private const int ExtraTurnOwedCap = 16;

        /// <summary>
        /// Judge 去重用的「该玩家最近处理过的 Judge pubSeq」。原生可靠层重发同一条
        /// Judge 时 pubSeq 不变；不去重的话链尾之后 `JudgeOperation` 会跑两次 ⇒
        /// `ControlTurnStart` 连开两个回合（两端失步）。
        /// </summary>
        private readonly Dictionary<string, int> _lastJudgeSeq = new Dictionary<string, int>(StringComparer.Ordinal);
        // 牌堆不足胜利（orderList 寄存器 reverseDeckOut，RegisterShortageDeckWin）：
        // 载荷只有 isSelf，标识「谁因对方牌堆耗尽而获胜」。
        private string _lastShortageWinPlayerId;
        private BattleEventKind _lastBattleEvent;
        private BattleOutcome _outcome;

        public BattleSession(string roomId)
        {
            RoomId = roomId ?? throw new ArgumentNullException(nameof(roomId));
        }

        public string RoomId { get; }

        /// <summary>交接完成（对方已行动），解除盯梢。</summary>
        internal void ClearTurnTransition()
        {
            lock (_sync)
            {
                _turnTransitionPlayerId = null;
                _turnTransitionUtc = default;
            }
        }

        /// <summary>回合交接信息（供看门狗检测"该行动的一方迟迟不动"）。</summary>
        internal bool TryGetTurnTransition(
            out string endedPlayerId,
            out DateTime endedUtc)
        {
            lock (_sync)
            {
                endedPlayerId = _turnTransitionPlayerId;
                endedUtc = _turnTransitionUtc;
            }
            return endedPlayerId != null;
        }

        /// <summary>
        /// 追加回合欠账在多长时间内仍然有效。覆盖「打出追加回合卡 → 思考 → 结束回合」
        /// 的整段间隔；超时即视为失效，避免残留记录影响后续回合。
        /// 第八版起这只是一个**兜底**：真正的账本是 <see cref="ExtraTurnLedger.Owed"/>。
        /// </summary>
        internal const double ExtraTurnWindowSeconds = 300.0;

        /// <summary>
        /// 该玩家**是否还欠自己追加回合**（= 他的 TurnEnd 需要回声）。
        /// 记录不存在 / 超时 / 欠账为 0 时为 false。
        /// </summary>
        /// <param name="owed">还欠几次。</param>
        internal bool TryGetExtraTurnEcho(string playerId, out int owed)
        {
            owed = 0;
            if (string.IsNullOrEmpty(playerId))
                return false;
            lock (_sync)
            {
                if (!TryGetLedgerLocked(playerId, out ExtraTurnLedger ledger) || ledger.Owed <= 0)
                    return false;
                owed = ledger.Owed;
                return true;
            }
        }

        /// <summary>
        /// Judge 闸门：判断「来自 <paramref name="judgeSenderId"/> 的这条 Judge 是否必须
        /// 丢弃」。成立条件 = **它的对手还欠追加回合**。
        ///
        /// 为什么条件落在「对手」而不是「发送方」：Judge 在发送方客户端走
        /// `JudgeOperation → ControlTurnStartPlayer()`(155161 → 116895)，
        /// 而 `ControlTurnStartPlayer` 绑的是 `self = BattleEnemy`（发送方的对手）——
        /// 只要对手 `IsExtraTurn` 为真，它就会**在发送方这一侧把对手的追加回合跑一遍**
        /// （额度 -1）；紧接着对手真正的 TurnStart 又让它跑第二遍。链上只允许后一条路径，
        /// 所以前一条（= 发送方的 Judge）要在服务端就丢掉。
        /// </summary>
        /// <param name="holderId">还欠追加回合的那一方（诊断用）。</param>
        /// <param name="holderOwed">还欠几次（诊断用）。</param>
        internal bool ShouldShieldJudgeFrom(string judgeSenderId, out string holderId, out int holderOwed)
        {
            holderId = null;
            holderOwed = 0;
            if (string.IsNullOrEmpty(judgeSenderId))
                return false;
            lock (_sync)
            {
                // 对战收尾（TurnEndFinal / 特殊胜利 / 牌堆耗尽 / 胜负已判）期间一律放行：
                // 那几条 Judge 是收尾握手用的（`TurnEndFinalOperation` → `SendJudge()`），
                // 丢掉可能把结算卡住。收尾一旦发生，本局余下时间都不再拦。
                if (IsBattleEndingLocked())
                    return false;
                string opponentId = GetOpponentPlayerId(judgeSenderId);
                if (string.IsNullOrEmpty(opponentId))
                    return false;
                if (!TryGetLedgerLocked(opponentId, out ExtraTurnLedger ledger) || ledger.Owed <= 0)
                    return false;
                holderId = opponentId;
                holderOwed = ledger.Owed;
                return true;
            }
        }

        /// <summary>
        /// 对战收尾是否已在飞行中（调用方必须已持有 <see cref="_sync"/>）。
        /// `TurnEndFinal` 只在 `BattleFinishToTurnEndFinal`(122426) 里发，正常回合结束
        /// 不会产生它，所以这几个标记都是「本局正在结束」的可信信号。
        /// </summary>
        private bool IsBattleEndingLocked()
        {
            return _outcome != null ||
                _lastBattleEvent == BattleEventKind.TurnEndFinal ||
                !string.IsNullOrEmpty(_lastSpecialWinPlayerId) ||
                !string.IsNullOrEmpty(_lastDeckoutPlayerId) ||
                !string.IsNullOrEmpty(_lastShortageWinPlayerId);
        }

        /// <summary>
        /// Judge 去重：同一玩家用同一个 pubSeq 重发的 Judge 只处理第一次。
        /// 返回 true ⇒ 这是重发，应当忽略。
        /// </summary>
        internal bool IsDuplicateJudgeSequence(string playerId, int pubSeq)
        {
            if (string.IsNullOrEmpty(playerId) || pubSeq <= 0)
                return false;
            lock (_sync)
            {
                if (_lastJudgeSeq.TryGetValue(playerId, out int last) && pubSeq <= last)
                    return true;
                _lastJudgeSeq[playerId] = pubSeq;
                return false;
            }
        }

        /// <summary>
        /// 取记录（调用方必须已持有 <see cref="_sync"/>）。过期的记录在这里顺手删掉。
        /// </summary>
        private bool TryGetLedgerLocked(string playerId, out ExtraTurnLedger ledger)
        {
            ledger = null;
            if (string.IsNullOrEmpty(playerId))
                return false;
            if (!_extraTurns.TryGetValue(playerId, out ExtraTurnLedger found))
                return false;
            if ((DateTime.UtcNow - found.Utc).TotalSeconds >= ExtraTurnWindowSeconds)
            {
                _extraTurns.Remove(playerId);
                return false;
            }
            ledger = found;
            return true;
        }

        internal void RecordBattleEvent(string playerId, string uri, JToken message)
        {
            if (string.IsNullOrEmpty(playerId) || string.IsNullOrEmpty(uri))
                return;

            lock (_sync)
            {
                switch (uri)
                {
                    case "PlayActions":
                        _lastPlayPlayerId = playerId;
                        _lastBattleEvent = BattleEventKind.PlayActions;
                        break;
                    case "TurnEndActions":
                        _lastTurnEndActionsPlayerId = playerId;
                        _lastBattleEvent = BattleEventKind.TurnEndActions;
                        break;
                    case "TurnEnd":
                        _lastTurnEndPlayerId = playerId;
                        _lastBattleEvent = BattleEventKind.TurnEnd;
                        // 回合交接点：接下来应轮到对方出牌。记录交给看门狗盯梢。
                        _turnTransitionPlayerId = GetOpponentPlayerId(playerId);
                        _turnTransitionUtc = DateTime.UtcNow;
                        break;
                    case "TurnEndFinal":
                        _lastTurnEndFinalPlayerId = playerId;
                        _lastBattleEvent = BattleEventKind.TurnEndFinal;
                        break;
                    case "TurnStart":
                        // 两条**互斥**的记账动作，由「谁开了回合」决定：
                        //
                        // ① **对手开回合** ⇒ 本玩家名下的追加回合欠账作废。持有者的链里只会
                        //    出现持有者自己的 TurnStart/TurnEnd 交替，**对手的 TurnStart 是
                        //    「链已结束、回合权交回」的唯一可靠信号**（第五版结论；删掉它会
                        //    复现 731871 的 TurnstartLose）。
                        // ② **持有者自己开回合** ⇒ 一格追加回合真的开出来了 ⇒ 消费一格。
                        //    第八版：这是**唯一**的消费点（不是「回声」）。见 ExtraTurnLedger
                        //    注释里对两条并发分支时序的说明。
                        string turnStartOpponent = GetOpponentPlayerId(playerId);
                        if (!string.IsNullOrEmpty(turnStartOpponent) && _extraTurns.ContainsKey(turnStartOpponent))
                        {
                            _extraTurns.Remove(turnStartOpponent);
                            Plugin.Logger.LogInfo(
                                $"[ExtraTurn] {turnStartOpponent} 名下未消费的追加回合欠账已作废：" +
                                $"对手 {playerId} 已开出新回合 ⇒ 链结束、回合权交回。");
                        }
                        if (TryGetLedgerLocked(playerId, out ExtraTurnLedger turnStartLedger) &&
                            turnStartLedger.Owed > 0)
                        {
                            turnStartLedger.Owed--;
                            turnStartLedger.Utc = DateTime.UtcNow;
                            if (turnStartLedger.Owed <= 0)
                            {
                                _extraTurns.Remove(playerId);
                                Plugin.Logger.LogInfo(
                                    $"[ExtraTurn] {playerId} 的最后一格追加回合已开出（TurnStart 观测）" +
                                    "⇒ 欠账归零：此后他的 TurnEnd 不再回声，非持有者的 Judge 正常放行。");
                            }
                            else
                            {
                                Plugin.Logger.LogInfo(
                                    $"[ExtraTurn] {playerId} 的追加回合已开出一格（TurnStart 观测）：剩余欠账=" +
                                    $"{turnStartLedger.Owed}");
                            }
                        }
                        break;
                }

                JObject root = message as JObject;
                JArray orderList = root?["orderList"] as JArray;
                if (orderList == null)
                    return;

                // 本条报文的 pubSeq（原生可靠层重发时保持不变）+ 本条报文累计到的授予量。
                // 累加后**统一记账**，这样一次重发不会被记成两次（见 ExtraTurnLedger.LastCreditSeq）。
                int messageSeq = 0;
                BattleMessageSemantics.TryGetInt(root?["pubSeq"], out messageSeq);
                int grantedThisMessage = 0;

                for (int i = 0; i < orderList.Count; i++)
                {
                    JObject entry = orderList[i] as JObject;

                    // ⚠️ 键名必须与游戏 GetUriMsg() 逐字一致（orderList 条目键 =
                    // 寄存器 GetUriMsg()）。RegisterDeckOut 返回
                    // OrderListParameter.deckOut.ToString() = "deckOut"（**大写 O**），
                    // 而这里以前写成小写 "deckout" → JObject 大小写敏感 → 永远取不到，
                    // 牌堆耗尽的胜负判定从未触发（2026-10-10 源码审计发现）。
                    // 保留小写回退以防未来客户端变体。
                    JObject deckout = (entry?["deckOut"] ?? entry?["deckout"]) as JObject;
                    if (deckout != null)
                    {
                        int deckoutSelf;
                        if (!BattleMessageSemantics.TryGetInt(deckout["isSelf"], out deckoutSelf) || deckoutSelf != 0)
                            _lastDeckoutPlayerId = playerId;
                        else
                            _lastDeckoutPlayerId = GetOpponentPlayerId(playerId);
                    }

                    // 牌堆不足胜利（RegisterShortageDeckWin → "reverseDeckOut"）：
                    // isSelf 一方**获胜**。以前完全未处理 → 这类胜负只能靠兜底推断。
                    JObject reverseDeckOut = entry?["reverseDeckOut"] as JObject;
                    if (reverseDeckOut != null)
                    {
                        int shortageSelf;
                        _lastShortageWinPlayerId =
                            !BattleMessageSemantics.TryGetInt(reverseDeckOut["isSelf"], out shortageSelf) || shortageSelf != 0
                                ? playerId
                                : GetOpponentPlayerId(playerId);
                    }

                    JObject specialWin = entry?["specialWin"] as JObject;
                    if (specialWin != null)
                    {
                        int specialSelf;
                        _lastSpecialWinPlayerId =
                            !BattleMessageSemantics.TryGetInt(specialWin["isSelf"], out specialSelf) || specialSelf != 0
                                ? playerId
                                : GetOpponentPlayerId(playerId);
                    }

                    // 追加回合（RegisterExtraTurn → "exTurn"）：
                    //   isSelf=1 ⇒ 「本回合结束后追加 count 次**自己的**回合」归发送者本人
                    //     （次元超越一类）—— 唯一需要服务端记账/回声/挡 Judge 的一族；
                    //   isSelf=0 ⇒ 归对手（grant 类）。这一族**不需要服务端做任何事**：
                    //     接手方自己收到施法者的 TurnEnd 就会 SendJudge()（499277 的
                    //     `!_isPlayerSend` 分支）开出自己的回合，施法者那侧则由接手方的
                    //     TurnStart 驱动（`BattleEnemy.IsExtraTurn` 命中 155091 的额外回合分支）。
                    //     反过来给它回声/记欠账会让它在链尾再吃一条假 TurnEnd ⇒ 凭空多开一回合。
                    JObject exTurn = entry?["exTurn"] as JObject;
                    if (exTurn != null)
                    {
                        int exTurnSelf;
                        bool self = !BattleMessageSemantics.TryGetInt(
                            exTurn["isSelf"], out exTurnSelf) || exTurnSelf != 0;
                        int exTurnCount = -1;
                        BattleMessageSemantics.TryGetInt(exTurn["count"], out exTurnCount);

                        // 何时会看到 uri=Echo：接收端重放同一张卡时它自己的寄存器管理器
                        // 也会产生一条 `RegisterExtraTurn(GetAddTurn(), ownerCard.IsPlayer)`
                        // —— 那张卡在它那儿属于 `BattleEnemy`，所以 isSelf=0，落到下面的
                        // 「授予对手」分支被忽略（219851 局确认这条镜像存在）。
                        // 反过来，**isSelf=1 出现在 Echo 里也是真授予**：施法者自己那张卡
                        // 被触发时寄存器可能等到下一条出站报文（含 Echo）才外发；寄存器在
                        // 每次外发后被 `ClearRegisterCards()` 清空，所以同一件事不会重复出现。
                        bool mirrorRelay = string.Equals(uri, "Echo", StringComparison.OrdinalIgnoreCase);

                        string holderNote;
                        if (self)
                        {
                            // count 是「本次技能授予的增量」（161877/161883），叠加要相加。
                            int granted = exTurnCount >= 1 ? exTurnCount : 1;
                            grantedThisMessage += granted;
                            holderNote = mirrorRelay
                                ? $"（本机权威寄存器随 Echo 外发，计入欠账 +{granted}）"
                                : $"（计入欠账 +{granted}）";
                        }
                        else
                        {
                            holderNote = "（授予对手：不记账、不需要回声）";
                        }

                        string selfText = BattleMessageSemantics.TryGetInt(exTurn["isSelf"], out int selfRaw)
                            ? selfRaw.ToString()
                            : "缺失";
                        Plugin.Logger.LogInfo(
                            $"[ExtraTurn] 服务端观测 exTurn：uri={uri}, 发送方={playerId}, " +
                            $"isSelf={selfText}, count={exTurnCount}, " +
                            $"归属={(self ? playerId : GetOpponentPlayerId(playerId)) ?? "null"} " +
                            $"⇒ {holderNote}");
                    }
                }

                // ── 统一记账：只有「施法者本人的 isSelf=1」才累加，且同一 pubSeq 的重发不重复计 ──
                if (grantedThisMessage > 0 && !string.IsNullOrEmpty(playerId))
                {
                    if (!_extraTurns.TryGetValue(playerId, out ExtraTurnLedger ledger))
                    {
                        ledger = new ExtraTurnLedger { Utc = DateTime.UtcNow };
                        _extraTurns[playerId] = ledger;
                    }
                    else if ((DateTime.UtcNow - ledger.Utc).TotalSeconds >= ExtraTurnWindowSeconds ||
                             IsBattleEndingLocked())
                    {
                        // 过期记录 / 上一局残留（对战收尾后进「再战」时 BattleSession 可能复用。）
                        // 一律当作新链：连 pubSeq 水位一起重置，免得「再战」里第一条授予报文
                        // 因为 pubSeq 比上一局小而被判成重发、直接丢掉欠账（那会让持有者
                        // 那一侧永远开不出追加回合）。
                        ledger.Owed = 0;
                        ledger.LastCreditSeq = 0;
                    }

                    if (messageSeq > 0 && messageSeq <= ledger.LastCreditSeq)
                    {
                        Plugin.Logger.LogInfo(
                            $"[ExtraTurn] 忽略重发的授予报文（{playerId}, pubSeq={messageSeq} ≤ " +
                            $"已记账 {ledger.LastCreditSeq}）：不重复计账。");
                    }
                    else
                    {
                        int before = ledger.Owed;
                        ledger.Owed = Math.Min(ExtraTurnOwedCap, ledger.Owed + grantedThisMessage);
                        ledger.Utc = DateTime.UtcNow;
                        if (messageSeq > 0)
                            ledger.LastCreditSeq = messageSeq;
                        Plugin.Logger.LogInfo(
                            $"[ExtraTurn] 服务端记账：{playerId} 欠自己 {ledger.Owed} 次追加回合" +
                            $"（{before} + {grantedThisMessage}, pubSeq={messageSeq}）" +
                            "⇒ 他的 TurnEnd 将回声给他本人、链上非持有者的 Judge 将被丢弃。");
                    }
                }
            }
        }

        internal void ResolveLikelyOutcome(
            string judgePlayerId,
            out string winnerPlayerId,
            out int winnerResult,
            out int loserResult)
        {
            lock (_sync)
            {
                winnerPlayerId = ResolveLikelyWinner(judgePlayerId);
                if (!string.IsNullOrEmpty(_lastSpecialWinPlayerId))
                {
                    string specialWinner = _lastSpecialWinPlayerId;
                    if (!string.IsNullOrEmpty(specialWinner))
                    {
                        winnerPlayerId = specialWinner;
                        winnerResult = 107;
                        loserResult = 108;
                        return;
                    }
                }
                if (!string.IsNullOrEmpty(_lastDeckoutPlayerId))
                {
                    string deckoutWinner = GetOpponentPlayerId(_lastDeckoutPlayerId);
                    if (!string.IsNullOrEmpty(deckoutWinner))
                    {
                        winnerPlayerId = deckoutWinner;
                        winnerResult = 103;
                        loserResult = 104;
                        return;
                    }
                }
                // 牌堆不足胜利：isSelf 一方直接获胜（DeckoutWin/Lose 同族）。
                if (!string.IsNullOrEmpty(_lastShortageWinPlayerId))
                {
                    winnerPlayerId = _lastShortageWinPlayerId;
                    winnerResult = 103;
                    loserResult = 104;
                    return;
                }

                winnerResult = 101;
                loserResult = 102;
            }
        }

        internal string ResolveLikelyWinner(string judgePlayerId)
        {
            lock (_sync)
            {
                // A lethal action is finalized by the acting client with
                // TurnEndFinal. That client is the normal winner. A direct
                // PlayActions terminal event uses the same acting player.
                if (_lastBattleEvent == BattleEventKind.TurnEndFinal &&
                    !string.IsNullOrEmpty(_lastTurnEndFinalPlayerId))
                    return _lastTurnEndFinalPlayerId;
                if (_lastBattleEvent == BattleEventKind.PlayActions &&
                    !string.IsNullOrEmpty(_lastPlayPlayerId))
                    return _lastPlayPlayerId;

                // At the end of a turn, the active player's own death is
                // resolved by the opponent's Judge operation.
                if (_lastBattleEvent == BattleEventKind.TurnEnd &&
                    !string.IsNullOrEmpty(_lastTurnEndPlayerId))
                    return GetOpponentPlayerId(_lastTurnEndPlayerId);

                if (_lastBattleEvent == BattleEventKind.TurnEndActions &&
                    !string.IsNullOrEmpty(_lastTurnEndActionsPlayerId))
                    return _lastTurnEndActionsPlayerId;

                if (!string.IsNullOrEmpty(_lastPlayPlayerId))
                    return _lastPlayPlayerId;

                return GetOpponentPlayerId(judgePlayerId) ?? judgePlayerId;
            }
        }

        internal bool TryRecordOutcome(
            string winnerPlayerId,
            int winnerResult,
            int loserResult)
        {
            if (string.IsNullOrEmpty(winnerPlayerId))
                return false;

            lock (_sync)
            {
                if (_outcome != null)
                    return false;

                string loserPlayerId = GetOpponentPlayerId(winnerPlayerId);
                if (string.IsNullOrEmpty(loserPlayerId))
                    return false;

                _outcome = new BattleOutcome
                {
                    WinnerPlayerId = winnerPlayerId,
                    WinnerResult = winnerResult,
                    LoserPlayerId = loserPlayerId,
                    LoserResult = loserResult
                };
                return true;
            }
        }

        internal bool TryGetOutcome(
            out string winnerPlayerId,
            out int winnerResult,
            out string loserPlayerId,
            out int loserResult)
        {
            lock (_sync)
            {
                if (_outcome == null)
                {
                    winnerPlayerId = null;
                    winnerResult = 0;
                    loserPlayerId = null;
                    loserResult = 0;
                    return false;
                }

                winnerPlayerId = _outcome.WinnerPlayerId;
                winnerResult = _outcome.WinnerResult;
                loserPlayerId = _outcome.LoserPlayerId;
                loserResult = _outcome.LoserResult;
                return true;
            }
        }

        /// <summary>
        /// 取另一名玩家的 playerId。结算路径用它把「谁输了」翻译成「谁赢了」——
        /// Retire / 退出房间 / 停服这类调用点手里只有败者，胜者是它的对手。
        /// </summary>
        internal string GetOpponentPlayerId(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                return null;
            if (string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal))
                return _guestPlayerId;
            if (string.Equals(playerId, _guestPlayerId, StringComparison.Ordinal))
                return _hostPlayerId;
            return null;
        }

        public void SetCardMaster(CardMaster cardMaster)
        {
            _identities.SetCardMaster(cardMaster);
        }

        public bool RecordInitRoomBattle(
            string playerId,
            PlayerDeck deck,
            int deliverySequence)
        {
            if (string.IsNullOrEmpty(playerId) || deck == null)
                return false;

            lock (_sync)
            {
                if (_matchedSent && _initStates.ContainsKey(playerId))
                    return true;

                bool loaded = false;
                int loadedDeliverySequence = 0;
                if (_initStates.TryGetValue(playerId, out InitRoomBattleState previous))
                {
                    loaded = previous.Loaded;
                    loadedDeliverySequence = previous.LoadedDeliverySequence;
                }
                _initStates[playerId] = new InitRoomBattleState
                {
                    Deck = deck.Clone(),
                    DeliverySequence = deliverySequence,
                    Loaded = loaded,
                    LoadedDeliverySequence = loadedDeliverySequence
                };
                return true;
            }
        }

        /// <summary>
        /// 轻量查询：某玩家是否已提交 InitRoomBattle（不克隆卡组）。
        /// 开战终检与看门狗每次都要问两侧，用 TryGetInitRoomBattle 会白克隆两副牌。
        /// </summary>
        public bool HasInitRoomBattle(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                return false;
            lock (_sync)
            {
                return _initStates.ContainsKey(playerId);
            }
        }

        public bool TryGetInitRoomBattle(
            string playerId,
            out PlayerDeck deck,
            out int deliverySequence)
        {
            lock (_sync)
            {
                if (_initStates.TryGetValue(playerId, out InitRoomBattleState state))
                {
                    deck = state.Deck.Clone();
                    deliverySequence = state.DeliverySequence;
                    return true;
                }
            }

            deck = null;
            deliverySequence = 0;
            return false;
        }

        public bool TryBeginMatched(
            string hostPlayerId,
            string guestPlayerId,
            int firstTurnSelection = 1,
            CustomFormatDefinition format = null)
        {
            lock (_sync)
            {
                if (_matchedSent || _initStates.Count < 2)
                    return false;
                if (!_initStates.TryGetValue(hostPlayerId, out InitRoomBattleState host) ||
                    !_initStates.TryGetValue(guestPlayerId, out InitRoomBattleState guest))
                    return false;
                foreach (KeyValuePair<string, InitRoomBattleState> entry in _initStates)
                {
                    InitRoomBattleState state = entry.Value;
                    if (state.Deck == null || state.Deck.CardIds == null ||
                        state.Deck.CardIds.Length < 6)
                        return false;
                    // 开战前最后一道关：双方卡组都必须满足房主本地文件的赛制
                    //（进房时已核对双方文件指纹一致，这里防御异常客户端/改卡）。
                    if (format != null &&
                        !string.Equals(format.Id, CustomFormats.UnlimitedId, StringComparison.OrdinalIgnoreCase) &&
                        !CustomFormats.IsDeckCompliant(
                            state.Deck.CardIds,
                            format,
                            state.Deck.ClanId,
                            out string violation))
                    {
                        Plugin.Logger.LogWarning(
                            $"[BattleSession] 对战被阻止：{entry.Key} 的卡组违反 " +
                            $"赛制 {format.Id}：{violation}");
                        return false;
                    }
                }

                _hostPlayerId = hostPlayerId;
                _guestPlayerId = guestPlayerId;
                _battleSeed = ((RoomId.GetHashCode() * 397) ^
                    DateTime.UtcNow.Ticks.GetHashCode()) & int.MaxValue;
                if (_battleSeed == 0)
                    _battleSeed = 1;
                // 洗牌种子：从战斗种子派生，非 -1（-1 表示 XorShift 不激活）、非 0。
                // 发给某玩家时 self=他自己的、oppo=对手的。
                _hostIdxChangeSeed = new Random(_battleSeed ^ 0x1F2E3D4C).Next(1, int.MaxValue);
                _guestIdxChangeSeed = new Random(_battleSeed ^ 0x5A6B7C8D).Next(1, int.MaxValue);
                // 房主在准备界面选的先后攻（GameRoom.FirstTurnSelection，对齐客户端
                // RoomConnectController.FirstTurn：1=随机、2=房主先攻、3=房主后攻）。
                // 选了固定侧就不再掷随机；随机/未知值沿用战斗种子掷先攻。
                _hostFirst = firstTurnSelection == 2 ||
                    (firstTurnSelection != 3 && new Random(_battleSeed).Next(2) == 0);
                // The native normal battle path chooses one field in the
                // inclusive range 1..7. Generate it once per room battle so
                // both views receive exactly the same field.
                _battleFieldId = new Random(_battleSeed ^ 0x5EED1234).Next(1, 8);
                _hostCards = Shuffle(host.Deck.CardIds, new Random(_battleSeed ^ 0x13579BDF));
                _guestCards = Shuffle(guest.Deck.CardIds, new Random(_battleSeed ^ 0x2468ACE0));
                // The dealt order is the identity authority for both sides.
                // It matches the idx = position + 1 contract that
                // SocketIoServer.CreateDeckData sends to the owning client.
                _identities.Seed(true, _hostCards);
                _identities.Seed(false, _guestCards);
                // 新的一局：让「真实牌堆校正」的日志标记复位，每局都能核对一次。
                BattleDeckBindingSync.ResetReporting();
                // 费用申报的去重表同样按局复位（索引会被下一局复用）。
                // PrivateStateAutoSync.Reset 内部会同时复位 HiddenCostSync 与
                // HiddenPrivateCountSync 的记账，保持「精确通道 / 出站自检」同一份账。
                PrivateStateAutoSync.Reset();
                _arbiter.Reset();
                // 登记为「当前活跃对局的登记表」，供主机进程内的索引交换观测补丁回写。
                ActiveIdentities = _identities;
                _hiddenCardStates.Reset();
                // The whole reveal mechanism rests on this mapping being the
                // same one each client received. Record it once so a mismatch
                // can be diagnosed without patching the client.
                LogDealtDeck("host", _hostCards);
                LogDealtDeck("guest", _guestCards);

                // 2026-10-10 新增：卡组长度安全网。
                // `Seed(isHost, shuffledCards)` 用 `target[i + 1] = shuffledCards[i]`
                // 建「索引→身份」表 ⇒ **卡组长度 = 索引表长度**。标准卡组 40 张，
                // 若某一侧明显偏短（回放实测见过 17/40），索引 18..40 的身份就
                // 完全未知 → 该侧暗置卡揭示时 TryResolve 失败 → 效果静默失败。
                // 这里主动告警，避免它再被当成「同步玄学」。
                if (_hostCards.Length < 30 || _guestCards.Length < 30)
                {
                    // 同 OnlineRuntime 的处理：自定义格式允许少于 40 张，那种情况下
                    // 索引表 1..N 是完整的（N = 实际张数），不需要任何补齐。只有
                    // 「上报的长度 < 客户端实际拥有的牌」才是真截断（历史事故 17/40）。
                    Plugin.Logger.LogInfo(
                        $"[CardIdentity] 卡组张数非标准：host={_hostCards.Length} 张、" +
                        $"guest={_guestCards.Length} 张（标准 40，自定义格式可忽略）——" +
                        "索引表按实际上报长度建立，1..N 完整；若怀疑丢牌请核对「卡组来源」日志。");
                }
                _hostMulligan = CreateMulliganState(
                    _hostCards.Length,
                    new Random(_battleSeed ^ 0x31415926));
                _guestMulligan = CreateMulliganState(
                    _guestCards.Length,
                    new Random(_battleSeed ^ 0x27182818));
                if (_hostMulligan == null || _guestMulligan == null)
                    return false;
                _matchedSent = true;
                return true;
            }
        }

        public bool TryBeginMatched(
            string hostPlayerId,
            string guestPlayerId,
            CardMaster cardMaster,
            int firstTurnSelection = 1,
            CustomFormatDefinition format = null)
        {
            SetCardMaster(cardMaster);
            return TryBeginMatched(hostPlayerId, guestPlayerId, firstTurnSelection, format);
        }

        public bool TryGetBattleSetup(
            string playerId,
            out PlayerDeck selfDeck,
            out int[] selfCards,
            out int battleSeed,
            out bool selfGoesFirst,
            out int battleFieldId)
        {
            lock (_sync)
            {
                if (!_matchedSent || !_initStates.TryGetValue(playerId, out InitRoomBattleState state))
                {
                    selfDeck = null;
                    selfCards = null;
                    battleSeed = 0;
                    selfGoesFirst = false;
                    battleFieldId = 0;
                    return false;
                }

                bool isHost = string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal);
                selfDeck = state.Deck.Clone();
                selfCards = (int[])(isHost ? _hostCards : _guestCards).Clone();
                battleSeed = _battleSeed;
                selfGoesFirst = isHost == _hostFirst;
                battleFieldId = _battleFieldId;
                return true;
            }
        }

        public bool TryGetOpponentSetup(
            string playerId,
            out PlayerDeck opponentDeck,
            out int[] opponentCards)
        {
            lock (_sync)
            {
                string opponentId = string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal)
                    ? _guestPlayerId
                    : _hostPlayerId;
                if (!_matchedSent || !_initStates.TryGetValue(opponentId, out InitRoomBattleState state))
                {
                    opponentDeck = null;
                    opponentCards = null;
                    return false;
                }

                opponentDeck = state.Deck.Clone();
                opponentCards = (int[])(string.Equals(opponentId, _hostPlayerId, StringComparison.Ordinal)
                    ? _hostCards : _guestCards).Clone();
                return true;
            }
        }

        private static int[] Shuffle(int[] source, Random random)
        {
            int[] result = source == null ? new int[0] : (int[])source.Clone();
            for (int i = result.Length - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                int value = result[i];
                result[i] = result[j];
                result[j] = value;
            }
            return result;
        }

        private void LogDealtDeck(string role, int[] cards)
        {
            if (cards == null)
                return;

            var parts = new List<string>(cards.Length);
            for (int i = 0; i < cards.Length; i++)
                parts.Add((i + 1) + "=" + cards[i]);
            Plugin.Logger.LogInfo(
                $"[CardIdentity] {RoomId} 已发放 {role} 卡组：" +
                string.Join(" ", parts.ToArray()));
        }

        private static MulliganState CreateMulliganState(int deckSize, Random random)
        {
            // The native mulligan controller requires three opening cards and
            // up to three distinct replacements.
            if (deckSize < 6)
                return null;

            var available = new List<int>(deckSize);
            for (int i = 1; i <= deckSize; i++)
                available.Add(i);

            var selected = new int[6];
            for (int i = 0; i < selected.Length; i++)
            {
                int position = random.Next(available.Count);
                selected[i] = available[position];
                available.RemoveAt(position);
            }

            return new MulliganState
            {
                Initial = new[] { selected[0], selected[1], selected[2] },
                Replacements = new[] { selected[3], selected[4], selected[5] }
            };
        }

        public bool RecordLoaded(string playerId, int deliverySequence)
        {
            if (string.IsNullOrEmpty(playerId))
                return false;
            lock (_sync)
            {
                if (!_initStates.TryGetValue(playerId, out InitRoomBattleState state))
                    return false;
                state.Loaded = true;
                state.LoadedDeliverySequence = deliverySequence;
                return true;
            }
        }

        public bool TryGetLoadedSequence(string playerId, out int deliverySequence)
        {
            lock (_sync)
            {
                if (_initStates.TryGetValue(playerId, out InitRoomBattleState state) &&
                    state.LoadedDeliverySequence > 0)
                {
                    deliverySequence = state.LoadedDeliverySequence;
                    return true;
                }
            }
            deliverySequence = 0;
            return false;
        }

        public bool TryBeginBattleStart()
        {
            lock (_sync)
            {
                if (_battleStartSent || !_matchedSent || _initStates.Count < 2)
                    return false;
                foreach (InitRoomBattleState state in _initStates.Values)
                {
                    if (!state.Loaded)
                        return false;
                }
                _battleStartSent = true;
                return true;
            }
        }

        public bool TryRecordDeal(string playerId, out bool firstRequest)
        {
            firstRequest = false;
            if (string.IsNullOrEmpty(playerId))
                return false;

            lock (_sync)
            {
                MulliganState state = GetMulliganState(playerId);
                if (!_battleStartSent || state == null)
                    return false;
                firstRequest = !state.DealRequested;
                state.DealRequested = true;
                return true;
            }
        }

        public bool TryBeginDeal()
        {
            lock (_sync)
            {
                if (_dealSent || !_battleStartSent ||
                    _hostMulligan == null || _guestMulligan == null ||
                    !_hostMulligan.DealRequested || !_guestMulligan.DealRequested)
                    return false;
                _dealSent = true;
                return true;
            }
        }

        public bool TryGetDeal(
            string playerId,
            out int[] selfIndexes,
            out int[] opponentIndexes)
        {
            lock (_sync)
            {
                MulliganState self = GetMulliganState(playerId);
                MulliganState opponent = GetOpponentMulliganState(playerId);
                if (!_dealSent || self == null || opponent == null)
                {
                    selfIndexes = null;
                    opponentIndexes = null;
                    return false;
                }

                selfIndexes = (int[])self.Initial.Clone();
                opponentIndexes = (int[])opponent.Initial.Clone();
                return true;
            }
        }

        public bool TryRecordSwap(
            string playerId,
            IList<int> abandonedIndexes,
            out bool firstSubmission,
            out string error)
        {
            firstSubmission = false;
            error = null;
            if (string.IsNullOrEmpty(playerId) || abandonedIndexes == null)
            {
                error = "player or idxList is missing";
                return false;
            }

            lock (_sync)
            {
                MulliganState state = GetMulliganState(playerId);
                if (!_dealSent || state == null)
                {
                    error = "Deal has not completed";
                    return false;
                }
                if (state.SwapSubmitted)
                    return true;
                if (abandonedIndexes.Count > state.Initial.Length)
                {
                    error = "idxList contains too many cards";
                    return false;
                }

                var abandoned = new HashSet<int>();
                foreach (int index in abandonedIndexes)
                {
                    if (index <= 0 || Array.IndexOf(state.Initial, index) < 0)
                    {
                        error = $"idxList contains non-opening index {index}";
                        return false;
                    }
                    if (!abandoned.Add(index))
                    {
                        error = $"idxList contains duplicate index {index}";
                        return false;
                    }
                }

                int replacement = 0;
                state.Final = (int[])state.Initial.Clone();
                for (int i = 0; i < state.Final.Length; i++)
                {
                    if (abandoned.Contains(state.Initial[i]))
                        state.Final[i] = state.Replacements[replacement++];
                }
                state.SwapSubmitted = true;
                firstSubmission = true;
                return true;
            }
        }

        public bool TryGetSwapResult(string playerId, out int[] selfIndexes)
        {
            lock (_sync)
            {
                MulliganState state = GetMulliganState(playerId);
                if (state == null || !state.SwapSubmitted || state.Final == null)
                {
                    selfIndexes = null;
                    return false;
                }
                selfIndexes = (int[])state.Final.Clone();
                return true;
            }
        }

        public bool TryBeginReady()
        {
            lock (_sync)
            {
                if (_readySent || !_dealSent ||
                    _hostMulligan == null || _guestMulligan == null ||
                    !_hostMulligan.SwapSubmitted || !_guestMulligan.SwapSubmitted)
                    return false;
                _identities.SetInitialHand(true, _hostMulligan.Final);
                _identities.SetInitialHand(false, _guestMulligan.Final);
                _readySent = true;
                return true;
            }
        }

        public bool TryGetReady(
            string playerId,
            out int[] selfIndexes,
            out int[] opponentIndexes)
        {
            lock (_sync)
            {
                MulliganState self = GetMulliganState(playerId);
                MulliganState opponent = GetOpponentMulliganState(playerId);
                if (!_readySent || self?.Final == null || opponent?.Final == null)
                {
                    selfIndexes = null;
                    opponentIndexes = null;
                    return false;
                }
                selfIndexes = (int[])self.Final.Clone();
                opponentIndexes = (int[])opponent.Final.Clone();
                return true;
            }
        }

        private MulliganState GetMulliganState(string playerId)
        {
            if (string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal))
                return _hostMulligan;
            if (string.Equals(playerId, _guestPlayerId, StringComparison.Ordinal))
                return _guestMulligan;
            return null;
        }

        private MulliganState GetOpponentMulliganState(string playerId)
        {
            if (string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal))
                return _guestMulligan;
            if (string.Equals(playerId, _guestPlayerId, StringComparison.Ordinal))
                return _hostMulligan;
            return null;
        }

        /// <summary>
        /// 取某玩家的洗牌种子：selfSeed = 他自己的 idxChangeSeed，opponentSeed = 对手的。
        /// 随 Deal/Ready 下发给对应客户端，两端据此对同一副牌做一致的确定性洗牌。
        /// 未开战（种子为 0）或玩家不属于本房间时返回 false。
        /// </summary>
        public bool TryGetIdxChangeSeeds(string playerId, out int selfSeed, out int opponentSeed)
        {
            lock (_sync)
            {
                if (string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal))
                {
                    selfSeed = _hostIdxChangeSeed;
                    opponentSeed = _guestIdxChangeSeed;
                    return _hostIdxChangeSeed != 0;
                }
                if (string.Equals(playerId, _guestPlayerId, StringComparison.Ordinal))
                {
                    selfSeed = _guestIdxChangeSeed;
                    opponentSeed = _hostIdxChangeSeed;
                    return _guestIdxChangeSeed != 0;
                }
                selfSeed = 0;
                opponentSeed = 0;
                return false;
            }
        }

        public RoutedMessage Accept(
            string sourcePlayerId,
            string targetPlayerId,
            string eventName,
            JToken message,
            byte[] payload)
        {
            if (string.IsNullOrEmpty(sourcePlayerId))
                throw new ArgumentException("Source player id cannot be empty", nameof(sourcePlayerId));
            if (string.IsNullOrEmpty(targetPlayerId))
                throw new ArgumentException("Target player id cannot be empty", nameof(targetPlayerId));

            StreamKey key = new StreamKey(sourcePlayerId, targetPlayerId, eventName);
            lock (_sync)
            {
                if (!_bridges.TryGetValue(key, out SequenceBridge bridge))
                {
                    // A single `msg` bridge carries the whole battle stream,
                    // including the setup frames that arrive before the host
                    // and guest ids are recorded. Resolve the source role at
                    // rewrite time so later battle frames still use the
                    // correct perspective.
                    bridge = new SequenceBridge(
                        eventName,
                        (data, sequence) => RewriteForReceiver(
                            data,
                            eventName,
                            sequence,
                            IsHostPlayer(sourcePlayerId)));
                    _bridges.Add(key, bridge);
                }
                return bridge.Accept(message, payload);
            }
        }

        public RoutedMessage CreateServerMessage(
            string sourcePlayerId,
            string targetPlayerId,
            string eventName,
            JToken message,
            int? deliverySequence = null)
        {
            if (string.IsNullOrEmpty(sourcePlayerId) || string.IsNullOrEmpty(targetPlayerId))
                return null;

            StreamKey key = new StreamKey(sourcePlayerId, targetPlayerId, eventName);
            lock (_sync)
            {
                if (!_bridges.TryGetValue(key, out SequenceBridge bridge))
                {
                    bridge = new SequenceBridge(
                        eventName,
                        (data, sequence) => RewriteForReceiver(
                            data,
                            eventName,
                            sequence,
                            IsHostPlayer(sourcePlayerId)));
                    _bridges.Add(key, bridge);
                }
                return bridge.CreateServerMessage(message, deliverySequence);
            }
        }

        private bool IsHostPlayer(string playerId)
        {
            return !string.IsNullOrEmpty(playerId) &&
                !string.IsNullOrEmpty(_hostPlayerId) &&
                string.Equals(playerId, _hostPlayerId, StringComparison.Ordinal);
        }

        private JToken RewriteForReceiver(
            JToken message,
            string eventName,
            int deliverySequence,
            bool sourceIsHost)
        {
            // `hand` and matching/setup messages have their own native view
            // semantics. Only battle messages contain relative `isSelf`
            // fields and need the server-known card identities.
            if (!string.Equals(eventName, "msg", StringComparison.Ordinal) ||
                !(message is JObject data))
            {
                return message;
            }

            // 每次改写前先把双方的真实牌堆绑定拉进账本。
            //
            // 服务端 Seed 时用 `_battleSeed ^ 0x13579BDF` 自己洗了一遍，而客户端的
            // AddToDeck 在 `IsMulliganEnd=false` 时**根本不洗牌**（只做 DeckCardList.Add），
            // 换牌结束才由 AddToDeckCardIndexChange 做索引交换 —— 两端顺序从第一张起就不同。
            // 洗牌算法在客户端、服务端无从复刻，所以这里直接把「主机进程里双方牌堆的真实
            // Index→CardId」收进账本：主机进程同时在模拟两副牌，它是唯一掌握真相的位置。
            // 摆在揭示之前主动拉一次，就不依赖 AddToDeck 触发时 ActiveIdentities 是否就绪。
            BattleDeckBindingSync.SyncAll();

            JObject clone = (JObject)data.DeepClone();
            string uri = clone["uri"]?.Value<string>();

            // 双端状态交叉仲裁：在任何改写之前先看原样的 battleCode ——
            // 它是发送端对自己（含「我看到的对手」）的完整自述，只有服务器能
            // 同时拿到双方的，从而做「A 眼中的 B vs B 自己」的交叉比对。
            _arbiter.Observe(clone, sourceIsHost, RoomId, uri);

            if (string.Equals(uri, "ChatStamp", StringComparison.Ordinal))
            {
                // The sender uses the request field `stamp`; the native
                // opponent receiver consumes the official response field
                // `chatStamp` containing the nested stamp value.
                JToken stamp = clone["stamp"];
                if (stamp != null && clone["chatStamp"] == null)
                {
                    clone["chatStamp"] = new JObject
                    {
                        ["stamp"] = stamp.DeepClone()
                    };
                    clone.Remove("stamp");
                }
            }
            if (IsBattleViewMessage(uri))
            {
                // The client sends keyAction selections in a request-only
                // envelope. Flatten it to the official response shape before
                // the stock opponent receiver parses the action.
                KeyActionBridge.NormalizeForReceiver(clone);

                // Reveal before flipping: the injected entries are written in
                // the sender's perspective so the flip below turns them into
                // the receiver's opponent-card form.
                int revealed = HiddenCardRevealer.Inject(clone, uri, sourceIsHost, _identities);
                if (revealed > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri}：揭示 {revealed} 张隐藏卡 " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }

                // A hidden card's own when_play_other cost change is omitted
                // by NetworkSkill_cost_change.IsSend. Reconstruct that one
                // official server responsibility while the played card and
                // the resident cards are still in their pre-move hand state.
                if (string.Equals(uri, "PlayActions", StringComparison.Ordinal) &&
                    BattleMessageSemantics.TryGetInt(clone["playIdx"], out int playedIndex) && playedIndex > 0)
                {
                    int residentAlters = _identities.ApplyHandResidentCostRules(
                        sourceIsHost,
                        playedIndex,
                        _hiddenCardStates);
                    if (residentAlters > 0)
                    {
                        Plugin.Logger.LogInfo(
                            $"[BattleSession] {RoomId} {uri}：应用了 " +
                            $"{residentAlters} 个隐藏手牌驻留费用变更 " +
                            $"来自 {(sourceIsHost ? "host" : "guest")}");
                    }
                }

                // PlayActions is emitted after the local fusion/transform
                // sequence completes, but its playIdx still identifies the
                // original card that was played. Keep the reveal above on the
                // old identity, then advance the server registry for future
                // actions. Other battle messages do not use playIdx as a
                // first-use reveal, so applying the same update here is safe.
                int metamorphosed = HiddenCardRevealer.ApplyMetamorphoses(
                    clone,
                    sourceIsHost,
                    _identities);
                if (metamorphosed > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri}：更新了 " +
                        $"{metamorphosed} 个变身卡身份 " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }

                // 变身入表之后再救一次 playIdx：结晶/激奏打出的卡身份常由这条
                // 消息自己的 metamorphose 首次确立，早前的注入只能给暗置占位符。
                int upgraded = HiddenCardRevealer.UpgradeResolvedPlay(
                    clone,
                    sourceIsHost,
                    _identities);
                if (upgraded > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri}：打出卡占位符已升级为明牌 " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }

                int bridgedConditions = HiddenConditionBridge.Inject(clone);
                if (bridgedConditions > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri}：桥接了 " +
                        $"{bridgedConditions} 个隐藏条件结果 " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }

                int bridgedAlters = HiddenAlterBridge.Inject(
                    clone,
                    uri,
                    sourceIsHost,
                    _identities,
                    _hiddenCardStates);
                if (bridgedAlters > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri}：桥接了 " +
                        $"{bridgedAlters} 个隐藏状态变更 " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }

                // Both uList and orderList.move describe authoritative zone
                // transitions. Apply them only after the resident trigger has
                // observed the hand state at the instant the card was played.
                _identities.ApplyMessageZones(clone, sourceIsHost);

                // 剔除过期的暗置区域声明：cardId<=0 且没有 to、而 from 又与权威区域
                // 账本不符的条目，本质是「这张牌曾经在那个区」的旧快照。接收端照做会
                // 把同一张牌再放进一个区，而本地同索引的旧卡没被清走 ⇒ GetCardPlaceState
                // (:150090) 的 SingleOrDefault 抛「同索引多份」⇒ 整条 OperateMgr.PlayCard
                // 中断、这一手被整条跳过。详见 DropStaleHiddenZoneClaims 注释。
                // 卡宇宙一致性：这一手要打出的卡，若对端从未被告知过它存在，
                // 先补一条诞生声明（详见 DeclareMissingPlayCard 注释）。必须排在
                // 区域剔除之后、其他重写之前——它改的是 uList，而后续步骤会读它。
                int births = HiddenCardRevealer.DeclareMissingPlayCard(
                    clone, uri, sourceIsHost, _identities);
                births += HiddenCardRevealer.DeclareMissingTargetCards(
                    clone, uri, sourceIsHost, _identities);
                births += HiddenCardRevealer.DeclareTransformProduct(
                    clone, uri, sourceIsHost, _identities);
                if (births > 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[BattleSession] {RoomId} {uri}：补了 {births} 条卡诞生声明" +
                        $"（打出卡 + 目标）来自 {(sourceIsHost ? "host" : "guest")}");
                }

                int staleZones = HiddenCardRevealer.DropStaleHiddenZoneClaims(
                    clone, sourceIsHost, _identities);
                if (staleZones > 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[BattleSession] {RoomId} {uri}：剔除了 {staleZones} 条过期的暗置区域声明" +
                        $" 来自 {(sourceIsHost ? "host" : "guest")}");
                }

                // 身份占位符只诊断、不删除（详见 EnforceResolvedIdentities 注释）：
                // 接收端是按索引本地解析目标卡的，删条目反而可能把整条动作丢掉。
                int enforced = HiddenCardRevealer.EnforceResolvedIdentities(
                    clone, uri, sourceIsHost);
                if (enforced > 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[BattleSession] {RoomId} {uri}：{enforced} 个公开占位符身份未解析" +
                        $"（条目已保留，接收端按索引本地解析）来自 {(sourceIsHost ? "host" : "guest")}");
                }

                // The active client encodes targets from its own view. The
                // stock opponent receiver consumes this result as
                // `oppoTargetList`; preserve the native target entries but
                // move the envelope to the response-side name.
                if (clone["targetList"] != null && clone["oppoTargetList"] == null)
                {
                    clone["oppoTargetList"] = clone["targetList"];
                    clone.Remove("targetList");
                }

                // 官方服务端专有字段：knownList 必须排在 uList 之前。
                // 接收端 ConvertReciveDataToMakeData 按「字典顺序」逐个 case 解析；
                // 而 MakeReceiveCardDataList 里有一段全局一次性的激奏/结晶契约：
                //   if (!_isSettingMutationAfterCardId && IsAcceleratedOrCrystallize) {
                //       _isSettingMutationAfterCardId = true;
                //       mutationAfterCardId = list[0].CardId;
                //       list[0].CardId = transformBeforeCardId;
                //   }
                // 非空 uList 同样会调用 MakeReceiveCardDataList，因此它会「抢走」这把
                // 一次性锁，把 mutationAfterCardId 覆写成 uList 首条的 CardId；随后
                // knownList 再解析时锁已被吃掉，激奏契约失效 → 接收端
                // OperateReceiveChecker 判 Mutation MistakeID → 整条激奏被打出拒绝。
                // 原版客户端从不写 knownList（由官方服务端补），我们的 Inject 是新建
                // 键，JObject 会把它追加到末尾（uList 之后），必须在这里挪回来。
                EnsureKnownListBeforeUList(clone, uri, sourceIsHost);

                // 出站 = 对端一定会看到：把这些索引登记为「已声明过」，下次就不要
                // 再为它们补诞生声明（重复建卡会让原生 SingleOrDefault 抛异常）。
                HiddenCardRevealer.MarkDeclaredIndexes(clone, sourceIsHost, _identities);

                // 可接收性预检：在发出去之前，用权威账本复算接收端会走的闸门，
                // 缺什么就说什么（纯诊断，不改报文）。把「接收端静默丢弃」提前成
                // 「服务器发送前已知」。见 ReceivabilityAudit 注释。
                ReceivabilityAudit.Audit(clone, uri, sourceIsHost, _identities, RoomId);

                // 管线末尾 dump 最终 knownList（含所有桥接写入的字段）。
                // 复测时对照接收端 [HiddenDiag] 行即可判断「发送端写了什么、接收端怎么用」。
                string knownDump = HiddenCardRevealer.DescribeKnownList(clone);
                if (knownDump != null)
                {
                    Plugin.Logger.LogInfo(
                        $"[BattleSession] {RoomId} {uri} 出站 knownList {knownDump}" +
                        $" 来自 {(sourceIsHost ? "host" : "guest")}");
                }

                FlipBattlePerspective(clone);

                // 阶段不变量校验（纯诊断）：管线跑完后逐条断言若干隐性契约
                // （knownList 顺序、条目索引、isSelf 合法性、占位符泄漏）。
                // 破坏即打 [Invariant] 告警——把「接收端静默错效果」变成可观测。
                BattlePipelineInvariants.Verify(clone, uri, sourceIsHost);
            }

            // The source pubSeq is used for ACK/retry. The receiving stock
            // agent consumes its own contiguous playSeq stream.
            clone["playSeq"] = deliverySequence;
            return clone;
        }

        /// <summary>
        /// 把 knownList 的 JProperty 挪到 uList 之前（若两者同时存在）。
        /// 见 RewriteForReceiver 里的调用点注释：接收端按字典顺序解析，
        /// 且 MakeReceiveCardDataList 的激奏/结晶契约是一把全局一次性锁，
        /// 非空 uList 会抢走它。返回是否真的调整过顺序，供诊断使用。
        /// </summary>
        private static bool EnsureKnownListBeforeUList(
            JObject clone,
            string uri,
            bool sourceIsHost)
        {
            JProperty knownProp = clone.Property("knownList");
            JProperty uListProp = clone.Property("uList");
            if (knownProp == null || uListProp == null)
                return false;

            // 一次遍历同时拿到两者的位置，避免 JProperty 引用比较的歧义。
            int knownIndex = -1;
            int uListIndex = -1;
            int cursor = 0;
            foreach (JProperty candidate in clone.Properties())
            {
                if (ReferenceEquals(candidate, knownProp))
                    knownIndex = cursor;
                else if (ReferenceEquals(candidate, uListProp))
                    uListIndex = cursor;
                cursor++;
            }
            if (knownIndex < 0 || uListIndex < 0 || uListIndex > knownIndex)
                return false;

            // 注意：直接 uListProp.AddBeforeSelf(knownProp) 会让 Json.NET 把
            // 「仍有父节点」的 knownProp 克隆一份插入，结果 knownList 键重复。
            // 必须先把 knownList 从对象里摘下来，再插入。
            knownProp.Remove();
            uListProp.AddBeforeSelf(knownProp);

            Plugin.Logger.LogInfo(
                $"[BattleSession] {uri}：已把 knownList 调整到 uList 之前 " +
                $"来自 {(sourceIsHost ? "host" : "guest")}");
            return true;
        }

        private static bool IsBattleViewMessage(string uri)
        {
            // 注意：JudgeResult 有意不在白名单——它由 HandleJudgeResult 在服务端
            // 消费，胜负经服务端生成的 BattleFinish 下发。若把它加进来直通转发，
            // 会跳过对手视角翻转。RecoveryEnd 载荷为 null，直通无副作用。
            if (string.IsNullOrEmpty(uri))
                return false;

            switch (uri)
            {
                case "TurnStart":
                case "PlayActions":
                case "TurnEndActions":
                case "TurnEnd":
                case "TurnEndFinal":
                case "Judge":
                // Echo 留在名单里只作防御：它是「客户端 ↔ 服务器」的纯回执，
                // 已在转发入口被 SocketIoServer.NonRelayedClientUris 拦截，
                // 正常情况下根本走不到这里（见该集合的注释）。
                case "Echo":
                case "BattleFinish":
                case "Retire":
                    return true;
                default:
                    return false;
            }
        }

        private static void FlipBattlePerspective(JToken value)
        {
            JObject objectValue = value as JObject;
            if (objectValue != null)
            {
                foreach (JProperty property in objectValue.Properties())
                {
                    // targetList/oppoTargetList entries keep the acting
                    // player's target-relative `isSelf` flag.
                    if (string.Equals(property.Name, "targetList", StringComparison.Ordinal) ||
                        string.Equals(property.Name, "oppoTargetList", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (string.Equals(property.Name, "isSelf", StringComparison.Ordinal))
                    {
                        if (BattleMessageSemantics.TryGetInt(property.Value, out int side) && (side == 0 || side == 1))
                            property.Value = side == 0 ? 1 : 0;
                        continue;
                    }
                    FlipBattlePerspective(property.Value);
                }
                return;
            }

            JArray arrayValue = value as JArray;
            if (arrayValue == null)
                return;
            for (int i = 0; i < arrayValue.Count; i++)
                FlipBattlePerspective(arrayValue[i]);
        }

        public void MarkDelivered(RoutedMessage message)
        {
            if (message == null)
                return;
            lock (_sync)
            {
                foreach (SequenceBridge bridge in _bridges.Values)
                    if (bridge.MarkDelivered(message))
                        return;
            }
        }

        public IList<RoutedMessage> TakePendingForTarget(string targetPlayerId)
        {
            var result = new List<RoutedMessage>();
            if (string.IsNullOrEmpty(targetPlayerId))
                return result;

            lock (_sync)
            {
                foreach (KeyValuePair<StreamKey, SequenceBridge> pair in _bridges)
                {
                    if (pair.Key.TargetPlayerId == targetPlayerId)
                        result.AddRange(pair.Value.TakePending());
                }
            }

            result.Sort((left, right) => left.Order.CompareTo(right.Order));
            return result;
        }

        public void MarkDelivered(
            string sourcePlayerId,
            string targetPlayerId,
            string eventName,
            int sourceSequence)
        {
            if (sourceSequence <= 0)
                return;

            StreamKey key = new StreamKey(sourcePlayerId, targetPlayerId, eventName);
            lock (_sync)
            {
                if (_bridges.TryGetValue(key, out SequenceBridge bridge))
                    bridge.MarkDelivered(sourceSequence);
            }
        }



        private readonly struct StreamKey : IEquatable<StreamKey>
        {
            public StreamKey(string sourcePlayerId, string targetPlayerId, string eventName)
            {
                SourcePlayerId = sourcePlayerId ?? string.Empty;
                TargetPlayerId = targetPlayerId ?? string.Empty;
                EventName = eventName ?? string.Empty;
            }

            public readonly string SourcePlayerId;
            public readonly string TargetPlayerId;
            public readonly string EventName;

            public bool Equals(StreamKey other)
            {
                return string.Equals(SourcePlayerId, other.SourcePlayerId, StringComparison.Ordinal) &&
                       string.Equals(TargetPlayerId, other.TargetPlayerId, StringComparison.Ordinal) &&
                       string.Equals(EventName, other.EventName, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is StreamKey && Equals((StreamKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = SourcePlayerId.GetHashCode();
                    hash = (hash * 397) ^ TargetPlayerId.GetHashCode();
                    return (hash * 397) ^ EventName.GetHashCode();
                }
            }
        }

        private sealed class InitRoomBattleState
        {
            public PlayerDeck Deck;
            public int DeliverySequence;
            public bool Loaded;
            public int LoadedDeliverySequence;
        }

        private sealed class BattleOutcome
        {
            public string WinnerPlayerId;
            public int WinnerResult;
            public string LoserPlayerId;
            public int LoserResult;
        }

        private enum BattleEventKind
        {
            None,
            PlayActions,
            TurnEndActions,
            TurnEnd,
            TurnEndFinal
        }

        private sealed class MulliganState
        {
            public int[] Initial;
            public int[] Replacements;
            public int[] Final;
            public bool DealRequested;
            public bool SwapSubmitted;
        }
    }

    public sealed class RoutedMessage
    {
        internal RoutedMessage(
            string eventName,
            JToken message,
            byte[] payload,
            int sourceSequence,
            int deliverySequence,
            bool hasSequence,
            bool duplicate,
            long order)
        {
            EventName = eventName;
            Message = message;
            Payload = payload;
            SourceSequence = sourceSequence;
            DeliverySequence = deliverySequence;
            HasSequence = hasSequence;
            IsDuplicate = duplicate;
            Order = order;
        }

        public string EventName { get; }
        public JToken Message { get; }
        public byte[] Payload { get; }
        public int SourceSequence { get; }
        public int DeliverySequence { get; }
        public bool HasSequence { get; }
        public bool IsDuplicate { get; }
        internal long Order { get; }
    }

    internal sealed class SequenceBridge
    {
        private const int MaxHistory = 256;

        private readonly string _eventName;
        private readonly Func<JToken, int, JToken> _rewrite;
        private readonly Dictionary<int, RoutedMessage> _history =
            new Dictionary<int, RoutedMessage>();
        private readonly Queue<RoutedMessage> _pending =
            new Queue<RoutedMessage>();
        // 待发队列按字节设上限：对手 socket 已死时可靠帧会一直留在队列等重连，
        // 没有上限的话，房内一条 16MB 大帧 × 无限灌入 = 宿主进程内存耗尽。
        private const long MaxPendingBytes = 64L * 1024L * 1024L;
        private long _pendingBytes;
        private int _lastSourceSequence;
        private int _nextDeliverySequence = 1;
        private long _order;

        public SequenceBridge(
            string eventName,
            Func<JToken, int, JToken> rewrite = null)
        {
            _eventName = eventName ?? string.Empty;
            _rewrite = rewrite;
        }

        public RoutedMessage Accept(JToken message, byte[] payload)
        {
            int sourceSequence = ExtractSourceSequence(message, _eventName);
            bool hasSequence = sourceSequence > 0;
            if (!hasSequence)
            {
                // Some native battle messages, including ChatStamp, are
                // intentionally unreliable and carry no pubSeq. They still
                // need the same receiver-view rewrite as sequenced messages.
                JToken unsequencedMessage = _rewrite == null
                    ? RewriteForReceiver(message, _eventName, 0)
                    : _rewrite(message, 0);
                byte[] unsequencedPayload = unsequencedMessage == message
                    ? payload
                    : SocketIoPayloadCodec.Encode(unsequencedMessage);
                return new RoutedMessage(
                    _eventName,
                    unsequencedMessage,
                    unsequencedPayload,
                    0,
                    0,
                    false,
                    false,
                    ++_order);
            }

            if (_history.TryGetValue(sourceSequence, out RoutedMessage previous))
            {
                return new RoutedMessage(
                    previous.EventName,
                    previous.Message,
                    previous.Payload,
                    previous.SourceSequence,
                    previous.DeliverySequence,
                    true,
                    true,
                    previous.Order);
            }

            // TCP preserves order, but retries can arrive after a reconnect.
            // Keep accepting a forward gap and make it visible in logs; the
            // destination still receives a contiguous server-owned sequence.
            int deliverySequence = _nextDeliverySequence++;
            JToken routedMessage = _rewrite == null
                ? RewriteForReceiver(message, _eventName, deliverySequence)
                : _rewrite(message, deliverySequence);
            byte[] routedPayload = routedMessage == message
                ? payload
                : SocketIoPayloadCodec.Encode(routedMessage);
            var routed = new RoutedMessage(
                _eventName,
                routedMessage,
                routedPayload,
                sourceSequence,
                deliverySequence,
                true,
                false,
                ++_order);

            _history[sourceSequence] = routed;
            TrackPending(routed);
            _lastSourceSequence = Math.Max(_lastSourceSequence, sourceSequence);
            TrimHistory();
            return routed;
        }

        public RoutedMessage CreateServerMessage(JToken message, int? forcedDeliverySequence)
        {
            int deliverySequence;
            if (forcedDeliverySequence.HasValue && forcedDeliverySequence.Value > 0)
            {
                deliverySequence = forcedDeliverySequence.Value;
                _nextDeliverySequence = Math.Max(_nextDeliverySequence, deliverySequence + 1);
            }
            else
            {
                deliverySequence = _nextDeliverySequence++;
            }

            JToken routedMessage = _rewrite == null
                ? RewriteForReceiver(message, _eventName, deliverySequence)
                : _rewrite(message, deliverySequence);
            byte[] routedPayload = SocketIoPayloadCodec.Encode(routedMessage);
            var routed = new RoutedMessage(
                _eventName,
                routedMessage,
                routedPayload,
                0,
                deliverySequence,
                true,
                false,
                ++_order);
            TrackPending(routed);
            return routed;
        }

        /// <summary>
        /// 待发队列按字节设上限（64MB）：对手 socket 已死时可靠帧会一直留在队列
        /// 等重连，房内恶意大帧无限灌入本可撑爆宿主进程内存。超限时丢最旧帧并
        /// 告警——丢弃会产生序列号空洞（对端恢复后会停等该帧），但能走到这一步
        /// 的只有"对端长期收不动+持续灌帧"的病态场景，保进程优先。
        /// </summary>
        private void TrackPending(RoutedMessage routed)
        {
            _pending.Enqueue(routed);
            if (_pending.Count == 0)
                return;
            long totalBytes = 0;
            foreach (RoutedMessage message in _pending)
                totalBytes += message.Payload?.LongLength ?? 0;
            while (totalBytes > MaxPendingBytes && _pending.Count > 0)
            {
                RoutedMessage dropped = _pending.Dequeue();
                totalBytes -= dropped.Payload?.LongLength ?? 0;
                Plugin.Logger.LogWarning(
                    $"[BattleSession] 桥 {_eventName} 待发队列超过 {MaxPendingBytes / (1024L * 1024L)}MB，" +
                    $"丢弃最旧帧 deliverySeq={dropped.DeliverySequence}");
            }
        }

        public IList<RoutedMessage> TakePending()
        {
            // Return a snapshot. The caller removes a frame only after the
            // transport accepted it, so a failed send remains available for
            // the next reconnect.
            return new List<RoutedMessage>(_pending);
        }

        public void MarkDelivered(int sourceSequence)
        {
            if (sourceSequence <= 0 || _pending.Count == 0)
                return;

            int count = _pending.Count;
            for (int i = 0; i < count; i++)
            {
                RoutedMessage message = _pending.Dequeue();
                if (message.SourceSequence != sourceSequence)
                    _pending.Enqueue(message);
            }
        }

        public bool MarkDelivered(RoutedMessage target)
        {
            if (target == null || _pending.Count == 0)
                return false;

            bool removed = false;
            int count = _pending.Count;
            for (int i = 0; i < count; i++)
            {
                RoutedMessage message = _pending.Dequeue();
                if (object.ReferenceEquals(message, target))
                    removed = true;
                else
                    _pending.Enqueue(message);
            }
            return removed;
        }

        private void TrimHistory()
        {
            if (_history.Count <= MaxHistory)
                return;

            int oldest = int.MaxValue;
            foreach (int sequence in _history.Keys)
                oldest = Math.Min(oldest, sequence);
            _history.Remove(oldest);
        }

        private static int ExtractSourceSequence(JToken message, string eventName)
        {
            if (message == null)
                return 0;

            JObject wrapper = message as JObject;
            JToken value = wrapper == null ? null : wrapper["pubSeq"];
            int sequence;
            if (value != null && int.TryParse(value.ToString(), out sequence) && sequence > 0)
                return sequence;

            // Depending on the decoder path, hand data may be wrapped in the
            // StockHandData property instead of arriving as the root array.
            // Reliable hand URI types 2 and 5 carry pubSeq at index 3;
            // ordinary hand types use that position as an input parameter.
            if (string.Equals(eventName, "hand", StringComparison.Ordinal) &&
                SocketIoPayloadCodec.TryExtractReliableHandSequence(message, out sequence))
            {
                return sequence;
            }

            return 0;
        }

        private static JToken RewriteForReceiver(JToken message, string eventName, int deliverySequence)
        {
            // hand's sequence is an entry in the positional list and is not
            // consumed by the stock OnHandReceived path. Keep it untouched;
            // its stream is still bridged and deduplicated independently.
            if (!string.Equals(eventName, "msg", StringComparison.Ordinal) ||
                !(message is JObject data))
            {
                return message;
            }

            JObject clone = (JObject)data.DeepClone();
            if (deliverySequence > 0)
                clone["playSeq"] = deliverySequence;
            return clone;
        }
    }
}
