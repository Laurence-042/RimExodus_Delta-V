using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed partial class SpaceMapStateManager
    {
        /// <summary>建筑/地形事件合并到帧边界；复核搬运、生成后的最终内容。</summary>
        internal void QueueStructureCheck(Map map)
        {
            if (map == null) return;
            SpaceObject owner = universe.FrameOf(map);
            // Do not discover members/roles while publishing a structural mutation.
            // The full eligibility query belongs at the coalesced frame boundary.
            if (!UsesStructureRetirement(owner)) return;
            int version = owner.RepresentationVersion;
            if (!TryBeginTransition(owner, MapTransitionKind.StructureReview, map)) return;
            universe.QueueFrameAction(() =>
            {
                if (!TransitionStillCurrent(owner.objectId, MapTransitionKind.StructureReview, version, map)) return;
                try
                {
                    if (universe.ObjectById(owner.objectId) == owner && owner.RepresentationVersion == version
                        && owner.map == map && UsesStructureRetirement(owner))
                    {
                        if (!map.Disposed && universe.Generation?.IsGenerating(map) != true)
                            universe.ShipTransitions.FinishEmptyWorksite(map);
                        RecycleUnsupportedMap(map);
                    }
                }
                finally { CompleteTransition(owner.objectId, MapTransitionKind.StructureReview, version); }
            });
        }

        /// <summary>
        /// 无承载结构回收只认对象表示和玩家明确的地图用途，不再按宿主类型拆成两套流程。
        /// 原生轨道图只有降落作业图或显式定居点参加，避免误删普通任务图和自然天体。
        /// </summary>
        internal static bool UsesStructureRetirement(SpaceObject owner) => owner is MapSpaceObject
            && !UsesSeparateLifecycle(owner)
            && owner.map?.GetComponent<DeltaVPocketMapMetadata>()?.strategicDeparturePreserved != true
            && (owner.map?.Parent is ShipPocketParent_DeltaV
                || owner is PoiState { kind: PoiKind.NativeParent }
                    && (owner.IsWorksite || OrbitalHomePolicy.IsEstablished(owner.map)));

        private static bool UsesSeparateLifecycle(SpaceObject owner) => owner.projectileRoleOverride
            || ((owner.baseTag | (owner.Payload?.Role ?? 0))
                & (SpaceObjectTag.Projectile | SpaceObjectTag.Scattered | SpaceObjectTag.Personnel)) != 0;

        internal static bool HasMapSupport(SpaceObject owner)
        {
            if (owner?.map == null || owner.map.Disposed) return false;
            if (UsesSeparateLifecycle(owner)) return true;
            var ownership = SubstructureOwnership.For(owner.map);
            return ownership.SpawnedBuildingCount != 0 || ownership.SupportCellCount != 0;
        }

        /// <summary>只在安全帧上下文调用；当前聚焦、玩家 Pawn 或物品均不阻止无承载图回收。</summary>
        internal bool RecycleUnsupportedMap(Map map)
        {
            SpaceObject owner = universe.FrameOf(map);
            if (!UsesStructureRetirement(owner) || map.Disposed || !Find.Maps.Contains(map)
                || universe.IsResettingScene || universe.Generation?.IsGenerating(map) == true
                || universe.ShipTransitions.IsAwaitingStrategicTakeoff(map)
                || universe.ShipTransitions.IsAwaitingDockingCleanup(map) || HasMapSupport(owner)) return false;

            bool wasFocused = Find.CurrentMap == map;
            if (!universe.Scatter.ScatterLoose(map)) return false;
            SpaceObject fallback = null;
            if (wasFocused)
            {
                fallback = universe.objects.Where(candidate => candidate != owner
                        && candidate.map != null && !candidate.map.Disposed && Find.Maps.Contains(candidate.map)
                        && !IsUniverseHost(candidate.map) && !candidate.HasTag(SpaceObjectTag.Projectile)
                        && universe.Generation?.IsGenerating(candidate.map) != true
                        && (!UsesStructureRetirement(candidate) || HasMapSupport(candidate)))
                    .OrderByDescending(candidate => candidate.HasFaction(Faction.OfPlayerSilentFail))
                    .ThenBy(candidate => OrbitSphere.ArcCells(owner.pose.position, candidate.pose.position))
                    .ThenBy(candidate => candidate.objectId).FirstOrDefault();
                if (fallback != null)
                {
                    Vector3 center = Find.CameraDriver.CurrentViewRect.CenterVector3;
                    Vector3 point = SpaceTransform.MapPointToUniverse(owner, map, new Vector2(center.x, center.z));
                    universe.SetFocusedWithCamera(fallback,
                        SpaceTransform.UniverseToMapPoint(fallback, fallback.map, point), Find.CameraDriver.RootSize);
                }
                else Current.Game.CurrentMap = null;
            }

            // Cargo now belongs to independent SpaceObjects. Only the host teardown differs; eligibility,
            // frame-boundary review, loose-content handoff and object retirement stay on this one path.
            if (map.Parent is ShipPocketParent_DeltaV)
            {
                DestroyPocketMap(map);
                if (universe.ObjectById(owner.objectId) == owner) universe.UnregisterObject(owner);
            }
            else if (owner is PoiState { kind: PoiKind.NativeParent, nativeParent: MapParent parent } poi)
            {
                poi.map = null;
                DeinitMap(map, notifyPlayer: true);
                if (!parent.Destroyed) parent.Destroy();
                if (universe.ObjectById(owner.objectId) == owner) universe.UnregisterObject(owner);
            }
            else return false;
            if (wasFocused && fallback == null) Find.World.renderer.wantedMode = WorldRenderMode.Planet;
            return true;
        }
    }
}
