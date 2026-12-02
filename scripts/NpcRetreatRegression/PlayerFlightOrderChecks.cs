using System;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckPlayerFlightOrders(UniverseManager universe)
    {
        Check(CollisionCalls(AccessTools.Method(typeof(PilotService), "ComposePlayerCommand"))
                .Any(method => method.DeclaringType == typeof(TractorLinkService)
                    && method.Name == "TryGetOperatorForce"),
            "flight assist preserves grapple-driven translation and torque as operator input");
        Type grappleLink = typeof(TractorLinkService).GetNestedType("GrappleLink",
            BindingFlags.NonPublic);
        Check(grappleLink?.GetField("docking",
                BindingFlags.Instance | BindingFlags.NonPublic) != null
            && typeof(TractorLinkService).GetMethod("CancelDocking",
                BindingFlags.Instance | BindingFlags.NonPublic) != null,
            "manual operator force and docking-owned capture links keep separate lifecycles");
        CheckShipControlSave();
        CheckPlayerControlAuthority(universe);
        Type goalType = typeof(ShipAutopilot).Assembly.GetType("DeltaV.PlayerNavigationTarget", true);
        ConstructorInfo constructor = goalType.GetConstructor(Private, null,
            new[] { typeof(Vector3), typeof(float), typeof(int), typeof(Vector2) }, null);
        MethodInfo reference = goalType.GetMethod("Reference", Private);
        MethodInfo valid = goalType.GetMethod("Valid", Private);
        const float absoluteAngle = .73f;
        Vector3 fixedPosition = OrbitSphere.Move(Vector3.forward, new Vector2(24f, -8f));
        object fixedGoal = constructor.Invoke(new object[] { fixedPosition, absoluteAngle, 0, Vector2.zero });
        SpacePose fixedPose = (SpacePose)reference.Invoke(fixedGoal, new object[] { universe });
        Check(OrbitSphere.ArcCells(fixedPose.position, fixedPosition) < .001f
            && fixedPose.velocity == Vector2.zero && fixedPose.angularVelocity == 0f
            && Mathf.Abs(SpaceTransform.WrapAngle(fixedPose.angle - absoluteAngle)) < 1e-6f,
            "fixed player target freezes position and absolute heading with zero target velocity");

        var host = new SpaceObject(49991, new SpacePose(Vector3.forward, .29f)
            { velocity = new Vector2(2f, -1f), angularVelocity = .12f });
        universe.objects.Add(host);
        Set(universe, "objectById", null);
        Vector2 offset = new Vector2(35f, -21f);
        Vector3 selectedPosition = SpaceTransform.ShipLocalToUniverse(host.pose, offset);
        Vector2 confirmedOffset = SpaceTransform.UniverseToShipLocal(host, selectedPosition);
        object movingGoal = constructor.Invoke(new object[]
            { selectedPosition, absoluteAngle, host.objectId, confirmedOffset });
        Check((bool)valid.Invoke(movingGoal,
            new object[] { universe, new DriveSubject(0, 49990) }),
            "visible host target is valid while the selected object exists");
        foreach (float rotation in new[] { .29f, 1.13f })
        {
            host.pose.angle = rotation;
            SpacePose actual = (SpacePose)reference.Invoke(movingGoal, new object[] { universe });
            SpacePose expected = SpaceTransform.RigidPointPose(host.pose, confirmedOffset, 0f);
            Check(OrbitSphere.ArcCells(actual.position, expected.position) < .001f
                && (actual.velocity - expected.velocity).sqrMagnitude < 1e-7f
                && Mathf.Abs(SpaceTransform.WrapAngle(actual.angle - absoluteAngle)) < 1e-6f
                && actual.angularVelocity == 0f,
                "rotating host moves target point and v+omega cross r without rotating the absolute heading");
        }
        universe.objects.Remove(host);
        Set(universe, "objectById", null);
        Check(!(bool)valid.Invoke(movingGoal,
            new object[] { universe, new DriveSubject(0, 49990) }),
            "removing the reference invalidates the moving player target");

        ConstructorInfo longConstructor = goalType.GetConstructor(Private, null,
            new[] { typeof(Vector3), typeof(float), typeof(int), typeof(Vector2), typeof(bool) }, null);
        object longGoal = longConstructor.Invoke(new object[]
            { selectedPosition, absoluteAngle, host.objectId, confirmedOffset, true });
        Check((bool)goalType.GetField("LongRange", Private).GetValue(longGoal),
            "star-map navigation marks only its confirmed target as a long-range route");

        universe.objects.Add(host);
        Set(universe, "objectById", null);
        Vector3 referenceOrigin = host.pose.position;
        Vector2 inertialOffset = new Vector2(42f, -17f);
        ConstructorInfo perimeterConstructor = goalType.GetConstructor(Private, null,
            new[] { typeof(Vector3), typeof(float), typeof(int), typeof(Vector2),
                typeof(bool), typeof(bool) }, null);
        object perimeterGoal = perimeterConstructor.Invoke(new object[]
            { referenceOrigin, absoluteAngle, host.objectId, inertialOffset, true, true });
        Vector3 initialPerimeter = OrbitSphere.Move(referenceOrigin, inertialOffset);
        host.pose.angle += 1.7f;
        host.pose.angularVelocity = .8f;
        SpacePose spinReference = (SpacePose)reference.Invoke(perimeterGoal, new object[] { universe });
        Check(OrbitSphere.ArcCells(spinReference.position, initialPerimeter) < .001f
            && spinReference.velocity == SpaceTransform.TransportVelocity(host.pose, initialPerimeter)
            && spinReference.angularVelocity == 0f,
            "star-map perimeter ignores target spin and inherits only origin translation");
        host.pose.position = OrbitSphere.Move(referenceOrigin, new Vector2(90f, 25f));
        host.pose.velocity = new Vector2(3f, -2f);
        Vector2 transportedOffset = SpaceTransform.TransportTangent(inertialOffset,
            referenceOrigin, host.pose.position);
        Vector3 movedPerimeter = OrbitSphere.Move(host.pose.position, transportedOffset);
        SpacePose movedReference = (SpacePose)reference.Invoke(perimeterGoal, new object[] { universe });
        Check(OrbitSphere.ArcCells(movedReference.position, movedPerimeter) < .001f
            && (movedReference.velocity - SpaceTransform.TransportVelocity(host.pose,
                movedPerimeter)).sqrMagnitude < 1e-7f,
            "star-map perimeter follows target translation without becoming a rotating rigid point");
        universe.objects.Remove(host);
        Set(universe, "objectById", null);

        Type taskType = typeof(ShipAutopilot).Assembly.GetType("DeltaV.PlayerAutoTaskKind", true);
        Type controllerType = typeof(PlayerShipController);
        var taskOwner = new DriveSubject(0, 49990);
        var taskRuntime = new ShipControlRuntime(universe, taskOwner);
        var anchor = new CompDeltaVPilotConsole { shipId = taskOwner.key, isMain = true };
        taskRuntime.BindShip(anchor.AnchoredVessel);
        object controller = controllerType.GetConstructor(Private, null,
            new[] { typeof(UniverseManager), typeof(DriveSubject), typeof(ShipControlRuntime) }, null)
            .Invoke(new object[] { universe, taskOwner, taskRuntime });
        MethodInfo replace = controllerType.GetMethod("ReplaceAutoTask", Private);
        MethodInfo clear = controllerType.GetMethod("ClearAutoTask", Private);
        MethodInfo resume = controllerType.GetMethod("ResumeAutoTask", Private);
        object task(string name) => Enum.Parse(taskType, name);
        string current() => anchor.AnchoredVessel.Control.task.ToString();
        replace.Invoke(controller, new[] { task("Navigate"), fixedGoal, false, null, null });
        Check(current() == "Navigate", "confirmed navigation becomes the sole player auto task");
        replace.Invoke(controller, new[] { task("Combat"), null, false, null, null });
        clear.Invoke(controller, new[] { task("Navigate") });
        Check(current() == "Combat", "replaced navigation cannot clear a newer combat task");
        resume.Invoke(controller, null);
        Check(current() == "Combat", "losing the flight representation preserves the selected task");
        replace.Invoke(controller, new[] { task("SoftDock"), null, false, null, null });
        resume.Invoke(controller, null);
        Check(current() == "SoftDock", "failed soft docking guidance preserves the player's selected task");
        replace.Invoke(controller, new[] { task("Drift"), null, false, null, null });
        Check(current() == "Drift", "the player can replace stopped soft docking guidance");
        taskRuntime.Dispose();
    }

    static void CheckShipControlSave()
    {
        ShipBase Vessel(ThingComp anchor) => anchor switch
        {
            CompDeltaVPilotConsole console => console.AnchoredVessel,
            CompPawnFleetCommand pawn => pawn.Vessel,
            CompSpaceShuttle shuttle => shuttle.Vessel,
            _ => throw new ArgumentException()
        };
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "ship-control.xml");
        foreach (ThingComp anchor in new ThingComp[] { new CompDeltaVPilotConsole { isMain = true },
            new CompSpaceShuttle(), new CompEvaSuit(), new CompPawnFleetCommand() })
        foreach (PlayerAutoTaskKind task in Enum.GetValues(typeof(PlayerAutoTaskKind)))
        {
            ShipBase original = Vessel(anchor);
            original.Control.Select(task,
                new PlayerNavigationTarget(Vector3.up, .6f, 21, Vector2.right, true, true),
                new SyncTarget { hostId = 55, relativeAngle = .5f },
                new SoftDockTarget { sourcePortId = 60, targetPortId = 61, targetObjectId = 62 });
            original.Control.controlMode = ShipControlMode.Manual;
            original.Control.collisionAvoidance = false;
            var enemy = new DriveSubject(0, 121, DriveSubjectKind.Personnel);
            original.Combat.orderedTarget = new ShipCombatOrder(CombatTarget.ForShip(enemy));
            original.Combat.orderedParts.Clear();
            original.Combat.orderedParts.Add(new ShipCombatOrder(CombatTarget.ForShip(enemy, 25)));
            try
            {
                Scribe.saver.InitSaving(path, "anchor");
                anchor.PostExposeData();
                Scribe.saver.FinalizeSaving();
                var restored = (ThingComp)Activator.CreateInstance(anchor.GetType());
                Scribe.loader.InitLoading(path);
                restored.PostExposeData();
                Scribe.loader.FinalizeLoading();
                ShipBase ship = Vessel(restored);
                var control = ship.Control;
                var nav = control.navigationTarget;
                Check(control.task == task && control.controlMode == ShipControlMode.Manual
                    && !control.collisionAvoidance && !ReferenceEquals(control, original.Control)
                    && (task == PlayerAutoTaskKind.Navigate ? nav?.ReferenceObjectId == 21
                        && nav.Position == Vector3.up && nav.Angle == .6f && nav.ReferenceOffset == Vector2.right
                        && nav.LongRange && nav.TranslationOnly : nav == null)
                    && (task == PlayerAutoTaskKind.Sync ? control.syncTarget?.hostId == 55
                        && control.syncTarget.relativeAngle == .5f : control.syncTarget == null)
                    && (task == PlayerAutoTaskKind.SoftDock ? control.softDockTarget?.sourcePortId == 60
                        && control.softDockTarget.targetPortId == 61 && control.softDockTarget.targetObjectId == 62
                        : control.softDockTarget == null)
                    && ship.Combat.orderedTarget?.Target.Ship == enemy
                    && ship.Combat.orderedParts.Single().Target == CombatTarget.ForShip(enemy, 25),
                    $"real Scribe restores {task} and explicit combat orders on {ship.GetType().Name}");
                if (task is PlayerAutoTaskKind.Sync or PlayerAutoTaskKind.Navigate or PlayerAutoTaskKind.SoftDock)
                {
                    control.ValidateLoadedTargets(Current.Game.GetComponent<UniverseManager>());
                    Check(control.task == PlayerAutoTaskKind.Drift && control.syncTarget == null
                        && control.navigationTarget == null && control.softDockTarget == null
                        && control.controlMode == ShipControlMode.Manual,
                        $"missing saved {task} target releases only that task on {ship.GetType().Name}");
                }
            }
            finally { Scribe.ForceStop(); }
        }
    }

    static void CheckPlayerControlAuthority(UniverseManager universe)
    {
        var language = new Harmony("DeltaV.Regression.StrategyPanelLanguage");
        language.Patch(AccessTools.PropertyGetter(typeof(Find), "ActiveLanguageWorker"),
            prefix: new HarmonyMethod(typeof(Program), nameof(WeaponMenuLanguage)));
        var player = (Faction)Raw(typeof(Faction));
        var enemy = (Faction)Raw(typeof(Faction));
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = enemy, kind = FactionRelationKind.Hostile } });
        Set(enemy, "relations", new List<FactionRelation> { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
        var oldFactions = Find.World.factionManager;
        bool oldGodMode = DebugSettings.godMode;
        var oldConsoleDef = ThingDefOf.PilotConsole;
        Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
        Set(Find.World.factionManager, "ofPlayer", player);
        ThingDefOf.PilotConsole = TestBuildingDef("AuthorityConsole");
        var map = TestMap(49980);
        var frame = new MapSpaceObject(49980, map, new SpacePose(Vector3.forward, 0));
        universe.objects.Add(frame);
        try
        {
            var own = AddTestConsole(map, player, 49981);
            var foreign = AddTestConsole(map, enemy, 49982);
            var shuttle = AddTestHull(map, enemy, 49983);
            var foreignAi = new CompShipCombatAI { parent = foreign.parent };
            foreign.parent.AllComps.Add(foreignAi);
            ShipStructureChanges.Notify(map);
            var mixedEditor = new Dialog_CombatStrategy(shuttle.Vessel);
            Check(ReferenceEquals(AccessTools.Field(typeof(Dialog_CombatStrategy), "owner").GetValue(mixedEditor), shuttle.Vessel)
                && !new[] { "DrawFilter", "DrawTacticOptions" }.SelectMany(method =>
                    CollisionCalls(AccessTools.Method(typeof(Dialog_CombatStrategy), method))).Any(m => m.Name == "ShipOf"),
                "strategy filters and pose preview retain the selected hull on a multi-ship map");
            CheckFlightKeysDoNotTakeOver(universe, own.Vessel);
            CheckFocusedFlightActivation(universe, own.Vessel, shuttle.Vessel);
            foreach (bool godMode in new[] { false, true })
            {
                DebugSettings.godMode = godMode;
                Check(universe.Pilot.CanPlayerControl(own.Vessel)
                    && universe.Pilot.CanPlayerControl(foreign.Vessel) == godMode
                    && universe.Pilot.CanPlayerControl(shuttle.Vessel) == godMode,
                    "mixed-map authority permits foreign anchors only in God Mode=" + godMode);
                Check(universe.Controls.For(own.Vessel) is PlayerShipController
                    && universe.Controls.For(foreign.Vessel) is NpcShipController,
                    "God Mode alone leaves foreign ships under NPC control=" + godMode);
                ShipControlSlot foreignSlot = ControlSlots(universe)[foreign.Vessel.Identity];
                ShipControlRuntime foreignRuntime = foreignSlot.Runtime;
                Check(ReferenceEquals(foreignSlot.Player.Runtime, foreignRuntime)
                    && ReferenceEquals(foreignSlot.Npc.Runtime, foreignRuntime)
                    && ReferenceEquals(foreignSlot.Player.FireControl, foreignSlot.Npc.FireControl),
                    "player and NPC entries share one stable ship-control runtime");
                var npc = universe.Controls.ExistingFor(foreign.Vessel);
                var panel = typeof(ShipBase).GetProperty("PanelController", Private).GetValue(foreign.Vessel);
                var before = new List<PilotPanelAction>(); var after = new List<PilotPanelAction>();
                foreign.Vessel.CollectCombatPanelActions(false, before, after);
                Check(ReferenceEquals(panel, npc) && ReferenceEquals(universe.Controls.ExistingFor(foreign.Vessel), npc),
                    "reading sidebar actions preserves NPC controller and decisions, God Mode=" + godMode);
                Check(foreignAi.CanEdit == godMode && (after.Count > 0) == godMode,
                    "enemy strategy edit and sidebar actions require God Mode=" + godMode);
                if (godMode)
                {
                    var original = foreign.Vessel.Combat.strategy;
                    var editor = new Dialog_CombatStrategy(foreign.Vessel);
                    Check(ReferenceEquals(foreign.Vessel.Combat.strategy, original)
                        && ReferenceEquals(universe.Controls.ExistingFor(foreign.Vessel), npc),
                        "opening enemy strategy editor neither applies a draft nor takes over NPC control");
                    DebugSettings.godMode = false;
                    editor.Apply();
                    Check(ReferenceEquals(foreign.Vessel.Combat.strategy, original), "revoking God Mode before confirmation prevents enemy strategy writes");
                    DebugSettings.godMode = true;
                }
                var takeover = Call(universe.Pilot, "ControllerFor", PilotTarget.Of(foreign.Vessel));
                Check((takeover is PlayerShipController) == godMode,
                    "explicit foreign ship takeover requires God Mode=" + godMode);
                if (takeover is PlayerShipController debugController)
                {
                    Check(ReferenceEquals(debugController, foreignSlot.Player)
                        && ReferenceEquals(ControlSlots(universe)[foreign.Vessel.Identity], foreignSlot)
                        && ReferenceEquals(debugController.Runtime, foreignRuntime),
                        "God Mode takeover switches the existing slot without replacing its runtime");
                    debugController.Enter(PilotTarget.Of(foreign.Vessel));
                    Set(universe.Pilot, "activePlayerController", debugController);
                    Check(ReferenceEquals(universe.Controls.For(foreign.Vessel), debugController),
                        "active God Mode takeover survives controller lookup");
                    DebugSettings.godMode = false;
                    Check(universe.Controls.For(foreign.Vessel) is NpcShipController
                        && ReferenceEquals(ControlSlots(universe)[foreign.Vessel.Identity], foreignSlot)
                        && ReferenceEquals(ControlSlots(universe)[foreign.Vessel.Identity].Runtime, foreignRuntime)
                        && !universe.Pilot.PilotedTarget(universe).IsValid,
                        "turning off God Mode releases the foreign ship and clears manual control");
                }
            }
            Set(typeof(Thing), foreign.parent, "factionInt", player);
            universe.Controls.ReconcileOwner(foreign.Vessel.Identity);
            Check(universe.Controls.For(foreign.Vessel) is PlayerShipController,
                "claiming the actual main console grants player control");
            Set(typeof(Thing), foreign.parent, "factionInt", enemy);
            universe.Controls.ReconcileOwner(foreign.Vessel.Identity);
            Check(universe.Controls.For(foreign.Vessel) is NpcShipController,
                "losing the main console revokes ordinary player control");
        }
        finally
        {
            language.UnpatchAll(language.Id);
            universe.Controls.Reset();
            universe.objects.Remove(frame);
            Find.Maps.Remove(map);
            Find.World.factionManager = oldFactions;
            DebugSettings.godMode = oldGodMode;
            ThingDefOf.PilotConsole = oldConsoleDef;
        }
    }

    static Map flightInputMap;
    static int focusedPilotEntries;
    static bool CountFocusedPilotEntry() { focusedPilotEntries++; return false; }

    static void CheckFocusedFlightActivation(UniverseManager universe, ShipBase foundation, ShipBase shuttle)
    {
        var patch = new Harmony("DeltaV.Regression.FocusedPiloting");
        bool oldGodMode = DebugSettings.godMode;
        Faction oldFaction = shuttle.Anchor.Faction;
        try
        {
            DebugSettings.godMode = false;
            Set(typeof(Thing), shuttle.Anchor, "factionInt", foundation.Faction);
            patch.Patch(AccessTools.Method(typeof(PilotService), "SelectedShipOnMap"),
                prefix: new HarmonyMethod(typeof(Program), nameof(FlightSelection)));
            patch.Patch(AccessTools.Method(typeof(PilotService), "Enter",
                    new[] { typeof(UniverseManager), typeof(ShipBase) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(CountFocusedPilotEntry)));
            focusedPilotEntries = 0;
            flightInputShip = foundation;
            Call(universe.Controls, "ActivateFocusedVessel", foundation.Map);
            Check(focusedPilotEntries == 0, "focusing an idle foundation ship does not enter manual piloting");
            flightInputShip = shuttle;
            Call(universe.Controls, "ActivateFocusedVessel", shuttle.Map);
            Check(focusedPilotEntries == 1, "focusing an idle non-foundation craft enters manual piloting");
            foreach (string task in new[] { "Navigate", "Sync", "Combat", "SoftDock" })
            {
                shuttle.Control.Select((PlayerAutoTaskKind)Enum.Parse(typeof(PlayerAutoTaskKind), task));
                Call(universe.Controls, "ActivateFocusedVessel", shuttle.Map);
                Check(focusedPilotEntries == 1 && shuttle.Control.task.ToString() == task,
                    "focusing a non-foundation craft preserves active automatic task=" + task);
            }
            shuttle.Control.Select(PlayerAutoTaskKind.Drift);
        }
        finally
        {
            patch.UnpatchAll(patch.Id);
            Set(typeof(Thing), shuttle.Anchor, "factionInt", oldFaction);
            universe.Controls.ReconcileOwner(shuttle.Identity);
            DebugSettings.godMode = oldGodMode;
            flightInputShip = null;
            focusedPilotEntries = 0;
        }
    }

    static ShipBase flightInputShip;
    static bool FlightMap(ref Map __result) { __result = flightInputMap; return false; }
    static bool FlightSelection(ref ShipBase __result) { __result = flightInputShip; return false; }
    static bool NoKeyRebuild() => false;

    static void CheckFlightKeysDoNotTakeOver(UniverseManager universe, ShipBase ship)
    {
        var patch = new Harmony("DeltaV.Regression.ExplicitPiloting");
        Type bridge = typeof(PilotService).Assembly.GetType("DeltaV.PilotKeyBridge", true);
        var keys = (HashSet<KeyCode>)AccessTools.Field(bridge, "ActiveKeys").GetValue(null);
        var oldKeys = new HashSet<KeyCode>(keys);
        var suppress = AccessTools.Field(bridge, "SuppressVanillaKeys");
        bool oldSuppress = (bool)suppress.GetValue(null);
        flightInputMap = ship.Map; flightInputShip = ship;
        try
        {
            keys.Clear();
            patch.Patch(AccessTools.PropertyGetter(typeof(Find), "CurrentMap"), prefix: new HarmonyMethod(typeof(Program), nameof(FlightMap)));
            patch.Patch(AccessTools.Method(typeof(PilotService), "SelectedShipOnMap"), prefix: new HarmonyMethod(typeof(Program), nameof(FlightSelection)));
            patch.Patch(AccessTools.Method(typeof(PilotService), "RebuildPilotKeySet"), prefix: new HarmonyMethod(typeof(Program), nameof(NoKeyRebuild)));
            Check(PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(PilotService), "UpdateFrameState"))
                .All(i => i.operand is not MethodInfo method || method.Name != "SampleInput"),
                "frame state maintenance never samples flight keys for implicit takeover");
            var controller = (PlayerShipController)Call(universe.Pilot, "ControllerFor", PilotTarget.Of(ship));
            Check(universe.Pilot.GetControlState(ship) == PilotControlStatus.Autopilot,
                "non-piloted player ship starts in automatic control");
            suppress.SetValue(null, true);
            universe.Pilot.UpdateFrameState(universe);
            Check(!universe.Pilot.PilotedTarget(universe).IsValid
                && !(bool)suppress.GetValue(null),
                "automatic control leaves camera/building keys available without entering piloting");

            controller.Enter(PilotTarget.Of(ship));
            Set(universe.Pilot, "activePlayerController", controller);
            universe.Pilot.UpdateFrameState(universe);
            Check(universe.Pilot.PilotedTarget(universe).IsValid && (bool)suppress.GetValue(null),
                "explicit manual session still suppresses overlapping vanilla keys");
            controller.Exit(); Set(universe.Pilot, "activePlayerController", null);
            universe.Pilot.UpdateFrameState(universe);
            Check(!(bool)suppress.GetValue(null),
                "leaving piloting restores vanilla keys without implicit takeover");
        }
        finally
        {
            patch.UnpatchAll(patch.Id); keys.Clear(); keys.UnionWith(oldKeys);
            suppress.SetValue(null, oldSuppress); flightInputMap = null; flightInputShip = null;
        }
    }
}
