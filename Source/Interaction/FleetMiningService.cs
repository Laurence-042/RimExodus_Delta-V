using System.Collections.Generic;
using System.Linq;
using Verse;

namespace DeltaV
{
    /// <summary>Event-driven mining target ownership; no daily-task polling or leader allocation.</summary>
    internal sealed class FleetMiningService
    {
        private readonly UniverseManager universe;
        private readonly Dictionary<int, DriveSubject> reservations = new();
        private readonly Dictionary<DriveSubject, TargetSelection> bySubject = new();
        private readonly Dictionary<DriveSubject, CollectionContext> collectionBySubject = new();
        private List<SpaceObject> candidateCache;

        private sealed class TargetSelection
        {
            internal int ObjectId;
            internal bool Reserved;
        }

        private sealed class CollectionContext
        {
            internal SpaceCargoFilter Filter;
            internal int CenterObjectId;
            internal float MaximumDistance;
        }

        internal FleetMiningService(UniverseManager universe) { this.universe = universe; }

        internal SpaceObject Acquire(ShipBase ship, SpaceObjectFilter filter, SpaceObject center,
            float maximumDistance, bool reserve = true)
        {
            filter ??= new SpaceObjectFilter();
            if (bySubject.TryGetValue(ship.Identity, out TargetSelection currentSelection))
            {
                SpaceObject current = universe.ObjectById(currentSelection.ObjectId);
                if (current != null && currentSelection.Reserved == reserve
                    && filter.Matches(current, universe.FrameOf(ship.Map), ship.Faction)
                    && (center == null || maximumDistance <= 0f
                        || OrbitSphere.ArcCells(center.pose.position, current.pose.position) <= maximumDistance))
                    return current;
                Release(ship.Identity);
            }
            SpaceObject own = universe.FrameOf(ship.Map);
            SpaceObject selected = Candidates().Where(candidate =>
                    filter.Matches(candidate, own, ship.Faction)
                    && (!reserve || !reservations.TryGetValue(candidate.objectId, out DriveSubject owner)
                        || owner == ship.Identity)
                    && (center == null || maximumDistance <= 0f
                        || OrbitSphere.ArcCells(center.pose.position, candidate.pose.position) <= maximumDistance))
                .OrderBy(candidate => OrbitSphere.ArcCells(own.pose.position, candidate.pose.position))
                .FirstOrDefault();
            if (selected != null)
            {
                if (reserve) reservations[selected.objectId] = ship.Identity;
                bySubject[ship.Identity] = new TargetSelection
                    { ObjectId = selected.objectId, Reserved = reserve };
            }
            return selected;
        }

        internal void SetCollection(DriveSubject subject, SpaceCargoFilter filter,
            SpaceObject center, float maximumDistance)
        {
            collectionBySubject[subject] = new CollectionContext
            {
                Filter = filter ?? new SpaceCargoFilter(),
                CenterObjectId = center?.objectId ?? 0,
                MaximumDistance = maximumDistance
            };
        }

        internal void ReleaseCollection(DriveSubject subject) => collectionBySubject.Remove(subject);

        internal bool AllowsCollection(DriveSubject subject, SpaceObject cargo)
        {
            if (!collectionBySubject.TryGetValue(subject, out CollectionContext context)) return true;
            if (cargo?.Payload?.Entity is not Thing thing) return false;
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (!context.Filter.Allows(thing, ship?.Faction)) return false;
            SpaceObject center = context.CenterObjectId > 0
                ? universe.ObjectById(context.CenterObjectId) : null;
            if (context.MaximumDistance > 0f && center == null) return false;
            return context.MaximumDistance <= 0f || center == null
                || OrbitSphere.ArcCells(center.pose.position, cargo.pose.position) <= context.MaximumDistance;
        }

        internal bool TryGetCollectionTarget(DriveSubject subject, out SpaceObject target)
        {
            target = null;
            if (!collectionBySubject.ContainsKey(subject)
                || !bySubject.TryGetValue(subject, out TargetSelection selection)) return false;
            target = universe.ObjectById(selection.ObjectId);
            return target != null;
        }

        private IEnumerable<SpaceObject> Candidates() => candidateCache ??=
            universe.objects.Where(candidate => candidate != null && !candidate.IsTransient).ToList();

        internal void Invalidate() => candidateCache = null;

        internal void Release(DriveSubject subject)
        {
            if (!bySubject.TryGetValue(subject, out TargetSelection selection)) return;
            bySubject.Remove(subject);
            if (selection.Reserved
                && reservations.TryGetValue(selection.ObjectId, out DriveSubject owner)
                && owner == subject)
                reservations.Remove(selection.ObjectId);
        }

        internal void Reset()
        {
            reservations.Clear();
            bySubject.Clear();
            collectionBySubject.Clear();
            candidateCache = null;
        }
    }
}
