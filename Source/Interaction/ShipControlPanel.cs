using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DeltaV
{
    /// <summary>侧栏操控区的根控件契约；具体船体决定组合出的实现类型。</summary>
    internal interface IShipControlPanel
    {
        float Measure(float width, ShipControlContext context);
        void Draw(Rect rect, ShipControlContext context);
    }

    /// <summary>
    /// 一次侧栏绘制所需的船、动作与折叠状态；不序列化，也不持有 Map/Pawn 快照。
    /// </summary>
    internal sealed class ShipControlContext
    {
        internal UniverseManager universe;
        internal ShipBase ship;
        internal bool combatBlock;
        internal bool advancedFlightExpanded;
        internal bool advancedCombatExpanded;
        internal Action toggleAdvancedFlight;
        internal Action toggleAdvancedCombat;
        internal readonly List<PilotPanelAction> pilotActions = new List<PilotPanelAction>();
        internal readonly List<PilotPanelAction> advancedFlightActions = new List<PilotPanelAction>();
        internal readonly List<HeadingPanelAction> headingActions = new List<HeadingPanelAction>();
        internal readonly List<PilotPanelAction> fleetActions = new List<PilotPanelAction>();
        internal readonly List<PilotPanelAction> combatActions = new List<PilotPanelAction>();

        internal bool HasWeapons => ship?.IsValid == true
            && (ship.Weapons.Any() || ship.HasCombatWeapon);
        internal bool Armed => ship?.IsValid == true
            && universe?.Controls.WeaponsArmed(ship) == true;
    }
}
