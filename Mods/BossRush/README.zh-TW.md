# BossRush 本地配置指南

Shadowbus 會恢復客戶端中保留的 BossRush 介面和戰鬥流程，並以本地 JSON
代替已經關閉的官方伺服器響應。BossRush 配置只引用遊戲現有的卡牌、角色、
場地、BGM、AI 和技能 DSL，不會生成新美術或新增技能語義。

## 目錄結構

```text
Mods/BossRush/
├─ default/
│  ├─ bossrush.json
│  └─ ai/
│     ├─ deck/
│     ├─ style/
│     └─ emote/
├─ my_challenge/
│  ├─ bossrush.json
│  └─ ai/
├─ Reference/
│  ├─ manifest.json
│  ├─ enemy_chara_ids.csv
│  ├─ quest_ai_setting.csv
│  ├─ deck/
│  ├─ style/
│  └─ emote/
├─ State/
│  └─ <config_id>.json
└─ selected.txt
```

- `BossRush` 下每個直接子目錄代表一個配置包。
- 子目錄內必須存在 `bossrush.json` 才會被識別。
- `Reference` 和 `State` 是保留目錄，不會出現在遊戲內配置選擇列表。
- 只有一個有效配置時直接使用；有多個配置時，進入前使用遊戲現有滾輪對話方塊選擇。
- `selected.txt` 儲存上次選擇的配置 ID。
- 配置 ID 對應獨立狀態檔案，不同配置的進度、牌組和能力不會互相覆蓋。
- 每次點選 BossRush 入口都會重新掃描配置目錄；執行中新增、刪除或修改配置後，無需重啟遊戲。

## 完整結構

```json
{
  "schema_version": 5,
  "id": "my_challenge",
  "display_name": "My BossRush",
  "detail_title": "Challenge Rules",
  "detail_text": "Defeat all three bosses with one deck.\nChoose one upgrade before each battle.",
  "ui_theme": "grand_prix_1",
  "lobby_background": "",
  "default_player_life": 20,
  "initial_progress": 0,
  "abilities": [],
  "bosses": [],
  "hidden_boss": null
}
```

### 頂層欄位

| 欄位 | 型別 | 必填 | 說明 |
| --- | --- | --- | --- |
| `schema_version` | int | 否 | 當前示例版本為 `5`，用於預設配置遷移。 |
| `id` | string | 是 | 配置唯一 ID，同時作為狀態檔名。不能包含 Windows 非法檔名字元。 |
| `display_name` | string | 否 | 遊戲內 BossRush 卡片名稱、大廳頂欄名稱和多配置選擇名稱；為空時使用 `id`。 |
| `detail_title` | string | 否 | 大廳“詳情”按鈕開啟的本地對話方塊標題；為空時使用 `display_name`。 |
| `detail_text` | string | 否 | 詳情正文。JSON 中使用 `\n` 換行；為空時保留遊戲原本的“無詳情”提示。 |
| `ui_theme` | string | 否 | 大廳資訊面板配色，選項見下表。預設 `grand_prix_1`。 |
| `lobby_background` | string | 否 | 可選的現有大廳背景資源名，與 `ui_theme` 相互獨立。不要帶 `ui_` 字首和 `.unity3d` 字尾。 |
| `default_player_life` | int | 否 | 新挑戰的玩家初始及最大生命，必須大於 `0`，預設 `20`。 |
| `initial_progress` | int | 否 | 初始 Boss 索引，從 `0` 開始。通常保持 `0`。 |
| `abilities` | array | 否 | 可選 Buff 池，每次從符合條件的能力中隨機生成候選。 |
| `bosses` | array | 是 | 主線 Boss，至少一個。陣列順序就是挑戰順序。 |
| `hidden_boss` | object/null | 否 | 主線全通後解鎖的隱藏 Boss，欄位與普通 Boss 相同。 |

## BossRush UI 主題

