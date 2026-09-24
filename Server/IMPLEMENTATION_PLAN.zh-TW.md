# Shadowbus Socket.IO 聯機實現路線圖

## 1. 目標

Shadowverse 原版實時對戰使用 `BestHTTP.SocketIO`，透過 Engine.IO/Socket.IO 的 WebSocket transport 連線節點伺服器。專案不再維護自定義 TCP 幀協議，也不再透過 Harmony 模擬 `RealTimeNetworkAgent` 的連線狀態。

最終目標：

- 房主在遊戲內啟動一個 Socket.IO 節點伺服器。
- 房主和加入者都使用原版 `RealTimeNetworkAgent` 連線該伺服器。
- 伺服器實現原版需要的握手、心跳、事件、ACK 和 MessagePack 資料傳輸。
- 房間建立/加入仍由本地任務路由接管，因為官方 HTTP API 已經關閉。
- 戰鬥階段按原版“主動方先結算、同步結果、接收方原版重放”的機制實現。伺服器首先保證結果欄位、檢視、順序和可靠投遞正確；完整伺服器卡牌結算屬於後續可選校驗層，不作為客戶端同步的前提。

本路線圖以實際遊戲雙開反饋為驗收依據，不新增獨立協議測試或模擬客戶端測試。

## 2. 明確的架構決策

### 2.1 不再使用的實現

以下內容全部退出執行路徑並刪除：

- 自定義 TCP `GameServer`。
- TCP `ClientConnection`。
- TCP `OnlineClient`。
- 自定義長度字首、JSON 訊息幀和 `MessageCodec`。
- `MessageType`/`NetworkMessage` 組成的 TCP 控制協議。
- 透過 `RealTimeNetworkPatch` 偽造 `Connect`、`IsOpen` 和 `Update`。
- 依賴 TCP 客戶端迴環連線來完成建立房間。

### 2.2 保留並重用的模組

- `RoomManager`、`GameRoom`、`Player` 和 `RoomRules`。
- 房間碼生成/解析，但欄位改為 Socket.IO 節點地址、埠和 `BattleId`。
- 聯機玩家身份使用本地 `Mods/Profile.json` 中持久化的 `viewer_id`；缺失時自動生成隨機值，不使用原版任務或認證中的 `viewerId`。
- `OnlineTaskRouter`，繼續生成原版房間任務所需的響應結構。
- `OnlineRoomInputPatch`，繼續支援貼上自定義 `SV-...` 房間碼。
- `OnlineRuntime`，改為管理 Socket.IO 節點生命週期和當前房間，不再持有 TCP 客戶端。

### 2.3 聯機改動邊界（必須遵守）

- 聯機對戰優先完整複用遊戲客戶端現有的 `RealTimeNetworkAgent`、房間控制器、事件和狀態機邏輯。
- 預設只修改嵌入式 `SocketIoServer` 及其伺服器側房間/訊息處理；不得為了修復顯示或狀態而擅自改動客戶端房間邏輯。
- 賬號資料確實無法僅由伺服器獲得時，客戶端可以傳送資料，但必須先向專案負責人說明伺服器側方案為何不可行，並得到明確同意後才能增加客戶端補丁。
- 客戶端補丁獲准後也只能承擔資料傳輸等必要職責，不能重複實現原版房間狀態機或 UI 流程。
- 驗收以實際雙開遊戲反饋和日誌為準，不新增獨立協議測試或模擬客戶端測試。

當前已獲批准的例外：由於臨時伺服器無法訪問已關閉的賬號資料服務，客戶端在原版加入房間呼叫完成後傳送本地 Profile 快照；伺服器將其合併到原版 `RoomEntry` 封包後轉發，客戶端房間狀態仍由原版邏輯處理。

## 3. 目標架構

```text
┌──────────────────────────────────────────────────────────┐
│ Unity/BepInEx 外掛                                       │
│                                                          │
│  OpenRoomBattleCreate/EnterRoomTask                      │
│             │                                             │
│             ▼                                             │
│      OnlineTaskRouter                                     │
│  本地建立/校驗房間並返回原版任務響應                        │
│             │                                             │
│             ▼                                             │
│      OnlineRuntime                                        │
│  房間碼、RoomManager、SocketIoServer 生命週期               │
└─────────────┼────────────────────────────────────────────┘
              │ 原版 RealTimeNetworkAgent
              ▼
┌──────────────────────────────────────────────────────────┐
│ SocketIoServer                                            │
│  Engine.IO handshake                                      │
│  Socket.IO namespace/event/ACK                            │
│  MessagePack binary payload                                │
│  alive/heartbeat/reconnect                                 │
│  房間連線與訊息廣播                                        │
└──────────────────────────────────────────────────────────┘
```

伺服器以內嵌方式執行在房主程序中。由於 Unity/Mono 的 `HttpListener.AcceptWebSocketAsync` 未實現，當前使用 `TcpListener` 手動完成 HTTP Upgrade 和 RFC6455 幀處理；協議層保持原版相容。

## 4. Socket.IO 協議範圍

### 4.1 必須先確認的相容引數

不能憑印象假設協議版本，需從遊戲內建 BestHTTP 程式集和實際遊戲日誌確定：

- Engine.IO 版本（EIO）。
- Socket.IO 版本和 namespace。
- 預設路徑是否為 `/socket.io/`。
- 文字幀和二進位制幀的組合方式。
- MessagePack 編碼器的具體格式。
- ACK 引數順序和返回值。
- `RealTimeNetworkAgent` 使用的 query 引數及其加密方式。

已確認的連線引數包括：

- `BattleId`。
- 加密後的 `viewerId`。
- `User-Agent`。

### 4.2 原版事件

第一批實現以下事件，事件名保持原版大小寫：

- `connect_socket`
- `synchronize`
- `hand`
- `alive`
- `opponent_lost`
- `reconnect_socket`
- `heartbeat_ping`
- `heartbeat_pong`
- `heartbeat_timeout`
- `msg`

Engine.IO ping/pong 和 Socket.IO ACK 必須獨立於遊戲事件處理，不能用普通房間訊息替代。

## 5. 房間建立流程

1. `OpenRoomBattleCreateRoomTask` 被 `OnlineTaskRouter` 接管。
2. `OnlineRuntime.StartServer` 啟動 Socket.IO listener。
3. `RoomManager` 直接建立 `GameRoom` 和房主 `Player`。
4. 生成 `BattleId` 和 `SV-...` 房間碼。
5. 房間碼寫入可訪問的節點地址、埠和 `BattleId`。
6. 任務響應中的 `node_server_url` 指向 Socket.IO 節點，而不是裸 WebSocket 或 TCP 地址。
7. 原版 `RoomConnectController.StartConnect` 繼續執行，讓原版 `RealTimeNetworkAgent` 建立實時連線。
8. Socket.IO 服務端收到房主連線後，將連線繫結到房間並返回 `connect_socket`/初始同步資訊。

房間碼同時攜帶房主的 Profile 快照，使 Guest 的 `oppo_info` 在進入任務階段即可顯示真實資料。

房主建立房間不再建立本地 TCP 客戶端，也不再等待 TCP `CreateRoom` 響應。

## 6. 加入房間流程

1. `OpenRoomBattleEnterRoomTask` 被 `OnlineTaskRouter` 接管。
2. 客戶端解析 `SV-...` 房間碼，得到節點地址、埠和 `BattleId`。
3. 本地任務路由返回原版成功響應，包含 `battle_id`、規則和節點 URL。
4. 原版 `RealTimeNetworkAgent` 使用 `BattleId` 連線房主節點。
5. Socket.IO 服務端根據 `BattleId` 將新連線加入 `GameRoom`。
6. 服務端廣播玩家列表和對手資訊。
7. Guest 使用本地持久化 `viewer_id` 傳送 Profile 快照，服務端再向房主重新整理 Guest 資料。
8. 雙方原生房間 UI 根據真實實時事件更新，不再由 TCP `PlayerList` 注入完成主要流程。

加入任務不應再啟動第二個本地伺服器，也不應建立自定義 TCP 連線。

## 7. 客戶端 Patch 策略

### 7.1 立即移除

- `RealTimeNetworkPatch` 的註冊和實現。
- `OnlineRoomAlivePatch` 的註冊和實現。
- 阻止原版 `RoomConnectController.StartConnect` 的補丁邏輯。

移除後，原版實時 agent 必須真實執行；出現連線錯誤時修復 Socket.IO 服務端或任務響應，不再偽造 `IsOpen`。

### 7.2 暫時保留

- `OnlineTaskRouter`：替換已經關閉的官方房間 HTTP API。
- `OnlineRoomInputPatch`：房間碼輸入清洗和校驗。
- 必要的房間 UI 輔助程式碼：只顯示狀態，不直接承載網路協議。

### 7.3 最終目標

實時連線、心跳、對手發現、準備狀態和戰鬥訊息全部由原版 `RealTimeNetworkAgent` 與 Socket.IO 服務端完成，Harmony 只保留官方 HTTP 房間任務的離線化適配。

## 8. 服務端模組規劃

```text
Server/
├── SocketIO/
│   ├── SocketIoServer.cs          # TcpListener + WebSocket handshake
│   ├── SocketIoConnection.cs      # 單連線生命週期和傳送佇列
│   ├── EngineIoProtocol.cs        # open/ping/pong/close/upgrade
│   ├── SocketIoProtocol.cs        # namespace/event/ACK/packet ID
│   ├── MessagePackCodec.cs        # 原版 payload 編解碼
│   └── RealtimeMessageRouter.cs   # 原版事件到房間服務的路由
├── Room/
│   ├── RoomManager.cs
│   ├── GameRoom.cs
│   ├── Player.cs
│   └── RoomRules.cs
├── Network/
│   ├── ConnectionCode.cs          # 僅保留房間碼，不包含 TCP 協議
│   └── RealtimeEndpoint.cs        # 節點 URL 和 BattleId
└── OnlineRuntime.cs               # 生命週期、任務層和主執行緒狀態
```

