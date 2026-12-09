using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DeltaV;
using UnityEngine;

namespace RigidGeometryExperiment;

internal static class GeometryChecks
{
    private static double sink;
    private static int assertions;
    private const double Epsilon = 2.2204460492503131e-16;
    private static void Require(bool condition, string name)
    {
        assertions++;
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
    }

    private static SpacePose Pose(double latitude, double longitude, float angle)
    {
        double lat = latitude * Math.PI / 180, lon = longitude * Math.PI / 180;
        return new SpacePose(new Vector3((float)(Math.Cos(lat) * Math.Cos(lon)),
            (float)Math.Sin(lat), (float)(Math.Cos(lat) * Math.Sin(lon))), angle);
    }

    // Calls the production DLL; the old formula is not copied into this experiment.
    private static P2 Baseline(SpacePose source, SpacePose target, P2 point) =>
        P2.From(SpaceTransform.UniverseToShipLocal(target, SpaceTransform.ShipLocalToUniverse(source, point.Float)));

    internal static object Reanchor()
    {
        // A frozen affine frame is internally invertible, but tangent frames
        // constrained to one radius are not closed under changing local origin.
        var rows = new List<object>();
        foreach (double radius in new[] { 10000d, 1000000d })
        foreach (double offset in new[] { 150d, 300d })
        {
            var source = new RigidFrame(new D3(0, 0, radius), new D3(1, 0, 0), new D3(0, 1, 0), new D3(0, 0, 1));
            D3 anchor = source.ToWorld(new P2(offset, 0));
            D3 newUp = anchor.Unit;
            D3 newRight = D3.Cross(new D3(0, 1, 0), newUp);
            var constrained = new RigidFrame(newUp * radius, newRight, source.Forward, newUp);
            var rigid = new RigidFrame(anchor, source.Right, source.Forward, source.Up);
            double constrainedDrift = 0, rigidDrift = 0;
            foreach (double x in new[] { -150d, 0d, 150d })
            {
                D3 before = source.ToWorld(new P2(x, 0));
                constrainedDrift = Math.Max(constrainedDrift, (constrained.ToWorld(new P2(x - offset, 0)) - before).Length);
                rigidDrift = Math.Max(rigidDrift, (rigid.ToWorld(new P2(x - offset, 0)) - before).Length);
            }
            Require(rigidDrift < 1e-7, "affine origin change preserves every point");
            Require(constrainedDrift > 1e-7, "sphere-constrained origin change is geometrically different");
            rows.Add(new { radius, offset, radialExcess = anchor.Length - radius,
                tangentShift = Math.Abs(constrained.Origin.X - anchor.X),
                normalChangeDegrees = Math.Atan2(offset, radius) * 180 / Math.PI,
                constrainedMaxPointDrift = constrainedDrift, rigidMaxPointDrift = rigidDrift });
        }
        return new { scope = "candidate affine reanchoring, not production flight", assertions, rows };
    }

