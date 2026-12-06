using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Shadowbus;

/// <summary>
/// Read-only diagnostics for the receive side of hidden-card resolution.
///
/// The relay has been shown to emit a correct knownList - the injected
/// index/cardId pairs match the dealt deck, and knownListOpen counts the
/// entries that carry an identity. Yet a deck-self summon (119631020) still
/// fails to render on the opponent intermittently, which places the fault
/// after the message arrives.
///
/// The prime suspect is ReplaceReceivedCard.SearchForDummyCardInHandAndDeck.
/// It resolves the placeholder with SingleOrDefault over DeckCardList, so a
/// duplicated index throws and a missing index yields null; ReplaceCard then
/// returns null. These hooks record which of those happened, and what the
/// receiver's zones looked like at that moment.
///
/// 2026-10-09 修正一处误读：null 并不等于「揭示被丢弃」。ReplaceCard 的搜索范围
/// 只有 Deck/Hand/Cemetery/Necromance/Reserved，**够不到战场**；而 token 与战场卡
/// 的身份变化本来就由接收端自己的技能引擎推导（SkillBaseSummon.CreateSummonedToken
/// 用技能数据里的 tokenId；Skill_metamorphose 直接调 MetamorphoseCard），
/// orderList 是只发不收的通道。所以对「接收端已在战场持有的卡」揭示必然 null，
/// 那是正确结果。判定细节见 ReplaceCardPostfix 的注释。
///
/// This class must never change battle state or control flow. Every hook is
/// a postfix or a prefix with no return value, and every access is guarded.
/// </summary>
public static class BattleHiddenCardDiagnostics
{
    /// <summary>
    /// Reports what the receiver did with each knownList entry, and classifies
    /// every null result instead of leaving it unexplained.
    ///
    /// A null result used to be reported as a bare failure. That was wrong, and
    /// it is what made the effect-summoned token look broken (2026-10-09 丝碧涅
    /// 局): ReplaceReceivedCard.ReplaceCard searches only
    /// Deck -> Hand -> Cemetery -> Necromance -> Reserved, so it can never
    /// resolve a card that the receiver already holds in play. Tokens are
    /// created by the receiver's own skill engine
    /// (SkillBaseSummon.CreateSummonedToken passes the skill's tokenId and lets
    /// the local counter assign the index - orderList is a send-only channel and
    /// no receive-side code reads it), so the reveal entry has nothing to
    /// replace and null is the correct, harmless outcome.
    ///
    /// The three meanings of null must not be conflated, because "reveal
    /// silently dropped" and "reveal never needed" look identical in the log:
    ///   1. the index is in play with the SAME identity - receiver self-built
    ///      it, nothing to do, effect is correct;
    ///   2. the index is in play with a DIFFERENT identity - a genuine desync
    ///      that this reveal cannot repair (same search-range reason), so it is
    ///      reported as an error;
    ///   3. the index is not in play either - the card was never created, which
    ///      is the deck-self-summon failure signature and is also an error.
    ///
    /// Effect correctness outranks not crashing: cases 2 and 3 must be loud.
    /// Read-only: postfix, no state or return change.
    /// </summary>
    [HarmonyPatch(typeof(ReplaceReceivedCard), nameof(ReplaceReceivedCard.ReplaceCard))]
    [HarmonyPostfix]
    private static void ReplaceCardPostfix(
        ReplaceReceivedCard __instance,
        BattlePlayerBase battlePlayer,
        BattleCardBase __result)
    {
        try
        {
            if (!IsNetworkBattle())
                return;

            int index = __instance.CardIdx;
            int cardId = __instance.CardId;
            string zones = DescribeZoneMatches(battlePlayer, index);
            Log(
                $"[HiddenDiag] ReplaceCard idx={index}, cardId={cardId}, " +
                $"result={DescribeCard(__result)}, " +
                $"zones={zones}, {DescribeInPlay(battlePlayer, index)}, " +
                $"player={DescribePlayer(battlePlayer)}");

            if (__result != null)
                return;

            BattleCardBase inPlay = FindInPlayCard(battlePlayer, index);
            if (inPlay == null)
            {
                LogError(
                    $"[HiddenDiag] ReplaceCard idx={index} cardId={cardId} 返回 null，" +
                    $"战场上也没有该索引——接收端既无 dummy 可替换、也没有自建卡，" +
                    $"该卡可能缺失（zones={zones}）。效果正确优先于不崩，请上报本行。");
                return;
            }

            int inPlayId;
            try
            {
                inPlayId = inPlay.CardId;
            }
            catch (Exception exception)
            {
                Log($"[HiddenDiag] ReplaceCard 读取战场卡身份失败：{exception}");
                return;
            }

            if (inPlayId == cardId)
            {
                Log(
                    $"[HiddenDiag] ReplaceCard idx={index} 已在战场且身份一致" +
                    $"（{inPlayId}）——接收端自建，无需替换，效果正常。");
                return;
            }

            LogError(
                $"[HiddenDiag] ReplaceCard idx={index} 战场卡身份不符：战场={inPlayId}，" +
                $"揭示={cardId}。ReplaceCard 够不到战场，这条揭示无法应用——" +
                $"接收端可能带着一张错卡继续。效果正确优先于不崩，请上报本行。");
        }
        catch (Exception exception)
        {
            Log($"[HiddenDiag] ReplaceCard 失败：{exception}");
        }
    }

