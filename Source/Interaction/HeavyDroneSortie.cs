using UnityEngine;
using Verse;

namespace DeltaV
{
    internal enum DroneSortiePhase : byte { AwaitingOrder, Flank, Pass, Depart, Return }

    internal sealed class HeavyDroneSortie : IExposable
    {
        private DroneSortiePhase phase;
        private int targetKey, side;
        private DriveSubjectKind targetKind;
        private Vector2 approach, surfacePoint, exitVelocity;
        private System.Func<SpacePose, SpacePose> route;
        private bool recoveryQueued;
        private float turnProgress, turnSeconds;
        internal bool Dropping { get; private set; }
        internal DroneSortiePhase Phase => phase;

        internal void Assign(DriveSubject target, Vector2 targetLocalDirection, DriveSubject drone)
        {
            if (phase != DroneSortiePhase.AwaitingOrder || target.key <= 0) return;
            targetKey = target.key;
            targetKind = target.kind;
            approach = targetLocalDirection.normalized;
            if (approach == Vector2.zero) approach = Vector2.right;
            side = (drone.key & 1) == 0 ? 1 : -1;
            SetPhase(DroneSortiePhase.Flank);
        }

        private void SetPhase(DroneSortiePhase next)
        {
            phase = next;
            route = null;
        }
        internal void Recall()
        {
            if (phase != DroneSortiePhase.Return) SetPhase(DroneSortiePhase.Return);
        }

