using System;

namespace DeltaV
{
    internal enum ShipControlSource
    {
        Player,
        Npc
    }

    /// <summary>
    /// Per-identity combat runtime. Player and NPC controllers are authority and decision
    /// entry points over this single state; neither entry point owns a second fire-control
    /// or maneuver pipeline.
    /// </summary>
    internal sealed class ShipControlRuntime : IDisposable
    {
        private readonly UniverseManager universe;
        private ShipStructure loadoutState;
        private IDisposable loadoutSubscription;

        internal readonly DriveSubject OwnerId;
        internal readonly ShipFireControl FireControl;
        internal readonly ShipAutoManeuverControl AutoManeuver;
        internal ShipBase Vessel { get; private set; }
        internal bool CollisionAvoidanceEnabled => universe.Controls.CollisionAvoidanceEnabled(Vessel);

        internal ShipControlRuntime(UniverseManager universe, DriveSubject ownerId)
        {
            this.universe = universe;
            OwnerId = ownerId;
            FireControl = new ShipFireControl(universe, ownerId);
            AutoManeuver = new ShipAutoManeuverControl(universe, ownerId);
        }

        internal void BindShip(ShipBase ship)
        {
            Vessel = ship;
            if (!ship.HasActiveRepresentation)
            {
                ReleaseLoadoutSubscription();
                return;
            }
            FireControl.PrunePointDefense(ship, force: true);
            ShipStructure state = ship.StructuralState;
            if (state == null)
            {
                ReleaseLoadoutSubscription();
                return;
            }
            if (loadoutState == state) return;
            ReleaseLoadoutSubscription();
            loadoutState = state;
            loadoutSubscription = state.Watch(ShipStructureAspect.Loadout, batch =>
            {
                foreach (ShipStructureChange change in batch.Changes)
                    if (change.After is CompSpaceWeapon weapon)
                        FireControl.WeaponParametersChanged(weapon);
            });
        }

        internal void SetCollisionAvoidanceEnabled(bool enabled)
        {
            ShipBase ship = Vessel;
            if (ship?.IsValid != true) return;
            if (!enabled && ship?.CanDisableCollisionAvoidance == false) return;
            if (CollisionAvoidanceEnabled == enabled) return;
            ship.Control.collisionAvoidance = enabled;
            universe.Controls.NotifyHullAvoidanceChanged(OwnerId);
        }

        private void ReleaseLoadoutSubscription()
        {
            loadoutSubscription?.Dispose();
            loadoutSubscription = null;
            loadoutState = null;
        }

        public void Dispose()
        {
            ReleaseLoadoutSubscription();
            FireControl.Dispose();
        }
    }

    /// <summary>
    /// Stable controller pair for one ship identity. The active source is the sole decision
    /// and combat-tick provider; the dormant controller remains available for authority or
    /// future task routing without duplicating the expensive runtime.
    /// </summary>
    internal sealed class ShipControlSlot : IDisposable
    {
        private readonly UniverseManager universe;
        internal readonly DriveSubject OwnerId;
        internal readonly ShipControlRuntime Runtime;
        internal readonly PlayerShipController Player;
        internal readonly NpcShipController Npc;
        internal FleetBehaviorRuntime FleetBehavior => universe.Fleets.BehaviorFor(OwnerId);

        internal ShipControlSource ActiveSource { get; private set; }
        internal ShipController Active => ActiveSource == ShipControlSource.Player ? Player : Npc;

        internal ShipControlSlot(UniverseManager universe, DriveSubject ownerId,
            ShipControlSource initialSource)
        {
            this.universe = universe;
            OwnerId = ownerId;
            Runtime = new ShipControlRuntime(universe, ownerId);
            Player = new PlayerShipController(universe, ownerId, Runtime);
            Npc = new NpcShipController(universe, ownerId, Runtime)
            {
                Ai = new NpcCombatAi(universe, ownerId)
            };
            ActiveSource = initialSource;
        }

        internal void BindShip(ShipBase ship)
        {
            Runtime.BindShip(ship);
            if (ship is PawnSpaceflightShip mech && mech.holder.CanBoard && Npc.Ai is not MechBoardingAi)
                Npc.Ai = new MechBoardingAi(universe, OwnerId);
            Player.BindShip(ship);
            Npc.BindShip(ship);
        }

        internal bool Activate(ShipControlSource source)
        {
            if (ActiveSource == source) return false;
            Active.Exit();
            ActiveSource = source;
            return true;
        }

        public void Dispose()
        {
            Player.EndAim("ship lost");
            Player.Exit();
            Npc.Exit();
            Runtime.Dispose();
        }
    }
}
