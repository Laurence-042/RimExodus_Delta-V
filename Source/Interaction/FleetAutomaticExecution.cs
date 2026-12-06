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
            SpaceObject own = universe.FrameForShip(ship);
            if (ship is PawnSpaceflightShip responder && responder.holder.Responding)
            {
                if (!ship.HasActiveRepresentation) return;
                var order = responder.holder.boarding;
                if (config.docking != FleetDockingMode.DockImmediately
                    && config.hostileResponse == FleetHostileResponse.CoordinateWithLeader)
                {
                    order.phase = BoardingPhase.Approach;
                    universe.Boarders.Decide(controller, responder, false);
                    return;
                }
                if (order.phase != BoardingPhase.Maneuver)
                {
                    if (order.cell.IsValid) universe.HardDocking.Cancel(own);
                    order.cell = IntVec3.Invalid;
                    order.phase = BoardingPhase.Maneuver;
                    if (ship.Combat.orderedTarget?.Target.Ship == order.Target)
                        ship.Combat.orderedTarget = null;
                    if (controller is NpcShipController npcResponder) npcResponder.SetCombatReady(false);
                }
            }
            else if (ship is PawnSpaceflightShip mech && mech.holder.CanBoard)
            {
                bool withdrawing = config.docking == FleetDockingMode.DockImmediately
                    || hostile && config.hostileResponse == FleetHostileResponse.Flee;
                if (withdrawing && mech.holder.boarding != null) universe.Boarders.Cancel(mech.holder);
                else if (!withdrawing && ship.HasActiveRepresentation)
                {
                    var assigned = threat;
                    if (universe.FleetPlanner.TryGetFireCommand(ship.Identity, out var fire)
                        && fire.Target.Kind == CombatTargetKind.Ship) assigned = fire.Target.Ship;
                    bool engage = hostile && config.hostileResponse == FleetHostileResponse.CoordinateWithLeader
                        && assigned.key > 0 && !assigned.personnel;
                    if (universe.Boarders.Decide(controller, mech, engage, assigned)) return;
                }
            }
            if (!ship.HasActiveRepresentation || !ship.CanDriveIn(own))
            {
                if (config.launch == FleetLaunchMode.LaunchImmediately) controller.RequestFleetLaunch(cause);
                return;
            }
            if (config.docking == FleetDockingMode.DockImmediately && ship.TakeImmediateDockOrder(universe, controller))
            {
                LogIntent(ship, state, "vessel-docking", cause);
                return;
            }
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
                if (controller is NpcShipController docked) docked.SetCombatReady(false);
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
                if (controller is NpcShipController docking) docking.SetCombatReady(false);
                LogIntent(ship, state, "docking", cause);
                return;
            }
            if (config.hostileResponse == FleetHostileResponse.CoordinateWithLeader
                && TryPursue(universe, controller, ship, own, leader, config))
            {
                LogIntent(ship, state, "hostile", cause);
                return;
            }
            if (universe.Autopilot.IsCombatOrbit(ship.Identity))
            {
                if (controller is NpcShipController npc) npc.SetCombatReady(false);
                else controller.AutoManeuver.Clear(ship);
            }
            if (hostile && config.hostileResponse is not (FleetHostileResponse.Ignore
                or FleetHostileResponse.CoordinateWithLeader))
            {
                SpaceObject hostileTarget = config.hostileResponse == FleetHostileResponse.DockToTarget
                    ? config.hostileTarget.ResolveObject(universe, ship.Identity, leader) : null;
                if (ApplyHostile(universe, ship, own, hostileTarget, threat,
                    config.hostileResponse))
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

        private static bool TryPursue(UniverseManager universe, ShipController controller, ShipBase ship,
            SpaceObject own, DriveSubject leader, FleetBehaviorConfig config)
        {
            if (own == null || controller is not NpcShipController npc) return false;
            (Vector3 center, float radius)? range = null;
            if (config.hostileTargetDistance > 0f)
            {
                var selector = config.hostileTarget;
                if (selector.kind == FleetTargetSelectorKind.SpecificSpaceObject
                    && universe.ObjectById(selector.objectId) is SpaceObject specified)
                    range = (specified.pose.position, config.hostileTargetDistance);
                else
                {
                    ShipBase anchor = selector.kind == FleetTargetSelectorKind.Self
                        ? ship : ShipRegistry.ShipByIdentity(leader);
                    if (anchor?.IsValid != true) return false;
                    range = (ShipRegistry.ShipPose(anchor).position, config.hostileTargetDistance);
                }
            }
            CombatTarget target;
            FleetPlanner.AttackMember attack = null;
            if (FleetPlanner.LeaderControlsFire(ShipRegistry.ShipByIdentity(leader)))
            {
                bool issued = universe.FleetPlanner.TryGetFireCommand(ship.Identity, out var command);
                if (issued && command.Synchronized) return false;
                if (!issued
                    || !command.Target.TryResolve(universe, out var enemy)
                    || !ShipFireControl.CandidateValid(ship, own, enemy.Container, enemy.Ship))
                {
                    universe.FleetPlanner.Clear(ship.Identity);
                    return false;
                }
                target = command.Target;
                attack = universe.FleetPlanner.AttackFor(ship.Identity);
                controller.FireControl.AdoptFleetTarget(target);
            }
            else
            {
                universe.FleetPlanner.Clear(ship.Identity);
                controller.FireControl.Decide(ship, own);
                target = controller.FireControl.Target;
                if (!target.HasLock) return false;
            }
            controller.AutoManeuver.Decide(ship, own, target, allowBoarding: false,
                playerInitiated: false, preferredRange: range, fleetAttack: attack);
            npc.SetCombatReady(true);
            return true;
        }

        private static bool ApplyHostile(UniverseManager universe, ShipBase ship, SpaceObject own,
            SpaceObject configuredTarget, DriveSubject threat, FleetHostileResponse response)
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