    /// <summary>
    /// Records the knownList as a whole before any entry is processed, so a
    /// dropped entry can be told apart from an entry that was never sent.
    /// ReplaceReceivedCards runs once per list; a cardId of 0 is the stock
    /// "identity withheld" placeholder and is expected.
    /// </summary>
    [HarmonyPatch(typeof(NetworkBattleData), nameof(NetworkBattleData.BeforeSettingReceiveData))]
    [HarmonyPrefix]
    private static void BeforeSettingReceiveDataPrefix(NetworkBattleData __instance)
    {
        try
        {
            if (!IsNetworkBattle())
                return;

            var receiveData = __instance?.GetReceiveData();
            if (receiveData == null)
                return;

            List<CardDataModel> known = receiveData.knownCardList;
            List<CardDataModel> unapproved = receiveData.unapprovedList;
            if ((known == null || known.Count == 0) &&
                (unapproved == null || unapproved.Count == 0))
            {
                return;
            }

            Log(
                $"[HiddenDiag] receive uri={receiveData.dataUri}, " +
                $"known={DescribeDataModels(known)}, " +
                $"unapproved={DescribeDataModels(unapproved)}");
        }
        catch (Exception exception)
        {
            Log($"[HiddenDiag] BeforeSettingReceiveData 失败：{exception}");
        }
    }

    /// <summary>
    /// The condition gate a deck-self summon must clear on the receiver.
    /// CheckCondition returning false here is what makes the effect silently
    /// not happen, and its verdict depends on the knownList reaching
    /// GetReceiveCardList intact.
    /// </summary>
    [HarmonyPatch(typeof(NetworkExecutionInfoCreator), nameof(NetworkExecutionInfoCreator.CheckCondition))]
    [HarmonyPostfix]
    private static void CheckConditionPostfix(
        NetworkExecutionInfoCreator __instance,
        bool __result)
    {
        try
        {
            if (!IsNetworkBattle())
                return;

            SkillBase skill = __instance?._skill;
            if (skill == null || !(skill.ConditionTargetFilter is SkillTargetDeckSelfFilter))
                return;

            BattleCardBase owner = skill.SkillPrm?.ownerCard;
            if (owner == null || owner.IsPlayer)
                return;

            Log(
                $"[HiddenDiag] CheckCondition deckSelf owner={DescribeCard(owner)}, " +
                $"result={__result}, " +
                $"receiveSkillConditionCheck={__instance._isReceiveSkillConditionCheck}, " +
                $"unapprovedSkill={__instance._isUnapprovedSkill}, " +
                $"playSkill={__instance._playSkill}, notPlaySkill={__instance._notPlaySkill}, " +
                $"receiveCards={DescribeReceiveCardList(owner)}");
        }
        catch (Exception exception)
        {
            Log($"[HiddenDiag] CheckCondition 失败：{exception}");
        }
    }

