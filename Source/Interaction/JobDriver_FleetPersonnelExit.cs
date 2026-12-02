using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace DeltaV
{
    public sealed class JobDriver_FleetPersonnelExit : JobDriver
    {
        // The exit cell is a transit point, not an exclusive work target. Multiple followers may
        // queue through the same moon pool/airlock and release on successive ticks.
        public override bool TryMakePreToilReservations(bool errorOnFailed) => true;

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOn(() => pawn.Dead || pawn.Downed
                || !PawnSpaceflightSnapshot.HasMobilityApparel(pawn));
            yield return Toils_Goto.GotoCell(TargetIndex.A, PathEndMode.OnCell);
            Toil release = ToilMaker.MakeToil("FleetPersonnelExit");
            release.initAction = () =>
            {
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                if (universe?.Scatter.TryQueuePersonnelRelease(pawn, automatic: true) != true)
                {
                    EndJobWith(JobCondition.Incompletable);
                }
            };
            release.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return release;
        }
    }

}
