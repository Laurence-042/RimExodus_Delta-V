using UnityEngine;

namespace DeltaV
{
    // A timed cubic in the existing spherical tangent chart. It is a reference,
    // never an alternative integrator or a persisted position.
    internal sealed class BomberFlightPath
    {
        internal readonly SpacePose start;
        internal readonly Vector2 end, endVelocity;
        internal readonly float duration;
        private readonly Vector2 c1, c2;
        private readonly float angularDecay;
        internal BomberFlightPath next;
        internal float TotalDuration => duration + (next?.TotalDuration ?? 0f);

        internal SpacePose PoseAt(float seconds)
        {
            Sample(seconds, out var p, out var v, out float a, out float w);
            return new SpacePose(p, a) { velocity = v, angularVelocity = w };
        }

        internal static BomberFlightPath Join(SpacePose start, SpacePose finish, float seconds, DriveInfo drive)
        {
            if (seconds < .1f) return null;
            float decay = Mathf.Min(1f, drive.PreviewAngular(start.angularVelocity > 0f ? -1 : 1)
                * .8f / Mathf.Max(.01f, Mathf.Abs(start.angularVelocity)));
            var path = new BomberFlightPath(start, OrbitSphere.Offset(start.position, finish.position),
                SpaceTransform.TransportVelocity(finish, start.position), seconds, decay);
            return path.Feasible(drive) ? path : null;
        }

        internal bool KeepsSpeed(SpacePose target, float from, float until, float minimum, float dangerRadius)
        {
            for (int i = 0; i <= 64; i++)
            {
                float t = until * i / 64f;
                var pose = PoseAt(t);
                if (t < from && OrbitSphere.ArcCells(pose.position,
                    OrbitSphere.Move(target.position, target.velocity * t)) > dangerRadius) continue;
                if ((SpaceTransform.TransportVelocity(pose, target.position) - target.velocity).magnitude < minimum) return false;
            }
            return true;
        }

        internal BomberFlightPath(SpacePose start, Vector2 end, Vector2 endVelocity, float duration, float angularDecay = 1f)
        {
            this.start = start; this.end = end; this.endVelocity = endVelocity;
            this.duration = duration;
            this.angularDecay = angularDecay;
            c1 = start.velocity * (duration / 3f);
            c2 = end - endVelocity * (duration / 3f);
        }

        internal Vector2 Offset(float time)
        {
            if (time >= duration) return end + endVelocity * (time - duration);
            float u = Mathf.Clamp01(time / duration), v = 1f - u;
            return 3f * v * v * u * c1 + 3f * v * u * u * c2 + u * u * u * end;
        }

        internal Vector2 Tangent(float time)
        {
            if (time >= duration) return endVelocity;
            float u = Mathf.Clamp01(time / duration), v = 1f - u;
            return (3f * v * v * c1 + 6f * v * u * (c2 - c1)
                + 3f * u * u * (end - c2)) / duration;
        }

        internal void Sample(float time, out Vector3 position, out Vector2 velocity,
            out float angle, out float omega)
        {
            float t = Mathf.Max(0f, time);
            if (next != null && t >= duration)
            { next.Sample(t - duration, out position, out velocity, out angle, out omega); return; }
            Vector2 offset = Offset(t);
            var direction = OrbitSphere.Move(start.direction, offset);
            position = direction.Vector;
            velocity = OrbitSphere.MoveVelocity(start.direction, Vector2.zero, offset, Tangent(t), position);
            // Keep the initial angular motion continuous while settling the hull.
            float decay = Mathf.Max(.0001f, angularDecay);
            omega = start.angularVelocity * Mathf.Exp(-decay * t);
            var orientation = start;
            orientation.MoveTo(direction);
            orientation.RotateHeading(start.angularVelocity * (1f - Mathf.Exp(-decay * t)) / decay);
            angle = orientation.angle;
            // Minimal transport from a fixed start also rotates about the moving
            // normal on a curved path; include that geometric spin in the reference.
            omega += (float)(OrbitSphere.Direction.Dot(OrbitSphere.Direction.Cross(start.direction, direction),
                OrbitSphere.Tangent(direction, velocity)) / (OrbitSphere.CellsPerRadian
                    * (1d + OrbitSphere.Direction.Dot(start.direction, direction))));
        }

        internal bool Feasible(DriveInfo drive)
        {
            (float drag, _) = ShipPhysics.PassiveDragFactors(1f);
            float damping = -Mathf.Log(Mathf.Max(.0001f, drag));
            for (int i = 0; i <= 12; i++)
            {
                float t = duration * i / 12f;
                Vector2 v = Tangent(t);
                float u = t / duration;
                Vector2 acceleration = 6f * ((1f - u) * (c2 - 2f * c1)
                    + u * (end - 2f * c2 + c1)) / (duration * duration) + damping * v;
                Sample(t, out _, out _, out float angle, out _);
                Vector2 local = SpaceTransform.RotateInverse(acceleration, angle);
                float authority = drive.PreviewBraking(-local);
                if (local.magnitude > authority * .85f + .01f) return false;
            }
            return next == null || next.Feasible(drive);
        }
    }
}