    /// <summary>
    /// The verdict on the whole PlayActions envelope. A false here drops the
    /// action silently: the card still renders (ReplaceCard already ran), but
    /// the effect never resolves, so the two clients drift.
    ///
    /// For an accelerate/crystallize play the receiver keys on a strict
    /// contract: ReceiveData.IsAcceleratedOrCrystallize (from keyAction)
    /// selects the accelerated branch, and that branch compares
    /// mutationAfterCardId - which MakeReceiveCardDataList took from the first
    /// knownList entry before overwriting it with transformBeforeCardId -
    /// against the card_id targets in the original card's SkillOption. If the
    /// relay hands over the original id instead of the transformed one, the
    /// check fails with "Operate Receive Mutation MistakeID".
    ///
    /// This hook prints the verdict together with all three fields, so
    /// "keyAction never arrived" and "the played card carried the wrong id"
    /// can be told apart. Read-only: postfix, no state or return change.
    /// </summary>
    [HarmonyPatch(typeof(OperateReceiveChecker), nameof(OperateReceiveChecker.IsOperateReceive))]
    [HarmonyPostfix]
    private static void IsOperateReceivePostfix(bool __result)
    {
        try
        {
            if (!IsNetworkBattle())
                return;

            var battleMgr = BattleManagerBase.GetIns() as NetworkBattleManagerBase;
            NetworkBattleReceiver.ReceiveData receiveData =
                battleMgr?.networkBattleData?.GetReceiveData();
            if (receiveData == null ||
                receiveData.dataUri != NetworkBattleDefine.NetworkBattleURI.PlayActions)
            {
                return;
            }

            // Only speak up for the accelerated branch or an outright failure;
            // ordinary successful plays are noise.
            bool accelerated = receiveData.IsAcceleratedOrCrystallize;
            if (!accelerated && __result)
                return;

            CardDataModel playCard = null;
            List<CardDataModel> known = receiveData.knownCardList;
            for (int i = 0; known != null && i < known.Count; i++)
            {
                if (known[i] != null && known[i].Index == receiveData.playCardIndex)
                {
                    playCard = known[i];
                    break;
                }
            }

            string place = "?";
            try
            {
                place = NetworkBattleGenericTool
                    .GetCardPlaceState(battleMgr.BattleEnemy, receiveData.playCardIndex)
                    .ToString();
            }
            catch
            {
                // Best effort only.
            }

            // 攻击动作的闸门与打出完全不同，判据字段也不一样：这里按 actionType
            // 选择要打的那一份，避免两种动作的日志互相稀释。
            string gate =
                receiveData.actionType == NetworkBattleDefine.PlayActionType.ATTACK
                    ? DescribeAttackGate(battleMgr, receiveData)
                    : DescribeCostGate(battleMgr, receiveData.playCardIndex);

            // 判定被拒时把**具体是哪一道闸门关的**打出来。原生只写一句
            // LocalLog 且需要抓原生追踪日志，联机复现时几乎拿不到；这里按
            // IsOperateReceive(158056) 的顺序逐个复算，直接定位到出口。
            string reject = __result
                ? null
                : DescribeRejectReason(battleMgr, receiveData, accelerated);

            Log(
                $"[HiddenDiag] IsOperateReceive result={__result}, " +
                $"actionType={receiveData.actionType}, playIdx={receiveData.playCardIndex}, " +
                $"playCard={(playCard == null ? "null" : playCard.Index + ":" + playCard.CardId)} " +
                $"place={place}, " +
                $"accelerated={accelerated}, " +
                $"keyAction=[{string.Join(",", receiveData.keyActionType.Select(t => t.ToString()).ToArray())}], " +
                $"transformBeforeCardId={receiveData.transformBeforeCardId}, " +
                $"mutationAfterCardId={receiveData.mutationAfterCardId}, " +
                $"mutationAfterCost={receiveData.mutationAfterCost}, " +
                $"playCardCost={(playCard == null ? "-" : playCard.playCardCost.ToString())}, " +
                $"mutationSet={receiveData._isSettingMutationAfterCardId}, " +
                gate +
                (reject == null ? "" : " 拒绝出口=" + reject));
        }
        catch (Exception exception)
        {
            Log($"[HiddenDiag] IsOperateReceive 失败：{exception}");
        }
    }

