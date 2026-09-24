# Shadowbus 一體化配置編輯器

這是一個純前端 React 應用，用表單編輯 Shadowbus 的 `AIData`、`BossRush`、
`CardMaster`、`Format` 和 `TwoPick` 配置。應用可以部署到 GitHub Pages，所有檔案
都只在瀏覽器本地處理，不會上傳到伺服器。

## 使用

推薦使用最新版 Edge 或 Chrome，點選“開啟 Mods 目錄”，選擇遊戲根目錄下的
`Mods`。首次寫入時瀏覽器會請求目錄寫許可權，之後儲存會直接修改原檔案。

其他瀏覽器或不希望授予寫許可權時，可以點選“匯入目錄”：選擇一個 `Mods` 目錄，
在記憶體副本中編輯，完成後點選“匯出 ZIP”。ZIP 包含匯入時的完整目錄；未編輯的
DLL 等二進位制檔案按原始位元組保留。應用不讀取瀏覽器所選目錄以外的檔案。

直接寫入模式下，每個檔案在本次頁面會話第一次被覆蓋、刪除或重新命名前，都會備份到：

```text
Mods/.shadowbus-editor-backups/<UTC 時間>/<原相對路徑>
```

同一檔案在同一會話只備份一次。關閉或重新整理頁面後重新計為新會話。

## 支援的檔案

| 模組 | 掃描路徑 | 編輯方式 |
| --- | --- | --- |
| BossRush | `BossRush/<包名>/bossrush.json` | 完整已知欄位表單、Boss/加護排序複製、隱藏 Boss、本地 AI 引用 |
| AIData | `AIData/deck|style|emote/*.csv` 與 `BossRush/<包名>/ai/.../*.csv` | Deck 基礎列和 Tag 組、Style/Emote 表格 |
| CardMaster | `CardMaster/*.json` | 補丁列表、屬性字典、技能並行欄位、本地化和陣列欄位 |
| Format | `Format/*.json` | 所有賽制限制和單卡限制 |
| TwoPick | `TwoPick/*.json` | 職業、輪次、卡池、排除與權重規則 |
| AI 參考 | `AIData/ai_*.json`、BossRush Reference 目錄 | 只讀搜尋 |

已知欄位始終顯示中文說明和原始 JSON/CSV 欄位名。JSON 中未知欄位可在每層的
“其他 / 未知欄位”編輯器中檢視與修改；CSV 的未知列會出現在表格末尾並原樣寫回。
應用內建當前匯出的 418 個敵方角色和 61 個 Quest AI 對映，因此離線部署也有 ID
下拉選單；開啟的 Mods 中若有 `BossRush/Reference/enemy_chara_ids.csv` 或
`manifest.json`，同 ID 的本地內容會覆蓋內建目錄。

## 卡牌名稱與內建卡表

應用內建 5933 張卡的名稱、職業、型別和費用攻防，因此所有卡牌 ID 輸入框都會實時
顯示對應卡名，不需要讀取任何本地檔案，離線和 GitHub Pages 部署行為一致：

- 列表和字典中的每個 ID 上方顯示卡名，標題欄統計 `已識別 N/M`。
- 單個 ID 欄位在輸入框下方顯示 `卡名 · 職業 · 型別 · 費用 攻/命`。
- 懸浮在 ID 上仍會顯示卡圖，並附帶卡名和數值；點選卡圖跳轉 Shadowverse Portal。
- 閃卡 ID（末位為 1）自動歸一到基礎卡。
- 內建卡表中沒有的 ID 會產生**警告**而不是錯誤，不阻止儲存：卡表是某次匯出的快照，
  出現新卡包時應重新生成而不是改配置。
- 當前開啟的 CardMaster 檔案中 `newCard` 建立的卡，按其 `localizationFields.CardName`
  和 `intFields` 解析（缺少卡名時沿用模板卡）。其他 CardMaster 檔案不會被讀取，因此
  ID 在 999990000 以上的自制卡顯示為“自制卡牌”且不會觸發未知 ID 警告。

卡表由 `scripts/build-card-catalog.mjs` 從遊戲匯出的 `card_names.csv` 生成
（`CardSkillExporter` 在 `Mods/CardMaster/Reference/` 下自動寫出）。該 CSV 約 3.3 MB
且隨匯出機器的語言和卡池變化，因此不入庫。遊戲更新卡池後重新生成：

```powershell
cd WebEditor
npm run build:catalog                 # 使用預設遊戲路徑
npm run build:catalog -- <csv 路徑>   # 或手動指定
```

