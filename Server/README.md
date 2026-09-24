# Server 与 P2P 联机

[返回英文主 README](../README.md) | [繁体中文主 README](../README.zh-TW.md)

本目录包含 Shadowbus 的 Socket.IO 房间、任务路由与联机执行阶段。

## 使用文件

- [Socket.IO 联机快速开始](QUICKSTART.md)：房主、加入者、网路地址与关键日志。
- [Socket.IO 联机实现路线图](IMPLEMENTATION_PLAN.md)：架构决策、协议范围与验收阶段。

## 程式码区域

- `SocketIO/`：Engine.IO、Socket.IO 与 WebSocket 传输。
- `Room/`：房间、玩家与赛制模型。
- `Network/`：连线码与即时端点资料。
- `Core/`：伺服器核心支援。
- `UI/`：联机介面辅助。

相关入口：[OnlineRuntime.cs](OnlineRuntime.cs)、[OnlineTaskRouter.cs](OnlineTaskRouter.cs)。