舊 TCP 檔案不應在最終工程中保留：

- `Server/Core/GameServer.cs`
- `Server/Core/ClientConnection.cs`
- `Server/Core/MessageHandler.cs`
- `Server/Client/OnlineClient.cs`
- `Server/Network/MessageCodec.cs`
- `Server/Network/NetworkProtocol.cs`
- 僅服務於上述協議的測試工具和測試文件

## 9. 實現階段

### Phase 0：清理 TCP（已完成）

- 刪除 TCP server/client/codec/message handler。
- 移除 Plugin 中的 TCP 配置項和 Patch 註冊。
- 將 `OnlineRuntime` 改為 Socket.IO 生命週期介面。
- 保留房間模型和房間碼資料結構。
- 重寫本檔案。

完成標準：工程不再引用 `TcpClient`、`TcpListener`、`NetworkStream`、`MessageCodec` 或 `NetworkMessage`。

### Phase 1：Socket.IO listener（已完成）

- 在房主程序啟動 HTTP listener。
- 實現 WebSocket upgrade。
- 實現 Engine.IO open、ping、pong、close。
- 實現 Socket.IO connect/disconnect 和基礎 ACK。
- 輸出連線 query、BattleId、viewerId 解析日誌。

完成標準：真實遊戲雙開時，雙方原版 `RealTimeNetworkAgent` 能連線到同一節點，日誌不再出現模擬連線或 `RoomConnectChecker` 空引用。

### Phase 2：房間繫結和等待大廳（已完成）

- 根據 `BattleId` 查詢 `GameRoom`。
- 繫結房主/加入者連線。
- 實現 `connect_socket`、`hand`、`synchronize`、`alive`。
- 玩家加入、離開和重連時廣播對手資訊。
- 處理 `opponent_lost` 和 `heartbeat_timeout`。

 完成標準：建立和加入房間後，雙方原生房間介面都能看到對方，準備狀態能夠互相更新。

### Phase 3：`msg` 訊息轉發

- 解碼或保留原版 MessagePack payload。
- 按房間轉發 `msg`，保留 ACK。
- 記錄事件名、方向、payload 長度和 ACK 結果，不記錄敏感內容，除非實際排查需要。
- 處理亂序、重複、斷線重連和傳送失敗。

完成標準：雙方進入對戰流程，至少能完成原版握手、選手確認、初始同步和一個完整回合的訊息往返。

### Phase 4：戰鬥同步策略（以原版結果同步為準）

原版客戶端不是隻傳送“玩家想執行的動作”。主動方完成本地原版結算後，會把隱藏條件的計算結果、隨機結果和公共狀態增量編碼進戰鬥訊息；接收方將這些結果注入原版技能系統後繼續重放。伺服器必須圍繞這個協議轉發和維護檢視，不得把戰鬥訊息簡化成動作名稱或卡牌索引。

- 保留並轉發 `orderList`、`skillConditionCheck`、`count`、`param`、`skillIdx`、`skillCount`、`isPreprocess` 等結果欄位。
- 保留影響公共結果的隨機目標、隨機生成結果和目標索引。
- 按接收者生成原版允許看到的檢視，不能把一方的完整手牌或私有牌庫資訊廣播給對手。
- 伺服器負責房間隔離、方向、`pubSeq`/`playSeq` 橋接、ACK、順序、重複包、重連和結果訊息投遞。
- 第一階段不在伺服器重寫全部卡牌效果；客戶端繼續使用原版戰鬥邏輯完成重放。

伺服器是否額外重算卡牌效果屬於校驗和防作弊問題，不能與客戶端同步機制混為一談。只有在結果欄位無法驗證、客戶端可能偽造結果或需要伺服器裁決時，才增加最小伺服器狀態或完整結算層。

### Phase 5：網路部署和穩定性

- `BindAddress` 預設監聽 `0.0.0.0`。
- `AdvertisedAddress` 必須是加入者可訪問的區域網、公網或虛擬網地址；為空時由伺服器優先
  自動選擇活動虛擬網絡卡 IPv4，再選擇普通區域網 IPv4。
- 房間碼不能寫入 `127.0.0.1`，除非明確是同機雙開。
- 支援埠占用提示、連線超時、房主退出和房間銷燬。
- 必要時提供獨立 Socket.IO server 程序，避免 Unity 程序承載 listener 的生命週期問題。

## 10. 配置目標

```ini
[SocketIO]
Enabled = true
BindAddress = 0.0.0.0
AdvertisedAddress =
Port = 29600
Path = /socket.io/
EngineIoVersion = auto
Namespace = /
ConnectionTimeoutSeconds = 15
HeartbeatTimeoutSeconds = 30
Verbose = false

[Online]
RoomCodePrefix = SV-
AllowSpectators = false
RelayBattleMessages = true
```

`EngineIoVersion = auto` 只表示啟動時允許相容層根據已確認的原版實現選擇版本，不代表同時實現所有版本。

## 11. 實際遊戲驗收清單

每個階段只使用實際遊戲雙開反饋和日誌驗收：

- Host 建立房間後不無限 loading。
- Guest 使用完整房間碼加入成功。
- 雙方日誌顯示真實 Socket.IO 連線，而非 `RealTimeNetworkPatch` 模擬成功。
- 雙方都能看到對手姓名、ViewerId 和房間狀態。
- 心跳持續正常，無誤報 timeout。
- 雙方準備後能夠進入原版對戰流程。
- 斷開一方後另一方收到原版對手離線狀態。

不再維護獨立的 TCP 協議測試、偽造客戶端測試或與實際遊戲行為無關的協議快照測試。

## 12. 當前優先順序

1. 刪除 TCP 原始碼和引用。
2. 完成 `SocketIoServer` 的 Engine.IO/Socket.IO 基礎握手。
3. 讓原版 `RealTimeNetworkAgent` 真實連線本地節點。
4. 實現房間繫結、`hand`、`synchronize`、`alive`。
5. 用實際雙開反饋修正 MessagePack、ACK 和事件順序。
6. 按原版結果同步協議實現 `msg` 戰鬥訊息轉發，先保證條件結果和隨機結果完整到達，再評估伺服器校驗層。

## 13. 自定義房間賽制（已實現）

- 房主建立普通房間時，原版賽制按鈕改為顯示 `Mods/Format/*.json` 中的賽制列表，
  包含內建 Unlimited（任意卡牌、任意數量）。
- 原版 `BattleParameter.DeckFormat` 始終使用 `Format.Unlimited` 承載，避免觸發
  Rotation、HOF 等官方格式限制；BO1/BO3/BO5 等房間流程仍由原版邏輯處理。
- 原版房間響應使用 API 格式編號：`2` 才是 Unlimited（`1` 是 Rotation），
  所有建立/加入響應均透過 `Data.FormatConvertApi(Format.Unlimited)` 生成。
- 房間碼攜帶完整 `CustomFormatDefinition` 快照。Guest 解析房間碼後安裝該定義，
  不依賴本地是否存在同名檔案。
- 房間選卡複用原版 `DeckSelectUIDialog` / `DeckUI`，不合規卡組置灰且不能確認；
  `PlayerControllerForOwn.SelectDeck` 也會做一次本地攔截。
- `OnlineTaskRouter` 對普通單卡組和多卡組選擇任務再次按當前房間定義校驗本地卡組。
- 房間實時 `RoomEntry` 採用單次、有序快照：先傳送自身結果，再傳送對手快照，
  避免重複 `RoomEntry` 觸發原版 `InitializeOpponentPlayer()` 重置對手狀態。

## 14. 當前優先順序

1. 用實際雙開遊戲確認房主選擇 Unlimited/自定義 JSON 後，雙方顯示同一賽制。
2. 用包含禁卡或超限 Token 的卡組確認雙方列表置灰、確認被阻止，並檢查日誌中的規則 ID。
3. 確認 BO1/BO3/BO5 和退出房間流程不受自定義賽制接入影響。

## 15. 當前程式碼狀態

已完成：

- TCP server/client/codec/message handler 已刪除。
- `RealTimeNetworkPatch`、`OnlineRoomConnectPatch`、`OnlineRoomAlivePatch` 已刪除並取消註冊。
- `OnlineRuntime` 已改為直接建立房間和管理 Socket.IO listener。
- 基礎 WebSocket listener、Engine.IO open、ping/pong、Socket.IO event/ACK 入口已加入。
- 任務響應已改為返回 Socket.IO 節點地址。

下一步主線：根據真實遊戲雙開反饋繼續修正 Engine.IO/Socket.IO 事件順序與戰鬥訊息轉發；
自定義房間賽制已接入，按第 14 節驗收。

## 16. 真正房間對戰實施方案

建立/加入房間、玩家資料、賽制和卡組選擇已經完成。下一階段目標是讓雙方在不重寫原版戰鬥狀態機的前提下，真正進入並完成一段對局。本階段仍以實際雙開遊戲反饋為唯一驗收依據，不新增獨立協議測試或模擬客戶端。

### 16.1 實施原則和邊界

