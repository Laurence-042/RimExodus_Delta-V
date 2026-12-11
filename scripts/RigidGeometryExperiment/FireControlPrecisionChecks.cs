using System.Collections;
using System.Reflection;
using System.Diagnostics;
using System.Linq.Expressions;
using HarmonyLib;
using DeltaV;
using UnityEngine;
using Verse;

namespace RigidGeometryExperiment;

// Exercise the shipped DLL. Reflection only crosses its internal Direction boundary.
internal static class FireControlPrecisionChecks
{
    private const BindingFlags F = Program.Fields;
    private static readonly Type D = typeof(OrbitSphere).GetNestedType("Direction", F)!;
    private static readonly Type Ballistics = typeof(SpacePose).Assembly.GetType("DeltaV.SpaceWeaponBallistics")!;
    private static readonly MethodInfo LocalDirection = typeof(SpaceTransform).GetMethod("ShipLocalDirection", F)!;
    private static readonly MethodInfo Local = typeof(SpaceTransform).GetMethod("UniverseToShipLocal", F, new[] { typeof(SpacePose), D })!;
    private static readonly MethodInfo Move = typeof(OrbitSphere).GetMethod("Move", F, new[] { D, typeof(Vector2) })!;
    private static readonly MethodInfo Offset = typeof(OrbitSphere).GetMethod("Offset", F, new[] { D, D })!;
    private static readonly MethodInfo Intercept = Ballistics.GetMethod("TrySolveIntercept", F)!;
    private static int checks;
    private static void Check(bool ok, string text)
    { checks++; if (!ok) throw new InvalidOperationException("FIRE PRECISION: " + text); }
    private static object Direction(SpacePose pose) => typeof(SpacePose).GetField("direction", F)!.GetValue(pose)!;
    private static Vector3 View(object point) => (Vector3)D.GetProperty("Vector", F)!.GetValue(point)!;
    private static object Point(SpacePose pose, Vector2 local) => LocalDirection.Invoke(null, new object[] { pose, local })!;
    private static Vector2 Project(SpacePose pose, object point) => (Vector2)Local.Invoke(null, new[] { (object)pose, point })!;
    private static object Moved(object point, Vector2 offset) => Move.Invoke(null, new[] { point, offset })!;
    private static Vector2 Delta(object from, object to) => (Vector2)Offset.Invoke(null, new[] { from, to })!;
    private static WeaponAimInfo Info(object muzzle, Vector2 local, ThingDef? def, float speed, float range = 300)
        => (WeaponAimInfo)typeof(WeaponAimInfo).GetConstructor(F, null,
            new[] { D, typeof(Vector2), typeof(ThingDef), typeof(float), typeof(float), typeof(float) }, null)!
            .Invoke(new object?[] { muzzle, local, def, speed, 0f, range });

