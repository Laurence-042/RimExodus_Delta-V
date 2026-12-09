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
    private static object? Get(object o, string name) => o.GetType().GetField(name, F)!.GetValue(o);
    private static void Set(object o, string name, object? value) => o.GetType().GetField(name, F)!.SetValue(o, value);
    private static Action<T, V> Setter<T, V>(Type type, string field)
    {
        var a = Expression.Parameter(typeof(T)); var b = Expression.Parameter(typeof(V));
        return Expression.Lambda<Action<T,V>>(Expression.Assign(Expression.Field(Expression.Convert(a, type), field), b), a, b).Compile();
    }
    private static readonly Action<TickManager, int> TickNumber = Setter<TickManager,int>(typeof(TickManager), "ticksGameInt");
    private static int checks;
    private static bool patched;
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
            if (Buckets == null) resolve = () => SpaceCollision.SweepAndResolve(universe, bodies);
            else
            {
                object buckets = Get(Service, "collisionBuckets")!;
                MethodInfo sweep = typeof(SpaceCollision).GetMethod("SweepAndResolve", F, null,
                    new[] { typeof(UniverseManager), typeof(List<SpaceCollision.SweptBody>), Buckets }, null)!;
                resolve = Expression.Lambda<Action>(Expression.Call(sweep,
                    Expression.Constant(universe), Expression.Constant(bodies), Expression.Constant(buckets, Buckets))).Compile();
            }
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
    private static Scene CollisionScene(int count, bool laser, bool hit, bool mixed = false)
    {
        var scene = new Scene();
        for (int i = 0; i < 40; i++)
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
        if (GetOptional(service, "collisionBuckets") is not object buckets) return 0;
        long count = (int)Get(buckets, "passive")!.GetType().GetProperty("Capacity")!.GetValue(Get(buckets, "passive"))!;
        foreach (object group in (IEnumerable)Get(buckets, "active")!)
        { object list = Get(group, "owners")!; count += (int)list.GetType().GetProperty("Capacity")!.GetValue(list)!; }
        return count;
    }
    internal static object Bench()
    {
        var rows = new List<object>();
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
        checks = 0;
        CheckCandidates();
        CheckProjection();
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
        Check(BucketSlots(smoke.Service) == 0, "reset releases candidate references and capacity");
        var indexMemory = MeasureIndexMemory();
        return new { checks, driftError, puffBytes, indexMemory, bucketSlotsBeforeReset = slots,
            bucketSlotsAfterReset = BucketSlots(smoke.Service) };
    }

    private static object MeasureIndexMemory()
    {
        if (Buckets == null) return new { instances = 0, bytesPerIndex = 0L };
        var scene = FlightScene(300, "far");
        var create = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(Buckets), typeof(object))).Compile();
        var value = Expression.Parameter(typeof(object));
        var owner = Expression.Parameter(typeof(SpaceObject));
        var begin = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(value, Buckets),
            Buckets.GetMethod("Begin", F)!), value).Compile();
        var add = Expression.Lambda<Action<object,SpaceObject>>(Expression.Call(Expression.Convert(value, Buckets),
            Buckets.GetMethod("Add", F)!, owner, Expression.Constant(true)), value, owner).Compile();
        var indices = new object[1000];
        long before = GC.GetTotalMemory(true);
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = create();
            // Include the steady two-group retained capacities observed in production.
            for (int round = 0; round < 3; round++)
            {
                begin(indices[i]);
                foreach (var target in scene.universe.objects) add(indices[i], target);
            }
        }
        long retained = GC.GetTotalMemory(true) - before;
        var weak = new WeakReference(indices[0]);
        Array.Clear(indices);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!weak.IsAlive, "candidate indices are collectible with their service");
        GC.KeepAlive(scene);
        return new { instances = indices.Length, bytesPerIndex = retained / indices.Length,
            population = "300 friendly + one hostile entity, three builds", released = !weak.IsAlive };
    }

    private static SpaceObject? Hit(Scene scene, SpaceCollision.SweptBody body, bool indexed)
    {
        body.dead = false; body.resolvedHit = false;
        if (indexed)
        {
            scene.bodies.Clear(); scene.bodies.Add(body); scene.Refresh(); scene.resolve();
            return body.resolvedHit ? body.resolvedHitDefender : null;
        }
        object?[] args = { scene.universe, scene.universe.objects, body, null, null };
        var laserField = typeof(SpaceCollision.SweptBody).GetField("laser", F);
        object? laser = laserField?.GetValue(body);
        laserField?.SetValue(body, false);
        bool found = (bool)typeof(SpaceCollision).GetMethod("TryFindFirstContact", F)!.Invoke(null, args)!;
        laserField?.SetValue(body, laser);
        return found ? (SpaceObject)Get(args[4]!, "defender")! : null;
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
    private static void CheckProjection()
    {
        var random = new System.Random(1729);
        foreach (float radius in new[] { 10000f, 1000000f, 10000000f })
        {
            var scene = CollisionScene(1, true, false);
            Program.SetupSphere(100, 100 / radius);
            // Long tangent-plane shots: a 3D chord would pass under these targets.
            for (int i = 0; i < 800; i++)
            {
                SpaceObject target = scene.universe.objects[0];
                float distance = i % 4 == 0 ? radius * .3f : 50 + (float)random.NextDouble() * 500;
                var angle = (float)random.NextDouble() * 6;
                target.pose = SpaceTransform.RigidPointPose(scene.origin, new Vector2(distance, 0), angle);
                scene.universe.objects.RemoveRange(1, scene.universe.objects.Count - 1);
                var body = scene.bodies[0];
                float offset = i % 2 == 0 ? 0 : 10;
                body.from = SpaceTransform.ShipLocalToUniverse(scene.origin, new Vector2(0, offset));
                body.to = SpaceTransform.ShipLocalToUniverse(scene.origin, new Vector2(distance * 1.2f, offset));
                Check(Hit(scene, body, true) == Hit(scene, body, false), "laser prefilter preserves projected ray contact");
            }
        }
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
