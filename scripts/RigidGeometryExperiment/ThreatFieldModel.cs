using System.Numerics;
namespace RigidGeometryExperiment;

// These are transient tactical summaries, never authoritative movement or fire permissions.
internal readonly record struct FieldShip(int Id, int Team, int Role, Vector2 Position, Vector2 Velocity,
    float Heading, float Agility = 1, float RearArmor = 0, bool Active = true);
internal readonly record struct FieldSource(int Id, int ShipId, int Team, int Roles, Vector2 Position,
    float Heading, float Mount, float Arc, float Range, float Rate, float Cooldown, float Power,
    int AssignedTarget = 0, bool Active = true);
internal readonly record struct FieldCommand(int ShipId, int TargetId, Vector2 Aim, Vector2 Destination,
    float DefenseHeading, float Risk);
internal interface ISpatialKernel
{
    string Name { get; }
    long Bytes { get; }
    void Prepare(FieldSource source, Span<float> coefficients);
    float Sample(FieldSource source, ReadOnlySpan<float> coefficients, float dx, float dy);
}
internal static class ThreatFieldModel
{
    internal const int Coefficients = 33;
    internal static float Wrap(float a) => MathF.IEEERemainder(a, 2 * MathF.PI);
    // Two horizons collapsed into one spatial response. Continuous readiness is intentionally cheap.
    internal static float Angular(float angle, float rate, float cooldown)
    {
        float delay = MathF.Abs(Wrap(angle)) / MathF.Max(.025f, rate);
        return .35f * MathF.Max(0, 1 - MathF.Max(cooldown, delay) / .5f)
             + .65f * MathF.Max(0, 1 - MathF.Max(cooldown, delay) / 3f);
    }
    internal static float Radial(float normalizedSquared) =>
        normalizedSquared >= 1 ? 0 : (1 - normalizedSquared) * (1 - normalizedSquared);
    internal static bool Eligible(FieldSource source, FieldShip target) =>
        source.Active && target.Active && source.ShipId != target.Id && source.Team != target.Team && (source.Roles & target.Role) != 0;
    internal static float Gate(FieldSource source, float dx, float dy)
    {
        if (!source.Active || source.Power <= 0) return 0;
        if (source.Arc < 2 * MathF.PI - .001f &&
            MathF.Abs(Wrap(MathF.Atan2(dy, dx) - source.Mount)) > source.Arc * .5f) return 0;
        return source.Power;
    }
    internal static FieldCommand Decide(FieldShip self, FieldShip[] ships, SpatialThreatField field, bool simple = false, bool rearCorrection = false, bool pinning = true, int candidates = 32)
    {
        FieldShip enemy = default; float best = float.NegativeInfinity;
        foreach (var other in ships)
        {
            if (!other.Active || other.Team == self.Team || other.Id == self.Id || !field.CanTarget(self.Id, other)) continue;
            float distance = Vector2.Distance(self.Position, other.Position);
            float score = 1 / (10 + distance) + (simple ? 0 : .002f * field.Contribution(other.Id, self));
            if (score > best) { best = score; enemy = other; }
        }
        if (enemy.Id == 0) return new(self.Id, 0, self.Position, self.Position, self.Heading, 0);
        var delta = self.Position - enemy.Position;
        float phase = MathF.Atan2(delta.Y, delta.X), range = 70;
        Vector2 destination = enemy.Position + Vector2.Normalize(delta == Vector2.Zero ? Vector2.UnitX : delta) * range;
        float bestCost = float.PositiveInfinity, chosenRisk = 0;
        if (!simple) for (int k = 0; k < candidates; k++)
        {
            float angle = phase + 2 * MathF.PI * k / candidates;
            Vector2 point = enemy.Position + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * range;
            float risk = field.Query(point, self.Team, self.Role);
            float travel = Vector2.Distance(point, self.Position);
            float rear = (1 - MathF.Cos(angle - enemy.Heading)) * .5f;
            bool held = pinning && field.Pinned(enemy.Id, self.Id, ships);
            // LOS tracking loss and pinning are tactical weights, not claims of simultaneous damage.
            float mobility = self.Agility / MathF.Max(.1f, enemy.Agility);
            float advantage = rear * MathF.Min(2, mobility) * (held ? 18 : 6);
            if (rearCorrection) advantage *= 1 - enemy.RearArmor;
            float cost = risk + .08f * travel - advantage;
            if (cost < bestCost) { bestCost = cost; destination = point; chosenRisk = risk; }
        }
        // Center-leading command; actual weapon service must solve its own intercept and authorization.
        Vector2 aim = enemy.Position + enemy.Velocity * MathF.Min(2, delta.Length() / 60);
        return new(self.Id, enemy.Id, aim, destination,
            MathF.Atan2(enemy.Position.Y - self.Position.Y, enemy.Position.X - self.Position.X), chosenRisk);
    }
}

