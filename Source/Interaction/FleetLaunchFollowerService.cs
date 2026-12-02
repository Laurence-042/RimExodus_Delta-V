using System;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace DeltaV
{
    /// <summary>
    /// One request-edge subscriber for every FollowLeaderLaunch unit. It starts each child's
    /// representation-specific request; map creation and transfer remain in the existing launch paths.
    /// </summary>
    internal sealed class FleetLaunchFollowerService
    {
        private readonly UniverseManager universe;

        internal FleetLaunchFollowerService(UniverseManager universe)
        {
            this.universe = universe ?? throw new ArgumentNullException(nameof(universe));
        }

        internal void Request(ShipBase ship, FleetEventEnvelope cause)
        {
            if (!CanLaunch(ship, cause)) return;
            ship.RequestFleetLaunch(universe, cause);
        }

        internal bool CanLaunch(ShipBase ship, FleetEventEnvelope cause, Thing acceptedLeader = null)
        {
            if (!ShipControlService.FleetSelected(ship) || !ship.FleetCommand.enabled
                || !universe.Fleets.TryGetParent(ship.Identity, out DriveSubject leader)) return false;
            FleetLaunchMode? mode = ship.FleetCommand.behavior?.State(ship.FleetCommand.activeStateId)?.config?.launch;
            return mode == FleetLaunchMode.LaunchImmediately || mode == FleetLaunchMode.FollowLeaderLaunch
                && (cause.kind == FleetEventKind.LaunchRequested && cause.subject == leader
                    || acceptedLeader != null && ShipRegistry.ShipByIdentity(leader).Anchor == acceptedLeader);
        }

        internal void RequestPersonnel(PawnSpaceflightShip personnel, FleetEventEnvelope cause)
        {
            var pawn = personnel.pawn;
            var child = personnel.Identity;
            if (personnel.HasActiveRepresentation || pawn?.CurJob?.def == DeltaVDefOf.DeltaV_FleetPersonnelExit) return;
            if (pawn?.Spawned != true || pawn.Dead || pawn.Downed || pawn.HarmedByVacuum
                || pawn.carryTracker?.CarriedThing != null
                || pawn.CurJob?.playerForced == true || pawn.jobs.jobQueue.AnyPlayerForced
                || !PawnSpaceflightSnapshot.HasMobilityApparel(pawn))
            {
                Blocked(child, cause, "personnel unavailable for launch");
                return;
            }
            if (!PersonnelAccess.TryFindReachableExit(pawn, out PersonnelExitSite exit))
            {
                Blocked(child, cause, "no reachable personnel exit");
                return;
            }
            Thing leader = cause.kind == FleetEventKind.LaunchRequested
                ? ShipRegistry.ShipByIdentity(cause.subject).Anchor : null;
            Job job = JobMaker.MakeJob(DeltaVDefOf.DeltaV_FleetPersonnelExit, exit.cell, leader);
            if (pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
            {
                if (pawn.CurJob == job && pawn.jobs.curDriver is JobDriver_FleetPersonnelExit driver)
                    driver.Cause = cause;
                return;
            }
            Blocked(child, cause, "personnel job refused");
        }

        internal void RequestShuttle(ShuttleShip ship, FleetEventEnvelope cause)
        {
            var child = ship.Identity;
            if (ship.Anchor is not Building body) return;
            var frame = universe.FrameOf(ship.Map);
            if (ship.CanDriveIn(frame)) return;
            if (!universe.FleetDrones.Request(new ShuttleDeploymentHost(universe, body, cause)))
                Blocked(child, cause, "shuttle launch request already queued");
        }

        private void Blocked(DriveSubject child, FleetEventEnvelope cause, string detail)
        {
            universe.FleetEvents.Publish(FleetEventKind.ExecutionBlocked, child, cause.subject,
                detail: detail, traceId: cause.traceId, causeEventId: cause.eventId);
        }
    }
}
