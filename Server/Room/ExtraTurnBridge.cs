using System;
using HarmonyLib;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 追加回合（`extra_turn`）的落地 —— 修「次元超越 / 追加回合」这一类不一致。
    ///
    /// 一、协议现状（反编译确认）
    ///
    /// `NetworkSkill_extra_turn`（Assembly-CSharp:70318）在 `OnSkillStart` 里往寄存器
    /// 管理器加一条 `RegisterExtraTurn`，它序列化进 **orderList**：
    ///     { exTurn: { count: 追加次数, isSelf: 0/1 } }      // GetUriMsg() = OrderListParameter.exTurn
    /// 而 `exTurn` 在**全程序集里只有发送端写、接收端从不读**（`exTurn` 只出现在
    /// 161894 的 `GetUriMsg` 与 165361 的枚举定义）——官方是**服务端**把这条寄存器
    /// 翻译成接收端的 `BattlePlayerBase.extraTurnCount`。
    ///
    /// mod 的中继**不做这一步**（orderList 被当作「只发不收」）。于是追加回合能不能
    /// 生效，完全取决于两端各自跑 `Skill_extra_turn.Start` 是否都真的给对了人：
    ///     Skill_extra_turn.Start → foreach (targetCards) targetCard.SkillApplyInformation.GiveExtraTurn(add)
    ///                             → Player.extraTurnCount += add
    /// 一旦某端 `parameter.targetCards` 为空（技能目标过滤没命中，例如「我方场上主战者」
    /// 在该端没匹配到），那一端就**一次也不加**，而另一端加了。
    ///
    /// 二、为什么这会把整局打成死锁（2026-10-12 实测 752451 局）
    ///
    /// 回合切换不是各端自己说了算，而是走 **TurnEnd → Judge** 握手，判据全在
    /// `BattlePlayerBase.IsExtraTurn`（= `extraTurnCount > 0`）上：
    ///
    ///   `NetworkBattleReceiver`（Assembly-CSharp:499275/499309）
    ///     TurnEnd：`!IsPlayerSend` 或 `BattlePlayer.IsExtraTurn` ⇒ `SendJudge()`
    ///     Judge  ：`BattlePlayer.IsExtraTurn` ⇒ `ControlTurnStartOpponent()`
    ///              （`ControlTurnStartOpponent` 内部：自己有追加回合 ⇒ 自己再打一回合）
    ///
    /// 于是只要**施法端自己不涨 `extraTurnCount`、而对手端镜像涨了**：
    ///   · 施法端认为回合已交给对手，等对手开回合；
    ///   · 对手端认为施法端还有追加回合，等施法端出手。
    /// 两边互等 ⇒ 施法端整局卡住。实测正是如此：主机端 battle_log 已经开到
    /// **第 11 回合（isSelf=0）**，客机端停在**第 10 回合**，双方再无动作，最后客机退役。
    ///
    /// 三、本补丁做什么
    ///
    /// 在 `Skill_extra_turn.Start` 之后补一刀**幂等**的落地，完全按技能自己的循环来：
    ///     foreach (targetCards) → targetCard.SelfBattlePlayer.extraTurnCount 抬到 GetAddTurn()
    /// 拿不到任何目标时（就是本次的故障形态）退回卡主 `SkillPrm.ownerCard.SelfBattlePlayer`。
    ///
    ///   · 技能正常给过（count == add）→ 一个字不改；
    ///   · 技能一次也没给（count == 0）→ 补到 add；
    ///   · 技能给了但偏少 → 抬到 add；
    ///   · 技能给了更多（多张追加回合叠加）→ 不动，避免把合法的叠加改小。
    ///
    /// 用「抬到」而不是「+=」是为了**幂等**：这条 Postfix 在施法端与接收端都会跑
    /// （接收端是它自己的技能引擎重放对方打出的卡），用 `+=` 会把同一件事加两次。
    /// 按「技能目标」而不是「施法者」补，是为了不改变任何卡的效果语义 —— 官方技能
    /// 本来就是给 `targetCards` 的，我们只是把它没落地的那部分补齐。
    ///
    /// 四、安全边界
    ///
    /// · 只在联机对局（`GameMgr.IsNetworkBattle`）生效；
    /// · `BattleManagerBase.IsForecast`（AI 前瞻模拟）时**不动** —— 游戏自己的
    ///   `Skill_extra_turn.Start` 在这个模式下也是直接 return，不产生任何状态变更，
    ///   本补丁必须跟着一起跳过，否则会给「预测」这个纯读过程写入状态；
    /// · `add <= 0` 时不动；
    /// · 只动 `extraTurnCount` 这一个公开属性（`{ get; set; }`，Assembly-CSharp:41281），
    ///   不碰技能、不碰伤害、不碰任何卡牌效果；
    /// · 全程 try/catch，异常只记日志。
    ///
    /// 五、注册
    ///
    /// ⚠️ 本类**必须**出现在 `Plugin.ApplyPatches` 的显式注册列表里。
    /// 2026-10-11 首次加入时漏了这一步，于是 2026-10-12 的实测里本补丁一个字都没跑，
    /// 「一端有追加回合、另一端没有」的死锁原样复现；现另有 `PatchRegistrationAudit` 兜底。
    ///
    /// 六、第七版（2026-10-16）/ 第八版
    ///
    /// 本类现在带三个补丁 —— 只有第一个会写状态，后两个是**纯日志观测点**：
    ///   · `Skill_extra_turn.Start` Postfix —— 授予侧落地（不改原版效果，只补齐漏掉的）；
    ///   · `BattlePlayerBase.DecreasesExtraTurnCount` Postfix —— 记录每一格额度被消费的瞬间；
    ///   · `BattleManagerBase.ControlTurnStart` Prefix —— 记录「这一次开始回合走的是
    ///     ExtraTurn 还是 Normal 分支、给哪一方」。第八版排查「非持有者把同一段追加回合
    ///     驱动两遍」时，缺的正是这一维（`DecreasesExtraTurnCount` 的两条分支都会打
    ///     `剩余=0` 的日志，看不出走的哪条）。
    /// 服务端的记账 + 回声 + Judge 闸门（`BattleSession` / `SocketIoServer`）是修
    /// 「次元超越多开一回合 ⇒ 双方失步死锁」的地方，见 `BattleSession.ExtraTurnLedger`。
    /// </summary>
    internal static class ExtraTurnBridge
    {
        private const int MaxLogs = 40;
        private static int _logs;

        // 参数用 __0（按位置注入）而不是按名注入：原方法参数名若被改名，按名注入会
        // 让整条补丁在运行时静默绑不上；按位置只依赖「第一个参数就是 CallParameter」。
        [HarmonyPatch(typeof(Skill_extra_turn), nameof(Skill_extra_turn.Start))]
        [HarmonyPostfix]
        private static void SkillExtraTurnStartPostfix(
            Skill_extra_turn __instance,
            SkillBase.CallParameter __0)
        {
            try
            {
                if (__instance == null || !IsNetworkBattle())
                    return;

                // 预测 / 前瞻模拟：游戏自己也不落地，本补丁同样不落地。
                if (BattleManagerBase.IsForecast)
                    return;

                int add = __instance.GetAddTurn();
                if (add <= 0)
                    return;

                // 完全照抄技能自己的循环：给谁加回合，由技能解析出的 targetCards 决定。
                int targets = 0;
                int raised = 0;
                var detail = new System.Text.StringBuilder();
                if (__0 != null && __0.targetCards != null)
                {
                    foreach (BattleCardBase targetCard in __0.targetCards)
                    {
                        targets++;
                        // SkillApplyInformation.Player 就是 `_card.SelfBattlePlayer`
                        // （Assembly-CSharp:92613），这里直接用公开属性，少一层反射风险。
                        BattlePlayerBase beneficiary = targetCard?.SelfBattlePlayer;
                        if (beneficiary == null)
                        {
                            detail.Append("?");
                            continue;
                        }
                        detail.Append(Describe(beneficiary)).Append("=").Append(beneficiary.extraTurnCount).Append(";");
                        if (beneficiary.extraTurnCount < add)
                        {
                            beneficiary.extraTurnCount = add;
                            raised++;
                        }
                    }
                }

                // 兜底 1：技能一个目标都没解析出来 —— 直接落到卡主身上。
                BattlePlayerBase caster = __instance.SkillPrm?.ownerCard?.SelfBattlePlayer;
                if (targets == 0 && caster != null && caster.extraTurnCount < add)
                {
                    caster.extraTurnCount = add;
                    raised++;
                }

                // ⚠️ 2026-10-13 第五版审计修正：**删除原兜底 2（无条件把卡主抬到 add）**。
                //
                // 原兜底 2（972511 局后加入）在 targetCards 非空时也把卡主抬到 add，
                // 意图是「技能目标在施法端解析错拍」的保险。但端到端推演发现它破坏
                // grant 类技能（给**对手**追加回合的卡）：grant 卡的 targetCards 解析到
                // 对手主战者，beneficiary=对手、isSelf=0 ⇒ 持有者=对手；而无条件兜底会
                // 把**施法者**也抬到 add ⇒ 施法者结束回合后自己客户端 IsExtraTurn=true
                // ⇒ 回声触发的 Judge 走 `IsExtraTurn → ControlTurnStartOpponent` ⇒
                // 施法者凭空多打一个追加回合，两端错位。
                //
                // 972511 的真实故障形态（施法端 targets 为空 ⇒ count=0）由兜底 1 覆盖：
                // 技能目标一个都没解析出来时才落到卡主。若 targetCards 非空，就相信
                // 技能自己的解析 —— 这也是「不改原版效果」铁律的边界所在。

                if (_logs++ < MaxLogs)
                {
                    string casterText = caster == null ? "null" : Describe(caster);
                    // 2026-10-16：带上触发本技能的卡（手牌位 + 卡号），这样「同一回合打了几张、
                    // 是不是同一张卡被跑了两次」在客户端日志里就能直接看出来，不必再对服务端日志。
                    string cardText = DescribeTriggerCard(__instance);
                    if (raised > 0)
                    {
                        Plugin.Logger.LogWarning(
                            $"[ExtraTurn] 追加回合**未被技能完整落地**，已补足 {raised} 处" +
                            $"（add={add}, targetCards={targets}）。" +
                            $"卡主={casterText}(count={(caster == null ? -1 : caster.extraTurnCount)})" +
                            $"{cardText}" +
                            (targets > 0 ? $" 技能目标=[{detail}]" : string.Empty) +
                            "。不补的话该端不会多打这一回合，两端即错位/死锁。");
                    }
                    else
                    {
                        Plugin.Logger.LogInfo(
                            $"[ExtraTurn] 技能已自行落地（add={add}, targetCards={targets}），不改动。" +
                            $"卡主={casterText}(count={(caster == null ? -1 : caster.extraTurnCount)})" +
                            $"{cardText}" +
                            (targets > 0 ? $" 技能目标=[{detail}]" : string.Empty));
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[ExtraTurn] 落地异常（忽略）：" + ex.Message);
            }
        }

        // ⚠️ 已停用（2026-10-12 第三版定案）：**不要在 `SendTurnEnd` 之后立刻补发 Judge**。
        //
        // 曾用这个补丁让「追加回合的发起端自己发一条 Judge」，功能上确实能让发起端开出追加回合
        // （实测 `[ExtraTurn] 我方结束回合且持有追加回合 —— 已补发 Judge` 后确实开了新回合），
        // 但**时序是错的**：`SendTurnEnd` 刚 emit，本机立刻发 Judge ⇒ 本机先 `ControlTurnStart`
        // 先 `StartTurnControl("ExtraTurn")` 并发出 TurnStart；而对手此时**还没处理完那条 TurnEnd**，
        // 于是对手先收到 TurnStart（`TurnState` 被改），随后再跑自己那条 Judge 又
        // `ControlTurnStartPlayer()` ⇒ **对手端多开一个「不能操作的空回合」**（用户实测现象）。
        //
        // 正确做法（2026-10-12 第四版定案）：**持有者的追加回合由它自己的 loopback Judge
        // 触发**（官方语义 `Judge → IsExtraTurn → ControlTurnStartOpponent`），服务端
        // **不向对手镜像任何 Judge** —— 接收端重放技能时其寄存器管理器也会产生 exTurn
        // 并随 Echo 外发，任何基于「orderList 里见过 exTurn」的镜像门控都可能被污染；
        // 219851 局实测镜像 Judge 让对手凭空开了一个不能操作的空回合（详见 SocketIoServer）。

        /// <summary>把玩家对象打成「本机 / 对手」。</summary>
        private static string Describe(BattlePlayerBase player)
        {
            try
            {
                return player.IsPlayer ? "本机" : "对手";
            }
            catch
            {
                return "?";
            }
        }

        /// <summary>触发本技能的卡：手牌位 + 卡号。只为让日志能分辨「一张卡跑两次」。</summary>
        private static string DescribeTriggerCard(Skill_extra_turn skill)
        {
            try
            {
                BattleCardBase owner = skill?.SkillPrm?.ownerCard;
                if (owner == null)
                    return string.Empty;
                int cardId = owner.BaseParameter != null ? owner.BaseParameter.BaseCardId : -1;
                return $" 来自卡[位={owner.Index}, cardId={cardId}]";
            }
            catch
            {
                return string.Empty;
            }
        }

        // ── 观测点一（2026-10-16）：追加回合额度被消费的那一瞬间 ────────────────
        //
        // `BattlePlayerBase.DecreasesExtraTurnCount()`（Assembly-CSharp:42971，实现就是
        // `extraTurnCount = Math.Max(0, extraTurnCount - 1)`）只在 `ControlTurnStart`(116905)
        // 里被调用：
        //   116916 —— 走 ExtraTurn 分支时对 **self** 减一；
        //   116922 —— 走 Normal 分支时对 **opp** 减一（普通回合开始也会打这一条，
        //             用来清掉残留值，所以日志里出现「剩余=0」不代表真的用了一格）。
        // ⇒ 光看这一条日志**分不出走的是哪个分支**，必须配合下面 ControlTurnStart 的前缀日志。
        //
        // 本补丁只记日志、一个字节都不改状态。
        private const int MaxConsumeLogs = 40;
        private static int _consumeLogs;

        [HarmonyPatch(typeof(BattlePlayerBase), nameof(BattlePlayerBase.DecreasesExtraTurnCount))]
        [HarmonyPostfix]
        private static void DecreasesExtraTurnCountPostfix(BattlePlayerBase __instance)
        {
            try
            {
                if (__instance == null || !IsNetworkBattle())
                    return;
                if (_consumeLogs++ < MaxConsumeLogs)
                {
                    Plugin.Logger.LogInfo(
                        $"[ExtraTurn] 额度-1：{Describe(__instance)} 剩余={__instance.extraTurnCount}" +
                        "（ExtraTurn 分支减 self、Normal 分支减 opp，看下一条 ControlTurnStart 判分支）");
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[ExtraTurn] 消费观测异常（忽略）：" + ex.Message);
            }
        }

        // ── 观测点二（第八版补）：这一次「开始回合」到底走哪条分支、给谁 ────────────
        //
        // `BattleManagerBase.ControlTurnStart(self, opp, didPlayerGoFirst)`(116905) 只有两条
        // 分支，且它**是唯一推着回合往前走的地方**：
        //     if (self.IsExtraTurn) → self.StartTurnControl("ExtraTurn") + self 额度-1
        //     else                  → opp .StartTurnControl("Normal")    + opp 额度-1
        // `ControlTurnStartPlayer()`(116895) = ControlTurnStart(BattleEnemy, BattlePlayer) ——
        // self 绑**对手**；`ControlTurnStartOpponent()`(116900) = ControlTurnStart(BattlePlayer,
        // BattleEnemy) —— self 绑**自己**。入口分别是：
        //     · `NetworkOperationCollection.JudgeOperation()`(155153) 收到 Judge 时 loopback 开局；
        //     · `NetworkOperationCollection.TurnStartOperation()`(155087) 收到对手的 TurnStart 时；
        //     · `BattleManagerBase` 自己的开局/恢复流程。
        // 2026-10-16 房间 851151 的故障形态正是「非持有者一侧的同一次追加回合被驱动了两遍，
        // 第二遍时该侧额度已归零 ⇒ 落到 Normal 分支 ⇒ 凭空多开一个自己的回合」。这一条
        // 前缀日志把判定输入（self 的身份 + 双方的 extraTurnCount）摊开，配合上面的
        // `额度-1` 就能一眼判定分支，不必再靠猜。
        //
        // 同样只读、只记日志。
        private const int MaxTurnStartLogs = 80;
        private static int _turnStartLogs;

        [HarmonyPatch(typeof(BattleManagerBase), "ControlTurnStart")]
        [HarmonyPrefix]
        private static void ControlTurnStartPrefix(
            BattlePlayerBase __0,   // selfBattlePlayer：本分支判定 IsExtraTurn 的那一方
            BattlePlayerBase __1)   // opponentBattlePlayer：else 分支真正开回合的那一方
        {
            try
            {
                if (__0 == null || __1 == null || !IsNetworkBattle())
                    return;
                // 前瞻/预测模拟里游戏自己不落地追加回合，这里也就不必记。
                if (BattleManagerBase.IsForecast)
                    return;
                if (_turnStartLogs++ >= MaxTurnStartLogs)
                    return;

                bool selfExtra = __0.IsExtraTurn;
                Plugin.Logger.LogInfo(
                    $"[ExtraTurn] ControlTurnStart：self={Describe(__0)}(count={__0.extraTurnCount}) " +
                    $"opp={Describe(__1)}(count={__1.extraTurnCount}) ⇒ 分支=" +
                    (selfExtra
                        ? $"ExtraTurn（{Describe(__0)} 再打一格）"
                        : $"Normal（{Describe(__1)} 开普通回合）"));
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[ExtraTurn] ControlTurnStart 观测异常（忽略）：" + ex.Message);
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
}
