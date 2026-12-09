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

// The same driver loads either frozen DLL. Only fixture setup uses reflection;
// timed delegates call production queries/forecasts, not a copied implementation.
internal static class CombatOptimizationChecks
{
    private static readonly BindingFlags F = Program.Fields;
    private static readonly Type Query = typeof(SpaceCollision).GetNestedType("RayQuery", F)!;
    private static readonly Type Forecast = typeof(SpaceCollision).Assembly.GetType("DeltaV.CombatDamageForecast")!;
    private static readonly ConstructorInfo QueryCtor = Query.GetConstructors(F).Single();
    private static readonly bool filtered = QueryCtor.GetParameters().Length == 4;
    private static int checks;
    private static bool SkipModsInit() => false;
    private static void Check(bool value, string name)
    { checks++; if (!value) throw new InvalidOperationException("COMBAT OPTIMIZATION: " + name); }

    private static readonly Func<SpaceObject, bool, Func<IntVec3, Thing, bool>?, object> NewQuery = BindQuery();
    private static Func<SpaceObject, bool, Func<IntVec3, Thing, bool>?, object> BindQuery()
    {
        var obj = Expression.Parameter(typeof(SpaceObject)); var cover = Expression.Parameter(typeof(bool));
        var pass = Expression.Parameter(typeof(Func<IntVec3, Thing, bool>));
        var args = new List<Expression> { obj, Expression.Constant(null, typeof(ShipBase)), cover };
        if (filtered) args.Add(pass);
        return Expression.Lambda<Func<SpaceObject, bool, Func<IntVec3, Thing, bool>?, object>>(
            Expression.Convert(Expression.New(QueryCtor, args), typeof(object)), obj, cover, pass).Compile();
    }

    private static Func<object, HashSet<Thing>?, Thing?> BindRay(Vector2 from, Vector2 direction, float length)
    {
        var query = Expression.Parameter(typeof(object)); var passed = Expression.Parameter(typeof(HashSet<Thing>));
        var method = Query.GetMethod("Next", F)!;
        var hit = Expression.Variable(method.GetParameters()[9].ParameterType.GetElementType()!);
        Expression[] args = method.GetParameters().Select(p => Expression.Default(p.ParameterType.IsByRef
            ? p.ParameterType.GetElementType()! : p.ParameterType)).Cast<Expression>().ToArray();
        args[0] = Expression.Constant(from); args[1] = Expression.Constant(direction); args[2] = Expression.Constant(length);
        args[5] = passed; args[9] = hit; args[10] = Expression.Constant(true);
        var call = Expression.Call(Expression.Convert(query, Query), method, args);
        return Expression.Lambda<Func<object, HashSet<Thing>?, Thing?>>(Expression.Block(new[] { hit },
            Expression.Condition(call, Expression.Field(hit, "building"), Expression.Constant(null, typeof(Thing)))), query, passed).Compile();
    }

    private static Map Map(int id, int size) => (Map)typeof(ProductionChecks).GetMethod("MakeMap", F)!.Invoke(null, new object[] { id, size })!;
    private static Building Wall(Map map, int id, IntVec3 cell)
    {
        var b = (Building)typeof(ProductionChecks).GetMethod("Place", F)!.Invoke(null, new object?[] { map, id, cell, null })!;
        typeof(Thing).GetField("hitPointsInt", F)!.SetValue(b, 100);
        return b;
    }

