using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    internal readonly struct ResilientDynamicPatchResult
    {
        internal readonly int applied;
        internal readonly int failed;

        internal ResilientDynamicPatchResult(int applied, int failed)
        {
            this.applied = applied;
            this.failed = failed;
        }
    }

    /// <summary>
    /// Installs patches whose targets include methods declared by arbitrary loaded mods.
    /// A mod compiled for another game version can expose its type and MethodInfo while its
    /// method body still contains unresolvable metadata tokens. Harmony then fails while reading
    /// that one body; isolating every target keeps all unrelated Delta-V hooks operational.
    /// </summary>
    internal static class ResilientDynamicPatchInstaller
    {
        private sealed class PatchSpec
        {
            internal string name;
            internal Func<IEnumerable<MethodBase>> targets;
            internal Type patchType;
            internal string prefix;
            internal string postfix;
            internal string finalizer;
        }

        private static readonly HashSet<string> reportedFailures = new HashSet<string>();

        internal static ResilientDynamicPatchResult Install(Harmony harmony)
        {
            if (harmony == null) throw new ArgumentNullException(nameof(harmony));
            int applied = 0;
            int failed = 0;
            foreach (PatchSpec spec in Specs())
            {
                List<MethodBase> targets;
                HarmonyMethod prefix;
                HarmonyMethod postfix;
                HarmonyMethod finalizer;
                try
                {
                    targets = spec.targets().Where(method => method != null).Distinct().ToList();
                    prefix = Hook(spec.patchType, spec.prefix);
                    postfix = Hook(spec.patchType, spec.postfix);
                    finalizer = Hook(spec.patchType, spec.finalizer);
                }
                catch (Exception ex)
                {
                    failed++;
                    ReportFailure(spec.name, null, ex);
                    continue;
                }

                foreach (MethodBase target in targets)
                {
                    try
                    {
                        harmony.Patch(target, prefix, postfix, null, finalizer);
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        ReportFailure(spec.name, target, ex);
                    }
                }
            }
            return new ResilientDynamicPatchResult(applied, failed);
        }

        private static HarmonyMethod Hook(Type type, string name)
        {
            if (name == null) return null;
            MethodInfo method = AccessTools.Method(type, name);
            if (method == null) throw new MissingMethodException(type.FullName, name);
            return new HarmonyMethod(method);
        }

        private static void ReportFailure(string patch, MethodBase target, Exception exception)
        {
            Exception root = exception;
            while (root.InnerException != null) root = root.InnerException;
            string method = target == null ? "<target enumeration>" :
                $"{target.DeclaringType?.Assembly.GetName().Name}:{target.DeclaringType?.FullName}.{target.Name}";
            string key = patch + "|" + method + "|" + root.GetType().FullName + "|" + root.Message;
            if (!reportedFailures.Add(key)) return;
            Log.Warning($"[DeltaV] Skipped incompatible dynamic Harmony hook {patch} on {method}; " +
                $"other patches will continue. {root.GetType().Name}: {root.Message}");
        }

        private static IEnumerable<PatchSpec> Specs()
        {
            yield return Spec("native projectile launch", typeof(Patch_NativeSpaceProjectile_Launch),
                () => NativeSpaceProjectilePatchTargets.ProjectileMethods(nameof(Projectile.Launch),
                    NativeSpaceProjectilePatchTargets.LaunchParameters), postfix: "Postfix");
            yield return Spec("native projectile tick", typeof(Patch_NativeSpaceProjectile_Tick),
                () => NativeSpaceProjectilePatchTargets.ProjectileMethods("Tick", Type.EmptyTypes),
                prefix: "Prefix", postfix: "Postfix");
            yield return Spec("native projectile interval tick", typeof(Patch_NativeSpaceProjectile_TickInterval),
                () => NativeSpaceProjectilePatchTargets.ProjectileMethods("TickInterval", new[] { typeof(int) }),
                prefix: "Prefix", postfix: "Postfix");
            yield return Spec("native weapon cast gate", typeof(Patch_NativeSpaceWeapon_TryStartCastOn),
                NativeSpaceProjectilePatchTargets.VerbCastMethods, prefix: "Prefix");
            yield return Spec("native weapon shoot-line exemption", typeof(Patch_Verb_ProtocolCellExemption),
                NativeSpaceProjectilePatchTargets.VerbShootLineMethods, prefix: "Prefix");
            yield return Spec("native weapon minimum-range exemption", typeof(Patch_VerbProperties_ProtocolCellMinRange),
                NativeSpaceProjectilePatchTargets.VerbMinRangeMethods, prefix: "Prefix");
            yield return Spec("native weapon shot result", typeof(Patch_NativeSpaceWeapon_ShotResult),
                NativeSpaceProjectilePatchTargets.VerbShotMethods, postfix: "Postfix");

            yield return Spec("adapted turret burst alignment", typeof(Patch_BuildingTurretGun_SpaceWeaponAlignment),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods("BeginBurst", typeof(void)), prefix: "Prefix");
            yield return Spec("adapted turret tick", typeof(Patch_BuildingTurretGun_AutoSpaceTick),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods("Tick", typeof(void)), prefix: "Prefix", postfix: "Postfix");
            yield return Spec("adapted turret selection overlay", typeof(Patch_BuildingTurretGun_AutoSpaceSelectionOverlay),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods(nameof(Building_TurretGun.DrawExtraSelectionOverlays),
                    typeof(void)), prefix: "Prefix", finalizer: "Finalizer");
            yield return Spec("adapted turret target search", typeof(Patch_BuildingTurretGun_AutoSpaceTargetSearch),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods(nameof(Building_TurretGun.TryFindNewTarget),
                    typeof(LocalTargetInfo)), prefix: "Prefix");
            yield return Spec("adapted turret forced target", typeof(Patch_BuildingTurretGun_AutoSpaceForcedTarget),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods(nameof(Building_TurretGun.OrderAttack),
                    typeof(void), typeof(LocalTargetInfo)), prefix: "Prefix");
            yield return Spec("adapted turret force-target capability", typeof(Patch_BuildingTurretGun_AutoSpaceCanForceTarget),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredGetters("CanSetForcedTarget"), postfix: "Postfix");
            yield return Spec("adapted turret force-target visibility", typeof(Patch_BuildingTurretGun_AutoSpaceHideForceTarget),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredGetters("HideForceTargetGizmo"), postfix: "Postfix");
            yield return Spec("adapted turret gizmos", typeof(Patch_BuildingTurretGun_AutoSpaceGizmos),
                () => AutoSpaceWeaponTurretPatchTargets.DeclaredMethods(nameof(Building_TurretGun.GetGizmos),
                    typeof(IEnumerable<Gizmo>)), postfix: "Postfix");
        }

        private static PatchSpec Spec(string name, Type patchType,
            Func<IEnumerable<MethodBase>> targets, string prefix = null, string postfix = null,
            string finalizer = null) => new PatchSpec
        {
            name = name,
            patchType = patchType,
            targets = targets,
            prefix = prefix,
            postfix = postfix,
            finalizer = finalizer
        };
    }
}
