using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static PlanetTile strategicAddressFixtureTile;

    static bool ResolveStrategicAddressFixture(ref PlanetTile __result)
    {
        __result = strategicAddressFixtureTile;
        return false;
    }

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

    static bool LoadOfflinePreset(string relativePath, ref FleetBehaviorGraphDocument __result)
    {
        var path = DeltaVResourceCatalog.Resolve(new[] { RegressionCaseRunner.DirectoryForCase,
            "Common/FleetBehaviors" }, relativePath, "fleet preset");
        __result = FleetBehaviorGraphFile.Load(path);
        return false;
    }

    static void CheckEscortDroneDefaults()
    {
        using var odyssey = new FixtureOdyssey();
        // The headless runner cannot query Unity's user-data directory.
        var fixture = new Harmony("DeltaV.Regression.DronePresetDirectory");
        var load = AccessTools.Method(typeof(FleetBehaviorGraphFile), nameof(FleetBehaviorGraphFile.LoadRelative));
        fixture.Patch(load, prefix: new HarmonyMethod(typeof(Program), nameof(LoadOfflinePreset)));
        var map = TestMap(58140, 12);
        try
        {
            var universe = FixtureUniverse;
            var player = Faction.OfPlayer;
            var first = AddTestConsole(map, player, 58141).Vessel;
            var second = AddTestConsole(map, player, 58142).Vessel;
            MoveCombatFixture(second.Anchor, new IntVec3(8, 0, 2));
            var deck = FixtureFoundation("carrier deck");
            SetFixtureFoundation(map, first.Anchor.Position, deck, first.Identity.key);
            SetFixtureFoundation(map, second.Anchor.Position, deck, second.Identity.key);
            var xml = System.Xml.Linq.XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_EscortDrone.xml");
            bool follow = (bool)xml.Descendants("defaultFollowLeader").Single();
            CompSpaceShuttle Build(CompProperties_SpaceShuttle props, int id, int x, ShipBase carrier,
                ShipBase edgeCarrier, Faction faction, int z = 7)
            {
                var def = TestBuildingDef("carrier craft " + id);
                def.size = new IntVec2(2, 3);
                def.comps.Add(props);
                var hull = CreateFixtureBuilding(def, id, new IntVec3(x, 0, z), Rot4.North, faction);
                var comp = hull.GetComp<CompSpaceShuttle>();
                comp.PostPostMake();
                Check(comp.Vessel.Control.task == PlayerAutoTaskKind.Drift, "new hull awaits carrier assignment");
                foreach (var cell in hull.OccupiedRect())
                    SetFixtureFoundation(map, cell, deck, (cell == hull.Position ? carrier : edgeCarrier).Identity.key);
                PlaceFixtureBuilding(hull, map);
                comp.PostSpawnSetup(false);
                return comp;
            }
            var drone = Build(new CompProperties_EscortDrone { defaultFollowLeader = follow }, 58143, 1, first, first, player);
            var wing = Build(new CompProperties_EscortDrone { defaultFollowLeader = follow }, 58144, 4, second, second, player);
            var shuttle = Build(new CompProperties_SpaceShuttle(), 58145, 7, first, first, player);
            var split = Build(new CompProperties_EscortDrone { defaultFollowLeader = follow }, 58146, 10, first, second, player);
            var ship = drone.Vessel;
            Check(universe.Fleets.Children(first.Identity).Contains(ship.Identity)
                && universe.Fleets.Children(second.Identity).Contains(wing.Vessel.Identity)
                && universe.Fleets.Children(first.Identity).Contains(shuttle.Vessel.Identity)
                && shuttle.Vessel.Control.task == PlayerAutoTaskKind.Drift, "each carrier owns its builds independently of the follow option");
            Check(!universe.Fleets.TryGetParent(split.Vessel.Identity, out _)
                && split.Vessel.Control.task == PlayerAutoTaskKind.Drift, "a split footprint skips both assignment and task selection");
            var foreign = Build(new CompProperties_EscortDrone { defaultFollowLeader = follow }, 58147, 1,
                first, first, FleetEnemy, z: 4);
            Check(!universe.Fleets.TryGetParent(foreign.Vessel.Identity, out _)
                && foreign.Vessel.Control.task == PlayerAutoTaskKind.Drift, "rejected fleet attachment leaves the task untouched");
            Check(ship.Control.task == PlayerAutoTaskKind.Fleet && ship.Combat.weaponsArmed
                && ship.FleetCommand.activeStateId == "docked"
                && ship.FleetCommand.behavior.State("docked").transitions.Single().condition.kind
                    == FleetConditionKind.TargetReleased, "new hull initializes armed with its combat drone preset");
            universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, first.Identity);
            Check(ship.FleetCommand.activeStateId == "engage" && wing.Vessel.FleetCommand.activeStateId == "docked",
                "first release reaches only the new drone of the issuing carrier");
            Check(universe.Fleets.Reparent(player, ship.Identity, second.Identity).Accepted, "reassign built drone");
            universe.Controls.SelectPlayerAutoTask(ship, PlayerAutoTaskKind.Drift);
            drone.PostSpawnSetup(false);
            Check(universe.Fleets.Children(second.Identity).Contains(ship.Identity)
                && ship.Control.task == PlayerAutoTaskKind.Drift, "later placement preserves reassignment and selected task");
            ship.FleetCommand.behavior.State("engage").label = "custom order";
            var path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "drone.xml");
            Scribe.saver.InitSaving(path, "drone");
            drone.PostExposeData();
            Scribe.saver.FinalizeSaving();
            var loaded = new CompEscortDrone();
            Scribe.loader.InitLoading(path);
            loaded.PostExposeData();
            Scribe.loader.FinalizeLoading();
            Check(loaded.Vessel.FleetCommand.activeStateId == "engage"
                && loaded.Vessel.FleetCommand.behavior.State("engage").label == "custom order"
                && loaded.Vessel.Control.task == PlayerAutoTaskKind.Drift,
                "loaded drone preserves its edited graph, active sortie and selected drift task");
        }
        finally
        {
            Scribe.ForceStop();
            fixture.Unpatch(load, HarmonyPatchType.Prefix, fixture.Id);
            RetireFixtureMap(map);
        }
    }

    static void CheckEscortDroneDeparture(Faction player)
    {
        Map map = TestMap(58134, 9);
        map.roofGrid = new RoofGrid(map);
        map.weatherManager = new WeatherManager(map);
        var weather = new WeatherDef { label = "fixture weather" };
        Set(map.weatherManager, "curWeather", weather);
        map.gameConditionManager = new GameConditionManager(map);
        try
        {
            var def = TestBuildingDef("escort departure");
            def.size = new IntVec2(2, 3);
            def.comps.Add(new CompProperties_LocalShuttle());
            def.comps.Add(new CompProperties_LocalLaunchable { minFuelCost = 0f, cooldownTicks = 0 });
            def.comps.Add(new CompProperties_VehicleCargo { massCapacity = 0f, crewCount = 0 });
            def.comps.Add(new CompProperties_StructureMass());
            def.comps.Add(new CompProperties_EscortDrone { virtualThrusters = new List<ShuttleThrusterConfig> {
                new ShuttleThrusterConfig { force = Vector2.right * 480f } } });
            var hull = CreateFixtureBuilding(def, 58135, new IntVec3(4, 0, 4), Rot4.North, player);
            PlaceFixtureBuilding(hull, map);
            var ship = hull.GetComp<CompEscortDrone>().Vessel;
            var cargo = hull.GetComp<CompVehicleCargo>();
            Check(cargo.groupID < 0 && cargo.innerContainer.Count == 0 && ship.CheckDeparture(),
                "an empty drone on open deck can depart without a transporter order or a pilot");
            ship.NotifyLanded();
            Check(cargo.groupID < 0 && ship.CheckDeparture(), "a recovered drone can fly another sortie");
            var roofs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(map.roofGrid);
            var edge = hull.OccupiedRect().Cells.First(c => c != hull.Position);
            roofs[map.cellIndices.CellToIndex(edge)] = new RoofDef();
            Check(!ship.CheckDeparture(), "a roof over a non-root cell blocks unmanned departure");
            roofs[map.cellIndices.CellToIndex(edge)] = null;
            weather.preventsShuttleLaunch = true;
            Check(!ship.CheckDeparture(), "launch-blocking weather still grounds the empty drone");
        }
        finally { RetireFixtureMap(map); }
    }

    static void CheckShuttleLifecycle(UniverseManager universe, Faction player)
    {
        CheckEscortDroneDefaults();
        CheckEscortDroneDeparture(player);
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
        var controlContext = new ShipControlContext
        {
            universe = universe,
            ship = hull.Vessel,
            combatBlock = true
        };
        IShipControlPanel controlPanel = hull.Vessel.CreateControlPanel();
        controlPanel.Measure(300f, controlContext);
        var shuttlePanel = controlPanel as ShuttleShipControlPanel;
        var shuttleCombat = shuttlePanel?.Find<ShuttleShipCombatControls>();
        int weaponIndex = -1, dockingIndex = -1;
        if (shuttleCombat != null)
            for (int i = 0; i < shuttleCombat.Children.Count; i++)
            {
                if (shuttleCombat.Children[i] is WeaponControlWidget) weaponIndex = i;
                if (shuttleCombat.Children[i] is HardDockingWidget) dockingIndex = i;
            }
        Check(shuttlePanel != null && shuttleCombat != null && weaponIndex >= 0
            && dockingIndex == weaponIndex + 1,
            "shuttle controls insert the intrusion control directly after the weapon control");
        var subject = identity.InContainer(host.objectId);
        int revisionBeforeDeparture = ShipRegistry.LiveShipRevision;
        UnspawnFixture(hull, hostMap);
        SpawnFixture(hull, flightMap);
        universe.RegisterObject(flight);
        MapParent flightParent = flightMap.info.parent;
        flightMap.info.parent = null;
        MethodInfo tileFromDirection = AccessTools.Method(typeof(OrbitSphere),
            nameof(OrbitSphere.TileFromDirection), new[] { typeof(Vector3) });
        strategicAddressFixtureTile = new PlanetTile(1, OrbitSphere.Layer);
        var strategicAddressFixture = new Harmony("DeltaV.Regression.StrategicAddressGeometry");
        strategicAddressFixture.Patch(tileFromDirection,
            prefix: new HarmonyMethod(typeof(Program), nameof(ResolveStrategicAddressFixture)));
        try
        {
            PlanetTile strategicSource = universe.StrategicAddresses.Resolve(flightMap);
            var strategicSession = new StrategicAddressService.StrategicTravelSession(
                universe.StrategicAddresses, flightMap, hull.parent);
            Check(!flightMap.Tile.Valid && strategicSource.Valid
                && strategicSession.PreviewTile == strategicSource && strategicSession.TryFreeze(),
                "flying shuttle resolves a strategic source without changing pocket-map occupancy");
            PlanetTile frozenSource = strategicSession.FrozenTile;
            PlanetTile submittedSource = PlanetTile.Invalid;
            strategicSession.Execute(() => submittedSource = StrategicAddressService.LaunchTile(flightMap));
            Check(submittedSource == frozenSource,
                "launch submission consumes the same source address frozen at target confirmation");
            int departureGroup = 491;
            int savedTick = Find.TickManager.TicksGame;
            universe.StrategicAddresses.RegisterDeparture(flightMap, departureGroup, frozenSource);
            strategicAddressFixtureTile = new PlanetTile(2, OrbitSphere.Layer);
            Check(universe.StrategicAddresses.TryTakeDeparture(flightMap, departureGroup, out PlanetTile departure)
                    && departure == frozenSource
                    && !universe.StrategicAddresses.TryTakeDeparture(
                        flightMap, departureGroup, out PlanetTile consumed),
                "delayed shuttle departure consumes its frozen source address exactly once");
            universe.StrategicAddresses.RegisterDeparture(flightMap, departureGroup, frozenSource);
            Set(Find.TickManager, "ticksGameInt", savedTick + 2501);
            Check(!universe.StrategicAddresses.TryTakeDeparture(
                    flightMap, departureGroup, out PlanetTile expired),
                "unconsumed departure addresses expire without a periodic scan");
            Set(Find.TickManager, "ticksGameInt", savedTick);
            strategicAddressFixtureTile = frozenSource;
            var staleSession = new StrategicAddressService.StrategicTravelSession(
                universe.StrategicAddresses, flightMap, hull.parent);
            int representationVersion = flight.RepresentationVersion;
            flight.RepresentationVersion++;
            bool staleAccepted = staleSession.TryFreeze();
            flight.RepresentationVersion = representationVersion;
            var repeatedSession = new StrategicAddressService.StrategicTravelSession(
                universe.StrategicAddresses, flightMap, hull.parent);
            Check(!staleAccepted && repeatedSession.TryFreeze()
                && repeatedSession.FrozenTile == universe.StrategicAddresses.Resolve(flightMap),
                "representation changes cancel stale launch sessions while a repeated selection starts cleanly");

            var wingMap = TestMap(1404);
            var wing = new MapSpaceObject(1404, wingMap, flight.pose);
            var wingHull = AddTestHull(wingMap, player, 1405);
            ShipStructureChanges.Notify(wingMap, building: (Building)wingHull.parent);
            MapParent wingParent = wingMap.info.parent;
            wingMap.info.parent = null;
            universe.RegisterObject(wing);
            try
            {
                List<ShipBase> sectorShips = universe.StrategicAddresses
                    .PlayerShipsInSector(strategicSource);
                var expected = new[] { identity, wingHull.Vessel.Identity }
                    .OrderBy(item => item.key).ToList();
                Check(sectorShips.Select(item => item.Identity).OrderBy(item => item.key)
                        .SequenceEqual(expected),
                    "an empty world sector exposes every loaded player ship as a stable destination");
            }
            finally
            {
                UnspawnFixture(wingHull, wingMap);
                universe.UnregisterObject(wing);
                wingMap.info.parent = wingParent;
                Find.Maps.Remove(wingMap);
            }
        }
        finally
        {
            strategicAddressFixture.Unpatch(tileFromDirection, HarmonyPatchType.Prefix,
                strategicAddressFixture.Id);
            flightMap.info.parent = flightParent;
        }
        var shipArrival = new TransportersArrivalAction_LandOnShip(
            identity, flight.objectId, new IntVec3(1, 0, 2), Rot4.North);
        Check(shipArrival.Target == identity && shipArrival.ResolveTargetMap(PlanetTile.Invalid) == flightMap,
            "the persisted ship arrival target resolves the live ship map by identity");
        var deltaVParent = (ShipPocketParent_DeltaV)flightParent;
        Map savedSourceMap = deltaVParent.sourceMap;
        deltaVParent.sourceMap = hostMap;
        Patch_ShipJob_Arrive_DeltaVPocketDestination.Prefix(
            new ShipJob_Arrive { mapParent = deltaVParent }, out var arrivalState);
        Check(deltaVParent.sourceMap == null,
            "transport-ship arrival suppresses vanilla pocket redirection for a Delta-V destination");
        Patch_ShipJob_Arrive_DeltaVPocketDestination.Finalizer(null, arrivalState);
        Check(deltaVParent.sourceMap == hostMap,
            "transport-ship arrival restores the pocket source map after the synchronous job start");
        deltaVParent.sourceMap = savedSourceMap;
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
        InitializeLaunchMap(flightMap);
        int countBeforeLaunch = universe.objects.Count;
        Check(!universe.ShipTransitions.RequestDeparture(restoredHull.Vessel), "an airborne shuttle rejects another departure");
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
