using Verse;

namespace DeltaV
{
    /// <summary>Shared policy precedence and source identity for startup Def adaptation.</summary>
    public static class AutoSpaceAdaptationPolicy
    {
        public static string NormalizePackageId(string packageId) =>
            (packageId ?? "").Trim().ToLowerInvariant();

        public static string DefKey(string packageId, string defName) =>
            NormalizePackageId(packageId) + "|" + (defName ?? "").Trim();

        public static string PackageId(Def def) => NormalizePackageId(
            def?.modContentPack?.PackageIdPlayerFacing ?? def?.modContentPack?.PackageId ?? "ludeon.rimworld");

        public static bool Enabled(AutoSpaceWeaponModPolicy groupPolicy,
            AutoSpaceWeaponOverride entryOverride, bool supported, bool recommended)
        {
            if (!supported) return false;
            if (entryOverride == AutoSpaceWeaponOverride.Enabled) return true;
            if (entryOverride == AutoSpaceWeaponOverride.Disabled) return false;
            if (groupPolicy == AutoSpaceWeaponModPolicy.EnableAll) return true;
            if (groupPolicy == AutoSpaceWeaponModPolicy.DisableAll) return false;
            return recommended;
        }
    }
}
