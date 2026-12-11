using DeltaV;
using HarmonyLib;
using RimWorld;
using Verse;
using UnityEngine;

internal static partial class Program
{
    static void CheckBomberDenseAttack(UniverseManager universe, Faction player, Faction hostile, int count,
        bool mirrored = false, bool reverseOrder = false, bool progressOnly = false)
    {
        var patch = new Harmony("DeltaV.Regression.BomberDense");
        patch.Patch(AccessTools.Method(typeof(Building), nameof(Building.DeSpawn)),
            prefix: new HarmonyMethod(typeof(Program), nameof(DespawnHangarFixture)));
        try { RunHeavyDroneSorties(universe, player, hostile, false, false, movingCarrier: true, denseCount: count,
            mirrored: mirrored, reverseOrder: reverseOrder, progressOnly: progressOnly); }
        finally { patch.UnpatchAll(patch.Id); }
    }

    static void CheckBomberPassProgress(UniverseManager universe, CompEscortDrone drone, ManeuverMotionObject enemy)
    {
        var ship = drone.Vessel;
        var own = universe.FrameForShip(ship);
        var control = universe.Controls.ForFleetCommand(ship);
        var handle = CombatTarget.ForShip(enemy.member.Identity);
        control.FireControl.AdoptFleetTarget(handle);
        control.AutoManeuver.Decide(ship, own, handle, false, false);
        var planner = (BomberAttackPlanner)control.AutoManeuver.PlannerFor(ship);
        float clearance = ShipFireControl.HullRadius(ship) + ShipFireControl.HullRadius(enemy.member) + 8f;
        own.TryGetDrive(ship.Identity, out var drive);
        Check(planner.Plan(own, enemy.pose, clearance, drive, out var original) && planner.TryPass(out _),
            "progress fixture obtains an executable crossing");
        planner.TryPass(out var committed);
        var sourceBefore = own.pose;
        var enemyBefore = enemy.pose;
        var weapon = drone.parent.GetComp<CompSpaceWeapon>();
        int rounds = drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount;
        bool reachable = false;
        for (int i = 1; i <= 3; i++)
        {
            float seconds = (committed.enter - original.startTick + (committed.end - committed.enter) * i / 4f) / 60f;
            reachable |= control.FireControl.CanBombAt(weapon, original.flightPath.PoseAt(seconds), handle, seconds);
        }
        Check(reachable && own.pose.position == sourceBefore.position && own.pose.velocity == sourceBefore.velocity
            && enemy.pose.position == enemyBefore.position && enemy.pose.velocity == enemyBefore.velocity
            && drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount == rounds && control.FireControl.Target == handle,
            "window preview shares fire rules without moving bodies, changing targets or consuming ammunition");
        int update = committed.end - 50;
        own.pose = original.flightPath.PoseAt((update - original.startTick) / 60f);
        Set(Find.TickManager, "ticksGameInt", update);
        enemy.pose.position = OrbitSphere.Move(enemy.pose.position, new Vector2(3.17f, 0f));
        Check(planner.Plan(own, enemy.pose, clearance, drive, out var repaired) && planner.TryPass(out _),
            "target drift updates an active crossing");
        planner.TryPass(out var after);
        Check(after.enter == committed.enter && after.end == committed.end,
            "3.17-cell drift with 0.83 seconds left never restarts the approach clock");
        repaired.Sample((update - repaired.startTick) / 60f, out var position, out var velocity, out _, out _);
        Check(OrbitSphere.ArcCells(position, own.pose.position) < .02f && (velocity - own.pose.velocity).magnitude < .02f,
            "crossing correction preserves actual position and velocity");
        for (int i = 0; i < 4; i++)
        {
            repaired.Sample((update - repaired.startTick) / 60f + .2f * i, out _, out velocity, out _, out _);
            Check(velocity.magnitude >= Mathf.Max(5f, own.pose.velocity.magnitude * .7f), "crossing retains nonzero speed");
        }
        enemy.pose.position = OrbitSphere.Move(enemy.pose.position, new Vector2(100f, 100f));
        Set(Find.TickManager, "ticksGameInt", update + 30);
        own.pose = repaired.flightPath.PoseAt((update + 30 - repaired.startTick) / 60f);
        planner.Plan(own, enemy.pose, clearance, drive, out var missed);
        planner.TryPass(out after);
        Check(after.end == committed.end && !missed.holdCurrent,
            "unreachable target update keeps crossing instead of waiting for a shot");
        missed.Sample((update + 30 - missed.startTick) / 60f + 1f, out _, out velocity, out _, out _);
        Check(velocity.magnitude > 5f, "missed window extrapolates at nonzero departure speed");
        control.AutoManeuver.Decide(ship, own,
            CombatTarget.ForShip(enemy.member.Identity, enemy.member.Anchor.thingIDNumber), false, false);
        Check(!planner.TryPass(out _), "retargeting releases the old crossing commitment");
        control.AutoManeuver.Clear(ship);
        Check(!control.AutoManeuver.TryBomberPass(out _, out _) && !universe.Autopilot.IsCombatOrbit(ship.Identity),
            "cancellation releases both the published path and MPC attack reference");
    }

    static void CheckBomberPairFireSafety(UniverseManager universe, System.Collections.Generic.List<CompEscortDrone> drones, SpaceObject enemy)
    {
        bool Clear(CompEscortDrone drone)
        {
            var weapon = drone.parent.GetComp<CompSpaceWeapon>();
            var source = universe.FrameForShip(drone.Vessel);
            return ShipFireSafety.ClearAutomaticAllies(universe, drone.Vessel,
                SpaceWeaponService.AimInfo(weapon, source).MuzzleDirection, enemy.pose.direction,
                passesFleet: weapon.WeaponProps.topTurret);
        }
        var member = drones[1].Vessel;
        var leader = universe.Fleets.RootOf(member.Identity);
        Check(drones.TrueForAll(Clear), "both top mounts pass their carrier and overlapping fleetmate");
        Check(universe.Fleets.Detach(member.Faction, member.Identity).Accepted
            && drones.TrueForAll(drone => !Clear(drone)), "different friendly fleets block both shots");
        Check(universe.Fleets.Attach(member.Faction, leader, member.Identity).Accepted && drones.TrueForAll(Clear),
            "rejoining restores the firing lanes for the sortie");
    }
}
