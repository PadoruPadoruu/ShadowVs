using System;
using System.Collections.Generic;
using UnityEngine;
using Wizard;
using Wizard.DeckCardEdit;

namespace Shadowbus
{
    // 「卡牌去重 / 关闭去重」这一对标签（卡组编辑页 + 卡牌一览页）。
    // 机制照抄引擎（读 IL 得来，不要猜）：
    //
    //  DeckCardEditUI（卡组编辑）ChangeCraftMode(bool isCraft)：
    //      m_craftOnBtn.normalSprite  = isCraft ? CRAFT_BTN_RIGHT_ON : CRAFT_BTN_RIGHT_OFF;
    //      m_craftOffBtn.normalSprite = isCraft ? CRAFT_BTN_LEFT_OFF : CRAFT_BTN_LEFT_ON;
    //      PlaySe(15) + 切列表                       <- 我们只抄贴图那一半
    //
    //  CardAllListUI（卡牌一览）GotoCardCraft() / GotoCardList()：
    //      选中的按钮   normalSprite = 自己的 pressedSprite;
    //      未选中的按钮 normalSprite = 自己的 disabledSprite;
    //      PlaySe(15) + SwitchFilter()               <- 由我们调用它，音效与重建都归它
    //
    // 两个页面用的是**不同的美术**：把卡组编辑页的图名套到卡牌一览页上会出现「转 180 度」的样子。
    //
    // NGUI：UIButton.set_normalSprite 只在 mState == Normal 时重绘，所以赋完值要 SetState(Normal, true)。
    internal static class CardDedupUi
    {
        private static float _nextSweepAt;
        private static readonly HashSet<int> Wired = [];
        private static readonly HashSet<int> EnginePressDropped = [];

