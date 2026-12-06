using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cute;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shadowbus.Server.Core;
using Shadowbus.Server.Network;
using Shadowbus.Server.Room;
using Wizard;

namespace Shadowbus.Server.SocketIO
{
    /// <summary>
    /// Socket.IO endpoint used by the room host. The HTTP upgrade and
    /// RFC6455 framing are implemented directly over TcpListener so this
    /// works on Unity's Mono runtime.
    /// </summary>
    public sealed class SocketIoServer : IDisposable
    {
        private const string WebSocketMagic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int ResultLifeWin = 101;
        private const int ResultLifeLose = 102;
        private const int ResultDeckoutWin = 103;
        private const int ResultDeckoutLose = 104;
        private const int ResultRetireWin = 105;
        private const int ResultRetireLose = 106;
        private const int ResultSpecialWin = 107;
        private const int ResultSpecialLose = 108;
        private const int ResultDisconnectWin = 201;
        private const int ResultDisconnectLose = 202;
        private const int ResultFirstcardWin = 203;
        private const int ResultFirstcardLose = 204;
        private const int ResultTurnendWin = 205;
        private const int ResultTurnendLose = 206;
        private const int ResultTurnstartWin = 207;
        private const int ResultTurnstartLose = 208;
        private const int ResultNoContest = 1;

        private readonly ServerConfig _config;
        private readonly RoomManager _rooms;

        /// <summary>本房入网凭证（战斗网名+每房随机密钥），供 /sbjoin 端点下发。</summary>
        private sealed class RoomAccess
        {
            public string NetworkName;
            public string NetworkSecret;
        }

        private readonly Dictionary<string, RoomAccess> _roomAccess =
            new Dictionary<string, RoomAccess>(StringComparer.Ordinal);

        /// <summary>/sbjoin 端点的按 IP 限速：每小时至多 30 次、每分钟至多 5 次。</summary>
        /// <summary>已告警过的回合交接点（房间+应行动方），防重复告警。</summary>
        private readonly HashSet<string> _stuckTurnWarned =
            new HashSet<string>(StringComparer.Ordinal);

        private readonly Dictionary<string, List<DateTime>> _joinQueryTimes =
            new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
        private readonly Dictionary<string, SocketIoConnection> _connections =
            new Dictionary<string, SocketIoConnection>();
        /// <summary>已收到 RoomReady 的「房号/玩家」——按玩家记录：socket 是易碎的，
        /// 广播那一刻落在死 socket 上消息就丢了，玩家重连后要按这份记录补发。</summary>
        private readonly HashSet<string> _roomReadySentTo =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _pendingRoomReentries =
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly RealtimeMessageRouter _messageRouter =
            new RealtimeMessageRouter();
        private readonly object _connectionLock = new object();

        // ------------------------------------------------------------ 存活/停滞监控
        //
        // 现场教训（两份玩家反馈的"联机卡死"）：TCP 是"对端悄悄消失不会告诉你"的。
        // 玩家拔网线/掉 VPN/直接杀进程时，socket 会长时间停在 Established，
        // 服务器于是把那个槽位一直当成"有人在"，重连的玩家反而被顶到另一个槽位
        // 或者被判 room_full（玩家日志里那一百多行重连风暴就是这么来的）。
        // 所以这里自己维护"最后收到数据的时间"，用它来判断谁真的死了。
        private const double StaleConnectionSeconds = 30.0;
        private const double DeadConnectionSeconds = 45.0;
        private const double DuplicateConnectionSeconds = 8.0;
        private const double PeerTimeoutReportSeconds = 20.0;

        /// <summary>
        /// 对局中断线后的重连宽限期（秒）：传输层关闭不再立刻判负，等这么久看玩家
        /// 会不会换条连接回来（客户端重连前会自己关旧 socket，紧跟着就开新的）。
        /// 到期仍无活跃连接才按 disconnect 结算。
        /// </summary>
        private const double DisconnectGraceSeconds = 10.0;

        /// <summary>
        /// 换牌阶段「对手未换牌」指控（结果码 600）被挂起后，服务端自行兜底的时长（秒）。
        ///
        /// 客户端上报 600 用的是 `NotMulliganEndToJudgeChecker` + 自方存活计时，而那个
        /// 计时只由主线程刷新，慢主机（虚拟机）一次战斗场景加载就能把它拖成"游戏内超时"
        /// —— 于是对手明明交了换牌、只是数据还没到，也会被上报成"没换牌"。
        /// 服务端先不采信、改用自己的时钟：这段时间内对手交牌就继续对局，始终不交才判负。
        /// 30 秒足够覆盖对手一次场景加载 + 换牌操作，又不会让上报方干等太久。
        /// </summary>
        private const double MulliganClaimGraceSeconds = 30.0;

        /// <summary>战斗中已断开、正在宽限期内等重连的槽位（roomId/playerId → 断开时刻）。</summary>
        private readonly Dictionary<string, DateTime> _disconnectGrace =
            new Dictionary<string, DateTime>();

        /// <summary>
        /// 每个槽位最近一次「（重）绑定」的时刻（roomId/playerId → 时刻）。
        ///
        /// 用途：客户端掉线重连后，**对端客户端的掉线判定是过期的**——它可能比
        /// 重连慢半拍才上报。只靠 `_disconnectGrace` 判不出来，因为重连成功时那条
        /// 登记已经被清掉了（见 OnSocketConnected）。这里留一份时间戳，
        /// 让刚重连回来的槽位在宽限期内免受「掉线判负」的影响。
        /// </summary>
        private readonly Dictionary<string, DateTime> _lastRebind =
            new Dictionary<string, DateTime>();

        /// <summary>
        /// 换牌阶段被挂起的「对手未换牌」指控（roomId → 指控）。
        ///
        /// 只在 <see cref="ArmMulliganClaim"/> 里写入，由 <see cref="SweepMulliganClaims"/>
        /// 在**服务端时钟**上收尾。房间结束 / 对手交牌 / 对手掉线都会立刻撤销。
        /// </summary>
        private readonly Dictionary<string, MulliganClaim> _mulliganClaims =
            new Dictionary<string, MulliganClaim>(StringComparer.Ordinal);

        private sealed class MulliganClaim
        {
            public string ReporterPlayerId;
            public string AccusedPlayerId;
            public DateTime Utc;
        }

        /// <summary>绑定序列的互斥锁（见 OnSocketConnected 内的说明）。</summary>
        private readonly object _bindLock = new object();
        private const double BattleStallWarnSeconds = 150.0;
        private const double BattleStallRepeatSeconds = 90.0;

        // 大厅/再战等待阶段：一方已 SetupComplete 而另一方迟迟不就绪时的
        // 自愈与诊断（2026-10-01 联机日志：再战后 guest 就绪、host 的
        // SetupComplete 始终未到，双方在 Waiting 状态干等到放弃，而旧看门狗
        // 只覆盖 InGame，对这种大厅卡住一言不发）。
        private const double LobbyReadyNudgeSeconds = 10.0;
        private const int LobbyReadyNudgeMax = 3;
        private const double LobbyReadyWarnSeconds = 20.0;
        private const double LobbyReadyWarnRepeatSeconds = 60.0;

        /// <summary>每个房间最后一次收到战斗帧的时间与描述（只用于诊断与看门狗）。</summary>
        private readonly Dictionary<string, BattleFrameStamp> _lastBattleFrame =
            new Dictionary<string, BattleFrameStamp>(StringComparer.Ordinal);

        private readonly Dictionary<string, DateTime> _lastStallWarning =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);

