using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Wizard;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// Authoritative card index to cardId map for one battle session.
    ///
    /// The stock client only ever knows its own deck contents; the official
    /// relay owned both shuffles and was therefore the only party able to
    /// reveal a hidden card's identity to the opponent. This registry restores
    /// that authority: it is seeded from the shuffled decks the server itself
    /// dealt, and is consulted by <see cref="HiddenCardRevealer"/> when a card
    /// leaves a hidden zone.
    ///
    /// Index numbering follows the contract established by
    /// SocketIoServer.CreateDeckData: the card at array position i is sent to
    /// the client as idx = i + 1.
    ///
    /// Known coupling: BattlePlayerBase.AddToDeckCardIndexChange swaps card
    /// indexes when a card returns to the deck, which would invalidate this
    /// map. That path only runs once BattleMgr has an active XorShiftRandom,
    /// which is created from the idxChangeSeed / oppoIdxChangeSeed fields.
    /// The relay never sends those fields, so the mapping is stable. If they
    /// are ever added, this registry must mirror the same swap.
    /// </summary>
    internal sealed class CardIdentityRegistry
    {
        private readonly object _sync = new object();
        private readonly Dictionary<int, int> _hostCards = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestCards = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _hostBaseCosts = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestBaseCosts = new Dictionary<int, int>();
        private readonly Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> _hostZones =
            new Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState>();
        private readonly Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> _guestZones =
            new Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState>();
        private readonly Dictionary<int, CardParameter> _cardParameters =
            new Dictionary<int, CardParameter>();
        private readonly List<HandResidentCostRule> _handResidentCostRules =
            new List<HandResidentCostRule>();
        private readonly Dictionary<int, SpellboostCostRule> _spellboostCostRules =
            new Dictionary<int, SpellboostCostRule>();
        private readonly HashSet<int> _cardsWithoutSpellboostCostRule =
            new HashSet<int>();

        // 2026-10-17：索引复用标记。见 Learn / IsRecycled 注释 —— 被复用过的索引
        // 「现在是谁」是低置信的，揭示时降级为不注入 cardId，避免与接收端本地的
        // 同索引卡对象冲突而把整条动作静默丢弃。
        private readonly HashSet<int> _hostRecycled = new HashSet<int>();
        private readonly HashSet<int> _guestRecycled = new HashSet<int>();

        // 2026-10-17：卡「诞生声明」账本。见 IsDeclaredIndex 注释 —— 对局中生成的卡
        // （索引大于卡组上界）诞生时如果从未被服务端向对端声明过，对端本地就根本
        // 没有这张卡；等到它被打出来，knownList 只能替换「已存在」的卡、无法凭空
        // 创建，接收端于是判 IsOperateReceive=false 并把整条动作静默丢弃。
        private readonly HashSet<int> _hostDeclared = new HashSet<int>();
        private readonly HashSet<int> _guestDeclared = new HashSet<int>();

        // 结晶变形产物是否已向对端声明过「进战场」。见
        // HiddenCardRevealer.DeclareTransformProduct：只补一次，重复声明会让
        // 接收端把同一张卡反复挪动。
        private readonly HashSet<int> _hostDeclaredOnField = new HashSet<int>();
        private readonly HashSet<int> _guestDeclaredOnField = new HashSet<int>();
        private CardMaster _cardMaster;

        /// <summary>
        /// 该索引是否已向**对端**（接收方）声明过存在。
        ///
        /// 语义是「接收端的卡宇宙里有没有这张卡」，与「服务端知不知道它是谁」无关：
        /// 卡组索引在 <see cref="Seed"/> 时全部登记（发牌时双方各自建好了整副牌）；
        /// 之后每有一条出站报文提到某索引，就认为对端已经为它建过卡。
        ///
        /// 于是「不在集合里」= 这张卡是发送端本地生成的，而对端从没被告知过。
        /// </summary>
        internal bool IsDeclaredIndex(bool isHost, int index)
        {
            if (index <= 0)
                return true;
            lock (_sync)
            {
                return (isHost ? _hostDeclared : _guestDeclared).Contains(index);
            }
        }

        /// <summary>登记一个已向对端声明过的索引（幂等）。</summary>
        internal void MarkDeclaredIndex(bool isHost, int index)
        {
            if (index <= 0)
                return;
            lock (_sync)
            {
                (isHost ? _hostDeclared : _guestDeclared).Add(index);
            }
        }

        /// <summary>该索引的「进战场」是否已向对端声明过。</summary>
        internal bool IsDeclaredOnField(bool isHost, int index)
        {
            if (index <= 0)
                return true;
            lock (_sync)
            {
                return (isHost ? _hostDeclaredOnField : _guestDeclaredOnField).Contains(index);
            }
        }

        /// <summary>登记「已向对端声明过进战场」（幂等）。</summary>
        internal void MarkDeclaredOnField(bool isHost, int index)
        {
            if (index <= 0)
                return;
            lock (_sync)
            {
                (isHost ? _hostDeclaredOnField : _guestDeclaredOnField).Add(index);
            }
        }

        /// <summary>
        /// Sets the CardMaster reference used to lazily query base costs. Must
        /// be called from the main thread before battle messages arrive.
        /// </summary>
        public void SetCardMaster(CardMaster cardMaster)
        {
            lock (_sync)
            {
                _cardMaster = cardMaster;
                _hostBaseCosts.Clear();
                _guestBaseCosts.Clear();
                _cardParameters.Clear();
                _handResidentCostRules.Clear();
                _spellboostCostRules.Clear();
                _cardsWithoutSpellboostCostRule.Clear();

                if (_cardMaster != null)
                {
                    try
                    {
                        foreach (CardParameter parameter in _cardMaster.GetAllParameters())
                        {
                            if (parameter != null && parameter.CardId > 0)
                            {
                                _cardParameters[parameter.CardId] = parameter;
                                CompileHandResidentCostRules(parameter);
                            }
                        }
                    }
                    catch
                    {
                        _cardParameters.Clear();
                        _handResidentCostRules.Clear();
                    }
                }
            }
        }

        /// <summary>
        /// Records the shuffled deck the server dealt to one side. Replaces any
        /// previous content for that side.
        /// </summary>
        public void Seed(bool isHost, int[] shuffledCards)
        {
            lock (_sync)
            {
                Dictionary<int, int> target = isHost ? _hostCards : _guestCards;
                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;
                target.Clear();
                costs.Clear();
                (isHost ? _hostZones : _guestZones).Clear();
                // 新的一局、新的卡组：索引复用历史随之作废。
                (isHost ? _hostRecycled : _guestRecycled).Clear();
                HashSet<int> declared = isHost ? _hostDeclared : _guestDeclared;
                declared.Clear();
                (isHost ? _hostDeclaredOnField : _guestDeclaredOnField).Clear();
                if (shuffledCards == null)
                    return;
                for (int i = 0; i < shuffledCards.Length; i++)
                {
                    if (shuffledCards[i] > 0)
                    {
                        target[i + 1] = shuffledCards[i];
                        (isHost ? _hostZones : _guestZones)[i + 1] =
                            NetworkBattleDefine.NetworkCardPlaceState.Deck;
                        // 发牌时双方都按同一副牌建好了全部卡对象，等于已声明过。
                        declared.Add(i + 1);
                    }
                }
            }
        }

        /// <summary>
        /// 用「客户端真实牌堆」整段校正某一侧的索引 → 卡号绑定。
        ///
        /// 起因（2026-10-17 房间 393471 实测：「乐园的双翼」拉出哥布林）：
        /// 服务端开战时自己洗牌
        /// <c>Shuffle(deck, new Random(_battleSeed ^ 0x13579BDF))</c>，
        /// 而客户端拿到的是**另一个**种子（<c>idxChangeSeed</c>）并据此自己做确定性洗牌。
        /// 于是服务端的「索引 → 卡号」表**从第一张牌起**就与客户端不一致 ——
        /// 实测客户端 idx=38 是 711741011，服务端账本却记着 722723011。
        /// 后果：牌堆暗置召唤（<c>Deck-&gt;Field</c>）时 <see cref="TryResolve"/>
        /// 拿不到正确身份 ⇒ 揭示失败 ⇒ 接收端造出占位哥布林（100011011），
        /// 且牌堆/手牌计数分叉 ⇒ [Consistency] 失步。
        ///
        /// 正确形态不是让服务端「猜得更准」—— 洗牌算法在客户端、服务端无从复刻。
        /// 而是**从唯一掌握真相的位置取真相**：主机客户端同时模拟双方牌堆，
        /// 它的 <c>BattlePlayerBase.DeckCardList</c> 就是权威绑定。服务端是账本的
        /// 持有者，负责把它存下来。**权威不等于自己瞎算。**
        ///
        /// 只覆盖出现在列表里的索引，不删任何既有条目（避免误伤已学到的生成卡）。
        /// </summary>
        /// <returns>实际被改写（与旧值不同）的条目数。</returns>
        internal int RebindDeck(bool isHost, IEnumerable<KeyValuePair<int, int>> bindings)
        {
            if (bindings == null)
                return 0;

            int changed = 0;
            lock (_sync)
            {
                Dictionary<int, int> target = isHost ? _hostCards : _guestCards;
                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;
                foreach (KeyValuePair<int, int> binding in bindings)
                {
                    if (binding.Key <= 0 || binding.Value <= 0)
                        continue;
                    if (target.TryGetValue(binding.Key, out int existing) &&
                        existing == binding.Value)
                    {
                        continue;
                    }
                    target[binding.Key] = binding.Value;
                    // 身份变了，基于旧身份缓存的基础费用随之作废。
                    costs.Remove(binding.Key);
                    changed++;
                }
            }
            return changed;
        }

        internal void SetInitialHand(bool isHost, IList<int> indexes)
        {
            lock (_sync)
            {
                Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> zones =
                    isHost ? _hostZones : _guestZones;
                foreach (int index in new List<int>(zones.Keys))
                    zones[index] = NetworkBattleDefine.NetworkCardPlaceState.Deck;
                if (indexes == null)
                    return;
                for (int i = 0; i < indexes.Count; i++)
                {
                    int index = indexes[i];
                    if (index > 0 && zones.ContainsKey(index))
                        zones[index] = NetworkBattleDefine.NetworkCardPlaceState.Hand;
                }
            }
        }

        private void SetZone(
            bool isHost,
            int index,
            NetworkBattleDefine.NetworkCardPlaceState zone)
        {
            if (index <= 0)
                return;
            lock (_sync)
            {
                Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> zones =
                    isHost ? _hostZones : _guestZones;
                zones[index] = zone;
            }
        }

        internal int ApplyHandResidentCostRules(
            bool isHost,
            int playedIndex,
            HiddenCardStateRegistry hiddenStates)
        {
            if (playedIndex <= 0 || hiddenStates == null)
                return 0;

            lock (_sync)
            {
                Dictionary<int, int> identities = isHost ? _hostCards : _guestCards;
                if (!identities.TryGetValue(playedIndex, out int playedCardId) ||
                    !_cardParameters.TryGetValue(playedCardId, out CardParameter playedCard))
                    return 0;

                Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> zones =
                    isHost ? _hostZones : _guestZones;
                var handIndexes = new List<int>();
                foreach (KeyValuePair<int, NetworkBattleDefine.NetworkCardPlaceState> pair in zones)
                {
                    if (pair.Value == NetworkBattleDefine.NetworkCardPlaceState.Hand &&
                        pair.Key != playedIndex)
                    {
                        handIndexes.Add(pair.Key);
                    }
                }

                int applied = 0;
                for (int i = 0; i < _handResidentCostRules.Count; i++)
                {
                    HandResidentCostRule rule = _handResidentCostRules[i];
                    if (!_cardParameters.TryGetValue(rule.OwnerCardId, out CardParameter ownerCard) ||
                        !MatchesTargetCardType(rule.Target, ownerCard) ||
                        !MatchesPlayedCard(rule.Condition, playedCard) ||
                        !MatchesCondition(rule.Condition, ownerCard, handIndexes, isHost))
                    {
                        continue;
                    }

                    for (int j = 0; j < handIndexes.Count; j++)
                    {
                        int targetIndex = handIndexes[j];
                        if (!identities.TryGetValue(targetIndex, out int targetCardId) ||
                            targetCardId != rule.OwnerCardId)
                        {
                            continue;
                        }

                        int delta;
                        if (!TryEvaluateCostOption(rule.Option, out delta))
                        {
                            continue;
                        }

                        string operation = rule.Option.StartsWith("set=", StringComparison.Ordinal)
                            ? "s" + delta
                            : "a" + delta;
                        if (hiddenStates.ApplyCostOperation(isHost, targetIndex, operation))
                            applied++;
                    }
                }
                return applied;
            }
        }

        /// <summary>
        /// 这一手是不是**激奏**打出（而不是结晶）。激奏打出的是法术效果，
        /// 牌本身进墓地；结晶变形后的护符留在战场。两者去向不同，区域账本必须分开记。
        /// </summary>
        private static bool IsAcceleratedPlay(JObject message)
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
                    keyActionType == SendKeyActionDataManager.KeyActionType.Accelerated)
                {
                    return true;
                }
            }
            return false;
        }

        internal void ApplyMessageZones(JObject message, bool sourceIsHost)
        {
            if (message == null)
                return;

            // 先收本条消息用 move（orderList.move / uList）明确声明过去向的索引。
            //
            // 2026-10-09 丝碧涅局确诊：以前对所有 PlayActions 无条件把 playIdx 写成
            // Field。但「激奏 / 结晶打出」在协议层就是 PLAY_HAND（PlayActionType 里
            // 根本没有 ACCELERATE / CRYSTALLIZE 这两个值），打出后牌进墓地或放逐、
            // 并不进战场。于是服务端的区域表长期把这类牌记成 Field——而这张表驱动
            // ApplyHandResidentCostRules 的「现在还有哪些牌在手牌」枚举，错判会让
            // 驻留费用规则漏掉该牌。move 是发送端的权威声明，它说过话就不该被下面
            // 的兜底覆盖。
            var declaredByMove = new HashSet<int>();
            ApplyMoveList(message["orderList"] as JArray, sourceIsHost, false, declaredByMove);
            ApplyMoveList(message["uList"] as JArray, sourceIsHost, true, declaredByMove);
            ApplyFusionIngredients(message["orderList"] as JArray, sourceIsHost, declaredByMove);
            if (string.Equals(message["uri"]?.Value<string>(), "PlayActions", StringComparison.Ordinal) &&
                BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) && playIndex > 0 &&
                !declaredByMove.Contains(playIndex))
            {
                // 打出之后这张牌**实际去哪**，取决于它是不是激奏 / 结晶打出：
                //
                // · 结晶（Crystallize）：变形后的护符留在**战场**；
                // · 激奏（Accelerated）：打出的是法术效果，牌本身进**墓地**；
                // · 普通打出：随从进战场（法术进墓地，但协议层无法区分时按随从处理）。
                //
                // 这段注释里早就写明「激奏 / 结晶打出后牌进墓地或放逐、并不进战场」，
                // 代码却一直无条件写 Field —— 区域账本是服务端**唯一的权威状态**，
                // 它记错会顺着三条路污染下游：①驻留费用规则的「现在谁在手牌」枚举；
                // ②DeclareMissingTargetCards 补声明时取的 `to`；③[Receivable] 预检的
                // 区域判据。2026-10-17 房间 465274 实测到 ② 与 ③ 同时被带偏。
                NetworkBattleDefine.NetworkCardPlaceState destination =
                    NetworkBattleDefine.NetworkCardPlaceState.Field;
                if (IsAcceleratedPlay(message))
                    destination = NetworkBattleDefine.NetworkCardPlaceState.Cemetery;

                SetZone(sourceIsHost, playIndex, destination);
            }
        }

        private void ApplyMoveList(
            JArray entries,
            bool sourceIsHost,
            bool isUnapproved,
            HashSet<int> declaredByMove)
        {
            if (entries == null)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                JObject entry = entries[i] as JObject;
                if (entry == null)
                    continue;

                JObject move = isUnapproved ? entry : entry["move"] as JObject;
                if (move == null)
                    continue;

                if (!BattleMessageSemantics.TryGetInt(move["to"], out int destination))
                    continue;
                bool self = !BattleMessageSemantics.TryGetInt(move["isSelf"], out int isSelf) || isSelf != 0;
                bool ownerIsHost = self ? sourceIsHost : !sourceIsHost;
                var indexes = new List<int>(BattleMessageSemantics.EnumerateIndexes(move));
                foreach (int index in indexes)
                {
                    SetZone(ownerIsHost, index,
                        (NetworkBattleDefine.NetworkCardPlaceState)destination);
                    // 只登记「发送方自己的牌」——playIdx 也按 sourceIsHost 记账，
                    // 拿对手的移动去豁免发送方的兜底会张冠李戴。
                    if (ownerIsHost == sourceIsHost)
                        declaredByMove.Add(index);
                }

                // #8 弥补（2026-10-10）：uList 里发送方自己的移动条目**携带 cardId**
                // （SendCardDataMaker.MakeUList 在 CardId != 0 时写入）。以前只登记区域、
                // 不学身份。这里补上「仅补未知索引」的学习——**绝不覆盖已有身份**
                // （metamorphose/Transform 是权威），作为索引表的自愈网络：即使某处
                // 索引漂移（如洗牌镜像漏项），只要该牌再移动一次就能自动纠正。
                if (isUnapproved && indexes.Count == 1 &&
                    BattleMessageSemantics.TryGetInt(move["cardId"], out int declaredCardId) && declaredCardId > 0)
                {
                    LearnIfUnknown(ownerIsHost, indexes[0], declaredCardId);
                }
            }
        }

        /// <summary>
        /// 融合素材的去向。<c>RegisterFusion</c> 把素材索引写在 orderList 的
        /// <c>fusion.ingredients</c>（<b>不进 uList</b>），素材实际进
        /// <c>FusionIngredient</c> 区。不读它的话，服务端会把这些已消耗的牌一直
        /// 记成「还在手牌」——而 <see cref="ApplyHandResidentCostRules"/> 正是按
        /// 「区域 == Hand」枚举手牌来套驻留费用规则的，会把规则算到早已不在手里的
        /// 牌上。
        /// </summary>
        private void ApplyFusionIngredients(
            JArray orderList,
            bool sourceIsHost,
            HashSet<int> declaredByMove)
        {
            if (orderList == null)
                return;

            for (int i = 0; i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                JObject fusion = order == null ? null : order["fusion"] as JObject;
                if (fusion == null)
                    continue;

                // 融合本体卡的归属即素材的归属（素材必与本体同属一方）。
                bool self = !BattleMessageSemantics.TryGetInt(fusion["isSelf"], out int isSelf) || isSelf != 0;
                if ((self ? sourceIsHost : !sourceIsHost) != sourceIsHost)
                    continue;

                JArray ingredients = fusion["ingredients"] as JArray;
                for (int j = 0; ingredients != null && j < ingredients.Count; j++)
                {
                    if (!BattleMessageSemantics.TryGetInt(ingredients[j], out int index) || index <= 0)
                        continue;

                    SetZone(sourceIsHost, index,
                        NetworkBattleDefine.NetworkCardPlaceState.FusionIngredient);
                    declaredByMove.Add(index);
                }
            }
        }

        /// <summary>
        /// 查询登记表里某张牌当前所在区域。返回 false 表示该索引不在表里（从未
        /// 发放，或已被清空）。
        ///
        /// 用途有二：① 揭示侧把已知的 from 写进注入条目，免得接收端在消息缺 from
        /// 时自己调 NetworkBattleGenericTool.GetCardPlaceState 猜区域——那个方法按
        /// Hand→Deck→Field→Cemetery→Banish→… 返回「第一个命中的区」，与 ReplaceCard
        /// 实际找到的区可以不一致；② 过滤掉指向已消失索引的匿名状态条目。
        /// </summary>
        internal bool TryGetZone(
            bool isHost,
            int index,
            out NetworkBattleDefine.NetworkCardPlaceState zone)
        {
            if (index <= 0)
            {
                zone = NetworkBattleDefine.NetworkCardPlaceState.None;
                return false;
            }

            lock (_sync)
            {
                return (isHost ? _hostZones : _guestZones).TryGetValue(index, out zone);
            }
        }

        private void CompileHandResidentCostRules(CardParameter card)
        {
            string[] skills = SplitNormalSkills(card.Skill);
            string[] timings = SplitNormalSkills(card.SkillTiming);
            string[] conditions = SplitNormalSkills(card.SkillCondition);
            string[] targets = SplitNormalSkills(card.SkillTarget);
            string[] options = SplitNormalSkills(card.SkillOption);
            int count = Math.Min(
                Math.Min(skills.Length, timings.Length),
                Math.Min(conditions.Length, Math.Min(targets.Length, options.Length)));

            for (int i = 0; i < count; i++)
            {
                if (!string.Equals(skills[i], "cost_change", StringComparison.Ordinal) ||
                    !string.Equals(timings[i], "when_play_other", StringComparison.Ordinal) ||
                    !ContainsHandResidentTarget(targets[i]) ||
                    !TryGetOptionExpression(options[i], "add=", out _) &&
                    !TryGetOptionExpression(options[i], "set=", out _))
                {
                    continue;
                }

                _handResidentCostRules.Add(new HandResidentCostRule
                {
                    OwnerCardId = card.CardId,
                    Condition = conditions[i],
                    Target = targets[i],
                    Option = options[i]
                });
            }
        }

        private static bool MatchesTargetCardType(string target, CardParameter card)
        {
            string cardType = GetFilterValue(target, "card_type");
            return string.IsNullOrEmpty(cardType) || MatchesCardType(cardType, card);
        }

        private static bool MatchesPlayedCard(string condition, CardParameter playedCard)
        {
            if (playedCard == null)
                return false;

            string cardType = GetFilterValue(condition, "card_type");
            if (!string.IsNullOrEmpty(cardType) && !MatchesCardType(cardType, playedCard))
                return false;

            string tribe = GetFilterValue(condition, "tribe");
            if (!string.IsNullOrEmpty(tribe) && !MatchesTribe(tribe, playedCard))
                return false;

            string clan = GetFilterValue(condition, "clan");
            if (!string.IsNullOrEmpty(clan) && !MatchesClan(clan, playedCard))
                return false;

            return true;
        }

        private bool MatchesCondition(
            string condition,
            CardParameter ownerCard,
            IList<int> handIndexes,
            bool isHost)
        {
            if (string.IsNullOrEmpty(condition))
                return true;

            string[] terms = condition.Split('&');
            for (int i = 0; i < terms.Length; i++)
            {
                string term = terms[i].Trim();
                if (term.Length == 0 ||
                    term.StartsWith("character=", StringComparison.Ordinal) ||
                    term.StartsWith("target=", StringComparison.Ordinal) ||
                    term.StartsWith("card_type=", StringComparison.Ordinal) ||
                    term.StartsWith("tribe=", StringComparison.Ordinal) ||
                    term.StartsWith("clan=", StringComparison.Ordinal))
                {
                    continue;
                }

                int open = term.IndexOf('}');
                if (open < 0)
                    return false;
                string variable = term.Substring(1, open - 1);
                string comparator = term.Substring(open + 1).Trim();
                if (!TryParseComparison(comparator, out char operation, out int expected))
                    return false;

                int actual;
                if (variable.IndexOf("hand_self.unit.count", StringComparison.Ordinal) >= 0)
                {
                    actual = CountCardsInHand(handIndexes, isHost, true);
                }
                else if (variable.IndexOf("hand_self.count", StringComparison.Ordinal) >= 0)
                {
                    actual = handIndexes.Count;
                }
                else
                {
                    // Other private counters are outside this first rule set.
                    // Leave the native client as the source of truth for them.
                    return false;
                }

                if (!Compare(actual, expected, operation))
                    return false;
            }
            return true;
        }

        private static bool TryEvaluateCostOption(
            string option,
            out int value)
        {
            value = 0;
            string expression;
            bool isAdd = TryGetOptionExpression(option, "add=", out expression);
            if (!isAdd && !TryGetOptionExpression(option, "set=", out expression))
                return false;

            if (int.TryParse(expression.Trim(), out value))
                return true;
            return false;
        }

        private int CountCardsInHand(
            IList<int> handIndexes,
            bool isHost,
            bool unitsOnly)
        {
            int count = 0;
            Dictionary<int, int> identities = isHost ? _hostCards : _guestCards;
            for (int i = 0; i < handIndexes.Count; i++)
            {
                if (!identities.TryGetValue(handIndexes[i], out int cardId) ||
                    !_cardParameters.TryGetValue(cardId, out CardParameter card))
                    continue;
                if (!unitsOnly || card.CharType == CardBasePrm.CharaType.NORMAL)
                    count++;
            }
            return count;
        }

        private static string GetFilterValue(string text, string key)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            string[] terms = text.Split('&');
            string prefix = key + "=";
            for (int i = 0; i < terms.Length; i++)
            {
                string term = terms[i].Trim();
                if (term.StartsWith(prefix, StringComparison.Ordinal))
                    return term.Substring(prefix.Length);
            }
            return null;
        }

        private static bool MatchesCardType(string cardType, CardParameter card)
        {
            if (string.Equals(cardType, "all", StringComparison.Ordinal))
                return true;
            if (string.Equals(cardType, "unit", StringComparison.Ordinal) ||
                string.Equals(cardType, "unit_and_allfield", StringComparison.Ordinal))
                return card.CharType == CardBasePrm.CharaType.NORMAL;
            if (string.Equals(cardType, "spell", StringComparison.Ordinal))
                return card.CharType == CardBasePrm.CharaType.SPELL;
            if (string.Equals(cardType, "field", StringComparison.Ordinal) ||
                string.Equals(cardType, "spell_and_field", StringComparison.Ordinal))
                return card.CharType == CardBasePrm.CharaType.FIELD ||
                    card.CharType == CardBasePrm.CharaType.CHANT_FIELD;
            return true;
        }

        private static bool MatchesTribe(string tribe, CardParameter card)
        {
            // The stock parser maps any_tribe to SkillTribeFilter(ALL, "=").
            // This is a wildcard condition, including cards whose parameter
            // list does not explicitly contain the synthetic ALL entry.
            if (string.Equals(tribe, "all", StringComparison.Ordinal) ||
                string.Equals(tribe, "any_tribe", StringComparison.Ordinal))
                return true;
            if (!Enum.TryParse(tribe.ToUpperInvariant(), out CardBasePrm.TribeType expected))
                return false;
            return card.Tribe != null && card.Tribe.Contains(expected);
        }

        private static bool MatchesClan(string clan, CardParameter card)
        {
            if (string.Equals(clan, "all", StringComparison.Ordinal))
                return true;
            if (!int.TryParse(clan, out int numeric))
                numeric = (int)CardBasePrm.GetClanType(clan);
            return (int)card.Clan == numeric;
        }

        private static bool TryParseComparison(
            string text,
            out char operation,
            out int expected)
        {
            operation = '=';
            expected = 0;
            if (string.IsNullOrEmpty(text))
                return false;
            if (text.StartsWith(">=", StringComparison.Ordinal) ||
                text.StartsWith("<=", StringComparison.Ordinal))
            {
                operation = text[0] == '>' ? 'G' : 'L';
                return int.TryParse(text.Substring(2), out expected);
            }
            if (text[0] == '>' || text[0] == '<' || text[0] == '=')
            {
                operation = text[0];
                return int.TryParse(text.Substring(1), out expected);
            }
            return false;
        }

        private static bool Compare(int actual, int expected, char operation)
        {
            switch (operation)
            {
                case '>': return actual > expected;
                case '<': return actual < expected;
                case 'G': return actual >= expected;
                case 'L': return actual <= expected;
                default: return actual == expected;
            }
        }

        private sealed class HandResidentCostRule
        {
            internal int OwnerCardId;
            internal string Condition;
            internal string Target;
            internal string Option;
        }

        /// <summary>
        /// Returns the base cost for an index. Lazily queries CardMaster on first
        /// access if the cost is not cached. False when the card identity is
        /// unknown or CardMaster is unavailable.
        /// </summary>
        public bool TryGetBaseCost(bool isHost, int index, out int baseCost)
        {
            baseCost = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> costCache = isHost ? _hostBaseCosts : _guestBaseCosts;
                if (costCache.TryGetValue(index, out baseCost))
                    return true;

                Dictionary<int, int> identities = isHost ? _hostCards : _guestCards;
                if (!identities.TryGetValue(index, out int cardId) || cardId <= 0)
                    return false;

                // 注意：本方法可能在 socket 线程上被调用（隐藏卡费用改写）。
                // CardMaster 是 Unity 主线程对象，绝不能在这里碰——改用 SetCardMaster
                // 时在主线程预填充好的 _cardParameters 字典（只读，线程安全）。
                if (_cardParameters.Count == 0)
                    return false;

                if (_cardParameters.TryGetValue(cardId, out CardParameter cachedParam) &&
                    cachedParam != null)
                {
                    baseCost = cachedParam.Cost;
                    costCache[index] = baseCost;
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Returns the base cost of a card identity straight from the card
        /// table, without going through a battle index.
        ///
        /// 2026-10-09：激奏那次事故的一般形态是「按索引查登记表取费用，却把值写到
        /// 一个 cardId 与之不同的 knownList 条目上」。接收端是照着条目自己声明的
        /// cardId 建卡的，所以费用也必须按那个 cardId 取。登记表里的索引身份在
        /// 变身 / 结晶 / 激奏之后会**领先于**条目（SendCardDataMaker 先插
        /// metamorphose，条目随后才被 UpgradeResolvedPlay 改写或有意保持原样），
        /// 按索引取就会把另一张卡的费用写进去，直接顶到
        /// OperateReceiveChecker 的费用闸门上。
        /// </summary>
        public bool TryGetBaseCostByCardId(int cardId, out int baseCost)
        {
            baseCost = 0;
            if (cardId <= 0)
                return false;

            lock (_sync)
            {
                // 与 TryGetBaseCost 同样只用主线程预填充的只读字典，socket 线程安全。
                if (_cardParameters.Count == 0)
                    return false;

                if (!_cardParameters.TryGetValue(cardId, out CardParameter parameter) ||
                    parameter == null)
                {
                    return false;
                }

                baseCost = parameter.Cost;
                return true;
            }
        }

        /// <summary>
        /// Calculates the cost produced by the card's own spellboost resident
        /// cost rule. Only the stock DSL forms whose target is the card itself
        /// are accepted; unknown expressions are deliberately left untouched.
        /// </summary>
        public bool TryGetSpellboostAdjustedCost(
            bool isHost,
            int index,
            int spellboost,
            out int cost)
        {
            cost = 0;
            if (index <= 0 || spellboost < 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> identities = isHost ? _hostCards : _guestCards;
                if (!identities.TryGetValue(index, out int cardId) || cardId <= 0)
                    return false;

                if (!TryGetSpellboostAdjustedCostCore(cardId, spellboost, out cost, out int baseCost))
                    return false;

                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;
                costs[index] = baseCost;
                return true;
            }
        }

        /// <summary>
        /// Card-identity version of <see cref="TryGetSpellboostAdjustedCost"/>.
        /// Resolves the spellboost cost rule by the card id the caller is about
        /// to write onto a knownList entry instead of by battle index, so a
        /// metamorphose that already advanced the index identity cannot make the
        /// rule (and therefore the cost) come from another card.
        /// </summary>
        public bool TryGetSpellboostAdjustedCostByCardId(
            int cardId,
            int spellboost,
            out int cost)
        {
            cost = 0;
            if (cardId <= 0 || spellboost < 0)
                return false;

            lock (_sync)
            {
                return TryGetSpellboostAdjustedCostCore(cardId, spellboost, out cost, out _);
            }
        }

        private bool TryGetSpellboostAdjustedCostCore(
            int cardId,
            int spellboost,
            out int cost,
            out int baseCost)
        {
            cost = 0;
            baseCost = 0;
            if (cardId <= 0 || spellboost < 0 || _cardParameters.Count == 0)
                return false;

            if (_cardsWithoutSpellboostCostRule.Contains(cardId))
                return false;

            if (!_spellboostCostRules.TryGetValue(cardId, out SpellboostCostRule rule))
            {
                // 本方法可能在 socket 线程上被调用：用主线程预填充的
                // _cardParameters 字典取卡表数据，不碰 Unity 的 CardMaster。
                if (!_cardParameters.TryGetValue(cardId, out CardParameter card) ||
                    card == null ||
                    !TryCreateSpellboostCostRule(card, out rule))
                {
                    _cardsWithoutSpellboostCostRule.Add(cardId);
                    return false;
                }
                _spellboostCostRules[cardId] = rule;
            }

            cost = rule.Calculate(spellboost);
            baseCost = rule.BaseCost;
            return true;
        }

        /// <summary>
        /// Resolves an index to its card identity. Returns false for unknown
        /// indexes; the caller must then leave the card hidden rather than
        /// guessing an identity.
        /// </summary>
        public bool TryResolve(bool isHost, int index, out int cardId)
        {
            cardId = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> source = isHost ? _hostCards : _guestCards;
                return source.TryGetValue(index, out cardId) && cardId > 0;
            }
        }

        /// <summary>
        /// Absorbs an identity the sending client revealed on its own. Some
        /// skills (banish, discard, open token draw) already carry a cardId in
        /// the unapproved list; learning those keeps mid-battle indexes that
        /// were never part of the opening deck resolvable later.
        /// </summary>
        public void Learn(bool isHost, int index, int cardId)
        {
            if (index <= 0 || cardId <= 0)
                return;

            lock (_sync)
            {
                Dictionary<int, int> target = isHost ? _hostCards : _guestCards;
                if (target.TryGetValue(index, out int existing) && existing == cardId)
                    return;
                target[index] = cardId;
                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;
                costs.Remove(index);
                if (existing > 0 && existing != cardId)
                {
                    // 索引复用：同一个索引先后挂了两张不同的牌（对局中生成的 token /
                    // 变身产物 / 检索生成的牌会复用已用过的索引）。账本只能留住后一个，
                    // 于是「这个索引现在是谁」变成低置信 —— 揭示时若照常注入，接收端
                    // 拿到的 cardId 会与它本地同索引的卡对象冲突，
                    // OperateReceiveChecker.IsOperateReceive(:158056) 判 False 后
                    // **整条动作被静默丢弃**（一端执行、另一端不执行 ⇒ 永久不对称）。
                    (isHost ? _hostRecycled : _guestRecycled).Add(index);
                    Plugin.Logger.LogWarning(
                        $"[CardIdentity] {(isHost ? "host" : "guest")} 索引 {index} " +
                        $"身份变更 {existing} -> {cardId}（索引被复用；该索引此后的揭示" +
                        "降级为不注入 cardId，避免接收端整条动作被丢弃）");
                }
            }
        }

        /// <summary>
        /// 该索引是否被复用过（先后挂过两张不同的牌）。
        ///
        /// 复用的索引「现在是谁」是低置信的：<see cref="Learn"/> 只能留住最后学到的
        /// 一个 cardId，而接收端本地同索引的卡对象可能是另一张。揭示时照常注入会把
        /// 冲突身份强加给接收端，代价是整条动作被丢弃；返回 true 时调用方应降级为
        /// 不注入 cardId，让接收端用自己本地的卡对象去判定。
        /// </summary>
        public bool IsRecycled(bool isHost, int index)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostRecycled : _guestRecycled).Contains(index);
            }
        }

        /// <summary>
        /// 仅当该索引身份**未知**时学习（绝不覆盖已有身份）。用于 uList 移动条目携带的
        /// 发送方声明——它是自愈网络，不是权威来源（metamorphose / <see cref="Transform"/>
        /// 才是）。这样即使某处索引漂移，只要该牌再移动一次就会被纠正。
        /// </summary>
        private void LearnIfUnknown(bool isHost, int index, int cardId)
        {
            if (index <= 0 || cardId <= 0)
                return;

            lock (_sync)
            {
                Dictionary<int, int> target = isHost ? _hostCards : _guestCards;
                if (target.ContainsKey(index))
                    return;
                target[index] = cardId;
                Plugin.Logger.LogDebug(
                    $"[CardIdentity] {(isHost ? "host" : "guest")} 索引 {index} " +
                    $"由 uList 补全身份 => {cardId}");
            }
        }

        /// <summary>
        /// Applies an explicit metamorphose result to the current identity of
        /// a card index. Unlike Learn, this is an authoritative state change,
        /// so replacing the initial deck identity is expected and must not be
        /// reported as index drift.
        /// </summary>
        public bool Transform(bool isHost, int index, int cardId)
        {
            if (index <= 0 || cardId <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> target = isHost ? _hostCards : _guestCards;
                if (target.TryGetValue(index, out int existing) && existing == cardId)
                    return false;
                target[index] = cardId;
                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;
                costs.Remove(index);
                return true;
            }
        }

        /// <summary>
        /// 应用一次「牌堆索引交换」（<c>BattlePlayerBase.AddToDeckCardIndexChange</c>）。
        ///
        /// 启用 <c>idxChangeSeed</c>/<c>oppoIdxChangeSeed</c> 后，客户端会把「加入牌堆」
        /// 的牌与随机牌堆卡**交换索引**；本表的 index→cardId 映射必须随之重映射，否则
        /// 之后按索引的揭示会指到另一张牌（类注释里记载的耦合）。
        ///
        /// <paramref name="moves"/> 是**同时生效**的一组交换对（from→to）。读取旧值
        /// 全部完成后再统一写回，避免顺序应用互相覆盖（I→J 与 J→I 必须原子生效）。
        ///
        /// ⚠️ 2026-10-16 修正（`[CardIdentity] 索引 N 身份变更` 的真实来源）：
        /// 原实现只写「能解析出来的新住户」，**从不清理腾空的旧住户**。于是一次
        /// 42↔17 交换会得到 `[42]=旧[17]=130124011` **并且** `[17]` 仍是 130124011
        /// —— 而客户端那边 17 号上已经是另一张牌了。登记表从此宣称「索引 17 是
        /// 130124011」，之后任何按索引的揭示都会指错牌（2026-10-16 房间 435281
        /// 实测：交换日志打出 `42->17,17->42,42->17，登记表重映射 1 项`，紧接着就是
        /// `[CardIdentity] host 索引 42 身份变更 130124011 -> 720031011`，登记表在被
        /// 逐条纠正）。
        ///
        /// 现在的语义：凡是**参与了本次交换**的索引，其旧身份都属于已经离开的那张
        /// 牌；新住户身份若无法确定（源索引本来就未知）就**删掉这个索引的身份**，
        /// 而不是留下旧值 —— 按本类「Never invent an identity」的原则，
        /// **未知永远优于错误**（后续该牌再外发一次声明就会由 <see cref="Learn"/>
        /// 自愈补回）。
        /// </summary>
        internal int ApplyIndexPermutation(
            bool isHost,
            IList<KeyValuePair<int, int>> moves)
        {
            if (moves == null || moves.Count == 0)
                return 0;

            lock (_sync)
            {
                Dictionary<int, int> identities = isHost ? _hostCards : _guestCards;
                Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState> zones =
                    isHost ? _hostZones : _guestZones;
                Dictionary<int, int> costs = isHost ? _hostBaseCosts : _guestBaseCosts;

                // 同一个牌对象会被调用方观测到两次：`AddToDeck`(43630) 先把它塞进
                // DeckCardList、再根据 IsActive/IsMulliganEnd 塞进 AddToDeckCardList，
                // 而观测端同时扫这两个列表 ⇒ 同一个 (from→to) 会重复出现
                // （实测日志 `42->17,17->42,42->17` 就是这个形状）。按索引对去重。
                var involved = new HashSet<int>();
                var normalized = new List<KeyValuePair<int, int>>(moves.Count);
                var seen = new HashSet<long>();
                for (int i = 0; i < moves.Count; i++)
                {
                    KeyValuePair<int, int> move = moves[i];
                    if (move.Key <= 0 || move.Value <= 0 || move.Key == move.Value)
                        continue;
                    long pairKey = ((long)move.Key << 32) | (uint)move.Value;
                    if (!seen.Add(pairKey))
                        continue;
                    normalized.Add(move);
                    involved.Add(move.Key);
                    involved.Add(move.Value);
                }
                if (normalized.Count == 0)
                    return 0;

                var newIdentities = new Dictionary<int, int>();
                var newZones = new Dictionary<int, NetworkBattleDefine.NetworkCardPlaceState>();
                for (int i = 0; i < normalized.Count; i++)
                {
                    KeyValuePair<int, int> move = normalized[i];
                    if (identities.TryGetValue(move.Key, out int cardId))
                        newIdentities[move.Value] = cardId;
                    if (zones.TryGetValue(move.Key, out NetworkBattleDefine.NetworkCardPlaceState zone))
                        newZones[move.Value] = zone;
                }

                // ① 先清掉「本批交换涉及、但新住户身份无法确定」的索引（见上面注释）。
                int cleared = 0;
                foreach (int index in involved)
                {
                    if (!newIdentities.ContainsKey(index) && identities.Remove(index))
                    {
                        costs.Remove(index);
                        cleared++;
                    }
                    if (!newZones.ContainsKey(index))
                        zones.Remove(index);
                }

                // ② 再写回能确定的新住户。
                foreach (KeyValuePair<int, int> pair in newIdentities)
                {
                    identities[pair.Key] = pair.Value;
                    costs.Remove(pair.Key);
                }
                foreach (KeyValuePair<int, NetworkBattleDefine.NetworkCardPlaceState> pair in newZones)
                    zones[pair.Key] = pair.Value;

                if (cleared > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[IdxChange] {(isHost ? "host" : "guest")} 交换后清掉 {cleared} 个" +
                        "索引的身份（新住户身份未知 ⇒ 宁可未知不可错误；该牌下次外发声明时会自愈）。");
                }

                return newIdentities.Count;
            }
        }

        private static bool TryCreateSpellboostCostRule(
            CardParameter card,
            out SpellboostCostRule rule)
        {
            rule = null;
            string[] skills = SplitNormalSkills(card.Skill);
            string[] timings = SplitNormalSkills(card.SkillTiming);
            string[] targets = SplitNormalSkills(card.SkillTarget);
            string[] options = SplitNormalSkills(card.SkillOption);
            int count = Math.Min(
                Math.Min(skills.Length, timings.Length),
                Math.Min(targets.Length, options.Length));

            var addExpressions = new List<string>();
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                if (!string.Equals(skills[i], "cost_change", StringComparison.Ordinal) ||
                    !string.Equals(timings[i], "when_spell_charge", StringComparison.Ordinal) ||
                    !ContainsSelfTarget(targets[i]))
                {
                    continue;
                }

                if (TryGetOptionExpression(options[i], "add=", out string expression))
                {
                    addExpressions.Add(expression);
                    found = true;
                }
            }

            if (!found)
                return false;

            rule = new SpellboostCostRule(
                card.Cost,
                addExpressions);
            return true;
        }

        private static string[] SplitNormalSkills(string value)
        {
            if (string.IsNullOrEmpty(value))
                return new[] { "none" };

            string compact = value.Replace(" ", string.Empty);
            int evolved = compact.IndexOf("//", StringComparison.Ordinal);
            if (evolved >= 0)
                compact = compact.Substring(0, evolved);
            return compact.Split(new[] { ',' }, StringSplitOptions.None);
        }

        private static bool ContainsSelfTarget(string target)
        {
            if (string.IsNullOrEmpty(target))
                return false;

            string[] parts = target.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i], "target=self", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static bool ContainsHandResidentTarget(string target)
        {
            if (string.IsNullOrEmpty(target))
                return false;

            string[] parts = target.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i], "target=self", StringComparison.Ordinal) ||
                    string.Equals(parts[i], "target=hand_self", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static bool TryGetOptionExpression(
            string option,
            string prefix,
            out string expression)
        {
            expression = null;
            if (string.IsNullOrEmpty(option) ||
                !option.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            expression = option.Substring(prefix.Length);
            if (expression.Length == 0)
                return false;
            return true;
        }

        private sealed class SpellboostCostRule
        {
            internal SpellboostCostRule(
                int baseCost,
                List<string> addExpressions)
            {
                BaseCost = baseCost;
                _addExpressions = addExpressions ?? new List<string>();
            }

            internal int BaseCost { get; }

            internal int Calculate(int spellboost)
            {
                int result = BaseCost;
                for (int i = 0; i < _addExpressions.Count; i++)
                {
                    if (TryEvaluateExpression(
                            _addExpressions[i],
                            spellboost,
                            out int delta))
                    {
                        result += delta;
                    }
                }
                return Math.Max(0, result);
            }

            private readonly List<string> _addExpressions;
        }

        /// <summary>
        /// Evaluates the arithmetic subset used by CardMaster option values.
        /// The charge variables are resolved from the current spellboost count;
        /// constants and +, -, * operators are handled without card-specific
        /// rules or string-prefix matching.
        /// </summary>
        private static bool TryEvaluateExpression(
            string expression,
            int spellboost,
            out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(expression))
                return false;

            int position = 0;
            if (!TryParseExpression(expression, ref position, spellboost, out value))
                return false;
            SkipExpressionWhitespace(expression, ref position);
            return position == expression.Length;
        }

        private static bool TryParseExpression(
            string text,
            ref int position,
            int spellboost,
            out int value)
        {
            value = 0;
            if (!TryParseProduct(text, ref position, spellboost, out value))
                return false;

            while (true)
            {
                SkipExpressionWhitespace(text, ref position);
                if (position >= text.Length ||
                    (text[position] != '+' && text[position] != '-'))
                    return true;

                char op = text[position++];
                if (!TryParseProduct(text, ref position, spellboost, out int rhs))
                    return false;
                value = op == '+' ? value + rhs : value - rhs;
            }
        }

        private static bool TryParseProduct(
            string text,
            ref int position,
            int spellboost,
            out int value)
        {
            value = 0;
            if (!TryParseFactor(text, ref position, spellboost, out value))
                return false;

            while (true)
            {
                SkipExpressionWhitespace(text, ref position);
                if (position >= text.Length || text[position] != '*')
                    return true;
                position++;
                if (!TryParseFactor(text, ref position, spellboost, out int rhs))
                    return false;
                value *= rhs;
            }
        }

        private static bool TryParseFactor(
            string text,
            ref int position,
            int spellboost,
            out int value)
        {
            value = 0;
            SkipExpressionWhitespace(text, ref position);
            if (position >= text.Length)
                return false;

            int sign = 1;
            if (text[position] == '+' || text[position] == '-')
            {
                if (text[position++] == '-')
                    sign = -1;
                SkipExpressionWhitespace(text, ref position);
            }

            if (position < text.Length && text[position] == '(')
            {
                position++;
                if (!TryParseExpression(text, ref position, spellboost, out value))
                    return false;
                SkipExpressionWhitespace(text, ref position);
                if (position >= text.Length || text[position++] != ')')
                    return false;
                value *= sign;
                return true;
            }

            int start = position;
            while (position < text.Length &&
                (char.IsLetterOrDigit(text[position]) || text[position] == '_'))
            {
                position++;
            }
            if (start == position)
                return false;

            string token = text.Substring(start, position - start);
            if (int.TryParse(token, out value))
            {
                value *= sign;
                return true;
            }

            switch (token)
            {
                case "ADD_CHARGE_COUNT":
                    value = spellboost;
                    break;
                case "ADD_ODD_CHARGE_COUNT":
                    value = (spellboost + 1) / 2;
                    break;
                case "ADD_EVEN_CHARGE_COUNT":
                    value = spellboost / 2;
                    break;
                default:
                    return false;
            }
            value *= sign;
            return true;
        }

        private static void SkipExpressionWhitespace(string text, ref int position)
        {
            while (position < text.Length && char.IsWhiteSpace(text[position]))
                position++;
        }
    }
}
