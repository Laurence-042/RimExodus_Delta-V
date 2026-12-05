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
    /// Tracks registered hangar berths and schedules deployments.
    /// Mapless hosts may all deploy in one tick; map-creating launches are
    /// staggered solely to avoid a one-frame generation spike.
    /// </summary>
    internal sealed class FleetDroneService
    {
        private readonly Queue<IFleetDeploymentHost> pending = new();
        private readonly HashSet<DriveSubject> queued = new();
        private readonly Dictionary<int, CompDroneHangar> hangars = new();
        // A berth survives a temporary despawn without retaining either unloaded map.
        private readonly Dictionary<int, int> homes = new();
        internal bool HasBerth(Building body) => body != null && homes.ContainsKey(body.thingIDNumber);
        internal CompDroneHangar HomeOf(Building body) =>
            body != null && homes.TryGetValue(body.thingIDNumber, out int id)
            && hangars.TryGetValue(id, out var hangar) ? hangar : null;

        internal void Register(CompDroneHangar hangar)
        {
            int id = hangar.parent.thingIDNumber;
            hangars[id] = hangar;
            foreach (var berth in hangar.Berths)
            {
                if (berth.body is not { Destroyed: false } body) continue;
                homes[body.thingIDNumber] = id;
                body.GetComp<CompEscortDrone>().fleetCommand.BindPolicy(hangar.Policy, true);
            }
        }

        internal void Forget(CompDroneHangar hangar, Building body)
        {
            if (body != null && homes.TryGetValue(body.thingIDNumber, out int id)
                && id == hangar.parent.thingIDNumber) homes.Remove(body.thingIDNumber);
        }

        internal void Unregister(CompDroneHangar hangar)
        {
            int id = hangar.parent.thingIDNumber;
            if (hangars.TryGetValue(id, out var current) && current == hangar) hangars.Remove(id);
        }

        internal void Remove(CompDroneHangar hangar)
        {
            Unregister(hangar);
            foreach (var berth in hangar.Berths) Forget(hangar, berth.body);
        }
        internal IEnumerable<CompDroneHangar> HangarsOf(DriveSubject carrier)
        {
            foreach (var hangar in hangars.Values)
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

        internal void Reset() { pending.Clear(); queued.Clear(); homes.Clear(); hangars.Clear(); }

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
