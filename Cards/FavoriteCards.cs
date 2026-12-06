using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using LitJson;

namespace Shadowbus
{
    /// <summary>
    /// 收藏卡牌（卡牌一览/制作、分解卡牌、卡组编辑右上角那个「收藏」按钮）的离线实现。
    ///
    /// 引擎里收藏状态**只存在** `DataMgr.FavoriteCardList`（一个 `List&lt;int&gt;`）：
    ///   · `LoadDetail.ConvertJsonData` 从存档里把它读出来；
    ///   · `CardProtectTask.Parse` 在「收藏/取消收藏」请求成功后 Add/Remove；
    ///   · 卡牌一览的筛选、`CardListTemplate.SetNum`（格子上的收藏角标）、`CardDetailUI.UpdateFavoriteButton`、
    ///     `CardCraftPanel.UpdateCraftPanel`、分解界面的 `GetFilteringIDList` 全都读它。
    ///
    /// 离线时 `CardProtectTask` 以前没被接管，于是**真发请求**、拿到空响应 → MessagePack 解密失败
    /// （实测：一点收藏按钮就弹「復号化に失敗しました」，日志里 `Task CardProtectTask not offlinized yet`）。
    ///
    /// 现在：
    ///   1. 请求离线应答 `result_code = 1`（见 <see cref="FakeConnect"/> 的空应答表），原版 `Parse` 就会
    ///      正常改 `FavoriteCardList`，按钮/角标/筛选立刻生效；
    ///   2. 改完写进 `Mods/OfflinizedTasks/FavoriteCards.json`，重启后照旧；
    ///   3. 启动时按这个文件**重建**收藏列表 —— 所以文件里没有的卡一律取消收藏
    ///      （第一次运行该文件不存在 = 清空现有全部收藏，正是需要的效果）。
    /// </summary>
    internal static class FavoriteCards
    {
        private static readonly string FilePath =
            Path.Combine("Mods", "OfflinizedTasks", "FavoriteCards.json");

        /// <summary>已经打印过「收藏列表已重建」的标记，免得卡组列表每刷新一次就写一行。</summary>
        private static bool _applied;

        private static List<int> CardPool =>
            GameMgr.GetIns()?.GetDataMgr()?.FavoriteCardList;

        /// <summary>
        /// 读盘之后重建收藏列表：以 `FavoriteCards.json` 为准，文件里没有的卡一律取消收藏。
        /// 挂在这里是因为必须晚于 `LoadDetail.ConvertJsonData`（它才会把存档里的收藏读进来）。
        /// </summary>
        internal static void Apply()
        {
            try
            {
                List<int> favorites = CardPool;
                if (favorites == null)
                {
                    return;
                }

                int fromSave = favorites.Count;
                favorites.Clear();

                List<int> stored = ReadFile();
                foreach (int cardId in stored)
                {
                    if (cardId > 0 && !favorites.Contains(cardId))
                    {
                        favorites.Add(cardId);
                    }
                }

                if (!_applied)
                {
                    _applied = true;
                    Plugin.Logger.LogInfo(
                        $"[Favorite] 收藏列表已重建：存档里 {fromSave} 张 → 现在 {favorites.Count} 张" +
                        $"（存档里不再保留，改由 {FilePath} 记录）。");
                }

                // 文件不存在时先落一个空文件：下次启动就读它了（也就再也不会把存档里的旧收藏读回来）。
                if (!File.Exists(FilePath))
                {
                    Save();
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Favorite] 重建收藏列表失败：{exception.Message}");
            }
        }

        /// <summary>`CardProtectTask` 处理成功之后（原版已经改好内存里的列表）把结果落盘。</summary>
        internal static void OnProtectHandled(Wizard.CardProtectTask task)
        {
            try
            {
                int cardId = 0;
                bool isProtected = false;

                // 任务参数是私有的，反射读一下：只为日志说得清楚，读不到也不影响保存。
                try
                {
                    object param = AccessTools.Field(typeof(Wizard.CardProtectTask), "_param")?.GetValue(task);
                    if (param != null)
                    {
                        object idValue = AccessTools.Field(param.GetType(), "card_id")?.GetValue(param);
                        object flagValue = AccessTools.Field(param.GetType(), "is_protected")?.GetValue(param);
                        if (idValue != null)
                        {
                            cardId = Convert.ToInt32(idValue);
                        }

                        if (flagValue != null)
                        {
                            isProtected = Convert.ToBoolean(flagValue);
                        }
                    }
                }
                catch (Exception)
                {
                    // 只是日志用，忽略。
                }

                Save();
                Plugin.Logger.LogInfo(
                    $"[Favorite] 卡牌 {cardId} {(isProtected ? "已收藏" : "已取消收藏")}，" +
                    $"当前收藏 {CardPool?.Count ?? 0} 张。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Favorite] 保存收藏列表失败：{exception.Message}");
            }
        }

        private static void Save()
        {
            try
            {
                List<int> favorites = CardPool ?? [];
                List<int> sorted = new List<int>(favorites);
                sorted.Sort();

                JsonData array = new JsonData();
                array.SetJsonType(JsonType.Array);
                foreach (int cardId in sorted)
                {
                    array.Add(cardId);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(FilePath) ?? ".");
                File.WriteAllText(FilePath, array.ToJson());
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Favorite] 写入 {FilePath} 失败：{exception.Message}");
            }
        }

        private static List<int> ReadFile()
        {
            List<int> result = [];
            try
            {
                if (!File.Exists(FilePath))
                {
                    return result;
                }

                JsonData data = JsonMapper.ToObject(File.ReadAllText(FilePath));
                if (data == null || !data.IsArray)
                {
                    return result;
                }

                for (int i = 0; i < data.Count; i++)
                {
                    result.Add(data[i].ToInt());
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[Favorite] 读取 {FilePath} 失败：{exception.Message}");
            }

            return result;
        }
    }

    /// <summary>
    /// 收藏/取消收藏请求处理完之后把结果落盘（`Parse` 返回值 1 = 成功）。
    /// </summary>
    public static class FavoriteCardsPatches
    {
        [HarmonyPatch(typeof(Wizard.CardProtectTask), nameof(Wizard.CardProtectTask.Parse))]
        [HarmonyPostfix]
        public static void CardProtectTask_Parse_Postfix(Wizard.CardProtectTask __instance, int __result)
        {
            if (__result != 1)
            {
                return;
            }

            FavoriteCards.OnProtectHandled(__instance);
        }

        /// <summary>由 `Plugin` 调用：在存档读完之后重建收藏列表。</summary>
        internal static void ApplyAfterLoad()
        {
            FavoriteCards.Apply();
        }
    }
}
