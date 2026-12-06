using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using Shadowbus.Server;
using Shadowbus.Server.Room;

namespace Shadowbus;

/// <summary>
/// 服务端侧「牌堆索引交换」跟踪 —— 让服务端模型跟得上客户端洗牌。
///
/// 背景：下发 <c>idxChangeSeed</c>/<c>oppoIdxChangeSeed</c> 后，
/// <c>BattlePlayerBase.AddToDeckCardIndexChange</c> 会把「加入牌堆」的牌与随机牌堆卡
/// **交换索引**（<c>SetIndex</c> 互换）。服务端 <c>CardIdentityRegistry</c> 的
/// index→cardId 表若不随之重映射，之后按索引的揭示会指到**另一张牌**——这正是类注释
/// 里记载的耦合，也是之前不敢下发种子的原因。
///
/// 方案：**主机进程观测**。主机客户端会同时模拟**双方**牌堆（它对对手牌堆用的是
/// 同一对种子），所以主机进程里一个挂钩就能观测到两边的索引交换，无需新增协议消息。
///   · Prefix 快照：记下本次 <c>AddToDeckCardList</c> 与 <c>DeckCardList</c> 里每张卡的旧索引；
///   · Postfix 差分：读出每张卡的新索引，得到「同时生效」的一组交换对，交给
///     <see cref="CardIdentityRegistry.ApplyIndexPermutation"/> 原子重映射。
///
/// 只在主机（<see cref="OnlineRuntime.IsServerRunning"/>）生效；客机进程直接跳过。
/// 纯跟踪：不改变任何战斗状态，异常全吞（Debug）。
/// </summary>
[HarmonyPatch(typeof(BattlePlayerBase), "AddToDeckCardIndexChange")]
internal static class BattleDeckShuffleTracker
{
    private static readonly PropertyInfo AddToDeckListProperty =
        AccessTools.Property(typeof(BattlePlayerBase), "AddToDeckCardList");

    private sealed class Snapshot
    {
        internal List<KeyValuePair<BattleCardBase, int>> Cards;
    }

    // 用实例做键：自身调用会递归触发对手的调用（不同实例），各自独立、天然防错配。
    private static readonly Dictionary<BattlePlayerBase, Snapshot> Snapshots =
        new Dictionary<BattlePlayerBase, Snapshot>();

    [HarmonyPrefix]
    private static void Prefix(BattlePlayerBase __instance)
    {
        try
        {
            if (__instance == null ||
                !OnlineRuntime.IsServerRunning ||
                BattleSession.ActiveIdentities == null)
            {
                return;
            }

            var cards = new List<KeyValuePair<BattleCardBase, int>>();
            if (AddToDeckListProperty?.GetValue(__instance) is List<BattleCardBase> added)
            {
                for (int i = 0; i < added.Count; i++)
                {
                    // ⚠️ 2026-10-16：同一个牌对象会**同时**出现在两个列表里 ——
                    // `AddToDeck`(Assembly-CSharp:43630) 先 `DeckCardList.Add(card)`，
                    // 再按 `IsActive && IsMulliganEnd` 决定要不要
                    // `AddToDeckCardList.Add(card)`。两边都扫就会把同一张牌采集两次，
                    // 差分成 `42->17,17->42,42->17` 这种畸形 move 列表（435281 局实测），
                    // 重映射语义随之出错。按对象引用去重（不用 Equals：牌的 Equals
                    // 语义不受本补丁控制）。
                    if (added[i] != null && !ContainsReference(cards, added[i]))
                        cards.Add(new KeyValuePair<BattleCardBase, int>(added[i], added[i].Index));
                }
            }
            List<BattleCardBase> deck = __instance.DeckCardList;
            if (deck != null)
            {
                for (int i = 0; i < deck.Count; i++)
                {
                    if (deck[i] != null && !ContainsReference(cards, deck[i]))
                        cards.Add(new KeyValuePair<BattleCardBase, int>(deck[i], deck[i].Index));
                }
            }

            Snapshots[__instance] = new Snapshot { Cards = cards };
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[IdxChange] 快照失败（忽略）：" + ex.Message);
        }
    }

