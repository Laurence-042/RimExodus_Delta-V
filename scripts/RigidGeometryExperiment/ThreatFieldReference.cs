namespace RigidGeometryExperiment;
internal sealed class DirectSpatialKernel : ISpatialKernel
{
    public string Name => "S-direct";
    public long Bytes => 0;
    public void Prepare(FieldSource source, Span<float> coefficients) { }
    public float Sample(FieldSource s, ReadOnlySpan<float> coefficients, float dx, float dy)
        => Evaluate(s, dx, dy);
    internal static float Evaluate(FieldSource s, float dx, float dy)
    {
        float r2 = (dx * dx + dy * dy) / (s.Range * s.Range);
        if (r2 >= 1) return 0;
        return ThreatFieldModel.Gate(s, dx, dy) * ThreatFieldModel.Radial(r2)
            * ThreatFieldModel.Angular(MathF.Atan2(dy, dx) - s.Heading, s.Rate, s.Cooldown);
    }
}
