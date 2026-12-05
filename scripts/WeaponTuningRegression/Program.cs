using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static int checks;
    static void Check(bool value, string name)
    { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
    static bool Near(double a, double b) => Math.Abs(a - b) < .001f * Math.Max(1, Math.Abs(b));
    static readonly MethodInfo Advance = typeof(CompWeaponTuning).GetMethod("AdvanceThermalTick", BindingFlags.Instance | BindingFlags.NonPublic);
    static void Tick(CompWeaponTuning gun, int ticks) { for (int i = 0; i < ticks; i++) Advance.Invoke(gun, null); }
    static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) => {
            string path = Path.Combine(args[0], name.Name + ".dll");
            if (name.Name == "0Harmony" && !File.Exists(path))
                path = Path.GetFullPath(Path.Combine(args[0], "../../workshop/content/294100/2009463077/1.7/Assemblies/0Harmony.dll"));
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try {
            DeepProfiler.enabled = false;
            RegressionCaseRunner.Run("Weapons", new() {
                ["tuning"] = () => Run(args[1]), ["projectile-adaptation"] = () => RunNativeProjectileAdaptationChecks(args[1]),
                ["shield-energy"] = CheckShieldNormalEnergy, ["lateral-defs"] = () => CheckLateralDefinitions(args[1]),
                ["shield-capacity"] = () => CheckShieldCapacity(args[1]), ["power-and-facing"] = CheckTurretPowerAndShieldFacing
            });
            if (RegressionCaseRunner.IsWorker) return 0;
            if (args.Contains("--auto-weapon-adaptation-audit")) RunAutoWeaponAdaptationAudit(args[1]);
            else if (args.Contains("--energy-impulse-audit")) RunEnergyImpulseAudit(args[1], RunOutputAudit(args[1]));
            else if (args.Contains("--role-balance-audit")) RunRoleBalanceAudit(args[1], RunOutputAudit(args[1]));
            else if (args.Contains("--thermal-balance-audit")) RunThermalBalanceAudit(args[1], RunOutputAudit(args[1]));
            else if (args.Contains("--shield-duration-audit")) RunShieldDurationAudit(args[1], RunOutputAudit(args[1]));
            else if (args.Contains("--output-audit")) RunOutputAudit(args[1]);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
    static CompWeaponTuning Gun(XElement def)
    {
        var props = new CompProperties_WeaponTuning();
        foreach (var node in def.Element("comps").Elements("li").Single(x => (string)x.Attribute("Class") == "DeltaV.CompProperties_WeaponTuning").Elements())
        {
            var field = props.GetType().GetField(node.Name.LocalName);
            field.SetValue(props, Convert.ChangeType(node.Value, field.FieldType, System.Globalization.CultureInfo.InvariantCulture));
        }
        var gun = new CompWeaponTuning(); gun.Initialize(props); return gun;
    }

    static CompSpaceWeaponMagazine Magazine(XElement def)
    {
        var props = new System.Collections.Generic.List<CompProperties>();
        foreach (var node in def.Element("comps").Elements("li").Where(x => (string)x.Attribute("Class") == "DeltaV.CompProperties_GunSupply"))
        {
            var supply = new CompProperties_GunSupply {
                kind = Enum.Parse<GunSupplyKind>((string)node.Element("kind")),
                alternateHead = node.Element("alternateHead") is { } alternate ? AmmunitionDef(alternate.Value) : null,
                fuelCapacity = (float)node.Element("fuelCapacity"),
                initialConfigurableTargetFuelLevel = (float)node.Element("initialConfigurableTargetFuelLevel"),
                fuelFilter = new ThingFilter()
            };
            supply.fuelFilter.SetAllow(AmmunitionDef(node.Descendants("thingDefs").Single().Element("li").Value), true);
            props.Add(supply);
        }
        var magazineConfig = AuditComp(def, "DeltaV.CompProperties_SpaceWeaponMagazine");
        props.Add(new CompProperties_SpaceWeaponMagazine
        {
            defaultPriority = (int?)magazineConfig.Element("defaultPriority") ?? 0,
            ammoPerShot = (float?)magazineConfig.Element("ammoPerShot") ?? 1f,
        });
        var thing = new ThingWithComps { def = new ThingDef { comps = props } };
        thing.InitializeComps();
        return thing.GetComp<CompSpaceWeaponMagazine>();
    }

    static ThingDef AmmunitionDef(string name)
    {
        var existing = DefDatabase<ThingDef>.GetNamedSilentFail(name);
        if (existing != null) return existing;
        var def = new ThingDef { defName = name, label = name };
        DefDatabase<ThingDef>.Add(def);
        return def;
    }

    static MethodInfo MagazineMethod(string name) => typeof(CompSpaceWeaponMagazine)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);

    sealed class RejectedGunLaunch : ISpaceWeaponLaunch
    {
        public bool TryLaunch(SpaceWeaponShot shot) => false;
    }

    static void CheckMagazineLoad(XElement gunDef, XElement auxiliaryDef)
    {
        var builtIn = Magazine(gunDef);
        var auxiliary = Magazine(auxiliaryDef);
        var otherGun = Magazine(gunDef);
        var builtInHeads = builtIn.Supply(GunSupplyKind.Heads);
        var auxHeads = auxiliary.Supply(GunSupplyKind.Heads);
        var steel = AmmunitionDef("DeltaV_SteelHead");
        var uranium = AmmunitionDef("DeltaV_UraniumHead");
        var charge = AmmunitionDef("DeltaV_Propellant");
        var switchHead = typeof(CompGunSupply).GetMethod("TrySwitchHead", BindingFlags.Instance | BindingFlags.NonPublic);
        builtIn.Supply(GunSupplyKind.Propellant).Refuel(4);
        Check(builtIn.SupplyFor(steel) == builtInHeads && auxiliary.SupplyFor(uranium) == auxHeads,
            "new gun and auxiliary accept their configured default heads");
        Check((bool)switchHead.Invoke(builtInHeads, new object[] { uranium })
            && (bool)switchHead.Invoke(auxHeads, new object[] { steel })
            && builtIn.SupplyFor(steel) == null && builtIn.SupplyFor(uranium) == builtInHeads
            && auxiliary.SupplyFor(uranium) == null && auxiliary.SupplyFor(steel) == auxHeads
            && otherGun.SupplyFor(steel) != null && builtIn.PropellantCount == 4,
            "changing an empty head compartment changes only its own filter and keeps its propellant");
        Check(!(bool)switchHead.Invoke(builtInHeads, new object[] { charge }), "head selector rejects propellant");

        var weaponConfig = AuditComp(gunDef, "DeltaV.CompProperties_SpaceWeapon");
        var projectile = AmmunitionDef((string)weaponConfig.Element("armorPiercingProjectileDef"));
        var weapon = new CompSpaceWeapon { parent = builtIn.parent, props = new CompProperties_SpaceWeapon
        {
            armorPiercingHeadDef = uranium,
            armorPiercingProjectileDef = projectile,
            armorPiercingUnitMass = (float)weaponConfig.Element("armorPiercingUnitMass"),
            armorPiercingPenetrationScale = (float)weaponConfig.Element("armorPiercingPenetrationScale")
        } };
        weapon.parent.AllComps.Add(weapon);
        var tuning = Gun(gunDef);
        tuning.parent = weapon.parent;
        weapon.parent.AllComps.Add(tuning);
        Check((bool)switchHead.Invoke(auxHeads, new object[] { uranium })
            && ReferenceEquals(MagazineMethod("ResolveProjectile").Invoke(auxiliary, new object[] { weapon }), projectile)
            && Equals(MagazineMethod("UnitMass").Invoke(builtIn, new object[] { weapon }),
                MagazineMethod("UnitMass").Invoke(auxiliary, new object[] { weapon }))
            && Equals(MagazineMethod("PenetrationScale").Invoke(builtIn, new object[] { weapon }),
                MagazineMethod("PenetrationScale").Invoke(auxiliary, new object[] { weapon })),
            "uranium has the same projectile, unit mass and penetration scale from either magazine");
        builtInHeads.Refuel(2);
        auxHeads.Refuel(2);
        var hasLoad = MagazineMethod("HasLoad");
        bool Loaded(CompSpaceWeaponMagazine magazine) => (bool)hasLoad.Invoke(magazine, new object[] { weapon });
        Check(Loaded(builtIn) && !Loaded(auxiliary) && builtIn.SelectedProjectileDef == projectile,
            "the bare cannon can fire uranium; an auxiliary without charge cannot supply a shot");
        var failedShot = new SpaceWeaponShot(null, weapon, null, default) { magazine = builtIn };
        typeof(SpaceWeaponShot).GetField("emitter", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(failedShot, new RejectedGunLaunch());
        Check(!(bool)typeof(SpaceWeaponShot).GetMethod("LaunchPrepared", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(failedShot, null) && builtIn.HeadCount == 2 && builtIn.PropellantCount == 4,
            "a rejected launch leaves both native inventories intact");
        MagazineMethod("ConsumeLoad").Invoke(builtIn, new object[] { 2, 4 });
        Check(!Loaded(builtIn) && builtIn.HeadCount == 0 && builtIn.PropellantCount == 0
            && auxiliary.HeadCount == 2, "a successful load consumes both supplies of the chosen magazine only");
        builtIn.Supply(GunSupplyKind.Propellant).Refuel(4);
        Check(!Loaded(builtIn) && !Loaded(auxiliary), "heads and charge in different magazines cannot be combined");
    }

    static void ExposeMagazine(CompSpaceWeaponMagazine magazine)
    {
        foreach (ThingComp comp in magazine.parent.AllComps) comp.PostExposeData();
    }
    static void Run(string repo)
    {
        DeepProfiler.enabled = false;
        var defs = XDocument.Load(Path.Combine(repo, "1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml"));
        XElement Def(string name) => defs.Root.Elements().Single(x => (string)x.Element("defName") == name);
        float v = SpaceKinetics.LaunchSpeed(1, 1), heavy = SpaceKinetics.LaunchSpeed(1, 16);
        Check(Near(v, 60) && Near(heavy, 15), "fixed charge: mass slows the projectile");
        Check(Near(SpaceKinetics.ImpactFactor(16, heavy), SpaceKinetics.ImpactFactor(1, v)), "fixed charge preserves penetration budget at every mass");
        Check(Near(SpaceKinetics.Energy(16, heavy), SpaceKinetics.Energy(1, v)), "launch energy depends on charge, not head mass");
        Check(Near(SpaceKinetics.LaunchSpeed(4, 1), 120), "more charge increases speed");
        Check(SpaceKinetics.ImpactFactor(100, 0) == 0, "stationary fragments cause no impact damage");
        var effect = new ImpactOutcomePart { damage = 24, kineticMassScaling = true };
        Check(Near(SpaceImpactEffects.ComputeDamage(effect, heavy, 0, 1, 16), 24), "production damage uses actual mass and speed");

        var rapid = Gun(Def("DeltaV_Weapon_RapidMainSmall"));
        var cannon = Gun(Def("DeltaV_Weapon_CannonTurret"));
        cannon.charge = cannon.mass = 1; cannon.CommitShot();
        Check(cannon.RemainingTicks == 15 && cannon.overheated, "1/1 heavy shot has only 15 ticks of charge-based heat");
        cannon.charge = cannon.mass = 32;
        Tick(cannon, 14); Check(cannon.RemainingTicks == 1, "retuning cannot change heat already committed");
        Tick(cannon, 1); Check(cannon.RemainingTicks == 0 && !cannon.overheated, "heavy cycle completes normally");
        cannon.CommitShot(); Check(cannon.RemainingTicks == 480, "32 charge requires 480 cooling ticks without a mechanical floor");
        cannon.charge = cannon.mass = 1;
        Tick(cannon, 300); Check(cannon.overheated && cannon.RemainingTicks > 0, "lowering load cannot bypass thermal lock");
        Tick(cannon, 341); Check(cannon.RemainingTicks == 0 && !cannon.overheated, "heavy heat fully dissipates");
        rapid.interval = rapid.Settings.minInterval;
        for (int i = 0; i < 1000 && !rapid.overheated; i++) { if (rapid.RemainingTicks == 0) rapid.CommitShot(); Tick(rapid, 1); }
        Check(rapid.overheated, "rapid burst reaches overheat lock");
        rapid.interval = rapid.Settings.maxInterval; Tick(rapid, 200);
        Check(rapid.overheated && rapid.heat > 0 && rapid.heat < rapid.Settings.heatCapacity, "rapid remains locked below threshold until completely cold");
        Tick(rapid, 500); Check(!rapid.overheated && rapid.RemainingTicks == 0, "rapid unlocks only after full cooling");
        for (int i = 0; i < 2000; i++) { if (rapid.RemainingTicks == 0) rapid.CommitShot(); Tick(rapid, 1); }
        Check(!rapid.overheated, "lowest rate can balance continuous cooling");
        var laser = Gun(Def("DeltaV_Weapon_LaserTurret")); laser.power = 4; laser.CommitShot();
        Check(laser.heat == 0 && !laser.overheated && laser.RemainingTicks == 12, "laser has power tuning without added thermal system");
        var magazine = Magazine(Def("DeltaV_Weapon_CannonTurret"));
        var heads = magazine.Supply(GunSupplyKind.Heads);
        var propellant = magazine.Supply(GunSupplyKind.Propellant);
        var uraniumHead = AmmunitionDef("DeltaV_UraniumHead");
        Check((bool)typeof(CompGunSupply).GetMethod("TrySwitchHead", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(heads, new object[] { uraniumHead }), "the existing save fixture switches the empty built-in magazine to uranium");
        Check(!magazine.HasHeads(1) && !magazine.HasPropellant(1), "new magazines start empty");
        Check(heads is CompRefuelable && propellant is CompRefuelable, "both inventories are native refuelable components");
        Check(heads.TargetFuelLevel == heads.Props.fuelCapacity && propellant.TargetFuelLevel == propellant.Props.fuelCapacity,
            "new loading targets default to physical capacity");
        heads.Refuel(37); propellant.Refuel(19);
        Check(magazine.HasHeads(37) && !magazine.HasHeads(38) && magazine.HasPropellant(19) && !magazine.HasPropellant(20), "independent integer stock gates full requested load");
        heads.TargetFuelLevel = 50; propellant.TargetFuelLevel = 22;
        Check(heads.Missing == 13 && propellant.Missing == 3, "refueling quantities respect independent configured targets");
        heads.TargetFuelLevel = 0;
        Check(heads.Missing == 0 && !heads.CanLoad(true) && heads.Fuel == 37, "zero target stops loading without deleting existing ammunition");
        propellant.TargetFuelLevel = 10;
        Check(propellant.Missing == 0 && !propellant.CanLoad(true), "lowering target while carrying prevents extra refueling");
        heads.TargetFuelLevel = 50; propellant.TargetFuelLevel = 22; heads.allowAutoRefuel = false;
        Check(!heads.CanLoad(false) && heads.CanLoad(true), "automatic loading toggle still permits forced loading");
        magazine.ConsumeHeads(7); magazine.ConsumePropellant(3);
        Check(heads.Fuel == 30 && propellant.Fuel == 16, "shot commit consumes the native stocks exactly once");
        heads.Refuel(7); propellant.Refuel(3);
        var headBar = new Gizmo_GunSupply(heads); var chargeBar = new Gizmo_GunSupply(propellant);
        var targetProperty = typeof(Gizmo_GunSupply).GetProperty("Target", BindingFlags.Instance | BindingFlags.NonPublic);
        var dragProperty = typeof(Gizmo_GunSupply).GetProperty("DraggingBar", BindingFlags.Instance | BindingFlags.NonPublic);
        targetProperty.SetValue(headBar, 0.251f);
        Check(heads.TargetFuelLevel == 151 && propellant.TargetFuelLevel == 22, "native slider sets integer target on the selected compartment only");
        dragProperty.SetValue(headBar, true);
        Check((bool)dragProperty.GetValue(headBar) && !(bool)dragProperty.GetValue(chargeBar), "dual native sliders do not share dragging state");
        cannon.charge = 21; cannon.mass = 27; cannon.CommitShot(); Tick(cannon, 43);
        string save = Path.Combine(RegressionCaseRunner.DirectoryForCase, "state.xml");
        Scribe.saver.InitSaving(save, "weapon"); cannon.PostExposeData(); ExposeMagazine(magazine); Scribe.saver.FinalizeSaving();
        var restored = Gun(Def("DeltaV_Weapon_CannonTurret"));
        var restoredMagazine = Magazine(Def("DeltaV_Weapon_CannonTurret"));
        Scribe.loader.InitLoading(save); restored.PostExposeData(); ExposeMagazine(restoredMagazine); Scribe.loader.FinalizeLoading();
        Check(restored.charge == 21 && restored.mass == 27 && restored.overheated
            && Near(restored.heat, cannon.heat) && restored.RemainingTicks == cannon.RemainingTicks, "Scribe round trip preserves tuning, heat and thermal lock");
        Check(restoredMagazine.HeadCount == 37 && restoredMagazine.PropellantCount == 19, "Scribe round trip preserves both stock counts");
        var restoredHeads = restoredMagazine.Supply(GunSupplyKind.Heads);
        var restoredCharge = restoredMagazine.Supply(GunSupplyKind.Propellant);
        Check(restoredHeads.SelectedHead == uraniumHead && restoredMagazine.SupplyFor(uraniumHead) == restoredHeads
            && restoredMagazine.SupplyFor(AmmunitionDef("DeltaV_SteelHead")) == null,
            "Scribe preserves the selected head and restores its per-instance refueling filter");
        Check(restoredHeads.TargetFuelLevel == 151 && restoredCharge.TargetFuelLevel == 22
            && !restoredHeads.allowAutoRefuel && restoredCharge.allowAutoRefuel, "Scribe preserves independent native targets and auto-refuel switches");
        var pose = new SpacePose(Vector3.forward, .3f) { velocity = new Vector2(8, -2), angularVelocity = .2f };
        Vector3 contact = SpaceTransform.ShipLocalToUniverse(pose, new Vector2(10, 0));
        var incomingPose = new SpacePose(contact, 0) { velocity = SpaceTransform.VelocityAtUniversePoint(pose, contact) + new Vector2(30, 4) };
        Check((SpaceTransform.RelativeVelocityAtContact(incomingPose, pose, contact) - new Vector2(30, 4)).magnitude < .001f, "contact velocity includes defender rotation");
        var common = new Vector2(20, 10);
        incomingPose.velocity += SpaceTransform.TransportTangent(common, pose.position, contact); pose.velocity += common;
        Check((SpaceTransform.RelativeVelocityAtContact(incomingPose, pose, contact) - new Vector2(30, 4)).magnitude < .001f, "common drift does not change impact energy");
        var recipes = XDocument.Load(Path.Combine(repo, "1.6/Defs/SpaceCombat/DeltaV_GunSupplies.xml"));
        Check(recipes.Root.Elements("RecipeDef").All(x => (float)x.Element("ingredients").Element("li").Element("count") == 20
            && (int)x.Element("products").Elements().Single() == 200), "batch economy: 20 material yields 200 components");
        Check((string)recipes.Root.Elements("RecipeDef").First().Descendants("thingDefs").First().Element("li") == "Steel", "propellant requires steel, not fuel");
        var effects = XDocument.Load(Path.Combine(repo, "1.6/Defs/SpaceCombat/DeltaV_SpaceImpactEffects.xml"));
        var steel = AuditEffect(effects, "DeltaV_Impact_SteelShellVsStructure");
        var uranium = AuditEffect(effects, "DeltaV_Impact_CannonVsStructure");
        Check(steel.highExplosive != null && !steel.penetrates && uranium.highExplosive == null && uranium.penetrates
            && uranium.kineticMassScaling, "steel blasts and uranium spends a kinetic penetration budget");
        foreach (var (charge, headsCount, radius, blast, budget) in new[]
        {
            (1, 1, .75f, 32, 24.224f), (4, 2, 1.25f, 64, 95.378f), (24, 24, 1.8f, 480, 516.119f),
            (48, 48, 2.4f, 760, 916.421f), (1, 96, 3f, 1120, 24.224f), (96, 96, 3f, 1120, 1467.699f)
        })
        {
            float uraniumShotMass = headsCount * 1.5f;
            float uraniumSpeed = SpaceKinetics.LaunchSpeed(charge, uraniumShotMass);
            Check(Near(steel.highExplosive.Radius(headsCount), radius)
                && Near(SpaceImpactEffects.ComputeDamage(steel, 5, 1, .3f, headsCount), blast)
                && Near(SpaceImpactEffects.ComputeDamage(steel, 120, 0, 1, headsCount), blast)
                && Near(SpaceImpactEffects.ComputeDamage(uranium, uraniumSpeed, 0, 1, uraniumShotMass), budget),
                $"approved steel and uranium impact values at {charge}/{headsCount}");
        }
        var chemicalGuard = AuditEffect(effects, "DeltaV_Impact_VsShield");
        var railImpact = AuditEffect(effects, "DeltaV_Impact_RailgunVsStructure");
        var railGuard = AuditEffect(effects, "DeltaV_Impact_RailgunVsShield");
        foreach (var (charge, expected) in new[] { (1,24), (4,95), (16,358), (18,399), (20,439),
            (24,516), (32,661), (48,916), (64,1132), (80,1314), (96,1468) })
        {
            foreach (float mass in new[] { 1.5f, 144f })
            {
                float speed = SpaceKinetics.LaunchSpeed(charge, mass);
                Check(Math.Round(SpaceImpactEffects.ComputeDamage(uranium, speed, 0, 1, mass)) == expected
                    && Near(SpaceImpactEffects.ComputeDamage(chemicalGuard, speed, 0, 1, mass), 3 * charge),
                    $"chemical AP at charge {charge} and mass {mass} meets structure and guard anchors");
            }
        }
        foreach (var (length, expected) in new[] { (1,494), (5,1952), (10,2997), (20,3855), (1000,4200) })
        {
            float speed = SpaceKinetics.Speed(30, length * 112500f);
            Check(Math.Round(SpaceImpactEffects.ComputeDamage(railImpact, speed, 0, 1, 30)) == expected
                && Near(SpaceImpactEffects.ComputeDamage(railGuard, speed, 0, 1, 30), 500 * length),
                $"rail length {length} meets independent structure and guard anchors");
        }
        foreach (string name in new[] { "DeltaV_Weapon_CannonTurret", "DeltaV_Weapon_HeavyMainMedium",
            "DeltaV_Weapon_RapidMainSmall", "DeltaV_Weapon_RapidMainMedium" })
        {
            var weapon = AuditComp(Def(name), "DeltaV.CompProperties_SpaceWeapon");
            Check((string)weapon.Element("armorPiercingProjectileDef") == (string)weapon.Element("projectileDef") + "Uranium",
                name + " declares its alternate uranium projectile");
        }
        var medium = Gun(Def("DeltaV_Weapon_HeavyMainMedium"));
        Check(medium.Settings.maxCharge == 96 && medium.Settings.maxMass == 96 && medium.ShotHeat == 192 && medium.ShotInterval == 480,
            "medium heavy 48/48 uses 24 cooling and 8 seconds");
        medium.charge = 1; medium.mass = 96;
        Check(medium.ShotHeat == 4 && medium.ShotInterval == 10 && medium.CycleTicks == 0,
            "1/96 heavy preserves intended fast, slow-projectile configuration");
        medium.CommitShot(); Tick(medium, 10);
        Check(!medium.overheated && medium.RemainingTicks == 0, "medium low charge cools in exactly 10 ticks");
        medium.charge = medium.mass = 96; medium.CommitShot(); Tick(medium, 960);
        Check(!medium.overheated && medium.RemainingTicks == 0, "medium maximum charge cools in exactly 16 seconds");
        var mediumRapid = Gun(Def("DeltaV_Weapon_RapidMainMedium"));
        Check(mediumRapid.charge == 4 && mediumRapid.mass == 2 && mediumRapid.ShotHeat == 20
            && mediumRapid.Settings.heatCapacity == 340 && mediumRapid.Settings.coolingPerSecond == 85,
            "medium rapid uses fixed 4/2 load and increased thermal hardware");
        CheckMagazineLoad(Def("DeltaV_Weapon_RapidMainMedium"), Def("DeltaV_Building_UraniumMagazine"));
        int BurstTicks(CompWeaponTuning gun) {
            for (int t = 0; t < 10000; t++) { if (gun.RemainingTicks == 0) gun.CommitShot(); if (gun.overheated) return t; Tick(gun, 1); }
            return -1;
        }
        int smallBurst = BurstTicks(Gun(Def("DeltaV_Weapon_RapidMainSmall"))), mediumBurst = BurstTicks(mediumRapid);
        Check(smallBurst == -1 && mediumBurst == 550,
            $"default rapid burst durations match their thermal hardware: {smallBurst}/{mediumBurst} ticks");

    }

    static void CheckTurretPowerAndShieldFacing()
    {
        Game previous = Current.Game;
        Current.Game = (Game)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Game));
        Current.Game.tickManager = (TickManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        var ticks = typeof(TickManager).GetField("ticksGameInt", BindingFlags.Instance | BindingFlags.NonPublic);
        var powered = typeof(CompPowerTrader).GetField("powerOnInt", BindingFlags.Instance | BindingFlags.NonPublic);
        try
        {
            var body = new ThingWithComps { def = new ThingDef { comps = new() {
                new CompProperties_SpaceWeaponTraverse(),
                new CompProperties_Power { compClass = typeof(CompPowerTrader) }
            } } };
            body.InitializeComps();
            var traverse = body.GetComp<CompSpaceWeaponTraverse>();
            var power = body.GetComp<CompPowerTrader>();
            ticks.SetValue(Find.TickManager, 1);
            traverse.AimAt(1f);
            Check(traverse.CurrentAngle == 0f, "unpowered space aiming preserves turret heading");
            powered.SetValue(power, true);
            ticks.SetValue(Find.TickManager, 2);
            traverse.AimAt(1f);
            Check(traverse.CurrentAngle > 0f, "power restoration resumes turning without waiting for a new target");
            float stopped = traverse.CurrentAngle;
            powered.SetValue(power, false);
            traverse.AimAt(-1f);
            Check(traverse.CurrentAngle == stopped, "power loss in the same tick prevents another turn");
            powered.SetValue(power, true);
            ticks.SetValue(Find.TickManager, 3);
            traverse.AimAt(1f);
            Check(traverse.CurrentAngle > stopped, "powered space aiming still advances the turret");

            var projector = new Building { def = new ThingDef { thingClass = typeof(Building), comps = new() {
                new CompProperties_SpaceShield()
            }, size = new IntVec2(3, 3), building = new BuildingProperties { turretTopDrawSize = 2.8f } } };
            projector.InitializeComps();
            var shield = projector.GetComp<CompSpaceShield>();
            Check(ReferenceEquals(SpaceTurretTopRenderer.SourceFor(projector), shield),
                "ordinary Building restored from prefab resolves its shield component as the top source");
            Check(SpaceTurretTopRenderer.Supports(projector.def),
                "shell render rule accepts the ordinary Building plus shield component contract");
            foreach (Rot4 rotation in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
            foreach (float angle in new[] { -90f, -30f, 0f, 60f, 90f })
            {
                projector.Rotation = rotation;
                shield.mode = SpaceShieldMode.Kinetic;
                shield.angleDeg = angle;
                shield.GetSegment(out _, out _, out Vector2 normal);
                Matrix4x4 local = SpaceTurretTopRenderer.MatrixFor(projector, shield, Vector3.zero,
                    Vector3.zero, 0f, Matrix4x4.identity, Quaternion.identity);
                Vector3 direction = local.MultiplyVector(Vector3.forward).normalized;
                var renderedForward = new Vector2(direction.x, direction.z);
                Check((renderedForward - normal).sqrMagnitude < .00001f,
                    $"shared turret artwork faces real shield normal: {rotation}, {angle}");
                Quaternion turn = Quaternion.Euler(0f, 37f, 0f);
                Matrix4x4 transform = Matrix4x4.TRS(new Vector3(13f, 0f, -8f), turn, Vector3.one);
                Matrix4x4 shell = SpaceTurretTopRenderer.MatrixFor(projector, shield, Vector3.zero,
                    Vector3.zero, 0f, transform, turn);
                Check((shell.MultiplyPoint3x4(Vector3.forward) - transform.MultiplyPoint3x4(
                    local.MultiplyPoint3x4(Vector3.forward))).sqrMagnitude < .00001f,
                    $"shell top uses the transformed map draw geometry: {rotation}, {angle}");
            }
        }
        finally { Current.Game = previous; }
    }
}