1. **客戶端優先複用原版邏輯。** `RoomBase`、`RoomConnectController`、`RealTimeNetworkAgent`、`RealTimeNetworkBattleAgent`、戰鬥管理器和原版 UI 繼續負責連線狀態、房間狀態、戰鬥狀態、卡牌效果和介面更新。
2. **伺服器按原版結果同步協議承擔實時節點職責。** 伺服器負責握手、心跳、房間隔離、訊息順序、ACK、重連、結果欄位保留和按檢視轉發；不在第一階段重寫客戶端戰鬥狀態機或全部卡牌規則。
3. **客戶端補丁必須先報告並獲准。** 如果真實遊戲日誌證明僅修改伺服器無法讓原版繼續推進，先說明缺失的原版輸入、擬修改的方法和影響範圍，得到批准後再增加最小客戶端補丁。補丁不得替代原版房間/戰鬥狀態機。
4. **同步與校驗分層。** 客戶端同步首先依賴原版結果欄位；伺服器可以儲存牌組、種子、動作序列等最小狀態用於校驗，但不能因為尚未實現完整卡牌引擎就丟棄原版結果。完整伺服器結算另行立項。

### 16.2 Phase A：進入戰鬥前基線（只記錄，不改行為）

先用兩個真實遊戲程序完成以下流程：Host 建立房間、Guest 加入、雙方選擇合法卡組、雙方準備。為每個連線記錄：

- Socket.IO/Engine.IO 握手、連線和斷開時刻；
- 原版事件名和方向（Host -> Server、Guest -> Server、Server -> Host、Server -> Guest）；
- `msg` 和 `hand` 的原始幀型別、長度、ACK 編號；
- 每個方向的傳送序號、接收序號和客戶端 `MatchingStatus`；
- 從 `RoomReady` 到戰鬥場景載入、首個戰鬥 URI、首個戰鬥資料包之間的順序；
- 是否仍有任務訪問官方 HTTP 服務，是否出現 `reconnect`、`opponent_lost` 或超時。

本階段的產物是第一處真實阻塞點，而不是新的協議實現。若雙方尚未離開房間大廳，不進入後續階段。

### 16.3 Phase B：雙向序號和 ACK 橋接

原版 `RealTimeNetworkAgent` 使用兩個獨立序號：傳送側 `pubSeq`，接收側 `playSeq`。伺服器不得把傳送方的 `pubSeq` 直接轉發為對端的 `playSeq`。

新增伺服器側實時路由（名稱可按現有程式碼調整）：

```text
Server/SocketIO/RealtimeMessageRouter.cs
Server/SocketIO/SequenceBridge.cs
Server/Room/BattleSession.cs
```

職責如下：

- Host -> Guest、Guest -> Host 分別維護獨立的服務端投遞序號；
- 每個客戶端保留自己的傳送 ACK 關聯，收到 Socket.IO ACK 後只確認該客戶端的 `pubSeq`；
- 接收端按 `playSeq` 嚴格遞增投遞，重複包去重，亂序包暫存或請求重發；
- `msg` 與 `hand` 使用兩套獨立序號、ACK 和待傳送佇列，不能混流；
- 轉發層記錄 URI、方向、序號、長度和結果，預設不記錄卡牌 payload 內容；
- 連線關閉時保留尚未確認的訊息和最後序號，為後續重連恢復提供依據。

完成標準：雙方原版代理能夠穩定完成戰鬥前握手/確認，不出現序號斷裂、ACK 錯配、重複 `RoomEntry` 或誤判心跳超時。

### 16.4 Phase C：戰鬥初始化輸入與檢視

在序號橋接穩定後，伺服器按原版事件和欄位提供或轉發以下初始化輸入，客戶端繼續使用原版接收器處理：

- Battle ID 和雙方身份；
- 隨機種子、先手和初始生命值；
- 牌庫順序、初始手牌和起手調整；
- 戰鬥場景載入、戰鬥開始和首個回合。

伺服器先不解釋 MessagePack 內部卡牌效果欄位，但必須保證初始化訊息按正確方向、正確序號和正確 ACK 送達。伺服器生成的資料必須保持原版欄位和事件邊界，並按接收者檢視隱藏私有牌面。必要的初始化狀態遷移為：

```text
Waiting -> DeckReady -> BattleInitializing -> BattleStarted
```

伺服器生成的資料必須保持原版欄位和事件邊界，客戶端仍透過原版接收器完成狀態更新。

完成標準：雙方都進入戰鬥場景，看到正確對手身份，並收到一致的初始生命值、先手和手牌狀態。

### 16.5 Phase D：最小可玩回合

按以下固定順序逐步驗收，每次只推進一個動作：

1. 雙方進入戰鬥場景並完成起手；
2. 當前回合方抽一張牌；
3. 打出一張不涉及隨機目標的普通卡；
4. 對手收到並完成原版動畫、費用和場面更新；
5. 當前回合結束，另一方收到回合切換；
6. 另一方完成一次抽牌或普通卡牌動作。

每一步都檢查雙方場面、生命值、費用、手牌數量、回合號和日誌序號是否一致。出現分歧時，先定位是訊息未送達、順序錯誤、ACK 錯誤還是原版狀態拒絕；不直接在伺服器實現卡牌效果。

完成標準：雙方至少完成一個完整回合，且無需客戶端戰鬥狀態機補丁。

### 16.6 Phase E：隨機數、隱藏資訊和結果同步

在 Phase D 基礎上按原版結果同步協議處理隨機數和隱藏資訊：

- 統一隨機種子、先手和洗牌結果；
- 保留並轉發 `orderList`、`skillConditionCheck`、`count`、`param`、技能索引和技能計數；
- 只向擁有者傳送抽牌和手牌內容，向對手傳送原版允許公開的摘要；
- 對隨機目標、隨機傷害或隨機生成牌同步最終結果，而不是在伺服器重放完整卡牌邏輯；
- 儲存必要的回合號、動作號和結果雜湊，用於檢測雙方狀態分歧。

伺服器不得把隱藏手牌廣播給另一方，也不得以自定義欄位替代原版戰鬥事件。若必須增加客戶端接收補丁，先向使用者報告並獲得批准。

### 16.7 Phase F：重連、掉線和結束流程

單回合穩定後再處理異常流程：

- Socket.IO 斷線、心跳超時和 `opponent_lost`；
- 原版 `Reenter`/`resume`，恢復雙方各自的 `playSeq` 和未確認訊息；
- 對手掉線後的等待、判負或返回房間；
- `Release`、`Leave`、戰鬥結束和返回房間；
- Host 退出時銷燬 `BattleSession`、關閉房間和停止內嵌 Socket.IO listener。

結束流程繼續由原版客戶端任務和 UI 處理，伺服器只返回原版需要的結束事件和房間生命週期結果。

### 16.8 驗收門檻和停止條件

每個階段必須滿足當前門檻後才能進入下一階段：

| 階段 | 必須觀察到的結果 |
| --- | --- |
| A | 找到 `RoomReady` 後的首個真實阻塞點，且日誌包含完整方向/序號/ACK 鏈路 |
| B | `msg`、`hand` 兩條流均無序號斷裂、重複投遞或 ACK 錯配 |
| C | 雙方進入戰鬥並擁有一致的初始化狀態 |
| D | 完成一個完整回合，雙方狀態一致 |
| E | 隨機效果和隱藏資訊不會造成狀態分歧或洩露 |
| F | 斷線、重連、結束和 Host 退出均能回到可用房間狀態 |

如果某階段發現必須修改客戶端，立即停止該階段的程式碼實現，先提交“問題證據、原版呼叫鏈、伺服器側不可行原因、最小補丁範圍和回滾方式”供批准。

### 16.9 本階段明確不做的事項

- 不重寫原版戰鬥 UI、房間狀態機或 `RealTimeNetworkAgent`；
- 不在沒有真實日誌證據前實現伺服器版卡牌規則引擎；
- 不把 `msg` 和 `hand` 合併為一條自定義訊息流；
- 不使用傳送方 `pubSeq` 充當接收方 `playSeq`；
- 不增加獨立協議測試、模擬客戶端或與實際遊戲行為無關的快照測試；
- 不擅自修改客戶端邏輯。

## 17. 已完成的戰鬥進入工作與當前任務

此前的第一處阻塞點已經完成：雙方都傳送了 `InitRoomBattle`，臨時節點生成了原版所需的 `Matched`、`BattleStart`、`Deal`、`Swap` 和 `Ready`，雙方已經可以進入戰鬥場景。以下內容保留已完成工作的記錄；新的實施順序以第 18 節為準。

Phase A 的伺服器側觀測已經加入：`SocketIoServer` 記錄收到的事件，`SocketIoConnection` 記錄發出的二進位制事件和 ACK，日誌包含連線角色、方向、URI、序號欄位、ACK 編號和 payload 長度，不記錄卡牌或賬號敏感內容。

已批准並實現的客戶端例外：`OnlineTaskRouter` 接管 `RoomBattleDoMatchingTask` 及其變體，返回原版匹配響應（Host=`3007`、Guest=`3004`、`battle_state=0`、當前 `battle_id` 和本地 `card_master_id`）。該適配只替代已關閉的 HTTP 任務，不重寫 `Matching_Room` 或戰鬥狀態機。

本輪新增並已獲批准的唯一客戶端實時補丁：在聯網模式下，原版 `RealTimeNetworkAgent.EmitMsgPack(InitRoomBattle)` 發包前附加當前已選牌組的 `shadowbusDeck` 快照。原因是原版 `SetupComplete` 和 `InitRoomBattle` 均不包含牌組，而 `Matched` 的 `selfDeck` 必須由節點返回；臨時節點無法讀取另一程序的客戶端記憶體。補丁不接管傳送、接收、場景載入或戰鬥狀態機。

服務端已實現：

- 等待雙方 `InitRoomBattle` 並校驗各自的牌組快照；
- 生成數字 `BattleId`，避免原版 `GetBattleId()` 的 `long.Parse` 失敗；
- 為雙方確定一致的隨機種子、先後手和各自洗牌後的牌庫；
- 按各自視角生成原版 `Matched`，只向客戶端傳送其自己的真實 `selfDeck`；
- 等待雙方原版場景載入完成併傳送 `Loaded`；
- 按各自視角生成原版 `BattleStart`；
- `Matched` / `BattleStart` 複用對應方向的連續 `playSeq` 和 pending 重連佇列，不轉發包含私有牌組快照的 `InitRoomBattle`。