反編譯原始碼中只有一個 `BossRushLobby` 佈局 prefab，伺服器響應也沒有 UI 型別欄位，因此不能
從官方資源切換成另一套面板結構。Shadowbus 的 `ui_theme` 會改變原版資訊面板的深色配色，
並把面板內所有標籤統一設為帶描邊的淺色文字；按鈕、Boss 面板和進度球的位置保持原版佈局。
每次在 Quest 選擇頁點選 BossRush 配置時都會重新讀取對應的 `bossrush.json`，因此修改
`ui_theme` 或 `lobby_background` 後不需要重啟遊戲；需要先退出當前大廳再重新選擇配置。
日誌中的 `Selected config ... ui_theme ... lobby background ...` 會顯示實際生效的值和資源名。

| `ui_theme` | 資訊面板配色 |
| --- | --- |
| `grand_prix_1` | 深青灰，預設主題。 |
| `grand_prix_2` | 深紫灰。 |
| `colosseum_1` | 深綠灰。 |
| `colosseum_2` | 深紅灰。 |
| `two_pick` | 深藍灰。 |
| `quest` | 中性灰綠。 |
| `classic` | 深炭紫。 |

背景不再由 `ui_theme` 改變。需要背景時可以單獨指定現有資源：

```json
{
  "ui_theme": "grand_prix_1",
  "lobby_background": "bg_gp_special_02"
}
```

`lobby_background` 為空時使用原版的 `bg_boss_rush`。無效或缺失的背景會記錄 `[BossRush]`
警告，並使用中性深色背景兜底。自定義背景只引用已有資源，Shadowbus 不會從圖片檔案建立
新的 Unity 資源包。

## Boss 欄位

```json
{
  "name": "First Boss",
  "enemy_class": 1,
  "enemy_chara_id": 1,
  "enemy_emblem_id": 0,
  "enemy_degree_id": 0,
  "bossrush_stage_id": 1,
  "battle3dfield_id": 1,
  "bgm_id": "",
  "enemy_life": 20,
  "recovery_point": 5,
  "enemy_skill": "(skill:draw)...",
  "enemy_skills": [],
  "enemy_skill_desc": "At the start of turn 1, draw 1 extra card.",
  "enemy_ai_id": 1,
  "player_first_turn": null,
  "player_start_pp": 0,
  "enemy_start_pp": 0,
  "player_start_field_card_ids": [],
  "enemy_start_field_card_ids": [],
  "enemy_sleeve_id": 3000011,
  "player_emotion_override": 0,
  "enemy_emotion_override": 0,
  "special_battle_id": "",
  "id_override_in_battle_log": "",
  "token_draw_effect_override": "",
  "special_token_draw_effect_override": "",
  "vs_effect_override": false,
  "class_destroy_effect_override": 0,
  "mission_parameter": {},
  "custom_deck_card_ids": [],
  "deck_csv": "",
  "style_csv": "",
  "emote_csv": "",
  "logic_level": 1,
  "use_inner_emote": true
}
```

