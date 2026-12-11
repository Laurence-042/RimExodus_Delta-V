using System;
using RimExodus.Maps;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Owns the boundary for map topology and focus changes. The camera snapshot belongs to the
    /// transaction, not to the business operation which happened to trigger it. Display layer and
    /// hull view are decided here and nowhere else: every caller reports an intent (focus a unit,
    /// arrive on a layer, player layer request, external map switch, roof content, layer release).
    /// </summary>
    internal sealed class MapTransitionCoordinator
    {
        internal sealed class ExternalSwitchState
        {
            internal CameraSnapshot camera;
            internal Map source;
        }

        private readonly UniverseManager universe;
        private bool active;
        private bool explicitCameraTarget;
        private int cameraHandoffSuppression;

        internal bool IsActive => active;

        internal MapTransitionCoordinator(UniverseManager universe)
        {
            this.universe = universe ?? throw new ArgumentNullException(nameof(universe));
        }

        internal void Queue(Action action)
        {
            if (action == null) return;
            Game game = Current.Game;
            MapRuntime runtime = MapRuntime.Current
                ?? throw new InvalidOperationException("REF map runtime is unavailable.");
            runtime.FrameTransitions.Queue(() =>
            {
                if (Current.Game == game && game?.GetComponent<UniverseManager>() == universe)
                    Execute(action);
            });
        }

        internal void RequireActive(string operation)
        {
            if (!active)
                throw new InvalidOperationException(operation + " must run inside a map transition.");
        }

        // ---- 意图入口：全部汇入 ApplyView ----

        /// <summary>显示指定层；hull 是该层对应的船壳视图。非事务调用延后到帧边界。</summary>
        internal void ShowLayer(Map map, bool hull, bool immediate = false)
        {
            Map requestedFrom = Find.CurrentMap;
            void Switch()
            {
                if (!immediate && Find.CurrentMap != requestedFrom) return;
                ApplyView(map, hull);
            }
            if (immediate || active) Switch();
            else Queue(Switch);
        }

        /// <summary>玩家显式选择船壳层或舱内主图；舰顶层在帧边界按当时状态解析。</summary>
        internal void ShowLayer(MapSpaceObject owner, bool hull)
        {
            if (owner?.map == null) return;
            Map requestedFrom = Find.CurrentMap;
            void Switch()
            {
                if (Find.CurrentMap != requestedFrom) return;
                ApplyView(hull ? HullLayer(owner) ?? owner.map : owner.map, hull);
            }
            if (active) Switch();
            else Queue(Switch);
        }

        /// <summary>维护舱口换层后跟随人员新层；只在玩家正看着同一艘船时生效。</summary>
        internal void FocusCrossedLayer(Pawn pawn)
        {
            if (pawn?.Faction != Faction.OfPlayerSilentFail || pawn.Map == null) return;
            if (universe.SpaceObjectOnMap(pawn.Map) is not MapSpaceObject owner
                || !universe.Displays(Find.CurrentMap, owner.map)) return;
            ShowLayer(pawn.Map, HullFor(pawn.Map));
        }

        internal void RequestFocus(SpaceObject target)
        {
            if (target?.InteriorMap == null)
            {
                Log.Error($"[DeltaV] SetFocused: object #{target?.objectId} has no live map.");
                return;
            }
            if (active || universe.IsResettingScene)
            {
                FocusNow(target);
                return;
            }
            int id = target.objectId;
            int version = target.RepresentationVersion;
            Queue(() =>
            {
                SpaceObject current = universe.ObjectById(id);
                if (current?.RepresentationVersion == version && current.InteriorMap != null)
                    FocusNow(current);
            });
        }

        internal void RequestExplicitFocus(SpaceObject target, Vector2 mapPoint, float rootSize)
        {
            if (target?.InteriorMap == null) return;
            if (active || universe.IsResettingScene)
            {
                FocusWithCameraNow(target, mapPoint, rootSize);
                return;
            }
            int id = target.objectId;
            int version = target.RepresentationVersion;
            Queue(() =>
            {
                SpaceObject current = universe.ObjectById(id);
                if (current?.RepresentationVersion == version && current.InteriorMap != null)
                    FocusWithCameraNow(current, mapPoint, rootSize);
            });
        }

        internal IDisposable SuppressCameraHandoff()
        {
            cameraHandoffSuppression++;
            return new SuppressionScope(this);
        }

        internal ExternalSwitchState BeginExternalSwitch(Map source, Map destination)
        {
            if (active || cameraHandoffSuppression > 0 || source == null || source == destination)
                return null;
            CameraSnapshot camera = Capture(source);
            return camera.valid ? new ExternalSwitchState { camera = camera, source = source } : null;
        }

        internal void CompleteExternalSwitch(ExternalSwitchState state, Map destination)
        {
            // 外部切图（第三方殖民者栏、分组帧、警报、任务）按目标层决定模式：舰顶层与舱外
            // 单位看船壳，船内主图看舱内。点击渲染外壳与星图聚焦走内部 SetFocused，不受影响。
            if (state != null && destination != null && destination != state.source)
                ApplyView(destination, HullFor(destination));
            if (state == null || destination == null || destination == state.source) return;
            Restore(state.camera, destination);
        }

        // ---- 唯一规则与唯一写入点 ----

        private void Execute(Action action)
        {
            if (active)
                throw new InvalidOperationException("Nested map transitions must be queued for the next boundary.");

            Map source = CurrentMapIfValid();
            CameraSnapshot camera = Capture(source);
            active = true;
            explicitCameraTarget = false;
            try
            {
                action();
            }
            finally
            {
                try
                {
                    Map destination = CurrentMapIfValid();
                    if (!explicitCameraTarget && destination != null && destination != source)
                        Restore(camera, destination);
                }
                finally
                {
                    explicitCameraTarget = false;
                    active = false;
                }
            }
        }

        private void FocusNow(SpaceObject target)
        {
            Map interior = target?.InteriorMap;
            if (interior == null) return;
            // 舱外人员与独立小艇只看得到外壳；它们没有可看的舱内层。
            if (target.DrawsAboveHostMap) { ApplyView(interior, true); return; }
            // 普通船沿用玩家当前视图：开启船壳且已有舰顶时取舰顶层，没有舰顶就在主图叠加船壳。
            if (target is MapSpaceObject owner && universe.ShowShipHulls)
            {
                ApplyView(HullLayer(owner) ?? interior, true);
                return;
            }
            ApplyView(interior, false);
        }

        /// <summary>
        /// 某图的显示层：容器内非主图层与舱外单位图属于船壳层，主图属于舱内。
        /// 不写死“舰顶”，新增非主图层时人员聚焦无需改动。
        /// </summary>
        internal bool HullFor(Map map) => universe.SpaceObjectOnMap(map) is MapSpaceObject owner
            && (owner.DrawsAboveHostMap || owner.ContainsLayer(map) && map != owner.map);

        /// <summary>当前唯一的船壳层。将来支持多个非主图层时只改这里。</summary>
        private static Map HullLayer(MapSpaceObject owner) => owner.RoofMap;

        /// <summary>显示层与船壳视图的唯一写入点。</summary>
        internal void ApplyView(Map map, bool hull)
        {
            if (map == null || map.Disposed || Current.Game == null) return;
            bool wasHull = universe.ShowShipHulls;
            if (Current.Game.CurrentMap != map) Current.Game.CurrentMap = map;
            if (Current.Game.CurrentMap != map) return;
            universe.SetHullView(hull);
            // 在主图叠加船壳时，原版选择/设计器不能再作用于被遮住的舱内。
            if (hull && !wasHull && universe.ShowingHullOnInterior(map))
            {
                Find.Selector?.ClearSelection();
                Find.DesignatorManager?.Deselect();
            }
            if (Find.World.renderer != null)
                Find.World.renderer.wantedMode = RimWorld.Planet.WorldRenderMode.None;
        }

        private static Map CurrentMapIfValid()
        {
            Game game = Current.Game;
            int index = game?.currentMapIndex ?? -1;
            return index >= 0 && index < game.Maps.Count ? game.Maps[index] : null;
        }

        private void FocusWithCameraNow(SpaceObject target, Vector2 mapPoint, float rootSize)
        {
            if (active) explicitCameraTarget = true;
            FocusNow(target);
            ApplyCamera(mapPoint, rootSize);
        }

        private CameraSnapshot Capture(Map map)
        {
            SpaceObject frame = universe.FrameOf(map);
            CameraDriver driver = Find.CameraDriver;
            if (map == null || frame == null || driver == null) return default;
            Vector3 root = MapRuntime.Current?.Rendering.CameraPosition ?? driver.MapPosition.ToVector3();
            return new CameraSnapshot
            {
                valid = true,
                sourcePose = frame.pose,
                localPoint = SpaceTransform.MapToShipLocal(map, new Vector2(root.x, root.z)),
                rootSize = driver.RootSize
            };
        }

        private void Restore(CameraSnapshot camera, Map destination)
        {
            if (!camera.valid || destination == null || destination.Disposed) return;
            SpaceObject frame = universe.FrameOf(destination);
            if (frame == null) return;
            if (new SpaceTransform.PairTransform(frame.pose, camera.sourcePose).TryInverse(camera.localPoint, out var local))
                ApplyCamera(SpaceTransform.ShipLocalToMap(destination, local), camera.rootSize);
        }

        private static void ApplyCamera(Vector2 mapPoint, float rootSize)
        {
            CameraDriver driver = Find.CameraDriver;
            if (driver == null) return;
            if (driver.config != null) rootSize = Mathf.Min(rootSize, driver.config.sizeRange.max);
            driver.SetRootPosAndSize(new Vector3(mapPoint.x, 0f, mapPoint.y), rootSize);
        }

        internal struct CameraSnapshot
        {
            internal bool valid;
            internal SpacePose sourcePose;
            internal Vector2 localPoint;
            internal float rootSize;
        }

        private sealed class SuppressionScope : IDisposable
        {
            private MapTransitionCoordinator owner;

            internal SuppressionScope(MapTransitionCoordinator owner) => this.owner = owner;

            public void Dispose()
            {
                if (owner == null) return;
                owner.cameraHandoffSuppression--;
                owner = null;
            }
        }
    }
}
