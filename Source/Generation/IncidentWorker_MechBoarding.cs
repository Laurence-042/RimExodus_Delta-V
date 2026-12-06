using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class MechBoardingRaidSettings : DefModExtension
    {
        public List<PawnKindDef> raiders;
        public int maxMembers = 4;
    }

    public sealed class IncidentWorker_MechBoarding : IncidentWorker
    {
        private MechBoardingRaidSettings Settings => def.GetModExtension<MechBoardingRaidSettings>();
        internal static MapSpaceObject EligibleFrame(UniverseManager universe, Map map) =>
            map != null && !map.Disposed && universe?.FrameOf(map) is MapSpaceObject host
            && host.map == map && !universe.MapStates.IsFrozen(map)
            && host.Ships.Any(ship => ship is FoundationShip && ship.Faction == Faction.OfPlayer) ? host : null;

        private List<PawnKindDef> Composition(float points, MapSpaceObject host)
        {
            var settings = Settings;
            var group = new List<PawnKindDef>();
            if (settings?.raiders == null || host == null) return group;
            int slots = Mathf.Clamp(DeltaVMod.CurrentSettings.loadedMapLimit, 1, DeltaVSettings.MaxLoadedMapLimit)
                - Find.Maps.Count - (host.RoofMap == null ? 1 : 0);
            var types = settings.raiders.Where(kind => kind?.combatPower > 0f
                && kind.race.GetModExtension<DefModExtension_PawnSpaceflight>()?.canDrill == true)
                .OrderBy(kind => kind.combatPower).ToList();
            if (types.Count == 0) return group;
            for (int i = 0; i < Mathf.Min(slots, settings.maxMembers); i++)
            {
                var kind = types[i % types.Count];
                if (kind.combatPower > points) kind = types[0];
                if (kind.combatPower > points) break;
                group.Add(kind);
                points -= kind.combatPower;
            }
            return group;
        }

        private static IEnumerable<ShipBase> Targets(MapSpaceObject host) => host.Ships.Where(s =>
            s is FoundationShip && s.Faction == Faction.OfPlayer && s.HullCells.Any(c => PersonnelAccess.Drillable(host.map, c)));

        protected override bool CanFireNowSub(IncidentParms parms)
        {
            var host = EligibleFrame(Current.Game.GetComponent<UniverseManager>(), parms.target as Map);
            return host != null && Faction.OfMechanoids?.HostileTo(Faction.OfPlayer) == true
                && Composition(parms.points, host).Count >= 2 && Targets(host).Any();
        }

        protected override bool TryExecuteWorker(IncidentParms parms)
        {
            var universe = Current.Game.GetComponent<UniverseManager>();
            var host = EligibleFrame(universe, parms.target as Map);
            var types = Composition(parms.points, host);
            if (types.Count < 2 || Faction.OfMechanoids?.HostileTo(Faction.OfPlayer) != true
                || !Targets(host).TryRandomElement(out var target)) return false;
            var group = new List<CompPawnFleetCommand>();
            var payloads = new List<SpaceObject>();
            bool launched = false;
            try
            {
                SpacePose shipPose = ShipRegistry.ShipPose(target);
                float radius = ShipFireControl.HullRadius(target) + 65f;
                if (radius + types.Count * 3 >= DeltaVMod.CurrentSettings.poiActiveRadius) return false;
                float angle = Rand.Range(0f, 2f * Mathf.PI);
                Vector2 forward = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                Vector2 across = new Vector2(-forward.y, forward.x);
                for (int i = 0; i < types.Count; i++)
                {
                    var pawn = PawnGenerator.GeneratePawn(types[i], Faction.OfMechanoids);
                    var member = pawn.TryGetComp<CompPawnFleetCommand>();
                    Vector2 offset = forward * radius + across * (3f * i);
                    var pose = new SpacePose(OrbitSphere.Move(shipPose.position, offset), angle + Mathf.PI);
                    var payload = member?.CanBoard == true
                        ? universe.CapturePayload(pawn, pose, pawn.Faction) : null;
                    if (payload == null)
                    {
                        if (!pawn.Destroyed) pawn.Destroy();
                        return false;
                    }
                    payloads.Add(payload);
                    group.Add(member);
                    universe.Controls.PrepareNonFoundationLaunch(member.Vessel, true);
                }
                universe.Fleets.RebuildAndValidate();
                launched = universe.Boarders.StartGroup(group, target);
                if (launched) SendStandardLetter(parms,
                    new LookTargets(group.Select(member => (Thing)member.Pawn).Concat(new[] { target.Anchor })),
                    target.Label.Named("SHIP"), group.Count.Named("COUNT"));
                return launched;
            }
            finally
            {
                if (!launched) foreach (var payload in payloads) universe.UnregisterObject(payload);
            }
        }
    }
}
