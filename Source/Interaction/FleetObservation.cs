using System.Collections.Generic;

namespace DeltaV
{
    internal sealed class FleetObservation
    {
        internal ShipBase Leader;
        internal SpaceObject Own;
        internal CombatTarget Target;
        internal readonly List<ShipBase> Members = new();

        internal static FleetObservation Build(UniverseManager universe, ShipBase leader,
            CombatTarget target, IEnumerable<ShipBase> coordinatingMembers)
        {
            var result = new FleetObservation
            {
                Leader = leader,
                Own = universe.FrameOf(leader.Map),
                Target = target
            };
            foreach (ShipBase member in coordinatingMembers)
                if (member.IsValid) result.Members.Add(member);
            return result;
        }
    }
}
