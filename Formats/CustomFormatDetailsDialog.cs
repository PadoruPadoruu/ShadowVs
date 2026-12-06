using Cute;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Wizard;

namespace Shadowbus
{
    internal static class CustomFormatDetailsDialog
    {
        internal static void Show(CustomFormatDefinition definition)
        {
            definition = (definition ?? CustomFormats.Unlimited).Clone();

            DialogBase dialog = UIManager.GetInstance().CreateDialogClose(false, false);
            dialog.SetSize(DialogBase.Size.XL);
            dialog.SetTitleLabel(definition.LocalizedDisplayName + " - \u8d5b\u5236\u8be6\u60c5");
            dialog.SetButtonLayout(DialogBase.ButtonLayout.CloseBtn);
            dialog.SetPanelDepth(2000, false);

            CustomFormatDetailsView view =
                dialog.gameObject.AddComponent<CustomFormatDetailsView>();
            view.Initialize(dialog, definition);
        }
    }

    internal sealed class CustomFormatDetailsView : MonoBehaviour
    {
        private const int ContentWidth = 980;
        private const int CardsPerRow = 8;
        private const int CardRowHeight = 255;
        private const float CardScale = 0.5f;
        private const float CardSpacing = 116f;

        private readonly List<string> loadedAssetPaths = new List<string>();
        private readonly List<UIBase_CardManager.CardObjData> loadedCards =
            new List<UIBase_CardManager.CardObjData>();

        private DialogBase dialog;
        private CustomFormatDefinition definition;
        private UITable table;
        private CardDetailUI cardDetailDialog;
        private GameObject loadingRow;

        // CardListTemplate 的卡图（UITexture）字段：特殊卡的卡图由手动裁剪接管。
        private static readonly FieldInfo CardTextureField = AccessTools.Field(
            typeof(CardListTemplate), "_cardTexture");

        internal void Initialize(
            DialogBase ownerDialog,
            CustomFormatDefinition formatDefinition)
        {
            dialog = ownerDialog;
            definition = formatDefinition;

            dialog.ScrollView.transform.DestroyChildren();
            dialog.ScrollView.panel.leftAnchor.absolute = 30;
            dialog.ScrollView.panel.rightAnchor.absolute = -30;
            dialog.ScrollView.contentPivot = UIWidget.Pivot.Top;

            GameObject tableObject = new GameObject("ShadowbusFormatDetailsTable");
            tableObject.layer = dialog.gameObject.layer;
            dialog.AttachToScrollView(tableObject.transform);
            table = tableObject.AddComponent<UITable>();
            table.columns = 1;
            table.padding = new Vector2(0f, 8f);
            table.keepWithinPanel = true;
            table.pivot = UIWidget.Pivot.Top;
            table.cellAlignment = UIWidget.Pivot.Top;

            CreateTextRow("\u3010\u57fa\u672c\u9650\u5236\u3011", 42, 28, true);
            string generalRules = BuildGeneralRulesText(definition);
            // 行高按行数给足（ShrinkContent 只在高度不够时才会缩小字体），
            // 每行按字号 26 + 间距留 40px。
            CreateTextRow(
                generalRules,
                generalRules.Split('\n').Length * 40,
                26,
                false);
            CreateTextRow("\u3010\u7279\u6b8a\u5361\u724c\u9650\u5236\u3011", 42, 28, true);

            if (definition.CardLimits == null || definition.CardLimits.Count == 0)
            {
                CreateTextRow("\u65e0", 48, 26, false);
                RefreshLayout(true);
                return;
            }

            loadingRow = CreateTextRow("\u6b63\u5728\u52a0\u8f7d\u5361\u724c...", 42, 26, false);
            cardDetailDialog = DialogCreator.CreateCardDetailDialog(
                dialog.gameObject,
                "Detail");
            cardDetailDialog.gameObject.SetActive(false);
            RefreshLayout(true);
            LoadSpecialLimitCards();
        }

