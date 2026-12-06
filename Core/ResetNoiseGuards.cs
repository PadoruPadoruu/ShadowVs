using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// 收掉语言重置（设置里切语言 → <c>SoftwareReset</c>）时引擎打的两条无用报错：
    ///
    /// 1. <c>Coroutine couldn't be started because the the game object 'UIManager' is inactive!</c>
    ///    <c>Voice.Play</c> 在本地没有那张 cue sheet 时，会拿
    ///    <c>UIManager.GetInstance().StartCoroutine(...)</c> 去异步加载；而重置的中间态
    ///    UIManager 是关着的 —— 协程本来就起不来，语音也不会响。这里在 UIManager 不可用时
    ///    直接跳过（结果和原来一样，只是不再产生这条错误）。
    ///
    /// 2. <c>[CRIWARE][VP9] Mana library is already initialized.</c>
    ///    CRIWARE 在重复初始化影片库时自己打的提示。它的初始化计数由 CRI 自己管，
    ///    我们不插手里面的计数（插手反而可能让它在退出时提前 finalize），
    ///    只在日志这一层把这条丢掉 —— 内容就是"已经初始化过"，没有诊断价值。
    ///    过滤时只按完整字符串匹配这两条，其余日志一律照旧。
    /// </summary>
    internal static class ResetNoiseGuards
    {
        /// <summary>确认过没有诊断价值、只在日志层丢弃的整句文本。</summary>
        private static readonly string[] IgnoredMessages =
        {
            "[CRIWARE][VP9] Mana library is already initialized.",
            "Coroutine couldn't be started because the the game object 'UIManager' is inactive!",
        };

        private static readonly HashSet<string> Reported = new HashSet<string>();

        [HarmonyPatch(typeof(Voice), nameof(Voice.Play))]
        [HarmonyPrefix]
        private static bool Voice_Play_Prefix(List<string> pathList)
        {
            // pathList 为空时游戏走的是同步播放那一支，不会碰 UIManager。
            if (pathList == null)
            {
                return true;
            }

            try
            {
                UIManager ui = UIManager.GetInstance();
                if (ui == null || ui.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return true;
            }

            // UIManager 关着（语言重置/场景切换中间态）：原逻辑也只是起一个起不来的协程。
            return false;
        }

        [HarmonyPatch(typeof(DiskLogListener), nameof(DiskLogListener.LogEvent))]
        [HarmonyPrefix]
        private static bool DiskLogListener_LogEvent_Prefix(LogEventArgs eventArgs)
        {
            return !ShouldDrop(eventArgs);
        }

        [HarmonyPatch(typeof(ConsoleLogListener), nameof(ConsoleLogListener.LogEvent))]
        [HarmonyPrefix]
        private static bool ConsoleLogListener_LogEvent_Prefix(LogEventArgs eventArgs)
        {
            return !ShouldDrop(eventArgs);
        }

        private static bool ShouldDrop(LogEventArgs eventArgs)
        {
            try
            {
                if (eventArgs == null || !(eventArgs.Data is string text) || text.Length == 0)
                {
                    return false;
                }

                foreach (string ignored in IgnoredMessages)
                {
                    if (text.IndexOf(ignored, StringComparison.Ordinal) < 0)
                    {
                        continue;
                    }

                    ReportOnce(ignored);
                    return true;
                }
            }
            catch (Exception)
            {
                // 过滤失败就当没匹配，绝不因为它影响正常日志。
            }

            return false;
        }

        /// <summary>每条只说一次，说明是被过滤了而不是被悄悄吞掉。</summary>
        private static void ReportOnce(string message)
        {
            lock (Reported)
            {
                if (!Reported.Add(message))
                {
                    return;
                }
            }

            try
            {
                Plugin.Logger?.LogInfo($"[LogFilter] 已丢弃引擎提示：{message}");
            }
            catch (Exception)
            {
            }
        }
    }
}
