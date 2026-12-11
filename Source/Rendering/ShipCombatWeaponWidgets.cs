using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>战斗大控件：武装状态、火控模式与武器组按需组合。</summary>
    internal sealed class WeaponControlWidget : ShipControlComposite
    {
        internal readonly bool AllowReassignGunners;

        internal WeaponControlWidget(ShipBase ship, ShipControlContext context,
            bool allowReassignGunners)
        {
            AllowReassignGunners = allowReassignGunners;
            if (!context.HasWeapons) return;
            if (!context.Armed)
            {
                Add(new ArmButtonWidget(ship, context.universe));
                return;
            }
            Add(new ArmamentRowWidget(ship, context.universe, allowReassignGunners));
            Add(new FireControlModeWidget(ship, context.universe));
            Add(new WeaponGroupWidget(ship, context.universe));
        }
    }

    internal sealed class ArmButtonWidget : ShipControlWidget
    {
        private readonly ShipBase ship;
        private readonly UniverseManager universe;

        internal ArmButtonWidget(ShipBase ship, UniverseManager universe)
        {
            this.ship = ship;
            this.universe = universe;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            var button = new Rect(rect.x, rect.y, rect.width, 27f);
            if (DeltaVPanelStyle.Button(button, "DeltaV_PanelWeaponsArm".Translate(),
                DeltaVButtonTone.Primary, font: GameFont.Small))
                universe.Controls.ArmWeapons(ship);
            TooltipHandler.TipRegion(button, "DeltaV_PanelWeaponsArmTip".Translate());
        }
    }

    internal sealed class ArmamentRowWidget : ShipControlWidget
    {
        private readonly ShipBase ship;
        private readonly UniverseManager universe;
        private readonly bool allowReassign;

        internal ArmamentRowWidget(ShipBase ship, UniverseManager universe, bool allowReassign)
        {
            this.ship = ship;
            this.universe = universe;
            this.allowReassign = allowReassign;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            var row = new Rect(rect.x, rect.y, rect.width, 27f);
            if (!allowReassign)
            {
                if (DeltaVPanelStyle.Button(row, "DeltaV_PanelWeaponsDisarm".Translate(),
                    DeltaVButtonTone.Danger, font: GameFont.Small))
                    universe.Controls.DisarmWeapons(ship);
                TooltipHandler.TipRegion(row, "DeltaV_PanelWeaponsDisarmTip".Translate());
                return;
            }
            float half = (row.width - 4f) * .5f;
            var reassign = new Rect(row.x, row.y, half, row.height);
            if (DeltaVPanelStyle.Button(reassign, "DeltaV_PanelGunnersReassign".Translate(),
                enabled: ship.HasGunnerStations, font: GameFont.Small))
                universe.Controls.ReassignGunners(ship);
            TooltipHandler.TipRegion(reassign, "DeltaV_PanelGunnersReassignTip".Translate());
            var disarm = new Rect(row.x + half + 4f, row.y, half, row.height);
            if (DeltaVPanelStyle.Button(disarm, "DeltaV_PanelWeaponsDisarm".Translate(),
                DeltaVButtonTone.Danger, font: GameFont.Small))
                universe.Controls.DisarmWeapons(ship);
            TooltipHandler.TipRegion(disarm, "DeltaV_PanelWeaponsDisarmTip".Translate());
        }
    }

    internal sealed class FireControlModeWidget : ShipControlWidget
    {
        private static readonly ShipFireControlMode[] Modes =
        {
            ShipFireControlMode.Automatic,
            ShipFireControlMode.Manual,
            ShipFireControlMode.Disabled
        };
        private static readonly ShipManualFireMode[] ManualModes =
        {
            ShipManualFireMode.Standard,
            ShipManualFireMode.PrecisionStrike
        };

        private readonly ShipBase ship;
        private readonly UniverseManager universe;

        internal FireControlModeWidget(ShipBase ship, UniverseManager universe)
        {
            this.ship = ship;
            this.universe = universe;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 33f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            ShipFireControlMode current = universe.Controls.FireControlModeFor(ship);
            float modeWidth = (rect.width - 8f) / 3f;
            for (int i = 0; i < Modes.Length; i++)
            {
                ShipFireControlMode mode = Modes[i];
                var modeRect = new Rect(rect.x + i * (modeWidth + 4f), rect.y, modeWidth, 27f);
                bool supported = ship.SupportsFireControlMode(mode);
                bool manualDropdown = mode == ShipFireControlMode.Manual && ManualModes.Length > 1;
                ShipManualFireMode manualMode = universe.Controls.ManualFireModeFor(ship);
                string label = manualDropdown
                    ? ("DeltaV_ManualFire" + manualMode).Translate() + "  ▾"
                    : ("DeltaV_FireControl" + mode).Translate();
                if (DeltaVPanelStyle.Button(modeRect, label,
                    selected: mode == current, enabled: supported, font: GameFont.Small))
                {
                    if (!manualDropdown)
                        universe.Controls.SetFireControlMode(ship, mode);
                    else
                    {
                        var options = new List<FloatMenuOption>();
                        foreach (ShipManualFireMode choice in ManualModes)
                        {
                            ShipManualFireMode selectedMode = choice;
                            options.Add(new FloatMenuOption(
                                ("DeltaV_ManualFire" + choice).Translate(),
                                () => universe.Controls.SetManualFireMode(ship, selectedMode)));
                        }
                        Find.WindowStack.Add(new FloatMenu(options));
                    }
                }
                TooltipHandler.TipRegion(modeRect, "DeltaV_PanelFireControlTip".Translate());
            }
        }
    }

    internal sealed class WeaponGroupWidget : ShipControlWidget
    {
        private readonly ShipBase ship;
        private readonly UniverseManager universe;

        internal WeaponGroupWidget(ShipBase ship, UniverseManager universe)
        {
            this.ship = ship;
            this.universe = universe;
        }

        internal override float Measure(float width, ShipControlContext context)
        {
            Height = 58f;
            return Height;
        }

        internal override void Draw(Rect rect, ShipControlContext context)
        {
            ShipCombatState combat = ship.Combat;
            float rowY = rect.y;
            DrawGroupRow(new Rect(rect.x, rowY, rect.width, 26f), SpaceWeaponSalvoSet.Main,
                "DeltaV_WeaponSetMain".Translate(), combat);
            rowY += 28f;
            DrawGroupRow(new Rect(rect.x, rowY, rect.width, 26f), SpaceWeaponSalvoSet.Secondary,
                "DeltaV_WeaponSetSecondary".Translate(), combat);
        }

        private void DrawGroupRow(Rect row, SpaceWeaponSalvoSet set, string rowLabel,
            ShipCombatState combat)
        {
            var labelRect = new Rect(row.x, row.y, 24f, 26f);
            Text.Font = GameFont.Tiny;
            GUI.color = new Color(1f, 1f, 1f, 0.7f);
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(labelRect, rowLabel);
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            int mask = combat.WeaponGroupMask(set);
            float square = (row.width - 26f) / 6f;
            for (int group = 1; group <= 6; group++)
            {
                int groupNumber = group;
                var cell = new Rect(row.x + 26f + (groupNumber - 1) * square, row.y,
                    square - 2f, 26f);
                int bit = 1 << (groupNumber - 1);
                bool active = (mask & bit) != 0;
                if (DeltaVPanelStyle.Button(cell, groupNumber.ToString(), selected: active))
                    universe.Controls.SetWeaponGroupMask(ship, set,
                        active ? mask & ~bit : mask | bit);
                TooltipHandler.TipRegion(cell, "DeltaV_PanelWeaponGroupTip".Translate(
                    ("DeltaV_WeaponSet" + set).Translate(), groupNumber.ToString()));
            }
        }
    }
}
