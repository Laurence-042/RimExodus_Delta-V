using System.Linq;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace DeltaV
{
    // Vanilla refueling work still schedules the job. Only selecting the compartment differs.
    public static class GunSupplyUtility
    {
        internal static bool CanLoad(CompRefuelable tank, bool forced) => tank != null && !tank.IsFull
            && (tank.Fuel <= 0f || tank.Props.allowRefuelIfNotEmpty)
            && (forced || tank.allowAutoRefuel && tank.ShouldAutoRefuelNow);

        public static Thing FindSupply(Pawn pawn, Thing target, bool forced, bool afterburner = false)
            => FindSupply(pawn, target, forced, out _, afterburner);

        private static Thing FindSupply(Pawn pawn, Thing target, bool forced, out int compartmentIndex, bool afterburner)
        {
            compartmentIndex = -1;
            if (!(target is ThingWithComps receiver) || !target.Spawned || target.Fogged()
                || target.Faction != pawn.Faction || target.IsForbidden(pawn)
                || target.TryGetComp<CompInteractable>() is { OnCooldown: true } gate && gate.Props.cooldownPreventsRefuel
                || !pawn.CanReserve(target, 1, -1, null, forced)) return null;
            return SelectSupply(receiver, forced, afterburner, filter =>
                GenClosest.ClosestThingReachable(pawn.Position, target.Map,
                    filter.BestThingRequest, PathEndMode.ClosestTouch, TraverseParms.For(pawn), 9999f,
                    t => filter.Allows(t) && !t.IsForbidden(pawn) && pawn.CanReserve(t)), out compartmentIndex);
        }

        internal static Thing SelectSupply(ThingWithComps receiver, bool forced, bool afterburner,
            System.Func<ThingFilter, Thing> findReachable, out int compartmentIndex)
        {
            compartmentIndex = -1;
            for (int i = 0; i < receiver.AllComps.Count; i++)
            {
                if (receiver.AllComps[i] is not CompRefuelable supply || supply.Props.atomicFueling
                    || afterburner && supply is not CompAfterburnerTank) continue;
                if (!CanLoad(supply, forced)) continue;
                Thing found = findReachable(supply.Props.fuelFilter);
                if (found != null)
                {
                    compartmentIndex = i;
                    return found;
                }
            }
            return null;
        }

        internal static Job MakeSupplyJob(Thing target, Thing supply, int compartmentIndex = -1)
        {
            Job job = JobMaker.MakeJob(DefDatabase<JobDef>.GetNamed("DeltaV_LoadGunSupply"), target, supply);
            job.interactableIndex = compartmentIndex;
            return job;
        }

        internal static CompRefuelable SelectedCompartment(Thing receiver, int index, ThingDef material)
        {
            if (receiver is not ThingWithComps parent || index < 0 || index >= parent.AllComps.Count
                || parent.AllComps[index] is not CompRefuelable tank || material == null
                || !tank.Props.fuelFilter.Allows(material)) return null;
            return tank;
        }

        internal static bool TryReceiveMissile(Thing receiver, Thing missile)
        {
            if (missile?.def.GetModExtension<DefModExtension_SpaceMissileAmmo>() == null) return false;
            if (receiver.TryGetComp<CompSpaceWeaponMagazine>()?.ChangeableProjectile is { Loaded: false } chamber
                && chamber.allowedShellsSettings.AllowedToAccept(missile))
                chamber.LoadShell(missile.def, 1);
            else if (receiver.TryGetComp<CompMissileMagazineFacility>()?.TryStore(missile.def) != true)
                return false;
            if (missile.stackCount == 1) missile.Destroy(DestroyMode.Vanish);
            else missile.SplitOff(1).Destroy(DestroyMode.Vanish);
            return true;
        }

        public static Job RefuelJob(Pawn pawn, Thing target, bool forced, bool afterburner = false)
        {
            Thing fuel = FindSupply(pawn, target, forced, out int index, afterburner);
            return fuel == null ? null : MakeSupplyJob(target, fuel, index);
        }
    }

    public class JobDriver_LoadGunSupply : JobDriver_Refuel
    {
        private CompRefuelable Supply => GunSupplyUtility.SelectedCompartment(Refuelable, job.interactableIndex, Fuel?.def);

        private bool LoadingMissile => job.interactableIndex < 0 && Fuel?.def.GetModExtension<DefModExtension_SpaceMissileAmmo>() != null;

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            return LoadingMissile
                ? pawn.Reserve(Refuelable, job, 1, -1, null, errorOnFailed)
                    && pawn.Reserve(Fuel, job, 1, 1, null, errorOnFailed)
                : base.TryMakePreToilReservations(errorOnFailed);
        }

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedNullOrForbidden(TargetIndex.A);
            this.FailOnDestroyedOrNull(TargetIndex.B);
            AddEndCondition(() => LoadingMissile ? JobCondition.Ongoing : Supply == null ? JobCondition.Incompletable
                : Supply.IsFull ? JobCondition.Succeeded : JobCondition.Ongoing);
            AddFailCondition(() => !LoadingMissile && !job.playerForced
                && (Supply == null || !Supply.allowAutoRefuel || !Supply.ShouldAutoRefuelNowIgnoringFuelPct));
            yield return Toils_General.DoAtomic(() => job.count = LoadingMissile ? 1 : Supply.GetFuelCountToFullyRefuel());
            Toil reserveFuel = Toils_Reserve.Reserve(TargetIndex.B, stackCount: LoadingMissile ? 1 : -1);
            yield return reserveFuel;
            yield return Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.ClosestTouch)
                .FailOnDespawnedNullOrForbidden(TargetIndex.B).FailOnSomeonePhysicallyInteracting(TargetIndex.B);
            yield return Toils_Haul.StartCarryThing(TargetIndex.B, putRemainderInQueue: false, subtractNumTakenFromJobCount: true)
                .FailOnDestroyedNullOrForbidden(TargetIndex.B);
            var goToReceiver = Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.Touch);
            yield return Toils_Jump.JumpIf(goToReceiver, () => LoadingMissile);
            yield return Toils_Haul.CheckForGetOpportunityDuplicate(reserveFuel, TargetIndex.B, TargetIndex.None, takeFromValidStorage: true);
            yield return goToReceiver;
            var deliver = Toils_General.Do(() =>
            {
                if (LoadingMissile)
                {
                    if (Refuelable.Faction == pawn.Faction && !Refuelable.IsForbidden(pawn))
                        GunSupplyUtility.TryReceiveMissile(Refuelable, pawn.carryTracker.CarriedThing);
                }
                else
                {
                    Thing carried = pawn.carryTracker.CarriedThing;
                    CompRefuelable supply = GunSupplyUtility.SelectedCompartment(Refuelable, job.interactableIndex, carried?.def);
                    if (supply != null && !supply.IsFull && (supply.Fuel <= 0f || supply.Props.allowRefuelIfNotEmpty)
                        && (job.playerForced || supply.allowAutoRefuel && supply.ShouldAutoRefuelNowIgnoringFuelPct))
                        supply.Refuel(new List<Thing> { carried });
                }
                if (pawn.carryTracker.CarriedThing != null)
                    pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
            });
            yield return Toils_Jump.JumpIf(deliver, () => LoadingMissile);
            yield return Toils_General.Wait(RefuelingDuration)
                .FailOnDestroyedNullOrForbidden(TargetIndex.B).FailOnCannotTouch(TargetIndex.A, PathEndMode.Touch)
                .WithProgressBarToilDelay(TargetIndex.A);
            yield return deliver.FailOnCannotTouch(TargetIndex.A, PathEndMode.Touch);
        }
    }

    public class WorkGiver_LoadMissileLauncher : WorkGiver_Scanner
    {
        public override ThingRequest PotentialWorkThingRequest =>
            ThingRequest.ForDef(DeltaVDefOf.DeltaV_Weapon_MissileLauncher);
        public override PathEndMode PathEndMode => PathEndMode.Touch;

        public override bool HasJobOnThing(Pawn pawn, Thing target, bool forced = false)
        {
            return FindMissile(pawn, target) != null;
        }

        public override Job JobOnThing(Pawn pawn, Thing target, bool forced = false)
        {
            Thing missile = FindMissile(pawn, target);
            if (missile == null) return null;
            Job job = GunSupplyUtility.MakeSupplyJob(target, missile);
            job.count = 1;
            return job;
        }

        private static Thing FindMissile(Pawn pawn, Thing target)
        {
            CompChangeableProjectile chamber = target?.TryGetComp<CompChangeableProjectile>();
            if (chamber == null || chamber.Loaded || !target.Spawned
                || target.Faction != pawn.Faction || target.IsForbidden(pawn)
                || !pawn.CanReserveAndReach(target, PathEndMode.Touch, Danger.Deadly)) return null;
            return FindReachableMissile(pawn, target, t => chamber.allowedShellsSettings.AllowedToAccept(t));
        }

        internal static Thing FindReachableMissile(Pawn pawn, Thing target, System.Predicate<Thing> accepts)
        {
            return GenClosest.ClosestThingReachable(pawn.Position, target.Map,
                ThingRequest.ForGroup(ThingRequestGroup.Shell), PathEndMode.OnCell,
                TraverseParms.For(pawn), 40f, t => t.def.GetModExtension<DefModExtension_SpaceMissileAmmo>() != null
                    && !t.IsForbidden(pawn) && pawn.CanReserve(t, 10, 1)
                    && accepts(t));
        }
    }

    public class WorkGiver_LoadMissileMagazine : WorkGiver_Scanner
    {
        public override ThingRequest PotentialWorkThingRequest =>
            ThingRequest.ForDef(DeltaVDefOf.DeltaV_Building_MissileMagazine);
        public override PathEndMode PathEndMode => PathEndMode.Touch;

        public override bool HasJobOnThing(Pawn pawn, Thing target, bool forced = false) =>
            FindMissile(pawn, target) != null;

        public override Job JobOnThing(Pawn pawn, Thing target, bool forced = false)
        {
            Thing missile = FindMissile(pawn, target);
            if (missile == null) return null;
            Job job = GunSupplyUtility.MakeSupplyJob(target, missile);
            job.count = 1;
            return job;
        }

        private static Thing FindMissile(Pawn pawn, Thing target)
        {
            CompMissileMagazineFacility magazine = target?.TryGetComp<CompMissileMagazineFacility>();
            if (magazine == null || !target.Spawned || target.Faction != pawn.Faction
                || target.IsForbidden(pawn)
                || !pawn.CanReserveAndReach(target, PathEndMode.Touch, Danger.Deadly)
                || magazine.StoredCount >= magazine.TotalCapacity) return null;
            List<CompChangeableProjectile> directLoads = EmptyReachableLaunchers(target, pawn);
            return WorkGiver_LoadMissileLauncher.FindReachableMissile(pawn, target,
                t => magazine.CanAccept(t.def)
                    && !directLoads.Exists(chamber =>
                        chamber.allowedShellsSettings.AllowedToAccept(t.def)));
        }

        private static List<CompChangeableProjectile> EmptyReachableLaunchers(Thing magazine, Pawn pawn)
        {
            var result = new List<CompChangeableProjectile>();
            int ownerId = SpaceWeaponGeometry.OwnerIdOf(magazine);
            IEnumerable<CompSpaceWeaponMagazine> candidates;
            var index = Current.Game?.GetComponent<UniverseManager>()?.ShipStructure;
            if (index?.Tracks(magazine.Map) == true)
                candidates = index.For(magazine.Map).MissileChambers(ownerId);
            else
                candidates = magazine.Map.listerThings.ThingsOfDef(DeltaVDefOf.DeltaV_Weapon_MissileLauncher)
                    .Select(launcher => launcher.TryGetComp<CompSpaceWeaponMagazine>())
                    .Where(chamber => chamber != null);
            foreach (CompSpaceWeaponMagazine candidate in candidates)
            {
                Thing launcher = candidate.parent;
                if (!launcher.Spawned || launcher.Faction != magazine.Faction
                    || ownerId > 0 && SpaceWeaponGeometry.OwnerIdOf(launcher) != ownerId)
                    continue;
                if (candidate.ChangeableProjectile is { Loaded: false } chamber
                    && !launcher.IsForbidden(pawn)
                    && pawn.CanReach(launcher, PathEndMode.Touch, Danger.Deadly))
                    result.Add(chamber);
            }
            return result;
        }
    }

}
