using System;
using System.Collections;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 卡牌一览（CardAllListUI）翻页内存守护 —— 修「快速翻页遍历卡牌时卡死/闪退」。
///
/// 一、故障画像（2026-10-12 两份玩家日志 + 反编译）
///
/// 玩家在卡牌浏览界面快速翻页遍历全部卡牌，通常连续翻到第 6 页左右游戏先卡死
/// 后闪退；两份 LogOutput.log 都**戛然而止于连续的 [CardArt] 卡面加载流中间**，
/// 没有任何托管异常 —— 典型的原生层硬崩（32 位地址空间耗尽 / 资源风暴）。
///
/// 二、根因（反编译 CardAllListUI:184725）
///
/// · 每页 16 张卡：LoadCards → Cards.CreateCards(isDestroyImmediate:true)；
///   翻页**只创建不卸载** —— 引擎的 `Resources.UnloadUnusedAssets()` 在本界面
///   一次都不调用（全程序集 8 处调用都在别的场景），贴图/材质/AB 句柄一直
///   攒到 onClose 的 RemoveAssetGroup 才释放。
/// · `PagingContinuity` 支持按住连翻：一页加载完立刻翻下一页，加载请求
///   密集叠加；本游戏进程是 **32 位 (x86)**，可用地址空间只有 ~2GB。
/// · 卡牌浏览一次遍历 = 数百张卡的卡面/材质全部进内存 ⇒ 快速翻到第 6 页
///   前后（约百张卡）正好逼近崩溃点。「后台进程占用高」只是放大器。
///
/// 三、本补丁做什么
///
/// 在卡创建完成（`OnCreateCard`）之后，**翻页停顿时**才发起一次
/// `Resources.UnloadUnusedAssets()`（与引擎在其它场景的做法一致）：
/// · 只卸载「无引用」资源，正在显示的 16 张卡不受影响；
/// · ⚠️ 2026-10-13 第三次实测教训：卸载**绝不能与下一页的异步卡面加载并发**。
///   版本二（建完页立即卸载、节流 0.5s）用户复测仍卡死在第 4~5 页的卡面加载流
///   中间（日志戛然而止、无托管异常）—— `UnloadUnusedAssets` 是全资产扫描，
///   32 位 Unity 下与下一页的 AB 异步加载并发是典型挂死形态。版本三改为
///   「静默期」门控：记录最后一次 OnCreateCard 的时刻，只有连续 1.5 秒没有
///   新页创建完成、且 `IsLoading=false` 才动手 —— 卸载永远落在两次加载之间，
///   按住连翻期间一次都不触发，绝不与加载抢资源系统。
/// · 同一时刻只允许一个协程在跑；全程 try/finally 复位标志。
/// · 卸载是异步协程（引擎官方用法 `yield return Resources.UnloadUnusedAssets()`），
///   不会阻塞翻页，只是让常驻内存停留在「最近几页」的水平。
///
/// 四、安全边界
///
/// · 只在卡牌一览界面（CardAllListUI）生效，不碰对战与卡组编辑；
/// · 不改任何加载逻辑、不改卡表、不改视觉效果 —— 只加「用完即卸」；
/// · 全程 try/catch，异常只记日志，绝不影响翻页本身。
/// </summary>
internal static class CardListMemoryGuard
{
    /// <summary>静默期：距最后一次 OnCreateCard 超过该时长才允许卸载。</summary>
    private const float QuietSeconds = 1.5f;

    private static bool _unloadRunning;
    private static float _lastCreateRealTime = -3600f;
    private static int _logs;

    // 翻页心跳：把「翻页开始 / 建页完成」各自落一条日志（各限 60 条防刷屏）。
    // 复测时看日志停在哪一侧就能一锤定音：停在「翻到第 N 页」= 挂死在 CreateCards
    // 链路内；停在「第 N 页建完」之后 = 挂死在页间（Tick/补图/其他）。
    private static int _pageStartLogs;
    private static int _pageDoneLogs;

