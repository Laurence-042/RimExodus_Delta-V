using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

namespace RigidGeometryExperiment;

// Calls the built 1.7 DLL. Reflection/expression binding is setup only; production
// types remain internal and no alternative geometry is injected into the game.
internal static class ProductionChecks
{
    private static readonly BindingFlags Flags = Program.Fields;
    private static Type PairType => typeof(SpaceTransform).GetNestedType("PairTransform", Flags)!;
    private static ConstructorInfo PairConstructor => PairType.GetConstructor(Flags, null,
        new[] { typeof(SpacePose), typeof(SpacePose) }, null)!;
    private static Func<SpacePose, float, SpacePose>? advance;
    private static Func<SpacePose, float, SpacePose> Advance => advance ??= BindAdvance();
    private static Func<SpacePose, SpacePose, float>? relativeAngle;
    private static Func<SpacePose, SpacePose, float> RelativeAngle => relativeAngle ??=
        typeof(SpaceTransform).GetMethod("RelativeAngle", Flags)!.CreateDelegate<Func<SpacePose, SpacePose, float>>();
    private static int checks;
    private static void Check(bool value, string name)
    { checks++; if (!value) throw new InvalidOperationException("PRODUCTION FAIL: " + name); }

    private static Func<SpacePose, float, SpacePose> BindAdvance()
    {
        var pose = Expression.Parameter(typeof(SpacePose)); var time = Expression.Parameter(typeof(float));
        return Expression.Lambda<Func<SpacePose, float, SpacePose>>(Expression.Block(
            Expression.Call(pose, typeof(SpacePose).GetMethod("Advance", Flags)!, time), pose), pose, time).Compile();
    }

    private static object Pair(SpacePose source, SpacePose target) => PairConstructor.Invoke(new object[] { source, target });
    private static Func<Vector2, Vector2> BindPair(object pair)
    {
        var point = Expression.Parameter(typeof(Vector2));
        return Expression.Lambda<Func<Vector2, Vector2>>(Expression.Call(Expression.Constant(pair, PairType),
            PairType.GetMethod("Apply", Flags)!, point), point).Compile();
    }
    private static D3 Vector(SpacePose pose, string field)
    {
        object value = typeof(SpacePose).GetField(field, Flags)!.GetValue(pose)!;
        var type = value.GetType();
        return new D3((double)type.GetField("x", Flags)!.GetValue(value)!,
            (double)type.GetField("y", Flags)!.GetValue(value)!, (double)type.GetField("z", Flags)!.GetValue(value)!);
    }
    private static SpacePose Pose(double latitude, float angle)
    {
        double lat = latitude * Math.PI / 180;
        return new SpacePose(new Vector3((float)(Math.Cos(lat) * .8), (float)Math.Sin(lat),
            (float)(Math.Cos(lat) * .6)), angle);
    }
    private static D3 FlatPoint(SpacePose pose, Vector2 point, double radius)
    {
        D3 up = Vector(pose, "direction"), x = Vector(pose, "heading").Unit;
        return up * radius + x * point.x + D3.Cross(x, up) * point.y;
    }

