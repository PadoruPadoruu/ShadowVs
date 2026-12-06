using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shadowbus
{
    /// <summary>
    /// 语言切换界面（2026-09-28 定稿）：
    /// - **文字语言**只给玩家两个选项，且选项名恒定显示英文：
    ///   「Traditional Chinese」/「Simplified Chinese」（其余 Eng/Kor/Fre/Ita/Ger/Spa/Jpn 照旧隐藏）。
    /// - **语音语言**栏本来就只有日文一项，其显示名恒定改为英文「Japanese」。
    ///
    /// 做法：对话框打开时把 <c>Global.LanguagePropList</c> 换成两项版本（LangType/Name/Font
    /// 与原版完全一致，只把 DisplayName 换成英文）并**常驻保留**——确认弹窗、语音视图名
    /// 都是在对话框关闭后才查这张表，临时换会在确认框里变回中文。两项都保留原字体与
    /// 系统语言名，字体查询、语音表查询不受影响；被隐藏的六种语言本来就无法再被选中。
    ///
    /// 语音视图名走 <c>GetVoiceLanguageViewText</c> 的 postfix：语音为 Jpn 时直接给
    /// 「Japanese」，不查 systemtext（那条 key 的值会随界面语言变中日写法）。
    /// </summary>
    internal static class LanguageSelectionPatches
    {
        [HarmonyPatch(typeof(SwitchLanguage), "CreateSwitchLanguageDialog")]
        [HarmonyPrefix]
        private static void CreateSwitchLanguageDialog_Prefix()
        {
            try
            {
                Global.LanguagePropList = new Global.LanguageProps[2]
                {
                    new Global.LanguageProps("Cht", "ChineseTraditional", "DFPT_W7_0", "Traditional Chinese"),
                    new Global.LanguageProps("Chs", "ChineseSimplified", "DFGBWB7-900", "Simplified Chinese"),
                };
            }
            catch (Exception exception)
            {
                // 界面相关改动不能把对话框弄崩：出错就原样显示。
                Plugin.Logger?.LogWarning($"[Language] 无法重建语言列表：{exception.Message}");
            }
        }

        [HarmonyPatch(typeof(SwitchLanguage), "GetVoiceLanguageViewText")]
        [HarmonyPostfix]
        private static void GetVoiceLanguageViewText_Postfix(string voiceKey, ref string __result)
        {
            if (voiceKey == "Jpn")
            {
                __result = "Japanese";
            }
        }
    }
}
