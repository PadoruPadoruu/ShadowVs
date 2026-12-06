using System;
using System.Collections.Generic;
using Cute;
using HarmonyLib;
using UnityEngine;

namespace Shadowbus
{
    /// <summary>
    /// 统一字库选择器 + 「字体」选项 UI。
    ///
    /// 字体侧：游戏原生的字体链路只有一条，全部汇到 <c>Global.GAME_FONT</c>：
    /// <list type="number">
    ///   <item><c>FontChanger.getFont()</c> 决定字库名（读 savedata <c>LANG_FONT</c>，缺省按当前语言查
    ///         <c>Global.LanguagePropList[i].Font</c>：Eng/Fre/Ita/Ger/Spa→TT0818M、Kor→2002L、
    ///         Cht→DFPT_W7_0、Chs→DFGBWB7-900，日文/兜底→A-OTF-KaiminTuStd-Bold）；</item>
    ///   <item><c>FontChange</c> / <c>FontTryChangePersistant</c> 用它拼出 <c>font_&lt;名&gt;.unity3d</c>
    ///         缓存后加载 <c>Font/&lt;名&gt;</c>，写进 <c>Global.GAME_FONT</c>；</item>
    ///   <item>每个 <c>UILabel.InitializeFont()</c> 在 <c>OnInit</c> 时把 <c>trueTypeFont</c> 换成
    ///         <c>Global.GAME_FONT</c>（<c>bitmapFont == null</c> 时）。</item>
    /// </list>
    /// 这里只把名字钉成用户选的那一款，其余交给游戏自己的原生加载路径 —— 不做运行时字体对象替换。
    ///
    /// UI 侧：在「切换语言」对话框（预制体 <c>DialogSwitchLanguage</c>，在
    /// <c>Shadowverse_Data\resources.assets</c> 里）插一行「字体」。行序是
    /// <b>文字 / 字体 / 语音</b>：新行顶掉原来第 2 行的位置，「语音」被挤到第 3 行。
    /// 实测布局（localPosition，父节点 DialogSwitchLanguage）与改造后：
    /// <code>
    ///                       原版     改造后   说明
    /// TextLanguage          +151     +171    第 1 行「文字」
    /// (新) ShadowbusFontRow    -      +109    第 2 行「字体」（克隆 TextLanguage）
    /// SoundLanguage          +79      +47     第 3 行「语音」
    ///   └ LineObj            -38      -38     （世界 +41 → +9 分割线；是语音行的子节点，自动跟随）
    /// TitleLayout/Caution     +8      -24     「繁體中文僅對應日文語音……」，跟语音行一起下移
    /// </code>
    /// 行距由原版 72 收到 <c>RowPitchTarget</c>=62，第 1 行再抬高 <c>RaiseFirstRow</c>=20；
    /// 三行因此更紧凑，说明与分割栏整体抬高 32 单位（改之前它们被 OK/取消按钮压着）。
    /// 新行是 <c>TextLanguage</c> 的克隆 —— 它没有 LineObj，克隆出来不会多一条分割线。
    ///
    /// 生效时机与文字/语音**完全一致**：行里选完只写「待确认」值并刷新这一行，不落盘、不即时换肤；
    /// 点对话框的「确定」→ <c>ChangeLanguage</c>（此时才写 savedata）→ <c>decideCallback</c> 里
    /// <c>SoftwareReset.exec()</c> 重启 → 重启后 <c>getFont()</c> 取到新字库。
    /// 另外补了一刀 <c>IsSameCurrentLanguage</c>：只改字体、语言没动时原方法会判定「没变化」
    /// ⇒ 不弹确认框也不重启，字体就白选了。
    /// </summary>
    internal static class NativeFontSelector
    {
        /// <summary>默认统一字库的 Font 资源名（= a\font_fzbwks.unity3d 里的对象名）。</summary>
        internal const string DefaultFontName = "FZBWKS";

        /// <summary>选项存在 savedata 里的键（不占用游戏的 LANG_FONT，那个会被 ChangeLanguage 覆盖）。</summary>
        private const string ChoiceKey = "SHADOWBUS_FONT";

        /// <summary>新行的 GameObject 名（也用来防重复插入）。</summary>
        private const string RowObjectName = "ShadowbusFontRow";

