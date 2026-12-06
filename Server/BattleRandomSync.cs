using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Wizard;

namespace Shadowbus.Server
{
    /// <summary>
    /// 官方服务端专有字段 `spin` 的下发与消费。
    ///
    /// 背景：两端各自持有 `BattleManagerBase._stableRandom`
    /// （`new System.Random(contentsCreator.RandomSeed)`，seed 来自 setup 的
    /// battleSeed），抽牌（`LotteryRandomDrawCard` → `SkillRandomSelectFilter`）
    /// 与大量卡效随机（`Skill_damage` / `Skill_random_array` / `RegisterLotCardBase` …）
    /// 都在本地算。官方服务端转发动作消息时会补一个 `spin`，接收端在
    /// `OperateReceive.StartOperate` 里先空转 `spin` 次 `StableRandomDouble()`，
    /// 再把两端随机流拉回同一拍。我们的 mod 从不写这个字段，于是两端一旦错拍
    /// 就永久错下去——客机替主机抽牌会抽到主机已经打出的牌，进而
    /// `GetCardPlaceState` 报 Deck、`OperateReceiveChecker` 判 notHandCard。
    ///
    /// 本类做两件事：
    /// 1) 发送端（本机客户端，主机/客机都算）：在动作消息出站时把
    ///    「上一个同步点的稳定随机计数」写进 `spin`。之所以报上一个同步点而不是
    ///    当前值：PlayActions 的 emit 点在 `ActionProcessor.OnAfterPlayCard`
    ///    （效果已结算完），TurnStart 的 emit 点在 `BattlePlayerBase` 的
    ///    回合开始抽牌之后——两者都是「动作已消费完随机」的时刻。而接收端
    ///    需要的是「发送端开始结算这个动作之前」的计数（它在 spin 之后才自己
    ///    结算/抽牌）。上一个同步点的计数正好等于那个值。
    /// 2) 接收端：`StartOperate` 里把绝对值换算成本机还差多少
    ///    （`max(0, 上报值 - 本机计数)`），只前进不回退，天然自校正。
    /// </summary>
    internal static class BattleRandomSync
    {
        /// <summary>发送端：上一个同步点的稳定随机计数。</summary>
        private static int _lastSyncCount;

        /// <summary>上一个同步点所属的 BattleManager 实例，换局时清零。</summary>
        private static BattleManagerBase _lastSyncOwner;

        private static readonly FieldInfo CountField =
            AccessTools.Field(typeof(BattleManagerBase), "stableRandomCount");

        /// <summary>
        /// 较新版本（国服 Android v11.9.5 实测）把稳定随机计数做成了**公开属性**
        /// `BattleManagerBase.BattleRandomCount { get; }`，另有
        /// `ResetStableRandomCount(int)` 公开写入口。本工程当前目标版本（PC）**没有**
        /// 这两个成员，故这里做**前向兼容**：属性存在就优先用它（公开 API 比私有字段
        /// 反射稳），否则回退到字段反射。两者语义相同（读同一个计数器）。
        /// </summary>
        private static readonly PropertyInfo CountProperty =
            AccessTools.Property(typeof(BattleManagerBase), "BattleRandomCount");

        /// <summary>一次性记录当前实际使用的读取来源，便于日志判断跑在哪条路径上。</summary>
        private static bool _loggedSource;

        internal static bool IsEnabled => OnlineRuntime.IsEnabled;

