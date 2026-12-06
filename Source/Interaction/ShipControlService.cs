using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace DeltaV
{
    /// <summary>一艘船一个控制槽和运行时；玩家／NPC controller 只是双入口。</summary>
    public sealed class ShipControlService
    {
        private readonly UniverseManager universe;
        private readonly Dictionary<DriveSubject, ShipControlSlot> controlSlots =
            new Dictionary<DriveSubject, ShipControlSlot>();
        private readonly HashSet<Map> pendingGunnerMaps = new HashSet<Map>();
        private readonly List<ShipController> tickBuffer = new List<ShipController>();
        private DriveSubject activeAimOwnerId;
        private int lastPlayerDecisionTick = -1;

        internal ShipBase ResolveShip(DriveSubject identity) => universe.ShipStructure.Resolve(identity);

        internal ShipControlService(UniverseManager universe) { this.universe = universe; }

        internal ShipController ExistingFor(ShipBase ship) => ship?.IsValid == true
            && controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)
                ? slot.Active : null;

        internal ShipControlSource? ActiveSourceFor(ShipBase ship) => ship?.IsValid == true
            && controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)
                ? slot.ActiveSource : null;

        internal bool CollisionAvoidanceEnabled(ShipBase ship) =>
            ship?.IsValid != true || !ship.CanDisableCollisionAvoidance || ship.Control.collisionAvoidance;

        internal void NotifyHullAvoidanceChanged(DriveSubject subject)
        {
            universe.Projectiles.RefreshHullSource(subject);
            if (controlSlots.TryGetValue(subject, out ShipControlSlot slot))
                slot.Runtime.AutoManeuver.InvalidateHullAvoidance();
        }

        public ShipController For(ShipBase ship, bool debugTakeover = false)
            => BindController(ship, debugTakeover, fleetCommand: false);

        internal ShipController ForFleetCommand(ShipBase ship)
            => FleetSelected(ship) && universe.Fleets.BehaviorFor(ship.Identity)?.Automatic == true
                ? BindController(ship, false, fleetCommand: true) : null;

        private ShipController BindController(ShipBase ship, bool debugTakeover, bool fleetCommand)
        {
            if (!ship.IsValid) return null;
            bool represented = ship.HasActiveRepresentation
                && universe.FrameForShip(ship)?.HasTag(SpaceObjectTag.Ship) == true;
            if (!represented && !fleetCommand) return null;
            if (represented && ship.Map != null) universe.ShipStructure.BindIdentity(ship);
            Faction faction = ship.Faction;
            if (faction == null) return null;
            if (!controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot))
            {
                slot = new ShipControlSlot(universe, ship.Identity,
                    ship.PlayerMayOperate ? ShipControlSource.Player : ShipControlSource.Npc);
                controlSlots.Add(ship.Identity, slot);
            }
            slot.BindShip(ship);
            bool retainDebugTakeover = DebugSettings.godMode
                && slot.ActiveSource == ShipControlSource.Player
                && (activeAimOwnerId == ship.Identity
                    || universe.Pilot.PilotedTarget(universe).Identity.Equals(ship.Identity));
            bool fleetAutomatic = slot.FleetBehavior?.Eligible == true && FleetSelected(ship);
            ShipControlSource desired = ship.PlayerMayOperate && !fleetAutomatic
                || DebugSettings.godMode && (debugTakeover || retainDebugTakeover)
                    ? ShipControlSource.Player : ShipControlSource.Npc;
            if (slot.Activate(desired))
                ControlSourceChanged(slot, ship);
            if (!fleetCommand && ship.IsPersonnel && slot.FleetBehavior is { } behavior)
                behavior.SetActive(ship, fleetAutomatic && desired == ShipControlSource.Npc);
            return slot.Active;
        }

        internal PlayerShipController PlayerFor(ShipBase ship, bool debugTakeover = false)
            => For(ship, debugTakeover) as PlayerShipController;
        internal NpcShipController NpcFor(ShipBase ship) => For(ship) as NpcShipController;
        internal NpcShipController ExistingNpcFor(ShipBase ship) => ship?.IsValid == true
            && controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)
            && slot.ActiveSource == ShipControlSource.Npc ? slot.Npc : null;

        internal bool IsFleetAutomatic(ShipBase ship) => ship?.IsValid == true
            && controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)
            && slot.FleetBehavior?.Automatic == true
            && FleetSelected(ship);

        internal static bool FleetSelected(ShipBase ship) =>
            ship?.IsValid == true && ship.Control.controlMode == ShipControlMode.Automatic
            && (ship.Control.task == PlayerAutoTaskKind.Fleet || ship is PawnSpaceflightShip personnel
                && personnel.holder.Responding && personnel.HasActiveRepresentation);

        internal void DecideFleetFollower(NpcShipController controller, ShipBase ship)
        {
            if (ship?.IsValid != true || controller == null
                || !controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)) return;
            SpaceObject own = universe.FrameForShip(ship);
            if (ship is PawnSpaceflightShip responder && responder.holder.Responding)
            {
                slot.FleetBehavior?.Decide(ship);
                return;
            }
            if (ship is PawnSpaceflightShip mech && mech.holder.boarding != null
                && universe.Boarders.Decide(controller, mech, false)) return;
            if (universe.HardDocking.IsActive(own))
            {
                universe.FleetMining.Release(ship.Identity);
                universe.FleetMining.ReleaseCollection(ship.Identity);
                universe.FleetPlanner.Clear(ship.Identity);
                universe.FleetPlanner.ClearLeader(ship.Identity);
                controller.SetCombatReady(false);
                return;
            }
            slot.FleetBehavior?.Decide(ship);
            if (universe.FleetPlanner.TryGetFireCommand(ship.Identity, out var inherited)
                && inherited.Kind == FleetFireCommandKind.ManualAim)
            {
                if (inherited.Synchronized) controller.SetCombatReady(false);
                return;
            }
            if (universe.Autopilot.IsCombatOrbit(ship.Identity))
            {
                universe.FleetPlanner.PlanStrategy(ship, controller.FireControl.Target);
                return;
            }
            if (universe.FleetMining.TryGetCollectionTarget(ship.Identity,
                out SpaceObject collectionTarget))
            {
                controller.FireControl.AdoptFleetTarget(CombatTarget.ForContainer(collectionTarget));
                controller.SetCombatReady(true);
                universe.FleetPlanner.ClearLeader(ship.Identity);
            }
            else
            {
                controller.SetCombatReady(false);
                universe.FleetPlanner.ClearLeader(ship.Identity);
            }
        }

        internal ShipController PanelFor(ShipBase ship)
        {
            ShipController active = For(ship);
            if (active == null || !ship.PlayerMayOperate) return active;
            return controlSlots[ship.Identity].Player;
        }

        private void ControlSourceChanged(ShipControlSlot slot, ShipBase ship)
        {
            universe.ForgetPilotController(slot.Player);
            if (slot.ActiveSource == ShipControlSource.Npc)
                slot.Player.EndAim("controller authority changed");
            slot.Runtime.FireControl.Clear();
            slot.Runtime.AutoManeuver.Clear(ship);
            universe.Autopilot.Detach(slot.OwnerId, "ship controller source changed");
            if (activeAimOwnerId == slot.OwnerId) activeAimOwnerId = default;
        }

        /// <summary>
        /// A focused, player-operable non-foundation vessel defaults to direct control only when no real
        /// automatic operation is active: manual piloting and manual fire control. Armament remains
        /// an independent persistent player setting.
        /// </summary>
        internal void ActivateFocusedVessel(Map map)
        {
            map = universe.MainMap(map);
            ShipBase ship = map != null ? universe.Pilot.SelectedShipOnMap(map) : ShipBase.Invalid;
            if (!ship.IsValid || !universe.Displays(map, ship.Map) || !universe.Pilot.CanPlayerControl(ship)) return;
            if (ship.Control.controlMode == ShipControlMode.Manual)
            {
                if (universe.Pilot.PilotedTarget(universe).Identity != ship.Identity)
                    universe.Pilot.Enter(universe, ship);
                if (ship is not FoundationShip && ship.Control.task == PlayerAutoTaskKind.Drift)
                    SetFireControlModeState(ship, ShipFireControlMode.Manual);
                return;
            }
            if (ship.Control.task != PlayerAutoTaskKind.Drift) return;
            PlayerShipController player = PlayerFor(ship);
            if (player == null) return;
            SpaceObject frame = universe.FrameOf(map);
            bool takeover = ship is not FoundationShip
                && !(player.HasActiveAutoTask
                    || ship is PawnSpaceflightShip mech && mech.holder.boarding != null
                    || universe.HardDocking.IsActive(frame)
                    || universe.Approach.PlanFor(ship.Identity) != null);
            if (takeover && universe.Pilot.GetControlState(ship) != PilotControlStatus.Manual)
                universe.Pilot.Enter(universe, ship);
            if (takeover && universe.Pilot.GetControlState(ship) == PilotControlStatus.Manual)
                SetFireControlModeState(ship, ShipFireControlMode.Manual);
        }

        internal void PrepareNonFoundationLaunch(ShipBase ship, bool automatic)
        {
            if (ship?.IsValid != true || ship is FoundationShip) return;
            ship.Control.controlMode = automatic ? ShipControlMode.Automatic : ShipControlMode.Manual;
            ship.Combat.fireControlMode = automatic ? ShipFireControlMode.Automatic : ShipFireControlMode.Manual;
            if (!automatic) universe.Fleets.BehaviorFor(ship.Identity)?.SetActive(ship, false);
        }

        internal void ReleaseDebugControl(DriveSubject ownerId)
        {
            if (AimActiveFor(ShipRegistry.ShipByIdentity(ownerId))
                || universe.Pilot.PilotedTarget(universe).Identity.Equals(ownerId)) return;
            ReconcileOwner(ownerId);
        }

        internal void RegisterMap(Map map)
        {
            if (map == null || map.Disposed || universe.FrameOf(map)?.HasTag(SpaceObjectTag.Ship) != true)
                return;
            foreach (ShipBase ship in ShipRegistry.AllShipsOnMap(map)) For(ship);
            NotifyGunnerAvailabilityChanged(map);
        }

        internal void RestoreFollowersOf(SpaceObject obj)
        {
            if (obj.IsTransient) return;
            // A selected host can change representation while the following ship stays on its own map.
            foreach (ShipControlSlot slot in controlSlots.Values.ToList())
            {
                ShipBase follower = slot.Runtime.Vessel;
                if (follower?.IsValid != true || follower.Map == obj.map) continue;
                if (follower.Control.syncTarget?.hostId == obj.objectId)
                    universe.Approach.Release(universe, follower.Identity);
                else if (follower.Control.softDockTarget?.targetObjectId == obj.objectId)
                    universe.SoftDock.StopSteeringFor(follower.Identity);
                else continue;
                if (obj.map != null && slot.Active == slot.Player) slot.Player.ResumeAutoTask();
            }
        }

        internal void NotifyRepresentationReady(SpaceObject obj)
        {
            if (obj == null || obj.map == null || obj.map?.Disposed == true || !obj.HasTag(SpaceObjectTag.Ship)) return;
            foreach (ShipBase ship in obj.Ships)
            {
                ShipController controller = For(ship);
                if (controller is PlayerShipController player && ship.Control.task != PlayerAutoTaskKind.Drift)
                    player.RestoreForRepresentation(obj);
                else if (controller is NpcShipController && FleetSelected(ship) && ship.CanDriveIn(obj))
                    universe.Fleets.BehaviorFor(ship.Identity)?.Decide(ship);
            }
        }

        internal void ReconcileOwner(int ownerId, Map changedMap = null) => ReconcileOwner(new DriveSubject(0, ownerId), changedMap);

        internal void ReconcileOwner(DriveSubject ownerId, Map changedMap = null)
        {
            if (ownerId.key <= 0) return;
            universe.Missions.ShipChanged(ownerId);
            if (changedMap != null && !changedMap.Disposed) universe.ShipStructure.For(changedMap);
            ShipBase ship = ShipRegistry.ShipByIdentity(ownerId);
            universe.Fleets.NotifySubjectChanged(ownerId);
            if (ship.IsValid && ship.HasActiveRepresentation && ship.Faction != null)
            {
                ShipController controller = For(ship);
                if (changedMap != null && controller is PlayerShipController player
                    && ship.Control.task != PlayerAutoTaskKind.Drift && universe.FrameOf(ship.Map) is { } frame)
                    player.RestoreForRepresentation(frame);
            }
            else Remove(ownerId);
            universe.Weapons.QueuePower(changedMap ?? ship.Map);
        }

        internal void DeactivateRepresentation(DriveSubject ownerId, Map changedMap = null)
        {
            if (ownerId.key <= 0) return;
            Remove(ownerId);
            universe.Weapons.QueuePower(changedMap);
        }

        private void Remove(DriveSubject ownerId)
        {
            if (!controlSlots.TryGetValue(ownerId, out ShipControlSlot slot)) return;
            universe.ForgetPilotController(slot.Player);
            if (slot.Runtime.Vessel?.IsValid == true)
                universe.HardDocking.ReleaseFleetRepresentation(slot.Runtime.Vessel);
            universe.Approach.Release(universe, ownerId);
            universe.SoftDock.StopSteeringFor(ownerId);
            universe.Autopilot.Detach(ownerId, "ship controller released");
            WorldShipSectorOverlay.ForgetShip(ownerId);
            universe.FleetPlanner.Clear(ownerId);
            universe.FleetPlanner.ClearLeader(ownerId);
            slot.Dispose();
            controlSlots.Remove(ownerId);

            if (activeAimOwnerId == ownerId) activeAimOwnerId = default;
        }

        internal void ForgetWeaponTarget(CompSpaceWeapon weapon)
        {
            foreach (ShipControlSlot slot in controlSlots.Values)
                slot.Runtime.FireControl.ForgetWeapon(weapon);
        }

        internal void RefreshPointDefenseFilter(CompSpaceWeapon weapon)
        {
            if (controlSlots.TryGetValue(weapon.OwnerShip.Identity, out ShipControlSlot slot))
                slot.Runtime.FireControl.RefreshPointDefenseFilter(weapon);
        }

        internal void ForgetMap(Map map)
        {
            foreach (ShipControlSlot slot in controlSlots.Values)
                slot.Runtime.FireControl.ForgetMap(map);
            (universe.FrameOf(map) as MapSpaceObject)?.ClearMemberCaches();
            pendingGunnerMaps.Remove(map);
            foreach (DriveSubject ownerId in new List<DriveSubject>(controlSlots.Keys))
            {
                ShipBase ship = ShipRegistry.ShipByIdentity(ownerId);
                if (!ship.IsValid || ship.Map == map) Remove(ownerId);
            }
        }

        internal void Rebuild()
        {
            Reset();
            foreach (SpaceObject obj in universe.objects)
            {
                if (obj?.map == null || obj?.map?.Disposed == true) continue;
                NotifyRepresentationReady(obj);
                NotifyGunnerAvailabilityChanged(obj.map);
            }
        }

        internal void Reset()
        {
            foreach (DriveSubject ownerId in new List<DriveSubject>(controlSlots.Keys)) Remove(ownerId);
            pendingGunnerMaps.Clear();
            activeAimOwnerId = default;
            lastPlayerDecisionTick = -1;
            tickBuffer.Clear();
        }

        public void Tick()
        {
            long stageStart = universe.Performance.Start();
            if (pendingGunnerMaps.Count > 0) ProcessGunnerEvents();
            SyncManualAimSelection();
            universe.Performance.Record(PerformanceStage.ControlSelection, stageStart);
            tickBuffer.Clear();
            ShipController manual = null;
            foreach (ShipControlSlot slot in controlSlots.Values)
            {
                ShipBase ship = ShipRegistry.ShipByIdentity(slot.OwnerId);
                if (!ship.IsValid || !ship.HasActiveRepresentation) continue;
                tickBuffer.Add(slot.Active);
                if (slot.OwnerId == activeAimOwnerId && slot.Active is PlayerShipController) manual = slot.Active;
            }
            int now = Find.TickManager.TicksGame;
            universe.FleetPlanner.StepAssignments(now);
            int interval = UnityEngine.Mathf.Clamp(
                DeltaVMod.CurrentSettings?.npcDecisionIntervalTicks ?? 60, 1, 600);
            stageStart = universe.Performance.Start();
            if (lastPlayerDecisionTick < 0 || now - lastPlayerDecisionTick >= interval)
            {
                lastPlayerDecisionTick = now;
                foreach (ShipController controller in tickBuffer)
                    if (controller is PlayerShipController player && player.OwnerId.key > 0)
                    {
                        ShipBase ship = ShipRegistry.ShipByIdentity(player.OwnerId);
                        if (ship.IsValid) player.DecideAutoCombat(ship);
                    }
            }
            universe.Performance.Record(PerformanceStage.ControlDecision, stageStart);
            stageStart = universe.Performance.Start();
            bool hasScatterTargets = universe.Scatter.HasCandidates;
            bool hasInterceptionTargets = false;
            // Publish the active player's sampled buttons before any automatic follower consumes them.
            manual?.TickCombat(ref hasInterceptionTargets, hasScatterTargets);
            foreach (ShipController controller in tickBuffer)
            {
                if (controller == manual) continue;
                controller.TickCombat(ref hasInterceptionTargets, hasScatterTargets);
                ShipBase ship = ShipRegistry.ShipByIdentity(controller.OwnerId);
                if (controller is NpcShipController && IsFleetAutomatic(ship)
                    && !universe.Autopilot.IsCombatOrbit(ship.Identity)
                    && universe.FleetMining.TryGetCollectionTarget(ship.Identity, out SpaceObject miningTarget))
                    controller.FireControl.TickFleetMining(ship, universe.FrameOf(ship.Map), miningTarget);
            }
            universe.Performance.RecordPointDefenseTargets(hasInterceptionTargets, hasScatterTargets);
            universe.Performance.Record(PerformanceStage.ControlCombat, stageStart);
            tickBuffer.Clear();
        }

        internal void NotifyGunnerAvailabilityChanged(Map map)
        {
            // A destroyed console removes the Ship tag, but its crew still need
            // a defense duty and its remaining weapons still produce events.
            if (map != null && !map.Disposed && map.IsPocketMap
                && universe.FrameOf(map) is MapSpaceObject)
                pendingGunnerMaps.Add(map);
        }

        internal static void NotifyGunnerChange(Map map) =>
            Current.Game?.GetComponent<UniverseManager>()?.Controls
                .NotifyGunnerAvailabilityChanged(map);

        private void ProcessGunnerEvents()
        {
            var maps = new List<Map>(pendingGunnerMaps);
            pendingGunnerMaps.Clear();
            foreach (Map map in maps)
            {
                if (map == null || map.Disposed) continue;
                var playerOwners = new HashSet<DriveSubject>();
                foreach (ShipBase ship in ShipRegistry.AllShipsOnMap(map))
                {
                    ShipController controller = For(ship);
                    if (controller == null || !controller.GunnersEnabled) continue;
                    if (ship.PlayerMayOperate) playerOwners.Add(ship.Identity);
                    else universe.Weapons.DispatchGunners(map, ship.Faction, ship.Identity);
                }
                if (playerOwners.Count > 0)
                    universe.Weapons.DispatchGunners(map, Faction.OfPlayer, playerOwners);
                EnsureNpcDefenders(map);
            }
        }

        private void EnsureNpcDefenders(Map map)
        {
            if (!(universe.FrameOf(map) is MapSpaceObject frame)) return;
            Faction fallbackFaction = null;
            bool hasValidShip = false;
            foreach (ShipBase ship in ShipRegistry.AllShipsOnMap(map))
            {
                hasValidShip = true;
                if (ship.Faction == null || ship.Faction == Faction.OfPlayer) continue;
                if (fallbackFaction != null && fallbackFaction != ship.Faction)
                { fallbackFaction = null; break; }
                fallbackFaction = ship.Faction;
            }
            fallbackFaction ??= frame.npcFaction ?? frame.faction;
            if (fallbackFaction == Faction.OfPlayer) fallbackFaction = null;
            if (fallbackFaction == null && frame.npcHadShip)
            {
                // Existing wrecks can have lost both their console and recorded
                // faction. Recover only an unambiguous hostile crew faction.
                foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
                {
                    if (pawn.Faction?.HostileTo(Faction.OfPlayer) != true) continue;
                    if (fallbackFaction != null && fallbackFaction != pawn.Faction)
                    { fallbackFaction = null; break; }
                    fallbackFaction = pawn.Faction;
                }
            }

            var groups = new Dictionary<DriveSubject, List<Pawn>>();
            foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (pawn?.Spawned != true || pawn.Downed || !pawn.RaceProps.Humanlike
                    || pawn.Faction?.HostileTo(Faction.OfPlayer) != true
                    || pawn.IsPrisonerOfColony || pawn.IsSlaveOfColony
                    || pawn.GetLord() != null || pawn.mindState?.duty != null
                    || pawn.CurJob?.playerForced == true || pawn.jobs.jobQueue.AnyPlayerForced
                    || SpaceWeaponManning.WeaponFor(pawn.CurJob) != null) continue;

                ShipBase ship = ShipRegistry.ShipOf(pawn);
                DriveSubject group;
                if (ship.IsValid)
                {
                    if (ship.Faction != pawn.Faction) continue;
                    group = ship.Identity;
                }
                else
                {
                    if (pawn.Faction != fallbackFaction
                        || hasValidShip && frame.npcFaction != pawn.Faction
                            && frame.faction != pawn.Faction) continue;
                    group = default;
                }
                if (!groups.TryGetValue(group, out List<Pawn> crew))
                    groups[group] = crew = new List<Pawn>();
                crew.Add(pawn);
            }
            foreach (var entry in groups)
            {
                List<Pawn> crew = entry.Value;
                Faction faction = crew[0].Faction;
                Lord existing = map.lordManager.lords.Find(lord => lord.faction == faction
                    && lord.LordJob is LordJob_NpcShipDefenders defenders && defenders.Ship == entry.Key);
                if (existing != null) existing.AddPawns(crew);
                else LordMaker.MakeNewLord(faction, new LordJob_NpcShipDefenders(entry.Key), map, crew);
                foreach (Pawn pawn in crew)
                    if (pawn.CurJob?.def == JobDefOf.EnterPortal
                        && pawn.CurJob.targetA.Thing is SoftDockPortal)
                        pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }
        }

        public bool AimActive => activeAimOwnerId.key > 0
            && controlSlots.TryGetValue(activeAimOwnerId, out ShipControlSlot slot)
            && slot.Player.AimActive;

        public bool AimActiveFor(ShipBase ship) => ship.IsValid && AimActive
            && activeAimOwnerId == ship.Identity;

        internal bool ManualAimOwner(DriveSubject ownerId) => activeAimOwnerId == ownerId && AimActive;

        public ShipFireControlMode FireControlModeFor(ShipBase ship) => ship.IsValid
            ? ship.EffectiveFireControlMode : ShipFireControlMode.Automatic;

        public ShipManualFireMode ManualFireModeFor(ShipBase ship) => ship.IsValid
            ? ship.Combat?.manualFireMode ?? ShipManualFireMode.Standard
            : ShipManualFireMode.Standard;

        public bool AimSessionOnFocusedMap
        {
            get
            {
                SyncManualAimSelection();
                return AimActive
                    && controlSlots[activeAimOwnerId].Player.AimSessionOnFocusedMap;
            }
        }

        private void SyncManualAimSelection()
        {
            Map map = universe.MainMap(Find.CurrentMap);
            ShipBase selected = map != null ? universe.Pilot.SelectedShipOnMap(map) : ShipBase.Invalid;
            DriveSubject wanted = universe.Pilot.CanPlayerControl(selected)
                && selected.Combat?.weaponsArmed == true
                && selected.EffectiveFireControlMode == ShipFireControlMode.Manual
                ? selected.Identity : default;
            if (wanted == activeAimOwnerId && (wanted.key == 0 || AimActive)) return;
            DriveSubject oldOwnerId = activeAimOwnerId;
            bool endedOldSession = false;
            if (oldOwnerId.key > 0 && controlSlots.TryGetValue(oldOwnerId, out ShipControlSlot old))
            {
                PlayerShipController previous = old.Player;
                ShipBase priorShip = ShipRegistry.ShipByIdentity(oldOwnerId);
                // 切走聚焦图时保留会话；同图改选或切回自动火控时结束。
                if (!priorShip.IsValid || priorShip.Map == map)
                {
                    previous.EndAim("selection changed");
                    endedOldSession = true;
                }
            }
            activeAimOwnerId = default;
            if (endedOldSession) ReleaseDebugControl(oldOwnerId);
            if (wanted.key == 0) return;
            PlayerShipController player = PlayerFor(selected, debugTakeover: true);
            if (player == null) return;
            if (!player.AimActive) player.BeginAim();
            activeAimOwnerId = wanted;
        }

        public void SetFireControlMode(ShipBase ship, ShipFireControlMode mode)
        {
            if (!ship.IsValid)
            {
                Messages.Message("DeltaV_PilotNeedShipFocus".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            PlayerShipController player = PlayerFor(ship, debugTakeover: true);
            if (player == null || !WeaponsArmed(ship) || !ship.SupportsFireControlMode(mode)) return;
            SetFireControlModeState(ship, mode, player);
        }

        private void SetFireControlModeState(ShipBase ship, ShipFireControlMode mode,
            PlayerShipController player = null)
        {
            if (ship?.IsValid != true || ship.Combat == null
                || !ship.SupportsFireControlMode(mode)) return;
            player ??= ship.PlayerMayOperate ? PlayerFor(ship, debugTakeover: true) : null;
            if (ship.Combat.fireControlMode != mode) universe.FleetPlanner.ClearManualLeader(ship.Identity);
            if (mode != ShipFireControlMode.Automatic && ship.Combat.fireControlMode == ShipFireControlMode.Automatic)
                ExistingFor(ship)?.FireControl.Clear();
            ship.Combat.fireControlMode = mode;
            if (ship.Combat.fireControlMode == ShipFireControlMode.Disabled)
            {
                player?.EndAim("fire control disabled");
                foreach (var weapon in ship.Weapons)
                {
                    ForgetWeaponTarget(weapon);
                    universe.Scatter.ReleaseAutomatic(weapon);
                }
            }
            SyncManualAimSelection();
            if (player != null && WeaponsArmed(ship)
                && ship.Combat.fireControlMode == ShipFireControlMode.Automatic)
                player.DecideAutoCombat(ship);
        }

        internal void SetAvoidFriendlyFire(ShipBase ship, bool enabled)
        {
            if (ship?.IsValid != true || ship.Combat == null
                || !universe.Pilot.CanPlayerControl(ship)) return;
            ship.Combat.avoidFriendlyFire = enabled;
        }

        public void SetManualFireMode(ShipBase ship, ShipManualFireMode mode)
        {
            if (!ship.IsValid || ship.Combat == null || !WeaponsArmed(ship)
                || !ship.SupportsFireControlMode(ShipFireControlMode.Manual)) return;
            ship.Combat.manualFireMode = mode;
            SetFireControlMode(ship, ShipFireControlMode.Manual);
        }

        public void ToggleFireControl(ShipBase ship)
        {
            if (!WeaponsArmed(ship)) return;
            int next = (int)ship.EffectiveFireControlMode;
            do { next = (next + 1) % 3; }
            while (!ship.SupportsFireControlMode((ShipFireControlMode)next));
            SetFireControlMode(ship, (ShipFireControlMode)next);
        }

        internal bool SelectPlayerAutoTask(ShipBase ship, PlayerAutoTaskKind task,
            PlayerNavigationTarget navigation = default, bool activate = true, SyncTarget sync = null,
            SoftDockTarget dock = null)
        {
            if (!ship.IsValid) return false;
            if (!ship.HasActiveRepresentation || !ship.CanDriveIn(universe.FrameOf(ship.Map)))
            {
                if (!ship.PlayerMayOperate || task is not (PlayerAutoTaskKind.Fleet or PlayerAutoTaskKind.Drift)) return false;
                ship.Control.controlMode = ShipControlMode.Automatic;
                if (task == PlayerAutoTaskKind.Fleet) ship.Combat.fireControlMode = ShipFireControlMode.Automatic;
                ReplaceTask(ship, task, navigation, sync, dock);
                return true;
            }
            For(ship);
            if (!controlSlots.TryGetValue(ship.Identity, out ShipControlSlot slot)) return false;
            PlayerShipController player = slot.Player;
            if (player.EntryBlockReason(PilotTarget.Of(ship)) != PilotEntryBlockReason.None
                || universe.HardDocking.IsActive(universe.FrameOf(ship.Map))) return false;
            if (universe.Pilot.PilotedTarget(universe).Identity == ship.Identity)
                universe.Pilot.Exit(universe, resumeAutoTask: false);
            ship.Control.controlMode = ShipControlMode.Automatic;
            player.ReplaceAutoTask(task, navigation, activate, sync, dock);
            if (task == PlayerAutoTaskKind.Fleet)
                ship.Combat.fireControlMode = ShipFireControlMode.Automatic;
            For(ship);
            return true;
        }

        internal void ReplaceTask(ShipBase ship, PlayerAutoTaskKind next, PlayerNavigationTarget navigation,
            SyncTarget sync, SoftDockTarget dock)
        {
            if (ship is PawnSpaceflightShip mech && mech.holder.boarding != null)
                universe.Boarders.Cancel(mech.holder);
            DriveSubject owner = ship.Identity;
            universe.Pilot.EndNavigationTargeting();
            switch (ship.Control.task)
            {
                case PlayerAutoTaskKind.Sync: universe.Approach.Release(universe, owner); break;
                case PlayerAutoTaskKind.SoftDock: universe.SoftDock.StopSteeringFor(owner); break;
                case PlayerAutoTaskKind.Combat: ExistingFor(ship)?.AutoManeuver.Clear(ship); break;
                case PlayerAutoTaskKind.Fleet:
                    ship.CancelFleetLaunch(universe);
                    universe.HardDocking.CancelFleetOrder(ship);
                    ship.FleetCommand.nodeFacts = null;
                    break;
            }
            universe.Autopilot.Detach(owner, "automatic task replaced");
            ship.Control.Select(next, navigation, sync, dock);
            ReconcileOwner(owner);
        }

        internal int EmitAimMarkers(SpaceObject frame, Map frameMap, ShellLayer layer, int baseSlot)
        {
            SyncManualAimSelection();
            if (!AimActive) return baseSlot;
            return controlSlots[activeAimOwnerId].Player
                .EmitAimMarkers(frame, frameMap, layer, baseSlot);
        }

        internal void ProcessAimInputEvent()
        {
            SyncManualAimSelection();
            if (AimActive) controlSlots[activeAimOwnerId].Player.ProcessAimInputEvent();
        }

        public bool WeaponsArmed(ShipBase ship) => ship.IsValid
            && ship.Combat?.weaponsArmed == true;

        internal void SetWeaponGroupMask(ShipBase ship, SpaceWeaponSalvoSet set, int mask)
        {
            if (ship?.IsValid != true || ship.Combat == null) return;
            int changed = ship.Combat.WeaponGroupMask(set) ^ mask;
            if (changed == 0) return;
            ship.Combat.SetWeaponGroupMask(set, mask);
            universe.Weapons.SyncShipPowerRequests(ship, set, changed);
        }

        public void ArmWeapons(ShipBase ship)
        {
            if (!ship.IsValid || PlayerFor(ship, debugTakeover: true) is not PlayerShipController player) return;
            if (ship.Combat.weaponsArmed) return;
            ship.Combat.weaponsArmed = true;
            universe.Weapons.SyncShipPowerRequests(ship);
            int manned = universe.Weapons.DispatchGunners(ship.Map, Faction.OfPlayer, ship.Identity);
            SyncManualAimSelection();
            if (ship.EffectiveFireControlMode == ShipFireControlMode.Automatic)
                player.DecideAutoCombat(ship);
            Messages.Message("DeltaV_WeaponsArmed".Translate(manned), MessageTypeDefOf.NeutralEvent, false);
        }

        public void ReassignGunners(ShipBase ship)
        {
            if (!WeaponsArmed(ship) || PlayerFor(ship) == null) return;
            var owner = new HashSet<DriveSubject> { ship.Identity };
            universe.Weapons.EndBattleStationJobs(ship.Map, Faction.OfPlayer, owner);
            int manned = universe.Weapons.DispatchGunners(ship.Map, Faction.OfPlayer, owner);
            Messages.Message("DeltaV_GunnersReassigned".Translate(manned), MessageTypeDefOf.NeutralEvent, false);
        }

        public void DisarmWeapons(ShipBase ship)
        {
            if (!ship.IsValid || PlayerFor(ship) is not PlayerShipController player) return;
            if (!ship.Combat.weaponsArmed) return;
            ship.Combat.weaponsArmed = false;
            player.EndAim("weapons disarmed");
            player.FireControl.Clear();
            player.AutoManeuver.Clear(ship);
            foreach (CompSpaceWeapon weapon in ship.Weapons)
            {
                ForgetWeaponTarget(weapon);
                universe.Scatter.ReleaseAutomatic(weapon);
                weapon.SyncPowerRequest();
            }
            int released = universe.Weapons.EndBattleStationJobs(ship.Map, Faction.OfPlayer,
                new HashSet<DriveSubject> { ship.Identity });
            SyncManualAimSelection();
            Messages.Message("DeltaV_WeaponsDisarmed".Translate(released), MessageTypeDefOf.NeutralEvent, false);
        }

    }
}
