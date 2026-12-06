using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Wizard.RoomMatch;

namespace Shadowbus
{
    /// <summary>
    /// 对战室「准备 / 取消准备」按钮的显示守卫与诊断。
    ///
    /// 症状（2026-10-12 实测）：只有房主能来回切换这个按钮，客机按了之后按钮不变
    /// （于是玩家反复点、反复发 SetupComplete，却一次 SetupCancel 都发不出来）。
    ///
    /// 源码依据（反编译 Assembly-CSharp）：
    /// <code>
    /// private void UpdateReadyButton()
    /// {
    ///     bool flag = true;
    ///     if (IsExistOppo &amp;&amp; _isReady) { flag = false; }   // 524072
    ///     m_btnReady.gameObject.SetActive(flag);
    ///     m_btnCancelReady.gameObject.SetActive(!flag);
    /// }
    /// </code>
    /// 也就是说按钮要切到「取消准备」，必须同时满足 <c>IsExistOppo</c> 与 <c>_isReady</c>。
    /// 而 <c>_isReady</c> 由 <c>SetReady(bool)</c> 写入、<c>SetReady</c> 又只从
    /// <c>OnBtnReady</c>（点准备）与 <c>SuccessCancelReady</c>（服务器回执取消成功）走。
    ///
    /// <c>OnChangeReady(ready)</c> 是 <c>SetReady</c> 的末尾回调，基类实现是
    /// <c>UpdateUI()</c> —— 那是一条**异步**路径：<c>UpdateUI()</c> 只是置一个请求位，
    /// 真正的 <c>UpdateUIBody() → UpdateReadyButton()</c> 要等
    /// <c>RunUpdateUIRequest()</c> 里的 <c>LoadAssetGroupAsync</c> 回调。
    /// 资源组一旦加载不出来/回调不来，按钮就永远停在按下前的样子。
    ///
    /// 因此这里做两件事，都不碰任何玩法逻辑：
    ///   1. **诊断**：把 <c>IsExistOppo</c> / <c>_isReady</c> / 对手 ViewerId 打出来，
    ///      一次复现就能判定到底是哪个条件没满足；
    ///   2. **兜底刷新**：在 <c>OnChangeReady</c> 之后同步补调一次
    ///      <c>UpdateReadyButton()</c>，绕开那条可能不回来的异步资源加载。
    ///      <c>UpdateReadyButton</c> 本身是幂等的（只按标志位设 Active），
    ///      多调一次不会改变任何状态。
    ///
    /// ⚠️ 日志只在**状态变化**时打。`UpdateReadyButton` 会被房间 UI 频繁调用，
    /// 每次都写日志文件本身就是一次磁盘 I/O，反而会给按钮加上卡顿。
    /// </summary>
    internal static class RoomReadyButtonGuard
    {
        private static FieldInfo _isReadyField;
        private static FieldInfo _isExistOppoField;
        private static MethodInfo _updateReadyButton;
        private static bool _reflectionFailed;
        private static int _logs;

        /// <summary>上一次打过日志的状态签名（避免高频刷日志）。</summary>
        private static string _lastSignature;

        /// <summary>每次刷新按钮时记一次状态（仅在状态变化时落盘）。</summary>
        [HarmonyPatch(typeof(RoomBase), "UpdateReadyButton")]
        [HarmonyPostfix]
        private static void UpdateReadyButtonPostfix(RoomBase __instance)
        {
            LogState(__instance, "UpdateReadyButton");
        }

        /// <summary>SetReady 的末尾回调：诊断 + 同步兜底刷新一次按钮。</summary>
        [HarmonyPatch(typeof(RoomBase), "OnChangeReady")]
        [HarmonyPostfix]
        private static void OnChangeReadyPostfix(RoomBase __instance, bool ready)
        {
            LogState(__instance, "OnChangeReady(" + ready + ")");
            ForceRefresh(__instance);
        }

        private static void ForceRefresh(RoomBase room)
        {
            if (room == null || !Server.OnlineRuntime.IsEnabled)
            {
                return;
            }

            try
            {
                if (!EnsureReflection())
                {
                    return;
                }

                _updateReadyButton.Invoke(room, null);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug(
                    "[RoomReady] 兜底刷新准备按钮失败（忽略）：" + exception.Message);
            }
        }

        private static void LogState(RoomBase room, string where)
        {
            if (room == null || !Server.OnlineRuntime.IsEnabled || _logs >= 60)
            {
                return;
            }

            try
            {
                if (!EnsureReflection())
                {
                    return;
                }

                bool isReady = (bool)_isReadyField.GetValue(room);
                bool isExistOppo = (bool)_isExistOppoField.GetValue(room);
                int oppoViewerId = 0;
                bool hasSelectedDeck = false;
                try
                {
                    var controller = RoomBase.ConnectController;
                    if (controller != null)
                    {
                        oppoViewerId = controller.OppoCtrl?.Target?.ViewerId ?? 0;
                        hasSelectedDeck = controller.OwnCtrl?.Target?.SelectedDeck != null;
                    }
                }
                catch
                {
                    // 房间控制器还没就绪时只打已知字段。
                }

                // 只在状态真的变了才落盘：这个方法会被房间 UI 高频调用。
                string signature = $"{isReady}|{isExistOppo}|{oppoViewerId}|{hasSelectedDeck}";
                if (string.Equals(signature, _lastSignature, StringComparison.Ordinal))
                {
                    return;
                }

                _lastSignature = signature;
                _logs++;
                Plugin.Logger.LogInfo(
                    $"[RoomReady] {where}：_isReady={isReady}, IsExistOppo={isExistOppo}, " +
                    $"对手ViewerId={oppoViewerId}, 已选卡组={hasSelectedDeck} " +
                    $"（按钮切到「取消准备」需要 IsExistOppo && _isReady 同时为真）");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug("[RoomReady] 读取准备按钮状态失败（忽略）：" + exception.Message);
            }
        }

