using System.Collections;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeltaV;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RigidGeometryExperiment;

// Both DLLs run this exact driver in separate processes. Binding/reflection and
// fixture construction are outside timing; no alternative collision implementation.
internal static class ProjectileChecks
{
    private static readonly BindingFlags F = Program.Fields;
    private static readonly Type Flight = typeof(SpaceProjectileService).GetNestedType("Projectile", F)!;
    private static readonly Type? Buckets = typeof(SpaceCollision).Assembly.GetType("DeltaV.SchedulingBuckets");
    private static object? Get(object o, string name) => o.GetType().GetField(name, F) is FieldInfo field
        ? field.GetValue(o) : o.GetType().GetProperty(name, F)!.GetValue(o);
    private static void Set(object o, string name, object? value)
    {
        if (o.GetType().GetField(name, F) is FieldInfo field) field.SetValue(o, value);
        else o.GetType().GetProperty(name, F)!.SetValue(o, value);
    }
    private static Action<T, V> Setter<T, V>(Type type, string field)
    {
        var a = Expression.Parameter(typeof(T)); var b = Expression.Parameter(typeof(V));
        return Expression.Lambda<Action<T,V>>(Expression.Assign(Expression.Field(Expression.Convert(a, type), field), b), a, b).Compile();
    }
    private static readonly Action<TickManager, int> TickNumber = Setter<TickManager,int>(typeof(TickManager), "ticksGameInt");
    private static int checks;
    private static bool patched;
    private static bool enableReference;
    private static bool exactReference;
    private static void ExactReference(ref bool hasState)
    {
        if (exactReference) hasState = false;
    }
    private static int serviceContacts;
    private static long serviceContactIds;
    private static bool SkipVisual(SpaceCollision.VisualContact contact)
    { serviceContacts++; serviceContactIds += contact.defender?.objectId ?? 0; return false; }
    private static void Check(bool condition, string message)
    { checks++; if (!condition) throw new InvalidOperationException("PROJECTILE: " + message); }