    internal static object Run()
    {
        checks = 0;
        var rows = new List<object>();
        int floatCounterexamples = 0;
        foreach (float radius in new[] { 1283.975f, 256795f, 1283975f, 1e8f })
        foreach (double latitude in new[] { 0d, 45d, 89.999d, 90d, -90d })
        {
            Program.SetupSphere(130, 130 / radius);
            double radians = latitude * Math.PI / 180;
            var source = new SpacePose(new Vector3((float)(.8 * Math.Cos(radians)),
                (float)Math.Sin(radians), (float)(.6 * Math.Cos(radians))), .71f);
            double exactError = 0, floatError = 0;
            foreach (Vector2 p in new[] { Vector2.zero, new Vector2(.0001f, -.0002f),
                new Vector2(1.125f, 2.375f), new Vector2(123.125f, -87.375f), new Vector2(299, .03125f) })
            {
                object point = Point(source, p);
                exactError = Math.Max(exactError, (Project(source, point) - p).magnitude);
                floatError = Math.Max(floatError, (SpaceTransform.UniverseToShipLocal(source, View(point)) - p).magnitude);
                var target = (CombatTarget)typeof(CombatTarget).GetMethod("At", F, new[] { D })!.Invoke(null, new[] { point })!;
                Check(target.TryResolve(null!, out var resolved), "point target resolves without a container");
                Check((Project(source, Direction(resolved.Pose)) - p).magnitude <= .0002f, "target retains precise point");
                var request = typeof(WeaponFireRequest).GetConstructor(F, null,
                    new[] { D, typeof(CombatTarget), typeof(bool) }, null)!.Invoke(new object[] { point, target, true });
                Check(typeof(WeaponFireRequest).GetField("AimDirection", F)!.GetValue(request)!.Equals(point), "request retains the same point");
                Check(typeof(WeaponAimInfo).GetField("MuzzleDirection", F)!.GetValue(Info(point, p, null, 30))!.Equals(point), "aim input retains the same muzzle");
            }
            Check(exactError <= .0002, $"local roundtrip radius={radius} latitude={latitude}: {exactError}");
            if (floatError > .0002) floatCounterexamples++;
            object muzzle = Point(source, new Vector2(3.125f, -1.75f));
            foreach (float distance in new[] { .01f, 15f, 299f })
            foreach (bool moving in new[] { false, true })
            {
                var target = SpaceTransform.RigidPointPose(source, new Vector2(distance, 2.5f), .2f);
                source.velocity = moving ? new Vector2(8, -3) : Vector2.zero;
                source.angularVelocity = moving ? .07f : 0;
                target.velocity = moving ? new Vector2(-2, 4) : Vector2.zero;
                object[] args = { muzzle, source, target, 50f, Activator.CreateInstance(D)! };
                Check((bool)Intercept.Invoke(null, args)!, "intercept exists");
                Vector2 p = Delta(muzzle, Direction(target));
                var transport = typeof(SpaceTransform).GetMethod("TransportVelocity", F, new[] { typeof(SpacePose), D })!;
                var velocity = typeof(SpaceTransform).GetMethod("VelocityAtUniversePoint", F, new[] { typeof(SpacePose), D })!;
                Vector2 v = (Vector2)transport.Invoke(null, new[] { (object)target, muzzle })!
                    - (Vector2)velocity.Invoke(null, new[] { (object)source, muzzle })!;
                // Independent quadratic in double, then compare the spherical displacement.
                double a = (double)v.x * v.x + (double)v.y * v.y - 2500;
                double b = 2 * ((double)p.x * v.x + (double)p.y * v.y);
                double c = (double)p.x * p.x + (double)p.y * p.y;
                double t = (-b - Math.Sqrt(b * b - 4 * a * c)) / (2 * a);
                Vector2 expected = new((float)(p.x + v.x * t), (float)(p.y + v.y * t));
                Check((Delta(muzzle, args[4]) - expected).magnitude <= .0002f, "moving/rotating intercept agrees with double quadratic");
            }
            rows.Add(new { radius, latitude, stress = radius == 1e8f, exactError, floatError });
        }
        Check(floatCounterexamples > 0, "float views demonstrably lose local precision");
        OrbitSphere.ClearCache();
        Check(((IDictionary)typeof(OrbitSphere).GetField("CellsPerRadianByLayer", F)!.GetValue(null)!).Count == 0,
            "world/load cache clearing releases derived cell radii");
        typeof(Program).GetField("layer", F)!.SetValue(null, null);
        using (var scene = new ThreatFieldProductionBridge.Scene(2, 1))
        {
            Program.SetupSphere(130, 130 / 1283975f);
            var source = scene.Bodies[0];
            source.pose = new SpacePose(new Vector3(.3f, .8f, .4f), .71f) { velocity = new Vector2(8, -3), angularVelocity = .07f };
            object muzzle = Point(source.pose, new Vector2(3.125f, -1.75f));
            object point = Moved(muzzle, new Vector2(40, 3));
            var info = Info(muzzle, new Vector2(3.125f, -1.75f), null, 50);
            Type tracking = typeof(SpacePose).Assembly.GetType("DeltaV.WeaponTrackingAim")!;
            object prepared = tracking.GetConstructors(F).Single().Invoke(new[] { (object)info, point });
            MethodInfo matches = tracking.GetMethod("Matches", F)!;
            Check((bool)matches.Invoke(prepared, new object[] { info })!, "same tick and input reuse");
            object shifted = Moved(muzzle, new Vector2(.0001f, 0));
            Check(!(bool)matches.Invoke(prepared, new object[] { Info(shifted, info.MuzzleMap, null, 50) })!, "sub-float muzzle movement rejects reuse");
            Check(!(bool)matches.Invoke(prepared, new object[] { Info(muzzle, info.MuzzleMap, null, 51) })!, "speed change rejects reuse");
            ThreatFieldProductionBridge.Tick(Find.TickManager.TicksGame + 1);
            Check(!(bool)matches.Invoke(prepared, new object[] { info })!, "another tick rejects reuse");
            CheckLaunches(scene, muzzle);
            CheckFanTransaction(scene);
            CheckCoverageAndDisplay(scene, muzzle);
        }
        return new { passed = true, checks, rows, floatCounterexamples,
            scope = "production precise points, independent intercept quadratic, synchronous reuse, ordinary/fan tangent and laser endpoints; native Verb and game rendering require in-game acceptance" };
    }

