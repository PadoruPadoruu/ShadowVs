# 大模型對戰 AI

Shadowbus 可以在自定義練習中用 OpenAI 相容介面接管對手 AI。預設優先使用 Responses API；只有 `Auto` 模式檢測到端點或請求欄位明確不相容時，才單次回退 Chat Completions。
起手換牌仍由原作 AI 處理；玩家側雙 AI 不受影響。

## 配置

首次啟動後編輯 BepInEx 配置中的 `[LLMAI]`：

```ini
[LLMAI]
Enabled = true
Endpoint = https://api.openai.com/v1/chat/completions
ResponsesEndpoint =
ChatCompletionsEndpoint =
ApiMode = Auto
ApiKey =
Model =
ReasoningEffort = high
TimeoutSeconds = 12
MaxCandidates = 512
MaxPlanSteps = 12
MaxApiCallsPerTurn = 12
MaxResponseTokens = 768
MaxOutputTokens = 4096
LethalSearchMaxPatterns = 32
LethalSearchBudgetMs = 1000
PromptFile = Mods/AIData/llm_prompt.txt
DebugLogPayloads = false
```

`Endpoint` 保持向後相容。以 `/responses`、`/chat/completions` 或 `/v1` 結尾時會自動推導兩種介面地址；兩個專用 Endpoint 可覆蓋推導結果。`ApiMode` 接受 `Auto`、`Responses`、`ChatCompletions`。`ReasoningEffort` 接受 `none`、`minimal`、`low`、`medium`、`high`、`xhigh`；留空時不傳送。

`MaxOutputTokens` 是 Responses API 的推理與最終 JSON 共享預算；舊 `MaxResponseTokens` 繼續用於 Chat Completions。`PromptFile` 不存在時使用程式集內建提示詞。API Key、Authorization 與玩家隱藏手牌不會寫入日誌或請求正文。
只有 `Enabled`、`Endpoint`、`ApiKey` 和 `Model` 都有效時才會接管自定義練習的對手回合。

## 決策協議

Responses 請求使用 `instructions`、`input`、`max_output_tokens`、`reasoning.effort`、`store=false` 和嚴格 `text.format.json_schema`。Chat 回退繼續傳送 `reasoning_effort`，模型不支援時會明確失敗，不會靜默降低推理強度。介面必須返回單個 JSON 物件，不要附加 Markdown：

```json
{
  "state_hash": "請求中的原值",
  "goal": "combo",
  "reason": "先解場，再展開",
  "steps": [
    {
      "step_id": "s1",
      "type": "play",
      "actor": "card:self:104",
      "mode": "accelerate",
      "targets": ["card:opponent:22"]
    },
    {
      "step_id": "s2",
      "type": "turn_end",
      "targets": []
    }
  ]
}
```

`goal` 只接受 `lethal`、`combo`、`tempo`、`defend`、`setup`。動作只接受請求中列出的合法動作；卡牌引用使用執行時 Index，不按卡名匹配。

合法動作會給出 `pp_cost`、`pp_after`、`ep_cost`、`draw_count`、`reveals_hidden_information` 和 `requires_replan_after`。抽牌、融合或其他未知資訊邊界即使模型遺漏標記，編譯器也會在該動作後截斷計劃並重規劃。

## 執行與回退

整份計劃先在虛擬戰場編譯。任一步費用、目標、使用形態或守護限制不合法，整份計劃都會被拒絕。`lethal` 計劃還必須在虛擬戰場確認對方主戰者死亡。

真實戰場一次只執行一步，等待操作佇列和 VFX 結束後比較預測狀態。狀態偏離時丟棄剩餘步驟並帶上原目標與已執行步驟重新請求。請求失敗、響應非法、候選超過上限或重規劃次數耗盡時，原作 AI 從當前真實局面繼續本回合。

當真實決策點恰好只有一個合法動作時，控制器會構造並虛擬驗證一個本地 `FORCED` 計劃，直接執行該動作而不請求 LLM。動作仍使用相同的結算等待、狀態校驗和未知資訊重規劃機制。

當前原作 `AIVirtualFusionSimulator` 只更新 `AIVirtualField`，不能可靠地把同一虛擬副本繼續轉換回 `BattlePlayerPair`。因此融合動作必須作為計劃最後一步並設定 `replan_after: true`。

每個真實決策狀態都會先執行原作 `AILethalSimulator`。搜尋按空出牌模式和原作模式順序進行，受 `LethalSearchMaxPatterns` 與 `LethalSearchBudgetMs` 限制。候選斬殺仍需透過 Shadowbus 計劃編譯器複驗；只有最終確認對方主戰者死亡才直接執行。超時或模擬異常只跳過本地斬殺，不會因此立即交還原 AI。

## 決策日誌

LLM AI 使用 BepInEx 的 Message、Info、Warning、Error 和 Debug 級別區分顏色，並用樹狀結構集中展示目標、理由和已驗證動作。例如：

```text
[LLM AI] ┌─ PLAN 2  [TEMPO]
  │  WHY     先抽牌確認選擇，再投入剩餘 PP
  ├─ 01  PLAY/NORMAL  card:self:4  => a12bc34d...
  └─ 02  TURN END
     2 steps verified
```

`-> MODEL` 和 `-> ACT` 表示請求與實際執行，`+ OK` 表示預測狀態匹配；黃色 `REPLAN` 塊會說明計劃為何被截斷，紅色 `ORIGINAL AI` 塊表示已交還原作 AI。完整請求、響應正文和狀態差異僅在 `DebugLogPayloads = true` 且啟用 Debug 日誌時輸出，常規日誌不會顯示 API Key、Authorization 或原始推理內容。
