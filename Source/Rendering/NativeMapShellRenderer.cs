using System.Collections.Generic;
using RimExodus.Maps;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// REF 原样地图帧入口。当前宿主始终以 identity 计划加入本帧，使 REF 冻结切焦前的
    /// 原样 Map／物理相机契约；显示开关只决定是否再提交非聚焦源 Map。
    /// </summary>
    internal static class NativeMapShellRenderer
    {
        private const string ProviderOwner = SharedMapBackend.Owner + ".NativeMapShells";

        internal static void Configure()
        {
            MapRuntime.Current.Rendering.SetProvider(ProviderOwner, CollectViews);
        }

        internal static void NotifyModeChanged()
        {
            // 两种显示策略都仍使用 REF；这里只释放各路径的可重建渲染资源。
            MapRuntime.Current?.Rendering.Clear();
            ShellRenderer.ClearRuntimeCaches();
        }

        private static void CollectViews(Map host, List<MapRenderPlan> output)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe == null || host == null
                || !WorldRendererUtility.DrawingMap || LongEventHandler.ShouldWaitForEvent) return;
            SpaceObject frame = universe.FrameOf(host);
            if (frame == null || Find.CameraDriver == null) return;

            CellRect displayView = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
            output.Add(new MapRenderPlan(host, Matrix4x4.identity, displayView));
            if (!universe.UseNativeMapShellRendering) return;

            foreach (SpaceObject obj in universe.objects)
            {
                // Personnel uses its dedicated universe draw even in original-map mode; do not
                // also submit the one-cell carrier Map and draw the pawn twice.
                if (obj == frame || !obj.ParticipatesInOverlays || obj.Payload != null
                    || obj.HasTag(SpaceObjectTag.Personnel)
                    || !ShellRenderer.HasDrawableMap(universe, obj)
                    || !ShellRenderer.TryGetMapDisplayTransform(frame, host, obj,
                        out Matrix4x4 matrix, out _)) continue;

                CellRect localView = ShellRenderer.TransformRectInverse(matrix, displayView).ExpandedBy(4);
                if (!localView.Overlaps(CellRect.WholeMap(obj.map))) continue;
                output.Add(new MapRenderPlan(obj.map, matrix, displayView));
            }
        }
    }
}
