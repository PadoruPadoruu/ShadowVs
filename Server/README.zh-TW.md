# Server 與 P2P 聯機

[返回英文主 README](../README.md) | [繁體中文主 README](../README.zh-TW.md)

本目錄包含 Shadowbus 的 Socket.IO 房間、任務路由與聯機執行階段。

## 使用檔案

- [Socket.IO 聯機快速開始](QUICKSTART.zh-TW.md)：房主、加入者、網路地址與關鍵日誌。
- [Socket.IO 聯機實現路線圖](IMPLEMENTATION_PLAN.zh-TW.md)：架構決策、協議範圍與驗收階段。

## 程式碼區域

- `SocketIO/`：Engine.IO、Socket.IO 與 WebSocket 傳輸。
- `Room/`：房間、玩家與賽制模型。
- `Network/`：連線碼與即時端點資料。
- `Core/`：伺服器核心支援。
- `UI/`：聯機介面輔助。

相關入口：[OnlineRuntime.cs](OnlineRuntime.cs)、[OnlineTaskRouter.cs](OnlineTaskRouter.cs)。