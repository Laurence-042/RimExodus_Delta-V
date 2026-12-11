using System.Linq;
using RimWorld;
using Verse;

namespace DeltaV
{
    // Both visible ends are native portals. Their maps and common cell determine the pair.
    public sealed class Building_MaintenanceHatch : MapPortal
    {
        internal bool IsRoof => def == DeltaVDefOf.DeltaV_MaintenanceHatchExit;
        private MapSpaceObject Owner => Current.Game?.GetComponent<UniverseManager>()?.FrameOf(Map) as MapSpaceObject;
        internal static Building_MaintenanceHatch At(Map map, IntVec3 cell) => map?.thingGrid
            .ThingsListAtFast(cell).OfType<Building_MaintenanceHatch>().FirstOrDefault();

        public override string EnterString => (IsRoof ? "DeltaV_MaintenanceHatchEnterInterior"
            : "DeltaV_MaintenanceHatchEnterRoof").Translate();

        public override bool IsEnterable(out string reason)
        {
            var owner = Owner;
            var ladder = IsRoof ? At(owner?.map, Position) : this;
            bool valid = Spawned && owner != null && !owner.DrawsAboveHostMap
                && Map == (IsRoof ? owner.RoofMap : owner.map) && ladder?.Spawned == true
                && SubstructureOwnership.HasFoundation(owner.map, Position)
                && ShipMapLayers.Supports(owner.map, Position) && Position.Standable(owner.map)
                && (owner.RoofMap == null || Position.Standable(owner.RoofMap));
            reason = valid ? "" : "DeltaV_MaintenanceHatchUnavailable".Translate().ToString();
            if (valid && !PlayerAccess.CanInteract(ladder))
            { reason = "DeltaV_SoftDockTransferNoWorker".Translate(); return false; }
            return valid;
        }

        // Vanilla asks for the target only when delivering a pawn or cargo, not when
        // opening its dialog or queuing a job. Create the layer through its existing initializer.
        public override Map GetOtherMap() => IsRoof ? Owner.map
            : Current.Game.GetComponent<UniverseManager>().ShipLayers.EnsureForArrival(Owner);
        public override IntVec3 GetDestinationLocation() => Position;
        public override void OnEntered(Pawn pawn)
        {
            Notify_ThingAdded(pawn);
            pawn.PostSwapMap();
            // 玩家正在看这艘船时，换层后跟随人员的新层（上下双向）。
            Current.Game?.GetComponent<UniverseManager>()?.MapTransitions.FocusCrossedLayer(pawn);
        }

        internal void CancelLoading()
        {
            if (Spawned && leftToLoad != null) CancelLoad();
        }

        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            CancelLoading();
            base.DeSpawn(mode);
        }
    }

    public sealed class PlaceWorker_MaintenanceHatch : PlaceWorker
    {
        public override AcceptanceReport AllowsPlacing(BuildableDef checkingDef, IntVec3 loc,
            Rot4 rot, Map map, Thing thingToIgnore = null, Thing thing = null)
            => SubstructureOwnership.HasFoundation(map, loc) && ShipMapLayers.Supports(map, loc)
                ? AcceptanceReport.WasAccepted : "DeltaV_MaintenanceHatchUnavailable".Translate();
    }
}
