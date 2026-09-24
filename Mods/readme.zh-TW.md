## 檔案導覽

[返回英文主 README](../README.md) | [繁體中文主 README](../README.zh-TW.md)

- [AIData](AIData/README.zh-TW.md)
- [CardMaster](CardMaster/README.zh-TW.md)
- [Format](Format/README.zh-TW.md)
- [TwoPick](TwoPick/README.zh-TW.md)
- [BossRush](BossRush/README.zh-TW.md)
- [CardVoices](CardVoices/README.zh-TW.md)

## Skill Timings

### Shadowbus 自定義主動時點

* `when_activate`（僅 Shadowbus 支援）：卡牌位於己方場上時，在詳情面板顯示“啟動”按鈕；點選後主動發動該時點的技能。該時點不會被遊戲自動觸發，也不會觸發入場曲或進化時能力。

* PP 消費：在對應技能的 `SkillPreprocess` 項寫入 `use_pp=N`，例如 `,use_pp=2`。當前 PP 小於本次可發動技能的消費總和時，啟動按鈕會禁用；實際扣費、PP 動畫和戰鬥日誌由遊戲原生 `SkillPreprocessUsePp` 處理。不需要消費 PP 時繼續使用 `none`。
* 啟動特效：技能結算前會在發動卡牌上播放一次通用技能發動特效。

測試配置見 `CardMaster/when_activate.example`。將其副檔名改為 `.json` 後，進入卡組列表即可熱過載；無需重新啟動遊戲。

### 回合與階段相關
* `turn_start` (回合開始)
* `self_turn_start` (己方回合開始)
* `op_turn_start` (對手回合開始)
* `self_turn_end` (己方回合結束)
* `op_turn_end` (對手回合結束)
* `when_turn_start_immediate`
* `when_battle_start` (戰鬥開始時，通常指對局開始)

### 卡牌操作與區域移動
* `when_play` (打出時)
* `when_play_other` (打出其他卡牌時)
* `when_summon` (召喚時)
* `when_summon_other` (召喚其他卡牌時)
* `when_summon_self_and_other`
* `when_draw` (抽牌時)
* `when_draw_other`
* `when_add_to_hand` (加入手牌時)
* `when_add_to_deck` (洗入牌堆時)
* `when_discard` (棄牌時)
* `when_discard_other`
* `when_destroy` (被破壞時)
* `when_destroy_other`
* `when_banish` (被消滅/除外時)
* `when_banish_other`
* `when_leave` (離場時)
* `when_leave_other`
* `when_return` (回手時)
* `when_return_other`
* `when_change_inplay` (進入戰場/區域變更)
* `when_change_inplay_immediate`
* `when_change_inplay_selfhand`
* `when_hand_to_not_play` (在手牌中未被打出時)

### 戰鬥與傷害
* `when_attack` (攻擊時)
* `when_before_attack` (程式碼邏輯中由 `when_attack` 觸發 `OnBeforeAttackStart`)
* `when_attack_after` (攻擊後)
* `when_attack_self_and_other`
* `when_attack_self_and_other_after`
* `when_fight` (交戰時)
* `when_fight_after`
* `when_damage` (受到傷害時)
* `when_damage_self_and_other`
* `when_special_lose` (特殊失敗條件達成時)

### 進化與變身
* `when_evolve` (進化時)
* `when_evolve_other`
* `when_evolve_before`
* `when_evolve_self_and_other`
* `when_choice_evolve` (選擇進化時)
* `when_fusion` (融合時)
* `when_fusion_other`
* `when_fusioned` (被融合時)
* `when_fusion_metamorphose`
* `when_transform` (雖然程式碼裡沒直接寫 `when_transform` 字串，但通常伴隨變身邏輯，這裡提取的是 `when_change_class_life_...` 等相關)

### 特殊關鍵詞效果
* `when_accelerate` (激奏時)
* `when_accelerate_other`
* `when_crystallize` (結晶時)
* `when_crystallize_other`
* `when_enhance` (爆能強化時)
* `when_necromance` (死靈術發動時)
* `when_burial_rite_other` (葬送其他卡牌時)
* `when_spell_charge` (法術增幅/充能時)
* `when_resonance_start` (共鳴開始時)
* `when_use_white_ritual_stack` (使用白骨聖堂堆疊時 - 特定卡牌邏輯)
* `when_choice_play` (抉擇打出時)
* `when_choice_brave` (可能是針對特定“英勇/Brave”機制的選擇)

### 狀態與數值變化
* `when_buff` (獲得增益時)
* `when_buff_self_and_other`
* `when_debuff_self_and_other`
* `when_debuff_include_set_max_life`
* `when_healing` (回覆生命時)
* `when_healing_other`
* `when_healing_self_and_other`
* `when_pp_healing` (回覆PP時)
* `when_change_pptotal` (PP最大值改變時)
* `when_use_ep_self_and_other` (使用EP時)
* `when_chant_count_gain` (吟唱計數增加時)
* `when_skill_chant_count_gain`
* `when_chant_count_gain_self_and_other`
* `when_change_class_life_inplay`
* `when_change_class_life_selfhand`

### 其他
* `when_return_skill_activate`
* `when_skill_activated` (雖然直接字串沒看到，但有 `when_shortage_deck_win_skill_activate`)
* `when_shortage_deck` (牌堆抽空時)
* `when_shortage_deck_win_skill_activate`
* `when_geton` (載具搭乘時)
* `when_getoff` (載具下來時)
* `when_attach_ability` (獲得能力時)
* `none` (無)

**提示：**
`SetupSkillTiming` 方法透過計算字串的 Hash 值來快速匹配（`ComputeStringHash`），上面的列表是從該方法中所有的 `timing == "字串"` 比較語句中提取的。
