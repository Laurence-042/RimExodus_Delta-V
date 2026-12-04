using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed class BomberAttackPlanner : ShipAttackPlanner
    {
        private readonly UniverseManager universe;
        private readonly DriveSubject subject;
        private bool crossing;

        internal BomberAttackPlanner(UniverseManager universe, DriveSubject subject)
        {
            this.universe = universe;
            this.subject = subject;
        }

        internal override void Reset() => crossing = false;

        internal override bool Plan(SpaceObject own, SpacePose target, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent)
        {
            intent = default;
            var ship = ShipRegistry.ShipByIdentity(subject);
            if (ship?.IsValid != true || drive == null) return false;
            var drone = ship.Anchor.TryGetComp<CompEscortDrone>();
            var carrier = drone?.Home?.Carrier;
            if (carrier?.IsValid != true) return false;
            var weapon = ship.Anchor.TryGetComp<CompSpaceWeapon>();
            if (weapon == null) return false;

            using var previews = drive.ReusePreviews();
            var offset = OrbitSphere.Offset(target.position, own.pose.position);
            var near = OrbitSphere.Offset(target.position, ShipRegistry.ShipPose(carrier).position);
            float bearing = Mathf.Atan2(near.y, near.x);
            float phase = SpaceTransform.WrapAngle(Mathf.Atan2(offset.y, offset.x) - bearing);
            int side = (subject.key & 1) == 0 ? 1 : -1;
            var peers = universe.Fleets.Children(carrier.Identity)
                .Where(id => (id.key & 1) == (subject.key & 1)
                    && ShipRegistry.ShipByIdentity(id)?.Anchor?.TryGetComp<CompEscortDrone>() != null)
                .OrderBy(id => id.key).ToList();
            int rank = peers.FindIndex(id => id == subject);
            float sweep = .2f + .9f * (rank + 1f) / (peers.Count + 1f);
            // Stay on the carrier-facing arc. The inward radius leaves room for the hull.
            float radius = Mathf.Max(4f, clearance - 8f + weapon.EffectiveRange * .3f);
            if (offset.magnitude < radius + 5f && side * phase > sweep * .65f) crossing = true;
            if (side * phase < -sweep * .75f) crossing = false;
            var action = new CombatManeuverIntent
            {
                distance = radius,
                heading = -ship.FrameAngle,
                bearing = bearing + side * (crossing ? -sweep : sweep)
            };
            intent = CombatFlightPlanner.Plan(own.pose, target, action, drive, Find.TickManager.TicksGame);
            return true;
        }
    }
}
