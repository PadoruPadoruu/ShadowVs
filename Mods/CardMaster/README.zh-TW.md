# CardMaster ID 設計指南

這份文件說明 CardMaster 中各類 ID 的含義，以及製作 `newCard` 時如何選擇 ID。

## 一、先區分三種 ID

一張卡通常同時有三層身份：

```text
CardId           = CardMaster 字典中的一條具體記錄
BaseCardId       = 普通版和閃卡版共同代表的邏輯卡牌
ResourceCardId   = 卡圖、材質和資原始檔使用的資源鍵
```

因此，`CardId`、`BaseCardId` 和 `ResourceCardId` 不應該預設認為是同一個數字。

## 二、欄位說明

| 欄位 | 作用 | 製作新卡時的建議 |
| --- | --- | --- |
| `cardId` | 這條 `CardParameter` 在 CardMaster 字典中的唯一鍵。遊戲透過它取卡牌記錄。 | 必須全域性未佔用；普通版和閃卡版使用不同的 `cardId`。 |
| `templateCardId` | Shadowbus 補丁使用的模板 ID。`newCard=true` 時，程式先克隆這張卡，再應用補丁。 | 選擇型別、技能結構和資源格式接近的官方卡；它不是新卡最終 ID。 |
| `BaseCardId` | 卡牌的邏輯基礎身份。許多“同名卡/同基礎卡/進化前後/複製和再生”判斷會使用它。 | 普通版和閃卡版通常都填寫普通版的 `cardId`。不要把它隨意改成資源 ID。 |
| `NormalCardId` | 指向普通版本的 `CardParameter` 記錄。 | 普通版和閃卡版都指向普通版 `cardId`。 |
| `FoilCardId` | 指向閃卡版本的 `CardParameter` 記錄。遊戲轉換閃卡、閃卡抽取和部分複製邏輯都會讀取它。 | 如果有獨立閃卡，必須指向真實存在的閃卡 `cardId`；不能只填寫一個不存在的數字。 |
| `ResourceCardId` | 卡牌材質、卡圖和戰鬥資源的查詢鍵。它可以與 `cardId` 不同。 | 普通版和閃卡版共用卡圖時可相同；需要不同卡圖時分別填寫兩個資源 ID。 |
| `IsFoil` | 當前這條記錄是否是閃卡。它決定閃卡標記以及 `VariantCardShader` 的使用。 | 普通記錄為 `false`，閃卡記錄為 `true`。它不會自動建立另一條卡牌記錄。 |
| `CardHashId` | 官方卡組碼/二維碼等外部編碼使用的字串鍵。 | 不要複製官方卡的值；應使用獨立字串。當前執行時新增卡不會自動加入原版 hash 索引，二維碼支援仍有限制。 |
| `CardSetId` | 卡包、輪換和部分卡牌資格判斷使用的集合 ID。 | 按需要設定；它不是卡牌唯一身份。 |
| `TwoPickFoilCardId` | 雙選等特殊系統使用的閃卡替代 ID。 | 普通 DIY 卡一般不需要設定。 |

### 為閃卡指定原版動態效果

`foilEffectCardId` 是 Shadowbus 補丁欄位，不是 `CardParameter` 的 `intFields` 屬性。它讓目標閃卡複用另一張**原版已有卡**的閃卡材質引數與動態效果，同時仍顯示目標自己的卡圖。

```json
{
  "newCard": true,
  "cardId": 999991001,
  "templateCardId": 100011011,
  "foilEffectCardId": 100011010,
  "boolFields": {
    "IsFoil": true
  },
  "intFields": {
    "BaseCardId": 999991000,
    "NormalCardId": 999991000,
    "FoilCardId": 999991001,
    "ResourceCardId": 999991001
  }
}
```

- 來源可以填寫其普通版或閃卡版 `CardId`；執行時會自動解析該卡的真實閃卡版本。
- 只有最終 `IsFoil=true` 的記錄會使用該欄位；普通版不會顯示動態閃卡效果。
- 普通狀態複用來源的普通閃卡材質，進化狀態複用同一來源的進化閃卡材質；目標卡仍讀取 `<ResourceCardId>.png` 和 `<ResourceCardId>_evo.png`。
- 來源與目標必須同為隨從，或同為法術/護符；不能引用自制卡，也不會自動下載缺少的原版資源包。
- 這個示例把閃卡的 `ResourceCardId` 單獨設為 `999991001`；如果同時製作普通版，普通版必須使用另一個資源 ID，才能保證動態效果只出現在閃卡記錄上。若只製作一條獨立閃卡記錄，可讓它的 `NormalCardId` 繼續指向自身。
- 若多個不同效果來源繫結到同一個 `ResourceCardId`，外掛會禁用該資源 ID 的效果覆蓋並輸出警告。需要不同效果時，為各閃卡使用不同的資源 ID。

