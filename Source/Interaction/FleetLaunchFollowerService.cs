using System;
using System.Collections.Generic;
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
    internal sealed class FleetLaunchFollowerService : IDisposable
    {
        private readonly UniverseManager universe;
        private readonly IDisposable launchSubscription;
        private readonly Dictionary<DriveSubject, FleetEventEnvelope> pendingCauses = new();

        internal FleetLaunchFollowerService(UniverseManager universe)
        {
            this.universe = universe ?? throw new ArgumentNullException(nameof(universe));
            launchSubscription = universe.FleetEvents.Subscribe(
                FleetEventKind.LaunchRequested, LeaderLaunchRequested);
        }

        private void LeaderLaunchRequested(FleetEventEnvelope evt)
        {
            IReadOnlyList<DriveSubject> children = universe.Fleets.Children(evt.subject);
            foreach (DriveSubject child in children)
            {
                FleetCommandState command = universe.Fleets.StateFor(child);
                FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
                if (command?.enabled != true
                    || state?.config?.launch != FleetLaunchMode.FollowLeaderLaunch) continue;
                if (child.kind == DriveSubjectKind.Personnel)
                    RequestPersonnel(child, evt);
                else RequestShuttle(child, evt);
            }
        }

        private void RequestPersonnel(DriveSubject child, FleetEventEnvelope cause)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(child);
            if (ship is not PawnSpaceflightShip personnel || personnel.Anchor is not Pawn pawn)
            {
                Blocked(child, cause, "personnel identity unavailable for launch");
                return;
            }
            if (personnel.HasActiveRepresentation) return;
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
            pendingCauses[child] = cause;
            Job job = JobMaker.MakeJob(DeltaVDefOf.DeltaV_FleetPersonnelExit, exit.cell);
            if (pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc)) return;
            pendingCauses.Remove(child);
            Blocked(child, cause, "personnel job refused");
        }

        private void RequestShuttle(DriveSubject child, FleetEventEnvelope cause)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(child);
            SpaceObject frame = ship?.IsValid == true ? universe.FrameOf(ship.Map) : null;
            if (ship is not ShuttleShip || ship.Anchor is not Building body)
            {
                Blocked(child, cause, "follow-launch unit is not a shuttle");
                return;
            }
            if (ship.CanDriveIn(frame)) return;
            if (!universe.FleetDrones.Request(new ShuttleDeploymentHost(universe, body, cause)))
                Blocked(child, cause, "shuttle launch request already queued");
        }

        private void Blocked(DriveSubject child, FleetEventEnvelope cause, string detail) =>
            PublishBlocked(child, cause, detail);

        private void PublishBlocked(DriveSubject child, FleetEventEnvelope cause, string detail)
        {
            universe.FleetEvents.Publish(FleetEventKind.ExecutionBlocked, child, cause.subject,
                detail: detail, traceId: cause.traceId, causeEventId: cause.eventId);
        }

        internal FleetEventEnvelope ConsumeCause(DriveSubject subject)
        {
            if (!pendingCauses.Remove(subject, out FleetEventEnvelope cause)) return default;
            return cause;
        }

        public void Dispose()
        {
            launchSubscription.Dispose();
            pendingCauses.Clear();
        }
    }
}
