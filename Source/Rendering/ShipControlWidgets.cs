using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>侧栏操控区的最小控件：叶子与容器共用同一接口。</summary>
    internal abstract class ShipControlWidget
    {
        internal float Height { get; set; }
        internal abstract float Measure(float width, ShipControlContext context);
        internal abstract void Draw(Rect rect, ShipControlContext context);
    }

    /// <summary>按顺序组合子控件的容器；具体差异通过增删替换子控件表达。</summary>
    internal class ShipControlComposite : ShipControlWidget
    {
        private readonly List<ShipControlWidget> children = new List<ShipControlWidget>();
        internal IReadOnlyList<ShipControlWidget> Children => children;

        internal void Add(ShipControlWidget child)
        {
            if (child != null) children.Add(child);
        }

        internal bool InsertAfter<T>(ShipControlWidget child) where T : ShipControlWidget
        {
            if (child == null) return false;
            for (int i = 0; i < children.Count; i++)
                if (children[i] is T)
                {
                    children.Insert(i + 1, child);
                    return true;
                }
            children.Add(child);
            return false;
        }

        internal bool Replace<T>(ShipControlWidget replacement) where T : ShipControlWidget
        {
            for (int i = 0; i < children.Count; i++)
                if (children[i] is T)
                {
                    if (replacement == null) children.RemoveAt(i);
                    else children[i] = replacement;
                    return true;
                }
            return false;
        }

        internal bool Remove<T>() where T : ShipControlWidget
        {
            bool removed = false;
            for (int i = children.Count - 1; i >= 0; i--)
                if (children[i] is T)
                {
                    children.RemoveAt(i);
                    removed = true;
                }
            return removed;
        }

        internal T Find<T>() where T : ShipControlWidget
        {
            foreach (ShipControlWidget child in children)
                if (child is T match) return match;
            return null;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            float total = 0f;
            foreach (ShipControlWidget child in children)
                total += child.Measure(width, context);
            Height = total;
            return total;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            float y = rect.y;
            foreach (ShipControlWidget child in children)
            {
                if (child.Height <= 0f) continue;
                child.Draw(new Rect(rect.x, y, rect.width, child.Height), context);
                y += child.Height;
            }
        }
    }

    /// <summary>操控区根控件；由 ShipBase 的具体实现选择组合类型。</summary>
    internal abstract class ShipControlPanel : ShipControlComposite, IShipControlPanel
    {
        protected readonly ShipBase ship;
        private bool composed;

        protected ShipControlPanel(ShipBase ship)
        {
            this.ship = ship;
        }

        float IShipControlPanel.Measure(float width, ShipControlContext context)
        {
            if (!composed)
            {
                composed = true;
                Compose(context);
            }
            return base.Measure(width, context);
        }

        void IShipControlPanel.Draw(Rect rect, ShipControlContext context) => base.Draw(rect, context);

        protected abstract void Compose(ShipControlContext context);
    }

    internal class FoundationShipControlPanel : ShipControlPanel
    {
        internal FoundationShipControlPanel(ShipBase ship) : base(ship) { }

        protected override void Compose(ShipControlContext context)
        {
            Add(new PilotActionsWidget(context));
            Add(new AdvancedFlightWidget(ship, context));
            if (context.combatBlock) Add(CreateCombatControls(context));
        }

        internal virtual ShipCombatControls CreateCombatControls(ShipControlContext context) =>
            new FoundationShipCombatControls(ship, context);
    }

    internal class ShuttleShipControlPanel : FoundationShipControlPanel
    {
        internal ShuttleShipControlPanel(ShipBase ship) : base(ship) { }

        internal override ShipCombatControls CreateCombatControls(ShipControlContext context) =>
            new ShuttleShipCombatControls(ship, context);
    }

    internal sealed class PersonnelShipControlPanel : FoundationShipControlPanel
    {
        internal PersonnelShipControlPanel(ShipBase ship) : base(ship) { }

        internal override ShipCombatControls CreateCombatControls(ShipControlContext context) =>
            new PersonnelShipCombatControls(ship, context);
    }

    internal sealed class EvaShipControlPanel : ShuttleShipControlPanel
    {
        internal EvaShipControlPanel(ShipBase ship) : base(ship) { }

        internal override ShipCombatControls CreateCombatControls(ShipControlContext context) =>
            new EvaShipCombatControls(ship, context);
    }

    internal sealed class PilotActionsWidget : ShipControlComposite
    {
        internal PilotActionsWidget(ShipControlContext context)
        {
            List<PilotPanelAction> actions = context.pilotActions;
            if (actions.Count == 0) return;
            if (actions.Count == 1)
            {
                Add(new ActionRowWidget(actions[0]));
                return;
            }
            Add(new ActionPairWidget(actions[0], actions[1]));
            for (int i = 2; i < actions.Count; i++) Add(new ActionRowWidget(actions[i]));
        }
    }

    /// <summary>一行普通操作按钮；组合容器与具体动作行共用同一控件契约。</summary>
    internal class ActionRowWidget : ShipControlWidget
    {
        protected readonly PilotPanelAction action;

        internal ActionRowWidget(PilotPanelAction action)
        {
            this.action = action;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            DrawAction(new Rect(rect.x, rect.y, rect.width, 27f), action);
        }

        internal static void DrawAction(Rect button, PilotPanelAction action)
        {
            if (DeltaVPanelStyle.Button(button, action.Label,
                action.Danger ? DeltaVButtonTone.Danger : DeltaVButtonTone.Neutral,
                selected: action.Selected, enabled: action.Enabled, font: GameFont.Small))
                action.Execute?.Invoke();
            if (!action.Tooltip.NullOrEmpty()) TooltipHandler.TipRegion(button, action.Tooltip);
        }
    }

    internal sealed class ActionPairWidget : ShipControlWidget
    {
        private readonly PilotPanelAction first;
        private readonly PilotPanelAction second;

        internal ActionPairWidget(PilotPanelAction first, PilotPanelAction second)
        {
            this.first = first;
            this.second = second;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            float half = (rect.width - 4f) * .5f;
            ActionRowWidget.DrawAction(new Rect(rect.x, rect.y, half, 27f), first);
            ActionRowWidget.DrawAction(new Rect(rect.x + half + 4f, rect.y, half, 27f), second);
        }
    }

    internal sealed class FoldoutHeaderWidget : ShipControlWidget
    {
        private readonly string labelKey;
        private readonly bool expanded;
        private readonly Action toggle;

        internal FoldoutHeaderWidget(string labelKey, bool expanded, Action toggle)
        {
            this.labelKey = labelKey;
            this.expanded = expanded;
            this.toggle = toggle;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 29f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            var header = new Rect(rect.x, rect.y + 2f, rect.width, 25f);
            if (DeltaVPanelStyle.Button(header,
                (expanded ? "▼ " : "▶ ") + labelKey.Translate(), DeltaVButtonTone.Quiet))
                toggle?.Invoke();
        }
    }

    internal sealed class AdvancedFlightWidget : ShipControlWidget
    {
        private readonly FoldoutHeaderWidget header;
        private readonly ShipControlComposite body = new ShipControlComposite();

        internal AdvancedFlightWidget(ShipBase ship, ShipControlContext context)
        {
            bool hasHeading = context.headingActions.Count > 0;
            if (context.advancedFlightActions.Count == 0 && !hasHeading) return;
            header = new FoldoutHeaderWidget("DeltaV_PanelAdvancedFlightOptions",
                context.advancedFlightExpanded, context.toggleAdvancedFlight);
            foreach (PilotPanelAction action in context.advancedFlightActions)
                body.Add(new ActionRowWidget(action));
            if (hasHeading) body.Add(new HeadingCompassWidget(ship, context));
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            if (header == null)
            {
                Height = 0f;
                return Height;
            }
            float total = header.Measure(width, context);
            if (context.advancedFlightExpanded) total += body.Measure(width, context);
            Height = total;
            return total;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            if (header == null) return;
            header.Draw(new Rect(rect.x, rect.y, rect.width, header.Height), context);
            if (context.advancedFlightExpanded)
                body.Draw(new Rect(rect.x, rect.y + header.Height, rect.width, body.Height), context);
        }
    }

    internal sealed class HeadingCompassWidget : ShipControlWidget
    {
        private readonly ShipBase ship;
        private readonly List<HeadingPanelAction> actions;

        internal HeadingCompassWidget(ShipBase ship, ShipControlContext context)
        {
            this.ship = ship;
            actions = context.headingActions;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 20f + 26f * 3f + 6f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            Text.Font = GameFont.Tiny;
            Widgets.Label(new Rect(rect.x, rect.y, rect.width, 20f),
                "DeltaV_PanelHeadingCaption".Translate());
            float y = rect.y + 20f;
            const float dirBtnW = 64f;
            const float dirBtnH = 26f;
            float centerX = rect.x + (rect.width - dirBtnW) * 0.5f;
            Rot4 currentFacing = ship?.Anchor?.Rotation ?? Rot4.North;

            void DirButton(Rot4 facing, Rect button)
            {
                if (!DeltaVPanelStyle.Button(button, ShipStatusPanel.CompassLabel(facing),
                    selected: facing == currentFacing))
                    return;
                HeadingPanelAction action = actions.Find(candidate => candidate.Facing == facing);
                action.Execute?.Invoke();
            }

            DirButton(Rot4.North, new Rect(centerX, y, dirBtnW, dirBtnH));
            DirButton(Rot4.West, new Rect(rect.x + 4f, y + dirBtnH, dirBtnW, dirBtnH));
            DirButton(Rot4.East, new Rect(rect.xMax - dirBtnW - 4f, y + dirBtnH, dirBtnW, dirBtnH));
            DirButton(Rot4.South, new Rect(centerX, y + dirBtnH * 2f, dirBtnW, dirBtnH));
            TooltipHandler.TipRegion(new Rect(rect.x, y, rect.width, dirBtnH * 3f),
                "DeltaV_PanelHeadingTip".Translate());
        }
    }
}