        private void LoadSpecialLimitCards()
        {
            List<int> cardIds = definition.CardLimits.Keys
                .OrderBy(cardId => cardId)
                .ToList();
            CardMaster cardMaster = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
            List<int> loadableIds = cardIds
                .Where(cardId => cardMaster.GetCardParameterFromId(cardId) != null)
                .ToList();

            if (loadableIds.Count == 0)
            {
                FinishCardLoading(new List<UIBase_CardManager.CardObjData>());
                return;
            }

            // 借图预请求：cardLimits 里可能有引用原版卡图 / 外来卡图的 mod 卡
            // （卡面在别的包里）。CardLoadSelect 不走卡池过滤的预请求挂点，直接
            // 取材质会拿到空材质（丢图）——加载前先把借图所在包排进队列。
            CardMasterPatcher.RequestBorrowedArtFor(loadableIds);

            UIManager.GetInstance().CardLoadSelect(
                null,
                loadableIds,
                dialog.gameObject.layer,
                true,
                () =>
                {
                    List<UIBase_CardManager.CardObjData> managerCards =
                        UIManager.GetInstance().getCardList2DObjs();
                    List<UIBase_CardManager.CardObjData> cards =
                        new List<UIBase_CardManager.CardObjData>(managerCards);
                    managerCards.Clear();

                    List<string> managerAssetPaths =
                        Toolbox.ResourcesManager.CardListAssetPathList;
                    List<string> assetPaths = new List<string>(managerAssetPaths);
                    managerAssetPaths.Clear();

                    if (this == null || dialog == null)
                    {
                        foreach (UIBase_CardManager.CardObjData card in cards)
                        {
                            if (card?.CardObj != null)
                            {
                                Destroy(card.CardObj);
                            }
                        }
                        Toolbox.ResourcesManager.RemoveAssetGroup(assetPaths);
                        return;
                    }

                    loadedAssetPaths.AddRange(assetPaths);
                    loadedCards.AddRange(cards);
                    FinishCardLoading(cards);
                },
                false,
                CardMaster.CardMasterId.Default);
        }

        private void FinishCardLoading(
            List<UIBase_CardManager.CardObjData> cards)
        {
            if (loadingRow != null)
            {
                Destroy(loadingRow);
                loadingRow = null;
            }

            Dictionary<int, UIBase_CardManager.CardObjData> cardsById = cards
                .Where(card => card != null && card.CardObj != null)
                .GroupBy(card => card.ids)
                .ToDictionary(group => group.Key, group => group.First());

            foreach (IGrouping<int, KeyValuePair<int, int>> limitGroup in
                definition.CardLimits
                    .OrderBy(item => item.Value)
                    .ThenBy(item => item.Key)
                    .GroupBy(item => item.Value))
            {
                string header = limitGroup.Key == 0
                    ? "\u6700\u591a 0 \u5f20\uff1a"
                    : $"\u6700\u591a {limitGroup.Key} \u5f20\uff1a";
                CreateTextRow(header, 42, 28, true);

                List<int> groupCardIds = limitGroup
                    .Select(item => item.Key)
                    .OrderBy(cardId => cardId)
                    .ToList();
                List<int> missingIds = groupCardIds
                    .Where(cardId => !cardsById.ContainsKey(cardId))
                    .ToList();

                for (int offset = 0; offset < groupCardIds.Count; offset += CardsPerRow)
                {
                    List<UIBase_CardManager.CardObjData> rowCards = groupCardIds
                        .Skip(offset)
                        .Take(CardsPerRow)
                        .Where(cardsById.ContainsKey)
                        .Select(cardId => cardsById[cardId])
                        .ToList();
                    if (rowCards.Count > 0)
                    {
                        CreateCardRow(rowCards);
                    }
                }

                if (missingIds.Count > 0)
                {
                    CreateTextRow(
                        "\u65e0\u6cd5\u8bfb\u53d6\u5361\u724c\u56fe\u7247\uff1aID " +
                        string.Join(", ", missingIds),
                        42,
                        24,
                        false);
                    Plugin.Logger.LogWarning(
                        "[CustomFormats] 无法为以下 ID 加载特殊限制卡牌图：" +
                        string.Join(", ", missingIds) + ".");
                }
            }

            RefreshLayout(false);
        }