繼續核對原版戰鬥初始化鏈路後，已確認 `BattleStart` 之後不能透明轉發空的
`Deal` 請求：`NetworkMulliganMgr` 會由雙方各傳送一次 `Deal`，但
`NetworkBattleReceiver -> DealOperation -> MulliganPhaseBase.StartDeal` 必須收到
各三項 `self` / `oppo` 索引才能建立起手牌。該缺失可完全由伺服器補齊，不需要
新的客戶端補丁。

服務端現已繼續實現：

- 為雙方各生成六個不重複的牌庫索引，前三個作為起手，後三個作為最多三張換牌；
- 等待雙方原版 `Deal` 請求後，按各自視角下發原版 `Deal`；
- 校驗原版 `Swap.idxList` 只能引用該玩家的三張起手牌，並生成換牌後的三張索引；
- 分別向提交者下發原版 `Swap`，雙方提交後按各自視角下發原版 `Ready`；
- 所有響應繼續走 `synchronize -> RealTimeNetworkBattleAgent -> NetworkBattleReceiver`
  原版接收鏈，不向對手洩露牌面，也不增加客戶端戰鬥補丁；
- `Deal` / `Swap` / `Ready` 使用接收端連續的服務端 `playSeq`，客戶端請求本身只做
  ACK 和伺服器狀態輸入，不作為空訊息轉發給對端。

當前下一驗收點不再是初始化，而是第 18.3 節的戰鬥訊息基線：使用真實雙開記錄第一條
`PlayCard`/`PlayActions` 訊息及其 `orderList`、條件結果和隨機結果欄位；不提前增加
伺服器卡牌結算，也不增加新的客戶端戰鬥補丁。

## 18. 當前有效的原版戰鬥同步方案（2026-09-01）

本節是當前聯機戰鬥實現的唯一有效方案，覆蓋本文前面與之衝突的“優先透明轉發後再決定同步方式”表述。這裡的“按原版實現”指複用原版客戶端的卡牌效果、技能引數替換、接收器和戰鬥狀態機；伺服器不把對局簡化為只有動作名稱的廣播。

### 18.1 同步模型

原版客戶端採用“主動方結算結果同步 + 接收方原版重放”：

```text
主動客戶端擁有自己的隱藏狀態
    -> 原版客戶端先完成卡牌/技能結算
    -> 戰鬥訊息攜帶條件結果、隨機結果和公共結果增量
    -> Socket.IO 伺服器按方向、序號和接收檢視轉發
    -> 對手客戶端把結果注入原版技能引數
    -> 對手客戶端繼續執行原版戰鬥邏輯
```

以“手牌中目標型別數量決定效果”為例，主動方傳送 `count` 或 `param` 的計算結果；對手不需要知道主動方具體手牌，也不能自行根據未知手牌重新推導。伺服器是否另外重算這些結果是校驗/防作弊問題，不是客戶端同步的基本機制。

### 18.2 客戶端修改硬性邊界

- 預設只修改 `Server/` 下的伺服器、房間和訊息處理程式碼。
- 不修改原版戰鬥狀態機、`RealTimeNetworkAgent`、`NetworkBattleReceiver` 或卡牌效果邏輯。
- 當前已批准的 `InitRoomBattle` 牌組快照補丁僅用於臨時節點獲得跨程序牌組資料，不代表後續客戶端修改已獲授權。
- 任何新的客戶端補丁必須先停止當前階段實現並提交：問題證據、原版呼叫鏈、伺服器側不可行原因、最小補丁範圍、影響面和回滾方式。
- 只有使用者明確同意後才能修改客戶端；未獲同意前必須繼續尋找伺服器側方案。

### 18.3 階段 0：戰鬥訊息基線（只記錄）

範圍：`SocketIoServer`、`SocketIoConnection`、`SocketIoPayloadCodec` 的日誌，不改變封包行為。

記錄每個 `msg`/`hand`：方向、事件名、`uri`、payload 長度、原始幀型別、`pubSeq`、`playSeq`、ACK 編號、頂層欄位名、`orderList` 條目數和條件記錄欄位名。預設不記錄卡牌 ID、手牌內容或完整 payload。

驗收：雙開完成房間準備、進入戰鬥，並捕獲第一條真實出牌訊息；得到一份實際 `uri` 和欄位清單後才進入階段 1。

### 18.4 階段 1：戰鬥訊息無損轉發

範圍：`SocketIoPayloadCodec`、`RealtimeMessageRouter`、`BattleSession`。

- 普通戰鬥訊息儘量沿用原始二進位制 payload。
- 必須修改時只改接收方需要的 `playSeq`，不得重建或過濾 `orderList`。
- 保持整數、布林值、陣列、物件和巢狀列表的型別與結構。
- `msg` 與 `hand` 保持獨立的序號、ACK、去重和待傳送佇列。

驗收：同一條訊息在伺服器入站和出站的欄位摘要一致；無序號斷裂、ACK 錯配、重複執行；`Reenter` 後未確認訊息仍可恢復。

### 18.5 階段 2：戰鬥初始化狀態

範圍：`BattleSession` 的牌組、種子和起手流程；不處理卡牌效果。

確認並固定：雙方牌組、牌庫順序、隨機種子、先手、初始生命值、初始手牌、換牌結果和每個接收者可見的欄位。伺服器可以生成這些輸入，但必須保持原版事件邊界和欄位語義。

驗收：雙方先手、初始生命值、手牌數量和換牌結果一致；對手看不到不應公開的牌面；雙方均進入第一個回合。

### 18.6 階段 3：普通出牌回放

每次只驗證一個動作，順序固定為：抽牌、打出無隨機目標的普通卡、對手回放、結束回合、另一方執行一次普通動作。

伺服器只負責接收、排序、ACK 和轉發主動客戶端已經生成的原版結果，不生成自定義卡牌效果。

驗收：雙方場面、生命值、費用、手牌數量、回合號和訊息序號一致；同一操作只執行一次；完成一個完整回合。

### 18.7 階段 4：隱藏條件結果同步

選擇一張實際依賴主動方手牌/牌庫隱藏資訊的卡牌，構造條件結果為 `0`、`1`、`3` 等不同值的測試局。

檢查主動客戶端訊息中的：

- `orderList`；
- `skillConditionCheck`；
- 卡牌索引、技能索引、技能計數；
- 條件型別；
- `count`、`param`；
- `isPreprocess`、`isIncludeSelf`、`isExcludePlayIdx`；
- 相關 `uList`、`knownList` 和隨機目標索引。

伺服器必須完整保留這些欄位，並按原版接收者檢視傳送。對手客戶端應透過原版 `SetReceiveSkillConditionCheck`/引數替換路徑執行，而不是自己讀取主動方手牌。

驗收：雙方公共效果、費用、生命值、場面和後續回合一致；對手沒有獲得主動方完整手牌資訊。如果主動方確實發出了欄位而伺服器轉發後缺失，只修伺服器；如果原版客戶端未傳送必要輸入，必須先提交客戶端補丁報告並等待批准。

### 18.8 階段 5：隨機結果和私有檢視

逐項驗證隨機目標、隨機傷害、隨機生成卡牌、抽牌、棄牌和公開揭示。

- 影響公共結果的隨機目標和結果必須同步。
- 抽到的私有卡牌只傳送給擁有者。
- 對手只接收原版協議允許公開的摘要或結果。
- 不能用自定義欄位替代原版戰鬥事件。

驗收：雙方隨機結果一致，隱藏卡牌不洩露，需要公開的內容正常公開。

### 18.9 階段 6：斷線、重複和重連

測試出牌前後斷線、ACK 前斷線、重複 `pubSeq`、亂序包以及 `Reenter`。

驗收：訊息不重複執行，未確認訊息可補發，恢復後的 `playSeq` 連續，雙方可以繼續對局或按原版流程結束。

### 18.10 階段 7：伺服器校驗層（可選）

只有階段 4/5 的原版結果同步穩定後，才增加伺服器校驗。第一步只儲存牌組、種子、動作序列、手牌數量和公共狀態，用於檢查操作是否合法、結果欄位是否結構正確、序號是否重複。

完整伺服器卡牌結算引擎屬於獨立後續工作，不作為進入戰鬥和複用原版客戶端邏輯的前置條件。

### 18.11 分階段執行規則

- 每次只實現一個階段中的一個小目標。
- 每個小目標必須用真實雙開遊戲驗收並記錄結果。
- 未透過當前階段驗收前，不實現下一階段。
- 發現分歧時先區分訊息丟失、欄位丟失、順序錯誤、ACK 錯誤、初始化狀態錯誤和客戶端原版拒絕，不直接猜測卡牌規則。
- 任何客戶端補丁都必須經過必要性報告和使用者明確同意。

階段 0 已完成：伺服器側結構日誌已透過真實雙開確認收到並轉發 `PlayActions`，但原始請求缺少接收器校驗所需的 `knownList`。

階段 1 當前小目標已實現（僅伺服器端）：`BattleSession` 在轉發 `PlayActions` 時從已儲存的雙方洗牌牌組快照補出出牌索引對應的原版 `knownList` 條目，將 `targetList` 轉成接收器使用的 `oppoTargetList`，並只對戰鬥 URI 遞迴轉換 `isSelf` 視角；`playSeq` 仍由接收方獨立橋接。未修改客戶端戰鬥邏輯，也未實現伺服器卡牌效果引擎。

當前驗收：重新雙開完成起手，由 guest 打出一張無隨機目標的普通卡；確認 host 日誌的出站 `PlayActions` 包含 `knownList`，且 host 能看到卡牌從對手手牌移動到場面/墓地並繼續回合。透過後再進入下一種動作，不在本小目標內擴充套件完整卡牌結算。

