using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    internal sealed partial class ShipFlightTransitionService
    {
        // Capture uses the interior domain verbatim so both Gravships have the same originalPosition.
        internal sealed class RoofTransfer
        {
            private readonly Map source, destination;
            private readonly HashSet<IntVec3> cells;
            private Gravship cargo;
            private bool started;

            private RoofTransfer(Map source, Map destination, HashSet<IntVec3> cells)
            {
                this.source = source;
                this.destination = destination;
                this.cells = cells;
            }

            internal static RoofTransfer Prepare(UniverseManager universe, Map from, Map to,
                HashSet<IntVec3> cells, bool includeTerrain)
            {
                if (!includeTerrain || universe.FrameOf(from) is not MapSpaceObject source
                    || source.RoofMap is not Map roof
                    || !cells.Any(c => roof.thingGrid.ThingsListAtFast(c).Any(ShipMapLayers.IsRoofContent)))
                    return null;
                if (universe.FrameOf(to) is not MapSpaceObject target)
                    throw new InvalidOperationException("Destination has no map container");
                Map destination = universe.ShipLayers.EnsureForArrival(target)
                    ?? throw new InvalidOperationException("Could not create destination roof");
                return new RoofTransfer(roof, destination, cells);
            }

            internal void Capture()
            {
                cargo = GravshipInterop.CaptureDomain(source, cells, null, null, includeTerrain: false)
                    ?? throw new InvalidOperationException("Could not capture roof contents");
            }

            internal void Place(IntVec3 root, Rot4 rotation)
            {
                if (destination.Disposed || source.Disposed)
                    throw new InvalidOperationException("Roof transfer map was disposed");
                started = true;
                cargo.Rotation = rotation;
                using (GravshipInterop.TravelScope.Begin(cargo))
                {
                    GravshipInterop.StripDomain(cargo, source, cells, includeTerrain: false);
                    GravshipInterop.PlaceIntoMap(cargo, root, destination, 0);
                }
                RefreshRoofJobs(destination);
            }

            internal void Restore()
            {
                if (!started) return;
                using (GravshipInterop.TravelScope.Begin(cargo))
                {
                    GravshipInterop.StripDomain(cargo, destination, cells, includeTerrain: false);
                    cargo.Rotation = Rot4.North;
                    GravshipInterop.PlaceIntoMap(cargo, cargo.originalPosition, source, 0);
                }
                started = false;
                RefreshRoofJobs(source);
            }

            private void RefreshRoofJobs(Map map)
            {
                if (Current.Game?.GetComponent<UniverseManager>()?.FrameOf(map) is MapSpaceObject owner
                    && owner.RoofMap == map)
                    foreach (Pawn pawn in cargo.Pawns) MechBoardingController.MovedOnRoof(pawn);
            }

            internal static void Drop(Map source, Map target, IntVec3 cell)
            {
                var transfer = new RoofTransfer(source, target, new HashSet<IntVec3> { cell });
                transfer.Capture();
                try { transfer.Place(cell, Rot4.North); }
                catch { transfer.Restore(); throw; }
            }
        }

        internal static void TransferRoofCell(Map source, Map destination, IntVec3 cell)
            => RoofTransfer.Drop(source, destination, cell);
    }
}
