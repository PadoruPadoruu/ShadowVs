using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Wizard;

namespace Shadowbus
{
    /// <summary>
    /// 联机 mod 卡数据一致性核对：双方各自把「自己卡组涉及的每张卡的补丁定义」
    /// 做成 {卡号: 定义指纹} 表并交换比对——
    /// - 一方涉及的卡另一方没有任何补丁定义（键不一致）→ 拒绝（数据必然不同）；
    /// - 同一张卡的定义内容不同（指纹不同）→ 拒绝（"都一样"）。
    ///
    /// 「涉及」的判定与加载规则（CardMasterPatcher.ApplyCardMasterPatches）同源：
    /// Mods/CardMaster 下每个含 json 的一级子文件夹 + 根目录都是补丁文件，
    /// 每个文件是 CardParameterPatch 数组——newCard=false 修改 templateCardId 指向的
    /// 原版卡，newCard=true 新增 cardId 这张卡。卡组卡经由技能文本列（Skill/
    /// SkillOption/SkillCondition/...，正是 SkillCreator.CreateBuildInfo 的输入）
    /// 引用衍生 token 卡，因此候选集合按引用递归展开；mod 改写后的运行时文本
    /// 也在这里，mod 新加的 token 引用同样能被抽到。
    ///
    /// 比对粒度是「卡」而不是「文件」（2026-10-09 用户要求）：一个补丁文件里
    /// 既有卡组用到的补丁、也有没用到的自定义卡时，只有用到的那些卡参与比对，
    /// 文件里无关的卡不再把整个文件拖进来——「mod 卡不在卡组里就不该拦进房」。
    /// </summary>
    internal static class ModCardSync
    {
        private static readonly Regex CardIdPattern = new Regex(@"\d{8,}", RegexOptions.Compiled);

        /// <summary>
        /// 构建卡组涉及的每张卡的补丁定义指纹表。buildError 非空表示本地核对环境失败
        /// （文件系统/解析异常），调用方应拒绝选卡而不是放行。
        /// 键=卡号（十进制字符串），值=该卡全部补丁定义（按文件序+文件内序拼接）的哈希。
        /// </summary>
        internal static Dictionary<string, string> BuildDeckFingerprintTable(
            IEnumerable<int> deckCardIds,
            out string buildError)
        {
            buildError = null;
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                CardMaster master = CardMaster.GetInstanceForBattle();
                List<CardParameterPatch> allPatches = ScanModPatches(master);

                // 卡号 → 该卡的全部补丁定义（序列化后的 JSON，按文件序+文件内序拼接）。
                // 只按卡归组，不按文件归组：文件里无关的卡不参与比对。
                Dictionary<int, List<string>> patchesByCard =
                    new Dictionary<int, List<string>>();
                foreach (CardParameterPatch patch in allPatches)
                {
                    if (patch == null)
                        continue;
                    int cardKey = patch.newCard ? patch.cardId : patch.templateCardId;
                    if (cardKey <= 0)
                        continue;
                    List<string> definitions;
                    if (!patchesByCard.TryGetValue(cardKey, out definitions))
                    {
                        definitions = new List<string>();
                        patchesByCard[cardKey] = definitions;
                    }
                    definitions.Add(JsonConvert.SerializeObject(patch));
                }

                // 卡组卡 → 技能文本引用的卡（token 等）递归展开。BFS + visited 防环。
                HashSet<int> involvedCards = new HashSet<int>();
                Queue<int> pending = new Queue<int>();
                if (deckCardIds != null)
                {
                    foreach (int cardId in deckCardIds)
                    {
                        if (cardId > 0 && visitedAdd(involvedCards, cardId))
                            pending.Enqueue(cardId);
                    }
                }
                while (pending.Count > 0)
                {
                    int cardId = pending.Dequeue();
                    CardParameter parameter = TryGetCard(master, cardId);
                    if (parameter == null)
                        continue;
                    foreach (int referencedId in EnumerateReferencedCardIds(master, parameter))
                    {
                        if (visitedAdd(involvedCards, referencedId))
                            pending.Enqueue(referencedId);
                    }
                }

                foreach (KeyValuePair<int, List<string>> entry in patchesByCard)
                {
                    if (involvedCards.Contains(entry.Key))
                        table[entry.Key.ToString(CultureInfo.InvariantCulture)] =
                            HashText(string.Join("\n", entry.Value));
                }
            }
            catch (Exception ex)
            {
                buildError = ex.Message;
                Plugin.Logger.LogError($"[ModCardSync] 构建指纹表失败：{ex}");
            }
            return table;
        }

