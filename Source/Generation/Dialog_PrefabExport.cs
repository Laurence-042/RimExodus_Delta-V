using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed class Dialog_PrefabExport : Window
    {
        private enum Region { Ship, Home, Scene }
        private enum Personnel { All, Aboard, Markers }
        private readonly Map map;
        private readonly ShipBase ship;
        private readonly UniverseManager universe;
        private Region region;
        private Personnel personnel;
        private string filename = "Prefab_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        private HashSet<IntVec3> cells;
        private List<Pawn> pawns;
        private int skippedEdges;
        public override Vector2 InitialSize => new Vector2(580f, 346f);

        internal Dialog_PrefabExport(Map map, ShipBase ship, UniverseManager universe)
        {
            this.map = map;
            this.ship = ship;
            this.universe = universe;
            forcePause = true;
            doCloseX = true;
            absorbInputAroundWindow = true;
            region = HasShip ? Region.Ship : Region.Scene;
            Refresh();
        }

        private bool HasShip => ship.IsValid && ship.Map == map;

        private void Refresh()
        {
            cells = new HashSet<IntVec3>();
            if (map.Disposed) { pawns = new List<Pawn>(); skippedEdges = 0; return; }
            switch (region)
            {
                case Region.Ship:
                    if (HasShip) cells.UnionWith(ship.HullCells);
                    break;
                case Region.Home:
                    cells.UnionWith(map.areaManager.Home.ActiveCells);
                    break;
                case Region.Scene:
                    foreach (var c in map.AllCells)
                        if (map.terrainGrid.FoundationAt(c) != null || map.roofGrid.RoofAt(c) != null
                            || map.terrainGrid.TerrainAt(c) is TerrainDef terrain && terrain != TerrainDefOf.Space)
                            cells.Add(c);
                    foreach (var thing in map.listerThings.AllThings)
                        if (thing is Pawn || thing.def.category == ThingCategory.Building || thing.def.category == ThingCategory.Item)
                            cells.UnionWith(thing.OccupiedRect().Cells.Where(c => c.InBounds(map)));
                    break;
            }
            pawns = map.mapPawns.AllPawnsSpawned.Where(p => cells.Contains(p.Position) && !p.Dead
                && (personnel == Personnel.All || personnel == Personnel.Aboard && ShipRegistry.IsPhysicallyAboard(ship, p)))
                .OrderBy(p => p.thingIDNumber).ToList();
            var included = new HashSet<int>(pawns.Select(p => p.thingIDNumber));
            foreach (var thing in map.listerThings.AllThings)
                if ((thing.def.category == ThingCategory.Building || thing.def.category == ThingCategory.Item)
                    && cells.Contains(thing.Position)) included.Add(thing.thingIDNumber);
            var crossing = new HashSet<(int, int)>();
            void Count(int parent, int child)
            {
                if (parent > 0 && child > 0 && included.Contains(parent) != included.Contains(child)) crossing.Add((parent, child));
            }
            int AnchorId(DriveSubject subject)
            {
                var anchor = ShipRegistry.ShipByIdentity(subject).Anchor;
                if (anchor == null) return 0;
                if (!anchor.Spawned && ThingOwnerUtility.GetFirstSpawnedParentThing(anchor) is Thing holder
                    && included.Contains(holder.thingIDNumber)) included.Add(anchor.thingIDNumber);
                return anchor.thingIDNumber;
            }
            foreach (var node in universe.Fleets.All.Where(n => n.Parent.key > 0))
                Count(AnchorId(node.Parent), AnchorId(node.Subject));
            foreach (var thing in map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamed("DeltaV_PrefabPawnMarker")))
            {
                var marker = thing.TryGetComp<CompPrefabPawnSpawner>();
                Count(marker.leaderThingId, thing.thingIDNumber);
                if (marker.childThingIds != null) foreach (int child in marker.childThingIds) Count(thing.thingIDNumber, child);
            }
            skippedEdges = crossing.Count;
        }

        public override void DoWindowContents(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            list.Label("DeltaV_ExportTitle".Translate());
            filename = list.TextEntryLabeled("DeltaV_ExportName".Translate(), filename);
            if (list.ButtonText("DeltaV_ExportRegion".Translate(("DeltaV_ExportRegion" + region).Translate())))
                Choose<Region>(r => { region = r; Refresh(); }, r => r != Region.Ship || HasShip, "DeltaV_ExportRegion");
            if (list.ButtonText("DeltaV_ExportCrew".Translate(("DeltaV_ExportCrew" + personnel).Translate())))
                Choose<Personnel>(p => { personnel = p; Refresh(); }, p => p != Personnel.Aboard || HasShip, "DeltaV_ExportCrew");
            list.Label("DeltaV_ExportPreview".Translate(cells.Count, pawns.Count, skippedEdges));
            list.Gap();
            if (list.ButtonText("DeltaV_ExportTitle".Translate()) && DebugSettings.godMode)
            {
                Refresh();
                if (cells.Count == 0) Messages.Message("DeltaV_ExportNoCells".Translate(), MessageTypeDefOf.RejectInput, false);
                else try
                {
                    string path = MapPrefab.UserExportPath(filename);
                    if (File.Exists(path)) Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                        "DeltaV_ExportReplace".Translate(path), Save));
                    else Save();
                }
                catch (ArgumentException) { Messages.Message("DeltaV_ExportInvalidName".Translate(), MessageTypeDefOf.RejectInput, false); }
            }
            list.End();
        }

        private static void Choose<T>(Action<T> select, Func<T, bool> allowed, string prefix) where T : Enum =>
            Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(T)).Cast<T>().Where(allowed)
                .Select(value => new FloatMenuOption((prefix + value).Translate(), () => select(value))).ToList()));

        private void Save()
        {
            if (!DebugSettings.godMode || map.Disposed) return;
            try
            {
                SharedMapBackend.Export(map, filename.Trim(), cells, out string path, pawns);
                Messages.Message("DeltaV_PrefabExportSaved".Translate(path), MessageTypeDefOf.PositiveEvent, false);
                Close();
            }
            catch (Exception error)
            {
                Log.Error($"[DeltaV] Prefab export from {UniverseManager.MapTag(map)} failed: {error}");
                Messages.Message("DeltaV_PrefabExportFailed".Translate(), MessageTypeDefOf.RejectInput, false);
            }
        }
    }
}
