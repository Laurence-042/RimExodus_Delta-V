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
    static void CheckHeavyDroneSorties(UniverseManager universe, Faction player, Faction hostile, bool shielded)
    {
        var patch = new Harmony("DeltaV.Regression.DroneRecoveryScene");
        patch.Patch(AccessTools.Method(typeof(Building), nameof(Building.DeSpawn)),
            prefix: new HarmonyMethod(typeof(Program), nameof(DespawnHangarFixture)));
        try
        {
            RunHeavyDroneSorties(universe, player, hostile, shielded, false);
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
        bool shielded, bool fast, bool recallOnly = false)
    {
        using var fixture = new EngagementFixturePatch(editTerrain: true);
        Set(hostile, "relations", new List<FactionRelation> { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = hostile, kind = FactionRelationKind.Hostile } });
        var origin = new SpacePose(Vector3.forward, 0);
        var carrier = new MapSpaceObject(165001, TestMap(165001, 15), origin);
        universe.RegisterObject(carrier);
        var console = AddTestConsole(carrier.map, player, 165002);
        MoveCombatFixture(console.parent, new IntVec3(7, 0, 7));
        SetEngagementFoundation(carrier.map, new CellRect(5, 5, 5, 5), EngagementFoundation(), console.shipId);
        var hangar = new CompDroneHangar { parent = console.parent, props = new CompProperties_DroneHangar() };
        AddFixtureComponents(console.parent, hangar);
        var enemy = new ManeuverMotionObject(165011, TestMap(165011, 31),
            new SpacePose(OrbitSphere.Move(origin.position, new Vector2(100, 0)), 0));
        var enemyConsole = AddTestConsole(enemy.map, hostile, 165012);
        MoveCombatFixture(enemyConsole.parent, enemy.map.Center);
        SetEngagementFoundation(enemy.map, new CellRect(13, 13, 5, 5), EngagementFoundation(), enemyConsole.shipId);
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
        enemy.member.Combat.weaponsArmed = true;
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
        for (int index = 0; index < (shielded ? 6 : 1); index++)
        {
            int id = 165021 + index * 11;
            var hull = new ManeuverMotionObject(id, TestMap(id, 7),
                new SpacePose(OrbitSphere.Move(origin.position, new Vector2(0, index * 3)), 0));
            var drone = (CompEscortDrone)AddTestHull(hull.map, player, id + 1,
                new CompEscortDrone { props = new CompProperties_EscortDrone() });
            MoveCombatFixture(drone.parent, hull.map.Center);
            drone.parent.stackCount = 1;
            hull.member = drone.Vessel;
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
            var behavior = FleetBehaviorGraphFile.Load("Common/FleetBehaviors/" + CompEscortDrone.BehaviorPath).graph;
            drone.Vessel.FleetCommand.behavior = behavior;
            drone.Vessel.FleetCommand.activeStateId = behavior.InitialStateId;
            drone.Deploy(index < 3 ? (Building)console.parent : secondPort);
            if (recallOnly) drone.Vessel.Combat.weaponsArmed = false;
            ((List<HangarBerth>)drone.Home.Berths).Add(new HangarBerth {
                body = (Building)drone.parent, state = HangarBerthState.Flying });
            Check(universe.Fleets.Attach(player, leader.Identity, drone.Vessel.Identity).Accepted, "released drone attaches to carrier");
            universe.Controls.For(drone.Vessel);
            universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, leader.Identity, drone.Vessel.Identity);
            drones.Add(drone);
        }
        foreach (var drone in drones)
            drone.Vessel.FleetCommand.behavior.State("engage").config.hostileResponse = FleetHostileResponse.Ignore;
        universe.FleetPlanner.PlanStrategy(leader, fire.Target);
        foreach (var drone in drones)
        {
            universe.Fleets.BehaviorFor(drone.Vessel.Identity).Decide(drone.Vessel);
            Check(!universe.FleetPlanner.TryGetFireCommand(drone.Vessel.Identity, out _)
                && !universe.Autopilot.IsCombatOrbit(drone.Vessel.Identity),
                "follow-only node does not start an attack when the carrier locks an enemy");
            drone.Vessel.FleetCommand.behavior.State("engage").config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        }
        universe.FleetPlanner.PlanStrategy(leader, fire.Target);
        Check(drones.All(d => universe.FleetPlanner.TryGetFireCommand(d.Vessel.Identity, out var command)
                && command.Target.Ship == enemy.member.Identity),
            "only the active cooperative node receives the carrier target");
        if (shielded)
        {
            enemy.pose.velocity = new Vector2(1.5f, 1f);
            enemy.pose.angularVelocity = .035f;
        }
        var released = new HashSet<CompEscortDrone>();
        var recovered = new HashSet<CompEscortDrone>();
        var furthestSide = drones.ToDictionary(d => d, d => 0f);
        bool reloaded = false, counterfire = false;
        using var track = new System.IO.StreamWriter(System.IO.Path.Combine(
            RegressionCaseRunner.DirectoryForCase, $"heavy-track-{shielded}-{fast}-{recallOnly}.csv"));
        track.WriteLine("tick,ship,node,x,y,rounds");
        for (int i = 0; i < 9000 && recovered.Count < drones.Count; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            if (recallOnly && i == 300)
            {
                hangar.Recall();
                Check(drones.Take(3).All(d => d.Vessel.FleetCommand.activeStateId == "docked")
                    && drones.Skip(3).All(d => d.Vessel.FleetCommand.activeStateId == "engage"),
                    "one hangar recall reaches only its own three craft");
            }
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
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(enemy.member.Identity));
            foreach (var drone in drones)
            {
                if (!drone.parent.Spawned)
                {
                    recovered.Add(drone);
                    continue;
                }
                var ship = drone.Vessel;
                var behavior = universe.Fleets.BehaviorFor(ship.Identity);
                behavior.Decide(ship);
                var frame = universe.FrameForShip(ship);
                var targetPose = ShipRegistry.ShipPose(enemy.member);
                var offset = OrbitSphere.Offset(targetPose.position, frame.pose.position);
                var near = OrbitSphere.Offset(targetPose.position, ShipRegistry.ShipPose(leader).position).normalized;
                float normal = Vector2.Dot(offset, near);
                float lateral = Vector2.Dot(offset, new Vector2(-near.y, near.x));
                furthestSide[drone] = Mathf.Max(furthestSide[drone], Mathf.Abs(lateral));
                if (normal <= 0f) throw new Exception($"actual hull crossed enemy: {ship.Identity} tick={i} normal={normal}");
                if (i % 30 == 0) track.WriteLine($"{i},{ship.Identity.key},{ship.FleetCommand.activeStateId},{normal},{lateral},{drone.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount}");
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
                    released.Add(drone);
            }
            universe.Autopilot.Tick();
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        }
        Check(reloaded && released.Count == (recallOnly ? 0 : drones.Count) && recovered.Count == drones.Count,
            $"full sorties: fired={released.Count} recovered={recovered.Count} count={drones.Count}");
        Check(drones.All(d => d.Home.Berths.Any(b => b.body == d.parent && b.state == HangarBerthState.Servicing)),
            "every original hull returns to its own berth");
        Check(drones.All(d => d.Home.GetDirectlyHeldThings().Contains(d.parent)),
            "recovery physically stores every hull");
        Check(drones.All(d => d.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount == (recallOnly ? 1 : 0)),
            "recovered ammunition matches actual fire or loaded recall");
        if (shielded) Check(counterfire, "enemy can still engage the represented drones");
        Check(drones.Where(d => !shielded || d != drones[0]).All(d => furthestSide[d] > 3f),
            "actual flight develops a lateral approach");
        if (shielded) { shieldPatch.UnpatchAll(shieldPatch.Id); return; }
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
        try { RunDroneHangarWorkshop(player); }
        finally { patch.Unpatch(load, HarmonyPatchType.Prefix, patch.Id); }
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
        hangar.BindCompartments();
        Check(hangar.Berths.Count == 3 && hangar.Berths.All(b => b.state == HangarBerthState.Empty), "three empty berths");
        steel.Refuel(480); shells.Refuel(6);
        var def = TestBuildingDef("DeltaV_EscortDrone");
        def.thingClass = typeof(Building);
        def.comps.Add(new CompProperties_EscortDrone());
        def.comps.Add(new CompProperties_GunSupply {kind = GunSupplyKind.Heads, fuelCapacity = 1, initialFuelPercent = 0,
            fuelFilter = shells.Props.fuelFilter});
        def.comps.Add(new CompProperties_SpaceWeaponMagazine { ammoPerShot = 1 });
        DefDatabase<ThingDef>.Add(def);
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
        policy.behavior.State("parked").label = "custom berth order";
        Set(typeof(Thing), body, "hitPointsInt", 422);
        body.GetComp<CompGunSupply>().ConsumeFuel(1);
        returning.state = HangarBerthState.Servicing;
        returning.remainingTicks = hangar.Settings.serviceTicks;
        for (int i = 0; i < 180; i++) hangar.AdvanceWorkshop(true);
        Check(returning.body == body && body.HitPoints == 422 && returning.Rounds == 1 && shells.Fuel == 2,
            "service loads one shell and preserves the damaged hull");
        Check(policy.behavior.State("parked").label == "custom berth order" &&
            hangar.Berths[1].body.GetComp<CompEscortDrone>().Vessel.FleetCommand.behavior.State("parked").label != "custom berth order",
            "service keeps the hull's edits and sibling policies remain independent");
        returning.state = HangarBerthState.Servicing;
        hangar.AdvanceWorkshop(true);
        Check(shells.Fuel == 2 && returning.Rounds == 1, "recall with the bomb aboard costs no additional shell");
    }
}