指令碼會丟棄閃卡重複行和匯出機器自己的自制卡，只保留遊戲資料，並在卡名含有無法編碼
的字元、或出現未知職業/型別列舉時直接報錯。不要手工編輯 `src/data/cards.generated.ts`。

BossRush 的複製、重新命名和刪除都會操作整個配置包（包含 `ai` 子目錄）；重新命名時會
詢問是否同步 JSON 內部 `id`。其他 JSON 配置重新命名時同樣可選擇同步內部 `id`。

## 校驗與儲存

- 錯誤會禁用儲存，例如非法 ID、BossRush 無主線 Boss、TwoPick 使用原版 UI
  不支援的佈局或輪次衝突。
- 警告不會阻止儲存，但需要再次確認，例如 Boss 自定義牌組不是 40 張。
- 儲存後格式化 JSON；CSV 保留原檔案的 CRLF/LF 換行風格和標準引號轉義。
- 頁面存在未儲存修改時，切換檔案、目錄或離開頁面會提示確認。

## 遊戲內生效時機

- BossRush：每次點選 BossRush 入口時重新掃描並應用配置。
- CardMaster：重新進入卡組列表時熱過載。
- Format：重新進入新建卡組、卡組列表、卡組編輯、選牌組或 P2P 對應介面時過載。
- TwoPick：重新開啟 P2P 建房規則選擇時讀取。
- AIData：自定義練習配置頁點選“重新整理 CSV”；BossRush 本地 AI 隨 BossRush 配置過載。

正在進行的戰鬥不會被網頁編輯器或遊戲熱過載強行重建。修改戰鬥資料後應退出當前
戰鬥並按上面的入口重新進入。

## 本地開發

需要 Node.js 22 或更高版本：

```powershell
cd WebEditor
npm install
npm run dev
```

測試和生產構建：

```powershell
npm test
npm run build
npm run build:catalog      # 僅在需要重新整理內建卡表時執行，見上文
npm run build:reference    # 僅在需要重新整理卡牌效果參考資料時執行，見上文
npm run build:han          # 僅在需要重新整理簡繁摺疊表時執行（需要 Windows），見下文
npm run test:e2e:install  # 首次執行瀏覽器測試時下載 Chromium
npm run test:e2e
```

生產檔案輸出到 `WebEditor/dist`。Vite 的預設 base 為 `/Shadowbus/`，對應本倉庫的
GitHub Pages 專案站點；若部署到其他倉庫名，請修改 `vite.config.ts` 的 `base`。

## GitHub Pages

倉庫包含 `.github/workflows/pages.yml`。在 GitHub 倉庫設定中將 Pages 的 Source
設為 “GitHub Actions”，推送到 `main` 或 `master` 後，工作流會執行測試、構建並
部署 `WebEditor/dist`。工作流不需要金鑰，也不會把使用者的本地 Mods 內容傳送到 GitHub。

## CardMaster 技能欄位

`Skill`、`SkillTiming`、`SkillCondition`、`SkillTarget`、`SkillOption` 和
`SkillPreprocess` 這六個欄位是並行的，且每個欄位內含**兩個列表**：

```text
欄位 = 進化前列表 [ "//" 進化後列表 ]
列表 = 條目 ("," 條目)*
```

例如卡牌 100621020 的 `Skill` 是 `none//damage,heal`——進化前沒有技能，進化後有
兩個（造成傷害、回覆）。這不是「三個逗號槽，第一個帶變體」：遊戲把兩半分別放進
`NormalSkills` 和 `EvolutionSkills`，並且普通演出陣列（`SkillEffectPath` 等）只按
進化前的條數分配，進化後的用 `EvoSkillEffectPath` 一套。唯一的例外是
`SkillEffectTargetType`：卡牌主資料裡沒有對應的 `evo_` 列，兩個形態的目標型別都寫在
這一個欄位裡，同樣用 `//` 分隔（100621020 是 `none//single,single`），遊戲把後半段作為
`EvoSkillEffectTargetType` 暴露出來。有 `evo_` 列的演出欄位偶爾也帶 `//`（全表只有
820531010 一張，`skill_effect_time` 寫作 `2.5,0,0//0`），但那裡的後半段只是重複了
`evo_skill_effect_time` 已有的值，所以參考面板取前半段給進化前形態，進化後照常讀
`evo_` 列。

技能編輯器因此分成「普通形態」和「進化形態」兩組，各自有獨立的「新增技能」——
這一點很重要：若欄位裡已有 `//`，在末尾追加條目會落進**進化後**列表。可以隨時
新增或移除進化形態，沒有進化技能時不會寫出 `//`。

六個欄位必須在兩個半段內都保持並行，編輯器會把以下情況判為錯誤：

