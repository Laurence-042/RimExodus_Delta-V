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
            foreach (Map layer in owner.Layers.Skip(1)) WatchLayer(owner, layer);
        }

        private void WatchLayer(MapSpaceObject owner, Map layer)
        {
            if (watches.ContainsKey(layer)) return;
            Map roof = owner.RoofMap;
            bool isRoof = layer == roof;
            universe.ShipStructure.For(owner.map);
            universe.ShipStructure.For(layer);
            var structure = universe.ShipStructure.WatchMap(owner.map,
                ShipStructureAspect.Roof | ShipStructureAspect.Foundation
                    | ShipStructureAspect.Ownership | ShipStructureAspect.Membership | ShipStructureAspect.Footprint, batch =>
                {
                    Synchronize(owner, layer, batch.Changes.Where(change => change.Cell.HasValue
                        && (change.Thing == null || change.Thing is Building_MaintenanceHatch))
                        .Select(change => change.Cell.Value).Distinct());
                });
            var surface = isRoof ? universe.ShipStructure.WatchMap(roof, ShipStructureAspect.Foundation, batch =>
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
            }) : null;
            var contents = isRoof ? universe.ShipStructure.WatchMap(roof,
                ShipStructureAspect.Items | ShipStructureAspect.Membership, batch =>
            {
                if (batch.Changes.Any(change => change.Thing != null && IsRoofContent(change.Thing)))
                    QueueContentsReview(owner);
            }) : null;
            watches.Add(layer, () =>
            {
                structure.Dispose();
                surface?.Dispose();
                contents?.Dispose();
            });
            Synchronize(owner, layer, layer.AllCells);
            if (!isRoof) return;
            // A save can occur between losing support and the queued map transition.
            foreach (IntVec3 cell in roof.listerThings.AllThings.Where(IsRoofContent).Select(t => t.Position).Distinct())
                if (!Supports(owner.map, cell))
                    universe.QueueMapTransition(() => Settle(owner, roof, cell));
            QueueContentsReview(owner);
        }

        private void Synchronize(MapSpaceObject owner, Map layer, IEnumerable<IntVec3> cells)
        {
            using var changes = universe.ShipStructure.BeginChanges();
            bool ownershipChanged = false;
            foreach (IntVec3 cell in cells) ownershipChanged |= SyncSurface(owner, layer, cell);
            if (ownershipChanged) SubstructureOwnership.For(layer).NotifyOwnershipChanged();
        }

        private static bool SyncSurface(MapSpaceObject owner, Map layer, IntVec3 cell)
        {
            Map main = owner.map;
            bool isRoof = layer == owner.RoofMap;
            TerrainGrid grid = layer.terrainGrid;
            if (isRoof && grid.TopTerrainAt(cell) != TerrainDefOf.Space)
                grid.SetTerrain(cell, TerrainDefOf.Space);
            TerrainDef surface = isRoof ? (Supports(main, cell) ? Deck : null)
                : SubstructureOwnership.FoundationAt(main, cell);
            if (surface != null)
            {
                if (grid.FoundationAt(cell) != surface) grid.SetFoundation(cell, surface);
            }
            else if (grid.FoundationAt(cell) != null)
                grid.RemoveFoundation(cell, doLeavings: false);
            var ownership = SubstructureOwnership.For(layer);
            int id = surface != null ? SubstructureOwnership.TryGet(main)?.OwnerAt(cell) ?? 0 : 0;
            bool changed = ownership.OwnerAt(cell) != id;
            if (changed) ownership.Assign(cell, id);
            if (!isRoof) return changed;
            var ladder = Building_MaintenanceHatch.At(main, cell);
            var hatch = Building_MaintenanceHatch.At(layer, cell);
            if (ladder != null && Supports(main, cell) && SubstructureOwnership.HasFoundation(main, cell))
            {
                if (hatch != null) return changed;
                hatch = (Building_MaintenanceHatch)ThingMaker.MakeThing(DeltaVDefOf.DeltaV_MaintenanceHatchExit);
                hatch.SetFaction(ladder.Faction);
                GenSpawn.Spawn(hatch, cell, layer);
            }
            else
            {
                ladder?.CancelLoading();
                hatch?.Destroy();
            }
            return changed;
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
            owner.SetRoofMap(null);
        }

        internal void Forget(Map layer)
        {
            if (watches.Remove(layer, out var unsubscribe)) unsubscribe();
            pendingReviews.Remove(layer);
        }

        private void QueueContentsReview(MapSpaceObject owner)
        {
            Map roof = owner?.RoofMap;
            if (roof == null || !pendingReviews.Add(roof)) return;
            universe.QueueMapTransition(() =>
            {
                if (!pendingReviews.Remove(roof)) return;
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
