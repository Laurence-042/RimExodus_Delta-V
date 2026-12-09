using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    // Per-Universe cache. Positions are projected through SpaceTransform only for a query batch.
    internal sealed class CombatThreatField
    {
        internal sealed class Source
        {
            internal CompSpaceWeapon weapon;
            internal bool active, fixedGun, guided;
            internal float range, minRange, power, mount, arc, heading, rate;
            internal int cooldown, rateBucket;
            internal SpaceObjectTag roles;
        }
        internal sealed class Entry
        {
            internal ShipBase ship;
            internal SpaceObject frame;
            internal readonly List<Source> sources = new List<Source>();
            internal int revision = -1, tick = -100, configuration = -1, groups;
            internal float power, range;
        }
        private struct LocalSource
        {
            internal Source source;
            internal Vector2 position;
            internal float heading, mount;
        }
        private readonly UniverseManager universe;
        private readonly Dictionary<DriveSubject, Entry> entries = new Dictionary<DriveSubject, Entry>();
        private readonly List<DriveSubject> stale = new List<DriveSubject>();
        private readonly List<LocalSource> nearby = new List<LocalSource>();
        private CombatThreatKernel kernel;
        private int liveRevision = -1;
        internal long Queries { get; private set; }
        internal long Refreshes { get; private set; }
        internal int EntryCount => entries.Count;
        internal long TemplateBytes => kernel?.Bytes ?? 0;
        internal CombatThreatField(UniverseManager universe) { this.universe = universe; }
        internal void Forget(Map map)
        {
            stale.Clear();
            foreach (var pair in entries) if (pair.Value.ship.Map == map || !pair.Value.ship.IsValid) stale.Add(pair.Key);
            foreach (var id in stale) entries.Remove(id);
            nearby.Clear(); stale.Clear(); liveRevision = -1;
        }
        internal void Clear() { entries.Clear(); nearby.Clear(); stale.Clear(); liveRevision = -1; }
        private void Prune()
        {
            int revision = ShipRegistry.LiveShipRevision;
            if (revision == liveRevision) return;
            stale.Clear();
            foreach (var pair in entries)
                if (!pair.Value.ship.IsValid || !pair.Value.ship.HasActiveRepresentation
                    || pair.Value.ship.Map?.Disposed == true) stale.Add(pair.Key);
            foreach (var id in stale) entries.Remove(id);
            stale.Clear(); liveRevision = revision;
        }
        internal Entry Read(ShipBase ship)
        {
            Prune();
            if (!entries.TryGetValue(ship.Identity, out var entry))
                entries.Add(ship.Identity, entry = new Entry());
            SpaceObject frame = universe.FrameForShip(ship);
            int revision = ship.StructuralState?.GeometryRevision ?? 0;
            bool structural = entry.ship != ship || entry.frame != frame || entry.revision != revision;
            if (structural)
            {
                entry.ship = ship; entry.frame = frame; entry.revision = revision;
                entry.sources.Clear();
                foreach (var weapon in ship.Weapons) entry.sources.Add(new Source { weapon = weapon });
            }
            int now = Find.TickManager.TicksGame;
            int configuration = universe.Controls.ExistingFor(ship)?.FireControl.configurationVersion ?? 0;
            int groups = (ship.Combat?.weaponGroupsMain ?? 0) | ((ship.Combat?.weaponGroupsSecondary ?? 0) << 6);
            if (!structural && entry.configuration == configuration && entry.groups == groups
                && now >= entry.tick && now - entry.tick < 15) return entry;
            using var timing = universe.Performance.Measure(PerformanceStage.ThreatFieldUpdate);
            entry.tick = now; entry.configuration = configuration; entry.groups = groups;
            entry.power = entry.range = 0; Refreshes++;
            foreach (var source in entry.sources)
            {
                var weapon = source.weapon;
                source.active = ship.IsValid && ship.HasActiveRepresentation && frame != null
                    && weapon?.HasFlightMount == true && weapon.SpaceModeEnabled && weapon.Armed
                    && weapon.GroupActive && !weapon.WeaponProps.manualOnly && weapon.autoTargets != 0
                    && weapon.Operational && weapon.TryGetSkillLevel(out _);
                if (!source.active) continue;
                var magazine = weapon.SelectMagazine();
                var projectile = magazine?.SelectedProjectileDef ?? weapon.WeaponProps.projectileDef;
                var props = projectile?.GetCompProperties<CompProperties_SpaceProjectile>();
                source.active = props != null && weapon.MagazineAvailable(magazine) && weapon.QueryEnergy.Evaluate(weapon);
                if (!source.active) continue;
                source.roles = weapon.autoTargets;
                source.range = weapon.EffectiveRange; source.minRange = weapon.WeaponProps.minRange;
                source.power = SpaceWeaponBallistics.ExpectedDamage(weapon, projectile) * 60 / Mathf.Max(1, weapon.ShotInterval);
                weapon.CoverageSector(out source.mount, out float arc);
                var traverse = weapon.Component<CompSpaceWeaponTraverse>();
                source.guided = props.guided;
                if (traverse != null) arc = Mathf.Min(arc, traverse.TraverseProps.mechanicalArcDeg);
                if (props.guided) arc = Mathf.Min(arc, props.lockArcDeg);
                source.fixedGun = traverse == null && !props.guided && !weapon.WeaponProps.topTurret;
                if (source.fixedGun) arc = Mathf.Min(arc, 2 * weapon.fireDeviationDeg);
                source.arc = Mathf.Clamp(arc, 0, 360) * Mathf.Deg2Rad;
                source.heading = traverse?.CurrentAngle ?? source.mount;
                source.rate = traverse?.TraverseProps.turnRateDegPerSec * Mathf.Deg2Rad ?? (props.guided ? 4f : 0f);
                source.rateBucket = CombatThreatKernel.RateBucket(source.rate);
                source.cooldown = Mathf.Clamp(Mathf.RoundToInt(weapon.CooldownTicksLeft / 60f), 0, 3);
                entry.power += source.power;
                entry.range = Mathf.Max(entry.range, source.range);
            }
            return entry;
        }
        internal float PowerAgainst(ShipBase ship, ShipBase victim)
        {
            float power = 0;
            foreach (var source in Read(ship).sources)
                if (source.active && (source.roles & victim.AutoTargetRole) != 0) power += source.power;
            return power;
        }
        // This buffer is consumed synchronously by one planner, never retained by controllers.
        internal void Prepare(ShipBase observer, SpacePose reference, float radius)
        {
            using var timing = universe.Performance.Measure(PerformanceStage.ThreatFieldUpdate);
            kernel ??= new CombatThreatKernel(); nearby.Clear(); Prune();
            foreach (var ship in ShipRegistry.AllLiveShips)
            {
                if (!ship.IsValid || !ship.HasActiveRepresentation || ship.Identity == observer.Identity
                    || ship.Faction == null || observer.Faction == null || !ship.Faction.HostileTo(observer.Faction)
                    || universe.MapStates.IsFrozen(ship.Map)) continue;
                var entry = Read(ship);
                var pose = ShipRegistry.ShipPose(ship); pose.angle -= ship.FrameAngle;
                Vector2 position = OrbitSphere.Offset(reference.position, pose.position);
                if (position.sqrMagnitude > (radius + entry.range) * (radius + entry.range)) continue;
                float heading = SpaceTransform.RelativeAngle(pose, reference);
                foreach (var source in entry.sources)
                    if (source.active && (source.roles & observer.AutoTargetRole) != 0)
                        nearby.Add(new LocalSource { source = source, position = position,
                            heading = heading + source.heading, mount = heading + source.mount });
            }
        }
        internal float Query(Vector2 point, out Vector2 dangerDirection)
        {
            using var timing = universe.Performance.Measure(PerformanceStage.ThreatFieldQuery);
            Queries++; float total = 0, strongest = 0; dangerDirection = Vector2.zero;
            foreach (var item in nearby)
            {
                var s = item.source; Vector2 delta = point - item.position;
                float distance2 = delta.sqrMagnitude;
                if (distance2 < s.minRange * s.minRange || distance2 >= s.range * s.range) continue;
                if (s.arc < Mathf.PI * 2 - .001f && Mathf.Abs(SpaceTransform.WrapAngle(
                    Mathf.Atan2(delta.y, delta.x) - item.mount)) > s.arc * .5f) continue;
                float value;
                if (s.fixedGun)
                {
                    float radial = Mathf.Max(0, 1 - distance2 / Mathf.Max(1, s.range * s.range));
                    value = radial * radial * Mathf.Max(0, 1 - s.cooldown / 3f);
                }
                else value = kernel.Sample(delta, s.range, item.heading, s.rateBucket, s.cooldown);
                value *= s.power; total += value;
                if (value > strongest) { strongest = value; dangerDirection = -delta; }
            }
            return total;
        }
        internal bool Pinned(ShipBase enemy, ShipBase observer)
        {
            var control = universe.Controls.ExistingFor(enemy)?.FireControl;
            if (control == null) return false;
            foreach (var s in Read(enemy).sources)
            {
                if (!s.active || s.rate >= 2) continue;
                var id = control.LockFor(s.weapon.Identity);
                if (id == observer.Identity || !CombatTarget.ForShip(id).TryResolve(universe, out var other)
                    || other.Ship == null || other.Ship.Faction != observer.Faction
                    || !s.weapon.Accepts(other.Ship)) continue;
                if (OrbitSphere.ArcCells(ShipRegistry.ShipPose(enemy).position, other.Pose.position) <= s.range) return true;
            }
            return false;
        }
    }
}
