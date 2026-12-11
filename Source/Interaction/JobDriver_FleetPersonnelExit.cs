using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace DeltaV
{
    public sealed class JobDriver_FleetPersonnelExit : JobDriver
    {
        // Verse creates a fresh execution driver when starting a queued job. Its cached
        // reservation driver stays with that job until pooling and is not saved.
        private ShipFlightTransitionService.LaunchFocusHandoff launchFocus;
        private FleetEventEnvelope launchCause;

        internal static void CaptureLaunchRequest(Job job, Pawn pawn, UniverseManager universe, FleetEventEnvelope cause)
        {
            var request = (JobDriver_FleetPersonnelExit)job.GetCachedDriver(pawn);
            CompPawnFleetCommand command = pawn.TryGetComp<CompPawnFleetCommand>();
            request.launchFocus = pawn.Faction != Faction.OfPlayer
                && (command?.boarding != null || command?.sortieDeadline > 0)
                ? default : ShipFlightTransitionService.LaunchFocusHandoff.CapturePersonnel(universe, pawn);
            request.launchCause = cause;
        }

        internal ShipFlightTransitionService.LaunchFocusHandoff RequestedFocus =>
            (job.GetCachedDriverDirect as JobDriver_FleetPersonnelExit)?.launchFocus ?? default;
        // Event IDs belong to the current hub. A restored job publishes a fresh trace on exit.
        internal FleetEventEnvelope RequestedCause =>
            (job.GetCachedDriverDirect as JobDriver_FleetPersonnelExit)?.launchCause ?? default;

        // The exit cell is a transit point, not an exclusive work target. Multiple followers may
        // queue through the same moon pool/airlock and release on successive ticks.
        public override bool TryMakePreToilReservations(bool errorOnFailed) => true;

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOn(() => pawn.Dead || pawn.Downed
                || !PawnSpaceflightSnapshot.HasMobility(pawn));
            yield return Toils_Goto.GotoCell(TargetIndex.A, PathEndMode.OnCell);
            Toil release = ToilMaker.MakeToil("FleetPersonnelExit");
            release.initAction = () =>
            {
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                if (universe?.Scatter.TryQueuePersonnelRelease(pawn, automatic: true,
                    launchFocus: RequestedFocus, cause: RequestedCause) != true)
                {
                    EndJobWith(JobCondition.Incompletable);
                }
            };
            release.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return release;
        }
    }

}
