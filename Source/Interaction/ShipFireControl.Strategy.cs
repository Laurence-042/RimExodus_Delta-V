using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed partial class ShipFireControl
    {
        private readonly Dictionary<(long weapon, DriveSubject enemy), CombatStrategyRule> fireRuleState = new Dictionary<(long, DriveSubject), CombatStrategyRule>();
        private readonly Dictionary<DriveSubject, CombatStrategyRule> targetRules = new Dictionary<DriveSubject, CombatStrategyRule>();
        internal int QueueCount => ShipRegistry.ShipByIdentity(ownerId).Combat.orderedParts.Count;
        internal int configurationVersion;
        private CombatStrategyFacts observation;
        private CombatStrategy observedStrategy;
        private ShipBase observedShip;
        private SpaceObject observedFrame;
        private int observationTick = -1, targetSwitchTick;
        private readonly List<CombatWeaponThreat> threats = new List<CombatWeaponThreat>();
        private int threatTick = -100, threatConfiguration = -1;
        private SpaceObject threatFrame;
        internal IReadOnlyList<CombatWeaponThreat> Threats(ShipBase ship, SpaceObject frame)
        {
            int now = Find.TickManager.TicksGame;
            if (now - threatTick >= 30 || frame != threatFrame || threatConfiguration != configurationVersion)
            {
                threats.Clear(); CombatWeaponThreat.CaptureRaw(ship, frame, 3f, threats);
                threatTick = now; threatFrame = frame; threatConfiguration = configurationVersion;
            }
            return threats;
        }
        internal CombatStrategy Strategy(ShipBase ship) => ship.Combat.strategy;
        internal CombatStrategyFacts Facts(ShipBase ship, SpaceObject own, bool refresh = false)
        {
            int now = Find.TickManager.TicksGame;
            var strategy = Strategy(ship);
            if (refresh || observation == null || now - observationTick >= 30 || observedShip != ship
                || observedFrame != own || observedStrategy != strategy)
            {
                observation = new CombatStrategyFacts(universe, ship, own);
                observationTick = now; observedShip = ship; observedFrame = own; observedStrategy = strategy;
            }
            return observation;
        }

        private void ClearStrategyState()
        {
            observation = null; observedShip = null; observedFrame = null; observedStrategy = null;
            threats.Clear(); threatFrame = null; threatTick = -100;
            fireRuleState.Clear(); targetRules.Clear();
            targetSwitchTick = 0;
        }

        internal void CommandTarget(CombatTarget value, bool appendPart = false)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(ownerId);
            if (!ship.IsValid || value.Kind != CombatTargetKind.Ship) return;
            if (value.SystemId != 0 && !TryResolveAutomatic(ship, universe.FrameOf(ship.Map), value, out _)) return;
            var combat = ship.Combat;
            if (!appendPart)
            {
                combat.orderedTarget = new ShipCombatOrder(CombatTarget.ForShip(value.Ship));
                combat.orderedParts.Clear();
            }
            if (value.SystemId != 0 && combat.orderedParts.Count < 16)
                combat.orderedParts.Add(new ShipCombatOrder(value));
            nextAutomaticAssignmentTick = 0;
            universe.Controls.ExistingFor(ship)?.AutoManeuver.InvalidateHullAvoidance();
        }

        internal void CancelCommands()
        {
            var ship = ShipRegistry.ShipByIdentity(ownerId);
            if (!ship.IsValid) return;
            ship.Combat.orderedTarget = null;
            ship.Combat.orderedParts.Clear();
            nextAutomaticAssignmentTick = 0;
            universe.Controls.ExistingFor(ship)?.AutoManeuver.InvalidateHullAvoidance();
        }

        private bool TryQueuedPart(ShipBase ship, SpaceObject own, out CombatTarget queued)
        {
            var orders = ship.Combat.orderedParts;
            while (orders.Count > 0)
            {
                queued = orders[0].Target;
                if (TryResolveAutomatic(ship, own, queued, out _)) return true;
                orders.RemoveAt(0);
            }
            queued = default; return false;
        }

        internal static bool Armed(ShipBase ship) => ship.HasCombatWeapon;

        private bool TargetAllowed(ShipBase ship, ShipBase enemy, CombatStrategyRule rule)
            => ship.Combat.orderedTarget?.Target.Ship == enemy.Identity
                || universe.Controls.ActiveSourceFor(ship) == ShipControlSource.Npc
                || rule.includeDisarmed || Armed(enemy);

        private bool TargetAllowed(ShipBase ship, ShipBase enemy, CombatStrategyContext context)
        {
            if (ship.Combat.orderedTarget?.Target.Ship == enemy.Identity) return true;
            targetRules.TryGetValue(enemy.Identity, out var previous);
            var rule = Strategy(ship).Target(context, previous);
            targetRules[enemy.Identity] = rule;
            return TargetAllowed(ship, enemy, rule);
        }

        /// <summary>自主执行器与火控共用的目标资格：真实策略规则、武装过滤与友军关系。</summary>
        internal bool CanSelectTarget(ShipBase ship, SpaceObject own, ShipBase enemy)
        {
            if (ship?.IsValid != true || enemy?.IsValid != true) return false;
            CombatStrategyFacts facts = Facts(ship, own);
            CombatStrategyContext context = facts.Context(enemy);
            targetRules.TryGetValue(enemy.Identity, out var previous);
            CombatStrategyRule rule = Strategy(ship).Target(context, previous);
            return TargetAllowed(ship, enemy, rule);
        }

        private void DecideStrategyTarget(ShipBase ship, SpaceObject own)
        {
            var commandedTarget = ship.Combat.orderedTarget?.Target ?? default;
            if (commandedTarget.HasLock && TryResolveAutomatic(ship, own, commandedTarget, out _))
            {
                target = commandedTarget;
                if (ship.Combat != null) ship.Combat.lastTargetReason = "DeltaV_CombatDecisionOrderedTarget".Translate();
                return;
            }
            ship.Combat.orderedTarget = null;
            var strategy = Strategy(ship);
            if (strategy.UsesThreatTarget)
            {
                DecideThreatTarget(ship, own, strategy);
                return;
            }
            long candidateStart = universe.Performance.Start();
            var candidates = universe.objects.SelectMany(c => Candidates(ship, own, c))
                .Where(member => ship.FleetCommand?.members?.Count > 0 || ship.CanAutoAttack(member))
                .OrderBy(s => OrbitSphere.ArcCells(own.pose.position, ShipRegistry.ShipPose(s).position))
                .ThenBy(s => s.Identity.key).Take(64).ToList();
            universe.Performance.Record(PerformanceStage.FireControlCandidates, candidateStart);
            // Keep the original first observation (including inherited baselines), even
            // without an enemy. An absent/zero baseline is not proof of initialization.
            var baseline = ship.Combat;
            bool baselineReady = baseline != null
                && baseline.initialHullHp > 0f && baseline.initialThrust > 0f;
            var facts = candidates.Count > 0 || !baselineReady ? Facts(ship, own) : null;
            var live = new HashSet<DriveSubject>(candidates.Select(s => s.Identity));
            foreach (var id in targetRules.Keys.Where(k => !live.Contains(k)).ToList()) targetRules.Remove(id);
            float best = float.NegativeInfinity, currentScore = float.NegativeInfinity;
            CombatTarget selected = default;
            string reason = "-";
            string currentReason = null;
            foreach (var member in candidates)
            {
                var context = facts.Context(member);
                targetRules.TryGetValue(member.Identity, out var oldRule);
                var rule = strategy.Target(context, oldRule);
                targetRules[member.Identity] = rule;
                if (!TargetAllowed(ship, member, rule)) continue;
                float ownFire = universe.Weapons.EstimateFirepower(ship, context.distance, HullRadius(member),
                    targetRole: member.AutoTargetRole);
                float health = HullHealth(member);
                float finish = 1f / (1f + health / 1000f);
                float score = rule.targetOrder switch
                {
                    CombatTargetOrder.Nearest => 10000f / (1f + context.distance),
                    CombatTargetOrder.Threat => context.enemyFirepower,
                    CombatTargetOrder.Finish => ownFire * finish,
                    CombatTargetOrder.MainWeapons => PrimaryFirepower(ship, member, context.distance, rule.tactic.primaryWeapons),
                    _ => rule.targetThreatWeight * context.enemyFirepower * 2f
                        + rule.outgoingWeight * ownFire + rule.finishingWeight * ownFire * finish - context.distance * 0.1f
                };
                if (member.Identity == target.Ship)
                {
                    currentScore = score;
                    currentReason = CombatDecisionText.Selection(strategy.targetRules, rule, oldRule);
                }
                if (score <= best) continue;
                best = score; selected = CombatTarget.ForShip(member.Identity);
                reason = CombatDecisionText.Selection(strategy.targetRules, rule, oldRule);
            }
            int now = Find.TickManager.TicksGame;
            if (selected != target && !float.IsNegativeInfinity(currentScore)
                && (now < targetSwitchTick || best < currentScore + Mathf.Max(1f, Mathf.Abs(currentScore) * 0.2f)))
            {
                if (ship.Combat != null) ship.Combat.lastTargetReason = currentReason + "\n"
                    + "DeltaV_CombatDecisionKeepTarget".Translate(currentScore.ToString("0.0"), best.ToString("0.0"),
                        (Mathf.Max(0, targetSwitchTick - now) / 60f).ToString("0.0"));
                return;
            }
            if (selected != target) targetSwitchTick = now + 120;
            if (DeltaVLog.Enabled(DeltaVLogModule.AI) && (!targetObserved || selected != target))
                DeltaVLog.Message(DeltaVLogModule.AI, $"target tick={Find.TickManager.TicksGame} ship={ownerId} "
                    + $"{UniverseManager.MapTag(ship.Map)} previous={target.Ship} selected={selected.Ship} rule='{reason}' score={best:F3}");
            targetObserved = true; target = selected;
            if (ship.Combat != null) ship.Combat.lastTargetReason = selected.TryResolve(universe, out var chosen)
                ? reason + " → " + chosen.Ship.Label + " · " + "DeltaV_CombatDecisionScore".Translate(best.ToString("0.0"))
                : "DeltaV_CombatDecisionNoCandidate".Translate(candidates.Count).ToString();
        }

        private static float HullHealth(ShipBase member) => member.StructuralState.HullHealth;

        private void DecideThreatTarget(ShipBase ship, SpaceObject own, CombatStrategy strategy)
        {
            using var timing = universe.Performance.Measure(PerformanceStage.FireControlCandidates);
            if (ship.Combat.initialHullHp <= 0 || ship.Combat.initialThrust <= 0) Facts(ship, own);
            float best = float.NegativeInfinity, current = float.NegativeInfinity;
            CombatTarget selected = default;
            var field = universe.ThreatField;
            float ownPower = Mathf.Max(1, field.Read(ship).power);
            var position = ShipRegistry.ShipPose(ship).position;
            foreach (var member in ShipRegistry.AllLiveShips)
            {
                var frame = universe.FrameForShip(member);
                if (!CandidateValid(ship, own, frame, member)
                    || !(ship.FleetCommand?.members?.Count > 0) && !ship.CanAutoAttack(member)
                    || !TargetAllowed(ship, member, strategy.DefaultTargetRule)) continue;
                float distance = OrbitSphere.ArcCells(position, ShipRegistry.ShipPose(member).position);
                float score = 100 / (10 + distance) + 2 * field.PowerAgainst(member, ship) / ownPower;
                if (member.Identity == target.Ship) current = score;
                if (score > best || score == best && CompareIdentity(member.Identity, selected.Ship) < 0)
                { best = score; selected = CombatTarget.ForShip(member.Identity); }
            }
            int now = Find.TickManager.TicksGame;
            if (selected != target && !float.IsNegativeInfinity(current)
                && (now < targetSwitchTick || best < current + Mathf.Max(.05f, Mathf.Abs(current) * .2f))) return;
            if (selected != target) targetSwitchTick = now + 120;
            targetObserved = true; target = selected;
            ship.Combat.lastTargetReason = selected.TryResolve(universe, out var chosen)
                ? "DeltaV_ThreatTarget".Translate(chosen.Ship.Label, best.ToString("0.0"))
                : "DeltaV_CombatDecisionNoTarget".Translate();
        }

        private float PrimaryFirepower(ShipBase ship, ShipBase enemy, float distance, CombatWeaponFilter filter)
        {
            float result = 0f;
            foreach (var weapon in ship.Weapons)
            {
                if (filter?.Includes(weapon) != true || distance > weapon.EffectiveRange
                    || distance < weapon.WeaponProps.minRange) continue;
                var projectile = weapon.SelectMagazine()?.SelectedProjectileDef ?? weapon.WeaponProps.projectileDef;
                result += (SpaceWeaponBallistics.ExpectedDamage(weapon, projectile))
                    * 60f / Mathf.Max(1, weapon.ShotInterval);
            }
            return result;
        }

        internal static CombatPart? ExternalCombatPart(Thing thing)
        {
            if (thing is not Building || !thing.Spawned || thing.Destroyed) return null;
            var weapon = thing.TryGetComp<CompSpaceWeapon>();
            bool isWeapon = weapon != null && !weapon.WeaponProps.manualOnly;
            bool isThruster = ThrusterPower.IsThruster(thing);
            if (!isWeapon && !isThruster) return null;
            if (isWeapon && (weapon.WeaponProps.topTurret || weapon.Component<CompSpaceWeaponTraverse>() != null)) return CombatPart.Weapons;
            foreach (IntVec3 cell in thing.OccupiedRect())
                if (cell.InBounds(thing.Map) && !ShipMapLayers.Supports(thing.Map, cell))
                    return isWeapon ? CombatPart.Weapons : CombatPart.Propulsion;
            return null;
        }

        private static ResolvedCombatTarget AtExternalPart(ShipBase ship, SpaceObject frame, Thing part)
        {
            Vector3 draw = part.DrawPos;
            Vector2 local = SpaceTransform.MapToShipLocal(ship.Map, new Vector2(draw.x, draw.z));
            return new ResolvedCombatTarget(frame, ship, SpaceTransform.RigidPointPose(frame.pose, local, ship.FrameAngle));
        }

        internal sealed class ExternalTargets
        {
            internal readonly List<Thing> weapons = new List<Thing>();
            internal readonly List<Thing> propulsion = new List<Thing>();

            internal ExternalTargets() { }

            internal ExternalTargets(ShipBase ship)
            {
                ShipStructure structure = ship.StructuralState;
                weapons.AddRange(structure.ExposedWeapons);
                propulsion.AddRange(structure.ExposedThrusters);
            }

            internal ExternalTargets(IEnumerable<Thing> observed)
            {
                foreach (Thing thing in observed) Add(thing);
                Sort();
            }

            internal CombatPart? Add(Thing thing)
            {
                var part = ExternalCombatPart(thing);
                if (part.HasValue) (part == CombatPart.Propulsion ? propulsion : weapons).Add(thing);
                return part;
            }

            internal void Sort()
            {
                weapons.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
                propulsion.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            }

            internal bool TryGet(int id, out Thing part)
            {
                part = weapons.Find(t => t.thingIDNumber == id) ?? propulsion.Find(t => t.thingIDNumber == id);
                return part != null;
            }

            // Null means the hull center. A false return means even that point is unreachable.
            internal bool TrySelect(CombatPart priority, System.Func<Thing, bool> reachable)
            {
                using var timing = DeltaVPerformanceProbe.MeasureCurrent(PerformanceStage.CombatPartSelection);
                var first = priority == CombatPart.Propulsion ? propulsion : weapons;
                var second = priority == CombatPart.Propulsion ? weapons : propulsion;
                foreach (Thing part in first)
                    if (reachable(part)) return true;
                foreach (Thing part in second)
                    if (reachable(part)) return true;
                return reachable(null);
            }
        }
    }
}
