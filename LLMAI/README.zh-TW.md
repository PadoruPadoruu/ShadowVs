# LLM AI

[返回英文主 README](../README.md) | [繁體中文主 README](../README.zh-TW.md)

本目錄包含以 OpenAI 相容 API 驅動自定義練習對手的實作。

詳細配置、JSON 決策協議、計劃編譯、重規劃與日誌說明見 [大模型對戰 AI](../Docs/LLM_AI.zh-TW.md)。

主要檔案：

- `LLMAIModels.cs`：狀態、動作與決策模型。
- `LLMAITurnController.cs`：回合控制、驗證與回退。
- `LLMOpenAIClient.cs`：Responses API 與 Chat Completions 請求。
- `LLMPlanCompiler.cs`：虛擬戰場計劃編譯。