# Shadowbus 自定義技能配置指南

本文說明 Shadowbus 新增的技能能力及其配置方法。當前擴充套件包括：

- 自定義時點：`when_activate`
- 自定義技能：`skill_geminize`
- 自定義技能：`skill_acquire_skills`
- 自定義技能：`skill_mirror`

這些內容寫在 `Mods/CardMaster/` 下的卡牌補丁中。`.example` 檔案僅作為示例，不會被載入；需要使用時請另存為 `.json`。

## 1. 技能欄位

一條技能由以下 6 個並行欄位組成：

| 欄位 | 作用 |
| --- | --- |
| `Skill` | 技能型別，例如 `draw`、`skill_geminize` |
| `SkillTiming` | 發動時點，例如 `when_play`、`when_activate` |
| `SkillCondition` | 發動條件 |
| `SkillTarget` | 作用目標和選擇方式 |
| `SkillOption` | 技能自身的選項 |
| `SkillPreprocess` | 技能發動前的處理，例如 PP 消費 |

每個欄位都以逗號分隔多條技能，各欄位中相同位置的內容屬於同一條技能。使用 `stringAppendFields` 增加一條技能時，6 個欄位必須同時追加，並保持索引一致：

```json
"stringAppendFields": {
  "Skill": ",skill_geminize",
  "SkillTiming": ",when_activate",
  "SkillCondition": ",character=me",
  "SkillTarget": ",character=both&target=inplay&card_type=unit&select_count=1",
  "SkillOption": ",none",
  "SkillPreprocess": ",none"
}
```

這裡開頭的逗號用於把新條目接在原卡牌資料之後。某個欄位不需要引數時寫 `none`，不要省略該位置。

常用的原生條件和目標引數如下：

| 引數 | 含義 |
| --- | --- |
| `character=me` | 技能擁有者一方 |
| `character=op` | 技能擁有者的對方 |
| `character=both` | 雙方 |
| `target=self` | 技能擁有者自身 |
| `target=inplay` | 場上的卡牌 |
| `target=deck` | 牌堆 |
| `target=last_target` | 上一步選中的目標 |
| `card_type=unit` | 僅隨從 |
| `card_type=all` | 所有卡牌型別 |
| `select_count=1` | 由玩家選擇 1 個目標 |
| `random_count=1` | 隨機選擇 1 個目標 |
| `is_inplay=true` | 要求卡牌位於場上 |

這些是遊戲原生技能系統的引數，可以和自定義技能組合使用。

## 2. `when_activate`

`when_activate` 是自定義發動時點，不是技能型別。把它寫入任意技能的 `SkillTiming` 後，己方回合點選場上卡牌，可以透過詳情面板中的“啟動”按鈕主動發動該技能。

可發動的卡牌必須位於己方場上且不是主戰者。戰鬥結束、操作被鎖定、觀戰或回放狀態下不能發動。技能自身的 `SkillCondition` 和目標合法性仍會正常檢查。

### PP 消費

在該技能對應的 `SkillPreprocess` 中使用：

```text
use_pp=N
```

`N` 是非負整數。例如 `use_pp=1` 表示發動時消費 1 PP。使用 `none` 時不消費 PP。當前 PP 不足時，啟動按鈕不可用。

如果同一張卡有多條當前可以發動的 `when_activate` 技能，點選一次會結算這些技能，PP 消費也會合計。選擇目標、抉擇和葬送等原生選擇流程可以繼續使用。

### 示例：消費 1 PP 抽 1 張牌

```json
"stringAppendFields": {
  "Skill": ",draw",
  "SkillTiming": ",when_activate",
  "SkillCondition": ",character=me",
  "SkillTarget": ",character=me&target=deck&card_type=all&random_count=1",
  "SkillOption": ",none",
  "SkillPreprocess": ",use_pp=1"
}
```

完整示例：[when_activate.example](../Mods/CardMaster/when_activate.example)

## 3. `skill_geminize`

讓技能擁有者變為目標隨從的複製體。

會複製：

- 目標當前的攻擊力和生命值。
- 卡牌名稱、型別/種族和能力文字。
- 普通形態與進化形態的技能。
- 普通描述和進化描述。

同時會清除技能擁有者原有的其他技能、Buff 和數值修正，但保留自身的 `skill_geminize`。結算後會重新註冊常駐能力，並顯示覆制來源的 Buff 標籤。

不會複製卡圖、卡牌 ID、費用、職業或目標當前的進化狀態。技能擁有者和目標都必須是隨從，死亡目標無效。若傳入多個目標，只使用第一個有效目標。

### 引數和選項

`skill_geminize` 沒有自定義 `SkillOption`，請填寫 `none`。目標透過原生 `SkillTarget` 設定：

