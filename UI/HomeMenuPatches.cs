using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Shadowbus
{
    /// <summary>
    /// 隐藏（或变暗）主界面上用不到的入口。隐藏只关掉控件自身的 GameObject、不动任何逻辑；
    /// 变暗走游戏自己的 <see cref="UIManager.SetObjectToGrey"/>，控件留在原位但点不动。
    /// 调整时把对应的一行删掉即可。
    ///
    /// 首页 MyPageItemHome：礼物 / 任务 / 公会 / 通行证
    ///                     活动框（MyPageBattleCampaign）
    ///                     主横幅（_bannerObject / MyPageBanner，含左右切换按钮与底部小圆点）
    ///                     副横幅（_subBannerObject / MyPageSubBanner）
    /// 卡组页 MyPageItemCard：比赛精选卡组（_deckIntroductionButtons，与 卡牌、组编卡组 同一排）
    ///                      —— **变暗不可点**，保留占位
    /// 商店 MyPageItemShop：购买卡套、购买角色皮肤、购买道具、交换临时卡牌、购买预组卡牌
    ///                      （连同各自的介绍条与维护提示牌）—— **变暗不可点**，保留占位
    /// 单人页 MyPageItemSoroPlay：解谜入口（曾隐藏，2.5.6 已恢复，见文件末尾注释）
    /// 解谜挑战 PracticePuzzleUI：右上角「解谜任务」（_missionButton）
    ///
    /// 刻意不动：商店「礼包 / 特供」页入口 _supplyButton 及其介绍条 _supplyAppealItem，
    /// 动了整页会连入口一起消失。
    ///
    /// 这里也刻意不用 Harmony 的 ___字段 注入：它按「去掉三个下划线后的名字」查找字段，
    /// 而这些字段本身就叫 _xxx，写成 ___x 会去找 x 而失败，写成 ____x 又极易看错。
    /// </summary>
    public static class HomeMenuPatches
    {
        [HarmonyPatch(typeof(MyPageItemHome), nameof(MyPageItemHome.Show))]
        [HarmonyPostfix]
        public static void MyPageItemHome_Show_Postfix(MyPageItemHome __instance)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                AIManager.BeginPracticeWarmupEarly();
                return;
            }

            Hide(Find<Component>(__instance, "_giftButton"));
            Hide(Find<Component>(__instance, "_missionButton"));
            Hide(Find<Component>(__instance, "_guildButton"));
            Hide(Find<Component>(__instance, "_battlePassButton"));

            // 首页左上角那个带倒计时的活动显示框由 MyPageBattleCampaign 驱动，根节点是 _boxRoot。
            // 找不到该组件时静默跳过，不影响其它入口的隐藏。
            MyPageBattleCampaign campaign = __instance.GetComponentInChildren<MyPageBattleCampaign>(true);
            if (campaign != null)
            {
                Hide(Find<GameObject>(campaign, "_boxRoot"));
                Hide(Find<Component>(campaign, "_timeLabel"));
            }

            // 主横幅：整个容器先关掉，再把容器内部几个独立节点也点名关掉，
            // 这样即使以后 prefab 层级改了、容器不再包含某个按钮，也不会漏。
            Hide(Find<GameObject>(__instance, "_bannerObject"));
            Hide(Find<GameObject>(__instance, "_subBannerObject"));

            MyPageBanner banner = Find<MyPageBanner>(__instance, "_banner");
            if (banner != null)
            {
                Hide(Find<GameObject>(banner, "_bgObject"));           // 横幅底图
                Hide(Find<GameObject>(banner, "_buttonLeftObject"));   // 左翻页
                Hide(Find<GameObject>(banner, "_buttonRightObject"));  // 右翻页
                Hide(Find<GameObject>(banner, "_buttonBase"));         // 翻页按钮底板
                Hide(Find<GameObject>(banner, "_pagerBaseObject"));    // 底部小圆点
            }

            MyPageSubBanner subBanner = Find<MyPageSubBanner>(__instance, "_subBanner");
            if (subBanner != null)
            {
                Hide(Find<GameObject>(subBanner, "_bannerRoot"));
            }

            // 一进游戏（首页出现）就把「斗蛐蛐 / 自定义对手」要用的东西在后台热起来：
            // 两边共用同一套预热（官方练习 AI 卡组 + 主战者头像 + 卡组选项列表），
            // 所以只需要开一次，之后不管先点哪一个都是秒开。
            AIManager.BeginPracticeWarmupEarly();
        }

        [HarmonyPatch(typeof(MyPageItemCard), nameof(MyPageItemCard.Show))]
        [HarmonyPostfix]
        public static void MyPageItemCard_Show_Postfix(MyPageItemCard __instance)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return;
            }

            // 比赛精选卡组这一排：留着占位，但变暗、点不动（原来是整排隐藏）。
            ApplyDim(__instance);
            KeepDimmed(__instance, () => ApplyDim(__instance));
        }
        /// <summary>
        /// 卡牌页「组编卡组」里的「时光回溯限制模式」入口（就是 <c>_deckMyRotationButton</c>，
        /// 点它走 <c>OnClickDeckEditMyRotation</c> → <c>DeckListUI.ChangeSceneToDeckList(MyRotation)</c>）。
        ///
        /// 光把它变暗不够：NGUI 的点击判定靠 BoxCollider，而预制体里那个可点的 collider
        /// 不一定挂在这个 GameObject 上（实测按钮仍能点进去）。所以这里直接把点击函数堵死。
        /// </summary>
        [HarmonyPatch(typeof(MyPageItemCard), "OnClickDeckEditMyRotation")]
        [HarmonyPrefix]
        public static bool MyPageItemCard_OnClickDeckEditMyRotation_Prefix()
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return true;
            }

            Plugin.Logger.LogInfo("[HomeMenu] 「时光回溯限制模式」入口已禁用，忽略这次点击。");
            return false;
        }

        /// <summary>
        /// 单人页「练习赛」按钮（<c>MyPageItemSoroPlay._practiceBattleButton</c> →
        /// <c>OnClickPracticeTypeBattle</c>）：点的这一下就开始在后台预热练习界面要用的素材。
        /// 从这里到真正打开「自定义对手 / 斗蛐蛐」设置窗还有好几步操作，等走过去早就热好了。
        /// 不拦截点击，只是抢个先。
        /// </summary>
        [HarmonyPatch(typeof(MyPageItemSoroPlay), "OnClickPracticeTypeBattle")]
        [HarmonyPrefix]
        public static void MyPageItemSoroPlay_OnClickPracticeTypeBattle_Prefix()
        {
            AIManager.BeginPracticeWarmupEarly();
        }

        /// <summary>
        /// 进入「组编卡组」的最终出口：<c>DeckListUI.ChangeSceneToDeckList(format, …)</c>。
        /// 卡牌页那个「时光回溯限制模式」入口（<c>_deckMyRotationButton</c>）以及别的路径
        /// 最后都走这里，所以在这里按赛制拦一次最保险：只要是 MyRotation 就不换场景。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.DeckListUI), "ChangeSceneToDeckList")]
        [HarmonyPrefix]
        public static bool DeckListUI_ChangeSceneToDeckList_Prefix(Wizard.Format format)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return true;
            }

            if (format == Wizard.Format.MyRotation)
            {
                Plugin.Logger.LogInfo("[HomeMenu] 「时光回溯限制模式」的组编卡组入口已禁用，不切换场景。");
                return false;
            }

            return true;
        }

        /// <summary>对战页（自由匹配 / 天梯匹配）的赛制选择：时光回溯模式、无限模式变暗不可点。</summary>
        [HarmonyPatch(typeof(MyPageItemBattle), "ShowFreeMatchFormatSelect")]
        [HarmonyPostfix]
        public static void MyPageItemBattle_ShowFreeMatchFormatSelect_Postfix(MyPageItemBattle __instance)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return;
            }

            ApplyDim(__instance);
            KeepDimmedBattlePage(__instance);
        }

        [HarmonyPatch(typeof(MyPageItemBattle), "ShowRankMatchFormatSelect")]
        [HarmonyPostfix]
        public static void MyPageItemBattle_ShowRankMatchFormatSelect_Postfix(MyPageItemBattle __instance)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return;
            }

            ApplyDim(__instance);
            KeepDimmedBattlePage(__instance);
        }

        /// <summary>
        /// 自由匹配和天梯匹配最后都汇到 <c>ShowMatchDeckSelect(format, battleType)</c>，
        /// 在这里按赛制拦是最省事、也最保险的做法：不管点了哪个按钮（甚至键盘/手柄确认），
        /// 只要赛制是时光回溯或无限就直接返回。
        /// </summary>
        [HarmonyPatch(typeof(MyPageItemBattle), "ShowMatchDeckSelect")]
        [HarmonyPrefix]
        public static bool MyPageItemBattle_ShowMatchDeckSelect_Prefix(Wizard.Format format, DataMgr.BattleType battleType)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return true;
            }

            if (format == Wizard.Format.MyRotation || format == Wizard.Format.Unlimited)
            {
                Plugin.Logger.LogInfo(
                    $"[HomeMenu] 对战页 {battleType} 的「{format}」入口已禁用，忽略这次点击。");
                return false;
            }

            return true;
        }

        private static MyPageItemBattle _dimWatchedBattlePage;

        private static void KeepDimmedBattlePage(MyPageItemBattle page)
        {
            if (page == null || ReferenceEquals(_dimWatchedBattlePage, page))
            {
                return;
            }

            _dimWatchedBattlePage = page;
            KeepDimmed(page, () => ApplyDim(page));
        }

        [HarmonyPatch(typeof(MyPageItemShop), nameof(MyPageItemShop.Show))]
        [HarmonyPostfix]
        public static void MyPageItemShop_Show_Postfix(MyPageItemShop __instance)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return;
            }

            ApplyDim(__instance);
            KeepDimmed(__instance, () => ApplyDim(__instance));
        }

        /// <summary>
        /// 把一页上要变暗的控件全部压成禁用态。按钮自己的 BoxCollider 由
        /// <see cref="UIManager.SetObjectToGrey"/> 关掉，所以「变暗」和「点不动」是一件事。
        /// </summary>
        private static void ApplyDim(Component page)
        {
            if (DiscoveryBacklog.UnlockMenusForDiscovery)
            {
                return;
            }

            if (page is MyPageItemBattle)
            {
                // 自由匹配那一排：「时光回溯模式」= _myrotaionFreeMatchButton（游戏里字段名就是
                // 这个拼错的写法），「无限模式」= _unlimitedButtonFreeMatch。
                Dim(Find<Component>(page, "_myrotaionFreeMatchButton"));
                Dim(Find<Component>(page, "_myRotationFreeMatchLabel"));
                Dim(Find<Component>(page, "_unlimitedButtonFreeMatch"));
                Dim(Find<Component>(page, "_unlimitedButtonFreeMatchLabel"));

                // 天梯匹配那一排的按钮是运行时挂到 _formatSelectRootRankMatch 下面的，
                // 字段名随赛制拼装、不好点名，就按标签文字认：「无限 / 無限」「时光回溯 / 時光回溯」。
                DimAll(DimByLabel(Find<GameObject>(page, "_formatSelectRootRankMatch")));
                DimAll(DimByLabel(Find<GameObject>(page, "_formatSelectRootFreeMatch")));
                return;
            }

            if (page is MyPageItemCard)
            {
                DimAll(Find<Component[]>(page, "_deckIntroductionButtons"));
                // 「时光回溯限制模式」入口 = 预制体里的 _deckMyRotationButton
                // （对应 Wizard.Format.MyRotation，Show 里按 IsEnableSpecialFormat 决定显不显示）。
                // 注意 _deckPreRotationButton 是"先行公开"那个入口，不是这一个。
                Dim(Find<Component>(page, "_deckMyRotationButton"));
                // 该入口下面那行卡包区间说明（「悠久学园～影之英杰」之类）整行去掉。
                HideAll(Find<Component[]>(page, "_rotationPeriodLabel"));

                // 兜底：组编卡组菜单里凡是标签写着「时光回溯」的按钮一并变暗，
                // 并且把它到菜单根之间所有层级的点击（collider / onClick / UIEventListener）都掐掉：
                // NGUI 的点击判定可能挂在父节点上，只关按钮自己那一层是不够的。
                // 溯時指定：繁体语言下这个模式显示为「溯時指定系列」（国际服原文），
                // 光匹配「时光回溯/時光回溯」在繁体下会漏（2026-09-28 实测）。
                DimByKeyword(Find<GameObject>(page, "_deckEditMenuRoot"), "时光回溯", "時光回溯", "溯時指定", "溯时指定");
                return;
            }

            if (!(page is MyPageItemShop))
            {
                return;
            }

            // 按钮
            Dim(Find<Component>(page, "_buyCardSleeveButton"));    // 购买卡套
            Dim(Find<Component>(page, "_buyLeaderSkinButton"));    // 购买角色皮肤
            Dim(Find<Component>(page, "_buyItemButton"));          // 购买道具
            Dim(Find<Component>(page, "_exchangeSpotCardButton")); // 交换临时卡牌
            Dim(Find<Component>(page, "_buyDeckButton"));          // 购买预组卡牌

            // 各自上方的介绍条
            Dim(Find<Component>(page, "_sleeveAppealItem"));
            Dim(Find<Component>(page, "_skinAppealItem"));
            Dim(Find<Component>(page, "_deckAppealItem"));

            // 维护提示牌（官方维护时才会出现）
            Dim(Find<Component>(page, "_buyCardSleeveMaintenancePlate"));
            Dim(Find<Component>(page, "_buyLeaderSkinMaintenancePlate"));
            Dim(Find<Component>(page, "_buyItemMaintenancePlate"));
            Dim(Find<Component>(page, "_buyBuildDeckMaintenancePlate"));
            Dim(Find<Component>(page, "_exchangeSpotCardMaintenancePlate"));
        }

        /// <summary>
        /// 游戏自己会把已经变暗的按钮重新点亮：切页走 <c>ShowSupplyMenu</c> / <c>ShowCardMenu</c>
        /// 时，<c>MyPageItem.SetMaintenanceVisible</c> 会执行 <c>SetObjectToGrey(button, false)</c> 并把
        /// <c>button.isEnabled</c> 设回 true；介绍条也会被自己的动画重新上色；「其他」页的入场动画
        /// 还会把 <c>defaultColor</c> 刷回白色。所以一次性变暗一定会被顶掉，这里在页面还活着的
        /// 时候每 0.1 秒压一次；页面被销毁或失活，协程自己结束。
        /// </summary>
        internal static void KeepDimmed(Component page, Action apply)
        {
            if (page == null || apply == null || Plugin.Instance == null)
            {
                return;
            }

            Plugin.Instance.StartCoroutine(KeepDimmedCoroutine(page, apply));
        }

        private static IEnumerator KeepDimmedCoroutine(Component page, Action apply)
        {
            WaitForSeconds wait = new WaitForSeconds(0.1f);

            while (true)
            {
                yield return wait;

                if (page == null || !page.gameObject.activeInHierarchy)
                {
                    yield break;
                }

                apply();
            }
        }

        // 解谜入口（_practiceBattlePazzle）以前在这里被隐藏，因为那时解谜的离线数据还是空的。
        // 现在解谜按本地 master 复原（见 PuzzleOfflineData），按钮必须留着，所以这段补丁已删除。

        /// <summary>
        /// 解谜挑战（<c>PracticePuzzleUI</c>）右上角的「解谜任务」按钮。
        /// 它触发 <c>PracticePuzzleMissionListTask</c> 再弹出 <c>PracticePuzzleMissionDialog</c>；
        /// 按要求把这个入口藏掉。只关按钮自己的 GameObject，<c>OnClickMissionButton</c> 的调用链、
        /// 以及本地的 <c>puzzle/puzzle_mission.json</c> 都原样留着，以后想恢复删掉本方法即可。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.PracticePuzzleUI), nameof(Wizard.PracticePuzzleUI.onFirstStart))]
        [HarmonyPostfix]
        public static void PracticePuzzleUI_onFirstStart_Postfix(Wizard.PracticePuzzleUI __instance)
        {
            Hide(Find<Component>(__instance, "_missionButton"));
        }

        private static T Find<T>(object instance, string fieldName) where T : class
        {
            if (instance == null)
            {
                return null;
            }

            FieldInfo field = AccessTools.Field(instance.GetType(), fieldName);
            return field != null ? field.GetValue(instance) as T : null;
        }

        /// <summary>
        /// 按钮变灰 —— **原版方案，一个调用**：<see cref="UIManager.SetObjectToGrey(GameObject, bool)"/>。
        /// 查证（反编译）：引擎里这个 API 有 275 处使用，是唯一通用变灰手法——对象改名加
        /// <c>_grey</c> 后缀、整棵子树（含未激活节点）的 UISprite/UITexture/UIWidget/UILabel
        /// 涂禁用灰、所有 UIButton 的 defaultColor/disabledColor 设灰、整棵子树的 BoxCollider
        /// 全部关闭；可逆（传 false 全部恢复）。对战室自己的踢人按钮就是这么变灰的。
        /// 引擎里**没有**「找 _grey 兄弟预制体切换显隐」的机制——那是我们早期发明的，已删除。
        /// 点击禁用不在这里做：灰色外观靠关 collider，实际拦截靠各目标的方法级 prefix。
        /// </summary>
        internal static void Dim(Component control)
        {
            if (control == null)
            {
                return;
            }

            UIManager.SetObjectToGrey(control.gameObject, true);
        }

        /// <summary>
        /// 在给定根节点下按标签文字找出「无限 / 无限模式 / 时光回溯（限制）模式」这类按钮。
        /// 用于那些按钮是运行时拼装、字段名不固定的界面（对战页的赛制选择）。
        /// </summary>
        private static Component[] DimByLabel(GameObject root)
        {
            // 溯時指定：繁体语言下时光回溯模式的显示名（见上方 DimByKeyword 注释）。
            return DimByKeyword(root, "无限", "無限", "时光回溯", "時光回溯", "溯時指定", "溯时指定");
        }

        /// <summary>
        /// 按标签文字里的关键词变暗，并把该按钮到 <paramref name="root"/> 之间每一层
        /// （自己 + 所有祖先）的点击都掐掉：NGUI 的点击判定可能挂在父节点上。
        /// </summary>
        private static Component[] DimByKeyword(GameObject root, params string[] keywords)
        {
            if (root == null)
            {
                return new Component[0];
            }

            List<Component> hits = new List<Component>();
            foreach (UIButton button in root.GetComponentsInChildren<UIButton>(true))
            {
                UILabel label = button.GetComponentInChildren<UILabel>(true);
                if (label == null || string.IsNullOrEmpty(label.text))
                {
                    continue;
                }

                string text = label.text;
                foreach (string keyword in keywords)
                {
                    if (text.Contains(keyword))
                    {
                        hits.Add(button);
                        BlockEntryClicks(button.transform, root.transform);
                        break;
                    }
                }
            }

            return hits.ToArray();
        }

        /// <summary>把一整个入口（自身 + 祖先）的点击判定压掉，直到菜单根。</summary>
        private static void BlockEntryClicks(Transform entry, Transform root)
        {
            for (Transform node = entry; node != null; node = node.parent)
            {
                foreach (BoxCollider collider in node.GetComponents<BoxCollider>())
                {
                    collider.enabled = false;
                }

                UIButton button = node.GetComponent<UIButton>();
                if (button != null)
                {
                    button.isEnabled = false;
                    button.onClick.Clear();
                }

                UIEventListener listener = node.GetComponent<UIEventListener>();
                if (listener != null)
                {
                    listener.onClick = null;
                    listener.onPress = null;
                }

                if (node == root)
                {
                    break;
                }
            }

            Dim(entry.GetComponent<UIButton>());
        }

        private static void DimAll(Component[] controls)
        {
            if (controls == null)
            {
                return;
            }

            foreach (Component control in controls)
            {
                Dim(control);
            }
        }

        private static void HideAll(Component[] controls)
        {
            if (controls == null)
            {
                return;
            }

            foreach (Component control in controls)
            {
                Hide(control);
            }
        }

        private static void Hide(Component control)
        {
            if (control != null && control.gameObject.activeSelf)
            {
                control.gameObject.SetActive(false);
            }
        }

        // 横幅那几个字段直接就是 GameObject（不是 Component），所以单开一个重载。
        private static void Hide(GameObject control)
        {
            if (control != null && control.activeSelf)
            {
                control.SetActive(false);
            }
        }
    }
}
