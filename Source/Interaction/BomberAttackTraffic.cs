using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace DeltaV
{
    // A controller's commitment is a disposable prediction, never a second movement state.
    internal readonly struct BomberPass
    {
        internal readonly CombatTrajectoryIntent trajectory;
        internal readonly int enter, end;
        internal BomberPass(CombatTrajectoryIntent trajectory, int enter, int end)
        { this.trajectory = trajectory; this.enter = enter; this.end = end; }
    }

    internal static class BomberAttackTraffic
    {
        internal static List<BomberPass> Read(UniverseManager universe, ShipBase own, CombatTarget target)
        {
            var result = new List<BomberPass>();
            foreach (var frame in universe.objects)
            foreach (var other in frame.Ships)
            {
                if (other == null || other.Identity == own.Identity || other.Faction != own.Faction) continue;
                var control = universe.Controls.ExistingFor(other);
                if (control?.AutoManeuver.TryBomberPass(out var enemy, out var pass) == true
                    && enemy.Ship == target.Ship && pass.end > Find.TickManager.TicksGame)
                    result.Add(pass);
            }
            result.Sort((a, b) => a.enter.CompareTo(b.enter));
            return result;
        }

        internal static SpacePose Predict(UniverseManager universe, SpaceObject frame, float seconds)
        {
            foreach (var ship in frame.Ships)
                if (universe.Controls.ExistingFor(ship)?.AutoManeuver.TryBomberPass(out _, out var pass) == true)
                {
                    float elapsed = (Find.TickManager.TicksGame - pass.trajectory.startTick) / 60f;
                    pass.trajectory.Sample(elapsed + seconds, out var p, out var v, out float a, out float w);
                    return new SpacePose(p, a) { velocity = v, angularVelocity = w };
                }
            var pose = frame.pose;
            pose.position = OrbitSphere.Move(pose.position, pose.velocity * seconds);
            pose.angle += pose.angularVelocity * seconds;
            return pose;
        }

        internal static bool ClearWindow(UniverseManager universe, ShipBase own, CombatTarget target,
            BomberFlightPath path, float arrival, float window, List<BomberPass> peers)
        {
            int now = Find.TickManager.TicksGame;
            float separation = ShipFireControl.HullRadius(own) * 2f + 1f;
            foreach (var peer in peers)
                for (int i = 0; i <= 8; i++)
                {
                    float t = Mathf.Max(0f, arrival - 2f) + (window + 2f) * i / 8f;
                    var p = path.PoseAt(t);
                    peer.trajectory.Sample((now - peer.trajectory.startTick) / 60f + t, out var q, out _, out _, out _);
                    if (OrbitSphere.ArcCells(p.position, q) < separation) return false;
                }
            var control = universe.Controls.ExistingFor(own)?.FireControl;
            var weapon = own.Anchor?.TryGetComp<CompSpaceWeapon>();
            if (control == null || weapon == null) return false;
            for (int i = 0; i < 3; i++)
            {
                float t = arrival + window * (i + 1) / 4f;
                if (control.CanBombAt(weapon, path.PoseAt(t), target, t)) return true;
            }
            return false;
        }
    }
}
