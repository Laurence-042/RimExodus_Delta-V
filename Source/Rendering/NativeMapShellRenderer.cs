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
            Current.Game?.GetComponent<UniverseManager>()?.ShellFrame.Clear();
            MapRuntime.Current?.Rendering.Clear();
            ShellRenderer.ClearRuntimeCaches();
        }

        private static void CollectViews(Map host, List<MapRenderPlan> output)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            universe?.ShellFrame.Clear();
            if (universe == null || host == null
                || !WorldRendererUtility.DrawingMap || LongEventHandler.ShouldWaitForEvent) return;
            SpaceObject frame = universe.FrameOf(host);
            if (frame == null || Find.CameraDriver == null) return;

            CellRect displayView = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
            output.Add(new MapRenderPlan(host, Matrix4x4.identity, displayView));
            var order = universe.ShellFrame;
            order.Build(universe, frame, host);
            if (!order.Native) return;

            for (int i = 0; i < order.BackgroundCount; i++)
            {
                // 独立飞行的一体式单位整壳走前景，宿主计划只绘制一次机体。
                SpaceObject obj = order.Objects[i];
                if (obj.Payload != null
                    || !ShellRenderer.HasDrawableMap(universe, obj)
                    || !ShellRenderer.TryGetMapDisplayTransform(frame, host, obj,
                        out Matrix4x4 matrix, out _)) continue;

                CellRect localView = ShellRenderer.TransformRectInverse(matrix, displayView).ExpandedBy(4);
                if (!localView.Overlaps(CellRect.WholeMap(obj.map))) continue;
                output.Add(new MapRenderPlan(obj.map, matrix, displayView,
                    new MapRenderOptions { BackgroundOrder = i + 1 }));
            }
        }
    }
}
