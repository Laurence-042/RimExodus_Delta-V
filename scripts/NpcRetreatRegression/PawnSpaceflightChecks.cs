using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

internal static partial class Program
{
    static bool completePersonnelCapture;
    static bool ProbePersonnelCapture(ref SpaceObject __result)
    {
        __result = completePersonnelCapture ? new SpaceObject(65180, new SpacePose(Vector3.forward, 0f)) : null;
        return false;
    }

    static bool FixturePersonnelExit(Pawn pawn, out PersonnelExitSite site, ref bool __result)
    {
        site = new PersonnelExitSite(pawn.Map, pawn.Position, IntVec3.Zero, PersonnelAccessKind.OpenDeck);
        __result = true;
        return false;
    }

    static void CheckPersonnelDepartureNotification(UniverseManager universe, MapSpaceObject frame, Pawn pawn,
        FleetEventEnvelope cause, FleetEventEnvelope restoredCause, Harmony patch)
    {
        pawn.def = TestBuildingDef("departurePawn");
        pawn.def.category = ThingCategory.Pawn;
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.health = new Pawn_HealthTracker(pawn);
        var holder = new CompPawnFleetCommand { parent = pawn };
        Set(typeof(ThingWithComps), pawn, "comps", new System.Collections.Generic.List<ThingComp> { holder });
        Set(typeof(Thing), pawn, "positionInt", new IntVec3(2, 0, 2));
        InitializeScalePocketTile(frame.map);
        patch.Patch(AccessTools.Method(typeof(PersonnelAccess), "TryResolveExit"),
            prefix: new HarmonyMethod(typeof(Program), nameof(FixturePersonnelExit)));
        patch.Patch(AccessTools.Method(typeof(SpaceScatterService), "PersonnelReleaseWarning"),
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        patch.Patch(AccessTools.Method(typeof(SpaceScatterService), "CaptureReleasedCargo"),
            prefix: new HarmonyMethod(typeof(Program), nameof(ProbePersonnelCapture)));
        var notifications = new System.Collections.Generic.List<FleetEventEnvelope>();
        using var child = new FleetBehaviorSignalService(universe, universe.FleetEvents,
            new DriveSubject(0, 65181, DriveSubjectKind.Personnel), () => holder.Vessel.Identity,
            null, null, notifications.Add);
        var siblingNotifications = new System.Collections.Generic.List<FleetEventEnvelope>();
        using var sibling = new FleetBehaviorSignalService(universe, universe.FleetEvents,
            new DriveSubject(0, 65182, DriveSubjectKind.Personnel), () => holder.Vessel.Identity,
            null, null, siblingNotifications.Add);
        var rule = FleetBehaviorGraph.SingleFollowLeader();
        rule.states[0].config.launch = FleetLaunchMode.FollowLeaderLaunch;
        child.Bind(new FleetCommandState { behavior = rule });
        sibling.Bind(new FleetCommandState { behavior = rule.Clone() });
        var transitions = Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions;
        foreach (var (automatic, request) in new[] { (true, cause), (true, restoredCause), (false, default(FleetEventEnvelope)) })
        {
            holder.Vessel.Control.controlMode = ShipControlMode.Automatic;
            holder.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            notifications.Clear();
            siblingNotifications.Clear();
            completePersonnelCapture = false;
            Check(universe.Scatter.TryQueuePersonnelRelease(pawn, automatic, cause: request)
                && notifications.Count == 0, "accepting personnel departure leaves the child waiting");
            transitions.Run();
            Check(notifications.Count == 0, "failed personnel transfer produces no child launch");
            completePersonnelCapture = true;
            IntVec3 exit = pawn.Position;
            Check(universe.Scatter.TryQueuePersonnelRelease(pawn, automatic, cause: request),
                "an available exit accepts the request");
            Set(typeof(Thing), pawn, "positionInt", exit + IntVec3.East);
            transitions.Run();
            Check(notifications.Count == 0, "leaving the requested exit before transfer produces no launch signal");
            Set(typeof(Thing), pawn, "positionInt", exit);
            Check(universe.Scatter.TryQueuePersonnelRelease(pawn, automatic, cause: request)
                && notifications.Count == 0, "retry also waits for the map transaction");
            transitions.Run();
            transitions.Run();
            Check(notifications.Count == 1 && siblingNotifications.Single().eventId == notifications[0].eventId
                && notifications[0].causeEventId == request.eventId && notifications[0].traceId > 0
                && (request.eventId == 0 || notifications[0].traceId == request.traceId)
                && holder.Vessel.Control.controlMode == (automatic ? ShipControlMode.Automatic : ShipControlMode.Manual)
                && holder.Vessel.Combat.fireControlMode == (automatic ? ShipFireControlMode.Automatic : ShipFireControlMode.Manual),
                "only successful exit wakes the next generation once and preserves the requested drive and fire modes");
        }
    }

    static bool LiveFireDrawPosition(Pawn __instance, ref Vector3 __result)
    { __result = __instance.Position.ToVector3Shifted(); return false; }
    static bool RegisterLiveFireRound(Thing newThing, IntVec3 loc, Map map, ref Thing __result)
    {
        if (newThing is not Bullet) return true;
        Set(typeof(Thing), newThing, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        Set(typeof(Thing), newThing, "positionInt", loc);
        map.listerThings.AllThings.Add(newThing);
        __result = newThing;
        return false;
    }
    static bool UnregisterLiveFireRound(Thing __instance)
    {
        if (__instance is not Bullet) return true;
        __instance.Map.listerThings.AllThings.Remove(__instance);
        Set(typeof(Thing), __instance, "mapIndexOrState", (sbyte)-1);
        return false;
    }
    static void CheckPersonnelLiveFire(UniverseManager universe)
    {
        var scene = new Harmony("DeltaV.Regression.PersonnelLiveFire");
        using var cleanup = new EngagementFixturePatch(editTerrain: true);
        Set(Find.TickManager, "curTimeSpeed", TimeSpeed.Normal);
        Current.Game.questManager = new QuestManager();
        Current.Game.uniqueIDsManager = new UniqueIDsManager();
        Current.Game.battleLog = new BattleLog();
        RecordDefOf.ShotsFired = new RecordDef { defName = "ShotsFired" };
        DefDatabase<RecordDef>.Add(RecordDefOf.ShotsFired);
        scene.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[] { typeof(Thing),
            typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(RegisterLiveFireRound)));
        scene.Patch(AccessTools.Method(typeof(ThingWithComps), nameof(Thing.DeSpawn)),
            prefix: new HarmonyMethod(typeof(Program), nameof(UnregisterLiveFireRound)));
        scene.Patch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.DrawPos)),
            prefix: new HarmonyMethod(typeof(Program), nameof(LiveFireDrawPosition)));
        scene.Patch(AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.ForcePaused)),
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        scene.Patch(AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
            new[] { typeof(IntVec3), typeof(ulong) }), prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        MapMeshFlagDefOf.Things ??= new MapMeshFlagDef();
        scene.Patch(AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue)),
            prefix: new HarmonyMethod(typeof(Program), nameof(HullBenchStat)));
        scene.Patch(typeof(Projectile).TypeInitializer, prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        scene.Patch(AccessTools.Method(typeof(Thing), "RemoveAllReservationsAndDesignationsOnThis"),
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        scene.Patch(AccessTools.Method(typeof(SpaceProjectileService), "RegisterImpactFx"),
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        foreach (var type in new[] { typeof(Patch_PawnSpaceWeapon_CanHitTarget), typeof(Patch_PawnSpaceWeapon_WarmupTime),
            typeof(Patch_PawnSpaceWeapon_ShootLine) })
            scene.CreateClassProcessor(type).Patch();
        scene.Patch(AccessTools.Method(typeof(Projectile), nameof(Projectile.Launch),
            NativeSpaceProjectilePatchTargets.LaunchParameters),
            postfix: new HarmonyMethod(typeof(Patch_NativeSpaceProjectile_Launch), "Postfix"));
        scene.Patch(AccessTools.PropertyGetter(typeof(PlayerShipController), "WantsVolley"),
            prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerWantsVolley)));
        scene.Patch(AccessTools.Method(typeof(PlayerShipController), "TryGetVolleyIntent"),
            prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerVolleyIntent)));
        var xml = System.Xml.Linq.XDocument.Load(System.IO.Path.Combine(Environment.GetCommandLineArgs()[2],
            "Data/Core/Defs/ThingDefs_Misc/Weapons/RangedIndustrial.xml"));
        var rifle = xml.Root.Elements().Single(e => (string)e.Element("defName") == "Gun_AssaultRifle");
        var properties = rifle.Element("verbs").Element("li");
        var bulletName = (string)properties.Element("defaultProjectile");
        var bullet = TestBuildingDef(bulletName);
        bullet.thingClass = typeof(Bullet);
        bullet.category = ThingCategory.Projectile;
        var bulletProps = xml.Root.Elements().Single(e => (string)e.Element("defName") == bulletName).Element("projectile");
        DamageDefOf.Bullet ??= new DamageDef { defName = "Bullet", harmsHealth = true };
        bullet.projectile = new ProjectileProperties { speed = (float)bulletProps.Element("speed"), damageDef = DamageDefOf.Bullet };
        Set(bullet.projectile, "damageAmountBase", (int)bulletProps.Element("damageAmountBase"));
        var proxy = TestBuildingDef("DeltaV_PawnNativeProjectileProxy");
        proxy.comps.Add(new CompProperties_SpaceProjectile { hasMap = false, speed = 60 });
        DefDatabase<ThingDef>.Add(proxy);

        PawnSpaceflightShip Crew(string name, int id, Vector2 offset)
        {
            var map = TestMap(id);
            map.mapDrawer = (MapDrawer)Raw(typeof(MapDrawer));
            map.weatherManager = new WeatherManager(map) { curWeather = new WeatherDef() };
            map.weatherManager.lastWeather = map.weatherManager.curWeather;
            map.coverGrid = new CoverGrid(map);
            map.roofGrid = new RoofGrid(map);
            map.gasGrid = new GasGrid(map);
            InitializeScalePocketTile(map);
            var pawn = (Pawn)Raw(typeof(Pawn));
            pawn.def = TestBuildingDef("crew" + name);
            pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
            pawn.kindDef = new PawnKindDef { race = pawn.def };
            pawn.def.race.lifeStageAges = new List<LifeStageAge> { new LifeStageAge { def = new LifeStageDef() } };
            pawn.ageTracker = new Pawn_AgeTracker(pawn);
            Set(pawn.ageTracker, "cachedLifeStageIndex", 0);
            pawn.thingIDNumber = id;
            pawn.Name = new NameSingle(name);
            pawn.inventory = new Pawn_InventoryTracker(pawn);
            pawn.equipment = new Pawn_EquipmentTracker(pawn);
            pawn.health = new Pawn_HealthTracker(pawn);
            pawn.stances = new Pawn_StanceTracker(pawn);
            pawn.jobs = new Verse.AI.Pawn_JobTracker(pawn);
            pawn.records = new Pawn_RecordsTracker(pawn);
            pawn.mindState = new Verse.AI.Pawn_MindState(pawn);
            var holder = new CompPawnFleetCommand { parent = pawn };
            Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { holder });
            Set(typeof(Thing), pawn, "factionInt", Faction.OfPlayer);
            Set(typeof(Thing), pawn, "positionInt", map.Center);
            Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
            var frame = new MapSpaceObject(id, map, new SpacePose(OrbitSphere.Move(Vector3.forward, offset), id % 2));
            frame.SetPersonnel(pawn, new PawnSpaceflightSnapshot());
            universe.RegisterObject(frame);
            universe.Controls.NotifyRepresentationReady(frame);
            var gun = new ThingWithComps { def = TestBuildingDef((string)rifle.Element("defName")) };
            gun.def.equipmentType = EquipmentType.Primary;
            gun.thingIDNumber = id + 100;
            var equipment = new CompEquippable { parent = gun };
            var tracker = equipment.verbTracker = new VerbTracker(equipment);
            var verb = new Verb_Shoot { caster = pawn, verbTracker = tracker, verbProps = new VerbProperties {
                verbClass = typeof(Verb_Shoot), isPrimary = true, defaultProjectile = bullet,
                range = (float)properties.Element("range"), warmupTime = (float)properties.Element("warmupTime"),
                burstShotCount = (int)properties.Element("burstShotCount"),
                ticksBetweenBurstShots = (int)properties.Element("ticksBetweenBurstShots") } };
            Set(tracker, "verbs", new List<Verb> { verb });
            Set(typeof(ThingWithComps), gun, "comps", new List<ThingComp> { equipment });
            pawn.equipment.AllEquipmentListForReading.Add(gun);
            return holder.Vessel;
        }
        var agent = Crew("Agent", 61550, Vector2.zero);
        var protein = Crew("Protein", 61551, new Vector2(0, 5));
        agent.Control.Select(PlayerAutoTaskKind.Drift);
        agent.Combat.fireControlMode = ShipFireControlMode.Manual;
        protein.Control.Select(PlayerAutoTaskKind.Fleet);
        protein.Combat.fireControlMode = ShipFireControlMode.Automatic;
        protein.FleetCommand.EnsureBehavior();
        protein.FleetCommand.behavior.State(protein.FleetCommand.activeStateId).config.hostileResponse =
            FleetHostileResponse.CoordinateWithLeader;
        agent.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(protein.Identity) };
        universe.Fleets.RebuildAndValidate();
        var player = universe.Controls.For(agent);
        var follower = universe.Controls.For(protein);
        injectedVolleyOwner = agent.Identity;
        var crew = new[] { agent, protein };
        Vector2 localAim = agent.HullCenter + Vector2.right * 18f;
        Vector3 aim = SpaceTransform.MapPointToUniverse(agent.ActiveFrame, agent.Map, localAim);
        List<SpaceObject> Rounds(PawnSpaceflightShip shooter) => ProjectileRecords(universe.Projectiles)
            .Cast<object>().Where(f => ReferenceEquals(f.GetType().GetField("launcher").GetValue(f), shooter.pawn))
            .Select(f => (SpaceObject)f.GetType().GetProperty("container").GetValue(f)).ToList();
        void CaptureRounds(PawnSpaceflightShip member)
        {
            foreach (var round in member.Map.listerThings.AllThings.OfType<Projectile>().ToList())
                Check(universe.Projectiles.TryCapturePendingNativeProjectile(round),
                    member.pawn.Name + " native projectile captured after Launch");
        }
        foreach (var buttons in new[] { (false, false), (false, true), (true, false) })
        {
            int tick = Find.TickManager.TicksGame + 1;
            Set(Find.TickManager, "ticksGameInt", tick);
            injectedVolleyIntent = new ShipVolleyIntent(localAim, buttons.Item1, buttons.Item2);
            bool intercepted = false;
            player.TickCombat(ref intercepted, false);
            follower.TickCombat(ref intercepted, false);
            foreach (var member in crew)
            {
                var verb = member.pawn.equipment.PrimaryEq.PrimaryVerb;
                Check(((int)AccessTools.Field(typeof(Verb), "lastShotTick").GetValue(verb) == tick) == buttons.Item1,
                    member.pawn.Name + " rifle lastShotTick follows only the main trigger");
                CaptureRounds(member);
                var rounds = Rounds(member);
                Check(rounds.Count == (buttons.Item1 ? 1 : 0),
                    member.pawn.Name + " independently attributed rounds: " + rounds.Count);
                if (buttons.Item1)
                    Check(Vector2.Angle(rounds[0].pose.velocity, OrbitSphere.Offset(rounds[0].pose.position, aim)) < 5f,
                        member.pawn.Name + " projectile travels toward the common universe point");
            }
        }
        injectedVolleyIntent = new ShipVolleyIntent(localAim, false, false);
        for (int i = 0; i < 150; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            foreach (var member in crew)
            {
                member.pawn.equipment.PrimaryEq.PrimaryVerb.VerbTick();
                member.pawn.stances.curStance.StanceTick();
                CaptureRounds(member);
            }
            bool intercepted = false;
            player.TickCombat(ref intercepted, false);
            follower.TickCombat(ref intercepted, false);
        }
        foreach (var member in crew)
            Check(Rounds(member).Count == (int)properties.Element("burstShotCount")
                && member.pawn.stances.curStance is not Stance_Busy,
                member.pawn.Name + " completes exactly one rifle burst and remains idle after release");
        var blockerMap = TestMap(61670, 5);
        Vector3 proteinPosition = SpaceTransform.MapPointToUniverse(protein.ActiveFrame, protein.Map, protein.HullCenter);
        var blocker = new MapSpaceObject(61670, blockerMap, new SpacePose(OrbitSphere.Move(proteinPosition,
            OrbitSphere.Offset(proteinPosition, aim) * .35f), 0)) { faction = Faction.OfPlayer };
        universe.RegisterObject(blocker);
        SetEngagementFoundation(blockerMap, CellRect.SingleCell(blockerMap.Center), EngagementFoundation(), 61671);
        injectedVolleyIntent = new ShipVolleyIntent(localAim, true, false);
        bool danger = false;
        player.TickCombat(ref danger, false);
        follower.TickCombat(ref danger, false);
        foreach (var member in crew) CaptureRounds(member);
        Check(Rounds(agent).Count == 4 && Rounds(protein).Count == 3,
            "Agent fires a second burst while the ally on only Protein's ray holds Protein's fire");
        universe.UnregisterObject(blocker);
        Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
        player.TickCombat(ref danger, false);
        follower.TickCombat(ref danger, false);
        CaptureRounds(protein);
        Check(Rounds(protein).Count == 4, "Protein opens fire once its own lane clears");

        var guard = Crew("Guard", 61690, new Vector2(200, 0));
        Check(universe.Fleets.Attach(Faction.OfPlayer, agent.Identity, guard.Identity).Accepted,
            "rifle shooter joins the same fleet before firing");
        guard.Combat.fireControlMode = ShipFireControlMode.Automatic;
        var guardController = universe.Controls.For(guard);
        Check(guard.CanAutoAttack(protein) && protein.ActiveFrame.InterceptionTargetTag == SpaceObjectTag.Personnel,
            "live EVA personnel enter both the rifle filter and the ship weapon interception candidate class");
        guardController.TickCombat(ref danger, false);
        CaptureRounds(guard);
        Check(Rounds(guard).Count == 0, "personnel automatic rifle holds fire without an eligible enemy");
        var missileDef = TestBuildingDef("personnelInterceptMissile");
        missileDef.comps.Add(new CompProperties_SpaceProjectile { guided = true, hasMap = false });
        var missileBody = new Building { def = missileDef, stackCount = 1 };
        SetStaticFixtureHealth(missileBody, 40);
        Vector3 guardPosition = SpaceTransform.MapPointToUniverse(guard.ActiveFrame, guard.Map, guard.HullCenter);
        var missile = universe.CapturePayload(missileBody,
            new SpacePose(OrbitSphere.Move(guardPosition, Vector2.right * 8f), 0), FleetEnemy);
        guardController.TickCombat(ref danger, false);
        CaptureRounds(guard);
        Check(missile.map == null && Rounds(guard).Count == 1,
            "automatic personnel rifle launches its own round at a hostile mapless missile");
        Check(universe.Fleets.Detach(Faction.OfPlayer, guard.Identity).Accepted,
            "shooter leaves its original fleet while the round is in flight");
        agent.ActiveFrame.pose.position = OrbitSphere.Move(guardPosition, Vector2.right * 4f);
        for (int i = 0; i < 30 && missileBody.HitPoints == 40; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            universe.Projectiles.Tick();
            foreach (var round in Rounds(guard)) round.AdvanceDrift(1f / 60f);
            universe.Projectiles.ResolveCollisions();
            Call(universe, "RunFrameActions");
        }
        Check(missileBody.HitPoints == 40 - (int)bulletProps.Element("damageAmountBase") && Rounds(guard).Count == 0,
            $"rifle passes the launch fleet's personnel and hits the missile once, remaining HP={missileBody.HitPoints}");
        var pool = ((System.Collections.IEnumerable)AccessTools.Field(typeof(SpaceProjectileService), "projectilePool")
            .GetValue(universe.Projectiles)).Cast<object>().ToList();
        Check(pool.Count > 0 && pool.All(item =>
                ((DriveSubject)AccessTools.Field(item.GetType(), "fleetRoot").GetValue(item)).key == 0),
            "returned projectile records release their firing fleet");

        for (int i = 0; i < 150; i++)
        {
            Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
            agent.pawn.equipment.PrimaryEq.PrimaryVerb.VerbTick();
            if (agent.pawn.stances.curStance is Stance_Busy) agent.pawn.stances.curStance.StanceTick();
        }
        agent.Combat.manualFireMode = ShipManualFireMode.PrecisionStrike;
        injectedVolleyOwner = agent.Identity;
        injectedVolleyIntent = new ShipVolleyIntent(localAim, true, false);
        bool precisionDanger = false;
        player.TickCombat(ref precisionDanger, false);
        var nativeAuthorizations = (System.Collections.IDictionary)AccessTools.Field(
            typeof(SpaceProjectileService), "nativeVerbAuthorizations").GetValue(universe.Projectiles);
        object precisionAuth = nativeAuthorizations[agent.pawn.equipment.PrimaryEq.PrimaryVerb];
        float fuse = precisionAuth == null ? -1f : (float)AccessTools.Field(
            precisionAuth.GetType(), "timedFuseDistance").GetValue(precisionAuth);
        Check(fuse > 16.5f && fuse < 19.5f,
            $"personnel precision strike freezes muzzle-to-aim fuse ({fuse:F2})");
        agent.Combat.manualFireMode = ShipManualFireMode.Standard;

        var controlContext = new ShipControlContext
        {
            universe = universe,
            ship = agent,
            combatBlock = true,
            advancedFlightExpanded = true,
            advancedCombatExpanded = true
        };
        controlContext.pilotActions.Add(new PilotPanelAction("pilot-a", () => { }));
        controlContext.pilotActions.Add(new PilotPanelAction("pilot-b", () => { }));
        controlContext.advancedFlightActions.Add(new PilotPanelAction("advanced", () => { }));
        controlContext.fleetActions.Add(new PilotPanelAction("fleet-a", () => { }));
        controlContext.fleetActions.Add(new PilotPanelAction("fleet-b", () => { }));
        controlContext.headingActions.Add(new HeadingPanelAction(Rot4.North, () => { }));
        IShipControlPanel panel = agent.CreateControlPanel();
        panel.Measure(300f, controlContext);
        var personnelPanel = panel as PersonnelShipControlPanel;
        var personnelCombat = personnelPanel?.Find<PersonnelShipCombatControls>();
        var weaponControl = personnelCombat?.Find<WeaponControlWidget>();
        var dockingControl = personnelCombat?.Find<PersonnelHardDockingWidget>();
        var advancedCombat = personnelCombat?.Find<AdvancedCombatWidget>();
        Check(personnelPanel != null && personnelCombat != null && weaponControl != null
            && !weaponControl.AllowReassignGunners && dockingControl != null
            && (advancedCombat == null || advancedCombat.Find<CombatOrdersWidget>() == null),
            "personnel control composition has no gunner reassignment or combat orders and has personnel docking");
    }
    sealed class PersonnelHitFrame : MapSpaceObject
    {
        public override System.Collections.Generic.IEnumerable<ShipBase> Ships => Array.Empty<ShipBase>();
        protected override SpaceObjectTag MemberTags => SpaceObjectTag.Personnel;
    }
    sealed class PersonnelImpactProbe : Projectile
    {
        internal Thing hit;
        internal SpaceDamageSource source;
        protected override void Impact(Thing hitThing, bool blockedByShield = false)
        {
            hit = hitThing;
            SpaceDamageSource.TryGetCurrent(new DamageInfo(DamageDefOf.Bullet, 1f), out source);
            Destroy();
        }
        public override void Destroy(DestroyMode mode = DestroyMode.Vanish) =>
            Set(typeof(Thing), this, "mapIndexOrState", (sbyte)-2);
    }
    static bool SpawnPersonnelImpactProbe(Thing newThing, IntVec3 loc, Map map, ref Thing __result)
    {
        if (newThing is not PersonnelImpactProbe) return true;
        Set(typeof(Thing), newThing, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        Set(typeof(Thing), newThing, "positionInt", loc);
        __result = newThing;
        return false;
    }
    static System.Collections.Generic.List<IntVec3> PersonnelExplosionCells(IntVec3 center) =>
        new System.Collections.Generic.List<IntVec3> { center };
    static bool PersonnelExplosionCellBoundary(IntVec3 center, ref System.Collections.Generic.List<IntVec3> __result)
    { __result = PersonnelExplosionCells(center); return false; }
    static SpaceDamageSource personnelExplosionSource;
    static void ObservePersonnelExplosionSource()
    {
        SpaceDamageSource.TryGetCurrent(new DamageInfo(DamageDefOf.Bomb, 1f), out personnelExplosionSource);
    }

    static void CheckPersonnelImpactCell(UniverseManager universe)
    {
        Map map = TestMap(65120);
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = (ThingDef)Raw(typeof(ThingDef));
        pawn.def.defName = "personnelImpactReceiver";
        pawn.def.size = IntVec2.One;
        pawn.thingIDNumber = 65121;
        IntVec3 cell = new IntVec3(2, 0, 3);
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        Set(typeof(Thing), pawn, "positionInt", cell);
        var frame = new PersonnelHitFrame { objectId = 65122, pose = new SpacePose(Vector3.forward, .3f) };
        AccessTools.Property(typeof(MapSpaceObject), "map").SetValue(frame, map);
        AccessTools.Field(typeof(MapSpaceObject), "personnelPawn").SetValue(frame, pawn);
        var def = TestBuildingDef("personnelImpactRound");
        def.comps.Add(new CompProperties_SpaceProjectile { hasMap = false, timeoutTicks = 60 });
        var records = ProjectileRecords(universe.Projectiles);
        object proxy = CollisionFlight(universe, frame, def, frame.pose.position, pawn);
        proxy.GetType().GetField("personnelProxy").SetValue(proxy, true);
        var patch = new Harmony("DeltaV.Regression.PersonnelImpactCell");
        SpaceObject nativeOwner = null;
        object nativeFlight = null;
        int explosionsBefore = collisionExplosions.Count;
        try
        {
            patch.Patch(typeof(Projectile).TypeInitializer,
                prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
            universe.objects.Add(frame);
            Set(universe, "objectById", null);
            var view = CollisionView(frame);
            Check(CollisionValid(view), "mapped personnel fixture has a live Pawn and persistent collision proxy");
            // A real ray evaluation always carries its decision query; the personnel branch reads PassBody.
            var query = new SpaceCollision.RayQuery(frame);
            object[] ray = { query, new Vector2(-2, 0), Vector2.right, 4f, null, 0f,
                null, null, null, null, null, false, null, null, false };
            Check((bool)Call(view, "TryRay", ray), "mapped personnel ray enters the production target adapter");
            object contact = ray[10];
            Check((IntVec3)contact.GetType().GetField("cell", Private | BindingFlags.Public).GetValue(contact) == cell,
                "mapped personnel ray supplies the real Pawn cell rather than Invalid");
            Vector2 point = (Vector2)contact.GetType().GetField("point", Private | BindingFlags.Public).GetValue(contact);
            Check((point - new Vector2(-.5f, 0)).magnitude < .0001f,
                "mapped entity contact preserves the exact rigid-local surface point");
            var body = new SpaceCollision.SweptBody {
                from = SpaceTransform.ShipLocalToUniverse(frame.pose, new Vector2(-2, 0)),
                to = SpaceTransform.ShipLocalToUniverse(frame.pose, new Vector2(2, 0)), projectileDef = def };
            object[] sweep = { body, false, null, null };
            Check((bool)Call(view, "TrySweep", sweep), "mapped personnel sweep enters the production target adapter");
            object sweepRay = sweep[3].GetType().GetField("ray", Private | BindingFlags.Public).GetValue(sweep[3]);
            IntVec3 damageCell = (IntVec3)sweepRay.GetType().GetField("cell", Private | BindingFlags.Public).GetValue(sweepRay);
            Check(damageCell == cell,
                "mapped personnel sweep supplies the same valid damage cell as the ray");
            var projectile = (PersonnelImpactProbe)Raw(typeof(PersonnelImpactProbe));
            projectile.def = def; projectile.stackCount = 1; projectile.thingIDNumber = 65123;
            Set(typeof(Thing), projectile, "mapIndexOrState", (sbyte)-1);
            nativeOwner = universe.CapturePayload(projectile, new SpacePose(Vector3.forward, 0), null);
            Check(nativeOwner?.Payload?.Entity == projectile, "native impact fixture owns its real projectile payload");
            nativeFlight = CollisionFlight(universe, nativeOwner, def, Vector3.forward);
            nativeFlight.GetType().GetField("nativeProjectile").SetValue(nativeFlight, projectile);
            var expectedSource = new SpaceDamageSource(
                new DriveSubject(65124, 65125, DriveSubjectKind.Foundation));
            nativeFlight.GetType().GetField("damageSource").SetValue(nativeFlight, expectedSource);
            patch.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn),
                new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(WipeMode) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(SpawnPersonnelImpactProbe)));
            Call(universe.Projectiles, "QueueNativeImpact", nativeFlight, frame, pawn, damageCell, frame.pose.position, Vector2.right);
            foreach (Action action in Actions(universe).ToArray()) { Actions(universe).Remove(action); action(); }
            Check(projectile.hit == pawn && projectile.Destroyed
                && projectile.source.Attacker == expectedSource.Attacker,
                "confirmed personnel contact replays native Impact with the real Pawn and firing-ship identity");
            patch.Patch(AccessTools.Method(typeof(GenExplosion), nameof(GenExplosion.DoExplosion)),
                prefix: new HarmonyMethod(typeof(Program), nameof(CollisionExplosion)));
            patch.Patch(AccessTools.Method(typeof(GenExplosion), nameof(GenExplosion.DoExplosion)),
                prefix: new HarmonyMethod(typeof(Program), nameof(ObservePersonnelExplosionSource)));
            patch.Patch(AccessTools.Method(typeof(SpaceImpactEffects), "HighExplosiveCells"),
                prefix: new HarmonyMethod(typeof(Program), nameof(PersonnelExplosionCellBoundary)));
            var part = new ImpactOutcomePart { damageDef = DamageDefOf.Bomb, highExplosive = new HighExplosiveProfile {
                damageByMass = new SimpleCurve { new CurvePoint(1, 32) },
                radiusByMass = new SimpleCurve { new CurvePoint(1, .75f) } } };
            var evt = new SpaceCollision.ImpactEvent { defender = frame, defenderBuilding = pawn,
                hitCell = damageCell, mass = 1, projectileDef = def, damageSource = expectedSource };
            part.kind = ImpactEffectKind.DamageMap;
            SpaceImpactEffects.ApplyToDefender(evt, part);
            Check(collisionExplosions.Count == explosionsBefore + 1
                && collisionExplosions.Last().cell == pawn.Position && collisionExplosions.Last().amount == 32
                && personnelExplosionSource.Attacker == expectedSource.Attacker,
                "personnel damage cell reaches the real high-explosive endpoint with firing-ship attribution");
            ray[1] = new Vector2(-2, 2);
            Check(!(bool)Call(view, "TryRay", ray) && collisionExplosions.Count == explosionsBefore + 1,
                "a ray missing personnel produces no contact or extra explosion");
        }
        finally
        {
            patch.UnpatchAll(patch.Id);
            records.Remove(proxy);
            if (nativeFlight != null) records.Remove(nativeFlight);
            universe.objects.Remove(frame);
            if (nativeOwner != null) universe.objects.Remove(nativeOwner);
            Set(universe, "objectById", null);
            collisionExplosions.RemoveRange(explosionsBefore, collisionExplosions.Count - explosionsBefore);
            Find.Maps.Remove(map);
        }
    }

    static void CheckPersonnelHitChance()
    {
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = (ThingDef)Raw(typeof(ThingDef));
        pawn.def.defName = "personnelHitChance";
        pawn.def.category = ThingCategory.Pawn;
        pawn.def.size = IntVec2.One;
        pawn.def.race = new RaceProperties { baseBodySize = 1f,
                lifeStageAges = new System.Collections.Generic.List<LifeStageAge> {
                    new LifeStageAge { def = new LifeStageDef { bodySizeFactor = 1f } } } };
        pawn.ageTracker = new Pawn_AgeTracker(pawn);
        Set(pawn.ageTracker, "cachedLifeStageIndex", 0);
        var hitChance = AccessTools.Method(typeof(SpaceImpactEffects), "HitChance");
        float Chance(SpaceImpactEffectDef effect = null) => (float)hitChance.Invoke(null,
            new object[] { null, SpaceCellKind.Building, pawn, effect });
        foreach (var sample in new[] { (.01f, .04f), (.5f, .2f), (1f, .4f), (2f, .8f), (4f, .8f) })
        {
            pawn.def.race.baseBodySize = sample.Item1;
            Check(Math.Abs(Chance() - sample.Item2) < .00001f,
                $"personnel body size {sample.Item1} yields interception chance {sample.Item2} with zero fill");
        }
        pawn.def.race.baseBodySize = 1f;
        pawn.def.race.lifeStageAges[0].def.bodySizeFactor = .5f;
        Check(Math.Abs(Chance() - .2f) < .00001f, "personnel interception reads the real life-stage body size");
        pawn.def.race.lifeStageAges[0].def.bodySizeFactor = 1f;
        Check(Math.Abs(Chance(new SpaceImpactEffectDef { buildingHitChance = 0f }) - .4f) < .00001f
            && Math.Abs(Chance(new SpaceImpactEffectDef { buildingHitChance = 1f }) - .4f) < .00001f,
            "building chance overrides cannot suppress or guarantee a personnel hit");
        pawn.def.fillPercent = 1f;
        Check(Math.Abs(Chance() - .4f) < .00001f, "personnel fill percent does not affect interception");
        object[] ray = { pawn, new Vector2(-2f, 0f), Vector2.right, 4f, 0f, null };
        var footprint = AccessTools.Method(typeof(SpaceCollision), "TryEntityFootprint");
        Check((bool)footprint.Invoke(null, ray), "a crossing ray contacts the personnel footprint");
        ray[1] = new Vector2(-2f, 2f);
        Check(!(bool)footprint.Invoke(null, ray), "a ray outside the personnel footprint never reaches hit testing");
        Rand.PushState(67291);
        try
        {
            int hits = 0;
            for (int i = 0; i < 1000; i++)
                if (SpaceImpactEffects.HitTest(null, SpaceCellKind.Building, pawn, null)) hits++;
            Check(hits > 330 && hits < 470, "actual personnel HitTest produces both hits and pass-throughs near forty percent");
        }
        finally { Rand.PopState(); }
        Check(CollisionCalls(AccessTools.Method(typeof(SpaceCollision), "FindFirstContact"))
                .Any(method => method.DeclaringType == typeof(SpaceImpactEffects) && method.Name == "HitTest")
            && CollisionCalls(AccessTools.Method(typeof(SpaceCollision).GetNestedType("TargetView", BindingFlags.NonPublic), "ApplyResolvedDamage"))
                .Any(method => method.Name == nameof(Thing.TakeDamage)),
            "real collision confirmation uses shared HitTest and resolved entity damage reaches TakeDamage");
    }

    static bool PawnSpaceflightWalkable(ref bool __result)
    {
        __result = true;
        return false;
    }

    // The source Verb's range reaches the native launch authorization as a spread reference; it never gates the local cast.
    static bool RangeFeedsOnlyNativeAuthorization(MethodInfo tryFire)
    {
        var instructions = PatchProcessor.GetOriginalInstructions(tryFire).ToList();
        int authorize = instructions.FindIndex(i => i.operand is MethodInfo method && method.Name == "AuthorizeNativeFire");
        int firstRange = instructions.FindIndex(i => i.operand is MethodInfo method && method.Name == "get_EffectiveRange");
        return firstRange >= 0 && authorize > firstRange
            && !instructions.Skip(firstRange).Take(authorize - firstRange)
                .Any(i => i.opcode.FlowControl == System.Reflection.Emit.FlowControl.Cond_Branch);
    }

    static void CheckSpaceDamageAttribution(UniverseManager universe)
    {
        var expected = new SpaceDamageSource(new DriveSubject(771, 772, DriveSubjectKind.Foundation));
        object service = AccessTools.Property(typeof(UniverseManager), "DamageSources").GetValue(universe);
        IDisposable scope = (IDisposable)Call(service, "Enter", expected);
        try
        {
            var damage = new DamageInfo(DamageDefOf.Bullet, 1f);
            Check(SpaceDamageSource.TryGetCurrent(damage, out SpaceDamageSource actual)
                && actual.Attacker == expected.Attacker
                && actual.CombatTarget.Kind == CombatTargetKind.Ship
                && actual.CombatTarget.Ship == expected.Attacker,
                "damage callbacks can retain the firing ship identity as a counterattack target");
        }
        finally { scope.Dispose(); }
        Check(!SpaceDamageSource.TryGetCurrent(new DamageInfo(DamageDefOf.Bullet, 1f), out _),
            "ship damage attribution is scoped to the real damage call stack");
        var map = TestMap(78200);
        var wave = new Explosion { def = TestBuildingDef("fixtureWave"), thingIDNumber = 78201,
            projectile = TestBuildingDef("fixtureShell"), damType = new DamageDef { workerClass = typeof(ObserveWaveDamage) } };
        Set(typeof(Thing), wave, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        var sibling = new Explosion { def = wave.def, thingIDNumber = 78202, projectile = wave.projectile, damType = wave.damType };
        Set(typeof(Thing), sibling, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        var second = new SpaceDamageSource(new DriveSubject(771, 773));
        var start = AccessTools.Method(typeof(Patch_SpaceExplosionStart), "Prefix");
        using (universe.DamageSources.Enter(expected)) start.Invoke(null, new object[] { wave });
        using (universe.DamageSources.Enter(second)) start.Invoke(null, new object[] { sibling });
        var patch = new Harmony("DeltaV.Regression.DelayedWave");
        try
        {
            patch.CreateClassProcessor(typeof(Patch_SpaceExplosionAffectCell)).Patch();
            var affect = AccessTools.Method(typeof(Explosion), "AffectCell");
            Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 2);
            affect.Invoke(sibling, new object[] { IntVec3.Zero });
            Check(waveObserved.Attacker == second.Attacker, "a later cell of a second ship's explosion reads that ship");
            var records = (List<PlacedNativeDamageSourceRecord>)AccessTools.Field(typeof(UniverseManager),
                "placedNativeDamageSources").GetValue(universe);
            var path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "explosion-sources.xml");
            Scribe.saver.InitSaving(path, "waves");
            Scribe_Collections.Look(ref records, "sources", LookMode.Deep);
            Scribe.saver.FinalizeSaving();
            records = null;
            Scribe.loader.InitLoading(path);
            Scribe_Collections.Look(ref records, "sources", LookMode.Deep);
            var directory = (LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                .GetValue(Scribe.loader.crossRefs);
            directory.RegisterLoaded(wave);
            directory.RegisterLoaded(sibling);
            Scribe.loader.FinalizeLoading();
            AccessTools.Field(typeof(UniverseManager), "placedNativeDamageSources").SetValue(universe, records);
            AccessTools.Field(typeof(UniverseManager), "damageSources").SetValue(universe, null);
            _ = universe.DamageSources;
            affect.Invoke(wave, new object[] { IntVec3.Zero });
            Check(waveObserved.Attacker == expected.Attacker && !universe.DamageSources.TryGetCurrent(out _),
                "the original explosion keeps its own source through Scribe and restores the surrounding scope");
            AccessTools.Method(typeof(Patch_SpaceExplosionDeSpawn), "Postfix").Invoke(null, new object[] { wave });
            affect.Invoke(wave, new object[] { IntVec3.Zero });
            Check(!waveObserved.IsValid && records.Count == 1 && records[0].effect == sibling,
                "explosion removal clears only that explosion's association");
        }
        finally { patch.UnpatchAll(patch.Id); Scribe.ForceStop(); }
    }

    static SpaceDamageSource waveObserved;
    sealed class ObserveWaveDamage : DamageWorker
    {
        public override void ExplosionAffectCell(Explosion explosion, IntVec3 c, List<Thing> damagedThings,
            List<Thing> ignoredThings, bool canThrowMotes)
            => SpaceDamageSource.TryGetCurrent(new DamageInfo(DamageDefOf.Bomb, 1f), out waveObserved);
    }

    static void CheckApparelThrustRefresh(Pawn pawn)
    {
        pawn.def.modExtensions.Clear();
        pawn.apparel = new Pawn_ApparelTracker(pawn);
        BodyPartGroupDefOf.Torso ??= new BodyPartGroupDef { defName = "Torso" };
        StatDefOf.VacuumResistance ??= new StatDef { defName = "VacuumResistance" };
        var suit = new Apparel { thingIDNumber = 78601, def = (ThingDef)Raw(typeof(ThingDef)) };
        suit.def.apparel = new ApparelProperties { bodyPartGroups = new List<BodyPartGroupDef> { BodyPartGroupDefOf.Torso } };
        suit.def.equippedStatOffsets = new List<StatModifier> { new StatModifier { stat = StatDefOf.VacuumResistance, value = 1f } };
        pawn.apparel.WornApparel.Add(suit);
        Check(PawnSpaceflightSnapshot.TryCreate(pawn, out var snapshot, out _), "worn vacuum suit supplies personnel propulsion");
        var report = new ShipPhysics.MassReport(snapshot.CreateThrusters(pawn).ToList());
        pawn.apparel.WornApparel.Remove(suit);
        ShipPhysics.RefreshOperational(report);
        Check(report.thrusters.Count == 4 && report.thrusters.All(t => !t.operational) && !snapshot.CanMove(pawn),
            "taking the suit off disables every thruster in the existing report");
        pawn.apparel.WornApparel.Add(suit);
        ShipPhysics.RefreshOperational(report);
        Check(snapshot.CanMove(pawn) && report.thrusters.All(t => t.operational && t.personnelSource == suit),
            "wearing the same suit again restores only its recorded propulsion");
    }

    // The adjacent western exit is in a disconnected room in this pathfinding fixture.
    static bool AsteroidAccessReachable(Pawn pawn, LocalTargetInfo dest, ref bool __result)
    {
        __result = dest.Cell != pawn.Position + IntVec3.West;
        return false;
    }

    static void CheckAsteroidPersonnelAccess()
    {
        Map map = TestMap(65011, 9);
        map.roofGrid = new RoofGrid(map);
        var roofs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(map.roofGrid);
        var rock = (TerrainDef)Raw(typeof(TerrainDef));
        rock.defName = "accessRock";
        rock.natural = true;
        var roof = new RoofDef { defName = "accessRoof", isNatural = true };
        var previousSpace = TerrainDefOf.Space;
        var previousVoid = DeltaVDefOf.DeltaV_Void;
        var pawn = (Pawn)Raw(typeof(Pawn));
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
        IntVec3 start = map.Center;
        IntVec3 edge = start + IntVec3.East + IntVec3.East;
        int Index(IntVec3 cell) => map.cellIndices.CellToIndex(cell);
        void StandAt(IntVec3 cell) => Set(typeof(Thing), pawn, "positionInt", cell);
        bool Exit(out PersonnelExitSite exit) => PersonnelAccess.TryResolveExit(pawn, out exit);
        bool Land(IntVec3 cell, out PersonnelLandingSite site) => PersonnelAccess.TryResolveLanding(map, cell, out site);
        var reachPatch = new Harmony("DeltaV.Regression.AsteroidAccessReach");
        try
        {
            reachPatch.Patch(AccessTools.Method(typeof(ReachabilityUtility), nameof(ReachabilityUtility.CanReach),
                new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(Danger),
                    typeof(bool), typeof(bool), typeof(TraverseMode) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(AsteroidAccessReachable)));
            TerrainDefOf.Space = (TerrainDef)Raw(typeof(TerrainDef));
            TerrainDefOf.Space.defName = "Space";
            TerrainDefOf.Space.exposesToVacuum = true;
            TerrainDefOf.Space.passability = Traversability.Impassable;
            DeltaVDefOf.DeltaV_Void = (TerrainDef)Raw(typeof(TerrainDef));
            DeltaVDefOf.DeltaV_Void.defName = "DeltaV_Void";
            DeltaVDefOf.DeltaV_Void.passability = Traversability.Impassable;
            Array.Fill(map.terrainGrid.topGrid, rock);
            Array.Fill(roofs, roof);
            roofs[Index(start)] = null;
            StandAt(start);
            bool canLand = Land(start, out var frozen);
            Check(!SubstructureOwnership.HasFoundation(map, start)
                && Exit(out var vertical) && vertical.Vertical && vertical.kind == PersonnelAccessKind.OpenDeck
                && PersonnelAccess.TryFindReachableExit(pawn, out var local) && local.cell == start
                && canLand && frozen.kind == PersonnelAccessKind.OpenDeck && frozen.cell == start,
                "unroofed asteroid interior supports manual vertical exit, automatic exit in place and exact landing");
            foreach (var vacuum in new[] { TerrainDefOf.Space, DeltaVDefOf.DeltaV_Void })
            {
                map.terrainGrid.topGrid[Index(start)] = vacuum;
                Check(!Exit(out _) && !Land(start, out _) && !PersonnelAccess.StillValid(frozen),
                    vacuum.defName + " cannot support personnel or retain a frozen rock landing");
            }
            map.terrainGrid.topGrid[Index(start)] = rock;
            roofs[Index(start)] = roof;
            map.terrainGrid.topGrid[Index(start + IntVec3.North + IntVec3.East)] = TerrainDefOf.Space;
            Check(!Exit(out _) && !Land(start, out _) && !PersonnelAccess.StillValid(frozen)
                && !PersonnelAccess.Drillable(map, start),
                "roofed asteroid interior rejects exit, landing and drilling with vacuum only diagonally adjacent");
            map.terrainGrid.topGrid[Index(start + IntVec3.North + IntVec3.East)] = rock;
            roofs[Index(start + IntVec3.West)] = null;
            map.terrainGrid.topGrid[Index(edge + IntVec3.East)] = TerrainDefOf.Space;
            Check(PersonnelAccess.TryFindReachableExit(pawn, out var selected) && selected.cell == edge
                && selected.kind == PersonnelAccessKind.VacuumEdge && selected.outward == IntVec3.East,
                "automatic exit skips a nearer unreachable open cell and selects the reachable roofed rock edge");
            StandAt(edge);
            Check(Exit(out var lateral) && lateral.outward == IntVec3.East && !lateral.Vertical
                && PersonnelAccess.StillValid(pawn, selected)
                && Land(edge, out var rim) && rim.kind == PersonnelAccessKind.VacuumEdge && rim.cell == edge,
                "arrival at the selected rock edge permits lateral exit and exact landing");
            map.terrainGrid.topGrid[Index(edge + IntVec3.East)] = rock;
            Check(!Exit(out _) && !PersonnelAccess.StillValid(pawn, selected) && !Land(edge, out _),
                "a sealed rock edge rejects release when the job arrives");
            roofs[Index(edge)] = null;
            var wall = (Building)Raw(typeof(Building));
            wall.def = TestBuildingDef("accessWall");
            wall.def.building.isNaturalRock = true;
            Set(typeof(Thing), wall, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
            Set(typeof(Thing), wall, "positionInt", edge);
            map.thingGrid.ThingsListAtFast(edge).Add(wall);
            Check(!Exit(out _) && !Land(edge, out _), "standing rock obstructs exit and landing on supported terrain");

            map.thingGrid.ThingsListAtFast(edge).Remove(wall);
            map.terrainGrid.foundationGrid[Index(edge)] = FixtureFoundation("accessDeck");
            Check(Exit(out var deck) && deck.kind == PersonnelAccessKind.OpenDeck
                && Land(edge, out var deckLanding) && deckLanding.kind == PersonnelAccessKind.OpenDeck,
                "uncovered foundation deck supports vertical exit and landing");
            roofs[Index(edge)] = roof;
            map.terrainGrid.topGrid[Index(edge + IntVec3.East)] = TerrainDefOf.Space;
            Check(Exit(out var deckEdge) && deckEdge.kind == PersonnelAccessKind.VacuumEdge
                && Land(edge, out var deckRim) && deckRim.kind == PersonnelAccessKind.VacuumEdge,
                "covered foundation deck beside vacuum supports lateral exit and landing");
            var port = (Building_DockingPort)Raw(typeof(Building_DockingPort));
            port.def = TestBuildingDef("accessPort");
            port.def.thingClass = typeof(Building_DockingPort);
            Set(typeof(Thing), port, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(map));
            Set(typeof(Thing), port, "positionInt", edge);
            Set(typeof(Building_Door), port, "openInt", true);
            Set(typeof(Thing), port, "rotationInt", Rot4.East);
            map.thingGrid.ThingsListAtFast(edge).Add(port);
            Check(Exit(out var portExit) && portExit.kind == PersonnelAccessKind.DockingPort
                && Land(edge, out var portLanding) && portLanding.kind == PersonnelAccessKind.DockingPort,
                "open docking port facing vacuum takes precedence over the supporting deck edge");
        }
        finally
        {
            reachPatch.UnpatchAll(reachPatch.Id);
            TerrainDefOf.Space = previousSpace;
            DeltaVDefOf.DeltaV_Void = previousVoid;
            Find.Maps.Remove(map);
        }
    }

    static void CheckPawnSpaceflight(UniverseManager universe)
    {
        if (DefDatabase<ThingDef>.GetNamedSilentFail("DeltaV_PawnSpaceflightProxy") == null)
        {
            var proxy = TestBuildingDef("DeltaV_PawnSpaceflightProxy");
            proxy.comps.Add(new CompProperties_SpaceProjectile { hasMap = true });
            DefDatabase<ThingDef>.Add(proxy);
        }
        var foundation = new DriveSubject(41, 77, DriveSubjectKind.Foundation);
        var shuttle = new DriveSubject(42, 77, DriveSubjectKind.Shuttle);
        var personnel = new DriveSubject(43, 77, DriveSubjectKind.Personnel);
        Check(foundation != shuttle && foundation != personnel && shuttle != personnel,
            "drive subjects separate foundation, shuttle and personnel with the same numeric key");
        Check(personnel.InContainer(99).kind == DriveSubjectKind.Personnel
            && personnel.InContainer(99).objectId == 99,
            "personnel drive identity survives container rebinding");
        Check(personnel.personnel && !personnel.shuttle && personnel.ToString() == "pawn:77",
            "personnel drive identity reports its explicit kind");

        var persistentPawn = (Pawn)Raw(typeof(Pawn));
        persistentPawn.def = (ThingDef)Raw(typeof(ThingDef));
        persistentPawn.def.defName = "persistentPersonnelShip";
        persistentPawn.thingIDNumber = 65001;
        persistentPawn.health = (Pawn_HealthTracker)Raw(typeof(Pawn_HealthTracker));
        Set(persistentPawn.health, "healthState", PawnHealthState.Mobile);
        var persistentHolder = new CompPawnFleetCommand { parent = persistentPawn };
        Set(typeof(ThingWithComps), persistentPawn, "comps", new System.Collections.Generic.List<ThingComp>
            { persistentHolder });
        PawnSpaceflightShip persistentVessel = persistentHolder.Vessel;
        Check(ReferenceEquals(persistentVessel, persistentHolder.Vessel)
            && persistentVessel.Identity == new DriveSubject(0, 65001, DriveSubjectKind.Personnel)
            && !persistentVessel.HasActiveRepresentation,
            "a Pawn identity comp retains one parked personnel ShipBase without activating simulation");
        Check(typeof(CompPawnFleetCommand).GetField("spaceflightActive", Private) == null
            && typeof(CompPawnFleetCommand).GetField("flightSnapshot", Private) == null
            && typeof(CompPawnFleetCommand).GetField("deploymentPending", Private) == null,
            "the Pawn comp holds ship identity independently of the flight representation");
        Check(typeof(MapSpaceObject).GetField("personnelSnapshot", Private) != null
            && typeof(MapSpaceObject).GetField("personnelShip", Private) == null,
            "MapSpaceObject retains the existing flight snapshot but not a second personnel ShipBase");

        CompPawnFleetCommand Follower(int id)
        {
            var member = (Pawn)Raw(typeof(Pawn));
            member.def = persistentPawn.def;
            member.thingIDNumber = id;
            member.Name = new NameSingle("Follower" + id);
            member.inventory = new Pawn_InventoryTracker(member);
            member.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
            member.health = (Pawn_HealthTracker)Raw(typeof(Pawn_HealthTracker));
            Set(member.health, "healthState", PawnHealthState.Mobile);
            var holder = new CompPawnFleetCommand { parent = member };
            Set(typeof(ThingWithComps), member, "comps", new System.Collections.Generic.List<ThingComp> { holder });
            holder.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            return holder;
        }
        var lamp = Follower(65002);
        var jack = Follower(65003);
        DriveSubject lampId = new DriveSubject(0, 65002, DriveSubjectKind.Personnel);
        DriveSubject jackId = new DriveSubject(0, 65003, DriveSubjectKind.Personnel);
        persistentHolder.command.members = new System.Collections.Generic.List<FleetMemberLink>();
        persistentHolder.command.members.Add(new FleetMemberLink(lampId, 2));
        persistentHolder.command.members.Add(new FleetMemberLink(jackId, 3));
        var editor = new Dialog_CombatStrategy(jack.Vessel);
        Check(ReferenceEquals(AccessTools.Field(typeof(Dialog_CombatStrategy), "owner").GetValue(editor), jack.Vessel),
            "the strategy editor keeps the selected parked personnel identity");
        var oldFactions = Find.World.factionManager;
        var player = (Faction)Raw(typeof(Faction));
        Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
        Set(Find.World.factionManager, "ofPlayer", player);
        var followers = new[] { lamp, jack };
        var frames = followers.Select(h => new MapSpaceObject(h.Pawn.thingIDNumber,
            TestMap(h.Pawn.thingIDNumber, 1), new SpacePose(Vector3.forward, 0f))).ToArray();
        Map host = TestMap(65004);
        try
        {
            foreach (var pair in followers.Zip(frames))
            {
                var pawn = pair.First.Pawn;
                InitializeScalePocketTile(pair.Second.map);
                Set(typeof(Thing), pawn, "factionInt", player);
                Set(typeof(Thing), pawn, "positionInt", IntVec3.Zero);
                Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(host));
                pair.Second.SetPersonnel(pawn, null);
                universe.RegisterObject(pair.Second);
                Check(!pair.Second.Ships.Any() && !pair.First.Vessel.HasActiveRepresentation,
                    "a published frame referencing a Pawn still aboard does not activate its ship");
            }
            for (int release = 0; release < 2; release++)
            {
                foreach (var pair in followers.Zip(frames))
                {
                    var ship = pair.First.Vessel;
                    universe.Controls.PrepareNonFoundationLaunch(ship, automatic: true);
                    Set(typeof(Thing), ship.pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(pair.Second.map));
                    Check(pair.Second.Ships.Single() == ship && ship.HasActiveRepresentation
                        && pair.Second.PersonnelSnapshot.sources.Count == 0 && !ship.BuildThrusters().Any(),
                        "a spawned Pawn resolves its own ship even with no recorded equipment or thrust");
                    universe.Controls.NotifyRepresentationReady(pair.Second);
                    Check(universe.Controls.ExistingFor(ship)?.OwnerId == ship.Identity,
                        "the representation-ready path binds a distinct controller for each Pawn");
                }
                if (release == 0) CheckPersonnelCombatSelection(universe, lamp.Vessel, jack.Vessel, frames[0], frames[1]);
                universe.Projectiles.RebuildPersonnelProxies();
                universe.Projectiles.RebuildPersonnelProxies();
                foreach (var pair in followers.Zip(frames))
                {
                    var ship = pair.First.Vessel;
                    Check(universe.Projectiles.HasPersonnelProxy(pair.Second, ship.pawn)
                        && CollisionValid(CollisionView(pair.Second)) && !ship.HardDockingExecutor.ValidFor(pair.Second),
                        "a zero-thrust Pawn remains hittable while powered boarding is unavailable");
                }
                foreach (var pair in followers.Zip(frames))
                {
                    var ship = pair.First.Vessel;
                    Set(typeof(Thing), ship.pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(host));
                    ship.NotifyLanded();
                    Check(!ship.HasActiveRepresentation && !pair.Second.Ships.Any()
                        && universe.Controls.ExistingFor(ship) == null && ship.Control.task == PlayerAutoTaskKind.Fleet
                        && ship.Control.controlMode == ShipControlMode.Automatic
                        && ship.Combat.fireControlMode == ShipFireControlMode.Automatic,
                        $"personnel follower {ship.Identity} retains Fleet after launch and return {release + 1}");
                }
                universe.Projectiles.RebuildPersonnelProxies();
                Check(frames.All(frame => !universe.Projectiles.HasPersonnelProxy(frame)),
                    "returning to the host releases both passive collision proxies");
            }
        }
        finally
        {
            foreach (var frame in frames) universe.UnregisterObject(frame);
            Find.Maps.Remove(host);
            foreach (var frame in frames.Reverse()) Find.Maps.Remove(frame.map);
            Find.World.factionManager = oldFactions;
        }
        Check(persistentHolder.command.members.Select(link => link.Subject)
                .SequenceEqual(new[] { lampId, jackId })
            && typeof(CompPawnFleetCommand).GetMethod("PostSpawnSetup")?.DeclaringType
                != typeof(CompPawnFleetCommand)
            && typeof(CompPawnFleetCommand).GetMethod("PostDeSpawn")?.DeclaringType
                != typeof(CompPawnFleetCommand)
            && !CollisionCalls(typeof(ShipControlService).GetMethod("DeactivateRepresentation",
                    BindingFlags.Instance | BindingFlags.NonPublic))
                .Any(method => method.Name is "NotifySubjectChanged" or "RebuildAndValidate"),
            "loading and personnel representation changes cannot rebuild away sibling fleet links");

        var obj = new SpaceObject(500, new SpacePose())
            { baseTag = SpaceObjectTag.Container | SpaceObjectTag.Personnel | SpaceObjectTag.Scattered };
        PropertyInfo targetTag = typeof(SpaceObject).GetProperty("InterceptionTargetTag",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check((SpaceObjectTag)targetTag.GetValue(obj) == 0 && !obj.InterceptionEligible,
            "a personnel tag alone does not create a live interception body");
        Check(ShipBase.Invalid.RolesIn(null) == (SpaceObjectTag.Ship | SpaceObjectTag.Foundation)
            && new ShuttleShip(null).RolesIn(null) == (SpaceObjectTag.Ship | SpaceObjectTag.Shuttle)
            && new PawnSpaceflightShip(null).RolesIn(null) == (SpaceObjectTag.Ship | SpaceObjectTag.Personnel),
            "every hull returns the overall Ship role plus its own class role");
        Check(SpaceObject.IsVesselRole(ShipBase.Invalid.RolesIn(null))
            && SpaceObject.IsVesselRole(SpaceObjectTag.Ship | SpaceObjectTag.Shuttle)
            && !SpaceObject.IsVesselRole(SpaceObjectTag.Ship | SpaceObjectTag.Personnel)
            && !SpaceObject.IsVesselRole(SpaceObjectTag.Container) && obj.PersonnelOnly,
            "ship weapons only lock the integrated or foundation vessel roles");
        var pdProperties = new CompProperties_SpaceWeapon();
        var pdWeapon = new CompSpaceWeapon();
        Check(pdProperties.defaultAutoTargets == SpaceObjectTag.Foundation
            && pdWeapon.autoTargets == SpaceObjectTag.Foundation, "unspecified space guns default to large ships");
        Check(typeof(SpaceObject).Assembly.GetType("DeltaV.Dialog_PointDefenseTargets")
                ?.GetField("personnel", BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "automatic target selection offers personnel");

        Check(universe.TractorLinks != null && universe.Personnel != null,
            "grapple and personnel transition services are universe-instance state");
        Check(CollisionCalls(AccessTools.Method(typeof(ShipAutopilot), "Step"))
                .Any(method => method.DeclaringType == typeof(TractorLinkService)
                    && method.Name == "HasOperatorForce"),
            "autopilot yields its drive output while a maintained grapple supplies operator force");
        Check(typeof(TractorLinkService).GetMethod("MaintainDockingLink",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(TractorLinkService).GetMethod("DockingAttached",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && CollisionCalls(AccessTools.Method(typeof(HardDockingService), "Tick"))
                .Any(method => method.Name == "MaintainDockingLink"),
            "hard docking owns a persistent light-link capture instead of synthesizing held fire");
        Check(universe.HardDocking != null
            && typeof(ShipBase).GetProperty("HardDockingExecutor",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "shuttle and personnel expose one universe-instance hard-docking executor contract");
        Check(typeof(CompPawnGrapple).GetInterface(nameof(ISpaceWeaponFireGate)) != null
            && typeof(CompPawnGrapple).GetInterface(nameof(ISpaceWeaponLaunch)) != null,
            "personal grapple is a manual space-weapon capability instead of an independent gizmo flow");
        Type access = typeof(UniverseManager).Assembly.GetType("DeltaV.PersonnelAccess");
        Check(access?.GetMethod("TryResolveExit", BindingFlags.Static | BindingFlags.NonPublic) != null
            && access.GetMethod("TryResolveLanding", BindingFlags.Static | BindingFlags.NonPublic) != null
            && access.GetMethod("TryFindLandingNear", BindingFlags.Static | BindingFlags.NonPublic) == null,
            "personnel egress and exact-cell landing use the shared on-demand access resolver without a near fallback");
        MethodInfo shellPicker = typeof(ShellPicking).GetMethod("ShellAtFramePoint",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(UniverseManager), typeof(Map), typeof(Vector3),
                typeof(Func<Map, IntVec3, bool>) }, null);
        Check(shellPicker != null,
            "shell picking accepts an on-demand hidden-cell predicate for empty moon-pool terrain");
        TerrainDef previousMoon = (TerrainDef)AccessTools.Field(typeof(MoonPoolUtility), "moonPoolDef").GetValue(null);
        Map moonMap = TestMap(65010);
        moonMap.mapPawns = new MapPawns(moonMap);
        var moon = (TerrainDef)Raw(typeof(TerrainDef));
        moon.defName = "pawnSpaceflightEmptyMoonPool";
        moon.passability = Traversability.Standable;
        IntVec3 moonCell = new IntVec3(2, 0, 2);
        moonMap.terrainGrid.topGrid[moonMap.cellIndices.CellToIndex(moonCell)] = moon;
        AccessTools.Field(typeof(MoonPoolUtility), "moonPoolDef").SetValue(null, moon);
        var walkablePatch = new Harmony("DeltaV.Regression.PawnSpaceflightWalkable");
        walkablePatch.Patch(AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Walkable),
            new[] { typeof(IntVec3), typeof(Map) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(PawnSpaceflightWalkable)));
        try
        {
            object[] landingArgs = { moonMap, moonCell, null };
            Check(moonMap.thingGrid.ThingsListAtFast(moonCell).Count == 0
                && (bool)access.GetMethod("TryResolveLanding", BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, landingArgs),
                "an empty moon-pool terrain cell resolves as an exact personnel landing target");
            CheckAsteroidPersonnelAccess();
        }
        finally
        {
            walkablePatch.UnpatchAll(walkablePatch.Id);
            AccessTools.Field(typeof(MoonPoolUtility), "moonPoolDef").SetValue(null, previousMoon);
            Find.Maps.Remove(moonMap);
        }
        Check(typeof(SpaceProjectileService).GetMethod("AdoptHardDocker",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(SpaceProjectileService).GetMethod("ReleaseHardDocker",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "collision-completed hard docking keeps the common projectile work item");
        Type executor = typeof(UniverseManager).Assembly.GetType("DeltaV.IHardDockingExecutor");
        MethodInfo navigateToReference = typeof(ShipAutopilot).GetMethod("NavigateToReference",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Type autopilotFlight = typeof(ShipAutopilot).GetNestedType("Flight", BindingFlags.NonPublic);
        Check(executor?.GetProperty("Completion") != null
            && executor.GetProperty("RequiresAvoidanceDisabled") != null
            && executor.GetProperty("CaptureTether") != null
            && executor.GetProperty("ArrivalVelocityTolerance") != null
            && executor.GetProperty("ArrivalApproachSpeed") != null
            && executor.GetMethod("TryResolveTarget") != null
            && new[] { "arrivalVelocityTolerance", "arrivalApproachSpeed" }.All(name =>
                navigateToReference?.GetParameters().Any(parameter =>
                    parameter.Name == name && parameter.ParameterType == typeof(float)) == true)
            && autopilotFlight?.GetField("arrivalVelocityTolerance",
                BindingFlags.Instance | BindingFlags.Public) != null
            && autopilotFlight.GetField("arrivalApproachSpeed",
                BindingFlags.Instance | BindingFlags.Public) != null,
            "hard docking shares targeting and cancellation while executors select collision or arrival completion");
        MethodInfo autopilotStep = AccessTools.Method(typeof(ShipAutopilot), "Step");
        Check(CollisionCalls(autopilotStep).Any(method => method.DeclaringType
                == typeof(LandingApproachController) && method.Name == "ApplyMotionContract")
            && autopilotFlight.GetField("arrivalGate",
                BindingFlags.Instance | BindingFlags.Public) == null,
            "reference navigation consumes the common EVA/personnel motion contract without an arrival gate");
        Type hardDockOperation = typeof(HardDockingService).GetNestedType("Operation",
            BindingFlags.NonPublic);
        InterfaceMapping personnelExecutorMap = typeof(PawnSpaceflightShip).GetInterfaceMap(typeof(IHardDockingExecutor));
        MethodInfo ExecutorTarget(string name) => personnelExecutorMap.TargetMethods[
            Array.FindIndex(personnelExecutorMap.InterfaceMethods, method => method.Name == name)];
        Check(hardDockOperation?.GetField("captureEstablished",
                BindingFlags.Instance | BindingFlags.NonPublic) == null
            && typeof(HardDockingService).GetMethod("CaptureGate", BindingFlags.Static | BindingFlags.NonPublic) == null
            && CollisionCalls(typeof(HardDockingService).GetMethod("EngageArrival",
                BindingFlags.Instance | BindingFlags.NonPublic)).All(method => method.Name != "get_captureEstablished")
            && CollisionCalls(typeof(HardDockingService).GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic))
                .Any(method => method.Name == "MaintainDockingLink")
            && CollisionCalls(typeof(HardDockingService).GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic))
                .Any(method => method.Name == "IsFollowing")
            && CollisionCalls(typeof(FleetAutomaticExecution).GetMethod("Apply",
                    BindingFlags.Static | BindingFlags.NonPublic))
                .Any(method => method.Name == "IsActive")
            && CollisionCalls(typeof(ShipControlService).GetMethod("DecideFleetFollower",
                    BindingFlags.Instance | BindingFlags.NonPublic))
                .Any(method => method.Name == "IsActive")
            && !CollisionCalls(ExecutorTarget("ValidFor")).Any(method => method.Name == "GrappleFor")
            && !CollisionCalls(ExecutorTarget("BlockReasonKey")).Any(method => method.Name == "GrappleFor"),
            "arrival docking owns its navigation reference and outranks fleet motion even without a tether");
        FieldInfo defaultArrivalTolerance = typeof(ShipAutopilot).GetField(
            "DefaultArrivalVelocityTolerance", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo personnelArrivalTolerance = typeof(PawnSpaceflightShip).GetField(
            "BoardingArrivalVelocityTolerance", BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo engageArrival = typeof(HardDockingService).GetMethod("EngageArrival",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(defaultArrivalTolerance?.GetRawConstantValue() is float defaultTolerance
            && Math.Abs(defaultTolerance - 0.15f) < 0.0001f
            && personnelArrivalTolerance?.GetRawConstantValue() is float personnelTolerance
            && Math.Abs(personnelTolerance - 2f) < 0.0001f
            && CollisionCalls(engageArrival).Any(method => method.Name == "get_ArrivalVelocityTolerance"),
            "personnel arrival accepts limited relative speed without widening ordinary navigation tolerance");
        FieldInfo personnelApproachSpeed = typeof(PawnSpaceflightShip).GetField(
            "BoardingApproachSpeed", BindingFlags.Static | BindingFlags.NonPublic);
        Check(personnelApproachSpeed?.GetRawConstantValue() is float approachSpeed
            && Math.Abs(approachSpeed - 1.5f) < 0.0001f
            && CollisionCalls(engageArrival).Any(method => method.Name == "get_ArrivalApproachSpeed")
            && typeof(GuidanceRequest).GetField("arrivalVelocity") != null,
            "personnel hard docking supplies a real pass-through velocity target to shared guidance");
        var pawnFlightXml = System.Xml.Linq.XDocument.Load(
            "1.6/Defs/SpaceCombat/DeltaV_PawnSpaceflight.xml");
        Check(Math.Abs(CompPawnGrapple.Range - 32f) < 0.001f
            && (float)pawnFlightXml.Descendants("range").Single() == 32f
            && (float)pawnFlightXml.Descendants("laserRange").Single() == 32f,
            "personnel grapple logic, weapon range, and beam reach share the 32-cell contract");
        Check(TractorLinkService.DockingPulling(true, 20f, 2f, 4f)
            && !TractorLinkService.DockingPulling(true, .7f, 1.5f, 4f)
            && !TractorLinkService.DockingPulling(false, 1.2f, 1.5f, 4f)
            && TractorLinkService.DockingPulling(false, 1.6f, 1.5f, 4f),
            "docking tether pulls at range, slackens for braking, and retensions with hysteresis");
        Type projectileRecord = typeof(SpaceProjectileService).GetNestedType("Projectile",
            BindingFlags.NonPublic);
        Check(projectileRecord?.GetField("personnelProxy",
                BindingFlags.Instance | BindingFlags.Public) != null
            && projectileRecord.GetField("hardDockingActive",
                BindingFlags.Instance | BindingFlags.Public) != null
            && typeof(SpaceProjectileService).GetMethod("EnsurePersonnelProxy",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(SpaceProjectileService).GetMethod("RebuildPersonnelProxies",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "mapped personnel keep one runtime projectile proxy separate from hard-docking activation");
        Check(projectileRecord.GetField("nativeProjectile", BindingFlags.Instance | BindingFlags.Public) != null
            && typeof(SpaceProjectileService).GetMethod("TryCapturePendingNativeProjectile",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(SpaceCollision.SweptBody).GetField("onStructureImpact") != null
            && typeof(AbstractThing).GetMethod("HandoffTransient",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "real Pawn projectiles are held as transient payloads and replayed through confirmed structure contact");
        var personalRound = new SpaceObject(65011, new SpacePose())
        {
            baseTag = SpaceObjectTag.Projectile,
            Payload = new AbstractProjectile()
        };
        Check(!personalRound.InterceptionEligible
            && personalRound.InterceptionTargetTag == SpaceObjectTag.Projectile,
            "personnel weapon rounds remain projectiles for collision but are intentionally excluded from point defense");
        Check(typeof(UniverseManager).Assembly.GetType("DeltaV.PawnSpaceWeaponProfile") == null
            && typeof(UniverseManager).Assembly.GetType("DeltaV.PawnSpaceWeaponBridge") != null,
            "personnel primary fire uses the real Verb bridge without the removed virtual weapon profile");
        Type weaponBridge = typeof(UniverseManager).Assembly.GetType("DeltaV.PawnSpaceWeaponBridge");
        MethodInfo tryPersonalFire = weaponBridge.GetMethod("TryFire",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo supportsCapturedProjectile = weaponBridge.GetMethod("SupportsCapturedProjectile",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo handlePersonnelVolley = typeof(PawnSpaceflightShip).GetMethod(
            "HandleVolley", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo aimAutomaticBody = typeof(PawnSpaceflightShip).GetMethod(
            "AimAutomaticBody", BindingFlags.Instance | BindingFlags.NonPublic);
        Check(handlePersonnelVolley != null
            && CollisionCalls(handlePersonnelVolley).Any(method => method.Name == "TryResolve")
            && CollisionCalls(handlePersonnelVolley).Any(method => method.Name == "UniverseToMapPoint")
            && CollisionCalls(handlePersonnelVolley).Any(method => method.Name == "AimAutomaticBody")
            && CollisionCalls(handlePersonnelVolley).Any(method => method.Name == "AimPersonalWeapon")
            && CollisionCalls(handlePersonnelVolley).Any(method => method.Name == "TryFire"),
            "personnel coordinated volleys resolve the common target intent, turn the body, aim the real weapon and fire through its Verb bridge");
        Check(aimAutomaticBody != null
            && CollisionCalls(aimAutomaticBody).Any(method => method.Name == "SelectMapFacing")
            && CollisionCalls(aimAutomaticBody).Any(method => method.Name == "ApplyFacing")
            && CollisionCalls(aimAutomaticBody).Any(method => method.Name == "get_TicksGame"),
            "automatic personnel aim reuses arcade four-way facing without reading the focused camera");
        foreach (Rot4 facing in Rot4.AllRotations)
        {
            Vector2 direction = SpaceTransform.Rotate(Vector2.right,
                ShipOrientation.AngleFromRot4(facing));
            Check(ArcadeShipAimHandler.SelectMapFacing(Rot4.North, direction) == facing
                    && ArcadeShipAimHandler.SelectMapFacing(facing, direction) == facing,
                "map-local automatic personnel facing is correct and stable: " + facing.AsInt);
        }
        Check(new PawnSpaceflightShip(null)
                .SupportsFireControlMode(ShipFireControlMode.Automatic),
            "personnel expose automatic fire control through the common ship contract");
        Check(typeof(PawnSpaceflightShip).GetProperty("WeaponAimDirection",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && CollisionCalls(tryPersonalFire).Any(method => method.Name == "AimPersonalWeapon")
            && CollisionCalls(tryPersonalFire).Any(method => method.Name == "get_Position")
            && CollisionCalls(tryPersonalFire).Any(method => method.DeclaringType == typeof(ShipFireSafety)
                && method.Name == "ClearAutomaticAllies")
            && RangeFeedsOnlyNativeAuthorization(tryPersonalFire),
            "personnel fire keeps universe aim separate and applies ship-level automatic fire safety before the real Verb");
        MethodInfo notifyAim = typeof(ShipBase).GetMethod("NotifyManualAim",
            BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo aimPersonalWeapon = typeof(PawnSpaceflightShip).GetMethod("AimPersonalWeapon",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(notifyAim != null
            && CollisionCalls(AccessTools.Method(typeof(ShipAimHandler), nameof(ShipAimHandler.Aim)))
                .Any(method => method.Name == "NotifyManualAim")
            && aimPersonalWeapon != null
            && !CollisionCalls(aimPersonalWeapon).Any(method => method.Name == "set_Rotation"),
            "manual aim refreshes the saved personnel weapon direction without overriding arcade body facing");
        Type pawnPatches = typeof(UniverseManager).Assembly.GetType("DeltaV.PawnSpaceflightPatches");
        MethodInfo aimControlsFacing = pawnPatches?.GetMethod("AimControlsFacing",
            BindingFlags.Static | BindingFlags.NonPublic);
        Type rotationPatch = typeof(UniverseManager).Assembly.GetType("DeltaV.Patch_PawnSpaceflight_Rotation");
        MethodInfo rotationPrefix = rotationPatch?.GetMethod("Prefix",
            BindingFlags.Static | BindingFlags.NonPublic);
        Type autoUndraftPatch = typeof(UniverseManager).Assembly.GetType(
            "DeltaV.Patch_PawnSpaceflight_AutoUndraft");
        MethodInfo autoUndraftPrefix = autoUndraftPatch?.GetMethod("Prefix",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo notifySpaceflightEntered = typeof(PawnSpaceflightShip).GetMethod(
            "NotifySpaceflightEntered", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo promotePersonnel = typeof(PawnSpaceflightService).GetMethod("Promote",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(aimControlsFacing != null
            && CollisionCalls(aimControlsFacing).Any(method => method.Name == "ManualAimOwner")
            && CollisionCalls(aimControlsFacing).Any(method => method.Name == "get_AutomaticAimControlsFacing")
            && rotationPrefix != null
            && CollisionCalls(rotationPrefix).Any(method => method.Name == "AimControlsFacing"),
            "manual sessions and current-tick automatic aim suppress only the vanilla drafted-pawn rotation fallback");
        var automaticFacingAuthority = new PawnSpaceflightShip(null);
        Set(automaticFacingAuthority, "automaticAimFacingTick", Find.TickManager.TicksGame);
        Check(automaticFacingAuthority.AutomaticAimControlsFacing,
            "automatic personnel aim owns body facing during the consumed command tick");
        Set(automaticFacingAuthority, "automaticAimFacingTick", Find.TickManager.TicksGame - 1);
        Check(!automaticFacingAuthority.AutomaticAimControlsFacing,
            "automatic personnel body-facing authority expires after the command tick");
        Check(autoUndraftPrefix != null
            && CollisionCalls(autoUndraftPrefix).Any(method => method.Name == "Locked")
            && notifySpaceflightEntered != null
            && CollisionCalls(notifySpaceflightEntered).Any(method => method.Name == "set_Drafted")
            && CollisionCalls(promotePersonnel).Any(method => method.Name == "NotifySpaceflightEntered")
            && CollisionCalls(typeof(PawnSpaceflightShip).GetMethod("NotifyManualControlEntered"))
                .Any(method => method.Name == "NotifySpaceflightEntered"),
            "all personnel promotions draft once while active flight suppresses only vanilla idle auto-undraft");
        Check(typeof(SpaceAimController).GetMethod("TracePersonnelAimGate",
                BindingFlags.Instance | BindingFlags.NonPublic) == null
            && typeof(ArcadeShipAimHandler).GetMethod("TracePersonnelAim",
                BindingFlags.Instance | BindingFlags.NonPublic) == null
            && typeof(PawnSpaceflightShip).GetMethod("TraceWeaponDraw",
                BindingFlags.Instance | BindingFlags.NonPublic) == null,
            "resolved personnel aim diagnostics leave no temporary per-frame trace state");
        var sprayProjectile = (ThingDef)Raw(typeof(ThingDef));
        sprayProjectile.defName = "pawnSpaceflightSprayProjectile";
        sprayProjectile.projectile = (ProjectileProperties)Raw(typeof(ProjectileProperties));
        var sprayVerb = new Verb_ArcSprayProjectile
        {
            verbProps = new VerbProperties { defaultProjectile = sprayProjectile }
        };
        Check(supportsCapturedProjectile != null
            && (bool)supportsCapturedProjectile.Invoke(null, new object[] { sprayVerb })
            && CollisionCalls(tryPersonalFire).Any(method => method.Name == "SupportsCapturedProjectile")
            && CollisionCalls(typeof(SpaceProjectileService).GetMethod("RegisterNativeLaunch",
                BindingFlags.Instance | BindingFlags.NonPublic)).Any(method => method.Name == "IsSpacePrimaryVerb"),
            "projectile-emitting spray Verbs use the same captured native-projectile bridge");
        MethodInfo tryVerbAimAngle = weaponBridge.GetMethod("TryAimAngle",
            BindingFlags.Static | BindingFlags.NonPublic, null,
            new[] { typeof(Verb), typeof(float).MakeByRefType() }, null);
        MethodInfo tryEquipmentAimAngle = weaponBridge.GetMethod("TryAimAngle",
            BindingFlags.Static | BindingFlags.NonPublic, null,
            new[] { typeof(Thing), typeof(float).MakeByRefType() }, null);
        MethodInfo tryAimPose = weaponBridge.GetMethod("TryAimPose",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo reorientDrawReach = weaponBridge.GetMethod("ReorientDrawReach",
            BindingFlags.Static | BindingFlags.NonPublic);
        Type aimAnglePatch = typeof(UniverseManager).Assembly.GetType(
            "DeltaV.Patch_PawnSpaceWeapon_AimAngleOverride");
        var aimGetters = (aimAnglePatch?.GetMethod("TargetMethods",
            BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null)
            as System.Collections.IEnumerable)?.Cast<MethodBase>().ToList();
        bool HasAimGetter(MethodBase expected) => expected != null && aimGetters?.Any(method =>
            method.Module == expected.Module && method.MetadataToken == expected.MetadataToken) == true;
        Check(tryVerbAimAngle != null && tryEquipmentAimAngle != null
            && HasAimGetter(AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.AimAngleOverride)))
            && HasAimGetter(AccessTools.PropertyGetter(typeof(Verb_Spray), nameof(Verb.AimAngleOverride)))
            && aimGetters.GroupBy(method => (method.Module, method.MetadataToken))
                .All(group => group.Count() == 1),
            "base and overriding Verb aim getters are patched once and read the saved personnel universe aim");
        Type drawAimPatch = typeof(UniverseManager).Assembly.GetType(
            "DeltaV.Patch_PawnSpaceWeapon_DrawEquipmentAiming");
        MethodInfo drawAimPrefix = drawAimPatch?.GetMethod("Prefix",
            BindingFlags.Static | BindingFlags.NonPublic);
        CustomAttributeData drawPriority = drawAimPrefix?.CustomAttributes
            .FirstOrDefault(attribute => attribute.AttributeType == typeof(HarmonyPriority));
        Check(tryAimPose != null
            && drawAimPrefix?.GetParameters().Any(parameter => parameter.Name == "drawLoc"
                && parameter.ParameterType == typeof(Vector3).MakeByRefType()) == true
            && drawAimPrefix.GetParameters().Any(parameter => parameter.Name == "aimAngle"
                && parameter.ParameterType == typeof(float).MakeByRefType()) == true
            && CollisionCalls(drawAimPrefix).Any(method => method.Name == "TryAimPose")
            && drawPriority?.ConstructorArguments.Count == 1
            && (int)drawPriority.ConstructorArguments[0].Value == Priority.Last,
            "the last final-equipment-draw prefix restores saved personnel aim and placement after replacement renderers");
        Vector3 correctedReach = reorientDrawReach == null ? Vector3.zero
            : (Vector3)reorientDrawReach.Invoke(null,
                new object[] { new Vector3(0.15f, 8.25f, 0.2f), 0f, 90f, 0.4f });
        Check(Mathf.Abs(correctedReach.x - 0.55f) < 0.0001f
            && Mathf.Abs(correctedReach.y - 8.25f) < 0.0001f
            && Mathf.Abs(correctedReach.z + 0.2f) < 0.0001f,
            "degenerate north reach rotates toward universe aim while height and residual offsets stay unchanged");
        MethodInfo captureNativeProjectile = typeof(SpaceProjectileService).GetMethod("TryCapturePendingNativeProjectile",
            BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo retireNativeProjectile = typeof(SpaceProjectileService).GetMethod("RetireNativeProjectile",
            BindingFlags.Static | BindingFlags.NonPublic);
        Type burstCompletedPatch = typeof(UniverseManager).Assembly.GetType("DeltaV.Patch_NativeSpaceWeapon_BurstCompleted");
        MethodInfo burstCompletedPostfix = burstCompletedPatch?.GetMethod("Postfix",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check(captureNativeProjectile != null && retireNativeProjectile != null && burstCompletedPostfix != null
            && CollisionCalls(tryPersonalFire).Any(method => method.Name == "CancelNativeFire")
            && CollisionCalls(captureNativeProjectile).Any(method => method.Name == "RetireNativeProjectile")
            && CollisionCalls(retireNativeProjectile).Any(method => method.Name == nameof(Thing.Destroy))
            && CollisionCalls(burstCompletedPostfix).Any(method => method.Name == "CompleteNativeBurst"),
            "a personnel shot that fails to start, is unauthorized or ends its burst leaves no local projectile or firing authorization behind");
        Type launchPatch = typeof(UniverseManager).Assembly.GetType("DeltaV.Patch_NativeSpaceProjectile_Launch");
        var launchTargets = (launchPatch?.GetMethod("TargetMethods",
            BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null)
            as System.Collections.IEnumerable)?.Cast<MethodBase>().ToList();
        Check(launchTargets?.Any(method => method.DeclaringType == typeof(Projectile)
                && method.Name == nameof(Projectile.Launch)) == true
            && burstCompletedPatch?.GetMethod("TargetMethod", BindingFlags.Static | BindingFlags.NonPublic)
                ?.Invoke(null, null) is MethodBase burstMethod
            && burstMethod.DeclaringType == typeof(Verb),
            "the unified native fire Harmony targets resolve against the production game assemblies");
        Type targetView = typeof(SpaceCollision).GetNestedType("TargetView",
            BindingFlags.NonPublic);
        Check(targetView?.GetField("requiresPersonnelProxy",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && targetView.GetMethod("ApplyResolvedDamage",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "personnel interception requires the proxy and forwards resolved damage to the real Pawn");
        FieldInfo diagonal = typeof(PawnSpaceflightSnapshot).GetField("DiagonalThrusters",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check(diagonal?.GetValue(null) is Array layout && layout.Length == 4
            && typeof(PawnSpaceflightSnapshot).GetField("CardinalDirections",
                BindingFlags.Static | BindingFlags.NonPublic) == null,
            "personnel propulsion uses the EVA four-corner diagonal layout");
        MethodInfo eligibility = typeof(PawnSpaceflightSnapshot).GetMethod("Eligibility",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo mobilityApparel = typeof(PawnSpaceflightSnapshot).GetMethod("IsMobilityApparel",
            BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo canMove = typeof(PawnSpaceflightSnapshot).GetMethod("CanMove",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(typeof(DefModExtension_PawnSpaceflight).GetField("requiredForFlight") == null
            && typeof(PawnSpaceflightSnapshot).GetField("BaseFlightThrust",
                BindingFlags.Static | BindingFlags.NonPublic)?.GetRawConstantValue() is float baseThrust
            && Math.Abs(baseThrust - 800f) < 0.001f
            && mobilityApparel != null
            && CollisionCalls(mobilityApparel).Any(method => method.DeclaringType == typeof(VacuumUtility)
                && method.Name == nameof(VacuumUtility.IsProtectiveApparel))
            && eligibility != null
            && !CollisionCalls(eligibility).Any(method => method.Name == "get_HarmedByVacuum")
            && canMove != null
            && !CollisionCalls(canMove).Any(method => method.Name == "get_HarmedByVacuum"),
            "torso protective apparel grants one base mobility source while vacuum risk remains separate from promotion and movement");
        Check(typeof(SpaceScatterService).GetMethod("PersonnelReleaseWarning",
                BindingFlags.Static | BindingFlags.NonPublic) != null,
            "active personnel egress evaluates mobility and vacuum warnings only from the click path");
        MethodInfo activateLoadedFocus = typeof(UniverseManager).GetMethod("ActivateLoadedFocus",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(activateLoadedFocus != null
            && CollisionCalls(activateLoadedFocus).Any(method => method.Name == "ActivateFocusedVessel")
            && CollisionCalls(typeof(UniverseManager).GetMethod(nameof(UniverseManager.LoadedGame)))
                .Any(method => method.Name == "QueueFrameAction"),
            "load completion reapplies the ordinary focused-vessel manual control and fire-control policy");
        MethodInfo focusSetterPostfix = AccessTools.Method(typeof(Patch_Game_CurrentMapFocus), "Postfix");
        Check(focusSetterPostfix != null
            && CollisionCalls(focusSetterPostfix).Any(method => method.Name == "ActivateFocusedVessel")
            && !CollisionCalls(typeof(UniverseManager).GetMethod(nameof(UniverseManager.SetFocused)))
                .Any(method => method.Name == "ActivateFocusedVessel"),
            "every map switch applies the focused-vessel rule once, from the CurrentMap setter postfix");
        MethodInfo bilateral = typeof(ShipPhysics).GetMethod("ApplyTractorImpulse",
            BindingFlags.Static | BindingFlags.NonPublic, null,
            new[] { typeof(SpaceObject), typeof(UnityEngine.Vector2), typeof(SpaceObject),
                typeof(UnityEngine.Vector2), typeof(float), typeof(bool) }, null);
        Check(bilateral != null,
            "shared tractor impulse exposes explicit movable-target policy for grapples and fixed anchors");
        Type lightEmitter = typeof(UniverseManager).Assembly.GetType("DeltaV.ILightTractorEmitter");
        Check(lightEmitter != null && lightEmitter.IsAssignableFrom(typeof(CompPawnGrapple))
            && lightEmitter.IsAssignableFrom(typeof(CompCargoTractor)),
            "pawn grapples and EVA cargo grapples share the bilateral light-link capability");
        Check(typeof(SpaceScatterService).GetMethod("TryDropPawnInventory",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(PawnSpaceflightService).GetMethod("DescribePromotion",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "active personnel cargo ejection and staged promotion diagnostics are exposed by their instance services");

        var blocker = new SpaceObject(65000, new SpacePose(Vector3.forward, 0f));
        Check(universe.RegisterObject(blocker), "fixture publishes the conflicting object");
        Set(universe, "nextFreeOwnerId", 65000);
        var orphanProbe = (Thing)Raw(typeof(Thing));
        orphanProbe.def = TestBuildingDef("pawnSpaceflightOrphanProbe");
        orphanProbe.def.category = ThingCategory.Item;
        orphanProbe.def.stackLimit = 1;
        orphanProbe.stackCount = 1;
        Set(typeof(Thing), orphanProbe, "mapIndexOrState", (sbyte)-1);
        Check(universe.CapturePayload(orphanProbe, new SpacePose(Vector3.forward, 0f), null) == null
            && orphanProbe.Destroyed && universe.ObjectById(65000) == blocker,
            "failed payload publication cannot leave an unregistered held entity");
        universe.UnregisterObject(blocker);
        Set(universe, "nextFreeOwnerId", 65001);
    }
}
