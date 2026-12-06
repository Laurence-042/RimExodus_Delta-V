using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 轨道 MapParent 的唯一纳管判定。类型开放，避免遗漏第三方子类。
    /// 星区架构 §4/§9：「每个可进入地图都属于一个 SpaceObject」——空画布锚对象
    /// （DeltaV_SpaceHostParent 与原版 Space def 画布站）与被停靠船占用的宿主图
    /// 一并纳管；未物化的空画布对象与其图同时按需物化，无未物化投影问题。
    /// </summary>
    public static class SpaceMapGovernance
    {
        public static bool IsGoverned(MapParent parent, UniverseManager universe = null)
        {
            if (parent == null || parent.Destroyed || parent is ShipPocketParent_DeltaV
                || parent is UniverseHostParent_DeltaV)
                return false;
            if (!parent.Tile.Valid || !parent.Tile.LayerDef.isSpace) return false;
            universe = universe ?? Current.Game?.GetComponent<UniverseManager>();
            // 已有容器承载的图（口袋容器图）不作为独立 POI 纳管；多船宿主图由宿主
            // 容器承载——多船同泊、他船再降落都依赖宿主保持 SpaceObject 身份。
            // 例外：该图由本 parent 自己的 NativeParent 镜像承载 = 正常物化态，
            // **自引用不算占用**（2026-09-25 修复：旧判定命中镜像自身 → IsGoverned
            // 恒 false → Synchronize 每 120 tick 注销/重注册振荡，objectId churn、
            // FrameOf 空窗、原版移除拦截失效）。
            if (universe != null && parent.Map != null)
            {
                SpaceObject occupant = universe.SpaceObjectOnMap(parent.Map);
                if (occupant != null
                    && !(occupant is PoiState mirror && mirror.kind == PoiKind.NativeParent
                         && mirror.nativeParent == parent))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsGoverned(Map map, UniverseManager universe = null)
        {
            return map != null && !map.Disposed && IsGoverned(map.Parent, universe);
        }

        public static bool HasPlayerPawn(Map map)
        {
            if (map == null || map.Disposed) return false;
            Faction player = Faction.OfPlayerSilentFail;
            if (player == null) return false;
            if (map.mapPawns.AllPawnsSpawned.Any(p => p.Faction == player || p.HostFaction == player))
                return true;
            var nested = new List<Thing>();
            ThingOwnerUtility.GetAllThingsRecursively(map, nested);
            return nested.OfType<Pawn>().Any(p => p.Faction == player || p.HostFaction == player);
        }

        public static bool MustStayActive(Map map, UniverseManager universe)
        {
            if (map == null || map.Disposed) return false;
            if (universe?.FrameOf(map) is MapSpaceObject owner && owner.RoofMap is Map roof
                && (owner.ContainsLayer(Find.CurrentMap) || ShipMapLayers.HasContents(roof))) return true;
            if (map == Find.CurrentMap || map.IsPlayerHome || HasPlayerPawn(map)
                || universe?.ShipTransitions.IsAwaitingDockingCleanup(map) == true
                || universe?.Generation?.IsGenerating(map) == true)
            {
                return true;
            }
            SpaceObject container = universe?.FrameOf(map);
            if (container?.IsAnchored == true) return true;
            return container?.HasTag(SpaceObjectTag.Ship) == true
                && container.HasFaction(Faction.OfPlayerSilentFail);
        }

        public static bool HasPlayerBuildings(Map map)
        {
            if (map == null || map.Disposed) return false;
            return map.listerBuildings.allBuildingsColonist.Any(building => !building.Destroyed);
        }

        /// <summary>冷退役提交前的纯查询；普通散落物品不构成阻塞。</summary>
        public static string ColdRetirementBlockReason(Map map, UniverseManager universe)
        {
            if (map == null || map.Disposed) return "map unavailable";
            if (universe?.FrameOf(map) is MapSpaceObject owner && owner.RoofMap is Map roof
                && ShipMapLayers.HasContents(roof)) return "occupied roof map";
            if (map == Find.CurrentMap || universe?.SpaceObjectOnMap(map) is MapSpaceObject focused
                && focused.ContainsLayer(Find.CurrentMap)) return "current map";
            if (HasPlayerPawn(map)) return "player pawn or prisoner";
            if (map.IsPlayerHome) return "player home";
            if (universe?.FrameOf(map)?.IsAnchored == true) return "grav anchor";
            if (HasPlayerBuildings(map)) return "player building";
            SpaceObject container = universe?.FrameOf(map);
            if (container?.HasTag(SpaceObjectTag.Ship) == true
                && container.HasFaction(Faction.OfPlayerSilentFail)) return "player ship";
            if (container != null && universe?.Missions.Protects(container) == true) return "active mission";
            if (universe?.Generation?.IsGenerating(map) == true) return "map generation";
            if (universe?.ShipTransitions.IsAwaitingStrategicTakeoff(map) == true
                || universe?.ShipTransitions.IsAwaitingDockingCleanup(map) == true
                || universe?.Approach.UsesMap(map) == true
                || universe?.SoftDock.UsesMap(map) == true) return "map transfer or docking";
            if (!ArchivedMapStore.CanUnloadLosslessly(map)) return "external map reference";
            return null;
        }

        public static IntVec3 GenerationSize(MapParent parent)
        {
            if (parent is Site site) return site.PreferredMapSize;
            return parent.def.overrideMapSize ?? Find.World.info.initialMapSize;
        }

        public static bool IsBlankLandingCanvas(Map map) => ShipStructureIndex.Read(map)?.IsBlankCanvas ?? true;
    }

    /// <summary>把所有轨道 POI WorldObject 投影进持久化 Universe State。</summary>
    public static class OrbitalPoiRegistry
    {
        /// <summary>地图首次可用时立即建立其真实 SpaceObject；周期同步只负责维护。</summary>
        public static PoiState EnsureForMap(UniverseManager universe, Map map)
        {
            if (universe == null || !SpaceMapGovernance.IsGoverned(map, universe)) return null;
            return EnsureForParent(universe, map.Parent);
        }

        private static PoiState EnsureForParent(UniverseManager universe, MapParent parent)
        {
            if (universe == null || !SpaceMapGovernance.IsGoverned(parent, universe)) return null;
            SpaceObject representation = universe.objects.FirstOrDefault(obj => NativeParentOf(obj) == parent);
            if (representation is ArchivedSpaceObject) return null;
            PoiState poi = representation as PoiState;
            if (poi == null)
            {
                poi = new PoiState(universe.AllocateOwnerId(), parent);
                universe.RegisterObject(poi);
                DeltaVLog.Message(DeltaVLogModule.Lifecycle,
                    $"registered orbital POI {parent.LabelCap} ({parent.GetType().FullName}, id={parent.ID})");
            }
            UpdateFromParent(poi, parent);
            return poi;
        }

        private static void UpdateFromParent(PoiState poi, MapParent parent)
        {
            poi.envLabel = parent.LabelCap;
            poi.map = parent.Map;
            poi.faction = parent.Faction;
            poi.pose.position = OrbitSphere.TileCenterDirection(parent.Tile);
            poi.pose.angle = 0f;
        }

        public static void NotifyDestroyed(MapParent parent)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            universe?.Generation?.CancelQueuedForParent(parent);
            if (universe == null || parent == null) return;
            foreach (SpaceObject obj in universe.objects.Where(o => NativeParentOf(o) == parent).ToList())
            {
                ReleaseDormantParent(obj);
                universe.MapStates.Forget(obj.map);
                universe.UnregisterObject(obj);
            }
        }

        public static void Synchronize(UniverseManager universe)
        {
            if (universe == null || Find.World?.worldObjects == null) return;
            List<MapParent> parents = Find.World.worldObjects.AllWorldObjects
                .OfType<MapParent>().Where(p => SpaceMapGovernance.IsGoverned(p, universe)).ToList();
            foreach (MapParent parent in parents)
            {
                EnsureForParent(universe, parent);
            }

            HashSet<MapParent> live = new HashSet<MapParent>(parents);
            foreach (SpaceObject stale in universe.objects
                .Where(obj => IsNativeRepresentation(obj)
                    && (NativeParentOf(obj) is not MapParent parent
                        || parent.Destroyed || !live.Contains(parent))).ToList())
            {
                ReleaseDormantParent(stale);
                universe.MapStates.Forget(stale.map);
                universe.UnregisterObject(stale);
            }
        }

        internal static bool HasArchivedRepresentation(UniverseManager universe, MapParent parent)
            => universe != null && parent != null && universe.objects.Any(obj =>
                obj is ArchivedSpaceObject { nativeParentRepresentation: true } archive
                && archive.parent == parent);

        internal static bool TryGetRepresentation(UniverseManager universe, MapParent parent,
            out SpaceObject representation)
        {
            representation = universe?.objects.FirstOrDefault(obj => NativeParentOf(obj) == parent);
            return representation != null;
        }

        private static MapParent NativeParentOf(SpaceObject obj) => obj switch
        {
            PoiState { kind: PoiKind.NativeParent } poi => poi.nativeParent,
            ArchivedSpaceObject { nativeParentRepresentation: true } archive => archive.parent,
            _ => null
        };

        private static bool IsNativeRepresentation(SpaceObject obj) => obj is PoiState { kind: PoiKind.NativeParent }
            || obj is ArchivedSpaceObject { nativeParentRepresentation: true };

        private static void ReleaseDormantParent(SpaceObject obj)
        {
            if (obj is PoiState poi)
            {
                OrbitalHomePolicy.ReleaseDormantParent(poi);
                return;
            }
            if (obj is not ArchivedSpaceObject { dormantNativeParent: not null } archive) return;
            MapParent dormant = archive.dormantNativeParent;
            archive.dormantNativeParent = null;
            if (!dormant.Destroyed) dormant.Destroy();
        }
    }
}
