using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace Shadowbus;

/// <summary>
/// 接收端「uList 消费兜底」—— 修「发送端如实写明了这次技能要操作哪些卡，
/// 接收端却一条都取不到」这一类缺陷（2026-10-12 幻狸老板娘实测确诊）。
///
/// 一、这一类缺陷长什么样
///
/// 幻狸老板娘（124141010 / 717141011 / 718141021）的 `when_play` 是
/// 「放逐自己场上其他从者 ⇒ 从**自己牌堆**召唤等量『费用不重复、非本体』的精灵」。
/// 召唤目标串是
///     character=me&amp;target=deck&amp;card_type=unit&amp;clan=elf&amp;
///     base_card_id!=…&amp;cost_no_duplication_random_count={me.banished_last_target.unit.count}
///
/// 发送端（host）跑完技能后，<c>RegisterUnapproved.Event_SetupPlayerUnapprovedAddEvent</c>
/// (150789) 把「哪张卡从哪区到哪区」写进 uList 随 PlayActions 一起发出。实测 host 侧
/// <c>[HiddenCardReveal]</c> 五条全中：
///     {idx=18, cardId=717141011, from=10}      ← 幻狸本体，from=10 = Hand
///     {idx=23, cardId=130141031} {idx=16, cardId=119111041}
///     {idx=39, cardId=117111031} {idx=31, cardId=102131011}
/// 客机侧 <c>[HiddenDiag]</c> 也收到的：
///     unapproved=[23:0(Deck->Field) 16:0(Deck->Field) 39:0(Deck->Field) 31:0(Deck->Field)]
///     （CardId=0 是正常的：uList 本身不带卡号，身份走 knownList / 揭示通道）
///
/// **但召唤没有发生**：四条 <c>ReplaceCard</c> 之后
///     zones=deck=1, hand=0, … player=hand=6, deck=29, field=3, cemetery=6
/// deck 仍是 29、field 仍是 3 —— 卡只是被换成了真卡对象，**没有从牌堆迁到战场**。
/// 同时 <c>[SpinSync] 入站 TurnEndActions：上报 spin=28，本机随机计数=24 → 空转 4</c>：
/// 客机一次随机都没消耗，说明它那边的 <c>Skill_summon_card</c> **根本没进入选牌分支**。
///
/// 紧接着 <c>[Consistency] 检测到失步</c>（牌堆/墓地/手牌索引三维全部分叉），
/// 再往后 host 侧 <c>[Online] 回合交接停滞 47/49/51/…/61 秒</c> ⇒ 对手 <c>retire</c>。
/// 玩家看到的就是「幻狸用了之后卡死，客机没召唤出任何随从」。
///
/// 二、根因（源码）
///
/// 接收端唯一读 uList 的入口是
/// <c>ExecutionInfoCreatorBase.CalculationUnapprovedCardList</c>(58498)：
///     GetUnapprovedCardObj(selfBattlePlayer, ownerCard.Index, skillIndex,
///                          _skillMovementNum, _skill)
/// 而 <c>NetworkBattleManagerBase.GetUnapprovedCardObj</c>(121409) 的匹配**极其严格**：
///     item.skillCardIndex        != skillCardIndex          → continue   // 165671 = ownerCard.Index
///     item.publishedActiveSkillCount != publishedActiveCount → continue
///     item.skillMovementNum      != movement                 → continue
///     item.IsInvoked             != skill.IsInvoked           → continue
///     item.IsGotUnapproved                                   → continue
///
/// <c>skillMovementNum</c>（<c>ExecutionInfoCreatorBase</c> 的实例字段，58478-58491 递增/清零）
/// 与 <c>publishedActiveSkillCount</c> 都是**执行过程中的本地计数器**。两端各自跑同一套技能时，
/// 只要某一端在某个分支上早退/多走一次（例如条件检查被跳过、技能被部分重放），
/// 这两个计数器就会错拍 ⇒ **五条全部 continue ⇒ 返回空列表**。
///
/// 返回空之后引擎不会报错，只会「安静地什么都不做」：不召唤、不抽牌、不消耗随机。
/// 这就是为什么两端既不崩也不报警，只是永久错位。
///
/// 三、本补丁做什么
///
/// 只在**严格匹配已经失败**（原方法返回空）时才兜底，判据放宽到：
///     Index != -99 &amp;&amp; skillCardIndex 相同 &amp;&amp; IsInvoked 相同 &amp;&amp; 尚未被取走
/// 再按 <c>skillMovementNum</c> **升序只取最小的那一组**（技能调用序号天然递增，
/// 未消费里 movement 最小的就是这一次该取的），取完照原版规则打上
/// <c>IsGotUnapproved</c>。这样不会「一次给多了」把后续调用喂饱。
///
/// 严格匹配成功时本补丁一个字都不改——正常对局零干预。
///
/// 四、为什么这不是「改卡牌效果」
///
/// 兜底取到的卡牌集合，**就是发送端自己写进 uList 的那个集合**。我们只是让接收端
/// 在「本地计数器错拍、认不出发送端的权威声明」时，仍然按发送端的声明办事，
/// 而不是安静地什么都不做。卡的身份、数量、去向一律由发送端的报文决定。
///
/// 五、安全边界
///
/// · 只在联机对局（<c>GameMgr.IsNetworkBattle</c>）生效；
/// · 只在原方法返回**空列表**时兜底；
/// · 宽松匹配仍要求 <c>skillCardIndex</c> 与 <c>IsInvoked</c> 一致（换技能的条目绝不拿）；
/// · 按 movement 升序只取最小一组，避免超前消费；
/// · <c>skill.IsOnceCallTiming</c> 时**不**打 <c>IsGotUnapproved</c>（与 121457 原版一致）；
/// · 日志限量，且每次都打全匹配上下文，便于定位是哪一维错拍。
/// </summary>
internal static class ReceiveUnapprovedListGuard
{
    private const int MaxLogs = 24;

