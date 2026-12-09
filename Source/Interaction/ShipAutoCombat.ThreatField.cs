using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed partial class ShipAutoManeuverControl
    {
        private bool UsesThreatManeuver(ShipBase ship, CombatStrategy strategy, CombatStrategyRule rule) =>
            strategy.UsesThreatManeuver(rule) && strategy.UsesCenterFire && ship.Combat.orderedParts.Count == 0
            && universe.Controls.ExistingFor(ship)?.SuppressAutomaticSystems != true;

        private List<EngagementCandidate> ThreatCandidates(ShipBase ship, ShipBase enemy, SpacePose self,
            SpacePose target, DriveInfo drive, CombatTacticSettings settings, float? alliedPhase)
        {
            var field = universe.ThreatField;
            var own = field.Read(ship);
            float clearance = ShipFireControl.HullRadius(ship) + ShipFireControl.HullRadius(enemy) + 8;
            CombatThreatField.Source main = null, fixedGun = null;
            foreach (var source in own.sources)
            {
                if (!source.active || !source.weapon.Accepts(enemy) || !settings.primaryWeapons.Includes(source.weapon)) continue;
                if (main == null || source.power > main.power) main = source;
                if (source.fixedGun && (fixedGun == null || source.power > fixedGun.power)) fixedGun = source;
            }
            float radius = Mathf.Max(clearance, main == null ? anchorDistance : Mathf.Max(main.minRange + 2, main.range * .8f));
            if (settings.distance > 0) radius = Mathf.Max(clearance, settings.distance);
            var reference = new SpacePose(target.position, 0);
            Vector2 offset = OrbitSphere.Offset(target.position, self.position);
            float phase = Mathf.Atan2(offset.y, offset.x);
            float ownPower = Mathf.Max(1, field.PowerAgainst(ship, enemy));
            float enemyPower = field.PowerAgainst(enemy, ship);
            bool pinned = settings.coordinateFlanking && field.Pinned(enemy, ship);
            var enemyFrame = universe.FrameForShip(enemy);
            enemyFrame.TryGetDrive(enemy.Identity, out var enemyDrive);
            float agility = drive.AvailableThrust / Mathf.Max(1, drive.mass);
            float enemyAgility = enemyDrive == null ? 0 : enemyDrive.AvailableThrust / Mathf.Max(1, enemyDrive.mass);
            float mobility = Mathf.Min(2, agility / Mathf.Max(.1f, enemyAgility));
            field.Prepare(ship, reference, radius);
            var candidates = new List<EngagementCandidate>(33);
            universe.Performance.engagementStarted++;
            for (int i = 0; i < 32; i++)
            {
                float angle = SpaceTransform.WrapAngle(phase + i * 2 * Mathf.PI / 32);
                Vector2 point = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
                float incoming = field.Query(point, out Vector2 danger);
                float rear = (1 - Mathf.Cos(angle - target.angle)) * .5f;
                float travel = Vector2.Distance(offset, point);
                float threat = 100 * incoming / Mathf.Max(ownPower, enemyPower * .1f);
                float score = -threat - .08f * travel + rear * mobility * (pinned ? 18 : 6);
                if (alliedPhase.HasValue)
                    score += 3 * (1 - Mathf.Abs(SpaceTransform.WrapAngle(angle - alliedPhase.Value)) / Mathf.PI);
                Vector3 position = OrbitSphere.Move(target.position, point);
                if (preferredRange is { radius: > 0 } guard)
                    score -= Mathf.Max(0, OrbitSphere.ArcCells(guard.center, position) - guard.radius);
                float targetBearing = Mathf.Atan2(-point.y, -point.x);
                float heading = fixedGun != null && offenseEnabled ? -fixedGun.mount
                    : danger.sqrMagnitude > .01f ? SpaceTransform.WrapAngle(Mathf.Atan2(danger.y, danger.x) - targetBearing)
                    : -ship.FrameAngle;
                var value = new CombatEngagementEvaluation.Result
                {
                    outgoing = offenseEnabled ? ownPower : 0, incoming = incoming,
                    travel = travel / Mathf.Max(1, Mathf.Sqrt(agility * Mathf.Max(1, travel))),
                    flank = rear, uncertain = true,
                    fixedAimWeapon = offenseEnabled ? fixedGun?.weapon : null,
                    fixedAimTarget = CombatTarget.ForShip(enemy.Identity)
                };
                var pose = new CombatAttackPose { behavior = CombatTactic.Automatic, distance = radius,
                    heading = heading, fireHeading = true, freeThrustFacing = false,
                    firepower = value.outgoing, readyOutput = value.outgoing, incomingScore = -threat,
                    distanceScore = -.08f * travel, mobility = mobility, preference = score };
                candidates.Add(new EngagementCandidate { phase = angle, score = score, pose = pose, value = value,
                    attack = offenseEnabled && main != null, outputRate = value.outgoing,
                    firstShotSeconds = main == null ? float.PositiveInfinity : Mathf.Max(value.travel, main.cooldown),
                    state = new SpacePose(position, targetBearing + heading) { velocity = SpaceTransform.TransportVelocity(target, position) },
                    localBearing = SpaceTransform.WrapAngle(angle - target.angle),
                    lane = new FleetPlanner.FiringLane(SpaceTransform.RotateInverse(point, target.angle),
                        ShipFireControl.HullRadius(ship), SpaceTransform.RotateInverse(point, target.angle), Vector2.zero) });
                universe.Performance.engagementCandidates++;
            }
            // Keep the current side for hysteresis, and only verify routes for the leading alternatives.
            var finalists = candidates.OrderByDescending(c => c.score).Take(fleetAttack != null ? 5 : 2).ToList();
            if (!finalists.Contains(candidates[0])) finalists.Add(candidates[0]);
            if (fleetAttack != null)
            {
                float escapeRange = Mathf.Max(radius, field.Read(enemy).range + clearance);
                Vector2 point = offset.normalized * escapeRange;
                float travel = Vector2.Distance(offset, point);
                float seconds = Mathf.Sqrt(4 * travel / Mathf.Max(.001f, agility * settings.movement));
                Vector3 position = OrbitSphere.Move(target.position, point);
                var pose = new CombatAttackPose { behavior = CombatTactic.Automatic, distance = escapeRange,
                    heading = -ship.FrameAngle, freeThrustFacing = true };
                var value = new CombatEngagementEvaluation.Result { travel = seconds, uncertain = true };
                finalists.Add(new EngagementCandidate { phase = phase, score = -1000 - travel,
                    pose = pose, value = value, escapeSeconds = seconds,
                    localBearing = SpaceTransform.WrapAngle(phase - target.angle),
                    state = new SpacePose(position, phase + Mathf.PI - ship.FrameAngle),
                    lane = new FleetPlanner.FiringLane(SpaceTransform.RotateInverse(point, target.angle),
                        ShipFireControl.HullRadius(ship), SpaceTransform.RotateInverse(point, target.angle),
                        SpaceTransform.RotateInverse(point, target.angle)) });
            }
            foreach (var candidate in finalists)
            {
                var action = EngagementAction(self, target, candidate.pose, candidate.phase, drive, settings);
                var route = CombatFlightPlanner.Plan(self, target, action, drive, Find.TickManager.TicksGame);
                route.localAnchor = SpaceCollision.TargetView.Of(own.frame).ToLocal(ship.HullCenter);
                if (!RouteClear(ship, route, out _, out _)) candidate.score = float.NegativeInfinity;
                candidate.pose.preference = candidate.score;
            }
            universe.Performance.engagementCompleted++;
            return finalists.OrderBy(c => c == candidates[0] ? 0 : 1).ToList();
        }
    }
}
