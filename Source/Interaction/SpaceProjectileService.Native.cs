using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed partial class SpaceProjectileService
    {
        private static readonly FieldInfo NativeOrigin = AccessTools.Field(typeof(Verse.Projectile), "origin");
        private static readonly FieldInfo NativeDestination = AccessTools.Field(typeof(Verse.Projectile), "destination");
        private static readonly FieldInfo NativeTicksToImpact = AccessTools.Field(typeof(Verse.Projectile), "ticksToImpact");
        private static readonly FieldInfo NativeLanded = AccessTools.Field(typeof(Verse.Projectile), "landed");
        private static readonly Dictionary<Type, MethodInfo> NativeImpactMethods = new Dictionary<Type, MethodInfo>();

        private sealed class NativeFireAuthorization
        {
            internal Verb verb;
            internal CompSpaceWeapon weapon;
            internal Map sourceMap;
            internal Vector2 fallbackDirection;
            internal float range;
            internal Vector2 placeholderCenter;
            // The local placeholder cell this grant's OrderAttack drives toward. Only this
            // exact target may bypass the source Verb's own range and sight validation.
            internal IntVec3 protocolCell = IntVec3.Invalid;
            internal float spreadReferenceRange;
            internal float[] degenerateSpreadAngles;
            internal int emissionIndex;
            internal int warmupStartedTick = -1;
            internal int warmupDurationTicks;
            internal int warmupReadyTick = -1;
            internal bool warmupIndicatorActive;
            internal int expiresTick;
            internal float timedFuseDistance = -1f;
            internal SpaceDamageSource damageSource;
            // A consumed source shot (TryCastShot returned true) versus any Launch it registered.
            internal bool shotReported;
            internal bool launched;

            internal bool Valid(int now) => sourceMap != null && !sourceMap.Disposed && now <= expiresTick
                && (weapon == null || weapon.parent?.Spawned == true && weapon.SpaceModeEnabled);

            internal float NextDegenerateSpreadAngle()
            {
                if (degenerateSpreadAngles == null || degenerateSpreadAngles.Length == 0) return 0f;
                return degenerateSpreadAngles[emissionIndex++ % degenerateSpreadAngles.Length];
            }
        }

        private sealed class NativeLaunchRecord
        {
            internal Map sourceMap;
            internal Thing launcher;
            internal Thing equipment;
            internal CompSpaceWeapon weapon;
            internal Vector2 fallbackDirection;
            internal float range;
            internal Vector2 placeholderCenter;
            internal float spreadReferenceRange;
            internal float syntheticSpreadAngle;
            internal bool authorized;
            internal DriveSubject fleetRoot;
            internal float timedFuseDistance = -1f;
            internal SpaceDamageSource damageSource;
        }

        private readonly Dictionary<Verb, NativeFireAuthorization> nativeVerbAuthorizations =
            new Dictionary<Verb, NativeFireAuthorization>();
        private readonly Dictionary<CompSpaceWeapon, NativeFireAuthorization> nativeWeaponAuthorizations =
            new Dictionary<CompSpaceWeapon, NativeFireAuthorization>();
        private readonly Dictionary<CompSpaceWeapon, (float fuse, SpaceDamageSource source)> nativeProgramming =
            new Dictionary<CompSpaceWeapon, (float, SpaceDamageSource)>();
        private readonly Dictionary<Verse.Projectile, NativeLaunchRecord> pendingNativeProjectiles =
            new Dictionary<Verse.Projectile, NativeLaunchRecord>();

        // Harmony's projectile Tick hook reads only this process-wide quick gate while idle.
        // Authoritative records remain in this UniverseManager-owned service.
        private static int nativePendingCount;
        private static int nativeAuthorizationCount;
        private static int nativeWarmupIndicatorCount;
        private static int nativeWarmupIndicatorDeadline = -1;
        internal static bool HasPendingNativeProjectiles => nativePendingCount > 0;
        internal static bool HasNativeAuthorizations => nativeAuthorizationCount > 0;
        internal static bool HasNativeWarmupIndicators
        {
            get
            {
                if (nativeWarmupIndicatorCount <= 0) return false;
                if (Find.TickManager?.TicksGame <= nativeWarmupIndicatorDeadline) return true;
                // A despawned source may never revisit its authorization. Bound that stale
                // edge so the render hot path always returns to its single integer gate.
                nativeWarmupIndicatorCount = 0;
                nativeWarmupIndicatorDeadline = -1;
                return false;
            }
        }

        internal void AuthorizeNativeFire(Verb verb, CompSpaceWeapon weapon, Map sourceMap,
            Vector2 fallbackDirection, float range, Vector2 placeholderCenter,
            float spreadReferenceRange, int durationTicks, float timedFuseDistance = -1f,
            SpaceDamageSource damageSource = default)
        {
            if (verb == null || sourceMap == null) return;
            if (fallbackDirection.sqrMagnitude < 1e-8f) fallbackDirection = Vector2.up;
            fallbackDirection.Normalize();
            var authorization = new NativeFireAuthorization
            {
                verb = verb,
                weapon = weapon,
                sourceMap = sourceMap,
                fallbackDirection = fallbackDirection,
                range = Mathf.Max(1f, range),
                placeholderCenter = placeholderCenter,
                spreadReferenceRange = Mathf.Max(1f, spreadReferenceRange),
                degenerateSpreadAngles = BuildDegenerateSpreadAngles(verb, spreadReferenceRange),
                timedFuseDistance = timedFuseDistance,
                damageSource = damageSource,
                expiresTick = Find.TickManager.TicksGame + Mathf.Max(2, durationTicks)
            };
            if (nativeVerbAuthorizations.TryGetValue(verb, out NativeFireAuthorization previous))
                RemoveNativeAuthorization(previous, clearProgramming: false);
            authorization.protocolCell = new IntVec3(Mathf.FloorToInt(placeholderCenter.x), 0,
                Mathf.FloorToInt(placeholderCenter.y));
            nativeVerbAuthorizations[verb] = authorization;
            nativeAuthorizationCount++;
            if (weapon != null)
            {
                nativeWeaponAuthorizations[weapon] = authorization;
                nativeProgramming[weapon] = (timedFuseDistance, damageSource);
            }
        }

        internal bool TryGetNativeProgramming(CompSpaceWeapon weapon, out float timedFuseDistance,
            out SpaceDamageSource damageSource)
        {
            if (weapon != null && nativeProgramming.TryGetValue(weapon, out var programming))
            {
                timedFuseDistance = programming.fuse;
                damageSource = programming.source;
                return true;
            }
            timedFuseDistance = -1f;
            damageSource = default;
            return false;
        }

        internal void CancelNativeFire(Verb verb, CompSpaceWeapon weapon)
        {
            NativeFireAuthorization authorization = null;
            if (verb != null) nativeVerbAuthorizations.TryGetValue(verb, out authorization);
            if (authorization == null && weapon != null)
                nativeWeaponAuthorizations.TryGetValue(weapon, out authorization);
            if (authorization != null) RemoveNativeAuthorization(authorization);
            else
            {
                if (verb != null) nativeVerbAuthorizations.Remove(verb);
                if (weapon != null)
                {
                    nativeWeaponAuthorizations.Remove(weapon);
                    nativeProgramming.Remove(weapon);
                }
            }
        }

        internal bool NativeCastAuthorized(Verb verb)
        {
            if (verb == null || !nativeVerbAuthorizations.TryGetValue(verb, out NativeFireAuthorization authorization))
                return false;
            if (authorization.Valid(Find.TickManager.TicksGame)) return true;
            RemoveNativeAuthorization(authorization, clearProgramming: false);
            return false;
        }

        internal void SetNativeWarmupDeadline(Verb verb, int warmupTicks)
        {
            if (verb == null || !nativeVerbAuthorizations.TryGetValue(verb,
                out NativeFireAuthorization authorization)) return;
            authorization.warmupStartedTick = Find.TickManager.TicksGame;
            authorization.warmupDurationTicks = Mathf.Max(0, warmupTicks);
            authorization.warmupReadyTick = authorization.warmupStartedTick
                + authorization.warmupDurationTicks;
            if (authorization.warmupDurationTicks > 0 && !authorization.warmupIndicatorActive)
            {
                authorization.warmupIndicatorActive = true;
                nativeWarmupIndicatorCount++;
            }
            nativeWarmupIndicatorDeadline = Mathf.Max(nativeWarmupIndicatorDeadline,
                authorization.warmupReadyTick);
            int burstWindow = Mathf.Max(1, verb.verbProps.burstShotCount)
                * Mathf.Max(1, verb.verbProps.ticksBetweenBurstShots) + 60;
            authorization.expiresTick = Mathf.Max(authorization.expiresTick,
                authorization.warmupReadyTick + burstWindow);
        }

        internal bool TryGetNativeWarmupRemaining(Verb verb, out int remaining)
        {
            remaining = -1;
            if (!NativeCastAuthorized(verb)
                || !nativeVerbAuthorizations.TryGetValue(verb,
                    out NativeFireAuthorization authorization)) return false;
            if (authorization.warmupReadyTick < 0) return true;
            remaining = authorization.warmupReadyTick - Find.TickManager.TicksGame;
            if (remaining <= 0) RetireNativeWarmupIndicator(authorization);
            return true;
        }

        internal bool TryGetNativeWarmupProgress(Verb verb, out int remaining,
            out float progress)
        {
            remaining = -1;
            progress = 0f;
            if (!NativeCastAuthorized(verb)
                || !nativeVerbAuthorizations.TryGetValue(verb,
                    out NativeFireAuthorization authorization)
                || authorization.warmupStartedTick < 0) return false;
            int now = Find.TickManager.TicksGame;
            remaining = Mathf.Max(0, authorization.warmupReadyTick - now);
            if (remaining <= 0) RetireNativeWarmupIndicator(authorization);
            progress = authorization.warmupDurationTicks <= 0 ? 1f : Mathf.Clamp01(
                (now - authorization.warmupStartedTick) / (float)authorization.warmupDurationTicks);
            return true;
        }

        internal bool RefreshNativeFireDirection(Verb verb, float mapAngle)
        {
            if (!NativeCastAuthorized(verb)
                || !nativeVerbAuthorizations.TryGetValue(verb,
                    out NativeFireAuthorization authorization)) return false;
            authorization.fallbackDirection = SpaceTransform.Rotate(Vector2.right, mapAngle).normalized;
            return true;
        }

        internal bool TryGetNativeProtocolCell(Verb verb, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            return verb != null
                && nativeVerbAuthorizations.TryGetValue(verb, out NativeFireAuthorization authorization)
                && authorization.Valid(Find.TickManager.TicksGame)
                && (cell = authorization.protocolCell).IsValid;
        }

        /// <summary>
        /// Keeps a grant alive while a source implementation spends many ticks sweeping its
        /// head or retrying warmup before the cast gate is finally reached.
        /// </summary>
        internal bool ExtendNativeAuthorization(Verb verb)
        {
            if (verb == null || !nativeVerbAuthorizations.TryGetValue(verb,
                out NativeFireAuthorization authorization)) return false;
            int now = Find.TickManager.TicksGame;
            if (!authorization.Valid(now)) return false;
            int burstWindow = Mathf.Max(1, verb.verbProps.burstShotCount)
                * Mathf.Max(1, verb.verbProps.ticksBetweenBurstShots) + 60;
            authorization.expiresTick = Mathf.Max(authorization.expiresTick,
                Mathf.Max(now, authorization.warmupReadyTick) + burstWindow);
            return true;
        }

        internal void CompleteNativeBurst(Verb verb)
        {
            if (verb == null || verb.state == VerbState.Bursting
                || !nativeVerbAuthorizations.TryGetValue(verb, out NativeFireAuthorization authorization))
                return;
            bool unsupported = authorization.shotReported && !authorization.launched;
            RemoveNativeAuthorization(authorization);
            if (authorization.weapon == null) return;
            if (authorization.weapon.parent is not Building_Turret turret) return;
            if (unsupported) AutoSpaceWeaponTurretBridge.NotifyNativeLaunchUnsupported(turret);
            MethodInfo orderAttack = turret.GetType().GetMethod(nameof(Building_TurretGun.OrderAttack),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(LocalTargetInfo) }, null);
            try { orderAttack?.Invoke(turret, new object[] { LocalTargetInfo.Invalid }); }
            catch (TargetInvocationException ex)
            {
                Log.Error($"[DeltaV] Adapted turret could not leave its native firing cycle: {ex.InnerException ?? ex}");
            }
        }

        private static void RetireNativeWarmupIndicator(NativeFireAuthorization authorization)
        {
            if (authorization?.warmupIndicatorActive != true) return;
            authorization.warmupIndicatorActive = false;
            nativeWarmupIndicatorCount = Math.Max(0, nativeWarmupIndicatorCount - 1);
            if (nativeWarmupIndicatorCount == 0) nativeWarmupIndicatorDeadline = -1;
        }

        private void RemoveNativeAuthorization(NativeFireAuthorization authorization,
            bool clearProgramming = true)
        {
            if (authorization == null) return;
            if (authorization.verb != null && nativeVerbAuthorizations.Remove(authorization.verb))
                nativeAuthorizationCount--;
            if (authorization.weapon != null)
            {
                nativeWeaponAuthorizations.Remove(authorization.weapon);
                if (clearProgramming) nativeProgramming.Remove(authorization.weapon);
            }
            RetireNativeWarmupIndicator(authorization);
        }

        /// <summary>
        /// The source Verb consumed a shot inside its authorization. A consumed shot without any
        /// registered Launch means the source produces nothing the universe can capture.
        /// </summary>
        internal void NoteNativeShot(Verb verb)
        {
            if (verb != null && nativeVerbAuthorizations.TryGetValue(verb,
                out NativeFireAuthorization authorization))
                authorization.shotReported = true;
        }

        internal void RegisterNativeLaunch(Verse.Projectile projectile, Thing launcher, Thing equipment)
        {
            if (projectile == null || projectile.Destroyed || projectile.Map == null) return;
            // A derived Launch commonly calls base.Launch, so Harmony sees both Postfixes.
            // One physical entity must consume exactly one emission slot.
            if (pendingNativeProjectiles.ContainsKey(projectile)) return;
            Map map = projectile.Map;
            int now = Find.TickManager.TicksGame;
            NativeFireAuthorization authorization = null;
            CompSpaceWeapon weapon = NativeWeaponSource(launcher) ?? NativeWeaponSource(equipment);
            bool eligible = false;

            if (weapon != null && weapon.parent?.Map == map && weapon.SpaceModeEnabled
                && AutoSpaceWeaponTurretBridge.IsNativeAdapted(weapon.parent.def))
            {
                eligible = true;
                if (nativeWeaponAuthorizations.TryGetValue(weapon, out NativeFireAuthorization candidate)
                    && candidate.Valid(now)) authorization = candidate;
            }
            else if (launcher is Pawn pawn && pawn.Map == map
                && PawnSpaceWeaponBridge.PersonalVerb(pawn) is Verb pawnVerb
                && (equipment == null || equipment == pawnVerb.EquipmentSource)
                && PawnSpaceWeaponBridge.IsSpacePrimaryVerb(pawnVerb))
            {
                eligible = true;
                if (nativeVerbAuthorizations.TryGetValue(pawnVerb, out NativeFireAuthorization candidate)
                    && candidate.Valid(now)) authorization = candidate;
            }

            if (!eligible) return;
            float syntheticSpreadAngle = 0f;
            if (authorization != null)
            {
                authorization.launched = true;
                Vector3 nativeOrigin = (Vector3)NativeOrigin.GetValue(projectile);
                Vector2 origin = new Vector2(nativeOrigin.x, nativeOrigin.z);
                if ((authorization.placeholderCenter - origin).sqrMagnitude < .01f)
                    syntheticSpreadAngle = authorization.NextDegenerateSpreadAngle();
            }
            var record = new NativeLaunchRecord
            {
                sourceMap = map,
                launcher = launcher,
                equipment = equipment,
                weapon = weapon,
                fallbackDirection = authorization?.fallbackDirection ?? Vector2.up,
                range = authorization?.range ?? 1f,
                placeholderCenter = authorization?.placeholderCenter ?? Vector2.zero,
                spreadReferenceRange = authorization?.spreadReferenceRange ?? 1f,
                syntheticSpreadAngle = syntheticSpreadAngle,
                authorized = authorization != null,
                timedFuseDistance = authorization?.timedFuseDistance ?? -1f,
                damageSource = authorization?.damageSource ?? default,
                fleetRoot = universe.Fleets.RootOf(authorization?.damageSource.Attacker ?? default)
            };
            nativePendingCount++;
            pendingNativeProjectiles.Add(projectile, record);
        }

        private static float[] BuildDegenerateSpreadAngles(Verb verb, float referenceRange)
        {
            VerbProperties props = verb?.verbProps;
            if (props == null || props.sprayNumExtraCells <= 0
                && props.sprayWidth <= .0001f && props.sprayArching <= .0001f) return null;
            int count = Mathf.Max(1, props.burstShotCount);
            var result = new float[count];
            float range = Mathf.Max(1f, referenceRange);
            float depth = Mathf.Max(0f, props.sprayThicknessCells) + 2f * Mathf.Max(0f, props.sprayArching);
            for (int i = 0; i < count; i++)
            {
                // Native spray paths are sorted across the tangent before the burst fires.
                // Recreate that monotonic sweep without consuming the global gameplay RNG.
                float across = count == 1 ? 0f : Mathf.Lerp(-1f, 1f, i / (float)(count - 1));
                float lateral = across * Mathf.Max(0f, props.sprayWidth);
                float sequence = Mathf.Repeat((i + 1) * .61803398875f, 1f) - .5f;
                float longitudinal = sequence * depth;
                result[i] = Mathf.Atan2(lateral, Mathf.Max(1f, range + longitudinal));
            }
            return result;
        }

        internal static Vector2 ResolveNativeLaunchDirection(Vector2 centerDirection,
            Vector2 launchOffset, float referenceRange, float syntheticSpreadAngle)
        {
            if (centerDirection.sqrMagnitude < 1e-8f) centerDirection = Vector2.up;
            centerDirection.Normalize();
            Vector2 tangent = new Vector2(-centerDirection.y, centerDirection.x);
            float lateral = Vector2.Dot(launchOffset, tangent);
            float longitudinal = Vector2.Dot(launchOffset, centerDirection);
            float angle = syntheticSpreadAngle + Mathf.Atan2(lateral,
                Mathf.Max(1f, Mathf.Max(1f, referenceRange) + longitudinal));
            Vector2 resolved = SpaceTransform.Rotate(centerDirection, angle);
            return resolved.sqrMagnitude > 1e-8f ? resolved.normalized : centerDirection;
        }

        private static CompSpaceWeapon NativeWeaponSource(Thing thing)
        {
            if (thing is not ThingWithComps comps) return null;
            CompSpaceWeapon weapon = comps.TryGetComp<CompSpaceWeapon>();
            return weapon != null && AutoSpaceWeaponTurretBridge.IsAdapted(thing.def) ? weapon : null;
        }

        /// <summary>Called before the first actual projectile Tick/TickInterval body.</summary>
        internal bool IsPendingNativeProjectile(Verse.Projectile projectile) =>
            projectile != null && pendingNativeProjectiles.ContainsKey(projectile);

        internal bool TryCapturePendingNativeProjectile(Verse.Projectile projectile)
        {
            if (projectile == null || !pendingNativeProjectiles.TryGetValue(projectile,
                    out NativeLaunchRecord record)) return false;
            pendingNativeProjectiles.Remove(projectile);
            nativePendingCount = Math.Max(0, nativePendingCount - 1);
            if (!record.authorized || !TryAdoptNativeProjectile(projectile, record))
                RetireNativeProjectile(projectile);
            return true;
        }

        private bool TryAdoptNativeProjectile(Verse.Projectile projectile, NativeLaunchRecord record)
        {
            if (projectile?.Spawned != true || projectile.Destroyed || projectile.Map != record.sourceMap
                || record.launcher?.Spawned != true || record.launcher.Map != record.sourceMap
                || universe.FrameOf(record.sourceMap) is not SpaceObject source) return false;

            ThingDef proxyDef = DefDatabase<ThingDef>.GetNamedSilentFail("DeltaV_PawnNativeProjectileProxy");
            CompProperties_SpaceProjectile props = proxyDef?.GetCompProperties<CompProperties_SpaceProjectile>();
            float tilesPerTick = projectile.def.projectile?.SpeedTilesPerTick ?? 0f;
            // A round whose Def declares no finite speed still flies and replays its own Impact.
            float speed = AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(projectile.def)
                ?? SpaceWeaponService.ProjectileSpeedOf(proxyDef);
            if (props == null || speed <= .0001f) return false;

            Vector3 origin = (Vector3)NativeOrigin.GetValue(projectile);
            Vector3 destination = (Vector3)NativeDestination.GetValue(projectile);
            // The carrier map's placeholder distance is not a ballistic baseline: a 0.3-cell
            // launch jitter must not become 17 degrees merely because the placeholder is one
            // cell away. Convert displacement around the placeholder center using the source
            // Verb's semantic range, then apply that relative angle to the universe aim ray.
            Vector2 launchOffset = new Vector2(destination.x, destination.z) - record.placeholderCenter;
            Vector2 mapDirection = ResolveNativeLaunchDirection(record.fallbackDirection,
                launchOffset, record.spreadReferenceRange, record.syntheticSpreadAngle);
            if (mapDirection.sqrMagnitude < 1e-8f)
            {
                Vector3 facing = record.launcher.Rotation.FacingCell.ToVector3();
                mapDirection = new Vector2(facing.x, facing.z);
            }
            mapDirection.Normalize();
            Vector2 mapPoint = new Vector2(origin.x, origin.z);
            var muzzleDirection = SpaceTransform.MapPointDirection(source, record.sourceMap, mapPoint);
            Vector3 muzzle = muzzleDirection.Vector;
            Vector2 direction = SpaceTransform.MapDirectionToUniverseTangent(
                source, record.sourceMap, mapPoint, mapDirection);
            if (direction.sqrMagnitude < 1e-8f) return false;

            var pose = new SpacePose(muzzleDirection, Mathf.Atan2(direction.y, direction.x));
            IntVec3 sourceCell = projectile.Position;
            SpaceObject created = universe.CapturePayload(projectile, pose, record.launcher.Faction,
                record.sourceMap, sourceCell);
            if (created == null) return false;

            created.pose.velocity = direction * speed
                + SpaceTransform.VelocityAtUniversePoint(source.pose, muzzle);
            Projectile flight = projectilePool.Count > 0 ? projectilePool.Pop() : new Projectile();
            flight.container = created;
            flight.def = proxyDef;
            flight.props = props;
            flight.building = null;
            flight.nativeProjectile = projectile;
            flight.timeoutTicks = Mathf.Max(1,
                Mathf.CeilToInt(Mathf.Max(1f, record.range) / speed * 60f));
            flight.launcher = record.launcher;
            flight.weapon = record.weapon;
            flight.sourceContainer = source;
            flight.selfFire = record.weapon?.WeaponProps.topTurret == false ? record.damageSource.Attacker : default;
            flight.fleetRoot = record.fleetRoot;
            flight.launchSweepStart = null;
            flight.reflectedByShield = false;
            flight.target = default;
            flight.cannonTrace = null;
            flight.targetSampleTick = -1;
            flight.targetContainerId = 0;
            flight.targetPose = default;
            flight.hardDockingExecutor = null;
            flight.personnelProxy = false;
            flight.hardDockingActive = false;
            flight.adoptedShuttle = false;
            flight.boardingDriver = default;
            flight.boardingReference = null;
            flight.spawnedAtTick = Find.TickManager.TicksGame;
            flight.dead = false;
            flight.globeEntry = null;
            flight.prevPositionDirection = muzzleDirection;
            flight.laser = false;
            flight.cruiseSpeed = speed;
            flight.coldLaunchEndsTick = flight.spawnedAtTick;
            flight.phase = FlightPhase.PoweredFlight;
            flight.motorStartedTick = flight.spawnedAtTick;
            flight.motorDeltaVelocityPerTick = 0f;
            flight.motorThrusting = false;
            flight.rcsTurnSign = 0f;
            // Native guard interception mirrors the map interceptor: one hit spends the
            // source projectile instance's actual damage, including launcher/stat modifiers.
            flight.damageScale = Mathf.Max(0f, projectile.DamageAmount);
            flight.energyFraction = flight.armorPenetrationScale = 1f;
            flight.mass = flight.beamEnergyScale = 1f;
            flight.timedFuseRemaining = record.timedFuseDistance;
            flight.damageSource = record.damageSource;
            projectiles.Add(flight);
            if (AutoSpaceWeaponDefGenerator.HasCustomFlight(projectile.GetType()))
                AutoSpaceWeaponTurretBridge.NotifyNativeCustomFlight(record.weapon, projectile);
            return true;
        }

        private static void RetireNativeProjectile(Verse.Projectile projectile)
        {
            if (projectile == null || projectile.Destroyed) return;
            try { projectile.Destroy(DestroyMode.Vanish); }
            catch (Exception ex) { Log.Error($"[DeltaV] Could not retire an uncaptured native projectile: {ex}"); }
        }

        private bool QueueNativeImpact(Projectile flight, SpaceObject defender, Thing hitThing,
            IntVec3 hitCell, Vector3 hitUniverse, Vector2 localDirection)
        {
            if (flight?.dead != false) return true;
            flight.dead = true;
            flight.body.dead = true;
            int expectedId = flight.containerId;
            SpaceObject original = flight.container;
            int expectedVersion = original?.RepresentationVersion ?? 0;
            int defenderId = defender?.objectId ?? 0;
            int defenderVersion = defender?.RepresentationVersion ?? 0;
            Map targetMap = defender?.map;
            var hitDirection = flight.body.resolvedHitUniverseDirection;
            universe.QueueFrameAction(delegate
            {
                if (!flight.dead || flight.containerId != expectedId) return;
                bool continueFlight = false;
                try
                {
                    SpaceObject currentDefender = universe.ObjectById(defenderId);
                    AbstractProjectile payload = original?.Payload as AbstractProjectile;
                    bool validTarget = original != null
                        && universe.ObjectById(expectedId) == original
                        && original.RepresentationVersion == expectedVersion
                        && defender != null && currentDefender == defender
                        && defender.RepresentationVersion == defenderVersion
                        && defender.map == targetMap
                        && payload != null
                        && payload.Entity == flight.nativeProjectile;
                    if (validTarget && targetMap == null && defender.Payload is AbstractMissile missile
                        && missile.InterceptionBody is Building body && body == hitThing)
                    {
                        var round = flight.nativeProjectile;
                        using var attribution = universe.DamageSources.Enter(flight.damageSource);
                        SpaceCollision.TargetView.Of(defender).ApplyResolvedDamage(body,
                            new DamageInfo(round.def.projectile.damageDef, round.DamageAmount,
                                round.ArmorPenetration, -1f, round.Launcher, null, round.def));
                    }
                    else if (validTarget && targetMap != null && !targetMap.Disposed
                        && hitCell.IsValid && hitCell.InBounds(targetMap))
                    {
                        Thing currentHit = hitThing?.Spawned == true && hitThing.Map == targetMap
                            && hitThing.OccupiedRect().Contains(hitCell) ? hitThing : null;
                        SpaceDamageSource damageSource = flight.damageSource;
                        TransientHandoffResult result = payload.HandoffTransient(thing =>
                            ReplayNativeImpact((Verse.Projectile)thing, targetMap, hitCell,
                                currentHit, localDirection, damageSource, universe));
                        continueFlight = result == TransientHandoffResult.Returned;
                        if (result == TransientHandoffResult.Placed)
                            universe.DamageSources.TrackNative(flight.nativeProjectile, damageSource);
                        if (result == TransientHandoffResult.Rejected)
                            Log.Error($"[DeltaV] Native projectile #{expectedId} could not be handed to its impact map.");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"[DeltaV] Native projectile impact replay failed: {ex}");
                    RetireNativeProjectile(flight.nativeProjectile);
                }

                if (continueFlight && original != null && universe.ObjectById(expectedId) == original
                    && original.RepresentationVersion == expectedVersion)
                {
                    Vector2 velocity = SpaceTransform.TransportTangent(original.pose.velocity,
                        original.pose.position, hitUniverse);
                    Vector2 direction = velocity.sqrMagnitude > 1e-8f
                        ? velocity.normalized : new Vector2(Mathf.Cos(original.pose.angle), Mathf.Sin(original.pose.angle));
                    var safe = OrbitSphere.Move(hitDirection, direction * 0.05f);
                    original.pose.MoveTo(safe);
                    original.pose.velocity = SpaceTransform.TransportTangent(velocity, hitUniverse, safe.Vector);
                    original.pose.angle = Mathf.Atan2(direction.y, direction.x);
                    flight.prevPositionDirection = safe;
                    flight.launchSweepStart = safe;
                    flight.dead = false;
                    flight.body.dead = false;
                    return;
                }

                projectiles.Remove(flight);
                if (original != null && universe.ObjectById(expectedId) == original
                    && original.RepresentationVersion == expectedVersion)
                    universe.UnregisterObject(original);
                RecycleProjectile(flight);
            });
            return true;
        }

        private static TransientHandoffDisposition ReplayNativeImpact(Verse.Projectile projectile,
            Map map, IntVec3 cell, Thing hitThing, Vector2 localDirection,
            SpaceDamageSource damageSource, UniverseManager universe)
        {
            using var attribution = universe.DamageSources.Enter(damageSource);
            if (localDirection.sqrMagnitude < 1e-8f) localDirection = Vector2.up;
            localDirection.Normalize();
            Vector3 destination = cell.ToVector3Shifted();
            Vector3 origin = destination - new Vector3(localDirection.x, 0f, localDirection.y);
            NativeOrigin.SetValue(projectile, origin);
            NativeDestination.SetValue(projectile, destination);
            NativeTicksToImpact.SetValue(projectile, 0);
            NativeLanded.SetValue(projectile, false);
            LocalTargetInfo target = hitThing != null ? new LocalTargetInfo(hitThing) : new LocalTargetInfo(cell);
            projectile.usedTarget = target;
            projectile.intendedTarget = target;
            projectile.Rotation = Rot4.FromAngleFlat(
                Mathf.Atan2(localDirection.x, localDirection.y) * Mathf.Rad2Deg);
            GenSpawn.Spawn(projectile, cell, map, WipeMode.Vanish);
            ApplyNativeFoundationDirectDamage(projectile, map, cell, hitThing);
            ImpactMethod(projectile.GetType()).Invoke(projectile, new object[] { hitThing, false });
            if (projectile.Destroyed) return TransientHandoffDisposition.Consumed;
            return (bool)NativeLanded.GetValue(projectile)
                ? TransientHandoffDisposition.Placed : TransientHandoffDisposition.Return;
        }

        private static void ApplyNativeFoundationDirectDamage(Verse.Projectile projectile,
            Map map, IntVec3 cell, Thing hitThing)
        {
            ProjectileProperties props = projectile?.def?.projectile;
            if (hitThing != null || projectile is not Bullet || props == null
                || projectile is Projectile_Explosive || props.explosionRadius > 0f
                || props.explosionDelay > 0 || !SubstructureOwnership.HasFoundation(map, cell)) return;

            ImpactOutcomePart part = SpaceImpactEffects.Resolve(projectile.def, null)?.defenderEffect;
            SubstructureDamageUtility.TryDamage(map, cell, projectile.DamageAmount,
                part?.substructureBreakThreshold ?? 60f, projectile.Launcher);
        }

        private static MethodInfo ImpactMethod(Type type)
        {
            if (NativeImpactMethods.TryGetValue(type, out MethodInfo method)) return method;
            for (Type current = type; current != null; current = current.BaseType)
            {
                method = current.GetMethod("Impact", BindingFlags.Instance | BindingFlags.NonPublic
                    | BindingFlags.DeclaredOnly, null, new[] { typeof(Thing), typeof(bool) }, null);
                if (method != null) return NativeImpactMethods[type] = method;
            }
            throw new MissingMethodException(type.FullName, "Impact(Thing, bool)");
        }

        private void ResetNativeProjectileFlow()
        {
            nativePendingCount = Math.Max(0, nativePendingCount - pendingNativeProjectiles.Count);
            pendingNativeProjectiles.Clear();
            nativeVerbAuthorizations.Clear();
            nativeWeaponAuthorizations.Clear();
            nativeProgramming.Clear();
            nativeAuthorizationCount = 0;
            nativeWarmupIndicatorCount = 0;
            nativeWarmupIndicatorDeadline = -1;
        }
    }
}
