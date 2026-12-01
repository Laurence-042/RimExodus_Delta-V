using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 原版逆重战略起降的唯一适配入口。世界选址、燃料、起飞登记、离场善后与降落
    /// 捕获共用这里解析的源地址和运行时状态；Harmony 只负责转发原版事件。
    /// </summary>
    internal sealed partial class ShipFlightTransitionService
    {
        private static readonly FieldInfo ControllerTakeoffTile =
            AccessTools.Field(typeof(WorldComponent_GravshipController), "takeoffTile");

        // 回归夹具直接置入起飞保护窗口以验证地图生命周期门禁；生产写入仍只在本类。
        internal Map pendingStrategicSourceMap;
        private PlanetTile pendingStrategicSourceAddress;

        private sealed class StrategicLandingCapture
        {
            internal readonly Building_GravEngine engine;
            internal readonly HashSet<IntVec3> cells;
            internal readonly SubstructureOwnership ownership;

            internal StrategicLandingCapture(Building_GravEngine engine, HashSet<IntVec3> cells,
                SubstructureOwnership ownership)
            {
                this.engine = engine;
                this.cells = cells;
                this.ownership = ownership;
            }
        }

        private StrategicLandingCapture strategicLandingCapture;

        /// <summary>
        /// 原版战略起飞从捕获源图开始到 TravelTo 放行前仍要用该图绘制过场；此窗口内
        /// 结构移除造成的暂时无承载状态不能触发地图生命周期回收。
        /// </summary>
        internal bool IsAwaitingStrategicTakeoff(Map map) => map != null
            && pendingStrategicSourceMap == map;

        /// <summary>
        /// Map 对应的唯一战略起点。真实 worldtile 保留自身 tile；Delta-V 口袋图从承载
        /// SpaceObject 的连续宇宙位姿求当前轨道星区。空轨道格无需 POI 或保留降落图。
        /// </summary>
        internal PlanetTile StrategicSourceAddress(Map map)
        {
            if (map != null && map.Tile.Valid) return map.Tile;
            if (!OrbitSphere.Valid) return PlanetTile.Invalid;
            SpaceObject owner = universe?.SpaceObjectOnMap(map);
            return owner == null ? PlanetTile.Invalid : OrbitSphere.TileFromDirection(owner.pose.position);
        }

        /// <summary>世界选址器两次 Map.Tile 读取共用的中央入口。</summary>
        internal static PlanetTile StrategicSelectionTile(Map map)
        {
            if (map == null || map.Tile.Valid) return map?.Tile ?? PlanetTile.Invalid;
            ShipFlightTransitionService transitions = Current.Game?.GetComponent<UniverseManager>()?.ShipTransitions;
            return transitions?.StrategicSourceAddress(map) ?? PlanetTile.Invalid;
        }

        internal void OpenStrategicDestinationPicker(CompPilotConsole console)
        {
            Map map = console?.parent?.Map;
            if (map == null || map.Tile.Valid) return;
            PlanetTile address = StrategicSourceAddress(map);
            if (address.Valid) CameraJumper.TryJump(address);
        }

        internal bool AllowStrategicTakeoff(Building_GravEngine engine, bool notifyPlayer = true)
        {
            if (engine?.Map == null) return true;
            ShipStructure structure = universe?.ShipStructure.StructureOf(engine);
            if (structure?.HasGravAnchor != true) return true;
            if (notifyPlayer)
                Messages.Message("DeltaV_GravAnchorBlocksFlight".Translate(),
                    MessageTypeDefOf.RejectInput, false);
            return false;
        }

        internal void RewriteStrategicSourceTile(Map map, ref PlanetTile from)
        {
            if (from.Valid) return;
            PlanetTile address = StrategicSourceAddress(map);
            if (address.Valid) from = address;
        }

        /// <summary>
        /// 降落放置前冻结 Gravship 自身 foundation，并登记同一集合的结构归属盖章。
        /// 地表 Map 不建立 Delta-V 容器，但仍保留 FoundationShip 的身份与归属。
        /// </summary>
        internal void BeginStrategicLanding(Gravship gravship, Map map, IntVec3 landingPos)
        {
            ReleaseStrategicLandingCapture();
            if (map == null || gravship?.Engine == null || universe == null) return;
            // 地面只为带 Delta-V 身份组件的飞船盖章；普通无身份结构保持原版行为。
            if (universe.FrameOf(map) == null
                && CompDeltaVPilotConsole.IdentityConsoleOf(gravship) == null) return;

            var cells = new HashSet<IntVec3>(gravship.Foundations.Count);
            foreach (IntVec3 cell in gravship.Foundations.Keys) cells.Add(cell + landingPos);

            SubstructureOwnership ownership = SubstructureOwnership.For(map);
            ownership.SetPendingStamp(cells, ResolveLandingOwnerId(gravship));
            strategicLandingCapture = new StrategicLandingCapture(gravship.Engine, cells, ownership);
        }

        private int ResolveLandingOwnerId(Gravship gravship)
        {
            if (gravship.Engine.Spawned)
            {
                SubstructureOwnership ownership = SubstructureOwnership.TryGet(gravship.Engine.Map);
                int owner = ownership?.OwnerAt(gravship.Engine.Position) ?? SubstructureOwnership.Unassigned;
                if (owner != SubstructureOwnership.Unassigned) return owner;
            }
            CompDeltaVPilotConsole identity = CompDeltaVPilotConsole.IdentityConsoleOf(gravship);
            return identity != null ? identity.ShipIdentityId(universe) : universe.AllocateOwnerId();
        }

        public bool TryGetLandingCaptureScope(Building_GravEngine engine, out HashSet<IntVec3> scope)
        {
            StrategicLandingCapture capture = strategicLandingCapture;
            scope = null;
            if (engine == null || capture == null || !ReferenceEquals(engine, capture.engine)) return false;
            scope = capture.cells;
            return true;
        }

        /// <summary>
        /// LandingEnded 的唯一收尾。未建立捕获状态的地表降落安全通过；已有状态直接清理
        /// 保存的归属组件，不再从可能失效或为空的 Map 反查。
        /// </summary>
        internal void CompleteStrategicLanding(Map landedMap)
        {
            ReleaseStrategicLandingCapture();
            MarkStrategicLandingWorksite(landedMap);
            Building_DockingPort.NotifyLandingSettled(landedMap);
        }

        private void ReleaseStrategicLandingCapture()
        {
            StrategicLandingCapture capture = strategicLandingCapture;
            strategicLandingCapture = null;
            capture?.ownership?.ClearPendingStamp();
        }

        internal bool MarkStrategicLandingWorksite(Map map)
        {
            if (map == null || (map.Tile.Valid && !map.Tile.LayerDef.isSpace)) return false;
            if (universe?.FrameOf(map) is not PoiState { kind: PoiKind.NativeParent }
                || !OrbitalHomePolicy.MarkWorksite(map)) return false;
            DeltaVPocketMapMetadata.Ensure(map).strategicDeparturePreserved = false;
            return true;
        }

        internal void HandleVanillaTakeoffFromDeltaVSource(Building_GravEngine engine,
            WorldComponent_GravshipController controller)
        {
            if (engine?.Map == null || universe == null) return;
            Map sourceMap = engine.Map;
            bool pocketSource = !sourceMap.Tile.Valid;
            if (!pocketSource && !sourceMap.Tile.LayerDef.isSpace) return;

            pendingStrategicSourceMap = sourceMap;
            pendingStrategicSourceAddress = StrategicSourceAddress(sourceMap);
            if (pocketSource && pendingStrategicSourceAddress.Valid)
                ControllerTakeoffTile?.SetValue(controller, pendingStrategicSourceAddress);

            SubstructureOwnership ownership = SubstructureOwnership.TryGet(sourceMap);
            int engineOwner = ownership?.OwnerAt(engine.Position) ?? SubstructureOwnership.Unassigned;
            List<Ship> shipsOnMap = ShipRegistry.FoundationShipsOnMap(sourceMap);
            Ship launcher = shipsOnMap.FirstOrDefault(s => s.ownerId == engineOwner);
            if (launcher.IsValid)
            {
                universe.Pilot.Exit(universe);
                universe.Autopilot.Cancel(DriveSubject.Of(launcher));
                HostColonistBarVisibility.NotifyDockingStateChanged();
            }
            DeltaVLog.Message(DeltaVLogModule.Core,
                $"vanilla strategic takeoff from {(pocketSource ? "pocket" : "tile")} map: " +
                $"source address sector {pendingStrategicSourceAddress}");
        }

        internal void HandleStrategicTravelDeparture()
        {
            Map sourceMap = pendingStrategicSourceMap;
            PlanetTile address = pendingStrategicSourceAddress;
            if (sourceMap == null) return;

            universe.QueueMapTransition(delegate
            {
                try
                {
                    if (universe == null) return;
                    bool sourceSurvived = !sourceMap.Disposed && Find.Maps.Contains(sourceMap);
                    if (sourceSurvived)
                        DeltaVPocketMapMetadata.Ensure(sourceMap).strategicDeparturePreserved = true;

                    Map sectorAddressMap = address.Valid && address.LayerDef.isSpace
                        ? Find.WorldObjects.MapParentAt(address)?.Map
                        : null;
                    universe.MapStates.PackDepartedSectorPois(address,
                        sourceSurvived ? sourceMap : null, sectorAddressMap);
                }
                finally
                {
                    if (pendingStrategicSourceMap == sourceMap) ClearPendingStrategicTakeoff();
                }
            });
        }

        private void ClearPendingStrategicTakeoff()
        {
            pendingStrategicSourceMap = null;
            pendingStrategicSourceAddress = PlanetTile.Invalid;
        }

        internal static Map StrategicDepartureWorldtileSource(Map sourceMap) =>
            sourceMap != null && sourceMap.Tile.Valid ? sourceMap : null;

        private void ResetStrategicGravshipState()
        {
            ReleaseStrategicLandingCapture();
            ClearPendingStrategicTakeoff();
        }
    }
}
