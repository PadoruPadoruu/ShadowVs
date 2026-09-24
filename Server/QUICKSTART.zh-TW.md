# Socket.IO 聯機快速開始

當前聯機層已經切換到 Socket.IO，舊的自定義 TCP server/client 不再存在。

## 房主

1. 啟動遊戲並進入房間介面。
2. 點選“建立房間”。
3. 外掛啟動 Socket.IO listener，並建立 `GameRoom`。
4. 複製生成的 `SV-...` 房間碼。
5. 將房間碼傳送給另一名玩家。

預設監聽埠為 `29600`，預設繫結地址為 `0.0.0.0`。房主未填寫
`AdvertisedAddress` 時，外掛會優先自動選擇活動的虛擬網絡卡地址（例如 Radmin、
Hamachi、ZeroTier、Tailscale、WireGuard），再選擇普通區域網地址。跨機器聯機時，
房間碼中的地址必須是加入者可以訪問的地址，不能使用 `127.0.0.1`。

如果自動選擇的地址不是朋友實際使用的虛擬網絡卡地址，請在
`BepInEx/config/08c8e386-a794-442f-a98c-aec65a183898.cfg` 的 `[SocketIO]` 段顯式設定：

```ini
BindAddress = 0.0.0.0
AdvertisedAddress = 26.x.x.x
Port = 29600
```

其中 `26.x.x.x` 僅為 Radmin 示例，實際填寫房主虛擬網絡卡的 IPv4 地址。還需要在
Windows 防火牆中允許入站 TCP `29600`；虛擬區域網軟體本身也必須顯示雙方線上且可互相 ping。

## 加入者

1. 啟動遊戲並進入房間介面。
2. 貼上完整的 `SV-...` 房間碼。
3. 點選“加入房間”。
4. 原版 `RealTimeNetworkAgent` 會根據任務返回的 `node_server_url` 連線房主的 Socket.IO 節點。

## 關鍵日誌

- `[OnlineRuntime] Socket.IO runtime initialized`
- `[SocketIO] Listener started`
- `[OnlineRuntime] Socket.IO room created`
- `[OnlineRuntime] Socket.IO endpoint accepted`
- `[SocketIO] Client connected`

如果日誌仍出現 `TcpClient`、`GameServer`、`OnlineClient` 或 `RealTimeNetworkPatch`，說明載入的外掛不是當前版本。

## 當前狀態

Socket.IO listener 已提供基礎 Engine.IO open、ping/pong 和 Socket.IO 事件入口。原版 MessagePack、ACK、房間繫結和 `msg` 戰鬥轉發按 `IMPLEMENTATION_PLAN.zh-TW.md` 的階段繼續實現。

實際遊戲雙開反饋是唯一驗收依據，不使用獨立協議測試工具。
