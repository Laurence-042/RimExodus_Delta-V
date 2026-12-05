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
        private const float RecoveryDistance = 2f;
        private const float RecoverySpeed = 2f;
        internal override bool SynchronizesFleetAim => false;
        private Building home;
        private System.Func<SpacePose, SpacePose> returnReference;
        private bool recoveryQueued;
        internal CompDroneHangar Home => home?.GetComp<CompDroneHangar>();
        internal void BindToHangar(CompDroneHangar hangar)
        {
            home = (Building)hangar.parent;
            fleetCommand.BindPolicy(hangar.Policy, true);
            fleetCommand.activeStateId = hangar.Policy.Graph.InitialStateId;
            fleetCommand.nodeFacts = null;
            fleetCommand.Touch();
        }
        internal void DetachFromHangar()
        {
            fleetCommand.BindPolicy(new FleetPolicy { Graph = fleetCommand.behavior }, false);
            home = null;
        }
        internal void Deploy()
        {
            Vessel.Control.controlMode = ShipControlMode.Automatic;
            Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            Vessel.Combat.fireControlMode = ShipFireControlMode.Automatic;
            Vessel.Combat.weaponsArmed = true;
            parent.GetComp<CompSpaceWeapon>().InitializeMountSettings();
        }
        internal void CancelReturn(UniverseManager universe)
        {
            if (returnReference != null) universe.Autopilot.DetachReference(Vessel.Identity, returnReference);
            returnReference = null;
        }

        internal bool ReturnToHangar(UniverseManager universe)
        {
            var hangar = Home;
            var own = universe.FrameForShip(Vessel);
            if (own == null || hangar?.parent.Spawned != true
                || universe.FrameForShip(hangar.Carrier) == null) return false;
            if (recoveryQueued || returnReference != null
                && universe.Autopilot.IsFollowing(Vessel.Identity, returnReference)) return true;
            int representation = own.RepresentationVersion;
            bool Valid() => parent.Spawned && Home == hangar && hangar.parent.Spawned
                && universe.FrameForShip(Vessel) == own && own.RepresentationVersion == representation
                && universe.FrameForShip(hangar.Carrier) != null
                && ShipControlService.FleetSelected(Vessel)
                && Vessel.FleetCommand.behavior?.State(Vessel.FleetCommand.activeStateId)?.config.docking
                    == FleetDockingMode.DockImmediately;
            SpacePose Reference(SpacePose current) => hangar.PortPose(universe.FrameForShip(hangar.Carrier));
            void Arrived()
            {
                recoveryQueued = true;
                universe.QueueMapTransition(() =>
                {
                    recoveryQueued = false;
                    if (returnReference != Reference) return;
                    returnReference = null;
                    if (!Valid()) return;
                    var port = Reference(own.pose);
                    if (ShipAutopilot.WithinArrivalTolerance(OrbitSphere.Offset(port.position, own.pose.position),
                        SpaceTransform.TransportVelocity(own.pose, port.position) - port.velocity,
                        RecoveryDistance, RecoverySpeed))
                        hangar.Recover((Building)parent);
                });
            }
            returnReference = Reference;
            var planner = universe.Controls.For(Vessel).AutoManeuver.PlannerFor(Vessel);
            planner.ResetReturn();
            universe.Autopilot.NavigateToReference(Vessel.Identity, Reference, Valid, Arrived,
                _ => { if (returnReference == Reference) returnReference = null; },
                arrivalVelocityTolerance: RecoverySpeed, arrivalPositionTolerance: RecoveryDistance,
                trajectoryPlanner: planner.PlanReturn, trajectoryEnded: planner.ResetReturn);
            return true;
        }
        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_References.Look(ref home, "homeHangar");
            if (Scribe.mode == LoadSaveMode.PostLoadInit && Home is { } hangar)
                fleetCommand.BindPolicy(hangar.Policy, true);
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            if (home != null) DetachFromHangar();
            base.PostDestroy(mode, previousMap);
        }

        // Make initializes a new hull. Spawning also happens during transfers and load.
        public override void PostPostMake()
        {
            base.PostPostMake();
            InstallBehavior(BehaviorPath);
            Vessel.Combat.weaponsArmed = true;
        }

        internal void InstallBehavior(string path) =>
            FleetCommandService.InstallPolicy(Vessel.FleetCommand, FleetBehaviorGraphFile.LoadRelative(path).graph);
    }
}
