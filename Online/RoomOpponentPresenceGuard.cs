using System;
using System.Reflection;
using HarmonyLib;
using Wizard.RoomMatch;

namespace Shadowbus
{
    /// <summary>
    /// 对战室「对手存在」状态守卫：房间 UI 刷新时补一次 <c>SetExistOpponent</c>。
    ///
    /// ★根因（2026-10-12 实测，源码级确证）
    ///
    /// `RoomBase._isExistOppo` 决定了两件事：准备按钮能否切到「取消准备」
    /// （`UpdateReadyButton` 要求 `IsExistOppo &amp;&amp; _isReady`），以及对手存活检测是否启动。
    /// 它**只有三个写入点**：
    /// <code>
    /// // 524144  SetupFirstOnly()      —— 进入房间场景时按当时已知的对手判定
    /// SetExistOpponent(ConnectController.OppoCtrl.Target.IsValid, enableEventCall: false);
    /// // 524356  SetupReturnFromBattle() —— 战后返回房间，无条件 true
    /// SetExistOpponent(exist: true, enableEventCall: false);
    /// // 525462  对手 Player 的 OnEnterRoom 事件 —— 收到对手 RoomEntry 时
    /// SetExistOpponent(exist: true, enableEventCall: true);
    /// </code>
    ///
    /// 而 `PlayerControllerForOpponent.OnReceived` 开头有一道门：
    /// <code>
    /// private bool _isNotPlayReceive = true;          // 520386
    /// private void OnReceived(...) { if (_isNotPlayReceive) return; ... }   // 520617
    /// // 520415  OnRoomInitializeStart() → _isNotPlayReceive = true
    /// // 520973  StartReceive()          → _isNotPlayReceive = false
    /// </code>
    /// `RoomBase.Setup()` 在**一开始**调 `OnRoomInitializeStart()`、在**最后一步**才调
    /// `StartReceive()`（524193 / 524240）。也就是说：**整个房间场景初始化期间，
    /// 对手的消息全部被这道门静默丢弃。**
    ///
    /// 房主之所以没事，是因为它的房间场景早就建好了（`StartReceive` 已跑过），
    /// 客机的 RoomEntry 到达时门已经打开。
    ///
    /// 客机则是「先加入、再建场景」：本模组的 `SendOpponentSnapshot` 在客机自己的
    /// RoomEntry 回执之后立刻发出，正好落在客机的场景初始化窗口里 ⇒ 被丢弃 ⇒
    /// `OnEnterRoom` 事件永不触发 ⇒ `_isExistOppo` 一直是 false
    /// ⇒ 客机按「准备」时 `IsExistOppo &amp;&amp; _isReady` 不成立，按钮永远不切换。
    ///
    /// ⚠️ 2026-10-12 实测补充：只在 `StartReceive()` 之后补一次**不够** —— 那一刻
    /// `OppoCtrl.Target.ViewerId` 还是 0（对手资料是随 `OpenRoomBattleEnterRoomTask`
    /// 的响应异步落下来的，实测同一秒内才变成 111111111），判据不成立就直接跳过了。
    /// 所以真正的挂点选在 **`RoomBase.UpdateReadyButton`**：它正是「按钮该显示成什么样」
    /// 的计算处，对手资料必然已经就位；在这里纠正标志位并**同步重刷一次按钮**，
    /// 就与消息到达的先后完全无关了。
    ///
    /// 只动 `_isExistOppo` 这一个标志位，不碰技能、不碰牌局、不改任何卡牌效果。
    /// </summary>
    internal static class RoomOpponentPresenceGuard
    {
        private static MethodInfo _setExistOpponent;
        private static MethodInfo _updateReadyButton;
        private static bool _reflectionFailed;
        private static int _logs;

        /// <summary>重入保护：补调会触发 UI 刷新、UI 刷新又会回到本方法。</summary>
        private static bool _applying;

