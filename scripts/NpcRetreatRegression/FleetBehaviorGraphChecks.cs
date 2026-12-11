using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DeltaV;
using HarmonyLib;
using Verse;

internal static partial class Program
{
    static bool UseOfflineModRoot(ref string __result)
    {
        __result = Directory.GetCurrentDirectory();
        return false;
    }

    static void CheckNewPersonnelDefaults()
    {
        var universe = CreateMapWorld();
        var fixture = new Harmony("DeltaV.Regression.PersonnelPresetDirectory");
        var root = AccessTools.PropertyGetter(typeof(DeltaVResourceCatalog), nameof(DeltaVResourceCatalog.ModRootDirectory));
        fixture.Patch(root, prefix: new HarmonyMethod(typeof(Program), nameof(UseOfflineModRoot)));
        try
        {
            PawnSpaceflightShip CreateMember(int id)
            {
                var pawn = (Pawn)Raw(typeof(Pawn));
                pawn.thingIDNumber = id;
                pawn.def = TestBuildingDef("fleetPersonnel" + id);
                pawn.def.category = ThingCategory.Pawn;
                pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
                pawn.health = new Pawn_HealthTracker(pawn);
                var comp = new CompPawnFleetCommand { parent = pawn };
                comp.PostPostMake();
                return comp.Vessel;
            }

            var member = CreateMember(159810);
            var other = CreateMember(159811);
            FleetBehaviorConfig Rules(ShipBase ship) =>
                ship.FleetCommand.behavior.State(ship.FleetCommand.activeStateId).config;
            var rules = Rules(member);
            Check(ShipControlService.FleetSelected(member)
                && rules.movement == FleetMovementMode.FollowTarget
                && rules.movementTarget.kind == FleetTargetSelectorKind.Leader
                && rules.hostileResponse == FleetHostileResponse.CoordinateWithLeader
                && rules.launch == FleetLaunchMode.FollowLeaderLaunch
                && rules.docking == FleetDockingMode.FollowLeaderDocking,
                "new personnel select fleet automation with coordinated fire and leader deployment and boarding");
            rules.hostileResponse = FleetHostileResponse.Ignore;
            Check(Rules(other).hostileResponse == FleetHostileResponse.CoordinateWithLeader,
                "each new pawn owns an independently editable personnel policy");
            universe.Controls.PrepareNonFoundationLaunch(member, automatic: false);
            Check(member.Control.controlMode == ShipControlMode.Manual
                && member.Combat.fireControlMode == ShipFireControlMode.Manual,
                "explicit personnel departure takes manual flight and fire control even with Fleet selected");
            universe.Controls.PrepareNonFoundationLaunch(other, automatic: true);
            Check(ShipControlService.FleetSelected(other) && other.Combat.fireControlMode == ShipFireControlMode.Automatic,
                "a new member leaving with the leader retains Fleet and uses automatic fire control");
        }
        finally { fixture.Unpatch(root, HarmonyPatchType.Prefix, fixture.Id); }
    }

