using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using RimWorld;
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
        Map map = null;
        MapSpaceObject frame = null;
        try
        {
            faction.def = new FactionDef { isPlayer = true };
            Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
            Set(Find.World.factionManager, "ofPlayer", faction);
            ThingDefOf.PilotConsole = TestBuildingDef("fleetLaunchConsole");
            map = TestMap(49970);
            frame = new MapSpaceObject(49970, map, new SpacePose(Vector3.forward, 0f));
            universe.objects.Add(frame);
            CompSpaceShuttle leader = AddTestHull(map, faction, 49971);
            CompSpaceShuttle child = AddTestHull(map, faction, 49972);
            CompSpaceShuttle grandchild = AddTestHull(map, faction, 49973);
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
            _ = universe.FleetLaunchFollowers;
            universe.FleetDrones.Reset();
            var queued = (HashSet<DriveSubject>)typeof(FleetDroneService)
                .GetField("queued", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(universe.FleetDrones);

            FleetEventEnvelope root = universe.FleetEvents.Publish(
                FleetEventKind.LaunchRequested, leader.Vessel.Identity);
            Check(queued.SetEquals(new[] { child.Vessel.Identity }),
                "one launch-request subscriber queues only the leader's direct follow-launch shuttle");
            universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity,
                traceId: root.traceId, causeEventId: root.eventId);
            Check(queued.SetEquals(new[] { child.Vessel.Identity, grandchild.Vessel.Identity }),
                "a child's accepted launch request naturally cascades to its own direct child");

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
            universe.Controls.Reset();
            if (frame != null) universe.objects.Remove(frame);
            if (map != null) Find.Maps.Remove(map);
            ThingDefOf.PilotConsole = oldConsoleDef;
            faction.def = oldFactionDef;
            Find.World.factionManager = oldFactionManager;
            ShipRegistry.ClearCaches();
            universe.Fleets.RebuildAndValidate();
        }
    }
}