        /// <summary>上一次「按下准备」的时刻（诊断用：量服务器回执的往返）。</summary>
        private static long _readyRequestedTicks;

        private static int _msLogs;
        private static int _ungreyLogs;
        private static FieldInfo _btnCancelReadyField;
        private static bool _ungreyReflectionFailed;

        /// <summary>
        /// 按「准备」后**立即解除**「取消准备」按钮的置灰。
        ///
        /// ★2026-10-12 实测：按钮能切了，但「一卡一卡的、按下去要等好几秒才能切换回来」。
        /// 源码依据（反编译 524903-524920 / 525205-525216）：
        /// <code>
        /// // SetReady(true)
        /// UIManager.SetObjectToGrey(m_btnCancelReady.gameObject, b: true);          // 压灰
        /// _waitCancelReady = StartCoroutine(WaitCancelReadyCoroutine());
        /// // WaitCancelReadyCoroutine()
        /// while (timer &lt;= 1f || !_isReceiveSetupComplete) { timer += Time.deltaTime; yield return null; }
        /// UIManager.SetObjectToGrey(m_btnCancelReady.gameObject, b: false);        // 才解灰
        /// </code>
        /// 两个条件：① 累计 `Time.deltaTime` 超过 1 秒；② 收到服务器的「已准备」回执。
        /// 而 `Time.deltaTime` 被 `Time.maximumDeltaTime`（默认 0.333s）**钳住** ——
        /// 主线程一卡（房间 UI 每次刷新都会 `LoadAssetGroupAsync` 一批卡套/皮肤贴图），
        /// 一帧只能贡献 0.333 秒 ⇒ 这个「1 秒」会被拖成**好几秒真实时间**。
        ///
        /// 本模组的服务器就在房主本机、回执是毫秒级，那 1 秒纯粹是白等；
        /// 所以这里在 `SetReady(true)` 之后直接把灰解掉。**只动按钮的显示态**，
        /// 不碰 `_isReady` / `_isReceiveSetupComplete` / 任何玩法逻辑。
        /// </summary>
        [HarmonyPatch(typeof(RoomBase), "SetReady")]
        [HarmonyPostfix]
        private static void SetReadyPostfix(RoomBase __instance, bool ready)
        {
            if (!ready)
            {
                return;
            }

            _readyRequestedTicks = DateTime.UtcNow.Ticks;
            UngreyCancelButton(__instance);
        }

        /// <summary>服务器「已准备」回执到达 —— 量一下往返耗时，便于判断是不是回执慢。</summary>
        [HarmonyPatch(typeof(PlayerController), nameof(PlayerController.ReceiveSelfSetupComplete))]
        [HarmonyPostfix]
        private static void ReceiveSelfSetupCompletePostfix()
        {
            if (_readyRequestedTicks == 0 || _msLogs >= 20)
            {
                return;
            }

            double ms = (DateTime.UtcNow - new DateTime(_readyRequestedTicks)).TotalMilliseconds;
            _readyRequestedTicks = 0;
            _msLogs++;
            Plugin.Logger.LogInfo(
                $"[RoomReady] 服务器「已准备」回执到达：距按下准备 {ms:F0} ms" +
                "（原版要等它 + 至少 1 秒累计 deltaTime 才解灰；主线程卡顿时 deltaTime 被钳到 0.33s，会拖成好几秒）");
        }

        private static void UngreyCancelButton(RoomBase room)
        {
            if (room == null || _ungreyReflectionFailed)
            {
                return;
            }

            try
            {
                if (_btnCancelReadyField == null)
                {
                    _btnCancelReadyField = AccessTools.Field(typeof(RoomBase), "m_btnCancelReady");
                    if (_btnCancelReadyField == null)
                    {
                        _ungreyReflectionFailed = true;
                        Plugin.Logger.LogWarning(
                            "[RoomReady] 找不到 RoomBase.m_btnCancelReady，立即解灰已停用" +
                            "（按钮仍能用，只是按下后要等几秒才可点）。");
                        return;
                    }
                }

                var sprite = _btnCancelReadyField.GetValue(room) as Component;
                if (sprite == null)
                {
                    return;
                }

                UIManager.SetObjectToGrey(sprite.gameObject, false);
                if (_ungreyLogs++ < 20)
                {
                    Plugin.Logger.LogInfo(
                        "[RoomReady] 已立即解除「取消准备」按钮置灰（原版要等 1 秒累计 deltaTime + 服务器回执）。");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug("[RoomReady] 解除按钮置灰失败（忽略）：" + exception.Message);
            }
        }

        private static bool EnsureReflection()
        {
            if (_reflectionFailed)
            {
                return false;
            }

            if (_isReadyField != null && _isExistOppoField != null && _updateReadyButton != null)
            {
                return true;
            }

            _isReadyField = AccessTools.Field(typeof(RoomBase), "_isReady");
            _isExistOppoField = AccessTools.Field(typeof(RoomBase), "_isExistOppo");
            _updateReadyButton = AccessTools.Method(typeof(RoomBase), "UpdateReadyButton");

            if (_isReadyField == null || _isExistOppoField == null || _updateReadyButton == null)
            {
                _reflectionFailed = true;
                Plugin.Logger.LogWarning(
                    "[RoomReady] 找不到 RoomBase 的 _isReady/_isExistOppo/UpdateReadyButton，" +
                    "准备按钮诊断与兜底刷新已停用。");
                return false;
            }

            return true;
        }
    }
}
