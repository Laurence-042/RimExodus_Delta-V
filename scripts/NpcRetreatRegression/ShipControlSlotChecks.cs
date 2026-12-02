using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DeltaV;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static readonly Dictionary<DriveSubject, List<ShipControlSource>> observedControlTicks =
        new Dictionary<DriveSubject, List<ShipControlSource>>();
    static DriveSubject injectedVolleyOwner;
    static ShipVolleyIntent injectedVolleyIntent;
    static readonly List<(CompSpaceWeapon weapon, WeaponControlCommand command)> observedFleetCommands =
        new List<(CompSpaceWeapon weapon, WeaponControlCommand command)>();

    static object ActiveAutopilotFlight(ShipAutopilot autopilot, DriveSubject subject)
    {
        var active = (IDictionary)typeof(ShipAutopilot).GetField("active", Private)
            .GetValue(autopilot);
        return active.Contains(subject) ? active[subject] : null;
    }

    static void ObserveControlTick(ShipController __instance)
    {
        if (!observedControlTicks.TryGetValue(__instance.OwnerId, out var sources))
            observedControlTicks[__instance.OwnerId] = sources = new List<ShipControlSource>();
        sources.Add(__instance is PlayerShipController
            ? ShipControlSource.Player : ShipControlSource.Npc);
    }

    static bool InjectPlayerWantsVolley(PlayerShipController __instance, ref bool __result)
    {
        if (__instance.OwnerId != injectedVolleyOwner) return true;
        __result = true;
        return false;
    }

    static bool InjectPlayerVolleyIntent(PlayerShipController __instance,
        ref ShipVolleyIntent intent, ref bool __result)
    {
        if (__instance.OwnerId != injectedVolleyOwner) return true;
        intent = injectedVolleyIntent;
        __result = true;
        return false;
    }

    static bool ObserveFleetWeaponCommand(CompSpaceWeapon weapon,
        WeaponControlCommand command, ref bool __result)
    {
        observedFleetCommands.Add((weapon, command));
        __result = false;
        return false;
    }

    static void CheckShipControlSlots(UniverseManager universe, Faction player, Faction enemy)
    {
        universe.Controls.Reset();
        var oldFactions = Find.World.factionManager;
        var oldConsoleDef = ThingDefOf.PilotConsole;
        bool oldGodMode = DebugSettings.godMode;
        var harmony = new Harmony("DeltaV.Regression.ShipControlSlot");
        Map map = null;
        Map followerFlightMap = null;
        Map followerSecondFlightMap = null;
        MapSpaceObject frame = null;
        MapSpaceObject followerFlight = null;
        MapSpaceObject followerSecondFlight = null;
        CompSpaceShuttle followerHull = null;
        try
        {
            Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
            Set(Find.World.factionManager, "ofPlayer", player);
            Set(player, "relations", new List<FactionRelation>
                { new FactionRelation { other = enemy, kind = FactionRelationKind.Hostile } });
            Set(enemy, "relations", new List<FactionRelation>
                { new FactionRelation { other = player, kind = FactionRelationKind.Hostile } });
            ThingDefOf.PilotConsole = TestBuildingDef("controlSlotConsole");
            map = TestMap(49970);
            frame = new MapSpaceObject(49970, map, new SpacePose(Vector3.forward, 0f));
            universe.objects.Add(frame);
            ShipBase own = AddTestConsole(map, player, 49971).Vessel;
            ShipBase hostile = AddTestConsole(map, enemy, 49972).Vessel;
            ShipBase leader = AddTestConsole(map, player, 49973).Vessel;
            ShipStructureChanges.Notify(map);
            leader.FleetCommand.members = new List<FleetMemberLink>
                { new FleetMemberLink(own.Identity) };
            leader.FleetCommand.Touch();
            universe.Controls.ReconcileOwner(own.Identity, map);

            Check(universe.Controls.For(own) is PlayerShipController
                && universe.Controls.For(hostile) is NpcShipController,
                "control slots route ordinary player and hostile ships to their expected entries");
            ShipControlSlot ownSlot = ControlSlots(universe)[own.Identity];
            ShipControlSlot hostileSlot = ControlSlots(universe)[hostile.Identity];
            DriveSubject boundLeader = (DriveSubject)typeof(FleetBehaviorRuntime)
                .GetField("boundLeader", Private).GetValue(ownSlot.FleetBehavior);
            Check(boundLeader == leader.Identity,
                "owner reconciliation rebuilds fleet relations before the control runtime binds");
            Check(ReferenceEquals(ownSlot.Player.Runtime, ownSlot.Runtime)
                && ReferenceEquals(ownSlot.Npc.Runtime, ownSlot.Runtime)
                && ReferenceEquals(hostileSlot.Player.Runtime, hostileSlot.Runtime)
                && ReferenceEquals(hostileSlot.Npc.Runtime, hostileSlot.Runtime)
                && !ReferenceEquals(ownSlot.Runtime, hostileSlot.Runtime),
                "each identity has one runtime shared only by its player and NPC entries");

            followerHull = AddTestHull(map, player, 49974);
            ShipStructureChanges.Notify(map, building: (Building)followerHull.parent);
            followerHull.fleetCommand.EnsureBehavior();
            followerHull.fleetCommand.behavior.State(followerHull.fleetCommand.activeStateId)
                .config.launch = FleetLaunchMode.FollowLeaderLaunch;
            followerHull.fleetCommand.Touch();
            leader.FleetCommand.members.Add(new FleetMemberLink(followerHull.Vessel.Identity));
            leader.FleetCommand.Touch();
            universe.Fleets.RebuildAndValidate();
            Check(universe.Controls.For(followerHull.Vessel) is PlayerShipController,
                "a parked follow-launch shuttle keeps its player entry before it can drive");
            followerHull.Vessel.Combat.weaponsArmed = false;
            universe.Controls.PrepareNonFoundationLaunch(followerHull.Vessel, automatic: false);
            Check(followerHull.Vessel.EffectiveFireControlMode == ShipFireControlMode.Manual
                && ControlSlots(universe)[followerHull.Vessel.Identity].Player.AutoTask
                    == PlayerAutoTaskKind.Drift
                && !followerHull.Vessel.Combat.weaponsArmed,
                "manual non-foundation launch selects manual drive and fire control without changing armament");
            followerHull.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            universe.Controls.PrepareNonFoundationLaunch(followerHull.Vessel, automatic: true);
            Check(followerHull.Vessel.EffectiveFireControlMode == ShipFireControlMode.Automatic
                && ControlSlots(universe)[followerHull.Vessel.Identity].Player.AutoTask
                    == PlayerAutoTaskKind.Fleet
                && !followerHull.Vessel.Combat.weaponsArmed,
                "automatic non-foundation launch preserves the selected Fleet task and automatic fire control without changing armament");
            followerFlightMap = TestMap(49975);
            followerFlight = new MapSpaceObject(49975, followerFlightMap,
                new SpacePose(Vector3.forward, 0f));
            UnspawnFixture(followerHull, map);
            SpawnFixture(followerHull, followerFlightMap);
            universe.RegisterObject(followerFlight);
            Check(universe.Controls.For(followerHull.Vessel) is NpcShipController
                && ControlSlots(universe)[followerHull.Vessel.Identity].Player.AutoTask
                    == PlayerAutoTaskKind.Fleet,
                "an automatic launch keeps fleet automation when its flight representation becomes driveable");
            ShipControlSlot followerSlot = ControlSlots(universe)[followerHull.Vessel.Identity];
            followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
            Check(universe.Controls.For(followerHull.Vessel) is PlayerShipController
                && followerSlot.Player.AutoTask == PlayerAutoTaskKind.Drift,
                "ordinary rebinding does not overwrite a player's explicit task after the driveable edge");

            var parents = (Dictionary<DriveSubject, DriveSubject>)typeof(FleetCommandService)
                .GetField("parents", Private).GetValue(universe.Fleets);
            parents.Clear();
            followerSecondFlightMap = TestMap(49976);
            followerSecondFlight = new MapSpaceObject(49976, followerSecondFlightMap,
                new SpacePose(Vector3.forward, 0f));
            UnspawnFixture(followerHull, followerFlightMap);
            SpawnFixture(followerHull, followerSecondFlightMap);
            universe.RegisterObject(followerSecondFlight);
            Check(ReferenceEquals(ControlSlots(universe)[followerHull.Vessel.Identity], followerSlot)
                && universe.Controls.For(followerHull.Vessel) is PlayerShipController
                && followerSlot.Player.AutoTask == PlayerAutoTaskKind.Drift,
                "representation rebinding does not infer or overwrite launch automation");

            Check(universe.Fleets.Attach(player, leader.Identity, own.Identity).Accepted
                && universe.Controls.For(own) is PlayerShipController
                && !ownSlot.FleetBehavior.Automatic,
                "a player fleet member stays under player control until fleet automation is selected");
            ownSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
            Check(universe.Controls.For(own) is NpcShipController
                && ownSlot.FleetBehavior.Automatic,
                "selecting fleet automation activates the existing NPC entry and behavior runtime");
            own.Combat.weaponsArmed = true;
            ((NpcShipController)universe.Controls.For(own)).SetCombatReady(false);
            Check(own.Combat.weaponsArmed,
                "follower combat readiness is runtime-only and cannot disarm the vessel");
            hostile.Combat.weaponsArmed = false;
            var hostileController = (NpcShipController)universe.Controls.For(hostile);
            hostileController.SetNpcCombatReady(true);
            bool hostileArmed = hostile.Combat.weaponsArmed;
            hostileController.SetNpcCombatReady(false);
            Check(hostileArmed && !hostile.Combat.weaponsArmed,
                "genuine NPC combat policy still controls its persistent armament explicitly");
            ownSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
            Check(universe.Controls.For(own) is PlayerShipController
                && !ownSlot.FleetBehavior.Automatic,
                "leaving fleet automation returns the same player ship to player control");

            ShipBase coordinated = followerHull.Vessel;
            ThingDef mainProjectile = TestBuildingDef("fleetCommandMainProjectile");
            mainProjectile.comps.Add(new CompProperties_SpaceProjectile
                { speed = 100f, hasMap = false });
            ThingDef secondaryProjectile = TestBuildingDef("fleetCommandSecondaryProjectile");
            secondaryProjectile.comps.Add(new CompProperties_SpaceProjectile
                { speed = 100f, hasMap = false });
            var mainWeapon = new CompSpaceWeapon
            {
                props = new CompProperties_SpaceWeapon
                {
                    projectileDef = mainProjectile,
                    range = 500f
                },
                salvoSet = SpaceWeaponSalvoSet.Main,
                groupNumber = 1,
                aimMode = SpaceWeaponAimMode.Volley
            };
            var secondaryWeapon = new CompSpaceWeapon
            {
                props = new CompProperties_SpaceWeapon
                {
                    projectileDef = secondaryProjectile,
                    range = 500f
                },
                salvoSet = SpaceWeaponSalvoSet.Secondary,
                groupNumber = 1,
                aimMode = SpaceWeaponAimMode.Volley
            };
            AddFixtureComponents(followerHull.parent, mainWeapon, secondaryWeapon);
            coordinated.Combat.weaponsArmed = true;
            coordinated.Combat.SetWeaponGroupMask(SpaceWeaponSalvoSet.Main, 1);
            coordinated.Combat.SetWeaponGroupMask(SpaceWeaponSalvoSet.Secondary, 1);
            coordinated.FleetCommand.EnsureBehavior();
            coordinated.FleetCommand.enabled = true;
            coordinated.FleetCommand.behavior.State(coordinated.FleetCommand.activeStateId)
                .config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            coordinated.FleetCommand.Touch();
            universe.Fleets.RebuildAndValidate();
            followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
            NpcShipController follower = (NpcShipController)universe.Controls.For(coordinated);
            leader.Combat.weaponsArmed = true;
            leader.Combat.fireControlMode = ShipFireControlMode.Manual;
            PlayerShipController leaderController = (PlayerShipController)universe.Controls.For(leader);
            object ordinaryFormationFlight = ActiveAutopilotFlight(
                universe.Autopilot, coordinated.Identity);
            Check(ordinaryFormationFlight != null,
                "a fleet-automatic follower starts on its ordinary formation reference");
            harmony.Patch(AccessTools.PropertyGetter(typeof(PlayerShipController), "WantsVolley"),
                prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerWantsVolley)));
            harmony.Patch(AccessTools.Method(typeof(PlayerShipController), "TryGetVolleyIntent"),
                prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerVolleyIntent)));
            harmony.Patch(AccessTools.Method(typeof(SpaceWeaponService), "ApplyControl"),
                prefix: new HarmonyMethod(typeof(Program), nameof(ObserveFleetWeaponCommand)));
            injectedVolleyOwner = leader.Identity;

            void RunManualCoordination(ShipVolleyIntent intent)
            {
                injectedVolleyIntent = intent;
                bool interception = false;
                leaderController.TickCombat(ref interception, false);
                universe.Controls.DecideFleetFollower(follower, coordinated);
                follower.TickCombat(ref interception, false);
            }

            observedFleetCommands.Clear();
            RunManualCoordination(new ShipVolleyIntent(new Vector2(35f, 24f),
                main: true, secondary: false));
            Check(observedFleetCommands.Count == 2
                && observedFleetCommands.Single(pair => pair.weapon == mainWeapon).command.Source
                    == WeaponControlSource.Automatic
                && observedFleetCommands.Single(pair => pair.weapon == mainWeapon).command.Trigger
                && !observedFleetCommands.Single(pair => pair.weapon == secondaryWeapon).command.Trigger,
                "a coordinating automatic follower receives the leader's main trigger through the real weapon-command path");
            Check(!universe.FleetPlanner.TryApplyManeuver(coordinated)
                && ReferenceEquals(ordinaryFormationFlight,
                    ActiveAutopilotFlight(universe.Autopilot, coordinated.Identity)),
                "manual leader fire control never creates an escort maneuver or replaces ordinary formation navigation");

            observedFleetCommands.Clear();
            RunManualCoordination(new ShipVolleyIntent(new Vector2(36f, 25f),
                main: false, secondary: false));
            Check(observedFleetCommands.Count == 2
                && observedFleetCommands.All(pair => pair.command.Source == WeaponControlSource.Automatic
                    && !pair.command.Trigger),
                "leader aim without a trigger still aims coordinating follower weapons as automatic fire control");

            coordinated.FleetCommand.behavior.State(coordinated.FleetCommand.activeStateId)
                .config.hostileResponse = FleetHostileResponse.Ignore;
            coordinated.FleetCommand.Touch();
            observedFleetCommands.Clear();
            RunManualCoordination(new ShipVolleyIntent(new Vector2(37f, 26f),
                main: true, secondary: true));
            Check(observedFleetCommands.Count == 0,
                "follow-leader with ignore-enemies never receives the leader's manual fire control");

            coordinated.FleetCommand.behavior.State(coordinated.FleetCommand.activeStateId)
                .config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            coordinated.FleetCommand.Touch();
            followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
            universe.Controls.For(coordinated);
            observedFleetCommands.Clear();
            injectedVolleyIntent = new ShipVolleyIntent(new Vector2(38f, 27f),
                main: true, secondary: true);
            bool noInterception = false;
            leaderController.TickCombat(ref noInterception, false);
            Check(observedFleetCommands.Count == 0,
                "a coordinating state without the fleet automatic task is not issued follower fire control");

            followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
            follower = (NpcShipController)universe.Controls.For(coordinated);
            observedFleetCommands.Clear();
            RunManualCoordination(new ShipVolleyIntent(new Vector2(39f, 28f),
                main: false, secondary: true));
            Check(observedFleetCommands.Count == 2
                && !observedFleetCommands.Single(pair => pair.weapon == mainWeapon).command.Trigger
                && observedFleetCommands.Single(pair => pair.weapon == secondaryWeapon).command.Trigger,
                "a coordinating automatic follower preserves the leader's secondary-group trigger");
            universe.FleetPlanner.ClearManualLeader(leader.Identity);
            observedFleetCommands.Clear();
            universe.Controls.DecideFleetFollower(follower, coordinated);
            bool clearedInterception = false;
            follower.TickCombat(ref clearedInterception, false);
            Check(observedFleetCommands.Count == 0,
                "ending leader aim removes transient follower fire without mutating the behavior graph");

            observedFleetCommands.Clear();
            hostile.Combat.weaponsArmed = true;
            followerSecondFlight.pose.position = OrbitSphere.Move(frame.pose.position,
                new Vector2(100f, 0f));
            FleetBehaviorConfig coordinatedConfig = coordinated.FleetCommand.behavior
                .State(coordinated.FleetCommand.activeStateId).config;
            leader.Combat.fireControlMode = ShipFireControlMode.Automatic;

            coordinatedConfig.movement = FleetMovementMode.Stay;
            coordinatedConfig.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            coordinated.FleetCommand.Touch();
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(hostile.Identity));
            Check(!universe.FleetPlanner.TryApplyManeuver(coordinated)
                && universe.FleetPlanner.TryGetFireCommand(coordinated.Identity, out _),
                "automatic strategy fire coordination does not move a member whose current movement is not follow-leader");

            coordinatedConfig.movement = FleetMovementMode.FollowTarget;
            coordinatedConfig.movementTarget.kind = FleetTargetSelectorKind.Leader;
            coordinatedConfig.hostileResponse = FleetHostileResponse.Ignore;
            coordinated.FleetCommand.Touch();
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(hostile.Identity));
            Check(universe.FleetPlanner.TryApplyManeuver(coordinated)
                && !universe.FleetPlanner.TryGetFireCommand(coordinated.Identity, out _),
                "automatic strategy movement follows the follow-leader contract independently of fire coordination");
            object strategyFlight = ActiveAutopilotFlight(universe.Autopilot, coordinated.Identity);
            Check(strategyFlight != null && universe.FleetPlanner.TryApplyManeuver(coordinated)
                && ReferenceEquals(strategyFlight,
                    ActiveAutopilotFlight(universe.Autopilot, coordinated.Identity)),
                "reapplying an unchanged strategy maneuver preserves the existing MPC flight");

            coordinatedConfig.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            coordinated.FleetCommand.Touch();
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(hostile.Identity));
            universe.Controls.DecideFleetFollower(follower, coordinated);
            bool strategyInterception = false;
            follower.TickCombat(ref strategyInterception, false);
            Check(observedFleetCommands.Count > 0
                && observedFleetCommands.All(pair => pair.command.Source == WeaponControlSource.Automatic),
                "a leader strategy target reaches coordinating follower weapons through automatic fire control");
            leader.Combat.fireControlMode = ShipFireControlMode.Manual;
            Check(!universe.FleetPlanner.TryApplyManeuver(coordinated)
                && !universe.FleetPlanner.TryGetFireCommand(coordinated.Identity, out _),
                "switching the leader to manual fire control invalidates stale automatic strategy movement and fire");

            ShipBase nested = AddTestConsole(map, player, 49977).Vessel;
            ShipStructureChanges.Notify(map);
            nested.FleetCommand.EnsureBehavior();
            FleetBehaviorConfig nestedConfig = nested.FleetCommand.behavior
                .State(nested.FleetCommand.activeStateId).config;
            nestedConfig.movement = FleetMovementMode.FollowTarget;
            nestedConfig.movementTarget.kind = FleetTargetSelectorKind.Leader;
            nestedConfig.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
            nested.FleetCommand.enabled = true;
            nested.FleetCommand.Touch();
            coordinated.FleetCommand.members ??= new List<FleetMemberLink>();
            coordinated.FleetCommand.members.Add(new FleetMemberLink(nested.Identity));
            coordinated.FleetCommand.Touch();
            universe.Fleets.RebuildAndValidate();
            universe.Controls.For(nested);
            ShipControlSlot nestedSlot = ControlSlots(universe)[nested.Identity];
            nestedSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
            universe.Controls.For(nested);
            var inheritedManual = new FleetFireCommand(leader.Identity,
                CombatTarget.ForShip(hostile.Identity), FleetFireCommandKind.ManualAim,
                fireMain: true, fireSecondary: false, issuedTick: Find.TickManager.TicksGame);
            universe.FleetPlanner.Relay(coordinated, inheritedManual);
            Check(!universe.FleetPlanner.TryApplyManeuver(nested)
                && universe.FleetPlanner.TryGetFireCommand(nested.Identity,
                    out FleetFireCommand nestedFire)
                && nestedFire.Kind == FleetFireCommandKind.ManualAim,
                "nested relay forwards inherited manual fire without creating a lower-level escort maneuver");
            universe.FleetPlanner.ClearLeader(leader.Identity);
            followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
            universe.Controls.For(coordinated);

            harmony.Patch(AccessTools.Method(typeof(ShipController), "TickCombat"),
                prefix: new HarmonyMethod(typeof(Program), nameof(ObserveControlTick)));
            observedControlTicks.Clear();
            universe.Controls.Tick();
            Check(observedControlTicks.TryGetValue(own.Identity, out var ownTicks)
                && ownTicks.Count == 1 && ownTicks[0] == ShipControlSource.Player
                && observedControlTicks.TryGetValue(hostile.Identity, out var hostileTicks)
                && hostileTicks.Count == 1 && hostileTicks[0] == ShipControlSource.Npc,
                "one active controller per slot supplies the combat tick");

            DebugSettings.godMode = true;
            PlayerShipController takeover = universe.Controls.PlayerFor(hostile, debugTakeover: true);
            Check(ReferenceEquals(takeover, hostileSlot.Player)
                && hostileSlot.ActiveSource == ShipControlSource.Player
                && ReferenceEquals(hostileSlot.Runtime, takeover.Runtime),
                "explicit takeover activates the existing player entry without replacing runtime state");
            observedControlTicks.Clear();
            observedFleetCommands.Clear();
            injectedVolleyOwner = default;
            universe.Controls.Tick();
            Check(observedControlTicks.TryGetValue(hostile.Identity, out hostileTicks)
                && hostileTicks.Count == 1 && hostileTicks[0] == ShipControlSource.Player,
                "dormant NPC entry cannot add a second combat tick during player takeover");

            DebugSettings.godMode = false;
            Check(universe.Controls.For(hostile) is NpcShipController
                && ReferenceEquals(ControlSlots(universe)[hostile.Identity], hostileSlot)
                && ReferenceEquals(ControlSlots(universe)[hostile.Identity].Runtime, hostileSlot.Runtime),
                "ending takeover restores the NPC entry on the same slot and runtime");
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            observedControlTicks.Clear();
            observedFleetCommands.Clear();
            injectedVolleyOwner = default;
            DebugSettings.godMode = oldGodMode;
            universe.Controls.Reset();
            if (followerHull?.parent?.Spawned == true)
                UnspawnFixture(followerHull, followerHull.parent.Map);
            if (followerSecondFlight != null) universe.objects.Remove(followerSecondFlight);
            if (followerSecondFlightMap != null) Find.Maps.Remove(followerSecondFlightMap);
            if (followerFlight != null) universe.objects.Remove(followerFlight);
            if (followerFlightMap != null) Find.Maps.Remove(followerFlightMap);
            if (frame != null) universe.objects.Remove(frame);
            if (map != null) Find.Maps.Remove(map);
            Find.World.factionManager = oldFactions;
            ThingDefOf.PilotConsole = oldConsoleDef;
            ShipRegistry.ClearCaches();
        }
    }
}
