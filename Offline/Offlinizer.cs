using Cute;
using HarmonyLib;
using LitJson;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using Wizard;
using Wizard.RoomMatch;
using Wizard.Title;

namespace Shadowbus
{
    public class Offlinizer
    {
        private static bool ForceLocalPracticeDeckDialog;
        private static bool ForceLocalStoryDeckDialog;
        private static bool ForceLocalPracticeDeckUi;
        private static bool BuildLocalPracticeDeckPages;
        private static readonly HashSet<int> LocalPracticeDeckUiIds = new HashSet<int>();
        private static List<int> LocalPracticeRetryEnemyDeck;

        #region GameStart
        [HarmonyPatch(typeof(AssetManager), nameof(AssetManager.InitializeManifest))]
        [HarmonyPrefix]
        public static bool AssetManager_InitializeManifest_Prefix(AssetManager __instance, Action completeCallback, ref IEnumerator __result)
        {
            __result = SkipInitializeManifestCoroutine(__instance, completeCallback);
            
            return false;
        }
        private static IEnumerator SkipInitializeManifestCoroutine(AssetManager __instance, Action completeCallback)
        {
            
            List<string> list;
            List<string> loadList;
            __instance.PrepareManifestList(out list, out loadList, true);
            //
            yield return __instance.StartCoroutine(Toolbox.ResourcesManager.LoadAssetGroupSync(loadList, null, false));
            bool isDone = false;
            __instance.CacheAsset("card_shader_common.unity3d", delegate
            {
                isDone = true;
            });
            while (!isDone)
            {
                yield return 0;
            }
            loadList.Sort();
            __instance.ClearManifestOfManifests();
            Toolbox.SavedataManager.Save();
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = Toolbox.QualityManager.GetFrameRate();
            completeCallback?.Invoke();
            yield break;
        }

        [HarmonyPatch(typeof(ResourceDownloader), nameof(ResourceDownloader.CheckAndStartNeedDownload))]
        [HarmonyPrefix]
        public static bool ResourceDownloader_CheckAndStartNeedDownload_Prefix(ResourceDownloader __instance)
        {
            __instance.IsFinished = true;
            return false;
        }

        [HarmonyPatch(typeof(SetUp), nameof(SetUp.StartTitleCheckTask))]
        [HarmonyPrefix]
        public static bool SetUp_StartTitleCheckTask(ref SetUp __instance)
        {
            return false;
        }

        [HarmonyPatch(typeof(SignUpTask), nameof(SignUpTask.Parse))]
        [HarmonyPrefix]
        public static bool SignUpTask_Parse_Prefix(SignUpTask __instance)
        {
            JsonData jsonData = __instance.ResponseData["data_headers"];
            Certification.udid = jsonData["udid"].ToString();
            return true;
        }

        [HarmonyPatch(typeof(Certification), nameof(Certification.Login))]
        [HarmonyPrefix]
        public static bool Certification_Login_Prefix(Certification __instance, ref IEnumerator __result)
        {
            // 离线登录的占位 viewerId（旧 P2PIdentity stub 已删，值原样内联）；真实档案 ID 由离线档案随后覆盖。
            int viewerId = 0;
            if (Certification.ViewerId != viewerId)
            {
                Certification.ViewerId = viewerId;
            }
            return true;
        }

        private static IEnumerator SkipSignUpCoroutine(Certification __instance)
        {
            yield return __instance.StartCoroutine(__instance.GameStartCheckTaskExec());
            yield break;
        }

        [HarmonyPatch(typeof(Certification), nameof(Certification.GameStartCheckTaskExec))]
        [HarmonyPrefix]
        public static bool Certification_GameStartCheckTaskExec(Certification __instance, ref IEnumerator __result)
        {
            __result = SkipGameStartCheckCoroutine();
            return false;
        }
        private static IEnumerator SkipGameStartCheckCoroutine()
        {
            Toolbox.BootNetwork?.IsDoneGameStartCheck = true;
            URLScheme.ClearCampaignData();
            yield break;
        }
        #endregion

        #region AllResources
        [HarmonyPatch(typeof(Emblem), MethodType.Constructor, [typeof(string[])])]
        [HarmonyPostfix]
        public static void Emblem_Constructor_Postfix(Emblem __instance)
        {
            __instance.IsAcquired = true;
        }

        [HarmonyPatch(typeof(Sleeve), MethodType.Constructor, [typeof(string[])])]
        [HarmonyPostfix]
        public static void Sleeve_Constructor_Postfix(Sleeve __instance)
        {
            __instance.IsAcquired = true;
        }

        [HarmonyPatch(typeof(Degree), MethodType.Constructor, [typeof(string[])])]
        [HarmonyPostfix]
        public static void Degree_Constructor_Postfix(Degree __instance)
        {
            __instance.IsAcquired = true;
        }

        [HarmonyPatch(typeof(ClassCharacterMasterData), MethodType.Constructor, [typeof(string[])])]
        [HarmonyPostfix]
        public static void ClassCharacterMasterData_Constructor_Postfix(ClassCharacterMasterData __instance)
        {
            __instance.IsAcquired = true;
            HideNamePlaceholders(__instance);
        }

        private static PropertyInfo _isUsableProperty;

        /// <summary>
        /// 官方有一批"占位主战者"：名字文本就是 <c>？？？</c>（如 chara 510405，is_usable 却是 1，
        /// 复用了月影的皮肤号 500405），在主战者列表里表现为"一个叫？？？的月影"。它不是能选的主战者，
        /// 这里统一标成不可用，列表里就不会出现；官方以后补上真名时会自动恢复（判据是名字文本）。
        /// </summary>
        private static void HideNamePlaceholders(ClassCharacterMasterData instance)
        {
            try
            {
                string name = instance?.chara_name;
                if (string.IsNullOrEmpty(name))
                {
                    return;
                }

                foreach (char character in name)
                {
                    if (character != '？' && character != '?')
                    {
                        return;
                    }
                }

                _isUsableProperty ??= AccessTools.Property(typeof(ClassCharacterMasterData), "is_usable");
                _isUsableProperty?.SetValue(instance, false, null);
                Plugin.Logger.LogDebug(
                    $"[Offlinizer] 占位主战 {instance.chara_id}（'{name}'）已标记为不可用。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[Offlinizer] 无法隐藏占位主战：{exception.Message}");
            }
        }
        #endregion

        #region MyPageBackground
        private sealed class LocalMyPageBackgroundSettings
        {
            [JsonProperty("select_type")]
            public int SelectType { get; set; }

            [JsonProperty("mypage_id")]
            public string MyPageId { get; set; } = string.Empty;

            [JsonProperty("mypage_id_list")]
            public List<string> MyPageIdList { get; set; } = new List<string>();
        }

