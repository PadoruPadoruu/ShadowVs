using System;
using System.Reflection;
using BestHTTP.SocketIO;
using HarmonyLib;

namespace Shadowbus
{
    /// <summary>
    /// 客户端 socket.io 心跳容错：放宽「主线程停顿多久才算连接已死」的阈值。
    ///
    /// ★根因（2026-10-12 实测，源码级确证）
    ///
    /// 游戏自带的 BestHTTP socket.io 客户端把心跳参数**硬编码**在
    /// <c>HandshakeData.Parse</c> 里，**完全不读服务端握手报文里的值**：
    /// <code>
    /// // BestHTTP.SocketIO.HandshakeData.Parse(string)
    /// Sid = GetString(dictionary, "sid");
    /// Upgrades = GetStringList(dictionary, "upgrades");
    /// PingInterval = TimeSpan.FromMilliseconds(2000.0);   // 硬编码，与握手无关
    /// PingTimeout  = TimeSpan.FromMilliseconds(5000.0);   // 硬编码
    /// </code>
    /// 而客户端的心跳循环（<c>SocketManager.OnHeartbeatUpdate</c>）是**主线程**驱动的
    /// （<c>HTTPUpdateDelegator : MonoBehaviour</c> → <c>HTTPManager.OnUpdate()</c>
    /// → <c>HeartbeatManager.Update()</c>）：
    /// <code>
    /// transport.Poll();                                   // 收到的包在主线程里处理
    /// if (now - LastHeartbeat &gt; Handshake.PingInterval) { 发 "2"; }
    /// if (now - LastPongtime &gt; Handshake.PingTimeout) { TryToReconnect(); }
    /// </code>
    /// 于是：**只要主线程卡顿超过 5 秒**，`LastPongtime` 就来不及被新收到的 Pong 刷新
    /// ⇒ 客户端判定连接超时 ⇒ `TryToReconnect()` ⇒ 主动发 Engine.IO `41` 断开再重连。
    ///
    /// 服务端侧看到的正是 <c>[SocketIO] 客户端已断开：… (socketio_disconnect)</c>。
    ///
    /// 实测症状（房间 366111，PC=客机 / VM=房主）：
    ///   · 房主（虚拟机，慢）在收到 `Deal` 之后立刻掉线重连 —— 那一刻正是战斗场景
    ///     资源加载，主线程停顿远超 5 秒；
    ///   · 重连把房主客户端的 mulligan 状态搅乱，95 秒后它自己的
    ///     `NotMulliganEndToJudgeChecker` 触发 ⇒ 上报 `OppoNotMulliganVictory`(600)
    ///     ⇒ 服务端 `mulligan-timeout` ⇒ 客机**瞬间判负**；
    ///   · 期间界面上出现 `RoomBattle_0050`「連線狀況不穩定」——`CheckSelfDisconnect`
    ///     在自方存活计时超 16 秒时置位，而该计时同样只由主线程上的
    ///     `OnAck` / `NetworkStatus.OnAlive` 刷新；
    ///   · 玩家感知就是「主机侧卡死 + 连接状况不稳定 + 忽然投降」。
    ///
    /// 修复：把这两个阈值调到能容忍一次场景加载停顿的量级。
    /// 这**只影响客户端自认为连接已死的判定**，不改协议、不改玩法、不改任何卡牌效果；
    /// 真正的掉线仍由服务端的重连宽限期与游戏自身的存活检测负责。
    /// </summary>
    internal static class ClientHeartbeatTolerance
    {
        /// <summary>客户端发心跳的间隔（原版 2000ms）。放宽后主线程停顿期间不会额外堆积。</summary>
        private const int ClientPingIntervalMs = 10000;

        /// <summary>
        /// 客户端容忍「多久没收到 Pong」才算连接已死（原版 5000ms）。
        /// 取 60 秒：虚拟机上一次战斗场景加载 + CardMaster 资源重载足以超过 30 秒。
        /// </summary>
        private const int ClientPingTimeoutMs = 60000;

        private static MethodInfo _setPingInterval;
        private static MethodInfo _setPingTimeout;
        private static bool _reflectionFailed;
        private static int _logs;

        [HarmonyPatch(typeof(HandshakeData), nameof(HandshakeData.Parse))]
        [HarmonyPostfix]
        private static void ParsePostfix(HandshakeData __instance)
        {
            if (__instance == null)
            {
                return;
            }

            try
            {
                if (!EnsureReflection())
                {
                    return;
                }

                _setPingInterval.Invoke(
                    __instance,
                    new object[] { TimeSpan.FromMilliseconds(ClientPingIntervalMs) });
                _setPingTimeout.Invoke(
                    __instance,
                    new object[] { TimeSpan.FromMilliseconds(ClientPingTimeoutMs) });

                if (_logs++ < 5)
                {
                    Plugin.Logger.LogInfo(
                        $"[Heartbeat] 客户端心跳容错已放宽：pingInterval={ClientPingIntervalMs}ms, " +
                        $"pingTimeout={ClientPingTimeoutMs}ms" +
                        "（原版硬编码 2000/5000；主线程卡顿超过 pingTimeout 就会被客户端误判为掉线并重连）");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug("[Heartbeat] 放宽客户端心跳参数失败（忽略）：" + exception.Message);
            }
        }

        private static bool EnsureReflection()
        {
            if (_reflectionFailed)
            {
                return false;
            }

            if (_setPingInterval != null && _setPingTimeout != null)
            {
                return true;
            }

            _setPingInterval = AccessTools
                .Property(typeof(HandshakeData), "PingInterval")?
                .GetSetMethod(nonPublic: true);
            _setPingTimeout = AccessTools
                .Property(typeof(HandshakeData), "PingTimeout")?
                .GetSetMethod(nonPublic: true);

            if (_setPingInterval == null || _setPingTimeout == null)
            {
                _reflectionFailed = true;
                Plugin.Logger.LogWarning(
                    "[Heartbeat] 找不到 HandshakeData.PingInterval/PingTimeout 的 setter，" +
                    "客户端心跳容错已停用（掉线重连问题会复现）。");
                return false;
            }

            return true;
        }
    }
}
