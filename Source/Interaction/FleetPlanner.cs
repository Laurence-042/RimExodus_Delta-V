using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal enum FleetManeuverOrder : byte { Escort, Flank, Withdraw, HoldFire, Recall }
    internal enum FleetFireCommandKind : byte { StrategyTarget, ManualAim }

    internal readonly struct FleetManeuverDirective
    {
        internal readonly DriveSubject Leader;
        internal readonly FleetManeuverOrder Order;
        internal readonly Vector2 Offset;
        internal readonly int IssuedTick;

        internal FleetManeuverDirective(DriveSubject leader, FleetManeuverOrder order,
            Vector2 offset, int issuedTick)
        {
            Leader = leader;
            Order = order;
            Offset = offset;
            IssuedTick = issuedTick;
        }
    }

    internal readonly struct FleetFireCommand
    {
        internal readonly DriveSubject Leader;
        internal readonly CombatTarget Target;
        internal readonly FleetFireCommandKind Kind;
        internal readonly DriveSubject Origin;
        internal readonly bool Main, Secondary;
        internal bool Synchronized => Kind == FleetFireCommandKind.ManualAim && Target.Kind == CombatTargetKind.Point;
        internal FleetFireCommand(DriveSubject leader, CombatTarget target, FleetFireCommandKind kind,
            DriveSubject origin = default, bool main = false, bool secondary = false)
        {
            Leader = leader;
            Target = target;
            Kind = kind;
            Origin = origin.key > 0 ? origin : leader;
            Main = main;
            Secondary = secondary;
        }
    }

    /// <summary>
    /// Shared direct-child coordination. Eligibility is decided here once; maneuver and fire
    /// remain independent transient outputs consumed by their respective common pipelines.
    /// </summary>
    internal sealed class FleetPlanner
    {
        private readonly UniverseManager universe;
        private readonly Dictionary<DriveSubject, FleetManeuverDirective> maneuvers = new();
        private readonly Dictionary<DriveSubject, FleetFireCommand> fireCommands = new();
        private readonly Dictionary<DriveSubject, AttackGroup> groups = new();
        private readonly Dictionary<DriveSubject, AttackMember> attackers = new();
        private readonly LinkedList<AttackMember> pending = new();
        private readonly Dictionary<DriveSubject, float> incomingRate = new();
        private int processedTick = -1;

        internal readonly struct FiringLane
        {
            internal readonly Vector2 Center, Muzzle, Aim;
            internal readonly float Radius;
            internal FiringLane(Vector2 center, float radius, Vector2 muzzle, Vector2 aim)
            { Center = center; Radius = radius; Muzzle = muzzle; Aim = aim; }

            private bool Covers(Vector2 point, float radius)
            {
                Vector2 ray = Aim - Muzzle;
                float t = Mathf.Clamp01(Vector2.Dot(point - Muzzle, ray) / Mathf.Max(.0001f, ray.sqrMagnitude));
                return (point - Muzzle - t * ray).sqrMagnitude <= radius * radius;
            }
            internal bool Conflicts(FiringLane other) =>
                (Center - other.Center).sqrMagnitude <= (Radius + other.Radius) * (Radius + other.Radius)
                || Covers(other.Center, other.Radius) || other.Covers(Center, Radius);
        }

        internal sealed class AttackGroup
        {
            internal readonly List<AttackMember> Reserved = new();
            internal readonly HashSet<AttackMember> Members = new();
            internal readonly HashSet<AttackMember> Waiting = new();
            internal FiringLane Leader;
            internal CombatTarget Target;
            internal int Revision, LeaderRevision;
        }

        internal sealed class AttackMember
        {
            internal DriveSubject Id;
            internal string LastLoggedOrder;
            internal AttackGroup Group;
            internal List<ShipAutoManeuverControl.EngagementCandidate> Options;
            internal ShipAutoManeuverControl.EngagementCandidate Assigned;
            internal LinkedListNode<AttackMember> Request;
            internal int Option, Other = -1, Revision, LeaderRevision;
            internal bool Withdraw, Retired, Pressured;
            internal int RiskTick;
            internal float Health, Pressure, Rate;
        }

        internal AttackMember AttackFor(DriveSubject id) => attackers.TryGetValue(id, out var member) ? member : null;

        internal AttackMember JoinAttack(DriveSubject id, AttackGroup group, float hullHealth)
        {
            if (!attackers.TryGetValue(id, out var member) || member.Group != group)
            {
                ForgetAttack(id);
                attackers[id] = member = new AttackMember { Id = id, Group = group };
                group.Members.Add(member);
            }
            member.Health = Mathf.Max(1, hullHealth);
            incomingRate.TryGetValue(id, out float rate);
            UpdateRisk(member, rate);
            return member;
        }

        internal void ChangeLock(DriveSubject target, float delta)
        {
            if (target.key <= 0 || delta == 0) return;
            incomingRate.TryGetValue(target, out float old);
            float rate = Mathf.Max(0, old + delta);
            if (rate < .001f) incomingRate.Remove(target); else incomingRate[target] = rate;
            if (attackers.TryGetValue(target, out var member)) UpdateRisk(member, rate);
        }

        private void UpdateRisk(AttackMember member, float rate)
        {
            int now = Verse.Find.TickManager?.TicksGame ?? 0;
            float previousRate = member.Rate;
            float elapsed = Mathf.Max(0, now - member.RiskTick) / 60f;
            member.Pressure = Mathf.Clamp(member.Pressure + elapsed *
                (member.Rate > 0 ? member.Rate : -member.Health * .25f), 0, member.Health);
            member.RiskTick = now;
            member.Rate = rate;
            bool pressured = member.Pressure >= member.Health * (member.Pressured ? .1f : .25f);
            float life = rate > 0 ? member.Health / rate : float.PositiveInfinity;
            bool withdraw = pressured && (rate > 0 || member.Withdraw) && member.Options != null
                && member.Options.Exists(c => !c.attack && c.escapeSeconds < life);
            if (member.Pressured == pressured && member.Withdraw == withdraw)
            {
                if (!pressured || withdraw || rate == previousRate || member.Options == null) return;
                var previousBest = member.Options.Count > 0 ? member.Options[0] : null;
                RankOptions(member);
                if (member.Options.Count == 0 || previousBest == member.Options[0]) return;
            }
            member.Pressured = pressured;
            member.Withdraw = withdraw;
            ReleasePosition(member);
            RankOptions(member);
            Queue(member);
        }

        private static void RankOptions(AttackMember member)
        {
            if (member.Options == null) return;
            if (!member.Pressured)
            {
                member.Options.Sort((a, b) => b.score.CompareTo(a.score));
                return;
            }
            float life = member.Rate > 0 ? member.Health / member.Rate : float.PositiveInfinity;
            member.Options.Sort((a, b) =>
            {
                if (a.attack != b.attack) return a.attack == member.Withdraw ? 1 : -1;
                if (!a.attack) return a.escapeSeconds.CompareTo(b.escapeSeconds);
                bool CanFireNow(ShipAutoManeuverControl.EngagementCandidate c) => c.firstShotSeconds <= 0 && c.outputRate > 0;
                int firing = CanFireNow(b).CompareTo(CanFireNow(a));
                if (firing != 0) return firing;
                float Output(ShipAutoManeuverControl.EngagementCandidate c) =>
                    float.IsInfinity(life) ? c.outputRate : Mathf.Max(0f, life - c.firstShotSeconds) * c.outputRate;
                int benefit = Output(b).CompareTo(Output(a));
                if (benefit != 0) return benefit;
                int first = a.firstShotSeconds.CompareTo(b.firstShotSeconds);
                return first != 0 ? first : b.score.CompareTo(a.score);
            });
        }

        private void Queue(AttackMember member)
        {
            if (member.Options == null || member.Request != null) return;
            member.Group.Waiting.Remove(member);
            member.Option = 0;
            member.Other = -1;
            member.Request = pending.AddLast(member);
        }

        private void ReleasePosition(AttackMember member)
        {
            if (member.Request != null) { pending.Remove(member.Request); member.Request = null; }
            if (member.Assigned == null) return;
            member.Assigned = null;
            member.Group.Reserved.Remove(member);
            member.Group.Revision++;
            if (member.Group.Waiting.Count > 0)
                foreach (var waiting in member.Group.Waiting.ToArray()) Queue(waiting);
        }

        internal void Report(AttackMember member, List<ShipAutoManeuverControl.EngagementCandidate> options)
        {
            var previous = member.Assigned;
            member.Options = options;
            UpdateRisk(member, member.Rate);
            RankOptions(member);
            if (previous != null && member.Assigned == previous)
            {
                int match = options.FindIndex(c => c.attack == previous.attack
                    && (c.lane.Center - previous.lane.Center).sqrMagnitude < 1f);
                if (match >= 0 && (!member.Pressured || match == 0))
                {
                    var keep = options[match];
                    if ((keep.lane.Center - previous.lane.Center).sqrMagnitude < .000001f
                        && (keep.lane.Aim - previous.lane.Aim).sqrMagnitude < .000001f
                        && (keep.lane.Muzzle - previous.lane.Muzzle).sqrMagnitude < .000001f
                        && keep.lane.Radius == previous.lane.Radius)
                    {
                        member.Assigned = keep;
                        member.Options = options;
                        return;
                    }
                    options.RemoveAt(match); options.Insert(0, keep);
                }
            }
            ReleasePosition(member);
            member.Options = options;
            Queue(member);
        }

        internal void Reject(AttackMember member)
        {
            member.Options?.Remove(member.Assigned);
            ReleasePosition(member);
            UpdateRisk(member, member.Rate);
            Queue(member);
        }

        internal int StepAssignments(int tick)
        {
            if (processedTick == tick) return 0;
            processedTick = tick;
            int comparisons = 0, steps = 0;
            while (pending.First != null && comparisons < 64 && steps++ < 128)
            {
                var member = pending.First.Value;
                var group = member.Group;
                if (member.Assigned != null)
                {
                    comparisons++;
                    if (member.Assigned.lane.Conflicts(group.Leader)) { ReleasePosition(member); Queue(member); }
                    else { pending.RemoveFirst(); member.Request = null; }
                    continue;
                }
                if (member.Option == member.Options.Count)
                {
                    pending.RemoveFirst(); member.Request = null;
                    if (member.Options.Count > 0) group.Waiting.Add(member);
                    continue;
                }
                var option = member.Options[member.Option];
                if (!option.attack && (!member.Withdraw || float.IsPositiveInfinity(option.escapeSeconds)))
                { member.Option++; member.Other = -1; continue; }
                if (member.Revision != group.Revision)
                { member.Other = -1; member.Revision = group.Revision; }
                if (member.Other == group.Reserved.Count)
                {
                    if (member.LeaderRevision != group.LeaderRevision)
                    {
                        comparisons++;
                        if (option.lane.Conflicts(group.Leader))
                        { member.Option++; member.Other = -1; continue; }
                    }
                    member.Assigned = option;
                    if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    {
                        string order = !option.attack ? "withdraw" : member.Pressured ? "attackUnderPressure" : "attack";
                        if (order != member.LastLoggedOrder)
                        {
                            member.LastLoggedOrder = order;
                            float life = member.Rate > 0 ? member.Health / member.Rate : float.PositiveInfinity;
                            float escape = float.PositiveInfinity;
                            foreach (var candidate in member.Options)
                                if (!candidate.attack) escape = Mathf.Min(escape, candidate.escapeSeconds);
                            DeltaVLog.Message(DeltaVLogModule.Fleet,
                                $"engagement-order tick={tick} member={member.Id} target={group.Target.Ship} order={order} "
                                + $"pressure={member.Pressure:F1} incomingDps={member.Rate:F1} lifeSeconds={life:F1} escapeSeconds={escape:F1}");
                        }
                    }
                    group.Reserved.Add(member);
                    pending.RemoveFirst(); member.Request = null;
                    continue;
                }
                if (member.Other < 0) member.LeaderRevision = group.LeaderRevision;
                var lane = member.Other < 0 ? group.Leader : group.Reserved[member.Other].Assigned.lane;
                comparisons++;
                if (option.lane.Conflicts(lane)) { member.Option++; member.Other = -1; }
                else member.Other++;
            }
            return comparisons;
        }

        private void ForgetAttack(DriveSubject id)
        {
            if (!attackers.TryGetValue(id, out var member)) return;
            attackers.Remove(id);
            member.Retired = true;
            member.Options = null;
            member.Group.Waiting.Remove(member);
            member.Group.Members.Remove(member);
            ReleasePosition(member);
            if (member.Group.Members.Count == 0 && fireCommands.TryGetValue(id, out var command))
                groups.Remove(command.Leader);
        }

        private void RemoveFire(DriveSubject id) { ForgetAttack(id); fireCommands.Remove(id); }

        internal FleetPlanner(UniverseManager universe) { this.universe = universe; }

        internal void PlanStrategy(ShipBase leader, CombatTarget target)
        {
            if (!LeaderControlsFire(leader) || leader.EffectiveFireControlMode != ShipFireControlMode.Automatic) return;
            if (target.Kind == CombatTargetKind.None) { ClearLeader(leader.Identity); return; }
            var maneuverMembers = new List<ShipBase>();
            var fireMembers = new List<ShipBase>();
            foreach (DriveSubject child in universe.Fleets.Children(leader.Identity))
            {
                if (!TryGetAutomaticMember(child, leader.Identity, out ShipBase member)) continue;
                if (CoordinatesFire(member)) fireMembers.Add(member);
                else if (FollowsLeader(member)) maneuverMembers.Add(member);
            }
            ClearInactiveManeuvers(leader.Identity,
                maneuverMembers.Select(member => member.Identity).ToHashSet());
            ClearInactiveFireCommands(leader.Identity,
                fireMembers.Select(member => member.Identity).ToHashSet());
            PlanManeuvers(leader, target, maneuverMembers);
            PlanFire(leader, target, FleetFireCommandKind.StrategyTarget,
                fireMembers);
        }

        internal void PlanManualAim(ShipBase leader, SpaceObject own, ShipVolleyIntent intent)
        {
            if (own == null || !LeaderControlsFire(leader) || leader.EffectiveFireControlMode != ShipFireControlMode.Manual
                || universe.Fleets.Children(leader.Identity).Count == 0) return;
            OrbitSphere.Direction point;
            if (intent.localPoint.HasValue)
                point = SpaceTransform.MapPointDirection(own, leader.Map, intent.localPoint.Value);
            else if (intent.target.TryResolve(universe, out var resolved)) point = resolved.Pose.direction;
            else return;
            CombatTarget? designation = null;
            DispatchManual(leader);

            void DispatchManual(ShipBase parent)
            {
                if (!LeaderControlsFire(parent)) return;
                var drones = new List<ShipBase>();
                var active = new HashSet<DriveSubject>();
                foreach (var child in universe.Fleets.Children(parent.Identity))
                {
                    if (!TryGetAutomaticMember(child, parent.Identity, out var member)
                        || !CoordinatesFire(member) || universe.HardDocking.IsActive(universe.FrameForShip(member))) continue;
                    active.Add(child);
                    if (member.SynchronizesFleetAim)
                    {
                        ForgetAttack(child);
                        fireCommands[child] = new FleetFireCommand(parent.Identity, CombatTarget.At(point),
                            FleetFireCommandKind.ManualAim, leader.Identity, intent.main, intent.secondary);
                    }
                    else
                    {
                        if (fireCommands.TryGetValue(child, out var old) && (old.Kind != FleetFireCommandKind.ManualAim
                            || old.Origin != leader.Identity || old.Leader != parent.Identity)) RemoveFire(child);
                        if (intent.main || intent.secondary)
                        {
                            var origin = ShipRegistry.ShipPose(leader).direction;
                            designation ??= ShipFireControl.FleetTargetAlongRay(universe, leader, own, origin,
                                OrbitSphere.Offset(origin, point).normalized);
                            if (designation.Value.Kind == CombatTargetKind.Ship) drones.Add(member);
                        }
                    }
                    if (universe.Fleets.Children(child).Count != 0) DispatchManual(member);
                }
                ClearManeuversForLeader(parent.Identity);
                ClearInactiveFireCommands(parent.Identity, active);
                if (drones.Count != 0)
                    PlanFire(parent, designation.Value, FleetFireCommandKind.ManualAim, drones, point, leader.Identity);
            }
        }

        private void PlanManeuvers(ShipBase leader, CombatTarget target,
            List<ShipBase> members)
        {
            FleetObservation observation = FleetObservation.Build(universe, leader, target, members);
            if (observation.Own == null || observation.Members.Count == 0) return;
            int now = Verse.Find.TickManager?.TicksGame ?? 0;
            for (int i = 0; i < observation.Members.Count; i++)
            {
                ShipBase member = observation.Members[i];
                FleetCommandState command = member.FleetCommand;
                float radius = 45f + SpaceCollision.OriginBoundsRadiusOf(observation.Own);
                bool withdraw = universe.NpcShips.EvaluateRetreat(member,
                    universe.FrameOf(member.Map), out string retreatReason);
                Vector2 offset = withdraw
                    ? new Vector2(-radius * 2.5f, (i % 2 == 0 ? 1f : -1f) * radius)
                    : FleetFormation.CombatOffset(i, observation.Members.Count, radius,
                        command.tacticalRole, command.sidePreference);
                var maneuver = new FleetManeuverDirective(leader.Identity,
                    withdraw ? FleetManeuverOrder.Withdraw
                    : command.tacticalRole == FleetTacticalRole.Flanker
                        ? FleetManeuverOrder.Flank : FleetManeuverOrder.Escort,
                    offset, now);
                bool logEdge = !maneuvers.TryGetValue(member.Identity, out FleetManeuverDirective previousManeuver)
                    || previousManeuver.Leader != maneuver.Leader
                    || previousManeuver.Order != maneuver.Order
                    || (previousManeuver.Offset - maneuver.Offset).sqrMagnitude > .0001f;
                maneuvers[member.Identity] = maneuver;
                if (logEdge && DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"maneuver-command leader={leader.Identity} member={member.Identity} "
                        + $"source=Strategy order={maneuver.Order} offset={offset} "
                        + $"reason={retreatReason ?? "tactical"}");
            }
        }

        private void PlanFire(ShipBase leader, CombatTarget target,
            FleetFireCommandKind kind,
            List<ShipBase> members, OrbitSphere.Direction? manualPoint = null, DriveSubject origin = default)
        {
            if (members.Count == 0) return;
            if (target.Kind != CombatTargetKind.Ship || !target.TryResolve(universe, out var resolved))
            {
                ClearInactiveFireCommands(leader.Identity, new HashSet<DriveSubject>());
                return;
            }
            var reference = resolved.Pose;
            var center = SpaceTransform.UniverseToShipLocal(reference, ShipRegistry.ShipPose(leader).position);
            var end = manualPoint.HasValue ? SpaceTransform.UniverseToShipLocal(reference, manualPoint.Value) : Vector2.zero;
            var controller = universe.Controls.ExistingFor(leader);
            CompSpaceWeapon gun = null;
            if (kind == FleetFireCommandKind.StrategyTarget)
            {
                if (controller?.AutoManeuver.SharedFixedAim is FixedWeaponAim aim && aim.Target.Ship == target.Ship)
                {
                    gun = aim.Weapon;
                    end = SpaceTransform.UniverseToShipLocal(reference, aim.Point);
                }
                else
                {
                    gun = controller?.FireControl.PrimaryGunFor(target.Ship);
                    if (gun != null && controller.FireControl.TryGetAutomaticAim(gun, out var handle)
                        && handle.TryResolve(universe, out var part))
                        end = SpaceTransform.UniverseToShipLocal(reference, part.Pose.position);
                }
            }
            else gun = controller?.FireControl.ManualLaneGun(leader);
            var muzzle = center;
            if (gun != null)
                muzzle = SpaceTransform.UniverseToShipLocal(reference, SpaceTransform.MapPointToUniverse(
                    universe.FrameOf(leader.Map), leader.Map, SpaceWeaponGeometry.MuzzleMapPoint(gun)));
            var lane = new FiringLane(center, ShipFireControl.HullRadius(leader), muzzle, end);
            if (!groups.TryGetValue(leader.Identity, out var group) || group.Target != target)
            {
                if (group != null)
                    foreach (var id in fireCommands.Where(p => p.Value.Leader == leader.Identity).Select(p => p.Key).ToList())
                        ForgetAttack(id);
                groups[leader.Identity] = group = new AttackGroup { Target = target, Leader = lane };
            }
            else if ((group.Leader.Center - center).sqrMagnitude >= 1f || (group.Leader.Aim - end).sqrMagnitude >= 1f
                || (group.Leader.Muzzle - muzzle).sqrMagnitude >= 1f || group.Leader.Radius != lane.Radius)
            {
                group.Leader = lane;
                group.LeaderRevision++;
                foreach (var existing in group.Members) Queue(existing);
            }
            foreach (ShipBase member in members)
            {
                var command = new FleetFireCommand(leader.Identity, target,
                    kind, origin);
                bool logEdge = !fireCommands.TryGetValue(member.Identity,
                        out FleetFireCommand previous)
                    || previous.Leader != command.Leader || previous.Kind != command.Kind
                    || !previous.Target.Equals(command.Target);
                JoinAttack(member.Identity, group, member.StructuralState.HullHealth);
                fireCommands[member.Identity] = command;
                if (logEdge && DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"fire-command leader={leader.Identity} member={member.Identity} "
                        + $"kind={kind} target={target.Ship}");
            }
        }

        internal bool TryApplyManeuver(ShipBase member)
        {
            if (!maneuvers.TryGetValue(member.Identity, out FleetManeuverDirective directive))
                return false;
            if (!TryGetAutomaticMember(member.Identity, directive.Leader, out ShipBase current)
                || !FollowsLeader(current) || CoordinatesFire(current))
            {
                maneuvers.Remove(member.Identity);
                return false;
            }
            ShipBase leaderShip = ShipRegistry.ShipByIdentity(directive.Leader);
            SpaceObject leader = directive.Leader.Resolve(universe);
            if (!leaderShip.IsValid
                || leaderShip.EffectiveFireControlMode != ShipFireControlMode.Automatic
                || leader == null)
            {
                maneuvers.Remove(member.Identity);
                return false;
            }
            if (!universe.Autopilot.IsTracking(member.Identity, leader, directive.Offset, 0f))
                universe.Autopilot.TrackTo(member.Identity, leader, directive.Offset, 0f,
                    allowVoidThrust: false, playerInitiated: false);
            return true;
        }

        internal bool TryGetFireCommand(DriveSubject member, out FleetFireCommand command)
        {
            if (!fireCommands.TryGetValue(member, out command)) return false;
            ShipBase leader = ShipRegistry.ShipByIdentity(command.Leader);
            if (!TryGetAutomaticMember(member, command.Leader, out ShipBase current)
                || !CoordinatesFire(current)
                || !LeaderControlsFire(leader)
                || !CommandSourceValid(leader, command)
                || universe.HardDocking.IsActive(universe.FrameForShip(current))
                || command.Leader.Resolve(universe) == null)
            {
                RemoveFire(member);
                command = default;
                return false;
            }
            return true;
        }

        private bool CommandSourceValid(ShipBase leader, FleetFireCommand command)
        {
            if (command.Kind == FleetFireCommandKind.StrategyTarget)
                return leader.EffectiveFireControlMode == ShipFireControlMode.Automatic;
            // A drone can relay a point to its own escort even before a shot designates its first enemy.
            while (leader.Identity != command.Origin)
            {
                if (!universe.Controls.IsFleetAutomatic(leader) || !CoordinatesFire(leader)
                    || universe.HardDocking.IsActive(universe.FrameForShip(leader))
                    || !universe.Fleets.TryGetParent(leader.Identity, out var parent)) return false;
                leader = ShipRegistry.ShipByIdentity(parent);
                if (!LeaderControlsFire(leader)) return false;
            }
            return leader.EffectiveFireControlMode == ShipFireControlMode.Manual;
        }

        private bool TryGetAutomaticMember(DriveSubject memberId, DriveSubject leaderId,
            out ShipBase member)
        {
            member = ShipRegistry.ShipByIdentity(memberId);
            return member.IsValid && universe.Fleets.TryGetParent(memberId, out DriveSubject parent)
                && parent == leaderId && universe.Controls.IsFleetAutomatic(member);
        }

        private static FleetBehaviorConfig CurrentConfig(ShipBase member)
        {
            FleetCommandState command = member?.FleetCommand;
            return command?.behavior?.State(command.activeStateId)?.config;
        }

        private static bool FollowsLeader(ShipBase member)
        {
            FleetBehaviorConfig config = CurrentConfig(member);
            return config?.movement == FleetMovementMode.FollowTarget
                && config.movementTarget?.kind == FleetTargetSelectorKind.Leader;
        }

        internal static bool LeaderControlsFire(ShipBase ship) => ship?.IsValid == true
            && ship.Combat?.weaponsArmed == true && ship.EffectiveFireControlMode != ShipFireControlMode.Disabled;

        private static bool CoordinatesFire(ShipBase member) =>
            CurrentConfig(member)?.hostileResponse == FleetHostileResponse.CoordinateWithLeader;

        private void ClearInactiveManeuvers(DriveSubject leader, HashSet<DriveSubject> active)
        {
            foreach (DriveSubject stale in maneuvers
                .Where(pair => pair.Value.Leader == leader && !active.Contains(pair.Key))
                .Select(pair => pair.Key).ToList())
                maneuvers.Remove(stale);
        }

        private void ClearInactiveFireCommands(DriveSubject leader, HashSet<DriveSubject> active)
        {
            foreach (DriveSubject stale in fireCommands
                .Where(pair => pair.Value.Leader == leader && !active.Contains(pair.Key))
                .Select(pair => pair.Key).ToList())
                RemoveFire(stale);
        }

        private void ClearManeuversForLeader(DriveSubject leader)
        {
            foreach (DriveSubject member in maneuvers
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                maneuvers.Remove(member);
        }

        internal void ClearManualLeader(DriveSubject leader, bool aimOnly = false)
        {
            if (fireCommands.Count == 0) return;
            foreach (DriveSubject member in fireCommands
                .Where(pair => pair.Value.Origin == leader
                    && pair.Value.Kind == FleetFireCommandKind.ManualAim && (!aimOnly || pair.Value.Synchronized))
                .Select(pair => pair.Key).ToList())
                RemoveFire(member);
        }

        internal void Clear(DriveSubject member)
        {
            maneuvers.Remove(member);
            RemoveFire(member);
        }

        internal void ClearLeader(DriveSubject leader)
        {
            foreach (DriveSubject member in maneuvers
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                maneuvers.Remove(member);
            foreach (DriveSubject member in fireCommands
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                RemoveFire(member);
        }

        internal void Reset()
        {
            maneuvers.Clear();
            fireCommands.Clear();
            attackers.Clear(); groups.Clear(); pending.Clear(); incomingRate.Clear(); processedTick = -1;
        }
    }
}
