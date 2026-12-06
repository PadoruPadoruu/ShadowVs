using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Wizard;
using Wizard.DeckCardEdit;
using Wizard.Dialog.Setting;

namespace Shadowbus
{
    internal static class DeckFormatUI
    {
        private const int FormatDetailsButtonWidth = 64;
        private const int MinimumFormatSelectorWidth = 120;
        private const int InlineControlGap = 8;
        // 「切换」按钮与赛制选择器之间的空隙：箭头画在选择器右端内侧约 17px 处，
        // 让出的空隙与这个内缩相等（17px），箭头到左右两个按钮的距离就基本对称。
        private const int DetailsArrowClearance = 25;

        [HarmonyPatch(typeof(DeckCardEditUI), nameof(DeckCardEditUI.SetDeckEditParameter))]
        [HarmonyPostfix]
        private static void DeckCardEditUI_SetDeckEditParameter_Postfix(
            DeckData deck,
            ConventionDeckList conventionDeckList)
        {
            if (deck == null || conventionDeckList != null || deck.Format != Format.Unlimited)
            {
                return;
            }

            CustomFormatContext.DeckEditFormatId =
                CustomDeckStore.GetDeckFormatId(deck.GetDeckID());
            Plugin.Logger.LogDebug(
                $"[CustomFormats] 正在编辑卡组 {deck.GetDeckID()}，其赛制为 " +
                $"{CustomFormatContext.DeckEditFormatId}。");
        }

        [HarmonyPatch(typeof(DeckCreateMenuUI), "Start")]
        [HarmonyPostfix]
        private static void DeckCreateMenuUI_Start_Postfix(DeckCreateMenuUI __instance)
        {
            // 「自动编成」点击后走 auto_deck/create 联机接口，离线环境必崩 —— 用游戏原生方案压暗禁点。
            if (__instance != null && __instance.m_btnAutoDeck != null)
            {
                HomeMenuPatches.Dim(__instance.m_btnAutoDeck);
            }

            // 「创建新卡组」场景（无限制 + 空卡组）：
            //   · 「复制卡组」没有可复制的源，压暗禁点；
            //   · 两个优先勾选默认勾上（珍藏版 / 限定插画版）——SetValue 只改 UI 显示，
            //     配置本体直接写 _userConfig（原版网络任务回调写的就是它，离线等效）。
            if (__instance?.m_btnCopy != null)
            {
                HomeMenuPatches.Dim(__instance.m_btnCopy);
            }

            try
            {
                Wizard.Data.Load.data._userConfig.IsFoilPreferred = true;
                __instance?._foilPreferred?.SetValue(true);
                Wizard.Data.Load.data._userConfig.IsPrizePreferred = true;
                __instance?._isPrizePreferred?.SetValue(true);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug(
                    $"[CustomFormats] 无法设置高级选项的默认值：{exception.Message}");
            }

            DeckData deck = DeckCardEditUI.CurrentDeckData;
            if (__instance == null || deck == null ||
                __instance._conventionDeckList != null ||
                __instance._format != Format.Unlimited || !deck.IsNoCard())
            {
                return;
            }

            CustomFormats.ReloadForUi("new deck menu");
            List<CustomFormatDefinition> definitions = CustomFormats.All.ToList();
            Plugin.Logger.LogDebug(
                "[CustomFormats] 卡组赛制选择器取值：" +
                string.Join(" / ", definitions.Select(definition => definition.LocalizedDisplayName)) +
                ".");
            SettingBase settingPrefab = UIManager.GetInstance().OptionSettingPrefab;
            GameObject selectPrefab = settingPrefab?._itemSelect;
            if (definitions.Count == 0 || selectPrefab == null)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 无法创建内嵌卡组赛制选择器。");
                return;
            }

