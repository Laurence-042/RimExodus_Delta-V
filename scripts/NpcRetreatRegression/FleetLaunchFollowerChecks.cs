using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckPersonnelExitReservations()
    {
        MethodInfo reserveExit = typeof(JobDriver_FleetPersonnelExit).GetMethod(
            "TryMakePreToilReservations", BindingFlags.Instance | BindingFlags.Public);
        Check(reserveExit != null && !CollisionCalls(reserveExit)
                .Any(method => method.Name == "Reserve"),
            "personnel follower jobs do not exclusively reserve their shared transit exit cell");
    }

    static Map LaunchDeck(UniverseManager universe)
    {
        // CompRefuelable's static initializer creates only the command icon and fuel-bar graphics.
        new HarmonyLib.Harmony("DeltaV.Regression.FleetFuelGraphics").Patch(typeof(CompRefuelable).TypeInitializer,
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        Map map = FleetMap(universe, 49970).map;
        map.roofGrid = new RoofGrid(map);
        InitializeScalePocketTile(map);
        Find.World.components = new List<WorldComponent> {
            (WorldComponent_GravshipController)Raw(typeof(WorldComponent_GravshipController)) };
        AddTestConsole(map, Faction.OfPlayer, 49970);
        return map;
    }

    static CompSpaceShuttle LaunchableHull(Map map, int id)
    {
        var hull = AddTestHull(map, Faction.OfPlayer, id);
        hull.ShuttleProps.virtualThrusters = new List<ShuttleThrusterConfig> {
            new ShuttleThrusterConfig { force = Vector2.right * 100f } };
        var fuel = new CompRefuelable { props = new CompProperties_Refuelable { fuelCapacity = 50f } };
        Set(fuel, "fuel", 10f);
        AddFixtureComponents(hull.parent, fuel,
            new CompTransporter { props = new CompProperties_Transporter(), groupID = id },
            new CompLaunchable { props = new CompProperties_Launchable { minFuelCost = 1f } });
        return hull;
    }

    static void CheckFleetLaunchGate(UniverseManager universe)
    {
        Map map = LaunchDeck(universe);
        var leader = LaunchableHull(map, 49971);
        var fuel = leader.parent.GetComp<CompRefuelable>();
        Set(fuel, "fuel", 0f);
        Check(!universe.ShipTransitions.CanDepart(leader.Vessel).Accepted, "empty shuttle fails the departure gate");
        Set(fuel, "fuel", 10f);
        int events = 0;
        using var subscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, leader.Vessel.Identity, _ => events++);
        Check(universe.Shuttles.Launch((Building)leader.parent) && events == 1,
            "fueled shuttle passes the departure gate and publishes once");
        Check(!universe.Shuttles.Launch((Building)leader.parent) && events == 1,
            "an accepted launch waiting for its map transaction cannot broadcast twice");
    }

    static void CheckFleetLaunchFollowers(UniverseManager universe)
    {
        var faction = Faction.OfPlayer;
        Map map = LaunchDeck(universe);
        var leader = LaunchableHull(map, 49971);
        var child = LaunchableHull(map, 49972);
        var grandchild = LaunchableHull(map, 49973);
        ShipStructureChanges.Notify(map);
        universe.Fleets.RebuildAndValidate();
        Check(universe.Fleets.Attach(faction, leader.Vessel.Identity, child.Vessel.Identity).Accepted
            && universe.Fleets.Attach(faction, child.Vessel.Identity, grandchild.Vessel.Identity).Accepted,
            "launch follower fixture stores a nested direct-child tree");
        foreach (CompSpaceShuttle follower in new[] { child, grandchild })
        {
            follower.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            follower.fleetCommand.EnsureBehavior();
            follower.fleetCommand.behavior.State(follower.fleetCommand.activeStateId)
                .config.launch = FleetLaunchMode.FollowLeaderLaunch;
            follower.fleetCommand.Touch();
        }
        universe.Fleets.RebuildAndValidate();
        var queued = (HashSet<DriveSubject>)typeof(FleetDroneService)
            .GetField("queued", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(universe.FleetDrones);

        FleetBehaviorState node = child.fleetCommand.behavior.State(child.fleetCommand.activeStateId);
        node.config.launch = FleetLaunchMode.None;
        child.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, leader.Vessel.Identity);
        Check(node.transitions.Count == 0 && queued.Count == 0 && child.fleetCommand.activeStateId == node.id,
            "a parked follower ignores launch with no launch option or outgoing edges");
        node.config.launch = FleetLaunchMode.FollowLeaderLaunch;
        child.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        var rootEvents = new List<FleetEventEnvelope>();
        var childEvents = new List<FleetEventEnvelope>();
        using var rootSubscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, leader.Vessel.Identity, rootEvents.Add);
        using var childSubscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, child.Vessel.Identity, childEvents.Add);
        Check(universe.Shuttles.Launch((Building)leader.parent) && rootEvents.Count == 1
            && queued.SetEquals(new[] { child.Vessel.Identity }) && childEvents.Count == 0
            && child.fleetCommand.activeStateId == node.id,
            "accepted root launch reaches its direct follower on the same node");
        universe.FleetDrones.Tick();
        Check(childEvents.Count == 1 && childEvents[0].causeEventId == rootEvents[0].eventId
            && childEvents[0].traceId == rootEvents[0].traceId
            && queued.SetEquals(new[] { grandchild.Vessel.Identity }),
            "the child's successful launch gate publishes its own request to the grandchild");

        grandchild.Vessel.Control.Select(PlayerAutoTaskKind.Drift);
        grandchild.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.FleetDrones.Reset();
        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity);
        Check(queued.Count == 0,
            "disabled automatic behavior does not respond to a leader launch request");
    }
}
