using System.Collections.Generic;
using Verse;

namespace DeltaV
{
    internal interface IFleetDeploymentHost
    {
        DriveSubject DeploymentIdentity { get; }
        bool CreatesMapOnDeploy { get; }
        bool TryDeploy();
    }

    /// <summary>
    /// Deployment transaction scheduler only. It imposes no unit-count limit and owns no
    /// behavior state. Mapless hosts may all deploy in one tick; map-creating launches are
    /// staggered solely to avoid a one-frame generation spike.
    /// </summary>
    internal sealed class FleetDroneService
    {
        private readonly Queue<IFleetDeploymentHost> pending = new();
        private readonly HashSet<DriveSubject> queued = new();
        private readonly HashSet<CompDroneHangar> hangars = new();
        internal void Register(CompDroneHangar hangar) => hangars.Add(hangar);
        internal void Unregister(CompDroneHangar hangar) => hangars.Remove(hangar);
        internal IEnumerable<CompDroneHangar> HangarsOf(DriveSubject carrier)
        {
            foreach (var hangar in hangars)
                if (hangar.parent.Spawned && hangar.Carrier.Identity == carrier) yield return hangar;
        }

        internal bool Request(IFleetDeploymentHost host)
        {
            if (host == null || host.DeploymentIdentity.key <= 0
                || !queued.Add(host.DeploymentIdentity)) return false;
            pending.Enqueue(host);
            return true;
        }

        internal void Tick()
        {
            bool createdMap = false;
            int count = pending.Count;
            for (int i = 0; i < count && pending.Count > 0; i++)
            {
                IFleetDeploymentHost host = pending.Dequeue();
                if (host.CreatesMapOnDeploy && createdMap)
                {
                    pending.Enqueue(host);
                    continue;
                }
                queued.Remove(host.DeploymentIdentity);
                if (host.TryDeploy() && host.CreatesMapOnDeploy) createdMap = true;
            }
        }

        internal void Reset() { pending.Clear(); queued.Clear(); }

        internal void Cancel(DriveSubject subject)
        {
            if (!queued.Remove(subject)) return;
            int count = pending.Count;
            for (int i = 0; i < count; i++)
            {
                IFleetDeploymentHost host = pending.Dequeue();
                if (host.DeploymentIdentity != subject) pending.Enqueue(host);
            }
        }
    }

    internal sealed class ShuttleDeploymentHost : IFleetDeploymentHost
    {
        private readonly UniverseManager universe;
        private readonly Verse.Building body;
        private readonly FleetEventEnvelope cause;
        internal ShuttleDeploymentHost(UniverseManager universe, Verse.Building body,
            FleetEventEnvelope cause = default)
        { this.universe = universe; this.body = body; this.cause = cause; }
        public DriveSubject DeploymentIdentity =>
            body?.TryGetComp<CompSpaceShuttle>()?.Vessel.Identity ?? default;
        public bool CreatesMapOnDeploy => true;
        public bool TryDeploy()
        {
            if (body?.Spawned != true || body.Destroyed) return false;
            return universe.ShipTransitions.RequestDeparture(body.TryGetComp<CompSpaceShuttle>()?.Vessel, cause, automatic: true);
        }
    }
}
