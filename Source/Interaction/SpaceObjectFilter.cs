using System;
using System.Linq;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace DeltaV
{
    /// <summary>Shared object facts used by globe display and automatic target search.</summary>
    public sealed class SpaceObjectFilter : IExposable
    {
        public SpaceObjectTag requireAny;
        public SpaceObjectTag exclude = SpaceObjectTag.Projectile;
        public GlobeRelation relations = GlobeRelation.All;
        public GlobeArmament armament = GlobeArmament.All;
        public bool allowSelf;
        public List<string> types = new List<string>();

        public bool Matches(SpaceObject candidate, SpaceObject origin, Faction observer)
        {
            if (candidate == null || candidate.IsTransient || !allowSelf && candidate == origin) return false;
            SpaceObjectTag tags = candidate.Tag;
            if (requireAny != 0 && (tags & requireAny) == 0 || (tags & exclude) != 0) return false;
            if (types?.Count > 0 && !types.Contains(TypeOf(candidate))) return false;
            Faction faction = candidate.Ships.Select(ship => ship.Faction).FirstOrDefault(value => value != null)
                ?? candidate.faction;
            return MatchesFacets(RelationOf(faction, observer), ArmamentOf(candidate),
                relations, armament);
        }

        internal static bool MatchesFacets(GlobeRelation relation, GlobeArmament armed,
            GlobeRelation allowedRelations, GlobeArmament allowedArmament) =>
            (allowedRelations & relation) != 0 && (allowedArmament & armed) != 0;

        internal static GlobeRelation RelationOf(Faction faction, Faction observer)
        {
            if (faction == null) return GlobeRelation.None;
            if (observer == null) return GlobeRelation.Unknown;
            if (faction == observer) return GlobeRelation.Player;
            return faction.RelationKindWith(observer) switch
            {
                FactionRelationKind.Ally => GlobeRelation.Ally,
                FactionRelationKind.Hostile => GlobeRelation.Hostile,
                _ => GlobeRelation.Neutral
            };
        }

        internal static string TypeOf(SpaceObject candidate)
        {
            if (candidate == null) return "Other";
            if (candidate.HasTag(SpaceObjectTag.Projectile)) return "Projectile";
            if (candidate.IsScattered) return "Scattered";
            if (candidate.Ships.Any(ship => ship is ShuttleShip)) return "IntegratedShip";
            if (candidate.Ships.Any(ship => ship is FoundationShip)) return "FoundationShip";
            GlobeDisplaySummary summary = Summary(candidate);
            if (summary?.wreck == true) return "Wreck";
            if (summary?.natural == true) return "Natural";
            return candidate is PoiState ? "POI" : "Other";
        }

        internal static GlobeArmament ArmamentOf(SpaceObject candidate)
        {
            GlobeDisplaySummary summary = Summary(candidate);
            if (summary == null) return GlobeArmament.Unknown;
            if (summary.armament == GlobeArmament.Armed
                || summary.ships.Any(ship => ship.armament == GlobeArmament.Armed))
                return GlobeArmament.Armed;
            return summary.armament == GlobeArmament.Unarmed
                || summary.ships.Any(ship => ship.armament == GlobeArmament.Unarmed)
                    ? GlobeArmament.Unarmed : GlobeArmament.Unknown;
        }

        private static GlobeDisplaySummary Summary(SpaceObject candidate)
        {
            if (candidate == null) return null;
            if (candidate is ArchivedSpaceObject archived) return archived.globe;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            return candidate.map != null && !candidate.map.Disposed ? universe?.GlobeDisplay.Capture(candidate) : null;
        }

        public SpaceObjectFilter Clone() => new SpaceObjectFilter
        { requireAny = requireAny, exclude = exclude, relations = relations, armament = armament,
            allowSelf = allowSelf,
            types = new List<string>(types ?? new List<string>()) };

        public void ExposeData()
        {
            Scribe_Values.Look(ref requireAny, "requireAny");
            Scribe_Values.Look(ref exclude, "exclude", SpaceObjectTag.Projectile);
            Scribe_Values.Look(ref relations, "relations", GlobeRelation.All);
            Scribe_Values.Look(ref armament, "armament", GlobeArmament.All);
            Scribe_Values.Look(ref allowSelf, "allowSelf");
            Scribe_Collections.Look(ref types, "types", LookMode.Value);
            types ??= new List<string>();
        }
    }
}
