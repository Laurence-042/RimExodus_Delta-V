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
            && ReferenceEquals(behavior, b.FleetCommand.behavior)
            && active == b.FleetCommand.activeStateId
            && a.FleetCommand.followLayout == FleetFollowLayout.Ring
            && a.FleetCommand.followSpacing == 19f
            && b.FleetCommand.followRankPreference == FleetFollowRankPreference.PreferFront
            && universe.Fleets.TryGetParent(c.Identity, out parentC) && parentC == b.Identity,
            "detaching preserves leader layout and spacing, child rank preference, graph cursor and subtree");

        Check(universe.Fleets.Attach(faction, a.Identity, b.Identity).Accepted,
            "player intermediate node can be restored before destruction test");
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
        Check(proposal != null && !universe.Fleets.TryGetParent(c.Identity, out _),
            "destroying a player intermediate node creates one pending splice proposal");
        Check(universe.Fleets.ResolveRecovery(proposal, reconnect: true).Accepted
            && universe.Fleets.TryGetParent(c.Identity, out DriveSubject parentC) && parentC == a.Identity
            && ReferenceEquals(behavior, b.FleetCommand.behavior),
            "accepting recovery atomically splices direct survivors while preserving their state");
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