| 欄位 | 型別 | 說明 |
| --- | --- | --- |
| `name` | string | Boss 名稱，同時作為 Boss 技能詳情標題。 |
| `enemy_class` | int | Boss 職業，見下方職業編號。 |
| `enemy_chara_id` | int | 已存在的角色/Leader ID。無效值可能導致角色資源載入失敗。 |
| `enemy_emblem_id` | long | 徽章 ID。沒有合適資料時使用 `0`。 |
| `enemy_degree_id` | long | 稱號 ID。沒有合適資料時使用 `0`。 |
| `bossrush_stage_id` | int | BossRush/Quest 階段 ID。小於等於 `0` 時會歸一化為 `1`。 |
| `battle3dfield_id` | int | 3D 場地 ID。小於等於 `0` 時會歸一化為 `1`。 |
| `bgm_id` | string | 已存在的 BGM ID。空字串使用當前客戶端可用的預設行為。 |
| `enemy_life` | int | Boss 最大生命，小於等於 `0` 時使用 `20`。 |
| `recovery_point` | int | 擊敗該 Boss 後恢復的玩家生命，不會超過最大生命。 |
| `enemy_skill` | string | 敵方永久特殊技能，必須是客戶端現有技能 DSL。相容舊配置；多個技能可用逗號拼接。 |
| `enemy_skills` | string[] | 額外敵方技能陣列。外掛按順序與 `enemy_skill` 合併後交給原版解析器，適合把多個長 DSL 分開書寫。 |
| `enemy_skill_desc` | string | Boss 技能詳情介面顯示的說明，僅用於展示。 |
| `enemy_ai_id` | int | `quest_ai_setting.csv` 中的官方 Quest AI ID。無效時回退到首個可用官方 AI。 |
| `player_first_turn` | bool/null | `true` 強制玩家先手，`false` 強制敵方先手，`null` 保留隨機先後手。 |
| `player_start_pp` | int | 玩家初始 PP，限制為 `0..10`。 |
| `enemy_start_pp` | int | 敵方初始 PP，限制為 `0..10`。 |
| `player_start_field_card_ids` | int[] | 戰鬥開始時直接放入玩家場上的卡牌 ID，按順序處理，最多五張。 |
| `enemy_start_field_card_ids` | int[] | 戰鬥開始時直接放入敵方場上的卡牌 ID，按順序處理，最多五張。 |
| `enemy_sleeve_id` | long | 敵方卡背 ID，預設 `3000011`；必須存在於本地 Sleeve Master 和資源中。 |
| `player_emotion_override` | int | 玩家表情/語音資料覆蓋 ID。`0` 表示使用玩家 Leader 預設資料。 |
| `enemy_emotion_override` | int | 敵方表情/語音資料覆蓋 ID。`0` 表示使用 `enemy_chara_id` 預設資料。 |
| `special_battle_id` | string | 劇情特殊戰鬥標識。當前客戶端只有少數硬編碼值有額外行為，例如 `"42"`。通常留空。 |
| `id_override_in_battle_log` | string | 卡牌顯示/戰鬥日誌 ID 替換，格式為 `原ID=目標ID`，多組用英文逗號分隔。 |
| `token_draw_effect_override` | string | Token 變身/抽取特效對映，格式為 `卡牌ID=特效路徑`，多組用英文逗號分隔。 |
| `special_token_draw_effect_override` | string | `special_token_draw` 的特效對映，格式同上。 |
| `vs_effect_override` | bool | `true` 時使用客戶端第二套開戰 VS 特效和音效。 |
| `class_destroy_effect_override` | int | 敵方主戰者破壞特效：`0` 預設、`1` 劇情樣式 1、`2` 劇情樣式 2。 |
| `mission_parameter` | object | 提供給現有 `mission_info` 技能過濾器的鍵值表；值使用字串。 |
| `custom_deck_card_ids` | int[] | 敵方實際牌組。非空時優先於 `deck_csv` 和官方 AI 牌組。建議正好 40 張。 |
| `deck_csv` | string | 配置包目錄下的本地 AI Deck CSV 相對路徑，也可以是絕對路徑。 |
| `style_csv` | string | 本地 AI Style CSV 路徑。 |
| `emote_csv` | string | 本地 AI Emote CSV 路徑。 |
| `logic_level` | int | 現有 AI 邏輯等級：`0` 弱、`1` 中、`2` 強；同時作用於官方 AI 和自定義牌組。 |
| `use_inner_emote` | bool | 是否使用 AI 內建表情邏輯；同時作用於官方 AI 和自定義牌組。 |

職業編號：

| ID | 職業 |
| --- | --- |
| `1` | Forestcraft / ELF |
| `2` | Swordcraft / ROYAL |
| `3` | Runecraft / WITCH |
| `4` | Dragoncraft / DRAGON |
| `5` | Shadowcraft / NECRO |
| `6` | Bloodcraft / VAMPIRE |
| `7` | Havencraft / BISHOP |
| `8` | Portalcraft / NEMESIS |

