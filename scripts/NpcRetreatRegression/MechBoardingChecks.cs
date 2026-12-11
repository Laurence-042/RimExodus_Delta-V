using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DeltaV;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

internal static partial class Program
{
    static List<Pawn> boardingGuards;
    static Dictionary<Pawn, Job> exitJobs;
    static bool BoarderRoster(ref List<Pawn> __result) { __result = boardingGuards; return false; }
    static bool BoarderMobile(ref bool __result) { __result = true; return false; }
    static bool RecordExitJob(Pawn ___pawn, Job newJob)
    {
        exitJobs[___pawn] = newJob;
        return false;
    }
    static bool NoVacuumDamage(ref bool __result) { __result = false; return false; }
    static Region alarmRoom;
    static Action duringBoarderHit;
    static bool BoarderRegion(ref Region __result) { __result = alarmRoom; return false; }
    static bool BoarderHearing(ref float __result) { __result = 1f; return false; }
    static bool BoarderTestDamage(Thing __instance, DamageInfo dinfo, ref DamageWorker.DamageResult __result)
    {
        GenClamor.DoClamor(__instance, 18f, ClamorDefOf.Harm);
        var during = duringBoarderHit;
        duringBoarderHit = null;
        during?.Invoke();
        __result = new DamageWorker.DamageResult { totalDamageDealt = dinfo.Amount };
        return false;
    }

    static bool WriteBoarderRoof(Map ___map, RoofDef[] ___roofGrid, IntVec3 c, RoofDef def)
    {
        int index = ___map.cellIndices.CellToIndex(c);
        RoofDef before = ___roofGrid[index];
        ___roofGrid[index] = def;
        Current.Game.GetComponent<UniverseManager>().ShipStructure.NotifyRoof(___map, c, before, def);
        return false;
    }

    static bool SpawnBoarderFracture(Thing newThing, IntVec3 loc, Map map, ref Thing __result)
    {
        if (newThing is not Building_RoofBreach breach) return true;
        RoofFixturePlace(breach, map, loc, Rot4.North);
        map.listerBuildingsRepairable.Notify_BuildingSpawned(breach);
        ShipStructureChanges.Notify(map, breach);
        __result = breach;
        return false;
    }

    static bool RemoveBoarderFracture(Building __instance)
    {
        if (__instance is not Building_RoofBreach breach) return true;
        Map map = breach.Map;
        CellRect footprint = breach.OccupiedRect();
        breach.Map.listerBuildingsRepairable.Notify_BuildingDeSpawned(breach);
        breach.Map.thingGrid.Deregister(breach);
        breach.Map.listerThings.AllThings.Remove(breach);
        Set(typeof(Thing), breach, "mapIndexOrState", (sbyte)-2);
        ShipStructureChanges.Notify(map, breach, null, footprint);
        return false;
    }

    static bool BoarderLord(Faction faction, LordJob lordJob, Map map, IEnumerable<Pawn> startingPawns)
    {
        Check(lordJob is LordJob_AssaultColony && faction == FleetEnemy && startingPawns.Single().Map == map,
            "the invader joins a hostile assault on its actual destination map");
        return false;
    }

    static bool BoarderVerb(ref Verb __result)
    {
        __result = new Verb_Shoot { verbProps = new VerbProperties { verbClass = typeof(Verb_Shoot) } };
        return false;
    }

    static int generatedBoarders;

    static CellRect drillViewport;
    static readonly List<(Map map, FleckCreationData fleck)> drillFlecks = new();
    static bool DrillCellInView(IntVec3 loc, bool drawOffscreen, ref bool __result)
    {
        __result = !drawOffscreen && drillViewport.Contains(loc);
        return false;
    }
    static bool CaptureDrillFleck(FleckManager __instance, FleckCreationData fleckData)
    {
        drillFlecks.Add((__instance.parent, fleckData));
        return false;
    }
    // The headless maps omit vanilla reservation and AI managers. Release this job at
    // their boundary; the live damage handler still chooses whether and how to retaliate.
    static bool EndFixtureDrillJob(Pawn_JobTracker __instance, JobCondition condition)
    {
        if (__instance.curJob?.def != DeltaVDefOf.DeltaV_MechDrillRoof) return true;
        Check(condition == JobCondition.InterruptForced, "the hit interrupts the active drilling job");
        __instance.curJob = null;
        return false;
    }

    static void CheckDrillFeedback(UniverseManager universe, MapSpaceObject host, Map observer,
        JobDriver_MechDrillRoof left, JobDriver_MechDrillRoof right, Pawn defender)
    {
        var main = host.map;
        var roof = host.RoofMap;
        foreach (Map map in new[] { main, roof })
        {
            map.flecks = (FleckManager)Raw(typeof(FleckManager));
            Set(map.flecks, "parent", map);
        }
        FleckDefOf.ShotFlash ??= new FleckDef();
        FleckDefOf.MicroSparksFast ??= new FleckDef();
        FleckDefOf.DustPuff ??= new FleckDef();
        DeltaVDefOf.DeltaV_RoofDrillStrike = new SoundDef { defName = "DeltaV_RoofDrillStrike" };
        var previousFocus = Current.Game.currentMapIndex;
        bool previousMode = universe.ShowShipHulls;
        bool previousSound = DeltaVMod.CurrentSettings.spaceImpactSound;
        void Focus(Map map, bool hulls)
        {
            Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(map);
            universe.SetHullView(hulls);
        }
        Building_RoofBreach Begin(JobDriver_MechDrillRoof driver)
        {
            driver.pawn.jobs.curJob = driver.job;
            ((IEnumerable<Toil>)Call(driver, "MakeNewToils")).Last().initAction();
            return (Building_RoofBreach)driver.job.targetB.Thing;
        }
        void Tick(Building_RoofBreach breach, int ticks)
        {
            drillFlecks.Clear();
            hullSounds.Clear();
            Call(breach, "TickInterval", ticks);
        }
        bool Silent() => drillFlecks.Count == 0 && hullSounds.Count == 0;
        bool SoundAt(Map map, IntVec3 cell, float volume, float pitch) =>
            hullSounds.Count == 1 && hullSounds[0].sound == DeltaVDefOf.DeltaV_RoofDrillStrike
            && hullSounds[0].info.Maker.Map == map && hullSounds[0].info.Maker.Cell == cell
            && Math.Abs(hullSounds[0].info.volumeFactor - volume) < 0.001f
            && Math.Abs(hullSounds[0].info.pitchFactor - pitch) < 0.001f;
        var a = Begin(left);
        var b = Begin(right);
        int period = 54 + b.thingIDNumber % 13;
        try
        {
            drillViewport = CellRect.WholeMap(main);
            Focus(roof, true);
            DeltaVMod.CurrentSettings.spaceImpactSound = true;
            Tick(a, 1);
            var tip = a.Position.ToVector3Shifted() + left.pawn.Rotation.FacingCell.ToVector3() * 0.35f;
            Check(SoundAt(roof, a.Position, 1f, 1f) && drillFlecks.Count == 5
                && drillFlecks.All(x => x.map == roof && (x.fleck.spawnPosition - tip).sqrMagnitude < 0.0001f)
                && drillFlecks[0].fleck.def == FleckDefOf.ShotFlash && drillFlecks[0].fleck.scale == 1.1f
                && drillFlecks.Skip(1).All(x => x.fleck.def == FleckDefOf.MicroSparksFast && x.fleck.velocitySpeed == 1.25f)
                && drillFlecks.Last().fleck.velocityAngle - drillFlecks[1].fleck.velocityAngle == 80f,
                "first contact makes one positional strike and four sparks across the drill's 80-degree arc");
            Tick(b, 1);
            Tick(a, 5);
            Check(Silent(), "the space between strikes is silent");
            left.Notify_DamageTaken(new DamageInfo(DamageDefOf.Bullet, 1f, instigator: defender));
            left.pawn.jobs.curJob = exitJobs[left.pawn];
            Tick(a, 5);
            Check(Silent(), "taking the retaliation job cancels the pending light strike");
            Focus(main, false);
            Tick(b, 9);
            Check(Silent(), "switching inside does not replay first contact");
            Tick(b, 1);
            Check(SoundAt(main, b.Position, 0.48f, 0.9856f) && drillFlecks.Count == 1
                && drillFlecks[0].map == main && drillFlecks[0].fleck.def == FleckDefOf.MicroSparksFast
                && drillFlecks[0].fleck.velocityAngle == 180f, "the uninterrupted driller's light strike lands inside at tick ten");
            Tick(b, period - 11);
            Check(Silent(), "the second heavy strike waits for the fracture's own period");
            Tick(b, 1);
            var ceiling = b.Position.ToVector3Shifted() + Vector3.forward * 0.35f;
            Check(SoundAt(main, b.Position, 0.80f, 0.88f) && drillFlecks.Count == 3
                && drillFlecks.All(x => x.map == main && (x.fleck.spawnPosition - ceiling).sqrMagnitude < 0.0001f)
                && drillFlecks[0].fleck.def == FleckDefOf.DustPuff && drillFlecks[0].fleck.scale == 0.65f
                && drillFlecks.Skip(1).All(x => x.fleck.def == FleckDefOf.MicroSparksFast && x.fleck.velocitySpeed == 0.48f),
                "the next heavy strike drops dust and two short sparks under the matching ceiling tile");
            Focus(roof, true);
            DeltaVMod.CurrentSettings.spaceImpactSound = false;
            Tick(b, 10);
            Check(hullSounds.Count == 0 && drillFlecks.Count == 3 && drillFlecks[0].fleck.scale == 0.75f,
                "muting impacts leaves the light roof flash and its two sparks");
            DeltaVMod.CurrentSettings.spaceImpactSound = true;
            Focus(observer, true);
            Tick(b, period - 10);
            Check(hullSounds.Count == 0 && drillFlecks.Count == 5 && drillFlecks.All(x => x.map == roof),
                "a visible distant hull draws only roof impacts and emits no local sound");
            Focus(observer, false);
            Tick(b, 10);
            Check(hullSounds.Count == 0 && drillFlecks.Count == 1 && drillFlecks[0].map == main,
                "the distant interior receives the light spark instead of the roof");
            drillViewport = CellRect.Empty;
            Tick(b, period - 10);
            Check(Silent(), "a distant drill outside the displayed view emits nothing");
            drillViewport = CellRect.WholeMap(main);
            Focus(roof, true);
            left.pawn.jobs.curJob = left.job;
            Tick(a, 1);
            Check(SoundAt(roof, a.Position, 1f, 1f) && drillFlecks.Count == 5, "resuming contact starts with a heavy strike");
            Tick(a, 10);
            Check(SoundAt(roof, a.Position, 0.60f, 1.12f) && drillFlecks.Count == 3,
                "the lighter follow-up retains the drill position and raises pitch");
        }
        finally
        {
            left.pawn.jobs.curJob = right.pawn.jobs.curJob = null;
            a.Destroy();
            b.Destroy();
            Current.Game.currentMapIndex = previousFocus;
            universe.SetHullView(previousMode);
            DeltaVMod.CurrentSettings.spaceImpactSound = previousSound;
            drillViewport = CellRect.Empty;
            drillFlecks.Clear();
            hullSounds.Clear();
        }
    }

