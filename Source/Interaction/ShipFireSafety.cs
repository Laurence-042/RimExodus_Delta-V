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
            Vector3 muzzle, Vector3 aim)
        {
            if (universe == null || attacker?.IsValid != true || attacker.Faction == null
                || attacker.Combat?.avoidFriendlyFire != true
                || attacker.EffectiveFireControlMode != ShipFireControlMode.Automatic) return true;
            Vector2 ray = OrbitSphere.Offset(muzzle, aim);
            float length = ray.magnitude;
            if (length < .01f) return true;
            Vector2 direction = ray / length;
            SpaceObject own = universe.FrameOf(attacker.Map);
            SpaceObject firstObject = null;
            SpaceCollision.RayContact firstContact = default;
            float firstAlong = length + 1f;
            foreach (SpaceObject candidate in universe.objects)
            {
                if (candidate == null || candidate.IsTransient
                    || candidate.IsScattered || candidate.map?.Disposed == true) continue;
                Vector2 offset = OrbitSphere.Offset(muzzle, candidate.pose.position);
                float centerAlong = Vector2.Dot(offset, direction);
                SpaceCollision.TargetView view = SpaceCollision.TargetView.Of(candidate);
                if (!view.Valid) continue;
                float radius = Mathf.Max(.5f, view.OriginBoundsRadius);
                if (centerAlong + radius <= 0f || centerAlong - radius >= firstAlong
                    || (offset - direction * centerAlong).sqrMagnitude > radius * radius) continue;
                Vector2 localDirection = view.DirectionFromUniverse(muzzle, direction);
                Vector2 from = view.FromUniverse(muzzle);
                var query = new SpaceCollision.RayQuery(candidate, collectCover: false);
                var ownDeck = candidate == own && attacker.Identity.kind == DriveSubjectKind.Foundation
                    ? attacker.StructuralState?.Foundation : null;
                HashSet<Thing> passed = null;
                while (query.NextLocal(from, localDirection, length, null, 0f, passed, ownDeck,
                    _ => false, _ => false, out SpaceCollision.RayContact contact))
                {
                    // A second ship can occupy even the same deck cell. Exclude only the
                    // contacted building, then let the collision query resolve that cell again.
                    if (candidate == own && contact.building is Thing building
                        && (building == attacker.Anchor || ShipRegistry.ShipOf(building).Identity == attacker.Identity))
                    {
                        (passed ??= new HashSet<Thing>()).Add(building);
                        continue;
                    }
                    float along = OrbitSphere.ArcCells(muzzle, view.ToUniverse(contact.point));
                    if (along < firstAlong)
                    {
                        firstAlong = along;
                        firstObject = candidate;
                        firstContact = contact;
                    }
                    break;
                }
            }
            if (firstObject == null) return true;
            Faction hitFaction = HitFaction(firstObject, firstContact);
            bool protectedFaction = hitFaction != null && (hitFaction == attacker.Faction
                || hitFaction.RelationKindWith(attacker.Faction) == FactionRelationKind.Ally);
            if (!protectedFaction) return true;
            if (DeltaVLog.Enabled(DeltaVLogModule.Combat))
                DeltaVLog.Message(DeltaVLogModule.Combat,
                    $"fire-safety blocked attacker={attacker.Identity} object={firstObject.objectId} "
                    + $"faction={hitFaction.Name} along={firstAlong:F1}");
            return false;
        }

        internal static bool ClearOwnHull(CompSpaceWeapon weapon, Vector2 muzzle, float centerAngle)
        {
            if (!ProtectsHull(weapon)) return true;
            for (int i = 0; i < weapon.WeaponProps.projectilesPerShot; i++)
                if (!HasClearPath(weapon, muzzle,
                    centerAngle + SpaceWeaponShot.FanOffset(weapon.WeaponProps, i))) return false;
            return true;
        }

        internal static bool HasClearFixedPath(CompSpaceWeapon weapon,
            SpaceWeaponAccelerationSolution acceleration)
        {
            if (weapon?.parent?.Spawned != true) return false;
            return !ProtectsHull(weapon) || HasClearPath(weapon,
                acceleration.muzzleMap ?? SpaceWeaponGeometry.MuzzleMapPoint(weapon),
                ShipOrientation.AngleFromRot4(weapon.parent.Rotation));
        }

        internal static bool HasClearAimPath(CompSpaceWeapon weapon, SpaceObject own, Vector3 point)
        {
            if (!ProtectsHull(weapon)) return true;
            if (!weapon.WeaponProps.casemate)
                return HasClearFixedPath(weapon, weapon.Layout.acceleration);
            Vector2 delta = SpaceTransform.UniverseToMapPoint(own, weapon.parent.Map, point)
                - SpaceWeaponGeometry.FootprintCenter(weapon.parent)
                - SpaceWeaponGeometry.CasematePivotOffset(weapon.parent);
            return HasClearCasemateAim(weapon, Mathf.Atan2(delta.y, delta.x));
        }

        internal static bool HasClearCasemateAim(CompSpaceWeapon weapon, float mapAngle)
        {
            if (!ProtectsHull(weapon)) return true;
            Vector2 muzzle = SpaceWeaponGeometry.MuzzleMapPointAtAngle(weapon, mapAngle);
            return ClearOwnHull(weapon, muzzle, mapAngle);
        }

        private static bool ProtectsHull(CompSpaceWeapon weapon) => weapon?.OwnerShip is ShipBase ship
            && ship.IsValid && ship.Combat?.avoidFriendlyFire == true
            && (weapon.WeaponProps.casemate || weapon.WeaponProps.requireHullClearance);

        private static bool HasClearPath(CompSpaceWeapon weapon, Vector2 muzzleMap, float launchMapAngle)
        {
            if (weapon.WeaponProps.topTurret) return true;
            Map map = weapon.parent.Map;
            ShipBase ship = weapon.OwnerShip;
            if (map == null || !ship.IsValid) return false;
            var mapStructure = ShipStructureIndex.Read(map);
            var hull = weapon.WeaponProps.casemate ? null : ship.StructuralState;
            var ownership = hull == null ? SubstructureOwnership.TryGet(map) : null;
            Vector2 dir = SpaceTransform.Rotate(Vector2.right, launchMapAngle);
            IntVec3 previous = IntVec3.Invalid;
            float max = hull == null ? weapon.EffectiveRange
                : Mathf.Sqrt(map.Size.x * map.Size.x + map.Size.z * map.Size.z) + 2f;
            float start = hull == null ? -weapon.WeaponProps.turretMuzzleDistance : 0.25f;
            for (float distance = start; distance <= max; distance += 0.25f)
            {
                Vector2 point = muzzleMap + dir * distance;
                IntVec3 cell = new IntVec3(Mathf.FloorToInt(point.x), 0, Mathf.FloorToInt(point.y));
                if (!cell.InBounds(map)) return true;
                if (cell == previous) continue;
                previous = cell;
                if (weapon.parent.OccupiedRect().Contains(cell)) continue;
                if (hull != null ? !hull.Contains(cell) : ownership?.OwnerAt(cell) != ship.Identity.key) continue;
                SpaceCellKind kind = SpaceStructureRules.ClassifyCell(map, cell,
                    out Thing building, null, mapStructure);
                if ((kind == SpaceCellKind.Building || kind == SpaceCellKind.NaturalRock)
                    && SpaceStructureRules.BuildingHitChance(building) > 0f) return false;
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
            return ship.IsValid ? ship.Faction : thing?.Faction ?? candidate.faction;
        }
    }
}
