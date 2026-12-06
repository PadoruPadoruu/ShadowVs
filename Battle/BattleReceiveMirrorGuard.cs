using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 接收端「区域镜像」纠偏 —— 修的是「消息声明的来源区域」与「本地镜像所在区域」
/// 不一致**这一类**缺陷，不是某一张卡的特例。
///
/// 一、这一类缺陷长什么样（2026-10-11 天体术师局确诊；2026-10-12 源码复核后扩区）
///
/// 原版协议里，接收端靠 <c>ReplaceReceivedCard.ReplaceCard</c> 把对方「按索引摆放的
/// 暗置占位卡（dummy）」替换成真实卡。它用一个**纯本地**的搜索决定这张卡在哪个区
/// （<c>SearchForDummyCardInHandAndDeck</c>，159963-159988）—— 方法名带 "HandAndDeck"，
/// 但**实际搜的是五个区**，依次：
///
///     _originalDummyCard = battlePlayer.DeckCardList     .SingleOrDefault(c =&gt; c.Index == CardIdx);  // result = true
///     if (null) _originalDummyCard = battlePlayer.HandCardList      .SingleOrDefault(...);            // result = false
///     if (null) _originalDummyCard = battlePlayer.CemeteryList      .FirstOrDefault(...);             // _isCemetary = true
///     if (null) _originalDummyCard = battlePlayer.NecromanceZoneList.FirstOrDefault(...);             // _isNecromanceZone = true
///     if (null) _originalDummyCard = battlePlayer.ReservedCardList  .FirstOrDefault(...);             // _isReserved = true
///
/// ⚠️ 关键陷阱：<c>result</c>（= isCardInDeck）**只有手牌命中时才置 false**。命中
/// 墓地 / 暗墓 / 保留区时 <c>result</c> **仍然是 true**，而随后
/// <c>ReplaceCardInList</c>(160475) 按
/// `_isReserved → _isCemetary → _isNecromanceZone → (isCardInDeck ? Deck : Hand)`
/// 选表 —— 三个标志优先于 isCardInDeck，于是真卡被塞回**墓地/暗墓/保留区**。
///
/// 它**完全不看消息里声明的 `from`**。官方服务端保证接收端镜像永远正确，所以
/// 「牌堆优先」在官方环境里等价于「唯一命中的那个区」。但 mod 环境下两端各自本地模拟
/// 抽牌/洗牌，镜像可能漂移（2026-10-12 定因：最常见的「从牌堆随机抽 1 张」在协议层
/// **根本不传索引** —— `IsNeedUnapprovedListSkill`(150548) 对
/// `card_type=all&amp;random_count=1` 返回 false，实测整局 `unapproved=[]`，两端只能靠
/// 「牌堆顺序一致 + RNG 同步」各自算同一张牌）。于是任意一张卡的镜像落区都可能与实际不符：
///
///  · 从**手牌打出**的卡，镜像留在牌堆 → 塞回 DeckCardList
///  · 从**手牌打出**的卡，镜像在墓地 → 塞回 CemeteryList   ← 2026-10-12 实测
///     → OperateReceiveChecker.IsOperateReceive 里
///       GetCardPlaceState(BattleEnemy, playIdx) != Hand → 记 "notHandCard" → return false
///     → **整条打出动作被静默丢弃**：卡渲染了一下就没了，效果永不结算
///
/// 玩家看到的就是「这张卡直接没打出去、场上什么都没有」，两端随后永久错位
/// （战场/手牌/牌堆计数全部对不上）。天体术师（126341031）之所以最先暴露，是因为
/// 它的技能含 `token_draw`（往手牌加牌），是全场唯一会改变手牌布局的技能，把潜在的
/// 错拍直接顶到台面上；但**任何一张镜像落区与发送端声明不符的卡，都会走同一条死路**
/// ——这是通用缺陷。
///
/// 2026-10-12 实测样本（`vmhost-LogOutput-r5.log:729-731`，房间 294871）：
///     known=[29:705314011*(Hand-&gt;) …]
///     ReplaceCard idx=29 cardId=705314011 zones=deck=0, hand=0, cemetery=1
///     IsOperateReceive result=False, actionType=PLAY_HAND, playIdx=29, place=Cemetery
///   —— 声明 from=Hand、镜像却在墓地，整条打出被丢弃，紧接着 `[Consistency] 检测到失步`。
///
/// 二、修法（只纠偏、不改卡牌效果）
///
/// 消息里的 `from` 是**发送端声明的权威区域**（<c>HiddenCardRevealer</c> 对打出卡写的是
/// 登记表里这张牌离开的真实区域；uList 条目带的 `from` 来自发送端本身）。当
/// `_fromState` 明确为 Deck/Hand，而本地 dummy 恰好落在**另一个**区（含墓地/暗墓/保留区）时，
/// 把 dummy **搬**到声明区域、并**清掉** `_isCemetary` / `_isNecromanceZone` /
/// `_isReserved` 三个标志，再让原版逻辑照常跑：
///
///   · 搬 + 清标志之后 <c>ReplaceCardInList</c> 才会按 `isCardInDeck` 落到正确的列表
///     （不清标志的话三个标志优先于 isCardInDeck，卡仍会被塞回墓地）；
///   · `GetCardPlaceState` 返回 Hand → `IsOperateReceive` 通过 → 效果正常结算。
///
/// ⚠️ 为什么必须连标志一起清：这三个标志是原方法在**已经跑完之后**才写进实例状态的，
/// 本补丁是 postfix，只能事后修正。只搬列表不清标志等于没搬。
///
/// 卡的对象、身份、技能、费用一律不动 —— 只动「它在哪个列表里」这一件簿记，
/// 而且只在本就漂移时才动。正常对局（镜像正确）下 `_fromState` 与命中区永远一致，
/// 本补丁一个字都不改。
///
/// 三、为什么不是「先修随机流」
///
/// 随机流错拍（<see cref="Shadowbus.Server.BattleRandomSync"/>）是漂移的**上游原因**，
/// 但它只能「只前进不回退」地自校正，且 Deal/Ready 不带 spin，短期内无法做到零漂移。
/// 本补丁是接收端的**兜底**：无论上游为什么漂移，只要发送端如实声明了来源区域，
/// 接收端就不会把一张手牌当成牌堆牌、把整条动作丢掉。两者互补，不冲突。
///
/// 四、安全边界（⚠️ 2026-10-16 第二次修订：判据来源变了）
///
/// · 只在联机对局（<c>GameMgr.IsNetworkBattle</c>）生效；
/// · 只在**有明确出处**的来源区声明下纠偏，二者之一（见
///   <see cref="TryResolveDeclaredPlace"/>）：uList 里发送端自己声明的 `from`、
///   或本条打出卡（PLAY_HAND 系列）。葬送目标按其原生语义恒为手牌。
///   **不再采信 `_fromState` 本身** —— 报文缺 `from` 时它是接收端自己猜的，
///   而且猜的时候连玩家对象都取错了（详见 <see cref="SearchPostfix"/> 注释）；
///   旧版据此搬卡，正是「有些葬送对手侧不生效」的直接原因（房间 259641）。
/// · 只在「目标索引在 Deck/Hand/Cemetery/Necromance/Reserved 五个列表里
///   **恰好命中一个**」时动手（唯一性检查）；
/// · 命中 0 个（dummy 为 null，原方法本就返回 null）或命中 &gt;1 个（索引应唯一，
///   属更深的镜像损坏）都**只报警不动手**，避免把异常扩散；
/// · 搬移时同时清 `_isCemetary`/`_isNecromanceZone`/`_isReserved`，保证
///   `ReplaceCardInList` 按 `isCardInDeck` 落表；
/// · 全程 try/catch，异常只记 Debug，绝不影响对局。
/// </summary>
internal static class BattleReceiveMirrorGuard
{
    private const int MaxLoudLogs = 12;

