using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using RimWorld.Planet;

namespace DeltaV
{
    /// <summary>Delta-V incident, lifecycle and shell invalidation policies. Tick gates belong to REF.</summary>
    public static class Patch_PoiDormancy
    {
        [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.AllIncidentTargets), MethodType.Getter)]
        private static class Patch_Storyteller_AllIncidentTargets
        {
            private static void Postfix(List<IIncidentTarget> __result)
            {
                // 返回的是原版静态缓存列表，调用方即用即弃，原地 RemoveAll 安全（RimExodus 同款结论）。
                SpaceMapStateManager lifecycle = Current.Game?.GetComponent<UniverseManager>()?.MapStates;
                if (lifecycle != null)
                    __result.RemoveAll(t => t is Map m && lifecycle.IsFrozen(m));
            }
        }

        [HarmonyPatch(typeof(MapParent), nameof(MapParent.GetGizmos))]
        private static class Patch_MapParent_GetGizmos
        {
            private static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result,
                MapParent __instance)
            {
                foreach (Gizmo gizmo in __result) yield return gizmo;
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                if (!OrbitalPoiRegistry.TryGetRepresentation(universe, __instance, out _))
                    yield break;

                // 活跃玩家定居点已有原版遗弃按钮；只给原版没有入口的站点和归档态补应急入口。
                if (__instance.HasMap && __instance.Faction == Faction.OfPlayerSilentFail
                    && __instance.AllComps.Any(comp => comp is AbandonComp))
                    yield break;

                yield return new Command_Action
                {
                    defaultLabel = "DeltaV_DeleteOrbitalSiteEmergency".Translate(),
                    defaultDesc = "DeltaV_DeleteOrbitalSiteEmergencyDesc".Translate(),
                    icon = TexCommand.ClearPrioritizedWork,
                    Order = 3000f,
                    action = () => Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                        "DeltaV_DeleteOrbitalSiteEmergencyConfirm".Translate(__instance.LabelCap),
                        () => AbandonOrbitalSite(__instance), destructive: true))
                };
            }
        }

        internal static void AbandonOrbitalSite(MapParent parent)
        {
            if (OrbitalPoiRegistry.TryGetRepresentation(
                    Current.Game?.GetComponent<UniverseManager>(), parent, out _))
                SettlementAbandonUtility.TryAbandonViaInterface(parent);
        }

        [HarmonyPatch(typeof(MapParent), nameof(MapParent.CheckRemoveMapNow))]
        private static class Patch_MapParent_CheckRemoveMapNow
        {
            private static bool Prefix(MapParent __instance)
            {
                if (!SpaceMapGovernance.IsGoverned(__instance)) return true;
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                return !__instance.HasMap
                    && !OrbitalPoiRegistry.HasArchivedRepresentation(universe, __instance);
            }
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
            new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
        private static class Patch_MapDrawer_MapMeshDirty
        {
            private static void Postfix(MapDrawer __instance, IntVec3 loc, ulong dirtyFlags,
                bool regenAdjacentCells, bool regenAdjacentSections)
            {
                MapOverlayRenderer.MarkDirty(MapOverlayRenderer.MapOf(__instance), loc, dirtyFlags,
                    regenAdjacentCells, regenAdjacentSections);
            }
        }

        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        private static class Patch_MapGenerator_GenerateMap
        {
            private static void Prefix()
            {
                Current.Game?.GetComponent<UniverseManager>()?.Generation?.DrainSynchronouslyForExternalGeneration();
            }

            private static void Postfix(Map __result)
            {
                OrbitalPoiRegistry.EnsureForMap(Current.Game?.GetComponent<UniverseManager>(), __result);
            }
        }

        [HarmonyPatch(typeof(Dialog_SaveFileList_Save), "DoFileInteraction", new[] { typeof(string) })]
        private static class Patch_SaveDialog_DoFileInteraction
        {
            private static bool Prefix()
            {
                var universe = Current.Game?.GetComponent<UniverseManager>();
                if (universe?.Generation?.IsAnyGenerating != true && universe?.HasUnpublishedPayload != true) return true;
                ShowSaveBlocked();
                return false;
            }
        }

        [HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
        private static class Patch_GameDataSaveLoader_SaveGame
        {
            private static bool Prefix()
            {
                var universe = Current.Game?.GetComponent<UniverseManager>();
                if (universe?.Generation?.IsAnyGenerating != true && universe?.HasUnpublishedPayload != true) return true;
                ShowSaveBlocked();
                return false;
            }
        }

        [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
        private static class Patch_Game_DeinitAndRemoveMap
        {
            private static void Prefix(Map map)
            {
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                universe?.Generation?.NotifyExternalMapRemoval(map);
                universe?.MapStates.NotifyMapRemoved(map);
                universe?.MapStates.Forget(map);
            }
        }

        [HarmonyPatch(typeof(WorldObject), nameof(WorldObject.Destroy))]
        private static class Patch_WorldObject_Destroy
        {
            private static void Postfix(WorldObject __instance)
            {
                if (__instance is MapParent parent) OrbitalPoiRegistry.NotifyDestroyed(parent);
            }
        }

        [HarmonyPatch(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.Remove))]
        private static class Patch_WorldObjectsHolder_Remove
        {
            private static void Postfix(WorldObject o)
            {
                if (o is MapParent parent) OrbitalPoiRegistry.NotifyDestroyed(parent);
            }
        }

        [HarmonyPatch(typeof(PlayDataLoader), nameof(PlayDataLoader.LoadAllPlayData))]
        private static class Patch_PlayDataLoader_LoadAllPlayData
        {
            private static void Postfix()
            {
                ShellRenderer.ClearRuntimeCaches();
            }
        }

        private static void ShowSaveBlocked()
        {
            var universe = Current.Game?.GetComponent<UniverseManager>();
            string progress = universe?.Generation?.ProgressDescription;
            Messages.Message(universe?.HasUnpublishedPayload == true
                    ? "DeltaV_SaveBlockedPayload".Translate()
                    : "DeltaV_SaveBlockedGenerating".Translate(progress ?? "Preparing"),
                MessageTypeDefOf.RejectInput, false);
        }
    }
}
