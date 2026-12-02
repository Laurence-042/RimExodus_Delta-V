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
    static void CheckFleetLaunchFollowers(UniverseManager universe, Faction faction)
    {
        MethodInfo reserveExit = typeof(JobDriver_FleetPersonnelExit).GetMethod(
            "TryMakePreToilReservations", BindingFlags.Instance | BindingFlags.Public);
        Check(reserveExit != null && !CollisionCalls(reserveExit)
                .Any(method => method.Name == "Reserve"),
            "personnel follower jobs do not exclusively reserve their shared transit exit cell");

        ThingDef oldConsoleDef = ThingDefOf.PilotConsole;
        FactionDef oldFactionDef = faction.def;
        FactionManager oldFactionManager = Find.World.factionManager;
        var worldComponents = Find.World.components;
        int initialTransitions = MapTransitionActions().Count;
        Map map = null;
        MapSpaceObject frame = null;
        try
        {
            faction.def = new FactionDef { isPlayer = true };
            Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
            Set(Find.World.factionManager, "ofPlayer", faction);
            ThingDefOf.PilotConsole = TestBuildingDef("fleetLaunchConsole");
            map = TestMap(49970);
            map.roofGrid = new RoofGrid(map);
            InitializeScalePocketTile(map);
            Find.World.components = new List<WorldComponent>(worldComponents ?? new List<WorldComponent>());
            if (Find.GravshipController == null)
                Find.World.components.Add((WorldComponent_GravshipController)Raw(typeof(WorldComponent_GravshipController)));
            frame = new MapSpaceObject(49970, map, new SpacePose(Vector3.forward, 0f));
            universe.objects.Add(frame);
            CompSpaceShuttle leader = AddTestHull(map, faction, 49971);
            CompSpaceShuttle child = AddTestHull(map, faction, 49972);
            CompSpaceShuttle grandchild = AddTestHull(map, faction, 49973);
            foreach (var hull in new[] { leader, child, grandchild })
            {
                hull.ShuttleProps.virtualThrusters = new List<ShuttleThrusterConfig> {
                    new ShuttleThrusterConfig { force = Vector2.right * 100f } };
                var fuel = new CompRefuelable { props = new CompProperties_Refuelable { fuelCapacity = 50f } };
                Set(fuel, "fuel", 10f);
                AddFixtureComponents(hull.parent, fuel,
                    new CompTransporter { props = new CompProperties_Transporter(), groupID = hull.parent.thingIDNumber },
                    new CompLaunchable { props = new CompProperties_Launchable { minFuelCost = 1f } });
            }
            ShipStructureChanges.Notify(map);
            universe.Fleets.RebuildAndValidate();
            Check(universe.Fleets.Attach(faction, leader.Vessel.Identity, child.Vessel.Identity).Accepted
                && universe.Fleets.Attach(faction, child.Vessel.Identity, grandchild.Vessel.Identity).Accepted,
                "launch follower fixture stores a nested direct-child tree");
            foreach (CompSpaceShuttle follower in new[] { child, grandchild })
            {
                follower.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
                follower.fleetCommand.EnsureBehavior();
                follower.fleetCommand.enabled = true;
                follower.fleetCommand.behavior.State(follower.fleetCommand.activeStateId)
                    .config.launch = FleetLaunchMode.FollowLeaderLaunch;
                follower.fleetCommand.Touch();
            }
            universe.Fleets.RebuildAndValidate();
            universe.FleetDrones.Reset();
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
            Check(!universe.Shuttles.Launch((Building)leader.parent) && rootEvents.Count == 1,
                "an accepted launch waiting for its map transaction cannot broadcast twice");
            universe.FleetDrones.Tick();
            Check(childEvents.Count == 1 && childEvents[0].causeEventId == rootEvents[0].eventId
                && childEvents[0].traceId == rootEvents[0].traceId
                && queued.SetEquals(new[] { grandchild.Vessel.Identity }),
                "the child's successful launch gate publishes its own request to the grandchild");

            grandchild.fleetCommand.enabled = false;
            grandchild.fleetCommand.Touch();
            universe.Fleets.RebuildAndValidate();
            universe.FleetDrones.Reset();
            universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity);
            Check(queued.Count == 0,
                "disabled automatic behavior does not respond to a leader launch request");
        }
        finally
        {
            universe.FleetDrones.Reset();
            universe.Shuttles.Reset();
            var transitions = MapTransitionActions();
            transitions.RemoveRange(initialTransitions, transitions.Count - initialTransitions);
            universe.Controls.Reset();
            if (frame != null) universe.objects.Remove(frame);
            if (map != null) Find.Maps.Remove(map);
            ThingDefOf.PilotConsole = oldConsoleDef;
            faction.def = oldFactionDef;
            Find.World.factionManager = oldFactionManager;
            Find.World.components = worldComponents;
            ShipRegistry.ClearCaches();
            universe.Fleets.RebuildAndValidate();
        }
    }
}
