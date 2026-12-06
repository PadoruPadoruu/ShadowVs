using System;
using System.Security.Cryptography;
using System.Text;

namespace Shadowbus.Server.Network
{
    /// <summary>
    /// 对战室 ID 与联机凭证。
    ///
    /// 入房格式只有一个：6 位数字对战室 ID（如 944602）。
    ///
    /// 安全模型（动态种子，两阶段）：
    ///   - 每房战斗网密钥由 CSPRNG 随机生成，绝不入包体、绝不从房号派生，
    ///     随房间创建而生、随房间销毁而亡；
    ///   - 客机凭 6 位房号经"发现网"向房主服务器 /sbjoin 端点（按 IP 限速）
    ///     领取密钥后进战斗网——包体内只有发现网凭证，没有任何房间密钥；
    ///   - 6 位房号只是"门牌"，枚举 90 万房号被限速拉到不可行。
    /// </summary>
    public static class ConnectionCode
    {
        /// <summary>旧版数字房号长度（8 位，兼容仍收）。</summary>
        public const int NumericRoomIdLength = 8;

        /// <summary>对战室 ID 长度：6 位数字（90 万组合，首位非 0）。</summary>
        public const int RoomIdLength = 6;

        /// <summary>
        /// 战斗网内房主固定虚拟 IP（每房独立网络，.1 恒为房主）。
        /// 用 10.126.200.0/24 而不是 EasyTier 的默认 10.126.126.0/24：发现网（DHCP）
        /// 的默认地址池恰好也是 10.126.126.0/24，实测会把 10.126.126.2 发给客机的
        /// 发现网适配器，与战斗网静态 IP 撞车——插件会把它误判成「战斗网就绪」，
        /// 路由也可能落到错误的适配器上（2026-10-05 联机失败根因之一）。
        /// </summary>
        public const string HostVirtualIp = "10.126.200.1";

        /// <summary>战斗网内客机固定虚拟 IP。</summary>
        public const string GuestVirtualIp = "10.126.200.2";

        /// <summary>随机凭证字符表（Base32，不含 0/1/O/I 以免混淆）。</summary>
        public const string RandomAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        /// <summary>临时网密钥长度（Base32 字符）。</summary>
        public const int NetworkSecretLength = 12;

        /// <summary>
        /// 校验对战室 ID：6 位数字（旧版 8 位亦兼容），首位非 0。
        /// </summary>
        public static bool IsValidRoomId(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
                return false;
            if (roomId.Length != RoomIdLength && roomId.Length != NumericRoomIdLength)
                return false;
            if (roomId[0] < '1' || roomId[0] > '9')
                return false;
            foreach (char c in roomId)
            {
                if (c < '0' || c > '9')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 生成「5 位随机数 + 末位节点号」的 6 位对战室 ID：末位 0-9 是双方共同
        /// 的会合节点位（0=GitHub 海外，1-9=国内社区节点），房主建房时按当时
        /// 最优节点选定，客机凭同一末位连同一个节点——会合点编码在共享码内，
        /// 天然保证相遇。
        /// </summary>
        public static string GenerateRoomId(int nodeSlot)
        {
            if (nodeSlot < 0 || nodeSlot > 9)
                nodeSlot = 1;
            byte[] bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            uint value = BitConverter.ToUInt32(bytes, 0) % 90000u + 10000u;
            return value.ToString() + nodeSlot.ToString();
        }

        /// <summary>生成一串随机 Base32 字符（用于每房网络密钥等凭证）。</summary>
        public static string RandomToken(int length)
        {
            byte[] bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            var result = new char[length];
            for (int i = 0; i < length; i++)
                result[i] = RandomAlphabet[bytes[i] % RandomAlphabet.Length];
            return new string(result);
        }

        /// <summary>战斗网名：由房号确定（公开无妨，随机密钥才是门）。</summary>
        public static string RoomNetworkName(string roomId)
        {
            return "SBR" + roomId.Trim();
        }

        /// <summary>发现网密钥：包体内置（仅保护发现网的入网门槛，不保护房间）。</summary>
        public static string LobbyNetworkSecret()
        {
            byte[] hash;
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("Shadowbus.RoomDerivation.v1")))
                hash = hmac.ComputeHash(Encoding.ASCII.GetBytes("lobby=v1"));
            var result = new char[NetworkSecretLength];
            for (int i = 0; i < NetworkSecretLength; i++)
            {
                int bitIndex = i * 5;
                int value = hash[bitIndex / 8] >> (bitIndex % 8);
                if (bitIndex % 8 + 5 > 8)
                    value |= hash[bitIndex / 8 + 1] << (8 - bitIndex % 8);
                result[i] = RandomAlphabet[value & 0x1F];
            }
            return new string(result);
        }
    }
}