    static void CheckFleetBundledGraphs()
    {
        string[] bundledGraphs = Directory.GetFiles("Common/FleetBehaviors", "*.xml",
            SearchOption.AllDirectories);
        Check(bundledGraphs.Length == 8
            && !File.Exists("1.6/Defs/Misc/DeltaV_FleetBehaviorPresets.xml")
            && !File.Exists("1.6/Languages/ChineseSimplified/DefInjected/DeltaV.FleetBehaviorPresetDef/DeltaV_FleetBehaviorPresets.xml"),
            "built-in fleet graphs live only in the shared recursive Common catalog");
        foreach (string path in bundledGraphs)
        {
            FleetBehaviorGraphDocument document = FleetBehaviorGraphFile.Load(path);
            Check(document.graph.Validate().Accepted && !document.DisplayName.NullOrEmpty(),
                "bundled fleet graph loads and validates: " + path.Replace('\\', '/'));
        }
        var drone = FleetBehaviorGraphFile.Load("Common/FleetBehaviors/Drones/CombatDrone.xml").graph;
        var parked = drone.State(drone.InitialStateId);
        var policy = new FleetPolicy();
        policy.Install(drone);
        var first = new FleetCommandState();
        var second = new FleetCommandState();
        first.BindPolicy(policy, true);
        second.BindPolicy(policy, true);
        first.activeStateId = "returning";
        second.activeStateId = parked.id;
        first.FactsForCurrentNode().dockObjectId = 77;
        second.FactsForCurrentNode().hasHoldPose = true;
        var other = new FleetCommandState { behavior = drone.Clone(), activeStateId = "still flying" };
        policy.Install(drone.Clone());
        Check(first.behavior == second.behavior && first.behavior == policy.Graph
            && first.activeStateId == parked.id && second.activeStateId == parked.id
            && first.nodeFacts == null && second.nodeFacts == null && other.activeStateId == "still flying",
            "editing one shared policy resets all its cursors and same-name node facts, leaving other owners alone");
        var release = parked.transitions.Single();
        var flying = drone.State(release.targetStateId);
        var recall = flying.transitions[0];
        var reserve = flying.transitions[1].condition;
        Check(flying.transitions.Count == 2 && flying.transitions[1].targetStateId == parked.id
            && reserve.kind == FleetConditionKind.WeaponStatus && reserve.weaponSet == SpaceWeaponSalvoSet.Main
            && reserve.weaponGroup == 1 && reserve.rounds == 1 && reserve.reserveRule == FleetRatioRule.LessThan
            && reserve.reservePercent == 100 && reserve.readyRule == FleetRatioRule.Unrestricted
            && !reserve.MatchesWeapons(1, 1, 0) && reserve.MatchesWeapons(1, 0, 0)
            && !reserve.MatchesWeapons(0, 0, 0), "combat drone returns on a missing round, including during cooldown");
        Check(new FleetBehaviorConfig().hostileTargetDistance == 200f && flying.config.hostileTargetDistance == 200f,
            "new nodes and the bundled combat drone default to a 200-cell suggested engagement radius");
        Check(parked.config.docking == FleetDockingMode.DockImmediately
            && release.condition.kind == FleetConditionKind.TargetReleased
            && release.condition.target.kind == FleetTargetSelectorKind.Leader
            && flying.config.launch == FleetLaunchMode.LaunchImmediately
            && flying.config.movement == FleetMovementMode.FollowTarget
            && flying.config.hostileResponse == FleetHostileResponse.CoordinateWithLeader
            && recall.condition.kind == FleetConditionKind.TargetRecalled
            && recall.condition.target.kind == FleetTargetSelectorKind.Leader
            && recall.targetStateId == parked.id,
            "combat drone preserves its leader's release and recall edges");
        CreateRegressionGame();
        var leader = new DriveSubject(80, 81, DriveSubjectKind.Foundation);
        var child = new DriveSubject(82, 83, DriveSubjectKind.Shuttle);
        var command = new FleetCommandState { behavior = drone, activeStateId = parked.id };
        using var hub = new FleetEventHub();
        using var signals = new FleetBehaviorSignalService(null, hub, child, () => leader, _ => false, null);
        signals.Bind(command);
        hub.Publish(FleetEventKind.HostileDetected, leader);
        Check(command.activeStateId == parked.id, "contact alone keeps a parked drone onboard");
        hub.Publish(FleetEventKind.ReleaseRequested, leader);
        hub.Publish(FleetEventKind.DangerCleared, leader);
        Check(command.activeStateId == flying.id, "release deploys and loss of contact leaves the drone flying");
        hub.Publish(FleetEventKind.HostileDetected, leader);
        hub.Publish(FleetEventKind.RecallRequested, leader);
        Check(command.activeStateId == parked.id, "recall recovers a drone during contact");
        bool depleted = false;
        using var reserveHub = new FleetEventHub();
        using var watcher = new FleetBehaviorSignalService(null, reserveHub, child, () => leader,
            leaf => leaf.kind == FleetConditionKind.WeaponStatus && depleted, null);
        watcher.Bind(command);
        reserveHub.Publish(FleetEventKind.ReleaseRequested, leader);
        depleted = true;
        watcher.RefreshWeaponStatus();
        Check(command.activeStateId == parked.id, "firing the last round triggers the active recovery edge");
        using var emptyHub = new FleetEventHub();
        using var emptyWatcher = new FleetBehaviorSignalService(null, emptyHub, child, () => leader,
            leaf => leaf.kind == FleetConditionKind.WeaponStatus, null);
        emptyWatcher.Bind(command);
        emptyHub.Publish(FleetEventKind.ReleaseRequested, leader);
        Check(command.activeStateId == parked.id, "entering engagement empty triggers recovery");
        first.activeStateId = second.activeStateId = flying.id;
        depleted = false;
        var wingmate = new DriveSubject(84, 85, DriveSubjectKind.Shuttle);
        using var sharedHub = new FleetEventHub();
        using var firstPilot = new FleetBehaviorSignalService(null, sharedHub, child, () => leader,
            leaf => leaf.kind == FleetConditionKind.WeaponStatus && depleted, null);
        using var secondPilot = new FleetBehaviorSignalService(null, sharedHub, wingmate, () => leader, _ => false, null);
        firstPilot.Bind(first);
        secondPilot.Bind(second);
        depleted = true;
        using (sharedHub.BeginBatch())
        {
            sharedHub.Publish(FleetEventKind.WeaponStatusChanged, child);
            sharedHub.Publish(FleetEventKind.WeaponStatusChanged, wingmate);
        }
        Check(first.activeStateId == parked.id && second.activeStateId == flying.id,
            "empty and supplied wings sharing one policy evaluate the same batch independently");
        CheckFleetWeaponReserves();
        CheckNewPersonnelDefaults();
        string damageOverride = System.Xml.Linq.XDocument
            .Load("1.6/Defs/Misc/DeltaV_FleetJobs.xml")
            .Root?.Element("JobDef")?.Element("checkOverrideOnDamage")?.Value;
        Check(Enum.TryParse(damageOverride, out Verse.CheckJobOverrideOnDamageMode parsedOverride)
            && parsedOverride == Verse.CheckJobOverrideOnDamageMode.Always,
            "fleet personnel exit JobDef uses the current damage-override enum contract");
    }

    private sealed class WeaponGroupFixture : FoundationShip
    {
        private readonly CompSpaceWeapon[] weapons;
        internal WeaponGroupFixture(Ship ship, params CompSpaceWeapon[] weapons) : base(ship) =>
            this.weapons = weapons;
        protected override IEnumerable<CompSpaceWeapon> CollectWeapons() => weapons;
    }

