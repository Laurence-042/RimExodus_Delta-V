using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 一局 universe 独占的飞行/停靠转换与结构拆分运行时状态。字段不序列化；每次构造
    /// 即是完整的空闲状态，读档不会继承选择、捕获、战略离场或待确认窗口（§12：未执行
    /// 的分离确认不保存、不视为已获授权）。
    /// </summary>
    internal sealed partial class ShipFlightTransitionService
    {
        private readonly UniverseManager universe;

        internal ShipFlightTransitionService(UniverseManager universe)
        {
            this.universe = universe;
        }

        /// <summary>
        /// 新口袋图的目标容器事务。容器必须在任何内容落位及 PostSwapMap 之前注册；
        /// 成功路径显式提交，失败路径在源内容恢复后由 Dispose 注销对象并销毁空图。
        /// 回滚本身失败时调用 Retain，保留现场并由调用方维持存档门禁供排障。
        /// </summary>
        internal sealed class RegisteredPocketDestination : IDisposable
        {
            private readonly UniverseManager universe;
            private bool committed;
            private bool retained;

            internal readonly Map map;
            internal readonly MapSpaceObject container;

            internal RegisteredPocketDestination(UniverseManager universe, Map map,
                MapSpaceObject container)
            {
                this.universe = universe;
                this.map = map;
                this.container = container;
            }

            internal void Commit() => committed = true;
            internal void Retain() => retained = true;

            public void Dispose()
            {
                if (committed || retained) return;
                universe.UnregisterObject(container);
                universe.MapStates.DestroyPocketMap(map);
            }
        }

        /// <summary>
        /// 把已经生成的 Delta-V 口袋图发布为普通宇宙容器。调用成功后，后续落位回调
        /// 必须能通过 FrameOf(map) 解析同一容器；调用方负责在成功后 Commit。
        /// </summary>
        internal RegisteredPocketDestination RegisterPocketDestination(Map map, SpacePose pose,
            Faction faction)
        {
            if (map == null || map.Disposed) return null;
            var container = new MapSpaceObject(universe.AllocateOwnerId(), map, pose)
            {
                faction = faction,
            };
            if (!universe.RegisterObject(container))
            {
                universe.MapStates.DestroyPocketMap(map);
                return null;
            }
            return new RegisteredPocketDestination(universe, map, container);
        }

        internal readonly struct TransitionRevision
        {
            private readonly SpaceObject frame;
            private readonly Map map;
            private readonly Thing anchor;
            private readonly IntVec3 position;
            private readonly Rot4 facing;
            private readonly HashSet<IntVec3> domain;
            private readonly int representation, domainRevision, membershipRevision, transferRevision;
            private readonly int? residualRevision;

            internal TransitionRevision(UniverseManager universe, ShipBase ship, bool movesResidual = false)
            {
                map = ship.Map;
                frame = universe.FrameOf(map);
                representation = frame?.RepresentationVersion ?? -1;
                anchor = ship.Anchor;
                position = anchor?.Position ?? IntVec3.Invalid;
                facing = anchor?.Rotation ?? Rot4.Invalid;
                ShipStructure structure = ship.StructuralState;
                domain = structure?.Foundation;
                domainRevision = universe.FoundationTopology.DomainRevision(map, domain);
                membershipRevision = universe.FoundationTopology.MembershipRevision(map, domain);
                transferRevision = domain == null ? structure?.TransferRevision ?? -1 : -1;
                residualRevision = movesResidual ? universe.ShipStructure.TransferRevision(map) : null;
            }

            internal bool Matches(UniverseManager universe, ShipBase ship)
            {
                if (ship?.IsValid != true || ship.Map != map || ship.Anchor != anchor
                    || anchor.Position != position || anchor.Rotation != facing
                    || frame == null || universe.FrameOf(map) != frame || frame.RepresentationVersion != representation)
                    return false;
                ShipStructure structure = ship.StructuralState;
                return structure?.Foundation == domain
                    && universe.FoundationTopology.DomainRevision(map, domain) == domainRevision
                    && universe.FoundationTopology.MembershipRevision(map, domain) == membershipRevision
                    && (domain != null || structure?.TransferRevision == transferRevision)
                    && (!residualRevision.HasValue || residualRevision == universe.ShipStructure.TransferRevision(map));
            }
        }

        // ---- 战术对接（移动 → 固定，合图）----

        internal bool HasLandedTargetAwaitingCleanup => dockingCleanupMaps.Count > 0;

        /// <summary>已放入目标图、等待收尾（源口袋图删除）的对接完成窗口。</summary>
        private readonly HashSet<Map> dockingCleanupMaps = new HashSet<Map>();
        internal void RegisterDockingCleanup(Map sourceMap) => dockingCleanupMaps.Add(sourceMap);
        internal void FinishDockingCleanup(Map sourceMap)
        {
            if (sourceMap != null) dockingCleanupMaps.Remove(sourceMap);
        }
        internal bool IsAwaitingDockingCleanup(Map map) => map != null
            && dockingCleanupMaps.Contains(map);

        // ---- 出力前分离（§8.2：流程状态，不存档）----

        /// <summary>
        /// 等待结果的分离请求（确认窗已打开或已排队到帧上下文）：同一条船只挂一个待决
        /// 分离；确认/取消/执行时移除。不设「结构版本抑制」——旧机制取消后按
        /// GlobalStructureVersion 记忆，玩家不改结构就永远无法再出力且无任何反馈
        /// （2026-09-24 用户报障），已随统一分离入口删除：取消 = 撤销自动驾驶任务 +
        /// 退出驾驶并提示，重试 = 重新进入驾驶再按推进键。
        /// </summary>
        internal readonly HashSet<int> pendingSeparationOwnerIds = new HashSet<int>();
        private readonly HashSet<DriveSubject> pendingShuttleSeparations = new HashSet<DriveSubject>();

        private readonly Dictionary<DriveSubject, Action> pendingDepartures = new();
        internal void CancelDeparture(DriveSubject identity) => pendingDepartures.Remove(identity);

        internal void Reset()
        {
            dockingCleanupMaps.Clear();
            ResetStrategicGravshipState();
            pendingSeparationOwnerIds.Clear();
            pendingDepartures.Clear();
            pendingShuttleSeparations.Clear();
            pendingExternalForceSplits.Clear();
        }
    }
}
