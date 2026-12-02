using Verse;

namespace DeltaV
{
    public sealed class CompProperties_EscortDrone : CompProperties_SpaceShuttle
    {
        public CompProperties_EscortDrone() { compClass = typeof(CompEscortDrone); }
    }

    public sealed class CompEscortDrone : CompSpaceShuttle
    {
        internal const string BehaviorPath = "Drones/CombatDrone.xml";

        // Make initializes a new hull. Spawning also happens during transfers and load.
        public override void PostPostMake()
        {
            base.PostPostMake();
            var graph = FleetBehaviorGraphFile.LoadRelative(BehaviorPath).graph;
            Vessel.FleetCommand.behavior = graph;
            Vessel.FleetCommand.activeStateId = graph.InitialStateId;
            Vessel.Combat.weaponsArmed = true;
        }
    }
}