        /// <summary>兜底行距：万一取不到行位置就用这个（原版实测值）。</summary>
        private const float FallbackRowPitch = 72f;

        /// <summary>收紧后的行距（原版 72，压到 62 好把下面的说明抬上来）。</summary>
        private const float RowPitchTarget = 62f;

        /// <summary>把第 1 行「文字」整体抬高多少（原版 151 → 171）。</summary>
        private const float RaiseFirstRow = 20f;

        private static bool loggedMissingFont;
        private static bool loggedComponents;
        private static bool loggedBitmapLabels;

        /// <summary>
        /// 对话框里「已选但还没确认」的字体。开对话框时重置成当前已保存的值，
        /// 点行里的滚轮选完只改这里；只有点对话框的「确定」（→ <c>ChangeLanguage</c>）才写盘。
        /// 同一时刻只会有一个语言对话框，所以用静态字段就够。
        /// </summary>
        private static string pendingFont;

        /// <summary>可选字库：资源名 ←→ 显示名（简 / 繁两版）。</summary>
        private sealed class FontChoice
        {
            internal FontChoice(string name, string displaySimplified, string displayTraditional)
            {
                Name = name;
                DisplaySimplified = displaySimplified;
                DisplayTraditional = displayTraditional;
            }

            internal readonly string Name;
            internal readonly string DisplaySimplified;
            internal readonly string DisplayTraditional;

            /// <summary>按当前文本语言选一版显示名，规则与游戏里其他插件 UI 一致。</summary>
            internal string Display => CnTextOverrides.Ui(DisplaySimplified, DisplayTraditional);
        }

        private static readonly FontChoice[] Choices =
        {
            new FontChoice("FZBWKS", "FZBWKS-All（方正北魏楷书）", "FZBWKS-All（方正北魏楷書）"),
            new FontChoice("LXGWWK", "LXGWWenKai-GB（霞鹜文楷）", "LXGWWenKai-GB（霞鶩文楷）"),
            new FontChoice("HKWB", "DFWeiBei-W7（华康魏碑）", "DFWeiBei-W7（華康魏碑）"),
        };

        /// <summary>当前选中的字库资源名（savedata 里存着且认得出来才认，否则回落默认）。</summary>
        internal static string CurrentFontName()
        {
            try
            {
                string saved = Toolbox.SavedataManager.GetString(ChoiceKey, DefaultFontName);
                foreach (FontChoice choice in Choices)
                {
                    if (choice.Name == saved)
                    {
                        return saved;
                    }
                }
            }
            catch (Exception)
            {
                // savedata 还没起来：用默认。
            }

            return DefaultFontName;
        }

        /// <summary>
        /// 插件自己写进界面的文本都走这里：<c>CnTextOverrides.Ui</c> 按存档里的
        /// <c>LANG_SETTING</c> 选简 / 繁一版（判定细节见那个类）。
        /// </summary>
        private static string Ui(string simplified, string traditional)
        {
            return CnTextOverrides.Ui(simplified, traditional);
        }

        private static string DisplayNameOf(string fontName)
        {
            foreach (FontChoice choice in Choices)
            {
                if (choice.Name == fontName)
                {
                    return choice.Display;
                }
            }

            return fontName;
        }

        // ------------------------------------------------------------------ 字体

        /// <summary>所有语言都返回当前选中的字库名，跳过原方法。</summary>
        [HarmonyPatch(typeof(FontChanger), "getFont")]
        [HarmonyPrefix]
        private static bool FontChanger_getFont_Prefix(ref string __result)
        {
            __result = CurrentFontName();
            return false;
        }

        /// <summary>
        /// <c>FontReset()</c> 会把字库名写回 <c>A-OTF-KaiminTuStd-Bold</c>（日文兜底那份），
        /// 顺手改回我们选的字库名，免得别处按名字找回旧字体。
        /// </summary>
        [HarmonyPatch(typeof(FontChanger), nameof(FontChanger.FontReset))]
        [HarmonyPostfix]
        private static void FontChanger_FontReset_Postfix()
        {
            Global.GAME_FONT_NAME = CurrentFontName();
        }

