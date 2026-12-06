using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cute;
using Shadowbus.LLMAI;
using UnityEngine;
using Wizard;
using Wizard.Dialog.Setting;

namespace Shadowbus
{
    internal sealed class CustomPracticeSetupWindow : MonoBehaviour
    {
        private const int LeadersPerPage = 10;
        private const float ColumnScale = 0.78f;

        private sealed class AIPresetChoice
        {
            public PracticeAISettingData Setting;
            public string Label;
        }

        private sealed class CsvChoice
        {
            public string Label;
            public string Path;
        }

        /// <summary>
        /// 一条官方剧情敌方 AI：master 的 story_ai_setting 一行，加上从资源目录导出的
        /// 那三份 CSV 的本地路径（找不到就走 master 里的 AI 资源）。
        /// Setting 为 null 的那条是固定的「无」，用来取消剧情 AI 模式。
        /// </summary>
        private sealed class StoryAiChoice
        {
            public StoryAISettingData Setting;
            public string DeckName;
            public string DeckCsvPath;
            public string StyleCsvPath;
            public string EmoteCsvPath;
            /// <summary>敌方主战者。从表情表的 voice_id 前缀推出来（500211_003_100 -> 500211）。</summary>
            public int EnemyCharaId;
            /// <summary>敌方职业 = 敌方主战者的职业，必须与主战者一致，否则会构筑出空卡组。</summary>
            public int EnemyClassId;
            /// <summary>官方卡组展开后的卡表（40 张），用来真正接管敌方卡组。</summary>
            public List<int> DeckCardIds;

            public string Label => Setting == null
                ? CnTextOverrides.Ui("无（自定义对方AI数据）", "無（自訂對方AI數據）")
                : BuildStoryAiLabel(this);
        }

        private DialogBase _dialog;
        private ClassSelectionPage _page;
        private List<AIManager.CustomPracticeDeckChoice> _decks;
        private List<AIManager.CustomPracticeDeckChoice> _playerDecks;
        private int _deckIndex;
        private int _playerDeckIndex;
        private int _classId;
        private int _playerClassId;
        private List<ClassCharacterMasterData> _leaders;
        private int _leaderIndex;
        private int _leaderPageIndex;
        private List<AIPresetChoice> _presets;
        private int _presetIndex;
        private List<CsvChoice> _deckCsvChoices;
        private List<CsvChoice> _styleCsvChoices;
        private List<CsvChoice> _emoteCsvChoices;
        private int _deckCsvIndex;
        private int _styleCsvIndex;
        private int _emoteCsvIndex;
        private int _logicLevel;
        private int _maxLife;
        private bool _enableLLMAI;
        /// <summary>「斗蛐蛐」模式：我方也交给 AI 打（AI 对 AI）。</summary>
        private bool _dualAi;
        /// <summary>自定义对手页的先攻选择：0=我方，1=随机（每局开局重掷），2=对方。
        /// **静态**：设置窗每次都是新组件（其余设置都回默认），但先攻是玩家的偏好——重进时若被
        /// 重置回「我方」，玩家会以为"随机又失效了"，所以这一项跨窗口记住。
        /// **默认 1（随机）**：与「AI斗蛐蛐」页对齐（用户 2026-10-16 要求两页默认都改成随机）。</summary>
        private static int _firstChoice = 1;

        /// <summary>「AI斗蛐蛐」的先攻档位（0=我方 1=随机 2=对方）。两页共用一个值，且与上面一样跨窗口记住。
        /// 默认 1（随机）＝保持原行为：斗蛐蛐以前不设这一项，先后攻由引擎每局随机决定。</summary>
        private static int _dualFirstChoice = 1;
        private UIButton _playerFirstButton;
        private UIButton _randomFirstButton;
        private UIButton _enemyFirstButton;
        /// <summary>「谁是先攻？」那一行的标签，剧情 AI 接管时与三个按钮一起压暗。</summary>
        private UILabel _firstTurnLabel;
        private bool _isStarting;
        private bool _updatingLifeSlider;
        private bool _isDestroyed;
        private int _leaderBuildVersion;

        // Initialize 会先跑 SelectDeck/SelectPlayerDeck 再跑 BuildNativeUi，所以在那之前
        // 任何刷新 UI 的调用都必须是无副作用的。踩过一次坑：早期版本在这里抛 NRE，
        // 整个对话框构建失败、按钮点了没反应。
        private bool _uiReady;

        // 「剧情 AI」：直接用官方那一套剧情敌方 AI（Resources/story_ai 里导出的 CSV）。
        // 与自定义 AI（卡组 / 原作预设 / 三份 CSV）以及 AI 逻辑互斥：选了剧情 AI，
        // 那两组都变暗；列表第一项是固定的「无」，选它就能取消。
        private List<StoryAiChoice> _storyAiChoices;
        private int _storyAiIndex;

        private GameObject _contentRoot;

        // 控件创建时的挂载点：自定义对手（原版单页）路径恒为 _contentRoot；
        // 「AI斗蛐蛐」两页路径指向当前正在构建的那一页 PageRoot。
        private GameObject _uiParent;

        private GameObject _leaderStripRoot;
        private UILabel _leaderNameLabel;
        private UILabel _validationLabel;
        private UILabel _leaderPageLabel;
        private ItemSlider _lifeSlider;
        private UIButton _leaderPreviousButton;
        private UIButton _leaderNextButton;
        private UIButton _deckButton;
        private UIButton _playerDeckButton;
        private UIButton _presetButton;
        private UIButton _deckCsvButton;
        private UIButton _styleCsvButton;
        private UIButton _emoteCsvButton;
        private UIButton _llmAIButton;
        private UIButton _storyAiButton;
        private readonly List<UIButton> _classButtons = new List<UIButton>();
        private readonly List<UIButton> _logicButtons = new List<UIButton>();
        private readonly List<SelectRandomSkinButton> _leaderButtons = new List<SelectRandomSkinButton>();
        private List<string> _loadedLeaderPaths = new List<string>();
        private SettingBase _settingTemplate;
        private SelectRandomSkinDialog _skinDialogTemplate;

        // ================= 「AI斗蛐蛐」（dualAi = true）专用 =================
        // 两页完全同构：第 1 页配我方 AI、第 2 页配对方 AI，除「我方/对方」措辞外一字不差。
        // 全部字段/方法都带 Dual 前缀或收进 AiSideState，与上面的自定义对手（原版单页）互不干扰。

        /// <summary>一侧（我方 / 对方）的全部配置数据与控件引用。</summary>
        private sealed class AiSideState
        {
            public string SideName;            // 「我方」「对方」（对话框标题用）

            // ---- 数据 ----
            public List<AIManager.CustomPracticeDeckChoice> Decks = new List<AIManager.CustomPracticeDeckChoice>();
            public int DeckIndex;
            public int ClassId = 1;
            public List<ClassCharacterMasterData> Leaders = new List<ClassCharacterMasterData>();
            public int LeaderIndex;
            public int LeaderPageIndex;
            public int LeaderBuildVersion;
            public List<string> LoadedLeaderPaths = new List<string>();
            public List<AIPresetChoice> Presets = new List<AIPresetChoice>();
            public int PresetIndex;
            /// <summary>剧情 AI 选择；0 = 固定的「无」。<see cref="CustomPracticeSetupWindow._storyAiChoices"/> 与另一侧共享。</summary>
            public int StoryAiIndex;
            public int LogicLevel = 2;
            public int DeckCsvIndex;
            public int StyleCsvIndex;
            public int EmoteCsvIndex;

            // ---- 控件 ----
            // 本页全部控件（直接挂在 _contentRoot 下，与原版自定义对手页同款渲染条件）；
            // 切页 = 遍历两个清单逐个 SetActive。不用中间容器节点：
            // 控件隔一层 new GameObject 时 NGUI 的渲染/文字会出问题（实测文字不显示、部分控件不渲染）。
            public readonly List<GameObject> PageWidgets = new List<GameObject>();
            public GameObject LeaderStripRoot;
            public UILabel LeaderNameLabel;
            public UILabel LeaderPageLabel;
            public ItemSlider LifeSlider;
            public bool UpdatingLifeSlider;
            public UIButton DeckButton;
            public UIButton PresetButton;
            public UIButton StoryAiButton;
            public UIButton DeckCsvButton;
            public UIButton StyleCsvButton;
            public UIButton EmoteCsvButton;
            public UIButton LlmButton;
            public UIButton LeaderPreviousButton;
            public UIButton LeaderNextButton;
            /// <summary>「谁是先攻」三个按钮（我方 / 随机 / 对方）。两页各一份，共用 <see cref="CustomPracticeSetupWindow._dualFirstChoice"/>。</summary>
            public UIButton[] FirstButtons;
            /// <summary>「谁是先攻？」那一行的标签，剧情 AI 接管时与三个按钮一起压暗。</summary>
            public UILabel FirstLabel;
            public readonly List<UIButton> ClassButtons = new List<UIButton>();
            public readonly List<UIButton> LogicButtons = new List<UIButton>();
            public readonly List<SelectRandomSkinButton> LeaderButtons = new List<SelectRandomSkinButton>();
        }

        private readonly AiSideState _playerSide = new AiSideState();
        private readonly AiSideState _enemySide = new AiSideState();
        private AiSideState _activeSide;

        // 翻页按钮：两个固定文字的按钮叠在同一位置、互斥显隐（「对方 AI」= 切过去，反之亦然）。
        // 不用动态改文字的方案：实测 ItemButton.SetValue 翻页后会把文字弄丢。
        private UIButton _showEnemyPageButton;
        private UIButton _showPlayerButton;
        // ================= 「AI斗蛐蛐」专用区结束 =================

        public void Initialize(
            DialogBase dialog,
            ClassSelectionPage page,
            List<AIManager.CustomPracticeDeckChoice> decks,
            bool dualAi = false)
        {
            _dialog = dialog;
            _page = page;
            _decks = decks;
            _dualAi = dualAi;
            // 我方卡组选项 = 玩家自己的无限制卡组（练习模式被跳过的那个选卡组界面的清单），
            // 不再复用 AI 卡组清单，也不放「当前玩家卡组」合成项（用户 2026-10-03）。
            _playerDecks = AIManager.GetUnlimitedDeckChoicesWithoutOriginal();
            _logicLevel = 2;
            _maxLife = 20;
            _enableLLMAI = LLMAITurnController.DefaultEnabled;

            try
            {
                if (_dualAi)
                {
                    // 「AI斗蛐蛐」：两页同构（我方 / 对方）。自定义对手（dualAi=false）走下面的原版单页。
                    RefreshCsvChoices();
                    // 两侧的卡组清单统一用 _decks——它本身就是「玩家无限卡组（排前）+ AI 卡组」
                    // （AIManager 预热缓存），不要把 _playerDecks 再拼一遍（会重复一份玩家卡组，
                    // 用户 2026-10-04 实测「两页都是玩家卡组」）。
                    BuildDualAiSideData(_playerSide, _decks);
                    BuildDualAiSideData(_enemySide, _decks);
                    BuildDualAiUi();
                    RefreshDualAllControls();
                    return;
                }

                RefreshCsvChoices();
                SelectDeck(0, false);
                SelectPlayerDeck(0, false);
                BuildNativeUi();
                RefreshAllControls();
                BeginRebuildLeaderButtons();
            }
            catch
            {
                _dialog.CloseSoon();
                throw;
            }
        }

        private static string ResolvePlayerDeckFormatId(
            AIManager.CustomPracticeDeckChoice choice)
        {
            DeckData deck = choice?.Deck;
            if (deck == null)
            {
                return null;
            }
            return CustomDeckStore.GetDeckFormatId(deck.GetDeckID());
        }

