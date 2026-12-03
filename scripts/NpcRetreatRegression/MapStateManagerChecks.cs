using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using MapPrefabDocument = RimExodus.Maps.MapPrefabDocument;
using HarmonyLib;
using DeltaV;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal sealed class RegressionLandingMapParent : Settlement
{
    internal int removalProbeCalls;

    internal RegressionLandingMapParent(string defName, int tile, int creationTick)
    {
        def = new WorldObjectDef { defName = defName, label = defName, canBePlayerHome = true };
        creationGameTicks = creationTick;
        var field = HarmonyLib.AccessTools.Field(typeof(WorldObject), "tile");
        var write = new DynamicMethod("InitializeLandingWorksiteTile", typeof(void),
            new[] { field.DeclaringType, field.FieldType }, typeof(RegressionLandingMapParent), true);
        var il = write.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        write.CreateDelegate<Action<WorldObject, PlanetTile>>()(this, new PlanetTile(tile, 0));
    }

    public override bool ShouldRemoveMapNow(out bool alsoRemoveWorldObject)
    {
        removalProbeCalls++;
        alsoRemoveWorldObject = false;
        return false;
    }
}

internal static partial class Program
{
    static Map retiredLandingWorksiteMap;
    static MapParent retiredLandingWorksiteParent;

    static bool ReadRegressionPrefabDirectory(ref string __result)
    {
        __result = Path.Combine(Path.GetTempPath(), "DeltaVRegressionPrefabs");
        return false;
    }

    static IncrementalMapGenerationRequest StartMaterializationFixture(UniverseManager universe,
        PoiState marker, Map map, MapPrefabDocument prefab)
    {
        Find.World.pocketMaps ??= new List<PocketMapParent>();
        Check((bool)Call(universe.MapStates, "TryBeginTransition", marker, MapTransitionKind.Materialize, null),
            "materialization acquires the current marker version");
        var request = new IncrementalMapGenerationRequest { parent = map.Parent };
        universe.MapStates.ConfigureMaterialization(request, marker, marker.RepresentationVersion,
            marker.sourcePrefabPath, prefab);
        return request;
    }

    static void FailMaterializationFixture(UniverseManager universe, IncrementalMapGenerationRequest request,
        Map map, Exception failure)
    {
        var job = Raw(AccessTools.Inner(typeof(IncrementalMapGenerationService), "ActiveJob"));
        AccessTools.Field(job.GetType(), "request").SetValue(job, request);
        AccessTools.Field(job.GetType(), "map").SetValue(job, map);
        AccessTools.Field(job.GetType(), "finalizing").SetValue(job, true);
        Call(universe.Generation ?? new IncrementalMapGenerationService(Current.Game), "CleanupFailed", job, failure);
    }

    static bool PlaceExternalMarkerFixture(Map map, UniverseManager universe, int ownerId)
    {
        ShipStructureChanges.Notify(map, terrainCell: IntVec3.Zero);
        ShipStructureChanges.Notify(map, terrainCell: new IntVec3(1, 0, 0));
        var marker = new CompPrefabObjectSpawner { prefabPath = "Sector/Asteroids/AsteroidSteelSmall.xml" };
        var thing = (Building)Raw(typeof(Building));
        thing.thingIDNumber = 61481;
        marker.parent = thing;
        Set(typeof(ThingWithComps), thing, "comps", new List<ThingComp> { marker });
        universe.MapStates.ExpandPrefabMarkers(new PrefabSpawnContext(map, null, ownerId, IntVec3.Zero,
            Rot4.North, universe), new List<Thing> { thing });
        return false;
    }

    static bool LoadMaterializationChildFixture(ref MapPrefabDocument __result)
    {
        __result = new MapPrefabDocument { name = "child" };
        return false;
    }

