# Shadowbus

**繁體中文** | [English](README.md)

## 檔案導覽

- [檔案中心](Docs/README.zh-TW.md)
- [Mods 與配置](Mods/readme.zh-TW.md)
- [伺服器與 P2P 聯機](Server/README.zh-TW.md)
- [WebEditor](WebEditor/README.zh-TW.md)
- [LLM AI](LLMAI/README.zh-TW.md)

Shadowverse 國際服的單機化與卡牌 Mod 工具，基於 BepInEx 6 開發。

本倉庫同時提供可部署到 GitHub Pages 的[一體化 Web 配置編輯器](WebEditor/README.zh-TW.md)，
支援用中文表單編輯 AIData、BossRush、CardMaster、Format 和 TwoPick 配置，並可直接
讀寫本地 Mods 目錄或匯出完整 ZIP。

## 功能

- 單機模式：支援主介面、無限制卡組編輯、CPU 對戰和開包動畫。
- 預設解鎖全部卡牌、主戰者皮膚、卡背與主介面背景，並在本地儲存背景選擇。
- 無限制卡組：忽略職業、卡牌數量和卡組張數限制，也可以加入衍生卡。
- 自定義練習：可指定對手卡組、職業、主戰者和 AI CSV。
- 卡牌 Mod：修改或新增卡牌，並支援自定義卡圖、語音與文字。
- 卡組列表熱過載：進入卡組列表時重新載入 `CardMaster` 配置。
- 主動技能：使用 `when_activate` 為場上隨從新增“啟動”按鈕，可設定 PP 消費。
- 自定義技能：複製卡牌資訊與能力，或在保留自身能力的同時獲得目標能力。
- Socket.IO 房間對戰：房主啟動內嵌 Socket.IO 節點並生成加密連線碼，另一名玩家貼上連線碼後透過原版實時網路加入房間。

目前僅支援無限制卡組，AI 強化仍在開發中。

## 安裝

### 使用成品包