        /// <summary>
        /// 标签初始化：原方法在 <c>GAME_FONT == null</c> 时会去
        /// <c>Resources.Load&lt;Font&gt;("Fonts/Jpn/A-OTF-KaiminTuStd-Bold")</c> 取游戏内置那份日文字体，
        /// 这条路径绕开了字库包，会把旧字体带回来。这里先自己解析；拿得到就不让原方法跑。
        /// </summary>
        [HarmonyPatch(typeof(UILabel), nameof(UILabel.InitializeFont))]
        [HarmonyPrefix]
        private static bool UILabel_InitializeFont_Prefix(UILabel __instance)
        {
            try
            {
                Font unified = ResolveFont(CurrentFontName());
                if (unified == null)
                {
                    // 字库还没就绪（启动早期或加载失败）：交回原方法，先用内置那份顶着。
                    return true;
                }

                if (__instance.bitmapFont == null && __instance.trueTypeFont != unified)
                {
                    __instance.trueTypeFont = unified;
                }

                return false;
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogWarning($"[NativeFont] 标签字库初始化失败，走游戏原逻辑：{exception.Message}");
                return true;
            }
        }

        /// <summary>拿指定字库：已在 <c>GAME_FONT</c> 里就复用，否则按游戏自己的查找方式取一次。</summary>
        private static Font ResolveFont(string fontName)
        {
            if (Global.GAME_FONT != null && Global.GAME_FONT_NAME == fontName)
            {
                return Global.GAME_FONT;
            }

            Font font = Toolbox.ResourcesManager.LoadObject<Font>("Font/" + fontName);
            if (font == null)
            {
                if (!loggedMissingFont)
                {
                    loggedMissingFont = true;
                    Plugin.Logger?.LogWarning(
                        $"[NativeFont] 找不到字库 Font/{fontName}（a\\font_{fontName.ToLower()}.unity3d），暂时沿用游戏原字体。");
                }

                return null;
            }

            Global.GAME_FONT = font;
            Global.GAME_FONT_NAME = fontName;
            return font;
        }

        // ------------------------------------------------------------------ 「字体」选项

        /// <summary>对话框建好之后插一行「字体」（克隆第 1 行，位置放在第 3 行）。</summary>
        [HarmonyPatch(typeof(SwitchLanguage), nameof(SwitchLanguage.CreateSwitchLanguageDialog))]
        [HarmonyPostfix]
        private static void SwitchLanguage_CreateSwitchLanguageDialog_Postfix(SwitchLanguage __instance)
        {
            // 新开的对话框：待确认值 = 当前已保存的值（取消退出就不会带出上一次选过的东西）
            pendingFont = CurrentFontName();
            languageDialogOpen = true; // 打开确认框文案改写（见 SystemText_Get_Postfix）
            try
            {
                InsertFontRow(__instance);
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogWarning($"[NativeFont] 「字体」选项插入失败：{exception}");
            }
        }

