using System;
using System.Reflection;
using HarmonyLib;
using Shadowbus.Server.Network;

namespace Shadowbus.Server
{
    /// <summary>
    /// 进房对话框适配：
    ///  - 位数 5 → 6（数字对战室 ID 长度）；
    ///  - Paste 前缀：剪贴板是对战室 ID（6 位数字，兼容旧 8 位）时跳过原生
    ///    的位数校验直接逐格填入；其余情况走原生逻辑（大会观战 5 位等）。
    /// </summary>
    [HarmonyPatch(typeof(IDInput))]
    public static class OnlineRoomInputPatch
    {
        [HarmonyPatch(nameof(IDInput.InitInputID))]
        [HarmonyPrefix]
        public static void InitInputIDPrefix(ref int maxCount)
        {
            // 进对战房/大会观战都调用 InitInputID(5)；统一加宽到 8——
            // 手输 5 位后按 OK 仍然合法，输入框只是能容纳更多位。
            if (maxCount == 5)
                maxCount = ConnectionCode.RoomIdLength;
        }

        /* StageGuestContext 的两参重载在 OnlineRuntime（=null 房号即清空） */
        [HarmonyPatch("Paste")]
        [HarmonyPrefix]
        public static bool PastePrefix(IDInput __instance)
        {
            string roomCode = ClipboardHelper.Clipboard?.Trim();
            if (string.IsNullOrEmpty(roomCode))
                return true;

            // 「房号@IPv6#节点」合成码：房号填入数字格，直连地址与房主节点清单
            // 暂存给客机脚本（保证与房主同一会合点）。
            if (roomCode.IndexOf('@') >= 0 || roomCode.IndexOf('#') >= 0 ||
                roomCode.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) ||
                roomCode.StartsWith("udp://", StringComparison.OrdinalIgnoreCase) ||
                roomCode.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                if (!OnlineRuntime.TryParseCombinedRoomCode(
                        roomCode, out string combinedId, out var endpoints, out var hostPeers, out string parseError))
                {
                    Plugin.Logger.LogWarning("[OnlineRoomInput] " + parseError);
                    OnlineRuntime.StageGuestContext(null, null);
                    return true;
                }
                OnlineRuntime.StageGuestContext(combinedId, endpoints, hostPeers);
                roomCode = combinedId;
            }
            else
            {
                OnlineRuntime.StageGuestContext(null, null);
                if (!ConnectionCode.IsValidRoomId(roomCode))
                    return true;
            }
            __instance.InputID = roomCode;
            __instance.CurrentDialogBase?.SetButtonDisable(false, false, false, false);

            IDInput.LayoutSet layout = (IDInput.LayoutSet)AccessTools.Field(typeof(IDInput), "_currentLayout")
                ?.GetValue(__instance);
            if (layout?._label != null)
            {
                // 照抄原生 Paste 的逐格填入：填一位调一次 JoinNums 刷新 OK 按钮。
                FieldInfo inputIndexField = AccessTools.Field(typeof(IDInput), "InputIndex");
                MethodInfo joinNums = AccessTools.Method(typeof(IDInput), "JoinNums");
                for (int i = 0; i < layout._label.Length; i++)
                    layout._label[i].text = "_";
                for (int i = 0; i < roomCode.Length && i < layout._label.Length; i++)
                {
                    layout._label[i].text = roomCode[i].ToString();
                    joinNums?.Invoke(__instance, null);
                }
                inputIndexField?.SetValue(__instance, roomCode.Length);
            }

            Plugin.Logger.LogInfo(
                "[OnlineRoomInput] 对战室 ID 已从剪贴板填入");
            return false;
        }
    }
}
