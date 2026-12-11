using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using System.Xml.Linq;
using DeltaV;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    // Collision fixtures consume the same per-round target snapshot as production.
    static void SweepFixtureAndResolve(UniverseManager universe, List<SpaceCollision.SweptBody> bodies)
    {
        Call(universe.Projectiles, "RefreshCollisionSchedulingTargets", new object[] { false });
        SpaceCollision.SweepAndResolve(universe, bodies, universe.Projectiles.SchedulingTargets,
            universe.Projectiles.SchedulingTargetMotion, universe.Projectiles.SchedulingBuckets);
    }

    static bool OfflineMissileSelector(ref Selector __result)
    {
        __result = new Selector();
        return false;
    }

    static bool OfflineMissileFlammability(ref bool __result)
    {
        __result = false;
        return false;
    }

    static void MaplessSoundEndpoint(SpaceProjectileService service, SoundDef mapSound, SoundDef shellSound,
        SpaceObject owner, Vector2 local, Vector3 point, int spacing, float volume, bool combatSetting, float shellPitch) { }
    static IEnumerable<CodeInstruction> MaplessSoundBoundary(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(AccessTools.Method(typeof(SpaceProjectileService), "PlayCombatSound")))
            { instruction.opcode = OpCodes.Call; instruction.operand = AccessTools.Method(typeof(Program), nameof(MaplessSoundEndpoint)); }
            yield return instruction;
        }
    }

    static IEnumerable<CodeInstruction> OfflineMissileDlc(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.operand is MethodInfo getter && getter.DeclaringType == typeof(ModsConfig))
            {
                instruction.opcode = OpCodes.Ldc_I4_0;
                instruction.operand = null;
            }
            yield return instruction;
        }
    }

    static void CheckMaplessMissile(UniverseManager universe)
    {
        Check(!SpaceCollision.TargetView.Of(new SpaceObject(41999,new SpacePose(Vector3.forward,0))).CanHullContact,
            "an empty mapless record cannot become a rigid hull contact source");
        var def = TestBuildingDef("maplessMissile");
        def.comps.Add(new CompProperties_SpaceProjectile { guided = true, hasMap = false });
        def.useHitPoints = true;
        def.destroyable = true;
        def.fillPercent = .4f;
        var body = (Building)Raw(typeof(Building));
        body.def = def;
        body.stackCount = 1;
        Set(typeof(Thing), body, "mapIndexOrState", (sbyte)-1);
        Set(typeof(Thing), body, "hitPointsInt", 25);
        var rayDef = TestBuildingDef("maplessPd");
        rayDef.comps.Add(new CompProperties_SpaceProjectile { guaranteedHitMissiles = true });
        var damageDef = new DamageDef { defName = "offlinePdDamage", workerClass = typeof(DamageWorker),
            harmsHealth = true, buildingDamageFactor = 1f, buildingDamageFactorImpassable = 1f,
            buildingDamageFactorPassable = 1f };
        var hitEffect = new SpaceImpactEffectDef
        {
            defName = "offlineMaplessHit", projectileDefs = new List<ThingDef> { rayDef },
            defenderEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DamageMap,
                damageDef = damageDef, damage = 10, incidenceMinFactor = 1, speedExponent = 0 },
            attackerEffect = new ImpactOutcomePart { kind = ImpactEffectKind.DestroySelf }
        };
        DefDatabase<SpaceImpactEffectDef>.Add(hitEffect);
        var flak = new Harmony("DeltaV.Regression.MaplessMissile");
        flak.Patch(typeof(CompProjectileInterceptor).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        flak.Patch(AccessTools.PropertyGetter(typeof(Find), nameof(Find.Selector)),
            prefix: new HarmonyMethod(typeof(Program), nameof(OfflineMissileSelector)));
        flak.Patch(AccessTools.Method(typeof(DamageWorker), nameof(DamageWorker.Apply)),
            transpiler: new HarmonyMethod(typeof(Program), nameof(OfflineMissileDlc)));
        flak.Patch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.FlammableNow)),
            prefix: new HarmonyMethod(typeof(Program), nameof(OfflineMissileFlammability)));
        // The newly lethal deferred case reaches audio; only that Unity endpoint is isolated.
        flak.Patch(AccessTools.Method(typeof(SpaceProjectileService), "RegisterImpactFx"),
            transpiler: new HarmonyMethod(typeof(Program), nameof(MaplessSoundBoundary)));
        SpaceObject missile = universe.CapturePayload(body, new SpacePose(Vector3.forward, .3f), null);
        Map[] maps = Find.Maps.ToArray();
        try
        {
            CheckFlushMissileRack(universe);
            Find.Maps.Clear(); // The production hit should need no Unity scene or map reservation managers.
            Check(missile.Payload is AbstractMissile && missile.IsTransient && missile.InterceptionEligible
                && missile.map == null && missile.InterceptionBody == body, "mapless missile uses its real Building and transient role");
            var shots = Enumerable.Range(0, 4).Select(i => new SpaceCollision.SweptBody
            {
                attacker = new SpaceObject(45090 + i, missile.pose), projectileDef = rayDef,
                requiredDefender = missile, damageScale = 1f,
                from = SpaceTransform.ShipLocalToUniverse(missile, new Vector2(-3, 0)),
                to = SpaceTransform.ShipLocalToUniverse(missile, new Vector2(3, 0))
            }).ToList();
            var contacts = new List<SpaceCollision.VisualContact>();
            foreach (var shot in shots) shot.onVisualContact = contacts.Add;
            SweepFixtureAndResolve(universe, shots.GetRange(0, 2));
            Check(shots[0].resolvedHit && shots[1].resolvedHit && body.HitPoints == 5,
                "two real mapless point-defense contacts consume twenty hit points");
            Check(contacts.Count == 2 && contacts.All(c => c.defender == missile
                && OrbitSphere.ArcCells(c.position, SpaceTransform.ShipLocalToUniverse(missile, c.localPoint)) < .003f),
                "entity contact visuals and damage consume the same rigid-local hit point");
            SweepFixtureAndResolve(universe, shots.GetRange(2, 2));
            Check(shots[2].resolvedHit && !shots[3].resolvedHit && body.Destroyed && !missile.InterceptionEligible,
                "same-tick sweep skips the destroyed missile");
            Check(contacts.Count == 3, "destroyed entity does not produce a second visual or damage contact");

            var explosiveBody = new Building { def = def, HitPoints = 25 };
            var explosiveTarget = universe.CapturePayload(explosiveBody, missile.pose, null);
            try
            {
                int tick = Find.TickManager.TicksGame;
                hitEffect.defenderEffect.explosionRadius = 1.6f;
                var hit = new SpaceCollision.ImpactEvent
                {
                    defender = explosiveTarget, defenderBuilding = explosiveBody,
                    projectileDef = rayDef, damageScale = 1f
                };
                SpaceImpactEffects.ApplyToDefender(hit, hitEffect.defenderEffect);
                universe.Projectiles.Tick();
                Check(explosiveBody.HitPoints == 25, "mapless explosion leaves the current tick's missile HP intact");
                Set(Find.TickManager, "ticksGameInt", tick + 1);
                universe.Projectiles.Tick();
                Check(explosiveBody.HitPoints == 15, "next-tick explosion applies the old center-cell damage");
            }
            finally
            {
                universe.UnregisterObject(explosiveTarget);
            }
            CheckDeferredDamageAdapters(universe, def, hitEffect, rayDef);
        }
        finally
        {
            flak.UnpatchAll(flak.Id);
            universe.UnregisterObject(missile);
            Find.Maps.Clear();
            Find.Maps.AddRange(maps);
        }
    }

    static void CheckFlushMissileRack(UniverseManager universe)
    {
        XElement Definition(string file, string name) => XDocument.Load($"1.6/Defs/SpaceCombat/{file}.xml")
            .Root.Elements("ThingDef").Single(node => (string)node.Element("defName") == name);
        var rackXml = Definition("DeltaV_SpaceWeapons", "DeltaV_Weapon_MissileLauncher");
        var gunXml = rackXml.Element("comps").Elements().Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_SpaceWeapon");
        var roundXml = Definition("DeltaV_SpaceProjectiles", (string)gunXml.Element("projectileDef"));
        var flightXml = roundXml.Element("comps").Elements().Single(c => (string)c.Attribute("Class") == "DeltaV.CompProperties_SpaceProjectile");
        var round = TestBuildingDef((string)roundXml.Element("defName"));
        round.size = IntVec2.FromString((string)roundXml.Element("size"));
        var flight = new CompProperties_SpaceProjectile { speed = (float)flightXml.Element("speed"),
            guided = (bool)flightXml.Element("guided"), hostileTargetsOnly = (bool)flightXml.Element("hostileTargetsOnly"),
            coldLaunchSpeedFactor = (float)flightXml.Element("coldLaunchSpeedFactor") };
        if (flightXml.Element("collisionRadius") is XElement radius) flight.collisionRadius = (float)radius;
        round.comps.Add(flight);
        var rackDef = TestBuildingDef((string)rackXml.Element("defName"));
        rackDef.size = IntVec2.FromString((string)rackXml.Element("size"));
        rackDef.rotatable = true;
        rackDef.passability = Traversability.Impassable;
        var gun = new CompProperties_SpaceWeapon { projectileDef = round, range = (float)gunXml.Element("range"),
            topTurret = (bool)gunXml.Element("topTurret"), muzzleOffset = ParseHelper.FromString<Vector2>((string)gunXml.Element("muzzleOffset")) };
        rackDef.comps.Add(gun);
        var wall = TestBuildingDef("MissileRackWall");
        wall.passability = Traversability.Impassable;
        using var odyssey = new FixtureOdyssey();
        foreach (var rotation in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
        {
            var map = TestMap(47000 + rotation.AsInt, 15);
            var frame = new MapSpaceObject(map.uniqueID, map, new SpacePose(Vector3.forward, 0));
            universe.RegisterObject(frame);
            try
            {
                var console = AddTestConsole(map, Faction.OfPlayer, 47100 + rotation.AsInt);
                IntVec3 forward = rotation.FacingCell;
                MoveCombatFixture(console.parent, map.Center - forward * 2);
                var deck = FixtureFoundation("MissileRackDeck");
                foreach (var cell in CellRect.CenteredOn(map.Center, 3).Cells)
                    SetFixtureFoundation(map, cell, deck, console.shipId);
                var rack = CreateFixtureBuilding(rackDef, 47200, map.Center, rotation, Faction.OfPlayer);
                PlaceFixtureBuilding(rack, map);
                var weapon = rack.GetComp<CompSpaceWeapon>();
                IntVec3 side = new IntVec3(forward.z, 0, -forward.x);
                IntVec3 lip = map.Center + forward;
                PlaceHullFixtureBuilding(map, lip + side, wall, 100, 47201);
                PlaceHullFixtureBuilding(map, lip - side, wall, 100, 47202);
                var muzzle = SpaceWeaponGeometry.MuzzleMapPoint(weapon);
                float angle = ShipOrientation.AngleFromRot4(rotation);
                var source = SpaceDamageSource.From(weapon.OwnerShip, frame);
                Check(source.IsValid && source.Attacker == console.Vessel.Identity, $"missile rack {rotation.AsInt} belongs to the firing ship");
                (bool resolved, Thing building) Sweep(Vector2 start, Vector2 end)
                {
                    Thing hit = null;
                    var body = new SpaceCollision.SweptBody { attacker = new SpaceObject(47300, frame.pose) { faction = rack.Faction },
                        projectileDef = round, launcher = rack, weapon = weapon, excludeContainer = frame,
                        selfFire = source.Attacker, damageSource = source, sweepRadius = SpaceProjectileService.FootprintRadius(round),
                        from = SpaceTransform.MapPointToUniverse(frame, map, start), to = SpaceTransform.MapPointToUniverse(frame, map, end),
                        onStructureImpact = (_, thing, _, _, _) => { hit = thing; return true; } };
                    SweepFixtureAndResolve(universe, new List<SpaceCollision.SweptBody> { body });
                    return (body.resolvedHit, hit);
                }
                Vector2 launchAxis = SpaceTransform.Rotate(Vector2.right, angle);
                var firstTick = muzzle + launchAxis * (flight.speed * flight.coldLaunchSpeedFactor / 60f);
                var clearance = new SpaceCollision.RayQuery(frame, collectCover: false);
                Check(!clearance.Next(muzzle, launchAxis, (firstTick - muzzle).magnitude, round,
                    SpaceProjectileService.FootprintRadius(round), new HashSet<Thing> { rack }, null,
                    _ => false, _ => false, out _, skipSubstructure: true),
                    $"missile rack {rotation.AsInt} physically clears the wall corners before faction filtering");
                console.combat.avoidFriendlyFire = true;
                Check(ShipFireSafety.ClearOwnHull(weapon, muzzle, angle), $"missile rack {rotation.AsInt} can fire between flush walls");
                Check(!Sweep(muzzle, firstTick).resolved, $"missile rack {rotation.AsInt} clears both flush side walls on its first flight tick");
                PlaceHullFixtureBuilding(map, lip + forward, wall, 100, 47203);
                Check(!ShipFireSafety.ClearOwnHull(weapon, muzzle, angle), $"missile rack {rotation.AsInt} holds fire for a wall ahead");
                console.combat.avoidFriendlyFire = false;
                Check(ShipFireSafety.ClearOwnHull(weapon, muzzle, angle) && !Sweep(muzzle, firstTick).resolved,
                    $"missile rack {rotation.AsInt} fires through the forward wall with safety off");
                Check(!Sweep(muzzle + launchAxis * 4, muzzle - launchAxis * 6).resolved,
                    $"returning missile crosses its own hull without detonating, rotation {rotation.AsInt}");
                if (rotation == Rot4.North) CheckMissileHostility(universe, frame, rack, round, wall, Sweep);
            }
            finally { RetireFixtureMap(map); }
        }
    }

    static void CheckMissileHostility(UniverseManager universe, MapSpaceObject frame, Building rack,
        ThingDef round, ThingDef wall, System.Func<Vector2, Vector2, (bool resolved, Thing building)> sweep)
    {
        Map map = frame.map;
        Faction player = rack.Faction;
        var enemy = AddTestConsole(map, FleetEnemy, 47400);
        var enemyCell = new IntVec3(7, 0, 2);
        MoveCombatFixture(enemy.parent, new IntVec3(7, 0, 1));
        var deck = FixtureFoundation("EnemyMissileTargetDeck");
        SetFixtureFoundation(map, enemy.parent.Position, deck, enemy.shipId);
        SetFixtureFoundation(map, enemyCell, deck, enemy.shipId);
        var enemyWall = PlaceHullFixtureBuilding(map, enemyCell, wall, 100, 47401);
        var far = new Vector2(7.5f, 14.5f);
        var near = new Vector2(7.5f, 1.5f);
        PlaceHullFixtureBuilding(map, new IntVec3(7, 0, 13), wall, 100, 47402);
        var friendly = PlaceHullFixtureBuilding(map, new IntVec3(7, 0, 11), wall, 100, 47403);
        var relation = new FactionRelation { other = player, kind = FactionRelationKind.Neutral };
        var neighbor = new Faction { def = new FactionDef() };
        Set(neighbor, "relations", new List<FactionRelation> { relation });
        SetFixtureFaction(friendly, neighbor);
        frame.faction = FleetEnemy;
        Check(sweep(far, near) == (true, enemyWall), "missile passes unowned wreckage, a neutral wall and its own ship to hit the enemy on the same map");
        relation.kind = FactionRelationKind.Ally;
        Check(sweep(far, near) == (true, enemyWall), "allied contact does not hide a later enemy in the same sweep");
        var view = SpaceCollision.TargetView.Of(frame);
        var attacker = new SpaceObject(47404, frame.pose) { faction = player };
        universe.RegisterObject(attacker);
        object record = CollisionFlight(universe, attacker, round, frame.pose.position);
        try
        {
            var resolve = AccessTools.Method(typeof(SpaceProjectileService), "ResolveTarget");
            bool Tracks() => (bool)resolve.Invoke(universe.Projectiles, new[] { record });
            Set(record, "target", CombatTarget.ForContainer(frame));
            Check(!Tracks(), "an unqualified lock on a mixed map cannot guide on the friendly ship");
            Set(record, "target", CombatTarget.ForContainer(frame, new Vector2(7.5f, 7.5f)));
            Set(record, "targetSampleTick", -1);
            Check(!Tracks(), "a lock on a friendly part of an otherwise hostile map is refused");
            Set(record, "target", CombatTarget.ForContainer(frame, new Vector2(7.5f, 2.5f)));
            Set(record, "targetSampleTick", -1);
            Check(Tracks(), "a lock on an enemy part of the same map is accepted");
            Set(record, "target", CombatTarget.ForShip(enemy.Vessel.Identity));
            Set(record, "targetSampleTick", -1);
            Check(Tracks(), "a missile can guide on the hostile ship within a mixed map");

            var fuse = AccessTools.Method(typeof(SpaceCollision), "TryFindTimedFuseContact");
            bool TriggersAt(IntVec3 cell)
            {
                Vector3 point = view.BackendToUniverse(new Vector2(cell.x + .5f, cell.z + .5f));
                var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = round,
                    from = point, to = point, timedFuseActive = true, timedFuseRemaining = 0 };
                return (bool)fuse.Invoke(null, new object[] { universe, universe.objects, body, null });
            }
            Check(!TriggersAt(map.Center) && TriggersAt(enemyCell), "precision fuse accepts only the enemy deck on a mixed map");
            SetFixtureFaction((Building)enemy.parent, player);
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            Check(!Tracks() && !((CombatTarget)AccessTools.Field(record.GetType(), "target").GetValue(record)).HasLock,
                "guidance drops the lock when the target ceases to be hostile");
            Check(!sweep(far, near).resolved, "a former enemy immediately becomes transparent to a returning missile");
            SetFixtureFaction((Building)enemy.parent, FleetEnemy);
            CheckMissileGuardContacts(universe, frame, attacker, round, enemyWall, friendly, far, near);
        }
        finally
        {
            ProjectileRecords(universe.Projectiles).Remove(record);
            universe.UnregisterObject(attacker);
        }
    }

    static void CheckMissileGuardContacts(UniverseManager universe, MapSpaceObject frame, SpaceObject attacker,
        ThingDef round, Building enemyWall, Building allyWall, Vector2 from, Vector2 to)
    {
        CompProjectileInterceptor Guard(Building host)
        {
            var guard = (CompProjectileInterceptor)Raw(typeof(CompProjectileInterceptor));
            guard.parent = host;
            guard.Initialize(new CompProperties_ProjectileInterceptor { radius = 2f, hitPoints = 100 });
            guard.PostPostMake();
            guard.currentHitPoints = 100;
            Set(guard, "lastInterceptTicks", -999999);
            Set(guard, "startedChargingTick", -1);
            AddFixtureComponents(host, guard);
            return guard;
        }
        var allied = Guard(allyWall);
        var hostile = Guard(enemyWall);
        var view = SpaceCollision.TargetView.Of(frame);
        var body = new SpaceCollision.SweptBody { attacker = attacker, projectileDef = round,
            sweepRadius = SpaceProjectileService.FootprintRadius(round),
            from = view.BackendToUniverse(from), to = view.BackendToUniverse(to) };
        Call(universe.Projectiles, "RefreshCollisionSchedulingTargets", new object[] { false });
        object[] args = { universe, universe.objects, universe.Projectiles.SchedulingTargets,
            universe.Projectiles.SchedulingTargetMotion, universe.Projectiles.SchedulingBuckets, body, null, null };
        var find = AccessTools.Method(typeof(SpaceCollision), "FindFirstContact");
        Check(allied.Active && hostile.Active && (bool)find.Invoke(null, args)
            && ((SpaceCollision.SweepContact)args[7]).ray.guard?.interceptor == hostile,
            "the missile passes an active allied guard shield and first contacts the hostile shield");
    }

    static void CheckDeferredDamageAdapters(UniverseManager universe, ThingDef bodyDef,
        SpaceImpactEffectDef effect, ThingDef projectile)
    {
        int Pending() => (int)AccessTools.Property(
            AccessTools.Field(typeof(SpaceProjectileService), "delayedMissileDamage").FieldType, "Count")
            .GetValue(AccessTools.Field(typeof(SpaceProjectileService), "delayedMissileDamage").GetValue(universe.Projectiles));
        void Advance()
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            universe.Projectiles.Tick();
        }
        foreach (string scenario in new[] { "once", "replace", "destroy", "remove", "multiple" })
        {
            var entity = new CollisionEntity { def = bodyDef, HitPoints = 25 };
            var target = universe.CapturePayload(entity, new SpacePose(Vector3.forward, .4f), null);
            var hit = new SpaceCollision.ImpactEvent {
                defender = target, defenderBuilding = entity, projectileDef = projectile, damageScale = 1,
                hitDefenderLocal = new Vector2(.2f, .1f)
            };
            try
            {
                int count = scenario == "multiple" ? 4 : 1;
                for (int i = 0; i < count; i++) SpaceImpactEffects.ApplyToDefender(hit, effect.defenderEffect);
                universe.Projectiles.Tick();
                Check(entity.HitPoints == 25 && Pending() == count, "deferred structure damage waits for the next game tick");
                if (scenario == "replace") AccessTools.Property(typeof(SpaceObject), nameof(SpaceObject.RepresentationVersion))
                    .SetValue(target, target.RepresentationVersion + 1);
                if (scenario == "destroy") entity.Destroy();
                if (scenario == "remove") universe.UnregisterObject(target);
                Advance();
                if (scenario == "once")
                {
                    Check(entity.HitPoints == 15 && Pending() == 0, "dequeued damage executes once through the adapter without being queued again");
                    universe.Projectiles.Tick(); Advance();
                    Check(entity.HitPoints == 15, "later ticks cannot repeat an already consumed damage receipt");
                }
                else if (scenario == "replace") Check(entity.HitPoints == 25 && Pending() == 0,
                    "representation changes invalidate pending structure damage");
                else if (scenario == "multiple") Check(entity.Destroyed && entity.destroys == 1 && Pending() == 0,
                    "multiple queued receipts stop at entity destruction and release the remaining work");
                else Check(entity.destroys == 1 && Pending() == 0,
                    "destroyed or removed structures cannot receive stale queued damage: " + scenario);
            }
            finally { universe.UnregisterObject(target); }
        }
    }
}
