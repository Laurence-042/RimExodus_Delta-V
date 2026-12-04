using Verse;

namespace DeltaV
{
    public sealed class CompProperties_EscortDrone : CompProperties_SpaceShuttle
    {
        public CompProperties_EscortDrone() { compClass = typeof(CompEscortDrone); }
    }

    public sealed class CompEscortDrone : CompSpaceShuttle, ISpaceWeaponFireGate
    {
        internal const string BehaviorPath = "Drones/CombatDrone.xml";
        private Building home;
        private HeavyDroneSortie sortie = new();
        internal CompDroneHangar Home => home?.GetComp<CompDroneHangar>();
        internal HeavyDroneSortie Sortie => sortie;
        internal void Deploy(Building hangar)
        {
            home = hangar;
            sortie = new HeavyDroneSortie();
            Vessel.Control.controlMode = ShipControlMode.Automatic;
            Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            Vessel.Combat.fireControlMode = ShipFireControlMode.Automatic;
            Vessel.Combat.weaponsArmed = true;
            parent.GetComp<CompSpaceWeapon>().InitializeMountSettings();
        }
        internal void Recall() => sortie.Recall();
        public bool CanFire(SpaceWeaponShot shot) => sortie.Dropping;
        public override void CompTick()
        {
            base.CompTick();
            if (home != null && parent.Spawned) sortie.Tick(Current.Game.GetComponent<UniverseManager>(), this);
        }
        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_References.Look(ref home, "homeHangar");
            Scribe_Deep.Look(ref sortie, "heavySortie");
            if (Scribe.mode == LoadSaveMode.PostLoadInit) sortie ??= new HeavyDroneSortie();
        }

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
