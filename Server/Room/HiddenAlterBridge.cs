using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// Translates the sender's orderList alter registers into knownList card
    /// fields the receiver's NetworkBattleReceiver.MakeReceiveCardData consumes.
    ///
    /// The stock relay translated state changes sent via orderList (cost, atk,
    /// life, clan, tribe, spellboost, unionburst, attachTarget) into the
    /// receiver's knownList card entries. The sender writes RegisterCostChangeCard,
    /// RegisterAttach, RegisterSpellboost, RegisterChangeUnionBurstCount to
    /// orderList, but never reads orderList back; the receiver reads discrete
    /// knownList fields (cost, addAtk, setAtk, addLife, setLife, clan, tribe,
    /// spellboost, unionburst, attachTarget) and applies them via
    /// ReplaceReceivedCard.CopyDataToActualCard.
    ///
    /// Field mappings (sender orderList key → receiver knownList field):
    ///   atk: "a+N" → addAtk (OffenseAddModifier)
    ///   atk: "s+N" → setAtk (OffenseSetModifier)
    ///   life: "a+N" → addLife, life: "s+N" → setLife
    ///   clan: "N" → clan (GiveChangeAffiliation)
    ///   tribe: "sN" → tribe (replace), tribe: "aN" → tribe (add)
    ///   spellboost: "aN" (increment) / "sN" (set) → absolute spellboost
    ///   unionburst: "a+N" → unionburst (UnionBurstCount, absolute)
    ///   other: "o"/"l" → attachTarget (CreateAndAttachSkill)
    ///
    /// For a revealed card with a supported self-targeting spellboost cost DSL,
    /// the bridge also writes the resulting absolute cost. Other cost changes
    /// remain outside this bridge until their modifier stack is represented.
    ///
    /// type=del for RegisterAttach removes a previously-attached skill.
    ///
    /// Must run AFTER HiddenCardRevealer.Inject so a card becoming public in
    /// this message receives its accumulated state. Still-hidden spellboost
    /// targets get anonymous knownList entries containing no cardId.
    /// </summary>
    internal static class HiddenAlterBridge
    {
        private static readonly HashSet<string> AlterKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            // Cost operations are persisted as raw modifiers and folded when
            // the identity is projected at reveal time.
            "atk", "life", "clan", "tribe", "spellboost", "cost", "unionburst",
            "other", "attachTarget",
            // 2026-10-17：手牌私有计数。skyboundArt = 奥义/解放奥义累计减少次数，
            // 只保留 skyboundArt：手牌私有计数，**协议里没有外发通道**，必须由
            // 服务端按 HiddenPrivateCountSync 的申报补上。
            //
            // setChantCount **必须在此列**（2026-10-17 二次修正）。
            //
            // 上一版把它移除的理由是「吟唱有原生的 orderList 寄存器通道，服务端不要插手」，
            // 但全库核对：setChantCount / addChantCount 在**发送侧没有任何写入点**
            // （只有枚举定义 :150006/:150007、接收端解析 :154930/:154933、接收端应用
            // :160443/:160447）—— 原生客户端根本不上报吟唱。移除它等于让吟唱值永远
            // 停在接收端的初始值。正确的做法不是「不插手」，而是「只插手一次」：
            // 接收端的 ChantCountSetModifier 是再挂一个 modifier，所以服务端用
            // pending/projected 两本账保证同一个值只投影一次（见 WriteChantProjection）。
            "skyboundArt", "setChantCount"
        };

        /// <summary>
        /// Folds the sender's orderList alter registers into knownList card
        /// entries the receiver will consume. Returns the count of indexes
        /// touched (for diagnostics).
        ///
        /// Must run on the sender's perspective (before isSelf flip).
        /// </summary>
        internal static int Inject(
            JObject message,
            string uri,
            bool sourceIsHost,
            CardIdentityRegistry identities,
            HiddenCardStateRegistry hiddenStates)
        {
            if (message == null || identities == null || hiddenStates == null)
                return 0;

            JArray orderList = message["orderList"] as JArray;

            // Echo repeats the receiver's reconstruction of the same action.
            // It must never advance the server's hidden state a second time.
            bool persistSpellboost = !string.Equals(uri, "Echo", StringComparison.Ordinal);

            // 本条消息的激奏 / 结晶打出卡：接收端会用 transformBeforeCardId（原卡）
            // 重建它，并且 OperateReceiveChecker 的费用闸门要求卡费用**大于**激奏费用，
            // 所以这张卡一律不投影 cost（详见 ResolveAcceleratedPlayIndex 注释）。
            int acceleratedPlayIndex = ResolveAcceleratedPlayIndex(message);

            // Fold all alter registers per index into a single AlterState.
            var states = new Dictionary<int, AlterState>();
            for (int i = 0; orderList != null && i < orderList.Count; i++)
            {
                JObject order = orderList[i] as JObject;
                if (order == null)
                    continue;
                foreach (JProperty register in order.Properties())
                {
                    JObject payload = register.Value as JObject;
                    if (payload == null)
                        continue;

                    // Only consume alter registers. skillConditionCheck,
                    // openMyCards, and other registers are handled elsewhere.
                    bool isAlter = false;
                    foreach (JProperty field in payload.Properties())
                    {
                        if (AlterKeys.Contains(field.Name))
                        {
                            isAlter = true;
                            break;
                        }
                    }
                    if (!isAlter)
                        continue;

                    // RegisterAttach isDelete / RegisterCostChangeCard 到期的 "del"
                    // 是「移除」而不是「新增」。payload["type"] 是字符串，必须按字符串判。
                    bool isRemove = IsRemoveRegister(payload);

                    // Alter registers carry idx (array or scalar).
                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(payload))
                    {
                        if (!states.TryGetValue(index, out AlterState state))
                        {
                            state = new AlterState();
                            states[index] = state;
                        }
                        ApplyRegister(payload, state);
                        bool senderOwned = BattleMessageSemantics.IsSenderOwned(payload);
                        if (persistSpellboost && senderOwned &&
                            TryGetString(payload["spellboost"], out string spellboostOperation) &&
                            hiddenStates.ApplySpellboost(
                                sourceIsHost,
                                index,
                                spellboostOperation,
                                out int absoluteSpellboost))
                        {
                            state.Spellboost = absoluteSpellboost;
                        }
                        if (persistSpellboost && senderOwned &&
                            TryGetString(payload["cost"], out string costOperation))
                        {
                            // type=del 是「摘掉这条费用修正」，按后进先出弹出；以前这里
                            // 不看 type，del 被当成又一条 add 累加，暗置卡揭示时算出的
                            // 费用比真实值低。
                            if (isRemove)
                            {
                                hiddenStates.RemoveLastCostOperation(sourceIsHost, index);
                            }
                            else if (hiddenStates.ApplyCostOperation(
                                sourceIsHost,
                                index,
                                costOperation))
                            {
                                if (state.CostOperations == null)
                                    state.CostOperations = new List<string>();
                                state.CostOperations.Add(costOperation);
                            }
                        }
                        // ⚠️ attachTarget 不是「卡索引」，而是 MakeAttachTarget(:161063) 写的
                        // **技能发布序号**（EffectSkillPublicCount / _attachMsg）。而且
                        // RegisterSpellboost(:164545)、RegisterCostChangeCard(:161561) 的
                        // MakeSendData 也都会带上它 —— 它们带的是**自己这个技能**的序号，
                        // 与「这张卡身上附着着哪些技能」毫无关系。
                        //
                        // 旧代码不看寄存器种类，见到 attachTarget 就当附着技能累积，于是
                        // 一次 「-4 费」或「+1 spellboost」都会被记成一次「附着」，
                        // 一张牌打出时被写成 attachTarget=25,30,33,46,49,52,58（7 个序号），
                        // 接收端把它当 7 个附着技能去找，必然找不到 —— 附着效果静默丢失。
                        //
                        // 只有 RegisterAttach 会写 other（"o"/"l"，:161171/:161184），
                        // 那是它唯一的身份标记，用它做判据。
                        bool isAttachRegister = payload["other"] != null;
                        if (persistSpellboost && senderOwned && isAttachRegister &&
                            TryGetString(payload["attachTarget"], out string attachToken))
                        {
                            // 附着技能必须跨消息留存：这条消息里这张牌多半还是暗置的
                            // （states 循环随后会因 FindKnownCard==null 跳过它），
                            // 等它日后揭示时那条消息里没有 attach 寄存器。
                            if (isRemove)
                            {
                                if (hiddenStates.RemoveAttachToken(sourceIsHost, index, attachToken))
                                {
                                    Plugin.Logger.LogWarning(
                                        $"[HiddenAlterBridge] {uri} 附着技能移除 " +
                                        $"{(sourceIsHost ? "host" : "guest")} 索引 {index} => {attachToken} " +
                                        "（接收端无「摘除已附着技能」字段，此处只撤销服务端记录）");
                                }
                            }
                            else if (hiddenStates.ApplyAttachToken(sourceIsHost, index, attachToken))
                            {
                                Plugin.Logger.LogInfo(
                                    $"[HiddenAlterBridge] {uri} 记录附着技能 token " +
                                    $"{(sourceIsHost ? "host" : "guest")} 索引 {index} => {attachToken}");
                            }
                        }
                        if (persistSpellboost && senderOwned)
                        {
                            foreach (string key in new[] { "atk", "life" })
                            {
                                if (TryGetString(payload[key], out string combatOperation))
                                {
                                    hiddenStates.ApplyCombatOperation(
                                        sourceIsHost,
                                        index,
                                        key,
                                        combatOperation);
                                }
                            }
                        }

                        // clan / tribe / unionburst 与 spellboost/cost/combat/attach 同族，
                        // 同样必须**跨消息留存**（2026-10-10 普查补齐）。否则暗置卡上的
                        // 阵营/种族/连携变更会在它日后被打出（揭示）时丢失——因为
                        // states 循环对仍暗置的卡只保留 spellboost，而恢复循环也只恢复
                        // spellboost/cost/combat/attach。值取自 ApplyRegister 刚解析出的
                        // state（tribe 为 replace 优先、否则最后一次 add）。
                        if (persistSpellboost && senderOwned)
                        {
                            if (state.Clan.HasValue)
                                hiddenStates.ApplyClan(sourceIsHost, index, state.Clan.Value);
                            string tribeValue = ResolveTribeValue(state);
                            if (tribeValue != null)
                                hiddenStates.ApplyTribe(sourceIsHost, index, tribeValue);
                            if (state.Unionburst.HasValue)
                                hiddenStates.ApplyUnionburst(
                                    sourceIsHost, index, state.Unionburst.Value);
                            // 2026-10-17：私有计数同族，也必须跨消息留存。
                            if (state.SkyboundArt.HasValue)
                                hiddenStates.ApplySkyboundArt(
                                    sourceIsHost, index, state.SkyboundArt.Value);
                            if (state.SetChantCount.HasValue)
                                hiddenStates.ApplySetChantCount(
                                    sourceIsHost, index, state.SetChantCount.Value);
                        }
                    }
                }
            }

            // First restore state accumulated by earlier messages to cards the
            // revealer made public in this message (notably playIdx).
            JArray knownList = message["knownList"] as JArray;
            int touched = 0;
            if (knownList != null)
            {
                for (int i = 0; i < knownList.Count; i++)
                {
                    JObject entry = knownList[i] as JObject;
                    if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry))
                        continue;

                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                    {
                        bool hasSpellboost = hiddenStates.TryGetSpellboost(
                            sourceIsHost,
                            index,
                            out int spellboost);
                        bool hasCost = hiddenStates.HasCostOperations(sourceIsHost, index);
                        bool hasCombat = hiddenStates.TryGetCombatState(
                            sourceIsHost,
                            index,
                            out int? addAtk,
                            out int? setAtk,
                            out int? addLife,
                            out int? setLife);
                        // clan / tribe / unionburst 与上面同族，也跨消息恢复（2026-10-10
                        // 普查补齐）：变更发生在更早的消息（那时这张牌还暗置，states
                        // 循环把它整条丢弃），本条只是揭示。本循环先跑、states 循环后跑，
                        // 所以若本条也有新变更，会被 WriteState 覆盖成更新值。
                        bool hasClan = hiddenStates.TryGetClan(sourceIsHost, index, out int persistedClan);
                        bool hasTribe = hiddenStates.TryGetTribe(sourceIsHost, index, out string persistedTribe);
                        bool hasUnionburst = hiddenStates.TryGetUnionburst(sourceIsHost, index, out _);
                        bool hasSkyboundArt = hiddenStates.TryGetSkyboundArt(sourceIsHost, index, out _);
                        bool hasSetChantCount = hiddenStates.TryGetSetChantCount(sourceIsHost, index, out int persistedSetChantCount);
                        // 附着技能同样跨消息恢复：本消息只是揭示，附着发生在上一条消息
                        // （那时这张牌还暗置，states 循环跳过了它）。条目上还没有
                        // attachTarget 时才写，避免覆盖本消息 states 循环的更新。
                        bool wroteAttach = false;
                        if (entry["attachTarget"] == null &&
                            hiddenStates.TryGetAttachTokens(sourceIsHost, index, out string attachTokens))
                        {
                            entry["attachTarget"] = attachTokens;
                            wroteAttach = true;
                            Plugin.Logger.LogInfo(
                                $"[HiddenAlterBridge] 恢复附着技能 " +
                                $"{(sourceIsHost ? "host" : "guest")} 索引 {index} => {attachTokens}");
                        }
                        if (hasSpellboost || hasCost || hasCombat || wroteAttach ||
                            hasClan || hasTribe || hasUnionburst ||
                            hasSkyboundArt || hasSetChantCount)
                        {
                            if (hasSpellboost)
                            {
                                WriteSpellboostState(
                                    entry,
                                    sourceIsHost,
                                    index,
                                    spellboost,
                                    identities,
                                    hiddenStates,
                                    acceleratedPlayIndex);
                            }
                            else
                            {
                                if (hasCost)
                                {
                                    WriteCostState(
                                        entry,
                                        sourceIsHost,
                                        index,
                                        identities,
                                        hiddenStates,
                                        null,
                                        acceleratedPlayIndex);
                                }
                            }
                            if (hasCombat)
                                WriteCombatState(entry, addAtk, setAtk, addLife, setLife);
                            if (hasClan)
                                entry["clan"] = persistedClan;
                            if (hasTribe)
                                entry["tribe"] = persistedTribe;
                            // unionburst / skyboundArt 是**累加**语义（接收端
                            // UnionBurstCountAddModifier / SkyboundArtCountAddModifier
                            // 都是 +=），账本却是累计值 —— 必须投增量，否则同一张卡
                            // 投两次就扣两次。详见 WriteUnionburstDelta 注释。
                            if (hasUnionburst)
                                WriteUnionburstDelta(entry, sourceIsHost, index, hiddenStates);
                            if (hasSkyboundArt)
                                WriteSkyboundDelta(entry, sourceIsHost, index, hiddenStates);
                            // setChantCount 是**一次性**投影（接收端会再挂一个
                            // ChantCountSetModifier，重复投递 = 吟唱值成倍增长）。
                            // 所以不走 WriteState，而是从这里按「值真的变了」结算一次。
                            if (hasSetChantCount)
                                WriteChantProjection(entry, sourceIsHost, index, hiddenStates);
                            touched++;
                        }
                    }
                }
            }

            foreach (var pair in states)
            {
                int index = pair.Key;
                AlterState state = pair.Value;

                JObject entry = FindKnownCard(knownList, index);
                if (entry == null)
                {
                    // Spellboost is allowed to cross the hidden boundary by
                    // index. CardId stays absent, so the opponent learns no
                    // identity; NetworkBattleData routes it to
                    // SetPrivateCardSpellboost on the existing dummy card.
                    if (!state.Spellboost.HasValue)
                        continue;
                    // 2026-10-09：只为登记表里确实还存在的索引建匿名条目。指向一个
                    // 早已离开手牌/牌堆的索引时，接收端 SetPrivateCardSpellboost 查
                    // 不到 dummy 卡就静默返回——条目纯属噪声，还会在诊断日志里堆出
                    // 一串无从核对的 cardId=0（丝碧涅局实测一次 6 条）。
                    if (!identities.TryGetZone(sourceIsHost, index, out _))
                        continue;
                    if (knownList == null)
                    {
                        knownList = new JArray();
                        message["knownList"] = knownList;
                    }
                    entry = CreatePrivateStateCard(index);
                    knownList.Add(entry);
                }

                WriteState(entry, state);
                if (state.Spellboost.HasValue)
                {
                    WriteSpellboostState(
                        entry,
                        sourceIsHost,
                        index,
                        state.Spellboost.Value,
                        identities,
                        hiddenStates,
                        acceleratedPlayIndex);
                }
                if (state.CostOperations != null)
                    WriteCostState(
                        entry,
                        sourceIsHost,
                        index,
                        identities,
                        hiddenStates,
                        null,
                        acceleratedPlayIndex);
                if (hiddenStates.TryGetCombatState(
                        sourceIsHost,
                        index,
                        out int? persistedAddAtk,
                        out int? persistedSetAtk,
                        out int? persistedAddLife,
                        out int? persistedSetLife))
                {
                    WriteCombatState(
                        entry,
                        persistedAddAtk,
                        persistedSetAtk,
                        persistedAddLife,
                        persistedSetLife);
                }
                if (state.SetChantCount.HasValue)
                    WriteChantProjection(entry, sourceIsHost, index, hiddenStates);
                if (state.Unionburst.HasValue)
                    WriteUnionburstDelta(entry, sourceIsHost, index, hiddenStates);
                if (state.SkyboundArt.HasValue)
                    WriteSkyboundDelta(entry, sourceIsHost, index, hiddenStates);
                touched++;
            }

            // Once a card is public, its state is now carried by the actual
            // client card object. Drop the hidden copy so a future index reuse
            // cannot inherit stale modifiers. Anonymous cardId==0 entries stay
            // alive because the card is still hidden.
            if (knownList != null)
            {
                for (int i = 0; i < knownList.Count; i++)
                {
                    JObject entry = knownList[i] as JObject;
                    if (entry == null || !BattleMessageSemantics.IsSenderOwned(entry))
                        continue;
                    bool isOpen = BattleMessageSemantics.TryGetInt(entry["is_open"], out int open) && open == 1;
                    bool hasIdentity = BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) && cardId > 0;
                    if (!isOpen && !hasIdentity)
                        continue;
                    foreach (int index in BattleMessageSemantics.EnumerateIndexes(entry))
                        hiddenStates.Clear(sourceIsHost, index);
                }
            }

            return touched;
        }

        private static void ApplyRegister(JObject payload, AlterState state)
        {
            // atk/life: "a+N" → add, "s+N" → set
            ApplyOffense(payload, "atk", state, isAtk: true);
            ApplyOffense(payload, "life", state, isAtk: false);

            // clan: scalar override
            if (BattleMessageSemantics.TryGetInt(payload["clan"], out int clan))
                state.Clan = clan;

            // tribe: "sN" → replace, "aN" → add
            if (TryGetString(payload["tribe"], out string tribeStr))
            {
                if (tribeStr.StartsWith("s") && TryParseInt(tribeStr.Substring(1), out int tribeReplace))
                    state.TribeReplace = tribeReplace;
                else if (tribeStr.StartsWith("a") && TryParseInt(tribeStr.Substring(1), out int tribeAdd))
                {
                    if (state.TribeAdd == null)
                        state.TribeAdd = new List<int>();
                    state.TribeAdd.Add(tribeAdd);
                }
            }

            // unionburst: "a+N" → absolute (receiver UnionBurstCount is absolute)
            //
            // 2026-10-17：再加上 "sN"（绝对值）。原生 RegisterChangeUnionBurstCount(:161296)
            // 只在目标**不是手牌自身**时才发（NetworkSkill_change_union_burst_count:69828
            // 显式跳过 SkillTargetHandSelfFilter），于是「这张卡在手里，每使用一张卡
            // 连携-1」这条最常见的连携递减在转发式服务器下**完全收不到**。
            // 客户端补丁用 s 前缀把它补回来，值与原生同义（累计减少量）。
            if (TryGetString(payload["unionburst"], out string unionburstStr))
            {
                string raw = unionburstStr.StartsWith("s", StringComparison.Ordinal)
                    ? unionburstStr.Substring(1)
                    : unionburstStr.TrimStart('a').TrimStart('+');
                if (BattleMessageSemantics.TryGetInt(raw, out int unionburst))
                    state.Unionburst = unionburst;
            }

            // skyboundArt / setChantCount: "sN" → 绝对值（2026-10-17 新增）。
            // 接收端字段 semantics：
            //   skyboundArt  = 累计减少次数（InheritedSkillValue 对两个计数各补 -value）
            //   setChantCount = 当前吟唱值（ChantCountSetModifier）
            if (TryGetString(payload["skyboundArt"], out string skyboundStr))
            {
                string raw = skyboundStr.TrimStart('s');
                if (BattleMessageSemantics.TryGetInt(raw, out int skybound))
                    state.SkyboundArt = skybound;
            }

            if (TryGetString(payload["setChantCount"], out string chantStr))
            {
                string raw = chantStr.TrimStart('s');
                if (BattleMessageSemantics.TryGetInt(raw, out int chant))
                    state.SetChantCount = chant;
            }

            // 2026-10-09 普查修正：`other` 绝不能并入 attachTarget。
            //
            // RegisterAttach 的 `other` 值是计时标记 "o"（OnOther）/ "l"（OnWhenDestroy），
            // 接收端的 NetworkParameter 枚举里根本没有 other，没有任何字段消费它。
            // 真正给接收端重建附着技能用的是同一个载荷里的 `attachTarget`
            // （RegisterAlter.MakeAttachTarget：PublishedActiveSkillCount 数字，或
            // "baseCardId|skillIdx|isEvol" 日志码）。
            //
            // 以前这里把 other 的值也 Add 进 AttachTarget，于是写出去的是 "o,5" 这种串。
            // 而 ReplaceReceivedCard.AddAttachedSkill / ReplaceBuffInfoList /
            // InheritedAffiliation 三个消费点在遇到既不是整数、也不含 '|' 的 token 时会
            // 直接 break/return —— 排在 "o" 后面的真实 attachTarget 被整条丢掉，隐藏卡
            // 揭示后附着技能（光环层）就没了。other 只做诊断记录，不入 attachTarget。
            if (TryGetString(payload["other"], out string other))
                state.Other = other;
        }

        /// <summary>
        /// 判定「移除」寄存器。payload["type"] 的值是 <b>字符串</b> "add"/"del"
        /// （RegisterAttach / RegisterCostChangeCard 用
        /// <c>ActionBaseParameter.add|del.ToString()</c> 写入），不是整数。以前这里用
        /// <c>BattleMessageSemantics.TryGetInt(payload["type"])</c> 判定，int.TryParse("del") 恒为 false，
        /// 于是 del 全被当成 add：费用修正到期被再累加一条、附着技能停止被当成重新附着。
        /// </summary>
        private static bool IsRemoveRegister(JObject payload)
        {
            return TryGetString(payload["type"], out string type) &&
                string.Equals(type, "del", StringComparison.Ordinal);
        }

        private static void ApplyOffense(JObject payload, string key, AlterState state, bool isAtk)
        {
            if (!TryGetString(payload[key], out string raw))
                return;

            bool isAdd = raw.StartsWith("a");
            bool isSet = raw.StartsWith("s");
            if (!isAdd && !isSet)
                return;

            string numPart = raw.Substring(1).TrimStart('+');
            if (!TryParseInt(numPart, out int value))
                return;

            if (isAtk)
            {
                if (isAdd)
                    state.AddAtk = (state.AddAtk ?? 0) + value;
                else
                {
                    state.SetAtk = value;
                    state.AddAtk = null;
                }
            }
            else
            {
                if (isAdd)
                    state.AddLife = (state.AddLife ?? 0) + value;
                else
                {
                    state.SetLife = value;
                    state.AddLife = null;
                }
            }
        }

        /// <summary>
        /// 把 AlterState 里累积的 tribe 变更解析成**接收端期望的单值字符串**：
        /// replace("sN") 优先，否则取最后一次 add("aN")。返回 null 表示没有变更。
        /// 接收端 ReplaceReceivedCard 用 CardParameter.CreateTribeList(Tribe) 解析该串
        /// 并做 CHANGE 替换，所以字符串/数字两种 JSON 形态都接受（都走 ToString()）。
        /// 供 WriteState（写条目）与持久化（写 HiddenCardStateRegistry）共用，保证一致。
        /// </summary>
        private static string ResolveTribeValue(AlterState state)
        {
            if (state.TribeReplace.HasValue)
                return state.TribeReplace.Value.ToString();
            if (state.TribeAdd != null && state.TribeAdd.Count > 0)
                return state.TribeAdd[state.TribeAdd.Count - 1].ToString();
            return null;
        }

        private static void WriteState(JObject entry, AlterState state)
        {
            // Receiver expects addAtk/setAtk (not "atk"). ReplaceReceivedCard:212-213
            // calls AddSetModifier before InheritedAddParameterBuff, so set takes
            // precedence over add. We write both if present; receiver will apply
            // set first, then add.
            if (state.SetAtk.HasValue)
                entry["setAtk"] = state.SetAtk.Value;
            if (state.AddAtk.HasValue)
                entry["addAtk"] = state.AddAtk.Value;

            if (state.SetLife.HasValue)
                entry["setLife"] = state.SetLife.Value;
            if (state.AddLife.HasValue)
                entry["addLife"] = state.AddLife.Value;

            if (state.Clan.HasValue)
                entry["clan"] = state.Clan.Value;

            // tribe: receiver expects a single value. If replace is set, use it;
            // otherwise serialize adds as comma-separated (receiver parses).
            string tribeValue = ResolveTribeValue(state);
            if (tribeValue != null)
                entry["tribe"] = tribeValue;

            if (state.Spellboost.HasValue)
                entry["spellboost"] = state.Spellboost.Value;

            if (state.Unionburst.HasValue || state.SkyboundArt.HasValue)
            {
                // 这两个字段由 WriteUnionburstDelta / WriteSkyboundDelta 按「增量」
                // 投影，不能在这里写累计值：接收端的 modifier 是累加的。
            }

            // ★ setChantCount **不写进 knownList**（2026-10-17 修正）。
            //
            // 吟唱计数走的是原生 orderList 的 `setChantCount` 寄存器，那是**一次性**
            // 指令（ChantCountSetModifier），接收端在本条报文里就会消费。上一版把它
            // 也当成「隐藏状态」持久化并往 knownList 条目上写，等于**同一条指令被
            // 投递两次**（通道不同、语义相同），接收端于是把吟唱值多应用了若干次。
            // 实测（房间 656454）：双端 battleCode 的 key3 相差恰好 22 = 2 × 11，
            // 而 key3 里吟唱的权重正是 11 —— 即某张战场卡的 ChantCount 两端差 2。
            // 服务端在这里唯一该做的是**不插手**：原生怎么发就怎么传。
            // 注意：attachTarget 不在这里写。附着技能由
            // HiddenCardStateRegistry 跨消息持久化，在 Inject 的 knownList 循环里统一
            // 落到条目上；这里再写一次会只带本消息新增的 token，把之前累积的挤掉。
        }

        private static JObject FindKnownCard(JArray knownList, int index)
        {
            if (knownList == null)
                return null;

            // knownList entries before isSelf flip have isSelf=1 (sender-owned).
            // We're running before the flip, so we look for isSelf=1.
            for (int i = 0; i < knownList.Count; i++)
            {
                JObject entry = knownList[i] as JObject;
                if (entry == null)
                    continue;

                if (!BattleMessageSemantics.IsSenderOwned(entry))
                    continue;

                // idx can be array or scalar.
                foreach (int entryIndex in BattleMessageSemantics.EnumerateIndexes(entry))
                {
                    if (entryIndex == index)
                        return entry;
                }
            }
            return null;
        }

        /// <summary>
        /// 把「尚未投影」的吟唱值写进 knownList 条目，**一条消息最多一次**。
        ///
        /// 为什么不能像 cost / skyboundArt 那样无条件按账本重写：接收端对
        /// <c>setChantCount</c> 的消费是
        /// <c>receivedCard.SkillApplyInformation.GiveChantCount(new ChantCountSetModifier(v))</c>
        /// —— 再挂一个 modifier，不是覆盖。同值投 n 次，吟唱值就是 n×v。
        /// （2026-10-17 房间 656454 实测：双端 battleCode 的 key3 差 22 = 2 × 11，
        /// 11 是 key3 里吟唱的权重，即某张战场卡两端吟唱差 2。）
        ///
        /// 因此账本里分「最新值」与「已投影值」两份，本方法只在两者不同时写一次并结算。
        ///
        /// 多索引条目（idx 是数组）无法表达「每张牌各自不同的吟唱值」，直接跳过：
        /// 下一条带该卡的报文还会再试一次，不会永久丢失。
        /// </summary>
        private static void WriteChantProjection(
            JObject entry,
            bool sourceIsHost,
            int index,
            HiddenCardStateRegistry hiddenStates)
        {
            if (entry == null || hiddenStates == null)
                return;

            int count = 0;
            int only = 0;
            foreach (int entryIndex in BattleMessageSemantics.EnumerateIndexes(entry))
            {
                count++;
                only = entryIndex;
            }
            if (count != 1 || only != index)
                return;

            if (!hiddenStates.TryConsumeChantProjection(sourceIsHost, index, out int value))
                return;

            entry["setChantCount"] = value;
            Plugin.Logger.LogInfo(
                $"[HiddenAlterBridge] 吟唱投影 {(sourceIsHost ? "host" : "guest")} " +
                $"索引 {index} => {value}");
        }

        /// <summary>
        /// 投影「自上次投影以来新增的连携减少量」。
        ///
        /// 接收端消费 unionburst 的唯一路径是
        /// <c>receivedCard.SkillApplyInformation.GiveUnionBurstCount(
        ///     new UnionBurstCountAddModifier(-_unionBurstCount))</c>
        /// 而 <c>UnionBurstCountAddModifier.CalcUnionBurstCount</c>(:56326) 是
        /// <c>unionBurstCount += UnionBurstCount</c> —— **累加**，没有覆盖入口
        /// （<c>IsClearBeforeModifier</c> 只是接口字段，getter 里并不用它）。
        ///
        /// 所以：
        ///   · 账本记累计减少量 L（客户端报绝对值，天然幂等）；
        ///   · 每条报文只投 L - 已投影值 的**增量**；
        ///   · 投完即结算，同一张卡同一条累计值绝不会被投第二次。
        ///
        /// 若直接投累计值，一张牌被投影 n 次，接收端的连携就会从 10 一路扣到
        /// 10 - nL，而真实值是 10 - L —— 表现为「对手那边这张牌的连携永远不够」。
        /// </summary>
        private static void WriteUnionburstDelta(
            JObject entry,
            bool sourceIsHost,
            int index,
            HiddenCardStateRegistry hiddenStates)
        {
            if (entry == null || hiddenStates == null)
                return;
            if (!hiddenStates.TryConsumeUnionburstDelta(sourceIsHost, index, out int delta))
                return;

            entry["unionburst"] = delta;
            Plugin.Logger.LogInfo(
                $"[HiddenAlterBridge] 连携投影 {(sourceIsHost ? "host" : "guest")} " +
                $"索引 {index} => -{delta}（增量）");
        }

        /// <summary>
        /// 投影「自上次投影以来新增的奥义/解放奥义减少量」。语义与
        /// <see cref="WriteUnionburstDelta"/> 完全一致：接收端
        /// <c>SkyboundArtCountAddModifier.CalcSkyboundArtCount</c>(:56355) 也是 += 。
        /// </summary>
        private static void WriteSkyboundDelta(
            JObject entry,
            bool sourceIsHost,
            int index,
            HiddenCardStateRegistry hiddenStates)
        {
            if (entry == null || hiddenStates == null)
                return;
            if (!hiddenStates.TryConsumeSkyboundDelta(sourceIsHost, index, out int delta))
                return;

            entry["skyboundArt"] = delta;
            Plugin.Logger.LogInfo(
                $"[HiddenAlterBridge] 奥义投影 {(sourceIsHost ? "host" : "guest")} " +
                $"索引 {index} => -{delta}（增量）");
        }

        private static void WriteCombatState(
            JObject entry,
            int? addAtk,
            int? setAtk,
            int? addLife,
            int? setLife)
        {
            if (setAtk.HasValue)
                entry["setAtk"] = setAtk.Value;
            if (addAtk.HasValue)
                entry["addAtk"] = addAtk.Value;
            if (setLife.HasValue)
                entry["setLife"] = setLife.Value;
            if (addLife.HasValue)
                entry["addLife"] = addLife.Value;
        }

        private static JObject CreatePrivateStateCard(int index)
        {
            return new JObject
            {
                ["idx"] = index,
                ["isSelf"] = 1,
                ["is_open"] = 0
            };
        }

        private static void WriteSpellboostState(
            JObject entry,
            bool sourceIsHost,
            int index,
            int spellboost,
            CardIdentityRegistry identities,
            HiddenCardStateRegistry hiddenStates,
            int skipCostIndex = -1)
        {
            entry["spellboost"] = spellboost;

            // A cost on an anonymous card would be ignored by the stock
            // CardId==0 receive branch. Add it only when this entry is already
            // revealing the identity, which is also when play legality needs
            // the receiver's actual card cost to be correct.
            WriteCostState(
                entry, sourceIsHost, index, identities, hiddenStates, spellboost, skipCostIndex);
        }

        private static void WriteCostState(
            JObject entry,
            bool sourceIsHost,
            int index,
            CardIdentityRegistry identities,
            HiddenCardStateRegistry hiddenStates,
            int? explicitSpellboost = null,
            int skipCostIndex = -1)
        {
            // 2026-10-09 实测（丝碧涅修好之后）：激奏 / 结晶打出的卡绝不能投影 cost。
            // 接收端 MakeReceiveCardDataList 把 knownList[0].CardId 换回
            // transformBeforeCardId（原卡）再建卡，而 OperateReceiveChecker 的费用闸门是
            //     CalcFixedUseCost(Pp) >= Cost  →  "accelerated CostError"  →  整条被拒
            // CalcFixedUseCost 只在 _fixedUsePP < Cost 时才返回激奏费用
            // （BattleCardBase:1929），即卡的费用必须**大于**激奏费用。
            // 我们若把法强减费 / 费用操作后的 cost 写进去，接收端
            // ReplaceReceivedCard.CopyDataToActualCard 会 AddCostModifier(CostSetModifier(cost))
            // 把费用压到激奏费用，于是 1 >= 1 成立 → 打出被拒。
            // 实测对照：同局 idx15（cost 未写，mutationAfterCost=-1）result=True；
            //           idx9（cost=1）result=False。费用是打出卡在接收端的唯一差异来源。
            if (index == skipCostIndex)
            {
                Plugin.Logger.LogInfo(
                    $"[HiddenAlterBridge] 激奏/结晶打出卡索引 {index} 跳过 cost 投影" +
                    "（否则接收端 accelerated CostError）");
                return;
            }

            if (!BattleMessageSemantics.TryGetInt(entry["cardId"], out int cardId) || cardId <= 0)
                return;

            int spellboost;
            if (explicitSpellboost.HasValue)
                spellboost = explicitSpellboost.Value;
            else if (hiddenStates == null ||
                     !hiddenStates.TryGetSpellboost(sourceIsHost, index, out spellboost))
                spellboost = 0;

            // 按条目**自己声明**的 cardId 取费用，而不是按索引查登记表。
            // 登记表里的索引身份在变身 / 结晶 / 激奏之后会领先于条目（先插
            // metamorphose，条目随后才被改写或有意保持原样），按索引取会把另一张卡
            // 的费用写进来，直接顶到 OperateReceiveChecker 的费用闸门上。
            // 详见 CardIdentityRegistry.TryGetBaseCostByCardId 的注释。
            if (identities.TryResolve(sourceIsHost, index, out int registryCardId) &&
                registryCardId > 0 && registryCardId != cardId)
            {
                Plugin.Logger.LogWarning(
                    $"[HiddenAlterBridge] {(sourceIsHost ? "host" : "guest")} 索引 {index} " +
                    $"登记表身份 {registryCardId} 与条目 cardId {cardId} 不一致——" +
                    $"费用按条目 cardId 投影（按索引取会写到另一张卡的费用）");
            }

            int cost;
            if (!identities.TryGetSpellboostAdjustedCostByCardId(cardId, spellboost, out cost) &&
                !identities.TryGetBaseCostByCardId(cardId, out cost))
                return;

            int declaredCost = cost;
            var operations = new List<string>();
            if (hiddenStates != null)
            {
                foreach (string operation in hiddenStates.GetCostOperations(sourceIsHost, index))
                {
                    operations.Add(operation);
                    cost = ApplyCostOperation(cost, operation);
                }
            }
            entry["cost"] = cost;

            // 费用是接收端 IsPlayCard(:107813) 唯一的判据输入，投错了就是「整条动作被丢弃」。
            // 只在真的有费用变更时打一行，能一眼看出「基值 + 哪几条操作 = 最终费用」。
            if (operations.Count > 0)
            {
                Plugin.Logger.LogInfo(
                    $"[HiddenAlterBridge] 费用投影 {(sourceIsHost ? "host" : "guest")} " +
                    $"索引 {index}（{cardId}）：基值 {declaredCost} " +
                    $"+ [{string.Join(",", operations.ToArray())}] => {cost}");
            }
        }

        private static int ApplyCostOperation(int current, string operation)
        {
            if (string.IsNullOrEmpty(operation))
                return current;
            char kind = operation[0];
            if (!int.TryParse(operation.Substring(1).TrimStart('+'), out int value))
                return current;
            switch (kind)
            {
                case 'a':
                    return Math.Max(0, current + value);
                case 's':
                    return Math.Max(0, value);
                case 'd':
                    return Math.Max(0, (current + 1) / 2);
                case 'D':
                    return Math.Max(0, current / 2);
                default:
                    return current;
            }
        }

        /// <summary>
        /// 报文里有没有成对的 mutation 字段——这才是接收端判定
        ///「激奏 / 结晶打出」的依据。
        ///
        /// <c>NetworkBattleReceiver.ReceiveData.IsAcceleratedOrCrystallize</c> 由
        /// <c>MakeReceiveCardDataList</c> 里的那段**全局一次性**契约点亮：
        /// <c>transformBeforeCardId</c> 与 <c>mutationAfterCardId</c> 成对出现时，
        /// 接收端才会把 list[0] 的 CardId 换回原卡、并按变形后的卡重建。
        /// 服务端只要照着同一对字段判断，就与接收端逐字一致。
        /// </summary>
        private static bool HasMutationPair(JObject message)
        {
            if (message == null)
                return false;
            BattleMessageSemantics.TryGetInt(message["transformBeforeCardId"], out int before);
            BattleMessageSemantics.TryGetInt(message["mutationAfterCardId"], out int after);
            return before > 0 && after > 0;
        }

        /// <summary>
        /// 本条消息是不是「激奏 / 结晶」打出，是则返回 playIdx，否则 -1。
        ///
        /// 判据与接收端 <c>NetworkBattleReceiver.ReceiveData.IsAcceleratedOrCrystallize</c>
        /// 逐字一致：<c>keyAction</c> 列表里出现 <c>type == "Accelerated" / "Crystallize"</c>。
        ///
        /// 用途：这张卡在接收端会被换回原卡重建，并且要过 <c>OperateReceiveChecker</c>
        /// 的费用闸门，因此不能给它投影 cost（见 <see cref="WriteCostState"/>）。
        /// </summary>
        private static int ResolveAcceleratedPlayIndex(JObject message)
        {
            if (message == null)
                return -1;
            if (!BattleMessageSemantics.TryGetInt(message["playIdx"], out int playIndex) || playIndex <= 0)
                return -1;

            // ⚠️ 判据必须与揭示侧（HiddenCardRevealer.UpgradeResolvedPlay）**完全一致**：
            // keyAction 里有 Accelerated/Crystallize，**或** 带指向 playIdx 的
            // metamorphose 寄存器。以前这里只查 keyAction，而揭示侧用的是 OR 判据——
            // 一旦 keyAction 判据未命中（但 metamorphose 在），就会出现「揭示按激奏
            // 改写、cost 却照投影」的不对称：接收端费用闸门 `CheckConditionFixedUseCost`
            // / `CalcFixedUseCost >= Cost` 因此拒绝整条打出 → 双方失步
            // （2026-10-10 实测：客机激奏 109511010 被主机拒，`[Consistency]` 抓到失步）。
            bool byKeyAction = BattleMessageSemantics.IsAcceleratedOrCrystallizePlay(message);

            // ⚠️ 这里曾经用「指向 playIdx 的 metamorphose 寄存器」当第二个子判据，
            // 结果把**普通变身**也判成了激奏/结晶：
            //
            //   激奏判据 playIdx=5: keyAction=False, metamorphose=True → acceleratedPlayIndex=5
            //   激奏/结晶打出：打出卡改写为变形后卡号 idx 5 => 900733041（原 128733011）
            //
            // 卡本体打出（没有 Accelerated/Crystallize 声明）只因为带变身效果，就被
            // 当成结晶改写卡号，费用闸门 `CheckConditionFixedUseCost` /
            // `CalcFixedUseCost >= Cost` 于是被套到本体打出上 —— 玩家看到的就是
            // 「明明用的是卡本体，对面却显示用了结晶」，而这违反费用原理
            // （结晶只在费用不足以支付本体时才可用）。房间 656454 实测。
            //
            // 判据必须**以接收端实际使用的东西为准**：接收端判
            // `IsAcceleratedOrCrystallize` 看的是 mutation 字段对
            // （transformBeforeCardId + mutationAfterCardId），不是寄存器。
            bool byMutation = HasMutationPair(message);
            int result = (byKeyAction || byMutation) ? playIndex : -1;
            // 诊断：把两个子判据的取值打出来，复测时一眼可见「为什么跳过 / 没跳过」。
            Plugin.Logger.LogInfo(
                $"[HiddenAlterBridge] 激奏判据 playIdx={playIndex}: " +
                $"keyAction={byKeyAction}, mutationPair={byMutation} → acceleratedPlayIndex={result}");
            return result;
        }

        private static bool TryParseInt(string value, out int result)
        {
            result = 0;
            return value != null && int.TryParse(value, out result);
        }

        private static bool TryGetString(JToken value, out string result)
        {
            result = null;
            if (value == null || value.Type == JTokenType.Null)
                return false;
            result = value.ToString();
            return !string.IsNullOrEmpty(result);
        }

        private sealed class AlterState
        {
            // atk/life: add/set are separate (receiver applies set first, then add)
            public int? AddAtk;
            public int? SetAtk;
            public int? AddLife;
            public int? SetLife;

            public int? Clan;
            public int? TribeReplace;  // "sN"
            public List<int> TribeAdd; // "aN"

            public int? Spellboost;    // absolute
            public List<string> CostOperations;
            public int? Unionburst;    // absolute

            // 2026-10-17：手牌私有计数（绝对值）。
            public int? SkyboundArt;   // 奥义/解放奥义累计减少次数
            public int? SetChantCount; // 当前吟唱值

            // RegisterAttach 的 other（"o"/"l"）计时标记。接收端无对应字段，仅留作诊断。
            public string Other;
        }
    }
}
