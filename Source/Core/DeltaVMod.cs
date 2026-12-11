using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Mod 入口。阶段2 起由统一 Harmony 实例挂载驾驶输入、POI 休眠、背景/降落表现及
    /// Colonist Bar 等运行时桥接。补丁初始化失败只记录错误，不杀死主 Mod（AGENTS §17）。
    /// 补丁挂载结果（方法数）属必要日志，常开输出。
    /// </summary>
    public class DeltaVMod : Mod
    {
        public DeltaVSettings Settings { get; private set; }

        public static DeltaVSettings CurrentSettings =>
            LoadedModManager.GetMod<DeltaVMod>()?.Settings;

        /// <summary>诊断用：本 mod 的 Harmony 实例（DebugActions 检查补丁挂载状态）。</summary>
        public Harmony HarmonyInstance { get; private set; }

        public DeltaVMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<DeltaVSettings>();
            InitializeHarmony();
            Log.Message("[DeltaV] Star sector model build loaded (sector-scale setting, projection-based tactical docking, sector content bookkeeping, unified status panel with globe).");
        }

        private void InitializeHarmony()
        {
            try
            {
                HarmonyInstance = new Harmony("RimExodus.DeltaV");
                HarmonyInstance.PatchAll(typeof(DeltaVMod).Assembly);
                ResilientDynamicPatchResult dynamicPatches =
                    ResilientDynamicPatchInstaller.Install(HarmonyInstance);
                ShellDrawCapture.Install(HarmonyInstance);
                int patched = HarmonyInstance.GetPatchedMethods().Count();
                if (patched == 0)
                {
                    Log.Error("[DeltaV] Harmony PatchAll reported 0 patched methods - runtime integrations will NOT work. Check patch annotations.");
                }
                else
                {
                    Log.Message($"[DeltaV] Harmony patches applied to {patched} method(s): " +
                        string.Join(", ", HarmonyInstance.GetPatchedMethods().Select(m => m.DeclaringType.Name + "." + m.Name).OrderBy(n => n)) +
                        $" (runtime integration patches expected; dynamic hooks " +
                        $"{dynamicPatches.applied} applied, {dynamicPatches.failed} skipped).");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[DeltaV] Harmony patch init failed; vanilla key suppression and POI dormancy will not work: {ex}");
            }
        }

        /// <summary>设置页 tab（顺序即显示顺序）。</summary>
        private enum SettingsTab
        {
            General,
            Docking,
            Physics,
            World,
            Generation,
            AutoWeapons,
            AutoMechs,
            Logging,
            Development
        }

        private SettingsTab settingsTab = SettingsTab.General;

        public override void DoSettingsWindowContents(Rect inRect)
        {
            var tabs = new List<TabRecord>
            {
                new TabRecord("DeltaV_SettingsTabGeneral".Translate(),
                    () => settingsTab = SettingsTab.General, settingsTab == SettingsTab.General),
                new TabRecord("DeltaV_SettingsTabDocking".Translate(),
                    () => settingsTab = SettingsTab.Docking, settingsTab == SettingsTab.Docking),
                new TabRecord("DeltaV_SettingsTabPhysics".Translate(),
                    () => settingsTab = SettingsTab.Physics, settingsTab == SettingsTab.Physics),
                new TabRecord("DeltaV_SettingsTabWorld".Translate(),
                    () => settingsTab = SettingsTab.World, settingsTab == SettingsTab.World),
                new TabRecord("DeltaV_SettingsTabGeneration".Translate(),
                    () => settingsTab = SettingsTab.Generation, settingsTab == SettingsTab.Generation),
                new TabRecord("DeltaV_SettingsTabAutoWeapons".Translate(),
                    () => settingsTab = SettingsTab.AutoWeapons, settingsTab == SettingsTab.AutoWeapons),
                new TabRecord("DeltaV_SettingsTabAutoMechs".Translate(),
                    () => settingsTab = SettingsTab.AutoMechs, settingsTab == SettingsTab.AutoMechs),
                new TabRecord("DeltaV_SettingsTabLogging".Translate(),
                    () => settingsTab = SettingsTab.Logging, settingsTab == SettingsTab.Logging),
                new TabRecord("DeltaV_SettingsTabDevelopment".Translate(),
                    () => settingsTab = SettingsTab.Development, settingsTab == SettingsTab.Development),
            };
            int rows = Mathf.Max(1, Mathf.CeilToInt(tabs.Count * 140f / inRect.width));
            float headerHeight = 40f + (rows - 1) * 31f;
            var tabRect = new Rect(inRect) { y = inRect.y + headerHeight };
            var mainRect = new Rect(inRect) { height = inRect.height - headerHeight, y = inRect.y + headerHeight };
            Widgets.DrawMenuSection(mainRect);
            TabDrawer.DrawTabs(tabRect, tabs, rows, 200f);
            Rect content = mainRect.ContractedBy(15f);
            switch (settingsTab)
            {
                case SettingsTab.General:
                    DrawGeneralTab(content);
                    break;
                case SettingsTab.Docking:
                    DrawDockingTab(content);
                    break;
                case SettingsTab.Physics:
                    DrawPhysicsTab(content);
                    break;
                case SettingsTab.World:
                    DrawWorldTab(content);
                    break;
                case SettingsTab.Generation:
                    SectorSettingsUI.Draw(content, Settings);
                    break;
                case SettingsTab.AutoWeapons:
                    AutoSpaceWeaponSettingsUI.Draw(content, Settings);
                    break;
                case SettingsTab.AutoMechs:
                    AutoSpaceMechSettingsUI.Draw(content, Settings);
                    break;
                case SettingsTab.Logging:
                    DrawLoggingTab(content);
                    break;
                case SettingsTab.Development:
                    DrawDevelopmentTab(content);
                    break;
            }
            // 原版 Dialog_ModSettings.PreClose 调用 Mod.WriteSettings；绘制事件不写盘。
        }

        private void DrawGeneralTab(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            list.CheckboxLabeled("DeltaV_SettingsFlightAssist".Translate(), ref Settings.flightAssist,
                "DeltaV_SettingsFlightAssistTip".Translate());
            list.Label("DeltaV_SettingsKeysHint".Translate());
            bool hideEmptyMaps = Settings.hideSpaceMapsWithoutPlayerPawns;
            list.CheckboxLabeled("DeltaV_SettingsHideEmptySpaceMaps".Translate(),
                ref Settings.hideSpaceMapsWithoutPlayerPawns, "DeltaV_SettingsHideEmptySpaceMapsTip".Translate());
            if (hideEmptyMaps != Settings.hideSpaceMapsWithoutPlayerPawns && Find.UIRoot is UIRoot_Play)
                HostColonistBarVisibility.NotifyDockingStateChanged();
            list.Gap(6f);
            float previousZoomMax = Settings.universeZoomMax;
            TippedRow(list, rect, "DeltaV_SettingsUniverseZoomMaxTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsUniverseZoomMax".Translate(), ref Settings.universeZoomMax,
                    ref universeZoomMaxBuffer, 60f, 5000f));
            if (Settings.universeZoomMax != previousZoomMax)
                Current.Game?.GetComponent<UniverseManager>()?.ApplyCameraZoomScope();
            list.GapLine();
            list.Label("DeltaV_SettingsCoordinateGridTransparency".Translate((1f - Settings.coordinateGridOpacity).ToStringPercent()));
            Settings.coordinateGridOpacity = 1f - list.Slider(1f - Settings.coordinateGridOpacity, 0f, 1f);
            // 左侧面板布局恢复：面板本身被拖出屏幕外时（位置不钳制），从这里找回默认布局。
            list.GapLine();
            if (list.ButtonText("DeltaV_SettingsResetUiPanel".Translate()))
            {
                Settings.uiPanelOffset = Vector2.zero;
                Settings.uiPanelWidth = 0f;
                Settings.uiPanelHeight = 0f;
                Settings.uiPanelCollapsed = false;
            }
            list.End();
        }

        private void DrawDevelopmentTab(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            bool wasShipPlannerVisible = Settings.showShipPlanner;
            list.CheckboxLabeled("DeltaV_SettingsShowShipPlanner".Translate(), ref Settings.showShipPlanner,
                "DeltaV_SettingsShowShipPlannerTip".Translate());
            if (wasShipPlannerVisible != Settings.showShipPlanner)
                PrefabArchitect.RefreshOpenArchitect(rebuildCategories: false);
            list.GapLine();
            list.Label("DeltaV_SettingsTestScene".Translate());
            list.Label("DeltaV_SettingsTestSceneTip".Translate());
            DrawTestScenePrefabSelector(list, "DeltaV_SettingsTestScenePlayer", Settings.testScenePlayerPrefab,
                path => Settings.testScenePlayerPrefab = path);
            DrawTestScenePrefabSelector(list, "DeltaV_SettingsTestSceneEnemy", Settings.testSceneEnemyPrefab,
                path => Settings.testSceneEnemyPrefab = path);
            list.CheckboxLabeled("DeltaV_SettingsTestSceneKeepPrefabMarkers".Translate(),
                ref Settings.testSceneKeepPrefabMarkers, "DeltaV_SettingsTestSceneKeepPrefabMarkersTip".Translate());
            TippedRow(list, rect, "DeltaV_SettingsTestSceneDistanceTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsTestSceneDistance".Translate(),
                    ref Settings.testSceneDistance, ref testSceneDistanceBuffer, 1f, 10000f));
            TippedRow(list, rect, "DeltaV_SettingsTestSceneBearingTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsTestSceneBearing".Translate(),
                    ref Settings.testSceneBearingDeg, ref testSceneBearingBuffer, 0f, 360f));
            TippedRow(list, rect, "DeltaV_SettingsTestScenePlayerAngleTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsTestScenePlayerAngle".Translate(),
                    ref Settings.testScenePlayerAngleDeg, ref testScenePlayerAngleBuffer, 0f, 360f));
            TippedRow(list, rect, "DeltaV_SettingsTestSceneEnemyAngleTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsTestSceneEnemyAngle".Translate(),
                    ref Settings.testSceneEnemyAngleDeg, ref testSceneEnemyAngleBuffer, 0f, 360f));
            list.GapLine();
            list.Label("DeltaV_SettingsWeaponTest".Translate());
            bool previousEnabled = GUI.enabled;
            GUI.enabled = previousEnabled && ShipTestScene.CanCreateWeaponTest;
            if (list.ButtonText("DeltaV_SettingsCreateWeaponTest".Translate())) ShipTestScene.CreateWeaponTest();
            GUI.enabled = previousEnabled;
            list.End();
        }

        private static void DrawTestScenePrefabSelector(Listing_Standard list, string labelKey,
            string selectedPath, Action<string> select)
        {
            string title = labelKey.Translate();
            string automatic = "DeltaV_SettingsTestSceneAutomatic".Translate();
            string label = selectedPath.NullOrEmpty() ? automatic : selectedPath;
            if (list.ButtonTextLabeled(title, label, tooltip: label))
                Dialog_PrefabSelector.OpenSingle(title, selectedPath, select, automatic);
        }

        private void DrawDockingTab(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            list.TextFieldNumericLabeled("DeltaV_SettingsWorksiteMargin".Translate(), ref Settings.worksiteMargin,
                ref worksiteMarginBuffer, 1, 200);
            TippedRow(list, rect, "DeltaV_SettingsDockingHoldTicksTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsDockingHoldTicks".Translate(), ref Settings.dockingHoldTicks,
                    ref dockingHoldTicksBuffer, 1, 600));
            TippedRow(list, rect, "DeltaV_SettingsDockingAngleWindowTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsDockingAngleWindow".Translate(), ref Settings.dockingAngleWindowDeg,
                    ref dockingAngleWindowBuffer, 0.1f, 15f));
            TippedRow(list, rect, "DeltaV_SettingsDockingCancelDistanceTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsDockingCancelDistance".Translate(), ref Settings.dockingCancelDistance,
                    ref dockingCancelDistanceBuffer, 50f, 10000f));
            list.End();
        }

        private void DrawPhysicsTab(Rect rect)
        {
            // 被动阻力（解耦架构 §11.1）：开关 + 平移/角速度半衰期（tick）；即时生效——
            // 实际积分与 MPC 预测同一因子，参数变化同时反映到两者。
            var list = new Listing_Standard();
            list.Begin(rect);
            list.CheckboxLabeled("DeltaV_SettingsPassiveDrag".Translate(), ref Settings.passiveDrag,
                "DeltaV_SettingsPassiveDragTip".Translate());
            TippedRow(list, rect, "DeltaV_SettingsDragLinearHalfLifeTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsDragLinearHalfLife".Translate(),
                    ref Settings.dragLinearHalfLifeTicks, ref dragLinearHalfLifeBuffer, 1, 60000));
            TippedRow(list, rect, "DeltaV_SettingsDragAngularHalfLifeTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsDragAngularHalfLife".Translate(),
                    ref Settings.dragAngularHalfLifeTicks, ref dragAngularHalfLifeBuffer, 1, 60000));
            // 真空传声是物理问题——太空战命中音效开关归物理页（2026-09-30 用户决策）。
            list.Gap(6f);
            list.CheckboxLabeled("DeltaV_SettingsSpaceImpactSound".Translate(), ref Settings.spaceImpactSound,
                "DeltaV_SettingsSpaceImpactSoundTip".Translate());
            list.End();
        }

        private void DrawWorldTab(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            TippedRow(list, rect, "DeltaV_SettingsCellsPerTileTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsCellsPerTile".Translate(), ref Settings.cellsPerTile,
                    ref cellsPerTileBuffer, 100, 100000));
            ApplyCellsPerTileChangeIfAny();
            list.Gap(6f);
            TippedRow(list, rect, "DeltaV_SettingsMapGenBudgetTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsMapGenBudget".Translate(), ref Settings.incrementalMapGenBudgetMs,
                    ref mapGenBudgetBuffer, 1f, 16f));
            TippedRow(list, rect, "DeltaV_SettingsLoadedMapLimitTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsLoadedMapLimit".Translate(), ref Settings.loadedMapLimit,
                    ref loadedMapLimitBuffer, 1, DeltaVSettings.MaxLoadedMapLimit));
            list.Gap(6f);
            TippedRow(list, rect, "DeltaV_SettingsPoiActiveRadiusTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsPoiActiveRadius".Translate(), ref Settings.poiActiveRadius,
                    ref poiActiveBuffer, 50f, 10000f));
            list.Gap(6f);
            TippedRow(list, rect, "DeltaV_SettingsPoiDeleteRadiusTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsPoiDeleteRadius".Translate(), ref Settings.poiDeleteRadius,
                    ref poiDeleteBuffer, 100f, 50000f));
            list.Gap(6f);
            TippedRow(list, rect, "DeltaV_SettingsNpcDecisionIntervalTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsNpcDecisionInterval".Translate(),
                    ref Settings.npcDecisionIntervalTicks, ref npcDecisionIntervalBuffer, 1, 600));
            TippedRow(list, rect, "DeltaV_SettingsLifecycleScanIntervalTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsLifecycleScanInterval".Translate(),
                    ref Settings.lifecycleScanIntervalTicks, ref lifecycleScanIntervalBuffer, 1, 600));
            TippedRow(list, rect, "DeltaV_SettingsExactMapRetentionDaysTip",
                () => list.TextFieldNumericLabeled("DeltaV_SettingsExactMapRetentionDays".Translate(),
                    ref Settings.exactMapRetentionDays, ref exactMapRetentionDaysBuffer, 0, 600));
            list.End();
        }

        private void DrawLoggingTab(Rect rect)
        {
            var list = new Listing_Standard();
            list.Begin(rect);
            Text.Font = GameFont.Small;
            list.Label("DeltaV_SettingsLogSection".Translate());
            Text.Font = GameFont.Tiny;
            GUI.color = new Color(1f, 1f, 1f, 0.6f);
            list.Label("DeltaV_SettingsLogNote".Translate());
            GUI.color = Color.white;
            list.CheckboxLabeled("DeltaV_SettingsLogCore".Translate(), ref Settings.logCore);
            list.CheckboxLabeled("DeltaV_SettingsLogInput".Translate(), ref Settings.logInput);
            list.CheckboxLabeled("DeltaV_SettingsLogPhysics".Translate(), ref Settings.logPhysics);
            list.CheckboxLabeled("DeltaV_SettingsLogHarmony".Translate(), ref Settings.logHarmony);
            list.CheckboxLabeled("DeltaV_SettingsLogLifecycle".Translate(), ref Settings.logLifecycle);
            list.CheckboxLabeled("DeltaV_SettingsLogRender".Translate(), ref Settings.logRender);
            list.CheckboxLabeled("DeltaV_SettingsLogCombat".Translate(), ref Settings.logCombat);
            list.CheckboxLabeled("DeltaV_SettingsLogAI".Translate(), ref Settings.logAI,
                "DeltaV_SettingsLogAITip".Translate());
            list.CheckboxLabeled("DeltaV_SettingsLogFleet".Translate(), ref Settings.logFleet,
                "DeltaV_SettingsLogFleetTip".Translate());
            list.CheckboxLabeled("DeltaV_SettingsLogEventHub".Translate(), ref Settings.logEventHub,
                "DeltaV_SettingsLogEventHubTip".Translate());
            list.CheckboxLabeled("DeltaV_SettingsLogDevelopment".Translate(), ref Settings.logDevelopment,
                "DeltaV_SettingsLogDevelopmentTip".Translate());
            list.CheckboxLabeled("DeltaV_SettingsLogPerformance".Translate(), ref Settings.logPerformance,
                "DeltaV_SettingsLogPerformanceTip".Translate());
            list.End();
        }

        /// <summary>
        /// 数值行挂悬停说明。TextFieldNumericLabeled 返回 void，拿不到行矩形，
        /// 这里用 CurHeight 前后差拼出该行区域；矩形是 listing 组内局部坐标，
        /// 与原版 SliderLabeled 内 TipRegion 的用法一致。
        /// </summary>
        private static void TippedRow(Listing_Standard list, Rect containingRect, string tipKey, Action drawRow)
        {
            float y = list.CurHeight;
            drawRow();
            TooltipHandler.TipRegion(new Rect(0f, y, containingRect.width, list.CurHeight - y),
                tipKey.Translate());
        }

        // TextFieldNumeric 的文本缓冲需要跨帧保存；值只经本字段修改，无需外部同步。
        private string cellsPerTileBuffer;

        private string universeZoomMaxBuffer;
        private string testSceneDistanceBuffer;
        private string testSceneBearingBuffer;
        private string testScenePlayerAngleBuffer;
        private string testSceneEnemyAngleBuffer;

        private string poiActiveBuffer;

        private string poiDeleteBuffer;
        private string npcDecisionIntervalBuffer;
        private string lifecycleScanIntervalBuffer;
        private string exactMapRetentionDaysBuffer;

        private string mapGenBudgetBuffer;
        private string loadedMapLimitBuffer;

        private string dockingHoldTicksBuffer;
        private string worksiteMarginBuffer;


        private string dockingAngleWindowBuffer;

        private string dockingCancelDistanceBuffer;

        private string dragLinearHalfLifeBuffer;

        private string dragAngularHalfLifeBuffer;

        /// <summary>上次已应用的尺度值；用于检测设置变化并防止被拒绝的值回写。</summary>
        private int appliedCellsPerTile;

        private bool scaleInitialized;

        /// <summary>
        /// 星区架构 §8：尺度调整即时生效。停靠/起飞流程进行中禁止修改（回退值与输入缓冲），
        /// 防止 pending 位姿计算被中途换尺度；主菜单等无宇宙状态下只记录新值，
        /// 读档时由 UniverseManager 按存档尺度差异统一重标定。
        /// </summary>
        private void ApplyCellsPerTileChangeIfAny()
        {
            if (!scaleInitialized)
            {
                appliedCellsPerTile = Settings.cellsPerTile;
                scaleInitialized = true;
                return;
            }
            if (Settings.cellsPerTile == appliedCellsPerTile) return;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe == null)
            {
                // 无进行中的游戏（主菜单改设置）：位姿重标定推迟到读档（UniverseManager.LoadedGame）。
                appliedCellsPerTile = Settings.cellsPerTile;
                return;
            }
            if (!universe.CanApplyScaleChange())
            {
                Settings.cellsPerTile = appliedCellsPerTile;
                cellsPerTileBuffer = appliedCellsPerTile.ToString();
                Messages.Message("DeltaV_ScaleChangeBlocked".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            universe.ApplyCellsPerTileScale(appliedCellsPerTile, Settings.cellsPerTile);
            appliedCellsPerTile = Settings.cellsPerTile;
        }

        public override string SettingsCategory()
        {
            return "RimExodus: Delta-V";
        }
    }
}
