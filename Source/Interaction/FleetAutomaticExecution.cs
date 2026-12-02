using UnityEngine;
using Verse;

namespace DeltaV
{
    internal static class FleetAutomaticExecution
    {
        internal static void Apply(UniverseManager universe, ShipController controller, FleetBehaviorState state,
            bool hostile, DriveSubject threat, FleetEventEnvelope cause)
        {
            ShipBase ship = controller.Runtime.Vessel;
            if (universe == null || !ship.IsValid || state?.config == null) return;
            if (!ShipControlService.FleetSelected(ship)) return;
            FleetBehaviorConfig config = state.config;
            if (!ship.HasActiveRepresentation || !ship.CanDriveIn(universe.FrameOf(ship.Map)))
            {
                if (config.launch == FleetLaunchMode.LaunchImmediately) controller.RequestFleetLaunch(cause);
                return;
            }
            SpaceObject own = universe.FrameOf(ship.Map);
            SpacePose? holdPose = null;
            if (config.movement == FleetMovementMode.Stay && own != null)
            {
                FleetNodeFacts facts = ship.FleetCommand.FactsForCurrentNode();
                if (!facts.hasHoldPose)
                {
                    facts.holdPose = own.pose;
                    facts.hasHoldPose = true;
                }
                holdPose = facts.holdPose;
            }
            if (universe.HardDocking.IsActive(own) || universe.HardDocking.ResumeFleetOrder(ship))
            {
                universe.FleetMining.Release(ship.Identity);
                universe.FleetMining.ReleaseCollection(ship.Identity);
                universe.FleetPlanner.Clear(ship.Identity);
                return;
            }
            DriveSubject leader = universe.Fleets.TryGetParent(ship.Identity, out DriveSubject parent)
                ? parent : default;
            SpaceObject collectionTarget = config.collection == FleetCollectionMode.CollectMatchingCargo
                ? config.collectionTarget.ResolveObject(universe, ship.Identity, leader) : null;
            if (config.collection == FleetCollectionMode.CollectMatchingCargo)
                universe.FleetMining.SetCollection(ship.Identity, config.cargoFilter,
                    collectionTarget, config.collectionTargetDistance);
            else universe.FleetMining.ReleaseCollection(ship.Identity);
            string winner = "movement";

            if (config.docking == FleetDockingMode.DockImmediately
                && config.dockingTarget.ResolveObject(universe, ship.Identity, leader)
                    is SpaceObject dockingTarget
                && own != null && dockingTarget != own
                && universe.HardDocking.EngageFleet(ship, dockingTarget, null))
            {
                LogIntent(ship, state, "docking", cause);
                return;
            }
            if (hostile && config.hostileResponse is not (FleetHostileResponse.Ignore
                or FleetHostileResponse.CoordinateWithLeader))
            {
                SpaceObject hostileTarget = config.hostileResponse is FleetHostileResponse.PursueIndependently
                    or FleetHostileResponse.DockToTarget
                    ? config.hostileTarget.ResolveObject(universe, ship.Identity, leader) : null;
                if (ApplyHostile(universe, ship, own, hostileTarget, threat,
                    config.hostileResponse, config.hostileTargetDistance))
                {
                    LogIntent(ship, state, "hostile", cause);
                    return;
                }
            }
            if (universe.FleetPlanner.TryApplyManeuver(ship))
            {
                LogIntent(ship, state, "strategy-maneuver", cause);
                return;
            }

            SpaceObject movementTarget = config.movement is FleetMovementMode.FollowTarget
                or FleetMovementMode.SeekNearestMatchingTarget
                ? config.movementTarget.ResolveObject(universe, ship.Identity, leader) : null;
            ApplyMovement(universe, ship, own, movementTarget, config, holdPose);
            LogIntent(ship, state, winner, cause);
        }