        private GameObject CreateTextRow(
            string text,
            int height,
            int fontSize,
            bool isHeader)
        {
            GameObject row = Instantiate(dialog.titleLabel.gameObject);
            row.name = isHeader
                ? "ShadowbusFormatDetailsHeader"
                : "ShadowbusFormatDetailsText";
            row.transform.SetParent(table.transform, false);
            row.transform.localPosition = Vector3.zero;
            row.transform.localRotation = Quaternion.identity;
            row.transform.localScale = Vector3.one;
            row.layer = table.gameObject.layer;

            foreach (UILocalize localize in row.GetComponentsInChildren<UILocalize>(true))
            {
                localize.enabled = false;
                Destroy(localize);
            }
            foreach (StaticTextForUILabel staticText in
                row.GetComponentsInChildren<StaticTextForUILabel>(true))
            {
                staticText.enabled = false;
                Destroy(staticText);
            }

            UILabel label = row.GetComponent<UILabel>();
            label.leftAnchor.target = null;
            label.rightAnchor.target = null;
            label.bottomAnchor.target = null;
            label.topAnchor.target = null;
            label.ResetAnchors();
            label.pivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Left;
            label.width = ContentWidth;
            label.height = height;
            label.fontSize = fontSize;
            label.spacingY = 4;
            label.maxLineCount = 0;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.text = text;
            if (isHeader)
            {
                label.effectStyle = UILabel.Effect.Outline;
                label.effectColor = new Color(0f, 0f, 0f, 0.8f);
            }

            row.AddMissingComponent<UIDragScrollView>().scrollView = dialog.ScrollView;
            row.SetActive(true);
            return row;
        }

        private void CreateCardRow(List<UIBase_CardManager.CardObjData> cards)
        {
            GameObject row = new GameObject("ShadowbusFormatDetailsCardRow");
            row.layer = table.gameObject.layer;
            row.transform.SetParent(table.transform, false);
            row.transform.localPosition = Vector3.zero;
            row.transform.localRotation = Quaternion.identity;
            row.transform.localScale = Vector3.one;

            UIWidget rowWidget = row.AddComponent<UIWidget>();
            rowWidget.width = ContentWidth;
            rowWidget.height = CardRowHeight;
            rowWidget.pivot = UIWidget.Pivot.Center;

            float firstX = -(cards.Count - 1) * CardSpacing * 0.5f;
            for (int index = 0; index < cards.Count; index++)
            {
                UIBase_CardManager.CardObjData card = cards[index];
                CardListTemplate template = card.CardObj.GetComponent<CardListTemplate>();
                if (template == null)
                {
                    continue;
                }

                template.SetParentAndResetPos(row.transform);
                UIManager.GetInstance().SetLayerRecursive(
                    template.transform,
                    dialog.ScrollView.gameObject.layer);
                NGUITools.MarkParentAsChanged(card.CardObj);

                // 卡牌预制体可能还带着卡牌加载池自己的 UIPanel（无裁剪）：部件顺着层级
                // 找面板时会先撞上它，从而躲进一个不被滚动面板裁剪的独立面板——这就是
                // 「卡框被裁、卡图不裁」的来源。拆掉这些中间面板再重建归属，部件就会
                // 归入对话框的滚动面板（带裁剪），和文本行、卡框一视同仁。
                UIPanel[] cardPanels =
                    card.CardObj.GetComponentsInChildren<UIPanel>(true);
                foreach (UIPanel cardPanel in cardPanels)
                {
                    Plugin.Logger.LogInfo(
                        $"[FormatDetails] card={card.ids} 正在销毁多余的 panel " +
                        $"'{cardPanel.name}'（clipping={cardPanel.clipping}）。");
                    Destroy(cardPanel);
                }
                foreach (UIWidget widget in
                    template.GetComponentsInChildren<UIWidget>(true))
                {
                    widget.RemoveFromPanel();
                    widget.CreatePanel();
                    widget.MarkAsChanged();
                }

                // 修复：卡图裁剪（2026-10-04 扩展到所有卡）。根因（反编译
                // UIDrawCall.CreateMaterial 实锤）：NGUI 按部件材质的 shader 名找
                // 「裁剪变体」，卡图（_cardTexture，所有卡共用）挂的卡面 shader
                // 没有裁剪变体，NGUI 回落到不带裁剪的普通 shader，所以卡框能裁、
                // 卡图不能——与是否特殊卡无关（此前只裁特殊卡，普通卡全部溢出）。
                // 修法：所有卡的手动逐帧裁剪（LateUpdate 与滚动面板求交，uv+高度
                // 裁掉超出部分）；特殊卡额外走 SetBossRushCardTexture 的专属布局
                // （高 207、y -10.5）。手动裁剪不碰材质，不受卡面材质异步挂载影响。
                CardParameter rowCard = CardMaster
                    .GetInstance(CardMaster.CardMasterId.Default)
                    .GetCardParameterFromId(card.ids);
                bool isTokenCard = rowCard != null && rowCard.IsTokenCard;
                if (isTokenCard)
                {
                    template.SetBossRushCardTexture();
                }
                UITexture cardTexture =
                    CardTextureField?.GetValue(template) as UITexture;
                if (cardTexture != null)
                {
                    _tokenArtCrops.Add(new TokenArtCrop(cardTexture));
                }
                else
                {
                    Plugin.Logger.LogWarning(
                        $"[FormatDetails] card={card.ids} token={isTokenCard} " +
                        "texture=MISSING (no _cardTexture) crop=none");
                }

                template.transform.localPosition = new Vector3(
                    firstX + index * CardSpacing,
                    0f,
                    0f);
                template.SetScale(CardScale);
                template.HideNum();
                template.HideNewLabel();

                UIEventListener listener = template.AddColliderToFrame(1f);
                GameObject cardObject = card.CardObj;
                listener.onClick = _ =>
                {
                    if (cardDetailDialog != null)
                    {
                        cardDetailDialog.OnPushCardDetailOn(cardObject);
                    }
                };
                listener.gameObject.AddMissingComponent<UIDragScrollView>().scrollView =
                    dialog.ScrollView;
            }
        }

