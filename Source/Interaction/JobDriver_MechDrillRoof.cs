using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace DeltaV
{
    public sealed class JobDriver_MechDrillRoof : JobDriver
    {
        private MapSpaceObject Host => Current.Game?.GetComponent<UniverseManager>()?.FrameOf(pawn.Map) as MapSpaceObject;
        private bool WorksiteValid => Host is MapSpaceObject host && host.RoofMap == pawn.Map
            && PersonnelAccess.Drillable(host.map, TargetA.Cell)
            && pawn.TryGetComp<CompPawnFleetCommand>()?.boarding?.phase == BoardingPhase.Roof;

        public override bool TryMakePreToilReservations(bool errorOnFailed) =>
            pawn.Reserve(TargetA, job, 1, -1, null, errorOnFailed);

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOn(() => !WorksiteValid || pawn.Downed);
            yield return Toils_Goto.GotoCell(TargetIndex.A, PathEndMode.OnCell);
            var drill = ToilMaker.MakeToil("DrillRoof");
            drill.defaultCompleteMode = ToilCompleteMode.Never;
            drill.initAction = () =>
            {
                if (!WorksiteValid || pawn.Position != TargetA.Cell)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                job.SetTarget(TargetIndex.B, Building_RoofBreach.Start(Host, TargetA.Cell));
            };
            drill.tickIntervalAction = _ =>
            {
                if (job.targetB.Thing is not { Spawned: true } breach || breach.Map != pawn.Map || breach.Position != pawn.Position)
                    EndJobWith(JobCondition.Incompletable);
            };
            yield return drill;
        }

        public override void Notify_DamageTaken(DamageInfo dinfo)
        {
            Thing attacker = dinfo.Instigator;
            bool local = attacker?.Spawned == true && attacker.Map == pawn.Map && pawn.HostileTo(attacker);
            if (!local && !(SpaceDamageSource.TryGetCurrent(dinfo, out var source)
                && ShipRegistry.ShipByIdentity(source.Attacker).Faction?.HostileTo(pawn.Faction) == true)) return;
            EndJobWith(JobCondition.InterruptForced);
            if (!local || pawn.Downed || pawn.Dead) return;
            Verb verb = pawn.TryGetAttackVerb(attacker);
            if (verb == null) return;
            Job reaction = JobMaker.MakeJob(verb.IsMeleeAttack ? JobDefOf.AttackMelee : JobDefOf.AttackStatic, attacker);
            reaction.verbToUse = verb;
            reaction.expiryInterval = 300;
            pawn.jobs.StartJob(reaction, JobCondition.InterruptForced);
        }
    }
}