        private static bool ApplyHostile(UniverseManager universe, ShipBase ship, SpaceObject own,
            SpaceObject configuredTarget, DriveSubject threat, FleetHostileResponse response,
            float maximumDistance)
        {
            SpaceObject threatObject = threat.Resolve(universe);
            switch (response)
            {
                case FleetHostileResponse.DockToTarget:
                    return configuredTarget != null && universe.HardDocking.EngageFleet(ship, configuredTarget, null);
                case FleetHostileResponse.Flee:
                    if (own == null || threatObject == null) return false;
                    Vector2 away = -OrbitSphere.Offset(own.pose.position, threatObject.pose.position).normalized;
                    if (away.sqrMagnitude < .001f) away = Vector2.right;
                    universe.Autopilot.FlyTo(DriveSubject.Of(ship),
                        OrbitSphere.Move(own.pose.position, away * 120f), own.pose.angle,
                        allowVoidThrust: false, playerInitiated: false);
                    return true;
                case FleetHostileResponse.PursueIndependently:
                    if (threatObject == null) return false;
                    if (configuredTarget != null && maximumDistance > 0f
                        && OrbitSphere.ArcCells(configuredTarget.pose.position,
                            threatObject.pose.position) > maximumDistance) return false;
                    universe.Autopilot.TrackTo(DriveSubject.Of(ship), threatObject, Vector2.zero, 0f,
                        allowVoidThrust: false, playerInitiated: false);
                    return true;
                default:
                    return false;
            }
        }

        private static void ApplyMovement(UniverseManager universe, ShipBase ship, SpaceObject own,
            SpaceObject target, FleetBehaviorConfig config, SpacePose? holdPose)
        {
            if (own == null) return;
            if (config.movement != FleetMovementMode.SeekNearestMatchingTarget)
                universe.FleetMining.Release(ship.Identity);
            switch (config.movement)
            {
                case FleetMovementMode.Stay:
                    universe.FleetFormation.Release(ship.Identity);
                    SpacePose anchor = holdPose ?? own.pose;
                    universe.Autopilot.FlyTo(DriveSubject.Of(ship), anchor.position, anchor.angle,
                        allowVoidThrust: false, playerInitiated: false);
                    break;
                case FleetMovementMode.FollowTarget:
                    if (target != null && target != own)
                    {
                        if (config.movementTarget?.kind == FleetTargetSelectorKind.Leader)
                            universe.FleetFormation.Follow(ship, target);
                        else
                        {
                            universe.FleetFormation.Release(ship.Identity);
                            universe.Autopilot.TrackTo(DriveSubject.Of(ship), target,
                                Vector2.zero, 0f, allowVoidThrust: false, playerInitiated: false);
                        }
                    }
                    else universe.FleetFormation.Release(ship.Identity);
                    break;
                case FleetMovementMode.SeekNearestMatchingTarget:
                    universe.FleetFormation.Release(ship.Identity);
                    bool collecting = config.collection == FleetCollectionMode.CollectMatchingCargo;
                    SpaceObject nearest = universe.FleetMining.Acquire(ship, config.objectFilter,
                        target, config.movementTargetDistance, reserve: collecting);
                    if (nearest != null)
                    {
                        universe.Autopilot.TrackTo(DriveSubject.Of(ship), nearest, Vector2.zero, 0f,
                            allowVoidThrust: false, playerInitiated: false);
                        if (config.collection == FleetCollectionMode.CollectMatchingCargo)
                            universe.Controls.ExistingFor(ship)?.FireControl
                                .AdoptFleetTarget(CombatTarget.ForContainer(nearest));
                    }
                    break;
            }
        }

        private static void LogIntent(ShipBase ship, FleetBehaviorState state, string winner,
            FleetEventEnvelope cause)
        {
            if (!DeltaVLog.Enabled(DeltaVLogModule.Fleet)) return;
            DeltaVLog.Message(DeltaVLogModule.Fleet,
                $"intent trace={cause.traceId} cause={cause.eventId} subject={ship.Identity} state={state.id} winner={winner}");
        }
    }
}
