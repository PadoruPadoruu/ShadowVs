using Cute;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using Wizard;
using Wizard.Scenario2.Resource;
using BattleResultChapterCharaDecider = Wizard.Story.ChapterSelection.SelectionProcessing.BattleResult.ChapterCharaDecider;
using BattleResultParameter = Wizard.Story.ChapterSelection.SelectionProcessing.BattleResult.Parameter;
using MainChapterCharaDecider = Wizard.Story.ChapterSelection.SelectionProcessing.Main.ChapterCharaDecider;
using MainParameter = Wizard.Story.ChapterSelection.SelectionProcessing.Main.Parameter;
using ScenarioResourceManager = Wizard.Scenario2.Resource.ResourceManager;

namespace Shadowbus
{
    internal static class StoryOfflinePatches
    {
        private static readonly Dictionary<int, int> StoryBackgroundFallbacks =
            new Dictionary<int, int>
            {
                [5] = 4,
                [6] = 4,
                [8] = 7,
                [11] = 10,
                [13] = 12,
                [14] = 12,
                [16] = 15,
                [17] = 15,
                [18] = 15,
                [9005] = 15
            };

        private static readonly FieldInfo StoryBackgroundIdField =
            AccessTools.Field(typeof(StorySectionData), "<BackGroundId>k__BackingField");

        private static readonly FieldInfo AreaSelectSectionDataField =
            AccessTools.Field(typeof(AreaSelectBG), "_sectionData");

        private static readonly FieldInfo AreaSelectBgEffectField =
            AccessTools.Field(typeof(AreaSelectBG), "_bgEffect");

        private static readonly FieldInfo AreaSelectBgEffectControlField =
            AccessTools.Field(typeof(AreaSelectBG), "_bgEffectControl");

        private static readonly FieldInfo ScenarioSummaryDataTableField =
            AccessTools.Field(typeof(ScenarioSummary), "_dataTable");

        private static readonly HashSet<string> MissingScenarioSummaryKeys =
            new HashSet<string>(StringComparer.Ordinal);

        // Asset manifests are normally populated by the online boot flow.  The offlinizer
        // skips that flow, so a voice file can exist on disk while its AssetHandle is absent.
        // Keep track of the aliases we create so repeated story loads stay quiet.
        private static readonly HashSet<string> RegisteredVoiceAssetKeys =
            new HashSet<string>(StringComparer.Ordinal);

        private static readonly HashSet<string> MissingVoiceCueWarnings =
            new HashSet<string>(StringComparer.Ordinal);

        private static bool HasLoggedScenarioVoicePlayback;

        [HarmonyPatch(typeof(AreaSelectBG), nameof(AreaSelectBG.LoadBG))]
        [HarmonyPrefix]
        private static void AreaSelectBG_LoadBG_Prefix(StorySectionData sectionData)
        {
            if (sectionData == null ||
                !StoryBackgroundFallbacks.TryGetValue(sectionData.BackGroundId, out int fallbackId))
            {
                return;
            }

            int invalidId = sectionData.BackGroundId;
            if (StoryBackgroundIdField == null)
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 无法替换不可用的剧情背景 {invalidId}：未找到后备字段。");
                return;
            }

            StoryBackgroundIdField.SetValue(sectionData, fallbackId);
            Plugin.Logger.LogWarning(
                $"[Offlinizer] 剧情背景 {invalidId} 不可用，改用本地背景 {fallbackId}。");
        }

        [HarmonyPatch(typeof(AreaSelectBG), "_OnLoadEndBG")]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> AreaSelectBG_OnLoadEndBG_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            bool injected = false;
            MethodInfo ensureControllerMethod = AccessTools.Method(
                typeof(StoryOfflinePatches),
                nameof(EnsureSection20BackgroundController));

            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;

