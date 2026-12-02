using System.Collections.Generic;
using System.Linq;
using Verse;

namespace DeltaV
{
    public sealed class CompProperties_PawnFleetCommand : CompProperties
    {
        public CompProperties_PawnFleetCommand() => compClass = typeof(CompPawnFleetCommand);
    }

    /// <summary>Passive persistent identity anchor. It has no CompTick implementation.</summary>
    public sealed class CompPawnFleetCommand : ThingComp
    {
        public FleetCommandState command = new FleetCommandState();
        [Unsaved] private PawnSpaceflightShip vessel;
        [Unsaved] private bool spaceflightActive;

        public PawnSpaceflightShip Vessel => vessel ??= new PawnSpaceflightShip(this);
        internal Pawn Pawn => parent as Pawn;
        internal bool SpaceflightActive => spaceflightActive;

        internal void SetSpaceflightActive(bool active)
        {
            if (spaceflightActive == active) return;
            spaceflightActive = active;
            if (!active)
                Current.Game?.GetComponent<UniverseManager>()?.Controls
                    .DeactivateRepresentation(Vessel.Identity, parent?.MapHeld);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Deep.Look(ref command, "fleetCommand");
            command ??= new FleetCommandState();
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            DriveSubject subject = new DriveSubject(0, parent.thingIDNumber, DriveSubjectKind.Personnel);
            Current.Game?.GetComponent<UniverseManager>()?.Fleets.NotifyPermanentlyDestroyed(subject, command);
            spaceflightActive = false;
            base.PostDestroy(mode, previousMap);
        }
    }

    [StaticConstructorOnStartup]
    internal static class PawnFleetCommandDefInjector
    {
        static PawnFleetCommandDefInjector()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def?.race?.Humanlike != true || def.comps?.Any(c => c is CompProperties_PawnFleetCommand) == true)
                    continue;
                def.comps = def.comps == null ? new List<CompProperties>() : new List<CompProperties>(def.comps);
                def.comps.Add(new CompProperties_PawnFleetCommand());
            }
        }
    }
}
