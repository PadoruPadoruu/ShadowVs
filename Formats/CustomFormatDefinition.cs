using Newtonsoft.Json;
using System.Collections.Generic;

namespace Shadowbus
{
    /// <summary>
    /// 自定义赛制定义
    /// </summary>
    public class CustomFormatDefinition
    {
        /// <summary>
        /// 赛制 ID（唯一标识符）
        /// </summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>
        /// 显示名称（直接显示这一份简体文本；游戏字库已简繁双向兼容，不再单备繁体字段）
        /// </summary>
        [JsonProperty("displayName")]
        public string DisplayName { get; set; }

        /// <summary>
        /// 界面上真正显示的名字：就是 <see cref="DisplayName"/>。
        /// </summary>
        [JsonIgnore]
        public string LocalizedDisplayName => DisplayName;

        /// <summary>
        /// 卡组大小限制（null 表示无限制）
        /// </summary>
        [JsonProperty("deckSizeLimit")]
        public int? DeckSizeLimit { get; set; }

        /// <summary>
        /// 同名卡牌数量限制（null 表示无限制）
        /// </summary>
        [JsonProperty("sameCardLimit")]
        public int? SameCardLimit { get; set; }

        /// <summary>
        /// Token 卡牌总数限制（null 表示无限制）
        /// </summary>
        [JsonProperty("tokenCardTotalLimit")]
        public int? TokenCardTotalLimit { get; set; }

        /// <summary>
        /// 同名 Token 卡牌数量限制（null 表示无限制）
        /// </summary>
        [JsonProperty("tokenSameCardLimit")]
        public int? TokenSameCardLimit { get; set; }

        /// <summary>
        /// 卡组最多能包含的职业数（1-8，中立卡不计入；null 表示不限制）。
        /// </summary>
        [JsonProperty("maxClassCount")]
        public int? MaxClassCount { get; set; }

        /// <summary>
        /// 副职业卡数量限制（非主职业且非中立的卡；null 表示无限制）。
        /// </summary>
        [JsonProperty("offClassCardLimit")]
        public int? OffClassCardLimit { get; set; }

        /// <summary>
        /// 双方玩家初始最大生命值（1-999；null 表示用默认 20）。只在应用了本赛制的对局（P2P 房间）生效。
        /// </summary>
        [JsonProperty("maxLife")]
        public int? MaxLife { get; set; }

        /// <summary>
        /// 先攻 EP 点补偿：开启时先攻进化点为 3 点（与后攻相同）；
        /// 关闭时按原版规则（先攻 2 点）。
        /// </summary>
        [JsonProperty("firstPlayerEpCompensation")]
        public bool? FirstPlayerEpCompensation { get; set; }

        /// <summary>
        /// 双方第一回合的开局 PP 点（1-9；null 表示原版的 1）。
        /// </summary>
        [JsonProperty("startPp")]
        public int? StartPp { get; set; }

        /// <summary>
        /// 后攻 PP 点补偿：开启时后攻第一回合开局 PP 为「双方开局PP点 + 1」；
        /// 关闭时先后攻开局 PP 相同（都是双方开局PP点）。
        /// </summary>
        [JsonProperty("secondPlayerPpCompensation")]
        public bool? SecondPlayerPpCompensation { get; set; }

        // 旧字段（firstPlayerStartPp / secondPlayerStartPp / firstPlayerExtraEp）
        // 只读兼容：加载后由 CustomFormats.Normalize 迁移到上面的新字段，
        // 序列化时一律跳过（ShouldSerialize 返回 false），不再写进任何文件。
        [JsonProperty("firstPlayerStartPp")]
        public int? LegacyFirstPlayerStartPp { get; set; }

        [JsonProperty("secondPlayerStartPp")]
        public int? LegacySecondPlayerStartPp { get; set; }

        [JsonProperty("firstPlayerExtraEp")]
        public bool? LegacyFirstPlayerExtraEp { get; set; }

        internal bool ShouldSerializeLegacyFirstPlayerStartPp() => false;

        internal bool ShouldSerializeLegacySecondPlayerStartPp() => false;

        internal bool ShouldSerializeLegacyFirstPlayerExtraEp() => false;

        /// <summary>
        /// 特定卡牌的数量限制
        /// 键：卡牌 ID，值：该卡牌的数量限制
        /// </summary>
        [JsonProperty("cardLimits")]
        public Dictionary<int, int> CardLimits { get; set; }

        /// <summary>
        /// 克隆当前定义
        /// </summary>
        public CustomFormatDefinition Clone()
        {
            return new CustomFormatDefinition
            {
                Id = this.Id,
                DisplayName = this.DisplayName,
                DeckSizeLimit = this.DeckSizeLimit,
                SameCardLimit = this.SameCardLimit,
                TokenCardTotalLimit = this.TokenCardTotalLimit,
                TokenSameCardLimit = this.TokenSameCardLimit,
                MaxClassCount = this.MaxClassCount,
                OffClassCardLimit = this.OffClassCardLimit,
                MaxLife = this.MaxLife,
                FirstPlayerEpCompensation = this.FirstPlayerEpCompensation,
                StartPp = this.StartPp,
                SecondPlayerPpCompensation = this.SecondPlayerPpCompensation,
                CardLimits = this.CardLimits != null ? new Dictionary<int, int>(this.CardLimits) : null
            };
        }
    }
}