隱藏條件診斷小目標已實現（僅伺服器端）：`SocketIoPayloadCodec` 為 `PlayActions` 和 `TurnEndActions` 生成隱私安全的 `orderList`/`skillConditionCheck`/`uList` 結構摘要，並由 `SocketIoServer`、`SocketIoConnection` 同時記錄入站和出站摘要。用 `119631020` 復現後確認：主動方入站的 `uList` 條目為 `from=Deck,to=Field` 且不帶 `cardId`，對手因此無法實體化該卡；未修改訊息內容或客戶端邏輯。

### 18.12 隱藏牌身份揭示（伺服器職責）

原版客戶端從不生產 `knownList`，只在 `NetworkBattleReceiver` 中消費它——官服掌握雙方洗牌結果，是唯一能告知對手"哪張暗牌剛剛公開"的一方。缺少該欄位時 `NetworkBattleData.ReplaceReceivedCards` 會跳過 `cardId == 0` 的條目，對手牌庫槽位保持佔位卡，瞬念召喚等效果無法渲染。

伺服器實現（不需要任何客戶端補丁）：

- `CardIdentityRegistry`：會話級 index→cardId 權威表，按 `SocketIoServer.CreateDeckData` 的 `idx = 位置 + 1` 契約從發牌結果播種；`Learn` 吸收客戶端自帶 `cardId` 的條目（放逐、丟棄、公開抽取），使對局中途產生的索引後續可解析。
- `HiddenCardRevealer`：在轉發前按機制而非按卡揭示——只有從隱藏區（`Deck`/`Hand`）移動到接收方必須渲染的區域（`Field`/`Cemetery`/`Banish`/`FusionIngredient`/`Riding`/`Reservation`/`Unite`）的牌才需要揭示；技能自身生成的 token 雙方本地一致，不需要揭示。移動到 `Deck`/`Hand`/`None` 的牌保持隱藏。
- 不變式：只向 `knownList` 注入，絕不改寫 `uList`（`BeforeSettingReceiveData` 的牌庫→放逐去重依賴 `uList` 保持原樣）；必須在 `FlipBattlePerspective` 之前注入；解析不出身份的索引保持隱藏，絕不編造 `cardId`。
- `playIdx` 揭示仍只限 `PlayActions`：其他訊息的 `playIdx` 可能指向仍在手牌中的發動卡，擴大範圍會洩露手牌。

已知耦合：`BattlePlayerBase.AddToDeckCardIndexChange` 會在牌返回牌庫時互換索引，從而讓靜態對映失效。該路徑需要 `BattleMgr` 持有啟用的 `XorShiftRandom`，而後者只由 `idxChangeSeed`/`oppoIdxChangeSeed` 建立；伺服器從不下發這兩個欄位，因此對映穩定。若日後新增這兩個種子，本表必須同步執行相同的互換。

未覆蓋的相鄰缺口：原地公開（牌不換區，因此不進 `uList`）由 §18.12.2 補上。

當前驗收：雙開復現 `119631020`，主動方回合結束時確認伺服器日誌出現 `[BattleSession] ... TurnEndActions: revealed N hidden card(s)`，出站摘要中 `knownList[]`/`knownListOpen` 計數大於 0，且對手客戶端能看到黑暗騎士從牌庫登場；同時迴歸普通出牌（`PlayActions`）行為不變。

### 18.12.2 orderList 揭示通道（原地公開）

**聯機模型：確定性重演，不是狀態複製。** `NetworkExecutionInfoCreator.CheckCondition` 的第一句是 `bool flag = base.CheckCondition(...)`，即 `ExecutionInfoCreatorBase` 裡那套普通的本地技能引擎（`ConditionFilterCollection.Filtering`），末尾 `return flag`。中間只在少數「網路敏感」分支裡**覆蓋**這個判定。絕大多數效果之所以不用中繼幫忙就能同步，是因為接收方本地重算了一遍——這也是為什麼實測中「大多數效果都沒問題，只有少數涉及隱藏資訊的效果會出錯」。

覆蓋分支與其資料來源，構成了「什麼會壞」的預測表：

| 覆蓋分支 | 依賴欄位 | 中繼現狀 |
| --- | --- | --- |
| `_isCheckOppoActionData` | `OpponentTargetDataList` ← `targetList`/`oppoTargetList` | 已轉發 |
| `IsNotCheckBuriaRiteCondition` | 埋葬儀式選擇 ← `targetList`/`uList` | 已轉發 |
| `_validateSkillCheckFlag` | `validateSkillIndexList` ← `targetList.skillIndex` | 已轉發 |
| `IsUnapprovedSkill()` | `unapprovedList` ← `uList` | 已轉發 |
| `_isReceiveSkillConditionCheck` | `SkillConditionCheckList` | 未驗證，疑似同族缺陷 |
| `OnWhenDraw`+open_card / `OnDisCardStart` | `knownList` 的 `IsOpen` | 無客戶端生產者 |
| `IsSendOpenMyCardsSkill`+`OnSelfTurnEndStart` | `knownList` | 無客戶端生產者 ← 本節修復 |
| 其餘 | 無 | 本地重演即可 |

**`orderList` 是隻寫通道。** 全量 grep 只有兩處：`NetworkBattleSenderDefine` 的列舉與 `SendCardDataMaker` 的生產者，**零消費者**。這與 `knownList` 只有消費者、沒有生產者是同一個指紋的兩半——官服負責把傳送側的 `orderList` 翻譯成接收側的欄位。旁證：`skillConditionCheck` 傳送時只存在於 `orderList`，而接收方卻是在 `uList`/`knownList` 的陣列元素裡找 `activate`/`count`/`callCount`/`param` 這些鍵；`validate` 的技能序號同樣是從 `targetList` 裡讀出來的。

**缺陷鏈（以 `900444040` 為例，技能 DSL 為 `(preprocess:open_card)(timing:self_turn_end)`）：**

1. 該組合命中 `RegisterValidate.IsSendOpenMyCardsSkill`，`NetworkBattleSetupCardEvent` 掛上 `Event_RegisterOpenMyCards`，傳送側產出 `"orderList": [{"openMyCards": {"idx": [7]}}]`——`RegisterOpenMyCards.MakeSendData` 顯式刪掉 `isSelf`，也不帶 `cardId`。
2. 牌**始終留在手牌**，不換區，因此 `uList` 裡沒有它，§18.12 的「移動揭示」規則天然看不見。
3. 中繼原樣轉發 `orderList`，而 `NetworkBattleReceiver` 沒有 `orderList` 分支 → 丟棄 → `knownCardList` 為空。
4. `NetworkExecutionInfoCreator` 的 `IsSendOpenMyCardsSkill` + `OnSelfTurnEndStart` 分支要求 `GetReceiveCardList()` 裡存在 `Index == ownerCard.Index` 的條目 → 不成立 → **技能在對手客戶端上根本不執行**：沒有傷害、沒有 `OpenCardFromHandVfx`、手牌保持背面。
5. `ReplaceReceivedCards(knownCardList)` 同樣無事可做，佔位卡不會被換成真牌。

**修復：仍然是補 `knownList` 這一個欄位，不是重建 `orderList` 通道。** `HiddenCardRevealer` 新增第二個揭示訊號源：

- `RevealRegisters` 白名單（目前只有 `openMyCards`）。`RegisterTool.OrderListParameter` 的另外 19 個 register 要麼被接收方本地重演，要麼已經經由 `uList`/`targetList` 抵達，丟掉不影響；`openMyCards` 是唯一資訊別處不存在的。
- `EnumerateDeclaredOpenIndexes` 讀 `orderList` 每個 register 的載荷。注意 `RegisterActionBase.MakeSendData` 把整個索引陣列寫在 **`idx`** 鍵下（`MakeUList` 用的是 `idxList`），因此 `EnumerateIndexes` 必須同時接受兩個鍵、且兩者都可能是陣列——原先只按標量解析 `idx` 的程式碼會靜默產出零個索引。
- 與移動揭示共用 `resolvedIndexes` 去重，共用同一條注入管線，注入時機同樣在 `FlipBattlePerspective` 之前。
- 與移動揭示的一處刻意差異：身份解析失敗時**仍然注入 `is_open = 1` 的佔位條目**並打 warning。傳送方已明確宣告這張牌公開，而 `NetworkExecutionInfoCreator` 只按索引放行技能——讓效果結算出來比顯示正確牌面更重要。
- `notBuff` 不轉寫：接收方沒有對應分支。

**為什麼這一條規則覆蓋的是體系而不是單卡：** `RegisterOpenMyCards` 是原版所有「原地公開」機制的唯一出口——`IsSendOpenMyCardsSkill`（回合結束 open_card、放逐時 hand-self）、`IsOpenMyHandSkill`（公開整隻手牌）、`Skill_update_deck.IsOpen`、以及目標不可見的 `Skill_token_draw`。四種機制共用一個 register，因此也共用這一次修復。

**安全性：** 只揭示傳送方自己宣告為公開的牌，不存在資訊洩露；`knownList` 條目缺 `from`/`to` 無害——`SearchForDummyCardInHandAndDeck` 按索引匹配、與區域無關，`CreateActualCard` 的 `_toStateList.Contains(Banish)` 判斷在缺 `to` 時恆假。

**待驗證的同族預測：** `_isReceiveSkillConditionCheck` 可能是第三個同類缺陷（highlander 一類的條件）。`skillConditionCheck` 傳送時只存在於 `orderList`，而接收方卻在 `uList`/`knownList` 元素內查詢它的鍵。若復現成立，按同一白名單機制擴充套件即可。

