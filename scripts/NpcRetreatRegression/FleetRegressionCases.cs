using System;
using System.Collections.Generic;
using System.Linq;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    const int DefaultFleetJobs = 4;

    // Each action runs once in a fresh process. Only the named scenarios construct a map or universe.
    static readonly Dictionary<string, Action> FleetCases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ship-layer-control"] = () => CheckShipMapLayerControl(CreateMapWorld()),
        ["ship-layer-ownership"] = () => CheckShipMapLayerOwnership(CreateMapWorld()),
        ["ship-layer-render-order"] = () => CheckShipMapLayerRenderOrder(CreateMapWorld()),
        ["ship-layer-transfer"] = () => CheckShipMapLayerTransfer(CreateMapWorld()),
        ["ship-layer-retirement"] = () => CheckShipMapLayerRetirement(CreateMapWorld()),
        ["maintenance-hatch"] = () => CheckMaintenanceHatch(CreateMapWorld()),
        ["roof-launch-focus"] = () => CheckRoofLaunchFocus(CreateMapWorld()),
        ["focus-view-policy"] = () => CheckFocusViewPolicy(CreateMapWorld()),
        ["control-ownership"] = () => CheckControlOwnership(CreateMapWorld()),
        ["launch-control-rebinding"] = () => CheckLaunchControlRebinding(CreateMapWorld()),
        ["manual-fire"] = () => CheckManualFleetFire(CreateMapWorld()),
        ["personnel-live-fire"] = () => CheckPersonnelLiveFire(CreateMapWorld()),
        ["automatic-strategy"] = () => CheckAutomaticFleetStrategy(CreateMapWorld()),
        ["fighter-pursuit-shot"] = () => CheckFighterPursuitShot(CreateMapWorld()),
        ["nested-relay"] = () => CheckNestedFleetRelay(CreateMapWorld()),
        ["events"] = () => { CreateRegressionGame(); CheckFleetEventHub(); },
        ["bundled-graphs"] = CheckFleetBundledGraphs,
        ["graph-validation"] = CheckFleetGraphValidation,
        ["graph-clipboard"] = CheckFleetGraphClipboard,
        ["graph-targets"] = () => CheckFleetGraphTargets(InstallUniverse(CreateRegressionGame())),
        ["graph-catalog"] = CheckFleetGraphCatalog,
        ["graph-signals"] = () => CheckFleetGraphSignals(InstallUniverse(CreateRegressionGame())),
        ["formation"] = () => { CreateRegressionGame(); InstallSphereGeometry(Find.World); CheckFleetFormation(); },
        ["personnel-exit"] = CheckPersonnelExitReservations,
        ["launch-gate"] = () => CheckFleetLaunchGate(CreateMapWorld()),
        ["launch-followers"] = () => CheckFleetLaunchFollowers(CreateMapWorld()),
        ["management-subjects"] = () => CheckFleetManagementSubjects(CreateMapWorld()),
        ["tree-edits"] = () => CheckFleetTreeEdits(CreateMapWorld()),
        ["fleet-succession"] = () => CheckFleetSuccession(CreateMapWorld()),
        ["mech-retaliation"] = () => CheckBoarderRetaliation(CreateMapWorld()),
        ["mech-roof-breach"] = () => CheckBoarderBreach(CreateMapWorld()),
        ["pursuit-default"] = CheckPursuitNormalization,
        ["npc-pursuit"] = CheckNpcPursuit,
        ["tree-widget"] = CheckDraggableTree,
        ["player-recovery"] = () => CheckPlayerFleetRecovery(CreateMapWorld()),
        ["npc-recovery"] = () => CheckNpcFleetRecovery(CreateMapWorld())
    };

    static Faction FleetEnemy;
    static UniverseManager CreateMapWorld(string storageRoot = null)
    {
        Game game = CreateRegressionGame();
        if (storageRoot != null)
            VanillaGameFixture.LoadStorageDefs(storageRoot, (ok, label) => { if (!ok) throw new InvalidOperationException(label); });
        GuardModsConfig();
        InstallMapFixtureDefs();
        InstallSphereGeometry(Find.World);
        var universe = InstallUniverse(game);
        InstallSceneUi();
        var player = (Faction)Raw(typeof(Faction));
        FleetEnemy = (Faction)Raw(typeof(Faction));
        player.def = new FactionDef { isPlayer = true };
        FleetEnemy.def = new FactionDef();
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = FleetEnemy, kind = FactionRelationKind.Hostile } });
        Set(FleetEnemy, "relations", new List<FactionRelation> { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
        Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
        Set(Find.World.factionManager, "ofPlayer", player);
        ThingDefOf.PilotConsole = TestBuildingDef("fleetConsole");
        return universe;
    }

    static MapSpaceObject FleetMap(UniverseManager universe, int id)
    {
        var frame = new MapSpaceObject(id, TestMap(id), new SpacePose(Vector3.forward, 0f));
        universe.RegisterObject(frame);
        return frame;
    }

    static void RunFleetWorker(string name)
    {
        using var logs = Log.LockMessages();
        DeepProfiler.enabled = false;
        InstallRegressionSettings();
        FleetCases[name]();
        if (checks == 0) throw new InvalidOperationException($"Fleet case {name} ran no checks");
    }

    static void RunFleetSuite(int jobs, string[] requested)
    {
        var cases = FleetCases.Keys.ToDictionary(name => name, name => (Action)(() => RunFleetWorker(name)), FleetCases.Comparer);
        int passed = RegressionCaseRunner.Run("Fleet", cases, requested, jobs, timeoutSeconds: 120);
        if (!RegressionCaseRunner.IsWorker) Console.WriteLine($"Fleet assertions passed: {passed}");
    }
}
