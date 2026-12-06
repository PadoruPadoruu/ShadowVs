using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// 赛制战斗规则（<c>maxLife</c> 血量、<c>firstPlayerEpCompensation</c> 先攻EP点补偿、
    /// <c>startPp</c>/<c>secondPlayerPpCompensation</c> 双方开局PP点与后攻PP点补偿）。
    /// 按「侧」生效，各侧只认自己卡组所属的赛制：
    /// - P2P 房间：两侧都用房间赛制（双方客户端同一快照，数值一致）。
    /// - 练习 / 剧情 vs AI：只有玩家侧应用其卡组赛制；AI 侧原版（进化点 2/3、
    ///   滑轨生命、开局 1 费）。但进化点与开局 PP 按用户要求对双方生效。
    ///
    /// 挂点说明（对应引擎的初始化链路）：
    /// - EP：SetupEvolCount 用静态字段 FIRST_PLAYER_EP_NUM（2）初始化先攻
    ///   可用 EP 与上限（后攻 SECOND_PLAYER_EP_NUM=3 不动）；补偿开启时在
    ///   SetupEvolCount 前后缀里临时改字段为 3，显示层零补丁（面板 3 点布局、
    ///   解锁后 3 点、解锁前倒计时数字全部原生）。
    /// - 血量：4 参 SetupInitialGameState 前缀把赛制上限传给 InitializeClassLife；
    ///   但 InitBaseMaxLife 只改上限不抬当前生命（剧情 BossRush 代码同样需要
    ///   ApplyHealing 补满），所以在 SetupEvolCount（初始化的最后一步）postfix
    ///   里把该侧生命补满到赛制上限。
    /// - 开局 PP：原生每回合 TurnStart 里的恢复量是写死的「+1」（转译目标）。
    ///   该侧第一回合（Turn == 1）把这个常量换成「赛制开局 PP - 1」，原生
    ///   AddPpTotal 的动画从一开始就带正确目标创建，费用条 / 数字天然同步；
    ///   其余回合与原版完全一致。教程 / 断线恢复走 16 参 initialPp 路径，
    ///   完全不经过这里，不受影响。BattlePlayer 重写了 TurnStart 但第一行就是
    ///   base.TurnStart()，BattleEnemy 直接用基类实现，因此只转译基类即可覆盖
    ///   双方（此前挂在基类的 prefix 只对 Enemy 侧触发，玩家侧不生效——根因）。
    /// </summary>
    internal static class CustomFormatBattleRules
    {
        /// <summary>我方（BattlePlayer 侧）生效的赛制；无赛制时为 Unlimited（全空）。
        /// 联机赛制以本地 Mods/Format 文件为最高权威（进房/建房时双方已按
        /// 名字+内容指纹核对一致），不读房主快照。</summary>
        private static CustomFormatDefinition PlayerSideFormat => Server.OnlineRuntime.IsEnabled
            ? CustomFormatContext.RoomFormat
            : CustomFormats.Get(ResolveOfflinePlayerFormatId());

        // 自定义练习按 session 里记录的卡组赛制；其他离线对局（原版练习等）
        // 玩家用主页面装备的卡组，按内容匹配本地卡组继承赛制——匹配不到
        // （剧情指定卡组等）按无限制。
        private static string ResolveOfflinePlayerFormatId()
        {
            string sessionId = AIManager.ActivePlayerDeckFormatId;
            if (!string.IsNullOrEmpty(sessionId))
            {
                return sessionId;
            }
            try
            {
                System.Collections.Generic.IList<int> currentDeckCards =
                    GameMgr.GetIns()?.GetDataMgr()?.GetCurrentDeckData();
                return CustomDeckStore.MatchFormatIdByCardIds(currentDeckCards);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 无法解析当前卡组的赛制：" +
                    exception.Message);
                return CustomFormats.UnlimitedId;
            }
        }

        /// <summary>对方（BattleEnemy 侧）血量生效的赛制；练习里 AI 永远无赛制。</summary>
        private static CustomFormatDefinition EnemyLifeFormat => Server.OnlineRuntime.IsEnabled
            ? PlayerSideFormat
            : CustomFormats.Unlimited;

        /// <summary>
        /// 进化点 / 开局费用的赛制：AI 对战里按用户要求对双方生效（AI 卡组和血量
        /// 仍走原版，但进化点与先后攻开局费用跟随赛制）；P2P 双方本就是同一份。
        /// </summary>
        private static CustomFormatDefinition EpPpFormat => PlayerSideFormat;

        // 网络对局（NetworkBattleManagerBase 不重写四参重载）直接走 base。
        // SingleBattleMgr 会先经过自己的前缀（AI 滑轨血量 / 剧情脚本数值优先）。
        [HarmonyPatch(
            typeof(BattleManagerBase),
            nameof(BattleManagerBase.SetupInitialGameState),
            new[] { typeof(bool), typeof(bool), typeof(int), typeof(int) })]
        [HarmonyPrefix]
        private static void BattleManagerBase_SetupInitialGameState_Prefix(
            BattleManagerBase __instance,
            ref int playerMaxLife,
            ref int enemyMaxLife)
        {
            if (__instance is SingleBattleMgr)
            {
                return;
            }
            ApplySideLife(PlayerSideFormat, ref playerMaxLife);
            ApplySideLife(EnemyLifeFormat, ref enemyMaxLife);
        }

        // 单机对局（练习/剧情 vs AI）：只把我方血量换成赛制值；AI 侧保持
        // 滑轨给定的上限（SingleBattleMgr 重写里会从 AITestGlobal.AI_MAX_LIFE 取）。
        [HarmonyPatch(
            typeof(SingleBattleMgr),
            nameof(SingleBattleMgr.SetupInitialGameState),
            new[] { typeof(bool), typeof(bool), typeof(int), typeof(int) })]
        [HarmonyPrefix]
        private static void SingleBattleMgr_SetupInitialGameState_Prefix(
            ref int playerMaxLife)
        {
            ApplySideLife(PlayerSideFormat, ref playerMaxLife);
        }

        // EP 补偿（费用方案的同构实现，作用于数值源头）：引擎在 SetupEvolCount
        // 里用静态只读字段 FIRST_PLAYER_EP_NUM（=2）初始化先攻的可用 EP 与上限
        // （IL 已验证：ldloc.0, ldsfld FIRST_PLAYER_EP_NUM ×2, ldc.i4.5, call
        // SetPlayerInitialEp）。转译这两个 ldsfld 为 GetFirstPlayerEpNum()——
        // 补偿开启时返回 3，否则返回原字段值。原生的一切（面板 3 点布局按
        // ShowPpEp(EpTotal<=2) 自动切换、解锁后画 3 点、解锁前显示倒计时数字）
        // 全部自然正确，显示层零补丁。后攻的 SECOND_PLAYER_EP_NUM（=3）不动。
        // 16 参初始化（教程/断线恢复）不经过这里，走存档快照值。
        [HarmonyPatch(typeof(BattleManagerBase), nameof(BattleManagerBase.SetupEvolCount))]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> BattleManagerBase_SetupEvolCount_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            System.Reflection.FieldInfo firstPlayerEpNumField = AccessTools.Field(
                typeof(BattleManagerBase), "FIRST_PLAYER_EP_NUM");
            System.Reflection.MethodInfo getEpNum = AccessTools.Method(
                typeof(CustomFormatBattleRules), nameof(GetFirstPlayerEpNum));
            int replacementCount = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (firstPlayerEpNumField != null &&
                    instruction.opcode == OpCodes.Ldsfld &&
                    instruction.operand == firstPlayerEpNumField)
                {
                    replacementCount++;
                    yield return new CodeInstruction(OpCodes.Call, getEpNum)
                        .MoveLabelsFrom(instruction);
                    continue;
                }

                yield return instruction;
            }

            if (replacementCount != 2)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 预期在 SetupEvolCount 中加载两处 FIRST_PLAYER_EP_NUM，" +
                    $"但实际改变了 {replacementCount} 处。");
            }
        }

        // SetupEvolCount 转译的回调：先攻侧的可用 EP 与上限。补偿开启时 3
        // （与后攻相同），否则返回引擎原字段值 2（原版规则）。
        internal static int GetFirstPlayerEpNum()
        {
            try
            {
                CustomFormatDefinition definition = EpPpFormat;
                if (definition?.FirstPlayerEpCompensation == true)
                {
                    return 3;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] EP 来源回退到原生值：" +
                    exception.Message);
            }
            return BattleManagerBase.FIRST_PLAYER_EP_NUM;
        }

        // 面板槽位布局：ShowPpEp 的布局决策（EpTotal<=2 → 2 点槽）发生在 EP
        // 补偿之前，补偿侧面板会留在 2 点槽位（实测只显示 2 个灭点）。这里
        // 对补偿侧（先攻 + EP 补偿开）强制 3 点槽位——与后攻面板同款，槽位
        // 由 ShowPpEp 摆成熄灭样式，解锁回合原生点亮。PlayerStatusPanelControl
        // 只挂在玩家侧、EnemyStatusPanelControl 只挂在敌方侧，类即身份。
        [HarmonyPatch(typeof(PlayerStatusPanelControl), nameof(PlayerStatusPanelControl.ShowPpEp))]
        [HarmonyPrefix]
        private static void PlayerStatusPanelControl_ShowPpEp_Prefix(ref bool isNotEPMax3)
        {
            if (isNotEPMax3 && EpPpFormat?.FirstPlayerEpCompensation == true &&
                BattleManagerBase.GetIns()?.IsFirst == true)
            {
                isNotEPMax3 = false;
            }
        }

        [HarmonyPatch(typeof(EnemyStatusPanelControl), nameof(EnemyStatusPanelControl.ShowPpEp))]
        [HarmonyPrefix]
        private static void EnemyStatusPanelControl_ShowPpEp_Prefix(ref bool isNotEPMax3)
        {
            if (isNotEPMax3 && EpPpFormat?.FirstPlayerEpCompensation == true &&
                BattleManagerBase.GetIns()?.IsFirst == false)
            {
                isNotEPMax3 = false;
            }
        }

        // 初始化的最后一步：把应用赛制血量的一侧补满到上限（InitBaseMaxLife 不动
        // 当前生命），并显式刷新进化点指示器（面板此时尚未构建时跳过，开局演出
        // OpeningShowBattleUIVfx 稍后会再读一次状态）。
        [HarmonyPatch(typeof(BattleManagerBase), nameof(BattleManagerBase.SetupEvolCount))]
        [HarmonyPostfix]
        private static void BattleManagerBase_SetupEvolCount_Postfix(
            BattleManagerBase __instance)
        {
            RefreshSide(__instance.BattlePlayer, PlayerSideFormat);
            RefreshSide(__instance.BattleEnemy, EnemyLifeFormat);
        }

        // 开局 PP：原生 TurnStart 里的恢复量写死为「+1」（反编译：
        // count = IsTurnStartFixedPP ? 0 : (1 + num)）。转译这一个常量——
        // 该侧第一回合（Turn == 1）换成 GetTurnStartPpRecovery 返回的
        // 「赛制开局 PP - 1」，原生 AddPpTotal 的动画从一开始就带正确目标
        // 创建，费用条 / 数字天然同步（事后改写会被排队的动画盖回旧值，
        // 前两个版本都败在这里；且 prefix 挂基类对重写了 TurnStart 的
        // BattlePlayer 根本不触发）。匹配序列取自反编译：ldc.i4.1,
        // ldloc.<num>, add, br.s, ldc.i4.0（三元表达式的两臂）。
        [HarmonyPatch(typeof(BattlePlayerBase), nameof(BattlePlayerBase.TurnStart))]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> BattlePlayerBase_TurnStart_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = new List<CodeInstruction>(instructions);
            int replacementCount = 0;
            for (int index = 0; index + 4 < code.Count; index++)
            {
                if (!IsPpRecoveryPattern(code, index))
                {
                    continue;
                }

                CodeInstruction literal = code[index];
                code[index] = new CodeInstruction(OpCodes.Ldarg_0)
                    .MoveLabelsFrom(literal);
                code.Insert(index + 1, new CodeInstruction(
                    OpCodes.Call,
                    AccessTools.Method(
                        typeof(CustomFormatBattleRules),
                        nameof(GetTurnStartPpRecovery))));
                replacementCount++;
                index += 2;
            }

            if (replacementCount != 1)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 预期 BattlePlayerBase.TurnStart 中恰好有一处" +
                    $"原生回合开始 PP 恢复字面量，但实际改变了 " +
                    $"{replacementCount} 处。");
            }
            return code;
        }

        private static bool IsPpRecoveryPattern(
            List<CodeInstruction> code,
            int index)
        {
            OpCode loadsLocal = code[index + 1].opcode;
            OpCode jump = code[index + 3].opcode;
            return code[index].opcode == OpCodes.Ldc_I4_1 &&
                (loadsLocal == OpCodes.Ldloc_0 || loadsLocal == OpCodes.Ldloc_1 ||
                    loadsLocal == OpCodes.Ldloc_2 || loadsLocal == OpCodes.Ldloc_3 ||
                    loadsLocal == OpCodes.Ldloc_S) &&
                code[index + 2].opcode == OpCodes.Add &&
                (jump == OpCodes.Br_S || jump == OpCodes.Br) &&
                code[index + 4].opcode == OpCodes.Ldc_I4_0;
        }

        // TurnStart 转译的回调：返回该侧本回合开局的 PP 恢复量（替换原版常量 1，
        // 表达式是「返回值 + num」，没有额外的原生 +1——此前返回 target - 1 是
        // 设计错误，每侧开局都恰好少 1 费）。第一回合按赛制给开局 PP（后攻开
        // 补偿则 +1）；其余回合 / 无赛制 / 出异常一律回原版 1。
        internal static int GetTurnStartPpRecovery(BattlePlayerBase side)
        {
            try
            {
                if (side == null || side.Turn != 1)
                {
                    return 1;
                }
                CustomFormatDefinition definition = EpPpFormat;
                if (definition?.StartPp.HasValue != true)
                {
                    return 1;
                }
                BattleManagerBase manager = BattleManagerBase.GetIns();
                bool isThatSideFirst = manager == null ||
                    side.IsPlayer == manager.IsFirst;
                int recovery = definition.StartPp.Value;
                if (!isThatSideFirst && definition.SecondPlayerPpCompensation == true)
                {
                    recovery++;
                }
                return Mathf.Clamp(recovery, 1, 10);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    "[CustomFormats] 回合开始 PP 恢复回退到原生 +1：" +
                    exception.Message);
                return 1;
            }
        }

        private static void ApplySideLife(
            CustomFormatDefinition definition,
            ref int maxLife)
        {
            if (definition?.MaxLife.HasValue == true)
            {
                maxLife = definition.MaxLife.Value;
            }
        }

        private static void RefreshSide(
            BattlePlayerBase player,
            CustomFormatDefinition definition)
        {
            if (player == null)
            {
                return;
            }

            if (definition?.MaxLife.HasValue == true)
            {
                int maxLife = definition.MaxLife.Value;
                int heal = maxLife - player.Class.Life;
                if (heal > 0)
                {
                    player.Class.ApplyHealing(
                        new BattleCardBase.HealParam(heal, player.Class, player.Class),
                        null);
                }
            }

            player.StatusPanelControl?.SetEp(
                player.EvolveWaitTurnCount,
                player.CurrentEpCount);
        }
    }
}
