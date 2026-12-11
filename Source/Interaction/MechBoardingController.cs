using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace DeltaV
{
    internal enum BoardingPhase : byte { Rally, Launch, Approach, Roof }

    internal sealed class MechBoardingOrder : IExposable
    {
        internal int shipKey;
        internal DriveSubjectKind shipKind;
        internal BoardingPhase phase;
        internal int deadline;
        internal IntVec3 cell = IntVec3.Invalid;
        internal DriveSubject Target => new DriveSubject(0, shipKey, shipKind);

        public void ExposeData()
        {
            Scribe_Values.Look(ref shipKey, "shipKey");
            Scribe_Values.Look(ref shipKind, "shipKind");
            Scribe_Values.Look(ref phase, "phase");
            Scribe_Values.Look(ref deadline, "deadline");
            Scribe_Values.Look(ref cell, "roofCell", IntVec3.Invalid);
        }
    }

    /// <summary>
    /// 机械体登舰执行器：受击只安排一次出舱，起飞后的目标由统一追击入口按“最近合法目标”采集，
    /// 登舰本身（工位、接近、破顶）仍由本类负责。反击不再是一种独立的登舰单类型。
    /// </summary>
    internal sealed class MechBoardingController
    {
        private readonly UniverseManager universe;
        private readonly HashSet<CompPawnFleetCommand> assigned = new HashSet<CompPawnFleetCommand>();
        private int nextReview;

        internal MechBoardingController(UniverseManager universe) => this.universe = universe;
        internal void Track(CompPawnFleetCommand member) => assigned.Add(member);
        internal static bool Approaching(ShipBase ship) => ship is PawnSpaceflightShip mech
            && mech.holder.boarding?.phase == BoardingPhase.Approach;

        private static bool HostileTarget(CompPawnFleetCommand member, ShipBase target) =>
            target is FoundationShip && target.IsValid && target.Map?.Disposed == false
            && member.Pawn.Faction?.HostileTo(target.Faction) == true;

        internal static bool ValidLanding(CompPawnFleetCommand member, Map main, IntVec3 cell)
        {
            if (member.boarding?.phase != BoardingPhase.Approach || !PersonnelAccess.Drillable(main, cell)) return false;
            var target = ShipRegistry.ShipByIdentity(member.boarding.Target);
            return HostileTarget(member, target) && target.Map == main && target.HullCells.Contains(cell);
        }

        private bool InRange(CompPawnFleetCommand member, ShipBase target)
        {
            var own = universe.FrameOf(member.Pawn.Map);
            var other = universe.FrameForShip(target);
            return own != null && other != null && !universe.MapStates.IsFrozen(target.Map)
                && OrbitSphere.ArcCells(own.pose.position, other.pose.position) <= DeltaVMod.CurrentSettings.poiActiveRadius;
        }

        /// <summary>
        /// 受击只产生一次出舱意图，不记录攻击者、不预建登舰单。起飞后由追击执行器
        /// 按最近合法目标重新采集；重复受击沿用已有意图。
        /// </summary>
        internal void React(CompPawnFleetCommand member, DriveSubject attacker)
        {
            if (member == null || !member.CanBoard || !member.Pawn.Spawned
                || member.Pawn.Faction == null || member.Pawn.Faction == Faction.OfPlayer
                || member.Vessel.HasActiveRepresentation || member.sortieDeadline > 0) return;
            var source = ShipRegistry.ShipByIdentity(attacker);
            if (!PawnSpaceflightSnapshot.CanAct(member.Pawn) || !ValidAttacker(member, source)
                || !InRange(member, source) || ShipRegistry.IsPhysicallyAboard(source, member.Pawn)
                || member.Pawn.CurJob?.playerForced == true || member.Vessel.Combat.retreating) return;
            member.sortieDeadline = Find.TickManager.TicksGame + 1800;
            Track(member);
        }

        private static bool ValidAttacker(CompPawnFleetCommand member, ShipBase target) =>
            target?.IsValid == true && target.HasActiveRepresentation && target.Map?.Disposed == false
            && member.Pawn.Faction.HostileTo(target.Faction);

        internal IEnumerable<ShipBase> PossibleTargets(CompPawnFleetCommand member, SpaceObject own) => universe.objects
            .Where(o => o.map != null).OrderBy(o => OrbitSphere.ArcCells(own.pose.position, o.pose.position))
            .SelectMany(o => o.Ships).Where(s => HostileTarget(member, s) && InRange(member, s)
                && s.HullCells.Any(c => PersonnelAccess.Drillable(s.Map, c)));

        internal void OrderFromPlayer(CompPawnFleetCommand member, ShipBase target)
        {
            if (member.Pawn.Faction != Faction.OfPlayer || member.boarding != null
                || !universe.Pilot.CanPlayerControl(member.Vessel) || !HostileTarget(member, target)
                || !InRange(member, target)) return;
            if (member.Vessel.HasActiveRepresentation
                && !universe.Controls.SelectPlayerAutoTask(member.Vessel, PlayerAutoTaskKind.Drift, activate: false)) return;
            Assign(member, target.Identity, BoardingPhase.Rally);
        }

        private void Assign(CompPawnFleetCommand member, DriveSubject target, BoardingPhase phase)
        {
            member.boarding = new MechBoardingOrder { shipKey = target.key, shipKind = target.kind,
                phase = phase, deadline = Find.TickManager.TicksGame + 1800 };
            member.sortieDeadline = 0;
            Track(member);
        }

        internal void Cancel(CompPawnFleetCommand member)
        {
            if (member?.boarding == null) return;
            bool flying = member.boarding.phase == BoardingPhase.Approach;
            member.boarding = null;
            assigned.Remove(member);
            universe.FleetFormation.Release(member.Vessel.Identity);
            member.Vessel.CancelFleetLaunch(universe);
            if (flying && member.Vessel.ActiveFrame is MapSpaceObject frame) universe.HardDocking.Cancel(frame);
            if (member.Pawn.CurJobDef == DeltaVDefOf.DeltaV_MechDrillRoof)
                member.Pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
        }

        /// <summary>取消受击出舱意图（玩家接管、失效或超时），不触碰已存在的登舰单。</summary>
        internal void CancelSortie(CompPawnFleetCommand member)
        {
            if (member == null || member.sortieDeadline <= 0) return;
            member.sortieDeadline = 0;
            if (member.boarding == null)
            {
                member.Vessel.CancelFleetLaunch(universe);
                assigned.Remove(member);
            }
        }

        internal void Tick()
        {
            if (assigned.Count == 0 || Find.TickManager.TicksGame < nextReview) return;
            nextReview = Find.TickManager.TicksGame + 30;
            foreach (var member in assigned.OrderBy(m => m.sortieDeadline > 0 ? m.sortieDeadline
                    : m.boarding?.deadline ?? int.MaxValue).ThenBy(m => m.Pawn.thingIDNumber).ToList())
            {
                var order = member.boarding;
                Pawn pawn = member.Pawn;
                int deadline = order?.deadline ?? member.sortieDeadline;
                if (!member.Vessel.IsValid || order == null && member.sortieDeadline <= 0)
                { member.boarding = null; member.sortieDeadline = 0; assigned.Remove(member); continue; }
                if (!pawn.Spawned)
                {
                    if (Find.TickManager.TicksGame > deadline) Clear(member);
                    continue;
                }
                if (universe.MapStates.IsFrozen(pawn.Map)) continue;
                if (!PawnSpaceflightSnapshot.CanAct(pawn) || pawn.IsColonyMech && !MechanitorUtility.CanDraftMech(pawn).Accepted)
                { Clear(member); continue; }
                if (pawn.stances?.stunner?.Stunned == true) continue;
                if (order?.phase == BoardingPhase.Roof)
                {
                    if (universe.FrameOf(pawn.Map) is MapSpaceObject host && host.RoofMap == pawn.Map)
                        ResumeDrill(member, host);
                    else Cancel(member);
                    continue;
                }
                if (member.sortieDeadline > 0)
                {
                    if (member.Vessel.HasActiveRepresentation) member.sortieDeadline = 0;
                    else if (Find.TickManager.TicksGame >= member.sortieDeadline || pawn.CurJob?.playerForced == true)
                    {
                        member.sortieDeadline = 0;
                        if (member.boarding == null) { assigned.Remove(member); continue; }
                    }
                    else if (pawn.CurJobDef != DeltaVDefOf.DeltaV_FleetPersonnelExit)
                        member.Vessel.RequestFleetLaunch(universe, default);
                    if (member.sortieDeadline > 0) continue;
                }
                if (order == null) { assigned.Remove(member); continue; }
                var target = ShipRegistry.ShipByIdentity(order.Target);
                if (!HostileTarget(member, target) || !InRange(member, target) || member.Vessel.Combat.retreating)
                { Cancel(member); continue; }
                if (order.phase == BoardingPhase.Rally) Rally(member, target);
                else if (order.phase == BoardingPhase.Launch)
                {
                    if (member.Vessel.HasActiveRepresentation) order.phase = BoardingPhase.Approach;
                    else if (Find.TickManager.TicksGame >= order.deadline || pawn.CurJob?.playerForced == true)
                        Cancel(member);
                    else if (pawn.CurJobDef != DeltaVDefOf.DeltaV_FleetPersonnelExit)
                        member.Vessel.RequestFleetLaunch(universe, default);
                }
            }
        }

        private void Clear(CompPawnFleetCommand member)
        {
            member.sortieDeadline = 0;
            if (member.boarding != null) { Cancel(member); return; }
            member.Vessel.CancelFleetLaunch(universe);
            assigned.Remove(member);
        }

        private void Rally(CompPawnFleetCommand hit, ShipBase target)
        {
            Pawn pawn = hit.Pawn;
            DriveSubject root = universe.Fleets.RootOf(hit.Vessel.Identity);
            bool hasFleet = root != hit.Vessel.Identity || universe.Fleets.Children(root).Count > 0;
            var group = new List<CompPawnFleetCommand> { hit };
            if (hasFleet)
            {
                foreach (var node in universe.Fleets.All.Where(n => universe.Fleets.RootOf(n.Subject) == root))
                    if (ShipRegistry.ShipByIdentity(node.Subject) is PawnSpaceflightShip mech
                        && mech.holder != hit && Eligible(mech.holder)) group.Add(mech.holder);
            }
            if (!StartGroup(group, target, hasFleet)) Cancel(hit);

            bool Eligible(CompPawnFleetCommand member) => member.CanBoard && member.Pawn.Faction == pawn.Faction
                && member.Pawn.Spawned && PawnSpaceflightSnapshot.CanAct(member.Pawn) && InRange(member, target)
                && (!member.Pawn.IsColonyMech || universe.Pilot.CanPlayerControl(member.Vessel))
                && (member.boarding == null || member.boarding.phase == BoardingPhase.Rally)
                && member.Pawn.CurJob?.playerForced != true && !member.Vessel.Combat.retreating;
        }

        internal bool StartGroup(List<CompPawnFleetCommand> members, ShipBase target, bool existing = false)
        {
            var ordered = members.OrderByDescending(m => m.Vessel.HasCombatWeapon)
                .ThenBy(m => m.Pawn.thingIDNumber).ToList();
            if (ordered.Count == 0) return false;
            using var batch = universe.FleetEvents.BeginBatch();
            var leader = ordered[0];
            if (!existing)
            {
                var attached = new List<CompPawnFleetCommand>();
                foreach (var follower in ordered.Skip(1))
                {
                    if (!universe.Fleets.Drop(leader.Pawn.Faction, follower.Vessel.Identity,
                        leader.Vessel.Identity, TreePlacement.Inside).Accepted)
                    {
                        foreach (var previous in attached) universe.Fleets.Detach(leader.Pawn.Faction, previous.Vessel.Identity);
                        return false;
                    }
                    attached.Add(follower);
                }
            }
            foreach (var member in ordered)
            {
                member.command.promoteFirstChild = true;
                Assign(member, target.Identity, member.Vessel.HasActiveRepresentation ? BoardingPhase.Approach : BoardingPhase.Launch);
            }
            return true;
        }

        /// <summary>
        /// 登舰执行器入口：追击中优先登舰（主舰指派优先，否则最近合法基架舰）；
        /// 没有可登舰目标时返回 false，由人员执行器回落到个人火控。
        /// </summary>
        internal bool Decide(ShipController controller, PawnSpaceflightShip ship, SpaceObject own, DriveSubject assignedTarget)
        {
            var member = ship.holder;
            if (!member.CanBoard || own == null || ship.Combat.retreating || assignedTarget.key <= 0) return false;
            if (member.boarding == null)
            {
                ShipBase ordered = ShipRegistry.ShipByIdentity(assignedTarget);
                if (!HostileTarget(member, ordered) || !InRange(member, ordered)) return false;
                Assign(member, ordered.Identity, BoardingPhase.Approach);
            }
            if (member.boarding.phase == BoardingPhase.Launch) member.boarding.phase = BoardingPhase.Approach;
            if (!Approaching(ship)) return false;
            var destination = ShipRegistry.ShipByIdentity(member.boarding.Target);
            if (!HostileTarget(member, destination) || !InRange(member, destination)) { Cancel(member); return false; }
            controller.FireControl.Decide(ship, own);
            if (controller is NpcShipController npc)
            {
                if (ship.Faction == Faction.OfPlayer) npc.SetCombatReady(true);
                else npc.SetNpcCombatReady(true);
            }
            if (!universe.HardDocking.IsActive(own))
            {
                // Break formation near the hull so each arrival tracks its own rotating roof cell.
                if (universe.Fleets.TryGetParent(ship.Identity, out var parent)
                    && ShipRegistry.ShipByIdentity(parent) is PawnSpaceflightShip lead
                    && lead.ActiveFrame is MapSpaceObject leadFrame && lead.holder.boarding?.Target == destination.Identity
                    && OrbitSphere.ArcCells(leadFrame.pose.position, ShipRegistry.ShipPose(destination).position)
                        > ShipFireControl.HullRadius(destination) + 28f
                    && universe.FleetFormation.Follow(ship, leadFrame)) return true;
                universe.FleetFormation.Release(ship.Identity);
                var reserved = assigned.Where(m => m != member && m.boarding?.Target == destination.Identity
                    && m.boarding.cell.IsValid).Select(m => m.boarding.cell).ToList();
                var arrival = SpaceTransform.UniverseToMapPoint(universe.FrameForShip(destination), destination.Map, own.pose.position);
                var saved = member.boarding.cell;
                var cell = destination.HullCells.Where(c => PersonnelAccess.Drillable(destination.Map, c)
                        && !reserved.Contains(c))
                    .OrderByDescending(c => c == saved)
                    .ThenByDescending(c => reserved.All(r => r.DistanceToSquared(c) >= 9))
                    .ThenBy(c => (new Vector2(c.x + .5f, c.z + .5f) - arrival).sqrMagnitude)
                    .ThenBy(c => c.z).ThenBy(c => c.x)
                    .Select(c => (IntVec3?)c).FirstOrDefault();
                if (cell.HasValue && universe.HardDocking.EngageRoof(ship, destination, cell.Value))
                    member.boarding.cell = cell.Value;
                // 暂时没有可钻格（工位被占、舰顶尚未成形）时保持登舰单，直到超时或目标失效。
                else if (!cell.HasValue && Find.TickManager.TicksGame >= member.boarding.deadline)
                    Cancel(member);
                else member.boarding.cell = IntVec3.Invalid;
            }
            return true;
        }

        internal void Landed(CompPawnFleetCommand member)
        {
            if (member.boarding?.phase != BoardingPhase.Approach) return;
            member.boarding.phase = BoardingPhase.Roof;
            member.boarding.cell = member.Pawn.Position;
            if (universe.FrameOf(member.Pawn.Map) is MapSpaceObject host) ResumeDrill(member, host);
        }

        internal static void MovedOnRoof(Pawn pawn)
        {
            var holder = pawn.TryGetComp<CompPawnFleetCommand>();
            if (holder?.boarding?.phase != BoardingPhase.Roof) return;
            holder.boarding.cell = pawn.Position;
            if (pawn.CurJobDef == DeltaVDefOf.DeltaV_MechDrillRoof)
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
        }

        private void ResumeDrill(CompPawnFleetCommand member, MapSpaceObject host)
        {
            var pawn = member.Pawn;
            if (pawn.CurJobDef == DeltaVDefOf.DeltaV_MechDrillRoof
                || pawn.CurJobDef == JobDefOf.AttackMelee || pawn.CurJobDef == JobDefOf.AttackStatic
                || pawn.CurJob?.playerForced == true || !ShipMapLayers.Supports(host.map, pawn.Position)) return;
            var domain = universe.FoundationTopology.DomainAt(host.map, pawn.Position);
            if (domain == null) return;
            var claimed = assigned.Where(m => m != member && m.Pawn.Map == pawn.Map
                && m.boarding?.phase == BoardingPhase.Roof && m.boarding.cell.IsValid)
                .Select(m => m.boarding.cell).ToList();
            var cell = domain.Where(c => !claimed.Contains(c) && PersonnelAccess.Drillable(host.map, c) && pawn.CanReserveAndReach(c,
                    PathEndMode.OnCell, Danger.Deadly)).OrderByDescending(c => Building_RoofBreach.At(pawn.Map, c) != null)
                .ThenByDescending(c => claimed.All(r => r.DistanceToSquared(c) >= 9))
                .ThenBy(c => c.DistanceToSquared(pawn.Position))
                .Select(c => (IntVec3?)c).FirstOrDefault();
            if (!cell.HasValue) return;
            member.boarding.cell = cell.Value;
            pawn.jobs.StartJob(JobMaker.MakeJob(DeltaVDefOf.DeltaV_MechDrillRoof, cell.Value),
                JobCondition.InterruptForced);
        }

        internal void EnteredInterior(Pawn pawn)
        {
            var member = pawn.TryGetComp<CompPawnFleetCommand>();
            if (member?.boarding?.phase != BoardingPhase.Roof) return;
            Cancel(member);
            if (pawn.Dead || pawn.Downed || pawn.Faction == null || pawn.Faction == Faction.OfPlayer) return;
            var lord = pawn.Map.lordManager.lords.FirstOrDefault(l => l.faction == pawn.Faction
                && l.LordJob is LordJob_AssaultColony);
            if (lord == null)
                LordMaker.MakeNewLord(pawn.Faction, new LordJob_AssaultColony(pawn.Faction,
                    canKidnap: false, canTimeoutOrFlee: false, canSteal: false), pawn.Map, new[] { pawn });
            else lord.AddPawn(pawn);
        }
    }
}