    [HarmonyPostfix]
    private static void Postfix(BattlePlayerBase __instance)
    {
        try
        {
            if (__instance == null ||
                !OnlineRuntime.IsServerRunning ||
                !Snapshots.TryGetValue(__instance, out Snapshot snapshot))
            {
                return;
            }
            Snapshots.Remove(__instance);

            CardIdentityRegistry registry = BattleSession.ActiveIdentities;
            if (registry == null || snapshot.Cards == null)
                return;

            var moves = new List<KeyValuePair<int, int>>();
            for (int i = 0; i < snapshot.Cards.Count; i++)
            {
                BattleCardBase card = snapshot.Cards[i].Key;
                int before = snapshot.Cards[i].Value;
                int after = card.Index;
                if (before > 0 && after > 0 && before != after)
                    moves.Add(new KeyValuePair<int, int>(before, after));
            }
            if (moves.Count > 0)
            {
                int applied = registry.ApplyIndexPermutation(__instance.IsPlayer, moves);
                Plugin.Logger.LogInfo(
                    $"[IdxChange] 牌堆索引交换（{(__instance.IsPlayer ? "host" : "guest")}）：" +
                    Join(moves) + $"，登记表重映射 {applied} 项。");
            }

            // ⚠️ 顺序要求：**必须**排在 ApplyIndexPermutation 之后。
            // 前者按「交换前 → 交换后」重映射账本；后者用客户端真实牌堆整段覆盖。
            // 反过来的话，真实值会被再重映射一次，等于把刚校正的账本又打乱。
            // 另外无论本次有没有交换都要跑：开局发牌不产生 moves，而那段恰恰是
            // 服务端「自己先洗了一遍」与客户端「根本没洗」差异最大的时候。
            BattleDeckBindingSync.SyncFrom(__instance);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[IdxChange] 差分失败（忽略）：" + ex.Message);
        }
    }

    private static string Join(List<KeyValuePair<int, int>> moves)
    {
        var parts = new string[moves.Count];
        for (int i = 0; i < moves.Count; i++)
            parts[i] = moves[i].Key + "->" + moves[i].Value;
        return string.Join(",", parts);
    }

    /// <summary>按**对象引用**判断快照里是否已收录这张牌（见 Prefix 里的去重说明）。</summary>
    private static bool ContainsReference(
        List<KeyValuePair<BattleCardBase, int>> cards, BattleCardBase card)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            if (ReferenceEquals(cards[i].Key, card))
                return true;
        }
        return false;
    }
}

/// <summary>
/// 服务端侧「真实牌堆绑定」同步 —— 让服务端身份账本与客户端的洗牌结果对齐。
///
/// 为什么必须有这一段：服务端开战时自己洗牌（<c>_battleSeed ^ 0x13579BDF</c>），
/// 而客户端是拿服务端**下发的另一个种子**（<c>idxChangeSeed</c>）自己做确定性洗牌。
/// 两端洗出的顺序不是同一份 ⇒ 服务端的 index→cardId 表从第一张牌起就是错的
/// （实测客户端 idx=38 = 711741011、服务端账本却记 722723011）。
///
/// 洗牌算法在客户端、服务端无从复刻，所以不能靠「换个种子重洗一遍」去凑。
/// 真正可靠的来源只有一个：**主机客户端同时模拟双方牌堆**，它的
/// <c>BattlePlayerBase.DeckCardList</c> 里每张卡的 <c>Index</c>/<c>CardId</c>
/// 就是权威绑定。服务端把这些绑定收进自己的账本即可 ——
/// 权威不等于自己瞎算，而是掌握并维护唯一正确的状态副本。
///
/// 挂载点选 <c>AddToDeck</c>（Assembly-CSharp:43596，每张牌进牌堆都会走）：
/// 开局发牌、换牌洗回、检索加牌、衍生物进牌堆全部覆盖，无需另找时机点。
///
/// 只在主机进程（服务端所在进程）生效；纯观测，不改变任何战斗状态。
/// </summary>
[HarmonyPatch(typeof(BattlePlayerBase), "AddToDeck")]
internal static class BattleDeckBindingSync
{
    /// <summary>
    /// 卡组索引上界。超过它的索引一律视为「对局中生成的卡」（token / 复制 / 变身
    /// 产物），由 <c>DeclareMissingPlayCard</c> 单独补诞生声明，不写进卡组索引表。
    /// 影之诗卡组上限是 40。
    /// </summary>
    private const int MaxDeckIndex = 40;

    // 首次校正才打 Info —— 开局 40 次 AddToDeck 会把日志刷爆。
    private static readonly HashSet<string> Reported = new HashSet<string>();
    // 「牌堆里有占位卡」的告警每侧每局只打一次。
    private static readonly HashSet<string> ReportedPlaceholder = new HashSet<string>();

