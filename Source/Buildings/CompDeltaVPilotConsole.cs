using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public enum ShipFireControlMode : byte { Automatic, Manual, Disabled }
    public enum ShipManualFireMode : byte { Standard, PrecisionStrike }

    /// <summary>
    /// 飞船所处环境的持久模式。地面模式只保留结构身份，不建立 SpaceObject 或驾驶控制；
    /// 太空模式由真实零重力环境派生。Unknown 只用于旧存档和首次初始化。
    /// </summary>
    public enum ShipOperationalMode : byte { Unknown, Ground, Space }

    /// <summary>
    /// Delta-V 驾驶台（解耦架构 §3）：飞船身份与认领的锚点。
    ///
    /// 认领体系（主/备用，§3.2 已定）：
    /// - 每台驾驶台持久持有结构归属 ID（shipId）与 isMain 认领标志；
    /// - 无主台归属上新建台 → 自动认领成主台（形成飞船）；未占有域上建台 → 领新
    ///   结构 ID 并只认领脚下连通片；
    /// - 已有主台的归属上新建台 → 默认备用，不抢占；
    /// - 「设为主驾驶台」显式认领（原主台降为备用，新主台朝向定义船头）；
    /// - 「设为备用驾驶台」主动放弃认领（不自动选回，保证按钮真正解除控制）；
    /// - 主台被摧毁 → 同归属内同方向备用台按稳定 Thing ID 继任；无同向则结构成为
    ///   残骸，玩家可手动认领恢复为船。搬运造成的暂时 DeSpawn 不算损毁
    ///   （PostDestroy 不在 DeSpawn 路径上触发）。
    ///
    /// 本 Comp 及其子类定义驾驶台身份。Def 加载时给带 CompPilotConsole 或其子类的
    /// 建筑补齐，也支持在自定义建筑上显式挂载。
    /// </summary>
    public class CompProperties_DeltaVPilotConsole : CompProperties
    {
        public CompProperties_DeltaVPilotConsole()
        {
            compClass = typeof(CompDeltaVPilotConsole);
        }
    }

    public class CompDeltaVPilotConsole : ThingComp
    {
        public bool isPublicFacility;
        private UniverseManager Universe => Current.Game?.GetComponent<UniverseManager>();

        // ---- 身份与认领（持久事实）----

        /// <summary>
        /// 主台认领的结构 ID；副台同步脚下归属（0 = 未占有，-1 = 尚未初始化）。
        /// 与对象 ID 语义分离，不得反查对象。
        /// </summary>
        public int shipId = -1;

        /// <summary>是否为该归属的主驾驶台（认领事实；一归属至多一主台）。</summary>
        public bool isMain;

        /// <summary>最近一次完整落位后的环境模式；用于跨图时识别地面/太空转换。</summary>
        public ShipOperationalMode operationalMode;

        public ShipCombatState combat = new ShipCombatState();
        public FleetCommandState fleetCommand = new FleetCommandState();
        public ShipFireControlMode fireControlMode { get => combat.fireControlMode; set => combat.fireControlMode = value; }
        public int WeaponGroupMask(SpaceWeaponSalvoSet set) => combat.WeaponGroupMask(set);
        public void SetWeaponGroupMask(SpaceWeaponSalvoSet set, int mask)
        {
            if (isMain && Vessel.IsValid && Universe != null)
                Universe.Controls.SetWeaponGroupMask(Vessel, set, mask);
            else combat.SetWeaponGroupMask(set, mask);
        }

        public Ship Ship => isMain && shipId > 0 && parent.Spawned
            ? new Ship(shipId, parent.Map, this)
            : Ship.Invalid;

        private FoundationShip vessel;
        public IReadOnlyList<CompSpaceShield> Shields => Ship.IsValid && Vessel.StructuralState is { } structure
            ? structure.WholeFootprintShields : Array.Empty<CompSpaceShield>();
        public virtual ShipBase Vessel
        {
            get
            {
                Ship ship = Ship;
                if (!ship.IsValid) return ShipBase.Invalid;
                if (vessel == null || vessel.Identity.key != shipId)
                    vessel = new FoundationShip(ship);
                return vessel;
            }
        }

        private void TakeVesselFrom(CompDeltaVPilotConsole former)
        {
            operationalMode = former.operationalMode;
            fleetCommand = former.fleetCommand ?? new FleetCommandState();
            former.fleetCommand = new FleetCommandState();
            if (former.vessel == null) return;
            vessel = former.vessel;
            former.vessel = null;
            vessel.Reanchor(this);
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            bool newIdentity = shipId < 0;
            Map map = parent.Map;
            // 地面图不建立 SpaceObject，但驾驶台落在基架上时仍建立结构索引与归属组件。
            // 这也是地面 FoundationShip 身份的唯一 bootstrap，普通地面图不会被接管。
            if (map != null && SubstructureOwnership.HasFoundation(map, parent.Position))
            {
                SubstructureOwnership.For(map);
                Universe?.ShipStructure.For(map);
            }
            // Building.SpawnSetup 的结构通知晚于本回调，认领前先更新已有建筑索引。
            if (parent is Building building)
                SubstructureOwnership.TryGet(map)?.UpdateSpawnedBuilding(building);
            ClaimOnSpawn();
            if (isMain) RestampShipDomain();
            else SyncBackupIdentity();
            Universe?.ShipStructure.NotifyConsole(this);
            if (isMain)
            {
                UniverseManager universe = Universe;
                ShipBase ship = Vessel;
                universe?.Controls.For(ship);
                DriveSubject identity = ship.Identity;
                if (universe != null && identity.key > 0)
                    universe.QueueFrameAction(() => universe.Controls.ReconcileOwner(identity, map));
            }
            // 搬运中的旧身份必须等 PostSwapMap（全船均已 Spawn）再切换设备；新建主台及
            // 旧档 Unknown 可在这里初始化。首次进入太空保留 Def 的安全默认值。
            if (isMain && (newIdentity || operationalMode == ShipOperationalMode.Unknown))
                RefreshOperationalMode();
        }

        public override void PostSwapMap()
        {
            base.PostSwapMap();
            if (isMain) RefreshOperationalMode();
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            base.PostDeSpawn(map, mode);
            if (parent is Building building)
                SubstructureOwnership.TryGet(map)?.UpdateSpawnedBuilding(building);
            int ownerId = shipId;
            UniverseManager universe = Universe;
            if (isMain && ownerId > 0 && universe != null)
                universe.QueueFrameAction(() => universe.Controls.ReconcileOwner(ownerId, map));
        }

        /// <summary>
        /// 新建驾驶台的认领落位（§3.2 表格前三行）。仅对尚无身份的新台生效——搬运
        /// 重放/读档重生的台带原身份与认领，不得被重置。地面与太空共用 FoundationShip
        /// 身份，但地面不建立 SpaceObject；未落在基架上的驾驶台仍保持原版语义。
        /// </summary>
        private void ClaimOnSpawn()
        {
            UniverseManager universe = Universe;
            Map map = parent.Map;
            if (universe == null || map == null || shipId >= 0
                || !SubstructureOwnership.HasFoundation(map, parent.Position))
            {
                return;
            }
            SubstructureOwnership ownership = SubstructureOwnership.For(map);
            int domainOwner = ownership.OwnerAt(parent.Position);
            if (domainOwner > 0)
            {
                // 已有归属（残骸/已有船）：无主台则认领成船，有主台默认备用（不抢占）。
                shipId = domainOwner;
                isMain = !ShipRegistry.OwnershipHasMainConsole(map, domainOwner);
            }
            else
            {
                // 未占有域：领取新结构 ID，只认领脚下连通未占有片（§3.2 方案建议）。
                shipId = universe.AllocateOwnerId();
                isMain = true;
                ownership?.ClaimConnectedDomain(parent.Position, shipId);
                universe.NoteStructureName(shipId, "DeltaV_ShipDefaultName".Translate(shipId));
            }
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"pilot console spawned on structure #{shipId}; main={isMain} ({parent.Position})");
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            bool removedMain = isMain;
            // 主台损毁 → 同归属同方向备用台按稳定 Thing ID 继任（§3.2）；无同向则结构
            // 成为残骸（可手动认领恢复）。原版搬运走 DeSpawn（WillReplace），不进本路径。
            UniverseManager universe = Universe;
            if (universe != null && isMain && shipId > 0)
            {
                using var changes = universe.ShipStructure.BeginChanges();
                isMain = false;
                CompDeltaVPilotConsole successor = previousMap != null
                    ? FindSuccessor(previousMap, shipId, parent.Rotation)
                    : null;
                if (successor != null)
                {
                    successor.isMain = true;
                    successor.TakeVesselFrom(this);
                    successor.isPublicFacility = isPublicFacility;
                    universe.ShipStructure.NotifyConsole(successor);
                    DeltaVLog.Message(DeltaVLogModule.Core,
                        $"structure #{shipId}: main console destroyed; succeeded by same-facing console {successor.parent.thingIDNumber}");
                }
                else
                {
                    universe.Fleets.NotifyPermanentlyDestroyed(new DriveSubject(0, shipId), fleetCommand);
                    vessel?.StructureInstance.Release();
                    vessel = null;
                    DeltaVLog.Message(DeltaVLogModule.Core,
                        $"structure #{shipId}: main console destroyed with no same-facing backup; structure is now a wreck (claim a console to restore)");
                }
            }
            base.PostDestroy(mode, previousMap);
            universe?.Controls.ReconcileOwner(shipId, previousMap);
            if (removedMain) universe?.Missions.ShipChanged(new DriveSubject(0, shipId), consoleDestroyed: true);
        }

        /// <summary>同归属、同方向、非主台的候选中 Thing ID 最小者（确定性，不受遍历顺序影响）。</summary>
        private static CompDeltaVPilotConsole FindSuccessor(Map map, int ownerId, Rot4 direction)
        {
            CompDeltaVPilotConsole best = null;
            foreach (CompDeltaVPilotConsole console in ShipRegistry.ConsolesOnMap(map))
            {
                if (console == null || console.shipId != ownerId || console.isMain) continue;
                if (console.parent.Rotation != direction) continue;
                if (best == null || console.parent.thingIDNumber < best.parent.thingIDNumber)
                {
                    best = console;
                }
            }
            return best;
        }

        // ---- 主/备用切换（显式认领，§3.2）----

        private bool PlayerMayManage => parent.Spawned && parent.Faction == Faction.OfPlayer;

        /// <summary>副台没有独立认领；改划、搬运和读档后只同步当前位置，不反向盖章。</summary>
        internal void SyncBackupIdentity()
        {
            if (isMain || !parent.Spawned) return;
            shipId = SubstructureOwnership.TryGet(parent.Map)?.OwnerAt(parent.Position)
                ?? SubstructureOwnership.Unassigned;
        }

        public AcceptanceReport CanMakeMainConsole()
        {
            if (!PlayerMayManage) return false;
            Map map = parent.Map;
            if (Universe == null || !SubstructureOwnership.HasFoundation(map, parent.Position))
                return "DeltaV_ConsoleNeedsFoundation".Translate();
            int owner = SubstructureOwnership.TryGet(map)?.OwnerAt(parent.Position) ?? 0;
            CompDeltaVPilotConsole primary = ShipRegistry.MainConsoleForOwner(map, owner);
            if (primary != null && !primary.PlayerMayManage)
                return "DeltaV_ConsolePrimaryNotOwned".Translate();
            return true;
        }

        /// <summary>本台设为主驾驶台：认领脚下归属，原主台（若在）降为备用；朝向定义新船头。</summary>
        public void MakeMainConsole()
        {
            UniverseManager universe = Universe;
            Map map = parent.Map;
            AcceptanceReport permission = CanMakeMainConsole();
            if (!permission.Accepted)
            {
                if (!permission.Reason.NullOrEmpty())
                    Messages.Message(permission.Reason, MessageTypeDefOf.RejectInput, false);
                return;
            }
            SubstructureOwnership ownership = SubstructureOwnership.For(map);
            int target = ownership.OwnerAt(parent.Position);
            if (target <= 0)
            {
                // 未占有域上直接认领：领新 ID 并认领脚下连通片。
                target = universe.AllocateOwnerId();
                shipId = target;
                isMain = true;
                ownership.ClaimConnectedDomain(parent.Position, target);
                universe.NoteStructureName(target, "DeltaV_ShipDefaultName".Translate(target));
            }
            else
            {
                shipId = target;
            }
            using (universe.ShipStructure.BeginChanges())
            {
                foreach (CompDeltaVPilotConsole console in ShipRegistry.ConsolesOnMap(map))
                {
                    if (console == null || console == this || console.shipId != target || !console.isMain) continue;
                    TakeVesselFrom(console);
                    console.isMain = false;
                    universe.ShipStructure.NotifyConsole(console);
                }
                isMain = true;
                universe.ShipStructure.NotifyConsole(this);
            }
            universe.Controls.ReconcileOwner(shipId, parent.Map);
            RefreshOperationalMode();
            Messages.Message("DeltaV_ConsolePrimarySet".Translate(parent.LabelCap),
                MessageTypeDefOf.NeutralEvent, false);
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"structure #{target}: console {parent.thingIDNumber} claimed as main (bow redefined)");
        }

        /// <summary>主台主动降为备用（不自动选回自己或另一台，保证按钮真正解除控制）。</summary>
        public void MakeBackupConsole()
        {
            if (!PlayerMayManage || !isMain) return;
            int previousOwner = shipId;
            isMain = false;
            SyncBackupIdentity();
            Universe?.ShipStructure.NotifyConsole(this);
            Universe?.Controls.ReconcileOwner(previousOwner, parent.Map);
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"structure #{shipId}: main console demoted to backup by player");
        }

        // ---- 身份解析 ----

        /// <summary>
        /// 解析本结构的身份 ID：已有 shipId 直接返回；未 Spawned（随 Gravship 飞行中）或
        /// 无可认领域时经统一计数器新领并注册默认名。战略到达的落点盖章等管线使用。
        /// </summary>
        public int ShipIdentityId(UniverseManager universe)
        {
            if (shipId <= 0)
            {
                shipId = universe != null ? universe.AllocateOwnerId() : -1;
                universe?.NoteStructureName(shipId, "DeltaV_ShipDefaultName".Translate(shipId));
            }
            return shipId;
        }

        /// <summary>随船找身份驾驶台：实际主台优先；尚未认领的战略来船保留原版链接兜底。
        /// 返回的 comp 可在未 Spawned 状态下解析/领取身份。</summary>
        public static CompDeltaVPilotConsole IdentityConsoleOf(Gravship gravship)
        {
            CompDeltaVPilotConsole primary = gravship?.PilotConsole?.TryGetComp<CompDeltaVPilotConsole>();
            if (primary?.isMain == true)
            {
                return primary;
            }
            CompDeltaVPilotConsole fallback = primary;
            CompDeltaVPilotConsole main = null;
            if (gravship != null)
            {
                foreach (Thing thing in gravship.Things)
                {
                    CompDeltaVPilotConsole comp = thing.TryGetComp<CompDeltaVPilotConsole>();
                    if (comp == null || thing is not Building) continue;
                    if (comp.isMain && (main == null || thing.thingIDNumber < main.parent.thingIDNumber))
                        main = comp;
                    if (primary == null && (fallback == null || thing.thingIDNumber < fallback.parent.thingIDNumber))
                        fallback = comp;
                }
            }
            return main ?? fallback;
        }

        /// <summary>
        /// 驾驶台重生（降落放置 / 读档 / 模式切换后的重新 Spawn）即重盖章：从本台
        /// BFS 相连基架（谓词：基架 ∧ owner ∈ {本船 ID, 未占有}）全部盖为本船 ID。
        /// 异主域（独立结构 / 残骸）不可达，不会被吞并；漏盖章的降落自愈。
        /// </summary>
        private void RestampShipDomain()
        {
            UniverseManager universe = Universe;
            Map map = parent.Map;
            if (universe == null || map == null
                || !SubstructureOwnership.HasFoundation(map, parent.Position))
            {
                return;
            }
            int id = ShipIdentityId(universe);
            if (id <= 0)
            {
                return;
            }
            SubstructureOwnership.For(map).ClaimConnectedDomain(parent.Position, id);
        }

        /// <summary>
        /// 地图是否启用 Delta-V 结构归属。太空容器天然启用；地面仅在结构索引中确有
        /// 位于基架上的驾驶台时启用，避免普通地面图因只读查询偶然建索引后改变规则。
        /// </summary>
        internal static bool StructureIdentityEnabled(Map map)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (map == null || universe == null) return false;
            if (universe.FrameOf(map) != null) return true;
            ShipStructureIndex.MapView view = universe.ShipStructure.ExistingView(map);
            if (view == null) return false;
            foreach (CompDeltaVPilotConsole console in view.All.Consoles)
                if (console?.parent?.Spawned == true && console.parent.Map == map
                    && SubstructureOwnership.HasFoundation(map, console.parent.Position))
                    return true;
            return false;
        }

        /// <summary>在完整落位边界更新模式；模式边沿统一驱动可切换设备。</summary>
        private void RefreshOperationalMode()
        {
            UniverseManager universe = Universe;
            if (!isMain || !parent.Spawned || universe == null) return;
            ShipOperationalMode next = FreeFlightBootstrap.IsZeroGravity(universe, parent.Map)
                ? ShipOperationalMode.Space : ShipOperationalMode.Ground;
            ShipOperationalMode previous = operationalMode;
            operationalMode = next;
            bool changedEnvironment = previous != ShipOperationalMode.Unknown && previous != next;
            bool initializeGround = previous == ShipOperationalMode.Unknown
                && next == ShipOperationalMode.Ground;
            if (!changedEnvironment && !initializeGround) return;

            SpaceWeaponEngagementMode equipmentMode = next == ShipOperationalMode.Ground
                ? SpaceWeaponEngagementMode.Ground : SpaceWeaponEngagementMode.Space;
            foreach (CompSpaceWeapon weapon in Vessel.Weapons)
                weapon.SetEngagementMode(equipmentMode);
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"structure #{shipId}: operational mode {previous} -> {next}");
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Deep.Look(ref combat, "combat");
            Scribe_Deep.Look(ref fleetCommand, "fleetCommand");
            combat ??= new ShipCombatState();
            fleetCommand ??= new FleetCommandState();
            Scribe_Values.Look(ref shipId, "shipId", -1);
            Scribe_Values.Look(ref isMain, "isMain", false);
            Scribe_Values.Look(ref operationalMode, "operationalMode", ShipOperationalMode.Unknown);
            Scribe_Values.Look(ref isPublicFacility, "isPublicFacility", false);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            UniverseManager universe = Universe;
            if (universe == null || !PlayerMayManage)
            {
                yield break;
            }
            Ship ship = Ship;
            if (ship.IsValid)
            {
                // 主台专属：改名与主动降级。驾驶切换/认领入口统一在 ShipStatusPanel，
                // gizmo 只保留侧边栏没有的功能（2026-09-27 双入口收敛定案）。
                yield return NewAction("DeltaV_ConsoleGizmoRename".Translate(), TexButton.Rename,
                    () => Find.WindowStack.Add(new Dialog_RenameStructure(
                        universe.LabelForOwner(ship.ownerId),
                        name => universe.RenameStructure(ship.ownerId, name))));
                yield return NewAction("DeltaV_ConsoleGizmoMakeBackup".Translate(),
                    // 1.6 无 UI/Commands/Cancel；原版取消图标在 Designators 下（TexCommand:41）。
                    ContentFinder<Texture2D>.Get("UI/Designators/Cancel"),
                    () => MakeBackupConsole(),
                    "DeltaV_ConsoleGizmoBackupTip".Translate());
            }

            if (!isMain)
            {
                Command_Action primary = NewAction("DeltaV_ConsoleGizmoMakePrimary".Translate(), TexCommand.Install,
                    () => MakeMainConsole(),
                    "DeltaV_ConsoleGizmoPrimaryTip".Translate());
                AcceptanceReport permission = CanMakeMainConsole();
                if (!permission.Accepted) primary.Disable(permission.Reason);
                yield return primary;
            }
        }

        public override string CompInspectStringExtra() => isPublicFacility
            ? "DeltaV_PublicFacility_Inspect".Translate().ToString() : null;

        private static Command_Action NewAction(string label, Texture2D icon, System.Action action, string tip = null)
        {
            return new Command_Action
            {
                defaultLabel = label,
                defaultDesc = tip ?? label,
                icon = icon,
                action = action,
                hotKey = null
            };
        }
    }

    /// <summary>
    /// 结构改名窗（原版 Dialog_Rename 是抽象泛型类，无法直接用于裸字符串；此处按其
    /// 交互形态自实现：文本框 + 回车/确认提交，forcePause）。改名唯一出口 =
    /// UniverseManager.RenameStructure（归属名 = 船名，同步本船引擎 RenamableLabel）。
    /// </summary>
    internal sealed class Dialog_RenameStructure : Window
    {
        private string name;
        private readonly Action<string> onConfirm;

        public override Vector2 InitialSize => new Vector2(420f, 150f);

        public Dialog_RenameStructure(string initial, Action<string> onConfirm)
        {
            name = initial ?? "";
            this.onConfirm = onConfirm;
            forcePause = true;
            doCloseX = true;
            absorbInputAroundWindow = true;
            closeOnAccept = false;
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 32f), "DeltaV_RenameTitle".Translate());
            Text.Font = GameFont.Small;
            string renamed = Widgets.TextField(new Rect(0f, 40f, inRect.width, 32f), name);
            if (renamed.Length <= 28)
            {
                name = renamed;
            }
            bool committed = Widgets.ButtonText(
                new Rect(inRect.width / 2f - 60f, inRect.height - 36f, 120f, 32f), "OK".Translate());
            if (committed && Event.current.type == EventType.Used)
            {
                // 按钮消费了点击事件时回车不会同时触发；避免双重提交。
                committed = true;
            }
            if (committed
                || (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return))
            {
                onConfirm(name.Trim());
                Close();
            }
        }
    }
}