            ItemSelect selector = NGUITools.AddChild(
                __instance.gameObject,
                selectPrefab).GetComponent<ItemSelect>();
            selector.name = "ShadowbusDeckFormatSelect";
            selector._isOpenDirectionUp = false;
            selector._title.gameObject.SetActive(false);
            selector.SetActive_SeparatorLine(false);
            selector.SetPossibleValues(
                definitions.Select(definition => definition.LocalizedDisplayName).ToList(),
                true);
            selector.SetValue(CustomFormatContext.DeckEditFormat.LocalizedDisplayName);
            selector.AddChangeCallback(() =>
            {
                string selectedName = selector.GetValue();
                CustomFormatDefinition selected = definitions.FirstOrDefault(definition =>
                    string.Equals(
                        definition.LocalizedDisplayName,
                        selectedName,
                        StringComparison.Ordinal));
                if (selected == null)
                {
                    return;
                }
                CustomFormatContext.DeckEditFormatId = selected.Id;
                Plugin.Logger.LogDebug(
                    $"[CustomFormats] 新卡组将使用 " +
                    $"{CustomFormatContext.DeckEditFormatId}。");
            });

            LayoutInlineFormatControls(__instance, selector, definitions);
        }

        private static void LayoutInlineFormatControls(
            DeckCreateMenuUI menu,
            ItemSelect selector,
            List<CustomFormatDefinition> definitions)
        {
            if (menu._btnLibrary == null || menu.m_btnCreateNew == null ||
                menu.m_btnAutoDeck == null || selector._button == null)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 无法定位内嵌赛制控件。");
                return;
            }

            Vector3 libraryPosition = menu.transform.InverseTransformPoint(
                menu._btnLibrary.transform.position);
            Vector3 rightColumnPosition = menu.transform.InverseTransformPoint(
                menu.m_btnAutoDeck.transform.position);
            Vector3 slotPosition = new Vector3(
                rightColumnPosition.x,
                libraryPosition.y,
                libraryPosition.z);

            int slotWidth = GetButtonWidth(menu._btnLibrary.gameObject);
            int detailsWidth = Mathf.Min(FormatDetailsButtonWidth,
                Mathf.Max(48, slotWidth / 3));

            // **布局规范（用户 2026-10-03）**：整条控件横跨「卡组代码」按钮的宽度——
            //   赛制选择器左缘 = 卡组代码左缘；赛制选择器右缘 = 箭头左缘（相切）；
            //   箭头右缘 = 「切换」左缘（相切）；「切换」右缘 = 卡组代码右缘。
            //   只有赛制选择器的宽度伸缩，「切换」宽度不变，箭头被挪到两者之间。
            Vector3 deckCodePosition = menu.transform.InverseTransformPoint(
                menu.m_btnDeckCode.transform.position);
            int deckCodeWidth = GetButtonWidth(menu.m_btnDeckCode.gameObject);
            float deckCodeLeft = deckCodePosition.x - deckCodeWidth * 0.5f;
            float deckCodeRight = deckCodePosition.x + deckCodeWidth * 0.5f;

