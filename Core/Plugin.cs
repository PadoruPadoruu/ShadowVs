using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.Mono;
using HarmonyLib;
using Shadowbus.LLMAI;
using System.Linq;
using UnityEngine;

namespace Shadowbus;

/// <summary>
/// 构建期常量。版本号必须是编译期常量才能喂给 <see cref="BepInPluginAttribute"/>，
/// 同时供联机开战闸门做「两端插件版本一致」终检（见 OnlineRuntime）。
/// 改动时必须与 Shadowbus.csproj 的 &lt;Version&gt; 同步。
/// </summary>
public static class ShadowbusBuildInfo
{
    public const string Version = "2.8.1";
    public const string LocalReleaseTag = "v1.0.0 (2.8.1)";
}

[BepInPlugin("08c8e386-a794-442f-a98c-aec65a183898", "PadoruPadoruu.Shadowbus", ShadowbusBuildInfo.Version)]
public class Plugin : BaseUnityPlugin
{
    // 日志：包一层带锁的转发（见 LockedLogSource），避免多线程写日志时整行被插花。
    public static new LockedLogSource Logger;
    public static readonly string ModPath = System.IO.Path.Combine(Paths.GameRootPath, "Mods");
    public static readonly string UnlimitedDeckPath = System.IO.Path.Combine(ModPath, "UnlimitedDecks");
    public static readonly string CardMasterPath = System.IO.Path.Combine(ModPath, "CardMaster");
    public static Plugin Instance { get; private set; }

    /// <summary>
    /// 额外资源目录的覆盖值（[Resources] Root）。空字符串表示自动查找。
    /// </summary>
    public static string ResourceRootOverride { get; private set; } = string.Empty;

    /// <summary>
    /// 是否允许剧情临时语音真的去服务器下载（[Resources] AllowTemporaryVoiceDownload）。
    /// 默认关：离线构建不联网，本地没有的语音就静音。
    /// </summary>
    public static bool AllowTemporaryVoiceDownload { get; private set; }

    /// <summary>
    /// 离线战斗（剧情 / 练习 AI 战）录像，见 <c>[Replay] RecordOfflineBattles</c>。
    /// </summary>
    public static bool RecordOfflineReplays { get; private set; } = true;

    /// <summary>
    /// 联机协议的逐条消息日志（IN / OUT / ack）——默认关，排障时在配置里打开。
    /// 关着时降为 Debug，把 BepInEx 日志级别调到 Debug 依然能看到。
    /// </summary>
    internal static void LogProtocolTrace(string message)
    {
        if (logOnlineProtocolMessages != null && logOnlineProtocolMessages.Value)
        {
            Logger.LogInfo(message);
        }
        else
        {
            Logger.LogDebug(message);
        }
    }

    public BattleCardBase SelectedCard { get; set; }

    private ConfigEntry<string> socketIoBindAddress;
    private ConfigEntry<int> socketIoPort;
    private static ConfigEntry<bool> logOnlineProtocolMessages;
    private ConfigEntry<float> aiStallTimeout;
    private ConfigEntry<bool> llmAIEnabled;
    private ConfigEntry<string> llmAIEndpoint;
    private ConfigEntry<string> llmAIResponsesEndpoint;
    private ConfigEntry<string> llmAIChatCompletionsEndpoint;
    private ConfigEntry<string> llmAIApiMode;
    private ConfigEntry<string> llmAIApiKey;
    private ConfigEntry<string> llmAIModel;
    private ConfigEntry<string> llmAIReasoningEffort;
    private ConfigEntry<float> llmAITimeout;
    private ConfigEntry<int> llmAIMaxCandidates;
    private ConfigEntry<int> llmAIMaxPlanSteps;
    private ConfigEntry<int> llmAIMaxApiCallsPerTurn;
    private ConfigEntry<int> llmAIMaxResponseTokens;
    private ConfigEntry<int> llmAIMaxOutputTokens;
    private ConfigEntry<int> llmAILethalSearchMaxPatterns;
    private ConfigEntry<int> llmAILethalSearchBudgetMs;
    private ConfigEntry<string> llmAIPromptFile;
    private ConfigEntry<bool> llmAIDebugLogPayloads;
    private ConfigEntry<float> aiUnknownCardPlayBonusMin;
    private ConfigEntry<float> aiUnknownCardPlayBonusMax;
    private ConfigEntry<bool> aiPriceUnpricedCards;
    private ConfigEntry<bool> aiRespectPlayLimitLocks;
    private ConfigEntry<int> aiLowLifeHealThreshold;
    private ConfigEntry<bool> bossRushAbilityPicker;
    private ConfigEntry<string> resourceRootOverride;
    private ConfigEntry<bool> allowTemporaryVoiceDownload;
    private ConfigEntry<bool> recordOfflineBattles;
    private ConfigEntry<bool> discoveryEnabled;
    private ConfigEntry<bool> discoveryInterceptUnhandledOffline;
    private ConfigEntry<bool> discoveryUnlockBlockedMenus;

