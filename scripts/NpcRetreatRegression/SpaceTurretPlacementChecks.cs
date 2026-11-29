using System;
using System.Linq;
using System.Reflection;
using DeltaV;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

internal static partial class Program
{
    static Pawn gunnerEligibilityPawn;
    static bool gunnerCanManipulate = true, gunnerCanMove = true, gunnerCanReach = true;
    static WorkTags gunnerDisabledWorkTags;

    static bool GunnerCapacity(PawnCapacitiesHandler __instance, PawnCapacityDef capacity, ref bool __result)
    {
        if (__instance != gunnerEligibilityPawn?.health?.capacities) return true;
        if (capacity == PawnCapacityDefOf.Manipulation) __result = gunnerCanManipulate;
        else if (capacity == PawnCapacityDefOf.Moving) __result = gunnerCanMove;
        else return true;
        return false;
    }

    static bool GunnerWorkTag(Pawn __instance, WorkTags w, ref bool __result)
    {
        if (__instance != gunnerEligibilityPawn) return true;
        __result = (gunnerDisabledWorkTags & w) != 0;
        return false;
    }

    static bool GunnerReach(Pawn p, ref bool __result)
    {
        if (p != gunnerEligibilityPawn) return true;
        __result = gunnerCanReach;
        return false;
    }

    static void CheckGunnerEligibility(Map map, Faction faction, Building turret)
    {
        var weapon = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon() };
        var mannable = new CompMannable
        {
            props = new CompProperties_Mannable { manWorkType = WorkTags.Violent }
        };
        AddFixtureComponents(turret, weapon, mannable);

        PawnCapacityDefOf.Manipulation ??= new PawnCapacityDef { defName = "Manipulation" };
        PawnCapacityDefOf.Moving ??= new PawnCapacityDef { defName = "Moving" };
        SkillDefOf.Shooting ??= new SkillDef { defName = "Shooting" };
        JobDefOf.ManTurret ??= new JobDef { defName = "ManTurret" };
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = (ThingDef)Raw(typeof(ThingDef));
        pawn.def.defName = "gunnerEligibilityPawn";
        pawn.def.category = ThingCategory.Pawn;
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.kindDef = new PawnKindDef { defName = "gunnerEligibilityKind" };
        pawn.health = new Pawn_HealthTracker(pawn);
        pawn.mindState = new Pawn_MindState(pawn);
        pawn.jobs = new Pawn_JobTracker(pawn);
        pawn.skills = new Pawn_SkillTracker(pawn);
        pawn.skills.skills.Add(new SkillRecord(pawn, SkillDefOf.Shooting));
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        Set(typeof(Thing), pawn, "positionInt", new IntVec3(2, 0, 2));
        Set(typeof(Thing), pawn, "factionInt", faction);
        gunnerEligibilityPawn = pawn;

