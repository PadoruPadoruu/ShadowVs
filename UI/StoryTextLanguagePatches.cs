using System;
using System.IO;
using Cute;
using HarmonyLib;

namespace Shadowbus
{
    /// <summary>
    /// 运行时简繁切换：剧情正文 / 角色名 / 章节概要 / 影片字幕都是
    /// <c>storylang_*.unity3d</c> 里的 TextAsset，游戏取文件的路径只有一条：
    /// <c>Cute.AssetHandle.BuildLocalCachePath()</c>（<c>AssetHandle/&lt;_Load&gt;</c> 拿它去
    /// <c>AssetBundle.LoadFromFile</c>，<c>AssetManager.LoadObject</c> 拿它做 File.Exists）。
    ///
    /// 剧情文本因此**不再放在 `a/`**，而是按语言分目录放在资源目录里：
    ///
    /// <code>
    /// &lt;资源根&gt;\story_text\chs\storylang_scenario_text_1_10_1.unity3d   （简体）
    /// &lt;资源根&gt;\story_text\cht\storylang_scenario_text_1_10_1.unity3d   （繁体）
    /// </code>
    ///
    /// 文件名与原来的包名完全一致，插件按当前文本语言
    /// （存档 <c>LANG_SETTING</c>，经 <c>CnTextOverrides.ChosenLanguageOrNull()</c>；
    /// 不要用 <c>CustomPreference.GetTextLanguage()</c>——它在本客户端停在旧值）改路径：
    /// 先找该语言的目录，没有这份包再退回 <c>chs</c>（简体），都不在就交回游戏原路径。
    /// 语言目录名就是语言码小写（<c>Chs</c>/<c>Cht</c>/<c>Eng</c>/…），
    /// 所以以后想加别的语言，照着放一个同名目录即可。
    ///
    /// 文本用 <c>_tools/collect_story_text_bundles.py</c> 收集（`--lang cht` 从繁体备份、
    /// `--lang chs --source deployed --move-source` 把简体从 `a/` 挪进来）。
    /// </summary>
    internal static class StoryTextLanguagePatches
    {
        /// <summary>剧情文本包的文件名前缀（与原 <c>a/</c> 下的名字一致）。</summary>
        private const string BundlePrefix = "storylang_";

        private const string BundleSuffix = ".unity3d";

        /// <summary>所有语言都会退回的兜底目录：简体。</summary>
        private const string SimplifiedFolder = "chs";

        /// <summary>繁体目录名。</summary>
        private const string TraditionalFolder = "cht";

        private static readonly object StateLock = new object();

        private static bool lastOverrideServed;

        private static string lastWarning;

        [HarmonyPatch(typeof(AssetHandle), nameof(AssetHandle.BuildLocalCachePath))]
        [HarmonyPostfix]
        private static void AssetHandle_BuildLocalCachePath_Postfix(ref string __result)
        {
            string overridden = ResolveStoryBundle(__result);
            if (overridden != null)
            {
                __result = overridden;
            }
        }

        /// <summary>
        /// 这份资源是剧情文本包时返回它对应语言目录里的完整路径；其余情况一律返回 null（保持游戏原来的路径）。
        /// 语言只在第一次成功读到存档时解析一次并**永久固定**（简体永远 chs\、繁体永远 cht\，
        /// 各一份定稿文本）——运行期间不再重新解析、没有目录回落链，杜绝同一局里文本/字体来回切换。
        /// </summary>
        private static string ResolveStoryBundle(string gamePath)
        {
            if (string.IsNullOrEmpty(gamePath))
            {
                return null;
            }

            string fileName = Path.GetFileName(gamePath);
            if (!fileName.StartsWith(BundlePrefix, StringComparison.OrdinalIgnoreCase) ||
                !fileName.EndsWith(BundleSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string root = ResourceRootPatches.ResourceRoot;
            string storyRoot = string.IsNullOrEmpty(root) ? null : PathHelper.StoryTextPath;
            if (storyRoot == null)
            {
                return null;
            }

            string folder = PinnedFolder();
            if (folder == null)
            {
                return null;
            }

            string candidate = Path.Combine(storyRoot, folder, fileName);
            if (File.Exists(candidate))
            {
                ReportOverrideServed(candidate);
                return candidate;
            }

            return null;
        }

        /// <summary>固定后的剧情文本目录（chs / cht）。只在第一次读到真实存档语言时决定，之后永不再变。</summary>
        private static string pinnedFolder;

        private static string PinnedFolder()
        {
            if (pinnedFolder != null)
            {
                return pinnedFolder;
            }

            string language;
            try
            {
                language = CnTextOverrides.ChosenLanguageOrNull();
            }
            catch (Exception exception)
            {
                LogWarningOnce($"[StoryText] Could not read the text language: {exception.Message}");
                return null;
            }

            // 存档还没加载好：先不固定（返回 null 等下次），避免把启动期的兜底值钉死。
            if (string.IsNullOrWhiteSpace(language))
            {
                return null;
            }

            // 各自固定一份定稿文本：简体→chs\，其余（繁体/日文/其他语言）→cht\。
            pinnedFolder = language.Trim().ToLowerInvariant() == "chs" ? SimplifiedFolder : TraditionalFolder;
            LogInfo($"[StoryText] 剧情文本已固定为 {pinnedFolder}\\ 目录（语言 {language}），本次运行不再切换。");
            return pinnedFolder;
        }

        /// <summary>当前文字语言是不是繁体中文（BossRush 那类本地文本也按它选简繁）。</summary>
        internal static bool IsTraditionalChinese()
        {
            return CnTextOverrides.IsTraditionalTextSelected();
        }

        /// <summary>
        /// 插件自己加的 UI 文本按当前文字语言选一版：繁体设置取繁体、简体设置取简体，
        /// 其余语言（<c>Eng</c>/<c>Kor</c>/…）取英文那一版；语言读不出来（或认不出来）
        /// 按简体处理 —— 和插件里其它只写了中文的标签保持一致。
        /// </summary>
        internal static string ResolveUiText(string simplified, string traditional, string english)
        {
            string folder = PinnedFolder() ?? SimplifiedFolder;
            if (folder == TraditionalFolder)
            {
                return string.IsNullOrEmpty(traditional) ? simplified : traditional;
            }

            return string.IsNullOrEmpty(simplified) ? traditional : simplified;
        }

        /// <summary>真的换掉一份包之后再说一句（只说一次），用来确认覆盖生效了。</summary>
        private static void ReportOverrideServed(string path)
        {
            lock (StateLock)
            {
                if (lastOverrideServed)
                {
                    return;
                }

                lastOverrideServed = true;
            }

            LogInfo(
                $"[StoryText] 已从 {Path.GetDirectoryName(path)} 提供 '{Path.GetFileName(path)}'" +
                "（其他剧情 bundle 来自同一文件夹）。");
        }

        private static void LogWarningOnce(string message)
        {
            lock (StateLock)
            {
                if (message == lastWarning)
                {
                    return;
                }

                lastWarning = message;
            }

            LogWarning(message);
        }

        private static void LogInfo(string message)
        {
            try
            {
                Plugin.Logger?.LogInfo(message);
            }
            catch (Exception)
            {
                // 日志不能影响补丁。
            }
        }

        private static void LogWarning(string message)
        {
            try
            {
                Plugin.Logger?.LogWarning(message);
            }
            catch (Exception)
            {
                // 日志不能影响补丁。
            }
        }
    }
}
