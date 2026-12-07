using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace DeltaV
{
    public sealed class Building_RoofBreach : Building
    {
        private int drillTicks;
        private int wearRemainder;
        private int? soundingJobId;
        private int strikePhase;

        public override int UpdateRateTicks => 1;

        internal static Building_RoofBreach At(Map map, IntVec3 cell) =>
            cell.GetFirstThing<Building_RoofBreach>(map);

        internal static Building_RoofBreach Start(MapSpaceObject host, IntVec3 cell)
        {
            var existing = At(host.RoofMap, cell);
            if (existing != null) return existing;
            var breach = (Building_RoofBreach)ThingMaker.MakeThing(DeltaVDefOf.DeltaV_RoofBreach);
            var structure = Current.Game.GetComponent<UniverseManager>().ShipStructure.For(host.map).StructureAt(cell);
            breach.SetFactionDirect(structure?.Vessel.Faction ?? host.faction);
            return (Building_RoofBreach)GenSpawn.Spawn(breach, cell, host.RoofMap);
        }

        public override void PostMake()
        {
            base.PostMake();
            drillTicks = Rand.RangeInclusive(1560, 1800);
            HitPoints = MaxHitPoints - 1;
        }

        public override Graphic Graphic
        {
            get
            {
                if (HitPoints * 3 > MaxHitPoints * 2) return base.Graphic;
                string stage = HitPoints * 3 > MaxHitPoints ? "Split" : "Torn";
                return GraphicDatabase.Get<Graphic_Single>("Things/Building/RoofBreach/" + stage,
                    ShaderDatabase.Cutout, Vector2.one, Color.white);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref drillTicks, "drillTicks");
            Scribe_Values.Look(ref wearRemainder, "wearRemainder");
        }

        public override string GetInspectString() => (base.GetInspectString() + "\n"
            + "DeltaV_RoofBreachDamage".Translate((1f - (float)HitPoints / MaxHitPoints).ToStringPercent())).Trim();

        public override void Kill(DamageInfo? dinfo = null, Hediff exactCulprit = null)
        {
            var universe = Current.Game?.GetComponent<UniverseManager>();
            Map roof = Map;
            var host = universe?.FrameOf(roof) as MapSpaceObject;
            IntVec3 cell = Position;
            base.Kill(dinfo, exactCulprit);
            if (!Destroyed || host == null || host.RoofMap != roof) return;
            ShipMapLayers.RemoveSurface(roof, cell);
        }

        protected override void TickInterval(int delta)
        {
            base.TickInterval(delta);
            if (!Spawned) return;
            var universe = Current.Game.GetComponent<UniverseManager>();
            if (universe.FrameOf(Map) is not MapSpaceObject host || host.RoofMap != Map) return;
            if (HitPoints >= MaxHitPoints || !ShipMapLayers.Supports(host.map, Position))
            {
                Destroy();
                universe.ShipLayers.QueueEmptyRelease(host);
                return;
            }
            Pawn driller = null;
            foreach (Thing thing in Map.thingGrid.ThingsListAtFast(Position))
            {
                if (thing is not Pawn pawn || pawn.Downed || pawn.CurJob?.targetB.Thing != this
                    || pawn.CurJobDef != DeltaVDefOf.DeltaV_MechDrillRoof) continue;
                driller = pawn;
                break;
            }

            if (driller == null) soundingJobId = null;
            else TickStrikes(universe, host, driller, delta);
            // Start one point below full health so native repair work can find even a fresh fissure.
            int cost = drillTicks * 10;
            wearRemainder += delta * (MaxHitPoints - 1) * (driller != null ? 10 : 1);
            int damage = wearRemainder / cost;
            wearRemainder %= cost;
            if (damage == 0) return;
            if (damage < HitPoints)
            {
                HitPoints -= damage;
                return;
            }
            Kill();
        }

        private void TickStrikes(UniverseManager universe, MapSpaceObject host, Pawn driller, int delta)
        {
            if (soundingJobId != driller.CurJob.loadID)
            {
                soundingJobId = driller.CurJob.loadID;
                strikePhase = 0;
            }
            else
            {
                int period = 54 + thingIDNumber % 13;
                strikePhase = (strikePhase + delta) % period;
                // Batched updates submit only the most recent strike crossed in this interval.
                int lastStrike = strikePhase < 10 ? 0 : 10;
                if (strikePhase - lastStrike >= delta) return;
            }
            universe.Projectiles.DrillImpact(host, Position, driller.Rotation, light: strikePhase >= 10);
        }

        public override IEnumerable<FloatMenuOption> GetFloatMenuOptions(Pawn pawn)
        {
            foreach (var option in base.GetFloatMenuOptions(pawn)) yield return option;
            // Drafted repair already works outside Home through the vanilla float menu.
            if (pawn.Drafted || Map.areaManager.Home[Position] || !pawn.IsColonistPlayerControlled
                || pawn.WorkTypeIsDisabled(WorkTypeDefOf.Construction)
                || pawn.workSettings?.WorkIsActive(WorkTypeDefOf.Construction) != true
                || !pawn.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)
                || !RepairUtility.PawnCanRepairNow(pawn, this) || this.IsForbidden(pawn) || this.IsBurning()
                || !pawn.CanReserveAndReach(this, PathEndMode.Touch, Danger.Deadly)) yield break;
            yield return new FloatMenuOption("DeltaV_RepairRoofBreach".Translate(),
                () => pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Repair, this), JobTag.Misc));
        }
    }
}
