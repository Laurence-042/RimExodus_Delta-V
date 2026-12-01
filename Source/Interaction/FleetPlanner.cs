using System.Collections.Generic;
using System.Linq;
using UnityEngine;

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
        internal readonly bool FireMain;
        internal readonly bool FireSecondary;
        internal readonly int IssuedTick;

        internal FleetFireCommand(DriveSubject leader, CombatTarget target,
            FleetFireCommandKind kind, bool fireMain, bool fireSecondary, int issuedTick)
        {
            Leader = leader;
            Target = target;
            Kind = kind;
            FireMain = fireMain;
            FireSecondary = fireSecondary;
            IssuedTick = issuedTick;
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

        internal FleetPlanner(UniverseManager universe) { this.universe = universe; }

        internal void PlanStrategy(ShipBase leader, CombatTarget target)
        {
            if (!leader.IsValid || leader.EffectiveFireControlMode != ShipFireControlMode.Automatic
                || target.Kind == CombatTargetKind.None) return;
            var maneuverMembers = new List<ShipBase>();
            var fireMembers = new List<ShipBase>();
            foreach (DriveSubject child in universe.Fleets.Children(leader.Identity))
            {
                if (!TryGetAutomaticMember(child, leader.Identity, out ShipBase member)) continue;
                if (FollowsLeader(member)) maneuverMembers.Add(member);
                if (CoordinatesFire(member)) fireMembers.Add(member);
            }
            ClearInactiveManeuvers(leader.Identity,
                maneuverMembers.Select(member => member.Identity).ToHashSet());
            ClearInactiveFireCommands(leader.Identity,
                fireMembers.Select(member => member.Identity).ToHashSet());
            PlanManeuvers(leader, target, maneuverMembers);
            PlanFire(leader, target, FleetFireCommandKind.StrategyTarget,
                fireMain: false, fireSecondary: false, fireMembers);
        }

        internal void Relay(ShipBase leader, FleetFireCommand inherited)
        {
            if (inherited.Kind == FleetFireCommandKind.ManualAim)
                PlanManualFire(leader, inherited.Target,
                    inherited.FireMain, inherited.FireSecondary);
            else PlanStrategy(leader, inherited.Target);
        }

        internal void PlanManualAim(ShipBase leader, SpaceObject own, ShipVolleyIntent intent)
        {
            if (!leader.IsValid || own == null) return;
            CombatTarget target = intent.localPoint.HasValue
                ? CombatTarget.At(SpaceTransform.MapPointToUniverse(
                    own, leader.Map, intent.localPoint.Value))
                : intent.target;
            if (target.Kind == CombatTargetKind.None) return;
            PlanManualFire(leader, target, intent.main, intent.secondary);
        }

        private void PlanManualFire(ShipBase leader, CombatTarget target,
            bool fireMain, bool fireSecondary)
        {
            if (!leader.IsValid || target.Kind == CombatTargetKind.None) return;
            var members = new List<ShipBase>();
            foreach (DriveSubject child in universe.Fleets.Children(leader.Identity))
                if (TryGetAutomaticMember(child, leader.Identity, out ShipBase member)
                    && CoordinatesFire(member))
                    members.Add(member);
            ClearManeuversForLeader(leader.Identity);
            ClearInactiveFireCommands(leader.Identity,
                members.Select(member => member.Identity).ToHashSet());
            PlanFire(leader, target, FleetFireCommandKind.ManualAim,
                fireMain, fireSecondary, members);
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
            FleetFireCommandKind kind, bool fireMain, bool fireSecondary,
            List<ShipBase> members)
        {
            int now = Verse.Find.TickManager?.TicksGame ?? 0;
            foreach (ShipBase member in members)
            {
                var command = new FleetFireCommand(leader.Identity, target,
                    kind, fireMain, fireSecondary, now);
                bool logEdge = !fireCommands.TryGetValue(member.Identity,
                        out FleetFireCommand previous)
                    || previous.Leader != command.Leader || previous.Kind != command.Kind
                    || previous.FireMain != command.FireMain
                    || previous.FireSecondary != command.FireSecondary
                    || !previous.Target.Equals(command.Target);
                fireCommands[member.Identity] = command;
                if (logEdge && DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"fire-command leader={leader.Identity} member={member.Identity} "
                        + $"kind={kind} main={fireMain} secondary={fireSecondary}");
            }
        }

        internal bool TryApplyManeuver(ShipBase member)
        {
            if (!maneuvers.TryGetValue(member.Identity, out FleetManeuverDirective directive))
                return false;
            if (!TryGetAutomaticMember(member.Identity, directive.Leader, out ShipBase current)
                || !FollowsLeader(current))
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
                || (command.Kind == FleetFireCommandKind.StrategyTarget
                    && (!leader.IsValid
                        || leader.EffectiveFireControlMode != ShipFireControlMode.Automatic))
                || command.Leader.Resolve(universe) == null)
            {
                fireCommands.Remove(member);
                command = default;
                return false;
            }
            return true;
        }

        private bool TryGetAutomaticMember(DriveSubject memberId, DriveSubject leaderId,
            out ShipBase member)
        {
            member = ShipRegistry.ShipByIdentity(memberId);
            if (!member.IsValid || !universe.Fleets.TryGetParent(memberId, out DriveSubject parent)
                || parent != leaderId || !universe.Controls.IsFleetAutomatic(member)) return false;
            return member.FleetCommand?.enabled == true;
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
                fireCommands.Remove(stale);
        }

        private void ClearManeuversForLeader(DriveSubject leader)
        {
            foreach (DriveSubject member in maneuvers
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                maneuvers.Remove(member);
        }

        internal void ClearManualLeader(DriveSubject leader)
        {
            foreach (DriveSubject member in fireCommands
                .Where(pair => pair.Value.Leader == leader
                    && pair.Value.Kind == FleetFireCommandKind.ManualAim)
                .Select(pair => pair.Key).ToList())
                fireCommands.Remove(member);
        }

        internal void Clear(DriveSubject member)
        {
            maneuvers.Remove(member);
            fireCommands.Remove(member);
        }

        internal void ClearLeader(DriveSubject leader)
        {
            foreach (DriveSubject member in maneuvers
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                maneuvers.Remove(member);
            foreach (DriveSubject member in fireCommands
                .Where(pair => pair.Value.Leader == leader).Select(pair => pair.Key).ToList())
                fireCommands.Remove(member);
        }

        internal void Reset()
        {
            maneuvers.Clear();
            fireCommands.Clear();
        }
    }
}
