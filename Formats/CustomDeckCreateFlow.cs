using System.Collections.Generic;
using HarmonyLib;
using Wizard;
using Wizard.DeckCardEdit;

namespace Shadowbus
{
    /// <summary>
    /// 接通原版「新建卡组 → 职业选择页 → 编辑器」链路（离线）。
    ///
    /// 原版新建是纯本地流程：DeckCreateMenuUI 的新建按钮 → ClassSelectionPage
    /// 选职业（DeckEdit 模式，无网络任务）→ ClassSet 记录职业 → 切进
    /// DeckCardEdit 页面。但编辑器页面吃的是静态的 CurrentDeckData，原版
    /// 在线模式由服务器预分配的空槽卡组充当这个对象；离线列表里没有空槽，
    /// 也就没有任何人准备它。这里补上这一环：点过「新建」后，职业确定时
    /// 按所选职业构造 DeckData（内存对象，deck_no 取现有文件最大号 + 1），
    /// 交给 SetDeckEditParameter——卡组职业 = 新建时选的职业本身。
    ///
    /// 不保存的卡组不落任何文件：保存走 DeckUpdateTask（Offlinizer 拦截，
    /// 文件不存在时新建落盘），返回列表则内存对象自然丢弃。
    /// 此前的「自动补占位空卡组 + 编辑器内职业弹窗」机制已按用户要求整体移除。
    /// </summary>
    internal static class CustomDeckCreateFlow
    {
        internal static bool PendingNewDeck { get; private set; }

        [HarmonyPatch(typeof(DeckCreateMenuUI), "OnClickCreateNew")]
        [HarmonyPrefix]
        private static void DeckCreateMenuUI_OnClickCreateNew_Prefix()
        {
            PendingNewDeck = true;
        }

        [HarmonyPatch(
            typeof(ClassSelectionPage),
            "OnDecideClassDeckEditMode",
            new[] { typeof(MyRotationInfo) })]
        [HarmonyPostfix]
        private static void ClassSelectionPage_OnDecideClassDeckEditMode_Postfix()
        {
            if (!PendingNewDeck)
            {
                return;
            }
            PendingNewDeck = false;

            if (DeckCardEditUI.ClassSet == null)
            {
                return;
            }
            int classId = (int)DeckCardEditUI.ClassSet.MainClass;
            if (classId < 1 || classId > 8)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 新建卡组流程：所选职业超出范围 " +
                    $"{classId}.");
                return;
            }

            // 新建菜单的赛制选择器写的就是这个上下文；SetDeckEditParameter 的
            // postfix 会按磁盘文件的 format_id 重置它（新卡组还没有文件，必然
            // 回落 unlimited），所以先捕获、设置完再恢复。
            string selectedFormatId = CustomFormatContext.DeckEditFormatId;

            DeckData deck = new DeckData(Format.Unlimited, DeckAttributeType.CustomDeck);
            deck.SetDeckID(CustomDeckStore.AllocateNewDeckNo());
            deck.SetDeckName("");
            deck.SetDeckClassID(classId);
            deck.SetDeckSubClassID(10);
            deck.SetDeckSleeveID(3000011L);
            deck.SetDeckIsComplete(true);
            deck.SetCardIdList(new List<int>());
            DeckCardEditUI.SetDeckEditParameter(deck, null);
            CustomFormatContext.DeckEditFormatId = CustomFormats.Get(selectedFormatId).Id;
            Plugin.Logger.LogInfo(
                $"[CustomFormats] 新卡组 {deck.GetDeckID()} 已创建，职业为 " +
                $"{classId}，赛制为 {CustomFormatContext.DeckEditFormatId}；" +
                "仅在保存时才会持久化。");
        }
    }
}
