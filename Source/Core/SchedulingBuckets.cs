using System.Collections.Generic;
using RimWorld;

namespace DeltaV
{
    /// <summary>
    /// Per-tick target buckets over the scheduling snapshot. Passive targets (ships,
    /// structures) are always legal; active colliders (missiles) are only legal when the
    /// projectile does not skip non-hostile ones, or after a shield redirect. This removes
    /// the per-pair hostility check and the same-faction missile scan.
    /// </summary>
    internal sealed class SchedulingBuckets
    {
        private readonly List<int> passive = new List<int>();
        private readonly List<int> active = new List<int>();
        private readonly List<int> activeNoFaction = new List<int>();
        private readonly Dictionary<Faction, List<int>> activeByFaction =
            new Dictionary<Faction, List<int>>();
        private readonly List<List<int>> pool = new List<List<int>>();

        internal List<int> Passive => passive;
        internal List<int> Active => active;
        internal List<int> ActiveNoFaction => activeNoFaction;
        internal Dictionary<Faction, List<int>> ActiveByFaction => activeByFaction;

        internal void Build(IReadOnlyList<SpaceCollision.SchedulingTarget> targets)
        {
            passive.Clear();
            active.Clear();
            activeNoFaction.Clear();
            foreach (List<int> list in activeByFaction.Values)
            {
                list.Clear();
                pool.Add(list);
            }
            activeByFaction.Clear();
            for (int i = 0; i < targets.Count; i++)
            {
                SpaceCollision.SchedulingTarget target = targets[i];
                if (!target.activeCollider)
                {
                    passive.Add(i);
                    continue;
                }
                active.Add(i);
                if (target.faction == null)
                {
                    activeNoFaction.Add(i);
                    continue;
                }
                if (!activeByFaction.TryGetValue(target.faction, out List<int> list))
                {
                    list = pool.Count > 0 ? pool[pool.Count - 1] : new List<int>(8);
                    if (pool.Count > 0) pool.RemoveAt(pool.Count - 1);
                    activeByFaction[target.faction] = list;
                }
                list.Add(i);
            }
        }

        internal void Reset()
        {
            passive.Clear();
            active.Clear();
            activeNoFaction.Clear();
            foreach (List<int> list in activeByFaction.Values) list.Clear();
            activeByFaction.Clear();
        }
    }
}
