using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>每船战术目标的唯一所有者；输入、机动和弹体只消费其身份与意图。</summary>
    internal sealed partial class ShipFireControl
    {
        private readonly UniverseManager universe;
        private readonly DriveSubject ownerId;
        private CombatTarget target;
        private bool targetObserved;
        private readonly Dictionary<long, PdLock> pointDefense = new Dictionary<long, PdLock>();
        private readonly Dictionary<long, CombatTarget> automaticTargets = new Dictionary<long, CombatTarget>();
        private readonly Dictionary<long, int> automaticRetryAt = new Dictionary<long, int>();
        private readonly HashSet<long> interceptedThisTick = new();
        internal void BeginCombatTick()
        {
            interceptedThisTick.Clear();
            pdReservedDamage.Clear();
        }
        private int nextAutomaticAssignmentTick;
        private readonly Dictionary<long, (DriveSubject target, float rate)> observedLocks = new();
        private readonly HashSet<long> renewedLocks = new();
        private readonly List<ShipBase> centerCandidates = new List<ShipBase>();
        private CompSpaceWeapon primaryGun;
        private float primaryRate;
        private CompSpaceWeapon manualGun;
        internal bool CanBombAt(CompSpaceWeapon weapon, SpacePose source, CombatTarget handle, float seconds)
        {
            var ship = weapon.OwnerShip;
            var own = weapon.Container;
            if (!TryResolveAutomatic(ship, own, handle, out var victim)) return false;
            var facts = Facts(ship, own);
            var context = facts.Context(victim.Ship, weapon);
            if (!TargetAllowed(ship, victim.Ship, context)) return false;
            fireRuleState.TryGetValue((weapon.Identity, victim.Ship.Identity), out var previous);
            var rule = Strategy(ship).Fire(context, previous);
            if (rule.fireAction == CombatFireAction.Hold) return false;
            var live = SpaceWeaponService.AimInfo(weapon, own);
            var muzzle = SpaceCollision.TargetView.Of(own).AtPose(source).BackendToDirection(live.MuzzleMap);
            var info = new WeaponAimInfo(muzzle, live.MuzzleMap, live.Projectile, live.Speed, live.MinRange, live.Range);
            var future = BomberAttackTraffic.Predict(universe, victim.Container, seconds);
            bool Reachable(Thing part)
            {
                var actual = part == null ? victim.Pose : AtExternalPart(victim.Ship, victim.Container, part).Pose;
                var local = SpaceTransform.UniverseToShipLocal(victim.Container.pose, actual.direction);
                var point = SpaceTransform.RigidPointPose(future, local, victim.Ship.FrameAngle);
                if (!SpaceWeaponBallistics.TryAim(info, source, point, out var lead)) return false;
                var direction = OrbitSphere.Offset(muzzle, lead);
                if (direction.magnitude < info.MinRange || direction.magnitude > info.Range) return false;
                if (weapon.CoverageError(Mathf.Atan2(direction.y, direction.x) - source.angle) > .05f) return false;
                return ShipFireSafety.ClearAutomaticAllies(universe, ship, muzzle, lead,
                    frame => frame == own ? source : BomberAttackTraffic.Predict(universe, frame, seconds),
                    passesFleet: weapon.WeaponProps.topTurret);
            }
            return new ExternalTargets(victim.Ship).TrySelect(rule.part, Reachable);
        }
        private (int geometry, int config, int groups) manualGunVersion = (-1, -1, -1);

        internal CompSpaceWeapon ManualLaneGun(ShipBase ship)
        {
            var version = (ship.StructuralState.GeometryRevision, configurationVersion,
                ship.Combat.weaponGroupsMain | (ship.Combat.weaponGroupsSecondary << 6));
            if (version == manualGunVersion && (manualGun == null || manualGun.Armed && manualGun.GroupActive))
                return manualGun;
            manualGunVersion = version;
            manualGun = ship.Weapons.Where(w => w.Armed && w.GroupActive && w.SpaceModeEnabled
                && w.aimMode == SpaceWeaponAimMode.Volley).OrderBy(w => w.salvoSet != SpaceWeaponSalvoSet.Main)
                .ThenBy(w => w.Identity).FirstOrDefault();
            return manualGun;
        }
        internal CompSpaceWeapon PrimaryGunFor(DriveSubject victim) =>
            primaryGun != null && LockFor(primaryGun.Identity) == victim ? primaryGun : null;

        internal DriveSubject LockFor(long gun) => observedLocks.TryGetValue(gun, out var entry) ? entry.target : default;

        private void SetObservedLock(long gun, DriveSubject victim, float rate)
        {
            observedLocks.TryGetValue(gun, out var old);
            if (old.target == victim && old.rate == rate) return;
            if (old.target == victim)
                universe.FleetPlanner.ChangeLock(victim, rate - old.rate);
            else
            {
                universe.FleetPlanner.ChangeLock(old.target, -old.rate);
                universe.FleetPlanner.ChangeLock(victim, rate);
            }
            if (victim.key > 0) observedLocks[gun] = (victim, rate);
            else observedLocks.Remove(gun);
        }

        internal bool TryGetAutomaticAim(CompSpaceWeapon gun, out CombatTarget handle) => automaticTargets.TryGetValue(gun.Identity, out handle);

        private void ClearLocks()
        {
            foreach (var entry in observedLocks.Values) universe.FleetPlanner.ChangeLock(entry.target, -entry.rate);
            primaryGun = manualGun = null;
            manualGunVersion = (-1, -1, -1);
            observedLocks.Clear();
            automaticTargets.Clear();
        }
        private CombatStrategy assignmentStrategy;
        private bool assignmentSuppressSystems;
        private readonly List<long> staleWeapons = new List<long>();
        private readonly HashSet<long> validPointDefenseWeapons = new HashSet<long>();
        private int pointDefensePrunedVersion = -1;
        private readonly List<SpaceObject> interceptionCandidates = new List<SpaceObject>();
        private readonly Dictionary<int, float> pdReservedDamage = new Dictionary<int, float>();
        private struct PdLock { internal CombatTarget target; internal int retargetAt; }
        private bool fleetFocus;
        internal CombatTarget Target => target;
        internal void AdoptFleetTarget(CombatTarget coordinatedTarget)
        {
            bool focus = coordinatedTarget.Kind == CombatTargetKind.Ship;
            if (fleetFocus == focus && target == coordinatedTarget) return;
            fleetFocus = focus;
            target = coordinatedTarget;
            targetObserved = coordinatedTarget.HasLock;
            ClearLocks();
            automaticRetryAt.Clear();
            nextAutomaticAssignmentTick = 0;
        }
        internal ShipFireControl(UniverseManager universe, DriveSubject ownerId)
        { this.universe = universe; this.ownerId = ownerId; }

        /// <summary>自主执行器选定的目标：不进入主舰火力聚焦，也不写玩家命令。</summary>
        internal void SetAutonomousTarget(CombatTarget value)
        {
            if (!value.HasLock) return;
            fleetFocus = false;
            target = value;
            targetObserved = true;
            ClearLocks();
            automaticRetryAt.Clear();
            nextAutomaticAssignmentTick = 0;
        }

        internal void Clear()
        {
            fleetFocus = false;
            target = default;
            ClearLocks();
            automaticRetryAt.Clear();
            nextAutomaticAssignmentTick = 0;
            ClearStrategyState();
        }
        internal void Dispose()
        { Clear(); pointDefense.Clear(); interceptionCandidates.Clear(); pdReservedDamage.Clear(); aimCapabilities.Clear(); leadPoints.Clear(); uniqueLeadPoints.Clear(); }
        internal void WeaponParametersChanged(CompSpaceWeapon weapon)
        {
            automaticRetryAt.Remove(weapon.Identity);
            observation = null; nextAutomaticAssignmentTick = 0; configurationVersion++;
        }
        internal void ForgetWeapon(CompSpaceWeapon weapon)
        {
            long id = weapon.Identity;
            SetObservedLock(id, default, 0);
            bool hadLock = automaticTargets.Remove(id);
            pointDefense.Remove(id); automaticRetryAt.Remove(id);
            foreach (var key in fireRuleState.Keys.Where(k => k.weapon == id).ToList()) fireRuleState.Remove(key);
            if (hadLock || weapon.OwnerShip?.Identity == ownerId)
            { observation = null; nextAutomaticAssignmentTick = 0; configurationVersion++; }
        }

        internal void ForgetMap(Map map)
        {
            interceptionCandidates.Clear();
            ClearLocks(); automaticRetryAt.Clear(); nextAutomaticAssignmentTick = 0;
            observation = null; observedFrame = null; observedShip = null;
            threats.Clear(); threatFrame = null; threatTick = -100;
            if (!target.TryResolve(universe, out var resolved) || resolved.Container?.map == map) Clear();
            staleWeapons.Clear();
            foreach (var pair in pointDefense)
                if (!pair.Value.target.TryResolve(universe, out var pd)
                    || pd.Container == null || pd.Container.IsArchived || pd.Container.map == map)
                    staleWeapons.Add(pair.Key);
            foreach (long id in staleWeapons) pointDefense.Remove(id);
        }

        internal static bool CandidateValid(ShipBase attacker, SpaceObject own, SpaceObject container, ShipBase member)
            => CandidateValid(attacker, own, container, member, out _);

        private static bool CandidateValid(ShipBase attacker, SpaceObject own, SpaceObject container,
            ShipBase member, out float distance)
        {
            distance = 0f;
            if (attacker?.IsValid != true || attacker.Faction == null || own == null || container == null
                || container == own || container.map?.Disposed == true || container.map == null
                || container.baseTag == SpaceObjectTag.Projectile || !container.HasTag(SpaceObjectTag.Ship)
                || member?.IsValid != true || !attacker.CanTargetInCombat(member, container)
                || member.Map != container.map || member.Faction == null
                || !member.Faction.HostileTo(attacker.Faction)) return false;
            distance = OrbitSphere.ArcCells(ShipRegistry.ShipPose(attacker).position, ShipRegistry.ShipPose(member).position);
            if (distance > DeltaVMod.CurrentSettings.poiActiveRadius) return false;
            return true;
        }

        internal static IEnumerable<ShipBase> Candidates(ShipBase ship, SpaceObject own, SpaceObject container)
        {
            if (container == null || container == own) yield break;
            foreach (ShipBase member in container.Ships)
                if (CandidateValid(ship, own, container, member)) yield return member;
        }

        internal bool TryResolveAutomatic(ShipBase ship, SpaceObject own, CombatTarget handle,
            out ResolvedCombatTarget resolved, Thing knownPart = null)
        {
            if (handle.SystemId != 0)
            {
                var center = CombatTarget.ForShip(handle.Ship);
                if (center.TryResolve(universe, out var victim) && CandidateValid(ship, own, victim.Container, victim.Ship))
                {
                    var part = knownPart ?? victim.Ship.StructuralState.FindBuilding(handle.SystemId);
                    if (part?.thingIDNumber == handle.SystemId && part.Map == victim.Ship.Map
                        && ExternalCombatPart(part).HasValue && victim.Ship.Contains(part))
                    {
                        resolved = AtExternalPart(victim.Ship, victim.Container, part);
                        return true;
                    }
                }
                resolved = default;
                return false;
            }
            return handle.TryResolve(universe, out resolved)
                && CandidateValid(ship, own, resolved.Container, resolved.Ship);
        }

        internal static float HullRadius(ShipBase ship)
        {
            if (ship.GetType() == typeof(FoundationShip) && ship.StructuralState?.Foundation is { } domain
                && Current.Game?.GetComponent<UniverseManager>()?.FoundationTopology.RadiusOf(ship.Map, domain) is float indexed)
                return indexed;
            Vector2 center = ship.HullCenter;
            float radius = 0.5f;
            foreach (IntVec3 cell in ship.HullCells)
                radius = Mathf.Max(radius, (new Vector2(cell.x + 0.5f, cell.z + 0.5f) - center).magnitude + 0.71f);
            return radius;
        }

        internal void Decide(ShipBase ship, SpaceObject own)
        {
            if (fleetFocus) Clear();
            DecideStrategyTarget(ship, own);
        }

        internal bool TryResolveFixedAim(ShipBase ship, SpaceObject own, CompSpaceWeapon weapon,
            CombatTarget handle, Thing part, out ResolvedCombatTarget resolved)
        {
            resolved = default;
            if (fleetFocus && handle.Ship != target.Ship) return false;
            if (weapon == null || !WeaponBelongsHere(weapon, own) || !weapon.SpaceModeEnabled
                || !weapon.Armed || !weapon.GroupActive || weapon.WeaponProps.manualOnly
                || weapon.aimMode != SpaceWeaponAimMode.Volley
                || (TryQueuedPart(ship, own, out var queued) && queued != handle)
                || !TryResolveAutomatic(ship, own, handle, out resolved, part) || !weapon.Accepts(resolved.Ship)) return false;
            if (Strategy(ship).UsesCenterFire)
                return TargetAllowed(ship, resolved.Ship, Strategy(ship).DefaultTargetRule);
            var facts = Facts(ship, own);
            if (!TargetAllowed(ship, resolved.Ship, facts.Context(resolved.Ship))) return false;
            var key = (weapon.Identity, resolved.Ship.Identity);
            fireRuleState.TryGetValue(key, out var previous);
            var rule = Strategy(ship).Fire(facts.Context(resolved.Ship, weapon), previous);
            fireRuleState[key] = rule;
            return rule.fireAction != CombatFireAction.Hold && (!rule.anchorOnly || resolved.Ship.Identity == target.Ship);
        }

        /// <summary>One target per weapon; locks are runtime-only and the weapon service remains the firing authority.</summary>
        internal void TickAutoVolley(ShipBase ship, SpaceObject own, bool suppressSystems)
        {
            if (universe.MapStates.IsFrozen(ship.Map)) return;
            if (!MechBoardingController.Approaching(ship)
                && universe.FleetPlanner.TryGetFireCommand(ownerId, out var manual) && manual.Synchronized)
            {
                var intent = new ShipVolleyIntent(manual);
                ship.HandleVolley(universe, own, intent);
                TickVolley(ship, own, intent);
                return;
            }
            if (fleetFocus && (!universe.FleetPlanner.TryGetFireCommand(ownerId, out var command)
                || command.Target != target)) return;
            if (ship.IsPersonnel)
            {
                if (TryGetIntent(ship, own, suppressSystems, out ShipVolleyIntent personnelIntent)
                    && personnelIntent.resolvedTarget.Ship is ShipBase intended && ship.CanAutoAttack(intended))
                    ship.HandleVolley(universe, own, personnelIntent);
                return;
            }
            int now = Find.TickManager.TicksGame;
            var maneuver = universe.Controls.ExistingFor(ship)?.AutoManeuver;
            var fixedWeapon = maneuver?.FixedAimWeapon;
            if (now >= nextAutomaticAssignmentTick || assignmentStrategy != Strategy(ship)
                || assignmentSuppressSystems != suppressSystems || assignedFixedWeapon != fixedWeapon)
            {
                renewedLocks.Clear();
                primaryGun = null; primaryRate = 0;
                AssignAutomaticTargets(ship, own, suppressSystems, fixedWeapon);
                staleWeapons.Clear();
                foreach (long gun in observedLocks.Keys)
                    if (!renewedLocks.Contains(gun) && gun != fixedWeapon?.Identity) staleWeapons.Add(gun);
                foreach (long gun in staleWeapons) SetObservedLock(gun, default, 0);
                assignedFixedWeapon = fixedWeapon;
                assignmentStrategy = Strategy(ship);
                assignmentSuppressSystems = suppressSystems;
                int interval = Mathf.Clamp(DeltaVMod.CurrentSettings?.npcDecisionIntervalTicks ?? 60, 1, 30);
                nextAutomaticAssignmentTick = now + interval - ((now + ownerId.key % interval) % interval);
            }
            int mainMask = ship.Combat?.weaponGroupsMain ?? 0;
            int secondaryMask = ship.Combat?.weaponGroupsSecondary ?? 0;
            foreach (CompSpaceWeapon weapon in ship.Weapons)
            {
                if (!weapon.SpaceModeEnabled || weapon.WeaponProps.manualOnly
                    || weapon.aimMode != SpaceWeaponAimMode.Volley
                    || !weapon.GroupEnabled(weapon.salvoSet == SpaceWeaponSalvoSet.Main
                        ? mainMask : secondaryMask)
                    || !WeaponBelongsHere(weapon, own)) continue;
                long id = weapon.Identity;
                if (interceptedThisTick.Contains(id)) continue;
                bool trigger = weapon.CooldownTicksLeft == 0
                    && (!automaticRetryAt.TryGetValue(id, out int retryAt) || now >= retryAt);
                bool fired;
                if (weapon == fixedWeapon)
                {
                    var fixedTarget = maneuver.SharedFixedAim?.Target.Ship ?? default;
                    if (LockFor(id) != fixedTarget)
                        SetObservedLock(id, fixedTarget, fixedTarget.key <= 0 ? 0 :
                            SpaceWeaponBallistics.ExpectedDamage(weapon, weapon.SelectMagazine()?.SelectedProjectileDef
                                ?? weapon.WeaponProps.projectileDef) * 60f / Mathf.Max(1, weapon.ShotInterval));
                    if (!trigger || maneuver.SharedFixedAim is not FixedWeaponAim aim || aim.Tick != now
                        || !TryResolveFixedAim(ship, own, weapon, aim.Target, maneuver.FixedAimPart, out var resolved)
                        || PdCoverageFull(resolved.Container, pdReservedDamage)) continue;
                    fired = universe.Weapons.ApplyControl(weapon, own, new WeaponControlCommand(aim, resolved));
                }
                else
                {
                    if (!automaticTargets.TryGetValue(id, out CombatTarget handle)) continue;
                    if (!trigger && weapon.Component<CompSpaceWeaponTraverse>() == null) continue;
                    if (!TryResolveAutomatic(ship, own, handle, out var resolved)
                        || PdCoverageFull(resolved.Container, pdReservedDamage)) continue;
                    fired = universe.Weapons.ApplyControl(weapon, own,
                        new WeaponControlCommand(handle, resolved, true, WeaponControlSource.Automatic, trigger));
                }
                if (!trigger) continue;
                if (!fired)
                {
                    bool supplied = weapon.MagazineAvailable(weapon.SelectMagazine())
                        && SpaceWeaponBallistics.HasBaseShotEnergy(weapon);
                    automaticRetryAt[id] = now + (supplied ? 3 : 30);
                }
                else automaticRetryAt.Remove(id);
            }
        }

        /// <summary>Fleet mining uses the normal weapon authority and impact chain; only its target selection is automatic.</summary>
        internal void TickFleetMining(ShipBase ship, SpaceObject own, SpaceObject targetObject)
        {
            if (ship?.IsValid != true || own == null || targetObject?.map == null
                || targetObject.map.Disposed || universe.MapStates.IsFrozen(ship.Map)) return;
            Mineable rock = targetObject.map.listerBuildings.allBuildingsColonist
                .Concat(targetObject.map.listerBuildings.allBuildingsNonColonist)
                .OfType<Mineable>()
                .Where(candidate => candidate.Spawned && !candidate.Destroyed && candidate.def.mineable)
                .OrderBy(candidate => candidate.thingIDNumber)
                .FirstOrDefault();
            if (rock == null) return;
            Vector2 point = new Vector2(rock.DrawPos.x, rock.DrawPos.z);
            CombatTarget handle = CombatTarget.ForContainer(targetObject, point);
            if (!handle.TryResolve(universe, out ResolvedCombatTarget resolved)) return;
            foreach (CompSpaceWeapon weapon in ship.Weapons)
            {
                if (weapon.WeaponProps is not CompProperties_MiningBeam
                    || !weapon.SpaceModeEnabled || !weapon.Armed || !weapon.GroupActive
                    || weapon.aimMode != SpaceWeaponAimMode.Volley || !WeaponBelongsHere(weapon, own)) continue;
                bool trigger = weapon.CooldownTicksLeft == 0;
                if (!trigger && weapon.Component<CompSpaceWeaponTraverse>() == null) continue;
                universe.Weapons.ApplyControl(weapon, own,
                    new WeaponControlCommand(handle, resolved, false, WeaponControlSource.Automatic, trigger));
            }
        }

        private CompSpaceWeapon assignedFixedWeapon;

        private void AssignAutomaticTargets(ShipBase ship, SpaceObject own, bool suppressSystems,
            CompSpaceWeapon fixedWeapon)
        {
            automaticTargets.Clear();
            automaticRetryAt.Clear();
            if (Strategy(ship).UsesCenterFire && !suppressSystems && ship.Combat.orderedParts.Count == 0
                && ship.Anchor?.TryGetComp<CompEscortDrone>()?.Home == null)
            {
                AssignCenterTargets(ship, own, fixedWeapon);
                return;
            }
            var enemies = new List<ShipBase>();
            if (fleetFocus)
            {
                if (TryResolveAutomatic(ship, own, target, out var focused)) enemies.Add(focused.Ship);
            }
            else
            {
                foreach (SpaceObject container in universe.objects)
                    foreach (ShipBase member in Candidates(ship, own, container)) enemies.Add(member);
            }
            // Assignment only reads the world. Share current poses within this call, never across ticks.
            var enemyPoses = new Dictionary<DriveSubject, SpacePose>();
            foreach (var enemy in enemies) enemyPoses[enemy.Identity] = ShipRegistry.ShipPose(enemy);
            enemies = enemies.OrderBy(e => OrbitSphere.ArcCells(own.pose.direction, enemyPoses[e.Identity].direction)).Take(64).ToList();
            var enemyIds = new HashSet<DriveSubject>(enemies.Select(e => e.Identity));
            var weaponIds = new HashSet<long>(ship.Weapons.Select(w => w.Identity));
            foreach (var key in fireRuleState.Keys.Where(k => !enemyIds.Contains(k.enemy) || !weaponIds.Contains(k.weapon)).ToList()) fireRuleState.Remove(key);
            if (enemies.Count == 0)
            {
                if (ship.Combat != null) ship.Combat.lastFireReason = "DeltaV_CombatDecisionNoTarget".Translate();
                return;
            }
            bool hasQueued = TryQueuedPart(ship, own, out var queuedTarget);
            var facts = Facts(ship, own);
            enemies.RemoveAll(e => !(hasQueued && queuedTarget.Ship == e.Identity)
                && !TargetAllowed(ship, e, facts.Context(e)));
            var reservedDamage = new Dictionary<DriveSubject, float>();
            var reasons = new List<string>();
            var enemyRadius = enemies.ToDictionary(e => e.Identity, HullRadius);
            var enemyHealth = enemies.ToDictionary(e => e.Identity,
                HullHealth);
            var external = new Dictionary<DriveSubject, ExternalTargets>();
            foreach (CompSpaceWeapon weapon in ship.Weapons.OrderBy(w => w.Identity))
            {
                if (weapon == fixedWeapon || !weapon.SpaceModeEnabled || weapon.WeaponProps.manualOnly
                    || weapon.aimMode != SpaceWeaponAimMode.Volley || !weapon.GroupActive
                    || !WeaponBelongsHere(weapon, own)) continue;
                float best = float.NegativeInfinity;
                ShipBase selected = null;
                CombatTarget selectedAim = default;
                CombatStrategyRule selectedRule = null;
                CombatStrategyRule selectedPrevious = null;
                string holdReason = null;
                float damage = SpaceWeaponBallistics.ExpectedDamage(weapon,
                    weapon.SelectMagazine()?.SelectedProjectileDef ?? weapon.WeaponProps.projectileDef);
                WeaponAimInfo aim = SpaceWeaponService.AimInfo(weapon, own);
                foreach (ShipBase member in enemies)
                {
                    if (!weapon.Accepts(member)) continue;
                    CombatStrategyContext context = facts.Context(member, weapon);
                    var ruleKey = (weapon.Identity, member.Identity);
                    fireRuleState.TryGetValue(ruleKey, out var lastRule);
                    CombatStrategyRule rule = Strategy(ship).Fire(context, lastRule);
                    fireRuleState[ruleKey] = rule;
                    if (rule.fireAction == CombatFireAction.Hold)
                    { holdReason = CombatDecisionText.Selection(Strategy(ship).fireRules, rule, lastRule); continue; }
                    if (rule.anchorOnly && member.Identity != target.Ship) continue;
                    float radius = enemyRadius[member.Identity];
                    float spread = weapon.WeaponProps.baseSpreadDeg * Mathf.Deg2Rad;
                    float hit = Mathf.Clamp01(radius /
                        Mathf.Max(radius, context.distance * Mathf.Tan(spread)));
                    float rate = damage * hit
                        * 60f / Mathf.Max(1, weapon.ShotInterval);
                    float targetHealth = enemyHealth[member.Identity];
                    reservedDamage.TryGetValue(member.Identity, out float reserved);
                    float finishing = 1f / (1f + targetHealth / 1000f);
                    float score = rule.outgoingWeight * rate
                        + rule.targetThreatWeight * context.enemyFirepower
                        + rule.finishingWeight * rate * finishing
                        - reserved / Mathf.Max(1f, targetHealth) * rate;
                    if (hasQueued && queuedTarget.Ship == member.Identity) score += 100000f;
                    if (score <= best) continue;
                    if (!external.TryGetValue(member.Identity, out var parts))
                        external.Add(member.Identity, parts = new ExternalTargets(member));
                    CombatTarget aimPoint = default;
                    bool CanAim(Thing part)
                    {
                        SpacePose pose = part == null ? enemyPoses[member.Identity]
                            : AtExternalPart(member, universe.FrameOf(member.Map), part).Pose;
                        if (!SpaceWeaponBallistics.TryAim(aim, own.pose, pose, out var lead)
                            || !weapon.Covers(own, lead, aim.MuzzleDirection)
                            || !ShipFireSafety.HasClearAimPath(weapon, own, lead)) return false;
                        if (ship.Anchor?.TryGetComp<CompEscortDrone>()?.Home != null
                            && !ShipFireSafety.ClearAutomaticAllies(universe, ship, aim.MuzzleDirection, lead,
                                passesFleet: weapon.WeaponProps.topTurret)) return false;
                        aimPoint = CombatTarget.ForShip(member.Identity, part?.thingIDNumber ?? 0);
                        return true;
                    }

                    bool queuedReachable = hasQueued && queuedTarget.Ship == member.Identity
                        && parts.TryGet(queuedTarget.SystemId, out var orderedPart) && CanAim(orderedPart);
                    if (!queuedReachable && !parts.TrySelect(suppressSystems ? CombatPart.Weapons : rule.part, CanAim)) continue;
                    best = score; selected = member; selectedAim = aimPoint;
                    selectedRule = rule; selectedPrevious = lastRule;
                }
                if (selected == null)
                {
                    if (holdReason != null && ship.Combat != null)
                        reasons.Add(weapon.parent.LabelCap + " · " + holdReason + " · " + "DeltaV_CombatFireAction_Hold".Translate());
                    continue;
                }
                automaticTargets[weapon.Identity] = selectedAim;
                renewedLocks.Add(weapon.Identity);
                float assignedRate = damage * 60f / Mathf.Max(1, weapon.ShotInterval);
                SetObservedLock(weapon.Identity, selected.Identity, assignedRate);
                if (selected.Identity == target.Ship && assignedRate > primaryRate)
                { primaryGun = weapon; primaryRate = assignedRate; }
                reservedDamage.TryGetValue(selected.Identity, out float previous);
                reservedDamage[selected.Identity] = previous + Mathf.Max(1f,
                    damage);
                if (ship.Combat != null)
                    reasons.Add(weapon.parent.LabelCap + " → " + selected.Label + " ("
                        + CombatDecisionText.Selection(Strategy(ship).fireRules, selectedRule, selectedPrevious) + ")");
            }
            if (ship.Combat != null)
                ship.Combat.lastFireReason = reasons.Count == 0 ? "DeltaV_CombatNoFireChoice".Translate().ToString()
                    : string.Join("; ", reasons);
        }

        private void AssignCenterTargets(ShipBase ship, SpaceObject own, CompSpaceWeapon fixedWeapon)
        {
            centerCandidates.Clear();
            bool commanded = ship.Combat.orderedTarget?.Target.HasLock == true;
            foreach (var member in ShipRegistry.AllLiveShips)
                if ((!fleetFocus && !commanded || member.Identity == target.Ship)
                    && CandidateValid(ship, own, universe.FrameForShip(member), member)
                    && TargetAllowed(ship, member, Strategy(ship).DefaultTargetRule)) centerCandidates.Add(member);
            foreach (var weapon in ship.Weapons)
            {
                if (weapon == fixedWeapon || !weapon.SpaceModeEnabled || weapon.WeaponProps.manualOnly
                    || weapon.aimMode != SpaceWeaponAimMode.Volley || !weapon.GroupActive
                    || !WeaponBelongsHere(weapon, own)) continue;
                var aim = SpaceWeaponService.AimInfo(weapon, own);
                float best = float.NegativeInfinity;
                ShipBase selected = null;
                foreach (var member in centerCandidates)
                {
                    if (!weapon.Accepts(member)) continue;
                    var pose = ShipRegistry.ShipPose(member);
                    float distance = OrbitSphere.ArcCells(aim.MuzzleDirection, pose.direction);
                    float score = (member.Identity == target.Ship ? 10000 : 0) + 100 / (10 + distance);
                    if (score <= best || !SpaceWeaponBallistics.TryAim(aim, own.pose, pose, out var lead)
                        || !weapon.Covers(own, lead, aim.MuzzleDirection) || !ShipFireSafety.HasClearAimPath(weapon, own, lead)) continue;
                    selected = member; best = score;
                }
                if (selected == null) continue;
                automaticTargets[weapon.Identity] = CombatTarget.ForShip(selected.Identity);
                renewedLocks.Add(weapon.Identity);
                float rate = SpaceWeaponBallistics.ExpectedDamage(weapon,
                    weapon.SelectMagazine()?.SelectedProjectileDef ?? weapon.WeaponProps.projectileDef)
                    * 60 / Mathf.Max(1, weapon.ShotInterval);
                SetObservedLock(weapon.Identity, selected.Identity, rate);
                if (selected.Identity == target.Ship && rate > primaryRate) { primaryGun = weapon; primaryRate = rate; }
            }
            centerCandidates.Clear();
            ship.Combat.lastFireReason = automaticTargets.Count > 0
                ? "DeltaV_ThreatCenterFire".Translate() : "DeltaV_CombatNoFireChoice".Translate();
        }

        private static int CompareIdentity(DriveSubject a, DriveSubject b)
        { int kind = a.kind.CompareTo(b.kind); return kind != 0 ? kind : a.key.CompareTo(b.key); }

        internal bool TryGetIntent(ShipBase ship, SpaceObject own, bool suppressSystems, out ShipVolleyIntent intent)
        {
            intent = default;
            if (universe.MapStates.IsFrozen(ship.Map)) return false;
            if (!TryResolveAutomatic(ship, own, target, out var victim))
            {
                if (fleetFocus || !target.HasLock) return false;
                Clear();
                Decide(ship, own);
                if (!TryResolveAutomatic(ship, own, target, out victim)) return false;
            }
            intent = new ShipVolleyIntent(target, !suppressSystems, victim, true);
            return true;
        }

        internal void TickVolley(ShipBase ship, SpaceObject container, ShipVolleyIntent intent)
        {
            ResolvedCombatTarget resolved = intent.resolvedTarget;
            if (!intent.localPoint.HasValue && !intent.hasResolvedTarget
                && !intent.target.TryResolve(universe, out resolved)) return;
            var combat = ship.Combat;
            int mainMask = combat?.WeaponGroupMask(SpaceWeaponSalvoSet.Main) ?? 0;
            int secondaryMask = combat?.WeaponGroupMask(SpaceWeaponSalvoSet.Secondary) ?? 0;
            foreach (CompSpaceWeapon weapon in ship.Weapons)
            {
                long dispatchStart = universe.Performance.Start();
                bool included = weapon.SpaceModeEnabled && !(weapon.WeaponProps.manualOnly && intent.fireAll)
                    && weapon.aimMode == SpaceWeaponAimMode.Volley
                    && weapon.GroupEnabled(weapon.salvoSet == SpaceWeaponSalvoSet.Main ? mainMask : secondaryMask)
                    && WeaponBelongsHere(weapon, container);
                bool fire = intent.fireAll || intent.main && weapon.salvoSet == SpaceWeaponSalvoSet.Main
                    || intent.secondary && weapon.salvoSet == SpaceWeaponSalvoSet.Secondary;
                universe.Performance.Record(PerformanceStage.WeaponDispatch, dispatchStart);
                if (!included) continue;
                WeaponControlCommand command = intent.localPoint.HasValue
                    ? new WeaponControlCommand(intent.localPoint.Value, fire)
                    : new WeaponControlCommand(intent.target, resolved, intent.predictIntercept,
                        intent.automatic
                            ? WeaponControlSource.Automatic : WeaponControlSource.Manual, fire);
                universe.Weapons.ApplyControl(weapon, container, command);
            }
        }

        internal void RefreshPointDefenseFilter(CompSpaceWeapon weapon)
        {
            configurationVersion++;
            observation = null;
            nextAutomaticAssignmentTick = 0;
            if (pointDefense.TryGetValue(weapon.Identity, out var state)
                && (!state.target.TryResolve(universe, out var target)
                    || !weapon.AcceptsPointDefenseTarget(target.Container)))
                pointDefense.Remove(weapon.Identity);
        }

        internal void PrunePointDefense(ShipBase ship, bool force = false)
        {
            if (pointDefense.Count == 0) return;
            int structureVersion = ship.StructuralState?.TransferRevision ?? -1;
            if (!force && ship.IsValid && pointDefensePrunedVersion == structureVersion) return;
            // 归属、模式与移除事件可能在下一次 tick 前发生；每次消费前仍复核。
            validPointDefenseWeapons.Clear();
            if (ship.IsValid)
                foreach (CompSpaceWeapon weapon in ship.Weapons)
                    if (weapon.parent.Spawned && !weapon.parent.Destroyed && weapon.SpaceModeEnabled
                        && weapon.Intercepts && weapon.OwnerShip.Identity == ownerId)
                        validPointDefenseWeapons.Add(weapon.Identity);
            staleWeapons.Clear();
            foreach (long id in pointDefense.Keys)
                if (!validPointDefenseWeapons.Contains(id)) staleWeapons.Add(id);
            foreach (long id in staleWeapons) pointDefense.Remove(id);
            pointDefensePrunedVersion = structureVersion;
        }

        private bool WeaponBelongsHere(CompSpaceWeapon weapon, SpaceObject container) =>
            weapon.HasFlightMount
            && weapon.OwnerShip.Identity == ownerId && weapon.Container == container;

        internal IReadOnlyList<SpaceObject> CollectInterceptionCandidates(ShipBase ship, SpaceObject container)
        {
            interceptionCandidates.Clear();
            pdReservedDamage.Clear();
            Faction faction = ship.Faction;
            if (faction != null)
                foreach (SpaceObject obj in universe.objects)
                    if (obj != null && obj != container
                        && obj.InterceptionEligible && obj.HostileTo(faction))
                        interceptionCandidates.Add(obj);
            return interceptionCandidates;
        }

        internal bool TickPointDefense(ShipBase ship, SpaceObject container, bool hasScatterTargets, bool allowInterception = true)
        {
            if (ship.EffectiveFireControlMode == ShipFireControlMode.Disabled)
            {
                pointDefense.Clear();
                foreach (CompSpaceWeapon weapon in ship.Weapons) universe.Scatter.ReleaseAutomatic(weapon);
                return false;
            }
            long candidatesStart = universe.Performance.Start();
            if (allowInterception) CollectInterceptionCandidates(ship, container);
            universe.Performance.Record(PerformanceStage.PointDefenseCandidates, candidatesStart);
            bool hasInterceptionTargets = interceptionCandidates.Count > 0;
            try
            {
                if (hasInterceptionTargets || hasScatterTargets)
                    TickPointDefenseWeapons(ship, container, hasInterceptionTargets, hasScatterTargets);
                else pointDefense.Clear();
                return hasInterceptionTargets;
            }
            finally { interceptionCandidates.Clear(); } // No object references or positions survive this combat call.
        }

        private void TickPointDefenseWeapons(ShipBase ship, SpaceObject container,
            bool hasInterceptionTargets, bool hasScatterTargets)
        {
            long pruneStart = universe.Performance.Start();
            PrunePointDefense(ship);
            universe.Performance.Record(PerformanceStage.PointDefensePrune, pruneStart);
            int now = Find.TickManager.TicksGame;
            var combat = ship.Combat;
            int mainMask = combat?.WeaponGroupMask(SpaceWeaponSalvoSet.Main) ?? 0;
            int secondaryMask = combat?.WeaponGroupMask(SpaceWeaponSalvoSet.Secondary) ?? 0;
            foreach (CompSpaceWeapon weapon in ship.Weapons)
            {
                if (!weapon.SpaceModeEnabled || !weapon.Intercepts
                    || !weapon.AllowsPointDefense
                    || (weapon.WeaponProps.tractor ? !hasScatterTargets : !hasInterceptionTargets || weapon.autoTargets == 0)
                    || !weapon.GroupEnabled(weapon.salvoSet == SpaceWeaponSalvoSet.Main ? mainMask : secondaryMask)
                    || !WeaponBelongsHere(weapon, container)) continue;
                pointDefense.TryGetValue(weapon.Identity, out PdLock state);
                if (!state.target.HasLock && now < state.retargetAt) continue;
                if (!SpaceWeaponService.CanTrack(weapon)) continue;
                var muzzle = SpaceWeaponService.TargetingMuzzle(weapon, container);
                ResolvedCombatTarget victim = default;
                bool valid = PdTargetWithAim(weapon, state.target, muzzle, out victim, out var trackingAim);
                if (valid && !weapon.WeaponProps.tractor && PdCoverageFull(victim.Container, pdReservedDamage))
                {
                    SpaceObject alternative = FindPdTargetWithAim(weapon, muzzle, out trackingAim);
                    if (alternative == null) continue;
                    if (alternative != victim.Container)
                    {
                        state.target = CombatTarget.ForContainer(alternative);
                        pointDefense[weapon.Identity] = state;
                        valid = state.target.TryResolve(universe, out victim);
                    }
                }
                if (!valid)
                {
                    // Empty searches keep their cadence; lost/contested locks release and reselect immediately.
                    if (weapon.WeaponProps.tractor && state.target.HasLock)
                        universe.Scatter.ReleaseAutomatic(weapon);
                    if (weapon.WeaponProps.tractor && !state.target.HasLock && now < state.retargetAt) continue;
                    if (!SpaceWeaponService.CanAcquire(weapon))
                    {
                        state.target = default; state.retargetAt = now + 30;
                        pointDefense[weapon.Identity] = state;
                        continue;
                    }
                    long searchStart = universe.Performance.Start();
                    state.target = CombatTarget.ForContainer(FindPdTargetWithAim(weapon, muzzle, out trackingAim)); state.retargetAt = now + 30;
                    universe.Performance.Record(PerformanceStage.PointDefenseSearch, searchStart);
                    pointDefense[weapon.Identity] = state;
                    valid = state.target.TryResolve(universe, out victim);
                }
                if (!valid) continue;
                if (weapon.WeaponProps.tractor && !universe.Scatter.ClaimAutomatic(victim.Container, weapon))
                {
                    state.target = CombatTarget.ForContainer(FindPdTargetWithAim(weapon, muzzle, out trackingAim));
                    pointDefense[weapon.Identity] = state;
                    if (!state.target.TryResolve(universe, out victim)
                        || !universe.Scatter.ClaimAutomatic(victim.Container, weapon)) continue;
                }
                interceptedThisTick.Add(weapon.Identity);
                bool fired = universe.Weapons.ApplyControl(weapon, container,
                    new WeaponControlCommand(state.target, victim, trackingAim));
                if (!fired && weapon.WeaponProps.tractor && !SpaceWeaponService.CanAcquire(weapon))
                {
                    universe.Scatter.ReleaseAutomatic(weapon);
                    state.target = default; state.retargetAt = now + 30;
                    pointDefense[weapon.Identity] = state;
                }
                if (fired && !weapon.WeaponProps.tractor)
                {
                    float damage = PdDamageAgainst(weapon, victim.Container);
                    if (damage > 0f)
                    {
                        int id = victim.Container.objectId;
                        pdReservedDamage.TryGetValue(id, out float reserved);
                        pdReservedDamage[id] = reserved + damage;
                    }
                }
            }
        }

        private readonly List<(CompSpaceWeapon weapon, WeaponAimInfo aim)> aimCapabilities = new List<(CompSpaceWeapon, WeaponAimInfo)>();
        private readonly List<OrbitSphere.Direction> leadPoints = new List<OrbitSphere.Direction>();
        private readonly HashSet<OrbitSphere.Direction> uniqueLeadPoints = new HashSet<OrbitSphere.Direction>();

        internal IReadOnlyList<OrbitSphere.Direction> LeadPoints(ShipBase ship, HashSet<Map> dependencies = null)
        {
            leadPoints.Clear(); uniqueLeadPoints.Clear(); aimCapabilities.Clear();
            SpaceObject own = ship.IsValid ? universe.FrameForShip(ship) : null;
            if (own == null) return leadPoints;
            dependencies?.Add(ship.Map);
            var shooterPosition = ShipRegistry.ShipPose(ship).direction;
            foreach (CompSpaceWeapon weapon in ship.Weapons)
                if (WeaponBelongsHere(weapon, own) && weapon.SpaceModeEnabled
                    && weapon.GroupActive && weapon.aimMode == SpaceWeaponAimMode.Volley)
                    aimCapabilities.Add((weapon, SpaceWeaponService.AimInfo(weapon, own)));
            foreach (SpaceObject container in universe.objects)
            {
                if (container?.map != null && !container.map.Disposed && container.baseTag != SpaceObjectTag.Projectile
                    && container != own && dependencies != null)
                {
                    float reach = DeltaVMod.CurrentSettings.poiActiveRadius + container.map.Size.LengthHorizontal;
                    if (OrbitSphere.ArcCells(container.pose.direction, shooterPosition) <= reach)
                        dependencies.Add(container.map);
                }
                foreach (ShipBase member in Candidates(ship, own, container))
                {
                    if (!CombatTarget.ForShip(member.Identity).TryResolve(universe, out var resolved)) continue;
                    foreach (var capability in aimCapabilities)
                    {
                        WeaponAimInfo info = capability.aim;
                        var point = resolved.Pose.direction;
                        if (!SpaceWeaponBallistics.TryAim(info, own.pose, resolved.Pose, out point)) continue;
                        if (!capability.weapon.Covers(own, point, info.MuzzleDirection)) continue;
                        if (uniqueLeadPoints.Add(point)) leadPoints.Add(point);
                    }
                }
            }
            return leadPoints;
        }

        internal static CombatTarget ManualTargetAlongRay(UniverseManager universe, SpaceObject source,
            OrbitSphere.Direction origin, Vector2 direction, Faction faction)
        {
            SpaceObject container = TargetAlongRay(universe, source, origin, direction, faction);
            if (container == null) return default;
            ShipBase selected = NearestShipOnRay(container.Ships, origin, direction, faction);
            return selected != null ? CombatTarget.ForShip(selected.Identity) : CombatTarget.ForContainer(container);
        }

        internal static CombatTarget FleetTargetAlongRay(UniverseManager universe, ShipBase leader,
            SpaceObject source, OrbitSphere.Direction origin, Vector2 direction)
        {
            var enemies = universe.objects.SelectMany(frame => Candidates(leader, source, frame));
            ShipBase selected = NearestShipOnRay(enemies, origin, direction, leader.Faction);
            return selected != null ? CombatTarget.ForShip(selected.Identity) : default;
        }

        private static ShipBase NearestShipOnRay(IEnumerable<ShipBase> ships, OrbitSphere.Direction origin,
            Vector2 direction, Faction faction)
        {
            ShipBase selected = null;
            float best = float.MaxValue;
            foreach (ShipBase member in ships)
            {
                if (!member.IsValid || member.Faction?.HostileTo(faction) != true) continue;
                Vector2 offset = OrbitSphere.Offset(origin, ShipRegistry.ShipPose(member).direction);
                float along = Vector2.Dot(offset, direction);
                if (along <= 0f || (offset - direction * along).magnitude > HullRadius(member)) continue;
                if (along < best || along == best && CompareIdentity(member.Identity, selected.Identity) < 0)
                { best = along; selected = member; }
            }
            return selected;
        }

        internal bool PdTargetWithAim(CompSpaceWeapon weapon, CombatTarget handle, OrbitSphere.Direction muzzle,
            out ResolvedCombatTarget resolved, out WeaponTrackingAim? aim)
        {
            aim = null;
            return handle.TryResolve(universe, out resolved) && weapon.Container != null
                && (weapon.WeaponProps.tractor || resolved.Container.HostileTo(weapon.parent.Faction))
                && PdCandidateValid(weapon, resolved.Container, muzzle, out _, out aim);
        }

        private bool PdCandidateValid(CompSpaceWeapon weapon, SpaceObject target, OrbitSphere.Direction muzzle, out float distance,
            out WeaponTrackingAim? aim)
        {
            aim = null;
            distance = 0f;
            if (weapon.WeaponProps.tractor)
            {
                if (!universe.Scatter.AutoAvailable(target, weapon)) return false;
                distance = OrbitSphere.Offset(muzzle, target.pose.direction).magnitude;
                return distance <= weapon.EffectiveRange && weapon.Covers(weapon.Container, target.pose.direction, muzzle);
            }
            if (target == null || target == weapon.Container
                || !weapon.AcceptsPointDefenseTarget(target)) return false;
            distance = OrbitSphere.Offset(muzzle, target.pose.direction).magnitude - SpaceCollision.BoundsRadiusOf(target);
            if (distance < weapon.WeaponProps.minRange || distance > weapon.EffectiveRange) return false;
            if (!weapon.WeaponProps.topTurret || weapon.coverage.fixedDirection
                || weapon.coverage.arc < 360f || weapon.coverage.direction != 0f)
            {
                var info = SpaceWeaponService.AimInfo(weapon, weapon.Container);
                bool valid = SpaceWeaponBallistics.TryAim(info, weapon.Container.pose, target.pose, out var lead)
                    && weapon.Covers(weapon.Container, lead, info.MuzzleDirection)
                    && ShipFireSafety.HasClearAimPath(weapon, weapon.Container, lead);
                if (valid) aim = new WeaponTrackingAim(info, lead);
                return valid;
            }
            return true;
        }

        /// <summary>
        /// PD 索敌（§4.2）：射程内敌对的可拦截容器；优先级 =「预计命中己方的最近
        /// 容器优先」（来袭弹逼近自身容器 → 按预计命中时间升序），兜底最近。
        /// </summary>
        internal SpaceObject FindPdTargetWithAim(CompSpaceWeapon weapon, OrbitSphere.Direction muzzle, out WeaponTrackingAim? aim)
        {
            aim = null;
            SpaceObject own = weapon.Container;
            if (own == null) return null;
            SpaceObject best = null;
            float bestScore = float.MaxValue;

            IEnumerable<SpaceObject> candidates = weapon.WeaponProps.tractor
                ? universe.Scatter.Candidates : interceptionCandidates;
            foreach (SpaceObject obj in candidates)
            {
                if (universe.ObjectById(obj.objectId) != obj) continue;
                if (!PdCandidateValid(weapon, obj, muzzle, out float distance, out var candidateAim)) continue;
                if (weapon.WeaponProps.tractor)
                {
                    if (distance < bestScore) { bestScore = distance; best = obj; }
                    continue;
                }
                Vector2 offset = OrbitSphere.Offset(own.pose.direction, obj.pose.direction);
                // 来袭判定：目标相对速度朝己方逼近 → 预计命中时间（秒）作优先分；
                // 非来袭（掠过/远离）兜底排在所有来袭之后、按距离。
                Vector2 targetVel = SpaceTransform.TransportVelocity(obj.pose, own.pose.direction)
                    - own.pose.velocity;
                float closing = offset.sqrMagnitude > 1e-6f
                    ? -Vector2.Dot(targetVel, offset.normalized) : 0f;
                float score = closing > 1f
                    ? Mathf.Max(0f, distance) / closing
                    : 10000f + distance;
                if (PdCoverageFull(obj, pdReservedDamage)) continue;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = obj;
                    aim = candidateAim;
                }
            }
            return best;
        }

        private static bool PdCoverageFull(SpaceObject target, Dictionary<int, float> reservedDamage)
        {
            if (target == null || !reservedDamage.TryGetValue(target.objectId, out float damage)) return false;
            return target.InterceptionThing is Pawn pawn
                ? damage >= pawn.health.summaryHealth.SummaryHealthPercent * pawn.health.LethalDamageThreshold
                : target.InterceptionThing is Thing thing && damage >= thing.HitPoints;
        }

        private static float PdDamageAgainst(CompSpaceWeapon weapon, SpaceObject target)
        {
            ThingDef projectile = weapon.SelectMagazine()?.SelectedProjectileDef ?? weapon.WeaponProps.projectileDef;
            if (projectile == null || target.InterceptionThing is not Thing thing) return 0f;
            return weapon.WeaponProps.projectilesPerShot > 1 ? EstimateFanHits(weapon, target, projectile)
                : thing is Pawn ? SpaceWeaponBallistics.ExpectedDamage(weapon, projectile)
                : thing is Building building ? SpaceWeaponBallistics.ExpectedDamage(weapon, projectile, building.def)
                : Mathf.Max(1f, projectile.projectile?.GetDamageAmount(weapon.parent) ?? 1f);
        }

        private static float EstimateFanHits(CompSpaceWeapon weapon, SpaceObject target, ThingDef projectile)
        {
            var source = weapon.Container;
            var aim = SpaceWeaponService.AimInfo(weapon, source);
            var receiver = SpaceCollision.TargetView.Of(target);
            if (!receiver.Valid) return 0f;
            var query = new SpaceCollision.RayQuery(target, collectCover: false);
            Vector2 from = receiver.FromUniverse(aim.MuzzleDirection);
            Vector2 relative = SpaceTransform.VelocityAtUniversePoint(source.pose, aim.MuzzleDirection)
                - SpaceTransform.VelocityAtUniversePoint(target.pose, aim.MuzzleDirection);
            var props = projectile.GetCompProperties<CompProperties_SpaceProjectile>();
            int count = weapon.WeaponProps.projectilesPerShot;
            float mass = SpaceWeaponBallistics.ProjectileMass(weapon, weapon.SelectMagazine()) / count;
            float radius = SpaceProjectileService.FootprintRadius(projectile);
            float facing = weapon.FacingAngle;
            float damage = 0;
            for (int i = 0; i < count; i++)
            {
                var mapDirection = SpaceTransform.Rotate(Vector2.right,
                    facing + SpaceWeaponShot.FanOffset(weapon.WeaponProps, i));
                var velocity = relative + aim.Speed * SpaceTransform.MapDirectionToUniverseTangent(
                    source, weapon.parent.Map, aim.MuzzleMap, mapDirection);
                Vector2 local = receiver.DirectionFromUniverse(aim.MuzzleDirection, velocity);
                float length = velocity.magnitude * props.timeoutTicks / 60f;
                SpaceCollision.RayContact hit;
                bool found = query.NextLocal(from, local, length, projectile, radius, null, null,
                    _ => false, _ => false, out hit, skipSubstructure: true);
                if (!found) continue;
                var effect = SpaceImpactEffects.Resolve(projectile, hit.building.def);
                if (effect?.defenderEffect == null) continue;
                float amount = SpaceImpactEffects.ComputeDamage(effect.defenderEffect, velocity.magnitude,
                    SpaceTransform.IncidenceAngle(local, hit.normal), 1f, mass);
                damage += SpaceImpactEffects.HitChance(projectile, hit.kind, hit.building, effect)
                    * SpaceImpactEffects.ExpectedBuildingDamage(hit.building, effect?.defenderEffect?.damageDef, amount, out _);
            }
            return damage;
        }

        private static SpaceObject TargetAlongRay(UniverseManager universe, SpaceObject source,
            OrbitSphere.Direction origin, Vector2 dirTangent, Faction faction)
        {
            SpaceObject best = null;
            float bestAlong = float.MaxValue;
            foreach (SpaceObject obj in universe.objects)
            {
                if (obj == source || obj.map == null || obj.map.Disposed) continue;
                if (!obj.HostileTo(faction)) continue;
                if (obj.PersonnelOnly) continue;
                Vector2 offset = OrbitSphere.Offset(origin, obj.pose.direction);
                float along = Vector2.Dot(offset, dirTangent);
                if (along <= 0f) continue;
                float miss = (offset - dirTangent * along).magnitude;
                if (miss > SpaceCollision.BoundsRadiusOf(obj)) continue;
                if (along < bestAlong)
                {
                    bestAlong = along;
                    best = obj;
                }
            }
            return best;
        }

    }
}