    /// <summary>
    /// 把每个目标的「声明索引 / isSelf / 本机侧解析到什么 / 对手侧解析到什么」打出来。
    ///
    /// 两端的卡组索引是**各自独立**编号的（实测 host 卡组 1..40、guest 卡组 1..40），
    /// 所以同一个索引号在本机侧与对手侧指向的是**两张不同的卡**，只能靠
    /// <c>TargetData.IsSelf</c> 区分归属。一旦报文里的索引被按错的一侧解析，
    /// 解析出的卡对象就不在 <c>GetSkillUserSelectableTargets</c> 算出的可选集合里，
    /// <c>IsSelectSkillCheck</c>(158224) 的 Contains 判 false —— 这就是「目标闸门」。
    /// </summary>
    private static string DescribeTargets(
        NetworkBattleManagerBase battleMgr,
        List<NetworkBattleReceiver.TargetData> targets)
    {
        if (battleMgr == null || targets == null || targets.Count == 0)
            return "";

        List<string> parts = new List<string>();
        foreach (NetworkBattleReceiver.TargetData target in targets)
        {
            if (target == null)
                continue;
            int index = target.TargetIndex;
            parts.Add(
                $"[idx={index} isSelf={(target.IsSelf ? 1 : 0)} " +
                $"本机侧={DescribeSide(battleMgr, battleMgr.BattlePlayer, index)} " +
                $"对手侧={DescribeSide(battleMgr, battleMgr.BattleEnemy, index)}]");
        }
        return string.Join(" ", parts.ToArray());
    }

