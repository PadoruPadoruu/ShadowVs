using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Shadowbus
{
    /// <summary>
    /// **界面探针**：把"游戏里刚刚出现了哪个界面/按钮"打进日志，方便用户描述界面、我按日志定位。
    ///
    /// 做法：每秒扫一遍 NGUI 面板（<c>UIPanel</c>），对**新出现**且可见的面板打一行，
    /// 并列出它下面的按钮（名字 + 按钮上的文字）；面板消失时也打一行。
    ///
    /// 只在开关打开时工作，日志上限每拍 4 个面板、每个面板最多 14 个按钮，避免刷屏。
    /// </summary>
    internal static class UiProbe
    {
        /// <summary>
        /// 探针开关。排查 UI 时临时改 true、随构建发布前保持 false——
        /// 它每秒扫全场景并给每个新面板打多行日志，日常开着纯属刷屏。
        /// </summary>
        internal const bool Enabled = false;

        private const float IntervalSeconds = 1f;
        private const int MaxPanelsPerTick = 4;
        private const int MaxButtonsPerPanel = 14;

        private static float _nextScanAt;
        private static readonly Dictionary<int, string> VisiblePanels = [];
        private static readonly HashSet<int> ReportedButtons = [];

        internal static void Tick()
        {
            if (!Enabled)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now < _nextScanAt)
            {
                return;
            }

            _nextScanAt = now + IntervalSeconds;

            try
            {
                HashSet<int> stillVisible = [];
                int panelsLogged = 0;

                foreach (UIPanel panel in UnityEngine.Object.FindObjectsOfType<UIPanel>())
                {
                    if (panel == null || !panel.gameObject.activeInHierarchy)
                    {
                        continue;
                    }

                    // 只关心"真的画出来"的面板：alpha 为 0 或没有子控件的一律跳过。
                    if (panel.alpha <= 0.01f ||
                        panel.GetComponentsInChildren<UIButton>(true).Length == 0)
                    {
                        continue;
                    }

                    int id = panel.GetInstanceID();
                    stillVisible.Add(id);

                    if (VisiblePanels.ContainsKey(id))
                    {
                        continue;
                    }

                    if (panelsLogged >= MaxPanelsPerTick)
                    {
                        continue;
                    }

                    panelsLogged++;
                    string path = BuildPath(panel.transform);
                    VisiblePanels[id] = path;

                    Plugin.Logger.LogInfo($"[UI] 出现界面：{path}");

                    int count = 0;
                    foreach (UIButton button in panel.GetComponentsInChildren<UIButton>(true))
                    {
                        if (button == null || count >= MaxButtonsPerPanel)
                        {
                            continue;
                        }

                        count++;
                        string label = ReadLabel(button.gameObject);
                        Plugin.Logger.LogInfo(
                            $"[UI]    按钮 {BuildPath(button.transform)}" +
                            (string.IsNullOrEmpty(label) ? "  （无文字）" : $"  文字='{label}'"));
                    }
                }

                // 消失的面板
                List<int> gone = [];
                foreach (KeyValuePair<int, string> entry in VisiblePanels)
                {
                    if (!stillVisible.Contains(entry.Key))
                    {
                        gone.Add(entry.Key);
                    }
                }

                foreach (int id in gone)
                {
                    Plugin.Logger.LogInfo($"[UI] 关闭界面：{VisiblePanels[id]}");
                    VisiblePanels.Remove(id);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[UI] 探针扫描失败：{exception.Message}");
            }
        }

        private static string ReadLabel(GameObject go)
        {
            try
            {
                // 只读"屏幕上真正显示"的标签：`ItemSelect` 那种预制体里还藏着 width/height
                // 之类的占位标签（隐藏、文字是 "width"），读它就会把日志里的文字弄错。
                UILabel firstAny = null;
                foreach (UILabel label in go.GetComponentsInChildren<UILabel>(true))
                {
                    if (label == null || string.IsNullOrEmpty(label.text))
                    {
                        continue;
                    }

                    firstAny ??= label;
                    if (label.gameObject.activeInHierarchy)
                    {
                        return label.text;
                    }
                }

                return firstAny != null ? firstAny.text : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string BuildPath(Transform transform)
        {
            try
            {
                StringBuilder path = new StringBuilder(96);
                Transform current = transform;
                int guard = 0;
                while (current != null && guard < 8)
                {
                    if (path.Length > 0)
                    {
                        path.Insert(0, '/');
                    }

                    path.Insert(0, current.name);
                    current = current.parent;
                    guard++;
                }

                return path.ToString();
            }
            catch (Exception)
            {
                return transform != null ? transform.name : "?";
            }
        }
    }
}
