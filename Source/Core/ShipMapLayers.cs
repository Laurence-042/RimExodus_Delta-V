using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace DeltaV
{
    internal sealed class ShipMapLayers
    {
        private readonly UniverseManager universe;
        private readonly Dictionary<Map, IDisposable> watches = new Dictionary<Map, IDisposable>();
        private static TerrainDef Deck => DefDatabase<TerrainDef>.GetNamed("DeltaV_RoofDeck");

        internal ShipMapLayers(UniverseManager universe) => this.universe = universe;

        internal static bool Supports(Map main, IntVec3 cell) => main != null && cell.InBounds(main)
            && ShellHullVisuals.HasShellRoof(main, cell);

        internal static bool HasContents(Map map) => map != null && !map.Disposed
            && map.listerThings.AllThings.Any(SpaceScatterService.IsCargo);

        internal Map Ensure(MapSpaceObject owner)
        {
            if (owner.RoofMap != null) return owner.RoofMap;
            Map main = owner.map;
            if (main == null || main.Disposed) return null;
            Map roof = ShipPocketMapFactory.GenerateLayer(main, universe);
            if (roof == null) return null;
            try
            {
                owner.SetRoofMap(roof);
                foreach (IntVec3 cell in roof.AllCells) SyncSurface(main, roof, cell);
                Watch(owner);
                return roof;
            }
            catch
            {
                Forget(owner);
                universe.MapStates.DestroyPocketMap(roof);
                throw;
            }
        }

        internal void Watch(MapSpaceObject owner)
        {
            Map roof = owner.RoofMap;
            if (roof == null || watches.ContainsKey(roof)) return;
            universe.ShipStructure.For(owner.map);
            watches.Add(roof, universe.ShipStructure.WatchMap(owner.map,
                ShipStructureAspect.Roof | ShipStructureAspect.Foundation, batch =>
                {
                    foreach (var change in batch.Changes)
                    {
                        if (change.Cell is not IntVec3 cell || !SyncSurface(owner.map, roof, cell)) continue;
                        if (roof.thingGrid.ThingsListAtFast(cell).Any(SpaceScatterService.IsCargo))
                            universe.QueueMapTransition(() => Settle(owner, roof, cell));
                    }
                }));
            // A save can occur between losing support and the queued map transition.
            foreach (IntVec3 cell in roof.listerThings.AllThings.Where(SpaceScatterService.IsCargo).Select(t => t.Position).Distinct())
                if (!Supports(owner.map, cell))
                    universe.QueueMapTransition(() => Settle(owner, roof, cell));
        }

        private static bool SyncSurface(Map main, Map roof, IntVec3 cell)
        {
            bool supported = Supports(main, cell);
            TerrainDef terrain = supported ? Deck : DeltaVDefOf.DeltaV_Void;
            if (cell.GetTerrain(roof) == terrain) return false;
            roof.terrainGrid.SetTerrain(cell, terrain);
            return !supported;
        }

        private void Settle(MapSpaceObject owner, Map roof, IntVec3 cell)
        {
            if (owner.RoofMap != roof || universe.ObjectById(owner.objectId) != owner
                || Supports(owner.map, cell)) return;
            if (SubstructureOwnership.HasFoundation(owner.map, cell) && cell.Walkable(owner.map))
            {
                var drilling = roof.thingGrid.ThingsListAtFast(cell).OfType<Pawn>()
                    .Where(p => p.TryGetComp<CompPawnFleetCommand>()?.boarding?.phase == BoardingPhase.Roof).ToList();
                ShipFlightTransitionService.TransferRoofCell(roof, owner.map, cell);
                foreach (Pawn pawn in drilling)
                    if (pawn.Map == owner.map && pawn.Position == cell)
                        universe.Boarders.EnteredInterior(pawn);
            }
            else
                foreach (Thing thing in roof.thingGrid.ThingsListAtFast(cell).Where(SpaceScatterService.IsCargo).ToList())
                    universe.Scatter.TryScatter(thing);
            QueueEmptyRelease(owner);
        }

        internal void Forget(MapSpaceObject owner)
        {
            Map roof = owner.RoofMap;
            if (roof == null) return;
            if (watches.TryGetValue(roof, out var subscription)) subscription.Dispose();
            watches.Remove(roof);
            universe.ForgetLayer(roof);
            owner.SetRoofMap(null);
        }

        internal void QueueEmptyRelease(MapSpaceObject owner)
        {
            Map roof = owner?.RoofMap;
            if (roof == null || roof == Find.CurrentMap || HasContents(roof)) return;
            universe.QueueMapTransition(() =>
            {
                if (owner.RoofMap == roof) ReleaseEmpty(owner);
            });
        }

        internal void ReleaseEmpty(MapSpaceObject owner)
        {
            Map roof = owner.RoofMap;
            if (roof == null || roof == Find.CurrentMap || HasContents(roof)) return;
            Forget(owner);
            if (!roof.Disposed) universe.MapStates.DestroyPocketMap(roof);
        }
    }
}
