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
        RunHeavyDroneSorties(universe, player, hostile, shielded, false);
        if (shielded)
        {
            var fresh = CreateMapWorld();
            RunHeavyDroneSorties(fresh, Faction.OfPlayer, FleetEnemy, true, true);
        }
    }

    static void RunHeavyDroneSorties(UniverseManager universe, Faction player, Faction hostile, bool shielded, bool fast)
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
        for (int index = 0; index < (shielded ? 6 : 1); index++)
        {
            int id = 165021 + index * 11;
            var hull = new ManeuverMotionObject(id, TestMap(id, 7),
                new SpacePose(OrbitSphere.Move(origin.position, new Vector2(0, index * 3)), 0));
            var drone = (CompEscortDrone)AddTestHull(hull.map, player, id + 1,
                new CompEscortDrone { props = new CompProperties_EscortDrone() });
            MoveCombatFixture(drone.parent, hull.map.Center);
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
            Check(universe.Fleets.Attach(player, leader.Identity, drone.Vessel.Identity).Accepted, "released drone attaches to carrier");
            universe.Controls.For(drone.Vessel);
            universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, leader.Identity, drone.Vessel.Identity);
            drones.Add(drone);
        }
        var initialApproach = SpaceTransform.UniverseToShipLocal(ShipRegistry.ShipPose(enemy.member), origin.position).normalized;
        universe.FleetPlanner.PlanStrategy(leader, fire.Target);
        Check(drones.All(d => d.Sortie.Phase == DroneSortiePhase.Flank), "all released drones receive carrier order");
        if (shielded)
        {
            enemy.pose.velocity = new Vector2(1.5f, 1f);
            enemy.pose.angularVelocity = .035f;
        }
        long searches = universe.Performance.engagementStarted;
        var departed = new HashSet<CompEscortDrone>();
        var returning = new HashSet<CompEscortDrone>();
        var alignedSides = new HashSet<int>();
        var blocked = new HashSet<CompEscortDrone>();
        var earlyTurnSides = new HashSet<int>();
        var routeField = AccessTools.Field(typeof(HeavyDroneSortie), "route");
        Func<SpacePose, SpacePose> replacement = current => current;
        bool counterfire = false, reloaded = false;
        for (int i = 0; i < 9000 && returning.Count < drones.Count; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            if (shielded) ShipPhysics.Integrate(enemy, enemy.layout, Vector2.zero, 0f, 1f / 60f, false, false, false);
            foreach (var drone in drones)
            {
                if (returning.Contains(drone)) continue;
                var phase = drone.Sortie.Phase;
                if (fast && i == 2 && drone == drones[1])
                    universe.Autopilot.Intercept(drone.Vessel.Identity, replacement, () => true, () => {});
                if (!reloaded && phase == DroneSortiePhase.Pass)
                {
                    string path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "heavy-sortie.xml");
                    var restored = new HeavyDroneSortie();
                    try
                    {
                        Scribe.saver.InitSaving(path, "sortie");
                        drone.Sortie.ExposeData();
                        Scribe.saver.FinalizeSaving();
                        Scribe.loader.InitLoading(path);
                        restored.ExposeData();
                        Scribe.loader.FinalizeLoading();
                    }
                    finally { Scribe.ForceStop(); }
                    Check(restored.Phase == phase, "save/load preserves the active pass");
                    universe.Autopilot.Detach(drone.Vessel.Identity);
                    Set(drone, "sortie", restored);
                    reloaded = true;
                }
                if (shielded && !counterfire && phase == DroneSortiePhase.Pass)
                {
                    var target = CombatTarget.ForShip(drone.Vessel.Identity);
                    if (target.TryResolve(universe,out var resolved)) counterfire = universe.Weapons.ApplyControl(defender,enemy,
                        new WeaponControlCommand(target,resolved,false,WeaponControlSource.Automatic));
                }
                bool firstInside = false;
                if (shielded && phase == DroneSortiePhase.Pass)
                {
                    var frame = universe.FrameForShip(drone.Vessel);
                    var muzzle = SpaceWeaponService.TargetingMuzzle(drone.parent.GetComp<CompSpaceWeapon>(), frame);
                    var from = SpaceCollision.TargetView.Of(enemy).UniverseToBackend(muzzle);
                    float guardDistance = Vector2.Distance(from, SpaceWeaponGeometry.FootprintCenter(emitter));
                    if (guardDistance >= emitter.GetComp<CompProjectileInterceptor>().Props.radius && guardDistance < 18f)
                        blocked.Add(drone);
                    firstInside = blocked.Contains(drone) && guardDistance < emitter.GetComp<CompProjectileInterceptor>().Props.radius - .1f;
                    Vector2 toward = OrbitSphere.Offset(frame.pose.position, ShipRegistry.ShipPose(enemy.member).position);
                    Vector2 nose = SpaceTransform.Rotate(Vector2.right, frame.pose.angle + drone.Vessel.FrameAngle);
                    if (Vector2.Angle(nose, toward) < 15f)
                        alignedSides.Add(drone.Vessel.Identity.key & 1);
                }
                var previousReference = fast && phase == DroneSortiePhase.Flank
                    ? (Func<SpacePose, SpacePose>)routeField.GetValue(drone.Sortie) : null;
                drone.Sortie.Tick(universe, drone);
                if (fast && i == 2 && drone == drones[1])
                    Check(!universe.Autopilot.IsFollowing(drone.Vessel.Identity, replacement)
                        && universe.Autopilot.IsActive(drone.Vessel.Identity), "sortie reclaims replaced intercept");
                if (fast && previousReference != null && drone.Sortie.Phase == DroneSortiePhase.Pass)
                {
                    Check(universe.Autopilot.IsFollowing(drone.Vessel.Identity, previousReference),
                        "same live intercept reference through turn-in");
                }
                if (fast && drone.Sortie.Phase == DroneSortiePhase.Pass)
                {
                    var reference = (Func<SpacePose, SpacePose>)routeField.GetValue(drone.Sortie);
                    var current = universe.FrameForShip(drone.Vessel).pose;
                    var enemyPose = ShipRegistry.ShipPose(enemy.member);
                    var lateral = new Vector2(-initialApproach.y, initialApproach.x);
                    var local = SpaceTransform.UniverseToShipLocal(enemyPose, current.position);
                    var commanded = SpaceTransform.UniverseToShipLocal(enemyPose, reference(current).position);
                    if (Mathf.Abs(Vector2.Dot(local, lateral)) < 35f && Mathf.Abs(Vector2.Dot(commanded, lateral)) < 39f)
                        earlyTurnSides.Add(drone.Vessel.Identity.key & 1);
                }
                if (firstInside)
                {
                    var frame = universe.FrameForShip(drone.Vessel);
                    var muzzle = SpaceWeaponService.TargetingMuzzle(drone.parent.GetComp<CompSpaceWeapon>(), frame);
                    var view = SpaceCollision.TargetView.Of(enemy);
                    var from = view.UniverseToBackend(muzzle);
                    var query = new SpaceCollision.RayQuery(enemy, enemy.member, collectCover: false);
                    bool hit = query.Next(from, (enemy.member.HullCenter - from).normalized, 24f, shell,
                        0f, null, null, null, null, out var contact);
                    bool clear = hit && contact.guard == null && contact.line == null && ShipFireSafety.ClearAutomaticAllies(
                        universe, drone.Vessel, muzzle, view.BackendToUniverse(contact.point));
                    if (clear) Check(drone.Sortie.Phase == DroneSortiePhase.Depart,
                        $"moving pass releases at first clear shield interior: tick={i} from={from} contact={contact.point}");
                }
                if (shielded && drone == drones[0] && i == 0)
                    Check(drone.Sortie.Phase == DroneSortiePhase.Depart, "first legal shot during flank fires immediately");
                if ((phase == DroneSortiePhase.Pass || phase == DroneSortiePhase.Flank) && drone.Sortie.Phase == DroneSortiePhase.Depart)
                {
                    departed.Add(drone);
                    if (shielded)
                    {
                        var weapon = drone.parent.GetComp<CompSpaceWeapon>();
                        var muzzle = SpaceWeaponService.TargetingMuzzle(weapon, universe.FrameForShip(drone.Vessel));
                        var from = SpaceCollision.TargetView.Of(enemy).UniverseToBackend(muzzle);
                        var interceptor = emitter.GetComp<CompProjectileInterceptor>();
                        Check(interceptor.Active && Vector2.Distance(from, SpaceWeaponGeometry.FootprintCenter(emitter)) < interceptor.Props.radius,
                            $"bomb release inside live shield: {from}, emitter={emitter.Position}");
                    }
                }
                if (drone.Sortie.Phase == DroneSortiePhase.Return) returning.Add(drone);
            }
            universe.Autopilot.Tick();
        }
        Check(reloaded && departed.Count == drones.Count && returning.Count == drones.Count && (!shielded || counterfire)
            && drones.All(d => d.parent.GetComp<CompSpaceWeaponMagazine>().HeadCount == 0)
            && universe.Projectiles.InFlightCount == drones.Count + (counterfire ? 1 : 0) && universe.Performance.engagementStarted == searches,
            $"heavy sorties: departed {departed.Count}, returning {returning.Count}, counterfire={counterfire}, projectiles={universe.Projectiles.InFlightCount}");
        if (fast) Check(earlyTurnSides.Count == 2, "both fast approaches start turning before the former flank threshold");
        if (shielded) Check(alignedSides.Count == 2 && blocked.Count == drones.Count - 1,
            $"both approach sides align their physical nose, all approaching drones encounter the shield: sides={alignedSides.Count} blocked={blocked.Count}");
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
        var hangar = new CompDroneHangar {parent = hull, props = new CompProperties_DroneHangar()};
        AddFixtureComponents(hull, steel, shells, hangar);
        hangar.BindCompartments();
        Check(hangar.Berths.Count == 3 && hangar.Berths.All(b => b.state == HangarBerthState.Empty), "three empty berths");
        steel.Refuel(480); shells.Refuel(6);
        var def = TestBuildingDef("DeltaV_EscortDrone");
        def.thingClass = typeof(Building);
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
        Set(typeof(Thing), body, "hitPointsInt", 422);
        body.GetComp<CompGunSupply>().ConsumeFuel(1);
        returning.state = HangarBerthState.Servicing;
        returning.remainingTicks = hangar.Settings.serviceTicks;
        for (int i = 0; i < 180; i++) hangar.AdvanceWorkshop(true);
        Check(returning.body == body && body.HitPoints == 422 && returning.Rounds == 1 && shells.Fuel == 2,
            "service loads one shell and preserves the damaged hull");
        returning.state = HangarBerthState.Servicing;
        hangar.AdvanceWorkshop(true);
        Check(shells.Fuel == 2 && returning.Rounds == 1, "recall with the bomb aboard costs no additional shell");
    }
}
