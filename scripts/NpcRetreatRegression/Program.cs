using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DeltaV;
using DriveInfo = DeltaV.DriveInfo;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

// Exercises the built production DLL, with an empty game and cached sphere scale.
// Does not substitute navigation/retirement logic or run map restoration without Unity.
internal static partial class Program
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    static int checks;
    static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try
        {
            if (args.Length > 2 && args[2] == "--fleet-only")
            {
                int jobs = args.Length > 3 ? int.Parse(args[3]) : DefaultFleetJobs;
                RunFleetSuite(jobs, args.Skip(4).ToArray());
                return 0;
            }
            if (args.Any(a => a.StartsWith("--engagement-") && a != "--engagement-regression" || a == "--mothership-engagement"
                || a == "--hull-collision-performance" || a == "--combat-performance-only")
                || Environment.GetEnvironmentVariable("DELTAV_CRUISE_BENCHMARK") == "1")
                RunBenchmark(args[1]);
            else RunFunctional(args);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    static bool FixtureBuildingMaxHitPoints(ref int __result)
    {
        __result = 100;
        return false;
    }

    static bool ReadSceneLanguage(ref LanguageWorker __result) { __result = new LanguageWorker_English(); return false; }
    static bool ReadSceneColonists(ref ColonistBar __result) { __result = aimColonists; return false; }
    static object Raw(Type type) => RuntimeHelpers.GetUninitializedObject(type);
    static void Set(object owner, string name, object value) => owner.GetType()
        .GetField(name, Private | BindingFlags.Public).SetValue(owner, value);
    static object Call(object owner, string name, params object[] args) => owner.GetType()
        .GetMethods(Private).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(owner, args);
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("FAIL " + name);
        checks++;
        Console.WriteLine("PASS " + name);
    }
    static List<Action> Actions(UniverseManager universe) => (List<Action>)typeof(UniverseManager)
        .GetField("frameActions", Private).GetValue(universe);
    static List<Action> MapTransitionActions() => (List<Action>)HarmonyLib.AccessTools.Field(
        typeof(RimExodus.Maps.MapFrameTransitions), "pending").GetValue(
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions);
    static SpaceObject Home(UniverseManager universe, SpaceObject own, Faction faction) =>
        (SpaceObject)Call(universe.NpcShips, "ResolveRetreatHome", own, faction);

    static void InstallRegressionSettings()
    {
        var mod = (DeltaVMod)Raw(typeof(DeltaVMod));
        typeof(DeltaVMod).GetField("<Settings>k__BackingField", Private)
            .SetValue(mod, new DeltaVSettings());
        ((Dictionary<Type, Mod>)typeof(LoadedModManager).GetField("runningModClasses", Private)
            .GetValue(null))[typeof(DeltaVMod)] = mod;
    }

    static Game CreateRegressionGame()
    {
        var game = (Game)Raw(typeof(Game));
        Set(game, "maps", new List<Map>());
        var world = (World)Raw(typeof(World));
        world.worldPawns = new WorldPawns();
        world.worldObjects = new WorldObjectsHolder();
        Set(game, "worldInt", world);
        Current.Game = game;
        return game;
    }

    static void InstallMapFixtureDefs()
    {
        new HarmonyLib.Harmony("DeltaV.Regression.FixtureBuildingStats").Patch(
            HarmonyLib.AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints)),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(FixtureBuildingMaxHitPoints)));
        DefDatabase<DesignationDef>.Add(new DesignationDef { defName = "OfflineDesignation" });
    }

    static void InstallSphereGeometry(World world)
    {
        var layer = (PlanetLayer)Raw(typeof(PlanetLayer));
        var grid = (WorldGrid)Raw(typeof(WorldGrid));
        Set(grid, "planetLayers", new Dictionary<int, PlanetLayer> { [layer.LayerID] = layer });
        world.grid = grid;
        FieldInfo tiles = typeof(PlanetLayer).GetField("tileIDToNeighbors_offsets", Private | BindingFlags.Public);
        object array = Activator.CreateInstance(tiles.FieldType);
        Set(array, "m_Length", 2);
        tiles.SetValue(layer, array);
        typeof(OrbitSphere).GetField("cachedWorld", Private).SetValue(null, world);
        typeof(OrbitSphere).GetField("cachedLayer", Private).SetValue(null, layer);
        ((Dictionary<PlanetLayer, float>)typeof(OrbitSphere).GetField("RadiusByLayer", Private)
            .GetValue(null))[layer] = 10000f;
        ((Dictionary<PlanetLayer, float>)typeof(OrbitSphere).GetField("WorldPerCellByLayer", Private)
            .GetValue(null))[layer] = 1f;
    }

    static UniverseManager InstallUniverse(Game game)
    {
        var universe = new UniverseManager(game);
        game.components = new List<GameComponent> { universe, new RimExodus.Maps.MapRuntime(game) };
        game.tickManager = (TickManager)Raw(typeof(TickManager));
        return universe;
    }

    static void InstallSceneUi()
    {
        // Scene-free lifecycle fixtures still emit ordinary colonist-bar dirtiness notifications.
        aimColonists = (ColonistBar)Raw(typeof(ColonistBar));
        new HarmonyLib.Harmony("DeltaV.Regression.SceneUi").Patch(
            HarmonyLib.AccessTools.PropertyGetter(typeof(Find), nameof(Find.ColonistBar)),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(ReadSceneColonists)));
        InstallSceneLanguage();
    }

    static void InstallSceneLanguage()
    {
        new HarmonyLib.Harmony("DeltaV.Regression.SceneLanguage").Patch(
            HarmonyLib.AccessTools.PropertyGetter(typeof(Find), nameof(Find.ActiveLanguageWorker)),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(ReadSceneLanguage)));
    }

    static void RunFunctional(string[] args)
    {
        string mode = args.Skip(2).FirstOrDefault(arg => arg.StartsWith("--") && !arg.Contains('='))?.Substring(2) ?? "all";
        var cases = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string groups, Action run)
        {
            if (!groups.Split(' ').Contains(mode)) return;
            cases.Add(name, () => {
                using var logs = Log.LockMessages();
                DeepProfiler.enabled = false;
                InstallRegressionSettings();
                run();
                if (checks == 0) throw new InvalidOperationException(name + " ran no checks");
            });
        }
        void Map(string name, string groups, Action<UniverseManager, Faction, Faction> run, bool storage = false)
        {
            Add(name, groups, () => {
                var universe = CreateMapWorld(storage ? args[1] : null);
                run(universe, Faction.OfPlayer, FleetEnemy);
            });
        }
        foreach (int scenario in new[] { 0, 1, 2 })
            Map($"engagement-{scenario}", "engagement-regression", (u, p, e) => CheckEngagementBaseline(u, p, e, scenario));
        Add("storage-schema", "all", () => { CreateRegressionGame(); VanillaGameFixture.LoadStorageDefs(args[1], Check); });
        Add("sphere", "all", () => { CreateRegressionGame(); InstallSphereGeometry(Find.World); Check(OrbitSphere.Valid, "real sphere geometry enabled"); });
        Add("map-transitions", "all docking-only", () => CheckMapTransitionBoundary());
        Add("combat-curves", "all", () => CheckCombatCurves());
        Map("performance-probe", "all performance-probe-only", (u, p, e) => CheckPerformanceProbe(u));
        Map("retreat", "all npc-only", (u, p, e) => CheckRetreat(Current.Game, u, p, e));
        Map("ship-control-save", "all player-flight-only", (u, p, e) => CheckShipControlSave());
        Map("player-authority", "all player-flight-only", (u, p, e) => CheckPlayerControlAuthority(u));
        Map("player-navigation", "all player-flight-only", (u, p, e) => CheckPlayerFlightOrders(u));
        Map("salvage-output", "salvage-only", (u, p, e) => WithSalvageFixture(u, CheckSalvageOutput), storage: true);
        Map("mining-routes", "salvage-only", (u, p, e) => WithSalvageFixture(u,
            (patch, hit, part, steel, target, source) => CheckMiningRoutes(u, patch, hit, part, steel, target, source)), storage: true);
        Map("combat-leavings", "salvage-only", (u, p, e) => WithSalvageFixture(u,
            (patch, hit, part, steel, target, source) => CheckCombatLeavings(u, patch, steel)), storage: true);
        Map("casket-cut", "salvage-only", (u, p, e) => WithSalvageFixture(u,
            (patch, hit, part, steel, target, source) => CheckCutCasket(patch, hit, part, steel, target)), storage: true);
        Map("wreck-disposal", "salvage-only", (u, p, e) => CheckSmallMapDisposal(u));
        Map("aim-ui", "all aim-input-only globe-only", (u, p, e) => CheckAimUiCoordinates());
        Map("weapon-controls", "all aim-input-only", (u, p, e) => CheckWeaponControlFixes(u, p, e));
        Map("tractor-control", "tractor-only", (u, p, e) => CheckTractorControl(u, p, e), storage: true);
        Map("placement", "tractor-only", (u, p, e) => CheckPlacementGeometry());
        Map("small-motion", "all tractor-only docking-only globe-only", (u, p, e) => CheckSmallScaleMovement());
        Map("personnel-damage", "pawn-spaceflight-only", (u, p, e) => CheckSpaceDamageAttribution(u));
        Map("personnel-hit-chance", "pawn-spaceflight-only", (u, p, e) => CheckPersonnelHitChance());
        Map("personnel-impact-cell", "pawn-spaceflight-only", (u, p, e) => CheckPersonnelImpactCell(u));
        Map("personnel-flight", "pawn-spaceflight-only", (u, p, e) => CheckPawnSpaceflight(u));
        void Eva(string name, Action<UniverseManager, CompEvaSuit, SpaceObject> run, bool storage = false) =>
            Map(name, "eva-only", (u, p, _) => {
                var (eva, body) = CreateEva(u, p);
                run(u, eva, body);
            }, storage);
        Add("eva-defs", "eva-only", CheckEvaDefs);
        Add("eva-pocket-size", "eva-only", CheckEvaPocketSize);
        Eva("eva-mounts", CheckEvaMounts);
        Eva("eva-thrusters", (u, eva, body) => CheckEvaThrusters(eva.Vessel));
        Eva("eva-geometry", (u, eva, body) => { EquipEva(eva); CheckEvaGeometry(eva.Vessel, body); });
        Map("eva-effects", "eva-only", (u, p, e) => CheckEvaEffects(u));
        Eva("eva-cargo", (u, eva, body) => CheckEvaCargo(u, eva, EquipEva(eva).Weapons.ElementAt(2)), storage: true);
        Eva("eva-departure", (u, eva, body) => CheckDepartureAndBeamFixes(u, eva, EquipEva(eva).Weapons.First()));
        Eva("eva-focus", CheckEvaFocusActivation);
        Eva("eva-arrival", CheckEvaUntetheredArrival);
        Map("object-references", "all", (u, p, e) => CheckObjectReferences(u, p, e));
        Map("capabilities", "all", (u, p, e) => CheckShipCapabilities(u, p));
        Map("versions", "all", (u, p, e) => CheckStructureVersions(u, p));
        Map("structure-changes", "all", (u, p, e) => CheckShipStructureChanges(u, p));
        Map("orbital-settlement", "all orbital-settlement-only", (u, p, e) => CheckOrbitalSettlement(u, p));
        Map("shuttle-lifecycle", "all", (u, p, e) => CheckShuttleLifecycle(u, p));
        Map("foundation-lifecycle", "all", (u, p, e) => CheckFoundationWithTerrain(u, p, e));
        Map("separation", "all separation-only", (u, p, e) => { ThingDefOf.GravEngine = TestBuildingDef("gravEngine"); CheckSeparationRules(u, p); });
        Map("combat-targets", "all", (u, p, e) => CheckCombatTargets(u, p, e));
        Map("ship-fire-control", "all", (u, p, e) => CheckPerShipFireControl(u, p, e));
        Map("auto-volley", "auto-volley-only", (u, p, e) => { using var patch = new EngagementFixturePatch(); CheckPerShipFireControl(u, p, e, coDriftOnly: true); });
        Map("point-defense", "all", (u, p, e) => CheckSharedPdCandidates(u, p, e));
        Map("drive-reuse", "all thruster-pause-only drive-performance-only", (u, p, e) => CheckDriveExecutionReuse(p));
        Map("cruise", "all drive-performance-only", (u, p, e) => CheckNonCombatCruise(u));
        Map("map-state", "all map-state-only", (u, p, e) => CheckMapStateManager(u));
        Map("weapon-power", "all", (u, p, e) => CheckWeaponPowerEvents(u, p));
        Map("weapon-layout", "all", (u, p, e) => CheckWeaponConnectionLayout(u, p));
        Map("weapon-ownership", "all", (u, p, e) => CheckWeaponOwnershipReuse(u, p));
        Map("weapon-execution", "all", (u, p, e) => CheckWeaponExecution(u, p));
        Map("turret-placement", "all", (u, p, e) => CheckSpaceTurretPlacement(p));
        Map("structure-selection", "all", (u, p, e) => CheckStructureSelection(u, p, e));
        Map("scene-reset", "all", (u, p, e) => CheckSceneReset(u));
        Map("map-pool", "all docking-only", (u, p, e) => CheckMapPool(u));
        Map("payload-save", "docking-only all", (u, p, e) => CheckPayloadSave(u));
        Map("drift-sync", "all", (u, p, e) => CheckDriftSync());
        Map("projectile-flight", "all projectile-only projectile-full-only", (u, p, e) => CheckProjectileFlight(u));
        Map("mapless-missile", "all projectile-full-only", (u, p, e) => CheckMaplessMissile(u));
        Map("drone-hangar-workshop", "all", (u, p, e) => CheckDroneHangarWorkshop(p));
        Map("heavy-drone-sortie", "all", (u,p,e) => CheckHeavyDroneSorties(u,p,e,false));
        Map("heavy-drone-shield", "all", (u,p,e) => CheckHeavyDroneSorties(u,p,e,true));
        Map("bomber-curve", "all", (u,p,e) => CheckBomberCurveSampling(u,p));
        Map("bomber-danger-return", "all", (u,p,e) => CheckBomberDangerReturn(u,p,e));
        Map("bomber-moving-carrier", "all", (u,p,e) => CheckHeavyDroneSorties(u,p,e,false,true));
        Map("bomber-dense", "all", (u,p,e) => CheckBomberDenseAttack(u,p,e,39));
        Map("bomber-pair", "all", (u,p,e) => CheckBomberDenseAttack(u,p,e,2));
        Map("bomber-progress", "all", (u,p,e) => CheckBomberDenseAttack(u,p,e,1,progressOnly:true));
        Map("bomber-dense-mirrored", "all", (u,p,e) => CheckBomberDenseAttack(u,p,e,39,mirrored:true,reverseOrder:true));
        Map("bomber-pair-reversed", "all", (u,p,e) => CheckBomberDenseAttack(u,p,e,2,reverseOrder:true));
        Map("boarding-breach", "all projectile-full-only", (u, p, e) => CheckBoardingBreach());
        Map("boarding-flight", "all projectile-full-only", (u, p, e) => CheckBoardingFlight(u, p));
        Map("feedback", "all drive-performance-only", (u, p, e) => CheckMotionFeedback(u));
        Map("globe-input", "all globe-only", (u, p, e) => CheckGlobeAndInput(u));
        Map("globe-navigation", "all globe-only", (u, p, e) => CheckGlobeNavigation(u));
        Map("hull-contact", "all hull-contact-only", (u, p, e) => CheckHullContacts(u, p));
        Map("maneuver", "combat-maneuver-only", (u, p, e) => CheckCombatManeuverMotion(u, p, e));
        Map("dock-extension", "all docking-only", (u, p, e) => CheckDockingSystem(u));
        Map("rigid-motion", "all docking-only", (u, p, e) => CheckRigidMotion());
        Map("soft-interpolation", "all docking-only", (u, p, e) => CheckSoftDockInterpolation());
        Map("dock-components", "all docking-only", (u, p, e) => CheckDockingCompState(u));
        Map("strategic-adapter", "all docking-only", (u, p, e) => CheckStrategicGravshipAdapter(u));
        Map("scatter-identity", "all docking-only", (u, p, e) => CheckScatterIdentity(u));
        Map("soft-reference", "all docking-only", (u, p, e) => CheckSoftDockReference(u));
        Map("landing-worksite", "all docking-only", (u, p, e) => CheckStrategicLandingWorksite(u));
        Map("orbital-work", "all docking-only", (u, p, e) => CheckOrbitalWork(u));
        Map("focus-handoff", "all docking-only", (u, p, e) => CheckFocusedScatterAndMapSetter(u));
        Map("scatter-retirement", "all docking-only", (u, p, e) => CheckScatteredRetirement(u));
        Map("receive-item", "all docking-only tractor-only", (u, p, e) => CheckTractorReceive(u, false), storage: true);
        Map("receive-pawn", "all docking-only tractor-only", (u, p, e) => CheckTractorReceive(u, true), storage: true);
        Map("native-portal", "all", (u, p, e) => CheckTractorPortal(u));
        Map("undock", "all", (u, p, e) => CheckUndockHeading(u));
        Map("archive-references", "all archive-recovery-only", (u, p, e) => CheckArchiveReferences());
        Map("archive-context", "all archive-recovery-only", (u, p, e) => CheckArchiveLoadingContext());
        Map("performance-windows", "all archive-recovery-only", (u, p, e) => CheckPerformanceWindows());
        Map("recovery-failures", "all archive-recovery-only", (u, p, e) => CheckRecoveryFailures());
        Map("recovery-lifecycle", "all archive-recovery-only", (u, p, e) => CheckRecoveryLifecycle(u));
        Map("archive-pawns", "all archive-recovery-only", (u, p, e) => CheckArchiveDeadPawnPins(u));
        Map("restore-backoff", "all archive-recovery-only", (u, p, e) => CheckArchiveRestoreBackoff(u));
        foreach (bool drag in new[] { false, true })
        {
            foreach (float reverse in new[] { .0087f, .00002f, 0f })
                Map($"braking-{drag}-{reverse.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "all archive-recovery-only",
                    (u, p, e) => CheckWeakBrake(drag, reverse));
        }
        foreach (var flight in new[] { (false, false), (true, false), (false, true) })
            Map($"damaged-flight-{flight.Item1}-{flight.Item2}", "all archive-recovery-only",
                (u, p, e) => CheckDamagedFlight(u, flight.Item1, flight.Item2));
        if (mode == "all")
            foreach (var entry in FleetCases) cases.Add("fleet-" + entry.Key, () => RunFleetWorker(entry.Key));
        RegressionCaseRunner.Run("Functional", cases);
    }

    static void CheckFoundationWithTerrain(UniverseManager universe, Faction faction, Faction other)
    {
        var foundationLifecycle = new HarmonyLib.Harmony("DeltaV.Regression.FoundationLifecycle");
        foundationLifecycle.Patch(HarmonyLib.AccessTools.PropertyGetter(typeof(TerrainDef), "IsSubstructure"),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(RegressionSubstructure)));
        try { CheckFoundationLifecycle(universe, faction, other); }
        finally { foundationLifecycle.UnpatchAll(foundationLifecycle.Id); }
    }

    static void RunBenchmark(string gameRoot)
    {
        // Vanilla log rendering needs Unity; all assertions and production control paths remain active.
        using var logs = Log.LockMessages();
        DeepProfiler.enabled = false;
        InstallRegressionSettings();
        Game game = CreateRegressionGame();
        VanillaGameFixture.LoadStorageDefs(gameRoot, Check);
        InstallMapFixtureDefs();
        InstallSphereGeometry(Find.World);
        Check(OrbitSphere.Valid, "real sphere geometry enabled");

        var faction = (Faction)Raw(typeof(Faction));
        var other = (Faction)Raw(typeof(Faction));
        var universe = InstallUniverse(game);
        CheckMapTransitionBoundary();
        InstallSceneUi();
        if (Environment.GetCommandLineArgs().Contains("--hull-collision-performance"))
        { RunHullCollisionPerformance(universe, faction); return; }
        if (Environment.GetEnvironmentVariable("DELTAV_CRUISE_BENCHMARK") == "1")
        {
            using var cruise = new CruiseFixture(universe, 300);
            RunCruiseBenchmarks(cruise); return;
        }
        if (Environment.GetCommandLineArgs().Contains("--combat-performance-only"))
        {
            DeltaVMod.CurrentSettings.logPerformance = Environment.GetCommandLineArgs().Contains("--combat-probe-enabled");
            CheckCombatPerformance(universe, faction, other); return;
        }
        if (Environment.GetCommandLineArgs().Contains("--engagement-static"))
        { CheckEngagementFleetBaseline(universe, faction, other); return; }
        if (Environment.GetCommandLineArgs().Contains("--mothership-engagement"))
        { RunMothershipEngagement(universe, faction, other); return; }
        CheckPerformanceProbe(universe);
        if (Environment.GetCommandLineArgs().Contains("--engagement-battle"))
        { CheckEngagementBattle(universe, faction, other); return; }
        if (Environment.GetCommandLineArgs().Contains("--engagement-fleet-baseline")
            || Environment.GetCommandLineArgs().Contains("--engagement-fleet-regression"))
        { CheckEngagementFleetBaseline(universe, faction, other); return; }
        if (Environment.GetCommandLineArgs().Contains("--engagement-baseline"))
        { CheckEngagementBaseline(universe, faction, other); return; }
    }

    static void CheckRetreat(Game game, UniverseManager universe, Faction faction, Faction other)
    {
        SpaceObject Make(int id, float distance, string prefab = null, Faction owner = null)
        {
            var obj = new SpaceObject(id, new SpacePose(
                OrbitSphere.Move(Vector3.forward, new Vector2(distance, 0)), 0f))
                { sourcePrefabPath = prefab, faction = owner };
            universe.objects.Add(obj);
            Set(universe, "objectById", null); // Fixture bypasses RegisterObject.
            return obj;
        }
        var ship = new ArchivedSpaceObject { objectId = 1, pose = new SpacePose(Vector3.forward, 0f) };
        universe.objects.Add(ship);
        Set(universe, "objectById", null);
        SpaceObject trade = Make(2, 10, "Sector/Stations/SectorTradeStation.xml", faction);
        SpaceObject factory = Make(3, 20, "Sector/Stations/SectorFactoryStation.xml", faction);
        SpaceObject hostile = Make(4, 30, "Sector/Stations/SectorShipyard.xml", other);
        SpaceObject highId = Make(9, 100, "Sector/Stations/SectorShipyard.xml", faction);
        SpaceObject lowId = Make(8, 100, "Sector/Stations/SectorShipyard.xml", faction);
        Check(Home(universe, ship, faction) == lowId, "only same-faction shipyard; ties use ID");
        lowId.faction = other;
        Check(Home(universe, ship, faction) == highId, "captured home retargets");
        var materialized = new SpaceObject(highId.objectId, highId.pose)
            { sourcePrefabPath = highId.sourcePrefabPath, faction = faction };
        universe.ReplaceRepresentation(highId, materialized);
        Check(ship.npcHomeObjectId == highId.objectId && Home(universe, ship, faction) == materialized,
            "marker replacement preserves home identity");
        universe.objects.Remove(materialized);
        Set(universe, "objectById", null);
        Check(Home(universe, ship, faction) == null && ship.npcHomeObjectId == 0,
            "missing home does not select trade/factory/hostile station");

        ship.npcRetreating = true;
        ship.mapData = "opaque archive must survive navigation";

        ship.npcShips.Add(new NpcShipCombatSummary
            { shipId = 100, initialMainConsoleId = 101, mainConsoleId = 102,
                observedThrust = 2000f });
        ship.observedMainConsoleId = 102;
        ship.observedThrust = 2000f;
        var report = new ShipPhysics.MassReport { mass = 100f, inertia = 1000f };
        foreach (float sign in new[] { -1f, 1f })
        foreach (float side in new[] { -1f, 1f })
        {
            report.thrusters.Add(new ShipPhysics.Thruster { dir = new Vector2(sign, 0),
                localPos = new Vector2(0, side * 5), thrust = 2000, operational = true });
            report.thrusters.Add(new ShipPhysics.Thruster { dir = new Vector2(0, sign),
                localPos = new Vector2(side * 5, 0), thrust = 2000, operational = true });
        }
        ship.dynamics = DriveSnapshot.Capture(new DriveInfo(report), 100);
        Check(ship.dynamics.positions.Count == report.thrusters.Count && report.thrusters.All(t => t.throttle == 0),
            "capture preserves complete numeric layout without commanding thrust");
        var powerless = DriveSnapshot.Capture(new DriveInfo(new ShipPhysics.MassReport { mass = 100, inertia = 1000 }), 100);
        var oneWay = new ShipPhysics.MassReport { mass = 100, inertia = 1000 };
        oneWay.thrusters.Add(new ShipPhysics.Thruster { dir = Vector2.right, thrust = 2000, operational = true });
        var oneWaySummary = DriveSnapshot.Capture(new DriveInfo(oneWay), 100);
        new DriveInfo(oneWaySummary.Report).Preview(new ShipPhysics.Command { fx = -1, fz = 1, torque = 1 },
            out Vector2 limitedForce, out float limitedTorque);
        Check(limitedForce.x >= 0 && limitedForce.y == 0 && limitedTorque == 0,
            "summary preserves missing reverse, lateral and turning authority");
        foreach (var layout in new[] { report, oneWay, powerless.Report })
        {
            // Offset COM and disable one thruster: same allocator must produce the same wrench.
            foreach (var offset in new[] { Vector2.zero, new Vector2(2.5f, -1.3f) })
            {
                layout.comLocal = offset;
                if (layout.thrusters.Count > 1) layout.thrusters[0].operational = false;
                var info = new DriveInfo(layout);
                var snapshot = DriveSnapshot.Capture(info, 100);
                var archivedInfo = new DriveInfo(snapshot.Report);
                bool equal = true;
                for (int x = -1; x <= 1; x++) for (int z = -1; z <= 1; z++) for (int w = -1; w <= 1; w++)
                {
                    var command = new ShipPhysics.Command { fx = x, fz = z, torque = w };
                    info.Preview(command, out var expectedF, out var expectedT);
                    archivedInfo.Preview(command, out var actualF, out var actualT);
                    equal &= (expectedF - actualF).magnitude < 0.001f && Math.Abs(expectedT - actualT) < 0.001f;
                }
                Check(equal, "numeric layout allocation matches real layout including asymmetric COM");
                info.PreviewModel(); info.PreviewBraking(Vector2.right); info.PreviewAngular(1);
                Check(layout.thrusters.All(t => t.throttle == 0f) && layout.throttlesWrittenTick == -1,
                    "all preview operations leave throttles and presentation timestamp untouched");
            }
        }
        report.comLocal = Vector2.zero;
        report.thrusters[0].operational = true;
        ship.dynamics = DriveSnapshot.Capture(new DriveInfo(report), 100);
        var driver = new ArchivedSpaceObject { objectId = 70,
            pose = new SpacePose(Vector3.forward, 0f), dynamics = DriveSnapshot.Capture(new DriveInfo(report), 700) };
        universe.objects.Add(driver);
        Check(!driver.TryGetDrive(new DriveSubject(70, 700, true), out _)
            && !driver.TryGetDrive(new DriveSubject(70, 701), out _),
            "subject identity separates owner IDs and shuttle IDs");
        var control = new DriveControl { force = new Vector2(8000, 0) };
        Set(game.tickManager, "ticksGameInt", 1);
        Check(driver.ApplyDrive(driver.PrimaryDriver, control, 1f / 60f, out _) == DriveResult.Executed,
            "object executes drive request through shared allocator");
        SpacePose afterControl = driver.pose;
        driver.AdvanceDrift(1f / 60f);
        Check(driver.pose.Equals(afterControl)
            && driver.ApplyDrive(driver.PrimaryDriver, control, 1f / 60f, out _) == DriveResult.AlreadyAdvanced,
            "drive plus drift plus another driver cannot integrate the container twice");
        Check(driver.MotionInfo.thrusters.All(t => t.throttle == 0f) && !driver.MotionInfo.HasFreshThrottles,
            "archive execution never commits real throttle or presentation state");
        foreach (var t in driver.dynamics.Report.thrusters) t.operational = false;
        driver.dynamics.Report.version++;
        driver.pose.velocity = Vector2.zero; driver.pose.angularVelocity = 0f;
        Set(game.tickManager, "ticksGameInt", 2);
        driver.ApplyDrive(driver.PrimaryDriver, control, 1f / 60f, out _);
        Check(driver.pose.velocity == Vector2.zero && driver.pose.angularVelocity == 0f,
            "capability version change invalidates cached allocation inside a microstep");
        driver.ClearDrive();
        driver.pose.velocity = Vector2.right;
        Set(game.tickManager, "ticksGameInt", 3);
        driver.AdvanceDrift(1f / 60f);
        Check(driver.pose.velocity.x > 0f, "clearing control preserves passive momentum");
        var powerlessBody = new ArchivedSpaceObject { objectId = 71,
            pose = new SpacePose(Vector3.forward, 0f), dynamics = powerless };
        powerlessBody.ApplyDrive(powerlessBody.PrimaryDriver, control, 1f / 60f, out _);
        Check(powerlessBody.pose.velocity == Vector2.zero && powerlessBody.pose.angularVelocity == 0f,
            "zero thrust cannot create propulsion");
        universe.objects.Remove(driver);
        Set(universe, "objectById", null);
        Set(game.tickManager, "ticksGameInt", 0);
        bool duplicateIntegration = false;
        void Advance(int ticks)
        {
            if (ticks == 0) ship.AdvanceDrift(0f);
            for (int tick = 0; tick < ticks; tick++)
            {
                Set(game.tickManager, "ticksGameInt", game.tickManager.TicksGame + 1);
                if (tick % 60 == 0) Call(universe.NpcShips, "DecideArchivedRoute", ship);
                universe.Autopilot.Tick();
                bool controlled = universe.Autopilot.IsActive(ship);
                Vector3 integrated = ship.pose.position;
                ship.AdvanceDrift(1f / 60f);
                Call(universe.NpcShips, "NotifyArchivedMovement", ship);
                if (controlled && integrated != ship.pose.position) duplicateIntegration = true;
            }
        }
        var start = ship.pose.position;
        Advance(0);
        Check(ship.pose.position == start, "zero elapsed ticks freeze navigation");
        DeltaVMod.CurrentSettings.lifecycleScanIntervalTicks = 1;
        Advance(60);
        Vector3 fastScanPosition = ship.pose.position;
        universe.Autopilot.ResetFlow();
        Set(game.tickManager, "ticksGameInt", 0);
        ship.pose = new SpacePose(start, 0f);
        DeltaVMod.CurrentSettings.lifecycleScanIntervalTicks = 600;
        Advance(60);
        Check(OrbitSphere.ArcCells(fastScanPosition, ship.pose.position) < 0.01f,
            "lifecycle scan interval does not change archived movement");
        Check(!duplicateIntegration, "autopilot-controlled archive is not integrated twice");
        DeltaVMod.CurrentSettings.lifecycleScanIntervalTicks = 60;
        for (int i = 0; i < 3; i++) Advance(1500);
        Check(universe.objects.Contains(ship) && ship.mapData != null
            && (Actions(universe)?.Count ?? 0) == 0,
            "long no-home voyage and repeated fallback arrivals never retire");
        ship.observedThrust = 0;
        ship.dynamics = powerless;
        ship.pose = new SpacePose(Vector3.forward, 0f) { velocity = new Vector2(1000, 0) };
        DeltaVMod.CurrentSettings.passiveDrag = false;
        Advance(1500);
        Check(OrbitSphere.ArcCells(start, ship.pose.position) > OrbitSphere.CellsPerTile
            && universe.objects.Contains(ship),
            "retreat survives travel beyond one sector scale");
        DeltaVMod.CurrentSettings.passiveDrag = true;
        ship.observedThrust = 2000;
        ship.dynamics = DriveSnapshot.Capture(new DriveInfo(report), 100);

        ship.pose = new SpacePose(Vector3.forward, 0f);
        universe.Autopilot.ResetFlow();
        // Retreat facilities are recognized only by their shipyard prefab path.
        SpaceObject yard = Make(11, 100, "Tutorial/Shipyard.xml", faction);
        Advance(30);
        Check(OrbitSphere.ArcCells(ship.pose.position, yard.pose.position) > 60f,
            "travel does not retire ahead of arrival");
        yard.pose.position = OrbitSphere.Move(Vector3.forward, new Vector2(300, 0));
        Advance(30);
        Check(universe.Autopilot.IsActive(ship.PrimaryDriver),
            "mapless ship uses the shared autopilot task table");
        int retirementTransitions = MapTransitionActions().Count;
        Advance(2000);
        Check(OrbitSphere.ArcCells(ship.pose.position, yard.pose.position) < 5f,
            "shared MPC follows moved shipyard and brakes at destination");
        Advance(60);
        Check(MapTransitionActions().Count == retirementTransitions + 1 && universe.objects.Contains(ship),
            "arrival queues one retirement and keeps archive until the map transaction boundary");
        yard.faction = other;
        Action retirement = MapTransitionActions()[retirementTransitions];
        MapTransitionActions().RemoveAt(retirementTransitions);
        retirement();
        Check(universe.objects.Contains(ship) && ship.mapData != null,
            "map-transaction ownership recheck cancels retirement");
        Advance(60);
        Check(MapTransitionActions().Count == retirementTransitions && ship.npcHomeObjectId == 0,
            "lost home renews flight instead of retiring at obsolete coordinates");

        ship.observedThrust = 0f;
        ship.dynamics = powerless;
        ship.pose.velocity = new Vector2(3, 0);
        ship.pose.angularVelocity = 0f;
        start = ship.pose.position;
        Advance(60);
        Check(OrbitSphere.Offset(start, ship.pose.position).magnitude > 2f
            && !universe.Autopilot.IsActive(ship.PrimaryDriver) && universe.objects.Contains(ship),
            "no-thrust archive drifts and is retained");

        ship.observedThrust = 2000f;
        ship.dynamics = DriveSnapshot.Capture(new DriveInfo(report), 100);
        Advance(1);
        Check(universe.Autopilot.IsActive(ship.PrimaryDriver), "normal AI decision reconstructs navigation task");
        universe.Autopilot.ResetFlow();
        Advance(1);
        Check(universe.Autopilot.IsActive(ship.PrimaryDriver), "lost runtime task is rebuilt from observations by AI");
        ship.npcHomeObjectId = yard.objectId;
        ship.pose.position = yard.pose.position;
        yard.faction = faction;
        retirementTransitions = MapTransitionActions().Count;
        Call(universe.NpcShips, "NotifyArchivedMovement", ship);
        Check(MapTransitionActions().Count == retirementTransitions + 1,
            "retirement transaction exists before representation transition");
        int representationBefore = ship.RepresentationVersion;
        var mapped = ship.RestoreRepresentation(null);
        Call(universe, "ReplaceRepresentation", ship, mapped);
        Check(universe.ObjectById(ship.objectId) == mapped && mapped.pose.Equals(ship.pose)
            && mapped.RepresentationVersion == representationBefore + 1 && !universe.Autopilot.IsActive(ship.PrimaryDriver),
            "same-ID representation replacement preserves pose and removes stale task");
        Call(universe, "ReplaceRepresentation", mapped, ship);
        retirement = MapTransitionActions()[retirementTransitions];
        MapTransitionActions().RemoveAt(retirementTransitions);
        retirement();
        Check(ship.mapData != null && MapTransitionActions().Count == retirementTransitions,
            "old retirement closure cannot retire a newer representation with the same ID");
        Check(universe.ObjectById(ship.objectId) == ship && ship.RepresentationVersion == representationBefore + 2,
            "representation versions invalidate old queued work");
        ship.npcRetreating = true;
        ship.npcHomeObjectId = 987;
        Call(universe.NpcShips, "PrepareForArchive", mapped, ship);
        Check(ship.npcRetreating && ship.npcHomeObjectId == 987,
            "archive observation does not evaluate retreat or select a route");
        Call(universe.NpcShips, "DecideArchivedRoute", ship);
        Check(!ship.npcRetreating && ship.npcHomeObjectId == 0,
            "only the normal AI decision consumes the new observations");

        object[] evaluation = { 0f, 0f, 101, 2000f, 0f, 101, null };
        Check(!(bool)Call(universe.NpcShips, "EvaluateRetreat", evaluation),
            "unchanged main and zero initial capabilities do not trigger retreat");
        evaluation = new object[] { 0f, 0f, 101, 2000f, 0f, 102, null };
        Check((bool)Call(universe.NpcShips, "EvaluateRetreat", evaluation),
            "backup-console succession triggers retreat floor");
        ship.npcShips.Add(new NpcShipCombatSummary { shipId = 100,
            initialMainConsoleId = 101, mainConsoleId = 102 });
        ship.npcShips.Add(new NpcShipCombatSummary { shipId = 200,
            initialMainConsoleId = 201, mainConsoleId = 201 });
        evaluation = new object[] { ship, null };
        Check((bool)Call(universe.NpcShips, "EvaluateRetreat", evaluation)
            && ship.npcShips[0].retreating && !ship.npcShips[1].retreating,
            "archived retreat summaries remain independent per ship");
    }
}
