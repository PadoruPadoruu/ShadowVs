using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Wizard;
using Wizard.DeckCardEdit;

namespace Shadowbus
{
    internal static class CustomFormatDeckEditRules
    {
        [HarmonyPatch(
            typeof(CardBundleController),
            "DECK_CARD_NUM_EDIT_MAX",
            MethodType.Getter)]
        [HarmonyPrefix]
        private static bool CardBundleController_DECK_CARD_NUM_EDIT_MAX_Prefix(
            ref int __result)
        {
            if (!ShouldValidate())
            {
                return true;
            }

            __result = GetDeckSizeLimit();
            return false;
        }

        [HarmonyPatch(
            typeof(CardBundleController),
            nameof(CardBundleController.InsertToSelectionArea))]
        [HarmonyPrefix]
        private static bool CardBundleController_InsertToSelectionArea_Prefix(
            CardBundleController __instance,
            CardObject card,
            ref int __result)
        {
            if (card == null || !ShouldValidate())
            {
                return true;
            }

            List<int> candidate = new List<int>(
                __instance.SelectionAreaList.IdList);
            candidate.Add(card.CardId);
            if (Validate(__instance, candidate))
            {
                return true;
            }

            __result = -1;
            return false;
        }

        [HarmonyPatch(typeof(DeckCardEditUI), "AddCardForSwipe")]
        [HarmonyPrefix]
        private static bool DeckCardEditUI_AddCardForSwipe_Prefix(
            DeckCardEditUI __instance,
            int cardNo)
        {
            if (!ShouldValidate())
            {
                return true;
            }

            CardBundleController controller = __instance._deckCardBundle;
            List<int> candidate = new List<int>(
                controller.SelectionAreaList.IdList);
            candidate.Add(cardNo);
            return Validate(controller, candidate);
        }

        [HarmonyPatch(typeof(DeckSave), nameof(DeckSave.Start))]
        [HarmonyPrefix]
        private static bool DeckSave_Start_Prefix(
            DeckSave __instance,
            DeckSave.Option option)
        {
            if (!ShouldValidate() || option?.CardIds == null)
            {
                return true;
            }

            CustomFormatDefinition definition = CustomFormatContext.DeckEditFormat;
            IFormatBehavior formatBehavior = FormatBehaviorManager.Create(
                option.Format,
                option.ConventionDeckList);
            CardMaster cardMaster = CardMaster.GetInstance(formatBehavior.CardMasterId);
            int deckClassId = option.ClassType >= 1 && option.ClassType <= 8
                ? option.ClassType
                : 0;
            if (CustomFormats.IsDeckCompliant(
                option.CardIds,
                definition,
                deckClassId,
                cardMaster,
                out CustomFormatViolation violation,
                exactDeckSize: false))
            {
                return true;
            }

            ShowViolation(
                "无法保存卡组",
                definition,
                violation,
                cardMaster);
            Plugin.Logger.LogInfo(
                $"[CustomFormats] 拒绝保存卡组 {option.DeckId}，所属 " +
                $"{definition.Id}：{violation.ToLogMessage()}。");
            __instance.Destroy();
            return false;
        }

        [HarmonyPatch(typeof(DeckSave), nameof(DeckSave.Start))]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> DeckSave_Start_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            return ReplaceNativeDeckSizeLimit(instructions, nameof(DeckSave.Start));
        }

        // 自定义赛制保存时跳过所有原版警告/确认弹窗（不足 40 张、41 张以上、限制卡
        // 提示等），直接按「确定」续存；赛制自己的违规拦截（ShowViolation）在
        // DeckSave.Start 的前缀里已经先行处理，不受影响。
        [HarmonyPatch(typeof(DeckSave), "CreateSaveConfirmDialog")]
        [HarmonyPrefix]
        private static bool DeckSave_CreateSaveConfirmDialog_Prefix(DeckSave __instance)
        {
            if (!ShouldValidate())
            {
                return true;
            }

            AccessTools.Method(typeof(DeckSave), "CheckNewDeckBeforeSave")
                ?.Invoke(__instance, null);
            return false;
        }

