using System.Numerics;
namespace RigidGeometryExperiment;
// Spatial basis is shared. Each rotation/readiness update rotates only 2K+1 coefficients.
// Translation resamples the shared Cartesian basis; it never retains stale source-target angles.
internal sealed class SteerableThreatKernel : ISpatialKernel
{
    private readonly int order, side, stride;
    private readonly float[] basis, fourier;
    private readonly float rate;
    private readonly bool simd;
    public string Name => $"B-{order}x{side}" + (simd ? "-simd" : "-scalar");
    public long Bytes => (basis.LongLength + fourier.LongLength) * 4;
    internal SteerableThreatKernel(int order = 4, int radial = 16, float rate = 1, bool simd = false)
    {
        this.order = order; this.rate = rate; this.simd = simd;
        side = radial * 2 + 1;
        stride = ((2 * order + 1 + Vector<float>.Count - 1) / Vector<float>.Count) * Vector<float>.Count;
        basis = new float[side * side * stride]; fourier = new float[3 * (order + 1)];
        const int integration = 1024;
        for (int c = 0; c < 3; c++) for (int n = 0; n <= order; n++)
        {
            double sum = 0;
            for (int k = 0; k < integration; k++)
            {
                float a = (k + .5f) * 2 * MathF.PI / integration;
                sum += ThreatFieldModel.Angular(a, rate, c) * MathF.Cos(n * a);
            }
            fourier[c * (order + 1) + n] = (float)(sum / integration * (n == 0 ? 1 : 2));
        }
        for (int y = 0; y < side; y++) for (int x = 0; x < side; x++)
        {
            float dx = 2f * x / (side - 1) - 1, dy = 2f * y / (side - 1) - 1;
            float r = ThreatFieldModel.Radial(dx * dx + dy * dy), a = MathF.Atan2(dy, dx);
            int p = (y * side + x) * stride; basis[p] = r;
            for (int n = 1; n <= order; n++) { basis[p + n * 2 - 1] = r * MathF.Cos(n * a); basis[p + n * 2] = r * MathF.Sin(n * a); }
        }
    }
    public void Prepare(FieldSource s, Span<float> co)
    {
        co.Clear(); int c = Math.Clamp((int)MathF.Round(s.Cooldown), 0, 2);
        co[0] = fourier[c * (order + 1)];
        for (int n = 1; n <= order; n++)
        {
            float coefficient = fourier[c * (order + 1) + n];
            co[n * 2 - 1] = coefficient * MathF.Cos(n * s.Heading);
            co[n * 2] = coefficient * MathF.Sin(n * s.Heading);
        }
    }
    public float Sample(FieldSource s, ReadOnlySpan<float> co, float dx, float dy)
    {
        if (MathF.Abs(s.Rate - rate) > .001f || s.Cooldown >= 3)
            return s.Cooldown >= 3 ? 0 : DirectSpatialKernel.Evaluate(s, dx, dy);
        float gx = (dx / s.Range + 1) * .5f * (side - 1), gy = (dy / s.Range + 1) * .5f * (side - 1);
        if (gx < 0 || gy < 0 || gx >= side - 1 || gy >= side - 1) return 0;
        int x = (int)gx, y = (int)gy; float fx = gx - x, fy = gy - y;
        int p = (y * side + x) * stride;
        float value = (Dot(p, co) * (1 - fx) + Dot(p + stride, co) * fx) * (1 - fy)
            + (Dot(p + side * stride, co) * (1 - fx) + Dot(p + (side + 1) * stride, co) * fx) * fy;
        return ThreatFieldModel.Gate(s, dx, dy) * MathF.Max(0, value);
    }
    private float Dot(int p, ReadOnlySpan<float> co)
    {
        float value = 0; int n = 0;
        if (simd) for (; n + Vector<float>.Count <= 2 * order + 1; n += Vector<float>.Count)
            value += Vector.Dot(new Vector<float>(basis, p + n), new Vector<float>(co.Slice(n)));
        for (; n <= 2 * order; n++) value += basis[p + n] * co[n];
        return value;
    }
}
