using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed class BomberAttackPlanner : ShipAttackPlanner
    {
        private readonly UniverseManager universe;
        private readonly DriveSubject subject;
        private CombatTrajectoryIntent attack, returning;
        private int attackRefresh, returnRefresh, side;
        private int returnCheck, attackDriveVersion = -1, returnDriveVersion = -1;
        private SpacePose predictedTarget;
        private SpacePose predictedPort;
        private int passEnter, passEnd;
        private Vector2 passOffset, crossing;
        private float halfSpan, passSpeed;
        private readonly List<CombatWeaponThreat>[] threats = Enumerable.Range(0, 8)
            .Select(_ => new List<CombatWeaponThreat>()).ToArray();

        internal BomberAttackPlanner(UniverseManager universe, DriveSubject subject)
        { this.universe = universe; this.subject = subject; }
        internal override void Reset() { attack = default; side = 0; attackRefresh = passEnter = passEnd = 0; }
        internal override void ResetReturn()
        {
            returning = default; returnRefresh = returnCheck = 0;
            foreach (var batch in threats) batch.Clear();
        }

        private static float Authority(DriveInfo drive) => Mathf.Min(drive.PreviewBraking(Vector2.right),
            drive.PreviewBraking(Vector2.left), drive.PreviewBraking(Vector2.up), drive.PreviewBraking(Vector2.down));

        private static bool Current(CombatTrajectoryIntent intent, SpaceObject own, int until)
        {
            if (intent.flightPath == null || Find.TickManager.TicksGame >= until) return false;
            float t = (Find.TickManager.TicksGame - intent.startTick) / 60f;
            intent.Sample(t, out var at, out _, out _, out _);
            return OrbitSphere.ArcCells(at, own.pose.position) < 3f;
        }
        private static CombatTrajectoryIntent Intent(BomberFlightPath path) => new CombatTrajectoryIntent
        { flightPath = path, seconds = 4f, startTick = Find.TickManager.TicksGame };

        private static BomberFlightPath Fit(SpacePose start, Vector2 end, Vector2 endVelocity, DriveInfo drive)
        {
            float a = Mathf.Max(.05f, Authority(drive));
            float duration = Mathf.Max(.5f, Mathf.Sqrt(2f * end.magnitude / a) * .5f,
                (endVelocity - start.velocity).magnitude / a);
            float angularDecay = Mathf.Min(1f, drive.PreviewAngular(start.angularVelocity > 0f ? -1 : 1)
                * .8f / Mathf.Max(.01f, Mathf.Abs(start.angularVelocity)));
            for (int i = 0; i < 24; i++)
            {
                var path = new BomberFlightPath(start, end, endVelocity, duration, angularDecay);
                if (path.Feasible(drive)) return path;
                duration *= 1.15f;
            }
            return null;
        }

        internal bool TryPass(out BomberPass pass)
        {
            pass = new BomberPass(attack, passEnter, passEnd);
            return attack.flightPath != null && Find.TickManager.TicksGame < passEnd;
        }

        private SpacePose PassPose(SpacePose target, Vector2 offset, float seconds)
        {
            var p = OrbitSphere.Move(target.position, target.velocity * seconds + offset);
            var velocity = SpaceTransform.TransportTangent(target.velocity + crossing * passSpeed, target.position, p);
            return new SpacePose(p, attack.flightPath?.start.angle ?? 0f) { velocity = velocity };
        }

        internal override bool Plan(SpaceObject own, SpacePose target, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent)
        {
            intent = default;
            var ship = ShipRegistry.ShipByIdentity(subject);
            var hasLeader = universe.Fleets.TryGetParent(subject, out var parent);
            var carrier = hasLeader ? ShipRegistry.ShipByIdentity(parent)
                : ship?.Anchor?.TryGetComp<CompEscortDrone>()?.Home?.Carrier;
            var weapon = ship?.Anchor?.TryGetComp<CompSpaceWeapon>();
            if (carrier?.IsValid != true || weapon == null || drive == null) return false;
            using var previews = drive.ReusePreviews();
            int now = Find.TickManager.TicksGame;
            if (attack.flightPath != null)
            {
                float elapsed = (now - attack.startTick) / 60f;
                float predictionError = OrbitSphere.ArcCells(OrbitSphere.Move(predictedTarget.position,
                    predictedTarget.velocity * elapsed), target.position);
                if (now < passEnd)
                {
                    if (now >= attackRefresh && (predictionError > 2f || attackDriveVersion != drive.version
                        || !Current(attack, own, passEnd)))
                    {
                        // Absolute crossing deadlines survive every target update.
                        float remaining = (passEnd - now) / 60f;
                        float approach = (passEnter - now) / 60f;
                        BomberFlightPath replacement = null;
                        if (approach > .25f)
                        {
                            var entry = PassPose(target, passOffset - crossing * halfSpan, approach);
                            replacement = BomberFlightPath.Join(own.pose, entry, approach, drive);
                            if (replacement != null)
                            {
                                var finish = PassPose(target, passOffset + crossing * halfSpan, remaining);
                                replacement.next = BomberFlightPath.Join(replacement.PoseAt(approach), finish, remaining - approach, drive);
                                if (replacement.next == null) replacement = null;
                            }
                        }
                        else
                            replacement = BomberFlightPath.Join(own.pose,
                                PassPose(target, passOffset + crossing * halfSpan, remaining), remaining, drive);
                        if (replacement != null && replacement.KeepsSpeed(target, Mathf.Max(0f, approach - 2f),
                            remaining, Mathf.Max(5f, passSpeed * .7f), clearance - 8f + weapon.EffectiveRange))
                        { attack = Intent(replacement); predictedTarget = target; }
                        else if (OrbitSphere.ArcCells(own.pose.position, target.position) < clearance + weapon.EffectiveRange)
                        {
                            // An unreachable window releases aiming, not momentum. Do not follow an
                            // obsolete decelerating approach while the target continues to maneuver.
                            var finish = own.pose;
                            var targetVelocity = SpaceTransform.TransportVelocity(target, own.pose.position);
                            var relative = own.pose.velocity - targetVelocity;
                            var direction = relative.sqrMagnitude > .01f ? relative.normalized : crossing;
                            var wanted = targetVelocity + direction * Mathf.Max(passSpeed, relative.magnitude);
                            var delta = Vector2.ClampMagnitude(wanted - own.pose.velocity, Authority(drive) * .5f * remaining);
                            finish.position = OrbitSphere.Move(finish.position, (finish.velocity + delta * .5f) * remaining);
                            finish.velocity = SpaceTransform.TransportTangent(own.pose.velocity + delta, own.pose.position, finish.position);
                            var departure = BomberFlightPath.Join(own.pose, finish, remaining, drive);
                            if (departure != null)
                            {
                                attack = Intent(departure);
                                attackRefresh = passEnd;
                                attackDriveVersion = drive.version;
                                intent = attack; return true;
                            }
                        }
                        // If the new window is unreachable, finish the existing pass at speed.
                        attackRefresh = now + 30; attackDriveVersion = drive.version;
                    }
                    intent = attack; return true;
                }
                // A missed shot is not a command to stop or turn back inside the firing window.
                if (OrbitSphere.ArcCells(own.pose.position, target.position) < clearance + weapon.EffectiveRange
                    || now < passEnd + 120)
                { intent = attack; return true; }
            }
            Vector2 near = OrbitSphere.Offset(target.position, attack.flightPath != null
                ? own.pose.position : ShipRegistry.ShipPose(carrier).position).normalized;
            if (near.sqrMagnitude < .5f) near = OrbitSphere.Offset(target.position, own.pose.position).normalized;
            Vector2 lateral = new Vector2(-near.y, near.x);
            float lateralVelocity = Vector2.Dot(SpaceTransform.TransportVelocity(own.pose, target.position) - target.velocity, lateral);
            side = Mathf.Abs(lateralVelocity) > 2f ? (lateralVelocity > 0f ? -1 : 1)
                : Vector2.Dot(OrbitSphere.Offset(target.position, own.pose.position), lateral) >= 0f ? 1 : -1;
            float radius = Mathf.Max(clearance - 7.5f, weapon.EffectiveRange * .45f);
            halfSpan = weapon.EffectiveRange * .65f;
            passSpeed = Mathf.Max(12f, Mathf.Sqrt(Authority(drive) * Mathf.Max(10f, radius) * 2f));
            float window = halfSpan * 2f / passSpeed;
            var control = universe.Controls.ExistingFor(ship);
            var peers = BomberAttackTraffic.Read(universe, ship, control.FireControl.Target);
            float earliest = Mathf.Max(2f, OrbitSphere.ArcCells(own.pose.position, target.position) / (passSpeed * .85f));
            int ordinal = 0;
            if (hasLeader)
            {
                var siblings = universe.Fleets.Children(parent);
                for (int n = 0; n < siblings.Count && siblings[n] != subject; n++) ordinal++;
            }
            BomberFlightPath path = null;
            float arrival = 0f;
            for (int i = 0; i < 70; i++)
            {
                int lane = (i + ordinal) % 7;
                float bend = lane == 0 ? 0f : (lane + 1) / 2 * .22f * (lane % 2 == 0 ? -1 : 1);
                Vector2 radial = SpaceTransform.Rotate(near, bend);
                crossing = -side * new Vector2(-radial.y, radial.x);
                passOffset = radial * radius;
                arrival = earliest * Mathf.Pow(1.22f, i / 7);
                var entry = PassPose(target, passOffset - crossing * halfSpan, arrival);
                entry.angle = own.pose.angle;
                path = BomberFlightPath.Join(own.pose, entry, arrival, drive);
                if (path != null)
                {
                    var finish = PassPose(target, passOffset + crossing * halfSpan, arrival + window);
                    path.next = BomberFlightPath.Join(path.PoseAt(arrival), finish, window, drive);
                    if (path.next != null && path.KeepsSpeed(target, Mathf.Max(0f, arrival - 2f),
                        arrival + window, Mathf.Max(5f, passSpeed * .7f), clearance - 8f + weapon.EffectiveRange)
                        && BomberAttackTraffic.ClearWindow(universe, ship, control.FireControl.Target, path, arrival, window, peers)
                        && universe.Projectiles.HullRouteClear(ship, Intent(path), 0f, out _, out _)) break;
                }
                path = null;
            }
            if (path == null)
            {
                // Keep an existing fly-through while a fresh, physically feasible entry is unavailable.
                if (attack.flightPath != null) { intent = attack; return true; }
                Vector2 escape = own.pose.velocity.sqrMagnitude > 1f ? own.pose.velocity.normalized
                    : OrbitSphere.Offset(target.position, own.pose.position).normalized;
                var departure = Fit(own.pose, escape * Mathf.Max(40f, passSpeed * 4f), escape * passSpeed, drive);
                attack = departure == null ? CombatFlightPlanner.Brake(own.pose, drive, now) : Intent(departure);
                passEnter = passEnd = now;
                intent = attack;
                return true;
            }
            attack = Intent(path);
            passEnter = now + Mathf.CeilToInt(arrival * 60f);
            passEnd = passEnter + Mathf.CeilToInt(window * 60f);
            predictedTarget = target; attackRefresh = now + 30; attackDriveVersion = drive.version;
            intent = attack;
            return true;
        }

        private void CaptureThreats(ShipBase ship, SpaceObject own, float interval)
        {
            foreach (var batch in threats) batch.Clear();
            foreach (var enemy in universe.objects.SelectMany(frame => ShipFireControl.Candidates(ship, own, frame)))
                for (int i = 0; i < threats.Length; i++)
                    CombatWeaponThreat.CaptureRaw(enemy, universe.FrameForShip(enemy), (i + 1) * interval, threats[i], own);
        }
        private float Exposure(BomberFlightPath path, Vector2 half, float interval, float elapsed = 0f)
        {
            float result = 0f;
            for (int i = 0; i < threats.Length; i++)
            {
                path.Sample(elapsed + (i + 1) * interval, out var position, out var velocity, out float angle, out _);
                foreach (var threat in threats[i])
                {
                    // Compare coverage without assuming commanded acceleration guarantees a dodge.
                    threat.Score(position, velocity, half, angle, Vector2.zero, out float rate, out _);
                    result += rate * interval;
                }
            }
            return result;
        }

        internal override bool PlanReturn(SpaceObject own, SpacePose port, float clearance,
            DriveInfo drive, out CombatTrajectoryIntent intent)
        {
            intent = default;
            var ship = ShipRegistry.ShipByIdentity(subject);
            if (ship?.IsValid != true || drive == null) return false;
            int now = Find.TickManager.TicksGame;
            float elapsed = (now - returning.startTick) / 60f;
            bool continuation = returnDriveVersion == drive.version && Current(returning, own, returnRefresh)
                && OrbitSphere.ArcCells(OrbitSphere.Move(predictedPort.position, predictedPort.velocity * elapsed), port.position) < 3f;
            if (returnDriveVersion == drive.version && now < returnCheck && (continuation || returning.flightPath == null))
            { intent = returning; return true; }
            using var previews = drive.ReusePreviews();
            Vector2 home = OrbitSphere.Offset(own.pose.position, port.position);
            Vector2 portVelocity = SpaceTransform.TransportVelocity(port, own.pose.position);
            Vector2 relative = own.pose.velocity - portVelocity;
            float a = Mathf.Max(.05f, Authority(drive));
            float stopping = relative.sqrMagnitude / (2f * a);
            // Ordinary reference navigation owns final matching and recovery.
            returnCheck = now + 60; returnDriveVersion = drive.version;
            if (home.magnitude < Mathf.Max(12f, stopping + 6f)) { returning = default; return true; }
            var half = CombatWeaponThreat.HullHalfExtents(ship);
            float speed = Mathf.Max(relative.magnitude, Mathf.Sqrt(a * Mathf.Min(home.magnitude, 60f)));
            Vector2 direction = home.normalized, lateral = new Vector2(-direction.y, direction.x);
            BomberFlightPath best = null;
            float bestCost = float.PositiveInfinity;
            float interval = Mathf.Clamp(home.magnitude / Mathf.Max(1f, speed), 4f, 24f) / threats.Length;
            CaptureThreats(ship, own, interval);
            if (threats.All(batch => batch.Count == 0)) { returning = default; return true; }
            bool keep = false;
            if (continuation && universe.Projectiles.HullRouteClear(ship, returning, elapsed, out _, out _))
            {
                best = returning.flightPath;
                bestCost = Exposure(best, half, interval, elapsed) + Mathf.Max(0f, best.TotalDuration - elapsed) * 2f;
                keep = true;
            }
            foreach (int bend in new[] { 0, -1, 1, -2, 2 })
            {
                Vector2 heading = (direction + lateral * bend).normalized;
                Vector2 offset = heading * Mathf.Min(home.magnitude * .6f, Mathf.Max(25f, speed * 4f));
                var candidate = Fit(own.pose, offset, portVelocity + heading * speed, drive);
                if (candidate == null) continue;
                candidate.Sample(candidate.duration, out var joinPosition, out var joinVelocity, out float joinAngle, out float joinOmega);
                var join = new SpacePose(joinPosition, joinAngle) { velocity = joinVelocity, angularVelocity = joinOmega };
                float arrival = candidate.duration;
                for (int i = 0; i < 3; i++)
                {
                    var futurePort = OrbitSphere.Move(port.position, port.velocity * arrival);
                    candidate.next = Fit(join, OrbitSphere.Offset(joinPosition, futurePort),
                        SpaceTransform.TransportVelocity(port, joinPosition), drive);
                    if (candidate.next == null) break;
                    arrival = candidate.TotalDuration;
                    if (port.velocity.sqrMagnitude < .0001f) break;
                }
                if (candidate.next == null) continue;
                float exposure = Exposure(candidate, half, interval);
                if (bend == 0 && exposure <= .001f) { returning = default; return true; }
                var trial = Intent(candidate);
                if (!universe.Projectiles.HullRouteClear(ship, trial, 0, out _, out _)) continue;
                float cost = exposure + candidate.TotalDuration * 2f + Mathf.Abs(bend) * .2f;
                if (cost < bestCost * (keep ? .85f : 1f)) { best = candidate; bestCost = cost; keep = false; }
            }
            if (keep) { intent = returning; return true; }
            intent = best == null ? CombatFlightPlanner.Brake(own.pose, drive, Find.TickManager.TicksGame) : Intent(best);
            returning = intent;
            predictedPort = port;
            returnRefresh = Find.TickManager.TicksGame + Mathf.Max(60, Mathf.CeilToInt((best?.TotalDuration ?? 1f) * 60f) - 60);
            return true;
        }
    }
}
