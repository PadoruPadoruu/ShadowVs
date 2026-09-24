# Shadowbus AI CSV 編寫說明

本文說明自定義練習中使用的三類 AI CSV：

- `Deck CSV`：為卡牌提供數量及 AI 評價、模擬標籤。
- `Style CSV`：調整 AI 的全域性決策傾向。
- `Emote CSV`：定義 AI 可播放的動作、語音和臺詞。

這些 CSV 描述的是原作 AI 的決策資料，不是卡牌技能指令碼。卡牌的實際效果仍由 CardMaster 和遊戲技能系統決定。

## 1. 檔案位置與基本規則

將檔案放入遊戲目錄：

```text
Mods/AIData/
|-- deck/*.csv
|-- style/*.csv
`-- emote/*.csv
```

進入“自定義練習”配置頁後選擇對應檔案。配置頁已經開啟時新增檔案，可點選“重新整理 CSV”重新掃描。某一項選擇“使用原作預設”時，該項不會載入本地 CSV。

通用規則：

1. 檔案必須保留第一行表頭。Shadowbus 載入時會刪除第一行，表頭文字本身不參與欄位匹配。
2. 建議儲存為 UTF-8 CSV。
3. 欄位中含有逗號、雙引號或換行時，必須使用標準 CSV 雙引號轉義。例如表示式 `POW ( 2 , 3 )` 應寫成 `"POW ( 2 , 3 )"`。
4. 關鍵詞區分大小寫。`All`、`ALLY`、`playBonus` 分別屬於不同語法層，不能互換大小寫。
5. 空整數會被解析為 `0`；無法解析的整數也會變為 `0`。
6. 空條件表示始終成立。非空條件的計算結果大於 `0` 時才視為成立。
7. CSV 列數不足通常會直接導致載入失敗。錯誤資訊可在 BepInEx 日誌中檢視。

## 2. Deck CSV

### 2.1 用途

Deck CSV 同時包含卡牌數量和每張卡的 AI 評價資料。當前 Shadowbus 自定義練習中，對手實際使用的卡組由 UI 中選擇的無限制卡組決定；本地 Deck CSV 主要為其中的卡牌補充 AI 資料。建議讓 `CardNum` 與所選卡組中的數量一致，併為卡組內每種卡牌各寫一行。

如果不需要精細調教，先只填寫前七列並將三項評價設為 `0`，再逐步增加標籤。

### 2.2 列格式

固定前七列後，可以追加任意組 `Tag.Type / Tag.Arg / Tag.Condition`。檔案最後必須再保留一個未使用的空列。

| 序號 | 列 | 含義 |
| --- | --- | --- |
| 1 | `CardID` | 卡牌 ID，普通寫法為遊戲中的基礎卡牌 ID。 |
| 2 | `UseCommon` | 只有精確字元 `〇` 表示啟用；其他內容和空白均表示關閉。 |
| 3 | `CardName` | 備註用卡名，不參與卡牌查詢。 |
| 4 | `CardNum` | 此卡數量；空白或非法值為 `0`。 |
| 5 | `BattleBonus` | 卡牌留在場上、交換或戰鬥時的基礎評價表示式。越大越有價值。 |
| 6 | `PlayBonus` | 打出該卡的基礎評價表示式。越大越傾向打出。 |
| 7 | `Priority` | 行動順序評價表示式。越大越傾向優先處理該卡。 |
| 8+ | `TagN.Type` | AI 模擬標籤關鍵詞，例如 `playBonus`。 |
| 9+ | `TagN.Arg` | 此標籤的引數。不同標籤的引數格式不同。 |
| 10+ | `TagN.Condition` | 此標籤生效的條件表示式。空白表示始終生效。 |
| 最後一列 | `End` | 解析器保留列，內容應留空。 |

`UseCommon=〇` 時，遊戲會先從 Ally Common AI 資料取得該卡的通用評價，再合併本行；否則從 Basic AI 資料取得通用評價。它不是“是否為中立卡”或“是否允許重複”的開關。

`CardID` 超過 9 位時，原作會把最後兩位當作卡包版本號，並根據當前 Rotation 最新卡包篩選。自定義檔案通常應使用 9 位以內的正常卡牌 ID，除非明確需要原作的版本篩選機制。

### 2.3 最小示例

沒有標籤時仍要保留最後的空列：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,End
100011010,〇,哥布林,3,0,0,0,
```

加入一個簡單的出牌加分標籤：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,End
100011010,〇,哥布林,3,0,0,0,playBonus,2,NOW_REST_PP >= 1,
```

上例表示：當模擬時當前剩餘 PP 至少為 1，打出此卡額外獲得 `2` 點 AI 評價。示例 ID 僅用於展示格式，實際檔案應換成目標卡牌的正確 ID。

### 2.4 複雜條目示例

下面的 `800000001` 到 `800000005` 都是便於閱讀的佔位卡牌 ID，使用時必須替換為 CardMaster 中真實存在的卡牌 ID。示例中的標籤只負責讓 AI **模擬並評價**真實效果，不會讓卡牌實際獲得傷害、強化、抽牌等能力；卡牌技能仍需在 CardMaster 中單獨實現。

每個示例行末的最後一個逗號都表示空的 `End` 列，不能刪除。若將這些標籤用於已有原作卡牌，還要先檢查該卡從 Basic/Common AI 繼承了哪些標籤，避免同一效果被重複模擬。

#### 示例一：根據連攜數模擬不同的目標強化

假設卡牌的真實效果是“使一個己方隨從獲得 `+2/+2`；連攜達到 10 時改為 `+4/+4`”：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,Tag2.Type,Tag2.Arg,Tag2.Condition,End
800000001,,示例：條件強化,3,0,0,0,playBuff,ALLY ; FOLLOWER ; IN_PLAY ; TARGET_SELECT ; 2 ; 2 ; PERM,RALLY_COUNT < 10,playBuff,ALLY ; FOLLOWER ; IN_PLAY ; TARGET_SELECT ; 4 ; 4 ; PERM,RALLY_COUNT > 9,
```

`playBuff` 的引數從左到右為：

```text
目標過濾條件 ; 選擇方式 ; 攻擊增量 ; 生命增量 ; TEMP/PERM
```

- `ALLY ; FOLLOWER ; IN_PLAY`：只考慮己方場上的隨從。
- `TARGET_SELECT`：使用遊戲實際選擇的目標；模擬階段沒有實際目標時，AI 會在合法候選中選擇收益較高者。
- `2 ; 2` 和 `4 ; 4`：分別模擬 `+2/+2` 與 `+4/+4`。
- `PERM`：永久強化；只持續到本回合結束的強化應使用 `TEMP`。
- 兩個 `Condition` 互斥，因此一次模擬只會執行一個強化標籤。

#### 示例二：根據死靈術是否成功切換傷害

假設真實效果是“對一個敵方隨從造成 2 點傷害；死靈術（2）發動時改為 4 點”：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,Tag2.Type,Tag2.Arg,Tag2.Condition,Tag3.Type,Tag3.Arg,Tag3.Condition,End
800000002,,示例：死靈術傷害,3,0,0,0,necromance,2 ; WHEN_PLAY,,playDamage,ENEMY ; FOLLOWER ; TARGET_SELECT ; 2 ; 1,NECROMANCE_COUNT <= 0,playDamage,ENEMY ; FOLLOWER ; TARGET_SELECT ; 4 ; 1,NECROMANCE_COUNT > 0,
```

- `necromance,2 ; WHEN_PLAY`：通知模擬器在打出時嘗試消耗 2 個墓場。
- `NECROMANCE_COUNT`：本次模擬中實際成功消耗的死靈術數量，不是當前墓場總數；當前墓場使用 `GRAVE_COUNT`。
- `playDamage` 的末尾 `2 ; 1` 或 `4 ; 1` 表示“單次傷害量；執行次數”。
- 墓場不足時 `NECROMANCE_COUNT` 為 `0`，執行 2 點傷害；成功消耗時執行 4 點傷害。

`playDamage` 的通用引數順序是：

```text
目標過濾條件 ; 選擇方式 ; 單次傷害 ; 執行次數
```

#### 示例三：破壞目標，死靈術成功時再召喚衍生物

假設真實效果是“破壞一個敵方隨從；死靈術（4）：再召喚一個 ID 為 `900511030` 的衍生物”：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,Tag2.Type,Tag2.Arg,Tag2.Condition,Tag3.Type,Tag3.Arg,Tag3.Condition,End
800000003,,示例：破壞並召喚,3,0,0,0,necromance,4 ; WHEN_PLAY,,playDestroy,ENEMY ; FOLLOWER ; TARGET_SELECT,,playToken,@900511030 ; 1,NECROMANCE_COUNT > 0,
```

- `playDestroy` 讓 AI 從虛擬場面移除實際選中的敵方隨從，從而正確評價破壞收益。
- `playDestroy` 還可以在選擇方式後追加目標數，例如 `ENEMY ; FOLLOWER ; RANDOM_SELECT ; 2` 表示隨機破壞兩個敵方隨從。
- `playToken` 中 `@900511030` 是衍生卡 ID，`1` 是召喚數量。省略選擇方式和陣營時，解析器分別使用 `ALL_SELECT` 和 `ALLY`。
- `playToken` 的條件確保只有死靈術成功時才模擬召喚。自定義衍生物應將 `@900511030` 換成自己的真實衍生卡 ID。

#### 示例四：同時模擬全體傷害並增加動態評價

假設真實效果是“對所有敵方隨從造成 1 點傷害”，並希望 AI 在第 5 回合後進一步按當前場面提高使用意願：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,Tag2.Type,Tag2.Arg,Tag2.Condition,End
800000004,,示例：全體傷害,3,0,0,0,playDamage,ENEMY ; FOLLOWER ; ALL_SELECT ; 1 ; 1,,playBonus,"2 + EVAL_ALL_DAMAGE ( ENEMY , FOLLOWER , 1 )",NOW_TURN >= 5,
```

- `ALL_SELECT` 使 `playDamage` 對所有符合 `ENEMY ; FOLLOWER` 的目標各執行一次。
- `EVAL_ALL_DAMAGE ( ENEMY , FOLLOWER , 1 )` 估算當前場面對敵方全體隨從造成 1 點傷害的收益。
- `playBonus` 在第 5 回合後額外加入固定 `2` 點和動態場面收益；它只修改評分，不修改虛擬場面。
- `playBonus` 的 `Arg` 含有逗號，因此 CSV 中必須用雙引號包住整個欄位。`playDamage` 才是負責修改虛擬場面狀態的標籤，兩者用途不同。

#### 示例五：按進化狀態模擬回合結束效果

假設場上隨從的真實效果是“自己的回合結束時，未進化則回覆自身 5 點生命，已進化則回覆 7 點”：

```csv
CardID,UseCommon,CardName,CardNum,BattleBonus,PlayBonus,Priority,Tag1.Type,Tag1.Arg,Tag1.Condition,Tag2.Type,Tag2.Arg,Tag2.Condition,End
800000005,,示例：回合結束回覆,3,0,3,0,turnEndHeal,SELF ; ALL_SELECT ; 5 ; ALLY,IS_EVOLVED == 0,turnEndHeal,SELF ; ALL_SELECT ; 7 ; ALLY,IS_EVOLVED,
```

`turnEndHeal` 的引數從左到右為：

```text
目標過濾條件 ; 選擇方式 ; 回覆量 ; ALLY/ENEMY
```

- `SELF ; ALL_SELECT`：效果只作用於標籤持有者自身。
- 最後的 `ALLY` 表示在標籤持有者一方的回合結束時觸發；這裡不是目標陣營過濾器。
- `IS_EVOLVED == 0` 與 `IS_EVOLVED` 把未進化和已進化狀態分開模擬。
- 此類常駐標籤只有在卡牌仍處於 AI 虛擬場面時才會繼續生效。

複雜條目通常由多個標籤共同描述一個真實技能。建議先確認每個標籤單獨產生的模擬結果，再新增條件分支和額外評分，避免把“模擬效果”和“評分修正”重複計算。

### 2.5 常用 Type

| Type | 含義 |
| --- | --- |
| `playBonus` | 為打出此卡增加評價。`Arg` 通常是數值表示式。 |
| `playBonusRate` | 乘算打出評價。`1` 不變，`1.5` 提高 50%。 |
| `battleBonus` | 增加該卡在場上或戰鬥中的評價。 |
| `battleBonusRate` | 乘算戰鬥評價。 |
| `priority` | 增加行動優先順序。 |
| `target` | 描述此卡效果的合法/理想目標過濾條件。 |
| `ignoreTarget` | 描述 AI 應忽略的目標。 |
| `mlgKeep` | 增加起手保留傾向。 |
| `mlgChange` | 增加起手換牌傾向。 |
| `fanfareBonus` | 為入場曲模擬結果增加評價。 |
| `evoBonus` | 為進化此卡增加評價。 |
| `attackBonus` | 為使用此卡攻擊增加評價。 |
| `playSkip*` | 滿足引數和條件時跳過某種出牌模擬。 |
| `*Damage` / `*Heal` | 告訴 AI 在對應時點模擬傷害/回覆。 |
| `*Destroy` / `*Banish` / `*Bounce` | 模擬破壞/消滅/返回手牌。 |
| `*Buff` / `*Evo` | 模擬強化或進化。 |
| `*Token` / `*Draw` | 模擬生成衍生物或抽牌。 |
| `*AttachTag` / `*RemoveTag` | 在 AI 的虛擬場面中附加/移除另一個 AI 標籤。 |

標籤名一般由“觸發時點 + 模擬動作”組合：

| 片段 | 含義 |
| --- | --- |
| `play` / `fanfare` | 打出卡牌 / 入場曲處理。 |
| `attack` / `clash` | 攻擊 / 交戰時。 |
| `afterAttack` / `afterClash` | 攻擊或交戰結算後。 |
| `summon` / `otherSummon` | 自身或其他卡被召喚時。 |
| `evo` / `otherEvo` | 自身或其他卡進化時。 |
| `turnStart` / `turnEnd` | 回合開始 / 結束。 |
| `damaged` / `otherDamaged` | 自身或其他卡受到傷害時。 |
| `lastword` / `break` | 謝幕曲相關 / 被破壞時。 |
| `buff` / `heal` / `discard` | 獲得強化 / 回覆 / 棄牌時。 |
| `otherPlay` / `otherAttack` / `otherLeave` | 其他卡被打出 / 攻擊 / 離場時。 |
| `changeInplayImmediate` | 在場狀態變化後立即重新評價常駐效果。 |
| `B` / `Bonus` | 加算評價；例如 `allyPlayB`、`enemyBattleB`。 |
| `BonusRate` | 乘算評價倍率。 |
| `DamageCut` / `DamageClip` | 減傷 / 傷害上限模擬。 |
| `RecoverPp` | 回覆 PP。 |
| `SetLeaderMaxLife` | 修改主戰者生命上限。 |
| `SubtractCountdown` | 減少倒數。 |
| `AttackableCount` | 修改可攻擊次數。 |
| `ActivateCount` | 記錄或評價能力發動次數。 |

`Arg` 沒有統一格式：`playBonus` 可直接使用一個表示式，而 `playDamage`、`fanfareSelect`、`*AttachTag` 等型別會建立各自的專用引數解析器。不要根據標籤名猜測複雜引數順序。實際製作複雜 AI 時，最可靠的流程是從 `Mods/AIData/ai_deck.json` 中找到效果相近的原作卡牌，複製其 `Type/Arg/Condition` 後再修改 ID、數值和過濾條件。

### 2.6 完整 Type 關鍵詞

以下是當前遊戲解析器接受的全部 `Tag.Type` 字串。縮寫和拼寫均按原作保留，例如 `allyPlayB`、`memBattleB`、`playoutAtkB`，不能擅自改成長名稱。

```text
accelerate, addCardToPlayoutPlayPtn, afterAttackBanish, afterAttackDraw, afterAttackEvo, afterAttackHeal, afterClashDamage, afterClashHeal
allyDiscardBonus, allyPlayB, allyPlayoutDamageBonus, attackableClass, attackActivateCount, attackAddDeck, attackAttachTag, attackAttackableCount
attackBanish, attackBonus, attackBreakAttackTwice, attackBreakDamage, attackBreakEvo, attackBreakRecoverPp, attackBuff, attackByLife
attackDamage, attackDamageClip, attackDestroy, attackDiscard, attackEvo, attackHandBuff, attackHeal, attackKiller
attackQuick, attackRemoveSkill, attackRemoveTag, attackSetStatus, attackShield, attackSubtractCountdown, attackToken, banishActivateCount
banishAttachTag, banishBonus, battleBonus, battleBonusRate, bounceBonus, bounceDamage, break, breakActivateCount
breakAddStack, breakAttachTag, breakBeforePlay, breakBuff, breakDamage, breakDestroy, breakFirst, breakHeal
breakLast, breakRecoverAttackableCount, breakRecoverPp, breakSetLeaderMaxLife, buffActivateCount, buffBonus, buffBuff, buffDamage
buffDestroy, buffDraw, buffEvo, buffHeal, buffRecoverPp, buffRush, buffShield, buffToken
burialRite, cantBeAttacked, changeInplayAttachTag, changeInplayCannotAttack, changeInplayCannotPlay, changeInplayImmediateDamageClip, changeInplayImmediateDamageCut, changeInplayImmediateDamageModifier
changeInplayImmediateIndestructible, changeInplayImmediateLifeLowerLimit, changeInplayImmediateRemoveByBanish, changeInplayImmediateRemoveByDestroy, changeInplayImmediateShield, changeInplayImmediateUntouchable, changePpTotalBuff, choiceBrave
choiceTransform, clashBanish, clashBonus, clashBuff, clashDamage, clashDamageClip, clashDestroy, clashHeal
clashKiller, clashRemoveSkill, clashRemoveTag, clashShield, clashSpellboost, clashToken, condChoice, costBonus
crystalize, damagedActivateCount, damagedBonus, damagedBuff, damagedCantUnderAttack, damagedDamage, damagedHeal, damagedToken
discardDamage, discardedBonus, discardedToken, discardHeal, earthRite, emoOnAtk, emoOnDestroy, emoOnEvo
emoOnPlay, emoOnTurnEnd, enemyBattleB, enemyBattleBonusRate, enemyEvoBonus, enemyPlayBonus, enhance, evoActivateCount
evoAddDeck, evoAddStack, evoAttachTag, evoAttackableCount, evoBanish, evoBonus, evoBounce, evoBuff
evoChangeCost, evoChoice, evoDamage, evoDamageCut, evoDestroy, evoDiscard, evoDrain, evoEvo
evoGuard, evoHandBuff, evoHandMetamorphose, evoHandPlus, evoHandSelect, evoHeal, evoKiller, evolvedAttackable
evolvedAttackableCount, evolvedSkill, evolveToOther, evoMetamorphose, evoQuick, evoReanimate, evoRecoverPp, evoRush
evoSetLeaderMaxLife, evoSetStatus, evoShield, evoSubtractCountdown, evoToken, evoTokenDraw, fanfareAddCemetery, fanfareAddDeck
fanfareAttachStyle, fanfareAttachTag, fanfareAttackableCount, fanfareBanAttack, fanfareBanish, fanfareBonus, fanfareBonusInSimulation, fanfareBounce
fanfareBuff, fanfareChangeClass, fanfareChangeCost, fanfareChangeTribe, fanfareChoice, fanfareCopyTag, fanfareDamage, fanfareDamageClip
fanfareDamageCut, fanfareDestroy, fanfareDiscard, fanfareDrain, fanfareEvo, fanfareForceTargeting, fanfareGuard, fanfareHandBuff
fanfareHandMetamorphose, fanfareHandSelect, fanfareHeal, fanfareIgnoreGuard, fanfareKiller, fanfareMetamorphose, fanfareModifyConsumeEp, fanfareNotBeAttacked
fanfareQuick, fanfareReanimate, fanfareRecoverAttackableCount, fanfareRecoverPp, fanfareRemoveGuard, fanfareRemoveSkill, fanfareRush, fanfareSelect
fanfareSetMaxStatus, fanfareShield, fanfareSneak, fanfareSpellboost, fanfareSubtractCountdown, fanfareSummonHandCard, fanfareToken, fanfareTokenDraw
fanfareUntouchable, firstEvo, forceBerserk, forceEmoOnDestroy, forceImmediateAttack, fusion, fusionBonus, fusionDraw
fusionMetamorphose, generateTag, getOffEvo, getOffMetamorphose, getOn, getOnBanish, getOnDamage, getOnEvo
giveSkill, handBonus, handPlus, healActivateCount, healAttachTag, healBuff, healDamage, healEvo
healHeal, healToken, ignoreBreak, ignoreFanfareBonus, ignoreTarget, lastwordAddCemetery, lastwordAddDeck, lastwordAttachTag
lastwordBanish, lastwordBuff, lastwordDamage, lastwordDamageClip, lastwordDestroy, lastwordDraw, lastwordEvo, lastwordHeal
lastwordMetamorphose, lastwordReanimate, lastwordRemoveSkill, lastwordSetStatus, lastwordShield, lastwordSubtractCountdown, lastwordToken, leaveAttachTag
leaveBanish, leaveBonus, leaveDamage, leaveHeal, leaveToken, memBattleB, memberBattleBonusRate, memberEvoBonus
mlgChange, mlgKeep, modifyHeal, necromance, necromanceActivateCount, necromanceAddCemetery, necromanceAttachTag, necromanceDamage
necromanceHeal, noInstantAttack, noNormalEvo, noSkipAttack, oneMoreLastword, otherAttackAttachTag, otherAttackBuff, otherAttackDamage
otherAttackHeal, otherAttackRemoveTag, otherAttackToken, otherBanishAddCemetery, otherBanishBonus, otherBanishToken, otherBreakBonus, otherDamagedBanish
otherDamagedDamage, otherDamagedHeal, otherDamagedSetLeaderMaxLife, otherDamagedSubtractCountdown, otherEnhanceEvo, otherEvoBanish, otherEvoBuff, otherEvoDamage
otherEvoEvo, otherEvoShield, otherEvoSubtractCountdown, otherEvoToken, otherLeaveBonus, otherLeaveDamage, otherLeaveToken, otherPlayAttachTag
otherPlayBounce, otherPlayBuff, otherPlayDamage, otherPlayDestroy, otherPlayEvo, otherPlayQuick, otherPlayRecoverPp, otherPlayRemoveTag
otherPlayToken, otherSummonAddCemetery, otherSummonAttachTag, otherSummonBanish, otherSummonBuff, otherSummonDamage, otherSummonDamageClip, otherSummonDamageCut
otherSummonDestroy, otherSummonDrain, otherSummonDraw, otherSummonEvo, otherSummonGuard, otherSummonHeal, otherSummonKiller, otherSummonQuick
otherSummonRush, otherSummonSubtractCountdown, otherSummonUntouchable, plagueCity, playActivateCount, playAddCemetery, playAddDeck, playAttachTag
playAttackableCount, playBanAttack, playBanish, playBonus, playBonusInSimulation, playBonusRate, playBounce, playBuff
playChangeClass, playChangeCost, playChangeTribe, playChoice, playCopyTag, playDamage, playDamageClip, playDamageCut
playDestroy, playDiscard, playDrain, playDraw, playEvo, playGuard, playHandBuff, playHandMetamorphose
playHandSelect, playHeal, playIgnoreGuard, playKiller, playLimit, playMetamorphose, playModifyConsumeEp, playNotBeAttacked
playoutAtkB, playoutDamageB, playoutNextTurn, playPlus, playptnBaseStatsRate, playptnBonus, playQuick, playReanimate
playRecoverPp, playRemoveSkill, playRush, playSelect, playSetLeaderMaxLife, playSetMaxStatus, playShield, playSkip
playSkipIfEvo, playSkipWithAction, playSkipWithActionIfEvo, playSkipWithEvo, playSneak, playSpellboost, playSubtractCountdown, playSummonHandCard
playToken, playTokenDraw, playUntouchable, priority, puppetAttack, rallyCountPlus, reanimateBonus, reanimateEvo
reincarnation, removeByDestroy, removeSkill, resonanceDamage, resonanceHeal, resonanceKiller, selfAndOtherEvoAddCemetery, selfAndOtherEvoAttachTag
selfAndOtherEvoBounce, selfAndOtherEvoDamage, selfAndOtherEvoDestroy, selfAndOtherEvoDraw, selfAndOtherEvoHeal, selfAndOtherEvoShield, selfAndOtherEvoToken, selfAndOtherEvoTokenDraw
setAITribe, stack, summonActivateCount, summonAttachTag, summonBanAttack, summonBanish, summonBuff, summonDamage
summonDestroy, summonEvo, summonHeal, summonQuick, summonRush, target, turnEndActivateCount, turnEndAddDeck
turnEndAttachTag, turnEndBanAttack, turnEndBanish, turnEndBounce, turnEndBuff, turnEndDamage, turnEndDamageClip, turnEndDamageCut
turnEndDestroy, turnEndDiscard, turnEndDraw, turnEndEvo, turnEndGuard, turnEndHeal, turnEndMetamorphose, turnEndRemoveTag
turnEndSetLeaderMaxLife, turnEndShield, turnEndSubtractCountdown, turnEndToken, turnStartAttachTag, turnStartDamage, turnStartDamageCut, turnStartShield
turnStartSubtractCountdown
```

## 3. Style CSV

### 3.1 列格式

Style CSV 每行固定六列：

| 序號 | 列 | 含義 |
| --- | --- | --- |
| 1 | `ID` | 行 ID，僅用於標識，建議在檔案內唯一。 |
| 2 | `Category` | 生效職業。只能使用下表列出的大小寫。 |
| 3 | `Priority` | 同一 `Category + Type` 的覆蓋優先順序。只保留最高值；最高值相同時多行並存。 |
| 4 | `Type` | 策略關鍵詞。 |
| 5 | `Arg` | 策略引數或表示式。 |
| 6 | `Cond` | 生效條件。空白表示始終生效。 |

有效 `Category`：

| 關鍵詞 | 職業 |
| --- | --- |
| `All` | 全職業 |
| `Elf` | 精靈 |
| `Royal` | 皇家護衛 |
| `Witch` | 巫師 |
| `Dragon` | 龍族 |
| `Necromance` | 喚靈師，注意不是 `Necromancer` |
| `Vampire` | 暗夜伯爵 |
| `Bishop` | 主教 |
| `Nemesis` | 復仇者 |

未知 `Category` 不會報錯，而是退回 `All`，因此拼寫錯誤可能意外影響全部職業。

### 3.2 Type 與 Arg

| Type | Arg 格式 | 效果 |
| --- | --- | --- |
| `epValue` | `數值表示式` | 加算 EP 的評價價值。 |
| `modUnitRate` | `倍率表示式` | 乘算隨從/單位評價；預設基準為 `1`。 |
| `unitBonus` | `數值表示式` | 加算隨從/單位評價。 |
| `playptnBonus` | `數值表示式` | 加算整個出牌方案的評價。 |
| `playBreak` | `過濾條件 ; ...` | 匹配手牌卡時停止/截斷該出牌方案。 |
| `barrierBonus` | `數值表示式` | 每層屏障加算此評價，最終乘以屏障層數。 |
| `allyPlayB` | `過濾條件 ; ... ; 加分 [; USE_MIN]` | 對匹配的己方打出卡加算評價；末尾 `USE_MIN` 表示把該值作為上限/最小約束處理。 |
| `allyPlayBonusRate` | `過濾條件 ; ... ; 倍率` | 對匹配的己方打出卡乘算評價。 |
| `disableLethalCheck` | 留空 | 條件成立時關閉通常的斬殺檢查；`Arg` 不參與計算。 |
| `delayTurnEndTime` | `最短秒數 ; 最長秒數` | 在範圍內隨機增加結束回合前的等待時間。 |
| `setReferenceId` | `@來源ID ; @目標ID` | 建立 AI 內部 ID 替換/引用表。此策略不檢查 `Cond`。 |
| `setReferenceTribe` | `#組名 ; @卡牌ID ; @卡牌ID ...` | 建立自定義 AI 組名到多個卡牌 ID 的對映。此策略不檢查 `Cond`。 |
| `emoOnTurnEnd` | `ALLY/ENEMY/BOTH ; CategoryID` | 指定 AI 在對應方回合結束時使用的 Emote 分類。 |
| `emoOnTurnStart` | `ALLY/ENEMY/BOTH ; CategoryID` | 指定 AI 在對應方回合開始時使用的 Emote 分類。 |
| `emoOnLeaderDamaged` | `CategoryID 表示式` | AI 主戰者受傷時使用的 Emote 分類。 |
| `playerEmoOnTurnEnd` | `ALLY/ENEMY/BOTH ; CategoryID` | 玩家側在對應回合結束時使用的 Emote 分類。 |
| `playerEmoOnTurnStart` | `CategoryID 表示式` | 玩家側回合開始時使用的 Emote 分類。 |
| `playerEmoOnLeaderDamaged` | `CategoryID 表示式` | 玩家主戰者受傷時使用的 Emote 分類。 |
| `moveFirstBonus` | `ALL/LEAST_VALUE/ALLY_ATTACK_FOLLOWER ; 加分` | 給方案中的第一個行動加分；可限定為全部、最低價值卡先行動、或後續存在己方隨從攻擊。 |
| `gameStartAttachTag` | 見下方 | 對局開始時為 AI 虛擬卡附加 Deck Tag。 |

未知 `Type` 會變成無效果的 `None`。以上關鍵詞全部區分大小寫。

`gameStartAttachTag` 使用以下結構：

```text
過濾條件 ; ... ; ALL_SELECT ; 移除時點 ; { Tag.Type } { Tag.Arg } { Tag.Condition }
```

例如，在對局開始時為所有己方隨從附加一個持續到回合結束的 `playBonus` 標籤：

```text
ALLY ; FOLLOWER ; ALL_SELECT ; WHEN_TURNEND ; { playBonus } { 2 } { }
```

這是高階介面，花括號、三個標籤塊以及它們前面的 ` ; ` 都有固定意義。複雜用法建議從原作 `ai_style.json` 中複製相近行。

### 3.3 示例

```csv
ID,Category,Priority,Type,Arg,Cond
1,All,100,unitBonus,1,IS_ON_FIELD == 1
2,All,100,modUnitRate,1.2,OWN_COST >= 7
3,All,100,emoOnTurnStart,ALLY ; 2001,NOW_TURN == 1
4,Dragon,200,playptnBonus,3,IS_AWAKE == 1
```

同一個 `Category + Type` 若需要同時保留多行，應使用相同的最高 `Priority`。如果想讓本地規則覆蓋原作同類規則，使用更高的 `Priority`，例如 `1000`。

## 4. Emote CSV

### 4.1 列格式

Emote CSV 每行固定六列：

| 序號 | 列 | 含義 |
| --- | --- | --- |
| 1 | `ID` | Emote 命令 ID。建議檔案內唯一；最近播放過的三個 ID 會被降低再次隨機到的機率。 |
| 2 | `Category` | Emote 分類 ID。Style 或卡牌 AI 標籤透過此數字選擇一組 Emote。 |
| 3 | `FaceID` | 表情編號，通常為 `1` 到 `10`。 |
| 4 | `MotionID` | 主戰者動作編號，見下表。 |
| 5 | `VoiceID` | 語音資源 ID 字串。空白表示不指定語音。 |
| 6 | `TextID` | 原作 Emote 文字 Master ID，不是直接顯示的文字。空白表示不顯示文字。 |

同一 `Category` 可以有多行，觸發該分類時會隨機選擇一行。`VoiceID`、`TextID` 必須引用當前主戰者和遊戲資源中實際存在的 ID；任意填寫中文臺詞不會直接顯示。製作帶語音的 Emote 時應從相同主戰者的原作資料複製這兩個值。

### 4.2 FaceID

| 數值 | 內部名稱 |
| --- | --- |
| `1` - `10` | `skin_01` - `skin_10` |

並非所有主戰者都提供全部表情資源。不存在的編號可能沒有變化或產生資源錯誤。

### 4.3 MotionID

| ID | 內部名稱 | 大致用途 |
| --- | --- | --- |
| 1 | `idle` | 待機 |
| 2 | `positive` | 正面反應 |
| 3 | `negative` | 負面反應 |
| 4 | `extra` | 特殊動作 |
| 5 | `damage` | 受傷 |
| 6 | `think` | 思考 |
| 7 | `greet` | 問候 |
| 8 | `shock` | 驚訝 |
| 9 | `positive_2` | 第二正面反應 |
| 10 | `negative_2` | 第二負面反應 |
| 11 | `extra_2` | 第二特殊動作 |
| 12 | `extra_3` | 第三特殊動作 |
| 13 | `negative_2_a` | 負面動作變體 |
| 14 | `damege_a` | 受傷動作變體，原作拼寫如此 |
| 15 - 17 | `extra_1_a` - `extra_1_c` | 特殊動作 1 變體 |
| 18 - 20 | `extra_2_a` - `extra_2_c` | 特殊動作 2 變體 |
| 21 | `z_extra_2` | Z 系列特殊動作 |
| 22 | `z_damage` | Z 系列受傷 |
| 23 | `z_greet` | Z 系列問候 |
| 24 | `z_idle` | Z 系列待機 |
| 25 | `z_negative` | Z 系列負面反應 |
| 26 | `z_negative_2` | Z 系列第二負面反應 |
| 27 | `z_negative_2_a` | Z 系列負面變體 |
| 28 | `z_positive` | Z 系列正面反應 |
| 29 | `z_positive_2` | Z 系列第二正面反應 |
| 30 | `z_shock` | Z 系列驚訝 |
| 31 | `z_think` | Z 系列思考 |

動作是否存在仍取決於所選主戰者。最穩妥的做法是複製該主戰者原作 Emote 的 `FaceID/MotionID` 組合。

### 4.4 內建 Category

下列分類會被遊戲內建判斷直接觸發，也可在 Style 中引用：

| Category | 內部名稱 | 觸發含義 |
| --- | --- | --- |
| 1 | `UnexpectedPlayResult_Good` | 一次出牌結果比預期好。 |
| 2 | `UnexpectedPlayResult_Bad` | 一次出牌結果比預期差。 |
| 3 | `LongThinking` | 思考時間過長。 |
| 11 | `UnexpectedBattleResult` | 戰鬥結果出乎預期。 |
| 12 | `ReverseDisAdv` | 從劣勢轉為非劣勢。 |
| 13 | `CheckMated` | 判斷即將敗北。 |
| 14 | `HuntDown` | 判斷可以斬殺對手。 |
| 15 | `RemainTooPP` | 回合結束時剩餘較多 PP。 |
| 21 | `SpellBanishOverExpected` | 法術消滅收益高於預期。 |
| 22 | `FatalAttack` | 致命攻擊。 |
| 31 | `OpponentRemainTooPP` | 對手結束回合時剩餘較多 PP。 |
| 32 | `OpponentReverseDisAdvFail` | 對手未能扭轉劣勢。 |
| 33 | `OpponentGetGreatMerit` | 對手本回合獲得很大收益。 |
| 34 | `OpponentPlayGiant` | 對手打出高場面價值卡。 |
| 35 | `OpponentBanishSpell_Good` | 對手消滅法術收益好。 |
| 36 | `OpponentBanishSpell_Bad` | 對手消滅法術收益差。 |
| 37 | `OpponentWellHealing` | 對手進行大量回復。 |
| 101 | `EliminatedAllyLegion` | 己方特定型別隨從被清除。 |
| 102 | `EnoughUnit` | 己方場上隨從充足。 |
| 401 | `Awake` | 接近或進入覺醒。 |
| 501 | `EnoughGrave` | 墓場數量充足。 |

遊戲通常把 `Category <= 1000` 視為內部 Emote，只有 `useInnerEmote` 開啟時才會播放。Shadowbus 當前自定義練習會開啟此項。自定義分類建議從 `2001` 開始，避免與原作內建分類衝突。

### 4.5 示例

以下示例建立一個無語音、無文字的自定義動作，並透過前面的 Style 示例在第一回合開始時觸發：

```csv
ID,Category,FaceID,MotionID,VoiceID,TextID
20001,2001,1,7,,
20002,2001,2,2,,
```

## 5. AI 表示式語法

Deck 的三項基礎評價、Tag 的 `Arg/Condition` 以及 Style 的 `Arg/Cond` 共用同一套表示式解析器。

### 5.1 空格非常重要

解析器只按空格拆分詞元，因此運算子、括號和逗號兩側都要留空格：

```text
NOW_TURN >= 5
( OWN_ATK + OWN_LIFE ) * 2
HAND_COUNT ( FOLLOWER ) >= 2
POW ( 2 , 3 )
```

以下寫法不能可靠解析：

```text
NOW_TURN>=5
(OWN_ATK+OWN_LIFE)*2
HAND_COUNT(FOLLOWER)
```

### 5.2 運算子

| 關鍵詞 | 含義 |
| --- | --- |
| `+` `-` `*` `/` `%` | 加、減、乘、除、取餘 |
| `>` `>=` `<` `<=` `==` | 比較；成立為 `1`，否則為 `0` |
| `&` | 邏輯且；兩邊都大於 `0` 時為 `1` |
| `\|` | 邏輯或；任一邊大於 `0` 時為 `1` |
| `max` `min` | 二元中綴最大/最小，例如 `OWN_ATK max OWN_LIFE` |
| `(` `)` `,` | 函式和分組符號，必須作為獨立詞元 |

`Condition` 最終結果大於 `0` 才成立。沒有獨立的一元邏輯非運算子；在過濾關鍵詞前加 `!` 表示排除，例如 `!GUARD`、`!@100011010`。

### 5.3 特殊詞元

| 寫法 | 含義 |
| --- | --- |
| `@123456789` | 卡牌/技能 ID 詞元。需要 ID 的引數必須加 `@`。 |
| `#group_name` | 文字詞元。文字中不能包含空格。 |
| `!FOLLOWER` | 對過濾關鍵詞取反，即“不是隨從”。 |
| `!@123456789` | 排除指定 ID。 |
| `表示式 ; 表示式` | 在 `Arg` 中分隔多個獨立引數；分號不是普通算術運算子。 |

### 5.4 過濾關鍵詞含義

過濾關鍵詞用於 `target`、`playBreak`、`allyPlayB` 及大量專用 Tag。多個以分號分隔的過濾器通常同時滿足才透過。

| 類別 | 關鍵詞與含義 |
| --- | --- |
| 陣營 | `ALLY` 己方、`ENEMY` 對方、`BOTH` 雙方、`SELF` 標籤持有者自身。表示式中使用 `ENEMY`，不是內部列舉名 `OPPONENT`。 |
| 卡牌型別 | `FOLLOWER` 當前視為隨從、`FOLLOWER_CARD_TYPE` 原始隨從卡、`SPELL` 當前視為法術、`SPELL_CARD_TYPE` 原始法術卡、`AMULET` 護符、`CHANT_FIELD` 倒數護符、`CLASS` 主戰者。 |
| 位置 | `IN_HAND` 手牌中、`IN_PLAY` 場上、`ALLY_CLASS` 己方主戰者、`ENEMY_CLASS` 對方主戰者。 |
| 職業 | `NEUTRAL`、`ELF`、`ROYAL`、`WITCH`、`DRAGON`、`NECROMANCER`、`VAMPIRE`、`BISHOP`、`NEMESIS`。 |
| 型別/特徵 | `LEGION` 指揮官、`LORD` 士兵，以及 `ARTIFACT`、`MANARIA`、`MACHINE`、`NATURE`、`LEVIN`、`LOOT`、`HERO`、`ARMED`、`SCHOOL`、`CHESS` 等原作型別。 |
| 能力 | `GUARD` 守護、`RUSH` 突進、`QUICK` 疾馳、`DRAIN` 吸血、`SNEAK` 潛行、`KILLER` 必殺、`UNTOUCHABLE` 不可被能力指定、`IGNORE_GUARD` 無視守護。 |
| 狀態 | `EVOLVED` 已進化、`ATTACKABLE` 可攻擊、`ATTACKED` 已攻擊、`DAMAGED_FOLLOWER` 已受傷隨從、`NO_DAMAGED_FOLLOWER` 未受傷隨從、`BUFFED_FOLLOWER` 獲得身材強化的隨從。 |
| 上下文 | `PLAYED_CARD` 當前打出的卡、`ATTACKER` 攻擊者、`CLASH_TARGET` 交戰物件、`EVOLVER` 進化者、`SELECTED_TARGET` 第一組已選目標、`SECOND_SELECTED_TARGET` 第二組已選目標、`TRIGGER` 當前觸發者。 |
| 選擇 | `ALL_SELECT` 全選、`RANDOM_SELECT` 隨機一個、`RANDOM_MULTI_SELECT` 隨機多個、`TARGET_SELECT` 由目標邏輯選擇、`FIRST_SELECT` 第一個、`OLDEST_SELECT` 最早者。 |
| 處理方式 | `DESTROY` 破壞、`BANISH` 消滅、`TEMP` 臨時、`PERM` 永久、`ADD` 加算、`SET` 設值、`TURN` 本回合、`GAME` 整場。 |
| 時點 | `WHEN_PLAY`、`WHEN_DESTROY`、`WHEN_ATTACK`、`WHEN_CLASH`、`WHEN_DAMAGED`、`WHEN_EVO`、`WHEN_SUMMON`、`WHEN_HEAL`、`WHEN_LEAVE`、`WHEN_TURNEND` 等。 |
| 數值過濾 | `LIFE_INF n` 表示生命 `> n`，`LIFE_SUP n` 表示生命 `< n`，`LIFE_EQL n` 表示生命 `== n`；`ATK_*`、`COST_*`、`BASE_COST_*` 同理。`INF/SUP` 的方向容易誤解，請按這裡的實際實現使用。 |
| ID | 單獨寫 `@卡牌ID` 表示只匹配該 ID；寫 `!@卡牌ID` 表示排除。 |

完整可解析引數關鍵詞如下。某些詞只適用於特定 Tag，能被解析不代表在所有 `Arg` 中都有意義。

```text
ACCELERATE, ADD, ALL, ALL_DAMAGE, ALL_SELECT, ALL_SPELLBOOST, ALLY, ALLY_AMULET
ALLY_ATTACK_FOLLOWER, ALLY_CLASS, AMULET, ANY_TRIBE, ARMED, ARTIFACT, ATK_EQL, ATK_INF
ATK_SUP, ATTACK_DAMAGE, ATTACKABLE, ATTACKED, ATTACKER, BANISH, BANISH_LOGIC, BANISHED_TARGET
BANQUET, BASE_COST_EQL, BASE_COST_INF, BASE_COST_SUP, BEFORE_PLAYPTN, BISHOP, BOTH, BOUNCE_LOGIC
BUFFED_FOLLOWER, CANDIDATE, CANT_ATTACK, CHANT_FIELD, CHESS, CHOICED_TARGET, CLASH_TARGET, CLASS
CONSUME_EP_ZERO, COST_EQL, COST_INF, COST_SUP, COUNTDOWN_EQL, CRYSTALIZE, CRYSTALIZE_HOLDER, DAMAGE_CLIP
DAMAGE_CUT, DAMAGE_LOGIC, DAMAGED_FOLLOWER, DEFAULT_LOGIC, DESTROY, DESTROY_LOGIC, DESTROYED_CARD, DESTROYED_IN_CURRENT_TURN
DESTRUCTIBLE, DIVIDED_SELECT, DRAGON, DRAIN, ELF, ENEMY, ENEMY_CLASS, ENHANCED
EVOLVED, EVOLVED_FOLLOWER, EVOLVER, FIELD, FILTER_END, FIRST_SELECT, FIRST_SUMMON_FOLLOWER_IN_PLAYPTN, FIRST_TURN
FOLLOWER, FOLLOWER_CARD_TYPE, FOOD, FORCE_TARGETING, GAME, GETOFF_CARD, GUARD, HELLBOUND
HERO, IGNORE_GUARD, IGNORE_IN_BATTLE, IGNORE_IN_FUSION, IN_HAND, IN_PLAY, KILLER, LAST_DRAW_CARD
LASTWORD, LATEST_DRAW_CARD, LATEST_SUMMON_CARD, LEAST_VALUE, LEGION, LEVIN, LIFE_EQL, LIFE_INF
LIFE_SUP, LOOT, LORD, MACHINE, MANARIA, MAX_ATTACK, MAX_ATTACK_LOGIC, MAX_COST
MEDUSA, METAMORPHOSE_LOGIC, MIN_ATTACK, MIN_COST, NATURE, NECROMANCER, NEMESIS, NEUTRAL
NEWER, NEXT_PLAY, NO_DAMAGED_FOLLOWER, NO_SKILL, NONE, NOT_BE_ATTACKED, NOT_COUNTDOWN_AMULET, NOW
OLDEST_FOLLOWER, OLDEST_SELECT, OTHER_FOLLOWER, OTHER_OLDEST_HAND_CARD_TYPE, PERM, PLAY_COUNT_EQL, PLAYED, PLAYED_CARD
PLAYPTN, PREVIOUS_TURN_ATTACKED, QUICK, RANDOM_MULTI_SELECT, RANDOM_SELECT, REAL_SKILL_TARGET, REVERSE_DISCARD_LOGIC, REVERSE_TARGET
ROMELIA_TARGET, ROYAL, RUSH, SCHOOL, SECOND_SELECTED_TARGET, SECOND_TARGET_SELECT, SELECTED_TARGET, SELECTED_TARGET_ID
SELECTED_TARGET_SIDE, SELF, SET, SKILL_DAMAGE, SNEAK, SPELL, SPELL_CARD_TYPE, SPELL_DAMAGE
SUMMON_AMULET, SUMMON_FOLLOWER, TARGET_SELECT, TEMP, TOKEN_DRAW, TRIGGER, TURN, TYRANT_ORDER_LOGIC
UNBANISHABLE, UNION_BURST, UNTOUCHABLE, USE_MIN, VAMPIRE, WHEN_ALLY_TURNEND, WHEN_ALLY_TURNSTART, WHEN_ATTACK
WHEN_CLASH, WHEN_DAMAGED, WHEN_DESTROY, WHEN_EVO, WHEN_HEAL, WHEN_LEAVE, WHEN_NEXT_TURNEND, WHEN_OPPONENT_TURNEND
WHEN_OPPONENT_TURNSTART, WHEN_PLAY, WHEN_PLAY_DAMAGE, WHEN_PLAY_DESTROY, WHEN_SUMMON, WHEN_TURNEND, WHITE_RITUAL, WHITEFROST_WHISPER_LOGIC
WITCH
```

### 5.5 變數關鍵詞

變數直接返回一個數值。`IS_*` 變數返回 `1` 或 `0`。

| 命名 | 含義 |
| --- | --- |
| `OWN_*` | 當前標籤持有者的攻擊、生命、費用或基礎身材。 |
| `ALLY_*` / `ENEMY_*` | 相對標籤持有者的己方/對方資料。 |
| `MEMBER_*` | 己方場上隨從資料。 |
| `REST_PP` | 模擬完整出牌方案後的預測剩餘 PP。 |
| `NOW_REST_PP` | 當前虛擬場面立即可用的 PP。 |
| `HAND_COUNT_E` / `DECK_COUNT_E` | 對手手牌數 / 對手牌堆數。 |
| `ALLY_UNIT_MIN/MAX` | 己方隨從的最低/最高 AI 評價，不是隨從數量。 |
| `ENEMY_UNIT_MIN/MAX` | 對方隨從的最低/最高 AI 評價。 |
| `IS_F_ADV` / `IS_F_DISADV` | 當前場面評價為優勢 / 劣勢。 |
| `IS_BERSERK` / `IS_TO_BE_BERSERK` | 當前狀態狂亂 / 執行模擬方案後將進入狂亂。 |
| `IS_FANFARE` | 當前入場曲評價未被忽略；不等同於“這張卡擁有入場曲”。 |
| `IS_USED_EVO` | 原作實現實際返回“本回合仍可使用普通進化”的反向狀態，使用前應對照原版資料測試。 |

`LEADER_DEF_LIFE` 和 `LEADER_CURRENT_LIFE` 雖然能被解析器識別，但當前計算器沒有對應實現，會返回無效結果，不應使用。

完整變數列表：

```text
ACCELERATE_COST, ALLY_ATTACKABLE_ATK_MAX, ALLY_EP, ALLY_INPLAY_MAX_ATK, ALLY_MAX_ATTACKABLE_LIFE, ALLY_MAX_PP, ALLY_NON_ATTACKABLE_ATK_MAX, ALLY_UNIT_MAX
ALLY_UNIT_MIN, ATTACK_TARGET_ATK_MAX, BASE_SKILL_COUNT, CHOICE_TRANSFORM_COST, CONSUME_EP, COUNTDOWN, DECK_COUNT_E, DEFAULT_DAMAGE
EARTH_RITE_COUNT, ENEMY_ATK_SUM, ENEMY_EP, ENEMY_MAX_ATK, ENEMY_MAX_PP, ENEMY_MIN_ATK, ENEMY_UNIT_MAX, ENEMY_UNIT_MIN
ENHANCE_COST, FIELD_SPACE, GRAVE_COUNT, HAND_COUNT_E, HAND_MAX_COST, HAND_MIN_COST, INPLAY_ATTACK_SUM_TO_LEADER, IS_ABLE_EVO
IS_ACCELERATE, IS_ALLY, IS_ALLY_FIRST, IS_ATTACK_LEADER, IS_ATTACKED, IS_AWAKE, IS_BARBAROSSA, IS_BERSERK
IS_CRYSTALIZE, IS_DAMAGED, IS_DELAY_HEAL, IS_DRAIN, IS_ENEMY, IS_ENHANCED, IS_EVO_TURN, IS_EVOLVED
IS_EVOLVING, IS_F_ADV, IS_F_DISADV, IS_FANFARE, IS_FIRST_TURN, IS_FORCE_TARGETING, IS_GET_ON, IS_GUARD
IS_IGNORE_GUARD, IS_IN_HAND, IS_IN_PLAYPTN, IS_IN_SIMULATION, IS_KILLER, IS_LEADER, IS_LETHAL, IS_MEDUSA
IS_NOT_ATTACK_YET, IS_NOT_BE_ATTACKED, IS_ON_FIELD, IS_ONEMORELASTWORD_TAGGED, IS_OWNER_TURN, IS_PLAYOUT_ATTACKER, IS_QUICK, IS_RESONANCE
IS_RUSH, IS_SKILL_REMOVED, IS_SKILL_SUMMONED, IS_SNEAK, IS_TO_BE_BERSERK, IS_UNTOUCHABLE, IS_USED_EVO, JUST_BEFORE_TURN_DAMAGE
KILLER_ATTACK_VALUE, LAST_HEAL_AMOUNT, LAST_LIFE, LEADER_CURRENT_LIFE, LEADER_DEF_LIFE, MAX_ATTACKABLE_COUNT, MEMBER_ATK_SUM, MEMBER_LIFE_SUM
MEMBER_MAX_LIFE, NECROMANCE_COUNT, NECROMANCED_COUNT_IN_GAME, NEXT_PLAY_PRIORITY, NOW_REST_PP, NOW_TURN, OWN_ATK, OWN_BASE_ATK
OWN_BASE_LIFE, OWN_COST, OWN_LIFE, PLAY_ACTOR_ENHANCE_COST, PLAYPTN_COUNT, RALLY_COUNT, REINCARNATION_MAX, REST_PP
SKYBOUND_ART_COUNT, SPELLBOOST, SUMMON_DRUNKEN_ATK_MAX, SUPER_SKYBOUND_ART_COUNT, UNION_BURST_COUNT, USED_EP_COUNT, USED_PP_COUNT, USED_STACK_COUNT
```

### 5.6 函式關鍵詞

函式使用空格分隔的括號和逗號。常見形式：

```text
HAND_COUNT ( FOLLOWER )
INPLAY_COUNT ( ALLY )
POW ( OWN_ATK , 2 )
CEILING ( OWN_LIFE / 2 )
```

命名規則：

- `*_COUNT` 返回符合引數/過濾條件的數量。
- `*_NAME_COUNT` 按基礎卡牌 ID 去重後計數。
- `PLAYED_*`、`BROKEN_*`、`FUSION_*` 查詢本回合或整場記錄。
- `IS_*` 返回 `1/0`。
- `EVAL_TARGETING_*`、`EVAL_ALL_*`、`EVAL_RANDOM_*` 計算指定、全體或隨機效果的預期收益。
- `LIFE`、`ATTACK`、`BASE_COST` 讀取匹配目標的屬性。
- `POW`、`CEILING`、`FLOOR`、`RANDOM` 分別為冪、向上取整、向下取整和穩定隨機評價。

`EVAL_*` 函式的引數與具體效果、目標選擇和傷害型別強相關，不存在通用簽名。製作這類表示式時應複製同型別原作 Tag 的完整函式呼叫，再逐項修改。

完整函式列表：

```text
ADD_HAND_COUNT, ADDED_DECK_COUNT_IN_GAME, ATTACK, BANISH_COUNT, BASE_COST, BEFORE_PLAYPTN_COUNT, BOUNCE_COUNT, BROKEN_COST_SUM
BROKEN_COUNT, BROKEN_NAME_COUNT, BUFF_COUNT, BURIAL_COUNT, CEILING, DAMAGE_COUNT, DECK_COUNT, DECK_MAX_COST
DECK_NAME_COUNT, DESTROYED_COUNT, DISCARD_COUNT, DRAW_COUNT, EMOTE_PLAY_COUNT, EVAL_ALL_BANISH, EVAL_ALL_BOUNCE, EVAL_ALL_BUFF
EVAL_ALL_COUNTDOWN, EVAL_ALL_DAMAGE, EVAL_ALL_DESTROY, EVAL_ALL_HEAL, EVAL_ALL_METAMORPHOSE, EVAL_ALL_MULTI_DAMAGE, EVAL_ATTACK_REMOVE, EVAL_COUNTDOWN
EVAL_DIVIDED_DAMAGE, EVAL_ECHO_DAMAGE, EVAL_INSTANT_ATTACK, EVAL_LEADER_DAMAGE, EVAL_LEADER_HEAL, EVAL_RANDOM_BANISH, EVAL_RANDOM_BOUNCE, EVAL_RANDOM_BUFF
EVAL_RANDOM_DESTROY, EVAL_RANDOM_METAMORPHOSE, EVAL_RANDOM_MULTI_DAMAGE, EVAL_RANDOM_MULTI_DAMAGE_MAX, EVAL_RANDOM_MULTI_SELECT_DAMAGE, EVAL_REANIMATE, EVAL_RUSH, EVAL_TARGETING_AND_RANDOM_MULTI_DAMAGE
EVAL_TARGETING_BANISH, EVAL_TARGETING_BOUNCE, EVAL_TARGETING_BUFF, EVAL_TARGETING_DAMAGE, EVAL_TARGETING_DESTROY, EVAL_TARGETING_HEAL, EVAL_TARGETING_METAMORPHOSE, EVAL_TARGETING_MULTI_DESTROY
EVAL_TARGETING_OTHER_DESTROY, EVO_COUNT_IN_GAME, EVO_COUNT_IN_PREVIOUS_TURN, FLOOR, FORCED_EXCHANGE, FUSION_COUNT, FUSION_COUNT_AT_ONCE, FUSION_COUNT_IN_GAME
FUSION_NAME_COUNT, FUSION_NAME_COUNT_IN_GAME, HAND_BANISH_COUNT, HAND_COUNT, HAND_MAX_ATTACK, HAND_NAME_COUNT, HEAL_COUNT, INPLAY_COUNT
INPLAY_LARGEST_LIFE, IS_ATTACK_TARGET, IS_BOTH_CLASS, IS_BURIAL_RITE, IS_CLASH_TARGET, IS_DISCARD_TARGET, IS_ENEMY_AI_ID, IS_HOLDING_BATTLE_SKILL
IS_LEADER_HOLDING_BATTLE_SKILL, IS_NEXT_PLAY, IS_PLAYER_ABILITY_ID, IS_PLAYER_CHARA_ID, IS_REANIMATE, IS_SELECTABLE, IS_SELECTED_TARGET, IS_SKILL_OCCURRED
IS_TRIBE, LEADER_MAX_LIFE, LEAVE_COUNT, LEAVE_NAME_COUNT, LIFE, MEMBER_COUNT, MEMBER_MAX_ATK, NOW_FUSION_COUNT
OWN_DESTROY_COUNT, PLAY_TOKEN_COUNT, PLAYED_COUNT, PLAYED_COUNT_IN_GAME, PLAYED_COUNT_IN_PREVIOUS_TURN, PLAYED_NAME_COUNT, PLAYOUT_ATTACKER_COUNT, POW
RANDOM, RECEIVED_DAMAGE_SUM, RESONANCE_START_COUNT, SKILL_ACTIVATE_COUNT, SKILL_COUNT_FROM_ID, STACK_COUNT, SUMMON_COUNT, TAG_COUNT_FROM_ID
TOTAL_DAMAGE
```

## 6. 除錯與製作建議

1. 先讓 Deck CSV 只包含正確的卡牌 ID、數量和 `0` 評價，確認對局能進入。
2. Style 每次只增加一種 `Type`，避免多個高優先順序策略互相影響。
3. 自定義 Emote 先留空 `VoiceID/TextID`，只測試 `FaceID/MotionID`；確認動作正常後再複製原作資源 ID。
4. 條件先使用常量 `1`，確認標籤本身有效後再換成複雜表示式。
5. 表示式異常時首先檢查大小寫和空格，尤其是括號、比較符和逗號。
6. 未知 Deck Tag 會被丟棄；未知 Style Type 會成為 `None`；未知 Style Category 會變成 `All`。
7. `Mods/AIData/ai_deck.json`、`ai_style.json`、`ai_emote.json` 是 Shadowbus 在原作 AI 資料載入後匯出的診斷參考。它們不是可直接選擇的 CSV，但適合查詢原作引數和資源 ID。

複雜 Deck Tag 往往依賴原作 AI 模擬器中的特定上下文。即使語法能夠載入，目標資訊不存在時也可能只得到 `0` 評價。優先選擇與卡牌真實技能相近的原作 Tag 作為模板，並在實際對局中驗證 AI 行為。
