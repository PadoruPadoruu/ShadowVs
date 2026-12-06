using System;
using System.Collections.Generic;
using System.Linq;

namespace Shadowbus.Server.Room
{
    /// <summary>
    /// 游戏房间
    /// </summary>
    public class GameRoom
    {
        private readonly object _playerLock = new object();
        private readonly List<Player> _players;

        public string RoomId { get; }
        public string HostPlayerId { get; }
        public RoomState State { get; private set; }
        public RoomRules Rules { get; set; }

        /// <summary>
        /// 房主在准备界面选的先攻/后攻（客户端 RoomConnectController.FirstTurn 枚举：
        /// 1=随机、2=房主先攻、3=房主后攻）。原版按钮点一次就等服务器回显才解锁，
        /// 这个值在开战时决定双方的先后攻。
        /// </summary>
        public int FirstTurnSelection { get; set; } = 1;

        public GameRoom(string roomId, string hostPlayerId)
        {
            RoomId = roomId ?? throw new ArgumentNullException(nameof(roomId));
            HostPlayerId = hostPlayerId ?? throw new ArgumentNullException(nameof(hostPlayerId));

            _players = new List<Player>();
            State = RoomState.Waiting;
            Rules = new RoomRules();

            // 添加房主
            var host = new Player
            {
                PlayerId = hostPlayerId,
                IsHost = true,
                JoinedTime = DateTime.UtcNow
            };
            _players.Add(host);
        }

        /// <summary>
        /// 玩家加入房间
        /// </summary>
        public bool AddPlayer(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                throw new ArgumentException("Player ID cannot be empty", nameof(playerId));

            lock (_playerLock)
            {
                // 检查房间状态
                if (State != RoomState.Waiting)
                {
                    Plugin.Logger.LogWarning($"[GameRoom] 无法加入房间 {RoomId}：房间不在等待状态");
                    return false;
                }

                // 检查房间是否已满
                if (_players.Count >= 2)
                {
                    Plugin.Logger.LogWarning($"[GameRoom] 无法加入房间 {RoomId}：房间已满");
                    return false;
                }

                // 检查玩家是否已在房间中
                if (_players.Any(p => p.PlayerId == playerId))
                {
                    Plugin.Logger.LogWarning($"[GameRoom] 玩家 {playerId} 已在房间 {RoomId} 中");
                    return false;
                }

                // 添加玩家
                var player = new Player
                {
                    PlayerId = playerId,
                    IsHost = false,
                    JoinedTime = DateTime.UtcNow
                };
                _players.Add(player);

                Plugin.Logger.LogInfo($"[GameRoom] 玩家 {playerId} 加入房间 {RoomId}");
                return true;
            }
        }

        /// <summary>
        /// 玩家离开房间
        /// </summary>
        public bool RemovePlayer(string playerId)
        {
            lock (_playerLock)
            {
                var player = _players.FirstOrDefault(p => p.PlayerId == playerId);
                if (player == null)
                    return false;

                _players.Remove(player);

                Plugin.Logger.LogInfo($"[GameRoom] 玩家 {playerId} 离开房间 {RoomId}");
                return true;
            }
        }

        /// <summary>
        /// Marks a socket as disconnected while retaining its logical player
        /// slot and profile for a subsequent native Socket.IO reconnect.
        /// Unlike RemovePlayer this keeps the seat occupied.
        /// </summary>
        public bool MarkPlayerDisconnected(string playerId)
        {
            lock (_playerLock)
            {
                var player = _players.FirstOrDefault(p => p.PlayerId == playerId);
                if (player == null)
                    return false;

                player.IsReady = false;
                Plugin.Logger.LogInfo($"[GameRoom] 玩家 {playerId} 与房间 {RoomId} 断开连接；保留席位");
                return true;
            }
        }

        /// <summary>
        /// 设置玩家准备状态
        /// </summary>
        public bool SetPlayerReady(string playerId, bool isReady)
        {
            lock (_playerLock)
            {
                var player = _players.FirstOrDefault(p => p.PlayerId == playerId);
                if (player == null)
                    return false;

                player.IsReady = isReady;

                Plugin.Logger.LogInfo($"[GameRoom] 玩家 {playerId} 准备状态：{isReady}");
                return true;
            }
        }

        /// <summary>
        /// 获取房间内的所有玩家
        /// </summary>
        public List<Player> GetPlayers()
        {
            lock (_playerLock)
            {
                return new List<Player>(_players);
            }
        }

        /// <summary>
        /// 获取玩家
        /// </summary>
        public Player GetPlayer(string playerId)
        {
            lock (_playerLock)
            {
                return _players.FirstOrDefault(p => p.PlayerId == playerId);
            }
        }

        /// <summary>
        /// 改变房间状态
        /// </summary>
        public void ChangeState(RoomState newState)
        {
            var oldState = State;
            State = newState;

            Plugin.Logger.LogInfo($"[GameRoom] 房间 {RoomId} 状态变更：{oldState} -> {newState}");
        }

        /// <summary>
        /// 检查房间是否已满
        /// </summary>
        public bool IsFull()
        {
            lock (_playerLock)
            {
                return _players.Count >= 2;
            }
        }

        /// <summary>
        /// 检查所有玩家是否都准备好了
        /// </summary>
        public bool AreAllPlayersReady()
        {
            lock (_playerLock)
            {
                return _players.Count == 2 && _players.All(p => p.IsReady);
            }
        }
    }

    /// <summary>
    /// 房间状态
    /// </summary>
    public enum RoomState
    {
        /// <summary>
        /// 等待玩家加入
        /// </summary>
        Waiting,

        /// <summary>
        /// 准备中
        /// </summary>
        Preparing,

        /// <summary>
        /// 游戏中
        /// </summary>
        InGame,

        /// <summary>
        /// 已结束
        /// </summary>
        Finished
    }
}
