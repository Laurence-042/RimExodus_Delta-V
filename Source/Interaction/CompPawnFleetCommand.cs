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
        public FleetCommandState command => Vessel.FleetCommand;
        [Unsaved] private PawnSpaceflightShip vessel;

        public PawnSpaceflightShip Vessel => vessel ??= new PawnSpaceflightShip(this);
        internal Pawn Pawn => parent as Pawn;
        internal MechBoardingOrder boarding;
        internal bool CanBoard => Pawn?.def?.GetModExtension<DefModExtension_PawnSpaceflight>()?.canDrill == true;

        /// <summary>受击后尚未完成的出舱意图；只表示“要起飞”，不携带目标或攻击者。</summary>
        internal int sortieDeadline;

        public override void PostPostMake()
        {
            base.PostPostMake();
            Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            FleetCommandService.InstallPolicy(command, PersonnelFleetPreset.CreateGraph());
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Vessel.ExposeShipData();
            Scribe_Deep.Look(ref boarding, "mechBoarding");
            Scribe_Values.Look(ref sortieDeadline, "sortieDeadline");
            if (Scribe.mode == LoadSaveMode.PostLoadInit && (boarding != null || sortieDeadline > 0))
                Current.Game?.GetComponent<UniverseManager>()?.Boarders.Track(this);
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            DriveSubject subject = new DriveSubject(0, parent.thingIDNumber, DriveSubjectKind.Personnel);
            if (Pawn?.Dead != true)
                Current.Game?.GetComponent<UniverseManager>()?.Fleets.NotifyPermanentlyDestroyed(subject, command);
            base.PostDestroy(mode, previousMap);
        }
    }

    [StaticConstructorOnStartup]
    internal static class PersonnelFleetPreset
    {
        // Load outside Pawn creation so generating a crew never opens a nested Scribe session.
        private static readonly FleetBehaviorGraph template = FleetBehaviorGraphFile.Load(
            System.IO.Path.Combine(DeltaVResourceCatalog.ModRootDirectory, "Common", "FleetBehaviors",
                "Personnel", "FollowAndBoard.xml")).graph;

        static PersonnelFleetPreset() { }
        internal static FleetBehaviorGraph CreateGraph() => template.Clone();
    }

    [StaticConstructorOnStartup]
    internal static class PawnFleetCommandDefInjector
    {
        static PawnFleetCommandDefInjector()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def?.race == null || !def.race.Humanlike && def.GetModExtension<DefModExtension_PawnSpaceflight>() == null
                    || def.comps?.Any(c => c is CompProperties_PawnFleetCommand) == true)
                    continue;
                def.comps = def.comps == null ? new List<CompProperties>() : new List<CompProperties>(def.comps);
                def.comps.Add(new CompProperties_PawnFleetCommand());
            }
        }
    }
}