    private static string DescribeSide(
        NetworkBattleManagerBase battleMgr, BattlePlayerBase player, int index)
    {
        if (player == null)
            return "?";
        try
        {
            BattleCardBase card =
                NetworkBattleGenericTool.GetIndexToCardBase(battleMgr, player, index);
            if (card == null)
                return "无";
            string place;
            try
            {
                place = NetworkBattleGenericTool.GetCardPlaceState(player, index).ToString();
            }
            catch
            {
                place = "?";
            }
            return $"{card.CardId}@{place}";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>
    /// 复算 <c>OperateReceiveChecker.IsOperateReceive</c>(158056) 的判据链，
    /// 返回第一道关掉的闸门的名字。
    ///
    /// 顺序与原生实现逐条对应，便于直接对照源码：
    ///   158112 GetPlayCard()               → cardData null
    ///   158118 GetIndexToCardBase()        → playCard null（本地没有这张卡）
    ///   158124 GetCardPlaceState() != Hand → notHandCard
    ///   158151 激奏 / 结晶：条件不成立 或 替代费用未低于原费用 → accelerated CostError
    ///   158157 TouchControl.IsPlayCard     → NotPlayCard（PP 不足 / 场上已满 / 禁止打出）
    ///   158162 IsSelectSkillCheck          → 目标不可选
    ///   158167 IsChoiceSkillActivate       → NotPlayChoiceActivate
    /// </summary>
    private static string DescribeRejectReason(
        NetworkBattleManagerBase battleMgr,
        NetworkBattleReceiver.ReceiveData receiveData,
        bool accelerated)
    {
        try
        {
            if (battleMgr == null || receiveData == null)
                return "unknown(battleMgr=null)";

            int playIndex = receiveData.playCardIndex;

            BattleCardBase local = null;
            try
            {
                local = NetworkBattleGenericTool.GetIndexToCardBase(
                    battleMgr, battleMgr.BattleEnemy, playIndex);
            }
            catch
            {
                // Best effort only.
            }
            if (local == null)
                return "playCard null（本地卡宇宙里没有这张卡——打出的卡若从未被声明过存在，"
                     + "服务端应补诞生声明）";

            NetworkBattleDefine.NetworkCardPlaceState state =
                NetworkBattleDefine.NetworkCardPlaceState.None;
            try
            {
                state = NetworkBattleGenericTool.GetCardPlaceState(
                    battleMgr.BattleEnemy, playIndex);
            }
            catch
            {
                // Best effort only.
            }
            if (state != NetworkBattleDefine.NetworkCardPlaceState.Hand)
                return $"notHandCard（本地把它放在 {state}）";

            if (accelerated)
            {
                bool condFixed = false;
                int fixedCost = -1;
                try
                {
                    condFixed = local.CheckConditionFixedUseCost(isPrePlay: true);
                    fixedCost = local.CalcFixedUseCost(local.SelfBattlePlayer.Pp);
                }
                catch
                {
                    // Best effort only.
                }
                if (!condFixed)
                    return $"accelerated CostError（激奏/结晶的发动条件在本地不成立，"
                         + $"于是退回原费用 {local.Cost}；常见原因是两端的回合数/PP 不同步）";
                if (fixedCost >= local.Cost)
                    return $"accelerated CostError（替代费用 {fixedCost} 未低于原费用 {local.Cost}）";
            }
            else
            {
                bool playable = false;
                try
                {
                    playable = TouchControl.IsPlayCard(
                        battleMgr.BattleEnemy, local, isDebugLog: false);
                }
                catch
                {
                    // Best effort only.
                }
                if (!playable)
                {
                    int pp = battleMgr.BattleEnemy != null ? battleMgr.BattleEnemy.Pp : -1;
                    int field = battleMgr.BattleEnemy != null &&
                                battleMgr.BattleEnemy.ClassAndInPlayCardList != null
                        ? battleMgr.BattleEnemy.ClassAndInPlayCardList.Count
                        : -1;
                    string why = pp >= 0 && pp < local.Cost
                        ? $"PP 不足（Pp={pp} < Cost={local.Cost}）"
                        : (field > 5 ? $"场上已满（{field}）" : "禁止打出（IsCantPlay）");
                    return $"NotPlayCard：{why}";
                }
            }

            int targets = receiveData.OpponentTargetDataList != null
                ? receiveData.OpponentTargetDataList.Count
                : 0;
            return $"目标闸门（IsSelectSkillCheck / IsChoiceSkillActivate）："
                 + $"目标条目={targets} {DescribeTargets(battleMgr, receiveData.OpponentTargetDataList)}"
                 + "——接收端按本地解析目标，本地镜像漂移即判不可选";
        }
        catch (Exception exception)
        {
            return $"unknown({exception.GetType().Name})";
        }
    }

    /// <summary>
    /// Finds a card by index in the zones ReplaceCard deliberately does NOT
    /// search: the in-play list and the attached-card (GetOn) list. A hit here
    /// is the whole explanation for a null result, so it must be looked up
    /// before the null is reported as a failure.
    /// </summary>
    private static BattleCardBase FindInPlayCard(BattlePlayerBase player, int index)
    {
        if (player == null)
            return null;

        try
        {
            List<BattleCardBase> inPlay = player.ClassAndInPlayCardList;
            for (int i = 0; inPlay != null && i < inPlay.Count; i++)
            {
                BattleCardBase card = inPlay[i];
                if (card != null && card.Index == index)
                    return card;
            }

            List<BattleCardBase> attached = player.GetOnList;
            for (int i = 0; attached != null && i < attached.Count; i++)
            {
                BattleCardBase card = attached[i];
                if (card != null && card.Index == index)
                    return card;
            }
        }
        catch
        {
            // Best effort only.
        }
        return null;
    }

    /// <summary>
    /// 激奏 / 结晶打出的费用闸门细节。OperateReceiveChecker 的判据是
    /// <c>!CheckConditionFixedUseCost(isPrePlay:true) || CalcFixedUseCost(Pp) &gt;= Cost</c>，
    /// 任一为真即记 "accelerated CostError" 并拒绝整条打出。
    /// CalcFixedUseCost 只在 <c>_fixedUsePP &lt; Cost</c> 时才返回激奏费用
    /// （BattleCardBase:1929），也就是说**卡的费用必须大于激奏费用**。
    /// 若 knownList 里投影了 cost（法强减费 / 费用操作后的值），接收端
    /// ReplaceReceivedCard.CopyDataToActualCard 会 AddCostModifier(CostSetModifier(cost))
    /// 把费用压到激奏费用，于是 1 &gt;= 1 成立 → 打出被拒。
    /// 这里把两个值都打出来，复测时一眼可辨。纯查询，与 OperateReceiveChecker
    /// 调用的是同一对方法（isPrePlay:true，幂等）。
    /// </summary>
    private static string DescribeCostGate(NetworkBattleManagerBase battleMgr, int playIndex)
    {
        if (battleMgr == null)
            return "costGate=noMgr";

        try
        {
            BattleCardBase card = NetworkBattleGenericTool.GetIndexToCardBase(
                battleMgr, battleMgr.BattleEnemy, playIndex);
            if (card == null)
                return "costGate=cardNull";

            return $"costGate[Cost={card.Cost}, " +
                $"fixedUseCost={card.CalcFixedUseCost(card.SelfBattlePlayer.Pp)}, " +
                $"condFixed={card.CheckConditionFixedUseCost(isPrePlay: true)}, " +
                $"pp={card.SelfBattlePlayer.Pp}]";
        }
        catch (Exception exception)
        {
            return $"costGate=error:{exception.GetType().Name}";
        }
    }

    /// <summary>
    /// 攻击动作的闸门细节。<c>OperateReceiveChecker</c> 对 ATTACK 只判两条：
    ///   ① <c>GetBattleCardIdx(BattleEnemy.ClassAndInPlayCardList, playIdx)</c> 为 null
    ///      → <c>LocalLog "IsOperateReceive actionCard null"</c>
    ///   ② <c>AttackSelectControl.CanCardAttackTarget(attacker, target.First(), BattlePlayer.InPlayCards)</c>
    ///      → <c>LocalLog "IsOperateReceive CanCardAttackTarget"</c>
    /// 但这两条原因只写进<b>游戏自己的</b> <c>LocalLog.AccumulateTraceLog</c>，我们的
    /// BepInEx 日志里看不到——所以 2026-10-09 那一局只能看到 5 次
    /// <c>result=False</c>，却完全不知道卡在哪一步。
    /// 这里把 ② 用到的每一个判据字段都打出来（对应
    /// <c>AttackSelectControl:438-500</c>：AttackableCount / Attackable /
    /// IsFirstTurn / IsCantAttackClass，以及目标的 IsClass/IsInplay/IsField/IsUnit）。
    /// 纯查询，不改状态。
    /// </summary>
    private static string DescribeAttackGate(
        NetworkBattleManagerBase battleMgr,
        NetworkBattleReceiver.ReceiveData receiveData)
    {
        try
        {
            BattleCardBase attacker = battleMgr.GetBattleCardIdx(
                battleMgr.BattleEnemy.ClassAndInPlayCardList, receiveData.playCardIndex);
            if (attacker == null)
                return "attackGate=attackerNull（不在敌方战场列表里，主机认为它已离场）";

            List<NetworkBattleReceiver.TargetData> rawTargets = receiveData.OpponentTargetDataList;
            int rawCount = rawTargets == null ? 0 : rawTargets.Count;
            List<BattleCardBase> targets = null;
            try
            {
                if (rawCount > 0)
                    targets = NetworkBattleGenericTool.GetOpposingCardObjTarget(battleMgr, rawTargets);
            }
            catch (Exception exception)
            {
                return "attackGate=targetResolveThrow:" + exception.GetType().Name;
            }

            int resolved = targets == null ? 0 : targets.Count;
            string targetText;
            if (resolved == 0)
            {
                targetText = "none";
            }
            else
            {
                string[] parts = new string[resolved];
                for (int i = 0; i < resolved; i++)
                {
                    BattleCardBase t = targets[i];
                    parts[i] = t == null
                        ? "null"
                        : t.Index + ":" + t.CardId +
                          "(" + (Safe(() => t.IsClass) == "True" ? "class"
                                : Safe(() => t.IsUnit) == "True" ? "unit" : "other") +
                          ",inplay=" + Safe(() => t.IsInplay) +
                          ",field=" + Safe(() => t.IsField) + ")";
                }
                targetText = string.Join(";", parts);
            }

            string verdict;
            try
            {
                verdict = AttackSelectControl.CanCardAttackTarget(
                    attacker, resolved > 0 ? targets[0] : null, battleMgr.BattlePlayer.InPlayCards)
                    .ToString();
            }
            catch (Exception exception)
            {
                verdict = "throw:" + exception.GetType().Name;
            }

            return "attackGate[attacker=" + attacker.Index + ":" + attacker.CardId +
                   " attackableCount=" + Safe(() => attacker.AttackableCount) +
                   " attackable=" + Safe(() => attacker.Attackable) +
                   " firstTurn=" + Safe(() => attacker.IsFirstTurn) +
                   " cantAttackClass=" + Safe(() => attacker.IsCantAttackClass) +
                   " targets=" + rawCount + "->" + resolved + " " + targetText +
                   " canAttackTarget=" + verdict + "]";
        }
        catch (Exception exception)
        {
            return "attackGate=error:" + exception.GetType().Name;
        }
    }

    /// <summary>
    /// 读一个可能抛异常的属性，失败时返回 "?"。诊断用，不影响对局。
    /// </summary>
    private static string Safe<T>(Func<T> read)
    {
        try
        {
            return read().ToString();
        }
        catch
        {
            return "?";
        }
    }

    private static string DescribeInPlay(BattlePlayerBase player, int index)
    {
        BattleCardBase card = FindInPlayCard(player, index);
        if (card == null)
            return "inPlay=none";

        try
        {
            return $"inPlay={card.Index}:{card.CardId}";
        }
        catch (Exception exception)
        {
            return $"inPlay=error:{exception.GetType().Name}";
        }
    }

    /// <summary>
    /// Counts index matches in each zone SearchForDummyCardInHandAndDeck
    /// consults, in the same order. Deck and hand are the SingleOrDefault
    /// lookups, so anything other than 0 or 1 there is a defect.
    /// </summary>
    private static string DescribeZoneMatches(BattlePlayerBase player, int index)
    {
        if (player == null)
            return "player=null";

        try
        {
            return
                $"deck={CountMatches(player.DeckCardList, index)}, " +
                $"hand={CountMatches(player.HandCardList, index)}, " +
                $"cemetery={CountMatches(player.CemeteryList, index)}, " +
                $"necromance={CountMatches(player.NecromanceZoneList, index)}, " +
                $"reserved={CountMatches(player.ReservedCardList, index)}";
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
        }
    }

    private static string CountMatches(IEnumerable<BattleCardBase> cards, int index)
    {
        if (cards == null)
            return "null";

        try
        {
            return cards.Count(card => card != null && card.Index == index)
                .ToString();
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}";
        }
    }

    private static string DescribeReceiveCardList(BattleCardBase owner)
    {
        try
        {
            var battleMgr = owner.SelfBattlePlayer?.BattleMgr as NetworkBattleManagerBase;
            var receiveData = battleMgr?.networkBattleData?.GetReceiveData();
            List<CardDataModel> cards = receiveData?.GetReceiveCardList();
            if (cards == null)
                return "null";

            var parts = new List<string>(cards.Count);
            for (int i = 0; i < cards.Count; i++)
            {
                CardDataModel card = cards[i];
                if (card == null)
                    continue;
                parts.Add($"{card.Index}:{card.CardId}{(card.IsOpen ? "*" : "")}");
            }
            return "[" + string.Join(" ", parts.ToArray()) + "]";
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
        }
    }

    private static string DescribeDataModels(List<CardDataModel> cards)
    {
        if (cards == null)
            return "null";

        try
        {
            var parts = new List<string>(cards.Count);
            for (int i = 0; i < cards.Count; i++)
            {
                CardDataModel card = cards[i];
                if (card == null)
                    continue;
                // An asterisk marks an open entry; from/to describe the move
                // the sender declared, which is what the uList reconciliation
                // in BeforeSettingReceiveData keys on.
                parts.Add(
                    $"{card.Index}:{card.CardId}{(card.IsOpen ? "*" : "")}" +
                    $"({card.fromState}->{FormatStates(card.ToStateList)})");
            }
            return "[" + string.Join(" ", parts.ToArray()) + "]";
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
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

    private static string DescribePlayer(BattlePlayerBase player)
    {
        if (player == null)
            return "null";

        try
        {
            return $"isPlayer={player.IsPlayer}, hand={player.HandCardList?.Count ?? -1}, " +
                   $"deck={player.DeckCardList?.Count ?? -1}, " +
                   $"field={player.ClassAndInPlayCardList?.Count ?? -1}, " +
                   $"cemetery={player.CemeteryList?.Count ?? -1}";
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
        }
    }

    private static string DescribeCard(BattleCardBase card)
    {
        if (card == null)
            return "null";

        try
        {
            // NullBattleCard is the decline sentinel CreateActualCard returns
            // for a when-draw banish; it is not an ordinary card.
            if (card is NullBattleCard)
                return "NullBattleCard";
            return $"index={card.Index},cardId={card.CardId},isPlayer={card.IsPlayer}";
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
        }
    }

    private static string FormatStates(
        IEnumerable<NetworkBattleDefine.NetworkCardPlaceState> states)
    {
        if (states == null)
            return "null";

        try
        {
            return string.Join(",", states.Select(state => state.ToString()).ToArray());
        }
        catch (Exception exception)
        {
            return $"error:{exception.GetType().Name}:{exception.Message}";
        }
    }

    private static void Log(string message)
    {
        try
        {
            Plugin.Logger?.LogInfo(message);
        }
        catch
        {
            // Logging must never affect battle execution.
        }
    }

    private static void LogError(string message)
    {
        try
        {
            Plugin.Logger?.LogError(message);
        }
        catch
        {
            // Logging must never affect battle execution.
        }
    }
}
