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
        private readonly Dictionary<Map, Action> watches = new Dictionary<Map, Action>();
        private readonly HashSet<Map> pendingReviews = new HashSet<Map>();
        private static TerrainDef Deck => DefDatabase<TerrainDef>.GetNamed("DeltaV_RoofDeck");

        internal ShipMapLayers(UniverseManager universe) => this.universe = universe;

        internal static bool Supports(Map main, IntVec3 cell) => main != null && cell.InBounds(main)
            && ShellHullVisuals.HasConstructedRoof(main, cell) && !MoonPoolUtility.IsFieldRoofAt(main, cell);

        internal static bool HasSurface(Map map, IntVec3 cell) => map != null && cell.InBounds(map)
            && Current.Game?.GetComponent<UniverseManager>()?.FrameOf(map) is MapSpaceObject host
            && host.RoofMap == map && map.terrainGrid.FoundationAt(cell) == Deck;

        internal static bool RemoveSurface(Map map, IntVec3 cell)
        {
            if (!HasSurface(map, cell)) return false;
            map.terrainGrid.RemoveFoundation(cell, doLeavings: false);
            return true;
        }

        internal static bool IsRoofContent(Thing thing) => thing is Building_RoofBreach || SpaceScatterService.IsCargo(thing);

        internal static bool HasContents(Map map) => map != null && !map.Disposed
            && map.listerThings.AllThings.Any(IsRoofContent);

        internal Map EnsureForArrival(MapSpaceObject owner)
        {
            if (owner.RoofMap != null)
            {
                QueueContentsReview(owner);
                return owner.RoofMap;
            }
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
            universe.ShipStructure.For(roof);
            var structure = universe.ShipStructure.WatchMap(owner.map,
                ShipStructureAspect.Roof | ShipStructureAspect.Foundation
                    | ShipStructureAspect.Membership | ShipStructureAspect.Footprint, batch =>
                {
                    foreach (var change in batch.Changes)
                        if (change.Cell is IntVec3 cell && (change.Thing == null
                            || change.Thing is Building_MaintenanceHatch)) SyncSurface(owner.map, roof, cell);
                });
            var surface = universe.ShipStructure.WatchMap(roof, ShipStructureAspect.Foundation, batch =>
            {
                foreach (var change in batch.Changes)
                {
                    // Read the current surface too: a batched removal may already have been rebuilt.
                    if (change.Cell is not IntVec3 cell || change.Before != Deck || change.After == Deck
                        || roof.terrainGrid.FoundationAt(cell) == Deck) continue;
                    owner.map.roofGrid.SetRoof(cell, null);
                    Building_RoofBreach.At(roof, cell)?.Destroy();
                    if (roof.thingGrid.ThingsListAtFast(cell).Any(SpaceScatterService.IsCargo))
                        universe.QueueMapTransition(() => Settle(owner, roof, cell));
                    QueueEmptyRelease(owner);
                }
            });
            var contents = universe.ShipStructure.WatchMap(roof,
                ShipStructureAspect.Items | ShipStructureAspect.Membership, batch =>
            {
                if (batch.Changes.Any(change => change.Thing != null && IsRoofContent(change.Thing)))
                    QueueContentsReview(owner);
            });
            watches.Add(roof, () =>
            {
                structure.Dispose();
                surface.Dispose();
                contents.Dispose();
            });
            // A save can occur between losing support and the queued map transition.
            foreach (IntVec3 cell in owner.map.listerThings.AllThings.Concat(roof.listerThings.AllThings)
                .OfType<Building_MaintenanceHatch>().Select(hatch => hatch.Position).Distinct().ToList())
                SyncSurface(owner.map, roof, cell);
            foreach (IntVec3 cell in roof.listerThings.AllThings.Where(IsRoofContent).Select(t => t.Position).Distinct())
                if (!Supports(owner.map, cell))
                    universe.QueueMapTransition(() => Settle(owner, roof, cell));
            QueueContentsReview(owner);
        }

        private static void SyncSurface(Map main, Map roof, IntVec3 cell)
        {
            TerrainGrid grid = roof.terrainGrid;
            if (grid.TopTerrainAt(cell) != TerrainDefOf.Space)
                grid.SetTerrain(cell, TerrainDefOf.Space);
            if (Supports(main, cell))
            {
                if (grid.FoundationAt(cell) != Deck) grid.SetFoundation(cell, Deck);
            }
            else if (grid.FoundationAt(cell) != null)
                grid.RemoveFoundation(cell, doLeavings: false);
            var ladder = Building_MaintenanceHatch.At(main, cell);
            var hatch = Building_MaintenanceHatch.At(roof, cell);
            if (ladder != null && Supports(main, cell) && SubstructureOwnership.HasFoundation(main, cell))
            {
                if (hatch != null) return;
                hatch = (Building_MaintenanceHatch)ThingMaker.MakeThing(DeltaVDefOf.DeltaV_MaintenanceHatchExit);
                hatch.SetFaction(ladder.Faction);
                GenSpawn.Spawn(hatch, cell, roof);
            }
            else
            {
                ladder?.CancelLoading();
                hatch?.Destroy();
            }
        }

        private void Settle(MapSpaceObject owner, Map roof, IntVec3 cell)
        {
            if (owner.RoofMap != roof || universe.ObjectById(owner.objectId) != owner
                || Supports(owner.map, cell)) return;
            Building_RoofBreach.At(roof, cell)?.Destroy();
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
            if (watches.TryGetValue(roof, out var unsubscribe)) unsubscribe();
            watches.Remove(roof);
            pendingReviews.Remove(roof);
            universe.ForgetLayer(roof);
            owner.SetRoofMap(null);
        }

        private void QueueContentsReview(MapSpaceObject owner)
        {
            Map roof = owner?.RoofMap;
            if (roof == null || !pendingReviews.Add(roof)) return;
            universe.QueueMapTransition(() =>
            {
                pendingReviews.Remove(roof);
                if (owner.RoofMap != roof || universe.ObjectById(owner.objectId) != owner) return;
                if (!HasContents(roof)) ReleaseEmpty(owner);
                else if (universe.ShowShipHulls && Current.Game.CurrentMap == owner.map)
                    universe.MapTransitions.RequestLayer(owner, true);
            });
        }

        internal void QueueEmptyRelease(MapSpaceObject owner)
        {
            if (owner?.RoofMap is Map roof && !HasContents(roof)) QueueContentsReview(owner);
        }

        internal void ReleaseEmpty(MapSpaceObject owner)
        {
            Map roof = owner.RoofMap;
            if (roof == null || HasContents(roof)) return;
            if (Current.Game.CurrentMap == roof)
            {
                if (!universe.MapTransitions.IsActive) { QueueContentsReview(owner); return; }
                Current.Game.CurrentMap = owner.map;
                if (Current.Game.CurrentMap == roof) return;
                universe.Personnel.SourceLayerReleased(roof, Current.Game.CurrentMap);
            }
            Forget(owner);
            if (!roof.Disposed) universe.MapStates.DestroyPocketMap(roof);
        }
    }
}
