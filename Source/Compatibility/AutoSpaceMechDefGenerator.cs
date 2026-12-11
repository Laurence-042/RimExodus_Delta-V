using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    public sealed class AutoSpaceMechCandidate
    {
        public ThingDef mech;
        public string packageId;
        public string modName;
        public bool enabled;
        public string Weight => mech.race.mechWeightClass?.defName ?? "";
        public string WeightLabel => mech.race.mechWeightClass?.LabelCap.ToString()
            ?? "DeltaV_AutoMechUnknownWeight".Translate().ToString();
    }

    public static class AutoSpaceMechDefGenerator
    {
        private static readonly List<AutoSpaceMechCandidate> candidates = new List<AutoSpaceMechCandidate>();
        public static IReadOnlyList<AutoSpaceMechCandidate> Candidates => candidates;

        public static bool Enabled(ThingDef mech, DeltaVSettings settings)
        {
            if (mech?.race?.IsMechanoid != true) return false;
            string weight = mech.race.mechWeightClass?.defName ?? "";
            string package = AutoSpaceAdaptationPolicy.PackageId(mech);
            bool recommended = AutoSpaceAdaptationPolicy.Enabled(
                settings?.GetAutoMechWeightPolicy(weight) ?? AutoSpaceWeaponModPolicy.Recommended,
                AutoSpaceWeaponOverride.Inherit, true, weight == "Light" || weight == "Medium");
            return AutoSpaceAdaptationPolicy.Enabled(
                settings?.GetAutoMechModPolicy(package) ?? AutoSpaceWeaponModPolicy.Recommended,
                settings?.GetAutoMechOverride(package, mech.defName) ?? AutoSpaceWeaponOverride.Inherit,
                true, recommended);
        }

        public static void InjectAll(bool hotReload)
        {
            candidates.Clear();
            foreach (ThingDef mech in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (mech?.race?.IsMechanoid != true) continue;
                bool enabled = Enabled(mech, DeltaVMod.CurrentSettings);
                Apply(mech, enabled);
                string package = AutoSpaceAdaptationPolicy.PackageId(mech);
                candidates.Add(new AutoSpaceMechCandidate { mech = mech, packageId = package,
                    modName = mech.modContentPack?.Name ?? package, enabled = enabled });
            }
        }

        /// <summary>Copies inherited lists/extensions before editing; repeated startup injection is idempotent.</summary>
        internal static void Apply(ThingDef mech, bool enabled)
        {
            var previous = mech.GetModExtension<DefModExtension_PawnSpaceflight>();
            if (previous != null || enabled)
            {
                mech.modExtensions = mech.modExtensions == null ? new List<DefModExtension>()
                    : mech.modExtensions.Where(e => e is not DefModExtension_PawnSpaceflight).ToList();
                if (enabled)
                    mech.modExtensions.Add(new DefModExtension_PawnSpaceflight {
                        thrust = previous?.thrust > 0f ? previous.thrust : PawnSpaceflightSnapshot.BaseFlightThrust,
                        canDrill = true });
            }
            if (enabled && mech.comps?.Any(c => c is CompProperties_PawnFleetCommand) != true)
            {
                mech.comps = mech.comps == null ? new List<CompProperties>() : new List<CompProperties>(mech.comps);
                mech.comps.Add(new CompProperties_PawnFleetCommand());
            }
        }
    }

    [HarmonyPatch(typeof(DefGenerator), nameof(DefGenerator.GenerateImpliedDefs_PreResolve))]
    [HarmonyPriority(Priority.Last)]
    internal static class Patch_AutoSpaceMechDefGenerator
    {
        private static void Postfix(bool hotReload) => AutoSpaceMechDefGenerator.InjectAll(hotReload);
    }
}
