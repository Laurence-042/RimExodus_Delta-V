using System.Collections.Generic;
using System.Linq;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    sealed class LifecyclePilotConsole : CompDeltaVPilotConsole { }

    static CompDeltaVPilotConsole RoundTripConsole(CompDeltaVPilotConsole console)
    {
        string path = System.IO.Path.Combine(RegressionCaseRunner.DirectoryForCase, "foundation-console.xml");
        try
        {
            Scribe.saver.InitSaving(path, "console");
            console.PostExposeData();
            Scribe.saver.FinalizeSaving();
            var restored = (CompDeltaVPilotConsole)System.Activator.CreateInstance(console.GetType());
            Scribe.loader.InitLoading(path);
            restored.PostExposeData();
            Scribe.loader.FinalizeLoading();
            return restored;
        }
        finally { Scribe.ForceStop(); }
    }

    static void RemoveConsoleFixture(CompDeltaVPilotConsole console, Map map) =>
        RemoveFixtureBuilding((Building)console.parent, map, () => console.PostDeSpawn(map));

    static void PlaceConsoleFixture(CompDeltaVPilotConsole console, Map map)
    {
        PlaceFixtureBuilding((Building)console.parent, map);
        Current.Game.GetComponent<UniverseManager>().Controls.For(console.Vessel);
    }

    static void CheckFoundationLifecycle(UniverseManager universe, Faction player, Faction enemy)
    {
        var sourceMap = TestMap(1600);
        var destinationMap = TestMap(1601);
        var source = new MapSpaceObject(1600, sourceMap, new SpacePose(Vector3.forward, 0));
        var destination = new MapSpaceObject(1601, destinationMap, source.pose);
        universe.objects.Add(source);
        universe.objects.Add(destination);
        Check(!source.Ships.Any() && !destination.Ships.Any(),
            "foundation lifecycle warms both containers before member changes");
        var customDef = TestBuildingDef("lifecycleCustomConsole");
        customDef.thingClass = typeof(Building);
        var primary = new CompDeltaVPilotConsole { isMain = true, shipId = 1602 };
        AddTestBuilding(sourceMap, player, 1699, customDef, primary);
        var hostConsole = AddTestConsole(sourceMap, enemy, 1603);
        ShipStructureChanges.Notify(sourceMap, (Building)primary.parent);
        ShipStructureChanges.Notify(sourceMap, (Building)hostConsole.parent);
        var carried = AddTestHull(sourceMap, enemy, primary.shipId);
        var weapon = new CompSpaceWeapon { parent = carried.parent, props = new CompProperties_SpaceWeapon() };
        AddFixtureComponents(carried.parent, weapon);
        var deck = FixtureFoundation("carryingFoundation");
        void SetCarryingFoundation(Map map, bool occupied) =>
            SetFixtureFoundation(map, primary.parent.Position, occupied ? deck : null, primary.shipId);
        SetCarryingFoundation(sourceMap, true);
        ShipStructureChanges.Notify(sourceMap);
        ShipBase original = primary.Vessel;
        Ship sourceSnapshot = primary.Ship;
        ShipStructure originalStructure = original.StructuralState;
        DriveSubject identity = original.Identity, hullIdentity = carried.Vessel.Identity;
        var controller = universe.Controls.For(original);
        var hullController = universe.Controls.For(carried.Vessel);
        universe.Controls.For(hostConsole.Vessel);
        controller.Enter(PilotTarget.Of(original));
        Check(source.Ships.Count() == 3 && source.HasFaction(player) && source.HasFaction(enemy)
            && identity != hullIdentity && !source.InterceptionEligible,
            "mixed foundation and shuttle members retain typed identities and do not tag their carrier for PD");
        Check(original.State == ShipDerivedState.Docked && source.PrimaryDriver.key == 0,
            "two independent foundation ships sharing a map require separation before driving");
        Check(original.Transfer.console == primary.parent && original.Transfer.body == null
            && original.Transfer.includeTerrain && original.Transfer.ownerId == identity.key,
            "foundation transfer uses the existing console, ownership and terrain contract");
        Check(!original.Weapons.Any() && carried.Vessel.Weapons.Single() == weapon,
            "equal numeric foundation and hull IDs cannot alias weapon ownership");

        // Queue a real separation intent, then simulate an intervening whole-domain transfer.
        Call(universe.ShipTransitions, "QueueSeparation", universe, identity.key, false);
        primary.combat.weaponsArmed = true;
        primary.combat.fireControlMode = ShipFireControlMode.Manual;
        primary.combat.weaponGroupsMain = 16;
        primary.operationalMode = ShipOperationalMode.Space;
        RemoveConsoleFixture(primary, sourceMap);
        PlaceConsoleFixture(primary, destinationMap);
        SetCarryingFoundation(sourceMap, false);
        SetCarryingFoundation(destinationMap, true);
        UnspawnFixture(carried, sourceMap);
        SpawnFixture(carried, destinationMap);
        ShipBase relocated = ShipRegistry.ShipByIdentity(identity);
        Check(!sourceSnapshot.IsValid && relocated.IsValid && relocated.Map == destinationMap
            && ReferenceEquals(original, relocated) && ReferenceEquals(originalStructure, relocated.StructuralState)
            && originalStructure.Map == destinationMap,
            "foundation transfer expires the source query while retaining the ship and structure");
        Check(controller.Active && controller.target.Vessel == relocated
            && ReferenceEquals(Controllers(universe)[identity], controller),
            "active foundation pilot keeps the same ship through the shared binding entry");
        Current.Game.GetComponent<RimExodus.Maps.MapRuntime>().FrameTransitions.Run();
        Check(!universe.ShipTransitions.pendingSeparationOwnerIds.Contains(identity.key)
            && primary.parent.Map == destinationMap && universe.objects.Count == 2,
            "queued separation cannot follow a moved ship while its old source container still exists");
        Check(destination.PrimaryDriver == identity && !carried.Vessel.CanDriveIn(destination)
            && !destination.InterceptionEligible && source.Ships.Single().Identity == hostConsole.Vessel.Identity,
            "carried shuttle does not become a second driver or leave stale source membership");
        Check(ReferenceEquals(Controllers(universe)[hullIdentity], hullController)
            && destination.Weapons.Single() == weapon && !source.Weapons.Any(),
            "carried hull controller and weapons follow independently of the foundation owner");
        universe.Controls.ForgetMap(sourceMap);
        Check(Controllers(universe).ContainsKey(identity) && Controllers(universe).ContainsKey(hullIdentity)
            && !Controllers(universe).ContainsKey(hostConsole.Vessel.Identity),
            "old-map cleanup removes its resident controller while retaining both relocated identities");

        // Docking moves the same anchors back; persisted configuration must remain on those anchors.
        RemoveConsoleFixture(primary, destinationMap);
        PlaceConsoleFixture(primary, sourceMap);
        SetCarryingFoundation(destinationMap, false);
        SetCarryingFoundation(sourceMap, true);
        UnspawnFixture(carried, destinationMap);
        SpawnFixture(carried, sourceMap);
        Call(universe, "RunFrameActions");
        universe.Controls.ForgetMap(destinationMap);
        Check(controller.Active && controller.target.Map == sourceMap && controller.target.Vessel == original
            && ReferenceEquals(originalStructure, original.StructuralState) && originalStructure.Map == sourceMap
            && primary.combat.weaponsArmed
            && primary.combat.fireControlMode == ShipFireControlMode.Manual
            && primary.combat.weaponGroupsMain == 16 && source.Weapons.Single() == weapon
            && !destination.HasTag(SpaceObjectTag.Ship),
            "docking follows current identities, preserves anchor combat state and clears source roles");

        var savedConsole = RoundTripConsole(primary);
        Check(savedConsole.shipId == identity.key && savedConsole.isMain
            && savedConsole.combat.weaponsArmed
            && savedConsole.combat.fireControlMode == ShipFireControlMode.Manual
            && savedConsole.combat.weaponGroupsMain == 16
            && savedConsole.operationalMode == ShipOperationalMode.Space
            && !ReferenceEquals(savedConsole.combat, primary.combat),
            "real Scribe roundtrip preserves console identity, operational mode and independent combat state");

        var backup = new LifecyclePilotConsole();
        AddTestBuilding(sourceMap, player, 1604, TestBuildingDef("lifecycleDerivedConsole"), backup);
        ShipStructureChanges.Notify(sourceMap, (Building)backup.parent);
        backup.shipId = identity.key;
        backup.isMain = false;
        _ = backup.Vessel; // Warm an invalid adapter before succession.
        RemoveConsoleFixture(primary, sourceMap);
        primary.PostDestroy(DestroyMode.Vanish, sourceMap);
        Check(backup.isMain && ShipRegistry.ShipByIdentity(identity) == original
            && backup.operationalMode == ShipOperationalMode.Space
            && ReferenceEquals(originalStructure, original.StructuralState) && originalStructure.Anchor == backup.parent
            && controller.Active && controller.target.Vessel.Anchor == backup.parent
            && ReferenceEquals(Controllers(universe)[identity], controller),
            "real main-console destruction and succession retain the controller and refresh its pilot snapshot");
        Call(universe, "RunFrameActions");
        Check(Controllers(universe).ContainsKey(identity) && Controllers(universe).ContainsKey(hullIdentity),
            "delayed old-console despawn reconciliation cannot remove the successor or equal-ID shuttle");
        RemoveConsoleFixture(backup, sourceMap);
        backup.PostDestroy(DestroyMode.Vanish, sourceMap);
        Call(universe, "RunFrameActions");
        Check(!ShipRegistry.ShipByIdentity(identity).IsValid && !Controllers(universe).ContainsKey(identity)
            && Controllers(universe).ContainsKey(hullIdentity) && source.Weapons.Single() == weapon,
            "loss of the last main console cleans only that foundation ship, preserving the carried shuttle");

        var restored = savedConsole;
        AddTestBuilding(destinationMap, player, 1605, customDef, restored);
        ShipStructureChanges.Notify(destinationMap, (Building)restored.parent);
        universe.Controls.Rebuild();
        Check(ShipRegistry.ShipByIdentity(identity).Anchor == restored.parent
            && !ReferenceEquals(Controllers(universe)[identity], controller)
            && Controllers(universe).ContainsKey(hullIdentity)
            && !Controllers(universe)[identity].Active,
            "load-style rebuild restores both typed identities without reusing old controllers or manual sessions");
        ShipBase beforeDemotion = restored.Vessel;
        restored.MakeBackupConsole();
        Check(!restored.isMain && !beforeDemotion.IsValid
            && !ShipRegistry.AllShipsOnMap(destinationMap).Any()
            && !Controllers(universe).ContainsKey(identity),
            "voluntary last-primary demotion removes its valid ship and controller without choosing a successor");
        var noShipActions = new List<PilotPanelAction>();
        beforeDemotion.CollectPanelActions(noShipActions);
        Check(noShipActions.Count == 0,
            "an invalidated foundation ShipBase delegates no sidebar driving actions");
        var savedBackup = RoundTripConsole(restored);
        Check(!savedBackup.isMain && savedBackup.shipId == restored.shipId,
            "Scribe retains explicit backup state including unassigned identity");

        // A ground ship has a structural identity but no SpaceObject/controller. PostSwapMap is the
        // whole-ship boundary that changes dual-mode equipment after every member has spawned.
        var groundMap = TestMap(1606);
        var spaceMap = TestMap(1607);
        groundMap.info.parent = null;
        spaceMap.info.parent = null;
        var spaceFrame = new MapSpaceObject(1607, spaceMap, new SpacePose(Vector3.forward, 0));
        universe.objects.Add(spaceFrame);
        var modeDeck = FixtureFoundation("operationalModeFoundation");
        var consoleCell = new IntVec3(1, 0, 2);
        var weaponCell = new IntVec3(2, 0, 2);
        SetFixtureFoundation(groundMap, consoleCell, modeDeck, 0);
        SetFixtureFoundation(groundMap, weaponCell, modeDeck, 0);
        var dualProps = new CompProperties_SpaceWeapon
        {
            groundModeAvailable = true,
            defaultEngagementMode = SpaceWeaponEngagementMode.Space
        };
        var dualWeapon = new CompSpaceWeapon { props = dualProps };
        Building dualBuilding = AddTestBuilding(groundMap, player, 1609,
            TestBuildingDef("groundModeWeapon"), dualWeapon);
        MoveCombatFixture(dualBuilding, weaponCell);
        dualWeapon.PostSpawnSetup(false);
        Check(dualWeapon.engagementMode == SpaceWeaponEngagementMode.Space,
            "unowned ground equipment keeps its authored mode before a main console claims the structure");
        var groundPrimary = new CompDeltaVPilotConsole();
        AddTestBuilding(groundMap, player, 1608, TestBuildingDef("groundModeConsole"), groundPrimary);
        groundPrimary.PostSpawnSetup(false);
        Check(groundPrimary.isMain && groundPrimary.shipId > 0
            && groundPrimary.operationalMode == ShipOperationalMode.Ground
            && SubstructureOwnership.For(groundMap).OwnerAt(weaponCell) == groundPrimary.shipId
            && dualWeapon.engagementMode == SpaceWeaponEngagementMode.Ground
            && universe.FrameOf(groundMap) == null,
            "ground main console creates a structural ship without a frame and forces new dual-mode equipment to Ground");

        void TransferModeShip(Map from, Map to)
        {
            using var changes = universe.ShipStructure.BeginChanges();
            RemoveFixtureBuilding(dualBuilding, from);
            RemoveFixtureBuilding((Building)groundPrimary.parent, from,
                () => groundPrimary.PostDeSpawn(from));
            SetFixtureFoundation(to, consoleCell, modeDeck, groundPrimary.shipId);
            SetFixtureFoundation(to, weaponCell, modeDeck, groundPrimary.shipId);
            PlaceFixtureBuilding((Building)groundPrimary.parent, to);
            groundPrimary.PostSpawnSetup(false);
            PlaceFixtureBuilding(dualBuilding, to);
            dualWeapon.PostSpawnSetup(false);
            groundPrimary.PostSwapMap();
        }

        TransferModeShip(groundMap, spaceMap);
        Check(groundPrimary.operationalMode == ShipOperationalMode.Space
            && dualWeapon.engagementMode == SpaceWeaponEngagementMode.Space,
            "Ground-to-Space transfer switches the ship and all dual-mode equipment to Space");
        TransferModeShip(spaceMap, groundMap);
        Check(groundPrimary.operationalMode == ShipOperationalMode.Ground
            && dualWeapon.engagementMode == SpaceWeaponEngagementMode.Ground,
            "Space-to-Ground transfer switches the ship and all dual-mode equipment back to Ground");
        universe.Controls.Reset();
        universe.objects.Clear();
        Find.Maps.Clear();
        ShipRegistry.ClearCaches();
        ShipPhysics.ClearCache();
        SpaceCollision.ClearCaches();
    }
}