### 為卡牌指定本地語音

`voiceFiles` 是 Shadowbus 的 CardMaster 補丁欄位。音訊檔案放在遊戲目錄的 `Mods/CardVoices/` 下，配置中填寫相對於該目錄的路徑：

```json
{
  "newCard": true,
  "cardId": 999991010,
  "templateCardId": 100011010,
  "voiceFiles": {
    "play": "my_card/play.mp3",
    "evolve": "my_card/evolve.wav",
    "attack": "my_card/attack.ogg",
    "evolvedAttack": "my_card/attack_evolved.ogg",
    "destroy": "my_card/destroy.mp3",
    "evolvedDestroy": "my_card/destroy_evolved.mp3",
    "skills": ["my_card/skill_1.mp3", ""],
    "evolvedSkills": ["my_card/skill_1_evolved.mp3", ""]
  }
}
```

| 欄位 | 對應語音 |
| --- | --- |
| `play` | 卡牌打出或隨從登場語音，對應 `PlayVoice`。 |
| `evolve` | 進化語音，對應 `EvoVoice`。 |
| `attack` / `evolvedAttack` | 進化前/後的攻擊語音，共同寫入 `AtkVoice` 的兩種形態。 |
| `destroy` / `evolvedDestroy` | 進化前/後的破壞語音，共同寫入 `DestroyVoice` 的兩種形態。 |
| `skills` / `evolvedSkills` | 進化前/後的技能語音列表，共同寫入 `SkillVoice`。陣列下標必須與卡牌的技能下標對齊；不需要語音的位置填寫空字串。 |

- 支援 `.wav`、`.mp3`、`.ogg`、`.aif` 和 `.aiff`；FLAC、AAC 等格式需要先轉換。
- 可以使用子目錄，但不能使用絕對路徑或 `..` 離開 `CardVoices` 目錄。
- 省略某個欄位時保留 `stringChangeFields` 修改後的值或模板卡原值；本地語音與這些保留的原版語音可以混用。把欄位寫成空字串，或把技能列表寫成空陣列，則清除對應語音。
- `voiceFiles` 在普通字串補丁之後應用，因此同一條補丁中它優先於 `stringChangeFields.PlayVoice/EvoVoice/AtkVoice/DestroyVoice/SkillVoice`。
- 修改已有卡牌時，本地語音與其他 CardMaster 欄位一樣同步應用到普通版和閃卡版。新增的普通版和閃卡版是兩條獨立記錄時，應在各自條目中配置 `voiceFiles`。
- 遊戲會在 CardMaster 熱過載後預載入音訊。卡牌詳情頁的語音試聽、戰鬥中的出場/進化/攻擊/破壞/技能觸發都會使用本地檔案，並跟隨遊戲的語音音量和靜音設定。
- 檔案不存在、格式不支援或解碼失敗時，對應語音保持靜音，並在 BepInEx 日誌中輸出一次 `[CardVoice]` 警告。

## 三、官方普通版/閃卡版關係

官方資料通常有兩條記錄。假設普通版是 `A`，閃卡版是 `B`：

```text
普通版記錄：
CardId       = A
IsFoil       = false
BaseCardId   = A
NormalCardId = A
FoilCardId   = B

閃卡記錄：
CardId       = B
IsFoil       = true
BaseCardId   = A
NormalCardId = A
FoilCardId   = B
```

`FoilCardId` 只是“指標”，不會憑空生成 `B`。`B` 必須在 CardMaster 中有對應記錄。

當前 Shadowbus 的 `newCard` 邏輯也只會新增一條記錄；沒有額外定義閃卡記錄時，不會自動生成真正的閃卡版本。未填寫 `BaseCardId/NormalCardId/FoilCardId` 時，new card 會按當前補丁邏輯使用新卡自身 ID 作為預設值。

## 四、推薦的自制卡 ID 方案

建議使用專案約定的自制卡區間：

```text
999990000 及以上
```

選擇 ID 時遵守以下規則：