    private static void CheckFanTransaction(ThreatFieldProductionBridge.Scene scene)
    {
        var source = scene.Bodies[0];
        var gun = scene.Guns[0][0];
        source.Member.Combat.fireControlMode = ShipFireControlMode.Manual;
        gun.WeaponProps.projectilesPerShot = 5;
        gun.WeaponProps.projectileFanHalfAngle = 6;
        gun.WeaponProps.projectileDef.GetCompProperties<CompProperties_SpaceProjectile>().laserRange = 0;
        var info = (WeaponAimInfo)typeof(SpaceWeaponService).GetMethod("AimInfo", F)!.Invoke(null, new object[] { gun, source })!;
        object aim = typeof(SpaceTransform).GetMethod("MapPointDirection", F)!.Invoke(null,
            new object[] { source, source.map, info.MuzzleMap + new Vector2(50, 0) })!;
        var request = (WeaponFireRequest)typeof(WeaponFireRequest).GetConstructor(F, null,
            new[] { D, typeof(CombatTarget), typeof(bool) }, null)!.Invoke(new object[] { aim, default(CombatTarget), true });
        var flights = (IList)typeof(SpaceProjectileService).GetField("projectiles", F)!.GetValue(scene.Universe.Projectiles)!;
        int before = flights.Count;
        var shot = new SpaceWeaponShot(scene.Universe, gun, source, request);
        Check(shot.TryExecute(), "actual fan preparation/launch/commit succeeds");
        Check(flights.Count == before + 5 && gun.CooldownTicksLeft > 0, "fan emits five pellets and commits cooldown");
        object exactMuzzle = typeof(SpaceWeaponShot).GetField("muzzleDirection", F)!.GetValue(shot)!;
        for (int i = before; i < flights.Count; i++)
        {
            var body = (SpaceObject)flights[i]!.GetType().GetProperty("container", F)!.GetValue(flights[i])!;
            Check(Delta(exactMuzzle, Direction(body.pose)).magnitude <= .0002f, "all fan pellets share confirmed precise muzzle");
        }
        int cooldown = gun.CooldownTicksLeft;
        Check(!new SpaceWeaponShot(scene.Universe, gun, source, request).TryExecute()
            && flights.Count == before + 5 && gun.CooldownTicksLeft == cooldown,
            "cooldown rejection creates no pellets and does not commit again");
    }

