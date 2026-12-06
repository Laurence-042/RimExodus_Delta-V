using System.Collections.Generic;
using RimExodus.Maps;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// REF 原样地图帧入口。当前宿主始终以 identity 计划加入本帧，使 REF 冻结切焦前的
    /// 原样 Map／物理相机契约。主图始终绘制，舰顶内容叠在本舰壳面之上。
    /// </summary>
    internal static class NativeMapShellRenderer
    {
        private const string ProviderOwner = SharedMapBackend.Owner + ".NativeMapShells";

        internal static void Configure()
        {
            MapRuntime.Current.Rendering.SetProvider(ProviderOwner, CollectViews);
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
            var order = universe.ShellFrame;
            order.Build(universe, frame, host);
            if (frame is MapSpaceObject && !frame.DrawsAboveHostMap)
                AddShipViews(order, frame, order.BackgroundCount, Matrix4x4.identity, displayView, output);
            else
                output.Add(new MapRenderPlan(host, Matrix4x4.identity, displayView));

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
                AddShipViews(order, obj, i, matrix, displayView, output);
            }
        }
        internal static void AddShipViews(ShellRenderer.FrameOrder order, SpaceObject ship, int index,
            Matrix4x4 matrix, CellRect displayView, List<MapRenderPlan> output)
        {
            Map main = ship.map;
            // The ordinary host can keep engine ordering when nothing is drawn over it.
            int mainOrder = main == order.Host && !order.Hulls ? 0 : ShellRenderer.FrameOrder.MainOrder(index);
            output.Add(new MapRenderPlan(main, matrix, displayView,
                new MapRenderOptions { BackgroundOrder = mainOrder }));
            if (ship is MapSpaceObject { RoofMap: Map roof } && !roof.Disposed && (order.Hulls || roof == order.Host))
                output.Add(new MapRenderPlan(roof, matrix, displayView, new MapRenderOptions
                {
                    BackgroundOrder = roof == order.Host ? 0 : ShellRenderer.FrameOrder.RoofOrder(index)
                }));
        }
    }
}
