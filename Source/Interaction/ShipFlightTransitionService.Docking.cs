using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>唯一 Gravship 搬运链、真实出力前分离、原版战略发射适配与源图善后。</summary>
    internal sealed partial class ShipFlightTransitionService
    {
        public bool FreeFlightTransitionPending()
        {
            return HasLandedTargetAwaitingCleanup;
        }

        internal AcceptanceReport CanDepart(ShipBase ship)
        {
            if (ship?.IsValid == true && pendingDepartures.ContainsKey(ship.Identity))
                return "DeltaV_DockFailBusy".Translate();
            return CheckDeparture(ship);
        }

        private AcceptanceReport CheckDeparture(ShipBase ship)
        {
            if (ship?.IsValid != true || ship.IsPersonnel || universe.FrameOf(ship.Map) is not SpaceObject frame)
                return "DeltaV_DockFailHostMap".Translate();
            if (!FreeFlightBootstrap.IsZeroGravity(universe, ship.Map))
                return "DeltaV_PilotGravityRestricted".Translate();
            if (frame.projectileRoleOverride || FreeFlightTransitionPending()
                || universe.Approach.PlanFor(ship.Identity) != null || !ship.Identity.shuttle && pendingSeparationOwnerIds.Contains(ship.Identity.key)
                || pendingShuttleSeparations.Contains(ship.Identity)
                || Find.GravshipController == null || Find.GravshipController.LandingAreaConfirmationInProgress
                || Find.GravshipController.IsGravshipTravelling || Current.Game.Gravship != null)
                return "DeltaV_DockFailBusy".Translate();
            return ship.CheckDeparture();
        }

        internal void RequestPilotDeparture(PilotTarget target)
        {
            ShipBase ship = target.Vessel;
            AcceptanceReport report = CanDepart(ship);
            if (!report)
            {
                Messages.Message("DeltaV_ShuttleLaunchDenied".Translate(report.Reason), MessageTypeDefOf.RejectInput, false);
                return;
            }
            DriveSubject identity = ship.Identity;
            Map source = ship.Map;
            var revision = new TransitionRevision(universe, ship);
            string text = "DeltaV_PilotDepartConfirm".Translate(ship.Label);
            if (ship is FoundationShip foundation)
            {
                CollectUndockLeftBehinds(source, foundation.Structure, ForceCells(ship),
                    out List<Thing> leftovers, out List<HashSet<IntVec3>> fragments);
                string summary = BuildUndockSummary(source, leftovers, fragments);
                if (!summary.NullOrEmpty()) text += "\n\n" + summary;
            }
            void Confirm()
            {
                if (!pendingDepartures.TryGetValue(identity, out var pending) || pending != Confirm) return;
                pendingDepartures.Remove(identity);
                if (revision.Matches(universe, ship) && universe.Pilot.CanPlayerControl(ship))
                    RequestDeparture(ship, completed: departed =>
                    {
                        if (universe.Displays(Find.CurrentMap, departed.Map) && universe.Pilot.GetControlState(departed) != PilotControlStatus.Manual)
                            universe.Pilot.Enter(universe, departed);
                    }, playerOrder: true);
            }
            void Cancel()
            {
                if (pendingDepartures.TryGetValue(identity, out var pending) && pending == Confirm)
                    pendingDepartures.Remove(identity);
            }
            pendingDepartures.Add(identity, Confirm);
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(text, Confirm, Cancel));
        }

        internal bool RequestDeparture(ShipBase ship, FleetEventEnvelope cause = default, bool automatic = false,
            Action<ShipBase> completed = null, bool playerOrder = false)
        {
            if (ship?.IsValid != true || pendingDepartures.ContainsKey(ship.Identity)) return false;
            AcceptanceReport gate = CheckDeparture(ship);
            if (!gate)
            {
                if (!gate.Reason.NullOrEmpty())
                    Messages.Message("DeltaV_ShuttleLaunchDenied".Translate(gate.Reason), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            DriveSubject identity = ship.Identity;
            Map source = ship.Map;
            var revision = new TransitionRevision(universe, ship);
            var handoff = LaunchFocusHandoff.CaptureStructure(universe, source);
            int taskRevision = ship.Control.Revision;
            void Execute()
            {
                if (!pendingDepartures.TryGetValue(identity, out var pending) || pending != Execute) return;
                try
                {
                    if (!revision.Matches(universe, ship) || ShipRegistry.ShipByIdentity(identity) != ship
                        || automatic && ship.Control.Revision != taskRevision
                        || playerOrder && !universe.Pilot.CanPlayerControl(ship) || !CheckDeparture(ship)) return;
                    var plan = ship.Transfer.body == null ? PlanForceDomain(source, ForceCells(ship))
                        : PlanForceDomain(source, null, ship);
                    if (MoveForceDomain(universe.FrameOf(source), plan, ship, new SplitFocus(source, handoff)) == null) return;
                    ship.NotifyLaunched();
                    completed?.Invoke(ship);
                }
                finally
                {
                    if (pendingDepartures.TryGetValue(identity, out var current) && current == Execute)
                        pendingDepartures.Remove(identity);
                }
            }
            universe.Controls.PrepareNonFoundationLaunch(ship, automatic);
            pendingDepartures.Add(identity, Execute);
            universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, identity,
                traceId: cause.traceId, causeEventId: cause.eventId);
            if (universe.MapTransitions.IsActive) Execute();
            else universe.QueueMapTransition(Execute);
            return true;
        }

        // ---- 出力前分离（§7 脱离 + §8 拆分统一；挂点 = 仅有的两个 Allocate 调用方）----

        private int nextAnchorThrustRejectMessageTick;

        /// <summary>
        /// 出力请求 gate（唯一入口；UniverseManager 手操路径与 ShipAutopilot 在施加推进器
        /// 出力之前调用）。「将要出力的船与其余部分分离」：自由飞行船 = 拆分方向（控制域
        /// 外残留块逐块独立成残骸容器，船留原图）；工作图、其他独立船或天然地面宿主提取本船
        /// 控制域进入新口袋容器，宿主图与其余内容不动。返回 true = 本次允许出力；false = 本 tick
        /// 中止出力（待确认分离、分离已排队或门禁拒绝）。分离只在这里触发——纯惯性漂移
        /// 与被动阻力不经本入口。
        /// </summary>
        public bool RequestThrust(UniverseManager universe, PilotTarget target, bool playerInitiated)
        {
            if (!target.IsValid) return false;
            SpaceObject frame = universe.FrameOf(target.Map);
            // 侵入只追加碰撞角色；截击 MPC 仍须经过同一真实推进门禁。
            if (!target.Vessel.CanDriveIn(frame)) return false;
            if (!FreeFlightBootstrap.IsZeroGravity(universe, target.Map))
            {
                Messages.Message("DeltaV_PilotGravityRestricted".Translate(), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            ShipBase ship = target.Vessel;
            if (ship.StructuralState?.HasGravAnchor == true)
            {
                int tick = Find.TickManager?.TicksGame ?? 0;
                if (playerInitiated && tick >= nextAnchorThrustRejectMessageTick)
                {
                    nextAnchorThrustRejectMessageTick = tick + 120;
                    Messages.Message("DeltaV_GravAnchorBlocksFlight".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                }
                return false;
            }
            // 人员能力只存在于已经独立的 1x1 飞行表示，不参与船体提取或散落物拆分。
            if (ship.IsPersonnel) return true;
            var transfer = ship.Transfer;
            if (transfer.body == null)
            {
                Ship structure = ship is FoundationShip foundation ? foundation.Structure
                    : ShipRegistry.MainConsoleForOwner(ship.Map, transfer.ownerId)?.Ship ?? Ship.Invalid;
                return RequestFoundationSeparation(universe, structure, playerInitiated);
            }
            if (pendingDepartures.ContainsKey(ship.Identity) || pendingShuttleSeparations.Contains(ship.Identity)) return false;
            bool extract = frame.IsWorksite;
            return (!extract && universe.Scatter.LooseCargoCount(ship.Map) == 0)
                || RequestBodySeparation(ship, playerInitiated, extract);
        }

        internal bool RequestFoundationSeparation(UniverseManager universe, Ship ship, bool playerInitiated)
        {
            if (!ship.IsValid) return false;
            Map sourceMap = ship.map;
            // 确认窗已打开或分离已排队（游戏因 forcePause 暂停 / 帧边界未到）：等待结果。
            if (pendingDepartures.ContainsKey(new DriveSubject(0, ship.ownerId)) || pendingSeparationOwnerIds.Contains(ship.ownerId))
            {
                return false;
            }

            if (!ShipRegistry.RequiresOwnPocket(ship))
            {
                // 拆分方向：控制域外的同归属连通块必须离开本容器，否则会随船整体运动。
                bool hasResidual = ShipRegistry.HasResidualBlocks(ship);
                if (!hasResidual && universe.Scatter.LooseCargoCount(sourceMap) == 0) return true;
                if (!playerInitiated || !universe.ConfirmSplitWarnings)
                {
                    // 玩家关闭确认时仍经过同一帧边界拆分，只把提示交给原版消息栏。
                    QueueSeparation(universe, ship.ownerId,
                        notifyPlayer: playerInitiated && !universe.ConfirmSplitWarnings);
                    return false;
                }
                var blocks = hasResidual ? CollectResidualBlocks(ship) : new List<HashSet<IntVec3>>();
                var cargo = universe.Scatter.LooseCargo(sourceMap).ToList();
                if (blocks.Count > 0)
                    cargo = cargo.Concat(Building_DockingPort.CollectChannelLeftBehind(sourceMap,
                        ShipRegistry.ControlDomain(ship))).Distinct().ToList();
                PresentSeparationPrompt(universe, ship, "DeltaV_SplitConfirmText",
                    BuildSplitSummary(sourceMap, blocks, cargo));
                return false;
            }

            // 脱离方向：本船控制域搬出宿主图（2026-09-24 起「脱离停靠」不再是独立命令，
            // 门禁沿用旧脱离流程：零重力、可用推进器、流程繁忙互斥）。
            HashSet<IntVec3> domain = ShipRegistry.ControlDomain(ship);
            if (domain.Count == 0 || !((ShipBase)ship).BuildThrusters().Any(t => t.operational && t.thrust > 0f))
            {
                Messages.Message("DeltaV_LaunchFailNoThruster".Translate(), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (FreeFlightTransitionPending() || Find.GravshipController == null
                || Find.GravshipController.LandingAreaConfirmationInProgress
                || Find.GravshipController.IsGravshipTravelling || Current.Game.Gravship != null)
            {
                Messages.Message("DeltaV_DockFailBusy".Translate(), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (!playerInitiated || !universe.ConfirmSplitWarnings)
            {
                QueueSeparation(universe, ship.ownerId);
                return false;
            }
            // 断裂 + 留置汇总确认（§7 步骤 2、§9 方案建议）：同归属断连基架（将留在宿主
            // 图）与对接通道上的 Pawn/物品（通道收回后原格留置）一次列清；两者皆无的
            // 干净脱离立即执行、不新增确认窗（2026-09-24 用户定案）。
            CollectUndockLeftBehinds(sourceMap, ship, domain,
                out List<Thing> channelLeftovers, out List<HashSet<IntVec3>> fragments);
            if (channelLeftovers.Count == 0 && fragments.Count == 0)
            {
                QueueSeparation(universe, ship.ownerId);
                return false;
            }
            PresentSeparationPrompt(universe, ship, "DeltaV_UndockConfirmText",
                BuildUndockSummary(sourceMap, channelLeftovers, fragments));
            return false; // 本 tick 不施加该次推进器动量；分离后的下一次请求再出力。
        }

        private bool RequestBodySeparation(ShipBase ship, bool playerInitiated, bool extract)
        {
            DriveSubject identity = ship.Identity;
            if (!pendingShuttleSeparations.Add(identity)) return false;
            Map source = ship.Map;
            SpaceObject frame = universe.FrameOf(source);
            var revision = new TransitionRevision(universe, ship);
            var plan = extract ? PlanForceDomain(source, null, ship) : null;
            void Execute() => universe.QueueMapTransition(() =>
            {
                if (!pendingShuttleSeparations.Remove(identity)) return;
                ShipBase current = ShipRegistry.ShipByIdentity(identity);
                if (!revision.Matches(universe, current) || frame.IsWorksite != extract) return;
                if (!extract)
                {
                    if (current.CanDriveIn(frame)) universe.Scatter.ScatterLoose(source);
                    return;
                }
                var currentPlan = PlanForceDomain(source, null, current);
                if (plan.Matches(currentPlan)) MoveForceDomain(frame, currentPlan);
            });
            void Cancel()
            {
                pendingShuttleSeparations.Remove(identity);
                universe.Autopilot.Cancel(identity);
                if (universe.Pilot.PilotedTarget(universe).Identity == identity) universe.Pilot.Exit(universe);
            }
            List<Thing> cargo = null;
            if (playerInitiated && universe.ConfirmSplitWarnings)
                cargo = extract ? CollectUnclaimedCargo(source, plan.cells) : universe.Scatter.LooseCargo(source).ToList();
            if (cargo?.Count > 0)
            {
                string message = extract
                    ? "DeltaV_UndockConfirmText".Translate(BuildLeftBehindSummary(source, cargo))
                    : "DeltaV_SplitConfirmText".Translate(BuildSplitSummary(source, System.Array.Empty<HashSet<IntVec3>>(), cargo));
                ShowSeparationConfirmation(PilotTarget.Of(ship), message, Execute, Cancel);
            }
            else Execute();
            return false;
        }

        /// <summary>
        /// 基架船分离确认，文案按拆分或脱离传入，回调直连统一执行体。
        /// </summary>
        private void PresentSeparationPrompt(UniverseManager universe, Ship ship, string textKey, string summary)
        {
            pendingSeparationOwnerIds.Add(ship.ownerId);
            string text = textKey.Translate(summary);
            var revision = new TransitionRevision(universe, ship, movesResidual: !ShipRegistry.RequiresOwnPocket(ship));
            void Confirm() => universe.QueueMapTransition(() =>
            {
                if (revision.Matches(universe, ShipRegistry.ShipByOwner(ship.ownerId)))
                    ExecuteSeparation(universe, ship.ownerId);
                else pendingSeparationOwnerIds.Remove(ship.ownerId);
            });
            void Cancel() => CancelSeparation(universe, ship.ownerId);
            ShowSeparationConfirmation(PilotTarget.Of(ship), text, Confirm, Cancel);
        }

        private void ShowSeparationConfirmation(PilotTarget target, string text, Action confirm, Action cancel)
        {
            ShipController controller = universe.Pilot.ActiveController;
            if (controller != null)
            {
                controller.PresentSeparationConfirmation(target, text, confirm, cancel);
            }
            else
            {
                Find.WindowStack.Add(new Dialog_SeparationConfirmation(universe, text, confirm, cancel));
            }
        }

        /// <summary>
        /// 分离执行排队：立即分离（干净脱离）与 NPC 路径不能在出力 gate 的调用栈里执行
        /// ——手操路径位于容器积分 foreach 循环内，分离会注册/注销容器对象（List 迭代中
        /// 修改即抛异常）。统一经 <see cref="UniverseManager.QueueMapTransition"/> 延迟到
        /// REF 收集下一帧渲染计划之前；排队期间由 pendingSeparationOwnerIds 占位防重复
        /// 入队，确认后仍在该边界校验源图和结构版本。
        /// </summary>
        private void QueueSeparation(UniverseManager universe, int ownerId, bool notifyPlayer = false)
        {
            pendingSeparationOwnerIds.Add(ownerId);
            Ship ship = ShipRegistry.ShipByOwner(ownerId);
            var revision = new TransitionRevision(universe, ship,
                movesResidual: ship.IsValid && !ShipRegistry.RequiresOwnPocket(ship));
            universe.QueueMapTransition(delegate
            {
                if (!revision.Matches(universe, ShipRegistry.ShipByOwner(ownerId)))
                {
                    pendingSeparationOwnerIds.Remove(ownerId);
                    return;
                }
                if (notifyPlayer)
                    Messages.Message("DeltaV_SplitAutoNotice".Translate(universe.LabelForOwner(ownerId)),
                        MessageTypeDefOf.ThreatSmall, false);
                ExecuteSeparation(universe, ownerId);
            });
        }

        /// <summary>
        /// 取消回调（2026-09-24 用户定案）：清待决；若自动驾驶任务仍在驱动该船则撤销
        /// （否则下一 tick 重新请求出力会再次弹窗循环）；退出驾驶模式并提示——重试 =
        /// 重新进入驾驶再按推进键。不设结构版本抑制：旧机制会让取消后永远无法出力且
        /// 无反馈（用户报障的根因），已删除。
        /// </summary>
        private void CancelSeparation(UniverseManager universe, int ownerId)
        {
            pendingSeparationOwnerIds.Remove(ownerId);
            Ship ship = ShipRegistry.ShipByOwner(ownerId);
            if (ship.IsValid && universe.Autopilot.IsActive(DriveSubject.Of(ship)))
            {
                universe.Autopilot.Cancel(DriveSubject.Of(ship));
            }
            string message = "DeltaV_SeparationCancelled".Translate();
            if (universe.Pilot.PilotedTarget(universe).Identity == new DriveSubject(0, ownerId))
            {
                universe.Pilot.Exit(universe, message);
            }
            else
            {
                Messages.Message(message, MessageTypeDefOf.NeutralEvent, false);
            }
        }

        /// <summary>
        /// 分离执行体（确认回调与帧边界排队共用）：按 ownerId 重解析句柄（§21：跨图搬运
        /// 后旧快照必失效，一律现查），复用预检的同一方向判定。
        /// </summary>
        private void ExecuteSeparation(UniverseManager universe, int ownerId)
        {
            pendingSeparationOwnerIds.Remove(ownerId);
            Ship ship = ShipRegistry.ShipByOwner(ownerId);
            if (!ship.IsValid)
            {
                return;
            }
            if (!ShipRegistry.RequiresOwnPocket(ship))
            {
                SplitResiduals(universe, ship);
            }
            else
            {
                ExecuteUndockSeparation(universe, ship);
            }
        }

        /// <summary>残留块 = 图上控制域之外的同归属基架四连通域。</summary>
        private static List<HashSet<IntVec3>> CollectResidualBlocks(Ship ship)
        {
            HashSet<IntVec3> domain = ShipRegistry.ControlDomain(ship);
            return ShipRegistry.ResidualBlocks(ship.map, domain);
        }

        private string BuildSplitSummary(Map map, IEnumerable<HashSet<IntVec3>> blocks,
            List<Thing> cargo)
        {
            var parts = new List<string>();
            foreach (HashSet<IntVec3> block in blocks)
            {
                SubstructureOwnership ownership = SubstructureOwnership.TryGet(map);
                int owner = ownership?.OwnerAt(block.First()) ?? SubstructureOwnership.Unassigned;
                string ownerLabel = owner == SubstructureOwnership.Unassigned
                    ? "DeltaV_OwnerUnassigned".Translate()
                    : universe.LabelForOwner(owner);
                parts.Add("DeltaV_SplitBlockLine".Translate(ownerLabel, block.Count));
            }
            if (cargo.Count > 0)
                parts.Add("DeltaV_SplitCargoLine".Translate(BuildLeftBehindSummary(map, cargo)));
            return string.Join("\n", parts);
        }

        /// <summary>
        /// 公共拆分（§8.1，controller 之外的公共机制）：每片残留块成为独立 SpaceObject——
        /// 新归属 ID + 「残骸 #N」名、新口袋图、位置/速度继承原整体对应点（含自旋切向，
        /// RigidPointPose）。断片上的备用台不因搬图自动升级主台；原船（主台所在侧）保留
        /// 原归属与名称。分离不施加弹开冲量、也不凭空停住。
        /// </summary>
        public void SplitResiduals(UniverseManager universe, Ship ship)
        {
            universe.MapTransitions.RequireActive(nameof(SplitResiduals));
            if (!ship.IsValid) return;
            SpaceObject frame = universe.FrameOf(ship.map);
            if (frame == null) return;
            SplitFocus focus = SplitFocus.Capture(universe, ship.map);
            try
            {
                var seeds = CollectResidualBlocks(ship).Select(block => block.First()).ToList();
                Building_DockingPort.RetractChannelsFor(ship.map, ShipRegistry.ControlDomain(ship));
                foreach (IntVec3 seed in seeds)
                {
                    var block = universe.FoundationTopology.DomainAt(ship.map, seed);
                    if (MoveForceDomain(frame, PlanForceDomain(ship.map, block), focus: focus) == null) return;
                }
                if (!universe.Scatter.ScatterLoose(ship.map)) return;
                QueueEmptyDepartedMapCleanup(universe, ship.map);
            }
            finally
            {
                // 部分成功也交接已搬走的选择；下次只处理仍在源图的残留，不能提前出力。
                focus?.Complete(universe);
                frame.ClearDrive();
            }
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"structure #{ship.ownerId}: residual blocks split off before thrust");
        }

        /// <summary>
        /// 转移核心（脱离/拆分/朝向旋转共用）：把 sourceMap 上 cells 集合整体搬入一张新
        /// 口袋图，并创建/注册新容器。调用方提供目标归属。targetConsoleFacing = 主台
        /// 在新图中的朝向（普通脱离保留原向；朝向旋转传目标方向），容器角随之反调 σ−τ
        /// 使主台在轨道坐标的朝向跨搬运不变。返回新容器（失败 null，图不动）。
        /// </summary>
        private SpaceObject TransferDomainToNewPocket(UniverseManager universe, Map sourceMap,
            SpaceObject sourceFrame, HashSet<IntVec3> cells, Building mainConsole,
            int retainedOwnerId, Rot4 targetConsoleFacing,
            Building bodyAnchor = null, bool includeTerrain = true,
            SplitFocus focus = null, Dictionary<IntVec3, int> sourceOwners = null,
            int mapMargin = ShipPocketMapFactory.StructureMargin, bool reserveRotations = false,
            bool includeItems = true, HashSet<Building> buildings = null)
        {
            universe.MapTransitions.RequireActive(nameof(TransferDomainToNewPocket));
            buildings ??= includeTerrain ? universe.FoundationTopology.BuildingsIn(sourceMap, cells)
                : new HashSet<Building> { bodyAnchor };
            Building anchor = mainConsole ?? bodyAnchor;
            Faction faction = anchor?.Faction;
            Gravship preview = GravshipInterop.BuildPreview(cells, mainConsole, sourceMap, bodyAnchor, includeItems, buildings);
            if (preview == null) return null;
            Rot4 rotation = anchor != null
                ? ShipOrientation.PlacementRotation(anchor.Rotation, targetConsoleFacing) : Rot4.North;
            preview.Rotation = rotation;
            if (!ShipPocketMapFactory.TryGenerateForGravship(preview, universe, out Map pocketMap, out IntVec3 pocketRoot, mapMargin, reserveRotations)) return null;
            SpacePose launchPose = SpaceTransform.PoseAfterPlacement(sourceFrame.pose, sourceMap,
                preview.originalPosition, pocketMap, pocketRoot, rotation);
            using RegisteredPocketDestination destination = RegisterPocketDestination(pocketMap,
                launchPose, sourceOwners == null ? faction : faction ?? sourceFrame.faction);
            if (destination == null) return null;
            using var structureChanges = universe.ShipStructure.BeginChanges();
            RoofTransfer roof = RoofTransfer.Prepare(universe, sourceMap, pocketMap, cells, includeTerrain);
            // Generation and geometry preflight precede the consuming CaptureDomain call.
            Gravship gravship = GravshipInterop.CaptureDomain(sourceMap, cells, mainConsole, faction, includeTerrain, includeItems, buildings);
            if (gravship == null) return null;
            gravship.Rotation = rotation;
            Dictionary<IntVec3, int> originalOwners = sourceOwners
                ?? cells.ToDictionary(cell => cell,
                    cell => SubstructureOwnership.TryGet(sourceMap)?.OwnerAt(cell)
                        ?? SubstructureOwnership.Unassigned);
            var placedCells = new HashSet<IntVec3>(cells.Select(cell => pocketRoot
                + PrefabUtility.GetAdjustedLocalPosition(cell - gravship.originalPosition, rotation)));
            bool stripped = false;
            try
            {
                using (GravshipInterop.TravelScope.Begin(gravship))
                {
                    roof?.Capture();
                    GravshipInterop.StripDomain(gravship, sourceMap, cells, includeTerrain);
                    stripped = true;
                    // Tractor component extraction preserves each live ship identity; rotation is unchanged.
                    Dictionary<IntVec3, int> placedOwners = sourceOwners?.ToDictionary(
                        pair => pocketRoot + PrefabUtility.GetAdjustedLocalPosition(
                            pair.Key - gravship.originalPosition, rotation), pair => pair.Value);
                    GravshipInterop.PlaceIntoMap(gravship, pocketRoot, pocketMap, retainedOwnerId, placedOwners);
                    roof?.Place(pocketRoot, rotation);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[DeltaV] Pocket transfer interrupted; restoring source domain: {ex}");
                if (stripped)
                {
                    try
                    {
                        using (GravshipInterop.TravelScope.Begin(gravship))
                        {
                            roof?.Restore();
                            GravshipInterop.StripDomain(gravship, pocketMap, placedCells, includeTerrain);
                            gravship.Rotation = Rot4.North;
                            GravshipInterop.PlaceIntoMap(gravship, gravship.originalPosition,
                                sourceMap, 0, originalOwners);
                        }
                    }
                    catch (Exception restoreError)
                    {
                        destination.Retain();
                        RegisterDockingCleanup(sourceMap);
                        RegisterDockingCleanup(pocketMap);
                        Log.Error("[DeltaV] Pocket transfer rollback failed; both maps were retained "
                            + $"and saving was blocked. Reload the last save: {restoreError}");
                    }
                }
                return null;
            }
            destination.Commit();
            focus?.selection?.Transferred(cells, pocketMap, retainedOwnerId, buildings);
            HostColonistBarVisibility.NotifyDockingStateChanged();
            return destination.container;
        }

        internal readonly struct DockingFocusHandoff
        {
            internal readonly int hostId;
            public SpaceObject host => Current.Game?.GetComponent<UniverseManager>()?.ObjectById(hostId);
            private readonly int hostVersion;
            private readonly DriveSubject selected;
            private readonly bool hasSelection;
            internal readonly bool roof;

            internal DockingFocusHandoff(SpaceObject host, DriveSubject selected, bool hasSelection)
            {
                this.hostId = host?.objectId ?? 0;
                hostVersion = host?.RepresentationVersion ?? -1;
                this.selected = selected;
                this.hasSelection = hasSelection;
                Map displayed = Find.CurrentMap;
                roof = displayed != null && Current.Game?.GetComponent<UniverseManager>()?.FrameOf(displayed)
                    is MapSpaceObject source && source.RoofMap == displayed;
            }

            internal bool IsValid => host?.InteriorMap != null && host.RepresentationVersion == hostVersion;
            internal void SelectTransferredStructure()
            {
                if (hasSelection) ShipStatusPanel.SelectStructure(host.map, selected);
            }
        }

        /// <summary>对接完成的聚焦交接单一入口：必须在源图销毁前捕获宇宙视点。</summary>
        internal DockingFocusHandoff CaptureDockingFocusHandoff(UniverseManager universe,
            Map sourceMap, Map targetMap)
        {
            if (universe == null || sourceMap == null || targetMap == null
                || sourceMap.Disposed || targetMap.Disposed || !universe.Displays(Find.CurrentMap, universe.MainMap(sourceMap)))
            {
                return default(DockingFocusHandoff);
            }
            SpaceObject source = universe.FrameOf(sourceMap);
            SpaceObject host = universe.FrameOf(targetMap);
            if (source == null || host == null) return default(DockingFocusHandoff);
            PilotTarget pilot = universe.Pilot.PilotedTarget(universe);
            if (pilot.IsValid && pilot.Map == sourceMap)
                return new DockingFocusHandoff(host, pilot.Identity, true);
            bool hasSelection = ShipStatusPanel.TryGetSelectedStructure(sourceMap, out DriveSubject selected);
            return new DockingFocusHandoff(host, selected, hasSelection);
        }

        internal void ApplyDockingFocusHandoff(UniverseManager universe, DockingFocusHandoff handoff)
        {
            if (!handoff.IsValid) return;
            handoff.SelectTransferredStructure();
            if (handoff.roof && handoff.host is MapSpaceObject owner) universe.MapTransitions.RequestLayer(owner, true);
            else universe.SetFocused(handoff.host);
        }

        /// <summary>
        /// 完成时刻的真实捕获（**唯一消费点**）：按当前控制域捕获（LandingApproachController
        /// 完成时调用，与移除/放置同一调用栈；对接期间的建造/扩建全部随本次捕获带走）。
        /// </summary>
        internal Gravship CaptureDockingTargetForCompletion(PilotTarget target,
            out HashSet<IntVec3> domain, out bool includeTerrain)
            => CaptureDockingLayers(target, null, out domain, out includeTerrain, out _);

        internal Gravship CaptureDockingLayers(PilotTarget target, Map destination,
            out HashSet<IntVec3> domain, out bool includeTerrain, out RoofTransfer roof)
        {
            roof = null;
            domain = null;
            includeTerrain = false;
            if (!target.IsValid || target.Map == null) return null;
            ShipBase ship = ShipRegistry.ShipByIdentity(target.Identity);
            if (!ship.IsValid) return null;
            domain = ForceCells(ship);
            ShipTransferSpec transfer = ship.Transfer;
            includeTerrain = transfer.includeTerrain;
            if (domain == null || domain.Count == 0) return null;
            if (destination != null)
            {
                roof = RoofTransfer.Prepare(universe, target.Map, destination, domain, includeTerrain);
                roof?.Capture();
            }
            return GravshipInterop.CaptureDomain(target.Map, domain, transfer.console,
                target.Faction, includeTerrain, ship.MoveColocatedItems,
                PlanForceDomain(target.Map, domain, transfer.body == null ? null : ship)?.buildings);
        }

        /// <summary>
        /// 战术降落的真转移（LandingApproachController 完成时调用，与捕获同一调用栈）：
        /// 剥离源图 → 直接放入目标图（原版放置收尾；落点 root/旋转与盖章归属全部读
        /// DockingPlan 注册值）。**不重放原版 InitiateLanding**——不进 cutscene/mask/
        /// LandingEnded 链路（§6 六步：完成时捕获 → 转移 → 发布新关系 → 清理旧容器）。
        /// </summary>
        internal bool CompleteTransferIntoHost(UniverseManager universe, PilotTarget target,
            Gravship gravship, HashSet<IntVec3> domain, bool includeTerrain, Map targetMap,
            IntVec3 landingRoot, Rot4 landingRot, int structureId, out Map sourceMap, RoofTransfer roof = null)
        {
            universe.MapTransitions.RequireActive(nameof(CompleteTransferIntoHost));
            sourceMap = null;
            if (gravship == null || targetMap == null) return false;
            Map pocketMap = target.Map;
            if (pocketMap == null || pocketMap == targetMap) return false;
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"docking transfer: {target.Label} {UniverseManager.MapTag(pocketMap)} -> host "
                + $"{UniverseManager.MapTag(targetMap)} (root {landingRoot}, rot {landingRot})");
            using var structureChanges = universe.ShipStructure.BeginChanges();
            var owners = domain.ToDictionary(c => c, c => SubstructureOwnership.TryGet(pocketMap)?.OwnerAt(c)
                ?? SubstructureOwnership.Unassigned);
            using (GravshipInterop.TravelScope.Begin(gravship))
            {
                try
                {
                    GravshipInterop.StripDomain(gravship, pocketMap, domain, includeTerrain);
                    GravshipInterop.PlaceIntoMap(gravship, landingRoot, targetMap, structureId);
                    roof?.Place(landingRoot, landingRot);
                }
                catch (Exception error)
                {
                    Log.Error($"[DeltaV] Docking transfer interrupted; restoring source domain: {error}");
                    try
                    {
                        roof?.Restore();
                        var placedCells = new HashSet<IntVec3>(domain.Select(cell => landingRoot
                            + PrefabUtility.GetAdjustedLocalPosition(cell - gravship.originalPosition, landingRot)));
                        GravshipInterop.StripDomain(gravship, targetMap, placedCells, includeTerrain);
                        gravship.Rotation = Rot4.North;
                        GravshipInterop.PlaceIntoMap(gravship, gravship.originalPosition, pocketMap, 0, owners);
                    }
                    catch (Exception restoreError)
                    {
                        RegisterDockingCleanup(pocketMap);
                        RegisterDockingCleanup(targetMap);
                        Log.Error($"[DeltaV] Docking rollback failed; saving blocked. Reload the last save: {restoreError}");
                    }
                    return false;
                }
            }
            sourceMap = pocketMap;
            RegisterDockingCleanup(pocketMap);
            if (target.Vessel?.PlayerMayOperate == true)
                universe.PublishPlayerMapActivity(targetMap, PlayerContactKind.Docking,
                    target.Vessel.Anchor);
            return true;
        }

        internal bool TransferPersonnelIntoHost(UniverseManager universe, MapSpaceObject source,
            Map targetMap, IntVec3 landingCell, out Map transferredSource)
        {
            universe.MapTransitions.RequireActive(nameof(TransferPersonnelIntoHost));
            transferredSource = source?.map;
            Pawn pawn = source?.PersonnelPawn;
            Map sourceMap = transferredSource;
            bool handoffFocus = Find.CurrentMap == sourceMap;
            if (pawn?.Spawned != true || pawn.Map != sourceMap || targetMap == null
                || targetMap.Disposed || !landingCell.InBounds(targetMap)
                || universe.ObjectById(source.objectId) != source) return false;
            var cells = new HashSet<IntVec3> { pawn.Position };
            Gravship transfer = GravshipInterop.CaptureDomain(sourceMap, cells, null,
                pawn.Faction, includeTerrain: false, includeItems: true);
            if (transfer == null) return false;
            transfer.Rotation = Rot4.North;
            using (GravshipInterop.TravelScope.Begin(transfer))
            {
                GravshipInterop.StripDomain(transfer, sourceMap, cells, includeTerrain: false);
                int ownerId = SubstructureOwnership.TryGet(targetMap)?.OwnerAt(landingCell)
                    ?? SubstructureOwnership.Unassigned;
                GravshipInterop.PlaceIntoMap(transfer, landingCell, targetMap, ownerId);
            }
            universe.UnregisterObject(source);
            QueueEmptyDepartedMapCleanup(universe, sourceMap);
            if (handoffFocus && pawn.Faction == Faction.OfPlayerSilentFail)
            {
                if (universe.FrameOf(targetMap) is MapSpaceObject host && host.RoofMap == targetMap)
                    universe.MapTransitions.RequestLayer(host, true);
                else universe.SetFocused(universe.FrameOf(targetMap));
                Find.Selector.Select(pawn, playSound: false, forceDesignatorDeselect: true);
            }
            universe.PublishPlayerMapActivity(targetMap, PlayerContactKind.Docking, pawn);
            return pawn.Spawned && pawn.Map == targetMap;
        }

        private static string BuildLeftBehindSummary(Map map, List<Thing> leftovers)
        {
            var parts = new List<string>();
            foreach (IGrouping<string, Thing> group in leftovers.GroupBy(t => t.LabelCap))
            {
                parts.Add($"{group.Key} × {group.Count()}");
            }
            return string.Join("\n", parts);
        }

        // ---- 脱离方向执行体（固定 → 移动，拆图 §7；出力 gate 触发，无独立入口）----

        /// <summary>
        /// 脱离方向的留置汇总输入：同归属断连基架（将留在宿主图）与对接通道上的
        /// Pawn/物品（通道收回后原格留置）。注意与拆分方向的口径差异是语义性的：
        /// 脱离时移动的是本船域，其余一切（含异主结构）留在宿主容器；拆分时移动的是
        /// 本船容器，域外一切必须逐块搬走。
        /// </summary>
        private static void CollectUndockLeftBehinds(Map sourceMap, Ship ship, HashSet<IntVec3> domain,
            out List<Thing> channelLeftovers, out List<HashSet<IntVec3>> fragments)
        {
            channelLeftovers = Building_DockingPort.CollectChannelLeftBehind(sourceMap, domain);
            if (ShipRegistry.IsFreeFlight(ship) || Current.Game?.GetComponent<UniverseManager>()?.FrameOf(sourceMap)?.IsWorksite == true)
            {
                // 因零散内容而保留宿主时，留置清单不限于对接通道。
                channelLeftovers = CollectUnclaimedCargo(sourceMap, domain);
            }
            fragments = ShipRegistry.ResidualBlocks(sourceMap, domain)
                .Where(block =>
                {
                    SubstructureOwnership ownership = SubstructureOwnership.TryGet(sourceMap);
                    return ownership != null && ownership.OwnerAt(block.First()) == ship.ownerId;
                })
                .ToList();
        }

        private static List<Thing> CollectUnclaimedCargo(Map map, HashSet<IntVec3> departing)
        {
            // Crew/cargo aboard another surviving ship are not abandonment risks.
            var retained = new HashSet<IntVec3>();
            SpaceObject container = Current.Game?.GetComponent<UniverseManager>()?.FrameOf(map);
            if (container != null)
                foreach (ShipBase other in container.Ships)
                    if (other.IsValid && !other.HullCells.Any(departing.Contains)) retained.UnionWith(other.HullCells);
            return ShipStructureIndex.Read(map).Cargo.Where(t => t.Spawned && !t.Destroyed
                && !departing.Contains(t.Position) && !retained.Contains(t.Position)).ToList();
        }

        private static string BuildUndockSummary(Map sourceMap, List<Thing> channelLeftovers,
            List<HashSet<IntVec3>> fragments)
        {
            var summary = new List<string>();
            if (fragments.Count > 0)
            {
                summary.Add("DeltaV_UndockFragmentsLine".Translate(fragments.Count));
            }
            if (channelLeftovers.Count > 0)
            {
                summary.Add("DeltaV_LeftBehindLine".Translate(BuildLeftBehindSummary(sourceMap, channelLeftovers)));
            }
            return string.Join("\n", summary);
        }

        /// <summary>
        /// 脱离方向执行体（确认弹窗之后 / NPC 与干净脱离的帧边界排队；无引擎搬运，不走
        /// 原版起飞管线）。自动驾驶任务不在此撤销：手动触发的分离在重新 Enter 时已
        /// Detach；自动驾驶自触发的分离保留任务——Flight 按 ownerId 每 tick 现查船与
        /// 容器，脱离后在新容器上继续请求出力。
        /// </summary>
        private void ExecuteUndockSeparation(UniverseManager universe, Ship ship)
        {
            Map sourceMap = ship.map;
            SpaceObject sourceFrame = universe.FrameOf(sourceMap);
            if (sourceFrame == null)
            {
                Messages.Message("DeltaV_DockFailHostMap".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            HashSet<IntVec3> domain = ShipRegistry.ControlDomain(ship);
            if (domain.Count == 0) return;

            // 收通道 = 脱离事务的一部分（§9）：只收回端口或实际对接面在脱离域上的
            // 通道；B、C 之间无关通道保留。通道上的
            // Pawn/物品原格留置（不自动迁往安全格）。
            SpaceObject container = MoveForceDomain(sourceFrame, PlanForceDomain(sourceMap, domain), ship);
            if (container == null)
            {
                Messages.Message("DeltaV_DockFailBusy".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            ShipBase departed = ship;
            if (departed.PlayerMayOperate)
                universe.PublishPlayerMapActivity(sourceMap, PlayerContactKind.Docking, departed.Anchor);
            Messages.Message("DeltaV_FreeFlightSuccess".Translate(universe.LabelForOwner(ship.ownerId)),
                MessageTypeDefOf.PositiveEvent, false);
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"structure #{ship.ownerId} undocked into new container #{container.objectId}; heading={container.pose.angle * Mathf.Rad2Deg:F0} deg");
        }

        /// <summary>
        /// 本船控制域 → 新口袋图的转移+交接公共编排（脱离/朝向旋转共用，2026-09-25 提取）：
        /// 退出本船驾驶位（句柄随图失效，§21）→ 搬运（主台规范到 targetFacing）→ 句柄
        /// 重解析 → 世界剪影重建 → 按侧边栏选中结构交接相机与选择 → 恢复原手操
        /// → 帧边界源图善后。只有转移前处于手控的飞行器恢复手控。
        /// 返回新容器（失败 null，图不动）。
        /// </summary>
        private SpaceObject TransferShipToPocket(UniverseManager universe, ShipBase ship,
            Map sourceMap, SpaceObject sourceFrame, HashSet<IntVec3> domain, Rot4 targetFacing,
            HashSet<Building> buildings = null, SplitFocus focus = null)
        {
            DriveSubject identity = ship.Identity;
            bool wasPiloted = universe.Pilot.PilotedTarget(universe).Identity == identity;
            focus ??= SplitFocus.Capture(universe, sourceMap);
            if (wasPiloted) universe.Pilot.Exit(universe);
            ShipTransferSpec transfer = ship.Transfer;
            SpaceObject container = TransferDomainToNewPocket(universe, sourceMap, sourceFrame,
                domain, transfer.console,
                retainedOwnerId: transfer.ownerId, targetConsoleFacing: targetFacing,
                bodyAnchor: transfer.body,
                includeTerrain: transfer.includeTerrain, focus: focus,
                mapMargin: ship.FlightMapMargin, reserveRotations: ship.ReserveRotationBounds,
                includeItems: ship.MoveColocatedItems, buildings: buildings);
            if (container == null) return null;
            ShipBase resolved = ShipRegistry.ShipByIdentity(identity);
            if (!resolved.AllowsAngularMotion) container.pose.angularVelocity = 0f;
            WorldShipSectorOverlay.RebuildFor(resolved);
            focus.Complete(universe);
            if (universe.Displays(Find.CurrentMap, container.map) && resolved.IsValid && universe.Pilot.CanPlayerControl(resolved)
                && wasPiloted)
                universe.Pilot.Enter(universe, resolved);
            QueueEmptyDepartedMapCleanup(universe, sourceMap);
            return container;
        }

        /// <summary>
        /// 玩家主动确认的飞船地图旋转（2026-09-25 定案，侧边栏罗盘入口）：自由飞行中的船
        /// 整体搬入与当前位置重合的新 SpaceObject（新口袋图），建筑旋转使主台朝向
        /// targetFacing（聚焦图 identity，图帧即屏上方向——一次点击指定主台屏上朝向）；
        /// 容器角反调 σ−τ 保证主台在轨道坐标的朝向不变，位姿/速度按船体中心连续继承
        ///（RigidPointPose）。GUI 点击触发（OnGUI 调用栈，与弹窗确认回调同口径直接执行）。
        /// </summary>
        public void RotateShipHeading(UniverseManager universe, ShipBase ship, Rot4 targetFacing)
        {
            if (!universe.MapTransitions.IsActive)
            {
                DriveSubject identity = ship?.Identity ?? default;
                int version = universe.FrameOf(ship?.Map)?.RepresentationVersion ?? -1;
                universe.QueueMapTransition(() =>
                {
                    ShipBase current = ShipRegistry.ShipByIdentity(identity);
                    if (current.IsValid && universe.FrameOf(current.Map)?.RepresentationVersion == version)
                        RotateShipHeading(universe, current, targetFacing);
                });
                return;
            }
            if (!ship.IsValid) return;
            if (universe.Approach.PlanFor(ship.Identity) != null)
            {
                Messages.Message("DeltaV_RotateBlockedPlan".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (ship.State != ShipDerivedState.FreeFlight) return; // 罗盘只在自由飞行显示；防御性守卫
            if (ship.Anchor.Rotation == targetFacing) return; // 已是目标朝向，无操作
            Map sourceMap = ship.Map;
            SpaceObject sourceFrame = universe.FrameOf(sourceMap);
            if (sourceFrame == null || sourceFrame.projectileRoleOverride) return;
            var domain = ForceCells(ship);
            if (domain == null || domain.Count == 0) return;
            // 自由飞行图上不应有对接通道；防御性收回与本域相关的通道。
            Building_DockingPort.RetractChannelsFor(sourceMap, domain);
            SpaceObject container = TransferShipToPocket(universe, ship, sourceMap, sourceFrame, domain,
                targetFacing);
            if (container == null)
            {
                Messages.Message("DeltaV_DockFailBusy".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            Messages.Message("DeltaV_ShipRotated".Translate(ShipStatusPanel.CompassLabel(targetFacing)),
                MessageTypeDefOf.PositiveEvent, false);
            ShipBase rotated = ShipRegistry.ShipByIdentity(ship.Identity);
            float headingDeg = rotated.IsValid ? ShipRegistry.ShipPose(rotated).angle * Mathf.Rad2Deg : float.NaN;
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"ship #{ship.Identity} rotated: anchor faces {targetFacing} in container #{container.objectId}; orbital heading {headingDeg:F0} deg (preserved)");
        }

        /// <summary>
        /// 延后到下一地图帧事务边界清点离港地图：此时已完全脱离调用栈，且销图发生在
        /// REF 收集渲染计划之前，DeinitAndRemoveMap 不会踩上层引用或本帧绘制资源。
        /// </summary>
        internal void QueueEmptyDepartedMapCleanup(UniverseManager universe, Map map)
        {
            if (map == null) return;
            universe.QueueMapTransition(() => HandleDepartedSourceMap(universe, map));
        }

        /// <summary>
        /// 脱离与读档清扫的源图善后：先完成作业图结构交接，再把口袋图与 worldtile
        /// 作业图／定居点统一交给无承载结构回收。仍有承载的口袋图才执行既有残留处置。
        /// </summary>
        internal void HandleDepartedSourceMap(UniverseManager universe, Map sourceMap)
        {
            universe.MapTransitions.RequireActive(nameof(HandleDepartedSourceMap));
            if (universe == null || sourceMap == null || sourceMap.Disposed
                || !Find.Maps.Contains(sourceMap)) return;
            if (universe.FrameOf(sourceMap) is MapSpaceObject layerOwner && layerOwner.RoofMap == sourceMap) return;
            if (sourceMap.Tile.Valid)
            {
                FinishEmptyWorksite(sourceMap);
                universe.MapStates.RecycleUnsupportedMap(sourceMap);
                return;
            }
            FinishEmptyWorksite(sourceMap);
            if (universe.MapStates.RecycleUnsupportedMap(sourceMap)) return;
            if (universe.Displays(Find.CurrentMap, sourceMap))
            {
                DeltaVLog.Message(DeltaVLogModule.Lifecycle,
                    $"{sourceMap.Parent?.Label ?? sourceMap.ToString()}: pocket cleanup skipped (currently focused)");
                return;
            }
            if (SpaceMapStateManager.IsUniverseHost(sourceMap)) return;
            // 无承载图已先回收；有承载结构的宿主保留其零散内容。
            if (ShipRegistry.HasLooseContents(sourceMap)) return;
            SpaceObject owner = universe.SpaceObjectOnMap(sourceMap);
            if (owner is MapSpaceObject carrier && ShipMapLayers.HasContents(carrier.RoofMap)) return;
            if (owner is PoiState poi && SpaceMapGovernance.IsBlankLandingCanvas(sourceMap))
            {
                ConvertLeftoverSubstructureToWreck(universe, sourceMap, poi.pose);
                universe.MapStates.Forget(sourceMap);
                universe.MapStates.DestroyPocketMap(sourceMap);
                universe.UnregisterObject(poi);
                DeltaVLog.Message(DeltaVLogModule.Lifecycle,
                    $"{poi.label}: emptied pocket interior removed with its object");
            }
            else if (owner != null && SpaceMapGovernance.IsBlankLandingCanvas(sourceMap))
            {
                // 普通容器口袋同样「空白立刻删除」（§19 政策）：朝向旋转/脱离清空的自有
                // 口袋图与被搬空的物化容器——遗留基架转无主残骸快照后销图注销，不再
                // 等距离归档（空图与船同位同速漂移，永不触发距离清理 → 常驻加载泄漏）。
                // 非空白图（有滞留物/断片）仍交给距离生命周期。
                ConvertLeftoverSubstructureToWreck(universe, sourceMap, owner.pose);
                universe.MapStates.Forget(sourceMap);
                universe.MapStates.DestroyPocketMap(sourceMap);
                universe.UnregisterObject(owner);
                DeltaVLog.Message(DeltaVLogModule.Lifecycle,
                    $"{owner.label}: emptied pocket interior removed with its object");
            }
        }

        internal void FinishEmptyWorksite(Map map)
        {
            SpaceObject owner = universe.FrameOf(map);
            if (owner?.IsWorksite != true || owner.Ships.Any(s => s.IsValid)
                || IsAwaitingDockingCleanup(map) || universe.IsResettingScene) return;
            var seeds = universe.FoundationTopology.Domains(map).Select(block => block.First()).ToList();
            foreach (IntVec3 seed in seeds)
                if (MoveForceDomain(owner, PlanForceDomain(map, universe.FoundationTopology.DomainAt(map, seed))) == null)
                    return;
            universe.Scatter.ScatterLoose(map);
        }

        /// <summary>
        /// 起飞后被遗留的基架不随弃置消失：删除前收整图结构快照（此刻捕获域已剥除，
        /// 收到的即遗留内容），在原图位姿生成无主残骸 POI（SnapshotPocket，接近后按
        /// 快照物化）。无遗留基架则不生成。残骸名 = 「残骸 #N」（N = 其自身归属 ID）。
        /// </summary>
        internal void ConvertLeftoverSubstructureToWreck(UniverseManager universe, Map map, SpacePose pose)
        {
            bool hasFoundation = false;
            foreach (IntVec3 cell in CellRect.WholeMap(map))
            {
                if (map.terrainGrid.FoundationAt(cell) != null)
                {
                    hasFoundation = true;
                    break;
                }
            }
            if (!hasFoundation) return;
            int wreckId = universe.AllocateOwnerId();
            string wreckName = universe.NewWreckName(wreckId);
            var wreck = new PoiState(wreckId, wreckName, pose.position, pose.angle, Rand.Int);
            universe.NoteStructureName(wreckId, wreckName);
            wreck.snapshot = PoiSnapshot.Capture(map);
            universe.RegisterObject(wreck);
            DeltaVLog.Message(DeltaVLogModule.Lifecycle,
                $"{wreckName} created from leftover substructure ({wreck.snapshot.ThingCount} things)");
        }

        /// <summary>
        /// 口袋图删除前的滞留 Pawn 遗弃（照原版 GravshipUtility.AbandonMap 的 Pawn
        /// 循环：Lost 思想 + Notify_LeftBehind + 销毁）。
        /// </summary>
        internal static void AbandonPawnsOn(Map map)
        {
            List<Pawn> pawns = map.mapPawns.AllPawnsSpawned.ToList();
            PawnDiedOrDownedThoughtsUtility.TryGiveThoughts(pawns, PawnDiedOrDownedThoughtsKind.Lost);
            for (int i = pawns.Count - 1; i >= 0; i--)
            {
                pawns[i].Notify_LeftBehind();
                if (pawns[i].Spawned) pawns[i].DeSpawn();
                if (!pawns[i].Destroyed) pawns[i].DestroyOrPassToWorld();
            }
        }
    }
}
