namespace Shadowbus.Server.Core
{
    /// <summary>
    /// Socket.IO 节点配置
    /// </summary>
    public class ServerConfig
    {
        /// <summary>
        /// Socket.IO listener 绑定地址
        /// </summary>
        public string BindAddress { get; set; } = "0.0.0.0";

        /// <summary>
        /// Socket.IO listener 端口
        /// </summary>
        public int Port { get; set; } = 29600;

        /// <summary>
        /// Engine.IO/Socket.IO HTTP 路径。
        /// </summary>
        public string SocketPath { get; set; } = "/socket.io/";

        /// <summary>
        /// 最大连接数
        /// </summary>
        public int MaxConnections { get; set; } = 100;

    }
}