1. 在所有 CardMaster 資料中搜尋，確認普通版和閃卡版都沒有衝突。
2. 普通版和閃卡版可以使用相鄰 ID，例如 `999991000` 和 `999991001`，但必須顯式填寫關係欄位，不要只依賴“末位加一”的猜測。
3. 不要使用小於 `100` 的 ID；原版會把它們識別為職業/主戰者卡。
4. 避免使用原版特殊區間，例如 `910xxxxxx`、`930xxxxxx` 以及其他已經被遊戲特殊邏輯佔用的區間。
5. 不要複用官方 `CardHashId`、`ResourceCardId` 或已存在的 CardId。

## 五、普通版 + 閃卡版示例

下面示例建立一張普通版 `999991000` 和一張閃卡版 `999991001`。兩者共用同一張卡圖，但閃卡使用閃卡 Shader：

```json
[
  {
    "newCard": true,
    "cardId": 999991000,
    "templateCardId": 100011010,
    "boolFields": {
      "IsFoil": false
    },
    "intFields": {
      "BaseCardId": 999991000,
      "NormalCardId": 999991000,
      "FoilCardId": 999991001,
      "ResourceCardId": 999991000
    },
    "localizationFields": {
      "CardName": "我的自制卡"
    }
  },
  {
    "newCard": true,
    "cardId": 999991001,
    "templateCardId": 100011011,
    "boolFields": {
      "IsFoil": true
    },
    "intFields": {
      "BaseCardId": 999991000,
      "NormalCardId": 999991000,
      "FoilCardId": 999991001,
      "ResourceCardId": 999991000
    },
    "localizationFields": {
      "CardName": "我的自制卡"
    }
  }
]
```

如果閃卡需要獨立卡圖，把第二條記錄的 `ResourceCardId` 改為另一個資源鍵，例如 `999991001`，並放置：

```text
Mods/CardImages/999991000.png
Mods/CardImages/999991000_evo.png
Mods/CardImages/999991001.png
Mods/CardImages/999991001_evo.png
```

如果沒有 `_evo.png`，進化狀態會回退使用普通卡圖。

## 六、只有普通版、不製作獨立閃卡

CardMaster 的資料結構預設每條卡都有 `FoilCardId`。如果不製作獨立閃卡，可以讓它自指，但不要把它誤認為真正的閃卡：

```json
{
  "newCard": true,
  "cardId": 999991010,
  "templateCardId": 100011010,
  "boolFields": {
    "IsFoil": false
  },
  "intFields": {
    "BaseCardId": 999991010,
    "NormalCardId": 999991010,
    "FoilCardId": 999991010,
    "ResourceCardId": 999991010
  }
}
```

這種寫法可能仍讓原版 UI 顯示“閃卡/轉換”入口，因為原版只看到 `FoilCardId` 有數值；但它不會產生獨立的閃卡 `CardParameter`，也不會因為這個欄位自動啟用閃卡 Shader。

不要把 `FoilCardId` 設為 `0`。原版會把小於 `100` 的 ID 當作職業卡處理，容易產生錯誤。

## 七、如何解析 CardId 對應的卡名

Shadowbus 會在遊戲載入 CardMaster 後匯出：

```text
Mods/CardMaster/Reference/card_names.csv
```

其中包含：

```text
card_id,card_name,clan,char_type,cost,atk,life,base_card_id,...
```

製作 Mod 時可以按 `card_id` 搜尋這個檔案確認卡名、型別和基礎 ID。例如 PowerShell：

```powershell
rg "^999991000," Mods/CardMaster/Reference/card_names.csv
```

WebEditor 也會使用內建卡表解析官方 CardId；開啟當前 CardMaster 檔案時，自制卡會按 `localizationFields.CardName` 顯示。對於剛新增的卡，先讓遊戲載入一次並重新匯出 Reference，再用匯出的 CSV 核對最終關係。

## 八、排查清單

遇到卡圖、閃卡或卡牌複製異常時，按以下順序檢查：

1. `cardId` 是否和其他卡衝突。
2. `NormalCardId` 和 `FoilCardId` 是否都指向真實存在的記錄。
3. 閃卡記錄是否真的設定了 `IsFoil=true`。
4. 普通版和閃卡版的 `BaseCardId` 是否一致。
5. `ResourceCardId` 是否與 `Mods/CardImages` 檔名一致。
6. 進化圖是否使用 `<ResourceCardId>_evo.png` 命名。
7. 是否誤把 `templateCardId` 當成了新卡的最終 `CardId`。
8. 是否複製了官方 `CardHashId`，導致外部編碼衝突。