        private static void InsertFontRow(SwitchLanguage instance)
        {
            Traverse tr = Traverse.Create(instance);
            var labelText = tr.Field("_labelSelectTextLanguage").GetValue<UILabel>();
            var labelVoice = tr.Field("_labelSelectVoiceLanguage").GetValue<UILabel>();
            if (labelText == null || labelVoice == null)
            {
                Plugin.Logger?.LogWarning("[NativeFont] 语言对话框结构变了：找不到 _labelSelectTextLanguage/_labelSelectVoiceLanguage。");
                return;
            }

            Transform rowText = RowRoot(labelText.transform);
            Transform rowVoice = RowRoot(labelVoice.transform);
            if (rowText == null || rowVoice == null || rowText.parent == null)
            {
                Plugin.Logger?.LogWarning("[NativeFont] 语言对话框结构变了：认不出语言行。");
                return;
            }

            if (rowText.parent.Find(RowObjectName) != null)
            {
                return; // 已经插过了
            }

            float pitch = rowText.localPosition.y - rowVoice.localPosition.y;
            if (pitch <= 1f || pitch > 400f)
            {
                pitch = FallbackRowPitch;
            }

            float target = Mathf.Min(pitch, RowPitchTarget);

            // 第 1 行「文字」整体抬高一点，给下面腾地方
            Vector3 textPos = rowText.localPosition;
            textPos.y += RaiseFirstRow;
            rowText.localPosition = textPos;

            // 克隆第 1 行当「字体」行（TextLanguage 没有 LineObj，克隆出来不会多一条分割线），
            // 占第 2 行；原来的第 2 行「语音」被挤到第 3 行。
            GameObject row = UnityEngine.Object.Instantiate(rowText.gameObject, rowText.parent);
            row.name = RowObjectName;
            Vector3 rowPos = textPos;
            rowPos.y -= target;
            row.transform.localPosition = rowPos;
            row.transform.SetSiblingIndex(rowVoice.GetSiblingIndex());

            Vector3 voicePos = textPos;
            voicePos.y -= target * 2f;
            float voiceDelta = voicePos.y - rowVoice.localPosition.y;
            rowVoice.localPosition = voicePos;

            // 直接把字改掉。克隆行的 TitleLabel 上挂着 StaticTextForUILabel：它在 Start 时用
            // 「克隆源那行的 SystemText 键」（Dia_Language_005_Body_Text）把 UILabel.text 刷回去，
            // 而 Start 晚于本补丁运行 —— 这就是标题显示成「文字」的根因。拆掉这个写入器再写一次，
            // 字就定死了，不需要跨帧兜底。按钮标签（「変更」）的写入器不动，按钮文字靠它。
            int stripped = StripTextWriters(row.transform);
            UILabel title = FindChildLabel(row.transform, "TitleLabel");
            UILabel value = FindChildLabel(row.transform, "Label");
            if (title != null)
            {
                // 这两个「字体」是插件自己塞进界面的，按文本语言选简繁，别在一屏繁体里冒简体。
                title.text = Ui("字体", "字體");
            }
            else
            {
                Plugin.Logger?.LogWarning("[NativeFont] 克隆行里没找到 TitleLabel，标题会显示成「文字」。");
            }

            if (value != null)
            {
                value.text = DisplayNameOf(CurrentFontName());
            }

            ReportRowLabels(row.transform, title, stripped);

            // 接线：克隆按钮带着源行的点击绑定（会打开「文本语言」选择器），清掉换成我们自己的
            Transform change = row.transform.Find("ChangeButton");
            if (change != null)
            {
                NeutraliseClickHandlers(change.gameObject);
                UIEventListener.Get(change.gameObject).onClick = _ => OnFontRowClicked(instance, value);
            }
            else
            {
                // 没有 ChangeButton 就整行可点
                NeutraliseClickHandlers(row);
                UIEventListener.Get(row).onClick = _ => OnFontRowClicked(instance, value);
            }

            // 说明文字跟着语音行一起下移（分割线 LineObj 是语音行的子节点，会自己跟着走）
            Transform titleLayout = instance.transform.Find("TitleLayout");
            Transform caution = titleLayout == null ? null : titleLayout.Find("Caution");
            if (caution != null)
            {
                ShiftY(caution, voiceDelta);
            }

            UIPanel panel = row.GetComponentInParent<UIPanel>();
            if (panel != null)
            {
                panel.Refresh();
            }

            Plugin.Logger?.LogInfo(
                $"[NativeFont] 语言设定界面已插入「字体」行：文字 y={textPos.y} / 字体 y={rowPos.y} / " +
                $"语音 y={voicePos.y}（行距 {pitch}→{target}），说明 y={8f + voiceDelta}，当前 {DisplayNameOf(CurrentFontName())}" +
                $"（拆掉文本写入器 {stripped} 个，标题='{(title == null ? "?" : title.text)}'）。");

            ReportBitmapFontLabels(instance.transform);
        }

        /// <summary>
        /// 从 label 往上找「一行」的根：带 BaseSprite + ChangeButton 的那一层。
        /// 不写死行名，预制体改名也不会崩。
        /// </summary>
        private static Transform RowRoot(Transform label)
        {
            Transform current = label;
            while (current != null)
            {
                if (current.Find("BaseSprite") != null && current.Find("ChangeButton") != null)
                {
                    return current;
                }

                current = current.parent;
            }

            return label.parent;
        }

        private static UILabel FindChildLabel(Transform parent, string name)
        {
            Transform child = parent.Find(name);
            return child == null ? null : child.GetComponentInChildren<UILabel>(true);
        }