    internal static object Checks()
    {
        var rows = new List<object>();
        var rayDifferences = new List<object>();
        int totalRays = 0, differingRays = 0;
        double maxRoundtrip = 0, maxDisplayInverse = 0, maxAffineVsDirect = 0;
        double maxOldRoundtrip = 0, maxFloatWorldError = 0;
        var random = new System.Random(Program.Seed);
        var scales = new[] { (world:10000f, perCell:1f), (world:100f, perCell:.0001f), (world:100f, perCell:.00001f) };
        foreach (var scale in scales)
        {
            Program.SetupSphere(scale.world, scale.perCell);
            double radius = OrbitSphere.CellsPerRadian;
            // Established before observation: roundoff bound for double subtraction at radius R.
            double tolerance = 1e-7 + 64 * Epsilon * radius;
            foreach (double lat in new[] { 0d, 45d, 89d, 89.95d, 90d, -89.95d })
            foreach (int size in new[] { 1, 41, 300 })
            foreach (double distance in new[] { 0d, 100d, 1000d, 8000d })
            {
                SpacePose source = Pose(lat, 37, .31f);
                SpacePose target = new(OrbitSphere.Move(source.position, new Vector2((float)distance, (float)(distance * .17))), -.47f);
                RigidFrame a = RigidFrame.From(source, radius), b = RigidFrame.From(target, radius);
                PairTransform pair = a.To(b);
                double maxDifference = 0, maxDisplayDifference = 0, maxHeight = 0;
                double minStretch = double.MaxValue, maxStretch = 0;
                P2 originOld = P2.From(SpaceTransform.UniverseToShipLocal(target, source.position));
                for (int i = 0; i < 32; i++)
                {
                    P2 p = i < 4 ? new((i % 2 == 0 ? -1 : 1) * size * .5, (i < 2 ? -1 : 1) * size * .5)
                        : new((random.NextDouble() - .5) * size, (random.NextDouble() - .5) * size);
                    D3 world = a.ToWorld(p);
                    P2 candidate = pair.Apply(p), direct = b.ToLocal(world), old = Baseline(source, target, p);
                    double roundtrip = (a.ToLocal(world) - p).Length;
                    maxRoundtrip = Math.Max(maxRoundtrip, roundtrip);
                    maxAffineVsDirect = Math.Max(maxAffineVsDirect, (candidate - direct).Length);
                    Require(roundtrip < tolerance && (candidate - direct).Length < tolerance, "double rigid inverse/direct");
                    Require(pair.TryInverse(candidate, out P2 recovered), "near-side display inverse exists");
                    maxDisplayInverse = Math.Max(maxDisplayInverse, (recovered - p).Length);
                    Require((recovered - p).Length < tolerance, "display/picking use the same affine transform");
                    Require(double.IsFinite(old.X) && double.IsFinite(candidate.X), "finite coordinates");
                    maxDifference = Math.Max(maxDifference, (candidate - old).Length);
                    // Historical shell display from the initial experiment: translation plus chart yaw.
                    P2 oldDisplay = originOld + P2.From(SpaceTransform.Rotate(p.Float, source.angle - target.angle));
                    maxDisplayDifference = Math.Max(maxDisplayDifference, (candidate - oldDisplay).Length);
                    maxHeight = Math.Max(maxHeight, Math.Abs(D3.Dot(world - b.Origin, b.Up)));
                    maxOldRoundtrip = Math.Max(maxOldRoundtrip, (Baseline(source, source, p) - p).Length);
                    Vector3 floatDelta = world.Float - a.Origin.Float;
                    P2 floatLocal = new(Vector3.Dot(floatDelta, a.Right.Float), Vector3.Dot(floatDelta, a.Forward.Float));
                    maxFloatWorldError = Math.Max(maxFloatWorldError, (floatLocal - p).Length);
                    P2 v = new(Math.Cos(i), Math.Sin(i));
                    double stretch = (pair.Apply(v) - pair.Apply(default)).Length;
                    minStretch = Math.Min(minStretch, stretch); maxStretch = Math.Max(maxStretch, stretch);
                }
                // Relative frame recomputation must not mutate authoritative poses.
                string before = JsonSerializer.Serialize(new { a, b }, new JsonSerializerOptions { IncludeFields = true });
                for (int i = 0; i < 50; i++) { _ = a.To(b); _ = b.To(a); }
                Require(before == JsonSerializer.Serialize(new { a, b }, new JsonSerializerOptions { IncludeFields = true }), "focus changes do not mutate world state");
                PairTransform identity = a.To(a);
                Require((identity.Apply(new(17, -9)) - new P2(17, -9)).Length < tolerance, "focused identity");
                var saved = JsonSerializer.Serialize(new[] { a.Origin, a.Right, a.Forward, a.Up });
                D3[] restored = JsonSerializer.Deserialize<D3[]>(saved)!;
                RigidFrame restoredFrame = new(restored[0], restored[1], restored[2], restored[3]);
                Require(restoredFrame == a, "candidate numeric state JSON roundtrip (not Scribe)");
                rows.Add(new { radiusCells = radius, worldPerCell = scale.perCell, latitude = lat, size, distance,
                    maxGeometryDifferenceCells = maxDifference, maxOldDisplayDifferenceCells = maxDisplayDifference,
                    maxDiscardedNormalCells = maxHeight, minStretch, maxStretch, inverseToleranceCells = tolerance });

                // Paired geometric ray classification. Same planar box predicate, different transforms.
                P2 center = pair.Apply(default);
                foreach (double offset in new[] { -.5001, -.5, -.4999, 0, .4999, .5, .5001 })
                {
                    P2 start = new(-size, offset), end = new(size, offset);
                    bool newer = CandidateGeometry.RayBox(pair.Apply(start), pair.Apply(end),
                        center + new P2(-.5, -.5), center + new P2(.5, .5), out double nt);
                    bool older = CandidateGeometry.RayBox(Baseline(source, target, start), Baseline(source, target, end),
                        center + new P2(-.5, -.5), center + new P2(.5, .5), out double ot);
                    totalRays++;
                    if (newer != older)
                    {
                        differingRays++;
                        if (rayDifferences.Count < 24) rayDifferences.Add(new { radius, lat, size, distance, offset, newer, older, nt, ot });
                    }
                }
            }
        }
        // Equal radius in cells, different renderer units: both paths must be invariant.
        Program.SetupSphere(10000, 1);
        var s = Pose(45, 23, .6f); var t = Pose(45.1, 23.2, -.4f);
        P2 baselineUnits = Baseline(s, t, new(30, 40));
        P2 candidateUnits = RigidFrame.From(s, OrbitSphere.CellsPerRadian).To(RigidFrame.From(t, OrbitSphere.CellsPerRadian)).Apply(new(30, 40));
        Program.SetupSphere(100, .01f);
        Require((Baseline(s, t, new(30, 40)) - baselineUnits).Length < 1e-5, "baseline unit conversion");
        Require((RigidFrame.From(s, OrbitSphere.CellsPerRadian).To(RigidFrame.From(t, OrbitSphere.CellsPerRadian)).Apply(new(30, 40)) - candidateUnits).Length < 1e-5, "candidate unit conversion");
        var front = RigidFrame.From(Pose(0, 0, 0), 10000);
        var horizon = RigidFrame.From(Pose(0, 90, 0), 10000);
        Require(!front.To(horizon).TryInverse(default, out _), "edge-on projected map is explicitly singular");
        Require(D3.Dot(front.Up, RigidFrame.From(Pose(0, 180, 0), 10000).Up) < 0, "backside requires address/render policy, not zero coordinates");
        CheckRayAndPolicy();
        return new { assertions, maxRoundtrip, maxDisplayInverse, maxAffineVsDirect, maxOldRoundtrip,
            maxFloatWorldError, totalRays, differingRays, rayDifferences, rows,
            scope = "Production coordinate calls vs isolated planar rigid candidate. No production collision, integration, Scribe or rendered-frame validation." };
    }