| 目標寫法 | 含義 |
| --- | --- |
| `character=me&target=inplay&card_type=unit&select_count=1` | 選擇 1 個己方隨從 |
| `character=op&target=inplay&card_type=unit&select_count=1` | 選擇 1 個敵方隨從 |
| `character=both&target=inplay&card_type=unit&select_count=1` | 選擇雙方場上的 1 個隨從 |

### 示例

```json
"stringAppendFields": {
  "Skill": ",skill_geminize",
  "SkillTiming": ",when_activate",
  "SkillCondition": ",character=me",
  "SkillTarget": ",character=both&target=inplay&card_type=unit&select_count=1",
  "SkillOption": ",none",
  "SkillPreprocess": ",none"
}
```

完整示例：[skill_geminize.example](../Mods/CardMaster/skill_geminize.example)

## 4. `skill_acquire_skills`

獲得目標隨從的全部普通技能和進化技能，同時保留技能擁有者原有的技能。

該技能還會獲取目標已有的非身材 Buff 和相關能力狀態，但不會複製：

- 目標的 `skill_acquire_skills`。
- 由 `powerup` 或 `power_down` 產生的攻擊力、生命值修正，例如 `+1/+1`。
- 卡牌名稱、型別、文字和基礎身材。

結算後會重新註冊常駐能力，並顯示覆制來源的 Buff 標籤。技能擁有者和目標都必須是隨從，死亡目標無效。若傳入多個目標，只使用第一個有效目標。

### 引數和選項

`skill_acquire_skills` 沒有自定義 `SkillOption`，請填寫 `none`。目標使用與 `skill_geminize` 相同的原生 `SkillTarget` 引數，可以透過 `character=me`、`character=op` 或 `character=both` 限制陣營。

### 示例

```json
"stringAppendFields": {
  "Skill": ",skill_acquire_skills",
  "SkillTiming": ",when_activate",
  "SkillCondition": ",character=me",
  "SkillTarget": ",character=both&target=inplay&card_type=unit&select_count=1",
  "SkillOption": ",none",
  "SkillPreprocess": ",none"
}
```

完整示例：[skill_acquire_skills.example](../Mods/CardMaster/skill_acquire_skills.example)

## 5. `skill_mirror`

當擁有該技能的隨從成為符合條件的明確指定目標時，在原效果結算後，讓該效果對效果使用者一方的隨從再生效一次。

該技能是常駐能力，必須使用以下配置：

```text
SkillTiming:    when_change_inplay
SkillCondition: character=me&target=self&is_inplay=true
SkillTarget:    character=me&target=self
```

使用其他時點時，Mirror 不會註冊為有效的場上常駐能力。有效時，隨從身上會顯示紫色常駐特效。

### `SkillOption`

多個選項使用 `&` 連線，例如：

```text
all=false&include_self=true&ability=true
```

| 選項 | 預設值 | 含義 |
| --- | --- | --- |
| `all` | `false` | `false` 時對使用者的 1 個隨機存活隨從追加效果；`true` 時對使用者的所有存活隨從追加效果 |
| `include_self` | `true` | `true` 時允許原 Mirror 隨從進入追加目標池；`false` 時排除它 |
| `ability` | `false` | `false` 時僅響應法術；`true` 時也響應隨從、護符等來源的明確單體指定能力 |

布林值建議使用 `true` 或 `false`，也支援 `1` 或 `0`。

`include_self` 只在 Mirror 隨從屬於效果使用者一方時有實際影響。例如己方能力指定己方 Mirror 隨從時，可以用它決定追加效果是否還能再次命中該隨從。

### 不會觸發的情況

- 隨機選中的目標。
- 群體效果或同時包含非明確目標的混合範圍效果。
- Mirror 隨從已離場或已死亡。
- 未開啟 `ability` 時，由非法術卡牌產生的能力。
- `none`、選擇、抉擇、迴圈、呼叫其他技能和 `skill_mirror` 本身等流程控制技能。

Mirror 重複的是命中該隨從的具體技能效果，不是重新打出整張卡。具有多條技能的卡牌會按每條符合條件的技能分別判斷。追加效果直接執行，不會再次觸發 Mirror，因此不會無限遞迴。

### 示例

```json
"stringAppendFields": {
  "Skill": ",skill_mirror",
  "SkillTiming": ",when_change_inplay",
  "SkillCondition": ",character=me&target=self&is_inplay=true",
  "SkillTarget": ",character=me&target=self",
  "SkillOption": ",all=false&include_self=true&ability=true",
  "SkillPreprocess": ",none"
}
```

完整示例：[skill_mirror.example](../Mods/CardMaster/skill_mirror.example)

## 6. 載入與測試

1. 在 `Mods/CardMaster/` 中建立或修改 `.json` 配置。
2. 進入遊戲的卡組列表，使 CardMaster 配置熱過載。
3. 新開始一場對戰進行測試。

熱過載不會修改進行中對戰裡已經例項化的卡牌。若只保留 `.example` 字尾，配置不會被載入。