    private static readonly FieldInfo OriginalDummyField =
        AccessTools.Field(typeof(ReplaceReceivedCard), "_originalDummyCard");

    private static readonly FieldInfo FromStateField =
        AccessTools.Field(typeof(ReplaceReceivedCard), "_fromState");

    private static readonly FieldInfo ReservedField =
        AccessTools.Field(typeof(ReplaceReceivedCard), "_isReserved");

    private static readonly FieldInfo CemetaryField =
        AccessTools.Field(typeof(ReplaceReceivedCard), "_isCemetary");

    private static readonly FieldInfo NecromanceField =
        AccessTools.Field(typeof(ReplaceReceivedCard), "_isNecromanceZone");

    private static int _loudLogs;
    private static int _deckToHand;
    private static int _handToDeck;
    private static int _otherToHand;
    private static int _otherToDeck;
    private static int _ambiguous;
    private static int _orphanReplace;
    private static int _noSource;
    private static int _duplicateIndex;

    /// <summary>
    /// 在「按本地镜像搜索 dummy」之后纠偏：若消息声明的来源区与命中区不符，
    /// 把 dummy 搬到声明区，并改正 <paramref name="__result"/>（= isCardInDeck）。
    ///
    /// <paramref name="__result"/> 的语义：原方法初值为 true，**只有**在牌堆没找到、
    /// 改到手牌找到时才置 false。也就是说 <c>__result == true</c> 表示「没落在手牌」
    /// （可能在牌堆，也可能在墓地/暗墓/保留区）。
    /// </summary>
    [HarmonyPatch(typeof(ReplaceReceivedCard), "SearchForDummyCardInHandAndDeck")]
    [HarmonyPostfix]
    private static void SearchPostfix(
        ReplaceReceivedCard __instance,
        BattlePlayerBase battlePlayer,
        ref bool __result)
    {
        try
        {
            if (!IsNetworkBattle() || __instance == null || battlePlayer == null)
                return;

            var dummy = OriginalDummyField?.GetValue(__instance) as BattleCardBase;
            if (dummy == null)
            {
                // dummy 不在五个候选区里（原方法的搜索范围之外，例如牌已在战场）
                // —— 原方法本就返回 null，本补丁无从纠偏。
                return;
            }

            // ★2026-10-16（房间 259641 双端实测后重写判据）：**不再直接采信
            // `_fromState`**。理由是那条值并不总是「发送端的声明」——
            // 接收端 `NetworkBattleReceiver.MakeReceiveCardData`(154974/154978) 在报文
            // 缺 `from` 时会**自己猜**：
            //     fromState = GetCardPlaceState(mgr.GetBattlePlayer(cardDataModel.isOpponent), Index)
            // 而 `isOpponent = (isSelf != 1)`，中继又把视角翻转成 `isSelf=0`
            // ⇒ `GetBattlePlayer` 拿到的是**本方**玩家对象 ⇒ 猜出来的是「本地同索引那张
            // 牌在哪」，与对方这张牌毫无关系。
            //
            // 259641 局的现场：葬送目标 idx=17（对手手牌里的一张）在报文中没有 `from`，
            // 猜成 Deck，而本地镜像把它放在手牌 ⇒ 旧判据「声明 from=牌堆，但镜像把它放在
            // 手牌」把它**搬进了牌堆** ⇒ 接收端 `SkillPreprocessBurialRite.Start` 走
            // `HandCardToField` 时找不到这张牌 ⇒ 抛
            // 「Target card was not found in hand cards」⇒ 对手侧葬送不生效。
            // 既然猜测不可信，就只认「有明确出处的声明」。
            if (!TryResolveDeclaredPlace(__instance, battlePlayer, out bool declaredDeck, out string declaredSource))
                return;

            int index = __instance.CardIdx;

            // 按索引在五个候选区里统计命中，顺序与原方法逐字一致。
            // 索引本该唯一：命中 0 个说明原方法同样没找到 dummy（ReplaceCard 会返回 null）；
            // 命中 >1 个说明镜像已损坏得更深。两种情况都只报警不动手。
            int hits = 0;
            List<BattleCardBase> actual = null;
            string actualName = null;
            CountList(battlePlayer.DeckCardList, "牌堆", index, ref hits, ref actual, ref actualName);
            CountList(battlePlayer.HandCardList, "手牌", index, ref hits, ref actual, ref actualName);
            CountList(battlePlayer.CemeteryList, "墓地", index, ref hits, ref actual, ref actualName);
            CountList(battlePlayer.NecromanceZoneList, "暗墓", index, ref hits, ref actual, ref actualName);
            CountList(battlePlayer.ReservedCardList, "保留区", index, ref hits, ref actual, ref actualName);

            if (hits == 0)
            {
                // dummy 不在任何候选区——原方法也返回 null，本补丁无从纠偏。
                return;
            }

            if (hits > 1)
            {
                if (_ambiguous++ < MaxLoudLogs)
                {
                    Plugin.Logger.LogError(
                        $"[MirrorGuard] 索引 {index}({__instance.CardId}) 在对方 {hits} 个区同时命中" +
                        $"（最后命中：{actualName}）——索引应唯一，镜像已损坏。" +
                        "本条不纠偏，请连同对方的 [HiddenDiag] receive 行上报。");
                }
                return;
            }

            List<BattleCardBase> declared = declaredDeck
                ? battlePlayer.DeckCardList
                : battlePlayer.HandCardList;
            string declaredName = declaredDeck ? "牌堆" : "手牌";
            if (declared == null)
                return;

            if (ReferenceEquals(actual, declared))
            {
                // 镜像正确：声明区与实际区一致，本补丁一个字都不改。
                return;
            }

            if (!actual.Remove(dummy))
                return;

            declared.Add(dummy);

            // 必须连标志一起清：ReplaceCardInList 里 _isReserved/_isCemetary/
            // _isNecromanceZone 优先于 isCardInDeck，只搬列表不清标志等于没搬。
            ClearZoneFlags(__instance);

            __result = declaredDeck; // isCardInDeck：落在牌堆为 true，落在手牌为 false

            // ★ 2026-10-16（房间 786951 / 320371 双端确诊）：只搬**模型**是不够的，
            // 还必须把**手牌视图条目**与模型对齐，否则引擎随后那一步销毁占位视图
            // 的 GameObject 时会留下「已销毁的视图条目」，把整条出牌动作炸掉。
            //
            // 证据链（反编译逐条核对）：
            //  1) `ReplaceReceivedCard.CreateReplaceDummyCardVfx`(1604xx) 只在
            //     `if (!isCardInDeck)` 分支里调
            //     `HandView.ReplaceCardInViewWithoutRearrange(dummyView, receivedView)`
            //     —— 判为「来自牌堆」时整段跳过，**视图不会被换掉**；
            //  2) 但同一函数的尾段**无条件**走
            //     `WaitToReady(receivedCard, dummyCardView.GameObject)` →
            //     `DestroyImmediate(dummyGameObject)`（非实时联机则直接销毁）；
            //  3) 于是 dummy 的视图条目仍留在手牌视图列表里，而它的 GameObject
            //     已经没了 ⇒ 下一次 `HandControlEnemy/Player.RearrangeHand` 遍历到它时
            //     `iTween.Stop(已销毁的 GameObject)` 抛 NullReferenceException
            //     ⇒ `OperateMgr.PlayCard` 整条中断 ⇒ **葬送/召唤等效果永不结算**
            //     （实测日志顺序：[MirrorGuard] 那一行之后紧跟着
            //      `[ReplayGuard] PlayActionMove 回放抛异常 … NullReferenceException …
            //       at iTween.Stop → HandControlEnemy.RearrangeHand → RemoveCardFromView`）。
            // 反方向同理会炸：改判为手牌时引擎会调
            // `ReplaceCardInViewWithoutRearrange(dummyView, receivedView)`，而它的实现是
            // `Insert(_battleCardViewList.IndexOf(originalView), newView)` ——
            // originalView 不在列表时 IndexOf 返回 -1，`Insert(-1, …)` 直接抛
            // ArgumentOutOfRangeException。
            //
            // 正解就是「视图列表跟着模型列表走」。原版自己也是这么补的：
            // `RecoveryReplaceReceivedCard.CreateActualCard`(1605xx) 在销毁 dummy 的
            // GameObject 之后显式补了 `HandView.RemoveCardFromViewWithoutRearrange(...)`。
            SyncHandViewForDummy(battlePlayer, dummy);

            if (declaredDeck)
            {
                if (ReferenceEquals(actual, battlePlayer.HandCardList)) _handToDeck++;
                else _otherToDeck++;
            }
            else
            {
                if (ReferenceEquals(actual, battlePlayer.DeckCardList)) _deckToHand++;
                else _otherToHand++;
            }

            if (_loudLogs++ < MaxLoudLogs)
            {
                object rawFrom = FromStateField?.GetValue(__instance);
                Plugin.Logger.LogWarning(
                    $"[MirrorGuard] 卡 idx={index}({__instance.CardId}) 声明 from={declaredName}" +
                    $"（依据：{declaredSource}；报文 _fromState={rawFrom}），" +
                    $"但镜像把它放在「{actualName}」——已搬回{declaredName}" +
                    $"（{actualName} {actual.Count + 1}→{actual.Count}，{declaredName} " +
                    $"{declared.Count - 1}→{declared.Count}），并清掉 _isCemetary/" +
                    "_isNecromanceZone/_isReserved，同时把手牌视图条目与模型对齐" +
                    "（不对齐的话引擎随后销毁该占位视图的 GameObject 会留下已销毁条目，" +
                    "下一次手牌重排 iTween.Stop(null) 抛 NRE、整条出牌被丢弃）。" +
                    $"不搬的话 ReplaceCardInList 会把它塞回{actualName}，" +
                    "IsOperateReceive 判 notHandCard、整条动作被静默丢弃。");
            }
        }
        catch (Exception ex)
        {
            // 纠偏绝不影响对局。
            Plugin.Logger.LogDebug("[MirrorGuard] SearchPostfix 异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>
    /// <c>ReplaceCardInList</c> 的防崩溃护栏。原实现：
    ///
    ///     int index = list.IndexOf(_originalDummyCard);
    ///     list[index] = receivedCard;          // ← index == -1 时 list[-1] 直接抛越界
    ///
    /// 一旦上面的纠偏没能覆盖到（例如声明区域缺失、或镜像损坏得更深），
    /// <c>IndexOf</c> 会返回 -1，随后 <c>list[-1] = ...</c> 抛
    /// <c>IndexOutOfRangeException</c>，把整条接收管线打断——比「卡放错区」更糟。
    /// 这里兜住：目标列表没有 dummy 时，退回它**实际所在的列表**原位替换，
    /// 并高声报错，让问题可见而不是崩掉。
    /// </summary>
    [HarmonyPatch(typeof(ReplaceReceivedCard), "ReplaceCardInList")]
    [HarmonyPrefix]
    private static bool ReplaceCardInListPrefix(
        ReplaceReceivedCard __instance,
        BattlePlayerBase battlePlayer,
        BattleCardBase receivedCard,
        bool isCardInDeck)
    {
        try
        {
            if (!IsNetworkBattle() || __instance == null ||
                battlePlayer == null || receivedCard == null)
            {
                return true;
            }

            var dummy = OriginalDummyField?.GetValue(__instance) as BattleCardBase;
            if (dummy == null)
                return true;

            List<BattleCardBase> target = ChooseTargetList(__instance, battlePlayer, isCardInDeck);
            if (target == null)
                return true;

            if (target.IndexOf(dummy) >= 0)
                return true; // 正常路径：交回原实现。

            // 目标列表里没有 dummy —— 原实现会在这里抛越界。
            List<BattleCardBase> actual = FindListContaining(battlePlayer, dummy);
            if (actual == null)
            {
                if (_orphanReplace++ < MaxLoudLogs)
                {
                    Plugin.Logger.LogError(
                        $"[MirrorGuard] ReplaceCardInList idx={__instance.CardIdx}：" +
                        "dummy 不在目标列表、也不在任何已知列表——跳过放置以免崩溃。" +
                        "该卡本局可能缺失，请上报本行。");
                }
                return false; // 跳过原实现，不让它抛越界。
            }

            int at = actual.IndexOf(dummy);
            actual[at] = receivedCard;
            if (_orphanReplace++ < MaxLoudLogs)
            {
                Plugin.Logger.LogError(
                    $"[MirrorGuard] ReplaceCardInList idx={__instance.CardIdx}：" +
                    $"dummy 不在目标列表（isCardInDeck={isCardInDeck}），已在它实际所在的列表" +
                    $"原位替换，避免 list[-1] 越界崩溃。若本局随后失步，请上报本行。");
            }
            return false; // 已处理。
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[MirrorGuard] ReplaceCardInList 护栏异常（忽略）：" + ex.Message);
            return true; // 护栏自身出错时交回原实现。
        }
    }

    /// <summary>
    /// 容错版「原样」搜索。
    ///
    /// 原方法对**牌堆 / 手牌**用的是 <c>SingleOrDefault</c>：只要某个区里出现
    /// **两个同索引**的条目，它就抛
    /// <c>InvalidOperationException: Sequence contains more than one matching element</c>。
    /// 关键点是**这个异常发生在方法内部**，于是：
    ///   · 本类的纠偏是 Postfix，`SearchPostfix` 不会被调用；
    ///   · `ReplaceCard` 被中断，牌不会被创建；
    ///   · 异常一路冒到 `NetworkBattleData.BeforeSettingReceiveData` → `ConductReceiveData`，
    ///     把整条接收管线打断（这一手连同之后的消息一起丢）。
    ///
    /// 索引重复在 mod 环境里不是不可能：两端各自本地模拟抽牌/洗牌，镜像漂移时同一索引
    /// 同时留在牌堆与手牌上是有机会出现的（`[MirrorGuard] … 多个区同时命中` 报的就是
    /// 这一类）。这里改成 <c>FirstOrDefault</c> 语义并高声报错。
    ///
    /// ⚠️ 安全边界：**只有原方法本来会抛异常时才有行为差异** —— 两个区的同索引计数都
    /// ≤1 时，本 Prefix 直接 `return true` 把控制权交回原实现，一个字节都不改。
    /// </summary>
    [HarmonyPatch(typeof(ReplaceReceivedCard), "SearchForDummyCardInHandAndDeck")]
    [HarmonyPrefix]
    private static bool SearchPrefix(
        ReplaceReceivedCard __instance,
        BattlePlayerBase battlePlayer,
        ref bool __result)
    {
        try
        {
            if (!IsNetworkBattle() || __instance == null || battlePlayer == null)
                return true;

            int index = __instance.CardIdx;

            int deckMatches;
            BattleCardBase dummy = FirstByIndex(battlePlayer.DeckCardList, index, out deckMatches);
            bool inDeck = dummy != null;

            int handMatches = 0;
            if (dummy == null)
                dummy = FirstByIndex(battlePlayer.HandCardList, index, out handMatches);

            bool inCemetery = false;
            bool inNecromance = false;
            bool inReserved = false;
            if (dummy == null)
            {
                dummy = FirstByIndex(battlePlayer.CemeteryList, index, out _);
                inCemetery = dummy != null;
            }
            if (dummy == null)
            {
                dummy = FirstByIndex(battlePlayer.NecromanceZoneList, index, out _);
                inNecromance = dummy != null;
            }
            if (dummy == null)
            {
                dummy = FirstByIndex(battlePlayer.ReservedCardList, index, out _);
                inReserved = dummy != null;
            }

            if (deckMatches <= 1 && handMatches <= 1)
            {
                // 与原方法完全等价 —— 交回原实现，零行为差异。
                return true;
            }

            OriginalDummyField?.SetValue(__instance, dummy);
            TrySet(ReservedField, __instance, inReserved);
            TrySet(CemetaryField, __instance, inCemetery);
            TrySet(NecromanceField, __instance, inNecromance);
            __result = inDeck;

            if (_duplicateIndex++ < MaxLoudLogs)
            {
                Plugin.Logger.LogError(
                    $"[MirrorGuard] 索引 {index}({__instance.CardId}) 在对方牌堆/手牌各命中 " +
                    $"{deckMatches}/{handMatches} 次——原方法会抛 InvalidOperationException" +
                    "（SingleOrDefault）并打断整条接收管线。已按原顺序取第一条" +
                    $"（落在{(inDeck ? "牌堆" : inCemetery ? "墓地" : inNecromance ? "暗墓" : inReserved ? "保留区" : "手牌")}）。" +
                    "索引重复说明镜像漂移得更深，请上报本行。");
            }
            return false; // 已处理，跳过原实现。
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[MirrorGuard] SearchPrefix 异常（忽略）：" + ex.Message);
            return true; // 护栏自身出错时交回原实现。
        }
    }

    /// <summary>按索引取**第一个**命中的卡（原顺序），并带出命中次数。</summary>
    private static BattleCardBase FirstByIndex(List<BattleCardBase> list, int index, out int matches)
    {
        matches = 0;
        BattleCardBase first = null;
        if (list == null)
            return null;

        for (int i = 0; i < list.Count; i++)
        {
            BattleCardBase card = list[i];
            if (card == null || card.Index != index)
                continue;
            matches++;
            if (first == null)
                first = card;
        }
        return first;
    }

    /// <summary>
    /// 解析「这张牌应当落在哪个隐藏区」——**只认有明确出处的声明**。
    ///
    /// 判据按权威性排序（每一条都能在原生代码里指到出处）：
    ///
    ///  ① **本条的葬送目标** ⇒ 手牌。
    ///     `ReceiveData.burialRateList` 就是接收端解析 keyAction 得到的葬送索引；
    ///     重放时 `SkillPreprocessBurialRite.Start`(80035) →
    ///     `CardManagement(SUMMON_TYPE.HAND)` → `PickCard` → `HandCardToField`(43126)
    ///     用的是 `HandCardList.SingleOrDefault(c == targetCard)`，不在手牌就抛
    ///     「Target card was not found in hand cards」。所以手牌是**代码路径的硬要求**。
    ///
    ///  ② **uList 里发送端自己声明的 `from`**。
    ///     `AddRegisterMoveCard(card, GetCardPlaceState(发送端自己, index), to, skill)`
    ///     写的就是发送端引擎当时的真实区；它原样进入 uList，是本补丁能拿到的最权威
    ///     声明（无需依赖已知有坑的 `_fromState` 猜测路径）。
    ///
    ///  ③ **本条的打出卡**（`playCardIndex`，且 actionType 是 PLAY_HAND / PLAY_HAND_SELECT）
    ///     ⇒ 手牌。原生 `OperateReceiveChecker.IsOperateReceive`(158044) 对这两个
    ///     actionType 明确要求
    ///     `GetCardPlaceState(BattleEnemy, playCardIndex) == Hand`，否则记
    ///     notHandCard 并 **return false ⇒ 整条打出动作被静默丢弃**（2026-10-12 294871 局）。
    ///
    ///  ④ 其余索引：`_fromState` 可能只是「报文缺 from 时的本地猜测」，而且猜的时候
    ///     玩家对象都取错了（见 <see cref="SearchPostfix"/> 注释）⇒ **不纠偏**，
    ///     保留原生「按本地镜像落区」的行为。宁可不动，也不能按随机猜测搬卡。
    /// </summary>
    private static bool TryResolveDeclaredPlace(
        ReplaceReceivedCard instance,
        BattlePlayerBase battlePlayer,
        out bool declaredDeck,
        out string source)
    {
        declaredDeck = false;
        source = null;

        int index = instance.CardIdx;
        NetworkBattleReceiver.ReceiveData data = GetReceiveData(battlePlayer);
        if (data == null)
            return false;

        // ① 葬送目标：恒为手牌（原生 HandCardToField 的硬要求）。
        if (data.burialRateList != null && data.burialRateList.Contains(index))
        {
            declaredDeck = false;
            source = "本条葬送目标（原生 HandCardToField 要求在手牌）";
            return true;
        }

        // ② uList 里发送端自己声明的来源区。
        if (data.unapprovedList != null)
        {
            for (int i = 0; i < data.unapprovedList.Count; i++)
            {
                CardDataModel card = data.unapprovedList[i];
                if (card == null || card.Index != index)
                    continue;

                // ★ 这里必须用**移动终点**，不能用来源区。
                //
                // uList 的一条是「from → to」的移动声明：抽牌就是 Deck->Hand。
                // fromState 只是**起点**（牌堆），卡移动后其实在**终点**（手牌）。
                // 旧代码拿 fromState 当归属区，于是把刚抽到手牌的卡又搬回牌堆 ——
                // 接收端随后 IsOperateReceive(:158124) 判 GetCardPlaceState != Hand，
                // 整条动作被静默丢弃。
                // 实测（2026-10-17 房间 179254）：idx=41/42/44 三条 uList 全是
                // `41:0(Deck->Hand)`，三条全部被搬回牌堆，三条打出全部 notHandCard，
                // 对局自此永久不对称。日志原文：
                //   [MirrorGuard] 卡 idx=41(126741021) 声明 from=牌堆（依据：uList
                //   来源区声明；报文 _fromState=Hand），但镜像把它放在「手牌」——已搬回牌堆
                // 注意它自己都打印了「报文 _fromState=Hand」，却仍按 uList 的起点搬。
                NetworkBattleDefine.NetworkCardPlaceState zone = card.fromState;
                IEnumerable<NetworkBattleDefine.NetworkCardPlaceState> toStates =
                    card.ToStateList;
                if (toStates != null)
                {
                    foreach (NetworkBattleDefine.NetworkCardPlaceState to in toStates)
                    {
                        if (to != NetworkBattleDefine.NetworkCardPlaceState.None)
                            zone = to;
                    }
                }

                if (zone != NetworkBattleDefine.NetworkCardPlaceState.Deck &&
                    zone != NetworkBattleDefine.NetworkCardPlaceState.Hand)
                {
                    // 声明的是别的区（墓地/放逐/…），那些区由别的路径负责，本补丁不介入。
                    return false;
                }

                declaredDeck = zone == NetworkBattleDefine.NetworkCardPlaceState.Deck;
                source = zone == card.fromState
                    ? "uList 来源区声明"
                    : "uList 目标区声明（移动终点 " + card.fromState + "→" + zone + "）";
                return true;
            }
        }

        // ③ 本条打出卡（PLAY_HAND 系列）：原生 IsOperateReceive 要求它在手牌。
        if (data.playCardIndex == index &&
            (data.actionType == NetworkBattleDefine.PlayActionType.PLAY_HAND ||
             data.actionType == NetworkBattleDefine.PlayActionType.PLAY_HAND_SELECT))
        {
            declaredDeck = false;
            source = "本条打出卡（原生 IsOperateReceive 要求在手牌）";
            return true;
        }

        // ④ 没有权威出处：不纠偏。
        if (_noSource++ < MaxLoudLogs)
        {
            Plugin.Logger.LogInfo(
                $"[MirrorGuard] idx={index}({instance.CardId}) 没有可信的来源区声明" +
                $"（报文 _fromState={FromStateField?.GetValue(instance)} 可能是接收端自己猜的），" +
                "本补丁不动它，保留原生镜像结果。");
        }
        return false;
    }

    private static NetworkBattleReceiver.ReceiveData GetReceiveData(BattlePlayerBase battlePlayer)
    {
        try
        {
            var mgr = battlePlayer?.BattleMgr as NetworkBattleManagerBase;
            return mgr?.networkBattleData?.GetReceiveData();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把 dummy 的**手牌视图条目**与「它现在是否真在 <c>HandCardList</c> 里」对齐。
    ///
    /// 幂等：在就补上（<c>AddCardToViewWithoutRearrange</c> 内部自带 Contains 检查），
    /// 不在就移除（<c>RemoveCardFromViewWithoutRearrange</c> 内部自带 Remove 检查）。
    /// 视图列表与模型列表一致之后，引擎无论走哪个分支都不会留下「已销毁的视图条目」：
    ///   · isCardInDeck=true  → 引擎不换视图，只销毁 dummy 的 GameObject，
    ///     而该条目已经被我们移除 ⇒ 下一次重排不会碰到它；
    ///   · isCardInDeck=false → 引擎 `ReplaceCardInViewWithoutRearrange` 能在列表里
    ///     找到 dummy 的视图（IndexOf ≥ 0）⇒ 正常原位替换，不会 Insert(-1) 越界。
    ///
    /// 任何失败只记 Debug，绝不影响对局（与本体其它纠偏同样的安全边界）。
    /// </summary>
    private static void SyncHandViewForDummy(BattlePlayerBase battlePlayer, BattleCardBase dummy)
    {
        try
        {
            if (battlePlayer == null || dummy == null)
                return;

            var dummyView = dummy.BattleCardView;
            if (dummyView == null)
                return;

            var battleView = battlePlayer.BattleView;
            if (battleView == null)
                return;

            var handView = battleView.HandView;
            if (handView == null)
                return;

            if (ContainsRef(battlePlayer.HandCardList, dummy))
                handView.AddCardToViewWithoutRearrange(dummyView);
            else
                handView.RemoveCardFromViewWithoutRearrange(dummyView);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug("[MirrorGuard] 手牌视图同步异常（忽略）：" + ex.Message);
        }
    }

    /// <summary>与原实现逐字一致的列表选择顺序。</summary>
    private static List<BattleCardBase> ChooseTargetList(
        ReplaceReceivedCard instance, BattlePlayerBase player, bool isCardInDeck)
    {
        if (GetBool(ReservedField, instance))
            return player.ReservedCardList;
        if (GetBool(CemetaryField, instance))
            return player.CemeteryList;
        if (GetBool(NecromanceField, instance))
            return player.NecromanceZoneList;
        return isCardInDeck ? player.DeckCardList : player.HandCardList;
    }

    private static List<BattleCardBase> FindListContaining(
        BattlePlayerBase player, BattleCardBase card)
    {
        if (ContainsRef(player.ReservedCardList, card)) return player.ReservedCardList;
        if (ContainsRef(player.CemeteryList, card)) return player.CemeteryList;
        if (ContainsRef(player.NecromanceZoneList, card)) return player.NecromanceZoneList;
        if (ContainsRef(player.DeckCardList, card)) return player.DeckCardList;
        if (ContainsRef(player.HandCardList, card)) return player.HandCardList;
        if (ContainsRef(player.ClassAndInPlayCardList, card)) return player.ClassAndInPlayCardList;
        if (ContainsRef(player.BanishList, card)) return player.BanishList;
        return null;
    }

    /// <summary>
    /// 统计某个区里有多少张卡的 <c>Index</c> 命中，并把最后一个命中的列表/名称带出去。
    /// 与原方法的搜索顺序一致，供唯一性检查使用。
    /// </summary>
    private static void CountList(
        List<BattleCardBase> list,
        string name,
        int index,
        ref int hits,
        ref List<BattleCardBase> only,
        ref string onlyName)
    {
        if (list == null)
            return;

        for (int i = 0; i < list.Count; i++)
        {
            BattleCardBase card = list[i];
            if (card != null && card.Index == index)
            {
                hits++;
                only = list;
                onlyName = name;
            }
        }
    }

    /// <summary>
    /// 清掉原方法写在实例上的三个「非隐藏区」标志。
    /// <c>ReplaceCardInList</c> 的选表顺序是
    /// `_isReserved → _isCemetary → _isNecromanceZone → (isCardInDeck ? Deck : Hand)`，
    /// 只要其中一个为真，<c>isCardInDeck</c> 就被忽略、真卡会被塞回那个区。
    /// 本补丁已经把 dummy 搬回声明区，所以这三个标志必须全部为 false。
    /// 写失败只记 Debug，绝不因为反射问题改变对局行为。
    /// </summary>
    private static void ClearZoneFlags(ReplaceReceivedCard instance)
    {
        TrySet(ReservedField, instance);
        TrySet(CemetaryField, instance);
        TrySet(NecromanceField, instance);
    }

    private static void TrySet(FieldInfo field, object instance)
    {
        TrySet(field, instance, false);
    }

    private static void TrySet(FieldInfo field, object instance, bool value)
    {
        try
        {
            if (field != null && instance != null)
                field.SetValue(instance, value);
        }
        catch
        {
            // 反射失败不能影响对局。
        }
    }

    private static bool ContainsIndex(List<BattleCardBase> list, int index)
    {
        for (int i = 0; i < list.Count; i++)
        {
            BattleCardBase card = list[i];
            if (card != null && card.Index == index)
                return true;
        }
        return false;
    }

    private static bool ContainsRef(List<BattleCardBase> list, BattleCardBase card)
    {
        if (list == null)
            return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], card))
                return true;
        }
        return false;
    }

    private static bool GetBool(FieldInfo field, object instance)
    {
        try
        {
            return field != null && instance != null && (bool)(field.GetValue(instance) ?? false);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsNetworkBattle()
    {
        try
        {
            return GameMgr.GetIns() != null && GameMgr.GetIns().IsNetworkBattle;
        }
        catch
        {
            return false;
        }
    }
}
