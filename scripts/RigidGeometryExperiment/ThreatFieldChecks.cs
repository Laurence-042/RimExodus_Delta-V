using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
namespace RigidGeometryExperiment;
internal static class ThreatFieldChecks
{
    internal static readonly int[] Seeds = Enumerable.Range(0, 21).Select(i => 1729 + 104729 * i).ToArray();
    private static readonly string[] Cases = { "production", "spatial", "rules", "lifecycle", "collision", "planner", "integration" };
    internal static FieldSource Source(int id = 0) => new(id, 1, 0, 1, Vector2.Zero, 0, 0, 2 * MathF.PI, 128, 1, 0, 10);
    internal static object Run(string name)
    {
        if (name == "production") return ThreatFieldProductionBridge.Contracts();
        if (name == "integration") return ThreatFieldProductionBridge.Integration();
        if (name == "collision") return ProjectileChecks.Checks();
        if (name == "planner")
        {
            using var scene = new ThreatFieldProductionBridge.Scene(2, 4);
            int valid = scene.PlanBatch(0);
            var captured = scene.Capture();
            if (valid != 2 || captured.sources.All(s => !s.Active)) throw new InvalidOperationException("Production planner/weapon fixture is inactive.");
            int shots = 0;
            for (int t = 0; t < 240; t++) { ThreatFieldProductionBridge.Tick(t); shots += scene.Fire(); scene.Projectiles(); }
            if (shots == 0) throw new InvalidOperationException("Real fire never succeeds.");
            return new { passed = true, validPlans = valid, sources = captured.sources.Length, shots };
        }
        int checks = 0;
        void Check(bool ok, string description) { checks++; if (!ok) throw new InvalidOperationException(description); }
        if (name == "rules")
        {
            Check(ThreatFieldProductionBridge.FieldRoles(0) == 0, "empty production mask grants no class");
            Check(ThreatFieldProductionBridge.FieldRoles(DeltaV.SpaceObjectTag.Projectile) == 0, "unsupported class grants no ship class");
            Check(ThreatFieldProductionBridge.FieldRoles(DeltaV.SpaceObjectTag.Foundation | DeltaV.SpaceObjectTag.Shuttle) == 3, "mixed ship mask preserves both classes");
        }
        foreach (ISpatialKernel kernel in new ISpatialKernel[] { new DirectSpatialKernel(), new DirectionalThreatTemplate(), new SteerableThreatKernel(), new SteerableThreatKernel(4, 16, 1, true) })
        {
            var source = Source(); var co = new float[ThreatFieldModel.Coefficients]; kernel.Prepare(source, co);
            if (name == "spatial")
            {
                Check(kernel.Sample(source, co, 160, 0) == 0, "outside range");
                Check(kernel.Sample(source, co, 40, 0) > kernel.Sample(source, co, -40, 0), "front and rear spatial lobes differ");
                float front = kernel.Sample(source, co, 40, 0);
                source = source with { Heading = MathF.PI / 2 }; kernel.Prepare(source, co);
                Check(MathF.Abs(front - kernel.Sample(source, co, 0, 40)) < .01f, "rotated spatial kernel");
                source = source with { Heading = 0, Cooldown = 3 }; kernel.Prepare(source, co);
                Check(kernel.Sample(source, co, 40, 0) == 0, "long cooldown");
                source = source with { Cooldown = 0, Arc = MathF.PI / 2 }; kernel.Prepare(source, co);
                Check(kernel.Sample(source, co, -40, 0) == 0, "mount arc");
                for (int i = 0; i < 100; i++) Check(float.IsFinite(kernel.Sample(source, co, i - 50, i)), "finite space samples");
            }
            if (name == "rules")
            {
                var field = new SpatialThreatField(2, kernel, false); field.Update(0, Source()); field.Reindex();
                Check(field.Query(new(40, 0), 1, 2) == 0, "role rejection");
                Check(field.Query(new(40, 0), 0, 1) == 0, "same faction rejection");
                var ships = new[] { new FieldShip(1, 0, 1, Vector2.Zero, Vector2.Zero, 0), new FieldShip(2, 1, 2, new(50, 0), Vector2.Zero, 0) };
                Check(ThreatFieldModel.Decide(ships[0], ships, field).TargetId == 0, "policy cannot select unsupported role");
                field.Update(0, Source() with { AssignedTarget = 3 });
                var pinShips = new[] { ships[0], ships[1] with { Role = 1 }, new FieldShip(3, 1, 1, new(30, 0), Vector2.Zero, 0) };
                Check(field.Pinned(1, 2, pinShips), "live friendly decoy holds slow turret");
                pinShips[2] = pinShips[2] with { Active = false };
                Check(!field.Pinned(1, 2, pinShips), "lost decoy releases pin");
                field.Update(0, Source() with { AssignedTarget = 3, Rate = 10 });
                Check(!field.Pinned(1, 2, pinShips), "fast turret does not promise pin");
            }
            if (name == "lifecycle")
            {
                var field = new SpatialThreatField(2, kernel, true, 32);
                var fresh = new SpatialThreatField(2, kernel, true, 32);
                for (int i = 0; i < 100; i++)
                {
                    source = Source() with { Position = new(i % 17 - 8, i % 13 - 6), Heading = i * .37f, Roles = 1 + i % 3, Team = i % 2, Cooldown = i % 3 };
                    field.Update(0, source); fresh.Clear(); fresh.Update(0, source);
                    for (int p = 0; p < field.Values.Length; p++)
                        Check(MathF.Abs(field.Values[p] - fresh.Values[p]) < .002f, "incremental removal/translation/rotation/channel change matches fresh rebuild");
                }
                field.Remove(0); Check(field.Values.All(v => MathF.Abs(v) < .002f), "all contributions removed");
                field.Clear(); Check(field.Values.All(v => v == 0), "new instance clear");
            }
        }
        return new { name, passed = true, checks };
    }
    internal static object Parallel(string gameRoot, string output)
    {
        string? selected = Environment.GetEnvironmentVariable("THREAT_CASE");
        if (selected != null) { if (!Cases.Contains(selected)) throw new ArgumentException(selected); return Run(selected); }
        string root = Path.GetDirectoryName(output)!;
        using var gate = new SemaphoreSlim(4);
        var tasks = Cases.Select(async name =>
        {
            await gate.WaitAsync();
            try
            {
                string directory = Path.Combine(root, name); Directory.CreateDirectory(directory);
                string file = Path.Combine(directory, "correctness.json");
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add(typeof(Program).Assembly.Location); start.ArgumentList.Add(gameRoot);
                start.ArgumentList.Add("threat-checks"); start.ArgumentList.Add(file); start.Environment["THREAT_CASE"] = name;
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
                string message = await stdout + await stderr; Console.WriteLine($"{name}: exit {process.ExitCode}");
                return new { name, exit = process.ExitCode, message, result = File.Exists(file) ? (JsonElement?)JsonDocument.Parse(File.ReadAllText(file)).RootElement.Clone() : null };
            }
            finally { gate.Release(); }
        }).ToArray();
        var completed = Task.WhenAll(tasks).GetAwaiter().GetResult();
        return new { passed = completed.All(c => c.exit == 0), cases = completed };
    }
}
