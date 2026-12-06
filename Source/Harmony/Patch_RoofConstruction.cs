using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    [HarmonyPatch]
    internal static class Patch_RoofConstruction
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(GenConstruct), "CanPlaceBlueprintAt_NewTemp")
            ?? AccessTools.Method(typeof(GenConstruct), nameof(GenConstruct.CanPlaceBlueprintAt));

        private static bool Prefix(BuildableDef entDef, Map map, ref AcceptanceReport __result)
        {
            if (map == null || entDef is not ThingDef { category: ThingCategory.Building }
                || Current.Game?.GetComponent<UniverseManager>()?.SpaceObjectOnMap(map) is not MapSpaceObject owner
                || owner.RoofMap != map) return true;
            __result = "DeltaV_RoofUnstableConstruction".Translate();
            return false;
        }
    }
}