**驗收：** 雙開復現 `900444040`，主動方回合結束時：入站日誌 `hidden=` 中出現 `orderListKinds=openMyCards:1` 與 `orderEntries=openMyCardsKeys=idx[1]`；伺服器出現 `[BattleSession] ... TurnEndActions: revealed N hidden card(s)`；出站 `hidden=` 的 `knownList[]`/`knownListOpen` 大於 0；對手客戶端能看到手牌翻開並結算效果。同時迴歸 `119631020` 與普通出牌不受影響。

### 18.13 隱藏卡費用狀態橋接（暫緩，首次嘗試已回退）

原版傳送端把隱藏區卡牌的費用變化寫入 `orderList.alter`，例如
`RegisterCostChangeCard` 的 `cost="s2"`。原版接收端不讀取 `orderList`，而是在
`knownList`/`uList` 卡牌條目中讀取整數 `cost`，再由
`ReplaceReceivedCard.CopyDataToActualCard` 應用最終消費。缺口本身是真實的。

**首次嘗試已回退**（伺服器維護影子費用棧，在 `CardIdentityRegistry` 中記錄修飾
器並在每次揭示時寫入 `cost`）。回退原因是兩條與既定原則衝突的架構問題，不是參
數可調的缺陷：

1. **伺服器重算了戰鬥規則。** 該實現把 Add/Set 與減半拆成兩輪結算，無論原始順
   序減半永遠最後生效；遇到 Set 還會清空所有非 resident 修飾器。原版由客戶端自
   己的 `ICardCostModifier` 棧按真實順序結算。
2. **寫入語義遠寬於原版。** `ReplaceReceivedCard.cs:590-593` 對 `cost` 的處理是
   `CostSetModifier`（硬釘死），原版只在 accelerate/crystallize 鏈路帶它（見
   `NetworkBattleReceiver.cs:1473-1478` 的 `mutationAfterCost`）。該實現使任何
   index 只要歷史上出現過一次 `alter`，之後每一次揭示都攜帶 `cost`，波及
   `119631020` 從牌庫召喚出來的牌。

**重做時必須先滿足的收窄規則：** `cost` 只允許寫在「揭示後卡牌仍留在手牌/牌庫」
的 reveal 上——即 `EnumerateDeclaredOpenIndexes`（openMyCards，牌不換區）與
`to ∈ {Hand, Deck}` 的 `EnumerateOpenMoveIndexes`。卡牌進入場/墓地/消滅區後接收
端已有真實卡物件，費用由其自身技能引擎推演，不需要也不應該由伺服器指定。
`EnumerateHiddenMoveIndexes`、`playIdx`、融合素材一律不寫 `cost`。對客戶端已有
`knownList` 條目補寫 `cost` 的做法（無區域約束的全域性塗改）不要再引入。

**影子費用棧另需同時滿足的四個條件，缺一條則不要上：**

- **冪等，抗 Echo。** `Inject` 對所有戰鬥 URI 呼叫，Echo 也在內；`MakeEchoData`
  從回聲方自己的 register manager 重建 orderList，同一邏輯修飾器可能被記兩次。
  需以 `(attachTarget, type, cost, idx)` 為冪等鍵——`attachTarget` 是
  `RegisterAlter.MakeAttachTarget` 寫入的 `EffectSkillPublicCount`，正是原版標識
  技能例項的欄位。
- **隨離開隱藏區清空。** 卡牌進場、被消滅、被 `Transform` 換身份時必須清掉該
  index 的修飾器，否則 index 複用會把別人的費用帶進來。
- **分組索引顯式放棄。** `PrivateAnytimeRandomTargetRegister` 路徑的 `idx` 是
  `PrivateGroupIndexMsg` 字串，伺服器無法解析。這類私有費用變化必須顯式記一條
  日誌並跳過，不能靜默漏掉——「部分同步」比完全不同步更難排查。
- **base cost 不在網路執行緒上取。** `RewriteForReceiver` 跑在 socket 執行緒，
  `CardMaster.GetInstanceForBattle()` 非主執行緒安全，catch-all 會讓它靜默返回
  false、費用時有時無。應在發牌時一次性把 cardId→baseCost 快取進登錄檔。

疊加順序無法在伺服器上正確解決：只要不重算規則，就只能按接收順序依次施加、不做
任何重排；若某卡的實際效果依賴客戶端特有的結算細節，接受它不同步，而不是猜。

**已實現通用 alter 橋接（不含 cost）：** `HiddenAlterBridge` 處理 atk/life/clan/
tribe/spellboost/unionburst/attachTarget 的隱藏區狀態變更，在 `RewriteForReceiver`
中、`HiddenCardRevealer.Inject` 之後呼叫。欄位名翻譯（atk→addAtk/setAtk，
life→addLife/setLife）與數值剝字首（`"a+3"`→`3`）按接收端 `MakeReceiveCardData` 的
消費格式完成。**cost 排除**：需要 base cost（cardId→CardMaster 查詢），socket 執行緒
不安全且無主執行緒鉤子填充快取，留待後續架構改進（需在主執行緒發牌時快取 baseCost，
或改用主執行緒驅動的 message rewrite）。

**2026-09-03 更新：隱藏狀態記錄第一階段已實現。** `HiddenCardStateRegistry` 按雙方
index 跨訊息儲存增幅和原始費用修飾操作，按原版 `RegisterSpellboost` 語義把 `aN` 作為
增量、`sN` 作為絕對設定，並跳過 `Echo` 以避免重複累計。仍未公開的卡透過不含 `cardId`
的匿名 `knownList` 同步絕對 `spellboost`，複用原版 `SetPrivateCardSpellboost`；卡牌
公開時，投影層補入當前累計狀態，並在公開完成後清理該 index 的隱藏副本，避免 index
複用繼承舊狀態。

當前公開投影讀取 CardMaster 的費用規則欄位，用通用的算術表示式求值器計算內建魔力
增幅費用，並將已記錄的 `a/s/d/D` 費用操作按順序摺疊；這只是隱藏狀態投影，不是完整
伺服器卡牌引擎。後續應繼續擴充套件 DSL 編譯覆蓋面，再逐類擴充套件其他隱藏修飾器。

本階段繼續補充了隱藏 `atk/life` 修飾的會話級記錄。伺服器儲存 `a+N/s+N` 的有效
摺疊結果，卡牌公開時投影為原版 `knownList` 的 `addAtk/setAtk/addLife/setLife`；
隱藏期間不傳送客戶端無法消費的偽匿名攻防條目。

### 18.14 瞬念召喚間歇性不同步（排查中）

`119631020` 在聯機中**間歇性**不同步——同一份程式碼，有時正常有時失效。這一條推翻
了兩個此前的判斷，記錄在此以免重複走彎路：

1. **不是費用橋接導致的。** §18.13 的回退沒有解決問題，回退後仍復現。
2. **伺服器側是正確的，不需要再改。** 兩次失敗與成功的報文都經過核對：

   ```
   失敗局 IN  idxList=[5]  from=0 to=20 ; idxList=[37] from=0 to=40 cardId=present
          OUT knownList[]=2, knownListOpen=2
   成功局 [HiddenCardReveal] TurnEndActions from guest: 16=>119631021 42=>119631021
   ```

   兩局都識別了「牌庫→場」與「牌庫→消滅」兩個 index，都注入了帶 cardId 的
   knownList。發牌日誌確認 `119631021` 位於 guest 的 idx 16/17/42，注入的配對與
   發牌完全一致。**索引契約也已核對無誤**：對手牌庫是 40 張 `100011010` 假卡，
   `NetworkUserInfoData.IdListConvertToModelList` 與 `SBattleLoad.InitEnemy` 均按
   `Index = i + 1` 編號，與伺服器 `CreateDeckData` 的 `idx = position + 1` 一致。

**故障因此位於接收端消費 knownList 的環節。** 首要嫌疑是
`ReplaceReceivedCard.SearchForDummyCardInHandAndDeck`（`ReplaceReceivedCard.cs:70-80`）：

```csharp
this._originalDummyCard = battlePlayer.DeckCardList.SingleOrDefault(c => c.Index == this.CardIdx);
```

`SingleOrDefault` 在該 index 重複時**拋異常**、缺失時返回 null；`ReplaceCard` 隨
即返回 null，整條揭示被靜默丟棄。兩種情況都取決於該局此前發生過什麼，因而表現為
間歇性。次要嫌疑是 `NetworkBattleData.BeforeSettingReceiveData` 的 uList 調和
（`from=Deck && to=Banish` 且 knownList 條目 `IsOpen` 時丟棄該 uList 條目）。

**已加入只讀診斷補丁**（`BattleHiddenCardDiagnostics.cs`，經使用者批准）。三個鉤子
全部為 postfix 或無返回值 prefix，不改變任何戰鬥狀態或控制流：

- `ReplaceReceivedCard.ReplaceCard` postfix：記錄 result 是否為 null，以及該
  index 在 deck/hand/cemetery/necromance/reserved 各區的**匹配計數**——deck 與
  hand 是 `SingleOrDefault` 查詢，計數不為 0 或 1 即是缺陷；
- `NetworkBattleData.BeforeSettingReceiveData` prefix：記錄整份 knownList 與
  uList（index、cardId、is_open、from→to），用於區分「條目被丟棄」與「條目從未
  送達」；
- `NetworkExecutionInfoCreator.CheckCondition` postfix（僅 deck-self、僅對手
  卡）：記錄判定結果與所走分支標誌，以及 `GetReceiveCardList()` 的實際內容。

**下一步：** 復現失敗局，按上述三條日誌定位是 dummy 缺失、index 重複，還是
CheckCondition 在 knownList 完好的情況下仍然否決。

### 18.15 隱藏手牌自身駐留減費：第一階段已實現（2026-09-04）

