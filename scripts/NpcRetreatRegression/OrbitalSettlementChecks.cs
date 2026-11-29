using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DeltaV;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckOrbitalSettlement(UniverseManager universe, Faction faction)
    {
        ThingDef previousAnchor = ThingDefOf.GravAnchor;
        ThingDef previousConsole = ThingDefOf.PilotConsole;
        WorldGrid previousGrid = Find.World.grid;
        FactionManager previousFactions = Find.World.factionManager;
        Map map = TestMap(58920);
        Map nativeMap = TestMap(58930);
        Map surfaceMap = TestMap(58931);
        PoiState native = null;
        try
        {
            var spaceLayer = (PlanetLayer)Raw(typeof(PlanetLayer));
            Set(spaceLayer, "def", new PlanetLayerDef { isSpace = true });
            var surfaceLayer = (PlanetLayer)Raw(typeof(PlanetLayer));
            Set(surfaceLayer, "def", new PlanetLayerDef { isSpace = false });
            Find.World.grid = (WorldGrid)Raw(typeof(WorldGrid));
            Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
            Set(Find.World.factionManager, "ofPlayer", faction);
            Set(Find.World.grid, "planetLayers", new Dictionary<int, PlanetLayer>
            {
                [0] = spaceLayer,
                [1] = surfaceLayer
            });

            ThingDefOf.GravAnchor = TestBuildingDef("regressionGravAnchor");
            ThingDefOf.PilotConsole = TestBuildingDef("regressionAnchorConsole");
            var container = new MapSpaceObject(58920, map, new SpacePose(Vector3.forward, 0f));
            universe.RegisterObject(container);
            ShipStructureIndex.MapView view = universe.ShipStructure.For(map);
            int revision = universe.ShipStructure.RevisionOf(map, ShipStructureAspect.Anchor);

            Building anchor = CreateFixtureBuilding(ThingDefOf.GravAnchor, 58921,
                new IntVec3(2, 0, 2), Rot4.North, faction);
            PlaceFixtureBuilding(anchor, map);
            Check(view.GravAnchorCount == 1
                && universe.ShipStructure.RevisionOf(map, ShipStructureAspect.Anchor) != revision
                && container.IsAnchored,
                "grav-anchor spawn incrementally updates the map index, anchor revision and container tag");

            RemoveFixtureBuilding(anchor, map);
            Check(view.GravAnchorCount == 0 && !container.IsAnchored,
                "grav-anchor despawn incrementally clears the map index and container tag");

            CompDeltaVPilotConsole console = AddTestConsole(map, faction, 58922);
            ShipStructureChanges.Notify(map, building: (Building)console.parent);
            PlaceFixtureBuilding(anchor, map);
            var foundation = new ScopedFoundation(console.Ship) { member = anchor };
            var provider = new ProviderObject(container.objectId, map, container.pose, foundation);
            universe.objects.Remove(container);
            universe.objects.Add(provider);
            Set(universe, "objectById", null);
            _ = foundation.StructuralState;
            universe.ShipStructure.Changed(map);
            Check(foundation.StructuralState.HasGravAnchor,
                "a grav anchor routed into a ship domain is available through the ship structure cache");

            var parent = new RegressionLandingMapParent("SpaceSettlement", 0, 0);
            parent.SetFaction(faction);
            nativeMap.info.parent = parent;
            native = new PoiState(58930, (MapParent)null)
            {
                map = nativeMap,
                nativeParent = parent,
                pose = new SpacePose(Vector3.forward, 0f)
            };
            universe.RegisterObject(native);
            var surfaceParent = new RegressionLandingMapParent("SurfaceSettlement", 0, 0);
            var tileField = HarmonyLib.AccessTools.Field(typeof(WorldObject), "tile");
            var setTile = new DynamicMethod("SetOrbitalSettlementFixtureTile", typeof(void),
                new[] { tileField.DeclaringType, tileField.FieldType }, typeof(Program), true);
            var tileIl = setTile.GetILGenerator();
            tileIl.Emit(OpCodes.Ldarg_0);
            tileIl.Emit(OpCodes.Ldarg_1);
            tileIl.Emit(OpCodes.Stfld, tileField);
            tileIl.Emit(OpCodes.Ret);
            setTile.CreateDelegate<System.Action<WorldObject, PlanetTile>>()(surfaceParent,
                new PlanetTile(0, 1));
            surfaceMap.info.parent = surfaceParent;
            Check(OrbitalHomePolicy.TryOverrideIsPlayerHome(map, out bool pocketHome) && !pocketHome,
                "pocket maps are always forced non-home");
            Check(!OrbitalHomePolicy.TryOverrideIsPlayerHome(nativeMap, out _),
                "an authored orbital map without Delta-V home state keeps vanilla home semantics");
            Check(OrbitalHomePolicy.MarkWorksite(nativeMap)
                && nativeMap.GetComponent<DeltaVPocketMapMetadata>().orbitalHomeState
                    == OrbitalHomeState.Vanilla,
                "a gravship arriving at an existing authored home does not revoke that home");
            Check(!OrbitalHomePolicy.TryOverrideIsPlayerHome(surfaceMap, out _),
                "surface maps remain entirely under vanilla home semantics");
            Check(!OrbitalHomePolicy.MarkWorksite(surfaceMap)
                && surfaceMap.GetComponent<DeltaVPocketMapMetadata>() == null,
                "gravship arrival does not attach orbital metadata to a surface map");

            nativeMap.wasSpawnedViaGravShipLanding = true;
            Check(parent.IncidentTargetTags().Contains(IncidentTargetTagDefOf.Map_PlayerHome),
                "vanilla MapParent retains the Map_PlayerHome incident tag on a gravship-landed worksite");
            Check(OrbitalHomePolicy.TryOverrideIsPlayerHome(nativeMap, out bool landingHome) && !landingHome,
                "a newly generated orbital gravship landing is non-home before metadata exists");
            Check(OrbitalHomePolicy.MarkWorksite(nativeMap)
                && nativeMap.GetComponent<DeltaVPocketMapMetadata>() is { worksite: true,
                    orbitalHomeState: OrbitalHomeState.Suppressed }
                && OrbitalHomePolicy.SuppressesHome(nativeMap),
                "orbital landing records worksite purpose and forced non-home state together");
            var dormantParent = new MapParent { ID = 58932 };
            native.dormantNativeParent = dormantParent;
            nativeMap.GetComponent<DeltaVPocketMapMetadata>().orbitalHomeState = OrbitalHomeState.Established;
            Check(!OrbitalHomePolicy.TryOverrideIsPlayerHome(nativeMap, out _)
                && OrbitalHomePolicy.IsEstablished(nativeMap),
                "an established orbital home relies on its real player Settlement instead of a home getter override");
            OrbitalHomePolicy.MarkWorksite(nativeMap);
            Check(OrbitalHomePolicy.IsEstablished(nativeMap),
                "a later gravship arrival does not revoke an explicit orbital settlement");

            MethodInfo establish = HarmonyLib.AccessTools.Method(typeof(OrbitalHomePolicy), "TryEstablish");
            MethodInfo unset = HarmonyLib.AccessTools.Method(typeof(OrbitalHomePolicy), "Unset");
            List<MethodBase> establishCalls = CollisionCalls(establish).ToList();
            List<MethodBase> unsetCalls = CollisionCalls(unset).ToList();
            Check(establishCalls.Any(method => method.DeclaringType == typeof(SettleUtility)
                    && method.Name == nameof(SettleUtility.AddNewHome))
                && establishCalls.Any(method => method.DeclaringType == typeof(WorldObjectsHolder)
                    && method.Name == nameof(WorldObjectsHolder.Remove))
                && establishCalls.Any(method => method.DeclaringType == typeof(MapParent)
                    && method.Name == nameof(MapParent.Notify_MyMapSettled))
                && !establishCalls.Any(method => typeof(Quest).IsAssignableFrom(method.DeclaringType)),
                "orbital establishment composes vanilla settlement and world-object primitives without a quest gate");
            Check(unsetCalls.Any(method => method.Name == nameof(WorldObject.Destroy))
                && unsetCalls.Any(method => method.DeclaringType == typeof(WorldObjectsHolder)
                    && method.Name == nameof(WorldObjectsHolder.Add))
                && unsetCalls.Any(method => method.DeclaringType == typeof(MapParent)
                    && method.Name == nameof(MapParent.FinalizeLoading))
                && !unsetCalls.Any(method => typeof(Quest).IsAssignableFrom(method.DeclaringType)),
                "orbital unsetting uses vanilla destruction, registration and cache rebuilding without a quest gate");

            string scribePath = Path.GetTempFileName();
            try
            {
                var saved = new PoiState
                {
                    objectId = 58933,
                    kind = PoiKind.NativeParent,
                    dormantNativeParent = new MapParent
                    {
                        ID = 58934,
                        creationGameTicks = 321,
                        questTags = new List<string> { "Quest17.Target" }
                    }
                };
                Scribe.saver.InitSaving(scribePath, "orbital-parent");
                Scribe_Deep.Look(ref saved, "poi");
                Scribe.saver.FinalizeSaving();
                string savedXml = File.ReadAllText(scribePath);
                Check(savedXml.Contains("<dormantNativeParent>")
                    && savedXml.Contains("<ID>58934</ID>")
                    && savedXml.Contains("<creationGameTicks>321</creationGameTicks>")
                    && savedXml.Contains("<li>Quest17.Target</li>"),
                    "a dormant native parent is deep-owned with its identity and quest metadata in the real save XML");

                var savedArchive = new ArchivedSpaceObject
                {
                    objectId = 58935,
                    nativeParentRepresentation = true,
                    dormantNativeParent = saved.dormantNativeParent
                };
                Scribe.saver.InitSaving(scribePath, "orbital-archive");
                Scribe_Deep.Look(ref savedArchive, "archive");
                Scribe.saver.FinalizeSaving();
                string archivedXml = File.ReadAllText(scribePath);
                Check(archivedXml.Contains("<dormantNativeParent>")
                    && archivedXml.Contains("<ID>58934</ID>")
                    && archivedXml.Contains("<li>Quest17.Target</li>"),
                    "an archived settlement continues to deep-own the reversible native parent in real save XML");
            }
            finally
            {
                if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();
                File.Delete(scribePath);
            }

            native.dormantNativeParent = null;
            nativeMap.GetComponent<DeltaVPocketMapMetadata>().orbitalHomeState = OrbitalHomeState.Suppressed;
            Check(OrbitalHomePolicy.SuppressesHome(nativeMap),
                "an orbital location restored from settlement remains an explicit non-home worksite");

            Check(!Patch_GravshipUtility_SettleTile_OrbitalWorksite.Prefix(nativeMap)
                && Patch_GravshipUtility_SettleTile_OrbitalWorksite.Prefix(surfaceMap),
                "vanilla gravship settlement is rejected for orbital maps and retained for surface maps");

            var archive = new ArchivedSpaceObject
            {
                objectId = 58930,
                parent = parent,
                nativeParentRepresentation = true,
                dormantNativeParent = dormantParent,
                ambientLabel = "native archive fixture",
                pose = new SpacePose(Vector3.forward, 0f),
                baseTag = SpaceObjectTag.Marker | SpaceObjectTag.GravityRegion
            };
            MapSpaceObject restored = archive.RestoreRepresentation(nativeMap);
            Check(archive.nativeParentRepresentation && archive.parent == parent
                && restored is PoiState restoredPoi && restoredPoi.kind == PoiKind.NativeParent
                && restoredPoi.nativeParent == parent && restoredPoi.dormantNativeParent == dormantParent
                && restoredPoi.objectId == archive.objectId,
                "native world-tile maps archive and restore parent, dormant settlement parent and object ID together");

            MethodInfo activateRestored = HarmonyLib.AccessTools.Method(typeof(SpaceMapStateManager),
                "ActivateRestoredContainer");
            Check(CollisionCalls(activateRestored).Any(method => method.DeclaringType == typeof(Scenario)
                    && method.Name == nameof(Scenario.PostGravshipLanded)),
                "restoring a gravship-landed archive rearms scenario timers through the vanilla landing callback");

            Type incidentPatch = typeof(Patch_PoiDormancy).GetNestedType(
                "Patch_Storyteller_AllIncidentTargets", BindingFlags.NonPublic);
            const BindingFlags patchMethods = BindingFlags.Static | BindingFlags.Instance
                | BindingFlags.Public | BindingFlags.NonPublic;
            IEnumerable<MethodInfo> incidentMethods = incidentPatch.GetMethods(patchMethods)
                .Concat(incidentPatch.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                    .SelectMany(type => type.GetMethods(patchMethods)))
                .Where(method => method.GetMethodBody() != null);
            List<MethodBase> incidentCalls = incidentMethods.SelectMany(CollisionCalls).ToList();
            Check(incidentCalls.Any(method => method.DeclaringType == typeof(SpaceMapStateManager)
                    && method.Name == nameof(SpaceMapStateManager.IsFrozen))
                && !incidentCalls.Any(method => method.DeclaringType == typeof(OrbitalHomePolicy)
                    && method.Name == nameof(OrbitalHomePolicy.SuppressesHome)),
                "storyteller target filtering excludes only frozen maps and preserves vanilla worksite tags");

            Check(CollisionCalls(HarmonyLib.AccessTools.Method(typeof(Patch_PoiDormancy),
                    nameof(Patch_PoiDormancy.AbandonOrbitalSite))).Any(method =>
                    method.DeclaringType == typeof(SettlementAbandonUtility)
                    && method.Name == nameof(SettlementAbandonUtility.TryAbandonViaInterface)),
                "the emergency world-map delete command delegates final removal to vanilla abandonment");
        }
        finally
        {
            ThingDefOf.GravAnchor = previousAnchor;
            ThingDefOf.PilotConsole = previousConsole;
            if (universe.SpaceObjectOnMap(map) is { } mapObject) universe.UnregisterObject(mapObject);
            if (native != null && universe.ObjectById(native.objectId) == native) universe.UnregisterObject(native);
            universe.ShipStructure.Forget(map);
            universe.ShipStructure.Forget(nativeMap);
            universe.ShipStructure.Forget(surfaceMap);
            Find.World.grid = previousGrid;
            Find.World.factionManager = previousFactions;
            RetireFixtureMap(map);
            RetireFixtureMap(nativeMap);
            RetireFixtureMap(surfaceMap);
        }
    }
}
