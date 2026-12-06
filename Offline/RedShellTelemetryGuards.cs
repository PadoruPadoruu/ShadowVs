using System.Collections;
using System.Reflection;
using HarmonyLib;
using RedShellUnity;

namespace Shadowbus
{
    /// <summary>
    /// 掐掉游戏的 Red Shell 遥测上报（2026-10-05）。
    ///
    /// 游戏自带 Red Shell SDK（`RedShellSDK.dll`）：标记转化 / 记录事件时会
    /// POST `https://api.redshell.io/events`。本机国际路由不通时 UnityTls 握手失败，
    /// 游戏日志里就会多出两条与 mod 无关的红字（用户报的「日志里那个 error」）：
    /// <code>
    /// Curl error 35: Handshake did not perform verification. UnityTls error code: 7
    /// Red Shell: Network Error: Unable to complete SSL connection
    /// </code>
    ///
    /// 离线包本来就不需要遥测，也没必要每次白跑一次注定失败的 HTTPS。两层拦：
    /// <list type="number">
    ///   <item>游戏侧唯一的网关 <see cref="RedShell"/> 的两个静态入口 —— 直接返回，
    ///         连协程都不起（apiKey / userId 等设置照常写入 SDK，游戏逻辑不受影响）；</item>
    ///   <item>SDK 自身的 <c>RedShellSDK.LogEvent(string)</c> —— 万一还有别处直调 SDK，
    ///         也让它返回一个空协程（这里用反射打补丁，因为工程没有引用那个 DLL）。</item>
    /// </list>
    /// </summary>
    internal static class RedShellTelemetryGuards
    {
        [HarmonyPatch(typeof(RedShell), nameof(RedShell.MarkConversion))]
        [HarmonyPrefix]
        private static bool MarkConversion_Prefix()
        {
            return false;
        }

        [HarmonyPatch(typeof(RedShell), nameof(RedShell.LogEvent))]
        [HarmonyPrefix]
        private static bool LogEvent_Prefix()
        {
            return false;
        }

        /// <summary>第二层：反射补丁 SDK 的事件入口（工程未引用 RedShellSDK.dll，只能按名字找）。</summary>
        internal static int ApplySdkPatch(Harmony harmony)
        {
            try
            {
                System.Type sdk = AccessTools.TypeByName("RedShellSDK.RedShellSDK");
                if (sdk == null)
                {
                    return 0;
                }

                MethodInfo target = AccessTools.Method(sdk, "LogEvent", new[] { typeof(string) });
                if (target == null)
                {
                    return 0;
                }

                MethodInfo prefix = AccessTools.Method(
                    typeof(RedShellTelemetryGuards), nameof(SdkLogEvent_Prefix));
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (System.Exception exception)
            {
                Plugin.Logger?.LogWarning($"[RedShell] SDK patch skipped: {exception.Message}");
                return 0;
            }
        }

        /// <summary>把 SDK 的 <c>LogEvent</c> 换成一个立刻结束的空协程。</summary>
        private static bool SdkLogEvent_Prefix(ref IEnumerator __result)
        {
            __result = Empty();
            return false;
        }

        private static IEnumerator Empty()
        {
            yield break;
        }
    }
}
