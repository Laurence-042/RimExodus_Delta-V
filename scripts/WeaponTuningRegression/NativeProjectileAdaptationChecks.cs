using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    private sealed class SourceOwnedLaunch : ISpaceWeaponLaunch, ISpaceWeaponOwnsCommit
    {
        internal int launches;
        public bool TryLaunch(SpaceWeaponShot shot) { launches++; return true; }
        public bool OwnsCommit(SpaceWeaponShot shot) => true;
    }

    private sealed class GroundTestTurret : Building_SpaceTurretGun
    {
        public override Verb AttackVerb { get; } = new Verb_SpaceTurretGround();
        public int Warmup => burstWarmupTicksLeft;
        public void SetTarget(LocalTargetInfo target) => forcedTarget = target;
    }

    private sealed class AdaptedTestTurret : Building_TurretGun
    {
        public override Verb AttackVerb { get; } = new Verb_Shoot();
        public void StartTestBurst(Thing target)
        {
            forcedTarget = currentTargetInt = target;
            burstWarmupTicksLeft = 12;
            AttackVerb.state = VerbState.Bursting;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "holdFire")]
    private static extern ref bool HoldFire(Building_TurretGun turret);

    static void RunNativeProjectileAdaptationChecks(string repo)
    {
        CheckTurretManning();
        string nativeService = File.ReadAllText(Path.Combine(repo,
            "Source/Interaction/SpaceProjectileService.Native.cs"));
        string nativePatch = File.ReadAllText(Path.Combine(repo,
            "Source/Harmony/Patch_NativeSpaceProjectile.cs"));
        string collision = File.ReadAllText(Path.Combine(repo,
            "Source/Core/SpaceCollision.cs"));
        string foundationDamage = File.ReadAllText(Path.Combine(repo,
            "Source/Core/SubstructureDamageUtility.cs"));
        string foundationPatch = File.ReadAllText(Path.Combine(repo,
            "Source/Harmony/Patch_SubstructureDamage.cs"));
        string nativeProjectileDefs = File.ReadAllText(Path.Combine(repo,
            "1.6/Defs/SpaceCombat/DeltaV_PawnSpaceflight.xml"));
        string pawnBridge = File.ReadAllText(Path.Combine(repo,
            "Source/Interaction/PawnSpaceWeaponBridge.cs"));
        string turretBridge = File.ReadAllText(Path.Combine(repo,
            "Source/Compatibility/AutoSpaceWeaponTurretBridge.cs"));
        string turretPatch = File.ReadAllText(Path.Combine(repo,
            "Source/Harmony/Patch_SpaceWeaponVanillaTurret.cs"));
        string resilientInstaller = File.ReadAllText(Path.Combine(repo,
            "Source/Harmony/ResilientDynamicPatchInstaller.cs"));
        string damageSource = File.ReadAllText(Path.Combine(repo,
            "Source/Core/SpaceDamageSource.cs"));
        string universeManager = File.ReadAllText(Path.Combine(repo,
            "Source/Core/UniverseManager.cs"));

        Check(resilientInstaller.Contains("foreach (MethodBase target in targets)")
            && resilientInstaller.Contains("harmony.Patch(target, prefix, postfix, null, finalizer)")
            && resilientInstaller.Contains("catch (Exception ex)")
            && resilientInstaller.Contains("other patches will continue")
            && resilientInstaller.Contains("reportedFailures.Add(key)"),
            "third-party Harmony hooks install per method, continue after bad IL and deduplicate compatibility warnings");
        Check(resilientInstaller.Contains("prefix: \"Prefix\", postfix: \"Postfix\"")
            && nativePatch.Contains("EnterNative(__instance)")
            && nativePatch.Contains("FinishNativeTick(__instance, __state)"),
            "placed native rounds keep a balanced attribution scope through custom Tick and TickInterval bodies");
        Check(nativeService.Contains("nativeProgramming")
            && nativeService.Contains("timedFuseDistance = authorization?.timedFuseDistance")
            && nativeService.Contains("flight.timedFuseRemaining = record.timedFuseDistance")
            && nativeService.Contains("TrackNative(flight.nativeProjectile, damageSource)")
            && damageSource.Contains("PlacedNativeDamageSourceRecord")
            && universeManager.Contains("placedNativeDamageSources")
            && universeManager.Contains("LookMode.Deep"),
            "warmup, burst, capture, placed delay and save-load retain fuse programming and firing-ship identity");
        Check(!DynamicPatchClassHasAutomaticAttribute(nativePatch,
                "Patch_NativeSpaceWeapon_ShotResult")
            && !DynamicPatchClassHasAutomaticAttribute(nativePatch,
                "Patch_NativeSpaceProjectile_Launch")
            && !DynamicPatchClassHasAutomaticAttribute(turretPatch,
                "Patch_BuildingTurretGun_AutoSpaceTick")
            && resilientInstaller.Contains("typeof(Patch_NativeSpaceWeapon_ShotResult)")
            && resilientInstaller.Contains("typeof(Patch_NativeSpaceProjectile_Launch)")
            && resilientInstaller.Contains("typeof(Patch_BuildingTurretGun_AutoSpaceTick)"),
            "dynamic third-party scans are excluded from PatchAll and registered with the resilient installer");

        Check(nativeService.Contains("RegisterNativeLaunch")
            && nativeService.Contains("TryCapturePendingNativeProjectile")
            && pawnBridge.Contains("AuthorizeNativeFire")
            && turretBridge.Contains("AuthorizeNativeFire")
            && !nativeService.Contains("CapturePawnProjectile"),
            "personnel weapons and adapted turrets converge on one native launch record and first-tick capture path");
        Check(nativePatch.Contains("HasPendingNativeProjectiles")
            && nativePatch.Contains("ProjectileMethods(\"Tick\"")
            && nativePatch.Contains("ProjectileMethods(\"TickInterval\"")
            && !nativeService.Contains("RegisteredWeapons(")
            && !nativeService.Contains("QueueFrameAction(() => RegisterNativeLaunch"),
            "native capture is event-driven and its idle projectile hook has a constant quick gate without collection scans");
        int tickPatchStart = nativePatch.IndexOf("class Patch_NativeSpaceProjectile_Tick", StringComparison.Ordinal);
        int intervalPatchStart = nativePatch.IndexOf("class Patch_NativeSpaceProjectile_TickInterval", StringComparison.Ordinal);
        int castPatchStart = nativePatch.IndexOf("class Patch_NativeSpaceWeapon_TryStartCastOn", StringComparison.Ordinal);
        string tickPatch = tickPatchStart >= 0 && intervalPatchStart > tickPatchStart
            ? nativePatch.Substring(tickPatchStart, intervalPatchStart - tickPatchStart) : "";
        string intervalPatch = intervalPatchStart >= 0 && castPatchStart > intervalPatchStart
            ? nativePatch.Substring(intervalPatchStart, castPatchStart - intervalPatchStart) : "";
        Check(tickPatch.Contains("IsPendingNativeProjectile")
            && !tickPatch.Contains("TryCapturePendingNativeProjectile")
            && intervalPatch.Contains("TryCapturePendingNativeProjectile")
            && tickPatch.Contains("HarmonyPriority(Priority.First)")
            && intervalPatch.Contains("HarmonyPriority(Priority.First)"),
            "native Tick suppresses local work while TickInterval alone performs the same-DoTick handoff");
        Check(nativeService.Contains("ResolveNativeLaunchDirection")
            && nativeService.Contains("BuildDegenerateSpreadAngles")
            && nativeService.Contains("props.sprayWidth")
            && nativeService.Contains("authorization.placeholderCenter")
            && nativeService.Contains("pendingNativeProjectiles.ContainsKey(projectile)) return")
            && !nativeService.Contains("record.launcher is Pawn"),
            "all launchers resolve center aim and source-range-normalized emission offsets without identity branches");
        MethodInfo resolveDirection = typeof(SpaceProjectileService).GetMethod(
            "ResolveNativeLaunchDirection", BindingFlags.Static | BindingFlags.NonPublic);
        Vector2 jitterDirection = (Vector2)resolveDirection.Invoke(null,
            new object[] { Vector2.right, new Vector2(0f, .3f), 30f, 0f });
        Vector2 sprayDirection = (Vector2)resolveDirection.Invoke(null,
            new object[] { Vector2.right, new Vector2(0f, 5f), 50f, 0f });
        float jitterAngle = Mathf.Atan2(jitterDirection.y, jitterDirection.x) * Mathf.Rad2Deg;
        float sprayAngle = Mathf.Atan2(sprayDirection.y, sprayDirection.x) * Mathf.Rad2Deg;
        Check(Mathf.Abs(jitterAngle - Mathf.Atan2(.3f, 30f) * Mathf.Rad2Deg) < .001f
            && Mathf.Abs(sprayAngle - Mathf.Atan2(5f, 50f) * Mathf.Rad2Deg) < .001f,
            "placeholder size never amplifies launch jitter or spray beyond the source-range angular scale");
        Check(nativePatch.Contains("GenTypes.AllTypes")
            && !nativePatch.Contains("Dead Man") && !nativePatch.Contains("Monolyn")
            && !nativePatch.Contains("联合重工") && !nativePatch.Contains("packageId"),
            "launch and tick interception is structural and contains no representative-mod identity checks");
        int forceTargetPatchStart = turretPatch.IndexOf(
            "class Patch_BuildingTurretGun_AutoSpaceCanForceTarget", StringComparison.Ordinal);
        int hideTargetPatchStart = turretPatch.IndexOf(
            "class Patch_BuildingTurretGun_AutoSpaceHideForceTarget", StringComparison.Ordinal);
        string forceTargetPatch = forceTargetPatchStart >= 0 && hideTargetPatchStart > forceTargetPatchStart
            ? turretPatch.Substring(forceTargetPatchStart, hideTargetPatchStart - forceTargetPatchStart) : "";
        Check(forceTargetPatch.Contains("NativeCastAuthorized(__instance.AttackVerb) == true")
            && forceTargetPatch.Contains("__result ="),
            "authorized native turret targets survive source warmup while unauthorized forced targets remain disabled");
        Check(turretBridge.Contains("TryProtocolCell(turret, verb, shot.launchMapAngle")
            && turretBridge.Contains("EffectiveMinRange(localTarget, turret)")
            && turretBridge.Contains("cellDistance <= verb.EffectiveRange")
            && turretBridge.Contains("if (bandHit.IsValid)")
            && turretBridge.Contains("if (anyHit.IsValid)")
            && turretBridge.Contains("Bearing fidelity always outranks")
            && turretBridge.Contains("CancelNativeFire(verb, weapon)"),
            "protocol cells keep the launch bearing first, prefer the source range band only within one bearing step and never fail on map edges");
        Check(turretPatch.Contains("class Patch_BuildingTurretGun_AutoSpaceTick")
            && turretPatch.Contains("PrepareAuthorizedTick(__instance)")
            && turretPatch.Contains("RestoreAuthorizedTraverse(__instance)")
            && turretPatch.Contains("RefreshNativeFireDirection(__instance.AttackVerb")
            && nativeService.Contains("warmupReadyTick")
            && nativeService.Contains("TryGetNativeWarmupRemaining")
            && nativeService.Contains("authorization.warmupReadyTick + burstWindow"),
            "adapted turret orientation and warmup use authorized Traverse state instead of the protocol cell");
        int castGateStart = nativePatch.IndexOf("class Patch_NativeSpaceWeapon_TryStartCastOn", StringComparison.Ordinal);
        int exemptionStart = nativePatch.IndexOf("class Patch_Verb_ProtocolCellExemption", StringComparison.Ordinal);
        string castGate = castGateStart >= 0 && exemptionStart > castGateStart
            ? nativePatch.Substring(castGateStart, exemptionStart - castGateStart) : "";
        Check(castGate.Contains("RefreshNativeFireDirection(__instance, traverse.CurrentAngle)")
            && castGate.Contains("ExtendNativeAuthorization(__instance)")
            && castGate.Contains("ReauthorizeNativeCast(rebuild, __instance)")
            && turretBridge.Contains("internal static bool ReauthorizeNativeCast(Building_Turret turret, Verb verb)")
            && turretBridge.Contains("verb.state == VerbState.Bursting || weapon.nativeLaunchUnsupported")
            && nativeService.Contains("ExtendNativeAuthorization"),
            "the cast gate renews direction and expiry on site and rebuilds an expired grant from live turret state");
        Check(exemptionStart >= 0
            && nativePatch.Contains("TryGetNativeProtocolCell(__instance, out IntVec3 cell)")
            && nativePatch.Contains("targ.Cell != cell")
            && nativePatch.Contains("new ShootLine(root, cell)")
            && nativeService.Contains("TryGetNativeProtocolCell")
            && nativeService.Contains("authorization.protocolCell = new IntVec3("),
            "only the registered placeholder cell bypasses local range and sight validation at the shoot-line choke point");
        MethodInfo shootLine = typeof(Verb).GetMethod("TryFindShootLineFromTo",
            BindingFlags.Instance | BindingFlags.Public, null,
            new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(ShootLine).MakeByRefType(), typeof(bool) }, null);
        Check(shootLine != null && shootLine.GetParameters()[2].IsOut
            && nativePatch.Contains("VerbShootLineMethods()"),
            "the exemption hook binds the real TryFindShootLineFromTo declaration of the running assembly");
        MethodInfo minRange = typeof(VerbProperties).GetMethod("EffectiveMinRange",
            BindingFlags.Instance | BindingFlags.Public, null,
            new[] { typeof(LocalTargetInfo), typeof(Thing) }, null);
        Check(minRange != null
            && nativePatch.Contains("class Patch_VerbProperties_ProtocolCellMinRange")
            && nativePatch.Contains("TryGetNativeProtocolCell(verb, out IntVec3 cell)")
            && nativePatch.Contains("__result = 0f"),
            "the registered placeholder cell answers zero to every local minimum-range formula call, covering source OrderAttack branches without per-mod checks");
        Check(turretPatch.Contains("typeof(Building_Turret).AllSubclasses()")
            && turretPatch.Contains("method.IsAbstract")
            && turretPatch.Contains("Prefix(Building_Turret __instance)")
            && !turretPatch.Contains("Prefix(Building_TurretGun __instance)"),
            "turret patches cover every Building_Turret implementation with contract-filtered name matches");
        int recoilPatchStart = turretPatch.IndexOf("class Patch_TurretTop_SpaceWeaponRecoil", StringComparison.Ordinal);
        int traversePatchStart = turretPatch.IndexOf("class Patch_TurretTop_SpaceWeaponTraverse", StringComparison.Ordinal);
        string recoilPatch = recoilPatchStart >= 0 && traversePatchStart > recoilPatchStart
            ? turretPatch.Substring(recoilPatchStart, traversePatchStart - recoilPatchStart) : "";
        Check(recoilPatch.Contains("if (___parentTurret is not Building_TurretGun) return true;")
            && recoilPatch.Contains("SpaceTurretTopRenderer.Draw(___parentTurret, source, drawLoc, recoilDrawOffset, recoilAngleOffset)")
            && turretBridge.Contains("internal static TurretTop SourceTurretTop(Building_Turret turret)")
            && turretBridge.Contains("\"top\"")
            && turretBridge.Contains("SourceTurretTop(Turret)?.CurRotation"),
            "render replacement only covers turrets whose orientation Delta-V owns; other sources keep their live top angle for focused draw and shells");
        string heatVisuals = File.ReadAllText(Path.Combine(repo,
            "Source/Rendering/WeaponHeatVisuals.cs"));
        string motionVisuals = File.ReadAllText(Path.Combine(repo,
            "Source/Interaction/SpaceProjectileService.MotionVisuals.cs"));
        Check(heatVisuals.Contains(
                "internal static void EmitCoolingSmoke(Building_Turret turret, float shellTopAngle,")
            && heatVisuals.Contains("bool cannon)")
            && heatVisuals.Contains("ShouldSpawnMotesAt")
            && turretBridge.Contains("IsHashIntervalTick(15)")
            && turretBridge.Contains("NativeCooldownTicksLeft(turret) <= 0")
            && turretBridge.Contains("EmitGunCoolingSmoke(weaponComp)")
            && turretBridge.Contains("if (turret is Building_TurretGun gun) return BurstCooldown(gun);")
            && turretBridge.Contains("\"burstCooldownTicksLeft\"")
            && !turretBridge.Contains("weaponComp?.CooldownTicksLeft")
            && motionVisuals.Contains("weapon.parent is not Building_Turret turret")
            && motionVisuals.Contains("SpaceTurretTopRenderer.SourceFor(turret)?.ShellTopAngle"),
            "adapted turrets vent heavy-cannon cooling smoke through the shared ship-bound particle stream gated by the turret's own countdown");
        Check(turretPatch.Contains("class Patch_BuildingTurretGun_AutoSpaceSelectionOverlay")
            && turretPatch.Contains("nameof(Building_TurretGun.DrawExtraSelectionOverlays)")
            && turretPatch.Contains("HideProtocolTargetForSelectionOverlay(__instance)")
            && turretPatch.Contains("RestoreProtocolTargetAfterSelectionOverlay(")
            && turretPatch.Contains("public static Exception Finalizer")
            && turretBridge.Contains("ForcedTarget(gun) = LocalTargetInfo.Invalid")
            && turretBridge.Contains("CurrentTarget(gun) = LocalTargetInfo.Invalid")
            && turretBridge.Contains("BurstWarmup(gun) = 0")
            && turretBridge.Contains("ForcedTarget(gun) = state.forcedTarget")
            && turretBridge.Contains("CurrentTarget(gun) = state.currentTarget")
            && turretBridge.Contains("BurstWarmup(gun) = state.warmupTicks"),
            "protocol targets are hidden only for source selection overlays and restored even when drawing throws");
        Check(nativeService.Contains("warmupStartedTick")
            && nativeService.Contains("warmupDurationTicks")
            && nativeService.Contains("TryGetNativeWarmupProgress")
            && nativeService.Contains("authorization.warmupReadyTick - now")
            && nativeService.Contains("HasNativeWarmupIndicators")
            && nativeService.Contains("if (nativeWarmupIndicatorCount <= 0) return false")
            && turretPatch.Contains("if (!SpaceProjectileService.HasNativeWarmupIndicators) return")
            && turretPatch.Contains("DrawNativeWarmupIndicator(gun)")
            && !turretPatch.Contains("DrawNativeWarmupIndicator(__instance, __state)")
            && turretBridge.Contains("SpaceWeaponGeometry.MuzzleMapPointAtAngle(weapon, traverse.CurrentAngle)")
            && turretBridge.Contains("SpaceTransform.Rotate(Vector2.right, traverse.CurrentAngle)")
            && turretBridge.Contains("Find.TickManager.TicksGame % period")
            && turretBridge.Contains("warmupIndicatorGlow, .32f")
            && turretBridge.Contains("warmupIndicatorCore, .10f")
            && !turretBridge.Contains("Time.time")
            && !turretBridge.Contains("state.currentTarget.Cell"),
            "visible native turret warmup has an idle integer gate and uses game-tick progress plus the authoritative muzzle and Traverse ray");
        Check(nativeService.Contains("TransientHandoffResult.Returned")
            && nativeService.Contains("TransientHandoffDisposition.Placed")
            && nativeService.Contains("TransientHandoffDisposition.Return"),
            "native impact distinguishes terminal destruction, placed delayed effects and surviving penetration");
        Check(!collision.Contains("body.onStructureImpact != null || ray.kind")
            && collision.Contains("SpaceImpactEffects.HitTest(body.projectileDef, ray.kind")
            && collision.Contains("rejected.foundations"),
            "native structure callbacks share building and deck hit tests; a missed deck remains a pass-through contact");
        Check(nativeService.Contains("ApplyNativeFoundationDirectDamage")
            && nativeService.Contains("projectile is not Bullet")
            && nativeService.Contains("projectile is Projectile_Explosive")
            && nativeService.Contains("props.explosionRadius > 0f")
            && foundationDamage.Contains("internal static bool TryDamage"),
            "ordinary native bullets add one stateless deck damage roll while standard explosives defer to their real explosion");
        Check(foundationPatch.Contains("private static void Postfix(Explosion explosion, IntVec3 c)")
            && foundationPatch.Contains("DamageWorker_SpaceHighExplosive")
            && foundationPatch.Contains("explosion.GetDamageAmountAt(c)")
            && !foundationPatch.Contains("Dictionary<") && !foundationPatch.Contains("Scribe_"),
            "standard immediate and delayed explosions damage exposed decks without persistent hit proxies or duplicate Delta-V HE rolls");
        Check(nativeService.Contains("flight.damageScale = Mathf.Max(0f, projectile.DamageAmount)")
            && nativeProjectileDefs.Contains("<kind>ShieldDrain</kind><damage>1</damage><incidenceMinFactor>1</incidenceMinFactor>")
            && !nativeService.Contains("record.weapon != null ? projectile.DamageAmount")
            && !nativeService.Contains("record.launcher is Pawn"),
            "all captured native rounds spend their actual instance damage on guard shields without launcher identity branches");

        var sourceOwned = new SourceOwnedLaunch();
        var weapon = new CompSpaceWeapon
        {
            parent = new ThingWithComps(),
            props = new CompProperties_SpaceWeapon()
        };
        var shot = new SpaceWeaponShot(null, weapon, null, default);
        typeof(SpaceWeaponShot).GetField("emitter", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(shot, sourceOwned);
        bool launched = (bool)typeof(SpaceWeaponShot)
            .GetMethod("LaunchPrepared", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(shot, null);
        Check(launched && sourceOwned.launches == 1,
            "a native emitter can own its source transaction without invoking the synthetic Delta-V commit");

        string weaponModel = File.ReadAllText(Path.Combine(repo,
            "Source/Interaction/SpaceWeaponModel.cs"));
        Check(nativePatch.Contains("class Patch_NativeSpaceWeapon_ShotResult")
            && nativePatch.Contains("\"TryCastShot\"")
            && nativePatch.Contains("if (!__result || !SpaceProjectileService.HasNativeAuthorizations) return;")
            && nativePatch.Contains("NoteNativeShot(__instance)")
            && nativeService.Contains("authorization.shotReported && !authorization.launched")
            && nativeService.Contains("authorization.launched = true")
            && nativeService.Contains("AutoSpaceWeaponTurretBridge.NotifyNativeLaunchUnsupported(turret)")
            && nativeService.Contains("NotifyNativeCustomFlight(record.weapon, projectile)")
            && turretBridge.Contains("&& !shot.weapon.nativeLaunchUnsupported"),
            "a consumed source shot that registers no Launch is detected from the shot result alone and stops space fire for that turret");
        Type shotPatch = typeof(SpaceProjectileService).Assembly.GetType("DeltaV.Patch_NativeSpaceWeapon_ShotResult");
        var shotTargets = (shotPatch?.GetMethod("TargetMethods", BindingFlags.Static | BindingFlags.NonPublic)
            ?.Invoke(null, null) as System.Collections.IEnumerable)?.Cast<MethodBase>().ToList();
        Check(shotTargets?.Any(method => method.DeclaringType == typeof(Verb_LaunchProjectile)
                && method.Name == "TryCastShot") == true
            && shotTargets.All(method => !method.IsAbstract && typeof(Verb).IsAssignableFrom(method.DeclaringType)),
            "the shot result hook targets the real TryCastShot overrides of the production assembly");
        Check(turretPatch.Contains("class Patch_VerbUtility_AutoSpaceOverheadFire")
            && turretPatch.Contains("nameof(VerbUtility.ProjectileFliesOverhead)")
            && turretPatch.Contains("AutoSpaceWeaponTurretBridge.SpaceMode(turret)")
            && typeof(VerbUtility).GetMethod("ProjectileFliesOverhead",
                BindingFlags.Static | BindingFlags.Public) is MethodInfo overhead
            && overhead.GetParameters()[0].ParameterType == typeof(Verb),
            "space mode replaces the source's local overhead roof rule on the real VerbUtility extension");
        Check(weaponModel.Contains("weapon.NativeProjectileSpeed ??")
            && turretBridge.Contains("verb is Verb_LaunchProjectile launch")
            && turretBridge.Contains("launch.Projectile : verb?.verbProps?.defaultProjectile")
            && Math.Abs(AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(new ThingDef
                { projectile = new ProjectileProperties { speed = 70f } }).Value - 42f) < 1e-4f
            && Math.Abs(AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(new ThingDef
                { projectile = new ProjectileProperties { speed = 41f } }).Value - 24.6f) < 1e-4f
            && AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(new ThingDef
                { projectile = new ProjectileProperties { speed = 0f } }) == null
            && AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(null) == null,
            "adapted turrets lead with the round their source Verb will launch at its real tiles-per-tick speed");
        MethodInfo baseSpeed = typeof(CompSpaceWeapon).Assembly.GetType("DeltaV.SpaceWeaponBallistics")
            ?.GetMethod("BaseSpeed", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo adaptedFlag = typeof(CompSpaceWeapon).GetField("nativeAdapted",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var adapted = new CompSpaceWeapon { parent = new Building_TurretGun(), props = new CompProperties_SpaceWeapon() };
        var ordinary = new CompSpaceWeapon { parent = new Building_TurretGun(), props = new CompProperties_SpaceWeapon() };
        adaptedFlag?.SetValue(adapted, true);
        Check(baseSpeed != null && adaptedFlag != null
            && (float)baseSpeed.Invoke(null, new object[] { adapted, null, 60f }) == 60f
            && (float)baseSpeed.Invoke(null, new object[] { ordinary, null, 48f }) == 48f
            && !ordinary.nativeLaunchUnsupported,
            "a native source with no resolvable round and an ordinary weapon both keep their proxy speed");
        foreach (string language in new[] { "ChineseSimplified", "English" })
        {
            string keyed = File.ReadAllText(Path.Combine(repo, $"1.6/Languages/{language}/Keyed/DeltaV.xml"));
            Check(keyed.Contains("<DeltaV_AutoWeaponWarningCustomFlight>")
                && keyed.Contains("<DeltaV_AutoWeaponWarningRuntimeProjectile>")
                && keyed.Contains("<DeltaV_AutoWeaponWarningNonKineticDamage>")
                && keyed.Contains("<DeltaV_AutoWeaponNoCapturableProjectile>")
                && keyed.Contains("<DeltaV_AutoWeaponLaunchUnsupported>"),
                language + " translations name every adaptation warning and the uncapturable-shot notice");
        }

        Check(AutoSpaceWeaponPolicy.Enabled(AutoSpaceWeaponModPolicy.Recommended,
                AutoSpaceWeaponOverride.Inherit, true,
                AutoSpaceWeaponWarning.CustomVerb | AutoSpaceWeaponWarning.ExplosiveProjectile, false)
            && !AutoSpaceWeaponPolicy.Enabled(AutoSpaceWeaponModPolicy.Recommended,
                AutoSpaceWeaponOverride.Inherit, true, AutoSpaceWeaponWarning.CustomFlight, false),
            "recommended policy accepts replayable custom verbs and impacts but rejects unpreserved custom flight ticks");
    }

    private static void CheckTurretManning()
    {
        var canFire = typeof(CompSpaceWeapon).Assembly.GetType("DeltaV.SpaceWeaponManning", true)
            .GetMethod("CanFire", BindingFlags.Static | BindingFlags.NonPublic)
            .CreateDelegate<Func<CompMannable, bool>>();
        Game previous = Current.Game;
        try
        {
            Current.Game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            Current.Game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
            Current.Game.components = new List<GameComponent>();
            typeof(Game).GetField("maps", PrivateInstance).SetValue(Current.Game,
                new List<Map> { (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map)) });
            var gunner = new Pawn();
            gunner.mindState = new Verse.AI.Pawn_MindState(gunner);
            SetSpawned(gunner, true);

            var mortar = new AdaptedTestTurret();
            var shipGun = new GroundTestTurret();
            foreach (Building_TurretGun turret in new Building_TurretGun[] { mortar, shipGun })
            {
                turret.def = new ThingDef { thingClass = turret.GetType(), comps = new() {
                    new CompProperties_Mannable(), new CompProperties_SpaceWeapon {
                        groundModeAvailable = true, defaultEngagementMode = SpaceWeaponEngagementMode.Ground
                    }
                } };
                if (turret == shipGun)
                {
                    turret.def.comps.Add(new CompProperties_SpaceShuttle());
                    turret.def.comps.Add(new CompProperties_SpaceWeaponTraverse());
                    turret.def.comps.Add(new CompProperties_Power { compClass = typeof(CompPowerTrader) });
                }
                turret.InitializeComps();
            }
            mortar.def.modExtensions = new() { new DefModExtension_AutoSpaceWeaponResolved {
                mode = AutoSpaceWeaponMode.NativeProjectile } };
            var station = mortar.GetComp<CompMannable>();
            station.ManForATick(gunner);
            Check(canFire(station), "manned adapted ground mortar needs no ship to advance vanilla warmup");
            typeof(TickManager).GetField("ticksGameInt", PrivateInstance).SetValue(Find.TickManager, 2);
            Check(!canFire(station), "adapted ground mortar stops when vanilla manning expires");

            station = shipGun.GetComp<CompMannable>();
            var weapon = shipGun.GetComp<CompSpaceWeapon>();
            Check(!canFire(station), "unmanned ground ship turret without auto-aim waits for a gunner");
            weapon.WeaponProps.intrinsicAimSkill = 10;
            Check(canFire(station) && station.ManningPawn == null,
                "effective ground auto-aim passes the ship turret tick without inventing a gunner");
            weapon.engagementMode = SpaceWeaponEngagementMode.Space;
            Check(!canFire(station), "space mode cannot use ground auto-aim to bypass the vanilla manning check");
            mortar.GetComp<CompSpaceWeapon>().WeaponProps.intrinsicAimSkill = 10;
            Check(!canFire(mortar.GetComp<CompMannable>()), "auto-aim cannot bypass manning on an adapted turret");

            CheckGroundModeFiring(shipGun);
            CheckNativeModeChange(mortar, shipGun);
        }
        finally { Current.Game = previous; }
    }

    private static void CheckGroundModeFiring(GroundTestTurret turret)
    {
        Map map = Find.Maps[0];
        map.components = new List<MapComponent>();
        map.info = new MapInfo { Size = new IntVec3(48, 1, 12) };
        map.cellIndices = new CellIndices(map);
        map.events = new MapEvents(map);
        map.attackTargetsCache = new Verse.AI.AttackTargetsCache(map);
        map.edificeGrid = new EdificeGrid(map);
        map.thingGrid = new ThingGrid(map);
        map.coverGrid = new CoverGrid(map);
        map.gasGrid = new GasGrid(map);
        map.fogGrid = new FogGrid(map);
        map.weatherManager = new WeatherManager(map) { curWeather = new WeatherDef() };
        var player = (Faction)RuntimeHelpers.GetUninitializedObject(typeof(Faction));
        player.def = new FactionDef { isPlayer = true };
        Current.Game.InitData = new GameInitData { playerFaction = player };
        typeof(Thing).GetField("factionInt", PrivateInstance).SetValue(turret, player);
        turret.Position = new IntVec3(4, 0, 5);
        SetSpawned(turret, true);
        turret.def.building = new BuildingProperties { playTargetAcquiredSound = false,
            turretBurstWarmupTime = new FloatRange(1f) };
        turret.gun = new ThingWithComps { def = new ThingDef() };
        StatDefOf.RangedWeapon_RangeMultiplier ??= new StatDef { defaultBaseValue = 1f };
        var verb = turret.AttackVerb;
        verb.caster = turret;
        verb.verbTracker = new VerbTracker(new CompEquippable { parent = (ThingWithComps)turret.gun });
        verb.verbProps = new VerbProperties { range = 37f, minRange = 17f,
            defaultProjectile = new ThingDef { projectile = new ProjectileProperties { damageDef = new DamageDef() } } };
        var weapon = turret.GetComp<CompSpaceWeapon>();
        weapon.engagementMode = SpaceWeaponEngagementMode.Ground;
        var power = turret.GetComp<CompPowerTrader>();
        Check(!verb.Available(), "an unpowered ground turret cannot fire");
        typeof(CompPowerTrader).GetField("powerOnInt", PrivateInstance).SetValue(power, true);
        var ship = weapon.OwnerShip;
        ship.Combat.fireControlMode = ShipFireControlMode.Disabled;
        ship.Combat.SetWeaponGroupMask(weapon.salvoSet, 0);
        ship.Combat.weaponsArmed = true;
        Check(ship.IsValid && weapon.Armed && !weapon.GroupActive && verb.Available(),
            "ship hold fire and disabled groups leave the ground Verb available");
        ship.Combat.weaponsArmed = false;
        Check(!weapon.Armed && verb.Available(), "disarming the ship leaves the ground Verb available");
        weapon.WeaponProps.shotEnergy = 1f;
        Check(!verb.Available(), "a ground weapon still needs its per-shot energy");
        weapon.WeaponProps.shotEnergy = 0f;
        Check(Patch_TurretTop_SpaceWeaponTraverse.Prefix(turret)
            && Patch_BuildingTurretGun_SpaceWeaponAlignment.Prefix(turret),
            "vanilla ground rotation and burst start bypass space angle controls");

        var hostile = new Faction { def = new FactionDef() };
        typeof(Faction).GetField("relations", PrivateInstance).SetValue(player,
            new List<FactionRelation> { new FactionRelation(hostile, FactionRelationKind.Hostile) });
        var enemy = new Building_TurretGun { def = new ThingDef { building = new BuildingProperties() },
            Position = new IntVec3(32, 0, 5) };
        typeof(Thing).GetField("factionInt", PrivateInstance).SetValue(enemy, hostile);
        SetSpawned(enemy, true);
        var targets = (Dictionary<Faction, HashSet<Verse.AI.IAttackTarget>>)typeof(Verse.AI.AttackTargetsCache)
            .GetField("targetsHostileToFaction", PrivateInstance).GetValue(map.attackTargetsCache);
        targets.Add(player, new() { enemy });
        turret.TryStartShootSomething(false);
        Check(turret.CurrentTarget.Thing == enemy && turret.Warmup > 0,
            "vanilla search acquires the hostile 28 cells away and starts warmup during ship hold fire");
        HoldFire(turret) = true;
        turret.TryStartShootSomething(false);
        Check(!turret.CurrentTarget.IsValid && turret.Warmup == 0,
            "the turret's own hold-fire order clears its aim and warmup");
        HoldFire(turret) = false;
        turret.SetTarget(enemy);
        turret.TryStartShootSomething(false);
        turret.Top.CurRotation = 35f;
        JobDefOf.ManTurret ??= new JobDef();
        var stationJob = new Verse.AI.Job { def = JobDefOf.ManTurret, targetA = turret };
        var battleStation = typeof(CompSpaceWeapon).Assembly.GetType("DeltaV.SpaceWeaponManning")
            .GetMethod("BattleStationFor", BindingFlags.NonPublic | BindingFlags.Static)
            .CreateDelegate<Func<Verse.AI.Job, CompSpaceWeapon>>();
        Check(battleStation(stationJob) == null, "ship disarm and reassignment skip a ground manning job");
        weapon.cooldownUntilTick = Find.TickManager.TicksGame + 15;
        Check(!verb.Available(), "ground fire observes the remaining hardware cooldown");
        var setMode = typeof(CompSpaceWeapon).GetMethod("SetEngagementMode", PrivateInstance);
        setMode.Invoke(weapon, new object[] { SpaceWeaponEngagementMode.Space });
        Check(battleStation(stationJob) == weapon && !Patch_TurretTop_SpaceWeaponTraverse.Prefix(turret)
            && Near(turret.GetComp<CompSpaceWeaponTraverse>().CurrentAngle, 55f * Mathf.Deg2Rad),
            "space takes over the live barrel heading and the existing manning job");
        Check(!turret.ForcedTarget.IsValid && !turret.CurrentTarget.IsValid && !verb.Available()
            && turret.Warmup == 0 && weapon.CooldownTicksLeft == 15,
            "entering space cancels ground targets and warmup and retains the remaining interval");
        setMode.Invoke(weapon, new object[] { SpaceWeaponEngagementMode.Ground });
        Check(weapon.CooldownTicksLeft == 15 && !turret.ForcedTarget.IsValid
            && !turret.CurrentTarget.IsValid && !verb.Available(),
            "returning to ground does not restore an old target or reset the cooldown");
        map.fogGrid.Dispose();
    }

    private static void CheckNativeModeChange(AdaptedTestTurret mortar, Thing target)
    {
        SetSpawned(mortar, true);
        mortar.def.building = new BuildingProperties { turretBurstCooldownTime = 2f };
        mortar.gun = new ThingWithComps();
        var weapon = mortar.GetComp<CompSpaceWeapon>();
        weapon.engagementMode = SpaceWeaponEngagementMode.Space;
        Verb verb = mortar.AttackVerb;
        verb.verbProps = new VerbProperties();
        Action burstComplete = () => { };
        verb.castCompleteCallback = burstComplete;
        mortar.StartTestBurst(target);
        var universe = new UniverseManager(Current.Game);
        Current.Game.components.Add(universe);
        var projectiles = universe.Projectiles;
        typeof(SpaceProjectileService).GetMethod("AuthorizeNativeFire", PrivateInstance).Invoke(projectiles,
            new object[] { verb, weapon, mortar.Map, Vector2.right, 100f, Vector2.one, 30f, 120, -1f, default(SpaceDamageSource) });
        var programming = typeof(SpaceProjectileService).GetMethod("TryGetNativeProgramming", PrivateInstance);
        object[] query = { weapon, 0f, default(SpaceDamageSource) };
        Check((bool)programming.Invoke(projectiles, query), "the source turret owns an active space firing order");
        typeof(CompSpaceWeapon).GetMethod("SetEngagementMode", PrivateInstance)
            .Invoke(weapon, new object[] { SpaceWeaponEngagementMode.Ground });
        Check(!(bool)programming.Invoke(projectiles, query) && !mortar.CurrentTarget.IsValid
            && !mortar.ForcedTarget.IsValid && verb.state == VerbState.Idle
            && verb.castCompleteCallback == burstComplete,
            "switching a native burst to ground removes space programming and protocol targets and preserves its cooldown callback");
    }

    private static bool DynamicPatchClassHasAutomaticAttribute(string source, string className)
    {
        int classAt = source.IndexOf("class " + className, StringComparison.Ordinal);
        if (classAt < 0) return false;
        int previousClass = source.LastIndexOf("class ", classAt - 1, StringComparison.Ordinal);
        int attribute = source.LastIndexOf("[HarmonyPatch]", classAt, StringComparison.Ordinal);
        return attribute > previousClass;
    }
}