    private sealed class Scene
    {
        internal readonly UniverseManager universe;
        internal SpaceProjectileService Service => universe.Projectiles;
        internal readonly Faction friendly, hostile;
        internal readonly SpacePose origin = new(Vector3.forward, 0);
        internal readonly List<SpaceObject> movers = new();
        internal readonly List<object> flights = new();
        internal readonly List<SpaceCollision.SweptBody> bodies = new();
        internal readonly Action resolve;
        internal int tick, hits;
        internal long hitIds;
        internal readonly ThingDef round;
        internal Scene()
        {
            if (!patched)
            {
                new Harmony("DeltaV.Offline.ProjectileMeasurement").Patch(
                    typeof(SpaceProjectileService).GetMethod("RegisterImpactFx", F),
                    prefix: new HarmonyMethod(typeof(ProjectileChecks).GetMethod(nameof(SkipVisual), F)));
                if (enableReference && typeof(SpaceCollision).GetMethod("ConsiderContact", F) is MethodInfo filter)
                    new Harmony("DeltaV.Offline.CandidateReference").Patch(filter,
                        prefix: new HarmonyMethod(typeof(ProjectileChecks).GetMethod(nameof(ExactReference), F)));
                patched = true;
            }
            Program.SetupSphere(100, .0001f);
            Game game = Current.Game;
            typeof(Game).GetField("maps", F)!.SetValue(game, new List<Map>());
            game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
            universe = new UniverseManager(game);
            game.components = new List<GameComponent> { universe, new RimExodus.Maps.MapRuntime(game) };
            friendly = new Faction { def = new FactionDef { defName = "ProjectileFriendly" } };
            hostile = new Faction { def = new FactionDef { defName = "ProjectileHostile" } };
            Set(friendly, "relations", new List<FactionRelation> { new(hostile, FactionRelationKind.Hostile) });
            Set(hostile, "relations", new List<FactionRelation> { new(friendly, FactionRelationKind.Hostile) });
            round = new ThingDef { defName = "ProjectileBench", size = IntVec2.One,
                category = ThingCategory.Building, passability = Traversability.Impassable,
                comps = new List<CompProperties> { new CompProperties_SpaceProjectile { speed = 30, hasMap = false } } };
            object targets = Get(Service, "schedulingTargets")!;
            object buckets = Get(Service, "collisionBuckets")!;
            MethodInfo sweep = typeof(SpaceCollision).GetMethod("SweepAndResolve", F)!;
            resolve = Expression.Lambda<Action>(Expression.Call(sweep,
                Expression.Constant(universe), Expression.Constant(bodies),
                Expression.Constant(targets, sweep.GetParameters()[2].ParameterType),
                Expression.Field(Expression.Constant(Service), "collisionTargetMotionThisTick"),
                Expression.Constant(buckets, Buckets!))).Compile();
        }
        internal SpaceObject Entity(int id, Vector2 offset, Faction? faction)
        {
            var building = new Building { def = round, thingIDNumber = id, stackCount = 1 };
            typeof(Thing).GetField("factionInt", F)!.SetValue(building, faction);
            var payload = new AbstractMissile();
            if (!payload.GetDirectlyHeldThings().TryAdd(building, false)) throw new Exception("held body");
            var owner = new SpaceObject { objectId = id, faction = faction,
                pose = SpaceTransform.RigidPointPose(origin, offset, 0) };
            typeof(SpaceObject).GetProperty("Payload")!.SetValue(owner, payload);
            universe.objects.Add(owner);
            return owner;
        }
        internal void AddFlight(SpaceObject owner, bool smoke)
        {
            object flight = Activator.CreateInstance(Flight, true)!;
            Set(flight, "containerId", owner.objectId); Set(flight, "def", round);
            Set(flight, "props", round.GetCompProperties<CompProperties_SpaceProjectile>());
            Set(flight, "timeoutTicks", int.MaxValue);
            Set(flight, "phase", Enum.Parse(Flight.GetField("phase", F)!.FieldType, "PoweredFlight"));
            if (smoke)
            {
                Set(flight, "phase", Enum.Parse(Flight.GetField("phase", F)!.FieldType, "ColdLaunch"));
                Set(flight, "coldLaunchEndsTick", int.MaxValue);
            }
            Set(flight, "prevPosition", owner.pose.position);
            ((IList)Get(Service, "projectiles")!).Add(flight);
            flights.Add(flight); movers.Add(owner);
            round.GetCompProperties<CompProperties_SpaceProjectile>().exhaustTrail = smoke;
        }
        internal void Refresh() => typeof(SpaceProjectileService).GetMethod("RefreshCollisionSchedulingTargets", F)!
            .Invoke(Service, new object[] { false });
        internal void Step()
        {
            TickNumber(Find.TickManager, ++tick);
            Service.Tick();
            foreach (var owner in movers) owner.AdvanceDrift(1f / 60);
            Service.ResolveCollisions();
        }
        internal void CollisionStep()
        {
            // Refresh is bound separately by the collision benchmark to include its cost.
            resolve();
            foreach (var body in bodies)
            {
                if (body.resolvedHit) { hits++; hitIds += body.resolvedHitDefender.objectId; }
                body.dead = false; body.resolvedHit = false;
            }
        }
    }