從[百度網盤](https://pan.baidu.com/s/1iNJ7HMVR2cbV1aKvLzI2AA?pwd=7ejh)下載 BepInEx 和外掛壓縮包，解壓到 Shadowverse 遊戲根目錄。

### 手動安裝

1. 安裝 BepInEx 6 Mono 32 位版本。
2. 將 `Shadowbus.dll` 和 `Newtonsoft.Json.dll` 放入 `BepInEx/plugins/`。
3. 將專案中的 `Mods` 資料夾複製到遊戲根目錄。

安裝後的主要目錄如下：

```text
Shadowverse/
├─ BepInEx/plugins/Shadowbus.dll
└─ Mods/
   ├─ AIData/
   │  ├─ deck/
   │  ├─ style/
   │  └─ emote/
   ├─ UnlimitedDecks/
   ├─ CardMaster/
   ├─ CardImages/
   └─ CardVoices/
```

## 聯機對戰

聯機對戰功能正在開發中。實時傳輸已從自定義 TCP 切換為原版相容的 Socket.IO over WebSocket；建立/加入房間仍由本地任務路由適配官方 HTTP API。

## 增強日誌

Shadowbus 會在 BepInEx 的全域性日誌分發邊界統一格式化日誌，因此普通模組、Unity/BepInEx 轉發日誌和聯機日誌都會使用同一套格式。BepInEx 原有的 `[Level:Source]` 字首隻保留一次；等級顏色只在外部控制檯輸出邊界應用，文字日誌不會出現 ANSI 控制符。過長內容會按配置換行，併為字首預留寬度。

增強日誌預設另存為 `BepInEx/LogOutput-enhanced.log`，不會替換原始日誌檔案。卡牌 ID 如果能在當前 `CardMaster` 中解析，會附加卡名和費用；卡牌效果文字預設關閉，以避免普通日誌過長。

配置檔案中的 `[Logging]` 段：

| 配置項 | 預設值 | 說明 |
| --- | --- | --- |
| `EnhancedEnabled` | `true` | 啟用全域性增強格式和增強日誌檔案 |
| `ShowCardDetails` | `true` | 將卡牌 ID 附加為“卡名 + 費用” |
| `ShowCardEffects` | `false` | 附加卡牌效果和進化效果文字 |
| `DetailedOnline` | `false` | 記錄聯機對戰的詳細訊息；卡牌效果是否顯示仍由 `ShowCardEffects` 控制 |
| `AnsiColors` | `true` | 在 BepInEx 外部控制檯中按日誌等級使用真實控制檯顏色；`Player.log` 和增強日誌檔案始終保持純文字 |
| `WrapWidth` | `140` | 單行最大字元數，設定為 `0` 關閉自動換行 |
| `EnhancedFile` | `BepInEx/LogOutput-enhanced.log` | 增強日誌路徑；相對路徑以遊戲根目錄為基準 |

`DetailedOnline=true` 適合復現聯機問題；常規遊玩建議關閉，以減少日誌量和卡牌文字查詢開銷。

## 自定義練習

進入“單人 > 對戰”，在對手職業選擇頁點選第九個“自定義卡組”圖示。配置頁可同時選擇：

- 對手的本地無限制卡組、職業和已擁有主戰者。
- 原作 AI 預設、邏輯等級和生命上限。
- 自定義 Deck、Style、Emote CSV。

自定義 CSV 分別放入 `Mods/AIData/deck/`、`style/` 和 `emote/`。檔案需要保持原作對應 CSV 的列格式；配置項留為“使用原作預設”時，會使用當前職業所選預設的原始 AI 資料。配置頁開啟後新增檔案，可點選“重新整理 CSV”重新掃描。

### AI 主戰者語音

支援自定義主戰者語音，`Mods/AIData/emote/ai_emote_sample.csv` 是一份可直接使用的現成檔案。皮膚實際擁有哪些語音序號見 [Mods/AIData/README.zh-TW.md](Mods/AIData/README.zh-TW.md)，完整語法見 [Docs/AI_CSV_Guide.zh-TW.md](Docs/AI_CSV_Guide.zh-TW.md)。

### AI 行為配置

`BepInEx/config/` 下外掛配置檔案的 `[AI]` 段，控制 AI 如何處理原作 AI 資料沒有描述的卡牌：

| 配置項 | 預設值 | 說明 |
| --- | --- | --- |
| `StallTimeoutSeconds` | `30` | AI 無進展多少秒後強制結束回合，`0` 關閉 |
| `UnknownCardPlayBonusMin` | `0.5` | 無 AI 資料卡牌的最低出牌加分 |
| `UnknownCardPlayBonusMax` | `1.5` | 最高出牌加分，兩項都填 `0` 則只保留防崩潰 |
| `PriceUnpricedCards` | `true` | 是否按標籤為「有模擬標籤、無計分標籤」的法術和護符折價 |
| `RespectPlayLimitLocks` | `false` | 開啟後，原作用 `playLimit` 鎖定的卡牌跳過定價 |
| `LowLifeHealThreshold` | `10` | 主戰者回復只在該生命值及以下計分 |

## 卡牌 Mod

卡牌補丁位於 `Mods/CardMaster/`：

- `.json` 檔案會被載入，`.example` 檔案僅作為示例。
- `newCard` 為 `false` 時修改 `templateCardId` 對應的卡牌。
- `newCard` 為 `true` 時以 `templateCardId` 為模板建立 `cardId` 對應的新卡。
- `intFields` 修改數值欄位。
- `intArrayFields` 修改整數或列舉陣列欄位；卡牌型別使用 `"Tribe": [型別列舉值]`。
- `stringChangeFields` 替換技能等字串欄位。
- `stringAppendFields` 在原字串後追加內容。
- `localizationFields` 修改卡名、能力文字和背景文字。
- `voiceFiles` 使用 `Mods/CardVoices/` 下的本地音訊替換卡牌語音。

修改配置後進入卡組列表即可熱過載。新增卡牌應使用未佔用的卡牌 ID；卡圖放在 `Mods/CardImages/`，並透過 `ResourceCardId` 引用。

- 進化前卡圖命名為 `<ResourceCardId>.png`。
- 進化後卡圖命名為 `<ResourceCardId>_evo.png`；未提供時自動使用進化前卡圖。
- 修改已有卡牌時，補丁會同步應用到其普通版和閃卡版，同時保留兩個版本各自的身份欄位。
- `stringArrayFields` 可用於替換 `SkillEffectPath`、`SkillSe`、`EvolEffectPath` 等 `string[]` 欄位。
- `foilEffectCardId` 可為閃卡指定原版卡牌的動態材質效果。可填寫該來源卡的普通或閃卡 `CardId`；僅目標記錄為 `IsFoil=true` 時生效，卡圖仍使用目標卡自己的 `ResourceCardId` 和 PNG。來源與目標必須同為隨從或同為法術/護符，且來源必須是原版已有卡。若同時製作普通版和閃卡版，為了讓普通版不誤用閃卡材質，兩者必須使用不同的 `ResourceCardId`；共享資源 ID 時該覆蓋會被禁用。只有單獨製作一條閃卡記錄時可以繼續使用它自己的 `NormalCardId`。
- `voiceFiles` 支援 WAV、MP3、OGG、AIF 和 AIFF，路徑相對於 `Mods/CardVoices/`。可分別指定出場、進化、攻擊、進化後攻擊、破壞、進化後破壞及普通/進化技能語音；詳細格式見 [CardMaster 指南](Mods/CardMaster/README.md#為卡牌指定本地語音)。
- 遊戲內匯出卡牌資料時會把卡牌型別寫入 `intArrayFields.Tribe`；例如士兵為 `[2]`、機械為 `[7]`。

專案已提供以下擴充套件：

| 關鍵詞 | 用途 |
| --- | --- |
| `when_activate` | 為己方場上隨從提供主動發動時點；在 `SkillPreprocess` 中使用 `use_pp=N` 設定 PP 消費。 |
| `skill_geminize` | 複製目標隨從的名稱、型別、身材、文字與全部技能，並清除自身除該技能外的技能。 |
| `skill_acquire_skills` | 獲得目標隨從的全部技能與非身材 Buff，並保留自身技能；不會複製同型別技能或攻擊力、生命值修正。 |
| `skill_mirror` | 成為法術或單體能力的指定目標時，使對應效果對使用者的隨機隨從再生效一次。 |

`skill_mirror` 支援 `all=true/false`、`include_self=true/false` 和 `ability=true/false`。前兩項控制追加效果應用於隨機一個或全部隨從，以及映象目標自身能否成為追加目標；`ability=true` 時，除法術外，其他明確指定本隨從的單體能力也能觸發，隨機和群體效果不會觸發。預設值依次為 `false`、`true` 和 `false`。

具體配置可參考 `Mods/CardMaster/` 下的示例和現有卡牌檔案。更多技能時點說明見 [Mods/readme.zh-TW.md](Mods/readme.zh-TW.md)。

### CardMaster 攻擊特效

`attackEffectFields` 可設定卡牌攻擊時的普通/進化兩套演出資料。欄位值均為 `[普通, 進化]`：`effectPath`（特效路徑）、`se`（音效路徑）、`moveType`（移動型別）、`effectEnginType`（引擎型別 `NONE`/`SHURIKEN`/`FLATOUT`/`SOLID`）和 `time`（時長）。欄位留空時保留模板卡牌原值。

```json
"attackEffectFields": {
  "effectPath": ["btl_attack_1", "btl_attack_2"],
  "se": ["se_btl_attack_1", "se_btl_attack_2"],
  "moveType": ["DIRECT", "DIRECT"],
  "effectEnginType": ["SHURIKEN", "SHURIKEN"],
  "time": [0.5, 0.5]
}
```

## 構建

```powershell
dotnet build Shadowbus.sln
```

構建產物位於 `bin/Debug/net46/Shadowbus.dll`。專案需要引用遊戲的 `Assembly-CSharp.dll`；如果遊戲安裝位置不同，請調整 `Shadowbus.csproj` 中的 `HintPath`。

### 除錯部署與熱修復

插件 DLL 會在 BepInEx 啟動時載入遊戲處理程序。遊戲執行期間不能安全地替換或卸載它；程式碼變更需要先停止遊戲、重新構建、複製 DLL，再重新啟動遊戲。

在倉庫根目錄中，可以使用以下命令手動部署除錯版本：

```powershell
dotnet build Shadowbus.sln --configuration Debug -p:GameRoot="C:\Path\To\Shadowverse"
Copy-Item .\bin\Debug\net46\Shadowbus.dll `
  "C:\Path\To\Shadowverse\BepInEx\plugins\Shadowbus.dll" -Force
```

請將兩個路徑替換為遊戲安裝位置。`GameRoot` 也可作為 MSBuild 屬性使用，因此不需要為每台機器修改專案檔。若遊戲仍在執行，複製可能因 DLL 被鎖定而失敗；即使複製成功，記憶體中已載入的組件也不會改變。每次修改程式碼 DLL 後都必須重新啟動遊戲。

若只是修改配置，不需要重新構建插件，可使用現有的資料熱過載入口：

- 開啟卡組列表時重新載入 `CardMaster` 與卡組資料。
- 開啟新建卡組、卡組列表、卡組編輯、選擇卡組或 P2P 賽制畫面時重新載入 `Format`。
- 開啟 BossRush 入口時重新載入 BossRush 配置。
- 在自定義練習中使用「重新整理 CSV」重新掃描 AI CSV。
- 修改 WebEditor 後重新開啟對應的遊戲畫面即可套用。

這些入口只會更新配置和資料；進行中的對局不會重建已建立的卡牌，因此修改卡牌資料後請開始新對局。除錯時可查看 BepInEx 日誌；程式碼修復仍需要重新啟動遊戲。

## 注意事項

- 本專案面向單機和 Mod 測試用途。
- 修改卡牌配置前建議保留備份。
- 正在進行的對局不會自動重建已生成的卡牌，測試配置時建議開始新對局。