    internal static object Run()
    {
        checks = 0;
        var rows = new List<object>();
        foreach (float configuredRadius in new[] { 10000f, 1000000f, 10000000f })
        foreach (double latitude in new[] { 0d, 45d, 89.94d, 89.96d, 90d, -90d })
        {
            Program.SetupSphere(100f, 100f / configuredRadius);
            float radius = OrbitSphere.CellsPerRadian;
            SpacePose source = Pose(latitude, .71f);
            source.velocity = new Vector2(3, -2); source.angularVelocity = .23f;
            SpacePose target = SpaceTransform.RigidPointPose(source, new Vector2(300, -150), -.9f);
            object pair = Pair(source, target); var apply = BindPair(pair);
            Vector2 origin = apply(Vector2.zero);
            var matrix = (Matrix4x4)PairType.GetMethod("Matrix", Flags)!.Invoke(pair,
                new object[] { new Vector3(origin.x, 7f, origin.y) })!;
            var identity = BindPair(Pair(source, source));
            double maxInverse = 0, maxProjection = 0, maxDerivative = 0, maxReanchor = 0;
            double maxAddressRoundtrip = 0, maxAddressVsPair = 0, maxReanchorProjected = 0;
            var anchored = SpaceTransform.RigidPointPose(source, new Vector2(300, 0), 0f);
            var anchoredToOriginal = BindPair(Pair(anchored, source));
            var random = new System.Random(Program.Seed);
            double inverseTolerance = .0002; // float local coordinates, up to 300 cells.
            for (int i = 0; i < 128; i++)
            {
                var point = new Vector2((float)(random.NextDouble() * 300 - 150), (float)(random.NextDouble() * 300 - 150));
                Vector2 mapped = apply(point);
                Vector3 displayed = matrix.MultiplyPoint3x4(new Vector3(point.x, 0f, point.y));
                Check((new Vector2(displayed.x, displayed.z) - mapped).magnitude < .0002f
                    && displayed.y == 7f, "render matrix shares pair projection and altitude");
                Vector3 address = SpaceTransform.ShipLocalToUniverse(source, point);
                maxAddressRoundtrip = Math.Max(maxAddressRoundtrip,
                    (SpaceTransform.UniverseToShipLocal(source, address) - point).magnitude);
                maxAddressVsPair = Math.Max(maxAddressVsPair,
                    (SpaceTransform.UniverseToShipLocal(target, address) - mapped).magnitude);
                object[] inverseArgs = { mapped, Vector2.zero };
                Check((bool)PairType.GetMethod("TryInverse", Flags)!.Invoke(pair, inverseArgs)!, "near-side inverse exists");
                maxInverse = Math.Max(maxInverse, (((Vector2)inverseArgs[1]) - point).magnitude);
                Check((identity(point) - point).sqrMagnitude == 0, "focused identity is exact");
                D3 delta = FlatPoint(source, point, radius) - Vector(target, "direction") * radius;
                D3 right = Vector(target, "heading").Unit;
                D3 up = Vector(target, "direction");
                var independent = new Vector2((float)D3.Dot(delta, right), (float)D3.Dot(delta, D3.Cross(right, up)));
                maxProjection = Math.Max(maxProjection, (mapped - independent).magnitude);
                var before = SpaceTransform.RigidPointPose(Advance(source, -.002f), point, 0f);
                var after = SpaceTransform.RigidPointPose(Advance(source, .002f), point, 0f);
                var at = SpaceTransform.RigidPointPose(source, point, 0f);
                D3 numeric = (Vector(after, "direction") - Vector(before, "direction")) * (radius / .004);
                maxDerivative = Math.Max(maxDerivative, (numeric - Vector(at, "motion")).Length);
                // Actual flat points can change on a sphere-constrained reanchor: report it.
                maxReanchor = Math.Max(maxReanchor, (FlatPoint(anchored, point - new Vector2(300, 0), radius)
                    - FlatPoint(source, point, radius)).Length);
                maxReanchorProjected = Math.Max(maxReanchorProjected,
                    (anchoredToOriginal(point - new Vector2(300, 0)) - point).magnitude);
            }
            Check(maxInverse <= inverseTolerance && maxProjection <= inverseTolerance, "display inverse and direct frame projection");
            Check(maxDerivative < .002, "production point velocity differentiates the accepted mapping");
            var original = source;
            for (int i = 0; i < 10000; i++)
            {
                source = SpaceTransform.RigidPointPose(source, new Vector2(300, -150), 0f);
                source = SpaceTransform.RigidPointPose(source, new Vector2(-300, 150), 0f);
            }
            double repeatedPosition = (Vector(source, "direction") - Vector(original, "direction")).Length * radius;
            double repeatedVelocity = (Vector(source, "motion") - Vector(original, "motion")).Length;
            Check(repeatedPosition < .001 && repeatedVelocity < .01, "zero-time reanchor roundtrips do not accumulate material drift");
            rows.Add(new { radius, latitude, maxInverse, maxProjection, maxDerivative, maxReanchor,
                maxReanchorProjected, maxAddressRoundtrip, maxAddressVsPair,
                repeatedPosition, repeatedVelocity, repeatedAngle = Math.Abs(RelativeAngle(source, original)) });
        }
        Program.SetupSphere(100, .0001f);
        SpacePose saved = Pose(89.96, .37f); saved.velocity = new Vector2(3, 4); saved.angularVelocity = -.2f;
        SpacePose restored = default;
        string path = Path.Combine(Program.Repo, "Source/obj/RigidGeometryExperiment/ProductionMigration/pose-1.7.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        typeof(Prefs).GetField("data", Flags)!.SetValue(null,
            RuntimeHelpers.GetUninitializedObject(typeof(PrefsData)));
        try
        {
            Scribe.saver.InitSaving(path, "pose"); saved.ExposeData(); Scribe.saver.FinalizeSaving();
            Scribe.loader.InitLoading(path); restored.ExposeData(); Scribe.loader.FinalizeLoading();
        }
        finally { Scribe.ForceStop(); }
        Check(saved.Equals(restored), "real 1.7 Scribe preserves every pose fact");
        for (int i = 0; i < 600; i++) { saved = Advance(saved, 1f / 60); restored = Advance(restored, 1f / 60); }
        Check(saved.Equals(restored), "motion resumes identically after Scribe");
        object back = Pair(new SpacePose(Vector3.forward, 0), new SpacePose(Vector3.back, 0));
        Check(!(bool)PairType.GetProperty("Valid", Flags)!.GetValue(back)!, "backside is outside local projection domain");
        CheckSelectiveHits();
        CheckHullEligibility();
        CheckThreatPrediction();
        var lifetime = CheckMapCacheLifetime();
        var poseArray = new SpacePose[20000];
        long stride = Unsafe.ByteOffset(ref poseArray[0], ref poseArray[1]).ToInt64();
        return new { checks, rows, poseBytes = Unsafe.SizeOf<SpacePose>(), poseArrayStride = stride,
            poseArrayPayloadBytes = stride * poseArray.LongLength,
            pairBytes = System.Runtime.InteropServices.Marshal.SizeOf(PairType), lifetime,
            scope = "1.7 production geometry, derivatives, reanchor accumulation, actual Scribe and managed layout; gameplay/renderer not started" };
    }

