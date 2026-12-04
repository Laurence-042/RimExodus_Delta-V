using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Xml.Linq;
using DeltaV;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

// Production collision, damage worker and impact Defs. Only Unity sound/materials,
// notifications and destruction bookkeeping are replaced by an in-memory map fixture.
internal static partial class Program
{
    static int checks, nextId = 7000;
    static object Raw(Type type) => RuntimeHelpers.GetUninitializedObject(type);
    static void Set(object obj, string field, object value) =>
        AccessTools.Field(obj.GetType(), field).SetValue(obj, value);
    static bool Skip() => false;
    static bool NotFlammable(ref bool __result) { __result = false; return false; }
    static bool ShieldActive(CompProjectileInterceptor __instance, ref bool __result)
    { __result = __instance.parent.TryGetComp<CompSpaceShield>()?.HasGuardCapacity ?? (__instance.currentHitPoints > 0); return false; }
    static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAIL " + name);
        checks++; Console.WriteLine("PASS " + name);
    }
    static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try { Run(args);
            if (RegressionCaseRunner.IsWorker) return 0;
            if (args.Contains("--energy-impulse-audit") || args.Contains("--role-penetration-audit"))
            {
                using var logs = Log.LockMessages();
                DeepProfiler.enabled = false;
                PrepareCombatFixture();
                if (args.Contains("--energy-impulse-audit")) RunEnergyImpulsePenetrationAudit();
                else RunRolePenetrationAudit();
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    sealed class Target : Building
    {
        public bool invulnerable;
        public override int HitPoints
        {
            get => (int)AccessTools.Field(typeof(Thing), "hitPointsInt").GetValue(this);
            set => Set(this, "hitPointsInt", value);
        }
        public override void PreApplyDamage(ref DamageInfo info, out bool absorbed) => absorbed = invulnerable;
        public override void PostApplyDamage(DamageInfo info, float amount) { }
        public override void Kill(DamageInfo? info = null, Hediff culprit = null)
        { Map.thingGrid.Deregister(this); Set(this, "mapIndexOrState", (sbyte)-2); }
    }
    sealed class Hull : MapSpaceObject
    {
        public Hull(Map map) : base(nextId++, map, new SpacePose(Vector3.forward, 0)) { }
        public readonly List<ShipBase> members = new();
        public override IEnumerable<ShipBase> Ships => members;
        public readonly List<IntVec3> deckCells = new();
        public override IEnumerable<SpaceCollisionCell> CollisionCells =>
            deckCells.Where(c => SubstructureOwnership.HasFoundation(map, c))
                .Select(c => new SpaceCollisionCell(c, SpaceCellKind.Substructure, null))
                .Concat(map.listerThings.AllThings.Where(t => !t.Destroyed)
                    .SelectMany(t => t.OccupiedRect().Select(c =>
                        new SpaceCollisionCell(c, SpaceCellKind.Building, t))));
    }
    static Map map;
    static Hull hull;
    static UniverseManager universe;
    static ThingDef rail, fragment, chemical, rapid, shieldDef;
    static DamageDef bullet;
    static readonly List<SpaceCollision.VisualContact> contacts = new();

    static ThingDef MakeDef(string name)
    {
        var def = (ThingDef)Raw(typeof(ThingDef));
        def.shortHash = (ushort)nextId++; def.thingClass = typeof(Building); def.defName = name; def.category = ThingCategory.Building; def.size = new IntVec2(1, 1);
        def.building = new BuildingProperties(); def.fillPercent = 1; def.useHitPoints = true;
        def.passability = Traversability.Impassable; def.comps = new List<CompProperties>();
        return def;
    }
    static Target Add(int x, int z, int hp, params ThingComp[] comps)
    {
        var def = MakeDef("fixture" + nextId++);
        var target = new Target { def = comps.Length > 0 ? shieldDef : def, thingIDNumber = nextId++ };
        Set(target, "positionInt", new IntVec3(x, 0, z));
        Set(target, "mapIndexOrState", (sbyte)0); Set(target, "hitPointsInt", hp);
        Set(target, "comps", comps.Length == 0 ? null : new List<ThingComp>(comps));
        foreach (var comp in comps) comp.parent = target;
        map.thingGrid.Register(target); map.listerThings.AllThings.Add(target);
        foreach (var weapon in CompSpaceWeapon.On(target))
            universe.Weapons.RegisterWeapon(weapon);
        return target;
    }
    static CompProjectileInterceptor Shield(int hp, float radius = 12, int x = 40, int z = 8)
    {
        var comp = (CompProjectileInterceptor)Raw(typeof(CompProjectileInterceptor));
        comp.props = new CompProperties_ProjectileInterceptor { radius = radius, hitPoints = 3000 };
        comp.currentHitPoints = hp; Add(x, z, 500, comp);
        return comp;
    }
    static void Reset(int height = 12)
    {
        contacts.Clear();
        SpaceCollision.ClearCaches();
        map = (Map)Raw(typeof(Map));
        map.uniqueID = nextId++; map.info = new MapInfo { Size = new IntVec3(80, 1, height) };
        map.damageWatcher = (DamageWatcher)Raw(typeof(DamageWatcher)); map.cellIndices = new CellIndices(map); map.components = new List<MapComponent>();
        map.thingGrid = new ThingGrid(map); map.terrainGrid = new TerrainGrid(map);
        map.listerThings = new ListerThings(ListerThingsUse.Region);
        Find.Maps.Clear(); Find.Maps.Add(map);
        hull = new Hull(map); universe.objects.Clear(); universe.objects.Add(hull);
        Set(universe, "objectById", null); Set(universe, "objectByMap", null);
    }
    static SpaceCollision.SweptBody Fire(float budget, float speed = 180, ThingDef def = null,
        float from = 5, float to = 70, Action<SpaceCollision.SweptBody> configure = null, float lane = 5.5f,
        float? endLane = null)
    {
        Vector3 start = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(from, lane));
        Vector3 end = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(to, endLane ?? lane));
        var attacker = new SpaceObject(nextId++, new SpacePose(start, 0));
        attacker.pose.velocity = SpaceTransform.MapDirectionToUniverseTangent(hull, map,
            new Vector2(from, lane), new Vector2(to - from, (endLane ?? lane) - lane).normalized) * speed;
        var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = def ?? rail,
            from = start, to = end, damageScale = 1f,
            mass = MassForBudget(def ?? rail, speed, budget),
            sweepRadius = 0.01f,
            onVisualContact = contacts.Add };
        configure?.Invoke(body);
        SpaceCollision.SweepAndResolve(universe, new List<SpaceCollision.SweptBody> { body });
        return body;
    }
    static float MassForBudget(ThingDef projectile, float speed, float budget)
    {
        var part = SpaceImpactEffects.Resolve(projectile, null)?.defenderEffect;
        if (part == null || part.penetrationEnergyScale <= 0f)
            return budget / Math.Max(.001f, SpaceImpactEffects.ComputeDamage(part, speed, 0));
        if (budget >= part.penetrationMaximum) throw new ArgumentOutOfRangeException(nameof(budget));
        double energy = -part.penetrationEnergyScale * Math.Log(1 - budget / (double)part.penetrationMaximum);
        return (float)(2 * energy / (speed * speed));
    }

    static SpaceCollision.SweptBody FireGuard(float demand, float speed = 180) =>
        Fire(0, speed, configure: body => body.mass = 2f * 225f * demand / (speed * speed));

    static float RemainingBudget(SpaceCollision.SweptBody shot, bool guard = false) =>
        SpaceImpactEffects.DamageAtRemainingEnergy(SpaceImpactEffects.Resolve(shot.projectileDef,
            guard ? shieldDef : null, shieldSurface: guard).defenderEffect, shot.attacker.pose.velocity.magnitude,
            0f, 1f, shot.mass, shot.energyFraction) * shot.damageScale;
    static bool FixtureBuildingMaxHealth(ref int __result)
    { __result = 100; return false; }

    static void Run(string[] args)
    {
        var cases = new Dictionary<string, Action>();
        void Add(string name, Action<Harmony> test)
        {
            cases.Add(name, () => {
                using var logs = Log.LockMessages();
                DeepProfiler.enabled = false;
                test(PrepareCombatFixture());
            });
        }
        cases.Add("recoil-binding", CheckRecoilBinding);
        bool railOnly = args.Contains("--railgun-only");
        bool equipmentOnly = args.Contains("--equipment-only");
        bool energy = args.Contains("--energy-only");
        if (args.Contains("--engagement-baseline") || args.Contains("--engagement-forecast"))
            Add("engagement", _ => CheckEngagementProtectionBaseline());
        else if (args.Contains("--casemate-only")) Add("casemate", _ => CheckCasemate());
        else if (args.Contains("--cargo-lifecycle-only")) Add("cargo-lifecycle", _ => CheckCargoLifecycle());
        else if (args.Contains("--rapid-reset-only")) Add("rapid-reset", _ => CheckRapidReset());
        else
        {
            bool all = !railOnly && !equipmentOnly && !energy;
            if (all || railOnly || energy)
            {
                Add("rail-loader", _ => CheckRailgunTransactions());
                Add("energy", _ => CheckEnergy());
                Add("rapid-reset", _ => CheckRapidReset());
                Add("exterior-magazine", _ => CheckExteriorMissileMagazine());
                Add("range-impact", _ => CheckRangeComparisonImpact());
                Add("range-guard", _ => CheckGuardOwnership(tutorialRange: true));
                Add("length", _ => CheckRailgunLengthBaseline());
            }
            if (all || equipmentOnly || energy)
            {
                Add("battery", _ => CheckBatteryIsolation());
                Add("reactor", _ => CheckShipReactor());
            }
            if (equipmentOnly || energy)
            {
                Add("cargo-temperature", _ => CheckCargoTemperature());
                Add("overlay-attachment", _ => CheckOverlayAttachmentConstruction());
                Add("ground-attachment", _ => CheckGroundAttachmentOwnership());
                Add("cargo-lifecycle", _ => CheckCargoLifecycle());
                Add("cargo-modes", _ => CheckCargoModes());
                Add("station-trade", _ => CheckStationTrade());
                Add("cargo-visuals", _ => CheckCargoVisualGeometry());
                Add("equipment", _ => CheckEquipmentIntegration());
            }
            if (all)
            {
                Add("guard-centers", _ => CheckGuardCenters());
                Add("collision", _ => CheckCollisions());
                Add("guard-ownership", _ => CheckGuardOwnership());
                Add("dual-guard", CheckDualGuard);
                Add("impulse-survival", _ => CheckImpulseSurvival());
                Add("lateral-transform", _ => CheckLateralTransform());
                Add("visual-anchors", _ => CheckVisualAnchors());
            }
        }
        RegressionCaseRunner.Run("Railgun", cases);
    }

    static void CheckRecoilBinding()
    {
        var harmony = new Harmony("DeltaV.Regression.RecoilBinding");
        harmony.CreateClassProcessor(typeof(Patch_TurretTop_SpaceWeaponRecoil)).Patch();
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(TurretTop), "DrawTurret")).Prefixes
            .Any(p => p.PatchMethod.DeclaringType == typeof(Patch_TurretTop_SpaceWeaponRecoil)),
            "visual recoil prefix binds to the real RimWorld turret draw signature");
    }

    static Harmony PrepareCombatFixture()
    {
        var harmony = new Harmony("DeltaV.RailgunRegression");
        StatDefOf.Mass ??= new StatDef { defName = "RegressionMassStat" };
        harmony.Patch(AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue),
            new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(CargoMassStat)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints)),
            prefix: new HarmonyMethod(typeof(Program), nameof(FixtureBuildingMaxHealth)));
        harmony.Patch(typeof(ModsConfig).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.Patch(typeof(CompProjectileInterceptor).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.Patch(typeof(CompRefuelable).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(CompProjectileInterceptor), "Active"),
            prefix: new HarmonyMethod(typeof(Program), nameof(ShieldActive)));
        harmony.Patch(AccessTools.Method(typeof(ImpactSoundUtility), "PlayImpactSound"),
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.Patch(AccessTools.Method(typeof(DamageWatcher), "Notify_DamageTaken"),
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(Thing), "FlammableNow"),
            prefix: new HarmonyMethod(typeof(Program), nameof(NotFlammable)));
        harmony.Patch(AccessTools.Method(typeof(SpaceProjectileService), "RegisterImpactFx"),
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));


        var game = (Game)Raw(typeof(Game)); Set(game, "maps", new List<Map>()); Current.Game = game;
        var world = (World)Raw(typeof(World)); Set(game, "worldInt", world);
        var layer = (PlanetLayer)Raw(typeof(PlanetLayer));
        var tiles = AccessTools.Field(typeof(PlanetLayer), "tileIDToNeighbors_offsets");
        object array = Activator.CreateInstance(tiles.FieldType); Set(array, "m_Length", 1); tiles.SetValue(layer, array);
        AccessTools.Field(typeof(OrbitSphere), "cachedWorld").SetValue(null, world);
        AccessTools.Field(typeof(OrbitSphere), "cachedLayer").SetValue(null, layer);
        ((Dictionary<PlanetLayer, float>)AccessTools.Field(typeof(OrbitSphere), "RadiusByLayer").GetValue(null))[layer] = 10000;
        ((Dictionary<PlanetLayer, float>)AccessTools.Field(typeof(OrbitSphere), "WorldPerCellByLayer").GetValue(null))[layer] = 1;
        game.tickManager = (TickManager)Raw(typeof(TickManager));
        universe = new UniverseManager(game); game.components = new List<GameComponent> { universe };
        bullet = new DamageDef { defName = "Bullet", workerClass = typeof(DamageWorker), harmsHealth = true };
        DamageDefOf.Bullet = bullet;
        rail = MakeDef("DeltaV_Projectile_RailgunSlug");
        rail.comps.Add(new CompProperties_SpaceProjectile { speed = 180, hasMap = false });
        fragment = MakeDef("DeltaV_Projectile_RailFragment");
        fragment.comps.Add(new CompProperties_SpaceProjectile { speed = 80, hasMap = false });
        shieldDef = MakeDef("DeltaV_ShieldGenerator");
        chemical = MakeDef("DeltaV_Projectile_CannonUranium");
        chemical.comps.Add(new CompProperties_SpaceProjectile());
        rapid = MakeDef("DeltaV_Projectile_RapidUranium");
        rapid.comps.Add(new CompProperties_SpaceProjectile());
        var projectiles = new[] { rail, fragment, chemical, rapid }.ToDictionary(d => d.defName);
        var defs = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceImpactEffects.xml");
        foreach (var node in defs.Root.Elements().Where(x =>
            x.Element("projectileDefs")?.Elements("li").Any(v => projectiles.ContainsKey(v.Value)) == true))
        {
            var effect = new SpaceImpactEffectDef { defName = node.Element("defName").Value,
                projectileDefs = node.Element("projectileDefs").Elements("li").Where(v => projectiles.ContainsKey(v.Value))
                    .Select(v => projectiles[v.Value]).ToList(),
                targetsSubstructure = (bool?)node.Element("targetsSubstructure") ?? false,
                substructureHitChance = (float?)node.Element("substructureHitChance") ?? SpaceImpactEffectDef.DefaultSubstructureHitChance,
                targetThingDefs = node.Element("targetThingDefs") == null ? null : new List<ThingDef> { shieldDef },
                attackerEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DestroySelf },
                defenderEffect = new ImpactOutcomePart() };
            foreach (var item in node.Element("defenderEffect").Elements())
            {
                var field = typeof(ImpactOutcomePart).GetField(item.Name.LocalName);
                if (field == null) throw new Exception(item.Name.ToString());
                object value = field.FieldType == typeof(DamageDef) ? bullet
                    : field.FieldType.IsEnum ? Enum.Parse(field.FieldType, item.Value)
                    : Convert.ChangeType(item.Value, field.FieldType, CultureInfo.InvariantCulture);
                field.SetValue(effect.defenderEffect, value);
            }
            DefDatabase<SpaceImpactEffectDef>.Add(effect);
        }
        SpaceImpactEffects.ResetCache();
        return harmony;
    }

    static void CheckCollisions()
    {
        Reset(); var first = Shield(3000); var second = Shield(3000);
        var shot = FireGuard(7200); // 7200 budget, co-located full shields.
        Check(first.currentHitPoints == 0 && second.currentHitPoints == 0 && !shot.dead
            && Math.Abs(RemainingBudget(shot, guard: true) - 1200) < 2, "coincident full shields subtract 6000 once and retain 1200");
        Check(contacts.Count == 2 && contacts.All(c => c.shieldMode == SpaceShieldMode.Guard && c.shieldBroken)
            && contacts[0].damageScale > contacts[1].damageScale,
            "coincident shield breaks each retain their own visual outcome and incoming budget");
        Reset(); first = Shield(1); second = Shield(3000);
        shot = FireGuard(3600);
        Check(first.currentHitPoints == 0 && second.currentHitPoints == 0 && !shot.dead
            && Math.Abs(RemainingBudget(shot, guard: true) - 599) < 2, "one-point shield cannot erase a 3600-budget round");
        Reset(); first = Shield(3000); second = Shield(3000);
        shot = FireGuard(3600);
        Check(first.currentHitPoints == 0 && second.currentHitPoints == 2400 && shot.dead,
            "insufficient budget stops at the next shield");
        Check(contacts.Count == 2 && contacts[0].shieldBroken && !contacts[1].shieldBroken,
            "shield absorption does not display a false break");
        Reset(); first = Shield(3000); shot = FireGuard(3000);
        Check(first.currentHitPoints == 0 && shot.dead, "exact shield depletion leaves no free residual");
        Reset(); var outer = Add(10, 5, 420); var inner = Add(55, 5, 420); var console = Add(65, 5, 300);
        shot = Fire(3600);
        Check(outer.Destroyed && inner.Destroyed && console.Destroyed && !shot.dead
            && Math.Abs(RemainingBudget(shot) - 2460) < 2,
            "empty compartment costs nothing; one shot crosses 45 cells and destroys deep console");
        Check(contacts.Count == 3 && contacts.All(c => c.destroyed && c.penetrated)
            && contacts[0].localPoint.x < contacts[1].localPoint.x
            && contacts[1].localPoint.x < contacts[2].localPoint.x
            && contacts[0].damageScale > contacts[2].damageScale,
            "every real penetration retains an ordered independent visual snapshot");
        Reset(); var armor = Add(10, 5, 5000); console = Add(55, 5, 300); shot = Fire(3600);
        Check(!armor.Destroyed && armor.HitPoints == 1400 && console.HitPoints == 300 && shot.dead,
            "surviving armor stops the projectile without leaking damage behind it: armor=" + armor.HitPoints + ", behind=" + console.HitPoints + ", dead=" + shot.dead);
        Check(contacts.Count == 1 && !contacts[0].destroyed && !contacts[0].penetrated,
            "stopped round has one surface hit and no forward penetration jet");
        Reset(); armor = Add(10, 5, 50); armor.invulnerable = true; console = Add(55, 5, 300); shot = Fire(3600);
        Check(armor.HitPoints == 50 && console.HitPoints == 300 && shot.dead,
            "absorbed damage cannot grant penetration");
        Check(contacts.Count == 1 && !contacts[0].destroyed && !contacts[0].penetrated,
            "invulnerable armor does not emit destruction or penetration feedback");
        Reset(); first = Shield(3000); console = Add(55, 5, 300); shot = FireGuard(3600);
        Check(first.currentHitPoints == 0 && console.Destroyed && !shot.dead
            && Math.Abs(RemainingBudget(shot) - 285.03f) < 2, "guard energy remainder is converted before charging the hull budget");
        Reset(); outer = Add(10, 5, 1); console = Add(55, 5, 300); shot = Fire(300, 540, fragment);
        Check(outer.Destroyed && console.HitPoints == 300 && shot.dead,
            "even fast rail fragments stop at their first structure and cannot deep-penetrate");

        Reset(); first = Shield(0);
        var generator = (Target)first.parent;
        map.thingGrid.Deregister(generator); Set(generator, "positionInt", new IntVec3(40, 0, 5));
        map.thingGrid.Register(generator);
        shot = Fire(3600);
        Check(generator.Destroyed && !shot.dead && Math.Abs(RemainingBudget(shot) - 3100) < 2,
            "empty shield generator takes physical hull damage instead of reusing shield absorption");

        // Exercise the production projectile service writeback across separate sweeps.
        Reset(); first = Shield(3000); console = Add(55, 5, 420);
        var service = new SpaceProjectileService(universe);
        Vector3 start = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(5, 5.5f));
        Vector2 tangent = SpaceTransform.MapDirectionToUniverseTangent(hull, map, new Vector2(5, 5.5f), Vector2.right);
        OrbitSphere.Basis(start, out Vector3 east, out Vector3 north);
        Check(service.Launch(rail, null, start, east * tangent.x + north * tangent.y, null, null, default,
            new SpaceProjectileLaunchSpec(540, 0, 540, mass: 3600f / (8f * 81f))), "real projectile service launches budget round");
        var records = (IList)AccessTools.Field(typeof(SpaceProjectileService), "projectiles").GetValue(service);
        object record = records[0];
        var container = (SpaceObject)AccessTools.Property(record.GetType(), "container").GetValue(record);
        container.pose.position = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(35, 5.5f));
        service.ResolveCollisions();
        float scale = (float)AccessTools.Field(record.GetType(), "energyFraction").GetValue(record);
        Check(first.currentHitPoints == 0 && Math.Abs(scale * 3600 - 600) < 2
            && Math.Abs(container.pose.velocity.magnitude - 540) < 0.01f,
            "shield loss persists in projectile record without double speed attenuation");
        Set(record, "prevPosition", container.pose.position);
        container.pose.position = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(70, 5.5f));
        service.ResolveCollisions();
        scale = (float)AccessTools.Field(record.GetType(), "energyFraction").GetValue(record);
        Check(console.Destroyed && Math.Abs(SpaceKinetics.PenetrationBudget(scale * 810000, 4200, 900000) - 165.03f) < 2,
            "next tick converts remaining energy before subtracting 420 hull HP");

        // Real line geometry/payment and long-rod fracture under a weak funded impulse.
        Reset();
        var battery = new CompPowerBattery(); Set(battery, "storedEnergy", 10f);
        var net = (PowerNet)Raw(typeof(PowerNet)); net.batteryComps = new List<CompPowerBattery> { battery };
        var power = new CompPowerTrader(); Set(power, "powerOnInt", true); power.transNet = net;
        var kinetic = new CompSpaceShield { props = new CompProperties_SpaceShield(),
            mode = SpaceShieldMode.Kinetic, kineticStrengthPercent = 10, projection = 10, length = 20, angleDeg = 45 };
        var intercept = (CompProjectileInterceptor)Raw(typeof(CompProjectileInterceptor));
        intercept.props = new CompProperties_ProjectileInterceptor { radius = 12 };
        var emitter = Add(40, 8, 500, intercept, kinetic, power);
        emitter.Rotation = Rot4.West;
        first = Shield(3000, 6); console = Add(55, 5, 420);
        bool shattered = false;
        service = new SpaceProjectileService(universe);
        var railProps = rail.GetCompProperties<CompProperties_SpaceProjectile>();
        railProps.shieldFragmentDef = fragment; railProps.shieldFragmentCount = 4; railProps.shieldTumbleDef = fragment;
        railProps.shieldTumbleDeltaV = .15f; railProps.shieldBreakDeltaV = .5f;
        var attack = new SpaceObject(nextId++, new SpacePose(start, 0));
        attack.pose.velocity = tangent * 540;
        shot = new SpaceCollision.SweptBody { attacker = attack, projectileDef = rail, from = start,
            to = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(70, 5.5f)), damageScale = 1, mass = 40,
            onVisualContact = contacts.Add,
            onShieldShatter = (hit, defender, velocity, normal, energy, count) =>
            {
                shattered = true;
                SpaceShieldProjectileBehavior.SpawnFragments(service, rail, null, defender, null, hit, velocity, normal, energy, 40f, 1f, fragmentCount: count);
            } };
        SpaceCollision.SweepAndResolve(universe, new List<SpaceCollision.SweptBody> { shot });
        records = (IList)AccessTools.Field(typeof(SpaceProjectileService), "projectiles").GetValue(service);
        Check(shattered && shot.dead && first.currentHitPoints == 3000 && console.HitPoints == 420
            && Math.Abs(battery.StoredEnergy - 6.4f) < 0.001f, "kinetic line shatters high-budget round with paid impulse before inner guard");
        kinetic.GetSegment(out Vector2 lineStart, out Vector2 lineEnd, out _);
        Check(contacts.Count == 1 && contacts[0].shieldMode == SpaceShieldMode.Kinetic
            && (contacts[0].lineStart - lineStart).sqrMagnitude < 0.001f
            && (contacts[0].lineEnd - lineEnd).sqrMagnitude < 0.001f,
            "kinetic pulse uses the exact finite collision segment without an inner hull hit");
        Check(records.Count == 4 && records.Cast<object>().All(p =>
            (ThingDef)AccessTools.Field(p.GetType(), "def").GetValue(p) == fragment
            && (float)AccessTools.Field(p.GetType(), "damageScale").GetValue(p) == 1f
            && Math.Abs((float)AccessTools.Field(p.GetType(), "mass").GetValue(p) - 10f) < .001f),
            "real shatter creates four independent fragments sharing parent mass without copying its budget");
        // Keep the real payment, collision normal, scatter and launch chain under test.
        kinetic.angleDeg = 20;
        kinetic.kineticStrengthPercent = 25;
        railProps.shieldFragmentScatterDeg = 11;
        foreach (float incomingMass in new[] { 1f, 48f, 96f })
        foreach (float available in new[] { 1f, 2f, 3f, 100f })
        {
            contacts.Clear(); SpaceCollision.ClearCaches();
            Set(kinetic, "disabledUntilTick", 0); Set(battery, "storedEnergy", available);
            first.currentHitPoints = 3000;
            hull.pose.velocity = new Vector2(12, -7); hull.pose.angularVelocity = .1f;
            attack.pose.velocity = tangent * 60 + SpaceTransform.VelocityAtUniversePoint(hull.pose, start);
            service = new SpaceProjectileService(universe);
            Vector3 contactPoint = default;
            Vector2 incomingVelocity = default, normalAtHit = default;
            float fundedImpulse = -1;
            shot = new SpaceCollision.SweptBody { attacker = attack, projectileDef = rail, from = start,
                to = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(70, 5.5f)), damageScale = .7f, mass = incomingMass,
                onVisualContact = contact => {
                    if (contact.shieldMode != SpaceShieldMode.Kinetic) return;
                    contactPoint = contact.position;
                    incomingVelocity = SpaceTransform.RelativeVelocityAtContact(attack.pose, hull.pose, contactPoint);
                    normalAtHit = SpaceTransform.MapDirectionToUniverseTangent(hull, map, contact.localPoint, contact.localNormal);
                },
                onShieldShatter = (hit, defender, velocity, normal, impulse, count) => {
                    fundedImpulse = impulse;
                    SpaceShieldProjectileBehavior.SpawnFragments(service, rail, null, defender, null,
                        hit, velocity, normal, impulse, incomingMass, 1f, damageScale: .7f, fragmentCount: count);
                } };
            SpaceCollision.SweepAndResolve(universe, new List<SpaceCollision.SweptBody> { shot });
            var expected = EnergyImpulseModel.Apply(incomingMass, Vector2.Dot(incomingVelocity, normalAtHit),
                Vector2.Dot(incomingVelocity, new Vector2(-normalAtHit.y, normalAtHit.x)), true, 25, available);
            Check(Math.Abs(battery.StoredEnergy - (available - expected.Cost)) < .001f,
                $"production pulse matches independently calculated funded cost: mass={incomingMass}, available={available}");
            records = (IList)AccessTools.Field(typeof(SpaceProjectileService), "projectiles").GetValue(service);
            double lateral = expected.Impulse * Math.Abs(incomingVelocity.normalized.x*normalAtHit.y
                - incomingVelocity.normalized.y*normalAtHit.x) / incomingMass;
            int expectedCount = lateral > .5 ? 4 : lateral > .15 ? 1 : 0;
            Check(records.Count == expectedCount && (fundedImpulse >= 0) == (expectedCount > 0),
                "only funded impulse reaching the long-rod threshold produces fragments");
            for (int j = 0; j < records.Count; j++)
            {
                object piece = records[j];
                var pieceContainer = (SpaceObject)AccessTools.Property(piece.GetType(), "container").GetValue(piece);
                Vector2 after = SpaceTransform.TransportTangent(pieceContainer.pose.velocity, pieceContainer.pose.position, contactPoint)
                    - SpaceTransform.VelocityAtUniversePoint(hull.pose, contactPoint);
                Vector2 wanted = SpaceTransform.Rotate(incomingVelocity + normalAtHit * (fundedImpulse / incomingMass),
                    (records.Count == 1 ? 0 : 2f * j / (records.Count - 1) - 1) * 11 * Mathf.Deg2Rad);
                Check((after - wanted).magnitude < .01f, "fragment scatter follows paid parent impulse and inherits rotating shield point velocity");
                Check(Math.Abs((float)AccessTools.Field(piece.GetType(), "mass").GetValue(piece) - incomingMass / records.Count) < .001f
                    && Math.Abs((float)AccessTools.Field(piece.GetType(), "damageScale").GetValue(piece) - .7f) < .001f,
                    "fragment mass and remaining impact budget are separate and not duplicated");
                Check((int)AccessTools.Field(piece.GetType(), "spawnedAtTick").GetValue(piece) == Find.TickManager.TicksGame,
                    "newly fractured projectiles receive their fragment lifetime");
            }
        }
        hull.pose.velocity = Vector2.zero; hull.pose.angularVelocity = 0;
        attack.pose.velocity = tangent * 540;
        kinetic.angleDeg = 0;
        Set(kinetic, "disabledUntilTick", 0);
        Set(battery, "storedEnergy", 8f);
        contacts.Clear();
        SpaceCollision.ClearCaches();
        kinetic.mode = SpaceShieldMode.Electromagnetic;
        kinetic.electromagneticStrengthPercent = 100;
        var laser = MakeDef("fixtureLaser");
        laser.comps.Add(new CompProperties_SpaceProjectile { laserRange = 100, shieldLaserTurnEnergy = 1 });
        var segments = new List<(Vector3 from, Vector3 to)>();
        shot = new SpaceCollision.SweptBody { attacker = attack, projectileDef = laser, from = start,
            to = SpaceTransform.MapPointToUniverse(hull, map, new Vector2(70, 5.5f)),
            onVisualContact = contacts.Add, onShieldRedirect = (a, b, defender) => segments.Add((a, b)) };
        SpaceCollision.SweepAndResolve(universe, new List<SpaceCollision.SweptBody> { shot });
        Check(contacts.Count == 1 && contacts[0].shieldMode == SpaceShieldMode.Electromagnetic
            && segments.Count == 1 && OrbitSphere.Offset(segments[0].to, contacts[0].position).magnitude < 0.01f
            && !contacts[0].destroyed && !contacts[0].penetrated && first.currentHitPoints == 3000,
            "electromagnetic response matches the true beam bend without a fake hull impact");
        var engineering = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_Engineering.xml");
        XElement couplingNode = engineering.Root.Elements("ThingDef")
            .Single(x => (string)x.Element("defName") == "DeltaV_Beam_InertiaCoupler").Element("comps").Element("li");
        var coupler = MakeDef("DeltaV_Beam_InertiaCoupler");
        coupler.comps.Add(new CompProperties_SpaceProjectile {
            laserRange = (float)couplingNode.Element("laserRange"), hasMap = false,
            ignoresShields = (bool)couplingNode.Element("ignoresShields"),
            continuousBeam = (bool)couplingNode.Element("continuousBeam"),
            visualStyle = CombatVisualStyle.Coupling });
        DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef {
            defName = "fixtureCoupling", projectileDefs = new List<ThingDef> { coupler }, buildingHitChance = 1,
            defenderEffect = new ImpactOutcomePart { kind = ImpactEffectKind.CoupleMotion },
            attackerEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DestroySelf } });
        SpaceImpactEffects.ResetCache();
        contacts.Clear();
        float energyBefore = battery.StoredEnergy;
        shot = Fire(300, def: coupler);
        Check(shot.resolvedHit && shot.resolvedHitCell == console.Position && !shot.didRedirect
            && !shot.resolvedHitShield && first.currentHitPoints == 3000 && battery.StoredEnergy == energyBefore
            && contacts.Count == 1 && !contacts[0].shieldMode.HasValue && console.HitPoints == 420,
            "coupling crosses electromagnetic line and guard shield without drain, bending or hull damage");
        kinetic.mode = SpaceShieldMode.Kinetic;
        SpaceCollision.ClearCaches(); contacts.Clear();
        shot = Fire(300, def: coupler);
        Check(shot.resolvedHitCell == console.Position && !shot.resolvedHitShield
            && first.currentHitPoints == 3000 && battery.StoredEnergy == energyBefore,
            "coupling also crosses kinetic line while preserving shields");
        XElement boardingNode = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_ShuttlesAndMoonPool.xml")
            .Descendants("ThingDef").Single(x => (string)x.Element("defName") == "DeltaV_ShuttleBoarding")
            .Element("comps").Elements("li").Single(x => (string)x.Attribute("Class") == "DeltaV.CompProperties_SpaceProjectile");
        var boarding = MakeDef("DeltaV_ShuttleBoarding");
        boarding.comps.Add(new CompProperties_SpaceProjectile {
            guided = false,
            ignoresShields = (bool)boardingNode.Element("ignoresShields") });
        var boardingEffects = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceImpactEffects.xml")
            .Root.Elements().Where(x => x.Element("projectileDefs")?.Elements("li")
                .Any(d => (string)d == boarding.defName) == true).ToList();
        Check(!boardingEffects.Any(x => (string)x.Element("defenderEffect")?.Element("kind") == "ShieldDrain"),
            "boarding has no shield-drain or shield-surface landing outcome");
        XElement boardingStructure = boardingEffects.Single(x => (string)x.Element("defName") == "DeltaV_Impact_BoardingVsStructure");
        DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef {
            defName = "fixtureBoarding", projectileDefs = new List<ThingDef> { boarding }, buildingHitChance = 1,
            attackerEffect = new ImpactOutcomePart { kind = Enum.Parse<ImpactEffectKind>(
                (string)boardingStructure.Element("attackerEffect").Element("kind")) } });
        SpaceImpactEffects.ResetCache();
        foreach (SpaceShieldMode mode in new[] { SpaceShieldMode.Kinetic, SpaceShieldMode.Electromagnetic })
        {
            kinetic.mode = mode;
            SpaceCollision.ClearCaches(); contacts.Clear();
            shot = Fire(300, speed: 12, def: boarding);
            Check(shot.dead && shot.resolvedHitCell == console.Position && !shot.resolvedHitShield
                && !shot.didRedirect && first.currentHitPoints == 3000 && battery.StoredEnergy == energyBefore
                && contacts.Count == 1 && !contacts[0].shieldMode.HasValue,
                "boarding crosses " + mode + " and guard shields, reaching the physical hull without shield costs");
        }
        for (int rotation = 0; rotation < 4; rotation++)
        {
            Reset();
            Add(55, 4, 420);
            void Nose(SpaceCollision.SweptBody body)
            {
                body.attackerBuilding = new Building { def = boarding, Rotation = new Rot4(rotation) };
                body.attacker.pose.angle = Mathf.PI * 0.5f - ShipOrientation.AngleFromRot4(new Rot4(rotation));
                body.sweepRadius = Mathf.Sqrt(34) * 0.5f;
                body.noseHalfWidth = 1.5f; body.noseForwardOffset = 2;
            }
            shot = Fire(300, speed: 12, def: boarding, configure: Nose);
            Check(!shot.resolvedHit, "side-slipping boarding hull does not ram with its side or rear " + rotation);
            var noseTarget = Add(55, 7, 420);
            SpaceCollision.ClearCaches();
            shot = Fire(300, speed: 12, def: boarding, configure: Nose);
            Check(shot.dead && shot.resolvedHitCell == noseTarget.Position,
                "side-slipping boarding nose collision follows real hull heading " + rotation);
        }
        Reset(); first = Shield(3000);
        generator = (Target)first.parent;
        map.thingGrid.Deregister(generator); Set(generator, "positionInt", new IntVec3(40, 0, 5));
        map.thingGrid.Register(generator);
        shot = Fire(300, def: coupler);
        Check(shot.resolvedHitCell == generator.Position && !shot.resolvedHitShield
            && first.currentHitPoints == 3000, "shield bypass still hits the physical generator");
        CheckContinuousBeam(coupler, engineering);
    }

    static void CheckGuardOwnership(bool tutorialRange = false)
    {
        Reset(height: tutorialRange ? 44 : 12);
        var odyssey = AccessTools.Field(typeof(ModsConfig), "odysseyActive");
        object oldOdyssey = odyssey.GetValue(null);
        var oldPilotDef = ThingDefOf.PilotConsole;
        try
        {
            odyssey.SetValue(null, true);
            ThingDefOf.PilotConsole = MakeDef("GuardFixtureConsole");
            var generatorDef = MakeDef("GuardFixtureGenerator");
            generatorDef.comps.Add(new CompProperties_ProjectileInterceptor());
            map.listerThings = new ListerThings(ListerThingsUse.Global);
            var foundation = (TerrainDef)Raw(typeof(TerrainDef));
            foundation.tags = new List<string> { "Substructure" };
            var ownership = new SubstructureOwnership(map);
            map.components.Add(ownership);
            map.floodFiller = new FloodFiller(map);

            IntVec3 Cell(int x) => new IntVec3(x, 0, 8);
            void Own(int from, int to, int owner, int z = 8)
            {
                for (int x = from; x <= to; x++)
                {
                    var cell = new IntVec3(x, 0, z);
                    map.terrainGrid.foundationGrid[map.cellIndices.CellToIndex(cell)] = foundation;
                    ownership.Assign(cell, owner);
                }
            }
            void Register(ThingWithComps building, ThingDef def, IntVec3 position)
            {
                map.thingGrid.Deregister(building);
                map.listerThings.AllThings.Remove(building); // Add and DualShield only populate the flat list.
                building.def = def;
                Set(building, "positionInt", position);
                map.thingGrid.Register(building);
                map.listerThings.Add(building);
                // This fixture bypasses the native spawn notifications that maintain the building index.
                AccessTools.Method(typeof(SubstructureOwnership), "UpdateSpawnedBuilding")
                    .Invoke(ownership, new object[] { building });
            }
            CompDeltaVPilotConsole ConsoleAt(int x, int owner)
            {
                var console = new CompDeltaVPilotConsole { isMain = true, shipId = owner };
                Register(Add(x, 8, 100, console), ThingDefOf.PilotConsole, Cell(x));
                return console;
            }
            CompSpaceShield GuardAt(int x)
            {
                var guard = DualShield();
                Register(guard.parent, generatorDef, Cell(x));
                return guard;
            }

            if (tutorialRange)
            {
                CheckRangeGuardShot(Own, Register);
                return;
            }

            const int firstOwner = 101, otherOwner = 202;
            const int bridgeX = 35;
            Own(20, 50, firstOwner);
            Own(60, 70, otherOwner);
            var firstConsole = ConsoleAt(20, firstOwner);
            var otherConsole = ConsoleAt(60, otherOwner);
            hull.members.Add(firstConsole.Vessel);
            hull.members.Add(otherConsole.Vessel);
            var a = GuardAt(30);
            var b = GuardAt(40);
            var other = GuardAt(65);

            const float hit = 100f;
            void Debit(CompSpaceShield target, double paidA, double paidB, double paidOther, string description)
            {
                double beforeA = a.RegularCapacity, beforeB = b.RegularCapacity, beforeOther = other.RegularCapacity;
                float absorbed = target.ConsumeGuard(hit);
                Check(absorbed == hit && beforeA - a.RegularCapacity == paidA
                    && beforeB - b.RegularCapacity == paidB && beforeOther - other.RegularCapacity == paidOther,
                    description);
            }

            Debit(a, hit / 2, hit / 2, 0, "a hit shares regular capacity only with guards on the same ship");
            IntVec3 bridge = Cell(bridgeX);
            map.terrainGrid.foundationGrid[map.cellIndices.CellToIndex(bridge)] = null;
            ownership.Assign(bridge, SubstructureOwnership.Unassigned);
            Debit(b, 0, hit, 0, "a disconnected guard cannot debit the ship it broke away from");
            Own(bridgeX, bridgeX, firstOwner);
            Debit(a, hit / 2, hit / 2, 0, "reconnecting the bridge restores the shared guard pool");

            firstConsole.isMain = false;
            Current.Game.GetComponent<UniverseManager>().ShipStructure.Changed(map);
            Debit(a, hit, 0, 0, "loss of the primary console falls back to the struck guard");
            var successor = ConsoleAt(21, firstOwner);
            hull.members[0] = successor.Vessel;
            Current.Game.GetComponent<UniverseManager>().ShipStructure.Changed(map);
            Debit(a, hit / 2, hit / 2, 0, "the replacement primary console restores shared debits");

            Own(bridgeX, 70, otherOwner);
            Debit(b, 0, hit / 2, hit / 2, "a transferred guard debits the new ship and leaves its former ship untouched");
            map.thingGrid.Deregister(other.parent);
            map.listerThings.Remove(other.parent);
            Set(other.parent, "mapIndexOrState", (sbyte)-2);
            AccessTools.Method(typeof(SubstructureOwnership), "UpdateSpawnedBuilding")
                .Invoke(ownership, new object[] { other.parent });
            Current.Game.GetComponent<UniverseManager>().ShipStructure.Changed(map);
            Debit(b, 0, hit, 0, "a removed generator no longer supplies its former pool");
        }
        finally
        {
            ThingDefOf.PilotConsole = oldPilotDef;
            odyssey.SetValue(null, oldOdyssey);
        }
    }

    static void CheckRangeGuardShot(Action<int, int, int, int> own,
        Action<ThingWithComps, ThingDef, IntVec3> register)
    {
        var target = XDocument.Load("Common/Prefabs/Tutorial/ShieldTarget.xml").Root;
        var entries = target.Element("thingStates").Elements("li").ToList();
        var size = IntVec2.FromString((string)target.Element("prefab").Element("size"));
        var offset = new IntVec3(34, 0, 0);
        const int owner = 101;
        IntVec3 Position(XElement entry) => IntVec3.FromString((string)entry.Element("pos")) + offset;
        using (universe.ShipStructure.BeginChanges())
            for (int z = 0; z < size.z; z++) own(offset.x, offset.x + size.x - 1, owner, z);
        var console = new CompDeltaVPilotConsole { isMain = true, shipId = owner };
        register(Add(1, 1, 100, console), ThingDefOf.PilotConsole,
            Position(entries.Single(e => (string)e.Element("def") == "PilotConsole")));
        hull.members.Add(console.Vessel);
        var guards = new List<CompSpaceShield>();
        foreach (var entry in entries.Where(e => (string)e.Element("def") == "DeltaV_ShieldGenerator"))
        {
            var state = entry.Element("state").Element("saveable");
            var shield = DualShield();
            shield.props = new CompProperties_SpaceShield { groundRadius = (float)state.Element("DeltaV_shieldGroundRadius") };
            shield.PostPostMake();
            Set(shield, "regularCapacity", (double)state.Element("DeltaV_regularCapacity"));
            shield.parent.GetComp<CompRefuelable>().Initialize(new CompProperties_Refuelable {
                fuelCapacity = (float)state.Element("fuel"), initialFuelPercent = 1, consumeFuelOnlyWhenUsed = true });
            register(shield.parent, shieldDef, Position(entry));
            guards.Add(shield);
        }
        var north = guards.OrderByDescending(guard => guard.parent.Position.z).First();
        Check(north.OwnedShields?.Count == 3 && north.SharedRegularCapacity == 2250d,
            "the three authored range emitters contribute their regular capacity to one ship");
        var rangeWeapons = XDocument.Load("1.6/Defs/Tutorial/DeltaV_TutorialRangeWeapons.xml");
        var loader = rangeWeapons.Root.Elements("ThingDef").Single(e => (string)e.Element("defName") == "DeltaV_Weapon_TutorialRailgunLoader");
        XElement Comp(XElement def, string type) => def.Element("comps").Elements("li")
            .Single(e => (string)e.Attribute("Class") == "DeltaV.CompProperties_" + type);
        var magazine = Comp(loader, "SpaceWeaponMagazine");
        float mass = (float)magazine.Element("ammoPerShot") * (float)magazine.Element("unitMass");
        var weapons = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml");
        var accelerator = weapons.Root.Elements("ThingDef").Single(e => (string)e.Element("defName") == "DeltaV_Weapon_RailgunAccelerator");
        var platform = XDocument.Load("Common/Prefabs/Tutorial/WeaponRange.xml").Root;
        var stages = platform.Element("thingStates").Elements("li").Where(e => (string)e.Element("def") == "DeltaV_Weapon_RailgunAccelerator").ToList();
        float energy = (float)Comp(loader, "SpaceWeapon").Element("launchKineticEnergy")
            + stages.Count * (float)Comp(accelerator, "SpaceRailgun").Element("kineticEnergyBonus");
        int platformHeight = IntVec2.FromString((string)platform.Element("prefab").Element("size")).z;
        float lane = IntVec3.FromString((string)stages[0].Element("pos")).z + .5f + (size.z - platformHeight) * .5f;
        var shot = Fire(0, SpaceKinetics.Speed(mass, energy), rail, from:1f, to:75f, configure: b => b.mass = mass, lane:lane);
        Check(contacts.Count == 1 && contacts[0].shieldMode == SpaceShieldMode.Guard && contacts[0].shieldBroken
            && guards.All(s => s.RegularCapacity < .02) && north.EmergencyCapacity < .02
            && guards.Where(s => s != north).All(s => s.EmergencyCapacity == 750),
            "the live rail hit spends all shared regular capacity but only the northern emergency reserve (0 / 750 / 750)");
        Check(!shot.dead && Math.Abs(RemainingBudget(shot, guard:true) - 2000f) < 2f,
            "the rail round keeps its residual energy after spending 3000 capacity on the northern arc");
    }

    sealed class GuardTestProjectile : Projectile
    {
        public override int DamageAmount => 125;
    }
    static CompSpaceShield DualShield(bool small = false)
    {
        var interceptor = (CompProjectileInterceptor)Raw(typeof(CompProjectileInterceptor));
        interceptor.props = new CompProperties_ProjectileInterceptor { radius = 12, hitPoints = 0,
            interceptGroundProjectiles = true, interceptAirProjectiles = true, interceptNonHostileProjectiles = true };
        interceptor.currentHitPoints = -1;
        var shield = new CompSpaceShield { props = new CompProperties_SpaceShield {
            groundRadius = 12, recoveryDelayTicks = 600, guardRecoveryTicks = 2500, regularCapacity = small ? 0 : 1000, emergencyCapacity = small ? 1000 : 2000 } };
        var fuel = new CompRefuelable();
        fuel.Initialize(new CompProperties_Refuelable { fuelCapacity = small ? 1000 : 2000,
            initialFuelPercent = 1, consumeFuelOnlyWhenUsed = true });
        Add(40, 8, 500, interceptor, fuel, shield); shield.PostPostMake(); return shield;
    }
    static void CheckDualGuard(Harmony harmony)
    {
        Reset(); var shield = DualShield(); var second = DualShield();
        var shot = FireGuard(7200);
        Check(!shot.dead && Math.Abs(RemainingBudget(shot, guard: true) - 1200) < 2 && shield.EmergencyCapacity == 0
            && second.EmergencyCapacity == 0 && contacts.Count == 2 && contacts.All(c => c.shieldBroken),
            "real sweep drains both dual-capacity domes and continues with 1200 budget");
        Check(shield.parent.GetComp<CompProjectileInterceptor>().currentHitPoints == -1,
            "dual capacity never writes a mirrored native HP balance");
        Reset(); shield = DualShield(true); shot = FireGuard(1440);
        Check(!shot.dead && Math.Abs(RemainingBudget(shot, guard: true) - 440) < 2 && shield.EmergencyCapacity == 0,
            "small emergency dome participates in the real penetrating sweep");
        Reset(); shield = DualShield(); shot = FireGuard(3000);
        Check(shot.dead && shield.RegularCapacity < .02 && shield.EmergencyCapacity < .02,
            $"near-capacity curved sweep stops with only geometric tolerance remaining: dead={shot.dead}, regular={shield.RegularCapacity}, emergency={shield.EmergencyCapacity}, remaining={RemainingBudget(shot)}");
        Reset(); shield = DualShield(); shield.ConsumeGuard(2999); shot = FireGuard(1440);
        Check(!shot.dead && Math.Abs(RemainingBudget(shot, guard: true) - 1439) < 2,
            "one remaining emergency point cannot erase a full rail shot");
        // Keep native geometry and hostile/outgoing checks, replacing only graphical effects.
        harmony.Patch(AccessTools.Method(typeof(CompProjectileInterceptor), "TriggerEffecter"),
            prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
        harmony.CreateClassProcessor(typeof(Patch_SpaceShieldMode)).Patch();
        Reset(); shield = DualShield(); var native = shield.parent.GetComp<CompProjectileInterceptor>();
        var projectileDef = MakeDef("guardTestProjectile");
        projectileDef.projectile = new ProjectileProperties { damageDef = bullet, speed = 60 };
        var projectile = new GuardTestProjectile { def = projectileDef };
        Check(native.CheckIntercept(projectile, new Vector3(27, 0, 8.5f), new Vector3(30, 0, 8.5f))
            && shield.RegularCapacity == 875 && shield.EmergencyCapacity == 2000 && native.currentHitPoints == -1,
            "native CheckIntercept preserves geometry and debits regular capacity exactly once");
        Check(!native.CheckIntercept(projectile, new Vector3(10, 0, 8.5f), new Vector3(11, 0, 8.5f))
            && shield.RegularCapacity == 875, "native missed sweep does not debit capacity");
        shield.ConsumeGuard(875);
        Check(native.CheckIntercept(projectile, new Vector3(27, 0, 8.5f), new Vector3(30, 0, 8.5f))
            && shield.EmergencyCapacity == 1875 && shield.RecoveryWaitTicks == 600,
            "native emergency hit uses local reserve without resetting regular recovery");
        shield.ConsumeGuard(10000);
        Check(!native.CheckIntercept(projectile, new Vector3(27, 0, 8.5f), new Vector3(30, 0, 8.5f)),
            "empty custom dome rejects native interception despite the native unlimited sentinel");
    }

    static void CheckContinuousBeam(ThingDef coupler, XDocument defs)
    {
        Reset();
        var service = new SpaceProjectileService(universe);
        var emitter = Add(5, 5, 500);
        var beams = (IList)AccessTools.Field(typeof(SpaceProjectileService), "beams").GetValue(service);
        Vector2 point = new Vector2(5, 5.5f);
        bool Launch()
        {
            Vector3 start = SpaceTransform.MapPointToUniverse(hull, map, point);
            Vector2 tangent = SpaceTransform.MapDirectionToUniverseTangent(hull, map, point, Vector2.right);
            OrbitSphere.Basis(start, out var east, out var north);
            return service.Launch(coupler, hull, start, east * tangent.x + north * tangent.y,
                null, emitter, default, new SpaceProjectileLaunchSpec(2000, 0, 2000, 1));
        }
        int tick = Find.TickManager.TicksGame;
        Check(Launch(), "continuous beam enters the shared launch path");
        hull.pose.position = OrbitSphere.Move(hull.pose.position, new Vector2(12, 3));
        hull.pose.angle = 0.4f;
        service.ResolveCollisions();
        object beam = beams[0];
        bool Visible(int at) => (bool)AccessTools.Method(beam.GetType(), "VisibleAt").Invoke(beam, new object[] { at });
        Check(OrbitSphere.Offset((Vector3)AccessTools.Field(beam.GetType(), "from").GetValue(beam),
            SpaceTransform.MapPointToUniverse(hull, map, point)).magnitude < 0.01f,
            "continuous beam starts at the emitter after same-tick translation and rotation");
        Check(Visible(tick) && Visible(tick) && !Visible(tick + 1),
            "continuous beam stays lit while paused and is invisible after one missed tick");
        Set(Find.TickManager, "ticksGameInt", tick + 1); service.Tick();
        Check(Launch(), "held fire renews the next tick");
        service.ResolveCollisions();
        Check(beams.Count == 1 && ReferenceEquals(beams[0], beam) && Visible(tick + 1),
            "held fire updates one beam instead of stacking pulse afterimages");

        XElement wpNode = defs.Root.Elements("ThingDef").Single(x => (string)x.Element("defName") == "DeltaV_InertiaCoupler")
            .Element("comps").Element("li");
        var wp = new CompProperties_SpaceWeapon { projectileDef = coupler,
            shotEnergy = (float)wpNode.Element("shotEnergy"), cooldownTicks = (int)wpNode.Element("cooldownTicks") };
        var battery = new CompPowerBattery(); Set(battery, "storedEnergy", wp.shotEnergy * 12f);
        var net = (PowerNet)Raw(typeof(PowerNet)); net.batteryComps = new List<CompPowerBattery> { battery };
        var power = new CompPowerTrader { transNet = net }; Set(power, "powerOnInt", true);
        var weapon = new CompSpaceWeapon { props = wp };
        Add(6, 5, 500, power, weapon);
        var transaction = new SpaceWeaponShot(universe, weapon, hull, default) {
            projectileProps = coupler.GetCompProperties<CompProperties_SpaceProjectile>(), muzzleMap = point,
            muzzleUniverse = SpaceTransform.MapPointToUniverse(hull, map, point) };
        var energy = new SpaceWeaponEnergy();
        for (int i = 0; i < 12; i++)
        {
            Check(energy.Evaluate(weapon),
                "continuous energy reservation " + i);
            energy.Commit();
        }
        Check(battery.StoredEnergy < 0.00001f
            && !energy.Evaluate(weapon),
            "twelve ticks consume the configured energy and the remaining charge cannot fund another tick");
        // Continue the already-lit emitter, avoiding Unity's native first-start audio in this fixture.
        weapon.parent = emitter;
        service.RegisterShotVisuals(transaction);
        Check(((IList)AccessTools.Field(typeof(SpaceProjectileService), "muzzleFlashes").GetValue(service)).Count == 0,
            "continuous illumination does not emit repeated muzzle flashes");
        Set(Find.TickManager, "ticksGameInt", tick + 2); service.Tick();
        Check(!Visible(tick + 2), "release or failed power payment leaves no visible beam");
        Set(Find.TickManager, "ticksGameInt", tick + 3); service.Tick();
        Check(beams.Count == 0, "stopped beam cache is retired");
        Check(Launch(), "continuous illumination can restart");
        service.ResolveCollisions();
        AccessTools.Method(typeof(SpaceProjectileService), "NotifyContainerRemoving").Invoke(service, new object[] { hull });
        Check(beams.Count == 0, "source removal clears continuous beams immediately");
        Set(Find.TickManager, "ticksGameInt", tick);
    }

    static void CheckVisualAnchors()
    {
        Reset();
        var service = new SpaceProjectileService(universe);
        Vector2 point = new Vector2(20, 5);
        hull.pose.velocity = new Vector2(5, 2);
        hull.pose.angularVelocity = 0.4f;
        Vector3 origin = SpaceTransform.MapPointToUniverse(hull, map, point);
        object anchor = AccessTools.Method(typeof(SpaceProjectileService), "Anchor")
            .Invoke(service, new object[] { hull, point, origin });
        Vector3 Position() => (Vector3)AccessTools.Method(typeof(SpaceProjectileService), "AnchorPosition")
            .Invoke(service, new[] { anchor });
        Vector2 velocity = (Vector2)AccessTools.Field(anchor.GetType(), "velocity").GetValue(anchor);
        Vector2 expectedVelocity = SpaceTransform.VelocityAtLocalPoint(hull.pose,
            SpaceTransform.MapToShipLocal(map, point), origin);
        Check((velocity - expectedVelocity).sqrMagnitude < 0.00001f
            && (velocity - hull.pose.velocity).sqrMagnitude > 0.01f,
            "detached particles inherit the struck rigid point's angular and linear velocity");
        hull.pose.position = OrbitSphere.Move(hull.pose.position, new Vector2(30, 12));
        hull.pose.angle = 1.2f;
        Check(OrbitSphere.Offset(Position(), SpaceTransform.MapPointToUniverse(hull, map, point)).magnitude < 0.01f,
            "attached flash follows a translated and rotated hull at the same local point");
        Vector3 paused = Position();
        Check(Position() == paused, "repeated render queries at one game tick do not advance effects");
        universe.objects.Clear(); Set(universe, "objectById", null); Set(universe, "objectByMap", null);
        int before = Find.TickManager.TicksGame;
        Set(Find.TickManager, "ticksGameInt", before + 30);
        Check(OrbitSphere.Offset(Position(), OrbitSphere.Move(origin, velocity * 0.5f)).magnitude < 0.01f,
            "removed hull releases visual anchor into captured drift without map access");
        Set(Find.TickManager, "ticksGameInt", before);
    }

    sealed class FailedLaunch : ThingComp, ISpaceWeaponLaunch
    {
        internal int calls;
        internal bool succeeds;
        internal float LaunchAngle, DesiredAngle;
        public bool TryLaunch(SpaceWeaponShot shot)
        {
            calls++;
            LaunchAngle = shot.launchMapAngle;
            DesiredAngle = shot.desiredMapAngle;
            return succeeds;
        }
    }

    static bool MissileFixtureFoundation(TerrainDef __instance, ref bool __result)
    {
        __result = __instance.defName == "MissileFixtureDeck";
        return false;
    }

    static void CheckExteriorMissileMagazine()
    {
        Reset();
        var patches = new Harmony("DeltaV.Regression.ExteriorMagazine");
        patches.Patch(AccessTools.PropertyGetter(typeof(TerrainDef), "IsSubstructure"),
            prefix: new HarmonyMethod(typeof(Program), nameof(MissileFixtureFoundation)));
        try
        {
            var deck = (TerrainDef)Raw(typeof(TerrainDef));
            deck.defName = "MissileFixtureDeck";
            deck.isFoundation = true;
            var ownership = new SubstructureOwnership(map);
            map.components.Add(ownership);
            var owners = new int[map.cellIndices.NumGridCells];
            Set(ownership, "ownerGrid", owners);
            foreach (IntVec3 cell in new CellRect(2, 2, 8, 6))
            {
                int index = map.cellIndices.CellToIndex(cell);
                owners[index] = 42;
                map.terrainGrid.foundationGrid[index] = deck;
            }

            var shell = MakeDef("fixtureMissileAmmo");
            shell.category = ThingCategory.Item;
            shell.destroyable = true;
            shell.virtualDefs = new List<ThingDef>();
            shell.projectileWhenLoaded = rail;
            shell.modExtensions = new List<DefModExtension> { new DefModExtension_SpaceMissileAmmo { spaceProjectileDef = rail } };
            var magazineDef = MakeDef("fixtureExteriorMagazine"); magazineDef.size = new IntVec2(1, 2);
            var launcherDef = MakeDef("fixtureLauncher"); launcherDef.size = new IntVec2(1, 3);
            var launcherProps = new CompProperties_SpaceWeapon
            {
                attachmentSlots = new List<SpaceWeaponAttachmentSlot>
                {
                    new SpaceWeaponAttachmentSlot { cell = new IntVec3(-1, 0, -1), external = true },
                    new SpaceWeaponAttachmentSlot { cell = new IntVec3(1, 0, -1), external = true }
                },
                allowedAttachmentDefs = new List<ThingDef> { magazineDef }
            };
            CompSpaceWeapon AddLauncher(int x)
            {
                var weapon = new CompSpaceWeapon { props = launcherProps };
                var chamber = new CompChangeableProjectile { props = new CompProperties_ChangeableProjectile() };
                var load = new CompSpaceWeaponMagazine
                    { props = new CompProperties_SpaceWeaponMagazine { externalMissileSupply = true } };
                var building = Add(x, 5, 100, weapon, chamber, load);
                map.thingGrid.Deregister(building);
                building.def = launcherDef;
                map.thingGrid.Register(building);
                chamber.Initialize(chamber.props);
                chamber.allowedShellsSettings.filter.SetAllow(shell, true);
                return weapon;
            }

            CompSpaceWeapon left = AddLauncher(5), right = AddLauncher(7);
            var magazine = new CompMissileMagazineFacility
            {
                props = new CompProperties_MissileMagazineFacility
                    { external = true, allowedHostDefs = new List<ThingDef> { launcherDef } }
            };
            Building warehouse = Add(6, 4, 100, magazine);
            map.thingGrid.Deregister(warehouse);
            warehouse.def = magazineDef;
            map.thingGrid.Register(warehouse);
            universe.ShipStructure.For(map);
            Check(left.AttachedThings().Single() == warehouse && right.AttachedThings().Single() == warehouse,
                "both missile launchers use the same exterior magazine from the common layout");
            var cached = left.Layout;
            left.Component<CompSpaceWeaponMagazine>().QueueReload();
            right.Component<CompSpaceWeaponMagazine>().QueueReload();
            Check(magazine.TryStore(shell), "common attachment accepts stock");
            universe.Weapons.TickPendingUpdates();
            Check(left.Component<CompChangeableProjectile>().Loaded && !right.Component<CompChangeableProjectile>().Loaded
                && magazine.StoredCount == 0 && ReferenceEquals(cached, left.Layout),
                "two queued launchers consume a shared missile once in ID order without rebuilding attachment layout");

            IntVec3 otherFoot = warehouse.OccupiedRect().First(cell => cell != warehouse.Position);
            int offset = map.cellIndices.CellToIndex(otherFoot);
            owners[offset] = 17;
            universe.ShipStructure.NotifyCell(map, otherFoot, ShipStructureAspect.Ownership, 42, 17, 42, 17);
            Check(SpaceWeaponGeometry.OwnerIdOf(warehouse) == 0 && !left.AttachedThings().Any()
                && !right.AttachedThings().Any(), "a second-footprint ownership change disconnects both exterior slots");
            owners[offset] = 42;
            universe.ShipStructure.NotifyCell(map, otherFoot, ShipStructureAspect.Ownership, 17, 42, 17, 42);
            Check(left.AttachedThings().Single() == warehouse && right.AttachedThings().Single() == warehouse,
                "restoring the footprint ownership reconnects both slots through the same dependency");

            map.reservationManager = new Verse.AI.ReservationManager(map);
            map.physicalInteractionReservationManager = new PhysicalInteractionReservationManager();
            if (DefDatabase<DesignationDef>.DefCount == 0)
                DefDatabase<DesignationDef>.Add(new DesignationDef { defName = "OfflineSupplyDesignation" });
            map.designationManager = new DesignationManager(map);
            var extra = new Thing { def = shell, stackCount = 1, thingIDNumber = nextId++ };
            Check(!GunSupplyUtility.TryReceiveMissile(left.parent, extra) && !extra.Destroyed,
                "shared supply receiver returns the payload intact if a launcher filled before arrival");
            Check(GunSupplyUtility.TryReceiveMissile(warehouse, extra) && extra.Destroyed && magazine.StoredCount == 1,
                "the shared supply receiver commits one real item to the connected magazine");
            universe.Weapons.TickPendingUpdates();
            Check(right.Component<CompChangeableProjectile>().Loaded && magazine.StoredCount == 0,
                "magazine delivery wakes its linked empty launcher");

            right.Component<CompChangeableProjectile>().LoadShell(null, 0);
            extra = new Thing { def = shell, stackCount = 1, thingIDNumber = nextId++ };
            Check(GunSupplyUtility.TryReceiveMissile(right.parent, extra) && extra.Destroyed
                && right.Component<CompChangeableProjectile>().Loaded,
                "the same supply receiver loads the native ready chamber directly");
            Patch_SpaceWeaponAttachmentLifecycle.Prefix((Building)right.parent, out var cascade);
            Check(cascade != null && !cascade.Contains(warehouse),
                "host destruction leaves an independently built exterior magazine standing");


        }
        finally
        {
            universe.ForgetFoundationTopology(map);
            patches.UnpatchAll(patches.Id);
        }
    }

    static void CheckRapidReset()
    {
        Reset();
        var defs = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml").Root.Elements("ThingDef");
        var loader = defs.Single(d => (string)d.Element("defName") == "DeltaV_Weapon_RailgunLoader");
        var wp = loader.Element("comps").Elements("li")
            .Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_SpaceWeapon");
        var moduleDef = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_RailgunRapidReset.xml").Root.Element("ThingDef");
        Check(wp.Element("allowedAttachmentDefs").Elements("li").Any(d => d.Value == (string)moduleDef.Element("defName"))
            && moduleDef.Descendants("allowedHostDefs").Single().Elements("li").Select(d => d.Value).ToHashSet()
                .SetEquals(new[] { (string)loader.Element("defName"), "DeltaV_Weapon_TutorialRailgunLoader" }),
            "rapid reset is accepted only by the ordinary and range loading units");
        int baseInterval = (int)wp.Element("cooldownTicks");
        int singleInterval = Math.Max(1, Mathf.RoundToInt(baseInterval * 0.5f));
        int dualInterval = Math.Max(1, Mathf.RoundToInt(baseInterval * 0.25f));
        var props = new CompProperties_SpaceWeapon
        {
            cooldownTicks = baseInterval, muzzleFlashSize = (float)wp.Element("muzzleFlashSize"),
            projectileDef = rail, launchKineticEnergy = (float)wp.Element("launchKineticEnergy"),
            shotEnergy = (float)wp.Element("shotEnergy"), intrinsicAimSkill = 10,
            topTurret = (bool)wp.Element("topTurret"), fireArcDeg = (float)wp.Element("fireArcDeg"),
            lockArcDeg = (float)wp.Element("lockArcDeg"),
            attachmentSlots = wp.Element("attachmentSlots").Elements("li")
                .Select(slot => new SpaceWeaponAttachmentSlot { cell = IntVec3.FromString((string)slot.Element("cell")) }).ToList()
        };
        var railProps = rail.GetCompProperties<CompProperties_SpaceProjectile>();
        railProps.visualStyle = CombatVisualStyle.Rail;
        railProps.shieldTumbleDef = fragment;
        var battery = new CompPowerBattery();
        var net = (PowerNet)Raw(typeof(PowerNet));
        net.batteryComps = new List<CompPowerBattery> { battery };
        var power = new CompPowerTrader { transNet = net };
        Set(power, "powerOnInt", true);
        var weapon = new CompSpaceWeapon { props = props, manualFireDeviationDeg = 180 };
        var launch = new FailedLaunch();
        var magazineDef = loader.Descendants("li").Single(c =>
            (string)c.Attribute("Class") == "DeltaV.CompProperties_SpaceWeaponMagazine");
        int headsPerShot = (int)magazineDef.Element("ammoPerShot");
        var magazine = new CompSpaceWeaponMagazine
            { props = new CompProperties_SpaceWeaponMagazine { ammoPerShot = headsPerShot } };
        var heads = new CompGunSupply
            { props = new CompProperties_GunSupply { kind = GunSupplyKind.Heads, fuelCapacity = 300 } };
        Set(heads, "fuel", 4f * headsPerShot);
        Add(5, 5, 500, power, weapon, launch, magazine, heads).Rotation = Rot4.East;
        var console = new CompDeltaVPilotConsole { isMain = true, shipId = 101 };
        console.combat.weaponsArmed = true;
        Add(4, 5, 500, console);
        var ship = console.Vessel;
        hull.members.Add(ship);
        // Stub ownership discovery only. Readiness, aiming, shot preparation and commit are production paths.
        Set(weapon, "cachedOwner", ship);
        Set(weapon, "ownerMap", map);
        Set(weapon, "ownerPosition", weapon.parent.Position);
        Set(weapon, "ownerRotation", weapon.parent.Rotation);
        Set(weapon, "ownerVersion", CompSpaceWeapon.OwnerBinding(weapon.parent));
        Set(weapon, "ownerCacheValid", true);
        Set(weapon, "ownerWasValid", true);
        var attachments = weapon.Layout.attachments;
        var first = new CompRailgunRapidReset { props = new CompProperties_RailgunRapidReset() };
        var second = new CompRailgunRapidReset { props = new CompProperties_RailgunRapidReset() };
        var a = Add(7, 5, 100, first);
        var b = Add(8, 5, 100, second);
        Set(first, "enabled", true);
        Set(second, "enabled", true);
        Check(weapon.ShotInterval == baseInterval, "bare railgun uses its configured interval");
        attachments.Add(a);
        Check(weapon.ShotInterval == singleInterval, "one enabled rapid reset halves the interval");
        var cap = new CompSpaceWeaponCapacitor { props = new CompProperties_SpaceWeaponCapacitor() };
        var capBattery = new CompSwitchableBattery
            { props = new CompProperties_SwitchableBattery { storedEnergyMax = props.shotEnergy } };
        Set(capBattery, "storedEnergy", props.shotEnergy);
        var capBuilding = Add(9, 5, 100, cap, capBattery);
        Set(cap, "enabled", true);
        attachments.Add(capBuilding);
        Check(weapon.ShotInterval == singleInterval, "rapid reset and capacitor can share the loader without an extra interval bonus");
        attachments.Remove(capBuilding);
        attachments.Add(b);
        Check(weapon.ShotInterval == dualInterval, "two enabled modules multiply to quarter interval");
        var flashes = (IList)AccessTools.Field(typeof(SpaceProjectileService), "muzzleFlashes").GetValue(universe.Projectiles);
        flashes.Clear();
        var request = new WeaponControlCommand(new Vector2(5, 10), true);
        int tick = Find.TickManager.TicksGame;
        Set(battery, "storedEnergy", props.shotEnergy - 1);
        Check(!universe.Weapons.ApplyControl(weapon, hull, request) && launch.calls == 0 && flashes.Count == 0,
            "an unfunded loader neither launches nor flashes");

        var accelerator = defs.Single(d => (string)d.Element("defName") == "DeltaV_Weapon_RailgunAccelerator")
            .Element("comps").Elements("li")
            .Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_SpaceRailgun");
        var stageProps = new CompProperties_SpaceRailgun
        {
            shotEnergy = (float)accelerator.Element("shotEnergy"),
            kineticEnergyBonus = (float)accelerator.Element("kineticEnergyBonus")
        };
        var stageNet = (PowerNet)Raw(typeof(PowerNet));
        var stageBattery = new CompPowerBattery();
        float stageReserve = 2 * stageProps.shotEnergy;
        Set(stageBattery, "storedEnergy", stageReserve);
        stageNet.batteryComps = new List<CompPowerBattery> { stageBattery };
        for (int i = 0; i < 3; i++)
        {
            var stage = new CompSpaceRailgun { props = stageProps };
            var stagePower = new CompPowerTrader { transNet = i == 1 ? net : stageNet };
            Set(stagePower, "powerOnInt", true);
            Add(5, 6 + i, 100, stagePower, stage);
            weapon.Layout.acceleration.segments.Add(stage);
            weapon.Layout.segmentAttachments.Add(stage, new List<ThingWithComps>());
        }
        Set(battery, "storedEnergy", props.shotEnergy);
        bool fired = universe.Weapons.ApplyControl(weapon, hull, request);
        Check(launch.calls == 1, "funded shot reaches the launch capability exactly once");
        Check(Math.Abs(launch.LaunchAngle) < .0001f
            && Math.Abs(SpaceTransform.WrapAngle(launch.DesiredAngle - launch.LaunchAngle)) > 45f * Mathf.Deg2Rad,
            $"manual rail accepts aim {launch.DesiredAngle * Mathf.Rad2Deg:F1}° and keeps its fixed eastward heading ({launch.LaunchAngle * Mathf.Rad2Deg:F1}°)");
        Check(!fired, "launch failure propagates through ApplyControl");
        Check(battery.StoredEnergy == props.shotEnergy && stageBattery.StoredEnergy == stageReserve
            && magazine.HeadCount == 4 * headsPerShot, "failed launch does not debit either battery or the magazine");
        Check(weapon.cooldownUntilTick == 0 && weapon.CommittedCooldownTicks == 0 && flashes.Count == 0,
            "failed launch starts no cooldown and emits no flash");

        launch.succeeds = true;
        Check(universe.Weapons.ApplyControl(weapon, hull, request) && launch.calls == 2
            && weapon.CooldownTicksLeft == dualInterval
            && battery.StoredEnergy == 0 && stageBattery.StoredEnergy == 0 && flashes.Count == 3
            && magazine.HeadCount == 3 * headsPerShot,
            "successful shot commits unchanged energy and ammunition debits and flashes only the muzzle and the two funded stages");
        var delay = AccessTools.Field(flashes[0].GetType(), "delayTicks");
        Check((int)delay.GetValue(flashes[0]) == 0 && (int)delay.GetValue(flashes[1]) == 0
            && (int)delay.GetValue(flashes[2]) > 0, "the real muzzle flashes immediately and paid stages ripple in chain order");
        Set(second, "enabled", false);
        Check(weapon.ShotInterval == singleInterval && weapon.CommittedCooldownTicks == dualInterval,
            "switching off a module does not rewrite the committed interval");
        attachments.Remove(a);
        Check(weapon.ShotInterval == baseInterval && weapon.CooldownTicksLeft == dualInterval,
            "removing a module does not move the cooldown deadline");
        int saveElapsed = dualInterval / 2;
        int firstDeadline = tick + dualInterval;
        string save = Path.GetTempFileName();
        try
        {
            Set(Find.TickManager, "ticksGameInt", tick + saveElapsed);
            Scribe.saver.InitSaving(save, "weapon");
            weapon.PostExposeData();
            Scribe.saver.FinalizeSaving();
            // Clear the saved fields so the following attempts use the state read by Scribe.
            weapon.cooldownUntilTick = 0;
            Set(weapon, "committedCooldownTicks", 0);
            Scribe.loader.InitLoading(save);
            weapon.PostExposeData();
            Scribe.loader.FinalizeLoading();
            Check(weapon.cooldownUntilTick == firstDeadline && weapon.CooldownTicksLeft == dualInterval - saveElapsed
                && weapon.CommittedCooldownTicks == dualInterval,
                "native Scribe restores both the deadline and the interval used by the progress bar");
        }
        finally { Scribe.ForceStop(); File.Delete(save); }
        Set(Find.TickManager, "ticksGameInt", firstDeadline - 1);
        Set(battery, "storedEnergy", props.shotEnergy);
        Check(!universe.Weapons.ApplyControl(weapon, hull, request) && weapon.CooldownTicksLeft == 1,
            "second shot is refused one tick before the deadline");
        Set(Find.TickManager, "ticksGameInt", firstDeadline);
        Check(universe.Weapons.ApplyControl(weapon, hull, request) && weapon.CooldownTicksLeft == baseInterval,
            "shot at the deadline uses the currently enabled loadout");
        var secondCap = new CompSpaceWeaponCapacitor { props = new CompProperties_SpaceWeaponCapacitor() };
        var secondCapBattery = new CompSwitchableBattery
            { props = new CompProperties_SwitchableBattery { storedEnergyMax = props.shotEnergy } };
        Set(secondCapBattery, "storedEnergy", props.shotEnergy);
        Set(secondCap, "enabled", true);
        attachments.Add(capBuilding);
        attachments.Add(Add(10, 5, 100, secondCap, secondCapBattery));
        var reserves = new SpaceWeaponEnergy();
        for (int pulse = 1; pulse <= 2; pulse++)
        {
            Check(reserves.Evaluate(weapon, includeSegments: false), $"dual capacitors fund local pulse {pulse}");
            reserves.Commit();
            Check(capBattery.StoredEnergy + secondCapBattery.StoredEnergy == (2 - pulse) * props.shotEnergy,
                "each base pulse consumes exactly one local reserve");
        }
        Check(!reserves.Evaluate(weapon, includeSegments: false), "empty dual capacitors cannot fund a third base pulse");
        attachments.Clear();
        attachments.Add(a);
        Set(battery, "storedEnergy", props.shotEnergy);
        int secondDeadline = firstDeadline + baseInterval;
        Set(Find.TickManager, "ticksGameInt", secondDeadline - 1);
        Check(!universe.Weapons.ApplyControl(weapon, hull, request) && weapon.CooldownTicksLeft == 1,
            "a bare shot waits its full interval even if a module is installed during cooldown");
        Set(Find.TickManager, "ticksGameInt", secondDeadline);
        Check(universe.Weapons.ApplyControl(weapon, hull, request) && weapon.CooldownTicksLeft == singleInterval
            && weapon.CommittedCooldownTicks == singleInterval && magazine.HeadCount == headsPerShot,
            "a single-module shot at the deadline commits half the base interval and consumes one full round");

        var hit = new SpaceCollision.VisualContact { projectileDef = rail };
        Check(SpaceProjectileService.IsRailStop(hit), "intact rail slug stopped by the hull gets the dedicated hot spot");
        hit.penetrated = true;
        Check(!SpaceProjectileService.IsRailStop(hit), "continued penetration does not get a stop hot spot");
        hit.penetrated = false;
        hit.shieldMode = SpaceShieldMode.Guard;
        Check(!SpaceProjectileService.IsRailStop(hit), "shield contact keeps the shield effect");
        hit.shieldMode = null;
        hit.projectileDef = fragment;
        fragment.GetCompProperties<CompProperties_SpaceProjectile>().visualStyle = CombatVisualStyle.Rail;
        Check(!SpaceProjectileService.IsRailStop(hit), "rail fragments keep the small impact effects");
        Set(Find.TickManager, "ticksGameInt", tick);
        railProps.shieldTumbleDef = null;
        railProps.visualStyle = default;
        fragment.GetCompProperties<CompProperties_SpaceProjectile>().visualStyle = default;
    }
    static int storedEnergyReads;
    static float cargoOutdoor;
    static bool CargoOutdoor(ref float __result) { __result = cargoOutdoor; return false; }
    static void CheckCargoTemperature()
    {
        Reset();
        var patch = new Harmony("DeltaV.Regression.CargoTemperature");
        patch.Patch(AccessTools.PropertyGetter(typeof(MapTemperature), "OutdoorTemp"),
            prefix: new HarmonyMethod(typeof(Program), nameof(CargoOutdoor)));
        try
        {
            map.mapTemperature = new MapTemperature(map);
            var moduleDef = MakeDef("temperatureModule");
            var cargoDef = MakeDef("cargo"); cargoDef.size = new IntVec2(2, 3);
            cargoDef.modExtensions = new List<DefModExtension> { new DefModExtension_CargoAttachments {
                slots = new List<SpaceWeaponAttachmentSlot> { new SpaceWeaponAttachmentSlot { cell = IntVec3.Zero } },
                allowed = new List<ThingDef> { moduleDef } } };
            var cargo = (Building_SpaceCargoContainer)Raw(typeof(Building_SpaceCargoContainer));
            cargo.def = cargoDef; cargo.thingIDNumber = nextId++;
            var cargoControl = new CompSpaceCargo { parent = cargo };
            Set(cargo, "comps", new List<ThingComp> { cargoControl });
            Set(cargo, "positionInt", new IntVec3(20, 0, 5)); Set(cargo, "mapIndexOrState", (sbyte)0);
            map.thingGrid.Register(cargo);
            var attachment = new CompSpaceWeaponGenericAttachment { props = new CompProperties_SpaceWeaponAttachment() };
            Set(attachment, "enabled", true);
            var power = new CompPowerTrader { props = new CompProperties_Power() }; Set(power, "powerOnInt", true);
            var control = new CompCargoTemperature { props = new CompProperties_CargoTemperature(), targetTemperature = -10 };
            var module = Add(20, 5, 100, attachment, power, control); module.def = moduleDef;
            cargoOutdoor = 30; control.RefreshPower();
            Check(power.PowerOutput == -200 && cargoControl.CargoTemperature == -10,
                "cargo module uses ASF cooling from outdoor ambient and draws 200 W");
            cargoOutdoor = -80; control.RefreshPower();
            Check(power.PowerOutput == -175 && cargoControl.CargoTemperature == -10,
                "cargo module heats toward same setpoint at 175 W without simultaneous cooling");
            cargoOutdoor = -150; control.RefreshPower();
            Check(cargoControl.CargoTemperature == -50, "ASF thermal offset bounds extreme-cold heating to 100 degrees");
            cargoOutdoor = 150; control.RefreshPower();
            Check(cargoControl.CargoTemperature == 50, "ASF thermal offset bounds extreme-hot cooling to 100 degrees");
            cargoOutdoor = -10; control.RefreshPower();
            Check(power.PowerOutput == 0 && cargoControl.CargoTemperature == -10, "at target temperature module uses no power");
            cargoOutdoor = 30; Set(attachment, "enabled", false); control.RefreshPower();
            Check(power.PowerOutput == 0 && cargoControl.CargoTemperature == 30,
                "disabled module restores outdoor temperature and removes its load");
            Set(attachment, "enabled", true); Set(power, "powerOnInt", false); control.RefreshPower();
            Check(cargoControl.CargoTemperature == 30, "power failure immediately removes cargo temperature adjustment");
            map.thingGrid.Deregister(module); Set(module, "mapIndexOrState", (sbyte)-1);
            Check(cargoControl.CargoTemperature == 30, "removing module leaves passive outdoor-temperature cargo");
        }
        finally { patch.UnpatchAll(patch.Id); }
    }
    static void CountStoredEnergy() { storedEnergyReads++; }

    static void CheckRailgunLengthBaseline()
    {
        var xml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml");
        XElement Comp(string name, string type) => xml.Root.Elements("ThingDef")
            .Single(x => (string)x.Element("defName") == name).Element("comps").Elements("li")
            .Single(x => (string)x.Attribute("Class") == "DeltaV.CompProperties_" + type);
        var loader = Comp("DeltaV_Weapon_RailgunLoader", "SpaceWeapon");
        var segment = Comp("DeltaV_Weapon_RailgunAccelerator", "SpaceRailgun");
        var magazine = Comp("DeltaV_Weapon_RailgunLoader", "SpaceWeaponMagazine");
        CheckSteelBulkheads();
        const int segmentCount = 9;
        float mass = (float)magazine.Element("ammoPerShot") * ((float?)magazine.Element("unitMass") ?? 1f);
        float speed = SpaceKinetics.Speed(mass, (float)loader.Element("launchKineticEnergy")
            + segmentCount * (float)segment.Element("kineticEnergyBonus"));
        float budget = SpaceImpactEffects.ComputeDamage(
            SpaceImpactEffects.Resolve(rail, shieldDef, true).defenderEffect, speed, 0, 1f, mass)
            * (float)loader.Element("impactScale");
        Check(Math.Abs(budget - 5000) < 0.01f
            && (float)loader.Element("shotEnergy") + segmentCount * (float)segment.Element("shotEnergy") == 6750,
            "ten-cell calibration loadout meets its published damage budget and energy cost");
        foreach (int guardCount in new[] { 3, 4 })
        {
            Reset();
            var shields = new List<CompSpaceShield>();
            for (int i = 0; i < guardCount; i++)
            {
                var shield = DualShield();
                shield.props = new CompProperties_SpaceShield { groundRadius = 12 };
                shield.PostPostMake();
                Set(shield, "regularCapacity", 750d);
                shield.parent.GetComp<CompRefuelable>().Initialize(new CompProperties_Refuelable {
                    fuelCapacity = 750, initialFuelPercent = 1, consumeFuelOnlyWhenUsed = true });
                shields.Add(shield);
            }
            var armour = Add(60, 5, 700);
            var shot = FireGuard(budget, speed);
            if (guardCount == 3)
                Check(shot.dead && !armour.Destroyed && Math.Abs(armour.HitPoints - 206) <= 2
                    && shields.All(s => s.RegularCapacity < .02 && s.EmergencyCapacity < .02),
                    "calibration round drains three standard guards before the remaining armour stops it");
            else
                Check(shot.dead && armour.HitPoints == 700 && shields.Sum(s => s.RegularCapacity + s.EmergencyCapacity) > 999,
                    "fourth standard guard stops the same round before armour");
        }
    }

    static void CheckSteelBulkheads()
    {
        string managed = Environment.GetCommandLineArgs()[1];
        var hullXml = XDocument.Load(Path.Combine(managed, "../../Data/Odyssey/Defs/ThingDefs_Buildings/Buildings_Gravship.xml"));
        var bulkhead = MakeDef("GravshipHull");
        int hullHp = (int)hullXml.Root.Elements("ThingDef").Single(d => (string)d.Element("defName") == bulkhead.defName)
            .Element("statBases").Element("MaxHitPoints");
        Check(hullHp == 420, "installed Odyssey gravship hull has 420 base HP");
        var steel = MakeDef("Steel");
        var patch = new Harmony("DeltaV.Regression.SteelBulkheadLane");
        var odyssey = AccessTools.Field(typeof(ModsConfig), "odysseyActive");
        object oldOdyssey = odyssey.GetValue(null);
        var deck = (TerrainDef)Raw(typeof(TerrainDef));
        var space = (TerrainDef)Raw(typeof(TerrainDef));
        space.exposesToVacuum = true;
        deck.isFoundation = true;
        deck.tags = new List<string> { "Substructure" };
        try
        {
            odyssey.SetValue(null, true);
            patch.CreateClassProcessor(typeof(Patch_TerrainGrid_RemoveFoundation_Ownership)).Patch();
            // The native terrain grid still removes the tile. Skip the map visuals, debris and roofs.
            patch.Patch(AccessTools.Method(typeof(TerrainGrid), "DoTerrainChangedEffects"),
                prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
            patch.Patch(AccessTools.Method(typeof(SubstructureDamageUtility), "CompleteDestruction"),
                prefix: new HarmonyMethod(typeof(Program), nameof(Skip)));
            foreach (var (projectile, energy, normal, caught, drain, afterGuard) in new[] {
                (rapid, 1800f, 0, 0, 3, 0), (rapid, 7200f, 0, 0, 12, 0),
                (chemical, 1800f, 0, 0, 3, 0),
                (chemical, 28800f, 0, 0, 48, 0), (chemical, 32400f, 0, 0, 54, 0),
                (chemical, 36000f, 1, 1, 60, 0), (chemical, 43200f, 1, 1, 72, 0),
                (chemical, 57600f, 1, 1, 96, 0), (chemical, 86400f, 2, 1, 144, 0),
                (chemical, 115200f, 2, 2, 192, 0), (chemical, 144000f, 2, 2, 240, 0),
                (chemical, 172800f, 3, 2, 288, 0), (rail, 562500f, 4, 3, 2500, 2),
                (rail, 1125000f, 6, 5, 5000, 5) })
            {
                var effect = SpaceImpactEffects.Resolve(projectile, null);
                float chance = effect.substructureHitChance;
                Check(Math.Abs(chance - .03f) < 1e-6, "production bare foundation intercept probability");
                try
                {
                    foreach (var (spacing, hitChance, guard, expected) in new[] {
                        (1, chance, 0, normal), (2, 0f, 0, normal), (2, 1f, 0, caught),
                        (1, chance, 1500, afterGuard) })
                    {
                        Reset();
                        map.components.Add(new SubstructureOwnership(map));
                        effect.substructureHitChance = hitChance;
                        var shield = guard > 0 ? Shield(guard, radius: 30, x: 69, z: 5) : null;
                        var walls = new List<Target>();
                        for (int x = 50; x <= 64; x++)
                        {
                            var cell = new IntVec3(x, 0, 5);
                            hull.deckCells.Add(cell);
                            int index = map.cellIndices.CellToIndex(cell);
                            map.terrainGrid.topGrid[index] = space;
                            map.terrainGrid.foundationGrid[index] = deck;
                            if ((x - 50) % spacing != 0) continue;
                            var wall = Add(x, 5, hullHp);
                            wall.def = bulkhead;
                            Set(wall, "stuffInt", steel);
                            walls.Add(wall);
                        }
                        const float speed = 180;
                        float mass = 2 * energy / (speed * speed);
                        var forecast = new CombatDamageForecast(hull);
                        forecast.Fire(new Vector2(5, 5.5f), Vector2.right, 65, projectile, mass, speed);
                        Fire(0, speed, projectile, configure: b => b.mass = mass);
                        int destroyed = walls.Count(w => w.Destroyed);
                        string lane = $"{projectile.defName} E={energy}, spacing={spacing}, bare chance={hitChance}, guard={guard}";
                        Check(destroyed == expected, $"{lane}: destroyed {destroyed}, expected {expected} steel bulkheads");
                        if (shield != null)
                            Check(Math.Abs(shield.currentHitPoints - Math.Max(0, guard - drain)) <= 1,
                                $"{lane}: guard debit {guard - shield.currentHitPoints}, demand {drain}");
                        Check(walls.All(w => Math.Abs(forecast.RemainingHP(w) - Math.Max(0, w.HitPoints)) <= 2),
                            lane + ": forecast matches the hull damage of the shot");
                    }
                }
                finally { effect.substructureHitChance = chance; }
            }
            Reset();
            var weapon = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon { projectileDef = chemical, impactScale = 1f } };
            Add(10, 5, 400, weapon);
            var ap = SpaceImpactEffects.Resolve(chemical, shieldDef).defenderEffect;
            float ground = SpaceWeaponBallistics.GroundDirectDamage(weapon, ap, null, 180);
            Check(Math.Abs(ground - ap.damage * SpaceKinetics.ImpactFactor(SpaceWeaponBallistics.ProjectileMass(weapon, null), 180)) < .001,
                "ground shot retains its original linear damage");
        }
        finally { odyssey.SetValue(null, oldOdyssey); patch.UnpatchAll(patch.Id); }
    }

    static void CheckRailgunTransactions()
    {
        var xml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml");
        XElement Def(string name) => xml.Root.Elements("ThingDef").Single(d => (string)d.Element("defName") == name);
        var railDef = Def("DeltaV_Weapon_RailgunLoader");
        var comps = railDef.Element("comps").Elements("li");
        XElement Comp(string type) => comps.Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_" + type);
        var magazine = Comp("SpaceWeaponMagazine");
        Check(Comp("GunSupply").Descendants("thingDefs").Single().Elements().Select(n => n.Value)
            .SequenceEqual(new[] { "DeltaV_UraniumHead" }) && (int)magazine.Element("ammoPerShot") == 30
            && (float)magazine.Element("unitMass") == 1f, "rail loader spends 30 uranium heads at the established ballistic mass");
        Check(Comp("SpaceWeapon").Element("allowedAttachmentDefs").Elements().Select(n => n.Value)
            .ToHashSet().SetEquals(new[] { "DeltaV_Building_RailgunCapacitor", "DeltaV_RailgunRapidReset" })
            && !Def("DeltaV_Building_UraniumMagazine").Descendants("allowedHostDefs").Elements()
                .Any(n => n.Value == "DeltaV_Weapon_RailgunLoader"), "rail and auxiliary magazine slot rules agree");

    }

    static void CheckRangeComparisonImpact()
    {
        var projectiles = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceProjectiles.xml");
        const string steelName = "DeltaV_Projectile_Cannon";
        const string tumblingName = "DeltaV_Projectile_SteelShellTumbling";
        var steel = MakeDef(steelName);
        var tumbling = MakeDef(tumblingName);
        var steelXml = projectiles.Root.Elements().Single(d => (string)d.Element("defName") == steelName)
            .Element("comps").Elements("li").Single();
        Check((string)steelXml.Element("shieldTumbleDef") == tumblingName, "range steel uses its actual tumble projectile");
        steel.comps.Add(new CompProperties_SpaceProjectile { hasMap = false,
            shieldFragmentCost = (float)steelXml.Element("shieldFragmentCost"),
            shieldFragmentCount = (int)steelXml.Element("shieldFragmentCount"), shieldTumbleDef = tumbling });
        tumbling.comps.Add(new CompProperties_SpaceProjectile { hasMap = false, shieldTumbling = true });
        var effects = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceImpactEffects.xml");
        var tumbleEffect = effects.Root.Elements().Single(n => (string)n.Element("defName") == "DeltaV_Impact_ShieldFragmentVsStructure");
        var part = tumbleEffect.Element("defenderEffect");
        Check(tumbleEffect.Element("projectileDefs").Elements().Any(n => n.Value == tumblingName)
            && part.Element("highExplosive") == null && (bool?)part.Element("penetrates") != true
            && (string)tumbleEffect.Element("attackerEffect").Element("kind") == "DestroySelf",
            "the range steel tumble uses the real non-explosive contact effect");
        DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef {
            defName = "RangeSteelTumbleFixture", projectileDefs = new List<ThingDef> { tumbling },
            defenderEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DamageMap, damageDef = bullet,
                damage = (float)part.Element("damage"), referenceSpeed = (float)part.Element("referenceSpeed"),
                incidenceMinFactor = (float)part.Element("incidenceMinFactor"), kineticMassScaling = (bool)part.Element("kineticMassScaling") },
            attackerEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DestroySelf }
        });
        SpaceImpactEffects.ResetCache();

        List<Target> SetLane()
        {
            Reset(height:16);
            var battery = new CompPowerBattery();
            Set(battery, "storedEnergy", 600f);
            var net = (PowerNet)Raw(typeof(PowerNet));
            net.batteryComps = new List<CompPowerBattery> { battery };
            var power = new CompPowerTrader { transNet = net };
            Set(power,"powerOnInt",true);
            var shield = new CompSpaceShield { props = new CompProperties_SpaceShield(),
                mode = SpaceShieldMode.Kinetic, kineticStrengthPercent = 35, projection = 10, length = 32, angleDeg = -45 };
            var intercept = (CompProjectileInterceptor)Raw(typeof(CompProjectileInterceptor));
            intercept.props = new CompProperties_ProjectileInterceptor { radius = 12 };
            Add(40,2,500,intercept,shield,power).Rotation = Rot4.West;
            var walls = new List<Target>();
            for (int x=52; x<58; x++)
            for (int z=4; z<=10; z++) walls.Add(Add(x,z,300));
            return walls;
        }

        var steelWalls = SetLane();
        var projectilesAfterHit = new SpaceProjectileService(universe);
        var steelShot = Fire(0, SpaceKinetics.LaunchSpeed(48,48), steel, configure: b => {
            b.mass = 48f;
            b.onShieldShatter = (hit, defender, velocity, normal, impulse, count) =>
                SpaceShieldProjectileBehavior.SpawnFragments(projectilesAfterHit, steel, null, defender, null, hit,
                    velocity, normal, impulse, b.mass, 1f, fragmentCount:count);
        });
        var pieces = (IList)AccessTools.Field(typeof(SpaceProjectileService), "projectiles").GetValue(projectilesAfterHit);
        Check(steelShot.dead && pieces.Count == 1, "the funded 35% angled shield tumbles one full-mass steel round");
        object piece = pieces[0];
        var pieceType = piece.GetType();
        var pieceFrame = (SpaceObject)AccessTools.Property(pieceType, "container").GetValue(piece);
        var start = pieceFrame.pose.position;
        var steelContact = new SpaceCollision.SweptBody { attacker = pieceFrame, requiredDefender = hull,
            projectileDef = (ThingDef)AccessTools.Field(pieceType,"def").GetValue(piece),
            mass = (float)AccessTools.Field(pieceType,"mass").GetValue(piece),
            from = start, to = OrbitSphere.Move(start, pieceFrame.pose.velocity.normalized * 55f) };
        SpaceCollision.SweepAndResolve(universe, new List<SpaceCollision.SweptBody> { steelContact });
        int affected = steelWalls.Count(w => w.HitPoints < 300);
        Check(steelContact.projectileDef == tumbling && steelContact.mass == 48f && steelContact.dead
            && steelContact.resolvedHit && !steelContact.resolvedHitExplosive && affected == 1,
            "the spawned tumbling steel deals a single kinetic contact without an explosion or a second layer hit" +
            $" (mass={steelContact.mass}, dead={steelContact.dead}, hit={steelContact.resolvedHitCell}, affected={affected})");

        var uraniumWalls = SetLane();
        bool uraniumSplit = false;
        var uraniumProps = chemical.GetCompProperties<CompProperties_SpaceProjectile>();
        int originalCount = uraniumProps.shieldFragmentCount;
        try
        {
            var uraniumXml = projectiles.Root.Elements().Single(d => (string)d.Element("defName") == chemical.defName)
                .Element("comps").Elements("li").Single();
            uraniumProps.shieldFragmentCount = (int)uraniumXml.Element("shieldFragmentCount");
            var uraniumShot = Fire(0, SpaceKinetics.LaunchSpeed(48,72), chemical, configure: b => {
                b.mass = 72f;
                b.armorPenetrationScale = 1.5f;
                b.onShieldShatter = (_, _, _, _, _, _) => uraniumSplit = true;
            });
            Check(uraniumShot.didRedirect && !uraniumSplit && uraniumWalls.Count(w => w.Destroyed) >= 2,
                "the same funded 35% angled shield redirects intact uranium and it penetrates multiple walls");
        }
        finally { uraniumProps.shieldFragmentCount = originalCount; }
    }

    static void CheckEnergy()
    {
        var xml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml");
        var hosts = xml.Root.Elements("ThingDef").Where(d => d.Element("comps")?.Elements("li").Any(c =>
            (string)c.Attribute("Class") is "DeltaV.CompProperties_SpaceWeapon" or "DeltaV.CompProperties_SpaceRailgun") == true)
            .ToDictionary(d => (string)d.Element("defName"), d => MakeDef((string)d.Element("defName")));
        var recoveryXml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_EnergyRecovery.xml").Root
            .Elements("ThingDef").Single(d => (string)d.Element("defName") == "DeltaV_RailgunEnergyRecovery")
            .Element("comps").Elements("li").Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_RailgunEnergyRecovery");
        var recoveryProps = new CompProperties_RailgunEnergyRecovery {
            allowedHostDefs = recoveryXml.Element("allowedHostDefs")?.Elements("li").Select(n => hosts[n.Value]).ToList()
                ?? new List<ThingDef>() };
        var recoveryAttachment = new CompRailgunEnergyRecovery { props = recoveryProps };
        foreach (var host in hosts)
            Check(recoveryAttachment.CompatibleWith(host.Value) == (host.Key == "DeltaV_Weapon_RailgunAccelerator"),
                "production recovery whitelist accepts only rail accelerators: " + host.Key);
        XElement Comp(string name, string type) => xml.Root.Elements("ThingDef")
            .Single(x => (string)x.Element("defName") == name).Element("comps").Elements("li")
            .Single(x => (string)x.Attribute("Class") == "DeltaV.CompProperties_" + type);
        {
            Reset();
            string suffix = "";
            rail.GetCompProperties<CompProperties_SpaceProjectile>().mass = 30;
            XElement loader = Comp("DeltaV_Weapon_RailgunLoader" + suffix, "SpaceWeapon");
            XElement accelerator = Comp("DeltaV_Weapon_RailgunAccelerator" + suffix, "SpaceRailgun");
            var wp = new CompProperties_SpaceWeapon { projectileDef = rail, intrinsicAimSkill = 10, shotEnergy = (float)loader.Element("shotEnergy"),
                launchKineticEnergy = (float)loader.Element("launchKineticEnergy"), impactScale = (float)loader.Element("impactScale") };
            var rp = new CompProperties_SpaceRailgun { shotEnergy = (float)accelerator.Element("shotEnergy"),
                kineticEnergyBonus = (float)accelerator.Element("kineticEnergyBonus") };
            var battery = new CompPowerBattery();
            var net = (PowerNet)Raw(typeof(PowerNet)); net.batteryComps = new List<CompPowerBattery> { battery };
            var power = new CompPowerTrader { transNet = net }; Set(power, "powerOnInt", true);
            var weapon = new CompSpaceWeapon { props = wp }; Add(5, 5, 500, power, weapon);
            var segments = new List<CompSpaceRailgun>();
            for (int i = 0; i < 3; i++)
            {
                var segment = new CompSpaceRailgun { props = rp };
                var sp = new CompPowerTrader { transNet = net }; Set(sp, "powerOnInt", true);
                Add(6 + i, 5, 500, sp, segment); segments.Add(segment);
            }
            // Energy fixture supplies a known topology; spatial connection discovery is covered separately.
            wp.acceleratorStarts.Add(IntVec3.North);
            var segmentExit = SpaceWeaponGeometry.FootprintCenter(segments[2].parent) + Vector2.right;
            Set(weapon.Layout, "acceleration", new SpaceWeaponAccelerationSolution(3 * rp.kineticEnergyBonus, segmentExit, segments));
            foreach (var segment in segments)
                weapon.Layout.segmentAttachments.Add(segment, new List<ThingWithComps>());
            var energy = new SpaceWeaponEnergy();
            bool Plan(float available)
            {
                Set(battery, "storedEnergy", available);
                return energy.Evaluate(weapon);
            }
            Check(!Plan(wp.shotEnergy - 1) && battery.StoredEnergy == wp.shotEnergy - 1,
                suffix + " insufficient loader pulse refuses without spending");
            Check(Plan(wp.shotEnergy + rp.shotEnergy)
                && energy.kineticEnergyBonus == rp.kineticEnergyBonus
                && battery.StoredEnergy == wp.shotEnergy + rp.shotEnergy,
                suffix + " shared battery is reserved once and cannot fund three segments with one pulse");
            float fullCost = wp.shotEnergy + 3 * rp.shotEnergy;
            var countNet = new Harmony("DeltaV.Regression.WeaponNetQuery");
            countNet.Patch(AccessTools.Method(typeof(PowerNet), "CurrentStoredEnergy"),
                prefix: new HarmonyMethod(typeof(Program), nameof(CountStoredEnergy)));
            try
            {
                storedEnergyReads = 0;
                Check(Plan(fullCost) && energy.active.Count == 3 && storedEnergyReads == 1,
                    suffix + " full shared-net chain sums stored energy once per query");
                var targetPose = new SpacePose(OrbitSphere.Move(hull.pose.position, new Vector2(100, 30)), 0)
                    { velocity = new Vector2(4, -8) };
                hull.pose.velocity = new Vector2(-2, 3);
                foreach (float charge in new[] { fullCost, wp.shotEnergy + rp.shotEnergy, wp.shotEnergy - 1 })
                {
                    Set(battery, "storedEnergy", charge);
                    var preview = SpaceWeaponService.AimInfo(weapon, hull);
                    var firing = SpaceWeaponBallistics.Read(weapon, hull, weapon.ExecutionEnergy, true).aim;
                    SpaceWeaponBallistics.TryAim(preview, hull.pose, targetPose, out var previewPoint);
                    SpaceWeaponBallistics.TryAim(firing, hull.pose, targetPose, out var firingPoint);
                    float massForPreview = 30;
                    int expectedStages = charge >= fullCost ? 3 : charge >= wp.shotEnergy + rp.shotEnergy ? 1 : 0;
                    float expectedSpeed = (float)Math.Sqrt(2 * (wp.launchKineticEnergy + expectedStages * rp.kineticEnergyBonus) / massForPreview);
                    Check(Math.Abs(preview.Speed - expectedSpeed) < .001f,
                        suffix + " production preview adds only paid stage kinetic energy");
                    rail.GetCompProperties<CompProperties_SpaceProjectile>().mass = massForPreview * 1.5f;
                    var uraniumPreview = SpaceWeaponService.AimInfo(weapon, hull);
                    Check(Math.Abs(uraniumPreview.Speed - preview.Speed / Math.Sqrt(1.5)) < .001f,
                        suffix + " heavier rail projectile gets the same energy and a lower speed");
                    rail.GetCompProperties<CompProperties_SpaceProjectile>().mass = massForPreview;
                    Check(preview.Speed == firing.Speed && preview.MuzzleMap == firing.MuzzleMap
                        && preview.MuzzleMap == SpaceWeaponGeometry.MuzzleMapPoint(weapon)
                        && preview.MuzzleMap == weapon.Layout.acceleration.muzzleMap
                        && previewPoint == firingPoint && battery.StoredEnergy == charge,
                        suffix + " automatic and preview parameters agree without spending at charge " + charge);
                }
                Plan(fullCost); energy.Commit();
                Check(battery.StoredEnergy == 0f, suffix + " committing a full shared-net plan pays exactly once");
            }
            finally { countNet.UnpatchAll(countNet.Id); }
            // Leave the middle segment unfunded; a later segment on its own net still contributes.
            var separate = (PowerNet)Raw(typeof(PowerNet));
            var extraBattery = new CompPowerBattery(); Set(extraBattery, "storedEnergy", rp.shotEnergy);
            separate.batteryComps = new List<CompPowerBattery> { extraBattery };
            segments[2].parent.GetComp<CompPowerTrader>().transNet = separate;
            Check(Plan(wp.shotEnergy + rp.shotEnergy)
                && energy.kineticEnergyBonus == 2 * rp.kineticEnergyBonus,
                suffix + " unfunded middle segment does not block later funded acceleration");
            XElement cap = Comp("DeltaV_Building_RailgunCapacitor" + suffix, "SwitchableBattery");
            Check((float)cap.Element("storedEnergyMax") == rp.shotEnergy
                && (float)cap.Element("efficiency") == 1
                && cap.Element("chargingWatts") == null && cap.Element("maxOutputWatts") == null,
                suffix + " capacitor stores one paid pulse and uses vanilla surplus charging at full efficiency");

            segments[2].parent.GetComp<CompPowerTrader>().transNet = net;
            var recovery = new CompRailgunEnergyRecovery { props = new CompProperties_RailgunEnergyRecovery() };
            var recovery2 = new CompRailgunEnergyRecovery { props = new CompProperties_RailgunEnergyRecovery() };
            Set(recovery, "enabled", true); Set(recovery2, "enabled", true);
            var module = Add(10, 5, 100, recovery);
            var module2 = Add(11, 5, 100, recovery2);
            var local = weapon.Layout.segmentAttachments[segments[0]];
            local.Add(module);
            Check(Plan(wp.shotEnergy + rp.shotEnergy * .75f) && energy.active.Count == 1,
                suffix + " one recovery makes its segment affordable at exactly 75 percent");
            energy.Commit();
            Check(battery.StoredEnergy == 0f, suffix + " recovery discount is committed once with full loader cost");
            local.Add(module2);
            Check(Plan(wp.shotEnergy + rp.shotEnergy * .5f) && energy.active.Count == 1,
                suffix + " two recovery modules stack additively to 50 percent");
            Check(Plan(wp.shotEnergy + rp.shotEnergy * .5f - 1) && energy.active.Count == 0,
                suffix + " recovery still requires the whole discounted pulse");
            Set(recovery2, "enabled", false);
            Check(Plan(wp.shotEnergy + rp.shotEnergy * .5f) && energy.active.Count == 0,
                suffix + " disabling recovery updates live affordability without rebuilding layout");
            local.Remove(module2);
            var reserve = new CompSwitchableBattery { props = new CompProperties_SwitchableBattery { storedEnergyMax = 3600 } };
            var capAttachment = new CompSpaceWeaponCapacitor { props = new CompProperties_SpaceWeaponCapacitor() };
            Set(capAttachment, "enabled", true); Set(reserve, "storedEnergy", rp.shotEnergy * .75f);
            local.Add(Add(12, 5, 100, reserve, capAttachment));
            Check(Plan(wp.shotEnergy) && energy.active.Count == 1,
                suffix + " capacitor plus recovery funds the reduced pulse from local reserve");
            energy.Commit();
            Check(battery.StoredEnergy == 0f && reserve.StoredEnergy == 0f,
                suffix + " mixed loadout deducts grid base and discounted capacitor pulse separately");
            // The same capacitor is now both a dedicated local source and a public grid battery.
            reserve.transNet = net; net.batteryComps.Insert(0, reserve);
            float localCost = rp.shotEnergy * .75f;
            Set(reserve, "storedEnergy", localCost);
            Check(Plan(wp.shotEnergy) && energy.active.Count == 1,
                "grid-first reservation cannot reuse the connected local capacitor for later segments");
            energy.Commit();
            Check(battery.StoredEnergy == 0 && reserve.StoredEnergy == 0,
                "connected capacitor pays its reserved local pulse before public grid withdrawal");
            Set(reserve, "storedEnergy", wp.shotEnergy);
            Check(Plan(0) && energy.active.Count == 0,
                "loader spending the entire connected capacitor leaves no phantom local pulse");
            energy.Commit();
            Check(reserve.StoredEnergy == 0, "grid-only draw consumes connected capacitor exactly once");
            local.Remove(reserve.parent);
            weapon.Layout.attachments.Add(reserve.parent);
            Set(reserve, "storedEnergy", wp.shotEnergy);
            Check(Plan(localCost) && energy.active.Count == 1,
                "local-first reservation subtracts from the shared net before downstream grid planning");
            energy.Commit();
            Check(battery.StoredEnergy == 0 && reserve.StoredEnergy == 0,
                "local-first mixed payment conserves both battery balances");
            weapon.Layout.attachments.Clear();
            net.batteryComps.Remove(reserve); reserve.transNet = null;
            local.Clear();
            Check(Plan(wp.shotEnergy + rp.shotEnergy * .75f) && energy.active.Count == 0,
                suffix + " removing recovery restores full segment price");
        }
    }
}