        /// <summary>
        /// 拆掉克隆行「标题 / 取值」两个标签上的文本写入器：<c>StaticTextForUILabel</c>
        /// （Start 时按克隆源那行的 SystemText 键刷文本）以及任何名字带 Localize 的组件。
        /// 只动这两个标签 —— 按钮标签（「変更」）的写入器留着，按钮文字靠它。
        /// 返回拆掉的个数（日志里对账用）。
        /// </summary>
        private static int StripTextWriters(Transform row)
        {
            int stripped = 0;
            foreach (string nodeName in new[] { "TitleLabel", "Label" })
            {
                Transform node = row.Find(nodeName);
                if (node == null)
                {
                    continue;
                }

                foreach (MonoBehaviour mb in node.GetComponents<MonoBehaviour>())
                {
                    if (mb == null)
                    {
                        continue;
                    }

                    string type = mb.GetType().Name;
                    if (type == "StaticTextForUILabel"
                        || type.IndexOf("Localize", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        UnityEngine.Object.Destroy(mb);
                        stripped++;
                        Plugin.Logger?.LogInfo(
                            $"[NativeFont] 已拆掉 {nodeName} 上的文本写入器 {type}（它会用克隆源那行的文本键把标题刷回「文字」）。");
                    }
                }
            }

            return stripped;
        }

        /// <summary>诊断：把克隆行里每个标签的名字、文本、字体来源点一次名。</summary>
        private static void ReportRowLabels(Transform row, UILabel title, int stripped)
        {
            try
            {
                var parts = new List<string>();
                foreach (UILabel label in row.GetComponentsInChildren<UILabel>(true))
                {
                    if (label == null)
                    {
                        continue;
                    }

                    string font = label.bitmapFont != null ? "位图:" + label.bitmapFont.name
                        : (label.trueTypeFont != null ? "动态:" + label.trueTypeFont.name : "无字体");
                    parts.Add($"{label.gameObject.name}='{label.text}'({font})");
                }

                Plugin.Logger?.LogInfo(
                    $"[NativeFont] 字体行标签（拆写入器 {stripped} 个）：{string.Join(" | ", parts)}；" +
                    $"标题命中 {(title == null ? "失败" : "成功")}。");
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogDebug($"[NativeFont] 字体行点名失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 克隆出来的按钮带着原行的点击绑定（会打开「文本语言」选择器），一律清掉，换成我们自己的。
        /// 三种 NGUI 载体都试一遍，免得押错。
        /// </summary>
        private static void NeutraliseClickHandlers(GameObject go)
        {
            var components = go.GetComponentsInChildren<MonoBehaviour>(true);
            var names = new List<string>();
            foreach (MonoBehaviour mb in components)
            {
                if (mb == null)
                {
                    continue;
                }

                string type = mb.GetType().Name;
                switch (type)
                {
                    case "UIButton":
                        ((UIButton)mb).onClick.Clear();
                        names.Add(type);
                        break;
                    case "UIEventTrigger":
                        ((UIEventTrigger)mb).onClick.Clear();
                        names.Add(type);
                        break;
                    case "UIEventListener":
                        ((UIEventListener)mb).onClick = null;
                        names.Add(type);
                        break;
                    default:
                        names.Add(type);
                        break;
                }
            }

            if (!loggedComponents)
            {
                loggedComponents = true;
                Plugin.Logger?.LogInfo($"[NativeFont] 字体行的按钮组件：{string.Join(",", names)}。");
            }
        }

        private static void ShiftY(Transform target, float delta)
        {
            Vector3 local = target.localPosition;
            local.y += delta;
            target.localPosition = local;
        }

        /// <summary>
        /// 诊断：把对话框里「用位图字体（UIFont）」的标签点名出来。
        /// 这类标签不归 <c>GAME_FONT</c> 管（<c>UILabel.InitializeFont</c> 见 <c>bitmapFont != null</c> 就跳过），
        /// 所以它们不会跟着换字体 —— 说明文字看着跟别处不一样就是这个原因。
        /// </summary>
        private static void ReportBitmapFontLabels(Transform root)
        {
            if (loggedBitmapLabels)
            {
                return;
            }

            loggedBitmapLabels = true;
            try
            {
                var labels = root.GetComponentsInChildren<UILabel>(true);
                var hits = new List<string>();
                foreach (UILabel label in labels)
                {
                    if (label == null || label.bitmapFont == null)
                    {
                        continue;
                    }

                    string path = label.gameObject.name;
                    Transform walk = label.transform.parent;
                    for (int i = 0; i < 3 && walk != null && walk != root.parent; i++, walk = walk.parent)
                    {
                        path = walk.name + "/" + path;
                    }

                    hits.Add(path + "(" + label.bitmapFont.name + ")");
                }

                Plugin.Logger?.LogInfo(
                    $"[NativeFont] 对话框内 {labels.Length} 个标签，其中位图字体 {hits.Count} 个：" +
                    (hits.Count == 0 ? "无" : string.Join(", ", hits)));
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogDebug($"[NativeFont] 位图字体点名失败：{exception.Message}");
            }
        }

        /// <summary>点「字体」行：用游戏自己的滚轮选择框（DrumrollDialog），观感一致。</summary>
        private static void OnFontRowClicked(SwitchLanguage instance, UILabel valueLabel)
        {
            var tr = Traverse.Create(instance);
            var dialog = tr.Field("_switchLanguageDialog").GetValue<DialogBase>();
            if (dialog == null)
            {
                Plugin.Logger?.LogWarning("[NativeFont] 找不到语言对话框，无法打开字体选择。");
                return;
            }

            string current = CurrentFontName();
            int index = 0;
            var displays = new List<string>(Choices.Length);
            for (int i = 0; i < Choices.Length; i++)
            {
                displays.Add(Choices[i].Display);
                if (Choices[i].Name == current)
                {
                    index = i;
                }
            }

            int picked = index;
            dialog.SetDisp(inDisp: false);
            // Wizard.DrumrollDialog：不能 `using Wizard;` —— 那会和 UnityEngine.Font 撞名
            DialogBase picker = Wizard.DrumrollDialog.Create(
                displays, index, i => picked = i, null, null, Ui("字体", "字體"));
            picker.SetButtonText(Ui("确定", "確定"));
            picker.ResetBackViewAlpha();
            picker.onPushButton1 = delegate
            {
                // 只记「待确认」的值并刷新这一行 —— 和文字/语音一样，不落盘、不即时换肤。
                // 真正写盘在 SwitchLanguage.ChangeLanguage（对话框点确定才会走到），之后游戏 SoftwareReset 重启。
                pendingFont = Choices[Mathf.Clamp(picked, 0, Choices.Length - 1)].Name;
                if (valueLabel != null)
                {
                    valueLabel.text = DisplayNameOf(pendingFont);
                }

                Plugin.Logger?.LogInfo(
                    $"[NativeFont] 字体已选择 {pendingFont}（{DisplayNameOf(pendingFont)}），待点对话框的「确定」并重启后生效。");
                dialog.ReOpen(isResetBackViewAlpha: true);
                picker.InactiveBackView();
            };
            picker.onCloseWithoutSelect = delegate
            {
                dialog.ReOpen(isResetBackViewAlpha: true);
                picker.InactiveBackView();
            };
        }

        /// <summary>
        /// 点对话框「确定」才会走到这里（语言对话框的确认流程 → <c>ChangeLanguage</c>）。
        /// 在这里落盘；紧接着 <c>decideCallback</c> 会 `SoftwareReset.exec()` 重启，重启后
        /// <see cref="FontChanger_getFont_Prefix"/> 就取到新字库了。
        /// </summary>
        [HarmonyPatch(typeof(SwitchLanguage), "ChangeLanguage")]
        [HarmonyPrefix]
        private static void SwitchLanguage_ChangeLanguage_Prefix()
        {
            // 流程走完（确认框那条分支没走也不会再来），关掉文案改写闸门
            languageDialogOpen = false;
            if (string.IsNullOrEmpty(pendingFont) || pendingFont == CurrentFontName())
            {
                return;
            }

            try
            {
                Toolbox.SavedataManager.SetString(ChoiceKey, pendingFont);
                Toolbox.SavedataManager.Save();
                Plugin.Logger?.LogInfo(
                    $"[NativeFont] 字体选择已写盘：{pendingFont}（{DisplayNameOf(pendingFont)}），重启后生效。");
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogWarning($"[NativeFont] 字体选择写盘失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 只改字体、语言没动时，原方法会判定「没变化」⇒ 不弹确认框、不重启，字体就白选了。
        /// 这里补一刀：字体有变化也算「有变化」，于是走确认框 → ChangeLanguage → 重启。
        /// </summary>
        [HarmonyPatch(typeof(SwitchLanguage), "IsSameCurrentLanguage")]
        [HarmonyPostfix]
        private static void SwitchLanguage_IsSameCurrentLanguage_Postfix(ref bool __result)
        {
            if (__result && !string.IsNullOrEmpty(pendingFont) && pendingFont != CurrentFontName())
            {
                __result = false;
            }
        }

        // ------------------------------------------------- 确认框：文字 / 字体 / 语音

        /// <summary>
        /// 点第一层对话框的「确定」后会弹一个纯文本确认框，标题 <c>System_0040</c>（切换语言设定），
        /// 正文两句：
        /// <list type="bullet">
        ///   <item><c>System_0041</c>（常态）= 「即将进行以下语言设定：\n文字：{0}\n语音：{1}\n资料类型：{2}」</item>
        ///   <item><c>System_0063</c>（<c>SMALL_RESOURCE_STATUS == 0</c>，首次）= 同一句去掉资料类型那行</item>
        /// </list>
        /// 所以「显示的项目不固定」—— 资料类型那行时有时无。这里在正文里插一行「字体」，
        /// 并把资料类型行去掉，两条分支都收敛成固定的 <b>文字 / 字体 / 语音</b> 三行。
        /// 全代码库里这两个键只有 <c>SwitchLanguage.CreateSwitchLanguageDialog</c> 用过，改它们没有副作用。
        /// </summary>
        private const string ConfirmTextKeyDefault = "System_0041";

        private const string ConfirmTextKeyFirstRun = "System_0063";

        /// <summary>
        /// 语言对话框是不是开着。<c>SystemText.Get</c> 是全局方法，加个闸门，
        /// 免得哪天别处也用这两个键被顺手改了。
        /// </summary>
        private static bool languageDialogOpen;

        /// <summary>待确认的字体（没选过就用当前已存的）。</summary>
        private static string PendingFontName()
        {
            return string.IsNullOrEmpty(pendingFont) ? CurrentFontName() : pendingFont;
        }

        [HarmonyPatch(typeof(Wizard.SystemText), "Get", new[] { typeof(string) })]
        [HarmonyPostfix]
        private static void SystemText_Get_Postfix([HarmonyArgument("key")] string key, ref string __result)
        {
            if (!languageDialogOpen || key != ConfirmTextKeyDefault && key != ConfirmTextKeyFirstRun)
            {
                return;
            }

            if (string.IsNullOrEmpty(__result))
            {
                return;
            }

            string rewritten = InsertFontLine(__result, DisplayNameOf(PendingFontName()));
            if (rewritten == __result)
            {
                return;
            }

            __result = rewritten;
            Plugin.Logger?.LogInfo(
                $"[NativeFont] 语言确认框文案已改成固定三行（原键 {key}）：{rewritten.Replace("\n", " ⏎ ")}");
        }

        /// <summary>
        /// 在确认框正文里插入「字体」行，并去掉「资料类型」行 —— 两种表述都收敛成
        /// <b>说明句 / 文字 / 字体 / 语音</b>。按占位符认行（<c>{1}</c> 就是语音那个值），
        /// 不认写死的汉字，换语言也不会失效；认不出来就原样退回，不乱改。
        /// </summary>
        private static string InsertFontLine(string format, string fontDisplay)
        {
            string[] lines = format.Split('\n');
            var kept = new List<string>(lines.Length + 1);
            bool inserted = false;
            foreach (string line in lines)
            {
                if (line.IndexOf("{1}", StringComparison.Ordinal) >= 0 && !inserted)
                {
                    kept.Add(Ui("字体：", "字體：") + fontDisplay);
                    inserted = true;
                }

                if (line.IndexOf("{2}", StringComparison.Ordinal) >= 0)
                {
                    continue; // 资料类型：去掉，保持三行固定
                }

                kept.Add(line);
            }

            return inserted ? string.Join("\n", kept.ToArray()) : format;
        }
    }
}
