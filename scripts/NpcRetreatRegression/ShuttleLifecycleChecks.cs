using System;
using System.Collections.Generic;
using System.Linq;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static Dictionary<DriveSubject, ShipControlSlot> ControlSlots(UniverseManager universe) =>
        (Dictionary<DriveSubject, ShipControlSlot>)typeof(ShipControlService)
            .GetField("controlSlots", Private).GetValue(universe.Controls);

    // Legacy lifecycle checks consume the currently active entry. Keep that view derived
    // from the slot registry so they do not become a second model of control ownership.
    static Dictionary<DriveSubject, ShipController> Controllers(UniverseManager universe) =>
        ControlSlots(universe).ToDictionary(pair => pair.Key, pair => pair.Value.Active);

    static void UnspawnFixture(CompSpaceShuttle hull, Map map) =>
        RemoveFixtureBuilding((Building)hull.parent, map, () => hull.PostDeSpawn(map));

    static void SpawnFixture(CompSpaceShuttle hull, Map map)
    {
        PlaceFixtureBuilding((Building)hull.parent, map);
        Current.Game.GetComponent<UniverseManager>().Controls.For(hull.Vessel);
    }

    static void CheckShuttleLifecycle(UniverseManager universe, Faction player)
    {
        universe.Controls.Reset();
        var hostMap = TestMap(1400);
        var flightMap = TestMap(1401);
        var host = new MapSpaceObject(1400, hostMap, new SpacePose(Vector3.forward, 0));
        var flight = new MapSpaceObject(1401, flightMap, host.pose);
        universe.objects.Add(host);
        AddTestBuilding(hostMap, player, 1402, TestBuildingDef("host structure"), new EmptyComp());
        Check(!host.HasTag(SpaceObjectTag.Ship) && SubstructureOwnership.For(flightMap).SpawnedBuildingCount == 0,
            "lifecycle fixture warms the destination index before hull placement and registration");
        int revisionBeforeSpawn = ShipRegistry.LiveShipRevision;
        var hull = AddTestHull(hostMap, player, 1403);
        ShipStructureChanges.Notify(hostMap, building: (Building)hull.parent);
        universe.Controls.For(hull.Vessel);
        var identity = hull.Vessel.Identity;
        Check(host.HasTag(SpaceObjectTag.Ship) && ControlSlots(universe).ContainsKey(identity)
            && ShipRegistry.LiveShipRevision > revisionBeforeSpawn
            && ShipRegistry.AllLiveShips.Count(ship => ship.Identity == identity) == 1,
            "spawn reconciliation registers one authoritative live identity and invalidates prewarmed membership");
        ShipControlSlot controller = ControlSlots(universe)[identity];
        ShipControlRuntime runtime = controller.Runtime;
        hull.combat.weaponsArmed = true;
        hull.combat.fireControlMode = ShipFireControlMode.Manual;
        hull.combat.weaponGroupsMain = 8;
        var gun = new CompSpaceWeapon { parent = hull.parent, props = new CompProperties_SpaceWeapon() };
        AddFixtureComponents(hull.parent, gun);
        Check(hull.Vessel.Weapons.Single() == gun && !hull.Vessel.CanDriveIn(host),
            "parked ship retains intrinsic weapons and combat state without driving its host");
        var subject = identity.InContainer(host.objectId);
        int revisionBeforeDeparture = ShipRegistry.LiveShipRevision;
        UnspawnFixture(hull, hostMap);
        SpawnFixture(hull, flightMap);
        universe.RegisterObject(flight);
        Check(SubstructureOwnership.For(hostMap).SpawnedBuildingCount == 1
            && SubstructureOwnership.For(flightMap).SpawnedBuildingCount == 1
            && hull.Vessel.CanDriveIn(flight) && flight.PrimaryDriver == identity,
            "placement before registration updates the warmed index and immediately enables console-free flight");
        Call(universe, "RunFrameActions");
        Check(ReferenceEquals(ControlSlots(universe)[identity], controller)
            && ReferenceEquals(ControlSlots(universe)[identity].Runtime, runtime)
            && ShipRegistry.ShipByIdentity(identity).Map == flightMap && subject.Resolve(universe) == flight
            && ShipRegistry.LiveShipRevision > revisionBeforeDeparture
            && ShipRegistry.AllLiveShips.Count(ship => ship.Identity == identity && ship.Map == flightMap) == 1,
            "departure preserves control state while moving the single authoritative live identity to its new map");
        Check(!host.HasTag(SpaceObjectTag.Ship) && flight.InterceptionEligible
            && !host.Weapons.Any() && flight.Weapons.Single() == gun,
            "departure refreshes source and destination tags and weapon caches immediately");
        universe.Controls.ForgetMap(hostMap);
        Check(ReferenceEquals(ControlSlots(universe)[identity], controller),
            "old-map cleanup cannot evict the controller that already followed its ship");

        // Return through the same Comp lifecycle as Gravship placement; shared identity never changes.
        UnspawnFixture(hull, flightMap);
        SpawnFixture(hull, hostMap);
        Call(universe, "RunFrameActions");
        Check(SubstructureOwnership.For(flightMap).SpawnedBuildingCount == 0
            && SubstructureOwnership.For(hostMap).SpawnedBuildingCount == 2
            && !flight.InterceptionEligible && !hull.Vessel.CanDriveIn(host)
            && ShipRegistry.ShipByIdentity(identity).Map == hostMap && subject.Resolve(universe) == null,
            "docking removes the old flight role and rejects driving the destination host");
        Check(ReferenceEquals(ControlSlots(universe)[identity], controller)
            && ReferenceEquals(ControlSlots(universe)[identity].Runtime, runtime)
            && hull.combat.weaponsArmed && hull.combat.fireControlMode == ShipFireControlMode.Manual
            && hull.combat.weaponGroupsMain == 8,
            "docking preserves the ship controller, fire-control mode and weapon groups");
        universe.Controls.ForgetMap(flightMap);
        Check(ControlSlots(universe).ContainsKey(identity), "source flight-map cleanup preserves the docked ship controller");

        // Exercise the real pending-work contract without initializing vanilla presentation services.
        var transition = (ShipFlightTransitionService)Raw(typeof(ShipFlightTransitionService));
        Set(typeof(ShipFlightTransitionService), transition, "dockingCleanupMaps", new HashSet<Map>());
        transition.RegisterDockingCleanup(flightMap);
        transition.RegisterDockingCleanup(hostMap);
        transition.FinishDockingCleanup(flightMap);
        Check(transition.HasLandedTargetAwaitingCleanup && transition.IsAwaitingDockingCleanup(hostMap),
            "concurrent ordinary and intrusion completions retain the gate until every source is cleaned");
        transition.FinishDockingCleanup(hostMap);
        Check(!transition.FreeFlightTransitionPending(), "last source completion releases the shared transition gate");

        int revisionBeforeRemoval = ShipRegistry.LiveShipRevision;
        UnspawnFixture(hull, hostMap);
        Call(universe, "RunFrameActions");
        Check(!ShipRegistry.ShipByIdentity(identity).IsValid && !ControlSlots(universe).ContainsKey(identity)
            && !host.HasTag(SpaceObjectTag.Ship) && !host.Weapons.Any()
            && ShipRegistry.LiveShipRevision > revisionBeforeRemoval
            && ShipRegistry.AllLiveShips.All(ship => ship.Identity != identity),
            "destroyed or removed hull releases the authoritative identity, controller, role and weapon membership");

        // A restored object has a new Comp and adapter, but the same persisted Thing identity.
        var restoredHull = AddTestHull(flightMap, player, identity.key);
        ShipStructureChanges.Notify(flightMap, building: (Building)restoredHull.parent);
        universe.Controls.For(restoredHull.Vessel);
        Check(restoredHull.Vessel.Identity == identity && !ReferenceEquals(restoredHull.Vessel, hull.Vessel)
            && ReferenceEquals(ShipRegistry.ShipByIdentity(identity), restoredHull.Vessel)
            && ShipRegistry.AllLiveShips.Count(ship => ship.Identity == identity) == 1
            && !ReferenceEquals(ControlSlots(universe)[identity], controller),
            "load-style spawn reconstructs runtime adapters and controllers from the persisted identity");
        AddFixtureComponents(restoredHull.parent, new CompLaunchable
            { parent = restoredHull.parent, props = new CompProperties_Launchable() });
        int launchRequests = 0;
        using IDisposable launchRequestSubscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, identity, _ => launchRequests++);
        int countBeforeLaunch = universe.objects.Count;
        universe.Shuttles.Launch((Building)restoredHull.parent);
        Check(universe.objects.Count == countBeforeLaunch && restoredHull.parent.Map == flightMap
            && !restoredHull.CompGetGizmosExtra().Any() && launchRequests == 0,
            "already flying shuttle neither exposes nor accepts another launch request");
        universe.Shuttles.PlaceBoardedShuttle(flight, (Building)hull.parent, host,
            new IntVec3(1, 0, 2), Rot4.North);
        Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        Check(restoredHull.parent.Map == flightMap && MapTransitionActions().Count == 0,
            "queued intrusion cannot substitute a restored hull for the original impact body");
        universe.Controls.Reset();
        Check(ControlSlots(universe).Count == 0, "runtime reset drops ship controllers");
        universe.Controls.Rebuild();
        Check(ControlSlots(universe).ContainsKey(identity) && flight.InterceptionEligible,
            "load rebuild recreates controllers and derived tags from live map members");
        universe.Controls.Reset();
        universe.objects.Clear();
        Find.Maps.Clear();
        ShipRegistry.ClearCaches();
        ShipPhysics.ClearCache();
        SpaceCollision.ClearCaches();
    }
}