## 九、CardId 的常見數字規則（非強制約定）

下面這些規律來自反編譯程式碼和官方 CardMaster 資料，**不是完整的官方公開規範**。遊戲真正依賴的是欄位關係和特殊判斷函式；不要因為某個數字看起來符合規律，就省略 `BaseCardId/NormalCardId/FoilCardId` 等欄位。

### 1. 末位 `0/1`：普通版和閃卡版

官方卡牌最常見的形式是：

```text
普通版：xxxxxxxx0
閃卡版：xxxxxxxx1
```

例如：

```text
100011010 -> 100011011
120341020 -> 120341021
```

WebEditor 的輔助解析也把“末位為 `1`”作為常見閃卡形式，解析為前一個 ID。不過這只是便利規則；真正可靠的判斷仍然是：

```text
IsFoil
NormalCardId
FoilCardId
```

不要因為某個 ID 末位是 `1`，就直接假設它一定是閃卡。

### 2. 前三位：通常代表卡牌家族、版本或內部來源

官方資料中可以觀察到以下常見段：

| 字首 | 常見含義 | 備註 |
| --- | --- | --- |
| `100`～`132` | 普通卡池、擴充套件包中的主體卡牌 | 通常與 `CardSetId`、卡包批次一起變化，不代表職業。 |
| `7xx` | 重印、復刻或特殊版本 | 原版 `CardParameter.IsReprintedCard` 會把 `7xxxxxxxx` 判斷為重印卡。 |
| `8xx` | 特殊卡、轉換卡、部分內部衍生卡 | 不能只憑 `8` 判斷具體型別，必須檢視原始記錄。 |
| `9xx` | Token、特殊生成卡或系統卡 | 詳情頁的 `IsTokenId` 會把 `9xxxxxxxx` 視為 Token 區域。普通自制卡不建議使用。 |

前三位更像“分配區間”而不是一個簡單的職業編號。比如 `100`、`120` 並不分別代表某個職業。

### 3. 特殊字首是遊戲邏輯判斷，不是普通卡 ID

以下字首會被原版程式碼直接識別，製作普通 DIY 卡時應避開：

| 區間 | 原版判斷 | 風險 |
| --- | --- | --- |
| `< 100` | `CardMaster.IsClass()` 判斷為職業/主戰者卡 | 普通卡會被當成職業卡。 |
| `7xxxxxxxx` | `IsReprintedCard` 為真 | 會進入重印卡相關邏輯。 |
| `9xxxxxxxx` | 詳情頁 `IsTokenId` 為真 | 可能被當作 Token，持有數量、詳情和生成邏輯不同。 |
| `910xxxxxx` | `IsEvolveChoiceCard` / `IsChoiceEvolutionCard` 為真 | 會進入選擇進化卡邏輯。 |
| `930xxxxxx` | `IsChoiceBraveCardCheck` 為真 | 會進入 Choice Brave/英雄技能卡邏輯。 |
| `800xxxxxx` 的部分範圍 | `IsMutationCardCheck()` 可能命中 | 會改變法術/隨從資源型別和材質路徑。 |

另外，原版資源載入對超過十億的資源 ID 有特殊處理。除非你明確知道自己在製作特殊資源卡，否則不要使用十位數且以 `1` 開頭的資源 ID。

### 4. 中間位和末三位沒有穩定的公開含義

官方 ID 中經常可以看到類似：

```text
100011010
101021020
120341030
```

這些數字可能體現卡包批次、卡牌序號、職業/來源分組和內部資源版本，但不同卡池、Token、重印卡和特殊卡的編碼方式並不完全一致。尤其不能把：

```text
第 4 位 = 職業
末三位 = 卡牌型別
```

當成通用公式。製作 Mod 時，應以實際的 `CardParameter` 欄位為準，而不是自行拆分數字推斷。

### 5. 推薦的非強制分配方式

為了讓自制卡一眼可識別，可以使用自己的連續區間，例如：

```text
普通卡：999991000、999991010、999991020 ...
閃卡：  999991001、999991011、999991021 ...
```

這種分配方式的好處是便於人工閱讀，但它只是 Mod 作者自己的命名約定。最終仍要顯式填寫：

```text
BaseCardId   = 普通版 CardId
NormalCardId = 普通版 CardId
FoilCardId   = 閃卡 CardId
```

並確認每個被引用的 `CardId` 都確實在 CardMaster 中存在。