        private void BuildNativeUi()
        {
            _dialog.SetSize(DialogBase.Size.XL);
            _dialog.SetTitleLabel(CnTextOverrides.Ui("自定义练习", "自訂練習"));
            _dialog.SetButtonLayout(DialogBase.ButtonLayout.BlueBtn_CancelBtn);
            _dialog.SetButtonText(CnTextOverrides.Ui("开始对战", "開始對戰"), "取消");
            _dialog.SetButtonDelegate(StartBattle);
            _dialog.isNotCloseWindowButton1 = true;
            _dialog.DetailMsg.gameObject.SetActive(false);

            _contentRoot = new GameObject("CustomPracticeNativeContent");
            _contentRoot.layer = _dialog.gameObject.layer;
            // The native XL dialog leaves less vertical room at lower resolutions than the
            // original game UI. Keep the whole custom page inside the dialog while retaining
            // readable text and hit targets.
            _contentRoot.transform.localScale = new Vector3(0.80f, 0.80f, 1f);
            _uiParent = _contentRoot;

            _settingTemplate = UIManager.GetInstance().OptionSettingPrefab;
            if (_settingTemplate == null)
            {
                throw new InvalidOperationException("OptionSettingPrefab is unavailable.");
            }

            GameObject skinDialogPrefab = Resources.Load<GameObject>("UI/layoutParts/Dialog/SelectRandomSkinDialog");
            if (skinDialogPrefab == null)
            {
                throw new InvalidOperationException("SelectRandomSkinDialog resource is unavailable.");
            }

            _skinDialogTemplate = skinDialogPrefab.GetComponent<SelectRandomSkinDialog>();
            if (_skinDialogTemplate == null)
            {
                throw new InvalidOperationException("SelectRandomSkinDialog component is unavailable.");
            }

            // 整页分两栏（坐标为原始布局）：
            //   左 = 「我方设置」→ 我方卡组 ；「对手设置」→ 选择剧情AI / 生命上限 / 对手皮肤职业 + 职业按钮
            //   右 = LLM AI ；「自定义对手 AI 数据」→ 对手卡组 / 选择官方预设AI / AI 逻辑 /
            //        卡组 / 风格 / 表情 CSV ，最下面 刷新 CSV。
            // 行标签文字一律在标签框内水平居中（centerInBox），标签框位置不动、不挡按钮。
            CreateSectionHeader(CnTextOverrides.Ui("我方设置", "我方設定"), new Vector3(-500f, 190f, 0f));
            CreateLabel(CnTextOverrides.Ui("我方卡组", "我方卡組"), new Vector3(-480f, 142f, 0f), 95, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            _playerDeckButton = CreateNativeButton(
                string.Empty,
                new Vector3(-240f, 142f, 0f),
                300,
                38,
                OpenPlayerDeckDialog);

            // 「谁是先攻」：原版练习赛玩家永远先攻，这里放开成可配（我方 / 随机 / 对方）。
            // 三个按钮常显、当前选择亮选中精灵（与「卡牌去重 / 关闭去重」同款表现）。
            // 「随机」是真正的第三档、保持亮起；硬币在开局编数据时才掷（每局都重新随机）。
            // 三个按钮首尾相接铺满 300 宽，左右两端与「我方卡组」按钮（-390..-90）对齐。
            _firstTurnLabel = CreateLabel(CnTextOverrides.Ui("谁是先攻？", "誰是先攻？"), new Vector3(-480f, 96f, 0f), 95, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            _playerFirstButton = CreateNativeButton(
                "我方",
                new Vector3(-340f, 96f, 0f),
                100,
                38,
                () => SetFirstChoice(0));
            _randomFirstButton = CreateNativeButton(
                CnTextOverrides.Ui("随机", "隨機"),
                new Vector3(-240f, 96f, 0f),
                100,
                38,
                () => SetFirstChoice(1));
            _enemyFirstButton = CreateNativeButton(
                "对方",
                new Vector3(-140f, 96f, 0f),
                100,
                38,
                () => SetFirstChoice(2));

            // 插入「谁是先攻」一行后，「对手设置」及下面的行整体下移一行（44）。
            CreateSectionHeader(CnTextOverrides.Ui("对方设置", "對方設定"), new Vector3(-500f, 52f, 0f));

            // 「选择剧情AI」排在「对手设置」下面第一栏。
            // 标签宽度必须 <= 110：按钮左沿在 -390，标签框再宽就会压到按钮下面被盖住。
            // 再往左挪 1.5 个字号（27）让文字和按钮之间留出空隙。
            CreateLabel(CnTextOverrides.Ui("选择剧情AI", "選擇劇情AI"), new Vector3(-480f, 4f, 0f), 110, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            _storyAiButton = CreateNativeButton(
                string.Empty,
                new Vector3(-240f, 4f, 0f),
                300,
                38,
                OpenStoryAiDialog);

            // 「对手卡组」已移到右栏（与左栏「我方卡组」同一水平线），这里放「生命上限」，
            // 「对手皮肤职业」+ 8 个职业按钮整体下移到滑块下面。
            _lifeSlider = NGUITools.AddChild(_uiParent, _settingTemplate.m_itemSlider).GetComponent<ItemSlider>();
            _lifeSlider.name = "MaxLifeSlider";
            _lifeSlider.transform.localPosition = new Vector3(-270f, -42f, 0f);
            _lifeSlider.transform.localScale = new Vector3(ColumnScale, ColumnScale, 1f);
            _lifeSlider.SetTitleLabel("生命上限");
            CenterSliderTitle(_lifeSlider, -480f);
            _lifeSlider.SetActive_SeparatorLine(false);
            _lifeSlider.m_slider.numberOfSteps = 100;
            _lifeSlider.AddChangeCallback(OnLifeSliderChanged);

            // 「对手皮肤职业」比原来的「职业」长两个字，标签框左移并加宽，避免被职业按钮挡住
            // （第一个职业按钮覆盖 -398 起，文字必须止步于 -400 之前）。
            CreateLabel(CnTextOverrides.Ui("对方皮肤职业", "對方皮膚職業"), new Vector3(-480f, -94f, 0f), 115, 32, 18, NGUIText.Alignment.Left, centerInBox: true);
            CreateClassButtons();

            // 右栏第一、二行：LLM AI 与大标题整体上移，让大标题和左栏「我方设置」同一水平线。
            _llmAIButton = CreateNativeButton(
                string.Empty,
                new Vector3(390f, 234f, 0f),
                190,
                34,
                ToggleLLMAI);

            CreateSectionHeader(CnTextOverrides.Ui("自定义对方 AI 数据", "自訂對方 AI 數據"), new Vector3(20f, 190f, 0f), 480);

            // 从左侧移过来的「对手卡组」，与「我方卡组」同高（142）。
            CreateLabel(CnTextOverrides.Ui("对方卡组", "對方卡組"), new Vector3(92f, 142f, 0f), 95, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            _deckButton = CreateNativeButton(
                string.Empty,
                new Vector3(335f, 142f, 0f),
                300,
                38,
                OpenDeckDialog);

            // 「选择官方预设AI」与我方卡组按钮同尺寸（300x38），长预设名才不会被迫缩小字号。
            // 按你的要求左移的是**标签框**（不是按钮）：标签 x 20 -> 2，按钮仍在 335。
            CreateLabel(CnTextOverrides.Ui("选择官方预设AI", "選擇官方預設AI"), new Vector3(92f, 96f, 0f), 160, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            _presetButton = CreateNativeButton(
                string.Empty,
                new Vector3(335f, 96f, 0f),
                300,
                38,
                OpenPresetDialog);

            // AI 逻辑：弱 / 中 / 强 直接放在这一行右边，不另起一行，且三个按钮的整体
            // 横向范围与上面那些按钮一致（215..405）。
            CreateLabel(CnTextOverrides.Ui("AI 逻辑", "AI 邏輯"), new Vector3(92f, 52f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            CreateLogicButtons();

            CreateLabel("卡组 CSV", new Vector3(92f, 8f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            _deckCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, 8f, 0f),
                190,
                38,
                () => OpenCsvDialog(CnTextOverrides.Ui("选择卡组 CSV", "選擇卡組 CSV"), _deckCsvChoices, _deckCsvIndex, index => _deckCsvIndex = index));

            CreateLabel(CnTextOverrides.Ui("风格 CSV", "風格 CSV"), new Vector3(92f, -36f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            _styleCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, -36f, 0f),
                190,
                38,
                () => OpenCsvDialog(CnTextOverrides.Ui("选择风格 CSV", "選擇風格 CSV"), _styleCsvChoices, _styleCsvIndex, index => _styleCsvIndex = index));

            CreateLabel("表情 CSV", new Vector3(92f, -80f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            _emoteCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, -80f, 0f),
                190,
                38,
                () => OpenCsvDialog(CnTextOverrides.Ui("选择表情 CSV", "選擇表情 CSV"), _emoteCsvChoices, _emoteCsvIndex, index => _emoteCsvIndex = index));

            CreateNativeButton(CnTextOverrides.Ui("刷新 CSV", "重新整理 CSV"), new Vector3(425f, -124f, 0f), 120, 32, RefreshCsvChoicesAndControls);

            // 主战者标题往上收，标题与下方名字之间拉开距离。
            CreateSectionHeader(CnTextOverrides.Ui("对方皮肤", "對方皮膚"), new Vector3(-500f, -174f, 0f), 1000);
            _leaderStripRoot = new GameObject("LeaderStrip");
            _leaderStripRoot.transform.parent = _uiParent.transform;
            _leaderStripRoot.transform.localPosition = new Vector3(0f, -222f, 0f);
            _leaderStripRoot.transform.localScale = Vector3.one;
            _leaderStripRoot.layer = _contentRoot.layer;

            CreateLeaderPageButtons();
            // 名字往下让开主战者列表，页码跟着标题一起上移。
            _leaderNameLabel = CreateLabel(string.Empty, new Vector3(0f, -268f, 0f), 520, 26, 15, NGUIText.Alignment.Center);
            _leaderPageLabel = CreateLabel(string.Empty, new Vector3(445f, -174f, 0f), 100, 26, 14, NGUIText.Alignment.Right);
            // 校验/LLM 报错放页面最上方：放底部会压住主战者名字。
            _validationLabel = CreateLabel(string.Empty, new Vector3(0f, 260f, 0f), 900, 26, 14, NGUIText.Alignment.Center);
            _validationLabel.color = new Color(1f, 0.72f, 0.72f, 1f);

            _dialog.SetObj(_contentRoot, Vector3.zero);
            _contentRoot.transform.localScale = new Vector3(0.80f, 0.80f, 1f);

            // 顶部那条横线 = 对话框 Title 组下的 TitleLine：只让它自身透明，
            // 不关 GameObject、也不碰 enabled/alpha（标题文字挂在它下面，那两种做法会把标题也弄没）。
            HideTitleLine();

            // 右上角关闭按钮：直接不显示。
            HideCloseButton();

            _uiReady = true;

            LoadStoryAiChoices();
            DeduplicateTitleLabel();
        }

        /// <summary>
        /// 让 Title 下面那条分隔线不显示，同时保住标题文字。
        ///
        /// 标题文字是 `Title/TitleLine/TitleLabel`，也就是横线的子节点；NGUI 的
        /// 子控件 finalAlpha = 自己 color.a × 父 widget 的 finalAlpha，所以直接压横线透明度
        /// 会把标题一起弄透明。做法：先把标题标签挪到共同的父节点 `Title` 下（保持世界坐标），
        /// 再把横线自身的颜色透明度设为 0。
        /// </summary>
        private void HideTitleLine()
        {
            if (_dialog == null || _dialog.titleLine == null)
            {
                return;
            }

            UISprite line = _dialog.titleLine;
            Transform titleRoot = line.transform.parent;
            if (_dialog.titleLabel != null && titleRoot != null &&
                _dialog.titleLabel.transform.IsChildOf(line.transform))
            {
                _dialog.titleLabel.transform.SetParent(titleRoot, true);
            }

            Color color = line.color;
            line.color = new Color(color.r, color.g, color.b, 0f);
        }

        /// <summary>隐藏对话框右上角的关闭按钮。</summary>
        private void HideCloseButton()
        {
            if (_dialog == null || _dialog.CloseButton == null)
            {
                return;
            }

            _dialog.CloseButton.gameObject.SetActive(false);
        }

        /// <summary>
        /// 顶部标题只保留一个。这个对话框的标题在打开时（AIManager）已经设过一次，
        /// 若 prefab 里还带一份自己的标题文本，页面上就会出现两个「自定义练习」。
        /// 这里把除 DialogBase.titleLabel 以外、文字与标题相同的标签清空。
        /// </summary>
        private void DeduplicateTitleLabel()
        {
            try
            {
                string title = _dialog.GetTitleLabelStr();
                // 本窗会把标题改成「AI斗蛐蛐」，AIManager 打开前设的「自定义练习 /
                // 斗蛐蛐（AI 对 AI）」若残留在 prefab 标签里也要一并清掉。
                string[] titles =
                {
                    title, "自定义练习", "自訂練習", "斗蛐蛐（AI 对 AI）", "鬥蛐蛐（AI 對 AI）", "AI vs AI"
                };
                if (string.IsNullOrEmpty(title))
                {
                    return;
                }

                UILabel keep = _dialog.titleLabel;
                int cleared = 0;
                foreach (UILabel label in _dialog.GetComponentsInChildren<UILabel>(true))
                {
                    if (label == null || label == keep)
                    {
                        continue;
                    }

                    if (titles.Any(t => string.Equals(label.text, t, StringComparison.Ordinal)))
                    {
                        label.text = string.Empty;
                        cleared++;
                    }
                }

                // 也可能有第二份在职业选择页那一层（对话框换 Size 会重建自己的标题）。
                if (_page != null)
                {
                    foreach (UILabel label in _page.GetComponentsInChildren<UILabel>(true))
                    {
                        if (label == null ||
                            !titles.Any(t => string.Equals(label.text, t, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        label.text = string.Empty;
                        cleared++;
                    }
                }

                if (cleared > 0)
                {
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 无法对对话框标题去重：{exception.Message}");
            }
        }

        /// <summary>
        /// 滑块组件自带的标题（私有 m_titleLabel）移到列中心线上下对齐：
        /// 标签改中心锚点 + 框内居中，localPosition.x 换算到「列线在滑块局部坐标系里的位置」。
        /// </summary>
        private static void CenterSliderTitle(ItemSlider slider, float columnCenterX)
        {
            try
            {
                UILabel titleLabel = HarmonyLib.AccessTools.Field(typeof(ItemSlider), "m_titleLabel")
                    ?.GetValue(slider) as UILabel;
                if (titleLabel == null)
                {
                    return;
                }

                titleLabel.pivot = UIWidget.Pivot.Center;
                titleLabel.alignment = NGUIText.Alignment.Center;
                Transform titleTransform = titleLabel.transform;
                float scale = slider.transform.localScale.x;
                if (scale <= 0f)
                {
                    scale = 1f;
                }

                Vector3 local = titleTransform.localPosition;
                titleTransform.localPosition = new Vector3(
                    (columnCenterX - slider.transform.localPosition.x) / scale,
                    local.y,
                    local.z);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[AIManager] 无法居中滑块标题：{exception.Message}");
            }
        }

        /// <returns>标题文本的 UILabel（供调用方登记进分页控件清单）。</returns>
        private UILabel CreateSectionHeader(string text, Vector3 position, int width = 470)
        {
            UILabel label = CreateLabel(text, position, width, 34, 22, NGUIText.Alignment.Left);
            label.fontStyle = FontStyle.Bold;

            GameObject lineObject = NGUITools.AddChild(_uiParent, _dialog.titleLine.gameObject);
            lineObject.name = text + "Line";
            UISprite line = lineObject.GetComponent<UISprite>();
            line.ResetAnchors();
            line.SetDimensions(width, Mathf.Max(2, line.height));
            line.pivot = UIWidget.Pivot.Left;
            lineObject.transform.localPosition = position + new Vector3(0f, -23f, 0f);
            lineObject.transform.localScale = Vector3.one;
            lineObject.SetActive(true);
            return label;
        }

        /// <param name="centerInBox">true = 列内居中：标签框以中心为锚（pivot=Center）、文字框内居中。
        /// 同一列所有标签都用它、并传同一 position.x（列中心线），各行文字的中心就上下对齐成一条竖线。</param>
        private UILabel CreateLabel(
            string text,
            Vector3 position,
            int width,
            int height,
            int fontSize,
            NGUIText.Alignment alignment,
            bool centerInBox = false)
        {
            GameObject labelObject = NGUITools.AddChild(_uiParent, _dialog.DetailMsg.gameObject);
            labelObject.name = "Label_" + text;
            UILabel label = labelObject.GetComponent<UILabel>();
            label.ResetAnchors();
            if (centerInBox)
            {
                label.pivot = UIWidget.Pivot.Center;
                label.alignment = NGUIText.Alignment.Center;
            }
            else
            {
                label.pivot = alignment == NGUIText.Alignment.Center
                    ? UIWidget.Pivot.Center
                    : alignment == NGUIText.Alignment.Right
                        ? UIWidget.Pivot.Right
                        : UIWidget.Pivot.Left;
                label.alignment = alignment;
            }
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.SetDimensions(width, height);
            label.fontSize = fontSize;
            label.text = text;
            labelObject.transform.localPosition = position;
            labelObject.transform.localScale = Vector3.one;
            labelObject.SetActive(true);
            return label;
        }

        private void CreateClassButtons()
        {
            string[] names = Enumerable.Range(1, 8)
                .Select(id => GameMgr.GetIns().GetDataMgr().GetClanNameByKey(id))
                .ToArray();

            for (int i = 0; i < names.Length; i++)
            {
                int classId = i + 1;
                float x = -350f + i % 4 * 100f;
                float y = -94f - i / 4 * 42f;
                UIButton button = CreateNativeButton(
                    names[i],
                    new Vector3(x, y, 0f),
                    96,
                    36,
                    () => SelectClass(classId));
                _classButtons.Add(button);
            }
        }

        private void CreateLogicButtons()
        {
            string[] labels = { "弱", "中", CnTextOverrides.Ui("强", "強") };
            for (int i = 0; i < labels.Length; i++)
            {
                int logicLevel = i;
                UIButton button = CreateNativeButton(
                    labels[i],
                    new Vector3(245f + i * 65f, 52f, 0f),
                    60,
                    36,
                    () =>
                    {
                        _logicLevel = logicLevel;
                        UpdateLogicButtons();
                    });
                _logicButtons.Add(button);
            }
        }

        private UIButton CreateNativeButton(
            string text,
            Vector3 position,
            int width,
            int height,
            Action onClick)
        {
            GameObject itemObject = NGUITools.AddChild(_uiParent, _settingTemplate.m_itemButton);
            itemObject.name = "Button_" + text;
            itemObject.transform.localPosition = position;
            itemObject.transform.localScale = Vector3.one;
            itemObject.SetActive(true);

            ItemButton item = itemObject.GetComponent<ItemButton>();
            item.SetActive_SeparatorLine(false);
            item.SetActive_SpriteOnButton(false);
            item._subLabel.gameObject.SetActive(false);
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
            item.SetValue(text);
            item._collider.size = new Vector3(width, height, item._collider.size.z);

            UIButton button = item._button;
            button.onClick.Clear();
            button.onClick.Add(new EventDelegate(delegate
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_COMMON_BUTTON, false);
                onClick?.Invoke();
            }));

            SetButtonSelected(button, false);
            return button;
        }

        private static void SetButtonSelected(UIButton button, bool selected)
        {
            if (button == null)
            {
                return;
            }

            string normalSprite = selected ? "btn_common_02_m_off" : "btn_common_01_m_off";
            string pressedSprite = selected ? "btn_common_02_m_on" : "btn_common_01_m_on";
            button.normalSprite = normalSprite;
            button.hoverSprite = normalSprite;
            button.pressedSprite = pressedSprite;
            UISprite sprite = button.GetComponent<UISprite>() ?? button.GetComponentInChildren<UISprite>(true);
            if (sprite != null)
            {
                sprite.spriteName = normalSprite;
            }
        }

        private void CreateLeaderPageButtons()
        {
            _leaderPreviousButton = CloneLeaderPageButton(
                _skinDialogTemplate._btnNextPage,
                new Vector3(-485f, -232f, 0f),
                true,
                ShowPreviousLeaderPage);
            _leaderNextButton = CloneLeaderPageButton(
                _skinDialogTemplate._btnNextPage,
                new Vector3(485f, -232f, 0f),
                false,
                ShowNextLeaderPage);
        }

        private UIButton CloneLeaderPageButton(
            UIButton template,
            Vector3 position,
            bool mirrorHorizontally,
            Action onClick)
        {
            GameObject buttonObject = NGUITools.AddChild(_uiParent, template.gameObject);
            buttonObject.transform.localPosition = position;
            buttonObject.transform.localScale = new Vector3(mirrorHorizontally ? -0.78f : 0.78f, 0.78f, 1f);
            buttonObject.SetActive(true);

            UIButton button = buttonObject.GetComponent<UIButton>();
            button.onClick.Clear();
            button.onClick.Add(new EventDelegate(delegate
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_SLIDE_BTN, false);
                onClick();
            }));
            return button;
        }

        private void SelectDeck(int index, bool refreshControls = true)
        {
            _deckIndex = Mathf.Clamp(index, 0, _decks.Count - 1);
            ClearStoryAiSelection();
            AIManager.CustomPracticeDeckChoice choice = _decks[_deckIndex];
            SelectClass(choice.EnemyClassId, refreshControls);
            if (choice.OriginalAIPreset != null)
            {
                int presetIndex = FindPresetIndex(_presets, choice.OriginalAIPreset);
                if (presetIndex >= 0)
                {
                    _presetIndex = presetIndex;
                    ApplyPresetDefaults(_presets[presetIndex].Setting);
                }
            }
            UpdateDeckButton();
        }

        private void SelectPlayerDeck(int index, bool refreshControls = true)
        {
            if (_playerDecks == null || _playerDecks.Count == 0)
            {
                _playerClassId = Mathf.Clamp(GameMgr.GetIns().GetDataMgr().GetPlayerClassId(), 1, 8);
                return;
            }

            _playerDeckIndex = Mathf.Clamp(index, 0, _playerDecks.Count - 1);
            AIManager.CustomPracticeDeckChoice choice = _playerDecks[_playerDeckIndex];
            _playerClassId = Mathf.Clamp(choice.EnemyClassId, 1, 8);

            if (refreshControls && _contentRoot != null)
            {
                UpdatePlayerDeckButton();
            }
        }

        private void OpenDeckDialog()
        {
            var deckGroup = new DeckGroup(
                _decks.Select(choice => choice.Deck).ToList(),
                Format.Unlimited,
                DeckAttributeType.CustomDeck);
            DeckSelectUIDialog deckSelector = DeckSelectUIDialog.Create(
                CnTextOverrides.Ui("选择 AI 卡组", "選擇 AI 卡組"),
                new DeckGroupListData(deckGroup),
                Format.Unlimited,
                DeckSelectUIDialog.eFormatChangeUIType.SingleFormat,
                false,
                OnDeckSelected,
                new DeckSelectUI.InitOptions
                {
                    PrimaryFirstDisplayDeck = _decks[_deckIndex].Deck,
                    // Original practice decks contain cards the local profile may not own,
                    // but they are valid training inputs and must remain selectable.
                    CanUseNonPossessionCard = true
                });
            RaiseDialogAbove(deckSelector.Dialog, _dialog);
        }

        private void OnDeckSelected(DialogBase deckDialog, DeckData deck)
        {
            int index = _decks.FindIndex(choice =>
                ReferenceEquals(choice.Deck, deck) ||
                choice.Deck.GetDeckID() == deck.GetDeckID());
            if (index < 0)
            {
                return;
            }

            deckDialog.CloseSoon();
            SelectDeck(index);
            ClearValidation();
        }

        private void OpenPlayerDeckDialog()
        {
            if (_playerDecks == null || _playerDecks.Count == 0)
            {
                return;
            }

            var deckGroup = new DeckGroup(
                _playerDecks.Select(choice => choice.Deck).ToList(),
                Format.Unlimited,
                DeckAttributeType.CustomDeck);
            DeckSelectUIDialog deckSelector = DeckSelectUIDialog.Create(
                CnTextOverrides.Ui("选择我方卡组", "選擇我方卡組"),
                new DeckGroupListData(deckGroup),
                Format.Unlimited,
                DeckSelectUIDialog.eFormatChangeUIType.SingleFormat,
                false,
                OnPlayerDeckSelected,
                new DeckSelectUI.InitOptions
                {
                    PrimaryFirstDisplayDeck = _playerDecks[_playerDeckIndex].Deck,
                    CanUseNonPossessionCard = true
                });
            RaiseDialogAbove(deckSelector.Dialog, _dialog);
        }

        private void OnPlayerDeckSelected(DialogBase deckDialog, DeckData deck)
        {
            int index = _playerDecks.FindIndex(choice =>
                ReferenceEquals(choice.Deck, deck) ||
                choice.Deck.GetDeckID() == deck.GetDeckID());
            if (index < 0)
            {
                return;
            }

            deckDialog.CloseSoon();
            SelectPlayerDeck(index);
            ClearValidation();
        }

        private void SelectClass(int classId, bool refreshControls = true)
        {
            _classId = Mathf.Clamp(classId, 1, 8);
            RebuildLeaders();
            RebuildPresets();
            ClearValidation();

            if (refreshControls && _contentRoot != null)
            {
                RefreshClassDependentControls();
                BeginRebuildLeaderButtons();
            }
        }

        private void RebuildLeaders()
        {
            DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
            _leaders = Data.Master.ClassCharacterList
                .Where(leader => leader.is_usable && leader.IsAcquired && leader.class_id == _classId)
                .OrderBy(leader => leader.skin_id)
                .ToList();

            ClassCharacterMasterData currentLeader = dataMgr.GetCharaPrmByClassId(_classId, true);
            if (_leaders.Count == 0 && currentLeader != null)
            {
                _leaders.Add(currentLeader);
            }

            int currentLeaderIndex = currentLeader == null
                ? -1
                : _leaders.FindIndex(leader => leader.chara_id == currentLeader.chara_id);
            if (currentLeaderIndex > 0)
            {
                ClassCharacterMasterData selectedLeader = _leaders[currentLeaderIndex];
                _leaders.RemoveAt(currentLeaderIndex);
                _leaders.Insert(0, selectedLeader);
            }

            _leaderIndex = 0;
            _leaderPageIndex = 0;
        }

        private void RebuildPresets()
        {
            List<PracticeAISettingData> settings = Data.Master.PracticeAISettingList?
                .GetSettingDataTable()?
                .Where(setting => setting.ClassId == _classId)
                .OrderBy(setting => setting.Difficulty)
                .ToList() ?? new List<PracticeAISettingData>();

            _presets = settings.Select((setting, index) => new AIPresetChoice
            {
                Setting = setting,
                Label = BuildPresetLabel(setting, index)
            }).ToList();

            _presetIndex = settings.FindIndex(setting => setting.Difficulty == 1);
            if (_presetIndex < 0)
            {
                _presetIndex = 0;
            }

            if (_presets.Count > 0)
            {
                ApplyPresetDefaults(_presets[_presetIndex].Setting);
            }
        }

        /// <summary>
        /// 官方预设 AI 的显示名：直接用官方练习文本
        /// <c>Practice_{class}{difficulty 补零三位}</c>（0→001，101-106 原样），
        /// 例如「罗文 - 自然龙族/影之英杰」「罗文 - 初级」。查不到时回退旧的编号格式。
        /// </summary>
        private static string BuildPresetLabel(PracticeAISettingData setting, int index)
        {
            try
            {
                string key = "Practice_" + setting.ClassId
                    + (setting.Difficulty == 0
                        ? "001"
                        : setting.Difficulty.ToString().PadLeft(3, '0'));
                string name = Data.Master?.GetPracticeText(key);
                if (!string.IsNullOrEmpty(name) && name != key)
                {
                    return name;
                }
            }
            catch (Exception)
            {
            }

            return $"{CnTextOverrides.Ui("官方预设", "官方預設")} {index + 1}  [{GetDeckFileName(setting)}]";
        }

        /// <summary>主战者显示名：id → 角色总表（<c>Data.Master.ClassCharacterList</c>，418 行全量，
        /// 比 DataMgr 的字典覆盖广——剧情专用的 500xxx 也在）。<c>chara_name</c> 在主数据
        /// 构造时就已经解析成当前语言的显示名（构造器内部调 GetClassCharaText），直接用，
        /// 不要再拿它查一遍文本表——缺键返回键本身的语义会让二次查询撞回原名而被误判失败。
        /// 查不到才回退 id。</summary>
        internal static string GetLeaderDisplayName(int charaOrSkinId)
        {
            if (charaOrSkinId <= 0)
            {
                return null;
            }

            try
            {
                foreach (ClassCharacterMasterData leader in
                    Data.Master?.ClassCharacterList ?? new List<ClassCharacterMasterData>())
                {
                    if (leader != null &&
                        (leader.chara_id == charaOrSkinId || leader.skin_id == charaOrSkinId) &&
                        !string.IsNullOrEmpty(leader.chara_name))
                    {
                        return leader.chara_name;
                    }
                }
            }
            catch (Exception)
            {
            }

            return charaOrSkinId.ToString();
        }

        /// <summary>
        /// 剧情 AI 的显示名：「剧情 AI · 篇章名 第 X 章 · 主战者名」。
        /// 数据源是官方的 <c>story_ai/story_battles_official.csv</c>：按 EnemyAiId 反查
        /// 该 AI 属于哪一篇（section_id→官方篇章名表 story_section_NN）、第几章
        /// （chapter_id）、敌方主战者是谁（enemy_chara_id→角色表→官方名字文本）。
        /// 不再依赖表情 CSV 推主战者（很多表情文件本地缺失，之前因此大面积显示
        /// 「未知主战者」）。全查不到才退回显示 AI 编号。
        /// </summary>
        private static string BuildStoryAiLabel(StoryAiChoice choice)
        {
            int aiId = choice.Setting.EnemyAiId;
            int[] row = FindStoryBattleRow(aiId);
            if (row == null)
            {
                return $"{CnTextOverrides.Ui("剧情 AI", "劇情 AI")} · {aiId}";
            }

            int section = row[0], chapter = row[1], enemyChara = row[2];
            string sectionTitle = null;
            try
            {
                sectionTitle = Data.Master?.GetStorySectionTitleText(
                    "story_section_" + section.ToString("00"));
            }
            catch (Exception)
            {
            }

            string leader = GetLeaderDisplayName(enemyChara) ?? CnTextOverrides.Ui("未知主战者", "未知主戰者");
            string where = section > 0
                ? (string.IsNullOrEmpty(sectionTitle) || sectionTitle.StartsWith("story_section_")
                    ? $"第 {section} 篇"
                    : sectionTitle)
                : "?";
            return $"{CnTextOverrides.Ui("剧情 AI", "劇情 AI")} · {where} 第 {chapter} 章 · {leader}";
        }

        /// <summary>enemy_ai_id → [section_id, chapter_id, enemy_chara_id]；懒加载并缓存。</summary>
        private static Dictionary<int, int[]> _storyBattleByAiId;

        private static int[] FindStoryBattleRow(int aiId)
        {
            if (_storyBattleByAiId == null)
            {
                _storyBattleByAiId = new Dictionary<int, int[]>();
                try
                {
                    string path = Path.Combine(
                        PathHelper.OfficialAIDataPath, "story_battles_official.csv");
                    if (File.Exists(path))
                    {
                        string[] lines = File.ReadAllLines(path);
                        if (lines.Length > 1)
                        {
                            string[] header = lines[0].TrimStart('\ufeff').Split(',');
                            int aiCol = Array.IndexOf(header, "enemy_ai_id");
                            int sectionCol = Array.IndexOf(header, "section_id");
                            int chapterCol = Array.IndexOf(header, "chapter_id");
                            int charaCol = Array.IndexOf(header, "enemy_chara_id");
                            if (aiCol >= 0 && sectionCol >= 0 && chapterCol >= 0 && charaCol >= 0)
                            {
                                for (int i = 1; i < lines.Length; i++)
                                {
                                    string[] cols = lines[i].Split(',');
                                    if (!int.TryParse(cols[aiCol], out int id) || id <= 0 ||
                                        _storyBattleByAiId.ContainsKey(id))
                                    {
                                        continue;
                                    }

                                    // chapter_id 可能带字母变体后缀（"10a"/"9b"），取前导数字；
                                    // 解析不了就丢行会让整条 AI 退化成显示纯编号（260709 踩过）。
                                    if (int.TryParse(cols[sectionCol], out int section) &&
                                        TryParseLeadingInt(cols[chapterCol], out int chapter) &&
                                        int.TryParse(cols[charaCol], out int chara))
                                    {
                                        _storyBattleByAiId[id] = new[] { section, chapter, chara };
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogWarning(
                        $"[AIManager] 读取剧情对战表失败：{exception.Message}");
                }

            }

            return _storyBattleByAiId.TryGetValue(aiId, out int[] row) ? row : null;
        }

        /// <summary>取字符串的前导数字（"10a"→10）；没有前导数字返回 false。</summary>
        private static bool TryParseLeadingInt(string text, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            int end = 0;
            while (end < text.Length && char.IsDigit(text[end]))
            {
                end++;
            }

            return end > 0 && int.TryParse(text.Substring(0, end), out value);
        }

        private static int FindPresetIndex(List<AIPresetChoice> presets, PracticeAISettingData setting)
        {
            if (presets == null || setting == null)
            {
                return -1;
            }

            return presets.FindIndex(choice => choice.Setting != null &&
                choice.Setting.ClassId == setting.ClassId &&
                choice.Setting.Difficulty == setting.Difficulty &&
                choice.Setting.DeckId == setting.DeckId &&
                choice.Setting.StyleId == setting.StyleId &&
                choice.Setting.EmoteId == setting.EmoteId);
        }

        private void SelectPreset(int index)
        {
            if (_presets == null || _presets.Count == 0)
            {
                return;
            }

            _presetIndex = Mathf.Clamp(index, 0, _presets.Count - 1);
            ClearStoryAiSelection();
            ApplyPresetDefaults(_presets[_presetIndex].Setting);
            UpdateLogicButtons();
            UpdateLifeSlider();
            UpdateAIPresetButton();
            ClearValidation();
        }

        private void OpenPresetDialog()
        {
            if (_presets == null || _presets.Count == 0)
            {
                return;
            }

            OpenListDialog(
                CnTextOverrides.Ui("选择官方 AI 预设", "選擇官方 AI 預設"),
                _presets.Select(choice => choice.Label).ToList(),
                _presetIndex,
                SelectPreset);
        }

        private void OpenCsvDialog(
            string title,
            List<CsvChoice> choices,
            int selectedIndex,
            Action<int> onSelect)
        {
            if (choices == null || choices.Count == 0)
            {
                return;
            }

            OpenListDialog(
                title,
                choices.Select(choice => choice.Label).ToList(),
                selectedIndex,
                index =>
                {
                    onSelect(index);
                    ClearStoryAiSelection(false);
                    RefreshCsvControls();
                    ClearValidation();
                });
        }

        private void OpenListDialog(
            string title,
            List<string> choices,
            int selectedIndex,
            Action<int> onSelect)
        {
            DialogBase choiceDialog = DrumrollDialog.Create(
                choices,
                Mathf.Clamp(selectedIndex, 0, choices.Count - 1),
                null,
                null,
                onSelect,
                title);
            RaiseDialogAbove(choiceDialog, _dialog);
        }

        private static void RaiseDialogAbove(DialogBase dialog, DialogBase parentDialog)
        {
            UIPanel[] parentPanels = parentDialog.GetComponentsInChildren<UIPanel>(true);
            UIPanel[] dialogPanels = dialog.GetComponentsInChildren<UIPanel>(true);
            int parentMaxDepth = parentPanels.Length == 0
                ? parentDialog.GetPanelDepth()
                : parentPanels.Max(panel => panel.depth);
            int parentMaxSortingOrder = parentPanels.Length == 0
                ? 0
                : parentPanels.Max(panel => panel.sortingOrder);

            if (dialogPanels.Length > 0)
            {
                int dialogMinDepth = dialogPanels.Min(panel => panel.depth);
                int depthOffset = parentMaxDepth + 2 - dialogMinDepth;
                foreach (UIPanel panel in dialogPanels)
                {
                    panel.depth += depthOffset;
                    panel.sortingOrder = parentMaxSortingOrder + 1;
                }
            }

            UIPanel backPanel = dialog.backView?.GetComponent<UIPanel>();
            if (backPanel != null)
            {
                backPanel.depth = parentMaxDepth + 1;
                backPanel.sortingOrder = parentMaxSortingOrder + 1;
            }
        }

        private void ApplyPresetDefaults(PracticeAISettingData preset)
        {
            _logicLevel = Mathf.Clamp(preset.LogicLevel, 0, 2);
            _maxLife = Mathf.Clamp(preset.MaxLife > 0 ? preset.MaxLife : 20, 1, 100);
        }

        private void RefreshCsvChoices()
        {
            string selectedDeckPath = GetSelectedPath(_deckCsvChoices, _deckCsvIndex);
            string selectedStylePath = GetSelectedPath(_styleCsvChoices, _styleCsvIndex);
            string selectedEmotePath = GetSelectedPath(_emoteCsvChoices, _emoteCsvIndex);

            _deckCsvChoices = BuildCsvChoices(PathHelper.AIDeckPath);
            _styleCsvChoices = BuildCsvChoices(PathHelper.AIStylePath);
            _emoteCsvChoices = BuildCsvChoices(PathHelper.AIEmotePath);

            _deckCsvIndex = FindPathIndex(_deckCsvChoices, selectedDeckPath);
            _styleCsvIndex = FindPathIndex(_styleCsvChoices, selectedStylePath);
            _emoteCsvIndex = FindPathIndex(_emoteCsvChoices, selectedEmotePath);
        }

        private void RefreshCsvChoicesAndControls()
        {
            RefreshCsvChoices();
            RefreshCsvControls();
            ClearValidation();
        }

        private static List<CsvChoice> BuildCsvChoices(string directory)
        {
            Directory.CreateDirectory(directory);
            var choices = new List<CsvChoice>
            {
                new CsvChoice { Label = CnTextOverrides.Ui("使用官方预设", "使用官方預設"), Path = null }
            };
            choices.AddRange(Directory.EnumerateFiles(directory, "*.csv", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .Select(path => new CsvChoice
                {
                    Label = Path.GetFileName(path),
                    Path = path
                }));
            return choices;
        }

        private static string GetSelectedPath(List<CsvChoice> choices, int index)
        {
            return choices != null && index >= 0 && index < choices.Count ? choices[index].Path : null;
        }

        private static int FindPathIndex(List<CsvChoice> choices, string path)
        {
            int index = choices.FindIndex(choice => string.Equals(choice.Path, path, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? 0 : index;
        }

        /// <summary>切换先攻选择（0=我方 1=随机 2=对方）并刷新三个按钮的选中态（常显高亮）。</summary>
        private void SetFirstChoice(int choice)
        {
            _firstChoice = Mathf.Clamp(choice, 0, 2);
            SetButtonSelected(_playerFirstButton, _firstChoice == 0);
            SetButtonSelected(_randomFirstButton, _firstChoice == 1);
            SetButtonSelected(_enemyFirstButton, _firstChoice == 2);
        }

        private void RefreshAllControls()
        {
            UpdateDeckButton();
            UpdatePlayerDeckButton();
            RefreshClassDependentControls();
            RefreshCsvControls();
            UpdateLLMAIControl();
            SetFirstChoice(_firstChoice);
        }

        private void UpdateDeckButton()
        {
            if (!_uiReady)
            {
                return;
            }

            string label = _decks != null && _decks.Count > 0
                ? GetDeckChoiceLabel(_decks[Mathf.Clamp(_deckIndex, 0, _decks.Count - 1)])
                : CnTextOverrides.Ui("无可用卡组", "無可用卡組");
            SetNativeButtonText(_deckButton, label);
        }

        private void RefreshClassDependentControls()
        {
            UpdateClassButtons();
            UpdateLogicButtons();
            UpdateLifeSlider();
            UpdateAIPresetButton();
        }

        private void UpdatePlayerDeckButton()
        {
            if (!_uiReady)
            {
                return;
            }

            string label = _playerDecks != null && _playerDecks.Count > 0
                ? GetDeckChoiceLabel(_playerDecks[Mathf.Clamp(_playerDeckIndex, 0, _playerDecks.Count - 1)])
                : CnTextOverrides.Ui("无可用卡组", "無可用卡組");
            SetNativeButtonText(_playerDeckButton, label);
        }

        private void RefreshCsvControls()
        {
            SetNativeButtonText(_deckCsvButton, GetChoiceLabel(_deckCsvChoices, _deckCsvIndex));
            SetNativeButtonText(_styleCsvButton, GetChoiceLabel(_styleCsvChoices, _styleCsvIndex));
            SetNativeButtonText(_emoteCsvButton, GetChoiceLabel(_emoteCsvChoices, _emoteCsvIndex));
            UpdateStoryAiControls();
        }

        private void UpdateAIPresetButton()
        {
            string label = _presets != null && _presets.Count > 0
                ? _presets[Mathf.Clamp(_presetIndex, 0, _presets.Count - 1)].Label
                : CnTextOverrides.Ui("无可用预设", "無可用預設");
            SetNativeButtonText(_presetButton, label);
        }

        private void ToggleLLMAI()
        {
            if (!LLMAITurnController.IsAvailable(out string reason))
            {
                _enableLLMAI = false;
                UpdateLLMAIControl();
                ShowValidation("LLM AI unavailable: " + reason + ". Configure [LLMAI] and restart the game.", 5f);
                return;
            }

            _enableLLMAI = !_enableLLMAI;
            UpdateLLMAIControl();
            ClearValidation();
        }

        private void UpdateLLMAIControl()
        {
            bool available = LLMAITurnController.IsAvailable(out _);
            string label = !available ? "LLM AI: UNAVAILABLE" : (_enableLLMAI ? "LLM AI: ON" : "LLM AI: OFF");
            SetNativeButtonText(_llmAIButton, label);
            SetButtonSelected(_llmAIButton, available && _enableLLMAI);
        }

        // ================= 剧情 AI 列表：会话级缓存 + 分帧预热 =================
        //
        // 这一份列表**很贵**：324 组设置，每条都要 3 次 File.Exists（emote/deck/style 的 CSV）
        // + 读一遍 emote CSV（推敌方主战者）+ 读一遍 deck CSV 并展开成 40 张卡表。
        // 以前它是在 `Initialize`（＝玩家点开设置窗那一帧）里同步做的，于是**开游戏后第一次点**
        // 「自定义对手 / 斗蛐蛐」必然冷盘跑完这 600 多次文件访问 —— 这就是那个卡顿。
        //
        // 而原来的并行预热只覆盖了：105 个 AI 卡组包、296 个领袖按钮包、卡组选择清单，
        // **完全没有覆盖它**，所以「预热做过了」和「点开还卡」两件事同时成立。
        // 现在把同一份列表挪进预热协程里分帧建（见 AIManager.PracticeWarmupCoroutine），
        // 点开时直接命中缓存。

        private static List<StoryAiChoice> _cachedStoryAiChoices;
        private static List<StoryAiChoice> _storyAiBuildBuffer;
        private static List<StoryAISettingData> _storyAiBuildSettings;
        private static string _storyAiBuildRoot;
        private static int _storyAiBuildIndex;

        /// <summary>预热用：剧情 AI 列表已经建好了吗。</summary>
        internal static bool StoryAiChoicesReady => _cachedStoryAiChoices != null;

        /// <summary>卡表 / 剧情数据重载后作废缓存（由 <see cref="AIManager.InvalidatePracticeWarmup"/> 调）。</summary>
        internal static void ResetStoryAiChoicesCache()
        {
            _cachedStoryAiChoices = null;
            _storyAiBuildBuffer = null;
            _storyAiBuildSettings = null;
            _storyAiBuildRoot = null;
            _storyAiBuildIndex = 0;
        }

        /// <summary>预热用：分帧构建剧情 AI 列表，每帧最多处理 <paramref name="perFrame"/> 条。</summary>
        internal static IEnumerator BuildStoryAiChoicesChunked(int perFrame)
        {
            if (_cachedStoryAiChoices != null)
            {
                yield break;
            }

            EnsureStoryAiBuildState();
            while (_storyAiBuildIndex < _storyAiBuildSettings.Count)
            {
                int budget = Mathf.Max(1, perFrame);
                while (budget-- > 0 && _storyAiBuildIndex < _storyAiBuildSettings.Count)
                {
                    _storyAiBuildBuffer.Add(BuildStoryAiChoice(
                        _storyAiBuildSettings[_storyAiBuildIndex], _storyAiBuildRoot));
                    _storyAiBuildIndex++;
                }

                yield return null;
            }

            _cachedStoryAiChoices = _storyAiBuildBuffer;
            _storyAiBuildBuffer = null;
            _storyAiBuildSettings = null;
            _storyAiBuildIndex = 0;
        }

        private static void EnsureStoryAiBuildState()
        {
            if (_storyAiBuildBuffer != null)
            {
                return;
            }

            // 第一项是固定的「无」：选中它即可取消剧情 AI，把变暗的自定义按钮恢复。
            _storyAiBuildBuffer = new List<StoryAiChoice> { new StoryAiChoice() };
            _storyAiBuildRoot = PathHelper.OfficialAIDataPath;
            _storyAiBuildIndex = 0;

            List<StoryAISettingData> settings = null;
            try
            {
                settings = Data.Master?.StoryAISettingList?.GetSettingDataTable()?.ToList();
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 无法列出剧情 AI 设置：{exception.Message}");
            }

            _storyAiBuildSettings = settings != null
                ? settings.Where(setting => setting != null).OrderBy(setting => setting.EnemyAiId).ToList()
                : new List<StoryAISettingData>();
        }

        /// <summary>建一条剧情 AI 选项（唯一会碰磁盘的地方，预热与同步兜底共用）。</summary>
        private static StoryAiChoice BuildStoryAiChoice(StoryAISettingData setting, string officialRoot)
        {
            string deckName = GetStoryDeckFileName(setting.DeckId);
            string styleName = GetAIStyleFileName(setting.StyleId);
            string emoteName = GetAIEmoteFileName(setting.EmoteId);
            string emotePath = FindOfficialCsv(officialRoot, "emote", emoteName);
            string deckPath = FindOfficialCsv(officialRoot, "deck", deckName);
            int enemyCharaId = ResolveStoryEnemyChara(emotePath);
            return new StoryAiChoice
            {
                Setting = setting,
                DeckName = deckName,
                DeckCsvPath = deckPath,
                StyleCsvPath = FindOfficialCsv(officialRoot, "style", styleName),
                EmoteCsvPath = emotePath,
                EnemyCharaId = enemyCharaId,
                EnemyClassId = ResolveCharaClassId(enemyCharaId),
                DeckCardIds = ReadDeckCardIds(deckPath)
            };
        }

        /// <summary>
        /// 取剧情敌方 AI 列表。预热已建好就直接用缓存；没建好（从别的入口进的练习页）
        /// 才同步建一次，并把它留在缓存里，下一次开窗就不再重复这份磁盘 I/O。
        /// </summary>
        private void LoadStoryAiChoices()
        {
            if (_cachedStoryAiChoices != null)
            {
                _storyAiChoices = _cachedStoryAiChoices;
                return;
            }

            try
            {
                EnsureStoryAiBuildState();
                while (_storyAiBuildIndex < _storyAiBuildSettings.Count)
                {
                    _storyAiBuildBuffer.Add(BuildStoryAiChoice(
                        _storyAiBuildSettings[_storyAiBuildIndex], _storyAiBuildRoot));
                    _storyAiBuildIndex++;
                }

                _cachedStoryAiChoices = _storyAiBuildBuffer;
                _storyAiBuildBuffer = null;
                _storyAiBuildSettings = null;
                _storyAiBuildIndex = 0;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[AIManager] 无法列出剧情 AI 设置：{exception.Message}");
                _storyAiChoices = new List<StoryAiChoice> { new StoryAiChoice() };
                return;
            }

            _storyAiChoices = _cachedStoryAiChoices;
        }

        /// <summary>
        /// 剧情 AI 的敌方主战者：story_ai_setting 里没有这一列，但它的表情表每条都有
        /// <c>voice_id</c>（如 <c>500211_003_100</c>），前缀就是主战者 chara id。取第一个能在
        /// 本地角色表里查到的前缀即可（20 篇第 8 章 -> 500211，与章节里的 enemy_chara_id 一致）。
        /// </summary>
        private static int ResolveStoryEnemyChara(string emoteCsvPath)
        {
            if (string.IsNullOrEmpty(emoteCsvPath) || !File.Exists(emoteCsvPath))
            {
                return 0;
            }

            try
            {
                foreach (string line in File.ReadLines(emoteCsvPath).Skip(1))
                {
                    string[] cells = line.Split(',');
                    if (cells.Length <= 4)
                    {
                        continue;
                    }

                    string voiceId = cells[4].Trim().Trim('"');
                    int separator = voiceId.IndexOf('_');
                    string prefix = separator > 0 ? voiceId.Substring(0, separator) : string.Empty;
                    if (prefix.Length == 0 || !prefix.All(char.IsDigit) ||
                        !int.TryParse(prefix, out int charaId) || charaId <= 0)
                    {
                        continue;
                    }

                    if (GameMgr.GetIns().GetDataMgr().GetCharaPrmByCharaId(charaId) != null)
                    {
                        return charaId;
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法从 '{emoteCsvPath}' 读取剧情 AI 的对方角色：{exception.Message}");
            }

            return 0;
        }

        private static int ResolveCharaClassId(int charaId)
        {
            if (charaId <= 0)
            {
                return 0;
            }

            try
            {
                ClassCharacterMasterData chara = GameMgr.GetIns().GetDataMgr().GetCharaPrmByCharaId(charaId);
                return chara != null && chara.class_id >= 1 && chara.class_id <= 8 ? chara.class_id : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 把官方卡组 CSV 展开成卡表（card_id × card_num）。超过 9 位的卡 id 后两位是版本号，
        /// 取基础卡 id（和客户端 AICardDataAssetSet 的处理一致）。
        /// </summary>
        private static List<int> ReadDeckCardIds(string deckCsvPath)
        {
            var cardIds = new List<int>();
            if (string.IsNullOrEmpty(deckCsvPath) || !File.Exists(deckCsvPath))
            {
                return cardIds;
            }

            try
            {
                foreach (string line in File.ReadLines(deckCsvPath).Skip(1))
                {
                    string[] cells = line.Split(',');
                    if (cells.Length < 4)
                    {
                        continue;
                    }

                    string text = cells[0].Trim().Trim('"');
                    string countText = cells[3].Trim().Trim('"');
                    if (!text.All(char.IsDigit) || !int.TryParse(countText, out int count) || count <= 0)
                    {
                        continue;
                    }

                    if (text.Length > 9)
                    {
                        text = text.Substring(0, text.Length - 2);
                    }

                    if (!int.TryParse(text, out int cardId) || cardId <= 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        cardIds.Add(cardId);
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[AIManager] 无法读取剧情 AI 卡组 '{deckCsvPath}'：{exception.Message}");
            }

            return cardIds;
        }

        private static string FindOfficialCsv(string officialRoot, string kind, string fileName)        {
            if (string.IsNullOrEmpty(officialRoot) || string.IsNullOrEmpty(fileName))
            {
                return null;
            }

            string path = Path.Combine(Path.Combine(officialRoot, kind), fileName + ".csv");
            if (File.Exists(path))
            {
                return path;
            }

            // 官方资源没导出时，仍然可以退回 master 里的 AI 资源（由 AIManager 自己加载）。
            return null;
        }

        private static string GetStoryDeckFileName(int deckId)
        {
            try
            {
                return Data.Master?.AIDeckFileNameList?.GetFileName(deckId);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetAIStyleFileName(int styleId)        {
            try
            {
                return Data.Master?.AIStyleFileNameList?.GetFileName(styleId);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetAIEmoteFileName(int emoteId)
        {
            try
            {
                return Data.Master?.AIEmoteFileNameList?.GetFileName(emoteId);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void OpenStoryAiDialog()
        {
            if (_storyAiChoices == null || _storyAiChoices.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("没有可用的剧情 AI 数据（master 的 story_ai_setting 为空）。", "沒有可用的劇情 AI 資料（master 的 story_ai_setting 為空）。"));
                return;
            }

            OpenListDialog(
                CnTextOverrides.Ui("选择剧情AI预设", "選擇劇情AI預設"),
                _storyAiChoices.Select(choice => choice.Label).ToList(),
                _storyAiIndex < 0 ? 0 : _storyAiIndex,
                SelectStoryAi);
        }

        private void SelectStoryAi(int index)
        {
            if (_storyAiChoices == null || _storyAiChoices.Count == 0)
            {
                return;
            }

            _storyAiIndex = Mathf.Clamp(index, 0, _storyAiChoices.Count - 1);
            // 剧情对战的官方生命上限就是 20；选剧情 AI 时把它拉回默认值
            // （之前会残留上一个职业预设的生命上限，比如 30/40）。
            if (StoryAiSelected && _maxLife != 20)
            {
                _maxLife = 20;
                UpdateLifeSlider();
            }
            UpdateStoryAiControls();
            ClearValidation();
        }

        /// <summary>是否真的启用了剧情 AI（列表第 0 项是固定的「无」）。</summary>
        private bool StoryAiSelected =>
            _storyAiIndex > 0 && _storyAiChoices != null && _storyAiIndex < _storyAiChoices.Count;

        private StoryAiChoice SelectedStoryAi => StoryAiSelected ? _storyAiChoices[_storyAiIndex] : null;

        /// <summary>
        /// 动了自定义的任意一项就退回「无」——剧情 AI 与自定义 AI 互斥。
        /// </summary>
        private void ClearStoryAiSelection(bool updateControls = true)
        {
            _storyAiIndex = 0;
            if (updateControls)
            {
                UpdateStoryAiControls();
            }
        }

        private void UpdateStoryAiControls()
        {
            // Initialize 里 SelectDeck 会在 BuildNativeUi 之前跑，那时按钮还不存在。
            if (!_uiReady)
            {
                return;
            }

            StoryAiChoice choice = _storyAiChoices != null &&
                                   _storyAiIndex >= 0 &&
                                   _storyAiIndex < _storyAiChoices.Count
                ? _storyAiChoices[_storyAiIndex]
                : null;
            bool story = StoryAiSelected;

            if (_storyAiButton != null)
            {
                SetNativeButtonText(_storyAiButton, choice == null ? CnTextOverrides.Ui("无（自定义对方AI数据）", "無（自訂對方AI數據）") : choice.Label);
                SetButtonSelected(_storyAiButton, story);
            }

            // 剧情 AI 接管了敌方主战者 / 职业 / 卡组 / AI 数据 / 逻辑等级，所以这些自定义项
            // 全部变暗；LLM AI 也会去抢对手的出牌决策，同样算冲突。
            // 「谁是先攻」同理：先攻交给剧情（该章有剧情特殊设置就按它、没有则默认随机），
            // 玩家再选也没有意义，所以标签与三个按钮整行一起压暗。
            bool customEnabled = !story;
            foreach (UIButton button in new[]
                     {
                         _deckButton, _presetButton,
                         _deckCsvButton, _styleCsvButton, _emoteCsvButton,
                         _llmAIButton,
                         _playerFirstButton, _randomFirstButton, _enemyFirstButton
                     })
            {
                SetButtonEnabled(button, customEnabled);
            }

            if (_firstTurnLabel != null)
            {
                UIManager.SetObjectToGrey(_firstTurnLabel.gameObject, !customEnabled);
            }

            foreach (UIButton button in _classButtons)
            {
                SetButtonEnabled(button, customEnabled);
            }

            foreach (UIButton button in _logicButtons)
            {
                SetButtonEnabled(button, customEnabled);
            }

            // 主战者栏（含左右翻页）也一并变暗。
            if (_leaderStripRoot != null)
            {
                UIManager.SetObjectToGrey(_leaderStripRoot, !customEnabled);
            }

            // 左右翻页按钮不在 _leaderStripRoot 里（是单独克隆出来的），所以
            // 光靠上面那行变暗盖不到它们，得单独灰掉。
            SetLeaderPageButtonEnabled(_leaderPreviousButton, customEnabled);
            SetLeaderPageButtonEnabled(_leaderNextButton, customEnabled);
        }

        /// <summary>
        /// 主战者左右翻页按钮没有走 ItemButton 那套，<c>isEnabled</c> 只拦点击不改变外观，
        /// 这里额外把它整块变灰。
        /// </summary>
        private static void SetLeaderPageButtonEnabled(UIButton button, bool enabled)
        {
            if (button == null)
            {
                return;
            }

            button.isEnabled = enabled;
            UIManager.SetObjectToGrey(button.gameObject, !enabled);
        }

        private static void SetButtonEnabled(UIButton button, bool enabled)
        {
            if (button == null)
            {
                return;
            }

            button.isEnabled = enabled;
            UIManager.SetObjectToGrey(button.gameObject, !enabled);
        }

        private static string GetChoiceLabel(List<CsvChoice> choices, int index)
        {
            return choices != null && choices.Count > 0
                ? choices[Mathf.Clamp(index, 0, choices.Count - 1)].Label
                : CnTextOverrides.Ui("无可用选项", "無可用選項");
        }

        private static void SetNativeButtonText(UIButton button, string text)
        {
            ItemButton item = button == null ? null : button.GetComponentInParent<ItemButton>();
            if (item != null)
            {
                item.SetValue(text);
            }
        }

        private string GetDeckChoiceLabel(AIManager.CustomPracticeDeckChoice choice)
        {
            DeckData deck = choice.Deck;
            string name = string.IsNullOrEmpty(deck.GetDeckName()) ? CnTextOverrides.Ui("未命名卡组", "未命名卡組") : deck.GetDeckName();
            string className = GameMgr.GetIns().GetDataMgr().GetClanNameByKey(choice.EnemyClassId);
            return $"{name}  [{className} / {deck.GetCardIdList().Count}{CnTextOverrides.Ui("张", "張")}]";
        }

        private void UpdateClassButtons()
        {
            for (int i = 0; i < _classButtons.Count; i++)
            {
                SetButtonSelected(_classButtons[i], i + 1 == _classId);
            }
        }

        private void UpdateLogicButtons()
        {
            for (int i = 0; i < _logicButtons.Count; i++)
            {
                SetButtonSelected(_logicButtons[i], i == _logicLevel);
            }
        }

        private void OnLifeSliderChanged()
        {
            if (_updatingLifeSlider)
            {
                return;
            }

            _maxLife = Mathf.Clamp(Mathf.RoundToInt(1f + _lifeSlider.GetValue() * 99f), 1, 100);
            UpdateLifeValueLabel();
        }

        private void UpdateLifeSlider()
        {
            if (_lifeSlider == null)
            {
                return;
            }

            _updatingLifeSlider = true;
            _lifeSlider.SetValue((_maxLife - 1f) / 99f);
            _updatingLifeSlider = false;
            UpdateLifeValueLabel();
        }

        private void UpdateLifeValueLabel()
        {
            if (_lifeSlider != null && _lifeSlider.m_valueLabel != null)
            {
                _lifeSlider.m_valueLabel.text = _maxLife.ToString();
            }
        }

        private void BeginRebuildLeaderButtons()
        {
            int version = ++_leaderBuildVersion;
            DestroyLeaderButtons();
            ReleaseLeaderResources();
            UpdateLeaderPage();

            if (_leaders == null || _leaders.Count == 0)
            {
                return;
            }

            List<string> paths = _leaders
                .Select(leader => Toolbox.ResourcesManager.GetAssetTypePath(
                    leader.skin_id.ToString(),
                    ResourcesManager.AssetLoadPathType.ClassCharaButton,
                    false))
                .Distinct()
                .ToList();
            StartCoroutine(LoadLeaderButtons(paths, version));
        }

        private IEnumerator LoadLeaderButtons(List<string> paths, int version)
        {
            yield return StartCoroutine(Toolbox.ResourcesManager.LoadAssetGroupAsync(paths, null, true));

            if (_isDestroyed || version != _leaderBuildVersion)
            {
                Toolbox.ResourcesManager.RemoveAssetGroup(paths);
                yield break;
            }

            _loadedLeaderPaths = paths;
            for (int i = 0; i < _leaders.Count; i++)
            {
                ClassCharacterMasterData leader = _leaders[i];
                GameObject buttonObject = NGUITools.AddChild(
                    _leaderStripRoot,
                    _skinDialogTemplate._skinButtonItemOriginal);
                buttonObject.name = "Leader_" + leader.skin_id;
                buttonObject.transform.localScale = new Vector3(0.52f, 0.52f, 1f);
                int leaderIndex = i;
                SelectRandomSkinButton button = buttonObject.GetComponent<SelectRandomSkinButton>();
                button.Initialize(
                    leader.skin_id,
                    i == _leaderIndex,
                    (skinId, status) => SelectLeader(leaderIndex),
                    obj => { },
                    (obj, direction) => { });
                _leaderButtons.Add(button);
            }

            UpdateLeaderPage();
        }

        private void SelectLeader(int index)
        {
            _leaderIndex = Mathf.Clamp(index, 0, _leaders.Count - 1);
            _leaderPageIndex = _leaderIndex / LeadersPerPage;
            UpdateLeaderPage();
            ClearValidation();
        }

        private void ShowPreviousLeaderPage()
        {
            _leaderPageIndex = Mathf.Max(0, _leaderPageIndex - 1);
            UpdateLeaderPage();
        }

        private void ShowNextLeaderPage()
        {
            int pageCount = GetLeaderPageCount();
            _leaderPageIndex = Mathf.Min(pageCount - 1, _leaderPageIndex + 1);
            UpdateLeaderPage();
        }

        private void UpdateLeaderPage()
        {
            int pageCount = GetLeaderPageCount();
            _leaderPageIndex = Mathf.Clamp(_leaderPageIndex, 0, Mathf.Max(0, pageCount - 1));
            int firstIndex = _leaderPageIndex * LeadersPerPage;
            int lastIndex = Mathf.Min(firstIndex + LeadersPerPage, _leaderButtons.Count);
            int visibleCount = lastIndex - firstIndex;

            for (int i = 0; i < _leaderButtons.Count; i++)
            {
                bool visible = i >= firstIndex && i < lastIndex;
                SelectRandomSkinButton button = _leaderButtons[i];
                button.gameObject.SetActive(visible);
                button.SetSelectStatus(i == _leaderIndex);
                if (visible)
                {
                    int visibleIndex = i - firstIndex;
                    float x = (visibleIndex - (visibleCount - 1) * 0.5f) * 86f;
                    button.transform.localPosition = new Vector3(x, 0f, 0f);
                }
            }

            bool hasMultiplePages = pageCount > 1;
            if (_leaderPreviousButton != null)
            {
                _leaderPreviousButton.gameObject.SetActive(hasMultiplePages && _leaderPageIndex > 0);
            }
            if (_leaderNextButton != null)
            {
                _leaderNextButton.gameObject.SetActive(hasMultiplePages && _leaderPageIndex < pageCount - 1);
            }
            if (_leaderPageLabel != null)
            {
                _leaderPageLabel.text = hasMultiplePages ? $"{_leaderPageIndex + 1} / {pageCount}" : string.Empty;
            }
            if (_leaderNameLabel != null)
            {
                _leaderNameLabel.text = _leaders != null && _leaders.Count > 0
                    ? _leaders[Mathf.Clamp(_leaderIndex, 0, _leaders.Count - 1)].chara_name
                    : CnTextOverrides.Ui("没有可用主战者", "沒有可用主戰者");
            }
        }

        private int GetLeaderPageCount()
        {
            return Mathf.Max(1, Mathf.CeilToInt((_leaders?.Count ?? 0) / (float)LeadersPerPage));
        }

        private void DestroyLeaderButtons()
        {
            foreach (SelectRandomSkinButton button in _leaderButtons)
            {
                if (button != null)
                {
                    button.gameObject.SetActive(false);
                    Destroy(button.gameObject);
                }
            }
            _leaderButtons.Clear();
        }

        private void ReleaseLeaderResources()
        {
            if (_loadedLeaderPaths.Count == 0)
            {
                return;
            }

            // 这一组头像正是 AIManager 预热时加载的那一组，卸掉的话下次开窗（或切回这个职业）
            // 又要重新读盘，玩家感觉就是「斗蛐蛐还是卡」。所以交给 AIManager 判断：
            // 预热过的常驻不卸，只有它没预热到的路径才真的放掉。
            AIManager.ReleaseLeaderButtonAssets(_loadedLeaderPaths);
            _loadedLeaderPaths.Clear();
        }

        private void StartBattle()
        {
            if (_dualAi)
            {
                // 「AI斗蛐蛐」：两侧配置分别生效，走独立组装。
                StartDualAiBattle();
                return;
            }

            if (_isStarting)
            {
                return;
            }
            if (_leaders == null || _leaders.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("所选职业没有可用主战者。", "所選職業沒有可用主戰者。"));
                return;
            }
            if (_presets == null || _presets.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("所选职业没有可用的官方 AI 预设。", "所選職業沒有可用的官方 AI 預設。"));
                return;
            }
            if (_enableLLMAI && !LLMAITurnController.IsAvailable(out string llmReason))
            {
                ShowValidation("LLM AI unavailable: " + llmReason + ". Configure [LLMAI] and restart the game.");
                return;
            }

            _isStarting = true;
            _dialog.IsButton1Enabled = false;
            StoryAiChoice storyAi = SelectedStoryAi;

            // 先攻档位：自定义对手页可配（我方 / 随机 / 对方）。剧情 AI 接管时选择器已经压暗，
            // 这里固定按「随机」交给会话——该章有剧情特殊设置时由 AIManager 以剧情为准，
            // 没有则随机（见 AIManager.SetupBattlePlayersEvent 的 postfix）。
            int firstChoice = storyAi != null ? 1 : _firstChoice;

            var settings = new AIManager.CustomPracticeSettings
            {
                Deck = _decks[_deckIndex].Deck,
                PlayerDeck = _playerDecks != null && _playerDecks.Count > 0
                    ? _playerDecks[Mathf.Clamp(_playerDeckIndex, 0, _playerDecks.Count - 1)].Deck
                    : null,
                EnemyClassId = storyAi != null && storyAi.EnemyClassId > 0 ? storyAi.EnemyClassId : _classId,
                PlayerClassId = _playerClassId,
                Leader = _leaders[_leaderIndex],
                // 剧情 AI 连敌方主战者一起接管。
                EnemyCharaId = storyAi?.EnemyCharaId ?? 0,
                EnemyDeckCardIds = storyAi?.DeckCardIds,
                StoryAiId = storyAi?.Setting?.EnemyAiId ?? 0,
                AIPreset = _presets[_presetIndex].Setting,
                // 我方 AI 已删除，这项恒为 null（AIManager 里只有 EnablePlayerAI 为真时才用它）。
                PlayerAIPreset = null,
                // 剧情 AI 优先：直接用官方那一套 CSV 和逻辑等级接管对手 AI。
                LocalDeckCsvPath = storyAi?.DeckCsvPath ?? GetSelectedPath(_deckCsvChoices, _deckCsvIndex),
                LocalStyleCsvPath = storyAi?.StyleCsvPath ?? GetSelectedPath(_styleCsvChoices, _styleCsvIndex),
                // 剧情 AI 接管的侧不再传剧情 emote CSV：主战者台词由章节表情表（SetXxxEmotionId）
                // 承担，两份叠加会让同一句台词播两遍（实测踩过）；AI 出牌表情回落官方预设默认。
                LocalEmoteCsvPath = GetSelectedPath(_emoteCsvChoices, _emoteCsvIndex),
                LogicLevel = storyAi != null ? storyAi.Setting.LogicLevel : _logicLevel,
                MaxLife = _maxLife,
                EnableLLMAI = _enableLLMAI,
                // 先攻：档位换算成"这一局掷出来的结果"（「随机」每次开局都重掷）。
                PlayerFirstTurn = FirstTurnValue(firstChoice),
                // 档位一并带上：`PlayerFirstTurn` 只是"这一局掷出来的结果"，档位才是「随机」这个选择本身。
                // 「再次挑战」复用会话快照时，靠档位在每局开局重掷（AIManager.SetupBattlePlayersEvent 的 postfix）。
                PlayerFirstTurnChoice = firstChoice,
                // 「斗蛐蛐」：我方也交给 AI（用我方职业对应的官方预设 / 本地 CSV）。
                // 普通「自定义对手」仍然只配置对手 AI。
                EnablePlayerAI = _dualAi,
                PlayerAIUseLocalCsv = false,
                LocalPlayerDeckCsvPath = null,
                LocalPlayerStyleCsvPath = null,
                LocalPlayerEmoteCsvPath = null,
                // 我方卡组的赛制：战斗规则（血量 / 先攻进化点）只应用在我方侧。
                // 「当前玩家卡组」选项没有自己的编号（内容是主页面装备的卡组），
                // 按卡牌内容匹配本地文件继承赛制，否则永远是无限制。
                PlayerDeckFormatId = _playerDecks != null && _playerDecks.Count > 0
                    ? ResolvePlayerDeckFormatId(
                        _playerDecks[Mathf.Clamp(_playerDeckIndex, 0, _playerDecks.Count - 1)])
                    : null
            };

            if (_dualAi)
            {
            }

            if (storyAi != null)
            {
            }

            _dialog.CloseSoon();
            AIManager.StartCustomPractice(_page, settings);
        }

        /// <summary>校验提示的版本号：每次新消息/清除都 +1，用来让过期的自动消失协程失效。</summary>
        private int _validationSeq;

        /// <param name="autoHideSeconds">大于 0 时，显示这么多秒后自动消失（期间被新消息顶掉或清除则不重复动作）。</param>
        private void ShowValidation(string message, float autoHideSeconds = 0f)
        {
            if (_validationLabel != null)
            {
                _validationLabel.text = message;
            }
            // 报错栏已经移到页面最上方，不再需要清空主战者名字来给它让位。

            if (autoHideSeconds > 0f)
            {
                int seq = ++_validationSeq;
                StartCoroutine(HideValidationAfter(seq, autoHideSeconds, message));
            }
        }

        private IEnumerator HideValidationAfter(int seq, float seconds, string message)
        {
            yield return new WaitForSeconds(seconds);
            if (_validationSeq == seq && _validationLabel != null &&
                string.Equals(_validationLabel.text, message, StringComparison.Ordinal))
            {
                _validationLabel.text = string.Empty;
            }
        }

        private void ClearValidation()
        {
            _validationSeq++;
            if (_validationLabel != null)
            {
                _validationLabel.text = string.Empty;
            }
            UpdateLeaderPage();
        }

        private static string GetDeckFileName(PracticeAISettingData setting)
        {
            try
            {
                return Data.Master.AIDeckFileNameList.GetFileName(setting.DeckId);
            }
            catch
            {
                return $"Deck ID {setting.DeckId}";
            }
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            _leaderBuildVersion++;
            DestroyLeaderButtons();
            ReleaseLeaderResources();
            foreach (AiSideState side in new[] { _playerSide, _enemySide })
            {
                side.LeaderBuildVersion++;
                DestroyDualLeaderButtons(side);
                ReleaseDualLeaderResources(side);
            }
        }

        // ================================================================ 「AI斗蛐蛐」（dualAi = true）
        // 两页同构系统。与上面的自定义对手（原版单页）完全独立：数据收在 AiSideState，
        // 方法全部带 Dual 前缀；共用的只有底层工厂（CreateLabel / CreateNativeButton /
        // CloneLeaderPageButton，经 _uiParent 挂到对应页）与剧情 AI 数据载入。

        /// <summary>初始化一侧的数据（选卡组 → 连带选职业 → 重建主战者/预设列表）。</summary>
        private void BuildDualAiSideData(AiSideState side, List<AIManager.CustomPracticeDeckChoice> decks)
        {
            side.Decks = decks ?? new List<AIManager.CustomPracticeDeckChoice>();
            if (side.Decks.Count > 0)
            {
                SelectDualDeck(side, 0, refreshControls: false);
            }
            else
            {
                SelectDualClass(side, GameMgr.GetIns().GetDataMgr().GetPlayerClassId(), refreshControls: false);
            }
        }

        private void BuildDualAiUi()
        {
            _dialog.SetSize(DialogBase.Size.XL);
            _dialog.SetTitleLabel(CnTextOverrides.Ui("AI斗蛐蛐", "AI鬥蛐蛐"));
            _dialog.SetButtonLayout(DialogBase.ButtonLayout.BlueBtn_CancelBtn);
            _dialog.SetButtonText(CnTextOverrides.Ui("开始对战", "開始對戰"), "取消");
            _dialog.SetButtonDelegate(StartBattle);
            _dialog.isNotCloseWindowButton1 = true;
            _dialog.DetailMsg.gameObject.SetActive(false);

            _contentRoot = new GameObject("CustomPracticeNativeContent");
            _contentRoot.layer = _dialog.gameObject.layer;
            _contentRoot.transform.localScale = new Vector3(0.80f, 0.80f, 1f);

            _settingTemplate = UIManager.GetInstance().OptionSettingPrefab;
            if (_settingTemplate == null)
            {
                throw new InvalidOperationException("OptionSettingPrefab is unavailable.");
            }

            GameObject skinDialogPrefab = Resources.Load<GameObject>("UI/layoutParts/Dialog/SelectRandomSkinDialog");
            if (skinDialogPrefab == null)
            {
                throw new InvalidOperationException("SelectRandomSkinDialog resource is unavailable.");
            }

            _skinDialogTemplate = skinDialogPrefab.GetComponent<SelectRandomSkinDialog>();
            if (_skinDialogTemplate == null)
            {
                throw new InvalidOperationException("SelectRandomSkinDialog component is unavailable.");
            }

            _activeSide = _playerSide;
            _playerSide.SideName = "我方";
            _enemySide.SideName = "对方";
            BuildDualAiPage(_playerSide);
            BuildDualAiPage(_enemySide);

            // 共用件：校验提示 + 敌我切换按钮。
            // 参考卡组编辑页「卡牌去重 / 关闭去重」：两个按钮常显并排（左我方、右敌方，各占一半宽），
            // 当前页对应的一侧用选中精灵点亮，按另一个就切页。
            _uiParent = _contentRoot;
            _validationLabel = CreateLabel(string.Empty, new Vector3(0f, 260f, 0f), 900, 26, 14, NGUIText.Alignment.Center);
            _validationLabel.color = new Color(1f, 0.72f, 0.72f, 1f);
            _showPlayerButton = CreateNativeButton(
                "我方 AI",
                new Vector3(-315f, 190f, 0f),
                150,
                38,
                () => ShowDualPage(_playerSide));
            _showEnemyPageButton = CreateNativeButton(
                "对方 AI",
                new Vector3(-165f, 190f, 0f),
                150,
                38,
                () => ShowDualPage(_enemySide));

            _dialog.SetObj(_contentRoot, Vector3.zero);
            _contentRoot.transform.localScale = new Vector3(0.80f, 0.80f, 1f);

            // 顶部原生的标题横线同样隐藏（与自定义对手页一致；每页区块标题自带横线，
            // 顶部再留一条就多了一道）。
            HideTitleLine();
            HideCloseButton();

            _uiReady = true;

            ShowDualPage(_playerSide);
            LoadStoryAiChoices();
            UpdateDualStoryAiControls();
            DeduplicateTitleLabel();
        }

        private void ShowDualPage(AiSideState side)
        {
            _activeSide = side;
            foreach (GameObject widget in _playerSide.PageWidgets)
            {
                if (widget != null)
                {
                    widget.SetActive(side == _playerSide);
                }
            }

            foreach (GameObject widget in _enemySide.PageWidgets)
            {
                if (widget != null)
                {
                    widget.SetActive(side == _enemySide);
                }
            }

            // 第 1 页显示「对方 AI」按钮，第 2 页显示「我方 AI」按钮。
            // 「卡牌去重 / 关闭去重」式高亮：两个按钮常显，当前页一侧亮（选中精灵）、另一侧普通。
            SetButtonSelected(_showPlayerButton, side == _playerSide);
            SetButtonSelected(_showEnemyPageButton, side == _enemySide);
        }

        /// <summary>构建一侧的整页控件。两页长得一模一样，唯一差别是数据源（side）。
        /// 控件全部直接挂 _contentRoot（原版同款，渲染才有保障），登记进 PageWidgets 供切页显隐。
        /// 布局（行位沿用自定义对手页）：
        ///   左列 = 翻页切换 / 先攻 / 剧情AI / LLM AI / 生命上限 / 皮肤职业（两行，下沉一行对齐刷新CSV）；
        ///   右列 = 卡组 / 官方预设AI / AI 逻辑 / 卡组·风格·表情 CSV / 刷新 CSV。</summary>
        private void BuildDualAiPage(AiSideState side)
        {
            _uiParent = _contentRoot;
            List<GameObject> widgets = side.PageWidgets;

            // ---- 左列 ----
            // LLM 按钮：尺寸/样式照自定义对手页（190×34），位置从该页的右端对齐改为左端对齐
            //（左列 300 宽按钮的左端 -390）。
            // LLM：尺寸/样式照自定义对手页（190×34）；放在切换按钮下方三行（原剧情AI行），
            // 左端与剧情AI按钮的左沿（-390）对齐。
            side.LlmButton = CreateNativeButton(
                string.Empty,
                new Vector3(-295f, 48f, 0f),
                190,
                34,
                ToggleDualLLMAI);
            widgets.Add(side.LlmButton.gameObject);

            // 「谁是先攻」：与自定义对手页同一套三档（我方 / 随机 / 对方），位置在「剧情AI」上面一行
            // （与右列「卡组」同行）。先后攻是**整场一个值**，所以两页各放一份、绑同一个档位，
            // 点任一侧的三档都会同步到另一侧（与「生命上限」滑块同款做法）。
            // 「随机」不是一次性的：档位会随会话快照带进对局，开局时每局重掷（见 AIManager 的
            // SetupBattlePlayersEvent postfix），所以「再次挑战」不会沿用上一局的结果。
            UILabel firstLabel = CreateLabel(CnTextOverrides.Ui("谁是先攻？", "誰是先攻？"), new Vector3(-480f, 140f, 0f), 110, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(firstLabel.gameObject);
            side.FirstLabel = firstLabel;
            side.FirstButtons = new UIButton[3];
            string[] firstLabels = { "我方", CnTextOverrides.Ui("随机", "隨機"), "对方" };
            for (int i = 0; i < firstLabels.Length; i++)
            {
                int firstChoice = i;
                UIButton firstButton = CreateNativeButton(
                    firstLabels[i],
                    new Vector3(-340f + i * 100f, 140f, 0f),
                    100,
                    38,
                    () => SetDualFirstChoice(firstChoice));
                side.FirstButtons[i] = firstButton;
                widgets.Add(firstButton.gameObject);
            }

            UILabel storyLabel = CreateLabel("剧情AI", new Vector3(-480f, 96f, 0f), 110, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(storyLabel.gameObject);
            side.StoryAiButton = CreateNativeButton(
                string.Empty,
                new Vector3(-240f, 96f, 0f),
                300,
                38,
                () => OpenDualStoryAiDialog(side));
            widgets.Add(side.StoryAiButton.gameObject);

            // 生命上限是全局值；两页各放一份滑块、绑同一个数，拖任一侧都会同步到另一侧。
            side.LifeSlider = NGUITools.AddChild(_uiParent, _settingTemplate.m_itemSlider).GetComponent<ItemSlider>();
            side.LifeSlider.name = "MaxLifeSlider_" + side.SideName;
            side.LifeSlider.transform.localPosition = new Vector3(-270f, 2f, 0f);
            side.LifeSlider.transform.localScale = new Vector3(ColumnScale, ColumnScale, 1f);
            side.LifeSlider.SetTitleLabel("生命上限");
            side.LifeSlider.SetActive_SeparatorLine(false);
            side.LifeSlider.m_slider.numberOfSteps = 100;
            side.LifeSlider.AddChangeCallback(() => OnDualLifeSliderChanged(side));
            CenterSliderTitle(side.LifeSlider, -480f);
            widgets.Add(side.LifeSlider.gameObject);

            // 皮肤职业：标签 + 8 个按钮 4×2 两行。整块下沉一行，使第二行与右列「刷新 CSV」同水平。
            UILabel classLabel = CreateLabel(CnTextOverrides.Ui("皮肤职业", "皮膚職業"), new Vector3(-480f, -50f, 0f), 115, 32, 18, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(classLabel.gameObject);
            CreateDualClassButtons(side);

            // ---- 右列（顺序沿用自定义对手页；整体比左列错开一行）----
            UILabel deckLabel = CreateLabel(CnTextOverrides.Ui("卡组", "卡組"), new Vector3(92f, 142f, 0f), 95, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(deckLabel.gameObject);
            side.DeckButton = CreateNativeButton(
                string.Empty,
                new Vector3(335f, 142f, 0f),
                300,
                38,
                () => OpenDualDeckDialog(side));
            widgets.Add(side.DeckButton.gameObject);

            UILabel presetLabel = CreateLabel(CnTextOverrides.Ui("官方预设AI", "官方預設AI"), new Vector3(92f, 96f, 0f), 160, 34, 18, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(presetLabel.gameObject);
            side.PresetButton = CreateNativeButton(
                string.Empty,
                new Vector3(335f, 96f, 0f),
                300,
                38,
                () => OpenDualPresetDialog(side));
            widgets.Add(side.PresetButton.gameObject);

            UILabel logicLabel = CreateLabel(CnTextOverrides.Ui("AI 逻辑", "AI 邏輯"), new Vector3(92f, 52f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(logicLabel.gameObject);
            CreateDualLogicButtons(side);

            UILabel deckCsvLabel = CreateLabel("卡组 CSV", new Vector3(92f, 8f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(deckCsvLabel.gameObject);
            side.DeckCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, 8f, 0f),
                190,
                38,
                () => OpenDualCsvDialog(side, CnTextOverrides.Ui("选择卡组 CSV", "選擇卡組 CSV"), _deckCsvChoices, side.DeckCsvIndex, index => side.DeckCsvIndex = index));
            widgets.Add(side.DeckCsvButton.gameObject);

            UILabel styleCsvLabel = CreateLabel(CnTextOverrides.Ui("风格 CSV", "風格 CSV"), new Vector3(92f, -36f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(styleCsvLabel.gameObject);
            side.StyleCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, -36f, 0f),
                190,
                38,
                () => OpenDualCsvDialog(side, CnTextOverrides.Ui("选择风格 CSV", "選擇風格 CSV"), _styleCsvChoices, side.StyleCsvIndex, index => side.StyleCsvIndex = index));
            widgets.Add(side.StyleCsvButton.gameObject);

            UILabel emoteCsvLabel = CreateLabel("表情 CSV", new Vector3(92f, -80f, 0f), 130, 32, 17, NGUIText.Alignment.Left, centerInBox: true);
            widgets.Add(emoteCsvLabel.gameObject);
            side.EmoteCsvButton = CreateNativeButton(
                string.Empty,
                new Vector3(310f, -80f, 0f),
                190,
                38,
                () => OpenDualCsvDialog(side, CnTextOverrides.Ui("选择表情 CSV", "選擇表情 CSV"), _emoteCsvChoices, side.EmoteCsvIndex, index => side.EmoteCsvIndex = index));
            widgets.Add(side.EmoteCsvButton.gameObject);

            // 刷新 CSV 不单独占行：放在最后一行（表情 CSV）的右侧。
            UIButton refreshCsvButton = CreateNativeButton(CnTextOverrides.Ui("刷新 CSV", "重新整理 CSV"), new Vector3(425f, -124f, 0f), 120, 32, RefreshDualCsvChoicesAndControls);
            widgets.Add(refreshCsvButton.gameObject);

            // ---- 皮肤区块标题（照自定义对手页「对手皮肤」的样式与位置，随页切换文案）----
            string skinTitleText = side == _playerSide ? CnTextOverrides.Ui("我方皮肤", "我方皮膚") : CnTextOverrides.Ui("对方皮肤", "對方皮膚");
            UILabel skinTitle = CreateSectionHeader(skinTitleText, new Vector3(-500f, -174f, 0f), 1000);
            widgets.Add(skinTitle.gameObject);
            Transform skinTitleLine = _uiParent.transform.Find(skinTitleText + "Line");
            if (skinTitleLine != null)
            {
                widgets.Add(skinTitleLine.gameObject);
            }

            // ---- 底部：主战者皮肤列表 ----
            side.LeaderStripRoot = new GameObject("LeaderStrip_" + side.SideName);
            side.LeaderStripRoot.transform.parent = _uiParent.transform;
            side.LeaderStripRoot.transform.localPosition = new Vector3(0f, -222f, 0f);
            side.LeaderStripRoot.transform.localScale = Vector3.one;
            side.LeaderStripRoot.layer = _contentRoot.layer;
            widgets.Add(side.LeaderStripRoot);

            side.LeaderPreviousButton = CloneLeaderPageButton(
                _skinDialogTemplate._btnNextPage,
                new Vector3(-485f, -232f, 0f),
                true,
                () => ShowPreviousDualLeaderPage(side));
            widgets.Add(side.LeaderPreviousButton.gameObject);
            side.LeaderNextButton = CloneLeaderPageButton(
                _skinDialogTemplate._btnNextPage,
                new Vector3(485f, -232f, 0f),
                false,
                () => ShowNextDualLeaderPage(side));
            widgets.Add(side.LeaderNextButton.gameObject);

            side.LeaderNameLabel = CreateLabel(string.Empty, new Vector3(0f, -268f, 0f), 520, 26, 15, NGUIText.Alignment.Center);
            widgets.Add(side.LeaderNameLabel.gameObject);
            side.LeaderPageLabel = CreateLabel(string.Empty, new Vector3(445f, -174f, 0f), 100, 26, 14, NGUIText.Alignment.Right);
            widgets.Add(side.LeaderPageLabel.gameObject);
        }

        private void CreateDualClassButtons(AiSideState side)
        {
            string[] names = Enumerable.Range(1, 8)
                .Select(id => GameMgr.GetIns().GetDataMgr().GetClanNameByKey(id))
                .ToArray();

            for (int i = 0; i < names.Length; i++)
            {
                int classId = i + 1;
                float x = -350f + i % 4 * 100f;
                float y = -50f - i / 4 * 42f;
                UIButton button = CreateNativeButton(
                    names[i],
                    new Vector3(x, y, 0f),
                    96,
                    36,
                    () => SelectDualClass(side, classId));
                side.ClassButtons.Add(button);
                side.PageWidgets.Add(button.gameObject);
            }
        }

        private void CreateDualLogicButtons(AiSideState side)
        {
            string[] labels = { "弱", "中", CnTextOverrides.Ui("强", "強") };
            for (int i = 0; i < labels.Length; i++)
            {
                int logicLevel = i;
                UIButton button = CreateNativeButton(
                    labels[i],
                    new Vector3(245f + i * 65f, 52f, 0f),
                    60,
                    36,
                    () =>
                    {
                        side.LogicLevel = logicLevel;
                        ClearDualStoryAiSelection(side);
                        UpdateDualLogicButtons(side);
                    });
                side.LogicButtons.Add(button);
                side.PageWidgets.Add(button.gameObject);
            }
        }

        // ---- 选择：卡组 / 职业 / 预设 ----

        private void SelectDualDeck(AiSideState side, int index, bool refreshControls = true)
        {
            if (side.Decks.Count == 0)
            {
                return;
            }

            side.DeckIndex = Mathf.Clamp(index, 0, side.Decks.Count - 1);
            ClearDualStoryAiSelection(side);
            AIManager.CustomPracticeDeckChoice choice = side.Decks[side.DeckIndex];
            SelectDualClass(side, choice.EnemyClassId, refreshControls);
            if (choice.OriginalAIPreset != null)
            {
                int presetIndex = FindPresetIndex(side.Presets, choice.OriginalAIPreset);
                if (presetIndex >= 0)
                {
                    side.PresetIndex = presetIndex;
                    ApplyDualPresetDefaults(side, side.Presets[presetIndex].Setting);
                }
            }

            UpdateDualDeckButton(side);
        }

        private void SelectDualClass(AiSideState side, int classId, bool refreshControls = true)
        {
            side.ClassId = Mathf.Clamp(classId, 1, 8);
            RebuildDualLeaders(side);
            RebuildDualPresets(side);
            ClearValidation();

            if (refreshControls && _contentRoot != null)
            {
                RefreshDualClassDependentControls(side);
                BeginRebuildDualLeaderButtons(side);
            }
        }

        private void RebuildDualLeaders(AiSideState side)
        {
            DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
            side.Leaders = Data.Master.ClassCharacterList
                .Where(leader => leader.is_usable && leader.IsAcquired && leader.class_id == side.ClassId)
                .OrderBy(leader => leader.skin_id)
                .ToList();

            ClassCharacterMasterData currentLeader = dataMgr.GetCharaPrmByClassId(side.ClassId, true);
            if (side.Leaders.Count == 0 && currentLeader != null)
            {
                side.Leaders.Add(currentLeader);
            }

            int currentLeaderIndex = currentLeader == null
                ? -1
                : side.Leaders.FindIndex(leader => leader.chara_id == currentLeader.chara_id);
            if (currentLeaderIndex > 0)
            {
                ClassCharacterMasterData selectedLeader = side.Leaders[currentLeaderIndex];
                side.Leaders.RemoveAt(currentLeaderIndex);
                side.Leaders.Insert(0, selectedLeader);
            }

            side.LeaderIndex = 0;
            side.LeaderPageIndex = 0;
        }

        private void RebuildDualPresets(AiSideState side)
        {
            List<PracticeAISettingData> settings = Data.Master.PracticeAISettingList?
                .GetSettingDataTable()?
                .Where(setting => setting.ClassId == side.ClassId)
                .OrderBy(setting => setting.Difficulty)
                .ToList() ?? new List<PracticeAISettingData>();

            side.Presets = settings.Select((setting, index) => new AIPresetChoice
            {
                Setting = setting,
                Label = BuildPresetLabel(setting, index)
            }).ToList();

            side.PresetIndex = settings.FindIndex(setting => setting.Difficulty == 1);
            if (side.PresetIndex < 0)
            {
                side.PresetIndex = 0;
            }

            if (side.Presets.Count > 0)
            {
                ApplyDualPresetDefaults(side, side.Presets[side.PresetIndex].Setting);
            }
        }

        private void SelectDualPreset(AiSideState side, int index)
        {
            if (side.Presets == null || side.Presets.Count == 0)
            {
                return;
            }

            side.PresetIndex = Mathf.Clamp(index, 0, side.Presets.Count - 1);
            ClearDualStoryAiSelection(side);
            ApplyDualPresetDefaults(side, side.Presets[side.PresetIndex].Setting);
            UpdateDualLogicButtons(side);
            UpdateDualAIPresetButton(side);
            ClearValidation();
        }

        /// <summary>预设里自带的逻辑等级落到该侧（生命上限是全局值，不再被预设联动）。</summary>
        private void ApplyDualPresetDefaults(AiSideState side, PracticeAISettingData preset)
        {
            side.LogicLevel = Mathf.Clamp(preset.LogicLevel, 0, 2);
        }

        private void OpenDualDeckDialog(AiSideState side)
        {
            if (side.Decks.Count == 0)
            {
                return;
            }

            var deckGroup = new DeckGroup(
                side.Decks.Select(choice => choice.Deck).ToList(),
                Format.Unlimited,
                DeckAttributeType.CustomDeck);
            DeckSelectUIDialog deckSelector = DeckSelectUIDialog.Create(
                $"選擇{side.SideName}{CnTextOverrides.Ui("卡组", "卡組")}",
                new DeckGroupListData(deckGroup),
                Format.Unlimited,
                DeckSelectUIDialog.eFormatChangeUIType.SingleFormat,
                false,
                (deckDialog, deck) => OnDualDeckSelected(side, deckDialog, deck),
                new DeckSelectUI.InitOptions
                {
                    PrimaryFirstDisplayDeck = side.Decks[side.DeckIndex].Deck,
                    // Original practice decks contain cards the local profile may not own,
                    // but they are valid training inputs and must remain selectable.
                    CanUseNonPossessionCard = true
                });
            RaiseDialogAbove(deckSelector.Dialog, _dialog);
        }

        private void OnDualDeckSelected(AiSideState side, DialogBase deckDialog, DeckData deck)
        {
            int index = side.Decks.FindIndex(choice =>
                ReferenceEquals(choice.Deck, deck) ||
                choice.Deck.GetDeckID() == deck.GetDeckID());
            if (index < 0)
            {
                return;
            }

            deckDialog.CloseSoon();
            SelectDualDeck(side, index);
            ClearValidation();
        }

        private void OpenDualPresetDialog(AiSideState side)
        {
            if (side.Presets == null || side.Presets.Count == 0)
            {
                return;
            }

            OpenListDialog(
                CnTextOverrides.Ui("选择官方 AI 预设", "選擇官方 AI 預設"),
                side.Presets.Select(choice => choice.Label).ToList(),
                side.PresetIndex,
                index => SelectDualPreset(side, index));
        }

        // ---- CSV ----

        private void RefreshDualCsvChoices()
        {
            string playerDeck = GetSelectedPath(_deckCsvChoices, _playerSide.DeckCsvIndex);
            string playerStyle = GetSelectedPath(_styleCsvChoices, _playerSide.StyleCsvIndex);
            string playerEmote = GetSelectedPath(_emoteCsvChoices, _playerSide.EmoteCsvIndex);
            string enemyDeck = GetSelectedPath(_deckCsvChoices, _enemySide.DeckCsvIndex);
            string enemyStyle = GetSelectedPath(_styleCsvChoices, _enemySide.StyleCsvIndex);
            string enemyEmote = GetSelectedPath(_emoteCsvChoices, _enemySide.EmoteCsvIndex);

            _deckCsvChoices = BuildCsvChoices(PathHelper.AIDeckPath);
            _styleCsvChoices = BuildCsvChoices(PathHelper.AIStylePath);
            _emoteCsvChoices = BuildCsvChoices(PathHelper.AIEmotePath);

            _playerSide.DeckCsvIndex = FindPathIndex(_deckCsvChoices, playerDeck);
            _playerSide.StyleCsvIndex = FindPathIndex(_styleCsvChoices, playerStyle);
            _playerSide.EmoteCsvIndex = FindPathIndex(_emoteCsvChoices, playerEmote);
            _enemySide.DeckCsvIndex = FindPathIndex(_deckCsvChoices, enemyDeck);
            _enemySide.StyleCsvIndex = FindPathIndex(_styleCsvChoices, enemyStyle);
            _enemySide.EmoteCsvIndex = FindPathIndex(_emoteCsvChoices, enemyEmote);
        }

        private void RefreshDualCsvChoicesAndControls()
        {
            RefreshDualCsvChoices();
            RefreshDualCsvControls();
            ClearValidation();
        }

        private void OpenDualCsvDialog(
            AiSideState side,
            string title,
            List<CsvChoice> choices,
            int selectedIndex,
            Action<int> onSelect)
        {
            if (choices == null || choices.Count == 0)
            {
                return;
            }

            OpenListDialog(
                title,
                choices.Select(choice => choice.Label).ToList(),
                selectedIndex,
                index =>
                {
                    onSelect(index);
                    ClearDualStoryAiSelection(side);
                    RefreshDualCsvControls();
                    ClearValidation();
                });
        }

        // ---- 刷新 ----

        private void RefreshDualAllControls()
        {
            foreach (AiSideState side in new[] { _playerSide, _enemySide })
            {
                UpdateDualDeckButton(side);
                RefreshDualClassDependentControls(side);
                // Initialize 走的是 refreshControls:false（那时控件还没建），主战者按钮列表
                // 只能在这里补建——漏了这一步两页的皮肤选择就一直是空的（实测踩过）。
                BeginRebuildDualLeaderButtons(side);
            }

            RefreshDualCsvControls();
            UpdateDualLLMAIControls();
            UpdateDualStoryAiControls();
            RefreshDualFirstButtons();

            SetButtonSelected(_showPlayerButton, _activeSide == _playerSide);
            SetButtonSelected(_showEnemyPageButton, _activeSide == _enemySide);
        }

        private void RefreshDualClassDependentControls(AiSideState side)
        {
            UpdateDualClassButtons(side);
            UpdateDualLogicButtons(side);
            UpdateDualLifeSlider(side);
            UpdateDualAIPresetButton(side);
        }

        // ---- 先攻档位（两页共用）----

        /// <summary>切换斗蛐蛐的先攻档位（0=我方 1=随机 2=对方）并刷新两页共六个按钮的选中态。</summary>
        private void SetDualFirstChoice(int choice)
        {
            _dualFirstChoice = Mathf.Clamp(choice, 0, 2);
            RefreshDualFirstButtons();
        }

        /// <summary>
        /// 先攻档位（0=我方 1=随机 2=对方）→ 这一局掷出来的先后攻（true = 我方先攻）。
        /// 「随机」在这里先掷一次给出本局的值；之后每一局开局都由 AIManager 按档位重掷
        /// （见 <see cref="AIManager.CustomPracticeSession.PlayerFirstTurnChoice"/>）。
        /// 自定义对手页与斗蛐蛐页共用这一份换算，避免两处各写一套。
        /// </summary>
        private static bool? FirstTurnValue(int choice)
        {
            switch (choice)
            {
                case 0:
                    return true;
                case 2:
                    return false;
                default:
                    return UnityEngine.Random.value < 0.5f;
            }
        }

        private void RefreshDualFirstButtons()
        {
            ApplyDualFirstButtons(_playerSide, _dualFirstChoice);
            ApplyDualFirstButtons(_enemySide, _dualFirstChoice);
        }

        private static void ApplyDualFirstButtons(AiSideState side, int choice)
        {
            if (side == null || side.FirstButtons == null)
            {
                return;
            }

            for (int i = 0; i < side.FirstButtons.Length; i++)
            {
                SetButtonSelected(side.FirstButtons[i], i == choice);
            }
        }

        private void RefreshDualCsvControls()
        {
            foreach (AiSideState side in new[] { _playerSide, _enemySide })
            {
                SetNativeButtonText(side.DeckCsvButton, GetChoiceLabel(_deckCsvChoices, side.DeckCsvIndex));
                SetNativeButtonText(side.StyleCsvButton, GetChoiceLabel(_styleCsvChoices, side.StyleCsvIndex));
                SetNativeButtonText(side.EmoteCsvButton, GetChoiceLabel(_emoteCsvChoices, side.EmoteCsvIndex));
            }
        }

        private void UpdateDualDeckButton(AiSideState side)
        {
            if (!_uiReady)
            {
                return;
            }

            string label = side.Decks.Count > 0
                ? GetDeckChoiceLabel(side.Decks[Mathf.Clamp(side.DeckIndex, 0, side.Decks.Count - 1)])
                : CnTextOverrides.Ui("无可用卡组", "無可用卡組");
            SetNativeButtonText(side.DeckButton, label);
        }

        private void UpdateDualAIPresetButton(AiSideState side)
        {
            string label = side.Presets != null && side.Presets.Count > 0
                ? side.Presets[Mathf.Clamp(side.PresetIndex, 0, side.Presets.Count - 1)].Label
                : CnTextOverrides.Ui("无可用预设", "無可用預設");
            SetNativeButtonText(side.PresetButton, label);
        }

        private void UpdateDualClassButtons(AiSideState side)
        {
            for (int i = 0; i < side.ClassButtons.Count; i++)
            {
                SetButtonSelected(side.ClassButtons[i], i + 1 == side.ClassId);
            }
        }

        private void UpdateDualLogicButtons(AiSideState side)
        {
            for (int i = 0; i < side.LogicButtons.Count; i++)
            {
                SetButtonSelected(side.LogicButtons[i], i == side.LogicLevel);
            }
        }

        // ---- LLM AI（全局，两页同步）----

        private void ToggleDualLLMAI()
        {
            if (!LLMAITurnController.IsAvailable(out string reason))
            {
                _enableLLMAI = false;
                UpdateDualLLMAIControls();
                ShowValidation("LLM AI unavailable: " + reason + ". Configure [LLMAI] and restart the game.", 5f);
                return;
            }

            _enableLLMAI = !_enableLLMAI;
            UpdateDualLLMAIControls();
            ClearValidation();
        }

        private void UpdateDualLLMAIControls()
        {
            if (!_uiReady)
            {
                return;
            }

            bool available = LLMAITurnController.IsAvailable(out _);
            string label = !available ? "LLM AI: UNAVAILABLE" : (_enableLLMAI ? "LLM AI: ON" : "LLM AI: OFF");
            foreach (AiSideState side in new[] { _playerSide, _enemySide })
            {
                SetNativeButtonText(side.LlmButton, label);
                SetButtonSelected(side.LlmButton, available && _enableLLMAI);
            }
        }

        // ---- 生命上限（全局，两页滑块同步）----

        private void OnDualLifeSliderChanged(AiSideState side)
        {
            if (side.UpdatingLifeSlider)
            {
                return;
            }

            _maxLife = Mathf.Clamp(Mathf.RoundToInt(1f + side.LifeSlider.GetValue() * 99f), 1, 100);
            UpdateDualLifeValueLabel(side);
            SyncOtherDualLifeSlider(side);
        }

        private void UpdateDualLifeSlider(AiSideState side)
        {
            if (side.LifeSlider == null)
            {
                return;
            }

            side.UpdatingLifeSlider = true;
            side.LifeSlider.SetValue((_maxLife - 1f) / 99f);
            side.UpdatingLifeSlider = false;
            UpdateDualLifeValueLabel(side);
        }

        private void UpdateDualLifeSliders()
        {
            UpdateDualLifeSlider(_playerSide);
            UpdateDualLifeSlider(_enemySide);
        }

        /// <summary>把另一侧的滑块静默同步到当前全局值（改一侧，两侧一致）。</summary>
        private void SyncOtherDualLifeSlider(AiSideState source)
        {
            AiSideState other = source == _playerSide ? _enemySide : _playerSide;
            if (other.LifeSlider == null)
            {
                return;
            }

            other.UpdatingLifeSlider = true;
            other.LifeSlider.SetValue((_maxLife - 1f) / 99f);
            other.UpdatingLifeSlider = false;
            UpdateDualLifeValueLabel(other);
        }

        private void UpdateDualLifeValueLabel(AiSideState side)
        {
            if (side.LifeSlider != null && side.LifeSlider.m_valueLabel != null)
            {
                side.LifeSlider.m_valueLabel.text = _maxLife.ToString();
            }
        }

        // ---- 剧情 AI（全场只允许一方）----

        private void OpenDualStoryAiDialog(AiSideState side)
        {
            // 我方恒定禁选剧情 AI（见 UpdateDualStoryAiControls 的注释）。
            if (side == _playerSide)
            {
                return;
            }

            if (_storyAiChoices == null || _storyAiChoices.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("没有可用的剧情 AI 数据（master 的 story_ai_setting 为空）。", "沒有可用的劇情 AI 資料（master 的 story_ai_setting 為空）。"));
                return;
            }

            OpenListDialog(
                CnTextOverrides.Ui("选择剧情AI预设", "選擇劇情AI預設"),
                _storyAiChoices.Select((choice, index) => index == 0
                        ? CnTextOverrides.Ui("无（自定义AI数据）", "無（自訂AI數據）")
                        : choice.Label)
                    .ToList(),
                side.StoryAiIndex < 0 ? 0 : side.StoryAiIndex,
                index => SelectDualStoryAi(side, index));
        }

        private void SelectDualStoryAi(AiSideState side, int index)
        {
            if (_storyAiChoices == null || _storyAiChoices.Count == 0)
            {
                return;
            }

            side.StoryAiIndex = Mathf.Clamp(index, 0, _storyAiChoices.Count - 1);
            // 剧情对战的官方生命上限就是 20；选剧情 AI 时把它拉回默认值。
            if (GetSelectedDualStoryAi(side) != null && _maxLife != 20)
            {
                _maxLife = 20;
                UpdateDualLifeSliders();
            }

            UpdateDualStoryAiControls();
            ClearValidation();
        }

        /// <summary>该侧是否真的启用了剧情 AI（列表第 0 项是固定的「无」）。</summary>
        private StoryAiChoice GetSelectedDualStoryAi(AiSideState side)
        {
            return side.StoryAiIndex > 0 && _storyAiChoices != null && side.StoryAiIndex < _storyAiChoices.Count
                ? _storyAiChoices[side.StoryAiIndex]
                : null;
        }

        /// <summary>动了自定义的任意一项就退回「无」——剧情 AI 与自定义 AI 互斥。</summary>
        private void ClearDualStoryAiSelection(AiSideState side, bool updateControls = true)
        {
            side.StoryAiIndex = 0;
            if (updateControls)
            {
                UpdateDualStoryAiControls();
            }
        }

        /// <summary>
        /// 剧情 AI 的联动变暗（两侧互相关联，所以整体重刷）：
        ///   · 选了剧情 AI 的一侧：卡组 / 预设 / 逻辑 / CSV / 职业 / 主战者全部变暗；
        ///   · 另一侧：剧情 AI 按钮变灰（全场只允许一方用剧情 AI）；
        ///   · 任一侧用了剧情 AI，LLM AI 全局按钮也变暗（它会抢该侧的出牌决策）。
        /// </summary>
        private void UpdateDualStoryAiControls()
        {
            if (!_uiReady)
            {
                return;
            }

            bool anyStory = GetSelectedDualStoryAi(_playerSide) != null || GetSelectedDualStoryAi(_enemySide) != null;
            foreach (AiSideState side in new[] { _playerSide, _enemySide })
            {
                StoryAiChoice choice = GetSelectedDualStoryAi(side);
                AiSideState other = side == _playerSide ? _enemySide : _playerSide;
                bool otherStory = GetSelectedDualStoryAi(other) != null;

                if (side.StoryAiButton != null)
                {
                    SetNativeButtonText(side.StoryAiButton, choice == null ? CnTextOverrides.Ui("无（自定义AI数据）", "無（自訂AI數據）") : choice.Label);
                    SetButtonSelected(side.StoryAiButton, choice != null);
                    // 我方恒定禁选剧情 AI（用户确认的设计）：剧情条目是「那场剧情战斗的敌方 AI」，
                    // 只有敌方使用才能保持敌我身份正确。
                    SetButtonEnabled(side.StoryAiButton, side == _enemySide && !otherStory);
                }

                bool customEnabled = choice == null;
                foreach (UIButton button in new[]
                         {
                             side.DeckButton, side.PresetButton,
                             side.DeckCsvButton, side.StyleCsvButton, side.EmoteCsvButton
                         })
                {
                    SetButtonEnabled(button, customEnabled);
                }

                foreach (UIButton button in side.ClassButtons)
                {
                    SetButtonEnabled(button, customEnabled);
                }

                foreach (UIButton button in side.LogicButtons)
                {
                    SetButtonEnabled(button, customEnabled);
                }

                SetButtonEnabled(side.LlmButton, !anyStory);

                // 「谁是先攻」是**整场一个值**（两页共用 _dualFirstChoice），所以只要任一页选了
                // 剧情 AI 就整行压暗：先攻交给剧情（该章有剧情特殊设置就按它、没有则默认随机）。
                if (side.FirstButtons != null)
                {
                    foreach (UIButton button in side.FirstButtons)
                    {
                        SetButtonEnabled(button, !anyStory);
                    }
                }

                if (side.FirstLabel != null)
                {
                    UIManager.SetObjectToGrey(side.FirstLabel.gameObject, anyStory);
                }

                // 主战者栏（含左右翻页）也一并变暗。
                if (side.LeaderStripRoot != null)
                {
                    UIManager.SetObjectToGrey(side.LeaderStripRoot, !customEnabled);
                }

                SetLeaderPageButtonEnabled(side.LeaderPreviousButton, customEnabled);
                SetLeaderPageButtonEnabled(side.LeaderNextButton, customEnabled);
            }
        }

        // ---- 主战者列表（每侧一套）----

        private void BeginRebuildDualLeaderButtons(AiSideState side)
        {
            int version = ++side.LeaderBuildVersion;
            DestroyDualLeaderButtons(side);
            ReleaseDualLeaderResources(side);
            UpdateDualLeaderPage(side);

            if (side.Leaders == null || side.Leaders.Count == 0)
            {
                return;
            }

            List<string> paths = side.Leaders
                .Select(leader => Toolbox.ResourcesManager.GetAssetTypePath(
                    leader.skin_id.ToString(),
                    ResourcesManager.AssetLoadPathType.ClassCharaButton,
                    false))
                .Distinct()
                .ToList();
            StartCoroutine(LoadDualLeaderButtons(side, paths, version));
        }

        private IEnumerator LoadDualLeaderButtons(AiSideState side, List<string> paths, int version)
        {
            yield return StartCoroutine(Toolbox.ResourcesManager.LoadAssetGroupAsync(paths, null, true));

            if (_isDestroyed || version != side.LeaderBuildVersion)
            {
                Toolbox.ResourcesManager.RemoveAssetGroup(paths);
                yield break;
            }

            side.LoadedLeaderPaths = paths;
            for (int i = 0; i < side.Leaders.Count; i++)
            {
                ClassCharacterMasterData leader = side.Leaders[i];
                GameObject buttonObject = NGUITools.AddChild(
                    side.LeaderStripRoot,
                    _skinDialogTemplate._skinButtonItemOriginal);
                buttonObject.name = "Leader_" + side.SideName + "_" + leader.skin_id;
                buttonObject.transform.localScale = new Vector3(0.52f, 0.52f, 1f);
                int leaderIndex = i;
                SelectRandomSkinButton button = buttonObject.GetComponent<SelectRandomSkinButton>();
                button.Initialize(
                    leader.skin_id,
                    i == side.LeaderIndex,
                    (skinId, status) => SelectDualLeader(side, leaderIndex),
                    obj => { },
                    (obj, direction) => { });
                side.LeaderButtons.Add(button);
            }

            UpdateDualLeaderPage(side);
        }

        private void SelectDualLeader(AiSideState side, int index)
        {
            side.LeaderIndex = Mathf.Clamp(index, 0, side.Leaders.Count - 1);
            side.LeaderPageIndex = side.LeaderIndex / LeadersPerPage;
            UpdateDualLeaderPage(side);
            ClearValidation();
        }

        private void ShowPreviousDualLeaderPage(AiSideState side)
        {
            side.LeaderPageIndex = Mathf.Max(0, side.LeaderPageIndex - 1);
            UpdateDualLeaderPage(side);
        }

        private void ShowNextDualLeaderPage(AiSideState side)
        {
            int pageCount = GetDualLeaderPageCount(side);
            side.LeaderPageIndex = Mathf.Min(pageCount - 1, side.LeaderPageIndex + 1);
            UpdateDualLeaderPage(side);
        }

        private void UpdateDualLeaderPage(AiSideState side)
        {
            int pageCount = GetDualLeaderPageCount(side);
            side.LeaderPageIndex = Mathf.Clamp(side.LeaderPageIndex, 0, Mathf.Max(0, pageCount - 1));
            int firstIndex = side.LeaderPageIndex * LeadersPerPage;
            int lastIndex = Mathf.Min(firstIndex + LeadersPerPage, side.LeaderButtons.Count);
            int visibleCount = lastIndex - firstIndex;

            for (int i = 0; i < side.LeaderButtons.Count; i++)
            {
                bool visible = i >= firstIndex && i < lastIndex;
                SelectRandomSkinButton button = side.LeaderButtons[i];
                button.gameObject.SetActive(visible);
                button.SetSelectStatus(i == side.LeaderIndex);
                if (visible)
                {
                    int visibleIndex = i - firstIndex;
                    float x = (visibleIndex - (visibleCount - 1) * 0.5f) * 86f;
                    button.transform.localPosition = new Vector3(x, 0f, 0f);
                }
            }

            bool hasMultiplePages = pageCount > 1;
            if (side.LeaderPreviousButton != null)
            {
                side.LeaderPreviousButton.gameObject.SetActive(hasMultiplePages && side.LeaderPageIndex > 0);
            }

            if (side.LeaderNextButton != null)
            {
                side.LeaderNextButton.gameObject.SetActive(hasMultiplePages && side.LeaderPageIndex < pageCount - 1);
            }

            if (side.LeaderPageLabel != null)
            {
                side.LeaderPageLabel.text = hasMultiplePages ? $"{side.LeaderPageIndex + 1} / {pageCount}" : string.Empty;
            }

            if (side.LeaderNameLabel != null)
            {
                side.LeaderNameLabel.text = side.Leaders != null && side.Leaders.Count > 0
                    ? side.Leaders[Mathf.Clamp(side.LeaderIndex, 0, side.Leaders.Count - 1)].chara_name
                    : CnTextOverrides.Ui("没有可用主战者", "沒有可用主戰者");
            }
        }

        private int GetDualLeaderPageCount(AiSideState side)
        {
            return Mathf.Max(1, Mathf.CeilToInt((side.Leaders?.Count ?? 0) / (float)LeadersPerPage));
        }

        private void DestroyDualLeaderButtons(AiSideState side)
        {
            foreach (SelectRandomSkinButton button in side.LeaderButtons)
            {
                if (button != null)
                {
                    button.gameObject.SetActive(false);
                    Destroy(button.gameObject);
                }
            }

            side.LeaderButtons.Clear();
        }

        private void ReleaseDualLeaderResources(AiSideState side)
        {
            if (side.LoadedLeaderPaths.Count == 0)
            {
                return;
            }

            // 这一组头像正是 AIManager 预热时加载的那一组，卸掉的话下次开窗又要重新读盘。
            AIManager.ReleaseLeaderButtonAssets(side.LoadedLeaderPaths);
            side.LoadedLeaderPaths.Clear();
        }

        // ---- 发起对战 ----

        private void StartDualAiBattle()
        {
            if (_isStarting)
            {
                return;
            }

            StoryAiChoice playerStory = GetSelectedDualStoryAi(_playerSide);
            StoryAiChoice enemyStory = GetSelectedDualStoryAi(_enemySide);

            // 先攻档位：与自定义对手页同一套三档（我方 / 随机 / 对方），两页共用同一个值。
            // 任一页选了剧情 AI 时选择器已压暗，这里固定按「随机」——该章有剧情特殊设置时
            // 由 AIManager 以剧情为准，没有则随机。
            int dualFirstChoice = playerStory != null || enemyStory != null ? 1 : _dualFirstChoice;

            if (_enemySide.Decks.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("对方没有可用卡组。", "對方沒有可用卡組。"));
                return;
            }

            if (playerStory == null && _playerSide.Decks.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("我方没有可用卡组。", "我方沒有可用卡組。"));
                return;
            }

            if (_enemySide.Presets == null || _enemySide.Presets.Count == 0)
            {
                ShowValidation(CnTextOverrides.Ui("对方职业没有可用的官方 AI 预设。", "對方職業沒有可用的官方 AI 預設。"));
                return;
            }

            if (playerStory == null && (_playerSide.Presets == null || _playerSide.Presets.Count == 0))
            {
                ShowValidation(CnTextOverrides.Ui("我方职业没有可用的官方 AI 预设。", "我方職業沒有可用的官方 AI 預設。"));
                return;
            }

            if (_enableLLMAI && !LLMAITurnController.IsAvailable(out string llmReason))
            {
                ShowValidation("LLM AI unavailable: " + llmReason + ". Configure [LLMAI] and restart the game.");
                return;
            }

            _isStarting = true;
            _dialog.IsButton1Enabled = false;

            DeckData playerDeck = playerStory != null
                ? BuildStoryDeck(playerStory)
                : _playerSide.Decks[Mathf.Clamp(_playerSide.DeckIndex, 0, _playerSide.Decks.Count - 1)].Deck;

            var settings = new AIManager.CustomPracticeSettings
            {
                // ---- 对方 ----
                Deck = _enemySide.Decks[Mathf.Clamp(_enemySide.DeckIndex, 0, _enemySide.Decks.Count - 1)].Deck,
                EnemyClassId = enemyStory != null && enemyStory.EnemyClassId > 0
                    ? enemyStory.EnemyClassId
                    : _enemySide.ClassId,
                Leader = _enemySide.Leaders.Count > 0
                    ? _enemySide.Leaders[Mathf.Clamp(_enemySide.LeaderIndex, 0, _enemySide.Leaders.Count - 1)]
                    : null,
                // 剧情 AI 连对方主战者一起接管。
                EnemyCharaId = enemyStory?.EnemyCharaId ?? 0,
                EnemyDeckCardIds = enemyStory?.DeckCardIds,
                StoryAiId = enemyStory?.Setting?.EnemyAiId ?? 0,
                PlayerStoryAiId = playerStory?.Setting?.EnemyAiId ?? 0,
                AIPreset = _enemySide.Presets[Mathf.Clamp(_enemySide.PresetIndex, 0, _enemySide.Presets.Count - 1)].Setting,
                LocalDeckCsvPath = enemyStory?.DeckCsvPath ?? GetSelectedPath(_deckCsvChoices, _enemySide.DeckCsvIndex),
                LocalStyleCsvPath = enemyStory?.StyleCsvPath ?? GetSelectedPath(_styleCsvChoices, _enemySide.StyleCsvIndex),
                LocalEmoteCsvPath = GetSelectedPath(_emoteCsvChoices, _enemySide.EmoteCsvIndex),
                LogicLevel = enemyStory != null ? enemyStory.Setting.LogicLevel : _enemySide.LogicLevel,

                // ---- 我方（斗蛐蛐：同样整套配置，由 AI 接管）----
                PlayerDeck = playerDeck,
                PlayerClassId = playerStory != null && playerStory.EnemyClassId > 0
                    ? playerStory.EnemyClassId
                    : _playerSide.ClassId,
                // 我方主战者：剧情 AI 接管，否则用我方页选中的皮肤主战者。
                PlayerCharaId = playerStory != null
                    ? playerStory.EnemyCharaId
                    : _playerSide.Leaders.Count > 0
                        ? _playerSide.Leaders[Mathf.Clamp(_playerSide.LeaderIndex, 0, _playerSide.Leaders.Count - 1)].chara_id
                        : 0,
                PlayerAIPreset = playerStory != null
                    ? null
                    : _playerSide.Presets[Mathf.Clamp(_playerSide.PresetIndex, 0, _playerSide.Presets.Count - 1)].Setting,
                LocalPlayerDeckCsvPath = playerStory?.DeckCsvPath ?? GetSelectedPath(_deckCsvChoices, _playerSide.DeckCsvIndex),
                LocalPlayerStyleCsvPath = playerStory?.StyleCsvPath ?? GetSelectedPath(_styleCsvChoices, _playerSide.StyleCsvIndex),
                LocalPlayerEmoteCsvPath = GetSelectedPath(_emoteCsvChoices, _playerSide.EmoteCsvIndex),
                PlayerLogicLevel = playerStory != null ? playerStory.Setting.LogicLevel : _playerSide.LogicLevel,

                // ---- 全局 ----
                MaxLife = _maxLife,
                // 先攻：档位换算成本局结果（「随机」每局开局都重掷）。
                PlayerFirstTurn = FirstTurnValue(dualFirstChoice),
                PlayerFirstTurnChoice = dualFirstChoice,
                // 斗蛐蛐我方也用选出的卡组：它的赛制决定我方侧的战斗规则。
                PlayerDeckFormatId = CustomDeckStore.GetDeckFormatId(playerDeck.GetDeckID()),
                EnableLLMAI = _enableLLMAI,
                EnablePlayerAI = _dualAi,
                PlayerAIUseLocalCsv = false
            };

            Plugin.Logger.LogInfo(
                "[AIManager] AI斗蛐蛐：两侧配置均已生效 " +
                $"(我方: deck='{playerDeck.GetDeckName()}', class={settings.PlayerClassId}, " +
                $"chara={settings.PlayerCharaId}, logic={settings.PlayerLogicLevel}" +
                $"{(playerStory != null ? ", 剧情AI" : "")}; " +
                $"对方: class={settings.EnemyClassId}, logic={settings.LogicLevel}" +
                $"{(enemyStory != null ? ", 剧情AI" : "")})。");

            _dialog.CloseSoon();
            AIManager.StartCustomPractice(_page, settings);
        }

        /// <summary>把剧情 AI 的官方卡组卡表包成 DeckData，作为该侧卡组交给 AIManager。</summary>
        private static DeckData BuildStoryDeck(StoryAiChoice story)
        {
            var deck = new DeckData(Format.Unlimited, DeckAttributeType.CustomDeck);
            deck.SetDeckID(-200000001);
            deck.SetDeckName(string.IsNullOrEmpty(story.DeckName) ? CnTextOverrides.Ui("剧情AI卡组", "劇情AI卡組") : story.DeckName);
            deck.SetDeckClassID(story.EnemyClassId);
            deck.SetDeckSubClassID(10);
            deck.SetDeckIsComplete(true);
            deck.SetCardIdList(story.DeckCardIds ?? new List<int>());
            return deck;
        }
    }
}
