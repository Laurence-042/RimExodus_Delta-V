using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckPersonnelExitReservations()
    {
        MethodInfo reserveExit = typeof(JobDriver_FleetPersonnelExit).GetMethod(
            "TryMakePreToilReservations", BindingFlags.Instance | BindingFlags.Public);
        Check(reserveExit != null && !CollisionCalls(reserveExit)
                .Any(method => method.Name == "Reserve"),
            "personnel follower jobs do not exclusively reserve their shared transit exit cell");

        var universe = CreateMapWorld();
        var frame = FleetMap(universe, 49968);
        Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(frame.map);
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.thingIDNumber = 49969;
        Set(typeof(Thing), pawn, "mapIndexOrState", Current.Game.currentMapIndex);
        var def = new JobDef { driverClass = typeof(JobDriver_FleetPersonnelExit) };
        var accepted = new Verse.AI.Job { def = def };
        var replacement = new Verse.AI.Job { def = def };
        var harmony = new HarmonyLib.Harmony("DeltaV.Regression.FleetPersonnelLaunchFocus");
        try
        {
            harmony.Patch(HarmonyLib.AccessTools.PropertyGetter(typeof(Find), nameof(Find.Selector)),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(TractorSelector)));
            tractorSelector = (Selector)Raw(typeof(Selector));
            var selection = new List<object> { pawn };
            Set(tractorSelector, "selected", selection);
            var leader = new DriveSubject(0, 49965, DriveSubjectKind.Personnel);
            var cause = universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, leader);
            JobDriver_FleetPersonnelExit.CaptureLaunchRequest(accepted, pawn, universe, cause);
            selection.Clear();
            JobDriver_FleetPersonnelExit.CaptureLaunchRequest(replacement, pawn, universe, default);
            selection.Add(pawn);
            Check(((JobDriver_FleetPersonnelExit)accepted.MakeDriver(pawn)).RequestedFocus.Valid
                && !((JobDriver_FleetPersonnelExit)replacement.MakeDriver(pawn)).RequestedFocus.Valid,
                "the running exit driver consumes only its own job's original selection after cancellation or reselection");
            var restored = (JobDriver_FleetPersonnelExit)new Verse.AI.Job { def = def }.MakeDriver(pawn);
            Check(!restored.RequestedFocus.Valid && restored.RequestedCause.eventId == 0,
                "a restored job without a transient request cannot acquire focus at the exit");
            var driver = (JobDriver_FleetPersonnelExit)accepted.MakeDriver(pawn);
            Check(driver.RequestedCause.eventId == cause.eventId
                && !CollisionCalls(HarmonyLib.AccessTools.Method(typeof(PawnSpaceflightShip), "RequestFleetLaunch"))
                    .Any(method => method.DeclaringType == typeof(FleetEventHub) && method.Name == "Publish"),
                "accepting the middle member's exit job retains its cause without notifying the next generation");
            CheckPersonnelDepartureNotification(universe, frame, pawn, driver.RequestedCause, restored.RequestedCause, harmony);
        }
        finally
        {
            tractorSelector = null;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    static Map LaunchDeck(UniverseManager universe)
    {
        Map map = FleetMap(universe, 49970).map;
        InitializeLaunchMap(map);
        AddTestConsole(map, Faction.OfPlayer, 49970);
        return map;
    }

    static void InitializeLaunchMap(Map map)
    {
        // CompRefuelable's static initializer creates only the command icon and fuel-bar graphics.
        new HarmonyLib.Harmony("DeltaV.Regression.FleetFuelGraphics").Patch(typeof(CompRefuelable).TypeInitializer,
            prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
        map.roofGrid = new RoofGrid(map);
        InitializeScalePocketTile(map);
        Find.World.components = new List<WorldComponent> {
            (WorldComponent_GravshipController)Raw(typeof(WorldComponent_GravshipController)) };
    }

    static CompSpaceShuttle LaunchableHull(Map map, int id, Faction faction = null)
    {
        var hull = AddTestHull(map, faction ?? Faction.OfPlayer, id);
        hull.ShuttleProps.virtualThrusters = new List<ShuttleThrusterConfig> {
            new ShuttleThrusterConfig { force = Vector2.right * 100f } };
        var fuel = new CompRefuelable { props = new CompProperties_Refuelable { fuelCapacity = 50f } };
        Set(fuel, "fuel", 10f);
        AddFixtureComponents(hull.parent, fuel,
            new CompTransporter { props = new CompProperties_Transporter(), groupID = id },
            new CompLaunchable { props = new CompProperties_Launchable { minFuelCost = 1f } });
        return hull;
    }

    static DriveSubject capturedAtTransfer;
    static HashSet<Building> departureManifest;
    static SpaceObject simulatedDepartureResult;
    static int departureTransfers;
    static bool ObserveDepartureSelection(object focus, object plan, ref SpaceObject __result)
    {
        var selection = (ShipFlightTransitionService.SplitSelection)HarmonyLib.AccessTools
            .Field(focus.GetType(), "selection").GetValue(focus);
        departureManifest = (HashSet<Building>)HarmonyLib.AccessTools.Field(plan.GetType(), "buildings").GetValue(plan);
        capturedAtTransfer = selection?.identity ?? default;
        __result = simulatedDepartureResult;
        departureTransfers++;
        return false;
    }

    static void CheckFleetLaunchGate(UniverseManager universe)
    {
        Map map = LaunchDeck(universe);
        var leader = LaunchableHull(map, 49971);
        var fuel = leader.parent.GetComp<CompRefuelable>();
        Set(fuel, "fuel", 0f);
        Check(!universe.ShipTransitions.CanDepart(leader.Vessel).Accepted, "empty shuttle fails the departure gate");
        Set(fuel, "fuel", 10f);
        Current.Game.currentMapIndex = (sbyte)Find.Maps.IndexOf(map);
        var other = LaunchableHull(map, 49972);
        ShipStructureChanges.Notify(map);
        ShipStatusPanel.SelectShip(leader.Vessel);
        int events = 0;
        using var subscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, leader.Vessel.Identity, _ =>
            {
                events++;
                ShipStatusPanel.SelectShip(other.Vessel);
            });
        Check(universe.Shuttles.Launch((Building)leader.parent) && events == 1,
            "fueled shuttle passes the departure gate and publishes once");
        Check(!universe.Shuttles.Launch((Building)leader.parent) && events == 1,
            "an accepted launch waiting for its map transaction cannot broadcast twice");
        var harmony = new HarmonyLib.Harmony("DeltaV.Regression.ShuttleDepartureSelection");
        try
        {
            harmony.Patch(HarmonyLib.AccessTools.Method(typeof(ShipFlightTransitionService), "MoveForceDomain"),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(ObserveDepartureSelection)));
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
            Check(capturedAtTransfer == leader.Vessel.Identity && departureManifest.SetEquals(new[] { (Building)leader.parent }),
                "the delayed shuttle move uses the selection from before the launch event");
            capturedAtTransfer = default;
            int beforeReplacement = departureTransfers;
            Check(universe.Shuttles.Launch((Building)leader.parent), "second launch accepted");
            universe.ShipTransitions.CancelDeparture(leader.Vessel.Identity);
            ShipStatusPanel.SelectShip(leader.Vessel);
            Check(universe.Shuttles.Launch((Building)leader.parent), "replacement launch accepted");
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
            Check(capturedAtTransfer == leader.Vessel.Identity && departureTransfers == beforeReplacement + 1,
                "cancelled departure cannot supply the replacement launch's selection");

            var cooldown = HarmonyLib.AccessTools.Field(typeof(CompLaunchable), "lastLaunchTick");
            int ticks = Find.TickManager.TicksGame;
            Check((int)cooldown.GetValue(leader.Launchable) != ticks, "failed transfer leaves launch cooldown alone");
            harmony.Patch(HarmonyLib.AccessTools.Method(typeof(Messages), nameof(Messages.Message),
                new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(BattleSceneOnly)));
            simulatedDepartureResult = universe.FrameOf(map);
            bool completed = false;
            Check(universe.ShipTransitions.RequestDeparture(leader.Vessel,
                completed: ship => completed = ship == leader.Vessel && (int)cooldown.GetValue(leader.Launchable) == ticks),
                "another request can follow a failed transfer");
            Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
            Check(completed, "successful shuttle transfer starts the native cooldown before notifying its caller");
            simulatedDepartureResult = null;

            var foundation = ShipRegistry.MainConsoleForOwner(map, 49970).Vessel;
            harmony.Patch(HarmonyLib.AccessTools.PropertyGetter(typeof(TerrainDef), "IsSubstructure"),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(RegressionSubstructure)));
            SetFixtureFoundation(map, foundation.Anchor.Position, FixtureFoundation("launchDeck"), foundation.Identity.key);
            Check(!universe.ShipTransitions.CanDepart(foundation), "foundation without working propulsion cannot depart");
            var thrusterDef = TestBuildingDef("launchThruster");
            thrusterDef.comps.Add(new CompProperties_GravshipThruster());
            var thruster = AddTestBuilding(map, Faction.OfPlayer, 49974, thrusterDef, new CompThrusterPowerLimit());
            ShipStructureChanges.Notify(map, building: thruster);
            var originalPower = ThrusterPower.Model;
            try
            {
                ThrusterPower.Model = new DrivePowerProbe();
                int foundationEvents = 0;
                using var foundationSubscription = universe.FleetEvents.Subscribe(FleetEventKind.LaunchRequested,
                    foundation.Identity, _ => { foundationEvents++; ShipStatusPanel.SelectShip(other.Vessel); });
                ShipStatusPanel.SelectShip(foundation);
                departureManifest = null;
                Check(universe.ShipTransitions.RequestDeparture(foundation) && foundationEvents == 1
                    && !universe.ShipTransitions.RequestDeparture(foundation) && departureManifest == null,
                    "foundation publishes once on acceptance before moving");
                Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
                Check(capturedAtTransfer == foundation.Identity && departureManifest.Contains(thruster)
                    && departureManifest.Contains((Building)foundation.Anchor),
                    "foundation uses its pre-event selection and takes the console and thruster on its deck");
            }
            finally { ThrusterPower.Model = originalPower; }
        }
        finally { simulatedDepartureResult = null; harmony.UnpatchAll(harmony.Id); }
    }

    static void CheckFleetLaunchFollowers(UniverseManager universe)
    {
        var faction = Faction.OfPlayer;
        Map map = LaunchDeck(universe);
        var leader = LaunchableHull(map, 49971);
        var child = LaunchableHull(map, 49972);
        var grandchild = LaunchableHull(map, 49973);
        ShipStructureChanges.Notify(map);
        universe.Fleets.RebuildAndValidate();
        Check(universe.Fleets.Attach(faction, leader.Vessel.Identity, child.Vessel.Identity).Accepted
            && universe.Fleets.Attach(faction, child.Vessel.Identity, grandchild.Vessel.Identity).Accepted,
            "launch follower fixture stores a nested direct-child tree");
        foreach (CompSpaceShuttle follower in new[] { child, grandchild })
        {
            follower.Vessel.Control.Select(PlayerAutoTaskKind.Fleet);
            follower.fleetCommand.EnsureBehavior();
            follower.fleetCommand.behavior.State(follower.fleetCommand.activeStateId)
                .config.launch = FleetLaunchMode.FollowLeaderLaunch;
            follower.fleetCommand.Touch();
        }
        universe.Fleets.RebuildAndValidate();
        var queued = (HashSet<DriveSubject>)typeof(FleetDroneService)
            .GetField("queued", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(universe.FleetDrones);

        FleetBehaviorState node = child.fleetCommand.behavior.State(child.fleetCommand.activeStateId);
        node.config.launch = FleetLaunchMode.None;
        child.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, leader.Vessel.Identity);
        Check(node.transitions.Count == 0 && queued.Count == 0 && child.fleetCommand.activeStateId == node.id,
            "a parked follower ignores launch with no launch option or outgoing edges");
        node.config.launch = FleetLaunchMode.FollowLeaderLaunch;
        child.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        var rootEvents = new List<FleetEventEnvelope>();
        var childEvents = new List<FleetEventEnvelope>();
        using var rootSubscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, leader.Vessel.Identity, rootEvents.Add);
        using var childSubscription = universe.FleetEvents.Subscribe(
            FleetEventKind.LaunchRequested, child.Vessel.Identity, childEvents.Add);
        Check(universe.Shuttles.Launch((Building)leader.parent) && rootEvents.Count == 1
            && queued.SetEquals(new[] { child.Vessel.Identity }) && childEvents.Count == 0
            && child.fleetCommand.activeStateId == node.id,
            "accepted root launch reaches its direct follower on the same node");
        universe.FleetDrones.Tick();
        Check(childEvents.Count == 1 && childEvents[0].causeEventId == rootEvents[0].eventId
            && childEvents[0].traceId == rootEvents[0].traceId
            && queued.SetEquals(new[] { grandchild.Vessel.Identity }),
            "the child's successful launch gate publishes its own request to the grandchild");

        var parked = grandchild.fleetCommand;
        var old = parked.behavior.State(parked.activeStateId);
        var after = new FleetBehaviorState { id = "after" };
        parked.behavior.states.Add(after);
        old.transitions.Add(new FleetBehaviorTransition { targetStateId = after.id,
            condition = new FleetBehaviorCondition { kind = FleetConditionKind.TargetLaunchRequested } });
        foreach (bool follow in new[] { false, true })
        {
            universe.FleetDrones.Reset();
            parked.activeStateId = old.id;
            after.config.launch = follow ? FleetLaunchMode.FollowLeaderLaunch : FleetLaunchMode.None;
            parked.Touch();
            universe.Fleets.RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity);
            Check(parked.activeStateId == after.id && queued.Contains(grandchild.Vessel.Identity) == follow,
                "only the final node can request follow launch after an edge wins: " + follow);
        }
        grandchild.Vessel.Control.Select(PlayerAutoTaskKind.Drift);
        grandchild.fleetCommand.Touch();
        universe.Fleets.RebuildAndValidate();
        universe.FleetDrones.Reset();
        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity);
        Check(queued.Count == 0,
            "a parked member on Drift does not respond to a leader launch request");

        var target = new SpaceObject(49989, new SpacePose(Vector3.forward, 0f));
        universe.RegisterObject(target);
        var selector = old.transitions[0].condition.target;
        selector.kind = FleetTargetSelectorKind.SpecificSpaceObject;
        selector.objectId = target.objectId;
        old.config.movementTarget = new FleetTargetSelector { kind = selector.kind, objectId = selector.objectId };
        parked.activeStateId = old.id;
        parked.Touch();
        universe.Controls.SelectPlayerAutoTask(grandchild.Vessel, PlayerAutoTaskKind.Fleet);
        int beforeRemoval = parked.revision;
        universe.UnregisterObject(target);
        Check(selector.kind == FleetTargetSelectorKind.Leader && parked.revision == beforeRemoval + 1,
            "deleting a non-ship target normalizes all references in one revision");
        universe.Fleets.RebuildAndValidate();
        Check(parked.revision == beforeRemoval + 1, "an unchanged graph keeps its revision");
        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, child.Vessel.Identity);
        Check(parked.activeStateId == after.id, "the first signal from the fallback leader advances the cursor");

        universe.FleetDrones.Reset();
        var shuttle = grandchild.Vessel;
        old.transitions[0].condition.kind = FleetConditionKind.TargetReleased;
        after.config.launch = FleetLaunchMode.LaunchImmediately;
        parked.activeStateId = old.id;
        parked.Touch();
        universe.Controls.SelectPlayerAutoTask(shuttle, PlayerAutoTaskKind.Drift);
        universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, child.Vessel.Identity);
        Check(parked.activeStateId == old.id && queued.Count == 0,
            "a parked shuttle on Drift ignores release with an immediate-launch destination node");
        universe.Controls.SelectPlayerAutoTask(shuttle, PlayerAutoTaskKind.Fleet);
        universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, child.Vessel.Identity);
        Check(parked.activeStateId == after.id && queued.SetEquals(new[] { shuttle.Identity })
            && ReferenceEquals(shuttle, grandchild.Vessel),
            "release advances the same shuttle on Fleet and requests its configured immediate launch");
    }
}
