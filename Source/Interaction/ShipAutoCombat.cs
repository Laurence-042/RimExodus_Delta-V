using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>战术层只选择参考轨迹，出力由现有自动驾驶和 MPC 计算。</summary>
    internal sealed partial class ShipAutoManeuverControl
    {
        private readonly UniverseManager universe;
        private readonly DriveSubject ownerId;
        private ShipAttackPlanner attackPlanner;
        private CombatTarget anchorTarget;
        private FleetPlanner.AttackMember fleetAttack;
        private EngagementCandidate appliedSlot;
        private (Vector3 center, float radius)? preferredRange;
        internal CompSpaceWeapon FixedAimWeapon { get; private set; }
        internal Thing FixedAimPart { get; private set; }
        private CombatTarget fixedAimTarget;
        internal FixedWeaponAim? SharedFixedAim { get; private set; }

        internal ShipAutoManeuverControl(UniverseManager universe, DriveSubject ownerId)
        {
            this.universe = universe;
            this.ownerId = ownerId;
            reposition = new CombatReposition(ownerId.key);
        }

        internal void InvalidateHullAvoidance()
        {
            nextPoseTick = nextTacticTick = 0;
            hasTactic = false;
            engagementResult = null;
            ClearFixedAim();
        }

        internal void DefaultCurveReference(ShipBase ship, out float clearance,
            out float fallbackDistance)
        {
            float ownRadius = ShipFireControl.HullRadius(ship);
            float enemyRadius = anchorTarget.TryResolve(universe, out var resolved)
                ? ShipFireControl.HullRadius(resolved.Ship) : ownRadius;
            clearance = ownRadius + enemyRadius + 8f;
            fallbackDistance = hasTactic ? attackPose.distance : anchorDistance > 0f ? anchorDistance : 100f;
        }

        internal void Decide(ShipBase ship, SpaceObject own, CombatTarget target,
            bool allowBoarding, bool playerInitiated, (Vector3 center, float radius)? preferredRange = null,
            FleetPlanner.AttackMember fleetAttack = null)
        {
            this.preferredRange = preferredRange;
            if (this.fleetAttack != fleetAttack)
            {
                this.fleetAttack = fleetAttack;
                appliedSlot = null;
                hasTactic = false;
            }
            if (ship?.IsValid != true || own == null) { Clear(ship); return; }
            if (!target.TryResolve(universe, out var resolved)
                || !ShipFireControl.CandidateValid(ship, own, resolved.Container, resolved.Ship))
            {
                Clear(ship); return;
            }
            bool bomber = ship.Anchor?.TryGetComp<CompEscortDrone>()?.Home != null;
            PlannerFor(ship);

            if (anchorTarget != target)
            {
                attackPlanner.Reset();
                nextTacticTick = 0;
                hasTactic = false;
                reposition.Reset();
                engagementResult = null;
                ClearFixedAim();
                turnDirection = 0;
                anchorDistance = OrbitSphere.ArcCells(ShipRegistry.ShipPose(ship).position,
                    resolved.Pose.position);
            }
            anchorTarget = target;
            offenseEnabled = !playerInitiated
                || ship.Combat?.fireControlMode == ShipFireControlMode.Automatic;
            Boarding = false;
            if (allowBoarding && universe.Shuttles.BoardingCraftOf(ship) != null
                && ship.Combat?.strategy?.npcBoardConditions is { Count: > 0 } board)
            {
                var facts = new CombatStrategyFacts(universe, ship, own);
                Boarding = ship.Combat.strategy.npcBoardMatchAny
                    ? board.Any(c => c?.Matches(facts.Context(resolved.Ship)) == true)
                    : board.All(c => c?.Matches(facts.Context(resolved.Ship)) == true);
            }
            float clearance = bomber
                ? ShipFireControl.HullRadius(ship) + ShipFireControl.HullRadius(resolved.Ship) + 8f
                : SpaceCollision.BoundsRadiusOf(own) + SpaceCollision.BoundsRadiusOf(resolved.Container) + 8f;
            universe.Autopilot.TrackOrbit(DriveSubject.Of(ship), SampleTarget,
                clearance, attackPlanner.Plan, playerInitiated);
        }

        internal void Clear(ShipBase ship)
        {
            if (DeltaVLog.Enabled(DeltaVLogModule.AI) && hasTactic)
                DeltaVLog.Message(DeltaVLogModule.AI, $"maneuver-clear tick={Find.TickManager.TicksGame} ship={ownerId} "
                    + $"target={anchorTarget.Ship} {UniverseManager.MapTag(ship?.Map)}");
            lastAiDecisionState = null;
            if (ship?.IsValid == true && universe.Autopilot.IsCombatOrbit(DriveSubject.Of(ship)))
                universe.Autopilot.Detach(DriveSubject.Of(ship), "combat target lost");
            anchorTarget = default;
            attackPlanner?.Reset();
            preferredRange = null;
            fleetAttack = null; appliedSlot = null;
            nextTacticTick = nextPoseTick = 0;
            hasTactic = false;
            tacticIntent = default;
            tacticDriveVersion = tacticStructureVersion = -1;
            tacticDrive = null;
            activeRule = null;
            engagementResult = null;
            ClearFixedAim();
            anchorDistance = 0f;
            turnDirection = 0;
            Boarding = false;
        }

        internal ShipAttackPlanner PlannerFor(ShipBase ship)
        {
            bool bomber = ship.Anchor?.TryGetComp<CompEscortDrone>()?.Home != null;
            if (attackPlanner == null || bomber != (attackPlanner is BomberAttackPlanner))
                attackPlanner = bomber ? new BomberAttackPlanner(universe, ownerId)
                    : new FoundationAttackPlanner(PlanTacticTrajectory);
            return attackPlanner;
        }

        internal bool TryBomberPass(out CombatTarget target, out BomberPass pass)
        {
            target = anchorTarget; pass = default;
            return universe.Autopilot.IsCombatOrbit(ownerId) && attackPlanner is BomberAttackPlanner bomber
                && bomber.TryPass(out pass);
        }

        private void ClearFixedAim()
        {
            FixedAimWeapon = null;
            FixedAimPart = null;
            fixedAimTarget = default;
            SharedFixedAim = null;
        }

        private FixedWeaponAim? SolveFixedAim(ShipBase ship, SpaceObject own, SpacePose self,
            ShipFireControl control, int now)
        {
            var weapon = FixedAimWeapon;
            if (weapon == null) return null;
            if (control == null || !control.TryResolveFixedAim(ship, own, weapon, fixedAimTarget,
                FixedAimPart, out var resolved))
            {
                ClearFixedAim();
                return null;
            }
            using var timing = universe.Performance.Measure(PerformanceStage.WeaponAim);
            return SpaceWeaponBallistics.SolveFixedAim(ship, own, self, weapon, fixedAimTarget, resolved.Pose, now);
        }


        private bool SampleTarget(out SpacePose pose)
        {
            pose = default;
            ShipBase ship = ShipRegistry.ShipByIdentity(ownerId);
            if (ship?.IsValid != true || !anchorTarget.TryResolve(universe, out var resolved)
                || !ShipFireControl.CandidateValid(ship, universe.FrameForShip(ship),
                    resolved.Container, resolved.Ship)) return false;
            pose = resolved.Pose;
            return true;
        }
    }
}