    /// <summary>
    /// 见过的玩家对象（双方各一个）。服务端揭示前用它主动拉取一次真实绑定，
    /// 这样就不依赖「AddToDeck 被调用的那一刻 ActiveIdentities 已经准备好」。
    /// </summary>
    private static readonly List<BattlePlayerBase> SeenPlayers = new List<BattlePlayerBase>();

    /// <summary>
    /// 新的一局开始时清掉「已报告」标记，让每局都能打出一次可核对的校正日志。
    /// 由 <c>BattleSession</c> 在发牌（Seed）时调用。
    /// </summary>
    internal static void ResetReporting()
    {
        Reported.Clear();
        ReportedPlaceholder.Clear();
    }

    /// <summary>
    /// 主动把双方当前的牌堆绑定同步进账本。由服务端在**每次出站改写之前**调用。
    ///
    /// 为什么要这一道：<c>AddToDeck</c> 只在「牌进牌堆」时触发。如果开局建牌堆发生在
    /// 服务端 <c>ActiveIdentities</c> 赋值之前（客户端进战斗场景可能早于房间开战），
    /// 那 40 次回写会全部跳过，账本就一直停留在 Seed 的错误值上。
    /// 摆在揭示前主动拉一次，时机问题就彻底不存在了。
    /// </summary>
    internal static void SyncAll()
    {
        if (!OnlineRuntime.IsServerRunning || BattleSession.ActiveIdentities == null)
            return;
        if (SeenPlayers.Count == 0)
            return;

        // 玩家对象每局可能重建：顺手清掉已销毁的引用，避免越积越多。
        for (int i = SeenPlayers.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(SeenPlayers[i], null))
                SeenPlayers.RemoveAt(i);
        }
        for (int i = 0; i < SeenPlayers.Count; i++)
            SyncFrom(SeenPlayers[i]);
    }

    [HarmonyPostfix]
    private static void Postfix(BattlePlayerBase __instance)
    {
        SyncFrom(__instance);
    }

    /// <summary>
    /// 把这一个玩家对象当前的牌堆「索引 → 卡号」绑定回写给服务端账本。
    /// 供本补丁与 <see cref="BattleDeckShuffleTracker"/> 共用 —— 后者只在真正
    /// 发生索引交换时才走完，光靠它不足以覆盖「开局发牌」这一段。
    /// </summary>
    internal static void SyncFrom(BattlePlayerBase player)
    {
        try
        {
            if (ReferenceEquals(player, null) || !OnlineRuntime.IsServerRunning)
                return;

            // ⚠️ 登记必须排在「ActiveIdentities 就绪」检查**之前**：
            // 开局建牌堆可能早于服务端开战，那 40 次调用会因账本未就绪而直接返回；
            // 若连对象都没记下来，SyncAll 之后也找不到它，账本就永远停在 Seed 的错误值。
            if (!ContainsPlayer(player))
            {
                if (SeenPlayers.Count >= 8)
                    SeenPlayers.Clear();
                SeenPlayers.Add(player);
            }

            if (BattleSession.ActiveIdentities == null)
                return;

            // 主机进程里 IsPlayer=true 的就是房间 host（与 BattleDeckShuffleTracker 同判据）。
            bool isHost = player.IsPlayer;

            string side = isHost ? "host" : "guest";

            var bindings = new List<KeyValuePair<int, int>>();
            int placeholders = 0;
            Collect(player.DeckCardList, bindings, ref placeholders);

            // 手牌也要采（2026-10-17 补盲区）。
            //
            // `AddToDeckCardIndexChange` 的换牌会把牌**从牌堆换进手牌**，而
            // `CardIdentityRegistry.ApplyIndexPermutation` 在交换后会把新住户身份
            // 清成「未知」（宁可未知不可错误）。旧实现只覆盖 `DeckCardList`，
            // 于是「换进手里那张牌」的索引永远得不到校正 —— 它一被打出就是
            // `playIdx N 身份未解析`，接收端只能给它渲染占位符（实测房间 566944：
            // playIdx 25 未解析）。手牌恰恰是「打出动作」最常涉及的区，这个盲区
            // 比牌堆更致命。
            //
            // 上限 40：手牌里可能有对局中生成的卡（token / 复制 / 变身产物，索引
            // 在卡组上界之外）。它们由 `DeclareMissingPlayCard` 单独补诞生声明，
            // 不该写进「卡组索引表」——那张表的语义是「开局发下去的那副牌」。
            int handPlaceholders = 0;
            Collect(player.HandCardList, bindings, ref handPlaceholders, MaxDeckIndex);

            // 牌堆还没成形时不做任何判断：准备阶段会预建卡，那一刻大多数卡的
            // CardId 仍是 0（未赋值），此时既谈不上「校正」，也谈不上「占位卡告警」。
            // 实测（房间 607084）准备阶段就会打出一条「guest 牌堆里有 1 张占位卡」，
            // 纯属噪音 —— 加这道门槛后再报才有意义。
            int total = bindings.Count + placeholders;
            if (total < 20)
                return;

            if (placeholders > 0 && ReportedPlaceholder.Add(side))
            {
                // 对手牌堆在主机进程里若仍是占位卡，回写会把对方账本污染成哥布林 ——
                // 所以这些条目一律跳过，并显式记下证据。
                Plugin.Logger.LogWarning(
                    $"[DeckSync] {side} 牌堆里有 {placeholders} 张占位卡" +
                    $"（DUMMY_CARD_ID 系），已跳过、不写入账本。" +
                    "若该侧是 guest 且持续出现，说明主机进程没有对手的真实牌堆数据，需要改用其它来源。");
            }
            if (bindings.Count == 0)
                return;

            int changed = BattleSession.ActiveIdentities.RebindDeck(isHost, bindings);

            // 每局每侧打一条结论行 —— 即使「没差异」也要打。
            // 否则日志里只剩「没消息」，无法区分「回写链路没跑」和「跑了但账本本来就对」
            //（房间 607084 就卡在这个盲区：changed=0 时什么都不打）。
            if (Reported.Add(side))
            {
                if (changed > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[DeckSync] 已按客户端真实牌堆校正 {side} 索引绑定：" +
                        $"{bindings.Count} 张里有 {changed} 个索引与账本原值不同 —— " +
                        "换牌索引交换后账本会把新住户身份清成「未知」，不纠正的话" +
                        "「从牌堆暗置召唤」（Deck→Field）揭示不到身份，接收端只能造占位哥布林。");
                }
                else
                {
                    Plugin.Logger.LogInfo(
                        $"[DeckSync] 核对通过：{side} 账本与客户端真实牌堆完全一致" +
                        $"（{bindings.Count} 张，无差异）—— 回写链路在工作，本局该侧无需纠正。");
                }
            }
            else if (changed > 0)
            {
                Plugin.Logger.LogDebug(
                    $"[DeckSync] {side} 牌堆绑定再次校正 {changed} 项（牌堆 {bindings.Count} 张）。");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[DeckSync] 牌堆绑定同步失败（忽略）：" + ex.Message);
        }
    }

    private static bool ContainsPlayer(BattlePlayerBase player)
    {
        for (int i = 0; i < SeenPlayers.Count; i++)
        {
            if (ReferenceEquals(SeenPlayers[i], player))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 采集一批卡对象的「索引 → 卡号」绑定。
    /// 索引或卡号非正的（尚未成形）跳过；占位卡（DUMMY_CARD_ID 系）单独计数并跳过 ——
    /// 它们代表「这一侧在这台机器上并不可见」，写进账本会把对方身份污染成哥布林。
    /// </summary>
    private static void Collect(
        List<BattleCardBase> cards,
        List<KeyValuePair<int, int>> output,
        ref int placeholders,
        int maxIndex = int.MaxValue)
    {
        if (cards == null)
            return;
        for (int i = 0; i < cards.Count; i++)
        {
            BattleCardBase card = cards[i];
            if (card == null || card.Index <= 0 || card.CardId <= 0)
                continue;
            if (card.Index > maxIndex)
                continue; // 对局中生成的卡：由 DeclareMissingPlayCard 单独声明，不进卡组索引表。
            if (IsPlaceholder(card.CardId))
            {
                placeholders++;
                continue;
            }
            output.Add(new KeyValuePair<int, int>(card.Index, card.CardId));
        }
    }

    /// <summary>哥布林占位卡（普卡 / 闪卡两张紧挨着）。</summary>
    private static bool IsPlaceholder(int cardId)
    {
        int dummy = NetworkUserInfoData.DUMMY_CARD_ID;
        return cardId == dummy || cardId == dummy + 1;
    }
}
