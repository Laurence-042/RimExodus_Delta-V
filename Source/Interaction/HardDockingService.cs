using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal enum HardDockingCompletion : byte
    {
        Collision,
        Arrival
    }

    internal readonly struct HardDockingDestination
    {
        internal readonly IntVec3 cell;
        internal readonly object state;
        internal readonly HardDockingCompletion? completion;
        internal HardDockingDestination(IntVec3 cell, object state = null,
            HardDockingCompletion? completion = null)
        {
            this.cell = cell;
            this.state = state;
            this.completion = completion;
        }
    }

    internal readonly struct HardDockingContact
    {
        internal readonly SpaceObject source;
        internal readonly SpaceObject target;
        internal readonly Vector3 universePoint;
        internal readonly Vector2 targetLocalPoint;
        internal readonly IntVec3 targetCell;
        internal readonly object targetState;

        internal HardDockingContact(SpaceObject source, SpaceObject target, Vector3 universePoint,
            Vector2 targetLocalPoint, HardDockingDestination destination)
        {
            this.source = source;
            this.target = target;
            this.universePoint = universePoint;
            this.targetLocalPoint = targetLocalPoint;
            targetCell = destination.cell;
            targetState = destination.state;
        }
    }

    /// <summary>
    /// A vessel-specific hard-docking executor. Target selection, intercept guidance,
    /// collision contact and cancellation are shared; only the contact aftermath differs.
    /// <see cref="CaptureTether"/> is an optional accelerator: when the executor exposes a
    /// tether weapon, the operation keeps a line to the target hull while that weapon can
    /// reach it. It never decides whether boarding completes.
    /// </summary>
    internal interface IHardDockingExecutor
    {
        ShipBase Vessel { get; }
        Thing Body { get; }
        ThingDef CollisionDef { get; }
        HardDockingCompletion Completion { get; }
        bool RequiresAvoidanceDisabled { get; }
        bool UsesProjectileRole { get; }
        float ArrivalVelocityTolerance { get; }
        float ArrivalApproachSpeed { get; }
        CompSpaceWeapon CaptureTether { get; }
        float NoseHalfWidth { get; }
        float NoseForwardOffset { get; }
        string StartLabelKey { get; }
        string StartTipKey { get; }
        string CancelLabelKey { get; }
        string CancelTipKey { get; }
        string BlockReasonKey(UniverseManager universe, SpaceObject source, bool playerInitiated);
        bool ValidFor(SpaceObject source);
        bool TryResolveTarget(SpaceObject target, Vector2 targetMapPoint,
            out HardDockingDestination destination);
        bool TargetStillValid(SpaceObject target, HardDockingDestination destination);
        void NotifyHardDockingActive(bool active);
        void CompleteHardDocking(UniverseManager universe, HardDockingContact contact);
    }

    /// <summary>
    /// Runtime authority for hard-docking commands. Targeting, cancellation and guidance are
    /// shared; an executor chooses collision contact or exact-reference arrival as completion.
    /// </summary>
    public sealed class HardDockingService
    {
        internal const float LightArrivalVelocityTolerance = 2f;
        internal const float LightApproachSpeed = 1.5f;
        private readonly UniverseManager universe;
        private readonly Dictionary<int, Operation> active = new Dictionary<int, Operation>();
        private int nextCaptureToken = 1;

        private sealed class Operation
        {
            internal IHardDockingExecutor executor;
            internal CombatTarget target;
            internal int sourceVersion;
            internal int targetId;
            internal int targetVersion;
            internal HardDockingDestination destination;
            internal FleetNodeFacts fleetOrder;
            internal Func<SpacePose, SpacePose> reference;
            internal CompSpaceWeapon captureTether;
            internal int captureToken;
            internal HardDockingCompletion completion;
        }

        internal HardDockingService(UniverseManager universe) { this.universe = universe; }

        internal void Reset()
        {
            foreach (KeyValuePair<int, Operation> pair in active)
                if (pair.Value.captureToken > 0)
                    universe.TractorLinks.CancelDocking(pair.Key, pair.Value.captureToken);
            active.Clear();
            nextCaptureToken = 1;
        }

        internal void Tick()
        {
            if (active.Count == 0) return;
            foreach (KeyValuePair<int, Operation> pair in
                new List<KeyValuePair<int, Operation>>(active))
            {
                Operation operation = pair.Value;
                if (operation.completion != HardDockingCompletion.Arrival) continue;
                SpaceObject source = universe.ObjectById(pair.Key);
                SpaceObject target = universe.ObjectById(operation.targetId);
                DriveSubject subject = DriveSubject.Of(operation.executor.Vessel);
                if (operation.fleetOrder != null && (source?.RepresentationVersion != operation.sourceVersion
                    || target?.RepresentationVersion != operation.targetVersion || target?.IsArchived == true))
                {
                    ReleaseArrival(source, operation, pair.Key, keepDestination: true);
                    continue;
                }
                if (source == null || target == null || !ArrivalValid(source, operation)
                    || !universe.Autopilot.IsFollowing(subject, operation.reference))
                {
                    Cancel(pair.Key, source);
                    continue;
                }
                if (operation.captureTether == null) continue;
                Vector2 mapPoint = new Vector2(operation.destination.cell.x + .5f,
                    operation.destination.cell.z + .5f);
                Vector2 arrivalLocal = SpaceTransform.MapToShipLocal(target.map, mapPoint);
                // The tether only accelerates the approach while it can reach the hull.
                // Arrival never depends on it; a craft without a usable tether flies on thrusters.
                universe.TractorLinks.MaintainDockingLink(operation.captureToken,
                    source, target, arrivalLocal, operation.captureTether);
            }
        }

        internal bool IsActive(SpaceObject source) => source != null && active.ContainsKey(source.objectId);

        internal string BlockReasonKey(ShipBase vessel, SpaceObject source, bool playerInitiated)
        {
            IHardDockingExecutor executor = vessel?.HardDockingExecutor;
            if (executor == null || source == null || !executor.ValidFor(source))
                return "DeltaV_HardDockRequiresFlight";
            if (IsActive(source) || source.projectileRoleOverride) return "DeltaV_HardDockInProgress";
            if (playerInitiated && executor.RequiresAvoidanceDisabled
                && universe.Controls.CollisionAvoidanceEnabled(vessel))
                return "DeltaV_ShuttleBoardDisableAvoidance";
            return executor.BlockReasonKey(universe, source, playerInitiated);
        }

        internal void BeginTargeting(ShipBase vessel)
        {
            IHardDockingExecutor executor = vessel?.HardDockingExecutor;
            SpaceObject source = vessel?.Map != null ? universe.FrameOf(vessel.Map) : null;
            if (executor == null || BlockReasonKey(vessel, source, true) != null) return;
            Find.Targeter.BeginTargeting(new TargetingParameters
            {
                canTargetPawns = false,
                canTargetBuildings = false,
                canTargetItems = false,
                canTargetSelf = false
            }, ignored =>
            {
                Map frameMap = Find.CurrentMap;
                SpaceObject frame = universe.FrameOf(frameMap);
                if (frame != source) return;
                Vector3 mouse = UI.MouseMapPosition();
                SpaceObject target = ShellPicking.ShellAtFramePoint(universe, frameMap, mouse,
                    (map, cell) => executor.TryResolveTarget(universe.FrameOf(map),
                        new Vector2(cell.x + .5f, cell.z + .5f), out _));
                if (target == null || target == source || target.map == null || target.IsScattered
                    || target.HasTag(SpaceObjectTag.Personnel))
                {
                    Messages.Message("DeltaV_HardDockNoTarget".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                    return;
                }
                Vector3 hit = SpaceTransform.MapPointToUniverse(frame, frameMap,
                    new Vector2(mouse.x, mouse.z));
                Vector2 local = SpaceTransform.UniverseToMapPoint(target, target.map, hit);
                if (!executor.TryResolveTarget(target, local,
                    out HardDockingDestination destination))
                {
                    Messages.Message("DeltaV_PersonnelLandingBlocked".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                    return;
                }
                Engage(vessel, CombatTarget.ForContainer(target,
                    new Vector2(destination.cell.x + .5f, destination.cell.z + .5f)),
                    true, destination);
            }, (System.Action<LocalTargetInfo>)null, target => true);
        }

        internal bool Engage(ShipBase vessel, CombatTarget target, bool playerInitiated)
            => Engage(vessel, target, playerInitiated,
                new HardDockingDestination(IntVec3.Invalid));

        internal bool EngageFleet(ShipBase ship, SpaceObject target, Vector2? point)
        {
            if (ship.HardDockingExecutor == null || target?.map == null) return false;
            return Engage(ship, CombatTarget.ForContainer(target, point), false,
                new HardDockingDestination(IntVec3.Invalid),
                ship.FleetCommand.FactsForCurrentNode());
        }

        internal bool EngageRoof(PawnSpaceflightShip ship, ShipBase target, IntVec3 cell)
        {
            if (!MechBoardingController.ValidLanding(ship.holder, target.Map, cell)) return false;
            var site = new PersonnelLandingSite(target.Map, cell, PersonnelAccessKind.RoofDeck);
            return Engage(ship, CombatTarget.ForShip(target.Identity), false,
                new HardDockingDestination(cell, site, HardDockingCompletion.Arrival));
        }

        internal bool ResumeFleetOrder(ShipBase ship)
        {
            FleetNodeFacts facts = ship.FleetCommand.nodeFacts;
            if (facts == null || facts.dockObjectId <= 0 || facts.stateId != ship.FleetCommand.activeStateId)
                return false;
            SpaceObject target = universe.ObjectById(facts.dockObjectId);
            if (target?.IsArchived == true) return true;
            if (target?.map != null && target.map != ship.Map)
            {
                var plan = facts.dockRotation.IsValid ? new LandingApproachController.DockingPlan(
                    PilotTarget.Of(ship), target, facts.sourceRoot, facts.dockCell, facts.dockRotation) : null;
                var destination = new HardDockingDestination(facts.dockCell, plan, HardDockingCompletion.Arrival);
                if (ship.HardDockingExecutor?.TargetStillValid(target, destination) == true &&
                    Engage(ship, CombatTarget.ForContainer(target), false, destination, facts))
                    return true;
            }
            facts.dockObjectId = 0;
            return false;
        }

        internal void CancelFleetOrder(ShipBase ship)
        {
            SpaceObject own = universe.FrameOf(ship.Map);
            if (own != null && active.TryGetValue(own.objectId, out Operation operation)
                && operation.fleetOrder != null && operation.executor.Vessel.Identity == ship.Identity)
                Cancel(own);
        }

        internal void ReleaseFleetRepresentation(ShipBase ship)
        {
            SpaceObject source = universe.FrameOf(ship.Map);
            if (source != null && active.TryGetValue(source.objectId, out Operation operation)
                && operation.fleetOrder != null && operation.executor.Vessel.Identity == ship.Identity)
                ReleaseArrival(source, operation, source.objectId, keepDestination: true);
        }

        private bool Engage(ShipBase vessel, CombatTarget target, bool playerInitiated,
            HardDockingDestination destination, FleetNodeFacts fleetOrder = null)
        {
            IHardDockingExecutor executor = vessel?.HardDockingExecutor;
            SpaceObject source = vessel?.Map != null ? universe.FrameOf(vessel.Map) : null;
            if (executor == null || BlockReasonKey(vessel, source, playerInitiated) != null
                || !target.TryResolve(universe, out var resolved)
                || resolved.Container == null || resolved.Container == source)
                return false;
            if (!destination.cell.IsValid)
            {
                Vector2 point = target.MapPoint ?? SpaceTransform.UniverseToMapPoint(
                    resolved.Container, resolved.Container.map, resolved.Pose.position);
                bool selected = fleetOrder == null
                    ? executor.TryResolveTarget(resolved.Container, point, out destination)
                    : vessel.TryResolveFleetDock(universe, resolved.Container, point, out destination);
                if (!selected) return false;
            }
            HardDockingCompletion completion = destination.completion ?? executor.Completion;
            if (completion == HardDockingCompletion.Arrival)
                target = CombatTarget.ForContainer(resolved.Container,
                    new Vector2(destination.cell.x + .5f, destination.cell.z + .5f));
            universe.Autopilot.Detach(DriveSubject.Of(PilotTarget.Of(vessel)), "hard docking intercept");
            if (universe.Pilot.PilotedTarget(universe).Identity == vessel.Identity)
                universe.Pilot.Exit(universe);
            var operation = new Operation
            {
                executor = executor,
                target = target,
                sourceVersion = source.RepresentationVersion,
                targetId = resolved.Container.objectId,
                targetVersion = resolved.Container.RepresentationVersion,
                destination = destination,
                captureTether = executor.CaptureTether,
                completion = completion
            };
            if (operation.captureTether != null)
            {
                operation.captureToken = nextCaptureToken++;
                if (nextCaptureToken <= 0) nextCaptureToken = 1;
            }
            bool engaged = operation.completion == HardDockingCompletion.Collision
                ? universe.Projectiles.AdoptHardDocker(source, executor, target)
                : EngageArrival(source, operation);
            if (!engaged) return false;
            active[source.objectId] = operation;
            if (fleetOrder != null && completion == HardDockingCompletion.Arrival)
            {
                var plan = destination.state as LandingApproachController.DockingPlan;
                fleetOrder.dockObjectId = resolved.Container.objectId;
                fleetOrder.dockCell = destination.cell;
                fleetOrder.dockRotation = plan?.landingRotation ?? Rot4.Invalid;
                fleetOrder.sourceRoot = plan?.sourceRoot ?? IntVec3.Invalid;
                operation.fleetOrder = fleetOrder;
            }
            if (operation.completion == HardDockingCompletion.Arrival)
                executor.NotifyHardDockingActive(true);
            if (vessel is not PawnSpaceflightShip mech || mech.holder.boarding == null)
                Messages.Message("DeltaV_HardDockEngaged".Translate(resolved.Container.label),
                    MessageTypeDefOf.NeutralEvent, false);
            return true;
        }

        private bool EngageArrival(SpaceObject source, Operation operation)
        {
            DriveSubject subject = DriveSubject.Of(operation.executor.Vessel);
            operation.reference = _ => operation.target.TryResolve(universe, out var resolved)
                ? resolved.Pose : source.pose;
            universe.Autopilot.NavigateToReference(subject, operation.reference,
                () => ArrivalValid(source, operation),
                () => CompleteArrival(source.objectId, operation),
                _ =>
                {
                    if (active.TryGetValue(source.objectId, out Operation current) && current == operation)
                        Cancel(source);
                },
                arrivalVelocityTolerance: operation.executor.ArrivalVelocityTolerance,
                arrivalApproachSpeed: operation.executor.ArrivalApproachSpeed);
            return universe.Autopilot.IsFollowing(subject, operation.reference);
        }

        private bool ArrivalValid(SpaceObject source, Operation operation)
        {
            return universe.ObjectById(source.objectId) == source
                && source.RepresentationVersion == operation.sourceVersion
                && universe.ObjectById(operation.targetId) is SpaceObject target
                && target.RepresentationVersion == operation.targetVersion
                && operation.executor.ValidFor(source)
                && operation.executor.TargetStillValid(target, operation.destination)
                && operation.target.TryResolve(universe, out var resolved)
                && resolved.Container == target;
        }

        private void CompleteArrival(int sourceId, Operation expected)
        {
            if (!active.TryGetValue(sourceId, out Operation current) || current != expected) return;
            SpaceObject source = universe.ObjectById(sourceId);
            SpaceObject target = universe.ObjectById(expected.targetId);
            if (source == null || target == null || !ArrivalValid(source, expected))
            {
                Cancel(source);
                return;
            }
            Vector2 mapPoint = new Vector2(expected.destination.cell.x + .5f,
                expected.destination.cell.z + .5f);
            Vector2 local = SpaceTransform.MapToShipLocal(target.map, mapPoint);
            Vector3 point = SpaceTransform.RigidPointPose(target.pose, local, 0f).position;
            ReleaseArrival(source, expected);
            expected.executor.CompleteHardDocking(universe, new HardDockingContact(source, target,
                point, local, expected.destination));
        }

        internal void Cancel(SpaceObject source)
        {
            if (source == null) return;
            Cancel(source.objectId, source);
        }

        private void Cancel(int sourceId, SpaceObject source)
        {
            if (!active.TryGetValue(sourceId, out Operation operation)) return;
            if (operation.completion == HardDockingCompletion.Collision)
                universe.Projectiles.ReleaseHardDocker(source);
            else ReleaseArrival(source, operation, sourceId);
        }

        private void ReleaseArrival(SpaceObject source, Operation operation, int sourceId = 0,
            bool keepDestination = false)
        {
            if (sourceId == 0) sourceId = source?.objectId ?? 0;
            universe.Autopilot.DetachReference(DriveSubject.Of(operation.executor.Vessel),
                operation.reference);
            if (operation.captureToken > 0)
                universe.TractorLinks.CancelDocking(sourceId, operation.captureToken);
            if (active.TryGetValue(sourceId, out Operation current) && current == operation)
            {
                active.Remove(sourceId);
                if (!keepDestination && operation.fleetOrder != null) operation.fleetOrder.dockObjectId = 0;
            }
            operation.executor.NotifyHardDockingActive(false);
        }

        internal void NotifyReleased(int sourceId, IHardDockingExecutor executor)
        {
            if (active.TryGetValue(sourceId, out Operation current) && current.executor == executor)
                active.Remove(sourceId);
            executor?.NotifyHardDockingActive(false);
        }

        internal void NotifyContact(IHardDockingExecutor executor, SpaceObject source,
            SpaceObject target, Vector3 universePoint, Vector2 targetLocalPoint, IntVec3 targetCell)
        {
            if (executor == null || source == null || target == null) return;
            ReleaseForContact(source);
            executor.CompleteHardDocking(universe, new HardDockingContact(source, target,
                universePoint, targetLocalPoint, new HardDockingDestination(targetCell)));
        }

        private void ReleaseForContact(SpaceObject source)
        {
            universe.Projectiles.ReleaseHardDocker(source);
        }
    }
}