        internal void Tick(UniverseManager universe, CompEscortDrone drone)
        {
            var home = drone.Home;
            var own = universe.FrameForShip(drone.Vessel);
            if (own == null || phase == DroneSortiePhase.AwaitingOrder || recoveryQueued) return;
            if (home?.parent.Spawned != true)
            {
                if (route != null) universe.Autopilot.DetachReference(drone.Vessel.Identity, route);
                route = null;
                if (home == null || home.parent.Destroyed) SetPhase(DroneSortiePhase.AwaitingOrder);
                return;
            }
            var target = CombatTarget.ForShip(new DriveSubject(0, targetKey, targetKind));
            bool Resolve(out ResolvedCombatTarget enemy) => target.TryResolve(universe, out enemy)
                && ShipFireControl.CandidateValid(drone.Vessel, own, enemy.Container, enemy.Ship);
            ResolvedCombatTarget victim = default;
            if (phase != DroneSortiePhase.Return && !Resolve(out victim)) Recall();
            var gun = drone.parent.GetComp<CompSpaceWeapon>();
            Vector2 lateral = new Vector2(-approach.y, approach.x) * side;
            if (route != null && !universe.Autopilot.IsFollowing(drone.Vessel.Identity, route)) route = null;
            if (phase == DroneSortiePhase.Depart
                && Vector2.Dot(SpaceTransform.UniverseToShipLocal(victim.Pose, own.pose.position) - surfacePoint, approach) >= 26f) Recall();
            if (phase == DroneSortiePhase.Flank && route == null)
            {
                surfacePoint = approach * ShipFireControl.HullRadius(victim.Ship);
                float angular = own.TryGetDrive(drone.Vessel.Identity, out var drive)
                    ? Mathf.Min(drive.PreviewAngular(1), drive.PreviewAngular(-1)) : 0f;
                turnSeconds = Mathf.Clamp(2f * Mathf.Sqrt(Mathf.PI * .5f / Mathf.Max(.01f, angular)), .5f, 5f);
            }
            if (phase == DroneSortiePhase.Flank || phase == DroneSortiePhase.Pass)
            {
                Vector2 localPosition = SpaceTransform.UniverseToShipLocal(victim.Pose, own.pose.position);
                if (phase == DroneSortiePhase.Flank)
                {
                    var targetAtDrone = SpaceTransform.RigidPointPose(victim.Pose, localPosition, 0f);
                    var velocity = SpaceTransform.TransportVelocity(own.pose, victim.Pose.position)
                        - SpaceTransform.TransportVelocity(targetAtDrone, victim.Pose.position);
                    float crossingSpeed = Vector2.Dot(SpaceTransform.RotateInverse(velocity, victim.Pose.angle), lateral);
                    if (Vector2.Dot(localPosition, lateral) + Mathf.Max(0f, crossingSpeed) * turnSeconds >= 35f)
                        phase = DroneSortiePhase.Pass; // Same intercept, with a continuously moving reference.
                }
                if (phase == DroneSortiePhase.Pass)
                    turnProgress = Mathf.Min(1f, turnProgress + 1f / (60f * Mathf.Max(.5f, turnSeconds)));
                var muzzle = SpaceWeaponService.TargetingMuzzle(gun, own);
                if (OrbitSphere.ArcCells(muzzle, victim.Pose.position) <= gun.EffectiveRange + surfacePoint.magnitude)
                {
                    var view = SpaceCollision.TargetView.Of(victim.Container);
                    Vector2 from = view.UniverseToBackend(muzzle);
                    Vector2 ray = victim.Ship.HullCenter - from;
                    var query = new SpaceCollision.RayQuery(victim.Container, victim.Ship, collectCover: false);
                    if (query.Next(from, ray.normalized, gun.EffectiveRange, gun.WeaponProps.projectileDef, 0f,
                        null, null, null, null, out var contact) && contact.line == null && contact.guard == null)
                    {
                        var point = CombatTarget.At(view.BackendToUniverse(contact.point));
                        if (point.TryResolve(universe, out var resolved))
                        {
                            Dropping = true;
                            bool fired;
                            try { fired = universe.Weapons.ApplyControl(gun, own, new WeaponControlCommand(point, resolved, false, WeaponControlSource.Automatic)); }
                            finally { Dropping = false; }
                            if (fired)
                            {
                                var relative = SpaceTransform.TransportVelocity(own.pose, victim.Pose.position) - victim.Pose.velocity;
                                var local = SpaceTransform.RotateInverse(relative, victim.Pose.angle);
                                exitVelocity = lateral * Vector2.Dot(local, lateral);
                                SetPhase(DroneSortiePhase.Depart);
                            }
                        }
                    }
                }
            }
            if (route != null) return;
            DroneSortiePhase leg = phase;
            bool Valid() => drone.Vessel.IsValid && universe.FrameForShip(drone.Vessel) == own
                && home.parent.Spawned && (leg == DroneSortiePhase.Return
                    ? universe.FrameForShip(home.Carrier) != null : Resolve(out _));
            SpacePose Reference(SpacePose current)
            {
                if (leg == DroneSortiePhase.Return) return home.PortPose(universe.FrameForShip(home.Carrier));
                if (!Resolve(out var enemy)) return current;
                var flank = surfacePoint + approach * 36f + lateral * 40f;
                Vector2 offset = leg == DroneSortiePhase.Depart
                    ? SpaceTransform.UniverseToShipLocal(enemy.Pose, current.position)
                    : flank * (1f - Mathf.SmoothStep(0f, 1f, turnProgress));
                var pose = SpaceTransform.RigidPointPose(enemy.Pose, offset, 0f);
                if (leg == DroneSortiePhase.Depart)
                {
                    pose.velocity += SpaceTransform.TransportTangent(SpaceTransform.Rotate(exitVelocity + approach * 25f, enemy.Pose.angle),
                        enemy.Pose.position, pose.position);
                    pose.angle = SpaceTransform.WrapAngle(enemy.Pose.angle + Mathf.Atan2(-approach.y, -approach.x) - drone.Vessel.FrameAngle);
                }
                else
                {
                    float blendRate = 6f * turnProgress * (1f - turnProgress) / Mathf.Max(.5f, turnSeconds);
                    pose.velocity -= SpaceTransform.TransportTangent(SpaceTransform.Rotate(flank * blendRate, enemy.Pose.angle),
                        enemy.Pose.position, pose.position);
                    var line = OrbitSphere.Offset(current.position, pose.position);
                    var relative = SpaceTransform.TransportVelocity(pose, current.position) - current.velocity;
                    pose.angle = SpaceTransform.WrapAngle(Mathf.Atan2(line.y, line.x) - drone.Vessel.FrameAngle);
                    pose.angularVelocity = line.sqrMagnitude > .01f ? (line.x * relative.y - line.y * relative.x) / line.sqrMagnitude : 0f;
                }
                return pose;
            }
            void Arrived()
            {
                if (phase != leg) return;
                recoveryQueued = true;
                universe.QueueMapTransition(() =>
                {
                    recoveryQueued = false;
                    route = null;
                    if (Valid() && OrbitSphere.ArcCells(own.pose.position, Reference(own.pose).position) < 3f)
                        home.Recover((Building)drone.parent);
                });
            }
            if (!Valid()) return;
            route = Reference;
            void Failed() { if (route == Reference) { route = null; Recall(); } }
            if (leg == DroneSortiePhase.Return)
                universe.Autopilot.NavigateToReference(drone.Vessel.Identity, Reference, Valid, Arrived, _ => Failed());
            else if (leg == DroneSortiePhase.Depart)
                universe.Autopilot.FollowReference(drone.Vessel.Identity, Reference, true, Valid, Failed);
            else
                universe.Autopilot.Intercept(drone.Vessel.Identity, Reference, Valid, Failed);
        }
        public void ExposeData()
        {
            Scribe_Values.Look(ref phase, "phase");
            Scribe_Values.Look(ref targetKey, "targetKey");
            Scribe_Values.Look(ref targetKind, "targetKind");
            Scribe_Values.Look(ref approach, "approach");
            Scribe_Values.Look(ref side, "side");
            Scribe_Values.Look(ref surfacePoint, "surfacePoint");
            Scribe_Values.Look(ref turnProgress, "turnProgress");
            Scribe_Values.Look(ref turnSeconds, "turnSeconds");
            Scribe_Values.Look(ref exitVelocity, "exitVelocity");
        }
    }
}
