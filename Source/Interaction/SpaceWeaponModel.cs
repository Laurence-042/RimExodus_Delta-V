using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    // Structure-derived connections only. Power, ammo and stored energy are never cached here.
    internal sealed class SpaceWeaponLayout
    {
        internal readonly CompSpaceWeapon weapon;
        internal readonly Map map;
        private readonly bool cacheable;
        internal readonly int ownerId;
        private readonly IDisposable structureChanges;
        private bool dirty;
        internal readonly IntVec3 position;
        internal readonly Rot4 rotation;
        internal readonly List<ThingWithComps> attachments;
        internal readonly List<CompSpaceWeaponMagazine> magazines = new List<CompSpaceWeaponMagazine>();
        internal readonly SpaceWeaponAccelerationSolution acceleration;
        internal readonly Dictionary<CompSpaceRailgun, List<ThingWithComps>> segmentAttachments =
            new Dictionary<CompSpaceRailgun, List<ThingWithComps>>();

        internal SpaceWeaponLayout(CompSpaceWeapon weapon)
        {
            this.weapon = weapon;
            // Unregistered generation/ground maps do not receive the universe structure events yet.
            cacheable = weapon.Container != null;
            ownerId = SpaceWeaponGeometry.OwnerIdOf(weapon.parent);
            map = weapon.parent.Map;
            position = weapon.parent.Position; rotation = weapon.parent.Rotation;
            var dependencies = new HashSet<IntVec3>(weapon.parent.OccupiedRect());
            attachments = new List<ThingWithComps>(weapon.DiscoverAttachedThings(dependencies));
            var own = weapon.Component<CompSpaceWeaponMagazine>();
            if (own != null) magazines.Add(own);
            foreach (var thing in attachments)
            {
                var magazine = thing.TryGetComp<CompSpaceWeaponMagazine>();
                if (magazine != null) magazines.Add(magazine);
            }
            acceleration = CompSpaceRailgun.TraceConnections(weapon, dependencies);
            foreach (var segment in acceleration.segments)
                segmentAttachments.Add(segment, new List<ThingWithComps>(segment.DiscoverAttachments(dependencies)));
            if (cacheable && map != null)
            {
                const ShipStructureAspect aspects =
                    ShipStructureAspect.Foundation | ShipStructureAspect.Ownership | ShipStructureAspect.Membership
                    | ShipStructureAspect.Footprint | ShipStructureAspect.Faction | ShipStructureAspect.Representation
                    | ShipStructureAspect.Loadout;
                void Invalidate(ShipStructureBatch _)
                {
                    if (dirty) return;
                    dirty = true;
                    own?.QueueReload();
                }

                structureChanges = weapon.OwnerShip.StructuralState is { } ship
                    ? ship.Watch(aspects, Invalidate, dependencies.Contains)
                    : weapon.Universe?.ShipStructure.WatchMap(map, aspects, Invalidate, dependencies.Contains);
            }
        }

        internal bool Matches(CompSpaceWeapon weapon) => cacheable && !dirty && map == weapon.parent.Map
            && position == weapon.parent.Position && rotation == weapon.parent.Rotation;

        internal void Bind()
        {
            foreach (var segment in acceleration.segments) segment.Binding = this;
            if (cacheable)
                foreach (ThingWithComps attachment in attachments)
                    attachment.TryGetComp<CompMissileMagazineFacility>()?.AddConnection(this);
        }

        internal void Release()
        {
            structureChanges?.Dispose();
            foreach (ThingWithComps attachment in attachments)
                attachment.TryGetComp<CompMissileMagazineFacility>()?.RemoveConnection(this);
            foreach (var segment in acceleration.segments)
            {
                // Shared parts have already joined the replacement layout; do not drop their load.
                if (segment.Binding != this) continue;
                segment.Binding = null;
                if (!segment.parent.Spawned) continue;
                weapon.Universe?.Weapons.ApplyPowerRequest(segment.parent.TryGetComp<CompPowerTrader>(), null);
                segment.parent.TryGetComp<CompRailgunAcceleratorAppearance>()?.SetStatus(false, false);
            }
        }
    }

    // A query has its own ledger; no deduction occurs until Commit. A shot owns a separate
    // ledger so a synchronous status refresh cannot overwrite the in-flight transaction.
    internal sealed class SpaceWeaponEnergy
    {
        private readonly Dictionary<PowerNet, float> available = new Dictionary<PowerNet, float>();
        private readonly Dictionary<PowerNet, float> reserved = new Dictionary<PowerNet, float>();
        private readonly Dictionary<PowerNet, float> localReserved = new Dictionary<PowerNet, float>();
        private readonly Dictionary<CompSpaceWeaponAttachment, float> capacitors =
            new Dictionary<CompSpaceWeaponAttachment, float>();
        internal readonly List<CompSpaceRailgun> active = new List<CompSpaceRailgun>();
        internal float kineticEnergyBonus;
        internal bool ready;

        internal void Clear()
        { available.Clear(); reserved.Clear(); localReserved.Clear(); capacitors.Clear(); active.Clear(); kineticEnergyBonus = 0f; ready = false; }

        internal bool Evaluate(CompSpaceWeapon weapon, bool includeSegments = true)
        {
            var perf = weapon.Universe?.Performance;
            long start = perf?.Start() ?? 0L;
            try
            {
                Clear();
                SpaceWeaponLayout layout = weapon.Layout;
                if (!ReserveAttachments(layout.attachments, weapon.ShotEnergy)
                    && !ReserveGrid(weapon.parent, weapon.ShotEnergy)) return false;
                ready = true;
                if (includeSegments)
                    foreach (var segment in layout.acceleration.segments)
                    {
                        if (segment.parent.TryGetComp<CompPowerTrader>() is { PowerOn: false }) continue;
                        var attachments = layout.segmentAttachments[segment];
                        float cost = segment.ShotEnergy(attachments);
                        if (!ReserveAttachments(attachments, cost)
                            && !ReserveGrid(segment.parent, cost)) continue;
                        active.Add(segment); kineticEnergyBonus += segment.RailProps.kineticEnergyBonus;
                    }
                return true;
            }
            finally { perf?.Record(PerformanceStage.WeaponEnergy, start); }
        }

        private bool ReserveAttachments(List<ThingWithComps> attachments, float cost)
        {
            if (cost <= 0f) return false;
            CompSpaceWeaponAttachment best = null;
            float bestAvailable = 0f;
            foreach (var thing in attachments)
            {
                var capacitor = thing.TryGetComp<CompSpaceWeaponAttachment>();
                if (capacitor == null || !capacitor.CanSupplyShotEnergy(cost)) continue;
                capacitors.TryGetValue(capacitor, out float held);
                float remaining = capacitor.AvailableShotEnergy - held;
                PowerNet net = capacitor.ShotEnergyBattery?.PowerNet;
                if (net != null) remaining = Mathf.Min(remaining, RemainingGridEnergy(net));
                if (remaining + .0001f < cost) continue;
                if (best == null || remaining > bestAvailable
                    || remaining == bestAvailable && thing.thingIDNumber < best.parent.thingIDNumber)
                { best = capacitor; bestAvailable = remaining; }
            }
            if (best == null) return false;
            capacitors.TryGetValue(best, out float prior);
            capacitors[best] = prior + cost;
            PowerNet sharedNet = best.ShotEnergyBattery?.PowerNet;
            if (sharedNet != null)
            {
                localReserved.TryGetValue(sharedNet, out float local);
                localReserved[sharedNet] = local + cost;
            }
            return true;
        }

        private float RemainingGridEnergy(PowerNet net)
        {
            if (!available.TryGetValue(net, out float stored))
            { stored = net.CurrentStoredEnergy(); available.Add(net, stored); }
            reserved.TryGetValue(net, out float grid);
            localReserved.TryGetValue(net, out float local);
            return stored - grid - local;
        }

        private bool ReserveGrid(ThingWithComps source, float cost)
        {
            if (cost <= 0f) return true;
            PowerNet net = source.TryGetComp<CompPowerTrader>()?.PowerNet;
            if (net == null) return false;
            reserved.TryGetValue(net, out float held);
            if (RemainingGridEnergy(net) + .0001f < cost) return false;
            reserved[net] = held + cost;
            return true;
        }

        internal void Commit()
        {
            // Pay earmarked local pulses first, so the grid cannot drain their batteries twice.
            foreach (var pair in capacitors) pair.Key.ConsumeShotEnergy(pair.Value);
            foreach (var pair in reserved)
            {
                float remaining = pair.Value;
                foreach (CompPowerBattery battery in pair.Key.batteryComps)
                {
                    if (battery.StunnedByEMP || remaining <= 0f) continue;
                    float drawn = Mathf.Min(remaining, battery.StoredEnergy);
                    if (drawn <= 0f) continue;
                    battery.DrawPower(drawn); remaining -= drawn;
                }
            }
        }
    }

    internal readonly struct SpaceWeaponParameters
    {
        internal readonly CompSpaceWeaponMagazine magazine;
        internal readonly WeaponAimInfo aim;
        internal readonly SpaceWeaponEnergy energy;
        internal readonly float mass;
        internal readonly float penetrationScale;
        internal readonly int heads, charge, power, cycleTicks;
        internal readonly float shotHeat;
        internal SpaceWeaponParameters(CompSpaceWeaponMagazine magazine, WeaponAimInfo aim, SpaceWeaponEnergy energy, float mass = 1f, int heads = 0, int charge = 0, int power = 1, float shotHeat = 0f, int cycleTicks = 0, float penetrationScale = 1f)
        { this.magazine = magazine; this.aim = aim; this.energy = energy; this.mass = mass; this.heads = heads; this.charge = charge; this.power = power; this.shotHeat = shotHeat; this.cycleTicks = cycleTicks; this.penetrationScale = penetrationScale; }
    }

    internal static class SpaceWeaponBallistics
    {
        internal static float ExpectedDamage(CompSpaceWeapon weapon, ThingDef projectile, ThingDef target = null)
        {
            var part = SpaceImpactEffects.Resolve(projectile, target ?? ThingDefOf.Wall)?.defenderEffect;
            if (part == null) return 0f;
            float speed = ProjectedSpeed(weapon, SpaceWeaponService.ProjectileSpeedOf(projectile));
            return ExpectedDamage(weapon, part, ProjectileMass(weapon, weapon.SelectMagazine()), speed, weapon.Tuning?.power ?? 1);
        }

        internal static float ExpectedDamage(CompSpaceWeapon weapon, SpaceWeaponParameters shot) =>
            ExpectedDamage(weapon, SpaceImpactEffects.Resolve(shot.aim.Projectile, ThingDefOf.Wall)?.defenderEffect,
                shot.mass, shot.aim.Speed, shot.power);

        internal static float GroundDirectDamage(CompSpaceWeapon weapon, ImpactOutcomePart part,
            CompSpaceWeaponMagazine magazine, float speed)
        {
            float mass = ProjectileMass(weapon, magazine);
            int power = weapon.Tuning?.power ?? 1;
            if (part?.penetrationEnergyScale > 0f)
                return part.damage * SpaceKinetics.ImpactFactor(mass, speed) * weapon.WeaponProps.impactScale * power;
            return ExpectedDamage(weapon, part, mass, speed, power);
        }

        private static float ExpectedDamage(CompSpaceWeapon weapon, ImpactOutcomePart part, float mass, float speed, int power)
        {
            if (part == null) return 0f;
            int count = weapon.WeaponProps.projectilesPerShot;
            return count * SpaceImpactEffects.ComputeDamage(part, speed, 0f, 1f, mass / count)
                * weapon.WeaponProps.impactScale * power;
        }

        internal static bool HasBaseShotEnergy(CompSpaceWeapon weapon)
            => weapon?.HasFlightMount == true && weapon.QueryEnergy.Evaluate(weapon, false);

        internal static bool TryPlanEnergy(CompSpaceWeapon weapon,
            out List<CompSpaceRailgun> active)
        {
            active = null;
            if (weapon?.HasFlightMount != true) return false;
            bool ready = weapon.QueryEnergy.Evaluate(weapon);
            active = weapon.QueryEnergy.active;
            return ready;
        }

        internal static float ProjectileMass(CompSpaceWeapon weapon, CompSpaceWeaponMagazine magazine)
        {
            var source = magazine ?? weapon.Component<CompSpaceWeaponMagazine>();
            return source?.Supply(GunSupplyKind.Heads) != null ? source.RequiredHeads(weapon) * source.UnitMass(weapon)
                : weapon.WeaponProps.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>()?.mass ?? 1f;
        }
        // An adapted source launches its own round: lead with that round's real speed, not the proxy's.
        internal static float BaseSpeed(CompSpaceWeapon weapon, CompSpaceWeaponMagazine magazine, float fallback) =>
            weapon.NativeProjectileSpeed ?? (weapon.Tuning?.Settings.chemical == true
                ? SpaceKinetics.LaunchSpeed(weapon.Tuning.charge, ProjectileMass(weapon, magazine))
                : weapon.WeaponProps.launchKineticEnergy > 0f
                    ? SpaceKinetics.Speed(ProjectileMass(weapon, magazine), weapon.WeaponProps.launchKineticEnergy)
                    : fallback);
        internal static float AcceleratedSpeed(float baseSpeed, float mass, float energy)
            => energy > 0f ? SpaceKinetics.Speed(mass, SpaceKinetics.Energy(mass, baseSpeed) + energy) : baseSpeed;
        internal static float ProjectedSpeed(CompSpaceWeapon weapon, float baseSpeed)
        {
            var magazine = weapon.SelectMagazine();
            baseSpeed = BaseSpeed(weapon, magazine, baseSpeed);
            return weapon.QueryEnergy.Evaluate(weapon) ? AcceleratedSpeed(baseSpeed,
                ProjectileMass(weapon, magazine), weapon.QueryEnergy.kineticEnergyBonus) : baseSpeed;
        }


        internal static SpaceWeaponParameters Read(CompSpaceWeapon weapon, SpaceObject container,
            SpaceWeaponEnergy energy, bool forShot)
        {
            var perf = weapon.Universe?.Performance;
            long start = perf?.Start() ?? 0L;
            try
            {
                CompSpaceWeaponMagazine magazine = weapon.SelectMagazine();
                ThingDef projectile = magazine?.ResolveProjectile(weapon) ?? weapon.WeaponProps.projectileDef;
                var layout = weapon.Layout;
                bool accelerated = layout.acceleration.segments.Count > 0;
                if (forShot || accelerated) energy.Evaluate(weapon);
                else energy.Clear();
                Vector2 muzzle = SpaceWeaponGeometry.MuzzleMapPoint(weapon);
                float mass = ProjectileMass(weapon, magazine);
                float speed = AcceleratedSpeed(BaseSpeed(weapon, magazine, SpaceWeaponService.ProjectileSpeedOf(projectile)),
                    mass, energy.kineticEnergyBonus);
                return new SpaceWeaponParameters(magazine,
                    new WeaponAimInfo(SpaceCollision.TargetView.Of(container).BackendToDirection(muzzle),
                        muzzle, projectile, speed, weapon.WeaponProps.minRange, weapon.EffectiveRange), energy, mass,
                    magazine?.RequiredHeads(weapon) ?? 0, weapon.RequiredPropellant, weapon.Tuning?.power ?? 1, weapon.Tuning?.ShotHeat ?? 0f,
                    weapon.Tuning?.CycleTicks ?? weapon.ShotInterval, magazine?.PenetrationScale(weapon) ?? 1f);
            }
            finally { perf?.Record(PerformanceStage.WeaponParameters, start); }
        }

        internal static SpaceWeaponParameters AtCurrentMuzzle(CompSpaceWeapon weapon, SpaceObject container,
            SpaceWeaponParameters parameters)
        {
            if (weapon.Component<CompSpaceWeaponTraverse>() == null
                || weapon.WeaponProps.turretMuzzleDistance <= 0f
                || weapon.Layout.acceleration.muzzleMap.HasValue) return parameters;
            Vector2 muzzle = SpaceWeaponGeometry.MuzzleMapPoint(weapon);
            WeaponAimInfo info = parameters.aim;
            return new SpaceWeaponParameters(parameters.magazine,
                new WeaponAimInfo(SpaceCollision.TargetView.Of(container).BackendToDirection(muzzle),
                    muzzle, info.Projectile, info.Speed, info.MinRange, info.Range), parameters.energy, parameters.mass, parameters.heads, parameters.charge, parameters.power, parameters.shotHeat, parameters.cycleTicks, parameters.penetrationScale);
        }

        internal static FixedWeaponAim? SolveFixedAim(ShipBase ship, SpaceObject own, SpacePose self,
            CompSpaceWeapon weapon, CombatTarget target, SpacePose targetPose, int tick)
        {
            var info = Read(weapon, own, weapon.QueryEnergy, true).aim;
            if (info.Projectile == null || info.Guided || !TryAim(info, own.pose, targetPose, out var point)) return null;

            // Rotate the offset muzzle around the hull center until its bore passes through the same intercept.
            Vector2 toPoint = SpaceCollision.TargetView.Of(own).UniverseToBackend(point) - ship.HullCenter;
            float axis = ShipOrientation.AngleFromRot4(weapon.parent.Rotation);
            Vector2 muzzle = SpaceTransform.RotateInverse(info.MuzzleMap - ship.HullCenter, axis);
            float forwardSquared = toPoint.sqrMagnitude - muzzle.y * muzzle.y;
            if (forwardSquared <= 0f || Mathf.Sqrt(forwardSquared) <= muzzle.x) return null;
            float yaw = self.angle + Mathf.Atan2(toPoint.y, toPoint.x) - axis
                - Mathf.Atan2(muzzle.y, Mathf.Sqrt(forwardSquared));
            return new FixedWeaponAim(weapon, target, point, SpaceTransform.WrapAngle(yaw), tick, info);
        }

        internal static bool TryAim(WeaponAimInfo info, SpacePose source, SpacePose target, out OrbitSphere.Direction point)
        {
            point = target.direction;
            if (info.Laser || info.Guided) return true;
            if (!TrySolveIntercept(info.MuzzleDirection, source, target, info.Speed, out var lead))
                return false;
            float distance = OrbitSphere.ArcCells(info.MuzzleDirection, lead);
            if (distance < info.MinRange || distance > info.Range) return false;
            point = lead;
            return true;
        }

        internal static bool TrySolveIntercept(OrbitSphere.Direction muzzle, SpacePose sourcePose,
            SpacePose targetPose, float projectileSpeed, out OrbitSphere.Direction interceptUniverse)
        {
            interceptUniverse = default;
            if (projectileSpeed <= 0f) return false;
            Vector2 p = OrbitSphere.Offset(muzzle, targetPose.direction);
            Vector2 relativeVelocity = SpaceTransform.TransportVelocity(targetPose, muzzle)
                - SpaceTransform.VelocityAtUniversePoint(sourcePose, muzzle);
            if (!SpaceTransform.TrySolveInterceptPlanar(p, relativeVelocity, projectileSpeed, out float time)) return false;
            interceptUniverse = OrbitSphere.Move(muzzle, p + relativeVelocity * time);
            return true;
        }
    }
}
