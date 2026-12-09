using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
namespace RigidGeometryExperiment;
internal static class ThreatFieldBenchmarks
{
    internal static (FieldShip[] ships, FieldSource[] sources) Scene(int ships, int guns, int groups, int seed)
    {
        var random = new Random(seed); var fleet = new FieldShip[ships]; var sources = new FieldSource[ships * groups];
        for (int i = 0; i < ships; i++)
        {
            float x = (i % 2 == 0 ? -1 : 1) * (45 + random.Next(60)), y = (float)(random.NextDouble() * 160 - 80);
            fleet[i] = new(i + 1, i % 2, 1, new(x, y), new(0, i % 3 - 1), i % 2 == 0 ? 0 : MathF.PI, 1 + i % 3 * .3f);
            for (int g = 0; g < groups; g++)
                sources[i * groups + g] = new(i * groups + g, i + 1, i % 2, g % 4 == 3 ? 2 : 1, fleet[i].Position,
                    fleet[i].Heading + g * .3f, fleet[i].Heading, 2 * MathF.PI, 128, 1, g % 3, 10f * guns / groups,
                    i % 2 == 0 ? 2 : 1);
        }
        return (fleet, sources);
    }
    internal static SpatialThreatField Field(FieldSource[] sources, ISpatialKernel kernel, bool explicitField, int side = 64)
    {
        var field = new SpatialThreatField(sources.Length, kernel, explicitField, side);
        for (int i = 0; i < sources.Length; i++) field.Update(i, sources[i]);
        field.Reindex(); return field;
    }
    private static object Measure(Action action, int samples, List<double>? raw = null, double seconds = 3)
    {
        var warm = Stopwatch.StartNew();
        for (int i = 0; i < 100 && warm.Elapsed.TotalSeconds < .5; i++) action();
        var times = new double[samples]; long bytes = GC.GetAllocatedBytesForCurrentThread();
        var total = Stopwatch.StartNew(); int count = 0;
        while (count < samples && total.Elapsed.TotalSeconds < seconds)
        {
            long start = Stopwatch.GetTimestamp(); action();
            times[count++] = (Stopwatch.GetTimestamp() - start) * 1e6 / Stopwatch.Frequency;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        raw?.AddRange(times.AsSpan(0, count).ToArray());
        Array.Sort(times, 0, count);
        return new { samples = count, meanUs = times.Take(count).Average(), p50Us = times[count / 2],
            p95Us = times[Math.Min(count - 1, (int)(count * .95))], bytesPerBatch = allocated / (double)count,
            totalSeconds = total.Elapsed.TotalSeconds };
    }
    internal static object Bench(string output)
    {
        if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0") throw new InvalidOperationException("Set DOTNET_TieredCompilation=0");
        if (Environment.GetEnvironmentVariable("THREAT_SCAN") == "1") return Scan();
        if (Environment.GetEnvironmentVariable("THREAT_PRODUCTION") == "1") return ProductionBench(output);
        int samples = int.TryParse(Environment.GetEnvironmentVariable("THREAT_SAMPLES"), out int n) ? n : 10000;
        int round = int.TryParse(Environment.GetEnvironmentVariable("THREAT_ROUND"), out int r) ? r : 0;
        var rows = new List<object>(); var rawRows = new List<object>(); double checksum = 0;
        var configurations = new[] { "C", "S", "Ai", "Ae", "Bi", "Be", "Bv" };
        if (round % 2 == 1) Array.Reverse(configurations);
        foreach (var scale in new[] { (ships: 2, guns: 4, groups: 4), (ships: 8, guns: 16, groups: 4), (ships: 24, guns: 64, groups: 4) })
        foreach (string mode in configurations)
        {
            var scene = Scene(scale.ships, scale.guns, scale.groups, 1729);
            var cold = Stopwatch.StartNew(); long before = GC.GetAllocatedBytesForCurrentThread();
            ISpatialKernel kernel = mode.StartsWith("A") ? new DirectionalThreatTemplate() : mode.StartsWith("B") ? new SteerableThreatKernel(4, 16, 1, mode == "Bv") : new DirectSpatialKernel();
            var field = Field(scene.sources, kernel, mode.EndsWith("e"));
            double coldUs = cold.Elapsed.TotalMicroseconds; long coldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var raw = new List<double>(); int tick = 0, change = Math.Max(1, scene.sources.Length / 10);
            Action action = () =>
            {
                // Capture and transform dynamic summaries inside the timed batch.
                tick++;
                for (int i = 0; i < change; i++)
                {
                    var s = scene.sources[i]; float a = tick * .002f;
                    field.Update(i, s with { Heading = s.Heading + a, Position = s.Position + new Vector2(MathF.Sin(a), MathF.Cos(a)) });
                }
                field.Reindex();
                foreach (var ship in scene.ships) { var cmd = ThreatFieldModel.Decide(ship, scene.ships, field, mode == "C"); checksum += cmd.Destination.X + cmd.Risk; }
            };
            object latency = Measure(action, samples, raw);
            rows.Add(new { mode, scale.ships, scale.guns, scale.groups, sources = scene.sources.Length, queries = mode == "C" ? 0 : scale.ships * 32,
                changedSources = change, kernel = kernel.Name, logicalBytes = field.Bytes, coldUs, coldBytes, latency });
            rawRows.Add(new { mode, scale.ships, microseconds = raw });
            Console.WriteLine($"{scale.ships}x{scale.guns} {mode}: {JsonSerializer.Serialize(latency)}");
        }
        var updates = new List<object>();
        foreach (string mode in new[] { "Ae", "Be", "Bv" })
        {
            ISpatialKernel k = mode == "Ae" ? new DirectionalThreatTemplate() : new SteerableThreatKernel(4, 16, 1, mode == "Bv");
            var field = Field(new[] { ThreatFieldChecks.Source() with { Roles = 3 } }, k, true);
            int tick = 0; var sample = Measure(() => field.Update(0, ThreatFieldChecks.Source() with { Roles = 3, Heading = ++tick * .001f }), samples);
            updates.Add(new { mode, updatedCells = field.UpdatedCells, channels = 4, populatedChannels = 2, sample });
        }
        var production = new List<object>();
        foreach (var scale in new[] { (ships: 2, guns: 4), (ships: 8, guns: 16), (ships: 24, guns: 64) })
        {
            using var scene = new ThreatFieldProductionBridge.Scene(scale.ships, scale.guns);
            int tick = 0, valid = 0;
            long beforePlanner = GC.GetTotalMemory(true); var rawP = new List<double>();
            var baseline = Measure(() => { tick += 600; valid += scene.PlanBatch(tick); }, Math.Min(samples, 100), rawP, seconds: 3);
            long retainedPlannerBytes = GC.GetTotalMemory(true) - beforePlanner;
            rawRows.Add(new { mode = "P", scale.ships, microseconds = rawP });
            var captured = scene.Capture();
            var alternatives = new List<object>();
            foreach (string mode in new[] { "C", "Ai", "Ae", "Bi" })
            {
                ISpatialKernel k = mode.StartsWith("B") ? new SteerableThreatKernel() : new DirectionalThreatTemplate();
                var field = Field(captured.sources, k, mode == "Ae");
                var rawAlternative = new List<double>();
                var latency = Measure(() =>
                {
                    var current = scene.Capture();
                    for (int i = 0; i < current.sources.Length; i++) field.Update(i, current.sources[i]);
                    field.Reindex();
                    foreach (var ship in current.ships) checksum += ThreatFieldModel.Decide(ship, current.ships, field, mode == "C").Destination.X;
                }, samples, rawAlternative);
                rawRows.Add(new { mode = "production-input-" + mode, scale.ships, microseconds = rawAlternative });
                alternatives.Add(new { mode, latency, logicalBytes = field.Bytes, grouping = "none", updateFraction = 1 });
            }
            production.Add(new { scale.ships, scale.guns, baseline, valid, retainedPlannerBytes, alternatives,
                scope = "P actual full PlanTacticTrajectory, periodic search due; C/A/B capture real centers and live weapons every batch, all sources refreshed." });
        }
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(output)!, "samples.jsonl"), rawRows.Select(v => JsonSerializer.Serialize(v)));
        return new { round, requestedSamples = samples, budgetSecondsPerConfiguration = 3, vectorWidth = Vector<float>.Count,
            vectorAccelerated = Vector.IsHardwareAccelerated, rows, updates, production, checksum,
            scope = "Dynamic summaries + spatial index/field updates + target/heading/movement commands. Real execution separately measured; no FPS inference." };
    }
    private static object ProductionBench(string output)
    {
        var rows = new List<object>(); var rawRows = new List<object>();
        foreach (var scale in new[] { (ships: 2, guns: 4), (ships: 8, guns: 16), (ships: 24, guns: 64) })
        {
            using var scene = new ThreatFieldProductionBridge.Scene(scale.ships, scale.guns);
            long before = GC.GetTotalMemory(true), allocated = GC.GetAllocatedBytesForCurrentThread();
            var cold = Stopwatch.StartNew(); int valid = scene.PlanBatch(0); cold.Stop();
            long coldBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            long retained = GC.GetTotalMemory(true) - before;
            var raw = new List<double>(); int tick = 0;
            var planning = Measure(() => { tick += 600; valid += scene.PlanBatch(tick); }, 10000, raw);
            var fire = Measure(() => { ThreatFieldProductionBridge.Tick(++tick); scene.FireProduction(); }, 10000);
            rows.Add(new { scale.ships, scale.guns, valid, coldUs = cold.Elapsed.TotalMicroseconds,
                coldBytes, retainedBytes = retained, planning, fireControl = fire, field = scene.FieldStats() });
            rawRows.Add(new { scale.ships, microseconds = raw });
            Console.WriteLine(JsonSerializer.Serialize(rows[^1]));
        }
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(output)!, "samples.jsonl"), rawRows.Select(v => JsonSerializer.Serialize(v)));
        return new { production = rows, scope = "Real complete PlanTacticTrajectory batch, all ships due every sample; shared summaries refreshed. FireControl separately includes Decide+TickAutoVolley and actual laser execution; no map tick/render." };
    }
    internal static object Accuracy(string output)
    {
        if (Environment.GetEnvironmentVariable("THREAT_ARENA") == "1") return Arena(output);
        var rows = new List<object>(); var replay = new List<object>();
        foreach (int seed in ThreatFieldChecks.Seeds)
        {
            var scene = Scene(8, 16, 4, seed); var scalar = Field(scene.sources, new DirectSpatialKernel(), false);
            foreach (int bins in new[] { 16, 32, 64, 128 })
            foreach (bool explicitField in new[] { false, true })
            {
                ISpatialKernel[] kernels = { new DirectionalThreatTemplate(bins, 16), new SteerableThreatKernel(bins / 8, 16) };
                foreach (var kernel in kernels)
                {
                    var field = Field(scene.sources, kernel, explicitField); double sum = 0, max = 0, abs = 0; int changed = 0; int unsafeZero = 0;
                    for (int i = 0; i < 256; i++)
                    {
                        Vector2 p = new((i % 16 - 7.5f) * 16, (i / 16 - 7.5f) * 16);
                        float s = scalar.Query(p, 0, 1), a = field.Query(p, 0, 1);
                        sum += s; abs += Math.Abs(a - s); max = Math.Max(max, Math.Abs(a - s));
                        if (s > 1 && a < .01f) unsafeZero++;
                    }
                    foreach (var ship in scene.ships)
                    {
                        var s = ThreatFieldModel.Decide(ship, scene.ships, scalar);
                        var a = ThreatFieldModel.Decide(ship, scene.ships, field);
                        if (s.TargetId != a.TargetId || Vector2.Distance(s.Destination, a.Destination) > 1) changed++;
                        if (seed == 1729) replay.Add(new { kernel = kernel.Name, explicitField, ship.Id, scalar = Command(s), approximate = Command(a) });
                    }
                    rows.Add(new { seed, split = seed == 1729 || Array.IndexOf(ThreatFieldChecks.Seeds, seed) <= 10 ? "development" : "holdout",
                        kernel = kernel.Name, explicitField, normalizedL1 = abs / Math.Max(1, sum), maxAbsolute = max, unsafeZero, changedDecisions = changed });
                }
            }
        }
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(output)!, "replay-cases.json"), JsonSerializer.Serialize(replay));
        return new { rows, criterion = "Diagnostic differences, not fidelity admission gates." };
    }
    private static object Arena(string output)
    {
        int ticks = int.TryParse(Environment.GetEnvironmentVariable("THREAT_TICKS"), out int t) ? t : 10800;
        int seedCount = int.TryParse(Environment.GetEnvironmentVariable("THREAT_SEEDS"), out int n) ? n : 21;
        int seedStart = int.TryParse(Environment.GetEnvironmentVariable("THREAT_SEED_START"), out int startSeed) ? startSeed : 0;
        int refresh = int.TryParse(Environment.GetEnvironmentVariable("THREAT_REFRESH"), out int refreshTicks) ? refreshTicks : 15;
        bool fixedDuration = Environment.GetEnvironmentVariable("THREAT_FIXED_DURATION") == "1";
        bool pinning = Environment.GetEnvironmentVariable("THREAT_PINNING") != "0";
        bool rearCorrection = Environment.GetEnvironmentVariable("THREAT_REAR_CORRECTION") == "1";
        var rows = new List<object>();
        foreach (int seed in ThreatFieldChecks.Seeds.Skip(seedStart).Take(seedCount))
        foreach (bool mirrored in new[] { false, true })
        foreach (string policy in Environment.GetEnvironmentVariable("THREAT_PRODUCTION") == "1" ? new[] { "P" } : new[] { "P", "C", "Ai", "Bi" })
        {
            int scenario = Array.IndexOf(ThreatFieldChecks.Seeds, seed) % 10;
            int count = scenario == 3 ? 4 : 2;
            using var scene = new ThreatFieldProductionBridge.Scene(count, 4, seed, scenario, mirrored);
            var captured = scene.Capture();
            var kernel = policy == "Bi" ? (ISpatialKernel)new SteerableThreatKernel() : new DirectionalThreatTemplate();
            var field = Field(captured.sources, kernel, false);
            var commands = new FieldCommand[count];
            if (policy == "P") scene.TrackProduction(true);
            long decision = 0, flight = 0, fire = 0, projectile = 0; int shots = 0, elapsed = 0, switches = 0, firstLossTick = -1;
            var replay = new List<object>();
            Verse.Rand.PushState(seed);
            try
            {
                for (; elapsed < ticks && (fixedDuration || scene.Alive); elapsed++)
                {
                    ThreatFieldProductionBridge.Tick(elapsed); long start = Stopwatch.GetTimestamp();
                    if (elapsed % refresh == 0)
                    {
                        var current = scene.Capture();
                        // This fixture's rear armor layout is known at cold construction (scenario 9).
                        if (rearCorrection && scenario == 9)
                            for (int i = 1; i < current.ships.Length; i += 2) current.ships[i] = current.ships[i] with { RearArmor = 1 };
                        for (int i = 0; i < current.sources.Length; i++) field.Update(i, current.sources[i]);
                        field.Reindex();
                        for (int i = 0; i < commands.Length; i++)
                        {
                            if (i == 0 && policy == "P") continue;
                            var command = ThreatFieldModel.Decide(current.ships[i], current.ships, field, i != 0 || policy == "C", rearCorrection, pinning);
                            if (commands[i].TargetId != command.TargetId) switches++;
                            commands[i] = command;
                        }
                        scene.SetCommands(commands, elapsed, policy == "P" ? 0 : -1);
                        if (elapsed % 300 == 0) replay.Add(new { tick = elapsed, commands = commands.Select(Command).ToArray(), damageA = scene.Damage(0), damageB = scene.Damage(1) });
                    }
                    decision += Stopwatch.GetTimestamp() - start; start = Stopwatch.GetTimestamp();
                    scene.Universe.Autopilot.Tick();
                    flight += Stopwatch.GetTimestamp() - start; start = Stopwatch.GetTimestamp();
                    shots += policy == "P" ? scene.FireProduction(true) + scene.Fire(0) : scene.Fire();
                    fire += Stopwatch.GetTimestamp() - start; start = Stopwatch.GetTimestamp();
                    scene.Projectiles();
                    if (firstLossTick < 0 && !scene.Alive) firstLossTick = elapsed;
                    projectile += Stopwatch.GetTimestamp() - start;
                }
            }
            finally { Verse.Rand.PopState(); }
            double Ms(long value) => value * 1000d / Stopwatch.Frequency;
            rows.Add(new { seed, scenario, mirrored, policy, refreshTicks = refresh, fixedDuration, pinning, rearCorrection, firstLossTick, ticks = elapsed, shots, switches, damageA = scene.Damage(0), damageB = scene.Damage(1),
                aliveA = scene.Bodies[0].Member.IsValid, aliveB = scene.Bodies[1].Member.IsValid,
                decisionMs = Ms(decision), flightIncludingProductionPlannerMs = Ms(flight), fireMs = Ms(fire), projectileMs = Ms(projectile),
                totalMs = Ms(decision + flight + fire + projectile), replay });
            Console.WriteLine($"Arena {seed} {policy}: ticks={elapsed}, shots={shots}, damage={scene.Damage(0)}/{scene.Damage(1)}");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(output)!, "replay-cases.json"), JsonSerializer.Serialize(rows));
        }
        return new { rows, scope = "Production allocation/integration/MPC, actual fire transactions, projectile collision and DamageWorker. No graphics, crews, power net tick or topology splitting. P planner time is nested in flight; do not add it twice." };
    }
    private static object Command(FieldCommand c) => new { c.ShipId, c.TargetId, aim = new[] { c.Aim.X, c.Aim.Y }, destination = new[] { c.Destination.X, c.Destination.Y }, c.DefenseHeading, c.Risk };
    private static object Scan()
    {
        var rows = new List<object>(); double checksum = 0;
        foreach (int queries in new[] { 1, 16, 256, 4096 })
        foreach (int percent in new[] { 0, 1, 10, 100 })
        foreach (string mode in new[] { "Ai", "Ae", "Bi", "Be" })
        {
            var scene = Scene(8, 16, 4, 1729);
            ISpatialKernel kernel = mode.StartsWith("A") ? new DirectionalThreatTemplate() : new SteerableThreatKernel();
            var field = Field(scene.sources, kernel, mode.EndsWith("e")); int changed = (int)Math.Ceiling(scene.sources.Length * percent / 100d), tick = 0;
            var latency = Measure(() =>
            {
                float angle = ++tick * .002f;
                for (int i = 0; i < changed; i++)
                    field.Update(i, scene.sources[i] with { Heading = angle, Position = scene.sources[i].Position + new Vector2(MathF.Sin(angle), MathF.Cos(angle)) });
                field.Reindex();
                for (int i = 0; i < queries; i++) checksum += field.Query(new((i % 64 - 32) * 4, (i / 64 % 64 - 32) * 4), 0, 1);
            }, 500, seconds: .5);
            rows.Add(new { mode, queries, percent, changed, latency });
        }
        var cold = new List<object>();
        foreach (int radial in new[] { 16, 32, 64 })
        foreach (int types in new[] { 1, 8, 64 })
        {
            long before = GC.GetAllocatedBytesForCurrentThread(); var watch = Stopwatch.StartNew();
            var kernels = Enumerable.Range(0, types).Select(i => new DirectionalThreatTemplate(32, radial, .5f + i * .05f)).ToArray();
            cold.Add(new { radial, types, milliseconds = watch.Elapsed.TotalMilliseconds, allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before, logicalBytes = kernels.Sum(k => k.Bytes) });
            GC.KeepAlive(kernels);
        }
        return new { rows, cold, checksum, scope = "Representation update/query crossover, not full battle timing." };
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Release() { var s = Scene(8, 16, 4, 1729); return new WeakReference(Field(s.sources, new DirectionalThreatTemplate(), true)); }
    internal static object Memory()
    {
        var rows = new List<object>();
        foreach (int side in new[] { 32, 64, 128 })
        foreach (int sources in new[] { 32, 128, 1536 })
        {
            var kernel = new DirectionalThreatTemplate();
            long before = GC.GetTotalMemory(true);
            var f = new SpatialThreatField(sources, kernel, true, side);
            long retained = GC.GetTotalMemory(true) - before;
            rows.Add(new { side, sources, logicalBytes = f.Bytes, retainedFieldBytesExcludingSharedKernel = retained, sharedKernelBytes = kernel.Bytes });
            GC.KeepAlive(f);
        }
        var references = Enumerable.Range(0, 100).Select(_ => Release()).ToArray();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        return new { rows, retainedInstances = references.Count(w => w.IsAlive), processPeakBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            note = "Logical payload excludes object headers. Process peak includes CLR/game DLLs. Field index uses capacity-sized buckets; no per-source grid copies." };
    }
}
