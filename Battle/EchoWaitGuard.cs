using System;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// isEchoWait 死锁守护（联机防"永久卡死"的客户端兜底）。
    ///
    /// 原版机制：客户端处理"对手出牌/融合/激奏"时先把
    /// NetworkBattleData.isEchoWait 置 true，本地动画播完后由
    /// SendEcho(receivedCard, actionType) 清掉标志并回复对端 Echo；
    /// IsPlayReceiveDataOk() 在此期间拒绝消费队列里的任何后续消息。
    ///
    /// 死锁成因：这条链上任何一步抛异常（实测最常见：服务器侧暗卡身份
    /// 未解析出来，接收方卡对象为 null，SendEcho 里 receivedCard.Index
    /// 先空引用、还没走到清标志那行），isEchoWait 就永远为 true——
    /// 该客户端从此静默不消费任何消息，呈现为"对方不动/自己完全卡死"。
    ///
    /// 本守护每 0.5 秒巡检：isEchoWait 连续为 true 超过阈值时，强制清标志
    /// 并走官方通道补发 Echo，把"永久卡死"降级为"跳过一张卡的动画、对局继续"，
    /// 并留下可诊断日志。
    ///
    /// ⚠️ 2026-10-16 两处修正（房间 786951 实测）：
    ///
    /// 1. 补发的索引**不能再传 -1**。`SendCardDataMaker.MakeEchoData`(167141) 在
    ///    `playCardIdx == -1` 时把 `playCardObj` 留成 null，紧接着
    ///    `InsertionTransformData`(167602) 读 `playCardObj.CardId` —— 只要本手带
    ///    keyAction 且不是「只有一个 BurialRate」（也就是**除了纯埋葬以外的一切打出**），
    ///    就必然空引用。实测那一局的日志就是
    ///    `[EchoWaitGuard] 补发 Echo 失败: Object reference not set to an instance of an object`
    ///    ——兜底 Echo 从来没发出去过，只有标志被清了。现在改成**先用真实出牌索引**
    ///    （`received.playCardIndex`），失败才退回 -1。
    ///
    /// 2. 阈值 15 秒 → 5 秒。`isEchoWait` 的正常存活窗口只是「等回放 vfx 轮到执行」，
    ///    通常几百毫秒；15 秒对玩家就是"卡死"。
    ///
    /// 真正的根治在 <see cref="ReplayEchoGuard"/>（把清标志提到任何判断之前 +
    /// 回放异常兜底），本守护只是第二层网。
    /// </summary>
    internal static class EchoWaitGuard
    {
        private const int StuckMilliseconds = 5000;
        private const int IntervalMilliseconds = 500;

        private static int _sinceTickCount;
        private static int _nextCheckTickCount;

        /// <summary>本局已经强制解锁过多少次（第 2 次起就是「真卡死」而不是「慢」）。</summary>
        private static int _stuckCount;

        public static void Tick()
        {
            int now = Environment.TickCount;
            if (now < _nextCheckTickCount)
                return;
            _nextCheckTickCount = now + IntervalMilliseconds;

            BattleManagerBase battle = BattleManagerBase.GetIns();
            NetworkBattleManagerBase manager = battle as NetworkBattleManagerBase;
            if (manager == null || manager.networkBattleData == null)
            {
                Reset();
                return;
            }

            NetworkBattleData data = manager.networkBattleData;
            if (!data.isEchoWait)
            {
                Reset();
                return;
            }

            if (_sinceTickCount == 0)
            {
                _sinceTickCount = now;
                return;
            }

            if (now - _sinceTickCount < StuckMilliseconds)
                return;

            _sinceTickCount = 0;
            NetworkBattleReceiver.ReceiveData received = null;
            try
            {
                received = data.GetReceiveData();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[EchoWaitGuard] 读取接收数据失败: {ex.Message}");
            }

            string uri = data.nowReceiveUri.ToString();
            int playIndex = received?.playCardIndex ?? -1;
            NetworkBattleDefine.PlayActionType actionType =
                received?.actionType ?? NetworkBattleDefine.PlayActionType.NONE;

            bool doubleStuck = _stuckCount++ > 0;
            Plugin.Logger.LogWarning(
                $"[EchoWaitGuard] isEchoWait 已连续卡住 {StuckMilliseconds / 1000} 秒" +
                $"（uri={uri}, actionType={actionType}, playCardIndex={playIndex}）。" +
                "强制解锁并补发 Echo，对局继续（该卡动画被跳过）。" +
                (doubleStuck
                    ? "⚠️ 本局第 2 次以上出现，说明回放本身确实卡住了，" +
                      "请看同一时刻的 [ReplayGuard] PlayActionMove 行（解析卡/解析目标/" +
                      "burialRate 全在那里），那才是根因。"
                    : "根因见同一时刻的 [ReplayGuard] 诊断行。"));

            try
            {
                data.isEchoWait = false;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[EchoWaitGuard] 清除 isEchoWait 失败: {ex.Message}");
                return;
            }

            // ⚠️ 必须用**真实出牌索引**：`-1` 会让 `MakeEchoData` 把 playCardObj 留成 null，
            // 随后 `InsertionTransformData` 读 `playCardObj.CardId` 必然空引用（见类注释）。
            bool sent = TryEcho(manager, playIndex, actionType);
            if (!sent && playIndex != -1)
                TryEcho(manager, -1, actionType);
        }

        /// <summary>
        /// 走官方通道补发一次 Echo，任何异常都只记一行日志并返回 false
        /// （`MakeEchoData` 内部会抛空引用，必须由调用方兜住）。
        /// </summary>
        private static bool TryEcho(
            NetworkBattleManagerBase manager,
            int playIndex,
            NetworkBattleDefine.PlayActionType actionType)
        {
            try
            {
                manager.SendEcho(playIndex, actionType);
                Plugin.Logger.LogInfo(
                    $"[EchoWaitGuard] 已以索引 {playIndex} 补发 Echo（对局继续）。");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning(
                    $"[EchoWaitGuard] 以索引 {playIndex} 补发 Echo 失败: {ex.Message}");
                return false;
            }
        }

        private static void Reset()
        {
            _sinceTickCount = 0;
        }
    }
}
