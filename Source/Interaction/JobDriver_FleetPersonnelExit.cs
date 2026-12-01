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
                DriveSubject subject = new DriveSubject(0, pawn.thingIDNumber,
                    DriveSubjectKind.Personnel);
                FleetCommandState command = universe?.Fleets.StateFor(subject);
                FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
                DriveSubject leader = default;
                if (universe == null
                    || command?.enabled != true
                    || !universe.Fleets.TryGetParent(subject, out leader)
                    || state?.config?.launch != FleetLaunchMode.FollowLeaderLaunch
                    || universe.Scatter.TryQueuePersonnelRelease(pawn,
                        universe.FleetLaunchFollowers.ConsumeCause(subject),
                        automatic: true) != true)
                {
                    EndJobWith(JobCondition.Incompletable);
                }
            };
            release.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return release;
        }
    }

}
