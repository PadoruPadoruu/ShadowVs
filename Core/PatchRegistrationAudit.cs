using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Shadowbus
{
    /// <summary>
    /// 补丁注册兜底 —— 修「补丁类写好了、却从未被注册」这一类缺陷。
    ///
    /// 一、为什么需要它
    ///
    /// 本插件的 Harmony 注册用的是**显式逐个** `Harmony.CreateAndPatchAll(typeof(X))`
    /// （见 `Plugin.ApplyPatches`），而 Harmony 的 `PatchAll(Type)` 只处理**该类型自己声明**
    /// 的方法（`PatchTools.GetPatchMethods` → `AccessTools.GetDeclaredMethods`，**不递归嵌套类**）。
    /// 也就是说：新建一个补丁类、忘了往 `Plugin.ApplyPatches` 里加一行，编译照样通过、
    /// 运行照样启动、**零报错、零日志**，补丁只是静静躺着不生效。
    ///
    /// 这个坑在本项目已经栽过三次（源码里都有记录）：
    ///   · `Server/BattleRandomSync.cs`（随机流同拍）—— 2026-10-09 才发现，整局零 `[SpinSync]`；
    ///   · `BattleReceiveMirrorGuard.cs`（接收端区域镜像纠偏）—— 2026-10-11 加，从未注册；
    ///   · `Server/Room/ExtraTurnBridge.cs`（追加回合落地）—— 2026-10-11 加，从未注册，
    ///     直接导致「次元超越」把两端打成回合死锁（见该文件注释）。
    ///
    /// 光靠「下次记得加」不解决问题，所以这里留一道**机械护栏**：启动时把
    /// 「声明了 Harmony 补丁的类型」与「真正生效的补丁类型」对一遍，差集**自动补注册**
    /// 并打一条 Warning 点名。漏注册从此不可能静默。
    ///
    /// 二、为什么不直接改成 `Harmony.PatchAll(assembly)`
    ///
    /// 那会把已经在 `Plugin.ApplyPatches` 里显式注册过的类**再打一遍**，同一补丁执行两次
    /// （Harmony 不做去重），反而制造新事故。这里只补「一个补丁都没生效」的类型，天然安全。
    ///
    /// 三、安全边界
    ///
    /// · 只处理带 `[Harmony*]` 特性的具体类型（跳过接口、开放泛型、抽象基类、编译器生成类）；
    /// · 只补「零生效补丁」的类型 —— 已生效的绝不重复注册；
    /// · 单个类型注册失败只记日志，不影响其它；
    /// · 整体 try/catch：审计本身出问题也绝不能拖垮插件启动。
    /// </summary>
    internal static class PatchRegistrationAudit
    {
        internal static void ApplyMissingPatches(Harmony harmony)
        {
            if (harmony == null)
                return;

            try
            {
                Assembly assembly = typeof(PatchRegistrationAudit).Assembly;

                // 1) 候选：自己带 [HarmonyPatch]，或任一方法带 [Harmony*] 特性的类型。
                List<Type> candidates = new List<Type>();
                foreach (Type type in SafeGetTypes(assembly))
                {
                    if (IsPatchCandidate(type))
                        candidates.Add(type);
                }

                // 2) 已经真正生效的补丁类型（谁的方法被打上了，谁的 DeclaringType 就出现）。
                //    ⚠️ 必须用 **静态** `Harmony.GetAllPatchedMethods()`，不能用某个实例的
                //    `harmony.GetPatchedMethods()`：后者只统计 `Owners.Contains(this.Id)`
                //    的补丁，而本项目绝大多数补丁是通过 `Harmony.CreateAndPatchAll(typeof(X))`
                //    静态重载注册到**别的 Harmony 实例**上的（owner id 不是 Plugin 手里那个）。
                //    2026-10-12 实测：用实例级版本会让"已生效"集合几乎为空，把 80 多个
                //    **已经注册过**的补丁类判成未注册并重复注册一遍 —— 补丁双跑直接造成
                //    客机进房时主线程卡死（`[OnlineRoomInput] 已从剪贴板填入` 被打两次）。
                //    `Harmony.GetPatchInfo` 本身就是静态合并视图，配 GetAllPatchedMethods 才准。
                HashSet<Type> applied = new HashSet<Type>();
                foreach (MethodBase original in Harmony.GetAllPatchedMethods())
                {
                    Patches info = Harmony.GetPatchInfo(original);
                    if (info == null)
                        continue;
                    CollectOwners(info.Prefixes, applied);
                    CollectOwners(info.Postfixes, applied);
                    CollectOwners(info.Transpilers, applied);
                    CollectOwners(info.Finalizers, applied);
                }

                // 3) 差集 → 兜底补注册。
                List<Type> missing = candidates.Where(t => !applied.Contains(t)).ToList();

                // 安全阀：若"已生效"枚举结果异常地小（阈值 = 候选数的 1/4），说明枚举本身
                // 出了问题（例如 Harmony API 又变了），此时**宁可只点名也绝不自动补注册**——
                // 误判的代价是补丁被重复注册（补丁双跑），2026-10-12 实测会直接把客机
                // 进房流程卡死，远比"少一个死代码补丁"严重得多。
                int suspiciousThreshold = System.Math.Max(1, candidates.Count / 4);
                if (applied.Count < suspiciousThreshold)
                {
                    Plugin.Logger.LogWarning(
                        $"[PatchAudit] ⚠️ 只枚举到 {applied.Count} 个已生效补丁类型，" +
                        $"候选却有 {candidates.Count} 个（低于安全阈值 {suspiciousThreshold}）——" +
                        "枚举可能失效，本轮**不做**兜底补注册，只点名，请人工核对：");
                    foreach (Type type in missing)
                        Plugin.Logger.LogWarning($"[PatchAudit]   疑似未注册：{type.FullName}");
                    return;
                }

                int patchedCount = 0;
                foreach (Type type in missing)
                {
                    try
                    {
                        Harmony.CreateAndPatchAll(type, harmony.Id);
                        patchedCount++;
                        Plugin.Logger.LogWarning(
                            $"[PatchAudit] 补丁类 {type.FullName} **从未被显式注册**——已兜底补注册。" +
                            "请把它加进 Plugin.ApplyPatches（否则一旦本审计被关掉，它又变死代码）。");
                    }
                    catch (Exception ex)
                    {
                        Plugin.Logger.LogError(
                            $"[PatchAudit] 兜底注册 {type.FullName} 失败：{ex.Message}");
                    }
                }

                Plugin.Logger.LogInfo(
                    $"[PatchAudit] 补丁类 {candidates.Count} 个，已生效 {applied.Count} 个，" +
                    $"兜底补注册 {patchedCount} 个。");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError("[PatchAudit] 补丁注册审计异常（忽略）：" + ex);
            }
        }

        private static void CollectOwners(IEnumerable<Patch> patches, HashSet<Type> target)
        {
            if (patches == null)
                return;
            foreach (Patch patch in patches)
            {
                try
                {
                    MethodInfo method = patch.PatchMethod;
                    if (method != null && method.DeclaringType != null)
                        target.Add(method.DeclaringType);
                }
                catch
                {
                    // PatchMethod 的 getter 会去 AppDomain 里找程序集，个别情况下会抛。
                }
            }
        }

        private static bool IsPatchCandidate(Type type)
        {
            if (type == null || type.IsInterface || type.IsGenericTypeDefinition)
                return false;
            // 抽象基类（静态类是 abstract + sealed，要保留）。
            if (type.IsAbstract && !type.IsSealed)
                return false;
            // 编译器生成的闭包 / 匿名类。
            if (type.Name.StartsWith("<", StringComparison.Ordinal))
                return false;

            if (HasHarmonyAttribute(type))
                return true;

            MethodInfo[] methods = type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance |
                BindingFlags.DeclaredOnly);
            foreach (MethodInfo method in methods)
            {
                if (HasHarmonyAttribute(method))
                    return true;
            }
            return false;
        }

        private static bool HasHarmonyAttribute(MemberInfo member)
        {
            try
            {
                object[] attributes = member.GetCustomAttributes(false);
                foreach (object attribute in attributes)
                {
                    if (attribute.GetType().Name.StartsWith("Harmony", StringComparison.Ordinal))
                        return true;
                }
            }
            catch
            {
                // 拿特性失败按「没有」处理。
            }
            return false;
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null);
            }
        }
    }
}