    private static int _logs;
    private static int _rescued;

    /// <summary>
    /// 在「按索引 + skillCardIndex + publishedActiveSkillCount + skillMovementNum 严格匹配」
    /// 之后兜底：匹配空则按「同技能卡 + 未消费 + movement 最小的一组」重组结果。
    /// </summary>
    [HarmonyPatch(typeof(NetworkBattleManagerBase), "GetUnapprovedCardObj")]
    [HarmonyPostfix]
    private static void GetUnapprovedCardObjPostfix(
        NetworkBattleManagerBase __instance,
        BattlePlayerBase player,
        int skillCardIndex,
        int publishedActiveCount,
        int movement,
        SkillBase skill,
        ref List<BattleCardBase> __result)
    {
        try
        {
            if (!IsNetworkBattle() || __instance == null || player == null || skill == null)
                return;

            bool strictHit = __result != null && __result.Count > 0;
            if (strictHit)
                return;

            List<CardDataModel> list = __instance.networkBattleData?.GetReceiveData()?.unapprovedList;
            if (list == null || list.Count == 0)
                return;

            // 宽松过滤：只认「同一个技能卡打出、同一个 IsInvoked、还没被取走」的条目。
            var candidates = new List<CardDataModel>();
            for (int i = 0; i < list.Count; i++)
            {
                CardDataModel item = list[i];
                if (item == null || item.Index == -99)
                    continue;
                if (item.skillCardIndex != skillCardIndex)
                    continue;
                if (item.IsInvoked != skill.IsInvoked)
                    continue;
                if (item.IsGotUnapproved)
                    continue;
                candidates.Add(item);
            }

            if (candidates.Count == 0)
            {
                Log(scolded: false, skillCardIndex, publishedActiveCount, movement,
                    skill, null, "宽松匹配也无候选（uList 里没有属于本技能的未消费条目）");
                return;
            }

            // 技能调用序号天然递增 ⇒ 未消费里 movement 最小的就是这一次该取的那一组。
            int minMovement = candidates.Min((CardDataModel c) => c.skillMovementNum);
            var group = candidates.Where((CardDataModel c) => c.skillMovementNum == minMovement).ToList();
            if (group.Count == 0)
                return;

            var cards = new List<BattleCardBase>(group.Count);
            foreach (CardDataModel item in group)
            {
                BattleCardBase card = NetworkBattleGenericTool.GetIndexToCardBase(__instance, player, item.Index);
                if (card == null)
                    continue;
                cards.Add(card);
                // 与 121457 原版一致：IsOnceCallTiming 的技能不消费条目。
                if (!skill.IsOnceCallTiming)
                    item.IsGotUnapproved = true;
            }

            if (cards.Count == 0)
            {
                Log(scolded: false, skillCardIndex, publishedActiveCount, movement,
                    skill, group, "宽松匹配命中了条目，但本地镜像里找不到对应卡对象");
                return;
            }

            __result = cards;
            _rescued++;
            Log(scolded: true, skillCardIndex, publishedActiveCount, movement,
                skill, group, null);
        }
        catch (Exception ex)
        {
            // 兜底绝不影响对局。
            Plugin.Logger.LogDebug("[UListGuard] GetUnapprovedCardObj 兜底异常（忽略）：" + ex.Message);
        }
    }

    private static void Log(
        bool scolded,
        int skillCardIndex,
        int publishedActiveCount,
        int movement,
        SkillBase skill,
        List<CardDataModel> group,
        string reason)
    {
        if (_logs++ >= MaxLogs)
            return;

        string detail = group == null
            ? "-"
            : string.Join(" ", group.ConvertAll(
                (CardDataModel c) => $"idx={c.Index}(mv={c.skillMovementNum},pub={c.publishedActiveSkillCount})"));

        string header = scolded
            ? $"[UListGuard] uList 严格匹配为空，已按权威声明兜底 #{_rescued}"
            : "[UListGuard] uList 严格匹配为空，兜底未生效";

        Plugin.Logger.LogWarning(
            $"{header}：skillCardIndex={skillCardIndex}, " +
            $"publishedActiveCount={publishedActiveCount}, movement={movement}, " +
            $"IsInvoked={skill.IsInvoked}, IsOnceCallTiming={skill.IsOnceCallTiming}; " +
            $"宽松命中=[{detail}]" +
            (string.IsNullOrEmpty(reason) ? string.Empty : $"；原因：{reason}") +
            "。严格匹配的判据见 NetworkBattleManagerBase.GetUnapprovedCardObj(121409)，" +
            "五维（skillCardIndex / publishedActiveSkillCount / skillMovementNum / IsInvoked / " +
            "IsGotUnapproved）任一错拍都会静默返回空 ⇒ 技能什么都不做。");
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