        [HarmonyPatch(typeof(DeckSave), "SaveRequest")]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> DeckSave_SaveRequest_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            return ReplaceNativeDeckSizeLimit(instructions, "SaveRequest");
        }

        // 赛制文件更新后，已保存的卡组可能不再合规（张数调整、禁卡表变动等）：
        // 进编辑器时给一次性提示，判定与卡组列表封面的警告同源（按精确张数），
        // **全部违规一起列出**（多张卡各占一行），修复或赛制改回后不再弹出。
        [HarmonyPatch(typeof(DeckCardEditUI), nameof(DeckCardEditUI.onFirstStart))]
        [HarmonyPostfix]
        private static void DeckCardEditUI_OnFirstStart_ComplianceHintPostfix(
            DeckCardEditUI __instance)
        {
            if (!ShouldValidate())
            {
                return;
            }
            DeckData deck = DeckCardEditUI.CurrentDeckData;
            if (deck == null || deck.IsNoCard())
            {
                return;
            }
            CustomFormatDefinition definition = CustomFormatContext.DeckEditFormat;
            CardMaster cardMaster = CardMaster.GetInstanceForBattle();
            List<CustomFormatViolation> violations = CustomFormats.CollectViolations(
                deck.GetCardIdList(),
                definition,
                GetDeckClassId(),
                cardMaster);
            if (violations.Count == 0)
            {
                return;
            }

            Plugin.Logger.LogInfo(
                $"[CustomFormats] 卡组 {deck.GetDeckID()} 不再符合 " +
                $"{definition.Id}：" +
                string.Join(" | ", violations.Select(item => item.ToLogMessage())) + ".");
            __instance.StartCoroutine(
                ShowComplianceHintNextFrame(definition, violations, cardMaster));
        }

        private static IEnumerator ShowComplianceHintNextFrame(
            CustomFormatDefinition definition,
            List<CustomFormatViolation> violations,
            CardMaster cardMaster)
        {
            yield return null;
            UIManager uiManager = UIManager.GetInstance();
            if (uiManager == null || uiManager.isOpenDialog())
            {
                yield break;
            }
            DialogBase dialog = uiManager.CreateDialogClose(false, false);
            dialog.SetSize(DialogBase.Size.M);
            dialog.SetTitleLabel(CnTextOverrides.Ui("卡组不符合赛制", "卡組不符合賽制"));
            dialog.SetText(
                "该卡组当前不满足「" + definition.LocalizedDisplayName + "」的规则：\n" +
                string.Join(
                    "\n",
                    violations.Select(item =>
                        CustomFormatViolationText.Describe(item, cardMaster))),
                true);
            dialog.SetButtonLayout(DialogBase.ButtonLayout.OkBtn);
        }

        private static bool ShouldValidate()
        {
            return DeckCardEditUI.CurrentDeckData != null &&
                DeckCardEditUI.CurrentDeckData.DeckAttributeType ==
                    DeckAttributeType.CustomDeck &&
                DeckCardEditUI.EditDeckFormat == Format.Unlimited &&
                DeckCardEditUI._conventionDeckList == null;
        }

        private static bool Validate(
            CardBundleController controller,
            IEnumerable<int> candidate)
        {
            CustomFormatDefinition definition = CustomFormatContext.DeckEditFormat;
            CardMaster cardMaster = CardMaster.GetInstance(
                controller.FormatBehavior.CardMasterId);
            if (CustomFormats.IsDeckCompliant(
                candidate,
                definition,
                GetDeckClassId(),
                cardMaster,
                out CustomFormatViolation violation,
                exactDeckSize: false))
            {
                return true;
            }

            ShowViolation("无法加入卡牌", definition, violation, cardMaster);
            Plugin.Logger.LogInfo(
                $"[CustomFormats] 已拒绝针对 {definition.Id} 的卡组编辑 " +
                $"(deckNo={DeckCardEditUI.CurrentDeckData?.GetDeckID()}, mainClass={GetDeckClassId()}): " +
                violation.ToLogMessage() + ".");
            return false;
        }

        private static int GetDeckClassId()
        {
            DeckData deck = DeckCardEditUI.CurrentDeckData;
            if (deck == null)
            {
                return 0;
            }

            // 运行时职业与存储 class_id 同源（新建流程会同时写两处）；
            // 运行时读不到时回查磁盘。
            int classId = deck.GetDeckClassID();
            if (classId >= 1 && classId <= 8)
            {
                return classId;
            }
            return CustomDeckStore.GetDeckClassId(deck.GetDeckID());
        }

        private static void ShowViolation(
            string title,
            CustomFormatDefinition definition,
            CustomFormatViolation violation,
            CardMaster cardMaster)
        {
            UIManager uiManager = UIManager.GetInstance();
            if (uiManager == null || uiManager.isOpenDialog())
            {
                return;
            }

            DialogBase dialog = uiManager.CreateDialogClose(false, false);
            dialog.SetSize(DialogBase.Size.M);
            dialog.SetTitleLabel(title);
            dialog.SetText(BuildMessage(definition, violation, cardMaster), true);
            dialog.SetButtonLayout(DialogBase.ButtonLayout.OkBtn);
        }

        private static int GetDeckSizeLimit()
        {
            // 编辑 / 保存允许超出赛制张数 15 张（用户要求），例如摩登最多编到 65 张。
            int? limit = CustomFormatContext.DeckEditFormat.DeckSizeLimit;
            return limit.HasValue ? limit.Value + CustomFormats.DeckSizeEditOvershoot : int.MaxValue;
        }

        // 卡组编辑界面「0/40」的分母：原生来自 FormatBehavior.DeckCardNumMax（自定义卡组
        // 走 Format.Unlimited 承载，恒为 40）。编辑自定义赛制卡组且赛制定义了
        // deckSizeLimit 时改读赛制值；未定义（无限赛制）保持原样。
        [HarmonyPatch(
            typeof(Wizard.UnlimitedFormatBehavior),
            nameof(Wizard.UnlimitedFormatBehavior.DeckCardNumMax),
            MethodType.Getter)]
        [HarmonyPrefix]
        private static bool UnlimitedFormatBehavior_DeckCardNumMax_Prefix(ref int __result)
        {
            if (!ShouldValidate())
            {
                return true;
            }
            int? limit = CustomFormatContext.DeckEditFormat.DeckSizeLimit;
            if (!limit.HasValue)
            {
                return true;
            }
            __result = limit.Value;
            return false;
        }

        private static IEnumerable<CodeInstruction> ReplaceNativeDeckSizeLimit(
            IEnumerable<CodeInstruction> instructions,
            string methodName)
        {
            int replacementCount = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (LoadsInteger(instruction, 50))
                {
                    replacementCount++;
                    yield return new CodeInstruction(
                            OpCodes.Call,
                            AccessTools.Method(
                                typeof(CustomFormatDeckEditRules),
                                nameof(GetNativeSaveDeckSizeLimit)))
                        .MoveLabelsFrom(instruction)
                        .MoveBlocksFrom(instruction);
                    continue;
                }

                yield return instruction;
            }

            if (replacementCount != 1)
            {
                Plugin.Logger.LogWarning(
                    $"[CustomFormats] 预期 DeckSave.{methodName} 中有一处原生卡组大小上限，" +
                    $"但实际改变了 {replacementCount} 处。");
            }
        }

        private static int GetNativeSaveDeckSizeLimit()
        {
            return ShouldValidate() ? GetDeckSizeLimit() : 50;
        }

        // ---------------------------------------------------------------------------
        // 原版警告的替换：原版按 40 张判断卡组的「可用性」（张数不足 / 41 张以上等），
        // 50 张的摩登卡组会被原版判定成不可用并弹原版警告。这里两步替换：
        //   1. GetUnusableReason 里的 40 改成卡组所属赛制的 deckSizeLimit，
        //      让原版的可用性判定按赛制张数来；
        //   2. DeckUI 的警告文本对自定义卡组改写：有赛制违规 → 赛制文案；
        //      没有违规 → 不显示任何警告。
        // ---------------------------------------------------------------------------

        /// <summary>GetUnusableReason 的转译调用点：自定义卡组返回赛制张数，其余返回 40。</summary>
        private static int GetCustomDeckSizeLimit(DeckData deck)
        {
            if (deck != null &&
                deck.DeckAttributeType == DeckAttributeType.CustomDeck &&
                deck.Format == Format.Unlimited)
            {
                int? limit = CustomFormats.Get(
                    CustomDeckStore.GetDeckFormatId(deck.GetDeckID())).DeckSizeLimit;
                if (limit.HasValue)
                {
                    return limit.Value;
                }
            }
            return 40;
        }

        [HarmonyPatch(typeof(DeckData), "GetUnusableReason")]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> DeckData_GetUnusableReason_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            int replacementCount = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (LoadsInteger(instruction, 40))
                {
                    replacementCount++;
                    yield return new CodeInstruction(
                            OpCodes.Ldarg_0)
                        .MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(
                        OpCodes.Call,
                        AccessTools.Method(
                            typeof(CustomFormatDeckEditRules),
                            nameof(GetCustomDeckSizeLimit)));
                    continue;
                }

                yield return instruction;
            }

            if (replacementCount != 2)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 预期 DeckData.GetUnusableReason 中有两处原生卡组大小字面量，" +
                    $"但实际改变了 {replacementCount} 处。");
            }
        }

        /// <summary>
        /// DeckUI 行内的警告替换（统一封面提示）：自定义卡组一律先隐藏原版警告，
        /// 再按卡组所属赛制重新判定——张数、禁卡、职业数等**任何一项**不满足就
        /// 显示同一条简洁文案（具体违规细节在进入卡组编辑页时统一列出），不冗余。
        /// </summary>
        internal static void OverrideDeckWarning(DeckUI deckUI, DeckData deck)
        {
            if (deckUI == null || deck == null ||
                deck.DeckAttributeType != DeckAttributeType.CustomDeck ||
                deck.Format != Format.Unlimited ||
                deck.IsNoCard())
            {
                return;
            }

            deckUI._warningSprite.gameObject.SetActive(false);
            int warningClassId = CustomDeckStore.GetDeckClassId(deck.GetDeckID());
            if (warningClassId < 1 || warningClassId > 8)
            {
                int runtimeClassId = deck.GetDeckClassID();
                if (runtimeClassId >= 1 && runtimeClassId <= 8)
                {
                    warningClassId = runtimeClassId;
                }
            }
            CustomFormatDefinition definition = CustomFormats.Get(
                CustomDeckStore.GetDeckFormatId(deck.GetDeckID()));
            List<CustomFormatViolation> violations = CustomFormats.CollectViolations(
                deck.GetCardIdList(),
                definition,
                warningClassId,
                CardMaster.GetInstanceForBattle());
            if (violations.Count == 0)
            {
                return;
            }

            Plugin.Logger.LogInfo(
                $"[CustomFormats] 卡组 {deck.GetDeckID()} 违反 {definition.Id}：" +
                string.Join(" | ", violations.Select(item => item.ToLogMessage())));
            deckUI._warningSprite.gameObject.SetActive(true);
            deckUI._warningLabel.overflowMethod = UILabel.Overflow.ShrinkContent;
            deckUI._warningLabel.maxLineCount = 1;
            deckUI._warningLabel.text =
                "不满足「" + definition.LocalizedDisplayName + "」的要求";
        }

        private static bool LoadsInteger(CodeInstruction instruction, int value)
        {
            if (instruction.opcode == OpCodes.Ldc_I4 ||
                instruction.opcode == OpCodes.Ldc_I4_S)
            {
                return Convert.ToInt32(instruction.operand) == value;
            }
            return false;
        }

        private static string BuildMessage(
            CustomFormatDefinition definition,
            CustomFormatViolation violation,
            CardMaster cardMaster)
        {
            return $"该操作不符合「{definition.LocalizedDisplayName}」的规则。\n" +
                CustomFormatViolationText.Describe(violation, cardMaster);
        }
    }
}
