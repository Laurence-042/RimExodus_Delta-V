using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using DeltaV;
using RimWorld.Planet;
using Verse;

namespace RigidGeometryExperiment;

internal static class Program
{
    internal const int Seed = 1729;
    internal const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    internal static string Repo = "";
    private static PlanetLayer? layer;

    private static int Main(string[] args)
    {
        if (args.Length != 3 || !new[] { "fire-control-precision-checks", "fire-control-launch-bench", "checks", "bench", "memory", "reanchor", "production", "production-bench", "collision-bench", "projectile-checks", "projectile-bench", "combat-checks", "combat-bench", "threat-checks", "threat-bench", "threat-memory", "threat-decision" }.Contains(args[1]))
        {
            Console.Error.WriteLine("RigidGeometryExperiment <1.7 game directory> <checks|bench|memory|reanchor|production|production-bench|collision-bench|projectile-checks|projectile-bench|combat-checks|combat-bench|threat-checks|threat-bench|threat-memory|threat-decision> <output.json>");
            return 2;
        }
        string gameRoot = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name == "DeltaV" && Environment.GetEnvironmentVariable("RIGID_EXPECTED_DLL") is string frozen)
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(frozen));
            if (name.Name == "0Harmony")
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(gameRoot,
                    "../../workshop/content/294100/2009463077/1.7/Assemblies/0Harmony.dll")));
            string file = Path.Combine(gameRoot, name.Name + ".dll");
            return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
        };
        try { return Run(args, gameRoot); }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args, string gameRoot)
    {
        Repo = Directory.GetCurrentDirectory();
        if (!File.Exists(Path.Combine(Repo, "Source/Core/SpacePose.cs")))
            throw new InvalidOperationException("Run from the repository root.");
        string output = Path.GetFullPath(args[2]);
        string allowed = Path.GetFullPath(Path.Combine(Repo, "Source/obj/RigidGeometryExperiment")) + Path.DirectorySeparatorChar;
        if (!output.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Results must remain inside Source/obj/RigidGeometryExperiment.");
        Dictionary<string, string>? threatInputs = null;
        if (args[1].StartsWith("threat-", StringComparison.Ordinal))
        {
            threatInputs = Directory.GetFiles(Path.Combine(Repo, "scripts/RigidGeometryExperiment"), "*.cs")
                .ToDictionary(Path.GetFullPath, Hash);
            threatInputs[typeof(SpacePose).Assembly.Location] = Hash(typeof(SpacePose).Assembly.Location);
            foreach (string source in new[] { "Source/Buildings/SpaceWeaponComponents.cs", "Source/Buildings/CompSpaceWeapon.cs",
                "Source/Buildings/CombatWeaponCoverage.cs", "Source/Interaction/SpaceWeaponModel.cs", "Source/Interaction/SpaceWeaponControl.cs" })
                threatInputs[Path.GetFullPath(source)] = Hash(source);
            string directory = Path.GetDirectoryName(output)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(new {
                stage = "spatial fields and production bridge; see report for coverage", mode = args[1], runtime = RuntimeInformation.FrameworkDescription,
                cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                avx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported, sse2 = System.Runtime.Intrinsics.X86.Sse2.IsSupported,
                hashes = threatInputs, seeds = ThreatFieldChecks.Seeds, tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation")
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        SetupSphere(10000, 1);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        object result = args[1] switch
        {
            "fire-control-precision-checks" => FireControlPrecisionChecks.Run(),
            "fire-control-launch-bench" => FireControlPrecisionChecks.Bench(),
            "checks" => GeometryChecks.Checks(),
            "bench" => GeometryChecks.Bench(),
            "reanchor" => GeometryChecks.Reanchor(),
            "production" => ProductionChecks.Run(),
            "production-bench" => ProductionChecks.Bench(),
            "collision-bench" => ProductionChecks.CollisionBench(),
            "projectile-checks" => ProjectileChecks.Checks(),
            "projectile-bench" => ProjectileChecks.Bench(),
            "combat-checks" => CombatOptimizationChecks.Run(false),
            "combat-bench" => CombatOptimizationChecks.Run(true),
            "threat-checks" => ThreatFieldChecks.Parallel(gameRoot, output),
            "threat-bench" => ThreatFieldBenchmarks.Bench(output),
            "threat-memory" => ThreatFieldBenchmarks.Memory(),
            "threat-decision" => ThreatFieldBenchmarks.Accuracy(output),
            _ => GeometryChecks.Memory()
        };
        watch.Stop();
        if (threatInputs != null && threatInputs.Any(pair => Hash(pair.Key) != pair.Value))
            throw new InvalidOperationException("Experiment source/DLL changed during this run; discard measurements.");
        string[] sources = { "Source/Core/OrbitSphere.cs", "Source/Core/SpaceTransform.cs", "Source/Core/SpacePose.cs",
            "Source/Core/SpaceCollision.HullContacts.cs", "Source/Core/SpaceCollision.cs", "Source/Core/ShipPhysics.cs",
            "Source/Rendering/ShellRenderer.cs", "Source/Interaction/SpaceProjectileService.cs",
            "Source/Interaction/SpaceProjectileService.CollisionScheduling.cs", "Source/Core/SchedulingBuckets.cs",
            "Source/Interaction/ShipAutoCombat.Engagement.cs", "Source/Interaction/CombatDamageForecast.cs",
            "Source/Core/SpaceCollision.Query.cs", "Source/Core/SpaceCollision.Target.cs",
            "Source/Interaction/ShipFireSafety.cs", "Source/Interaction/ShipFireControl.cs", "Source/Interaction/SpaceWeaponControl.cs" };
        var hashes = sources.ToDictionary(x => x, x => Hash(Path.Combine(Repo, x)));
        foreach (string file in Directory.GetFiles(Path.Combine(Repo, "scripts/RigidGeometryExperiment")))
            hashes[Path.GetRelativePath(Repo, file)] = Hash(file);
        string production = typeof(SpacePose).Assembly.Location;
        string sourceDll = Environment.GetEnvironmentVariable("RIGID_EXPECTED_DLL")
            ?? Path.Combine(Repo, "1.7/Assemblies/DeltaV.dll");
        hashes["loaded DeltaV.dll"] = Hash(production);
        hashes["expected production DLL: " + sourceDll] = Hash(sourceDll);
        if (hashes["loaded DeltaV.dll"] != Hash(sourceDll))
            throw new InvalidOperationException("Production DLL changed since experiment build; rebuild the experiment.");
        foreach (string name in new[] { "Assembly-CSharp.dll", "UnityStubs.dll", "Waylith.dll" })
            hashes[name] = Hash(Path.Combine(gameRoot, name));
        hashes["REF"] = Hash(Path.Combine(Repo, "References/REF/1.7/RimExodus.Maps.dll"));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            schema = 1, mode = args[1], utc = DateTime.UtcNow, seed = Seed,
            runtime = RuntimeInformation.FrameworkDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            os = RuntimeInformation.OSDescription, cpuCount = Environment.ProcessorCount,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            production, gameRoot, hashes, elapsedSeconds = watch.Elapsed.TotalSeconds, result
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{args[1]} completed: {output}");
        if (result.GetType().GetProperty("passed")?.GetValue(result) is false)
            return 1;
        return 0;
    }

    internal static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    // Minimal geometry fixture: no maps, ticks, Harmony patches, game start, or GPU.
    // Fields verified against the supplied 1.7 decompile. NativeArray storage is not allocated.
    internal static void SetupSphere(float radiusWorld, float worldPerCell)
    {
        if (layer == null)
        {
            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
            typeof(Game).GetField("worldInt", Fields)!.SetValue(game, world);
            Current.Game = game;
            layer = (PlanetLayer)RuntimeHelpers.GetUninitializedObject(typeof(PlanetLayer));
            FieldInfo tiles = typeof(PlanetLayer).GetField("tileIDToNeighbors_offsets", Fields)!;
            object array = Activator.CreateInstance(tiles.FieldType)!;
            FieldInfo length = tiles.FieldType.GetField("m_Length", Fields)
                ?? tiles.FieldType.GetField("_length", Fields)
                ?? throw new MissingFieldException(tiles.FieldType.FullName, "length");
            length.SetValue(array, 2);
            tiles.SetValue(layer, array);
            typeof(OrbitSphere).GetField("cachedWorld", Fields)!.SetValue(null, world);
            typeof(OrbitSphere).GetField("cachedLayer", Fields)!.SetValue(null, layer);
        }
        (typeof(OrbitSphere).GetField("CellsPerRadianByLayer", Fields)?.GetValue(null) as Dictionary<PlanetLayer, float>)?.Clear();
        ((Dictionary<PlanetLayer, float>)typeof(OrbitSphere).GetField("RadiusByLayer", Fields)!.GetValue(null)!)[layer] = radiusWorld;
        ((Dictionary<PlanetLayer, float>)typeof(OrbitSphere).GetField("WorldPerCellByLayer", Fields)!.GetValue(null)!)[layer] = worldPerCell;
        if (!OrbitSphere.Valid || Math.Abs(OrbitSphere.CellsPerRadian - radiusWorld / worldPerCell) > 1e-5)
            throw new InvalidOperationException("Geometry fixture is not using the configured sphere scale.");
    }
}
