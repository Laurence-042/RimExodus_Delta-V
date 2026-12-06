using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    // An unoccupied hull uses its interior only as camera/drive reference. The ship controls
    // and the independent shell-click handler still receive input through MapInterface.
    [HarmonyPatch(typeof(Selector), "HandleMapClicks")]
    internal static class Patch_EmptyHullSelection
    {
        internal static bool Prefix() =>
            Current.Game?.GetComponent<UniverseManager>()?.ShowingHullOnInterior(Find.CurrentMap) != true;
    }

    [HarmonyPatch(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI))]
    internal static class Patch_EmptyHullLabels
    {
        private static bool Prefix() => Patch_EmptyHullSelection.Prefix();
    }

    [HarmonyPatch(typeof(DesignatorManager), nameof(DesignatorManager.Select))]
    internal static class Patch_EmptyHullDesignator
    {
        private static bool Prefix()
        {
            if (Patch_EmptyHullSelection.Prefix()) return true;
            Messages.Message("DeltaV_HullViewDesignator".Translate(), MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    [HarmonyPatch(typeof(CameraJumper), nameof(CameraJumper.TryJumpAndSelect))]
    internal static class Patch_ExplicitHullSelection
    {
        private static void Prefix(GlobalTargetInfo target)
        {
            var universe = Current.Game?.GetComponent<UniverseManager>();
            if (target.Thing is Pawn pawn && pawn.Spawned && pawn.Map == Find.CurrentMap
                && universe?.ShowingHullOnInterior(pawn.Map) == true)
                universe.SetHullView(false);
        }
    }

    [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
    public static class Patch_DeltaVPlaySettings_Thrusters
    {
        public static void Postfix(WidgetRow row, bool worldView)
        {
            if (worldView) return;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe != null)
            {
                bool soft = universe.SoftDock.Enabled;
                row.ToggleableIcon(ref soft, TexCommand.Install, "DeltaV_SoftDockToggle".Translate(), SoundDefOf.Mouseover_ButtonToggle);
                universe.SoftDock.SetEnabled(soft);
            }
            if (universe == null) return;
            row.ToggleableIcon(ref universe.ConfirmSplitWarnings, TexButton.Info,
                "DeltaV_SplitWarningToggle".Translate(), SoundDefOf.Mouseover_ButtonToggle);
            if (Find.CurrentMap != null && universe.FrameOf(Find.CurrentMap) != null)
                row.ToggleableIcon(ref universe.ShowCoordinateGrid, TexButton.ShowTerrainAffordanceOverlay,
                    "DeltaV_CoordinateGridToggle".Translate(), SoundDefOf.Mouseover_ButtonToggle);
            row.ToggleableIcon(ref universe.ShowThrusterDebugOverlay, TexCommand.SquadAttack,
                "DeltaV_DebugThrustersToggleButton".Translate(), SoundDefOf.Mouseover_ButtonToggle);
            bool showWeaponArcs = universe.ShowWeaponArcOverlay;
            row.ToggleableIcon(ref showWeaponArcs, TexCommand.FireAtWill,
                "DeltaV_DebugWeaponArcsToggleButton".Translate(), SoundDefOf.Mouseover_ButtonToggle);
            if (universe.ShowWeaponArcOverlay && !showWeaponArcs) WeaponArcOverlay.ClearRuntimeCaches();
            universe.ShowWeaponArcOverlay = showWeaponArcs;
            row.ToggleableIcon(ref universe.ShowCollisionDebugOverlay, TexCommand.Attack,
                "DeltaV_DebugCollisionToggleButton".Translate(), SoundDefOf.Mouseover_ButtonToggle);
            if (Find.CurrentMap != null && universe.SpaceObjectOnMap(Find.CurrentMap) is MapSpaceObject owner)
            {
                bool hull = universe.ShowShipHulls;
                row.ToggleableIcon(ref hull, TexButton.Reveal, "DeltaV_ShowShipHulls".Translate(),
                    SoundDefOf.Mouseover_ButtonToggle);
                if (hull != universe.ShowShipHulls) universe.MapTransitions.RequestLayer(owner, hull);
            }
        }
    }

}
