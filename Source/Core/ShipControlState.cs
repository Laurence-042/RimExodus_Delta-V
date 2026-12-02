using UnityEngine;
using Verse;

namespace DeltaV
{
    public enum ShipControlMode : byte { Automatic, Manual }

    internal enum PlayerAutoTaskKind : byte
    {
        Drift,
        Sync,
        Combat,
        Navigate,
        SoftDock,
        Fleet
    }

    internal sealed class PlayerNavigationTarget : IExposable
    {
        internal Vector3 Position;
        internal float Angle;
        internal int ReferenceObjectId;
        internal Vector2 ReferenceOffset;
        internal bool LongRange;
        internal bool TranslationOnly;
        internal bool Moving => ReferenceObjectId > 0;

        internal PlayerNavigationTarget(Vector3 position, float angle,
            int referenceObjectId = 0, Vector2 referenceOffset = default)
            : this(position, angle, referenceObjectId, referenceOffset, false)
        {
        }

        internal PlayerNavigationTarget(Vector3 position, float angle,
            int referenceObjectId, Vector2 referenceOffset, bool longRange)
            : this(position, angle, referenceObjectId, referenceOffset, longRange, false)
        {
        }

        internal PlayerNavigationTarget(Vector3 position, float angle,
            int referenceObjectId, Vector2 referenceOffset, bool longRange,
            bool translationOnly)
        {
            Position = position;
            Angle = SpaceTransform.WrapAngle(angle);
            ReferenceObjectId = referenceObjectId;
            ReferenceOffset = referenceOffset;
            LongRange = longRange;
            TranslationOnly = translationOnly;
        }

        public PlayerNavigationTarget() { }

        public void ExposeData()
        {
            Scribe_Values.Look(ref Position, "position");
            Scribe_Values.Look(ref Angle, "angle");
            Scribe_Values.Look(ref ReferenceObjectId, "referenceObjectId");
            Scribe_Values.Look(ref ReferenceOffset, "referenceOffset");
            Scribe_Values.Look(ref LongRange, "longRange");
            Scribe_Values.Look(ref TranslationOnly, "translationOnly");
        }

        internal bool Valid(UniverseManager universe, DriveSubject owner)
        {
            if (!Moving) return true;
            SpaceObject reference = universe.ObjectById(ReferenceObjectId);
            return reference != null && reference.objectId != owner.Resolve(universe)?.objectId
                && !reference.IsTransient && !reference.IsScattered;
        }

        internal SpacePose Reference(UniverseManager universe)
        {
            if (!Moving) return new SpacePose(Position, Angle);
            SpaceObject host = universe.ObjectById(ReferenceObjectId);
            if (TranslationOnly)
            {
                // Star-map perimeter anchors follow the target origin's translation but
                // never its spin. A rigid local point would orbit a rotating target and,
                // after arrival, leave the ship with tangential velocity but no centripetal
                // control. Position is the target origin at confirmation; the offset is
                // stored in that tangent frame and transported with the moving origin.
                Vector2 offset = SpaceTransform.TransportTangent(ReferenceOffset,
                    Position, host.pose.position);
                Vector3 point = OrbitSphere.Move(host.pose.position, offset);
                return new SpacePose(point, Angle)
                {
                    velocity = SpaceTransform.TransportVelocity(host.pose, point),
                    angularVelocity = 0f
                };
            }
            SpacePose pose = SpaceTransform.RigidPointPose(host.pose, ReferenceOffset, 0f);
            pose.angle = Angle; // The dragged heading stays absolute as the host rotates.
            pose.angularVelocity = 0f;
            return pose;
        }
    }

    public sealed class ShipControlState : IExposable
    {
        public ShipControlMode controlMode;
        internal PlayerAutoTaskKind task;
        internal SyncTarget syncTarget;
        internal PlayerNavigationTarget navigationTarget;
        internal SoftDockTarget softDockTarget;
        public bool collisionAvoidance = true;
        internal int Revision { get; private set; }

        internal void Select(PlayerAutoTaskKind next, PlayerNavigationTarget navigation = default,
            SyncTarget sync = null, SoftDockTarget dock = null)
        {
            Revision++;
            task = next;
            navigationTarget = next == PlayerAutoTaskKind.Navigate ? navigation : default;
            syncTarget = next == PlayerAutoTaskKind.Sync ? sync : null;
            softDockTarget = next == PlayerAutoTaskKind.SoftDock ? dock : null;
        }

        internal bool End(PlayerAutoTaskKind expected)
        {
            if (task != expected) return false;
            Select(PlayerAutoTaskKind.Drift);
            return true;
        }

        internal void ValidateLoadedTargets(UniverseManager universe)
        {
            bool missing = task switch
            {
                PlayerAutoTaskKind.Sync => syncTarget == null || universe.ObjectById(syncTarget.hostId) == null,
                PlayerAutoTaskKind.Navigate => navigationTarget == null || navigationTarget.Moving
                    && universe.ObjectById(navigationTarget.ReferenceObjectId) == null,
                PlayerAutoTaskKind.SoftDock => softDockTarget == null || !universe.SoftDockEnabled
                    || universe.ObjectById(softDockTarget.targetObjectId) == null,
                _ => false
            };
            if (missing) Select(PlayerAutoTaskKind.Drift);
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref controlMode, "controlMode", ShipControlMode.Automatic);
            Scribe_Values.Look(ref task, "task", PlayerAutoTaskKind.Drift);
            Scribe_Values.Look(ref collisionAvoidance, "collisionAvoidance", true);
            if (task == PlayerAutoTaskKind.Sync) Scribe_Deep.Look(ref syncTarget, "syncTarget");
            if (task == PlayerAutoTaskKind.Navigate) Scribe_Deep.Look(ref navigationTarget, "navigationTarget");
            if (task == PlayerAutoTaskKind.SoftDock) Scribe_Deep.Look(ref softDockTarget, "softDockTarget");
        }
    }

    internal sealed class SyncTarget : IExposable
    {
        internal int hostId;
        internal float relativeAngle;
        public void ExposeData()
        {
            Scribe_Values.Look(ref hostId, "hostId");
            Scribe_Values.Look(ref relativeAngle, "relativeAngle");
        }
    }

    internal sealed class SoftDockTarget : IExposable
    {
        internal int sourcePortId, targetPortId, targetObjectId;
        public void ExposeData()
        {
            Scribe_Values.Look(ref sourcePortId, "sourcePortId");
            Scribe_Values.Look(ref targetPortId, "targetPortId");
            Scribe_Values.Look(ref targetObjectId, "targetObjectId");
        }
    }
}