        /// <summary>
        /// 卡图裁剪（所有卡）：NGUI 的面板裁剪按「材质 shader 名找裁剪变体」实现，
        /// 卡面 shader 没有裁剪变体，所以手动裁剪——每帧把卡图与滚动面板可视区
        /// 求交，超出部分用 uv + 高度裁掉：只显示可视区内的那部分卡面（上出上裁、
        /// 下出下裁），与卡框的裁剪表现一致。基线几何每帧先还原再计算，滚动时
        /// 不会累积漂移。
        /// </summary>
        private sealed class TokenArtCrop
        {
            internal readonly UITexture Texture;
            internal readonly int BaseHeight;
            internal readonly float BaseLocalY;

            internal TokenArtCrop(UITexture texture)
            {
                Texture = texture;
                BaseHeight = texture.height;
                BaseLocalY = texture.transform.localPosition.y;
            }
        }

        private readonly List<TokenArtCrop> _tokenArtCrops = new List<TokenArtCrop>();

        private void LateUpdate()
        {
            UIPanel panel = dialog != null && dialog.ScrollView != null
                ? dialog.ScrollView.panel
                : null;
            if (panel == null)
            {
                return;
            }

            Vector3[] panelCorners = panel.worldCorners;
            float panelTop = float.MinValue;
            float panelBottom = float.MaxValue;
            foreach (Vector3 corner in panelCorners)
            {
                panelTop = Mathf.Max(panelTop, corner.y);
                panelBottom = Mathf.Min(panelBottom, corner.y);
            }

            foreach (TokenArtCrop crop in _tokenArtCrops)
            {
                UITexture texture = crop.Texture;
                if (texture == null)
                {
                    continue;
                }

                // 先还原基线几何，再按本帧的可视区重新裁。
                texture.enabled = true;
                texture.height = crop.BaseHeight;
                Vector3 localPosition = texture.transform.localPosition;
                localPosition.y = crop.BaseLocalY;
                texture.transform.localPosition = localPosition;
                texture.uvRect = new Rect(0f, 0f, 1f, 1f);

                Vector3[] corners = texture.worldCorners;
                float widgetTop = float.MinValue;
                float widgetBottom = float.MaxValue;
                foreach (Vector3 corner in corners)
                {
                    widgetTop = Mathf.Max(widgetTop, corner.y);
                    widgetBottom = Mathf.Min(widgetBottom, corner.y);
                }

                float fullHeight = widgetTop - widgetBottom;
                if (fullHeight <= 0.01f)
                {
                    continue;
                }

                float visibleTop = Mathf.Min(widgetTop, panelTop);
                float visibleBottom = Mathf.Max(widgetBottom, panelBottom);
                if (visibleTop - visibleBottom <= 0.01f)
                {
                    // 完全滚出面板：整张卡图隐藏（卡框由 NGUI 自己裁）。
                    texture.enabled = false;
                    continue;
                }

                float fraction = (visibleTop - visibleBottom) / fullHeight;
                if (fraction >= 0.999f)
                {
                    continue;
                }

                float visibleCenterWorldY = (visibleTop + visibleBottom) * 0.5f;
                float baseCenterWorldY = (widgetTop + widgetBottom) * 0.5f;
                float worldDeltaY = visibleCenterWorldY - baseCenterWorldY;
                float scaleY = texture.transform.lossyScale.y;
                float localDeltaY = scaleY != 0f ? worldDeltaY / scaleY : 0f;

                texture.height = Mathf.Max(1, Mathf.RoundToInt(crop.BaseHeight * fraction));
                Vector3 croppedPosition = texture.transform.localPosition;
                croppedPosition.y = crop.BaseLocalY + localDeltaY;
                texture.transform.localPosition = croppedPosition;
                texture.uvRect = new Rect(
                    0f,
                    (visibleBottom - widgetBottom) / fullHeight,
                    1f,
                    fraction);
            }
        }

