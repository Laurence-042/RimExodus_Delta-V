using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 原版世界运输的逐舰到达动作。星区 tile 只负责旅程地址；到达地图按稳定飞船身份
    /// 重新解析，避免把无 worldtile 的口袋 MapParent 当作持久目标。
    /// </summary>
    public sealed class TransportersArrivalAction_LandOnShip : TransportersArrivalAction
    {
        private int targetObjectId;
        private int targetKey;
        private DriveSubjectKind targetKind;
        private IntVec3 cell;
        private Rot4 rotation;

        public override bool GeneratesMap => false;

        public TransportersArrivalAction_LandOnShip() { }

        internal TransportersArrivalAction_LandOnShip(DriveSubject target, int targetObjectId,
            IntVec3 cell, Rot4 rotation)
        {
            this.targetObjectId = targetObjectId;
            targetKey = target.key;
            targetKind = target.kind;
            this.cell = cell;
            this.rotation = rotation;
        }

        internal DriveSubject Target => new DriveSubject(targetObjectId, targetKey, targetKind);

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref targetObjectId, "targetObjectId");
            Scribe_Values.Look(ref targetKey, "targetKey");
            Scribe_Values.Look(ref targetKind, "targetKind", DriveSubjectKind.Foundation);
            Scribe_Values.Look(ref cell, "cell");
            Scribe_Values.Look(ref rotation, "rotation");
        }

        public override FloatMenuAcceptanceReport StillValid(
            IEnumerable<IThingHolder> pods, PlanetTile destinationTile)
        {
            FloatMenuAcceptanceReport report = base.StillValid(pods, destinationTile);
            return report && ResolveTargetMap(destinationTile) != null;
        }

        public override void Arrived(List<ActiveTransporterInfo> transporters, PlanetTile tile)
        {
            Map map = ResolveTargetMap(tile);
            if (map == null || transporters == null || transporters.Count == 0)
            {
                Log.Error("[DeltaV] A shuttle reached its selected ship, but the target map "
                    + "could no longer be resolved during the arrival action.");
                return;
            }
            if (transporters.Count > 1)
                Log.Error("[DeltaV] Shuttles can only have one transporter in a launch group.");

            Thing lookTarget = TransportersArrivalActionUtility.GetLookTarget(transporters);
            IntVec3 landingCell = cell.IsValid && cell.InBounds(map)
                ? cell : DropCellFinder.GetBestShuttleLandingSpot(map, Faction.OfPlayer);
            TransportersArrivalActionUtility.DropShuttle(
                transporters.FirstOrDefault(), map, landingCell, rotation);
            Messages.Message("MessageShuttleArrived".Translate(), lookTarget,
                MessageTypeDefOf.TaskCompletion);
        }

        internal Map ResolveTargetMap(PlanetTile destinationTile)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe == null) return null;

            ShipBase ship = ShipRegistry.ShipByIdentity(Target);
            if (ship.IsValid && ship.PlayerAccessLevel == PlayerAccessLevel.Player
                && Usable(ship.Map)) return ship.Map;

            SpaceObject original = universe.ObjectById(targetObjectId);
            if (Usable(original?.map) && original.Ships.Any(candidate =>
                    candidate.IsValid
                    && candidate.PlayerAccessLevel == PlayerAccessLevel.Player))
            {
                return original.map;
            }

            return universe.StrategicAddresses.PlayerShipsInSector(destinationTile)
                .Select(candidate => candidate.Map).FirstOrDefault(Usable);
        }

        private static bool Usable(Map map) => map != null && !map.Disposed
            && map.Parent is ShipPocketParent_DeltaV;
    }
}
