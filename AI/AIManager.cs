using Cute;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Globalization;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using Wizard;
using Wizard.Dialog.Setting;

namespace Shadowbus
{
    /// <summary>
    /// 入口按钮的文字守卫：把标签固定成我们自己写的那串（按钮模板可能带 UILocalize 会把它改回去），
    /// 并且**跟随游戏的文本语言**（简体 / 繁体 / 英文）重新解析。
    ///
    /// 语言每 0.5 秒复查一次：`CustomPreference.GetTextLanguage()` 不适合每帧调用，
    /// 而这个节奏足够让玩家切语言后立刻看到正确的按钮文字。
    /// </summary>
    internal sealed class CustomPracticeButtonLabelGuard : MonoBehaviour
    {
        private const int LanguageCheckIntervalFrames = 30;

        private UILabel _label;
        private string _simplified;
        private string _traditional;
        private string _english;
        private int _framesUntilLanguageCheck;
        private string _applied;

        public void Initialize(UILabel label, string simplified, string traditional, string english)
        {
            _label = label;
            _simplified = simplified;
            _traditional = traditional;
            _english = english;
            _framesUntilLanguageCheck = 0;
            ApplyLabel();
        }

        private void LateUpdate()
        {
            if (_label == null)
            {
                return;
            }

            if (_framesUntilLanguageCheck-- > 0)
            {
                if (_label.text != _applied)
                {
                    ApplyLabel();
                }

                return;
            }

            _framesUntilLanguageCheck = LanguageCheckIntervalFrames;
            ApplyLabel();
        }

        private void ApplyLabel()
        {
            if (_label == null)
            {
                return;
            }

            _applied = StoryTextLanguagePatches.ResolveUiText(_simplified, _traditional, _english);
            _label.text = _applied;
            _label.overflowMethod = UILabel.Overflow.ShrinkContent;
        }
    }

    public class AIManager
    {
        private const string CustomPracticeButtonName = "ShadowbusCustomPracticeButton";

        /// <summary>「斗蛐蛐」：AI 对 AI（我方也交给 AI 打）。放在「自定义对手」右边。</summary>
        private const string DualAiButtonName = "ShadowbusDualAiPracticeButton";

        private const string CustomPracticeButtonLabelSimplified = "自定义练习";
        private const string CustomPracticeButtonLabelTraditional = "自訂練習";
        private const string CustomPracticeButtonLabelEnglish = "Custom Practice";

        private const string DualAiButtonLabelSimplified = "斗蛐蛐";
        private const string DualAiButtonLabelTraditional = "鬥蛐蛐";
        private const string DualAiButtonLabelEnglish = "AI vs AI";

        // 配置页按钮（CustomPracticeSetupWindow.SetButtonSelected）用的就是这一对精灵，
        // 它们是设置页那种蓝色；设置页 ItemButton 模板自带的精灵名不一定是这套。
        private const string BlueButtonNormalSprite = "btn_common_01_m_off";
        private const string BlueButtonPressedSprite = "btn_common_01_m_on";
        private static bool _loadingOriginalPracticeDeckAssets;

        // Master key prefix of the AI data that Shadowbus registers from local CSV files.
        private const string LocalAIKeyPrefix = "shadowbus/ai/";

        // Emote CSV cells may use {LEADER} (aliases: {CHARA}, {VOICE}, optionally suffixed
        // with _ID) instead of a hard-coded voice prefix. It is replaced with the voice ID
        // prefix of the leader that was picked for the AI, so one CSV can serve every leader.
        private static readonly Regex LeaderVoiceIdPlaceholder =
            new Regex(@"\{\s*(?:LEADER|CHARA|VOICE)(?:_?ID)?\s*\}", RegexOptions.IgnoreCase);

        // Emotes whose voice ID is most likely to belong to the leader itself rather than to
        // a guest character, checked before falling back to the rest of the emote master.
        private static readonly ClassCharaPrm.EmotionType[] PreferredVoiceIdEmotions =
        {
            ClassCharaPrm.EmotionType.GREET,
            ClassCharaPrm.EmotionType.BATTLESTART_DIFF,
            ClassCharaPrm.EmotionType.BATTLESTART_SAME,
            ClassCharaPrm.EmotionType.WIN,
            ClassCharaPrm.EmotionType.LOSE,
            ClassCharaPrm.EmotionType.SELECT,
            ClassCharaPrm.EmotionType.LEADER_SELECT
        };

        // FaceID, MotionID and TextID cells may be written as {AUTO} to copy the values the
        // original data pairs with that VoiceID.
        private static readonly Regex OriginalEmoteDataPlaceholder =
            new Regex(@"^\s*\{\s*(?:AUTO|ORIG|ORIGINAL)\s*\}\s*$", RegexOptions.IgnoreCase);

        private const int EmoteCsvFaceIdColumn = 2;
        private const int EmoteCsvMotionIdColumn = 3;
        private const int EmoteCsvVoiceIdColumn = 4;
        private const int EmoteCsvTextIdColumn = 5;

        // Matches the defaults that Wizard.Emotion uses for blank cells: skin_01 and idle.
        private const string DefaultFaceId = "1";
        private const string DefaultMotionId = "1";

        // Key prefix of the emote master text that the original data pairs with an AI voice line,
        // for example ET_AI_02001_000_101 for the voice ID 02001_000_101.
        private const string AIEmoteTextIdPrefix = "ET_AI_";

        private sealed class OriginalEmoteData
        {
            public int FaceId;
            public int MotionId;
            public string Text;
        }

        private sealed class OriginalEmoteIndex
        {
            // Voice ID -> the data the original files pair with exactly that line.
            public Dictionary<string, OriginalEmoteData> ByVoiceId;

            // Voice ID without the leader prefix (for example 000_101) -> the data of whichever
            // leader the game happens to describe that line for. Only used as a fallback for
            // leaders whose own AI emote set is not part of this battle.
            public Dictionary<string, OriginalEmoteData> BySuffix;
        }

        internal sealed class CustomPracticeSettings
        {
            public DeckData Deck;
            public DeckData PlayerDeck;
            public int EnemyClassId;
            public int PlayerClassId;
            public ClassCharacterMasterData Leader;
            /// <summary>显式指定敌方主战者（剧情 AI 用；0 = 用 Leader）。</summary>
            public int EnemyCharaId;
            /// <summary>显式指定我方主战者 chara id（斗蛐蛐我方页选的皮肤主战者 / 剧情 AI 接管；0 = 按职业默认）。</summary>
            public int PlayerCharaId;
            /// <summary>显式指定敌方卡表（剧情 AI 用；null/空 = 用 Deck 选的卡组）。</summary>
            public List<int> EnemyDeckCardIds;
            /// <summary>剧情 AI 的 story_ai_setting id（0 = 不是剧情 AI）；用来反查篇章，选对章节表情表。</summary>
            public int StoryAiId;
            /// <summary>我方侧的剧情 AI id（斗蛐蛐我方页选了剧情 AI；0 = 我方不是剧情 AI）。
            /// 用于还原那场剧情战斗的专有主战者/场地/BGM。</summary>
            public int PlayerStoryAiId;
            public PracticeAISettingData AIPreset;
            public PracticeAISettingData PlayerAIPreset;
            public string LocalDeckCsvPath;
            public string LocalStyleCsvPath;
            public string LocalEmoteCsvPath;
            public int LogicLevel;
            /// <summary>我方 AI 的逻辑等级（斗蛐蛐两侧独立；-1 = 沿用 LogicLevel）。</summary>
            public int PlayerLogicLevel = -1;
            public int MaxLife;
            /// <summary>谁先攻（true = 我方先攻；null = 不干预，走原版默认）。
            /// 自定义对手与斗蛐蛐都用它；只有「随机」档需要每局重掷（见 <see cref="PlayerFirstTurnChoice"/>）。</summary>
            public bool? PlayerFirstTurn;

            /// <summary>
            /// 先攻选择的**原始档位**（-1 = 不干预；0 = 我方；1 = 随机；2 = 对方）。
            ///
            /// ⚠️ 「随机」必须留档位、不能只留掷出来的那个 bool：这一档要求**每局开局都重掷**
            /// （下同 <see cref="CustomPracticeSession.PlayerFirstTurnChoice"/>）。
            /// </summary>
            public int PlayerFirstTurnChoice = -1;

            public bool EnableLLMAI;
            public bool EnablePlayerAI;
            public bool PlayerAIUseLocalCsv;
            public string LocalPlayerDeckCsvPath;
            public string LocalPlayerStyleCsvPath;
            public string LocalPlayerEmoteCsvPath;
            /// <summary>我方卡组所属赛制（战斗规则只应用在我方侧；null = unlimited）。</summary>
            public string PlayerDeckFormatId;
        }

        internal sealed class CustomPracticeDeckChoice
        {
            public DeckData Deck;
            public int EnemyClassId;
            public bool IsOriginalPracticeDeck;
            public PracticeAISettingData OriginalAIPreset;
        }

        private sealed class CustomPracticeSession
        {
            public string DeckName;
            public List<int> EnemyDeck;
            public List<int> PlayerDeck;
            public int EnemyClassId;
            public int EnemyCharaId;
            public int Difficulty;
            public int LogicLevel;
            public int MaxLife;
            public int StyleId;
            public int EmoteId;
            public bool UseInnerEmote;
            public int EnemyAIId;
            public string DeckAIKey;
            public string StyleAIKey;
            public string EmoteAIKey;
            public int DifficultyDegreeId;
            public int FieldId;
            public bool LLMAIEnabled;
            public bool PlayerAIEnabled;
            public bool PlayerAIUseLocalCsv;
            public int PlayerClassId;
            /// <summary>我方主战者 chara id（0 = 按职业默认），重进对局时恢复用。</summary>
            public int PlayerCharaId;
            /// <summary>剧情战斗还原：那一场的专属场地（0 = 用练习场地）。</summary>
            public int StoryFieldId;
            /// <summary>剧情战斗还原：那一场的专属 BGM（null = 用默认 BGM）。</summary>
            public string StoryBgmId;
            /// <summary>先攻选择（自定义对手 / 斗蛐蛐各自的档位，true = 我方先攻；null = 不干预）。</summary>
            public bool? PlayerFirstTurn;

            /// <summary>
            /// 先攻选择的原始档位（-1 = 不干预；0 = 我方；1 = 随机；2 = 对方）。
            ///
            /// 「再次挑战」是**复用这份会话快照**重开的（<see cref="TryRestoreCustomPracticeForRetry"/>），
            /// 只存 <see cref="PlayerFirstTurn"/> 一个 bool 的话，重赛就会原样沿用第一局掷出的先后攻
            /// —— 玩家看到的正是「第一局随机、之后每局都固定成第一局的结果」。
            /// 所以这里留档位，开局时按档位重新掷（见 SetupBattlePlayersEvent 的 postfix）。
            /// </summary>
            public int PlayerFirstTurnChoice = -1;
            public string PlayerDeckAIKey;
            public string PlayerStyleAIKey;
            public string PlayerEmoteAIKey;
            /// <summary>我方卡组所属赛制（AI 侧没有赛制，保持原版规则）。</summary>
            public string PlayerDeckFormatId;
        }

        private static CustomPracticeSession ActiveCustomPracticeSession;

        /// <summary>
        /// 当前自定义练习的敌方职业（0 = 没有进行中的自定义练习）。
        /// 回放录制要用：离线局没有服务器下发的职业，只能从我们自己的起局参数里拿。
        /// </summary>
        internal static int CurrentEnemyClassId =>
            ActiveCustomPracticeSession != null ? ActiveCustomPracticeSession.EnemyClassId : 0;

        /// <summary>
        /// 当前自定义练习中我方卡组所属的赛制 ID（null / unlimited = 没有应用赛制）。
        /// 战斗规则（血量 / 先攻进化点）只按它应用在我方侧；AI 侧永远走原版。
        /// </summary>
        internal static string ActivePlayerDeckFormatId =>
            ActiveCustomPracticeSession?.PlayerDeckFormatId;

        // Set while the practice retry flow is starting a rematch the player just picked a deck
        // for. The session snapshot still holds the deck the first battle was set up with, and
        // restoring it would silently undo that choice.
        private static bool RetryDeckChosenByPlayer;

        /// <summary>
        /// Called from the practice retry flow after the player confirmed a deck in the rematch
        /// dialog, before the battle is rebuilt.
        /// </summary>
        internal static void NotifyRetryDeckChosenByPlayer()
        {
            RetryDeckChosenByPlayer = true;
        }

        internal static bool IsActiveCustomPracticeBattle(BattleManagerBase battleMgr)
        {
            if (ActiveCustomPracticeSession == null || !(battleMgr is SingleBattleMgr) || battleMgr.IsBattleEnd)
            {
                return false;
            }

            DataMgr dataMgr = GameMgr.GetIns()?.GetDataMgr();
            return dataMgr != null &&
                   dataMgr.m_BattleType == DataMgr.BattleType.Practice &&
                   dataMgr.m_EnemyAIDeckId == int.MinValue;
        }

        internal static bool IsLLMAIEnabledForBattle(BattleManagerBase battleMgr)
        {
            return IsActiveCustomPracticeBattle(battleMgr) && ActiveCustomPracticeSession.LLMAIEnabled;
        }

        /// <summary>
        /// 练习模式点「对战」：跳过原版的「选择卡组」弹窗，直接进入职业选择页
        /// （自定义对手 / 斗蛐蛐按钮所在页——卡组在那里选，原版那一步纯属多余）。
        /// 兜底：玩家**一张可用卡组都没有**时放行原版流程——原版弹窗带「创建新卡组」入口，
        /// 玩家能照原版方式建卡组；跳过的话原版职业按钮练习会拿空卡组开战。
        /// </summary>
        [HarmonyPatch(typeof(MyPageItemSoroPlay), "OnClickPracticeTypeBattle")]
        [HarmonyPrefix]
        public static bool MyPageItemSoroPlay_OnClickPracticeTypeBattle_Prefix()
        {
            if (GetUnlimitedDeckChoicesWithoutOriginal().Count == 0)
            {
                return true;
            }

            GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_BTN_DECIDE);
            GameMgr.GetIns().GetDataMgr().m_BattleType = DataMgr.BattleType.Practice;
            UIManager.GetInstance().ChangeViewScene(
                UIManager.ViewScene.ClassSelectionPage,
                null,
                ClassSelectionPageParam.CreatePracticeSelect());
            return false;
        }

