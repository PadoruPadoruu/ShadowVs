using Shadowbus;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 房间规则配置
    /// </summary>
    public class RoomRules
    {
        // 3 = RoomBattle（普通对战房）。注意 6 = RoomTwoPick（双选房），
        // 之前默认 6 会把普通房谎报成双选房，客机加入后走错 UI 流程。
        public int BattleType { get; set; } = 3;
        // This is the API format value, not the Format enum value.
        // Data.ParseApiFormat(2) is Format.Unlimited; value 1 is Rotation.
        public int DeckFormat { get; set; } = 2;
        public int BattleRule { get; set; } = 1;
        public int TwoPickType { get; set; }
        public bool IsDeckConfirmable { get; set; }

        /// <summary>
        /// 游戏模式
        /// </summary>
        public GameMode Mode { get; set; } = GameMode.Constructed;

        /// <summary>
        /// 对局轮数（BO1、BO3、BO5）
        /// </summary>
        public int BestOf { get; set; } = 1;

        /// <summary>
        /// 初始生命值
        /// </summary>
        public int InitialLife { get; set; } = 20;

        /// <summary>
        /// 回合时间限制（秒）
        /// </summary>
        public int TurnTimeLimit { get; set; } = 90;

        /// <summary>
        /// 卡组规则
        /// </summary>
        public DeckRules DeckRules { get; set; } = new DeckRules();

        /// <summary>
        /// 完整的 Shadowbus 自定义赛制定​​义快照（随 /sbrules 下发，仅用于
        /// 与客机本地文件做内容指纹核对，客机不安装它——联机赛制以双方
        /// 各自的本地 Mods/Format 文件为最高权威）。
        /// </summary>
        public CustomFormatDefinition CustomFormat { get; set; } =
            new CustomFormatDefinition
            {
                Id = "unlimited",
                DisplayName = "无限赛制"
            };

        /// <summary>
        /// 房主赛制的内容指纹（CustomFormats.Fingerprint）。名字一致但指纹
        /// 不一致 = 双方本地文件版本不同步，客机据此拒绝加入。
        /// </summary>
        public string CustomFormatFingerprint { get; set; }

        public string CustomFormatId
        {
            get
            {
                if (DeckRules != null &&
                    !string.IsNullOrWhiteSpace(DeckRules.FormatId) &&
                    !string.Equals(DeckRules.FormatId, "unlimited", System.StringComparison.OrdinalIgnoreCase) &&
                    (CustomFormat == null ||
                     string.Equals(CustomFormat.Id, "unlimited", System.StringComparison.OrdinalIgnoreCase)))
                {
                    return DeckRules.FormatId;
                }
                return CustomFormat?.Id ?? DeckRules?.FormatId ?? "unlimited";
            }
            set
            {
                string id = string.IsNullOrWhiteSpace(value) ? "unlimited" : value;
                DeckRules = DeckRules ?? new DeckRules();
                DeckRules.FormatId = id;
                CustomFormat = CustomFormats.Get(id).Clone();
            }
        }

        /// <summary>
        /// 是否允许观战
        /// </summary>
        public bool AllowSpectators { get; set; } = false;

        /// <summary>
        /// 是否显示对手手牌（测试用）
        /// </summary>
        public bool ShowOpponentHand { get; set; } = false;
    }

    /// <summary>
    /// 游戏模式
    /// </summary>
    public enum GameMode
    {
        /// <summary>
        /// 构筑模式
        /// </summary>
        Constructed = 0,

        /// <summary>
        /// Two Pick 模式
        /// </summary>
        TwoPick = 1
    }

    /// <summary>
    /// 卡组规则
    /// </summary>
    public class DeckRules
    {
        /// <summary>
        /// 卡组格式 ID
        /// </summary>
        public string FormatId { get; set; } = "unlimited";

        /// <summary>
        /// 卡组大小限制
        /// </summary>
        public int DeckSize { get; set; } = 40;

        /// <summary>
        /// 单卡数量限制
        /// </summary>
        public int CardLimit { get; set; } = 3;

        /// <summary>
        /// 是否允许跨职业
        /// </summary>
        public bool AllowCrossClass { get; set; } = false;
    }
}
