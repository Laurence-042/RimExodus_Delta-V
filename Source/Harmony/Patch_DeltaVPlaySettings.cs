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

    // 原版“跳到某个 Pawn”的入口（殖民者栏双击、警报、任务）按人员所在图决定显示层与模式：
    // 舱内主图看舱内，任何非主图层（舰顶及将来的其余层）看船壳，舱外飞行图同样看船壳。
    // 分组帧等直接切 CurrentMap 的路径由 CompleteExternalSwitch 按目标层处理。
    [HarmonyPatch(typeof(CameraJumper), nameof(CameraJumper.TryJump),
        typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode))]
    internal static class Patch_CameraJumpPawnFocus
    {
        private static void Prefix(GlobalTargetInfo target)
        {
            var universe = Current.Game?.GetComponent<UniverseManager>();
            if (target.Thing is Pawn pawn && pawn.Spawned && pawn.Map != null && universe != null)
                universe.MapTransitions.ShowLayer(pawn.Map,
                    universe.MapTransitions.HullFor(pawn.Map), immediate: true);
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
                if (hull != universe.ShowShipHulls) universe.MapTransitions.ShowLayer(owner, hull);
            }
        }
    }

}
