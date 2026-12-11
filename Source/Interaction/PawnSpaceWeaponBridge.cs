using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Direct personal-weapon entry for a one-cell spaceflight map. It asks the real
    /// equipment Verb to fire, while a same-call Harmony scope removes only the local
    /// map warmup/LOS constraints that cannot represent a universe target.
    /// </summary>
    internal static class PawnSpaceWeaponBridge
    {
        [System.ThreadStatic] private static Verb directCastVerb;

        internal static bool DirectCastActive(Verb verb) => verb != null && directCastVerb == verb;

        internal static bool SupportsCapturedProjectile(Verb verb) =>
            verb?.verbProps?.defaultProjectile?.projectile != null;

        internal static Verb PersonalVerb(Pawn pawn)
        {
            Verb equipped = pawn?.equipment?.PrimaryEq?.PrimaryVerb;
            if (SupportsCapturedProjectile(equipped)
                || pawn?.def?.GetModExtension<DefModExtension_PawnSpaceflight>() == null) return equipped;
            return pawn.verbTracker?.AllVerbs.FirstOrDefault(verb => verb.CasterPawn == pawn
                && SupportsCapturedProjectile(verb)) ?? equipped;
        }

        internal static bool IsSpacePrimaryVerb(Verb verb)
        {
            if (verb?.CasterPawn is not Pawn pawn || pawn.Spawned != true
                || PersonalVerb(pawn) != verb) return false;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            return universe?.FrameOf(pawn.Map) is MapSpaceObject frame
                && frame.PersonnelPawn == pawn && frame.PersonnelShip?.IsValid == true;
        }

        internal static bool TryAimAngle(Verb verb, out float angle)
        {
            angle = 0f;
            if (!IsSpacePrimaryVerb(verb)) return false;
            if (verb.EquipmentSource != null) return TryAimAngle(verb.EquipmentSource, out angle);
            var direction = verb.CasterPawn.TryGetComp<CompPawnFleetCommand>().Vessel.WeaponAimDirection;
            angle = new Vector3(direction.x, 0f, direction.y).AngleFlat();
            return true;
        }

        internal static bool TryAimAngle(Thing equipment, out float angle)
        {
            angle = 0f;
            if (!TryAimSource(equipment, out _, out PawnSpaceflightShip vessel)) return false;
            Vector2 direction = vessel.WeaponAimDirection;
            angle = new Vector3(direction.x, 0f, direction.y).AngleFlat();
            return true;
        }

        internal static bool TryAimPose(Thing equipment, ref Vector3 drawLocation, ref float aimAngle)
        {
            if (!TryAimSource(equipment, out Pawn pawn, out PawnSpaceflightShip vessel)) return false;
            Vector2 direction = vessel.WeaponAimDirection;
            float desiredAngle = new Vector3(direction.x, 0f, direction.y).AngleFlat();
            if (DegenerateLocalAim(pawn))
                drawLocation = ReorientDrawReach(drawLocation, aimAngle, desiredAngle, 0.4f);
            aimAngle = desiredAngle;
            return true;
        }

        private static bool TryAimSource(Thing equipment, out Pawn pawn,
            out PawnSpaceflightShip vessel)
        {
            pawn = null;
            vessel = null;
            if (equipment?.ParentHolder is not Pawn_EquipmentTracker tracker
                || tracker.pawn?.equipment?.Primary != equipment) return false;
            pawn = tracker.pawn;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe?.FrameOf(pawn.Map) is not MapSpaceObject frame
                || frame.PersonnelPawn != pawn || frame.PersonnelShip?.IsValid != true) return false;
            vessel = frame.PersonnelShip;
            return true;
        }

        private static bool DegenerateLocalAim(Pawn pawn)
        {
            if (pawn?.stances?.curStance is not Stance_Busy busy || !busy.focusTarg.IsValid)
                return false;
            Vector3 target = busy.focusTarg.HasThing
                ? busy.focusTarg.Thing.DrawPos
                : busy.focusTarg.Cell.ToVector3Shifted();
            return (target - pawn.DrawPos).MagnitudeHorizontalSquared() <= 0.001f;
        }

        internal static Vector3 ReorientDrawReach(Vector3 drawLocation, float previousAngle,
            float desiredAngle, float reach)
        {
            Vector3 previous = ForwardReach(previousAngle, reach);
            Vector3 desired = ForwardReach(desiredAngle, reach);
            return drawLocation - previous + desired;
        }

        private static Vector3 ForwardReach(float angle, float reach)
        {
            double radians = angle * System.Math.PI / 180d;
            return new Vector3((float)System.Math.Sin(radians) * reach, 0f,
                (float)System.Math.Cos(radians) * reach);
        }

        internal static bool BypassShootLine(Verb verb) => DirectCastActive(verb)
            || verb?.state == VerbState.Bursting && IsSpacePrimaryVerb(verb)
            || Current.Game?.GetComponent<UniverseManager>()?.Projectiles
                .NativeCastAuthorized(verb) == true;

        internal static bool TryFire(UniverseManager universe, PawnSpaceflightShip vessel,
            SpaceObject container, Vector2 mapPoint, bool automatic = false)
        {
            Pawn pawn = vessel?.pawn;
            if (universe == null || pawn?.Spawned != true || pawn.Map != container?.map
                || vessel.IsValid != true) return false;
            vessel.AimPersonalWeapon(mapPoint);
            if (Find.TickManager.Paused || pawn.stances?.curStance is Stance_Busy
                || pawn.WorkTagIsDisabled(WorkTags.Violent)
                || pawn.WorkTagIsDisabled(WorkTags.Shooting))
                return false;
            Verb verb = PersonalVerb(pawn);
            if (!SupportsCapturedProjectile(verb))
            {
                if (verb != null)
                    Log.WarningOnce($"[DeltaV] EVA personnel weapon on '{pawn.LabelCap}' "
                        + $"uses unsupported projectile behavior ({verb.GetType().FullName}).",
                        Gen.HashCombineInt(pawn.thingIDNumber, verb.GetType().GetHashCode()));
                return false;
            }
            if (!verb.Available())
                return false;
            if (automatic)
            {
                var muzzle = SpaceTransform.MapPointDirection(container, pawn.Map,
                    new Vector2(pawn.DrawPos.x, pawn.DrawPos.z));
                var aim = SpaceTransform.MapPointDirection(container, pawn.Map, mapPoint);
                if (!ShipFireSafety.ClearAutomaticAllies(universe, vessel, muzzle, aim, passesFleet: true)) return false;
            }

            // The real Verb only needs a legal local placeholder. Universe aim is carried
            // separately by the personnel ship; an out-of-map CurrentTarget lets third-party
            // muzzle/animation patches index the 1x1 map with invalid coordinates.
            IntVec3 targetCell = pawn.Position;

            Verb previous = directCastVerb;
            directCastVerb = verb;
            bool started;
            Vector2 direction = vessel.WeaponAimDirection;
            Vector3 placeholder = pawn.Position.ToVector3Shifted();
            int authorizationTicks = Mathf.Max(120, verb.verbProps.burstShotCount
                * Mathf.Max(1, verb.verbProps.ticksBetweenBurstShots) + 60);
            float timedFuseDistance = !automatic
                && vessel.Combat?.manualFireMode == ShipManualFireMode.PrecisionStrike
                ? PrecisionFuseDistance(container, pawn.Map, pawn, mapPoint) : -1f;
            universe.Projectiles.AuthorizeNativeFire(verb, null, pawn.Map, direction,
                verb.EffectiveRange, new Vector2(placeholder.x, placeholder.z),
                verb.EffectiveRange, authorizationTicks, timedFuseDistance,
                SpaceDamageSource.From(vessel, container));
            try
            {
                started = verb.TryStartCastOn(targetCell, surpriseAttack: false,
                    canHitNonTargetPawns: true, preventFriendlyFire: false,
                    nonInterruptingSelfCast: false);
            }
            finally { directCastVerb = previous; }
            if (!started) universe.Projectiles.CancelNativeFire(verb, null);
            return started;
        }

        /// <summary>手动精确打击的真实炮口到鼠标瞄点弧距；其他射击返回 -1。</summary>
        internal static float PrecisionFuseDistance(SpaceObject container, Map map,
            Pawn pawn, Vector2 aimMap)
        {
            if (container == null || map == null || pawn == null) return -1f;
            Vector2 muzzleMap = new Vector2(pawn.DrawPos.x, pawn.DrawPos.z);
            return OrbitSphere.ArcCells(
                SpaceTransform.MapPointDirection(container, map, muzzleMap),
                SpaceTransform.MapPointDirection(container, map, aimMap));
        }
    }
}