### `enemy_chara_id` 對應表

原始碼中明確固定的角色 ID 如下。`enemy_class` 應與角色所屬職業一致：

| `enemy_chara_id` | 角色 | `enemy_class` |
| --- | --- | --- |
| `1` | Arisa / 亞里莎 | `1` Forestcraft |
| `2` | Erika / 艾莉卡 | `2` Swordcraft |
| `3` | Isabelle / 伊莎貝爾 | `3` Runecraft |
| `4` | Rowen / 羅文 | `4` Dragoncraft |
| `5` | Luna / 露娜 | `5` Shadowcraft |
| `6` | Urias / 尤里亞斯 | `6` Bloodcraft |
| `7` | Eris / 伊莉絲 | `7` Havencraft |
| `8` | Yuwan / 伊昂 | `8` Portalcraft |
| `500002` | Utsuroi Erika / 劇情艾莉卡 | 以匯出表為準 |
| `500008` | Losaria / 羅莎麗亞 | 以匯出表為準 |
| `500010` | Utsuroi 1 / 劇情角色 | 以匯出表為準 |

完整 Leader、皮膚和劇情角色表不硬編碼在原始碼中，而是來自執行時
`Data.Master.ClassCharacterList`。Master 載入完成後，外掛會自動生成：

```text
Mods/BossRush/Reference/enemy_chara_ids.csv
```

列包括 `enemy_chara_id`、本地化角色名、職業、`skin_id`、資源路徑、是否可用和是否為
3D Leader。製作配置時應以該檔案為完整對應表，因為不同本地資源備份擁有的劇情角色和
聯動皮膚可能不同。

`custom_deck_card_ids` 中的卡牌會逐張透過當前 `CardMaster` 校驗。全部無效或列表為空時，
外掛回退到 `enemy_ai_id` 對應的官方牌組。自定義牌組應與 `enemy_class` 匹配；外掛不會
自動修正跨職業牌組。

### 先後手、初始 PP 與開局場面

這些設定屬於每個 Boss，而不是整個配置包，因此不同關卡可以使用不同規則：

```json
{
  "player_first_turn": false,
  "player_start_pp": 0,
  "enemy_start_pp": 2,
  "player_start_field_card_ids": [100011020],
  "enemy_start_field_card_ids": [100411010, 100411010]
}
```

開局場面透過客戶端已有的特殊戰鬥機制實現。外掛為每張有效卡牌生成一次性技能：

```text
(skill:summon_token)(timing:when_battle_start)...
```

該技能在正式回合開始前執行，所以卡牌不會消耗 PP、不會從牌組抽取，也不會視為正常
“使用”卡牌。隨從的入場曲通常不會觸發，但召喚/進入場上相關能力可能觸發，具體取決於
原卡技能實現。建議使用已在劇情特殊戰鬥中驗證過的隨從或護符。

- 卡牌必須存在於當前 `CardMaster`，無效 ID 會被忽略並寫入日誌。
- 每一方最多五張，超過部分會被截斷。
- 場地空間不足時，後續召喚可能失敗或由遊戲規則處理。
- 法術通常不能作為持續在場卡牌使用，不建議放入開局場面陣列。
- 玩家開局卡牌會顯示為本場附加特殊能力，這是原版 BossRush 技能對映所需。

### 劇情特殊戰鬥擴充套件欄位

這些欄位來自 `DataMgr.SetSpecialBattleSetting` 和 `BossRushBattleData`，不會增加新技能
語義，只是將劇情戰鬥已有引數注入 BossRush：

```json
{
  "enemy_sleeve_id": 3000011,
  "player_emotion_override": 0,
  "enemy_emotion_override": 0,
  "special_battle_id": "",
  "id_override_in_battle_log": "100011010=100011020",
  "token_draw_effect_override": "100011020=cmn_token_draw_1",
  "special_token_draw_effect_override": "",
  "vs_effect_override": true,
  "class_destroy_effect_override": 1,
  "mission_parameter": {
    "custom_counter": "{me.main_place.class.turn}"
  }
}
```