                if (!injected &&
                    instruction.opcode == OpCodes.Stfld &&
                    Equals(instruction.operand, AreaSelectBgEffectControlField))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, ensureControllerMethod);
                    injected = true;
                }
            }

            if (!injected)
            {
                Plugin.Logger.LogError(
                    "[Offlinizer] 无法修补剧情背景控制器初始化点。");
            }
        }

        private static void EnsureSection20BackgroundController(AreaSelectBG areaSelectBG)
        {
            StorySectionData sectionData =
                AreaSelectSectionDataField?.GetValue(areaSelectBG) as StorySectionData;
            if (sectionData?.Id != 20)
            {
                return;
            }

            AreaSelectEffectControlBase controller =
                AreaSelectBgEffectControlField?.GetValue(areaSelectBG) as AreaSelectEffectControlBase;
            if (controller != null)
            {
                return;
            }

            ParticleSystem backgroundEffect =
                AreaSelectBgEffectField?.GetValue(areaSelectBG) as ParticleSystem;
            if (backgroundEffect == null || AreaSelectBgEffectControlField == null)
            {
                Plugin.Logger.LogError(
                    "[Offlinizer] 无法修复第 20 节剧情背景：未找到实例化的特效。");
                return;
            }

            controller = backgroundEffect.gameObject.AddComponent<AreaSelectEffectControlBackGroundId2>();
            AreaSelectBgEffectControlField.SetValue(areaSelectBG, controller);
            Plugin.Logger.LogWarning(
                "[Offlinizer] 已添加缺失的第 20 节剧情背景控制器。");
        }

        [HarmonyPatch(typeof(ScenarioSummary), nameof(ScenarioSummary.GetData))]
        [HarmonyPrefix]
        private static bool ScenarioSummary_GetData_Prefix(
            ScenarioSummary __instance,
            string chapterId,
            int? subChapterId,
            ref ScenarioSummary.Data __result)
        {
            Dictionary<string, ScenarioSummary.Data> dataTable =
                ScenarioSummaryDataTableField?.GetValue(__instance) as
                    Dictionary<string, ScenarioSummary.Data>;
            if (dataTable == null)
            {
                return true;
            }

            string summaryKey = CreateScenarioSummaryKey(chapterId, subChapterId);
            dataTable.TryGetValue(summaryKey, out ScenarioSummary.Data summaryData);
            if (summaryData != null && !string.IsNullOrEmpty(summaryData.Title))
            {
                return true;
            }

            __result = CreateFallbackScenarioSummaryData(chapterId, summaryData);
            LogMissingScenarioSummary(summaryKey, __result.Title);
            return false;
        }

        [HarmonyPatch(typeof(ScenarioSummary), nameof(ScenarioSummary.GetData))]
        [HarmonyPostfix]
        private static void ScenarioSummary_GetData_Postfix(
            string chapterId,
            ref ScenarioSummary.Data __result)
        {
            if (__result != null && !string.IsNullOrEmpty(__result.Title))
            {
                return;
            }

            __result = CreateFallbackScenarioSummaryData(chapterId, __result);
            LogMissingScenarioSummary(chapterId ?? string.Empty, __result.Title);
        }

        private static ScenarioSummary.Data CreateFallbackScenarioSummaryData(
            string chapterId,
            ScenarioSummary.Data summaryData)
        {
            return new ScenarioSummary.Data(
                CreateFallbackChapterTitle(chapterId),
                summaryData?.PastSummary ?? string.Empty,
                summaryData?.BeforeSummary ?? string.Empty,
                summaryData?.AfterSummary ?? string.Empty);
        }

        private static string CreateScenarioSummaryKey(string chapterId, int? subChapterId)
        {
            if (subChapterId.HasValue && subChapterId.Value != StoryChapterData.SUB_CHAPTER_ALL)
            {
                return $"{chapterId}_{subChapterId.Value}";
            }

            return chapterId ?? string.Empty;
        }

        private static void LogMissingScenarioSummary(string summaryKey, string fallbackTitle)
        {
            lock (MissingScenarioSummaryKeys)
            {
                if (MissingScenarioSummaryKeys.Add(summaryKey))
                {
                    Plugin.Logger.LogWarning(
                        $"[Offlinizer] 章节 '{summaryKey}' 缺少剧情摘要文本，" +
                        $"改用回退标题 '{fallbackTitle}'。");
                }
            }
        }

        private static string CreateFallbackChapterTitle(string chapterId)
        {
            string displayId = string.IsNullOrEmpty(chapterId) ? "?" : chapterId;
            int digitCount = 0;
            while (digitCount < displayId.Length && char.IsDigit(displayId[digitCount]))
            {
                digitCount++;
            }

            string chapterNumber = digitCount > 0
                ? displayId.Substring(0, digitCount)
                : displayId;
            string chapterNumberText = Data.SystemText.Get(
                "Story_Short_Chapter_Number",
                new[] { chapterNumber });
            if (string.IsNullOrEmpty(chapterNumberText))
            {
                chapterNumberText = displayId;
            }

            // Flow-chart chapter nodes split the number and title at the first space.
            return $"{chapterNumberText} {displayId}";
        }

        [HarmonyPatch(typeof(MainChapterCharaDecider), "GetChapterCharaId")]
        [HarmonyPrefix]
        private static bool MainChapterCharaDecider_GetChapterCharaId_Prefix(
            MainParameter param,
            ref int? __result)
        {
            if (param?.DeckData == null || param.ChapterData == null)
            {
                return true;
            }

            BattleSettingData setting = ResolveDeckBattleSetting(
                param.ChapterData,
                param.DeckData,
                "chapter start");
            if (setting == null)
            {
                return true;
            }

            __result = setting.PlayerCharaId;
            return false;
        }

        [HarmonyPatch(typeof(MainChapterCharaDecider), "GetChapterCharaId")]
        [HarmonyPostfix]
        private static void ChapterCharaDecider_GetChapterCharaId_Postfix(
            MainParameter param,
            ref int? __result)
        {
            if (__result == null && param?.ChapterData != null && param.ChapterData.CharaId != 0)
            {
                __result = param.ChapterData.CharaId;
            }
        }

        [HarmonyPatch(typeof(BattleResultChapterCharaDecider), "GetChapterCharaId")]
        [HarmonyPrefix]
        private static bool BattleResultChapterCharaDecider_GetChapterCharaId_Prefix(
            BattleResultParameter param,
            ref int __result)
        {
            if (param?.DeckData == null || param.ChapterData == null)
            {
                return true;
            }

            BattleSettingData setting = ResolveDeckBattleSetting(
                param.ChapterData,
                param.DeckData,
                "battle-result deck selection");
            if (setting == null)
            {
                return true;
            }

            __result = setting.PlayerCharaId;
            return false;
        }

        private static BattleSettingData ResolveDeckBattleSetting(
            StoryChapterData chapterData,
            DeckData deckData,
            string context)
        {
            int deckSkinId = deckData.GetSkinId(false);
            BattleSettingData setting =
                chapterData.FindBattleSettingDataByDeckSkinId(deckSkinId);
            if (setting != null)
            {
                return setting;
            }

            int deckClassId = deckData.GetDeckClassID();
            setting = chapterData.FindBattleSettingDataByDeckClassId(deckClassId);
            if (setting != null)
            {
                Plugin.Logger.LogWarning(
                    $"[Offlinizer] 剧情 {context} 无法匹配卡组皮肤 {deckSkinId}，" +
                    $"改用职业 {deckClassId} 的章节战斗设置。");
                return setting;
            }

            setting = chapterData.BattleSettingDatas?.FirstOrDefault();
            if (setting != null)
            {
                Plugin.Logger.LogWarning(
                    $"[Offlinizer] 剧情 {context} 无法匹配卡组皮肤 {deckSkinId}" +
                    $"或职业 {deckClassId}；改用该章节的第一个战斗设置。");
            }
            else
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 剧情 {context} 没有对应卡组" +
                    $"皮肤 {deckSkinId}、职业 {deckClassId} 的战斗设置。");
            }

            return setting;
        }

        [HarmonyPatch(typeof(ScenarioTemporaryVoice), nameof(ScenarioTemporaryVoice.GetDownloadInfoCoroutine))]
        [HarmonyPrefix]
        private static bool ScenarioTemporaryVoice_GetDownloadInfoCoroutine_Prefix(
            Action<ScenarioTemporaryVoice.DownloadInfo> finishCallback,
            ref IEnumerator __result)
        {
            if (Plugin.AllowTemporaryVoiceDownload)
            {
                LogTemporaryVoiceDownloadOnce("GetDownloadInfoCoroutine");
                return true;
            }

            __result = ReturnDownloadedVoiceInfo(finishCallback);
            return false;
        }

        [HarmonyPatch(typeof(ScenarioTemporaryVoice), nameof(ScenarioTemporaryVoice.DownloadCoroutine))]
        [HarmonyPrefix]
        private static bool ScenarioTemporaryVoice_DownloadCoroutine_Prefix(
            Action finishCallback,
            ref IEnumerator __result)
        {
            if (Plugin.AllowTemporaryVoiceDownload)
            {
                LogTemporaryVoiceDownloadOnce("DownloadCoroutine");
                return true;
            }

            __result = CompleteVoiceDownload(finishCallback);
            return false;
        }

        private static bool HasLoggedTemporaryVoiceDownload;

        /// <summary>
        /// 开了 [Resources] AllowTemporaryVoiceDownload 之后，剧情临时语音会真的去服务器下载
        /// （下到的文件按游戏自己的规则落在资源目录的 v/t/ 下）。日志里说明一次，免得以为卡住了。
        /// </summary>
        private static void LogTemporaryVoiceDownloadOnce(string source)
        {
            if (HasLoggedTemporaryVoiceDownload)
            {
                return;
            }

            HasLoggedTemporaryVoiceDownload = true;
        }

        [HarmonyPatch(
            typeof(ScenarioResourceManager),
            nameof(ScenarioResourceManager.LoadSyncCoroutine),
            new[] { typeof(IReadOnlyList<IResourceHandle>) })]
        [HarmonyPrefix]
        private static void ResourceManager_LoadSyncCoroutine_Prefix(
            ref IReadOnlyList<IResourceHandle> __0)
        {
            MarkMissingVoicesAsLoaded(ref __0);
        }

        [HarmonyPatch(
            typeof(ScenarioResourceManager),
            nameof(ScenarioResourceManager.LoadAsyncCoroutine),
            new[] { typeof(IReadOnlyList<IResourceHandle>) })]
        [HarmonyPrefix]
        private static void ResourceManager_LoadAsyncCoroutine_Prefix(
            ref IReadOnlyList<IResourceHandle> __0)
        {
            MarkMissingVoicesAsLoaded(ref __0);
        }

        private static IEnumerator ReturnDownloadedVoiceInfo(
            Action<ScenarioTemporaryVoice.DownloadInfo> finishCallback)
        {
            finishCallback?.Invoke(new ScenarioTemporaryVoice.DownloadInfo(new List<string>(), 0f));
            yield break;
        }

        private static IEnumerator CompleteVoiceDownload(Action finishCallback)
        {
            finishCallback?.Invoke();
            yield break;
        }

        private static void MarkMissingVoicesAsLoaded(ref IReadOnlyList<IResourceHandle> handles)
        {
            if (handles == null || handles.Count == 0)
            {
                return;
            }

            int skippedCount = 0;
            int registeredCount = 0;
            int keptVoiceCount = 0;
            List<IResourceHandle> availableHandles = new List<IResourceHandle>(handles.Count);
            foreach (IResourceHandle handle in handles)
            {
                bool isVoice = handle is VoiceHandle;
                if (isVoice && !AreResourcesAvailable(handle, ref registeredCount))
                {
                    // Commands wait for every handle's IsLoaded flag. Missing voices must be
                    // marked complete before they are removed from the actual load request.
                    handle.IsLoaded = true;
                    skippedCount++;
                    continue;
                }

                if (isVoice)
                {
                    keptVoiceCount++;
                }

                availableHandles.Add(handle);
            }

            if (skippedCount == 0 && registeredCount == 0)
            {
                return;
            }

            if (skippedCount > 0)
            {
                handles = availableHandles;
            }

        }

        private static bool AreResourcesAvailable(
            IResourceHandle handle,
            ref int registeredCount)
        {
            if (handle?.ResourcePaths == null || handle.ResourcePaths.Count == 0)
            {
                return false;
            }

            foreach (string path in handle.ResourcePaths)
            {
                if (!TryEnsureLocalVoiceAsset(path, out bool registered))
                {
                    return false;
                }

                if (registered)
                {
                    registeredCount++;
                }
            }

            return true;
        }

        private static bool TryEnsureLocalVoiceAsset(string resourcePath, out bool registered)
        {
            registered = false;
            if (string.IsNullOrWhiteSpace(resourcePath) || Toolbox.AssetManager == null)
            {
                return false;
            }

            AssetHandle existingHandle = Toolbox.AssetManager.GetAssetHandle(resourcePath, false);
            if (IsLocalAssetHandleAvailable(existingHandle))
            {
                return true;
            }

            foreach (string candidatePath in GetVoicePathCandidates(resourcePath))
            {
                AssetHandle candidateHandle = existingHandle;
                if (candidateHandle == null || !string.Equals(candidatePath, resourcePath, StringComparison.Ordinal))
                {
                    candidateHandle = CreateLocalAssetHandle(candidatePath);
                }

                if (!IsLocalAssetHandleAvailable(candidateHandle))
                {
                    continue;
                }

                // Register an alias under the path requested by VoiceHandle.  This also
                // makes ResourcesManager.LoadAssetGroup* call the normal cue-sheet loader.
                if (existingHandle == null)
                {
                    try
                    {
                        if (Toolbox.AssetManager.RegistHandle(resourcePath, candidateHandle))
                        {
                            existingHandle = Toolbox.AssetManager.GetAssetHandle(resourcePath, false);
                            registered = RegisteredVoiceAssetKeys.Add(resourcePath);
                        }
                    }
                    catch (Exception exception)
                    {
                        Plugin.Logger.LogWarning(
                            $"[Offlinizer] 无法注册本地剧情语音 '{resourcePath}'：" +
                            exception.Message);
                    }
                }

                return existingHandle != null && IsLocalAssetHandleAvailable(existingHandle);
            }

            return false;
        }

        private static AssetHandle CreateLocalAssetHandle(string resourcePath)
        {
            string localHash = string.Empty;
            try
            {
                localHash = Toolbox.AssetManager.GetLocalDatahash(resourcePath) ?? string.Empty;
            }
            catch
            {
                // A missing local manifest database is harmless for an already present file.
            }

            return new AssetHandle(resourcePath, localHash, null, null, null, null, false, false);
        }

        private static bool IsLocalAssetHandleAvailable(AssetHandle assetHandle)
        {
            if (assetHandle == null)
            {
                return false;
            }

            try
            {
                return File.Exists(assetHandle.BuildLocalCachePath());
            }
            catch
            {
                return false;
            }
        }

        private static IEnumerable<string> GetVoicePathCandidates(string resourcePath)
        {
            string normalizedPath = resourcePath.Replace('\\', '/');
            yield return normalizedPath;

            string extension = Path.GetExtension(normalizedPath);
            if (!string.Equals(extension, ".acb", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            string fileName = Path.GetFileNameWithoutExtension(normalizedPath);
            bool hasVoicePrefix = fileName.StartsWith("vo_", StringComparison.OrdinalIgnoreCase);
            string directory = normalizedPath.Substring(0, normalizedPath.Length - fileName.Length - extension.Length);
            string fileWithExtension = fileName + extension;
            if (!hasVoicePrefix)
            {
                yield return directory + "vo_" + fileWithExtension;
            }

            // 卡牌语音的库名是 cue 名去掉末尾的 "_<数字>"：cue "vo_122031020_1" 实际存在
            // v/vo_122031020.acb 里，而这个库名本身没有 "_1" 那份文件。剧情语音（例如
            // "vo_01001_000_001"）有同名文件，上面那条已经命中，这里多试的一个不存在也无害。
            string bankStem = TryGetVoiceBankStem(fileName);
            if (bankStem != null)
            {
                yield return directory + bankStem + extension;
            }

            string alternateDirectory = normalizedPath.StartsWith("v/t/", StringComparison.OrdinalIgnoreCase)
                ? "v/"
                : "v/t/";
            yield return alternateDirectory + fileWithExtension;
            if (!hasVoicePrefix)
            {
                yield return alternateDirectory + "vo_" + fileWithExtension;
            }

            if (bankStem != null)
            {
                yield return alternateDirectory + bankStem + extension;
            }
        }

        /// <summary>
        /// 把 "vo_122031020_1" 这样的 cue 名还原成库名 "vo_122031020"。
        /// 末尾不是 "_数字" 时返回 null。
        /// </summary>
        private static string TryGetVoiceBankStem(string fileName)
        {
            int lastUnderscore = fileName.LastIndexOf('_');
            if (lastUnderscore <= 0 || lastUnderscore >= fileName.Length - 1)
            {
                return null;
            }

            for (int i = lastUnderscore + 1; i < fileName.Length; i++)
            {
                if (fileName[i] < '0' || fileName[i] > '9')
                {
                    return null;
                }
            }

            return fileName.Substring(0, lastUnderscore);
        }

        [HarmonyPatch(
            typeof(Wizard.Scenario2.Player.VoiceManager),
            nameof(Wizard.Scenario2.Player.VoiceManager.Init))]
        [HarmonyPostfix]
        private static void VoiceManager_Init_Postfix(bool canPlayVoice)
        {
        }

        [HarmonyPatch(typeof(Voice), nameof(Voice.PlayScenario))]
        [HarmonyPrefix]
        private static void Voice_PlayScenario_Prefix(ref string cuename)
        {
            if (string.IsNullOrWhiteSpace(cuename))
            {
                return;
            }

            string normalizedCueName = NormalizeVoiceCueName(cuename);
            if (!string.Equals(normalizedCueName, cuename, StringComparison.Ordinal))
            {
                Plugin.Logger.LogDebug(
                    $"[Offlinizer] 已将剧情语音提示 '{cuename}' 规范化为 '{normalizedCueName}'。");
                cuename = normalizedCueName;
            }

            // ResourceManager normally registers the cue sheet while loading VoiceHandle.
            // Ensure a locally cached sheet is available even when the startup manifest did
            // not contain this voice entry.
            string resourcePath = "v/" + normalizedCueName + ".acb";
            if (!TryLoadLocalVoiceCueSheet(resourcePath))
            {
                if (MissingVoiceCueWarnings.Add(resourcePath))
                {
                    Plugin.Logger.LogWarning(
                        $"[Offlinizer] 剧情请求语音 '{normalizedCueName}'，" +
                        "但其本地 ACB 文件无法从 'v' 或 'v/t' 加载。");
                }
                return;
            }

            if (!HasLoggedScenarioVoicePlayback)
            {
                HasLoggedScenarioVoicePlayback = true;
            }
        }

        private static bool TryLoadLocalVoiceCueSheet(string resourcePath)
        {
            if (!TryEnsureLocalVoiceAsset(resourcePath, out _) || Toolbox.AudioManager == null)
            {
                return false;
            }

            AssetHandle assetHandle = Toolbox.AssetManager.GetAssetHandle(resourcePath, false);
            if (!IsLocalAssetHandleAvailable(assetHandle))
            {
                return false;
            }

            try
            {
                // Mirrors AssetHandle._LoadPostProcess for Sound resources. AddCueSheet is
                // idempotent, so preloaded voices return immediately while late temporary
                // voices are registered just before their command executes.
                return Toolbox.AudioManager.AddCueSheet(
                    assetHandle.filename,
                    Path.GetFileName(assetHandle.filename),
                    assetHandle.directory,
                    string.Empty);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[Offlinizer] 加载本地剧情语音 '{resourcePath}' 失败：" +
                    exception.Message);
                return false;
            }
        }

        private static string NormalizeVoiceCueName(string cueName)
        {
            if (cueName.StartsWith("vo_", StringComparison.OrdinalIgnoreCase))
            {
                return cueName;
            }

            string prefixedName = "vo_" + cueName;
            return TryEnsureLocalVoiceAsset("v/" + prefixedName + ".acb", out _)
                ? prefixedName
                : cueName;
        }

        private static readonly HashSet<string> ExportedScenarioParams =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 把本地剧情脚本资源（Story/Param/scenario_param_*）的原文本导出一份到
        /// <c>Mods/StoryScenario/</c>，并把这一章的 BGM 注册表记下来（战斗 BGM 只存在于
        /// 服务器响应里，离线时用剧情 BGM 兜底）。只在第一次读到某个资源时处理，
        /// 不影响运行时性能。
        /// </summary>
        [HarmonyPatch(typeof(ParamMasterHandle), nameof(ParamMasterHandle.GetText))]
        [HarmonyPostfix]
        private static void ParamMasterHandle_GetText_Postfix(ParamMasterHandle __instance, string __result)
        {
            try
            {
                if (__instance == null || string.IsNullOrEmpty(__result))
                {
                    return;
                }

                string resourceId = __instance.ResourceId;
                if (string.IsNullOrEmpty(resourceId) || !ExportedScenarioParams.Add(resourceId))
                {
                    return;
                }

                string directory = PathHelper.StoryScenarioPath;
                Directory.CreateDirectory(directory);
                string fileName = Path.GetFileNameWithoutExtension(resourceId) + ".csv";
                string path = Path.Combine(directory, fileName);
                if (File.Exists(path))
                {
                    return;
                }

                File.WriteAllText(path, __result);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Offlinizer] 无法导出剧情脚本参数：{exception.Message}");
            }
        }
    }
}
