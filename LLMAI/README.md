# LLM AI

[返回英文主 README](../README.md) | [繁体中文主 README](../README.zh-TW.md)

本目录包含以 OpenAI 相容 API 驱动自定义练习对手的实作。

详细配置、JSON 决策协议、计划编译、重规划与日志说明见 [大模型对战 AI](../Docs/LLM_AI.md)。

主要档案：

- `LLMAIModels.cs`：状态、动作与决策模型。
- `LLMAITurnController.cs`：回合控制、验证与回退。
- `LLMOpenAIClient.cs`：Responses API 与 Chat Completions 请求。
- `LLMPlanCompiler.cs`：虚拟战场计划编译。