- Token 特效值還可以使用 `特效路徑:等待秒數`；只有本地已存在的特效路徑才可用。
- `id_override_in_battle_log` 的解析器還會自動對映緊鄰的進化後 ID。
- `special_battle_id="42"` 會觸發客戶端專門為某場劇情戰鬥硬編碼的生命下限顯示/特效；
  不應把未知數字當成通用模式。
- 原劇情引數中的 `banish_effect_override` 只在 `BattleType.Story` 下讀取，因此沒有作為
  BossRush 配置項提供。
- `skip_result` 會破壞 BossRush 自己的結算和進度流程，因此有意不開放。
- 特效、卡背和表情覆蓋都依賴本地資源，配置錯誤時優先恢復為空值或預設值排錯。

## Buff 欄位

```json
{
  "ability_id": 117031020,
  "is_foil": false,
  "skill": "(skill:draw)(timing:self_turn_start)(condition:{me.inplay.class.turn}=1)(target:character=me&target=deck&card_type=all&random_count=1)(option:none)(preprocess:remove_after_action=(count=1))",
  "special_ability_desc": "Increase maximum life by 5 and draw 1 extra card on turn 1.",
  "max_life_change": 5,
  "life_change": 5
}
```

| 欄位 | 型別 | 說明 |
| --- | --- | --- |
| `ability_id` | int | 用於顯示 Buff 卡面的現有卡牌 ID，必須存在於 `CardMaster`。 |
| `is_foil` | bool | 是否用閃卡形式顯示。 |
| `skill` | string | 玩家獲得的特殊技能 DSL。空字串表示只有生命變化。 |
| `special_ability_desc` | string | 能力詳情介面顯示的說明，僅用於展示。 |
| `max_life_change` | int | 選擇後改變最大生命。原版客戶端未提供生命變化引數時由外掛應用。 |
| `life_change` | int | 選擇後恢復或扣除當前生命，結果限制在 `0..max_life`。 |

能力選擇規則：

1. 第一個主線 Boss 前需要選擇第一次 Buff。
2. 每擊敗一個 Boss，下一戰前需要再選擇一個 Buff。
3. 每次從尚未獲得的有效能力中隨機抽取最多三個，候選會寫入狀態檔案，重新開啟大廳不會重抽。
4. 只要還有未獲得能力，候選中就不會出現已獲得能力；未獲得能力不足三個時，介面只顯示剩餘數量。
5. 所有有效能力至少取得一次後，才會從完整能力池隨機抽取，允許重複取得併疊加技能/生命變化。
6. 已選擇能力會在後續戰鬥中累積生效；重複取得同一能力會在列表中保留多份。
7. 主線結束後，隱藏 Boss 使用主線中已經取得的全部能力。

`skill` 與 `enemy_skill` 都直接傳給遊戲現有的 `SetSpecialBattleSetting`，不會進行二次
解釋或自動糾錯。建議先複製本地資料中已經出現過的完整技能字串，只修改已知安全的
數值。語法錯誤可能在進入戰鬥後才暴露。

多個敵方技能建議使用陣列，功能上與逗號拼接完全相同，不會建立新的技能型別：

```json
{
  "enemy_skill": "",
  "enemy_skills": [
    "(skill:draw)(timing:self_turn_start)...",
    "(skill:possess_ep_modifier)(timing:self_turn_start)..."
  ],
  "enemy_skill_desc": "Draw an extra card and recover EP under the configured conditions."
}
```

原版 BossRush 只提供一個敵方技能詳情面板，所以 `enemy_skills` 中的所有技能共用一個
`enemy_skill_desc`。陣列順序只決定附加順序，不會改變技能 DSL 自己的觸發優先順序規則。

