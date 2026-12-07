using RimWorld;
using Verse;

namespace DeltaV
{
    /// <summary>Freshly generated humanlike crew receive Odyssey's complete vacuum outfit.</summary>
    public static class SpacePawnEquipment
    {
        public static void EnsureFactionWeapon(Pawn pawn, Faction faction)
        {
            if (pawn?.equipment == null || !pawn.RaceProps.Humanlike)
                return;

            string defName = WeaponDefNameFor(faction?.def.techLevel ?? TechLevel.Undefined);
            if (defName == null)
            {
                Log.Warning($"[DeltaV] Could not select a prefab crew weapon for "
                    + $"{pawn.LabelShortCap} (faction={faction?.def.defName ?? "none"}, "
                    + $"techLevel={faction?.def.techLevel.ToString() ?? "undefined"}).");
                return;
            }

            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            EquipWeapon(pawn, def);
        }

        internal static void EquipWeapon(Pawn pawn, ThingDef def, ThingDef stuff = null)
        {
            if (pawn.equipment == null) return;
            if (def == null || ThingMaker.MakeThing(def, def.MadeFromStuff ? stuff ?? GenStuff.DefaultStuffFor(def) : null) is not ThingWithComps weapon)
            {
                Log.Warning($"[DeltaV] Could not create {def?.defName} for generated prefab crew "
                    + $"{pawn.LabelShortCap}; keeping generated equipment.");
                return;
            }

            ThingWithComps previous = pawn.equipment.Primary;
            try
            {
                if (previous != null)
                    pawn.equipment.Remove(previous);
                pawn.equipment.AddEquipment(weapon);
                previous?.Destroy(DestroyMode.Vanish);
            }
            catch (System.Exception exception)
            {
                if (weapon.holdingOwner != null)
                    pawn.equipment.Remove(weapon);
                if (!weapon.Destroyed)
                    weapon.Destroy(DestroyMode.Vanish);
                if (previous != null && previous.holdingOwner == null && !previous.Destroyed)
                    pawn.equipment.AddEquipment(previous);
                Log.Warning($"[DeltaV] Could not equip {def?.defName} on generated prefab crew "
                    + $"{pawn.LabelShortCap}; keeping generated equipment. {exception}");
            }
        }

        public static void EnsureVacuumSuit(Pawn pawn)
        {
            if (pawn?.apparel == null || !pawn.RaceProps.Humanlike)
                return;

            // Children need the separate suit Def; the helmet accepts both stages.
            bool suit = TryWear(pawn, "Apparel_Vacsuit")
                || TryWear(pawn, "Apparel_VacsuitChildren");
            bool helmet = TryWear(pawn, "Apparel_VacsuitHelmet");
            if (!suit || !helmet)
            {
                Log.Warning($"[DeltaV] Could not equip complete vacsuit for generated crew "
                    + $"{pawn.LabelShortCap} (suit={suit}, helmet={helmet}).");
            }
        }

        private static string WeaponDefNameFor(TechLevel techLevel)
        {
            return techLevel switch
            {
                TechLevel.Neolithic => "Gun_ShortBow",
                TechLevel.Medieval => "Gun_RecurveBow",
                TechLevel.Industrial => "Gun_AssaultRifle",
                TechLevel.Spacer or TechLevel.Ultra or TechLevel.Archotech => "Gun_ChargeRifle",
                _ => null
            };
        }

        private static bool TryWear(Pawn pawn, string defName)
        {
            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null)
                return false;
            foreach (Apparel worn in pawn.apparel.WornApparel)
            {
                if (worn.def == def)
                    return true;
            }
            if (!ApparelUtility.HasPartsToWear(pawn, def))
                return false;

            Apparel apparel = (Apparel)ThingMaker.MakeThing(def);
            if (!apparel.PawnCanWear(pawn, ignoreGender: true))
            {
                apparel.Destroy(DestroyMode.Vanish);
                return false;
            }
            // The pawn is not spawned yet. Replace conflicting generated clothing
            // without scattering it around the prefab map.
            pawn.apparel.Wear(apparel, dropReplacedApparel: false);
            return true;
        }
    }
}
