using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static (ShipBase root, ShipBase middle, ShipBase child) FleetTreeShips(UniverseManager universe, Faction owner)
    {
        Map map = FleetMap(universe, 49960).map;
        ShipBase root = AddTestConsole(map, owner, 49961).Vessel;
        ShipBase middle = AddTestConsole(map, owner, 49962).Vessel;
        ShipBase child = AddTestConsole(map, owner, 49963).Vessel;
        ShipStructureChanges.Notify(map);
        universe.Fleets.RebuildAndValidate();
        return (root, middle, child);
    }

    static void CheckFleetManagementSubjects(UniverseManager universe)
    {
        var detachedMap = TestMap(49967);
        CompSpaceShuttle detachedShuttle = AddTestHull(detachedMap, Faction.OfPlayer, 49968);
        ShipStructureChanges.Notify(detachedMap, building: (Building)detachedShuttle.parent);
        universe.Fleets.RefreshManagementSubjects();
        Check(universe.Fleets.All.Any(node => node.Subject == detachedShuttle.Vessel.Identity),
            "fleet management enumerates a live shuttle from the ship identity index without a SpaceObject scan");

        var mothballed = (Pawn)Raw(typeof(Pawn));
        mothballed.def = (ThingDef)Raw(typeof(ThingDef));
        mothballed.def.defName = "fleetMothballedPawn";
        mothballed.def.label = "mothballed pawn";
        mothballed.def.category = ThingCategory.Pawn;
        mothballed.thingIDNumber = 49969;
        var mothballedCommand = new CompPawnFleetCommand { parent = mothballed };
        Set(typeof(ThingWithComps), mothballed, "comps", new List<ThingComp> { mothballedCommand });
        var mothballedPawns = (HashSet<Pawn>)typeof(RimWorld.Planet.WorldPawns)
            .GetField("pawnsMothballed", Private).GetValue(Find.WorldPawns);
        mothballedPawns.Add(mothballed);
        universe.Fleets.RefreshManagementSubjects();
        Check(!universe.Fleets.All.Any(node => node.Subject
                == new DriveSubject(0, mothballed.thingIDNumber, DriveSubjectKind.Personnel)),
            "fleet management excludes mothballed world pawns from live personnel");
        MethodInfo enumerateLive = typeof(FleetCommandService).GetMethod("EnumerateLiveSubjects",
            BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo enumerateLiveMoveNext = enumerateLive.DeclaringType
            .GetNestedTypes(BindingFlags.NonPublic)
            .Single(type => type.Name.Contains("<EnumerateLiveSubjects>"))
            .GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Check(typeof(FleetCommandService).GetMethod("LivePersonnel",
                BindingFlags.Static | BindingFlags.NonPublic) == null
            && typeof(FleetCommandService).GetMethod("ResolvePersonnel",
                BindingFlags.Static | BindingFlags.NonPublic) == null
            && CollisionCalls(enumerateLiveMoveNext).Any(method => method.Name == "get_AllLiveShips"),
            "fleet management discovers parked personnel through the common ShipBase identity index");
    }

    static void CheckFleetTreeEdits(UniverseManager universe)
    {
        var faction = Faction.OfPlayer;
        var (a, b, c) = FleetTreeShips(universe, faction);
        ShipBase enemy = AddTestConsole(a.Map, FleetEnemy, 49964).Vessel;
        ShipStructureChanges.Notify(a.Map);
        MethodInfo compatible = typeof(FleetCommandService).GetMethod("Compatible",
            BindingFlags.Static | BindingFlags.NonPublic);
        Check((bool)compatible.Invoke(null, new object[]
                { new DriveSubject(0, 1, DriveSubjectKind.Personnel),
                    new DriveSubject(0, 2, DriveSubjectKind.Personnel) })
            && (bool)compatible.Invoke(null, new object[]
                { new DriveSubject(0, 1, DriveSubjectKind.Personnel), a.Identity })
            && (bool)compatible.Invoke(null, new object[]
                { a.Identity, new DriveSubject(0, 1, DriveSubjectKind.Personnel) }),
            "fleet links are type-neutral across personnel and other vessel identities");

        Check(universe.Fleets.Attach(faction, a.Identity, b.Identity).Accepted
            && universe.Fleets.Attach(faction, b.Identity, c.Identity).Accepted,
            "fleet tree stores nested A-to-B-to-C direct relationships");
        Check(universe.Fleets.TryGetParent(b.Identity, out DriveSubject parentB) && parentB == a.Identity
            && universe.Fleets.RootOf(c.Identity) == a.Identity
            && universe.Fleets.TryGetParent(c.Identity, out DriveSubject parentC) && parentC == b.Identity,
            "fleet tree derives one parent while preserving the intermediate node's children");

        FleetBehaviorGraph behavior = b.FleetCommand.behavior;
        string active = b.FleetCommand.activeStateId;
        a.FleetCommand.followLayout = FleetFollowLayout.Ring;
        a.FleetCommand.followSpacing = 19f;
        a.FleetCommand.Touch();
        b.FleetCommand.followRankPreference = FleetFollowRankPreference.PreferFront;
        b.FleetCommand.Touch();
        Check(universe.Fleets.Reparent(faction, b.Identity, c.Identity).Accepted == false,
            "fleet tree rejects ancestor cycles");
        Check(!universe.Fleets.Attach(faction, a.Identity, enemy.Identity).Accepted,
            "fleet tree rejects cross-faction direct members");

        Check(universe.Fleets.Detach(faction, b.Identity).Accepted
            && universe.Fleets.RootOf(c.Identity) == b.Identity
            && ReferenceEquals(behavior, b.FleetCommand.behavior)
            && active == b.FleetCommand.activeStateId
            && a.FleetCommand.followLayout == FleetFollowLayout.Ring
            && a.FleetCommand.followSpacing == 19f
            && b.FleetCommand.followRankPreference == FleetFollowRankPreference.PreferFront
            && universe.Fleets.TryGetParent(c.Identity, out parentC) && parentC == b.Identity,
            "detaching preserves leader layout and spacing, child rank preference, graph cursor and subtree");

        Check(universe.Fleets.Attach(faction, a.Identity, b.Identity).Accepted,
            "player intermediate node can be restored before destruction test");

        var fleets = universe.Fleets;
        var spare = AddTestConsole(a.Map, faction, 49983).Vessel.Identity;
        var reserve = AddTestConsole(a.Map, faction, 49984).Vessel.Identity;
        ShipStructureChanges.Notify(a.Map);
        DriveSubject[] Display(DriveSubject parent) => fleets.InDisplayOrder(fleets.All.Where(n =>
            n.Parent == parent && n.Facts.Faction == faction)).Select(n => n.Subject).ToArray();
        Check(fleets.Drop(faction, spare, a.Identity, TreePlacement.Before).Accepted
            && Display(default).First() == spare, "player can order roots");
        Check(fleets.Drop(faction, spare, c.Identity, TreePlacement.After).Accepted
            && Display(b.Identity).SequenceEqual(new[] { c.Identity, spare }),
            "cross-parent insertion resolves the target's real parent even when only the target is shown");
        Check(fleets.Drop(faction, reserve, c.Identity, TreePlacement.After).Accepted
            && Display(b.Identity).SequenceEqual(new[] { c.Identity, reserve, spare })
            && fleets.Drop(faction, spare, c.Identity, TreePlacement.Before).Accepted
            && Display(b.Identity).SequenceEqual(new[] { spare, c.Identity, reserve }),
            "dropping beside a visible sibling leaves an unshown sibling in its relative position");
        Check(fleets.Drop(faction, reserve, a.Identity, TreePlacement.Before).Accepted
            && fleets.Drop(faction, spare, c.Identity, TreePlacement.After).Accepted,
            "moving back to roots and into a marked sibling group uses the requested positions");
        var direct = fleets.Children(b.Identity).ToArray();
        int revision = b.FleetCommand.revision;
        int relations = 0;
        using var subscription = universe.FleetEvents.Subscribe(FleetEventKind.RelationChanged, _ => relations++);
        Dictionary<DriveSubject, Vector2> Slots() => FleetFormation.Assign(fleets.Children(b.Identity),
            FleetFormation.Slots(b.FleetCommand.followLayout, direct.Length, 10f),
            id => fleets.StateFor(id).followRankPreference);
        var slots = Slots();
        Check(fleets.Drop(faction, spare, c.Identity, TreePlacement.Before).Accepted
            && Display(b.Identity).SequenceEqual(new[] { spare, c.Identity })
            && fleets.Children(b.Identity).SequenceEqual(direct) && b.FleetCommand.revision == revision
            && relations == 0 && Slots().All(pair => pair.Value.Equals(slots[pair.Key])),
            "sibling display edits preserve formation slots, command revision and relation event count");
        Check(!fleets.Drop(faction, b.Identity, spare, TreePlacement.Inside).Accepted
            && !fleets.Drop(faction, b.Identity, enemy.Identity, TreePlacement.After).Accepted
            && !fleets.Drop(faction, b.Identity, b.Identity, TreePlacement.Before).Accepted
            && Display(b.Identity).SequenceEqual(new[] { spare, c.Identity }),
            "invalid moves preserve display order and the subtree");
        string orderPath = System.IO.Path.GetTempFileName();
        try
        {
            Scribe.saver.InitSaving(orderPath, "fleetOrder");
            universe.ExposeFleetDisplayRanks();
            Scribe.saver.FinalizeSaving();
            universe.fleetDisplayRanks.Clear();
            Scribe.loader.InitLoading(orderPath);
            universe.ExposeFleetDisplayRanks();
            Scribe.loader.FinalizeLoading();
            Check(Display(b.Identity).SequenceEqual(new[] { spare, c.Identity })
                && Display(default).Take(2).SequenceEqual(new[] { reserve, a.Identity }),
                "Scribe reload restores both the root order and the player's sibling order");
        }
        finally { System.IO.File.Delete(orderPath); }

        Set(Find.FactionManager, "allFactions", new List<Faction> { faction });
        var archive = new ArchivedSpaceObject { objectId = 49965, mapData = FleetArchivePayload(b) };
        var parentId = b.Identity;
        universe.objects.Add(archive);
        var anchor = (Building)b.Anchor;
        RemoveFixtureBuilding(anchor, a.Map);
        ShipStructureChanges.Notify(a.Map);
        universe.Fleets.RebuildAndValidate();
        Check(universe.Fleets.Facts(parentId).Representation == FleetSubjectRepresentation.Archived
            && universe.Fleets.RootOf(c.Identity) == a.Identity
            && universe.Fleets.TryGetParent(c.Identity, out parentC) && parentC == parentId
            && Display(parentId).SequenceEqual(new[] { spare, c.Identity }),
            "cold archive resolves the middle parent's own saved outgoing edge");
        string beforeDetach = archive.mapData;
        Check(universe.Fleets.Detach(faction, parentId).Accepted && beforeDetach == archive.mapData,
            "detaching an archived child writes only the live parent's list");
        archive.fleetAnchors = null;
        universe.Fleets.RebuildAndValidate();
        Check(!universe.Fleets.TryGetParent(parentId, out _) && !universe.Fleets.Children(a.Identity).Contains(parentId)
            && universe.Fleets.RootOf(c.Identity) == parentId
            && universe.Fleets.Children(parentId).SequenceEqual(direct),
            "rebuilding from the archived anchor does not restore the removed inbound edge");
        universe.objects.Remove(archive);
        var restored = AddTestConsole(a.Map, faction, parentId.key);
        RestoreFleetConsole(archive, restored);
        ShipStructureChanges.Notify(a.Map);
        universe.Fleets.RebuildAndValidate();
        Check(restored.Vessel.Identity == parentId && restored.fleetCommand.activeStateId == active
            && restored.fleetCommand.behavior.State(active) != null
            && !universe.Fleets.TryGetParent(parentId, out _)
            && universe.Fleets.Children(parentId).SequenceEqual(direct)
            && Display(parentId).SequenceEqual(new[] { spare, c.Identity })
            && universe.Fleets.TryGetParent(c.Identity, out parentC) && parentC == parentId,
            "restoring the middle console through Scribe retains its graph and child after detachment");
        Check(fleets.Drop(faction, spare, default, TreePlacement.RootEnd).Accepted
            && Display(default).Last() == spare && Display(parentId).SequenceEqual(new[] { c.Identity }),
            "moving a member to root appends it to the root display order");
        var escort = AddTestConsole(a.Map, faction, 49974);
        var survivor = AddTestHull(a.Map, faction, 49975);
        ShipStructureChanges.Notify(a.Map);
        Check(universe.Fleets.Attach(faction, parentId, escort.Vessel.Identity).Accepted
            && universe.Fleets.Attach(faction, c.Identity, survivor.Vessel.Identity).Accepted,
            "the middle console has another direct child and the lost child has a surviving shuttle");
        var escortId = escort.Vessel.Identity;
        var survivorId = survivor.Vessel.Identity;
        int originalRevision = restored.fleetCommand.revision;
        int escortRevision = restored.fleetCommand.members.Last().revision;
        archive.mapData = FleetArchivePayload(escort.Vessel, restored.Vessel);
        string untouched = ArchiveExceptDirectMembers(archive, parentId.key);
        archive.fleetAnchors = null;
        RemoveFixtureBuilding((Building)escort.parent, a.Map);
        RemoveFixtureBuilding((Building)restored.parent, a.Map);
        universe.objects.Add(archive);
        ShipStructureChanges.Notify(a.Map);
        universe.Fleets.RebuildAndValidate();
        string beforeFailedWrite = archive.mapData;
        Check(!ArchivedMapStore.EditMembers(archive, parentId, command =>
            {
                command.RemoveMember(escortId);
                throw new System.IO.InvalidDataException("Injected archive edit failure");
            })
            && archive.mapData == beforeFailedWrite
            && archive.FleetAnchors[parentId].members.Select(link => link.Subject).SequenceEqual(new[] { c.Identity, escortId }),
            "a failed archive edit leaves both the saved list and its lookup cache intact");
        archive.FleetAnchors[parentId].members.Clear(); // A discarded projection must never overwrite the saved list.
        universe.Fleets.NotifyPermanentlyDestroyed(c.Identity, c.FleetCommand);
        archive.fleetAnchors = null;
        universe.Fleets.RebuildAndValidate();
        RestoreFleetConsole(archive, restored);
        Check(!universe.Fleets.TryGetParent(c.Identity, out _) && universe.Fleets.Children(parentId).SequenceEqual(new[] { escortId })
            && restored.fleetCommand.revision == originalRevision + 1
            && restored.fleetCommand.members.Single().revision == escortRevision,
            "archived loss removes only the lost child and increments the owner's revision once");
        Check(universe.Fleets.ResolveRecovery(universe.Fleets.Recoveries.Single(), reconnect: true).Accepted,
            "the archived owner can reconnect the surviving shuttle");
        archive.fleetAnchors = null;
        universe.Fleets.RebuildAndValidate();
        RestoreFleetConsole(archive, restored);
        var order = new[] { escortId, survivorId };
        Check(restored.fleetCommand.revision == originalRevision + 2
            && restored.fleetCommand.members.Select(link => link.Subject).SequenceEqual(order)
            && restored.fleetCommand.members.Select(link => link.revision).SequenceEqual(new[] { escortRevision, originalRevision + 2 })
            && universe.Fleets.Children(parentId).SequenceEqual(order)
            && order.All(child => universe.Fleets.TryGetParent(child, out var owner) && owner == parentId)
            && ArchiveExceptDirectMembers(archive, parentId.key) == untouched,
            "the recovered archive round-trips member kinds, order and revisions without changing other XML");
        Check(universe.Fleets.Attach(faction, a.Identity, parentId).Accepted,
            "the first game has an active relationship before switching saves");
        var nextGame = CreateMapWorld();
        var (nextRoot, nextMiddle, _) = FleetTreeShips(nextGame, Faction.OfPlayer);
        Check(nextMiddle.Identity == parentId && nextRoot.Identity == a.Identity
            && !nextGame.Fleets.TryGetParent(nextMiddle.Identity, out _)
            && nextGame.Fleets.Children(nextRoot.Identity).Count == 0,
            "switching games with overlapping identities rebuilds both relationship indexes in isolation");
    }

    static void CheckPlayerFleetRecovery(UniverseManager universe)
    {
        var faction = Faction.OfPlayer;
        var (a, b, c) = FleetTreeShips(universe, faction);
        Check(universe.Fleets.Attach(faction, a.Identity, b.Identity).Accepted
            && universe.Fleets.Attach(faction, b.Identity, c.Identity).Accepted, "player recovery starts with three linked ships");
        b.FleetCommand.EnsureBehavior();
        FleetBehaviorGraph behavior = b.FleetCommand.behavior;
        universe.Fleets.NotifyPermanentlyDestroyed(b.Identity, b.FleetCommand);
        FleetRecoveryProposal proposal = universe.Fleets.Recoveries.SingleOrDefault();
        Check(proposal != null && !universe.Fleets.TryGetParent(c.Identity, out _)
            && universe.Fleets.RootOf(c.Identity) == c.Identity,
            "destroying a player intermediate node creates one pending splice proposal");
        Check(universe.Fleets.ResolveRecovery(proposal, reconnect: true).Accepted
            && universe.Fleets.TryGetParent(c.Identity, out DriveSubject parentC) && parentC == a.Identity
            && universe.Fleets.RootOf(c.Identity) == a.Identity
            && ReferenceEquals(behavior, b.FleetCommand.behavior),
            "accepting recovery atomically splices direct survivors while preserving their state");

        var harmony = new HarmonyLib.Harmony("DeltaV.Regression.FleetDeath");
        harmony.CreateClassProcessor(typeof(Patch_FleetPersonnelDeath)).Patch();
        try
        {
            foreach (bool reconnect in new[] { false, true })
            {
                if (universe.Fleets.TryGetParent(c.Identity, out _)) universe.Fleets.Detach(faction, c.Identity);
                var pawn = (Pawn)Raw(typeof(Pawn));
                pawn.thingIDNumber = reconnect ? 81101 : 81102;
                pawn.def = TestBuildingDef("FleetMember");
                pawn.def.category = ThingCategory.Pawn;
                pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
                pawn.Name = new NameSingle("Fleet member");
                pawn.health = (Pawn_HealthTracker)Raw(typeof(Pawn_HealthTracker));
                Set(pawn.health, "pawn", pawn);
                Set(pawn.health, "healthState", PawnHealthState.Mobile);
                Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)-1);
                Set(typeof(Thing), pawn, "factionInt", faction);
                var comp = new CompPawnFleetCommand { parent = pawn };
                Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { comp });
                var payload = new AbstractPawn();
                ((ThingOwner<Thing>)payload.GetDirectlyHeldThings()).InnerListForReading.Add(pawn);
                var obj = new SpaceObject(pawn.thingIDNumber, new SpacePose(Vector3.forward, 0f)) { Payload = payload };
                universe.objects.Add(obj);
                universe.Fleets.RebuildAndValidate();
                Check(universe.Fleets.Attach(faction, a.Identity, comp.Vessel.Identity).Accepted
                    && universe.Fleets.Attach(faction, comp.Vessel.Identity, c.Identity).Accepted,
                    "live crew can head the subtree before its normal death");
                var survivorGraph = c.FleetCommand.behavior;
                pawn.health.SetDead();
                comp.PostDestroy(DestroyMode.Vanish, null);
                var recovery = universe.Fleets.Recoveries.Single();
                Check(universe.Fleets.ResolveRecovery(recovery, reconnect).Accepted
                    && universe.Fleets.TryGetParent(c.Identity, out var recoveredParent) == reconnect
                    && (!reconnect || recoveredParent == a.Identity)
                    && ReferenceEquals(survivorGraph, c.FleetCommand.behavior),
                    "ordinary personnel death and subsequent cleanup offer one recovery and retain the subtree");
                universe.objects.Remove(obj);
            }
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    static void CheckFleetSuccession(UniverseManager universe)
    {
        var (root, firstAdded, selected) = FleetTreeShips(universe, FleetEnemy);
        var fleet = universe.Fleets;
        Check(fleet.Attach(FleetEnemy, root.Identity, firstAdded.Identity).Accepted
            && fleet.Attach(FleetEnemy, root.Identity, selected.Identity).Accepted
            && fleet.Drop(FleetEnemy, selected.Identity, firstAdded.Identity, TreePlacement.Before).Accepted,
            "the second member is moved first in the displayed order");
        root.FleetCommand.promoteFirstChild = true;
        var loss = fleet.CaptureLoss(root.Identity, root.FleetCommand);
        loss();
        loss();
        Check(!fleet.TryGetParent(selected.Identity, out _)
            && fleet.TryGetParent(firstAdded.Identity, out var owner) && owner == selected.Identity
            && selected.FleetCommand.promoteFirstChild && fleet.Recoveries.Count == 0,
            "the selected successor takes over once, inherits succession and receives surviving siblings");
        fleet.NotifyPermanentlyDestroyed(selected.Identity, selected.FleetCommand);
        Check(!fleet.TryGetParent(firstAdded.Identity, out _) && firstAdded.FleetCommand.promoteFirstChild,
            "a second root loss promotes the remaining ship");
    }

    static void CheckNpcFleetRecovery(UniverseManager universe)
    {
        var other = FleetEnemy;
        var (enemy, enemyMiddle, enemyChild) = FleetTreeShips(universe, other);
        Check(universe.Fleets.Attach(other, enemy.Identity, enemyMiddle.Identity).Accepted
            && universe.Fleets.Attach(other, enemyMiddle.Identity, enemyChild.Identity).Accepted,
            "NPC fleet uses the same nested relationship model");
        universe.Fleets.NotifyPermanentlyDestroyed(enemyMiddle.Identity, enemyMiddle.FleetCommand);
        Check(universe.Fleets.TryGetParent(enemyChild.Identity, out DriveSubject npcParent)
                && npcParent == enemy.Identity && universe.Fleets.Recoveries.Count == 0,
            "NPC intermediate loss auto-splices without opening a player recovery proposal");
    }
}