## 反編譯欄位審查與邊界

以下結論來自客戶端現有的 `BossRushLobbyData`、`BossRushLobbyBossData`、
`BossRushBattleData`、`BossRushStartTask`、`BossRushHiddenBattleStartTask`、
`DataMgr.SetSpecialBattleSetting` 和 `SingleBattleMgr`：

- 原版 Boss 條目直接讀取的欄位已經全部開放：名稱、職業、角色、徽章、稱號、AI、階段、
  場地、BGM、生命、技能、技能說明和勝利恢復生命。
- `player_first_turn`、雙方初始 PP、雙方附加技能、雙方生命、卡牌日誌替換、Token 特效、
  VS 特效和主戰者破壞特效來自同一個特殊戰鬥設定物件，可在 BossRush 戰鬥型別下讀取。
- `player_emotion_override`、`enemy_emotion_override`、敵方卡背以及 AI 的邏輯等級和內建表情
  也有明確的 BossRush 讀取路徑，因此作為配置項開放。
- `BossRushBattleData.MaxBattleCount` 和 `CurrentWinCount` 必須由 Boss 陣列長度及本地進度推導，
  不能作為獨立配置，否則結算、能力槽數量和大廳進度球會互相矛盾。
- 玩家當前生命、最大生命和已選能力屬於整輪挑戰狀態。按 Boss 單獨覆蓋會破壞“生命跨關繼承”，
  因此只透過 `default_player_life`、Buff 生命變化及 `recovery_point` 管理。
- 原版 `banish_effect_override` 在 `DestroyVfx.CreateBanishFileNamePair` 中明確限制為
  `BattleType.Story`，BossRush 設定該值也不會生效。
- `skip_result` 寫入的是劇情特殊結算列舉，會跳過或替換死亡/結果流程，不相容 BossRush 的
  勝負上報、進度儲存和隱藏 Boss 解鎖，因此不開放。
- Quest AI 的裸 `deck_id`、`style_id`、`emote_id` 依賴進入戰鬥前的非同步 `LoadAICsv` 預載入。
  BossRush 原流程只預載入 `enemy_ai_id` 對應的一組 ID；直接替換 ID 可能引用未載入資源。
  因此牌組用 `custom_deck_card_ids` / `deck_csv`，行為和表情用本地 `style_csv` / `emote_csv`
  覆蓋，不提供不安全的裸 ID 配置。
- `difficulty` 在這條單機 AI 路徑中只被儲存到恢復資料；實際強弱由 `logic_level` 對映，故不
  單獨暴露一個看似有效但不改變 AI 決策的欄位。
- 客戶端沒有“固定原始牌序”或“指定起手牌”的特殊戰鬥引數。實現它們需要侵入式修改洗牌和
  Mulligan 流程，超出當前複用現有語義的範圍。開局場面繼續使用已支援的
  `player_start_field_card_ids` / `enemy_start_field_card_ids`。
- 獎勵等級、獎勵列表和公告 ID 雖然存在於大廳響應，但本地模式按設計返回合法空獎勵，不修改
  本地道具；詳情文字由 `detail_title` / `detail_text` 提供，因此這些服務端運營欄位不開放。

## AI 資料優先順序

敵方牌組按以下順序選擇：

1. 非空且存在有效卡牌的 `custom_deck_card_ids`。
2. `deck_csv` 載入出的本地 AI Deck。
3. `enemy_ai_id` 對應的官方 Quest AI 牌組。

Style 和 Emote CSV 不改變牌組，只替換官方 AI 設定引用的行為/表情資料。路徑相對於
當前配置包目錄，例如：

```json
{
  "deck_csv": "ai/deck/boss_01.csv",
  "style_csv": "ai/style/boss_01.csv",
  "emote_csv": "ai/emote/boss_01.csv"
}
```

