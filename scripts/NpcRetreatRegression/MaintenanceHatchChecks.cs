using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using DeltaV;
using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

internal static partial class Program
{
    static readonly HashSet<Map> hatchFixtureMaps = new();
    static Map nextHatchRoof;
    static int hatchGenerations;
    static bool HatchGenerateLayer(ref Map __result)
    { hatchGenerations++; __result = nextHatchRoof; return false; }
    static bool HatchWalkable(IntVec3 c, Map map, ref bool __result)
    {
        if (!hatchFixtureMaps.Contains(map)) return true;
        __result = c.InBounds(map);
        return false;
    }

    static bool HatchPortalSpawn(Thing newThing, IntVec3 loc, Map map, ref Thing __result)
    {
        if (newThing is not Building_MaintenanceHatch portal) return true;
        Set(typeof(Thing), portal, "positionInt", loc);
        PlaceFixtureBuilding(portal, map);
        portal.containerProxy = new PortalContainerProxy { portal = portal };
        __result = portal;
        return false;
    }

    static bool HatchPortalDestroy(Building __instance)
    {
        if (__instance is not Building_MaintenanceHatch portal) return true;
        portal.CancelLoading();
        if (portal.Spawned) RemoveFixtureBuilding(portal, portal.Map);
        Set(typeof(Thing), portal, "mapIndexOrState", (sbyte)-2);
        return false;
    }

    static bool HatchDrop(Thing thing, IntVec3 dropCell, Map map, ref Thing resultingThing, ref bool __result)
    {
        if (!hatchFixtureMaps.Contains(map)) return true;
        Check(dropCell.InBounds(map) && dropCell.Standable(map), "native portal requests a supported arrival cell");
        ProbeSpawnCargo(thing, dropCell, map);
        resultingThing = thing;
        __result = true;
        return false;
    }