        [HarmonyPatch(typeof(Master), nameof(Master.StartLoadMyPageCustomBG))]
        [HarmonyPostfix]
        public static void Master_StartLoadMyPageCustomBG_Postfix(Master __instance)
        {
            UnlockAllMyPageBackgrounds(Data.Load?.data, __instance?.MyPageCustomBGMasterList);
        }

        [HarmonyPatch(typeof(MyPageBGCustomDialog), nameof(MyPageBGCustomDialog.Create))]
        [HarmonyPrefix]
        public static void MyPageBGCustomDialog_Create_Prefix()
        {
            UnlockAllMyPageBackgrounds(Data.Load?.data, Data.Master?.MyPageCustomBGMasterList);
        }

        [HarmonyPatch(typeof(MyPageSettingUpdateTask), nameof(MyPageSettingUpdateTask.SetParameter))]
        [HarmonyPostfix]
        public static void MyPageSettingUpdateTask_SetParameter_Postfix(
            MyPageDetail.BGType type,
            string id,
            List<string> randomList)
        {
            SaveMyPageBackgroundSettings(type, id, randomList);
        }

        [HarmonyPatch(typeof(MyPageTask), "Parse")]
        [HarmonyPostfix]
        public static void MyPageTask_Parse_Postfix(int __result)
        {
            if (__result == 1)
            {
                ApplySavedMyPageBackgroundSettings();
            }
        }

        [HarmonyPatch(typeof(MyPageItemHome), nameof(MyPageItemHome.DecideRandomBG))]
        [HarmonyPrefix]
        public static bool MyPageItemHome_DecideRandomBG_Prefix(List<string> randomIdList, ref string __result)
        {
            if (randomIdList != null && randomIdList.Count > 0)
            {
                return true;
            }

            List<string> allBackgroundIds = GetAllMyPageBackgroundIds();
            if (allBackgroundIds.Count == 0)
            {
                Plugin.Logger.LogWarning("[Offlinizer] 无法随机选择我的页面背景：主数据列表为空。");
                __result = string.Empty;
                return false;
            }

            __result = allBackgroundIds[new System.Random().Next(0, allBackgroundIds.Count)];
            return false;
        }

        private static void UnlockAllMyPageBackgrounds(
            LoadDetail loadDetail,
            IEnumerable<MyPageCustomBGMasterData> masterBackgrounds = null)
        {
            if (loadDetail?.AcquiredMyPageBGList == null)
            {
                return;
            }

            List<string> allBackgroundIds = (masterBackgrounds ?? Data.Master?.MyPageCustomBGMasterList)
                ?.Where(background => background != null && !string.IsNullOrEmpty(background.Id))
                .Select(background => background.Id)
                .Distinct()
                .ToList();

            if (allBackgroundIds == null || allBackgroundIds.Count == 0)
            {
                return;
            }

            bool changed = loadDetail.AcquiredMyPageBGList.Count != allBackgroundIds.Count ||
                !loadDetail.AcquiredMyPageBGList.SequenceEqual(allBackgroundIds);
            loadDetail.AcquiredMyPageBGList.Clear();
            loadDetail.AcquiredMyPageBGList.AddRange(allBackgroundIds);
            if (changed)
            {
            }
        }

        private static List<string> GetAllMyPageBackgroundIds()
        {
            return Data.Master?.MyPageCustomBGMasterList?
                .Where(background => background != null && !string.IsNullOrEmpty(background.Id))
                .Select(background => background.Id)
                .Distinct()
                .ToList() ?? new List<string>();
        }

