using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckFleetCommandTree(UniverseManager universe, Faction faction, Faction other)
    {
        var oldConsoleDef = ThingDefOf.PilotConsole;
        FactionDef oldFactionDef = faction.def, oldOtherDef = other.def;
        FactionManager oldFactionManager = Find.World.factionManager;
        Map map = null;
        Map detachedMap = null;
        MapSpaceObject frame = null;
        Pawn mothballed = null;
        HashSet<Pawn> mothballedPawns = null;
        try
        {
            faction.def = new FactionDef { isPlayer = true };
            other.def = new FactionDef { isPlayer = false };
            Find.World.factionManager = (FactionManager)Raw(typeof(FactionManager));
            Set(Find.World.factionManager, "ofPlayer", faction);
            ThingDefOf.PilotConsole = TestBuildingDef("fleetTreeConsole");
            map = TestMap(49960);
            frame = new MapSpaceObject(49960, map, new SpacePose(Vector3.forward, 0f));
            universe.objects.Add(frame);
            ShipBase a = AddTestConsole(map, faction, 49961).Vessel;
            ShipBase b = AddTestConsole(map, faction, 49962).Vessel;
            ShipBase c = AddTestConsole(map, faction, 49963).Vessel;
            ShipBase enemy = AddTestConsole(map, other, 49964).Vessel;
            ShipBase enemyMiddle = AddTestConsole(map, other, 49965).Vessel;
            ShipBase enemyChild = AddTestConsole(map, other, 49966).Vessel;
            ShipStructureChanges.Notify(map);
            universe.Fleets.RebuildAndValidate();

            detachedMap = TestMap(49967);
            CompSpaceShuttle detachedShuttle = AddTestHull(detachedMap, faction, 49968);
            ShipStructureChanges.Notify(detachedMap, building: (Building)detachedShuttle.parent);
            universe.Fleets.RefreshManagementSubjects();
            Check(universe.Fleets.All.Any(node => node.Subject == detachedShuttle.Vessel.Identity),
                "fleet management enumerates a live shuttle from the ship identity index without a SpaceObject scan");

            mothballed = (Pawn)Raw(typeof(Pawn));
            mothballed.def = (ThingDef)Raw(typeof(ThingDef));
            mothballed.def.defName = "fleetMothballedPawn";
            mothballed.def.label = "mothballed pawn";
            mothballed.def.category = ThingCategory.Pawn;
            mothballed.thingIDNumber = 49969;
            var mothballedCommand = new CompPawnFleetCommand { parent = mothballed };
            Set(typeof(ThingWithComps), mothballed, "comps", new List<ThingComp> { mothballedCommand });
            mothballedPawns = (HashSet<Pawn>)typeof(RimWorld.Planet.WorldPawns)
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
            universe.Fleets.NotifyPermanentlyDestroyed(b.Identity, b.FleetCommand);
            FleetRecoveryProposal proposal = universe.Fleets.Recoveries.SingleOrDefault();
            Check(proposal != null && !universe.Fleets.TryGetParent(c.Identity, out _),
                "destroying a player intermediate node creates one pending splice proposal");
            Check(universe.Fleets.ResolveRecovery(proposal, reconnect: true).Accepted
                && universe.Fleets.TryGetParent(c.Identity, out parentC) && parentC == a.Identity
                && ReferenceEquals(behavior, b.FleetCommand.behavior),
                "accepting recovery atomically splices direct survivors while preserving their state");

            Check(universe.Fleets.Attach(other, enemy.Identity, enemyMiddle.Identity).Accepted
                && universe.Fleets.Attach(other, enemyMiddle.Identity, enemyChild.Identity).Accepted,
                "NPC fleet uses the same nested relationship model");
            universe.Fleets.NotifyPermanentlyDestroyed(enemyMiddle.Identity, enemyMiddle.FleetCommand);
            Check(universe.Fleets.TryGetParent(enemyChild.Identity, out DriveSubject npcParent)
                    && npcParent == enemy.Identity && universe.Fleets.Recoveries.Count == 0,
                "NPC intermediate loss auto-splices without opening a player recovery proposal");
        }
        finally
        {
            if (mothballed != null) mothballedPawns?.Remove(mothballed);
            universe.Controls.Reset();
            if (frame != null) universe.objects.Remove(frame);
            if (detachedMap != null) Find.Maps.Remove(detachedMap);
            if (map != null) Find.Maps.Remove(map);
            ThingDefOf.PilotConsole = oldConsoleDef;
            Find.World.factionManager = oldFactionManager;
            faction.def = oldFactionDef;
            other.def = oldOtherDef;
            ShipRegistry.ClearCaches();
            universe.Fleets.RebuildAndValidate();
        }
    }

    static void CheckFleetState(UniverseManager universe, Faction faction, Faction other)
    {
        CheckFleetEventHub();
        CheckFleetBehaviorGraph(universe);
        CheckFleetFormation();
        CheckFleetLaunchFollowers(universe, faction);
        CheckFleetCommandTree(universe, faction, other);
    }
}
