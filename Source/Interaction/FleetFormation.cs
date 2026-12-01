using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal static class FleetFormation
    {
        internal const float VelocityDeadZone = .08f;
        internal const float TurnRate = 2.0943952f; // 120 degrees per second.

        internal static List<Vector2> Slots(FleetFollowLayout layout, int count, float spacing)
        {
            if (layout == FleetFollowLayout.Ring) return RingSlots(count, spacing);
            var result = new List<Vector2>(Math.Max(0, count));
            for (int index = 0; index < count; index++)
            {
                int rank = index / 2 + 1;
                float side = index % 2 == 0 ? -1f : 1f;
                Vector2 slot = layout switch
                {
                    FleetFollowLayout.LineAbreast => new Vector2(0f, side * rank),
                    FleetFollowLayout.Column => new Vector2(-(index + 1), 0f),
                    _ => new Vector2(-rank, side * rank * .7f),
                };
                result.Add(slot * spacing);
            }
            return result;
        }

        private static List<Vector2> RingSlots(int count, float spacing)
        {
            var result = new List<Vector2>(Math.Max(0, count));
            int ring = 1;
            while (result.Count < count)
            {
                int shellCount = Math.Min(ring * 8, count - result.Count);
                for (int position = 0; position < shellCount; position++)
                {
                    float angle = position * Mathf.PI * 2f / shellCount;
                    result.Add(new Vector2(Mathf.Cos(angle), Mathf.Sin(angle))
                        * ring * spacing);
                }
                ring++;
            }
            return result;
        }

        internal static Dictionary<DriveSubject, Vector2> Assign(
            IReadOnlyList<DriveSubject> subjects, IReadOnlyList<Vector2> slots,
            Func<DriveSubject, FleetFollowRankPreference> preference)
        {
            var result = new Dictionary<DriveSubject, Vector2>();
            var available = Enumerable.Range(0, slots.Count).ToList();
            List<DriveSubject> ordered = subjects.OrderBy(subject => subject.kind)
                .ThenBy(subject => subject.key).ToList();
            Dictionary<DriveSubject, FleetFollowRankPreference> preferences = ordered
                .ToDictionary(subject => subject, preference);
            AssignPreferred(ordered.Where(subject => preferences[subject]
                == FleetFollowRankPreference.PreferFront), descending: true);
            AssignPreferred(ordered.Where(subject => preferences[subject]
                == FleetFollowRankPreference.PreferRear), descending: false);
            foreach (DriveSubject subject in ordered.Where(subject => preferences[subject]
                == FleetFollowRankPreference.Automatic))
            {
                int slot = available[0];
                available.RemoveAt(0);
                result[subject] = slots[slot];
            }
            return result;

            void AssignPreferred(IEnumerable<DriveSubject> preferred, bool descending)
            {
                foreach (DriveSubject subject in preferred)
                {
                    int slot = descending
                        ? available.OrderByDescending(candidate => slots[candidate].x)
                            .ThenBy(candidate => candidate).First()
                        : available.OrderBy(candidate => slots[candidate].x)
                            .ThenBy(candidate => candidate).First();
                    available.Remove(slot);
                    result[subject] = slots[slot];
                }
            }
        }

        internal static void AdvanceHeading(ref bool initialized, ref float heading,
            ref float angularVelocity, Vector2 velocity, float fallbackAngle, int elapsedTicks)
        {
            if (!initialized)
            {
                heading = velocity.magnitude > VelocityDeadZone
                    ? Mathf.Atan2(velocity.y, velocity.x) : fallbackAngle;
                angularVelocity = 0f;
                initialized = true;
                return;
            }
            if (velocity.magnitude <= VelocityDeadZone)
            {
                angularVelocity = 0f;
                return;
            }
            float targetHeading = Mathf.Atan2(velocity.y, velocity.x);
            float delta = SpaceTransform.WrapAngle(targetHeading - heading);
            float seconds = Math.Max(1, elapsedTicks) / 60f;
            float change = Mathf.Clamp(delta, -TurnRate * seconds, TurnRate * seconds);
            heading = SpaceTransform.WrapAngle(heading + change);
            angularVelocity = change / seconds;
        }

        internal static SpacePose ReferencePose(SpacePose leader, Vector2 slot,
            float heading, float angularVelocity)
        {
            var motion = new SpacePose(leader.position, heading)
            {
                velocity = leader.velocity,
                angularVelocity = angularVelocity
            };
            SpacePose reference = SpaceTransform.RigidPointPose(motion, slot, 0f);
            reference.angle = heading;
            reference.angularVelocity = angularVelocity;
            return reference;
        }

        internal static float Spacing(float clearance, float leaderRadius, float maximumChildRadius)
            => Mathf.Max(0f, clearance) + Mathf.Max(0f, leaderRadius)
                + Mathf.Max(0f, maximumChildRadius);

        internal static Vector2 CombatOffset(int index, int count, float radius,
            FleetTacticalRole role, FleetSidePreference side)
        {
            float sideSign = side == FleetSidePreference.Left ? 1f
                : side == FleetSidePreference.Right ? -1f : index % 2 == 0 ? 1f : -1f;
            float depth = role == FleetTacticalRole.RearGuard || role == FleetTacticalRole.Reserve
                ? -1.4f : role == FleetTacticalRole.Flanker ? .2f : -.6f;
            float lateral = (1f + index / 2f) * sideSign;
            return new Vector2(depth, lateral).normalized * radius;
        }
    }

    /// <summary>
    /// Rebuildable ordinary-follow references. One leader heading is sampled per game tick;
    /// followers consume that shared motion frame instead of the leader hull's rotation.
    /// </summary>
    internal sealed class FleetFormationService
    {
        private sealed class LeaderFrame
        {
            internal bool initialized;
            internal int headingTick = -1;
            internal int assignmentTick = -1;
            internal float heading;
            internal float angularVelocity;
            internal readonly Dictionary<DriveSubject, Vector2> slots = new();
        }

        private sealed class FollowOrder
        {
            internal DriveSubject subject;
            internal DriveSubject leader;
            internal Func<SpacePose, SpacePose> reference;
        }

        private readonly UniverseManager universe;
        private readonly Dictionary<DriveSubject, LeaderFrame> leaders = new();
        private readonly Dictionary<DriveSubject, FollowOrder> orders = new();

        internal FleetFormationService(UniverseManager universe) { this.universe = universe; }

        internal bool Follow(ShipBase ship, SpaceObject target)
        {
            if (ship?.IsValid != true || target == null
                || !universe.Fleets.TryGetParent(ship.Identity, out DriveSubject leader)) return false;
            ShipBase leaderShip = ShipRegistry.ShipByIdentity(leader);
            if (!leaderShip.IsValid || universe.Fleets.ContainerFor(leader) != target) return false;
            LeaderFrame frame = Frame(leader);
            PrepareAssignments(leader, leaderShip, frame);
            if (!frame.slots.ContainsKey(ship.Identity)) return false;
            if (!orders.TryGetValue(ship.Identity, out FollowOrder order)
                || order.leader != leader)
            {
                order = new FollowOrder
                {
                    subject = ship.Identity,
                    leader = leader
                };
                FollowOrder captured = order;
                order.reference = _ => Reference(captured);
                orders[ship.Identity] = order;
            }
            if (universe.Autopilot.IsFollowing(ship.Identity, order.reference)) return true;
            universe.Autopilot.FollowReference(ship.Identity, order.reference, false,
                () => Valid(order), () => orders.Remove(ship.Identity));
            return universe.Autopilot.IsFollowing(ship.Identity, order.reference);
        }

        internal void Release(DriveSubject subject)
        {
            if (!orders.Remove(subject, out FollowOrder order)) return;
            universe.Autopilot.DetachReference(subject, order.reference);
        }

        internal void Reset()
        {
            foreach (FollowOrder order in orders.Values.ToList())
                universe.Autopilot.DetachReference(order.subject, order.reference);
            leaders.Clear();
            orders.Clear();
        }

        private LeaderFrame Frame(DriveSubject leader)
        {
            if (!leaders.TryGetValue(leader, out LeaderFrame frame))
                leaders.Add(leader, frame = new LeaderFrame());
            return frame;
        }

        private void PrepareAssignments(DriveSubject leader, ShipBase leaderShip, LeaderFrame frame)
        {
            int now = Find.TickManager?.TicksGame ?? 0;
            if (frame.assignmentTick == now) return;
            frame.assignmentTick = now;
            IReadOnlyList<DriveSubject> children = universe.Fleets.Children(leader);
            FleetCommandState leaderState = universe.Fleets.StateFor(leader);
            float maximumChildRadius = 0f;
            foreach (DriveSubject child in children)
            {
                ShipBase childShip = ShipRegistry.ShipByIdentity(child);
                if (childShip.IsValid && childShip.Identity != leader)
                    maximumChildRadius = Mathf.Max(maximumChildRadius,
                        ShipFireControl.HullRadius(childShip));
            }
            float spacing = FleetFormation.Spacing(leaderState?.followSpacing ?? 8f,
                ShipFireControl.HullRadius(leaderShip), maximumChildRadius);
            List<Vector2> slots = FleetFormation.Slots(
                leaderState?.followLayout ?? FleetFollowLayout.Wedge, children.Count, spacing);
            Dictionary<DriveSubject, Vector2> assigned = FleetFormation.Assign(children, slots,
                child => universe.Fleets.StateFor(child)?.followRankPreference
                    ?? FleetFollowRankPreference.Automatic);
            frame.slots.Clear();
            foreach (KeyValuePair<DriveSubject, Vector2> pair in assigned)
                frame.slots.Add(pair.Key, pair.Value);
        }

        private SpacePose Reference(FollowOrder order)
        {
            ShipBase leaderShip = ShipRegistry.ShipByIdentity(order.leader);
            if (!leaderShip.IsValid || !leaders.TryGetValue(order.leader, out LeaderFrame frame)
                || !frame.slots.TryGetValue(order.subject, out Vector2 slot))
                return ShipRegistry.ShipByIdentity(order.subject) is ShipBase own && own.IsValid
                    ? ShipRegistry.ShipPose(own) : default;
            SpacePose leaderPose = ShipRegistry.ShipPose(leaderShip);
            UpdateHeading(leaderPose, frame);
            return FleetFormation.ReferencePose(leaderPose, slot,
                frame.heading, frame.angularVelocity);
        }

        private void UpdateHeading(SpacePose leaderPose, LeaderFrame frame)
        {
            int now = Find.TickManager?.TicksGame ?? 0;
            if (frame.headingTick == now) return;
            int elapsed = frame.headingTick < 0 ? 1 : Math.Max(1, now - frame.headingTick);
            frame.headingTick = now;
            FleetFormation.AdvanceHeading(ref frame.initialized, ref frame.heading,
                ref frame.angularVelocity, leaderPose.velocity, leaderPose.angle, elapsed);
        }

        private bool Valid(FollowOrder order)
        {
            if (!universe.Fleets.TryGetParent(order.subject, out DriveSubject leader)
                || leader != order.leader) return false;
            ShipBase leaderShip = ShipRegistry.ShipByIdentity(order.leader);
            SpaceObject target = leaderShip.IsValid ? universe.Fleets.ContainerFor(order.leader) : null;
            return target != null && !target.IsTransient && !target.IsScattered
                && order.subject.Resolve(universe) is SpaceObject own && own != target;
        }
    }
}