            UIWidget arrow = FindArrowWidget(selector);
            float arrowHalfLocal = 0f;
            if (arrow == null)
            {
                var names = selector._button.gameObject.GetComponentsInChildren<UIWidget>(true)
                    .Select(widget => widget.name).Distinct();
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 赛制选择器下未找到箭头控件；" +
                    "子控件：" + string.Join(", ", names) + "。");
            }
            else
            {
                float menuScaleX = Mathf.Max(0.0001f, menu.transform.lossyScale.x);
                arrowHalfLocal = arrow.width * 0.5f * arrow.transform.lossyScale.x / menuScaleX;
            }

            // 「切换」右缘贴卡组代码右缘 → 箭头右缘贴「切换」左缘 → 选择器右缘贴箭头左缘。
            float detailsCenterX = deckCodeRight - detailsWidth * 0.5f;
            float arrowCenterX = detailsCenterX - detailsWidth * 0.5f - arrowHalfLocal;
            float selectorRightX = arrowCenterX - arrowHalfLocal;
            int selectorWidth = Mathf.Max(
                MinimumFormatSelectorWidth,
                Mathf.RoundToInt(selectorRightX - deckCodeLeft));
            if (arrow != null && Mathf.RoundToInt(selectorRightX - deckCodeLeft) < MinimumFormatSelectorWidth)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 赛制选择器空间不足，已收窄至最小宽度。");
            }

            ResizeFormatSelector(selector, selectorWidth);

            // 选择器：左缘 = 卡组代码左缘（pivot 为中心 → 中心 = 左缘 + 宽度/2）。
            float selectorCenterX = deckCodeLeft + selectorWidth * 0.5f;
            Vector3 selectorButtonPosition = new Vector3(
                selectorCenterX,
                slotPosition.y,
                slotPosition.z);
            Vector3 selectorButtonWorldPosition =
                menu.transform.TransformPoint(selectorButtonPosition);
            selector.transform.position +=
                selectorButtonWorldPosition - selector._button.transform.position;

            UIButton detailsButton = CreateDetailsButton(
                menu,
                detailsWidth,
                new Vector3(
                    detailsCenterX,
                    slotPosition.y,
                    slotPosition.z));
            if (detailsButton == null)
            {
                return;
            }

            // 箭头是选择器预制体的子部件：把它的 x 挪到「切换」左缘 - 箭头半宽处，
            // 并解除它身上的 NGUI 锚点（锚点会把位置拉回按钮右缘）。
            if (arrow != null)
            {
                arrow.leftAnchor.target = null;
                arrow.rightAnchor.target = null;
                arrow.bottomAnchor.target = null;
                arrow.topAnchor.target = null;
                arrow.ResetAnchors();
                Vector3 arrowLocal = menu.transform.InverseTransformPoint(arrow.transform.position);
                arrow.transform.position = menu.transform.TransformPoint(
                    new Vector3(arrowCenterX, arrowLocal.y, arrowLocal.z));
            }

            // **逻辑也对调**（用户要求）：
            //   · 按下「切换」= 原本按下「无限赛制/摩登赛制」的逻辑（把下拉打开）；
            //   · 按下「无限赛制/摩登赛制」= 原本按下「详情」的逻辑（弹出赛制详情）。
            // 注意：`ItemSelect` 的点击**有两个来源** —— 预制体自带的 `UIButton.onClick`
            // （EventDelegate 列表）和 `UIEventListener.onClick`。只换后者的话，前者照旧会打开下拉，
            // 于是点一次会**同时**弹出下拉和详情（用户实测）。所以两处都要清掉再重绑。
            UIEventListener.Get(selector._button.gameObject).onClick = null;
            selector._button.onClick.Clear();

            UIEventListener.Get(selector._button.gameObject).onClick = _ =>
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_COMMON_BUTTON, false);
                string selectedName = selector.GetValue();
                CustomFormatDefinition selected = definitions.FirstOrDefault(definition =>
                    string.Equals(
                        definition.LocalizedDisplayName,
                        selectedName,
                        StringComparison.Ordinal)) ?? CustomFormatContext.DeckEditFormat;
                CustomFormatDetailsDialog.Show(selected);
            };

            UIEventListener.Get(detailsButton.gameObject).onClick = _ =>
            {
                GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_COMMON_BUTTON, false);
                selector.SetListVisible(true);   // 打开下拉（原来点赛制按钮做的事）
            };
            // **只把「卡组代码」的材质外观套到赛制选择器上**（用户要求）；
            // 「切换」按钮保持它自己原来的材质，不动。
            CopyStyleFrom(menu.m_btnDeckCode, selector._button.gameObject);

            // 套完样式后按我们的槽位重压一次文字宽度（否则会沿用原按钮的宽度）。
            ResizeFormatSelector(selector, selectorWidth);

            // **左列三按钮轮换（用户 2026-10-03）**：
            //   创建新卡组 ↔ QR码（图像），随后 QR码（图像）↔ 复制卡组——
            //   等价于三枚按钮沿左列轮转：复制卡组 → 第 1 行左位；QR码（图像）→ 第 2 行左位；
            //   创建新卡组 → 第 3 行左位（x 取 QR 码现在的 x=复制卡组原位，y 取 QR 原行，
            //   这样它的左缘与第 2 行的 QR 码左缘平齐——同宽按钮 x 相同即左缘平齐）。
            //   上一轮的 bug：y 误用了创建新卡组自己的原 y（第 1 行），它飞到第 1 行和
            //   复制卡组重叠了（用户 2026-10-04 实测）。
            // Grid 的坑（多轮实证）：成员被移走后 Grid 会把**剩下的成员居中重排**，
            // 所以留下来的自动编成、卡组代码也一并脱离 Grid，钉在各自原位。
            Vector3 newPre = menu.m_btnCreateNew.transform.position;
            Vector3 autoPre = menu.m_btnAutoDeck.transform.position;
            Vector3 codePre = menu.m_btnDeckCode.transform.position;
            Vector3 copyPre = menu.m_btnCopy.transform.position;
            Vector3 qrPre = menu._btnLibrary.transform.position;
            Vector3 newTarget = new Vector3(copyPre.x, qrPre.y, qrPre.z);

            GameObject[] swappedButtons =
            {
                menu.m_btnCreateNew.gameObject,
                menu._btnLibrary.gameObject,
                menu.m_btnCopy.gameObject,
                menu.m_btnAutoDeck.gameObject,
                menu.m_btnDeckCode.gameObject
            };
            Vector3[] swappedTargets =
            {
                newTarget,
                copyPre,
                newPre,
                autoPre,
                codePre
            };
            for (int i = 0; i < swappedButtons.Length; i++)
            {
                swappedButtons[i].transform.SetParent(menu.transform, true);
                DisableAnchors(swappedButtons[i]);
                swappedButtons[i].transform.position = swappedTargets[i];
            }
        }

        /// <summary>禁用对象及其子树上的 UIAnchor，并清掉根 widget 的 NGUI 锚点绑定，
        /// 否则 prefab 预设的锚点会在下一帧把位置拉回去（换位必须先松锚）。</summary>
        private static void DisableAnchors(GameObject target)
        {
            if (target == null)
            {
                return;
            }

            foreach (UIAnchor anchor in target.GetComponentsInChildren<UIAnchor>(true))
            {
                anchor.enabled = false;
            }

            UIWidget widget = target.GetComponent<UIWidget>();
            if (widget != null && widget.isAnchored)
            {
                widget.leftAnchor.target = null;
                widget.rightAnchor.target = null;
                widget.bottomAnchor.target = null;
                widget.topAnchor.target = null;
                widget.ResetAnchors();
            }
        }

        /// <summary>
        /// 精调选择器宽度：在下拉预制体里找箭头部件（名字含 arrow），把选择器
        /// 右缘推到与箭头左侧相切。找不到箭头时打一行子节点名清单便于排查。
        /// </summary>
        private static UIWidget FindArrowWidget(ItemSelect selector)
        {
            var candidates = selector._button.gameObject
                .GetComponentsInChildren<UIWidget>(true)
                .Concat(selector._state.transform.GetComponentsInChildren<UIWidget>(true))
                .Where(widget => widget != null &&
                    widget.name.IndexOf("arrow", StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(widget => widget.transform.position.x)
                .ToList();
            return candidates.FirstOrDefault();
        }

        private static UIButton CreateDetailsButton(
            DeckCreateMenuUI menu,
            int width,
            Vector3 localPosition)
        {
            GameObject source = menu.m_btnAutoDeck?.gameObject;
            if (source == null)
            {
                return null;
            }

            GameObject buttonObject = UnityEngine.Object.Instantiate(source);
            buttonObject.name = "ShadowbusFormatDetailsButton";
            buttonObject.transform.SetParent(menu.transform, false);
            buttonObject.transform.localPosition = localPosition;
            buttonObject.transform.localRotation = source.transform.localRotation;
            buttonObject.transform.localScale = source.transform.localScale;
            buttonObject.SetActive(true);
            // 克隆源「自动编成」此时已被压暗禁点（离线必崩按钮），灰色外观会被一并复制；
            // 「切换」是可点的功能按钮，这里把颜色恢复成正常亮度。
            UIManager.SetObjectToGrey(buttonObject, false);

            foreach (UILocalize localize in
                buttonObject.GetComponentsInChildren<UILocalize>(true))
            {
                localize.enabled = false;
                UnityEngine.Object.Destroy(localize);
            }
            foreach (StaticTextForUILabel staticText in
                buttonObject.GetComponentsInChildren<StaticTextForUILabel>(true))
            {
                staticText.enabled = false;
                UnityEngine.Object.Destroy(staticText);
            }

            UIButton button = buttonObject.GetComponent<UIButton>();
            if (button == null)
            {
                UnityEngine.Object.Destroy(buttonObject);
                return null;
            }
            button.onClick.Clear();
            UIEventListener.Get(buttonObject).onClick = null;
            ResizeButton(buttonObject, width);

            foreach (UILabel label in
                buttonObject.GetComponentsInChildren<UILabel>(true))
            {
                label.text = CnTextOverrides.Ui("切换", "切換");
                label.width = Mathf.Max(36, width - 10);
                label.maxLineCount = 1;
                label.overflowMethod = UILabel.Overflow.ShrinkContent;
            }
            return button;
        }

        /// <summary>
        /// 把「卡组代码」按钮（<c>DeckCreateMenuUI.m_btnDeckCode</c> → 菜单里的
        /// <c>Grid_Vertical/Grid_Button_2/Code</c>）的**材质外观**复制到我们自己的按钮上，
        /// 让赛制选择器与它同风格（用户要求）。
        ///
        /// 只搬"长相"：底板 UISprite 的图集/图名/颜色/九宫格/翻转、UIButton 的三态 sprite 与颜色、
        /// 以及标签的字体/字号/颜色/描边。**尺寸不动** —— 两个按钮要并排塞进原来一个格子里，
        /// 照抄宽度会挤出去。
        /// </summary>
        private static void CopyStyleFrom(UIButton source, GameObject target)
        {
            if (source == null || target == null)
            {
                return;
            }

            try
            {
                UISprite sourceSprite = source.GetComponent<UISprite>() ??
                    source.GetComponentsInChildren<UISprite>(true)
                        .OrderByDescending(sprite => sprite.width)
                        .FirstOrDefault();
                UISprite targetSprite = target.GetComponent<UISprite>() ??
                    target.GetComponentsInChildren<UISprite>(true)
                        .OrderByDescending(sprite => sprite.width)
                        .FirstOrDefault();

                if (sourceSprite != null && targetSprite != null)
                {
                    targetSprite.atlas = sourceSprite.atlas;
                    targetSprite.spriteName = sourceSprite.spriteName;
                    targetSprite.color = sourceSprite.color;
                    targetSprite.type = sourceSprite.type;
                    targetSprite.flip = sourceSprite.flip;
                    targetSprite.MarkAsChanged();
                }

                UIButton targetButton = target.GetComponent<UIButton>() ??
                    target.GetComponentInChildren<UIButton>(true);
                if (targetButton != null)
                {
                    targetButton.normalSprite = source.normalSprite;
                    targetButton.hoverSprite = source.hoverSprite;
                    targetButton.pressedSprite = source.pressedSprite;
                    targetButton.disabledSprite = source.disabledSprite;

                    // 三态颜色在基类 `UIButtonColor` 上（没有 normalColor；正常态就是底板 color）。
                    targetButton.hover = source.hover;
                    targetButton.pressed = source.pressed;
                    targetButton.disabledColor = source.disabledColor;
                    targetButton.duration = source.duration;
                    targetButton.SetState(UIButtonColor.State.Normal, true);
                }

                UILabel sourceLabel = source.GetComponentInChildren<UILabel>(true);
                UILabel targetLabel = target.GetComponentInChildren<UILabel>(true);
                if (sourceLabel != null && targetLabel != null)
                {
                    targetLabel.bitmapFont = sourceLabel.bitmapFont;
                    targetLabel.trueTypeFont = sourceLabel.trueTypeFont;
                    targetLabel.fontSize = sourceLabel.fontSize;
                    targetLabel.color = sourceLabel.color;
                    targetLabel.effectStyle = sourceLabel.effectStyle;
                    targetLabel.effectColor = sourceLabel.effectColor;
                    targetLabel.effectDistance = sourceLabel.effectDistance;
                }

                Plugin.Logger.LogDebug($"[CustomFormats] 已把「卡组代码」按钮的样式套到 {target.name} 上。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CustomFormats] 复制按钮样式失败：{exception.Message}");
            }
        }

        private static void ResizeFormatSelector(ItemSelect selector, int width)
        {
            ResizeButton(selector._button.gameObject, width);
            Transform center = selector._state?.transform.Find("center");
            UILabel valueLabel = center?.GetComponent<UILabel>();
            if (valueLabel != null)
            {
                valueLabel.width = Mathf.Max(70, width - 34);
                valueLabel.maxLineCount = 1;
                valueLabel.overflowMethod = UILabel.Overflow.ShrinkContent;
            }
        }


        private static void ResizeButton(GameObject buttonObject, int width)
        {
            UISprite surface = buttonObject.GetComponent<UISprite>() ??
                buttonObject.GetComponentsInChildren<UISprite>(true)
                    .OrderByDescending(sprite => sprite.width)
                    .FirstOrDefault();
            if (surface != null)
            {
                surface.width = width;
                surface.ResetAndUpdateAnchors();
            }

            BoxCollider collider = buttonObject.GetComponent<BoxCollider>();
            if (collider != null)
            {
                Vector3 size = collider.size;
                size.x = width;
                collider.size = size;
            }
        }

        private static int GetButtonWidth(GameObject buttonObject)
        {
            UISprite surface = buttonObject?.GetComponent<UISprite>() ??
                buttonObject?.GetComponentsInChildren<UISprite>(true)
                    .OrderByDescending(sprite => sprite.width)
                    .FirstOrDefault();
            if (surface != null && surface.width > 0)
            {
                return surface.width;
            }

            BoxCollider collider = buttonObject?.GetComponent<BoxCollider>();
            return collider == null
                ? 260
                : Mathf.Max(1, Mathf.RoundToInt(collider.size.x));
        }

        [HarmonyPatch(typeof(DeckCardEditUI), nameof(DeckCardEditUI.onFirstStart))]
        [HarmonyPrefix]
        private static void DeckCardEditUI_onFirstStart_Prefix()
        {
            CustomFormats.ReloadForUi("deck editor");
        }

        [HarmonyPatch(typeof(DeckCardEditUI), nameof(DeckCardEditUI.onFirstStart))]
        [HarmonyPostfix]
        private static void DeckCardEditUI_onFirstStart_Postfix(DeckCardEditUI __instance)
        {
            if (__instance == null || DeckCardEditUI.EditDeckFormat != Format.Unlimited)
            {
                return;
            }

            TopBar topBar = __instance.GetComponentsInChildren<TopBar>(true).FirstOrDefault();
            if (topBar == null)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 找不到卡组编辑器顶栏。");
                return;
            }

            topBar.SetTitleLabel(
                "\u724c\u7ec4\u7f16\u8f91 - " +
                CustomFormatContext.DeckEditFormat.LocalizedDisplayName,
                false);
            topBar.SetTitleLabelWidth(460);

            // 「0/40」的分母兜底：界面初始化可能早于格式上下文就绪（getter 补丁被
            // ShouldValidate 挡住），这里在 onFirstStart 末尾按赛制定义直接改写。
            int? deckSizeLimit = CustomFormatContext.DeckEditFormat.DeckSizeLimit;
            if (deckSizeLimit.HasValue && __instance != null &&
                __instance._labelDeckCardMaxNum != null)
            {
                __instance._labelDeckCardMaxNum.text = "/" + deckSizeLimit.Value;
            }
        }

        [HarmonyPatch(typeof(DeckCardEditUI), nameof(DeckCardEditUI.onFirstStart))]
        [HarmonyPostfix]
        private static void DeckCardEditUI_DimAutoCreate_Postfix(DeckCardEditUI __instance)
        {
            // 编辑页的「自动编成」（m_autoCreateButton → OnClickAutoDeckBtn）点击后走
            // auto_deck/create 联机接口，离线必崩 —— 用游戏原生方案压暗禁点。
            if (__instance != null && __instance.m_autoCreateButton != null)
            {
                HomeMenuPatches.Dim(__instance.m_autoCreateButton);
            }
        }

        /// <summary>编辑页「自动编成」的点击入口直接拦掉（双保险：按钮没压到也点不动）。</summary>
        [HarmonyPatch(typeof(DeckCardEditUI), "OnClickAutoDeckBtn")]
        [HarmonyPrefix]
        private static bool DeckCardEditUI_OnClickAutoDeckBtn_Prefix()
        {
            return false;
        }

        [HarmonyPatch(
            typeof(DeckUI),
            nameof(DeckUI.UpdateView),
            new Type[]
            {
                typeof(DeckData),
                typeof(DeckUI.eViewType),
                typeof(bool),
                typeof(bool)
            })]
        [HarmonyPostfix]
        private static void DeckUI_UpdateView_Postfix(
            DeckUI __instance,
            DeckData deckData,
            DeckUI.eViewType viewType)
        {
            DeckFormatBadge.Refresh(__instance, deckData, viewType);
            CustomFormatDeckEditRules.OverrideDeckWarning(__instance, deckData);
        }
    }

    internal sealed class DeckFormatBadge : MonoBehaviour
    {
        private const string ObjectName = "ShadowbusDeckFormatBadge";
        private const int BadgeWidth = 118;
        private const int BadgeHeight = 28;
        private const float BadgeMargin = 8f;

        private UILabel label;

        internal static void Refresh(
            DeckUI deckUI,
            DeckData deckData,
            DeckUI.eViewType viewType)
        {
            if (deckUI == null)
            {
                return;
            }

            DeckFormatBadge badge = deckUI.GetComponent<DeckFormatBadge>() ??
                deckUI.gameObject.AddComponent<DeckFormatBadge>();
            badge.RefreshView(deckUI, deckData, viewType);
        }

        private void RefreshView(
            DeckUI deckUI,
            DeckData deckData,
            DeckUI.eViewType viewType)
        {
            EnsureLabel(deckUI);
            if (label == null)
            {
                return;
            }

            label.gameObject.SetActive(false);
            if (viewType != DeckUI.eViewType.Normal || deckData == null ||
                deckData.DeckAttributeType != DeckAttributeType.CustomDeck ||
                deckData.IsNoCard())
            {
                return;
            }

            string formatId = CustomDeckStore.GetDeckFormatId(deckData.GetDeckID());
            label.text = CustomFormats.Get(formatId).LocalizedDisplayName;
            label.gameObject.SetActive(true);
        }

        private void EnsureLabel(DeckUI deckUI)
        {
            if (label != null)
            {
                return;
            }

            Transform existing = deckUI.transform.Find(ObjectName);
            if (existing != null)
            {
                label = existing.GetComponent<UILabel>();
                if (label != null)
                {
                    return;
                }
            }

            GameObject normalRoot = deckUI._rootNormalDeckView;
            UILabel source = deckUI._appealLabelRight ??
                deckUI._appealLabelLeft ?? deckUI._deckName;
            if (normalRoot == null || source == null)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 无法创建卡组赛制徽章：" +
                    "缺少常规卡组根节点或来源标签。");
                return;
            }

            Bounds bounds = NGUIMath.CalculateRelativeWidgetBounds(
                normalRoot.transform,
                normalRoot.transform,
                true);
            int depth = deckUI.GetComponentsInChildren<UIWidget>(true)
                .Select(widget => widget.depth)
                .DefaultIfEmpty(source.depth)
                .Max() + 1;

            GameObject badgeObject = UnityEngine.Object.Instantiate(source.gameObject);
            badgeObject.name = ObjectName;
            badgeObject.transform.SetParent(normalRoot.transform, false);
            badgeObject.transform.localRotation = Quaternion.identity;
            badgeObject.transform.localScale = Vector3.one;
            badgeObject.layer = normalRoot.layer;

            DisableAutomaticText(badgeObject);
            label = badgeObject.GetComponent<UILabel>();
            if (label == null)
            {
                UnityEngine.Object.Destroy(badgeObject);
                return;
            }

            ClearAnchors(label);
            label.pivot = UIWidget.Pivot.TopRight;
            label.alignment = NGUIText.Alignment.Center;
            label.width = BadgeWidth;
            label.height = BadgeHeight;
            label.fontSize = Mathf.Clamp(source.fontSize, 16, 22);
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.maxLineCount = 1;
            label.effectStyle = UILabel.Effect.Outline;
            label.effectColor = new Color(0f, 0f, 0f, 0.9f);
            label.depth = depth;
            label.transform.localPosition = new Vector3(
                bounds.max.x - BadgeMargin,
                bounds.max.y - BadgeMargin,
                source.transform.localPosition.z);
            label.gameObject.SetActive(false);
        }

        private static void ClearAnchors(UIRect rect)
        {
            rect.leftAnchor.target = null;
            rect.rightAnchor.target = null;
            rect.bottomAnchor.target = null;
            rect.topAnchor.target = null;
            rect.ResetAnchors();
        }

        private static void DisableAutomaticText(GameObject gameObject)
        {
            foreach (UILocalize localize in
                gameObject.GetComponentsInChildren<UILocalize>(true))
            {
                localize.enabled = false;
                UnityEngine.Object.Destroy(localize);
            }
            foreach (StaticTextForUILabel staticText in
                gameObject.GetComponentsInChildren<StaticTextForUILabel>(true))
            {
                staticText.enabled = false;
                UnityEngine.Object.Destroy(staticText);
            }
        }
    }
}