啟動並完成 Master 載入後，外掛會把客戶端可讀取的文字 AI Master 以及完整角色對應表匯出到
`Mods/BossRush/Reference`。這些參考檔案不包含 Boss 生命、場地、技能和關卡順序；
原版的這些欄位由伺服器下發，關服後只能根據本地欄位自行配置。

## 三關示例

下面示例使用官方 AI 牌組。若目標環境的 AI ID `1` 不可用，外掛會記錄日誌並回退到
第一個可用 Quest AI。實際製作時建議參考自動生成的 `default/bossrush.json`，其中
包含四套完全本地化的 40 張敵方牌組。

```json
{
  "schema_version": 5,
  "id": "three_boss_sample",
  "display_name": "Three Boss Trial",
  "detail_title": "Three Boss Trial",
  "detail_text": "Use one deck to defeat all bosses.\nChoose a new ability before every battle.",
  "ui_theme": "grand_prix_2",
  "lobby_background": "",
  "default_player_life": 20,
  "initial_progress": 0,
  "abilities": [
    {
      "ability_id": 117031020,
      "is_foil": false,
      "skill": "",
      "special_ability_desc": "Maximum life +5 and recover 5 life.",
      "max_life_change": 5,
      "life_change": 5
    },
    {
      "ability_id": 100011020,
      "is_foil": false,
      "skill": "(skill:draw)(timing:self_turn_start)(condition:{me.inplay.class.turn}=1)(target:character=me&target=deck&card_type=all&random_count=1)(option:none)(preprocess:remove_after_action=(count=1))",
      "special_ability_desc": "Draw 1 extra card on turn 1.",
      "max_life_change": 0,
      "life_change": 0
    },
    {
      "ability_id": 100011030,
      "is_foil": false,
      "skill": "(skill:possess_ep_modifier)(timing:self_turn_start)(condition:{me.usable_ep}<=0&&evolvable_turn=true)(target:character=me&target=inplay&card_type=class)(option:add_ep=1)(preprocess:remove_after_action=(count=1))(effect_path:btl_ep_cure_1)(se_path:se_btl_ep_cure_1)(effect_move_type:DIRECT_EPPANEL_SELF)(engine_type:SHURIKEN)(effect_time:0.5)(effect_target_type:single)",
      "special_ability_desc": "Recover 1 EP once when depleted.",
      "max_life_change": 0,
      "life_change": 0
    }
  ],
  "bosses": [
    {
      "name": "First Boss",
      "enemy_class": 1,
      "enemy_chara_id": 1,
      "enemy_emblem_id": 0,
      "enemy_degree_id": 0,
      "bossrush_stage_id": 1,
      "battle3dfield_id": 1,
      "bgm_id": "",
      "enemy_life": 20,
      "recovery_point": 5,
      "enemy_skill": "",
      "enemy_skill_desc": "No special skill.",
      "enemy_ai_id": 1,
      "custom_deck_card_ids": [],
      "deck_csv": "",
      "style_csv": "",
      "emote_csv": "",
      "logic_level": 1,
      "use_inner_emote": true
    },
    {
      "name": "Second Boss",
      "enemy_class": 4,
      "enemy_chara_id": 4,
      "enemy_emblem_id": 0,
      "enemy_degree_id": 0,
      "bossrush_stage_id": 1,
      "battle3dfield_id": 1,
      "bgm_id": "",
      "enemy_life": 25,
      "recovery_point": 5,
      "enemy_skill": "(skill:draw)(timing:self_turn_start)(condition:{me.inplay.class.turn}=1)(target:character=me&target=deck&card_type=all&random_count=1)(option:none)(preprocess:remove_after_action=(count=1))",
      "enemy_skill_desc": "Draw 1 extra card on turn 1.",
      "enemy_ai_id": 1,
      "custom_deck_card_ids": [],
      "deck_csv": "",
      "style_csv": "",
      "emote_csv": "",
      "logic_level": 2,
      "use_inner_emote": true
    },
    {
      "name": "Final Boss",
      "enemy_class": 8,
      "enemy_chara_id": 8,
      "enemy_emblem_id": 0,
      "enemy_degree_id": 0,
      "bossrush_stage_id": 1,
      "battle3dfield_id": 1,
      "bgm_id": "",
      "enemy_life": 30,
      "recovery_point": 0,
      "enemy_skill": "(skill:draw)(timing:self_turn_start)(condition:{me.inplay.class.turn}=1)(target:character=me&target=deck&card_type=all&random_count=2)(option:none)(preprocess:remove_after_action=(count=1))",
      "enemy_skill_desc": "Draw 2 extra cards on turn 1.",
      "enemy_ai_id": 1,
      "custom_deck_card_ids": [],
      "deck_csv": "",
      "style_csv": "",
      "emote_csv": "",
      "logic_level": 2,
      "use_inner_emote": true
    }
  ],
  "hidden_boss": null
}
```