本階段針對 `131321010` 及同族效果完成伺服器側補全。原版
`NetworkSkill_cost_change.IsSend` 會省略「技能持有卡仍在手牌、目標為自身」的
`when_play_other` 費用變化；伺服器因此必須利用雙方完整的 index→cardId 對映，在
公開出牌事件到達時重建這一類規則。

已實現：

- `CardIdentityRegistry` 儲存雙方 index 的 `Deck/Hand/其他` 區域，並在 Ready 時用
  最終換牌結果初始化起手牌；之後由 `uList`、`orderList.move` 和 `PlayActions.playIdx`
  更新區域。
- 從 CardMaster 編譯所有 `cost_change + when_play_other + target=self` 技能，按
  公開出牌的 `card_type/tribe/clan` 過濾，並支援 `hand_self.count`、
  `hand_self.unit.count` 的隱藏條件及常量 `add/set` 費用選項。沒有卡牌 ID 特判。
- 觸發結果寫入現有 `HiddenCardStateRegistry`。目標仍隱藏時不偽造可消費的費用欄位；
  目標之後公開時由現有 `HiddenAlterBridge` 將最終費用投影到 `knownList.cost`，繼續
  複用原版接收端。

本階段暫不計算含複雜私有變數、隨機選擇、臨時移除語義或動態算術表示式的費用規則，
這些留待單獨階段，避免伺服器猜測客戶端內部 modifier 棧。客戶端和反編譯原始碼均未
修改。

### 18.16 房間對戰 HTTP 結算離線化（2026-09-05，待雙開驗收）

退出失敗日誌顯示伺服器已向投降方傳送 `BattleFinish result=106`、向對手傳送
`result=105`，隨後客戶端仍把 `RoomBattleFinishTask` 發往已關閉的官方 HTTP API，
導致無法連線。本階段只修結算任務路由，不修改 Socket 勝負判定或戰鬥規則。

使用者已明確批准這一客戶端請求適配例外：在現有 `OnlineTaskRouter` 中接管聯網房間的
`RoomBattleFinishTask` 及其派生任務（共用原版解析器），不新增 Harmony 補丁。
透過現有 `CompleteTask` 返回非空 `data.battle_result` 和成功響應頭，由原版
`RoomBattleFinishTask.Parse`、`BattleFinishResponsProcessing`、`FinishResultSuccses`
繼續建立結算資料、結束戰鬥並播放勝負表現，不直接改 UI 或發放獎勵。

注意：`BattleFinishSendBase.SettingFinishBattleParameter` 只根據主戰者是否死亡填入
請求的 `battle_result`，不能用於投降等結算；`NetworkBattleManagerBase.BattleResultType`
也由 HTTP 響應解析器賦值，不能作為輸入。適配層讀取原版已接收的
`JudgeResultReceiveCode`，把各類 Win/Lose 結果轉換為 HTTP 的 `1/0`，無效局轉換為
`2`。沒有可用終局碼時記錄警告並返回無效局，不根據主戰者存活猜測勝利。

待使用者部署後分別測試 Host 投降、Guest 投降，確認退出方失敗、對手勝利且不再重試
官方結算任務；另迴歸正常擊敗主戰者的結算。異常斷網只有在原版客戶端已進入結算任務
時才經過此適配，本階段不擴充套件重連、程序退出或房主伺服器關閉的處理。未部署。

### 18.17 結算後返回房間初始化離線化（2026-09-05，待雙開驗收）

使用者確認已出現勝負結算，但返回房間時顯示連線失敗。程式碼確認原版呼叫鏈為
`RoomMatchResultAnimationAgent.returnRoom` → `RoomBase.SetupReturnFromBattle` →
`RoomConnectController.ReSetConnectCoroutine`，先重新連線 Socket 節點，再透過
`PlayerControllerForOwn.InitilizeRoomBattleServer` 發起 `OpenRoomInitilizeRoomBattle`，
成功後傳送 `Reenter`。上一階段只接管了 `RoomBattleFinishTask`，初始化任務仍會落入
官方 HTTP 請求路徑。排查時可讀日誌未包含這次返回失敗，不能認定此處是現場唯一故障。

本階段經使用者明確批准，僅在現有 `OnlineTaskRouter` 中接管聯網模式下的
`OpenRoomInitilizeRoomBattle`。響應返回當前房間的 `battle_id`，雙方歷史欄位明確設為
空 JSON 物件（不能用未指定型別的 `new JsonData()`，原版會讀取 `Count`），以及
`used_deck=0`、`is_settled=0`。本階段不記錄多局賽制歷史。繼續呼叫原版任務解析器和
成功回撥，讓原版設定房間連線狀態併傳送 `Reenter`，不直接改房間 UI，不新增 Harmony
補丁，不重置或刪除伺服器的 `BattleSession`，不修改勝負或卡牌邏輯。

驗收僅限返回房間：使用者自行部署後分別測試 Host 投降、Guest 投降和正常結束，確認
勝負畫面後雙方回到原房間。日誌應出現 `[OnlineTaskRouter] Local room battle
initialization response`，不再出現該初始化任務的 `Sending real request`。
再次開局的會話重置、多局歷史、觀戰和異常斷線恢復不在本階段範圍內；透過本階段測試
後再單獨推進。未部署，等待使用者實際雙開測試。

### 18.18 原房間再次開局（伺服器端，待雙開驗收）

使用者確認投降後雙方已能返回房間，但再次準備不能開始。此次日誌中的房間
`101110267018` 第一局結束後仍為 `Finished`；新連線的 `Reenter.pubSeq=2`、
`SetupComplete.pubSeq=3` 已從頭計數。雙方第二次準備均已到達並被設定為 true，
但沒有新的 `RoomReady`，也沒有轉發這兩條 `SetupComplete`。

原因有兩層：`_roomReadySent` 留著第一局的廣播標記，抑制再次廣播；`BattleSession`
仍儲存舊 `pubSeq` 去重記錄和 `_matchedSent`、發牌、換牌、隱藏狀態、勝負結果，
新準備訊息被當作舊包，即使只解開 `RoomReady` 仍無法正常建立第二局。

本階段只修改 `SocketIoServer`。原版 `PlayerControllerForOwn.Init(false)` 是正常
返房入口，恢復使用 `Init(true)`。因此只在 `Finished` 房間收到顯式
`Reenter(isRecovery=false)` 時，在接受該訊息之前清除雙方準備和廣播標記、替換
整個 `BattleSession`，並把房間恢復為 `Waiting`。保留房間號、玩家槽位、資料和
賽制；新會話透過原有路由器初始化並繼承 CardMaster，牌組仍由下一次原版
`InitRoomBattle` 快照提交。雙端同時或重複返房僅重置一次，不在第二個人返房時
清掉第一個人的新訊息或準備狀態。

已結束房間在 Socket 重新連線時暫不沖刷舊待發訊息，等 `Reenter` 區分恢復與返房。
對局未結束或 `isRecovery=true` 不觸發此次重置。未修改客戶端補丁、HTTP 任務適配、
卡牌邏輯或勝負判定，也未修多局賽制歷史及其他恢復機制。

待使用者自行部署：在同一房間結束第一局，再次雙方準備，確認日誌順序為
`reset for rematch` → 第二次 `RoomReady` → 雙方 `InitRoomBattle` → `Matched` →
`BattleStart`；第二局應能換牌、出牌、結束回合、正常結算。再回房開啟第三局驗證
重複流程。首次開局和普通取消準備應保持不變。未部署，未進行實際遊戲驗收。

### 18.19 返房後對手資料恢復（伺服器端，待雙開驗收）

使用者反饋投降返房後，一方看不到對手。本次日誌中的房間 `102095561639` 已成功
重置新會話，雙方新 Socket 的身份繫結也正確。Guest 先返房、Host 後返房；伺服器
只向重連者直接傳送沒有 `playSeq` 的對手資料，向另一方轉發的則是 `Reenter`。

原版 `RoomConnectController.ReSetConnectCoroutine` 會先呼叫雙方 Player 的
`Clear()`，但該函式僅設定 `IsReady=false`，不會清空身份資料（此前對此的判斷
有誤，現已更正）。待新網路進入 `RoomReady`、初始化 HTTP 成功後傳送
`Reenter(isRecovery=false)`。正常返房保留的玩家資料不依賴重新入房；當前伺服器
若需要重發資料，則使用 `PlayerControllerForOpponent.OnReceived` 能消費的
`RoomEntry`，不能把無處理分支的 `Reenter` 當成資料恢復訊息。原來的資料包
沒有 `playSeq`，被 `StockReceiveMgr`
判為不快取訊息，在 `OnReceiveFast`、`OnRoomInitializeStart` 或 UI 載入階段被
忽略後無法重放。僅在 Socket 建連時沖刷待發佇列也過早：新 Agent 尚未進入房間
狀態時，原版 `RealTimeNetworkBattleAgent.PlayReceiveData()` 會移除房間訊息。

本階段僅修改 `SocketIoServer`：

- 新會話重置時記錄雙方尚未完成返房；對這些玩家不在建連時傳送資料或沖刷佇列。
- 收到正常返房 `Reenter` 後，將傳送者資料透過原版 `RoomEntry` 通知對手，不再
  使用無序號的單向資料快照。保留請求 `pubSeq`，共用現有路由的去重和連續
  `playSeq`；相同請求重發不會重複重置對手資料或準備狀態。
- 對手還在舊戰鬥、新 Socket 初始化中或尚未連線時，訊息留在現有待發佇列；
  收到該玩家自己的 `Reenter` 後再投遞。此時原版已進入 `RoomReady`，帶序號的
  `RoomEntry` 會留在原版接收佇列，直到正常接收器和房間 UI 放行才更新玩家資料。
- 已先返房者收到後返房者的 `RoomEntry`；後返房者收到先返房者排隊的
  `RoomEntry`，不額外重複注入資料，避免覆蓋隨後到達的準備訊息。