        /// <summary>
        /// 主挂点：按钮状态每次被计算时都核对一遍「对手到底在不在」。
        /// 这是唯一与消息到达时序无关的位置 —— 对手资料一定已经就位。
        /// </summary>
        [HarmonyPatch(typeof(RoomBase), "UpdateReadyButton")]
        [HarmonyPostfix]
        private static void UpdateReadyButtonPostfix(RoomBase __instance)
        {
            EnsureOpponentPresent(__instance);
        }

        /// <summary>次挂点：房间场景初始化结束（接收门刚打开）。覆盖对手资料已经就位的机器。</summary>
        [HarmonyPatch(typeof(PlayerControllerForOpponent), "StartReceive")]
        [HarmonyPostfix]
        private static void StartReceivePostfix(PlayerControllerForOpponent __instance)
        {
            EnsureOpponentPresent(RoomBase.GetInstance());
        }

        private static void EnsureOpponentPresent(RoomBase room)
        {
            if (_applying || room == null || !Server.OnlineRuntime.IsEnabled)
            {
                return;
            }

            try
            {
                if (room.IsExistOppo)
                {
                    return;
                }

                // 观战席不是对局方，不该被标记成「对手存在」（原版在这里也是提前 return 的）。
                if (room.OwnRole == RoomConnectController.PositionMode.WATCHER)
                {
                    return;
                }

                RoomConnectController controller = RoomBase.ConnectController;
                Player opponent = controller?.OppoCtrl?.Target;
                if (opponent == null || !opponent.IsValid)
                {
                    // 对手真的还没进来（或已经离开，ExitRoom 会把 ViewerId 清零）——保持原样。
                    return;
                }

                if (!EnsureReflection())
                {
                    return;
                }

                _applying = true;
                try
                {
                    _setExistOpponent.Invoke(room, new object[] { true, true });
                    // 同步重刷一次：原调用已经把按钮设成了「准备」，必须立刻纠正过来，
                    // 不能等 OnChangeExistOpponent → UpdateUI() 那条异步资源加载路径。
                    _updateReadyButton?.Invoke(room, null);

                    if (_logs++ < 10)
                    {
                        // 这是**自愈成功**的记录，不是故障：补调已经完成，按钮状态已纠正。
                        // 用 Info 级别，避免每次开房都被当成错误去追。
                        Plugin.Logger.LogInfo(
                            "[RoomPresence] 已自动补正对手存在状态：房间 UI 刷新时 IsExistOppo 仍为 false，" +
                            $"但对手已就位（viewerId={opponent.ViewerId}），已补调 SetExistOpponent(true) 并重刷按钮。" +
                            "成因：客机的对手 RoomEntry 落在 `_isNotPlayReceive` 窗口内被丢弃" +
                            "（RoomBase.Setup 期间接收门关闭）；不补的话「准备」按钮永远切不到「取消准备」。");
                    }
                }
                finally
                {
                    _applying = false;
                }
            }
            catch (Exception exception)
            {
                _applying = false;
                Plugin.Logger.LogDebug("[RoomPresence] 补调 SetExistOpponent 失败（忽略）：" + exception.Message);
            }
        }

        private static bool EnsureReflection()
        {
            if (_reflectionFailed)
            {
                return false;
            }

            if (_setExistOpponent != null)
            {
                return true;
            }

            _setExistOpponent = AccessTools.Method(
                typeof(RoomBase),
                "SetExistOpponent",
                new[] { typeof(bool), typeof(bool) });
            _updateReadyButton = AccessTools.Method(typeof(RoomBase), "UpdateReadyButton");

            if (_setExistOpponent == null)
            {
                _reflectionFailed = true;
                Plugin.Logger.LogWarning(
                    "[RoomPresence] 找不到 RoomBase.SetExistOpponent(bool,bool)，" +
                    "对手存在状态守卫已停用（客机准备按钮会卡住）。");
                return false;
            }

            return true;
        }
    }
}
