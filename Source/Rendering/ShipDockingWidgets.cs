using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>硬对接/撞击侵入控件；由船体执行器提供标签与阻断原因。</summary>
    internal class HardDockingWidget : ShipControlWidget
    {
        protected readonly ShipBase ship;
        protected readonly UniverseManager universe;
        protected readonly IHardDockingExecutor executor;
        protected readonly SpaceObject frame;
        private bool active;
        private string blockReason;

        internal HardDockingWidget(ShipBase ship, ShipControlContext context)
        {
            this.ship = ship;
            universe = context.universe;
            executor = ship?.HardDockingExecutor;
            frame = universe?.FrameOf(ship?.Map);
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            if (executor == null || frame == null)
            {
                Height = 0f;
                return Height;
            }
            blockReason = universe.HardDocking.BlockReasonKey(ship, frame, playerInitiated: true);
            active = universe.HardDocking.IsActive(frame);
            Height = active ? 66f : 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            if (executor == null || frame == null) return;
            var start = new Rect(rect.x, rect.y, rect.width, 27f);
            if (DeltaVPanelStyle.Button(start, executor.StartLabelKey.Translate(),
                enabled: blockReason == null, font: GameFont.Small))
                universe.HardDocking.BeginTargeting(ship);
            TooltipHandler.TipRegion(start, (blockReason ?? executor.StartTipKey).Translate());
            if (!active) return;
            var cancel = new Rect(rect.x, rect.y + 33f, rect.width, 27f);
            if (DeltaVPanelStyle.Button(cancel, executor.CancelLabelKey.Translate(),
                font: GameFont.Small))
                CancelDocking(frame);
            TooltipHandler.TipRegion(cancel, executor.CancelTipKey.Translate());
        }

        protected virtual void CancelDocking(SpaceObject target)
        {
            universe.HardDocking.Cancel(target);
        }
    }

    /// <summary>人员登舰独有的取消语义：登舰流程先取消跳帮状态。</summary>
    internal sealed class PersonnelHardDockingWidget : HardDockingWidget
    {
        internal PersonnelHardDockingWidget(ShipBase ship, ShipControlContext context)
            : base(ship, context) { }

        protected override void CancelDocking(SpaceObject target)
        {
            if (ship is PawnSpaceflightShip mech && mech.holder.boarding != null)
                universe.Boarders.Cancel(mech.holder);
            else base.CancelDocking(target);
        }
    }
}