    private static void CheckRayAndPolicy()
    {
        Require(CandidateGeometry.RayBox(new(-2, 0), new(2, 0), new(-.5, -.5), new(.5, .5), out double time)
            && Math.Abs(time - .375) < 1e-12, "analytic central hit");
        Require(!CandidateGeometry.RayBox(new(-2, .5001), new(2, .5001), new(-.5, -.5), new(.5, .5), out _), "analytic miss");
        Require(CandidateGeometry.RayBox(new(-2, .5), new(2, .5), new(-.5, -.5), new(.5, .5), out _), "analytic tangent");
        // Simplified composition test only: per-structure faction permits skipping a friend
        // and hitting an enemy inside one container. Does not reproduce production eligibility.
        var contacts = new[] { (id:1, faction:1, min:1d), (id:2, faction:2, min:3d), (id:3, faction:2, min:5d) };
        int First(Func<int, int, bool> eligible)
        {
            int picked = 0; double nearest = double.PositiveInfinity;
            foreach (var c in contacts)
                if (eligible(c.id, c.faction) && CandidateGeometry.RayBox(new(0, 0), new(10, 0),
                    new(c.min, -.5), new(c.min + 1, .5), out double at) && at < nearest)
                { nearest = at; picked = c.id; }
            return picked;
        }
        Require(First((_, faction) => faction != 1) == 2, "geometric contact plus enemy-only eligibility");
        Require(First((id, _) => id == 3) == 3, "specified target eligibility");
        Require(First((_, _) => true) == 1, "unfiltered nearest contact");
    }