        internal static void Tick()
        {
            if (Time.realtimeSinceStartup < _nextSweepAt)
            {
                return;
            }

            _nextSweepAt = Time.realtimeSinceStartup + 0.1f;

            try
            {
                foreach (DeckCardEditUI page in UnityEngine.Object.FindObjectsOfType<DeckCardEditUI>())
                {
                    ApplyDeckEdit(page);
                }

                foreach (CardAllListUI page in UnityEngine.Object.FindObjectsOfType<CardAllListUI>())
                {
                    ApplyCardList(page);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[Dedup] 扫描失败：{exception.Message}");
            }
        }

        // ---------------------------------------------------------------- 卡组编辑页

        private static void ApplyDeckEdit(DeckCardEditUI page)
        {
            UIButton off = Field<UIButton>(page, "m_craftOffBtn");   // 左 = 原「所持卡牌」
            UIButton on = Field<UIButton>(page, "m_craftOnBtn");     // 右 = 原「制作模式」

            KeepLabel(off, CnTextOverrides.Ui("卡牌去重", "卡牌去重"));
            KeepLabel(on, CnTextOverrides.Ui("关闭去重", "關閉去重"));

            WireOnce(off, true);
            WireOnce(on, false);
            ApplyDeckEditHighlight(off, on);
        }

        private static void ApplyDeckEditHighlight(UIButton off, UIButton on)
        {
            bool craft = !CardDedupFilter.Enabled;   // 关闭去重 = 原「制作模式」
            Set(off, Constant(craft ? "CRAFT_BTN_LEFT_OFF" : "CRAFT_BTN_LEFT_ON"));
            Set(on, Constant(craft ? "CRAFT_BTN_RIGHT_ON" : "CRAFT_BTN_RIGHT_OFF"));
        }

        // ---------------------------------------------------------------- 卡牌一览页

        private static void ApplyCardList(CardAllListUI page)
        {
            UIButton list = Field<UIButton>(page, "BtnCardList");
            UIButton craft = Field<UIButton>(page, "BtnCardCraft");

            KeepLabel(list, CnTextOverrides.Ui("卡牌去重", "卡牌去重"));
            KeepLabel(craft, CnTextOverrides.Ui("关闭去重", "關閉去重"));

            WireOnce(list, true);
            WireOnce(craft, false);
            ApplyCardListHighlight(list, craft);
        }

        private static void ApplyCardListHighlight(UIButton list, UIButton craft)
        {
            DropEnginePress(list);
            DropEnginePress(craft);

            // 照抄 GotoCardCraft / GotoCardList：选中用 pressedSprite，未选中用 disabledSprite。
            bool dedupOn = CardDedupFilter.Enabled;
            Set(list, dedupOn ? list.pressedSprite : list.disabledSprite);
            Set(craft, dedupOn ? craft.disabledSprite : craft.pressedSprite);
        }

        /// <summary>
        /// 卡牌一览页的引擎点击挂在 UIEventListener.onPress 上，而 onPress 在**按下瞬间**就触发，
        /// 比我们的点击处理（抬起时）早一步：引擎会先用**旧的**去重状态切模式并重建列表，接着它的
        /// IsCraft 守卫还会让下一次点击直接返回（表现为"要按两次""第二次没音效"）。
        /// 摘掉它，让每次点击只剩一条路径：我们先设去重状态，再调引擎自己的 GotoCard*。
        /// </summary>
        private static void DropEnginePress(UIButton button)
        {
            if (button == null)
            {
                return;
            }

            try
            {
                UIEventListener listener = UIEventListener.Get(button.gameObject);
                if (listener == null || listener.onPress == null)
                {
                    return;
                }

                listener.onPress = null;
                if (EnginePressDropped.Add(button.GetInstanceID()))
                {
                    Plugin.Logger.LogDebug($"[Dedup] 已摘除卡牌一览页 {button.name} 的引擎 onPress 处理（改为单一路径）");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[Dedup] 移除 onPress 失败：{exception.Message}");
            }
        }

        // ---------------------------------------------------------------- 共用

        /// <summary>
        /// 点击音效归谁：两个页面的切换方法里都有 PlaySe(15)（SYS_TOGGLE_ON）。
        /// 卡牌一览页由我们的点击处理调用 GotoCard*，音效就是它播的，我们绝不能再播（否则双响）。
        /// 卡组编辑页的引擎处理在，但它可能在 IsLoading 时提前返回而不播音效，那种情况由我们补一次。
        /// </summary>
        private static bool EnginePlaysSeItself(UIButton button)
        {
            try
            {
                UIEventListener listener = UIEventListener.Get(button.gameObject);
                bool hasClick = listener != null && listener.onClick != null;

                if (FindPage<CardAllListUI>(button) != null)
                {
                    return true;
                }

                if (!hasClick)
                {
                    return false;
                }

                DeckCardEditUI deckPage = FindPage<DeckCardEditUI>(button);
                if (deckPage != null)
                {
                    object loading = HarmonyLib.AccessTools.PropertyGetter(deckPage.GetType(), "IsLoading")?.Invoke(deckPage, null);
                    if (loading is bool deckLoading && deckLoading)
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static T FindPage<T>(UIButton button) where T : Component
        {
            try
            {
                T page = button.GetComponentInParent<T>();
                if (page != null)
                {
                    return page;
                }

                T[] found = UnityEngine.Object.FindObjectsOfType<T>();
                return found != null && found.Length > 0 ? found[0] : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Set(UIButton button, string sprite)
        {
            if (button == null)
            {
                return;
            }

            if (string.IsNullOrEmpty(sprite))
            {
                Plugin.Logger.LogWarning($"[Dedup] Set({button.name}) 跳过：图名为空");
                return;
            }

            // 和**实际渲染出来**的图比，而不是和存着的 normalSprite 比。
            string rendered = button.mSprite != null ? button.mSprite.spriteName : null;
            if (string.Equals(rendered, sprite, StringComparison.Ordinal) &&
                string.Equals(button.normalSprite, sprite, StringComparison.Ordinal))
            {
                // 已经对了就不动：这样 0.1 秒的巡检能修好引擎 onOpen 重置的图，又不会每帧重写导致闪烁。
                return;
            }

            button.normalSprite = sprite;
            button.SetState(UIButtonColor.State.Normal, true);

            // NGUI 的 set_normalSprite 在 Hover/Pressed 时只存不重绘，这里直接写到控件上并标脏。
            if (button.mSprite != null)
            {
                button.mSprite.spriteName = sprite;
                button.mSprite.MarkAsChanged();
            }
        }

        private static T Field<T>(object page, string fieldName) where T : class
        {
            try
            {
                return HarmonyLib.AccessTools.Field(page.GetType(), fieldName)?.GetValue(page) as T;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Constant(string fieldName)
        {
            try
            {
                return HarmonyLib.AccessTools.Field(typeof(DeckCardEditUI), fieldName)?.GetValue(null) as string;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void KeepLabel(UIButton button, string label)
        {
            if (button == null)
            {
                return;
            }

            try
            {
                UILabel text = button.GetComponentInChildren<UILabel>(true);
                if (text != null && text.text != label)
                {
                    text.text = label;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[Dedup] 标签处理失败：{exception.Message}");
            }
        }

        /// <summary>追加一个点击处理（绝不 Clear：音效与按下表现都在这个列表里）。</summary>
        private static void WireOnce(UIButton button, bool enableDedup)
        {
            if (button == null || !Wired.Add(button.GetInstanceID()))
            {
                return;
            }

            try
            {
                button.onClick.Add(new EventDelegate(() =>
                {
                    if (!EnginePlaysSeItself(button))
                    {
                        try
                        {
                            GameMgr.GetIns().GetSoundMgr().PlaySe(Se.TYPE.SYS_TOGGLE_ON, false);
                        }
                        catch (Exception soundException)
                        {
                            Plugin.Logger.LogDebug($"[Dedup] PlaySe 失败：{soundException.Message}");
                        }
                    }

                    try
                    {
                        CardDedupFilter.SetEnabled(enableDedup);
                    }
                    catch (Exception exception)
                    {
                        Plugin.Logger.LogWarning($"[Dedup] 切换失败：{exception.Message}");
                    }

                    // 去重状态先设好，再让引擎自己切模式：它的重建就会用上新状态，音效也由它播。
                    try
                    {
                        CardAllListUI cardPage = FindPage<CardAllListUI>(button);
                        if (cardPage != null)
                        {
                            string modeMethod = enableDedup ? "GotoCardList" : "GotoCardCraft";
                            HarmonyLib.AccessTools.Method(typeof(CardAllListUI), modeMethod)?.Invoke(cardPage, null);
                        }
                    }
                    catch (Exception modeException)
                    {
                        Plugin.Logger.LogWarning($"[Dedup] 引擎模式切换失败：{modeException.Message}");
                    }
                }));
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Dedup] 挂钩失败：{exception.Message}");
            }
        }
    }
}
