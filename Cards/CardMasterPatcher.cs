using Cute;
using HarmonyLib;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.InputSystem;
using Wizard;
using Wizard.Battle.Resource;
using Wizard.Battle.View.Vfx;

namespace Shadowbus
{
    public class CardParameterPatch
    {
        private static readonly HashSet<string> VariantIdentityFields = new HashSet<string>
        {
            nameof(CardParameter.CardId),
            nameof(CardParameter.IsFoil),
            nameof(CardParameter.CardHashId)
        };

        public bool newCard = false;
        public int cardId = 0;
        public int templateCardId;
        // Optional. A normal or foil CardId from the original game whose foil
        // material is used as this card's visual-effect template.
        public int? foilEffectCardId;
        // Optional artwork borrowing, one slot at a time. Each value is a card id
        // from the original game whose card face this card uses for that slot;
        // absent or 0 keeps the engine's own resolution.
        //   normalArtCardId    - face shown before evolution (follower art)
        //   evolutionArtCardId - face shown after evolution ("<id>1_M")
        //   spellArtCardId     - spell/amulet face, i.e. 咒术 and 魔法阵 art; both
        //                        come from the same material set and only the card's
        //                        own CharType decides how it is drawn
        // A slot may also be borrowed across card kinds: a follower card can use a
        // spell/amulet face and the other way round, because the material is fetched
        // from the bundle the source card actually lives in.
        // Foil (闪卡) is not a separate face here - it is the foil material of
        // foilEffectCardId above.
        public int? normalArtCardId;
        public int? evolutionArtCardId;
        public int? spellArtCardId;
        // Which face of the SOURCE card each slot takes. Leaving one out keeps that
        // slot in step with the card's own stage (normal slot -> source normal face,
        // evolved slot -> source evolved face), which is what plain borrowing did.
        // Setting one decouples the two, so the source face may come from the other
        // stage: "normalArtFromEvolved": true puts the source's EVOLVED face on this
        // card's normal side, and "evolutionArtFromEvolved": false puts the source's
        // NORMAL face on this card's evolved side.
        public bool? normalArtFromEvolved;
        public bool? evolutionArtFromEvolved;
        public bool? spellArtFromEvolved;
        public Dictionary<string, bool> boolFields = [];
        public Dictionary<string, int> intFields = [];
        // Single-valued float CardParameter properties (SummonTime, EvolTime, ...).
        // intFields is Int32-only and the string group assigns raw strings, so these
        // had no usable JSON channel at all before.
        public Dictionary<string, float> floatFields = [];
        // Optional. Lets this card play another card's voice.
        // Voices live in one ACB per card id ("v/vo_<cardId>.acb") and the game
        // only ever loads the card's own bank, so a cross-id voice entry would
        // otherwise point at a bank that was never loaded and stay silent.
        // Every entry is a voice id as written in the master voice columns
        // (PlayVoice/EvoVoice/AtkVoice/DestroyVoice/SkillVoice), for example
        // "125641030_4"; only the part before the first '_' matters, because the
        // game itself derives the bank name that way. Listing "125641030" and
        // "125641030_4" loads the same bank. Missing or empty loads nothing extra.
        public string[] extraVoiceIds = [];
        public Dictionary<string, int[]> intArrayFields = [];
        public Dictionary<string, string> stringChangeFields = [];
        public Dictionary<string, string> stringAppendFields = [];
        public Dictionary<string, string[]> stringArrayFields = [];
        public Dictionary<string, string> localizationFields = [];
        public AttackEffectParameterPatch attackEffectFields = new AttackEffectParameterPatch();
        // Optional. Borrow another card's EFFECTS (VFX + SE), the same way
        // normalArtCardId borrows artwork and extraVoiceIds borrows voice banks.
        // Everything the game needs to *show* an ability - the effect prefab name,
        // its SE cue, how it moves, how long it plays - is read straight off the
        // source card, so a mod card can look and sound like an official one
        // without anyone having to type effect names by hand.
        //
        //   effectBorrowCardId  - everything below at once (summon/evolve/attack/skill)
        //   summonEffectCardId  - summon + destroy effect/SE, SummonEffectType/MoveType, SummonTime
        //   evolveEffectCardId  - evolve effect/SE, EvoEffectType, EvolTime
        //   attackEffectCardId  - the whole AtkEffectParameter (effect/SE/move/engine/time)
        //   skillEffectCardId   - every Skill*/EvoSkill* effect+SE array and SkillVoice
        //
        // The per-slot fields are applied after effectBorrowCardId, and the patch's own
        // string/array fields are applied after all of them, so the most specific
        // declaration always wins. Borrowed effect bundles (effect_<name>.unity3d) and
        // SE banks (s/<se>.acb) are loaded automatically - without that the names would
        // point at assets nothing ever loaded and the ability would play silently.
        public int? effectBorrowCardId;
        public int? summonEffectCardId;
        public int? evolveEffectCardId;
        public int? attackEffectCardId;
        public int? skillEffectCardId;
        public int? destroyEffectCardId;
        // Optional. Local audio files inside the card's own folder, used as this card's
        // voices. Applied right after PatchTemplate, because the cue names it produces are
        // written straight onto the card's voice fields.
        public CardVoiceFilePatch voiceFiles;
        // Optional. Local artwork files inside the card's own folder. Names are free;
        // without it the folder's conventional card.png / card_evo.png are used.
        public CardImageFilePatch imageFiles;

        public void PatchTemplate(CardParameter card, bool preserveVariantIdentity = false)
        {
            if (card == null)
            {
                Plugin.Logger.LogWarning($"模板 {templateCardId} 的卡为空，无法打补丁");
                return;
            }

            ApplyFields(card, boolFields, preserveVariantIdentity);
            ApplyFields(card, intFields, preserveVariantIdentity);
            ApplyFields(card, floatFields, preserveVariantIdentity);
            ApplyIntArrayFields(card, preserveVariantIdentity);
            ApplyFields(card, stringChangeFields, preserveVariantIdentity);

            if (stringAppendFields != null)
            {
                foreach (var kvp in stringAppendFields)
                {
                    TrySetProperty(card, kvp.Key, property =>
                    {
                        string oldValue = (string)property.GetValue(card);
                        return (oldValue ?? string.Empty) + kvp.Value;
                    }, preserveVariantIdentity);
                }
            }

            if (stringArrayFields != null)
            {
                foreach (var kvp in stringArrayFields)
                {
                    string[] value = kvp.Value == null ? null : (string[])kvp.Value.Clone();
                    TrySetProperty(card, kvp.Key, _ => value, preserveVariantIdentity);
                }
            }

            ApplyAttackEffectFields(card);

            if (localizationFields != null)
            {
                foreach (var kvp in localizationFields)
                {
                    if (!string.IsNullOrEmpty(kvp.Value))
                    {
                        CardMasterPatcher.CustomLocalization[$"{card.CardId}_{kvp.Key}"] = kvp.Value;
                    }
                }
            }
        }

        private void ApplyAttackEffectFields(CardParameter card)
        {
            if (attackEffectFields == null || card?.AtkEffectParameter == null)
            {
                return;
            }

            if (attackEffectFields.effectPath != null)
            {
                card.AtkEffectParameter._effectPath = ToStringPairList(attackEffectFields.effectPath);
            }

            if (attackEffectFields.se != null)
            {
                card.AtkEffectParameter._se = ToStringPairList(attackEffectFields.se);
            }

            if (attackEffectFields.moveType != null)
            {
                card.AtkEffectParameter._moveType = ToPairList(
                    attackEffectFields.moveType,
                    value => ParseEnum(value, EffectMgr.MoveType.NONE));
            }

            if (attackEffectFields.effectEnginType != null)
            {
                card.AtkEffectParameter._effectEnginType = ToPairList(
                    attackEffectFields.effectEnginType,
                    value => ParseEnum(value, EffectMgr.EngineType.NONE));
            }

            if (attackEffectFields.time != null)
            {
                card.AtkEffectParameter._time = ToPairList(attackEffectFields.time, value => value);
            }
        }

        private void ApplyIntArrayFields(
            CardParameter card,
            bool preserveVariantIdentity)
        {
            if (intArrayFields == null)
            {
                return;
            }

            foreach (var kvp in intArrayFields)
            {
                TrySetProperty(
                    card,
                    kvp.Key,
                    property => ConvertIntArrayValue(property.PropertyType, kvp.Value),
                    preserveVariantIdentity);
            }
        }

        private static object ConvertIntArrayValue(Type propertyType, int[] values)
        {
            values = values ?? Array.Empty<int>();
            Type elementType;
            if (propertyType.IsArray)
            {
                elementType = propertyType.GetElementType();
                Array array = Array.CreateInstance(elementType, values.Length);
                for (int index = 0; index < values.Length; index++)
                {
                    array.SetValue(ConvertIntValue(values[index], elementType), index);
                }
                return array;
            }

            if (propertyType.IsGenericType &&
                propertyType.GetGenericTypeDefinition() == typeof(List<>))
            {
                elementType = propertyType.GetGenericArguments()[0];
                System.Collections.IList list =
                    (System.Collections.IList)Activator.CreateInstance(propertyType);
                foreach (int value in values)
                {
                    list.Add(ConvertIntValue(value, elementType));
                }
                return list;
            }

            throw new InvalidOperationException(
                $"Property type '{propertyType}' is not an integer array or list.");
        }

        private static object ConvertIntValue(int value, Type targetType)
        {
            return targetType.IsEnum
                ? Enum.ToObject(targetType, value)
                : Convert.ChangeType(value, targetType);
        }

        private static List<string> ToStringPairList(IEnumerable<string> values)
        {
            List<string> list = values == null
                ? new List<string>()
                : values.Select(value => value ?? string.Empty).ToList();
            if (list.Count == 0)
            {
                return new List<string> { string.Empty, string.Empty };
            }

            if (list.Count == 1)
            {
                list.Add(list[0]);
            }
            else if (list.Count > 2)
            {
                list = list.Take(2).ToList();
            }

            return list;
        }

        private static List<TOut> ToPairList<TIn, TOut>(IEnumerable<TIn> values, Func<TIn, TOut> converter)
        {
            List<TOut> list = values == null
                ? new List<TOut>()
                : values.Select(converter).ToList();
            if (list.Count == 0)
            {
                return new List<TOut> { default(TOut), default(TOut) };
            }

            if (list.Count == 1)
            {
                list.Add(list[0]);
            }
            else if (list.Count > 2)
            {
                list = list.Take(2).ToList();
            }

            return list;
        }

        private static T ParseEnum<T>(string value, T fallback) where T : struct
        {
            if (string.IsNullOrEmpty(value))
            {
                return fallback;
            }

            if (int.TryParse(value, out int number))
            {
                return (T)Enum.ToObject(typeof(T), number);
            }

            return Enum.TryParse(value, true, out T parsed) ? parsed : fallback;
        }

        private void ApplyFields<T>(
            CardParameter card,
            Dictionary<string, T> fields,
            bool preserveVariantIdentity)
        {
            if (fields == null)
            {
                return;
            }

            foreach (var kvp in fields)
            {
                TrySetProperty(card, kvp.Key, property => ConvertValue(property, kvp.Value),
                    preserveVariantIdentity);
            }
        }

        private void TrySetProperty(
            CardParameter card,
            string propertyName,
            Func<PropertyInfo, object> valueFactory,
            bool preserveVariantIdentity)
        {
            if (preserveVariantIdentity && VariantIdentityFields.Contains(propertyName))
            {
                return;
            }

            try
            {
                PropertyInfo property = AccessTools.Property(typeof(CardParameter), propertyName);
                if (property == null || !property.CanWrite)
                {
                    Plugin.Logger.LogWarning(
                        $"CardParameter 属性 '{propertyName}' 不存在或只读，跳过");
                    return;
                }

                property.SetValue(card, valueFactory(property));
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError(
                    $"给卡 {card.CardId} 打补丁属性 '{propertyName}' 出错：{e.Message}");
            }
        }

        private static object ConvertValue<T>(PropertyInfo property, T value)
        {
            if (property.PropertyType.IsEnum && value is int enumValue)
            {
                return Enum.ToObject(property.PropertyType, enumValue);
            }

            if (value == null)
            {
                return null;
            }

            Type targetType = property.PropertyType;
            if (targetType.IsAssignableFrom(value.GetType()))
            {
                return value;
            }

            // CardParameter owns Single fields (SummonTime / EvolTime / ...). An Int32
            // coming from intFields was widened by SetValue itself, but a raw string
            // from stringChangeFields threw
            // "Object of type 'System.String' cannot be converted to type 'System.Single'".
            // Convert explicitly so numeric text can drive numeric properties.
            try
            {
                return Convert.ChangeType(value, targetType, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return value;
            }
        }

        public void ConvertFrom(CardParameter original)
        {
            PropertyInfo[] properties = typeof(CardParameter).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            templateCardId = original.CardId;
            foreach (PropertyInfo property in properties)
            {
                if (!property.CanWrite||!property.CanRead || property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                if (property.Name == "CardId")
                {
                    continue;
                }

                object value = property.GetValue(original);
                Type propType = property.PropertyType;

                if (propType == typeof(int))
                {
                    this.intFields[property.Name] = (int)value;
                }
                else if (propType == typeof(float))
                {
                    this.floatFields[property.Name] = (float)value;
                }
                else if (propType == typeof(bool))
                {
                    this.boolFields[property.Name] = (bool)value;
                }
                else if (propType == typeof(string))
                {
                    if (value != null)
                    {
                        this.stringChangeFields[property.Name] = (string)value;
                    }
                }
                else if (propType == typeof(string[]))
                {
                    if (value != null)
                    {
                        this.stringArrayFields[property.Name] = (string[])value;
                    }
                }
                else if (TryConvertIntArray(propType, value, out int[] intArray))
                {
                    this.intArrayFields[property.Name] = intArray;
                }
                else if (propType.IsEnum)
                {
                    this.intFields[property.Name] = (int)value;
                }
            }

            if (original.AtkEffectParameter != null)
            {
                this.attackEffectFields = new AttackEffectParameterPatch
                {
                    effectPath = new[]
                    {
                        original.AtkEffectParameter.GetEffectPath(false),
                        original.AtkEffectParameter.GetEffectPath(true)
                    },
                    se = new[]
                    {
                        original.AtkEffectParameter.GetSe(false),
                        original.AtkEffectParameter.GetSe(true)
                    },
                    moveType = new[]
                    {
                        original.AtkEffectParameter.GetMoveType(false).ToString(),
                        original.AtkEffectParameter.GetMoveType(true).ToString()
                    },
                    effectEnginType = new[]
                    {
                        original.AtkEffectParameter.GetEffectEnginType(false).ToString(),
                        original.AtkEffectParameter.GetEffectEnginType(true).ToString()
                    },
                    time = new[]
                    {
                        original.AtkEffectParameter.GetTime(false),
                        original.AtkEffectParameter.GetTime(true)
                    }
                };
            }
        }

        private static bool TryConvertIntArray(
            Type propertyType,
            object value,
            out int[] result)
        {
            Type elementType = null;
            if (propertyType.IsArray)
            {
                elementType = propertyType.GetElementType();
            }
            else if (propertyType.IsGenericType &&
                propertyType.GetGenericTypeDefinition() == typeof(List<>))
            {
                elementType = propertyType.GetGenericArguments()[0];
            }

            if (elementType == null ||
                (!elementType.IsEnum && elementType != typeof(int)))
            {
                result = null;
                return false;
            }

            if (value == null)
            {
                result = Array.Empty<int>();
                return true;
            }

            result = ((System.Collections.IEnumerable)value)
                .Cast<object>()
                .Select(Convert.ToInt32)
                .ToArray();
            return true;
        }
    }



    /// <summary>
    /// The game's attack effect data is stored in a nested AttackEffectParameter
    /// rather than as writable CardParameter properties. Keep it as a small,
    /// human-editable pair of normal/evolved values in the patch JSON.
    /// </summary>
    public class AttackEffectParameterPatch
    {
        public string[] effectPath;
        public string[] se;
        public string[] moveType;
        public string[] effectEnginType;
        public float[] time;
    }
    public class CardMasterPatcher
    {

        // ------------------------------------------------------------ 借来的特效（VFX + SE）
        //
        // 和借卡图（normalArtCardId）、借语音库（extraVoiceIds）一个思路：在 json 里写一个
        // 来源卡号，插件把引擎真正要用的那套字段整组抄过来（特效名、SE 名、移动方式、
        // 引擎类型、时长），再把来源卡的 effect_<名字>.unity3d 挂进预载清单 ——
        // 不挂的话那些名字指向的包谁都没加载过，技能就是「静默无特效」
        // （引擎只是取不到 GameObject，不报错、不崩）。
        //
        //   effectBorrowCardId  → 下面全部
        //   summonEffectCardId  → SummonEffectPath / SummonSePath / SummonMoveType /
        //                         SummonEffectType / SummonTime
        //   destroyEffectCardId → DestroyEffectPath（破坏演出没有 SE 字段）
        //   evolveEffectCardId  → EvolEffectPath / EvolSePath / EvoEffectType / EvolTime
        //   attackEffectCardId  → AtkEffectParameter（_effectPath/_se/_moveType/
        //                         _effectEnginType/_time，普通 + 进化两套）
        //   skillEffectCardId   → SkillEffectPath / SkillSe / SkillMoveType /
        //                         SkillEffectEnginType / SkillEffectTime /
        //                         SkillEffectTargetType 以及对应的 EvoSkill* 六项
        //
        // 只管「演出」。技能本身（Skill / SkillTiming / SkillCondition / SkillTarget /
        // SkillOption / SkillPreprocess）不在这里借 —— 那是效果逻辑。
        private static readonly string[] SummonEffectFieldNames =
        {
            nameof(CardParameter.SummonEffectPath),
            nameof(CardParameter.SummonSePath),
            nameof(CardParameter.SummonMoveType),
            nameof(CardParameter.SummonEffectType),
            nameof(CardParameter.SummonTime)
        };

        private static readonly string[] DestroyEffectFieldNames =
        {
            nameof(CardParameter.DestroyEffectPath)
        };

        private static readonly string[] EvolveEffectFieldNames =
        {
            nameof(CardParameter.EvolEffectPath),
            nameof(CardParameter.EvolSePath),
            nameof(CardParameter.EvoEffectType),
            nameof(CardParameter.EvolTime)
        };

        private static readonly string[] AttackEffectFieldNames =
        {
            nameof(CardParameter.AtkEffectParameter)
        };

        private static readonly string[] SkillEffectFieldNames =
        {
            nameof(CardParameter.SkillEffectPath),
            nameof(CardParameter.SkillSe),
            nameof(CardParameter.SkillMoveType),
            nameof(CardParameter.SkillEffectEnginType),
            nameof(CardParameter.SkillEffectTime),
            nameof(CardParameter.SkillEffectTargetType),
            nameof(CardParameter.EvoSkillEffectPath),
            nameof(CardParameter.EvoSkillSe),
            nameof(CardParameter.EvoSkillMoveType),
            nameof(CardParameter.EvoSkillEffectEnginType),
            nameof(CardParameter.EvoSkillEffectTime),
            nameof(CardParameter.EvoSkillEffectTargetType)
        };

        /// <summary>借用登记：目标卡号 → 要加载的特效包 / SE 库。</summary>
        private sealed class BorrowedEffectResources
        {
            public readonly HashSet<string> EffectBundles =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public readonly HashSet<string> SeBanks =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly Dictionary<int, BorrowedEffectResources> BorrowedEffectsByCardId =
            new Dictionary<int, BorrowedEffectResources>();

        private static readonly HashSet<string> BorrowedEffectWarnings = [];

        private static bool BorrowedEffectBundlesRequestedInGroup;

        /// <summary>
        /// 按 <paramref name="patch"/> 的声明，把来源卡的特效/音效字段抄到 <paramref name="target"/>。
        /// 必须在 <c>PatchTemplate</c> **之前**调用：抄完再由 json 自己写的字段覆盖，
        /// 「明确写的」永远赢过「借来的」。
        /// </summary>
        internal static void ApplyBorrowedEffects(
            CardParameterPatch patch,
            CardParameter target,
            CardMaster master)
        {
            if (patch == null || target == null || master == null)
            {
                return;
            }

            // 先整套（effectBorrowCardId），再逐槽位；越具体的越晚抄。
            BorrowEffectFields(patch, target, master, patch.effectBorrowCardId, "all",
                SummonEffectFieldNames, DestroyEffectFieldNames, EvolveEffectFieldNames,
                AttackEffectFieldNames, SkillEffectFieldNames);
            BorrowEffectFields(patch, target, master, patch.summonEffectCardId, "summon",
                SummonEffectFieldNames);
            BorrowEffectFields(patch, target, master, patch.destroyEffectCardId, "destroy",
                DestroyEffectFieldNames);
            BorrowEffectFields(patch, target, master, patch.evolveEffectCardId, "evolve",
                EvolveEffectFieldNames);
            BorrowEffectFields(patch, target, master, patch.attackEffectCardId, "attack",
                AttackEffectFieldNames);
            BorrowEffectFields(patch, target, master, patch.skillEffectCardId, "skill",
                SkillEffectFieldNames);
        }

        private static void BorrowEffectFields(
            CardParameterPatch patch,
            CardParameter target,
            CardMaster master,
            int? sourceCardId,
            string label,
            params string[][] fieldGroups)
        {
            if (!sourceCardId.HasValue || sourceCardId.Value <= 0)
            {
                return;
            }

            if (sourceCardId.Value == target.CardId)
            {
                WarnBorrowedEffectOnce(
                    $"self:{target.CardId}:{label}",
                    $"卡 {target.CardId} 不能借用自身效果（{label}）；已忽略");
                return;
            }

            CardParameter source;
            try
            {
                source = master.GetCardParameterFromId(sourceCardId.Value);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[CardEffect] 卡 {target.CardId} 读取效果来源 {sourceCardId.Value} 失败：{exception.Message}");
                return;
            }

            if (source == null)
            {
                WarnBorrowedEffectOnce(
                    $"missing:{target.CardId}:{label}:{sourceCardId.Value}",
                    $"卡 {target.CardId} 借用了不存在的效果来源 {sourceCardId.Value}");
                return;
            }

            // 深拷贝一份当「捐赠者」：里面的数组/嵌套对象都是新副本，抄给目标卡之后
            // 不会和来源卡共享可变状态（来源多半是原版卡，被改坏就麻烦了）。
            CardParameter donor;
            try
            {
                donor = CardParameterCloner.DeepClone(source);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[CardEffect] 卡 {target.CardId} 克隆效果来源 {sourceCardId.Value} 失败：{exception.Message}");
                return;
            }

            int copied = 0;
            foreach (string[] group in fieldGroups)
            {
                foreach (string fieldName in group)
                {
                    if (CopyEffectField(donor, target, fieldName))
                    {
                        copied++;
                    }
                }
            }

            if (copied == 0)
            {
                return;
            }

            CollectBorrowedEffectResources(donor, target.CardId);
            Plugin.Logger.LogInfo(
                $"[CardEffect] 卡 {target.CardId} 从 {sourceCardId.Value} 借用了 {label} 效果 " +
                $"（{copied} 个字段）。");
        }

        private static bool CopyEffectField(CardParameter donor, CardParameter target, string fieldName)
        {
            PropertyInfo property = typeof(CardParameter).GetProperty(
                fieldName,
                BindingFlags.Instance | BindingFlags.Public);
            if (property == null || !property.CanRead || !property.CanWrite)
            {
                WarnBorrowedEffectOnce(
                    $"field:{fieldName}",
                    $"CardParameter 没有可写属性 '{fieldName}'；该效果字段已跳过");
                return false;
            }

            try
            {
                property.SetValue(target, property.GetValue(donor));
                return true;
            }
            catch (Exception exception)
            {
                WarnBorrowedEffectOnce(
                    $"copy:{fieldName}",
                    $"无法复制效果字段 '{fieldName}'：{exception.Message}");
                return false;
            }
        }

        /// <summary>把抄过来的特效名 / SE 名登记成「要加载的东西」。</summary>
        private static void CollectBorrowedEffectResources(CardParameter donor, int targetCardId)
        {
            if (donor == null || targetCardId <= 0)
            {
                return;
            }

            if (!BorrowedEffectsByCardId.TryGetValue(targetCardId, out BorrowedEffectResources resources))
            {
                resources = new BorrowedEffectResources();
                BorrowedEffectsByCardId[targetCardId] = resources;
            }

            AddEffectBundle(resources, donor.SummonEffectPath);
            AddEffectBundle(resources, donor.DestroyEffectPath);
            AddEffectBundles(resources, donor.EvolEffectPath);
            AddEffectBundles(resources, donor.SkillEffectPath);
            AddEffectBundles(resources, donor.EvoSkillEffectPath);

            AddSeBank(resources, donor.SummonSePath);
            AddSeBanks(resources, donor.EvolSePath);
            AddSeBanks(resources, donor.SkillSe);
            AddSeBanks(resources, donor.EvoSkillSe);

            CardParameter.AttackEffectParameter attack = donor.AtkEffectParameter;
            if (attack != null)
            {
                AddEffectBundles(resources, attack._effectPath);
                AddSeBanks(resources, attack._se);
            }
        }

        private static void AddEffectBundles(BorrowedEffectResources resources, IEnumerable<string> names)
        {
            if (names == null)
            {
                return;
            }

            foreach (string name in names)
            {
                AddEffectBundle(resources, name);
            }
        }

        private static void AddEffectBundle(BorrowedEffectResources resources, string effectName)
        {
            // 引擎就是这么拼的：GetAssetTypePath(name, Effect2D /*37*/, isfetch:false)
            // → "effect_" + name.ToLower() + ".unity3d"（对象路径是 Effect/Effects/<name>）。
            if (resources == null || string.IsNullOrEmpty(effectName))
            {
                return;
            }

            resources.EffectBundles.Add("effect_" + effectName.Trim().ToLowerInvariant() + ".unity3d");
        }

        private static void AddSeBanks(BorrowedEffectResources resources, IEnumerable<string> names)
        {
            if (names == null)
            {
                return;
            }

            foreach (string name in names)
            {
                AddSeBank(resources, name);
            }
        }

        private static void AddSeBank(BorrowedEffectResources resources, string seName)
        {
            // 战斗特效的 SE 和特效分开打包：BattleResourceMgr.LoadEffectBattle 会把
            // "s/<se>.acb" 一起塞进加载清单（随从的进化 SE 同理）。
            if (resources == null || string.IsNullOrEmpty(seName))
            {
                return;
            }

            resources.SeBanks.Add("s/" + seName.Trim() + ".acb");
        }

        private static void WarnBorrowedEffectOnce(string key, string message)
        {
            if (BorrowedEffectWarnings.Add(key))
            {
                Plugin.Logger.LogWarning($"[CardEffect] {message}");
            }
        }
        public static Dictionary<int,CardParameter> CardParameterBackup = [];
        public static Dictionary<string, string> CustomLocalization = [];
        private static readonly Dictionary<int, FoilEffectBinding>
            FoilEffectsByTargetResourceId = [];
        private static readonly Dictionary<int, HashSet<int>>
            SourceBundleResourcesByTargetBundleResourceId = [];
        private static readonly Dictionary<int, ResourcesManager.AssetLoadPathType>
            TargetBundleMaterialTypes = [];
        private static readonly HashSet<int> DisabledFoilEffectResourceIds = [];
        private static readonly HashSet<string> FoilEffectWarnings = [];
        private static readonly HashSet<Material> GeneratedCardMaterials = [];
        // 同一张卡（同一个变体、同一个模板、同一张贴图）的材质只生成一次。以前每次取
        // 卡面都 Instantiate 一个新材质，在卡组编辑里反复重画就会一路堆下去，把内存和
        // 贴图都吊住。键里带模板和贴图的实例号，所以换了模板/贴图不会拿到旧的。
        private static readonly Dictionary<string, Material> CardMaterialCache =
            new Dictionary<string, Material>(StringComparer.Ordinal);

        // cardId -> extra voice bank ACB paths ("v/vo_<cardId>.acb") declared by
        // that card's patch. Filled while the CardMaster patches are applied and
        // consumed by the voice-loading hooks below.
        private static readonly Dictionary<int, List<string>> ExtraVoiceAcbPathsByCardId = [];
        // Banks already requested in the current battle. Trying to load the same
        // ACB on every attack/destroy would spam the loader, so each bank is
        // requested once; a battle start clears this set again.
        private static readonly HashSet<string> LoadedExtraVoiceAcbs =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Target resource id -> per-slot artwork sources. The engine resolves every
        // card face through ResourcesManager.FindCardMaterial(targetResourceCardId,
        // ...), so a single entry here can redirect the face of one card without
        // touching anything else, as long as the target resource id belongs to that
        // card alone.
        private static readonly Dictionary<int, ArtSlotBinding> ArtSlotsByTargetResourceId = [];
        // Bundle type each target resource id uses, needed to recognise the target
        // bundle while the game preloads assets.
        private static readonly Dictionary<int, ResourcesManager.AssetLoadPathType>
            ArtSlotTargetBundleTypes = [];
        // Source bundles already requested in this scene, so the artwork load is not
        // repeated for every lookup.
        private static readonly HashSet<string> RequestedArtSourceBundles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ArtSlotWarnings = [];

        /// <summary>
        /// 材质号 → **实测**取到它的那个 AssetLoadPathType。用来纠正包内的对象路径。
        ///
        /// 剧情抉择卡（技巧/秘术）在原版数据里自相矛盾：卡是法术，卡表却让它借用一张
        /// **随从/护符**的图。战斗里 <c>CardTemplate.DynamicSetupSpellObjMaterials</c> 于是按
        /// <c>SpellCardMaterial(35)</c> 去拼 <c>Card/Spell/Materials/&lt;材质号&gt;_M</c>，
        /// 而那个材质物理上躺在 <c>Card/Field/Materials/</c> 下 —— 取不到 → 手牌透明。
        ///
        /// 靠 charType 猜目录是不行的（实测：龙蛋 104412010 charType=FIELD，材质却在 spell 目录），
        /// 所以这里只记「哪次查询真的拿到了材质」，再把对象路径按它纠正。
        ///
        /// **记录源必须是实测结果**（<c>AssetManager.LoadObject</c> 里真正命中的那条路径），
        /// 不能是调用方声明的 <c>type</c>：`FindCardMaterial` 对 ≥10 位的材质号**无视传进来的 type**，
        /// 一律按 <c>Card/Field/Materials/</c> 拼路径，所以「按声明记」会把实际躺在 field 目录的
        /// 材质记成 spell。记错的后果不是"没纠正"，而是**把本来正确的请求改坏**：
        /// 实测 <c>1214410311_M</c> / <c>1215410311_M</c>（剧情「肃清」系列抉择卡的卡面）
        /// 两张手牌因此变紫红（<c>Assets</c> 里它们的包只有 <c>card/field/materials/</c>，
        /// 被改去 spell 目录后 <c>LoadObject</c> 找不到 → 没有材质 = 品红）。
        /// </summary>
        private static readonly Dictionary<string, ResourcesManager.AssetLoadPathType> MaterialKindByMaterialId =
            new Dictionary<string, ResourcesManager.AssetLoadPathType>(StringComparer.Ordinal);

        /// <summary>位置相关的诊断只打一次。</summary>
        private static readonly HashSet<string> MaterialPathFixWarnings = [];

        /// <summary>卡面包里放卡面材质的两种目录（field = 随从/护符，spell = 法术）。</summary>
        private const string CardFieldMaterialFolder = "card/field/materials/";

        private const string CardSpellMaterialFolder = "card/spell/materials/";

        /// <summary>正在用「另一个目录」重试同一次卡面查找，防止重试再触发重试（无限递归）。</summary>
        [ThreadStatic]
        private static bool IsRetryingCardMaterialObject;

        /// <summary>「按另一个目录找回卡面」的诊断只打一次。</summary>
        private static readonly HashSet<string> MaterialFolderFallbackLog = [];

        /// <summary>
        /// 抉择卡（技巧/秘术/奥义）的卡面材质：材质号 → 材质。只记引擎自己按
        /// <c>choiceBrave=true</c> 取过图的那批 —— 这正是"这批卡"最可靠的判据，
        /// 不用卡号段去猜（猜错会把对手手牌/背面卡也掀开）。
        /// </summary>
        private static readonly Dictionary<string, Material> ChoiceFaceMaterials =
            new Dictionary<string, Material>(StringComparer.Ordinal);

        /// <summary>已经修过（补材质/网格/图层）的「时机 + 材质号」。</summary>
        private static readonly HashSet<string> AttachedChoiceFaceLog = [];

        private static readonly HashSet<int> DisabledArtSlotResourceIds = [];
        // Bundles pulled in by the on-demand fallback in GetArtSlotMaterial. Kept
        // apart from RequestedArtSourceBundles so a bundle the preload path already
        // asked for can still be retried if it turns out not to be resident.
        //
        // Requested and Loaded are deliberately two sets: starting the load is
        // asynchronous, so the lookup that follows it can only succeed once the
        // bundle is really in memory. Marking a bundle "done" the moment the request
        // went out is what left a card blank until the UI happened to ask again.
        private static readonly HashSet<string> ArtSourceBundlesRequestedOnDemand =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ArtSourceBundlesLoadedOnDemand =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool IsLoadingArtSourceBundle;
        // Set once the borrowed-art bundles have been appended to an asset group, so
        // the relaxed guard in the preload hook only fires on the first such load.
        private static bool ArtSourceBundlesRequestedInGroup;

        [ThreadStatic]
        private static bool IsResolvingFoilEffectTemplate;

        // Guards the artwork rescue below, which goes back into FindCardMaterial.
        [ThreadStatic]
        private static bool IsResolvingArtworkFallback;

        private sealed class FoilEffectBinding
        {
            public int TargetFoilCardId;
            public int TargetResourceCardId;
            public int SourceFoilCardId;
            public int SourceFoilResourceCardId;
            public int SourceNormalResourceCardId;
        }

        private sealed class FoilEffectRequest
        {
            public int TargetCardId;
            public int SourceCardId;
        }

        private sealed class ArtSlotRequest
        {
            public int CardId;
            public CardParameterPatch Patch;

            public static bool DeclaresAnySlot(CardParameterPatch patch)
            {
                return patch != null &&
                    (patch.normalArtCardId.GetValueOrDefault() != 0 ||
                     patch.evolutionArtCardId.GetValueOrDefault() != 0 ||
                     patch.spellArtCardId.GetValueOrDefault() != 0);
            }
        }

        // One resolved artwork source: the resource id whose material set the slot
        // draws from, plus the bundle that resource id lives in. The bundle is not
        // always the one the target card would use, which is what makes borrowing a
        // spell/amulet face onto a follower (and the other way round) work.
        private sealed class ArtSlotBinding
        {
            public int TargetResourceCardId;
            public int OwnerCardId;
            public int NormalResourceCardId;
            public ResourcesManager.AssetLoadPathType NormalBundleType;
            // Stage of the SOURCE face each slot draws from. Kept apart from the
            // stage of this card so a slot can borrow across stages.
            public bool NormalSourceEvolved;
            public int EvolutionResourceCardId;
            public ResourcesManager.AssetLoadPathType EvolutionBundleType;
            public bool EvolutionSourceEvolved;
            public int SpellResourceCardId;
            public ResourcesManager.AssetLoadPathType SpellBundleType;
            public bool SpellSourceEvolved;
        }

        private static readonly ConditionalWeakTable<CardParameter, RuntimeCardText>
            RuntimeCardTexts = new ConditionalWeakTable<CardParameter, RuntimeCardText>();

        private sealed class RuntimeCardText
        {
            public string CardName;
            public string TribeName;
            public string SkillDescription;
            public string EvoSkillDescription;
            public string Description;
            public string EvoDescription;
        }

        public static void SetRuntimeCardText(
            CardParameter parameter,
            string cardName,
            string tribeName,
            string skillDescription,
            string evoSkillDescription,
            string description,
            string evoDescription)
        {
            if (parameter == null)
            {
                return;
            }

            RuntimeCardTexts.Remove(parameter);
            RuntimeCardTexts.Add(parameter, new RuntimeCardText
            {
                CardName = cardName,
                TribeName = tribeName,
                SkillDescription = skillDescription,
                EvoSkillDescription = evoSkillDescription,
                Description = description,
                EvoDescription = evoDescription
            });
        }


        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.CardName), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_CardName_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.CardName;
                return false;
            }

            var id = __instance.CardId;
            var key = $"{id}_CardName";
            if (CustomLocalization.TryGetValue(key, out string result)) {
                
                __result = result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.TribeName), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_TribeName_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.TribeName;
                return false;
            }

            // TribeName has no setter and the engine derives it from the template's
            // _tribeNameId, so a card the game's localisation table has never heard of
            // renders an empty type line. localizationFields stores its text under the
            // same "<cardId>_<field>" key as every other field, so read it here too -
            // the siblings below have always done this, this getter simply was missed.
            var id = __instance.CardId;
            var key = $"{id}_TribeName";
            if (CustomLocalization.TryGetValue(key, out string result))
            {

                __result = result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.SkillDescription), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_SkillDescription_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.SkillDescription;
                return false;
            }

            var id = __instance.CardId;
            var key = $"{id}_SkillDescription";
            if (CustomLocalization.TryGetValue(key, out string result))
            {

                __result = result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.EvoSkillDescription), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_EvoSkillDescription_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.EvoSkillDescription;
                return false;
            }

            var id = __instance.CardId;
            var key = $"{id}_EvoSkillDescription";
            if (CustomLocalization.TryGetValue(key, out string result))
            {

                __result = result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.Description), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_Description_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.Description;
                return false;
            }

            var id = __instance.CardId;
            var key = $"{id}_Description";
            if (CustomLocalization.TryGetValue(key, out string result))
            {

                __result = result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(CardParameter), nameof(CardParameter.EvoDescription), MethodType.Getter)]
        [HarmonyPrefix]
        public static bool CardParameter_EvoDescription_Get(ref CardParameter __instance, ref string __result)
        {
            if (RuntimeCardTexts.TryGetValue(__instance, out RuntimeCardText runtimeText))
            {
                __result = runtimeText.EvoDescription;
                return false;
            }

            var id = __instance.CardId;
            var key = $"{id}_EvoDescription";
            if (CustomLocalization.TryGetValue(key, out string result))
            {

                __result = result;
                return false;
            }
            return true;
        }


        public static void BackupCardMaster(CardMaster master)
        {
            Plugin.Logger.LogDebug("备份当前 CardMaster");
            IDictionary<int, CardParameter> masterDict = (IDictionary<int, CardParameter>)AccessTools.Field(typeof(CardMaster), "m_cardParameters").GetValue(master);
            CardParameterBackup.Clear();
            foreach (var kvp in masterDict)
            {
                CardParameterBackup.Add(kvp.Key, kvp.Value.Clone());
            }
        }
        public static void RevokeCardMasterPatches(CardMaster master = null)
        {
            Plugin.Logger.LogDebug("撤销 CardMaster 修改");
            master ??= CardMaster.GetInstanceForBattle();
            IDictionary<int, CardParameter> masterDict = (IDictionary<int, CardParameter>)AccessTools.Field(typeof(CardMaster), "m_cardParameters").GetValue(master);
            masterDict.Clear();
            CustomLocalization.Clear();
            ClearFoilEffectRegistry();
            LocalCardVoicePatches.Clear();
            ExtraVoiceAcbPathsByCardId.Clear();
            LoadedExtraVoiceAcbs.Clear();
            ArtSlotsByTargetResourceId.Clear();
            ArtSlotTargetBundleTypes.Clear();
            RequestedArtSourceBundles.Clear();
            ArtSourceBundlesRequestedOnDemand.Clear();
            ArtSourceBundlesLoadedOnDemand.Clear();
            PendingArtBundleLoads.Clear();
            BorrowedEffectsByCardId.Clear();
            BorrowedEffectWarnings.Clear();
            BorrowedEffectBundlesRequestedInGroup = false;
            CardMaterialCache.Clear();
            CardMaterialCacheOrder.Clear();
            ArtSourceBundlesRequestedInGroup = false;
            // The registries above are rebuilt from the patch files, so a resource that
            // was disabled by an earlier conflict has to become eligible again - that is
            // what makes fixing the JSON and reopening the deck list actually take effect.
            DisabledArtSlotResourceIds.Clear();
            ArtSlotWarnings.Clear();
            foreach (var kvp in CardParameterBackup)
            {
                masterDict.Add(kvp.Key,kvp.Value.Clone());
            }
        }

        private static void ClearFoilEffectRegistry()
        {
            FoilEffectsByTargetResourceId.Clear();
            SourceBundleResourcesByTargetBundleResourceId.Clear();
            TargetBundleMaterialTypes.Clear();
            DisabledFoilEffectResourceIds.Clear();
            FoilEffectWarnings.Clear();
            GeneratedCardMaterials.Clear();
            GeneratedCardMaterialOrder.Clear();
        }

        private static void WarnFoilEffectOnce(string key, string message)
        {
            if (FoilEffectWarnings.Add(key))
            {
                Plugin.Logger.LogWarning(message);
            }
        }

        // Turns the patch's extraVoiceIds into the voice bank paths that have to
        // be loaded on top of the card's own bank.
        // The in-play card mesh frames the artwork with the card's own texture tiling and
        // offset: UnitCardCreator and FieldCardCreator both push CardParameter.NormalTilling
        // and NormalOffset onto the artwork material as mainTextureScale/mainTextureOffset.
        // Those values are authored per card so that its own artwork sits correctly inside
        // the card frame. A card that borrows another card's face therefore has to borrow
        // these values as well - keeping the template's ones frames a different artwork and
        // shows only a magnified piece of the borrowed one.
        private static void InheritArtworkFraming(
            CardParameter target,
            CardParameterPatch patch,
            CardMaster master)
        {
            if (target == null || patch == null || master == null)
            {
                return;
            }

            CardParameter normalSource = ResolveArtSourceParameter(master, patch.normalArtCardId);
            if (normalSource != null)
            {
                // A cross-stage borrow takes its framing from the source's other stage.
                bool fromEvolved = patch.normalArtFromEvolved ?? false;
                target.NormalTilling = fromEvolved ? normalSource.EvolTilling : normalSource.NormalTilling;
                target.NormalOffset = fromEvolved ? normalSource.EvolOffset : normalSource.NormalOffset;
            }

            CardParameter evolutionSource = ResolveArtSourceParameter(master, patch.evolutionArtCardId) ?? normalSource;
            if (evolutionSource != null)
            {
                bool fromEvolved = patch.evolutionArtFromEvolved ?? true;
                target.EvolTilling = fromEvolved ? evolutionSource.EvolTilling : evolutionSource.NormalTilling;
                target.EvolOffset = fromEvolved ? evolutionSource.EvolOffset : evolutionSource.NormalOffset;
            }
        }

        private static CardParameter ResolveArtSourceParameter(CardMaster master, int? cardId)
        {
            if (!cardId.HasValue || cardId.Value <= 0)
            {
                return null;
            }

            return master.GetCardParameterFromId(cardId.Value);
        }

        private static void RegisterExtraVoices(int cardId, CardParameterPatch patch)
        {
            if (patch.extraVoiceIds == null || patch.extraVoiceIds.Length == 0 || cardId <= 0)
            {
                return;
            }

            List<string> paths = null;
            foreach (string voiceId in patch.extraVoiceIds)
            {
                if (string.IsNullOrEmpty(voiceId))
                {
                    continue;
                }

                // The game derives the bank name by cutting the voice id at the
                // first '_' (VoiceDictionaries.GetVoiceIDBeforeUnderBar), so
                // "125641030_4" and "125641030" both mean v/vo_125641030.acb.
                string bankId = voiceId.Trim().Split('_')[0];
                if (bankId.Length == 0)
                {
                    Plugin.Logger.LogWarning(
                        $"卡 {cardId} 的附加语音 id '{voiceId}' 不可用");
                    continue;
                }

                string path = "v/vo_" + bankId + ".acb";
                paths ??= [];
                if (!paths.Contains(path))
                {
                    paths.Add(path);
                }
            }

            if (paths == null)
            {
                return;
            }

            if (!ExtraVoiceAcbPathsByCardId.TryGetValue(cardId, out List<string> registered))
            {
                ExtraVoiceAcbPathsByCardId[cardId] = paths;
                Plugin.Logger.LogDebug(
                    $"卡 {cardId} 获得附加语音包：{string.Join(", ", paths)}");
                return;
            }

            foreach (string path in paths)
            {
                if (!registered.Contains(path))
                {
                    registered.Add(path);
                    Plugin.Logger.LogDebug($"卡 {cardId} 获得附加语音包：{path}");
                }
            }
        }

        // Runs on every voice use of a card. Only the first call per bank does
        // any work, and when no card declares extraVoiceIds the registry is empty
        // and this returns immediately.
        private static void EnsureExtraVoicesLoaded(int cardId)
        {
            if (cardId <= 0 || ExtraVoiceAcbPathsByCardId.Count == 0 ||
                !ExtraVoiceAcbPathsByCardId.TryGetValue(cardId, out List<string> paths))
            {
                return;
            }

            List<string> pending = null;
            foreach (string path in paths)
            {
                if (LoadedExtraVoiceAcbs.Add(path))
                {
                    pending ??= [];
                    pending.Add(path);
                }
            }

            if (pending == null)
            {
                return;
            }

            try
            {
                ResourcesManager resourcesManager = Toolbox.ResourcesManager;
                if (resourcesManager == null)
                {
                    foreach (string path in pending)
                    {
                        LoadedExtraVoiceAcbs.Remove(path);
                    }

                    return;
                }

                // Same call the game's own WaitLoadVoiceResourceVfx uses, so the
                // bank lands in the same atom cue sheet the card plays from.
                resourcesManager.StartCoroutine_LoadAssetGroupAsync(pending, null, true);
                Plugin.Logger.LogDebug(
                    $"为卡 {cardId} 加载附加语音包：{string.Join(", ", pending)}");
            }
            catch (Exception e)
            {
                foreach (string path in pending)
                {
                    LoadedExtraVoiceAcbs.Remove(path);
                }

                Plugin.Logger.LogWarning(
                    $"为卡 {cardId} 加载附加语音包失败：{e.Message}");
            }
        }

        private static bool UsesUnitCardMaterial(CardParameter parameter)
        {
            return parameter != null &&
                (parameter.CharType == CardBasePrm.CharaType.NORMAL ||
                 CardMaster.IsMutationCardCheck(parameter.BaseCardId));
        }

        private static void BuildFoilEffectRegistry(
            CardMaster master,
            IEnumerable<FoilEffectRequest> requests)
        {
            foreach (FoilEffectRequest request in requests)
            {
                if (request.SourceCardId <= 0)
                {
                    WarnFoilEffectOnce(
                        $"invalid-source:{request.TargetCardId}",
                        $"{request.TargetCardId} 的 foilEffectCardId 必须是正的 CardId");
                    continue;
                }

                CardParameter target = master.GetCardParameterFromId(request.TargetCardId);
                if (target == null)
                {
                    WarnFoilEffectOnce(
                        $"missing-target:{request.TargetCardId}",
                        $"找不到 foilEffectCardId 目标卡 {request.TargetCardId}");
                    continue;
                }

                if (!target.IsFoil)
                {
                    WarnFoilEffectOnce(
                        $"nonfoil-target:{target.CardId}",
                        $"非闪卡 {target.CardId} 上的 foilEffectCardId 已忽略");
                    continue;
                }

                if (DisabledFoilEffectResourceIds.Contains(target.ResourceCardId))
                {
                    continue;
                }

                if (!CardParameterBackup.ContainsKey(request.SourceCardId))
                {
                    WarnFoilEffectOnce(
                        $"custom-source:{request.SourceCardId}",
                        $"{target.CardId} 的 foilEffectCardId {request.SourceCardId} 必须引用原版游戏卡");
                    continue;
                }

                CardParameter sourceReference = CardParameterBackup[request.SourceCardId];
                CardParameter sourceFoil = CardParameterBackup.TryGetValue(
                    sourceReference.FoilCardId,
                    out CardParameter originalFoil)
                    ? originalFoil
                    : null;
                if (sourceFoil == null || !sourceFoil.IsFoil ||
                    !CardParameterBackup.ContainsKey(sourceFoil.CardId))
                {
                    WarnFoilEffectOnce(
                        $"invalid-source-foil:{request.SourceCardId}",
                        $"{target.CardId} 的 foilEffectCardId {request.SourceCardId} 未解析到原版闪卡");
                    continue;
                }

                if (UsesUnitCardMaterial(target) != UsesUnitCardMaterial(sourceFoil))
                {
                    WarnFoilEffectOnce(
                        $"type-mismatch:{target.CardId}:{sourceFoil.CardId}",
                        $"foilEffectCardId {sourceFoil.CardId} 与 {target.CardId} 不兼容：随从与咒术/护符的材质不能混用");
                    continue;
                }

                CardParameter sourceNormal = CardParameterBackup.TryGetValue(
                    sourceFoil.NormalCardId,
                    out CardParameter originalNormal)
                    ? originalNormal
                    : null;
                if (sourceNormal == null)
                {
                    WarnFoilEffectOnce(
                        $"missing-source-normal:{sourceFoil.CardId}",
                        $"闪卡效果来源 {sourceFoil.CardId} 没有有效的普通卡资源记录");
                    continue;
                }

                CardParameter targetNormal = master.GetCardParameterFromId(target.NormalCardId) ?? target;
                if (target.NormalCardId != target.CardId &&
                    targetNormal.ResourceCardId == target.ResourceCardId)
                {
                    WarnFoilEffectOnce(
                        $"shared-target-resource:{target.ResourceCardId}",
                        $"卡 {target.CardId} 的闪卡效果已禁用，因为它普通与闪卡的记录共用 ResourceCardId {target.ResourceCardId}；请使用不同的资源 id 让该效果只在闪卡上生效");
                    continue;
                }

                FoilEffectBinding binding = new FoilEffectBinding
                {
                    TargetFoilCardId = target.CardId,
                    TargetResourceCardId = target.ResourceCardId,
                    SourceFoilCardId = sourceFoil.CardId,
                    SourceFoilResourceCardId = sourceFoil.ResourceCardId,
                    SourceNormalResourceCardId = sourceNormal.ResourceCardId
                };

                if (FoilEffectsByTargetResourceId.TryGetValue(target.ResourceCardId, out FoilEffectBinding existing) &&
                    existing.SourceFoilCardId != binding.SourceFoilCardId)
                {
                    FoilEffectsByTargetResourceId.Remove(target.ResourceCardId);
                    DisabledFoilEffectResourceIds.Add(target.ResourceCardId);
                    WarnFoilEffectOnce(
                        $"resource-conflict:{target.ResourceCardId}",
                        $"多个闪卡效果指向 ResourceCardId {target.ResourceCardId}；该共享资源的效果覆盖已禁用");
                    continue;
                }

                FoilEffectsByTargetResourceId[target.ResourceCardId] = binding;
                ResourcesManager.AssetLoadPathType materialType = UsesUnitCardMaterial(target)
                    ? ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    : ResourcesManager.AssetLoadPathType.SpellCardMaterial;
                AddSourceBundleMapping(
                    targetNormal.ResourceCardId,
                    materialType,
                    sourceNormal.ResourceCardId,
                    sourceFoil.ResourceCardId);
                if (target.ResourceCardId != targetNormal.ResourceCardId)
                {
                    AddSourceBundleMapping(
                        target.ResourceCardId,
                        materialType,
                        sourceNormal.ResourceCardId,
                        sourceFoil.ResourceCardId);
                }
            }
        }

        // Resolves one declared art slot into the resource id and the bundle that
        // resource id lives in. A slot value is a card id from the original game;
        // when that card is unknown the number is used as resource id directly, so a
        // raw resource id works as well.
        private static bool TryResolveArtSource(
            CardMaster master,
            int declaredCardId,
            out int resourceCardId,
            out ResourcesManager.AssetLoadPathType bundleType)
        {
            resourceCardId = 0;
            bundleType = ResourcesManager.AssetLoadPathType.UnitCardMaterial;
            if (declaredCardId == 0)
            {
                return false;
            }

            CardParameter source = master.GetCardParameterFromId(declaredCardId);
            resourceCardId = source?.ResourceCardId ?? declaredCardId;
            if (resourceCardId <= 0)
            {
                return false;
            }

            bundleType = source != null && UsesUnitCardMaterial(source)
                ? ResourcesManager.AssetLoadPathType.UnitCardMaterial
                : ResourcesManager.AssetLoadPathType.SpellCardMaterial;
            return true;
        }

        // ---------------------------------------------------------------------------
        // 官方卡的「卡图包名」重定向
        //
        // 客户端给一张卡取卡面，先要算出装着这张卡图的包：
        //   GetAssetTypePath(<号>, UnitCardMaterial | SpellCardMaterial, isfetch: false)
        // 拿到包名后把它加载进来，最后在**所有已加载的包**里按路径搜材质。可这个包名是按
        // 传进来的那个号拼的（"card_<号>0.unity3d"），而客户端里一大批卡的卡图根本不在那个包里：
        //   · 闪卡版（…011）的材质放在普通版（…010）的包里；
        //   · 剧情/特殊卡（蛟的秘术 930444080 → 资源卡号 102424030）的材质放在**别的卡**的包里；
        //   · 各调用点传进来的号也不统一 —— 卡组编辑/卡牌详情传卡号，UICardList、CardDetailUI、
        //     UnitBattleCardView 这些传的是资源卡号。
        // 于是「按号拼出来的包」磁盘上根本没有 → 包永远不会被加载 → 材质搜不到 → 卡面全黑/透明。
        //
        // 规律只跟传进来的那个号有关（本地 11895 张卡逐张核对过）：
        //     材质号 M10 = (号 >= 10 位 ? 号 : 号 * 10)
        //     真正的包   = "card_" + (M10 - M10 % 100) + ".unity3d"
        // 只在「按号拼的包磁盘上没有、算出来的这个在」时才换。
        // ---------------------------------------------------------------------------
        private static readonly Dictionary<string, string> ArtBundleRedirects =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// 从卡表补一批「传卡号」的重定向：有些调用点（卡组编辑的 CardBundle、部分战斗卡牌视图）
        /// 传的是**卡号**，光按号算规律是算不出来的 —— 卡号 820144030（贯穿肃清的意志）的图
        /// 其实在资源卡号 1211410301 那一组里。这里用卡表的 ResourceCardId 把它们也登记进去。
        /// </summary>
        private static void BuildArtBundleRedirects(CardMaster master)
        {
            ArtBundleRedirects.Clear();
            double startedAt = PerfTrace.Now;
            if (master == null)
            {
                return;
            }

            IEnumerable<CardParameter> cards = master.GetAllParameters();
            if (cards == null)
            {
                return;
            }

            int registered = 0;
            foreach (CardParameter card in cards)
            {
                if (card == null || card.CardId <= 0 || card.ResourceCardId <= 0)
                {
                    continue;
                }

                string ownBundle = "card_" + card.CardId + "0.unity3d";
                if (BundleFileExists(ownBundle))
                {
                    continue;
                }

                long materialId = card.ResourceCardId >= 1000000000
                    ? card.ResourceCardId
                    : (long)card.ResourceCardId * 10;
                string groupBundle = "card_" + (materialId - (materialId % 100)) + ".unity3d";

                if (!string.Equals(groupBundle, ownBundle, StringComparison.OrdinalIgnoreCase) &&
                    BundleFileExists(groupBundle))
                {
                    ArtBundleRedirects[card.CardId.ToString()] = groupBundle;
                    registered++;
                }
            }

            if (registered != 0)
            {
            }

            PerfTrace.Note("BuildArtBundleRedirects", (long)((PerfTrace.Now - startedAt) * 1000.0));
        }

        /// <summary>这个号要卡图时该加载哪个包；不需要改就返回 null。</summary>
        private static string RedirectedArtBundle(string idText)
        {
            string cached;
            if (ArtBundleRedirects.TryGetValue(idText, out cached))
            {
                return string.IsNullOrEmpty(cached) ? null : cached;
            }

            // 传进来的是资源卡号时（UICardList / CardDetailUI / UnitBattleCardView 这些），
            // 规律只跟这个号本身有关，不需要卡表。
            string redirect = null;
            long id;
            if (long.TryParse(idText, out id) && id > 0)
            {
                long materialId = id >= 1000000000 ? id : id * 10;
                string groupBundle = "card_" + (materialId - (materialId % 100)) + ".unity3d";
                string ownBundle = "card_" + idText + "0.unity3d";

                if (!string.Equals(groupBundle, ownBundle, StringComparison.OrdinalIgnoreCase) &&
                    !BundleFileExists(ownBundle) &&
                    BundleFileExists(groupBundle))
                {
                    redirect = groupBundle;
                }
            }

            ArtBundleRedirects[idText] = redirect;
            return redirect;
        }

        /// <summary>
        /// 这个包在额外资源目录里存在吗。没有额外资源目录时一律返回 true ——
        /// 那种情况下不该替游戏下判断，交给它自己按原路径处理。
        /// </summary>
        private static bool BundleFileExists(string bundle)
        {
            string root = ResourceRootPatches.ResourceRoot;
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            try
            {
                return System.IO.File.Exists(System.IO.Path.Combine(root, "a", bundle));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 卡面材质的两条路都要纠正：
        /// <list type="bullet">
        ///   <item><c>isfetch=false</c>：包名（纯数字输入，换成真正装着材质的包）；</item>
        ///   <item><c>isfetch=true</c>：包内的对象路径（<c>Card/Spell/Materials/&lt;材质号&gt;_M</c>
        ///         与 <c>Card/Field/Materials/…</c> 之间的目录纠正）。</item>
        /// </list>
        /// </summary>
        [HarmonyPatch(typeof(ResourcesManager), nameof(ResourcesManager.GetAssetTypePath))]
        [HarmonyPostfix]
        private static void ResourcesManager_GetAssetTypePath_CardArt(
            string path,
            ResourcesManager.AssetLoadPathType type,
            bool isfetch,
            ref string __result)
        {
            if (type != ResourcesManager.AssetLoadPathType.UnitCardMaterial &&
                type != ResourcesManager.AssetLoadPathType.SpellCardMaterial)
            {
                return;
            }

            if (isfetch)
            {
                // 对象路径：目录段可能和实际不符，按实测学到的目录纠正。
                string corrected = CorrectMaterialObjectPath(path, type, __result);
                if (corrected != null)
                {
                    __result = corrected;
                }

                return;
            }

            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(__result) || path.Length > 10 ||
                !__result.StartsWith("card_", StringComparison.Ordinal) ||
                !__result.EndsWith(".unity3d", StringComparison.Ordinal))
            {
                return;
            }

            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] < '0' || path[i] > '9')
                {
                    return;
                }
            }

            string redirect = RedirectedArtBundle(path);
            if (redirect != null)
            {
                __result = redirect;
            }

            // 这里正是「引擎刚算出一个卡面包名、马上就要去加载它」的时刻 —— 钉住名单只在
            // 加载时被读取，所以这是唯一来得及的登记点（能覆盖卡牌一览里正在加载的那些卡）。
            PinRecentlyLoadedArtGroup(__result);
        }

        /// <summary>
        /// 最近加载过的卡面包（有上限的钉住名单，先进先出）。
        ///
        /// 卡牌一览一次会加载上百个包，全钉住内存吃不消；但「当前屏幕上/最近加载过」的那批
        /// 正是会用到、也最容易被回收带走的，所以只保留最近 <see cref="MaxRecentArtPins"/> 个，
        /// 更早的自动解钉（那时它们多半已经滚出屏幕）。
        /// </summary>
        private static readonly List<string> RecentArtPins = [];

        private const int MaxRecentArtPins = 160;

        private static void PinRecentlyLoadedArtGroup(string bundle)
        {
            if (string.IsNullOrEmpty(bundle) || Toolbox.AssetManager == null ||
                RecentArtPins.Contains(bundle))
            {
                return;
            }

            PinArtGroup(bundle);
            RecentArtPins.Add(bundle);

            while (RecentArtPins.Count > MaxRecentArtPins)
            {
                string oldest = RecentArtPins[0];
                RecentArtPins.RemoveAt(0);
                UnpinArtGroup(oldest);
            }
        }

        /// <summary>
        /// 把 <c>Card/Spell/Materials/&lt;材质号&gt;_M</c> 这类对象路径换成实测取到材质的那个目录。
        /// 只有「这个材质号之前确实在另一种目录下拿到了带贴图的材质」时才改，否则返回 null 不动它。
        /// </summary>
        private static string CorrectMaterialObjectPath(
            string name,
            ResourcesManager.AssetLoadPathType requested,
            string result)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(result) || name.Length < 3)
            {
                return null;
            }

            // 调用方给的可能是材质名（<材质号>_M），也可能只是材质号（路径由引擎自己补 _M）。
            string materialId = name.EndsWith("_M", StringComparison.Ordinal)
                ? name.Substring(0, name.Length - 2)
                : name;
            for (int i = 0; i < materialId.Length; i++)
            {
                if (materialId[i] < '0' || materialId[i] > '9')
                {
                    return null;
                }
            }

            ResourcesManager.AssetLoadPathType working;
            if (!MaterialKindByMaterialId.TryGetValue(materialId, out working) || working == requested)
            {
                return null;
            }

            string expected = working == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                ? "/Field/Materials/"
                : "/Spell/Materials/";
            string wrong = expected == "/Field/Materials/" ? "/Spell/Materials/" : "/Field/Materials/";
            if (result.IndexOf(wrong, StringComparison.Ordinal) < 0)
            {
                return null;
            }

            string corrected = result.Replace(wrong, expected);
            if (MaterialPathFixWarnings.Add(materialId))
            {
            }

            return corrected;
        }

        private static void BuildArtSlotRegistry(
            CardMaster master,
            IEnumerable<ArtSlotRequest> requests)
        {            foreach (ArtSlotRequest request in requests)
            {
                CardParameter target = master.GetCardParameterFromId(request.CardId);
                if (target == null)
                {
                    continue;
                }

                int targetResourceCardId = target.ResourceCardId;
                if (targetResourceCardId <= 0 ||
                    DisabledArtSlotResourceIds.Contains(targetResourceCardId))
                {
                    continue;
                }

                var binding = new ArtSlotBinding
                {
                    TargetResourceCardId = targetResourceCardId,
                    OwnerCardId = request.CardId
                };
                // Absent flags keep the original one-to-one behaviour: the normal slot
                // takes the source's normal face, the evolved slot takes its evolved
                // face. Setting a flag moves that slot to the source's other stage.
                binding.NormalSourceEvolved = request.Patch.normalArtFromEvolved ?? false;
                binding.EvolutionSourceEvolved = request.Patch.evolutionArtFromEvolved ?? true;
                binding.SpellSourceEvolved = request.Patch.spellArtFromEvolved ?? false;
                TryResolveArtSource(
                    master,
                    request.Patch.normalArtCardId.GetValueOrDefault(),
                    out binding.NormalResourceCardId,
                    out binding.NormalBundleType);
                TryResolveArtSource(
                    master,
                    request.Patch.evolutionArtCardId.GetValueOrDefault(),
                    out binding.EvolutionResourceCardId,
                    out binding.EvolutionBundleType);
                TryResolveArtSource(
                    master,
                    request.Patch.spellArtCardId.GetValueOrDefault(),
                    out binding.SpellResourceCardId,
                    out binding.SpellBundleType);

                if (ArtSlotsByTargetResourceId.TryGetValue(
                        targetResourceCardId,
                        out ArtSlotBinding existing))
                {
                    if (SameArtSlots(existing, binding))
                    {
                        continue;
                    }

                    // Two cards sharing one resource id want different faces. Any
                    // choice would show the wrong artwork on the other card, so the
                    // override is dropped and both keep the engine's own artwork.
                    ArtSlotsByTargetResourceId.Remove(targetResourceCardId);
                    ArtSlotTargetBundleTypes.Remove(targetResourceCardId);
                    DisabledArtSlotResourceIds.Add(targetResourceCardId);
                    WarnArtSlotOnce(
                        $"resource-conflict:{targetResourceCardId}",
                        $"资源 id {targetResourceCardId} 被多张卡面槽不同的卡共用；该共享资源的卡图覆盖已禁用（请给每张新卡独立的 ResourceCardId，或去掉 intFields.ResourceCardId）");
                    continue;
                }

                ArtSlotsByTargetResourceId[targetResourceCardId] = binding;
                ArtSlotTargetBundleTypes[targetResourceCardId] = UsesUnitCardMaterial(target)
                    ? ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    : ResourcesManager.AssetLoadPathType.SpellCardMaterial;
                Plugin.Logger.LogDebug(
                    $"卡 {request.CardId}（资源 {targetResourceCardId}）卡面槽：" +
                    $"normal={DescribeArtSlot(binding.NormalResourceCardId, binding.NormalBundleType)}, " +
                    $"evolution={DescribeArtSlot(binding.EvolutionResourceCardId, binding.EvolutionBundleType)}, " +
                    $"spell={DescribeArtSlot(binding.SpellResourceCardId, binding.SpellBundleType)}");
            }
        }

        private static bool SameArtSlots(ArtSlotBinding left, ArtSlotBinding right)
        {
            return left.NormalResourceCardId == right.NormalResourceCardId &&
                   left.NormalBundleType == right.NormalBundleType &&
                   left.NormalSourceEvolved == right.NormalSourceEvolved &&
                   left.EvolutionResourceCardId == right.EvolutionResourceCardId &&
                   left.EvolutionBundleType == right.EvolutionBundleType &&
                   left.EvolutionSourceEvolved == right.EvolutionSourceEvolved &&
                   left.SpellResourceCardId == right.SpellResourceCardId &&
                   left.SpellBundleType == right.SpellBundleType &&
                   left.SpellSourceEvolved == right.SpellSourceEvolved;
        }

        private static string DescribeArtSlot(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType)
        {
            return resourceCardId == 0 ? "engine" : $"{resourceCardId}@{bundleType}";
        }

        private static void WarnArtSlotOnce(string key, string message)
        {
            if (ArtSlotWarnings.Add(key))
            {
                Plugin.Logger.LogWarning(message);
            }
        }

        // Picks the declared source for the slot the engine is asking for.
        // A missing slot falls back to the natural sibling: an evolved face without
        // its own source uses the normal source's evolved artwork.
        private static bool TryGetArtSlot(
            int targetResourceCardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvolution,
            out int resourceCardId,
            out ResourcesManager.AssetLoadPathType bundleType,
            out bool sourceIsEvolution)
        {
            resourceCardId = 0;
            bundleType = type;
            sourceIsEvolution = isEvolution;
            if (!ArtSlotsByTargetResourceId.TryGetValue(
                    targetResourceCardId,
                    out ArtSlotBinding binding))
            {
                return false;
            }

            if (type == ResourcesManager.AssetLoadPathType.SpellCardMaterial)
            {
                if (binding.SpellResourceCardId != 0)
                {
                    resourceCardId = binding.SpellResourceCardId;
                    bundleType = binding.SpellBundleType;
                    sourceIsEvolution = binding.SpellSourceEvolved;
                    return true;
                }

                if (binding.NormalResourceCardId != 0)
                {
                    resourceCardId = binding.NormalResourceCardId;
                    bundleType = binding.NormalBundleType;
                    sourceIsEvolution = binding.NormalSourceEvolved;
                    return true;
                }

                if (isEvolution && binding.EvolutionResourceCardId != 0)
                {
                    resourceCardId = binding.EvolutionResourceCardId;
                    bundleType = binding.EvolutionBundleType;
                    sourceIsEvolution = binding.EvolutionSourceEvolved;
                    return true;
                }

                return false;
            }

            if (isEvolution)
            {
                if (binding.EvolutionResourceCardId != 0)
                {
                    resourceCardId = binding.EvolutionResourceCardId;
                    bundleType = binding.EvolutionBundleType;
                    sourceIsEvolution = binding.EvolutionSourceEvolved;
                    return true;
                }

                if (binding.NormalResourceCardId != 0)
                {
                    resourceCardId = binding.NormalResourceCardId;
                    bundleType = binding.NormalBundleType;
                    sourceIsEvolution = binding.NormalSourceEvolved;
                    return true;
                }

                if (binding.SpellResourceCardId != 0)
                {
                    resourceCardId = binding.SpellResourceCardId;
                    bundleType = binding.SpellBundleType;
                    sourceIsEvolution = binding.SpellSourceEvolved;
                    return true;
                }

                return false;
            }

            if (binding.NormalResourceCardId != 0)
            {
                resourceCardId = binding.NormalResourceCardId;
                bundleType = binding.NormalBundleType;
                sourceIsEvolution = binding.NormalSourceEvolved;
                return true;
            }

            if (binding.SpellResourceCardId != 0)
            {
                resourceCardId = binding.SpellResourceCardId;
                bundleType = binding.SpellBundleType;
                sourceIsEvolution = binding.SpellSourceEvolved;
                return true;
            }

            return false;
        }

        // Fetches the borrowed face. It goes back into the very same
        // FindCardMaterial the game uses, so whatever the source card's own face is
        // (follower, spell, amulet, evolved, another bundle) is returned as is.
        private static Material GetArtSlotMaterial(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave)
        {
            if (resourceCardId == 0 || Toolbox.ResourcesManager == null)
            {
                return null;
            }

            Material material = LookupArtSlotMaterial(
                resourceCardId,
                bundleType,
                isEvolution,
                isMutation,
                originalType,
                isChoiceBrave);

            // A mod card owns a resource id that no bundle contains, so the game never
            // asks for that bundle and the borrowed source bundle can stay unloaded.
            // The lookup then returns null and the face renders blank until something
            // else happens to pull the bundle in. Bring it in here and retry once, so
            // the very first render already has the face.
            if (material == null &&
                TryLoadArtSourceBundleOnDemand(resourceCardId, bundleType))
            {
                material = LookupArtSlotMaterial(
                    resourceCardId,
                    bundleType,
                    isEvolution,
                    isMutation,
                    originalType,
                    isChoiceBrave);
            }

            if (material == null)
            {
                WarnArtSlotOnce(
                    $"material-unavailable:{resourceCardId}:{bundleType}:{isEvolution}",
                    $"卡图来源 {resourceCardId}（{bundleType}）不可用；改用引擎自带卡图");
            }
            else
            {
                // 借来的卡面同样要保活，否则战斗中途会被 UnloadUnusedAssets 收走（卡面变紫红）。
                KeepArtAssetsAlive(material);
            }

            return material;
        }

        private static Material LookupArtSlotMaterial(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave)
        {
            try
            {
                IsResolvingFoilEffectTemplate = true;
                return Toolbox.ResourcesManager.FindCardMaterial(
                    resourceCardId,
                    bundleType,
                    isEvolution,
                    isMutation,
                    originalType,
                    isChoiceBrave);
            }
            finally
            {
                IsResolvingFoilEffectTemplate = false;
            }
        }

        // Loads one borrowed-art bundle on the spot. Returns true when the caller
        // should retry the lookup. Each bundle is attempted once per CardMaster
        // generation, so a genuinely missing bundle does not spin.
        /// <summary>
        /// 卡图真正所在的那个包名。
        ///
        /// 常规情况就是「按资源卡号算出来的包名」（<c>GetAssetTypePath(id, type, false)</c>）。
        /// 但客户端里有一大批卡（实测 2742 张）的 <c>ResourceCardId</c> 指向**别的卡**：
        /// 按自己的资源号算出来的包名磁盘上根本没有，真正装着材质的是
        /// <c>card_&lt;材质号去掉后两位&gt;.unity3d</c>（一张卡面材质
        /// <c>&lt;10位材质号&gt;_M</c> 与同组的另外三个变体一起放在这个包里）。
        /// 这条规律在本地 2742 张上逐张核对过，0 例外。
        /// </summary>
        private static string ResolveArtBundleName(
            ResourcesManager resourcesManager,
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType)
        {
            string byResource = resourcesManager.GetAssetTypePath(
                resourceCardId.ToString(),
                bundleType,
                false);

            if (string.IsNullOrEmpty(byResource) || BundleFileExists(byResource))
            {
                return byResource;
            }

            string materialId = resourceCardId >= 1000000000
                ? resourceCardId.ToString()
                : resourceCardId + "0";
            long value;
            if (!long.TryParse(materialId, out value))
            {
                return byResource;
            }

            string groupBundle = "card_" + (value - (value % 100)) + ".unity3d";
            return BundleFileExists(groupBundle) ? groupBundle : byResource;
        }

        private static bool TryLoadArtSourceBundleOnDemand(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType)
        {
            if (DiagSkipCardArtPipeline)
            {
                return false; // 诊断旁路：不发起按需借图包加载。
            }

            ResourcesManager resourcesManager = Toolbox.ResourcesManager;
            if (resourcesManager == null || IsLoadingArtSourceBundle)
            {
                return false;
            }

            // ResourcesManager is a component of the object named UIManager, and Unity
            // refuses to start a coroutine on a component whose object is inactive - it
            // only logs "Coroutine couldn't be started because the game object 'UIManager'
            // is inactive!". Nothing can be loaded in that state anyway, so stay quiet.
            if (!resourcesManager.gameObject.activeInHierarchy)
            {
                return false;
            }

            string bundle;
            try
            {
                bundle = ResolveArtBundleName(resourcesManager, resourceCardId, bundleType);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning(
                    $"无法解析卡图来源 {resourceCardId} 的包：{e.Message}");
                return false;
            }

            if (string.IsNullOrEmpty(bundle))
            {
                return false;
            }

            // 这个按号算出来的包磁盘上就没有：请求它只会白跑一趟，而且协程回调还会把它
            // 记成「按需已加载」，之后再也不重试。直接当作「没有」处理。
            if (!BundleFileExists(bundle))
            {
                return false;
            }

            // 包已经在内存里，或者请求已在排队/在飞:前者不用再拉，后者让调用方直接重查
            // （协程跑完之前查不到，但下一次调用就会命中）。两种都不再记账成"试过了"。
            if (ArtSourceBundlesLoadedOnDemand.Contains(bundle))
            {
                return false;
            }

            if (ArtSourceBundlesRequestedOnDemand.Contains(bundle))
            {
                // 已在排队/在飞：这次查不到图，包马上会进来，调用方下一次查询即命中。
                return true;
            }

            try
            {
                if (resourcesManager.IsLoadedAssetBundle(bundle))
                {
                    ArtSourceBundlesLoadedOnDemand.Add(bundle);
                    return false;
                }
            }
            catch (Exception)
            {
                // The probe is only an optimisation; fall through and try to load.
            }

            // ⚠️ 2026-10-13 第四次翻页卡死定位：绝不能在 FindCardMaterial 的调用栈里
            // **立即** StartCoroutine_LoadAssetGroupAsync。翻页时引擎自己的页加载协程正
            // 持有 loadSemaphore 在飞，此时向主线程再插一个加载协程（哪怕只是排队），
            // 实测会在自制卡那几页把主线程彻底挂住（日志戛然而止于路径纠正行之后、
            // 无异常、连静默卸载协程都不再运行——真冻结）。修法：这里只把包**登记**
            // 进待办队列，由 Plugin.Update 在随后的帧里（引擎加载窗口之间）再发起。
            // 修正功能不变：包照样异步加载，调用方下一次查询即命中。
            ArtSourceBundlesRequestedOnDemand.Add(bundle);
            PendingArtBundleLoads.Enqueue(bundle);
            return true;
        }

        /// <summary>
        /// 待按需加载的借图卡图包（先进先出）。只在 <see cref="Tick"/> 里消费：
        /// 每帧最多发起一个，且发起前确认不在引擎加载协程的窗口内。
        /// </summary>
        private static readonly Queue<string> PendingArtBundleLoads = new Queue<string>();

        /// <summary>由 Plugin.Update 调用：把排队中的借图包逐帧发起异步加载。</summary>
        private static void ProcessPendingArtBundleLoads()
        {
            if (PendingArtBundleLoads.Count == 0)
            {
                return;
            }

            ResourcesManager resourcesManager = Toolbox.ResourcesManager;
            if (resourcesManager == null || IsLoadingArtSourceBundle ||
                !resourcesManager.gameObject.activeInHierarchy)
            {
                return;   // 本帧发不了：包留在队首，下一帧再试（不能先出队再失败，那会把包弄丢）
            }

            string bundle = PendingArtBundleLoads.Dequeue();

            if (ArtSourceBundlesLoadedOnDemand.Contains(bundle))
            {
                return;   // 已经被别的路（资源组注入）带进内存了
            }

            try
            {
                using (PerfTrace.Enter("loadArtBundle(" + bundle + ")"))
                {
                    IsLoadingArtSourceBundle = true;

                    // 必须是异步那一支（StartCoroutine_LoadAssetGroupSync 会传
                    // preferSynchronousLoad=true，AssetHandle 立刻走阻塞的 AssetBundle.LoadFromFile）。
                    // 这里已经不在 FindCardMaterial 的调用栈里了：发起点在 Update 帧，
                    // 与引擎翻页加载的执行窗口错开。
                    resourcesManager.StartCoroutine_LoadAssetGroupAsync(
                        new List<string> { bundle },
                        delegate
                        {
                            ArtSourceBundlesLoadedOnDemand.Add(bundle);
                            Plugin.Logger.LogInfo($"[ArtBundle] 借用的卡图包 {bundle} 已加载。");
                        },
                        true);
                }

                Plugin.Logger.LogInfo($"[ArtBundle] 已按需请求借用的卡图包 {bundle}。");
            }
            catch (Exception e)
            {
                ArtSourceBundlesRequestedOnDemand.Remove(bundle);
                Plugin.Logger.LogWarning(
                    $"加载借用的卡图包 {bundle} 失败：{e.Message}");
            }
            finally
            {
                IsLoadingArtSourceBundle = false;
            }
        }

        private static void AddArtSourceBundlesToLoadList(
            ResourcesManager resourcesManager,
            HashSet<string> loaded,
            List<string> expanded,
            int targetResourceCardId)
        {
            if (!ArtSlotsByTargetResourceId.TryGetValue(
                    targetResourceCardId,
                    out ArtSlotBinding binding))
            {
                return;
            }

            AddArtSourceBundle(
                resourcesManager,
                loaded,
                expanded,
                binding.NormalResourceCardId,
                binding.NormalBundleType);
            AddArtSourceBundle(
                resourcesManager,
                loaded,
                expanded,
                binding.EvolutionResourceCardId,
                binding.EvolutionBundleType);
            AddArtSourceBundle(
                resourcesManager,
                loaded,
                expanded,
                binding.SpellResourceCardId,
                binding.SpellBundleType);
        }

        private static void AddArtSourceBundle(
            ResourcesManager resourcesManager,
            HashSet<string> loaded,
            List<string> expanded,
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType)
        {
            if (resourceCardId == 0)
            {
                return;
            }

            // 这里传进来的常常是**10 位材质号**（借来的卡面就是按材质号登记的），按
            // `<id>0.unity3d` 算出来的包名磁盘上根本不存在 —— 真正装着它的是同组的包
            // （见 ResolveArtBundleName）。把一个不存在的包名塞进加载列表只会让引擎白跑一趟、
            // 日志里多一条找不到包；这里按实测规律纠正，确实没有就不加（按需加载那条路还会再试）。
            string bundle = ResolveArtBundleName(resourcesManager, resourceCardId, bundleType);
            if (string.IsNullOrEmpty(bundle) || !loaded.Add(bundle))
            {
                return;
            }

            if (!BundleFileExists(bundle))
            {
                Plugin.Logger.LogDebug(
                    $"借用的卡图包 {bundle} 不在磁盘上，跳过资源 {resourceCardId} 的预加载。");
                return;
            }

            expanded.Add(bundle);
            RequestedArtSourceBundles.Add(bundle);
            Plugin.Logger.LogDebug(
                $"为资源 {resourceCardId} 加载借用的卡图包：{bundle}");
        }

        private static void AddSourceBundleMapping(
            int targetResourceCardId,
            ResourcesManager.AssetLoadPathType materialType,
            int sourceNormalResourceCardId,
            int sourceFoilResourceCardId)
        {
            if (!SourceBundleResourcesByTargetBundleResourceId.TryGetValue(
                    targetResourceCardId,
                    out HashSet<int> sourceBundles))
            {
                sourceBundles = [];
                SourceBundleResourcesByTargetBundleResourceId.Add(
                    targetResourceCardId,
                    sourceBundles);
            }
            sourceBundles.Add(sourceNormalResourceCardId);
            sourceBundles.Add(sourceFoilResourceCardId);
            TargetBundleMaterialTypes[targetResourceCardId] = materialType;
        }
        public static void ApplyCardMasterPatches(CardMaster master = null)
        {
            Plugin.Logger.LogInfo("[开始应用 CardMaster 修改]");
            // 逐卡的细节走 Debug，Info 只留一条汇总，免得每次打开卡组列表都刷几百行。
            int newCardCount = 0;
            int foilCompanionCount = 0;
            int patchedVariantCount = 0;
            int skippedCardCount = 0;
            master ??= CardMaster.GetInstanceForBattle();  
            RevokeCardMasterPatches(master);
            ModCardAssets.Reset();
            Dictionary<int, CardParameter> masterDict = (Dictionary<int, CardParameter>)AccessTools.Field(typeof(CardMaster), "m_cardParameters").GetValue(master);
            var card_master_folder = Directory.CreateDirectory(Plugin.CardMasterPath);
            // 每个含 json 的一级子文件夹就是一张卡，json、卡图、语音都在里面。
            // 先扫卡文件夹再扫根目录：两张卡抢同一个卡号时，新结构优先，
            // 根目录里那条旧记录会被跳过并告警。
            // 2026-10-04 起二级子文件夹也扫（卡可以按系列再分组）：GetCardFolder 取
            // json 的直接父目录，卡图/语音/特效都相对卡所在文件夹解析，深一层零适配。
            var patches = new List<FileInfo>();
            foreach (DirectoryInfo cardFolder in card_master_folder.GetDirectories())
            {
                patches.AddRange(cardFolder.GetFiles("*.json"));
                foreach (DirectoryInfo seriesFolder in cardFolder.GetDirectories())
                {
                    patches.AddRange(seriesFolder.GetFiles("*.json"));
                }
            }
            patches.AddRange(card_master_folder.GetFiles("*.json"));
            List<FoilEffectRequest> foilEffectRequests = [];
            List<ArtSlotRequest> artSlotRequests = [];

            // Every card id the patch files ask for. The automatic foil companion must
            // never steal an id that another record already claims, so explicitly
            // written foil records always win over a generated one.
            HashSet<int> requestedNewCardIds = [];
            // 顺便筛掉解析不了的文件。主扫描里若让一个坏 json 抛出去，整批卡都会
            // 加载失败（所有对战模式一起受影响），所以坏文件在这里点名跳过，其余照常。
            List<FileInfo> readablePatches = new List<FileInfo>();
            foreach (var declaredFile in patches)
            {
                try
                {
                    foreach (CardParameterPatch declared in JsonConvert.DeserializeObject<List<CardParameterPatch>>(
                        File.ReadAllText(declaredFile.FullName)) ?? [])
                    {
                        if (declared != null && declared.newCard && declared.cardId > 0)
                        {
                            requestedNewCardIds.Add(declared.cardId);
                        }
                    }

                    readablePatches.Add(declaredFile);
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogError(
                        $"CardMaster 补丁文件 {declaredFile.Name} 不是有效的补丁数组，已跳过：" +
                        exception.Message);
                }
            }
            foreach (var pat in readablePatches)
            {
                string json = File.ReadAllText(pat.FullName);
                string cardFolder = GetCardFolder(pat, card_master_folder);
                List<CardParameterPatch> card_patches = JsonConvert.DeserializeObject<List<CardParameterPatch>>(json);
                if (card_patches == null)
                {
                    Plugin.Logger.LogWarning($"CardMaster 补丁文件 {pat.Name} 不是 JSON 数组");
                    continue;
                }
                foreach (var patch in card_patches)
                {
                    if (patch == null)
                    {
                        Plugin.Logger.LogWarning($"CardMaster 补丁文件 {pat.Name} 含有空的补丁条目");
                        continue;
                    }
                    var template = master.GetCardParameterFromId(patch.templateCardId);
                    if (template == null)
                    {
                        Plugin.Logger.LogWarning($"找不到模板卡 {patch.templateCardId}");
                    }
                    else if (!patch.newCard)
                    {
                        Plugin.Logger.LogDebug($"给卡 {template.CardId} 打补丁");
                        HashSet<int> variantIds = new HashSet<int>
                        {
                            template.CardId,
                            template.NormalCardId,
                            template.FoilCardId
                        };
                        foreach (int variantId in variantIds)
                        {
                            CardParameter variant = master.GetCardParameterFromId(variantId);
                            if (variant == null)
                            {
                                Plugin.Logger.LogWarning(
                                    $"找不到 {template.CardId} 的关联卡版本 {variantId}");
                                continue;
                            }

                            // 借来的特效要先抄：抄完 PatchTemplate 里 json 明确写的字段再覆盖，
                            // 「明确写的」赢过「借来的」。
                            ApplyBorrowedEffects(patch, variant, master);
                            patch.PatchTemplate(variant, preserveVariantIdentity: true);
                            LocalCardVoicePatches.ApplyVoiceFiles(
                                variant,
                                patch.voiceFiles,
                                string.Format("{0}:{1}", pat.Name, variant.CardId),
                                cardFolder);
                            ModCardAssets.Register(
                                variant.ResourceCardId,
                                cardFolder,
                                patch.imageFiles?.normal,
                                patch.imageFiles?.evolved);
                            patchedVariantCount++;
                            RegisterExtraVoices(variant.CardId, patch);
                            InheritArtworkFraming(variant, patch, master);
                            if (ArtSlotRequest.DeclaresAnySlot(patch))
                            {
                                artSlotRequests.Add(new ArtSlotRequest
                                {
                                    CardId = variant.CardId,
                                    Patch = patch
                                });
                            }
                            // 闪光特效只对闪卡记录有意义。非闪卡的那几条变体不登记，
                            // 免得刷一堆 "foilEffectCardId on non-foil card ... is ignored"；
                            // 同一份声明会在模板的闪卡变体（或自动配对的闪卡）上生效。
                            if (patch.foilEffectCardId.HasValue && variant.IsFoil)
                            {
                                foilEffectRequests.Add(new FoilEffectRequest
                                {
                                    TargetCardId = variant.CardId,
                                    SourceCardId = patch.foilEffectCardId.Value
                                });
                            }
                        }
                    }
                    else
                    {
                        Plugin.Logger.LogDebug($"新增卡 {patch.cardId}，模板：{template.CardId}");
                        if (masterDict.ContainsKey(patch.cardId))
                        {
                            skippedCardCount++;
                            Plugin.Logger.LogWarning($"卡 {patch.cardId} 已存在，跳过");
                        }
                        else
                        {
                            var newCard = CardParameterCloner.DeepClone(template);

                            // Battle image refreshes (evolve, recovery and return-to-hand)
                            // resolve the card through BaseParameter.CardId. A cloned card
                            // must not keep the template's internal identity even though it
                            // is inserted into the master dictionary under patch.cardId.
                            // Set it before PatchTemplate so localizationFields are also
                            // registered under the new card's ID.
                            newCard.CardId = patch.cardId;
                            ApplyBorrowedEffects(patch, newCard, master);
                            patch.PatchTemplate(newCard);
                            LocalCardVoicePatches.ApplyVoiceFiles(
                                newCard,
                                patch.voiceFiles,
                                string.Format("{0}:{1}", pat.Name, newCard.CardId),
                                cardFolder);

                            // A new card that borrows artwork per slot keeps a resource
                            // id of its own, so those overrides can never leak into an
                            // original card that happens to share the template's
                            // resource id. The card then has no bundle of its own and
                            // its faces come entirely from the declared slots.
                            if (!HasExplicitIntField(patch, nameof(CardParameter.ResourceCardId)) &&
                                ArtSlotRequest.DeclaresAnySlot(patch))
                            {
                                newCard.ResourceCardId = patch.cardId;
                            }
                            if (HasExplicitIntField(patch, nameof(CardParameter.CardId)) &&
                                newCard.CardId != patch.cardId)
                            {
                                Plugin.Logger.LogWarning(
                                    $"新卡 {patch.cardId} 忽略了 intFields.CardId={newCard.CardId}；" +
                                    "卡的内部 CardId 必须与其 master key 一致");
                            }

                            newCard.CardId = patch.cardId;
                            if (!HasExplicitIntField(patch, nameof(CardParameter.BaseCardId)))
                            {
                                newCard.BaseCardId = patch.cardId;
                            }

                            if (!HasExplicitIntField(patch, nameof(CardParameter.NormalCardId)))
                            {
                                newCard.NormalCardId = patch.cardId;
                            }

                            if (!HasExplicitIntField(patch, nameof(CardParameter.FoilCardId)))
                            {
                                newCard.FoilCardId = patch.cardId;
                            }

                            masterDict.Add(patch.cardId, newCard);
                            newCardCount++;
                            // 登记在这张卡自己的文件夹上，卡图与语音就能按资源卡号找回文件夹。
                            // 必须在 TryAddFoilCompanion 之前：它会用 HasExternalTexture 判断
                            // 闪卡要不要共用普通卡的资源卡号。
                            ModCardAssets.Register(
                                newCard.ResourceCardId,
                                cardFolder,
                                patch.imageFiles?.normal,
                                patch.imageFiles?.evolved);
                            RegisterExtraVoices(patch.cardId, patch);
                            InheritArtworkFraming(newCard, patch, master);
                            if (ArtSlotRequest.DeclaresAnySlot(patch))
                            {
                                artSlotRequests.Add(new ArtSlotRequest
                                {
                                    CardId = patch.cardId,
                                    Patch = patch
                                });
                            }
                            // 同上：只有本记录本身是闪卡时才登记，普通版交给自动配对的闪卡。
                            if (patch.foilEffectCardId.HasValue && newCard.IsFoil)
                            {
                                foilEffectRequests.Add(new FoilEffectRequest
                                {
                                    TargetCardId = newCard.CardId,
                                    SourceCardId = patch.foilEffectCardId.Value
                                });
                            }

                            // Pair the new card with a foil version of itself, so a patch
                            // that only describes the normal card still yields both.
                            int foilCompanionId = TryAddFoilCompanion(
                                master,
                                masterDict,
                                requestedNewCardIds,
                                patch,
                                newCard,
                                template,
                                artSlotRequests);
                            if (foilCompanionId != 0)
                            {
                                foilCompanionCount++;
                                // 闪卡是从模板的闪卡版本克隆出来的（见 TryAddFoilCompanion），
                                // 它带着模板自己的 PlayVoice 等语音字段，没有跟着普通卡走。
                                // 不补这一步，闪卡就会去播模板原本的语音。
                                LocalCardVoicePatches.ApplyVoiceFiles(
                                    master.GetCardParameterFromId(foilCompanionId),
                                    patch.voiceFiles,
                                    string.Format("{0}:{1}", pat.Name, foilCompanionId),
                                    cardFolder);
                                ModCardAssets.Register(
                                    master.GetCardParameterFromId(foilCompanionId)?.ResourceCardId ?? 0,
                                    cardFolder,
                                    patch.imageFiles?.normal,
                                    patch.imageFiles?.evolved);
                                RegisterExtraVoices(foilCompanionId, patch);
                                InheritArtworkFraming(
                                    master.GetCardParameterFromId(foilCompanionId),
                                    patch,
                                    master);
                                if (patch.foilEffectCardId.HasValue)
                                {
                                    foilEffectRequests.Add(new FoilEffectRequest
                                    {
                                        TargetCardId = foilCompanionId,
                                        SourceCardId = patch.foilEffectCardId.Value
                                    });
                                }
                            }
                        }
                    }
                }
            }

            BuildFoilEffectRegistry(master, foilEffectRequests);
            BuildArtSlotRegistry(master, artSlotRequests);
            BuildArtBundleRedirects(master);
            LocalCardVoicePatches.BeginPreload();

            // 关键词注册放在「把全卡加入本地收藏」之前：后者依赖 Data.Load，
            // 联机/房间对战时本地数据不一定就绪，不能让它把关键词一起带下去。
            RegisterCardNameKeywords(master);

            // 去重必须在「把全卡加入本地收藏」**之前**：本地收藏是按卡表当前卡号列表建的
            // （`Data.Load.data.UserCardList`），顺序反了的话，收藏里会留着已被注销的卡号，
            // 之后 `DataMgr.GetPossessionBaseCardNum` 拿这些卡号去查卡表就会空引用报错
            // （实测：组编卡组打开时 NullReferenceException）。
            DeduplicateIdenticalCards(master);

            // 去重之后还得把**持有量表**（`DataMgr._possessionCardDict`）一起对齐：它由插件的
            // 「离线全卡解锁」建好、比我们应用 mod 早得多，里面留着刚被注销的卡号时组编卡组必崩
            // （见 SanitizeLocalCardCollection 的注释）。注意它与玩家收藏（`FavoriteCardList`）无关。
            SanitizeLocalCardCollection(master);

            UnlockAllCardsLocally(master);
            Plugin.Logger.LogInfo(
                $"[结束应用 CardMaster 修改] 新增卡：{newCardCount}（+{foilCompanionCount} 张闪卡），" +
                $"打补丁记录：{patchedVariantCount}，跳过：{skippedCardCount}，" +
                $"补丁文件：{readablePatches.Count}");
        }

        /// <summary>
        /// 去掉「完全一样的重复卡」：效果、音效、卡图等资源都一样、只是卡号不同的记录，
        /// 只保留**卡号最小**的那张，其余从卡表里注销（<c>CardMaster.UnregisterCardParameter</c>）。
        ///
        /// 判据是把这些字段拼成签名（用 **id 类**字段而不是本地化文本，避免语言差异影响判断）：
        /// 卡名/兵种 id、职业、类型、稀有度、**是否闪卡**、费用攻防、卡图资源号、技能图标、
        /// 全套技能字段（含进化）、全套特效/SE 字段、立绘语音与各类语音 id。
        ///
        /// 「闪卡和普通卡」按同一张卡但**不算重复**：<c>IsFoil</c> 在签名里，所以两者天然不同组，
        /// 不会互相删（同一个签名里也不会既有普通又有闪卡）。
        /// </summary>
        /// <summary>
        /// 去重总开关。<c>false</c> = 完全不去重（卡表原样、一张不删）。
        ///
        /// 判据试过几轮都不够稳：先按"全部字段"太保守（该并的没并），改成"卡图/效果/文本"又出现
        /// 大范围误合并（卡被删掉一堆）。在找到**可验证**的判据之前，默认关掉最安全。
        /// </summary>
        private const bool DedupEnabled = false;

        private static void DeduplicateIdenticalCards(CardMaster master)
        {
            // **去重总开关：关闭。**
            //
            // 上一版把判据改成「卡图 / 效果 / 文本」之后出现了大范围误合并（用户实测：卡被删掉一堆），
            // 所以立刻退回「所有卡都不去重」这个最初的状态：卡表原样、一张都不注销，
            // 依赖它的那些映射（`DedupedCardIds`）自然是空的，任何卡号都不会被改写。
            // 要再试的时候把它改回 true 即可。
            if (!DedupEnabled)
            {
                Plugin.Logger.LogInfo("[CardDedup] 去重已关闭（保持原版卡表，一张都不删）。");
                return;
            }

            try
            {
                List<CardParameter> cards = master?.GetAllParameters()?
                    .Where(card => card != null && card.CardId > 0)
                    .OrderBy(card => card.CardId)
                    .ToList();
                if (cards == null || cards.Count == 0)
                {
                    return;
                }

                // **不排除附属 token 卡**：实测 `IsTokenCard` 覆盖了 3 424 张卡（占总表三分之一），
                // 其中包含大量本体卡与削弱前/回调后的重复记录 —— 按它排除等于把去重整个关掉
                // （实测「共删除 0 张」）。真正会被误伤的「别的卡召唤出来的 token」在数据上
                // 基本都不是完全一致（生成出来的随从往往只有数值/技能，不带卡名、
                // 没有卡牌语音、卡图资源号也不同），签名自然不同组，不需要额外排除。

                Dictionary<string, List<CardParameter>> groups =
                    new Dictionary<string, List<CardParameter>>(StringComparer.Ordinal);

                // 第一遍：先按**原始**签名（`duplicatedIds` 传 null = 不归一化）找出「哪些卡号本身
                // 就有多份完全相同的记录」。技能/效果里引用的卡号要靠这份名单才能判断等价
                // （见 NormalizeSkillRefs 的注释）。名单是**局部变量**，不会跨轮残留。
                Dictionary<string, string> rawById = new Dictionary<string, string>(StringComparer.Ordinal);
                HashSet<int> duplicatedIds = BuildDuplicatedCardIdSet(cards, rawById);

                if (duplicatedIds.Count > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[CardDedup] {duplicatedIds.Count} 个卡号本身就有完全相同的重复记录，" +
                        "技能里引用到它们时按等价处理。");
                }

                // 第二遍才是真正分组：技能/效果里引用「重复卡」的卡号已经被归一化。
                foreach (CardParameter card in cards)
                {
                    string signature = CardIdentitySignature(card, duplicatedIds);
                    if (signature == null)
                    {
                        continue;
                    }

                    if (!groups.TryGetValue(signature, out List<CardParameter> group))
                    {
                        group = [];
                        groups[signature] = group;
                    }

                    group.Add(card);
                }

                int removed = 0;
                int repointed = 0;
                int logged = 0;

                // 自检用：报告「这两张卡为什么没合并」。签名不一致时，把两边真正不同的字段列出来
                // （否则只能靠猜，之前 810031130 / 124031021 就是这么卡住的）。
                foreach (int[] probe in DedupProbePairs)
                {
                    CardParameter left = cards.FirstOrDefault(card => card.CardId == probe[0]);
                    CardParameter right = cards.FirstOrDefault(card => card.CardId == probe[1]);

                    // 两张都摊开打出来：用户问「这两张到底哪里不一样」时，日志里直接就能看到。
                    Plugin.Logger.LogInfo(
                        $"[CardDedup] 自检 {probe[0]}: {DescribeCardForDedup(left)}\n" +
                        $"[CardDedup] 自检 {probe[1]}: {DescribeCardForDedup(right)}");

                    if (left == null || right == null)
                    {
                        continue;
                    }

                    string leftSignature = CardIdentitySignature(left, duplicatedIds);
                    string rightSignature = CardIdentitySignature(right, duplicatedIds);
                    if (leftSignature == rightSignature)
                    {
                        Plugin.Logger.LogInfo(
                            $"[CardDedup] {probe[0]} 与 {probe[1]} 签名一致：同组（按卡号最小的那张合并）。" +
                            "注意普卡与闪卡是故意分开的（`foil` 在签名里），这一对若是普/闪关系就不会合并。");
                        continue;
                    }

                    Plugin.Logger.LogInfo(
                        $"[CardDedup] {probe[0]} 与 {probe[1]} 签名不同，差异字段：" +
                        DescribeSignatureDifference(leftSignature, rightSignature));
                }

                // 先建「哪些卡号被别的卡引用」的索引：被引用的记录不能直接删（引擎里到处
                // `GetCardParameterFromId(BaseCardId)` 查表），但也不是只能放弃 —— 把引用**改到
                // 保留的那张卡上**再删，就既去重又不留悬空引用。之前正是「被引用就跳过」，
                // 所以像 810031130 / 124031021 这种卡一直没能合并。
                Dictionary<int, List<CardParameter>> referencingCards = [];
                foreach (CardParameter card in cards)
                {
                    foreach (int reference in new[] { card.BaseCardId, card.NormalCardId, card.FoilCardId })
                    {
                        if (reference <= 0)
                        {
                            continue;
                        }

                        if (!referencingCards.TryGetValue(reference, out List<CardParameter> list))
                        {
                            list = [];
                            referencingCards[reference] = list;
                        }

                        list.Add(card);
                    }
                }

                foreach (KeyValuePair<string, List<CardParameter>> pair in groups)
                {
                    List<CardParameter> group = pair.Value;
                    if (group.Count < 2)
                    {
                        continue;
                    }

                    // 已经按卡号升序，第一个就是「标号最小」的那张。
                    CardParameter keep = group[0];
                    for (int i = 1; i < group.Count; i++)
                    {
                        CardParameter drop = group[i];

                        try
                        {
                            repointed += RepointCardReferences(drop.CardId, keep.CardId);
                            DedupedCardIds[drop.CardId] = keep.CardId;
                            master.UnregisterCardParameter(drop.CardId);
                            removed++;

                            if (logged < 40)
                            {
                                logged++;
                                Plugin.Logger.LogInfo(
                                    $"[CardDedup] 重复卡：保留 {keep.CardId}（'{SafeText(() => keep.CardName)}'），" +
                                    $"删除 {drop.CardId}" +
                                    $"{(group.Count > 2 ? $"（同组共 {group.Count} 张）" : string.Empty)}。");
                            }
                        }
                        catch (Exception exception)
                        {
                            Plugin.Logger.LogDebug(
                                $"[CardDedup] 注销 {drop.CardId} 失败：{exception.Message}");
                        }
                    }
                }

                if (removed > 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[CardDedup] 共删除 {removed} 张完全相同的重复卡（保留每组卡号最小的那张）" +
                        $"{(repointed > 0 ? $"；把 {repointed} 处指向被删卡号的引用改到了保留的那张" : string.Empty)}。");
                }

                ReportRemainingLookAlikes(master, duplicatedIds, removed);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardDedup] 卡牌去重失败：{exception}");
            }
        }

        /// <summary>
        /// 把「基础卡 / 普通版 / 闪卡版」里指向 <paramref name="fromId"/> 的引用改成
        /// <paramref name="toId"/>（保留的那张）。返回改动的处数。
        /// </summary>
        private static int RepointCardReferences(int fromId, int toId)
        {
            int changed = 0;
            try
            {
                foreach (CardParameter card in CardMaster.GetInstance(CardMaster.CardMasterId.Default)?.GetAllParameters()
                             ?? Enumerable.Empty<CardParameter>())
                {
                    if (card == null)
                    {
                        continue;
                    }

                    if (card.BaseCardId == fromId) { SetCardParameterField(card, "BaseCardId", toId); changed++; }
                    if (card.NormalCardId == fromId) { SetCardParameterField(card, "NormalCardId", toId); changed++; }
                    if (card.FoilCardId == fromId) { SetCardParameterField(card, "FoilCardId", toId); changed++; }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 改引用 {fromId}→{toId} 失败：{exception.Message}");
            }

            return changed;
        }

        private static void SetCardParameterField(CardParameter card, string name, int value)
        {
            try
            {
                PropertyInfo property = AccessTools.Property(typeof(CardParameter), name);
                if (property != null && property.CanWrite)
                {
                    property.SetValue(card, value, null);
                    return;
                }

                FieldInfo field = AccessTools.Field(typeof(CardParameter), name);
                field?.SetValue(card, value);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 设置 {name} 失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 去重时「被删卡号 → 保留卡号」的映射。卡组等别处存着的旧卡号要照着改，
        /// 否则那些地方会拿已注销的卡号去查卡表（空引用）。
        /// </summary>
        private static readonly Dictionary<int, int> DedupedCardIds = [];

        /// <summary>把被去重删掉的卡号换算成保留的那张；没有映射就返回 false。</summary>
        internal static bool TryRemapDeduplicatedCardId(int cardId, out int remapped)
        {
            return DedupedCardIds.TryGetValue(cardId, out remapped);
        }

        /// <summary>
        /// 自检用的卡号对：启动时报告它们为什么没合并（签名不同就列出不同的字段）。
        /// 用户报过的「看起来一样却没去重」的卡对放这里即可。
        /// </summary>
        private static readonly int[][] DedupProbePairs =
        {
            new[] { 810031130, 124031021 },
            new[] { 114641011, 810641201 },
            new[] { 114641010, 810641200 },
        };

        /// <summary>
        /// 把一张卡的签名里所有关键字段摊开（排查「看着一样却没去重」用）。
        /// 签名本身是拼接字符串、不好读，这里给的是能直接看懂的版本。
        /// </summary>
        private static string DescribeCardForDedup(CardParameter card)
        {
            if (card == null)
            {
                return "<不在卡表里>";
            }

            try
            {
                return $"id={card.CardId} name='{card.CardName}' clan={card.Clan} charType={card.CharType} " +
                    $"rarity={card.Rarity} foil={card.IsFoil} token={card.IsTokenCard} " +
                    $"res={card.ResourceCardId} base={card.BaseCardId} normal={card.NormalCardId} foilId={card.FoilCardId} " +
                    $"cost={card.Cost} atk={card.Atk}/{card.Life} evo={card.EvoAtk}/{card.EvoLife} " +
                    $"skillIcon={card.SkillIcon} voices={card.PlayVoice}/{card.EvoVoice}/{card.AtkVoice}/{card.DestroyVoice}";
            }
            catch (Exception exception)
            {
                return $"id={card.CardId} <字段读取失败：{exception.Message}>";
            }
        }

        /// <summary>比较两份签名，列出键相同但值不同的字段（最多 12 个）。</summary>
        private static string DescribeSignatureDifference(string left, string right)
        {
            try
            {
                Dictionary<string, string> ToMap(string signature)
                {
                    Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (string entry in (signature ?? string.Empty).Split('\u0001'))
                    {
                        if (entry.Length == 0)
                        {
                            continue;
                        }

                        int equals = entry.IndexOf('=');
                        if (equals <= 0)
                        {
                            continue;
                        }

                        map[entry.Substring(0, equals)] = entry.Substring(equals + 1);
                    }

                    return map;
                }

                Dictionary<string, string> leftMap = ToMap(left);
                Dictionary<string, string> rightMap = ToMap(right);
                List<string> differences = [];

                foreach (string key in leftMap.Keys.Union(rightMap.Keys))
                {
                    leftMap.TryGetValue(key, out string leftValue);
                    rightMap.TryGetValue(key, out string rightValue);
                    if (!string.Equals(leftValue, rightValue, StringComparison.Ordinal))
                    {
                        string trim(string value) => value == null
                            ? "null"
                            : (value.Length > 40 ? value.Substring(0, 40) + "…" : value);
                        differences.Add($"{key}[{trim(leftValue)} vs {trim(rightValue)}]");
                    }
                }

                return differences.Count == 0
                    ? "（无）"
                    : string.Join(", ", differences.Take(12)) +
                      (differences.Count > 12 ? $" …共 {differences.Count} 项" : string.Empty);
            }
            catch (Exception exception)
            {
                return "比较失败：" + exception.Message;
            }
        }

        /// <summary>
        /// 一张卡的「身份签名」：效果/音效/卡图等资源全都一致时签名一致。
        /// 空得离谱的记录（没有卡名 id、没有技能、没有卡图）返回 null，不参与去重。
        /// </summary>
        /// <summary>
        /// 读文本字段时兜住异常。卡表的技能/描述文本 getter 是「按 `{卡号}_SkillDescription` 查本地化字典」，
        /// 字典里没有这个键时原版**直接抛 KeyNotFoundException**（实测：卡表刚应用、文本还没加载时
        /// 整个去重就死在这里 —— 日志 `[CardDedup] Failed to deduplicate cards: The given key was not
        /// present in the dictionary`，那一轮一张都没删）。文本没就绪时本来就是空串，兜住即可。
        /// </summary>
        private static string SafeText(Func<string> read)
        {
            try
            {
                return read() ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string CardIdentitySignature(CardParameter card, HashSet<int> duplicatedIds)
        {
            return BuildCardIdentitySignature(card, duplicatedIds, false);
        }

        /// <summary>
        /// <paramref name="ignoreFoilAndResourceCardId"/> = 只看「名字/技能/语音/数值/职业/稀有度」，
        /// 故意忽略**资源卡号**（闪卡标记本来就不进签名了）。这是给「剩下的这些到底算不算重复」
        /// 自检用的：玩家在收藏里看到两张一模一样的卡，通常就是「异画/借图」这种差异，
        /// 按设计本来就不合并 —— 这份自检把剩下的组和它们的差异字段一并打出来，不用再猜。
        /// </summary>
        private static string BuildCardIdentitySignature(
            CardParameter card,
            HashSet<int> duplicatedIds,
            bool ignoreFoilAndResourceCardId)
        {
            if (card == null)
            {
                return null;
            }

            try
            {
                string nameId = ReadPrivateString(card, "_cardNameId");
                string tribeId = ReadPrivateString(card, "_tribeNameId");

                if (string.IsNullOrEmpty(nameId) && string.IsNullOrEmpty(card.Skill) &&
                    card.ResourceCardId <= 0)
                {
                    return null;
                }

                StringBuilder signature = new StringBuilder(512);
                void Append(string key, object value)
                {
                    signature.Append(key).Append('=').Append(value ?? string.Empty).Append('\u0001');
                }

                // **判据就是用户定的那三条：卡图、卡牌效果、卡面文本。**
                //
                // 只要这三样一样，就是同一张卡，按卡号最小的那张合并。**不再夹带**任何无关字段 ——
                // 早先把「闪卡标记 / 卡牌语音 / 技能图标 / 卡牌语音 id」也塞进签名，结果同一张卡
                // 因为某个内部字段不同就并不到一起（用户报的 `114641010` / `810641200` 就是这么漏的）。
                //
                // · 卡面文本 = 名字 id + 技能描述正文（正文本身；削弱前/回调后这种文本 id 可能不同，
                //   但效果与卡图一样，那正是要合并的）；
                // · 卡牌效果 = 全套技能/特效/SE 字段（含进化），其中引用的卡号按「等价引用」归一化；
                // · 卡图 = 实际显示的那份材质所属的包（见 <see cref="EffectiveArtKey"/>）；
                //   闪卡与普卡的卡图资源号本来就不同（`…100` vs `…110`），所以普/闪天然分开，
                //   不需要再把 `foil` 标记写进签名。
                Append("nameId", nameId);
                Append("tribeId", tribeId);
                Append("skillDesc", SafeText(() => card.SkillDescription));
                Append("evoSkillDesc", SafeText(() => card.EvoSkillDescription));
                Append("clan", card.Clan);
                Append("charType", card.CharType);
                Append("rarity", card.Rarity);
                Append("cost", card.Cost);
                Append("variableCost", card.IsVariableCost ? 1 : 0);
                Append("atk", card.Atk);
                Append("life", card.Life);
                Append("evoAtk", card.EvoAtk);
                Append("evoLife", card.EvoLife);
                Append("art", EffectiveArtKey(card, ignoreFoilAndResourceCardId));
                Append("skill", card.Skill);
                Append("skillTiming", card.SkillTiming);
                Append("skillCondition", card.SkillCondition);
                Append("skillTarget", card.SkillTarget);
                Append("skillOption", NormalizeSkillRefs(card.SkillOption, duplicatedIds));
                Append("skillPreprocess", NormalizeSkillRefs(card.SkillPreprocess, duplicatedIds));
                Append("skillEffectPath", JoinArray(card.SkillEffectPath));
                Append("skillSe", JoinArray(card.SkillSe));
                Append("skillMoveType", JoinArray(card.SkillMoveType));
                Append("skillEngineType", JoinArray(card.SkillEffectEnginType));
                Append("skillEffectTime", JoinArray(card.SkillEffectTime));
                Append("skillEffectTargetType", JoinArray(card.SkillEffectTargetType));
                Append("skillHandCardFrame", JoinArray(card.SkillHandCardFrameEffectType));
                Append("evoEffectPath", JoinArray(card.EvoSkillEffectPath));
                Append("evoSe", JoinArray(card.EvoSkillSe));
                Append("evoMoveType", JoinArray(card.EvoSkillMoveType));
                Append("evoEngineType", JoinArray(card.EvoSkillEffectEnginType));
                Append("evoEffectTime", JoinArray(card.EvoSkillEffectTime));
                Append("evoEffectTargetType", JoinArray(card.EvoSkillEffectTargetType));

                return signature.ToString();
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 无法为卡 {card.CardId} 生成签名：{exception.Message}");
                return null;
            }
        }

        /// <summary>
        /// **这张卡实际显示的那张图**的标识（判"卡图是否相同"用）。
        ///
        /// 直接用 `ResourceCardId` 是不够的：同一张图在不同记录里可以写成不同的资源号
        /// （实测 `810641200` 与 `114641010` 显示的材质都是 `1146410100_M`，但资源号字段未必一致），
        /// 而显示出来的材质 = 资源号 ×10，再由「卡号自带的包不存在 → 用同组包」这条重定向兜住。
        /// 所以这里算的是**最终那份材质号所属的包名**（纯查表/查文件，不加载任何东西），
        /// 两张卡显示同一份图 → 这里算出的键就相同。
        /// </summary>
        private static string EffectiveArtKey(CardParameter card, bool ignoreArt)
        {
            if (ignoreArt || card == null || card.ResourceCardId <= 0)
            {
                return "0";
            }

            try
            {
                long materialId = card.ResourceCardId >= 1000000000
                    ? card.ResourceCardId
                    : (long)card.ResourceCardId * 10;

                // 先看「这张卡自己的包在不在」：不在的话，引擎会退到同组包（`…%100` 的那个）。
                string ownBundle = "card_" + card.CardId + "0.unity3d";
                if (!BundleFileExists(ownBundle))
                {
                    ownBundle = "card_" + (materialId - (materialId % 100)) + ".unity3d";
                }

                return ownBundle;
            }
            catch (Exception)
            {
                return card.ResourceCardId.ToString();
            }
        }

        /// <summary>
        ///
        /// 用它把技能/效果里**引用的卡号**归一化：同一张卡在 id 空间里分成两套记录时，
        /// 它引用的 token 也会分成两套（实测 `114641011` 引 `800644030`、`810641201` 引 `800644120`，
        /// 除此以外两张卡完全一样 —— 名字、卡面、语音、费用、稀有度、闪卡标记全都相同）。
        /// 既然被引用的那两张 token 本身是重复卡（反正要被合并成一张），那这两个引用就是等价的，
        /// 卡牌本身也就应该合并。只归一化**确实属于重复组**的卡号，指向唯一卡的引用保持原样，
        /// 所以不会把「召唤 A」和「召唤 B」误判成同一张卡。
        ///
        /// 注意：它是**每轮去重的局部变量**（作为参数传进 <see cref="CardIdentitySignature"/>），
        /// 不是静态字段 —— 之前用静态字段时，卡表还没就绪的那一轮会留下半份名单，
        /// 和后面那轮混在一起，直接把整个去重搞崩（一轮下来一张都没删）。
        /// </summary>
        private static HashSet<int> BuildDuplicatedCardIdSet(
            List<CardParameter> cards,
            Dictionary<string, string> rawById)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (CardParameter card in cards)
            {
                string raw = CardIdentitySignature(card, null);
                if (raw == null)
                {
                    continue;
                }

                rawById[card.CardId.ToString()] = raw;
                counts[raw] = counts.TryGetValue(raw, out int count) ? count + 1 : 1;
            }

            HashSet<int> duplicated = [];
            foreach (CardParameter card in cards)
            {
                if (rawById.TryGetValue(card.CardId.ToString(), out string raw) && counts[raw] > 1)
                {
                    duplicated.Add(card.CardId);
                }
            }

            return duplicated;
        }

        /// <summary>
        /// 去重之后**自查**：把「名字/技能/语音/数值/职业/稀有度全都一样，只是闪卡标记或资源卡号不同」
        /// 的卡按组列出来，并说明每组的差异字段。
        ///
        /// 这是回答「怎么还有重复卡没去掉」用的：差异只在 `foil` → 就是普卡与闪卡（按设计不合并）；
        /// 只在 `resourceCardId` → 异画/借图（不合并）；出现别的字段 → 那两张确实不同，
        /// 或者那个字段还没纳入「技能引用归一化」，可以照着补。
        /// </summary>
        private static void ReportRemainingLookAlikes(CardMaster master, HashSet<int> duplicatedIds, int removed)
        {
            try
            {
                List<CardParameter> remaining = master?.GetAllParameters()?
                    .Where(card => card != null && card.CardId > 0)
                    .OrderBy(card => card.CardId)
                    .ToList();

                if (remaining == null || remaining.Count == 0)
                {
                    return;
                }

                Dictionary<string, List<CardParameter>> groups = new Dictionary<string, List<CardParameter>>(StringComparer.Ordinal);
                foreach (CardParameter card in remaining)
                {
                    string key = BuildCardIdentitySignature(card, duplicatedIds, true);
                    if (key == null)
                    {
                        continue;
                    }

                    if (!groups.TryGetValue(key, out List<CardParameter> group))
                    {
                        group = [];
                        groups[key] = group;
                    }

                    group.Add(card);
                }

                int groupsLeft = 0;
                int foilLikeGroups = 0;
                int shown = 0;
                foreach (KeyValuePair<string, List<CardParameter>> pair in groups)
                {
                    if (pair.Value.Count < 2)
                    {
                        continue;
                    }

                    // 普卡/闪卡那种「卡号紧挨着」的组（100011010 / 100011011）单独计数、不逐条刷屏 ——
                    // 它们是按设计要求不合并的，用户关心的是**非**这种的异常组。
                    int min = pair.Value.Min(c => c.CardId);
                    int max = pair.Value.Max(c => c.CardId);
                    if (max - min <= 20)
                    {
                        foilLikeGroups++;
                        continue;
                    }

                    groupsLeft++;
                    if (shown >= 12)
                    {
                        continue;
                    }

                    shown++;
                    CardParameter left = pair.Value[0];
                    CardParameter right = pair.Value[1];
                    Plugin.Logger.LogInfo(
                        $"[CardDedup] 仍未合并（{pair.Value.Count} 张）：" +
                        $"{string.Join(", ", pair.Value.Select(c => c.CardId + "('" + SafeText(() => c.CardName) + "')"))}" +
                        $"；两张的差异字段：{DescribeSignatureDifference(
                            CardIdentitySignature(left, duplicatedIds),
                            CardIdentitySignature(right, duplicatedIds))}");
                }

                Plugin.Logger.LogInfo(
                    $"[CardDedup] 去重自查：本轮删除 {removed} 张；按「忽略资源卡号」看，" +
                    $"普通卡/闪卡那种相邻卡号的组 {foilLikeGroups} 组（按设计不合并，已略过），" +
                    $"**其它**同名同效果的组还有 {groupsLeft} 组（上列前 {Math.Min(shown, groupsLeft)} 组）。" +
                    "这些组的差异字段就是它们没合并的原因；若只有 resourceCardId，说明是异画/借图卡。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 去重自查失败：{exception.Message}");
            }
        }

        /// <summary>把技能/效果字段里引用的、且本身是重复卡的卡号换成占位符。</summary>
        private static string NormalizeSkillRefs(string value, HashSet<int> duplicatedIds)
        {
            if (string.IsNullOrEmpty(value) || duplicatedIds == null || duplicatedIds.Count == 0 || value.Length < 8)
            {
                return value;
            }

            return System.Text.RegularExpressions.Regex.Replace(value, @"\d{8,10}", match =>
                int.TryParse(match.Value, out int id) && duplicatedIds.Contains(id)
                    ? "#dup"
                    : match.Value);
        }

        /// <summary>
        /// 卡图目录（`/Field/Materials/` ↔ `/Spell/Materials/`）的不一致**只在真正取图时**才学得到：
        /// 引擎的 `AssetFileExists` 查不了对象路径（实测：查了 7 千多个材质、一个都没判定出来，
        /// 白花 1.3 秒），manifest 也不提供「包里有哪些对象」。所以这里不留任何预学习代码，
        /// 靠运行时兜底（<see cref="ResolveCardMaterialObjectPath"/>：这次按卡型的目录没找到就换另一个）
        /// + 命中后按材质号记一次日志 —— 每个材质只会说一次，不会再刷屏。
        /// </summary>
        private static string ReadPrivateString(CardParameter card, string fieldName)
        {
            try
            {
                FieldInfo field = AccessTools.Field(typeof(CardParameter), fieldName);
                return field != null ? field.GetValue(card) as string : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string JoinArray<T>(IEnumerable<T> values)
        {
            return values == null ? string.Empty : string.Join("|", values.Select(value => value?.ToString()));
        }

        /// <summary>
        /// 把 CardMaster 里的全部卡（含 mod 卡）塞进本地收藏，每张 99 张，
        /// 这样自制卡在卡组编辑里能直接拿来用。
        ///
        /// 这套本地数据只在离线/单人场景就绪，联机与房间对战时不一定存在，
        /// 所以整体兜住：拿不到就跳过，不影响已经应用好的卡牌数据。
        /// </summary>
        private static void UnlockAllCardsLocally(CardMaster master)
        {
            try
            {
                if (Data.Load == null || Data.Load.data == null || Data.Load.data.UserCardList == null)
                {
                    return;
                }

                Data.Load.data.UserCardList.Clear();
                List<int> all = master.GetAllCardIds();
                for (int i = 0; i < all.Count; i++)
                {
                    UserCard userCard = new UserCard();
                    userCard.card_id = all[i];
                    userCard.number = 99;
                    Data.Load.data.UserCardList.Add(userCard);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    "[CardMaster] 无法刷新本地卡牌收藏；mod 卡 " +
                    "在战斗中仍可用，只是可能不会出现在离线组卡里。\n" +
                    exception.Message);
            }
        }

        /// <summary>
        /// 把**持有量表**（玩家拥有的卡号 → 张数，`DataMgr._possessionCardDict`）跟去重后的卡表对齐。
        ///
        /// 这份表由插件自己的「离线全卡解锁」填（每张 99 张），建表时刻比我们应用 mod 早得多
        /// （第一个场景就按存档建好了）。卡表去重一注销重复卡，表里那些卡号就成了悬空 key，
        /// 而引擎遍历它时是**直接取 `.BaseCardId`** 的：
        ///
        ///   DataMgr.GetPossessionBaseCardNum(baseCardId, cardPool, masterId)
        ///     → CardMaster.GetCardParameterFromId(key).BaseCardId   // key 查不到 → card 为 null → 空引用
        ///
        /// 原版在这条链上没有任何空判断，于是整段流程全断。实测：组编卡组一打开就
        /// NullReferenceException（`CardBundleController.UpdateCardInfo`
        /// → `GetHaveNumTotalSameKindWithLimit` → `UnlimitedFormatBehavior.GetPossessionBaseCardNum`）。
        ///
        /// 处理方式与卡表去重一致：能换算到保留卡的把张数并过去，卡表里确实没有的整个删掉，
        /// 最后把「含备用卡」的派生字典标脏重建。
        /// </summary>
        private static void SanitizeLocalCardCollection(CardMaster master)
        {
            try
            {
                DataMgr dataMgr = GameMgr.GetIns()?.GetDataMgr();
                IDictionary<int, int> pool = dataMgr?.GetUserOwnCardData(false);
                if (pool == null || pool.Count == 0)
                {
                    return;
                }

                int remappedCards = 0;
                int remappedCopies = 0;
                int removedCards = 0;

                foreach (int cardId in new List<int>(pool.Keys))
                {
                    if (TryRemapDeduplicatedCardId(cardId, out int keptCardId))
                    {
                        int copies = pool[cardId];
                        pool.Remove(cardId);
                        pool[keptCardId] = (pool.TryGetValue(keptCardId, out int existing) ? existing : 0) + copies;
                        remappedCards++;
                        remappedCopies += copies;
                        continue;
                    }

                    // 卡表没拿到（或还是空的）时**不删**任何卡号：那会把整份收藏清空。
                    if (master == null || master.GetAllCardIds().Count == 0)
                    {
                        continue;
                    }

                    if (master.GetCardParameterFromId(cardId) != null)
                    {
                        continue;
                    }

                    pool.Remove(cardId);
                    removedCards++;
                }

                if (remappedCards == 0 && removedCards == 0)
                {
                    return;
                }

                dataMgr.SetDirtyPossessionCardDict();
                Plugin.Logger.LogInfo(
                    $"[CardDedup] 持有量表已对齐：{remappedCards} 个被合并的卡号归到了保留的那张" +
                    $"（每个带着 {remappedCopies / Math.Max(1, remappedCards)} 张的持有数），" +
                    $"另有 {removedCards} 个卡表里已经没有的卡号被删掉。" +
                    "这张表是插件自己的「离线全卡解锁」（每张 99 张）填的，和玩家收藏（收藏卡牌功能）无关。");
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardDedup] 对齐持有量表失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 收藏字典**之后**又被重建时（比如退回标题再进来，`BuildFirstScene` 会再建一次，
        /// 而且它读的存档里还是旧卡号），照着去重映射再改一遍。
        ///
        /// 这里**只换算、不删**：这个时机卡表可能只是原版那份（自制卡还没注册），
        /// 按它去删会把玩家真正拥有的自制卡一起删掉。删卡号的事交给
        /// <see cref="SanitizeLocalCardCollection"/>（那时卡表已经是我们改完的那份）。
        /// </summary>
        [HarmonyPatch(typeof(DataMgr), nameof(DataMgr.SetUserOwnCardData))]
        [HarmonyPostfix]
        private static void DataMgr_SetUserOwnCardData_Postfix(DataMgr __instance)
        {
            try
            {
                // 用 `__instance` 自己取，避免依赖原版参数名（参数名对不上 Harmony 会直接报错）。
                IDictionary<int, int> cardPool = __instance?.GetUserOwnCardData(false);
                if (cardPool == null || cardPool.Count == 0)
                {
                    return;
                }

                if (DedupedCardIds.Count > 0)
                {
                    foreach (int cardId in new List<int>(cardPool.Keys))
                    {
                        if (TryRemapDeduplicatedCardId(cardId, out int keptCardId))
                        {
                            int copies = cardPool[cardId];
                            cardPool.Remove(cardId);
                            cardPool[keptCardId] = (cardPool.TryGetValue(keptCardId, out int existing) ? existing : 0) + copies;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 持有量表换算失败：{exception.Message}");
            }
        }

        /// <summary>
        /// 上面那些同步都是「尽量在出事之前把字典修好」；这一层是**兜底**：收藏字典里只要还混着
        /// 一个卡表里没有的卡号，原版这句就会空引用（`GetCardParameterFromId(key)` 返回 null，
        /// 紧接着取 `.BaseCardId`）。这里按原版同样的算法自己算一遍，只是查不到的卡号跳过。
        ///
        /// 只影响这一个方法，算出来的数值与原版一致（卡表里查得到的都照常累加）。
        /// </summary>
        [HarmonyPatch(typeof(DataMgr), nameof(DataMgr.GetPossessionBaseCardNum),
            new[] { typeof(int), typeof(IDictionary<int, int>), typeof(CardMaster.CardMasterId) })]
        [HarmonyPrefix]
        private static bool DataMgr_GetPossessionBaseCardNum_Prefix(
            int baseCardId,
            IDictionary<int, int> cardPool,
            CardMaster.CardMasterId cardMasterId,
            ref int __result)
        {
            try
            {
                if (cardPool == null)
                {
                    __result = 0;
                    return false;
                }

                CardMaster master = CardMaster.GetInstance(cardMasterId);
                if (master == null)
                {
                    return true;   // 卡表都拿不到：交回原版（它自己会抛，这里不替它决定）
                }

                int total = 0;
                foreach (KeyValuePair<int, int> entry in cardPool)
                {
                    CardParameter card = master.GetCardParameterFromId(entry.Key);
                    if (card == null)
                    {
                        continue;   // ← 原版就是在这里空引用
                    }

                    if (card.BaseCardId == baseCardId)
                    {
                        total += entry.Value;
                    }
                }

                __result = total;
                return false;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 持有量兜底计算失败，交回原版：{exception.Message}");
                return true;
            }
        }

        public static void RegisterCardNameKeywords(CardMaster cardMaster)
        {
            if (cardMaster == null)
            {
                return;
            }
            Master master = Data.Master;
            if (master == null)
            {
                return;
            }
            IDictionary battleKeyWordDic = (IDictionary)master.BattleKeyWordDic;
            if (battleKeyWordDic == null)
            {
                return;
            }
            IDictionary customLocalization = (IDictionary)CustomLocalization;
            if (customLocalization == null)
            {
                return;
            }
            List<int> allCardIds = cardMaster.GetAllCardIds();
            allCardIds.Sort();
            IList cardIdList = (IList)allCardIds;
            if (cardIdList == null)
            {
                return;
            }
            for (int i = 0; i < cardIdList.Count; i++)
            {
                int cardId = (int)cardIdList[i];
                string key = cardId + "_CardName";
                if (customLocalization.Contains(key))
                {
                    string cardName = (string)customLocalization[key];
                    if (!string.IsNullOrEmpty(cardName) && !battleKeyWordDic.Contains(cardName))
                    {
                        battleKeyWordDic.Add(cardName, "[card]" + cardId + "[/card]");
                    }
                }
            }
        }

        [HarmonyPatch(typeof(Master), "StartLoadBattleKeyWordText", MethodType.Normal)]
        [HarmonyPostfix]
        public static void Master_StartLoadBattleKeyWordText_Postfix()
        {
            RegisterCardNameKeywords(CardMaster.GetInstanceForBattle());
            Plugin.Logger.LogInfo("Shadowbus: BattleKeyWordDic 重载后重新注册了卡名关键词");
        }

        public static int CompareCardIdByCost(int x, int y)
        {
            CardMaster master = CardMaster.GetInstanceForBattle();
            if (master == null)
            {
                return x - y;
            }
            CardParameter cardParameter = master.GetCardParameterFromId(x);
            CardParameter cardParameter2 = master.GetCardParameterFromId(y);
            if (cardParameter != null && cardParameter2 != null)
            {
                int num = cardParameter.Cost - cardParameter2.Cost;
                if (num != 0)
                {
                    return num;
                }
                return cardParameter.SortIndex - cardParameter2.SortIndex;
            }
            return x - y;
        }

        public static void SortCardIdListByCost(IList cardIds)
        {
            if (cardIds == null)
            {
                return;
            }
            int count = cardIds.Count;
            for (int i = 1; i < count; i++)
            {
                int num = (int)cardIds[i];
                int j = i - 1;
                while (j >= 0 && CompareCardIdByCost((int)cardIds[j], num) > 0)
                {
                    cardIds[j + 1] = cardIds[j];
                    j--;
                }
                cardIds[j + 1] = num;
            }
        }

        [HarmonyPatch(typeof(UIBase_CardManager), "SelectAllCardIDInConditionMask", MethodType.Normal)]
        [HarmonyPostfix]
        public static void SelectAllCardIDInConditionMask_Postfix(IList<int> __result)
        {
            IList cardIds = (IList)__result;
            if (cardIds == null)
            {
                return;
            }
            SortCardIdListByCost(cardIds);

            // 去重（只隐藏不删除）：卡号列表在这里产出（一览走 SelectAllCardIDInConditionMask、
            // 卡组编辑走 CardBundleControllerBase.GetFilteringIDList），必须在这两处把重复卡剔掉。
            CardDedupFilter.Strip(__result);

            RequestBorrowedArtFor(__result);
        }

        [HarmonyPatch(typeof(UIBase_CardManager), "SortIDList", MethodType.Normal)]
        [HarmonyPostfix]
        public static void SortIDList_Postfix(List<int> __result)
        {
            IList cardIds = (IList)__result;
            if (cardIds == null)
            {
                return;
            }
            SortCardIdListByCost(cardIds);
        }

        /// <summary>
        /// 引擎这个方法本身没有任何空判断：
        ///
        ///   return (from id in idList
        ///           let card = CardMaster.GetInstance(cardMasterId).GetCardParameterFromId(id)
        ///           orderby new ComparableCard(card.CardId, cardMasterId)   // card 为 null 就 NRE
        ///           select id).ToList();
        ///
        /// 只要传入的 id 列表里有一个卡号在当前卡表里查不到（自制卡被删、旧卡组/卡组码/导入
        /// 数据里存着已经不存在的卡号），这里就空引用，调用方整段流程断掉 —— 实测：
        /// 本地卡组列表整份注入失败（DeckInfoTask 报 NullReferenceException），卡组列表打不开。
        ///
        /// 所以在原版跑之前把「查不到」的卡号剔掉，其余照旧；只记一次日志。原版与上面那个
        /// 排序 postfix 都不受影响。
        /// </summary>
        [HarmonyPatch(typeof(UIBase_CardManager), "SortIDList", MethodType.Normal)]
        [HarmonyPrefix]
        public static bool SortIDList_Prefix(
            ref IList<int> idList,
            CardMaster.CardMasterId cardMasterId,
            ref List<int> __result)
        {
            if (idList == null || idList.Count == 0)
            {
                return true;
            }

            CardMaster master;
            try
            {
                master = CardMaster.GetInstance(cardMasterId);
            }
            catch (Exception)
            {
                master = null;
            }

            if (master == null)
            {
                // 连这张卡表都没拿到：原版那句 `CardMaster.GetInstance(cardMasterId).GetCardParameterFromId(id)`
                // 自己就会空引用。原样把列表交回去（顺序交给下面的排序 postfix），不抛异常。
                __result = new List<int>(idList);
                Plugin.Logger.LogWarning(
                    $"[Cards] 卡表 '{cardMasterId}' 不可用；卡表未排序直接透传，" +
                    "避免游戏抛异常。");
                return false;
            }

            List<int> unknown = null;
            List<int> kept = new List<int>(idList.Count);
            bool remappedAny = false;
            for (int i = 0; i < idList.Count; i++)
            {
                int cardId = idList[i];

                // 卡表去重注销掉的卡号：换算成**保留的那张**（卡组/收藏里存的旧卡号换成还存在的卡，
                // 比直接剔掉好 —— 牌不会凭空空掉），换算结果写回列表；换算不过去才当缺卡剔掉。
                if (TryRemapDeduplicatedCardId(cardId, out int keptCardId))
                {
                    cardId = keptCardId;
                    remappedAny = true;
                }

                CardParameter card;
                try
                {
                    card = master.GetCardParameterFromId(cardId);
                }
                catch (Exception)
                {
                    card = null;
                }

                // 去重（只隐藏不删除）：重复卡不进列表。
                if (card != null && CardDedupFilter.IsHidden(cardId))
                {
                    continue;
                }

                if (card == null)
                {
                    (unknown ??= []).Add(cardId);
                }
                else
                {
                    kept.Add(cardId);
                }
            }

            if (remappedAny && !idList.IsReadOnly && kept.Count == idList.Count)
            {
                for (int i = 0; i < kept.Count; i++)
                {
                    idList[i] = kept[i];
                }
            }

            if (unknown == null)
            {
                return true;   // 一个都不缺：原样交给原版
            }

            idList = kept;
            unknown.Sort();
            string key = string.Join(",", unknown.Distinct());
            if (MissingCardIdWarnings.Add(key))
            {
                Plugin.Logger.LogWarning(
                    $"[Cards] 卡表引用了 {unknown.Count} 个不在卡表里的卡号 " +
                    $"（{cardMasterId}）：{string.Join(", ", unknown.Distinct())} —— 已跳过这些卡号以便 " +
                    "构建卡表（它们的卡文件可能已丢失；请放回或修正卡组）。");
            }

            return true;
        }

        private static readonly HashSet<string> MissingCardIdWarnings = [];

        /// <summary>
        /// 卡池（卡组编辑的卡表、图鉴、分解界面…）刚算出「要显示哪些卡号」时，先把这些卡
        /// **借来的卡面所在包**排进加载队列。
        ///
        /// 为什么需要这一步：借来的图不在卡自己的包里，只能按需异步补拉；而 UI 是拿到卡号后
        /// 立刻就去取材质的 —— 包还没到就取，只能拿到空材质（表现为卡图丢失/黑卡），要等玩家
        /// 滚动或刷新列表才会重新取一次。在"列表刚建好、卡面还没渲染"这个时刻提前请求，
        /// 大部分情况下包就已经在内存里了。
        /// </summary>
        // 赛制详情页等自带卡牌加载的界面也走这里（internal 供跨类调用）。
        internal static void RequestBorrowedArtFor(IEnumerable<int> cardIds)
        {
            if (cardIds == null || ArtSlotsByTargetResourceId.Count == 0)
            {
                return;
            }

            int requested = 0;
            foreach (int cardId in cardIds)
            {
                CardParameter card = ResolveCardParameterForPool(cardId);
                if (card == null ||
                    !ArtSlotsByTargetResourceId.TryGetValue(
                        card.ResourceCardId,
                        out ArtSlotBinding binding))
                {
                    continue;
                }

                if (RequestArtSourceBundle(binding.NormalResourceCardId, binding.NormalBundleType))
                {
                    requested++;
                }

                if (RequestArtSourceBundle(binding.EvolutionResourceCardId, binding.EvolutionBundleType))
                {
                    requested++;
                }

                if (RequestArtSourceBundle(binding.SpellResourceCardId, binding.SpellBundleType))
                {
                    requested++;
                }
            }

            if (requested != 0)
            {
                Plugin.Logger.LogDebug(
                    $"[CardArt] 已预先请求 {requested} 个借用卡图包，用于 " +
                    "即将显示的卡表。");
            }
        }

        private static bool RequestArtSourceBundle(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType bundleType)
        {
            if (resourceCardId == 0)
            {
                return false;
            }

            try
            {
                return TryLoadArtSourceBundleOnDemand(resourceCardId, bundleType);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning(
                    $"[CardArt] 无法预先请求 {resourceCardId} 的卡图包：{exception.Message}");
                return false;
            }
        }

        private static CardParameter ResolveCardParameterForPool(int cardId)
        {
            if (cardId <= 0)
            {
                return null;
            }

            try
            {
                CardMaster master = CardMaster.GetInstanceForBattle();
                CardParameter card = master != null ? master.GetCardParameterFromId(cardId) : null;
                if (card != null)
                {
                    return card;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                return master != null ? master.GetCardParameterFromId(cardId) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Deck edit (the card pool with the search box) uses a THIRD path that
        // neither of the two patches above covers:
        //   UIBase_CardManager.SelectAllCardIDInConditionMask  <- only called by CardAllListUI.GetFilteringIDList
        //   UIBase_CardManager.SortIDList                      <- FilterController / DeckData
        // Deck edit instead goes through CardBundleControllerBase.GetFilteringIDList,
        // so its result stayed in raw CardId order. It is declared virtual on the base
        // class and is not overridden by CardBundleController, so patching the base
        // covers every deck-edit card pool.
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardBundleControllerBase), nameof(Wizard.DeckCardEdit.CardBundleControllerBase.GetFilteringIDList))]
        [HarmonyPostfix]
        public static void CardBundleControllerBase_GetFilteringIDList_Postfix(List<int> __result)
        {
            IList cardIds = (IList)__result;
            if (cardIds == null)
            {
                return;
            }
            SortCardIdListByCost(cardIds);

            // 去重（只隐藏不删除）：卡号列表在这里产出（一览走 SelectAllCardIDInConditionMask、
            // 卡组编辑走 CardBundleControllerBase.GetFilteringIDList），必须在这两处把重复卡剔掉。
            CardDedupFilter.Strip(__result);

            RequestBorrowedArtFor(__result);
        }

        // CardDestruct overrides GetFilteringIDList on
        // CardDestruct_CardBundleController, so the base-class patch above never
        // sees that card pool: an override carries its own method body and the
        // caller binds straight to it, bypassing the patched base implementation.
        // Patching the override too closes the last card-pool path. For any single
        // call only one of these two postfixes ever runs.
        [HarmonyPatch(typeof(Wizard.CardDestruct.CardDestruct_CardBundleController), nameof(Wizard.CardDestruct.CardDestruct_CardBundleController.GetFilteringIDList))]
        [HarmonyPostfix]
        public static void CardDestruct_CardBundleController_GetFilteringIDList_Postfix(List<int> __result)
        {
            IList cardIds = (IList)__result;
            if (cardIds == null)
            {
                return;
            }
            SortCardIdListByCost(cardIds);

            // 去重（只隐藏不删除）：卡号列表在这里产出（一览走 SelectAllCardIDInConditionMask、
            // 卡组编辑走 CardBundleControllerBase.GetFilteringIDList），必须在这两处把重复卡剔掉。
            CardDedupFilter.Strip(__result);

            RequestBorrowedArtFor(__result);
        }

        // The game keeps a normal and a foil record for every card, and the foil one
        // is what carries IsFoil plus the NormalCardId/FoilCardId back-references. A
        // patch that only creates the normal record therefore leaves the card with no
        // foil version at all, so one is derived from the same patch: identical stats,
        // skills and text, cloned from the template's own foil card so it also keeps
        // the foil material and artwork.
        // Returns the companion's card id, or 0 when none was created.
        private static int TryAddFoilCompanion(
            CardMaster master,
            IDictionary<int, CardParameter> masterDict,
            ISet<int> requestedNewCardIds,
            CardParameterPatch patch,
            CardParameter normal,
            CardParameter template,
            List<ArtSlotRequest> artSlotRequests)
        {
            if (HasExplicitBoolField(patch, nameof(CardParameter.IsFoil)) &&
                patch.boolFields[nameof(CardParameter.IsFoil)])
            {
                // The patch is itself the foil record, so the pair is managed by hand.
                return 0;
            }

            int foilCardId = normal.CardId + 1;
            if (masterDict.ContainsKey(foilCardId) ||
                (requestedNewCardIds != null && requestedNewCardIds.Contains(foilCardId)))
            {
                Plugin.Logger.LogDebug(
                    $"卡 {normal.CardId} 没有闪卡配对：卡号 {foilCardId} 已被占用");
                return 0;
            }

            int foilTemplateId = template.FoilCardId != 0 && template.FoilCardId != template.CardId
                ? template.FoilCardId
                : template.CardId;
            CardParameter foilTemplate = master.GetCardParameterFromId(foilTemplateId) ?? template;

            CardParameter foil = CardParameterCloner.DeepClone(foilTemplate);
            // Set the id before PatchTemplate so localizationFields are registered under
            // the companion's own id as well.
            foil.CardId = foilCardId;
            ApplyBorrowedEffects(patch, foil, master);
            patch.PatchTemplate(foil);
            foil.CardId = foilCardId;
            foil.IsFoil = true;
            foil.BaseCardId = normal.BaseCardId != 0 ? normal.BaseCardId : normal.CardId;
            foil.NormalCardId = normal.CardId;
            foil.FoilCardId = foilCardId;
            if (ArtSlotRequest.DeclaresAnySlot(patch))
            {
                // Borrowed faces are keyed by the target resource id, and a foil effect
                // is only accepted while the normal and foil records differ, so the
                // companion always takes a resource id of its own. It has to do so even
                // when the patch pinned ResourceCardId for the normal record, because
                // PatchTemplate would otherwise copy that same value onto the companion
                // and the two would share one resource.
                foil.ResourceCardId = foilCardId;
            }
            else if (!HasExplicitIntField(patch, nameof(CardParameter.ResourceCardId)) &&
                     Utils.HasExternalTexture(normal.ResourceCardId, false))
            {
                // A player PNG in the card's own folder is addressed by ResourceCardId,
                // so the foil companion has to share the id of the normal version.
                // Otherwise it would resolve the template's own resource id and
                // show the original card's artwork instead of the custom PNG.
                foil.ResourceCardId = normal.ResourceCardId;
            }

            if (!HasExplicitIntField(patch, nameof(CardParameter.FoilCardId)))
            {
                normal.FoilCardId = foilCardId;
            }

            masterDict.Add(foilCardId, foil);
            if (ArtSlotRequest.DeclaresAnySlot(patch))
            {
                artSlotRequests.Add(new ArtSlotRequest
                {
                    CardId = foilCardId,
                    Patch = patch
                });
            }

            Plugin.Logger.LogDebug(
                $"为新卡 {normal.CardId} 添加闪卡配对 {foilCardId}（克隆自 {foilTemplateId}）");
            return foilCardId;
        }

        private static bool HasExplicitIntField(CardParameterPatch patch, string fieldName)
        {
            return patch.intFields != null && patch.intFields.ContainsKey(fieldName);
        }

        /// <summary>
        /// json 所属的那张卡的文件夹（Mods/CardMaster/&lt;卡文件夹&gt;）。
        /// json 直接放在 CardMaster 根目录时返回 null：这种卡没有自己的文件夹，
        /// 用不了本地卡图与本地语音。
        /// </summary>
        private static string GetCardFolder(FileInfo patchFile, DirectoryInfo cardMasterFolder)
        {
            DirectoryInfo parent = patchFile.Directory;
            if (parent == null)
            {
                return null;
            }

            char[] trailing = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            string parentPath = parent.FullName.TrimEnd(trailing);
            string rootPath = cardMasterFolder.FullName.TrimEnd(trailing);

            return string.Equals(parentPath, rootPath, StringComparison.OrdinalIgnoreCase)
                ? null
                : parent.FullName;
        }

        /// <summary>
        /// 引擎自己算出来的卡面包名，对「重印卡 / 异画卡」这类 <c>ResourceCardId</c> 指向别的卡的记录，
        /// 在磁盘上**并不存在**：真正装着它的是同组的包（<see cref="RedirectedArtBundle"/>）。
        /// 取对象那一步我们会把名字改对，但**资源组加载清单里还是那个不存在的名字** ——
        /// 于是包从来没被请求过，第一次取卡面就取不到（卡图丢失/黑卡），要靠按需补拉、
        /// 玩家滚动或刷新列表才恢复。实测日志：
        ///   [ArtBundle] Requested borrowed artwork bundle card_7203140200.unity3d on demand.   ← 补拉
        /// 这里在清单里就把不存在的卡面包名换成真正存在的那个（存在的名字一个都不动）。
        /// </summary>
        private static List<string> RedirectMissingCardBundles(List<string> bundles, HashSet<string> loaded)
        {
            if (bundles == null || bundles.Count == 0 ||
                string.IsNullOrEmpty(ResourceRootPatches.ResourceRoot))
            {
                return bundles;   // 没有额外资源目录时 BundleFileExists 恒真，不用做任何事
            }

            List<string> result = null;
            for (int i = 0; i < bundles.Count; i++)
            {
                string bundle = bundles[i];
                if (string.IsNullOrEmpty(bundle) || !bundle.StartsWith("card_", StringComparison.OrdinalIgnoreCase) ||
                    !bundle.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // card_<资源卡号>0.unity3d —— 把末尾那个 0 去掉就是资源卡号。
                string idText = bundle.Substring(
                    "card_".Length,
                    bundle.Length - "card_".Length - ".unity3d".Length);
                if (idText.Length < 2 || idText[idText.Length - 1] != '0')
                {
                    continue;
                }

                idText = idText.Substring(0, idText.Length - 1);
                if (BundleFileExists(bundle))
                {
                    continue;
                }

                string redirect = RedirectedArtBundle(idText);
                if (string.IsNullOrEmpty(redirect) || !loaded.Add(redirect))
                {
                    continue;
                }

                (result ??= new List<string>(bundles)).Add(redirect);
            }

            return result ?? bundles;
        }

        private static bool HasExplicitBoolField(CardParameterPatch patch, string fieldName)
        {
            return patch.boolFields != null && patch.boolFields.ContainsKey(fieldName);
        }

        [HarmonyPatch(typeof(Wizard.CardMaster), "CreateCardMaster")]
        [HarmonyPostfix]
        public static void CardMaster_CreateCardMaster_post(ref CardMaster __result)
        {
            
            BackupCardMaster(__result);
            ApplyCardMasterPatches(__result);
        }

        public static Material commonCardMaterial;

        private static float _lastLoadListLogAt = -3600f;

        /// <summary>
        /// 诊断开关（BepInEx 配置 Debug.DiagSkipCardArtPipeline，默认 false）：
        /// 置 true 时整体旁路插件的「卡图管线」，引擎走原版路径（自定义卡会显示原版图/
        /// 白图，仅用于崩溃二分排查，不是正常玩法开关）。
        ///
        /// ⚠️ 2026-10-13 修正：这个开关**原先只覆盖 4 处**（材质接管 FindCardMaterial、
        /// 保活登记 KeepArtAssetsAlive、按需借图包 TryLoadArtSourceBundleOnDemand、
        /// 资源组清单注入 LoadAssetGroupAsync），却漏掉了本会话新增的一整组 tile 钩子
        /// （AttachCardTexture / SetCardTexture / SetId 里的预取 / addScrollItem）
        /// 与两个卸载拒绝补丁（AssetHandle.Unload / AssetManager.UnloadAssetBundle）——
        /// 于是「开着 DiagSkip 还崩 ⇒ 卡图管线清白」这个推理是**错的**（真凶就在没被
        /// 覆盖的那一半里）。现在守卫已补齐到全部上述位置，二分结论才可信。
        ///
        /// ⚠️ 副作用（预期现象）：诊断模式下钉包/保活全部失效，一键快速翻页时卡面会
        /// 变黑或变紫红（要重新解析才回来）—— 这是旁路的必然结果，不代表"管线有问题"。
        /// </summary>
        internal static bool DiagSkipCardArtPipeline;

        /// <summary>
        /// 临时诊断开关（2026-10-13 18:xx）：**只禁掉「建卡栈内」的三个 tile 钩子**
        /// —— `DeckCardObject.ResetMaterial` postfix（卡牌一览建每格时引擎会调
        /// `OnCreateEachCard` → `card.ResetMaterial()`）、`CardListTemplate.AttachCardTexture`
        /// 的前后置、`UIBase_CardManager.SetCardTexture` 的前后置。
        ///
        /// 用途：日志已确认「打开一览不翻页也崩」且崩点在 `LoadCards` 内（`翻到第 1 页`
        /// 有打印、`第 1 页建完` 无打印），说明真凶就在建卡栈内的我们的代码里。
        /// 置 true = 全部短路，若不再崩即实锤；置 false = 恢复正常行为。
        ///
        /// ⚠️ 2026-10-13 18:30 起改回 **false**：二分实验已完成（true 时打开不再崩 →
        /// 实锤建卡栈），真修复（结果缓存 + 保活/生成材质封顶 + 按需包队列）已落地，
        /// 现在必须让这两个钩子**真正跑起来**才能验证修复有效。
        /// </summary>
        internal static bool DiagSkipTileHooks;

        /// <summary>
        /// 临时诊断开关（2026-10-13 18:15）：**只禁掉「渲染取图栈内」的接管钩子**
        /// —— `ResourcesManager.FindCardMaterial` postfix（材质接管 ResolveCardMaterial）、
        /// `CardShaderDefine.ReplaceShader` / `ReplaceBaseShader` prefix（换 shader 接管）、
        /// `CardDetailUI.UpdateCardImage` postfix（大图卡面诊断/修补）。
        ///
        /// 用途：`DiagSkipTileHooks=true` 后「打开一览不再崩，但**快速点击/连翻仍崩**」，
        /// 且第二次崩溃落在 mono 另一个偏移（`+0x2AFA4F`，mono 元数据表越界读）——
        /// 说明还有**第二条**独立路径在污染 mono 堆。剩下在翻页/点击时跑的、不属于
        /// 建卡栈的就是这组「取图/换 shader/大图」钩子：每点一张卡都 Instantiate 材质、
        /// 枚举 `GetTexturePropertyNames()`（每次分配 string[]）、可能加载借图包。
        ///
        /// 置 true = 全部短路（引擎用原版取图，自定义卡显示原版图），若不再崩即实锤；
        ///
        /// ⚠️ 2026-10-13 18:30 起改回 **false**：第二轮二分（两个开关同开 = 连点也不崩）
        /// 已实锤两条崩溃路径都在卡图钩子内。真修复已落地，现在必须让钩子真正跑起来
        /// 才能验证修复有效（同时确认卡图不再丢失/变品红）。
        /// </summary>
        internal static bool DiagSkipRenderStackHooks;

        /// <summary>
        /// ★崩溃定位心跳（2026-10-13 18:35）：每当进入一个「建卡栈/取图栈」钩子的
        /// **实际逻辑**就记一行。崩溃时日志最后一行就是当时正在跑的那个钩子 ——
        /// 这比再猜一轮二分快得多。
        ///
        /// ⚠️ 2026-10-13 19:xx 教训：**不要节流**。上一版按 0.2s 限频，结果
        /// 「进入 → 未命中缓存 → 解析完成」这三条相邻心跳只留下了第一条，
        /// 反而把崩溃点掩盖了（看起来像崩在缓存查找里）。诊断心跳要的是
        /// 「最后一条 = 崩在哪一步」，节流直接毁掉这个性质。
        /// 默认关闭（<see cref="DiagBeatEnabled"/>，配置 Debug.DiagBeat），
        /// 需要时打开即可 —— 关掉时进函数就 return，成本可忽略。
        /// </summary>
        internal static void DiagBeat(string stage)
        {
            if (!DiagBeatEnabled)
            {
                return;
            }

            try
            {
                Plugin.Logger.LogInfo($"[Beat] {stage}");
            }
            catch
            {
                // 观测点绝不影响主流程。
            }
        }

        /// <summary>诊断心跳总开关（配置 Debug.DiagBeat，默认 false）。</summary>
        internal static bool DiagBeatEnabled;

        [HarmonyPatch(typeof(Cute.ResourcesManager), nameof(Cute.ResourcesManager.LoadAssetGroupAsync))]
        [HarmonyPrefix]
        public static void ResourcesManager_LoadAssetGroupAsync(
            Cute.ResourcesManager __instance,
            ref List<string> rogueAssetList)
        {
            // 观测：资源组加载是「打开一览就卡死」的嫌疑段（连 [CardPage] 建格日志
            // 都没到就冻结的那次）。这里落一条限频日志，冻结时就能看出停在了
            // 「引擎加载 N 个包」这一步还是更后面。
            try
            {
                if (rogueAssetList != null && rogueAssetList.Count > 0 &&
                    UnityEngine.Time.realtimeSinceStartup - _lastLoadListLogAt > 1f)
                {
                    _lastLoadListLogAt = UnityEngine.Time.realtimeSinceStartup;
                    Plugin.Logger.LogDebug(
                        $"[CardPage] 引擎开始加载资源组：{rogueAssetList.Count} 个包。");
                }
            }
            catch
            {
                // 观测绝不影响加载。
            }
            // Local card voices have no ACB behind them, so their cue sheets have to be
            // dropped from the load list before anything else looks at it.
            LocalCardVoicePatches.RemoveLocalVoiceResourcePaths(rogueAssetList);

            if (DiagSkipCardArtPipeline)
            {
                return; // 诊断旁路：不注入自定义包，引擎按原清单加载。
            }

            if (rogueAssetList == null || rogueAssetList.Count == 0 ||
                (SourceBundleResourcesByTargetBundleResourceId.Count == 0 &&
                 ArtSlotTargetBundleTypes.Count == 0 &&
                 BorrowedEffectsByCardId.Count == 0))
            {
                return;
            }

            List<string> expanded = new List<string>(rogueAssetList);
            HashSet<string> loaded = new HashSet<string>(expanded, StringComparer.OrdinalIgnoreCase);

            // 引擎清单里那些"名字根本不存在"的卡面包，换成真正装着它的同组包。
            expanded = RedirectMissingCardBundles(expanded, loaded);

            // Borrowed card faces: the bundle of the card whose face is borrowed has
            // to be resident before its material can be fetched.
            //
            // 每一次资源组加载都要补（不再是"只补第一批"）：卡组编辑、图鉴这些界面各自加载
            // 自己的资源组，切换界面时上一批会被卸掉（日志里的 Unloading N unused Assets），
            // 借来的卡面于是又不在内存里 —— 第一次取图就会拿到空材质（黑卡/丢图），
            // 直到玩家滚动或刷新列表才恢复。已经加载过的包被 QuickLoadAssetGroup 直接跳过，
            // 所以重复补是安全的（不会重复加载）。
            if (ArtSlotTargetBundleTypes.Count != 0)
            {
                foreach (var artPair in ArtSlotTargetBundleTypes)
                {
                    AddArtSourceBundlesToLoadList(
                        __instance,
                        loaded,
                        expanded,
                        artPair.Key);
                }
            }

            // Borrowed effects: effect_<name>.unity3d has to be resident before the
            // engine can fetch the effect prefab (a missing bundle is not an error, the
            // ability just plays nothing). 同样每次资源组都补：战斗资源组之间也会互相卸载。
            if (BorrowedEffectsByCardId.Count != 0)
            {
                int injected = 0;
                foreach (var pair in BorrowedEffectsByCardId)
                {
                    foreach (string bundle in pair.Value.EffectBundles)
                    {
                        if (!BundleFileExists(bundle))
                        {
                            continue;
                        }

                        if (loaded.Add(bundle))
                        {
                            expanded.Add(bundle);
                            injected++;
                        }
                    }
                }

                if (injected != 0)
                {
                    Plugin.Logger.LogInfo(
                        $"[CardEffect] 已把 {injected} 个借用效果包加入加载清单。");
                }
            }

            foreach (var pair in SourceBundleResourcesByTargetBundleResourceId)
            {
                ResourcesManager.AssetLoadPathType materialType =
                    TargetBundleMaterialTypes.TryGetValue(
                        pair.Key,
                        out ResourcesManager.AssetLoadPathType mappedType)
                        ? mappedType
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
                string targetBundle = __instance.GetAssetTypePath(
                    pair.Key.ToString(),
                    materialType,
                    false);
                if (!loaded.Contains(targetBundle))
                {
                    continue;
                }

                foreach (int sourceResourceId in pair.Value)
                {
                    string sourceBundle = __instance.GetAssetTypePath(
                        sourceResourceId.ToString(),
                        materialType,
                        false);
                    if (loaded.Add(sourceBundle))
                    {
                        expanded.Add(sourceBundle);
                    }
                }
            }

            rogueAssetList = expanded;
        }

        /// <summary>
        /// 资源组加载清单的**注入后规模**观测（prefix 开头那条是注入前的原始数量，
        /// 看不到我们的注入把清单撑到多大 —— 注入规模正是内存风暴的第一嫌疑）。
        /// </summary>
        [HarmonyPatch(typeof(Cute.ResourcesManager), nameof(Cute.ResourcesManager.LoadAssetGroupAsync))]
        [HarmonyPostfix]
        public static void ResourcesManager_LoadAssetGroupAsync_Postfix(List<string> rogueAssetList)
        {
            try
            {
                if (rogueAssetList != null && rogueAssetList.Count > 0 &&
                    UnityEngine.Time.realtimeSinceStartup - _lastLoadListLogAt > 0.05f)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardPage] 资源组清单注入后：{rogueAssetList.Count} 个包" +
                        $"（mono={UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1048576}MB，" +
                        $"nativeAvail={CardListMemoryGuard.NativeMem.AvailMb()}MB）。");
                }
            }
            catch
            {
                // 观测绝不影响加载。
            }
        }

        // A card can only play cues from voice banks that are loaded, and the game
        // itself only ever loads "v/vo_<ownCardId>.acb" (WaitLoadVoiceResourceVfx
        // is handed VoiceDictionaries.VoiceId). These two hooks pull in the banks
        // declared by extraVoiceIds, which is what makes a cross-id voice audible
        // instead of silent. Both are cheap no-ops while no patch declares any
        // extra voice id.
        //
        // InitializeVoiceInfo runs from BattleCardView's constructor, i.e. as soon
        // as the card gets a view, so the bank is normally ready long before the
        // first play/attack/destroy voice.
        [HarmonyPatch(
            typeof(Wizard.Battle.View.BattleCardView),
            nameof(Wizard.Battle.View.BattleCardView.InitializeVoiceInfo))]
        [HarmonyPrefix]
        public static void BattleCardView_InitializeVoiceInfo_Prefix(int cardID)
        {
            EnsureExtraVoicesLoaded(cardID);
        }

        // 抉择卡（技巧/秘术/奥义）的手牌视图**不走** Setup*MaterialToCardMesh，所以卡面那一层
        // （NormalField / EvolField）永远是 null 材质 —— 手牌上只剩卡框和卡背，看起来就是透明。
        // 这里把引擎自己按 choiceBrave=true 取到的那份卡面材质挂到空着的卡面层上。
        //
        // 挂两个时机：InitHandParameter 时这批卡的卡面网格刚建出来（普通卡那时早已就绪），
        // LoadResource 之后是更晚的一次机会。只有在材质是 null 时才动手，已经有材质就完全不管；
        // 也只对"引擎按 choiceBrave 取过图"的资源号生效，免得把对手手牌/背面卡掀开。
        [HarmonyPatch(typeof(Wizard.Battle.View.BattleCardView), "InitHandParameter")]
        [HarmonyPostfix]
        public static void BattleCardView_InitHandParameter_ChoiceFace(Wizard.Battle.View.BattleCardView __instance)
        {
            AttachChoiceFace(__instance, "InitHandParameter");
        }

        [HarmonyPatch(typeof(Wizard.Battle.View.BattleCardView), nameof(Wizard.Battle.View.BattleCardView.LoadResource))]
        [HarmonyPostfix]
        public static void BattleCardView_LoadResource_ChoiceFace(Wizard.Battle.View.BattleCardView __instance)
        {
            AttachChoiceFace(__instance, "LoadResource");
        }

        /// <summary>普通手牌卡上量到的图层/排序/网格（作为抉择卡的校准基准）。</summary>
        private static int ReferenceCardLayer = -1;
        private static int ReferenceSortingLayerId;
        private static int ReferenceSortingOrder;
        private static bool ReferenceSortingCaptured;
        private static readonly Dictionary<string, Mesh> ReferenceMeshes = new Dictionary<string, Mesh>(StringComparer.Ordinal);
        private static readonly HashSet<string> SortingAlignLog = [];

        /// <summary>
        /// 让抉择卡跟普通手牌一致：图层 / 排序 / **网格**。
        ///
        /// 引擎在 <c>CardTemplate</c> 的抉择卡分支里会：
        ///   · 把卡面网格换成 `md_card_heroskill`（`filters[i].sharedMesh = GetChoiceBraveCardMesh(...)`）；
        ///   · 用 `CardFrame_HS_*` 当卡框；材质数组是 [卡框, 卡面, 职业图标]。
        ///
        /// 本地客户端加载不到 `md_card_heroskill`（`GetChoiceBraveCardMesh` 返回 null），
        /// 于是网格被**清空**：材质数组明明是好的，但没有网格 → 整张卡画不出来，看着就是透明。
        /// 同时"英雄技卡"那一套还被放在比游戏 UI 更低的层（换牌背景能盖住它）。
        ///
        /// 这里不猜：先见到普通手牌就把它的 layer / sorting / 各 renderer 的网格记下来，
        /// 抉择卡出现时照抄，并把空掉的网格补回同名网格 —— 于是它就和普通卡一样画得出来。
        /// </summary>
        private static void AlignChoiceCardSorting(
            Wizard.Battle.View.BattleCardView view,
            bool isChoiceCard,
            long materialId,
            string stage)
        {
            try
            {
                Transform root = view != null ? view.Transform : null;
                if (root == null)
                {
                    return;
                }

                Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);

                // 判据**不看材质表、也不看调用顺序**：普通手牌的卡框网格来自 prefab，永远不为空；
                // 被抉择卡分支清空网格的那张卡（"英雄技卡"那套）才会是空的。所以
                // "卡框网格为空" 就是"这张卡需要修"的确切判据。
                bool emptyFrameMesh = false;
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null || string.IsNullOrEmpty(renderer.name) ||
                        !renderer.name.StartsWith("md_Card_Spell", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    MeshFilter probe = renderer.GetComponent<MeshFilter>();
                    if (probe != null && probe.sharedMesh == null)
                    {
                        emptyFrameMesh = true;
                        break;
                    }
                }

                bool needsRepair = isChoiceCard || emptyFrameMesh;

                if (!needsRepair)
                {
                    if (ReferenceSortingCaptured)
                    {
                        return;
                    }

                    if (renderers.Length == 0 || renderers[0] == null)
                    {
                        return;
                    }

                    ReferenceCardLayer = renderers[0].gameObject.layer;
                    ReferenceSortingLayerId = renderers[0].sortingLayerID;
                    ReferenceSortingOrder = renderers[0].sortingOrder;
                    ReferenceSortingCaptured = true;

                    int meshes = 0;
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        MeshFilter filter = renderers[i] != null ? renderers[i].GetComponent<MeshFilter>() : null;
                        if (filter != null && filter.sharedMesh != null && !ReferenceMeshes.ContainsKey(renderers[i].name))
                        {
                            ReferenceMeshes[renderers[i].name] = filter.sharedMesh;
                            meshes++;
                        }
                    }

                    return;
                }

                // 注意：**不能**因为没有见过普通卡就跳过 —— 全抉择卡的卡组里根本没有参照卡，
                // 而网格修复不依赖参照（直接取引擎无条件预载的普通卡网格）。图层对齐才是
                // "有参照就抄、没有就算了"。上几版正是卡在这里，日志里什么都没留下。
                int restored = 0;
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null || string.IsNullOrEmpty(renderer.name) ||
                        !renderer.name.StartsWith("md_Card_Spell", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (ReferenceSortingCaptured)
                    {
                        renderer.gameObject.layer = ReferenceCardLayer;
                        renderer.sortingLayerID = ReferenceSortingLayerId;
                        renderer.sortingOrder = ReferenceSortingOrder;
                    }

                    // 网格为空（抉择卡分支换成 md_card_heroskill 但那个没预载、拿到 null），
                    // 或者已经被换成了 heroskill 网格 —— 都换回普通卡那套无条件预载的网格。
                    MeshFilter filter = renderer.GetComponent<MeshFilter>();
                    if (filter == null)
                    {
                        continue;
                    }

                    bool emptyMesh = filter.sharedMesh == null;
                    bool heroSkillMesh = !emptyMesh && filter.sharedMesh.name != null &&
                        filter.sharedMesh.name.IndexOf("heroskill", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!emptyMesh && !heroSkillMesh)
                    {
                        continue;
                    }

                    Mesh mesh = GetCardMesh(renderer.name.IndexOf("_Low", StringComparison.Ordinal) >= 0
                        ? "md_card_spell_low"
                        : "md_card_spell");
                    if (mesh != null)
                    {
                        filter.sharedMesh = mesh;
                        restored++;
                    }
                }

                if (SortingAlignLog.Add(stage + ":" + materialId))
                {
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法对齐抉择卡视图：{exception.Message}");
            }
        }

        /// <summary>引擎自己的卡面网格缓存（md_card_spell / md_card_spell_low）。</summary>
        private static readonly Dictionary<string, Mesh> CardMeshesByName = new Dictionary<string, Mesh>(StringComparer.Ordinal);
        private static readonly HashSet<string> ChoiceMeshLog = [];

        /// <summary>
        /// **从源头**把抉择卡要用的网格换成普通卡那套。
        ///
        /// `BattleResourceMgr.GetChoiceBraveCardMesh(low)` 只返回 `_choiceBraveCardMesh` /
        /// `_choiceBraveCardLowMesh`，而这两个字段只在 <c>Wizard.Data.CurrentFormat == 39</c>
        /// 时随预载清单加载（见 SBattleLoad 的 cardPrefabPathList）—— 离线剧情/练习战不是 39，
        /// 于是恒为 null，引擎把卡面 MeshFilter 设成 null，卡就画不出来。
        ///
        /// 这里直接返回**无条件预载**的普通卡网格（`md_card_spell` / `md_card_spell_low`），
        /// 于是从第一帧（换牌界面、抽牌动画、手牌）起就是对的，不用等到后补。
        /// 两个实现类都拦：BattleResourceMgr 与 NullBattleResourceMgr。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.Battle.Resource.BattleResourceMgr), "GetChoiceBraveCardMesh")]
        [HarmonyPrefix]
        public static bool BattleResourceMgr_GetChoiceBraveCardMesh_Prefix(bool __0, ref Mesh __result)
        {
            return ReplaceChoiceBraveCardMesh(__0, ref __result);
        }

        [HarmonyPatch(typeof(Wizard.Battle.Resource.NullBattleResourceMgr), "GetChoiceBraveCardMesh")]
        [HarmonyPrefix]
        public static bool NullBattleResourceMgr_GetChoiceBraveCardMesh_Prefix(bool __0, ref Mesh __result)
        {
            return ReplaceChoiceBraveCardMesh(__0, ref __result);
        }

        private static bool ReplaceChoiceBraveCardMesh(bool lowMesh, ref Mesh __result)
        {
            try
            {
                string name = lowMesh ? "md_card_spell_low" : "md_card_spell";
                Mesh mesh = GetCardMesh(name);
                if (mesh == null)
                {
                    return true;      // 拿不到就交回原版，不比原版更差
                }

                __result = mesh;
                if (ChoiceMeshLog.Add(name))
                {
                }

                return false;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法替换抉择卡网格：{exception.Message}");
                return true;
            }
        }

        /// <summary>
        /// 取引擎自己的卡面网格。
        ///
        /// 证据（SBattleLoad 的预载清单）：<c>md_card_spell</c> / <c>md_card_spell_low</c> /
        /// <c>md_card_spell_n</c> 是**无条件**预载的；而 <c>md_card_heroskill</c> /
        /// <c>md_card_heroskill_low</c> 只在 <c>Wizard.Data.CurrentFormat == 39</c> 时才预载。
        /// 离线剧情/练习战不是 39 —— 所以抉择卡分支把网格换成 heroskill 时拿到 null，
        /// 卡面 MeshFilter 被清空，材质数组再好也没东西可画（观感就是"透明"）。
        ///
        /// 这里按引擎自己的取法（AssetLoadPathType 28、isfetch=true）把普通卡网格取回来，
        /// 两者子网格布局一致（卡框 / 卡面 / 职业图标三个槽位），换上去就能正常显示。
        /// </summary>
        private static Mesh GetCardMesh(string name)
        {
            Mesh cached;
            if (CardMeshesByName.TryGetValue(name, out cached) && cached != null)
            {
                return cached;
            }

            try
            {
                ResourcesManager manager = Toolbox.ResourcesManager;
                if (manager == null)
                {
                    return null;
                }

                string path = manager.GetAssetTypePath(name, (ResourcesManager.AssetLoadPathType)28, true);
                if (string.IsNullOrEmpty(path))
                {
                    return null;
                }

                Mesh mesh = manager.LoadObject<Mesh>(path, true, false);
                if (mesh != null)
                {
                    CardMeshesByName[name] = mesh;
                }
                else if (CardMeshesByName.Count < 8)
                {
                    Plugin.Logger.LogWarning($"[CardArt] 无法从 '{path}' 加载卡面网格 '{name}'。");
                }

                return mesh;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法加载卡面网格 '{name}'：{exception.Message}");
                return null;
            }
        }

        private static void AttachChoiceFace(Wizard.Battle.View.BattleCardView view, string stage)
        {            try
            {
                if (view == null)
                {
                    return;
                }

                Wizard.Battle.IReadOnlyBattleCardInfo info = view.CardInfo;
                CardParameter parameter = info != null ? info.BaseParameter : null;
                if (parameter == null || parameter.ResourceCardId <= 0)
                {
                    return;
                }

                long materialId = parameter.ResourceCardId >= 1000000000
                    ? parameter.ResourceCardId
                    : (long)parameter.ResourceCardId * 10;
                Material material;
                bool isChoiceCard = ChoiceFaceMaterials.TryGetValue(materialId.ToString(), out material) &&
                    material != null;

                // 抉择卡会被引擎放在**比游戏 UI 还低的一层**（换牌界面的半透明黑底盖住它、
                // 玩家血量等 UI 也在它上面），看起来就是"透明"。这里用普通手牌的图层与排序
                // 自动校准：先见到普通卡就把它的值记下来，之后每张抉择卡照抄。
                AlignChoiceCardSorting(view, isChoiceCard, materialId, stage);

                if (!isChoiceCard)
                {
                    return;
                }

                Transform root = view.Transform;
                if (root == null)
                {
                    return;
                }

                MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>(true);
                bool attached = false;
                bool activated = false;
                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer renderer = renderers[i];
                    if (renderer == null || renderer.sharedMaterial != null || string.IsNullOrEmpty(renderer.name))
                    {
                        continue;
                    }

                    // 只补卡面那一层：卡框（md_Card_*）和卡背（CardBase）都已有材质，不会命中。
                    if (renderer.name.StartsWith("NormalField", StringComparison.Ordinal) ||
                        renderer.name.StartsWith("EvolField", StringComparison.Ordinal))
                    {
                        // 只挂材质，**不激活**这一层：实测激活它只会多出一层"巨大且透明的特效"
                        // 并渲染成紫红（比原来的透明更糟）。真正的原因看下面的说明：
                        // 这批卡根本不在普通手牌那一层渲染（换牌界面里它们在半透明黑底**后面**，
                        // 普通卡在前面），所以要动的是"它们由谁、在哪一层渲染"，不是这里的材质。
                        renderer.sharedMaterial = material;
                        attached = true;
                    }
                }

                if (attached && AttachedChoiceFaceLog.Add(stage + ":" + materialId))
                {
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法挂接抉择卡卡面：{exception.Message}");
            }
        }

        // Safety net for views that never went through InitializeVoiceInfo with
        // the battle CardMaster's id (replay/choice cards and similar), so the
        // banks are still requested at the moment the voice is actually set up.
        [HarmonyPatch(
            typeof(Wizard.Battle.View.Vfx.WaitLoadVoiceResourceVfx),
            MethodType.Constructor,
            new Type[] { typeof(Wizard.Battle.View.IBattleCardView), typeof(string) })]
        [HarmonyPrefix]
        public static void WaitLoadVoiceResourceVfx_Prefix(Wizard.Battle.View.IBattleCardView view)
        {
            if (view == null)
            {
                return;
            }

            var cardInfo = view.CardInfo;
            if (cardInfo == null)
            {
                return;
            }

            var baseParameter = cardInfo.BaseParameter;
            if (baseParameter == null)
            {
                return;
            }

            EnsureExtraVoicesLoaded(baseParameter.CardId);
        }

        [HarmonyPatch(typeof(Cute.ResourcesManager), nameof(Cute.ResourcesManager.FindCardMaterial))]
        [HarmonyPostfix]
        public static void ResourcesManager_FindCardMaterial(
            int cardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvol,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave,
            ref Material __result)
        {
            if (DiagSkipCardArtPipeline || DiagSkipRenderStackHooks)
            {
                return; // 诊断旁路：不做材质接管，引擎用原版结果。
            }

            DiagBeat($"FindCardMaterial 进入 card={cardId}");

            // 这是 UI 和战斗里取卡面的公共出口，卡死时最需要知道当时是不是它、是哪张卡。
            bool nested = IsResolvingArtworkFallback;
            using (PerfTrace.Enter("FindCardMaterial(" + cardId + ")"))
            {
                ResolveCardMaterial(cardId, type, isEvol, isMutation, originalType, isChoiceBrave, ref __result);
            }

            DiagBeat($"FindCardMaterial 解析完成 card={cardId}");

            // 嵌套调用（ResolveMissingArtwork / ResolveChoiceFaceFallback 里的
            // FindCardMaterialSafe 会把我们自己的 postfix 再走一遍）不在这里重复
            // KeepArtAssetsAlive：最外层那一次会统一处理，重复登记只会让保活名单凭空长一倍。
            if (__result != null && !nested)
            {
                KeepArtAssetsAlive(__result);
            }
        }

        // ⚠️⚠️ 2026-10-13 19:10 回退说明（**重要，勿再重犯**）：
        // 这里原来有一段「引擎请求元组 → 材质」的**结果缓存**（ResolveResultCache /
        // ResolveResultKept / ResolveKeptArtAssets / MaxResolveResults，18:38 引入），
        // 目的是「同一张卡第二次问就别再扫描」。
        //
        // 实测结论：**它就是「打开卡牌一览直接崩」的真凶**，已整段删除。
        // 三个致命点（按危害排序）：
        //   1. `KeepResolveResultAlive(material.mainTexture)`：`mainTexture` 每次访问都返回
        //      **新的托管包装**，于是同一个贴图被反复塞进 `HashSet<UnityEngine.Object>`；
        //      该集合的 `Add`/`Remove` 要调 Unity 的 `GetHashCode`/`Equals` —— **那要访问
        //      native 指针**。贴图被 `UnloadUnusedAssets` / 换界面卸包收走之后，比较就落在
        //      已失效的 native 对象上 ⇒ `C0000005` **写访问违例**（dump：EIP 77CBF87E，
        //      params[0]=2 / params[1]=1，确定性复现）。
        //   2. `ResolveKeptArtAssets` 是**无上限**静态 List，且只在极少数时机 Clear ——
        //      32 位进程里把几百个原生对象永久钉住，是地址空间的纯粹浪费。
        //   3. 缓存把**材质引用**跨帧留着，而引擎在切界面时会整包卸载（`DestroyImmediate` +
        //      `assetBundle.Unload(true)`），缓存里于是躺着一批「已销毁但非 null」的材质，
        //      再被 `__result = cachedResult` 交出去 ⇒ 下游 `material.shader = …` 写成 AV。
        //
        // 教训：**不要缓存 Unity 原生对象、不要对可能已销毁的对象做字典/集合运算。**
        // 要「少扫几次」，只能缓存在**托管侧的入参**上，绝不能缓存 `UnityEngine.Object` 本身。

        // ---------------------------------------------------------------------------
        // 卡面 shader 切换（大图/详情变品红的根因）
        //
        // 引擎自己换卡面 shader 的两个入口（`CardShaderDefine.ReplaceShader` /
        // `ReplaceBaseShader`）都是 `material.shader = Shader.Find(<名字>)`，这一步有两个毛病：
        //   1. **不判空**：`Shader.Find` 在 shader 包还没进内存时返回 null，于是 `shader = null`，
        //      材质立刻渲染成品红 —— 卡牌一览（小图）不换 shader，点开的大图（CardDetailUI
        //      → `CardShaderDefine.ReplaceShader`）换了，所以症状正好是「小图正常、大图变紫」；
        //   2. **不搬贴图**：新旧 shader 的贴图属性名一旦不一致，卡面贴图就被丢掉，
        //      同样是品红；闪卡变体 shader（`Wizard/VariantCardShader`）换成普通卡 shader 时最容易中招，
        //      而借用别张卡卡面/被我们救回来的材质恰恰就是这种。
        //
        // 这里整个接管换 shader 的动作：先把所有贴图（含主贴图）抄下来，确认新 shader 找得到再换，
        // 换完按名字放回去，并保证主贴图不为空。找不到 shader 时保持原样并记一行日志 —— 宁可不换，
        // 也不能把一张好卡面换成品红。
        // ---------------------------------------------------------------------------
        private const string CardShaderDefaultName = "Wizard/Card/Basic_Front0_Back0_Normal";
        private const string CardShaderFoilName = "Wizard/VariantCardShader";

        /// <summary>
        /// 大图（<c>CardDetailUI.UpdateCardImage</c>）画完后把那张卡面材质的实际状态打一行：
        /// 材质名、shader、主贴图，以及卡面渲染器上挂的材质。排查「小图正常、大图变紫」时，
        /// 这一行能直接区分是「材质为 null」「材质没贴图」还是「贴图挂在别的属性名上」。每张卡只打一次。
        /// </summary>
        private static readonly HashSet<string> CardDetailFaceLog = [];

        /// <summary>描述一个 UITexture 的状态（诊断日志用，绝不抛）。</summary>
        private static string DescribeTexture(UITexture texture)
        {
            try
            {
                if (texture == null)
                {
                    return "<null>";
                }

                Material material = texture.material;
                return
                    (material == null ? "<no material>" : material.name) +
                    " shader=" + (material == null || material.shader == null ? "null" : material.shader.name) +
                    " tex=" + (texture.mainTexture == null ? "null" : texture.mainTexture.name);
            }
            catch
            {
                return "<err>";
            }
        }

        [HarmonyPatch(typeof(CardDetailUI), nameof(CardDetailUI.UpdateCardImage))]
        [HarmonyPostfix]
        private static void CardDetailUI_UpdateCardImage_Postfix(CardDetailUI __instance)
        {
            try
            {
                if (DiagSkipRenderStackHooks)
                {
                    return; // 诊断旁路：不修大图卡面、不做诊断遍历。
                }

                CardParameter data = __instance.CardData;
                int cardId = data != null ? data.CardId : 0;

                // 注意：**每次** UpdateCardImage 都要修。引擎每次重新取材质都会把
                // choiceBrave=false 的空材质再塞回 LOD（翻卡 / 放大 / 再次打开详情
                // 都会触发一次），如果按「每卡一次」去重，第二次起就没人修了——
                // 这正是「一开始正常、反复点击后变紫」的根源。修复本身幂等（只补
                // 空着的槽），重复执行无害；长日志仍按每卡一次去重。
                bool firstTime = CardDetailFaceLog.Add(cardId + ":" + __instance.IsEvolCard);
                Material face = __instance._cardMaterial;

                // rendererFaces 只服务于 firstTime 那条日志。★★2026-10-13 19:40 起**不再遍历子树**
                // （遍历会在已 Destroy 的复用池子物体上触发 native AV），改用组件上现成的
                // 卡面/图标字段 + 详情自己的 `_cardMaterial` 来描述状态。
                List<string> rendererFaces = firstTime ? [] : null;
                if (firstTime)
                {
                    try
                    {
                        Wizard.CardListTemplate template = __instance.GetComponent<Wizard.CardListTemplate>();
                        if (template != null)
                        {
                            UITexture cardTexture = template._cardTexture;
                            rendererFaces.Add(
                                "_cardTexture:" +
                                (cardTexture == null ? "<null>" : DescribeTexture(cardTexture)));
                            UITexture iconTexture = template._classIconTexture;
                            rendererFaces.Add(
                                "_classIconTexture:" +
                                (iconTexture == null ? "<null>" : DescribeTexture(iconTexture)));
                        }
                    }
                    catch
                    {
                        // 日志用途，失败无所谓。
                    }
                }

                if (firstTime)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] 详情卡面：card={cardId} evo={__instance.IsEvolCard} " +
                        $"_cardMaterial={(face == null ? "null" : face.name)} " +
                        $"shader={(face == null || face.shader == null ? "null" : face.shader.name)} " +
                        $"mainTexture={(face == null || face.mainTexture == null ? "null" : face.mainTexture.name)}; " +
                        $"渲染器：{string.Join(" | ", rendererFaces)}");
                }

                if (face == null || face.mainTexture == null)
                {
                    RestoreDetailFace(__instance, data);
                }

                // ★2026-10-13 20:xx 品红定点修复：引擎刚用静态缓存的 `_normalShader` /
                // `_premiumShader` 赋过 shader（UpdateCardImage 里那两处），而那份静态
                // 缓存可能正指着被 UnloadAssetBundle 强拆掉的原生对象。这里在**引擎干完
                // 之后**校验一次：是死 shader 就当场用新的 Shader.Find 顶上。
                // 注意：只需校验 detail 自己那份脸材质（`_cardMaterial`），它是
                // Instantiate 出来的独立克隆，改它不会污染共享资产。
                if (face != null)
                {
                    try
                    {
                        EnsureLiveCardShader(face, data != null && data.IsFoil);
                    }
                    catch
                    {
                        // 修复失败绝不影响详情界面。
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法检查详情卡面：{exception.Message}");
            }
        }

        private static readonly HashSet<int> DetailFaceRestoreLog = [];

        /// <summary>
        /// 组编卡组界面里每张卡（<c>Wizard.DeckCardEdit.CardObject</c>）的卡面自检：
        /// 只要某个渲染器的材质为空、或材质没有主贴图，就打一行日志（每张卡一次）。
        /// 目的是把「卡牌一览里某张卡图丢了」直接点名到卡号与材质状态，不用再猜。
        /// </summary>
        private static readonly HashSet<int> DeckCardFaceLog = [];

        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardObject), "ResetMaterial")]
        [HarmonyPostfix]
        private static void DeckCardObject_ResetMaterial_Postfix(Wizard.DeckCardEdit.CardObject __instance)
        {
            try
            {
                DiagBeat("ResetMaterial.Postfix 进入");

                if (DiagSkipTileHooks || DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：建卡栈内的 tile 钩子全部短路。
                }

                int cardId = __instance.CardId;
                GameObject cardObject = __instance.CardObj;
                if (cardObject == null)
                {
                    return;
                }

                // 卡组里那几十张卡走的是这条路（不是 CardListTemplate），同样要把它们的卡面包钉住，
                // 免得引擎回收时把那副牌的图带走。
                WatchCardTile(cardObject, cardId);
                DiagBeat("ResetMaterial.Postfix WatchCardTile 完成");

                if (!DeckCardFaceLog.Add(cardId))
                {
                    return;
                }

                List<string> brokenFace = [];
                List<string> brokenClassIcon = [];

                // ★★2026-10-13 19:53 判定修正 + 降噪：
                //   · 卡面显示靠的是 `UITexture.mainTexture`（反编译 `AttachCardTexture`:279
                //     直接 `_cardTexture.mainTexture = texture`），**`material == null` 是正常状态**
                //     （用默认材质显示）—— 原来拿 `material` 判「缺图」是错的，会误报。
                //     同理职业图标：`AttachNormalFrame`:417 只赋 `_classIconTexture.mainTexture`，
                //     从不设 `material` ⇒ 原来「`material == null` 即缺图标」对**每一格**都成立，
                //     于是刷了 182 行 Warning（纯误报）。
                //   · 现在只以 `mainTexture == null` 为判据，且日志降为 Debug（常规状态不刷 Warning）。
                try
                {
                    Wizard.CardListTemplate template = cardObject.GetComponent<Wizard.CardListTemplate>();
                    if (template != null)
                    {
                        UITexture cardTexture = template._cardTexture;
                        if (cardTexture != null && cardTexture.mainTexture == null)
                        {
                            brokenFace.Add("_cardTexture 缺贴图");
                        }

                        UITexture iconTexture = template._classIconTexture;
                        if (iconTexture != null && iconTexture.gameObject.activeInHierarchy &&
                            iconTexture.mainTexture == null)
                        {
                            brokenClassIcon.Add("_classIconTexture 缺贴图");
                        }
                    }
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogDebug($"[CardArt] 检查编辑卡组的卡失败（忽略）：{exception.Message}");
                }

                if (brokenFace.Count > 0 || brokenClassIcon.Count > 0)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] deck-edit card {cardId}: 卡面 {brokenFace.Count} 处、职业图标 " +
                        $"{brokenClassIcon.Count} 处没贴图 -> " +
                        string.Join(" | ", brokenFace.Concat(brokenClassIcon)));

                    // 只补卡面（职业图标交给引擎自己，见 RepairDeckCardFace 里的说明）。
                    if (brokenFace.Count > 0)
                    {
                        RepairDeckCardFace(cardObject, cardId, true, false);
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法检查编辑卡组的卡：{exception.Message}");
            }
        }

        private static readonly HashSet<int> DeckCardFaceRepaired = [];

        /// <summary>每张卡上一次「补卡面」的时间，用来限流（同一张卡 5 秒内只补一次）。</summary>
        private static readonly Dictionary<int, float> DeckCardFaceRepairedAt = [];

        /// <summary>
        /// 正在显示的卡牌一览格子（`UIBase_CardManager.SetCardTexture` 每次赋值都会登记）。
        ///
        /// 卡图丢失是间歇性的：格子建好时图是好的，之后**引擎回收资产**（common/temporary 那两套
        /// Unload）把材质/贴图带走，而没人再问一次。所以这里两手都要：
        ///   · 把这张卡的卡面包登记成「不卸载组」（`AssetManager.AddNoUnloadAssetGroupName`，
        ///     引擎自己就是用这个把 `card_foil` / `card_shader_common` 钉住的），从源头不让它被收走；
        ///   · 再定期复查格子，万一还是缺了（例如包被显式卸载）就重新补上。
        /// 格子销毁时解除钉住（按包名引用计数）。
        /// </summary>
        private sealed class WatchedCardTile
        {
            public GameObject Tile;
            public int CardId;
            public string PinnedBundle;

            /// <summary>引擎当初交给这一格的那份材质（含异画/闪卡变体）。</summary>
            public Material OriginalMaterial;

            /// <summary>那份材质的名字（例如 <c>1208410110_M</c>，后缀就说明了是哪个变体）。</summary>
            public string OriginalMaterialName;

            /// <summary>这份材质真正的来源包（借用别张卡的图时，跟卡号算出来的包不是同一个）。</summary>
            public string PinnedMaterialBundle;
        }

        /// <summary>
        /// 材质名 → 真正装着它的那个包（<c>1292140100_M</c> → <c>card_1292140000.unity3d</c>）。
        ///
        /// 剧情/BossRush 那批卡（卡号 930xxxxxx 之类）的卡面是**借**别的卡的图，
        /// 按自己的卡号算出来的包名关不住它 —— 只有按材质号算才能钉到"引擎实际去加载的那个包"。
        /// </summary>
        private static string BundleFromMaterialName(string materialName)
        {
            if (string.IsNullOrEmpty(materialName))
            {
                return null;
            }

            string digits = materialName.EndsWith("_M", StringComparison.OrdinalIgnoreCase)
                ? materialName.Substring(0, materialName.Length - 2)
                : materialName;

            if (digits.Length < 10)
            {
                return null;
            }

            for (int i = 0; i < digits.Length; i++)
            {
                if (digits[i] < '0' || digits[i] > '9')
                {
                    return null;
                }
            }

            if (!long.TryParse(digits, out long materialId) || materialId <= 0)
            {
                return null;
            }

            return "card_" + (materialId - (materialId % 100)) + ".unity3d";
        }

        private static readonly List<WatchedCardTile> WatchedCardTiles = [];

        /// <summary>包名 → 引用计数。同一个包（一组 4 张卡的材质/贴图）被多张卡共用。</summary>
        private static readonly Dictionary<string, int> PinnedArtGroups =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 钉住的包上限 —— 这是**真的上限**：到顶之后不再往名单里加。
        ///
        /// 之前是「先加进字典、再判上限」，超限的那些包字典里有、引擎那边却没登记，
        /// 于是 <see cref="IsArtBundlePinned"/> 会为它们拦住卸载（拦的是从来没钉过的包），
        /// 而字典又一直涨。现在到顶直接不加，两个问题一起没有。
        /// 卡组自己的包走 <c>force</c>，永远钉得上（玩家正在看的那副牌不能丢图）。
        /// </summary>
        private const int MaxPinnedArtGroups = 800;

        private static int PinnedArtGroupRegistrations;

        /// <summary>把一张卡的卡面包登记为「不卸载」。</summary>
        private static void PinArtGroup(string bundle, bool force = false)
        {
            if (string.IsNullOrEmpty(bundle) || Toolbox.AssetManager == null)
            {
                return;
            }

            if (PinnedArtGroups.TryGetValue(bundle, out int count))
            {
                PinnedArtGroups[bundle] = count + 1;
                return;   // 已经登记过：只加引用计数
            }

            if (!force && PinnedArtGroupRegistrations >= MaxPinnedArtGroups)
            {
                WarnArtSlotOnce(
                    "art-pin-limit",
                    $"卡图固定数量已达上限（{MaxPinnedArtGroups} 个包）；更新的卡格子改用修复路径");

                // **不登记**：既不进字典，也不进引擎名单 —— 这样 UnpinArtGroup 不会误删，
                // IsArtBundlePinned 也不会为一个没钉过的包去拦卸载。
                return;
            }

            PinnedArtGroups[bundle] = 1;
            PinnedArtGroupRegistrations++;

            try
            {
                Toolbox.AssetManager.AddNoUnloadAssetGroupName(bundle);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法固定 '{bundle}'：{exception.Message}");
            }
        }

        /// <summary>释放一次引用；归零时让引擎可以正常回收。</summary>
        private static void UnpinArtGroup(string bundle)
        {
            if (string.IsNullOrEmpty(bundle) || !PinnedArtGroups.TryGetValue(bundle, out int count))
            {
                return;
            }

            if (count > 1)
            {
                PinnedArtGroups[bundle] = count - 1;
                return;
            }

            PinnedArtGroups.Remove(bundle);
            PinnedArtGroupRegistrations = Math.Max(0, PinnedArtGroupRegistrations - 1);

            try
            {
                Toolbox.AssetManager?.RemoveUnloadAssetGroupName(bundle);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法取消固定 '{bundle}'：{exception.Message}");
            }
        }

        /// <summary>这张卡的卡面包名（已按重定向规则算好），取不到就返回 null。</summary>
        private static string ResolveCardArtBundle(int cardId)
        {
            try
            {
                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                CardParameter parameter = master?.GetCardParameterFromId(cardId);
                if (parameter == null || parameter.ResourceCardId <= 0 || Toolbox.ResourcesManager == null)
                {
                    return null;
                }

                CardBasePrm.CharaType charType = parameter.CharType;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                return ResolveArtBundleName(Toolbox.ResourcesManager, parameter.ResourceCardId, type);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static float _nextCardFaceCheckAt;

        /// <summary>由 Plugin.Update 调用：定期复查正在显示的卡牌一览格子，缺图就补。</summary>
        internal static void Tick()
        {
            // 借图包按需加载的消费点：每帧最多发起一个，且已离开 FindCardMaterial
            // 的调用栈（不再与引擎翻页加载协程同帧竞争 loadSemaphore）。
            ProcessPendingArtBundleLoads();

            // ★★2026-10-13 19:45 「打开一览卡死」修复：**去掉「每秒把整张看护表重排进队列」**。
            //
            // 原来这里每秒对最多 400 个 `WatchedCardTiles` 逐个 `EnqueueInspect`，
            // 而 `EnqueueInspect` 的去重是线性扫 `PendingInspectTiles`（长度同样可达 400）
            // ⇒ 一秒内 400×400 = 16 万次比较 + 每次 `DrainInspectQueue` 的 `RemoveAt` 又是
            // O(n) 搬移；再叠上每帧 8 次 `InspectCardTile`（每次还要 `AddKept` 线性扫 128、
            // `PinArtGroup` 字典写入、`SetLastGoodFace`…）⇒ 主线程被这份"自维护"吃满，
            // 进一览就卡死（日志确认：`第 1 页建完` 之后再无翻页，`InspectCardTile 进入` 计数为 0）。
            //
            // 判据：格子缺图本来就**不需要每秒主动复查** ——
            //   · `CardListTemplate.AttachCardTexture` prefix 在建格那一刻就把贴图递进去了；
            //   · `DeckCardObject.ResetMaterial` postfix / `SetCardTexture` postfix 也已登记看护；
            //   · 真正的"引擎回收导致变黑"由 `RetryPendingWarmUps`（只在有挂起项时才跑）兜。
            // 所以这里只保留**低频、且只在有挂起时才有开销**的两项。
            DrainInspectQueue();

            if (UnityEngine.Time.realtimeSinceStartup < _nextCardFaceCheckAt)
            {
                return;
            }

            _nextCardFaceCheckAt = UnityEngine.Time.realtimeSinceStartup + CardFaceCheckIntervalSeconds;

            // 卡组刚打开：等这一拍（卡表、卡面包都已经热了）再整批预热这副牌的卡面。
            // 挂起时数据还没就绪（实测 14 张只成 3 张），这里做就成了 14/14。
            if (DeckWarmUpPending)
            {
                DeckWarmUpPending = false;
                if (DeckPinnedCardIds.Count > 0)
                {
                    WarmUpDeckCardFaces(DeckPinnedCardIds);
                }
            }

            // 预热时没取到的（借图包还在加载）：**只在确实有挂起项时才做**，包一到就贴上。
            RetryPendingWarmUps();

            // 看护表的清理：只做「扫一遍把已销毁的格子摘掉」，**不再重新入队**。
            // 这一步是 O(表长) 的纯托管比较，且低频（见 CardFaceCheckIntervalSeconds）。
            PruneWatchedCardTiles();
        }

        /// <summary>看护表清理/预热检查的间隔（秒）。原来 1s 太频繁，改成 5s。</summary>
        private const float CardFaceCheckIntervalSeconds = 5f;

        /// <summary>把已销毁的看护格子摘掉并解除钉包。**不做重新入队**（见 <see cref="Tick"/> 的说明）。</summary>
        private static void PruneWatchedCardTiles()
        {
            for (int index = WatchedCardTiles.Count - 1; index >= 0; index--)
            {
                WatchedCardTile watched = WatchedCardTiles[index];
                if (watched == null || watched.Tile == null)
                {
                    UnpinArtGroup(watched?.PinnedBundle);
                    UnpinArtGroup(watched?.PinnedMaterialBundle);
                    WatchedCardTiles.RemoveAt(index);
                }
            }
        }

        /// <summary>每帧最多复查多少个格子。数值小是为了让摊平足够细（60fps 下 ≈ 4 秒一轮全表）。</summary>
        private const int InspectPerFrame = 8;

        /// <summary>待复查的格子（先进先出）。同一格已在队里时不重复入队。</summary>
        private static readonly Queue<InspectRequest> PendingInspections = new Queue<InspectRequest>();

        private static readonly List<GameObject> PendingInspectTiles = new List<GameObject>();

        private struct InspectRequest
        {
            public GameObject Tile;
            public int CardId;
        }

        /// <summary>
        /// 把一格排进「待复查」队列。<see cref="Tick"/> 每帧只消费 <see cref="InspectPerFrame"/> 个，
        /// 于是几百格的复查被摊到多帧，不再集中在同一帧 —— 这是消除 GC 崩溃的关键之一。
        /// </summary>
        private static void EnqueueInspect(GameObject tile, int cardId)
        {
            if (tile == null || cardId <= 0)
            {
                return;
            }

            // ★ 去重也走引用比较：`HashSet<GameObject>` 的 Add/Remove 会触发
            //   `GetHashCode`/`Equals`，对「刚被销毁、但托管引用还在」的对象是同一类
            //   失效地址访问（见 AddKept 的说明）。队列本身很短（≤400），线性扫可接受。
            for (int i = 0; i < PendingInspectTiles.Count; i++)
            {
                if (ReferenceEquals(PendingInspectTiles[i], tile))
                {
                    return;   // 已在队列里，不重复排队
                }
            }

            PendingInspectTiles.Add(tile);
            PendingInspections.Enqueue(new InspectRequest { Tile = tile, CardId = cardId });
        }

        /// <summary>
        /// 每帧消费至多 <see cref="InspectPerFrame"/> 个格子。
        ///
        /// 队里那一格已经销毁时**只做解钉**（照旧），不复查。
        /// 这一步**绝不会**反向再调用 <see cref="EnqueueInspect"/>（不会自我续队），
        /// 所以队列长度天然有界（上界 = 看护表容量 400 + 当次请求量）。
        /// </summary>
        private static void DrainInspectQueue()
        {
            int budget = InspectPerFrame;
            while (budget-- > 0 && PendingInspections.Count > 0)
            {
                InspectRequest request = PendingInspections.Dequeue();
                RemovePendingInspect(request.Tile);

                if (request.Tile == null)
                {
                    continue;
                }

                InspectCardTile(request.Tile, request.CardId, repair: true);
            }
        }

        /// <summary>按引用从待复查名单里移除一格（见 <see cref="EnqueueInspect"/> 的说明）。</summary>
        private static void RemovePendingInspect(GameObject tile)
        {
            for (int i = 0; i < PendingInspectTiles.Count; i++)
            {
                if (ReferenceEquals(PendingInspectTiles[i], tile))
                {
                    PendingInspectTiles.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// 对「包装载还没到位」的那几张牌再试一次卡面。只做内存查询（<c>FindCardMaterialSafe</c>
        /// 命中就返回），取不到不触发任何加载，所以每秒一轮也没有代价。
        /// </summary>
        private static void RetryPendingWarmUps()
        {
            if (WarmUpRetryPending.Count == 0)
            {
                return;
            }

            try
            {
                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                if (master == null)
                {
                    return;
                }

                int recovered = 0;
                for (int index = WarmUpRetryPending.Count - 1; index >= 0; index--)
                {
                    int cardId = WarmUpRetryPending[index];
                    CardParameter parameter = master.GetCardParameterFromId(cardId);
                    if (parameter == null || parameter.ResourceCardId <= 0)
                    {
                        WarmUpRetryPending.RemoveAt(index);
                        continue;
                    }

                    CardBasePrm.CharaType charType = parameter.CharType;
                    ResourcesManager.AssetLoadPathType type =
                        CardBasePrm.IsSpellCard(charType)
                            ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                            : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                    Material material = FindCardMaterialSafe(
                        parameter.ResourceCardId, type, false, false, charType, false);

                    if (material == null || material.mainTexture == null)
                    {
                        ResourcesManager.AssetLoadPathType otherType =
                            type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                                ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                                : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
                        material = FindCardMaterialSafe(
                            parameter.ResourceCardId, otherType, false, false, charType, false);
                    }

                    if (material == null || material.mainTexture == null)
                    {
                        continue;   // 还没到，下一拍再看
                    }

                    KeepArtAssetsAlive(material, true);
                    SetLastGoodFace(cardId, material);
                    WarmUpRetryPending.RemoveAt(index);
                    recovered++;
                }

                if (recovered > 0)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] 借图包装载完成，补上了 {recovered} 张卡组卡面" +
                        (WarmUpRetryPending.Count > 0 ? $"（还剩 {WarmUpRetryPending.Count} 张在等）。" : "。"));
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法重试待补的卡组卡面：{exception.Message}");
            }
        }

        private static void WatchCardTile(GameObject tile, int cardId)
        {
            if (tile == null || cardId <= 0)
            {
                return;
            }

            if (WatchedCardTiles.Count > 400)
            {
                WatchedCardTile dropped = WatchedCardTiles[0];
                UnpinArtGroup(dropped?.PinnedBundle);
                UnpinArtGroup(dropped?.PinnedMaterialBundle);
                WatchedCardTiles.RemoveRange(0, 200);
            }

            foreach (WatchedCardTile item in WatchedCardTiles)
            {
                if (item != null && ReferenceEquals(item.Tile, tile))
                {
                    // 同一格可能被重复赋值（例如换卡面）：把「原始材质」更新成最新的那份。
                    Material current = FindTileFaceMaterial(tile);
                    if (current != null)
                    {
                        item.OriginalMaterial = current;
                        item.OriginalMaterialName = current.name;

                        string currentBundle = BundleFromMaterialName(current.name);
                        if (!string.IsNullOrEmpty(currentBundle) &&
                            !string.Equals(currentBundle, item.PinnedMaterialBundle, StringComparison.OrdinalIgnoreCase))
                        {
                            UnpinArtGroup(item.PinnedMaterialBundle);
                            PinArtGroup(currentBundle);
                            item.PinnedMaterialBundle = currentBundle;
                        }
                    }

                    return;
                }
            }

            string bundle = ResolveCardArtBundle(cardId);
            PinArtGroup(bundle);

            Material face = FindTileFaceMaterial(tile);

            // 借图卡的图在**别的卡**的包里：按材质号再钉一次，才真的护住它。
            string materialBundle = BundleFromMaterialName(face != null ? face.name : null);
            PinArtGroup(materialBundle);

            WatchedCardTiles.Add(new WatchedCardTile
            {
                Tile = tile,
                CardId = cardId,
                PinnedBundle = bundle,
                OriginalMaterial = face,
                OriginalMaterialName = face != null ? face.name : null,
                PinnedMaterialBundle = materialBundle
            });
        }

        /// <summary>这一格在不在看护表里。</summary>
        private static WatchedCardTile FindWatchedTile(GameObject tile)
        {
            if (tile == null)
            {
                return null;
            }

            foreach (WatchedCardTile item in WatchedCardTiles)
            {
                if (item != null && ReferenceEquals(item.Tile, tile))
                {
                    return item;
                }
            }

            return null;
        }

        /// <summary>
        /// 按**材质号**把同一个变体取回来（<c>1208410110_M</c> → 1208410110）：
        /// 引擎的 `FindCardMaterial` 对 10 位材质号是直接当材质号用的，所以能精确命中原先那一份。
        /// </summary>
        private static Material FindCardMaterialByMaterialName(
            string materialName,
            CardParameter parameter,
            ResourcesManager.AssetLoadPathType type,
            CardBasePrm.CharaType charType)
        {
            if (string.IsNullOrEmpty(materialName))
            {
                return null;
            }

            string digits = materialName.EndsWith("_M", StringComparison.OrdinalIgnoreCase)
                ? materialName.Substring(0, materialName.Length - 2)
                : materialName;

            for (int i = 0; i < digits.Length; i++)
            {
                if (digits[i] < '0' || digits[i] > '9')
                {
                    return null;
                }
            }

            if (digits.Length < 10 || !int.TryParse(digits, out int materialId) || materialId <= 0)
            {
                return null;
            }

            Material material = FindCardMaterialSafe(materialId, type, false, false, charType, false);
            if (material != null && material.mainTexture != null)
            {
                return material;
            }

            if (TryLoadArtSourceBundleOnDemand(materialId, type))
            {
                material = FindCardMaterialSafe(materialId, type, false, false, charType, false);
                if (material != null && material.mainTexture != null)
                {
                    return material;
                }
            }

            ResourcesManager.AssetLoadPathType otherType =
                type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                    : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

            material = FindCardMaterialSafe(materialId, otherType, false, false, charType, false);
            return material != null && material.mainTexture != null ? material : null;
        }

        /// <summary>
        /// 这一格当前用的卡面材质。优先取 <c>*CardTexture*</c> 那个 UITexture 上的，
        /// 取不到再从非 ClassIcon 的渲染器里挑第一个。
        /// </summary>
        /// <summary>
        /// 取一格当前显示的卡面材质。
        ///
        /// ★★2026-10-13 19:40 **根治重写**：「打开卡牌一览即崩」的真凶就是本方法原来
        /// 用 <see cref="WalkTileChildren"/> 深递归遍历整棵子树（native `childCount` /
        /// `GetChild`），而遍历时节点可能是**「托管对象还在、native 侧已 Destroy」**
        /// 的复用池格子子物体 —— 一次 native 访问就落进已释放内存 ⇒ `C0000005`
        /// （崩前最后一行恰好是 `[Trace] InspectCardTile 进入`，之后再也写不出东西）。
        ///
        /// **关键事实：完全不需要遍历！** `CardListTemplate` 上有现成的 public 字段
        /// （反编译 `Wizard/CardListTemplate.cs`）：
        ///   `public UITexture _cardTexture;`(:67)、`public UITexture _classIconTexture;`(:73)
        /// 卡面就挂在 `_cardTexture` 上、职业图标挂在 `_classIconTexture` 上。
        /// 于是本方法改成：`tile.GetComponent&lt;CardListTemplate&gt;()` 一次，然后读这两个字段 ——
        /// **零递归、零子物体访问、零分配**，从根上消除崩溃面，功能完全等价。
        /// </summary>
        private static Material FindTileFaceMaterial(GameObject tile)
        {
            if (tile == null)
            {
                return null;
            }

            try
            {
                Wizard.CardListTemplate template = tile.GetComponent<Wizard.CardListTemplate>();
                if (template == null)
                {
                    return null;
                }

                UITexture cardTexture = template._cardTexture;
                if (cardTexture == null)
                {
                    return null;
                }

                return cardTexture.material;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 取卡面材质失败（忽略）：{exception.Message}");
                return null;
            }
        }

        /// <summary>
        /// 卡格子子树缓冲的**空闲池**（按线程各自持有）。<see cref="WalkTileChildren"/> 从这里
        /// 借一个、用完归还；若调用方在遍历期间又调了一次（重入），池为空就新分配一个 ——
        /// 于是重入不会踩到正在用的那份缓冲。稳态下零分配。
        ///
        /// 用 <c>[ThreadStatic]</c> 是因为补丁会被 Unity 主线程与资源加载线程同时走到；
        /// 共用一个池会互相踩。
        /// </summary>
        [ThreadStatic]
        private static List<List<Transform>> TileChildrenPool;

        /// <summary>当前线程正在使用的缓冲栈（栈顶 = 最内层 <see cref="WalkTileChildren"/> 的缓冲）。</summary>
        [ThreadStatic]
        private static List<List<Transform>> TileChildrenInUse;

        /// <summary>
        /// 当前线程正在遍历的缓冲（<see cref="WalkTileChildren"/> 借用后由调用方立即读取）。
        /// 与 <see cref="TileChildrenInUse"/> 的栈顶是同一个对象。
        /// </summary>
        [ThreadStatic]
        private static List<Transform> TileChildren;

        /// <summary>
        /// 把 <paramref name="root"/> 的**整棵子树**摊进 <see cref="TileChildren"/>（含自身，
        /// 与原 <c>GetComponentsInChildren&lt;T&gt;(true)</c> 的 includeInactive 语义一致），
        /// 用完请调用 <see cref="EndWalkTileChildren"/> 归还缓冲。
        ///
        /// 这是 <c>GetComponentsInChildren&lt;T&gt;(true)</c> 的等价替代：同样深层遍历、
        /// 同样包含未激活对象，区别只在于**不分配托管数组**（复用缓冲）且不一次性
        /// 泛型实例化原生数组。缓冲容量按需增长，之后不再分配。
        /// </summary>
        private static void WalkTileChildren(GameObject root)
        {
            List<List<Transform>> pool = TileChildrenPool;
            if (pool == null)
            {
                pool = new List<List<Transform>>(4);
                TileChildrenPool = pool;
            }

            List<List<Transform>> inUse = TileChildrenInUse;
            if (inUse == null)
            {
                inUse = new List<List<Transform>>(4);
                TileChildrenInUse = inUse;
            }

            List<Transform> buffer;
            if (pool.Count > 0)
            {
                int last = pool.Count - 1;
                buffer = pool[last];
                pool.RemoveAt(last);
                buffer.Clear();
            }
            else
            {
                buffer = new List<Transform>(32);
            }

            inUse.Add(buffer);
            TileChildren = buffer;

            CollectChildren(root != null ? root.transform : null, buffer);
        }

        /// <summary>
        /// 归还 <see cref="WalkTileChildren"/> 借用的缓冲。**遍历结束后必须调用**
        /// （<c>try/finally</c> 里调），否则重入保护会退化成每次新分配。
        /// </summary>
        private static void EndWalkTileChildren()
        {
            List<List<Transform>> inUse = TileChildrenInUse;
            if (inUse == null || inUse.Count == 0)
            {
                return;
            }

            int last = inUse.Count - 1;
            List<Transform> buffer = inUse[last];
            inUse.RemoveAt(last);
            TileChildren = inUse.Count > 0 ? inUse[inUse.Count - 1] : null;

            TileChildrenPool.Add(buffer);
        }

        /// <summary>
        /// 递归收集 <paramref name="node"/> 及其所有子孙 Transform。
        ///
        /// ★2026-10-13 19:40 加固：本方法原来直接 `node.childCount` / `node.GetChild(i)`。
        /// 崩溃日志证明「打开一览」时崩在这里（最后一行 `[Trace] InspectCardTile 进入`，
        /// 之后再也写不出东西）—— 因为这两个都是 **native 调用**，而遍历到的节点可能是
        /// **「托管对象还在、native 侧已被 Destroy」** 的复用池格子子物体：
        /// 此时 `node == null`（Unity 重载）可能仍判为 **false**（引用还没被 Unity 标记），
        /// 但对它调 `childCount` 就落在已释放的原生内存 ⇒ `C0000005`。
        ///
        /// 现在的策略：**任何一次 native 访问都单独包起来，并且访问后立刻复核对象是否还活着**；
        /// 一旦发现失效就**当场停止这一支的递归**（不抛、不继续）。宁可少收几个子节点
        /// （只影响"这一格的图标/卡面判定"这种锦上添花的事），也绝不在 native 上踩空。
        /// </summary>
        private static void CollectChildren(Transform node, List<Transform> buffer)
        {
            if (node == null)
            {
                return;
            }

            buffer.Add(node);

            // 访问前复核：Unity 的 `== null` 已把"已销毁"判为 null，这里再挡一次
            // （可能在上一步 buffer.Add 之后才被销毁）。
            if (node == null)
            {
                return;
            }

            int count;
            try
            {
                count = node.childCount;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] childCount 访问异常（忽略）：{exception.GetType().Name}");
                return;
            }

            if (count <= 0 || count > MaxTileChildrenPerNode)
            {
                // 异常大的 childCount = 原生结构已损坏的征兆：不递归，避免踩进野指针。
                if (count > MaxTileChildrenPerNode)
                {
                    Plugin.Logger.LogDebug($"[CardArt] childCount={count} 异常，跳过该支递归。");
                }

                return;
            }

            for (int i = 0; i < count; i++)
            {
                Transform child;
                try
                {
                    child = node.GetChild(i);
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogDebug($"[CardArt] GetChild({i}) 访问异常（忽略）：{exception.GetType().Name}");
                    break;
                }

                if (child == null)
                {
                    continue;
                }

                CollectChildren(child, buffer);
            }
        }

        /// <summary>单个节点允许的最大子节点数（超过即视为原生结构异常，停止递归）。</summary>
        private const int MaxTileChildrenPerNode = 512;

        /// <summary>当前正在编辑的这副牌钉住的包（换卡组时整批放开）。</summary>
        private static readonly List<string> DeckPinnedBundles = [];

        /// <summary>这些包对应哪些卡号（增量添加时用来去重）。</summary>
        private static readonly HashSet<int> DeckPinnedCardIds = [];

        /// <summary>
        /// 打开/刷新卡组编辑时把**这副牌里所有卡**的卡面包登记进「不卸载」名单。
        ///
        /// 关键在**时机**：引擎只在**加载这个资产的时候**读那份名单
        /// （`AssetHandle._Load` 里用 `filename.StartsWith(名字)` 判断，命中就不再标成"可回收"）。
        /// 所以必须赶在它们被加载之前登记。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.DeckCardEditUI), "LoadDeckCard")]
        [HarmonyPrefix]
        private static void DeckCardEditUI_LoadDeckCard_Prefix(List<int> idList)
        {
            PinDeckArtwork(idList, "DeckCardEditUI.LoadDeckCard");
        }

        /// <summary>真正干活的入口在 CardBundleController 上，两个都拦一次（谁先到就用谁）。</summary>
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardBundleController), nameof(Wizard.DeckCardEdit.CardBundleController.LoadDeckCard))]
        [HarmonyPrefix]
        private static void CardBundleController_LoadDeckCard_Prefix(List<int> idList)
        {
            PinDeckArtwork(idList, "CardBundleController.LoadDeckCard");
        }

        /// <summary>
        /// 整副牌重新载入（新建/切换/自动组牌）时：整批解开旧的，再按新的卡表钉一遍。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardBundleController), nameof(Wizard.DeckCardEdit.CardBundleController.ReloadDeckCard))]
        [HarmonyPrefix]
        private static void CardBundleController_ReloadDeckCard_Prefix(List<int> cardIdList)
        {
            PinDeckArtwork(cardIdList, "CardBundleController.ReloadDeckCard");
        }

        /// <summary>
        /// **编辑途中往卡组里加卡**：新加的卡也要在它们被加载之前钉住，否则加进来的那几张
        /// 依旧会被引擎回收带走（只钉住"打开时那一批"是不够的）。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardBundleController), nameof(Wizard.DeckCardEdit.CardBundleController.CreateDeckAddCard))]
        [HarmonyPrefix]
        private static void CardBundleController_CreateDeckAddCard_Prefix(List<int> addIdList)
        {
            PinDeckArtworkAdditions(addIdList, "CreateDeckAddCard");
        }

        /// <summary>
        /// 自动组牌（<c>CreateAutoDeck</c> 会整批换牌）之后，按当前卡组区里的卡再钉一遍。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.DeckCardEdit.CardBundleController), nameof(Wizard.DeckCardEdit.CardBundleController.SetSelectionArea))]
        [HarmonyPrefix]
        private static void CardBundleController_SetSelectionArea_Prefix(List<int> cardIdList)
        {
            PinDeckArtwork(cardIdList, "SetSelectionArea");
        }

        /// <summary>
        /// **拦住引擎卸载这些包** —— 这是「编辑卡组到一半卡面变黑」的非破坏性根治。
        ///
        /// 引擎的 `AssetHandle._Load` 里钉子只被读一次（反编译原文）：
        ///
        ///   bool pinned = false;
        ///   for (i = 0; i &lt; Toolbox.AssetManager.NoUnloadAssetName.Count; i++)
        ///       if (handle.filename.StartsWith(NoUnloadAssetName[i])) pinned = true;
        ///   ...
        ///   if (!handle.unloadCommon &amp;&amp; !pinned &amp;&amp; unityAssetBundle != null)
        ///       unityAssetBundle.Unload(false);
        ///
        /// 所以钉子只管「**加载那一刻**」：卡组里的卡如果是卡池先加载的，我们登记钉子时那一刻早过了，
        /// 之后引擎卸载它谁也拦不住 → 卡面变黑 → 还得等我们异步把包拉回来（实测 `123041021` 的借图包）。
        ///
        /// 「先卸掉再带钉重载」那条路是**错的**：卸载会把正在显示的图一起销毁（`UnloadAssetBundle`
        /// 里是逐个 `DestroyImmediate`），实测丢一堆卡图；托管引用也挡不住它。
        /// 所以改成**在引擎动手的那一刻拒绝**：只要是我们在钉的包，`AssetHandle.Unload` 与
        /// `AssetManager.UnloadAssetBundle` 一律跳过 —— 包一直留在内存里，卡图自然不会再丢。
        /// 钉子是引用计数的（<see cref="PinnedArtGroups"/>），解钉（换卡组/滚出屏幕）后立刻恢复原样。
        /// </summary>
        [HarmonyPatch(typeof(AssetHandle), nameof(AssetHandle.Unload))]
        [HarmonyPrefix]
        private static bool AssetHandle_Unload_Prefix(AssetHandle __instance)
        {
            try
            {
                if (DiagSkipCardArtPipeline)
                {
                    // 诊断旁路：钉包一并关掉，让引擎按原版逻辑卸载。
                    // ⚠️ 这一项会让一览快速翻页时卡面变黑/变紫红（要重新解析才回得来），
                    //    诊断模式下这是**预期现象**，别当作"管线有问题"。
                    return true;
                }

                string name = __instance?.filename;
                if (string.IsNullOrEmpty(name) || !IsArtBundlePinned(name))
                {
                    return true;
                }

                // 顺手把引用数抬到 1：引擎是拿它判「还有人在用吗」的，留着 0 别处还会再来卸一次。
                if (__instance.reference <= 0)
                {
                    __instance.reference = 1;
                }

                return false;   // 这个包我们在用，别卸
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法阻止资源卸载：{exception.Message}");
                return true;
            }
        }

        /// <summary>
        /// `AssetManager.UnloadAssetBundle` 那条路会逐个 `DestroyImmediate` 包里的资产，
        /// 托管引用挡不住它，所以同样按钉子拒绝。
        /// </summary>
        [HarmonyPatch(typeof(AssetManager), nameof(AssetManager.UnloadAssetBundle))]
        [HarmonyPrefix]
        private static bool AssetManager_UnloadAssetBundle_Prefix(string assetName)
        {
            try
            {
                if (DiagSkipCardArtPipeline)
                {
                    // 诊断旁路：见 AssetHandle_Unload_Prefix 的说明。
                    return true;
                }

                return string.IsNullOrEmpty(assetName) || !IsArtBundlePinned(assetName);
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>
        /// 这个包是不是我们在钉的。比较时统一用「不带目录、不带扩展名」的文件名，
        /// 免得因为引擎那边名字写法不同（带不带路径、带不带 .unity3d）而漏判。
        /// </summary>
        private static bool IsArtBundlePinned(string assetName)
        {
            if (string.IsNullOrEmpty(assetName))
            {
                return false;
            }

            string wanted = Path.GetFileNameWithoutExtension(assetName);
            if (string.IsNullOrEmpty(wanted))
            {
                return false;
            }

            if (PinnedArtGroups.ContainsKey(assetName) ||
                PinnedArtGroups.ContainsKey(wanted) ||
                PinnedArtGroups.ContainsKey(wanted + ".unity3d"))
            {
                return true;
            }

            foreach (string pinned in PinnedArtGroups.Keys)
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(pinned), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 卡组一打开（<c>LoadDeckCard</c> 的 prefix，早于这一格的贴图被创建）就把这副牌每张卡的
        /// 卡面**先自己解析一遍**：
        /// <list type="bullet">
        ///   <item>学会「这个材质号实际在 <c>/Field/Materials</c> 还是 <c>/Spell/Materials</c>」——
        ///         引擎下一次自己取的时候，路径就会被我们那个 postfix 纠正，一次就成功；</item>
        ///   <item>借图（异画/借图卡）的包**现在就开始按需加载**，而不是等引擎取不到、我们 1 秒后再补
        ///         （实测：`123041021` 的图在 <c>card_1230410200.unity3d</c> 的 <c>/Field/Materials</c> 下，
        ///         引擎按 Spell 目录取不到 → 卡面黑着，等我们异步把包拉进来才补上，黑了好几秒）；</item>
        ///   <item>拿到的材质做保活并记进缓存，这一局里不会再被回收。</item>
        /// </list>
        /// 卡组只有几十张，这个代价可以接受；卡牌一览那种上万张的列表绝不能这么干。
        /// </summary>
        private static void WarmUpDeckCardFaces(IEnumerable<int> cardIds)
        {
            if (cardIds == null)
            {
                return;
            }

            try
            {
                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                if (master == null)
                {
                    return;
                }

                int warmed = 0;
                List<int> failed = [];
                int total = 0;
                foreach (int cardId in cardIds.Distinct())
                {
                    total++;
                    CardParameter parameter = master.GetCardParameterFromId(cardId);
                    if (parameter == null || parameter.ResourceCardId <= 0)
                    {
                        continue;
                    }

                    CardBasePrm.CharaType charType = parameter.CharType;
                    ResourcesManager.AssetLoadPathType type =
                        CardBasePrm.IsSpellCard(charType)
                            ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                            : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                    Material material = ResolveCardFaceMaterial(cardId, parameter, null, type, charType);
                    if (material == null || material.mainTexture == null)
                    {
                        // 卡型与实际借图目录不一致的卡：另一种目录也试一次（顺手把目录知识学会）。
                        ResourcesManager.AssetLoadPathType otherType =
                            type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                                ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                                : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
                        material = ResolveCardFaceMaterial(cardId, parameter, null, otherType, charType);
                    }

                    if (material != null && material.mainTexture != null)
                    {
                        // 卡组自己的卡：进"永不淘汰"的那份保活名单。
                        KeepArtAssetsAlive(material, true);
                        SetLastGoodFace(cardId, material);
                        warmed++;
                    }
                    else
                    {
                        failed.Add(cardId);
                    }
                }

                // 提到 Info：这是判断「卡组打开时预热有没有真的跑到」的唯一依据；
                // 预热不到的卡号一并列出来（那些就是打开卡组时会先黑一下的卡）。
                Plugin.Logger.LogDebug(
                    $"[CardArt] 卡组卡面预热：{warmed}/{total} 张已就绪" +
                    (failed.Count > 0 ? $"；暂时取不到卡面的（借图包还在按需加载，加载完会自动再试）：{string.Join(", ", failed)}" : "。"));

                // 取不到的排进重试名单：Tick 每秒会用「只查不加载」的便宜方式再看一眼，
                // 借图包一到就立刻贴上（不用等玩家操作或下一次刷新）。
                WarmUpRetryPending.Clear();
                WarmUpRetryPending.AddRange(failed);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法预热卡组卡面：{exception.Message}");
            }
        }

        /// <summary>
        /// 增量钉住新加入的卡。
        ///
        /// 用**卡号**记身份（同一张卡在卡组里可以有多张、同一个包里又有 4 张卡的材质），
        /// 所以「加卡」只补钉没钉过的卡号；「删卡」故意**不解钉**（删掉一张同名卡时，
        /// 同名卡可能还在卡组里），留到整副重载或离开编辑界面时一起放开 —— 代价只是几个包的常驻，
        /// 换来的是绝不因为解钉时机判断错而把还在用的图放掉。
        /// </summary>
        private static void PinDeckArtworkAdditions(List<int> addIdList, string source)
        {
            try
            {
                if (addIdList == null || addIdList.Count == 0)
                {
                    return;
                }

                int pinned = 0;
                foreach (int cardId in addIdList.Distinct())
                {
                    if (cardId <= 0 || !DeckPinnedCardIds.Add(cardId))
                    {
                        continue;
                    }

                    string bundle = ResolveCardArtBundle(cardId);
                    if (string.IsNullOrEmpty(bundle))
                    {
                        continue;
                    }

                    PinArtGroup(bundle, true);   // 卡组里的卡：永远钉得上（不受 800 上限影响）
                    if (!DeckPinnedBundles.Contains(bundle))
                    {
                        DeckPinnedBundles.Add(bundle);
                    }

                    pinned++;
                }

                if (pinned > 0)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] 编辑中新增 {pinned} 张卡，已同步登记它们的卡面包为不卸载（{source}）。");
                }

                WarmUpDeckCardFaces(addIdList);
                DeckWarmUpPending = false;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法固定新增的卡：{exception.Message}");
            }
        }

        private static void PinDeckArtwork(List<int> idList, string source)
        {
            try
            {
                foreach (string bundle in DeckPinnedBundles)
                {
                    UnpinArtGroup(bundle);
                }

                DeckPinnedBundles.Clear();
                DeckPinnedCardIds.Clear();

                if (idList == null || idList.Count == 0)
                {
                    return;
                }

                int pinned = 0;
                foreach (int cardId in idList.Distinct())
                {
                    if (cardId <= 0)
                    {
                        continue;
                    }

                    DeckPinnedCardIds.Add(cardId);

                    string bundle = ResolveCardArtBundle(cardId);
                    if (string.IsNullOrEmpty(bundle))
                    {
                        continue;
                    }

                    if (!DeckPinnedBundles.Contains(bundle))
                    {
                        DeckPinnedBundles.Add(bundle);
                    }

                    PinArtGroup(bundle, true);   // 卡组里的卡：永远钉得上（不受 800 上限影响）
                    pinned++;
                }

                if (pinned > 0)
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] 已把本卡组 {pinned} 个卡面包登记为不卸载（{source}；引擎回收不会再带走它们）。");
                }

                // 只做非破坏性的事：解析并保活每张卡的卡面（黑一下也能 0.1 秒内还回去）。
                // 绝不再「先把包卸掉再重载」——那会把正在显示的图一起销毁（实测丢一堆卡图）。
                DeckWarmUpPending = true;

                // 组编卡组界面里的「分解」按钮也要变暗（这个界面不是 CardAllListUI，没有现成入口）。
                CardUiPatches.DimDestructEverywhere();
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法固定卡组卡图：{exception.Message}");
            }
        }

        /// <summary>卡组刚打开、等着在下一拍（卡表已热）做一次整批预热。</summary>
        private static bool DeckWarmUpPending;

        /// <summary>
        /// 预热时"取不到卡面"的卡号：它们的借图包还在按需加载。Tick 每秒重试一次，
        /// 包一到就贴上（比对整副牌反复预热便宜得多：只查内存、不触发加载）。
        /// </summary>
        private static readonly List<int> WarmUpRetryPending = [];

        /// <summary>
        /// **引擎准备把材质赋到卡牌一览那一格之前**先看一眼：空的/没贴图的就换成我们找到的那份。
        ///
        /// 这一条是"疯狂补图"的根治：引擎每次刷新卡表都自己取一次材质，取不到就赋空，
        /// 然后我们的定期复查再补上 —— 一秒钟一次、每 5 秒同一张卡补一回（用户看到的刷屏）。
        /// 在这里直接把好材质递给引擎，它自己那一步就成功，格子不会再有"缺图"状态。
        /// </summary>
        [HarmonyPatch(typeof(UIBase_CardManager), nameof(UIBase_CardManager.SetCardTexture))]
        [HarmonyPrefix]
        private static void UIBase_CardManager_SetCardTexture_Prefix(
            GameObject GameObj,
            ref Material material,
            CardParameter prm)
        {
            try
            {
                if (DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：不做卡面提前供给。
                }

                if (prm == null || prm.ResourceCardId <= 0)
                {
                    return;
                }

                if (material != null && material.mainTexture != null)
                {
                    return;   // 引擎自己那份是好的：一律不动
                }

                CardBasePrm.CharaType charType = prm.CharType;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                Material replacement = ResolveCardFaceMaterial(
                    prm.CardId, prm, GameObj != null ? FindWatchedTile(GameObj) : null, type, charType);

                if (replacement != null && replacement.mainTexture != null)
                {
                    KeepArtAssetsAlive(replacement);
                    material = replacement;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法在卡面设置前替换：{exception.Message}");
            }
        }

        /// <summary>
        /// **所有用到 `CardListTemplate` 的界面**（卡组编辑的左侧卡池、卡牌一览/制作、分解卡牌…）
        /// 都是先把卡号设进格子里再取卡面。卡表去重把重复卡注销之后，这些列表里可能还留着
        /// 已注销的卡号（列表是去重之前建好的，之后一直用缓存），于是格子查不到卡、也就取不到卡面 ——
        /// 实测卡池每滚过这样一格就是一行「卡面缺图」警告，且永远补不上（补图也要先查到卡）。
        ///
        /// 所以在这里把卡号换算成去重保留的那张：格子、标题、点击行为全都跟着用保留卡，
        /// 三个界面入口一次性覆盖，不用各自去打补丁。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.CardListTemplate), nameof(Wizard.CardListTemplate.SetId))]
        [HarmonyPrefix]
        private static void CardListTemplate_SetId_Prefix(ref int id)
        {
            try
            {
                if (id > 0 && TryRemapDeduplicatedCardId(id, out int keptCardId))
                {
                    id = keptCardId;
                }

                // 卡号进来的这一刻就把这张卡的卡面包请求起来：列表滚动时，包在格子真正贴图之前
                // 就开始加载了（而不是等引擎取不到、我们 1 秒后再补）。已在内存/已在飞的包会被
                // TryLoadArtSourceBundleOnDemand 自己跳过，所以每格调用一次没有额外代价。
                //
                // ⚠️ 诊断旁路只关「卡图管线」这一半：上面的卡号重映射属于**去重**功能，
                //    它在 DiagSkip 下也要照常生效（否则二分排查会把去重也一起关掉，测不出东西）。
                if (!DiagSkipCardArtPipeline)
                {
                    PrefetchCardFace(id);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 无法重映射卡表 id：{exception.Message}");
            }
        }

        /// <summary>
        /// ★2026-10-13 19:35 **「打开卡牌一览即崩」真凶 —— 本 postfix 已停用**。
        ///
        /// 曾试图在 `Wizard.CardListTemplate.AttachShaders` 之后校验 shader（修品红）。
        /// 但这条路径**在建卡栈内、且格子可能已被销毁**：
        ///
        /// - 调用链：`CardAllListUI.LoadCards` → `Cards.CreateCards(..., isDestroyImmediate:true, ...)`
        ///   → 建格回调 → `CardAllListUI.SetCardNum`(:1152) → `component.AttachShaders(...)`。
        ///   `isDestroyImmediate:true` 意味着引擎在建格过程中会**当场 DestroyImmediate**
        ///   掉复用池里多余的格子 —— 这类格子上照样可能走到 `AttachShaders`。
        /// - 此时 `__instance`（`CardListTemplate`，一个 MonoBehaviour）**已经销毁**，
        ///   再去读 `__instance._cardTexture`（托管字段指向已销毁的 `UITexture`）就落进
        ///   失效的原生地址 ⇒ `C0000005` 写 AV，mono 侧来不及写任何日志（日志 105 行、
        ///   零异常，正是这个特征）。
        /// - 日志指纹完全吻合：停在 `[CardPage] 翻到第 1 页，开始建 16 格。`，
        ///   **没有** `第 N 页建完` ⇒ 崩在 `CreateCards` 协程中途。
        ///
        /// 反证：`git show HEAD:CardMasterPatcher.cs` 里**没有本 postfix**，而 18:30 那版
        /// 「打开一览不崩」；19:16 加上它之后立刻复现 ⇒ 它是新增的崩溃源，不是修复。
        ///
        /// 品红由 `<see cref="CardDetailUI_UpdateCardImage_Postfix"/>` 那处的
        /// `<see cref="EnsureLiveCardShader"/>` 负责 —— 那里的 `_cardMaterial` 是
        /// `Instantiate` 出来的**独立克隆**（改它不污染共享资产），且发生在详情界面、
        /// 不在建卡栈内，安全。**这里不再挂任何补丁。**
        /// </summary>
        // [HarmonyPatch(typeof(Wizard.CardListTemplate), nameof(Wizard.CardListTemplate.AttachShaders))]
        // [HarmonyPostfix]
        private static void CardListTemplate_AttachShaders_Postfix_Disabled(
            Wizard.CardListTemplate __instance,
            CardMaster.CardMasterId cardMasterId)
        {
            try
            {
                if (DiagSkipRenderStackHooks || DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：交给引擎原版。
                }

                if (__instance == null)
                {
                    return;
                }

                // ★ 2026-10-13 21:xx 定案：**这里拿到的 material 是「共享资产材质」**，
                // 不是克隆 —— `Cute/AssetManager.LoadObject`(:878-895) 直接从
                // objectDictionary 返回同一个 baseObject；`ResourcesManager.FindCardMaterial`
                // (:955-965) 又只是 `LoadObject(text) as Material`。而 AttachShaders 只在
                // `_cardTexture.material == null` 时才去找材质，找到之后**直接改它的 shader**。
                //
                // 所以：**改这里 = 改全表共用的那份材质**。若把它当「这一格的东西」去修，
                // 就是自己制造污染源。修复必须落在「不碰共享状态」的前提上 —— 但引擎原版
                // 自己就是这么改的（它把 static shader 写进共享材质），我们无法在此处安全地
                // 「换成克隆」而不改变原版语义（会让后续 AttachGrayShader/AttachRedMaterial
                // 的克隆基准错位）。因此本 postfix **只做一件事：把引擎刚写的、可能已死的
                // shader 判活**，判到死的才替换；且**绝不入保活名单、绝不进任何集合**。
                Material material = __instance._cardTexture != null
                    ? __instance._cardTexture.material
                    : null;
                if (material == null)
                {
                    return;
                }

                // ★ 修复点 1：闪卡判定必须用**原方法的参数**，不再硬用
                //   CardMasterId.Default + __instance.GetId()（GetId() 在
                //   base.CreateSleeve 路径下还没 SetId，恒为 0 ⇒ GetCardParameterFromId(0)）。
                bool isFoil = false;
                try
                {
                    CardMaster master = CardMaster.GetInstance(cardMasterId);
                    CardParameter prm = master?.GetCardParameterFromId(__instance.GetId());
                    if (prm != null)
                    {
                        isFoil = prm.IsFoil;
                    }
                }
                catch
                {
                    // 取不到参数就用普通 shader。
                }

                EnsureLiveCardShader(material, isFoil);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法校验卡池格子 shader：{exception.Message}");
            }
        }

        /// <summary>
        /// 只做「把包请求起来」这一件事：不在内存里就发起按需加载，别的什么都不改。
        /// 用在列表把卡号绑到格子的那一刻，把黑图窗口缩到最短。
        ///
        /// **有节流**：快速滚动图鉴时每秒会滑过几十上百格，一格一个请求会瞬间堆出一大批并发加载
        /// （内存与 IO 都会起波峰）。所以每帧最多放 <see cref="PrefetchBudgetPerFrame"/> 个，
        /// 其余的直接跳过 —— 跳过的格子并不吃亏：引擎自己会去取，取不到还有同帧补图兜着。
        /// </summary>
        private const int PrefetchBudgetPerFrame = 3;

        private static int PrefetchBudgetLeft;

        private static int PrefetchFrame = -1;

        private static void PrefetchCardFace(int cardId)
        {
            if (cardId <= 0)
            {
                return;
            }

            try
            {
                int frame = UnityEngine.Time.frameCount;
                if (frame != PrefetchFrame)
                {
                    PrefetchFrame = frame;
                    PrefetchBudgetLeft = PrefetchBudgetPerFrame;
                }

                if (PrefetchBudgetLeft <= 0)
                {
                    return;   // 本帧额度用完：交给引擎自己取 + 同帧补图，不再堆请求
                }

                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                CardParameter parameter = master?.GetCardParameterFromId(cardId);
                if (parameter == null || parameter.ResourceCardId <= 0)
                {
                    return;
                }

                CardBasePrm.CharaType charType = parameter.CharType;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                if (FindCardMaterialSafe(parameter.ResourceCardId, type, false, false, charType, false) != null)
                {
                    return;   // 已经在内存里了
                }

                PrefetchBudgetLeft--;
                TryLoadArtSourceBundleOnDemand(parameter.ResourceCardId, type);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法预取卡面：{exception.Message}");
            }
        }

        /// <summary>卡池/一览的列表项是按卡号逐条填的，这里同样先把卡号换算掉。</summary>
        [HarmonyPatch(typeof(UICardList), nameof(UICardList.addScrollItem))]
        [HarmonyPrefix]
        private static void UICardList_addScrollItem_Prefix(ref int inCardId)
        {
            try
            {
                if (inCardId > 0 && TryRemapDeduplicatedCardId(inCardId, out int keptCardId))
                {
                    inCardId = keptCardId;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardDedup] 无法重映射卡表条目：{exception.Message}");
            }
        }

        /// <summary>
        /// **卡池（左侧卡表列表）那一格**贴图被赋值之前先看一眼：空的话直接给它正确的贴图。
        ///
        /// 卡池的格子不走 `UIBase_CardManager.SetCardTexture`（那个只有 `create2DCard` 在用），
        /// 而是卡池自己造、自己贴：`UICardList.addScrollItem(inCardId)` → `CardListTemplate.AttachCardTexture(Texture)`。
        /// 之前只拦了 `SetCardTexture`，所以卡池每滚一格都会黑一下、然后由我们的定期复查补上
        /// （实测一轮 208 次补图，全在卡池）。这一格自带卡号（`CardListTemplate.GetId()`），
        /// 所以能直接按卡号把材质/贴图找回来递给它，引擎自己那一步就成功了。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.CardListTemplate), nameof(Wizard.CardListTemplate.AttachCardTexture))]
        [HarmonyPrefix]
        private static void CardListTemplate_AttachCardTexture_Prefix(
            Wizard.CardListTemplate __instance,
            ref Texture texture)
        {
            try
            {
                if (DiagSkipTileHooks)
                {
                    return; // 诊断旁路：建卡栈内的 tile 钩子全部短路。
                }

                if (DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：不做贴图提前供给。
                }

                if (texture != null || __instance == null)
                {
                    return;
                }

                int cardId = __instance.GetId();
                if (cardId <= 0)
                {
                    return;
                }

                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                CardParameter parameter = master?.GetCardParameterFromId(cardId);
                if (parameter == null || parameter.ResourceCardId <= 0)
                {
                    return;
                }

                CardBasePrm.CharaType charType = parameter.CharType;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                Material material = ResolveCardFaceMaterial(
                    cardId, parameter, FindWatchedTile(__instance.gameObject), type, charType);

                if (material == null || material.mainTexture == null)
                {
                    ResourcesManager.AssetLoadPathType otherType =
                        type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                            ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                            : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
                    material = ResolveCardFaceMaterial(
                        cardId, parameter, FindWatchedTile(__instance.gameObject), otherType, charType);
                }

                if (material != null && material.mainTexture != null)
                {
                    KeepArtAssetsAlive(material);
                    SetLastGoodFace(cardId, material);
                    texture = material.mainTexture;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法提前提供卡表贴图：{exception.Message}");
            }
        }

        /// <summary>
        /// 卡面贴图赋完之后**立刻登记**（钉包 + 记下原材质，都是 O(1) 操作），
        /// 再把这一格排进「待复查」队列 —— **重型遍历交给 <see cref="DrainInspectQueue"/>
        /// 在后续帧里摊开做，绝不留在建卡调用栈里**。
        ///
        /// ⚠️ 2026-10-13 重构：这里原来直接调 <see cref="InspectCardTile"/>（当场跑
        /// `GetComponentsInChildren` + `sharedMaterials`）。那是「打开一览崩溃」的主因：
        /// 每建一格就在**引擎建卡协程正中间**做一次深层遍历 + 多次托管数组分配，
        /// 一页几十格连续做，mono 增量 GC 于是在收集内部 AV 崩（七份 dump 同一签名，
        /// `mono-2.0-bdwgc.dll+0x27F802`）。现在只登记，遍历交给队列。
        ///
        /// 「不让格子黑」这条主路径不受影响：贴图是 <see cref="CardListTemplate_AttachCardTexture_Prefix"/>
        /// 提前递进去的，引擎自己那一步就成功，根本轮不到复查来补。
        /// </summary>
        [HarmonyPatch(typeof(Wizard.CardListTemplate), nameof(Wizard.CardListTemplate.AttachCardTexture))]
        [HarmonyPostfix]
        private static void CardListTemplate_AttachCardTexture_Postfix(Wizard.CardListTemplate __instance)
        {
            try
            {
                DiagBeat("AttachCardTexture.Postfix 进入");

                if (DiagSkipTileHooks)
                {
                    return; // 诊断旁路：建卡栈内的 tile 钩子全部短路。
                }

                if (DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：不登记看护、不排复查队列。
                }

                if (__instance == null)
                {
                    return;
                }

                int cardId = __instance.GetId();
                if (cardId <= 0)
                {
                    return;
                }

                GameObject go = __instance.gameObject;
                WatchCardTile(go, cardId);
                DiagBeat("AttachCardTexture.Postfix WatchCardTile 完成");
                EnqueueInspect(go, cardId);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法检查卡表格子：{exception.Message}");
            }
        }

        /// <summary>
        /// 卡面材质真正被赋到卡牌一览那一格上的地方。这里立刻登记（钉包 + 记原材质，O(1)），
        /// 再把格子排进待复查队列；重型检查由 <see cref="DrainInspectQueue"/> 在后续帧摊开做。
        ///
        /// ⚠️ 2026-10-13 重构：与 <see cref="CardListTemplate_AttachCardTexture_Postfix"/> 同理，
        /// 原来在这里当场跑 <see cref="InspectCardTile"/> 的深渊遍历，是崩溃主因之一。
        /// </summary>
        [HarmonyPatch(typeof(UIBase_CardManager), nameof(UIBase_CardManager.SetCardTexture))]
        [HarmonyPostfix]
        private static void UIBase_CardManager_SetCardTexture_Postfix(
            GameObject GameObj,
            Material material,
            CardParameter prm)
        {
            try
            {
                if (DiagSkipTileHooks)
                {
                    return; // 诊断旁路：建卡栈内的 tile 钩子全部短路。
                }

                if (DiagSkipCardArtPipeline)
                {
                    return; // 诊断旁路：不登记看护、不排复查队列。
                }

                if (GameObj == null || prm == null)
                {
                    return;
                }

                WatchCardTile(GameObj, prm.CardId);
                EnqueueInspect(GameObj, prm.CardId);
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法监视卡格子：{exception.Message}");
            }
        }

        /// <summary>
        /// 检查一个卡牌一览格子：卡面与职业图标是否缺材质；<paramref name="repair"/> 为真时顺手补上。
        ///
        /// ★★2026-10-13 19:40 **根治重写**：原来用 <see cref="WalkTileChildren"/> 深递归
        /// 遍历整棵子树判定 —— 那是「打开卡牌一览即崩」的真凶（native `childCount`/`GetChild`
        /// 踩到「已 Destroy 的复用池子物体」）。现在改成**直接读卡格子组件上的字段**
        /// （`CardListTemplate._cardTexture` / `_classIconTexture`，见
        /// `Wizard/CardListTemplate.cs`:67/73 的 public 字段），**零遍历、零子物体访问**。
        /// </summary>
        private static void InspectCardTile(GameObject tile, int cardId, bool repair)
        {
            if (tile == null || cardId <= 0)
            {
                return;
            }

            bool faceBroken = false;
            bool iconBroken = false;

            Wizard.CardListTemplate template = null;
            try
            {
                template = tile.GetComponent<Wizard.CardListTemplate>();
            }
            catch
            {
                return;
            }

            if (template == null)
            {
                return;
            }

            UITexture cardTexture = null;
            UITexture classIconTexture = null;
            try
            {
                cardTexture = template._cardTexture;
                classIconTexture = template._classIconTexture;
            }
            catch
            {
                return;
            }

            if (cardTexture == null || cardTexture.material == null ||
                cardTexture.material.mainTexture == null || cardTexture.mainTexture == null)
            {
                faceBroken = true;
            }

            if (classIconTexture != null &&
                (classIconTexture.material == null || classIconTexture.material.mainTexture == null))
            {
                iconBroken = true;
            }

            if (!faceBroken && !iconBroken)
            {
                // 显示正常时顺手记下当前材质：之后被引擎卸载就用这份原样还回。
                // 同时把材质所在的包钉住（AddNoUnloadAssetGroupName）并保活——
                // 引擎切界面时会主动卸包并清空瓦片材质（变紫的根源），包被钉住
                // 后材质不会销毁，下面的恢复路径才拿得到实物。
                Material healthyFace = FindTileFaceMaterial(tile);
                if (healthyFace != null && healthyFace.mainTexture != null)
                {
                    SetLastGoodFace(cardId, healthyFace);
                    string healthyBundle = BundleFromMaterialName(healthyFace.name);
                    if (!string.IsNullOrEmpty(healthyBundle))
                    {
                        PinArtGroup(healthyBundle);
                    }
                    KeepArtAssetsAlive(healthyFace);
                }
                return;
            }

            if (!repair)
            {
                return;
            }

            float now = UnityEngine.Time.realtimeSinceStartup;

            // 卡组里那几十张（`DeckPinnedCardIds`）玩家看得最久、也最在意：节流放短，黑掉的时间就短。
            // 卡牌一览那种一屏几百格的仍旧 5 秒一次，免得又变成补图风暴。
            float throttle = DeckPinnedCardIds.Contains(cardId) ? 0.1f : 5f;
            if (DeckCardFaceRepairedAt.TryGetValue(cardId, out float last) && now - last < throttle)
            {
                return;
            }

            // 这一格画的是「按卡号算出来的那份图」吗？不是的话（异画 / 闪卡 / 借图卡：
            // 显示材质来自别的资源号）就**不补** —— 补图只会按卡号把基础图塞进去，
            // 把异画覆盖掉（用户实测过的问题），而且这类卡本来就不该由这条路修。
            WatchedCardTile watched = FindWatchedTile(tile);
            Material shown = FindTileFaceMaterial(tile);
            string expectedBundle = ResolveCardArtBundle(cardId);
            string shownBundle = shown != null ? BundleFromMaterialName(shown.name) : null;

            if (!string.IsNullOrEmpty(expectedBundle) && !string.IsNullOrEmpty(shownBundle) &&
                !string.Equals(expectedBundle, shownBundle, StringComparison.OrdinalIgnoreCase))
            {
                // 借图卡缺图优先还「它上次显示过的材质」——那是异画/借图的
                // 正确图，绝不是按卡号的基础图，不会覆盖异画；同时进卡组侧
                // 永不淘汰的保活名单，防止再被 Unload 收走。没有记录（从未
                // 正常显示过）才维持原来的跳过。
                if (LastGoodCardFaceMaterials.TryGetValue(cardId, out Material lastGood) &&
                    lastGood != null && lastGood.mainTexture != null &&
                    FindTileFaceMaterial(tile) != lastGood)
                {
                    TryAttachMaterialToCardTextures(tile, lastGood);
                    KeepArtAssetsAlive(lastGood, true);
                    string lastGoodBundle = BundleFromMaterialName(lastGood.name);
                    if (!string.IsNullOrEmpty(lastGoodBundle))
                    {
                        PinArtGroup(lastGoodBundle);
                    }
                    return;
                }

                // 上次显示的材质没记录（从未正常显示过）：借「抉择卡视角」的
                // 卡面再试一次——这类 token 的图挂在 choiceBrave=true 的那份上
                // 且资源号不同（引擎内部异画映射），按卡号常规取永远是 null。
                if (TryBorrowChoiceFace(cardId, CharTypeOfCard(cardId), out Material choiceFace))
                {
                    bool attached = TryAttachMaterialToCardTextures(tile, choiceFace);

                    if (attached)
                    {
                        KeepArtAssetsAlive(choiceFace, true);
                        string choiceBundle = BundleFromMaterialName(choiceFace.name);
                        if (!string.IsNullOrEmpty(choiceBundle))
                        {
                            PinArtGroup(choiceBundle);
                        }
                        Plugin.Logger.LogDebug(
                            $"[CardArt] card tile {cardId}: 常规取图为空，已借「抉择卡视角」" +
                            $"的卡面（'{choiceFace.name}'）贴回。");
                    }

                    return;
                }

                // 只在第一次遇到时说明原因，避免刷屏。
                if (DeckCardFaceRepairedAt.TryGetValue(cardId, out float reported) && reported > 0)
                {
                    return;
                }

                DeckCardFaceRepairedAt[cardId] = 0.0001f;
                Plugin.Logger.LogDebug(
                    $"[CardArt] card tile {cardId}: 显示的是其它包里的图（'{shown?.name}' → {shownBundle}），" +
                    "属于异画/借图，跳过自动补图。");
                return;
            }

            DeckCardFaceRepairedAt[cardId] = now;

            // 卡组里的卡（玩家一直盯着的那几十张）第一次缺图记 Warning 看得见；
            // 卡池/一览那种一屏几百格的第一次缺图只记 Debug（实测一轮 128 行，全是列表里的）。
            bool deckCard = DeckPinnedCardIds.Contains(cardId);
            if (DeckFaceBrokenLogged.Add(cardId) && deckCard)
            {
                Plugin.Logger.LogWarning(
                    $"[CardArt] card tile {cardId}: 卡面{(faceBroken ? "缺图" : "正常")}、" +
                    $"职业图标{(iconBroken ? "缺材质" : "正常")}，尝试补上。");
            }
            else if (!deckCard)
            {
                Plugin.Logger.LogDebug(
                    $"[CardArt] card tile {cardId}: 列表里的格子缺图，当场补一次。");
            }
            else
            {
                Plugin.Logger.LogDebug(
                    $"[CardArt] card tile {cardId}: 卡面又缺图了，再补一次。");
            }

            RepairDeckCardFace(tile, cardId, faceBroken, iconBroken);
        }

        /// <summary>「这一格卡面缺图」已经报过一次的卡号（补图本身另有次数统计）。</summary>
        private static readonly HashSet<int> DeckFaceBrokenLogged = [];

        /// <summary>
        /// 把 <paramref name="material"/> 贴到这个格子的卡面 UITexture 上（材质为空 / 无贴图 /
        /// 贴图为空的才动，好的地方一律不碰）。返回是否真的贴上了。
        ///
        /// ★★2026-10-13 19:40 同 <see cref="FindTileFaceMaterial"/> 的根治：**不再遍历子树**，
        /// 直接读 `CardListTemplate._cardTexture`（`Wizard/CardListTemplate.cs`:67 public 字段）。
        /// </summary>
        private static bool TryAttachMaterialToCardTextures(GameObject tile, Material material)
        {
            if (tile == null || material == null)
            {
                return false;
            }

            try
            {
                Wizard.CardListTemplate template = tile.GetComponent<Wizard.CardListTemplate>();
                if (template == null)
                {
                    return false;
                }

                UITexture texture = template._cardTexture;
                if (texture == null)
                {
                    return false;
                }

                if (texture.material == null || texture.material.mainTexture == null ||
                    texture.mainTexture == null)
                {
                    texture.material = material;
                    return true;
                }

                return false;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 贴回卡面失败（忽略）：{exception.Message}");
                return false;
            }
        }

        /// <summary>
        /// 卡牌一览里那张卡没图时，自己把卡面找回来补上。
        ///
        /// 这个问题是**间歇性**的：卡面包是异步加载的，卡组界面第一次渲染时它可能还没进内存，
        /// 引擎就把空材质交给 UITexture 了，之后也没人再问一次 —— 于是有时缺图、有时正常
        /// （正是之前那几轮记录下来的规律）。所以这里主动：
        ///   1. 用同一个引擎接口再取一次卡面（unit/spell 两种包都试，必要时现场把包拉进来）；
        ///   2. 取到了就只补那些**坏掉**的位置（UITexture 的材质、Renderer 的空材质），
        ///      好的地方一律不动；同时做保活，避免被 UnloadUnusedAssets 收走。
        /// </summary>
        private static void RepairDeckCardFace(GameObject cardObject, int cardId, bool needFace, bool needClassIcon)
        {
            try
            {
                if (cardObject == null)
                {
                    return;
                }

                CardMaster master = CardMaster.GetInstance(CardMaster.CardMasterId.Default);
                CardParameter parameter = master?.GetCardParameterFromId(cardId);
                if (parameter == null || parameter.ResourceCardId <= 0)
                {
                    return;
                }

                // ★★2026-10-13 19:45 「打开一览卡死」第二个真凶：**停用职业图标自动修复**。
                //
                // `RepairDeckCardClassIcon` → `CardCreatorBase.GetSharedClassIconMaterial(clan)`
                // （反编译 `CardCreatorBase.cs:30-51`）。那个方法的缓存判断是：
                //     if (缓存里有 && (材质 == null || 材质.mainTexture == null)) {
                //         Object.Destroy(材质); 缓存.Remove(clan);        // ← 销毁重来
                //     }
                //     ...
                //     else { 材质 = Object.Instantiate(LoadObject(...)); }  // ← 每次新建
                // 也就是说：只要那份共享材质出现「实例还在、主贴图已为空」的状态（引擎回收
                // 贴图的常态），它就会**每次调用都 Instantiate 一个全新的材质**（日志里那 48 行
                // `补上职业图标材质 'CardFrameClassIcon(Clone)'` 就是铁证 —— 一页 16 格 ×3 组 = 48，
                // 每格都"缺图标"、每格都新建一个），我们再 `KeepArtAssetsAlive` 把它钉住
                // ⇒ 保活名单每格都在涨、淘汰风暴 + native 占用持续增长 ⇒ 进一览即卡死。
                //
                // 而职业图标本来**不需要我们修**：引擎自己在正常赋图标
                // （`CardTemplate.cs:149` / `FieldCardCreator.cs:27` / `CardDetailUI.cs:1514`
                // 都调同一个 `GetSharedClassIconMaterial`）。我们的"补"不但多余，还制造了
                // 上面那条自增长回路。**直接不补。**
                //
                // 若将来确认某处图标确实缺，再单独处理（且必须避开"每次新建材质"那条路）。
                _ = needClassIcon;

                if (!needFace)
                {
                    return;
                }

                CardBasePrm.CharaType charType = parameter.CharType;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                // 取材质那一段抽成了 ResolveCardFaceMaterial：`SetCardTexture` 的 prefix 也要用同一条链
                // （**在引擎赋空材质之前**就把正确的材质塞给它），否则一天到晚都在「引擎赋空 → 我们补上」。
                // 借图卡（材质包不存在、图在别的卡包里）按卡号是取不到的：先还它
                // 上次显示过的正确材质，取不到再走按卡号的解析。
                Material material = null;
                if (LastGoodCardFaceMaterials.TryGetValue(cardId, out Material lastGood) &&
                    lastGood != null && lastGood.mainTexture != null)
                {
                    material = lastGood;
                }
                if (material == null)
                {
                    material = ResolveCardFaceMaterial(
                        cardId, parameter, FindWatchedTile(cardObject), type, charType);
                }

                if (material == null || material.mainTexture == null)
                {
                    return;
                }

                // 记下「这张卡的卡面长什么样」：编辑过程中格子再变黑，直接把它还回去就行。
                SetLastGoodFace(cardId, material);

                KeepArtAssetsAlive(material);

                int fixedCount = 0;

                // ★★2026-10-13 19:40 同 <see cref="FindTileFaceMaterial"/> 的根治：**不再遍历子树**
                // （遍历会在已 Destroy 的复用池子物体上触发 native AV）。直接读
                // `CardListTemplate._cardTexture` / `_classIconTexture` 两个 public 字段。
                try
                {
                    Wizard.CardListTemplate template = cardObject.GetComponent<Wizard.CardListTemplate>();
                    if (template != null)
                    {
                        UITexture texture = template._cardTexture;
                        if (texture != null &&
                            (texture.material == null || texture.material.mainTexture == null ||
                             texture.mainTexture == null))
                        {
                            texture.material = material;
                            fixedCount++;
                        }
                    }
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogDebug($"[CardArt] 补卡面时读组件失败（忽略）：{exception.Message}");
                }

                if (fixedCount > 0)
                {
                    LogDeckFaceRepair(cardId, material, fixedCount);
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法修复编辑卡组的卡：{exception.Message}");
            }
        }

        /// <summary>补图日志的去重计数：同一张卡补第二次起降到 Debug（不然加一张牌就刷屏）。</summary>
        private static readonly Dictionary<int, int> DeckFaceRepairCounts = [];

        private static void LogDeckFaceRepair(int cardId, Material material, int fixedCount)
        {
            int count = DeckFaceRepairCounts.TryGetValue(cardId, out int previous) ? previous + 1 : 1;
            DeckFaceRepairCounts[cardId] = count;

            // 卡组里的卡（玩家一直盯着的那几十张）第 1 次补图记 Info；卡池那种一屏几百格的、
            // 以及同一张卡的后续补图，一律降 Debug —— 实测一轮卡池光补图就 208 行，纯噪音。
            bool deckCard = DeckPinnedCardIds.Contains(cardId);
            string line =
                $"[CardArt] deck-edit card {cardId}: 重新补上卡面 '{material.name}'（{fixedCount} 处，" +
                $"这张卡第 {count} 次）。";

            if (count <= 1 && deckCard)
            {
                Plugin.Logger.LogDebug(line);
            }
            else
            {
                Plugin.Logger.LogDebug(line);
            }
        }

        /// <summary>
        /// 每张卡上一次取到的卡面材质。**编辑卡组过程中格子变黑**（引擎刷新时自己那份材质没了）
        /// 时，这里直接把它还回去 —— 不用再去查包、更不用等异步加载，黑的时间就只剩节流那点。
        ///
        /// ⚠️ 容量受限（<see cref="MaxLastGoodFaces"/> + FIFO）：静态引用会让
        /// UnloadUnusedAssets 收不走材质（连带贴图），不设上限等于把浏览过的卡面全部
        /// 钉在 32 位地址空间里 —— 与保活名单上限（<see cref="MaxKeptArtAssets"/>）
        /// 是同一场事故的两个泄漏源。
        /// </summary>
        internal const int MaxLastGoodFaces = 256;

        private static readonly Queue<int> LastGoodFaceOrder = new Queue<int>();

        internal static void SetLastGoodFace(int cardId, Material material)
        {
            if (material == null || material.mainTexture == null)
            {
                return;
            }

            if (!LastGoodCardFaceMaterials.ContainsKey(cardId))
            {
                LastGoodFaceOrder.Enqueue(cardId);
            }

            // ★★2026-10-15 修复：这里原来写成了 `SetLastGoodFace(cardId, material);` —— 调用自己，
            // 而方法里没有任何「已经存过就返回」的短路（ContainsKey 判的是**存进去没有**，可我们
            // 一直没存），于是每一次「成功取到卡面」都会无限自我递归 ⇒ StackOverflow ⇒
            // 与「打开一览即崩」同一签名的原生硬崩（mono-2.0-bdwgc.dll / c0000005 / 0027f802），
            // 日志停在崩前最后一行、什么都没写出来。这里要做的是**把材质存进表里**。
            LastGoodCardFaceMaterials[cardId] = material;

            while (LastGoodFaceOrder.Count > MaxLastGoodFaces)
            {
                int oldest = LastGoodFaceOrder.Dequeue();
                // 同一张卡可能被重复登记过：只有轮到「最早那次插入」时才真正移除。
                if (LastGoodFaceOrder.Contains(oldest))
                {
                    continue;
                }

                LastGoodCardFaceMaterials.Remove(oldest);
            }
        }
        private static readonly Dictionary<int, Material> LastGoodCardFaceMaterials = [];

        /// <summary>
        /// 取这张卡的卡面材质（这一格原有的材质优先，其次按材质号取回同一个变体，再按资源号找，
        /// 必要时现场把「借图」所在的包拉进来；两种卡型与异画表都试一遍）。
        ///
        /// 抽出来是因为有两个使用时机：
        ///   1. 引擎把空材质赋给这一格之后（<see cref="RepairDeckCardFace"/>）—— 补漏；
        ///   2. **引擎正要赋空材质之前**（`SetCardTexture` 的 prefix）—— 直接把好材质递给它。
        /// 只有第 2 条能让引擎自己那一步就成功，否则就是「引擎赋空 → 1 秒后我们补上 → 引擎再赋空」。
        /// </summary>
        private static Material ResolveCardFaceMaterial(
            int cardId,
            CardParameter parameter,
            WatchedCardTile watched,
            ResourcesManager.AssetLoadPathType type,
            CardBasePrm.CharaType charType)
        {
            if (parameter == null)
            {
                return null;
            }

            Material material = null;

            // **先认这一格原来那份材质**。
            //
            // 同一张卡可以有好几张卡图（异画 / 闪卡变体：材质号后缀 100/101/110/111），
            // 按「卡号 → 基础资源号」重新取只会拿到基础版 —— 于是卡组里并排放着的
            // 两张不同卡图的同名卡会被补成同一张（实测就是这个问题）。
            // 所以：原来那份还活着就直接用它；被销毁了就**按它原来的材质号**取回同一个变体。
            if (watched != null && watched.OriginalMaterial != null &&
                watched.OriginalMaterial.mainTexture != null)
            {
                material = watched.OriginalMaterial;
            }

            // 其次用「上一次给这张卡取到的材质」：这东西活在托管堆里（KeepArtAssetsAlive 引用着），
            // 引擎那边就算把格子上的引用丢了，这里也能立刻还回去。
            if (material == null && cardId > 0 &&
                LastGoodCardFaceMaterials.TryGetValue(cardId, out Material lastGood) &&
                lastGood != null && lastGood.mainTexture != null)
            {
                material = lastGood;
            }

            if (material == null && watched != null && !string.IsNullOrEmpty(watched.OriginalMaterialName))
            {
                // 重新取之前先把这份材质真正所在的包钉住：引擎是在**加载那一刻**读钉住名单的，
                // 所以补图带来的这次重新加载，正好能被钉住（否则补完又被回收，就成了"疯狂补图"）。
                string materialBundle = BundleFromMaterialName(watched.OriginalMaterialName);
                if (!string.IsNullOrEmpty(materialBundle) &&
                    !string.Equals(materialBundle, watched.PinnedMaterialBundle, StringComparison.OrdinalIgnoreCase))
                {
                    UnpinArtGroup(watched.PinnedMaterialBundle);
                    PinArtGroup(materialBundle);
                    watched.PinnedMaterialBundle = materialBundle;
                }

                material = FindCardMaterialByMaterialName(watched.OriginalMaterialName, parameter, type, charType);
            }

            if (material == null || material.mainTexture == null)
            {
                material = FindCardMaterialSafe(
                    parameter.ResourceCardId, type, false, false, charType, false);
            }

            if (material == null || material.mainTexture == null)
            {
                if (TryLoadArtSourceBundleOnDemand(parameter.ResourceCardId, type))
                {
                    material = FindCardMaterialSafe(
                        parameter.ResourceCardId, type, false, false, charType, false);
                }
            }

            ResourcesManager.AssetLoadPathType otherType =
                type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                    : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

            if (material == null || material.mainTexture == null)
            {
                material = FindCardMaterialSafe(
                    parameter.ResourceCardId, otherType, false, false, charType, false);
            }

            if (material == null || material.mainTexture == null)
            {
                material = FindKnownChoiceFaceMaterial(parameter.ResourceCardId);
            }

            return material;
        }

        /// <summary>
        /// 借「抉择卡视角」的卡面（choiceBrave=true）：剧情「肃清」这类 token
        /// （820144030「贯穿肃清的意志」等）的卡面材质挂在 choiceBrave=true 的
        /// 那份上，而且**资源号与卡号不一致**（引擎内部有异画映射，如
        /// 820144030 → 1211410301_M，存于 card_1211410300 包）——按卡号常规取
        /// 永远是 null。这里照引擎在战斗里的方式取，取到即返回。
        /// </summary>
        /// <summary>按卡号取卡型；卡表读不到时按资源段猜（法术段 2/7 开头等不可靠，
        /// 所以默认 NONE 让两个目录都试一遍）。</summary>
        private static CardBasePrm.CharaType CharTypeOfCard(int cardId)
        {
            try
            {
                CardParameter parameter = ResolveCardParameterForPool(cardId);
                if (parameter != null)
                {
                    return parameter.CharType;
                }
            }
            catch (Exception)
            {
            }

            return CardBasePrm.CharaType.NONE;
        }

        private static bool TryBorrowChoiceFace(
            int cardId,
            CardBasePrm.CharaType charType,
            out Material face)
        {
            face = null;
            if (cardId <= 0 || IsResolvingArtworkFallback)
            {
                // ⚠️ 2026-10-13 19:xx：这个守卫是「打开一览即崩」的根治点之一。
                // 本函数内部用 FindCardMaterialSafe 再进一次引擎 FindCardMaterial，
                // 那会重入我们的 postfix；如果不挡，就会
                // ResolveCardMaterial → TryBorrowChoiceFace → FindCardMaterialSafe
                //   → ResolveCardMaterial → TryBorrowChoiceFace → … 无限递归 ⇒
                // StackOverflow（.NET 无法 catch）⇒ 原生硬崩（日志零托管异常、
                // dump 落在 ntdll/KERNELBASE 的异常分发里）。
                return false;
            }

            ResourcesManager.AssetLoadPathType type =
                CardBasePrm.IsSpellCard(charType)
                    ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                    : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
            ResourcesManager.AssetLoadPathType otherType =
                type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                    : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

            try
            {
                IsResolvingArtworkFallback = true;

                foreach (ResourcesManager.AssetLoadPathType candidateType in
                         new[] { type, otherType })
                {
                    Material material = FindCardMaterialSafe(
                        cardId, candidateType, false, false, charType, true);
                    if (material == null || material.mainTexture == null)
                    {
                        if (TryLoadArtSourceBundleOnDemand(cardId, candidateType))
                        {
                            material = FindCardMaterialSafe(
                                cardId, candidateType, false, false, charType, true);
                        }
                    }

                    if (material != null && material.mainTexture != null)
                    {
                        face = material;
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                IsResolvingArtworkFallback = false;
            }
        }

        /// <summary>
        /// 职业图标槽没材质时，用引擎自己那份共享的职业图标材质补上
        /// （大图界面也是这么做的：`CardCreatorBase.GetSharedClassIconMaterial(clan)`）。
        /// </summary>
        private static void RepairDeckCardClassIcon(GameObject cardObject, CardParameter parameter)
        {
            try
            {
                Material iconMaterial = CardCreatorBase.GetSharedClassIconMaterial(parameter.Clan);
                if (iconMaterial == null)
                {
                    return;
                }

                KeepArtAssetsAlive(iconMaterial);

                // ★★2026-10-13 19:40 根治：不再遍历子树，直接读
                // `CardListTemplate._classIconTexture`（`Wizard/CardListTemplate.cs`:73 public 字段）。
                try
                {
                    Wizard.CardListTemplate template = cardObject.GetComponent<Wizard.CardListTemplate>();
                    UITexture iconTexture = template != null ? template._classIconTexture : null;
                    if (iconTexture != null &&
                        (iconTexture.material == null || iconTexture.material.mainTexture == null))
                    {
                        iconTexture.material = iconMaterial;
                        Plugin.Logger.LogDebug(
                            $"[CardArt] deck-edit card {parameter.CardId}: 补上职业图标材质 " +
                            $"'{iconMaterial.name}'。");
                    }
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogDebug($"[CardArt] 补职业图标时读组件失败（忽略）：{exception.Message}");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 无法修复职业图标：{exception.Message}");
            }
        }


        private static FieldInfo _detailCardMasterIdField;

        /// <summary>大图界面自己的卡表 id（`CardDetailUI._cardMasterId` 是私有字段）。</summary>
        private static CardMaster.CardMasterId GetDetailCardMasterId(CardDetailUI view)
        {
            try
            {
                _detailCardMasterIdField ??= AccessTools.Field(typeof(CardDetailUI), "_cardMasterId");
                if (_detailCardMasterIdField != null)
                {
                    return (CardMaster.CardMasterId)_detailCardMasterIdField.GetValue(view);
                }
            }
            catch (Exception)
            {
                // 拿不到就退回战斗卡表。
            }

            return CardMaster.CardMasterId.Default;
        }

        /// <summary>
        /// 大图的卡面槽是空的（`_cardMaterial == null`，渲染器上对应槽位是 `&lt;null&gt;`）时，
        /// 自己把那张图找回来填进去。
        ///
        /// 为什么需要这一步：剧情「肃清」这批抉择卡（820144030「贯穿肃清的意志」等）在**卡牌图鉴**
        /// 里走的是 `CardDetailUI`，它按 `choiceBrave=false` 取图，而这类卡的图只挂在
        /// `choiceBrave=true` 那份材质上（战斗里引擎就是这么取的，所以手牌一直正常）。
        /// 引擎取不到就直接把空材质塞进 LOD，界面就是品红；这里用同一个引擎接口按
        /// `choiceBrave=true` 再取一次，直接补到卡面那一层（LOD 材质数组里夹在
        /// 卡框与职业图标中间、当前为空的那个槽位）。
        /// </summary>
        private static void RestoreDetailFace(CardDetailUI view, CardParameter data)
        {
            try
            {
                CardMaster master = CardMaster.GetInstance(GetDetailCardMasterId(view));
                CardParameter owner = master != null && data != null
                    ? master.GetCardParameterFromId(data.CardId) ?? data
                    : data;

                int resourceCardId = owner != null && owner.ResourceCardId > 0
                    ? owner.ResourceCardId
                    : (data != null ? data.ResourceCardId : 0);
                if (resourceCardId == 0)
                {
                    return;
                }

                CardBasePrm.CharaType charType = owner != null
                    ? owner.CharType
                    : CardBasePrm.CharaType.NONE;
                ResourcesManager.AssetLoadPathType type =
                    CardBasePrm.IsSpellCard(charType)
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                Material material = FindChoiceFaceForDetail(resourceCardId, type, view, charType);
                if (material == null)
                {
                    WarnFoilEffectOnce(
                        "detail-face-missing:" + resourceCardId,
                        $"detail face {resourceCardId}: 取不到任何带图的卡面材质，这一张大图只能是空的");
                    return;
                }

                // 用的是引擎自己那份**共享**材质（战斗手牌也在用它），这里必须复制一份再用：
                // 一是不能改坏共享材质的 shader（手牌是靠变体 shader 渲染的），
                // 二是大图要的是普通卡面 —— 引擎自己的大图代码也是 Instantiate 一份再改的。
                Material detailFace = UnityEngine.Object.Instantiate(material);
                string wantedShader = data != null && data.IsFoil &&
                    PlayerPrefsWrapper.GetBool(PlayerPrefsWrapper.SHOW_FOIL_CARD_ANIMATION)
                        ? CardShaderFoilName
                        : CardShaderDefaultName;
                SwapCardShaderSafely(detailFace, wantedShader, "detailFace");
                KeepArtAssetsAlive(detailFace);
                material = detailFace;

                int attached = 0;
                foreach (MeshRenderer renderer in view.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (renderer == null)
                    {
                        continue;
                    }

                    Material[] materials = renderer.sharedMaterials;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        if (materials[i] != null)
                        {
                            continue;
                        }

                        // 只补「卡框和职业图标中间」那一格：卡面槽两边都已经有材质了。
                        bool hasLeft = i > 0 && materials[i - 1] != null;
                        bool hasRight = i + 1 < materials.Length && materials[i + 1] != null;
                        if (!hasLeft || !hasRight)
                        {
                            continue;
                        }

                        materials[i] = material;
                        attached++;
                    }

                    if (attached > 0)
                    {
                        renderer.sharedMaterials = materials;
                    }
                }

                if (attached == 0)
                {
                    WarnFoilEffectOnce(
                        "detail-face-slot:" + resourceCardId,
                        $"detail face {resourceCardId}: 找到了材质 '{material.name}'，但没找到空着的卡面槽");
                    return;
                }

                if (DetailFaceRestoreLog.Add(resourceCardId))
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] detail face {resourceCardId}: 补上了 {attached} 个空卡面槽，" +
                        $"材质='{material.name}' shader='{material.shader?.name}' " +
                        $"tex='{material.mainTexture?.name}'。");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法恢复详情卡面：{exception.Message}");
            }
        }

        /// <summary>大图补图用的材质：先按抉择卡方式取，再退回之前学到的抉择卡材质。</summary>
        private static Material FindChoiceFaceForDetail(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType type,
            CardDetailUI view,
            CardBasePrm.CharaType charType)
        {
            ResourcesManager.AssetLoadPathType otherType =
                type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                    ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                    : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

            foreach (ResourcesManager.AssetLoadPathType candidateType in new[] { type, otherType })
            {
                Material material = FindCardMaterialSafe(
                    resourceCardId, candidateType, view.IsEvolCard, false, charType, true);

                if (material == null || material.mainTexture == null)
                {
                    if (TryLoadArtSourceBundleOnDemand(resourceCardId, candidateType))
                    {
                        material = FindCardMaterialSafe(
                            resourceCardId, candidateType, view.IsEvolCard, false, charType, true);
                    }
                }

                if (material != null && material.mainTexture != null)
                {
                    return material;
                }
            }

            return FindKnownChoiceFaceMaterial(resourceCardId);
        }

        private static readonly Dictionary<string, Shader> CardShaderCache =
            new Dictionary<string, Shader>(StringComparer.Ordinal);

        private static readonly HashSet<string> CardShaderSwapLog = [];

        private static readonly HashSet<string> MissingCardShaderLog = [];

        [HarmonyPatch(typeof(CardShaderDefine), nameof(CardShaderDefine.ReplaceShader))]
        [HarmonyPrefix]
        private static bool CardShaderDefine_ReplaceShader_Prefix(Material mat)
        {
            if (mat == null)
            {
                return false;
            }

            if (DiagSkipRenderStackHooks)
            {
                return true; // 诊断旁路：交给引擎原版换 shader。
            }

            bool keepFoilShader = PlayerPrefsWrapper.GetBool(PlayerPrefsWrapper.SHOW_FOIL_CARD_ANIMATION);
            string currentName = mat.shader != null ? mat.shader.name : null;
            SwapCardShaderSafely(mat, keepFoilShader ? currentName : CardShaderDefaultName, "ReplaceShader");
            return false;
        }

        [HarmonyPatch(typeof(CardShaderDefine), nameof(CardShaderDefine.ReplaceBaseShader))]
        [HarmonyPrefix]
        private static bool CardShaderDefine_ReplaceBaseShader_Prefix(Material mat, bool isFoil)
        {
            if (mat == null)
            {
                return false;
            }

            if (DiagSkipRenderStackHooks)
            {
                return true; // 诊断旁路：交给引擎原版换 shader。
            }

            string currentName = mat.shader != null ? mat.shader.name : null;
            bool useFoil = isFoil && !string.Equals(currentName, CardShaderFoilName, StringComparison.Ordinal);
            SwapCardShaderSafely(mat, useFoil ? CardShaderFoilName : currentName, "ReplaceBaseShader");
            return false;
        }

        /// <summary>
        /// 换卡面 shader：贴图先抄下来，换完再放回去；找不到目标 shader 就不换（绝不用 null 覆盖）。
        /// </summary>
        private static void SwapCardShaderSafely(Material material, string targetShaderName, string context)
        {
            try
            {
                if (string.IsNullOrEmpty(targetShaderName))
                {
                    return;
                }

                if (material.shader != null &&
                    string.Equals(material.shader.name, targetShaderName, StringComparison.Ordinal))
                {
                    // 已经是目标 shader：只补一次主贴图就够了。
                    EnsureCardFaceTexture(material);
                    return;
                }

                Shader target = FindCardShader(targetShaderName);
                if (target == null)
                {
                    if (MissingCardShaderLog.Add(targetShaderName))
                    {
                        Plugin.Logger.LogWarning(
                            $"[CardArt] {context}: shader '{targetShaderName}' 暂时找不到（shader 包还没进内存），" +
                            "保留当前 shader，避免卡面变品红。");
                    }

                    return;
                }

                Dictionary<string, Texture> textures = CaptureTextures(material);
                Texture art = material.mainTexture;
                material.shader = target;
                RestoreTextures(material, textures);
                if (art != null && material.mainTexture == null)
                {
                    material.mainTexture = art;
                }

                EnsureCardFaceTexture(material);

                string key = context + ":" + targetShaderName;
                if (CardShaderSwapLog.Add(key))
                {
                    Plugin.Logger.LogDebug(
                        $"[CardArt] {context}: 已换到 shader '{targetShaderName}'（保留贴图 {textures.Count} 个，" +
                        $"主贴图={(material.mainTexture == null ? "空" : material.mainTexture.name)}）。");
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] {context}: 换卡面 shader 失败：{exception.Message}");
            }
        }

        private static Shader FindCardShader(string name)
        {
            Shader cached;
            if (CardShaderCache.TryGetValue(name, out cached) && cached != null)
            {
                return cached;
            }

            Shader found = Shader.Find(name);
            if (found != null)
            {
                CardShaderCache[name] = found;
            }

            return found;
        }

        private static Dictionary<string, Texture> CaptureTextures(Material material)
        {
            Dictionary<string, Texture> textures = new Dictionary<string, Texture>(StringComparer.Ordinal);
            try
            {
                foreach (string property in material.GetTexturePropertyNames())
                {
                    Texture texture = material.GetTexture(property);
                    if (texture != null)
                    {
                        textures[property] = texture;
                    }
                }
            }
            catch (Exception)
            {
                // 拿不到属性表就只靠主贴图。
            }

            return textures;
        }

        private static void RestoreTextures(Material material, Dictionary<string, Texture> textures)
        {
            foreach (KeyValuePair<string, Texture> pair in textures)
            {
                if (material.HasProperty(pair.Key))
                {
                    material.SetTexture(pair.Key, pair.Value);
                }
            }
        }

        /// <summary>卡面材质的主贴图必须有图，没有就从已挂的贴图属性里挑一个补上。</summary>
        private static void EnsureCardFaceTexture(Material material)
        {
            if (material == null || material.mainTexture != null)
            {
                return;
            }

            try
            {
                foreach (string property in material.GetTexturePropertyNames())
                {
                    Texture texture = material.GetTexture(property);
                    if (texture == null)
                    {
                        continue;
                    }

                    if (material.HasProperty("_MainTex"))
                    {
                        material.SetTexture("_MainTex", texture);
                    }

                    return;
                }
            }
            catch (Exception)
            {
                // 补不上就算了，交给上游的救援逻辑。
            }
        }

        // ───────────────────────────────────────────────────────────────────────
        // ★2026-10-13 20:xx 「点击几下卡图之后变品红」——换思路后的定点修复
        //
        // 症状：进得了卡牌一览/详情，但**点几下之后**整屏卡面变品红（Unity 的
        //       「missing shader」粉红），重启游戏又好，再点又坏。
        //
        // 源码定位（反编译，非猜测）——引擎有**两处**直接把静态缓存的 Shader 赋给
        // 卡面材质，完全绕开 `CardShaderDefine`：
        //   · CardDetailUI.UpdateCardImage  : material.shader = _normalShader / _premiumShader
        //   · Wizard.CardListTemplate.AttachShaders : _cardTexture.material.shader = _normalShader / _premiumShader
        // 其中 `_normalShader` / `_premiumShader` 是 **static** 字段（`Shader.Find(...)`
        // 只算一次，之后**永不重新校验**）。
        //
        // 拐点在这：卡牌 shader 住在 `card_shader_common.unity3d` 这个公共包里，而
        // `Cute.AssetManager.UnloadAssetBundle`（:733）会
        //   `DestroyImmediate(baseObject, allowDestroyingAssets: true)`
        // 强行销毁包里**每一个**原生对象 —— 哪怕还有托管静态引用指着它。
        // 于是静态 `_normalShader` 变成一个「已销毁但引用非 null」的对象；
        // 下一次 `material.shader = _normalShader` 就把一个**死 shader** 赋了上去
        // ⇒ 材质找不到 shader ⇒ **品红**。
        // 这正好解释「点几下才变」：前几下包还在（shader 活），触发一次卸载/换界面
        // 之后包被强拆，之后每一次点击都品红。
        //
        // 修法（严格遵守教训：**不缓存 UnityEngine.Object、不做集合运算、不保活**）：
        // 只在**赋值之后**校验一次 —— 若材质的 shader 为 null（Unity 对已销毁对象
        // 的 `== null` 判定为真），就**当场** `Shader.Find(<名字>)` 拿一个**新的活对象**
        // 重新赋上。全程字符串作键、零持久引用、幂等；shader 本来就活着时一行都不做。
        // ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 校验并修复一张卡面材质的 shader：shader 为 null / 已销毁时，用**新的**
        /// <see cref="Shader.Find(string)"/> 结果重新赋上（绝不使用静态缓存的那份，
        /// 那份可能正指着被 <c>DestroyImmediate(..., allowDestroyingAssets:true)</c>
        /// 强拆掉的原生对象 —— 那就是品红的来源）。
        ///
        /// 返回 true 表示确实修了（调用方可据此记日志）。shader 正常时立即返回 false。
        /// </summary>
        internal static bool EnsureLiveCardShader(Material material, bool isFoil)
        {
            if (material == null)
            {
                return false;
            }

            try
            {
                // Unity 重载了 `==`：已销毁的原生对象在这里判定为 null，正是我们要的判据。
                Shader current = material.shader;
                string wanted = null;
                if (current != null)
                {
                    // shader 活着：只要名字不是空，就说明它不是「missing shader」占位。
                    if (!string.IsNullOrEmpty(current.name))
                    {
                        return false;
                    }
                }

                // shader 已死（或被判为 null）：按「闪卡→异画 shader、否则普通卡 shader」
                // 重新解析一份**活的**。名字走常量，不用任何缓存。
                wanted = isFoil ? CardShaderFoilName : CardShaderDefaultName;
                Shader live = Shader.Find(wanted);
                if (live == null)
                {
                    // 包真没进来（罕见）：保留现状，让它显示品红也比赋一个 null 强不到哪去，
                    // 但至少不引入新的坏引用。下一次调用会再试。
                    return false;
                }

                material.shader = live;

                string key = "live-shader:" + wanted;
                if (CardShaderSwapLog.Add(key))
                {
                }

                return true;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogDebug($"[CardArt] 校验卡面 shader 失败（忽略）：{exception.Message}");
                return false;
            }
        }

        /// <summary>
        /// 卡面材质真正的目录由**这次查找有没有真的命中**决定（不再由调用方声明的 type 决定）。
        /// 只要确实取到了，就把它属于 field 还是 spell 记下来，供 <see cref="CorrectMaterialObjectPath"/> 用；
        /// 覆盖写：实测结果永远赢过之前记的那条（记错一次不会一直错下去）。
        /// </summary>
        private static void RememberMaterialKindFromObjectPath(string objectPath)
        {
            try
            {
                int start = IndexOfCardFolder(objectPath, out int folderIndex, out bool isSpell);
                // 只记材质那对目录：CorrectMaterialObjectPath 用的就是材质号。
                if (start < 0 || folderIndex != CardMaterialFolderPair)
                {
                    return;
                }

                string materialId = objectPath.Substring(start);
                int dot = materialId.IndexOf('.');
                if (dot >= 0)
                {
                    materialId = materialId.Substring(0, dot);
                }

                if (materialId.EndsWith("_M", StringComparison.OrdinalIgnoreCase))
                {
                    materialId = materialId.Substring(0, materialId.Length - 2);
                }

                if (materialId.Length == 0)
                {
                    return;
                }

                for (int i = 0; i < materialId.Length; i++)
                {
                    if (materialId[i] < '0' || materialId[i] > '9')
                    {
                        return;
                    }
                }

                MaterialKindByMaterialId[materialId] =
                    isSpell
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;
            }
            catch (Exception)
            {
                // 只是记账，出错就算了。
            }
        }

        /// <summary>
        /// 卡面包里成对的两种目录：<c>[0]</c> = field（随从/护符），<c>[1]</c> = spell（法术）。
        /// 卡面材质、卡面贴图、卡名横幅（header）三套都会出现「卡型和实际存放目录不一致」。
        /// </summary>
        private static readonly string[][] CardFolderPairs =
        {
            new[] { CardFieldMaterialFolder, CardSpellMaterialFolder },
            new[] { "card/field/textures/", "card/spell/textures/" },
            new[] { "card/field/header/", "card/spell/header/" }
        };

        private const int CardMaterialFolderPair = 0;

        /// <summary>
        /// <paramref name="objectPath"/> 里命中的那对卡面目录；返回目录之后（对象名开头）的位置，
        /// <paramref name="folderIndex"/> 是 <see cref="CardFolderPairs"/> 的下标，
        /// <paramref name="isSpell"/> 说明命中的是 spell 那一侧。不是卡面对象就返回 -1。
        /// </summary>
        private static int IndexOfCardFolder(string objectPath, out int folderIndex, out bool isSpell)
        {
            folderIndex = -1;
            isSpell = false;
            if (string.IsNullOrEmpty(objectPath))
            {
                return -1;
            }

            for (int i = 0; i < CardFolderPairs.Length; i++)
            {
                int index = objectPath.IndexOf(CardFolderPairs[i][0], StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    folderIndex = i;
                    return index + CardFolderPairs[i][0].Length;
                }

                index = objectPath.IndexOf(CardFolderPairs[i][1], StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    folderIndex = i;
                    isSpell = true;
                    return index + CardFolderPairs[i][1].Length;
                }
            }

            return -1;
        }

        /// <summary>同一个对象换成同一对的另一个卡面目录（field ↔ spell）；不是卡面对象就返回 null。</summary>
        private static string FlipCardFolder(string objectPath)
        {
            int start = IndexOfCardFolder(objectPath, out int folderIndex, out bool isSpell);
            if (start < 0)
            {
                return null;
            }

            string[] pair = CardFolderPairs[folderIndex];
            string source = isSpell ? pair[1] : pair[0];
            string target = isSpell ? pair[0] : pair[1];
            return objectPath.Substring(0, start - source.Length) + target + objectPath.Substring(start);
        }

        /// <summary>
        /// 卡面对象的**兜底取法**：这次按 caller 给的目录没找到时，换另一个目录再找一次。
        ///
        /// 原版卡面数据的「卡型（法术/随从）」和「材质真实所在目录」经常不一致
        /// （剧情抉择卡的卡面几乎全是借用随从/护符的图；实测 8 张「肃清」系列全部躺在
        /// <c>card/field/materials/</c>，而 <c>FindCardMaterial</c> 对 10 位材质号一律按 field 拼路径、
        /// 对法术卡又按 spell 拼）。上游靠"记下哪个目录能用"来纠正，但记错一次就会**把本来正确的
        /// 请求改坏**（手牌变紫红）。这里加一道不依赖任何猜测的兜底：两个目录只有两种可能，
        /// 第一个没找到就用另一个，找到为止。命中之后按实测记下真正的目录。
        /// </summary>
        private static void ResolveCardMaterialObjectPath(string objectName, Type type, ref UnityEngine.Object __result)
        {
            int start = IndexOfCardFolder(objectName, out _, out bool isSpell);
            if (start < 0)
            {
                return;
            }

            if (__result != null)
            {
                RememberMaterialKindFromObjectPath(objectName);
                return;
            }

            if (IsRetryingCardMaterialObject)
            {
                return;
            }

            string alternate = FlipCardFolder(objectName);
            if (alternate == null || Toolbox.AssetManager == null)
            {
                return;
            }

            try
            {
                IsRetryingCardMaterialObject = true;
                // 用调用方要的类型重查（原版卡面就是 UnityEngine.Object，比 Material 更宽）。
                UnityEngine.Object retried = Toolbox.AssetManager.LoadObject(
                    alternate,
                    type ?? typeof(UnityEngine.Object),
                    false);
                if (retried == null)
                {
                    return;
                }

                __result = retried;
                RememberMaterialKindFromObjectPath(alternate);
                if (MaterialFolderFallbackLog.Add(objectName))
                {
                    // 逐卡一条：日常降为 Debug。
                    Plugin.Logger.LogDebug(
                        $"[CardArt] '{objectName}' 实际在另一个目录，改用 '{alternate}' " +
                        $"(卡牌种类与卡图实际所在目录在官方数据里对不上" +
                        (isSpell ? "，本次请求的是咒术魔法阵)。" : "，本次请求的是随从)。"));
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法在另一个目录重试 '{objectName}'：{exception.Message}");
            }
            finally
            {
                IsRetryingCardMaterialObject = false;
            }
        }

        [HarmonyPatch(typeof(AssetManager), nameof(AssetManager.LoadObject),
            new Type[] { typeof(string), typeof(Type), typeof(bool) })]
        [HarmonyPostfix]
        private static void AssetManager_LoadObject_CardArt(string objectName, Type type, ref UnityEngine.Object __result)
        {
            ResolveCardMaterialObjectPath(objectName, type, ref __result);
        }

        [HarmonyPatch(typeof(AssetManager), nameof(AssetManager.LoadObject),
            new Type[] { typeof(string), typeof(string), typeof(Type) })]
        [HarmonyPostfix]
        private static void AssetManager_LoadObjectByName_CardArt(string objectName, Type type, ref UnityEngine.Object __result)
        {
            ResolveCardMaterialObjectPath(objectName, type, ref __result);
        }

        /// <summary>
        /// 卡面素材的「保活」。游戏在战斗进出界面时会调 <c>Resources.UnloadUnusedAssets</c>
        /// （日志里那些 `Unloading N unused Assets`）：**没有任何托管引用的材质/贴图会被直接销毁**。
        /// 插件把「借来的卡面」（别的包的素材、按需异步拉进来的包）交回引擎之后就没人引用了，
        /// 于是战斗中途卡面会消失 —— 材质被销毁的表现就是**紫红**（Unity 缺失材质＝品红），
        /// 只有贴图被销毁则是黑卡（卡组编辑里「刷新一下又好」的另一半原因就在这）。
        /// 静态字段引用算「在用」，把材质和贴图记在这里就不会被回收。
        /// </summary>
        /// <summary>
        /// 静态字段引用算「在用」，把材质和贴图记在这里就不会被回收。
        ///
        /// **有上限**：以前是无限列表 —— 以前只有"补图"这一条路会往里塞，量很小；现在卡池/一览/
        /// 制作/分解每个格子都会走（<see cref="CardListTemplate_AttachCardTexture_Prefix"/> 等），
        /// 长时间浏览图鉴会把这辈子见过的卡图全钉在内存里。所以只保留最近
        /// <see cref="MaxKeptArtAssets"/> 个；**卡组自己的那几十张永不淘汰**
        /// （在 <see cref="DeckKeptArtAssets"/> 里单算）。
        /// </summary>
        private static readonly List<UnityEngine.Object> ArtAssetsToKeepAlive = new List<UnityEngine.Object>();

        private static readonly List<UnityEngine.Object> DeckKeptArtAssets = new List<UnityEngine.Object>();

        internal static void KeepArtAssetsAlive(Material material)
        {
            if (DiagSkipCardArtPipeline)
            {
                return; // 诊断旁路：不登记保活。
            }

            KeepArtAssetsAlive(material, false);
        }

        internal static void KeepArtAssetsAlive(Material material, bool deckCard)
        {
            if (material == null)
            {
                return;
            }

            if (deckCard)
            {
                AddKept(DeckKeptArtAssets, material);
                if (material.mainTexture != null)
                {
                    AddKept(DeckKeptArtAssets, material.mainTexture);
                }

                return;
            }

            AddKept(ArtAssetsToKeepAlive, material);
            if (material.mainTexture != null)
            {
                AddKept(ArtAssetsToKeepAlive, material.mainTexture);
            }

            // 淘汰最旧的（卡组那批不在这个列表里，所以不会被淘汰）。
            // 纯数量 FIFO、均摊 O(1) —— 上限说明见 MaxKeptArtAssets。
            TrimArtKeepList();
        }

        /// <summary>
        /// 往保活名单里记一个资产。
        ///
        /// ★ 2026-10-13 21:xx 定案：**绝不能用 `HashSet<UnityEngine.Object>.Add`**。
        /// 该调用要走 `GetHashCode()` / `Equals()` —— Unity 为 `UnityEngine.Object` 重载了
        /// 这两个入口，实现里会**访问对象在 native 侧的那块内存**。而这里传进来的材质
        /// 恰恰是「可能刚被 <c>UnloadAssetBundle</c> 的
        /// <c>DestroyImmediate(..., allowDestroyingAssets:true)</c> 强拆掉」的共享资产材质
        /// （见 <see cref="InspectCardTile"/> 健康路径：它取自 `renderer.sharedMaterials`）。
        /// 对一个已释放的原生对象做哈希运算 ⇒ 落在失效地址 ⇒ **`C0000005` 写 AV**
        /// （EIP 77CBF87E、params[0]=2 —— 与 18:38 结果缓存那次完全同一签名）。
        /// 而本条路径每帧都在跑（`Tick` → `DrainInspectQueue` → `InspectCardTile`），
        /// 进一览第一帧就会消费上一场景残留的看护格子 ⇒「打开一览即崩」。
        ///
        /// 修法：**不用集合**。判重走 `ReferenceEquals`（纯托管指针比较，绝不触碰
        /// native 内存），集合仅在 `Remove` 时按引用扫一遍。数量 ≤128，线性扫成本可忽略。
        /// </summary>
        private static void AddKept(
            List<UnityEngine.Object> list,
            UnityEngine.Object asset)
        {
            if (asset == null)
            {
                return; // Unity 重载的 == 判定已销毁对象为 null：这里已挡掉大部分。
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], asset))
                {
                    return; // 已在名单里。
                }
            }

            list.Add(asset);
        }

        /// <summary>
        /// 从保活名单里去掉一个资产（淘汰用）。
        /// 同样只用引用比较 —— 见 <see cref="AddKept"/> 的说明。
        /// </summary>
        private static void RemoveKept(
            List<UnityEngine.Object> list,
            UnityEngine.Object asset)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], asset))
                {
                    list.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// 卡牌一览保活名单的上限。
        ///
        /// ⚠️ 2026-10-13 定案（三份 WER dump 全崩在 mono GC 内）：**绝不能用
        /// <c>Profiler.GetRuntimeMemorySizeLong</c> 按字节计账** —— 该 API 每次调用都会
        /// 触发一次 GC 收集，放进建格热路径等于一帧内强制 GC 几十次，mono 增量 GC
        /// 直接崩。改成纯数量 FIFO：128 ≈ 8 页的量（每页 16 张），覆盖当前页+缓冲；
        /// 被淘汰的卡再次显示时会重新解析并重新登记，功能无损。旧值 3000 在 32 位下
        /// 等于把浏览过的卡面全部钉死（第 6 页耗尽地址空间的帮凶）。
        /// </summary>
        private const int MaxKeptArtAssets = 128;

        private static void TrimArtKeepList()
        {
            while (ArtAssetsToKeepAlive.Count > MaxKeptArtAssets)
            {
                // 纯 FIFO：移掉最旧的一个即可。**不要**再调 `RemoveKept` ——
                // 那是无效操作（刚被移走的那个已经不在表里，只会白扫一遍 O(n)）。
                ArtAssetsToKeepAlive.RemoveAt(0);
            }
        }

        private static void ResolveCardMaterial(
            int cardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvol,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave,
            ref Material __result)
        {
            if (IsResolvingFoilEffectTemplate)
            {
                return;
            }

            ResolveCardMaterialCore(
                cardId, type, isEvol, isMutation, originalType, isChoiceBrave, ref __result);
        }

        private static void ResolveCardMaterialCore(
            int cardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvol,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave,
            ref Material __result)
        {
            if (__result != null && commonCardMaterial == null)
            {
                commonCardMaterial = UnityEngine.Object.Instantiate(__result);
            }

            // Borrowed card face: every card face in the UI and in battle is resolved
            // here, so redirecting this one lookup is enough for a card to display
            // another card's artwork - including across follower/spell/amulet kinds,
            // because the source material is fetched from the bundle it really lives in.
            if (TryGetArtSlot(
                    cardId,
                    type,
                    isEvol,
                    out int artResourceCardId,
                    out ResourcesManager.AssetLoadPathType artBundleType,
                    out bool artSourceIsEvol))
            {
                Material artMaterial = GetArtSlotMaterial(
                    artResourceCardId,
                    artBundleType,
                    artSourceIsEvol,
                    isMutation,
                    originalType,
                    isChoiceBrave);
                if (artMaterial != null)
                {
                    __result = artMaterial;
                }
            }

            Material foilEffectTemplate = GetFoilEffectMaterial(
                cardId,
                type,
                isEvol,
                isMutation,
                originalType,
                isChoiceBrave);
            Material customMaterial = CreateCardMaterial(
                cardId,
                isEvol,
                __result,
                foilEffectTemplate);
            if (customMaterial != null)
            {
                __result = customMaterial;
            }

            if (__result == null || __result.mainTexture == null)
            {
                Material rescued = ResolveMissingArtwork(
                    cardId,
                    type,
                    isEvol,
                    isMutation,
                    originalType,
                    isChoiceBrave,
                    __result);
                if (rescued != null)
                {
                    __result = rescued;
                }
            }

            // 抉择卡（剧情「肃清」系列就是这一类）的卡面图**只挂在 choiceBrave=true 的那一份材质上**：
            // 战斗里引擎按 true 取，所以手牌一直是好的；卡牌图鉴点开的大图
            // （`CardDetailUI.UpdateCardImage`）是按 false 取的，拿到的那份材质没有图 → 品红。
            // 普通方式拿不到图时，就照引擎在战斗里的方式（choiceBrave=true）再取一次，
            // 再退回到之前学到的抉择卡材质。
            if (!isChoiceBrave && (__result == null || __result.mainTexture == null))
            {
                Material choiceFace = ResolveChoiceFaceFallback(
                    cardId,
                    type,
                    isEvol,
                    isMutation,
                    originalType);
                if (choiceFace != null)
                {
                    __result = choiceFace;
                }
            }

            // 最后兜底：卡牌一览/卡组列表的瓦片在健康时记录过这张卡的材质
            // （LastGoodCardFaceMaterials），详情面板按常规取不到时直接用它——
            // 同一张卡的卡面，列表和详情必然一致。
            if (__result == null || __result.mainTexture == null)
            {
                if (LastGoodCardFaceMaterials.TryGetValue(cardId, out Material lastGood) &&
                    lastGood != null && lastGood.mainTexture != null)
                {
                    __result = lastGood;
                }
            }

            // 借「抉择卡视角」的卡面：这类 token 的材质挂在 choiceBrave=true 的
            // 那份上且资源号不同（引擎内部异画映射）——取到即用并钉包保活。
            //
            // ⚠️ 2026-10-13 19:xx：**必须用 `IsResolvingArtworkFallback` 门控这一支**。
            // `TryBorrowChoiceFace` 内部会用 `FindCardMaterialSafe` 再进一次引擎的
            // FindCardMaterial（＝我们这个 postfix），如果不禁，就会
            // ResolveCardMaterial → TryBorrowChoiceFace → FindCardMaterialSafe
            //   → ResolveCardMaterial → TryBorrowChoiceFace → … 无限递归 ⇒
            // StackOverflow ⇒ 无法 catch 的原生硬崩（就是「打开一览即崩」的真凶）。
            // 加了这个门控后，`TryBorrowChoiceFace` 自己触发的内层解析不会再走到这里，
            // 递归链在第一层就断掉（硬深度上限是第二道保险）。
            if (!IsResolvingArtworkFallback &&
                (__result == null || __result.mainTexture == null) &&
                TryBorrowChoiceFace(cardId, originalType, out Material groupMaterial))
            {
                __result = groupMaterial;
                string groupBundle = BundleFromMaterialName(groupMaterial.name);
                if (!string.IsNullOrEmpty(groupBundle))
                {
                    PinArtGroup(groupBundle);
                }
                KeepArtAssetsAlive(groupMaterial, true);
            }

            // 救不回来的那种（大图变品红的元凶就是它）要留痕：没有这一行，界面上只能看到紫色，
            // 日志里什么也没有。
            if (__result == null || __result.mainTexture == null)
            {
                WarnFoilEffectOnce(
                    $"face-unresolved:{cardId}:{type}:{isEvol}",
                    $"卡面 {cardId}（{type}, evo={isEvol}, mutation={isMutation}）" +
                    (__result == null ? "null" : "缺主贴图") + "（抢救后）");
            }

            // 抉择卡（技巧/秘术/奥义）在战斗里是按 choiceBrave=true 取图的，拿到的常常是
            // **闪卡变体材质**（`Wizard/VariantCardShader`）—— 材质和贴图都是好的，但普通卡
            // 的卡面在别处会被 `CardShaderDefine.ReplaceShader` 归一化，而这条路没有那一步，
            // 变体 shader 在手牌视图里就渲染成透明。这里补上引擎自己那一步。
            if (isChoiceBrave && __result != null)
            {
                try
                {
                    // 记下来：这条路的材质就是这批卡该有的卡面（下面挂到卡面层用）。
                    long choiceMaterialId = cardId >= 1000000000 ? cardId : (long)cardId * 10;
                    ChoiceFaceMaterials[choiceMaterialId.ToString()] = __result;
                }
                catch (Exception exception)
                {
                    Plugin.Logger.LogWarning($"[CardArt] 无法记住抉择卡材质：{exception.Message}");
                }
            }
        }

        // A card face goes black when the engine hands back no material at all, or a
        // material whose texture is missing - and the deck list asks for a card face once,
        // so a null answer stays blank until something makes the UI ask again. The bundle
        // with the artwork is simply not resident yet at that point, which is why most
        // cards recover on their own once the engine gets round to loading them and the
        // others - the alternate forms a card gains through 先谋 / 结晶 / 奥义 among them -
        // never do.
        //
        // The rescue therefore asks for the bundle itself, exactly the way the borrowed
        // face lookup does, and only falls back to the card's own identity chain (the
        // record the id belongs to, then its base card, then its normal record) when even
        // that yields nothing with a texture.
        private static Material ResolveMissingArtwork(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave,
            Material engineMaterial)
        {
            if (IsResolvingArtworkFallback || Toolbox.ResourcesManager == null || resourceCardId == 0)
            {
                return null;
            }

            CardParameter owner = ResolveCardParameter(resourceCardId);

            List<int> candidates = [];
            AddArtworkCandidate(candidates, resourceCardId, owner?.BaseCardId ?? 0);
            AddArtworkCandidate(candidates, resourceCardId, owner?.NormalCardId ?? 0);
            if (owner != null)
            {
                AddArtworkCandidate(candidates, resourceCardId, owner.ResourceCardId);
            }

            try
            {
                IsResolvingArtworkFallback = true;

                // The artwork may simply not be resident yet, and the caller may also be
                // asking under the wrong kind of card: a spell that borrows a follower's
                // resource id is looked up in the spell bundles, where it cannot be found.
                // Both are worth another try before giving up on this id.
                ResourcesManager.AssetLoadPathType otherType =
                    type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                List<int> idsToTry = [resourceCardId];
                idsToTry.AddRange(candidates);

                foreach (int candidate in idsToTry)
                {
                    ResourcesManager.AssetLoadPathType[] typesToTry = [type, otherType];
                    foreach (ResourcesManager.AssetLoadPathType candidateType in typesToTry)
                    {
                        Material material = FindCardMaterialSafe(
                            candidate,
                            candidateType,
                            isEvolution,
                            isMutation,
                            originalType,
                            isChoiceBrave);

                        if (material == null || material.mainTexture == null)
                        {
                            if (TryLoadArtSourceBundleOnDemand(candidate, candidateType))
                            {
                                material = FindCardMaterialSafe(
                                    candidate,
                                    candidateType,
                                    isEvolution,
                                    isMutation,
                                    originalType,
                                    isChoiceBrave);
                            }
                        }

                        if (material == null || material.mainTexture == null)
                        {
                            continue;
                        }

                        // Reaching here is routine rather than a fault: a card face is asked
                        // for once, the engine can answer it under the other kind of card,
                        // and without this the face would simply stay black.
                        return material;
                    }
                }

                return null;
            }
            finally
            {
                IsResolvingArtworkFallback = false;
            }
        }

        private static Material FindCardMaterialSafe(
            int resourceCardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave)
        {
            try
            {
                return Toolbox.ResourcesManager.FindCardMaterial(
                    resourceCardId,
                    type,
                    isEvolution,
                    isMutation,
                    originalType,
                    isChoiceBrave);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 按「抉择卡」的方式再取一次卡面（<c>choiceBrave=true</c>），取不到再退回之前学到的
        /// 抉择卡材质（<see cref="ChoiceFaceMaterials"/>）。
        /// 只在这张卡按普通方式确实拿不到带图的材质时调用。
        /// </summary>
        private static Material ResolveChoiceFaceFallback(
            int cardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType)
        {
            if (IsResolvingArtworkFallback || Toolbox.ResourcesManager == null || cardId == 0)
            {
                return null;
            }

            try
            {
                IsResolvingArtworkFallback = true;

                ResourcesManager.AssetLoadPathType otherType =
                    type == ResourcesManager.AssetLoadPathType.UnitCardMaterial
                        ? ResourcesManager.AssetLoadPathType.SpellCardMaterial
                        : ResourcesManager.AssetLoadPathType.UnitCardMaterial;

                foreach (ResourcesManager.AssetLoadPathType candidateType in new[] { type, otherType })
                {
                    Material material = FindCardMaterialSafe(
                        cardId, candidateType, isEvolution, isMutation, originalType, true);

                    if (material == null || material.mainTexture == null)
                    {
                        if (TryLoadArtSourceBundleOnDemand(cardId, candidateType))
                        {
                            material = FindCardMaterialSafe(
                                cardId, candidateType, isEvolution, isMutation, originalType, true);
                        }
                    }

                    if (material != null && material.mainTexture != null)
                    {
                        WarnFoilEffectOnce(
                            "choice-face-fallback:" + cardId,
                            $"card face {cardId}: 普通取法没有图，按抉择卡（choiceBrave）取到了带图材质，已改用它");
                        return material;
                    }
                }

                Material known = FindKnownChoiceFaceMaterial(cardId);
                if (known != null)
                {
                    WarnFoilEffectOnce(
                        "choice-face-known:" + cardId,
                        $"card face {cardId}: 普通取法没有图，改用之前学到的抉择卡材质");
                    return known;
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 卡 {cardId} 的抉择卡面兜底失败：{exception.Message}");
            }
            finally
            {
                IsResolvingArtworkFallback = false;
            }

            return null;
        }

        /// <summary>这张卡（或它的基础卡/普通版）之前学到的抉择卡材质。</summary>
        private static Material FindKnownChoiceFaceMaterial(int cardId)
        {
            CardParameter owner = ResolveCardParameter(cardId);
            foreach (int candidate in new[]
                     {
                         cardId,
                         owner?.ResourceCardId ?? 0,
                         owner?.BaseCardId ?? 0,
                         owner?.NormalCardId ?? 0
                     })
            {
                if (candidate == 0)
                {
                    continue;
                }

                long materialId = candidate >= 1000000000 ? candidate : (long)candidate * 10;
                if (ChoiceFaceMaterials.TryGetValue(materialId.ToString(), out Material material) &&
                    material != null && material.mainTexture != null)
                {
                    return material;
                }
            }

            return null;
        }

        // Collects the resource ids worth trying for a card face that came back without
        // artwork, skipping zeroes and anything that is just the id we already tried.
        private static void AddArtworkCandidate(List<int> candidates, int triedResourceId, int cardId)
        {
            if (cardId == 0 || cardId == triedResourceId || candidates.Contains(cardId))
            {
                return;
            }

            CardParameter parameter = ResolveCardParameter(cardId);
            int resourceId = parameter != null ? parameter.ResourceCardId : 0;
            if (resourceId != 0 && resourceId != triedResourceId && !candidates.Contains(resourceId))
            {
                candidates.Add(resourceId);
            }
        }

        [HarmonyPatch(typeof(BattleResourceMgr), nameof(BattleResourceMgr.LoadCardImageMaterial))]
        [HarmonyPrefix]
        public static bool BattleResourceMgr_LoadCardImageMaterial(
            int cardId,
            bool isEvolution,
            ref VfxBase __result)
        {
            int resourceCardId = ResolveResourceCardId(cardId);
            if (!Utils.HasExternalTexture(resourceCardId, isEvolution) &&
                !ArtSlotsByTargetResourceId.ContainsKey(resourceCardId))
            {
                return true;
            }

            // The original loader assumes an AssetBundle material exists and dereferences
            // null for external-only cards. The postfix below supplies the material instead.
            __result = NullVfx.GetInstance();
            return false;
        }

        private static readonly HashSet<string> ChoiceFrameLog = [];

        // 抉择卡（技巧/秘术/奥义）在战斗里是**刻意**画成"英雄技卡"样式的：
        // BattleResourceMgr.GetRerityMaterial 在 isChoiceBraveCard 为真时返回
        // _choiceBraveCardFrameMaterials[rarity]（CardFrame_HS_*，shader 是 Front0
        // —— 不带正面贴图），网格也是另一套 md_card_heroskill。所以手牌上只剩卡框、
        // 中间是空的，看起来就是"透明"。取图、材质、shader 全都是好的，问题在这个选择上。
        //
        // 这里把这一支改成"抉择卡也用普通法术/随从卡框"（CardFrame_S_* / BTL_*，Front1
        // 带正面贴图），它就会像普通卡一样把卡面画出来。只影响抉择卡，且只换卡框材质。
        [HarmonyPatch(typeof(Wizard.Battle.Resource.BattleResourceMgr), "GetRerityMaterial")]
        [HarmonyPrefix]
        public static bool BattleResourceMgr_GetRerityMaterial_ChoiceFace(
            Wizard.Battle.Resource.BattleResourceMgr __instance,
            bool __0,
            bool __1,
            int __2,
            bool __3,
            ref Material __result)
        {
            if (!__3 || __instance == null)
            {
                return true;      // 不是抉择卡：原样走原版
            }

            // 抉择卡（技巧/秘术/奥义）在 CardTemplate 里会走一段**专用装配**：
            // 把网格换成 md_card_heroskill，再取 GetRerityMaterial(..., isChoiceBraveCard: true)
            // 当卡框。而原版这个分支取的是 _choiceBraveCardFrameMaterials —— 那个数组
            // **只在 Data.CurrentFormat == 39 时才加载**；普通剧情/练习战不是 39，
            // 于是这里空引用或返回 null，装配中断，卡面（MaterialArrayNormal[1]）永远挂不上
            // → 手牌上那张卡就是透明的（而且原版抛异常时 postfix 不会执行，所以之前
            // 打在这个方法上的 postfix 一行日志都没有）。
            //
            // 这里直接给它**普通手牌卡框**（带正面贴图那支）并跳过原版，让它像普通卡一样画出来。
            try
            {
                string fieldName = __1
                    ? "_handSpellCardFrameMaterials"
                    : (__0 ? "_handStandardCardFrameMaterials" : "_inPlayStandardCardFrameMaterials");
                System.Reflection.FieldInfo field = AccessTools.Field(__instance.GetType(), fieldName);
                Material[] frames = field != null ? field.GetValue(__instance) as Material[] : null;
                if (frames == null || __2 < 0 || __2 >= frames.Length || frames[__2] == null)
                {
                    return true;      // 拿不到就交回原版，绝不比原版更差
                }

                __result = frames[__2];
                if (ChoiceFrameLog.Add(fieldName + ":" + __2))
                {
                }

                return false;
            }
            catch (Exception exception)
            {
                Plugin.Logger.LogWarning($"[CardArt] 无法替换抉择卡边框：{exception.Message}");
                return true;
            }
        }

        [HarmonyPatch(typeof(BattleResourceMgr), nameof(BattleResourceMgr.GetCardImageMaterial))]
        [HarmonyPostfix]
        public static void BattleResourceMgr_GetCardImageMaterial(
            int cardId,
            bool isEvolution,
            ref Material __result)
        {
            CardParameter target = ResolveCardParameter(cardId);
            int resourceCardId = target?.ResourceCardId ?? cardId;
            ResourcesManager.AssetLoadPathType type = target != null && UsesUnitCardMaterial(target)
                ? ResourcesManager.AssetLoadPathType.UnitCardMaterial
                : ResourcesManager.AssetLoadPathType.SpellCardMaterial;
            bool isMutation = target != null && CardMaster.IsMutationCardCheck(target.BaseCardId);
            CardBasePrm.CharaType originalType = target?.CharType ?? CardBasePrm.CharaType.NORMAL;

            // Borrowed card face: this path builds the material from a bundle path of
            // its own instead of FindCardMaterial, so the borrowed artwork has to be
            // supplied here as well.
            Material artMaterial = null;
            if (TryGetArtSlot(
                    resourceCardId,
                    type,
                    isEvolution,
                    out int artResourceCardId,
                    out ResourcesManager.AssetLoadPathType artBundleType,
                    out bool artSourceIsEvol))
            {
                artMaterial = GetArtSlotMaterial(
                    artResourceCardId,
                    artBundleType,
                    artSourceIsEvol,
                    isMutation,
                    originalType,
                    false);
            }

            Material foilEffectTemplate = GetFoilEffectMaterial(
                resourceCardId,
                type,
                isEvolution,
                isMutation,
                originalType,
                false);
            Material customMaterial = CreateCardMaterial(
                resourceCardId,
                isEvolution,
                __result ?? artMaterial,
                foilEffectTemplate);
            if (customMaterial != null)
            {
                __result = customMaterial;
                ApplyCardShader(customMaterial, target);
            }
            else if (__result == null && artMaterial != null)
            {
                __result = artMaterial;
                ApplyCardShader(artMaterial, target);
            }

            // 这条路径自己拼包名，不走 FindCardMaterial，所以「借图卡的包还没加载」
            // 这个坑要在这里单独兜一次：先按需把装着材质的包加载进来再查一遍。
            if ((__result == null || __result.mainTexture == null) && target != null)
            {
                Material rescued = ResolveMissingArtwork(
                    resourceCardId,
                    type,
                    isEvolution,
                    isMutation,
                    originalType,
                    false,
                    __result);
                if (rescued != null)
                {
                    __result = rescued;
                    ApplyCardShader(rescued, target);
                }
            }
        }

        [HarmonyPatch(typeof(UnitCardCreator), nameof(UnitCardCreator.SetupUnitCardMaterialToCardMesh))]
        [HarmonyPrefix]
        public static void UnitCardCreator_SetupUnitCardMaterialToCardMesh(
            CardParameter cardBasePrm,
            Material normalCardArtMaterial)
        {
            ApplyCardShader(normalCardArtMaterial, cardBasePrm);
        }

        [HarmonyPatch(typeof(FieldCardCreator), nameof(FieldCardCreator.SetupFieldCardMaterialToCardMesh))]
        [HarmonyPrefix]
        public static void FieldCardCreator_SetupFieldCardMaterialToCardMesh(
            CardParameter cardBasePrm,
            Material normalCardArtMaterial)
        {
            ApplyCardShader(normalCardArtMaterial, cardBasePrm);
        }

        private static CardParameter ResolveCardParameter(int cardId)
        {
            return CardMaster.GetInstanceForBattle()?.GetCardParameterFromId(cardId);
        }

        private static int ResolveResourceCardId(int cardId)
        {
            CardParameter parameter = ResolveCardParameter(cardId);
            return parameter?.ResourceCardId ?? cardId;
        }

        private static Material GetFoilEffectMaterial(
            int targetResourceCardId,
            ResourcesManager.AssetLoadPathType type,
            bool isEvolution,
            bool isMutation,
            CardBasePrm.CharaType originalType,
            bool isChoiceBrave)
        {
            if (!FoilEffectsByTargetResourceId.TryGetValue(
                    targetResourceCardId,
                    out FoilEffectBinding binding))
            {
                return null;
            }

            if (Toolbox.ResourcesManager == null)
            {
                return null;
            }

            try
            {
                IsResolvingFoilEffectTemplate = true;
                Material material = Toolbox.ResourcesManager.FindCardMaterial(
                    binding.SourceFoilResourceCardId,
                    type,
                    isEvolution,
                    isMutation,
                    originalType,
                    isChoiceBrave);
                if (material == null)
                {
                    WarnFoilEffectOnce(
                        $"material-unavailable:{binding.SourceFoilCardId}:{isEvolution}",
                        $"闪卡效果来源 {binding.SourceFoilCardId} 的材质不可用；改用目标材质");
                }
                return material;
            }
            finally
            {
                IsResolvingFoilEffectTemplate = false;
            }
        }

        private static Material CreateCardMaterial(
            int resourceCardId,
            bool isEvolution,
            Material originalMaterial,
            Material foilEffectTemplate)
        {
            Texture2D texture = Utils.GetExternalTexture(resourceCardId, isEvolution);
            if (texture == null && foilEffectTemplate == null)
            {
                return null;
            }

            // Never display the source card's artwork merely because its foil
            // material was selected. If the target has no external image and
            // the target bundle is not loaded, leave the original path intact.
            if (texture == null && foilEffectTemplate != null && originalMaterial == null)
            {
                WarnFoilEffectOnce(
                    $"missing-target-material:{resourceCardId}:{isEvolution}",
                    $"目标材质 {resourceCardId} 不可用；已跳过闪卡效果覆盖");
                return null;
            }

            Material materialTemplate = foilEffectTemplate ?? originalMaterial ?? commonCardMaterial;
            if (materialTemplate == null)
            {
                Plugin.Logger.LogWarning(
                    $"无法创建卡牌材质 {resourceCardId}：没有加载材质模板");
                return null;
            }

            Texture targetTexture = texture ?? originalMaterial?.mainTexture;
            string cacheKey = resourceCardId + ":" + (isEvolution ? "1" : "0") + ":" +
                materialTemplate.GetInstanceID() + ":" +
                (targetTexture != null ? targetTexture.GetInstanceID() : 0);
            if (CardMaterialCache.TryGetValue(cacheKey, out Material cached))
            {
                // 贴图会随包卸载被 Unity 销毁，缓存里那条于是变成一张**黑卡**，而且会一直黑到
                // 下次重建卡表（那时才清缓存）—— 这就是「刷新一下就好了」的另一半原因。
                // 已经没贴图的条目直接丢掉重建，不还给调用方。
                if (cached != null && cached.mainTexture != null)
                {
                    return cached;
                }

                CardMaterialCache.Remove(cacheKey);
            }

            Material material = UnityEngine.Object.Instantiate(materialTemplate);
            AddGeneratedCardMaterial(material);
            if (targetTexture != null)
            {
                material.mainTexture = targetTexture;
                if (material.HasProperty("_MainTex"))
                {
                    material.SetTexture("_MainTex", targetTexture);
                }

                // 只缓存带贴图的那一份：没有贴图的材质一旦进了缓存，之后每次查询
                // 都会拿到同一张黑卡，直到缓存被清掉。
                CardMaterialCache[cacheKey] = material;
                CardMaterialCacheOrder.Add(cacheKey);
                TrimGeneratedCardMaterialCaches();
            }

            Plugin.Logger.LogDebug(
                $"资源 {resourceCardId} 的自定义{(isEvolution ? "进化" : "普通")}材质已加载");
            return material;
        }

        // 我们 Instantiate 出来的轮播材质（每张变体一份）在浏览期间**原先只增不减**，
        // 只在重建卡表时清空。翻页/连点时这一批会一路堆在 32 位 mono 堆上——正是第二条
        // 崩溃路径（mono 元数据表越界）的一大来源。这里按纯数量 FIFO 封顶：淘汰时材质
        // 只从我们自己的容器里移除，不主动 Destroy —— 引擎/UI 可能还在用它，交给
        // UnloadUnusedAssets 按引用计数自然回收即可（和我们保活名单是同一套思路）。
        private static readonly List<Material> GeneratedCardMaterialOrder = [];

        private static readonly List<string> CardMaterialCacheOrder = [];

        private const int MaxGeneratedCardMaterials = 512;

        private static void AddGeneratedCardMaterial(Material material)
        {
            if (material == null || !GeneratedCardMaterials.Add(material))
            {
                return;
            }

            GeneratedCardMaterialOrder.Add(material);
            TrimGeneratedCardMaterialCaches();
        }

        private static void TrimGeneratedCardMaterialCaches()
        {
            while (GeneratedCardMaterialOrder.Count > MaxGeneratedCardMaterials)
            {
                Material oldest = GeneratedCardMaterialOrder[0];
                GeneratedCardMaterialOrder.RemoveAt(0);
                GeneratedCardMaterials.Remove(oldest);
            }

            while (CardMaterialCacheOrder.Count > MaxGeneratedCardMaterials)
            {
                string oldestKey = CardMaterialCacheOrder[0];
                CardMaterialCacheOrder.RemoveAt(0);
                if (CardMaterialCache.TryGetValue(oldestKey, out Material oldestMaterial))
                {
                    CardMaterialCache.Remove(oldestKey);
                    GeneratedCardMaterials.Remove(oldestMaterial);
                }
            }
        }

        private static void ApplyCardShader(Material material, CardParameter parameter)
        {
            if (material == null || parameter == null)
            {
                return;
            }

            // 只换**我们自己生成**的材质（CreateCardMaterial 里 Instantiate 出来的那些）。
            //
            // 游戏自己的材质，shader 是它按那个包里贴图的布局挑好的：素材包里 foil / variant
            // 材质的贴图挂在 variant shader 才认的属性上，这里硬按 IsFoil 把它换成普通
            // shader（或反过来），材质就会采样到空的贴图属性 —— 战斗里手牌/场上那张卡
            // 直接变透明。2D 卡面（卡组列表、卡牌图鉴）不走这两个入口，所以那边一直是好的。
            if (!GeneratedCardMaterials.Contains(material))
            {
                WarnFoilEffectOnce(
                    "keep-engine-shader:" + material.shader?.name,
                    $"保留引擎卡牌材质的包内 shader '{material.shader?.name}' " +
                    "（换掉它会导致战斗中的手牌/场上卡透明）");
                return;
            }

            bool showFoilAnimation = parameter.IsFoil &&
                PlayerPrefsWrapper.GetBool(PlayerPrefsWrapper.SHOW_FOIL_CARD_ANIMATION);
            string shaderName = showFoilAnimation
                ? CardShaderDefine.CARD_SHADER_FOIL
                : CardShaderDefine.CARD_SHADER_DEFAULT;
            Shader shader = Shader.Find(shaderName);
            if (shader == null)
            {
                WarnFoilEffectOnce(
                    $"missing-shader:{shaderName}",
                    $"找不到卡牌 shader {shaderName}");
                return;
            }
            material.shader = shader;
        }
    }


}