- 某個欄位含多個 `//`。
- 一部分欄位帶 `//`、另一部分不帶（無法對齊）。
- 進化前或進化後的條目數在六個欄位之間不一致。

技能編輯器是一個矩形矩陣（六個欄位 × N 個技能），無法表達參差的條目數。遊戲自帶的
個別卡牌確實是參差的（例如 128111030 有五個欄位是 4 普通 + 1 進化、`SkillPreprocess`
卻是 3 + 2），這種內容可以正常讀入和檢視，但一旦編輯就會被補齊成矩形（短的欄位補空
條目）。上面的校驗會在儲存前先把它標成錯誤，所以不會悄悄改掉。

技能欄位可以寫在 `stringAppendFields`（追加到模板卡已有技能之後）或
`stringChangeFields`（整體替換）中，編輯器頂部的「寫入方式」可以切換，切換時會把
六個欄位搬到另一個 map。追加模式需要前置逗號，否則會和模板卡的最後一個條目粘連；
若**模板卡本身**帶進化技能，追加的內容必然落進進化形態，此時只能用完全替換。兩個
map 同時寫技能欄位是合法的（遊戲先替換再追加），但編輯器只結構化編輯
`stringChangeFields`，並會提示合併。

### 匯入 DSL

「普通形態」和「進化形態」各有一個「匯入 DSL」按鈕，可以把從參考面板複製的
`(skill:...)(timing:...)` 直接粘進來：解析出的技能會**追加**到該形態現有技能之後，
不會覆蓋。逗號分隔的多個技能組一次全部匯入，彈窗裡先按欄位列出解析結果再確認。

DSL 比六個欄位能表達的更多，因此兩種情況會被整批拒絕而不是匯入一半：

- **值裡含逗號。** `(condition:count_over(me.hand,3))` 在 DSL 裡是**一個**條件（括號
  是配對的），但六個欄位本身就用逗號分隔條目，寫進去會變成兩條並讓這個欄位和其他五
  個錯位。遊戲把這類表示式放在 `skill_effect_condition`，本編輯器不管理該欄位。
- **值裡含 `//`。** 兩個形態要分別匯入到對應的那一組，而不是在一個條目裡造出分隔符。

演出欄位（`effect_path`、`se_path`、`effect_target_type` 等）不會被拒絕，但也不會被
匯入——六個欄位裡沒有它們的位置，彈窗會把這些鍵列出來提示，需要在「字串替換」中
手動新增。

## 卡牌效果參考面板

右下角的懸浮按鈕隨時可以點開一個**始終在最頂層**的參考面板，用來一邊寫自己的效果、
一邊翻遊戲原本的卡牌。它不是模態框：開啟時下層表單照常可點，也會浮在技能 DSL 編輯
彈窗之上，可以拖動標題欄移動、拖右下角改大小，關閉後會記住搜尋詞和麵板位置。三種方式
都能收起：標題欄右上角的 ×、焦點在哪裡都生效的 Esc（焦點在彈窗裡時先關彈窗）、再次
點選懸浮按鈕。標題欄的拖動只在按下的不是按鈕、輸入框或連結時才開始——否則捕獲指標會
把隨後的 pointerup 連同合成出的 click 一起改指到標題欄上，右上角的 × 就點不動了。

- 搜尋卡名、效果文（去掉 `[u]`、`[ffcd45]`、`<<>>` 等標記後匹配）、原始技能欄位，或
  直接輸入 4 位以上的卡牌 ID；空格分隔的多個詞是「與」的關係。結果行標註命中來源。
- 簡體和繁體互相匹配：查詢和被搜尋的文字都先摺疊成簡體再比較，所以內建卡表是繁體匯出
  時，用「從者」「傷害」也能查到「從者」「傷害」，反之亦然（見下文的摺疊表）。
- 展開一張卡後顯示卡圖、卡名數值、效果文、六個技能欄位的原文（含 `//`）、按形態拆開
  的每個技能，以及該卡的 `skill_effect_condition`（編輯器的六欄位模型不含此欄位，
  所以只展示不參與生成）。
- 一鍵複製：**每個技能各有一份自己的 DSL**，可以單獨複製——通常只想抄一張卡里的某
  一個效果，而不是它的全部效果；此外還有整個形態合併後的 DSL（進化前、進化後各一份，
  因為 DSL 無法表達 `//`）、以及保留 `//` 的 `stringChangeFields` JSON 片段。複製出的
  DSL 可以直接用 CardMaster 編輯器的「匯入 DSL」粘回去（見上文）。