        /// <summary>
        /// 比对双方指纹表（键=卡号）：键集合必须一致（同一张卡双方都有定义——
        /// 一方改了、另一方没改，数据必然不同）、同键指纹必须一致（定义内容一样）。
        /// 不一致时 reason 给出可读差异说明。
        /// </summary>
        internal static bool TryCompareTables(
            Dictionary<string, string> host,
            Dictionary<string, string> guest,
            out string reason)
        {
            reason = null;
            host = host ?? new Dictionary<string, string>(StringComparer.Ordinal);
            guest = guest ?? new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string cardId in host.Keys)
            {
                if (!guest.ContainsKey(cardId))
                {
                    reason = $"mod 卡「{cardId}」只有房主有补丁定义（对方 Mods\\CardMaster " +
                        "缺少相关文件）——这张卡在双方对局里数据会不同";
                    return false;
                }
            }
            foreach (string cardId in guest.Keys)
            {
                if (!host.ContainsKey(cardId))
                {
                    reason = $"mod 卡「{cardId}」只有访客有补丁定义（房主 Mods\\CardMaster " +
                        "缺少相关文件）——这张卡在双方对局里数据会不同";
                    return false;
                }
            }
            foreach (KeyValuePair<string, string> entry in host)
            {
                string guestHash;
                if (guest.TryGetValue(entry.Key, out guestHash) &&
                    !string.Equals(entry.Value, guestHash, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"mod 卡「{entry.Key}」双方补丁定义不一致（本地文件可能版本不同），请与对方核对";
                    return false;
                }
            }
            return true;
        }

        private static bool visitedAdd(HashSet<int> set, int cardId)
        {
            return set.Add(cardId);
        }

        private static CardParameter TryGetCard(CardMaster master, int cardId)
        {
            try
            {
                return cardId > 0 ? master.GetCardParameterFromId(cardId) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 卡的技能文本列（SkillCreator.CreateBuildInfo 的全部输入，含普通与进化
        /// 两段）里出现的、真实存在的卡 id——即这张卡在对局中可能引用的衍生物。
        /// </summary>
        private static IEnumerable<int> EnumerateReferencedCardIds(
            CardMaster master,
            CardParameter parameter)
        {
            var text = new StringBuilder();
            Append(text, parameter.Skill);
            Append(text, parameter.SkillTiming);
            Append(text, parameter.SkillCondition);
            Append(text, parameter.SkillTarget);
            Append(text, parameter.SkillOption);
            Append(text, parameter.SkillPreprocess);
            if (text.Length == 0)
                yield break;

            foreach (Match match in CardIdPattern.Matches(text.ToString()))
            {
                int cardId;
                if (int.TryParse(match.Value, out cardId) &&
                    cardId > 0 && TryGetCard(master, cardId) != null)
                {
                    yield return cardId;
                }
            }
        }

        private static void Append(StringBuilder sb, string value)
        {
            if (!string.IsNullOrEmpty(value))
                sb.Append(value).Append('\n');
        }

        /// <summary>
        /// 扫描 Mods/CardMaster 的全部补丁定义，返回按「文件序（路径升序）+ 文件内序」
        /// 排列的补丁列表。扫描规则与 ApplyCardMasterPatches 相同；解析失败的文件与
        /// 加载行为一致，不参与核对（它根本不会生效）。
        /// </summary>
        private static List<CardParameterPatch> ScanModPatches(CardMaster master)
        {
            var result = new List<CardParameterPatch>();
            string root = Plugin.CardMasterPath;
            var rootDirectory = new DirectoryInfo(root);
            if (!rootDirectory.Exists)
                return result;

            var files = new List<FileInfo>();
            foreach (DirectoryInfo cardFolder in rootDirectory.GetDirectories())
            {
                files.AddRange(cardFolder.GetFiles("*.json"));
                // 二级子文件夹与 ApplyCardMasterPatches 的扫描保持同深度（2026-10-04）。
                foreach (DirectoryInfo seriesFolder in cardFolder.GetDirectories())
                    files.AddRange(seriesFolder.GetFiles("*.json"));
            }
            files.AddRange(rootDirectory.GetFiles("*.json"));

            foreach (FileInfo file in files.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                List<CardParameterPatch> patches;
                try
                {
                    patches = JsonConvert.DeserializeObject<List<CardParameterPatch>>(
                        File.ReadAllText(file.FullName));
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogDebug(
                        $"[ModCardSync] 跳过无法读取的补丁文件 {file.Name}：{ex.Message}");
                    continue;
                }
                if (patches == null || patches.Count == 0)
                    continue;
                result.AddRange(patches);
            }
            return result;
        }

        /// <summary>定义文本指纹：SHA-256 前 8 字节的 hex（与旧文件指纹同长度）。</summary>
        private static string HashText(string text)
        {
            byte[] content = Encoding.UTF8.GetBytes(text ?? string.Empty);
            using (System.Security.Cryptography.SHA256 sha =
                System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(content);
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }
    }
}