    private static void CheckCoverageAndDisplay(ThreatFieldProductionBridge.Scene scene, object muzzle)
    {
        var source = scene.Bodies[0];
        var gun = scene.Guns[0][0];
        var covers = typeof(CompSpaceWeapon).GetMethod("Covers", F)!;
        gun.coverage.arc = 360; gun.coverage.range = 100;
        foreach (float range in new[] { 99.99f, 100.01f })
            Check((bool)covers.Invoke(gun, new[] { (object)source, Moved(muzzle, new Vector2(range, 0)), muzzle })! == (range < 100),
                "precise range boundary");
        gun.coverage.arc = 30;
        foreach (float degrees in new[] { 14.99f, 15.1f })
        {
            float angle = source.pose.angle + degrees * Mathf.Deg2Rad;
            object point = Moved(muzzle, new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * 50);
            Check((bool)covers.Invoke(gun, new[] { (object)source, point, muzzle })! == (degrees < 15), "precise arc boundary");
        }
        var display = typeof(SpaceTransform).GetMethod("FocusedDrawPosition", F,
            new[] { typeof(SpaceObject), typeof(Map), D, typeof(float) })!;
        object pointDirection = Point(source.pose, new Vector2(123.125f, -87.375f));
        var original = source.pose;
        var otherOriginal = scene.Bodies[1].pose;
        foreach (var frame in Enumerable.Range(0, 100).Select(i => scene.Bodies[i % 2]))
        {
            var drawn = (Vector3)display.Invoke(null, new object[] { frame, frame.map, pointDirection, 7f })!;
            var expected = SpaceTransform.ShipLocalToMap(frame.map, Project(frame.pose, pointDirection));
            Check((new Vector2(drawn.x, drawn.z) - expected).magnitude <= .0002f && drawn.y == 7,
                "repeated focus projects exact point before float rendering");
        }
        Check(source.pose.Equals(original) && scene.Bodies[1].pose.Equals(otherOriginal), "display does not write absolute states");
        Type safety = typeof(SpacePose).Assembly.GetType("DeltaV.ShipFireSafety")!;
        var clear = safety.GetMethod("ClearAutomaticAllies", F)!;
        source.Member.Combat.fireControlMode = ShipFireControlMode.Automatic;
        source.Member.Combat.avoidFriendlyFire = true;
        scene.Bodies[1].pose = SpaceTransform.RigidPointPose(source.pose, new Vector2(40, 0), 0);
        scene.Bodies[1].faction = source.faction;
        foreach (var building in scene.Bodies[1].map.listerThings.AllThings)
            typeof(Thing).GetField("factionInt", F)!.SetValue(building, source.faction);
        object aim = Direction(scene.Bodies[1].pose);
        Check(!(bool)clear.Invoke(null, new object?[] { scene.Universe, source.Member, Direction(source.pose), aim, null, false })!,
            "automatic safety blocks friendly geometry on precise ray");
        source.Member.Combat.avoidFriendlyFire = false;
        Check((bool)clear.Invoke(null, new object?[] { scene.Universe, source.Member, Direction(source.pose), aim, null, false })!,
            "safety setting retains its existing authority");
        Type personnel = typeof(SpacePose).Assembly.GetType("DeltaV.PawnSpaceWeaponBridge")!;
        var calls = PatchProcessor.GetOriginalInstructions(personnel.GetMethod("TryFire", F)!)
            .Select(i => i.operand).OfType<MethodInfo>().ToArray();
        Check(calls.Count(m => m.DeclaringType == typeof(SpaceTransform) && m.Name == "MapPointDirection") == 2
            && !calls.Any(m => m.Name == "MapPointToUniverse"), "personnel safety has no float universe roundtrip");
        scene.Universe.objects.Clear();
        scene.Universe.ApplyCellsPerTileScale(20000, 100000);
        Check(((IDictionary)typeof(OrbitSphere).GetField("CellsPerRadianByLayer", F)!.GetValue(null)!).Count == 0,
            "actual settings scale entry invalidates cell radius cache");
    }