## 狀態、失敗與棄權

狀態儲存在 `Mods/BossRush/State/<id>.json`，透過臨時檔案替換寫入，減少遊戲意外
中斷造成的損壞。狀態包括進度、玩家牌組、生命、已選能力、總回合數、完成狀態、
隱藏 Boss 狀態和最佳記錄。

- 戰鬥失敗後使用原版失敗流程；當前配置狀態仍由本地檔案管理。
- 點選“棄權/結束”會結束整輪挑戰，清除進度、生命強化、已選能力、完成狀態、
  隱藏 Boss 狀態和已註冊 BossRush 牌組。
- 棄權返回選擇介面後，同一配置會顯示“重新開始”，再次進入必須重新選擇玩家牌組。
- 棄權不會刪除最佳回合記錄。
- 不建議在遊戲執行時手工修改對應的狀態檔案。

若只想手工重置某個配置，可以在遊戲關閉後刪除對應的
`Mods/BossRush/State/<id>.json`；下次進入時會按配置重新建立。

## 預設配置

首次執行且不存在 `default/bossrush.json` 時，外掛會生成一個可玩的預設包：

- 三個主線 Boss 和一個隱藏 Boss。
- 每名 Boss 使用內建基礎卡組成的 40 張實際牌組。
- 三個主戰前各選擇一次 Buff。
- 每次隨機顯示最多三個未獲得 Buff，全部取得後才允許重複。
- Boss 生命和技能逐關增強。
- 前兩關勝利後恢復部分生命。
- 第一關固定玩家先手，第二關固定敵方先手，最終 Boss 額外擁有 1 初始 PP。

舊版本自動生成且未修改的單關 `Training Boss` 配置會自動升級。升級時重置舊挑戰
進度，但保留玩家牌組記錄和最佳回合記錄。無法確定為自動生成的使用者配置不會被覆蓋。

## 校驗與排錯

常見日誌字首為 `[BossRush]`。

- 配置不出現：確認 `bossrush.json` 位於 `BossRush` 的直接子目錄，且 `id` 非空。
- 配置被跳過：檢查是否有重複 `id`，或 JSON 是否有尾逗號/缺失引號。
- Buff 不出現：確認 `ability_id` 存在於當前 `CardMaster`，並且仍有未選擇能力。
- 敵方使用錯誤牌組：檢查 `custom_deck_card_ids` 是否全部無效，以及本地 CSV 路徑是否正確。
- AI CSV 無效：外掛會記錄警告並回退官方 AI；檢查 `Reference` 中對應 CSV 的列結構。
- 角色或場地空白：換用已經在普通單人/練習模式中確認存在的 ID。
- 進入戰鬥時報技能錯誤：恢復到已知可用的完整技能 DSL，不要自行創造 `skill`、
  `timing`、`target` 或 `option` 名稱。
- 棄權後仍顯示舊按鈕：確認已經替換為最新 `Shadowbus.dll`，並重新進入 Quest 選擇頁。

獎勵響應固定為空，不會增加或扣除本地道具。