        Type manningType = typeof(DeltaVMod).Assembly.GetType("DeltaV.SpaceWeaponManning", true);
        MethodInfo eligible = manningType.GetMethod(
            "CanAssignGunner", BindingFlags.Static | BindingFlags.NonPublic);
        bool Eligible() => (bool)eligible.Invoke(null, new object[] { pawn, weapon });
        var patch = new Harmony("DeltaV.Regression.GunnerEligibility");
        patch.Patch(AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.CapableOf)),
            prefix: new HarmonyMethod(typeof(Program), nameof(GunnerCapacity)));
        patch.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.WorkTagIsDisabled)),
            prefix: new HarmonyMethod(typeof(Program), nameof(GunnerWorkTag)));
        patch.Patch(AccessTools.Method(typeof(ReservationUtility), nameof(ReservationUtility.CanReserveAndReach),
            new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(Danger),
                typeof(int), typeof(int), typeof(ReservationLayerDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(GunnerReach)));
        try
        {
            Check(Eligible(), "a mobile tool user with Shooting skill can staff a reachable gunner station");
            pawn.def.race.intelligence = Intelligence.Animal;
            Check(!Eligible(), "an animal cannot enter the shared gunner candidate set");
            pawn.def.race.intelligence = Intelligence.Humanlike;
            gunnerCanManipulate = false;
            Check(!Eligible(), "a pawn without manipulation cannot operate a gunner station");
            gunnerCanManipulate = true;
            Pawn_SkillTracker skills = pawn.skills; pawn.skills = null;
            Check(!Eligible(), "a pawn without a Shooting skill cannot reserve a gunner station");
            pawn.skills = skills;
            gunnerDisabledWorkTags = WorkTags.Shooting;
            Check(!Eligible(), "a pawn incapable of Shooting is excluded from gunner assignment");
            gunnerDisabledWorkTags = WorkTags.Violent;
            Check(!Eligible(), "a pawn incapable of violence is excluded from gunner assignment");
            gunnerDisabledWorkTags = WorkTags.None;
            gunnerCanMove = false;
            Check(!Eligible(), "a pawn without movement capacity cannot staff a gunner station");
            gunnerCanMove = true; gunnerCanReach = false;
            Check(!Eligible(), "a pawn that cannot reserve and reach the interaction cell is excluded");
            gunnerCanReach = true;
            Check(Eligible(), "restoring every capability restores gunner eligibility");

            MethodInfo pick = AccessTools.Method(typeof(SpaceWeaponService), "PickGunner");
            Check(CollisionCalls(pick).Contains(eligible),
                "automatic dispatch calls the shared gunner eligibility function");
            bool CallsEligibility(MethodInfo method)
            {
                if (method.ContainsGenericParameters || method.GetMethodBody() == null) return false;
                try { return CollisionCalls(method).Contains(eligible); }
                catch (NotSupportedException) { return false; }
            }
            bool menuUsesSharedFilter = typeof(CompSpaceWeapon).GetMethods(
                    BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Concat(typeof(CompSpaceWeapon).GetNestedTypes(BindingFlags.NonPublic)
                    .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static
                        | BindingFlags.Public | BindingFlags.NonPublic)))
                .Any(CallsEligibility);
            Check(menuUsesSharedFilter,
                "the reserved-gunner menu calls the same gunner eligibility function");
        }
        finally
        {
            patch.UnpatchAll(patch.Id);
            gunnerEligibilityPawn = null;
            gunnerCanManipulate = gunnerCanMove = gunnerCanReach = true;
            gunnerDisabledWorkTags = WorkTags.None;
            RemoveFixtureComponent(turret, weapon);
            RemoveFixtureComponent(turret, mannable);
        }
    }

    static void CheckSpaceTurretPlacement(Faction faction)
    {
        Map turretMap = TestMap(99101, 12);
        Map ordinaryMap = TestMap(99102, 12);
        ThingDef turretDef = TestBuildingDef("placementLaserTurret");
        turretDef.label = "laser turret";
        turretDef.thingClass = typeof(Building_SpaceTurretGun);
        turretDef.hasInteractionCell = true;
        turretDef.interactionCellOffset = IntVec3.South;
        turretDef.passability = Traversability.PassThroughOnly;
        var turret = (Building_SpaceTurretGun)Raw(typeof(Building_SpaceTurretGun));
        AddTestBuilding(turretMap, faction, 99111, turretDef, new EmptyComp(), turret);
        MoveCombatFixture(turret, new IntVec3(5, 0, 5));

        ThingDef ordinaryDef = TestBuildingDef("placementOrdinaryConsole");
        ordinaryDef.label = "ordinary console";
        ordinaryDef.hasInteractionCell = true;
        ordinaryDef.interactionCellOffset = IntVec3.South;
        ordinaryDef.passability = Traversability.PassThroughOnly;
        Building ordinary = AddTestBuilding(ordinaryMap, faction, 99112, ordinaryDef, new EmptyComp());
        MoveCombatFixture(ordinary, new IntVec3(5, 0, 5));

        ThingDef blockerDef = TestBuildingDef("placementShelf");
        blockerDef.label = "shelf";
        blockerDef.passability = Traversability.PassThroughOnly;
        IntVec3 blockedCell = new IntVec3(5, 0, 4);
        MethodInfo original = AccessTools.Method(typeof(GenConstruct),
            nameof(GenConstruct.NotBlockingAnyInteractionCells));
        Check(!GenConstruct.NotBlockingAnyInteractionCells(blockerDef, blockedCell, Rot4.North, turretMap).Accepted,
            "vanilla placement rejects a shelf over the Delta-V turret gunner position");

        Type patchType = typeof(DeltaVMod).Assembly.GetType("DeltaV.Patch_SpaceWeaponManningConstruction", true);
        MethodInfo transpiler = patchType.GetMethod("Transpiler", BindingFlags.Static | BindingFlags.NonPublic);
        var harmony = new Harmony("DeltaV.Regression.SpaceTurretPlacement");
        harmony.Patch(original, transpiler: new HarmonyMethod(transpiler));
        try
        {
            Check(GenConstruct.NotBlockingAnyInteractionCells(blockerDef, blockedCell, Rot4.North, turretMap).Accepted,
                "Delta-V placement patch permits covering a completed top-turret gunner position");
            Check(!GenConstruct.NotBlockingAnyInteractionCells(blockerDef, blockedCell, Rot4.North, ordinaryMap).Accepted,
                "Delta-V placement patch preserves ordinary interaction-cell protection");

            Type manningType = typeof(DeltaVMod).Assembly.GetType("DeltaV.SpaceWeaponManning", true);
            MethodInfo count = manningType.GetMethod("CountTurretsBlockedBy", BindingFlags.Static | BindingFlags.NonPublic);
            int affected = (int)count.Invoke(null,
                new object[] { blockerDef, blockedCell, Rot4.North, turretMap, null });
            Check(affected == 1, "placement warning identifies the affected Delta-V turret once");

            blockerDef.passability = Traversability.Standable;
            affected = (int)count.Invoke(null,
                new object[] { blockerDef, blockedCell, Rot4.North, turretMap, null });
            Check(affected == 0, "standable construction does not warn about blocking a gunner position");
            CheckGunnerEligibility(turretMap, faction, turret);
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            Find.Maps.Remove(turretMap);
            Find.Maps.Remove(ordinaryMap);
        }
    }
}