    static bool GenerateBoarder(PawnKindDef kindDef, Faction faction, ref Pawn __result)
    {
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = kindDef.race;
        pawn.kindDef = kindDef;
        pawn.thingIDNumber = 78500 + generatedBoarders++;
        pawn.stackCount = 1;
        pawn.Name = new NameSingle("Boarder" + generatedBoarders);
        pawn.health = new Pawn_HealthTracker(pawn);
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)-1);
        Set(typeof(Thing), pawn, "factionInt", faction);
        Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { new CompPawnFleetCommand { parent = pawn } });
        __result = pawn;
        return false;
    }

    static void CheckBoarderBreach(UniverseManager universe)
    {
        CheckMechAdaptation();
        using var odyssey = new FixtureOdyssey();
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        WorldObjectDefOf.Gravship ??= new WorldObjectDef();
        var host = FleetMap(universe, 78400);
        Map main = host.map, roof = TestMap(78401);
        host.SetRoofMap(roof);
        roof.storyState = new StoryState(roof);
        roof.autoSlaughterManager = new AutoSlaughterManager(roof);
        roof.zoneManager = new ZoneManager(roof);
        roof.areaManager = new AreaManager(roof);
        roof.storageGroups = new StorageGroupManager(roof);
        roof.listerBuildingsRepairable = new ListerBuildingsRepairable();
        var breachDef = TestBuildingDef("DeltaV_RoofBreach");
        breachDef.thingClass = typeof(Building_RoofBreach);
        breachDef.useHitPoints = true;
        breachDef.passability = Traversability.Standable;
        breachDef.building.canBeDamagedByAttacks = (bool)System.Xml.Linq.XDocument
            .Load("1.6/Defs/ThingDefs_Buildings/DeltaV_RoofBreach.xml")
            .Root.Element("ThingDef").Element("building").Element("canBeDamagedByAttacks");
        DefDatabase<ThingDef>.Add(breachDef);
        DeltaVDefOf.DeltaV_RoofBreach = breachDef;
        main.lordManager = new LordManager(main);
        main.roofGrid = new RoofGrid(main);
        var ship = AddTestConsole(main, Faction.OfPlayer, 78402).Vessel;
        var deck = FixtureFoundation("boarderDeck");
        var hullRoof = new RoofDef { defName = "boarderRoof" };
        var first = new IntVec3(1, 0, 1);
        var second = new IntVec3(4, 0, 1);
        SetFixtureFoundation(main, ship.Anchor.Position, deck, ship.Identity.key);
        var roofs = (RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(main.roofGrid);
        for (int x = first.x; x <= second.x; x++)
        {
            var cell = new IntVec3(x, 0, 1);
            SetFixtureFoundation(main, cell, deck, ship.Identity.key);
            roofs[main.cellIndices.CellToIndex(cell)] = hullRoof;
        }
        ShipStructureChanges.Notify(main);
        JobDefOf.AttackStatic ??= new JobDef { defName = "AttackStatic" };
        JobDefOf.AttackMelee ??= new JobDef { defName = "AttackMelee" };
        DeltaVDefOf.DeltaV_MechDrillRoof = new JobDef { defName = "DeltaV_MechDrillRoof", driverClass = typeof(JobDriver_MechDrillRoof) };
        var group = new List<CompPawnFleetCommand>();
        foreach (var cell in new[] { first, second })
        {
            var pawn = RoofFixturePawn(roof, cell, 78410 + group.Count);
            pawn.kindDef = new PawnKindDef { race = pawn.def };
            pawn.mindState = new Pawn_MindState(pawn);
            pawn.health = new Pawn_HealthTracker(pawn);
            pawn.jobs = new Pawn_JobTracker(pawn);
            pawn.def.modExtensions = new List<DefModExtension> { new DefModExtension_PawnSpaceflight { canDrill = true } };
            Set(typeof(Thing), pawn, "factionInt", FleetEnemy);
            var comp = pawn.TryGetComp<CompPawnFleetCommand>();
            comp.boarding = new MechBoardingOrder { shipKey = ship.Identity.key, shipKind = ship.Identity.kind,
                phase = BoardingPhase.Approach, cell = cell };
            universe.Boarders.Track(comp);
            group.Add(comp);
        }
        var hooks = new Harmony("DeltaV.Regression.BoarderBreach");
        exitJobs = new Dictionary<Pawn, Job>();
        try
        {
            void Patch(System.Reflection.MethodBase method, string prefix) =>
                hooks.Patch(method, prefix: new HarmonyMethod(typeof(Program), prefix));
            Patch(AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Walkable), new[] { typeof(IntVec3), typeof(Map) }), nameof(PawnSpaceflightWalkable));
            Patch(AccessTools.Method(typeof(ReservationUtility), nameof(ReservationUtility.CanReserveAndReach),
                new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(Danger),
                    typeof(int), typeof(int), typeof(ReservationLayerDef), typeof(bool) }), nameof(BoarderMobile));
            Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)), nameof(RecordExitJob));
            Patch(AccessTools.Method(typeof(RoofGrid), nameof(RoofGrid.SetRoof)), nameof(WriteBoarderRoof));
            // Keep native terrain/foundation mutations and structural hooks; omit Unity mesh effects only.
            Patch(AccessTools.Method(typeof(TerrainGrid), "DoTerrainChangedEffects"), nameof(BattleSceneOnly));
            hooks.CreateClassProcessor(typeof(Patch_ShipStructure_Terrain)).Patch();
            hooks.CreateClassProcessor(typeof(Patch_TerrainGrid_SetFoundation_Ownership)).Patch();
            hooks.CreateClassProcessor(typeof(Patch_TerrainGrid_RemoveFoundation_Ownership)).Patch();
            hooks.CreateClassProcessor(typeof(Patch_SubstructureExplosionDamage)).Patch();
            Patch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints)), nameof(TestHullMaxHitPoints));
            Patch(AccessTools.PropertyGetter(typeof(WorldRendererUtility), nameof(WorldRendererUtility.DrawingMap)), nameof(ReadDrawingMap));
            Patch(AccessTools.Method(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt), new[] { typeof(IntVec3), typeof(Map), typeof(bool) }), nameof(DrillCellInView));
            Patch(AccessTools.Method(typeof(FleckManager), nameof(FleckManager.CreateFleck)), nameof(CaptureDrillFleck));
            Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)), nameof(EndFixtureDrillJob));
            Patch(AccessTools.Method(typeof(SoundStarter), nameof(SoundStarter.PlayOneShot)), nameof(HullSoundEndpoint));
            Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[] { typeof(Thing), typeof(IntVec3),
                typeof(Map), typeof(WipeMode) }), nameof(SpawnBoarderFracture));
            Patch(AccessTools.Method(typeof(Building), nameof(Building.Destroy)), nameof(RemoveBoarderFracture));
            Patch(AccessTools.Method(typeof(GravshipInterop), "StripDomain"), nameof(RoofFixtureStrip));
            Patch(AccessTools.Method(typeof(GravshipInterop), "PlaceIntoMap"), nameof(RoofFixturePlaceManifest));
            Patch(AccessTools.Method(typeof(LordMaker), nameof(LordMaker.MakeNewLord)), nameof(BoarderLord));
            Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.TryGetAttackVerb)), nameof(BoarderVerb));
            var kind = new PawnKindDef { race = group[0].Pawn.def, combatPower = 100 };
            var worker = new IncidentWorker_MechBoarding { def = new IncidentDef { modExtensions = new List<DefModExtension> {
                new MechBoardingRaidSettings { raiders = new List<PawnKindDef> { kind } } } } };
            Set(Find.FactionManager, "ofMechanoids", FleetEnemy);
            var threats = AccessTools.Field(typeof(Faction), "predatorThreats");
            Set(Find.FactionManager, "allFactions", new List<Faction> { Faction.OfPlayer, FleetEnemy });
            foreach (var faction in new[] { FleetEnemy, Faction.OfPlayer })
                threats.SetValue(faction, Activator.CreateInstance(threats.FieldType));
            DeltaVMod.CurrentSettings.loadedMapLimit = 12;
            bool CanRaid(Map map, float points) => (bool)Call(worker, "CanFireNowSub", new IncidentParms { target = map, points = points });
            Check(CanRaid(main, 200) && !CanRaid(main, 199) && !CanRaid(roof, 900),
                "the actual incident worker admits the interior once and requires two affordable boarders");
            DeltaVMod.CurrentSettings.loadedMapLimit = Find.Maps.Count + 1;
            Check(!CanRaid(main, 900), "the raid respects the available map slots even at high threat points");
            DeltaVMod.CurrentSettings.loadedMapLimit = 12;
            foreach (var comp in group)
            {
                Check(MechBoardingController.ValidLanding(comp, main, comp.Pawn.Position), "arrival checks the target ship's roof");
                universe.Boarders.Landed(comp);
            }
            var left = group[0].Pawn;
            var right = group[1].Pawn;
            var otherJob = exitJobs[right];
            Check(exitJobs[left].targetA.Cell == first && otherJob.targetA.Cell == second
                && exitJobs.Values.All(job => job.def == DeltaVDefOf.DeltaV_MechDrillRoof), "landed mechs drill at distinct work cells");
            var leftDriver = new JobDriver_MechDrillRoof { pawn = left, job = exitJobs[left] };
            var rightDriver = new JobDriver_MechDrillRoof { pawn = right, job = otherJob };
            var defender = RoofFixturePawn(roof, first + IntVec3.South, 78420);
            defender.kindDef = new PawnKindDef { race = defender.def };
            defender.mindState = new Pawn_MindState(defender);
            Set(typeof(Thing), defender, "factionInt", Faction.OfPlayer);
            defender.health = new Pawn_HealthTracker(defender);
            var observer = FleetMap(universe, 78460);
            CheckDrillFeedback(universe, host, observer.map, leftDriver, rightDriver, defender);
            Check(exitJobs[left].def == JobDefOf.AttackStatic && exitJobs[left].targetA.Thing == defender
                && exitJobs[right] == otherJob, "only the hit driller targets its attacker");
            var toils = ((IEnumerable<Toil>)Call(rightDriver, "MakeNewToils")).ToList();
            toils.Last().initAction();
            var breach = (Building_RoofBreach)otherJob.targetB.Thing;
            int duration = (int)AccessTools.Field(typeof(Building_RoofBreach), "drillTicks").GetValue(breach);
            Check(duration >= 1560 && duration <= 1800 && breach.HitPoints == 99
                && breach.Faction == Faction.OfPlayer && roof.listerBuildingsRepairable.Contains(breach.Faction, breach),
                "first drill creates one repairable fracture owned by the damaged hull, with the infestation delay");
            right.jobs.curJob = otherJob;
            Call(breach, "TickInterval", 100);
            int workingHealth = breach.HitPoints;
            right.jobs.curJob = null;
            Call(breach, "TickInterval", 1000);
            Check(Math.Abs((99 - workingHealth) - (workingHealth - breach.HitPoints)) <= 1,
                "one thousand unattended ticks do the work of one hundred drilling ticks");
            toils.Last().initAction();
            Check(otherJob.targetB.Thing == breach && breach.HitPoints < workingHealth,
                "resuming drilling retains the actual damaged fracture");
            string path = Path.Combine(RegressionCaseRunner.DirectoryForCase, "boarding-order.xml");
            var restored = new MechBoardingOrder();
            try
            {
                Scribe.saver.InitSaving(path, "boarding-order");
                group[1].boarding.ExposeData();
                Scribe_Deep.Look(ref breach, "fracture");
                Scribe.saver.FinalizeSaving();
                Scribe.loader.InitLoading(path);
                restored.ExposeData();
                Building_RoofBreach loaded = null;
                Scribe_Deep.Look(ref loaded, "fracture");
                Scribe.loader.FinalizeLoading();
                Check(loaded.HitPoints == breach.HitPoints
                    && Equals(AccessTools.Field(typeof(Building_RoofBreach), "drillTicks").GetValue(loaded), duration)
                    && Equals(AccessTools.Field(typeof(Building_RoofBreach), "wearRemainder").GetValue(loaded),
                        AccessTools.Field(typeof(Building_RoofBreach), "wearRemainder").GetValue(breach)),
                    "the saved fracture restores health, rolled duration and fractional wear");
            }
            finally { Scribe.ForceStop(); }
            Check(restored.phase == BoardingPhase.Roof && restored.cell == second && restored.Target == ship.Identity,
                "saving during drilling preserves the target ship, layer phase and work cell");
            group[1].boarding = restored;
            var repair = Building_RoofBreach.Start(host, first);
            var roofDeck = (TerrainDef)Raw(typeof(TerrainDef));
            roofDeck.defName = "DeltaV_RoofDeck";
            roofDeck.destroyOnBombDamageThreshold = -1f;
            var deckXml = System.Xml.Linq.XDocument.Load("1.6/Defs/TerrainDefs/DeltaV_RoofDeck.xml")
                .Root.Element("TerrainDef");
            roofDeck.isFoundation = (bool)deckXml.Element("isFoundation");
            roofDeck.tags = deckXml.Element("tags").Elements("li").Select(e => e.Value).ToList();
            roofDeck.affordances = deckXml.Element("affordances").Elements("li")
                .Select(e => DefDatabase<TerrainAffordanceDef>.GetNamed(e.Value)).ToList();
            roofDeck.passability = Enum.Parse<Traversability>(deckXml.Element("passability").Value);
            roofDeck.dontRender = (bool)deckXml.Element("dontRender");
            DefDatabase<TerrainDef>.Add(roofDeck);
            TerrainDefOf.Space = DefDatabase<TerrainDef>.GetNamedSilentFail("Space") ?? (TerrainDef)Raw(typeof(TerrainDef));
            TerrainDefOf.Space.defName = "Space";
            if (DefDatabase<TerrainDef>.GetNamedSilentFail("Space") == null) DefDatabase<TerrainDef>.Add(TerrainDefOf.Space);
            TerrainDefOf.Space.dontRender = true;
            TerrainDefOf.Space.passability = Traversability.Impassable;
            TerrainDefOf.Space.exposesToVacuum = true;
            Array.Fill(roof.terrainGrid.topGrid, TerrainDefOf.Space);
            foreach (IntVec3 cell in roof.AllCells)
                AccessTools.Method(typeof(ShipMapLayers), "SyncSurface").Invoke(null, new object[] { host, roof, cell });
            CheckRoofTerrainSave(roof, roofDeck);
            universe.ShipLayers.Watch(host);
            CheckRoofTerrainLoss(universe, host, roofDeck, hullRoof, first + IntVec3.East);
            CheckRoofCuttingBomb(universe, host, roofDeck, hullRoof, hooks);
            repair.HitPoints = repair.MaxHitPoints;
            Call(repair, "TickInterval", 1);
            Check(!repair.Spawned && main.roofGrid.RoofAt(first) == hullRoof,
                "finishing a native repair removes the scar and leaves the roof intact");
            var replaced = Building_RoofBreach.Start(host, first);
            main.roofGrid.SetRoof(first, null);
            main.roofGrid.SetRoof(first, hullRoof);
            Check(!replaced.Spawned && Building_RoofBreach.At(roof, first) == null && left.Map == roof
                && first.GetTerrain(roof) == roofDeck, "same-tick removal and rebuilding clears only that cell's fracture");
            var fresh = Building_RoofBreach.Start(host, first);
            int freshDuration = (int)AccessTools.Field(typeof(Building_RoofBreach), "drillTicks").GetValue(fresh);
            left.jobs.curJob = JobMaker.MakeJob(DeltaVDefOf.DeltaV_MechDrillRoof, first, fresh);
            Call(fresh, "TickInterval", freshDuration - 1);
            Check(fresh.HitPoints == 1 && main.roofGrid.RoofAt(first) == hullRoof && first.GetTerrain(roof) == roofDeck,
                "continuous drilling preserves the roof through the penultimate tick");
            Call(fresh, "TickInterval", 1);
            Check(!fresh.Spawned && main.roofGrid.RoofAt(first) == null && breach.Spawned
                && first.GetTerrain(roof) == TerrainDefOf.Space,
                "continuous drilling opens only the worked cell at its rolled infestation delay");
            left.jobs.curJob = null;
            main.roofGrid.SetRoof(first, hullRoof);
            Call(breach, "TickInterval", (duration - 200) * 10 - 1);
            Check(main.roofGrid.RoofAt(second) == hullRoof && breach.HitPoints == 1,
                "the fracture survives until the exact last unattended tick");
            using var view = new ShipViewFixture();
            universe.SetHullView(true);
            universe.ShellFrame.Build(universe, observer, observer.map);
            var plans = ShipViewPlans(universe.ShellFrame, host, universe.ShellFrame.Objects.IndexOf(host));
            Check(plans.Count == 2 && plans[0].Source == main, "the boarding view keeps the original interior below the roof");
            Map visibleRoof = plans[1].Source;
            Check(visibleRoof == roof && visibleRoof.thingGrid.ThingsListAtFast(second).Contains(right)
                && Building_RoofBreach.At(visibleRoof, second) == breach,
                "a neighboring ship renders the real driller and fracture on its roof");
            Call(breach, "TickInterval", 1);
            Check(main.roofGrid.RoofAt(second) == null && SubstructureOwnership.HasFoundation(main, second)
                && second.GetTerrain(roof) == TerrainDefOf.Space
                && main.roofGrid.RoofAt(first) == hullRoof && right.Map == roof, "the finishing job removes only its roof before settlement");
            Call(universe.ShipLayers, "Settle", host, roof, second);
            Check(right.Map == main && right.Position == second && group[1].boarding == null
                && left.Map == roof && group[0].boarding.phase == BoardingPhase.Roof, "only the driller over the breach falls into its matching interior cell");
            Check(!visibleRoof.thingGrid.ThingsListAtFast(second).Contains(right)
                && Building_RoofBreach.At(visibleRoof, second) == null,
                "the driller and fracture leave the visible roof when it gives way");
            universe.SetHullView(false);
            universe.ShellFrame.Build(universe, observer, observer.map);
            Check(ShipViewPlans(universe.ShellFrame, host, universe.ShellFrame.Objects.IndexOf(host)).Single().Source == right.Map,
                "the fallen driller is visible in the interior view");
            // Keep the native explosion -> TakeDamage -> Kill chain; only scene sound,
            // damage statistics and flammability queries need headless substitutes.
            Patch(AccessTools.Method(typeof(ImpactSoundUtility), "PlayImpactSound"), nameof(BattleSceneOnly));
            Patch(AccessTools.Method(typeof(DamageWatcher), "Notify_DamageTaken"), nameof(BattleSceneOnly));
            Patch(AccessTools.PropertyGetter(typeof(Thing), "FlammableNow"), nameof(BattleNotFlammable));
            roof.damageWatcher = (DamageWatcher)Raw(typeof(DamageWatcher));
            var bomb = new DamageDef { defName = "BreachBomb", workerClass = typeof(DamageWorker_AddInjury),
                harmsHealth = true, buildingDamageFactorPassable = 2f };
            var blast = new Explosion { damType = bomb, damAmount = 10 };
            blast.Position = first;
            Set(typeof(Thing), blast, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(roof));
            var blasted = Building_RoofBreach.Start(host, first);
            void BlastFracture() => Call(bomb.Worker, "ExplosionDamageThing", blast, blasted,
                new List<Thing>(), null, first);
            BlastFracture();
            Check(blasted.HitPoints == 79 && blasted.Spawned && main.roofGrid.RoofAt(first) == hullRoof
                && first.GetTerrain(roof) == roofDeck,
                "a nonlethal explosion damages the real fracture without opening its roof");
            blast.damAmount = 50;
            BlastFracture();
            Check(blasted.Destroyed && Building_RoofBreach.At(roof, first) == null
                && main.roofGrid.RoofAt(first) == null && SubstructureOwnership.HasFoundation(main, first)
                && first.GetTerrain(roof) == TerrainDefOf.Space && left.Map == roof,
                "lethal grenade damage removes the fracture and matching roof, retaining the interior foundation");
            Call(universe.ShipLayers, "Settle", host, roof, first);
            Check(left.Map == main && left.Position == first && group[0].boarding == null,
                "an explosion-opened fracture uses the existing fall and boarding completion path");
            // Replace random pawn generation and the native global roster. The worker itself
            // must capture two real pawn payloads outside the ship and register a single fleet.
            boardingGuards = new List<Pawn>();
            Patch(AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMaps)), nameof(BoarderRoster));
            Patch(AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn),
                new[] { typeof(PawnKindDef), typeof(Faction), typeof(PlanetTile?) }), nameof(GenerateBoarder));
            var parms = new IncidentParms { target = main, points = 200, silent = true };
            Check((bool)Call(worker, "TryExecuteWorker", parms), "the incident creates a two-mech boarding wave");
            var outside = universe.objects.Where(o => o.Payload?.Entity is Pawn).ToList();
            var launched = outside.Select(o => ((Pawn)o.Payload.Entity).TryGetComp<CompPawnFleetCommand>()).ToList();
            Check(launched.Count == 2 && launched.All(m => !m.Pawn.Spawned && m.boarding.Target == ship.Identity)
                && outside.All(o => OrbitSphere.ArcCells(o.pose.position, host.pose.position) > 30f)
                && universe.Fleets.RootOf(launched[1].Vessel.Identity) == launched[0].Vessel.Identity,
                "spawned wave has one fleet, two distinct external payloads and the selected ship as target");
        }
        finally { hooks.UnpatchAll(hooks.Id); exitJobs = null; boardingGuards = null; }
    }

    static void CheckRoofTerrainSave(Map roof, TerrainDef deck)
    {
        // Real terrain serialization and PostLoadInit must keep the foundation separate from its base.
        var hashes = DefDatabase<TerrainDef>.AllDefs.ToDictionary(def => def, def => def.shortHash);
        ushort hash = 1;
        foreach (var def in hashes.Keys) def.shortHash = hash++;
        TerrainGrid source = roof.terrainGrid, loaded = null;
        string path = Path.Combine(RegressionCaseRunner.DirectoryForCase, "roof-terrain.xml");
        try
        {
            Scribe.saver.InitSaving(path, "roof-terrain");
            Scribe_Deep.Look(ref source, "terrain", roof);
            Scribe.saver.FinalizeSaving();
            Scribe.loader.InitLoading(path);
            Scribe_Deep.Look(ref loaded, "terrain", roof);
            Scribe.loader.FinalizeLoading();
            Check(roof.AllCells.All(c => loaded.TopTerrainAt(c) == TerrainDefOf.Space
                && loaded.BaseTerrainAt(c) == TerrainDefOf.Space && loaded.UnderTerrainAt(c) == null
                && loaded.FoundationAt(c) == source.FoundationAt(c)),
                "native terrain save and PostLoadInit preserve Space below roof foundations and in empty cells");
            var edges = (SectionLayer_TerrainEdges)Raw(typeof(SectionLayer_TerrainEdges));
            Set(typeof(MapDrawLayer), edges, "map", roof);
            var rockEdges = AccessTools.Method(typeof(SectionLayer_TerrainEdges), "ShouldDrawRockEdges");
            Check(roof.AllCells.All(c => !(bool)rockEdges.Invoke(edges, new object[] { c, loaded, null, null })),
                "native rock-edge detection emits no asteroid border on the restored roof map");
            IntVec3 covered = roof.AllCells.First(c => loaded.FoundationAt(c) == deck);
            loaded.RemoveFoundation(covered, doLeavings: false);
            Check(loaded.TerrainAt(covered) == TerrainDefOf.Space,
                "removing a restored roof foundation reveals Space rather than fallback Soil");
        }
        finally
        {
            Scribe.ForceStop();
            foreach (var entry in hashes) entry.Key.shortHash = entry.Value;
        }
    }

    static void CheckRoofTerrainLoss(UniverseManager universe, MapSpaceObject host,
        TerrainDef deck, RoofDef ceiling, IntVec3 cell)
    {
        Map main = host.map, roof = host.RoofMap;
        var passenger = RoofFixturePawn(roof, cell, 78450);
        passenger.health = new Pawn_HealthTracker(passenger);
        var cargoDef = TestBuildingDef("roofLossCargo");
        cargoDef.category = ThingCategory.Item;
        cargoDef.bringAlongOnGravship = true;
        cargoDef.stackLimit = 75;
        var cargo = new Thing { def = cargoDef, thingIDNumber = 78451, stackCount = 13 };
        RoofFixturePlace(cargo, roof, cell, Rot4.North);
        var scar = Building_RoofBreach.Start(host, cell);
        int removed = 0, opened = 0;
        using var surfaceWatch = universe.ShipStructure.WatchMap(roof, ShipStructureAspect.Foundation, batch =>
            removed += batch.Changes.Count(c => c.Cell == cell && c.Before == deck && c.After != deck));
        using var ceilingWatch = universe.ShipStructure.WatchMap(main, ShipStructureAspect.Roof, batch =>
        {
            foreach (var change in batch.Changes.Where(c => c.Cell == cell && c.Before != null && c.After == null))
            {
                opened++;
                Check(cell.GetTerrain(roof) != deck, "the roof terrain disappears before the ceiling notification");
            }
        });
        // Bypass every damage and fracture-death entry point; the terrain event owns all consequences.
        roof.terrainGrid.RemoveFoundation(cell, doLeavings: false);
        Check(main.roofGrid.RoofAt(cell) == null && scar.Destroyed && removed == 1 && opened == 1
            && passenger.Map == roof && cargo.Map == roof,
            "direct terrain loss opens the ceiling, cleans the fracture and defers cargo transfer");
        Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        Check(passenger.Map == main && cargo.Map == main && passenger.Position == cell && cargo.Position == cell
            && cargo.stackCount == 13 && SubstructureOwnership.HasFoundation(main, cell),
            "the terrain event queues the real fall of both a pawn and an entire item stack");
        main.roofGrid.SetRoof(cell, ceiling);
        Check(cell.GetTerrain(roof) == deck && roof.terrainGrid.FoundationAt(cell) == deck
            && roof.terrainGrid.TopTerrainAt(cell) == TerrainDefOf.Space,
            "ceiling rebuilding restores the roof foundation above the unchanged Space terrain");
        Check(deck.IsSubstructure && cell.GetAffordances(roof).Count == 0
            && cell.GetTerrain(roof).passability == Traversability.Standable,
            "the real roof Def is a walkable substructure with no building affordances");
        Check(universe.ShipStructure.For(roof).BoundShips.Single()
                == universe.ShipStructure.For(host.map).BoundShips.Single()
            && SubstructureOwnership.For(roof).OwnerAt(cell) == SubstructureOwnership.For(host.map).OwnerAt(cell),
            "roof foundations bind the original ship instance and ownership without creating a second identity");
        object[] placement = { TestBuildingDef("roofFoundationBuilding"), roof, AcceptanceReport.WasAccepted };
        Check(!(bool)AccessTools.Method(typeof(Patch_RoofConstruction), "Prefix").Invoke(null, placement)
            && !((AcceptanceReport)placement[2]).Accepted,
            "the existing construction gate also rejects buildings on the real roof foundation");
        using (universe.ShipStructure.BeginChanges())
        {
            roof.terrainGrid.RemoveFoundation(cell, doLeavings: false);
            roof.terrainGrid.SetFoundation(cell, deck);
        }
        Check(main.roofGrid.RoofAt(cell) == ceiling && opened == 1,
            "a stale terrain-loss event cannot remove a ceiling after its surface was restored");
        var bomb = new DamageDef { defName = "IntactRoofBomb", workerClass = typeof(DamageWorker_AddInjury) };
        var blast = new Explosion { damType = bomb, damAmount = 50 };
        blast.Position = cell;
        Set(typeof(Thing), blast, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(roof));
        int broken = 0, beforeRemoved = removed;
        Rand.PushState(78401);
        try
        {
            for (int trial = 0; trial < 64; trial++)
            {
                bomb.Worker.ExplosionAffectCell(blast, cell, new List<Thing>(), null, false);
                if (cell.GetTerrain(roof) != deck) broken++;
                Check((main.roofGrid.RoofAt(cell) == null) == (cell.GetTerrain(roof) != deck),
                    "a grenade on an intact roof keeps terrain and ceiling in agreement");
                main.roofGrid.SetRoof(cell, ceiling);
            }
        }
        finally { Rand.PopState(); }
        Check(broken > 40 && broken < 64 && removed == beforeRemoved + broken && opened == 1 + broken,
            $"intact roof grenades use the existing damage/60 probability once per cell ({broken}/64)");
        var protectedScar = Building_RoofBreach.Start(host, cell);
        Check(!SubstructureDamageUtility.TryDamage(roof, cell, 60f, 60f) && cell.GetTerrain(roof) == deck,
            "a surviving fracture retains the existing building-first terrain damage protection");
        protectedScar.Destroy();
        universe.ShipLayers.Forget(host);
        roof.terrainGrid.RemoveFoundation(cell, doLeavings: false);
        Check(main.roofGrid.RoofAt(cell) == ceiling, "forgetting the layer releases the terrain subscription");
        roof.terrainGrid.SetFoundation(cell, deck);
        host.SetRoofMap(roof);
        universe.ShipLayers.Watch(host);
        roof.terrainGrid.RemoveFoundation(cell, doLeavings: false);
        Check(main.roofGrid.RoofAt(cell) == null, "rebinding restores the terrain-loss subscription");
        main.roofGrid.SetRoof(cell, ceiling);
    }

    static bool RemoveRoofCuttingProjectile(Thing __instance)
    {
        if (__instance is not Projectile_CuttingBomb) return true;
        Set(typeof(Thing), __instance, "mapIndexOrState", (sbyte)-2);
        return false;
    }

    static void CheckRoofCuttingBomb(UniverseManager universe, MapSpaceObject host,
        TerrainDef deck, RoofDef ceiling, Harmony hooks)
    {
        Map main = host.map, roof = host.RoofMap;
        var center = new IntVec3(2, 0, 3);
        var source = center + IntVec3.South;
        var line = Projectile_CuttingBomb.CutCells(source, center).ToList();
        var outside = center + IntVec3.North;
        TerrainDef foundation = main.terrainGrid.FoundationAt(new IntVec3(1, 0, 1));
        int owner = SubstructureOwnership.For(main).OwnerAt(new IntVec3(1, 0, 1));
        foreach (IntVec3 cell in line.Append(outside))
        {
            SetFixtureFoundation(main, cell, foundation, owner);
            main.roofGrid.SetRoof(cell, ceiling);
        }
        var passenger = RoofFixturePawn(roof, center, 78452);
        passenger.health = new Pawn_HealthTracker(passenger);
        var cargoDef = TestBuildingDef("roofCutCargo");
        cargoDef.category = ThingCategory.Item;
        cargoDef.bringAlongOnGravship = true;
        cargoDef.stackLimit = 75;
        var cargo = new Thing { def = cargoDef, thingIDNumber = 78453, stackCount = 17 };
        RoofFixturePlace(cargo, roof, center, Rot4.North);
        var scar = Building_RoofBreach.Start(host, center);
        // Native projectile startup loads a Unity shadow material; no rendering is exercised here.
        hooks.Patch(typeof(Projectile).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        hooks.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)),
            prefix: new HarmonyMethod(typeof(Program), nameof(RemoveRoofCuttingProjectile)));
        hooks.Patch(AccessTools.Method(typeof(FleckMaker), nameof(FleckMaker.ThrowDustPuff),
            new[] { typeof(IntVec3), typeof(Map), typeof(float) }),
            prefix: new HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        void Explode(bool cutFoundation)
        {
            var bombDef = TestBuildingDef("roofCuttingProjectile");
            bombDef.category = ThingCategory.Projectile;
            bombDef.projectile = new ProjectileProperties();
            var bomb = new Projectile_CuttingBomb { def = bombDef, Position = center };
            Set(typeof(Thing), bomb, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(roof));
            Set(typeof(Projectile), bomb, "origin", source.ToVector3Shifted());
            Set(bomb, "cutFoundation", cutFoundation);
            Call(bomb, "Explode");
        }
        Explode(false);
        Check(line.All(c => roof.terrainGrid.FoundationAt(c) == deck && main.roofGrid.RoofAt(c) == ceiling)
            && scar.Spawned, "the actual cutting bomb wall mode leaves roof foundations and fractures intact");
        int losses = 0;
        using var watch = universe.ShipStructure.WatchMap(roof, ShipStructureAspect.Foundation, batch =>
            losses += batch.Changes.Count(c => c.Before == deck && c.After == null));
        Explode(true);
        Check(line.Count == 5 && losses == 5 && line.All(c => roof.terrainGrid.FoundationAt(c) == null
            && main.roofGrid.RoofAt(c) == null && main.terrainGrid.FoundationAt(c) == foundation)
            && scar.Destroyed && passenger.Map == roof && cargo.Map == roof,
            "foundation mode cuts exactly the five preview cells through the shared structural subscription");
        Check(roof.terrainGrid.FoundationAt(outside) == deck && main.roofGrid.RoofAt(outside) == ceiling,
            "roof cutting does not scatter or remove the adjacent roof");
        Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        Check(passenger.Map == main && passenger.Position == center && cargo.Map == main
            && cargo.Position == center && cargo.stackCount == 17,
            "cutting queues the existing interior fall for both a pawn and its entire item stack");
    }

    static void CheckMechAdaptation()
    {
        FleshTypeDefOf.Mechanoid ??= new FleshTypeDef { defName = "Mechanoid" };
        var mech = TestBuildingDef("AdaptationFixture");
        mech.race = new RaceProperties();
        Set(mech.race, "fleshType", FleshTypeDefOf.Mechanoid);
        string package = AutoSpaceAdaptationPolicy.PackageId(mech);
        var settings = new DeltaVSettings();
        foreach (string weight in new[] { "Light", "Medium", "Heavy", "UltraHeavy", "Custom", "" })
        {
            mech.race.mechWeightClass = weight == "" ? null : new MechWeightClassDef { defName = weight };
            bool baseline = weight == "Light" || weight == "Medium";
            foreach (AutoSpaceWeaponModPolicy weightPolicy in Enum.GetValues(typeof(AutoSpaceWeaponModPolicy)))
            foreach (AutoSpaceWeaponModPolicy modPolicy in Enum.GetValues(typeof(AutoSpaceWeaponModPolicy)))
            foreach (AutoSpaceWeaponOverride item in Enum.GetValues(typeof(AutoSpaceWeaponOverride)))
            {
                settings.SetAutoMechWeightPolicy(weight, weightPolicy);
                settings.SetAutoMechModPolicy(package.ToUpperInvariant() + " ", modPolicy);
                settings.SetAutoMechOverride(package, mech.defName, item);
                bool expected = item != AutoSpaceWeaponOverride.Inherit ? item == AutoSpaceWeaponOverride.Enabled
                    : modPolicy != AutoSpaceWeaponModPolicy.Recommended ? modPolicy == AutoSpaceWeaponModPolicy.EnableAll
                    : weightPolicy != AutoSpaceWeaponModPolicy.Recommended ? weightPolicy == AutoSpaceWeaponModPolicy.EnableAll
                    : baseline;
                Check(AutoSpaceMechDefGenerator.Enabled(mech, settings) == expected,
                    $"mech policy precedence {weight}/{weightPolicy}/{modPolicy}/{item}");
            }
        }
        var organic = TestBuildingDef("OrganicFixture");
        organic.race = new RaceProperties();
        Set(organic.race, "fleshType", new FleshTypeDef { defName = "Normal" });
        settings.SetAutoMechOverride(AutoSpaceAdaptationPolicy.PackageId(organic), organic.defName, AutoSpaceWeaponOverride.Enabled);
        Check(!AutoSpaceMechDefGenerator.Enabled(organic, settings), "individual enable cannot adapt a non-mechanoid");

        var original = new DefModExtension_PawnSpaceflight { thrust = 1234f, canDrill = false };
        var unrelated = new MechBoardingRaidSettings();
        var shared = new List<DefModExtension> { unrelated, original };
        mech.modExtensions = shared;
        mech.comps = new List<CompProperties>();
        var sharedComps = mech.comps;
        AutoSpaceMechDefGenerator.Apply(mech, true);
        AutoSpaceMechDefGenerator.Apply(mech, true);
        Check(mech.modExtensions.Count(e => e is DefModExtension_PawnSpaceflight) == 1
            && mech.GetModExtension<DefModExtension_PawnSpaceflight>().canDrill
            && mech.GetModExtension<DefModExtension_PawnSpaceflight>().thrust == 1234f
            && mech.comps.Count(c => c is CompProperties_PawnFleetCommand) == 1,
            "startup injection is idempotent and preserves an existing positive thrust");
        Check(!original.canDrill && shared.Count == 2 && sharedComps.Count == 0
            && mech.modExtensions.Contains(unrelated), "injection does not mutate inherited extensions or comp lists");
        AutoSpaceMechDefGenerator.Apply(mech, false);
        AutoSpaceMechDefGenerator.Apply(mech, false);
        Check(mech.GetModExtension<DefModExtension_PawnSpaceflight>() == null
            && mech.modExtensions.Single() == unrelated, "disabled adaptation removes flight and drilling without deleting unrelated extensions");
        AutoSpaceMechDefGenerator.Apply(mech, true);
        Check(mech.GetModExtension<DefModExtension_PawnSpaceflight>().thrust == 800f
            && mech.comps.Count(c => c is CompProperties_PawnFleetCommand) == 1,
            "new adaptation supplies the existing 800 thrust and one identity comp");

        settings.SetAutoMechWeightPolicy("Heavy", AutoSpaceWeaponModPolicy.EnableAll);
        settings.SetAutoMechModPolicy(package, AutoSpaceWeaponModPolicy.DisableAll);
        settings.SetAutoMechOverride(package, mech.defName, AutoSpaceWeaponOverride.Enabled);
        string path = Path.Combine(Path.GetTempPath(), "DeltaV-mech-settings-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            Scribe.saver.InitSaving(path, "settings");
            settings.ExposeData();
            Scribe.saver.FinalizeSaving();
            var restored = new DeltaVSettings();
            Scribe.loader.InitLoading(path);
            restored.ExposeData();
            Scribe.loader.FinalizeLoading();
            Check(restored.GetAutoMechWeightPolicy("Heavy") == AutoSpaceWeaponModPolicy.EnableAll
                && restored.GetAutoMechModPolicy(package) == AutoSpaceWeaponModPolicy.DisableAll
                && restored.GetAutoMechOverride(package, mech.defName) == AutoSpaceWeaponOverride.Enabled,
                "all three mech policy layers survive settings Scribe roundtrip");
            restored.SetAutoMechWeightPolicy("Heavy", AutoSpaceWeaponModPolicy.Recommended);
            restored.SetAutoMechModPolicy(package, AutoSpaceWeaponModPolicy.Recommended);
            restored.SetAutoMechOverride(package, mech.defName, AutoSpaceWeaponOverride.Inherit);
            mech.race.mechWeightClass = new MechWeightClassDef { defName = "Heavy" };
            Check(!AutoSpaceMechDefGenerator.Enabled(mech, restored), "clearing overrides restores the heavy default");
        }
        finally { Scribe.ForceStop(); if (File.Exists(path)) File.Delete(path); }
        foreach (string version in new[] { "1.6", "1.7" })
        {
            var patch = System.Xml.Linq.XDocument.Load(version + "/Patches/DeltaV_PawnSpaceflight.xml");
            Check(!patch.ToString().Contains("Mech_Lancer") && !patch.ToString().Contains("Mech_Scyther")
                && patch.ToString().Contains("Apparel_PackJump"), "fixed mech whitelist removed while jump-pack patch remains " + version);
        }
    }

    static void CheckBoarderRetaliation(UniverseManager universe)
    {
        using var odyssey = new FixtureOdyssey();
        Current.Game.uniqueIDsManager ??= new UniqueIDsManager();
        var port = FleetMap(universe, 78300);
        var fireMap = FleetMap(universe, 78301);
        var split = FleetMap(universe, 78302);
        var escort = AddTestConsole(fireMap.map, Faction.OfPlayer, 78303);
        var shooter = AddTestConsole(fireMap.map, Faction.OfPlayer, 78304);
        ShipStructureChanges.Notify(fireMap.map);
        var foundation = FixtureFoundation("boarderFoundation");
        var stand = new IntVec3(2, 0, 2);
        var second = stand + IntVec3.East;
        port.map.roofGrid = new RoofGrid(port.map);
        SetFixtureFoundation(port.map, stand, foundation, 78305);
        SetFixtureFoundation(port.map, second, foundation, 78305);
        boardingGuards = new List<Pawn>();
        exitJobs = new Dictionary<Pawn, Job>();
        var harmony = new Harmony("DeltaV.Regression.BoarderRetaliation");
        try
        {
            // Keep vanilla clamor traversal, the production damage hooks and real launch job creation.
            void Patch(System.Reflection.MethodBase method, string prefix) =>
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(Program), prefix));
            Patch(AccessTools.PropertyGetter(typeof(DeltaVResourceCatalog), nameof(DeltaVResourceCatalog.ModRootDirectory)),
                nameof(UseOfflineModRoot));
            Patch(AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMaps)), nameof(BoarderRoster));
            Patch(AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.CapableOf)), nameof(BoarderMobile));
            Patch(AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Walkable), new[] { typeof(IntVec3), typeof(Map) }), nameof(PawnSpaceflightWalkable));
            Patch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.HarmedByVacuum)), nameof(NoVacuumDamage));
            Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)), nameof(RecordExitJob));
            PawnCapacityDefOf.Moving ??= new PawnCapacityDef { defName = "Moving" };
            if (DefDatabase<PawnCapacityDef>.AllDefsListForReading.Count == 0) DefDatabase<PawnCapacityDef>.Add(PawnCapacityDefOf.Moving);
            DeltaVDefOf.DeltaV_FleetPersonnelExit = new JobDef { defName = "DeltaV_FleetPersonnelExit",
                driverClass = typeof(JobDriver_FleetPersonnelExit) };
            DeltaVDefOf.DeltaV_MechDrillRoof = new JobDef { defName = "DeltaV_MechDrillRoof", driverClass = typeof(JobDriver_MechDrillRoof) };
            Patch(AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.GetRegion)), nameof(BoarderRegion));
            Patch(AccessTools.Method(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.GetLevel)), nameof(BoarderHearing));
            Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.HearClamor)), nameof(BattleSceneOnly));
            harmony.CreateClassProcessor(typeof(Patch_MechHarmDamage)).Patch();
            harmony.CreateClassProcessor(typeof(Patch_MechHarmListener)).Patch();
            harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage)),
                prefix: new HarmonyMethod(typeof(Program), nameof(BoarderTestDamage)) { priority = Priority.Last });
            ClamorDefOf.Harm ??= new ClamorDef();
            alarmRoom = Region.MakeNewUnfilled(stand, port.map);
            var doorRegion = Region.MakeNewUnfilled(second, port.map);
            doorRegion.door = (Building_Door)Raw(typeof(Building_Door));
            var link = new RegionLink { RegionA = alarmRoom, RegionB = doorRegion };
            alarmRoom.links.Add(link);
            doorRegion.links.Add(link);
            for (int i = 0; i < 3; i++)
            {
                var pawn = RoofFixturePawn(port.map, i == 0 ? stand : second, 78310 + i);
                pawn.Name = new NameSingle("Guard" + i);
                pawn.kindDef = new PawnKindDef { race = pawn.def };
                pawn.def.modExtensions = new List<DefModExtension> { new DefModExtension_PawnSpaceflight { canDrill = true } };
                pawn.jobs = new Pawn_JobTracker(pawn);
                pawn.health = new Pawn_HealthTracker(pawn);
                pawn.inventory = new Pawn_InventoryTracker(pawn);
                var region = i == 2 ? doorRegion : alarmRoom;
                var lists = (List<Thing>[])AccessTools.Field(typeof(ListerThings), "listsByGroup").GetValue(region.ListerThings);
                (lists[(int)ThingRequestGroup.Pawn] ??= new List<Thing>()).Add(pawn);
                Set(typeof(Thing), pawn, "factionInt", FleetEnemy);
                pawn.TryGetComp<CompPawnFleetCommand>().PostPostMake();
                boardingGuards.Add(pawn);
            }
            universe.Fleets.RebuildAndValidate();
            var first = boardingGuards[0].TryGetComp<CompPawnFleetCommand>();
            var follower = boardingGuards[1].TryGetComp<CompPawnFleetCommand>();
            var damage = new DamageInfo(DamageDefOf.Bullet, 1f);
            var source = SpaceDamageSource.From(shooter.Vessel, fireMap);
            first.Pawn.TakeDamage(damage);
            using (universe.DamageSources.Enter(source)) first.Pawn.TakeDamage(new DamageInfo(DamageDefOf.Bullet, 0f));
            Check(boardingGuards.All(p => p.TryGetComp<CompPawnFleetCommand>().boarding == null),
                "ordinary and fully absorbed damage do not dispatch hearers");
            var isolated = boardingGuards[2].TryGetComp<CompPawnFleetCommand>();
            var escortSource = SpaceDamageSource.From(escort.Vessel, fireMap);
            duringBoarderHit = () =>
            {
                var outerRoom = alarmRoom;
                alarmRoom = doorRegion;
                // A clamor starting at the door could travel back into the room. Isolate the
                // nested hit from the outer listeners to check the two collections separately.
                doorRegion.links.Clear();
                try { using (universe.DamageSources.Enter(escortSource)) isolated.Pawn.TakeDamage(damage); }
                finally { doorRegion.links.Add(link); alarmRoom = outerRoom; }
            };
            using (universe.DamageSources.Enter(source)) first.Pawn.TakeDamage(new DamageInfo(DamageDefOf.Bullet, 0f));
            Check(isolated.sortieDeadline > 0 && first.sortieDeadline == 0 && follower.sortieDeadline == 0,
                "a nested impact retains its own listeners when the outer hit is absorbed");
            universe.Boarders.CancelSortie(isolated);
            using (universe.DamageSources.Enter(source))
                first.Pawn.TakeDamage(damage);
            using (universe.DamageSources.Enter(SpaceDamageSource.From(escort.Vessel, fireMap)))
                first.Pawn.TakeDamage(damage);
            Check(first.sortieDeadline > 0 && follower.sortieDeadline > 0,
                "victim and uninjured hearer keep one sortie intent across repeated clamor");
            Check(boardingGuards[2].TryGetComp<CompPawnFleetCommand>().sortieDeadline == 0,
                "a closed door blocks the original Harm clamor");
            TransferFixtureBuilding((Building)shooter.parent, split.map);
            universe.Boarders.Tick();
            Check(first.sortieDeadline > 0 && follower.sortieDeadline > 0
                && first.boarding == null && follower.boarding == null
                && !universe.Fleets.TryGetParent(follower.Vessel.Identity, out _),
                "independent mechs keep only the sortie intent after their escort splits away");
            Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 31);
            universe.Boarders.Tick();
            Check(exitJobs.Count == 2 && boardingGuards.Take(2).All(p => exitJobs[p].def == DeltaVDefOf.DeltaV_FleetPersonnelExit
                && exitJobs[p].targetA.Cell == p.Position), "victim and hearer start independent exit jobs at reachable deck cells");
            Check(PawnSpaceflightSnapshot.TryCreate(first.Pawn, out var snapshot, out _), "a mech with no apparel tracker creates a flight snapshot");
            var report = new ShipPhysics.MassReport(snapshot.CreateThrusters(first.Pawn).ToList());
            ShipPhysics.RefreshOperational(report);
            Check(report.thrusters.Count == 4 && report.thrusters.All(t => t.operational && t.thrust > 0),
                "all four body thrusters survive the shared physics refresh");
            Set(first.Pawn.health, "healthState", PawnHealthState.Down);
            ShipPhysics.RefreshOperational(report);
            Check(report.thrusters.All(t => !t.operational), "downing the mech disables real thrust");
            Set(first.Pawn.health, "healthState", PawnHealthState.Mobile);
            ShipPhysics.RefreshOperational(report);
            Check(report.thrusters.All(t => t.operational), "restoring movement re-enables body thrust");
            Set(doorRegion.door, "openInt", true);
            duringBoarderHit = () => Set(first.Pawn.health, "healthState", PawnHealthState.Dead);
            using (universe.DamageSources.Enter(escortSource)) first.Pawn.TakeDamage(damage);
            Check(isolated.sortieDeadline > 0 && follower.sortieDeadline > 0,
                "opening the door keeps each guard's own sortie intent");
            universe.Boarders.CancelSortie(isolated);
            var shuttleFrame = FleetMap(universe, 78335);
            shuttleFrame.pose.position = OrbitSphere.Move(fireMap.pose.position, UnityEngine.Vector2.right * 36f);
            var shuttle = AddTestHull(shuttleFrame.map, Faction.OfPlayer, 78336).Vessel;
            ShipStructureChanges.Notify(shuttleFrame.map);
            UnityEngine.Vector2 fireHome = fireMap.pose.position, splitHome = split.pose.position;
            fireMap.pose.position = OrbitSphere.Move(fireMap.pose.position, UnityEngine.Vector2.right * 400f);
            split.pose.position = OrbitSphere.Move(split.pose.position, UnityEngine.Vector2.right * 400f);
            using (universe.DamageSources.Enter(SpaceDamageSource.From(shuttle, shuttleFrame)))
                isolated.Pawn.TakeDamage(damage);
            Check(isolated.sortieDeadline > 0 && isolated.Vessel.CanAutoAttack(shuttle),
                "a shuttle gunner is a valid damage source and personal weapon target");
            var flight = FleetMap(universe, 78337);
            var attack = new FleetBehaviorState { id = "attack" };
            attack.config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            var watch = new FleetBehaviorState { id = "watch" };
            watch.transitions.Add(new FleetBehaviorTransition { targetStateId = attack.id,
                condition = new FleetBehaviorCondition { kind = FleetConditionKind.TargetHostileDetected,
                    target = new FleetTargetSelector { kind = FleetTargetSelectorKind.Self } } });
            FleetCommandService.InstallPolicy(isolated.command, new FleetBehaviorGraph { initialStateId = watch.id,
                states = new List<FleetBehaviorState> { watch, attack } });
            Check(universe.Fleets.BehaviorFor(isolated.Vessel.Identity) != null
                && !isolated.Vessel.HasActiveRepresentation && isolated.boarding == null,
                "a docked guard owns a behavior runtime but takes no action before launch");
            Patch(AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue)), nameof(HullBenchStat));
            ProbeRemoveCargo(isolated.Pawn);
            RoofFixturePlace(isolated.Pawn, flight.map, stand, Rot4.North);
            flight.SetPersonnel(isolated.Pawn, PawnSpaceflightSnapshot.FromEquipment(isolated.Pawn));
            universe.Controls.PrepareNonFoundationLaunch(isolated.Vessel, true);
            universe.Fleets.NotifyRepresentationChanged(null, flight);
            universe.Controls.NotifyRepresentationReady(flight);
            var pilot = universe.Controls.NpcFor(isolated.Vessel);
            pilot.Ai.Tick(pilot);
            Check(universe.Controls.IsFleetAutomatic(isolated.Vessel) && isolated.command.activeStateId == attack.id
                && !universe.Fleets.TryGetParent(isolated.Vessel.Identity, out _),
                "promotion runs the guard's own hostile-detected transition without a leader");
            Check(pilot.FireControl.Target.Ship == shuttle.Identity && universe.Autopilot.IsCombatOrbit(isolated.Vessel.Identity)
                && !universe.HardDocking.IsActive(flight) && isolated.boarding == null,
                "with no boardable ship in range the flying mech locks the firing shuttle and maneuvers");
            fireMap.pose.position = fireHome;
            split.pose.position = splitHome;
            FleetCommandService.InstallPolicy(isolated.command, new FleetBehaviorGraph { initialStateId = "hold",
                states = new List<FleetBehaviorState> { new FleetBehaviorState { id = "hold",
                    config = new FleetBehaviorConfig { hostileResponse = FleetHostileResponse.Ignore,
                        movement = FleetMovementMode.Stay } } } });
            pilot.Ai.Tick(pilot);
            Check(isolated.boarding == null && !pilot.FireControl.Target.HasLock
                && !universe.Autopilot.IsCombatOrbit(isolated.Vessel.Identity) && !universe.HardDocking.IsActive(flight),
                "an ignore node releases the previous combat order without boarding");
            ProbeRemoveCargo(isolated.Pawn);
            RoofFixturePlace(isolated.Pawn, port.map, stand, Rot4.North);
            universe.UnregisterObject(flight);
            isolated.Vessel.NotifyLanded();
            Check(universe.Fleets.BehaviorFor(isolated.Vessel.Identity) != null
                && !isolated.Vessel.HasActiveRepresentation,
                "landing keeps the behavior runtime while the flight representation is gone");
            split.map.roofGrid = new RoofGrid(split.map);
            var roofCell = new IntVec3(1, 0, 1);
            SetFixtureFoundation(split.map, shooter.parent.Position, foundation, shooter.Vessel.Identity.key);
            SetFixtureFoundation(split.map, roofCell, foundation, shooter.Vessel.Identity.key);
            ((RoofDef[])AccessTools.Field(typeof(RoofGrid), "roofGrid").GetValue(split.map.roofGrid))
                [split.map.cellIndices.CellToIndex(roofCell)] = new RoofDef { defName = "retaliationRoof" };
            ShipStructureChanges.Notify(split.map);
            var pursuing = FleetMap(universe, 78338);
            // 唯一的可登舰目标留在 split，避免同距的另一艘测试船抢走最近目标。
            fireMap.pose.position = OrbitSphere.Move(pursuing.pose.position, UnityEngine.Vector2.right * 400f);
            ProbeRemoveCargo(follower.Pawn);
            RoofFixturePlace(follower.Pawn, pursuing.map, stand, Rot4.North);
            pursuing.SetPersonnel(follower.Pawn, PawnSpaceflightSnapshot.FromEquipment(follower.Pawn));
            universe.Controls.PrepareNonFoundationLaunch(follower.Vessel, true);
            universe.Fleets.NotifyRepresentationChanged(null, pursuing);
            universe.Controls.NotifyRepresentationReady(pursuing);
            var boarder = universe.Controls.NpcFor(follower.Vessel);
            boarder.Ai.Tick(boarder);
            Check(follower.boarding?.Target == shooter.Vessel.Identity && follower.boarding.cell == roofCell
                && universe.HardDocking.IsActive(pursuing) && !universe.Fleets.TryGetParent(follower.Vessel.Identity, out _),
                "the uninjured listener's default personnel preset commits to the split gunship's roof");
            void SwitchResponse(FleetHostileResponse response)
            {
                FleetCommandService.InstallPolicy(follower.command, new FleetBehaviorGraph { initialStateId = "respond",
                    states = new List<FleetBehaviorState> { new FleetBehaviorState { id = "respond",
                        config = new FleetBehaviorConfig { hostileResponse = response, hostileTarget =
                            new FleetTargetSelector { kind = FleetTargetSelectorKind.SpecificSpaceObject,
                                objectId = port.objectId } } } } });
                boarder.Ai.Tick(boarder);
            }
            SwitchResponse(FleetHostileResponse.Flee);
            Check(!universe.HardDocking.IsActive(pursuing) && follower.boarding == null
                && universe.Autopilot.IsActive(follower.Vessel.Identity) && !boarder.FireControl.Target.HasLock,
                "flee cancels the roof approach and releases its claimed cell");
            SetFixtureFoundation(port.map, port.map.Center, foundation, 78305);
            ShipStructureChanges.Notify(port.map);
            SwitchResponse(FleetHostileResponse.DockToTarget);
            Check(follower.boarding == null && !universe.Autopilot.IsCombatOrbit(follower.Vessel.Identity),
                "dock-to-target does not fall back to drilling the attacker");
            CheckApparelThrustRefresh(isolated.Pawn);
        }
        finally { harmony.UnpatchAll(harmony.Id); boardingGuards = null; exitJobs = null; alarmRoom = null; duringBoarderHit = null; }
    }
}
