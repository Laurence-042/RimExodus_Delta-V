using RimWorld;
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
            DriveSubject leader = universe.Fleets.TryGetParent(ship.Identity, out DriveSubject parent)
                ? parent : default;
            if (config.hostileResponse == FleetHostileResponse.Flee)
            {
                hostile = TryDetectThreat(universe, ship, own, config, out DriveSubject detected);
                threat = hostile ? detected : default;
                universe.Fleets.NotifyThreat(ship.Identity, threat);
            }
            bool withdrawing = config.docking == FleetDockingMode.DockImmediately
                || hostile && config.hostileResponse == FleetHostileResponse.Flee;
            bool boarder = ship is PawnSpaceflightShip { holder.CanBoard: true };
            PawnSpaceflightShip boardingMech = boarder ? (PawnSpaceflightShip)ship : null;
            if (withdrawing && boardingMech?.holder.boarding != null)
                universe.Boarders.Cancel(boardingMech.holder);
            if (!ship.HasActiveRepresentation || !ship.CanDriveIn(own))
            {
                if (config.launch == FleetLaunchMode.LaunchImmediately) controller.RequestFleetLaunch(cause);
                return;
            }
            // 同步火力由主舰的瞄准会话执行；这里只保持武装，不覆盖其目标。
            if (universe.FleetPlanner.TryGetFireCommand(ship.Identity, out var manual) && manual.Synchronized)
            {
                if (controller is NpcShipController manualNpc) SetArmed(ship, manualNpc, true);
                return;
            }
            // 机械体登舰必须早于硬对接/停靠早退运行：接近本身就是一次硬对接。
            // 已有登舰单继续执行；Ignore 只阻止新目标采集，不取消显式任务。
            bool keepBoarding = boardingMech?.holder.boarding != null;
            if (boarder && !withdrawing
                && (keepBoarding || config.hostileResponse == FleetHostileResponse.CoordinateWithLeader)
                && TryPursue(universe, controller, ship, own, leader, config, allowBoarding: true))
            {
                LogIntent(ship, state, "hostile", cause);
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
            if (!boarder && config.hostileResponse == FleetHostileResponse.CoordinateWithLeader
                && TryPursue(universe, controller, ship, own, leader, config, allowBoarding: false))
            {
                LogIntent(ship, state, "hostile", cause);
                return;
            }
            // 到达这里说明本节点没有在 pursue（Ignore／Flee／停靠或没有合法目标），
            // 释放上一节点的火控与机动，避免切换策略后仍保留旧目标。
            ClearCombat(controller, ship);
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

        /// <summary>
        /// 追击节点的执行器分派：主舰有火力指派时用指派，否则由本船执行器自主采集
        /// （无主舰的 CoordinateWithLeader 退化为自主追击）。
        /// </summary>
        private static bool TryPursue(UniverseManager universe, ShipController controller, ShipBase ship,
            SpaceObject own, DriveSubject leader, FleetBehaviorConfig config, bool allowBoarding)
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
                    // 无主舰时没有距离锚点：不设偏好距离，仍按本船执行器自主追击。
                    ShipBase anchor = selector.kind == FleetTargetSelectorKind.Self
                        ? ship : ShipRegistry.ShipByIdentity(leader);
                    if (anchor?.IsValid == true)
                        range = (ShipRegistry.ShipPose(anchor).position, config.hostileTargetDistance);
                }
            }
            CombatTarget assigned = default;
            FleetPlanner.AttackMember attack = null;
            // 已在登舰中的机械体继续执行自己的登舰单，不被主舰火力指挥饿死。
            bool keepBoarding = ship is PawnSpaceflightShip { holder.boarding: not null };
            if (!keepBoarding && FleetPlanner.LeaderControlsFire(ShipRegistry.ShipByIdentity(leader)))
            {
                bool issued = universe.FleetPlanner.TryGetFireCommand(ship.Identity, out var command);
                if (issued && command.Synchronized)
                {
                    universe.Fleets.NotifyThreat(ship.Identity, default);
                    return false;
                }
                if (!issued
                    || !command.Target.TryResolve(universe, out var enemy)
                    || !ShipFireControl.CandidateValid(ship, own, enemy.Container, enemy.Ship))
                {
                    universe.FleetPlanner.Clear(ship.Identity);
                    universe.Fleets.NotifyThreat(ship.Identity, default);
                    return false;
                }
                assigned = command.Target;
                attack = universe.FleetPlanner.AttackFor(ship.Identity);
            }
            else if (!keepBoarding) universe.FleetPlanner.Clear(ship.Identity);
            if (!ship.TryEngage(universe, controller, own, pursue: true,
                new ShipBase.EngageRequest(assigned, allowBoarding: allowBoarding, playerInitiated: false,
                    preferredRange: range, fleetAttack: attack, ordered: assigned.HasLock)))
            {
                universe.Fleets.NotifyThreat(ship.Identity, default);
                return false;
            }
            DriveSubject hostile = ship is PawnSpaceflightShip mech && mech.holder.boarding != null
                ? mech.holder.boarding.Target
                : controller.FireControl.Target.Kind == CombatTargetKind.Ship ? controller.FireControl.Target.Ship
                : controller.FireControl.Target.TryResolve(universe, out var resolved)
                    ? resolved.Container?.PrimaryDriver ?? default : default;
            universe.Fleets.NotifyThreat(ship.Identity, hostile);
            SetArmed(ship, npc, true);
            return true;
        }

        /// <summary>Flee 节点按配置距离探测最近敌舰；不依赖受击或追击事件。</summary>
        private static bool TryDetectThreat(UniverseManager universe, ShipBase ship, SpaceObject own,
            FleetBehaviorConfig config, out DriveSubject threat)
        {
            threat = default;
            if (own == null || ship?.Faction == null) return false;
            float best = config.fleeTriggerDistance > 0f ? config.fleeTriggerDistance
                : DeltaVMod.CurrentSettings.poiActiveRadius + 100f;
            foreach (SpaceObject container in universe.objects)
                foreach (ShipBase candidate in ShipFireControl.Candidates(ship, own, container))
                {
                    SpaceObject frame = universe.FrameForShip(candidate);
                    if (frame == null) continue;
                    float distance = OrbitSphere.ArcCells(own.pose.position, frame.pose.position);
                    if (distance > best) continue;
                    best = distance;
                    threat = candidate.Identity;
                }
            return threat.key > 0;
        }

        private static void SetArmed(ShipBase ship, NpcShipController npc, bool armed)
        {
            if (ship.Faction != null && ship.Faction != Faction.OfPlayer)
            {
                // 武装状态只在首次追击时打开；空闲时只释放火控与机动，避免反复断供。
                if (armed) npc.SetNpcCombatReady(true);
                else npc.SetCombatReady(false);
            }
            else npc.SetCombatReady(armed);
        }

        private static void ClearCombat(ShipController controller, ShipBase ship)
        {
            if (controller is NpcShipController npc) SetArmed(ship, npc, false);
            else
            {
                controller.FireControl.Clear();
                controller.AutoManeuver.Clear(ship);
            }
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
