using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    internal static class NativeSpaceProjectilePatchTargets
    {
        private static readonly Type[] LaunchSignature =
        {
            typeof(Thing), typeof(UnityEngine.Vector3), typeof(LocalTargetInfo),
            typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool),
            typeof(Thing), typeof(ThingDef)
        };

        private static readonly Type[] CastSignature =
        {
            typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool)
        };

        private static readonly Type[] ShootLineSignature =
        {
            typeof(IntVec3), typeof(LocalTargetInfo), typeof(ShootLine).MakeByRefType(),
            typeof(bool)
        };

        private static readonly Type[] MinRangeSignature = { typeof(LocalTargetInfo), typeof(Thing) };

        internal static IEnumerable<MethodBase> ProjectileMethods(string name, Type[] signature)
            => DeclaredVirtualMethods(typeof(Verse.Projectile), name, signature);

        internal static IEnumerable<MethodBase> VerbCastMethods()
            => DeclaredVirtualMethods(typeof(Verb), nameof(Verb.TryStartCastOn), CastSignature);

        internal static IEnumerable<MethodBase> VerbShotMethods()
            => DeclaredVirtualMethods(typeof(Verb), "TryCastShot", Type.EmptyTypes);

        internal static IEnumerable<MethodBase> VerbShootLineMethods()
            => DeclaredVirtualMethods(typeof(Verb), "TryFindShootLineFromTo", ShootLineSignature);

        internal static IEnumerable<MethodBase> VerbMinRangeMethods()
            => DeclaredVirtualMethods(typeof(VerbProperties), "EffectiveMinRange", MinRangeSignature);

        private static IEnumerable<MethodBase> DeclaredVirtualMethods(Type root, string name,
            Type[] signature)
        {
            return GenTypes.AllTypes.Where(type => type != null && root.IsAssignableFrom(type))
                .Select(type => type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, signature, null))
                .Where(method => method != null && !method.IsAbstract)
                .GroupBy(method => (method.Module, method.MetadataToken))
                .Select(group => (MethodBase)group.First());
        }

        internal static Type[] LaunchParameters => LaunchSignature;
    }

    /// <summary>
    /// Observe every concrete override of the real Projectile.Launch signature. The projectile
    /// remains on its source map until the first Tick boundary, so derived Launch bodies and
    /// their callers may finish initializing it.
    /// </summary>
    // Installed per target by ResilientDynamicPatchInstaller. Third-party assemblies may
    // contain stale IL that Harmony cannot read on this RimWorld version.
    internal static class Patch_NativeSpaceProjectile_Launch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.ProjectileMethods(nameof(Verse.Projectile.Launch),
                NativeSpaceProjectilePatchTargets.LaunchParameters);

        private static void Postfix(Verse.Projectile __instance, object[] __args)
        {
            Thing launcher = __args?.Length > 0 ? __args[0] as Thing : null;
            Thing equipment = __args?.Length > 6 ? __args[6] as Thing : null;
            Current.Game?.GetComponent<UniverseManager>()?.Projectiles
                .RegisterNativeLaunch(__instance, launcher, equipment);
        }
    }

    internal static class Patch_NativeSpaceProjectile_Tick
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.ProjectileMethods("Tick", Type.EmptyTypes);

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Verse.Projectile __instance,
            out SpaceDamageAttributionService.Scope __state)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            __state = SpaceDamageAttributionService.HasTrackedNativeProjectiles && universe != null
                ? universe.DamageSources.EnterNative(__instance) : default;
            if (!SpaceProjectileService.HasPendingNativeProjectiles) return true;
            // Thing.DoTick invokes Tick and may then invoke TickInterval in the same call. Do not
            // despawn here: doing so would let the following native TickInterval run with Map=null.
            // Suppress the local Tick body and leave the record for the interval boundary.
            return universe == null || !universe.Projectiles.IsPendingNativeProjectile(__instance);
        }

        private static void Postfix(Verse.Projectile __instance,
            SpaceDamageAttributionService.Scope __state)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe != null) universe.DamageSources.FinishNativeTick(__instance, __state);
            else __state.Dispose();
        }
    }

    internal static class Patch_NativeSpaceProjectile_TickInterval
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.ProjectileMethods("TickInterval", new[] { typeof(int) });

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Verse.Projectile __instance,
            out SpaceDamageAttributionService.Scope __state)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            __state = SpaceDamageAttributionService.HasTrackedNativeProjectiles && universe != null
                ? universe.DamageSources.EnterNative(__instance) : default;
            if (!SpaceProjectileService.HasPendingNativeProjectiles) return true;
            return universe == null || !universe.Projectiles.TryCapturePendingNativeProjectile(__instance);
        }


        private static void Postfix(Verse.Projectile __instance,
            SpaceDamageAttributionService.Scope __state)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe != null) universe.DamageSources.FinishNativeTick(__instance, __state);
            else __state.Dispose();
        }
    }

    /// <summary>
    /// Space-mode adapted turrets may start their real Verb only through Delta-V fire control.
    /// The gate is also the authorization point: it renews the granted ray to the live muzzle
    /// and can rebuild an expired grant, so source implementations whose warmup or head sweep
    /// outlives the original grant window still fire instead of deadlocking here.
    /// </summary>
    internal static class Patch_NativeSpaceWeapon_TryStartCastOn
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.VerbCastMethods();

        private static bool Prefix(Verb __instance, ref bool __result)
        {
            if (__instance?.Caster is not ThingWithComps caster) return true;
            CompSpaceWeapon weapon = caster.TryGetComp<CompSpaceWeapon>();
            if (weapon?.SpaceModeEnabled != true
                || !AutoSpaceWeaponTurretBridge.IsNativeAdapted(caster.def)) return true;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            SpaceProjectileService projectiles = universe?.Projectiles;
            if (projectiles == null) return true;
            if (projectiles.NativeCastAuthorized(__instance))
            {
                if (caster is Building_Turret turret
                    && turret.TryGetComp<CompSpaceWeaponTraverse>() is { } traverse)
                {
                    projectiles.RefreshNativeFireDirection(__instance, traverse.CurrentAngle);
                    projectiles.ExtendNativeAuthorization(__instance);
                }
                return true;
            }
            if (caster is Building_Turret rebuild
                && AutoSpaceWeaponTurretBridge.ReauthorizeNativeCast(rebuild, __instance))
                return true;
            __result = false;
            return false;
        }
    }

    /// <summary>
    /// 太空模式下协议格只是发射方位的本地代理，来源 Verb 对它做的本地射程／视线判定由火控替答；
    /// 地面模式与未登记的本地目标保持原版判定。
    /// </summary>
    internal static class Patch_Verb_ProtocolCellExemption
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.VerbShootLineMethods();

        private static bool Prefix(Verb __instance, IntVec3 root, LocalTargetInfo targ,
            ref ShootLine resultingLine, ref bool __result)
        {
            if (__instance?.Caster is not Building_Turret turret
                || !AutoSpaceWeaponTurretBridge.SpaceMode(turret)
                || !AutoSpaceWeaponTurretBridge.IsNativeAdapted(turret.def)) return true;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe?.Projectiles.TryGetNativeProtocolCell(__instance, out IntVec3 cell) != true
                || targ.Cell != cell) return true;
            resultingLine = new ShootLine(root, cell);
            __result = true;
            return false;
        }
    }

    /// <summary>
    /// 太空模式下协议格由火控替答射程判定：登记在案的协议格对一切本地最小射程计算
    /// （建筑层 OrderAttack 分支、施法链与来源内部逻辑）一律按 0 处理；地面模式、其他
    /// 目标与选中绘制的最小射程环（bool 重载）保持原判定。最大射程不需替答：选格构造
    /// 保证协议格距离不超过来源射程。
    /// </summary>
    internal static class Patch_VerbProperties_ProtocolCellMinRange
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.VerbMinRangeMethods();

        private static bool Prefix(LocalTargetInfo target, Thing caster, ref float __result)
        {
            if (caster is not Building_Turret turret
                || !AutoSpaceWeaponTurretBridge.SpaceMode(turret)
                || !AutoSpaceWeaponTurretBridge.IsNativeAdapted(turret.def)) return true;
            Verb verb = turret.AttackVerb;
            if (verb == null) return true;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe?.Projectiles.TryGetNativeProtocolCell(verb, out IntVec3 cell) != true
                || target.Cell != cell) return true;
            __result = 0f;
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_NativeSpaceWeapon_BurstCompleted
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(Verb), "TryCastNextBurstShot");

        private static void Postfix(Verb __instance)
        {
            Current.Game?.GetComponent<UniverseManager>()?.Projectiles.CompleteNativeBurst(__instance);
        }
    }

    /// <summary>
    /// Observes every concrete TryCastShot. Only its result separates a consumed shot that
    /// launched nothing capturable from a shot the source Verb declined to fire.
    /// </summary>
    internal static class Patch_NativeSpaceWeapon_ShotResult
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeSpaceProjectilePatchTargets.VerbShotMethods();

        private static void Postfix(Verb __instance, bool __result)
        {
            // Harmony's verb shot hook reads only this process-wide quick gate while idle.
            if (!__result || !SpaceProjectileService.HasNativeAuthorizations) return;
            Current.Game?.GetComponent<UniverseManager>()?.Projectiles.NoteNativeShot(__instance);
        }
    }
}
