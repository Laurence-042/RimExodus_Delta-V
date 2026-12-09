using DeltaV;
using UnityEngine;

namespace RigidGeometryExperiment;

// Isolated candidate only. Positions use double cells, never renderer world units.
// Maps remain planar rigid bodies tangent to a sphere at their origins.
internal readonly record struct D3(double X, double Y, double Z)
{
    internal static D3 From(Vector3 v) => new(v.x, v.y, v.z);
    internal double Length => Math.Sqrt(Dot(this, this));
    internal D3 Unit => this / Length;
    internal Vector3 Float => new((float)X, (float)Y, (float)Z);
    internal static double Dot(D3 a, D3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    internal static D3 Cross(D3 a, D3 b) => new(a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static D3 operator +(D3 a, D3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static D3 operator -(D3 a, D3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static D3 operator *(D3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static D3 operator /(D3 a, double s) => a * (1 / s);
}

internal readonly record struct P2(double X, double Y)
{
    internal double Length => Math.Sqrt(X * X + Y * Y);
    internal Vector2 Float => new((float)X, (float)Y);
    internal static P2 From(Vector2 v) => new(v.x, v.y);
    public static P2 operator -(P2 a, P2 b) => new(a.X - b.X, a.Y - b.Y);
    public static P2 operator +(P2 a, P2 b) => new(a.X + b.X, a.Y + b.Y);
    public static P2 operator *(P2 a, double s) => new(a.X * s, a.Y * s);
}

// Layout equivalent to reference point + heading + motion + spin, without its unit ambiguity.
internal struct CandidatePose
{
    internal D3 Point;
    internal Vector3 Heading, Motion, Spin;
}

internal readonly record struct RigidFrame(D3 Origin, D3 Right, D3 Forward, D3 Up)
{
    internal static RigidFrame From(SpacePose pose, double radiusCells)
    {
        D3 up = D3.From(pose.position).Unit;
        D3 reference = new(0, 1, 0);
        D3 north = reference - up * D3.Dot(reference, up);
        if (D3.Dot(north, north) < 1e-6)
        {
            reference = new(0, 0, 1);
            north = reference - up * D3.Dot(reference, up);
        }
        north = north.Unit;
        D3 east = D3.Cross(up, north);
        double c = Math.Cos(pose.angle), s = Math.Sin(pose.angle);
        D3 right = east * c + north * s;
        D3 forward = north * c - east * s;
        return new(up * radiusCells, right, forward, up);
    }

    internal D3 ToWorld(P2 local) => Origin + Right * local.X + Forward * local.Y;
    internal P2 ToLocal(D3 world)
    {
        D3 delta = world - Origin;
        return new(D3.Dot(delta, Right), D3.Dot(delta, Forward));
    }

    // The projected 2D relative frame is not generally a rotation. Picking must invert
    // this exact affine map, not transpose its 2x2 linear part or reuse yaw alone.
    internal PairTransform To(RigidFrame target)
    {
        D3 delta = Origin - target.Origin;
        return new(D3.Dot(delta, target.Right), D3.Dot(delta, target.Forward),
            D3.Dot(Right, target.Right), D3.Dot(Forward, target.Right),
            D3.Dot(Right, target.Forward), D3.Dot(Forward, target.Forward));
    }
}

internal readonly record struct PairTransform(double X, double Y, double XX, double XY, double YX, double YY)
{
    internal P2 Apply(P2 p) => new(X + XX * p.X + XY * p.Y, Y + YX * p.X + YY * p.Y);
    internal double Determinant => XX * YY - XY * YX;
    internal bool TryInverse(P2 p, out P2 local)
    {
        double det = Determinant;
        if (Math.Abs(det) < 1e-8) { local = default; return false; }
        double x = p.X - X, y = p.Y - Y;
        local = new((YY * x - XY * y) / det, (-YX * x + XX * y) / det);
        return true;
    }
}

internal static class CandidateGeometry
{
    // Planar gameplay intersection deliberately ignores the discarded normal coordinate.
    // This experiment does not introduce physical prism thickness or shield spheres.
    internal static bool RayBox(P2 from, P2 to, P2 min, P2 max, out double time)
    {
        double near = 0, far = 1;
        bool hit = Slab(from.X, to.X - from.X, min.X, max.X, ref near, ref far)
            && Slab(from.Y, to.Y - from.Y, min.Y, max.Y, ref near, ref far);
        time = near;
        return hit;
    }

    private static bool Slab(double p, double d, double min, double max, ref double near, ref double far)
    {
        if (Math.Abs(d) < 1e-12) return p >= min && p <= max;
        double a = (min - p) / d, b = (max - p) / d;
        near = Math.Max(near, Math.Min(a, b));
        far = Math.Min(far, Math.Max(a, b));
        return near <= far;
    }
}
