using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    [HarmonyPatch(typeof(Dialog_EnterPortal), "TryAccept")]
    internal static class Patch_SoftDockPortalDialog
    {
        // The window can outlive the connection. Vanilla owns selection and all
        // acceptance behavior; only reject a stale ship-transfer endpoint.
        private static bool Prefix(MapPortal ___portal, ref bool __result)
        {
            if (!(___portal is SoftDockPortal || ___portal is Building_MaintenanceHatch)
                || ___portal.IsEnterable(out string reason)) return true;
            Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
            __result = false;
            return false;
        }
    }
}
