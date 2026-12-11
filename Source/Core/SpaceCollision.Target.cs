using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public static partial class SpaceCollision
    {
        internal struct WeaponView
        {
            private Map cachedMap;
            private int cachedRevision;
            private CompSpaceWeapon[] cached;

            internal IEnumerable<CompSpaceWeapon> Read(ShipBase ship)
            {
                if (!ship.IsValid) return Array.Empty<CompSpaceWeapon>();
                if (ship.GetType() == typeof(FoundationShip) && ship.StructuralState is { } structure)
                    return structure.InstalledWeapons;
                if (ship.GetType() == typeof(ShuttleShip)) return CompSpaceWeapon.On(((ShuttleShip)ship).Hull.parent);
                if (ship.Map == null)
                {
                    var view = TargetView.Of(Current.Game?.GetComponent<UniverseManager>()?.FrameForShip(ship));
                    return view.HasEntity && view.entity == ship.Anchor && view.entity is ThingWithComps body
                        ? CompSpaceWeapon.On(body) : ship.ReadProvidedWeapons();
                }
                int revision = ShipStructureIndex.ReadRevision(ship.Map, ShipStructureAspect.Membership
                    | ShipStructureAspect.Footprint | ShipStructureAspect.Foundation | ShipStructureAspect.Primary
                    | ShipStructureAspect.Ownership | ShipStructureAspect.Representation);
                if (cachedMap != ship.Map || cachedRevision != revision)
                {
                    cached = ship.ReadProvidedWeapons().Distinct().ToArray();
                    cachedMap = ship.Map;
                    cachedRevision = revision;
                }
                return cached;
            }
        }

        // A disposable view of the real representation, never a second structure or pose authority.
        internal readonly struct TargetView
        {
            internal readonly SpaceObject owner;
            internal readonly Map map;
            internal readonly Thing entity;
            internal readonly SpacePose pose;
            private readonly int version;
            private readonly bool entityBacked;
            private readonly bool requiresPersonnelProxy;

            private TargetView(SpaceObject owner, SpacePose pose)
            {
                this.owner = owner; this.pose = pose;
                map = owner?.map;
                Thing resolved = owner?.InterceptionThing;
                bool personnel = owner?.HasTag(SpaceObjectTag.Personnel) == true;
                requiresPersonnelProxy = map != null && personnel;
                entityBacked = resolved != null && (map == null || personnel);
                entity = entityBacked ? resolved : null;
                version = owner?.RepresentationVersion ?? 0;
            }
            private TargetView(TargetView source, SpacePose pose)
            {
                owner = source.owner; map = source.map; entity = source.entity;
                entityBacked = source.entityBacked;
                requiresPersonnelProxy = source.requiresPersonnelProxy;
                version = source.version; this.pose = pose;
            }
            internal static TargetView Of(SpaceObject owner) => new TargetView(owner, owner?.pose ?? default);
            internal TargetView AtPose(SpacePose value) => new TargetView(this, value);
            internal bool Valid => owner != null && owner.RepresentationVersion == version
                && owner.map == map && (!requiresPersonnelProxy
                    || Current.Game?.GetComponent<UniverseManager>()?.Projectiles
                        .HasPersonnelProxy(owner, entity) == true) && (entityBacked
                    ? entity != null && !entity.Destroyed && (map == null || entity.Spawned && entity.Map == map)
                    : map != null && !map.Disposed);
            internal bool HasEntity => Valid && entityBacked;

            internal DriveSubject ContactOwner(RayContact hit)
            {
                if (hit.building != null)
                {
                    ShipBase member = ShipRegistry.ShipOf(hit.building);
                    if (member.IsValid) return member.Identity;
                }
                int key = map != null && hit.cell.IsValid ? SubstructureOwnership.TryGet(map)?.OwnerAt(hit.cell) ?? 0 : 0;
                return key > 0 ? new DriveSubject(owner.objectId, key) : default;
            }
            internal bool BelongsTo(DriveSubject ship, RayContact hit) =>
                ship.key > 0 && ContactOwner(hit) == ship;
            internal Faction FactionAt(Thing thing, IntVec3 cell)
            {
                if (thing is Pawn) return thing.Faction;
                if (entityBacked) return entity?.Faction ?? owner.faction;
                if (thing != null)
                {
                    ShipBase ship = ShipRegistry.ShipOf(thing);
                    if (ship.IsValid) return ship.Faction;
                    if (thing.Faction != null) return thing.Faction;
                }
                if (map != null && cell.InBounds(map))
                {
                    int key = SubstructureOwnership.TryGet(map)?.OwnerAt(cell) ?? 0;
                    if (ShipRegistry.MainConsoleForOwner(map, key) is { } console)
                        return console.Vessel.Faction;
                }
                // Environment ownership applies only to a map without active ships.
                return owner.faction != null && !owner.Ships.Any() ? owner.faction : null;
            }
            internal bool HasRigidStructure => Valid && map != null && !entityBacked;
            internal bool CanHullContact => HasRigidStructure && !owner.projectileRoleOverride && !owner.IsScattered;
            internal Vector2 ToLocal(Vector2 backendPoint) => map != null
                ? SpaceTransform.MapToShipLocal(map, backendPoint) : backendPoint;
            internal Vector2 ToBackend(Vector2 localPoint) => map != null
                ? SpaceTransform.ShipLocalToMap(map, localPoint) : localPoint;
            internal Vector3 ToUniverse(Vector2 localPoint) => ToDirection(localPoint).Vector;
            internal OrbitSphere.Direction ToDirection(Vector2 localPoint) => SpaceTransform.ShipLocalDirection(pose, localPoint);
            internal Vector2 FromUniverse(OrbitSphere.Direction point) => SpaceTransform.UniverseToShipLocal(pose, point);
            internal Vector3 BackendToUniverse(Vector2 point) => ToUniverse(ToLocal(point));
            internal OrbitSphere.Direction BackendToDirection(Vector2 point) => ToDirection(ToLocal(point));
            internal Vector2 UniverseToBackend(Vector3 point) => ToBackend(FromUniverse(point));
            internal Vector2 UniverseToBackend(OrbitSphere.Direction point) => ToBackend(FromUniverse(point));
            internal Vector2 FromUniverse(Vector3 point) => SpaceTransform.UniverseToShipLocal(pose, point);
            internal Vector2 DirectionToUniverse(Vector2 point, Vector2 direction) =>
                SpaceTransform.ShipDirectionToUniverseTangent(pose, point, direction);
            internal Vector2 DirectionFromUniverse(Vector3 point, Vector2 direction) =>
                SpaceTransform.UniverseTangentToShipDirection(pose, point, direction);
            internal Vector2 DirectionFromUniverse(OrbitSphere.Direction point, Vector2 direction) =>
                SpaceTransform.UniverseTangentToShipDirection(pose, point, direction);
            internal float BoundsRadius => !Valid ? 0f : entityBacked
                ? entity.def.Size.ToVector2().magnitude * .5f : SurfaceFor(owner).boundsRadius;
            internal float OriginBoundsRadius
            {
                get
                {
                    if (!Valid) return 0f;
                    if (entityBacked) return BoundsRadius;
                    Surface surface = SurfaceFor(owner);
                    return surface.boundsRadius + ToLocal(surface.boundsCenter).magnitude;
                }
            }

            internal bool TryRay(RayQuery query, Vector2 from, Vector2 direction, float length,
                ThingDef projectile, float radius, HashSet<Thing> passed, HashSet<IntVec3> passedCells,
                Predicate<CompSpaceShield> includeLine, Predicate<ShieldArc> includeGuard,
                out RayContact contact, bool skipSubstructure, HashSet<Thing> coverBuildings,
                HashSet<IntVec3> coverCells, bool skipHull)
            {
                contact = default;
                if (!Valid || length <= 0f || direction.sqrMagnitude < 1e-8f) return false;
                bool found = !entityBacked
                    ? query.NextMap(ToBackend(from), direction.normalized, length, projectile, radius,
                        passed, passedCells, includeLine, includeGuard, out contact,
                        skipSubstructure, coverBuildings, coverCells, skipHull)
                    : !skipHull && coverBuildings?.Contains(entity) != true && passed?.Contains(entity) != true
                        && TryEntityFootprint(entity, from, direction.normalized, length, radius, out contact);
                if (!found) return false;
                contact = LocalContact(contact);
                if (entityBacked && query.PassBody?.Invoke(contact.cell, contact.building) == true) return false;
                return true;
            }

            internal bool TrySweep(SweptBody body, bool sourceStructure, PassedContacts passed, out SweepContact hit)
            {
                hit = default;
                if (!Valid) return false;
                bool found = !entityBacked
                    ? TrySweepContact(body, owner, map, sourceStructure, passed, out hit)
                    : TrySweepEntity(body, this, passed?.buildings, out hit);
                if (!found) return false;
                // Geometry backends retain their native input; all shared contacts use rigid local coordinates.
                RayContact ray = hit.ray;
                if (hit.target.owner == null) hit.target = this;
                hit.ray = LocalContact(ray);
                if (!entityBacked)
                {
                    hit.lineStart = ToLocal(hit.lineStart); hit.lineEnd = ToLocal(hit.lineEnd);
                }
                return true;
            }

            private RayContact LocalContact(RayContact contact)
            {
                // Entity geometry already uses rigid-local coordinates; only map geometry
                // needs conversion. Mapped personnel also need their real cell for Impact/explosions.
                return new RayContact(entityBacked ? contact.point : ToLocal(contact.point), contact.normal,
                    entityBacked && map != null ? entity.Position : contact.cell,
                    contact.kind, contact.building, contact.line, contact.guard);
            }

            internal bool TryStructure(IntVec3 cell, out SpaceCellKind kind, out Thing thing)
            {
                kind = SpaceCellKind.Empty; thing = null;
                if (!Valid) return false;
                if (entityBacked) { kind = SpaceCellKind.Building; thing = entity; return true; }
                if (!cell.InBounds(map)) return false;
                kind = SpaceStructureRules.ClassifyCell(map, cell, out thing);
                return kind != SpaceCellKind.Empty;
            }

            internal bool TryTimedTerrain(OrbitSphere.Direction universePoint, Vector2 universeDirection,
                out RayContact contact, out Vector2 localDirection)
            {
                contact = default;
                localDirection = default;
                if (!HasRigidStructure) return false;
                Vector2 local = FromUniverse(universePoint);
                if (!float.IsFinite(local.x) || !float.IsFinite(local.y)) return false;
                Vector2 backend = ToBackend(local);
                IntVec3 cell = new IntVec3(Mathf.FloorToInt(backend.x), 0,
                    Mathf.FloorToInt(backend.y));
                if (!cell.InBounds(map)
                    || !SubstructureOwnership.IsSupportTerrain(map.terrainGrid.TerrainAt(cell))) return false;

                Thing occupant = null;
                List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is not Pawn pawn || pawn.Destroyed || !pawn.Spawned || pawn.Dead) continue;
                    if (occupant == null || pawn.thingIDNumber < occupant.thingIDNumber) occupant = pawn;
                }
                localDirection = DirectionFromUniverse(universePoint.Vector, universeDirection);
                if (localDirection.sqrMagnitude < 1e-8f) localDirection = Vector2.up;
                localDirection.Normalize();
                contact = new RayContact(local, -localDirection, cell,
                    occupant != null ? SpaceCellKind.Building : SpaceCellKind.Substructure, occupant);
                return true;
            }

            internal float ApplyDamage(IntVec3 cell, Thing thing, ImpactOutcomePart part, float amount,
                float penetration, DamageDef damage, Thing instigator, ThingDef projectile, Vector2 local)
            {
                if (!Valid) return 0f;
                if (!entityBacked) return SpaceImpactEffects.ApplyStructureDamage(this, cell, thing, part,
                    amount, penetration, damage, instigator, projectile);
                bool explosive = !part.penetrates && part.explosionRadius > 0f;
                var info = new DamageInfo(damage, explosive ? Mathf.Max(1, Mathf.RoundToInt(amount)) : amount,
                    penetration, -1f, instigator, null, projectile);
                if (explosive)
                {
                    UniverseManager universe = Current.Game.GetComponent<UniverseManager>();
                    SpaceDamageSource.TryGetCurrent(info, out SpaceDamageSource source);
                    universe.Projectiles.QueueMissileDamage(owner, info, local, source);
                    return 0f;
                }
                float consumed = ApplyResolvedDamage(entity, info);
                return part.penetrates && entity.Destroyed && amount > 0f
                    ? Mathf.Clamp01((amount - Mathf.Max(0f, consumed)) / amount) : 0f;
            }

            // Execution only: damage already resolved or dequeued must never be scheduled again.
            internal float ApplyResolvedDamage(Thing thing, DamageInfo info)
            {
                if (!Valid) return 0f;
                Thing receiver = thing ?? entity;
                if (receiver == null || receiver.Destroyed
                    || (map != null ? receiver.Map != map : receiver != entity)) return 0f;
                return receiver.TakeDamage(info).totalDamageDealt;
            }
        }
    }
}
