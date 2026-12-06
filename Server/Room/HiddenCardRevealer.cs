using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// Restores the identity reveals the official relay injected into battle
    /// messages.
    ///
    /// No client code produces a knownList - grep the stock assembly and only
    /// the receive path (NetworkBattleReceiver) and the enum definition exist.
    /// The server owned both shuffles, so it was the only party able to tell a
    /// player which of the opponent's face-down cards just became visible.
    /// Without those reveals NetworkBattleData.ReplaceReceivedCards skips the
    /// card (its unapproved entry carries cardId 0), the opponent's deck slot
    /// stays a dummy, and effects such as a deck-self summon never render.
    ///
    /// The rule is mechanical rather than per-card: a card needs revealing
    /// exactly when its identity cannot be derived from the skill itself, i.e.
    /// when it already existed in a hidden zone. Cards created by the skill
    /// (tokens) are generated identically on both sides and need no reveal.
    ///
    /// Three signals feed the reveal:
    ///   1. a uList move out of a hidden zone into a visible one, and
    ///   2. an orderList move whose is_open positions explicitly mark a draw
    ///      (or other state change) as public, and
    ///   3. an orderList register in which the sender declares cards public
    ///      without moving them (a card opened while staying in hand).
    /// Both end up in the same knownList, because that is the only receive-side
    /// field able to express "the opponent's card at index N is face up now".
    /// </summary>
    internal static class HiddenCardRevealer
    {
        // Zones whose contents the opponent cannot see. Only a card leaving
        // one of these carries an identity the receiver does not have.
        private static readonly HashSet<int> HiddenSourcePlaces = new HashSet<int>
        {
            (int)NetworkBattleDefine.NetworkCardPlaceState.Deck,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Hand
        };

        // Zones the receiver has to render. Moves into Deck/Hand/None are
        // deliberately absent: the card stays hidden and revealing it would
        // leak information the official server never disclosed.
        private static readonly HashSet<int> RevealedTargetPlaces = new HashSet<int>
        {
            (int)NetworkBattleDefine.NetworkCardPlaceState.Field,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Cemetery,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Banish,
            (int)NetworkBattleDefine.NetworkCardPlaceState.FusionIngredient,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Riding,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Reservation,
            (int)NetworkBattleDefine.NetworkCardPlaceState.Unite,
            // BlackHole(999) = 从对局中彻底移除。接收端同样要收到这次移动，
            // 否则它会把那张卡留在原区域（牌堆/手牌计数与发送端分叉）。
            (int)NetworkBattleDefine.NetworkCardPlaceState.BlackHole
        };

        // orderList registers whose payload names cards the sender is making
        // public without moving them. RegisterTool.OrderListParameter defines
        // 19 others; those are either re-derived by the receiver's own skill
        // engine or already reach it through uList / targetList, which is why
        // dropping them costs nothing. openMyCards is the one whose
        // information exists nowhere else.
        //
        // It is produced by RegisterOpenMyCards, which covers every mechanism
        // that opens a card in place: RegisterValidate.IsSendOpenMyCardsSkill
        // (self-turn-end open_card, on-banish hand-self), IsOpenMyHandSkill
        // (reveals the whole hand), Skill_update_deck.IsOpen, and
        // Skill_token_draw with an invisible target.
        private static readonly HashSet<string> RevealRegisters =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "openMyCards"
            };

        /// <summary>
        /// Adds the identities this message exposes to its knownList and
        /// returns how many entries were injected.
        ///
        /// Must run on the sender's perspective, before isSelf is flipped: the
        /// injected entries use isSelf = 1 so that the flip turns them into the
        /// receiver's "opponent card" form, which is what ReplaceReceivedCards
        /// consumes.
        ///
        /// The unapproved list is never modified. The stock receiver already
        /// reconciles uList against knownList (see
        /// NetworkBattleData.BeforeSettingReceiveData, which drops deck-to-
        /// banish unapproved entries whose knownList entry is open), and that
        /// reconciliation only holds while uList keeps its native content.
        /// </summary>
        internal static int Inject(
            JObject message,
            string uri,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;

            // Entries the sender revealed itself (banish, discard, open token
            // draw) teach the registry indexes that were never part of the
            // dealt deck, so later moves of the same card stay resolvable.
            LearnDeclaredIdentities(message, sourceIsHost, identities);

            WarnUnbridgedHiddenRegisters(message, uri, sourceIsHost, identities);

            JArray knownList = message["knownList"] as JArray;
            var resolvedIndexes = new HashSet<int>();
            CollectSenderIndexes(knownList, resolvedIndexes);

            var injected = new List<JObject>();
            // playIdx is the sender's acting card in any zone, so it is only a
            // safe reveal on PlayActions, where the card is being played and
            // therefore becomes public. Other messages carry it for cards that
            // may still be hidden in hand; those go through the uList rule
            // below or stay hidden.
            if (string.Equals(uri, "PlayActions", StringComparison.Ordinal) &&
                BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) && playIndex > 0 &&
                resolvedIndexes.Add(playIndex))
            {
                // Keep a hidden placeholder when the identity is unknown:
                // GetPlayCard() resolves the opponent card object by index
                // alone, so dropping the entry would drop the whole action.
                identities.TryResolve(sourceIsHost, playIndex, out int playCardId);
                if (playCardId <= 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                        $"playIdx {playIndex} 身份未解析 — 接收方将渲染占位符；" +
                        "若此卡之后变形/返回，预计会失步。" +
                        "若接收方卡死，请将该日志连同 theEchoWaitGuard 行一起上报。");
                }
                else if (identities.IsRecycled(sourceIsHost, playIndex))
                {
                    // 索引被复用过：同一个索引先后挂过两张不同的牌（对局中生成的 token /
                    // 变身产物 / 检索生成的牌会复用已用过的索引），账本只能留住后一个，
                    // 于是「这个索引现在是谁」是低置信的。
                    //
                    // 强行注入会把一个可能与接收端冲突的 cardId 塞进 knownList：接收端
                    // 本地同索引的卡对象其实是另一张，OperateReceiveChecker
                    // .IsOperateReceive(Assembly-CSharp:158056) 走完 GetPlayCard /
                    // GetIndexToCardBase / GetCardPlaceState 之后判 False，
                    // **整条动作被静默丢弃** —— 一端执行、另一端不执行，从此永久不对称
                    // （2026-10-17 房间 448001：guest 打出的 idx=11 在房主侧被整条跳过）。
                    //
                    // 不注入则接收端用自己本地的卡对象去判定，动作照常跑完。占位符的
                    // 代价远小于丢掉一整手 —— 服务器不该在自己不确定的时候声称自己知道。
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                        $"playIdx {playIndex} 的索引已被复用，账本身份 {playCardId} 低置信 — " +
                        "本条揭示降级为不注入 cardId（由接收端用本地卡对象判定），" +
                        "避免 IsOperateReceive 判 False 把整条动作丢掉。");
                    playCardId = 0;
                }
                // 2026-10-09 丝碧涅局确诊：接收端在条目缺 from 时会自己调
                // NetworkBattleGenericTool.GetCardPlaceState 猜区域，而那个方法按
                // Hand→Deck→Field→Cemetery→Banish→… 返回「第一个命中的区」，与
                // ReplaceCard 实际找到的区可以不一致（实测同一张牌 fromState 报
                // Cemetery、ReplaceCard 却报 zones hand=1）。打出前这张牌所在区域
                // 服务端是确定的（登记表记着它离开的那个区），写进去就能免掉接收端
                // 的猜测。注意 PlayActionType 里没有 ACCELERATE / CRYSTALLIZE——
                // 激奏与结晶在协议层就是 PLAY_HAND，「打出后去了哪里」只能靠这里的
                // from 加本条消息后续的 move 表达。
                int? fromPlace = null;
                if (identities.TryGetZone(
                        sourceIsHost,
                        playIndex,
                        out NetworkBattleDefine.NetworkCardPlaceState originZone))
                {
                    fromPlace = (int)originZone;
                }
                injected.Add(CreateKnownCard(playIndex, playCardId, playCardId > 0, fromPlace));
            }

            // FusionMove() resolves the selected ingredients from the
            // receiver's OpponentTargetDataList. Those cards are normally
            // hidden hand placeholders, so the relay must disclose their
            // identities before the targetList envelope is renamed and the
            // sender perspective is flipped. Do not apply this to ordinary
            // target selection: only fusion consumes targetList as card
            // ingredients.
            //
            // 2026-10-01 全盘检查修正：不再按 isSelf 过滤。融合素材是 sender
            // 自己的手牌，但 targetList 条目的 isSelf 编码并不总为 1（融合
            // 目标/素材混在一个列表里），按 isSelf 过滤会静默漏掉素材身份，
            // 接收方解析出 null 卡 → isEchoWait 死锁（2026-09 实测卡死路径）。
            foreach (int index in EnumerateFusionMaterialIndexes(message))
            {
                if (!resolvedIndexes.Add(index))
                    continue;
                if (identities.TryResolve(sourceIsHost, index, out int cardId))
                {
                    injected.Add(CreateKnownCard(index, cardId, true));
                }
                else
                {
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                        $"融合素材索引 {index} 身份未解析 — 接收方 " +
                        "可能为该素材渲染占位符。");
                    injected.Add(CreateKnownCard(index, 0, true));
                }
            }

            foreach (KeyValuePair<int, int> move in EnumerateHiddenMoveIndexes(message))
            {
                int index = move.Key;
                int fromPlace = move.Value;
                if (!resolvedIndexes.Add(index))
                {
                    // 条目已被发送端自己（或更早的循环）声明过：只把它缺的 from 补上。
                    // 不补的话接收端会去**猜**来源区，而那个猜法连「哪一方」都取错
                    // （见 EnumerateHiddenMoveIndexes 注释），随后任何基于 fromState 的
                    // 纠偏都会把卡搬错区、打断整条动作。
                    EnsureKnownEntryFrom(knownList, index, fromPlace);
                    continue;
                }
                // Never invent an identity. An index the server cannot resolve
                // stays hidden, exactly as it is today.
                if (identities.TryResolve(sourceIsHost, index, out int cardId))
                {
                    injected.Add(CreateKnownCard(index, cardId, true, fromPlace));
                }
                else
                {
                    // ⚠️ 2026-10-16：这条以前是**静默**的。它不是「无害」——
                    // 接收端 `NetworkBattleData.ReplaceReceivedCards`(152482) 对
                    // `CardId == 0` 的条目**只写 spellboost、不创建卡对象**
                    // （152488：CardId==0 时只 SetPrivateCardSpellboost，不进
                    // ReplaceCard）；而 `BeforeSettingReceiveData`(152466) 对
                    // knownList 与 uList 都走同一条路。于是「一张从隐藏区搬出来的牌
                    // 身份没披露」⇒ 接收端**根本没有这张卡** ⇒ 它的手牌/牌堆计数与
                    // 本地不一致 ⇒ `NetworkConsistency` 的 key1(牌堆数)/key2(手牌索引
                    // 加权和) 必然分叉 ⇒ [Consistency] 报失步。
                    // 把它显式打出来，下一次实测就能直接看到「哪一侧、哪个索引」。
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                        $"隐藏移动索引 {index} 身份未披露 — 接收端不会为它创建卡对象" +
                        "（CardId==0 只写 spellboost）⇒ 对方手牌/牌堆计数与本地不一致，" +
                        "[Consistency] 会报失步。上溯该索引的出处（换牌/变形/复制）。");
                }
            }

            foreach (int index in EnumerateOpenMoveIndexes(message))
            {
                if (!resolvedIndexes.Add(index))
                    continue;
                // is_open is an explicit sender declaration. Keep a
                // placeholder when the identity is unavailable so the stock
                // receiver can still pass its open-card condition gate.
                identities.TryResolve(sourceIsHost, index, out int cardId);
                if (cardId <= 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] 未解析的明牌移动索引 {index} " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }
                injected.Add(CreateKnownCard(index, cardId, true));
            }

            foreach (int index in EnumerateDeclaredOpenIndexes(message))
            {
                if (!resolvedIndexes.Add(index))
                    continue;
                // Unlike a zone move, the sender has explicitly declared this
                // card public, so it stays open even when the identity cannot
                // be resolved: NetworkExecutionInfoCreator gates the skill on
                // the index alone, and letting the effect resolve matters more
                // than showing the right card face.
                identities.TryResolve(sourceIsHost, index, out int cardId);
                if (cardId <= 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] 未解析的明牌索引 {index} " +
                        $"来自 {(sourceIsHost ? "host" : "guest")}");
                }
                injected.Add(CreateKnownCard(index, cardId, true));
            }

            // 埋葬（burial rite）—— 牌堆自召唤家族，**唯一**的身份通道。
            //
            // 2026-10-11 确诊（236181 局，次元超越/神器「埋葬」）：发送端对
            // `Skill_summon_card { IsDeckSelfSummon }` 在
            // `Event_SetupPlayerUnapprovedAddEvent`（Assembly-CSharp:150731）
            // **直接 `return NullVfx`，根本不写 uList** —— 于是
            // `EnumerateHiddenMoveIndexes`（只扫 uList）永远看不到这张牌。
            // 官方服务端会把身份补进 knownList，mod 必须自己补；不补的话接收端
            // 只会拿到 DUMMY_CARD_ID（100011010），卡面是占位符、技能不结算，
            // 一旦它离场/被记入战斗日志就与发送端分叉。
            //
            // 身份信息在 `keyAction` 里：`SettingBurialRiteKeyActionData` 把被埋葬
            // 的索引写进 `selectCard.cardIdx`，且 `selectCardIsOpen` **恒为 true**
            // （发送端显式声明公开）。中继侧 `KeyActionBridge.NormalizeForReceiver`
            // 会把它摊平成 `keyAction[].cardIdx`，所以两种形状都要认。
            //
            // ⚠️ 2026-10-16（房间 259641 双端实测）补第二件必须做的事：**声明 from=手牌**。
            //
            // 接收端重放葬送走的是
            //     SkillPreprocessBurialRite.Start(80035)
            //       → CardManagement(CARD_MANAGEMENT.SUMMON, SummonInfo(SUMMON_TYPE.HAND))
            //       → SummonCardManagement(42342) → SkillPlayCard → PickCard(HAND)
            //       → BattlePlayerBase.HandCardToField(43126)
            //   `HandCardToField` 是 **`HandCardList.SingleOrDefault(c == targetCard)`**，
            //   找不到就 `throw new Exception("Target card was not found in hand cards.")`。
            // 也就是说：**被葬送的牌在接收端必须落在对方手牌列表里**，否则整条
            // `OperateMgr.PlayCard` 直接抛异常、葬送效果永不结算（对手侧看到「不生效」）。
            //
            // 而 `from` 一旦缺失，接收端 MakeReceiveCardData(154978) 会自己猜区域，
            // 猜法还是拿错的一方去搜（见 EnumerateHiddenMoveIndexes 注释）。实测：
            //   第 1 次葬送 目标 idx=5  猜成 Cemetery（不在 {Deck,Hand}）⇒ 纠偏不介入
            //                ⇒ 牌留在手牌 ⇒ 正常生效；
            //   第 2 次 idx=17 猜成 Deck、第 3 次 idx=31 猜成 Deck ⇒ 牌被放进/搬进牌堆
            //                ⇒ HandCardToField 抛异常 ⇒ 两只葬送都不生效。
            // 「有些葬送生效、有些不生效」就是这个随机猜测的产物。
            //
            // 为什么恒为手牌（不是牌堆）：葬送目标由玩家**从手牌**选出 ——
            //   · `SkillPreprocessBurialRite.IsRightPrePlay`(79998) 只数
            //     `SkillInfoHandCards` 里的随从（`s != _ownerCard`）；
            //   · `Start` 里对被葬送的牌取 `HandCardList.IndexOf(burialRiteCard)`；
            //   · 本局三处召唤事件的 `[SummonDiag]` 全部 `isDeckSelf=False, isBurialRite=True`。
            foreach (int index in EnumerateBurialRiteIndexes(message))
            {
                const int handPlace = (int)NetworkBattleDefine.NetworkCardPlaceState.Hand;

                // 葬送目标是**唯一**「来源区由原生语义唯一确定」的一类：它恒从手牌选出。
                //   · `SkillPreprocessBurialRite.IsRightPrePlay`(79998) 只数 `SkillInfoHandCards`
                //     （`s != _ownerCard`，且要求 `IsUnit`）；
                //   · `Start`(80035) 对被葬送的牌取 `HandCardList.IndexOf(burialRiteCard)`；
                //   · 接收端重放走 `BattlePlayerBase.HandCardToField`(43126) =
                //     `HandCardList.SingleOrDefault(c == targetCard)`，找不到就
                //     `throw new Exception("Target card was not found in hand cards.")`
                //     ⇒ **整条 `OperateMgr.PlayCard` 中断**（玩家看到的就是「这次葬送对手那边
                //     完全没有反应」）。
                //
                // 所以这里**允许改写来源区**（`overwriteOtherZones: true`）：条目若已被声明成
                // 非手牌，就纠正成手牌。别的调用点（隐藏移动）不做改写 —— 那些牌的来源区由
                // uList 权威给出，覆盖反而会搬错区。
                //
                // 发送端自己也会把被葬送的牌写进 knownList（`selectCardIsOpen` 恒为 true，
                // 见 `SettingBurialRiteKeyActionData`(166501)），所以多数情况下是「补 from」
                // 而不是新建条目。
                int ensured = EnsureKnownEntryFrom(
                    knownList, index, handPlace, overwriteOtherZones: true);
                if (ensured == 1 || ensured == 2 || ensured == 3)
                {
                    if (ensured == 3)
                    {
                        Plugin.Logger.LogWarning(
                            $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                            $"埋葬目标索引 {index} 原来声明了**非手牌**来源区，已改写为手牌 ——" +
                            "葬送目标恒从手牌选出；不改写的话接收端会把它按别的区处理，" +
                            "HandCardToField 抛「Target card was not found in hand cards」⇒ 整条动作中断。");
                    }
                    else if (ensured == 1)
                    {
                        Plugin.Logger.LogInfo(
                            $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                            $"埋葬目标索引 {index} 补声明 from=手牌（葬送接收端走 HandCardToField，" +
                            "不作此声明会被猜成牌堆 ⇒ 抛「Target card was not found in hand cards」）。");
                    }

                    identities.TryResolve(sourceIsHost, index, out int ensuredCardId);
                    LogBurialDecision(uri, sourceIsHost, index, ensured, ensuredCardId);
                    continue;
                }

                if (!resolvedIndexes.Add(index))
                    continue;
                identities.TryResolve(sourceIsHost, index, out int cardId);
                if (cardId <= 0)
                {
                    Plugin.Logger.LogWarning(
                        $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                        $"埋葬索引 {index} 身份未解析 — 接收端会留下占位卡，其后离场即失步。");
                }
                injected.Add(CreateKnownCard(index, cardId, true, handPlace));
                LogBurialDecision(uri, sourceIsHost, index, 0, cardId);
            }

            if (injected.Count == 0)
                return 0;

            if (knownList == null)
            {
                knownList = new JArray();
                message["knownList"] = knownList;
            }
            for (int i = 0; i < injected.Count; i++)
                knownList.Add(injected[i]);

            // The identity is the one thing the server cannot verify on its
            // own: a wrong index -> cardId mapping produces a message that
            // looks correct here and fails silently inside the receiver's
            // ReplaceReceivedCard. Log the pairs so they can be compared
            // against what the opponent client actually renders.
            Plugin.Logger.LogInfo(
                $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                DescribeInjected(injected));
            return injected.Count;
        }

        private static string DescribeInjected(List<JObject> injected)
        {
            var parts = new List<string>(injected.Count);
            for (int i = 0; i < injected.Count; i++)
                parts.Add(DescribeEntry(injected[i]));
            return string.Join(" ", parts.ToArray());
        }

        /// <summary>
        /// 打印一个 knownList 条目的**全部字段**。
        ///
        /// 2026-10-09 加：`cost` 投影那次事故说明「桥接到底往条目上写了什么」必须可见。
        /// 以前这里只打 `idx=>cardId`，多出来的 `cost` / `spellboost` / `addAtk` 完全隐身，
        /// 只能靠接收端 `result=False` 反推。条目本身很小（通常 3–8 个字段），全打不心疼。
        /// </summary>
        internal static string DescribeEntry(JObject entry)
        {
            if (entry == null)
                return "null";

            var fields = new List<string>();
            foreach (JProperty property in entry.Properties())
                fields.Add($"{property.Name}={property.Value}");
            return "{" + string.Join(",", fields.ToArray()) + "}";
        }

        /// <summary>
        /// 管线末尾（所有桥接跑完、`FlipBattlePerspective` 之前）dump 整份 knownList，
        /// 复测时用来核对「发送端最终写出去的到底是什么」。空则返回 null，不打扰日志。
        /// </summary>
        internal static string DescribeKnownList(JObject message)
        {
            JArray knownList = message?["knownList"] as JArray;
            if (knownList == null || knownList.Count == 0)
                return null;

            var parts = new List<string>(knownList.Count);
            for (int i = 0; i < knownList.Count; i++)
                parts.Add(DescribeEntry(knownList[i] as JObject));
            return "[" + string.Join(" ", parts.ToArray()) + "]";
        }

        /// <summary>
        /// Applies the current card identities declared by metamorphose
        /// registers. The register is a sender-side orderList entry and is
        /// therefore authoritative for the sender's index space. Callers
        /// intentionally invoke this after PlayActions reveals so that the
        /// action's playIdx still resolves to the card that was played before
        /// its fusion transformation.
        /// </summary>
        internal static int ApplyMetamorphoses(
            JObject message,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;

            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                return 0;

            int applied = 0;
            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject metamorphose = order == null
                    ? null
                    : order["metamorphose"] as JObject;
                if (metamorphose == null || !BattleMessageSemantics.IsSenderOwned(metamorphose))
                    continue;

                JObject after = metamorphose["after"] as JObject;
                if (after == null ||
                    !BattleMessageSemantics.TryGetInt(after["cardId"], out int cardId) || cardId <= 0)
                {
                    continue;
                }

                foreach (int index in BattleMessageSemantics.EnumerateIndexes(metamorphose))
                {
                    if (identities.Transform(sourceIsHost, index, cardId))
                        applied++;
                }
            }
            return applied;
        }

        /// <summary>
        /// 结晶/激奏类打出的身份可能由同一条消息自己的 metamorphose 寄存器
        /// 首次确立——这种卡不在开局卡组种子里（对局中途被效果加进手的牌没有
        /// 预知身份），而 playIdx 的注入跑在应用变身之前，于是首帧渲染成了
        /// 暗置占位符：对方看到的结晶护符/激奏法术与操作者不一致，之后开结晶
        /// 或变形即失步（2026-10-08 丝碧涅局实测）。
        ///
        /// 在变身身份入表之后重查 playIdx：若那条注入项还没有 cardId 且现在
        /// 可解析，就把它升级为明牌。只动 playIdx 这一条——uList 的暗抽揭示
        /// 必须保持暗置，绝不能顺带打开。
        /// </summary>
        internal static int UpgradeResolvedPlay(
            JObject message,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;
            // 只认 PlayActions，与注入侧（uri=="PlayActions" 才注入 playIdx）严格
            // 对齐。Echo 等其它消息也带 playIdx 且同样走完整重写管线——若放行，
            // Echo 上 idx==playIdx 的暗置手牌占位符会被误开成明牌（信息泄露+失步）。
            if (!string.Equals(message["uri"]?.ToString(), "PlayActions", StringComparison.Ordinal))
                return 0;
            if (!BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) || playIndex <= 0)
                return 0;

            JArray knownList = message["knownList"] as JArray;
            if (knownList == null)
                return 0;

            // 2026-10-09 丝碧涅激奏局确诊（决定性）：激奏 / 结晶的打出卡必须携带
            // 「变形后的卡号」，否则接收端整条动作被拒绝。
            //
            // 接收端 NetworkBattleReceiver.MakeReceiveCardDataList 有一条硬契约：
            //     if (!_isSettingMutationAfterCardId && IsAcceleratedOrCrystallize) {
            //         mutationAfterCardId = list[0].CardId;         // knownList 第一条
            //         mutationAfterCost   = list[0].playCardCost;
            //         list[0].CardId      = transformBeforeCardId;  // 换回激奏前的原卡
            //     }
            // 随后 OperateReceiveChecker.IsOperateReceive 拿 mutationAfterCardId 去比对
            // 原卡 SkillOption 里的 card_id=（那就是激奏的变形目标），对不上就记
            // "Operate Receive Mutation MistakeID" 并 return false —— **整个打出动作
            // 被拒绝，激奏不结算**（对方看到的是原卡按通常费用打出）。
            //
            // 官方服务端 SendCardDataMaker.InsertionTransformData 正是这么做的：比较
            // transformBeforeCardId 与 playCardObj.CardId，不同就插一条 metamorphose
            // （after.cardId = 变形后的卡号）＋一条 validate。
            //
            // 我们的 Inject 跑在 ApplyMetamorphoses 之前，playIdx 从登记表拿到的是
            // 原卡号（开局 Seed 就有），而这里原来的守卫是 entry["cardId"] != null 就
            // continue —— 「已有身份」的条目一律不动，于是那条永远停留在原卡号，
            // 接收端校验必然失败。这就是「丝碧涅激奏还是不行」的直接原因。
            //
            // 修正：激奏 / 结晶时允许**改写**（不只是补空）playIdx 条目的 cardId，并把
            // 它提到 knownList 首位（接收端只认 list[0]）。其它打出类型保持原样，绝不
            // 回退融合那套「揭示停在变身前身份」的行为。
            //
            // 触发条件取两者之一：
            //   ① keyAction 里有 Accelerated / Crystallize（与接收端判据逐字一致）；
            //   ② 本条消息带一条指向 playIdx 的 metamorphose 寄存器——服务端
            //      InsertionTransformData 只在 transformBeforeCardId != playCardObj.CardId
            //      时才插它，并显式排除融合（!receiveData.IsFusion）。所以它本身就是
            //      「打出后身份变了」的权威信号，不依赖 keyAction 是否完整送达。
            bool accelerated = IsAcceleratedPlay(message, playIndex);

            for (int i = 0; i < knownList.Count; i++)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null ||
                    !BattleMessageSemantics.TryGetInt(entry["idx"], out int index) || index != playIndex)
                {
                    continue;
                }

                bool hasIdentity = BattleMessageSemantics.TryGetInt(entry["cardId"], out int existing) && existing > 0;
                if (hasIdentity && !accelerated)
                    continue;

                if (!identities.TryResolve(sourceIsHost, index, out int cardId) || cardId <= 0)
                    return 0;

                if (hasIdentity && cardId == existing)
                    return 0;

                entry["cardId"] = cardId;
                entry["is_open"] = 1;

                if (accelerated && i != 0)
                {
                    knownList.RemoveAt(i);
                    knownList.Insert(0, entry);
                }

                Plugin.Logger.LogInfo(
                    accelerated
                        ? "[HiddenCardReveal] 激奏/结晶打出：knownList 打出卡改写为变形后卡号 " +
                          $"idx {index} => {cardId}（原 {(hasIdentity ? existing.ToString() : "无")}）" +
                          $"来自 {(sourceIsHost ? "host" : "guest")}"
                        : "[HiddenCardReveal] 打出卡身份由同消息变身确立，占位符已升级为明牌：" +
                          $"idx {index} => {cardId} 来自 {(sourceIsHost ? "host" : "guest")}");
                return 1;
            }
            return 0;
        }

        /// <summary>
        /// 「本条消息是激奏/结晶打出」的**统一判据**，与 <see cref="UpgradeResolvedPlay"/>
        /// 的触发条件逐字一致：keyAction 里有 Accelerated/Crystallize，**或** 带一条指向
        /// playIdx 的 metamorphose 寄存器。
        ///
        /// ⚠️ 2026-10-10 实测（激奏不同步）：揭示侧用了这个 OR 判据、而费用侧
        /// （<c>HiddenAlterBridge.ResolveAcceleratedPlayIndex</c>）**只查 keyAction**。
        /// 于是出现不对称——「揭示按激奏把打出卡改写为变形后卡号」但「cost 仍被投影」。
        /// 接收端 `MakeReceiveCardDataList` 会把 knownList[0].CardId 换回
        /// transformBeforeCardId（原卡）重建，而 `OperateReceiveChecker` 的费用闸门
        /// （`CheckConditionFixedUseCost` / `CalcFixedUseCost >= Cost`）要求**原卡费用
        /// 大于激奏费用**；被投影的 cost 把费用压到激奏费用 → `IsFixedUseEnable` 的
        /// `_fixedUsePP < Cost` 不成立 → 整条打出被拒 → 双方失步。
        /// 费用侧必须与揭示侧**共用**本判据，才能保证两者同进同退。
        /// keyAction 子判据本身在 <see cref="BattleMessageSemantics"/>（唯一来源）。
        /// </summary>
        internal static bool IsAcceleratedPlay(JObject message, int playIndex)
        {
            if (message == null)
                return false;
            return BattleMessageSemantics.IsAcceleratedOrCrystallizePlay(message) ||
                HasPlayTransformRegister(message, playIndex);
        }

        /// <summary>
        /// 本条消息是否带一条指向 playIdx 的 <c>metamorphose</c> 寄存器。
        ///
        /// 官方服务端 <c>SendCardDataMaker.InsertionTransformData</c> 只在
        /// <c>transformBeforeCardId != playCardObj.CardId</c> 时插这条寄存器，并显式
        /// 排除融合（<c>!receiveData.IsFusion</c>）。所以它出现即代表「这张打出的牌
        /// 变形后的身份与打出前不同」——接收端要的正是变形后的卡号。融合必须排除，
        /// 否则会破坏「融合揭示停在变身前身份」的既有行为。
        /// </summary>
        internal static bool HasPlayTransformRegister(JObject message, int playIndex)
        {
            if (BattleMessageSemantics.TryGetInt(message["type"], out int actionType) &&
                actionType == (int)NetworkBattleDefine.PlayActionType.FUSION)
            {
                return false;
            }

            JArray orderList = message["orderList"] as JArray;
            for (int i = 0; orderList != null && i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject metamorphose = order == null ? null : order["metamorphose"] as JObject;
                if (metamorphose == null || !BattleMessageSemantics.IsSenderOwned(metamorphose))
                    continue;

                foreach (int index in BattleMessageSemantics.EnumerateIndexes(metamorphose))
                {
                    if (index == playIndex)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 融合素材索引有两个来源，都要看：
        ///
        /// ① <c>orderList[].fusion.ingredients</c> —— <c>RegisterFusion.MakeSendData</c>
        ///    把素材索引写在 <c>ingredients</c>（`_cardList.Select(m =&gt; m.Index)`），
        ///    而它继承的 <c>IndexList</c> 里只有**融合本体卡**。寄存器名 <c>fusion</c>
        ///    本身就是「这是融合」的权威标记，不需要 type 守卫。
        ///
        /// ② 顶层 <c>targetList</c> —— 接收端 <c>FusionMove()</c> 从 oppoTargetList 解析
        ///    素材，所以素材通常也在这里；但它同时被普通目标选择使用，必须靠
        ///    <c>type == FUSION</c> 区分。
        ///
        /// 2026-10-09 普查发现：以前只看 ②。一旦某张卡的融合不把素材放进
        /// targetList，素材身份就完全披露不出去。瑟霏（127341010）的融合素材是
        /// 「自己手牌中的其他从者，最多 8 张」（`target=hand_other_self&amp;select_count=8`），
        /// 正属于这一类。
        /// </summary>
        private static IEnumerable<int> EnumerateFusionMaterialIndexes(JObject message)
        {
            JArray orderList = message["orderList"] as JArray;
            for (int i = 0; orderList != null && i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject fusion = order == null ? null : order["fusion"] as JObject;
                if (fusion == null || !BattleMessageSemantics.IsSenderOwned(fusion))
                    continue;

                foreach (int index in BattleMessageSemantics.EnumerateIndexToken(fusion["ingredients"]))
                    yield return index;
            }

            if (!BattleMessageSemantics.TryGetInt(message["type"], out int actionType) ||
                actionType != (int)NetworkBattleDefine.PlayActionType.FUSION)
            {
                yield break;
            }

            JArray targets = message["targetList"] as JArray;
            if (targets == null)
                yield break;

            for (int i = 0; i < targets.Count; i++)
            {
                JObject target = targets[i] as JObject;
                // 不按 isSelf 过滤：素材身份必须尽量披露（见 Inject 内注释）。
                if (target == null)
                    continue;

                if (BattleMessageSemantics.TryGetInt(target["targetIdx"], out int index) && index > 0)
                    yield return index;
            }
        }

        private static void LearnDeclaredIdentities(
            JObject message,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            JArray unapprovedList = message["uList"] as JArray;
            for (int i = 0; unapprovedList != null && i < unapprovedList.Count; i++)
            {
                JObject entry = unapprovedList[i] as JObject;
                if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry) ||
                    !BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) || cardId <= 0)
                {
                    continue;
                }

                // MakeUList merges moves that share an identity, so one entry
                // can list several indexes of the same card.
                foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                    identities.Learn(sourceIsHost, index, cardId);
            }

            LearnAddedIdentities(message, sourceIsHost, identities);
            LearnValidatedIdentities(message, sourceIsHost, identities);
        }

        /// <summary>
        /// 手牌公开类效果（IsOpenMyHandSkill → AddValidateOpponentHandCard →
        /// SetCardIdValidateData）不走 openMyCards，而是把整手牌的基础卡 id
        /// 放进 validate 寄存器的 includeList——这是那族效果唯一的身份通道，
        /// 不学它接收方全程占位符。
        ///
        /// 两个保守约束：
        /// ①只认「单索引 + 单 id」的 validate（SetCardIdValidateData 的形状）。
        ///   多 id 的 includeList 是过滤条件定义（SkillTargetDeckFilter），
        ///   学进来会把过滤候选误当身份；
        /// ②只填登记表还没有身份的索引。已知索引可能是变身后的当前形态，
        ///   includeList 的 baseCardId 会把它拉回变身前——宁可不学不能回退。
        /// </summary>
        private static void LearnValidatedIdentities(
            JObject message,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                return;

            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject validate = order == null ? null : order["validate"] as JObject;
                if (validate == null || !BattleMessageSemantics.IsSenderOwned(validate))
                    continue;

                List<int> indexes = new List<int>(
                    BattleMessageSemantics.EnumerateIndexToken(validate["idx"] ?? validate["idxList"]));
                List<int> ids = new List<int>(
                    BattleMessageSemantics.EnumerateIndexToken(validate["includeList"]));
                if (indexes.Count != 1 || ids.Count != 1)
                    continue;

                int index = indexes[0];
                if (identities.TryResolve(sourceIsHost, index, out int _))
                    continue;
                identities.Learn(sourceIsHost, index, ids[0]);
                Plugin.Logger.LogInfo(
                    $"[HiddenCardReveal] validate 披露新身份：{(sourceIsHost ? "host" : "guest")} " +
                    $"索引 {index} => {ids[0]}（手牌公开族）");
            }
        }

        /// <summary>
        /// Records cards created after the initial deck was dealt. RegisterToken
        /// sends card.cardId directly; RegisterChoiceAdd sends its candidates
        /// while keyAction.selectCard carries the chosen identity. The latter is
        /// the same result the stock receiver uses to recreate a choice token.
        /// </summary>
        private static void LearnAddedIdentities(
            JObject message,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                return;

            List<int> selectedChoiceIds = CollectSelectedChoiceIds(message);
            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject add = order == null ? null : order["add"] as JObject;
                JObject card = add == null ? null : add["card"] as JObject;
                if (add == null || card == null || !BattleMessageSemantics.IsSenderOwned(add))
                    continue;

                var indexes = new List<int>(BattleMessageSemantics.EnumerateIndexes(add));
                if (indexes.Count == 0)
                    continue;

                if (BattleMessageSemantics.TryGetInt(card["cardId"], out int cardId) && cardId > 0)
                {
                    for (int j = 0; j < indexes.Count; j++)
                        identities.Learn(sourceIsHost, indexes[j], cardId);
                    continue;
                }

                // RegisterCopyToken（复制寄存器）不携带 cardId，只带被复制卡的
                // 索引 baseIdx。被复制的是暗置卡（对手手牌/卡组里的牌）时，接收
                // 方对那个索引只有占位符视图、无法推导复制出的牌是什么——这是
                // "复制对手手牌"类效果的失步地雷。服务端知道源卡身份，在这里
                // 把它学到副本索引上。baseIdx 为分组字符串（PrivateGroupIndexMsg）
                // 时 TryGetInt 会拒绝、自然跳过。
                if (BattleMessageSemantics.TryGetInt(card["baseIdx"], out int copySourceIndex) &&
                    copySourceIndex > 0 &&
                    identities.TryResolve(sourceIsHost, copySourceIndex, out int copiedId) &&
                    copiedId > 0)
                {
                    for (int j = 0; j < indexes.Count; j++)
                        identities.Learn(sourceIsHost, indexes[j], copiedId);
                    continue;
                }

                var candidates = new HashSet<int>(BattleMessageSemantics.EnumerateIndexToken(card["candidates"]));
                if (candidates.Count == 0)
                    continue;

                if (candidates.Count == 1)
                {
                    int onlyCandidate = 0;
                    foreach (int candidate in candidates)
                        onlyCandidate = candidate;
                    for (int j = 0; j < indexes.Count; j++)
                        identities.Learn(sourceIsHost, indexes[j], onlyCandidate);
                    continue;
                }

                var selectedForAdd = new List<int>();
                for (int j = 0; j < selectedChoiceIds.Count; j++)
                {
                    int selected = selectedChoiceIds[j];
                    if (candidates.Contains(selected))
                        selectedForAdd.Add(selected);
                }

                // One selected card may be created repeatedly. Multiple
                // selected cards are safe only when their count matches the
                // emitted indexes; otherwise leave the identity unresolved.
                if (selectedForAdd.Count == 1)
                {
                    for (int j = 0; j < indexes.Count; j++)
                        identities.Learn(sourceIsHost, indexes[j], selectedForAdd[0]);
                }
                else if (selectedForAdd.Count == indexes.Count)
                {
                    for (int j = 0; j < indexes.Count; j++)
                        identities.Learn(sourceIsHost, indexes[j], selectedForAdd[j]);
                }
            }
        }

        private static List<int> CollectSelectedChoiceIds(JObject message)
        {
            var result = new List<int>();
            JArray actions = message["keyAction"] as JArray;
            for (int i = 0; actions != null && i < actions.Count; i++)
            {
                JObject action = actions[i] as JObject;
                JToken selection = action == null ? null : action["selectCard"];
                JObject requestSelection = selection as JObject;
                if (requestSelection != null)
                    selection = requestSelection["cardId"];

                foreach (int cardId in BattleMessageSemantics.EnumerateIndexToken(selection))
                    result.Add(cardId);
            }
            return result;
        }

        /// <summary>
        /// Yields <c>(index, fromPlace)</c> for every uList move out of a hidden
        /// zone into a revealed one.
        ///
        /// <c>fromPlace</c> 是**发送端自己引擎**写下的来源区
        /// （<c>AddRegisterMoveCard(card, GetCardPlaceState(自己, index), to, skill)</c>
        /// 的第二个参数），也就是官方服务端在 knownList 里替客户端补的那个
        /// <c>from</c>。它必须原样带进注入条目：
        ///
        /// 接收端 <c>NetworkBattleReceiver.MakeReceiveCardData</c>(154974/154978)
        /// 对**没有** <c>from</c> 的条目会自己猜 ——
        ///   <c>fromState = GetCardPlaceState(mgr.GetBattlePlayer(cardDataModel.isOpponent), Index)</c>
        /// 而 <c>isOpponent = (isSelf != 1)</c>、中继又把 <c>isSelf</c> 翻成 0，
        /// 于是那个 <c>GetBattlePlayer(isOpponent)</c> 拿到的根本不是这张牌所属的一方
        /// ⇒ 猜出来的区域基本是随机的。MirrorGuard 之类的纠偏再把猜测当「发送端声明」，
        /// 就会把一张手牌搬进牌堆，整条动作被打断（2026-10-16 房间 259641 实测：
        /// 葬送目标 idx=17 声明 from=牌堆、镜像却在手牌，被搬走 ⇒ HandCardToField 抛
        /// 「Target card was not found in hand cards」⇒ 对手侧葬送不生效）。
        /// </summary>
        private static IEnumerable<KeyValuePair<int, int>> EnumerateHiddenMoveIndexes(JObject message)
        {
            JArray unapprovedList = message["uList"] as JArray;
            if (unapprovedList == null)
                yield break;

            for (int i = 0; i < unapprovedList.Count; i++)
            {
                JObject entry = unapprovedList[i] as JObject;
                if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry) || !IsHiddenReveal(entry))
                    continue;
                if (!BattleMessageSemantics.TryGetInt(entry["from"], out int fromPlace))
                    continue;
                foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                    yield return new KeyValuePair<int, int>(index, fromPlace);
            }
        }

        private static bool IsHiddenReveal(JObject entry)
        {
            if (!BattleMessageSemantics.TryGetInt(entry["from"], out int fromPlace) ||
                !HiddenSourcePlaces.Contains(fromPlace))
            {
                return false;
            }

            JToken destination = entry["to"];
            if (destination is JArray destinations)
            {
                for (int i = 0; i < destinations.Count; i++)
                {
                    if (BattleMessageSemantics.TryGetInt(destinations[i], out int place) &&
                        RevealedTargetPlaces.Contains(place))
                    {
                        return true;
                    }
                }
                return false;
            }

            return BattleMessageSemantics.TryGetInt(destination, out int toPlace) &&
                RevealedTargetPlaces.Contains(toPlace);
        }

        /// <summary>
        /// Yields indexes explicitly marked public by RegisterStateChangeCard.
        /// Its is_open value is a list of positions into the move's idx array,
        /// not a list of card indexes. Ordinary hidden draws have no is_open
        /// field and therefore remain hidden.
        /// </summary>
        private static IEnumerable<int> EnumerateOpenMoveIndexes(JObject message)
        {
            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                yield break;

            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                if (order == null)
                    continue;

                JObject move = order["move"] as JObject;
                if (move == null || !BattleMessageSemantics.IsSenderOwned(move))
                    continue;

                JToken openToken = move["is_open"];
                JArray indexes = move["idx"] as JArray;
                if (indexes == null)
                    indexes = move["idxList"] as JArray;
                JArray openPositions = openToken as JArray;
                if (indexes == null || openPositions == null)
                    continue;

                for (int j = 0; j < openPositions.Count; j++)
                {
                    if (!BattleMessageSemantics.TryGetInt(openPositions[j], out int position) ||
                        position < 0 || position >= indexes.Count)
                    {
                        continue;
                    }

                    if (BattleMessageSemantics.TryGetInt(indexes[position], out int index) && index > 0)
                        yield return index;
                }
            }
        }

        /// <summary>
        /// Yields the indexes the sender declared public through an orderList
        /// reveal register.
        ///
        /// orderList is a send-only channel: SendCardDataMaker writes it and no
        /// client code reads it back, so the official server was the party that
        /// translated these registers into the receiver's fields. A card opened
        /// in place never appears in uList - it does not change zone - which is
        /// why the move rule above cannot see it.
        /// </summary>
        private static IEnumerable<int> EnumerateDeclaredOpenIndexes(JObject message)
        {
            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                yield break;

            for (int i = 0; i < orderList.Count; i++)
            {
                // OrderListCreate emits one register per entry, keyed by
                // RegisterActionBase.GetUriMsg().
                JObject order = orderList[i] as JObject;
                if (order == null)
                    continue;

                foreach (JProperty register in order.Properties())
                {
                    if (!RevealRegisters.Contains(register.Name))
                        continue;
                    // RegisterOpenMyCards strips isSelf and carries no cardId,
                    // so the index list is the whole payload.
                    JObject payload = register.Value as JObject;
                    if (payload == null)
                        continue;
                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(payload))
                        yield return index;
                }
            }
        }

        /// <summary>
        /// Yields the indexes the sender buried (埋葬 / burial rite).
        ///
        /// 载荷形状由 <c>SendKeyActionDataManager.MakeSendData</c> 写出：
        ///   keyAction[i] = { type: KeyActionType.BurialRate(6),
        ///                    selectCard: { cardIdx: [indexes], open: 1 } }
        /// 接收端 <c>NetworkBattleReceiver</c> 把它读进 <c>receiveData.burialRateList</c>；
        /// 中继侧 <see cref="KeyActionBridge.NormalizeForReceiver"/> 会把它摊平成
        /// <c>keyAction[i].cardIdx</c>（去掉 selectCard），所以两种形状都认。
        ///
        /// 为什么必须单独处理：埋葬走的是**牌堆自召唤**
        /// （<c>Skill_summon_card.IsDeckSelfSummon</c>），而发送端的
        /// <c>Event_SetupPlayerUnapprovedAddEvent</c> 对牌堆自召唤**直接 return、
        /// 不写 uList**，所以 <see cref="EnumerateHiddenMoveIndexes"/> 永远看不到它。
        /// 官方服务端会把身份补进 knownList —— mod 必须自己补，否则接收端只拿到
        /// DUMMY_CARD_ID（100011010）。
        /// </summary>
        private static IEnumerable<int> EnumerateBurialRiteIndexes(JObject message)
        {
            JArray keyActions = message["keyAction"] as JArray;
            if (keyActions == null)
                yield break;

            for (int i = 0; i < keyActions.Count; i++)
            {
                JObject action = keyActions[i] as JObject;
                if (action == null)
                    continue;

                // 与 BattleMessageSemantics.IsAcceleratedOrCrystallizePlay 同款判据：
                // 线上 type 是**数字**（Enum.Parse/TryParse 两者都吃）。
                string type = action["type"]?.ToString();
                if (string.IsNullOrEmpty(type) ||
                    !Enum.TryParse(type, out SendKeyActionDataManager.KeyActionType keyActionType) ||
                    keyActionType != SendKeyActionDataManager.KeyActionType.BurialRate)
                {
                    continue;
                }

                // 形状一（中继摊平后）：keyAction[].cardIdx
                JToken indexes = action["cardIdx"];
                // 形状二（发送端原始）：keyAction[].selectCard.cardIdx
                if (indexes == null && action["selectCard"] is JObject selection)
                    indexes = selection["cardIdx"];

                bool emitted = false;
                foreach (int index in BattleMessageSemantics.EnumerateIndexToken(indexes))
                {
                    if (index > 0)
                    {
                        emitted = true;
                        yield return index;
                    }
                }

                if (!emitted)
                {
                    // 声明了 BurialRate 却一个索引都抽不出来：报文形状变了（或被写成非数字）。
                    // 接收端不会因此报错，只会「这次葬送目标身份没披露」，所以必须显式打出来。
                    Plugin.Logger.LogWarning(
                        "[HiddenCardReveal] 收到 BurialRate keyAction 但未解析出任何被葬送的索引" +
                        $"（索引形状={(indexes == null ? "null" : indexes.Type.ToString())}）——" +
                        "葬送目标身份将无从披露。");
                }
            }
        }

        private static void CollectSenderIndexes(JArray knownList, HashSet<int> target)
        {
            if (knownList == null)
                return;

            for (int i = 0; i < knownList.Count; i++)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry))
                    continue;
                foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                    target.Add(index);
            }
        }

        // 2026-10-09 寄存器普查新增：orderList 里这几个寄存器按「索引」操作隐藏区
        // 的牌，但载荷里不带身份——RegisterExtract 只写 idxList + param，RegisterScan
        // 只写 idxList，接收端拿不到卡号。
        //
        // 判断：scan 是私下检视牌堆，本就不该向对手披露内容；extract 的去向取决于
        // 具体效果——若提取结果进入公开区（战场/墓地/放逐），接收端就会把一张身份
        // 未知的 dummy 搬过去，表现为失步。这里**不擅自注入身份**（那会泄露对手本
        // 不该看到的手牌），只把「无法解释的索引」记下来，让下次实测能直接定位到
        // 具体是哪张牌、哪个寄存器。
        private static readonly string[] UnbridgedHiddenRegisters = { "extract", "scan" };

        private static void WarnUnbridgedHiddenRegisters(
            JObject message,
            string uri,
            bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            JArray orderList = message["orderList"] as JArray;
            if (orderList == null)
                return;

            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                if (order == null)
                    continue;

                foreach (JProperty register in order.Properties())
                {
                    if (Array.IndexOf(UnbridgedHiddenRegisters, register.Name) < 0)
                        continue;

                    JObject payload = register.Value as JObject;
                    if (payload == null)
                        continue;

                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(payload))
                    {
                        // 身份已知的索引接收端能自己还原，不必打扰。
                        if (identities.TryResolve(sourceIsHost, index, out int _))
                            continue;

                        Plugin.Logger.LogWarning(
                            $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                            $"寄存器 '{register.Name}' 触及身份未披露的索引 {index} — " +
                            "该寄存器载荷里没有 cardId，接收端只能看到占位符。" +
                            "若这张牌随后进入战场/墓地/放逐，预计失步。" +
                            "请把这一行连同对方的 [HiddenDiag] receive 行一起上报。");
                    }
                }
            }
        }

        /// <summary>
        /// 剔除**过期的暗置区域声明**。
        ///
        /// 事故背景（2026-10-17，房间 827154，房主侧崩溃）：
        /// 一条 knownList 里会出现 `23:0(Deck→)` 这种条目 —— 身份未披露（cardId=0）、
        /// 只声明了来源区（from=Deck）、**没有目标区（无 to）**。它本质是「这张暗置牌
        /// 曾经在牌堆」的快照，会被多条消息反复带上。
        ///
        /// 接收端照做一次，就把这张牌再放进一个区；而它本地**同索引的那张卡还在原来的
        /// 区里没被清走** ⇒ 同一玩家的同一索引同时存在两份 ⇒ 原生
        /// <c>NetworkBattleGenericTool.GetCardPlaceState</c>(Assembly-CSharp:150090)
        /// 的 <c>HandCardList.SingleOrDefault</c> / <c>DeckCardList.SingleOrDefault</c>
        /// 抛 <c>Sequence contains more than one matching element</c> ⇒ 整条
        /// <c>OperateMgr.PlayCard</c> 中断 ⇒ 这一手被整条跳过 ⇒ 少召唤一个随从 ⇒
        /// [Consistency] 失步 ⇒ 回合开始超时判负。
        ///
        /// 判据（只对最容易造成误判的那一种条目动手，其余一律不动）：
        ///   ① 身份未披露（cardId 缺失或 &lt;= 0）—— 已披露的条目是权威揭示，不能碰；
        ///   ② 没有 <c>to</c> —— 有目标区的是真·移动指令，不能碰；
        ///   ③ 服务端权威区域账本已记录该索引的当前区域，且 <c>from</c> 与它不符
        ///      ⇒ 这是一条过期快照（卡早就从那个区走了）。
        /// 三条全中才剔除。与账本一致、或账本还不知道这个索引时，一律原样放行。
        /// </summary>
        /// <returns>剔除的条目数。</returns>
        private static int _staleZoneLogs;
        private const int MaxStaleZoneLogs = 40;

        /// <summary>
        /// 为「对端从未被告知过、但这一手要打出」的卡补一条诞生声明。
        ///
        /// 这是服务端**独有**的职责：卡宇宙里有哪些卡，只有服务器同时掌握
        /// （它在发牌时发放了整副牌，并在之后观察每一次生成 / 检索 / 变身），
        /// 而接收端只能靠报文里出现过的索引去建卡。
        ///
        /// 原生的漏洞在于：<c>knownList</c> 只能替换接收端**已有**的卡
        /// （<c>ReplaceReceivedCards</c> 按索引找卡对象，找不到就返回 null），
        /// 它**没有创建卡的能力**。而一张对局中生成的卡（索引大于卡组上界，
        /// 例如 token / 检索产物 / 变身产物），如果它的诞生从来没有被任何报文
        /// 声明过，对端本地就根本没有这张卡 —— 等到它被打出时：
        ///
        ///   [HiddenDiag] ReplaceCard idx=50 … 返回 null，战场上也没有该索引
        ///   [HiddenDiag] IsOperateReceive result=False, … place=None, costGate=cardNull
        ///
        /// <c>OperateReceiveChecker.IsOperateReceive</c>(158118) 取不到卡对象即 return
        /// false，整条动作被静默丢弃；从此一端执行、另一端不执行，永久不对称
        /// （2026-10-17 房间 876144：idx=43/45/48/50 全部 > 卡组上界 40，
        /// 该端自那一刻起再没消费过任何对手动作）。
        ///
        /// 修法就是补上「这张卡存在」这一条事实：往 <c>uList</c> 追加一条暗置的
        /// 「从牌堆到手牌」声明。uList 是原生的「卡移动 / 卡生成」通道，接收端会
        /// 为其中的新索引建 dummy 卡 —— 这正是官方服务器揭示隐藏卡时做的事。
        /// 补的是**存在性**，不是身份（cardId=0，仍是暗置），所以既不泄露隐藏信息，
        /// 也不改变任何卡牌交互。
        /// </summary>
        internal static int DeclareMissingPlayCard(
            JObject message, string uri, bool sourceIsHost, CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;
            if (!string.Equals(uri, "PlayActions", StringComparison.Ordinal))
                return 0;
            if (!BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) ||
                playIndex <= 0)
            {
                return 0;
            }

            // 已经声明过 = 对端本地有这张卡，不要重复建（重复会触发原生
            // SingleOrDefault 的「同索引多份」异常）。
            if (identities.IsDeclaredIndex(sourceIsHost, playIndex))
                return 0;

            JArray uList = message["uList"] as JArray;
            if (uList == null)
            {
                uList = new JArray();
                // 追加到末尾即可：EnsureKnownListBeforeUList 随后会把 knownList
                // 挪回 uList 之前（激奏 / 结晶契约是一次性锁，顺序不能错）。
                message["uList"] = uList;
            }

            JObject birth = new JObject();
            birth["idx"] = playIndex;
            birth["cardId"] = 0;               // 暗置：只声明存在，不泄露身份
            birth["isSelf"] = 1;               // 属于发送方本人
            birth["from"] = (int)NetworkBattleDefine.NetworkCardPlaceState.Deck;
            birth["to"] = (int)NetworkBattleDefine.NetworkCardPlaceState.Hand;
            uList.Add(birth);

            // 这是**兜底成功**，不是故障：对局中生成的卡（token / 复制 / 变身产物）
            // 本来就不会出现在开局下发的卡组里，接收端必须先收到一条诞生声明才能建卡。
            // 补上了动作就能正常回放，所以打 Info 而不是 Warning —— 否则每局刷十几条
            // 会让真正的异常被淹掉（同 [RoomPresence] 的处理）。
            Plugin.Logger.LogInfo(
                $"[HiddenCardReveal] 补诞生声明 {uri} {(sourceIsHost ? "host" : "guest")} " +
                $"playIdx={playIndex}（对局中生成，先建卡后回放）");

            return 1;
        }

        /// <summary>
        /// 为「目标」补存在性声明 —— 与 <see cref="DeclareMissingPlayCard"/> 同源，
        /// 只是对象从「打出的卡」换成「这一手选中的目标」。
        ///
        /// PLAY_HAND_SELECT 的接收端校验 <c>IsSelectSkillCheck</c>(158184) 会拿
        /// <c>OpponentTargetDataList</c> 里的目标去比对自己算出的可选目标集合；
        /// 目标索引在接收端**解析不出卡对象**时 <c>Contains</c> 恒 false，整条动作
        /// 一样被静默丢弃。所以「目标存在」这条事实同样必须由服务端保证。
        ///
        /// 只处理 <c>isSelf==1</c>（目标属于**发送方**）的条目：目标是接收端自己的卡时，
        /// 它自己手里有真卡，服务端插手反而会重复建卡。
        /// </summary>
        internal static int DeclareMissingTargetCards(
            JObject message, string uri, bool sourceIsHost, CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;
            if (!string.Equals(uri, "PlayActions", StringComparison.Ordinal))
                return 0;

            JArray targets = message["targetList"] as JArray ?? message["oppoTargetList"] as JArray;
            if (targets == null)
                return 0;

            int declared = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                JObject target = targets[i] as JObject;
                if (target == null)
                    continue;
                if (!BattleMessageSemantics.TryGetInt(target["targetIdx"], out int index) ||
                    index <= 0)
                {
                    continue;
                }

                // isSelf 缺失时按 1（属于发送方）处理，与原生 TargetData 的默认值一致。
                bool self = !BattleMessageSemantics.TryGetInt(target["isSelf"], out int isSelf) ||
                            isSelf != 0;
                if (!self)
                    continue;

                if (identities.IsDeclaredIndex(sourceIsHost, index))
                    continue;

                JArray uList = message["uList"] as JArray;
                if (uList == null)
                {
                    uList = new JArray();
                    message["uList"] = uList;
                }

                // 目标卡所在区域优先取权威账本；账本不知道时按手牌（打出卡选目标的
                // 常见情形）——至少让这张卡先存在，接收端随后会按揭示纠正。
                int destination = (int)NetworkBattleDefine.NetworkCardPlaceState.Hand;
                if (identities.TryGetZone(sourceIsHost, index, out var zone))
                    destination = (int)zone;

                JObject birth = new JObject();
                birth["idx"] = index;
                birth["cardId"] = 0;
                birth["isSelf"] = 1;
                birth["from"] = (int)NetworkBattleDefine.NetworkCardPlaceState.Deck;
                birth["to"] = destination;
                uList.Add(birth);
                declared++;

                // 同 DeclareMissingPlayCard：兜底成功，打 Info。
                Plugin.Logger.LogInfo(
                    $"[HiddenCardReveal] 补目标存在声明 {uri} {(sourceIsHost ? "host" : "guest")} " +
                    $"idx={index} to={destination}（否则 PLAY_HAND_SELECT 解析不到目标）");
            }
            return declared;
        }

        /// <summary>
        /// 结晶（Crystallize）打出的**变形产物**留在战场上，但协议里它是「同一张牌
        /// 就地变形」——发送端自己会执行，接收端却没有任何声明告诉它「这张牌变形后
        /// 进了战场」。
        ///
        /// 实测（2026-10-17 房间 465274）：guest 打出结晶 idx=26 → 变形为 800743071，
        /// 报文里 <c>unapproved=[]</c>（产物零声明），于是 host 端的 guest 战场始终
        /// 缺这张卡，<c>[Arbiter]</c> 抓到「host 眼中 guest 战场为空 vs guest 自己
        /// 战场有 800743071」。
        ///
        /// 服务器这里恰好握有**全部**事实：<c>playIdx</c>（哪张牌）、
        /// <c>mutationAfterCardId</c>（变成什么）、结晶的语义（产物留在战场）。
        /// 于是它补的这一条不是猜测，而是**把发送端已经发生的事翻译成接收端能
        /// 执行的声明**——这正是官方服务器补 knownList 时做的事。
        ///
        /// 只补一次（<c>IsDeclaredOnField</c>）：重复声明会让接收端反复挪动同一张卡。
        /// 补的是**公开**的 cardId（结晶护符本来就是明牌），不泄露任何隐藏信息。
        /// </summary>
        internal static int DeclareTransformProduct(
            JObject message, string uri, bool sourceIsHost, CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;
            if (!string.Equals(uri, "PlayActions", StringComparison.Ordinal))
                return 0;
            if (!IsCrystallizePlay(message))
                return 0;
            if (!BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) ||
                playIndex <= 0)
            {
                return 0;
            }
            if (!BattleMessageSemantics.TryGetInt(message["mutationAfterCardId"], out int afterId) ||
                afterId <= 0)
            {
                return 0;
            }
            if (identities.IsDeclaredOnField(sourceIsHost, playIndex))
                return 0;

            JArray uList = message["uList"] as JArray;
            if (uList == null)
            {
                uList = new JArray();
                message["uList"] = uList;
            }

            JObject entry = new JObject();
            entry["idx"] = playIndex;
            entry["cardId"] = afterId;
            entry["isSelf"] = 1;
            entry["from"] = (int)NetworkBattleDefine.NetworkCardPlaceState.Hand;
            entry["to"] = (int)NetworkBattleDefine.NetworkCardPlaceState.Field;
            uList.Add(entry);
            identities.MarkDeclaredOnField(sourceIsHost, playIndex);

            // 同 DeclareMissingPlayCard：兜底成功，打 Info。
            Plugin.Logger.LogInfo(
                $"[HiddenCardReveal] 补结晶变形声明 {uri} {(sourceIsHost ? "host" : "guest")} " +
                $"idx={playIndex} → {afterId}（手牌 → 战场）");
            return 1;
        }

        private static bool IsCrystallizePlay(JObject message)
        {
            JArray actions = message?["keyAction"] as JArray;
            for (int i = 0; actions != null && i < actions.Count; i++)
            {
                JObject action = actions[i] as JObject;
                if (action == null)
                    continue;
                string type = action["type"]?.ToString();
                if (string.IsNullOrEmpty(type))
                    continue;
                if (Enum.TryParse(type, out SendKeyActionDataManager.KeyActionType keyActionType) &&
                    keyActionType == SendKeyActionDataManager.KeyActionType.Crystallize)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 把本条出站报文里出现过的所有索引登记为「已向对端声明过」。
        ///
        /// 出站 = 对端一定会看到，也就一定会为其中出现的索引建卡（暗置的建 dummy，
        /// 已揭示的建真卡）。因此出站后即可认为对端的卡宇宙里有了这些卡。
        /// </summary>
        internal static void MarkDeclaredIndexes(JObject message, bool sourceIsHost,
            CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return;

            // ⚠️ orderList 不在此列（2026-10-17 修正）。
            //
            // 「已声明」的唯一含义是**接收端从此知道这个索引上有一张卡**。而 orderList
            // 是纯上行通道（全库只有 NetworkBattleSenderDefine.SendCommonParameter.orderList，
            // 接收端从不解析它），里面装的是「这张卡的费用/法强/附着变了」这类**状态**，
            // 接收端一个字段都读不到 —— 它不会因为一条 cost 寄存器就凭空多出一张卡。
            //
            // 以前把 orderList 的索引也登记成「已声明」，后果是：**对局中生成**的卡
            // （索引 > 卡组张数）只要在暗置区被减一次费 / 加一次法强，就被判成
            // 「已声明」，于是它被打出时 DeclareMissingPlayCard 不再补诞生声明，
            // 接收端本地根本没有这个索引 ⇒ GetIndexToCardBase 返回 null ⇒
            // IsOperateReceive 判 `playCard null` ⇒ 整条动作静默丢弃。
            string[] collections = { "knownList", "uList", "targetList", "oppoTargetList" };
            for (int c = 0; c < collections.Length; c++)
            {
                JArray list = message[collections[c]] as JArray;
                if (list == null)
                    continue;

                // 目标列表用的是 targetIdx（不是 idx），且只对「属于发送方」的条目
                // 记账——目标是接收端自己的卡时，接收端本来就有真卡。
                bool isTargetList = collections[c] == "targetList" ||
                                    collections[c] == "oppoTargetList";
                for (int i = 0; i < list.Count; i++)
                {
                    JObject entry = list[i] as JObject;
                    if (entry == null)
                        continue;

                    if (isTargetList)
                    {
                        if (!BattleMessageSemantics.TryGetInt(entry["targetIdx"], out int targetIdx) ||
                            targetIdx <= 0)
                        {
                            continue;
                        }
                        bool self = !BattleMessageSemantics.TryGetInt(entry["isSelf"], out int isSelf) ||
                                    isSelf != 0;
                        if (self)
                            identities.MarkDeclaredIndex(sourceIsHost, targetIdx);
                        continue;
                    }

                    if (!BattleMessageSemantics.IsSenderOwned(entry))
                        continue;
                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                        identities.MarkDeclaredIndex(sourceIsHost, index);
                }
            }
        }

        internal static int DropStaleHiddenZoneClaims(
            JObject message, bool sourceIsHost, CardIdentityRegistry identities)
        {
            if (message == null || identities == null)
                return 0;

            JArray knownList = message["knownList"] as JArray;
            if (knownList == null)
                return 0;

            int dropped = 0;
            for (int i = knownList.Count - 1; i >= 0; i--)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry))
                    continue;

                // ① 只对身份未披露的暗置条目生效。
                if (BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) && cardId > 0)
                    continue;

                // ② 只对「没有目标区」的纯来源声明生效。
                if (entry["to"] != null)
                    continue;

                if (!BattleMessageSemantics.TryGetInt(entry["from"], out int from))
                    continue;

                foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                {
                    // ③ 权威账本必须知道这个索引现在在哪，且与声明不符才算过期。
                    if (!identities.TryGetZone(sourceIsHost, index, out var zone))
                        continue;
                    if ((int)zone == from)
                        continue;

                    knownList.RemoveAt(i);
                    dropped++;

                    if (_staleZoneLogs < MaxStaleZoneLogs)
                    {
                        _staleZoneLogs++;
                        Plugin.Logger.LogWarning(
                            $"[HiddenCardReveal] {MessageUri(message)} 来自 " +
                            $"{(sourceIsHost ? "host" : "guest")}：索引 {index} 的暗置区域声明已过期" +
                            $"（声明 from={from}，权威账本={(int)zone}）— 已剔除，避免接收端把同一张牌" +
                            "再放进一个区而在 GetCardPlaceState(:150090) 撞上「同索引多份」。");
                    }
                    break;
                }
            }
            return dropped;
        }

        private static string MessageUri(JObject message)
        {
            return message["uri"]?.ToString() ?? "<none>";
        }

        /// <summary>
        /// 身份占位符**只诊断、不删除**。
        ///
        /// 上一版把这类条目从 knownList 删掉，理由是「让接收端显式失败」：接收端
        /// <c>NetworkBattleData.ReplaceReceivedCards</c> 对 <c>CardId==0</c> 只调
        /// <c>SetPrivateCardSpellboost</c>，不创建卡，占位符会让附着技能 / 光环层 /
        /// 进场触发静默丢失，所以宁可让它炸出来。
        ///
        /// 2026-10-16 房间 774074 的双端实测证伪了这个前提。第 9 次葬送的目标
        /// （索引 55 = 900511021）是技能在两端**各自本地创建**的令牌卡：它不经 Deck
        /// 注册、也不进任何 knownList，服务端身份账本永远不会知道它。条目被删掉之后
        /// 接收端**照常正常结算** —— 客机的 <c>[ReplayGuard] 解析目标=1[55:900511021]</c>
        /// 与两端逐字一致的 <c>[SummonDiag] … isBurialRite=True, cards=[0:idx=55,…]</c>
        /// 都证明：接收端解析目标走的是按索引的**本地查找**
        /// （<c>GetPlayCard()</c> / <c>SearchForDummyCardInHandAndDeck</c>），
        /// 只要本地本来就有这个索引的卡，条目里有没有 cardId 都不影响结果。
        ///
        /// 而删条目是有代价的 —— 本文件 playIdx 注入处的注释已经写明：
        /// 「GetPlayCard() 按索引解析对手卡对象，删掉条目会丢掉整条动作」。
        /// 删条目能换来的唯一收益是「问题可见」，代价却可能是**把一条本来正确的
        /// 动作整条丢掉**，比保留占位符更糟。
        ///
        /// 所以这里降级为只读诊断：条目原样保留（原生兜底路径仍在），只把
        /// 「服务端没掌握这个索引的身份」这一事实记进 Warning 供复测对照。
        /// 会不会真的缺效果取决于接收端本地有没有这个索引的卡，那不是服务端
        /// 能判断的 —— 因此不再对玩家预言「将显式失败」。
        ///
        /// <c>is_open==0</c> 的匿名条目（纯 spellboost 跨边界传递）不在此列：
        /// 接收端按索引把它们写到既有的 dummy 卡上，那条路径本身是正确的。
        /// </summary>
        /// <returns>发现的占位符条目数（0 = 身份齐全或无需检查）。</returns>
        private static int _unresolvedIdentityLogs;
        private const int MaxUnresolvedIdentityLogs = 40;

        internal static int EnforceResolvedIdentities(
            JObject message, string uri, bool sourceIsHost)
        {
            if (message == null)
                return 0;

            JArray knownList = message["knownList"] as JArray;
            if (knownList == null)
                return 0;

            int playIndex = 0;
            BattleMessageSemantics.TryGetInt(message["playIdx"], out playIndex);

            int unresolved = 0;
            for (int i = 0; i < knownList.Count; i++)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry))
                    continue;

                // 已有真实身份的条目一律跳过——那才是「效果正常」的路径。
                if (BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) && cardId > 0)
                    continue;

                // 只看「声明公开」或「就是本条打出卡」的占位符。
                //
                // 注意 playIdx 未解析时 CreateKnownCard 收到的是 isOpen=false
                // （调用点传的是 playCardId > 0），所以光看 is_open 会漏掉最关键的
                // 打出卡占位符，必须再按 playIdx 字段本身判一次。
                bool isOpen = BattleMessageSemantics.TryGetInt(entry["is_open"], out int open) && open == 1;
                bool isPlay = false;
                var indexes = new List<int>();
                foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                {
                    indexes.Add(index);
                    if (playIndex > 0 && index == playIndex)
                        isPlay = true;
                }
                if (!isOpen && !isPlay)
                    continue;

                unresolved++;
                if (_unresolvedIdentityLogs >= MaxUnresolvedIdentityLogs)
                    continue;
                _unresolvedIdentityLogs++;

                Plugin.Logger.LogWarning(
                    $"[HiddenCardReveal] {uri} 来自 {(sourceIsHost ? "host" : "guest")}：" +
                    $"索引 {string.Join(",", indexes.ConvertAll(x => x.ToString()).ToArray())}" +
                    (isPlay ? "（本条打出卡）" : "（声明公开）") +
                    "身份未解析——条目**已保留**（不再删除）：接收端按索引本地解析，" +
                    "本地若已有该卡则完全正常（本地令牌卡 900xxx 系即属此类）；" +
                    "本地若没有，则走原生占位语义（该条效果缺失，但动作不会整条丢失）。");
            }
            return unresolved;
        }

        /// <summary>
        /// 给 knownList 里**已经存在**的条目补上缺失的 <c>from</c>（来源区声明）。
        ///
        /// 为什么必须补：接收端 <c>NetworkBattleReceiver.MakeReceiveCardData</c>
        /// (154974/154978) 在没有 <c>from</c> 时会自己猜：
        ///     fromState = GetCardPlaceState(mgr.GetBattlePlayer(cardDataModel.isOpponent), Index)
        /// 而 <c>isOpponent = (isSelf != 1)</c>、中继把视角翻转后 <c>isSelf</c> 恒为 0
        /// ⇒ <c>GetBattlePlayer</c> 拿到的是**本方**玩家对象，于是猜出来的是「本地这张
        /// 同索引的牌在哪」，与对方那张牌的实际区域毫无关系。任何以 <c>fromState</c> 为
        /// 依据的纠偏（<see cref="BattleReceiveMirrorGuard"/>）都会因此搬错区。
        ///
        /// 已有**显式** <c>from</c> 的条目一律不动 —— 那是发送端/登记表给出的权威声明。
        /// </summary>
        /// <param name="overwriteOtherZones">
        /// true = 该条目若已声明成**别的**来源区，就改写成 <paramref name="fromPlace"/>。
        /// 只有「来源区在原生语义里是唯一且确定」的调用点才该传 true（目前只有葬送目标：
        /// 它恒为手牌，见 <see cref="EnumerateBurialRiteIndexes"/> 调用点注释）。
        /// </param>
        /// <returns>
        /// 0 = knownList 里没有该索引的条目；
        /// 1 = 补上了缺失的 from；
        /// 2 = 该条目本来就有 from（且与 <paramref name="fromPlace"/> 一致，或未被允许改写）；
        /// 3 = 原有 from 与权威来源区不一致，已改写。
        /// </returns>
        private static int _burialDecisionLogs;
        private const int MaxBurialDecisionLogs = 40;

        /// <summary>
        /// 葬送决策留痕：这次葬送的目标索引、条目来源、身份解析结果。
        ///
        /// 为什么值得单独留痕：接收端**不读** `keyAction` 里的被葬送索引
        /// （`ReceiveData.burialRateList` 在 Assembly-CSharp 里只有「声明」与「赋值」两处，
        /// 从不被读），葬送目标完全由接收端本地的条件检查（`IsRightPrePlay` 数
        /// `SkillInfoHandCards` 里的 unit）+ 手牌推断决定。因此复测时必须能对照
        /// 「服务端声明了什么身份」与「接收端 `[SummonDiag] … isBurialRite=True, cards=[…]`
        /// 实际用了哪张卡」——这条日志就是前一半。
        /// 限量，避免刷屏。
        /// </summary>
        private static void LogBurialDecision(
            string uri,
            bool sourceIsHost,
            int index,
            int ensured,
            int cardId)
        {
            if (_burialDecisionLogs >= MaxBurialDecisionLogs)
                return;
            _burialDecisionLogs++;

            string origin;
            if (ensured == 1)
                origin = "原条目补 from=手牌";
            else if (ensured == 2)
                origin = "原条目已声明手牌";
            else if (ensured == 3)
                origin = "原条目来源区被改写为手牌";
            else
                origin = "服务端新建条目(from=手牌)";

            Plugin.Logger.LogInfo(
                $"[HiddenCardReveal] 葬送决策 #{_burialDecisionLogs}：{uri} 来自 " +
                $"{(sourceIsHost ? "host" : "guest")}，目标索引={index}，{origin}，" +
                $"解析身份={(cardId > 0 ? cardId.ToString() : "未解析(cardId=0)")}");
        }

        private static int EnsureKnownEntryFrom(
            JArray knownList,
            int index,
            int fromPlace,
            bool overwriteOtherZones = false)
        {
            if (knownList == null)
                return 0;

            for (int i = 0; i < knownList.Count; i++)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null)
                    continue;

                // 只认**单索引**条目（knownList 的规范形状）。idxList 形态留给 uList，
                // 避免把「一组牌」的来源区一刀切给组里某一张。
                if (!BattleMessageSemantics.TryGetInt(entry["idx"], out int entryIndex) ||
                    entryIndex != index)
                {
                    continue;
                }

                if (entry["from"] != null)
                {
                    if (!overwriteOtherZones ||
                        (BattleMessageSemantics.TryGetInt(entry["from"], out int existing) &&
                         existing == fromPlace))
                    {
                        return 2;
                    }

                    entry["from"] = fromPlace;
                    return 3;
                }

                entry["from"] = fromPlace;
                return 1;
            }
            return 0;
        }

        private static JObject CreateKnownCard(
            int index, int cardId, bool isOpen, int? fromPlace = null)
        {
            var result = new JObject
            {
                ["idx"] = index,
                ["isSelf"] = 1,
                ["is_open"] = isOpen ? 1 : 0
            };
            if (cardId > 0)
                result["cardId"] = cardId;
            // from 只在服务端确实知道时写：接收端会把消息里的 from 直接当成
            // fromState 用（NetworkBattleReceiver.MakeReceiveCardData），只有缺省时
            // 才自己去猜。写一个猜测值比不写更糟。
            if (fromPlace.HasValue)
                result["from"] = fromPlace.Value;
            return result;
        }
    }
}