    private static Action RefreshAction(Scene scene)
    {
        var changed = Expression.Variable(typeof(bool));
        return Expression.Lambda<Action>(Expression.Block(new[] { changed },
            Expression.Call(Expression.Constant(scene.Service),
                typeof(SpaceProjectileService).GetMethod("RefreshCollisionSchedulingTargets", F)!, changed),
            Expression.Empty())).Compile();
    }
    private static Scene FlightScene(int count, string kind)
    {
        var scene = new Scene();
        if (kind == "far" || kind == "closing")
            scene.Entity(10000, new Vector2(kind == "far" ? 5000 : 180, 30), scene.hostile);
        for (int i = 0; i < count; i++)
        {
            var owner = scene.Entity(i + 1, new Vector2((i % 20) * 5, (i / 20) * 5),
                kind == "twofaction" && i % 2 == 1 ? scene.hostile : scene.friendly);
            owner.pose.velocity = new Vector2(30, 0);
            scene.AddFlight(owner, kind == "smoke");
        }
        return scene;
    }
    private static Scene CollisionScene(int count, bool laser, bool hit, bool mixed = false, int targets = 40)
    {
        var scene = new Scene();
        for (int i = 0; i < targets; i++)
            scene.Entity(10000 + i, new Vector2(50 + i * 10, hit && i == 0 ? 0 : 50 + i * 3), scene.hostile);
        for (int i = 0; i < count; i++)
        {
            var attacker = new SpaceObject { objectId = i + 1, faction = scene.friendly, pose = scene.origin };
            var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = scene.round,
                from = SpaceTransform.ShipLocalToUniverse(scene.origin, Vector2.zero),
                to = SpaceTransform.ShipLocalToUniverse(scene.origin, new Vector2(500, i % 3 * .1f)),
                sweepRadius = .1f, ignoreNonHostileProjectiles = true,
                // This is the native-projectile handoff boundary, not simulated damage.
                onStructureImpact = (_, _, _, _, _) => true };
            typeof(SpaceCollision.SweptBody).GetField("laser", F)?.SetValue(body, laser && (!mixed || i % 2 == 0));
            scene.bodies.Add(body);
        }
        return scene;
    }
    private static object Measure(Scene scene, string name, int count, bool collision)
    {
        Console.WriteLine($"projectile {count}/{name}");
        Action refresh = RefreshAction(scene);
        Action step = collision ? () => { refresh(); scene.CollisionStep(); } : scene.Step;
        for (int i = 0; i < 90; i++) step();
        scene.hits = 0; scene.hitIds = 0;
        serviceContacts = 0; serviceContactIds = 0;
        int[] beforeGc = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        const int iterations = 240;
        for (int i = 0; i < iterations; i++) step();
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds / iterations;
        long bytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
        return new { name, count, iterations, millisecondsPerTick = ms, bytesPerTick = bytes,
            gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - beforeGc[i]).ToArray(),
            scene.hits, scene.hitIds, liveFlights = scene.flights.Count,
            serviceContacts, serviceContactIds,
            trailActive = ((ICollection)Get(scene.Service, "trailPuffs")!).Count,
            trailPooled = (GetOptional(scene.Service, "trailPuffPool") as ICollection)?.Count ?? 0,
            bucketSlots = BucketSlots(scene.Service) };
    }
    private static object? GetOptional(object value, string name) => value.GetType().GetField(name, F)?.GetValue(value);
    private static long BucketSlots(SpaceProjectileService service)
    {
        object buckets = Get(service, "collisionBuckets")!;
        // Count live entries: contributor Reset retains integer buffers, not object references.
        long count = ((ICollection)Get(buckets, "passive")!).Count
            + ((ICollection)Get(buckets, "active")!).Count
            + ((ICollection)Get(buckets, "activeNoFaction")!).Count;
        foreach (ICollection list in ((IDictionary)Get(buckets, "activeByFaction")!).Values) count += list.Count;
        return count;
    }
    internal static object Bench()
    {
        var rows = new List<object>();
        if (Environment.GetEnvironmentVariable("RIGID_COLLISION_SYNC") == "1")
        {
            foreach (int targets in new[] { 16, 64, 256 })
            foreach (int count in new[] { 2, 128 })
            foreach (bool laser in new[] { false, true })
            foreach (bool hit in new[] { false, true })
                rows.Add(Measure(CollisionScene(count, laser, hit, false, targets),
                    $"targets-{targets}-" + (laser ? "laser" : "round") + (hit ? "-hit" : "-miss"), count, true));
            return new { rows, scope = "Actual production candidate refresh and SweepAndResolve to native handoff; no map damage/rendering" };
        }
        foreach (int count in new[] { 2, 300 })
        {
            if (Environment.GetEnvironmentVariable("RIGID_PROJECTILE_MIXED_ONLY") == "1")
            {
                foreach (bool hit in new[] { false, true })
                    rows.Add(Measure(CollisionScene(count, true, hit, true), hit ? "mixed-hit" : "mixed-miss", count, true));
                continue;
            }
            foreach (string kind in new[] { "far", "closing", "swarm", "twofaction", "smoke" })
                rows.Add(Measure(FlightScene(count, kind), kind, count, false));
            foreach (bool laser in new[] { false, true })
            foreach (bool hit in new[] { false, true })
                rows.Add(Measure(CollisionScene(count, laser, hit), (laser ? "laser" : "round") + (hit ? "-hit" : "-miss"), count, true));
            foreach (bool hit in new[] { false, true })
                rows.Add(Measure(CollisionScene(count, true, hit, true), hit ? "mixed-hit" : "mixed-miss", count, true));
        }
        return new { rows, scope = "1.7 actual Tick/drift/ResolveCollisions for flight; collision rows include scheduling refresh and real SweepAndResolve up to native Impact handoff, exclude rendering and map damage" };
    }
    internal static object Checks()
    {
        enableReference = true;
        checks = 0;
        if (Environment.GetEnvironmentVariable("RIGID_COLLISION_MEMORY_ONLY") == "1")
            return new { indexMemory = MeasureIndexMemory() };
        CheckCandidates();
        Exception? geometryFailure = null;
        try { CheckProjection(); }
        catch (Exception error) { geometryFailure = error; }
        CheckRoundMutation();
        CheckCandidateRelease();
        CheckEmptyCandidates();
        double driftError = CheckDrift();
        foreach (bool laser in new[] { false, true })
        foreach (bool hit in new[] { false, true })
        {
            var scene = CollisionScene(3, laser, hit);
            scene.Refresh(); scene.CollisionStep();
            Check(scene.hits == (hit ? 3 : 0), "real sweep hit/miss through candidate buckets");
            Check(scene.hitIds == (hit ? 30000 : 0), "nearest target stable");
        }
        var smoke = FlightScene(30, "smoke");
        for (int i = 0; i < 180; i++) smoke.Step();
        Check(((ICollection)Get(smoke.Service, "trailPuffs")!).Count <= 480, "trail cap");
        Check(((ICollection)Get(smoke.Service, "trailPuffs")!).Count > 0, "smoke workload actually emits");
        Check(((ICollection?)GetOptional(smoke.Service, "trailPuffPool"))?.Count <= 480 || Buckets == null, "pool cap");
        long slots = BucketSlots(smoke.Service);
        var puffs = (IList)Get(smoke.Service, "trailPuffs")!;
        var puff = puffs[0]!;
        var create = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(puff.GetType()), typeof(object))).Compile();
        var allocationProbe = new object[1000];
        long allocationStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < allocationProbe.Length; i++) allocationProbe[i] = create();
        long puffBytes = (GC.GetAllocatedBytesForCurrentThread() - allocationStart) / allocationProbe.Length;
        GC.KeepAlive(allocationProbe);
        // Clear only the fixture's flight registry so ResetFlow tests the production
        // cache release without invoking Unity's queued container destruction.
        ((IList)Get(smoke.Service, "projectiles")!).Clear();
        smoke.Service.ResetFlow();
        Check(puffs.Count == 0 && ((ICollection?)GetOptional(smoke.Service, "trailPuffPool"))?.Count is null or 0,
            "ResetFlow releases active and pooled smoke");
        typeof(SpaceProjectileService).GetMethod("ResetCollisionScheduling", F)!.Invoke(smoke.Service, null);
        Check(BucketSlots(smoke.Service) == 0, "reset clears all live bucket entries");
        var indexMemory = MeasureIndexMemory();
        if (geometryFailure != null)
            throw new AggregateException($"Projectile checks reached {checks} assertions; remaining lifecycle, drift, hit/miss and release checks completed, geometry failed.", geometryFailure);
        return new { checks, driftError, puffBytes, indexMemory, bucketSlotsBeforeReset = slots,
            bucketSlotsAfterReset = BucketSlots(smoke.Service) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference weak, long retained) AllocateIndices(Func<object> create, Action<object> build, int count)
    {
        var indices = new object[count];
        long before = GC.GetTotalMemory(true);
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = create();
            for (int round = 0; round < 3; round++) build(indices[i]);
        }
        long retained = GC.GetTotalMemory(true) - before;
        var weak = new WeakReference(indices[0]);
        GC.KeepAlive(indices);
        return (weak, retained);
    }

    private static object MeasureIndexMemory()
    {
        if (Buckets == null) return new { instances = 0, bytesPerIndex = 0L };
        var scene = FlightScene(300, "far");
        var create = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(Buckets), typeof(object))).Compile();
        var value = Expression.Parameter(typeof(object));
        var buildMethod = Buckets.GetMethod("Build", F)!;
        scene.Refresh();
        var build = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(value, Buckets),
            buildMethod, Expression.Constant(Get(scene.Service, "schedulingTargets"), buildMethod.GetParameters()[0].ParameterType)), value).Compile();
        var history = ((IDictionary)Get(scene.Service, "collisionTargets")!).Values.Cast<object>().First();
        var createRecord = Expression.Lambda<Func<object>>(Expression.Convert(
            Expression.New(history.GetType()), typeof(object))).Compile();
        var recordProbe = new object[1000];
        long recordBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < recordProbe.Length; i++) recordProbe[i] = createRecord();
        long recordBytes = (GC.GetAllocatedBytesForCurrentThread() - recordBefore) / recordProbe.Length;
        GC.KeepAlive(recordProbe);
        const int count = 1000;
        var (weak, retained) = AllocateIndices(create, build, count);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!weak.IsAlive, "candidate indices are collectible with their service");
        GC.KeepAlive(scene);
        return new { instances = count, bytesPerIndex = retained / count,
            bytesPerTargetRecord = recordBytes,
            population = "300 friendly + one hostile entity, three builds; bucket storage only; snapshot buffer and history excluded", released = !weak.IsAlive };
    }

    private static SpaceObject? Hit(Scene scene, SpaceCollision.SweptBody body, bool indexed)
    {
        body.dead = false; body.resolvedHit = false;
        if (indexed)
        {
            scene.bodies.Clear(); scene.bodies.Add(body); scene.Refresh(); scene.resolve();
            return body.resolvedHit ? body.resolvedHitDefender : null;
        }
        var result = Query(scene.universe, body, true);
        return result.hit ? (SpaceObject)Get(result.contact!, "defender")! : null;
    }

    private static (bool hit, object? contact) Query(UniverseManager universe,
        SpaceCollision.SweptBody body, bool reference = false, bool refresh = true)
    {
        var service = universe.Projectiles;
        if (refresh) typeof(SpaceProjectileService).GetMethod("RefreshCollisionSchedulingTargets", F)!
            .Invoke(service, new object?[] { false });
        var targets = (IList)Get(service, "schedulingTargets")!;
        object buckets = Get(service, "collisionBuckets")!;
        if (reference)
        {
            // Test-only full snapshot enumeration; the production DLL has no full-scan path.
            buckets = Activator.CreateInstance(Buckets!, true)!;
            var all = (IList)Get(buckets, "passive")!;
            for (int i = 0; i < targets.Count; i++) all.Add(i);
        }
        object?[] args = { universe, universe.objects, targets,
            Get(service, "collisionTargetMotionThisTick"), buckets, body, null, null };
        exactReference = reference;
        try
        {
            bool hit = (bool)typeof(SpaceCollision).GetMethod("FindFirstContact", F)!.Invoke(null, args)!;
            return (hit, args[7]);
        }
        finally { exactReference = false; }
    }

    internal static bool FindContact(object?[] args)
    {
        var universe = (UniverseManager)args[0]!;
        var objects = (List<SpaceObject>)args[1]!;
        var previous = universe.objects.ToArray();
        universe.objects.Clear(); universe.objects.AddRange(objects);
        try
        {
            var result = Query(universe, (SpaceCollision.SweptBody)args[2]!);
            args[4] = result.contact;
            return result.hit;
        }
        finally { universe.objects.Clear(); universe.objects.AddRange(previous); }
    }

    private static void CheckCandidates()
    {
        var scene = new Scene();
        var near = scene.Entity(10, new Vector2(10, 0), scene.friendly);
        var far = scene.Entity(20, new Vector2(20, 0), scene.hostile);
        var attacker = new SpaceObject { objectId = 1, faction = scene.friendly, pose = scene.origin };
        var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = scene.round,
            from = scene.origin.position, to = SpaceTransform.ShipLocalToUniverse(scene.origin, new Vector2(40, 0)),
            sweepRadius = 0, ignoreNonHostileProjectiles = true,
            onStructureImpact = (_, _, _, _, _) => true };
        Check(Hit(scene, body, true) == far, "friendly active bucket excluded");
        body.didRedirect = true;
        Check(Hit(scene, body, true) == near, "reflection restores friendly active bucket");
        body.didRedirect = false;
        body.requiredDefender = near;
        Check(Hit(scene, body, true) == null, "required defender does not override hostility");
        body.ignoreNonHostileProjectiles = false;
        Check(Hit(scene, body, true) == near, "required defender with ordinary geometry");
        body.requiredDefender = null; body.ignoreNonHostileProjectiles = true;
        near.faction = scene.hostile; far.faction = scene.friendly;
        scene.round.GetCompProperties<CompProperties_SpaceProjectile>().hostileTargetsOnly = true;
        Check(Hit(scene, body, true) == far, "hostile-only uses held entity ownership, not bucket faction");
        scene.round.GetCompProperties<CompProperties_SpaceProjectile>().hostileTargetsOnly = false;
        near.faction = null;
        Check(Hit(scene, body, true) == Hit(scene, body, false), "null faction matches existing eligibility");
        scene.universe.objects.Remove(near);
        Check(Hit(scene, body, true) == Hit(scene, body, false), "target removal rebuilds candidates");

        // Actual mixed Map through the indexed path, reusing the existing 1.7 map fixture.
        Map map = (Map)typeof(ProductionChecks).GetMethod("MakeMap", F)!.Invoke(null, new object[] { 400, 32 })!;
        var place = typeof(ProductionChecks).GetMethod("Place", F)!;
        place.Invoke(null, new object[] { map, 401, new IntVec3(8, 0, 16), scene.friendly });
        place.Invoke(null, new object[] { map, 402, new IntVec3(20, 0, 16), scene.hostile });
        var mapped = new MapSpaceObject(400, map, scene.origin) { faction = scene.friendly };
        scene.universe.objects.Clear(); scene.universe.objects.Add(mapped);
        scene.round.GetCompProperties<CompProperties_SpaceProjectile>().hostileTargetsOnly = true;
        body.from = SpaceTransform.MapPointToUniverse(mapped, map, new Vector2(1, 16.5f));
        body.to = SpaceTransform.MapPointToUniverse(mapped, map, new Vector2(30, 16.5f));
        Check(Hit(scene, body, true) == mapped && body.resolvedHitCell.x == 20,
            "mixed map keeps hostile building behind friendly hull");
        SpaceCollision.Forget(map);
    }
    private static void CheckUnits()
    {
        Type direction = typeof(OrbitSphere).GetNestedType("Direction", F)!;
        object Unit(double x, double y, double z) => Activator.CreateInstance(direction, F, null,
            new object[] { x, y, z }, null)!;
        MethodInfo near = typeof(SpaceCollision).GetMethod("NearSegment", F)!;
        MethodInfo chord = typeof(SpaceCollision).GetMethod("ChordCells", F)!;
        MethodInfo normal = typeof(SpaceCollision).GetMethods(F).Single(m => m.Name == "TargetNormalOffset"
            && m.GetParameters()[0].ParameterType == typeof(SpacePose));
        var body = new SpaceCollision.SweptBody();
        foreach (float radiusCells in new[] { 1283.975f, 256795f, 1283975f, 100000000f })
        foreach (float radiusWorld in new[] { 1f, 130f, 10000f })
        {
            Program.SetupSphere(radiusWorld, radiusWorld / radiusCells);
            double radius = OrbitSphere.CellsPerRadian;
            object from = Unit(0, 0, 1);
            Set(body, "fromDirection", from);
            foreach (double length in new[] { 0d, 0.00001d, 0.05d, 0.19d, 0.21d, 0.98d, 1.01d, 70.69d, 500d })
            {
                double angle = length / radius;
                object to = Unit(Math.Sin(angle), 0, Math.Cos(angle));
                Set(body, "toDirection", to);
                // Independent spherical chord identity, including exact zero and sub-cell segments.
                double expected = 2d * radius * Math.Sin(angle / 2d);
                float actual = (float)chord.Invoke(null, new[] { from, to })!;
                Check(Math.Abs(actual - expected) <= Math.Max(1e-9, expected * 2e-6), "chord uses cells across planet display scales");
                Check((bool)near.Invoke(null, new[] { body, to, (object)0.000001f })!, "endpoint cannot be culled as a degenerate segment");
                object far = Unit(0, Math.Sin(2d / radius), Math.Cos(2d / radius));
                Check(!(bool)near.Invoke(null, new[] { body, far, (object)0.5f })!, "off-segment target remains excluded");
                float offset = (float)normal.Invoke(null, new[] { (object)new SpacePose(Vector3.forward, 0), to })!;
                double expectedOffset = 2d * radius * Math.Pow(Math.Sin(angle / 2d), 2);
                Check(Math.Abs(offset - expectedOffset) <= Math.Max(1e-10, expectedOffset * 2e-6), "normal thickness uses cells without dot cancellation");
            }
            // The production local-to-direction and inverse paths must preserve sub-float-direction offsets.
            var pose = new SpacePose(new Vector3(.001f, -.999f, .002f), .37f);
            MethodInfo toDirection = typeof(SpaceTransform).GetMethod("ShipLocalDirection", F)!;
            MethodInfo toLocal = typeof(SpaceTransform).GetMethods(F).Single(m => m.Name == "UniverseToShipLocal"
                && m.GetParameters()[0].ParameterType == typeof(SpacePose)
                && m.GetParameters()[1].ParameterType == direction);
            foreach (var local in new[] { new Vector2(.01f, -.03f), new Vector2(58.9114f, .61f) })
            {
                object point = toDirection.Invoke(null, new object[] { pose, local })!;
                Vector2 restored = (Vector2)toLocal.Invoke(null, new[] { (object)pose, point })!;
                Check((restored - local).magnitude < 0.00002f, "precise local muzzle survives polar direction mapping");
            }
        }
    }

    private static void CheckProjection()
    {
        CheckUnits();
        var random = new System.Random(1729);
        foreach (float radius in new[] { 1283.975f, 256795f, 1283975f, 10000f, 1000000f, 10000000f, 100000000f })
        {
            var scene = CollisionScene(1, true, false);
            Program.SetupSphere(100, 100 / radius);
            // Long shots exercise the contributor default thickness clipping.
            for (int i = 0; i < 800; i++)
            {
                SpaceObject target = scene.universe.objects[0];
                var origin = new SpacePose(i % 3 == 0 ? Vector3.up
                    : i % 3 == 1 ? new Vector3(.001f, -.999f, .002f) : Vector3.forward, .37f);
                float distance = i % 4 == 0 ? radius * .3f : 50 + (float)random.NextDouble() * 500;
                var angle = (float)random.NextDouble() * 6;
                target.pose = SpaceTransform.RigidPointPose(origin, new Vector2(distance, 0), angle);
                scene.universe.objects.RemoveRange(1, scene.universe.objects.Count - 1);
                var body = scene.bodies[0];
                float offset = i % 4 == 0 ? .59f : i % 4 == 1 ? .61f : i % 4 == 2 ? 0 : 10;
                body.from = SpaceTransform.ShipLocalToUniverse(origin, new Vector2(0, offset));
                body.to = SpaceTransform.ShipLocalToUniverse(origin, new Vector2(distance * 1.2f, offset));
                foreach (bool laser in new[] { false, true })
                {
                    Set(body, "laser", laser);
                    var indexed = Hit(scene, body, true);
                    var exact = Hit(scene, body, false);
                    Check(indexed == exact, $"prefilter preserves default 3D contact: radius={radius}, case={i}, laser={laser}, distance={distance:R}, offset={offset:R}, indexed={indexed?.objectId}, exact={exact?.objectId}, from={body.from.ToString("R")}, to={body.to.ToString("R")}, target={target.pose.position.ToString("R")}");
                    CheckQueryParity(scene, body);
                }
                if (i % 4 == 0)
                {
                    Set(body, "defenderStart", (Func<SpaceObject, float, SpacePose?>)((_, _) =>
                        SpaceTransform.RigidPointPose(target.pose, new Vector2(0, -30), .3f)));
                    Check(Hit(scene, body, true) == Hit(scene, body, false), "relative sweep preserves default 3D contact");
                    CheckQueryParity(scene, body);
                    Set(body, "defenderStart", null);
                }
                body.from = SpaceTransform.ShipLocalToUniverse(target.pose, new Vector2(-4, offset));
                body.to = SpaceTransform.ShipLocalToUniverse(target.pose, new Vector2(i % 2 == 0 ? 4 : -2, offset));
                Set(body, "laser", false);
                CheckQueryParity(scene, body);
            }
        }
    }

    private static void CheckQueryParity(Scene scene, SpaceCollision.SweptBody body)
    {
        (bool hit, int id, IntVec3 cell, float fraction, int random) Read(bool reference)
        {
            body.dead = false;
            Rand.PushState(1729);
            try
            {
                var result = Query(scene.universe, body, reference);
                object contact = result.contact!;
                return (result.hit, result.hit ? ((SpaceObject)Get(contact, "defender")!).objectId : -1,
                    result.hit ? (IntVec3)Get(Get(contact, "ray")!, "cell")! : IntVec3.Invalid,
                    result.hit ? (float)Get(contact, "fraction")! : -1f, Rand.Int);
            }
            finally { Rand.PopState(); }
        }
        Check(Read(false) == Read(true), "same first contact, fraction, cell and random state as unfiltered exact query");
    }

    private static void CheckRoundMutation()
    {
        var scene = CollisionScene(2, false, true, false, 1);
        SpaceObject first = scene.universe.objects[0];
        SpaceObject? created = null;
        scene.bodies[0].onStructureImpact = (_, _, _, _, _) =>
        {
            first.pose = SpaceTransform.RigidPointPose(scene.origin, new Vector2(50, 100), 0);
            created = scene.Entity(20000, new Vector2(60, 0), scene.hostile);
            return true;
        };
        scene.Refresh(); scene.resolve();
        Check(scene.bodies[0].resolvedHitDefender == first && !scene.bodies[1].resolvedHit,
            "new callback target is absent from the current snapshot");
        scene.Refresh();
        scene.bodies[1].dead = false;
        Check(Query(scene.universe, scene.bodies[1]).hit, "new target is visible after next refresh");
        var states = (IDictionary)Get(scene.Service, "collisionTargets")!;
        object record = states[created!.objectId]!;
        float previousRadius = (float)Get(record, "radius")!;
        created.pose = SpaceTransform.RigidPointPose(scene.origin, new Vector2(80, 0), .5f);
        CheckQueryParity(scene, scene.bodies[1]);
        var larger = new AbstractMissile();
        larger.GetDirectlyHeldThings().TryAdd(new Building { def = new ThingDef {
            size = new IntVec2(6, 6), category = ThingCategory.Building,
            comps = new List<CompProperties>() }, thingIDNumber = 20001 }, false);
        typeof(SpaceObject).GetProperty("Payload")!.SetValue(created, larger);
        typeof(SpaceObject).GetProperty("RepresentationVersion")!.SetValue(created, created.RepresentationVersion + 1);
        scene.bodies[1].dead = false;
        Check(!Query(scene.universe, scene.bodies[1], refresh: false).hit,
            "representation mismatch skips the old snapshot");
        Check((float)Get(record, "radius")! == previousRadius, "snapshot does not rewrite radius history");
        int epoch = (int)Get(scene.Service, "collisionTargetEpoch")!;
        scene.Refresh();
        Check((int)Get(scene.Service, "collisionTargetEpoch")! != epoch, "representation replacement invalidates old certificates");
        Check((float)Get(record, "radius")! > previousRadius, "next refresh rebuilds representation bounds");
        scene.universe.objects.Remove(created);
        scene.Refresh();
        Check(!states.Contains(created.objectId), "removed target record released on next refresh");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RetireCandidate(Scene scene, int id)
    {
        scene.Entity(id, new Vector2(40, 0), scene.hostile);
        scene.Refresh();
        var states = (IDictionary)Get(scene.Service, "collisionTargets")!;
        var weak = new WeakReference(states[id]);
        scene.universe.objects.Clear();
        scene.Refresh();
        Check(states.Count == 0, "empty round releases target history");
        return weak;
    }

    private static void CheckCandidateRelease()
    {
        var scene = new Scene();
        var references = Enumerable.Range(0, 100).Select(i => RetireCandidate(scene, 30000 + i)).ToArray();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(references.All(x => !x.IsAlive), "100 create/remove rounds retain no candidate records");
        GC.KeepAlive(scene);
    }

    private static void CheckEmptyCandidates()
    {
        var scene = new Scene();
        for (int i = 0; i < 128; i++) scene.universe.objects.Add(new SpaceObject { objectId = 40000 + i });
        Action refresh = RefreshAction(scene);
        for (int i = 0; i < 10; i++) refresh();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) refresh();
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "invalid empty targets allocate no candidate records each round");
    }
    private delegate void Integrator(SpaceObject obj, ShipPhysics.MassReport report, Vector2 force, float torque,
        float dt, bool ax, bool az, bool aw, float angle, DriveInputBasis? basis);
    private static double CheckDrift()
    {
        var integrate = typeof(ShipPhysics).GetMethod("Integrate", F)!.CreateDelegate<Integrator>();
        var equivalent = new ShipPhysics.MassReport { mass = ShipPhysics.PointMassReport.mass,
            inertia = ShipPhysics.PointMassReport.inertia, comLocal = Vector2.zero,
            allowsAngularMotion = ShipPhysics.PointMassReport.allowsAngularMotion };
        double max = 0;
        foreach (Vector3 direction in new[] { Vector3.forward, Vector3.up, new Vector3(.001f, .999f, .002f) })
        {
            var scene = new Scene();
            var a = scene.Entity(1, Vector2.zero, scene.friendly);
            var b = scene.Entity(2, Vector2.zero, scene.friendly);
            a.pose = new SpacePose(direction, .7f) { velocity = new Vector2(30, -7), angularVelocity = .3f };
            b.pose = a.pose;
            for (int i = 0; i < 600; i++)
            {
                integrate(a, ShipPhysics.PointMassReport, Vector2.zero, 0, 1f / 60, false, false, false, 0, null);
                integrate(b, equivalent, Vector2.zero, 0, 1f / 60, false, false, false, 0, null);
                max = Math.Max(max, OrbitSphere.ArcCells(a.pose.position, b.pose.position));
            }
            Check(max < .1 && (a.pose.velocity - b.pose.velocity).magnitude < .01f,
                "point-mass fast path matches general integrator over 600 ticks");
        }
        return max;
    }
}
