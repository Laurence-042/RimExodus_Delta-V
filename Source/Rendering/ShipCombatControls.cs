using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>战斗区块根控件；默认组合由基架船提供，具体船型通过组合差异扩展。</summary>
    internal abstract class ShipCombatControls : ShipControlComposite
    {
        protected readonly ShipBase ship;
        protected readonly ShipControlContext context;
        private bool composed;

        protected ShipCombatControls(ShipBase ship, ShipControlContext context)
        {
            this.ship = ship;
            this.context = context;
        }

        internal override float Measure(float width, ShipControlContext measureContext)
        {
            if (!composed)
            {
                composed = true;
                Compose();
            }
            return base.Measure(width, measureContext);
        }

        protected abstract void Compose();
    }

    internal class FoundationShipCombatControls : ShipCombatControls
    {
        internal FoundationShipCombatControls(ShipBase ship, ShipControlContext context)
            : base(ship, context) { }

        protected override void Compose()
        {
            context.combatActions.Clear();
            if (ship?.IsValid == true) ship.CollectCombatPanelActions(context.combatActions);
            Add(new CombatHeaderWidget(context));
            Add(new WeaponControlWidget(ship, context, allowReassignGunners: true));
            Add(new FleetActionsWidget(context));
            Add(new AdvancedCombatWidget(ship, context));
        }
    }

    /// <summary>shuttle 在默认战斗组合上插入撞击侵入控件。</summary>
    internal class ShuttleShipCombatControls : FoundationShipCombatControls
    {
        internal ShuttleShipCombatControls(ShipBase ship, ShipControlContext context)
            : base(ship, context) { }

        protected override void Compose()
        {
            base.Compose();
            if (ship?.HardDockingExecutor != null)
                InsertAfter<WeaponControlWidget>(new HardDockingWidget(ship, context));
        }
    }

    /// <summary>人员：无炮手重派、无战斗命令，使用人员独有的登舰控件。</summary>
    internal sealed class PersonnelShipCombatControls : FoundationShipCombatControls
    {
        internal PersonnelShipCombatControls(ShipBase ship, ShipControlContext context)
            : base(ship, context) { }

        protected override void Compose()
        {
            base.Compose();
            Replace<WeaponControlWidget>(
                new WeaponControlWidget(ship, context, allowReassignGunners: false));
            if (ship?.HardDockingExecutor != null)
                InsertAfter<WeaponControlWidget>(new PersonnelHardDockingWidget(ship, context));
            AdvancedCombatWidget advanced = Find<AdvancedCombatWidget>();
            if (advanced == null) return;
            advanced.Remove<CombatOrdersWidget>();
            if (!advanced.HasBody) Remove<AdvancedCombatWidget>();
        }
    }

    internal sealed class EvaShipCombatControls : ShuttleShipCombatControls
    {
        internal EvaShipCombatControls(ShipBase ship, ShipControlContext context)
            : base(ship, context) { }

        protected override void Compose()
        {
            base.Compose();
            Replace<WeaponControlWidget>(
                new WeaponControlWidget(ship, context, allowReassignGunners: false));
        }
    }

    internal sealed class CombatHeaderWidget : ShipControlWidget
    {
        private readonly ShipControlContext context;

        internal CombatHeaderWidget(ShipControlContext context)
        {
            this.context = context;
        }

        internal override float Measure(float width, ShipControlContext measureContext)
        {
            Height = 29f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            Widgets.DrawLineHorizontal(rect.x, rect.y + 1f, rect.width);
            DeltaVPanelStyle.DrawSurface(new Rect(rect.x, rect.y + 3f, rect.width, 24f));
            var title = new Rect(rect.x + 2f, rect.y + 4f, rect.width * .5f, 22f);
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(title, "DeltaV_PanelCombat".Translate());
            if (context.HasWeapons)
            {
                bool armed = context.Armed;
                string armedState = armed
                    ? "DeltaV_PanelWeaponsArmedState".Translate()
                    : "DeltaV_PanelWeaponsDisarmedState".Translate();
                var state = new Rect(rect.x + rect.width * .5f, rect.y + 4f,
                    rect.width * .5f - 2f, 22f);
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = armed ? DeltaVPanelStyle.AccentBorder : DeltaVPanelStyle.Muted;
                Widgets.Label(state, armedState);
                GUI.color = Color.white;
            }
            Text.Anchor = TextAnchor.UpperLeft;
        }
    }

    internal sealed class FleetActionsWidget : ShipControlComposite
    {
        internal FleetActionsWidget(ShipControlContext context)
        {
            List<PilotPanelAction> actions = context.fleetActions;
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

    internal sealed class AdvancedCombatWidget : ShipControlWidget
    {
        private readonly FoldoutHeaderWidget header;
        private readonly ShipControlComposite body = new ShipControlComposite();

        internal AdvancedCombatWidget(ShipBase ship, ShipControlContext context)
        {
            var actions = new List<ShipControlWidget>();
            foreach (PilotPanelAction action in context.combatActions)
                actions.Add(new ActionRowWidget(action));
            if (CanShowOrders(ship, context))
                actions.Add(new CombatOrdersWidget(ship, context));
            if (actions.Count == 0) return;
            header = new FoldoutHeaderWidget("DeltaV_PanelAdvancedCombatOptions",
                context.advancedCombatExpanded, context.toggleAdvancedCombat);
            foreach (ShipControlWidget action in actions) body.Add(action);
        }

        internal bool HasBody => body.Children.Count > 0;
        internal bool Remove<T>() where T : ShipControlWidget => body.Remove<T>();
        internal T Find<T>() where T : ShipControlWidget => body.Find<T>();

        private static bool CanShowOrders(ShipBase ship, ShipControlContext context)
        {
            UniverseManager universe = context.universe;
            return ship?.IsValid == true && universe?.Pilot.CanPlayerControl(ship) == true
                && universe.Controls.ExistingFor(ship) != null;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            if (header == null)
            {
                Height = 0f;
                return Height;
            }
            float total = header.Measure(width, context);
            if (context.advancedCombatExpanded) total += body.Measure(width, context);
            Height = total;
            return total;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            if (header == null) return;
            header.Draw(new Rect(rect.x, rect.y, rect.width, header.Height), context);
            if (context.advancedCombatExpanded)
                body.Draw(new Rect(rect.x, rect.y + header.Height, rect.width, body.Height), context);
        }
    }

    internal sealed class CombatOrdersWidget : ActionRowWidget
    {
        internal CombatOrdersWidget(ShipBase ship, ShipControlContext context)
            : base(new PilotPanelAction("DeltaV_CombatOrders".Translate(),
                () => Find.WindowStack.Add(new Dialog_CombatOrders(ship, context.universe)),
                "DeltaV_CombatOrdersHelp".Translate()))
        {
        }
    }
}
