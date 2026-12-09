namespace RigidGeometryExperiment;
// Shared Cartesian spatial templates: angle/range work happens at bake, not per candidate.
internal sealed class DirectionalThreatTemplate : ISpatialKernel
{
    private readonly float[] templates;
    private readonly int directions, side, plane;
    private readonly float rate;
    public string Name => $"A-{directions}x{side}";
    public long Bytes => templates.LongLength * 4;
    internal DirectionalThreatTemplate(int directions = 32, int radial = 16, float rate = 1)
    {
        this.directions = directions; this.rate = rate; side = radial * 2 + 1; plane = side * side;
        // Three readiness classes, shared by every matching source.
        templates = new float[3 * directions * plane];
        for (int c = 0; c < 3; c++) for (int a = 0; a < directions; a++)
        for (int y = 0; y < side; y++) for (int x = 0; x < side; x++)
        {
            float dx = 2f * x / (side - 1) - 1, dy = 2f * y / (side - 1) - 1;
            templates[(c * directions + a) * plane + y * side + x] =
                ThreatFieldModel.Radial(dx * dx + dy * dy) *
                ThreatFieldModel.Angular(MathF.Atan2(dy, dx) - a * 2 * MathF.PI / directions, rate, c);
        }
    }
    public void Prepare(FieldSource s, Span<float> co)
    {
        float direction = (s.Heading / (2 * MathF.PI) % 1 + 1) % 1 * directions;
        co[0] = (int)direction; co[1] = direction - co[0];
        co[2] = Math.Clamp((int)MathF.Round(s.Cooldown), 0, 2);
    }
    public float Sample(FieldSource s, ReadOnlySpan<float> co, float dx, float dy)
    {
        // Types with a different traverse speed use the scalar definition; measured and reported.
        if (MathF.Abs(s.Rate - rate) > .001f || s.Cooldown >= 3)
            return s.Cooldown >= 3 ? 0 : DirectSpatialKernel.Evaluate(s, dx, dy);
        float gx = (dx / s.Range + 1) * .5f * (side - 1), gy = (dy / s.Range + 1) * .5f * (side - 1);
        if (gx < 0 || gy < 0 || gx >= side - 1 || gy >= side - 1) return 0;
        int x = (int)gx, y = (int)gy, a = (int)co[0], c = (int)co[2];
        float fx = gx - x, fy = gy - y, t = co[1];
        return ThreatFieldModel.Gate(s, dx, dy) *
            (At((c * directions + a) * plane + y * side + x, fx, fy) * (1 - t)
             + At((c * directions + (a + 1) % directions) * plane + y * side + x, fx, fy) * t);
    }
    private float At(int p, float x, float y) => (templates[p] * (1 - x) + templates[p + 1] * x) * (1 - y)
        + (templates[p + side] * (1 - x) + templates[p + side + 1] * x) * y;
}
