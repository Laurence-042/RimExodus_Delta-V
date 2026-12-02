using System;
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
        private int boundRevision = -1;
        private DriveSubject boundLeader;
        private bool hostile;
        private DriveSubject threat;
        private FleetEventEnvelope cause;
        private bool active;
        private SpacePose? holdPose;
        private string holdStateId;

        internal FleetBehaviorRuntime(UniverseManager universe, DriveSubject subject)
        {
            this.universe = universe;
            this.subject = subject;
            signals = new FleetBehaviorSignalService(universe, universe.FleetEvents, subject, Leader,
                CurrentFact, Transitioned);
        }

        internal bool Eligible => command?.enabled == true && Leader().key > 0;
        internal bool Automatic => active && Eligible;
        internal string ActiveState => command?.activeStateId;

        internal void Bind(ShipBase ship)
        {
            FleetCommandState next = ship?.FleetCommand;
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
            command = next;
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
            else Deactivate(ship);
        }

        internal void Decide(ShipBase ship)
        {
            Bind(ship);
            if (!Automatic || !ship.IsValid) return;
            FleetAutomaticExecution.Apply(universe, ship,
                command.behavior.State(command.activeStateId), hostile, threat, cause, HoldPose(ship));
        }

        private void RebindActive(ShipBase ship, DriveSubject leader)
        {
            RebindContext(leader);
            signals.Bind(command);
            FleetBehaviorState state = command.behavior.State(command.activeStateId);
            CaptureHold(ship, state);
            FleetAutomaticExecution.Apply(universe, ship, state, hostile, threat, cause, holdPose);
        }

        private void Deactivate(ShipBase ship)
        {
            active = false;
            foreach (IDisposable subscription in contextSubscriptions) subscription.Dispose();
            contextSubscriptions.Clear();
            signals.Bind(null);
            holdPose = null;
            holdStateId = null;
            hostile = false;
            threat = default;
            cause = default;
            universe.FleetMining.Release(subject);
            universe.FleetMining.ReleaseCollection(subject);
            universe.FleetPlanner.Clear(subject);
            if (ship?.IsValid == true)
                universe.Autopilot.Detach(subject, "fleet behavior inactive");
        }

        private SpacePose? HoldPose(ShipBase ship)
        {
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            CaptureHold(ship, state);
            return holdPose;
        }

        private void CaptureHold(ShipBase ship, FleetBehaviorState state)
        {
            if (state?.config?.movement != FleetMovementMode.Stay)
            {
                holdPose = null;
                holdStateId = null;
                return;
            }
            if (holdPose.HasValue && holdStateId == state.id) return;
            SpaceObject own = ship?.IsValid == true ? universe.FrameOf(ship.Map) : null;
            holdPose = own?.pose;
            holdStateId = state.id;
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
                FleetEventKind.LaunchRequested, leader, ApplyCurrent));
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.HostileDetected, leader, OnHostile));
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.DangerCleared, leader, OnDangerCleared));
            contextSubscriptions.Add(universe.FleetEvents.Subscribe(
                FleetEventKind.DockingCompleted, leader, OnLeaderDock));
        }

        private bool CurrentFact(FleetBehaviorCondition condition)
        {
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

        private void OnHostile(FleetEventEnvelope evt)
        {
            if (evt.subject != Leader() && evt.subject != subject) return;
            hostile = true;
            threat = evt.target;
            cause = evt;
            ApplyCurrent(evt);
        }

        private void OnDangerCleared(FleetEventEnvelope evt)
        {
            if (evt.subject != Leader() && evt.subject != subject) return;
            hostile = false;
            threat = default;
            cause = evt;
            universe.FleetPlanner.Clear(subject);
            ApplyCurrent(evt);
        }

        private void ApplyCurrent(FleetEventEnvelope evt)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            if (active && ship.IsValid && state != null)
                FleetAutomaticExecution.Apply(universe, ship, state,
                    hostile, threat, evt, HoldPose(ship));
        }

        private void OnLeaderDock(FleetEventEnvelope evt)
        {
            if (evt.subject != Leader()) return;
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            if (state?.config?.docking != FleetDockingMode.FollowLeaderDocking) return;
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            SpaceObject target = universe.ObjectById(evt.targetObjectId) ?? evt.target.Resolve(universe);
            if (ShipControlService.FleetSelected(ship) && ship.HasActiveRepresentation
                && target != null && ship is ShuttleShip or PawnSpaceflightShip)
                universe.HardDocking.Engage(ship,
                    CombatTarget.ForContainer(target, evt.hasPoint ? evt.point : null), false);
        }

        private void Transitioned(FleetBehaviorState previous, FleetBehaviorState next,
            FleetEventEnvelope evt)
        {
            boundRevision = command.revision;
            cause = evt;
            CaptureHold(ShipRegistry.ShipByIdentity(subject), next);
            if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                DeltaVLog.Message(DeltaVLogModule.Fleet,
                    $"transition trace={evt.traceId} cause={evt.eventId} subject={subject} from={previous.id} to={next.id}");
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (active && ship.IsValid)
                FleetAutomaticExecution.Apply(universe, ship, next, hostile, threat, evt, holdPose);
        }

        public void Dispose()
        {
            if (active) Deactivate(ShipRegistry.ShipByIdentity(subject));
            signals.Dispose();
        }
    }
}
