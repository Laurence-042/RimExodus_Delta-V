using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using System;
using HarmonyLib;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckBomberCurveSampling(UniverseManager universe, Faction player)
    {
        var start = new SpacePose(Vector3.forward, .4f) { velocity = new Vector2(7f, -3f), angularVelocity = .2f };
        var path = new BomberFlightPath(start, new Vector2(40f, 20f), new Vector2(9f, 2f), 6f);
        path.Sample(0f, out var initialPosition, out var initialVelocity, out float angle, out float omega);
        Check(OrbitSphere.ArcCells(initialPosition, start.position) < .001f
            && (initialVelocity - start.velocity).magnitude < .001f && Mathf.Abs(omega - start.angularVelocity) < .001f,
            "curve starts at actual position, velocity and angular velocity");
        for (float t = .1f; t < 8f; t += .25f)
        {
            path.Sample(t - .01f, out var before, out _, out _, out _);
            path.Sample(t + .01f, out var after, out _, out _, out _);
            path.Sample(t, out var at, out var v, out _, out _);
            var derivative = SpaceTransform.TransportTangent(OrbitSphere.Offset(before, after) / .02f, before, at);
            Check((derivative - v).magnitude < .08f, $"curve spherical derivative at {t:F2}");
        }
        path.Sample(6f, out var join, out var joinV, out float joinAngle, out float joinW);
        path.next = new BomberFlightPath(new SpacePose(join, joinAngle) { velocity = joinV, angularVelocity = joinW },
            new Vector2(30f, -20f), Vector2.zero, 7f);
        path.Sample(5.999f, out var p0, out var v0, out _, out _);
        path.Sample(6.001f, out var p1, out var v1, out _, out _);
        Check(OrbitSphere.ArcCells(p0, p1) < .03f && (v0 - v1).magnitude < .03f,
            "return segments join without position or velocity jumps");
        path.Sample(4f, out _, out var horizonVelocity, out _, out _);
        Check(horizonVelocity.magnitude > 1f, "MPC prediction horizon is not a stopping point");
        CheckCrossingTraverse("DeltaV_Weapon_RapidMainSmall", false);
        CheckCrossingTraverse("DeltaV_Weapon_LaserTurret", true);
    }

    static void CheckCrossingTraverse(string weaponName, bool laser)
    {
        var world = CreateMapWorld();
        using var fixture = new EngagementFixturePatch(editTerrain: true);
        var scene = new Harmony("DeltaV.Regression.Crossing");
        try
        {
            foreach (var entry in new[] {
                AccessTools.Method(typeof(SpaceProjectileService), "RegisterImpactFx"),
                AccessTools.Method(typeof(SpaceProjectileService), "RecordBeamSegment"),
                AccessTools.Method(typeof(ImpactSoundUtility), "PlayImpactSound"),
                AccessTools.Method(typeof(DamageWatcher), "Notify_DamageTaken"),
                AccessTools.Method(typeof(Faction), "Notify_BuildingTookDamage"),
                AccessTools.Method(typeof(Building), "PostApplyDamage") })
                scene.Patch(entry, prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
            scene.Patch(AccessTools.Method(typeof(Thing), "RemoveAllReservationsAndDesignationsOnThis"),
                prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
            scene.Patch(AccessTools.PropertyGetter(typeof(Thing), "FlammableNow"),
                prefix: new HarmonyMethod(typeof(Program), nameof(BattleNotFlammable)));
            var defs = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_SpaceWeapons.xml").Root;
            var parts = defs.Elements().Single(d => (string)d.Element("defName") == weaponName).Element("comps").Elements();
            XElement Props(string name) => parts.Single(p => (string)p.Attribute("Class") == "DeltaV.CompProperties_" + name);
            var weapon = Props("SpaceWeapon");
            var traverse = Props("SpaceWeaponTraverse");
            var frame = FleetMap(world, 174000);
            var console = AddTestConsole(frame.map, Faction.OfPlayer, 174001);
            MoveCombatFixture(console.parent, frame.map.Center);
            SetEngagementFoundation(frame.map, CellRect.SingleCell(frame.map.Center), EngagementFoundation(), console.shipId);
            var round = TestBuildingDef((string)weapon.Element("projectileDef"));
            round.comps.Add(new CompProperties_SpaceProjectile { hasMap = false, speed = 60, laserRange = laser ? 120 : 0 });
            DamageDefOf.Bullet ??= new DamageDef { defName = "Bullet", harmsHealth = true };
            DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef { defName = "Crossing" + weaponName,
                projectileDefs = new List<ThingDef> { round }, defenderEffect = new ImpactOutcomePart {
                    kind = ImpactEffectKind.DamageMap, damageDef = DamageDefOf.Bullet, damage = 8, speedExponent = 0 } });
            SpaceImpactEffects.ResetCache();
            var gun = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon {
                defaultAutoTargets = (SpaceObjectTag)Enum.Parse(typeof(SpaceObjectTag), (string)weapon.Element("defaultAutoTargets")),
                topTurret = true, fireArcDeg = 360, range = (float)weapon.Element("range"),
                cooldownTicks = (int?)weapon.Element("cooldownTicks") ?? 3, intrinsicAimSkill = 20,
                projectileDef = round } };
            var mount = new CompSpaceWeaponTraverse { props = new CompProperties_SpaceWeaponTraverse {
                turnRateDegPerSec = (float)traverse.Element("turnRateDegPerSec"),
                fireToleranceDeg = (float)traverse.Element("fireToleranceDeg") } };
            AddFixtureComponents(console.parent, gun, mount);
            gun.Initialize(gun.props);
            gun.InitializeMountSettings();
            console.Vessel.Combat.weaponsArmed = true;
            var crossing = new ManeuverMotionObject(174002, TestMap(174002),
                new SpacePose(OrbitSphere.Move(frame.pose.position, new Vector2(12, 18)), 0));
            var hull = AddTestHull(crossing.map, FleetEnemy, 174003);
            InitializeScalePocketTile(crossing.map);
            crossing.map.lordManager = new Verse.AI.Group.LordManager(crossing.map);
            crossing.map.damageWatcher = new DamageWatcher();
            MoveCombatFixture(hull.parent, crossing.map.Center);
            SetStaticFixtureHealth(hull.parent, 500);
            crossing.member = hull.Vessel;
            world.RegisterObject(crossing);
            var lockOn = CombatTarget.ForShip(hull.Vessel.Identity);
            int shots = 0;
            for (int tick = 1; tick <= 60; tick++)
            {
                Set(Find.TickManager, "ticksGameInt", tick);
                crossing.pose.position = OrbitSphere.Move(frame.pose.position, new Vector2(12 - tick * .4f, 18));
                crossing.pose.velocity = SpaceTransform.TransportTangent(new Vector2(-24, 0), frame.pose.position, crossing.pose.position);
                if (!lockOn.TryResolve(world, out var target)) throw new Exception("Crossing craft lost its flight identity");
                if (world.Weapons.ApplyControl(gun, frame, new WeaponControlCommand(lockOn, target, true, WeaponControlSource.Automatic))) shots++;
                world.Projectiles.Tick();
                foreach (var flight in world.objects.Where(o => o.IsTransient).ToArray()) flight.AdvanceDrift(1f / 60f);
                world.Projectiles.ResolveCollisions();
                Call(world, "RunFrameActions");
            }
            Check(laser ? shots > 0 && hull.parent.HitPoints < 500 : shots == 0 && hull.parent.HitPoints == 500,
                $"{weaponName} crossing shots={shots}, remaining HP={hull.parent.HitPoints}, angle={mount.CurrentAngle * Mathf.Rad2Deg:F0}");
            if (!laser)
            {
                crossing.pose.velocity = Vector2.zero;
                bool fired = false;
                for (int tick = 61; tick <= 660 && !fired; tick++)
                {
                    Set(Find.TickManager, "ticksGameInt", tick);
                    if (!lockOn.TryResolve(world, out var target)) throw new Exception("Stationary craft lost its flight identity");
                    fired = world.Weapons.ApplyControl(gun, frame, new WeaponControlCommand(lockOn, target, true, WeaponControlSource.Automatic));
                }
                Check(fired, "the same rapid gun fires once the craft stops and the barrel catches up");
            }
        }
        finally { scene.UnpatchAll(scene.Id); }
    }

    static void CheckBomberDangerReturn(UniverseManager universe, Faction player, Faction hostile)
    {
        using var fixture = new EngagementFixturePatch(editTerrain: true);
        Set(hostile, "relations", new List<FactionRelation> { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = hostile, kind = FactionRelationKind.Hostile } });
        var origin = new SpacePose(Vector3.forward, 0);
        var own = new ManeuverMotionObject(166001, TestMap(166001, 7), origin);
        var drone = (CompEscortDrone)AddTestHull(own.map, player, 166002, new CompEscortDrone { props = new CompProperties_EscortDrone() });
        MoveCombatFixture(drone.parent, own.map.Center);
        own.member = drone.Vessel;
        ConfigureHeavyDroneMotion(own, drone);
        universe.RegisterObject(own);
        var enemy = new ManeuverMotionObject(166011, TestMap(166011, 15),
            new SpacePose(OrbitSphere.Move(origin.position, new Vector2(42f, 8f)), 0));
        var console = AddTestConsole(enemy.map, hostile, 166012);
        MoveCombatFixture(console.parent, enemy.map.Center);
        SetEngagementFoundation(enemy.map, new CellRect(5, 5, 5, 5), EngagementFoundation(), console.shipId);
        enemy.member = console.Vessel;
        universe.RegisterObject(enemy);
        var round = TestBuildingDef("bomberReturnLaser");
        round.comps.Add(new CompProperties_SpaceProjectile { hasMap = false, laserRange = 30f, speed = 60f });
        DefDatabase<SpaceImpactEffectDef>.Add(new SpaceImpactEffectDef { defName = "BomberReturnDamage",
            projectileDefs = new List<ThingDef> { round }, defenderEffect = new ImpactOutcomePart
            { kind = ImpactEffectKind.DamageMap, damage = 100f, incidenceMinFactor = 1f } });
        SpaceImpactEffects.ResetCache();
        var gun = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon
            { projectileDef = round, range = 30f, fireArcDeg = 360f, topTurret = true, intrinsicAimSkill = 20 } };
        AddFixtureComponents(console.parent, gun);
        enemy.member.Combat.weaponsArmed = true;
        var port = new SpacePose(OrbitSphere.Move(origin.position, new Vector2(100f, 0f)), 0);
        gun.autoTargets = SpaceObjectTag.Foundation | SpaceObjectTag.Shuttle;
        var samples = new List<CombatWeaponThreat>();
        CombatWeaponThreat.CaptureRaw(enemy.member, enemy, 0f, samples, own);
        Check(samples.Count > 0, "danger return fixture exposes actual armed weapon coverage");

        gun.autoTargets = SpaceObjectTag.Shuttle;
        samples.Clear();
        CombatWeaponThreat.CaptureRaw(enemy.member, enemy, 0f, samples, own);
        Check(samples.Count > 0, "point defense accepting this drone contributes a threat");
        gun.autoTargets = SpaceObjectTag.Projectile;
        samples.Clear();
        CombatWeaponThreat.CaptureRaw(enemy.member, enemy, 0f, samples, own);
        Check(samples.Count == 0, "missile-only point defense does not threaten a drone");
        gun.autoTargets = SpaceObjectTag.Shuttle;
        CombatWeaponThreat.CaptureRaw(enemy.member, enemy, 0f, samples, own);
        var results = new List<(float exposure, int exposedTicks, int ticks)>();
        var portStart = port;
        foreach (var scenario in new[] { (planned: false, moving: false), (planned: true, moving: false), (planned: true, moving: true) })
        {
            bool planned = scenario.planned;
            port = portStart;
            if (scenario.moving) port.velocity = new Vector2(1f, -1f);
            ManeuverMotionObject secondEnemy = null;
            if (scenario.moving)
            {
                secondEnemy = new ManeuverMotionObject(166021, TestMap(166021, 15),
                    new SpacePose(OrbitSphere.Move(origin.position, new Vector2(70f, -25f)), 0));
                var secondConsole = AddTestConsole(secondEnemy.map, hostile, 166022);
                MoveCombatFixture(secondConsole.parent, secondEnemy.map.Center);
                SetEngagementFoundation(secondEnemy.map, new CellRect(5, 5, 5, 5), EngagementFoundation(), secondConsole.shipId);
                secondEnemy.member = secondConsole.Vessel;
                universe.RegisterObject(secondEnemy);
                var pd = new CompSpaceWeapon { props = gun.props,
                    autoTargets = SpaceObjectTag.Shuttle };
                AddFixtureComponents(secondConsole.parent, pd);
                secondEnemy.member.Combat.weaponsArmed = true;
                secondEnemy.pose.velocity = new Vector2(0f, .25f);
            }
            own.pose = origin; own.pose.velocity = new Vector2(8f, 0f);
            bool arrived = false;
            var planner = new BomberAttackPlanner(universe, drone.Vessel.Identity);
            universe.Autopilot.NavigateToReference(drone.Vessel.Identity, _ => port, () => true,
                () => arrived = true, reason => throw new Exception(reason),
                trajectoryPlanner: planned ? planner.PlanReturn : null, trajectoryEnded: planner.ResetReturn);
            float exposure = 0f; int tick, exposedTicks = 0;
            long navigationTime = 0;
            using var csv = new System.IO.StreamWriter(System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, $"danger-return-{planned}-{scenario.moving}.csv"));
            csv.WriteLine("tick,x,y,speed,damageRate");
            for (tick = 0; tick < 7200 && !arrived; tick++)
            {
                Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
                if (scenario.moving) port.position = OrbitSphere.Move(port.position, port.velocity / 60f);
                if (secondEnemy != null)
                {
                    ShipPhysics.Integrate(secondEnemy, secondEnemy.layout, Vector2.zero, 0f, 1f / 60f, false, false, false);
                    if (tick % 6 == 0)
                    {
                        samples.Clear();
                        CombatWeaponThreat.CaptureRaw(enemy.member, enemy, 0f, samples, own);
                        CombatWeaponThreat.CaptureRaw(secondEnemy.member, secondEnemy, 0f, samples, own);
                    }
                    if (tick == 300)
                    {
                        universe.Autopilot.Detach(drone.Vessel.Identity);
                        Check(!universe.Autopilot.IsActive(drone.Vessel.Identity), "cancel releases return navigation");
                        var cleared = (CombatTrajectoryIntent)AccessTools.Field(typeof(BomberAttackPlanner), "returning").GetValue(planner);
                        Check(cleared.flightPath == null, "cancel releases the controller return curve");
                        universe.Autopilot.NavigateToReference(drone.Vessel.Identity, _ => port, () => true,
                            () => arrived = true, reason => throw new Exception(reason),
                            trajectoryPlanner: planner.PlanReturn, trajectoryEnded: planner.ResetReturn);
                    }
                }
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                universe.Autopilot.Tick();
                navigationTime += System.Diagnostics.Stopwatch.GetTimestamp() - started;
                float rate = 0f;
                foreach (var threat in samples)
                {
                    threat.Score(own.pose.position, own.pose.velocity, CombatWeaponThreat.HullHalfExtents(drone.Vessel),
                        own.pose.angle, Vector2.zero, out float damage, out _);
                    rate += damage;
                }
                exposure += rate / 60f;
                if (rate > .01f) exposedTicks++;
                if (tick % 6 == 0)
                {
                    var offset = OrbitSphere.Offset(origin.position, own.pose.position);
                    csv.WriteLine($"{tick},{offset.x:R},{offset.y:R},{own.pose.velocity.magnitude:R},{rate:R}");
                }
            }
            Check(arrived, $"danger return reaches matching reference planned={planned} moving={scenario.moving}");
            Console.WriteLine($"RETURN CPU planned={planned} moving={scenario.moving} ms/tick={navigationTime * 1000d / System.Diagnostics.Stopwatch.Frequency / tick:F4}");
            results.Add((exposure, exposedTicks, tick));
        }
        Console.WriteLine($"RETURN baseline={results[0]} planned={results[1]}");
        Check(results[0].exposure > 0f && results[1].exposure < results[0].exposure,
            "planned return reduces integrated fire exposure versus direct docking");
        Check(results[1].exposedTicks < results[0].exposedTicks, "planned return spends less time in enemy fire coverage");
    }

    static void ConfigureHeavyDroneMotion(ManeuverMotionObject frame, CompEscortDrone drone)
    {
        var xml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_EscortDrone.xml").Root.Element("ThingDef");
        var layout = xml.Element("comps").Elements("li").Single(e => (string)e.Attribute("Class") == "DeltaV.CompProperties_EscortDrone");
        Vector2 Vector(string text)
        {
            var parts = text.Trim('(', ')').Split(',');
            return new Vector2(float.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
                float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
        }
        ((CompProperties_EscortDrone)drone.props).virtualThrusters = layout.Element("virtualThrusters").Elements("li")
            .Select(e => new ShuttleThrusterConfig { position = Vector((string)e.Element("position")), force = Vector((string)e.Element("force")) }).ToList();
        Vector2 size = Vector((string)xml.Element("size"));
        float mass = float.Parse((string)xml.Element("statBases").Element("Mass"), System.Globalization.CultureInfo.InvariantCulture);
        var moments = new ShipPhysics.MassMoments();
        moments.AddBuilding(new CellRect(0, 0, (int)size.x, (int)size.y), size * .5f, mass);
        moments.WriteTo(frame.layout);
        frame.layout.thrusters.Clear();
        frame.layout.thrusters.AddRange(drone.Vessel.CreateVirtualThrusters());
        Check(frame.layout.thrusters.Count == 6 && frame.layout.mass == mass, "drone fixture uses production mass and thruster layout");
    }

    static void CheckHeavyDroneSorties(UniverseManager universe, Faction player, Faction hostile, bool shielded, bool movingCarrier = false)
    {
        bool Within(float distance, float speed) => ShipAutopilot.WithinArrivalTolerance(
            Vector2.right * distance, Vector2.up * speed, 2f, 2f);
        Check(Within(1.99f, 1.99f) && !Within(2f, .1f) && !Within(.1f, 2f)
            && !Within(.01f, 12f), "recovery requires both position and relative speed inside the capture window");
        var patch = new Harmony("DeltaV.Regression.DroneRecoveryScene");
        patch.Patch(AccessTools.Method(typeof(Building), nameof(Building.DeSpawn)),
            prefix: new HarmonyMethod(typeof(Program), nameof(DespawnHangarFixture)));
        patch.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message),
            new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(IgnoreMaterializationMessage)));
        try
        {
            RunHeavyDroneSorties(universe, player, hostile, shielded, false, movingCarrier: movingCarrier);
            if (shielded)
            {
                var fresh = CreateMapWorld();
                RunHeavyDroneSorties(fresh, Faction.OfPlayer, FleetEnemy, true, true);
                fresh = CreateMapWorld();
                RunHeavyDroneSorties(fresh, Faction.OfPlayer, FleetEnemy, true, false, recallOnly: true);
            }
        }
        finally { patch.UnpatchAll(patch.Id); }
    }

    static bool DespawnHangarFixture(Building __instance)
    {
        var drone = __instance.GetComp<CompEscortDrone>();
        if (drone == null) return true;
        var map = __instance.Map;
        RemoveFixtureBuilding(__instance, map, () => drone.PostDeSpawn(map));
        return false;
    }

    static void RunHeavyDroneSorties(UniverseManager universe, Faction player, Faction hostile,
        bool shielded, bool fast, bool recallOnly = false, bool movingCarrier = false, int denseCount = 0,
        bool mirrored = false, bool reverseOrder = false, bool progressOnly = false)
    {
        using var fixture = new EngagementFixturePatch(editTerrain: true);
        Set(hostile, "relations", new List<FactionRelation> { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = hostile, kind = FactionRelationKind.Hostile } });
        var origin = new SpacePose(Vector3.forward, 0);
        var carrier = new MapSpaceObject(165001, TestMap(165001, 15), origin);
        universe.RegisterObject(carrier);
        if (movingCarrier) { carrier.pose.velocity = new Vector2(2f, mirrored ? 1f : -1f); carrier.pose.angularVelocity = mirrored ? -.02f : .02f; }
        var carrierMass = new ShipPhysics.MassReport { mass = 1000f, inertia = 10000f };
        var console = AddTestConsole(carrier.map, player, 165002);
        MoveCombatFixture(console.parent, new IntVec3(7, 0, 7));
        SetEngagementFoundation(carrier.map, new CellRect(5, 5, 5, 5), EngagementFoundation(), console.shipId);
        var hangar = new CompDroneHangar { parent = console.parent, props = new CompProperties_DroneHangar() };
        AddFixtureComponents(console.parent, hangar);
        var enemy = new ManeuverMotionObject(165011, TestMap(165011, denseCount > 0 ? 55 : 31),
            new SpacePose(OrbitSphere.Move(origin.position, new Vector2(denseCount > 0 ? 230 : 100, 0)), 0));
        var enemyConsole = AddTestConsole(enemy.map, hostile, 165012);
        MoveCombatFixture(enemyConsole.parent, enemy.map.Center);
        SetEngagementFoundation(enemy.map, denseCount > 0 ? new CellRect(12, 12, 31, 31) : new CellRect(13, 13, 5, 5), EngagementFoundation(), enemyConsole.shipId);
        enemy.member = enemyConsole.Vessel;
        universe.RegisterObject(enemy);
        var leader = console.Vessel;
        leader.Combat.weaponsArmed = true;
        leader.Combat.fireControlMode = ShipFireControlMode.Automatic;
        var fire = universe.Controls.For(leader).FireControl;
        fire.CommandTarget(CombatTarget.ForShip(enemy.member.Identity));
        fire.Decide(leader, carrier);
        Check(fire.Target.Ship == enemy.member.Identity, "carrier locks hostile before release");
        var shell = TestBuildingDef("heavyRegressionShell");
        shell.comps.Add(new CompProperties_SpaceProjectile { speed = 60f, hasMap = false });
        var defender = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon { projectileDef = shell,
            range = 160, fireArcDeg = 360, topTurret = true, intrinsicAimSkill = 12 } };
        AddFixtureComponents(enemyConsole.parent, defender);
        if (denseCount > 0)
        {
            var outerGun = AddTestBuilding(enemy.map, hostile, 165016, TestBuildingDef("denseOuterGun"),
                new CompSpaceWeapon { props = defender.props });
            MoveCombatFixture(outerGun, enemy.map.Center + new IntVec3(-14, 0, 0));
            ShipStructureChanges.Notify(enemy.map);
        }
        enemy.member.Combat.weaponsArmed = true;
        defender.autoTargets = SpaceObjectTag.Shuttle;
        enemy.member.Combat.fireControlMode = ShipFireControlMode.Automatic;
        var drones = new List<CompEscortDrone>();
        var shieldPatch = new Harmony("DeltaV.Regression.HeavyDroneShield");
        ThingWithComps emitter = null;
        if (shielded)
        {
            shieldPatch.Patch(typeof(CompProjectileInterceptor).TypeInitializer, prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
            shieldPatch.Patch(AccessTools.PropertyGetter(typeof(StunHandler), nameof(StunHandler.Hypnotized)),
                transpiler: new HarmonyMethod(typeof(Program), nameof(TractorDlcFixture)));
            AddStaticFleetShield(enemy.map, hostile, 165015, 31);
            emitter = enemy.map.listerThings.AllThings.OfType<ThingWithComps>().Single(t => t.GetComp<CompSpaceShield>() != null);
            MoveCombatFixture(emitter, enemy.map.Center + IntVec3.North);
            ShipStructureChanges.Notify(enemy.map);
        }
        var secondPort = shielded ? AddTestBuilding(carrier.map, player, 165007, TestBuildingDef("secondHangar"),
            new CompDroneHangar { props = new CompProperties_DroneHangar() }) : (Building)console.parent;
        if (shielded) MoveCombatFixture(secondPort, new IntVec3(6, 0, 7));
        var densePorts = new List<Building> { (Building)console.parent };
        for (int index = 1; index < (denseCount + 2) / 3; index++)
        {
            var port = AddTestBuilding(carrier.map, player, 167000 + index, TestBuildingDef("denseHangar" + index),
                new CompDroneHangar { props = new CompProperties_DroneHangar() });
            MoveCombatFixture(port, new IntVec3(5 + (index - 1) % 5, 0, 5 + (index - 1) / 5));
            densePorts.Add(port);
        }
        for (int index = 0; index < (denseCount > 0 ? denseCount : shielded ? 6 : 1); index++)
        {
            int id = 165021 + index * 11;
            var hull = new ManeuverMotionObject(id, TestMap(id, 7),
                new SpacePose(OrbitSphere.Move(origin.position, new Vector2(0, index * 3)), 0));
            var drone = (CompEscortDrone)AddTestHull(hull.map, player, id + 1,
                new CompEscortDrone { props = new CompProperties_EscortDrone() });
            MoveCombatFixture(drone.parent, hull.map.Center);
            drone.parent.stackCount = 1;
            hull.member = drone.Vessel;
            ConfigureHeavyDroneMotion(hull, drone);
            if (denseCount > 0)
                hull.pose = new SpacePose(OrbitSphere.Move(origin.position, denseCount == 2 ? Vector2.zero :
                    new Vector2(-6f * (index % 3), (mirrored ? -1 : 1) * ((index / 3 - (denseCount - 1) / 6f) * 5f + (index % 3) * 1.6f))), 0);
            var gun = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon { projectileDef = shell,
                range = 24, fireArcDeg = 360, topTurret = true, intrinsicAimSkill = 12 } };
            var mag = new CompSpaceWeaponMagazine { props = new CompProperties_SpaceWeaponMagazine { ammoPerShot = 1 } };
            var bomb = new CompGunSupply { props = new CompProperties_GunSupply { kind = GunSupplyKind.Heads, fuelCapacity = 1 } };
            AddFixtureComponents(drone.parent, gun, mag, bomb);
            bomb.Refuel(1f);
            universe.RegisterObject(hull);
            if (shielded && index == 0)
                hull.pose = new SpacePose(OrbitSphere.Move(enemy.pose.position, new Vector2(-6, 0)), 0);
            else if (fast)
                hull.pose.velocity = new Vector2(18f, ((id + 1) % 2 == 0 ? -1f : 1f) * 8f);
            var port = denseCount > 0 ? densePorts[index / 3] : index < 3 ? (Building)console.parent : secondPort;
            var home = port.GetComp<CompDroneHangar>();
            if (home.Berths.Count == 0)
                home.ApplyBehavior(FleetBehaviorGraphFile.Load("Common/FleetBehaviors/" + CompEscortDrone.BehaviorPath).graph);
            ((List<HangarBerth>)home.Berths).Add(new HangarBerth {
                body = (Building)drone.parent, state = HangarBerthState.Flying });
            universe.FleetDrones.Register(home);
            drone.fleetCommand.activeStateId = home.Policy.Graph.InitialStateId;
            drone.Deploy();
            if (recallOnly) drone.Vessel.Combat.weaponsArmed = false;
            Check(universe.Fleets.Attach(player, leader.Identity, drone.Vessel.Identity).Accepted, "released drone attaches to carrier");
            universe.Controls.For(drone.Vessel);
            universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, leader.Identity, drone.Vessel.Identity);
            drones.Add(drone);
        }
        if (reverseOrder) drones.Reverse();
        foreach (var drone in drones)
            drone.Vessel.FleetCommand.behavior.State("engage").config.hostileResponse = FleetHostileResponse.Ignore;
        universe.FleetPlanner.PlanStrategy(leader, fire.Target);
        foreach (var drone in drones)
        {
            universe.Fleets.BehaviorFor(drone.Vessel.Identity).Decide(drone.Vessel);
            Check(!universe.FleetPlanner.TryGetFireCommand(drone.Vessel.Identity, out _)
                && !universe.Autopilot.IsCombatOrbit(drone.Vessel.Identity),
                "follow-only node does not start an attack when the carrier locks an enemy");
        }
        foreach (var home in drones.Select(d => d.Home).Distinct())
            home.Policy.Graph.State("engage").config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        universe.FleetPlanner.PlanStrategy(leader, fire.Target);
        Check(drones.All(d => universe.FleetPlanner.TryGetFireCommand(d.Vessel.Identity, out var command)
                && command.Target.Ship == enemy.member.Identity),
            "only the active cooperative node receives the carrier target");
        if (denseCount == 2) CheckBomberPairFireSafety(universe, drones, enemy);
        if (progressOnly) { CheckBomberPassProgress(universe, drones[0], enemy); return; }
        if (shielded)
        {
            enemy.pose.velocity = new Vector2(1.5f, 1f);
            enemy.pose.angularVelocity = .035f;
        }
        var released = new HashSet<CompEscortDrone>();
        var recovered = new HashSet<CompEscortDrone>();
        var furthestSide = drones.ToDictionary(d => d, d => 0f);
        var entrySpeed = new Dictionary<CompEscortDrone, float>();
        var minimumAttackSpeed = drones.ToDictionary(d => d, d => float.PositiveInfinity);
        var previousPoses = drones.ToDictionary(d => d, d => universe.FrameForShip(d.Vessel).pose);
        var previousEnemy = enemy.pose;
        bool reloaded = false, counterfire = false;
        int lastShotTick = 0, lastRecoveryTick = 0;
        long totalControlTime = 0;
        var tickTimes = new List<double>();
        using var track = new System.IO.StreamWriter(System.IO.Path.Combine(
            RegressionCaseRunner.DirectoryForCase, $"heavy-track-{shielded}-{fast}-{recallOnly}.csv"));
        track.WriteLine("tick,ship,node,x,y,rounds,vx,vy,pathSeconds,brake");
        for (int i = 0; i < (denseCount > 0 ? 18000 : 9000) && recovered.Count < drones.Count; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            if (movingCarrier) ShipPhysics.Integrate(carrier, carrierMass, Vector2.zero, 0f, 1f / 60f, false, false, false);
            if (recallOnly && i == 300)
            {
                hangar.Recall();
                Check(drones.Take(3).All(d => d.Vessel.FleetCommand.activeStateId == "docked")
                    && drones.Skip(3).All(d => d.Vessel.FleetCommand.activeStateId == "engage"),
                    "one hangar recall reaches only its own three craft");
                var ship = drones[0].Vessel;
                var frame = universe.FrameForShip(ship);
                var behavior = universe.Fleets.BehaviorFor(ship.Identity);
                frame.pose = hangar.PortPose(carrier);
                behavior.Decide(ship);
                FlightValue<Action>(RecoveryFlight(universe.Autopilot, ship.Identity), "onArrived")();
                behavior.SetActive(ship, false);
                behavior.SetActive(ship, true);
                Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
                Check(ship.IsValid && !hangar.GetDirectlyHeldThings().Contains(ship.Anchor),
                    "an arrival queued before cancellation cannot store the hull after the order is reissued");
                universe.FleetDrones.Unregister(hangar);
                var facts = ship.FleetCommand.FactsForCurrentNode();
                facts.dockObjectId = carrier.objectId;
                facts.dockCell = carrier.map.Center;
                Check(universe.HardDocking.ResumeFleetOrder(ship) && universe.HardDocking.IsActive(frame),
                    "the friendly carrier accepts the old ordinary fleet docking operation");
                for (int decision = 0; decision < 3; decision++)
                {
                    facts.dockObjectId = carrier.objectId;
                    behavior.Decide(ship);
                    Check(!universe.HardDocking.IsActive(frame) && facts.dockObjectId == 0 &&
                        !universe.Autopilot.IsActive(ship.Identity) && drones[0].Home == null,
                        "the berthed craft waits instead of resuming or requesting a deck landing");
                }
                // Re-registration can precede the carrier's own space representation.
                universe.FleetDrones.Register(hangar);
                Map carrierMap = carrier.map;
                carrier.map = null;
                try
                {
                    facts.dockObjectId = carrier.objectId;
                    behavior.Decide(ship);
                    Check(drones[0].Home == hangar && universe.FrameForShip(hangar.Carrier) == null
                        && facts.dockObjectId == 0 && !universe.HardDocking.IsActive(frame),
                        "a registered berth waits while its carrier lacks a navigable frame");
                }
                finally { carrier.map = carrierMap; }
                universe.FleetDrones.Remove(hangar);
                facts.dockObjectId = carrier.objectId;
                behavior.Decide(ship);
                Check(universe.HardDocking.IsActive(frame),
                    "the independent drone uses ordinary docking after its berth is released");
                universe.HardDocking.CancelFleetOrder(ship);
                universe.FleetDrones.Register(hangar);
                universe.FleetDrones.Unregister(hangar);
            }
            if (recallOnly && i == 330) universe.FleetDrones.Register(hangar);
            if (recallOnly && i == 360)
            {
                universe.FleetEvents.Publish(FleetEventKind.RecallRequested, leader.Identity);
                Check(drones.All(d => d.Vessel.FleetCommand.activeStateId == "docked"),
                    "carrier recall reaches both hangars without recursive redistribution");
            }
            if (shielded && !counterfire && i >= 240)
            {
                var craft = drones.FirstOrDefault(d => d.parent.Spawned);
                if (craft != null)
                {
                    var counterTarget = CombatTarget.ForShip(craft.Vessel.Identity);
                    if (counterTarget.TryResolve(universe, out var resolved))
                        counterfire = universe.Weapons.ApplyControl(defender, enemy,
                            new WeaponControlCommand(counterTarget, resolved, false, WeaponControlSource.Automatic));
                }
            }
            if (shielded) ShipPhysics.Integrate(enemy, enemy.layout, Vector2.zero, 0f, 1f / 60f, false, false, false);
            if (denseCount > 0)
            {
                float t = i / 60f;
                Vector2 desired = new Vector2(6f * Mathf.Sin(t * .16f), (mirrored ? -1 : 1) * 4f * Mathf.Sin(t * .23f));
                Vector2 acceleration = Vector2.ClampMagnitude((desired - enemy.pose.velocity) * .8f, 2f);
                ShipPhysics.Integrate(enemy, enemy.layout,
                    SpaceTransform.RotateInverse(acceleration * enemy.layout.mass, enemy.pose.angle),
                    ((mirrored ? -1 : 1) * Mathf.Sin(t * .2f) * .15f - enemy.pose.angularVelocity) * enemy.layout.inertia,
                    1f / 60f, false, false, false);
            }
            long controlStart = System.Diagnostics.Stopwatch.GetTimestamp();
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(enemy.member.Identity));
            foreach (var drone in drones)
            {
                if (!drone.parent.Spawned)
                {
                    if (recovered.Add(drone)) lastRecoveryTick = i;
                    continue;
                }
                var ship = drone.Vessel;
                var behavior = universe.Fleets.BehaviorFor(ship.Identity);
                behavior.Decide(ship);
                var frame = universe.FrameForShip(ship);
                var targetPose = ShipRegistry.ShipPose(enemy.member);
                var offset = OrbitSphere.Offset(targetPose.position, frame.pose.position);
                if ((!shielded || denseCount > 0) && !recallOnly && offset.magnitude < 44f && drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount > 0)
                {
                    float speed = (SpaceTransform.TransportVelocity(frame.pose, targetPose.position) - targetPose.velocity).magnitude;
                    if (!entrySpeed.ContainsKey(drone)) entrySpeed[drone] = speed;
                    minimumAttackSpeed[drone] = Mathf.Min(minimumAttackSpeed[drone], speed);
                }
                var near = OrbitSphere.Offset(targetPose.position, ShipRegistry.ShipPose(leader).position).normalized;
                float normal = Vector2.Dot(offset, near);
                float lateral = Vector2.Dot(offset, new Vector2(-near.y, near.x));
                furthestSide[drone] = Mathf.Max(furthestSide[drone], Mathf.Abs(lateral));
                var ownMotion = new SpaceCollision.HullMotion(SpaceCollision.TargetView.Of(frame), previousPoses[drone], frame.pose);
                var enemyMotion = new SpaceCollision.HullMotion(SpaceCollision.TargetView.Of(enemy), previousEnemy, enemy.pose);
                ownMotion.RefreshSurface(); enemyMotion.RefreshSurface();
                if (SpaceCollision.TryHullPair(ownMotion, enemyMotion, 0f, (_, _) => true, out _))
                    throw new Exception($"actual hull crossed enemy: {ship.Identity} tick={i} distance={offset.magnitude}");
                previousPoses[drone] = frame.pose;
                if (i % 30 == 0)
                {
                    var planner = universe.Controls.ForFleetCommand(ship).AutoManeuver.PlannerFor(ship);
                    string field = ship.FleetCommand.activeStateId == "engage" ? "attack" : "returning";
                    var reference = planner is BomberAttackPlanner
                        ? (CombatTrajectoryIntent)AccessTools.Field(typeof(BomberAttackPlanner), field).GetValue(planner)
                        : default;
                    track.WriteLine($"{i},{ship.Identity.key},{ship.FleetCommand.activeStateId},{normal},{lateral},{drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount},{frame.pose.velocity.x:R},{frame.pose.velocity.y:R},{reference.flightPath?.duration:R},{reference.holdCurrent}");
                }
                if (!reloaded && i == 150)
                {
                    var path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "heavy-policy.xml");
                    string state = ship.FleetCommand.activeStateId;
                    behavior.SetActive(ship, false);
                    try
                    {
                        Scribe.saver.InitSaving(path, "policy");
                        ship.FleetCommand.ExposeData();
                        Scribe.saver.FinalizeSaving();
                        Scribe.loader.InitLoading(path);
                        ship.FleetCommand.ExposeData();
                        Scribe.loader.FinalizeLoading();
                    }
                    finally { Scribe.ForceStop(); }
                    Check(ship.FleetCommand.activeStateId == state, "in-flight policy retains its active node through Scribe");
                    behavior.SetActive(ship, true);
                    var resumedControl = universe.Controls.ForFleetCommand(ship);
                    Check(resumedControl != null, "loaded policy still resolves its controller");
                    resumedControl.AutoManeuver.Clear(ship);
                    behavior.Decide(ship);
                    reloaded = true;
                }
                var control = universe.Controls.ForFleetCommand(ship);
                if (control == null) throw new Exception($"missing controller after reload: valid={ship.IsValid} task={ship.Control.task} state={ship.FleetCommand.activeStateId}");
                bool interception = false;
                control.TickCombat(ref interception, false);
                if (drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount == 0)
                    if (released.Add(drone)) lastShotTick = i;
            }
            universe.Autopilot.Tick();
            previousEnemy = enemy.pose;
            long elapsedControl = System.Diagnostics.Stopwatch.GetTimestamp() - controlStart;
            totalControlTime += elapsedControl;
            if (denseCount > 0 && i > 120 && i <= 1800) tickTimes.Add(elapsedControl * 1000d / System.Diagnostics.Stopwatch.Frequency);
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        }
        if (denseCount > 0)
        {
            tickTimes.Sort();
            Console.WriteLine($"DENSE count={denseCount} fired={released.Count} recovered={recovered.Count} lastShotTick={lastShotTick} lastRecoveryTick={lastRecoveryTick} cpuMs={totalControlTime * 1000d / System.Diagnostics.Stopwatch.Frequency:F2} mean={tickTimes.Average():F3} p95={tickTimes[(int)(tickTimes.Count * .95)]:F3}");
            foreach (var drone in drones)
                Console.WriteLine($"SPEED ship={drone.Vessel.Identity} entry={entrySpeed.GetValueOrDefault(drone):F3} min={minimumAttackSpeed[drone]:F3}");
            Check(released.Count == denseCount && lastShotTick <= 10800, "dense fleet releases all bombs within 180 seconds");
        }
        Check(reloaded && released.Count == (recallOnly ? 0 : drones.Count) && recovered.Count == drones.Count,
            $"full sorties: fired={released.Count} recovered={recovered.Count} count={drones.Count}");
        Check(drones.All(d => d.Home.Berths.Any(b => b.body == d.parent && b.state == HangarBerthState.Servicing)),
            "every original hull returns to its own berth");
        Check(drones.All(d => d.Home.GetDirectlyHeldThings().Contains(d.parent)),
            "recovery physically stores every hull");
        if (!shielded && !recallOnly)
            foreach (var drone in drones)
            {
                Check(entrySpeed.TryGetValue(drone, out float entry) && entry > 1f
                    && minimumAttackSpeed[drone] >= (denseCount > 0 ? Mathf.Max(5f, entry * .7f) : entry * .7f),
                    $"attack pass retains speed entry={entry:F3} min={minimumAttackSpeed[drone]:F3}");
            }
        Check(drones.All(d => d.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount == (recallOnly ? 1 : 0)),
            "recovered ammunition matches actual fire or loaded recall");
        if (shielded) Check(counterfire, "enemy can still engage the represented drones");
        Check(drones.Where(d => !shielded || d != drones[0]).All(d => furthestSide[d] > 3f),
            "actual flight develops a lateral approach");
        if (shielded) { shieldPatch.UnpatchAll(shieldPatch.Id); return; }
        if (denseCount > 0) return;
        foreach (int degrees in new[] { -6, 6, -15, 15 })
        {
            var world = CreateMapWorld();
            CheckRailBearing(world, Faction.OfPlayer, FleetEnemy, degrees);
        }
    }
    static void CheckRailBearing(UniverseManager universe, Faction player, Faction hostile, int degrees)
    {
        string game = Environment.GetCommandLineArgs()[2];
        var prefab = new MothershipEngagementFixture(universe, player, hostile, game);
        var pair = prefab.Build(0);
        var own = pair.Own;
        var rail = own.member.Weapons.Single(w => w.parent.def.defName == "DeltaV_Weapon_RailgunLoader");
        foreach (var other in own.member.Weapons.Where(w => w != rail).ToList())
            RemoveFixtureComponent((Building)other.parent, other);
        ShipStructureChanges.Notify(own.map);
        Check(own.member.Weapons.Single() == rail, "foundation ship has only its railgun");
        // Place the only nearby hostile on a known bearing from the real accelerator muzzle.
        pair.Enemy.pose = new SpacePose(-own.pose.position, 0);
        var info = SpaceWeaponService.AimInfo(rail, own);
        var view = SpaceCollision.TargetView.Of(own);
        float axis = ShipOrientation.AngleFromRot4(rail.parent.Rotation);
        var dir = view.DirectionToUniverse(view.FromUniverse(info.Muzzle),
            SpaceTransform.Rotate(Vector2.right, axis + degrees * Mathf.Deg2Rad));
        var enemy = new ManeuverMotionObject(159680, TestMap(159680, 15),
            new SpacePose(OrbitSphere.Move(info.Muzzle, dir * 120f), 0));
        var console = AddTestConsole(enemy.map, hostile, 159681);
        MoveCombatFixture(console.parent, new IntVec3(7, 0, 7));
        console.parent.def.useHitPoints = true;
        SetStaticFixtureHealth(console.parent, 150);
        SetEngagementFoundation(enemy.map, new CellRect(6, 6, 3, 3), EngagementFoundation(), console.shipId);
        enemy.member = console.Vessel;
        universe.RegisterObject(enemy);
        var controller = universe.Controls.For(own.member);
        own.member.Combat.fireControlMode = ShipFireControlMode.Automatic;
        var target = CombatTarget.ForShip(enemy.member.Identity);
        controller.FireControl.CommandTarget(target);
        controller.FireControl.Decide(own.member, own);
        Check(controller.FireControl.Target == target, "railgun acquires the stationary target");
        controller.AutoManeuver.Decide(own.member, own, target, false, false);
        float initial = own.pose.angle;
        bool interception = false;
        for (int i = 0; i < 1800; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            if (i >= 60) universe.Autopilot.Tick();
            controller.TickCombat(ref interception, false);
            var shot = universe.objects.SingleOrDefault(o => o.IsTransient);
            if (shot == null) continue;
            Check(i >= 60 && Mathf.Abs(SpaceTransform.WrapAngle(own.pose.angle - initial)) * Mathf.Rad2Deg > 1,
                $"railgun {degrees} deg fires after hull turn at tick {i}");
            var live = SpaceWeaponService.AimInfo(rail, own);
            view = SpaceCollision.TargetView.Of(own);
            var direction = view.DirectionToUniverse(view.FromUniverse(live.Muzzle), SpaceTransform.Rotate(Vector2.right, axis));
            var relative = shot.pose.velocity - SpaceTransform.VelocityAtUniversePoint(own.pose, live.Muzzle);
            Check(OrbitSphere.ArcCells(shot.pose.position, live.Muzzle) < .002f && Vector2.Angle(direction, relative) < .5f,
                $"railgun slug leaves fixed accelerator axis (muzzle error {OrbitSphere.ArcCells(shot.pose.position, live.Muzzle):F3}, angle {Vector2.Angle(direction, relative):F2})");
            return;
        }
        Check(false, $"railgun {degrees} deg failed to fire after release: readiness={SpaceWeaponService.CheckReadiness(rail,out _)} " +
            $"armed={rail.Armed} group={rail.GroupActive} mag={rail.MagazineAvailable(rail.SelectMagazine())} " +
            $"turn={(own.pose.angle-initial)*Mathf.Rad2Deg:F2} wants={controller.WantsVolley} " +
            $"orbit={universe.Autopilot.IsCombatOrbit(own.member.Identity)} fixed={controller.AutoManeuver.FixedAimWeapon == rail}");
    }

    static void CheckDroneHangarWorkshop(Faction player)
    {
        var patch = new Harmony("DeltaV.Regression.WorkshopPresetDirectory");
        var load = AccessTools.Method(typeof(FleetBehaviorGraphFile), nameof(FleetBehaviorGraphFile.LoadRelative));
        patch.Patch(load, prefix: new HarmonyMethod(typeof(Program), nameof(LoadOfflinePreset)));
        patch.Patch(AccessTools.PropertyGetter(typeof(MapInfo), nameof(MapInfo.Tile)),
            prefix: new HarmonyMethod(typeof(Program), nameof(SalvageFixtureTile)));
        try { RunDroneHangarWorkshop(player); }
        finally { patch.UnpatchAll(patch.Id); }
    }

    static void RunDroneHangarWorkshop(Faction player)
    {
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        var hull = AddTestHull(TestMap(159501), player, 159502).parent;
        ThingDef Stock(string name)
        {
            var def = (ThingDef)Raw(typeof(ThingDef));
            def.defName = name;
            def.category = ThingCategory.Item;
            def.virtualDefs = new List<ThingDef>();
            def.shortHash = ++testDefHash;
            return def;
        }
        ThingDefOf.Steel ??= Stock("Steel");
        CompRefuelable Tank(CompRefuelable tank, CompProperties_Refuelable props, ThingDef material, int capacity)
        {
            props.fuelFilter = new ThingFilter();
            props.fuelFilter.SetAllow(material, true);
            props.fuelCapacity = props.initialConfigurableTargetFuelLevel = capacity;
            tank.parent = hull;
            tank.Initialize(props);
            return tank;
        }
        var steel = Tank(new CompRefuelable(), new CompProperties_Refuelable(), ThingDefOf.Steel, 480);
        var shells = Tank(new CompGunSupply(), new CompProperties_GunSupply {kind = GunSupplyKind.Heads}, Stock("HeavyShell"), 6);
        var hangar = new CompDroneHangar {parent = hull, props = new CompProperties_DroneHangar { behaviorPath = "Basic/Parked.xml" }};
        AddFixtureComponents(hull, steel, shells, hangar);
        var def = TestBuildingDef("DeltaV_EscortDrone");
        var xml = XDocument.Load("1.6/Defs/SpaceCombat/DeltaV_EscortDrone.xml").Root.Element("ThingDef");
        def.costList = new List<ThingDefCountClass> { new(ThingDefOf.Steel, (int)xml.Element("costList").Element("Steel")) };
        def.size = IntVec2.FromString((string)xml.Element("size"));
        def.thingClass = typeof(Building);
        def.comps.Add(new CompProperties_EscortDrone());
        def.comps.Add(new CompProperties_GunSupply {kind = GunSupplyKind.Heads, fuelCapacity = 1, initialFuelPercent = 0,
            fuelFilter = shells.Props.fuelFilter});
        def.comps.Add(new CompProperties_SpaceWeaponMagazine { ammoPerShot = 1 });
        DefDatabase<ThingDef>.Add(def);
        hangar.BindCompartments();
        Check(hangar.Berths.Count == 3 && hangar.Berths.All(b => b.state == HangarBerthState.Empty), "three empty berths");
        var preset = hangar.Policy.Graph.Clone();
        preset.State("parked").label = "custom berth order";
        hangar.ApplyBehavior(preset);
        var direct = ThingMaker.MakeThing(def).TryGetComp<CompEscortDrone>();
        Check(direct.Home == null && direct.fleetCommand.activeStateId == "docked", "direct construction keeps its default");
        steel.Refuel(480); shells.Refuel(6);
        for (int i = 0; i < 899; i++) hangar.AdvanceWorkshop(true);
        for (int i = 0; i < 300; i++) hangar.AdvanceWorkshop(false);
        Check(steel.Fuel == 480 && shells.Fuel == 6, "unpowered workshop preserves materials");
        for (int i = 0; i < 1802; i++) hangar.AdvanceWorkshop(true);
        Check(hangar.Berths.All(b => b.state == HangarBerthState.Ready && b.Rounds == 1) && shells.Fuel == 3
            && steel.Fuel == 0 && hangar.GetDirectlyHeldThings().Count == 3, "three real loaded hulls manufactured and held");
        var returning = hangar.Berths[0];
        var body = returning.body;
        var policy = body.GetComp<CompEscortDrone>().Vessel.FleetCommand;
        Check(policy.activeStateId == "parked", "fabrication applies the hangar preset");
        Check(policy.behavior.State("parked").label == "custom berth order" &&
            hangar.Berths.All(b => b.body.GetComp<CompEscortDrone>().Home == hangar), "empty hangar edits reach later hulls");
        hangar.ApplyBehavior(direct.fleetCommand.behavior.Clone());
        policy.activeStateId = "engage";
        Set(typeof(Thing), body, "hitPointsInt", 422);
        body.GetComp<CompGunSupply>().ConsumeFuel(1);
        returning.state = HangarBerthState.Servicing;
        returning.remainingTicks = hangar.Settings.serviceTicks;
        for (int i = 0; i < 180; i++) hangar.AdvanceWorkshop(true);
        Check(returning.body == body && body.HitPoints == 422 && returning.Rounds == 1 && shells.Fuel == 2,
            "service loads one shell and preserves the damaged hull");
        var sibling = hangar.Berths[1].body.GetComp<CompEscortDrone>().fleetCommand;
        Check(policy.behavior == hangar.Policy.Graph && sibling.behavior == policy.behavior &&
            policy.activeStateId == "engage" && sibling.activeStateId == "docked",
            "servicing preserves the shared graph and independent node cursors");
        AddFixtureComponents(body, new CompSpaceWeapon { props = new CompProperties_SpaceWeapon() });
        body.GetComp<CompEscortDrone>().Deploy();
        Check(policy.activeStateId == "engage" && policy.Policy == hangar.Policy,
            "deploying the serviced hull preserves its cursor and hangar binding");
        returning.state = HangarBerthState.Servicing;
        hangar.AdvanceWorkshop(true);
        Check(shells.Fuel == 2 && returning.Rounds == 1, "recall with the bomb aboard costs no additional shell");
        CheckHangarPolicySave(player, hull.Map, def);
        CheckHangarDestruction(player, hull.Map, def);
        WithSalvageFixture(FixtureUniverse, (patch, hit, part, material, target, source) =>
        {
            patch.Patch(AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing)),
                postfix: new HarmonyMethod(typeof(Program), nameof(AssignWreckageId)));
            CheckDroneLeavings(FixtureUniverse, hangar, def, Stock("ChunkSlagSteel"));
        });
    }

    static void AssignWreckageId(Thing __result) => __result.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();

    sealed class HangarPolicySave : IExposable
    {
        internal CompDroneHangar home;
        internal CompEscortDrone drone;
        public void ExposeData()
        {
            Scribe.EnterNode("hangar");
            try { home.PostExposeData(); }
            finally { Scribe.ExitNode(); }
            Scribe.EnterNode("sortie");
            try { drone.PostExposeData(); }
            finally { Scribe.ExitNode(); }
        }
    }

    static void CheckHangarPolicySave(Faction player, Map map, ThingDef droneDef)
    {
        HangarPolicySave Fixture(int id)
        {
            var pair = new HangarPolicySave { home = new CompDroneHangar { props = new CompProperties_DroneHangar() },
                drone = new CompEscortDrone { props = new CompProperties_EscortDrone() } };
            AddTestBuilding(map, player, id, TestBuildingDef("PolicyHangar"), pair.home);
            AddTestBuilding(map, player, id + 1, droneDef, pair.drone);
            ((List<HangarBerth>)pair.home.Berths).Add(new HangarBerth { state = HangarBerthState.Flying,
                body = (Building)pair.drone.parent });
            return pair;
        }
        var saved = Fixture(159680);
        FixtureUniverse.FleetDrones.Register(saved.home);
        saved.home.Policy.Graph.State("engage").label = "custom sortie";
        saved.drone.fleetCommand.activeStateId = "engage";
        saved.drone.fleetCommand.FactsForCurrentNode().hasHoldPose = true;
        var loaded = Fixture(159690);
        loaded.home.parent.thingIDNumber = saved.home.parent.thingIDNumber;
        loaded.home.parent.def = saved.home.parent.def;
        loaded.drone.parent.thingIDNumber = saved.drone.parent.thingIDNumber;
        var path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "hangar-and-sortie.xml");
        try
        {
            Scribe.saver.InitSaving(path, "pair"); saved.ExposeData(); Scribe.saver.FinalizeSaving();
            Check(!XDocument.Load(path).Descendants("homeHangar").Any(), "the berth is the only saved home reference");
            Scribe.loader.InitLoading(path);
            Scribe.loader.curParent = loaded;
            loaded.ExposeData();
            var directory = (LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                .GetValue(Scribe.loader.crossRefs);
            directory.RegisterLoaded(loaded.home.parent);
            directory.RegisterLoaded(loaded.drone.parent);
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(loaded);
            Scribe.loader.initer.RegisterForPostLoadInit(loaded);
            Scribe.loader.FinalizeLoading();
        }
        finally { Scribe.ForceStop(); }
        FixtureUniverse.FleetDrones.Register(loaded.home);
        FixtureUniverse.FleetDrones.Unregister(loaded.home);
        Check(loaded.drone.Home == null && FixtureUniverse.FleetDrones.HasBerth((Building)loaded.drone.parent),
            "an unavailable hangar retains the berth without providing a navigation target");
        FixtureUniverse.FleetDrones.Register(loaded.home);
        FixtureUniverse.FleetDrones.Register(loaded.home);
        var command = loaded.drone.fleetCommand;
        Check(loaded.drone.Home == loaded.home && loaded.home.Berths.Single().body == loaded.drone.parent &&
            command.Policy == loaded.home.Policy && command.Policy != saved.home.Policy &&
            command.activeStateId == "engage" && command.nodeFacts?.hasHoldPose == true
            && command.behavior.State("engage").label == "custom sortie",
            "Scribe restores the hangar's own graph, sortie binding and saved cursor on fresh components");
        loaded.home.ApplyBehavior(loaded.home.Policy.Graph.Clone());
        Check(command.activeStateId == "docked", "restored sortie receives the next policy change");
    }

    sealed class WreckedDrone : Building
    {
        public override void Kill(DamageInfo? info = null, Hediff culprit = null)
        {
            Map flight = Map;
            Set(typeof(Thing), this, "mapIndexOrState", (sbyte)-2);
            GenLeaving.DoLeavingsFor(this, flight, DestroyMode.KillFinalize);
        }
    }

    static void CheckDroneLeavings(UniverseManager universe, CompDroneHangar home, ThingDef def, ThingDef slag)
    {
        var steel = ThingDefOf.Steel;
        var defs = System.IO.Path.Combine(Environment.GetCommandLineArgs()[2], "Data/Core/Defs");
        var coreBase = XDocument.Load(defs + "/ThingDefs_Buildings/Buildings_Base.xml").Root.Elements("ThingDef")
            .Single(e => (string)e.Attribute("Name") == "BuildingBase");
        def.leaveResourcesWhenKilled = (bool)coreBase.Element("leaveResourcesWhenKilled");
        var slagXml = XDocument.Load(defs + "/ThingDefs_Misc/Various_Stone.xml").Root.Elements("ThingDef")
            .Single(e => (string)e.Element("defName") == slag.defName);
        int smeltYield = (int)slagXml.Element("smeltProducts").Element("Steel");
        steel.slagDef = slag;
        slag.smeltProducts = new List<ThingDefCountClass> { new(steel, smeltYield) };
        slag.stackLimit = 1;
        steel.stackLimit = 75;
        var frames = new List<SpaceObject>();
        var bodies = new List<WreckedDrone>();
        for (int i = 0; i < 3; i++)
        {
            var map = TestMap(159950 + i, 9);
            map.areaManager = new AreaManager(map);
            var area = new Area_Home { areaManager = map.areaManager };
            Set(typeof(Area), area, "innerGrid", new BoolGrid(map));
            map.areaManager.AllAreas.Add(area);
            var pose = new SpacePose(OrbitSphere.Move(Vector3.forward, new Vector2(60 * i, 0)), 0);
            var frame = new MapSpaceObject(map.uniqueID, map, pose);
            universe.objects.Add(frame);
            frames.Add(frame);
            var body = new WreckedDrone { def = def, thingIDNumber = 159960 + i };
            Set(typeof(Thing), body, "positionInt", map.Center);
            Set(typeof(Thing), body, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
            bodies.Add(body);
        }
        // One normal combat kill, then two sorties lost with the same hangar.
        using (var scope = CombatLeavingsScope.Enter(bodies[0].Map))
        {
            Check(scope != null, "normal drone kill uses the flight map for salvage");
            bodies[0].Kill();
        }
        var emptyHangar = new CompDroneHangar { parent = home.parent };
        foreach (var body in bodies.Skip(1))
            ((List<HangarBerth>)emptyHangar.Berths).Add(new HangarBerth { state = HangarBerthState.Flying, body = body });
        emptyHangar.PostDestroy(DestroyMode.Vanish, home.parent.Map);
        emptyHangar.PostDestroy(DestroyMode.Vanish, home.parent.Map);
        Call(universe, "RunFrameActions");
        var cargo = universe.Scatter.Candidates.ToList();
        var yields = frames.Select(frame => cargo.Where(c => OrbitSphere.ArcCells(c.pose.position, frame.pose.position) < 4)
            .Select(c => c.Payload.Entity).ToList()).ToList();
        Check(yields.Sum(items => items.Count) == cargo.Count, "all wreckage is at the three flight locations");
        foreach (var items in yields)
        {
            int chunks = items.Where(t => t.def == slag).Sum(t => t.stackCount);
            int raw = items.Where(t => t.def == steel).Sum(t => t.stackCount);
            Check(chunks > 0 && raw + chunks * smeltYield == 40
                && items.All(t => t.def == steel || t.def == slag),
                $"each drone leaves its native steel and slag once (steel={raw}, chunks={chunks}, smelt={smeltYield}, total objects={cargo.Count})");
            Check(chunks == yields[0].Where(t => t.def == slag).Sum(t => t.stackCount),
                "hangar loss matches normal combat slag and steel quantities");
        }
    }

    // Replace Unity scene deregistration while retaining the native Destroy and comp dispatch.
    sealed class HangarSceneBuilding : Building
    {
        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            Map map = Map;
            RemoveFixtureBuilding(this, map, () => GetComp<CompDroneHangar>().PostDeSpawn(map, mode));
        }
    }

    static void CheckHangarDestruction(Faction player, Map carrier, ThingDef droneDef)
    {
        int id = 159800;
        CompDroneHangar Hangar()
        {
            var hangar = new CompDroneHangar { props = new CompProperties_DroneHangar() };
            var def = TestBuildingDef("Hangar" + ++id);
            def.destroyable = true;
            AddTestBuilding(carrier, player, id, def, hangar, new HangarSceneBuilding());
            return hangar;
        }
        CollisionEntity Sortie(CompDroneHangar home, string state)
        {
            var drone = new CompEscortDrone { props = new CompProperties_EscortDrone() };
            var body = new CollisionEntity();
            var map = TestMap(++id);
            FixtureUniverse.objects.Add(new MapSpaceObject(id, map, new SpacePose(Vector3.forward, 0)));
            AddTestBuilding(map, player, ++id, droneDef, drone, body);
            AddFixtureComponents(body, new CompSpaceWeapon { props = new CompProperties_SpaceWeapon() });
            ((List<HangarBerth>)home.Berths).Add(new HangarBerth { state = HangarBerthState.Flying, body = body });
            FixtureUniverse.FleetDrones.Register(home);
            drone.Deploy();
            drone.Vessel.FleetCommand.activeStateId = state;
            return body;
        }
        foreach (var mode in new[] { DestroyMode.KillFinalize, DestroyMode.KillFinalizeLeavingsOnly,
                                     DestroyMode.Deconstruct, DestroyMode.Vanish })
        {
            var home = Hangar();
            var attacking = Sortie(home, "engage");
            var returning = Sortie(home, "docked");
            var lost = Sortie(home, "engage");
            var other = Sortie(Hangar(), "engage");
            var draft = home.Policy.Graph.Clone();
            home.ApplyBehavior(draft);
            Check(attacking.GetComp<CompEscortDrone>().fleetCommand.behavior == draft &&
                attacking.GetComp<CompEscortDrone>().fleetCommand.activeStateId == "docked" &&
                other.GetComp<CompEscortDrone>().fleetCommand.activeStateId == "engage",
                "applying a hangar draft resets only its sorties");
            lost.Kill();
            home.parent.DeSpawn();
            Check(!attacking.Destroyed && !returning.Destroyed, "moving a hangar preserves its sorties");
            PlaceFixtureBuilding((Building)home.parent, carrier, notify: false);
            if (mode == DestroyMode.Vanish)
            {
                foreach (Map map in Find.Maps)
                {
                    map.lordManager ??= new Verse.AI.Group.LordManager(map);
                    map.listerBuildings ??= new ListerBuildings();
                    map.reservationManager ??= new Verse.AI.ReservationManager(map);
                    map.physicalInteractionReservationManager ??= new PhysicalInteractionReservationManager();
                    map.attackTargetReservationManager ??= new Verse.AI.AttackTargetReservationManager(map);
                }
                Current.Game.playSettings ??= new PlaySettings();
                home.parent.Destroy();
                Check(home.parent.Destroyed, "developer Destroy removed the hangar");
            }
            else home.PostDestroy(mode, carrier);
            bool sortiesLost = mode != DestroyMode.Deconstruct;
            Check(attacking.Destroyed == sortiesLost && returning.Destroyed == sortiesLost && !other.Destroyed
                && lost.destroys == 1, "hangar destruction affects only its surviving sorties: " + mode);
        }
    }
}
