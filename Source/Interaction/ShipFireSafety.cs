using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Final fire-safety authority. It reads only the firing ship's persistent combat settings and
    /// real geometry; callers do not carry fleet- or controller-specific safety flags.
    /// </summary>
    internal static class ShipFireSafety
    {
        internal static bool ClearAutomaticAllies(UniverseManager universe, ShipBase attacker,
            OrbitSphere.Direction muzzle, OrbitSphere.Direction aim, System.Func<SpaceObject, SpacePose> prediction = null,
            bool passesFleet = false)
        {
            if (universe == null || attacker?.IsValid != true || attacker.Faction == null
                || attacker.Combat?.avoidFriendlyFire != true
                || attacker.EffectiveFireControlMode != ShipFireControlMode.Automatic) return true;
            Vector2 ray = OrbitSphere.Offset(muzzle, aim);
            float length = ray.magnitude;
            if (length < .01f) return true;
            Vector2 direction = ray / length;
            SpaceObject own = universe.FrameForShip(attacker);
            DriveSubject root = passesFleet ? universe.Fleets.RootOf(attacker.Identity) : default;
            SpaceObject firstObject = null;
            SpaceCollision.RayContact firstContact = default;
            float firstAlong = length + 1f;
            foreach (SpaceObject candidate in universe.objects)
            {
                if (candidate == null || candidate.IsTransient
                    || candidate.IsScattered || candidate.map?.Disposed == true) continue;
                SpacePose pose = prediction?.Invoke(candidate) ?? candidate.pose;
                Vector2 offset = OrbitSphere.Offset(muzzle, pose.direction);
                float centerAlong = Vector2.Dot(offset, direction);
                SpaceCollision.TargetView view = SpaceCollision.TargetView.Of(candidate).AtPose(pose);
                if (!view.Valid) continue;
                float radius = Mathf.Max(.5f, view.OriginBoundsRadius);
                if (centerAlong + radius <= 0f || centerAlong - radius >= firstAlong
                    || (offset - direction * centerAlong).sqrMagnitude > radius * radius) continue;
                Vector2 localDirection = view.DirectionFromUniverse(muzzle, direction);
                Vector2 from = view.FromUniverse(muzzle);
                var ownDeck = candidate == own && attacker.Identity.kind == DriveSubjectKind.Foundation
                    ? attacker.StructuralState?.Foundation : null;
                var query = new SpaceCollision.RayQuery(candidate, collectCover: false,
                    passBody: candidate == own || passesFleet ? IsTransparent : null);
                if (query.NextLocal(from, localDirection, length, null, 0f, null, ownDeck,
                    _ => false, _ => false, out SpaceCollision.RayContact contact))
                {
                    float along = OrbitSphere.ArcCells(muzzle, view.ToDirection(contact.point));
                    if (along < firstAlong)
                    {
                        firstAlong = along;
                        firstObject = candidate;
                        firstContact = contact;
                    }
                }
                bool IsTransparent(IntVec3 cell, Thing building)
                {
                    if (candidate == own && building != null && building == attacker.Anchor) return true;
                    var hit = new SpaceCollision.RayContact(default, default, cell,
                        building == null ? SpaceCellKind.Substructure : SpaceCellKind.Building, building);
                    DriveSubject member = view.ContactOwner(hit);
                    return member == attacker.Identity || passesFleet && member.key > 0
                        && universe.Fleets.RootOf(member) == root;
                }
            }
            if (firstObject == null) return true;
            Faction hitFaction = HitFaction(firstObject, firstContact);
            bool protectedFaction = hitFaction != null && (hitFaction == attacker.Faction
                || hitFaction.RelationKindWith(attacker.Faction) == FactionRelationKind.Ally);
            if (!protectedFaction) return true;
            if (prediction == null && DeltaVLog.Enabled(DeltaVLogModule.Combat))
                DeltaVLog.Message(DeltaVLogModule.Combat,
                    $"fire-safety blocked attacker={attacker.Identity} object={firstObject.objectId} "
                    + $"faction={hitFaction.Name} along={firstAlong:F1}");
            return false;
        }

        internal static bool ClearOwnHull(CompSpaceWeapon weapon, Vector2 muzzle, float centerAngle)
        {
            return !ProtectsHull(weapon) || HasClearPath(weapon, muzzle, centerAngle);
        }

        internal static bool HasClearFixedPath(CompSpaceWeapon weapon,
            SpaceWeaponAccelerationSolution acceleration)
        {
            if (weapon?.HasFlightMount != true) return false;
            return !ProtectsHull(weapon) || HasClearPath(weapon,
                acceleration.muzzleMap ?? SpaceWeaponGeometry.MuzzleMapPoint(weapon),
                ShipOrientation.AngleFromRot4(weapon.parent.Rotation));
        }

        internal static bool HasClearAimPath(CompSpaceWeapon weapon, SpaceObject own, OrbitSphere.Direction point)
        {
            if (!ProtectsHull(weapon)) return true;
            if (weapon.Component<CompSpaceWeaponTraverse>() == null)
                return HasClearFixedPath(weapon, weapon.Layout.acceleration);
            float current = weapon.FacingAngle;
            Vector2 forward = SpaceTransform.Rotate(Vector2.right, current);
            Vector2 pivot = SpaceWeaponGeometry.MuzzleMapPointAtAngle(weapon, current)
                - forward * weapon.WeaponProps.turretMuzzleDistance;
            Vector2 delta = SpaceCollision.TargetView.Of(own).UniverseToBackend(point) - pivot;
            return HasClearDirectedPath(weapon, Mathf.Atan2(delta.y, delta.x));
        }

        internal static bool HasClearDirectedPath(CompSpaceWeapon weapon, float mapAngle)
        {
            if (!ProtectsHull(weapon)) return true;
            Vector2 muzzle = weapon.Layout.acceleration.muzzleMap ?? SpaceWeaponGeometry.MuzzleMapPointAtAngle(weapon, mapAngle);
            return ClearOwnHull(weapon, muzzle, mapAngle);
        }

        private static bool ProtectsHull(CompSpaceWeapon weapon) => weapon != null && !weapon.WeaponProps.topTurret
            && weapon.OwnerShip.Combat?.avoidFriendlyFire == true;

        private static bool HasClearPath(CompSpaceWeapon weapon, Vector2 muzzle, float angle)
        {
            var view = SpaceCollision.TargetView.Of(weapon.Container);
            if (!view.Valid) return false;
            Vector2 dir = SpaceTransform.Rotate(Vector2.right, angle);
            var ship = weapon.OwnerShip;
            var query = new SpaceCollision.RayQuery(view.owner, collectCover: false);
            HashSet<Thing> passed = view.HasEntity ? null : new HashSet<Thing> { weapon.parent };
            while (query.Next(muzzle, dir, weapon.EffectiveRange,
                null, 0f, passed, null, _ => false, _ => false, out var hit, skipSubstructure: true))
            {
                if (view.HasEntity || hit.building == null) return false;
                if (view.BelongsTo(ship.Identity, hit)
                    && SpaceStructureRules.BuildingHitChance(hit.building) > 0f) return false;
                passed.Add(hit.building);
            }
            return true;
        }

        private static Faction HitFaction(SpaceObject candidate, SpaceCollision.RayContact contact)
        {
            Thing thing = contact.building ?? contact.line?.parent ?? contact.guard?.building;
            ShipBase ship = thing != null ? ShipRegistry.ShipOf(thing) : ShipBase.Invalid;
            if (!ship.IsValid && candidate.map != null && contact.cell.IsValid)
            {
                int owner = SubstructureOwnership.TryGet(candidate.map)?.OwnerAt(contact.cell) ?? 0;
                if (owner > 0)
                    ship = ShipRegistry.AllShipsOnMap(candidate.map)
                        .FirstOrDefault(member => member.Identity.kind == DriveSubjectKind.Foundation
                            && member.Identity.key == owner);
            }
            return ship?.IsValid == true ? ship.Faction : thing?.Faction ?? candidate.faction;
        }
    }
}