    static void CheckFleetWeaponReserves()
    {
        CreateMapWorld();
        var player = RimWorld.Faction.OfPlayer;
        var map = TestMap(159292);
        var hull = AddTestHull(map, player, 159293);
        var weapon = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon() };
        var magazine = new CompSpaceWeaponMagazine { props = new CompProperties_SpaceWeaponMagazine() };
        var tuning = new CompWeaponTuning { props = new CompProperties_WeaponTuning { chemical = true } };
        var heads = new CompGunSupply { props = new CompProperties_GunSupply { kind = GunSupplyKind.Heads, fuelCapacity = 20 } };
        var charge = new CompGunSupply { props = new CompProperties_GunSupply { kind = GunSupplyKind.Propellant, fuelCapacity = 20 } };
        AddFixtureComponents(hull.parent, weapon, magazine, tuning, heads, charge);
        heads.Refuel(5);
        charge.Refuel(1);
        Check(weapon.HasReserveFor(1) && !weapon.HasReserveFor(2) && magazine.AvailableShots(weapon) == 1,
            "five heads and one charge support exactly one complete shot");
        var other = new CompSpaceWeapon { props = new CompProperties_SpaceWeapon(), groupNumber = 2 };
        AddTestBuilding(map, player, 159295, TestBuildingDef("fleetOtherWeapon"), other);
        var foundation = new WeaponGroupFixture(AddTestConsole(map, player, 159296).Ship, weapon, other);
        var low = new FleetBehaviorCondition { kind = FleetConditionKind.WeaponStatus,
            weaponGroup = 1, reserveRule = FleetRatioRule.LessThan };
        Check(!FleetBehaviorRuntime.WeaponStatus(foundation, low), "foundation weapon group has a complete round");
        charge.ConsumeFuel(1);
        Check(FleetBehaviorRuntime.WeaponStatus(foundation, low), "foundation group detects its own empty store");
        low.weaponGroup = 2;
        Check(!FleetBehaviorRuntime.WeaponStatus(foundation, low), "another group's empty store does not affect group two");

