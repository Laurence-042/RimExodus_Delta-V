using System;
using RimWorld;
using Verse;

namespace DeltaV
{
    internal sealed class FleetBehaviorRuntime : IDisposable
    {
        private readonly UniverseManager universe;
        private readonly DriveSubject subject;
        private readonly FleetBehaviorSignalService signals;
        private readonly System.Collections.Generic.List<IDisposable> contextSubscriptions = new();
        private FleetCommandState command;
        private CompPawnFleetCommand personnel;
        private bool npcOwned;
        private int boundRevision = -1;
        private DriveSubject boundLeader;
        private DriveSubject? ownThreat, leaderThreat;
        private FleetEventEnvelope cause;
        private bool active;
        private FleetBehaviorGraph boundGraph;

        internal FleetBehaviorRuntime(UniverseManager universe, DriveSubject subject)
        {
            this.universe = universe;
            this.subject = subject;
            signals = new FleetBehaviorSignalService(universe, universe.FleetEvents, subject, Leader,
                CurrentFact, Transitioned, OnLeaderAction);
        }

        internal bool Eligible => command?.behavior != null && (boundLeader.key > 0 || npcOwned);
        internal bool Automatic => active && Eligible;
        internal string ActiveState => command?.activeStateId;

        internal void Bind(ShipBase ship)
        {
            personnel = (ship as PawnSpaceflightShip)?.holder;
            npcOwned = ship?.Faction != null && ship.Faction != Faction.OfPlayer
                && !ship.PlayerMayOperate;
            FleetCommandState next = ship?.FleetCommand;
            if (!ReferenceEquals(next, command))
            {
                if (command != null) command.PolicyChanged -= OnPolicyChanged;
                if (next != null) next.PolicyChanged += OnPolicyChanged;
            }
            if (next == null)
            {
                command = null;
                boundRevision = -1;
                boundLeader = default;
                Deactivate(ship);
                return;
            }
            DriveSubject leader = Leader();
            if (ReferenceEquals(next, command) && boundRevision == next.revision
                && boundLeader == leader) return;
            if (active && boundGraph != null && (boundGraph != next.behavior || boundLeader != leader))
                CancelNodeActions(ship);
            if (boundLeader != leader) leaderThreat = null;
            command = next;
            boundGraph = next.behavior;
            if (command.behavior == null)
            {
                boundRevision = command.revision;
                boundLeader = leader;
                Deactivate(ship);
                return;
            }
            if (command.activeStateId.NullOrEmpty()) command.activeStateId = command.behavior.InitialStateId;
            boundRevision = command.revision;
            boundLeader = leader;
            if (active && Eligible) RebindActive(ship, leader);
            else if (active) Deactivate(ship);
        }

        internal void SetActive(ShipBase ship, bool value)
        {
            value &= Eligible && ship?.IsValid == true;
            if (active == value) return;
            active = value;
            if (active) RebindActive(ship, Leader());
            else
            {
                CancelNodeActions(ship);
                Deactivate(ship);
            }
        }

        internal void Decide(ShipBase ship)
        {
            Bind(ship);
            if (!Automatic || !ship.IsValid) return;
            NotifyAttacker();
            signals.RefreshWeaponStatus();
            ScheduleCurrent();
        }

        private void OnPolicyChanged()
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (active)
            {
                CancelNodeActions(ship);
                Deactivate(ship);
            }
            boundRevision = -1;
            Bind(ship);
            SetActive(ship, ship?.IsValid == true && ShipControlService.FleetSelected(ship));
        }

        private void RebindActive(ShipBase ship, DriveSubject leader)
        {
            RebindContext(leader);
            signals.Bind(command);
            NotifyAttacker();
            ScheduleCurrent();
        }

        private DriveSubject announcedThreat;
        private void NotifyAttacker() =>
            NotifyThreat(personnel?.boarding != null ? personnel.boarding.Target : default);

        /// <summary>目标变化时发布一次发现／解除事件；同一目标重复调用不重复发布。</summary>
        internal void NotifyThreat(DriveSubject target)
        {
            if (announcedThreat == target) return;
            if (announcedThreat.key > 0)
                universe.FleetEvents.Publish(FleetEventKind.DangerCleared, subject);
            announcedThreat = target;
            if (target.key > 0)
                universe.FleetEvents.Publish(FleetEventKind.HostileDetected, subject, target);
        }

        private void Deactivate(ShipBase ship)
        {
            ship?.CancelImmediateDockOrder(universe);
            active = false;
            enteringNode = false;
            foreach (IDisposable subscription in contextSubscriptions) subscription.Dispose();
            contextSubscriptions.Clear();
            signals.Bind(null);
            ownThreat = leaderThreat = null;
            cause = default;
            clearDangerPlan = false;
            universe.FleetMining.Release(subject);
            universe.FleetMining.ReleaseCollection(subject);
            universe.FleetPlanner.Clear(subject);
            if (ship?.IsValid == true)
                universe.Autopilot.Detach(subject, "fleet behavior inactive");
        }

        private void CancelNodeActions(ShipBase ship)
        {
            if (ship?.IsValid != true) return;
            ship.CancelFleetLaunch(universe);
            ship.CancelImmediateDockOrder(universe);
            universe.HardDocking.CancelFleetOrder(ship);
            ship.FleetCommand.nodeFacts = null;
        }

