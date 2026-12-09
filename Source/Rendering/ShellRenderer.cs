using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 宇宙对象变换适配层；非聚焦船壳内容由 MapOverlayRenderer 收集，绘制后端统一使用 REF。
    /// </summary>
    public static class ShellRenderer
    {
        // 独立飞行的一体式单位在前景整组提交，其他对象壳在背景提交。
        // 两层各自持有相机事件与收尾语义；绘制目的地经 (层, 槽位) 显式传入。
        private static readonly ShellBackgroundLayer backgroundLayer = new ShellBackgroundLayer();
        private static readonly ShellForegroundLayer foregroundLayer = new ShellForegroundLayer();
        private static readonly ShellLayer[] allLayers = { backgroundLayer, foregroundLayer };

        internal sealed class FrameOrder
        {
            internal readonly List<SpaceObject> Objects = new List<SpaceObject>();
            internal Map Host { get; private set; }
            internal int BackgroundCount { get; private set; }
            internal bool Hulls { get; private set; }
            internal static int MainOrder(int index) => 3 * index + 1;
            internal static int HullOrder(int index) => MainOrder(index) + 1;
            internal static int RoofOrder(int index) => MainOrder(index) + 2;

            internal void Build(UniverseManager universe, SpaceObject frame, Map host)
            {
                Host = host;
                Hulls = universe.ShowShipHulls;
                OrderShellsById(universe, frame, Objects);
                int firstForeground = Objects.FindIndex(obj => obj.DrawsAboveHostMap);
                BackgroundCount = firstForeground < 0 ? Objects.Count : firstForeground;
            }

            internal void Clear()
            {
                Host = null;
                Hulls = false;
                Objects.Clear();
                BackgroundCount = 0;
            }
        }

        // Render 模块诊断：每秒最多 1 条整壳分层摘要（用户 2026-09-20 约束）。
        // 热路径纪律——先查 DeltaVLog.Enabled 再碰 StringBuilder；节流用
        // unscaledTime（暂停时也走表）；q= 由 MapOverlayRenderer.QuadsDrawnLastPass
        // 提供的本壳最近一次提交四边形数。
        private static float nextLayerLogTime;
        private static readonly System.Text.StringBuilder LayerLogBuf = new System.Text.StringBuilder(256);

        public static void DrawNonFocusedShells(UniverseManager universe)
        {
            var order = universe.ShellFrame;
            Map current = RimExodus.Maps.MapRuntime.Current?.Rendering.FrameHost;
            if (current != order.Host || current?.Disposed == true) current = null;
            SpaceObject frame = current == null ? null : universe.FrameOf(current);
            if (current == null || frame == null || !WorldRendererUtility.DrawingMap)
            {
                foreach (ShellLayer layer in allLayers) layer.BeginFrame();
                return;
            }
            foreach (ShellLayer layer in allLayers) layer.EnsureAttached(Find.Camera);
            foreach (ShellLayer layer in allLayers) layer.BeginFrame();
            bool logBeat = DeltaVLog.Enabled(DeltaVLogModule.Render) && Time.unscaledTime >= nextLayerLogTime;
            if (logBeat)
            {
                nextLayerLogTime = Time.unscaledTime + 1f;
                LayerLogBuf.Length = 0;
                LayerLogBuf.Append("frame=map#").Append(current.uniqueID).Append("/obj").Append(frame.objectId);
            }
            // 每层按 objectId 升序整组提交，避免透明材质排序拆散同一艘船。
            var objects = order.Objects;
            long gridStart = universe.Performance.Start();
            int motionSlots = SpaceCoordinateGrid.Emit(universe, frame, current, backgroundLayer, 0);
            universe.Performance.Record(PerformanceStage.Grid, gridStart);
            motionSlots = universe.Projectiles.EmitMotionVisuals(frame, current, backgroundLayer, motionSlots);
            long shellStart = universe.Performance.Start();
            bool backgroundDrawn = motionSlots > 0;
            int nextSlot = 0;
            for (int i = 0; i < objects.Count; i++)
            {
                SpaceObject obj = objects[i];
                bool foreground = i >= order.BackgroundCount;
                ShellLayer.Slot slot = foreground ? foregroundLayer.At(nextSlot)
                    : backgroundLayer.At(i + motionSlots, order.Hulls ? FrameOrder.HullOrder(i) : FrameOrder.MainOrder(i));
                bool drew = !order.Hulls && !foreground
                    ? DrawNativeMapExtras(universe, obj, frame, current, slot)
                    : DrawObjectShell(universe, obj, frame, current, slot, overlayOnly: !foreground);
                if (foreground && drew) nextSlot++;
                if (!foreground && drew) backgroundDrawn = true;
                if (logBeat) AppendLayerObj((foreground ? "f" : "b") + slot.index, obj, drew);
            }
            if (order.Hulls && frame is MapSpaceObject owner && !owner.DrawsAboveHostMap)
                backgroundDrawn |= DrawMapShell(frame, owner.map, Matrix4x4.identity, Quaternion.identity,
                    Find.CameraDriver.CurrentViewRect.ExpandedBy(4),
                    backgroundLayer.At(motionSlots + order.BackgroundCount, FrameOrder.HullOrder(order.BackgroundCount)),
                    includeThrusters: owner.RoofMap == current, overlayOnly: true);
            backgroundLayer.Finish(backgroundDrawn);
            universe.Performance.Record(PerformanceStage.Shells, shellStart);
            // 冷却烟、弹体、激光与瞄准标记接在最后一个前景单位之后。
            long foregroundStart = universe.Performance.Start();
            nextSlot = universe.Projectiles.EmitGunCoolingVisuals(frame, current, foregroundLayer, nextSlot);
            // 在飞弹体 + 激光线段（太空战架构 §4.4：弹体 def 图形投影，同管线）。
            nextSlot = universe.Projectiles.TryEmitProjectiles(frame, current, foregroundLayer, nextSlot);
            // 瞄准标记（§6.3）：解算与「画不画」都在瞄准会话 controller 内，无会话
            // 即零标记（ShellRenderer 只转发，不持瞄准状态）。
            nextSlot = universe.Controls.EmitAimMarkers(frame, current, foregroundLayer, nextSlot);
            foregroundLayer.Finish(nextSlot > 0);
            universe.Performance.Record(PerformanceStage.Foreground, foregroundStart);
            if (logBeat) DeltaVLog.Message(DeltaVLogModule.Render, LayerLogBuf.ToString());
        }

        private static int CompareById(SpaceObject a, SpaceObject b)
        {
            int layer = a.DrawsAboveHostMap.CompareTo(b.DrawsAboveHostMap);
            return layer != 0 ? layer : a.objectId.CompareTo(b.objectId);
        }

        /// <summary>
        /// 船壳绘制与拾取共用层序，层内 objectId 升序，拾取倒序遍历。
        /// 每容器一壳，任务状态不改变壳的层级。
        /// </summary>
        internal static void OrderShellsById(UniverseManager universe, SpaceObject frame, List<SpaceObject> results)
        {
            results.Clear();
            foreach (SpaceObject obj in universe.objects)
            {
                if (obj == frame || !obj.ParticipatesInOverlays) continue;
                results.Add(obj);
            }
            results.Sort(CompareById);
        }

        private static bool DrawObjectShell(UniverseManager universe, SpaceObject obj,
            SpaceObject frame, Map frameMap, ShellLayer.Slot target, bool overlayOnly = false)
        {
            // 每容器一壳：整图内容（含停靠船与残骸归属的格）统一绘制，allowedCells
            // 恒为 null（不再按船裁剪）。
            if (obj.Payload != null)
            {
                if (!obj.DrawPayload(frame, frameMap, foreground: false)) return false;
                target.layer.Emit(target);
                return true;
            }
            if (obj is MapSpaceObject { PersonnelPawn: Pawn pawn } && pawn.Spawned)
            {
                var pair = new SpaceTransform.PairTransform(obj.pose, frame.pose);
                if (!pair.Valid) return false;
                Vector3 point = SpaceTransform.FocusedDrawPosition(frame, frameMap, obj.pose, Vector2.zero, 0f);
                if (!Find.CameraDriver.CurrentViewRect.ExpandedBy(2).Contains(point.ToIntVec3())) return false;
                MapOverlayRenderer.BeginQuadBatch();
                ShellDrawCapture.Capture(() =>
                {
                    pawn.DynamicDrawPhaseAt(DrawPhase.EnsureInitialized, Vector3.zero);
                    pawn.DynamicDrawPhaseAt(DrawPhase.Draw, Vector3.zero);
                }, pair.Matrix(point), ShellSurfaceLayer.Exposed, 0f);
                if (TryGetMapDisplayTransform(frame, frameMap, obj, out Matrix4x4 personnelMatrix,
                    out Quaternion personnelRotation))
                    ThrusterEffects.CollectShellFlames(obj, obj.map, personnelMatrix, personnelRotation);
                target.layer.Emit(target, mapShell: true);
                return true;
            }
            if (!HasDrawableMap(universe, obj)) return false;
            Map map = obj.map;
            if (!TryGetMapDisplayTransform(frame, frameMap, obj, out Matrix4x4 matrix,
                out Quaternion rotation)) return false;
            CellRect localView = TransformRectInverse(matrix, Find.CameraDriver.CurrentViewRect).ExpandedBy(4);
            return DrawMapShell(obj, map, matrix, rotation, localView, target, overlayOnly: overlayOnly);
        }

        private static bool DrawMapShell(SpaceObject obj, Map map, Matrix4x4 matrix, Quaternion rotation,
            CellRect localView, ShellLayer.Slot target, bool includeThrusters = true, bool overlayOnly = false)
        {
            Vector2 localSun = ShellHullVisuals.LocalSun(obj.pose);
            bool drew = MapOverlayRenderer.CollectShellCommands(map, matrix, rotation, localView, null,
                localSun, overlayOnly);
            if (includeThrusters) drew |= ThrusterEffects.CollectShellFlames(obj, map, matrix, rotation);
            if (drew)
            {
                // 火焰与壳内容同表同层：renderQueue 3201 排在本壳地形之上，
                // 随本壳提交。油门只由分配器
                // 写（无人出力的残骸/POI 恒为零，天然无火焰）。
                target.layer.Emit(target, mapShell: true);
            }
            return drew;
        }

        /// <summary>
        /// 原样地图模式下，背景层另行补交载荷和推进器。
        /// </summary>
        private static bool DrawNativeMapExtras(UniverseManager universe, SpaceObject obj,
            SpaceObject frame, Map frameMap, ShellLayer.Slot target)
        {
            if (obj.Payload != null) return DrawObjectShell(universe, obj, frame, frameMap, target);
            if (!HasDrawableMap(universe, obj)
                || !TryGetMapDisplayTransform(frame, frameMap, obj, out Matrix4x4 matrix,
                    out Quaternion rotation)) return false;
            MapOverlayRenderer.BeginQuadBatch();
            if (!ThrusterEffects.CollectShellFlames(obj, obj.map, matrix, rotation)) return false;
            target.layer.Emit(target, mapShell: true);
            return true;
        }

        /// <summary>两种 REF 非聚焦显示策略共用的唯一对象显示变换。</summary>
        internal static bool TryGetMapDisplayTransform(SpaceObject frame, Map frameMap, SpaceObject obj,
            out Matrix4x4 matrix, out Quaternion rotation)
        {
            matrix = default;
            rotation = default;
            Map map = obj?.map;
            if (frame == null || frameMap == null || map == null || map.Disposed) return false;
            var pair = new SpaceTransform.PairTransform(obj.pose, frame.pose);
            if (!pair.Valid) return false;
            rotation = Quaternion.Euler(0f, -(float)System.Math.Atan2(pair.yx, pair.xx) * Mathf.Rad2Deg, 0f);
            Vector2 sourceOrigin = SpaceTransform.ShipLocalOrigin(map);
            Vector2 translation = pair.Apply(-sourceOrigin) + SpaceTransform.ShipLocalOrigin(frameMap);
            matrix = pair.Matrix(new Vector3(translation.x, 0f, translation.y));
            return true;
        }

        internal static bool HasDrawableMap(UniverseManager universe, SpaceObject obj)
            => obj?.map is Map map && !map.Disposed && universe.Generation?.IsGenerating(map) != true;

        /// <summary>分层摘要追加一壳：背景槽位、ID、标签、状态、
        /// 源图与提交四边形数；drew=false 时只记 SKIP（原因 = 图空/销毁/生成中，
        /// 可由状态字段推断）。</summary>
        private static void AppendLayerObj(string slot, SpaceObject obj, bool drew)
        {
            LayerLogBuf.Append(" | ").Append(slot)
                .Append(" obj").Append(obj.objectId);
            if (obj.label != null) LayerLogBuf.Append('(').Append(obj.label).Append(')');
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe?.Approach.FromMap(obj.map) == true)
                LayerLogBuf.Append(" docking");
            if (!drew)
            {
                LayerLogBuf.Append(" SKIP");
                return;
            }
            Map map = obj.map;
            if (map == null) return;
            LayerLogBuf.Append(" map#").Append(map.uniqueID)
                .Append('(').Append(map.Size.x).Append('x').Append(map.Size.z).Append(')')
                .Append(" q=").Append(MapOverlayRenderer.QuadsDrawnLastPass);
        }

        public static void ClearRuntimeCaches()
        {
            foreach (ShellLayer layer in allLayers) layer.Detach();
            MapOverlayRenderer.ClearRuntimeCaches();
        }

        /// <summary>显示帧矩阵的逆变换：把相机视野矩形换回源 Map 局部坐标（供裁剪）。</summary>
        internal static CellRect TransformRectInverse(Matrix4x4 matrix, CellRect rect)
        {
            return new RimExodus.Maps.MapTransform(matrix).LocalView(rect);
        }
    }
}
