using System;
using System.Collections.Generic;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    static void CheckFleetFormation()
    {
        List<Vector2> wedge = FleetFormation.Slots(FleetFollowLayout.Wedge, 37, 10f);
        List<Vector2> line = FleetFormation.Slots(FleetFollowLayout.LineAbreast, 37, 10f);
        List<Vector2> column = FleetFormation.Slots(FleetFollowLayout.Column, 37, 10f);
        List<Vector2> ring = FleetFormation.Slots(FleetFollowLayout.Ring, 37, 10f);
        Check(wedge.Count == 37 && line.Count == 37 && column.Count == 37 && ring.Count == 37
            && wedge.TrueForAll(slot => float.IsFinite(slot.x) && float.IsFinite(slot.y))
            && ring.TrueForAll(slot => float.IsFinite(slot.x) && float.IsFinite(slot.y)),
            "ordinary fleet layouts generate finite slots without a member-count cap");

        var front = new DriveSubject(0, 1, DriveSubjectKind.Shuttle);
        var automatic = new DriveSubject(0, 2, DriveSubjectKind.Shuttle);
        var rear = new DriveSubject(0, 3, DriveSubjectKind.Shuttle);
        var preferences = new Dictionary<DriveSubject, FleetFollowRankPreference>
        {
            [front] = FleetFollowRankPreference.PreferFront,
            [automatic] = FleetFollowRankPreference.Automatic,
            [rear] = FleetFollowRankPreference.PreferRear
        };
        Dictionary<DriveSubject, Vector2> assigned = FleetFormation.Assign(
            new[] { rear, automatic, front }, FleetFormation.Slots(FleetFollowLayout.Ring, 3, 10f),
            subject => preferences[subject]);
        Check(assigned[front].x >= assigned[automatic].x
            && assigned[automatic].x >= assigned[rear].x,
            "front and rear preferences bias stable slot assignment without becoming fixed coordinates");

        bool initialized = false;
        float heading = 0f, omega = 0f;
        FleetFormation.AdvanceHeading(ref initialized, ref heading, ref omega,
            Vector2.right * 5f, 1.2f, 1);
        float east = heading;
        FleetFormation.AdvanceHeading(ref initialized, ref heading, ref omega,
            Vector2.zero, -2.4f, 60);
        Check(Math.Abs(SpaceTransform.WrapAngle(heading - east)) < .00001f && omega == 0f,
            "a stationary rotating leader preserves the last movement heading and slot frame");
        FleetFormation.AdvanceHeading(ref initialized, ref heading, ref omega,
            Vector2.up * 5f, -2.4f, 1);
        Check(heading > east && heading < Mathf.PI / 2f && omega > 0f,
            "a new travel direction rotates the shared formation heading smoothly instead of snapping");

        var leader = new SpacePose(Vector3.forward, -1.7f)
        { velocity = new Vector2(3f, 1f), angularVelocity = 4f };
        SpacePose held = FleetFormation.ReferencePose(leader, new Vector2(-10f, 4f), east, 0f);
        SpacePose turning = FleetFormation.ReferencePose(leader, new Vector2(-10f, 4f), heading, omega);
        var unspunLeader = leader; unspunLeader.angularVelocity = 0f;
        SpacePose unspun = FleetFormation.ReferencePose(unspunLeader, new Vector2(-10f, 4f), east, 0f);
        var headingFrame = leader; headingFrame.angle = east;
        Check(held.angularVelocity == unspun.angularVelocity
            && SpaceTransform.RelativeAngle(held, unspun) == 0f
            && Math.Abs(SpaceTransform.RelativeAngle(held, headingFrame)) < .000001f
            && OrbitSphere.ArcCells(held.position, turning.position) > .01f,
            "formation references ignore hull spin while smooth heading changes move their slots");

        Check(Math.Abs(FleetFormation.Spacing(12f, 7f, 5f) - 24f) < .00001f
            && Math.Abs(FleetFormation.Spacing(-4f, 7f, 5f) - 12f) < .00001f,
            "formation spacing is an uncapped non-negative hull-clearance setting");
        var universe = CreateMapWorld();
        using var odyssey = new FixtureOdyssey();
        var host = FleetMap(universe, 65920);
        InitializeScalePocketTile(host.map);
        host.pose = new SpacePose(Vector3.forward, .3f) { velocity = new Vector2(9f, 4f), angularVelocity = .5f };
        var carrier = AddTestConsole(host.map, Faction.OfPlayer, 65921).Vessel;
        var shuttle = AddTestHull(host.map, Faction.OfPlayer, 65922).Vessel;
        var deck = FixtureFoundation("formationDeck");
        var berth = carrier.Anchor.Position + IntVec3.East;
        MoveCombatFixture(shuttle.Anchor, berth);
        SetFixtureFoundation(host.map, carrier.Anchor.Position, deck, carrier.Identity.key);
        SetFixtureFoundation(host.map, berth, deck, carrier.Identity.key);
        ShipStructureChanges.Notify(host.map);
        var pawn = (Pawn)Raw(typeof(Pawn));
        pawn.def = TestBuildingDef("formationPawn");
        pawn.def.race = new RaceProperties { intelligence = Intelligence.Humanlike };
        pawn.health = new Pawn_HealthTracker(pawn);
        pawn.thingIDNumber = 65923;
        Set(typeof(Thing), pawn, "positionInt", berth);
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(host.map));
        var holder = new CompPawnFleetCommand { parent = pawn };
        Set(typeof(ThingWithComps), pawn, "comps", new List<ThingComp> { holder });
        foreach (ShipBase aboard in new[] { shuttle, holder.Vessel })
        {
            ShipBase anchor = FleetFormationService.ReferenceShip(aboard, host);
            Check(anchor == carrier, "a parked personnel or shuttle leader uses its physical carrier");
            SpacePose formation = FleetFormationService.LeaderPose(aboard, anchor, host);
            SpacePose deckPoint = ShipRegistry.ShipPose(shuttle);
            Check(OrbitSphere.ArcCells(formation.position, ShipRegistry.ShipPose(carrier).position) < .001f
                && (formation.velocity - SpaceTransform.TransportVelocity(deckPoint, formation.position)).magnitude < .001f,
                "the carrier centers the formation and the rotating berth supplies leader velocity");
            Check(!FleetFormationService.ReferenceShip(aboard, null).IsValid, "loss of the host invalidates the reference");
        }
        var flight = FleetMap(universe, 65924);
        var emptyDeckCell = new IntVec3(4, 0, 4);
        Set(typeof(Thing), pawn, "positionInt", emptyDeckCell);
        Check(!FleetFormationService.ReferenceShip(holder.Vessel, host).IsValid,
            "a mapped leader outside every ship domain cannot use an unrelated carrier");
        flight.SetPersonnel(pawn, null);
        Set(typeof(Thing), pawn, "mapIndexOrState", (sbyte)Find.Maps.IndexOf(flight.map));
        Check(FleetFormationService.ReferenceShip(holder.Vessel, flight) == holder.Vessel,
            "the same leader supplies its own formation pose after leaving the carrier");
        var shuttleFlight = FleetMap(universe, 65925);
        var shuttleComp = shuttle.Anchor.TryGetComp<CompSpaceShuttle>();
        UnspawnFixture(shuttleComp, host.map);
        SpawnFixture(shuttleComp, shuttleFlight.map);
        Check(FleetFormationService.ReferenceShip(shuttle, shuttleFlight) == shuttle,
            "a released shuttle switches from its carrier to its independent flight position");
        CheckNestedFormationHeading(universe);
    }

    static void CheckNestedFormationHeading(UniverseManager universe)
    {
        var (root, hull) = FleetFlightPair(universe);
        ShipBase middle = hull.Vessel;
        var rootFrame = universe.FrameForShip(root);
        var middleFrame = universe.FrameForShip(middle);
        var leafFrame = FleetMap(universe, 65930);
        ShipBase leaf = AddTestHull(leafFrame.map, Faction.OfPlayer, 65931).Vessel;
        var replacementFrame = FleetMap(universe, 65932);
        ShipBase replacement = AddTestConsole(replacementFrame.map, Faction.OfPlayer, 65933).Vessel;
        ShipStructureChanges.Notify(leafFrame.map);
        ShipStructureChanges.Notify(replacementFrame.map);
        middle.FleetCommand.followLayout = FleetFollowLayout.Column;
        universe.Fleets.RebuildAndValidate();
        Check(universe.Fleets.Attach(Faction.OfPlayer, middle.Identity, leaf.Identity).Accepted,
            "nested column attaches to the middle ship in the root wedge");
        var formation = universe.FleetFormation;
        Check(formation.Follow(middle, rootFrame) && formation.Follow(leaf, middleFrame),
            "both levels have active ordinary-follow references");
        SpacePose Read(ShipBase ship)
        {
            object flight = ActiveAutopilotFlight(universe.Autopilot, ship.Identity);
            var reference = (Func<SpacePose, SpacePose>)flight.GetType().GetField("reference").GetValue(flight);
            return reference(ShipRegistry.ShipPose(ship));
        }
        void Tick() => Set(Find.TickManager, "ticksGameInt", Find.TickManager.TicksGame + 1);
        rootFrame.pose.velocity = Vector2.right * 10f;
        middleFrame.pose.velocity = Vector2.left * 4f;
        Read(middle);
        rootFrame.pose.velocity = Vector2.zero;
        Tick();
        SpacePose tail = Read(leaf);
        SpacePose center = ShipRegistry.ShipPose(middle);
        var offset = OrbitSphere.Offset(center.position, tail.position);
        Check(Math.Abs(SpaceTransform.RelativeAngle(tail, Read(middle))) < .00001f
            && offset.x < -1f && Math.Abs(offset.y) < .01f
            && (tail.velocity - center.velocity).magnitude < .01f,
            "with the root stopped, the column stays behind its reversing middle ship and follows its translation");
        rootFrame.pose.velocity = Vector2.up * 10f;
        Tick();
        tail = Read(leaf);
        SpacePose upstream = Read(middle);
        Check(upstream.angularVelocity > 0f && Math.Abs(SpaceTransform.RelativeAngle(tail, upstream)) < .00001f
            && Math.Abs(tail.angularVelocity - upstream.angularVelocity) < .00001f && Read(leaf).Equals(tail),
            "leaf-first evaluation inherits the same tick's smoothed turning frame without double stepping");
        Tick();
        upstream = Read(middle);
        Check(Math.Abs(SpaceTransform.RelativeAngle(Read(leaf), upstream)) < .00001f,
            "parent-first evaluation also shares the current heading");
        universe.Autopilot.Detach(middle.Identity);
        Tick();
        Check(Math.Abs(Math.Abs(Read(leaf).angle) - Mathf.PI) < .001f,
            "an interrupted ordinary follow stops passing down the root heading");
        replacementFrame.pose.velocity = Vector2.down * 8f;
        Check(universe.Fleets.Reparent(Faction.OfPlayer, middle.Identity, replacement.Identity).Accepted
            && formation.Follow(middle, replacementFrame) && formation.Follow(leaf, middleFrame),
            "the middle ship can follow a new parent with its column intact");
        Check(Math.Abs(Read(leaf).angle + Mathf.PI / 2f) < .001f,
            "reparenting in the same tick immediately selects the new upstream heading");
    }
}