首次建房/加入、戰鬥恢復 `isRecovery=true`、HTTP 路由、勝負和卡牌邏輯未修改。
未修改客戶端或反編譯原始碼，未部署。實際雙開驗收仍由使用者完成：分別讓 Host、
Guest 先返回房間，另一方在結算畫面稍作停留再返回，檢查雙方都能看到對手；
隨後準備進入第二局，再結算返房驗證第三局。日誌應顯示雙方各一條
`rematch reentry`，向雙方傳送的資料為帶 `playSeq` 的 `RoomEntry`，然後正常
出現新一局 `RoomReady`、`Matched`、`BattleStart`。

**本階段複測修正（2026-09-05，仍待雙開驗收）：** 使用者反饋 Guest 返房後仍看不到
對手。房間 `101415323150` 的本次日誌確認雙方都已收到伺服器發出的
`RoomEntry(pubSeq=2, playSeq=1)`；這不能證明客戶端已經成功消費。出站欄位列表
明確缺少 `isGuildMember`、`isGuildJoined`、`isFriend`。

缺口在 `CreateRoomEntryWithProfile`：它原來依賴首次 `RoomEntry` 自帶這三個
欄位，而本階段傳入的 `Reenter` 不含它們。原版 `Player.OnEnter` 在存在
`userName` 時會無條件讀取三者；缺鍵會在填入 `ViewerId`、完成資料恢復及呼叫
`EnterRoom` 之前拋異常。`PlayerControllerForOpponent.OnReceived` 已先消費
序號，外層又是空 `catch`，所以沒有明顯報錯，也不會重試該資料包。

此次僅在伺服器資料生成函式中補齊缺失的三個欄位，當時均預設 `0`，與已有
`CreatePlayerSnapshot` 一致；該預設型別仍有錯誤，詳見下方型別修正。首次入房
攜帶的已有值保持不變。當時僅檢查必讀欄位，未正確核對轉換函式的型別要求。
不改上一步返房佇列、序號、客戶端或其他
邏輯，也不部署。驗收仍為投降後雙方返房能看到對手，再次準備進入第二局；
出站 `RoomEntry` 的 `shape` 應包含以上三個關係欄位。

**Guest 顯示覆測修正（2026-09-05，待雙開驗收）：** 房間 `100344775348`
日誌確認向雙方傳送的 `RoomEntry(playSeq=1)` 已包含三個關係欄位，但使用者仍
反饋 Guest 看不到對手。繼續核對原版發現，完整解析資料不等於重新整理房間介面：

- `PlayerControllerForOpponent.OnReceived` 的 `RoomEntry` 分支重新建立對手
  Player，再呼叫 `OnEnter`、`EnterRoom`。
- `RoomBase.AttachEvent` 中對手的 `OnEnterRoom` 回撥僅在非 `VISITOR` 或錦標賽
  時呼叫 `OnPlayerEventOpponentEnterRoom`。普通 Guest 被明確排除，不會由此
  請求 UI 更新。不能套用 Host 的顯示鏈路。
- `RoomBase.UpdateUI` 只設定重新整理請求，介面並非每幀重讀 Player；
  `RoomPlayerDisplayBase.UpdateDisplayBase` 只有被呼叫時才按 `ViewerId != 0`
  顯示對手。原版正常返房保留身份並在初始化末尾重新整理，而當前伺服器晚到的
  資料更新缺少 Guest 的重新整理通知。僅憑伺服器出站日誌仍不能確認此次 Guest
  的實際消費時刻或記憶體值，實際修復結果必須繼續由使用者驗收。

本次僅補全伺服器返房狀態快照：每名玩家每輪首次正常 `Reenter` 時，在其
`RoomEntry` 後傳送該玩家真實準備狀態對應的 `SetupCancel/SetupComplete`，
`isSelf=0`，複用同一玩家方向的連續 `playSeq` 與待發佇列。原版接收鏈為
`CancelReady/Ready` → `OnCancelReady/OnReady` →
`OnPlayerEventOpponentReadyCancel/Ready` → `UpdateUI`，兩種角色都會重新整理。
這是同步伺服器已經重置的準備狀態，不是讓客戶端假裝點選按鈕，也不呼叫
伺服器的準備請求處理或觸發 `RoomReady`。

狀態快照在傳送者的返房請求處理期間生成，先於該連線隨後提交的真實準備操作；
若對手尚未返房，資料、狀態和後續操作均按序排隊。重複 `Reenter` 不重複生成
狀態快照，以免回退對手準備狀態。不修改客戶端、HTTP、卡牌、勝負邏輯，不部署。
驗收首先檢查雙方返房後 Guest 無需選牌組或其他點選就能看到 Host，再測試雙方
準備進入第二局。該階段仍未完成實際雙開驗收，不得據編譯成功認定已修復。

**關係欄位型別修正（2026-09-05，待雙開驗收）：** 使用者更正最新測試為雙方都
看不到對手。房間 `101938172511` 日誌顯示雙方都已被髮送完整欄位的
`RoomEntry(playSeq=1)` 和 `SetupCancel(playSeq=2)`，因此不能繼續將此次
故障歸結為 Guest 獨有的 UI 分支或未補發準備狀態。

共同的確定性錯誤在欄位型別。原版 `Wizard.ConvertValue.ToBool(object)` 是
`bool.Parse(obj.ToString())`，不是接受數字 0/1 的轉換；而伺服器在
`CreateRoomEntryWithProfile` 和 `CreatePlayerSnapshot` 中都把
`isGuildMember`、`isGuildJoined` 生成為整數 `0`。原版先
`InitializeOpponentPlayer()` 建立 `ViewerId=0` 的新物件，再在 `OnEnter`
讀取 `isGuildMember` 時丟擲 `FormatException`，尚未執行 `ViewerId=oppoId`。
外層空 `catch` 吞掉異常；後續準備狀態重新整理顯示的仍是 `IsValid=false` 的物件。
首次真實 `RoomEntry` 的這兩個欄位原本是 bool，首次轉發能保留正確型別，
不能據首次入房可用認定伺服器自己生成的快照也正確。

此次只把兩處生成函式的這兩個預設欄位改為 JSON 布林值 `false`，保留原請求
已有值；`isFriend`、`isOfficial`、`isSelf` 繼續是整數，不能一起改為 bool。
透過只讀 .NET 轉換檢查確認 `bool.Parse("0")`、`bool.Parse("1")` 丟擲
`FormatException`，`false/true` 可以解析。這不等同於實際遊戲驗收。
不新增訊息或客戶端補丁，不部署，不改其他戰鬥或返房邏輯。下一次測試仍只驗收
雙方投降返房後對手顯示，以及再次準備進入第二局。

### 18.20 啟動資料空引用與戰鬥表情（伺服器/離線資料，待雙開驗收）

啟動日誌中的 `SignUpTask`、`SendTraceLogTask` 異常共用同一呼叫鏈：
`ProfileOfflineData.ReapplyCurrentSettings` → `ApplyLeaderSkinSettings`。本地配置
可能包含角色皮膚設定，但遊戲資料尚未完成初始化，`GetClassPrmDictionary()`
可能返回 null，或單個 `ClassCharaPrm.LeaderSkinIdList` 尚未建立。舊程式碼直接
呼叫 `TryGetValue`/`Clear`，異常被 `FakeConnect.ProcessOfflineTask` 捕獲後只留下
錯誤日誌，不影響後續遊玩。本次在離線資料側增加兩級空值保護：字典為空直接跳過，
單個皮膚列表為空跳過該條設定；已有有效設定的行為不變。不修改反編譯客戶端。

對戰表情使用戰鬥協議 `NetworkBattleURI.ChatStamp`，不是房間 UI 的
`PlayerController.ROOM_URI.ChatStamp`。原版傳送端 `NetworkBattleSender.SendChatStamp`
傳送頂層 `stamp`；原版接收端 `NetworkBattleReceiver` 對對手只讀取
`chatStamp` 物件中的 `stamp`，頂層 `stamp` 會被忽略。官方節點會在轉發時完成
這一檢視轉換；Shadowbus 原先通用轉發原樣保留，導致對手收不到表情。本次在
伺服器 `BattleSession.RewriteForReceiver` 中僅針對協議 URI `ChatStamp` 將
`stamp` 轉為 `chatStamp: { stamp }`。由於原版表情不攜帶 `pubSeq`，同時修正
`SequenceBridge` 的無序號分支，使它也經過檢視轉換；無序號訊息不會虛構 `playSeq`。
沒有卡牌特判、沒有客戶端補丁，也不改變傳送方本地表情。

待使用者部署測試：啟動時確認不再出現兩條 `ApplyLeaderSkinSettings` 空引用；進入
對戰後雙方各傳送一次普通表情，確認對手看到對應動畫。房間表情、戰鬥訊息順序和
返房流程迴歸不受影響。

### 18.21 聯機對戰隨機地圖（伺服器，待雙開驗收）

原版普通對戰的 `BattleManagerBase.CreateBackgroundId()` 使用地圖 ID 1 至 7。
此前伺服器在雙方 `selfInfo` 中都固定傳送 `fieldId = 1`，所以每局總是同一場景。
本次在 `BattleSession` 建立 `Matched` 時，使用獨立於卡牌洗牌的隨機流生成一次
1..7 的地圖 ID，並儲存到本局會話；`Matched` 與 `BattleStart` 面向雙方的所有
`selfInfo`/`oppoInfo` 都複用該值。這樣雙方使用原版客戶端場景載入邏輯，無需客戶端補丁，
也不會因兩端各自隨機而產生場景不一致。

待使用者部署測試：連續開始多局，確認地圖會變化；每一局雙方顯示同一地圖，且進入戰鬥、
換牌和現有戰鬥同步不受影響。
