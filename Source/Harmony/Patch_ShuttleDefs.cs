using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    [HarmonyPatch(typeof(DefGenerator), nameof(DefGenerator.GenerateImpliedDefs_PreResolve))]
    internal static class Patch_ShuttleDefs
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix()
        {
            var adapted = new List<string>();
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
                if (AddMissingShuttleComponent(def)) adapted.Add(def.defName);
            if (adapted.Count > 0)
                DeltaVLog.Message(DeltaVLogModule.Harmony,
                    $"shuttle auto-adaptation: {adapted.Count} Def(s): {string.Join(", ", adapted)}");
        }

        /// <summary>
        /// A building with a CompShuttle (or subclass) plus the CompLaunchable whose CanLaunch is
        /// Delta-V's launch gate. Shuttle-classified hulls and crashed shuttles carry no launchable
        /// and stay untouched. An explicit Delta-V shuttle component keeps the Def as authored.
        /// </summary>
        internal static bool AddMissingShuttleComponent(ThingDef def)
        {
            if (def.category != ThingCategory.Building || !typeof(Building).IsAssignableFrom(def.thingClass)
                || def.comps == null || !def.HasComp<CompShuttle>() || !def.HasComp<CompLaunchable>()
                || def.HasComp<CompSpaceShuttle>())
                return false;
            // The adapted craft flies on a layout generated from its footprint and unloaded mass.
            // Only the Def's declared Mass base exists before any thing is spawned.
            float hullMass = ShipPhysics.TryGetMassStatBase(def, out float declared)
                ? declared : ShuttleThrusterLayouts.DefaultHullMass(def.Size);
            float payloadCapacity = def.comps.OfType<CompProperties_Transporter>()
                .FirstOrDefault()?.massCapacity ?? 0f;
            // A generated Def can share its comp list with another Def.
            def.comps = new List<CompProperties>(def.comps)
            {
                new CompProperties_StructureMass(),
                new CompProperties_SpaceShuttle
                {
                    virtualThrusters = ShuttleThrusterLayouts.DeriveDefault(def.Size, hullMass, payloadCapacity)
                },
                new CompProperties_ShipCombatAI()
            };
            return true;
        }
    }
}
