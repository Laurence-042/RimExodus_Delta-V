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

    static void CheckControlOwnership(UniverseManager universe)
    {
        Map map = FleetMap(universe, 49970).map;
        var player = Faction.OfPlayer;
        var enemy = FleetEnemy;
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
        var harmony = new Harmony("DeltaV.Regression.FleetControlTick");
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

    static void CheckLaunchControlRebinding(UniverseManager universe)
    {
        var player = Faction.OfPlayer;
        Map map = FleetMap(universe, 49970).map;
        ShipBase leader = AddTestConsole(map, player, 49973).Vessel;
        var followerHull = AddTestHull(map, player, 49974);
        ShipStructureChanges.Notify(map, building: (Building)followerHull.parent);
        followerHull.fleetCommand.EnsureBehavior();
        followerHull.fleetCommand.behavior.State(followerHull.fleetCommand.activeStateId)
            .config.launch = FleetLaunchMode.FollowLeaderLaunch;
        followerHull.fleetCommand.Touch();
        leader.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(followerHull.Vessel.Identity) };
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
        var followerFlightMap = TestMap(49975);
        var followerFlight = new MapSpaceObject(49975, followerFlightMap,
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
        var followerSecondFlightMap = TestMap(49976);
        var followerSecondFlight = new MapSpaceObject(49976, followerSecondFlightMap,
            new SpacePose(Vector3.forward, 0f));
        UnspawnFixture(followerHull, followerFlightMap);
        SpawnFixture(followerHull, followerSecondFlightMap);
        universe.RegisterObject(followerSecondFlight);
        Check(ReferenceEquals(ControlSlots(universe)[followerHull.Vessel.Identity], followerSlot)
            && universe.Controls.For(followerHull.Vessel) is PlayerShipController
            && followerSlot.Player.AutoTask == PlayerAutoTaskKind.Drift,
            "representation rebinding does not infer or overwrite launch automation");
    }

    static (ShipBase leader, CompSpaceShuttle hull) FleetFlightPair(UniverseManager universe)
    {
        var player = Faction.OfPlayer;
        Map leaderMap = FleetMap(universe, 49970).map;
        ShipBase leader = AddTestConsole(leaderMap, player, 49973).Vessel;
        Map flightMap = TestMap(49976);
        CompSpaceShuttle hull = AddTestHull(flightMap, player, 49974);
        universe.RegisterObject(new MapSpaceObject(49976, flightMap,
            new SpacePose(OrbitSphere.Move(Vector3.forward, new Vector2(100f, 0f)), 0f)));
        ShipStructureChanges.Notify(leaderMap);
        ShipStructureChanges.Notify(flightMap);
        leader.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(hull.Vessel.Identity) };
        leader.FleetCommand.Touch();
        hull.fleetCommand.EnsureBehavior();
        hull.fleetCommand.behavior.State(hull.fleetCommand.activeStateId)
            .config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        hull.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.Controls.For(hull.Vessel);
        ControlSlots(universe)[hull.Vessel.Identity].Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
        return (leader, hull);
    }

    static (CompSpaceWeapon main, CompSpaceWeapon secondary) FleetWeapons(CompSpaceShuttle hull)
    {
        CompSpaceWeapon AddWeapon(SpaceWeaponSalvoSet salvo)
        {
            ThingDef projectile = TestBuildingDef("fleetCommand" + salvo + "Projectile");
            projectile.comps.Add(new CompProperties_SpaceProjectile { speed = 100f, hasMap = false });
            return new CompSpaceWeapon {
                props = new CompProperties_SpaceWeapon { projectileDef = projectile, range = 500f },
                salvoSet = salvo, groupNumber = 1, aimMode = SpaceWeaponAimMode.Volley
            };
        }
        var main = AddWeapon(SpaceWeaponSalvoSet.Main);
        var secondary = AddWeapon(SpaceWeaponSalvoSet.Secondary);
        AddFixtureComponents(hull.parent, main, secondary);
        hull.Vessel.Combat.weaponsArmed = true;
        hull.Vessel.Combat.SetWeaponGroupMask(SpaceWeaponSalvoSet.Main, 1);
        hull.Vessel.Combat.SetWeaponGroupMask(SpaceWeaponSalvoSet.Secondary, 1);
        return (main, secondary);
    }

    static Harmony ObserveFleetWeapons()
    {
        var harmony = new Harmony("DeltaV.Regression.FleetWeapons");
        harmony.Patch(AccessTools.Method(typeof(SpaceWeaponService), "ApplyControl"),
            prefix: new HarmonyMethod(typeof(Program), nameof(ObserveFleetWeaponCommand)));
        return harmony;
    }

    static void CheckManualFleetFire(UniverseManager universe)
    {
        var (leader, hull) = FleetFlightPair(universe);
        ShipBase coordinated = hull.Vessel;
        var (mainWeapon, secondaryWeapon) = FleetWeapons(hull);
        var droneMap = FleetMap(universe, 49876);
        var drone = AddTestHull(droneMap.map, Faction.OfPlayer, 49877,
            new CompEscortDrone { props = new CompProperties_EscortDrone() });
        drone.fleetCommand.EnsureBehavior();
        drone.fleetCommand.behavior.State(drone.fleetCommand.activeStateId).config.hostileResponse =
            FleetHostileResponse.CoordinateWithLeader;
        leader.FleetCommand.members.Add(new FleetMemberLink(drone.Vessel.Identity));
        universe.Fleets.RebuildAndValidate();
        universe.Controls.For(drone.Vessel);
        ControlSlots(universe)[drone.Vessel.Identity].Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
        universe.Controls.For(drone.Vessel);
        var followerSlot = ControlSlots(universe)[coordinated.Identity];
        NpcShipController follower = (NpcShipController)universe.Controls.For(coordinated);
        leader.Combat.weaponsArmed = true;
        leader.Combat.fireControlMode = ShipFireControlMode.Manual;
        PlayerShipController leaderController = (PlayerShipController)universe.Controls.For(leader);
        object ordinaryFormationFlight = ActiveAutopilotFlight(
            universe.Autopilot, coordinated.Identity);
        Check(ordinaryFormationFlight != null,
            "a fleet-automatic follower starts on its ordinary formation reference");
        var harmony = ObserveFleetWeapons();
        harmony.Patch(AccessTools.PropertyGetter(typeof(PlayerShipController), "WantsVolley"),
            prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerWantsVolley)));
        harmony.Patch(AccessTools.Method(typeof(PlayerShipController), "TryGetVolleyIntent"),
            prefix: new HarmonyMethod(typeof(Program), nameof(InjectPlayerVolleyIntent)));
        injectedVolleyOwner = leader.Identity;

        void RunManualCoordination(ShipVolleyIntent intent)
        {
            injectedVolleyIntent = intent;
            bool interception = false;
            leaderController.TickCombat(ref interception, false);
            universe.Controls.DecideFleetFollower(follower, coordinated);
            follower.TickCombat(ref interception, false);
        }

        ShipBase Enemy(int id, Vector2 offset)
        {
            var frame = FleetMap(universe, id);
            frame.pose.position = OrbitSphere.Move(ShipRegistry.ShipPose(leader).position, offset);
            var enemy = AddTestConsole(frame.map, FleetEnemy, id + 100).Vessel;
            ShipStructureChanges.Notify(frame.map);
            return enemy;
        }
        ShipBase first = Enemy(49601, new Vector2(50f, 0f));
        ShipBase second = Enemy(49602, new Vector2(0f, 60f));
        Vector2 Aim(ShipBase enemy) => SpaceTransform.UniverseToMapPoint(universe.FrameOf(leader.Map),
            leader.Map, ShipRegistry.ShipPose(enemy).position);
        foreach (ShipBase enemy in new[] { first, second })
        {
            observedFleetCommands.Clear();
            bool main = enemy == first;
            RunManualCoordination(new ShipVolleyIntent(Aim(enemy), main, !main));
            Check(universe.FleetPlanner.TryGetFireCommand(drone.Vessel.Identity, out var designation)
                && designation.Target.Ship == enemy.Identity, "the same click designates the enemy to the drone");
            Check(ReferenceEquals(ordinaryFormationFlight, ActiveAutopilotFlight(universe.Autopilot, coordinated.Identity))
                && observedFleetCommands.Count == 2 && observedFleetCommands.All(pair =>
                    pair.command.Target.Kind == CombatTargetKind.Point && pair.command.Source == WeaponControlSource.Automatic)
                && observedFleetCommands.Single(p => p.weapon == mainWeapon).command.Trigger == main
                && observedFleetCommands.Single(p => p.weapon == secondaryWeapon).command.Trigger == !main,
                "the shuttle keeps formation and mirrors the corresponding trigger at a point");
        }
        observedFleetCommands.Clear();
        RunManualCoordination(new ShipVolleyIntent(leader.HullCenter - Vector2.one * 50f, true, true));
        Check(observedFleetCommands.Count == 2 && observedFleetCommands.All(p => p.command.Trigger)
            && universe.FleetPlanner.TryGetFireCommand(drone.Vessel.Identity, out var retained)
            && retained.Target.Ship == second.Identity, "empty-space fire keeps the drone designation and fires both shuttle groups");
        observedFleetCommands.Clear();
        RunManualCoordination(new ShipVolleyIntent(Aim(first), false, false));
        Check(observedFleetCommands.Count == 2 && observedFleetCommands.All(p => !p.command.Trigger)
            && universe.FleetPlanner.TryGetFireCommand(drone.Vessel.Identity, out retained)
            && retained.Target.Ship == second.Identity, "release aims without firing or retargeting the drone");

        coordinated.FleetCommand.behavior.State(coordinated.FleetCommand.activeStateId)
            .config.hostileResponse = FleetHostileResponse.Ignore;
        coordinated.FleetCommand.Touch();
        observedFleetCommands.Clear();
        RunManualCoordination(new ShipVolleyIntent(Aim(first),
            main: true, secondary: true));
        Check(observedFleetCommands.Count == 0,
            "follow-leader with ignore-enemies never receives the leader's manual fire control");

        coordinated.FleetCommand.behavior.State(coordinated.FleetCommand.activeStateId)
            .config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        coordinated.FleetCommand.Touch();
        followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
        universe.Controls.For(coordinated);
        observedFleetCommands.Clear();
        injectedVolleyIntent = new ShipVolleyIntent(Aim(first),
            main: true, secondary: true);
        bool noInterception = false;
        leaderController.TickCombat(ref noInterception, false);
        Check(observedFleetCommands.Count == 0,
            "a coordinating state without the fleet automatic task is not issued follower fire control");

        followerSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
        follower = (NpcShipController)universe.Controls.For(coordinated);
        observedFleetCommands.Clear();
        RunManualCoordination(new ShipVolleyIntent(Aim(first), false, true));
        Check(observedFleetCommands.Any(p => p.weapon == secondaryWeapon && p.command.Trigger),
            "restoring fleet automation resumes synchronized fire");
        universe.FleetPlanner.ClearManualLeader(leader.Identity);
        observedFleetCommands.Clear();
        universe.Controls.DecideFleetFollower(follower, coordinated);
        bool clearedInterception = false;
        follower.TickCombat(ref clearedInterception, false);
        Check(observedFleetCommands.Count == 0,
            "ending leader aim removes transient follower fire without mutating the behavior graph");
    }

    static void CheckAutomaticFleetStrategy(UniverseManager universe)
    {
        var (leader, hull) = FleetFlightPair(universe);
        ShipBase coordinated = hull.Vessel;
        ShipBase hostile = AddTestConsole(leader.Map, FleetEnemy, 49972).Vessel;
        ShipStructureChanges.Notify(leader.Map);
        FleetWeapons(hull);
        ObserveFleetWeapons();
        var follower = (NpcShipController)universe.Controls.For(coordinated);
        leader.Combat.weaponsArmed = true;
        hostile.Combat.weaponsArmed = true;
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
        var otherFrame = FleetMap(universe, 49691);
        var other = AddTestConsole(otherFrame.map, FleetEnemy, 49692).Vessel;
        ShipStructureChanges.Notify(other.Map);
        foreach (ShipBase selected in new[] { other, hostile })
        {
            universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(selected.Identity));
            universe.Controls.DecideFleetFollower(follower, coordinated);
            observedFleetCommands.Clear();
            follower.TickCombat(ref strategyInterception, false);
            Check(universe.Autopilot.IsCombatOrbit(coordinated.Identity)
                && follower.FireControl.Target.Ship == selected.Identity && observedFleetCommands.Count > 0
                && observedFleetCommands.All(pair => pair.command.Target.Ship == selected.Identity),
                "automatic focus switches both the combat maneuver and every assigned gun to the designated ship");
        }
        leader.Combat.weaponsArmed = false;
        universe.Controls.DecideFleetFollower(follower, coordinated);
        Check(!universe.FleetPlanner.TryGetFireCommand(coordinated.Identity, out _)
            && follower.FireControl.Target.HasLock && universe.Autopilot.IsCombatOrbit(coordinated.Identity),
            "disarming the leader releases its designation and allows local pursuit");
        leader.Combat.weaponsArmed = true;
        universe.FleetPlanner.PlanStrategy(leader, CombatTarget.ForShip(other.Identity));
        universe.Controls.DecideFleetFollower(follower, coordinated);
        Check(follower.FireControl.Target.Ship == other.Identity, "rearming restores the leader's designation");
        leader.Combat.fireControlMode = ShipFireControlMode.Manual;
        Check(!universe.FleetPlanner.TryApplyManeuver(coordinated)
            && !universe.FleetPlanner.TryGetFireCommand(coordinated.Identity, out _),
            "switching the leader to manual fire control invalidates stale automatic strategy movement and fire");
    }

    static void CheckNestedFleetRelay(UniverseManager universe)
    {
        var (leader, hull) = FleetFlightPair(universe);
        ShipBase coordinated = hull.Vessel;
        ShipBase hostile = AddTestConsole(leader.Map, FleetEnemy, 49972).Vessel;
        ShipStructureChanges.Notify(leader.Map);
        var player = Faction.OfPlayer;
        Map map = leader.Map;
        ShipBase nested = AddTestConsole(map, player, 49977).Vessel;
        ShipStructureChanges.Notify(map);
        nested.FleetCommand.EnsureBehavior();
        FleetBehaviorConfig nestedConfig = nested.FleetCommand.behavior
            .State(nested.FleetCommand.activeStateId).config;
        nestedConfig.movement = FleetMovementMode.FollowTarget;
        nestedConfig.movementTarget.kind = FleetTargetSelectorKind.Leader;
        nestedConfig.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        nested.FleetCommand.Touch();
        coordinated.FleetCommand.members ??= new List<FleetMemberLink>();
        coordinated.FleetCommand.members.Add(new FleetMemberLink(nested.Identity));
        coordinated.FleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.Controls.For(nested);
        ShipControlSlot nestedSlot = ControlSlots(universe)[nested.Identity];
        nestedSlot.Player.ReplaceAutoTask(PlayerAutoTaskKind.Fleet, activate: false);
        universe.Controls.For(nested);
        leader.Combat.weaponsArmed = coordinated.Combat.weaponsArmed = true;
        leader.Combat.fireControlMode = ShipFireControlMode.Manual;
        var frame = universe.FrameOf(leader.Map);
        var point = SpaceTransform.UniverseToMapPoint(frame, leader.Map, ShipRegistry.ShipPose(hostile).position);
        universe.FleetPlanner.PlanManualAim(leader, frame, new ShipVolleyIntent(point, false, true));
        universe.Controls.DecideFleetFollower((NpcShipController)universe.Controls.For(coordinated), coordinated);
        Check(!universe.FleetPlanner.TryApplyManeuver(nested)
            && universe.FleetPlanner.TryGetFireCommand(nested.Identity, out var nestedFire)
            && nestedFire.Synchronized && nestedFire.Origin == leader.Identity && !nestedFire.Main && nestedFire.Secondary,
            "the middle ship relays the original manual aim and secondary trigger to its direct follower");
    }
}