        /// <summary>
        /// 单人「对战自定义」入口的职业选择页：原版「决定」按钮恒灰。
        /// 直接 patch <see cref="ClassSelectionPage.SetActiveDecideButton"/> 把
        /// PracticeSelect 模式的 isActive 强制为 false——原版初始化协程之后再把按钮
        /// 点亮也会被这里按住（之前在 CreateClassButton 后缀里压暗，就被原版的
        /// SetActiveDecideButton(!_useSubClass) 覆盖回亮了）。其它模式（组牌/剧情）不受影响。
        /// </summary>
        [HarmonyPatch(typeof(ClassSelectionPage), "SetActiveDecideButton")]
        [HarmonyPrefix]
        public static void ClassSelectionPage_SetActiveDecideButton_Prefix(
            ClassSelectionPage __instance, ref bool isActive)
        {
            if (__instance.Mode == ClassSelectionPage.eMode.PracticeSelect)
            {
                isActive = false;
            }
        }

        [HarmonyPatch(typeof(ClassSelectionPage), "CreateClassButton")]
        [HarmonyPostfix]
        public static void ClassSelectionPage_CreateClassButton_Postfix(ClassSelectionPage __instance)
        {            if (__instance.Mode != ClassSelectionPage.eMode.PracticeSelect ||
                __instance._classButtonGrid == null ||
                __instance._classButtonParts == null ||
                __instance._classCharacterMasterDatas == null ||
                __instance._classCharacterMasterDatas.Count == 0)
            {
                return;
            }

            Transform customButtonParent = __instance._classButtonGrid.transform.parent;
            if (customButtonParent == null || customButtonParent.Find(CustomPracticeButtonName) != null)
            {
                return;
            }

            try
            {
                ResourcesManager resourcesManager = Toolbox.ResourcesManager;

                // 位置：法师（class 3）与龙族（class 4）两个职业按钮的中点，往上一个按钮高度；
                // 「自定义对手」的**左侧**再和法师（伊莎贝尔）按钮的左侧对齐。
                // 「斗蛐蛐」**保持第一版的位置**：按未对齐前的坐标往右一格（不要再跟着动）。
                Vector3 customGridPosition = ResolveCustomPracticeGridPosition(__instance);
                float cellWidth = __instance._classButtonGrid != null ? __instance._classButtonGrid.cellWidth : 105f;
                Vector3 dualAiGridPosition = customGridPosition + new Vector3(cellWidth, 0f, 0f);

                // 样式：用设置页那个蓝色按钮（OptionSettingPrefab.m_itemButton），
                // 而不是原来克隆的职业选择方块。拿不到模板时退回旧的克隆方式。
                GameObject customButtonObject = TryCreateBlueCustomPracticeButton(
                    __instance,
                    customButtonParent,
                    customGridPosition,
                    CustomPracticeButtonName,
                    CustomPracticeButtonLabelSimplified,
                    CustomPracticeButtonLabelTraditional,
                    CustomPracticeButtonLabelEnglish,
                    dualAi: false,
                    alignLeftWithClassId: 3);
                if (customButtonObject != null)
                {
                    TryCreateBlueCustomPracticeButton(
                        __instance,
                        customButtonParent,
                        dualAiGridPosition,
                        DualAiButtonName,
                        DualAiButtonLabelSimplified,
                        DualAiButtonLabelTraditional,
                        DualAiButtonLabelEnglish,
                        dualAi: true,
                        alignLeftWithClassId: 0);

                    // 顺手把「官方练习 AI 卡组」的加载放到后台做掉：
                    // 以前是点按钮时才加载，第一次点必然卡一下（之后就快了）。
                    BeginPracticeWarmup(__instance);
                    return;
                }

                GameObject buttonObject = NGUITools.AddChild(
                    customButtonParent.gameObject,
                    __instance._classButtonParts.gameObject);
                buttonObject.name = CustomPracticeButtonName;
                buttonObject.SetActive(true);
                buttonObject.transform.position = __instance._classButtonGrid.transform.TransformPoint(customGridPosition);

                ClassSelectionButton button = buttonObject.GetComponent<ClassSelectionButton>();
                Texture texture = resourcesManager.LoadObject<Texture>(
                    resourcesManager.GetAssetTypePath(
                        ClassSelectionButton.CLASS_SELECT_BUTTON_EMPTY,
                        ResourcesManager.AssetLoadPathType.ClassCharaButton,
                        true),
                    true,
                    false);

                button.Init(
                    __instance._classCharacterMasterDatas[0],
                    texture,
                    delegate
                    {
                        GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_TOGGLE_ON, false);
                        ShowDeckSelection(__instance, false);
                    },
                    false,
                    false,
                    false);

                button._texture.color = new Color(0.72f, 0.34f, 0.88f, 1f);
                foreach (UILocalize usedLabelLocalize in button._usedLabel.GetComponents<UILocalize>())
                {
                    usedLabelLocalize.enabled = false;
                    UnityEngine.Object.Destroy(usedLabelLocalize);
                }
                button._usedLabel.gameObject.SetActive(true);
                button._button.isEnabled = true;
                buttonObject.AddComponent<CustomPracticeButtonLabelGuard>().Initialize(
                    button._usedLabel,
                    CustomPracticeButtonLabelSimplified,
                    CustomPracticeButtonLabelTraditional,
                    CustomPracticeButtonLabelEnglish);

                // 旧样式也按同样的规则对齐左侧。
                AlignLeftEdgeWithClassButton(__instance, buttonObject, button._texture, 3);
                BeginPracticeWarmup(__instance);

            }
            catch (Exception exception)
            {
                Plugin.Logger.LogError($"[AIManager] 添加自定义练习按钮失败。\n{exception}");
            }
        }

        /// <summary>
        /// 把入口按钮的**左边界**对齐到某个职业按钮（默认是法师 / 伊莎贝尔，class 3）的左边界。
        ///
        /// 用 NGUI 的 <c>worldCorners[0]</c>（左下角）来对齐，而不是拿网格的 cellWidth 估：
        /// 职业按钮的实际宽度由 prefab 决定，和网格格宽并不总是相等，估算会差几个像素。
        /// </summary>
        private static void AlignLeftEdgeWithClassButton(
            ClassSelectionPage page,
            GameObject buttonObject,
            UIWidget buttonWidget,
            int referenceClassId)
        {
            if (page == null || buttonObject == null || buttonWidget == null)
            {
                return;
            }

            try
            {
                List<ClassSelectionButton> buttons = page._classSelectionButtonList?
                    .Where(classButton => classButton != null)
                    .ToList() ?? new List<ClassSelectionButton>();
                ClassSelectionButton reference = FindClassButton(buttons, referenceClassId);
                UIWidget referenceWidget = GetClassButtonWidget(reference);
                if (referenceWidget == null)
                {
                    return;
                }

                float deltaX = referenceWidget.worldCorners[0].x - buttonWidget.worldCorners[0].x;
                if (Mathf.Abs(deltaX) < 0.01f)
                {
                    return;
                }

                buttonObject.transform.position += new Vector3(deltaX, 0f, 0f);
                Plugin.Logger.LogDebug(
                    $"[AIManager] 已把按钮左边缘与职业 {referenceClassId} 的按钮对齐 " +
                    $"（平移 {deltaX:F1} px）。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 无法对齐按钮左边缘：{exception.Message}");
            }
        }

        /// <summary>
        /// 入口按钮该放的位置：法师（class 3）与龙族（class 4）两个职业按钮的中点，
        /// 再往上一个按钮高度。找不到这两个职业时退回「最右上角按钮的右上一格」。
        /// 返回的是职业按钮网格的局部坐标（调用方用 grid.TransformPoint 换算）。
        /// </summary>
        private static Vector3 ResolveCustomPracticeGridPosition(ClassSelectionPage page)
        {
            float cellWidth = page._classButtonGrid != null ? page._classButtonGrid.cellWidth : 105f;
            float cellHeight = page._classButtonGrid != null ? page._classButtonGrid.cellHeight : 90f;

            List<ClassSelectionButton> buttons = page._classSelectionButtonList?
                .Where(classButton => classButton != null)
                .ToList() ?? new List<ClassSelectionButton>();

            ClassSelectionButton witch = FindClassButton(buttons, 3);
            ClassSelectionButton dragon = FindClassButton(buttons, 4);
            if (witch != null && dragon != null)
            {
                Vector3 witchPosition = witch.transform.localPosition;
                Vector3 dragonPosition = dragon.transform.localPosition;
                return new Vector3(
                    (witchPosition.x + dragonPosition.x) * 0.5f,
                    Mathf.Max(witchPosition.y, dragonPosition.y) + cellHeight,
                    0f);
            }

            Transform topRight = buttons
                .Select(classButton => classButton.transform)
                .OrderByDescending(buttonTransform => buttonTransform.localPosition.x)
                .ThenByDescending(buttonTransform => buttonTransform.localPosition.y)
                .FirstOrDefault();
            return topRight != null
                ? topRight.localPosition + new Vector3(cellWidth, cellHeight, 0f)
                : Vector3.zero;
        }

        /// <summary>职业按钮用来显示头像的那个 <see cref="UITexture"/>（字段是私有的，反射拿）。</summary>
        private static readonly System.Reflection.FieldInfo ClassSelectionButtonTextureField =
            AccessTools.Field(typeof(ClassSelectionButton), "_texture");

        private static UIWidget GetClassButtonWidget(ClassSelectionButton button)
        {
            if (button == null || ClassSelectionButtonTextureField == null)
            {
                return null;
            }

            try
            {
                return ClassSelectionButtonTextureField.GetValue(button) as UIWidget;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static ClassSelectionButton FindClassButton(
            List<ClassSelectionButton> buttons,
            int classId)        {
            return buttons.FirstOrDefault(classButton =>
                classButton.ClassCharacterMasterData != null &&
                classButton.ClassCharacterMasterData.class_id == classId);
        }

        /// <summary>
        /// 用设置页的蓝色按钮模板做一个长方形入口按钮，构造方式与配置页
        /// `CustomPracticeSetupWindow.CreateNativeButton` 完全一致（那套按钮的颜色是对的）。
        /// 模板拿不到时返回 false，由调用方走旧的克隆方式。
        /// </summary>
        private static GameObject TryCreateBlueCustomPracticeButton(
            ClassSelectionPage page,
            Transform parent,
            Vector3 gridPosition,
            string buttonName,
            string labelSimplified,
            string labelTraditional,
            string labelEnglish,
            bool dualAi,
            int alignLeftWithClassId)
        {
            SettingBase settingTemplate = UIManager.GetInstance()?.OptionSettingPrefab;
            if (settingTemplate == null || settingTemplate.m_itemButton == null)
            {
                return null;
            }

            if (parent.Find(buttonName) != null)
            {
                return parent.Find(buttonName).gameObject;
            }

            GameObject buttonObject = NGUITools.AddChild(parent.gameObject, settingTemplate.m_itemButton);
            buttonObject.name = buttonName;
            buttonObject.transform.position = page._classButtonGrid.transform.TransformPoint(gridPosition);
            buttonObject.transform.localScale = Vector3.one;
            buttonObject.SetActive(true);

            ItemButton item = buttonObject.GetComponent<ItemButton>();
            if (item == null || item._button == null || item._sprite == null || item._label == null)
            {
                // 模板结构跟预期不一样：拆掉重建，交给调用方走旧的克隆方式，别在这里抛。
                Plugin.Logger.LogWarning(
                    "[AIManager] 选项设置按钮模板缺少预期的部件 " +
                    $"(ItemButton={item != null}, button={(item != null && item._button != null)}, " +
                    $"sprite={(item != null && item._sprite != null)}, label={(item != null && item._label != null)}); " +
                    "回退到纯克隆的职业按钮。");
                UnityEngine.Object.Destroy(buttonObject);
                return null;
            }

            item.SetActive_SeparatorLine(false);
            item.SetActive_SpriteOnButton(false);
            if (item._subLabel != null)
            {
                item._subLabel.gameObject.SetActive(false);
            }

            string label = StoryTextLanguagePatches.ResolveUiText(
                labelSimplified,
                labelTraditional,
                labelEnglish);
            int fontSize = Mathf.Max(12, item._label.fontSize);
            int width = Mathf.RoundToInt((fontSize * (label.Length + 0.6f) + 16) * 1.05f);
            int height = Mathf.RoundToInt(Mathf.Max(36, fontSize + 18) * 1.05f);

            item._sprite.ResetAnchors();
            item._sprite.pivot = UIWidget.Pivot.Center;
            item._sprite.transform.localPosition = Vector3.zero;
            item._sprite.SetDimensions(width, height);

            item._label.ResetAnchors();
            item._label.pivot = UIWidget.Pivot.Center;
            item._label.alignment = NGUIText.Alignment.Center;
            item._label.overflowMethod = UILabel.Overflow.ShrinkContent;
            item._label.SetDimensions(width - 12, height - 4);
            item._label.transform.localPosition = Vector3.zero;
            item.SetValue(label);
            if (item._collider != null)
            {
                item._collider.size = new Vector3(width, height, item._collider.size.z);
            }

            UIButton blueButton = item._button;
            // 和配置页一样显式指定精灵：设置页那个 ItemButton 模板自带的精灵不一定是
            // 这套蓝色（上一版「保留模板精灵」结果颜色反而不对），这两个名字才是蓝色按钮。
            blueButton.normalSprite = BlueButtonNormalSprite;
            blueButton.hoverSprite = BlueButtonNormalSprite;
            blueButton.pressedSprite = BlueButtonPressedSprite;
            UISprite buttonSprite = blueButton.GetComponent<UISprite>() ??
                                    blueButton.GetComponentInChildren<UISprite>(true);
            if (buttonSprite != null)
            {
                buttonSprite.spriteName = BlueButtonNormalSprite;
            }

            blueButton.isEnabled = true;
            blueButton.onClick.Clear();
            blueButton.onClick.Add(new EventDelegate(delegate
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_COMMON_BUTTON, false);
                ShowDeckSelection(page, dualAi);
            }));

            // 再挂一个 UIEventListener：万一 ItemButton 的 onClick 被别处清掉，
            // 这个入口也还能点开（上次出现过「点了没反应」）。
            UIEventListener.Get(buttonObject).onClick = delegate
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_COMMON_BUTTON, false);
                ShowDeckSelection(page, dualAi);
            };

            buttonObject.AddComponent<CustomPracticeButtonLabelGuard>().Initialize(
                item._label,
                labelSimplified,
                labelTraditional,
                labelEnglish);

            // 左侧对齐（只对「自定义对手」用）：对完再算「斗蛐蛐」的位置。
            if (alignLeftWithClassId > 0)
            {
                AlignLeftEdgeWithClassButton(page, buttonObject, item._sprite, alignLeftWithClassId);
            }

            Plugin.Logger.LogDebug(
                $"[AIManager] 已添加练习按钮 '{buttonName}'（label '{label}', aiVsAi={dualAi}）" +
                $"，位于网格位置 {gridPosition} " +
                $"（尺寸 {width}x{height}, 字体 {fontSize}, sprite '{BlueButtonNormalSprite}', " +
                $"localPosition={buttonObject.transform.localPosition}）。");
            return buttonObject;
        }

        private static void ShowDeckSelection(ClassSelectionPage page, bool dualAi)
        {
            if (_loadingOriginalPracticeDeckAssets)
            {
                return;
            }

            try
            {
                _loadingOriginalPracticeDeckAssets = true;
                page.StartCoroutine(ShowDeckSelectionPreloadCoroutine(page, dualAi));
            }
            catch (Exception exception)
            {
                _loadingOriginalPracticeDeckAssets = false;
                Plugin.Logger.LogError($"[AIManager] 开始打开自定义选牌器失败。\n{exception}");
                ShowMessage("Custom Practice", "Failed to open the practice deck selector. Check the BepInEx log.");
            }
        }

        private static IEnumerator ShowDeckSelectionPreloadCoroutine(ClassSelectionPage page, bool dualAi)
        {
            try
            {
                // 「加载中」转圈 —— 照抄原版「建立对战室」JoinRoom 协程的写法：
                // createInSceneCenterLoading(notBlack: true)。notBlack（无黑幕）是轻量路径，
                // 点击当帧就能渲染出来；黑底版要重建整块遮罩面板，重活一堵就永远上不了屏。
                UIManager.GetInstance().createInSceneCenterLoading(notBlack: true);
                yield return null;
                yield return null;

                // 资源预热正常在职业选择页出现按钮时就开始了（见 BeginPracticeWarmup）。
                // 万一没开始（比如从别的入口进的练习页），这里现开一个：宁可让玩家多等
                // 一两秒、也不要像以前那样在点击这一帧同步加载，把整页卡住。
                if (!_warmupStarted)
                {
                    BeginPracticeWarmup(page);
                }

                // 等预热跑完（上限 300 帧≈5 秒）：期间转圈正常转。
                yield return WaitForPracticeWarmup(300);
                ShowDeckSelectionAfterPreload(page, dualAi);
            }
            finally
            {
                // 异常也要收掉转圈，否则整个界面被 loading 的遮挡锁死。
                UIManager.GetInstance().closeInSceneCenterLoading(true, false);
                _loadingOriginalPracticeDeckAssets = false;
            }
        }

        private static void ShowDeckSelectionAfterPreload(ClassSelectionPage page, bool dualAi)
        {
            try
            {
                List<CustomPracticeDeckChoice> decks = GetPracticeDeckChoices();

                if (decks == null || decks.Count == 0)
                {
                    ShowMessage(CnTextOverrides.Ui("自定义练习", "自訂練習"), CnTextOverrides.Ui("没有可用的无限制卡组。请先在无限制卡组列表中创建一副非空卡组。", "沒有可用的無限制卡組。請先在無限制卡組列表中建立一副非空卡組。"));
                    return;
                }


                DialogBase dialog = UIManager.GetInstance().CreateDialogClose(false, false);
                dialog.SetSize(DialogBase.Size.XL);
                dialog.SetTitleLabel(dualAi
                    ? StoryTextLanguagePatches.ResolveUiText("斗蛐蛐（AI 对 AI）", "鬥蛐蛐（AI 對 AI）", "AI vs AI")
                    : StoryTextLanguagePatches.ResolveUiText("自定义练习", "自訂練習", "Custom Practice"));
                dialog.gameObject.AddComponent<CustomPracticeSetupWindow>().Initialize(dialog, page, decks, dualAi);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogError($"[AIManager] 打开自定义选牌器失败。\n{exception}");
                ShowMessage(CnTextOverrides.Ui("自定义练习", "自訂練習"), CnTextOverrides.Ui("读取无限制卡组失败，请查看 BepInEx 日志。", "讀取無限制卡組失敗，請查看 BepInEx 日誌。"));
            }
        }

        // ---------------------------------------------------------------- 后台预热
        //
        // 为什么要预热：这一套界面要用的东西（官方练习 AI 的 master 表、几十个 AI 卡组
        // bundle、每副牌展开出来的卡表）以前都是在**点按钮那一刻**才加载的，于是每次
        // 开游戏后的第一次点击必然卡一下（之后就都命中了缓存，不卡了）。
        // 现在改成：职业选择页一出现按钮就开始在后台分批做完，点击时直接拿结果。

        private static readonly List<CustomPracticeDeckChoice> CachedDeckChoices =
            new List<CustomPracticeDeckChoice>();

        private static bool _warmupStarted;
        private static bool _warmupRunning;
        private static bool _warmupAssetsReady;
        private static bool _warmupChoicesReady;
        private static int _warmupWaiters;

        /// <summary>
        /// 单人页点「练习赛」时就可以先热起来（那时离真正开设置窗还有好几步操作）。
        /// </summary>
        internal static void BeginPracticeWarmupEarly()
        {
            BeginPracticeWarmupCore(null, true);
        }

        private static void BeginPracticeWarmup(ClassSelectionPage page)
        {
            BeginPracticeWarmupCore(page, false);
        }

        /// <summary>
        /// 预热协程挂在 <see cref="Plugin.Instance"/> 上，而不是职业选择页上：
        /// 页面被销毁会把协程一起带走，那样就只剩「_warmupStarted=true 但永远热不完」，
        /// 点击时只能超时等 300 帧再退回同步构建 —— 又变回卡顿。
        /// </summary>
        private static void BeginPracticeWarmupCore(MonoBehaviour page, bool early)
        {
            if (_warmupStarted && (_warmupChoicesReady || _warmupRunning))
            {
                return;
            }

            if (Plugin.Instance == null)
            {
                return;
            }

            _warmupStarted = true;
            _warmupRunning = true;
            try
            {
                Plugin.Instance.StartCoroutine(PracticeWarmupCoroutine(early));
                Plugin.Logger.LogInfo(
                    $"[AIManager] 练习预热已在后台开始（来自 " +
                    $"{(page == null ? "单人页面" : page.GetType().Name)}, early={early}）。");
            }
            catch (Exception exception)
            {
                _warmupRunning = false;
                Plugin.Logger.LogWarning($"[AIManager] 无法启动练习预热：{exception.Message}");
            }
        }

        /// <summary>卡组或卡表被热重载后调用：下次进练习页重新预热。</summary>
        internal static void InvalidatePracticeWarmup()
        {
            _warmupStarted = false;
            _warmupRunning = false;
            _warmupAssetsReady = false;
            _warmupChoicesReady = false;
            CachedDeckChoices.Clear();
            // 剧情 AI 列表也是从 master + 剧情 CSV 推出来的，跟着一起作废。
            CustomPracticeSetupWindow.ResetStoryAiChoicesCache();
        }

        /// <summary>
        /// 预加载「设置窗」里主战者头像用到的素材（<c>ClassCharaButton</c>）。
        ///
        /// 设置窗（自定义练习 / 斗蛐蛐共用）打开时才会去加载当前职业那一排主战者的头像包，
        /// 第一次点必然卡一下。这里在练习页出现按钮时就按「可用 + 已获得」把八个职业的都加载好
        /// （跟设置窗自己用的过滤条件一致），之后两边点开都不再等素材。
        /// </summary>
        private static IEnumerator PreloadPracticeLeaderAssets()
        {
            float startedAt = Time.realtimeSinceStartup;
            List<string> paths = null;
            try
            {
                List<ClassCharacterMasterData> leaders = Data.Master?.ClassCharacterList?
                    .Where(leader => leader != null && leader.is_usable && leader.IsAcquired &&
                                     leader.class_id >= 1 && leader.class_id <= 8)
                    .ToList();
                if (leaders == null || leaders.Count == 0 || Toolbox.ResourcesManager == null)
                {
                    yield break;
                }

                paths = leaders
                    .Select(leader => leader.skin_id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Distinct()
                    .Select(skinId => Toolbox.ResourcesManager.GetAssetTypePath(
                        skinId,
                        ResourcesManager.AssetLoadPathType.ClassCharaButton,
                        false))
                    .Where(path => !string.IsNullOrEmpty(path))
                    .ToList();
                if (paths.Count == 0)
                {
                    yield break;
                }

            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 无法构建领袖预加载清单：{exception.Message}");
                yield break;
            }

            bool completed = false;
            try
            {
                Toolbox.ResourcesManager.StartCoroutine_LoadAssetGroupAsync(
                    paths,
                    delegate { completed = true; },
                    false);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 启动领袖预加载失败：{exception.Message}");
                yield break;
            }

            const int timeoutFrames = 600;
            for (int frame = 0; frame < timeoutFrames && !completed; frame++)
            {
                yield return null;
            }

            if (completed)
            {
                // 这批头像是给设置窗用的常驻素材：设置窗自己会在切职业 / 关闭时
                // RemoveAssetGroup，那会把这里预热的也一起卸掉，于是每次重开都重新读盘
                // → 又是卡顿。登记成常驻，设置窗那边就不会再卸它们（见 ReleaseLeaderButtonAssets）。
                foreach (string path in paths)
                {
                    ResidentLeaderButtonPaths.Add(path);
                }
            }

        }

        /// <summary>预热过、要求常驻的主战者头像素材路径（设置窗不许卸）。</summary>
        private static readonly HashSet<string> ResidentLeaderButtonPaths = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>设置窗释放头像素材时调用：只放掉不是常驻的那些，常驻的留着下次秒开。</summary>
        internal static void ReleaseLeaderButtonAssets(List<string> paths)
        {
            if (paths == null || paths.Count == 0 || Toolbox.ResourcesManager == null)
            {
                return;
            }

            List<string> disposable = paths.Where(path => !ResidentLeaderButtonPaths.Contains(path)).ToList();
            if (disposable.Count > 0)
            {
                try
                {
                    Toolbox.ResourcesManager.RemoveAssetGroup(disposable);
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogWarning($"[AIManager] 释放领袖按钮资源失败：{exception.Message}");
                }
            }

            int kept = paths.Count - disposable.Count;
            if (kept > 0)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 保留了 {kept} 个预加载的领袖按钮包常驻 " +
                    "（已释放 " + disposable.Count + "）。");
            }
        }

        private static IEnumerator PracticeWarmupCoroutine(bool early)
        {
            // 一进游戏就开始热的时候先让首页自己的加载先跑完，别跟它抢 IO。
            if (early)
            {
                yield return new WaitForSeconds(1.5f);
            }

            float startedAt = Time.realtimeSinceStartup;
            EnsureOriginalPracticeAIMasters();
            yield return null;

            // 两个预热并行跑（每帧各推进一步）：105 个卡组包 + 296 个领袖按钮包
            // 串行要 1~4 秒，并行后总耗时 ≈ 两者较大者，缩短用户能感知的预热窗口。
            // _warmupAssetsReady 语义不变：卡组包一就绪就置位（等待方不等按钮包）。
            IEnumerator deckPreload = PreloadOriginalPracticeDeckAssets();
            IEnumerator leaderPreload = PreloadPracticeLeaderAssets();
            bool deckDone = false, leaderDone = false;
            while (!(deckDone && leaderDone))
            {
                if (!deckDone && !deckPreload.MoveNext())
                    deckDone = true;
                if (!leaderDone && !leaderPreload.MoveNext())
                    leaderDone = true;
                if (deckDone && !_warmupAssetsReady)
                    _warmupAssetsReady = true;
                yield return null;
            }
            _warmupAssetsReady = true;

            // 分批构建：每帧几副牌，避免在玩家挑职业的时候掉帧。
            List<CustomPracticeDeckChoice> unlimited = null;
            try
            {
                unlimited = GetUnlimitedDeckChoicesWithoutOriginal();
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 练习预热无法列出本地卡组：{exception.Message}");
            }

            if (unlimited != null)
            {
                CachedDeckChoices.AddRange(unlimited);
            }

            yield return BuildOriginalPracticeDeckChoicesChunked(4);

            // 剧情 AI 列表也在打开设置窗时要：324 组设置各要 3 次 File.Exists + 读两份 CSV。
            // 以前它是在点开窗口那一帧同步做的（＝开游戏后第一次点必然卡），一并搬到这里分帧建。
            yield return CustomPracticeSetupWindow.BuildStoryAiChoicesChunked(4);

            _warmupChoicesReady = true;
            _warmupRunning = false;
        }

        /// <summary>等预热完成，最多等 <paramref name="maxFrames"/> 帧（约 60 帧 = 1 秒）。</summary>
        private static IEnumerator WaitForPracticeWarmup(int maxFrames)
        {
            if (_warmupChoicesReady)
            {
                yield break;
            }

            _warmupWaiters++;
            int frames = 0;
            while (!_warmupChoicesReady && frames++ < maxFrames)
            {
                // 预热根本没开（按钮没建出来、或者被吊销了）时不用干等：几帧之后直接兜底。
                if (!_warmupStarted && frames > 5)
                {
                    break;
                }

                yield return null;
            }

            _warmupWaiters--;
            if (!_warmupChoicesReady)
            {
                Plugin.Logger.LogWarning(
                    "[AIManager] 练习预热仍在进行；先用已就绪的内容打开选牌器 " +
                    "（其余按需加载）。");
                // 兜底：把还没算出来的部分同步补出来，避免列表里少了原作练习卡组。
                CompleteWarmupSynchronously();
            }
        }

        private static void CompleteWarmupSynchronously()
        {
            if (_warmupChoicesReady)
            {
                return;
            }

            try
            {
                if (CachedDeckChoices.Count == 0)
                {
                    CachedDeckChoices.AddRange(GetUnlimitedDeckChoicesWithoutOriginal());
                }

                CachedDeckChoices.AddRange(GetOriginalPracticeDeckChoices());
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 练习预热兜底失败：{exception.Message}");
            }
            finally
            {
                _warmupChoicesReady = true;
            }
        }

        private static List<CustomPracticeDeckChoice> GetPracticeDeckChoices()
        {
            if (_warmupChoicesReady && CachedDeckChoices.Count > 0)
            {
                return new List<CustomPracticeDeckChoice>(CachedDeckChoices);
            }

            CompleteWarmupSynchronously();
            return new List<CustomPracticeDeckChoice>(CachedDeckChoices);
        }

        private static IEnumerator PreloadOriginalPracticeDeckAssets()
        {
            EnsureOriginalPracticeAIMasters();

            List<PracticeAISettingData> settings = Data.Master?.PracticeAISettingList?
                .GetSettingDataTable()?
                .Where(setting => setting != null && setting.DeckId >= 9100 && setting.DeckId <= 9899)
                .ToList() ?? new List<PracticeAISettingData>();
            if (settings.Count == 0 || Toolbox.ResourcesManager == null)
            {
                yield break;
            }

            List<string> paths = settings
                .Select(setting => GetAIDeckFileName(setting.DeckId))
                .Where(fileName => !string.IsNullOrEmpty(fileName))
                .Distinct()
                .Select(fileName => Toolbox.ResourcesManager.GetAssetTypePath(
                    fileName,
                    ResourcesManager.AssetLoadPathType.Master,
                    false))
                .Where(path => !string.IsNullOrEmpty(path))
                .ToList();
            if (paths.Count == 0)
            {
                yield break;
            }

            bool completed = false;
            try
            {
                Toolbox.ResourcesManager.StartCoroutine_LoadAssetGroupAsync(
                    paths,
                    delegate { completed = true; },
                    false);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 启动原版练习 AI 卡组预加载失败：{exception.Message}");
                yield break;
            }

            int frames = 0;
            while (!completed && frames++ < 900)
            {
                yield return null;
            }
            if (!completed)
            {
                Plugin.Logger.LogWarning(
                    "[AIManager] 预加载原版练习 AI 卡组包超时；用已加载的资源继续。");
            }
        }

        /// <summary>本地的无限制卡组（不含「原作练习」那些官方 AI 卡组）。</summary>
        internal static List<CustomPracticeDeckChoice> GetUnlimitedDeckChoicesWithoutOriginal()
        {
            DeckGroup deckGroup = DeckListUtility.DeckGroupDataBase?.FirstOrDefault(group =>
                group != null &&
                group.DeckFormat == Format.Unlimited &&
                group.AttributeType == DeckAttributeType.CustomDeck);

            return deckGroup?.DeckDataList?
                .Where(deck =>
                    deck != null &&
                    deck.GetCardIdList() != null &&
                    deck.GetCardIdList().Count > 0)
                .Select(deck => new CustomPracticeDeckChoice
                {
                    Deck = deck,
                    EnemyClassId = ResolveEnemyClassId(deck)
                })
                .ToList() ?? new List<CustomPracticeDeckChoice>();
        }

        /// <summary>
        /// 「原作练习」卡组列表（每个官方练习 AI 一副）。每副牌都要读一个 TextAsset 并展开，
        /// 一次性做完会卡帧，所以预热时不走这里，而是走
        /// <see cref="BuildOriginalPracticeDeckChoicesChunked"/>。
        /// </summary>
        private static List<CustomPracticeDeckChoice> GetOriginalPracticeDeckChoices()
        {
            var choices = new List<CustomPracticeDeckChoice>();
            List<PracticeAISettingData> settings = ResolveOriginalPracticeSettings();
            int choiceNumber = 0;
            foreach (PracticeAISettingData setting in settings)
            {
                CustomPracticeDeckChoice choice = CreateOriginalPracticeDeckChoice(setting, ref choiceNumber);
                if (choice != null)
                {
                    choices.Add(choice);
                }
            }

            return choices;
        }

        /// <summary>每帧做几副，避免预热时在职业选择页掉帧。</summary>
        private static IEnumerator BuildOriginalPracticeDeckChoicesChunked(int perFrame)
        {
            List<PracticeAISettingData> settings = ResolveOriginalPracticeSettings();
            int choiceNumber = 0;
            int processedInFrame = 0;
            int added = 0;
            foreach (PracticeAISettingData setting in settings)
            {
                CustomPracticeDeckChoice choice = CreateOriginalPracticeDeckChoice(setting, ref choiceNumber);
                if (choice != null)
                {
                    CachedDeckChoices.Add(choice);
                    added++;
                }

                if (++processedInFrame >= Mathf.Max(1, perFrame))
                {
                    processedInFrame = 0;
                    yield return null;
                }
            }

        }

        /// <summary>原作练习 AI 设置表 → 已排好序、只保留可用职业的那一份清单。</summary>
        private static List<PracticeAISettingData> ResolveOriginalPracticeSettings()
        {
            EnsureOriginalPracticeAIMasters();

            List<PracticeAISettingData> settingTable = Data.Master?.PracticeAISettingList?
                .GetSettingDataTable();

            List<PracticeAISettingData> nonNullSettings = settingTable?
                .Where(setting => setting != null)
                .ToList() ?? new List<PracticeAISettingData>();
            int classBoundSettings = nonNullSettings.Count(setting =>
                setting.ClassId >= 1 && setting.ClassId <= 8);
            int stockDeckSettings = nonNullSettings.Count(setting =>
                setting.DeckId >= 9100 && setting.DeckId <= 9899);
            string settingSample = string.Join(", ", nonNullSettings
                .Take(8)
                .Select(setting => $"{setting.ClassId}/{setting.Difficulty}/{setting.DeckId}"));
            // 设置表形状 + 8 条样本：排查用，日常降为 Debug。
            Plugin.Logger.LogDebug(
                $"[AIManager] 官方练习 AI 设置表形状：" +
                $"classBound={classBoundSettings}, stockDeckIds={stockDeckSettings}, " +
                $"sample=[{settingSample}]。");

            List<PracticeAISettingData> settings = nonNullSettings
                .Where(setting => setting.ClassId >= 1 && setting.ClassId <= 8)
                .OrderBy(setting => setting.ClassId)
                .ThenBy(setting => setting.Difficulty)
                .ThenBy(setting => setting.DeckId)
                .ToList();

            // A partially initialized/offline master can expose the deck ids before the
            // class column is available. Stock practice ids still identify the classes.
            if (settings.Count == 0 && stockDeckSettings > 0)
            {
                settings = nonNullSettings
                    .Where(setting => setting.DeckId >= 9100 && setting.DeckId <= 9899)
                    .OrderBy(setting => setting.DeckId)
                    .ToList();
                Plugin.Logger.LogWarning(
                    "[AIManager] 练习设置没有可用的职业 id；回退到原版练习卡组 id。");
            }

            return settings;
        }

        /// <summary>一副官方练习 AI 卡组 → 一条可选的卡组数据。失败返回 null（并记一行日志）。</summary>
        private static CustomPracticeDeckChoice CreateOriginalPracticeDeckChoice(
            PracticeAISettingData setting,
            ref int choiceNumber)
        {
            try
            {
                List<int> cardIds = GetOriginalPracticeDeckCardIds(setting);
                if (cardIds == null || cardIds.Count == 0)
                {
                    return null;
                }

                int enemyClassId = ResolveOriginalPracticeClassId(setting);
                string className = GameMgr.GetIns().GetDataMgr().GetClanNameByKey(enemyClassId);
                string fileName = GetAIDeckFileName(setting.DeckId);
                var deck = new DeckData(Format.Unlimited, DeckAttributeType.CustomDeck);
                deck.SetDeckID(-100000000 - choiceNumber++);
                deck.SetDeckName($"{CnTextOverrides.Ui("原作练习", "原作練習")} {className} / {CnTextOverrides.Ui("难度", "難度")} {setting.Difficulty + 1} [{fileName}]");
                deck.SetDeckClassID(enemyClassId);
                deck.SetDeckSubClassID(10);
                deck.SetDeckSleeveID(3000011L);
                deck.SetDeckIsComplete(true);
                deck.SetCardIdList(cardIds);

                return new CustomPracticeDeckChoice
                {
                    Deck = deck,
                    EnemyClassId = enemyClassId,
                    IsOriginalPracticeDeck = true,
                    OriginalAIPreset = setting
                };
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 暴露原版练习卡组 {setting.DeckId} 失败：" +
                    exception.Message);
                return null;
            }
        }

        private static int ResolveOriginalPracticeClassId(PracticeAISettingData setting)
        {
            if (setting != null && setting.ClassId >= 1 && setting.ClassId <= 8)
            {
                return setting.ClassId;
            }

            // Stock practice ids are 91xx..98xx: the middle digit identifies the
            // class (elf=1, royal=2, ..., nemesis=8).
            int classId = setting == null ? 0 : (setting.DeckId / 100) % 10;
            return classId >= 1 && classId <= 8 ? classId : 1;
        }

        /// <summary>
        /// The title master normally loads these tables before the stock practice flow is
        /// opened.  With the offline title/task path that ordering is not guaranteed, so
        /// make the custom practice selector self-sufficient.  Loading the small text
        /// masters here is synchronous and does not contact the server.
        /// </summary>
        private static void EnsureOriginalPracticeAIMasters()
        {
            if (Data.Master == null)
            {
                Plugin.Logger.LogWarning("[AIManager] Master 不可用；无法列出原版练习卡组。");
                return;
            }

            try
            {
                List<PracticeAISettingData> settings = Data.Master.PracticeAISettingList?.GetSettingDataTable();
                if (settings == null || settings.Count == 0)
                {
                    string settingsPath = Toolbox.ResourcesManager.GetAssetTypePath(
                        "ai/practice_ai_setting",
                        ResourcesManager.AssetLoadPathType.Master,
                        true);
                    Data.Master.StartLoadPracticeAISettingData(settingsPath);
                    Plugin.Logger.LogInfo(
                        $"[AIManager] 已在本地加载原版练习 AI 设置表：" +
                        $"{Data.Master.PracticeAISettingList?.GetSettingDataTable()?.Count ?? 0} 条。");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法加载原版练习 AI 设置表：{exception.Message}");
            }

            if (Data.Master.AIDeckFileNameList != null)
            {
                return;
            }

            try
            {
                string fileListPath = Toolbox.ResourcesManager.GetAssetTypePath(
                    "ai/ai_deck_filelist",
                    ResourcesManager.AssetLoadPathType.Master,
                    true);
                TextAsset fileListAsset = Toolbox.ResourcesManager.LoadObject(fileListPath, true, false) as TextAsset;
                if (fileListAsset == null)
                {
                    throw new InvalidDataException("ai/ai_deck_filelist TextAsset is unavailable.");
                }

                Data.Master.AIDeckFileNameList = new AIDeckFileNameList(
                    Utility.ConvertCSV_Array(fileListAsset.ToString(), true));
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法加载原版 AI 卡组文件名清单：{exception.Message}");
            }
        }

        private static List<int> GetOriginalPracticeDeckCardIds(PracticeAISettingData setting)
        {
            if (setting == null)
            {
                return new List<int>();
            }

            EnsureOriginalPracticeAIMasters();
            string fileName = GetAIDeckFileName(setting.DeckId);
            if (string.IsNullOrEmpty(fileName))
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 卡组 id {setting.DeckId} 没有映射的原版 AI 卡组文件名。");
                return new List<int>();
            }

            string key = "ai/" + fileName;
            DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
            if (setting.Difficulty <= 2 || setting.DeckId == 9100)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 解析原版练习卡组：class={setting.ClassId}, " +
                    $"difficulty={setting.Difficulty}, deckId={setting.DeckId}, file='{fileName}', key='{key}'.");
            }

            // Prefer the game's normal loader.  If conversion is unavailable because the
            // title's LoadDetail has not finished yet, the raw CSV fallback below still
            // exposes the real card IDs to the selector and the battle loader can register
            // the same data later.
            try
            {
                Data.Master.StartLoadAIDeckData(setting.DeckId);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 卡组 {setting.DeckId} 的 StartLoadAIDeckData 失败：{exception.Message}");
                TryLoadOriginalAIDeckAssetFromCsv(key);
            }

            AICardDataAssetSet assetSet = null;
            if (Data.Master.AIDeckDic == null ||
                !Data.Master.AIDeckDic.TryGetValue(key, out assetSet) ||
                assetSet?.Set == null || assetSet.Set.Count == 0)
            {
                TryLoadOriginalAIDeckAssetFromCsv(key);
                Data.Master.AIDeckDic?.TryGetValue(key, out assetSet);
            }

            if ((setting.Difficulty <= 2 || setting.DeckId == 9100) && assetSet != null)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 原版卡组资源 '{key}' 包含 " +
                    $"{assetSet.Set?.Count ?? 0} 行资源，展开后的卡={ExpandAIDeckCardIds(assetSet).Count}。");
            }

            List<int> directCardIds = ExpandAIDeckCardIds(assetSet);
            if (directCardIds.Count > 0)
            {
                return directCardIds;
            }

            try
            {
                dataMgr.RegisterAIDeckData();
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 读取 '{key}' 时 RegisterAIDeckData 失败：{exception.Message}");
            }

            List<int> cardIds = null;
            try
            {
                cardIds = AIDataLibrary.GetAIDeckCardList(key);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug(
                    $"[AIManager] 读取 '{key}' 时 GetAIDeckCardList 失败：{exception.Message}");
            }
            if (cardIds != null && cardIds.Count > 0)
            {
                return cardIds.ToList();
            }

            Plugin.Logger.LogWarning(
                $"[AIManager] 原版练习卡组 {setting.DeckId} 未产出任何卡 " +
                $"(class={setting.ClassId}, difficulty={setting.Difficulty}, file='{fileName}', key='{key}', " +
                $"assetRows={assetSet?.Set?.Count ?? 0}).");

            return new List<int>();
        }

        private static List<int> ExpandAIDeckCardIds(AICardDataAssetSet assetSet)
        {
            return (assetSet?.Set ?? new List<AICardDataAsset>())
                .Where(asset => asset != null && asset.CardID > 0 && asset.CardNum > 0)
                .SelectMany(asset => Enumerable.Repeat(asset.CardID, asset.CardNum))
                .ToList();
        }

        private static bool TryLoadOriginalAIDeckAssetFromCsv(string key)
        {
            if (Data.Master == null || string.IsNullOrEmpty(key))
            {
                return false;
            }

            Data.Master.AIDeckDic ??= new Dictionary<string, AICardDataAssetSet>();
            if (Data.Master.AIDeckDic.TryGetValue(key, out AICardDataAssetSet existing) &&
                ExpandAIDeckCardIds(existing).Count > 0)
            {
                return true;
            }

            try
            {
                string assetPath = Toolbox.ResourcesManager.GetAssetTypePath(
                    key,
                    ResourcesManager.AssetLoadPathType.Master,
                    true);
                TextAsset textAsset = Toolbox.ResourcesManager.LoadObject(assetPath, true, false) as TextAsset;
                if (textAsset == null)
                {
                    Plugin.Logger.LogWarning(
                        $"[AIManager] 找不到原版 AI 卡组资源：key='{key}', path='{assetPath}'。");
                    return false;
                }

                var assetSet = new AICardDataAssetSet();
                List<string[]> rows = Utility.ConvertCSV_Array(textAsset.ToString(), true);
                foreach (string[] columns in rows)
                {
                    try
                    {
                        var asset = new AICardDataAsset(columns);
                        if (asset.CardID > 0 && asset.CardNum > 0)
                        {
                            assetSet.Set.Add(asset);
                        }
                    }
                    catch (Exception rowException)
                    {
                        Plugin.Logger.LogDebug(
                            $"[AIManager] 已忽略原版 AI 卡组 '{key}' 中格式错误的行：" +
                            rowException.Message);
                    }
                }

                if (assetSet.Set.Count == 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[AIManager] 原版 AI 卡组资源 '{key}' 解析后没有可用行 " +
                        $"（rows={rows?.Count ?? 0}）。");
                    return false;
                }

                Data.Master.AIDeckDic[key] = assetSet;
                Plugin.Logger.LogInfo(
                    $"[AIManager] 已从 CSV 兜底加载原版 AI 卡组 '{key}'：" +
                    $"{ExpandAIDeckCardIds(assetSet).Count} 张卡。");
                return true;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法直接读取原版 AI 卡组 '{key}'：{exception.Message}");
                return false;
            }
        }

        private static string GetAIDeckFileName(int deckId)
        {
            try
            {
                string fileName = Data.Master?.AIDeckFileNameList?.GetFileName(deckId);
                if (!string.IsNullOrEmpty(fileName))
                {
                    return fileName;
                }
            }
            catch
            {
            }

            // The filename master is occasionally not available during the offline title
            // bootstrap. Reconstruct the deterministic stock practice name so the bundled
            // CSV can still be loaded.
            return GetKnownPracticeAIDeckFileName(deckId);
        }

        private static string GetKnownPracticeAIDeckFileName(int deckId)
        {
            if (deckId < 9100 || deckId > 9899)
            {
                return string.Empty;
            }

            int classId = (deckId / 100) % 10;
            string[] classNames =
            {
                string.Empty, "elf", "royal", "witch", "dragon", "necromancer", "vampire", "bishop", "nemesis"
            };
            if (classId < 1 || classId >= classNames.Length)
            {
                return string.Empty;
            }

            string className = classNames[classId];
            int variant = deckId % 100;
            if (variant == 0 || variant == 2 || variant == 3 || variant == 4)
            {
                int level = variant == 0 ? 1 : variant == 2 ? 3 : variant == 3 ? 4 : 5;
                return $"ai_deck_{className}_lv{level}";
            }
            if (variant == 5)
            {
                return $"ai_deck_{className}_lv4_ver2";
            }
            if (variant == 6)
            {
                return $"ai_deck_{className}_lv5_ver2";
            }
            if (variant == 7)
            {
                return $"ai_deck_{className}_lv5_ver3";
            }

            return $"ai_deck_{className}_temp_ver{variant - 7}";
        }

        private static int ResolveEnemyClassId(DeckData deck)
        {
            int deckClassId = deck.GetDeckClassID();
            if (deckClassId >= 1 && deckClassId <= 8)
            {
                return deckClassId;
            }

            try
            {
                CardMaster cardMaster = CardMaster.GetInstanceForBattle();
                int inferredClassId = deck.GetCardIdList()
                    .Select(cardId => cardMaster?.GetCardParameterFromId(cardId))
                    .Where(card => card != null && (int)card.Clan >= 1 && (int)card.Clan <= 8)
                    .GroupBy(card => (int)card.Clan)
                    .OrderByDescending(group => group.Count())
                    .Select(group => group.Key)
                    .FirstOrDefault();
                if (inferredClassId >= 1 && inferredClassId <= 8)
                {
                    Plugin.Logger.LogWarning(
                        $"[AIManager] 卡组 '{deck.GetDeckName()}' 的职业 {deckClassId} 无效；" +
                        $"AI 对方改用推断出的职业 {inferredClassId}。");
                    return inferredClassId;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 推断卡组 '{deck.GetDeckName()}' 的职业失败：{exception.Message}");
            }

            Plugin.Logger.LogWarning(
                $"[AIManager] 卡组 '{deck.GetDeckName()}' 没有可用的职业；AI 对方使用职业 1。");
            return 1;
        }

        internal static void StartCustomPractice(ClassSelectionPage page, CustomPracticeSettings settings)
        {
            try
            {
                PracticeDualAI.ClearConfiguration();
                int classId = settings.EnemyClassId;
                // 剧情 AI 会连卡表一起接管（否则官方 AI 数据对应的卡组和实际卡组对不上）。
                List<int> deckCardIds = settings.EnemyDeckCardIds != null && settings.EnemyDeckCardIds.Count > 0
                    ? new List<int>(settings.EnemyDeckCardIds)
                    : settings.Deck.GetCardIdList().ToList();
                PracticeData practiceData = GetPracticeData(classId);
                int fieldId = practiceData?.Battle3dFieldId ?? 1;
                // 剧情战斗还原：那一场的专属场地与 BGM（由章节参数 override 提供，见下）。
                int storyFieldId = 0;
                string storyBgmId = null;

                // 剧情 AI 可以显式指定敌方主战者（剧情敌方主战者不是「已拥有主战者」，
                // 在主战者栏里选不到），所以这里优先用它。
                ClassCharacterMasterData enemyLeader = settings.Leader;
                if (settings.EnemyCharaId > 0)
                {
                    ClassCharacterMasterData storyLeader =
                        GameMgr.GetIns().GetDataMgr().GetCharaPrmByCharaId(settings.EnemyCharaId);
                    if (storyLeader != null)
                    {
                        enemyLeader = storyLeader;
                    }
                    else
                    {
                        Plugin.Logger.LogWarning(
                            $"[AIManager] 敌方角色 {settings.EnemyCharaId} 不在本地角色表里；" +
                            $"回退到所选的领袖 {settings.Leader?.chara_id}。");
                    }
                }

                string leaderVoiceId = ResolveLeaderVoiceId(enemyLeader);

                UIManager.GetInstance().createInSceneCenterLoading(false, false, true, null);
                DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
                dataMgr.Load();
                List<int> playerDeckCardIds = settings.PlayerDeck?.GetCardIdList()?.ToList();
                if (playerDeckCardIds == null || playerDeckCardIds.Count == 0)
                {
                    playerDeckCardIds = dataMgr.GetCurrentDeckData()?.ToList() ?? new List<int>();
                }
                if (playerDeckCardIds.Count > 0)
                {
                    dataMgr.SetCurrentDeckData(playerDeckCardIds);
                }
                dataMgr.SetEnemyCharaId(enemyLeader.chara_id);

                // 剧情 AI：还原那场剧情战斗的舞台与双方配置。数据链：剧情 AI id 反查章节 ->
                // StorySpecialBattles/{storyId}.json（424 个人工校对的章节参数：敌我主战者、
                // battle3dfield_id、bgm_id、敌我表情变体）。
                // **表情表必须在主战者定稿之后按定稿 skin_id + 章节显式变体计算**——
                // 上一版按"当时的玩家皮肤"先算表情、后换主战者，导致表情表与主战者错配（实测踩过）。
                if (settings.StoryAiId > 0 || settings.PlayerStoryAiId > 0)
                {
                    int storyAiId = settings.StoryAiId > 0 ? settings.StoryAiId : settings.PlayerStoryAiId;
                    int storyArc = StoryAiEmoteVariants.ResolveSectionForAiId(storyAiId);
                    JObject chapter = TryReadStoryChapterOverride(storyAiId);

                    // ---- 双方主战者：整场剧情战斗是固定的一场，任一侧选了剧情 AI，
                    //      敌我主战者都按章节权威值接管（敌方 = 剧情敌人，我方 = 剧情主角）。----
                    int overrideEnemyChara = TryReadInt(chapter, "enemy_chara_id");
                    if (overrideEnemyChara > 0)
                    {
                        ClassCharacterMasterData chapterLeader =
                            dataMgr.GetCharaPrmByCharaId(overrideEnemyChara);
                        if (chapterLeader != null)
                        {
                            enemyLeader = chapterLeader;
                            dataMgr.SetEnemyCharaId(enemyLeader.chara_id);
                        }
                    }

                    int overridePlayerChara = TryReadInt(chapter, "player_chara_id");
                    if (overridePlayerChara > 0 && dataMgr.GetCharaPrmByCharaId(overridePlayerChara) != null)
                    {
                        settings.PlayerCharaId = overridePlayerChara;
                        // 显示层（GetCharaPrmByClassId(…, isCurrentChara:true)）读的是**职业级**
                        // 当前主战者（ClassCharaPrm._currentCharaId），与 DataMgr._playerCharaId
                        // 是两套状态——不同步它，战斗/准备画面仍显示默认主战者（实测踩过）。
                        ClassCharacterMasterData playerCharaData =
                            dataMgr.GetCharaPrmByCharaId(overridePlayerChara);
                        if (playerCharaData.class_id >= 1 && playerCharaData.class_id <= 8)
                        {
                            dataMgr.GetClassPrm(playerCharaData.class_id)
                                .SetCurrentCharaId(overridePlayerChara);
                        }

                    }

                    // ---- 场地：剧情那一场的 battle3dfield_id（覆盖练习场的随机场景）----
                    int chapterField = TryReadInt(chapter, "battle3dfield_id");
                    if (chapterField > 0)
                    {
                        fieldId = chapterField;
                        storyFieldId = chapterField;
                    }

                    // ---- BGM：剧情那一场的 bgm_id（练习战斗不走 SetStoryBgmID 通道，
                    //      由 BattleManagerBase.CreateBgmId 的 prefix 直接注入）----
                    string chapterBgm = TryReadString(chapter, "bgm_id");
                    if (!string.IsNullOrEmpty(chapterBgm) && chapterBgm != "0")
                    {
                        storyBgmId = chapterBgm;
                    }

                    // ---- 表情表：用**定稿后的主战者 skin** + 章节显式表情变体。
                    //      没被剧情接管的另一侧：仍查章节表情表（该皮肤若有本章变体就用）。
                    string enemyEmotionId = StoryAiEmoteVariants.ResolveEmotionId(enemyLeader.chara_id, storyArc);
                    string enemyVariation = TryReadString(chapter, "enemy_emotion_variation");
                    if (!string.IsNullOrEmpty(enemyVariation) && enemyVariation != "0")
                    {
                        enemyEmotionId = $"{enemyLeader.chara_id}_{enemyVariation}";
                    }

                    int playerSkinId = settings.PlayerCharaId > 0
                        ? settings.PlayerCharaId
                        : dataMgr.GetPlayerSkinId();
                    string playerVariation = TryReadString(chapter, "player_emotion_variation");
                    string playerEmotionId;
                    if (!string.IsNullOrEmpty(playerVariation) && playerVariation != "0")
                    {
                        playerEmotionId = $"{playerSkinId}_{playerVariation}";
                    }
                    else
                    {
                        int resolvedVariation = StoryAiEmoteVariants.ResolveVariation(playerSkinId, storyArc);
                        playerEmotionId = resolvedVariation > 0
                            ? $"{playerSkinId}_{resolvedVariation}"
                            : playerSkinId.ToString();
                    }

                    dataMgr.SetEnemyEmotionId(enemyEmotionId);
                    dataMgr.SetPlayerEmotionId(playerEmotionId);

                    // ---- 双方 buff：官方 special_battle_setting（每场剧情战斗独有的开场技能 /
                    //      起始PP / 起始生命 / 先攻）。这是服务端策划数据，资源包里没有；
                    //      有本地正文（Mods/StorySpecialBattles/{storyId}.json，与剧情模式同一条
                    //      数据口子）就走引擎原版注入口 SetSpecialBattleSetting——战斗核心层
                    //      会像 BossRush 一样自动应用，不需要任何 patch。没有就诚实回退普通对战。
                    JObject battleSetting = TryReadStoryBattleSettingBody(storyAiId);
                    if (battleSetting != null)
                    {
                        int rawPlayerFirst = TryReadInt(battleSetting, "player_first_turn");
                        bool? playerFirst = rawPlayerFirst == 1
                            ? true
                            : (rawPlayerFirst == 0 ? (bool?)false : null);
                        dataMgr.SetSpecialBattleSetting(
                            playerFirst,
                            playerSkill: TryReadString(battleSetting, "player_attach_skill") ?? string.Empty,
                            enemySkill: TryReadString(battleSetting, "enemy_attach_skill") ?? string.Empty,
                            playerPp: TryReadInt(battleSetting, "player_start_pp"),
                            enemyPp: TryReadInt(battleSetting, "enemy_start_pp"),
                            playerLife: TryReadInt(battleSetting, "player_start_life"),
                            playerMaxLife: TryReadInt(battleSetting, "player_start_life"),
                            enemyMaxLife: TryReadInt(battleSetting, "enemy_start_life"),
                            idOverrideBattleLogText: TryReadString(battleSetting, "id_override_in_battle_log") ?? string.Empty,
                            id: TryReadString(battleSetting, "id") ?? string.Empty,
                            banishEffectOverride: TryReadString(battleSetting, "banish_effect_override") ?? string.Empty,
                            tokenDrawEffectOverride: TryReadString(battleSetting, "token_draw_effect_override") ?? string.Empty,
                            specialTokenDrawEffectOverride: TryReadString(battleSetting, "special_token_draw_effect_override") ?? string.Empty,
                            skipResult: TryReadInt(battleSetting, "result_skip"),
                            isVsEffectOverride: TryReadInt(battleSetting, "vs_effect_override") == 1,
                            classDestroyEffectOverride: TryReadInt(battleSetting, "class_destroy_effect_override"));
                    }
                    else
                    {
                        dataMgr.ClearSpecialBattleSettingInfo();
                    }

                }

                int playerClassId = settings.PlayerClassId >= 1 && settings.PlayerClassId <= 8
                    ? settings.PlayerClassId
                    : dataMgr.GetPlayerClassId();
                if (settings.PlayerCharaId > 0)
                {
                    // 斗蛐蛐我方页选了皮肤主战者（或剧情 AI 接管我方）：直接指定 chara id。
                    dataMgr.SetPlayerCharaId(settings.PlayerCharaId);
                }
                else if (settings.PlayerDeck != null && settings.PlayerDeck.GetRawSkinId() > 0)
                {
                    // 组牌界面给卡组指定的主战者（deck 的 leader_skin_id，比如爱莲娜 3903）。
                    // 这条链路以前没被消费，进自定义对战回落成了职业默认主战者（桃乐丝/阿尔贝）。
                    int deckSkinId = settings.PlayerDeck.GetRawSkinId();
                    ClassCharacterMasterData deckLeader =
                        dataMgr.GetCharaPrmByCharaId(deckSkinId) ??
                        dataMgr.GetCharaPrmBySkinId(deckSkinId);
                    if (deckLeader != null)
                    {
                        dataMgr.SetPlayerCharaId(deckLeader.chara_id);
                        // 回写 settings：重进对局（再来一局）的 session 记录的是这个字段，
                        // 不回写的话恢复路径又会回落到职业默认主战者。
                        settings.PlayerCharaId = deckLeader.chara_id;
                        // 显示层（准备画面/战斗）读的是职业级 CurrentCharaId，与
                        // DataMgr._playerCharaId 是两套状态，必须同步（同剧情路径的坑）。
                        if (deckLeader.class_id >= 1 && deckLeader.class_id <= 8)
                        {
                            dataMgr.GetClassPrm(deckLeader.class_id)
                                .SetCurrentCharaId(deckLeader.chara_id);
                        }
                    }
                }
                else if (playerClassId != dataMgr.GetPlayerClassId())
                {
                    // A selectable original practice deck belongs to its own class. Align
                    // the battle-side leader/class with that deck just like the normal deck
                    // selector does, otherwise card clan parameters and the AI script use
                    // the profile's old class while the selected deck contains another one.
                    dataMgr.SetPlayerCharaIdByClassId(playerClassId, true);
                }
                PracticeAISettingData playerPreset = settings.PlayerAIPreset ??
                    GetPracticeAIPreset(playerClassId, settings.AIPreset.Difficulty);
                PracticeAISettingData builtinPlayerPreset = playerPreset ?? settings.AIPreset;
                var aiLoadingInfos = new List<AICsvLoadingInfo>
                {
                    new AICsvLoadingInfo(
                        settings.AIPreset.DeckId,
                        settings.AIPreset.StyleId,
                        settings.AIPreset.EmoteId)
                };
                if (settings.EnablePlayerAI && playerPreset != null &&
                    (playerPreset.DeckId != settings.AIPreset.DeckId ||
                     playerPreset.StyleId != settings.AIPreset.StyleId ||
                     playerPreset.EmoteId != settings.AIPreset.EmoteId))
                {
                    aiLoadingInfos.Add(new AICsvLoadingInfo(
                        playerPreset.DeckId,
                        playerPreset.StyleId,
                        playerPreset.EmoteId));
                }

                Data.Master.LoadAICsvList(
                    aiLoadingInfos,
                    delegate
                    {
                        try
                        {
                            string deckAIKey = RegisterLocalDeckCsv(settings.LocalDeckCsvPath) ??
                                "ai/" + Data.Master.AIDeckFileNameList.GetFileName(settings.AIPreset.DeckId);
                            string styleAIKey = RegisterLocalStyleCsv(settings.LocalStyleCsvPath) ??
                                "ai/" + Data.Master.AIStyleFileNameList.GetFileName(settings.AIPreset.StyleId);
                            string emoteAIKey = RegisterLocalEmoteCsv(settings.LocalEmoteCsvPath, leaderVoiceId, enemyLeader) ??
                                "ai/" + Data.Master.AIEmoteFileNameList.GetFileName(settings.AIPreset.EmoteId);

                            ClassCharacterMasterData playerLeader = settings.PlayerCharaId > 0
                                ? dataMgr.GetCharaPrmByCharaId(settings.PlayerCharaId) ??
                                  dataMgr.GetCharaPrmByClassId(playerClassId, true)
                                : dataMgr.GetCharaPrmByClassId(playerClassId, true);
                            string playerLeaderVoiceId = ResolveLeaderVoiceId(playerLeader);
                            string playerDeckAIKey = settings.EnablePlayerAI
                                ? RegisterLocalDeckCsv(settings.LocalPlayerDeckCsvPath) ??
                                  "ai/" + Data.Master.AIDeckFileNameList.GetFileName(builtinPlayerPreset.DeckId)
                                : "ai/" + Data.Master.AIDeckFileNameList.GetFileName(builtinPlayerPreset.DeckId);
                            string playerStyleAIKey = settings.EnablePlayerAI
                                ? RegisterLocalStyleCsv(settings.LocalPlayerStyleCsvPath) ??
                                  "ai/" + Data.Master.AIStyleFileNameList.GetFileName(builtinPlayerPreset.StyleId)
                                : "ai/" + Data.Master.AIStyleFileNameList.GetFileName(builtinPlayerPreset.StyleId);
                            string playerEmoteAIKey = settings.EnablePlayerAI
                                ? RegisterLocalEmoteCsvForLeader(
                                      settings.LocalPlayerEmoteCsvPath,
                                      playerLeaderVoiceId,
                                      playerLeader,
                                      "player") ??
                                  "ai/" + Data.Master.AIEmoteFileNameList.GetFileName(builtinPlayerPreset.EmoteId)
                                : "ai/" + Data.Master.AIEmoteFileNameList.GetFileName(builtinPlayerPreset.EmoteId);

                            dataMgr.RegisterAllAIData();
                            dataMgr.SetEnemyAIDeckFromCustomDeck(
                                classId,
                                deckCardIds,
                                -1,
                                settings.LogicLevel,
                                settings.MaxLife,
                                settings.AIPreset.StyleId,
                                settings.AIPreset.EmoteId,
                                true,
                                -1);
                            dataMgr.m_AIDataLibrary.SaveBattleSetUpInfo(
                                classId,
                                GetLogicLevel(settings.LogicLevel),
                                deckAIKey,
                                styleAIKey,
                                emoteAIKey,
                                true,
                                true,
                                -1,
                                null);
                            dataMgr.LoadEnemyClassData();
                            dataMgr.PracticeDifficultyDegreeId = practiceData?.DegreeId ?? 0;
                            dataMgr.SetSoroPlay3DFieldID(fieldId);
                            dataMgr.Practice3DfieldId = fieldId;
                            PracticeDualAI.Configure(
                                settings.EnablePlayerAI,
                                playerClassId,
                                GetLogicLevel(settings.PlayerLogicLevel >= 0
                                    ? settings.PlayerLogicLevel
                                    : settings.LogicLevel),
                                playerDeckAIKey,
                                playerStyleAIKey,
                                playerEmoteAIKey);
                            ActiveCustomPracticeSession = new CustomPracticeSession
                            {
                                DeckName = settings.Deck.GetDeckName(),
                                EnemyDeck = deckCardIds.ToList(),
                                PlayerDeck = playerDeckCardIds.ToList(),
                                EnemyClassId = classId,
                                EnemyCharaId = enemyLeader.chara_id,
                                Difficulty = -1,
                                LogicLevel = settings.LogicLevel,
                                MaxLife = settings.MaxLife,
                                StyleId = settings.AIPreset.StyleId,
                                EmoteId = settings.AIPreset.EmoteId,
                                UseInnerEmote = true,
                                EnemyAIId = -1,
                                DeckAIKey = deckAIKey,
                                StyleAIKey = styleAIKey,
                                EmoteAIKey = emoteAIKey,
                                DifficultyDegreeId = dataMgr.PracticeDifficultyDegreeId,
                                FieldId = fieldId,
                                LLMAIEnabled = settings.EnableLLMAI,
                                PlayerAIEnabled = settings.EnablePlayerAI,
                                PlayerAIUseLocalCsv = settings.PlayerAIUseLocalCsv ||
                                                       !string.IsNullOrEmpty(settings.LocalPlayerDeckCsvPath) ||
                                                       !string.IsNullOrEmpty(settings.LocalPlayerStyleCsvPath) ||
                                                       !string.IsNullOrEmpty(settings.LocalPlayerEmoteCsvPath),
                                PlayerClassId = playerClassId,
                                PlayerCharaId = settings.PlayerCharaId,
                                StoryFieldId = storyFieldId,
                                StoryBgmId = storyBgmId,
                                PlayerFirstTurn = settings.PlayerFirstTurn,
                                PlayerFirstTurnChoice = settings.PlayerFirstTurnChoice,
                                PlayerDeckAIKey = playerDeckAIKey,
                                PlayerStyleAIKey = playerStyleAIKey,
                                PlayerEmoteAIKey = playerEmoteAIKey,
                                PlayerDeckFormatId = settings.PlayerDeckFormatId
                            };
                            UIManager.GetInstance().closeInSceneCenterLoading(true, false);

                            Plugin.Logger.LogInfo(
                                $"[AIManager] 开始自定义练习：deck='{settings.Deck.GetDeckName()}', " +
                                $"class={classId}, leader={enemyLeader.chara_id}, skin={enemyLeader.skin_id}, " +
                                $"leaderVoiceId='{leaderVoiceId}', logic={settings.LogicLevel}, " +
                                $"maxLife={settings.MaxLife}, deckAI='{deckAIKey}', styleAI='{styleAIKey}', " +
                                $"emoteAI='{emoteAIKey}', llmAI={settings.EnableLLMAI}, playerAI={settings.EnablePlayerAI}, " +
                                $"playerCsvSource={(settings.PlayerAIUseLocalCsv ? "local" : "builtin")}, " +
                                $"playerDeckAI='{playerDeckAIKey}', playerStyleAI='{playerStyleAIKey}', " +
                                $"playerEmoteAI='{playerEmoteAIKey}', playerPresetClass={builtinPlayerPreset.ClassId}.");

                            PracticeStartTask practiceStartTask = new PracticeStartTask();
                            page.StartCoroutine(Toolbox.NetworkManager.Connect(
                                practiceStartTask,
                                delegate(NetworkTask.ResultCode ret)
                                {
                                    // 实证：进场景前最后一刻的实际值（主战者/场地/特殊设置是否还在）。
                                    Plugin.Logger.LogInfo(
                                        "[AIManager] 战前状态：" +
                                        $"playerChara={dataMgr.GetPlayerCharaId()}, enemyChara={dataMgr.GetEnemyCharaId()}, " +
                                        $"field={dataMgr.GetSoroPlay3DFieldID()}, " +
                                        $"bgm={(dataMgr.SpecialBattleSettingInfo != null ? "<setting-present>" : "<none>")}, " +
                                        $"playerEmotion='{dataMgr.GetPlayerEmotionId()}', enemyEmotion='{dataMgr.GetEnemyEmotionId()}'.");

                                    UIManager.ChangeViewSceneParam sceneParam = new UIManager.ChangeViewSceneParam
                                    {
                                        IsShow_CardIntroduction = true
                                    };
                                    UIManager.GetInstance().ChangeViewScene(
                                        UIManager.ViewScene.Battle,
                                        sceneParam,
                                        null);
                                },
                                null,
                                null,
                                true,
                                false,
                                true,
                                true));
                        }
                        catch (Exception exception)
                        {
                            UIManager.GetInstance().closeInSceneCenterLoading(true, false);
                            Plugin.Logger.LogError($"[AIManager] 准备自定义练习战斗失败。\n{exception}");
                            ShowMessage(CnTextOverrides.Ui("自定义练习", "自訂練習"), CnTextOverrides.Ui("准备对战失败，请查看 BepInEx 日志。", "準備對戰失敗，請查看 BepInEx 日誌。"));
                        }
                    });
            }
            catch (Exception exception)
            {
                UIManager.GetInstance().closeInSceneCenterLoading(true, false);
                Plugin.Logger.LogError($"[AIManager] 启动自定义练习战斗失败。\n{exception}");
                ShowMessage(CnTextOverrides.Ui("自定义练习", "自訂練習"), CnTextOverrides.Ui("启动对战失败，请查看 BepInEx 日志。", "啟動對戰失敗，請查看 BepInEx 日誌。"));
            }
        }

        internal static bool TryRestoreCustomPracticeForRetry(DataMgr dataMgr)
        {
            // Consumed here whatever happens, so a retry that turns out not to be a custom
            // practice cannot leave it set for the next one.
            bool keepPlayerChoice = RetryDeckChosenByPlayer;
            RetryDeckChosenByPlayer = false;

            CustomPracticeSession session = ActiveCustomPracticeSession;
            if (dataMgr == null || session == null ||
                dataMgr.m_BattleType != DataMgr.BattleType.Practice ||
                dataMgr.m_EnemyAIDeckId != int.MinValue)
            {
                return false;
            }

            try
            {
                // Rebuild the runtime library because battle teardown may have replaced
                // its buffered setup. The local CSV assets remain registered in Master.
                dataMgr.RegisterAllAIData();
                // The rematch dialog already applied the player's pick through
                // DeckListUtility.DataMgrSaveLastSelectDeckData, which sets both the deck and
                // the leader. Restoring the snapshot on top of it would put the first battle's
                // deck back and make the dialog look broken.
                if (!keepPlayerChoice)
                {
                    if (session.PlayerDeck != null && session.PlayerDeck.Count > 0)
                    {
                        dataMgr.SetCurrentDeckData(session.PlayerDeck.ToList());
                    }
                    if (session.PlayerCharaId > 0)
                    {
                        dataMgr.SetPlayerCharaId(session.PlayerCharaId);
                    }
                    else if (session.PlayerClassId >= 1 && session.PlayerClassId <= 8 &&
                             session.PlayerClassId != dataMgr.GetPlayerClassId())
                    {
                        dataMgr.SetPlayerCharaIdByClassId(session.PlayerClassId, true);
                    }
                }
                dataMgr.SetEnemyCharaId(session.EnemyCharaId);
                dataMgr.SetEnemyAIDeckFromCustomDeck(
                    session.EnemyClassId,
                    session.EnemyDeck.ToList(),
                    session.Difficulty,
                    session.LogicLevel,
                    session.MaxLife,
                    session.StyleId,
                    session.EmoteId,
                    session.UseInnerEmote,
                    session.EnemyAIId);
                dataMgr.m_AIDataLibrary.SaveBattleSetUpInfo(
                    session.EnemyClassId,
                    GetLogicLevel(session.LogicLevel),
                    session.DeckAIKey,
                    session.StyleAIKey,
                    session.EmoteAIKey,
                    true,
                    session.UseInnerEmote,
                    session.EnemyAIId,
                    null);
                dataMgr.PracticeDifficultyDegreeId = session.DifficultyDegreeId;
                dataMgr.SetSoroPlay3DFieldID(session.FieldId);
                dataMgr.Practice3DfieldId = session.FieldId;
                dataMgr.LoadEnemyClassData();
                PracticeDualAI.Configure(
                    session.PlayerAIEnabled,
                    session.PlayerClassId,
                    GetLogicLevel(session.LogicLevel),
                    session.PlayerDeckAIKey,
                    session.PlayerStyleAIKey,
                    session.PlayerEmoteAIKey);

                return true;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogError(
                    $"[AIManager] 为重试恢复自定义练习失败。\n{exception}");
                return false;
            }
        }

        private static PracticeData GetPracticeData(int classId)
        {
            List<PracticeData> practiceData = Data.PracticeDataMgr.GetClassDataList(classId);
            return practiceData?.FirstOrDefault(data => !data.IsMaintenance)
                   ?? practiceData?.FirstOrDefault();
        }

        private static PracticeAISettingData GetPracticeAIPreset(int classId, int difficulty)
        {
            List<PracticeAISettingData> settings = Data.Master.PracticeAISettingList?
                .GetSettingDataTable()?
                .Where(setting => setting.ClassId == classId)
                .OrderBy(setting => Math.Abs(setting.Difficulty - difficulty))
                .ThenBy(setting => setting.Difficulty)
                .ToList();
            return settings?.FirstOrDefault();
        }

        private static AI_LOGIC_LV GetLogicLevel(int logicLevel)
        {
            return logicLevel == 0
                ? AI_LOGIC_LV.WEAK
                : logicLevel == 1
                    ? AI_LOGIC_LV.MIDDLE
                    : AI_LOGIC_LV.STRONG;
        }

        internal static string RegisterLocalDeckCsv(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string key = GetLocalAIKey("deck", path);
            var data = new AICardDataAssetSet();
            data.ConvertCsvTextToAsset(ReadCsv(path));
            Data.Master.AIDeckDic ??= new Dictionary<string, AICardDataAssetSet>();
            Data.Master.AIDeckDic[key] = data;
            return key;
        }

        internal static string RegisterLocalStyleCsv(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string key = GetLocalAIKey("style", path);
            List<AIPolicyDataAsset> data = ReadCsv(path)
                .Select(columns => new AIPolicyDataAsset(columns))
                .ToList();
            Data.Master.AIStyleDic ??= new Dictionary<string, List<AIPolicyDataAsset>>();
            Data.Master.AIStyleDic[key] = data;
            return key;
        }

        internal static string RegisterLocalEmoteCsv(string path, string leaderVoiceId, ClassCharacterMasterData leader)
        {
            return RegisterLocalEmoteCsvForLeader(path, leaderVoiceId, leader, null);
        }

        internal static string RegisterLocalEmoteCsvForLeader(
            string path,
            string leaderVoiceId,
            ClassCharacterMasterData leader,
            string variant)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string key = GetLocalAIKey("emote", path) +
                         (string.IsNullOrEmpty(variant) ? string.Empty : "/" + variant);
            string fileName = Path.GetFileName(path);
            List<string[]> csv = ReadCsv(path);
            ApplyLeaderVoiceId(csv, leaderVoiceId, fileName);
            ApplyOriginalEmoteData(csv, leader, fileName);
            List<AIEmoteDataAsset> data = csv
                .Select(columns => new AIEmoteDataAsset(columns))
                .ToList();
            Data.Master.AIEmoteDic ??= new Dictionary<string, List<AIEmoteDataAsset>>();
            Data.Master.AIEmoteDic[key] = data;
            return key;
        }

        internal static string RegisterLocalEmoteCsv(string path)
        {
            return RegisterLocalEmoteCsv(path, null, null);
        }

        /// <summary>
        /// Replaces {AUTO} in the FaceID, MotionID and TextID columns with the values the
        /// original data pairs with the VoiceID of that row, so an emote CSV only has to
        /// carry a Category and a VoiceID.
        /// </summary>
        private static void ApplyOriginalEmoteData(List<string[]> csv, ClassCharacterMasterData leader, string fileName)
        {
            bool hasPlaceholder = csv.Any(columns => columns.Any(cell =>
                !string.IsNullOrEmpty(cell) && OriginalEmoteDataPlaceholder.IsMatch(cell)));
            if (!hasPlaceholder)
            {
                return;
            }

            OriginalEmoteIndex index = BuildOriginalEmoteIndex(leader);
            int exactRows = 0;
            int approximateRows = 0;
            var unresolvedVoiceIds = new List<string>();

            foreach (string[] columns in csv)
            {
                if (!columns.Any(cell => !string.IsNullOrEmpty(cell) && OriginalEmoteDataPlaceholder.IsMatch(cell)))
                {
                    continue;
                }

                string voiceId = columns.Length > EmoteCsvVoiceIdColumn ? columns[EmoteCsvVoiceIdColumn] : null;
                OriginalEmoteData original = null;
                if (!string.IsNullOrEmpty(voiceId))
                {
                    if (index.ByVoiceId.TryGetValue(voiceId, out original))
                    {
                        exactRows++;
                    }
                    else if (TryGetVoiceIdSuffix(voiceId, out string suffix) &&
                             index.BySuffix.TryGetValue(suffix, out original))
                    {
                        approximateRows++;
                    }
                }

                if (original == null)
                {
                    unresolvedVoiceIds.Add(string.IsNullOrEmpty(voiceId) ? "(empty)" : voiceId);
                }

                FillPlaceholder(columns, EmoteCsvFaceIdColumn,
                    original == null ? DefaultFaceId : original.FaceId.ToString());
                FillPlaceholder(columns, EmoteCsvMotionIdColumn,
                    original == null ? DefaultMotionId : original.MotionId.ToString());
                FillPlaceholder(columns, EmoteCsvTextIdColumn, ResolveEmoteText(original, voiceId));
            }


            if (unresolvedVoiceIds.Count > 0)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 表情 CSV '{fileName}'：{unresolvedVoiceIds.Count} 行使用的语音 ID " +
                    $"在原版数据里没有描述，已回退到表情 {DefaultFaceId} / " +
                    $"动作 {DefaultMotionId}：" +
                    string.Join(", ", unresolvedVoiceIds.Distinct().Take(10).ToArray()) + "。");
            }
        }

        /// <summary>
        /// Returns the emote text of a voice line. The emote master text is loaded for every
        /// character, so it resolves even for leaders whose AI emote set is not part of this
        /// battle.
        /// </summary>
        private static string ResolveEmoteText(OriginalEmoteData original, string voiceId)
        {
            if (original != null && !string.IsNullOrEmpty(original.Text))
            {
                return original.Text;
            }

            if (string.IsNullOrEmpty(voiceId))
            {
                return string.Empty;
            }

            string textId = AIEmoteTextIdPrefix + voiceId;
            string text = Data.Master.GetEmoteWordText(textId);

            // The master returns the key itself when it holds no entry for it.
            return string.IsNullOrEmpty(text) || text == textId ? string.Empty : text;
        }

        private static bool TryGetVoiceIdSuffix(string voiceId, out string suffix)
        {
            int separatorIndex = voiceId == null ? -1 : voiceId.IndexOf('_');
            suffix = separatorIndex > 0 ? voiceId.Substring(separatorIndex + 1) : null;
            return !string.IsNullOrEmpty(suffix);
        }

        private static void FillPlaceholder(string[] columns, int columnIndex, string value)
        {
            if (columnIndex < columns.Length &&
                !string.IsNullOrEmpty(columns[columnIndex]) &&
                OriginalEmoteDataPlaceholder.IsMatch(columns[columnIndex]))
            {
                columns[columnIndex] = value;
            }
        }

        /// <summary>
        /// Indexes every voice ID the game currently knows about by the FaceID, MotionID and
        /// text the original data pairs with it.
        /// </summary>
        private static OriginalEmoteIndex BuildOriginalEmoteIndex(ClassCharacterMasterData leader)
        {
            var index = new OriginalEmoteIndex
            {
                ByVoiceId = new Dictionary<string, OriginalEmoteData>(StringComparer.OrdinalIgnoreCase),
                BySuffix = new Dictionary<string, OriginalEmoteData>(StringComparer.OrdinalIgnoreCase)
            };

            // The original AI emote sets loaded so far. These hold the AI-only voice lines,
            // for example 02001_000_101. Emote sets that a previous battle registered from a
            // local CSV are skipped: they are already resolved output, not original data.
            Dictionary<string, List<AIEmoteDataAsset>> aiEmoteDic = Data.Master.AIEmoteDic;
            if (aiEmoteDic != null)
            {
                foreach (KeyValuePair<string, List<AIEmoteDataAsset>> entry in aiEmoteDic)
                {
                    if (entry.Key != null && entry.Key.StartsWith(LocalAIKeyPrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    List<AIEmoteDataAsset> emoteSet = entry.Value;
                    foreach (AIEmoteDataAsset asset in emoteSet ?? Enumerable.Empty<AIEmoteDataAsset>())
                    {
                        if (asset == null || string.IsNullOrEmpty(asset.VoiceID))
                        {
                            continue;
                        }

                        var original = new OriginalEmoteData
                        {
                            FaceId = asset.FaceID,
                            MotionId = asset.MotionID,
                            Text = asset.TextID
                        };
                        index.ByVoiceId[asset.VoiceID] = original;

                        // Only the face and motion carry over to another leader; the text of
                        // this row belongs to whoever speaks the line.
                        if (TryGetVoiceIdSuffix(asset.VoiceID, out string suffix) &&
                            !index.BySuffix.ContainsKey(suffix))
                        {
                            index.BySuffix[suffix] = new OriginalEmoteData
                            {
                                FaceId = asset.FaceID,
                                MotionId = asset.MotionID,
                                Text = null
                            };
                        }
                    }
                }
            }

            // The leader's own emote master wins: it describes the greeting, evolution and
            // idle lines, and it is the only source for skins that have no AI voice lines.
            AddLeaderEmoteMasterToIndex(index.ByVoiceId, leader);
            return index;
        }

        private static void AddLeaderEmoteMasterToIndex(
            Dictionary<string, OriginalEmoteData> index,
            ClassCharacterMasterData leader)
        {
            if (leader == null)
            {
                return;
            }

            try
            {
                Dictionary<string, Dictionary<ClassCharaPrm.EmotionType, Wizard.Emotion>> emoteMaster =
                    Data.Master._emotionDic;
                if (emoteMaster == null ||
                    !emoteMaster.TryGetValue(leader.skin_id.ToString(), out Dictionary<ClassCharaPrm.EmotionType, Wizard.Emotion> emotions) ||
                    emotions == null)
                {
                    return;
                }

                foreach (Wizard.Emotion emotion in emotions.Values)
                {
                    string voiceId = emotion?.GetVoiceId();
                    if (string.IsNullOrEmpty(voiceId))
                    {
                        continue;
                    }

                    index[voiceId] = new OriginalEmoteData
                    {
                        FaceId = (int)emotion.face_id,
                        MotionId = (int)emotion.motion_id,
                        Text = emotion.GetText()
                    };
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 为领袖 {leader.chara_id} 建立表情表索引失败 " +
                    $"（皮肤 {leader.skin_id}）：{exception.Message}");
            }
        }

        /// <summary>
        /// Replaces the leader voice ID placeholder in an emote CSV with the voice ID prefix of
        /// the leader chosen for the AI, so a single CSV can be reused for every leader.
        /// </summary>
        private static void ApplyLeaderVoiceId(List<string[]> csv, string leaderVoiceId, string fileName)
        {
            int replacedCells = 0;
            bool hasVoiceId = !string.IsNullOrEmpty(leaderVoiceId);

            foreach (string[] columns in csv)
            {
                for (int i = 0; i < columns.Length; i++)
                {
                    string cell = columns[i];
                    if (string.IsNullOrEmpty(cell) || !LeaderVoiceIdPlaceholder.IsMatch(cell))
                    {
                        continue;
                    }

                    // Without a voice ID the placeholder would become a broken cue name, so
                    // blank the cell instead: the emote then plays silently.
                    columns[i] = hasVoiceId
                        ? LeaderVoiceIdPlaceholder.Replace(cell, leaderVoiceId)
                        : string.Empty;
                    replacedCells++;
                }
            }

            if (replacedCells == 0)
            {
                return;
            }

            if (hasVoiceId)
            {
            }
            else
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 表情 CSV '{fileName}'：领袖语音 ID 未知；" +
                    $"已清空 {replacedCells} 个占位单元格，让表情无语音播放。");
            }
        }

        /// <summary>
        /// Returns the part of the leader skin's voice IDs before the first underscore, for
        /// example "1602" for the voice IDs "1602_000_001" and "1602_000_023". Most skins use
        /// their own skin ID; the eight starting leaders use a separate code such as "02001".
        /// </summary>
        internal static string ResolveLeaderVoiceId(ClassCharacterMasterData leader)
        {
            if (leader == null)
            {
                return null;
            }

            string skinId = leader.skin_id.ToString();

            try
            {
                string voiceId = GetVoiceIdFromEmoteMaster(skinId);
                if (!string.IsNullOrEmpty(voiceId))
                {
                    return voiceId;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法从表情表读取领袖皮肤 {skinId} 的语音 ID：" +
                    $"{exception.Message}");
            }

            // Every other skin names its voice lines after its own skin ID, so that is the only
            // safe guess. Deriving one from the class would play a different leader's voice.
            Plugin.Logger.LogWarning(
                $"[AIManager] 表情表里没有领袖皮肤 {skinId} 的语音 ID；" +
                $"直接使用皮肤 ID。");
            return skinId;
        }

        private static string GetVoiceIdFromEmoteMaster(string skinId)
        {
            Dictionary<string, Dictionary<ClassCharaPrm.EmotionType, Wizard.Emotion>> emoteMaster =
                Data.Master._emotionDic;
            if (emoteMaster == null ||
                !emoteMaster.TryGetValue(skinId, out Dictionary<ClassCharaPrm.EmotionType, Wizard.Emotion> emotions) ||
                emotions == null)
            {
                return null;
            }

            IEnumerable<Wizard.Emotion> orderedEmotions = PreferredVoiceIdEmotions
                .Where(emotionType => emotions.ContainsKey(emotionType))
                .Select(emotionType => emotions[emotionType])
                .Concat(emotions.OrderBy(entry => (int)entry.Key).Select(entry => entry.Value));

            foreach (Wizard.Emotion emotion in orderedEmotions)
            {
                if (TryGetVoiceIdPrefix(emotion?.GetVoiceId(), out string prefix))
                {
                    return prefix;
                }
            }

            return null;
        }

        /// <summary>
        /// Splits off the leading number of a voice ID. Entries such as "char_select_1602" are
        /// rejected because their first segment is not the voice ID prefix.
        /// </summary>
        private static bool TryGetVoiceIdPrefix(string voiceId, out string prefix)
        {
            prefix = null;
            int separatorIndex = voiceId == null ? -1 : voiceId.IndexOf('_');
            if (separatorIndex <= 0)
            {
                return false;
            }

            string candidate = voiceId.Substring(0, separatorIndex);
            if (!candidate.All(char.IsDigit))
            {
                return false;
            }

            prefix = candidate;
            return true;
        }

        private static List<string[]> ReadCsv(string path)
        {
            List<string[]> csv = Utility.ConvertCSV_Array(File.ReadAllText(path), true);
            if (csv == null || csv.Count == 0)
            {
                throw new InvalidDataException($"AI CSV is empty: {path}");
            }

            return csv;
        }

        private static string GetLocalAIKey(string type, string path)
        {
            return $"{LocalAIKeyPrefix}{type}/{Path.GetFileNameWithoutExtension(path)}";
        }

        private static void ShowMessage(string title, string message)
        {
            DialogBase dialog = UIManager.GetInstance().CreateDialogClose(false, false);
            dialog.SetSize(DialogBase.Size.M);
            dialog.SetTitleLabel(title);
            dialog.SetButtonLayout(DialogBase.ButtonLayout.OkBtn);
            dialog.SetText(message, true);
        }

        [HarmonyPatch(typeof(Master), nameof(Master.StartLoadAIIndividualData))]
        [HarmonyPostfix]
        public static void Master_StartLoadAIIndividualData_Postfix(Master __instance)
        {
            // These files are diagnostic/reference data for the local Practice AI editor.
            // Do not overwrite them on every master reload: users may edit or annotate the
            // exported JSON, and Master.StartLoadAIIndividualData can run more than once.
            ExportPracticeAIJsonIfMissing("ai_basic.json", __instance.AIBasicDataList);
            ExportPracticeAIJsonIfMissing("ai_common.json", __instance.AICommonDataList);
            ExportPracticeAIJsonIfMissing("ai_ally_common.json", __instance.AIAllyCommonDataList);
            ExportPracticeAIJsonIfMissing("ai_deck.json", __instance.AIDeckDic);
            ExportPracticeAIJsonIfMissing("ai_emote.json", __instance.AIEmoteDic);
            ExportPracticeAIJsonIfMissing("ai_style.json", __instance.AIStyleDic);
        }

        private static void ExportPracticeAIJsonIfMissing(string fileName, object value)
        {
            try
            {
                string path = Path.Combine(PathHelper.AIDataPath, fileName);
                if (File.Exists(path))
                {
                    return;
                }

                File.WriteAllText(path, JsonConvert.SerializeObject(value));
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 导出练习 AI 参考 '{fileName}' 失败：{exception.Message}");
            }
        }

        // ---------------------------------------------------------------- 剧情战斗还原
        //
        // 剧情对战 = 专有主战者 + 专有场地 + 专有 BGM + 剧情 AI 逻辑。数据链：
        //   剧情 AI id --CreateOriginalStoryAiId 反查--> (section, class, chapter)
        //            --CreateStoryId 公式--> storyId --> StorySpecialBattles/{storyId}.json
        // （424 个人工校对过的章节参数：敌我主战者、battle3dfield_id、bgm_id、表情变体。）
        // json 缺失的章节（如后日谈）保持练习场默认。

        private static readonly Dictionary<int, int> StoryIdByAiId = new Dictionary<int, int>();

        /// <summary>剧情 AI id → 章节 storyId（0 = 反查不到）。</summary>
        private static int TryGetStoryIdForAiId(int enemyAiId)
        {
            if (enemyAiId <= 0)
            {
                return 0;
            }

            if (StoryIdByAiId.Count == 0)
            {
                for (int sectionId = 1; sectionId <= 30; sectionId++)
                {
                    for (int classId = 1; classId <= 8; classId++)
                    {
                        for (int chapterRow = 1; chapterRow <= 60; chapterRow++)
                        {
                            int aiId = StoryOfflineData.CreateOriginalStoryAiId(sectionId, classId, chapterRow);
                            if (aiId > 0 && !StoryIdByAiId.ContainsKey(aiId))
                            {
                                StoryIdByAiId[aiId] =
                                    sectionId * 100000 + classId * 10000 + chapterRow * 100;
                            }
                        }
                    }
                }
            }

            return StoryIdByAiId.TryGetValue(enemyAiId, out int storyId) ? storyId : 0;
        }

        /// <summary>读章节参数 override（StorySpecialBattles/{storyId}.json，结构 {"_chapter": {...}}）。</summary>
        private static JObject TryReadStoryChapterOverride(int enemyAiId)
        {
            JObject root = TryReadStoryOverrideRoot(enemyAiId);
            return root?["_chapter"] as JObject ?? root;
        }

        /// <summary>
        /// 读该章的官方 special_battle_setting 正文（同一文件去掉 _chapter 的部分——
        /// 双方附加技能 / 起始PP / 起始生命 / 先攻；服务端策划数据，资源包里没有，需本地补）。
        /// </summary>
        private static JObject TryReadStoryBattleSettingBody(int enemyAiId)
        {
            JObject root = TryReadStoryOverrideRoot(enemyAiId);
            if (root == null)
            {
                return null;
            }

            JObject body = new JObject();
            foreach (KeyValuePair<string, JToken> property in root)
            {
                if (property.Key != "_chapter")
                {
                    body[property.Key] = property.Value;
                }
            }

            return body.Count > 0 ? body : null;
        }

        private static JObject TryReadStoryOverrideRoot(int enemyAiId)
        {
            try
            {
                int storyId = TryGetStoryIdForAiId(enemyAiId);
                if (storyId <= 0)
                {
                    return null;
                }

                string path = Path.Combine(
                    PathHelper.StorySpecialBattlesPath,
                    storyId.ToString(CultureInfo.InvariantCulture) + ".json");
                if (!File.Exists(path))
                {
                    return null;
                }

                return JObject.Parse(File.ReadAllText(path));
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法读取 AI {enemyAiId} 的剧情章节覆盖：{exception.Message}");
                return null;
            }
        }

        private static int TryReadInt(JObject json, string key)
        {
            return json != null && json.TryGetValue(key, out JToken token) && token.Type == JTokenType.Integer
                ? token.Value<int>()
                : 0;
        }

        private static string TryReadString(JObject json, string key)
        {
            return json != null && json.TryGetValue(key, out JToken token)
                ? token.ToString()
                : null;
        }

        /// <summary>
        /// 练习战斗的场地选择：原版 Practice 分支无视 SetSoroPlay3DFieldID 的值（只当开关、
        /// 然后随机场景），剧情战斗还原时这里直接返回那一场的 battle3dfield_id。
        /// </summary>
        [HarmonyPatch(typeof(BattleManagerBase), "CreateBackgroundId")]
        [HarmonyPrefix]
        public static bool BattleManagerBase_CreateBackgroundId_Prefix(ref int __result)
        {
            CustomPracticeSession session = ActiveCustomPracticeSession;
            if (session != null && session.StoryFieldId > 0)
            {
                __result = session.StoryFieldId;
                return false;
            }

            return true;
        }

        /// <summary>
        /// 练习战斗的 BGM：原版只有 Story/Quest 战斗类型会读 SetStoryBgmID，剧情战斗还原时
        /// 这里直接返回那一场的 bgm_id。
        /// </summary>
        [HarmonyPatch(typeof(BattleManagerBase), "CreateBgmId")]
        [HarmonyPrefix]
        public static bool BattleManagerBase_CreateBgmId_Prefix(ref string __result)
        {
            CustomPracticeSession session = ActiveCustomPracticeSession;
            if (session != null && !string.IsNullOrEmpty(session.StoryBgmId))
            {
                __result = session.StoryBgmId;
                return false;
            }

            return true;
        }

        /// <summary>
        /// 练习战斗的双方 buff：原版 <see cref="SingleBattleMgr.SetupBattlePlayersEvent"/> 里的
        /// 特殊战斗分支按 m_BattleType 分发，只认 BossRush/Story/Quest —— Practice 直接跳过。
        /// 这里在事件装配完成后补上与「剧情特殊战斗」完全相同的逻辑（附加技能 / 起始PP / 先攻）。
        /// </summary>
        [HarmonyPatch(typeof(SingleBattleMgr), "SetupBattlePlayersEvent")]
        [HarmonyPostfix]
        public static void SingleBattleMgr_SetupBattlePlayersEvent_Postfix(SingleBattleMgr __instance)
        {
            CustomPracticeSession session = ActiveCustomPracticeSession;
            DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
            DataMgr.SpecialBattleSetting setting = dataMgr != null ? dataMgr.SpecialBattleSettingInfo : null;
            if (session == null || dataMgr.m_BattleType != DataMgr.BattleType.Practice)
            {
                return;
            }

            // 自定义对手的先攻选择：无剧情特殊设置时单独应用（有剧情设置时以其自带先攻为准）。
            if (setting == null)
            {
                // ★「随机」档在**每一局开局**重掷。
                //
                // 原来这一步只在玩家按「开始对战」时掷一次（CustomPracticeSetupWindow），结果被原样
                // 存进会话快照；「再次挑战」走 TryRestoreCustomPracticeForRetry 复用同一份快照，
                // 于是第二局起就一直是第一局掷出来的那个先后攻（日志实证：两局都是
                // `[AIManager] 练习先攻覆盖：对方先攻。`）。
                // 这里按档位重掷：每开一局都是新的硬币。
                if (session.PlayerFirstTurnChoice == 1)
                {
                    session.PlayerFirstTurn = UnityEngine.Random.value < 0.5f;
                }

                if (session.PlayerFirstTurn.HasValue)
                {
                    HarmonyLib.AccessTools.Field(typeof(SingleBattleMgr), "_isPlayerFirstTurn")
                        ?.SetValue(__instance, session.PlayerFirstTurn);
                }

                return;
            }

            try
            {
                HarmonyLib.AccessTools.Field(typeof(SingleBattleMgr), "_isPlayerFirstTurn")
                    ?.SetValue(__instance, setting.IsPlayerFirstTurn);
                HarmonyLib.AccessTools.Method(typeof(SingleBattleMgr), "SetUpAttachSkill")
                    ?.Invoke(__instance, new object[]
                    {
                        setting.PlayerAttachSkills ?? Array.Empty<string>(),
                        setting.EnemyAttachSkills ?? Array.Empty<string>()
                    });

                if (__instance.BattlePlayer != null)
                {
                    __instance.BattlePlayer.PpTotal = setting.PlayerStartPp;
                    HarmonyLib.AccessTools.Method(__instance.BattlePlayer.GetType(), "SetPpTotal")
                        ?.Invoke(__instance.BattlePlayer, new object[] { setting.PlayerStartPp, true, null });
                }

                if (__instance.BattleEnemy != null)
                {
                    __instance.BattleEnemy.PpTotal = setting.EnemyStartPp;
                    HarmonyLib.AccessTools.Method(__instance.BattleEnemy.GetType(), "SetPpTotal")
                        ?.Invoke(__instance.BattleEnemy, new object[] { setting.EnemyStartPp, true, null });
                }

            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法应用剧情特殊战斗增益：{exception.Message}");
            }
        }

    }
}