    private sealed record Workload(string Name, SpacePose[] Sources, SpacePose[] Targets, P2[] Points, double Radius);
    private static Workload MakeWorkload(string name, int pairCount, int width, int height, double lat)
    {
        var sources = new SpacePose[pairCount]; var targets = new SpacePose[pairCount];
        for (int i = 0; i < pairCount; i++)
        {
            sources[i] = Pose(lat, 30 + i * .003, .3f + (i % 7) * .1f);
            targets[i] = new(OrbitSphere.Move(sources[i].position, new Vector2(width + 3, 5)), -.2f);
        }
        var points = new List<P2>();
        for (int x = 0; x < width; x++)
        for (int k = -1; k <= 1; k++)
        { points.Add(new(x + k * .4998 - width * .5, -height * .5)); points.Add(new(x + k * .4998 - width * .5, height * .5)); }
        for (int y = 0; y < height; y++)
        for (int k = -1; k <= 1; k++)
        { points.Add(new(-width * .5, y + k * .4998 - height * .5)); points.Add(new(width * .5, y + k * .4998 - height * .5)); }
        return new(name, sources, targets, points.ToArray(), OrbitSphere.CellsPerRadian);
    }

    private static double TransformWork(Workload work, int mode)
    {
        double sum = 0;
        for (int i = 0; i < work.Sources.Length; i++)
        {
            RigidFrame a = default, b = default; PairTransform pair = default;
            if (mode > 0)
            { a = RigidFrame.From(work.Sources[i], work.Radius); b = RigidFrame.From(work.Targets[i], work.Radius); if (mode == 2) pair = a.To(b); }
            foreach (P2 point in work.Points)
            {
                P2 from, to;
                P2 end = point + new P2(.2, -.1);
                if (mode == 0) { from = Baseline(work.Sources[i], work.Targets[i], point); to = Baseline(work.Sources[i], work.Targets[i], end); }
                else if (mode == 1) { from = b.ToLocal(a.ToWorld(point)); to = b.ToLocal(a.ToWorld(end)); }
                else { from = pair.Apply(point); to = pair.Apply(end); }
                sum += from.X + from.Y + to.X + to.Y;
            }
        }
        return sum;
    }

    private static double SweepWork(Workload work, int mode)
    {
        double sum = 0;
        for (int i = 0; i < work.Sources.Length; i++)
        {
            PairTransform pair = default;
            if (mode == 1) pair = RigidFrame.From(work.Sources[i], work.Radius).To(RigidFrame.From(work.Targets[i], work.Radius));
            foreach (P2 point in work.Points)
            {
                P2 end = point + new P2(2, -.1);
                P2 from = mode == 0 ? Baseline(work.Sources[i], work.Targets[i], point) : pair.Apply(point);
                P2 to = mode == 0 ? Baseline(work.Sources[i], work.Targets[i], end) : pair.Apply(end);
                if (CandidateGeometry.RayBox(from, to, new(-25, -25), new(25, 25), out double hit)) sum += 1 + hit;
            }
        }
        return sum;
    }

    private static object Measure(string name, Func<double> action, int points, int pairs)
    {
        var watch = Stopwatch.StartNew();
        int warmup = 0;
        do { sink = action(); warmup++; } while (watch.ElapsedMilliseconds < 120 || warmup < 3);
        int loops = Math.Max(1, Math.Min(100000, (int)(180d * warmup / Math.Max(1, watch.Elapsed.TotalMilliseconds))));
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        double checksum = 0;
        for (int i = 0; i < loops; i++) checksum += action();
        watch.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        sink = checksum;
        return new { name, loops, pairs, samplesPerPair = points, transformsPerIteration = (long)pairs * points * 2,
            meanMs = watch.Elapsed.TotalMilliseconds / loops, bytesPerIteration = (double)allocated / loops,
            gc0 = GC.CollectionCount(0) - g0, gc1 = GC.CollectionCount(1) - g1, gc2 = GC.CollectionCount(2) - g2,
            checksum, preparationIncluded = true };
    }