        /// <summary>
        /// 开战闸门（mod 卡指纹终检）的告警节流表。
        ///
        /// 2026-10-09 卡死事故：房间走到开战前最后一关，因客机的指纹表始终没到，
        /// 闸门静默 `return`——服务端从此再也不发 Socket `Matched`，主机客户端无限等，
        /// 界面没有任何提示地永久停住，而看门狗一言不发。现在：闸门不再静默（本表
        /// 节流后打告警），且客机指纹表迟到时会自动重跑终检（见 TryStartRoomBattle）。
        /// </summary>
        private readonly Dictionary<string, DateTime> _prepGateWarned =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);

        /// <summary>
        /// 房间「第一次被观察到闸门未通过」的时刻。用于宽限期：两端报文天然有先后，
        /// 客机先到、房主晚几百毫秒是**常态**，不该刷 Warning。
        /// </summary>
        private readonly Dictionary<string, DateTime> _prepGateFirstSeen =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);

        /// <summary>开战闸门重复告警的最小间隔（秒）。</summary>
        private const double PrepGateWarnRepeatSeconds = 15.0;

        /// <summary>
        /// 闸门宽限期（秒）：第一次观察到未通过时不告警，持续超过这个时长才报。
        /// 实测（房间 788294 / 566944）：客机 InitRoomBattle 先到、房主几百毫秒后到，
        /// 旧实现立刻打一条「停在开战前」，纯属竞态噪声。
        /// </summary>
        private const double PrepGateGraceSeconds = 5.0;

        private sealed class LobbyReadyWatch
        {
            public string ReadyPlayerId;
            public DateTime SinceUtc;
            public int Nudges;
            public DateTime LastNudgeUtc;
            public DateTime LastWarnUtc;
        }

        private readonly Dictionary<string, LobbyReadyWatch> _lobbyReadyWatches =
            new Dictionary<string, LobbyReadyWatch>(StringComparer.Ordinal);

        /// <summary>
        /// 「客户端 ↔ 服务器」相位 URI —— **绝不能转发给对手**。
        ///
        /// 一、连接 / 恢复相位：
        /// 2026-10-10 第九轮复查发现：`Wizard.Battle.Recovery.RecoveryController`
        /// （从上次会话恢复进对局，如崩溃/重启后重入战斗）在连接节点后会
        /// `EmitMsgPack(NetworkBattleURI.RecoveryStart)`。mod 服务端不支持该恢复流程
        /// （它面向官方节点服务器的战斗日志重放），若把它直通转发，对手端
        /// `ReceiveIntervalTrigger` 与 `NetworkBattleReceiver` 都带 `RecoveryStart`
        /// 分支 → 会被误导进入恢复处理。`Resume`/`Retry`/`InitBattle` 同理，都是
        /// 「本客户端 ↔ 服务器」之间的连接相位消息，不属于双方对局流。
        ///
        /// 二、`Echo` —— 纯回执（2026-10-16 定，事故后加入）：
        /// Echo 是**接收方对一条已处理消息的 application-level ack**
        /// （客户端 `Emit Uri Echo` → 服务器，服务器回 `OnAckCallback`）。
        /// 官方服务器**消费**它、回 ack，**从不把它下发给对手**。
        ///
        /// 我们此前把 Echo 也纳入了转发白名单，于是对手客户端收到一条**原生路径上
        /// 永远不会出现**的载荷，并因此崩溃：
        ///   · `SendCardDataMaker.MakeCommonSendAndEchoCardData` 里 `if (!isEcho && ...)`
        ///     保证 Echo **恒定不带 uList**，knownList 亦为空 —— 实测报文就是
        ///     `knownList[]`（空数组）。
        ///   · 但 `MakeEchoData` 会给它带上 `type`（打出动作）与含 `Accelerated`/
        ///     `Crystallize` 的 keyAction。
        ///   · 接收端 `NetworkBattleData.MakeReceiveCardDataList` 末尾那段「激奏/结晶
        ///     一次性契约」在 `IsAcceleratedOrCrystallize` 为真时直接读 `list[0]`
        ///     ⇒ **空列表 ⇒ IndexOutOfRangeException** ⇒ 被
        ///     `ConvertReciveDataToMakeData` 的 catch 吞掉、`return false`
        ///     ⇒ 整条 Echo 被丢弃、`Front Uri Echo` 照走 ⇒ **双方状态分叉**。
        ///     （Assembly-CSharp.decompiled.cs:154813-154818；2026-10-16 22:11 局实证
        ///      `LocalLog: ConvertReciveDataToMakeData Error\nURI : Echo … knownList[]`。）
        ///
        /// 服务端对该报文的**观测**（`BattleSession.RecordBattleEvent`，含追加回合
        /// `exTurn` 记账）发生在更早的步骤（SocketIoServer 的 `RecordBattleEvent`
        /// 调用点在转发分支之前），因此不受本拦截影响；发送方的 ack 走 socket.io
        /// 事件回调，也与转发无关。
        ///
        /// 拦截点在**序号桥之前**，所以不会占用下行 playSeq ⇒ 对手侧不会出现序列空洞。
        /// </summary>
        private static readonly HashSet<string> NonRelayedClientUris =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "Resume",
                "Retry",
                "RecoveryStart",
                "RecoveryEnd",
                "InitBattle",
                "Echo"
            };

        private int _handshakeFailureCount;

        private Thread _watchdogThread;

        private sealed class BattleFrameStamp
        {
            public DateTime Utc;
            public string EventName;
            public string Uri;
            public int Sequence;
            public string FromPlayerId;
        }

        private TcpListener _listener;
        private Thread _listenerThread;
        private volatile bool _running;
        private CardMaster _cardMaster;

        public SocketIoServer(ServerConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _rooms = new RoomManager();
        }

        public bool IsRunning => _running;
        public int Port => _config.Port;
        public RoomManager Rooms => _rooms;

        public void SetCardMaster(CardMaster cardMaster)
        {
            _cardMaster = cardMaster;
            _messageRouter.SetCardMaster(cardMaster);
        }

        public bool Start()
        {
            if (_running)
                return false;

            try
            {
                IPAddress address = ResolveBindAddress(_config.BindAddress);
                if (address == IPAddress.Any)
                {
                    // 双栈监听：TcpListener.Create 即 IPv6Any+DualMode，同一个
                    // 29600 同时接受 IPv4 与 IPv6（IPv6 直连的 /sbjoin 与
                    // WebSocket 都走这里）。极少数无 IPv6 栈的机器上创建会抛
                    // 异常——回退纯 IPv4，绝不能让建房死在这里。
                    try
                    {
                        _listener = TcpListener.Create(_config.Port);
                    }
                    catch (Exception v6Ex)
                    {
                        Plugin.Logger.LogWarning(
                            "[SocketIO] 双栈监听不可用 (" + v6Ex.Message +
                            "); 回退为仅 IPv4");
                        _listener = new TcpListener(IPAddress.Any, _config.Port);
                    }
                }
                else
                {
                    _listener = new TcpListener(address, _config.Port);
                }
                _listener.Start(100);
                _running = true;
                _listenerThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "Shadowbus-SocketIO-Listener"
                };
                _listenerThread.Start();
                _watchdogThread = new Thread(WatchdogLoop)
                {
                    IsBackground = true,
                    Name = "Shadowbus-SocketIO-Watchdog"
                };
                _watchdogThread.Start();
                Plugin.Logger.LogInfo($"[SocketIO] 监听已启动于 {BuildPrefix()}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[SocketIO] 启动监听失败：{ex.Message}");
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            // A host closing its room while a battle is active is an explicit
            // exit, not a transport failure. Finish the battle while sockets
            // are still open so both stock clients receive their terminal
            // result before the listener is torn down.
            FinishBattlesForServerStop();
            _running = false;
            try
            {
                _listener?.Stop();
            }
            catch
            {
            }
            finally
            {
                _listener = null;
            }

            SocketIoConnection[] connections;
            lock (_connectionLock)
                connections = new List<SocketIoConnection>(_connections.Values).ToArray();
            foreach (SocketIoConnection connection in connections)
                connection.Close("server_stopped");
            lock (_connectionLock)
            {
                _connections.Clear();
                _pendingRoomReentries.Clear();
                _roomAccess.Clear();
                _joinQueryTimes.Clear();
                _lastBattleFrame.Clear();
                _lastStallWarning.Clear();
                _prepGateWarned.Clear();
                _prepGateFirstSeen.Clear();
                _lobbyReadyWatches.Clear();
                _peerStatus.Clear();
                _stuckTurnWarned.Clear();
                _roomReadySentTo.Clear();
                _disconnectGrace.Clear();
                _lastRebind.Clear();
            }
        }

        /// <summary>
        /// 关房后清掉按房缓存的表项：_roomAccess（凭证）、按「房号/玩家」键的
        /// 已发标记与卡顿告警。长期开房主的进程不清理会无界增长。
        /// </summary>
        public void PurgeRoomState(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
                return;
            string prefix = roomId + "/";
            lock (_connectionLock)
            {
                _roomAccess.Remove(roomId);
                _stuckTurnWarned.RemoveWhere(key => key != null && key.StartsWith(prefix, StringComparison.Ordinal));
                _roomReadySentTo.RemoveWhere(key => key != null && key.StartsWith(prefix, StringComparison.Ordinal));
                PurgePrefixedKeys(_lastBattleFrame, prefix);
                PurgePrefixedKeys(_lastStallWarning, prefix);
                PurgePrefixedKeys(_prepGateWarned, prefix);
                PurgePrefixedKeys(_prepGateFirstSeen, prefix);
            }
        }

        private static void PurgePrefixedKeys<TValue>(Dictionary<string, TValue> table, string prefix)
        {
            List<string> doomed = null;
            foreach (string key in table.Keys)
            {
                if (key != null && key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (doomed == null)
                        doomed = new List<string>();
                    doomed.Add(key);
                }
            }
            if (doomed == null)
                return;
            foreach (string key in doomed)
                table.Remove(key);
        }

        /// <summary>
        /// 后台看门狗：每 2 秒做两件事。
        ///
        /// 1. **回收"半死"连接**：建立过连接、但对端悄悄消失（拔网线、VPN 掉线、
        ///    进程被杀）时 TCP 不会报错，socket 会一直停在 Established。静默超过
        ///    <see cref="DeadConnectionSeconds"/> 就直接关掉它 —— 这样槽位会被释放、
        ///    重连的玩家能拿回自己的位置，房间里还在的那个人也能正常收到"对手掉线"
        ///    的结算，而不是对着一个永远不动的牌桌干等。
        ///
        /// 2. **对局停滞告警**：房间在 InGame、而整间房超过
        ///    <see cref="BattleStallWarnSeconds"/> 没有收到任何战斗帧时打一条警告，
        ///    带上"最后一条帧是什么/谁的、两边各自静默了多久、本机窗口有没有焦点"。
        ///    实测最常见的成因是**某一方窗口失焦**：游戏会暂停对局并屏蔽战斗输入，
        ///    但心跳和回合计时器照跑，所以从服务器侧看就是"谁都不发操作"。
        /// </summary>
        private void WatchdogLoop()
        {
            while (_running)
            {
                try
                {
                    Thread.Sleep(2000);
                    if (!_running)
                        break;

                    ReapIdleConnections();
                    ProcessDisconnectGraces();
                    SweepMulliganClaims();
                    WarnAboutStalledBattles();
                    WarnAboutStuckTurnTransitions();
                    WatchLobbyReadiness();
                    ResumeStuckRoomPrep();
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning($"[SocketIO] 看门狗错误：{ex.Message}");
                }
            }
        }

        /// <summary>
        /// 处理战斗中断线的重连宽限期：宽限期内玩家换新连接回来就撤销登记；
        /// 到期仍无活跃连接才按 disconnect 结算。房间不存在/已结束的登记直接清除。
        /// </summary>
        private void ProcessDisconnectGraces()
        {
            List<string> toForfeit = null;
            List<string> toClear = null;
            lock (_connectionLock)
            {
                foreach (KeyValuePair<string, DateTime> entry in _disconnectGrace)
                {
                    string[] parts = entry.Key.Split('/');
                    if (parts.Length != 2)
                        continue;

                    GameRoom room = _rooms.GetRoom(parts[0]);
                    if (room == null || room.State != RoomState.InGame)
                    {
                        (toClear ??= new List<string>()).Add(entry.Key);
                        continue;
                    }

                    if (FindActiveConnectionUnsafe(parts[0], parts[1]) != null)
                    {
                        (toClear ??= new List<string>()).Add(entry.Key);
                        continue;
                    }

                    if ((DateTime.UtcNow - entry.Value).TotalSeconds >= DisconnectGraceSeconds)
                        (toForfeit ??= new List<string>()).Add(entry.Key);
                }

                if (toClear != null)
                    foreach (string key in toClear)
                        _disconnectGrace.Remove(key);
            }

            if (toForfeit == null)
                return;

            foreach (string key in toForfeit)
            {
                string[] parts = key.Split('/');
                GameRoom room = _rooms.GetRoom(parts[0]);
                if (room == null || room.State != RoomState.InGame)
                    continue;

                lock (_connectionLock)
                    _disconnectGrace.Remove(key);

                Plugin.Logger.LogInfo(
                    $"[SocketIO] {parts[1]} 断线超过 {DisconnectGraceSeconds:F0}s 宽限期且无重连，按断线结算。");
                // 掉线方是败者——由它推导胜者（同样是旧的 winner 槽位反写点）。
                FinishBattleWithLoser(
                    room,
                    _messageRouter.GetOrCreate(room.RoomId),
                    parts[1],
                    ResultDisconnectLose,
                    "disconnect");
            }
        }

        /// <summary>无锁版本（仅供已持有 <c>_connectionLock</c> 的路径使用）。</summary>
        private SocketIoConnection FindActiveConnectionUnsafe(string battleId, string playerId)
        {
            if (string.IsNullOrEmpty(battleId) || string.IsNullOrEmpty(playerId))
                return null;

            foreach (SocketIoConnection connection in _connections.Values)
            {
                if (IsLiveBinding(connection) &&
                    string.Equals(connection.BattleId, battleId, StringComparison.Ordinal) &&
                    string.Equals(connection.PlayerId, playerId, StringComparison.Ordinal))
                {
                    return connection;
                }
            }
            return null;
        }

        private void ReapIdleConnections()
        {
            List<SocketIoConnection> dead = null;
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (!connection.IsOpen || connection.IdleSeconds < DeadConnectionSeconds)
                        continue;

                    (dead ??= new List<SocketIoConnection>()).Add(connection);
                }
            }

            if (dead == null)
                return;

            foreach (SocketIoConnection connection in dead)
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 关闭静默连接 ({connection.Describe()}); " +
                    $"已超过 {DeadConnectionSeconds:F0} 秒未收到任何数据 " +
                    "（对端未关闭 socket 就消失了）。" +
                    "其房间槽位已释放，玩家可以正常重连。");
                connection.Close("idle_timeout");
            }
        }

        private void WarnAboutStalledBattles()
        {
            List<GameRoom> rooms = _rooms.GetAllRooms();
            DateTime now = DateTime.UtcNow;
            foreach (GameRoom room in rooms)
            {
                if (room == null || room.State != RoomState.InGame)
                    continue;

                BattleFrameStamp stamp;
                lock (_connectionLock)
                {
                    if (!_lastBattleFrame.TryGetValue(room.RoomId, out stamp) || stamp == null)
                        continue;

                    if ((now - stamp.Utc).TotalSeconds < BattleStallWarnSeconds)
                        continue;

                    if (_lastStallWarning.TryGetValue(room.RoomId, out DateTime last) &&
                        (now - last).TotalSeconds < BattleStallRepeatSeconds)
                    {
                        continue;
                    }

                    _lastStallWarning[room.RoomId] = now;
                }

                double idle = (now - stamp.Utc).TotalSeconds;
                Plugin.Logger.LogWarning(
                    $"[Online] 房间 {room.RoomId} 已 {idle:F0} 秒没有收到任何战斗帧（仍在 InGame）。" +
                    $"最后一条帧：{stamp.EventName} {stamp.Uri} seq={stamp.Sequence} " +
                    $"来自 {stamp.FromPlayerId ?? "<unknown>"}。" +
                    DescribeConnectionsFor(room) +
                    FocusDiagnostics.DescribeLocalFocus() +
                    " 常见原因：暂停方的游戏窗口失去焦点（游戏会暂停对局并屏蔽出牌，但心跳与回合计时器照跑）。");
            }
        }

        /// <summary>
        /// 大厅/再战等待阶段的就绪看门狗：房间在 Waiting 且恰好一方已
        /// SetupComplete、另一方超过 <see cref="LobbyReadyNudgeSeconds"/> 还没
        /// 就绪时，把已就绪方的 RoomEntry 后就绪状态重发给未就绪方（最多
        /// <see cref="LobbyReadyNudgeMax"/> 次，防那条消息在中途丢失后双方干等）；
        /// 超过 <see cref="LobbyReadyWarnSeconds"/> 仍无进展则打诊断警告。
        /// </summary>
        private void WatchLobbyReadiness()
        {
            List<GameRoom> rooms = _rooms.GetAllRooms();
            DateTime now = DateTime.UtcNow;
            foreach (GameRoom room in rooms)
            {
                if (room == null || room.State != RoomState.Waiting)
                    continue;

                Player readyPlayer = null;
                Player waitingPlayer = null;
                List<Player> playerList = room.GetPlayers();
                if (playerList == null || playerList.Count != 2)
                {
                    lock (_connectionLock)
                        _lobbyReadyWatches.Remove(room.RoomId);
                    continue;
                }

                foreach (Player player in playerList)
                {
                    if (player == null)
                        continue;
                    if (player.IsReady)
                        readyPlayer = player;
                    else
                        waitingPlayer = player;
                }

                if (readyPlayer == null || waitingPlayer == null)
                {
                    // 没人准备（正常等开局）或两边都就绪（RoomReady 已广播）。
                    lock (_connectionLock)
                        _lobbyReadyWatches.Remove(room.RoomId);
                    continue;
                }

                LobbyReadyWatch watch;
                lock (_connectionLock)
                {
                    if (!_lobbyReadyWatches.TryGetValue(room.RoomId, out watch) ||
                        watch.ReadyPlayerId != readyPlayer.PlayerId)
                    {
                        watch = new LobbyReadyWatch
                        {
                            ReadyPlayerId = readyPlayer.PlayerId,
                            SinceUtc = now,
                        };
                        _lobbyReadyWatches[room.RoomId] = watch;
                    }
                }

                double waited = (now - watch.SinceUtc).TotalSeconds;

                // 自愈：重发"对手已就绪"。走 SendRematchPlayerState 的路由通道，
                // 它对仍处于重入等待的对手会自动跳过，不会干扰再战握手。
                if (watch.Nudges < LobbyReadyNudgeMax &&
                    waited >= LobbyReadyNudgeSeconds &&
                    (watch.Nudges == 0 || (now - watch.LastNudgeUtc).TotalSeconds >= LobbyReadyNudgeSeconds))
                {
                    SocketIoConnection readyConnection =
                        FindActiveConnection(room.RoomId, readyPlayer.PlayerId);
                    if (readyConnection != null &&
                        FindActiveConnection(room.RoomId, waitingPlayer.PlayerId) != null)
                    {
                        try
                        {
                            SendRematchPlayerState(readyConnection, room, readyPlayer);
                            watch.Nudges++;
                            watch.LastNudgeUtc = now;
                            Plugin.Logger.LogInfo(
                                $"[SocketIO] 房间 {room.RoomId} 大厅就绪催促 #{watch.Nudges}：" +
                                $"已重发 {readyPlayer.PlayerId} 的 SetupComplete 给 " +
                                $"{waitingPlayer.PlayerId}（已等待 {waited:F0}s）");
                        }
                        catch (Exception nudgeError)
                        {
                            Plugin.Logger.LogWarning(
                                $"[SocketIO] 大厅就绪催促失败：{nudgeError.Message}");
                        }
                    }
                }

                if (waited < LobbyReadyWarnSeconds)
                    continue;
                if (watch.LastWarnUtc != default &&
                    (now - watch.LastWarnUtc).TotalSeconds < LobbyReadyWarnRepeatSeconds)
                    continue;

                watch.LastWarnUtc = now;
                Plugin.Logger.LogWarning(
                    $"[Online] 房间 {room.RoomId} 在等待阶段已停留 {waited:F0} 秒：" +
                    $"{readyPlayer.PlayerId} 已就绪，{waitingPlayer.PlayerId} 迟迟没有 SetupComplete。" +
                    DescribeConnectionsFor(room) +
                    FocusDiagnostics.DescribeLocalFocus() +
                    " 常见原因：未就绪方的窗口还停在大厅/卡组选择，或它没收到\"对手已准备\"的状态（已自动重发最多 " +
                    $"{LobbyReadyNudgeMax} 次）。若长期卡住，请未就绪方取消准备再重新准备。");
            }
        }

        /// <summary>
        /// 回合交接停滞检测：收到 TurnEnd 后 45 秒内，接手的玩家应当发出本回合
        /// 的第一条消息（2026-10-03 实测日志：一方在回合边界冻结整回合不动作，
        /// 直到对方超时仲裁判负——150 秒全局告警对它反应太慢）。
        /// 只记日志不改变任何行为；同一交接点只告警一次。
        /// </summary>
        private void WarnAboutStuckTurnTransitions()
        {
            List<GameRoom> rooms = _rooms.GetAllRooms();
            DateTime now = DateTime.UtcNow;
            foreach (GameRoom room in rooms)
            {
                if (room == null || room.State != RoomState.InGame)
                    continue;

                BattleSession session = _messageRouter.GetSession(room.RoomId);
                if (session == null || !session.TryGetTurnTransition(out string expectedPlayer, out DateTime endedUtc))
                    continue;

                BattleFrameStamp stamp;
                lock (_connectionLock)
                {
                    if (!_lastBattleFrame.TryGetValue(room.RoomId, out stamp) || stamp == null)
                        continue;
                }

                // 对方已经在回合内动过手（交接后出现过它的战斗帧）→ 交接完成。
                if (string.Equals(stamp.FromPlayerId, expectedPlayer, StringComparison.Ordinal) &&
                    stamp.Utc >= endedUtc)
                {
                    session.ClearTurnTransition();
                    continue;
                }

                double stuck = (now - endedUtc).TotalSeconds;
                if (stuck < 45)
                    continue;
                // 该表同时被主线程的 PurgeRoomState/Stop 并发改写（HashSet 非线程
                // 安全），Add 必须与它们同锁，否则关房瞬间可能损坏内部结构。
                bool added;
                lock (_connectionLock)
                    added = !_stuckTurnWarned.Add(room.RoomId + "/" + expectedPlayer);
                if (!added)
                {
                    // 已就该交接点告警过。
                    continue;
                }

                Plugin.Logger.LogWarning(
                    $"[Online] 房间 {room.RoomId} 回合交接停滞 {stuck:F0} 秒：TurnEnd 后应由 " +
                    $"{expectedPlayer} 行动，但其未发出任何战斗帧。" +
                    DescribeConnectionsFor(room) +
                    FocusDiagnostics.DescribeLocalFocus() +
                    " （回合计时器到点后官方会按 turn-end-timeout 判负；若需继续对局请该方重试操作。）");
            }
        }

        private string DescribeConnectionsFor(GameRoom room)
        {
            var parts = new List<string>();
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (string.Equals(connection.BattleId, room.RoomId, StringComparison.Ordinal))
                        parts.Add(connection.Describe());
                }
            }

            foreach (Player player in room.GetPlayers())
            {
                if (player == null)
                    continue;

                bool connected = parts.Exists(part => part.Contains(player.PlayerId));
                if (!connected)
                    parts.Add($"{player.PlayerId} ({(player.IsHost ? "host" : "guest")}, no live socket)");
            }

            return parts.Count == 0
                ? " 当前没有任何连接。"
                : " 当前连接：" + string.Join("; ", parts) + "。";
        }

        /// <summary>
        /// 登记本房入网凭证（房主建房时调用）。/sbjoin 端点凭房号下发，
        /// 按 IP 限速——房号 6 位数字只是"门牌"，随机密钥才是"钥匙"。
        /// </summary>
        public void RegisterRoomAccess(string roomId, string networkName, string networkSecret)
        {
            lock (_connectionLock)
                _roomAccess[roomId] = new RoomAccess { NetworkName = networkName, NetworkSecret = networkSecret };
        }

        internal void OnSocketConnected(SocketIoConnection connection)
        {
            if (connection != null && !string.IsNullOrEmpty(connection.PlayerId))
            {
                // 已经绑定过槽位：客户端重发 "40"（Engine.IO 连接包）会再次走到这里，
                // 二次绑定会让同一玩家占两条连接、广播重复发——直接忽略。
                Plugin.Logger.LogDebug(
                    $"[SocketIO] 忽略 {connection.SessionId} 的重复绑定请求（已绑定 {connection.PlayerId}）");
                return;
            }

            if (connection == null)
                return;

            lock (_connectionLock)
            {
                if (_connections.ContainsKey(connection.SessionId))
                    return;
                if (_config.MaxConnections > 0 && _connections.Count >= _config.MaxConnections)
                {
                    Plugin.Logger.LogWarning($"[SocketIO] 拒绝 {connection.SessionId}：连接数已达上限");
                    connection.SendEvent("error", new { code = "server_full" });
                    connection.Close("server_full");
                    return;
                }
            }

            Dictionary<string, string> query = ParseQuery(connection.Query);
            string battleId = GetQuery(query, "BattleId", "battleId");
            if (string.IsNullOrWhiteSpace(battleId))
            {
                Plugin.Logger.LogWarning($"[SocketIO] 拒绝 {connection.SessionId}：缺少 BattleId");
                connection.SendEvent("error", new { code = "missing_battle_id" });
                connection.Close("missing_battle_id");
                return;
            }

            GameRoom room = _rooms.GetRoom(battleId);
            if (room == null)
            {
                Plugin.Logger.LogWarning($"[SocketIO] 拒绝 {connection.SessionId}：房间 {battleId} 不存在");
                connection.SendEvent("error", new { code = "room_not_found" });
                connection.Close("room_not_found");
                return;
            }

            // The query viewerId is the game's original account id and is not
            // used as the Shadowbus identity. Bind connections to room slots;
            // the persistent client profile supplies the real viewer id.
            int? queryViewerId = TryGetQueryViewerId(query);
            // 绑定序列整体原子化：并行 HandleClient 之后，两个连接可能同时解析同一个
            // 空槽位、双双通过 FindBoundConnection==null 检查——用独立的 _bindLock 把
            // 「解析玩家 → 占位 → 顶替旧连接 → 登记」整段串起来（锁内不做网络发送）。
            Player player;
            string duplicateIdReject = null;
            lock (_bindLock)
            {
            player = FindConnectionPlayer(room, battleId, queryViewerId);
            if (player == null)
            {
                if (room.IsFull())
                {
                    Plugin.Logger.LogWarning($"[SocketIO] 拒绝 {connection.SessionId}：房间 {battleId} 已满");
                    connection.SendEvent("error", new { code = "room_full" });
                    connection.Close("room_full");
                    return;
                }

                string playerId = "socket-" + connection.SessionId;
                if (!room.AddPlayer(playerId))
                {
                    connection.SendEvent("error", new { code = "room_join_failed" });
                    connection.Close("room_join_failed");
                    return;
                }
                player = room.GetPlayer(playerId);
                player.ViewerId = 0;
                player.Name = "Player";
            }

            // 双方都用未修改的默认 ID（123456789）时，房间里有两个相同身份，
            // 客户端按 viewerId 区分「自己/对手」会彻底混乱（实测：客机看不到
            // 自己、永远停在准备中）。在槽位敲定后立刻检查，给出可操作的拒绝
            // 原因，而不是让它进房后无声卡死。排除自己的槽位（重连不受影响）。
            if (queryViewerId.HasValue)
            {
                Player idTwin = null;
                lock (_connectionLock)
                {
                    foreach (SocketIoConnection other in _connections.Values)
                    {
                        if (other == connection || !IsLiveBinding(other) ||
                            !string.Equals(other.BattleId, battleId, StringComparison.Ordinal) ||
                            string.IsNullOrEmpty(other.PlayerId) || other.PlayerId == player.PlayerId)
                            continue;
                        Player otherPlayer = FindPlayer(room, other.PlayerId);
                        if (otherPlayer != null && otherPlayer.ViewerId == queryViewerId.Value)
                        {
                            idTwin = otherPlayer;
                            break;
                        }
                    }
                }
                if (idTwin != null)
                {
                    duplicateIdReject = "对战 ID " + queryViewerId.Value + " 与房内玩家（" +
                        idTwin.Name + "）相同";
                    Plugin.Logger.LogWarning(
                        $"[SocketIO] 拒绝 {connection.SessionId}：{duplicateIdReject}——" +
                        "双方都在用默认 ID（123456789）时必然如此；请在其中一方的游戏内" +
                        "把 ID 改成不同数值后重试。");
                }
            }

            if (duplicateIdReject == null)
            {
            // 同一个槽位已经有连接时，先看它是不是"已经哑了"：
            // 客户端重连前会自己关掉旧 socket，但对端悄悄消失（掉 VPN/杀进程）时
            // 旧连接会一直挂在 Established 上，于是重连请求被"你已经连着了"顶回去，
            // 客户端只能反复重试（玩家日志里那种上百行的重连风暴）。
            // 静默超过 DuplicateConnectionSeconds 秒就认为是死连接，让新连接接管；
            // 静默很短则维持原判（真的可能是重复连接）。
            SocketIoConnection existing = FindBoundConnection(battleId, player.PlayerId);
            if (existing != null && existing != connection)
            {
                if (existing.IdleSeconds < DuplicateConnectionSeconds)
                {
                    Plugin.Logger.LogWarning(
                        $"[SocketIO] 拒绝 {connection.SessionId}：玩家 {player.PlayerId} 已连接 " +
                        $"({existing.Describe()})");
                    connection.SendEvent("error", new { code = "player_already_connected" });
                    connection.Close("player_already_connected");
                    return;
                }

                Plugin.Logger.LogWarning(
                    $"[SocketIO] 玩家 {player.PlayerId} 在静默 {existing.IdleSeconds:F1} 秒后重连; " +
                    $"顶替静默连接 {existing.SessionId}，对局继续进行。");
                existing.SupersededByReconnect = true;
                existing.Close("superseded_by_reconnect");
            }

            connection.BattleId = battleId;
            connection.PlayerId = player.PlayerId;
            connection.IsHost = player.IsHost;
            lock (_connectionLock)
            {
                _connections[connection.SessionId] = connection;
                _disconnectGrace.Remove(battleId + "/" + player.PlayerId);
                // 记下「刚（重）连上」的时刻：对端客户端可能比这次重连慢半拍才
                // 上报掉线判负，见 ShouldIgnoreOpponentDisconnectClaim / ShouldIgnoreSelfDisconnectClaim。
                _lastRebind[battleId + "/" + player.PlayerId] = DateTime.UtcNow;
            }
            } // duplicateIdReject == null
            } // _bindLock

            if (duplicateIdReject != null)
            {
                // 回收刚占的空槽位；锁外再做网络发送（慢客户端不该卡住绑定锁）。
                room.RemovePlayer(player.PlayerId);
                connection.SendEvent("error", new { code = "duplicate_viewer_id" });
                connection.Close("duplicate_viewer_id");
                return;
            }

            bool reconnecting = player.HasConnected;
            player.HasConnected = true;

            // RoomConnectController/RealTimeNetworkAgent registers this
            // native event before opening the socket.  Sending it after the
            // logical slot is bound makes the transport lifecycle visible to
            // the stock agent and is also the trigger it uses to restart its
            // reconnect bookkeeping.
            connection.SendEvent(reconnecting ? "reconnect_socket" : "connect_socket");

            // 绑定完成后补查 RoomReady：若房间早已全员就绪而这个玩家从未收到过
            // （广播那一刻 socket 是死的，或他绑得晚），按玩家记录补发一条。
            // 方法内部自带「全员就绪」与「按玩家去重」两道过滤，此处调用是幂等的。
            TryBroadcastRoomReady(room);

            Plugin.Logger.LogInfo($"[SocketIO] 客户端 {connection.SessionId} 已绑定到房间 {battleId}，角色 {(player.IsHost ? "host" : "guest")}; query viewerId hint={(queryViewerId.HasValue ? queryViewerId.Value.ToString() : "none")}");

            if (reconnecting && room.State != RoomState.Finished &&
                !IsPendingRoomReentry(room.RoomId, connection.PlayerId))
            {
                // Preserve live recovery. Post-battle room agents must first
                // send Reenter, after reaching the native RoomReady status.
                SendOpponentSnapshot(connection, room);
                FlushPendingMessages(connection, room);
            }

            // 对局已经结束、而这个玩家当时没收到结算（socket 正好断着，
            // `OUT BattleFinish … sent=False`）时，在这里给他补一次自己的结果。
            //
            // 不补的后果实测非常难看：客户端一直等不到结算，就自己反复重连
            // （玩家日志里 150+ 行重连风暴、`room is full`、握手失败），
            // 只有等它自己重发一次 JudgeResult 才终于拿到结果。
            // 注意只重发"该玩家自己的那一条"，不重放旧战斗帧。
            ResendFinishedResultIfNeeded(connection, room);
        }

        internal void OnSocketPacket(SocketIoConnection connection, string eventName, JToken payload, byte[] binary, int? packetId)
        {
            if (connection == null || string.IsNullOrEmpty(eventName))
                return;

            if (binary == null)
            {
                if (eventName == "heartbeat_ping")
                    connection.SendEvent("heartbeat_pong");
                else if (eventName == "alive")
                    connection.SendEvent("alive");
                if (packetId.HasValue)
                    connection.SendAck(packetId.Value, new { result = 1 });
                Plugin.Logger.LogDebug($"[SocketIO] JSON 事件 {eventName} 来自 {connection.SessionId}");
                return;
            }

            if (eventName == "alive")
            {
                HandleAlivePacket(connection, binary, packetId);
                return;
            }

            if (eventName != "msg" && eventName != "hand")
            {
                Plugin.Logger.LogWarning($"[SocketIO] 忽略来自 {connection.SessionId} 的二进制事件 {eventName}");
                return;
            }

            if (!SocketIoPayloadCodec.TryDecode(binary, out JToken message, out int sequence, out string uri))
            {
                if (packetId.HasValue)
                    connection.SendAck(packetId.Value, 0, true);
                return;
            }

            string sequenceFields = SocketIoPayloadCodec.DescribeSequenceFields(message, sequence);
            string structure = SocketIoPayloadCodec.DescribeBattleStructure(message);
            string hiddenStructure = SocketIoPayloadCodec.DescribeHiddenConditionStructure(uri, message);
            Plugin.LogProtocolTrace(
                $"[SocketIO] IN {eventName} {uri ?? "<unknown>"} 来自 {connection.SessionId} " +
                $"role={(connection.IsHost ? "host" : "guest")}, seq={sequence}, fields={sequenceFields}, " +
                $"shape={structure}, ack={(packetId.HasValue ? packetId.Value.ToString() : "none")}, " +
                $"bytes={binary.Length}" +
                (string.IsNullOrEmpty(hiddenStructure) ? string.Empty : ", hidden=" + hiddenStructure));

            // 记录"这个房间最后一次收到战斗帧"的时刻，供停滞看门狗使用。
            RecordBattleFrame(connection, eventName, uri, sequence);

            if (uri == "ShadowbusProfile")
            {
                GameRoom profileRoom = _rooms.GetRoom(connection.BattleId);
                Player profilePlayer = profileRoom == null ? null : FindPlayer(profileRoom, connection.PlayerId);
                connection.LastProfile = message?.DeepClone();
                if (profilePlayer != null && ApplyPlayerProfile(profilePlayer, message))
                {
                    Plugin.Logger.LogInfo($"[SocketIO] 已更新 {connection.SessionId} 的 Profile：name={profilePlayer.Name}, viewerId={profilePlayer.ViewerId}");
                    if (connection.LastRoomEntry != null)
                    {
                        connection.LastRoomEntry = CreateRoomEntryWithProfile(
                            connection.LastRoomEntry,
                            profilePlayer);
                    }
                }
                if (packetId.HasValue)
                    connection.SendAck(packetId.Value, sequence, true);
                return;
            }

            // InitNetwork is echoed to the sender. The stock agent marks its
            // network initialization complete only after this synchronize.
            // ACK 要照发：客户端所有 emit（含 InitNetwork）都挂了 OnEmitAckCallback，
            // 唯独漏这条会让原生的 emit 重试循环一直空转重发。
            if (uri == "InitNetwork")
            {
                if (packetId.HasValue)
                    connection.SendAck(packetId.Value, sequence, true);
                connection.SendBinaryEvent("synchronize", binary);
                return;
            }

            if (packetId.HasValue)
                connection.SendAck(packetId.Value, sequence, true);

            GameRoom room = _rooms.GetRoom(connection.BattleId);
            if (room == null)
                return;

            if (uri == "Reenter")
            {
                JToken isRecovery = (message as JObject)?["isRecovery"];
                if (isRecovery != null && isRecovery.Type == JTokenType.Boolean &&
                    !isRecovery.Value<bool>())
                {
                    PrepareRoomForRematch(room);
                    if (TryHandleRematchReentry(connection, room, eventName, message, binary))
                        return;
                }
            }

            BattleSession battleSession = _messageRouter.GetOrCreate(room.RoomId);
            if (room.State == RoomState.InGame)
                battleSession?.RecordBattleEvent(connection.PlayerId, uri, message);

            if (uri == "InitRoomBattle")
            {
                HandleInitRoomBattle(connection, room, message, binary);
                return;
            }

            if (uri == "Loaded")
            {
                HandleLoaded(connection, room, message, binary);
                return;
            }

            if (uri == "Deal")
            {
                HandleDeal(connection, room);
                return;
            }

            if (uri == "Swap")
            {
                HandleSwap(connection, room, message);
                return;
            }

            // 「准备」按钮按一次就再也点不动 / 取消不了，根因在这里。
            //
            // 原版客户端按「准备」时做三件事：
            //   1) PlayerControllerForOwn.Ready() → EmitNotify(SetupComplete) 通知服务器；
            //   2) RoomBase.OnBtnReady 本地 SetReady(true)：把「取消准备」按钮压灰
            //      （WaitCancelReadyCoroutine）；
            //   3) 之后等服务器回送一条 isSelf=1 的 SetupComplete ——
            //      PlayerControllerForOpponent.OnReceived 的
            //      case ROOM_URI.SetupComplete: if (isSelf) own.ReceiveSelfSetupComplete()
            //      正是把 _isReceiveSetupComplete 置 true 的唯一通路，
            //      收到后按钮才恢复可点（SetupCancel 同理，走
            //      ReceiveSelfSetupCancel → SuccessCancelReady）。
            //
            // 而这个链接器用「中继模式」原样转发 SetupComplete 给对手，
            // 从不回送给发送者本人，于是第 (3) 步永远等不到 ⇒ 按钮永久灰死。
            // 同时中继原消息时它的 uri 是 "SetupComplete"、"msg" 事件、二进制加密载荷，
            // 与官方回执完全一致，客户端收到后直接判 isSelf 分支。
            // 因此这里显式构造一条「本机回执」送回发送者。
            if (uri == "SetupComplete" || uri == "SetupCancel")
            {
                bool isReady = uri == "SetupComplete";

                // ① 登记就绪状态。这是服务端「双方都就绪」判定的**唯一**来源
                //    （GameRoom.AreAllPlayersReady），也是 TryBroadcastRoomReady
                //    广播 RoomReady、把两端送进对局的唯一前提。
                //
                //    2026-10-12 事故：这一段曾被「回执」改动整体替换掉，于是
                //    两端都按了准备、按钮也各自变了色，服务端却始终认为没人就绪，
                //    RoomReady 永不广播 —— 表现为「双方都准备了却不进对战」。
                room.SetPlayerReady(connection.PlayerId, isReady);

                if (!isReady)
                {
                    // 取消准备后清掉「已发过 RoomReady」的记录，否则再次准备时
                    // TryBroadcastRoomReady 会因 _roomReadySentTo 里已有该玩家而跳过，
                    // 第二次准备就再也进不去。
                    lock (_connectionLock)
                    {
                        foreach (string sentTo in _roomReadySentTo.Where(k =>
                            k.StartsWith(room.RoomId + "/", StringComparison.Ordinal)).ToList())
                        {
                            _roomReadySentTo.Remove(sentTo);
                        }
                    }
                }

                // ② 再把一条 isSelf=1 的回执送回发送者本人。原版服务端也是这么做的，
                //    客户端 PlayerControllerForOpponent.OnReceived 里
                //    `case SetupComplete: if (isSelf) own.ReceiveSelfSetupComplete()`
                //    是把 _isReceiveSetupComplete 置 true 的唯一通路，收到后
                //    WaitCancelReadyCoroutine 才会给「取消准备」按钮解灰。
                //    事件名必须是 "synchronize"：游戏端只绑了 Socket.On("synchronize", ...)
                //    和 Socket.On("hand", ...)，没有 "msg"。注意与 SendRoutedMessage 的区别——
                //    那条路径会把 "msg" 统一重映射成 "synchronize"，直连发送必须自己用对。
                JObject ackMsg = new JObject
                {
                    ["uri"] = uri,
                    ["isSelf"] = 1,
                    ["viewerId"] = FindPlayer(room, connection.PlayerId)?.ViewerId ?? 0
                };
                connection.SendBinaryEvent(
                    "synchronize", SocketIoPayloadCodec.Encode(ackMsg));
                Plugin.Logger.LogInfo(
                    $"[SocketIO] {connection.SessionId} 的 {uri}：已登记就绪={isReady}，" +
                    "并已回送 isSelf=1 回执（否则原版客户端「取消准备」按钮会永久压灰）");
            }

            if (uri == "Reenter")
            {
                SendOpponentSnapshot(connection, room);
                FlushPendingMessages(connection, room);
            }

            // 原版房主的「先攻/后攻」切换按钮发出 TurnSelect 后进入等待态并把按钮
            // 压灰，直到客户端收到服务器广播的 {"uri":"TurnSelect","turnSelect":n}
            // 才解锁。这里的广播必须包含发送者本人（与 RelayToOpponent 不同），
            // 否则房主的按钮永远停在灰态——这就是先攻按钮按一次就再也点不动的
            // 原因。广播不带 playSeq/resultCode，客户端会直接派发到
            // PlayerControllerForOpponent.OnReceiveFast → ParseTurnSelect。
            if (string.Equals(uri, "TurnSelect", StringComparison.Ordinal))
            {
                HandleTurnSelect(connection, room, message);
                return;
            }

            JToken relayMessage = message;
            if (uri == "RoomEntry")
            {
                Player entryPlayer = FindPlayer(room, connection.PlayerId);
                if (entryPlayer != null)
                {
                    // The approved client transport embeds its profile in the
                    // initial RoomEntry. Merge it before relaying so each peer
                    // receives one complete RoomEntry instead of a later
                    // duplicate profile snapshot.
                    if (HasEmbeddedProfile(message) && ApplyPlayerProfile(entryPlayer, message))
                    {
                        // 2026-10-08 排障加的观测点：客机资料有没有真正合并进槽位，
                        // 直接决定客机端能否认出自己的槽位。
                        Plugin.Logger.LogInfo(
                            $"[SocketIO] 已合并 {connection.SessionId} 的 RoomEntry 资料：" +
                            $"name={entryPlayer.Name}, viewerId={entryPlayer.ViewerId}");
                        relayMessage = CreateRoomEntryWithProfile(message, entryPlayer);
                    }
                    else if (connection.LastProfile != null && ApplyPlayerProfile(entryPlayer, connection.LastProfile))
                    {
                        relayMessage = CreateRoomEntryWithProfile(message, entryPlayer);
                    }
                    connection.LastRoomEntry = relayMessage?.DeepClone();
                }
            }

            // The stock battle flow sends Judge back to the client that sent
            // TurnEnd. NetworkOperationCollection.JudgeOperation then calls
            // ControlTurnStartPlayer on that same client. Routing Judge to
            // the opponent makes the player who ended the turn start another
            // local turn, leaving both clients on the wrong turn state.
            if (string.Equals(uri, "Judge", StringComparison.Ordinal))
            {
                // 原生可靠层重发同一条 Judge 时 pubSeq 不变 ⇒ 先去重。不过滤的话，链尾之后
                // 一条重发会让 `JudgeOperation → ControlTurnStartPlayer`(155161) 连跑两次，
                // 发送方一侧凭空多开一个回合。
                int judgeSeq = 0;
                JToken judgeSeqToken = (relayMessage as JObject)?["pubSeq"];
                if (judgeSeqToken != null)
                    int.TryParse(judgeSeqToken.ToString(), out judgeSeq);
                if (battleSession.IsDuplicateJudgeSequence(connection.PlayerId, judgeSeq))
                {
                    Plugin.Logger.LogInfo(
                        $"[ExtraTurn] 忽略重发的 Judge（{connection.PlayerId}, pubSeq={judgeSeq}）：" +
                        "避免 JudgeOperation 重复开局。");
                    return;
                }

                // ★2026-10-16（第八版）：追加回合链上，**非持有者**的 Judge 一律丢弃。
                //
                // 判据是「这条 Judge 的**对手**（也就是 Judge loopback 落在发送方客户端时被
                // 当成 `BattleEnemy` 的那一方）是否还欠自己追加回合」，而不是第七版的
                // 「持有者最近出现过」—— 后者的额度会被回声提前消费掉，见下。
                //
                // 为什么必须丢：发送方客户端的 `JudgeOperation`(155161) 直接
                // `ControlTurnStartPlayer()`(116895) = `ControlTurnStart(BattleEnemy, BattlePlayer)`，
                // 即 self=对手。于是对手 `IsExtraTurn` 为真时，这条 Judge 让**发送方在本机把
                // 对手的追加回合跑一遍**（`BattleEnemy.StartTurnControl("ExtraTurn")` +
                // 额度 -1，116916）；紧接着对手那边真正开回合时发出的 TurnStart 又让发送方
                // `TurnStartOperation`(155087) → `ControlTurnStartOpponent()` 再跑一遍。
                // ⇒ 同一段追加回合在非持有者一侧被驱动**两次**：Turn 多 +1、额度多减一格；
                //   k=1 时第二遍已无额度 ⇒ 落到 `ControlTurnStart` 的 else 分支
                //   （`BattlePlayer.StartTurnControl("Normal")`）⇒ **非持有者凭空多开一个
                //   自己的普通回合**，就是用户实测到的「持有者像被强制多打一个回合」+
                //   「对手中途短暂看到自己也有了一个回合」，随后两端 Turn/battleCode 分叉、
                //   谁都动不了（2026-10-16 房间 851151，2 张次元超越）。
                //
                // 链上只保留一条驱动路径：非持有者**只**通过持有者的 TurnStart 驱动
                // （这本来就是原生在 `TurnState` 门控下会走的路径；本模组为了让非活跃端
                // 也能显示对手的回合，把 `TurnStartOperation` 的门控做成了恒真，代价就是
                // 这里必须把 Judge 挡掉）。
                if (battleSession.ShouldShieldJudgeFrom(
                        connection.PlayerId, out string shieldHolderId, out int shieldOwed))
                {
                    Plugin.Logger.LogInfo(
                        $"[ExtraTurn] 追加回合链进行中：丢弃 {connection.PlayerId} 的 Judge" +
                        $"（{shieldHolderId} 名下还有 {shieldOwed} 格未消费的追加回合）：" +
                        "该 Judge 会让发送方在本机把对手的追加回合多跑一遍 ⇒ 换由对手的 TurnStart 驱动。");
                    return;
                }

                // Judge is a server-generated loopback operation, but the
                // native client has one receive playSeq stream per socket,
                // not one stream per logical sender. Reserve its sequence on
                // the already-established opponent -> sender bridge; using a
                // fresh sender -> sender bridge would restart at playSeq=1
                // and StockReceiveMgr would discard the packet as stale.
                // The official response also marks the loopback recipient as
                // the active player. Without this field, a second-player
                // client keeps Matched.turnState=1 and its native
                // SendTurnEnd() guard suppresses the next TurnEnd.
                JToken judgeRelayMessage = relayMessage;
                JObject judgeObject = relayMessage as JObject;
                if (judgeObject != null)
                {
                    judgeRelayMessage = judgeObject.DeepClone();
                    ((JObject)judgeRelayMessage)["turnState"] = 0;
                }
                Player opponent = FindOpponent(connection, room);
                string sequenceSource = opponent == null
                    ? connection.PlayerId
                    : opponent.PlayerId;
                RoutedMessage routed = _messageRouter.CreateServerMessage(
                    room.RoomId,
                    sequenceSource,
                    connection.PlayerId,
                    eventName,
                    judgeRelayMessage);
                if (routed != null && !routed.IsDuplicate)
                {
                    bool sent = SendRoutedMessage(connection, routed);
                    if (sent)
                        _messageRouter.MarkDelivered(room.RoomId, routed);
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 已将 Judge 回送给发送方 {connection.SessionId}; " +
                        $"sequenceSource={(opponent == null ? "self-fallback" : "opponent-stream")}, " +
                        $"sent={sent}, sourceSeq={routed.SourceSequence}, " +
                        $"deliverySeq={routed.DeliverySequence}");
                }

                // ★2026-10-12（追加回合第四版定案）：**不再向对手镜像任何 Judge**。
                //
                // 第三版曾把 Judge 镜像给对手，意图覆盖「追加回合被 grant 给对手」的场景。
                // 219851 局实测该门控被污染：接收端重放技能时，它自己的 RegisterActionManager
                // 也会产生 `exTurn` 寄存器（`NetworkSkill_extra_turn.OnSkillStart` 无条件 Add，
                // Assembly-CSharp:70325，isSelf 取本机视角 ⇒ 镜像那条 isSelf=0），并随
                // Echo/后续出站报文的 orderList 外发 ⇒ 服务端把「对手」误记成持有者
                // ⇒ 镜像 Judge 投给对手 ⇒ 对手在陈旧为真的窗口里命中
                // `NetworkBattleReceiver.Judge` 的 `ControlTurnStartPlayer()` 分支
                // （Assembly-CSharp:499312-499329），**凭空开一个不能操作的空回合**
                // （PP 回满、UI 闪现后跳回），两端回合状态失配、battleCode 分叉。
                //
                // 为什么镜像本来就不需要：
                // · 持有者=结束回合方（isSelf=1，次元超越一类）：持有者的追加回合由**他自己的
                //   loopback Judge** 触发（`TurnEnd` 回声 → `SendJudge` → `JudgeOperation →
                //   ControlTurnStartPlayer`）。219851 局本机两次追加回合均由 loopback 正确开局，
                //   镜像零贡献。
                // · 持有者=接手方（grant 类）：接手方收到 TurnEnd 后自己 `SendJudge()`
                //   （`TurnEndOperation`，Assembly-CSharp:155140），本地 Judge 分支 `IsExtraTurn`
                //   成立即开局，同样不依赖服务端镜像。
                // ⇒ 任何情况下对手都不需要这条 Judge；普通回合镜像更是纯害（905261 翻车教训）。
                //   `BattleSession` 里的欠账账本（`ExtraTurnLedger`）只用于「回声给谁」与
                //   「链上丢谁的 Judge」两个决策，不再驱动任何镜像投递。
                return;
            }

            if (string.Equals(uri, "JudgeResult", StringComparison.Ordinal))
            {
                HandleJudgeResult(connection, room, relayMessage as JObject);
                return;
            }

            if (string.Equals(uri, "Retire", StringComparison.Ordinal))
            {
                RelayToOpponent(connection, room, eventName, relayMessage, message, binary);
                if (room.State == RoomState.InGame)
                {
                    // 认输方是败者——由它推导胜者，别把败者写进 winner 槽位。
                    FinishBattleWithLoser(
                        room,
                        battleSession,
                        connection.PlayerId,
                        ResultRetireLose,
                        "retire");
                }
                return;
            }

            // 「客户端 ↔ 服务器」相位消息（连接 / 恢复 / 纯回执）：不属于双方对局流，
            // 绝不转发给对手 —— 直通会让对手误进入恢复处理，或者拿一条原生永远不会
            // 收到的载荷去跑原生解析（Echo 会崩在 MakeReceiveCardDataList 的空列表上）。
            // 服务端观测已在 RecordBattleEvent 完成，见 NonRelayedClientUris 注释。
            if (NonRelayedClientUris.Contains(uri))
            {
                if (string.Equals(uri, "Echo", StringComparison.Ordinal))
                {
                    // Echo 每条行动都会来一次，按 Warning 打会刷屏；拦截它现在是**预期行为**。
                    Plugin.LogProtocolTrace(
                        $"[SocketIO] Echo 为纯回执：服务端已消费（观测 + ack），" +
                        $"不下发给对手（来自 {connection.SessionId}）。");
                }
                else
                {
                    Plugin.Logger.LogWarning(
                        $"[SocketIO] 拦截客户端连接/恢复 URI「{uri}」" +
                        $"（来自 {connection.SessionId}）：不转发给对手。");
                }
                return;
            }

            // Route against logical room slots rather than only currently
            // open sockets. A reliable frame received while the opponent is
            // reconnecting must stay in BattleSession.pending and be flushed
            // by Reenter once that slot binds again.
            RelayToOpponent(connection, room, eventName, relayMessage, message, binary);

            // ★2026-10-13（第五版定案）/ 2026-10-16（第八版）：持有者的 TurnEnd 回声。
            //
            // 为什么必须回声：持有者（isSelf=1 那一族，次元超越一类）结束回合后，
            // **没有任何一方会给他 Judge** —— 非持有者收到他的 TurnEnd 时发出的那条 Judge
            // 现在是用来让非持有者自己接手的；而「谁结束回合谁拿追加回合」的官方链路是
            // 「服务器把 TurnEnd 回声给发送者 → 发送者 `TurnEndOperation`(155131) 里
            //  `nowReceiveUri != TurnEnd` ⇒ `SendJudge()` → 服务器 loopback 这条 Judge →
            //  `JudgeOperation`(155153) → `ControlTurnStartPlayer()` → 开出他自己的回合」。
            // 不回声的后果就是 731871 局：持有者既不发 Judge 也没人给他 Judge ⇒ 回合开始
            // 超时判负（TurnstartLose）。
            //
            // 回声**只对还欠追加回合的持有者**发（`Owed > 0`）；普通回合、链尾那次 TurnEnd
            // 都不回声 ⇒ 507821「无条件回声 → 普通回合多发一条 Judge → 多开一回合」的翻车
            // 场景不会复现（第七版 705791 局的翻车就是「时间窗门控不知道还剩几次」）。
            //
            // ⚠️ 第八版：回声**不再消费欠账**。消费点挪到「持有者自己的 TurnStart 真的发出」
            // （见 BattleSession.RecordBattleEvent 的 TurnStart 分支）——因为回声与非持有者的
            // Judge 是同一条 TurnEnd 之后的两条并发分支，而持有者的 TurnStart 要等
            // 「回声 → 他 SendJudge → loopback → 开回合动画」之后才到，中间隔一个往返：
            // 若回声即消费，k=1 时非持有者的 Judge 到达时欠账已归零 ⇒ 闸门放行 ⇒ 见 Judge 分支。
            if (string.Equals(uri, "TurnEnd", StringComparison.Ordinal) &&
                battleSession.TryGetExtraTurnEcho(connection.PlayerId, out int extraTurnOwed))
            {
                Player holderOpponent = FindOpponent(connection, room);
                string echoSequenceSource = holderOpponent == null
                    ? connection.PlayerId
                    : holderOpponent.PlayerId;
                RoutedMessage holderEcho = _messageRouter.CreateServerMessage(
                    room.RoomId,
                    echoSequenceSource,
                    connection.PlayerId,
                    eventName,
                    relayMessage is JObject echoObject ? (JToken)echoObject.DeepClone() : relayMessage);
                if (holderEcho != null && !holderEcho.IsDuplicate)
                {
                    bool echoSent = SendRoutedMessage(connection, holderEcho);
                    if (echoSent)
                    {
                        _messageRouter.MarkDelivered(room.RoomId, holderEcho);
                        Plugin.Logger.LogInfo(
                            $"[ExtraTurn] 持有者 {connection.PlayerId} 的 TurnEnd 已回声" +
                            $"（sequenceSource={(holderOpponent == null ? "self-fallback" : "opponent-stream")}, " +
                            $"sent={echoSent}, 剩余欠账={extraTurnOwed}，本次不消费）" +
                            "⇒ 预期其客户端 case TurnEnd 自发 Judge 开下一格追加回合");
                    }
                }
            }

            // ⚠️ 2026-10-12 实测教训（第五版已修正结论）：**普通回合**不要把 `TurnEnd`
            // 回送给发送方；**持有者**的 TurnEnd 回声见上方第五版代码块 —— 官方语义里
            // 回声正是追加回合 Judge 的触发器，翻车的根源是「无条件回声」让普通回合
            // 也多发 Judge，而不是回声本身。
            //
            // 游戏 `NetworkBattleReceiver` 的 `TurnEnd` 分支本来写的是：
            //     if (!_isPlayerSend)                                   flag2 = true;  // 对手结束回合 ⇒ 我发 Judge
            //     else if (BattlePlayer.IsExtraTurn && !disconnect)     flag2 = true;  // 我结束回合且我有追加回合 ⇒ 我也发 Judge
            // 看上去「回送 ⇒ 追加回合的发起端会自己 SendJudge」，但实测**回送会把整局打坏**：
            // `_isPlayerSend = isOwner(报文 vid)` 只在 `StockDataPlayer`（补帧）里赋值，而正常接收路径
            // `RealTimeNetworkAgent.PlayReceiveData` 调 `ReceivedMessage(...)` 时 `isPlayer` 用的是**默认值 false**
            // （170683/170825）⇒ 发送方收到自己的 TurnEnd 回送后 `_isPlayerSend` 仍是 false
            // ⇒ 走 `!IsPlayerSend` 那一支 ⇒ **在没有任何追加回合的普通回合也发一条多余的 Judge**
            // ⇒ 该 Judge 走 `IsBeforePlayerTurn`（已被错当成「敌方回合结束」而置 true）
            // ⇒ `ControlTurnStartPlayer()` 多开一个回合 ⇒ 两端回合状态错位。
            // 实测指纹（507821）：第一个回合边界就 `reason=turn-end-timeout`，且
            // 日志里出现「已回送 TurnEnd」+ **两条** Judge，紧接着一端多打了一个 TurnStart。
            //
            // 正确做法见 `Server/Room/ExtraTurnBridge.cs` 的 `NetworkBattleSender.SendTurnEnd` 补丁：
            // 由发送方**自己**在 `BattlePlayer.IsExtraTurn` 成立时补发 Judge，天然自门控（没有追加回合就什么都不做）。
            //
            // （官方服务器确实会回送 TurnEnd，但它同时会在报文里盖 `vid`，让发送方的 `_isPlayerSend` 为真；
            //   本模组没有 `vid` 这个字段的来源，所以改用上面的自门控补丁。）

            // RoomBase waits for the server's RoomReady URI before it starts
            // Matching_Room and emits InitRoomBattle. Both clients must have
            // sent SetupComplete before this one-shot transition is broadcast.
            if (uri == "SetupComplete")
                TryBroadcastRoomReady(room);

            if (uri == "RoomCreate" || uri == "RoomEntry")
            {
                JObject result = new JObject
                {
                    ["uri"] = uri,
                    ["resultCode"] = 1,
                    ["isSelf"] = 1,
                    ["viewerId"] = FindPlayer(room, connection.PlayerId)?.ViewerId ?? 0
                };
                connection.SendBinaryEvent("synchronize", SocketIoPayloadCodec.Encode(result));

                if (uri == "RoomEntry")
                {
                    // Send the host snapshot only after the sender has
                    // received its own RoomEntry result. At this point the
                    // stock client has switched from OnReceiveFast to its
                    // normal room receiver, so the snapshot is not dropped.
                    SendOpponentSnapshot(connection, room);
                }
            }

            // The stock room controller waits for a node result event before
            // it starts CloseRoomTask/LeaveRoomTask. A Socket.IO ACK alone is
            // not sufficient because PlayerControllerForOpponent handles
            // these room URIs through the normal synchronize event path.
            if (uri == "Release" || uri == "Leave" || uri == "ForceRelease")
            {
                JObject result = new JObject
                {
                    ["uri"] = uri,
                    ["resultCode"] = 1,
                    ["isSelf"] = 1,
                    ["viewerId"] = FindPlayer(room, connection.PlayerId)?.ViewerId ?? 0
                };
                connection.SendBinaryEvent("synchronize", SocketIoPayloadCodec.Encode(result));
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 已向 {connection.SessionId} 发送 {uri} 成功结果");

                if (room.State == RoomState.InGame)
                {
                    // 退出房间的一方判负。
                    FinishBattleWithLoser(
                        room,
                        battleSession,
                        connection.PlayerId,
                        ResultRetireLose,
                        "room-exit");
                }
            }
        }

        internal void OnSocketClosed(SocketIoConnection connection, string reason)
        {
            if (connection == null)
                return;

            lock (_connectionLock)
                _connections.Remove(connection.SessionId);

            if (connection.SupersededByReconnect)
            {
                // 这个 socket 是被重连顶掉的：玩家没走，只是换了条连接。
                // 不要标记断线、也不要把对局按掉线结算（否则重连会莫名其妙判负）。
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 客户端 {connection.SessionId} 已关闭 ({reason}) 但已被重连顶替; " +
                    "保留玩家槽位与进行中的对局不变。");
                return;
            }

            GameRoom room = _rooms.GetRoom(connection.BattleId);
            if (room != null && !string.IsNullOrEmpty(connection.PlayerId))
            {
                // 这个槽位已经有"新的、还活着的"连接时，说明玩家只是换了条连接
                // （旧 socket 哑掉后被重连顶掉，或者被看门狗回收）。
                // 这时绝不能按掉线处理：会把正在进行的对局按 disconnect 结算掉。
                SocketIoConnection replacement = FindActiveConnection(connection.BattleId, connection.PlayerId);
                if (replacement != null && replacement != connection)
                {
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 客户端 {connection.SessionId} 已关闭 ({reason}) 但 {connection.PlayerId} " +
                        $"已在新连接上 ({replacement.SessionId})，对局继续进行。");
                    return;
                }

                // Keep the logical slot, profile and battle-session history
                // alive so the native agent can reconnect and receive pending
                // frames. Explicit room shutdown is handled separately by
                // the room/task lifecycle; a transport close alone is not a
                // logical leave.
                room.MarkPlayerDisconnected(connection.PlayerId);
                // 撤销这个玩家的 RoomReady「已发送」标记：真断线（非顶替）后
                // 重绑要能重新补发，否则重连端永远拿不到 RoomReady、卡在准备
                // 界面（按连接去重的标记必须随连接生灭）。
                lock (_connectionLock)
                    _roomReadySentTo.Remove(room.RoomId + "/" + connection.PlayerId);
                foreach (SocketIoConnection peer in GetRoomPeers(connection))
                    peer.SendEvent("opponent_lost");

                if (_running && room.State == RoomState.InGame)
                {
                    // 战斗中关闭 socket ≠ 立刻判负：客户端重连前会先关旧连接，
                    // 立即结算会把 1~2 秒的闪断判成丢球（重连回来只剩"你输了"）。
                    // 登记宽限期，由看门狗到期后按当时的活跃连接决定是否判负。
                    lock (_connectionLock)
                        _disconnectGrace[room.RoomId + "/" + connection.PlayerId] = DateTime.UtcNow;
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 战斗中连接关闭（{reason}）：{connection.PlayerId} 进入 " +
                        $"{DisconnectGraceSeconds:F0}s 重连宽限期，到期无活跃连接才按断线结算。");
                }
            }

            Plugin.Logger.LogInfo($"[SocketIO] 客户端已断开：{connection.SessionId} ({reason})");

            if (room != null && room.State != RoomState.Finished)
                BroadcastAliveStatus(room, connection);
        }

        /// <summary>
        /// 房间已经 Finished 时，把"这个玩家自己那一条"终局结果补发给他。
        ///
        /// `SendBattleFinishToPlayer` 只在结算那一刻发一次；如果那一瞬间这个玩家的
        /// socket 正好是断的（日志里的 `sent=False`），消息就永远发不出去了 ——
        /// 因为重连路径上的补发被 `room.State != RoomState.Finished` 挡住了。
        /// 客户端于是卡在"等结算"的状态里反复重连。
        /// </summary>
        private void ResendFinishedResultIfNeeded(SocketIoConnection connection, GameRoom room)
        {
            if (connection == null || room == null || room.State != RoomState.Finished)
                return;
            if (string.IsNullOrEmpty(connection.PlayerId))
                return;

            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            if (session == null ||
                !session.TryGetOutcome(
                    out string winner,
                    out int winnerResult,
                    out string loser,
                    out int loserResult))
            {
                return;
            }

            if (string.Equals(connection.PlayerId, winner, StringComparison.Ordinal))
            {
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 补发已结束的对局结果给 {connection.PlayerId} " +
                    $"(winner, result={winnerResult})，因为对局结束时它没有收到。");
                SendBattleFinishToPlayer(session, room, winner, loser, winnerResult);
            }
            else if (string.Equals(connection.PlayerId, loser, StringComparison.Ordinal))
            {
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 补发已结束的对局结果给 {connection.PlayerId} " +
                    $"(loser, result={loserResult})，因为对局结束时它没有收到。");
                SendBattleFinishToPlayer(session, room, loser, winner, loserResult);
            }
        }

        private void HandleAlivePacket(SocketIoConnection connection, byte[] binary, int? packetId)
        {
            if (!SocketIoPayloadCodec.TryDecode(binary, out JToken message, out _, out string uri) ||
                !string.Equals(uri, "Gungnir", StringComparison.Ordinal))
            {
                Plugin.Logger.LogWarning($"[SocketIO] 来自 {connection.SessionId} 的 alive 载荷无效");
                if (packetId.HasValue)
                    connection.SendAck(packetId.Value, new { result = 1 }, true);
                return;
            }

            GameRoom room = _rooms.GetRoom(connection.BattleId);
            if (packetId.HasValue)
                connection.SendAck(packetId.Value, new { result = 1 }, true);
            if (room == null)
                return;

            JObject selfResponse = CreateAliveResponse(connection, room);
            connection.SendBinaryEvent("alive", SocketIoPayloadCodec.Encode(selfResponse));

            foreach (SocketIoConnection peer in GetRoomPeers(connection))
            {
                JObject peerResponse = CreateAliveResponse(peer, room);
                peer.SendBinaryEvent("alive", SocketIoPayloadCodec.Encode(peerResponse));
            }
        }

        private void BroadcastAliveStatus(GameRoom room, SocketIoConnection disconnected)
        {
            foreach (SocketIoConnection peer in GetRoomPeers(disconnected))
            {
                JObject response = CreateAliveResponse(peer, room);
                peer.SendBinaryEvent("alive", SocketIoPayloadCodec.Encode(response));
            }
        }

        private void HandleJudgeResult(
            SocketIoConnection connection,
            GameRoom room,
            JObject message)
        {
            if (connection == null || room == null ||
                (room.State != RoomState.InGame && room.State != RoomState.Finished))
                return;

            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            if (session == null)
                return;

            if (session.TryGetOutcome(
                    out string existingWinner,
                    out int existingWinnerResult,
                    out string existingLoser,
                    out int existingLoserResult))
            {
                // A client may retry JudgeResult after a lost response. The
                // outcome is immutable; resend only that player's result
                // without creating a second finish event for the peer.
                if (string.Equals(connection.PlayerId, existingWinner, StringComparison.Ordinal))
                {
                    SendBattleFinishToPlayer(
                        session,
                        room,
                        existingWinner,
                        existingLoser,
                        existingWinnerResult);
                }
                else if (string.Equals(connection.PlayerId, existingLoser, StringComparison.Ordinal))
                {
                    SendBattleFinishToPlayer(
                        session,
                        room,
                        existingLoser,
                        existingWinner,
                        existingLoserResult);
                }
                return;
            }

            int status = -1;
            TryGetInt(message?["log"], out status);

            // A custom/native client may include the computed result in the
            // request. Trust it when it is one of the stock terminal codes.
            if (TryGetInt(message?["result"], out int reportedResult) &&
                IsTerminalResult(reportedResult))
            {
                // 断线类结果同样不能盲信：客户端可能比对端的重连慢半拍（见
                // ShouldIgnoreOpponentDisconnectClaim / ShouldIgnoreSelfDisconnectClaim）。
                if (reportedResult == ResultDisconnectWin || reportedResult == ResultDisconnectLose)
                {
                    bool ignored = IsWinResult(reportedResult)
                        ? ShouldIgnoreOpponentDisconnectClaim(room, FindOpponent(connection, room)?.PlayerId)
                        : ShouldIgnoreSelfDisconnectClaim(room, connection.PlayerId);
                    if (ignored)
                    {
                        Plugin.Logger.LogWarning(
                            $"[SocketIO] 忽略 {connection.SessionId} 上报的断线结果 {reportedResult}：" +
                            $"被指控方仍有活跃连接或刚重连回来（房间 {room.RoomId}）。");
                        return;
                    }
                }

                if (IsWinResult(reportedResult))
                {
                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        reportedResult,
                        OppositeResult(reportedResult),
                        "client-result");
                }
                else
                {
                    FinishBattle(
                        room,
                        session,
                        FindOpponent(connection, room)?.PlayerId,
                        OppositeResult(reportedResult),
                        reportedResult,
                        "client-result");
                }
                return;
            }

            switch (status)
            {
                case 300: // OppoDisconnectVictory
                    // 指控的是对手：对手其实还连着（或刚重连回来）就不能采信，
                    // 否则掉线方的重连白费、对局瞬间判负。见 ShouldIgnoreOpponentDisconnectClaim / ShouldIgnoreSelfDisconnectClaim。
                    if (ShouldIgnoreOpponentDisconnectClaim(room, FindOpponent(connection, room)?.PlayerId))
                    {
                        Plugin.Logger.LogWarning(
                            $"[SocketIO] 忽略 {connection.SessionId} 上报的「对手掉线」(300)：" +
                            $"对手当前仍有活跃连接或刚重连回来（房间 {room.RoomId}）。" +
                            "掉线与否由服务端在重连宽限期满后自行结算。");
                        return;
                    }

                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultDisconnectWin,
                        ResultDisconnectLose,
                        "disconnect-result");
                    return;
                case 301: // DisconnectLose
                    if (ShouldIgnoreSelfDisconnectClaim(room, connection.PlayerId))
                    {
                        Plugin.Logger.LogWarning(
                            $"[SocketIO] 忽略 {connection.SessionId} 上报的「自己掉线认负」(301)：" +
                            $"该玩家刚重连回来（房间 {room.RoomId}），此上报已过期。");
                        return;
                    }

                    FinishBattle(
                        room,
                        session,
                        FindOpponent(connection, room)?.PlayerId,
                        ResultDisconnectWin,
                        ResultDisconnectLose,
                        "disconnect-result");
                    return;
                case 400: // OpponentNotTurnStartVictory
                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultTurnstartWin,
                        ResultTurnstartLose,
                        "turn-start-timeout");
                    return;
                case 401: // TurnStartLose
                    FinishBattle(
                        room,
                        session,
                        FindOpponent(connection, room)?.PlayerId,
                        ResultTurnstartWin,
                        ResultTurnstartLose,
                        "turn-start-timeout");
                    return;
                case 500: // OpponentNotTurnEndVictory
                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultTurnendWin,
                        ResultTurnendLose,
                        "turn-end-timeout");
                    return;
                case 501: // TurnEndLose
                    FinishBattle(
                        room,
                        session,
                        FindOpponent(connection, room)?.PlayerId,
                        ResultTurnendWin,
                        ResultTurnendLose,
                        "turn-end-timeout");
                    return;
                case 600: // OppoNotMulliganVictory
                {
                    // 指控的是「对手在换牌阶段没有任何动作」。这条判据在客户端上由
                    // `NotMulliganEndToJudgeChecker` + 自方存活计时驱动，而那个计时**只由
                    // 主线程上的 OnAck / NetworkStatus.OnAlive 刷新** —— 慢主机（典型是
                    // 虚拟机）一次战斗场景加载就能把它拖成"游戏内超时"，于是对手明明交了
                    // 换牌、只是数据还没到，也会被上报成"没换牌"（2026-10-16 21:58 局：
                    // 客机 15 秒才提交 Swap，房主的 5 秒窗口早就过了）。
                    //
                    // 官方服务器不会凭一方的本地计时判负，所以判据收回服务端：对手仍有
                    // 活跃连接（或正在重连宽限期内）⇒ 这条指控就是过期的，挂起交给服务端
                    // 时钟兜底（见 SweepMulliganClaims）；真掉线由既有的重连宽限期结算。
                    Player accused = FindOpponent(connection, room);
                    if (accused != null && ShouldIgnoreOpponentDisconnectClaim(room, accused.PlayerId))
                    {
                        ArmMulliganClaim(room, connection.PlayerId, accused.PlayerId);
                        return;
                    }

                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultFirstcardWin,
                        ResultFirstcardLose,
                        "mulligan-timeout");
                    return;
                }
                case 601: // MulliganLose
                    FinishBattle(
                        room,
                        session,
                        FindOpponent(connection, room)?.PlayerId,
                        ResultFirstcardWin,
                        ResultFirstcardLose,
                        "mulligan-timeout");
                    return;
                case 800: // ReceiveRetire: receiver is the winner
                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultRetireWin,
                        ResultRetireLose,
                        "retire-result");
                    return;
                case 900: // ReceiveConsistencyLose
                case 901: // Invalid
                    FinishBattle(
                        room,
                        session,
                        connection.PlayerId,
                        ResultNoContest,
                        ResultNoContest,
                        "no-contest");
                    return;
                case 100: // BattleFinishToJudge
                case 110: // RecoveryBattleFinishToJudge
                    session.ResolveLikelyOutcome(
                        connection.PlayerId,
                        out string winner,
                        out int winnerResult,
                        out int loserResult);
                    FinishBattle(
                        room,
                        session,
                        winner,
                        winnerResult,
                        loserResult,
                        "normal-judge");
                    return;
                default:
                    // RetrySend and diagnostic judge statuses are requests to
                    // continue the native protocol, not terminal outcomes.
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 忽略来自 " +
                        $"{connection.SessionId} 的非终局 JudgeResult：status={status}");
                    return;
            }
        }

        /// <summary>
        /// 按「谁输了」结算：胜者槽位与胜者结果码由这里统一推导。
        ///
        /// 起因：Retire / 退出房间 / 断线宽限期到点 / 停服 这四条路径手里拿到的
        /// 都是**败者**（认输方、离房方、掉线方、被停服判负的一方）。直接调
        /// <see cref="FinishBattle"/> 会把败者塞进 winnerPlayerId 槽位、把 Lose 码
        /// 塞进 winnerResult —— 两端的**投递内容其实是对的**（各自收到的结果码
        /// 正确），但 <c>BattleSession</c> 记下的 outcome 与日志里的 winner/loser
        /// 整体反了，排查时会误判谁赢了（2026-10-16 房间 774074 实测到这一点）。
        ///
        /// 统一从败者推导，语义自洽，且投递内容一字不变。
        /// </summary>
        private void FinishBattleWithLoser(
            GameRoom room,
            BattleSession session,
            string loserPlayerId,
            int loserResult,
            string reason)
        {
            if (room == null || session == null || string.IsNullOrEmpty(loserPlayerId))
                return;

            string winnerPlayerId = session.GetOpponentPlayerId(loserPlayerId);
            if (string.IsNullOrEmpty(winnerPlayerId))
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 房间 {room.RoomId} 结算时找不到 {loserPlayerId} 的对手，"
                    + $"按无结果处理（reason={reason}）。");
                return;
            }

            FinishBattle(
                room,
                session,
                winnerPlayerId,
                OppositeResult(loserResult),
                loserResult,
                reason);
        }

        private void FinishBattle(
            GameRoom room,
            BattleSession session,
            string winnerPlayerId,
            int winnerResult,
            int loserResult,
            string reason)
        {
            if (room == null || session == null || string.IsNullOrEmpty(winnerPlayerId))
                return;

            if (!session.TryRecordOutcome(
                    winnerPlayerId,
                    winnerResult,
                    loserResult))
            {
                return;
            }

            if (!session.TryGetOutcome(
                    out string recordedWinner,
                    out int recordedWinnerResult,
                    out string recordedLoser,
                    out int recordedLoserResult))
            {
                return;
            }

            room.ChangeState(RoomState.Finished);
            SendBattleFinish(
                session,
                room,
                recordedWinner,
                recordedWinnerResult,
                recordedLoser,
                recordedLoserResult);
            Plugin.Logger.LogInfo(
                $"[SocketIO] 房间 {room.RoomId} 对局结束：" +
                $"winner={recordedWinner}, loser={recordedLoser}, reason={reason}");
        }

        private void FinishBattlesForServerStop()
        {
            if (!_running)
                return;

            foreach (GameRoom room in _rooms.GetAllRooms())
            {
                if (room == null || room.State != RoomState.InGame)
                    continue;

                Player host = null;
                foreach (Player player in room.GetPlayers())
                {
                    if (player != null && player.IsHost)
                    {
                        host = player;
                        break;
                    }
                }

                if (host == null)
                    continue;

                // 停服时房主判负（原生语义）。
                FinishBattleWithLoser(
                    room,
                    _messageRouter.GetOrCreate(room.RoomId),
                    host.PlayerId,
                    ResultRetireLose,
                    "server-stop");
            }
        }

        private void SendBattleFinish(
            BattleSession session,
            GameRoom room,
            string winnerPlayerId,
            int winnerResult,
            string loserPlayerId,
            int loserResult)
        {
            SendBattleFinishToPlayer(
                session,
                room,
                winnerPlayerId,
                loserPlayerId,
                winnerResult);
            SendBattleFinishToPlayer(
                session,
                room,
                loserPlayerId,
                winnerPlayerId,
                loserResult);
        }

        private void SendBattleFinishToPlayer(
            BattleSession session,
            GameRoom room,
            string targetPlayerId,
            string sourcePlayerId,
            int result)
        {
            if (session == null || room == null ||
                string.IsNullOrEmpty(targetPlayerId) || string.IsNullOrEmpty(sourcePlayerId))
                return;

            Player source = FindPlayer(room, sourcePlayerId);
            JObject payload = new JObject
            {
                ["uri"] = "BattleFinish",
                ["bid"] = room.RoomId,
                ["result"] = result,
                ["viewerId"] = source?.ViewerId ?? 0,
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            RoutedMessage routed = _messageRouter.CreateServerMessage(
                room.RoomId,
                sourcePlayerId,
                targetPlayerId,
                "msg",
                payload);
            SocketIoConnection target = FindActiveConnection(room.RoomId, targetPlayerId);
            bool sent = routed != null && target != null && SendRoutedMessage(target, routed);
            if (sent)
                _messageRouter.MarkDelivered(room.RoomId, routed);

            Plugin.LogProtocolTrace(
                $"[SocketIO] OUT BattleFinish 发往 {targetPlayerId}: " +
                $"result={result}, sent={sent}, " +
                $"playSeq={(routed == null ? 0 : routed.DeliverySequence)}");
        }

        private void RelayToOpponent(
            SocketIoConnection connection,
            GameRoom room,
            string eventName,
            JToken relayMessage,
            JToken originalMessage,
            byte[] binary)
        {
            if (connection == null || room == null)
                return;

            byte[] payload = relayMessage == null || relayMessage == originalMessage
                ? binary
                : SocketIoPayloadCodec.Encode(relayMessage);
            foreach (Player targetPlayer in room.GetPlayers())
            {
                if (targetPlayer == null ||
                    string.Equals(targetPlayer.PlayerId, connection.PlayerId, StringComparison.Ordinal))
                    continue;

                RoutedMessage routed = _messageRouter.Accept(
                    room.RoomId,
                    connection.PlayerId,
                    targetPlayer.PlayerId,
                    eventName,
                    relayMessage,
                    payload);
                if (routed == null || routed.IsDuplicate)
                    continue;

                SocketIoConnection peer = FindActiveConnection(
                    connection.BattleId,
                    targetPlayer.PlayerId);
                // A connected peer may still be in the previous battle or
                // initializing its new agent. Keep the new lobby stream queued.
                bool sent = peer != null &&
                    !IsPendingRoomReentry(room.RoomId, targetPlayer.PlayerId) &&
                    SendRoutedMessage(peer, routed);
                if (sent && routed.HasSequence)
                {
                    _messageRouter.MarkDelivered(
                        room.RoomId,
                        connection.PlayerId,
                        targetPlayer.PlayerId,
                        eventName,
                        routed.SourceSequence);
                }
            }
        }

        private static bool IsTerminalResult(int result)
        {
            return result == ResultLifeWin || result == ResultLifeLose ||
                   result == ResultDeckoutWin || result == ResultDeckoutLose ||
                   result == ResultRetireWin || result == ResultRetireLose ||
                   result == ResultSpecialWin || result == ResultSpecialLose ||
                   result == ResultDisconnectWin || result == ResultDisconnectLose ||
                   result == ResultFirstcardWin || result == ResultFirstcardLose ||
                   result == ResultTurnendWin || result == ResultTurnendLose ||
                   result == ResultTurnstartWin || result == ResultTurnstartLose ||
                   result == ResultNoContest;
        }

        private static bool IsWinResult(int result)
        {
            return result == ResultLifeWin || result == ResultDeckoutWin ||
                   result == ResultRetireWin || result == ResultSpecialWin ||
                   result == ResultDisconnectWin ||
                   result == ResultFirstcardWin || result == ResultTurnendWin ||
                   result == ResultTurnstartWin;
        }

        private static int OppositeResult(int result)
        {
            switch (result)
            {
                case ResultLifeWin: return ResultLifeLose;
                case ResultLifeLose: return ResultLifeWin;
                case ResultDeckoutWin: return ResultDeckoutLose;
                case ResultDeckoutLose: return ResultDeckoutWin;
                case ResultRetireWin: return ResultRetireLose;
                case ResultRetireLose: return ResultRetireWin;
                case ResultSpecialWin: return ResultSpecialLose;
                case ResultSpecialLose: return ResultSpecialWin;
                case ResultDisconnectWin: return ResultDisconnectLose;
                case ResultDisconnectLose: return ResultDisconnectWin;
                case ResultFirstcardWin: return ResultFirstcardLose;
                case ResultFirstcardLose: return ResultFirstcardWin;
                case ResultTurnendWin: return ResultTurnendLose;
                case ResultTurnendLose: return ResultTurnendWin;
                case ResultTurnstartWin: return ResultTurnstartLose;
                case ResultTurnstartLose: return ResultTurnstartWin;
                default: return ResultNoContest;
            }
        }

        private void PrepareRoomForRematch(GameRoom room)
        {
            // Both clients send Reenter, possibly concurrently. Only the first
            // normal return after a terminal result creates the next session.
            lock (room)
            {
                if (room.State != RoomState.Finished)
                    return;

                var pendingReentries = new HashSet<string>(StringComparer.Ordinal);
                foreach (Player player in room.GetPlayers())
                {
                    room.SetPlayerReady(player.PlayerId, false);
                    pendingReentries.Add(player.PlayerId);
                }
                lock (_connectionLock)
                {
                    foreach (string sentTo in _roomReadySentTo.Where(k =>
                        k.StartsWith(room.RoomId + "/", StringComparison.Ordinal)).ToList())
                    {
                        _roomReadySentTo.Remove(sentTo);
                    }

                    _pendingRoomReentries[room.RoomId] = pendingReentries;
                }

                // Discard old pubSeq history and all per-battle state together,
                // before accepting Reenter into the new lobby's message stream.
                _messageRouter.Remove(room.RoomId);
                _messageRouter.GetOrCreate(room.RoomId);
                room.ChangeState(RoomState.Waiting);
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 房间 {room.RoomId} 已重置以备再战：" +
                    "新的战斗会话、就绪状态与序列历史已清空");
            }
        }

        private bool IsPendingRoomReentry(string roomId, string playerId)
        {
            lock (_connectionLock)
                return _pendingRoomReentries.TryGetValue(roomId, out HashSet<string> pending) &&
                    pending.Contains(playerId);
        }

        private bool TryHandleRematchReentry(
            SocketIoConnection connection,
            GameRoom room,
            string eventName,
            JToken message,
            byte[] binary)
        {
            Player player = FindPlayer(room, connection.PlayerId);
            if (player == null)
                return false;

            bool firstReturn;
            lock (_connectionLock)
            {
                if (!_pendingRoomReentries.TryGetValue(room.RoomId, out HashSet<string> pending))
                    return false;
                firstReturn = pending.Remove(player.PlayerId);
            }

            // Reenter is acknowledged to the sender, but the native opponent
            // controller restores membership only for RoomEntry. Retain pubSeq
            // for deduplication and let the existing bridge assign playSeq so
            // initialization gates defer consumption instead of losing the entry.
            JObject entry = CreateRoomEntryWithProfile(message, player);
            connection.LastRoomEntry = entry.DeepClone();
            RelayToOpponent(connection, room, eventName, entry, message, binary);
            if (firstReturn)
                SendRematchPlayerState(connection, room, player);
            FlushPendingMessages(connection, room);

            if (firstReturn)
            {
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 房间 {room.RoomId} 再战重入，来自 " +
                    $"{(connection.IsHost ? "host" : "guest")}: " +
                    "已向对手转发带序号的 RoomEntry 与就绪状态，并释放挂起的大厅消息");
            }
            return true;
        }

        private void SendRematchPlayerState(SocketIoConnection connection, GameRoom room, Player player)
        {
            Player opponent = FindOpponent(connection, room);
            if (opponent == null)
                return;

            // A normal guest does not refresh its UI on the opponent's RoomEntry.
            // Follow the profile with the actual lobby readiness: the native
            // readiness handler updates both roles' displays without a UI patch.
            JObject state = new JObject
            {
                ["uri"] = player.IsReady ? "SetupComplete" : "SetupCancel",
                ["isSelf"] = 0,
                ["viewerId"] = player.ViewerId
            };
            RoutedMessage routed = _messageRouter.CreateServerMessage(
                room.RoomId,
                player.PlayerId,
                opponent.PlayerId,
                "msg",
                state);
            SocketIoConnection target = FindActiveConnection(room.RoomId, opponent.PlayerId);
            if (routed != null && target != null &&
                !IsPendingRoomReentry(room.RoomId, opponent.PlayerId) &&
                SendRoutedMessage(target, routed))
            {
                _messageRouter.MarkDelivered(room.RoomId, routed);
            }
        }

        private void TryBroadcastRoomReady(GameRoom room)
        {
            if (room == null || !room.AreAllPlayersReady())
                return;

            var targets = new List<SocketIoConnection>();
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (IsLiveBinding(connection) &&
                        string.Equals(connection.BattleId, room.RoomId, StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(connection.PlayerId) &&
                        _roomReadySentTo.Add(room.RoomId + "/" + connection.PlayerId))
                    {
                        targets.Add(connection);
                    }
                }
            }

            if (targets.Count == 0)
                return;

            // RoomReady 必须与对手快照同样走带 playSeq 的序列号路由：原版客户端
            // 对无序列号的 synchronize 只做一次即时派发，接收器未就绪时直接丢失，
            // 而这条消息丢了没有任何补救路径（双方从此停在准备界面互相干等）。
            // 每个目标单独经"对手→本人"桥分配连续 playSeq，客户端会先缓冲、
            // 接收器就绪后按序补放。
            int delivered = 0;
            foreach (SocketIoConnection target in targets)
            {
                Player opponent = FindOpponent(target, room);
                if (opponent == null)
                    continue;
                RoutedMessage routed = _messageRouter.CreateServerMessage(
                    room.RoomId,
                    opponent.PlayerId,
                    target.PlayerId,
                    "msg",
                    new JObject { ["uri"] = "RoomReady" });
                if (routed == null)
                    continue;
                if (SendRoutedMessage(target, routed))
                {
                    _messageRouter.MarkDelivered(room.RoomId, routed);
                    delivered++;
                }
            }

            Plugin.Logger.LogInfo(
                $"[SocketIO] 房间 {room.RoomId} 所有玩家已就绪; " +
                $"已向 {delivered}/{targets.Count} 个客户端投递 RoomReady（序列号通道）");
        }

        private void HandleInitRoomBattle(
            SocketIoConnection connection,
            GameRoom room,
            JToken message,
            byte[] binary)
        {
            Player player = FindPlayer(room, connection.PlayerId);
            if (player == null)
                return;

            PlayerDeck deck;
            string error;
            JObject snapshot = (message as JObject)?["shadowbusDeck"] as JObject;
            if (snapshot != null)
            {
                if (!TryParseDeckSnapshot(snapshot, out deck, out error))
                {
                    Plugin.Logger.LogError(
                        $"[SocketIO] 拒绝来自 {connection.SessionId} 的 InitRoomBattle：{error}");
                    return;
                }

                // 2026-10-10 新增：记录**服务端实际收到**的卡组张数。
                // 事故背景：回放实测发现有一侧 `已发放 …卡组` 只有 17 张（标准 40），
                // 而 `CardIdentityRegistry.Seed` 的「索引→身份」表长度 = 卡组长度 ⇒
                // 索引 18..40 身份未知 ⇒ 该侧暗置卡揭示失败。
                // 本行 + `CaptureLocalBattleDeck` 的「卡组来源」+ `已发放 …卡组`
                // 三处对照，即可在**主机侧**判定截断发生在「客机上报 → 服务端解析」
                // 还是「服务端存储 → 下发」。
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 收到 {connection.SessionId} 的卡组快照：" +
                    $"cards={deck.CardIds?.Length ?? 0}, class={deck.ClanId}");
                if ((deck.CardIds?.Length ?? 0) < 30)
                {
                    // 同 OnlineRuntime：自定义格式允许少于 40 张，那种情况下索引表
                    // 1..N 是完整的；只有「上报长度 < 客户端实际持有」才是真截断。
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 客户端上报的卡组张数非标准：" +
                        $"{deck.CardIds?.Length ?? 0} 张（标准 40，自定义格式可忽略）。");
                }
            }
            else
            {
                // A native reconnect may resend the matching frame without
                // the optional client snapshot. Reuse the accepted deck when
                // this logical slot has already initialized; a first frame
                // without a snapshot is still rejected below.
                BattleSession previousSession = _messageRouter.GetSession(room.RoomId);
                if (previousSession == null ||
                    !previousSession.TryGetInitRoomBattle(
                        connection.PlayerId,
                        out deck,
                        out _))
                {
                    Plugin.Logger.LogError(
                        $"[SocketIO] 来自 {connection.SessionId} 的 InitRoomBattle 没有卡组快照");
                    return;
                }
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 来自 {connection.SessionId} 的 InitRoomBattle 重试 " +
                    "没有卡组快照; 复用上一次的卡组");
            }

            player.Deck = deck;

            Player opponent = FindOpponent(connection, room);
            if (opponent == null)
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 InitRoomBattle 没有对手槽位");
                return;
            }

            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            RoutedMessage reservation = _messageRouter.Accept(
                room.RoomId,
                connection.PlayerId,
                opponent.PlayerId,
                "msg",
                message,
                binary);
            if (reservation != null && reservation.HasSequence)
            {
                _messageRouter.MarkDelivered(
                    room.RoomId,
                    connection.PlayerId,
                    opponent.PlayerId,
                    "msg",
                    reservation.SourceSequence);
            }
            if (reservation == null || reservation.DeliverySequence <= 0)
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 InitRoomBattle 没有可用的 pubSeq");
                return;
            }
            if (!session.RecordInitRoomBattle(
                connection.PlayerId,
                deck,
                reservation?.DeliverySequence ?? 0))
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 InitRoomBattle 无法记录");
                return;
            }
            Plugin.Logger.LogInfo(
                $"[SocketIO] 已接受来自 {connection.SessionId} 的 InitRoomBattle：" +
                $"cards={deck.CardIds.Length}, deliverySeq={reservation?.DeliverySequence ?? 0}");

            // 开战终检抽成 TryStartRoomBattle：除了这里（收到某一方的 InitRoomBattle），
            // 客机指纹表迟到时（HandleFingerprintReport）与看门狗都会再跑一次，
            // 保证「客机先交 InitRoomBattle、指纹表后到」也能自动开战，而不是永久干等。
            TryStartRoomBattle(room);
        }

        /// <summary>
        /// 开战终检 + 启动对局。可从三处调用，幂等（<c>TryBeginMatched</c> 内有
        /// <c>_matchedSent</c> 守卫，重复调用只会安全返回 false）：
        ///   · HandleInitRoomBattle —— 收到某一方的 InitRoomBattle；
        ///   · HandleFingerprintReport —— 客机指纹表迟到，而双方 InitRoomBattle 其实都已到；
        ///   · ResumeStuckRoomPrep —— 看门狗每 2 秒兜底重试。
        ///
        /// 不满足开战条件时**不再静默**：通过 <see cref="WarnPrepGateStalled"/> 记录并
        /// 打告警（写明缺的是哪一侧），让「开不了战」在日志里可见、可诊断。
        /// </summary>
        private void TryStartRoomBattle(GameRoom room)
        {
            if (room == null)
                return;

            // 只在「等待开战」阶段动作。房间进入 Preparing（已发 Matched）/InGame/
            // Finished 之后，迟到的 InitRoomBattle 或 /sbfp 都不该再触发终检与告警。
            if (room.State != RoomState.Waiting)
                return;

            BattleSession session = _messageRouter.GetSession(room.RoomId);
            if (session == null)
                return;

            Player host = null;
            Player guest = null;
            foreach (Player candidate in room.GetPlayers())
            {
                if (candidate.IsHost)
                    host = candidate;
                else
                    guest = candidate;
            }
            if (host == null || guest == null)
                return;

            bool hostInit = session.HasInitRoomBattle(host.PlayerId);
            bool guestInit = session.HasInitRoomBattle(guest.PlayerId);
            if (!hostInit || !guestInit)
            {
                // 双方都还没交 InitRoomBattle = 都还在选卡组，属正常流程，不告警；
                // 一旦有一方交了、另一方迟迟不交，才是真正的卡住。
                if (hostInit || guestInit)
                {
                    WarnPrepGateStalled(room,
                        $"等待 InitRoomBattle：房主={(hostInit ? "已到" : "未到")}，" +
                        $"客机={(guestInit ? "已到" : "未到")}");
                }
                return;
            }

            // 开战终检：双方卡组的 mod 卡文件指纹表都已上报且一致。表缺失或不
            // 一致都不开战——宁可在准备界面等待，也不能让双方用不同数据打对局。
            if (!OnlineRuntime.AreDeckFingerprintsConsistent(out string fingerprintReason))
            {
                WarnPrepGateStalled(room, "mod 卡指纹未就绪：" + fingerprintReason);
                return;
            }

            // 版本终检：两端 dll 必须同版。2026-10-09 丝碧涅局实测两端 build 相差
            // 一天却照常开战、打出不同步——同步逻辑本身不同，后面怎么修都没用。
            if (!OnlineRuntime.ArePluginVersionsConsistent(out string versionReason))
            {
                WarnPrepGateStalled(room, versionReason);
                return;
            }

            if (!session.TryBeginMatched(
                    host.PlayerId,
                    guest.PlayerId,
                    _cardMaster,
                    room.FirstTurnSelection,
                    room.Rules?.CustomFormat))
                return;

            lock (_connectionLock)
            {
                _prepGateWarned.Remove(room.RoomId);
                _prepGateFirstSeen.Remove(room.RoomId);
            }
            SendMatched(session, room, host, guest);
        }

        /// <summary>
        /// 开战闸门卡住时的告警（按房间节流到 <see cref="PrepGateWarnRepeatSeconds"/> 一次）。
        /// 带上两侧指纹表状态、连接情况与游戏焦点——把 2026-10-09 那种「界面永久停住、
        /// 日志一声不响」变成一条能直接定性的警告。
        /// </summary>
        private void WarnPrepGateStalled(GameRoom room, string reason)
        {
            DateTime now = DateTime.UtcNow;
            lock (_connectionLock)
            {
                // 宽限期：第一次看到「未通过」只记时刻、不告警。两端报文本来就有先后，
                // 客机先到、房主晚到几百毫秒是常态（房间 788294/566944 实测），
                // 旧实现会为此刷一条「停在开战前」。
                if (!_prepGateFirstSeen.TryGetValue(room.RoomId, out DateTime firstSeen))
                {
                    _prepGateFirstSeen[room.RoomId] = now;
                    return;
                }
                if ((now - firstSeen).TotalSeconds < PrepGateGraceSeconds)
                    return;
                if (_prepGateWarned.TryGetValue(room.RoomId, out DateTime last) &&
                    (now - last).TotalSeconds < PrepGateWarnRepeatSeconds)
                    return;
                _prepGateWarned[room.RoomId] = now;
            }

            OnlineRuntime.GetDeckFingerprintReportState(
                out bool hostReported, out bool guestReported, out string mismatchReason);
            Plugin.Logger.LogWarning(
                $"[SocketIO] 房间 {room.RoomId} 停在开战前：{reason}。" +
                $"指纹表：房主={(hostReported ? "已到" : "未到")}，" +
                $"客机={(guestReported ? "已到" : "未到")}" +
                (string.IsNullOrEmpty(mismatchReason) ? "" : $"（不一致：{mismatchReason}）") +
                "。" + DescribeConnectionsFor(room) +
                FocusDiagnostics.DescribeLocalFocus() +
                " 常见原因：对方仍在选卡组、对方插件版本过旧、或对方的 /sbfp 指纹上报未通。" +
                "（本房间会持续自动重检；客机指纹表一旦到达即自动开战。）");
        }

        /// <summary>
        /// 看门狗兜底：房间仍在 Waiting、且至少一方已交 InitRoomBattle，就再跑一次开战终检。
        /// 幂等——条件不满足只会刷新告警，条件满足则自动开战（例如客机指纹表迟到、
        /// 或 /sbfp 回调用别的原因没触发重检时，这里 2 秒内兜住）。
        /// </summary>
        private void ResumeStuckRoomPrep()
        {
            List<GameRoom> rooms = _rooms.GetAllRooms();
            foreach (GameRoom room in rooms)
            {
                if (room == null || room.State != RoomState.Waiting)
                    continue;
                BattleSession session = _messageRouter.GetSession(room.RoomId);
                if (session == null)
                    continue;
                TryStartRoomBattle(room);
            }
        }

        private void HandleLoaded(
            SocketIoConnection connection,
            GameRoom room,
            JToken message,
            byte[] binary)
        {
            Player opponent = FindOpponent(connection, room);
            if (opponent == null)
                return;

            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            RoutedMessage reservation = _messageRouter.Accept(
                room.RoomId,
                connection.PlayerId,
                opponent.PlayerId,
                "msg",
                message,
                binary);
            if (reservation != null && reservation.HasSequence)
            {
                _messageRouter.MarkDelivered(
                    room.RoomId,
                    connection.PlayerId,
                    opponent.PlayerId,
                    "msg",
                    reservation.SourceSequence);
            }
            if (reservation == null || reservation.DeliverySequence <= 0)
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 Loaded 没有可用的 pubSeq");
                return;
            }
            session.RecordLoaded(connection.PlayerId, reservation?.DeliverySequence ?? 0);
            Plugin.Logger.LogInfo(
                $"[SocketIO] 已接受来自 {connection.SessionId} 的 Loaded：" +
                $"deliverySeq={reservation?.DeliverySequence ?? 0}");

            Player host = null;
            Player guest = null;
            foreach (Player candidate in room.GetPlayers())
            {
                if (candidate.IsHost)
                    host = candidate;
                else
                    guest = candidate;
            }
            if (host == null || guest == null || !session.TryBeginBattleStart())
                return;

            SendBattleStart(session, room, host, guest);
        }

        private void SendMatched(
            BattleSession session,
            GameRoom room,
            Player host,
            Player guest)
        {
            SendServerBattleMessage(session, room, host, guest, false);
            SendServerBattleMessage(session, room, guest, host, false);
            room.ChangeState(RoomState.Preparing);
            Plugin.Logger.LogInfo($"[SocketIO] 已向房间 {room.RoomId} 发送 Matched");
        }

        private void SendBattleStart(
            BattleSession session,
            GameRoom room,
            Player host,
            Player guest)
        {
            SendServerBattleMessage(session, room, host, guest, true);
            SendServerBattleMessage(session, room, guest, host, true);
            room.ChangeState(RoomState.InGame);
            Plugin.Logger.LogInfo($"[SocketIO] 已向房间 {room.RoomId} 发送 BattleStart");
        }

        private void HandleDeal(SocketIoConnection connection, GameRoom room)
        {
            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            if (!session.TryRecordDeal(connection.PlayerId, out bool firstRequest))
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 忽略来自 {connection.SessionId} 的 Deal 请求：" +
                    "对局尚未就绪");
                return;
            }
            Plugin.Logger.LogInfo(
                $"[SocketIO] 已接受来自 {connection.SessionId} 的 Deal 请求：" +
                $"role={(connection.IsHost ? "host" : "guest")}, duplicate={!firstRequest}");

            if (!session.TryBeginDeal())
                return;

            if (!TryGetRoomPlayers(room, out Player host, out Player guest))
                return;

            SendServerMulliganMessage(session, room, host, guest, "Deal");
            SendServerMulliganMessage(session, room, guest, host, "Deal");
            Plugin.Logger.LogInfo($"[SocketIO] 已向房间 {room.RoomId} 发送 Deal");
        }

        /// <summary>
        /// 处理房主的先攻/后攻切换（TurnSelect）：记录选择并把广播发给房间里的
        /// 每一个客户端（含发送者本人）。客户端 PlayerControllerForOpponent.
        /// OnReceiveFast 只要看到 turnSelect 键就会刷新标签并解除按钮等待态。
        /// </summary>
        private void HandleTurnSelect(SocketIoConnection connection, GameRoom room, JToken message)
        {
            if (!int.TryParse((message as JObject)?["turnSelect"]?.ToString(), out int turnSelect))
                turnSelect = 0;

            // 客户端 RoomConnectController.FirstTurn：0=INVALID、1=随机、
            // 2=房主先攻、3=房主后攻。0 或越界的值不记录也不广播。
            if (turnSelect < 1 || turnSelect > 3)
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 忽略来自 {connection.SessionId} 的 TurnSelect {turnSelect}，" +
                    $"房间 {room.RoomId}");
                return;
            }

            // 先攻/后攻选择是房主的职权：客机（或恶意帧）不应能改写它。
            if (!connection.IsHost)
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 忽略来自非房主 {connection.SessionId} 的 TurnSelect {turnSelect}，" +
                    $"房间 {room.RoomId}");
                return;
            }

            if (room.FirstTurnSelection == turnSelect)
            {
                return; // 值没变，不重复广播
            }

            room.FirstTurnSelection = turnSelect;

            JObject broadcast = new JObject
            {
                ["uri"] = "TurnSelect",
                ["turnSelect"] = turnSelect
            };
            byte[] encoded = SocketIoPayloadCodec.Encode(broadcast);

            // 先在锁内收集目标连接，锁外发送——SendBinaryEvent 是网络写，若在
            // _connectionLock 里做，对端不收数据时会长时间卡住整个服务器。
            // 发送者本人也在列表里（客户端要靠收到广播才解除按钮等待态）。
            // 广播目标按「活跃连接」过滤：往一条已哑掉的 socket 里写数据不报错，
            // 消息会被当成已送达而丢掉——那正是「广播给 1 个客户端但对方没收到」的成因。
            var targets = new List<SocketIoConnection>();
            lock (_connectionLock)
            {
                foreach (SocketIoConnection peer in _connections.Values)
                {
                    if (IsLiveBinding(peer) &&
                        string.Equals(peer.BattleId, connection.BattleId, StringComparison.Ordinal))
                    {
                        targets.Add(peer);
                    }
                }
            }
            foreach (SocketIoConnection peer in targets)
                peer.SendBinaryEvent("synchronize", encoded);

            Plugin.Logger.LogInfo(
                $"[SocketIO] TurnSelect {turnSelect} 来自 {connection.SessionId}，已广播 " +
                $"给房间 {room.RoomId} 中的 {targets.Count} 个客户端");
        }

        private void HandleSwap(SocketIoConnection connection, GameRoom room, JToken message)
        {
            if (!(message is JObject data) || !(data["idxList"] is JArray rawIndexes))
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 Swap 缺少 idxList");
                return;
            }

            var indexes = new List<int>(rawIndexes.Count);
            try
            {
                foreach (JToken value in rawIndexes)
                    indexes.Add(value.Value<int>());
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 来自 {connection.SessionId} 的 Swap 的 idxList 无效：{ex.Message}");
                return;
            }

            BattleSession session = _messageRouter.GetOrCreate(room.RoomId);
            if (!session.TryRecordSwap(
                    connection.PlayerId,
                    indexes,
                    out bool firstSubmission,
                    out string error))
            {
                Plugin.Logger.LogError(
                    $"[SocketIO] 拒绝来自 {connection.SessionId} 的 Swap：{error}");
                return;
            }

            Player target = FindPlayer(room, connection.PlayerId);
            Player source = FindOpponent(connection, room);
            if (target == null || source == null)
                return;

            if (firstSubmission)
            {
                SendServerMulliganMessage(session, room, target, source, "Swap");
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 已接受来自 {connection.SessionId} 的 Swap：changed={indexes.Count}");
            }

            if (!session.TryBeginReady() ||
                !TryGetRoomPlayers(room, out Player host, out Player guest))
                return;

            SendServerMulliganMessage(session, room, host, guest, "Ready");
            SendServerMulliganMessage(session, room, guest, host, "Ready");
            Plugin.Logger.LogInfo($"[SocketIO] 已向房间 {room.RoomId} 发送 Ready");
        }

        private void SendServerMulliganMessage(
            BattleSession session,
            GameRoom room,
            Player target,
            Player source,
            string uri)
        {
            int[] selfIndexes;
            int[] opponentIndexes = null;
            bool hasData;
            if (uri == "Deal")
            {
                hasData = session.TryGetDeal(
                    target.PlayerId,
                    out selfIndexes,
                    out opponentIndexes);
            }
            else if (uri == "Ready")
            {
                hasData = session.TryGetReady(
                    target.PlayerId,
                    out selfIndexes,
                    out opponentIndexes);
            }
            else
            {
                hasData = session.TryGetSwapResult(target.PlayerId, out selfIndexes);
            }

            if (!hasData)
                return;

            var payload = new JObject
            {
                ["uri"] = uri,
                ["self"] = CreateMulliganIndexData(selfIndexes),
                ["viewerId"] = source.ViewerId,
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            if (opponentIndexes != null)
                payload["oppo"] = CreateMulliganIndexData(opponentIndexes);

            // 洗牌种子（XorShift「索引变更」）：官方服务端在 Deal/Ready 里随消息下发，
            // 客户端用它（NetworkBattleReceiver 的 idxChangeSeed/oppoIdxChangeSeed 分支）
            // 对牌堆做确定性洗牌。按接收方填 self/oppo 两份：两端对同一副牌用同一对种子
            // → 洗牌结果一致。服务端侧由 BattleDeckShuffleTracker 同步镜像索引交换。
            if (session.TryGetIdxChangeSeeds(target.PlayerId, out int idxSeed, out int oppoIdxSeed))
            {
                payload["idxChangeSeed"] = idxSeed;
                payload["oppoIdxChangeSeed"] = oppoIdxSeed;
                Plugin.Logger.LogInfo(
                    $"[BattleSession] {uri} 下发洗牌种子给 {target.PlayerId}：" +
                    $"self={idxSeed}, oppo={oppoIdxSeed}");
            }

            RoutedMessage routed = _messageRouter.CreateServerMessage(
                room.RoomId,
                source.PlayerId,
                target.PlayerId,
                "msg",
                payload);
            SocketIoConnection targetConnection =
                FindActiveConnection(room.RoomId, target.PlayerId);
            if (routed != null && targetConnection != null &&
                SendRoutedMessage(targetConnection, routed))
            {
                _messageRouter.MarkDelivered(room.RoomId, routed);
                Plugin.LogProtocolTrace(
                    $"[SocketIO] OUT synchronize {uri} 发往 {targetConnection.SessionId} " +
                    $"role={(target.IsHost ? "host" : "guest")}, playSeq={routed.DeliverySequence}");
            }
        }

        private static JArray CreateMulliganIndexData(int[] indexes)
        {
            var result = new JArray();
            if (indexes == null)
                return result;
            for (int i = 0; i < indexes.Length; i++)
            {
                result.Add(new JObject
                {
                    ["pos"] = i,
                    ["idx"] = indexes[i]
                });
            }
            return result;
        }

        private static bool TryGetRoomPlayers(
            GameRoom room,
            out Player host,
            out Player guest)
        {
            host = null;
            guest = null;
            if (room == null)
                return false;

            foreach (Player candidate in room.GetPlayers())
            {
                if (candidate.IsHost)
                    host = candidate;
                else
                    guest = candidate;
            }
            return host != null && guest != null;
        }

        private void SendServerBattleMessage(
            BattleSession session,
            GameRoom room,
            Player target,
            Player source,
            bool battleStart)
        {
            if (target == null || source == null)
                return;

            if (!session.TryGetBattleSetup(
                    target.PlayerId,
                    out PlayerDeck selfDeck,
                    out int[] selfCards,
                    out int battleSeed,
                    out bool selfGoesFirst,
                    out int battleFieldId) ||
                !session.TryGetOpponentSetup(
                    target.PlayerId,
                    out PlayerDeck opponentDeck,
                    out int[] opponentCards))
                return;

            JObject payload = battleStart
                ? CreateBattleStartPayload(room, target, source, selfDeck, opponentDeck,
                    battleSeed, battleFieldId)
                : CreateMatchedPayload(room, target, source, selfDeck, opponentDeck,
                    selfCards, battleSeed, selfGoesFirst, battleFieldId);
            payload["viewerId"] = source.ViewerId;
            payload["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            int sequence = 0;
            if (battleStart)
                session.TryGetLoadedSequence(source.PlayerId, out sequence);
            else
                session.TryGetInitRoomBattle(source.PlayerId, out _, out sequence);

            RoutedMessage routed = _messageRouter.CreateServerMessage(
                room.RoomId,
                source.PlayerId,
                target.PlayerId,
                "msg",
                payload,
                sequence > 0 ? (int?)sequence : null);
            SocketIoConnection connection = FindActiveConnection(room.RoomId, target.PlayerId);
            if (routed != null && connection != null && SendRoutedMessage(connection, routed))
            {
                _messageRouter.MarkDelivered(room.RoomId, routed);
                Plugin.LogProtocolTrace(
                    $"[SocketIO] OUT synchronize {payload["uri"]} 发往 {connection.SessionId} " +
                    $"role={(target.IsHost ? "host" : "guest")}, playSeq={routed.DeliverySequence}");
            }
        }

        private static JObject CreateMatchedPayload(
            GameRoom room,
            Player target,
            Player source,
            PlayerDeck selfDeck,
            PlayerDeck opponentDeck,
            int[] selfCards,
            int battleSeed,
            bool selfGoesFirst,
            int battleFieldId)
        {
            return new JObject
            {
                ["uri"] = "Matched",
                ["bid"] = room.RoomId,
                ["turnState"] = selfGoesFirst ? 0 : 1,
                ["selfInfo"] = CreateBattleInfo(target, selfDeck, source, opponentDeck,
                    battleSeed, battleFieldId),
                ["oppoInfo"] = CreateBattleInfo(source, opponentDeck, target, selfDeck,
                    battleSeed, battleFieldId),
                ["selfDeck"] = CreateDeckData(selfCards)
            };
        }

        private static JObject CreateBattleStartPayload(
            GameRoom room,
            Player target,
            Player source,
            PlayerDeck selfDeck,
            PlayerDeck opponentDeck,
            int battleSeed,
            int battleFieldId)
        {
            return new JObject
            {
                ["uri"] = "BattleStart",
                ["bid"] = room.RoomId,
                ["battleStartDate"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["selfInfo"] = CreateBattleInfo(target, selfDeck, source, opponentDeck,
                    battleSeed, battleFieldId),
                ["oppoInfo"] = CreateBattleInfo(source, opponentDeck, target, selfDeck,
                    battleSeed, battleFieldId)
            };
        }

        private static JObject CreateBattleInfo(
            Player player,
            PlayerDeck deck,
            Player opponent,
            PlayerDeck opponentDeck,
            int battleSeed,
            int battleFieldId)
        {
            return new JObject
            {
                ["viewerId"] = player.ViewerId,
                ["oppoId"] = opponent.ViewerId,
                ["userName"] = string.IsNullOrEmpty(player.Name) ? "Player" : player.Name,
                ["rank"] = player.Rank,
                ["battlePoint"] = player.BattlePoint,
                ["masterPoint"] = player.MasterPoint,
                ["isMasterRank"] = player.MasterPoint > 0 ? 1 : 0,
                ["classId"] = deck?.ClanId ?? 0,
                ["subclassId"] = deck?.SubclassId ?? 10,
                ["charaId"] = deck?.CharaId ?? 0,
                ["rotationId"] = deck?.RotationId ?? string.Empty,
                ["sleeveId"] = deck?.SleeveId ?? 0,
                ["emblemId"] = player.EmblemId,
                ["degreeId"] = player.DegreeId,
                ["country_code"] = player.CountryCode ?? string.Empty,
                ["isOfficial"] = player.IsOfficial,
                ["fieldId"] = battleFieldId,
                ["seed"] = battleSeed,
                ["deckCount"] = deck?.CardIds?.Length ?? 0,
                ["oppoDeckCount"] = opponentDeck?.CardIds?.Length ?? 0
            };
        }

        private static JArray CreateDeckData(int[] cards)
        {
            var result = new JArray();
            if (cards == null)
                return result;
            for (int i = 0; i < cards.Length; i++)
            {
                result.Add(new JObject
                {
                    ["idx"] = i + 1,
                    ["cardId"] = cards[i]
                });
            }
            return result;
        }

        private static bool TryParseDeckSnapshot(
            JObject snapshot,
            out PlayerDeck deck,
            out string error)
        {
            deck = null;
            error = null;
            try
            {
                JArray cards = snapshot["cardIds"] as JArray;
                if (cards == null || cards.Count < 6)
                {
                    error = "cardIds must contain at least 6 cards";
                    return false;
                }

                var ids = new List<int>(cards.Count);
                foreach (JToken card in cards)
                {
                    int id = card.Value<int>();
                    if (id <= 0)
                    {
                        error = "cardIds contains an invalid card id";
                        return false;
                    }
                    ids.Add(id);
                }
                deck = new PlayerDeck
                {
                    CardIds = ids.ToArray(),
                    ClanId = snapshot["classId"]?.Value<int>() ?? 0,
                    SubclassId = snapshot["subclassId"]?.Value<int>() ?? 10,
                    CharaId = snapshot["charaId"]?.Value<int>() ?? 0,
                    SkinId = snapshot["skinId"]?.Value<int>() ?? 0,
                    SleeveId = snapshot["sleeveId"]?.Value<int>() ?? 0,
                    RotationId = snapshot["rotationId"]?.Value<string>() ?? string.Empty
                };
                return deck.ClanId > 0;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private JObject CreateAliveResponse(SocketIoConnection target, GameRoom room)
        {
            Player opponent = FindOpponent(target, room);
            bool hasOpponentSlot = opponent != null;

            return new JObject
            {
                ["uri"] = "Gungnir",
                ["scs"] = "ONLINE",
                ["ocs"] = DescribeOpponentStatus(target, opponent, hasOpponentSlot)
            };
        }

        /// <summary>
        /// 对手的存活状态，按游戏 `Gungnir.ReceiveGungnir` 认的取值来给：
        ///
        ///   ONLINE   —— 对手的 socket 在，而且最近还在发数据；
        ///   WAITING  —— 房间里还没有对手这个槽位（还没进来）；
        ///   TIMEOUT  —— 槽位在、socket 也在，但已经静默超过
        ///               <see cref="PeerTimeoutReportSeconds"/> 秒（游戏会走 OnOpponentTimeOut）；
        ///   OFFLINE  —— 槽位在但 socket 已经没了（对手掉线）。
        ///
        /// 之前这里只看"房间里有没有对手的槽位"，于是对手**静默掉线时永远报 ONLINE**，
        /// 还在的那个人就一直对着不动的牌桌等下去。真正把人卡住的就是这一点。
        ///
        /// ★2026-10-12 补：**重连宽限期内绝不报 OFFLINE**。对端的客户端一收到
        /// `ocs=OFFLINE` 就会立刻上报「对手掉线」的 `JudgeResult`，服务端照单全收 ⇒
        /// <see cref="ProcessDisconnectGraces"/> 那 10 秒宽限期被整个绕过，对局瞬间
        /// 判负。实测表现就是「瞬间断连然后自动投降」，而掉线方其实 1 秒后就重连回来了。
        /// 掉线与否由服务端自己裁决（宽限期满才结算），不借对手客户端的手。
        /// </summary>
        private string DescribeOpponentStatus(
            SocketIoConnection target,
            Player opponent,
            bool hasOpponentSlot)
        {
            if (!hasOpponentSlot)
            {
                return "WAITING";
            }

            SocketIoConnection peer = FindActiveConnection(target.BattleId, opponent.PlayerId);
            if (peer == null)
            {
                if (IsInsideReconnectGrace(target.BattleId, opponent.PlayerId))
                {
                    // 宽限期内一律当作还在（不触发对端客户端的掉线判定）。
                    ReportPeerStatusChange(opponent, "ONLINE", 0.0);
                    return "ONLINE";
                }

                return "OFFLINE";
            }

            double idle = peer.IdleSeconds;
            if (idle >= PeerTimeoutReportSeconds)
            {
                ReportPeerStatusChange(opponent, "TIMEOUT", idle);
                return "TIMEOUT";
            }

            ReportPeerStatusChange(opponent, "ONLINE", idle);
            return "ONLINE";
        }

        /// <summary>
        /// 这个玩家是否正处于「断线重连宽限期」内（含已重连但登记尚未清掉的情况）。
        /// 宽限期内服务端必须装作对方还在，否则对端客户端会抢先判负。
        /// </summary>
        private bool IsInsideReconnectGrace(string roomId, string playerId)
        {
            if (string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(playerId))
            {
                return false;
            }

            lock (_connectionLock)
            {
                if (!_disconnectGrace.TryGetValue(roomId + "/" + playerId, out DateTime since))
                {
                    return false;
                }

                return (DateTime.UtcNow - since).TotalSeconds < DisconnectGraceSeconds;
            }
        }

        /// <summary>
        /// 客户端上报的「对手掉线」结果该不该被丢掉。
        ///
        /// ★2026-10-12 事故：客机周期性掉线重连（服务端广告的心跳间隔太短，
        /// 慢主机上一次资源重载就能让客机的客户端判死连接）时，**主机客户端会抢先
        /// 上报 `JudgeResult`(300/301)**，服务端照单全收 ⇒ 对局瞬间判负，而掉线方
        /// 往往 1 秒后就重连回来了，10 秒重连宽限期形同虚设。表现就是
        /// 「瞬间断连然后自动投降」。
        ///
        /// 判据：被指控的一方**当前有活跃连接**、**还在断线宽限期内**，或
        /// **刚刚（宽限期内）重连回来** —— 三者任一成立，这条上报就是过期的。
        /// 真正的掉线由 <see cref="ProcessDisconnectGraces"/> 在宽限期满后自行结算。
        /// </summary>
        private bool ShouldIgnoreOpponentDisconnectClaim(GameRoom room, string accusedPlayerId)
        {
            if (room == null || string.IsNullOrEmpty(accusedPlayerId))
            {
                return false;
            }

            return FindActiveConnection(room.RoomId, accusedPlayerId) != null ||
                   IsInsideReconnectGrace(room.RoomId, accusedPlayerId) ||
                   ReboundRecently(room.RoomId, accusedPlayerId);
        }

        /// <summary>
        /// 客户端上报的「我自己掉线认负」该不该被丢掉。
        ///
        /// 发送者自己必然"连着"（它刚发完这条消息），所以这里**不能拿连接状态当判据**，
        /// 只看它是不是刚重连回来：客户端重连后会补发一次掉线认负，若照单全收，
        /// 掉线方的重连就白费了。真正的掉线仍由宽限期裁决。
        /// </summary>
        private bool ShouldIgnoreSelfDisconnectClaim(GameRoom room, string playerId)
        {
            if (room == null || string.IsNullOrEmpty(playerId))
            {
                return false;
            }

            return IsInsideReconnectGrace(room.RoomId, playerId) ||
                   ReboundRecently(room.RoomId, playerId);
        }

        /// <summary>这个槽位是不是刚（<see cref="DisconnectGraceSeconds"/> 秒内）重连回来。</summary>
        private bool ReboundRecently(string roomId, string playerId)
        {
            if (string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(playerId))
            {
                return false;
            }

            lock (_connectionLock)
            {
                return _lastRebind.TryGetValue(roomId + "/" + playerId, out DateTime rebound) &&
                       (DateTime.UtcNow - rebound).TotalSeconds < DisconnectGraceSeconds;
            }
        }

        /// <summary>
        /// 挂起一条换牌阶段的「对手未换牌」指控（结果码 600），改用服务端时钟兜底。
        /// 见 <see cref="SweepMulliganClaims"/> 与 case 600 处的说明。
        /// </summary>
        private void ArmMulliganClaim(GameRoom room, string reporterPlayerId, string accusedPlayerId)
        {
            if (room == null ||
                string.IsNullOrEmpty(reporterPlayerId) ||
                string.IsNullOrEmpty(accusedPlayerId))
            {
                return;
            }

            lock (_connectionLock)
            {
                _mulliganClaims[room.RoomId] = new MulliganClaim
                {
                    ReporterPlayerId = reporterPlayerId,
                    AccusedPlayerId = accusedPlayerId,
                    Utc = DateTime.UtcNow
                };
            }

            Plugin.Logger.LogWarning(
                $"[SocketIO] 挂起 {reporterPlayerId} 上报的「对手未换牌」(600)：" +
                $"对手 {accusedPlayerId} 当前仍有活跃连接（房间 {room.RoomId}）⇒ 不采信这份" +
                $"本地判据，改用服务端时钟兜底（{MulliganClaimGraceSeconds:F0} 秒内对手交牌则对局继续）。");
        }

        private void ClearMulliganClaim(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
                return;

            lock (_connectionLock)
            {
                _mulliganClaims.Remove(roomId);
            }
        }

        /// <summary>
        /// 收尾被挂起的换牌指控（看门狗每 2 秒一次）。四条出口：
        ///   · 房间已不在对局中 ⇒ 撤销；
        ///   · 对手已经交过换牌 ⇒ 撤销（正常 Ready 流程会把对局继续推进）；
        ///   · 对手已经掉线（且不在重连宽限期内）⇒ 撤销，交给既有的掉线结算，不抢先判；
        ///   · 服务端时钟到期 且 对手连接一直活跃却始终没交牌 ⇒ 采信上报方，按原样判负。
        /// </summary>
        private void SweepMulliganClaims()
        {
            List<KeyValuePair<string, MulliganClaim>> pending;
            lock (_connectionLock)
            {
                if (_mulliganClaims.Count == 0)
                    return;
                pending = new List<KeyValuePair<string, MulliganClaim>>(_mulliganClaims);
            }

            foreach (KeyValuePair<string, MulliganClaim> entry in pending)
            {
                string roomId = entry.Key;
                MulliganClaim claim = entry.Value;

                GameRoom room = _rooms.GetRoom(roomId);
                if (room == null || room.State != RoomState.InGame)
                {
                    ClearMulliganClaim(roomId);
                    continue;
                }

                BattleSession session = _messageRouter.GetSession(roomId);
                if (session == null)
                {
                    ClearMulliganClaim(roomId);
                    continue;
                }

                if (session.TryGetSwapResult(claim.AccusedPlayerId, out _))
                {
                    Plugin.Logger.LogInfo(
                        $"[SocketIO] 撤销挂起的换牌指控（房间 {roomId}）：对手 " +
                        $"{claim.AccusedPlayerId} 已提交换牌 ⇒ 对局照常继续。");
                    ClearMulliganClaim(roomId);
                    continue;
                }

                if (FindActiveConnection(roomId, claim.AccusedPlayerId) == null &&
                    !IsInsideReconnectGrace(roomId, claim.AccusedPlayerId))
                {
                    Plugin.Logger.LogWarning(
                        $"[SocketIO] 挂起的换牌指控转为「对手已离线」（房间 {roomId}）：" +
                        "交由既有的重连宽限期 / 掉线结算处理，不在这里抢先判负。");
                    ClearMulliganClaim(roomId);
                    continue;
                }

                if ((DateTime.UtcNow - claim.Utc).TotalSeconds < MulliganClaimGraceSeconds)
                    continue;

                ClearMulliganClaim(roomId);
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 换牌指控兜底到期（房间 {roomId}）：对手 " +
                    $"{claim.AccusedPlayerId} 连接一直活跃却始终未提交换牌 ⇒ 采信 " +
                    $"{claim.ReporterPlayerId} 的上报，按 mulligan-timeout 判负。");
                FinishBattle(
                    room,
                    session,
                    claim.ReporterPlayerId,
                    ResultFirstcardWin,
                    ResultFirstcardLose,
                    "mulligan-timeout");
            }
        }

        /// <summary>状态变化时才打日志，免得 5 秒一次的心跳把日志刷爆。</summary>
        private void ReportPeerStatusChange(Player opponent, string status, double idle)
        {
            string last;
            lock (_connectionLock)
            {
                _peerStatus.TryGetValue(opponent.PlayerId, out last);
                if (string.Equals(last, status, StringComparison.Ordinal))
                    return;
                _peerStatus[opponent.PlayerId] = status;
            }

            if (string.Equals(status, "ONLINE", StringComparison.Ordinal))
            {
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 对手 {opponent.PlayerId} 已恢复响应 (idle={idle:F1}s)。");
            }
            else
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 对手 {opponent.PlayerId} 已静默 {idle:F0} 秒; " +
                    "在 Gungnir 心跳中上报 TIMEOUT，让本机客户端不再等待" +
                    "不应答的对端。");
            }
        }

        private readonly Dictionary<string, string> _peerStatus =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private void RecordBattleFrame(
            SocketIoConnection connection,
            string eventName,
            string uri,
            int sequence)
        {
            if (connection == null || string.IsNullOrEmpty(connection.BattleId))
                return;

            lock (_connectionLock)
            {
                _lastBattleFrame[connection.BattleId] = new BattleFrameStamp
                {
                    Utc = DateTime.UtcNow,
                    EventName = eventName,
                    Uri = uri ?? "<unknown>",
                    Sequence = sequence,
                    FromPlayerId = connection.PlayerId
                };
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    // HandleClient 里有阻塞读（HTTP 头逐字节、ReceiveTimeout 10s）：
                    // 在 accept 线程内联处理会让一个慢客户端卡住所有新连接
                    // （甚至房主自己的 127.0.0.1 连接），丢线程池并行处理。
                    System.Threading.Tasks.Task.Run(() => HandleClient(client));
                }
                catch (SocketException)
                {
                    client?.Close();
                    if (!_running)
                        break;
                    // 瞬时错误（资源耗尽等）不该整死监听线程：小歇后继续收。
                    // 2026-10-08 审计：原来任何 SocketException 都 break，服务器
                    // 会无声退出而 IsRunning 仍报 true。
                    System.Threading.Thread.Sleep(200);
                }
                catch (ObjectDisposedException)
                {
                    client?.Close();
                    break;
                }
                catch (Exception ex)
                {
                    client?.Close();
                    if (_running)
                        Plugin.Logger.LogError($"[SocketIO] 监听错误：{ex.Message}");
                }
            }
        }

        private void HandleClient(TcpClient client)
        {
            NetworkStream stream = null;
            bool upgradeAccepted = false;
            try
            {
                stream = client.GetStream();
                client.ReceiveTimeout = 10000;
                string header = ReadHttpHeader(stream);
                if (string.IsNullOrEmpty(header))
                    return;

                string[] lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string requestLine = lines.Length > 0 ? lines[0] : string.Empty;
                string requestTarget = ExtractRequestTarget(requestLine);
                var headers = ParseHeaders(lines);
                string upgrade = GetHeader(headers, "Upgrade");
                string connectionHeader = GetHeader(headers, "Connection");
                string websocketKey = GetHeader(headers, "Sec-WebSocket-Key");
                string websocketVersion = GetHeader(headers, "Sec-WebSocket-Version");
                bool isWebSocketRequest = string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) &&
                    connectionHeader.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !string.IsNullOrEmpty(websocketKey);

                LogHandshakeRequest(requestLine, requestTarget, isWebSocketRequest, upgrade, connectionHeader, websocketKey, websocketVersion);
                if (!isWebSocketRequest)
                {
                    // /sbjoin：客机凭 6 位房号领取本房入网凭证（动态种子方案）。
                    string joinPath = requestTarget.Split('?')[0];
                    if (string.Equals(joinPath, "/sbjoin", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleJoinQuery(stream, requestTarget, client);
                        return;
                    }
                    // /sbrules：客机领取本房的规则快照（含完整赛制定义）。只读、
                    // 无凭证内容；但 200/404 可当"房间在线预言机"，与 /sbjoin 共用限速。
                    if (string.Equals(joinPath, "/sbrules", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleRulesQuery(stream, requestTarget, client);
                        return;
                    }
                    // /sbfp：客机把「卡组涉及的 mod 卡文件指纹表」上报给房主，
                    // 双方表齐即比对，结果写回响应（不一致=选卡失败弹窗）。
                    if (string.Equals(joinPath, "/sbfp", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleFingerprintReport(stream, requestTarget, client);
                        return;
                    }
                    // 客户端重连风暴时这里会被打很多次（例如被中途中断的升级请求），
                    // 属于正常噪声：回一个干净的 400 就够，不必刷屏。
                    WriteHttpError(stream, 400, "Bad Request");
                    return;
                }

                string accept = ComputeWebSocketAccept(websocketKey);
                string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Accept: " + accept + "\r\n" +
                    "\r\n";
                byte[] responseBytes = Encoding.ASCII.GetBytes(response);
                stream.Write(responseBytes, 0, responseBytes.Length);
                stream.Flush();
                upgradeAccepted = true;
                client.ReceiveTimeout = 0;
                Plugin.Logger.LogInfo("[SocketIO] WebSocket 握手已接受");

                var socket = new RawWebSocket(client);
                client = null;
                // RawWebSocket now owns both the TcpClient and its stream.
                stream = null;
                var connection = new SocketIoConnection(socket, ExtractQuery(requestTarget), this);
                connection.PacketReceived += OnSocketPacket;
                connection.Closed += OnSocketClosed;
                connection.Start();
            }
            catch (Exception ex)
            {
                // 关键：升级**已经完成**之后再出错，就绝不能再往这个 socket 写 HTTP 500
                // （那会把 WebSocket 流写坏，客户端只看到"连接莫名其妙断了"然后无限重连）。
                // 这种情况正确做法是直接关掉，让客户端下一次重试拿到一条干净的新连接。
                if (upgradeAccepted)
                {
                    LogHandshakeFailure($"bind failed after upgrade ({ex.GetType().Name}: {ex.Message})");
                }
                else
                {
                    LogHandshakeFailure($"{ex.GetType().Name}: {ex.Message}");
                    if (stream != null)
                    {
                        try
                        {
                            WriteHttpError(stream, 400, "Bad Request");
                        }
                        catch
                        {
                        }
                    }
                }
            }
            finally
            {
                client?.Close();
                stream?.Dispose();
            }
        }

        /// <summary>
        /// 握手/绑定失败的日志：前几条打全（含堆栈），之后按次数限流。
        /// 玩家重连风暴时这里一秒能来好几次，不限流会把玩家日志淹掉。
        /// </summary>
        private void LogHandshakeFailure(string detail)
        {
            int count = Interlocked.Increment(ref _handshakeFailureCount);
            if (count <= 5)
            {
                Plugin.Logger.LogWarning($"[SocketIO] WebSocket 握手失败：{detail}");
            }
            else if (count == 6)
            {
                Plugin.Logger.LogWarning(
                    "[SocketIO] 后续握手失败将静默计数 " +
                    "（通常是客户端重连风暴; 请查看其前后的重连日志）。");
            }
            else if (count % 50 == 0)
            {
                Plugin.Logger.LogWarning($"[SocketIO] WebSocket 握手失败累计：{count}");
            }
        }

        private static void LogHandshakeRequest(
            string requestLine,
            string requestTarget,
            bool isWebSocketRequest,
            string upgrade,
            string connectionHeader,
            string websocketKey,
            string websocketVersion)
        {
            if (!isWebSocketRequest)
            {
                // 只留一行简要信息：这多半是被中断的探测/轮询请求。
                Plugin.Logger.LogInfo(
                    $"[SocketIO] 非 websocket 请求：{requestLine}; target={requestTarget}; " +
                    $"upgrade={upgrade}; connection={connectionHeader}; " +
                    $"key={(string.IsNullOrEmpty(websocketKey) ? "missing" : "present")}; version={websocketVersion}");
                return;
            }

            Plugin.Logger.LogInfo(
                $"[SocketIO] HTTP 请求：{requestLine}; target={requestTarget}; websocket=True; " +
                $"upgrade={upgrade}; connection={connectionHeader}; key=present; version={websocketVersion}");
        }

        private IEnumerable<SocketIoConnection> GetRoomPeers(SocketIoConnection source)
        {
            var result = new List<SocketIoConnection>();
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (connection != source &&
                        IsLiveBinding(connection) &&
                        string.Equals(connection.BattleId, source.BattleId, StringComparison.Ordinal))
                    {
                        result.Add(connection);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// 找这个槽位**当前活跃**的连接。静默太久的不算：往一条已经哑掉的 socket 里写
        /// 数据不会报错（会进对端缓冲区），消息会被当成"已送达"而丢掉；
        /// 不算活跃则消息留在 pending 里，等对方重连时由 FlushPendingMessages 补发。
        /// </summary>
        private SocketIoConnection FindActiveConnection(string battleId, string playerId)
        {
            if (string.IsNullOrEmpty(battleId) || string.IsNullOrEmpty(playerId))
                return null;

            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (IsLiveBinding(connection) &&
                        string.Equals(connection.BattleId, battleId, StringComparison.Ordinal) &&
                        string.Equals(connection.PlayerId, playerId, StringComparison.Ordinal))
                    {
                        return connection;
                    }
                }
            }
            return null;
        }

        /// <summary>这个槽位上**还开着的**连接（不管是否已经哑掉），用于重连接管判断。</summary>
        private SocketIoConnection FindBoundConnection(string battleId, string playerId)
        {
            if (string.IsNullOrEmpty(battleId) || string.IsNullOrEmpty(playerId))
                return null;

            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (connection.IsOpen &&
                        string.Equals(connection.BattleId, battleId, StringComparison.Ordinal) &&
                        string.Equals(connection.PlayerId, playerId, StringComparison.Ordinal))
                    {
                        return connection;
                    }
                }
            }
            return null;
        }

        private static Player FindPlayer(GameRoom room, string playerId)
        {
            return string.IsNullOrEmpty(playerId) ? null : room.GetPlayer(playerId);
        }

        private Player FindConnectionPlayer(GameRoom room, string battleId, int? queryViewerId)
        {
            if (room == null || string.IsNullOrEmpty(battleId))
                return null;

            bool hasRoomConnection = false;
            var boundPlayerIds = new HashSet<string>(StringComparer.Ordinal);
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (!string.Equals(connection.BattleId, battleId, StringComparison.Ordinal))
                        continue;

                    // "有没有人来过这个房间"用 IsOpen（含哑掉的连接），
                    // 但"槽位被占着"只看活跃连接：哑连接不该挡住重连。
                    if (connection.IsOpen)
                        hasRoomConnection = true;

                    if (IsLiveBinding(connection) && !string.IsNullOrEmpty(connection.PlayerId))
                        boundPlayerIds.Add(connection.PlayerId);
                }
            }

            List<Player> players = room.GetPlayers();

            // A reconnect carries the same encrypted viewerId as the
            // original native agent. Prefer the matching slot when a profile
            // has already been observed in this room.
            //
            // 关键修复（2026-10-09 实测"总是断连"）：旧连接半开（对端悄悄消失，
            // TCP 不报错，socket 仍停在 Established，30s 内仍算"活绑定"）时，带着
            // 相同 viewerId 回来的重连会被下方逻辑判 room_full 顶回，形成重连风暴、
            // 永远进不了就绪态。只要该槽位的旧连接"不新鲜"（open 且近 8s 内有数据
            // 才算新鲜），就放行重绑——这恰好是重连场景，且由下方重复连接逻辑顶替
            // 旧连接（idle>=8s 即顶替）。仍被"新鲜"连接占着的槽位不在此放行，留给
            // 原逻辑裁决，避免误抢正在正常游戏的槽位。
            if (queryViewerId.HasValue && queryViewerId.Value > 0)
            {
                foreach (Player player in players)
                {
                    if (player.ViewerId != queryViewerId.Value)
                        continue;
                    if (HasFreshBinding(battleId, player.PlayerId))
                        continue;
                    bool wasHalfOpen = boundPlayerIds.Contains(player.PlayerId);
                    if (wasHalfOpen)
                    {
                        Plugin.Logger.LogWarning(
                            $"[SocketIO] 重连命中半开槽位：player {player.PlayerId} " +
                            $"（旧连接已 {DuplicateConnectionSeconds:F0}s 无数据）被新连接顶替，避免 room_full 锁死。");
                    }
                    return player;
                }
            }

            if (!hasRoomConnection)
            {
                // The first connection for a newly created room is the host.
                // Reuse the pre-created host slot without consulting the
                // game's original query viewerId.
                Player host = players.Find(player => player.IsHost &&
                    !boundPlayerIds.Contains(player.PlayerId));
                if (host != null)
                    return host;
            }

            // If the host is currently connected, a new connection occupies
            // the unbound guest slot. If only the guest remains connected,
            // the host slot is the only valid reconnect target.
            bool hostConnected = false;
            bool guestConnected = false;
            foreach (Player player in players)
            {
                if (!boundPlayerIds.Contains(player.PlayerId))
                    continue;
                if (player.IsHost)
                    hostConnected = true;
                else
                    guestConnected = true;
            }

            if (hostConnected && !guestConnected)
            {
                Player guest = players.Find(player => !player.IsHost &&
                    !boundPlayerIds.Contains(player.PlayerId));
                if (guest != null)
                    return guest;
            }

            if (guestConnected && !hostConnected)
            {
                Player host = players.Find(player => player.IsHost &&
                    !boundPlayerIds.Contains(player.PlayerId));
                if (host != null)
                    return host;
            }

            // Preserve the normal host-then-guest order for a partially
            // initialized room. This also handles a stale connection entry
            // that has disappeared between the two snapshots above.
            foreach (Player player in players)
            {
                if (player.IsHost && !boundPlayerIds.Contains(player.PlayerId))
                    return player;
            }
            foreach (Player player in players)
            {
                if (!player.IsHost && !boundPlayerIds.Contains(player.PlayerId))
                    return player;
            }
            return null;
        }

        /// <summary>
        /// 这个连接还能不能算"这个槽位的主人"。静默太久（对端悄悄消失，TCP 不会报错）
        /// 就不算 —— 否则重连的玩家会被顶到另一个槽位或者被判 room_full，
        /// 于是反复重试（玩家日志里那一百多行重连风暴）。
        /// </summary>
        private static bool IsLiveBinding(SocketIoConnection connection)
        {
            return connection != null &&
                   connection.IsOpen &&
                   connection.IdleSeconds < StaleConnectionSeconds;
        }

        /// <summary>
        /// 某个槽位当前是否被一条"新鲜"连接占着：存在 open 且近
        /// <see cref="DuplicateConnectionSeconds"/> 内有数据的连接。
        /// 用来在重连时判断旧连接是不是半开（对端悄悄消失，TCP 不报错，
        /// socket 还停在 Established）——半开的旧连接不该挡住带着相同
        /// viewerId 回来的重连。窗口取 8s（与下方重复连接顶替逻辑一致），
        /// 远小于 30s 的 <see cref="StaleConnectionSeconds"/>，从而把"半开导致
        /// room_full 锁死"的窗口从 30s 压到 8s。
        /// 必须限定 <paramref name="battleId"/>：同玩家 id 可能在别的房间还有
        /// 连接（旧房未清理的重开局），不限定会把别屋的活跃连接误判成本屋槽位。
        /// </summary>
        private bool HasFreshBinding(string battleId, string playerId)
        {
            if (string.IsNullOrEmpty(battleId) || string.IsNullOrEmpty(playerId))
                return false;
            lock (_connectionLock)
            {
                foreach (SocketIoConnection connection in _connections.Values)
                {
                    if (!string.Equals(connection.BattleId, battleId, StringComparison.Ordinal) ||
                        !string.Equals(connection.PlayerId, playerId, StringComparison.Ordinal))
                        continue;
                    if (connection.IsOpen &&
                        connection.IdleSeconds < DuplicateConnectionSeconds)
                        return true;
                }
            }
            return false;
        }

        private bool SendRoutedMessage(SocketIoConnection target, RoutedMessage routed)
        {
            if (target == null || routed == null)
                return false;

            string eventName = routed.EventName == "hand" ? "hand" : "synchronize";
            return target.SendBinaryEvent(eventName, routed.Payload);
        }

        private void FlushPendingMessages(SocketIoConnection connection, GameRoom room)
        {
            if (connection == null || room == null || string.IsNullOrEmpty(connection.PlayerId))
                return;

            IList<RoutedMessage> pending = _messageRouter.TakePendingForTarget(
                room.RoomId,
                connection.PlayerId);
            foreach (RoutedMessage routed in pending)
            {
                if (!SendRoutedMessage(connection, routed))
                    break;
                _messageRouter.MarkDelivered(room.RoomId, routed);
            }
        }

        private static int? TryGetQueryViewerId(Dictionary<string, string> query)
        {
            if (query == null)
                return null;

            string encrypted = GetQuery(query, "viewerId", "ViewerId");
            if (string.IsNullOrWhiteSpace(encrypted))
                return null;

            try
            {
                string decrypted = CryptAES.decryptForNode(encrypted);
                return int.TryParse(decrypted, out int viewerId) && viewerId > 0
                    ? (int?)viewerId
                    : null;
            }
            catch
            {
                // This is only an identity hint. A malformed or legacy query
                // must not prevent slot binding through room state/profile.
                return null;
            }
        }

        private static bool TryGetInt(JToken value, out int result)
        {
            result = 0;
            return value != null && int.TryParse(value.ToString(), out result);
        }

        private void SendOpponentSnapshot(SocketIoConnection target, GameRoom room)
        {
            Player opponent = FindOpponent(target, room);
            if (opponent == null)
                return;

            JToken snapshot = null;
            foreach (SocketIoConnection peer in GetRoomPeers(target))
            {
                if (string.Equals(peer.PlayerId, opponent.PlayerId, StringComparison.Ordinal))
                {
                    snapshot = peer.LastRoomEntry;
                    break;
                }
            }
            snapshot = snapshot ?? CreatePlayerSnapshot(opponent);

            // 房间成员快照必须走带 playSeq 的序列号路由，不能裸发 synchronize。
            // 原版客户端对无 playSeq 的消息只做一次即时派发
            // （StockReceiveMgr.IsNoStockData → OnReceivedEvent.Call），而此刻
            // 新加入的客机正处于接收器空窗：OnReceiveFast 处理完自己的 RoomEntry
            // 回执（带 resultCode 那条）后已把自己从 OnReceivedEvent 摘除，
            // OnReceived 要到房间场景协程末尾的 StartReceive() 才激活——快照
            // 派发给零个订阅者即被永久丢弃。客机因此看不到房主，对手
            // Player.WinCount 停在初始值 -1（NO_GET_WIN）。CreateServerMessage
            // 在「对手→本人」桥上分配连续 playSeq，客户端会先把消息缓冲进
            // StockReceiveMgr，接收器就绪后按序补放（与 RelayToOpponent 让房主
            // 看到客机的机制完全一致）。
            RoutedMessage routed = _messageRouter.CreateServerMessage(
                room.RoomId,
                opponent.PlayerId,
                target.PlayerId,
                "msg",
                snapshot);
            if (routed == null)
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 对手快照无法路由给 {target.SessionId}（房间 {room.RoomId} 无会话）");
                return;
            }
            bool sent = SendRoutedMessage(target, routed);
            if (sent)
                _messageRouter.MarkDelivered(room.RoomId, routed);
            Plugin.Logger.LogInfo(
                $"[SocketIO] 已向 {target.SessionId} 发送对手快照（playSeq={routed.DeliverySequence}, sent={sent}）：" +
                $"name={opponent.Name}, viewerId={opponent.ViewerId}, isHost={opponent.IsHost}");
        }

        private static Player FindOpponent(SocketIoConnection target, GameRoom room)
        {
            if (target == null || room == null)
                return null;

            foreach (Player player in room.GetPlayers())
            {
                if (player.PlayerId != target.PlayerId)
                    return player;
            }
            return null;
        }

        private static JObject CreateRoomEntryWithProfile(JToken roomEntry, Player player)
        {
            JObject result = roomEntry as JObject == null
                ? CreatePlayerSnapshot(player)
                : (JObject)roomEntry.DeepClone();

            result["uri"] = "RoomEntry";
            result["isSelf"] = 0;
            result["userName"] = string.IsNullOrEmpty(player.Name) ? "Player" : player.Name;
            result["oppoId"] = player.ViewerId;
            result["battlePoint"] = player.BattlePoint;
            result["degreeId"] = player.DegreeId;
            result["emblemId"] = player.EmblemId;
            result["countryCode"] = player.CountryCode ?? string.Empty;
            result["rank"] = player.Rank;
            result["maxRank"] = player.Rank;
            result["isOfficial"] = player.IsOfficial ? 1 : 0;
            // Player.OnEnter uses bool.Parse for guild flags, but int.Parse for isFriend.
            if (result["isGuildMember"] == null)
                result["isGuildMember"] = false;
            if (result["isGuildJoined"] == null)
                result["isGuildJoined"] = false;
            if (result["isFriend"] == null)
                result["isFriend"] = 0;
            if (result["battleNum"] == null)
                result["battleNum"] = 1;
            if (result["ownerWin"] == null)
                result["ownerWin"] = 0;
            if (result["guestWin"] == null)
                result["guestWin"] = 0;
            return result;
        }

        private static JObject CreatePlayerSnapshot(Player player)
        {
            return new JObject
            {
                ["uri"] = "RoomEntry",
                ["isSelf"] = 0,
                ["userName"] = string.IsNullOrEmpty(player.Name) ? "Player" : player.Name,
                ["oppoId"] = player.ViewerId,
                ["battlePoint"] = player.BattlePoint,
                ["masterPoint"] = player.MasterPoint,
                ["degreeId"] = player.DegreeId,
                ["emblemId"] = player.EmblemId,
                ["countryCode"] = player.CountryCode ?? string.Empty,
                ["country_code"] = player.CountryCode ?? string.Empty,
                ["rank"] = player.Rank,
                ["maxRank"] = player.Rank,
                ["isOfficial"] = player.IsOfficial ? 1 : 0,
                ["isFriend"] = 0,
                ["isGuildMember"] = false,
                ["isGuildJoined"] = false,
                ["battleNum"] = 1,
                ["ownerWin"] = 0,
                ["guestWin"] = 0
            };
        }

        private static bool ApplyPlayerProfile(Player player, JToken message)
        {
            if (player == null || !(message is JObject data))
                return false;

            // 逐字段转换的异常必须就地吞掉：一条畸形的 ShadowbusProfile/RoomEntry
            //（比如 rank 超出 int）如果沿接收循环抛上去，ReceiveLoop 的总 catch 会
            // 直接断开整条 socket——宁可少几个资料字段，不能让人一条消息打掉线。
            try
            {
                if (data["profileViewerId"] != null)
                    player.ViewerId = data["profileViewerId"].Value<int>();
                else if (data["oppoId"] != null)
                    player.ViewerId = data["oppoId"].Value<int>();
                if (data["userName"] != null)
                    player.Name = data["userName"].Value<string>();
                if (data["rank"] != null)
                    player.Rank = data["rank"].Value<int>();
                if (data["battlePoint"] != null)
                    player.BattlePoint = data["battlePoint"].Value<int>();
                if (data["masterPoint"] != null)
                    player.MasterPoint = data["masterPoint"].Value<int>();
                if (data["degreeId"] != null)
                    player.DegreeId = data["degreeId"].Value<int>();
                if (data["emblemId"] != null)
                    player.EmblemId = data["emblemId"].Value<long>();
                if (data["countryCode"] != null)
                    player.CountryCode = data["countryCode"].Value<string>() ?? string.Empty;
                if (data["isOfficial"] != null)
                    player.IsOfficial = data["isOfficial"].Type == JTokenType.Boolean
                        ? data["isOfficial"].Value<bool>()
                        : data["isOfficial"].Value<int>() != 0;
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning(
                    $"[SocketIO] 资料字段解析失败，按缺字段处理: {ex.Message}");
                return false;
            }
        }

        private static bool HasEmbeddedProfile(JToken message)
        {
            return message is JObject data && data["profileViewerId"] != null;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query))
                return result;
            foreach (string part in query.TrimStart('?').Split('&'))
            {
                if (string.IsNullOrEmpty(part))
                    continue;
                string[] pair = part.Split(new[] { '=' }, 2);
                // 注意不能把 '+' 当空格：游戏把 viewerId 的 base64 原样放进 query
                // （未做 url 编码），'+' 是 base64 字母表的一部分——替换会把密文
                // 打碎、解密失败（2026-10-08 实测客机 hint=none 的根因）。
                string key = SafeUnescape(pair[0]);
                if (string.IsNullOrEmpty(key))
                    continue;
                string value = pair.Length == 1 ? string.Empty : SafeUnescape(pair[1]);
                result[key] = value;
            }
            return result;
        }

        /// <summary>畸形转义（如 %ZZ）按原样返回：单个坏 query 不该打断绑定流程。</summary>
        private static string SafeUnescape(string value)
        {
            try
            {
                return Uri.UnescapeDataString(value);
            }
            catch (ArgumentException)
            {
                return value;
            }
        }

        private static string GetQuery(Dictionary<string, string> query, params string[] names)
        {
            foreach (string name in names)
            {
                if (query.TryGetValue(name, out string value) && !string.IsNullOrEmpty(value))
                    return value;
            }
            return null;
        }

        private string BuildPrefix()
        {
            string host = string.IsNullOrWhiteSpace(_config.BindAddress) ? "0.0.0.0" : _config.BindAddress;
            string path = string.IsNullOrWhiteSpace(_config.SocketPath) ? "/socket.io/" : _config.SocketPath;
            if (!path.StartsWith("/", StringComparison.Ordinal))
                path = "/" + path;
            if (!path.EndsWith("/", StringComparison.Ordinal))
                path += "/";
            return $"http://{host}:{_config.Port}{path}";
        }

        private static IPAddress ResolveBindAddress(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "0.0.0.0" || value == "+")
                return IPAddress.Any;
            if (value == "::")
                return IPAddress.IPv6Any;
            if (IPAddress.TryParse(value, out IPAddress address))
                return address;

            foreach (IPAddress candidate in Dns.GetHostAddresses(value))
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    return candidate;
            }
            return IPAddress.Any;
        }

        private static string ReadHttpHeader(NetworkStream stream)
        {
            var bytes = new List<byte>(1024);
            while (bytes.Count < 16 * 1024)
            {
                int value = stream.ReadByte();
                if (value < 0)
                {
                    // 对端在发出任何字节之前就关闭了连接 —— 这是**端口探活**，不是协议错误。
                    // 客机的发现网探测与 10.126.126.1/.2/.3 的 probe 都用 TcpClient
                    // 「连上即断」，服务端 accept 后第一次 ReadByte 立刻拿到 EOF。
                    // 旧实现在这里抛 InvalidDataException，日志里就变成
                    // 「WebSocket 握手失败：Invalid or oversized HTTP upgrade request」，
                    // 每次建房刷 5 条（房间 788294 实测），纯噪声。
                    // 返回空串：调用方 HandleClient:3519 会直接静默关闭。
                    if (bytes.Count == 0)
                        return string.Empty;
                    break;
                }
                bytes.Add((byte)value);
                int count = bytes.Count;
                if (count >= 4 && bytes[count - 4] == 13 && bytes[count - 3] == 10 &&
                    bytes[count - 2] == 13 && bytes[count - 1] == 10)
                    return Encoding.ASCII.GetString(bytes.ToArray());
            }
            if (bytes.Count == 0)
                return string.Empty;
            throw new InvalidDataException("Invalid or oversized HTTP upgrade request");
        }

        private static Dictionary<string, string> ParseHeaders(string[] lines)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0)
                    continue;
                string name = lines[i].Substring(0, colon).Trim();
                if (name.Length == 0)
                    continue;
                string value = lines[i].Substring(colon + 1).Trim();
                headers[name] = value;
            }
            return headers;
        }

        private static string GetHeader(Dictionary<string, string> headers, string name)
        {
            return headers.TryGetValue(name, out string value) ? value : string.Empty;
        }

        private static string ExtractRequestTarget(string requestLine)
        {
            if (string.IsNullOrEmpty(requestLine))
                return string.Empty;
            int start = requestLine.IndexOf(' ');
            if (start < 0)
                return string.Empty;
            start++;
            int end = requestLine.LastIndexOf(" HTTP/", StringComparison.OrdinalIgnoreCase);
            if (end <= start)
            {
                end = requestLine.IndexOf(' ', start);
                if (end < 0)
                    end = requestLine.Length;
            }
            return requestLine.Substring(start, end - start);
        }

        private static string ExtractQuery(string target)
        {
            int index = target == null ? -1 : target.IndexOf('?');
            return index >= 0 ? target.Substring(index) : string.Empty;
        }

        private static string ComputeWebSocketAccept(string key)
        {
            byte[] input = Encoding.ASCII.GetBytes((key ?? string.Empty).Trim() + WebSocketMagic);
            using (var sha1 = SHA1.Create())
                return Convert.ToBase64String(sha1.ComputeHash(input));
        }

        /// <summary>
        /// 处理 GET /sbjoin?id={房号}：命中当前房间时返回 {"n":网名,"s":密钥}。
        /// 按 IP 限速（每分钟 5 次、每小时 30 次），把 90 万房号的枚举成本
        /// 拉到不可行；未命中返回 404，同样计入限速。
        /// </summary>
        private void HandleJoinQuery(NetworkStream stream, string requestTarget, TcpClient client)
        {
            string remoteIp = (client.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address?.ToString() ?? "?";
            Dictionary<string, string> query = ParseQuery(ExtractQuery(requestTarget));
            string roomId = GetQuery(query, "id", "roomId");

            if (!AllowJoinQuery(remoteIp))
            {
                WriteHttpError(stream, 429, "Too Many Requests");
                Plugin.Logger.LogWarning($"[SocketIO] /sbjoin 限速拒绝 {remoteIp}");
                return;
            }

            RoomAccess access;
            lock (_connectionLock)
                _roomAccess.TryGetValue(roomId ?? string.Empty, out access);

            if (access == null)
            {
                WriteHttpError(stream, 404, "Room Not Found");
                Plugin.Logger.LogInfo($"[SocketIO] /sbjoin {remoteIp} 查询房号 {roomId}：不存在");
                return;
            }

            string body = "{\"n\":\"" + access.NetworkName + "\",\"s\":\"" + access.NetworkSecret + "\"}";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\nConnection: close\r\n\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response), 0, response.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
            Plugin.Logger.LogInfo($"[SocketIO] /sbjoin {remoteIp} 领取房间 {roomId} 凭证成功");
        }

        /// <summary>
        /// 处理 GET /sbrules?id={房号}：返回本房规则快照 {"rules":{...}}（含完整
        /// 赛制定义）。客机在虚拟网就绪后取一次，用同一份规则做组牌校验和战斗数值。
        /// </summary>
        private void HandleRulesQuery(NetworkStream stream, string requestTarget, TcpClient client)
        {
            string remoteIp = (client.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address?.ToString() ?? "?";
            Dictionary<string, string> query = ParseQuery(ExtractQuery(requestTarget));
            string roomId = GetQuery(query, "id", "roomId");

            if (!AllowJoinQuery(remoteIp))
            {
                WriteHttpError(stream, 429, "Too Many Requests");
                return;
            }

            GameRoom room = string.IsNullOrEmpty(roomId) ? null : _rooms.GetRoom(roomId);
            if (room == null)
            {
                WriteHttpError(stream, 404, "Room Not Found");
                Plugin.Logger.LogInfo($"/sbrules 查询房号 {roomId}：不存在");
                return;
            }

            try
            {
                string rulesJson = JsonConvert.SerializeObject(
                    room.Rules ?? new RoomRules(),
                    Formatting.None);
                string body = "{\"rules\":" + rulesJson + "}";
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                string response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                    "Content-Length: " + bodyBytes.Length + "\r\nConnection: close\r\n\r\n";
                stream.Write(Encoding.ASCII.GetBytes(response), 0, response.Length);
                stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();
                Plugin.Logger.LogInfo(
                    $"/sbrules 下发房间 {roomId} 规则（赛制 {room.Rules?.CustomFormatId ?? "unlimited"}）");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"/sbrules 序列化规则失败: {ex.Message}");
                WriteHttpError(stream, 500, "Internal Error");
            }
        }

        /// <summary>
        /// 处理 GET /sbfp?files={json}：客机上报「卡组涉及的 mod 卡文件指纹表」。
        /// 房主表已在时立即比对——一致回 {"ok":true}；不一致回 {"ok":false,
        /// "message":原因}（客机选卡失败并弹窗），并记录原因让开战终检一并拦截。
        /// 不走 /sbjoin /sbrules 的共享限速：换卡组重选是正常操作，且本端点
        /// 无状态膨胀（战斗网本身是每房临时密钥网，能到达即已通过入网核对）。
        /// </summary>
        private void HandleFingerprintReport(NetworkStream stream, string requestTarget, TcpClient client)
        {
            Dictionary<string, string> query = ParseQuery(ExtractQuery(requestTarget));

            // 端点自带一次"轻鉴权"：必须携带一个当前活跃房间的房号。合法客机
            // 本来就知道房号；没有它，任何扫到端口的人都能覆写指纹比对状态、
            // 让房主开不了战（MOD_CARD_MISMATCH 卡死开战）。
            string reportedRoom = GetQuery(query, "id");
            GameRoom room = string.IsNullOrEmpty(reportedRoom) ? null : _rooms.GetRoom(reportedRoom);
            if (room == null)
            {
                Plugin.Logger.LogWarning(
                    $"/sbfp 拒绝：房号缺失或不在线（{(string.IsNullOrEmpty(reportedRoom) ? "<none>" : "不在线")}）");
                WriteHttpError(stream, 404, "Not Found");
                return;
            }

            string filesJson = GetQuery(query, "files");
            Dictionary<string, string> table;
            try
            {
                table = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(filesJson)
                    ?? new Dictionary<string, string>();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"/sbfp 指纹表解析失败: {ex.Message}");
                WriteHttpError(stream, 400, "Bad Request");
                return;
            }

            // 客机的插件版本：开战闸门用它拦住「两端 dll 不同版」的组合。
            // 旧版本客机不发 ver，这里登记为 null，闸门只放行不拦截。
            OnlineRuntime.ReportGuestVersion(GetQuery(query, "ver"));

            Plugin.Logger.LogInfo(
                $"/sbfp 收到客机指纹表（{table.Count} 张涉及卡的定义）");
            bool ok = OnlineRuntime.ReportGuestDeckFingerprints(table, out string reason);

            // 关键自愈：客机的指纹表可能晚于双方的 InitRoomBattle 到达。此前那种
            // 情况会让开战终检在 HandleInitRoomBattle 里静默 return 后再无下文
            //（2026-10-09 卡死事故）。这里到表后立刻重跑一次终检，条件齐了就开战。
            if (ok)
                TryStartRoomBattle(room);

            string body = ok
                ? "{\"ok\":true}"
                : "{\"ok\":false,\"message\":" +
                  Newtonsoft.Json.JsonConvert.SerializeObject(reason ?? "mod 卡数据不一致") + "}";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\nConnection: close\r\n\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response), 0, response.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        private bool AllowJoinQuery(string remoteIp)
        {
            // IPv6 客户端每次请求都可以换源地址（隐私扩展），按整 IP 限流形同虚设：
            // 聚合到 /64 前缀再限。IPv4 仍按整 IP。
            string bucket = remoteIp;
            if (!string.IsNullOrEmpty(bucket) && bucket.Contains(":"))
            {
                string addr = bucket.TrimStart('[').TrimEnd(']');
                int scope = addr.IndexOf('%');
                if (scope >= 0)
                    addr = addr.Substring(0, scope);
                string[] hextets = addr.Split(':');
                bucket = "/64:" + string.Join(":", hextets, 0, Math.Min(4, hextets.Length));
            }

            DateTime now = DateTime.UtcNow;
            lock (_connectionLock)
            {
                // 伪造源 IP 刷表防内存膨胀（正常联机只有个位数 IP）：
                // 满表时先回收空桶（过期 RemoveAll 留下的），再淘汰"最旧的一次
                // 请求"，不整表清空（否则限流被周期性重置）。
                if (_joinQueryTimes.Count > 4096)
                {
                    List<string> empties = null;
                    foreach (KeyValuePair<string, List<DateTime>> entry in _joinQueryTimes)
                    {
                        if (entry.Value.Count == 0)
                            (empties ?? (empties = new List<string>())).Add(entry.Key);
                    }
                    if (empties != null)
                    {
                        foreach (string key in empties)
                            _joinQueryTimes.Remove(key);
                    }
                }
                if (_joinQueryTimes.Count > 4096)
                {
                    string oldest = null;
                    DateTime oldestTime = DateTime.MaxValue;
                    foreach (KeyValuePair<string, List<DateTime>> entry in _joinQueryTimes)
                    {
                        if (entry.Value.Count > 0 && entry.Value[0] < oldestTime)
                        {
                            oldestTime = entry.Value[0];
                            oldest = entry.Key;
                        }
                    }
                    if (oldest != null)
                        _joinQueryTimes.Remove(oldest);
                }

                if (!_joinQueryTimes.TryGetValue(bucket, out List<DateTime> times))
                {
                    times = new List<DateTime>();
                    _joinQueryTimes[bucket] = times;
                }
                times.RemoveAll(t => (now - t).TotalHours >= 1.0);
                if (times.Count >= 30)
                    return false;
                int recentMinute = 0;
                foreach (DateTime t in times)
                {
                    if ((now - t).TotalMinutes < 1.0)
                        recentMinute++;
                }
                if (recentMinute >= 5)
                    return false;
                times.Add(now);
                return true;
            }
        }

        private static void WriteHttpError(NetworkStream stream, int statusCode, string reason)
        {
            string response = $"HTTP/1.1 {statusCode} {reason}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(response);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