        private DriveSubject Leader() => universe.Fleets.TryGetParent(subject, out DriveSubject parent)
            ? parent : default;

        private void RebindContext(DriveSubject leader)
        {
            foreach (IDisposable subscription in contextSubscriptions) subscription.Dispose();
            contextSubscriptions.Clear();
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.HostileDetected, subject, OnHostile));
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.DangerCleared, subject, OnDangerCleared));
            if (leader.key <= 0) return;
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.HostileDetected, leader, OnHostile));
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.DangerCleared, leader, OnDangerCleared));
        }

        private bool CurrentFact(FleetBehaviorCondition condition)
        {
            if (condition.kind == FleetConditionKind.WeaponStatus)
                return WeaponStatus(ShipRegistry.ShipByIdentity(subject), condition);
            if (condition.kind is not (FleetConditionKind.CargoAbove or FleetConditionKind.CargoBelow))
                return false;
            DriveSubject leader = Leader();
            SpaceObject targetObject = condition.target?.ResolveObject(universe, subject, leader);
            DriveSubject target = condition.target?.kind == FleetTargetSelectorKind.Self
                ? subject : condition.target?.kind == FleetTargetSelectorKind.Leader
                    ? leader : targetObject?.PrimaryDriver ?? leader;
            float value = FleetCargoFacts.Measure(target, condition.cargoMetric, condition.cargoFilter);
            return condition.kind == FleetConditionKind.CargoAbove
                ? value >= condition.threshold : value <= condition.threshold;
        }

        internal static bool WeaponStatus(ShipBase ship, FleetBehaviorCondition condition)
        {
            if (ship?.IsValid != true) return false;
            int total = 0, supplied = 0, ready = 0;
            foreach (var weapon in ship.Weapons)
            {
                if (weapon.salvoSet != condition.weaponSet || weapon.groupNumber != condition.weaponGroup) continue;
                total++;
                if (condition.reserveRule != FleetRatioRule.Unrestricted && weapon.HasReserveFor(condition.rounds))
                    supplied++;
                if (condition.readyRule != FleetRatioRule.Unrestricted && CombatStrategyFacts.WeaponReady(weapon))
                    ready++;
            }
            return condition.MatchesWeapons(total, supplied, ready);
        }

        private void OnHostile(FleetEventEnvelope evt)
        {
            if (evt.subject != Leader() && evt.subject != subject) return;
            if (evt.subject == subject) ownThreat = evt.target;
            else leaderThreat = evt.target;
            clearDangerPlan = false;
            cause = evt;
            ScheduleCurrent();
        }

        private void OnDangerCleared(FleetEventEnvelope evt)
        {
            if (evt.subject != Leader() && evt.subject != subject) return;
            if (evt.subject == subject) ownThreat = null;
            else leaderThreat = null;
            clearDangerPlan = !ownThreat.HasValue && !leaderThreat.HasValue;
            cause = evt;
            ScheduleCurrent();
        }

        private bool enteringNode, clearDangerPlan;
        private void ScheduleCurrent() => universe.FleetEvents.RunAfterTransitions(ApplyCurrent);

        private void ApplyCurrent()
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            if (!active || !ShipControlService.FleetSelected(ship) || state == null) return;
            if (enteringNode)
            {
                enteringNode = false;
                CancelNodeActions(ship);
            }
            if (clearDangerPlan)
            {
                clearDangerPlan = false;
                if (state.config.hostileResponse != FleetHostileResponse.CoordinateWithLeader)
                    universe.FleetPlanner.Clear(subject);
            }
            DriveSubject? threat = personnel?.boarding != null ? personnel.boarding.Target
                : ownThreat is { key: > 0 } ? ownThreat : leaderThreat ?? ownThreat;
            universe.Controls.ForFleetCommand(ship)?.ApplyFleetState(state, threat.HasValue,
                threat.GetValueOrDefault(), cause);
        }

        private void OnLeaderAction(FleetEventEnvelope evt)
        {
            if (evt.kind == FleetEventKind.LaunchRequested
                && ShipRegistry.ShipByIdentity(evt.subject) is PawnSpaceflightShip leader
                && leader.holder.boarding != null) return;
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            ShipController controller = universe.Controls.ForFleetCommand(ship);
            if (evt.kind == FleetEventKind.LaunchRequested) controller?.RequestFleetLaunch(evt);
            else controller?.FollowLeaderDock(evt);
        }

        private void Transitioned(FleetBehaviorState previous, FleetBehaviorState next,
            FleetEventEnvelope evt)
        {
            boundRevision = command.revision;
            cause = evt;
            enteringNode = true;
            if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                DeltaVLog.Message(DeltaVLogModule.Fleet,
                    $"transition trace={evt.traceId} cause={evt.eventId} subject={subject} from={previous.id} to={next.id}");
            ScheduleCurrent();
        }

        public void Dispose()
        {
            if (command != null) command.PolicyChanged -= OnPolicyChanged;
            if (active) Deactivate(ShipRegistry.ShipByIdentity(subject));
            signals.Dispose();
        }
    }
}
