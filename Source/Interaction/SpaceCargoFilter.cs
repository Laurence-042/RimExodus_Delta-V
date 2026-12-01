using RimWorld;
using Verse;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DeltaV
{
    /// <summary>Shared cargo predicate for tractor settings and automatic collection.</summary>
    public sealed class SpaceCargoFilter : IExposable, IStoreSettingsParent
    {
        private StorageSettings settings;
        public bool collectLiving = true;
        public int pawnMask = CompSpaceTractor.DefaultPawnMask;
        [Unsaved] private Action changed;

        public bool StorageTabVisible => true;
        public StorageSettings GetParentStoreSettings() => StorageSettings.EverStorableFixedSettings();
        public StorageSettings GetStoreSettings()
        {
            if (settings == null)
            {
                settings = new StorageSettings(this);
                settings.filter.SetAllowAll(GetParentStoreSettings().filter);
            }
            return settings;
        }

        public bool Allows(Thing thing, Faction receiver)
        {
            if (thing is Pawn pawn)
            {
                if (!collectLiving || pawn.Dead) return false;
                int kind = CompSpaceTractor.PawnKindIndex(pawn);
                return kind >= 0 && (pawnMask
                    & (1 << (CompSpaceTractor.PawnRelationIndex(pawn, receiver) * 3 + kind))) != 0;
            }
            return thing?.def.category == ThingCategory.Item && GetStoreSettings().AllowedToAccept(thing);
        }

        public SpaceCargoFilter Clone()
        {
            var clone = new SpaceCargoFilter { collectLiving = collectLiving, pawnMask = pawnMask };
            if (settings != null)
                clone.GetStoreSettings().filter.CopyAllowancesFrom(settings.filter);
            return clone;
        }

        internal void Bind(Action changed) => this.changed = changed;
        public void Notify_SettingsChanged() => changed?.Invoke();
        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving) GetStoreSettings();
            Scribe_Deep.Look(ref settings, "settings", this);
            Scribe_Values.Look(ref collectLiving, "collectLiving", true);
            Scribe_Values.Look(ref pawnMask, "pawnMask", CompSpaceTractor.DefaultPawnMask);
        }
    }

    internal static class FleetCargoFacts
    {
        internal static void NotifyInventory(ThingOwner inventory)
        {
            Thing holder = inventory?.Owner switch
            {
                Building_SealedSpaceCargoContainer crate => crate,
                CompTransporter transporter => transporter.parent,
                _ => null
            };
            ShipBase ship = holder?.Spawned == true ? ShipRegistry.ShipOf(holder) : ShipBase.Invalid;
            if (ship.IsValid)
                Current.Game?.GetComponent<UniverseManager>()?.FleetEvents.Publish(
                    FleetEventKind.CargoChanged, ship.Identity);
        }

        internal static float Measure(DriveSubject subject, FleetCargoMetric metric,
            SpaceCargoFilter filter)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (!ship.IsValid) return 0f;
            filter ??= new SpaceCargoFilter();
            var contents = new List<Thing>();
            float maximumCapacityRatio = 0f;
            if (ship.Map != null)
                foreach (ISpaceCargoContainer cargo in ship.Map.listerThings.AllThings
                    .OfType<ISpaceCargoContainer>().Where(cargo => ship.Contains(cargo.Thing)))
                {
                    contents.AddRange(cargo.Contents);
                    int limit = cargo.CurrentSlotLimit;
                    if (limit > 0)
                        maximumCapacityRatio = Math.Max(maximumCapacityRatio,
                            cargo.Contents.Count(thing => filter.Allows(thing, ship.Faction)) / (float)limit);
                }
            CompTransporter transporter = ship.Anchor?.TryGetComp<CompTransporter>();
            if (transporter?.innerContainer != null)
            {
                contents.AddRange(transporter.innerContainer);
                float capacity = transporter.Props.massCapacity;
                if (capacity > 0f)
                    maximumCapacityRatio = Math.Max(maximumCapacityRatio,
                        transporter.innerContainer.Where(thing => filter.Allows(thing, ship.Faction))
                            .Sum(thing => thing.GetStatValue(StatDefOf.Mass)
                                * Math.Max(1, thing.stackCount)) / capacity);
            }
            IEnumerable<Thing> matching = contents.Distinct().Where(thing => filter.Allows(thing, ship.Faction));
            return metric switch
            {
                FleetCargoMetric.Mass => matching.Sum(thing => thing.GetStatValue(StatDefOf.Mass)
                    * Math.Max(1, thing.stackCount)),
                FleetCargoMetric.CapacityRatio => maximumCapacityRatio,
                _ => matching.Sum(thing => Math.Max(1, thing.stackCount))
            };
        }
    }
}