        private static void SaveMyPageBackgroundSettings(
            MyPageDetail.BGType type,
            string id,
            IEnumerable<string> randomList)
        {
            try
            {
                LocalMyPageBackgroundSettings settings = new LocalMyPageBackgroundSettings
                {
                    SelectType = (int)type,
                    MyPageId = type == MyPageDetail.BGType.CustomBG ? id ?? string.Empty : string.Empty,
                    MyPageIdList = randomList?
                        .Where(backgroundId => !string.IsNullOrEmpty(backgroundId))
                        .Distinct()
                        .ToList() ?? new List<string>()
                };

                string json = JsonConvert.SerializeObject(settings, Newtonsoft.Json.Formatting.Indented);
                File.WriteAllText(PathHelper.MyPageBackgroundSettingsPath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[Offlinizer] 保存我的页面背景设置失败：{ex.Message}");
            }
        }

        private static void ApplySavedMyPageBackgroundSettings()
        {
            if (Data.MyPage?.data == null || !File.Exists(PathHelper.MyPageBackgroundSettingsPath))
            {
                return;
            }

            try
            {
                LocalMyPageBackgroundSettings settings = JsonConvert.DeserializeObject<LocalMyPageBackgroundSettings>(
                    File.ReadAllText(PathHelper.MyPageBackgroundSettingsPath, Encoding.UTF8));
                if (settings == null || !Enum.IsDefined(typeof(MyPageDetail.BGType), settings.SelectType))
                {
                    Plugin.Logger.LogWarning("[Offlinizer] 已忽略无效的我的页面背景设置。");
                    return;
                }

                List<string> allBackgroundIds = GetAllMyPageBackgroundIds();
                HashSet<string> validBackgroundIds = new HashSet<string>(allBackgroundIds, StringComparer.Ordinal);
                MyPageDetail.BGType type = (MyPageDetail.BGType)settings.SelectType;
                if (type == MyPageDetail.BGType.CustomBG && !validBackgroundIds.Contains(settings.MyPageId ?? string.Empty))
                {
                    Plugin.Logger.LogWarning(
                        $"[Offlinizer] 已保存的我的页面背景 '{settings.MyPageId}' 不再存在，改用离线响应设置。");
                    return;
                }

                List<string> randomIds = (settings.MyPageIdList ?? new List<string>())
                    .Where(validBackgroundIds.Contains)
                    .Distinct()
                    .ToList();
                if (type == MyPageDetail.BGType.RandomBG && randomIds.Count == 0)
                {
                    randomIds.AddRange(allBackgroundIds);
                }

                Data.MyPage.data.BGInfo = new MyPageBGInfo
                {
                    BGType = type,
                    Id = type == MyPageDetail.BGType.CustomBG ? settings.MyPageId : string.Empty,
                    RandomIdList = randomIds
                };
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[Offlinizer] 加载我的页面背景设置失败：{ex.Message}");
            }
        }
        #endregion

        [HarmonyPatch(typeof(LoadDetail), nameof(LoadDetail.ConvertJsonData))]
        [HarmonyPostfix]
        public static void LoadDetail_ConvertJsonData_Postfix(LoadDetail __instance)
        {
            ProfileOfflineData.ApplyAfterLoad(__instance);
            // 收藏卡牌：存档里的收藏一律作废，改由 Mods/OfflinizedTasks/FavoriteCards.json 记录
            // （第一次运行该文件不存在 = 清空现有全部收藏）。必须晚于 ConvertJsonData 读存档。
            FavoriteCardsPatches.ApplyAfterLoad();
            LoadLocalUnlimitedDecks(__instance);
            UnlockAllMyPageBackgrounds(__instance);
        }

        public static void LoadLocalUnlimitedDecks(LoadDetail __instance)
        {
            LoadLocalDecks(__instance);
        }

        internal static void LoadLocalDecks(LoadDetail loadDetail)
        {
            if (loadDetail == null)
            {
                return;
            }

            loadDetail.UserDeckListUnlimited = CustomDeckStore.LoadDeckList();
            if (Data.Master.isMasterDataLoaded)
            {
                DeckListUtility.SetDeckListDataWithLodeIndex();
            }
        }

        /// <summary>
        /// Deck list response keys that the client renders as deck groups under the entry it asked for.
        /// </summary>
        private static readonly string[] DeckListResponseKeys =
        {
            "user_deck_list",
            "build_deck_list",
            "trial_deck_list",
            "crossover_trial_deck_list",
            "default_deck_list"
        };

        [HarmonyPatch(typeof(DeckMyListTask), nameof(DeckMyListTask.Parse))]
        [HarmonyPrefix]
        public static void DeckMyListTask_Parse_Prefix(DeckMyListTask __instance)
        {
            try
            {
                LoadDetail loadDetail = Data.Load?.data;
                JsonData response = __instance.ResponseData;
                if (loadDetail == null || response == null || !response.IsObject ||
                    !response.Keys.Contains("data"))
                {
                    return;
                }

                Format format = __instance._format;

                // The local store only holds Unlimited decks. Injecting them into another
                // format's response showed them under that format's entry (the Unlimited decks
                // showed up under My Rotation), so only Unlimited gets the local list.
                if (format == Format.MyRotation)
                {
                    JsonData data = response["data"];
                    int cleared = 0;
                    foreach (string key in DeckListResponseKeys)
                    {
                        if (data.Keys.Contains(key))
                        {
                            data[key] = JsonMapper.ToObject("[]");
                            cleared++;
                        }
                    }

                    Plugin.Logger.LogDebug(
                        $"[Offlinizer] 卡组列表请求 format={format}：已清除 {cleared} " +
                        "个限时回溯模式的卡组分组。");
                    return;
                }

                if (format != Format.Unlimited)
                {
                    Plugin.Logger.LogDebug(
                        $"[Offlinizer] 卡组列表请求 format={format}：保留离线" +
                        "响应的卡组列表。");
                    return;
                }

                LoadLocalDecks(loadDetail);
                response["data"]["user_deck_list"] = loadDetail.UserDeckListUnlimited;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[CustomFormats] 注入当前卡组列表失败：{ex}");
            }
        }

        [HarmonyPatch(typeof(DeckMyListTask), nameof(DeckMyListTask.Parse))]
        [HarmonyPostfix]
        public static void DeckMyListTask_Parse_Postfix(DeckMyListTask __instance, int __result)
        {
            if (__result != 1)
            {
                return;
            }

            try
            {
                List<DeckGroup> groups = __instance.DeckGroupListData?.DeckGroupList;
                if (groups == null)
                {
                    return;
                }

                int removed = groups.RemoveAll(group => group != null &&
                    group.DeckFormat == Format.MyRotation);
                if (removed > 0)
                {
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 筛选卡组列表分组失败：{ex}");
            }
        }

        [HarmonyPatch(typeof(DeckInfoTask), nameof(DeckInfoTask.Parse))]
        [HarmonyPrefix]
        public static void DeckInfoTask_Parse_Prefix(DeckInfoTask __instance)
        {
            try
            {
                LoadDetail loadDetail = Data.Load?.data;
                JsonData responseData = __instance.ResponseData;
                if (loadDetail == null || responseData == null || !responseData.IsObject ||
                    !responseData.Keys.Contains("data"))
                {
                    return;
                }

                LoadLocalDecks(loadDetail);
                JsonData data = responseData["data"];
                if (__instance._format == Format.All)
                {
                    SetDeckListIfAvailable(data, "user_deck_rotation", loadDetail.UserDeckListRotation);
                    SetDeckListIfAvailable(data, "user_deck_unlimited", loadDetail.UserDeckListUnlimited);
                    SetDeckListIfAvailable(data, "user_deck_pre_rotation", loadDetail.UserDeckListPreRotation);
                    SetDeckListIfAvailable(data, "user_deck_crossover", loadDetail.UserDeckListCrossover);
                    SetDeckListIfAvailable(data, "user_deck_my_rotation", loadDetail.UserDeckListMyRotation);
                    return;
                }

                JsonData localDecks = GetLocalDeckList(loadDetail, __instance._format);
                if (localDecks == null)
                {
                    return;
                }

                // Single-format DeckInfo responses are parsed from user_deck_list.
                data["user_deck_list"] = localDecks;
                int selectableCount = localDecks.Cast<JsonData>()
                    .Count(deck => deck.Keys.Contains("card_id_array") &&
                        deck["card_id_array"].IsArray && deck["card_id_array"].Count > 0);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 向 DeckInfoTask 注入本地卡组失败：{ex}");
            }
        }

        [HarmonyPatch(typeof(DeckInfoTask), nameof(DeckInfoTask.Parse))]
        [HarmonyPostfix]
        public static void DeckInfoTask_Parse_Postfix(
            DeckInfoTask __instance,
            int __result)
        {
            if (!Server.OnlineRuntime.IsEnabled || __result != 1 || Data.Load?.data == null)
            {
                return;
            }

            try
            {
                Format format = ResolveP2PDeckFormat(__instance._format);
                __instance.DeckGroupListData = MergeLocalCustomDeckGroup(
                    __instance.DeckGroupListData,
                    format,
                    out DeckGroup localGroup);
                GameMgr.GetIns().GetDataMgr().CurrentDeckListParamData =
                    __instance.DeckGroupListData;

                LogP2PDeckGroups(
                    "DeckInfoTask.Parse",
                    __instance.DeckGroupListData,
                    localGroup);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[P2P] 重建解析后的房间卡组列表失败：{ex}");
            }
        }

        private static JsonData GetLocalDeckList(LoadDetail loadDetail, Format format)
        {
            switch (format)
            {
                case Format.Rotation:
                    return loadDetail.UserDeckListRotation;
                case Format.Unlimited:
                    return loadDetail.UserDeckListUnlimited;
                case Format.PreRotation:
                    return loadDetail.UserDeckListPreRotation;
                case Format.Crossover:
                    return loadDetail.UserDeckListCrossover;
                case Format.MyRotation:
                    return loadDetail.UserDeckListMyRotation;
                default:
                    return null;
            }
        }

        private static void SetDeckListIfAvailable(JsonData data, string key, JsonData decks)
        {
            if (decks != null)
            {
                data[key] = decks;
            }
        }

        [HarmonyPatch(typeof(PracticeDeckSelectConfirmDialog), "StartBattleAgain")]
        [HarmonyPrefix]
        public static void PracticeDeckSelectConfirmDialog_StartBattleAgain_Prefix()
        {
            DataMgr dataMgr = GameMgr.GetIns().GetDataMgr();
            IList<int> playerDeck = dataMgr.GetCurrentDeckData();

            // Only reachable from PracticeDeckSelectConfirmDialog.DecideDeck, which just applied
            // the deck the player chose in the rematch dialog. Tell the custom practice restore
            // to leave it alone.
            AIManager.NotifyRetryDeckChosenByPlayer();
            if (playerDeck != null && playerDeck.Count > 0 && playerDeck.Count < 6)
            {
                int originalCount = playerDeck.Count;
                List<int> paddedDeck = playerDeck.ToList();
                for (int index = originalCount; index < 6; index++)
                {
                    paddedDeck.Add(playerDeck[index % originalCount]);
                }

                dataMgr.SetCurrentDeckData(paddedDeck);
                Plugin.Logger.LogWarning(
                    $"[Offlinizer] 已将选定的练习重试卡组从 {originalCount} 张补齐到" +
                    "6 张，以便构建起手换牌。");
            }

            if (dataMgr.m_EnemyAIDeckId != int.MinValue)
            {
                return;
            }

            IList<int> enemyDeck = dataMgr.GetCurrentEnemyDeckData();
            if (enemyDeck == null || enemyDeck.Count == 0)
            {
                LocalPracticeRetryEnemyDeck = null;
                Plugin.Logger.LogError(
                    "[Offlinizer] 练习重试前无法保留自定义敌方卡组。");
                return;
            }

            LocalPracticeRetryEnemyDeck = enemyDeck.ToList();
        }

        [HarmonyPatch(
            typeof(DataMgr),
            nameof(DataMgr.SetCurrentEnemyDeckDataFromAIDeck),
            [
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(int),
                typeof(bool),
                typeof(int),
                typeof(List<int>)
            ])]
        [HarmonyPrefix]
        public static bool DataMgr_SetCurrentEnemyDeckDataFromAIDeck_Prefix(
            DataMgr __instance,
            int deckId)
        {
            if (deckId != int.MinValue)
            {
                return true;
            }

            if (AIManager.TryRestoreCustomPracticeForRetry(__instance))
            {
                return false;
            }

            if (LocalPracticeRetryEnemyDeck == null || LocalPracticeRetryEnemyDeck.Count == 0)
            {
                Plugin.Logger.LogError(
                    "[Offlinizer] 练习重试期间自定义敌方卡组快照不可用。");
                return true;
            }

            __instance.SetCurrentEnemyDeckData(LocalPracticeRetryEnemyDeck.ToList());
            AITestGlobal.AI_MAX_LIFE = __instance.m_EnemyAIMaxLife;
            return false;
        }

        [HarmonyPatch(typeof(PracticeDeckInfoTask), nameof(PracticeDeckInfoTask.Parse))]
        [HarmonyPrefix]
        public static void PracticeDeckInfoTask_Parse_Prefix(PracticeDeckInfoTask __instance)
        {
            try
            {
                LoadDetail loadDetail = Data.Load?.data;
                JsonData responseData = __instance.ResponseData;
                if (loadDetail == null || responseData == null || !responseData.IsObject ||
                    !responseData.Keys.Contains("data"))
                {
                    Plugin.Logger.LogWarning(
                        "[Offlinizer] 无法向练习重试卡组列表注入本地卡组。");
                    return;
                }

                LoadLocalDecks(loadDetail);
                responseData["data"]["user_deck_unlimited"] = loadDetail.UserDeckListUnlimited;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 向练习重试卡组列表注入本地卡组失败：{ex}");
            }
        }

        [HarmonyPatch(typeof(PracticeDeckInfoTask), nameof(PracticeDeckInfoTask.Parse))]
        [HarmonyPostfix]
        public static void PracticeDeckInfoTask_Parse_Postfix(
            PracticeDeckInfoTask __instance,
            int __result)
        {
            if (__result != 1 || Data.Load?.data == null || __instance.DeckGroupListData == null)
            {
                return;
            }

            try
            {
                DeckGroup localUnlimitedGroup = DeckListUtility.CreateDeckGroup(
                    Data.Load.data.UserDeckListUnlimited,
                    Format.Unlimited,
                    DeckAttributeType.CustomDeck);
                List<DeckGroup> mergedGroups = __instance.DeckGroupListData.DeckGroupList
                    .Where(group => group.DeckFormat != Format.Unlimited ||
                        group.AttributeType != DeckAttributeType.CustomDeck)
                    .Select(group => group.Clone())
                    .ToList();
                mergedGroups.Insert(0, localUnlimitedGroup);

                DeckGroupListData mergedDeckList = new DeckGroupListData(mergedGroups);
                __instance.DeckGroupListData = mergedDeckList;
                GameMgr.GetIns().GetDataMgr().CurrentDeckListParamData = mergedDeckList;
                ForceLocalPracticeDeckDialog = true;

                int nonEmptyDeckCount = localUnlimitedGroup.DeckDataList.Count(deck => !deck.IsNoCard());
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[Offlinizer] 重建练习重试卡组列表失败：{ex}");
            }
        }

        [HarmonyPatch(typeof(StoryDeckListTask), nameof(StoryDeckListTask.Parse))]
        [HarmonyPostfix]
        public static void StoryDeckListTask_Parse_Postfix(int __result)
        {
            if (__result == 1)
            {
                ForceLocalStoryDeckDialog = true;
            }
        }

        [HarmonyPatch(typeof(DeckSelectUIDialog), nameof(DeckSelectUIDialog.Create))]
        [HarmonyPrefix]
        public static void DeckSelectUIDialog_Create_Prefix(
            string dialogTitle,
            ref DeckGroupListData deckGroupListData,
            ref Format defaultFormat,
            ref DeckSelectUIDialog.eFormatChangeUIType formatChangeUIType,
            ref bool isVisibleCreateNew,
            ref DeckSelectUI.InitOptions initOptions)
        {
            CustomFormats.ReloadForUi("deck selection");

            // 对战进场（自由对战 / 排位 / 私人对战）只给玩家自己的卡组：引擎会顺带把
            // master 的 default_deck_list 组塞进同一个列表，页签写作「预设」（Card_0004）。
            // 这里在对话框拿到列表之前就把它摘掉。与是否走联机运行时无关
            // ——单机进房间同样会看到那一页。
            bool isInRoom = RoomBase.GetInstance() != null;
            if (isInRoom || IsBattleDeckSelectTitle(dialogTitle))
            {
                deckGroupListData = WithoutDefaultDeckGroups(deckGroupListData);
            }

            bool isLocalPractice = ForceLocalPracticeDeckDialog;
            bool isP2PRoom = Server.OnlineRuntime.IsEnabled && isInRoom;
            bool isStory = !isP2PRoom && !isLocalPractice &&
                ForceLocalStoryDeckDialog;
            if (!isLocalPractice && !isP2PRoom && !isStory)
            {
                return;
            }
            if (isLocalPractice)
            {
                ForceLocalPracticeDeckDialog = false;
            }
            if (isStory)
            {
                ForceLocalStoryDeckDialog = false;
            }

            try
            {
                LoadDetail loadDetail = Data.Load?.data;
                if (loadDetail == null)
                {
                    Plugin.Logger.LogWarning(
                        isP2PRoom
                            ? "[P2P] 无法准备本地房间卡组对话框。"
                            : "[Offlinizer] 无法准备本地练习卡组对话框。");
                    return;
                }

                if (isP2PRoom)
                {
                    CustomFormatContext.RoomFormatId = Server.OnlineRuntime.EffectiveRules?.CustomFormatId;
                    // 联机赛制以本地 Mods/Format 文件为最高权威（进房时已按
                    // 名字+内容指纹核对一致），这里直接读本机定义。
                    CustomFormatDefinition roomDefinition = CustomFormatContext.RoomFormat;
                    Format format = ResolveP2PDeckFormat(defaultFormat);
                    deckGroupListData = MergeLocalCustomDeckGroup(
                        deckGroupListData,
                        format,
                        out DeckGroup localGroup);
                    if (roomDefinition.Id != CustomFormats.UnlimitedId)
                    {
                        deckGroupListData = new DeckGroupListData(localGroup);
                        isVisibleCreateNew = false;
                    }
                    AddRoomFormatDeckAvailabilityCallback(ref initOptions);
                    defaultFormat = format;
                    GameMgr.GetIns().GetDataMgr().CurrentDeckListParamData = deckGroupListData;
                    DeckData primaryLocalDeck = localGroup.DeckDataList
                        .FirstOrDefault(deck => !deck.IsNoCard() &&
                            CustomFormats.IsDeckAllowedInRoom(deck, out _, out _)) ??
                        localGroup.DeckDataList.FirstOrDefault(deck => !deck.IsNoCard());
                    if (primaryLocalDeck != null)
                    {
                        initOptions = initOptions ?? new DeckSelectUI.InitOptions();
                        initOptions.PrimaryFirstDisplayDeck = primaryLocalDeck;
                    }
                    LogP2PDeckGroups(
                        "DeckSelectUIDialog.Create",
                        deckGroupListData,
                        localGroup);
                    Plugin.Logger.LogInfo(
                        $"[P2P] 房间卡组对话框主页已锚定到 " +
                        $"'{primaryLocalDeck?.GetDeckName() ?? "<none>"}'。");
                }
                else if (isStory)
                {
                    // DeckSelectionDialog has already cloned the local story decks and
                    // replaced their skin IDs with the chapter-compatible overrides.
                    // Rebuilding the group here discards those overrides, so
                    // ChapterCharaDecider cannot map the selected deck to battle data.
                    defaultFormat = Format.Unlimited;
                    formatChangeUIType = DeckSelectUIDialog.eFormatChangeUIType.SingleFormat;
                    initOptions = initOptions ?? new DeckSelectUI.InitOptions();
                    if (initOptions.PrimaryFirstDisplayDeck == null)
                    {
                        initOptions.PrimaryFirstDisplayDeck = deckGroupListData?.DeckGroupList?
                            .Where(group => group.DeckFormat == Format.Unlimited &&
                                group.AttributeType == DeckAttributeType.CustomDeck)
                            .SelectMany(group => group.DeckDataList)
                            .FirstOrDefault(deck => !deck.IsNoCard());
                    }

                    int storyDeckCount = deckGroupListData?.DeckGroupList?
                        .SelectMany(group => group.DeckDataList)
                        .Count(deck => !deck.IsNoCard()) ?? 0;
                }
                else
                {
                    LoadLocalDecks(loadDetail);
                    DeckGroup localUnlimitedGroup = DeckListUtility.CreateDeckGroup(
                        loadDetail.UserDeckListUnlimited,
                        Format.Unlimited,
                        DeckAttributeType.CustomDeck);
                    deckGroupListData = new DeckGroupListData(localUnlimitedGroup);
                    defaultFormat = Format.Unlimited;
                    formatChangeUIType = DeckSelectUIDialog.eFormatChangeUIType.SingleFormat;
                    if (isLocalPractice)
                    {
                        ForceLocalPracticeDeckUi = true;
                    }

                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    isP2PRoom
                        ? $"[P2P] 准备本地房间卡组对话框失败：{ex}"
                        : $"[Offlinizer] 准备本地练习卡组对话框失败：{ex}");
            }
        }

        private static DeckGroupListData MergeLocalCustomDeckGroup(
            DeckGroupListData existing,
            Format format,
            out DeckGroup localGroup)
        {
            LoadDetail loadDetail = Data.Load.data;
            LoadLocalDecks(loadDetail);
            JsonData localDecks = GetLocalDeckList(loadDetail, format);
            if (localDecks == null)
            {
                throw new InvalidOperationException(
                    $"No local deck source is available for room format {format}.");
            }

            localGroup = DeckListUtility.CreateDeckGroup(
                localDecks,
                format,
                DeckAttributeType.CustomDeck);
            List<DeckGroup> groups = existing?.DeckGroupList?
                .Where(group => (group.DeckFormat != format ||
                    group.AttributeType != DeckAttributeType.CustomDeck) &&
                    group.AttributeType != DeckAttributeType.DefaultDeck)
                .Select(group => group.Clone())
                .ToList() ?? new List<DeckGroup>();
            groups.Insert(0, localGroup);
            return new DeckGroupListData(groups);
        }

        /// <summary>
        /// 对战选牌对话框的标题键：<c>Battle_0005</c> 自由对战、<c>Battle_0006</c> 排位、
        /// <c>Battle_0007</c> 私人对战——都来自 <c>DeckSelectUIDialog.GetTitleByBattleType</c>。
        /// </summary>
        private static readonly string[] BattleDeckSelectTitleKeys =
        {
            "Battle_0005",
            "Battle_0006",
            "Battle_0007"
        };

        /// <summary>
        /// 判断这个牌组对话框是不是「进对战时选卡组」。
        ///
        /// 不按 <c>m_BattleType</c> 判：那是进程级的残留值，打完一局之后
        /// 卡组编辑/分享那边再开对话框会被误判。标题是各个入口自己传进来的，
        /// 且拿同一张文本表的键来比对，换语言也不会失配。
        /// </summary>
        private static bool IsBattleDeckSelectTitle(string dialogTitle)
        {
            if (string.IsNullOrEmpty(dialogTitle) || Data.SystemText == null)
            {
                return false;
            }

            foreach (string key in BattleDeckSelectTitleKeys)
            {
                string title = Data.SystemText.Get(key);
                if (!string.IsNullOrEmpty(title) &&
                    string.Equals(title, dialogTitle, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 摘掉「预设」那一组（<see cref="DeckAttributeType.DefaultDeck"/>，引擎自带的
        /// 预设卡组列表）。对战选牌只该让玩家挑自己的卡组，这组在里面没有意义。
        /// 摘干净会留下空列表时原样返回，避免对话框连一页都没有。
        /// </summary>
        private static DeckGroupListData WithoutDefaultDeckGroups(DeckGroupListData list)
        {
            if (list?.DeckGroupList == null || list.DeckGroupList.Count == 0)
            {
                return list;
            }

            List<DeckGroup> groups = list.DeckGroupList
                .Where(group => group != null &&
                    group.AttributeType != DeckAttributeType.DefaultDeck)
                .ToList();
            if (groups.Count == 0 || groups.Count == list.DeckGroupList.Count)
            {
                return list;
            }

            return new DeckGroupListData(groups);
        }

        private static void AddRoomFormatDeckAvailabilityCallback(
            ref DeckSelectUI.InitOptions initOptions)
        {
            initOptions = initOptions ?? new DeckSelectUI.InitOptions();
            Action<DeckUI> original = initOptions.OnUpdateDeckUICustomize;
            initOptions.OnUpdateDeckUICustomize = deckUI =>
            {
                original?.Invoke(deckUI);
                ApplyRoomFormatDeckAvailability(deckUI);
            };
        }

        private static void ApplyRoomFormatDeckAvailability(DeckUI deckUI)
        {
            DeckData deck = deckUI?.Deck;
            if (!Server.OnlineRuntime.IsEnabled || deck == null ||
                deckUI.ViewType != DeckUI.eViewType.Normal || deck.IsNoCard() ||
                CustomFormats.IsDeckAllowedInRoom(
                    deck,
                    out CustomFormatDefinition definition,
                    out CustomFormatViolation violation))
            {
                return;
            }

            CardMaster cardMaster = CardMaster.GetInstanceForBattle();
            deckUI._warningSprite.gameObject.SetActive(true);
            deckUI._warningLabel.overflowMethod = UILabel.Overflow.ShrinkContent;
            deckUI._warningLabel.maxLineCount = 1;
            deckUI._warningLabel.text =
                $"{definition.DisplayName}：" +
                CustomFormatViolationText.Describe(violation, cardMaster);
            deckUI.SetSelectable(false);
        }

        private static Format ResolveP2PDeckFormat(Format candidate)
        {
            if (candidate != Format.All && candidate != Format.Max)
            {
                return candidate;
            }

            if (Server.OnlineRuntime.EffectiveRules != null)
            {
                Format ruleFormat = Data.ParseApiFormat(Server.OnlineRuntime.EffectiveRules.DeckFormat);
                if (ruleFormat != Format.All && ruleFormat != Format.Max)
                {
                    return ruleFormat;
                }
            }
            return Format.Unlimited;
        }

        private static void LogP2PDeckGroups(
            string stage,
            DeckGroupListData listData,
            DeckGroup localGroup)
        {
            string localDeckNames = string.Join(", ", localGroup.DeckDataList
                .Where(deck => !deck.IsNoCard())
                .Select(deck => $"'{deck.GetDeckName()}'({deck.GetCardIdList().Count})"));
            string groups = string.Join(", ", listData.DeckGroupList.Select(group =>
                $"{group.DeckFormat}/{group.AttributeType}:{group.DeckDataList.Count}"));
            int disabledByRoomFormat = localGroup.DeckDataList.Count(deck =>
                !deck.IsNoCard() &&
                !CustomFormats.IsDeckAllowedInRoom(deck, out _, out _));
        }

        [HarmonyPatch(typeof(DeckSelectUI), nameof(DeckSelectUI.Initialize))]
        [HarmonyPrefix]
        public static void DeckSelectUI_Initialize_Prefix(
            DeckSelectUI __instance,
            ref List<DeckGroup> deckGroupList,
            ref Format format)
        {
            if (!ForceLocalPracticeDeckUi)
            {
                return;
            }
            ForceLocalPracticeDeckUi = false;

            DeckGroup localUnlimitedGroup = DeckListUtility.CreateDeckGroup(
                Data.Load.data.UserDeckListUnlimited,
                Format.Unlimited,
                DeckAttributeType.CustomDeck);
            deckGroupList = new List<DeckGroup> { localUnlimitedGroup };
            format = Format.Unlimited;
            LocalPracticeDeckUiIds.Add(__instance.GetInstanceID());

        }

        [HarmonyPatch(typeof(DeckSelectUI), "CreateDeckGroupPages")]
        [HarmonyPrefix]
        public static void DeckSelectUI_CreateDeckGroupPages_Prefix(
            DeckSelectUI __instance,
            ref List<DeckGroup> deckGroupList,
            ref Format format)
        {
            if (!LocalPracticeDeckUiIds.Contains(__instance.GetInstanceID()))
            {
                return;
            }

            DeckGroup localUnlimitedGroup = DeckListUtility.CreateDeckGroup(
                Data.Load.data.UserDeckListUnlimited,
                Format.Unlimited,
                DeckAttributeType.CustomDeck);
            deckGroupList = new List<DeckGroup> { localUnlimitedGroup };
            format = Format.Unlimited;
            BuildLocalPracticeDeckPages = true;
        }

        [HarmonyPatch(typeof(DeckSelectUI.PageData), nameof(DeckSelectUI.PageData.CreatePageList))]
        [HarmonyPrefix]
        public static bool DeckSelectUI_PageData_CreatePageList_Prefix(
            List<DeckGroup> deckGroupList,
            ref List<DeckSelectUI.PageData> __result)
        {
            if (!BuildLocalPracticeDeckPages)
            {
                return true;
            }
            BuildLocalPracticeDeckPages = false;

            List<DeckData> localDecks = deckGroupList
                .Where(group => group.DeckFormat == Format.Unlimited &&
                    group.AttributeType == DeckAttributeType.CustomDeck)
                .SelectMany(group => group.DeckDataList)
                .Where(deck => !deck.IsNoCard())
                .ToList();
            List<DeckSelectUI.PageData> pages = new List<DeckSelectUI.PageData>();
            for (int offset = 0; offset < localDecks.Count; offset += 9)
            {
                List<DeckUI.DeckViewData> deckViews = localDecks
                    .Skip(offset)
                    .Take(9)
                    .Select(deck => new DeckUI.DeckViewData(DeckUI.eViewType.Normal, deck))
                    .ToList();
                pages.Add(new DeckSelectUI.PageData(
                    deckViews,
                    Format.Unlimited,
                    DeckAttributeType.CustomDeck,
                    DeckListUtility.DeckListHeader(DeckAttributeType.CustomDeck, pages.Count + 1)));
            }

            __result = pages;
            return false;
        }

        [HarmonyPatch(typeof(DeckSelectUI), "CreateDeckGroupPages")]
        [HarmonyPostfix]
        public static void DeckSelectUI_CreateDeckGroupPages_Postfix(DeckSelectUI __instance)
        {
            if (Server.OnlineRuntime.IsEnabled)
            {
                string pages = string.Join(", ", __instance._pageList.Select((page, index) =>
                    $"{index}:{page.Format}/{page.AttributeType}[" +
                    string.Join(", ", page.DeckViewList
                        .Where(view => view.ViewType != DeckUI.eViewType.Empty)
                        .Select(view => $"'{view.Deck.GetDeckName()}'")) + "]"));
            }

            if (!LocalPracticeDeckUiIds.Remove(__instance.GetInstanceID()))
            {
                return;
            }

        }

        #region DeckEdit
        [HarmonyPatch(typeof(DeckDeleteTask), nameof(DeckDeleteTask.Parse))]
        [HarmonyPrefix]
        public static void DeckDeleteTask_Parse_Prefix(DeckDeleteTask __instance)
        {
            DeckDeleteTask.DeckDeleteTaskParam parameters =
                __instance.Params as DeckDeleteTask.DeckDeleteTaskParam;
            // deck_0 是恒定的「新建卡组」占位，不可删除。
            var deletedDeckNos = new HashSet<int>(
                (parameters?.deck_no_list ?? Array.Empty<int>()).Where(deckNo => deckNo > 0));

            foreach (string file in CustomDeckStore.EnumerateDeckFiles().ToList())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (deletedDeckNos.Contains(deck["deck_no"].ToInt()))
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 删除卡组 {file} 失败：{ex.Message}");
                }
            }

            InjectEditedDeckListResponse(__instance.ResponseData);
        }

        [HarmonyPatch(typeof(DeckOrderTask), nameof(DeckOrderTask.Parse))]
        [HarmonyPrefix]
        public static void DeckOrderTask_Parse_Prefix(DeckOrderTask __instance)
        {
            DeckOrderTask.DeckOrderTaskParam parameters =
                __instance.Params as DeckOrderTask.DeckOrderTaskParam;
            var orderByDeckNo = (parameters?.deck_order ?? Array.Empty<int>())
                .Select((deckNo, index) => new { deckNo, order = index + 1 })
                .ToDictionary(item => item.deckNo, item => item.order);

            foreach (string file in CustomDeckStore.EnumerateDeckFiles().ToList())
            {
                try
                {
                    JsonData deck = JsonMapper.ToObject(File.ReadAllText(file));
                    if (orderByDeckNo.TryGetValue(deck["deck_no"].ToInt(), out int order))
                    {
                        deck["order_num"] = order;
                        CustomDeckStore.SaveDeck(deck, file);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError(
                        $"[CustomFormats] 重排卡组 {file} 失败：{ex.Message}");
                }
            }

            InjectEditedDeckListResponse(__instance.ResponseData);
        }

        private static void InjectEditedDeckListResponse(JsonData response)
        {
            if (response == null || !response.IsObject || !response.Keys.Contains("data"))
            {
                return;
            }

            JsonData decks = CustomDeckStore.LoadDeckList();
            response["data"]["user_deck_list"] = decks;
            if (Data.Load?.data != null)
            {
                Data.Load.data.UserDeckListUnlimited = decks;
            }
        }

        /// <summary>
        /// Patch DeckLeaderSkinUpdateTask.Parse to update the local unlimited deck JSON files instead of sending a request to the server.
        /// </summary>
        /// <param name="__instance"></param>
        /// <param name="__result"></param>
        /// <returns></returns>
        [HarmonyPatch(typeof(DeckLeaderSkinUpdateTask), nameof(DeckLeaderSkinUpdateTask.Parse))]
        [HarmonyPrefix]
        public static bool DeckLeaderSkinUpdateTask_Parse_Prefix(DeckLeaderSkinUpdateTask __instance, ref int __result)
        {
            __result = __instance.resultCode = 1;
            CustomDeckStore.EnumerateDeckFiles().ToList().ForEach(file =>
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var data = JsonMapper.ToObject(json);
                    var parameters = (DeckLeaderSkinUpdateTask.Param)__instance.Params;
                    if (data["deck_no"].ToInt() == parameters.deck_no)
                    {
                        data["leader_skin_id"] = parameters.leader_skin_id;
                        DeckListUtility.DeckUpdate(data, __instance._updateDeckFormat, DeckAttributeType.CustomDeck);
                        CustomDeckStore.SaveDeck(data, file);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError($"[CustomFormats] 更新卡组 {file} 失败：{ex.Message}");
                }
            });
            return false;
        }
        /// <summary>
        /// Patch DeckUpdateSleeveTask.Parse to update the local unlimited deck JSON files instead of sending a request to the server.
        /// </summary>
        /// <param name="__instance"></param>
        /// <param name="__result"></param>
        /// <returns></returns>
        [HarmonyPatch(typeof(DeckUpdateSleeveTask), nameof(DeckUpdateSleeveTask.Parse))]
        [HarmonyPrefix]
        public static bool DeckUpdateSleeveTask_Parse_Prefix(DeckUpdateSleeveTask __instance, ref int __result)
        {
            __result = __instance.resultCode = 1;
            CustomDeckStore.EnumerateDeckFiles().ToList().ForEach(file =>
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var data = JsonMapper.ToObject(json);
                    var parameters = (DeckUpdateSleeveTask.SleeveSetTaskParam)__instance.Params;
                    if (data["deck_no"].ToInt() == parameters.deck_no)
                    {
                        data["sleeve_id"] = parameters.sleeve_id;
                        DeckListUtility.DeckUpdate(data, __instance._updateDeckFormat, DeckAttributeType.CustomDeck);
                        CustomDeckStore.SaveDeck(data, file);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError($"[CustomFormats] 更新卡组 {file} 失败：{ex.Message}");
                }
            });
            return false;
        }
        [HarmonyPatch(typeof(DeckNameUpdateTask), nameof(DeckNameUpdateTask.Parse))]
        [HarmonyPrefix]
        public static bool DeckNameUpdateTask_Parse_Prefix(DeckNameUpdateTask __instance, ref int __result)
        {
            __result = __instance.resultCode = 1;
            var nameParams = (DeckNameUpdateTask.DeckNameUpdateTaskParam)__instance.Params;
            if (string.IsNullOrEmpty(nameParams.deck_name))
            {
                // 空名不落盘：否则会把已有卡组名清掉（离线任务里名字与内容分开发送）。
                return false;
            }
            CustomDeckStore.EnumerateDeckFiles().ToList().ForEach(file =>
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var data = JsonMapper.ToObject(json);
                    var parameters = nameParams;
                    if (data["deck_no"].ToInt() == parameters.deck_no)
                    {
                        data["deck_name"] = parameters.deck_name;
                        DeckListUtility.DeckUpdate(data, __instance._updateDeckFormat, DeckAttributeType.CustomDeck);
                        CustomDeckStore.SaveDeck(data, file);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogError($"[CustomFormats] 更新卡组 {file} 失败：{ex.Message}");
                }
            });
            return false;
        }
        [HarmonyPatch(typeof(DeckUpdateTask), nameof(DeckUpdateTask.Parse))]
        [HarmonyPrefix]
        public static bool DeckUpdateTask_Parse_Prefix(DeckUpdateTask __instance, ref int __result)
        {
            __result = __instance.resultCode = 1;
            var parameters = (DeckUpdateTask.DeckUpdateTaskParam)__instance.Params;

            if (parameters.is_delete == 1)
            {
                string deletePath = CustomDeckStore.GetDeckPath(parameters.deck_no);
                if (File.Exists(deletePath))
                {
                    File.Delete(deletePath);
                    LoadLocalDecks(Data.Load.data);
                }
                return false;
            }

            if (parameters.card_id_array == null)
            {
                return false;
            }

            // deck_0 是恒定的「新建卡组」占位，任何以 0 号而来的保存都自动改存
            // 新编号——占位本身永远保持空（新建菜单里的复制/自动编成等路径
            // 可能带着 0 号的卡组对象走到这里）。
            int deckNo = parameters.deck_no;
            if (deckNo == CustomDeckStore.NewDeckPlaceholderNo)
            {
                deckNo = CustomDeckStore.AllocateNewDeckNo();
            }

            // 新建卡组在这里第一次落盘：原版新建流程只造内存对象（职业在新建时
            // 选定），deck_no 没有对应文件；保存时按参数全量建文件。已存在的
            // 卡组仍走「读盘 → 更新字段」的老路。
            string targetPath = CustomDeckStore.GetDeckPath(deckNo);
            bool fileExisted = File.Exists(targetPath);
            JsonData data = fileExisted
                ? JsonMapper.ToObject(File.ReadAllText(targetPath))
                : new JsonData();
            if (!fileExisted)
            {
                data.SetJsonType(JsonType.Object);
                data["deck_no"] = deckNo;
                data["sleeve_id"] = 3000011;
                data["leader_skin_id"] = 0;
                data["deck_name"] = "";
                data["is_random_leader_skin"] = 0;
                JsonData skinIdList = new JsonData();
                skinIdList.SetJsonType(JsonType.Array);
                skinIdList.Add(0);
                data["leader_skin_id_list"] = skinIdList;
                data["is_available_deck"] = 1;
            }

            JsonData cardIdArrayJson = new JsonData();
            data["format_id"] = CustomFormatContext.DeckEditFormatId;
            // class_id 恒写入：DeckData.Initialize 对缺键的 class_id 是直接索引，
            // 缺键会让整份卡组解析抛异常 → 列表里名字和主战者封面一起消失。
            int classId = parameters.class_id;
            if (classId <= 0 && data.Keys.Contains("class_id"))
            {
                classId = data["class_id"].ToInt();
            }
            if (classId <= 0)
            {
                classId = 1;
            }
            data["class_id"] = classId;
            foreach (int cardId in parameters.card_id_array)
            {
                cardIdArrayJson.Add(cardId);
            }
            data["card_id_array"] = cardIdArrayJson;
            data["is_complete_deck"] = 1;
            // 空名保底：离线流程里名字更新任务可能没带名字（或晚于保存），空名会让
            // 列表项没有标题。用「职业名（x）」补位，x 取不与现有卡组重名的最小正整数。
            string finalName = data.Keys.Contains("deck_name") ? data["deck_name"].ToString() : null;
            if (!string.IsNullOrEmpty(parameters.deck_name))
            {
                finalName = parameters.deck_name;
            }
            if (string.IsNullOrWhiteSpace(finalName))
            {
                finalName = BuildDefaultDeckName(classId, deckNo);
            }
            data["deck_name"] = finalName;
            if (parameters.leader_skin_id > 0)
            {
                data["leader_skin_id"] = parameters.leader_skin_id;
            }
            DeckListUtility.DeckUpdate(data, __instance._updateDeckFormat, DeckAttributeType.CustomDeck);
            __instance.AchievedInfo = new AchievedInfo();
            CustomDeckStore.SaveDeck(data, fileExisted ? targetPath : null);
            return false;
        }

        /// <summary>保底卡组名：「职业名（x）」，x 从 1 起取第一个不与现有卡组重名的数字。</summary>
        private static string BuildDefaultDeckName(int classId, int deckNo)
        {
            string clan = null;
            try
            {
                clan = GameMgr.GetIns()?.GetDataMgr()?.GetClanNameByKey(classId);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[CustomFormats] 无法读取职业名称：{ex.Message}");
            }
            if (string.IsNullOrEmpty(clan))
            {
                clan = "职业" + classId;
            }

            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in CustomDeckStore.EnumerateDeckFiles())
            {
                try
                {
                    var other = JsonMapper.ToObject(File.ReadAllText(file));
                    if (!other.Keys.Contains("deck_no") || other["deck_no"].ToInt() == deckNo)
                    {
                        continue;
                    }
                    if (other.Keys.Contains("deck_name") && other["deck_name"] != null)
                    {
                        used.Add(other["deck_name"].ToString());
                    }
                }
                catch
                {
                    // 读不出来的文件不参与去重
                }
            }

            for (int i = 1; i < 1000; i++)
            {
                string candidate = $"{clan}（{i}）";
                if (used.Add(candidate))
                {
                    return candidate;
                }
            }
            return $"{clan}（{deckNo}）";
        }

        #endregion
    }
}
