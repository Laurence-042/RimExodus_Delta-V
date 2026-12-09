using System;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Owns the boundary for map topology and focus changes. The camera snapshot belongs to the
    /// transaction, not to the business operation which happened to trigger it.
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

        internal void RequestLayer(MapSpaceObject owner, bool roof)
        {
            if (owner?.map == null) return;
            int version = owner.RepresentationVersion;
            Map requestedFrom = Find.CurrentMap;
            bool deferred = !active;
            void Switch()
            {
                if (universe.ObjectById(owner.objectId) != owner || owner.RepresentationVersion != version
                    || deferred && Find.CurrentMap != requestedFrom) return;
                Map layer = roof ? owner.RoofMap ?? owner.map : owner.map;
                if (layer == null || layer.Disposed) return;
                if (Current.Game.CurrentMap != layer) Current.Game.CurrentMap = layer;
                else if (roof && !universe.ShowShipHulls && owner.map == layer)
                {
                    Find.Selector?.ClearSelection();
                    Find.DesignatorManager?.Deselect();
                }
                if (Current.Game.CurrentMap != layer) return;
                universe.SetHullView(roof);
                Find.World.renderer.wantedMode = RimWorld.Planet.WorldRenderMode.None;
            }
            if (active) Switch();
            else Queue(Switch);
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
            if (state != null && destination != state.source && universe.SpaceObjectOnMap(destination) is MapSpaceObject owner
                && !owner.DrawsAboveHostMap)
                universe.SetHullView(owner.RoofMap == destination);
            if (state == null || destination == null || destination == state.source) return;
            Restore(state.camera, destination);
        }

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
            Map map = universe.ShowShipHulls && target is MapSpaceObject owner && !owner.DrawsAboveHostMap
                ? owner.RoofMap ?? owner.map : target?.InteriorMap;
            if (map == null || Current.Game == null) return;
            Current.Game.CurrentMap = map;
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