資料由 `scripts/build-card-reference.mjs` 生成，聯接兩個匯出：
`CardMaster_Default_backup.csv`（遊戲自身的卡牌主資料，六個技能欄位和演出列都是原文，
但文字只有本地化 ID）與 `Mods/CardMaster/Reference/card_names.csv`（有本地化後的效果
文）。只保留有技能或有效果文的非閃卡（當前 5890 張），生成
`src/data/cardReference.generated.ts`：

```powershell
cd WebEditor
npm run build:reference                                  # 使用預設遊戲路徑
npm run build:reference -- <backup csv> <card_names csv> # 或手動指定
```

這份資料比內建卡表大得多（blob 約 4.3 MB，其中演出欄位佔 0.7 MB），因此單獨打包成一個
chunk，只在第一次開啟面板時下載，不影響首屏。若 `card_names.csv` 來自舊版 mod（沒有
`evo_skill_description` 列），只有進化後才有效果文的卡會缺文字，面板會提示重新匯出。

`CardMaster_Default_backup.csv` 本身有一處編碼損壞需要注意：匯出它的工具用 DBCS 內碼表
讀了遊戲的 UTF-8，日文的 `TribeNameId`（`TN_指揮官`、`TN_レヴィオン` 等）因此變成亂碼；
亂碼字元與欄位末尾的逗號湊成非法位元組對時，兩者一起被替換成一個 `?`，該行就少了一個
分隔符——之後每一列都前移一位，行尾補一個空欄位，**長度檢檢視不出來**。全表 251 行
基礎卡（4%）如此，若不處理就會把 `rarity` 當成 `skill` 讀。生成指令碼用 `rarity` 必須是
數字來檢測錯位，在 `TribeNameId` 最後一個 `?` 處重新切開來修復，並要求修復後原不變式
成立才接受；多部族的卡把該欄位用引號包住（`"TN_兵士,TN_レヴィオン"`），丟掉的是引號而
不是逗號，會一路串下去無法修復，只有 120231010 和 120241010 兩張，按 ID 跳過。修復率
低於失敗率時指令碼直接報錯，而不是猜。

### 簡繁摺疊表

`src/data/hanVariants.generated.ts` 是搜尋用的繁體→簡體字元表，由
`scripts/build-han-variants.mjs` 從 Windows 自帶的 `LCMapStringEx`
（`LCMAP_SIMPLIFIED_CHINESE`）生成，因此無需安裝依賴、也不聯網：

```powershell
cd WebEditor
npm run build:han
```

U+4E00–U+9FFF 的 20992 個漢字中有 2473 個摺疊到不同字元。表隨程式碼入庫，執行時不下載
任何東西——和內建卡表一樣的約束。**只有這一個方向**：搜尋時把查詢和被搜尋的文字都摺疊
成簡體再比較，一張表就能雙向匹配；反方向是一對多（簡體「發」既是「發」也是「髮」），
做不成表。指令碼會斷言執行時依賴的兩條性質：對映逐字一對一（摺疊不改變字串長度），且
沒有目標字本身又是源字（摺疊一次和摺疊兩次等價）。

摺疊只用於搜尋，絕不用於寫回檔案：它是檢索鍵，不是轉換——遊戲需要卡牌本來的寫法。

## CardMaster 攻擊特效

CardMaster 編輯器支援 `attackEffectFields`。每個欄位使用 `[普通, 進化]` 兩個值：`effectPath`（特效路徑）、`se`（音效路徑）、`moveType`（移動型別）、`effectEnginType`（`NONE`、`SHURIKEN`、`FLATOUT` 或 `SOLID`）和 `time`（秒）。留空欄位會繼續使用模板卡牌的攻擊特效。

## 當前限制

- 編輯器只驗證 Shadowbus 已知的結構約束，不解析卡牌技能 DSL 或 AI 表示式語義。
- 內建卡表是某次遊戲匯出的快照，語言取決於匯出時的遊戲語言（當前為繁體中文）；搜尋時
  簡繁互相摺疊，所以用簡體也能查（見上文的簡繁摺疊表），但顯示出的卡名仍是匯出時的
  寫法。新卡包需要重新執行 `npm run build:catalog` 才會出現。
- 卡牌 ID 仍需手動輸入或批次貼上，尚無按卡名選卡的下拉介面；寫效果時可用右下角的
  卡牌效果參考面板按卡名或效果文查詢現成卡牌（見上文）。
- File System Access API 的直接目錄讀寫只由 Chromium 系瀏覽器完整支援；其他瀏覽器
  使用匯入目錄和 ZIP 匯出。
- `Reference`、BossRush `State`、`selected.txt` 和 AI 匯出 JSON 只作為參考或執行狀態，
  不由表單修改。
