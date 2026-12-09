using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DeltaV
{
    internal sealed partial class ShipAutoManeuverControl
    {
        private float engagementLocalBearing;
        private CombatEngagementEvaluation.Result engagementResult;
        internal sealed class EngagementCandidate
        {
            internal float phase, score, legacyScore, localBearing;
            internal bool attack;
            internal float firstShotSeconds = float.PositiveInfinity, outputRate;
            internal float escapeSeconds = float.PositiveInfinity;
            internal FleetPlanner.FiringLane lane;
            internal SpacePose state;
            internal CombatAttackPose pose;
            internal CombatEngagementEvaluation.Result value;
        }



        private List<EngagementCandidate> EngagementCandidates(ShipBase ship, ShipBase enemy, SpacePose self,
            SpacePose target, DriveInfo drive, CombatStrategyRule rule, CombatTacticSettings settings,
            float? alliedPhase)
        {
            if (UsesThreatManeuver(ship, universe.Controls.ExistingFor(ship)?.FireControl.Strategy(ship) ?? ship.Combat.strategy, rule))
                return ThreatCandidates(ship, enemy, self, target, drive, settings, alliedPhase);
            bool coordinated = fleetAttack != null;
            universe.Performance.engagementStarted++;
            var ownFrame = universe.FrameForShip(ship);
            var enemies = universe.objects.SelectMany(frame => ShipFireControl.Candidates(ship,
                ownFrame, frame)).OrderBy(s => OrbitSphere.ArcCells(self.position,
                    ShipRegistry.ShipPose(s).position)).Take(64).ToList();
            var defender = target; defender.angle -= enemy.FrameAngle;
            var evaluator = new CombatEngagementEvaluation(universe, ship, enemy, defender, enemies,
                offenseEnabled, settings.primaryWeapons, dualTable: true, coordinated: coordinated);
            var weapons = evaluator.primaryWeapons;
            Vector2 offset = OrbitSphere.Offset(target.position, self.position);
            float current = Mathf.Atan2(offset.y, offset.x);
            float radius = Mathf.Max(1, offset.magnitude);
            Vector2 relative = SpaceTransform.TransportVelocity(self, target.position) - target.velocity;
            float tangent = Vector2.Dot(relative, new Vector2(-Mathf.Sin(current), Mathf.Cos(current)));
            var phases = new List<float> { current };
            void Phase(float value)
            {
                value = SpaceTransform.WrapAngle(value);
                if (phases.All(p => Mathf.Abs(SpaceTransform.WrapAngle(p - value)) > .001f)) phases.Add(value);
            }
            bool freeReposition = settings.behavior == CombatTactic.Automatic && settings.bearing == CombatBearing.Free;
            if (freeReposition)
            {
                if (reposition.initialized) Phase(target.angle + engagementLocalBearing);
                Phase(current + tangent * 4 / radius);
                if (alliedPhase.HasValue) Phase(alliedPhase.Value);
                // Stagger the existing twelve samples so identical fighters can offer distinct lanes.
                float start = target.angle + (coordinated ? (ownerId.key * .61803399f % 1f) * Mathf.PI / 6f : 0f);
                for (int i = 0; i < 12; i++) Phase(start + i * Mathf.PI / 6);
            }
            else if (settings.bearing != CombatBearing.Free)
            {
                phases.Clear();
                Phase((settings.bearing == CombatBearing.Enemy ? target.angle : 0) + settings.bearingDegrees * Mathf.Deg2Rad);
            }
            else if (settings.behavior == CombatTactic.HoldRange && reposition.initialized)
            { phases.Clear(); Phase(reposition.PhaseAt(target.position)); }
            float strongest = 0, strongestAngle = 0;
            for (int i = 0; i < 4; i++)
            {
                float angle = i * Mathf.PI / 2;
                float a = CombatAttackPose.Acceleration(drive, Vector2.right, angle);
                if (a > strongest) { strongest = a; strongestAngle = angle; }
            }
            float separation = CombatWeaponThreat.HullHalfExtents(ship).magnitude
                + CombatWeaponThreat.HullHalfExtents(enemy).magnitude + 2;
            var distances = new List<float>();
            void Distance(float value)
            {
                value = Mathf.Max(separation, value);
                if (distances.All(d => Mathf.Abs(d - value) > 1)) distances.Add(value);
            }
            if (settings.distance > 0) distances.Add(settings.distance);
            else
            {
                Distance(radius);
                var ranges = weapons.Select(w => Mathf.Max(w.minRange + 2, w.range * .85f - w.muzzle.magnitude)).OrderBy(x => x).ToList();
                if (ranges.Count > 0) { Distance(ranges[ranges.Count / 2]); Distance(ranges[0]); }
                if (rule.maneuverCurves?.distance?.points?.Count > 0)
                {
                    var curve = rule.maneuverCurves.distance;
                    float preferred = curve.points.OrderByDescending(p => p.y).First().x;
                    // An increasing extrapolated curve must be able to request opening
                    // beyond its last knot. Bound the extra search by the physical
                    // accelerate/brake reach over the maximum search interval.
                    if (curve.extendRight && curve.points.Count >= 2
                        && curve.points[curve.points.Count - 1].y > curve.points[curve.points.Count - 2].y)
                    {
                        const float reachSeconds = 30f;
                        float opening = radius + .25f * strongest * settings.movement * reachSeconds * reachSeconds;
                        if (curve.Evaluate(opening) > curve.Evaluate(preferred)) preferred = opening;
                    }
                    if (distances.Count >= 3) distances.RemoveAt(distances.Count - 1);
                    Distance(preferred);
                }
            }
            float escapeDistance = float.PositiveInfinity;
            if (coordinated)
            {
                escapeDistance = Mathf.Max(radius, weapons.Select(w => w.range).DefaultIfEmpty(separation).Max()) + separation + 16f;
                if (distances.Count >= 3) distances.RemoveAt(2);
                Distance(escapeDistance);
            }
            float alpha = Mathf.Min(drive.PreviewAngular(1), drive.PreviewAngular(-1));
            var ownHalf = CombatWeaponThreat.HullHalfExtents(ship);
            var candidates = new List<EngagementCandidate>();
            var legacyThreats = new List<CombatWeaponThreat>();
            if (rule.maneuverCurves?.incoming != null || rule.maneuverCurves?.projectileSeconds != null)
                foreach (var other in enemies) CombatWeaponThreat.Capture(other, universe.FrameForShip(other), 3, legacyThreats);
            float LegacyScore(ref CombatAttackPose pose, SpacePose state)
            {
                var curves = rule.maneuverCurves;
                pose.distanceScore = curves?.distance?.Evaluate(pose.distance) ?? 0;
                float rate = 0, impact = 8;
                foreach (var threat in legacyThreats)
                {
                    if (!threat.Threatens(ship)) continue;
                    threat.Score(state.position, state.velocity, ownHalf, state.angle, Vector2.zero, out float dps, out float seconds);
                    rate += dps; if (dps > 0) impact = Mathf.Min(impact, seconds);
                }
                pose.incomingScore = curves?.incoming?.Evaluate(rate) ?? 0;
                pose.timeScore = curves?.projectileSeconds?.Evaluate(impact) ?? 0;
                pose.overlapScore = 0;
                return pose.distanceScore + pose.outgoingScore + pose.alignmentScore + pose.incomingScore + pose.timeScore + pose.overlapScore;
            }
            var orderedWeapons = weapons.OrderByDescending(w => w.damageRate).ToArray();
            var leadHeadings = new float?[orderedWeapons.Length];
            float selfAngle = self.angle, targetAngle = target.angle, targetSpin = target.angularVelocity;
            float? reversalBraking = null;
            Vector2 currentTangent = new Vector2(-Mathf.Sin(current), Mathf.Cos(current));
            foreach (float phase in phases)
            {
                float delta = SpaceTransform.WrapAngle(phase - current);
                if (freeReposition && (settings.direction == CombatTurn.Clockwise && delta > .001f
                    || settings.direction == CombatTurn.Counterclockwise && delta < -.001f)) continue;
                Vector2 radial = new Vector2(Mathf.Cos(phase), Mathf.Sin(phase));
                Vector2 phaseTangent = new Vector2(-Mathf.Sin(phase), Mathf.Cos(phase));
                var position = OrbitSphere.Move(target.position, radial * radius);
                var line = OrbitSphere.Offset(position, target.position);
                float lineAngle = Mathf.Atan2(line.y, line.x);
                var headings = new List<float>();
                if (settings.facing != CombatFacing.Automatic)
                    headings.Add((settings.facing == CombatFacing.Target ? 0 : settings.facingDegrees * Mathf.Deg2Rad) - ship.FrameAngle);
                else
                {
                    headings.Add(SpaceTransform.WrapAngle(selfAngle - lineAngle));
                    for (int gunIndex = 0; gunIndex < orderedWeapons.Length; gunIndex++)
                    {
                        float heading = (leadHeadings[gunIndex] ??=
                            orderedWeapons[gunIndex].LeadHeading(radius, Vector2.zero));
                        if (headings.All(h => Mathf.Abs(SpaceTransform.WrapAngle(h - heading)) > .1f)) headings.Add(heading);
                        if (headings.Count >= 3) break;
                    }
                    if (headings.Count < 4 && headings.All(h => Mathf.Abs(SpaceTransform.WrapAngle(h - strongestAngle)) > .1f))
                        headings.Add(strongestAngle);
                }
                foreach (float distance in distances)
                {
                    // Position and transported velocity do not depend on the attitude variant.
                    position = OrbitSphere.Move(target.position, radial * distance);
                    line = OrbitSphere.Offset(position, target.position); lineAngle = Mathf.Atan2(line.y, line.x);
                    Vector2 velocity = SpaceTransform.TransportVelocity(target, position)
                        + SpaceTransform.TransportTangent(phaseTangent * (targetSpin * distance), target.position, position);
                    float travel = Mathf.Abs(delta) * distance + Mathf.Abs(distance - radius);
                    float translationTime = travel < 1 ? 0 : Mathf.Sqrt(4 * travel / Mathf.Max(.001f, strongest * settings.movement));
                    float guardPenalty = preferredRange is { radius: > 0f } range
                        ? Mathf.Max(0f, OrbitSphere.ArcCells(range.center, position) - range.radius) : 0f;
                    foreach (float heading in headings.Take(4))
                    {
                        float angle = SpaceTransform.WrapAngle(lineAngle + heading);
                        var state = new SpacePose(position, angle)
                        {
                            velocity = velocity,
                            angularVelocity = targetSpin
                        };
                        var pose = new CombatAttackPose { behavior = settings.behavior, distance = distance, heading = heading,
                            freeThrustFacing = settings.facing == CombatFacing.Automatic };
                        var value = evaluator.Evaluate(state, ref pose, rule.maneuverCurves);
                        float turn = Mathf.Abs(SpaceTransform.WrapAngle(angle - selfAngle));
                        value.travel = translationTime + Mathf.Sqrt(4 * turn / Mathf.Max(.001f, alpha));
                        float required = targetSpin * distance;
                        if (Mathf.Abs(delta) * distance > 1)
                            required += Mathf.Sign(delta) * CombatFlightPlanner.CruiseSpeed(drive, heading, distance,
                                delta >= 0 ? 1 : -1, settings.movement, pose.freeThrustFacing);
                        Vector2 requestedVelocity = currentTangent * required;
                        value.velocity = (requestedVelocity - relative).magnitude / Mathf.Max(.001f, strongest);
                        value.reverse = required * tangent < 0 ? Mathf.Abs(tangent) / (reversalBraking ??=
                            Mathf.Max(.001f, drive.PreviewBraking(SpaceTransform.RotateInverse(SpaceTransform.TransportTangent(
                                currentTangent * Mathf.Sign(tangent), target.position, self.position), selfAngle)))) : 0;
                        value.flank = alliedPhase.HasValue ? 1 - Mathf.Abs(SpaceTransform.WrapAngle(phase - alliedPhase.Value)) / Mathf.PI : 0;
                        float extra = LegacyScore(ref pose, state);
                        extra -= guardPenalty;
                        candidates.Add(new EngagementCandidate { phase = phase, pose = pose, state = state,
                            value = value, score = value.Score(rule.engagement) + extra, legacyScore = extra,
                            attack = coordinated && (value.outgoing > 0 || pose.fireHeading) && distance < escapeDistance - 1,
                            localBearing = SpaceTransform.WrapAngle(phase - targetAngle) });
                    }
                }
            }
            // Check routes for leading attitude variants and both continuation candidates.
            // Two leading phases × two attitudes, plus current/continuation, is at most six.
            List<EngagementCandidate> finalists;
            if (coordinated)
            {
                var attacks = candidates.Where(c => c.attack);
                var firstShot = attacks.OrderBy(c => c.value.travel).FirstOrDefault();
                var attack = attacks.GroupBy(c => c.phase)
                    .Select(g => g.OrderByDescending(c => c.score).First()).OrderByDescending(c => c.score).Take(5);
                if (firstShot != null) attack = new[] { firstShot }.Concat(attack.Where(c => c.phase != firstShot.phase)).Take(5);
                var escape = candidates.Where(c => c.pose.distance >= escapeDistance - 1).OrderByDescending(c => c.score).Take(1);
                finalists = attack.Concat(escape).ToList();
            }
            else
            {
                finalists = freeReposition
                    ? candidates.GroupBy(c => c.phase).OrderByDescending(g => g.Max(c => c.score)).Take(2)
                        .SelectMany(g => g.OrderByDescending(c => c.score).Take(2)).ToList()
                    : candidates.OrderByDescending(c => c.score).Take(4).ToList();
                foreach (float phase in phases.Take(freeReposition ? 2 : 0))
                {
                    var keep = candidates.Where(c => Mathf.Abs(SpaceTransform.WrapAngle(c.phase - phase)) < .001f)
                        .OrderByDescending(c => c.score).FirstOrDefault();
                    if (keep != null && !finalists.Contains(keep)) finalists.Add(keep);
                }
            }
            foreach (var candidate in finalists)
            {
                var action = EngagementAction(self, target, candidate.pose, candidate.phase, drive, settings);
                var reference = CombatFlightPlanner.Plan(self, target, action, drive, Verse.Find.TickManager.TicksGame);
                reference.localAnchor = SpaceCollision.TargetView.Of(ownFrame).ToLocal(ship.HullCenter);
                if (RouteClear(ship, reference, out _, out _))
                {
                    candidate.value = evaluator.Refine(candidate.state, candidate.value);
                    candidate.score = candidate.value.Score(rule.engagement) + candidate.legacyScore;
                    if (coordinated && !candidate.attack && evaluator.LeavesMainFire(candidate.state))
                        candidate.escapeSeconds = candidate.value.travel;
                    if (coordinated && candidate.attack)
                    {
                        foreach (var part in candidate.value.contributions)
                        {
                            if (part.side != CombatEngagementSide.Outgoing || part.damage + part.guard <= 0) continue;
                            candidate.outputRate += part.damage + part.guard;
                            candidate.firstShotSeconds = Mathf.Min(candidate.firstShotSeconds,
                                Mathf.Max(candidate.value.travel, part.weapon.CooldownTicksLeft / 60f));
                        }
                    }
                }
                else candidate.score = float.NegativeInfinity;
                if (coordinated)
                {
                    var center = SpaceTransform.UniverseToShipLocal(target, candidate.state.position);
                    Vector2 muzzle = center, aim = Vector2.zero;
                    if (candidate.attack && candidate.value.fixedAimWeapon is CompSpaceWeapon fixedGun)
                    {
                        var gun = weapons.FirstOrDefault(w => w.source == fixedGun);
                        muzzle = SpaceTransform.UniverseToShipLocal(target, SpaceTransform.ShipLocalToUniverse(candidate.state, gun.muzzle));
                        if (candidate.value.fixedAimPart is Verse.Thing part)
                        {
                            var view = SpaceCollision.TargetView.Of(universe.FrameForShip(enemy));
                            aim = SpaceTransform.UniverseToShipLocal(target, view.BackendToUniverse(
                                SpaceCollision.RayQuery.PartPosition(view, part)));
                        }
                    }
                    candidate.lane = new FleetPlanner.FiringLane(center, ownHalf.magnitude, muzzle, candidate.attack ? aim : center);
                }
                candidate.pose.preference = candidate.score;
            }
            var result = finalists.OrderBy(c => Mathf.Abs(SpaceTransform.WrapAngle(c.phase - current)) < .001f ? 0 : 1).ToList();
            universe.Performance.engagementCompleted++;
            return result;
        }

        private CombatManeuverIntent EngagementAction(SpacePose self, SpacePose target,
            CombatAttackPose pose, float phase, DriveInfo drive, CombatTacticSettings settings, bool preserveCircleHeading = false)
        {
            var action = new CombatManeuverIntent { behavior = pose.behavior, distance = pose.distance,
                heading = pose.heading, bearing = phase, bearingRate = settings.bearing == CombatBearing.Enemy
                    || settings.bearing == CombatBearing.Free && settings.behavior == CombatTactic.Automatic ? target.angularVelocity : 0 };
            bool circle = settings.behavior == CombatTactic.Circle && settings.bearing == CombatBearing.Free;
            if (circle)
            {
                action.bearing = null;
                action.tangentSpeed = turnDirection * CombatFlightPlanner.CruiseSpeed(drive, pose.heading, pose.distance,
                    turnDirection, settings.movement, pose.freeThrustFacing);
            }
            if (pose.fireHeading || settings.facing != CombatFacing.Automatic || circle && preserveCircleHeading) return action;
            Vector2 offset = OrbitSphere.Offset(target.position, self.position);
            float current = Mathf.Atan2(offset.y, offset.x);
            float delta = SpaceTransform.WrapAngle(phase - current);
            if (!circle && Mathf.Abs(delta) * offset.magnitude < 8 && Mathf.Abs(offset.magnitude - pose.distance) < 8) return action;
            Vector2 thrust = new Vector2(offset.magnitude - pose.distance,
                -Mathf.Clamp(delta * offset.magnitude, -pose.distance, pose.distance));
            if (circle)
            {
                Vector2 relative = SpaceTransform.TransportVelocity(self, target.position) - target.velocity;
                float radial = Vector2.Dot(relative, offset.normalized);
                float speed = Vector2.Dot(relative, new Vector2(-offset.y, offset.x).normalized);
                thrust = new Vector2(speed * speed / Mathf.Max(1, offset.magnitude) + radial * .7f
                    + (offset.magnitude - pose.distance) * .2f, -(action.tangentSpeed - speed) * .5f);
            }
            Vector2 toward = OrbitSphere.Offset(self.position, target.position);
            float actualHeading = SpaceTransform.WrapAngle(self.angle - Mathf.Atan2(toward.y, toward.x));
            float thrustAngle = Mathf.Atan2(thrust.y, thrust.x), best = -1, bestTurn = float.PositiveInfinity;
            float alpha = Mathf.Min(drive.PreviewAngular(1), drive.PreviewAngular(-1));
            for (int i = 0; i < (circle ? 5 : 4); i++)
            {
                float heading = i == 4 ? actualHeading : SpaceTransform.WrapAngle(thrustAngle + i * Mathf.PI / 2);
                float a = CombatAttackPose.Acceleration(drive, thrust.normalized, heading);
                float turn = Mathf.Abs(SpaceTransform.WrapAngle(heading - actualHeading));
                // Compare available impulse over the next flight-reference horizon.
                // A slow-turning hull must not abandon usable present thrust for an
                // axis it cannot bring to bear during that horizon.
                float turnTime = Mathf.Sqrt(4 * turn / Mathf.Max(.001f, alpha));
                float usable = circle ? a * Mathf.Max(0, 1 - turnTime / 4) : a;
                // Transfers compare complete attitude candidates above. Retain that
                // candidate's orientation preference when equally strong axes exist.
                float tieTurn = circle ? turn : Mathf.Abs(SpaceTransform.WrapAngle(heading - pose.heading));
                if (usable > best + .0001f || Mathf.Abs(usable - best) <= .0001f && tieTurn < bestTurn)
                { best = usable; bestTurn = tieTurn; action.heading = heading; }
            }
            return action;
        }
    }
}
