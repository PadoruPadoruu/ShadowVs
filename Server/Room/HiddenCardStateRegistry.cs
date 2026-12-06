using System;
using System.Collections.Generic;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// Stores receiver-visible state for cards whose identity is still hidden.
    /// The official relay addressed these cards by index, so no card identity
    /// needs to be disclosed while the state is accumulated.
    /// </summary>
    internal sealed class HiddenCardStateRegistry
    {
        private readonly object _sync = new object();
        private readonly Dictionary<int, int> _hostSpellboost =
            new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestSpellboost =
            new Dictionary<int, int>();
        private readonly Dictionary<int, List<string>> _hostCostOperations =
            new Dictionary<int, List<string>>();
        private readonly Dictionary<int, List<string>> _guestCostOperations =
            new Dictionary<int, List<string>>();
        private readonly Dictionary<int, CombatState> _hostCombat =
            new Dictionary<int, CombatState>();
        private readonly Dictionary<int, CombatState> _guestCombat =
            new Dictionary<int, CombatState>();

        // 2026-10-09 普查新增：附着技能（attachTarget）也必须跨消息留存。
        //
        // RegisterAttach 给「手牌/牌堆里的暗置卡」附加技能（RegisterFilter →
        // AddSettingExecOrder 的 attach_skill / powerup / change_affiliation 分支，
        // 全卡表 776 张 attach_skill）时，HiddenAlterBridge 的 states 循环因为
        // FindKnownCard 返回 null 且没有 spellboost 而直接 continue —— token 当场丢失；
        // 等这张牌日后被打出/揭示，那条消息里并没有 attach 寄存器，接收端便彻底拿不到
        // attachTarget，附着技能（光环层）在接收端缺失。spellboost / cost / combat 都有
        // 持久化，attach 是同一族里唯一漏掉的。
        //
        // 存的是逐条的 token（PublishedActiveSkillCount 数字，或 baseCardId|skillIdx|isEvol
        // 日志码），写出时逗号连接——正是接收端 ReplaceReceivedCard.AddAttachedSkill /
        // ReplaceBuffInfoList / InheritedAffiliation 期望的形状。
        private readonly Dictionary<int, List<string>> _hostAttachTokens =
            new Dictionary<int, List<string>>();
        private readonly Dictionary<int, List<string>> _guestAttachTokens =
            new Dictionary<int, List<string>>();

        // 2026-10-10 普查新增：clan / tribe / unionburst 与 spellboost / cost / combat /
        // attach **同族**，也必须跨消息留存。原因见 HiddenAlterBridge.Inject：
        //   · states 循环里，卡牌仍暗置（FindKnownCard==null）时**只保留 spellboost**
        //     （建匿名 knownList 条目），其余字段整条丢弃；
        //   · 卡牌揭示时的 knownList 恢复循环也只恢复 spellboost / cost / combat / attach。
        // 以前 clan / tribe / unionburst 既没持久化、也没恢复 → 暗置卡上的阵营 / 种族 /
        // 连携变更在它日后被打出（揭示）时丢失。这与 attach 曾经漏掉的是同一个坑。
        //
        // tribe 存「接收端格式的单值字符串」（与 HiddenAlterBridge.WriteState 写出的形状
        // 一致：replace 优先，否则取最后一次 add）；clan / unionburst 存绝对值。
        private readonly Dictionary<int, int> _hostClan = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestClan = new Dictionary<int, int>();
        private readonly Dictionary<int, string> _hostTribe = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _guestTribe = new Dictionary<int, string>();
        private readonly Dictionary<int, int> _hostUnionburst = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestUnionburst = new Dictionary<int, int>();

        // 2026-10-17 普查新增：skyboundArt（奥义/解放奥义累计减少次数）与 setChantCount
        // （吟唱值）与 unionburst **同族**——都是「持有者本地演化、对手看不到」的私有计数，
        // 服务端只做账本与揭示时投影。二者在 PC 客户端里没有 NetworkSkill 变体发寄存器
        // （详见 HiddenPrivateCountSync 注释），由本模组的补丁申报。
        private readonly Dictionary<int, int> _hostSkyboundArt = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestSkyboundArt = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _hostSetChantCount = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestSetChantCount = new Dictionary<int, int>();

        // 吟唱与上面几个字段有一个本质区别：接收端消费它的方式是
        //   ChantCountSetModifier(值)  →  SkillApplyInformation.GiveChantCount(...)
        // 也就是**再挂一个 modifier**，不是覆盖。同一条 knownList 条目只要被投影两次，
        // 接收端的吟唱值就会变成 2×值（2026-10-17 房间 656454：双端 key3 差 22 = 2×11，
        // 11 正是 key3 里吟唱的权重，即某张战场卡的吟唱值两端差 2）。
        //
        // 所以这里必须区分「账本里的最新值」与「已经投影给接收端的值」：只有两者
        // 不同才产生一次投影，投影即结算（pending 弹出、projected 记下）。
        private readonly Dictionary<int, int> _hostChantPending = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestChantPending = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _hostChantProjected = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestChantProjected = new Dictionary<int, int>();

        // unionburst / skyboundArt 是**累加**语义（接收端
        //   UnionBurstCountAddModifier(-v) / SkyboundArtCountAddModifier(-v)
        // 的 Calc 都是 += ，见 Assembly-CSharp:56326 / 56355），而账本记的是
        // **累计减少量**。所以投影时必须算「本次新增了多少」，否则同一条累计值
        // 被投两次就会扣两次（多扣一倍）。
        private readonly Dictionary<int, int> _hostUnionburstProjected = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestUnionburstProjected = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _hostSkyboundProjected = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _guestSkyboundProjected = new Dictionary<int, int>();

        internal void Reset()
        {
            lock (_sync)
            {
                _hostSpellboost.Clear();
                _guestSpellboost.Clear();
                _hostCostOperations.Clear();
                _guestCostOperations.Clear();
                _hostCombat.Clear();
                _guestCombat.Clear();
                _hostAttachTokens.Clear();
                _guestAttachTokens.Clear();
                _hostClan.Clear();
                _guestClan.Clear();
                _hostTribe.Clear();
                _guestTribe.Clear();
                _hostUnionburst.Clear();
                _guestUnionburst.Clear();
                _hostSkyboundArt.Clear();
                _guestSkyboundArt.Clear();
                _hostSetChantCount.Clear();
                _guestSetChantCount.Clear();
                _hostChantPending.Clear();
                _guestChantPending.Clear();
                _hostChantProjected.Clear();
                _guestChantProjected.Clear();
                _hostUnionburstProjected.Clear();
                _guestUnionburstProjected.Clear();
                _hostSkyboundProjected.Clear();
                _guestSkyboundProjected.Clear();
            }
        }

        internal bool ApplySpellboost(
            bool isHost,
            int index,
            string operation,
            out int absoluteValue)
        {
            absoluteValue = 0;
            if (index <= 0 || string.IsNullOrEmpty(operation))
                return false;

            char kind = operation[0];
            if ((kind != 'a' && kind != 's') ||
                !int.TryParse(operation.Substring(1), out int value))
            {
                return false;
            }

            lock (_sync)
            {
                Dictionary<int, int> states = isHost
                    ? _hostSpellboost
                    : _guestSpellboost;
                states.TryGetValue(index, out int current);
                absoluteValue = kind == 'a' ? current + value : value;
                if (absoluteValue < 0)
                    absoluteValue = 0;
                states[index] = absoluteValue;
                return true;
            }
        }

        internal bool TryGetSpellboost(bool isHost, int index, out int value)
        {
            value = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> states = isHost
                    ? _hostSpellboost
                    : _guestSpellboost;
                return states.TryGetValue(index, out value);
            }
        }

        /// <summary>
        /// Persists a raw cost modifier in sender order. Keeping the operation
        /// instead of guessing an absolute value lets the reveal projection
        /// apply the same ordered modifier stack once the card identity is
        /// known.
        /// </summary>
        internal bool ApplyCostOperation(bool isHost, int index, string operation)
        {
            if (index <= 0 || string.IsNullOrEmpty(operation))
                return false;

            char kind = operation[0];
            if (kind != 'a' && kind != 's' && kind != 'd' && kind != 'D')
                return false;
            if (!int.TryParse(operation.Substring(1).TrimStart('+'), out _))
                return false;

            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostCostOperations
                    : _guestCostOperations;
                if (!states.TryGetValue(index, out List<string> operations))
                {
                    operations = new List<string>();
                    states[index] = operations;
                }
                operations.Add(operation);
                return true;
            }
        }

        internal IList<string> GetCostOperations(bool isHost, int index)
        {
            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostCostOperations
                    : _guestCostOperations;
                if (!states.TryGetValue(index, out List<string> operations))
                    return Array.Empty<string>();
                return new List<string>(operations);
            }
        }

        /// <summary>
        /// 撤销最后一次费用修正（type=del）。RegisterCostChangeCard 在
        /// OnSkillStopEnd 时以 type="del" 重发同一个 idx + 同一个 cost 操作，
        /// 语义就是「把这条修正摘掉」。修正栈按到达顺序累积，故按后进先出弹出。
        ///
        /// 以前 HiddenAlterBridge 完全没看 type，del 被当成又一条 add 累加进去，
        /// 结果暗置卡揭示时算出来的费用比真实值低。接收端只对 cardId>0 的条目应用
        /// cost（NetworkBattleData.ReplaceReceivedCards 对 CardId==0 的条目只处理
        /// spellboost），所以这个偏差只在揭示那一刻显形，正是要在这里修掉。
        /// </summary>
        internal bool RemoveLastCostOperation(bool isHost, int index)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostCostOperations
                    : _guestCostOperations;
                if (!states.TryGetValue(index, out List<string> operations) ||
                    operations.Count == 0)
                {
                    return false;
                }
                operations.RemoveAt(operations.Count - 1);
                if (operations.Count == 0)
                    states.Remove(index);
                return true;
            }
        }

        internal bool HasCostOperations(bool isHost, int index)
        {
            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostCostOperations
                    : _guestCostOperations;
                return states.TryGetValue(index, out List<string> operations) &&
                    operations.Count > 0;
            }
        }

        /// <summary>
        /// Records an ordered attack/life modifier without exposing the card.
        /// A set supersedes prior additions; additions after the set remain
        /// representable by the stock receiver's set-then-add fields.
        /// </summary>
        internal bool ApplyCombatOperation(
            bool isHost,
            int index,
            string key,
            string operation)
        {
            if (index <= 0 ||
                (key != "atk" && key != "life") ||
                string.IsNullOrEmpty(operation))
            {
                return false;
            }

            char kind = operation[0];
            if ((kind != 'a' && kind != 's') ||
                !int.TryParse(operation.Substring(1).TrimStart('+'), out int value))
            {
                return false;
            }

            lock (_sync)
            {
                Dictionary<int, CombatState> states = isHost
                    ? _hostCombat
                    : _guestCombat;
                if (!states.TryGetValue(index, out CombatState state))
                {
                    state = new CombatState();
                    states[index] = state;
                }

                if (key == "atk")
                {
                    if (kind == 's')
                    {
                        state.SetAtk = value;
                        state.AddAtk = null;
                    }
                    else
                    {
                        state.AddAtk = (state.AddAtk ?? 0) + value;
                    }
                }
                else if (kind == 's')
                {
                    state.SetLife = value;
                    state.AddLife = null;
                }
                else
                {
                    state.AddLife = (state.AddLife ?? 0) + value;
                }
                return true;
            }
        }

        internal bool TryGetCombatState(
            bool isHost,
            int index,
            out int? addAtk,
            out int? setAtk,
            out int? addLife,
            out int? setLife)
        {
            addAtk = null;
            setAtk = null;
            addLife = null;
            setLife = null;
            lock (_sync)
            {
                Dictionary<int, CombatState> states = isHost
                    ? _hostCombat
                    : _guestCombat;
                if (!states.TryGetValue(index, out CombatState state))
                    return false;
                addAtk = state.AddAtk;
                setAtk = state.SetAtk;
                addLife = state.AddLife;
                setLife = state.SetLife;
                return true;
            }
        }

        /// <summary>
        /// 记录一条附着技能 token。同一张卡可以叠多个附着技能，按到达顺序累积；
        /// 重复 token 不重复记录（接收端会按 count 逐个 resolve，重复等于重复附着）。
        /// </summary>
        internal bool ApplyAttachToken(bool isHost, int index, string token)
        {
            if (index <= 0 || string.IsNullOrEmpty(token))
                return false;

            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostAttachTokens
                    : _guestAttachTokens;
                if (!states.TryGetValue(index, out List<string> tokens))
                {
                    tokens = new List<string>();
                    states[index] = tokens;
                }
                if (tokens.Contains(token))
                    return false;
                tokens.Add(token);
                return true;
            }
        }

        /// <summary>
        /// 撤销一条附着技能 token（type=del：技能停止附着）。接收端没有任何「移除
        /// 已附着技能」的字段，所以这里至少要把服务端自己记的 token 撤掉，否则这张
        /// 牌日后揭示时会被重新附上一个早就该消失的技能。
        /// </summary>
        internal bool RemoveAttachToken(bool isHost, int index, string token)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostAttachTokens
                    : _guestAttachTokens;
                if (!states.TryGetValue(index, out List<string> tokens))
                    return false;
                if (tokens.Count == 0)
                    return false;

                if (string.IsNullOrEmpty(token))
                {
                    tokens.RemoveAt(tokens.Count - 1);
                }
                else if (!tokens.Remove(token))
                {
                    // 寄存器里的 token 与记录对不上时，保守地弹出最后一条：del 的语义
                    // 就是「少一个附着」。
                    tokens.RemoveAt(tokens.Count - 1);
                }
                if (tokens.Count == 0)
                    states.Remove(index);
                return true;
            }
        }

        /// <summary>
        /// 取该索引累积的附着技能 token（逗号连接）。返回 false 表示没有记录。
        /// </summary>
        internal bool TryGetAttachTokens(bool isHost, int index, out string joined)
        {
            joined = null;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, List<string>> states = isHost
                    ? _hostAttachTokens
                    : _guestAttachTokens;
                if (!states.TryGetValue(index, out List<string> tokens) ||
                    tokens.Count == 0)
                {
                    return false;
                }
                joined = string.Join(",", tokens);
                return true;
            }
        }

        /// <summary>
        /// 记录阵营变更（RegisterAttach 的 clan，绝对值覆盖）。
        /// </summary>
        internal bool ApplyClan(bool isHost, int index, int clan)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                (isHost ? _hostClan : _guestClan)[index] = clan;
                return true;
            }
        }

        internal bool TryGetClan(bool isHost, int index, out int clan)
        {
            clan = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostClan : _guestClan).TryGetValue(index, out clan);
            }
        }

        /// <summary>
        /// 记录种族变更。存的是**接收端格式的单值字符串**（与 WriteState 写出的形状一致）：
        /// replace("sN") 优先，否则取最后一次 add("aN")。接收端
        /// ReplaceReceivedCard 用 CardParameter.CreateTribeList(Tribe) 解析并做 CHANGE 替换。
        /// </summary>
        internal bool ApplyTribe(bool isHost, int index, string tribeValue)
        {
            if (index <= 0 || string.IsNullOrEmpty(tribeValue))
                return false;

            lock (_sync)
            {
                (isHost ? _hostTribe : _guestTribe)[index] = tribeValue;
                return true;
            }
        }

        internal bool TryGetTribe(bool isHost, int index, out string tribeValue)
        {
            tribeValue = null;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostTribe : _guestTribe).TryGetValue(index, out tribeValue);
            }
        }

        /// <summary>
        /// 记录连携计数（RegisterChangeUnionBurstCount 的 unionburst，接收端按绝对值消费）。
        /// </summary>
        internal bool ApplyUnionburst(bool isHost, int index, int value)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                (isHost ? _hostUnionburst : _guestUnionburst)[index] = value;
                return true;
            }
        }

        internal bool TryGetUnionburst(bool isHost, int index, out int value)
        {
            value = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostUnionburst : _guestUnionburst).TryGetValue(index, out value);
            }
        }

        /// <summary>
        /// 记录奥义 / 解放奥义的**累计减少次数**（接收端 <c>NetworkParameter.skyboundArt</c>
        /// 的语义就是它，<c>InheritedSkillValue</c>:160178 会给两个计数各补 <c>-value</c>）。
        /// </summary>
        internal bool ApplySkyboundArt(bool isHost, int index, int ticks)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                (isHost ? _hostSkyboundArt : _guestSkyboundArt)[index] = ticks;
                return true;
            }
        }

        internal bool TryGetSkyboundArt(bool isHost, int index, out int ticks)
        {
            ticks = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostSkyboundArt : _guestSkyboundArt).TryGetValue(index, out ticks);
            }
        }

        /// <summary>
        /// 记录吟唱值（绝对值，接收端 <c>NetworkParameter.setChantCount</c> 消费）。
        ///
        /// 只有当这个值与「上一次已经投影给接收端的值」不同时，才排入待投影队列——
        /// 接收端的消费方式是再挂一个 <c>ChantCountSetModifier</c>，同值重复投影
        /// 会让吟唱值成倍增长（详见字段区的注释）。
        /// </summary>
        internal bool ApplySetChantCount(bool isHost, int index, int value)
        {
            if (index <= 0)
                return false;

            lock (_sync)
            {
                (isHost ? _hostSetChantCount : _guestSetChantCount)[index] = value;

                Dictionary<int, int> projected = isHost
                    ? _hostChantProjected
                    : _guestChantProjected;
                Dictionary<int, int> pending = isHost
                    ? _hostChantPending
                    : _guestChantPending;

                if (projected.TryGetValue(index, out int already) && already == value)
                {
                    pending.Remove(index);
                    return false;
                }

                pending[index] = value;
                return true;
            }
        }

        internal bool TryGetSetChantCount(bool isHost, int index, out int value)
        {
            value = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                return (isHost ? _hostSetChantCount : _guestSetChantCount).TryGetValue(index, out value);
            }
        }

        /// <summary>
        /// 取一次「尚未投影」的吟唱值，并立即结算。返回 true 表示**本条报文**必须
        /// 把它写进 knownList 的 <c>setChantCount</c>；返回 false 表示接收端已经
        /// 拿到过这个值，不能再投一次。
        /// </summary>
        internal bool TryConsumeChantProjection(bool isHost, int index, out int value)
        {
            value = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                Dictionary<int, int> pending = isHost
                    ? _hostChantPending
                    : _guestChantPending;
                if (!pending.TryGetValue(index, out value))
                    return false;

                pending.Remove(index);
                (isHost ? _hostChantProjected : _guestChantProjected)[index] = value;
                return true;
            }
        }

        /// <summary>
        /// 取「自上次投影以来新增的连携减少量」，并结算。
        ///
        /// 账本存的是**累计减少量**（客户端申报的绝对值，便于去重与抗丢包），
        /// 而接收端消费方式是 <c>UnionBurstCountAddModifier(-v)</c>，算子是 +=，
        /// 所以这里必须把累计值换算成**增量**再投：同一条累计值投两次会让接收端
        /// 扣两次。
        /// </summary>
        internal bool TryConsumeUnionburstDelta(bool isHost, int index, out int delta)
        {
            delta = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                if (!(isHost ? _hostUnionburst : _guestUnionburst).TryGetValue(index, out int absolute))
                    return false;

                Dictionary<int, int> projected = isHost
                    ? _hostUnionburstProjected
                    : _guestUnionburstProjected;
                int already = projected.TryGetValue(index, out int p) ? p : 0;
                delta = absolute - already;
                if (delta <= 0)
                    return false;

                projected[index] = absolute;
                return true;
            }
        }

        /// <summary>
        /// 取「自上次投影以来新增的奥义/解放奥义减少量」，并结算。
        /// 语义与 <see cref="TryConsumeUnionburstDelta"/> 相同（接收端是 += 累加）。
        /// </summary>
        internal bool TryConsumeSkyboundDelta(bool isHost, int index, out int delta)
        {
            delta = 0;
            if (index <= 0)
                return false;

            lock (_sync)
            {
                if (!(isHost ? _hostSkyboundArt : _guestSkyboundArt).TryGetValue(index, out int absolute))
                    return false;

                Dictionary<int, int> projected = isHost
                    ? _hostSkyboundProjected
                    : _guestSkyboundProjected;
                int already = projected.TryGetValue(index, out int p) ? p : 0;
                delta = absolute - already;
                if (delta <= 0)
                    return false;

                projected[index] = absolute;
                return true;
            }
        }

        /// <summary>
        /// Drops all hidden modifiers after a card leaves the hidden lifetime
        /// represented by this index. The caller performs this only after the
        /// current message has been projected, so a reveal still carries its
        /// final state.
        /// </summary>
        internal void Clear(bool isHost, int index)
        {
            if (index <= 0)
                return;

            lock (_sync)
            {
                Dictionary<int, int> spellboost = isHost
                    ? _hostSpellboost
                    : _guestSpellboost;
                Dictionary<int, List<string>> costs = isHost
                    ? _hostCostOperations
                    : _guestCostOperations;
                Dictionary<int, CombatState> combat = isHost
                    ? _hostCombat
                    : _guestCombat;
                Dictionary<int, List<string>> attach = isHost
                    ? _hostAttachTokens
                    : _guestAttachTokens;
                spellboost.Remove(index);
                costs.Remove(index);
                combat.Remove(index);
                attach.Remove(index);
                (isHost ? _hostClan : _guestClan).Remove(index);
                (isHost ? _hostTribe : _guestTribe).Remove(index);
                (isHost ? _hostUnionburst : _guestUnionburst).Remove(index);
                (isHost ? _hostSkyboundArt : _guestSkyboundArt).Remove(index);
                (isHost ? _hostSetChantCount : _guestSetChantCount).Remove(index);
                // pending / projected 也要跟着作废：索引会被下一张牌复用，
                // 残留的 projected 会让新牌第一次吟唱变化被误判成「已经投影过」。
                (isHost ? _hostChantPending : _guestChantPending).Remove(index);
                (isHost ? _hostChantProjected : _guestChantProjected).Remove(index);
                (isHost ? _hostUnionburstProjected : _guestUnionburstProjected).Remove(index);
                (isHost ? _hostSkyboundProjected : _guestSkyboundProjected).Remove(index);
            }
        }

        private sealed class CombatState
        {
            internal int? AddAtk;
            internal int? SetAtk;
            internal int? AddLife;
            internal int? SetLife;
        }
    }
}