    /// <summary>
    /// 32 位进程原生地址空间观测：读系统层「物理+页面文件合计可用量」
    /// （ullAvailPhys + ullAvailPageFile）。零 GC 成本（一个 struct 栈上传递），
    /// 供 [CardPage] 心跳附带打印，用于实锤「commit 逼近 2GB ⇒ mono GC 分配
    /// 路径 fail-fast」的 OOM 链。其他观测点可直接调用 NativeAvailMb()。
    /// </summary>
    internal static class NativeMem
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        /// <summary>当前进程剩余可用虚拟地址空间（32 位进程上限 ~2GB，MB）。
        /// ⚠️ 2026-10-13 12:49 复测教训：此前误读 ullAvailPhys+ullAvailPageFile
        /// （系统层，实测 12.3GB 居高不下 ⇒ 系统内存不紧张）；32 位崩溃要看的
        /// 是进程自身的地址空间余量，即 ullAvailVirtual。</summary>
        internal static long AvailMb()
        {
            try
            {
                var st = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                return GlobalMemoryStatusEx(ref st)
                    ? (long)(st.ullAvailVirtual / 1048576)
                    : -1;
            }
            catch
            {
                return -1;
            }
        }
    }

    private static long NativeAvailMb() => NativeMem.AvailMb();

    // ── 打开一览初始化链细粒度观测（2026-10-13 12:55）──
    // 已知事实：崩在打开一览时、连 LoadCards postfix 都没跑到 ⇒ 崩点在
    // WaitForSetup → UpdateCardIdList → GetFilteringIDList → CachingCardBundle.Load
    // 这条链里更早的位置。给每一环加心跳，复测日志停在哪一环即定位哪一环。
    // 全部 prefix/postfix，零逻辑改动；各限 30 条防刷屏。

    private static int _setupLogs;

    private static void LogStage(string stage)
    {
        // 观测类日志一律走 Debug：BepInEx 默认级别下不输出，需要排查时把日志级别调到
        // Debug 即可原样看到。上限仍然保留（防止排查时也刷屏）。
        if (_setupLogs++ < 30)
            Plugin.Logger.LogDebug(
                $"[CardPage] {stage}（nativeAvail={NativeAvailMb()}MB）");
    }

    [HarmonyPatch(typeof(CardAllListUI), "WaitForSetup")]
    [HarmonyPrefix]
    private static void WaitForSetupPrefix() => LogStage("打开一览：WaitForSetup 开始");

    // ⚠️ 2026-10-13 撤销：曾在此挂过一个 `AddCardAssetPath` 的 prefix（`[CardPathGuard]`），
    // 假设是「卡牌的 NormalCardId 在卡表里查不到 ⇒ 引擎双重解引用空指针 ⇒ 建卡即崩」。
    // 该假设**已被证伪**：17:21 那场崩溃的日志里 [CardPathGuard] 零输出；随后直接查卡主表
    // CSV 也证实 930144010 等一批卡的 normal_card_id / base_card_id 都指向自己、全部有效。
    // 真正原因是建卡栈里的原生深层遍历（见 CardMasterPatcher 的 2026-10-13 重构说明），
    // 与卡数据无关。这个补丁既无用又多一次全列表查表，已删除。

    [HarmonyPatch(typeof(CardAllListUI), "UpdateCardIdList")]
    [HarmonyPrefix]
    private static void UpdateCardIdListPrefix(int page) =>
        LogStage($"UpdateCardIdList({page}) 开始");

    [HarmonyPatch(typeof(CardAllListUI), "UpdateCardIdList")]
    [HarmonyPostfix]
    private static void UpdateCardIdListPostfix() =>
        LogStage("UpdateCardIdList 完成");

    [HarmonyPatch(typeof(CardAllListUI), "GetFilteringIDList")]
    [HarmonyPostfix]
    private static void GetFilteringIDListPostfix(System.Collections.Generic.List<int> __result) =>
        LogStage($"GetFilteringIDList 完成（{(__result?.Count ?? -1)} 张）");

    // ⚠️ 2026-10-13 19:xx 撤销：此处曾加过一批「第二阶段」观测点
    // （CardLoadSelect / CrateSelectCard 进+出 / LoadAssetGroup / CreateDeckData /
    //   createCard / create2DCard 进+出）。其使命已达成 —— 源码级复盘确认
    // 「CardLoadSelect（0 张）」是 CachingCardBundle 缓存全命中时的**原版正常行为**，
    // 不是崩溃点；崩溃真凶是 CardMasterPatcher 里 18:38 引入的结果缓存链（已删）。
    // 为让本版与「能进、只品红」的 18.30 等价，这些多余钩子全部移除。

    private static string JoinIds(System.Collections.Generic.IList<int> ids)
    {
        if (ids == null) return "";
        var sb = new System.Text.StringBuilder();
        int n = 0;
        foreach (int id in ids)
        {
            if (n++ > 0) sb.Append(',');
            sb.Append(id);
            if (n >= 40) break;
        }
        return sb.ToString();
    }

    [HarmonyPatch(typeof(CardAllListUI), "LoadCards")]
    [HarmonyPostfix]
    private static void LoadCardsPostfix(int page)
    {
        try
        {
            if (_pageStartLogs++ < 60)
                Plugin.Logger.LogDebug(
                    $"[CardPage] 翻到第 {page + 1} 页，开始建 16 格。" +
                    $"（nativeAvail={NativeAvailMb()}MB）");
        }
        catch
        {
            // 观测点绝不影响翻页。
        }
    }

    [HarmonyPatch(typeof(CardAllListUI), "OnCreateCard")]
    [HarmonyPostfix]
    private static void OnCreateCardPostfix(CardAllListUI __instance)
    {
        try
        {
            if (__instance == null)
                return;

            _lastCreateRealTime = UnityEngine.Time.realtimeSinceStartup;

            if (_pageDoneLogs++ < 60)
                Plugin.Logger.LogDebug(
                    $"[CardPage] 第 {GetPageIndex(__instance) + 1} 页建完" +
                    $"（t={UnityEngine.Time.realtimeSinceStartup:F0}s，" +
                    $"alloc={UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576}MB，" +
                    $"reserved={UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576}MB，" +
                    $"nativeAvail={NativeAvailMb()}MB）。");

            if (_unloadRunning)
                return; // 已有观察协程在跑，它会看到最新的 _lastCreateRealTime。

            if (GameMgr.GetIns() != null && GameMgr.GetIns().IsNetworkBattle)
                return; // 对战中绝不插手，杜绝任何与对局抢帧的可能。

            _unloadRunning = true;
            __instance.StartCoroutine(UnloadWhenIdle(__instance));
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[CardListMemory] 发起卸载失败（忽略）：" + ex.Message);
        }
    }

    private static IEnumerator UnloadWhenIdle(CardAllListUI ui)
    {
        // 注：C# 不允许在含 catch 的 try 块里 yield，故这里用 try/finally 兜底
        // 复位标志位，异常本身交给 Harmony/Unity 协程层（不会中断对局逻辑）。
        try
        {
            // 静默期门控：一直等到「连续 QuietSeconds 没有新页创建完成」且当前
            // 页加载彻底结束。按住连翻时 _lastCreateRealTime 每秒都在刷新，
            // 本循环会持续等待 —— 卸载绝不会与任何一页的加载并发。
            while (ui != null &&
                   UnityEngine.Time.realtimeSinceStartup - _lastCreateRealTime < QuietSeconds)
            {
                yield return null;
            }
            if (ui == null)
                yield break;

            float waited = 0f;
            while (ui != null && IsLoading(ui) && waited < 10f)
            {
                waited += UnityEngine.Time.unscaledDeltaTime;
                yield return null;
            }
            if (ui == null)
                yield break;

            yield return UnityEngine.Resources.UnloadUnusedAssets();
            if (_logs++ < 40)
                Plugin.Logger.LogDebug(
                    $"[CardListMemory] 翻页静默 {(int)QuietSeconds}s 后已卸载无引用资源" +
                    $"（第 {GetPageIndex(ui) + 1} 页）");
        }
        finally
        {
            _unloadRunning = false;
        }
    }

    private static bool IsLoading(CardAllListUI ui)
    {
        try
        {
            object value = AccessTools.Property(typeof(CardAllListUI), "IsLoading")?
                .GetGetMethod(true)?.Invoke(ui, null);
            return value is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static int GetPageIndex(CardAllListUI ui)
    {
        try
        {
            object value = AccessTools.Field(typeof(CardAllListUI), "PageIndex")?.GetValue(ui);
            return value is int i ? i : -1;
        }
        catch
        {
            return -1;
        }
    }
}