    internal static object Bench()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0")
            throw new InvalidOperationException("Run serially with DOTNET_TieredCompilation=0.");
        using var scene = new ThreatFieldProductionBridge.Scene(2, 1);
        var source = scene.Bodies[0];
        object precise = Point(source.pose, new Vector2(3, 2));
        var props = new CompProperties_SpaceProjectile { speed = 50, hasMap = false };
        var def = new ThingDef { defName = "LaunchTiming", comps = new List<CompProperties> { props } };
        var spec = SpaceProjectileLaunchSpec.FromDef(props);
        var method = typeof(SpaceProjectileService).GetMethod("LaunchTangent", F);
        bool tangent = method != null;
        method ??= typeof(SpaceProjectileService).GetMethods(F).Single(m => m.Name == "Launch" && m.GetParameters().Length == 13);
        OrbitSphere.Basis(View(precise), out Vector3 east, out _);
        object?[] arguments = { def, source, tangent ? precise : View(precise), tangent ? Vector2.right : east,
            source.faction, null, default(CombatTarget), spec, null, 0f, 0f, null, null };
        var parameters = method.GetParameters();
        var call = Expression.Call(Expression.Constant(scene.Universe.Projectiles), method,
            arguments.Select((v, i) => Expression.Constant(v, parameters[i].ParameterType)));
        var launch = Expression.Lambda<Func<bool>>(call).Compile();
        for (int i = 0; i < 1000; i++) if (!launch()) throw new Exception("warmup launch");
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        const int count = 10000;
        for (int i = 0; i < count; i++) if (!launch()) throw new Exception("timed launch");
        watch.Stop();
        return new { tangent, count, milliseconds = watch.Elapsed.TotalMilliseconds,
            bytesPerLaunch = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)count,
            scope = "real mapless creation and registration with stationary precomputed launch inputs; excludes weapon preparation and gameplay" };
    }

    private static void CheckLaunches(ThreatFieldProductionBridge.Scene scene, object muzzle)
    {
        MethodInfo launch = typeof(SpaceProjectileService).GetMethod("LaunchTangent", F)!;
        var flights = (IList)typeof(SpaceProjectileService).GetField("projectiles", F)!.GetValue(scene.Universe.Projectiles)!;
        var source = scene.Bodies[0];
        Vector2 inherited = (Vector2)typeof(SpaceTransform).GetMethod("VelocityAtUniversePoint", F,
            new[] { typeof(SpacePose), D })!.Invoke(null, new[] { (object)source.pose, muzzle })!;
        foreach (bool laser in new[] { false, true })
        foreach (float angle in new[] { -.1f, -.05f, 0, .05f, .1f })
        {
            var tangent = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            var props = new CompProperties_SpaceProjectile { speed = 50, hasMap = false, laserRange = laser ? 300 : 0 };
            var def = new ThingDef { defName = "PrecisionRound", comps = new List<CompProperties> { props } };
            var spec = SpaceProjectileLaunchSpec.FromDef(props);
            object?[] args = { def, source, muzzle, tangent, source.faction, null, default(CombatTarget), spec, null, 0f, 0f, null, null };
            Check((bool)launch.Invoke(scene.Universe.Projectiles, args)!, "production tangent launch succeeds");
            object flight = flights[flights.Count - 1]!;
            Type type = flight.GetType();
            var body = (SpaceObject)type.GetProperty("container", F)!.GetValue(flight)!;
            Check(Delta(muzzle, Direction(body.pose)).magnitude <= .0002f, "launch origin preserves exact muzzle");
            Check((body.pose.velocity - (inherited + (laser ? Vector2.zero : tangent * 50))).magnitude < .0002f, "launch inherits precise moving/rotating muzzle velocity");
            if (laser)
                Check((Delta(muzzle, type.GetField("laserToDirection", F)!.GetValue(flight)!) - tangent * 300).magnitude <= .0002f, "laser endpoint preserves tangent and range");
        }
    }
}
