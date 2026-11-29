using System;
using System.Collections.Generic;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Immutable identity of the spaceflight subject that fired a damaging shot. Consumers read
    /// it synchronously from a Pawn/Thing damage callback and may retain <see cref="Attacker"/>
    /// for a later counterattack; current structure ownership is never re-derived from Instigator.
    /// </summary>
    public readonly struct SpaceDamageSource
    {
        public readonly DriveSubject Attacker;
        public bool IsValid => Attacker.key > 0;
        public CombatTarget CombatTarget => IsValid ? CombatTarget.ForShip(Attacker) : default;

        public SpaceDamageSource(DriveSubject attacker) => Attacker = attacker;

        internal static SpaceDamageSource From(ShipBase ship, SpaceObject container)
            => ship?.IsValid == true
                ? new SpaceDamageSource(ship.Identity.InContainer(container?.objectId ?? 0)) : default;

        /// <summary>
        /// Read the source attached to the currently executing Delta-V damage operation. The
        /// DamageInfo parameter makes the intended call site explicit; vanilla attribution still
        /// remains available through damage.Instigator.
        /// </summary>
        public static bool TryGetCurrent(DamageInfo damage, out SpaceDamageSource source)
        {
            SpaceDamageAttributionService service = Current.Game?.GetComponent<UniverseManager>()?.DamageSources;
            if (service != null) return service.TryGetCurrent(out source);
            source = default;
            return false;
        }
    }

    internal sealed class PlacedNativeDamageSourceRecord : IExposable
    {
        internal Thing projectile;
        internal int objectId, key;
        internal DriveSubjectKind kind;

        internal SpaceDamageSource Source => new SpaceDamageSource(new DriveSubject(objectId, key, kind));

        internal PlacedNativeDamageSourceRecord() { }
        internal PlacedNativeDamageSourceRecord(Thing projectile, SpaceDamageSource source)
        {
            this.projectile = projectile;
            objectId = source.Attacker.objectId;
            key = source.Attacker.key;
            kind = source.Attacker.kind;
        }

        public void ExposeData()
        {
            Scribe_References.Look(ref projectile, "projectile");
            Scribe_Values.Look(ref objectId, "objectId", 0);
            Scribe_Values.Look(ref key, "key", 0);
            Scribe_Values.Look(ref kind, "kind", DriveSubjectKind.Foundation);
        }
    }

    internal sealed class SpaceDamageAttributionService
    {
        private readonly List<PlacedNativeDamageSourceRecord> persistent;
        private readonly Dictionary<Thing, PlacedNativeDamageSourceRecord> native =
            new Dictionary<Thing, PlacedNativeDamageSourceRecord>();
        private readonly Stack<SpaceDamageSource> scopes = new Stack<SpaceDamageSource>();
        private static int trackedNativeCount;

        internal static bool HasTrackedNativeProjectiles => trackedNativeCount > 0;
        internal bool HasTrackedNative => native.Count > 0;

        internal SpaceDamageAttributionService(List<PlacedNativeDamageSourceRecord> persistent)
        {
            this.persistent = persistent;
            Resume();
        }

        internal void Resume()
        {
            native.Clear();
            persistent.RemoveAll(record => record?.projectile == null || record.projectile.Destroyed
                || !record.Source.IsValid);
            foreach (PlacedNativeDamageSourceRecord record in persistent)
                native[record.projectile] = record;
            trackedNativeCount = native.Count;
        }

        internal Scope Enter(SpaceDamageSource source)
        {
            if (!source.IsValid) return default;
            scopes.Push(source);
            return new Scope(this);
        }

        internal bool TryGetCurrent(out SpaceDamageSource source)
        {
            if (scopes.Count > 0)
            {
                source = scopes.Peek();
                return source.IsValid;
            }
            source = default;
            return false;
        }

        internal void TrackNative(Thing projectile, SpaceDamageSource source)
        {
            if (projectile == null || projectile.Destroyed || !source.IsValid) return;
            if (native.TryGetValue(projectile, out PlacedNativeDamageSourceRecord record))
            {
                persistent.Remove(record);
                native.Remove(projectile);
            }
            record = new PlacedNativeDamageSourceRecord(projectile, source);
            persistent.Add(record);
            native.Add(projectile, record);
            trackedNativeCount = native.Count;
        }

        internal Scope EnterNative(Thing projectile)
            => projectile != null && native.TryGetValue(projectile, out PlacedNativeDamageSourceRecord record)
                ? Enter(record.Source) : default;

        internal void FinishNativeTick(Thing projectile, Scope scope)
        {
            scope.Dispose();
            if (projectile == null || projectile.Destroyed || !projectile.Spawned) ForgetNative(projectile);
        }

        internal void ForgetNative(Thing projectile)
        {
            if (projectile == null || !native.Remove(projectile, out PlacedNativeDamageSourceRecord record)) return;
            persistent.Remove(record);
            trackedNativeCount = native.Count;
        }

        internal void ResetRuntime()
        {
            scopes.Clear();
            native.Clear();
            trackedNativeCount = 0;
        }

        internal readonly struct Scope : IDisposable
        {
            private readonly SpaceDamageAttributionService owner;
            internal Scope(SpaceDamageAttributionService owner) => this.owner = owner;
            public void Dispose()
            {
                if (owner?.scopes.Count > 0) owner.scopes.Pop();
            }
        }
    }
}
