using System;
using System.Collections.Generic;
using DeltaV;
using UnityEngine;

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
        Check(held.angularVelocity == 0f && held.angle == east
            && OrbitSphere.ArcCells(held.position, turning.position) > .01f,
            "formation references ignore hull spin while smooth heading changes move their slots");

        Check(Math.Abs(FleetFormation.Spacing(12f, 7f, 5f) - 24f) < .00001f
            && Math.Abs(FleetFormation.Spacing(-4f, 7f, 5f) - 12f) < .00001f,
            "formation spacing is an uncapped non-negative hull-clearance setting");
        string formationSource = System.IO.File.ReadAllText("Source/Interaction/FleetFormation.cs");
        Check(formationSource.Contains("ShipRegistry.ShipPose(leaderShip)")
            && formationSource.Contains("ShipFireControl.HullRadius(leaderShip)")
            && !formationSource.Contains("OriginBoundsRadiusOf(target)"),
            "ordinary formation geometry follows the leader vessel rather than its shared map container");
    }
}