    static void CheckMaintenanceHatch(UniverseManager universe)
    {
        using var odyssey = new FixtureOdyssey();
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        Set(Find.FactionManager, "allFactions", new List<Faction> { Faction.OfPlayer, FleetEnemy });
        var owner = FleetMap(universe, 89001);
        var roof = TestMap(89002);
        var cell = new IntVec3(2, 0, 2);
        var foundation = FixtureFoundation("hatchFoundation");
        var deck = DefDatabase<TerrainDef>.GetNamedSilentFail("DeltaV_RoofDeck");
        if (deck == null)
        {
            deck = FixtureFoundation("DeltaV_RoofDeck");
            DefDatabase<TerrainDef>.Add(deck);
        }
        SetFixtureFoundation(owner.map, cell, foundation, owner.objectId);
        SetFixtureFoundation(roof, cell, deck, owner.objectId);
        foreach (IntVec3 c in roof.AllCells) roof.terrainGrid.topGrid[roof.cellIndices.CellToIndex(c)] = TerrainDefOf.Space;
        owner.map.roofGrid = new RoofGrid(owner.map);
        var roofs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(owner.map.roofGrid);
        roofs[owner.map.cellIndices.CellToIndex(cell)] = new RoofDef { defName = "hatchSolidRoof" };
        var inside = (Building_MaintenanceHatch)Raw(typeof(Building_MaintenanceHatch));
        DeltaVDefOf.DeltaV_MaintenanceHatch = HatchEndpointDef("DeltaV_MaintenanceHatch");
        DeltaVDefOf.DeltaV_MaintenanceHatchExit = HatchEndpointDef("DeltaV_MaintenanceHatchExit");
        inside.def = DeltaVDefOf.DeltaV_MaintenanceHatch;
        inside.thingIDNumber = 89003;
        Set(typeof(Thing), inside, "positionInt", cell);
        Set(typeof(Thing), inside, "factionInt", Faction.OfPlayer);
        PlaceFixtureBuilding(inside, owner.map);
        inside.containerProxy = new PortalContainerProxy { portal = inside };
        foreach (Map map in new[] { owner.map, roof })
        {
            hatchFixtureMaps.Add(map);
            map.mapPawns = new MapPawns(map);
            map.lordManager = (LordManager)Raw(typeof(LordManager));
            map.lordManager.lords = new List<Lord>();
        }
        var hooks = new Harmony("DeltaV.Tests.MaintenanceHatch");
        var boundary = MapRuntime.Current.FrameTransitions;
        try
        {
            hooks.Patch(AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Walkable)),
                prefix: new HarmonyMethod(typeof(Program), nameof(HatchWalkable)));
            hooks.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn),
                new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(HatchPortalSpawn)));
            hooks.Patch(AccessTools.Method(typeof(Building), nameof(Building.Destroy)),
                prefix: new HarmonyMethod(typeof(Program), nameof(HatchPortalDestroy)));
            hooks.Patch(AccessTools.Method(typeof(GenDrop), nameof(GenDrop.TryDropSpawn)),
                prefix: new HarmonyMethod(typeof(Program), nameof(HatchDrop)));
            hooks.Patch(AccessTools.Method(typeof(ShipPocketMapFactory), "GenerateLayer"),
                prefix: new HarmonyMethod(typeof(Program), nameof(HatchGenerateLayer)));
            hooks.Patch(AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofLaunchDestroyMap)));
            hooks.CreateClassProcessor(typeof(Patch_SpaceScatterCargo_Register)).Patch();
            hooks.CreateClassProcessor(typeof(Patch_SpaceScatterCargo_Deregister)).Patch();
            nextHatchRoof = roof; hatchGenerations = 0;
            Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(owner.map);
            universe.ShipStructure.For(owner.map);
            Check(inside.IsEnterable(out _), "the actual ladder accepts entry without an allocated roof");
            CheckNativePortal(inside, owner.map);
            Check(owner.RoofMap == null && hatchGenerations == 0,
                "native dialog acceptance and cancellation allocate no roof or hidden endpoint");
            CheckHatchPortalSave(inside);

            var pawn = (ReceivingPawn)Raw(typeof(ReceivingPawn));
            pawn.def = TestBuildingDef("hatchPassenger"); pawn.def.category = ThingCategory.Pawn;
            pawn.thingIDNumber = 89007; pawn.stackCount = 1; pawn.jobs = new Pawn_JobTracker(pawn);
            JobDefOf.EnterPortal ??= new JobDef { defName = "EnterPortal" };
            pawn.jobs.jobQueue.EnqueueLast(new Job { def = JobDefOf.EnterPortal, targetA = inside });
            boundary.Run();
            Check(owner.RoofMap == null && hatchGenerations == 0, "queued entry retains only its actual ladder target");
            pawn.jobs.jobQueue.Clear(null, canReturnToPool: false);

            var cargo = (ReceivingItem)Raw(typeof(ReceivingItem));
            cargo.def = TestBuildingDef("hatchCargo"); cargo.def.category = ThingCategory.Item;
            cargo.def.stackLimit = 75; cargo.stackCount = 7; cargo.thingIDNumber = 89004;
            var row = new TransferableOneWay(); row.things.Add(cargo);
            inside.AddToTheToLoadList(row, 7);
            Check(inside.containerProxy.TryAdd(cargo, false) && cargo.Map == roof && cargo.stackCount == 7
                && !inside.LoadInProgress && hatchGenerations == 1,
                "first actual native delivery creates the roof and delivers the original stack once");
            var outside = Building_MaintenanceHatch.At(roof, cell);
            Check(outside != null && outside.GetOtherMap() == owner.map
                && inside.GetDestinationLocation() == cell && outside.GetDestinationLocation() == cell,
                "roof initialization provides the visible return endpoint at the same cell");
            Check(owner.map.listerThings.AllThings.OfType<MapPortal>().Count() == 1
                && roof.listerThings.AllThings.OfType<MapPortal>().Count() == 1,
                "there are exactly two visible portals and no hidden interior endpoint");
            CheckNativePortal(outside, roof);
            CheckHatchPortalSave(outside);
            boundary.Run();
            Check(owner.RoofMap == roof, "shared Items notification retains a roof containing one stack");
            ProbeSpawnCargo(pawn, cell, roof);
            var pawnRow = new TransferableOneWay(); pawnRow.things.Add(pawn);
            inside.AddToTheToLoadList(pawnRow, 1);
            inside.OnEntered(pawn);
            Check(pawn.swapped && !inside.LoadInProgress, "arrival retains native passenger accounting and PostSwapMap");
            cargo.DeSpawn();
            outside.AddToTheToLoadList(row, 7);
            Check(outside.containerProxy.TryAdd(cargo, false) && cargo.Map == owner.map && cargo.stackCount == 7
                && !outside.LoadInProgress, "return transfer preserves stack identity and count");
            boundary.Run();
            Check(owner.RoofMap == roof, "one remaining pawn prevents reclamation after the cargo leaves");
            pawn.DeSpawn();
            boundary.Run();
            Check(owner.RoofMap == null && !Find.Maps.Contains(roof) && inside.Spawned,
                "last occupant removal reclaims the roof through structure events while the ladder survives");

            // An order continues to target the permanent ladder across layer reclamation.
            var secondRoof = TestMap(89009);
            hatchFixtureMaps.Add(secondRoof);
            secondRoof.mapPawns = new MapPawns(secondRoof);
            secondRoof.lordManager = (LordManager)Raw(typeof(LordManager));
            secondRoof.lordManager.lords = new List<Lord>();
            foreach (IntVec3 c in secondRoof.AllCells) secondRoof.terrainGrid.topGrid[secondRoof.cellIndices.CellToIndex(c)] = TerrainDefOf.Space;
            SetFixtureFoundation(secondRoof, cell, deck, owner.objectId);
            nextHatchRoof = secondRoof;
            cargo.DeSpawn();
            inside.AddToTheToLoadList(row, 7);
            inside.containerProxy.TryAdd(cargo, false);
            outside = Building_MaintenanceHatch.At(secondRoof, cell);
            Check(hatchGenerations == 2 && cargo.Map == secondRoof && outside != null,
                "the next actual delivery regenerates the roof through the same initializer");
            boundary.Run();

            var corpse = (CarriedRoofCorpse)Raw(typeof(CarriedRoofCorpse));
            corpse.def = TestBuildingDef("hatchMechCorpse"); corpse.def.category = ThingCategory.Item;
            corpse.def.stackLimit = 1; corpse.stackCount = 1; corpse.thingIDNumber = 89005;
            var body = new ThingOwner<Pawn>(corpse, true, LookMode.Deep, false);
            Set(typeof(Corpse), corpse, "innerContainer", body);
            var deadMech = ArchiveDeadPawn(89006);
            deadMech.stackCount = 1; deadMech.def.stackLimit = 1; deadMech.def.defName = "Mech_Scyther";
            Check(body.TryAdd(deadMech, false), "corpse fixture contains its original dead pawn");
            ProbeSpawnCargo(corpse, cell, secondRoof);
            corpse.DeSpawn();
            var corpseRow = new TransferableOneWay(); corpseRow.things.Add(corpse);
            outside.AddToTheToLoadList(corpseRow, 1);
            Check(outside.containerProxy.TryAdd(corpse, false) && corpse.Map == owner.map
                && corpse.InnerPawn.thingIDNumber == 89006 && !outside.LoadInProgress,
                "native corpse transfer retains the original corpse and inner pawn");

            inside.AddToTheToLoadList(row, 2);
            outside.AddToTheToLoadList(corpseRow, 1);
            // Publish the same roof event as native construction, leaving terrain allocation to the fixture.
            var oldRoof = roofs[owner.map.cellIndices.CellToIndex(cell)];
            roofs[owner.map.cellIndices.CellToIndex(cell)] = null;
            SetFixtureFoundation(secondRoof, cell, null, 0);
            Check(!inside.IsEnterable(out _) && !outside.IsEnterable(out _), "roof loss invalidates both directions");
            universe.ShipStructure.NotifyRoof(owner.map, cell, oldRoof, null);
            Check(outside.Destroyed && !inside.LoadInProgress && !outside.LoadInProgress && inside.Spawned,
                "structural invalidation cancels native loading and removes only the derived hatch");
            Check(cargo.Map == secondRoof && corpse.Map == owner.map,
                "endpoint invalidation does not destroy transferred cargo or corpses");
            roofs[owner.map.cellIndices.CellToIndex(cell)] = oldRoof;
            SetFixtureFoundation(secondRoof, cell, deck, owner.objectId);
            universe.ShipStructure.NotifyRoof(owner.map, cell, null, oldRoof);
            Check(Building_MaintenanceHatch.At(secondRoof, cell)?.IsEnterable(out _) == true,
                "roof restoration recreates its hatch through the existing structural subscription");
            RemoveFixtureBuilding(inside, owner.map);
            Check(Building_MaintenanceHatch.At(secondRoof, cell) == null,
                "removing the ladder removes its counterpart through membership notification");
            CheckHatchDefinitions();
        }
        finally { hooks.UnpatchAll(hooks.Id); hatchFixtureMaps.Clear(); nextHatchRoof = null; }
    }

    static ThingDef HatchEndpointDef(string name)
    {
        var def = TestBuildingDef(name);
        def.thingClass = typeof(Building_MaintenanceHatch);
        def.passability = Traversability.Standable;
        def.useHitPoints = false;
        def.bringAlongOnGravship = name == "DeltaV_MaintenanceHatch";
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    static void CheckHatchPortalSave(Building_MaintenanceHatch portal)
    {
        string path = Path.Combine(RegressionCaseRunner.DirectoryForCase, "hatch-portal.xml");
        var cargo = (Thing)Raw(typeof(Thing));
        cargo.def = TestBuildingDef("savedHatchCargo"); cargo.def.category = ThingCategory.Item;
        cargo.def.stackLimit = 75; cargo.stackCount = 9; cargo.thingIDNumber = 89008;
        var row = new TransferableOneWay(); row.things.Add(cargo);
        portal.AddToTheToLoadList(row, 4);
        try
        {
            Scribe.saver.InitSaving(path, "endpoint");
            portal.ExposeData();
            Scribe.saver.FinalizeSaving();
            var loaded = new Building_MaintenanceHatch();
            Scribe.loader.InitLoading(path);
            Scribe.loader.curParent = loaded;
            loaded.ExposeData();
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(loaded);
            var directory = (LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                .GetValue(Scribe.loader.crossRefs);
            directory.RegisterLoaded(cargo);
            Scribe.loader.FinalizeLoading();
            Check(loaded.def == portal.def && loaded.thingIDNumber == portal.thingIDNumber,
                "native Scribe retains the actual endpoint identity and Def");
            Check(loaded.leftToLoad.Count == 1 && loaded.leftToLoad[0].AnyThing == cargo
                && loaded.leftToLoad[0].CountToTransfer == 4,
                "native Scribe retains the partial loading list without duplicate binding state");
        }
        finally { Scribe.ForceStop(); portal.CancelLoading(); }
    }

    static void CheckHatchDefinitions()
    {
        foreach (string version in new[] { "1.6", "1.7" })
        {
            var xml = XDocument.Load(Path.Combine(version, "Defs/ThingDefs_Buildings/DeltaV_MaintenanceHatch.xml"));
            var defs = xml.Root.Elements().ToList();
            var ladder = defs.Single(e => e.Element("defName")?.Value == "DeltaV_MaintenanceHatch");
            var hatch = defs.Single(e => e.Element("defName")?.Value == "DeltaV_MaintenanceHatchExit");
            Check(defs.Count == 2 && defs.All(e => e.Element("thingClass")?.Value == "DeltaV.Building_MaintenanceHatch"),
                version + " has exactly two visible Defs sharing the native portal implementation");
            Check(ladder.Element("size")?.Value == "(1,1)" && ladder.Element("passability")?.Value == "Standable"
                && ladder.Element("terrainAffordanceNeeded")?.Value == "Substructure", version + " ladder occupies one walkable foundation tile");
            Check(hatch.Element("bringAlongOnGravship")?.Value == "false"
                && hatch.Element("building")?.Element("isEdifice")?.Value == "false",
                version + " only the interior ladder enters the ship transfer manifest");
            Check(ladder.Element("graphicData")?.Element("texPath")?.Value != hatch.Element("graphicData")?.Element("texPath")?.Value,
                version + " ladder and hatch have distinct artwork");
        }
    }
}