    internal static object Bench()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
            throw new InvalidOperationException("Set DOTNET_TieredCompilation=0 for the documented timing lane.");
        Program.SetupSphere(100, .0001f);
        var rows = new List<object>();
        foreach (var spec in new[] { ("2-single",1,1,1,0d), ("2-large",1,41,29,45d),
            ("8-large",28,41,29,45d), ("24-large",276,41,29,45d), ("8-huge",28,300,300,45d),
            ("8-large-polar",28,41,29,89.95d) })
        {
            Workload w = MakeWorkload(spec.Item1, spec.Item2, spec.Item3, spec.Item4, spec.Item5);
            var cold = Stopwatch.StartNew(); sink = TransformWork(w, 0); cold.Stop();
            double baselineFirstMs = cold.Elapsed.TotalMilliseconds;
            cold.Restart(); sink = TransformWork(w, 2); cold.Stop();
            rows.Add(new { workload = w.Name, baselineFirstInvocationMs = baselineFirstMs,
                candidateFirstInvocationMs = cold.Elapsed.TotalMilliseconds,
                firstInvocationNote = "Process order dependent; JIT may already be warm from earlier workloads.",
                measurements = new[] {
                    Measure("production-transforms", () => TransformWork(w, 0), w.Points.Length, w.Sources.Length),
                    Measure("rigid-frame-transforms", () => TransformWork(w, 1), w.Points.Length, w.Sources.Length),
                    Measure("rigid-pair-affine", () => TransformWork(w, 2), w.Points.Length, w.Sources.Length),
                    Measure("production-plus-planar-box", () => SweepWork(w, 0), w.Points.Length, w.Sources.Length),
                    Measure("rigid-plus-planar-box", () => SweepWork(w, 1), w.Points.Length, w.Sources.Length) } });
        }
        // Bullet/laser-sized batches against eight planar target frames, not a full projectile tick.
        foreach (int count in new[] { 1, 300 })
        {
            var w = MakeWorkload($"{count}-rays-8-targets", 8, 1, 1, 45);
            w = w with { Points = Enumerable.Range(0, count).Select(i => new P2(i * .01, (i % 11) * .2)).ToArray() };
            rows.Add(new { workload = w.Name, measurements = new[] {
                Measure("production-plus-planar-box", () => SweepWork(w, 0), w.Points.Length, 8),
                Measure("rigid-plus-planar-box", () => SweepWork(w, 1), w.Points.Length, 8) } });
        }
        return new { rows, sink, scope = "Fixed candidate pairs and geometric samples, including basis preparation; no occupancy grid, broad-phase rejection, damage, AI or game tick." };
    }

    private static object Retained = null!;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference weak, object report) AllocateMemory(string name, int count)
    {
        long before = GC.GetTotalMemory(true), bytes = GC.GetAllocatedBytesForCurrentThread();
        Array array = name switch
        {
            "production-pose" => new SpacePose[count], "candidate-pose" => new CandidatePose[count],
            "prepared-frame" => new RigidFrame[count], _ => new PairTransform[count]
        };
        if (array is CandidatePose[] poses)
            for (int i = 0; i < poses.Length; i++) poses[i] = new CandidatePose { Point = new(i, 1, 2), Heading = Vector3.right, Motion = Vector3.zero, Spin = Vector3.zero };
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Retained = array;
        long held = GC.GetTotalMemory(true) - before;
        return (new WeakReference(array), new { name, count, allocatedBytes = allocated, retainedManagedDelta = held });
    }

    internal static object Memory()
    {
        var rows = new List<object>();
        foreach (string name in new[] { "production-pose", "candidate-pose", "prepared-frame", "pair-affine" })
        {
            _ = AllocateMemory(name, 1); Retained = null!; GC.Collect(); GC.WaitForPendingFinalizers();
            var sample = AllocateMemory(name, 100000);
            Retained = null!;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Require(!sample.weak.IsAlive, "released " + name);
            rows.Add(new { measurement = sample.report, collectedAfterRelease = !sample.weak.IsAlive });
        }
        int oldSize = Unsafe.SizeOf<SpacePose>(), candidateSize = Unsafe.SizeOf<CandidatePose>();
        return new { productionPoseBytes = oldSize, candidatePoseBytes = candidateSize,
            frameBytes = Unsafe.SizeOf<RigidFrame>(), pairBytes = Unsafe.SizeOf<PairTransform>(),
            extraPer10000Objects = (candidateSize - oldSize) * 10000,
            extraTwoSnapshotsPer10000Objects = (candidateSize - oldSize) * 20000,
            allPairs24ShipsBytes = Unsafe.SizeOf<PairTransform>() * 276,
            rows, scope = "Managed struct arrays and release only. No map, GPU, object-pool or native-resource memory measurement." };
    }
}
