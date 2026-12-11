using System;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 飞船/POI 在统一宇宙坐标系中的刚体姿态（AGENTS §5、§8）。
    ///
    /// 宇宙坐标是球面绝对坐标（轨道层球面）：
    /// - position：球面上的单位方向向量（双精度保存，Vector3 只作即时视图）；tile 投影由 OrbitSphere
    ///   纯函数完成，不存在任何需要对齐的持久锚；
    /// - heading / motion 保存连续世界切向朝向和原点速度；angle / velocity 仅为东／北基视图。
    /// - angularVelocity 是相对平行输运帧的自旋，不是地理角度的导数。
    ///   Map 用局部平面近似球壳；换锚会重投影，质心状态由共同变换派生，不另存。
    ///
    /// </summary>
    public struct SpacePose : IExposable, IEquatable<SpacePose>
    {
        internal OrbitSphere.Direction direction;
        internal OrbitSphere.Direction heading, motion;
        public Vector3 position
        {
            get => direction.Vector;
            set
            {
                var next = new OrbitSphere.Direction(value).Normalized;
                if (direction.LengthSquared == 0d) direction = next;
                else MoveTo(next);
            }
        }
        public Vector2 velocity
        {
            get => OrbitSphere.Components(direction, motion);
            set => motion = OrbitSphere.Tangent(direction, value);
        }
        public float angle
        {
            get
            {
                if (heading.LengthSquared == 0d) return 0f;
                OrbitSphere.Basis(direction, out var east, out var north);
                return (float)Math.Atan2(OrbitSphere.Direction.Dot(heading, north),
                    OrbitSphere.Direction.Dot(heading, east));
            }
            set
            {
                OrbitSphere.Basis(direction, out var east, out var north);
                heading = east * Math.Cos(value) + north * Math.Sin(value);
            }
        }
        internal double spin;
        public float angularVelocity { get => (float)spin; set => spin = value; }

        public bool Equals(SpacePose other) => direction.Equals(other.direction) && heading.Equals(other.heading)
            && motion.Equals(other.motion) && spin == other.spin;
        public override bool Equals(object value) => value is SpacePose other && Equals(other);
        public override int GetHashCode()
        { unchecked { return ((direction.GetHashCode() * 397 ^ heading.GetHashCode()) * 397
            ^ motion.GetHashCode()) * 397 ^ spin.GetHashCode(); } }

        internal OrbitSphere.Direction Forward
        {
            get
            {
                if (heading.LengthSquared == 0d)
                {
                    OrbitSphere.Basis(direction, out var east, out _);
                    return east;
                }
                return (heading - direction * OrbitSphere.Direction.Dot(heading, direction)).Normalized;
            }
        }

        internal void RotateHeading(double radians)
        {
            var forward = Forward;
            heading = forward * Math.Cos(radians)
                + OrbitSphere.Direction.Cross(forward, direction) * Math.Sin(radians);
        }

        internal void MoveTo(OrbitSphere.Direction next)
        {
            next = next.Normalized;
            heading = OrbitSphere.Transport(Forward, direction, next);
            motion = OrbitSphere.Transport(motion, direction, next);
            direction = next;
        }

        internal void Advance(float seconds)
        {
            double speed = Math.Sqrt(motion.LengthSquared);
            if (OrbitSphere.Valid && speed > 0d && seconds != 0f)
            {
                double arc = speed * seconds / OrbitSphere.CellsPerRadian;
                MoveTo(direction * Math.Cos(arc) + motion * (Math.Sin(arc) / speed));
            }
            RotateHeading(spin * seconds);
        }

        public SpacePose(Vector3 position, float angle) : this(new OrbitSphere.Direction(position), angle) { }

        internal SpacePose(OrbitSphere.Direction position, float angle)
        {
            this = default;
            direction = position.Normalized;
            this.angle = angle;
            velocity = Vector2.zero;
            angularVelocity = 0f;
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref direction.x, "dirX");
            Scribe_Values.Look(ref direction.y, "dirY");
            Scribe_Values.Look(ref direction.z, "dirZ");
            Scribe_Values.Look(ref heading.x, "headingX");
            Scribe_Values.Look(ref heading.y, "headingY");
            Scribe_Values.Look(ref heading.z, "headingZ");
            Scribe_Values.Look(ref motion.x, "motionX");
            Scribe_Values.Look(ref motion.y, "motionY");
            Scribe_Values.Look(ref motion.z, "motionZ");
            Scribe_Values.Look(ref spin, "angularVelocity");
        }
    }
}