// One shared field per battlefield, 2 factions x 2 eligibility roles. No per-gun field copies.
internal sealed class SpatialThreatField
{
    internal readonly FieldSource[] Sources;
    internal readonly float[] Values;
    private readonly float[] coefficients;
    private readonly bool[] present;
    private readonly ISpatialKernel kernel;
    private readonly bool explicitField;
    private readonly int side, buckets = 8;
    private readonly float extent, cell;
    private readonly int[] index, counts;
    internal long UpdatedCells { get; private set; }
    internal long Bytes => Values.LongLength * 4 + coefficients.LongLength * 4 + Sources.LongLength * System.Runtime.CompilerServices.Unsafe.SizeOf<FieldSource>()
        + present.LongLength + index.LongLength * 4 + counts.LongLength * 4 + kernel.Bytes;
    internal SpatialThreatField(int capacity, ISpatialKernel kernel, bool explicitField, int side = 64, float extent = 256)
    {
        this.kernel = kernel; this.explicitField = explicitField; this.side = side; this.extent = extent;
        cell = extent * 2 / (side - 1);
        Sources = new FieldSource[capacity]; present = new bool[capacity];
        coefficients = new float[capacity * ThreatFieldModel.Coefficients];
        Values = explicitField ? new float[side * side * 4] : Array.Empty<float>();
        index = new int[buckets * buckets * capacity]; counts = new int[buckets * buckets];
    }
    internal void Update(int slot, FieldSource source)
    {
        UpdatedCells = 0;
        if (present[slot] && explicitField) Stamp(slot, -1);
        Sources[slot] = source; present[slot] = source.Active;
        kernel.Prepare(source, coefficients.AsSpan(slot * ThreatFieldModel.Coefficients, ThreatFieldModel.Coefficients));
        if (source.Active && explicitField) Stamp(slot, 1);
    }
    internal void Remove(int slot) => Update(slot, Sources[slot] with { Active = false });
    internal void Clear() { Array.Clear(Values); Array.Clear(present); Array.Clear(Sources); Array.Clear(coefficients); Array.Clear(counts); }
    private void Stamp(int slot, float sign)
    {
        var s = Sources[slot];
        int x0 = Math.Clamp((int)MathF.Ceiling((s.Position.X - s.Range + extent) / cell), 0, side - 1);
        int x1 = Math.Clamp((int)MathF.Floor((s.Position.X + s.Range + extent) / cell), 0, side - 1);
        int y0 = Math.Clamp((int)MathF.Ceiling((s.Position.Y - s.Range + extent) / cell), 0, side - 1);
        int y1 = Math.Clamp((int)MathF.Floor((s.Position.Y + s.Range + extent) / cell), 0, side - 1);
        var co = coefficients.AsSpan(slot * ThreatFieldModel.Coefficients, ThreatFieldModel.Coefficients);
        for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
        {
            float value = sign * kernel.Sample(s, co, x * cell - extent - s.Position.X, y * cell - extent - s.Position.Y);
            int pixel = y * side + x;
            for (int role = 0; role < 2; role++) if ((s.Roles & (1 << role)) != 0)
                Values[(s.Team * 2 + role) * side * side + pixel] += value;
            UpdatedCells++;
        }
    }
    internal void Reindex()
    {
        if (explicitField) return;
        Array.Clear(counts);
        for (int i = 0; i < Sources.Length; i++) if (present[i])
        {
            var s = Sources[i];
            for (int y = Bucket(s.Position.Y - s.Range); y <= Bucket(s.Position.Y + s.Range); y++)
            for (int x = Bucket(s.Position.X - s.Range); x <= Bucket(s.Position.X + s.Range); x++)
            { int b = y * buckets + x; index[b * Sources.Length + counts[b]++] = i; }
        }
    }
    private int Bucket(float x) => Math.Clamp((int)((x + extent) * buckets / (extent * 2)), 0, buckets - 1);
    internal float Query(Vector2 point, int observerTeam, int role)
    {
        float sum = 0;
        if (explicitField)
        {
            // Out-of-window candidates use indexed-source evaluation, never an invented safe zero.
            if (MathF.Abs(point.X) > extent || MathF.Abs(point.Y) > extent) return Direct(point, observerTeam, role);
            float gx = (point.X + extent) / cell, gy = (point.Y + extent) / cell;
            int x = Math.Min(side - 2, (int)gx), y = Math.Min(side - 2, (int)gy);
            float fx = gx - x, fy = gy - y;
            int offset = ((1 - observerTeam) * 2 + (role == 1 ? 0 : 1)) * side * side + y * side + x;
            sum = (Values[offset] * (1 - fx) + Values[offset + 1] * fx) * (1 - fy)
                + (Values[offset + side] * (1 - fx) + Values[offset + side + 1] * fx) * fy;
        }
        else
        {
            int b = Bucket(point.Y) * buckets + Bucket(point.X);
            for (int j = 0; j < counts[b]; j++)
            {
                int i = index[b * Sources.Length + j]; var s = Sources[i];
                if (s.Team == observerTeam || (s.Roles & role) == 0) continue;
                sum += kernel.Sample(s, coefficients.AsSpan(i * ThreatFieldModel.Coefficients, ThreatFieldModel.Coefficients), point.X - s.Position.X, point.Y - s.Position.Y);
            }
        }
        return MathF.Max(0, sum);
    }
    private float Direct(Vector2 p, int team, int role)
    {
        float sum = 0;
        for (int i = 0; i < Sources.Length; i++) if (present[i] && Sources[i].Team != team && (Sources[i].Roles & role) != 0)
            sum += kernel.Sample(Sources[i], coefficients.AsSpan(i * ThreatFieldModel.Coefficients, ThreatFieldModel.Coefficients), p.X - Sources[i].Position.X, p.Y - Sources[i].Position.Y);
        return MathF.Max(0, sum);
    }
    internal bool CanTarget(int shipId, FieldShip target)
    {
        foreach (var s in Sources) if (s.ShipId == shipId && ThreatFieldModel.Eligible(s, target)) return true;
        return false;
    }
    internal float Contribution(int shipId, FieldShip target)
    {
        float sum = 0;
        for (int i = 0; i < Sources.Length; i++) if (Sources[i].ShipId == shipId && ThreatFieldModel.Eligible(Sources[i], target))
            sum += kernel.Sample(Sources[i], coefficients.AsSpan(i * ThreatFieldModel.Coefficients, ThreatFieldModel.Coefficients),
                target.Position.X - Sources[i].Position.X, target.Position.Y - Sources[i].Position.Y);
        return sum;
    }
    internal bool Pinned(int shipId, int observer, FieldShip[] ships)
    {
        foreach (var s in Sources) if (s.Active && s.ShipId == shipId && s.AssignedTarget != 0 && s.AssignedTarget != observer && s.Rate < 2)
            foreach (var t in ships) if (t.Id == s.AssignedTarget && ThreatFieldModel.Eligible(s, t)
                && Vector2.DistanceSquared(s.Position, t.Position) < s.Range * s.Range) return true;
        return false;
    }
}