    private static void CheckSelectiveHits()
    {
        Game game = Current.Game;
        typeof(Game).GetField("maps", Flags)!.SetValue(game, new List<Map>());
        var universe = new UniverseManager(game);
        game.components = new List<GameComponent> { universe, new RimExodus.Maps.MapRuntime(game) };
        game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        var friendly = new Faction { def = new FactionDef { defName = "GeometryFriendly" } };
        var hostile = new Faction { def = new FactionDef { defName = "GeometryHostile" } };
        typeof(Faction).GetField("relations", Flags)!.SetValue(friendly,
            new List<FactionRelation> { new(hostile, FactionRelationKind.Hostile) });
        typeof(Faction).GetField("relations", Flags)!.SetValue(hostile,
            new List<FactionRelation> { new(friendly, FactionRelationKind.Hostile) });
        var shape = new ThingDef { defName = "GeometryBody", category = ThingCategory.Building,
            size = new IntVec2(2, 2), passability = Traversability.Impassable };
        SpacePose origin = new SpacePose(Vector3.forward, 0);
        SpaceObject Entity(int id, float x, Faction containerFaction, Faction actualFaction)
        {
            var thing = new Building { def = shape, stackCount = 1 };
            typeof(Thing).GetField("factionInt", Flags)!.SetValue(thing, actualFaction);
            var payload = new AbstractMissile();
            Check(payload.GetDirectlyHeldThings().TryAdd(thing, false), "real held entity fixture");
            var result = new SpaceObject { objectId = id, faction = containerFaction,
                pose = SpaceTransform.RigidPointPose(origin, new Vector2(x, 0), 0) };
            typeof(SpaceObject).GetProperty("Payload")!.SetValue(result, payload);
            return result;
        }
        var attacker = new SpaceObject { objectId = 1, faction = friendly, pose = origin };
        var first = Entity(2, 10, hostile, friendly); // Deliberately opposite container affiliation.
        var second = Entity(3, 20, friendly, hostile);
        var props = new CompProperties_SpaceProjectile { hostileTargetsOnly = true };
        var projectile = new ThingDef { defName = "GeometryRound", comps = new List<CompProperties> { props } };
        var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = projectile,
            from = SpaceTransform.ShipLocalToUniverse(origin, Vector2.zero),
            to = SpaceTransform.ShipLocalToUniverse(origin, new Vector2(40, 0)), sweepRadius = 0 };
        SpaceObject? Hit()
        {
            object?[] args = { universe, new List<SpaceObject> { second, first }, body, null, null };
            bool hit = ProjectileChecks.FindContact(args);
            return hit ? (SpaceObject)args[4]!.GetType().GetField("defender", Flags)!.GetValue(args[4])! : null;
        }
        Check(Hit() == second, "enemy-only uses actual entity faction, skipping the nearer friendly body");
        props.hostileTargetsOnly = false;
        Check(Hit() == first, "ordinary rounds keep the earliest actual contact");
        body.requiredDefender = second;
        Check(Hit() == second, "boarding required defender excludes nearer geometry");
        body.requiredDefender = null;
        first.faction = friendly; second.faction = hostile;
        body.ignoreNonHostileProjectiles = true;
        Check(Hit() == second, "non-hostile active projectiles pass each other");
        body.didRedirect = true;
        Check(Hit() == first, "redirected rounds retain the existing filter exception");
    }

    private static void CheckThreatPrediction()
    {
        Type type = typeof(SpacePose).Assembly.GetType("DeltaV.CombatWeaponThreat")!;
        var weapon = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon {
            range = 1000, fireArcDeg = 360, cooldownTicks = 60, baseSpreadDeg = 2 },
            parent = new Building { def = new ThingDef { comps = new List<CompProperties>() }, Rotation = Rot4.East } };
        var projectile = new ThingDef { comps = new List<CompProperties> { new CompProperties_SpaceProjectile() } };
        double? referenceRate = null, referenceTime = null;
        foreach (double latitude in new[] { 0d, 45d, 89.94d, 89.96d, 90d, -90d })
        {
            SpacePose start = Pose(latitude, .27f);
            start.velocity = SpaceTransform.Rotate(new Vector2(0, 300), start.angle);
            start.angularVelocity = .23f;
            object threat = Activator.CreateInstance(type, Flags, null,
                new object[] { start, 1f, 1f, weapon, projectile, 20, 100f, 200f, 3f }, null)!;
            SpacePose stepped = start;
            for (int i = 0; i < 180; i++) stepped = Advance(stepped, 1f / 60);
            Vector3 position = (Vector3)type.GetField("position", Flags)!.GetValue(threat)!;
            float angle = (float)type.GetField("shipAngle", Flags)!.GetValue(threat)!;
            Vector2 velocity = (Vector2)type.GetField("velocity", Flags)!.GetValue(threat)!;
            Check(OrbitSphere.ArcCells(position, stepped.position) < .1f
                && Math.Abs(RelativeAngle(new SpacePose(position, angle), stepped)) < .0001f
                && (velocity - stepped.velocity).magnitude < .01f,
                "threat prediction agrees with 180 production steps across polar charts");
            SpacePose target = SpaceTransform.RigidPointPose(stepped, new Vector2(90, 20), 1.2f);
            object?[] args = { target.position, target.velocity, new Vector2(2, 12), target.angle,
                Vector2.zero, 0f, 0f };
            type.GetMethod("Score", Flags)!.Invoke(threat, args);
            double rate = (float)args[5]!, time = (float)args[6]!;
            Check(double.IsFinite(rate) && rate > 0 && double.IsFinite(time), "finite nonzero threat score");
            referenceRate ??= rate; referenceTime ??= time;
            Check(Math.Abs(rate - referenceRate.Value) < referenceRate.Value * .005
                && Math.Abs(time - referenceTime.Value) < .005,
                "same local threat geometry is invariant under geographic chart changes");
        }
    }

    private static void CheckHullEligibility()
    {
        Program.SetupSphere(100, .0001f);
        Type viewType = typeof(SpaceCollision).GetNestedType("TargetView", Flags)!;
        Type motionType = typeof(SpaceCollision).GetNestedType("HullMotion", Flags)!;
        var constructor = motionType.GetConstructors(Flags).Single();
        var pair = typeof(SpaceCollision).GetMethod("TryHullPair", Flags)!;
        var faction = new Faction { def = new FactionDef { defName = "HullEligibility" } };
        var maps = new[] { MakeMap(700, 32), MakeMap(701, 32) };
        var owners = new SpaceObject[2];
        var motions = new object[2];
        var origin = new SpacePose(Vector3.forward, 0);
        for (int i = 0; i < 2; i++)
        {
            for (int y = 3; y <= 28; y++)
            {
                Place(maps[i], 10000 + i * 100 + y * 2, new IntVec3(3, 0, y), faction);
                Place(maps[i], 10001 + i * 100 + y * 2, new IntVec3(28, 0, y), faction);
            }
            var from = SpaceTransform.RigidPointPose(origin, new Vector2(i * 32, 0), 0);
            var to = SpaceTransform.RigidPointPose(from, new Vector2(i == 0 ? 6 : -6, 0), 0);
            owners[i] = new MapSpaceObject(700 + i, maps[i], to);
            var view = viewType.GetMethod("Of", Flags)!.Invoke(null, new object[] { owners[i] });
            motions[i] = constructor.Invoke(new[] { view, from, (object)to });
            motionType.GetMethod("RefreshSurface", Flags)!.Invoke(motions[i], null);
        }
        var counts = new Dictionary<(SpaceObject, IntVec3), int>();
        Func<SpaceObject, IntVec3, bool> enabled = (owner, cell) =>
        {
            var key = (owner, cell);
            counts[key] = counts.GetValueOrDefault(key) + 1;
            return true;
        };
        object?[] args = { motions[0], motions[1], 0f, enabled, null, null };
        Check((bool)pair.Invoke(null, args)!, "real hulls contact with enabled source cells");
        Check(counts.Count > 1 && counts.Values.Max() == 1, "source eligibility read once per cell per nonrotating sweep");
        object hit = args[4]!;
        float time = (float)hit.GetType().GetField("time", Flags)!.GetValue(hit)!;
        args[3] = (Func<SpaceObject, IntVec3, bool>)((owner, _) => owner == owners[1]);
        Check((bool)pair.Invoke(null, args)! && (float)args[4]!.GetType().GetField("time", Flags)!.GetValue(args[4])! == time,
            "one enabled side preserves first contact");
        args[3] = (Func<SpaceObject, IntVec3, bool>)((_, _) => false);
        Check(!(bool)pair.Invoke(null, args)!, "eligibility is reread on next sweep; both disabled pass through");
        foreach (Map map in maps) { SpaceCollision.Forget(map); Find.Maps.Remove(map); }
    }

    private static Map MakeMap(int id, int width)
    {
        StatDefOf.MaxHitPoints ??= new StatDef { defName = "GeometryMaxHP", defaultBaseValue = 100,
            workerClass = typeof(StatWorker) };
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.uniqueID = id;
        map.info = new MapInfo { Size = new IntVec3(width, 1, width),
            parent = (ShipPocketParent_DeltaV)RuntimeHelpers.GetUninitializedObject(typeof(ShipPocketParent_DeltaV)) };
        map.cellIndices = new CellIndices(map);
        map.events = new MapEvents(map);
        map.components = new List<MapComponent> { new SubstructureOwnership(map) };
        map.terrainGrid = new TerrainGrid(map);
        map.thingGrid = new ThingGrid(map);
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.spawnedThings = new ThingOwner<Thing>(map);
        Find.Maps.Add(map);
        return map;
    }

    private static Building Place(Map map, int id, IntVec3 point, Faction faction)
    {
        var def = new ThingDef { defName = "GeometryWall" + id, shortHash = (ushort)id,
            category = ThingCategory.Building, size = IntVec2.One, passability = Traversability.Impassable,
            useHitPoints = true, destroyable = true, building = new BuildingProperties(),
            comps = new List<CompProperties>(), thingClass = typeof(Building) };
        var building = new Building { def = def, thingIDNumber = id, Position = point, Rotation = Rot4.North };
        typeof(Thing).GetField("mapIndexOrState", Flags)!.SetValue(building, (sbyte)Find.Maps.IndexOf(map));
        typeof(Thing).GetField("factionInt", Flags)!.SetValue(building, faction);
        map.listerThings.AllThings.Add(building);
        var lists = (Dictionary<ThingDef, List<Thing>>)typeof(ListerThings).GetField("listsByDef", Flags)!.GetValue(map.listerThings)!;
        lists.Add(def, new List<Thing> { building });
        ((ThingOwner<Thing>)map.spawnedThings).InnerListForReading.Add(building);
        map.thingGrid.Register(building);
        return building;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference surface, int before, int after, long boundaryBytes) AllocateMapCache()
    {
        Map map = MakeMap(301, 32);
        var friendly = new Faction { def = new FactionDef { defName = "GeometryMapFriendly" } };
        var hostile = new Faction { def = new FactionDef { defName = "GeometryMapHostile" } };
        typeof(Faction).GetField("relations", Flags)!.SetValue(friendly,
            new List<FactionRelation> { new(hostile, FactionRelationKind.Hostile) });
        typeof(Faction).GetField("relations", Flags)!.SetValue(hostile,
            new List<FactionRelation> { new(friendly, FactionRelationKind.Hostile) });
        var first = Place(map, 301, new IntVec3(8, 0, 16), friendly);
        var second = Place(map, 302, new IntVec3(20, 0, 16), hostile);
        var owner = new MapSpaceObject(301, map, new SpacePose(Vector3.forward, 0)) { faction = friendly };
        var props = new CompProperties_SpaceProjectile { hostileTargetsOnly = true };
        var body = new SpaceCollision.SweptBody { attacker = new SpaceObject { faction = friendly },
            projectileDef = new ThingDef { comps = new List<CompProperties> { props } }, sweepRadius = 0,
            from = SpaceTransform.MapPointToUniverse(owner, map, new Vector2(1, 16.5f)),
            to = SpaceTransform.MapPointToUniverse(owner, map, new Vector2(30, 16.5f)) };
        object?[] args = { Current.Game.GetComponent<UniverseManager>(), new List<SpaceObject> { owner }, body, null, null };
        Check(ProjectileChecks.FindContact(args), "mixed map has an enemy contact");
        object ray = args[4]!.GetType().GetField("ray", Flags)!.GetValue(args[4])!;
        Check(ReferenceEquals(ray.GetType().GetField("building", Flags)!.GetValue(ray), second),
            "mixed map enemy-only uses actual struck building, skipping friendly structure");
        var caches = (System.Collections.IDictionary)typeof(SpaceCollision).GetField("Caches", Flags)!.GetValue(null)!;
        object surface = caches[map]!;
        var boundary = (ulong[])surface.GetType().GetField("boundary", Flags)!.GetValue(surface)!;
        int before = caches.Count;
        var weak = new WeakReference(surface);
        SpaceCollision.Forget(map);
        Check(!caches.Contains(map), "Forget removes the actual production surface");
        Find.Maps.Remove(map);
        return (weak, before, caches.Count, 24L + boundary.LongLength * 8);
    }

    private static object CheckMapCacheLifetime()
    {
        var sample = AllocateMapCache();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!sample.surface.IsAlive, "Forget unsubscribes and releases the surface for GC");
        return new { sample.before, sample.after, sample.boundaryBytes,
            surfaceCollected = !sample.surface.IsAlive, scope = "actual 32x32 collision surface and its subscription, not whole-map/GPU lifetime" };
    }

    internal static object CollisionBench()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
            throw new InvalidOperationException("Set DOTNET_TieredCompilation=0 for serial timing.");
        Program.SetupSphere(100, .0001f);
        typeof(Prefs).GetField("data", Flags)!.SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(PrefsData)));
        CheckSelectiveHits(); // Initialize the same real game services; outside timing.
        var rows = new List<object>();
        Type viewType = typeof(SpaceCollision).GetNestedType("TargetView", Flags)!;
        Type motionType = typeof(SpaceCollision).GetNestedType("HullMotion", Flags)!;
        Type hitType = typeof(SpaceCollision).GetNestedType("HullContact", Flags)!;
        var constructor = motionType.GetConstructor(Flags, null, new[] { viewType, typeof(SpacePose), typeof(SpacePose) }, null)!;
        var pairMethod = typeof(SpaceCollision).GetMethod("TryHullPair", Flags)!;
        foreach (int count in new[] { 2, 8, 24 })
        {
            var maps = new List<Map>(); var owners = new List<SpaceObject>();
            var motions = new List<object>(); var tests = new List<Func<int>>();
            var faction = new Faction { def = new FactionDef { defName = "BenchFaction" } };
            SpacePose origin = new SpacePose(Vector3.forward, .17f);
            for (int i = 0; i < count; i++)
            {
                Map map = MakeMap(1000 + i, 47); maps.Add(map);
                int id = 1000 + i * 200;
                for (int x = 3; x <= 43; x++)
                { Place(map, id++, new IntVec3(x, 0, 3), faction); Place(map, id++, new IntVec3(x, 0, 43), faction); }
                for (int y = 4; y < 43; y++)
                { Place(map, id++, new IntVec3(3, 0, y), faction); Place(map, id++, new IntVec3(43, 0, y), faction); }
                SpacePose from = SpaceTransform.RigidPointPose(origin, new Vector2(i * 45, 0), 0);
                SpacePose to = SpaceTransform.RigidPointPose(from, new Vector2(i % 2 == 0 ? 6 : -6, 0), 0);
                var owner = new MapSpaceObject(1000 + i, map, to); owners.Add(owner);
                object view = viewType.GetMethod("Of", Flags)!.Invoke(null, new object[] { owner })!;
                motions.Add(constructor.Invoke(new[] { view, (object)from, to }));
            }
            long allocation = GC.GetAllocatedBytesForCurrentThread();
            var cold = Stopwatch.StartNew();
            foreach (object motion in motions) motionType.GetMethod("RefreshSurface", Flags)!.Invoke(motion, null);
            cold.Stop(); long coldBytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
            for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
            {
                var hit = Expression.Variable(hitType);
                var call = Expression.Call(pairMethod, Expression.Constant(motions[i], motionType),
                    Expression.Constant(motions[j], motionType), Expression.Constant(0f),
                    Expression.Constant((Func<SpaceObject, IntVec3, bool>)((_, _) => true)), hit,
                    Expression.Constant(null, typeof(List<(IntVec3, IntVec3)>)));
                tests.Add(Expression.Lambda<Func<int>>(Expression.Block(new[] { hit },
                    Expression.Condition(call, Expression.Field(hit, hitType.GetField("samples", Flags)!), Expression.Constant(0)))).Compile());
            }
            int Run() { int sum = 0; foreach (var test in tests) sum += test(); return sum; }
            int expected = Run(); Check(expected > 0, "real hull sweep contacts " + count);
            var timer = Stopwatch.StartNew(); int warm = 0;
            do { Run(); warm++; } while (timer.ElapsedMilliseconds < 200);
            int loops = Math.Clamp((int)(warm * 350d / timer.Elapsed.TotalMilliseconds), 3, 20000);
            allocation = GC.GetAllocatedBytesForCurrentThread(); int gc0 = GC.CollectionCount(0); long checksum = 0;
            timer.Restart();
            for (int i = 0; i < loops; i++) checksum += Run();
            timer.Stop();
            Check(checksum == (long)expected * loops, "stable real hull contact samples");
            rows.Add(new { count, pairs = tests.Count, expected, loops, meanMs = timer.Elapsed.TotalMilliseconds / loops,
                bytesPerIteration = (GC.GetAllocatedBytesForCurrentThread() - allocation) / (double)loops,
                gc0 = GC.CollectionCount(0) - gc0, coldSurfaceMs = cold.Elapsed.TotalMilliseconds, coldSurfaceBytes = coldBytes });
            foreach (Map map in maps) SpaceCollision.Forget(map);
            Find.Maps.Clear();
        }
        return new { rows, poseBytes = Unsafe.SizeOf<SpacePose>(),
            scope = "1.7 actual TryHullPair, all pairs of 2/8/24 47x47 maps, 160 wall cells each, flat ring hulls; actual relative transforms, boundary traversal and grid sweep; no damage, integrator or rendering. Cold surfaces include reflection setup and index creation; timed sweeps have no reflection." };
    }

    // Experimental SIMD only. Actual production pair preparation is expression-bound,
    // with no reflection/boxing in the timed loop. Packing and scalar tails are timed.
    private static double Batch(double tx, double ty, double xx, double xy, double yx, double yy,
        Vector2[] points, bool simd)
    {
        double sum = 0;
        int i = 0;
        if (simd && Vector256.IsHardwareAccelerated)
        {
            for (; i + 4 <= points.Length; i += 4)
            {
                var x = Vector256.Create((double)points[i].x, points[i+1].x, points[i+2].x, points[i+3].x);
                var y = Vector256.Create((double)points[i].y, points[i+1].y, points[i+2].y, points[i+3].y);
                var u = (Vector256.Create(tx) + x * xx) + y * xy;
                var v = (Vector256.Create(ty) + x * yx) + y * yy;
                for (int lane = 0; lane < 4; lane++)
                    sum += Consume((float)u.GetElement(lane), (float)v.GetElement(lane));
            }
        }
        for (; i < points.Length; i++)
            sum += Consume((float)(tx + xx * points[i].x + xy * points[i].y),
                (float)(ty + yx * points[i].x + yy * points[i].y));
        return sum;
    }

    private static double Consume(float x, float y) =>
        CandidateGeometry.RayBox(new P2(x, y), new P2(x + 2, y - .1),
            new P2(-25, -25), new P2(25, 25), out double time) ? 1 + time : x * .00001 + y * .00002;

    private static Func<SpacePose, SpacePose, Vector2[], double> BindBatch(bool simd)
    {
        var source = Expression.Parameter(typeof(SpacePose)); var target = Expression.Parameter(typeof(SpacePose));
        var points = Expression.Parameter(typeof(Vector2[])); var pair = Expression.Variable(PairType);
        var args = new List<Expression>();
        foreach (string field in new[] { "tx", "ty", "xx", "xy", "yx", "yy" })
            args.Add(Expression.Field(pair, PairType.GetField(field, Flags)!));
        args.Add(points); args.Add(Expression.Constant(simd));
        return Expression.Lambda<Func<SpacePose, SpacePose, Vector2[], double>>(
            Expression.Block(new[] { pair }, Expression.Assign(pair, Expression.New(PairConstructor, source, target)),
                Expression.Call(typeof(ProductionChecks).GetMethod(nameof(Batch), Flags)!, args)), source, target, points).Compile();
    }

    internal static object Bench()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
            throw new InvalidOperationException("Set DOTNET_TieredCompilation=0 for serial timing.");
        Program.SetupSphere(100, .0001f);
        var scalar = BindBatch(false); var simd = BindBatch(true);
        var rows = new List<object>();
        SpacePose source = Pose(45, .7f);
        SpacePose target = SpaceTransform.RigidPointPose(source, new Vector2(300, -150), -.9f);
        foreach (int count in new[] { 0, 1, 2, 3, 4, 8, 31, 300, 1200 })
        {
            var points = Enumerable.Range(0, count).Select(i => new Vector2(i % 300 - 150, i % 7 - 3)).ToArray();
            double expected = scalar(source, target, points), actual = simd(source, target, points);
            Check(expected == actual, "SIMD scalar parity including tails " + count);
            object Measure(bool vector)
            {
                var run = vector ? simd : scalar;
                var timer = Stopwatch.StartNew(); int warm = 0; double checksum = 0;
                do { checksum += run(source, target, points); warm++; } while (timer.ElapsedMilliseconds < 150);
                int loops = Math.Clamp((int)(warm * 250d / timer.Elapsed.TotalMilliseconds), 100, 2000000);
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                int gc0 = GC.CollectionCount(0);
                timer.Restart();
                for (int i = 0; i < loops; i++) checksum += run(source, target, points);
                timer.Stop();
                return new { vector, loops, nsPerBatch = timer.Elapsed.TotalNanoseconds / loops,
                    allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated,
                    gc0 = GC.CollectionCount(0) - gc0, checksum };
            }
            rows.Add(new { count, measurements = new[] { Measure(false), Measure(true) } });
        }
        return new { hardwareVector256 = Vector256.IsHardwareAccelerated, rows,
            scope = "Actual production pair preparation plus offline packed transforms and planar box intersections; no grid traversal, damage or game tick. Current hull edge batch is three points." };
    }
}