    private void Awake()
    {
        Instance = this;
        // Plugin startup logic
        Logger = new LockedLogSource(base.Logger);
        Logger.LogInfo($"Shadowbus 插件已加载！({ShadowbusBuildInfo.LocalReleaseTag})");
        // 构建时间横幅：判断日志是不是最新 DLL 产生的，一眼就能看出来
        // （之前出现过"代码改了但日志里没有新日志"，就是因为加载的还是旧 dll）。
        try
        {
            Logger.LogInfo(
                $"[Shadowbus] release={ShadowbusBuildInfo.LocalReleaseTag}, " +
                $"build={System.IO.File.GetLastWriteTimeUtc(
                    System.Reflection.Assembly.GetExecutingAssembly().Location)
                    .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}Z, " +
                $"version={System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}");
        }
        catch (System.Exception exception)
        {
            Logger.LogWarning($"[Shadowbus] 无法记录构建信息: {exception.Message}");
        }

        discoveryEnabled = Config.Bind(
            "Discovery",
            "Enabled",
            true,
            "Classify unhandled/failing NetworkTasks as [Discovery][NEW_QUERY] in BepInEx/LogOutput.log " +
            "and backlog their request parameters, Parse() key hints, and stub JSON files under Mods/DiscoveryBacklog/.");
        discoveryInterceptUnhandledOffline = Config.Bind(
            "Discovery",
            "InterceptUnhandledOffline",
            true,
            "When true, unhandled NetworkTasks are classified and backlogged immediately without waiting " +
            "30s for dead official EoS servers or triggering MessagePack decrypt popups. Set false only when capturing from a live server.");
        discoveryUnlockBlockedMenus = Config.Bind(
            "Discovery",
            "UnlockMenusForDiscovery",
            false,
            "When true, bypasses HomeMenuPatches hiding/dimming (Guild, Ranked, Free Match, Missions, Gifts, " +
            "Battle Pass, Shop, TimeSlip) so you can click unimplemented menus to trigger and backlog their NetworkTasks.");
        DiscoveryBacklog.Configure(
            discoveryEnabled.Value,
            discoveryInterceptUnhandledOffline.Value,
            discoveryUnlockBlockedMenus.Value);

        // 资源目录：留空就自动找（游戏目录同级的 Resources 等），
        // 也可以指到任意位置、任意名字的文件夹。相对路径按游戏目录解析。
        resourceRootOverride = Config.Bind(
            "Resources",
            "Root",
            string.Empty,
            "Extra resource folder. Empty auto-detects: <game>/../Resources, <game>/Resources, " +
            "<game>/Shadowbus/Resources, then the SHADOWBUS_RESOURCES environment variable. " +
            "A relative path is resolved against the game folder.");
        ResourceRootOverride = resourceRootOverride.Value ?? string.Empty;

        // 剧情临时语音（v/t/ 里的那些）默认不去服务器下载：本地没有的就静音。
        // 想自己把语音下下来（下完可以随整合包分发），把它改成 true。
        allowTemporaryVoiceDownload = Config.Bind(
            "Resources",
            "AllowTemporaryVoiceDownload",
            false,
            "Let the game download the story's temporary voice banks (v/t/*.acb) from the official " +
            "server again. Off by default: an offline build cannot fetch them, so those lines stay " +
            "silent. Turn it on while online and play the chapter; the ACBs land in the resource " +
            "folder's v/t/ and can then be shipped with the pack.");
        AllowTemporaryVoiceDownload = allowTemporaryVoiceDownload.Value;

        // 离线战斗录像（游戏自己的「其他 → 回放」）。关掉之后插件不再接管录像器：
        // 战斗起手/结束时那条录像链路整条不跑，排查卡顿时可以用来做 A/B。
        recordOfflineBattles = Config.Bind(
            "Replay",
            "RecordOfflineBattles",
            true,
            "Record offline (story / practice AI) battles into <resource root>/NewReplay so they can be " +
            "played back from the game's own replay menu. Turn it off to check whether replay recording " +
            "is involved in a battle-start stutter or freeze.");
        RecordOfflineReplays = recordOfflineBattles.Value;

        socketIoBindAddress = Config.Bind(
            "SocketIO",
            "BindAddress",
            "0.0.0.0",
            "Address used by the Socket.IO listener.");
        socketIoPort = Config.Bind(
            "SocketIO",
            "Port",
            29600,
            "Socket.IO port used by room hosting.");
        logOnlineProtocolMessages = Config.Bind(
            "SocketIO",
            "LogProtocolMessages",
            false,
            "联机时逐条打印 Socket.IO 消息（IN / OUT / ack）。默认关：这类日志在对局里量极大，" +
            "只在排查联机问题时打开；关着时它们仍以 Debug 级别输出（BepInEx 日志级别调到 Debug 也能看到）。");
        // 崩溃二分排查开关（2026-10-13）：打开一览崩溃的元凶疑似一览卡图管线之一环。
        // 开着它启动一局测试：若不再崩 ⇒ 元凶在管线里，可再逐项细分；若仍崩 ⇒ 管线清白。
        var diagSkipCardArt = Config.Bind(
            "Debug",
            "DiagSkipCardArtPipeline",
            false,
            "诊断开关：旁路一览卡图管线（材质接管/保活/借图包/清单注入），自定义卡显示原版图。" +
            "仅用于排查「打开卡牌一览崩溃」，平时务必保持 false。");
        CardMasterPatcher.DiagSkipCardArtPipeline = diagSkipCardArt.Value;
        if (CardMasterPatcher.DiagSkipCardArtPipeline)
        {
            Logger.LogWarning(
                "[Diag] DiagSkipCardArtPipeline=true：一览卡图管线已旁路（诊断模式，" +
                "自定义卡显示原版图）。若本次不再崩，元凶在管线里。");
        }
        // 建卡栈内 tile 钩子的临时旁路（2026-10-13）：定位「打开一览不翻页就崩」。
        var diagTileHooks = Config.Bind(
            "Debug",
            "DiagSkipTileHooks",
            false,
            "诊断开关：短路「建卡栈内」的 tile 钩子（ResetMaterial / AttachCardTexture / SetCardTexture）。" +
            "用于二分定位「打开卡牌一览崩溃」，平时务必保持 false。");
        CardMasterPatcher.DiagSkipTileHooks = diagTileHooks.Value;
        if (CardMasterPatcher.DiagSkipTileHooks)
        {
            Logger.LogWarning(
                "[Diag] DiagSkipTileHooks=true：**建卡栈内的 tile 钩子已全部短路**" +
                "（ResetMaterial / AttachCardTexture / SetCardTexture 的我们那份逻辑不执行）。" +
                "若本次不再崩，真凶就在这些钩子里；若仍崩，则与补图子系统无关。");
        }
        var diagRenderStack = Config.Bind(
            "Debug",
            "DiagSkipRenderStackHooks",
            false,
            "诊断开关：短路「渲染取图栈内」的接管钩子（FindCardMaterial / ReplaceShader / UpdateCardImage）。" +
            "用于二分定位，平时务必保持 false。");
        CardMasterPatcher.DiagSkipRenderStackHooks = diagRenderStack.Value;
        if (CardMasterPatcher.DiagSkipRenderStackHooks)
        {
            Logger.LogWarning(
                "[Diag] DiagSkipRenderStackHooks=true：**渲染取图栈内的接管钩子已全部短路**" +
                "（FindCardMaterial 材质接管 / ReplaceShader 换 shader / 大图卡面修补 的我们那份逻辑不执行）。" +
                "若本次不再崩，第二条崩溃路径就在这些钩子里。");
        }
        var diagBeat = Config.Bind(
            "Debug",
            "DiagBeat",
            false,
            "诊断开关：把卡图钩子进入/完成写进日志（[Beat] 行）。用于定位崩溃时最后执行的钩子，平时保持 false。");
        CardMasterPatcher.DiagBeatEnabled = diagBeat.Value;
        // 联机服务器配置（新系统）
        Server.OnlineRuntime.Initialize(new Server.Core.ServerConfig
        {
            BindAddress = socketIoBindAddress.Value,
            Port = socketIoPort.Value
        });
        aiStallTimeout = Config.Bind(
            "AI",
            "StallTimeoutSeconds",
            30f,
            "Seconds the enemy AI may make no progress before its turn is force ended. Use 0 to disable.");
        AITurnGuard.Configure(aiStallTimeout.Value);
        llmAIEnabled = Config.Bind("LLMAI", "Enabled", false,
            "Default state of the in-game LLM AI switch for new custom practice battles.");
        llmAIEndpoint = Config.Bind("LLMAI", "Endpoint", "https://api.openai.com/v1/chat/completions",
            "Backward-compatible API endpoint or /v1 base. Auto derives Responses and Chat Completions URLs.");
        llmAIResponsesEndpoint = Config.Bind("LLMAI", "ResponsesEndpoint", string.Empty,
            "Optional Responses API endpoint override.");
        llmAIChatCompletionsEndpoint = Config.Bind("LLMAI", "ChatCompletionsEndpoint", string.Empty,
            "Optional Chat Completions endpoint override.");
        llmAIApiMode = Config.Bind("LLMAI", "ApiMode", "Auto",
            "API mode: Auto, Responses, or ChatCompletions. Auto prefers Responses.");
        llmAIApiKey = Config.Bind("LLMAI", "ApiKey", string.Empty,
            "Bearer API key. This value is never written to the log or model payload.");
        llmAIModel = Config.Bind("LLMAI", "Model", string.Empty,
            "Model name.");
        llmAIReasoningEffort = Config.Bind("LLMAI", "ReasoningEffort", "high",
            "Reasoning effort: none, minimal, low, medium, high, or xhigh. Empty omits the field.");
        llmAITimeout = Config.Bind("LLMAI", "TimeoutSeconds", 12f,
            "Timeout for one model request.");
        llmAIMaxCandidates = Config.Bind("LLMAI", "MaxCandidates", 512,
            "Maximum legal actions at one simulated node before falling back to the original AI.");
        llmAIMaxPlanSteps = Config.Bind("LLMAI", "MaxPlanSteps", 12,
            "Maximum number of actions accepted in one TurnPlan.");
        llmAIMaxApiCallsPerTurn = Config.Bind("LLMAI", "MaxApiCallsPerTurn", 12,
            "Maximum model calls during one turn, including replans.");
        llmAIMaxResponseTokens = Config.Bind("LLMAI", "MaxResponseTokens", 768,
            "Legacy Chat Completions maximum response tokens.");
        llmAIMaxOutputTokens = Config.Bind("LLMAI", "MaxOutputTokens", 4096,
            "Responses API output budget shared by reasoning and final JSON.");
        llmAILethalSearchMaxPatterns = Config.Bind("LLMAI", "LethalSearchMaxPatterns", 32,
            "Maximum original-AI play patterns checked by local lethal search per decision state.");
        llmAILethalSearchBudgetMs = Config.Bind("LLMAI", "LethalSearchBudgetMs", 1000,
            "Total local lethal-search budget in milliseconds per decision state.");
        llmAIPromptFile = Config.Bind("LLMAI", "PromptFile", "Mods/AIData/llm_prompt.txt",
            "Optional prompt path relative to the game root. A built-in prompt is used when absent.");
        llmAIDebugLogPayloads = Config.Bind("LLMAI", "DebugLogPayloads", false,
            "Log public model payloads and responses. Authorization is never logged.");
        if (!LLMEndpointResolver.TryParseMode(llmAIApiMode.Value, out LLMApiMode apiMode))
        {
            Logger.LogWarning($"[LLMAI] ApiMode 取值无效 '{llmAIApiMode.Value}'；改用 Auto。");
            apiMode = LLMApiMode.Auto;
        }
        LLMAITurnController.Configure(new LLMAISettings
        {
            Enabled = llmAIEnabled.Value,
            Endpoint = llmAIEndpoint.Value,
            ResponsesEndpoint = llmAIResponsesEndpoint.Value,
            ChatCompletionsEndpoint = llmAIChatCompletionsEndpoint.Value,
            ApiMode = apiMode,
            ApiKey = llmAIApiKey.Value,
            Model = llmAIModel.Value,
            ReasoningEffort = llmAIReasoningEffort.Value,
            TimeoutSeconds = System.Math.Max(1f, llmAITimeout.Value),
            MaxCandidates = System.Math.Max(1, llmAIMaxCandidates.Value),
            MaxPlanSteps = System.Math.Max(1, llmAIMaxPlanSteps.Value),
            MaxApiCallsPerTurn = System.Math.Max(1, llmAIMaxApiCallsPerTurn.Value),
            MaxResponseTokens = System.Math.Max(64, llmAIMaxResponseTokens.Value),
            MaxOutputTokens = System.Math.Max(64, llmAIMaxOutputTokens.Value),
            LethalSearchMaxPatterns = System.Math.Max(0, llmAILethalSearchMaxPatterns.Value),
            LethalSearchBudgetMs = System.Math.Max(0, llmAILethalSearchBudgetMs.Value),
            PromptFile = llmAIPromptFile.Value,
            DebugLogPayloads = llmAIDebugLogPayloads.Value
        });
        aiUnknownCardPlayBonusMin = Config.Bind(
            "AI",
            "UnknownCardPlayBonusMin",
            0.5f,
            "Lowest play bonus given to a card that has no AI data. Set both bounds to 0 to keep the crash fix but stop the AI from playing such cards.");
        aiUnknownCardPlayBonusMax = Config.Bind(
            "AI",
            "UnknownCardPlayBonusMax",
            1.5f,
            "Highest play bonus given to a card that has no AI data. The original data keeps most numeric play bonuses between 0 and 2.");
        aiPriceUnpricedCards = Config.Bind(
            "AI",
            "PriceUnpricedCards",
            true,
            "Score spells and amulets whose AI tags describe an effect but never give it a value. Without this the AI leaves them in hand for the whole game.");
        aiRespectPlayLimitLocks = Config.Bind(
            "AI",
            "RespectPlayLimitLocks",
            false,
            "Leave cards the original data locked with a playLimit tag unpriced. Only 4 cards are both locked and unpriced, and all sit far below their threshold, so this changes nothing today; it guards against a future card whose threshold a synthesized bonus could cross.");
        aiLowLifeHealThreshold = Config.Bind(
            "AI",
            "LowLifeHealThreshold",
            10,
            "Leader healing only scores when the AI is at this much life or less. Use 0 to score it like any other unpriced effect.");
        AICardDataFallback.Configure(
            aiUnknownCardPlayBonusMin.Value,
            aiUnknownCardPlayBonusMax.Value,
            aiPriceUnpricedCards.Value,
            aiRespectPlayLimitLocks.Value,
            aiLowLifeHealThreshold.Value);
        bossRushAbilityPicker = Config.Bind(
            "BossRush",
            "AbilityPicker",
            true,
            "Shows a 随便选 button on the BossRush ability select screen that offers every configured buff instead of the three random candidates. Set to false to hide the button and keep the original random selection.");
        BossRushAbilityPicker.Configure(bossRushAbilityPicker.Value);
        CustomFormats.Initialize();
        BossRushOfflineData.Initialize();
        BossRushReferenceExporter.Export();

        try
        {
            var harmony = new Harmony("GeorgesZebit.Shadowbus");
            try
            {
                // 最先做：把游戏里所有 Application.persistentDataPath 换到额外资源目录，
                // 越早越好（游戏读资源之前）。资源目录是后来才放进来的时候，
                // Plugin.Update 里的 Tick 会补上这一步。
                PersistentDataPathRedirect.SetHarmony(harmony);
                PersistentDataPathRedirect.Apply(harmony);

                // 紧接着：把 PlayerPrefs（注册表 HKCU\Software\Cygames\Shadowverse）
                // 搬到额外资源目录里的 PlayerPrefs.txt，游戏从一开始就读到本地值。
                PlayerPrefsRedirect.SetHarmony(harmony);
                PlayerPrefsRedirect.Apply(harmony);
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[Resources] persistentDataPath 重定向失败: {exception}");
            }
            Harmony.CreateAndPatchAll(typeof(DebugPatcher));
            Harmony.CreateAndPatchAll(typeof(DeckEdit));
            Harmony.CreateAndPatchAll(typeof(CardMasterPatcher));
            Harmony.CreateAndPatchAll(typeof(Offlinizer));
            Harmony.CreateAndPatchAll(typeof(FavoriteCardsPatches));

            // These two classes carry Harmony patches that were NEVER registered (so they never ran):
            // CardUiPatches -> the three prefixes that block the 鍒嗚В鍗＄墝 entry points, and
            // CardDedupUi   -> the GetFilteringIDList prefix that forces a list rebuild after a toggle.
            var cardDedupHarmony = Harmony.CreateAndPatchAll(typeof(CardDedupUi));
            int cardDedupCount = cardDedupHarmony.GetPatchedMethods().Count();
            Plugin.Logger.LogInfo(
                $"[CardDedupUi] 补丁注册完成：{cardDedupCount} 个方法" +
                (cardDedupCount == 0 ? "（该类只提供配置，本身没有补丁——正常）" : "") + "。");
            var cardDedupUiHarmony = Harmony.CreateAndPatchAll(typeof(CardUiPatches));
            Plugin.Logger.LogInfo(
                $"[CardUiPatches] 补丁注册完成：" +
                $"{cardDedupUiHarmony.GetPatchedMethods().Count()} 个方法。");
            var deckListHotReloadHarmony = Harmony.CreateAndPatchAll(typeof(DeckListHotReload));
            Logger.LogInfo(
                $"[DeckListHotReload] 补丁注册完成：" +
                $"{deckListHotReloadHarmony.GetPatchedMethods().Count()} 个方法。");
            Harmony.CreateAndPatchAll(typeof(FakeConnect));
            Harmony.CreateAndPatchAll(typeof(Server.OnlineRoomInputPatch));
            Harmony.CreateAndPatchAll(typeof(Server.SocketIoProfilePatch));
            Harmony.CreateAndPatchAll(typeof(Server.SocketIoCreateRoomIdentityPatch));
            Harmony.CreateAndPatchAll(typeof(Server.SocketIoEnterRoomIdentityPatch));
            Harmony.CreateAndPatchAll(typeof(Server.SocketIoCertificationViewerIdPatch));
            Harmony.CreateAndPatchAll(typeof(Server.SocketIoBattleDeckPatch));

            // 随机流同拍（spin）。
            //
            // 2026-10-09：这两个补丁类写好后**从未被注册**——本方法用的是「显式逐个
            // Harmony.CreateAndPatchAll」，而 Server/BattleRandomSync.cs 从建文件起
            // 就没被加进来。所以修复 B 一直是死代码，整局日志零 [SpinSync] 行。
            // 后果：两端 StableRandom 错拍，而随机选取（破坏 / 抽牌等）是各自本地算的
            // （orderList 只发不收，接收端不读 rand），于是两端选中的目标不同 →
            // 棋盘分歧 → 后续 ATTACK 被 OperateReceiveChecker 判非法（实测一局 5 次）。
            try
            {
                var spinAttachHarmony =
                    Harmony.CreateAndPatchAll(typeof(Server.BattleRandomSpinAttachPatch));
                var spinConsumeHarmony =
                    Harmony.CreateAndPatchAll(typeof(Server.BattleRandomSpinConsumePatch));
                Logger.LogInfo(
                    "[SpinSync] 补丁注册完成：" +
                    (spinAttachHarmony.GetPatchedMethods().Count() +
                     spinConsumeHarmony.GetPatchedMethods().Count()) +
                    " 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[SpinSync] 补丁应用失败：{exception}");
            }
            try
            {
                // Read-only diagnostics for hidden-card resolution. This is isolated so
                // a game-version signature change cannot affect other patches.
                var hiddenCardDiagnosticsHarmony =
                    Harmony.CreateAndPatchAll(typeof(BattleHiddenCardDiagnostics));
                Logger.LogInfo(
                    $"[HiddenDiag] 补丁注册完成：" +
                    $"{hiddenCardDiagnosticsHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[HiddenDiag] 诊断补丁应用失败：{exception}");
            }
            try
            {
                // 接收端一致性校验：补上官方服务端的失步检测（读取 battleCode 与本地
                // 自算状态比对）。隔离注册——绑定失败不能影响其它补丁。
                var consistencyHarmony =
                    Harmony.CreateAndPatchAll(typeof(BattleConsistencyGuard));
                Logger.LogInfo(
                    $"[Consistency] 补丁注册完成：" +
                    $"{consistencyHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[Consistency] 一致性校验补丁应用失败：{exception}");
            }
            try
            {
                // 牌堆索引交换跟踪：下发洗牌种子后，把客户端的索引交换镜像回服务端登记表
                // （主机进程观测，覆盖双方）。隔离注册——绑定失败不能影响其它补丁。
                var shuffleTrackerHarmony =
                    Harmony.CreateAndPatchAll(typeof(BattleDeckShuffleTracker));
                Logger.LogInfo(
                    $"[IdxChange] 补丁注册完成：" +
                    $"{shuffleTrackerHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[IdxChange] 牌堆索引交换补丁应用失败：{exception}");
            }
            try
            {
                // 真实牌堆绑定同步：服务端自己洗牌用的种子，与它下发给客户端的
                // idxChangeSeed 是两个值 ⇒ 索引→卡号表从第一张牌起就与客户端不一致。
                // 这里让主机进程（它同时模拟双方牌堆）把真实绑定回写给服务端账本。
                // 隔离注册——绑定失败不能影响其它补丁。
                var deckSyncHarmony = Harmony.CreateAndPatchAll(typeof(BattleDeckBindingSync));
                Logger.LogInfo(
                    $"[DeckSync] 补丁注册完成：" +
                    $"{deckSyncHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[DeckSync] 真实牌堆绑定同步补丁应用失败：{exception}");
            }
            try
            {
                // 接收端「区域镜像」纠偏：消息声明的 from 与本地镜像不一致时，把 dummy 搬到
                // 声明所在的隐藏区，使 isCardInDeck 判定正确、卡落进正确的列表。不修的话
                // OperateReceiveChecker 会判 notHandCard，**整条打出动作被静默丢弃**
                // （卡渲染一下就没、效果永不结算、两端永久错位）。天体术师 / 埋葬那类。
                //
                // 2026-10-11：这个类写好后一直没被注册过，等于死代码。
                var mirrorGuardHarmony =
                    Harmony.CreateAndPatchAll(typeof(BattleReceiveMirrorGuard));
                Logger.LogInfo(
                    $"[MirrorGuard] 补丁注册完成：" +
                    $"{mirrorGuardHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[MirrorGuard] 区域镜像补丁应用失败：{exception}");
            }
            try
            {
                // 手牌视图列表的「空视图」护栏：视图条目的 GameObject 已被销毁而条目还在
                // 列表里时，手牌重排会在 iTween.Stop 抛 NullReferenceException，把
                // OperateMgr.PlayCard 整条炸断（葬送/召唤永不结算）。源头由 MirrorGuard
                // 修掉，这里是同一条链上的第二道护栏 + 肇事卡诊断。
                // 2026-10-16 房间 320371：MirrorGuard 改判 idx=40 之后紧接着就是
                // PlayActionMove 的 NullReferenceException（堆栈终点 HandControlEnemy.RearrangeHand）。
                var handViewGuardHarmony =
                    Harmony.CreateAndPatchAll(typeof(HandViewNullGuard));
                Logger.LogInfo(
                    $"[HandViewGuard] 补丁注册完成：" +
                    $"{handViewGuardHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[HandViewGuard] 手牌视图护栏应用失败：{exception}");
            }
            try
            {
                // 出牌回放（PLAY_HAND / PLAY_HAND_SELECT）的「一定回 Echo」保证 + 异常兜底 + 诊断。
                // 回放时 isEchoWait=true 是「暂不消费任何消息」的闸门，而唯一的清除点在
                // PlayHandCardReflection.SendEcho —— 它先读 receivedCard.Index、后清标志，
                // 于是**卡对象为 null 或发送抛异常 ⇒ 标志永远清不掉 ⇒ 永久卡死**。
                // 2026-10-16 房间 786951（葬送）实测就是这样卡 15 秒，且兜底 Echo 因传 -1
                // 在 InsertionTransformData 里空引用、从来没发出去过。
                var replayEchoHarmony =
                    Harmony.CreateAndPatchAll(typeof(ReplayEchoGuard));
                Logger.LogInfo(
                    $"[ReplayGuard] 补丁注册完成：" +
                    $"{replayEchoHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[ReplayGuard] 出牌回放补丁应用失败：{exception}");
            }
            try
            {
                // 手牌私有计数的跨端申报：奥义/解放奥义倒计时（skyboundArt）、吟唱计数（setChantCount）。
                // 原生只有 RegisterAlter 家族能跨端（spellboost/unionburst/fusion/attach 都在用），
                // 而这两个计数在 PC 客户端里**没有任何 NetworkSkill 变体发寄存器**
                // （NetworkSkill_change_super_skybound_art_count 只刷 UI；Skill_chant_count_change
                //  连 Network 变体都没有）⇒ 对手手牌是 dummy 时，计数永远停在基值 10/15，
                // 「解放奥义」这类条件在对手端永远不成立。这里补上与 RegisterChangeUnionBurstCount
                // 完全同构的寄存器，服务端折叠进 knownList，接收端用原生字段消费。
                var hiddenCountHarmony =
                    Harmony.CreateAndPatchAll(typeof(HiddenPrivateCountSync));
                Logger.LogInfo(
                    $"[HiddenCountSync] 补丁注册完成：" +
                    $"{hiddenCountHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[HiddenCountSync] 私有计数同步补丁应用失败：{exception}");
            }
            try
            {
                // 手牌 / 牌堆的**费用**变更申报。
                // NetworkSkill_cost_change.IsSend(:70141) 在「技能持有者卡还在手牌且未公开」
                // 时直接返回 false —— 像「死冥狩魂者：自己的从者进化时，使自己手牌中的
                // 这张卡片消费-4」这类自减费**一条寄存器都不发**。官方服务器自己跑游戏
                // 逻辑所以不需要；我们是转发式服务器，只能拿卡表基值投影 ⇒ 接收端
                // IsPlayCard(:107813) 判「PP 不足」⇒ 整条 PlayActions 被静默丢弃 ⇒ 永久分叉。
                // Skill_cost_change(:84613) 是全库唯一给卡加费用修正的技能类，挂它的 Start
                // 就覆盖了全部费用机制。载荷走原生 cost 通道、值取绝对值（幂等）。
                var hiddenCostHarmony =
                    Harmony.CreateAndPatchAll(typeof(HiddenCostSync));
                Logger.LogInfo(
                    $"[HiddenCostSync] 补丁注册完成：" +
                    $"{hiddenCostHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[HiddenCostSync] 费用同步补丁应用失败：{exception}");
            }
            try
            {
                // 手牌私有状态的**出站自检**。
                //
                // 上面两组补丁是「逐技能挂钩」：cost_change / union_burst_count /
                // skybound_art_count / chant_count_change。逐技能挂钩的固有问题是
                // **它只覆盖今天这道门**——下一次换个技能、换条异步回调、或者由
                // modifier 栈内部直接改值，就又是一次静默丢失，而且查起来一样费时。
                //
                // 这一层补的是「谁对私有状态负总责」：在唯一的非 Echo 出站组装入口
                // SendCardDataMaker.MakePlayActionsSendCardData(:167128) 之前，把本方
                // 手牌的真实状态与「已经申报过的状态」对一遍，凡有差异就补成 alter
                // 寄存器，随本条报文的 orderList 一起走原生通道。
                //
                // 因此不论状态是被哪个技能、哪条回调改的，只要出站这一刻与上次申报
                // 不同，就一定会被补上——与逐技能补丁共用同一份记账，不重复投递。
                var autoStateHarmony =
                    Harmony.CreateAndPatchAll(typeof(PrivateStateAutoSync));
                Logger.LogInfo(
                    $"[PrivateStateAutoSync] 补丁注册完成：" +
                    $"{autoStateHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[PrivateStateAutoSync] 出站自检补丁应用失败：{exception}");
            }
            try
            {
                // GetCardPlaceState(Assembly-CSharp:150090) 的「同索引多份」兜底。
                // 引擎会回收索引（牌离场后索引重新分配给新生成的牌），而接收端旧的卡对象
                // 没被清走 ⇒ 同一列表里同索引两份 ⇒ 原生 SingleOrDefault 抛异常 ⇒
                // 整条 OperateMgr.PlayCard 中断、这一手被整条跳过（2026-10-17 房间 827154
                // 实测就是因此少召唤一个随从、失步、回合开始超时判负）。
                // 只在确实重复时接管并按原生优先级取第一个，唯一匹配时行为逐字节不变。
                var placeStateHarmony =
                    Harmony.CreateAndPatchAll(typeof(PlaceStateGuard));
                Logger.LogInfo(
                    $"[PlaceStateGuard] 补丁注册完成：" +
                    $"{placeStateHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[PlaceStateGuard] 区域判定兜底补丁应用失败：{exception}");
            }
            try
            {
                // 接收端 uList 消费兜底：发送端把「这次技能要操作哪些卡」如实写进了 uList，List，
                // 但接收端 GetUnapprovedCardObj(121409) 的五维严格匹配
                // （skillCardIndex / publishedActiveSkillCount / skillMovementNum / IsInvoked /
                //  IsGotUnapproved）只要有任一维错拍就**静默返回空** ⇒ 技能什么都不做。
                // 2026-10-12 实测（幻狸老板娘）：客机收到
                //   unapproved=[23:0(Deck->Field) 16:0(Deck->Field) 39:0(Deck->Field) 31:0(Deck->Field)]
                // 却一张都没召唤（deck 29→29、field 3→3、随机空转 0），随后失步 + 回合停滞。
                var uListGuardHarmony =
                    Harmony.CreateAndPatchAll(typeof(ReceiveUnapprovedListGuard));
                Logger.LogInfo(
                    $"[UListGuard] 补丁注册完成：" +
                    $"{uListGuardHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[UListGuard] uList 兜底补丁应用失败：{exception}");
            }
            try
            {
                // 卡牌一览翻页内存守护（2026-10-12 玩家闪退日志确诊）：每页 16 张卡的
                // 材质/贴图只进不出，32 位进程快速翻页数页后地址空间耗尽 ⇒ 卡死/闪退。
                // 每页加载完成后节流卸载无引用资源（详见 CardListMemoryGuard 头注释）。
                var cardListMemoryHarmony =
                    Harmony.CreateAndPatchAll(typeof(CardListMemoryGuard));
                Logger.LogInfo(
                    $"[CardListMemory] 补丁注册完成：" +
                    $"{cardListMemoryHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[CardListMemory] 内存守护补丁应用失败：{exception}");
            }

            try
            {
                // 幻狸「预期 vs 两端实际」召唤诊断（2026-10-13）：219851 局协议层
                // 全一致但用户实测接收端召唤不对，补 CallOnSummonCards 双端观测点。
                var summonDiagHarmony =
                    Harmony.CreateAndPatchAll(typeof(SummonDiagnostics));
                Logger.LogInfo(
                    $"[SummonDiag] 补丁注册完成：" +
                    $"{summonDiagHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[CardListMemory] 卡牌一览内存守护补丁应用失败：{exception}");
            }
            try
            {
                // 追加回合（次元超越那类）：把技能声明的追加次数强制落到**施法者**身上。
                // 施法端自己若没涨 extraTurnCount，而对手端镜像涨了，两边就会各自等对方
                // 开回合 —— 整局回合死锁（实测 752451 局：主机开到第 11 回合、客机停在
                // 第 10 回合，双方互等）。
                //
                // 2026-10-11：这个类写好后一直没被注册过，等于死代码。
                var extraTurnHarmony =
                    Harmony.CreateAndPatchAll(typeof(Server.Room.ExtraTurnBridge));
                Logger.LogInfo(
                    $"[ExtraTurn] 补丁注册完成：" +
                    $"{extraTurnHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[ExtraTurn] 追加回合补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(BossRushPatches));
            try
            {
                // Isolated: an optional testing aid must not take down the rest of
                // the BossRush patches if the ability select screen changes.
                Harmony.CreateAndPatchAll(typeof(BossRushAbilityPicker));
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[BossRush] 能力选择补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(AIManager));
            Harmony.CreateAndPatchAll(typeof(LLMAIPatches));
            try
            {
                Harmony.CreateAndPatchAll(typeof(PracticeDualAI));
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[AIManager] 斗蛐蛐（AI 对 AI）补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(BossRushReferenceExporter));
            try
            {
                // Isolated: these patches bind to private and virtual game methods, and a
                // binding failure must not take down the patches that follow.
                Harmony.CreateAndPatchAll(typeof(AITurnGuard));
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[AITurnGuard] AI 停滞看门狗补丁应用失败：{exception}");
            }
            try
            {
                Harmony.CreateAndPatchAll(typeof(AICardDataFallback));
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[AICardData] AI 卡牌兜底补丁应用失败：{exception}");
            }
            try
            {
                // Guards cards that carry no AI data at all. Without it the original
                // EvaluatePlayValue dereferences a null AIData record.
                Harmony.CreateAndPatchAll(typeof(AIEvaluateTagCompatibility));
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[AICardData] AI 评分兼容补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(ActiveSkill));
            Harmony.CreateAndPatchAll(typeof(GeminizeSkillPatcher));
            Harmony.CreateAndPatchAll(typeof(AcquireSkillsSkillPatcher));
            Harmony.CreateAndPatchAll(typeof(MirrorSkillPatcher));
            Harmony.CreateAndPatchAll(typeof(MirrorResidentEffectPatcher));
            Harmony.CreateAndPatchAll(typeof(StoryOfflinePatches));
            try
            {
                // Story script battles take their enemy AI deck/style/emote from local
                // files; the count is logged so a silent registration failure is visible.
                var storyBattleAiHarmony =
                    Harmony.CreateAndPatchAll(typeof(StoryBattleAiPatches));
                Logger.LogInfo(
                    $"[StoryAI] 补丁注册完成：" +
                    $"{storyBattleAiHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[StoryAI] 剧情 AI 补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(LanguageVoicePatches));
            Harmony.CreateAndPatchAll(typeof(LanguageSelectionPatches));
            Harmony.CreateAndPatchAll(typeof(StoryTextLanguagePatches));
            Harmony.CreateAndPatchAll(typeof(LocalCardVoicePatches));
            Harmony.CreateAndPatchAll(typeof(BattleVfxGuards));
            try
            {
                // 游戏自带的 Red Shell 遥测：离线包不发上报，也省掉一次注定失败的 HTTPS 握手。
                var redShellHarmony = Harmony.CreateAndPatchAll(typeof(RedShellTelemetryGuards));
                int redShellSdkPatched = RedShellTelemetryGuards.ApplySdkPatch(redShellHarmony);
                Logger.LogInfo(
                    $"[RedShell] 遥测已拦截：" +
                    $"{redShellHarmony.GetPatchedMethods().Count() + redShellSdkPatched} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogWarning($"[RedShell] 遥测拦截失败：{exception.Message}");
            }
            Harmony.CreateAndPatchAll(typeof(BattleLogPatch));
            Harmony.CreateAndPatchAll(typeof(HomeMenuPatches));
            Harmony.CreateAndPatchAll(typeof(MyPageOtherPatches));
            Harmony.CreateAndPatchAll(typeof(ReplayOfflineData));
            // 回放兜底：融合这类"记录与状态对不上"的操作不再把整场回放钉死。
            Harmony.CreateAndPatchAll(typeof(ReplayPlaybackGuards));
            // 失焦诊断：窗口一失焦游戏就会暂停对局并屏蔽战斗输入（网络与回合计时器照跑），
            // 这条日志让玩家反馈的"联机卡死"一眼就能定性。
            Harmony.CreateAndPatchAll(typeof(FocusDiagnostics));
            // 失焦不再暂停对局（原逻辑只停本地输入、计时器照跑，观感是"卡死"）。
            Harmony.CreateAndPatchAll(typeof(FocusPauseGuard));
            // 主战者皮肤素材兜底：本地资源库缺某个皮肤的 UI 素材包时，
            // 用同一皮肤其它存在的素材顶替（皮肤缩略图/选择按钮图/卡组立绘三处常见缺口）。
            Harmony.CreateAndPatchAll(typeof(LeaderSkinAssetFallback));
            // 国服独占主战者移植：往角色表补行 + 补国服名字。
            Harmony.CreateAndPatchAll(typeof(ImportedLeaders));
            // 表情/语音数据兜底：表里查不到不让它抛异常（抛在协程里会把对局卡死）。
            Harmony.CreateAndPatchAll(typeof(EmotionDataGuard));
            // 国服简体中文文本覆盖：卡名 / 卡牌说明 / 卡面记述 / 关键词 / 系统文本。
            Harmony.CreateAndPatchAll(typeof(CnTextOverrides));
            // 语言重置时的两条引擎噪声：UIManager 协程 + CRIWARE 重复初始化提示。
            Harmony.CreateAndPatchAll(typeof(ResetNoiseGuards));
            Harmony.CreateAndPatchAll(typeof(ProfileOfflineData));
            Harmony.CreateAndPatchAll(typeof(ResourceRootPatches));
            Harmony.CreateAndPatchAll(typeof(DeckFormatUI));
            try
            {
                // 结算界面是所有模式共用的 prefab：把「任务」按钮整个删掉。
                var battleResultUiHarmony =
                    Harmony.CreateAndPatchAll(typeof(BattleResultUiPatches));
                Logger.LogInfo(
                    $"[BattleUI] 补丁注册完成：" +
                    $"{battleResultUiHarmony.GetPatchedMethods().Count()} 个方法。");
            }
            catch (System.Exception exception)
            {
                Logger.LogError($"[BattleUI] 结算界面补丁应用失败：{exception}");
            }
            Harmony.CreateAndPatchAll(typeof(RoomRuleSelectDialogCreatePatch));
            Harmony.CreateAndPatchAll(typeof(RoomRuleSelectDialogInitializePatch));
            Harmony.CreateAndPatchAll(typeof(RoomRuleSelectDialogDefaultSettingPatch));
            Harmony.CreateAndPatchAll(typeof(RoomRuleSelectDialogRefreshPatch));
            Harmony.CreateAndPatchAll(typeof(RoomRuleSelectDialogFormatButtonPatch));
            Harmony.CreateAndPatchAll(typeof(MyPageItemBattleRoomFormatResetPatch));
            Harmony.CreateAndPatchAll(typeof(PlayerControllerForOwnSelectDeckFormatPatch));
            Harmony.CreateAndPatchAll(typeof(RoomBaseInitializeDeckConfirmPatch));
            var roomReadyHarmony =
                Harmony.CreateAndPatchAll(typeof(RoomReadyButtonGuard));
            Logger.LogInfo(
                $"[RoomReady] 准备按钮诊断/兜底刷新注册完成：" +
                $"{roomReadyHarmony.GetPatchedMethods().Count()} 个方法。");
            var roomPresenceHarmony =
                Harmony.CreateAndPatchAll(typeof(RoomOpponentPresenceGuard));
            Logger.LogInfo(
                $"[RoomPresence] 对手存在状态守卫注册完成：" +
                $"{roomPresenceHarmony.GetPatchedMethods().Count()} 个方法。");
            var heartbeatHarmony =
                Harmony.CreateAndPatchAll(typeof(ClientHeartbeatTolerance));
            Logger.LogInfo(
                $"[Heartbeat] 客户端心跳容错注册完成：" +
                $"{heartbeatHarmony.GetPatchedMethods().Count()} 个方法。");
            Harmony.CreateAndPatchAll(typeof(RoomRuleSettingTopBarFormatPatch));
            Harmony.CreateAndPatchAll(typeof(GuestRoomUnlimitedBasePatch));
            Harmony.CreateAndPatchAll(typeof(LocalDeckCodePatches));
            Harmony.CreateAndPatchAll(typeof(CardNumberSearch));
            var deckFormatRulesHarmony =
                Harmony.CreateAndPatchAll(typeof(CustomFormatDeckEditRules));
            Logger.LogInfo(
                $"[CustomFormats] Deck edit rule registration complete: " +
                $"{deckFormatRulesHarmony.GetPatchedMethods().Count()} 个方法。");
            Harmony.CreateAndPatchAll(typeof(CustomDeckCreateFlow));
            var formatBattleRulesHarmony =
                Harmony.CreateAndPatchAll(typeof(CustomFormatBattleRules));
            Logger.LogInfo(
                $"[CustomFormats] Battle rule registration complete: " +
                $"{formatBattleRulesHarmony.GetPatchedMethods().Count()} 个方法。");

            var nativeFontHarmony =
                Harmony.CreateAndPatchAll(typeof(NativeFontSelector));
            Logger.LogInfo(
                $"[NativeFont] 统一字库选择器注册完成：" +
                $"{nativeFontHarmony.GetPatchedMethods().Count()} 个方法。");

            // 兜底审计：任何「写了 Harmony 补丁却没被上面显式注册」的类在这里被点名并补注册。
            // 这一类缺陷在本项目已反复出现（BattleRandomSync / BattleReceiveMirrorGuard /
            // ExtraTurnBridge 都栽过），所以留一道机械护栏 —— 漏注册必上日志，不再静默。
            PatchRegistrationAudit.ApplyMissingPatches(harmony);

        }
        catch (System.Exception exception)
        {
            Logger.LogError($"Harmony 补丁应用失败：{exception}");
        }
    }

    private void Update()
    {
        // 资源文件夹可能是开游戏之后才放进来的：发现之后在这里补打重定向补丁。
        PersistentDataPathRedirect.Tick();
        PlayerPrefsRedirect.Tick();
        TaskWatchdog.Tick();
        PracticeDualAI.Update();
        AITurnGuard.Update();
        AICardDataFallback.Update();
        BossRushReferenceExporter.Tick();
        CardMasterPatcher.Tick();
        CardUiPatches.Tick();
        CardDedupUi.Tick();
        UiProbe.Tick();
        EchoWaitGuard.Tick();
    }

    private void OnDestroy()
    {
        LocalCardVoicePatches.Clear();
        LLMAITurnController.CancelAll("plugin_destroyed");
        Server.OnlineRuntime.Shutdown();
    }
}
