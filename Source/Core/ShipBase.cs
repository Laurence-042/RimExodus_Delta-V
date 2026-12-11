using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>所有飞船的共同事实与能力；结构布局由并列实现提供，运动属于 SpaceObject。</summary>
    public abstract class ShipBase
    {
        public static readonly ShipBase Invalid = new FoundationShip(Ship.Invalid);
        public abstract bool IsValid { get; }
        /// <summary>
        /// Whether this live identity currently has a physical spaceflight representation.
        /// Parked personnel keep their identity but do not enter control, combat, collision or physics.
        /// </summary>
        public virtual bool HasActiveRepresentation => IsValid;
        public abstract Map Map { get; }
        public abstract DriveSubject Identity { get; }
        public abstract Thing Anchor { get; }
        private ShipStructure structuralState;
        internal ShipStructure StructureInstance => structuralState ??= new ShipStructure(this);

        internal ShipStructure StructuralState
        {
            get
            {
                if (!IsValid) return null;
                ShipStructure state = StructureInstance;
                if (state.Map != Map)
                    Current.Game?.GetComponent<UniverseManager>()?.ShipStructure.BindIdentity(this);
                return state;
            }
        }
        public abstract float FrameAngle { get; }
        public abstract Vector2 HullCenter { get; }
        public abstract IEnumerable<IntVec3> HullCells { get; }
        public abstract Faction Faction { get; }
        public virtual bool IsPublicFacility => false;
        internal PlayerAccessLevel PlayerAccessLevel => PlayerAccess.For(this);
        public bool PlayerMayOperate => IsValid && PlayerAccess.CanOperate(PlayerAccessLevel);
        public abstract string Label { get; }
        public abstract ShipDerivedState State { get; }
        private ShipControlState control;
        private ShipCombatState combat;
        private FleetCommandState fleetCommand;
        public ShipControlState Control => control ??= new ShipControlState();
        public ShipCombatState Combat => combat ??= new ShipCombatState
        {
            weaponsArmed = IsPersonnel,
            fireControlMode = DefaultFireControlMode
        };
        public FleetCommandState FleetCommand => fleetCommand ??= new FleetCommandState();

        internal void ExposeShipData()
        {
            Scribe_Deep.Look(ref control, "control");
            Scribe_Deep.Look(ref combat, "combat");
            Scribe_Deep.Look(ref fleetCommand, "fleetCommand");
            // Authored prefabs store strategy beside the combat node on their Thing anchor.
            if (combat != null || Scribe.mode == LoadSaveMode.LoadingVars
                && Scribe.loader.curXmlParent["combatStrategy"] != null)
                Combat.ExposeStrategy();
        }
        internal virtual bool HasCombatWeapon => Weapons.Any(w => w.SpaceModeEnabled
            && !w.WeaponProps.manualOnly && w.parent.Spawned && !w.parent.Destroyed);
        internal SpaceObjectTag AutoTargetRole => IsPersonnel ? SpaceObjectTag.Personnel
            : this is ShuttleShip ? SpaceObjectTag.Shuttle : SpaceObjectTag.Foundation;
        internal virtual bool CanAutoAttack(ShipBase target) => Weapons.Any(w => w.SpaceModeEnabled
            && !w.WeaponProps.manualOnly && w.GroupActive && w.Accepts(target));
        internal virtual bool CanTargetInCombat(ShipBase target, SpaceObject container) =>
            SpaceObject.IsVesselRole(target.RolesIn(container)) || target.IsPersonnel && target.CanDriveIn(container);

        /// <summary>
        /// 一次交战请求：目标由调用方（主舰指派／自主采集）给出，执行器只负责获得目标并执行。
        /// allowBoarding 只对人员执行器生效；allowManeuver=false 时保留调用方已有的机动。
        /// </summary>
        internal readonly struct EngageRequest
        {
            internal readonly CombatTarget assigned;
            internal readonly bool allowBoarding, allowManeuver, playerInitiated, ordered;
            internal readonly (Vector3 center, float radius)? preferredRange;
            internal readonly FleetPlanner.AttackMember fleetAttack;

            internal EngageRequest(CombatTarget assigned = default, bool allowBoarding = true,
                bool allowManeuver = true, bool playerInitiated = false,
                (Vector3 center, float radius)? preferredRange = null,
                FleetPlanner.AttackMember fleetAttack = null, bool ordered = false)
            {
                this.assigned = assigned; this.allowBoarding = allowBoarding;
                this.allowManeuver = allowManeuver; this.playerInitiated = playerInitiated;
                this.preferredRange = preferredRange; this.fleetAttack = fleetAttack;
                this.ordered = ordered;
            }
        }

        /// <summary>
        /// 统一交战入口：追击语义由状态机节点或 NPC 基线提供，目标按调用方指派或自主采集，
        /// 动作按船型执行（基架/穿梭机火控，人员覆写为登舰优先）。
        /// </summary>
        internal virtual bool TryEngage(UniverseManager universe, ShipController controller,
            SpaceObject own, bool pursue, in EngageRequest request)
        {
            if (!pursue || !IsValid || universe == null || controller == null || own == null) return false;
            CombatTarget target;
            if (request.assigned.HasLock && request.assigned.Ship != Identity)
            {
                if (request.ordered) controller.FireControl.AdoptFleetTarget(request.assigned);
                else controller.FireControl.SetAutonomousTarget(request.assigned);
                target = request.assigned;
            }
            else
            {
                controller.FireControl.Decide(this, own);
                target = controller.FireControl.Target;
            }
            if (!target.HasLock) return false;
            if (request.allowManeuver)
                controller.AutoManeuver.Decide(this, own, target, request.allowBoarding,
                    request.playerInitiated, request.preferredRange, request.fleetAttack);
            return true;
        }

        public abstract bool CanDriveIn(SpaceObject container);
        public abstract bool Contains(Thing thing);
        /// <summary>数值布局使用容器 Map 的局部坐标；物理报告重建与出力前能力复核共用。</summary>
        public abstract IEnumerable<ShipPhysics.Thruster> BuildThrusters();
        /// <summary>非建筑船体的数值推进器布局；由共同结构缓存持有。</summary>
        internal virtual IEnumerable<ShipPhysics.Thruster> CreateVirtualThrusters() =>
            System.Array.Empty<ShipPhysics.Thruster>();
        private SpaceCollision.WeaponView weaponView;
        public IEnumerable<CompSpaceWeapon> Weapons => weaponView.Read(this);
        internal IEnumerable<CompSpaceWeapon> ReadProvidedWeapons() => CollectWeapons();
        protected abstract IEnumerable<CompSpaceWeapon> CollectWeapons();
        /// <summary>包含 Empty 格，以明确船体负责的区域；求交仍由 SpaceCollision 执行。</summary>
        public abstract IEnumerable<SpaceCollisionCell> CollisionCells { get; }
        /// <summary>船体贡献的对象类别角色：Ship 总标识加子类（Foundation／Shuttle／Personnel）；容器缓存结果供索敌快速过滤。</summary>
        public abstract SpaceObjectTag RolesIn(SpaceObject container);
        public abstract ShipTransferSpec Transfer { get; }
        /// <summary>是否随船搬运脚印内的地面物品；内部货舱始终随所属建筑。</summary>
        public virtual bool MoveColocatedItems => true;
        public virtual AcceptanceReport CheckDeparture()
        {
            if (!IsValid || !BuildThrusters().Any(t => t.operational && t.thrust > 0f))
                return "DeltaV_LaunchFailNoThruster".Translate();
            if (HullCells.Any(c => Map.roofGrid.RoofAt(c)?.isNatural == true))
                return "CommandLaunchGroupFailUnderRoof".Translate();
            return true;
        }
        internal virtual void RequestFleetLaunch(UniverseManager universe, FleetEventEnvelope cause) { }
        internal virtual void CancelFleetLaunch(UniverseManager universe) { }
        // True reserves the command for this vessel, including while its destination is unavailable.
        internal virtual bool TakeImmediateDockOrder(UniverseManager universe, ShipController controller) => false;
        internal virtual void CancelImmediateDockOrder(UniverseManager universe) { }

        internal void FleetLaunchBlocked(UniverseManager universe, FleetEventEnvelope cause, string detail)
            => universe.FleetEvents.Publish(FleetEventKind.ExecutionBlocked, Identity, cause.subject,
                detail: detail, traceId: cause.traceId, causeEventId: cause.eventId);
        public virtual bool CanBoard => false;
        internal virtual IHardDockingExecutor HardDockingExecutor => null;
        internal virtual bool TryResolveFleetDock(UniverseManager universe, SpaceObject target,
            Vector2 point, out HardDockingDestination destination)
        {
            destination = default;
            return HardDockingExecutor?.TryResolveTarget(target, point, out destination) == true;
        }
        public virtual bool IsPersonnel => false;
        internal virtual bool SynchronizesFleetAim => true;
        public virtual bool RequiresHeadingAlignment => true;
        public virtual bool RequiresAngularVelocityMatch => true;
        public virtual bool MatchDockingPointVelocity => false;
        public virtual bool AllowsAngularMotion => true;
        public virtual bool UsesCameraInput => false;
        /// <summary>Whether the player may disable hull avoidance for deliberate contact.</summary>
        public virtual bool CanDisableCollisionAvoidance => true;
        public virtual int FlightMapMargin => ShipPocketMapFactory.StructureMargin;
        public virtual bool ReserveRotationBounds => false;
        public virtual bool HasGunnerStations => true;
        public virtual ShipFireControlMode DefaultFireControlMode => ShipFireControlMode.Automatic;
        public virtual bool SupportsFireControlMode(ShipFireControlMode mode) => true;
        public ShipFireControlMode EffectiveFireControlMode => Combat != null && SupportsFireControlMode(Combat.fireControlMode)
            ? Combat.fireControlMode : DefaultFireControlMode;
        public virtual ShipAimHandler CreateAimHandler(UniverseManager universe) => new ShipAimHandler(universe, this);
        /// <summary>Representation-specific state refreshed by an accepted manual aim sample.</summary>
        internal virtual void NotifyManualAim(Vector2 mapPoint) { }
        /// <summary>
        /// Representation-specific fire that is not a synthetic CompSpaceWeapon.
        /// Ordinary ships do nothing; their volley remains entirely in ShipFireControl.
        /// </summary>
        internal virtual void HandleVolley(UniverseManager universe, SpaceObject container,
            ShipVolleyIntent intent) { }
        /// <summary>Representation-specific side effects of entering player manual control.</summary>
        public virtual void NotifyManualControlEntered() { }
        internal virtual void NotifyLaunched() { }
        public virtual void NotifyLanded() { }

        // 船体是面板的共同入口；玩家可管理的船即使由 NPC 入口执行自动任务，
        // 面板仍使用玩家入口提供配置和接管操作。
        private ShipController PanelController => IsValid
            ? Current.Game?.GetComponent<UniverseManager>()?.Controls.PanelFor(this) : null;
        internal void CollectPanelActions(List<PilotPanelAction> actions) =>
            PanelController?.CollectPanelActions(PilotTarget.Of(this), actions);
        internal void CollectCombatPanelActions(List<PilotPanelAction> actions) =>
            PanelController?.CollectCombatPanelActions(this, actions);
        internal void CollectHeadingPanelActions(List<HeadingPanelAction> actions) =>
            PanelController?.CollectHeadingPanelActions(this, actions);
        /// <summary>侧栏操控区根控件；默认组合由基架船提供，具体船型选择自己的组合。</summary>
        internal virtual IShipControlPanel CreateControlPanel() => new FoundationShipControlPanel(this);
    }

    /// <summary>船体提供的 Gravship 搬运参数；捕获、预览和放置仍使用同一条链。</summary>
    public readonly struct ShipTransferSpec
    {
        public readonly Building console, body;
        public readonly Pawn pawn;
        public readonly int ownerId;
        public readonly bool includeTerrain;
        public ShipTransferSpec(Building console, Building body, int ownerId,
            bool includeTerrain, Pawn pawn = null)
        {
            this.console = console;
            this.body = body;
            this.ownerId = ownerId;
            this.includeTerrain = includeTerrain;
            this.pawn = pawn;
        }
    }

    /// <summary>驾驶台认领的基架域；Ship 仅为现有结构查询快照。</summary>
    public class FoundationShip : ShipBase
    {

        private CompDeltaVPilotConsole console;
        private readonly int originalOwnerId;
        private int OwnerId => console?.shipId ?? originalOwnerId;
        public Ship Structure => new Ship(OwnerId, console?.parent is { Spawned: true } parent
            ? parent.Map : null, console);
        private SpaceObject checkedContainer;
        private int hostVersion = -1;
        private bool hasSeparateHost;
        public FoundationShip(Ship structure)
        {
            console = structure.console;
            originalOwnerId = structure.ownerId;
        }

        internal void Reanchor(CompDeltaVPilotConsole next)
        {
            console = next;
            hostVersion = -1;
            checkedContainer = null;
        }
        public override bool IsValid => Structure.IsValid;
        public override Map Map => Structure.map;
        public override DriveSubject Identity => new DriveSubject(0, OwnerId);
        public override Thing Anchor => console?.parent;
        public override float FrameAngle => ShipRegistry.LocalFrameAngle(Structure);
        public override Vector2 HullCenter => ShipRegistry.HullCenter(Structure);
        public override IEnumerable<IntVec3> HullCells => ShipRegistry.ControlDomain(Structure);
        public override Faction Faction => ShipRegistry.FactionOf(Structure);
        public override bool IsPublicFacility => Structure.console?.isPublicFacility == true;
        public override string Label => Current.Game?.GetComponent<UniverseManager>()?.LabelForOwner(Identity.key) ?? "";
        public override ShipDerivedState State => ShipRegistry.StateOf(Structure);
        public override bool CanDriveIn(SpaceObject container) => IsValid && container?.map == Map;
        internal bool RequiresSeparatePocket(SpaceObject container, FoundationTopologyService topology)
        {
            int version = ShipStructureIndex.ReadRevision(Map, ShipStructureAspect.Foundation | ShipStructureAspect.Ownership
                | ShipStructureAspect.Membership | ShipStructureAspect.Footprint | ShipStructureAspect.Terrain
                | ShipStructureAspect.Primary | ShipStructureAspect.Representation);
            if (checkedContainer != container || hostVersion != version)
            {
                hasSeparateHost = ShipRegistry.HasSeparateHost(Structure, container, topology);
                hostVersion = version;
                checkedContainer = container;
            }
            return hasSeparateHost;
        }
        public override bool Contains(Thing thing) => ShipRegistry.Contains(Structure, thing);
        public override IEnumerable<ShipPhysics.Thruster> BuildThrusters()
        {
            if (!IsValid) yield break;
            ShipStructure state = StructuralState;
            foreach (Building thing in state.Thrusters)
                yield return ShipPhysics.InstalledThruster(state, thing);
        }
        protected override IEnumerable<CompSpaceWeapon> CollectWeapons() => IsValid
            ? ShipRegistry.MapsOf(Map).SelectMany(SpaceWeaponService.WeaponsRegisteredOrMapped)
                .Where(w => w.OwnerShip.Identity == Identity)
            : Enumerable.Empty<CompSpaceWeapon>();
        public override IEnumerable<SpaceCollisionCell> CollisionCells =>
            SpaceStructureRules.CollisionCells(Map, HullCells);
        public override ShipTransferSpec Transfer => new ShipTransferSpec(
            Anchor as Building, null, Structure.ownerId, true);
        public override SpaceObjectTag RolesIn(SpaceObject container) => SpaceObjectTag.Ship | SpaceObjectTag.Foundation;
    }

    /// <summary>单建筑船；原版 transporter 与 launchable 仍由 CompSpaceShuttle 适配。</summary>
    public class ShuttleShip : ShipBase
    {
        public readonly CompSpaceShuttle Hull;
        private Map driveMap;
        private int driveVersion = -1;
        private bool independentHull;
        public ShuttleShip(CompSpaceShuttle hull) { Hull = hull; }
        internal override IShipControlPanel CreateControlPanel() => new ShuttleShipControlPanel(this);
        internal override bool SynchronizesFleetAim => Hull.SynchronizesFleetAim;
        public override bool IsValid => Hull.parent is Building && Hull.parent.Spawned
            && !Hull.parent.Destroyed && Map?.Disposed == false;
        public override Map Map => Hull.parent.Map;
        public override DriveSubject Identity => new DriveSubject(0, Hull.parent.thingIDNumber, true);
        public override Thing Anchor => Hull.parent;
        public override float FrameAngle => ShipOrientation.AngleFromRot4(Anchor.Rotation);
        public override Vector2 HullCenter => SpaceTransform.BoundsCenterOfCells(HullCells);
        public override IEnumerable<IntVec3> HullCells => Anchor.OccupiedRect().Cells;
        public override Faction Faction => Anchor.Faction;
        public override string Label => Anchor.LabelCap;
        public override ShipDerivedState State => Current.Game?.GetComponent<UniverseManager>()?.FrameOf(Map)?.IsWorksite != true
            && CanDriveIn(Current.Game?.GetComponent<UniverseManager>()?.FrameOf(Map))
            ? ShipDerivedState.FreeFlight : ShipDerivedState.Docked;
        public override bool CanDriveIn(SpaceObject container)
        {
            if (!IsValid || container?.map != Map || Map.Parent is not ShipPocketParent_DeltaV) return false;
            int revision = ShipStructureIndex.ReadRevision(Map, ShipStructureAspect.Foundation | ShipStructureAspect.Membership
                | ShipStructureAspect.Footprint | ShipStructureAspect.Terrain | ShipStructureAspect.Representation);
            if (driveMap != Map || driveVersion != revision)
            {
                driveMap = Map;
                driveVersion = revision;
                var topology = Current.Game.GetComponent<UniverseManager>().FoundationTopology;
                independentHull = topology.DomainCount(Map) == 0
                    && SubstructureOwnership.For(Map).SpawnedBuildingCount == 1
                    && !HullCells.Any(c => Map.terrainGrid.BaseTerrainAt(c) is TerrainDef terrain
                        && terrain != TerrainDefOf.Space);
            }
            return independentHull;
        }
        public override bool Contains(Thing thing) => IsValid && thing == Anchor;
        public override IEnumerable<ShipPhysics.Thruster> BuildThrusters()
        {
            foreach (var thruster in StructuralState?.VirtualThrusters ?? System.Array.Empty<ShipPhysics.Thruster>())
                yield return thruster.NominalSnapshot();
        }

        internal override IEnumerable<ShipPhysics.Thruster> CreateVirtualThrusters()
        {
            if (!IsValid) yield break;
            Vector2 center = HullCenter - SpaceTransform.ShipLocalOrigin(Map);
            IReadOnlyList<ShuttleThrusterConfig> layout = Hull.ThrusterLayout;
            if (layout == null) yield break;
            foreach (ShuttleThrusterConfig configured in layout)
            {
                if (configured == null || configured.force.sqrMagnitude <= 1e-6f) continue;
                Vector2 force = SpaceTransform.Rotate(configured.force, FrameAngle);
                yield return new ShipPhysics.Thruster
                {
                    localPos = center + SpaceTransform.Rotate(configured.position, FrameAngle),
                    dir = force.normalized, thrust = force.magnitude, operational = true,
                    shuttle = Hull, baseThrust = force.magnitude,
                    boostable = configured.force.x > 0f && Mathf.Abs(configured.force.y) < 0.001f,
                    visuals = configured.visuals ?? Hull.ShuttleProps.exhaust,
                    normalVisuals = configured.visuals ?? Hull.ShuttleProps.exhaust
                };
            }
        }
        // 默认 Def 没有武器；追加 Comp 的扩展仍进入同一武器事务。
        protected override IEnumerable<CompSpaceWeapon> CollectWeapons() => IsValid
            ? CompSpaceWeapon.On(Hull.parent) : Enumerable.Empty<CompSpaceWeapon>();
        public override IEnumerable<SpaceCollisionCell> CollisionCells =>
            SpaceStructureRules.CollisionCells(Map, HullCells);
        public override SpaceObjectTag RolesIn(SpaceObject container) => SpaceObjectTag.Ship | SpaceObjectTag.Shuttle;
        public override ShipTransferSpec Transfer => new ShipTransferSpec(null, Anchor as Building, 0, false);
        public override bool MoveColocatedItems => false;
        public override AcceptanceReport CheckDeparture()
        {
            if (CanDriveIn(Hull.Container)) return AcceptanceReport.WasRejected;
            AcceptanceReport report = base.CheckDeparture();
            if (!report) return report;
            report = Hull.Launchable?.CanLaunch() ?? AcceptanceReport.WasRejected;
            if (!report) return report;
            // 原版只检查根格；多格艇的整片脚印也必须可穿过屋顶。
            if (HullCells.Any(c => Map.roofGrid.Roofed(c) && !MoonPoolUtility.IsMoonPoolAt(Map, c)))
                return "CommandLaunchGroupFailUnderRoof".Translate();
            return true;
        }
        internal override void RequestFleetLaunch(UniverseManager universe, FleetEventEnvelope cause)
        {
            if (Anchor is not Building body || CanDriveIn(universe.FrameOf(Map))) return;
            if (!universe.FleetDrones.Request(new ShuttleDeploymentHost(universe, body, cause)))
                FleetLaunchBlocked(universe, cause, "shuttle launch request already queued");
        }

        internal override void CancelFleetLaunch(UniverseManager universe)
        {
            universe.FleetDrones.Cancel(Identity);
            universe.ShipTransitions.CancelDeparture(Identity);
        }
        public override bool CanBoard => Hull.CanBoard;
        internal override IHardDockingExecutor HardDockingExecutor => Hull;
        internal override bool TryResolveFleetDock(UniverseManager universe, SpaceObject target,
            Vector2 point, out HardDockingDestination destination)
        {
            if (target?.map == null || target.HostileTo(Faction))
                return base.TryResolveFleetDock(universe, target, point, out destination);
            var plan = universe?.Shuttles.FindNearestDockingPlan(PilotTarget.Of(this), target, point);
            destination = plan == null ? default : new HardDockingDestination(
                plan.landingCell, plan, HardDockingCompletion.Arrival);
            return plan != null;
        }
        internal override void NotifyLaunched()
        {
            SpaceShuttleService.StartLaunchCooldown(Hull.Launchable);
            Messages.Message("DeltaV_ShuttleLaunched".Translate(Label), MessageTypeDefOf.PositiveEvent, false);
        }
        public override void NotifyLanded()
        {
            Hull.intrusionDriveActive = false;
            SpaceShuttleService.StartLaunchCooldown(Hull.parent.TryGetComp<CompLaunchable>());
        }
    }

    internal sealed class ShipCombatOrder : IExposable
    {
        private DriveSubjectKind kind;
        private int key, systemId;
        public ShipCombatOrder() { }
        internal ShipCombatOrder(CombatTarget target)
        {
            kind = target.Ship.kind;
            key = target.Ship.key;
            systemId = target.SystemId;
        }
        internal CombatTarget Target => CombatTarget.ForShip(new DriveSubject(0, key, kind), systemId);
        public void ExposeData()
        {
            Scribe_Values.Look(ref kind, "kind");
            Scribe_Values.Look(ref key, "key");
            Scribe_Values.Look(ref systemId, "systemId");
        }
    }

    /// <summary>火控与武器组的唯一持久模型，由船体身份锚保存。</summary>
    public sealed class ShipCombatState : IExposable
    {
        private const int AllWeaponGroups = (1 << 6) - 1;

        internal CombatStrategy strategy = new CombatStrategy();
        internal ShipCombatOrder orderedTarget;
        internal List<ShipCombatOrder> orderedParts = new List<ShipCombatOrder>();
        internal string lastManeuverReason, lastFireReason, lastTargetReason, lastNpcReason;
        internal CombatSelectionTrace lastManeuverSelection;
        internal int lastNpcDecisionTick = -1;

        internal void Replace(CombatStrategy replacement)
        {
            replacement.Validate();
            strategy = replacement.Copy();
            lastManeuverReason = lastFireReason = lastTargetReason = lastNpcReason = null;
            lastManeuverSelection = null;
            lastNpcDecisionTick = -1;
        }

        internal float initialThrust, initialFirepower, initialHullHp;
        internal int initialMainConsoleId;
        internal bool retreating;
        internal void ExposeStrategy()
        {
            Scribe_Deep.Look(ref strategy, "combatStrategy");
            strategy ??= new CombatStrategy();
            Scribe_Values.Look(ref initialThrust, "combatInitialThrust");
            Scribe_Values.Look(ref initialFirepower, "combatInitialFirepower");
            Scribe_Values.Look(ref initialHullHp, "combatInitialHullHp");
            Scribe_Values.Look(ref initialMainConsoleId, "combatInitialMainConsoleId");
            Scribe_Values.Look(ref retreating, "combatRetreating");
        }

        public bool weaponsArmed;
        public bool avoidFriendlyFire = true;
        public ShipFireControlMode fireControlMode = ShipFireControlMode.Automatic;
        public ShipManualFireMode manualFireMode = ShipManualFireMode.Standard;
        public int weaponGroupsMain = AllWeaponGroups, weaponGroupsSecondary = AllWeaponGroups;
        public int WeaponGroupMask(SpaceWeaponSalvoSet set) =>
            set == SpaceWeaponSalvoSet.Main ? weaponGroupsMain : weaponGroupsSecondary;
        public void SetWeaponGroupMask(SpaceWeaponSalvoSet set, int mask)
        {
            if (set == SpaceWeaponSalvoSet.Main) weaponGroupsMain = mask;
            else weaponGroupsSecondary = mask;
        }
        public void ExposeData()
        {
            Scribe_Deep.Look(ref orderedTarget, "orderedTarget");
            Scribe_Collections.Look(ref orderedParts, "orderedParts", LookMode.Deep);
            orderedParts ??= new List<ShipCombatOrder>();
            Scribe_Values.Look(ref weaponsArmed, "weaponsArmed", false);
            Scribe_Values.Look(ref avoidFriendlyFire, "avoidFriendlyFire", true);
            Scribe_Values.Look(ref fireControlMode, "fireControlMode", ShipFireControlMode.Automatic);
            Scribe_Values.Look(ref manualFireMode, "manualFireMode", ShipManualFireMode.Standard);
            Scribe_Values.Look(ref weaponGroupsMain, "weaponGroupsMain", AllWeaponGroups);
            Scribe_Values.Look(ref weaponGroupsSecondary, "weaponGroupsSecondary", AllWeaponGroups);
        }
    }
}
