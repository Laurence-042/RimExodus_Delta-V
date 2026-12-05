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
        protected override ShuttleShip CreateVessel() => new EscortDroneShip(this);
        private System.Func<SpacePose, SpacePose> returnReference;
        private bool recoveryQueued;
        internal CompDroneHangar Home => Current.Game?.GetComponent<UniverseManager>()?.FleetDrones.HomeOf((Building)parent);
        internal void DetachFromHangar()
        {
            fleetCommand.BindPolicy(new FleetPolicy { Graph = fleetCommand.behavior }, false);
        }
        internal void Deploy()
        {
            Vessel.Control.controlMode = ShipControlMode.Automatic;
            Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            Vessel.Combat.fireControlMode = ShipFireControlMode.Automatic;
            Vessel.Combat.weaponsArmed = true;
            parent.GetComp<CompSpaceWeapon>().InitializeMountSettings();
        }
        private void CancelReturn(UniverseManager universe)
        {
            if (returnReference != null) universe.Autopilot.DetachReference(Vessel.Identity, returnReference);
            returnReference = null;
            recoveryQueued = false;
        }

        private void ReturnToHangar(UniverseManager universe)
        {
            var hangar = Home;
            var own = universe.FrameForShip(Vessel);
            if (own == null || hangar?.parent.Spawned != true
                || universe.FrameForShip(hangar.Carrier) == null)
            {
                CancelReturn(universe);
                return;
            }
            if (recoveryQueued || returnReference != null
                && universe.Autopilot.IsFollowing(Vessel.Identity, returnReference)) return;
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
                    if (returnReference != Reference) return;
                    recoveryQueued = false;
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
        }

        private sealed class EscortDroneShip : ShuttleShip
        {
            private readonly CompEscortDrone drone;
            internal EscortDroneShip(CompEscortDrone drone) : base(drone) { this.drone = drone; }

            internal override bool TakeImmediateDockOrder(UniverseManager universe, ShipController controller)
            {
                if (!universe.FleetDrones.HasBerth((Building)Anchor)) return false;
                universe.HardDocking.CancelFleetOrder(this);
                if (FleetCommand.nodeFacts != null) FleetCommand.nodeFacts.dockObjectId = 0;
                universe.FleetPlanner.Clear(Identity);
                universe.FleetFormation.Release(Identity);
                if (controller is NpcShipController npc) npc.SetCombatReady(false);
                else controller.AutoManeuver.Clear(this);
                drone.ReturnToHangar(universe);
                return true;
            }

            internal override void CancelImmediateDockOrder(UniverseManager universe) => drone.CancelReturn(universe);
        }
        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            fleetCommand.BindPolicy(null, false);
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
