using HarmonyLib;
using Verse;

namespace DeltaV
{
    [HarmonyPatch(typeof(Explosion), nameof(Explosion.StartExplosion))]
    internal static class Patch_SpaceExplosionStart
    {
        private static void Prefix(Explosion __instance)
        {
            if (!__instance.Spawned || __instance.projectile == null) return;
            var attribution = Current.Game?.GetComponent<UniverseManager>()?.DamageSources;
            if (attribution != null && attribution.TryGetCurrent(out SpaceDamageSource source))
                attribution.TrackNative(__instance, source);
        }
    }

    [HarmonyPatch(typeof(Explosion), "AffectCell")]
    internal static class Patch_SpaceExplosionAffectCell
    {
        private static void Prefix(Explosion __instance, out SpaceDamageAttributionService.Scope __state)
        {
            __state = SpaceDamageAttributionService.HasTrackedNativeProjectiles
                ? Current.Game?.GetComponent<UniverseManager>()?.DamageSources.EnterNative(__instance) ?? default
                : default;
        }

        private static void Finalizer(SpaceDamageAttributionService.Scope __state) => __state.Dispose();
    }

    [HarmonyPatch(typeof(Explosion), nameof(Explosion.DeSpawn))]
    internal static class Patch_SpaceExplosionDeSpawn
    {
        private static void Postfix(Explosion __instance)
        {
            if (SpaceDamageAttributionService.HasTrackedNativeProjectiles)
                Current.Game?.GetComponent<UniverseManager>()?.DamageSources.ForgetNative(__instance);
        }
    }
}
