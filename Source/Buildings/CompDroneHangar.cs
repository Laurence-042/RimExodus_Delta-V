using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class CompProperties_DroneHangar : CompProperties
    {
        public int buildTicks = 900, serviceTicks = 180;
        public float workingWatts = 800f;
        public string behaviorPath = CompEscortDrone.BehaviorPath;
        public CompProperties_DroneHangar() => compClass = typeof(CompDroneHangar);
    }

    internal enum HangarBerthState : byte { Empty, Servicing, Ready, Flying }

    internal sealed class HangarBerth : IExposable
    {
        internal HangarBerthState state;
        internal int remainingTicks;
        internal Building body;
        internal int Rounds => body?.GetComp<CompSpaceWeaponMagazine>()?.HeadCount ?? 0;
        public void ExposeData()
        {
            Scribe_Values.Look(ref state, "state");
            Scribe_Values.Look(ref remainingTicks, "remainingTicks");
            Scribe_References.Look(ref body, "body");
        }
    }

    public sealed class CompDroneHangar : ThingComp, IThingHolder
    {
        private List<HangarBerth> berths = new();
        private ThingOwner<Thing> stored;
        private CompRefuelable steel;
        private CompGunSupply bombs;
        private CompPowerTrader power;
        private ThingDef droneDef;
        private int steelPerDrone;
        private int fabricationTicks, launchCount, nextLaunchTick;
        private bool launchPending;
        private FleetPolicy policy = new();
        internal FleetPolicy Policy
        {
            get
            {
                policy ??= new FleetPolicy();
                policy.Graph ??= FleetBehaviorGraphFile.LoadRelative(Settings.behaviorPath).graph;
                return policy;
            }
        }
        internal void ApplyBehavior(FleetBehaviorGraph graph) => policy.Install(graph);
        private UniverseManager Universe => Current.Game?.GetComponent<UniverseManager>();
        internal ShipBase Carrier => ShipRegistry.ShipOf(parent, true);
        internal CompProperties_DroneHangar Settings => (CompProperties_DroneHangar)props;
        internal IReadOnlyList<HangarBerth> Berths => berths;
        public CompDroneHangar() => stored = new ThingOwner<Thing>(this);
        public ThingOwner GetDirectlyHeldThings() => stored;
        public void GetChildHolders(List<IThingHolder> children) => ThingOwnerUtility.AppendThingHoldersFromThings(children, stored);

        internal void BindCompartments()
        {
            droneDef = DefDatabase<ThingDef>.GetNamed("DeltaV_EscortDrone");
            steelPerDrone = droneDef.costList.Single(cost => cost.thingDef == ThingDefOf.Steel).count;
            steel = parent.AllComps.OfType<CompRefuelable>().Single(t => t.Props.fuelFilter.Allows(ThingDefOf.Steel));
            bombs = parent.GetComp<CompGunSupply>();
            power = parent.GetComp<CompPowerTrader>();
            while (berths.Count < 3) berths.Add(new HangarBerth());
        }
        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            BindCompartments();
            Universe?.FleetDrones.Register(this);
        }
        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            Universe?.FleetDrones.Unregister(this);
            base.PostDeSpawn(map, mode);
        }
        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            Universe?.FleetDrones.Remove(this);
            foreach (var berth in berths)
            {
                if (berth.state != HangarBerthState.Flying || berth.body is not { Destroyed: false } body) continue;
                if (mode == DestroyMode.Deconstruct) body.GetComp<CompEscortDrone>().DetachFromHangar();
                else
                {
                    ShowDroneExplosion(body);
                    using var leavings = CombatLeavingsScope.Enter(body.Map);
                    body.Kill();
                }
            }
            stored.ClearAndDestroyContents();
            base.PostDestroy(mode, previousMap);
        }

        private void ShowDroneExplosion(Building body)
        {
            Map view = Find.CurrentMap;
            if (view == null || !body.Spawned || Universe?.FrameOf(body.Map) is not SpaceObject flight
                || Universe.FrameOf(view) is not SpaceObject observer) return;
            Vector3 position = SpaceTransform.MapPointToUniverse(flight, body.Map, SpaceWeaponGeometry.FootprintCenter(body));
            Vector3 flash = SpaceTransform.FocusedDrawPosition(observer, view, position, 0f);
            FleckMaker.Static(flash, view, FleckDefOf.ExplosionFlash, 6f);
        }
        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Deep.Look(ref policy, "dronePolicy");
            Scribe_Deep.Look(ref stored, "storedHeavyDrones", this);
            Scribe_Collections.Look(ref berths, "heavyBerths", LookMode.Deep);
            Scribe_Values.Look(ref fabricationTicks, "fabricationTicks");
            Scribe_Values.Look(ref launchCount, "launchCount");
            Scribe_Values.Look(ref nextLaunchTick, "nextLaunchTick");
            if (Scribe.mode == LoadSaveMode.PostLoadInit) berths ??= new();
        }
        public override string CompInspectStringExtra()
        {
            string summary = "DeltaV_HangarBerths".Translate(berths.Count(b => b.state == HangarBerthState.Ready),
                berths.Count(b => b.state == HangarBerthState.Flying), berths.Count(b => b.state == HangarBerthState.Servicing),
                berths.Count(b => b.state == HangarBerthState.Empty));
            for (int i = 0; i < berths.Count; i++)
            {
                var berth = berths[i];
                if (berth.body is { Destroyed: false } body)
                    summary += "\n" + "DeltaV_HeavyDroneBerth".Translate(i + 1, ("DeltaV_DroneState" + berth.state).Translate(),
                        body.HitPoints, body.MaxHitPoints, berth.Rounds);
            }
            return summary;
        }
        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (parent.Faction != Faction.OfPlayer) yield break;
            yield return new Command_Action { defaultLabel = "DeltaV_FleetEditBehavior".Translate(),
                icon = parent.def.uiIcon, action = () => Find.WindowStack.Add(new Dialog_FleetBehaviorGraph(this)) };
            yield return new Command_Action { defaultLabel = "DeltaV_HangarRelease".Translate(), icon = parent.def.uiIcon, action = Release };
            yield return new Command_Action { defaultLabel = "DeltaV_HangarRecall".Translate(), icon = parent.def.uiIcon, action = Recall };
        }
        internal SpacePose PortPose(SpaceObject carrier)
        {
            Vector2 port = SpaceWeaponGeometry.FootprintCenter(parent)
                + SpaceTransform.RotatePlacementOffset(new Vector2(0, 4), parent.Rotation);
            return SpaceTransform.RigidPointPose(carrier.pose, SpaceTransform.MapToShipLocal(parent.Map, port),
                ShipOrientation.AngleFromRot4(parent.Rotation) - ShipOrientation.AngleFromRot4(Rot4.North));
        }
        internal void Release() => launchCount = berths.Count(b => b.state == HangarBerthState.Ready);
        internal void Recall()
        {
            launchCount = 0;
            foreach (var berth in berths)
                if (berth.state == HangarBerthState.Flying && berth.body?.GetComp<CompEscortDrone>() is { } drone)
                    Universe.FleetEvents.Publish(FleetEventKind.RecallRequested, Carrier.Identity, drone.Vessel.Identity);
        }
        public override void CompTick()
        {
            base.CompTick();
            bool working = AdvanceWorkshop(power.PowerOn);
            power.PowerOutput = -(working ? Settings.workingWatts : power.Props.PowerConsumption);
            if (launchCount <= 0 || launchPending || !power.PowerOn || Find.TickManager.TicksGame < nextLaunchTick) return;
            var frame = Universe?.FrameOf(parent.Map);
            if (frame == null || !Carrier.IsValid) return;
            launchPending = true;
            Universe.QueueMapTransition(() =>
            {
                try
                {
                    if (!parent.Spawned || Universe.FrameOf(parent.Map) != frame || !Carrier.IsValid || !power.PowerOn || launchCount <= 0) return;
                    var berth = berths.Find(b => b.state == HangarBerthState.Ready);
                    if (berth == null) { launchCount = 0; return; }
                    Launch(berth, frame);
                }
                finally { launchPending = false; nextLaunchTick = Find.TickManager.TicksGame + 6; }
            });
        }
        private void Launch(HangarBerth berth, SpaceObject frame)
        {
            var body = berth.body;
            var map = ShipPocketMapFactory.Generate(new IntVec3(7, 1, 7), Universe);
            using var destination = Universe.ShipTransitions.RegisterPocketDestination(map, PortPose(frame), parent.Faction);
            if (destination == null || !stored.Remove(body)) return;
            try
            {
                GenSpawn.Spawn(body, map.Center, map, Rot4.North);
                var drone = body.GetComp<CompEscortDrone>();
                drone.Deploy();
                using var batch = Universe.FleetEvents.BeginBatch();
                if (!Universe.Fleets.Attach(parent.Faction, Carrier.Identity, drone.Vessel.Identity).Accepted) return;
                berth.state = HangarBerthState.Flying;
                destination.Commit();
                launchCount--;
                Universe.FleetEvents.Publish(FleetEventKind.ReleaseRequested, Carrier.Identity, drone.Vessel.Identity);
            }
            finally
            {
                if (berth.state != HangarBerthState.Flying)
                {
                    if (body.Spawned) body.DeSpawn();
                    if (!body.Destroyed) stored.TryAdd(body, false);
                }
            }
        }
        internal bool Recover(Building body)
        {
            var berth = berths.Find(b => b.state == HangarBerthState.Flying && b.body == body);
            if (berth == null || !body.Spawned || !parent.Spawned) return false;
            var flight = Universe.FrameOf(body.Map);
            if (flight == null || !body.GetComp<CompEscortDrone>().Vessel.CanDriveIn(flight)) return false;
            var cell = body.Position;
            body.DeSpawn();
            if (!stored.TryAdd(body, false))
            {
                GenSpawn.Spawn(body, cell, flight.map, body.Rotation);
                return false;
            }
            berth.remainingTicks = Settings.serviceTicks;
            berth.state = HangarBerthState.Servicing;
            if (Find.CurrentMap == flight.map) Universe.SetFocused(Universe.FrameOf(parent.Map));
            Universe.MapStates.QueueStructureCheck(flight.map);
            return true;
        }
        internal bool AdvanceWorkshop(bool powered)
        {
            bool working = false;
            HangarBerth vacancy = null;
            foreach (var berth in berths)
            {
                if (berth.body == null || berth.body.Destroyed)
                {
                    if (berth.body != null) Universe.FleetDrones.Forget(this, berth.body);
                    berth.body = null;
                    berth.state = HangarBerthState.Empty;
                    vacancy ??= berth;
                    continue;
                }
                if (berth.state != HangarBerthState.Servicing) continue;
                if (berth.remainingTicks > 0)
                {
                    working = true;
                    if (!powered || --berth.remainingTicks > 0) continue;
                }
                if (berth.Rounds == 0 && bombs.Fuel < 1f) continue;
                working = true;
                if (!powered) continue;
                if (berth.Rounds == 0)
                {
                    berth.body.GetComp<CompGunSupply>().Refuel(1f);
                    bombs.ConsumeFuel(1f);
                }
                berth.state = HangarBerthState.Ready;
            }
            if (vacancy == null || steel.Fuel < steelPerDrone) return working;
            if (powered && ++fabricationTicks >= Settings.buildTicks)
            {
                var drone = (Building)ThingMaker.MakeThing(droneDef);
                drone.SetFactionDirect(parent.Faction);
                if (!stored.TryAdd(drone, false)) throw new InvalidOperationException("Failed to store fabricated heavy drone.");
                vacancy.body = drone;
                vacancy.state = HangarBerthState.Servicing;
                vacancy.remainingTicks = 0;
                Universe.FleetDrones.Register(this);
                var command = drone.GetComp<CompEscortDrone>().fleetCommand;
                command.activeStateId = Policy.Graph.InitialStateId;
                command.nodeFacts = null;
                command.Touch();
                fabricationTicks = 0;
                steel.ConsumeFuel(steelPerDrone);
            }
            return true;
        }
    }
}