    static void CheckPrefabMaterializationStages(UniverseManager universe)
    {
        var instructions = PatchProcessor.GetOriginalInstructions(
            AccessTools.Method(typeof(IncrementalMapGenerationService), "Finish")).ToList();
        int place = instructions.FindIndex(i => i.LoadsField(AccessTools.Field(
            typeof(IncrementalMapGenerationRequest), "afterContentGeneration")));
        int scenario = instructions.FindIndex(i => i.Calls(AccessTools.Method(typeof(Scenario), "PostMapGenerate")));
        int initialize = instructions.FindIndex(i => i.Calls(AccessTools.Method(typeof(Map), "FinalizeInit")));
        int generated = instructions.FindIndex(i => i.Calls(AccessTools.Method(typeof(MapComponentUtility), "MapGenerated")));
        int complete = instructions.FindIndex(i => i.LoadsField(AccessTools.Field(
            typeof(IncrementalMapGenerationRequest), "onComplete")));
        Check(place >= 0 && place < scenario && scenario < initialize && initialize < generated && generated < complete,
            "generation supplies POI content before scenario, first mesh initialization and component callbacks");

        var parent = new PoiState(61480, "cluster test", Vector3.forward, 0f, 2)
            { sourcePrefabPath = "fixture.xml" };
        var prefab = new MapPrefabDocument { name = "cluster", size = new IntVec2(1, 1) };
        Map map = TestMap(61480);
        map.mapPawns = new MapPawns(map);
        map.passingShipManager = new PassingShipManager(map);
        prefab.foundations.Add(new RimExodus.Maps.PrefabFoundationEntry { pos = IntVec3.Zero,
            def = map.terrainGrid.topGrid[0] });
        var patch = new Harmony("DeltaV.Regression.MaterializationChildren");
        patch.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message),
                new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(IgnoreMaterializationMessage)));
        patch.Patch(AccessTools.Method(typeof(MapPrefab), nameof(MapPrefab.LoadRelative)),
            prefix: new HarmonyMethod(typeof(Program), nameof(LoadMaterializationChildFixture)));
        patch.Patch(AccessTools.Method(typeof(MapPrefab), "SpawnSpaceObject"),
            prefix: new HarmonyMethod(typeof(Program), nameof(PlaceExternalMarkerFixture)));
        patch.Patch(AccessTools.Method(typeof(PrefabObjectMarkerUtility), "DestroyMarker"),
            prefix: new HarmonyMethod(typeof(Program), nameof(IgnoreMaterializationMessage)));
        universe.RegisterObject(parent);
        var originals = universe.objects.ToHashSet();
        int initialActions = MapTransitionActions().Count;
        try
        {
            var stale = StartMaterializationFixture(universe, parent, map, prefab);
            Call(universe.MapStates, "CancelTransition", parent.objectId, MapTransitionKind.Materialize);
            try { stale.afterContentGeneration(map); throw new Exception("stale marker was placed"); }
            catch (OperationCanceledException ex) { stale.onFailure(ex); }
            Check(universe.objects.ToHashSet().SetEquals(originals), "stale materialization creates no objects");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var request = StartMaterializationFixture(universe, parent, map, prefab);
                request.afterContentGeneration(map);
                Check(universe.MapStates.PendingTransitionName(parent.objectId) == "Materialize"
                    && MapTransitionActions().Count == initialActions,
                    "repeated structural notifications during placement retain the materialization transaction");
                Check(universe.FrameOf(map)?.externalPrefabGenerationCompleted == true
                    && universe.objects.Except(originals).OfType<PoiState>().Count() == 1,
                    "initialization sees the populated container and exactly one child on each attempt");
                request.onFailure(new InvalidOperationException("simulated initialization failure"));
                Check(universe.objects.ToHashSet().SetEquals(originals) && !parent.externalPrefabGenerationCompleted,
                    "initialization failure restores the original marker and rolls back only its child batch");
            }
            var successful = StartMaterializationFixture(universe, parent, map, prefab);
            successful.afterContentGeneration(map);
            successful.onComplete(map);
            Check(universe.MapStates.PendingTransitionName(parent.objectId) == "StructureReview"
                && MapTransitionActions().Count == initialActions + 1,
                "completed materialization hands the populated map to one coalesced structure review");
            ShipStructureChanges.Notify(map, terrainCell: IntVec3.Zero);
            Check(MapTransitionActions().Count == initialActions + 1,
                "another structure change before the frame boundary reuses the queued review");
        }
        finally
        {
            patch.UnpatchAll(patch.Id);
            foreach (var obj in universe.objects.Except(originals).ToList()) universe.UnregisterObject(obj);
            if (universe.ObjectById(parent.objectId) == parent) universe.UnregisterObject(parent);
            Find.World.pocketMaps.Remove((PocketMapParent)map.Parent);
            MapTransitionActions().RemoveRange(initialActions, MapTransitionActions().Count - initialActions);
            Find.Maps.Remove(map);
        }
    }

    static bool RemoveLandingWorksiteMap(Map map, bool notifyPlayer)
    {
        retiredLandingWorksiteMap = map;
        Find.Maps.Remove(map);
        return false;
    }

    static bool DestroyLandingWorksiteParent(MapParent __instance)
    {
        retiredLandingWorksiteParent = __instance;
        OrbitalPoiRegistry.NotifyDestroyed(__instance);
        return false;
    }

    static void CheckMapStateManager(UniverseManager universe)
    {
        int previousTick = Find.TickManager.TicksGame;
        int previousDays = DeltaVMod.CurrentSettings.exactMapRetentionDays;
        var prefabCatalogPatch = new HarmonyLib.Harmony("DeltaV.Regression.PrefabCatalog");
        prefabCatalogPatch.Patch(HarmonyLib.AccessTools.PropertyGetter(typeof(MapPrefab),
                nameof(MapPrefab.PrefabDirectory)),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(ReadRegressionPrefabDirectory)));
        var marker = new PoiState(58901, "retention fixture", Vector3.forward, 0f, 123)
        {
            sourcePrefabPath = "Sector/Stations/SectorTradeStation.xml",
            sourcePrefabCategoryPath = new System.Collections.Generic.List<string> { "structures", "trade-station" },
            sourcePrefabSeed = 123,
            externalPrefabGenerationCompleted = true
        };
        try
        {
            universe.RegisterObject(marker);
            Check(universe.MapStates.StateOf(marker) == SpaceMapStateKind.Unmaterialized
                && universe.MapStates.RetentionInfo(marker.objectId).coldRebuild,
                "map-state manager derives cold unmaterialized state from the representation and one-shot fact");
            var copied = new SpaceObject();
            marker.CopyFactsTo(copied);
            Check(copied.objectId == marker.objectId && copied.sourcePrefabPath == marker.sourcePrefabPath
                && copied.sourcePrefabSeed == 123 && copied.externalPrefabGenerationCompleted
                && copied.sourcePrefabCategoryPath.SequenceEqual(marker.sourcePrefabCategoryPath),
                "SpaceObject identity and prefab provenance survive representation replacement");

            var content = (ModContentPack)Raw(typeof(ModContentPack));
            typeof(ModContentPack).GetField("rootDirInt", Private)
                .SetValue(content, new DirectoryInfo(Directory.GetCurrentDirectory()));
            typeof(Mod).GetField("intContent", Private)
                .SetValue(LoadedModManager.GetMod<DeltaVMod>(), content);
            var roots = SectorGenerationTable.Defaults();
            CheckPrefabMaterializationStages(universe);
            string categoryFallback = SectorGenerationTable.ResolveFrozenPrefab(roots,
                "Sector/Stations/RemovedTradeStation.xml", marker.sourcePrefabCategoryPath, marker.sourcePrefabSeed);
            Check(categoryFallback == "Sector/Stations/SectorTradeStation.xml",
                "missing frozen prefab falls back to the deepest surviving category");
            string globalFallback = SectorGenerationTable.ResolveFrozenPrefab(roots,
                "Sector/Stations/RemovedTradeStation.xml", new[] { "removed", "category" }, marker.sourcePrefabSeed);
            Check(!globalFallback.NullOrEmpty()
                && globalFallback == SectorGenerationTable.ResolveFrozenPrefab(roots,
                    "Sector/Stations/RemovedTradeStation.xml", new[] { "removed", "category" }, marker.sourcePrefabSeed),
                "missing category falls back to the global pool deterministically");

            Set(Find.TickManager, "ticksGameInt", 120000);
            DeltaVMod.CurrentSettings.exactMapRetentionDays = 2;
            universe.MapStates.SetManualKeepExact(marker.objectId, true);
            SpaceMapRetentionInfo kept = universe.MapStates.RetentionInfo(marker.objectId);
            Check(kept.manualKeepExact && kept.lastMeaningfulPlayerContactTick == 120000,
                "manual exact retention is manager-owned and refreshes meaningful contact");
            universe.MapStates.SetManualKeepExact(marker.objectId, false);
            SpaceMapRetentionInfo automatic = universe.MapStates.RetentionInfo(marker.objectId);
            Check(automatic.exactRetentionExpiryTick == 240000,
                "exact-retention expiry is derived from game ticks and current world setting");
            Set(Find.TickManager, "ticksGameInt", 240000);
            Check((bool)Call(universe.MapStates, "ExactRetentionExpired", marker),
                "retention expires at the derived game tick");

            Check((bool)Call(universe.MapStates, "TryBeginTransition", marker,
                    MapTransitionKind.Sleep, null)
                && !(bool)Call(universe.MapStates, "TryBeginTransition", marker,
                    MapTransitionKind.Sleep, null),
                "one manager transaction is admitted per object and duplicate intent is merged");
            Check((bool)Call(universe.MapStates, "TryBeginTransition", marker,
                    MapTransitionKind.Restore, null)
                && universe.MapStates.PendingTransitionName(marker.objectId) == "Restore",
                "higher-priority restoration replaces a lower-priority pending transition");
            Call(universe.MapStates, "CancelTransition", marker.objectId, MapTransitionKind.Restore);

            Check(universe.MapStates.RequestPermanentRetirement(marker, "regression fixture"),
                "permanent retirement is accepted only through the manager");
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
            Check(universe.ObjectById(marker.objectId) == null
                && universe.MapStates.StateOf(marker.objectId) == SpaceMapStateKind.Deleted,
                "permanent retirement unregisters the object without a second identity or tombstone");
            CheckEmptyLandingWorksiteRetirement(universe);
        }
        finally
        {
            if (universe.ObjectById(marker.objectId) is SpaceObject remaining)
                universe.UnregisterObject(remaining);
            Set(Find.TickManager, "ticksGameInt", previousTick);
            DeltaVMod.CurrentSettings.exactMapRetentionDays = previousDays;
            prefabCatalogPatch.UnpatchAll(prefabCatalogPatch.Id);
        }
    }

    static void CheckEmptyLandingWorksiteRetirement(UniverseManager universe)
    {
        var harmony = new HarmonyLib.Harmony("DeltaV.Regression.EmptyLandingWorksite");
        sbyte oldMapIndex = Current.Game.currentMapIndex;
        WorldGrid oldGrid = Find.World.grid;
        var fixtureLayer = (PlanetLayer)Raw(typeof(PlanetLayer));
        Set(fixtureLayer, "def", new PlanetLayerDef { isSpace = true });
        Find.World.grid = (WorldGrid)Raw(typeof(WorldGrid));
        Set(Find.World.grid, "planetLayers", new Dictionary<int, PlanetLayer> { [0] = fixtureLayer });
        var map = TestMap(58902);
        map.generationTick = 24680;
        var parent = new RegressionLandingMapParent("SpaceSettlement", 0, map.generationTick);
        map.info.parent = parent;
        Array.Fill(map.terrainGrid.topGrid, TerrainDefOf.Space);
        map.wasSpawnedViaGravShipLanding = true;
        map.mapPawns = new MapPawns(map);
        var native = new PoiState
        {
            objectId = 58902,
            kind = PoiKind.NativeParent,
            nativeParent = parent,
            map = map,
            envLabel = "landing worksite",
            pose = new SpacePose(Vector3.forward, 0f),
            baseTag = SpaceObjectTag.Marker | SpaceObjectTag.GravityRegion
        };
        retiredLandingWorksiteMap = null;
        retiredLandingWorksiteParent = null;
        Current.Game.currentMapIndex = -1;
        universe.RegisterObject(native);
        DeltaVPocketMapMetadata.MarkWorksite(map);
        try
        {
            Check(SpaceMapStateManager.UsesStructureRetirement(native)
                && !SpaceMapStateManager.HasMapSupport(native),
                "empty native landing worksite enters the shared structure-retirement path");
            harmony.Patch(HarmonyLib.AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap),
                    new[] { typeof(Map), typeof(bool) }),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(RemoveLandingWorksiteMap)));
            harmony.Patch(HarmonyLib.AccessTools.Method(typeof(MapParent), nameof(MapParent.Destroy)),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(DestroyLandingWorksiteParent)));
            Check(universe.MapStates.RecycleUnsupportedMap(map)
                && retiredLandingWorksiteMap == map && retiredLandingWorksiteParent == parent
                && !Find.Maps.Contains(map) && universe.ObjectById(native.objectId) == null
                && parent.removalProbeCalls == 0,
                "shared structure retirement removes an empty native worksite and all of its mirrors");
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            Current.Game.currentMapIndex = oldMapIndex;
            if (universe.ObjectById(native.objectId) == native)
            {
                native.map = null;
                universe.UnregisterObject(native);
            }
            Find.Maps.Remove(map);
            Find.World.grid = oldGrid;
        }
    }
}