    internal static object Run(bool timing)
    {
        if (timing && Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
            throw new InvalidOperationException("Use DOTNET_TieredCompilation=0; run A/B serially.");
        Program.SetupSphere(100, .0001f);
        new Harmony("DeltaV.Offline.CombatOptimization").Patch(typeof(ModsConfig).TypeInitializer,
            prefix: new HarmonyMethod(typeof(CombatOptimizationChecks).GetMethod(nameof(SkipModsInit), F)));
        typeof(ModsConfig).GetField("odysseyActive", F)!.SetValue(null, true);
        typeof(Prefs).GetField("data", F)!.SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(PrefsData)));
        var game = Current.Game;
        typeof(Game).GetField("maps", F)!.SetValue(game, new List<Map>());
        game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        game.components = new List<GameComponent> { new UniverseManager(game), new RimExodus.Maps.MapRuntime(game) };
        var rays = new List<object>(); var masks = new List<object>();
        foreach (int count in new[] { -1, 0, 4, 32, 128 })
        {
            var map = Map(3000 + count, count + 8);
            var transparent = new HashSet<Thing>();
            for (int x = 1; x <= count; x++) transparent.Add(Wall(map, 30000 + x, new IntVec3(x, 0, 3)));
            // Same-cell fixture: the first-ranked building is transparent, the second is not.
            var lastCell = new IntVec3(Math.Max(0, count) + 1, 0, 3);
            if (count >= 0) transparent.Add(Wall(map, 31001, lastCell));
            Building blocker = Wall(map, 31000, lastCell);
            var owner = new MapSpaceObject(map.uniqueID, map, new SpacePose(Vector3.forward, 0));
            var next = BindRay(new Vector2(.5f, 3.5f), Vector2.right, count + 6);
            Func<IntVec3, Thing, bool> pass = (_, thing) => thing != null && transparent.Contains(thing);
            Thing? first = next(NewQuery(owner, false, null), null);
            Check(count < 0 ? first == blocker : transparent.Contains(first!), "fixture starts with the intended opaque/transparent contact");
            Thing? Resolve(bool singlePass)
            {
                object query = NewQuery(owner, false, singlePass ? pass : null);
                if (singlePass) return next(query, null);
                HashSet<Thing>? skipped = null;
                Thing? hit;
                while ((hit = next(query, skipped)) != null && pass(hit.Position, hit)) (skipped ??= new HashSet<Thing>()).Add(hit);
                return hit;
            }
            Check(Resolve(false) == blocker, "legacy exclusion reaches blocker behind transparent same-cell member");
            if (filtered) Check(Resolve(true) == blocker, "single traversal preserves first nontransparent same-cell member");
            long checksum = 0;
            Action step = () => checksum += Resolve(filtered)?.thingIDNumber ?? 0;
            object sample = Measure(step, timing ? 1500 : 1);
            rays.Add(new { count, sample, result = Resolve(filtered)?.thingIDNumber });
            GC.KeepAlive(checksum);
            SpaceCollision.Forget(map); Find.Maps.Remove(map);
        }
        foreach (int size in new[] { 8, 32 })
        foreach (float probability in new[] { 0f, .35f, 1f })
            masks.Add(Masks(size, probability, timing));
        return new { checks, rays, masks, commandBytes = System.Runtime.CompilerServices.Unsafe.SizeOf<WeaponControlCommand>(),
            scope = "1.7 production ray filtering and complete fresh forecast observation/eight masks; no game/rendering or full planner timing" };
    }

    private static object Measure(Action step, int count)
    {
        for (int i = 0; i < Math.Min(80, count); i++) step();
        long bytes = GC.GetAllocatedBytesForCurrentThread(); int gc = GC.CollectionCount(0);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++) step();
        double ms = (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
        return new { count, msPerCall = ms / count, bytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - bytes) / count,
            gc0 = GC.CollectionCount(0) - gc };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReleaseObservation(Func<object> generate)
    {
        object forecast = generate();
        // The list is owned by Observation and shared with its forecasts, never globally retained.
        object observed = Forecast.GetField("probabilities", F)?.GetValue(forecast) ?? forecast;
        return new WeakReference(observed);
    }

    private static object Masks(int size, float probability, bool timing)
    {
        var map = Map(4000, size + 4);
        var floor = new TerrainDef { defName = "ForecastDeck", tags = new List<string> { "Substructure" }, isFoundation = true };
        for (int x = 1; x <= size; x++)
        for (int z = 1; z <= size; z++)
        {
            map.terrainGrid.foundationGrid[map.cellIndices.CellToIndex(new IntVec3(x, 0, z))] = floor;
            var wall = Wall(map, 40000 + x * size + z, new IntVec3(x, 0, z));
            wall.def.passability = Traversability.Standable;
            wall.def.fillPercent = .5f;
        }
        var owner = new MapSpaceObject(4000, map, new SpacePose(Vector3.forward, 0));
        var projectile = new ThingDef { defName = "MaskProjectile", comps = new List<CompProperties> { new CompProperties_SpaceProjectile() } };
        DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef { defName = "MaskEffect" + size + probability,
            projectileDefs = new List<ThingDef> { projectile }, buildingHitChance = probability, substructureHitChance = probability });
        SpaceImpactEffects.ResetCache();
        var factory = Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(
            Forecast.GetConstructor(F, null, new[] { typeof(SpaceObject), typeof(ShipBase) }, null)!,
            Expression.Constant(owner, typeof(SpaceObject)), Expression.Constant(null, typeof(ShipBase))), typeof(object))).Compile();
        var sample = Expression.Parameter(typeof(float)); var obj = Expression.Parameter(typeof(object));
        var fire = Expression.Lambda<Action<object, float>>(Expression.Block(Expression.Call(Expression.Convert(obj, Forecast),
            Forecast.GetMethod("Fire", F)!, Expression.Constant(new Vector2(-10, -10)), Expression.Constant(Vector2.left),
            Expression.Constant(1f), Expression.Constant(projectile), Expression.Constant(1f), Expression.Constant(30f),
            Expression.Constant(1f), Expression.Constant(1f), sample), Expression.Empty()), obj, sample).Compile();
        object Generate()
        {
            object forecast = factory();
            for (int i = 0; i < 8; i++) fire(forecast, (i + .5f) / 8);
            return forecast;
        }
        object current = Generate();
        var cover = (IDictionary)Forecast.GetField("cover", F)!.GetValue(current)!;
        var rows = new List<object>();
        foreach (DictionaryEntry entry in cover)
        {
            object mask = entry.Value!;
            var type = mask.GetType();
            var things = (HashSet<Thing>)type.GetField("things", F)!.GetValue(mask)!;
            var cells = (HashSet<IntVec3>)type.GetField("cells", F)!.GetValue(mask)!;
            rows.Add(new { sample = ((ValueTuple<ThingDef, float>)entry.Key).Item2,
                things = things.Select(t => t.thingIDNumber).Order().ToArray(),
                cells = cells.Select(c => c.x * 1000 + c.z).Order().ToArray(),
                skipFloor = type.GetField("skipFloor", F)!.GetValue(mask),
                skipHull = type.GetField("skipHull", F)!.GetValue(mask),
                uncertain = type.GetField("uncertain", F)!.GetValue(mask) });
            if (probability == 0) Check(things.Count == size * size && cells.Count == size * size, "zero probability passes all observed members");
            if (probability == 1) Check(things.Count == 0 && cells.Count == 0, "unit probability passes no observed members");
        }
        Check(cover.Count == 8, "all eight sampling masks exist");
        var measurement = Measure(() => current = Generate(), timing ? 180 : 1);
        var released = ReleaseObservation(Generate);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!released.IsAlive, "released observation/probability cache is collectible");
        // Retained objects after full GC, separate from allocation/timing.
        GC.Collect(); long before = GC.GetTotalMemory(true);
        var retained = new object[120];
        for (int i = 0; i < retained.Length; i++) retained[i] = Generate();
        long retainedBytes = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(retained); GC.KeepAlive(current);
        SpaceCollision.Forget(map); Find.Maps.Remove(map);
        return new { size, probability, measurement, retainedBytesPerObservation = retainedBytes / retained.Length, rows };
    }
}
