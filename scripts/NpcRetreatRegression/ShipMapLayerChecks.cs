using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DeltaV;
using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static bool RoofLaunchSetCurrentMap(Game __instance, Map value)
    {
        __instance.currentMapIndex = (sbyte)__instance.Maps.IndexOf(value);
        return false;
    }

    static bool RoofLaunchDestroyMap(Map map)
    {
        Map focused = Find.CurrentMap;
        DestroyUnsupportedFixture(map);
        Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(focused);
        return false;
    }

    static void CheckRoofLaunchFocus(UniverseManager universe)
    {
        var hooks = new Harmony("DeltaV.Tests.LastRoofLaunch");
        try
        {
            hooks.Patch(AccessTools.PropertySetter(typeof(Game), nameof(Game.CurrentMap)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofLaunchSetCurrentMap)));
            hooks.Patch(AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofLaunchDestroyMap)));
            hooks.Patch(AccessTools.Method(typeof(MapTransitionCoordinator), "FocusNow"),
                prefix: new HarmonyMethod(typeof(Program), nameof(SwitchRoofFixtureFocus)));
            var pending = (Dictionary<int, ShipFlightTransitionService.LaunchFocusHandoff>)
                AccessTools.Field(typeof(PawnSpaceflightService), "launchFocus").GetValue(universe.Personnel);
            var boundary = MapRuntime.Current.FrameTransitions;
            for (int scenario = 0; scenario < 4; scenario++)
            {
                var host = FleetMap(universe, 89100 + scenario * 10);
                var roof = TestMap(89101 + scenario * 10);
                host.SetRoofMap(roof);
                var destination = FleetMap(universe, 89102 + scenario * 10);
                var neighbor = FleetMap(universe, 89103 + scenario * 10);
                var identity = new DriveSubject(0, 89104 + scenario * 10, DriveSubjectKind.Personnel);
                Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(roof);
                var handoff = ShipFlightTransitionService.LaunchFocusHandoff.Capture(universe, roof, identity);
                pending[destination.objectId] = handoff;
                if (scenario == 3) Current.Game.CurrentMap = neighbor.map;
                universe.ShipLayers.QueueEmptyRelease(host);
                boundary.Run();
                Check(handoff.Valid && host.RoofMap == null && !Find.Maps.Contains(roof),
                    "empty roof is reclaimed immediately even while selected-pawn promotion is pending");
                if (scenario == 1) Current.Game.CurrentMap = neighbor.map;
                Check(pending.Remove(destination.objectId, out handoff),
                    "completion/failure consumes the existing focus record without a layer hold");
                if (scenario != 2) handoff.Apply(universe, destination, identity);
                boundary.Run();
                Check(host.RoofMap == null && !Find.Maps.Contains(roof), "completed or failed promotion releases its empty source roof");
                Map expected = scenario == 0 ? destination.map : scenario == 2 ? host.map : neighbor.map;
                Check(Find.CurrentMap == expected, scenario == 0
                    ? "last roof occupant retains focus on the new flight map"
                    : scenario != 2 ? "a deliberate player map switch before or after reclamation is not stolen"
                    : "ineligible promotion returns an empty roof to the interior without keeping a dead layer");
                Check(!pending.ContainsKey(destination.objectId), "the original focus record is consumed");
            }
        }
        finally { hooks.UnpatchAll(hooks.Id); }
    }

    static void CheckShipMapLayerControl(UniverseManager universe)
    {
        var carrier = FleetMap(universe, 88001);
        var other = FleetMap(universe, 88002);
        var roof = TestMap(88003);
        carrier.SetRoofMap(roof);
        var construction = AccessTools.Method(typeof(Patch_RoofConstruction), "Prefix");
        var buildDef = TestBuildingDef("roofBuildingOrder");
        object[] placement = { buildDef, roof, AcceptanceReport.WasAccepted };
        Check(!(bool)construction.Invoke(null, placement) && !((AcceptanceReport)placement[2]).Accepted,
            "ordinary building placement on the roof reports its anchoring restriction");
        placement[1] = carrier.map;
        Check((bool)construction.Invoke(null, placement), "interior construction retains its ordinary placement checks");
        var first = AddTestHull(carrier.map, Faction.OfPlayer, 88004).Vessel;
        var second = AddTestHull(carrier.map, Faction.OfPlayer, 88005).Vessel;
        ShipStructureChanges.Notify(carrier.map);
        ShipStatusPanel.SelectShip(first);
        var driver = (PlayerShipController)Call(universe.Pilot, "ControllerFor", PilotTarget.Of(first));
        driver.Enter(PilotTarget.Of(first));
        Set(universe.Pilot, "activePlayerController", driver);
        var keys = new Harmony("DeltaV.Tests.RoofInput");
        keys.Patch(AccessTools.Method(typeof(PilotService), "RebuildPilotKeySet"),
            prefix: new HarmonyMethod(typeof(Program), nameof(NoKeyRebuild)));
        var pose = carrier.pose;
        var cell = new Vector2(2.5f, 1.5f);
        foreach (var layer in new[] { carrier.map, roof, carrier.map, roof })
        {
            Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(layer);
            universe.Pilot.UpdateFrameState(universe);
            Check(universe.Pilot.PilotedTarget(universe).Identity == first.Identity, "same player controller still drives the selected hull");
            Check(universe.Focused == carrier && universe.Displays(layer, first.Map)
                && !universe.Displays(layer, other.map), "view has the same physical frame");
            Check(universe.Pilot.SelectedShipOnMap(layer).Identity == first.Identity
                && first.Identity != second.Identity, "layer preserves the exact selected hull on a shared map");
            var point = SpaceTransform.MapPointToUniverse(carrier, layer, cell);
            Check((SpaceTransform.UniverseToMapPoint(carrier, carrier.map, point) - cell).sqrMagnitude < .001f
                && carrier.pose.Equals(pose), "local cell and absolute pose survive repeated layer changes");
        }
        keys.UnpatchAll(keys.Id);
        var saved = RoundTripLayerOwner(carrier);
        Check(saved.map == carrier.map && saved.RoofMap == roof && saved.pose.Equals(carrier.pose),
            "Scribe resolves both original maps under the same pose");
        carrier.SetRoofMap(null);
        Check(universe.FrameOf(roof) == null && universe.FrameOf(carrier.map) == carrier,
            "a removed layer does not leave a reverse lookup or unregister its carrier");
    }

    static MapSpaceObject RoundTripLayerOwner(MapSpaceObject carrier)
    {
        var saved = new MapSpaceObject();
        string path = Path.Combine(RegressionCaseRunner.DirectoryForCase, "ship-layers.xml");
        try
        {
            Scribe.saver.InitSaving(path, "layer-owner");
            carrier.ExposeData();
            Scribe.saver.FinalizeSaving();
            Scribe.loader.InitLoading(path);
            Scribe.loader.curParent = saved;
            saved.ExposeData();
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(saved);
            var directory = (LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                .GetValue(Scribe.loader.crossRefs);
            foreach (Map map in carrier.Layers) directory.RegisterLoaded(map);
            Scribe.loader.FinalizeLoading();
        }
        finally { Scribe.ForceStop(); }
        return saved;
    }

    static void CheckShipMapLayerOwnership(UniverseManager universe)
    {
        using var odyssey = new FixtureOdyssey();
        using var terrain = new EngagementFixturePatch(editTerrain: true);
        Current.Game.components.Add(new IncrementalMapGenerationService(Current.Game));
        var host = FleetMap(universe, 89201);
        var main = host.map;
        var second = TestMap(89202);
        var third = TestMap(89203);
        TerrainDefOf.Space ??= (TerrainDef)Raw(typeof(TerrainDef));
        foreach (Map map in new[] { main, second, third })
        {
            InitializeScalePocketTile(map);
            Array.Fill(map.terrainGrid.topGrid, TerrainDefOf.Space);
        }
        var a = new IntVec3(1, 0, 2);
        var b = new IntVec3(4, 0, 2);
        var unassigned = new IntVec3(0, 0, 4);
        var deck = FixtureFoundation("layerOwnershipDeck");
        var first = AddTestConsole(main, Faction.OfPlayer, 89211);
        var next = AddTestConsole(main, Faction.OfPlayer, 89212);
        MoveCombatFixture(next.parent, b);
        SetFixtureFoundation(main, a, deck, first.shipId);
        SetFixtureFoundation(main, b, deck, next.shipId);
        SetFixtureFoundation(main, unassigned, deck, 0);
        // An adapter can register an already populated map whose mass was previously queried.
        SetFixtureFoundation(second, a, deck, first.shipId);
        _ = universe.ShipStructure.For(second).TotalMass();
        host.AddLayer(second);
        host.AddLayer(third);
        var cargoA = AddTestBuilding(second, Faction.OfPlayer, 89221, TestBuildingDef("layerBuildingA"), new CompQuality());
        var cargoB = AddTestBuilding(third, Faction.OfPlayer, 89222, TestBuildingDef("layerBuildingB"), new CompQuality());
        MoveCombatFixture(cargoB, b);
        var vessel = first.Vessel;
        var structure = vessel.StructuralState;
        Check(host.Layers.SequenceEqual(new[] { main, second, third }) && host.RoofMap == null
            && host.Ships.Count() == 2 && structure.Maps.Count() == 3,
            "three generic layers contain two unique ships without assigning a roof role");
        Check(ShipRegistry.ShipOf(cargoA) == vessel && ShipRegistry.ShipOf(cargoB) == next.Vessel
            && vessel.Contains(cargoA) && !vessel.Contains(cargoB)
            && ShipRegistry.IsPhysicallyAboard(vessel, cargoA),
            "cross-map membership and physical carriage follow each ship's ownership");
        Check(host.Layers.All(map => !ShipRegistry.MissingPrimaryConsoleTargets(map).Any())
            && host.Layers.All(map => SubstructureOwnership.For(map).OwnerAt(unassigned) == 0),
            "a primary on one layer covers its whole identity and zero remains unassigned");
        float mass = ShipPhysics.GetReport(host).mass;
        Check(Math.Abs(mass - (3 * ShipPhysics.MassPerDeckCell + 4 * ShipPhysics.MassPerBuilding)) < .001f,
            "derived foundations add no duplicate mass and every real building contributes once");
        Check(!SubstructureOwnership.For(second).CanReassign(unassigned, first.shipId).Accepted
            && SubstructureOwnership.For(main).Reassign(new[] { unassigned }, first.shipId) == 1
            && host.Layers.All(map => SubstructureOwnership.For(map).OwnerAt(unassigned) == first.shipId),
            "only primary-map edits publish ownership to all existing layers");
        var backup = new CompDeltaVPilotConsole { shipId = first.shipId, isMain = false };
        AddTestBuilding(third, Faction.OfPlayer, 89223, ThingDefOf.PilotConsole, backup);
        var messages = new Harmony("DeltaV.Tests.LayerOwnershipMessages");
        messages.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message),
            new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(IgnoreMaterializationMessage)));
        try
        {
            backup.MakeMainConsole();
            Check(backup.isMain && !first.isMain && backup.Vessel == vessel && vessel.Map == main
                && host.Layers.All(map => ShipRegistry.MainConsoleForOwner(map, first.shipId) == backup)
                && !SubstructureOwnership.For(main).CanReassign(a, next.shipId).Accepted,
                "a secondary primary retains one vessel, canonical primary map and main-map edit protection");
            first.MakeMainConsole();
            Check(first.Vessel == vessel && structure == vessel.StructuralState && vessel.Contains(cargoA),
                "cross-layer primary handoff preserves the ship's existing runtime state");
        }
        finally { messages.UnpatchAll(messages.Id); }
        var roof = TestMap(89204);
        host.SetRoofMap(roof);
        Check(host.Layers[1] == second && host.RoofMap == roof && host.Layers.Count == 4,
            "the optional roof is an explicit role independent of list position");
        var saved = RoundTripLayerOwner(host);
        Check(saved.Layers.SequenceEqual(host.Layers) && saved.map == main && saved.RoofMap == roof,
            "save references preserve all layers, primary order and the separately assigned roof");
        host.SetRoofMap(null);
        host.RemoveLayer(second);
        Check(host.map == main && host.Layers.SequenceEqual(new[] { main, third })
            && structure == vessel.StructuralState && structure.Part(second) == null
            && !structure.Buildings.Contains(cargoA) && universe.FrameOf(second) == null,
            "removing a layer releases only its memberships and keeps the primary role and ship instance");
        SetFixtureFoundation(main, unassigned, null, 0);
        Check(SubstructureOwnership.HasFoundation(second, unassigned)
            && !SubstructureOwnership.HasFoundation(third, unassigned),
            "removed layers unsubscribe while retained layers keep following the primary terrain");
        var other = FleetMap(universe, 89205);
        bool rejected = false;
        try { other.AddLayer(third); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && universe.FrameOf(third) == host, "one map cannot join two containers");
        var duplicate = AddTestConsole(other.map, Faction.OfPlayer, 89231);
        duplicate.shipId = first.shipId;
        rejected = false;
        try { universe.ShipStructure.NotifyConsole(duplicate); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && ShipRegistry.ShipByOwner(first.shipId).console == first,
            "duplicate ship IDs in different containers are rejected without replacing the real vessel");
        next.MakeBackupConsole();
        Check(ShipRegistry.MissingPrimaryConsoleTargets(third).Contains(cargoB),
            "a real missing primary still warns on an additional layer");
        universe.UnregisterObject(host);
        Check(universe.FrameOf(main) == null && universe.FrameOf(third) == null
            && structure.Map == null && !structure.Maps.Any(),
            "container removal releases every registered layer and the shared runtime index");
    }

    // The 1.6 Unity inverse is a native call. These drawing fixtures use translation-only
    // matrices; the actual REF plan still computes its view rectangle and source transform.
    sealed class ShipViewFixture : IDisposable
    {
        readonly Harmony hooks = new Harmony("DeltaV.Tests.ShipViewInverse");
        public ShipViewFixture() => hooks.Patch(AccessTools.Constructor(typeof(MapTransform), new[] { typeof(Matrix4x4) }),
            transpiler: new HarmonyMethod(typeof(ShipViewFixture), nameof(ReplaceInverse)));
        static IEnumerable<CodeInstruction> ReplaceInverse(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.PropertyGetter(typeof(Matrix4x4), "inverse"),
                AccessTools.Method(typeof(ShipViewFixture), nameof(InvertTranslation)));
        static Matrix4x4 InvertTranslation(ref Matrix4x4 matrix) =>
            Matrix4x4.Translate(new Vector3(-matrix.m03, -matrix.m13, -matrix.m23));
        public void Dispose() => hooks.UnpatchAll(hooks.Id);
    }

    static List<MapRenderPlan> ShipViewPlans(ShellRenderer.FrameOrder order, SpaceObject ship, int index)
    {
        var plans = new List<MapRenderPlan>();
        var matrix = index == order.BackgroundCount ? Matrix4x4.identity : Matrix4x4.Translate(Vector3.right);
        NativeMapShellRenderer.AddShipViews(order, ship, index, matrix, CellRect.WholeMap(ship.map), plans);
        return plans;
    }

    static void CheckShipMapLayerRenderOrder(UniverseManager universe)
    {
        using var view = new ShipViewFixture();
        using var odyssey = new FixtureOdyssey();
        var host = FleetMap(universe, 88909);
        var other = FleetMap(universe, 88907);
        var earlier = FleetMap(universe, 88905);
        var shuttle = FleetMap(universe, 88901);
        AddTestHull(shuttle.map, Faction.OfPlayer, 88920);
        ShipStructureChanges.Notify(shuttle.map);
        var personnel = FleetMap(universe, 88902);
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = TestBuildingDef("renderOrderPilot");
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.health = new Pawn_HealthTracker(pawn);
        pawn.thingIDNumber = 88921;
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(personnel.map));
        Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { new CompPawnFleetCommand { parent = pawn } });
        personnel.SetPersonnel(pawn, null);
        var roof = TestMap(88910);
        host.SetRoofMap(roof);
        other.SetRoofMap(TestMap(88911));
        // Rendering deliberately keeps empty layers alive; lifecycle has its own scenarios.
        universe.ShipLayers.Forget(roof);
        universe.ShipLayers.Forget(other.RoofMap);
        var overlap = new IntVec3(1, 0, 3);
        int index = host.map.cellIndices.CellToIndex(overlap);
        var visible = host.map.terrainGrid.topGrid[0];
        var vacuum = (TerrainDef)Raw(typeof(TerrainDef));
        vacuum.defName = "renderOrderVoid";
        vacuum.dontRender = true;
        earlier.map.terrainGrid.topGrid[index] = visible;
        other.map.terrainGrid.topGrid[index] = visible;
        var processor = AddTestBuilding(earlier.map, FleetEnemy, 88922,
            TestBuildingDef("MechanoidProcessor"), new CompQuality());
        earlier.map.roofGrid = new RoofGrid(earlier.map);
        SetFixtureFoundation(earlier.map, processor.Position, FixtureFoundation("platformDeck"), 88923);
        foreach (bool hulls in new[] { false, true })
        foreach (var focus in new[] { host, earlier })
        {
            universe.SetHullView(hulls);
            var order = universe.ShellFrame;
            order.Build(universe, focus, focus.map);
            int rank = earlier == focus ? order.BackgroundCount : order.Objects.IndexOf(earlier);
            var plan = ShipViewPlans(order, earlier, rank).Single();
            Check((earlier == focus || rank >= 0 && rank < order.BackgroundCount)
                && plan.Source == processor.Map && plan.LocalView.Contains(processor.Position)
                && plan.BackgroundOrder == (earlier == focus && !hulls ? 0 : ShellRenderer.FrameOrder.MainOrder(rank))
                && plan.Transform.Matrix.m03 == (earlier == focus ? 0f : 1f)
                && ShellHullVisuals.RoofSurfaceTerrain(earlier.map, processor.Position) == null
                && !MapOverlayRenderer.OverlapsHullRoof(processor) && earlier.RoofMap == null,
                $"the open platform and processor retain their original map with hulls={hulls}, focused={earlier == focus}");
        }
        var roofCells = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(earlier.map.roofGrid);
        int processorCell = earlier.map.cellIndices.CellToIndex(processor.Position);
        roofCells[processorCell] = new RoofDef { defName = "platformRoof" };
        Check(ShellHullVisuals.RoofSurfaceTerrain(earlier.map, processor.Position) != null
            && MapOverlayRenderer.OverlapsHullRoof(processor), "a roof added over the processor supplies the cover");
        roofCells[processorCell] = null;
        foreach (Map layer in new[] { host.map, roof, other.map, roof })
        foreach (bool native in new[] { false, true, false })
        {
            var order = universe.ShellFrame;
            var frame = universe.FrameOf(layer);
            universe.ShowShipHulls = native;
            order.Build(universe, frame, layer);
            SpaceObject upperNeighbor = frame == host ? other : host;
            var plans = ShipViewPlans(order, upperNeighbor, 1);
            Check(plans[0].Source == upperNeighbor.map && plans.Count == (native ? 2 : 1)
                && plans[0].BackgroundOrder == ShellRenderer.FrameOrder.MainOrder(1)
                && (!native || plans[1].Source == ((MapSpaceObject)upperNeighbor).RoofMap
                    && plans[1].BackgroundOrder == ShellRenderer.FrameOrder.RoofOrder(1))
                && ShellRenderer.FrameOrder.MainOrder(1) < ShellRenderer.FrameOrder.HullOrder(1)
                && ShellRenderer.FrameOrder.HullOrder(1) < ShellRenderer.FrameOrder.RoofOrder(1)
                && ShellRenderer.FrameOrder.RoofOrder(1) < ShellRenderer.FrameOrder.MainOrder(2),
                "each ordinary ship draws its real roof occupants between its own hull and the next ship");
            Check(order.Host == layer && order.Hulls == native && order.BackgroundCount == 2
                && order.Objects.SequenceEqual(new SpaceObject[] { earlier, upperNeighbor, shuttle, personnel }),
                "both content modes rank ordinary ships below the focused layer and independently flying units above it");
            Check(frame.map == (layer == roof ? host.map : layer), "the focus resolves its own structural map");
            if (layer == roof)
            {
                host.map.terrainGrid.topGrid[index] = visible;
                Check(ShellPicking.VisibleShellAtFramePoint(universe, layer, overlap.ToVector3Shifted()) == null,
                    "an opaque host cell on the roof blocks both background ships");
                host.map.terrainGrid.topGrid[index] = vacuum;
                Check(ShellPicking.VisibleShellAtFramePoint(universe, layer, overlap.ToVector3Shifted()) == other,
                    "a gap exposes the upper ordinary neighbor in either mode");
                var origin = SpaceTransform.ShipLocalOrigin(layer);
                var middle = new Vector3(origin.x, 0, origin.y);
                host.map.terrainGrid.topGrid[layer.cellIndices.CellToIndex(middle.ToIntVec3())] = visible;
                Check(ShellPicking.VisibleShellAtFramePoint(universe, layer, middle) == personnel,
                    "a free-flying pawn in front of the host remains pickable over its hull");
            }
        }
        CheckShellClickAcrossFrames(universe, host, roof, other, overlap, visible, vacuum);
        universe.ShellFrame.Clear();
        Check(universe.ShellFrame.Host == null && universe.ShellFrame.Objects.Count == 0,
            "discarding a frame releases old layers and candidates");
    }

    static int shellInputFrame;
    static EventType shellMouseEvent;
    static Vector3 shellMapPoint;
    static Vector2 shellCameraPoint;
    static float shellCameraSize;
    static MapInterface shellMapUI;
    enum ShellClickScenario { Visible, Covered, SwitchLayer, SwitchBack }

    // Unity's IMGUI event accessors and frame clock are native calls in the headless runner.
    // Substitute their values, leaving the click handler, REF frame gate and focus queue intact.
    static IEnumerable<CodeInstruction> ShellClickInputReads(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method)
            {
                string replacement = method.DeclaringType == typeof(Event) ? method.Name switch
                {
                    "get_current" => nameof(ShellFixtureEvent),
                    "get_type" or "get_rawType" => nameof(ShellFixtureEventType),
                    "get_button" => nameof(ShellFixtureButton),
                    "get_mousePosition" => nameof(ShellFixtureScreenPoint),
                    _ => null
                } : method.DeclaringType == typeof(Time) && method.Name == "get_frameCount" ? nameof(ShellFixtureFrame)
                  : method.DeclaringType == typeof(MapRenderService) && method.Name == "get_FrameHost" ? nameof(ClickFrameHost)
                  : method.DeclaringType == typeof(UI) && method.Name == nameof(UI.MouseMapPosition) ? nameof(ReadShellPoint) : null;
                if (replacement != null)
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(Program), replacement);
                }
            }
            yield return instruction;
        }
    }

    static Event ShellFixtureEvent() => null;
    static EventType ShellFixtureEventType(Event ev) => shellMouseEvent;
    static int ShellFixtureButton(Event ev) => 0;
    static Vector2 ShellFixtureScreenPoint(Event ev) => new Vector2(500f, 300f);
    static int ShellFixtureFrame() => shellInputFrame;
    static Vector3 ReadShellPoint() => shellMapPoint;
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ClickRenderedHull(UniverseManager universe) => throw new NotSupportedException();
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Map ClickFrameHost(MapRenderService service) => throw new NotSupportedException();
    static bool ReadShellMapUI(ref MapInterface __result) { __result = shellMapUI; return false; }
    static bool ShellInputUnclaimed(ref bool __result) { __result = false; return false; }
    static bool SkipShellPresentation() => false;
    static bool RecordShellCamera(Vector3 rootPos, float rootSize)
    {
        shellCameraPoint = new Vector2(rootPos.x, rootPos.z);
        shellCameraSize = rootSize;
        return false;
    }

    static void CheckShellClickAcrossFrames(UniverseManager universe, MapSpaceObject host, Map roof,
        MapSpaceObject neighbor, IntVec3 cell, TerrainDef opaque, TerrainDef vacuum)
    {
        var hooks = new Harmony("DeltaV.Tests.ShellClick");
        var runtime = MapRuntime.Current;
        var render = runtime.Rendering;
        var hostField = AccessTools.Field(render.GetType(), "host");
        var frameField = AccessTools.Field(render.GetType(), "frame");
        var previousHost = hostField.GetValue(render);
        var previousFrame = frameField.GetValue(render);
        var game = Current.Game;
        var cameraField = AccessTools.Field(typeof(Current), "cameraDriverInt");
        var previousCamera = cameraField.GetValue(null);
        var previousFocus = game.currentMapIndex;
        var previousRenderer = Find.World.renderer;
        var camera = (CameraDriver)Raw(typeof(CameraDriver));
        // Unity's null comparison treats a driver without a native handle as destroyed.
        Set(typeof(UnityEngine.Object), camera, "m_CachedPtr", new IntPtr(1));
        Set(camera, "rootSize", 22f);
        shellMapUI = (MapInterface)Raw(typeof(MapInterface));
        shellMapUI.targeter = new Targeter();
        shellMapUI.designatorManager = new DesignatorManager();
        void Stub(MethodInfo target, string prefix) => hooks.Patch(target, prefix: new HarmonyMethod(typeof(Program), prefix));
        try
        {
            cameraField.SetValue(null, camera);
            Find.World.renderer = (WorldRenderer)Raw(typeof(WorldRenderer));
            var reads = AccessTools.Method(typeof(Program), nameof(ShellClickInputReads));
            Harmony.ReversePatch(AccessTools.PropertyGetter(render.GetType(), "FrameHost"),
                new HarmonyMethod(typeof(Program), nameof(ClickFrameHost)), reads);
            Stub(AccessTools.PropertyGetter(typeof(Find), "MapUI"), nameof(ReadShellMapUI));
            Stub(AccessTools.PropertyGetter(typeof(WorldRendererUtility), "DrawingMap"), nameof(ReadDrawingMap));
            Stub(AccessTools.Method(typeof(SpaceAimController), "MouseOverUiWindow"), nameof(ShellInputUnclaimed));
            Stub(AccessTools.PropertyGetter(typeof(ShipControlService), "AimSessionOnFocusedMap"), nameof(ShellInputUnclaimed));
            Stub(AccessTools.Method(typeof(MapInterface), "Notify_SwitchedMap"), nameof(SkipShellPresentation));
            Stub(AccessTools.Method(typeof(AmbientSoundManager), "Notify_SwitchedMap"), nameof(SkipShellPresentation));
            Stub(AccessTools.Method(typeof(CameraDriver), "SetRootPosAndSize"), nameof(RecordShellCamera));
            var switchHook = typeof(UniverseManager).GetNestedType("ClearShellClickOnMapSwitch", BindingFlags.NonPublic);
            if (switchHook != null) hooks.CreateClassProcessor(switchHook).Patch();
            Harmony.ReversePatch(AccessTools.Method(typeof(UniverseManager), "HandleShellClick"),
                new HarmonyMethod(typeof(Program), nameof(ClickRenderedHull)), reads);

            void Display(Map layer)
            {
                universe.ShellFrame.Build(universe, universe.FrameOf(layer), layer);
                hostField.SetValue(render, layer);
                frameField.SetValue(render, shellInputFrame);
            }
            void Click(EventType type)
            {
                shellInputFrame++;
                Check(ClickFrameHost(render) == null, "GUI receives mouse input before REF begins the new frame");
                shellMouseEvent = type;
                ClickRenderedHull(universe);
            }
            shellMapPoint = cell.ToVector3Shifted();
            foreach (var layer in new[] { host.map, roof })
            foreach (bool native in new[] { false, true })
            {
                universe.ShowShipHulls = native;
                Map alternate = layer == roof ? host.map : roof;
                foreach (ShellClickScenario scenario in Enum.GetValues(typeof(ShellClickScenario)))
                {
                    game.CurrentMap = layer;
                    host.map.terrainGrid.topGrid[host.map.cellIndices.CellToIndex(cell)] =
                        scenario == ShellClickScenario.Covered ? opaque : vacuum;
                    Display(layer);
                    Click(EventType.MouseDown);
                    Check(Find.CurrentMap == layer, "press leaves the source map focused");
                    if (scenario is ShellClickScenario.SwitchLayer or ShellClickScenario.SwitchBack) game.CurrentMap = alternate;
                    if (scenario == ShellClickScenario.SwitchBack) game.CurrentMap = layer;
                    Map atRelease = Find.CurrentMap;
                    Display(atRelease);
                    shellCameraSize = 0f;
                    Click(EventType.MouseUp);
                    Check(Find.CurrentMap == atRelease, "release waits for the frame transition");
                    runtime.FrameTransitions.Run();
                    bool accepted = scenario == ShellClickScenario.Visible;
                    Check(Find.CurrentMap == (accepted ? native ? neighbor.RoofMap : neighbor.map : atRelease),
                        $"cross-frame shell click {scenario} ends on the expected map (roof={layer == roof}, native={native})");
                    Check(accepted ? shellCameraSize == 22f && (shellCameraPoint - new Vector2(shellMapPoint.x, shellMapPoint.z)).sqrMagnitude < .001f
                        : shellCameraSize == 0f, $"camera after {scenario}: ({shellCameraPoint.x}, {shellCameraPoint.y}), size {shellCameraSize}");
                }
            }
            CheckViewedRoofReclamation(universe, host, roof, neighbor, hooks, camera);
        }
        finally
        {
            hooks.UnpatchAll(hooks.Id);
            game.currentMapIndex = previousFocus;
            cameraField.SetValue(null, previousCamera);
            Find.World.renderer = previousRenderer;
            shellMapUI = null;
            hostField.SetValue(render, previousHost);
            frameField.SetValue(render, previousFrame);
        }
    }

    static bool SwitchRoofFixtureFocus(SpaceObject target)
    {
        Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(target.map);
        return false;
    }

    // Unity-backed despawn endpoints are substituted; SplitOff, the shared structure event,
    // the carry container, queued reclamation and camera/drive handoff all run normally.
    sealed class CarriedRoofCorpse : Corpse
    {
        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            ProbeRemoveCargo(this);
        }
    }

    static void CheckViewedRoofReclamation(UniverseManager universe, MapSpaceObject host, Map roof,
        MapSpaceObject neighbor, Harmony hooks, CameraDriver camera)
    {
        var game = Current.Game;
        var boundary = MapRuntime.Current.FrameTransitions;
        hooks.CreateClassProcessor(typeof(Patch_SpaceScatterCargo_Register)).Patch();
        hooks.CreateClassProcessor(typeof(Patch_SpaceScatterCargo_Deregister)).Patch();
        host.SetRoofMap(null);
        neighbor.SetRoofMap(null);
        int mapCount = Find.Maps.Count;
        var ship = AddTestConsole(host.map, Faction.OfPlayer, 88952).Vessel;
        var position = new IntVec3(1, 0, 1);
        var foundation = FixtureFoundation("watchedHullFoundation");
        SetFixtureFoundation(host.map, ship.Anchor.Position, foundation, ship.Identity.key);
        SetFixtureFoundation(host.map, position, foundation, ship.Identity.key);
        host.map.roofGrid = new RoofGrid(host.map);
        var roofs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(host.map.roofGrid);
        roofs[host.map.cellIndices.CellToIndex(position)] = new RoofDef { defName = "watchedHullRoof" };
        ShipStructureChanges.Notify(host.map);
        game.CurrentMap = host.map;
        game.playSettings ??= new PlaySettings();
        bool overlay = game.playSettings.showRoofOverlay;
        foreach (bool initial in new[] { false, true })
        {
            game.playSettings.showRoofOverlay = initial;
            foreach (var viewed in new[] { host, neighbor, host })
            {
                universe.SetFocused(viewed);
                boundary.Run();
                universe.MapTransitions.ShowLayer(viewed, true);
                boundary.Run();
                universe.ShellFrame.Build(universe, viewed, viewed.map);
                Check(universe.ShowShipHulls && Find.CurrentMap == viewed.map && viewed.RoofMap == null
                    && ShipViewPlans(universe.ShellFrame, viewed, universe.ShellFrame.BackgroundCount).Single().Source == viewed.map
                    && Find.Maps.Count == mapCount,
                    "viewing an empty hull allocates no roof map");
            }
            universe.MapTransitions.ShowLayer(host, false);
            boundary.Run();
            Check(!universe.ShowShipHulls && game.playSettings.showRoofOverlay == initial,
                "switching back to interiors preserves the vanilla roof overlay");
        }
        game.playSettings.showRoofOverlay = overlay;
        universe.MapTransitions.ShowLayer(host, true);
        boundary.Run();
        ShipStatusPanel.SelectShip(ship);
        var pilot = (PlayerShipController)Call(universe.Pilot, "ControllerFor", PilotTarget.Of(ship));
        pilot.Enter(PilotTarget.Of(ship));
        Set(universe.Pilot, "activePlayerController", pilot);
        hooks.Patch(AccessTools.Method(typeof(PilotService), "RebuildPilotKeySet"),
            prefix: new HarmonyMethod(typeof(Program), nameof(NoKeyRebuild)));
        hooks.Patch(AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap)),
            prefix: new HarmonyMethod(typeof(Program), nameof(DestroyUnsupportedFixture)));
        hooks.CreateClassProcessor(typeof(Patch_Game_CurrentMapFocus)).Patch();
        Check(universe.Pilot.SelectedShipOnMap(host.map).Identity == ship.Identity
            && universe.Pilot.PilotedTarget(universe).Identity == ship.Identity,
            "the watched hull is selected and piloted before the corpse arrives");
        host.SetRoofMap(roof);
        universe.ShipLayers.Watch(host);
        var corpse = (CarriedRoofCorpse)Raw(typeof(CarriedRoofCorpse));
        corpse.def = TestBuildingDef("hullScytherCorpse");
        corpse.def.category = ThingCategory.Item;
        corpse.stackCount = 1;
        corpse.thingIDNumber = 88953;
        var body = new ThingOwner<Pawn>(corpse, true, LookMode.Deep, false);
        Set(typeof(Corpse), corpse, "innerContainer", body);
        body.TryAdd(ArchiveDeadPawn(88954), false);
        ProbeSpawnCargo(corpse, position, roof);
        boundary.Run();
        Check(Find.CurrentMap == roof && host.RoofMap == roof,
            "an occupied roof takes over the viewed hull without a second click");
        var savedRoot = new Vector3(2.25f, 0f, 1.75f);
        Set(camera, "rootPos", savedRoot);
        Set(camera, "rootSize", 22f);
        shellCameraSize = 0f;
        var cargo = new ThingOwner<Thing>(null);
        Check(cargo.TryAdd(corpse.SplitOff(1), false) && cargo.Contains(corpse) && Find.CurrentMap == roof,
            "carrying the last corpse removes it from the roof before the frame handoff");
        cargo.Remove(corpse);
        ProbeSpawnCargo(corpse, position, roof);
        boundary.Run();
        Check(Find.CurrentMap == roof && host.RoofMap == roof, "reoccupation before release cancels reclamation");
        Check(cargo.TryAdd(corpse.SplitOff(1), false), "the final corpse enters the receiving container");
        boundary.Run();
        universe.Pilot.UpdateFrameState(universe);
        Check(cargo.Contains(corpse) && !Find.Maps.Contains(roof) && host.RoofMap == null,
            "the watched roof is released after its final corpse is carried away");
        Check(Find.CurrentMap == host.map && universe.Focused == host && universe.ShowShipHulls,
            "reclaiming the roof keeps the same ship focused in hull view");
        Check(universe.Pilot.PilotedTarget(universe).Identity == ship.Identity
            && universe.Pilot.SelectedShipOnMap(host.map).Identity == ship.Identity,
            "the original ship stays selected and piloted after reclamation");
        Check(shellCameraSize == 22f && (shellCameraPoint - new Vector2(savedRoot.x, savedRoot.z)).sqrMagnitude < .001f,
            $"reclamation preserves camera point ({shellCameraPoint.x}, {shellCameraPoint.y}) and zoom {shellCameraSize}");
    }

    static readonly List<Map> retiredFixtureLayers = new();
    static bool RemoveRetiredFixtureLayer(Map map)
    {
        Check(Find.CurrentMap != map && !ShipMapLayers.HasContents(map),
            "each map is empty and no longer focused when native deletion begins");
        retiredFixtureLayers.Add(map);
        return DestroyUnsupportedFixture(map);
    }

    static void CheckShipMapLayerRetirement(UniverseManager universe)
    {
        using var terrain = new EngagementFixturePatch(editTerrain: true);
        var fallback = FleetMap(universe, 88101);
        var carrier = FleetMap(universe, 88102);
        Map main = carrier.map, roof = TestMap(88103);
        carrier.SetRoofMap(roof);
        var cell = new IntVec3(2, 0, 2);
        var foundation = FixtureFoundation("lastRoofFoundation");
        TerrainDefOf.Space ??= (TerrainDef)Raw(typeof(TerrainDef));
        Array.Fill(main.terrainGrid.topGrid, TerrainDefOf.Space);
        SetFixtureFoundation(fallback.map, cell, foundation, fallback.objectId);
        SetFixtureFoundation(main, cell, foundation, carrier.objectId);
        var pawn = (ReceivingPawn)Raw(typeof(ReceivingPawn));
        pawn.def = TestBuildingDef("retiringRoofPawn");
        pawn.def.category = ThingCategory.Pawn;
        FleshTypeDefOf.Normal ??= new FleshTypeDef { defName = "roofFlesh" };
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        Set(pawn.def.race, "fleshType", FleshTypeDefOf.Normal);
        pawn.health = new Pawn_HealthTracker(pawn);
        pawn.stackCount = 1;
        pawn.thingIDNumber = 88104;
        var item = (ReceivingItem)Raw(typeof(ReceivingItem));
        item.def = TestBuildingDef("retiringRoofStack");
        item.def.category = ThingCategory.Item;
        item.def.stackLimit = 75;
        item.stackCount = 13;
        item.thingIDNumber = 88105;
        ProbeSpawnCargo(pawn, cell, roof);
        ProbeSpawnCargo(item, cell, roof);
        var fracture = (Building_RoofBreach)Raw(typeof(Building_RoofBreach));
        fracture.def = TestBuildingDef("retiringRoofFracture");
        fracture.thingIDNumber = 88106;
        roof.listerBuildingsRepairable = new ListerBuildingsRepairable();
        RoofFixturePlace(fracture, roof, cell, Rot4.North);
        Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(roof);
        var hooks = new Harmony("DeltaV.Tests.LayerRetirement");
        var scatter = AccessTools.Method(typeof(SpaceScatterService), "TryScatter", new[] { typeof(Thing) });
        var transitions = Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions;
        try
        {
            hooks.Patch(AccessTools.Method(typeof(MapTransitionCoordinator), "FocusNow"),
                prefix: new HarmonyMethod(typeof(Program), nameof(SwitchRoofFixtureFocus)));
            hooks.Patch(AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RemoveRetiredFixtureLayer)));
            hooks.Patch(AccessTools.Method(typeof(Building), nameof(Building.Destroy)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RemoveBoarderFracture)));
            Check(!universe.MapStates.RecycleUnsupportedMap(main) && pawn.Map == roof && item.Map == roof,
                "the last supporting cell keeps both occupants on the roof");
            SetFixtureFoundation(main, cell, null, 0);
            Check(!universe.MapStates.RecycleUnsupportedMap(roof) && pawn.Map == roof,
                "a roof map cannot retire its host directly");

            hooks.Patch(scatter, prefix: new HarmonyMethod(typeof(Program), nameof(RejectFixtureItem)));
            universe.MapStates.QueueStructureCheck(roof);
            universe.MapStates.QueueStructureCheck(main);
            transitions.Run();
            SpaceObject pawnObject = universe.objects.Single(obj => obj.Payload?.Entity == pawn);
            Check(universe.FrameOf(main) == carrier && universe.FrameOf(roof) == carrier
                && Find.CurrentMap == roof && item.Map == roof && !pawn.Spawned,
                "a refused roof stack keeps both maps and the focused roof after the pawn leaves");
            Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(fallback.map);
            InitializeScalePocketTile(main);
            universe.ShipTransitions.QueueEmptyDepartedMapCleanup(universe, main);
            transitions.Run();
            Check(universe.ObjectById(carrier.objectId) == carrier && item.Map == roof,
                "departure cleanup also preserves an unfocused roof awaiting retry");

            hooks.Unpatch(scatter, HarmonyPatchType.Prefix, hooks.Id);
            Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(roof);
            universe.MapStates.QueueStructureCheck(main);
            transitions.Run();
            var itemObject = universe.objects.Single(obj => obj.Payload?.Entity == item);
            Check(!fracture.Spawned && universe.objects.All(obj => obj.Payload?.Entity != fracture),
                "retiring the last deck removes its fracture without ejecting it as cargo");
            SpacePose expected = SpaceTransform.RigidPointPose(carrier.pose,
                SpaceTransform.MapToShipLocal(main, new Vector2(cell.x + .5f, cell.z + .5f)), 0f);
            Check(item.stackCount == 13 && !item.Spawned && itemObject.pose.Equals(expected)
                && pawnObject.pose.Equals(expected) && universe.objects.Single(o => o.Payload?.Entity == pawn) == pawnObject,
                "retry transfers the whole remaining stack and leaves the first pawn in its unique payload");
            Check(Find.CurrentMap == fallback.map && carrier.RoofMap == null
                && retiredFixtureLayers.SequenceEqual(new[] { roof, main })
                && universe.ObjectById(carrier.objectId) == null && universe.FrameOf(roof) == null
                && universe.FrameOf(main) == null && !Find.Maps.Contains(roof) && !Find.Maps.Contains(main),
                "retirement hands off roof focus and removes both layers and their indexed owner");
        }
        finally { hooks.UnpatchAll(hooks.Id); retiredFixtureLayers.Clear(); }
    }

    static Pawn RoofFixturePawn(Map map, IntVec3 cell, int id)
    {
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = TestBuildingDef("roofPawn" + id);
        pawn.def.category = ThingCategory.Pawn;
        pawn.def.rotatable = true;
        pawn.def.bringAlongOnGravship = true;
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.thingIDNumber = id;
        pawn.carryTracker = new Pawn_CarryTracker(pawn);
        Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { new CompPawnFleetCommand { parent = pawn } });
        RoofFixturePlace(pawn, map, cell, Rot4.North);
        return pawn;
    }

    static void RoofFixturePlace(Thing thing, Map map, IntVec3 cell, Rot4 rotation)
    {
        Set(typeof(Thing), thing, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        Set(typeof(Thing), thing, "positionInt", cell);
        Set(typeof(Thing), thing, "rotationInt", rotation);
        map.thingGrid.Register(thing);
        if (thing is Building_RoofBreach) map.listerThings.AllThings.Add(thing);
    }

    // Replace the Unity-backed despawn and spawn endpoints only. The domain capture, rotation of
    // PawnPlacements, transfer orchestration, and rollback all use the production implementations.
    static bool RoofFixtureStrip(Gravship gravship)
    {
        foreach (Thing thing in gravship.Things.Concat(gravship.Pawns).Where(t => t.Spawned))
        {
            thing.Map.thingGrid.Deregister(thing);
            if (thing is Building_RoofBreach) thing.Map.listerThings.AllThings.Remove(thing);
            Set(typeof(Thing), thing, "mapIndexOrState", (sbyte)-1);
        }
        return false;
    }

    static bool failRoofPlacement;
    static bool RoofFixturePlaceManifest(Gravship gravship, IntVec3 root, Map map)
    {
        foreach (var entry in gravship.ThingPlacements)
            RoofFixturePlace(entry.Key, map, root + entry.Value.local, entry.Value.rotation);
        foreach (var entry in gravship.PawnPlacements)
        {
            RoofFixturePlace(entry.Key, map, root + entry.Value.local, entry.Value.rotation);
            if (failRoofPlacement)
            {
                failRoofPlacement = false;
                throw new InvalidOperationException("fixture interrupted placement");
            }
        }
        return false;
    }

    static void CheckShipMapLayerTransfer(UniverseManager universe)
    {
        var a = FleetMap(universe, 88010);
        var b = FleetMap(universe, 88011);
        a.SetRoofMap(TestMap(88012));
        b.SetRoofMap(TestMap(88013));
        foreach (Map roof in new[] { a.RoofMap, b.RoofMap })
        {
            roof.storyState = new StoryState(roof);
            roof.autoSlaughterManager = new AutoSlaughterManager(roof);
            roof.zoneManager = new ZoneManager(roof);
            roof.areaManager = new AreaManager(roof);
            roof.storageGroups = new StorageGroupManager(roof);
        }
        WorldObjectDefOf.Gravship ??= new WorldObjectDef();
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        var edge = new IntVec3(2, 0, 2);
        var origin = edge - IntVec3.East;
        var root = new IntVec3(2, 0, 3);
        var cells = new HashSet<IntVec3> { origin, edge };
        var scar = (Building_RoofBreach)Raw(typeof(Building_RoofBreach));
        scar.def = TestBuildingDef("roofFracture");
        scar.def.bringAlongOnGravship = true;
        scar.thingIDNumber = 88017;
        Set(typeof(Thing), scar, "hitPointsInt", 42);
        RoofFixturePlace(scar, b.RoofMap, origin, Rot4.North);
        Check(!SpaceScatterService.IsCargo(scar) && ShipMapLayers.HasContents(b.RoofMap)
            && ShipFlightTransitionService.RoofTransfer.Prepare(universe, b.map, a.map, cells, true) != null,
            "a fracture alone keeps the roof and participates in the ship transfer without becoming loose cargo");
        var passenger = RoofFixturePawn(b.RoofMap, edge, 88014);
        var stays = RoofFixturePawn(b.RoofMap, edge + IntVec3.East, 88015);
        var expected = root + PrefabUtility.GetAdjustedLocalPosition(edge - origin, Rot4.East);
        var hooks = new Harmony("DeltaV.Tests.RoofCargoEndpoints");
        try
        {
            hooks.Patch(AccessTools.Method(typeof(GravshipInterop), "StripDomain"),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofFixtureStrip)));
            hooks.Patch(AccessTools.Method(typeof(GravshipInterop), "PlaceIntoMap"),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofFixturePlaceManifest)));
            var transfer = ShipFlightTransitionService.RoofTransfer.Prepare(universe, b.map, a.map, cells, true);
            transfer.Capture();
            failRoofPlacement = true;
            try { transfer.Place(root, Rot4.East); }
            catch (InvalidOperationException) { transfer.Restore(); }
            Check(scar.Map == b.RoofMap && scar.Position == origin && scar.HitPoints == 42
                && !ShipMapLayers.HasContents(a.RoofMap), "rollback restores the fracture and its damage");
            Check(passenger.Map == b.RoofMap && passenger.Position == edge && stays.Map == b.RoofMap,
                "partial placement restores the exact original pawn at its original cell");
            transfer = ShipFlightTransitionService.RoofTransfer.Prepare(universe, b.map, a.map, cells, true);
            transfer.Capture();
            transfer.Place(root, Rot4.East);
            Check(scar.Map == a.RoofMap && scar.Position == root && scar.HitPoints == 42,
                "the fracture follows the rotated deck cell");
            Check(passenger.Map == a.RoofMap && passenger.Position == expected && passenger.Rotation == Rot4.East
                && stays.Map == b.RoofMap, "rotated interior domain carries only its roof occupant");
            var second = RoofFixturePawn(a.RoofMap, root + IntVec3.East, 88016);
            // Cross the seam on the merged map before splitting it again.
            second.Map.thingGrid.Deregister(second);
            RoofFixturePlace(second, a.RoofMap, root, Rot4.North);
            var reverse = ShipFlightTransitionService.RoofTransfer.Prepare(universe, a.map, b.map,
                new HashSet<IntVec3> { expected, root }, true);
            reverse.Capture();
            IntVec3 splitOrigin = new IntVec3(Math.Min(expected.x, root.x), 0, Math.Min(expected.z, root.z));
            IntVec3 splitRoot = edge - PrefabUtility.GetAdjustedLocalPosition(expected - splitOrigin, Rot4.West);
            reverse.Place(splitRoot, Rot4.West);
            Check(scar.Map == b.RoofMap && scar.Position == origin && scar.HitPoints == 42,
                "splitting the joined hull returns the fracture to its original coordinates");
            Check(passenger.Map == b.RoofMap && passenger.Position == edge && passenger.Rotation == Rot4.North
                && second.Map == b.RoofMap && second.Position == origin && stays.Map == b.RoofMap,
                "split carries the pawn that crossed the seam along with the original passenger");
            ShipFlightTransitionService.TransferRoofCell(b.RoofMap, b.map, edge);
            Check(passenger.Map == b.map && passenger.Position == edge && stays.Map == b.RoofMap,
                "dropping a single roof cell moves its occupant to the matching interior cell");
        }
        finally { hooks.UnpatchAll(hooks.Id); }
    }

    // 独立小艇的飞行容器在夹具里只补角色标记；真实容器由成员结构索引推导同一属性。
    sealed class ShuttleFlightFrame : MapSpaceObject
    {
        internal ShuttleFlightFrame(int id, Map map) : base(id, map, new SpacePose(Vector3.forward, 0f)) { }
        protected override bool HasIndependentShuttle => true;
    }

    static MapSpaceObject PersonnelFlightFrame(UniverseManager universe, int id, Map map)
    {
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = TestBuildingDef("focusPersonnel" + id);
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.kindDef = new PawnKindDef { race = pawn.def };
        pawn.def.race.lifeStageAges = new List<LifeStageAge> { new LifeStageAge { def = new LifeStageDef() } };
        pawn.ageTracker = new Pawn_AgeTracker(pawn);
        Set(pawn.ageTracker, "cachedLifeStageIndex", 0);
        pawn.thingIDNumber = id;
        pawn.Name = new NameSingle("FocusPawn");
        pawn.health = new Pawn_HealthTracker(pawn);
        var holder = new CompPawnFleetCommand { parent = pawn };
        Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { holder });
        Set(typeof(Thing), pawn, "factionInt", Faction.OfPlayer);
        Set(typeof(Thing), pawn, "positionInt", map.Center);
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        var frame = new MapSpaceObject(id, map, new SpacePose(Vector3.forward, 0f));
        frame.SetPersonnel(pawn, new PawnSpaceflightSnapshot());
        universe.RegisterObject(frame);
        return frame;
    }

    // 显示层与船壳视图的唯一策略：舱外单位看外壳，落点层决定登舰后的视图，普通船沿用玩家选择。
    static void CheckFocusViewPolicy(UniverseManager universe)
    {
        var hooks = new Harmony("DeltaV.Tests.FocusViewPolicy");
        var game = Current.Game;
        var previousFocus = game.currentMapIndex;
        var previousRenderer = Find.World.renderer;
        try
        {
            hooks.Patch(AccessTools.PropertySetter(typeof(Game), nameof(Game.CurrentMap)),
                prefix: new HarmonyMethod(typeof(Program), nameof(RoofLaunchSetCurrentMap)));
            Find.World.renderer = (WorldRenderer)Raw(typeof(WorldRenderer));
            var boundary = MapRuntime.Current.FrameTransitions;
            var host = FleetMap(universe, 89400);
            var roof = TestMap(89401);
            // 一艘船顶必须仍有载荷才会保留：给主图同格铺实际屋顶并放一名舰顶乘员。
            var roofCell = new IntVec3(1, 0, 1);
            SetFixtureFoundation(host.map, roofCell, FixtureFoundation("focusPolicyFoundation"), host.objectId);
            host.map.roofGrid = new RoofGrid(host.map);
            var roofDefs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid")
                .GetValue(host.map.roofGrid);
            roofDefs[host.map.cellIndices.CellToIndex(roofCell)] = new RoofDef { defName = "focusPolicyRoof" };
            ShipStructureChanges.Notify(host.map);
            var roofOccupant = RoofFixturePawn(roof, roofCell, 89408);
            roof.listerThings.AllThings.Add(roofOccupant);
            host.SetRoofMap(roof);
            var bare = FleetMap(universe, 89402);
            var viewer = FleetMap(universe, 89403);
            var person = PersonnelFlightFrame(universe, 89404, TestMap(89405));
            var shuttle = new ShuttleFlightFrame(89406, TestMap(89407));
            universe.RegisterObject(shuttle);

            void View(Map map) { Current.Game.CurrentMap = map; boundary.Run(); }
            void Focus(SpaceObject target) { universe.SetFocused(target); boundary.Run(); }
            void Arrive(Map arrival)
            {
                universe.QueueMapTransition(() => universe.MapTransitions.ShowLayer(arrival,
                    universe.MapTransitions.HullFor(arrival)));
                boundary.Run();
            }
            void FocusPawn(Pawn pawn) => universe.MapTransitions.ShowLayer(pawn.Map,
                universe.MapTransitions.HullFor(pawn.Map), immediate: true);

            universe.SetHullView(false);
            View(viewer.map);
            Focus(person);
            Check(Find.CurrentMap == person.map && universe.ShowShipHulls,
                "focusing spacewalking personnel always shows the hull view");

            universe.SetHullView(false);
            View(viewer.map);
            Focus(shuttle);
            Check(Find.CurrentMap == shuttle.map && universe.ShowShipHulls,
                "focusing a free-flying shuttle always shows the hull view");

            // 殖民者栏：人员所在图决定模式，舱顶为船壳层，主图为舱内。
            Set(typeof(Thing), roofOccupant, "factionInt", Faction.OfPlayer);
            var interiorPawn = RoofFixturePawn(host.map, roofCell, 89409);
            Set(typeof(Thing), interiorPawn, "factionInt", Faction.OfPlayer);
            universe.SetHullView(false);
            View(host.map);
            FocusPawn(roofOccupant);
            Check(Find.CurrentMap == roof && universe.ShowShipHulls,
                "jumping to a pawn on the roof shows the roof layer in hull view");
            universe.SetHullView(true);
            View(roof);
            FocusPawn(interiorPawn);
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "jumping to a pawn on the ship interior shows that map without the hull view");
            universe.SetHullView(false);
            View(viewer.map);
            FocusPawn(person.PersonnelPawn);
            Check(Find.CurrentMap == person.map && universe.ShowShipHulls,
                "jumping to a spacewalking pawn shows its flight map in hull view");

            // 维护舱口：玩家正在看这艘船时，上下换层都跟随人员的新层。
            universe.SetHullView(false);
            View(host.map);
            universe.MapTransitions.FocusCrossedLayer(roofOccupant);
            boundary.Run();
            Check(Find.CurrentMap == roof && universe.ShowShipHulls,
                "crossing the hatch to the roof follows the pawn's new layer");
            universe.SetHullView(true);
            View(roof);
            universe.MapTransitions.FocusCrossedLayer(interiorPawn);
            boundary.Run();
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "crossing the hatch back inside follows the pawn's new layer");
            universe.SetHullView(false);
            View(viewer.map);
            universe.MapTransitions.FocusCrossedLayer(roofOccupant);
            boundary.Run();
            Check(Find.CurrentMap == viewer.map && !universe.ShowShipHulls,
                "a hatch crossing on another ship does not steal the camera");

            universe.SetHullView(false);
            View(viewer.map);
            universe.MapTransitions.CompleteExternalSwitch(
                new MapTransitionCoordinator.ExternalSwitchState { source = viewer.map }, person.map);
            Check(Find.CurrentMap == person.map && universe.ShowShipHulls,
                "an external switch to a spacewalk map restores the hull view");
            universe.SetHullView(true);
            View(person.map);
            universe.MapTransitions.CompleteExternalSwitch(
                new MapTransitionCoordinator.ExternalSwitchState { source = person.map }, host.map);
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "an external switch to a ship interior map shows the interior view");

            // 殖民者栏双击走 CameraJumper.TryJump；前缀按人员所在图切换显示。
            var jumpPrefix = AccessTools.Method(typeof(Patch_CameraJumpPawnFocus), "Prefix");
            universe.SetHullView(true);
            View(host.map);
            jumpPrefix.Invoke(null, new object[] { new GlobalTargetInfo(interiorPawn) });
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "the camera jump prefix switches an interior colonist to the interior view");
            universe.SetHullView(false);
            View(host.map);
            jumpPrefix.Invoke(null, new object[] { new GlobalTargetInfo(roofOccupant) });
            Check(Find.CurrentMap == roof && universe.ShowShipHulls,
                "the camera jump prefix switches a roof colonist to the roof layer");

            universe.SetHullView(false);
            View(roof);
            Arrive(roof);
            Check(Find.CurrentMap == roof && universe.ShowShipHulls,
                "a roof-deck arrival shows the roof layer in hull view");
            universe.SetHullView(true);
            Arrive(host.map);
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "an interior arrival returns to the ship map without the hull view");

            universe.SetHullView(true);
            View(roof);
            universe.QueueMapTransition(() => universe.ShipTransitions.ApplyDockingFocusHandoff(universe,
                new ShipFlightTransitionService.DockingFocusHandoff(host, default)));
            boundary.Run();
            Check(Find.CurrentMap == host.map && !universe.ShowShipHulls,
                "a completed docking focuses the host interior layer");

            universe.SetHullView(true);
            View(viewer.map);
            Focus(bare);
            Check(Find.CurrentMap == bare.map && universe.ShowShipHulls,
                "focusing an ordinary ship keeps the player's current hull view");

            // 将来多层：任何非主图层都按船壳层显示，人员聚焦不依赖“舰顶”名字。
            var upperDeck = TestMap(89410);
            host.AddLayer(upperDeck);
            universe.SetHullView(false);
            View(host.map);
            Arrive(upperDeck);
            Check(Find.CurrentMap == upperDeck && universe.ShowShipHulls,
                "any non-primary ship layer displays in hull view without roof-specific logic");
            universe.SetHullView(false);
            View(viewer.map);
            FocusPawn(roofOccupant);
            Check(Find.CurrentMap == roof && universe.ShowShipHulls,
                "pawn focus still resolves the roof after a second layer exists");
        }
        finally
        {
            hooks.UnpatchAll(hooks.Id);
            game.currentMapIndex = previousFocus;
            Find.World.renderer = previousRenderer;
        }
    }
}
