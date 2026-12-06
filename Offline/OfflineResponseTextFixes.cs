using System;
using System.Collections.Generic;
using System.Linq;
using LitJson;

namespace Shadowbus
{
    /// <summary>
    /// 离线响应里的**文本术语**修正。
    ///
    /// `Mods/OfflinizedTasks/*.json`（以及各处生成的离线响应）里存的是**捕获当时那一种语言**的
    /// 字面文本 —— 游戏切语言也不会重新取，所以当初的译文有错，简繁两边就一起错。
    ///
    /// 实测到的那一处：国际服把「激奏」译成了「先谋」，主战者/斗蛐蛐的能力说明
    /// （`data.avatar_info.abilities.*.ability_desc` / `passive_ability_desc`）里到处都是；
    /// 国服和官方繁体都叫「激奏」。这类说明是在**加载页**展示的那一屏「能力介绍」，
    /// 所以玩家会在加载时看到那个错误说法。
    ///
    /// 这里在响应交给游戏之前按当前文本语言把错误说法换掉；换了多少条打一行日志。
    /// 以后发现别的错误说法，往 <see cref="Terms"/> 里加一行即可。
    /// </summary>
    internal static class OfflineResponseTextFixes
    {
        /// <summary>一处错误说法与它在简体/繁体下的正确说法。两边一样时两个值相同。</summary>
        private sealed class Term
        {
            public string Wrong;
            public string Chs;
            public string Cht;
        }

        private static readonly Term[] Terms =
        {
            // 国际服误译，国服/官方繁体都叫「激奏」
            new Term { Wrong = "先谋", Chs = "激奏", Cht = "激奏" },
            new Term { Wrong = "先謀", Chs = "激奏", Cht = "激奏" },
        };

        private static readonly HashSet<string> ReportedTerms = new HashSet<string>(StringComparer.Ordinal);

        private static int _replacedValues;

        private static int _appliedResponses;

        public static void Apply(JsonData data)
        {
            if (data == null)
            {
                return;
            }

            try
            {
                bool traditional = CnTextOverrides.IsTraditionalTextSelected();
                int before = _replacedValues;
                Walk(data, traditional);
                _appliedResponses++;

                if (_replacedValues != before)
                {
                    Plugin.Logger.LogInfo(
                        $"[OfflineText] 已修正 {_replacedValues - before} 处响应文本术语" +
                        $"（本次累计 {_replacedValues} 处，检查过 {_appliedResponses} 份响应）。");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[OfflineText] 修正离线响应文本失败：{exception.Message}");
            }
        }

        private static void Walk(JsonData node, bool traditional)
        {
            if (node == null)
            {
                return;
            }

            if (node.IsObject)
            {
                foreach (string key in node.Keys.ToList())
                {
                    JsonData value = node[key];
                    if (value == null)
                    {
                        continue;
                    }

                    if (value.IsString)
                    {
                        node[key] = Fix(value.ToString(), traditional);
                    }
                    else
                    {
                        Walk(value, traditional);
                    }
                }

                return;
            }

            if (node.IsArray)
            {
                for (int index = 0; index < node.Count; index++)
                {
                    JsonData value = node[index];
                    if (value == null)
                    {
                        continue;
                    }

                    if (value.IsString)
                    {
                        node[index] = Fix(value.ToString(), traditional);
                    }
                    else
                    {
                        Walk(value, traditional);
                    }
                }
            }
        }

        private static string Fix(string text, bool traditional)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            string fixedText = text;
            foreach (Term term in Terms)
            {
                string wrong = term.Wrong;
                if (fixedText.IndexOf(wrong, StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                string replacement = traditional ? term.Cht : term.Chs;
                int before = CountOccurrences(fixedText, wrong);
                fixedText = fixedText.Replace(wrong, replacement);
                _replacedValues += before;

                if (ReportedTerms.Add(wrong))
                {
                    Plugin.Logger.LogInfo(
                        $"[OfflineText] 离线响应里的「{wrong}」已改为「{replacement}」" +
                        "（国服/官方繁体的说法）。");
                }
            }

            return fixedText;
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0;
            int index = text.IndexOf(needle, StringComparison.Ordinal);
            while (index >= 0)
            {
                count++;
                index = text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
            }

            return count;
        }
    }
}