        var store = new CompMissileMagazineFacility { props = new CompProperties_MissileMagazineFacility() };
        var building = AddTestBuilding(map, player, 159294, TestBuildingDef("fleetStock"), store);
        var shell = TestBuildingDef("fleetShell");
        shell.virtualDefs = new List<ThingDef>();
        Set(store, "contents", new Dictionary<ThingDef, int> { [shell] = 1 });
        var chambers = new[] { new RimWorld.CompChangeableProjectile(), new RimWorld.CompChangeableProjectile() };
        foreach (var chamber in chambers)
        {
            chamber.allowedShellsSettings = new RimWorld.StorageSettings();
            chamber.allowedShellsSettings.filter.SetAllow(shell, true);
            var stock = CompSpaceWeaponMagazine.CompatibleReserve(new[] { building }, chamber, player);
            Check(stock.Sum(entry => entry.magazine.CountOf(entry.shell)) == 1,
                "each compatible chamber independently observes the shared round");
            chamber.allowedShellsSettings.filter.SetAllow(shell, false);
            Check(!stock.Any() && store.StoredCount == 1, "disallowed rounds are excluded and observation preserves inventory");
        }
    }

    static void CheckFleetGraphValidation()
    {
        var emptyAnchor = new FleetCommandState();
        Check(emptyAnchor.behavior == null && emptyAnchor.members == null,
            "an unrelated identity anchor keeps a fixed empty fleet state without a graph allocation");
        FleetBehaviorGraph graph = FleetBehaviorGraph.SingleFollowLeader();
        Check(graph.Validate().Accepted && !string.IsNullOrEmpty(graph.states[0].label)
            && graph.states[0].DisplayName == graph.states[0].label,
            "single-state fleet behavior graph validates with one shared display name even before language setup");

        var unreachable = new FleetBehaviorGraph
        {
            initialStateId = "follow",
            states = new List<FleetBehaviorState>
            {
                new FleetBehaviorState { id = "follow" },
                new FleetBehaviorState { id = "orphan" }
            }
        };
        Check(!unreachable.Validate().Accepted,
            "fleet graph validation rejects unreachable states without imposing a count cap");

        var large = new FleetBehaviorGraph { initialStateId = "s0" };
        for (int i = 0; i < 300; i++)
        {
            var state = new FleetBehaviorState { id = "s" + i };
            if (i + 1 < 300)
                state.transitions.Add(new FleetBehaviorTransition
                {
                    targetStateId = "s" + (i + 1),
                    condition = new FleetBehaviorCondition
                    {
                        kind = FleetConditionKind.TargetReleased,
                        target = new FleetTargetSelector { kind = FleetTargetSelectorKind.Self }
                    }
                });
            large.states.Add(state);
        }
        Check(large.Validate().Accepted,
            "fleet graph validation accepts large finite graphs without an arbitrary state limit");

        // Invalid distances and thresholds format a translated rejection reason.
        InstallSceneLanguage();
        FleetBehaviorGraph invalidDistance = FleetBehaviorGraph.SingleFollowLeader();
        invalidDistance.states[0].config.collectionTargetDistance = float.NaN;
        Check(!invalidDistance.Validate().Accepted,
            "fleet graph rejects non-finite behavior distances");
        FleetBehaviorGraph invalidThreshold = FleetBehaviorGraph.SingleFollowLeader();
        invalidThreshold.states[0].transitions.Add(new FleetBehaviorTransition
        {
            targetStateId = "follow",
            condition = new FleetBehaviorCondition
                { kind = FleetConditionKind.CargoAbove, threshold = float.PositiveInfinity }
        });
        Check(!invalidThreshold.Validate().Accepted,
            "fleet graph rejects non-finite condition thresholds");

        var deep = new FleetBehaviorCondition { kind = FleetConditionKind.TargetReleased };
        for (int i = 0; i < 2000; i++)
            deep = new FleetBehaviorCondition
            {
                kind = FleetConditionKind.All,
                children = new List<FleetBehaviorCondition> { deep }
            };
        FleetBehaviorCondition deepClone = deep.Clone();
        Check(deep.Validate().Accepted && deepClone.Validate().Accepted && !deepClone.Evaluate(),
            "condition validation, cloning and evaluation accept deep finite trees without an arbitrary depth limit");

        var landingGraph = FleetBehaviorGraph.SingleFollowLeader();
        foreach (Action<FleetBehaviorConfig> configure in new Action<FleetBehaviorConfig>[]
        {
            c => c.launch = FleetLaunchMode.LaunchImmediately,
            c => c.launch = FleetLaunchMode.FollowLeaderLaunch,
            c => c.docking = FleetDockingMode.DockImmediately,
            c => c.docking = FleetDockingMode.FollowLeaderDocking,
            c => c.hostileResponse = FleetHostileResponse.DockToTarget
        })
        {
            var config = new FleetBehaviorConfig();
            landingGraph.states[0].config = config;
            configure(config);
            Check(!landingGraph.ValidateFor(DriveSubjectKind.Foundation).Accepted
                && landingGraph.ValidateFor(DriveSubjectKind.Shuttle).Accepted
                && landingGraph.ValidateFor(DriveSubjectKind.Personnel).Accepted,
                $"fleet graph type gates for {config.launch}/{config.docking}/{config.hostileResponse}");
        }

        var personnelGraph = FleetBehaviorGraph.SingleFollowLeader();
        personnelGraph.states[0].config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        Check(personnelGraph.ValidateFor(DriveSubjectKind.Personnel).Accepted,
            "personnel may coordinate with its leader through the shared hostile-response mode");
        personnelGraph.states[0].config.movement = FleetMovementMode.SeekNearestMatchingTarget;
        Check(FleetBehaviorGraphFile.Paste(FleetBehaviorGraphFile.Copy(personnelGraph, "seek")).graph
            .ValidateFor(DriveSubjectKind.Personnel).Accepted, "parked personnel can load and apply a nearest-target graph");
        personnelGraph.states[0].config.collection = FleetCollectionMode.CollectMatchingCargo;
        Check(!personnelGraph.ValidateFor(DriveSubjectKind.Personnel).Accepted,
            "enabling collection is separately rejected on personnel");

        var universe = CreateMapWorld();
        var own = FleetMap(universe, 49882);
        var dock = FleetMap(universe, 49883);
        ShipBase ship = AddTestConsole(own.map, RimWorld.Faction.OfPlayer, 49884).Vessel;
        ShipStructureChanges.Notify(own.map);
        var controller = universe.Controls.For(ship);
        ship.Control.Select(PlayerAutoTaskKind.Fleet);
        var dockingState = new FleetBehaviorState();
        dockingState.config.docking = FleetDockingMode.DockImmediately;
        dockingState.config.dockingTarget = new FleetTargetSelector
            { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = dock.objectId };
        dockingState.config.movement = FleetMovementMode.Stay;
        FleetAutomaticExecution.Apply(universe, controller, dockingState, false, default, default);
        Check(universe.Autopilot.IsActive(ship.Identity) && !universe.HardDocking.IsActive(own),
            "when a fleet docking request fails the same decision still executes movement");
        CheckIndependentPursuit(CreateMapWorld());
        CheckFleetAssignmentBudget(CreateMapWorld());
        CheckFleetShieldLocks(CreateMapWorld());
    }

    static void CheckIndependentPursuit(UniverseManager universe)
    {
        var (leader, hull) = FleetFlightPair(universe);
        ShipBase follower = hull.Vessel;
        var npc = (NpcShipController)universe.Controls.For(follower);
        var config = follower.FleetCommand.behavior.State(follower.FleetCommand.activeStateId).config;
        ShipBase enemy = AddTestConsole(leader.Map, FleetEnemy, 49972).Vessel;
        ShipStructureChanges.Notify(leader.Map);
        FleetWeapons(hull);
        leader.Combat.fireControlMode = ShipFireControlMode.Disabled;
        leader.Combat.weaponsArmed = true;
        config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        config.hostileTarget.kind = FleetTargetSelectorKind.Self;
        config.hostileTargetDistance = 1f;
        follower.FleetCommand.Touch();
        universe.Controls.DecideFleetFollower(npc, follower);
        var target = CombatTarget.ForShip(enemy.Identity);
        Check(universe.Autopilot.IsCombatOrbit(follower.Identity) && npc.FireControl.Target == target,
            "independent follower acquires an enemy outside its suggested radius without a leader command");
        ObserveFleetWeapons();
        bool interception = false;
        npc.TickCombat(ref interception, false);
        Check(observedFleetCommands.Any(p => p.command.Source == WeaponControlSource.Automatic && p.command.Trigger),
            "independent fleet pursuit issues an automatic trigger to its own weapons");
        leader.Combat.fireControlMode = ShipFireControlMode.Automatic;
        config.hostileTargetDistance = 200;
        universe.FleetPlanner.PlanStrategy(leader, target);
        universe.Controls.DecideFleetFollower(npc, follower);
        var assignedMember = universe.FleetPlanner.AttackFor(follower.Identity);
        Check(assignedMember != null && npc.FireControl.Target == target,
            "the pursuit node binds the leader's automatic attack group");
        for (int i = 0; i < 3; i++) universe.FleetPlanner.PlanStrategy(leader, target);
        Check(assignedMember == universe.FleetPlanner.AttackFor(follower.Identity),
            "repeated leader targets retain the member's attack state");
        leader.Combat.fireControlMode = ShipFireControlMode.Disabled;
        universe.Controls.DecideFleetFollower(npc, follower);
        Check(npc.FireControl.Target == target && !universe.FleetPlanner.TryGetFireCommand(follower.Identity, out _)
            && universe.FleetPlanner.AttackFor(follower.Identity) == null,
            "disabling leader fire control releases the reservation and restores independent pursuit");
        var otherFrame = FleetMap(universe, 49987);
        ShipBase other = AddTestConsole(otherFrame.map, FleetEnemy, 49988).Vessel;
        ShipStructureChanges.Notify(otherFrame.map);
        universe.FleetEvents.Publish(FleetEventKind.HostileDetected, leader.Identity, other.Identity);
        universe.FleetEvents.Publish(FleetEventKind.HostileDetected, follower.Identity, enemy.Identity);
        universe.FleetEvents.Publish(FleetEventKind.DangerCleared, leader.Identity);
        Check(npc.FireControl.Target == target, "clearing leader contact retains follower contact");
        universe.FleetEvents.Publish(FleetEventKind.HostileDetected, leader.Identity, other.Identity);
        universe.FleetEvents.Publish(FleetEventKind.DangerCleared, follower.Identity);
        Check(npc.FireControl.Target == target,
            "leader reports do not override the follower's own target while leader fire control is disabled");
        config.hostileResponse = FleetHostileResponse.Ignore;
        follower.FleetCommand.Touch();
        universe.Controls.DecideFleetFollower(npc, follower);
        Check(!universe.Autopilot.IsCombatOrbit(follower.Identity) && !npc.FireControl.Target.HasLock,
            "leaving pursuit releases its targeting and restores ordinary movement");

        // Start at the arrival phase; selecting a landing cell is outside this fleet fixture.
        config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
        var source = universe.FrameOf(follower.Map);
        var docking = universe.HardDocking;
        var operations = (System.Collections.IDictionary)typeof(HardDockingService)
            .GetField("active", Private).GetValue(docking);
        var operation = Activator.CreateInstance(operations.GetType().GetGenericArguments()[1], true);
        Set(operation, "executor", follower.HardDockingExecutor);
        Set(operation, "target", CombatTarget.ForContainer(universe.FrameOf(leader.Map)));
        Check((bool)Call(docking, "EngageArrival", source, operation), "docking registers an arrival reference");
        operations.Add(source.objectId, operation);
        object arrival = ActiveAutopilotFlight(universe.Autopilot, follower.Identity);
        universe.FleetEvents.Publish(FleetEventKind.HostileDetected, follower.Identity, enemy.Identity);
        universe.Controls.DecideFleetFollower(npc, follower);
        Check(ReferenceEquals(arrival, ActiveAutopilotFlight(universe.Autopilot, follower.Identity))
            && !npc.FireControl.Target.HasLock, "active docking retains its arrival reference during pursuit decisions");
    }

    static void CheckFleetGraphClipboard()
    {
        FleetBehaviorGraph copied = FleetBehaviorGraph.SingleFollowLeader();
        copied.states[0].config.movementTargetDistance = 123f;
        copied.states[0].config.collectionTargetDistance = 234f;
        copied.states[0].config.hostileTargetDistance = 345f;
        copied.states[0].config.movementTarget.kind = FleetTargetSelectorKind.Self;
        copied.states[0].config.collectionTarget.kind = FleetTargetSelectorKind.Leader;
        copied.states[0].config.hostileTarget.kind = FleetTargetSelectorKind.SpecificSpaceObject;
        copied.states[0].config.hostileTarget.objectId = 99;
        copied.states[0].config.dockingTarget.kind = FleetTargetSelectorKind.Self;
        copied.states[0].config.objectFilter.types.Add("Natural");
        copied.states[0].transitions.Add(new FleetBehaviorTransition
        {
            targetStateId = copied.InitialStateId, condition = new FleetBehaviorCondition
            {
                kind = FleetConditionKind.WeaponStatus, weaponSet = SpaceWeaponSalvoSet.Secondary,
                weaponGroup = 6, rounds = 3, reserveRule = FleetRatioRule.LessThan, reservePercent = 42,
                readyRule = FleetRatioRule.AtLeast, readyPercent = 71, countUnable = true
            }
        });
        string clipboard = FleetBehaviorGraphFile.Copy(copied, "clipboard roundtrip");
        FleetBehaviorGraphDocument pasted = FleetBehaviorGraphFile.Paste(clipboard);
        var weaponStatus = pasted.graph.states[0].transitions.Last().condition;
        Check(weaponStatus.weaponSet == SpaceWeaponSalvoSet.Secondary && weaponStatus.weaponGroup == 6
            && weaponStatus.rounds == 3 && weaponStatus.reserveRule == FleetRatioRule.LessThan
            && weaponStatus.reservePercent == 42 && weaponStatus.readyRule == FleetRatioRule.AtLeast
            && weaponStatus.readyPercent == 71 && weaponStatus.countUnable, "weapon group parameters survive graph export and import");
        Check(pasted.graph.Validate().Accepted
            && pasted.graph.states[0].config.movementTargetDistance == 123f
            && pasted.graph.states[0].config.collectionTargetDistance == 234f
            && pasted.graph.states[0].config.hostileTargetDistance == 345f
            && pasted.graph.states[0].config.movementTarget.kind == FleetTargetSelectorKind.Self
            && pasted.graph.states[0].config.collectionTarget.kind == FleetTargetSelectorKind.Leader
            && pasted.graph.states[0].config.hostileTarget.kind
                == FleetTargetSelectorKind.SpecificSpaceObject
            && pasted.graph.states[0].config.hostileTarget.objectId == 99
            && pasted.graph.states[0].config.dockingTarget.kind == FleetTargetSelectorKind.Self
            && pasted.graph.states[0].config.objectFilter.types.SequenceEqual(new[] { "Natural" })
            && pasted.graph.states[0].config.cargoFilter != null,
            "copy and paste use the same full Scribe graph document for nested behavior configuration");
        foreach (float radius in new[] { 20f, 0f })
        {
            copied.states[0].config.hostileTargetDistance = radius;
            var restored = FleetBehaviorGraphFile.Paste(FleetBehaviorGraphFile.Copy(copied, "radius"));
            Check(restored.graph.states[0].config.hostileTargetDistance == radius,
                $"Scribe preserves an explicit engagement radius of {radius} cells");
        }
    }

    static void CheckFleetGraphTargets(UniverseManager universe)
    {
        FleetBehaviorGraph missingReference = FleetBehaviorGraph.SingleFollowLeader();
        FleetBehaviorConfig missingConfig = missingReference.states[0].config;
        missingConfig.movementTarget = new FleetTargetSelector
            { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = int.MaxValue };
        missingConfig.collectionTarget = new FleetTargetSelector
            { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = int.MaxValue - 1 };
        missingConfig.hostileTarget = new FleetTargetSelector
            { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = int.MaxValue - 2 };
        missingConfig.dockingTarget = new FleetTargetSelector
            { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = int.MaxValue - 3 };
        missingReference.states[0].transitions.Add(new FleetBehaviorTransition
        {
            targetStateId = "follow",
            condition = new FleetBehaviorCondition
            {
                kind = FleetConditionKind.TargetReleased,
                target = new FleetTargetSelector
                    { kind = FleetTargetSelectorKind.SpecificSpaceObject, objectId = int.MaxValue - 4 }
            }
        });
        Check(missingReference.NormalizeMissingReferences(universe) == 5
            && missingConfig.Targets().All(target => target.kind == FleetTargetSelectorKind.Leader)
            && missingReference.states[0].transitions[0].condition.target.kind
                == FleetTargetSelectorKind.Leader,
            "each missing behavior-group and condition target independently falls back to leader");
    }

    static void CheckFleetGraphCatalog()
    {
        string catalogRoot = Path.Combine(Path.GetTempPath(), "DeltaV-FleetCatalog-" + Guid.NewGuid());
        string userRoot = Path.Combine(catalogRoot, "user");
        string commonRoot = Path.Combine(catalogRoot, "common");
        Directory.CreateDirectory(Path.Combine(userRoot, "Drones"));
        Directory.CreateDirectory(Path.Combine(commonRoot, "Drones"));
        string userOverride = Path.Combine(userRoot, "Drones", "Combat.xml");
        string commonOverride = Path.Combine(commonRoot, "Drones", "Combat.xml");
        try
        {
            File.WriteAllText(userOverride, "user");
            File.WriteAllText(commonOverride, "common");
            string[] roots = { userRoot, commonRoot };
            Check(DeltaVResourceCatalog.ListFiles(roots).SequenceEqual(new[] { "Drones/Combat.xml" })
                && DeltaVResourceCatalog.Resolve(roots, "Drones/Combat.xml", "test") == userOverride,
                "shared resource catalog recursively merges paths and gives user files precedence");
            bool escaped = false;
            try { DeltaVResourceCatalog.Resolve(roots, "../escape.xml", "test"); }
            catch (ArgumentException) { escaped = true; }
            Check(escaped, "shared resource catalog rejects relative path escape");
        }
        finally
        {
            File.Delete(userOverride);
            File.Delete(commonOverride);
            Directory.Delete(Path.Combine(userRoot, "Drones"));
            Directory.Delete(Path.Combine(commonRoot, "Drones"));
            Directory.Delete(userRoot);
            Directory.Delete(commonRoot);
            Directory.Delete(catalogRoot);
        }
    }

    static void CheckFleetGraphSignals(UniverseManager universe)
    {
        var leader = new DriveSubject(0, 201, DriveSubjectKind.Foundation);
        var follower = new DriveSubject(0, 202, DriveSubjectKind.Shuttle);
        bool cargoHigh = false;
        int transitions = 0;
        var cargo = new FleetBehaviorCondition
        {
            kind = FleetConditionKind.CargoAbove,
            target = new FleetTargetSelector { kind = FleetTargetSelectorKind.Self },
            threshold = 1f
        };
        var recall = new FleetBehaviorCondition { kind = FleetConditionKind.TargetRecalled };
        var root = new FleetBehaviorCondition
        {
            kind = FleetConditionKind.All,
            children = new List<FleetBehaviorCondition> { cargo, recall }
        };
        var command = new FleetCommandState
        {
            behavior = new FleetBehaviorGraph
            {
                initialStateId = "work",
                states = new List<FleetBehaviorState>
                {
                    new FleetBehaviorState
                    {
                        id = "work",
                        transitions = new List<FleetBehaviorTransition>
                        {
                            new FleetBehaviorTransition { targetStateId = "home", condition = root }
                        }
                    },
                    new FleetBehaviorState { id = "home" }
                }
            },
            activeStateId = "work"
        };
        var hub = new FleetEventHub();
        using var signals = new FleetBehaviorSignalService(universe, hub, follower, () => leader,
            condition => condition.kind == FleetConditionKind.CargoAbove && cargoHigh,
            (_, _, _) => transitions++);
        signals.Bind(command);
        hub.Publish(FleetEventKind.RecallRequested, leader);
        Check(command.activeStateId == "work" && transitions == 0,
            "recall pulse cannot satisfy an unmet persistent cargo condition");
        cargoHigh = true;
        hub.Publish(FleetEventKind.CargoChanged, follower);
        Check(command.activeStateId == "work" && transitions == 0,
            "later cargo change does not reuse an already-finished recall pulse");
        hub.Publish(FleetEventKind.RecallRequested, leader);
        Check(command.activeStateId == "home" && transitions == 1,
            "fresh recall pulse combines with retained cargo fact and transitions once");

        root.children[0] = new FleetBehaviorCondition { kind = FleetConditionKind.TargetReleased };
        var final = command.behavior.State("home");
        final.config.launch = FleetLaunchMode.FollowLeaderLaunch;
        var second = new FleetCommandState { behavior = command.behavior.Clone(), activeStateId = "work" };
        using var secondSignals = new FleetBehaviorSignalService(universe, hub, follower, () => leader,
            _ => false, (_, _, _) => { });
        var nodesDuringLaunch = new List<string>();
        using var firstSignals = new FleetBehaviorSignalService(universe, hub, follower, () => leader,
            _ => false, (_, _, _) => { }, evt => nodesDuringLaunch.Add(second.activeStateId));
        signals.Bind(null);
        command.activeStateId = "work";
        command.behavior.states.Add(new FleetBehaviorState { id = "lower-priority" });
        command.behavior.State("work").transitions.Add(new FleetBehaviorTransition
        {
            targetStateId = "lower-priority",
            condition = new FleetBehaviorCondition { kind = FleetConditionKind.TargetReleased }
        });
        firstSignals.Bind(command);
        secondSignals.Bind(second);
        hub.Publish(FleetEventKind.ReleaseRequested, leader);
        hub.Publish(FleetEventKind.RecallRequested, leader);
        Check(second.activeStateId == "work", "two singleton batches cannot share pulses even in the same tick");
        command.activeStateId = "work";
        firstSignals.Bind(command);
        using (hub.BeginBatch())
        {
            hub.Publish(FleetEventKind.LaunchRequested, leader);
            hub.Publish(FleetEventKind.RecallRequested, leader);
            hub.Publish(FleetEventKind.ReleaseRequested, leader);
            Check(command.activeStateId == "work", "no cursor changes during batch collection");
        }
        Check(command.activeStateId == "home" && nodesDuringLaunch.SequenceEqual(new[] { "home" }),
            "both pulse leaves match and both cursors commit before final-node launch");
        firstSignals.Bind(null);
        secondSignals.Bind(null);
        var dock = command.behavior.State("home");
        dock.config.docking = FleetDockingMode.FollowLeaderDocking;
        command.activeStateId = "work";
        FleetEventEnvelope receivedDock = default;
        using var dockSignals = new FleetBehaviorSignalService(universe, hub, follower, () => leader,
            _ => false, (_, _, _) => { }, evt => receivedDock = evt);
        dockSignals.Bind(command);
        var cell = new UnityEngine.Vector2(7f, 3f);
        using (hub.BeginBatch())
        {
            hub.Publish(FleetEventKind.DockingCompleted, leader, default, 11, cell, true, 99);
            hub.Publish(FleetEventKind.RecallRequested, leader);
            hub.Publish(FleetEventKind.ReleaseRequested, leader);
        }
        Check(receivedDock.hasPoint && receivedDock.point == cell && receivedDock.targetObjectId == 99
            && receivedDock.representationVersion == 11, "final node consumes the original landing payload");
        dockSignals.Bind(null);

        cargoHigh = true;
        var untouchedRootCommand = new FleetCommandState
        {
            behavior = new FleetBehaviorGraph
            {
                initialStateId = "work",
                states = new List<FleetBehaviorState>
                {
                    new FleetBehaviorState
                    {
                        id = "work",
                        transitions = new List<FleetBehaviorTransition>
                        {
                            new FleetBehaviorTransition
                            {
                                targetStateId = "home",
                                condition = new FleetBehaviorCondition
                                {
                                    kind = FleetConditionKind.CargoAbove,
                                    target = new FleetTargetSelector { kind = FleetTargetSelectorKind.Self }
                                }
                            },
                            new FleetBehaviorTransition
                            {
                                targetStateId = "home",
                                condition = new FleetBehaviorCondition
                                {
                                    kind = FleetConditionKind.All,
                                    children = new List<FleetBehaviorCondition>
                                    {
                                        new FleetBehaviorCondition { kind = FleetConditionKind.TargetRecalled },
                                        new FleetBehaviorCondition
                                        {
                                            kind = FleetConditionKind.CargoBelow,
                                            target = new FleetTargetSelector
                                                { kind = FleetTargetSelectorKind.Self }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    new FleetBehaviorState { id = "home" }
                }
            },
            activeStateId = "work"
        };
        signals.Bind(untouchedRootCommand);
        hub.Publish(FleetEventKind.RecallRequested, leader);
        Check(untouchedRootCommand.activeStateId == "work",
            "an event evaluates only roots whose leaves consumed that signal");
    }

    static void CheckPursuitNormalization()
    {
        var fixture = new Harmony("DeltaV.Regression.PursuitNormalization");
        fixture.Patch(AccessTools.PropertyGetter(typeof(DeltaVResourceCatalog),
            nameof(DeltaVResourceCatalog.ModRootDirectory)),
            prefix: new HarmonyMethod(typeof(Program), nameof(UseOfflineModRoot)));
        var universe = CreateMapWorld();
        var host = FleetMap(universe, 78400);
        var console = AddTestConsole(host.map, FleetEnemy, 78401);
        ShipStructureChanges.Notify(host.map);
        ShipBase ship = console.Vessel;
        Check(ship.IsValid && !ship.PlayerMayOperate, "pursuit fixture is a live non-player ship");
        universe.Fleets.NormalizeBehavior(host);
        FleetCommandState command = ship.FleetCommand;
        FleetBehaviorConfig config = command.behavior?.State(command.activeStateId)?.config;
        Check(config?.hostileResponse == FleetHostileResponse.CoordinateWithLeader,
            "a prefab ship without an authored behavior gets the default pursuit policy");
        Check(universe.Fleets.BehaviorFor(ship.Identity) != null && universe.Controls.IsFleetAutomatic(ship),
            "the normalized graph is installed and runs through the fleet behavior runtime");

        var authored = new FleetBehaviorGraph
        {
            initialStateId = "hold",
            states = new List<FleetBehaviorState>
            {
                new FleetBehaviorState { id = "hold", config = new FleetBehaviorConfig
                    { hostileResponse = FleetHostileResponse.Ignore } }
            }
        };
        authored.states[0].config.authoredHostileResponse = true;
        FleetCommandService.InstallPolicy(command, authored);
        command.authoredBehavior = true;
        command.behaviorInstalled = false;
        universe.Fleets.NormalizeBehavior(ship);
        Check(command.behavior.State("hold").config.hostileResponse == FleetHostileResponse.Ignore,
            "an authored Ignore node is preserved by normalization");

        var missing = new FleetBehaviorGraph
        {
            initialStateId = "follow",
            states = new List<FleetBehaviorState> { new FleetBehaviorState { id = "follow" } }
        };
        FleetCommandService.InstallPolicy(command, missing);
        command.authoredBehavior = true;
        command.behaviorInstalled = false;
        universe.Fleets.NormalizeBehavior(ship);
        Check(command.behavior.State("follow").config.hostileResponse == FleetHostileResponse.CoordinateWithLeader,
            "an authored graph without hostileResponse is normalized to pursuit");
    }
    static void CheckNpcPursuit()
    {
        var universe = CreateMapWorld();
        var host = FleetMap(universe, 78500);
        var console = AddTestConsole(host.map, FleetEnemy, 78501);
        ShipStructureChanges.Notify(host.map);
        ShipBase ship = console.Vessel;
        universe.Fleets.NormalizeBehavior(host);
        Check(universe.Fleets.BehaviorFor(ship.Identity) != null,
            "a normalized NPC ship owns a fleet behavior runtime without a fleet leader");

        var watch = new FleetBehaviorState { id = "watch" };
        watch.transitions.Add(new FleetBehaviorTransition { targetStateId = "pursue",
            condition = new FleetBehaviorCondition { kind = FleetConditionKind.TargetHostileDetected,
                target = new FleetTargetSelector { kind = FleetTargetSelectorKind.Self } } });
        var pursue = new FleetBehaviorState { id = "pursue", config = new FleetBehaviorConfig
            { hostileResponse = FleetHostileResponse.CoordinateWithLeader, movement = FleetMovementMode.Stay } };
        FleetCommandService.InstallPolicy(ship.FleetCommand, new FleetBehaviorGraph
            { initialStateId = "watch", states = new List<FleetBehaviorState> { watch, pursue } });
        universe.Fleets.NotifySubjectChanged(ship.Identity);
        Check(universe.Fleets.BehaviorFor(ship.Identity)?.ActiveState == "watch",
            "an NPC ship starts in its authored behavior state without a leader");
        universe.FleetEvents.Publish(FleetEventKind.HostileDetected, ship.Identity, default);
        Check(universe.Fleets.BehaviorFor(ship.Identity)?.ActiveState == "pursue",
            "the normalized NPC ship executes its behavior graph and transitions on a threat");
    }
}