        /// <summary>读取本机当前的稳定随机计数（优先公开属性，回退私有字段）。</summary>
        internal static int LocalCount()
        {
            BattleManagerBase mgr = BattleManagerBase.GetIns();
            if (mgr == null)
                return 0;
            try
            {
                if (CountProperty != null)
                {
                    if (!_loggedSource)
                    {
                        _loggedSource = true;
                        Plugin.Logger.LogInfo(
                            "[SpinSync] 随机计数来源：公开属性 BattleRandomCount（较新版本）");
                    }
                    return (int)CountProperty.GetValue(mgr, null);
                }
                if (CountField == null)
                    return 0;
                if (!_loggedSource)
                {
                    _loggedSource = true;
                    Plugin.Logger.LogInfo(
                        "[SpinSync] 随机计数来源：反射字段 stableRandomCount（当前目标版本）");
                }
                return (int)CountField.GetValue(mgr);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 需要携带 spin 的动作消息。刻意排除：
        /// - Judge：会被服务端回送给发送方本人，发送方自己 spin 自己会把流带偏；
        /// - Retire / BattleFinish / Echo：终局或纯回执，接收端不结算随机。
        /// </summary>
        internal static bool CarriesSpin(NetworkBattleDefine.NetworkBattleURI uri)
        {
            switch (uri)
            {
                case NetworkBattleDefine.NetworkBattleURI.TurnStart:
                case NetworkBattleDefine.NetworkBattleURI.PlayActions:
                case NetworkBattleDefine.NetworkBattleURI.TurnEndActions:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 发送端取本次要上报的值：上一个同步点的计数，并把同步点推进到当前值。
        /// </summary>
        internal static int TakeSyncCount()
        {
            BattleManagerBase mgr = BattleManagerBase.GetIns();
            if (!ReferenceEquals(mgr, _lastSyncOwner))
            {
                // 换了一局（新的 BattleManager 实例）：同步点从 0 重新起算。
                _lastSyncOwner = mgr;
                _lastSyncCount = 0;
            }

            int reported = _lastSyncCount;
            _lastSyncCount = LocalCount();
            return reported;
        }

        /// <summary>
        /// 接收端把上报的绝对计数换算成本机需要空转的次数。
        /// 只前进不回退：本机已经超过上报值时返回 0。
        /// </summary>
        internal static int ResolveSpin(int reported)
        {
            if (reported <= 0)
                return 0;
            int local = LocalCount();
            int delta = reported - local;
            return delta > 0 ? delta : 0;
        }
    }

    /// <summary>
    /// 发送端：给动作消息补上官方服务端才会补的 `spin` 字段。
    /// </summary>
    [HarmonyPatch(
        typeof(RealTimeNetworkAgent),
        nameof(RealTimeNetworkAgent.EmitMsgPack),
        new[]
        {
            typeof(NetworkBattleDefine.NetworkBattleURI),
            typeof(Dictionary<string, object>),
            typeof(Action),
            typeof(bool),
            typeof(int),
            typeof(bool),
            typeof(bool)
        })]
    internal static class BattleRandomSpinAttachPatch
    {
        private const string SpinKey = "spin";

        [HarmonyPrefix]
        private static void Prefix(
            NetworkBattleDefine.NetworkBattleURI uri,
            ref Dictionary<string, object> info)
        {
            try
            {
                if (!BattleRandomSync.IsEnabled || !BattleRandomSync.CarriesSpin(uri))
                    return;

                int spin = BattleRandomSync.TakeSyncCount();
                info = info ?? new Dictionary<string, object>();
                info[SpinKey] = spin;
                Plugin.Logger.LogInfo(
                    $"[SpinSync] 出站 {uri}：spin={spin}，" +
                    $"本机随机计数={BattleRandomSync.LocalCount()}");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[SpinSync] 附加 spin 失败：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 接收端：把上报的绝对计数换算成本机需要空转的次数，交给原版
    /// `OperateReceive.StartOperate` 去空转。这里是接收端唯一在结算前
    /// 还能改随机流位置的地方。
    /// </summary>
    [HarmonyPatch(typeof(OperateReceive), "StartOperate")]
    internal static class BattleRandomSpinConsumePatch
    {
        [HarmonyPrefix]
        private static void Prefix(NetworkBattleReceiver.ReceiveData receivedData)
        {
            try
            {
                if (!BattleRandomSync.IsEnabled || receivedData == null || receivedData.spin <= 0)
                    return;

                int reported = receivedData.spin;
                int resolved = BattleRandomSync.ResolveSpin(reported);
                receivedData.spin = resolved;
                Plugin.Logger.LogInfo(
                    $"[SpinSync] 入站 {receivedData.dataUri}：上报 spin={reported}，" +
                    $"本机随机计数={BattleRandomSync.LocalCount()} → 空转 {resolved}");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[SpinSync] 换算 spin 失败：{ex.Message}");
            }
        }
    }
}
