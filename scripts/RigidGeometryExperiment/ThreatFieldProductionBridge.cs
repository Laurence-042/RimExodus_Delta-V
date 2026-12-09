using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;
using HarmonyLib;
using System.Diagnostics;

namespace RigidGeometryExperiment;

// Bind to the frozen assembly. No copied production rotation, geometry or hit filters.
internal static class ThreatFieldProductionBridge
{
    private static bool SkipScene() => false;
    private static int evaluations;
    private static void CountEvaluation() => evaluations++;
    private static object Get(object instance, string name) => instance.GetType().GetField(name, F)?.GetValue(instance)
        ?? instance.GetType().GetProperty(name, F)!.GetValue(instance)!;
    private static bool NotFlammable(ref bool __result) { __result = false; return false; }
    private static bool PocketTile(ref RimWorld.Planet.PlanetTile __result) { __result = RimWorld.Planet.PlanetTile.Invalid; return false; }
    private static bool Roof(IntVec3 c, RoofDef def, Map ___map, RoofDef[] ___roofGrid)
    { ___roofGrid[___map.cellIndices.CellToIndex(c)] = def; return false; }
    private static bool HitPoints(Building __instance, int value)
    {
        int before = __instance.HitPoints; Set(__instance, "hitPointsInt", value);
        if (__instance.Spawned)
        {
            var index = typeof(UniverseManager).GetProperty("ShipStructure", F)!.GetValue(Current.Game.GetComponent<UniverseManager>())!;
            index.GetType().GetMethod("NotifyHealth", F)!.Invoke(index, new object[] { __instance.Map, __instance, before });
        }
        return false;
    }
    private static bool RemoveBuilding(ThingWithComps __instance)
    {
        if (__instance is not Building building) return true;
        var map = __instance.Map;
        if (map == null) return false;
        var universe = Current.Game.GetComponent<UniverseManager>();
        foreach (var weapon in CompSpaceWeapon.On(__instance)) universe.Weapons.UnregisterWeapon(weapon, map);
        map.thingGrid.Deregister(__instance); map.listerThings.AllThings.Remove(__instance);
        ((ThingOwner<Thing>)map.spawnedThings).InnerListForReading.Remove(__instance);
        Set(__instance, "mapIndexOrState", (sbyte)-2);
        typeof(SubstructureOwnership).GetMethod("UpdateSpawnedBuilding", F)!.Invoke(SubstructureOwnership.For(map), new object[] { __instance });
        return false;
    }
    private static bool MaxHp(ref int __result) { __result = 300; return false; }
    private static void Set(object target, string name, object value)
    {
        Type? type = target.GetType();
        while (type != null)
        {
            var field = type.GetField(name, F);
            if (field != null) { field.SetValue(target, value); return; }
            type = type.BaseType;
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }
    internal sealed class MotionBody : MapSpaceObject
    {
        internal ShipBase Member = null!;
        internal readonly ShipPhysics.MassReport Layout = new() { mass = 1000, inertia = 10000 };
        internal MotionBody(int id, Map map, SpacePose pose) : base(id, map, pose)
        {
            foreach (var direction in new[] { Vector2.right, Vector2.left, Vector2.up, Vector2.down })
                foreach (float side in new[] { -3f, 3f })
                    Layout.thrusters.Add(new ShipPhysics.Thruster { dir = direction, localPos = new(side, side), operational = true, thrust = 2000 });
        }
        public override IEnumerable<ShipBase> Ships { get { if (Member != null && Member.IsValid) yield return Member; } }
        protected override ShipPhysics.MassReport MotionReport => Layout;
        public override bool TryGetDrive(DriveSubject subject, out DeltaV.DriveInfo info) { info = ReadDriveInfo(); return true; }
        public override DriveResult ApplyDrive(DriveSubject subject, DriveControl control, float dt, out float torque)
            => ExecuteDrive(Layout, 0, subject, control, dt, out torque);
    }
    // Real maps and components; only native scene notifications are suppressed.
    internal sealed class Scene : IDisposable
    {
        internal readonly UniverseManager Universe;
        internal readonly MotionBody[] Bodies;
        internal readonly CompSpaceWeapon[][] Guns;
        private readonly object[] planners;
        private readonly Func<bool>[] plan;
        private readonly Action[] autoFire;
        private readonly Action frameActions;
        private readonly List<Building> buildings = new();
        private readonly int[] targets;
        internal int Damage(int team) => buildings.Where(b => (b.thingIDNumber / 1000 - 600) % 2 == team).Sum(b => 300 - Math.Max(0, b.HitPoints));
        private readonly Harmony patch = new("DeltaV.Offline.ThreatField");
        private readonly SpaceImpactEffectDef effect;
        internal Scene(int count, int guns, int seed = 1729, int scenario = 0, bool mirrored = false)
        {
            Program.SetupSphere(100, .0001f);
            LanguageDatabase.activeLanguage = new LoadedLanguage("English");
            LanguageDatabase.defaultLanguage = LanguageDatabase.activeLanguage;
            Set(LanguageDatabase.activeLanguage, "workerInt", new LanguageWorker_English());
            patch.Patch(typeof(ModsConfig).TypeInitializer, prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(SkipScene)));
            typeof(ModsConfig).GetField("odysseyActive", F)!.SetValue(null, true);
            typeof(Prefs).GetField("data", F)!.SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(PrefsData)));
            var mod = (DeltaVMod)RuntimeHelpers.GetUninitializedObject(typeof(DeltaVMod));
            typeof(DeltaVMod).GetField("<Settings>k__BackingField", F)!.SetValue(mod, new DeltaVSettings());
            ((Dictionary<Type, Mod>)typeof(LoadedModManager).GetField("runningModClasses", F)!.GetValue(null)!)[typeof(DeltaVMod)] = mod;
            patch.Patch(AccessTools.PropertyGetter(typeof(Thing), "MaxHitPoints"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(MaxHp)));
            patch.Patch(AccessTools.PropertyGetter(typeof(MapInfo), "Tile"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(PocketTile)));
            patch.Patch(AccessTools.PropertySetter(typeof(Building), "HitPoints"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(HitPoints)));
            patch.Patch(AccessTools.Method(typeof(TerrainGrid), "DoTerrainChangedEffects"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(SkipScene)));
            patch.Patch(AccessTools.Method(typeof(RoofGrid), "SetRoof"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(Roof)));
            foreach (string name in new[] { "Patch_TerrainGrid_RemoveFoundation_Ownership", "Patch_ShipStructure_Terrain" })
                patch.CreateClassProcessor(typeof(SpacePose).Assembly.GetType("DeltaV." + name)!).Patch();
            foreach (string method in new[] { "RegisterImpactFx", "RegisterShotVisuals", "RecordBeamSegment", "NotifyFoundationDestroyed" })
                patch.Patch(AccessTools.Method(typeof(SpaceProjectileService), method), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(SkipScene)));
            foreach (var method in new[] { AccessTools.Method(typeof(ImpactSoundUtility), "PlayImpactSound"),
                AccessTools.Method(typeof(DamageWatcher), "Notify_DamageTaken"), AccessTools.Method(typeof(Faction), "Notify_BuildingTookDamage"),
                AccessTools.Method(typeof(Building), "PostApplyDamage") })
                patch.Patch(method, prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(SkipScene)));
            patch.Patch(AccessTools.PropertyGetter(typeof(Thing), "FlammableNow"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(NotFlammable)));
            patch.Patch(AccessTools.DeclaredMethod(typeof(ThingWithComps), "Kill"), prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(RemoveBuilding)));
            Set(Current.Game, "maps", new List<Map>());
            Current.Game.components = new List<GameComponent>();
            Universe = new UniverseManager(Current.Game);
            frameActions = typeof(UniverseManager).GetMethod("RunFrameActions", F)!.CreateDelegate<Action>(Universe);
            Current.Game.components.Add(Universe); Current.Game.components.Add(new RimExodus.Maps.MapRuntime(Current.Game));
            Tick(0);
            Current.Game.uniqueIDsManager = new UniqueIDsManager();
            if (DefDatabase<DesignationDef>.DefCount == 0) DefDatabase<DesignationDef>.Add(new DesignationDef { defName = "FieldDesignation" });
            var factions = new[] { new Faction { def = new FactionDef { defName = "FieldA" } }, new Faction { def = new FactionDef { defName = "FieldB" } } };
            for (int i = 0; i < 2; i++) Set(factions[i], "relations", new List<FactionRelation> { new() { other = factions[1 - i], kind = FactionRelationKind.Hostile } });
            var manager = (FactionManager)RuntimeHelpers.GetUninitializedObject(typeof(FactionManager));
            Set(manager, "ofPlayer", factions[0]); Set(Find.World, "factionManager", manager);
            var projectile = new ThingDef { defName = "FieldLaser", category = ThingCategory.Building, thingClass = typeof(Building),
                size = IntVec2.One, building = new BuildingProperties(), comps = new() { new CompProperties_SpaceProjectile {
                    hasMap = false, laserRange = scenario is 6 or 7 ? 0 : 128, speed = 60,
                    guided = scenario == 7, hostileTargetsOnly = scenario == 7 } } };
            DamageDefOf.Bullet = new DamageDef { defName = "FieldDamage", workerClass = typeof(DamageWorker), harmsHealth = true };
            effect = new SpaceImpactEffectDef { defName = "FieldImpact" + seed,
                projectileDefs = new() { projectile }, buildingHitChance = 1,
                attackerEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DestroySelf },
                defenderEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DamageMap, damage = 10,
                    damageDef = DamageDefOf.Bullet, incidenceMinFactor = 1, armorPenetration = 10, substructureBreakThreshold = 60 } };
            DefDatabase<SpaceImpactEffectDef>.Add(effect);
            SpaceImpactEffects.ResetCache();
            Bodies = new MotionBody[count]; Guns = new CompSpaceWeapon[count][]; planners = new object[count]; plan = new Func<bool>[count];
            autoFire = new Action[count];
            targets = Enumerable.Range(0, count).Select(i => i % 2 == 0 ? i + 1 : i - 1).ToArray();
            var data = ThreatFieldBenchmarks.Scene(count, guns, guns, seed);
            var foundation = new TerrainDef { defName = "FieldFoundation", isFoundation = true, tags = new() { "Substructure" } };
            for (int i = 0; i < count; i++)
            {
                int id = 600000 + i * 1000;
                var map = (Map)typeof(ProductionChecks).GetMethod("MakeMap", F)!.Invoke(null, new object[] { id, 21 })!;
                map.roofGrid = new RoofGrid(map); map.edificeGrid = new EdificeGrid(map);
                map.damageWatcher = (DamageWatcher)RuntimeHelpers.GetUninitializedObject(typeof(DamageWatcher));
                map.lordManager = (Verse.AI.Group.LordManager)RuntimeHelpers.GetUninitializedObject(typeof(Verse.AI.Group.LordManager));
                map.lordManager.lords = new List<Verse.AI.Group.Lord>();
                map.floodFiller = new FloodFiller(map);
                map.designationManager = new DesignationManager(map);
                map.listerBuildings = new ListerBuildings();
                map.reservationManager = new Verse.AI.ReservationManager(map);
                map.physicalInteractionReservationManager = new PhysicalInteractionReservationManager();
                map.attackTargetReservationManager = new Verse.AI.AttackTargetReservationManager(map);
                var vacuum = new TerrainDef { defName = "FieldVacuum", exposesToVacuum = true };
                Array.Fill(map.terrainGrid.topGrid, vacuum);
                var source = data.ships[i]; var position = OrbitSphere.Move(Vector3.forward, new Vector2((i % 2 == 0 ? -45 : 45) * (mirrored ? -1 : 1), (i / 2 - count / 4) * 25));
                var body = Bodies[i] = new MotionBody(id, map, new SpacePose(position, source.Heading)) { faction = factions[i % 2] };
                if (mirrored) body.pose.angle += MathF.PI;
                if (scenario == 2) body.pose.velocity = new Vector2(0, i % 2 == 0 ? 6 : -6);
                if (scenario == 3) body.pose.angularVelocity = i % 2 == 0 ? .1f : -.1f;
                var console = new CompDeltaVPilotConsole { isMain = true, shipId = id + 1 };
                Building Add(int thingId, IntVec3 cell, params ThingComp[] comps)
                {
                    var b = (Building)typeof(ProductionChecks).GetMethod("Place", F)!.Invoke(null, new object[] { map, thingId, cell, factions[i % 2] })!;
                    if (comps.Length != 0) Set(b, "comps", comps.ToList());
                    Set(b, "hitPointsInt", 300); b.Rotation = Rot4.East;
                    foreach (var comp in comps) comp.parent = b;
                    buildings.Add(b);
                    return b;
                }
                Add(id + 1, new(10, 0, 10), console);
                var owners = new int[map.cellIndices.NumGridCells];
                foreach (var cell in new CellRect(4, 4, 13, 13))
                {
                    int index = map.cellIndices.CellToIndex(cell); map.terrainGrid.foundationGrid[index] = foundation; owners[index] = id + 1;
                }
                Set(SubstructureOwnership.For(map), "ownerGrid", owners);
                Guns[i] = new CompSpaceWeapon[guns];
                for (int g = 0; g < guns; g++)
                {
                    var weapon = Guns[i][g] = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon {
                        projectileDef = projectile, range = 128, intrinsicAimSkill = 20, topTurret = scenario != 10, cooldownTicks = 90, baseSpreadDeg = 0 } };
                    var traverse = new CompSpaceWeaponTraverse { props = new CompProperties_SpaceWeaponTraverse {
                        turnRateDegPerSec = scenario == 1 ? 180 : scenario == 8 ? 1 : 180 / MathF.PI, mechanicalArcDeg = scenario == 4 ? 120 : 360 } };
                    var host = scenario == 10 ? Add(id + 2 + g, new(5 + g % 11, 0, 5 + g / 11), weapon)
                        : Add(id + 2 + g, new(5 + g % 11, 0, 5 + g / 11), weapon, traverse);
                    if (scenario == 8 && i % 2 == 1) { host.Rotation = Rot4.West; Set(traverse, "currentAngle", MathF.PI); }
                    if (scenario == 5) typeof(CompSpaceWeapon).GetMethod("CommitCooldown", F)!.Invoke(weapon, new object[] { 0, g * 30 });
                }
                body.Member = console.Vessel; body.Member.Combat.weaponsArmed = true;
                if (scenario == 9 && i % 2 == 1)
                    foreach (int x in new[] { 4, 5, 6 }) for (int z = 4; z <= 16; z++) Add(id + 100 + x * 20 + z, new(x, 0, z));
                ((Dictionary<int, string>)typeof(UniverseManager).GetField("structureNames", F)!.GetValue(Universe)!)[id + 1] = "Field ship " + i;
                Universe.RegisterObject(body);
                foreach (var weapon in Guns[i]) Universe.Weapons.RegisterWeapon(weapon);
                Universe.Controls.For(body.Member);
                if (!ShipRegistry.ShipByIdentity(body.Member.Identity).IsValid) throw new InvalidOperationException("Fixture ship identity is not registered.");
            }
            var plannerType = typeof(SpacePose).Assembly.GetType("DeltaV.ShipAutoManeuverControl")!;
            for (int i = 0; i < count; i++)
            {
                int own = i, enemy = i % 2 == 0 ? i + 1 : i - 1;
                object planner = planners[i] = Activator.CreateInstance(plannerType, F, null, new object[] { Universe, Bodies[i].Member.Identity }, null)!;
                Set(planner, "anchorTarget", CombatTarget.ForShip(Bodies[enemy].Member.Identity));
                Set(planner, "anchorDistance", 70f); Set(planner, "offenseEnabled", true);
                var intentType = typeof(SpacePose).Assembly.GetType("DeltaV.CombatTrajectoryIntent")!;
                var intent = Expression.Variable(intentType);
                // Binding happens once; timed P calls the complete production planner, including trajectory generation.
                plan[i] = Expression.Lambda<Func<bool>>(Expression.Block(new[] { intent },
                    Expression.Call(Expression.Constant(planner), plannerType.GetMethod("PlanTacticTrajectory", F)!,
                        Expression.Constant(Bodies[i], typeof(SpaceObject)),
                        Expression.Call(typeof(ShipRegistry).GetMethod("ShipPose", F, new[] { typeof(ShipBase) })!, Expression.Constant(Bodies[enemy].Member, typeof(ShipBase))),
                        Expression.Constant(20f), Expression.Property(Expression.Constant(Bodies[i]), "MotionInfo"), intent))).Compile();
                var controller = Universe.Controls.For(Bodies[i].Member);
                var fireControl = controller.GetType().GetProperty("FireControl", F)!.GetValue(controller)!;
                autoFire[i] = Expression.Lambda<Action>(Expression.Block(
                    Expression.Call(Expression.Constant(fireControl), fireControl.GetType().GetMethod("Decide", F)!,
                        Expression.Constant(Bodies[i].Member, typeof(ShipBase)), Expression.Constant(Bodies[i], typeof(SpaceObject))),
                    Expression.Call(Expression.Constant(fireControl), fireControl.GetType().GetMethod("TickAutoVolley", F)!,
                        Expression.Constant(Bodies[i].Member, typeof(ShipBase)), Expression.Constant(Bodies[i], typeof(SpaceObject)), Expression.Constant(false)))).Compile();
            }
        }
        internal int PlanBatch(int tick)
        {
            Tick(tick); int valid = 0;
            for (int i = 0; i < plan.Length; i++) if (plan[i]()) valid++;
            return valid;
        }
        internal object FieldStats()
        {
            if (Universe.GetType().GetProperty("ThreatField", F) == null) return new { available = false };
            var field = Get(Universe, "ThreatField");
            return new { queries = Get(field, "Queries"), refreshes = Get(field, "Refreshes"),
                entries = Get(field, "EntryCount"), templateBytes = Get(field, "TemplateBytes") };
        }
        internal (FieldShip[] ships, FieldSource[] sources) Capture()
        {
            var ships = new FieldShip[Bodies.Length]; var sources = new List<FieldSource>();
            for (int i = 0; i < Bodies.Length; i++)
            {
                SpacePose pose = ShipRegistry.ShipPose(Bodies[i].Member);
                Vector2 p = OrbitSphere.Offset(Vector3.forward, pose.position);
                ships[i] = new(i + 1, i % 2, 1, new(p.x, p.y), new(pose.velocity.x, pose.velocity.y), pose.angle, Active: Bodies[i].Member.IsValid);
                foreach (var gun in Guns[i])
                {
                    var traverse = gun.parent.TryGetComp<CompSpaceWeaponTraverse>();
                    var mask = TargetMask(gun);
                    sources.Add(new(sources.Count, i + 1, i % 2, FieldRoles(mask),
                        ships[i].Position, pose.angle + (traverse?.CurrentAngle ?? 0), pose.angle,
                        (traverse?.props is CompProperties_SpaceWeaponTraverse tp ? tp.mechanicalArcDeg : 360) * MathF.PI / 180,
                        gun.WeaponProps.range, (traverse?.props is CompProperties_SpaceWeaponTraverse rp ? rp.turnRateDegPerSec : 60) * MathF.PI / 180,
                        gun.CooldownTicksLeft / 60f, 10, targets[i] + 1, Active: gun.Operational));
                }
            }
            return (ships, sources.ToArray());
        }
        internal int Fire(int skip = -1)
        {
            int fired = 0;
            for (int i = 0; i < Bodies.Length; i++)
            {
                if (i == skip) continue;
                if (!Bodies[i].Member.IsValid || targets[i] < 0 || targets[i] >= Bodies.Length) continue;
                var target = CombatTarget.ForShip(Bodies[targets[i]].Member.Identity);
                if (!target.TryResolve(Universe, out var resolved)) continue;
                foreach (var gun in Guns[i])
                    if (Universe.Weapons.ApplyControl(gun, Bodies[i], new WeaponControlCommand(target, resolved, true, WeaponControlSource.Automatic))) fired++;
            }
            return fired;
        }
        internal void SetCommands(FieldCommand[] commands, int tick, int skip = -1)
        {
            for (int i = 0; i < commands.Length; i++)
            {
                if (i == skip) continue;
                var command = commands[i]; targets[i] = command.TargetId - 1;
                if (!Bodies[i].Member.IsValid || command.TargetId == 0) continue;
                if (tick % 120 == 0)
                    Universe.Autopilot.FlyTo(new DriveSubject(Bodies[i].objectId, Bodies[i].Member.Identity.key),
                        OrbitSphere.Move(Vector3.forward, new Vector2(command.Destination.X, command.Destination.Y)),
                        command.DefenseHeading, allowVoidThrust: false, playerInitiated: false);
            }
        }
        internal void TrackProduction(bool firstOnly = false)
        {
            var track = typeof(ShipAutopilot).GetMethod("TrackOrbit", F)!;
            var samplerType = track.GetParameters()[1].ParameterType;
            var plannerType = track.GetParameters()[3].ParameterType;
            for (int i = 0; i < Bodies.Length; i++)
            {
                if (firstOnly && i > 0) break;
                var target = Bodies[targets[i]];
                var pose = Expression.Parameter(typeof(SpacePose).MakeByRefType());
                var sampler = Expression.Lambda(samplerType, Expression.Block(
                    Expression.Assign(pose, Expression.Call(typeof(ShipRegistry).GetMethod("ShipPose", F, new[] { typeof(ShipBase) })!,
                        Expression.Constant(target.Member, typeof(ShipBase)))),
                    Expression.Property(Expression.Constant(target.Member, typeof(ShipBase)), nameof(ShipBase.IsValid))), pose).Compile();
                var planner = planners[i].GetType().GetMethod("PlanTacticTrajectory", F)!.CreateDelegate(plannerType, planners[i]);
                track.Invoke(Universe.Autopilot, new object[] { new DriveSubject(Bodies[i].objectId, Bodies[i].Member.Identity.key), sampler, 20f, planner, false });
            }
        }
        internal int FireProduction(bool firstOnly = false)
        {
            int before = Universe.Projectiles.InFlightCount;
            for (int i = 0; i < (firstOnly ? 1 : Bodies.Length); i++) if (Bodies[i].Member.IsValid) autoFire[i]();
            return Math.Max(0, Universe.Projectiles.InFlightCount - before);
        }
        internal bool Alive => Bodies.All(b => b.Member.IsValid);
        internal void Projectiles()
        {
            Universe.Projectiles.Tick();
            foreach (var body in Universe.objects) body.AdvanceDrift(1f / 60);
            Universe.Projectiles.ResolveCollisions();
            frameActions();
        }
        public void Dispose()
        {
            foreach (var body in Bodies) SpaceCollision.Forget(body.map);
            typeof(DefDatabase<SpaceImpactEffectDef>).GetMethod("Remove", F)!.Invoke(null, new object[] { effect });
            SpaceImpactEffects.ResetCache();
            patch.UnpatchAll(patch.Id);
        }
    }
    private static readonly BindingFlags F = Program.Fields;
    // Only these two classes are represented by this experiment. Empty/unsupported masks stay empty.
    internal static int FieldRoles(SpaceObjectTag mask) =>
        ((mask & SpaceObjectTag.Foundation) != 0 ? 1 : 0) | ((mask & SpaceObjectTag.Shuttle) != 0 ? 2 : 0);
    private static readonly Func<CompSpaceWeapon, SpaceObjectTag> TargetMask = BindMask();
    private static Func<CompSpaceWeapon, SpaceObjectTag> BindMask()
    {
        var weapon = Expression.Parameter(typeof(CompSpaceWeapon));
        return Expression.Lambda<Func<CompSpaceWeapon, SpaceObjectTag>>(Expression.Field(weapon, "autoTargets"), weapon).Compile();
    }
    internal static readonly Func<SpacePose, float, SpacePose> Advance = BindAdvance();
    private static Func<SpacePose, float, SpacePose> BindAdvance()
    {
        var pose = Expression.Parameter(typeof(SpacePose));
        var time = Expression.Parameter(typeof(float));
        return Expression.Lambda<Func<SpacePose, float, SpacePose>>(Expression.Block(
            Expression.Call(pose, typeof(SpacePose).GetMethod("Advance", F)!, time), pose), pose, time).Compile();
    }

    internal static Func<float, float, float, float> Traverse(float rate, float arc)
    {
        var parent = new Building { Rotation = Rot4.East };
        var traverse = new CompSpaceWeaponTraverse { parent = parent,
            props = new CompProperties_SpaceWeaponTraverse { turnRateDegPerSec = rate, mechanicalArcDeg = arc } };
        return typeof(CompSpaceWeaponTraverse).GetMethod("AngleAfter", F)!
            .CreateDelegate<Func<float, float, float, float>>(traverse);
    }

    internal static void Tick(int tick)
    {
        Current.Game.tickManager ??= (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        typeof(TickManager).GetField("ticksGameInt", F)!.SetValue(Find.TickManager, tick);
    }

    internal static object Integration()
    {
        var checks = new List<string>();
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); checks.Add(name); }
        using (var scene = new Scene(2, 4))
        {
            var evaluator = typeof(SpacePose).Assembly.GetType("DeltaV.CombatEngagementEvaluation")!;
            var patch = new Harmony("DeltaV.Offline.ThreatIntegration");
            foreach (var method in evaluator.GetMethods(F).Where(m => m.Name is "Evaluate" or "Refine"))
                patch.Patch(method, prefix: new HarmonyMethod(typeof(ThreatFieldProductionBridge), nameof(CountEvaluation)));
            try
            {
                evaluations = 0;
                Check(scene.PlanBatch(0) == 2, "default real plans valid");
                var field = Get(scene.Universe, "ThreatField");
                Check((long)Get(field, "Queries") == 64 && evaluations == 0, "default queries templates; no old damage evaluator");
                Check((int)Get(field, "EntryCount") == 2, "cache keyed by two live ship identities");
                var own = scene.Bodies[0].Member; var enemy = scene.Bodies[1].Member;
                Check((float)field.GetType().GetMethod("PowerAgainst", F)!.Invoke(field, new object[] { enemy, own })! > 0,
                    "cold summary evaluates live resources without prior fire-control read");
                var fire = Get(scene.Universe.Controls.For(own), "FireControl");
                scene.FireProduction();
                var targets = (System.Collections.IDictionary)Get(fire, "automaticTargets");
                Check(targets.Count > 0 && targets.Values.Cast<CombatTarget>().All(v => v.SystemId == 0), "default fire assigns ship centers");
                foreach (var gun in scene.Guns.SelectMany(g => g)) gun.WeaponProps.shotEnergy = 10;
                Tick(300); Check(scene.Fire() == 0, "missing real energy refuses fire");
                foreach (var gun in scene.Guns.SelectMany(g => g)) gun.WeaponProps.shotEnergy = 0;
                var queryPower = field.GetType().GetMethod("PowerAgainst", F)!;
                foreach (var gun in scene.Guns[1]) Set(gun, "autoTargets", (SpaceObjectTag)0);
                Tick(320);
                Check((float)queryPower.Invoke(field, new object[] { enemy, own })! == 0, "empty target mask contributes no threat");
                foreach (var gun in scene.Guns[1]) Set(gun, "autoTargets", SpaceObjectTag.Foundation);
                Tick(340); Check((float)queryPower.Invoke(field, new object[] { enemy, own })! > 0, "mask restored after dynamic refresh");
                var part = CombatTarget.ForShip(enemy.Identity, scene.Guns[1][0].parent.thingIDNumber);
                fire.GetType().GetMethod("CommandTarget", F)!.Invoke(fire, new object[] { part, false });
                var orders = (System.Collections.IList)Get(own.Combat, "orderedParts");
                Check(orders.Count == 1 && (CombatTarget)Get(orders[0]!, "Target") == part, "explicit part command retained");
                long beforeQueries = (long)Get(field, "Queries");
                scene.PlanBatch(1000);
                Check(evaluations > 0 && (long)Get(field, "Queries") - beforeQueries == 32, "part-ordered ship uses fine maneuver; other ship stays simplified");
                Tick(1001); scene.FireProduction();
                Check(targets.Values.Cast<CombatTarget>().Any(v => v == part), "explicit part reaches actual automatic assignment");
                foreach (var gun in scene.Guns[1]) gun.WeaponProps.manualOnly = true;
                var allowed = fire.GetType().GetMethod("TargetAllowed", F, new[] { typeof(ShipBase), typeof(ShipBase), typeof(CombatStrategyRule) })!;
                Check((bool)allowed.Invoke(fire, new object[] { own, enemy, new CombatStrategyRule() })!, "explicit target overrides default armed preference");
                foreach (var gun in scene.Guns[1]) gun.WeaponProps.manualOnly = false;
                fire.GetType().GetMethod("CancelCommands", F)!.Invoke(fire, null);
                var strategy = (CombatStrategy)Get(own.Combat, "strategy");
                strategy.fireRules.Add(new CombatStrategyRule { name = "fine", includeDisarmed = true });
                evaluations = 0; beforeQueries = (long)Get(field, "Queries");
                scene.PlanBatch(2000);
                Check(evaluations > 0 && (long)Get(field, "Queries") - beforeQueries == 32, "custom fire strategy preserves fine search");
                field.GetType().GetMethod("Forget", F)!.Invoke(field, new object[] { enemy.Map });
                Check((int)Get(field, "EntryCount") == 1, "map removal releases its cached ship");
                var read = field.GetType().GetMethod("Read", F)!;
                for (int i = 0; i < 100; i++)
                {
                    read.Invoke(field, new object[] { enemy });
                    field.GetType().GetMethod("Forget", F)!.Invoke(field, new object[] { enemy.Map });
                    Check((int)Get(field, "EntryCount") == 1, "cache rebuild/removal " + i);
                }
                strategy.fireRules.Clear();
                Set(scene.Guns[1][0].parent, "mapIndexOrState", (sbyte)-2);
                Tick(2100);
                Check((float)queryPower.Invoke(field, new object[] { enemy, own })! < 4 * 10 * 60 / 90f, "despawned gun loses active contribution");
                field.GetType().GetMethod("Clear", F)!.Invoke(field, null);
                Check((int)Get(field, "EntryCount") == 0, "instance cache clear");
            }
            finally { patch.UnpatchAll(patch.Id); }
        }
        using (var scene = new Scene(2, 1, scenario: 10))
        {
            Check(scene.PlanBatch(0) == 2, "fixed gun plans valid");
            Check(Get(((object[])Get(scene, "planners"))[0], "SharedFixedAim") != null, "fixed gun keeps shared real ballistic aim");
            var field = Get(scene.Universe, "ThreatField");
            Check((int)Get(field, "EntryCount") == 2, "new universe has independent cache");
        }
        using (var scene = new Scene(2, 4))
        {
            for (int tick = 0; tick <= 180 && scene.Alive; tick++)
            { Tick(tick); scene.FireProduction(); scene.Projectiles(); }
            Check(scene.Damage(1) > 0, "default center fire delivers actual damage");
            foreach (var gun in scene.Guns.SelectMany(g => g))
                typeof(CompSpaceWeapon).GetMethod("CommitCooldown", F)!.Invoke(gun, new object[] { Find.TickManager.TicksGame, 60 });
            Check(scene.Fire() == 0, "cooldown refuses repeated fire");
        }
        using (var scene = new Scene(4, 2))
        {
            var fleet = Get(scene.Universe, "FleetPlanner");
            var group = Activator.CreateInstance(fleet.GetType().GetNestedType("AttackGroup", F)!, true)!;
            Set(group, "Target", CombatTarget.ForShip(scene.Bodies[1].Member.Identity));
            var member = fleet.GetType().GetMethod("JoinAttack", F)!.Invoke(fleet,
                new object[] { scene.Bodies[0].Member.Identity, group, 300f })!;
            Set(((object[])Get(scene, "planners"))[0], "fleetAttack", member);
            scene.PlanBatch(0);
            var options = ((System.Collections.IEnumerable)Get(member, "Options")).Cast<object>().ToList();
            Check(options.Any(o => (bool)Get(o, "attack")) && options.Any(o => !(bool)Get(o, "attack") && float.IsFinite((float)Get(o, "escapeSeconds"))),
                "fleet receives attacking and feasible escape candidates");
        }
        return new { passed = true, count = checks.Count, checks, kernelAccuracy = KernelAccuracy() };
    }
    private static object KernelAccuracy()
    {
        var type = typeof(SpacePose).Assembly.GetType("DeltaV.CombatThreatKernel")!;
        object kernel = Activator.CreateInstance(type, true)!;
        var sample = type.GetMethod("Sample", F)!.CreateDelegate<Func<Vector2, float, float, int, int, float>>(kernel);
        var random = new System.Random(1729); double error = 0, quantizedError = 0, sum = 0, quantizedSum = 0; float maximum = 0;
        for (int i = 0; i < 20000; i++)
        {
            var point = new Vector2((float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1);
            float heading = (float)random.NextDouble() * 2 * MathF.PI;
            float rate = MathF.Exp((float)random.NextDouble() * MathF.Log(80)) * .1f;
            float cooldown = (float)random.NextDouble() * 3;
            int bin = rate < .5f ? 0 : rate < 2 ? 1 : 2, cd = Math.Clamp((int)MathF.Round(cooldown), 0, 3);
            float direct(float r, float c)
            {
                float angle = SpaceTransform.WrapAngle(MathF.Atan2(point.y, point.x) - heading);
                float radial = MathF.Max(0, 1 - point.sqrMagnitude), delay = MathF.Max(c, MathF.Abs(angle) / r);
                return radial * radial * (.35f * MathF.Max(0, 1 - delay / .5f) + .65f * MathF.Max(0, 1 - delay / 3));
            }
            float exact = direct(rate, cooldown), quantized = direct(bin == 0 ? .25f : bin == 1 ? 1 : 4, cd);
            float value = sample(point, 1, heading, bin, cd);
            error += MathF.Abs(value - exact); sum += exact;
            quantizedError += MathF.Abs(value - quantized); quantizedSum += quantized;
            maximum = MathF.Max(maximum, MathF.Abs(value - exact));
        }
        return new { seed = 1729, samples = 20000, rateRangeRadPerSec = new[] { .1, 8 }, cooldownRangeSeconds = new[] { 0, 3 },
            representationNormalizedL1 = quantizedError / quantizedSum, includingQuantizationNormalizedL1 = error / sum,
            maximumAbsoluteError = maximum, note = "Uniform square points/headings/cooldown; log-uniform rate. Error against simple analytic readiness, not actual damage." };
    }
    internal static object Contracts()
    {
        var rows = new List<object>();
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); rows.Add(new { name, passed = true }); }
        Tick(100);
        var weapon = new CompSpaceWeapon { parent = new Building(), props = new CompProperties_SpaceWeapon() };
        typeof(ThingWithComps).GetField("comps", F)!.SetValue(weapon.parent, new List<ThingComp> { weapon });
        typeof(CompSpaceWeapon).GetMethod("CommitCooldown", F)!.Invoke(weapon, new object[] { 100, 60 });
        Check(weapon.CooldownTicksLeft == 60, "production cooldown initially 60 ticks");
        Tick(159); Check(weapon.CooldownTicksLeft == 1, "production cooldown one tick before ready");
        Tick(160); Check(weapon.CooldownTicksLeft == 0, "production cooldown expires at commit+interval");
        var turn = Traverse(60, 360);
        Check(Math.Abs(turn(0, MathF.PI / 2, 1) - MathF.PI / 3) < 1e-6, "production bounded traverse");
        Check(Math.Abs(turn(179 * MathF.PI / 180, -179 * MathF.PI / 180, 1) - 181 * MathF.PI / 180) < 1e-5,
            "production full-circle wrap");
        // Known production-path observation, not a fidelity/admission gate for the new policy.
        var constrained = Traverse(60, 270);
        float angle = 130 * MathF.PI / 180;
        var route = new List<float> { 130 };
        bool escaped = false;
        for (int tick = 0; tick < 100; tick++)
        {
            angle = constrained(angle, -130 * MathF.PI / 180, 1f / 60);
            float degrees = SpaceTransform.WrapAngle(angle) * 180 / MathF.PI;
            route.Add(degrees);
            escaped |= Math.Abs(degrees) > 135.001f;
        }
        return new { passed = true, checks = rows, mechanicalRoute = new { arcDegrees = 270, startDegrees = 130,
            desiredDegrees = -130, rateDegreesPerSecond = 60, escaped, routeDegrees = route },
            productionDll = typeof(SpacePose).Assembly.Location,
            note = "AngleAfter is the actual method used by AimAt. A baseline violation is reported separately from fixture assertions." };
    }
}
