namespace DeltaV
{
    // Each controller owns one planner. Its only output is the common MPC reference.
    internal abstract class ShipAttackPlanner
    {
        internal abstract bool Plan(SpaceObject own, SpacePose target, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent);
        internal virtual void Reset() { }
        internal virtual bool PlanReturn(SpaceObject own, SpacePose port, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent) { intent = default; return true; }
        internal virtual void ResetReturn() { }
    }

    internal sealed class FoundationAttackPlanner : ShipAttackPlanner
    {
        private readonly CombatTrajectoryPlanner plan;

        internal FoundationAttackPlanner(CombatTrajectoryPlanner plan) => this.plan = plan;

        internal override bool Plan(SpaceObject own, SpacePose target, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent) =>
            plan(own, target, clearance, drive, out intent);
    }
}
