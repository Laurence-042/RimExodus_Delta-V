using System.Collections.Generic;
using RimWorld;

namespace DeltaV
{
    // One collision round's candidate index, owned by the projectile service. Maps
    // are never filtered by their faction: their cells may have different owners.
    internal sealed class SchedulingBuckets
    {
        internal sealed class Group
        {
            internal Faction faction;
            internal readonly List<SpaceObject> owners = new List<SpaceObject>();
        }

        internal readonly List<SpaceObject> passive = new List<SpaceObject>();
        internal readonly List<Group> active = new List<Group>();
        private readonly Dictionary<Faction, Group> byFaction = new Dictionary<Faction, Group>();
        private readonly List<Group> spare = new List<Group>();
        private Group unaffiliated;

        internal void Begin()
        {
            passive.Clear();
            foreach (Group group in active)
            {
                group.owners.Clear();
                group.faction = null;
                spare.Add(group);
            }
            active.Clear();
            byFaction.Clear();
            unaffiliated = null;
        }

        internal void Add(SpaceObject owner, bool activeCollider)
        {
            // A mapped active object can contain mixed ownership too.
            if (!activeCollider || owner.map != null) { passive.Add(owner); return; }
            Faction faction = owner.faction;
            Group group = unaffiliated;
            if (faction != null) byFaction.TryGetValue(faction, out group);
            if (group == null)
            {
                int last = spare.Count - 1;
                group = last >= 0 ? spare[last] : new Group();
                if (last >= 0) spare.RemoveAt(last);
                group.faction = faction;
                active.Add(group);
                if (faction == null) unaffiliated = group;
                else byFaction.Add(faction, group);
            }
            group.owners.Add(owner);
        }

        internal void Reset()
        {
            Begin();
            spare.Clear();
            passive.TrimExcess();
            active.TrimExcess();
        }
    }
}