        private void RefreshLayout(bool resetPosition)
        {
            table.repositionNow = true;
            table.Reposition();
            dialog.ScrollView.panel.RebuildAllDrawCalls();
            dialog.SetScrollViewActive(true);
            StartCoroutine(RefreshScrollViewNextFrame(resetPosition));
        }

        private IEnumerator RefreshScrollViewNextFrame(bool resetPosition)
        {
            yield return null;
            if (dialog == null || dialog.ScrollView == null)
            {
                yield break;
            }
            table.Reposition();
            if (resetPosition)
            {
                dialog.ScrollView.ResetPosition();
            }
            dialog.ScrollView.UpdateScrollbars(true);
        }

        private void OnDestroy()
        {
            StopAllCoroutines();
            if (loadedAssetPaths.Count > 0)
            {
                Toolbox.ResourcesManager.RemoveAssetGroup(loadedAssetPaths);
                loadedAssetPaths.Clear();
            }
            loadedCards.Clear();
        }

        private static string BuildGeneralRulesText(CustomFormatDefinition format)
        {
            return string.Join("\n", new[]
            {
                "卡组总张数：" + (format.DeckSizeLimit.HasValue
                    ? $"固定 {format.DeckSizeLimit.Value} 张"
                    : "无限制"),
                "同名普通卡：" + DescribeLimit(format.SameCardLimit),
                "特殊卡总数：" + DescribeLimit(format.TokenCardTotalLimit),
                "同名特殊卡：" + DescribeLimit(format.TokenSameCardLimit),
                "职业数上限：" + (format.MaxClassCount.HasValue
                    ? $"最多 {format.MaxClassCount.Value} 个"
                    : "无限制"),
                "副职业卡总数：" + DescribeLimit(format.OffClassCardLimit),
                "双方初始生命：" + (format.MaxLife.HasValue
                    ? $"{format.MaxLife.Value} 点"
                    : "默认 20 点"),
                "双方开局PP点：" + (format.StartPp.HasValue
                    ? $"{format.StartPp.Value} 费"
                    : "默认 1 费"),
                "后攻PP点补偿：" + (format.SecondPlayerPpCompensation == true ? "开启" : "关闭"),
                "先攻EP点补偿：" + (format.FirstPlayerEpCompensation == true ? "开启" : "关闭")
            });
        }

        private static string DescribeLimit(int? limit)
        {
            return limit.HasValue
                ? $"\u6700\u591a {limit.Value} \u5f20"
                : "\u65e0\u9650\u5236";
        }
    }
}
