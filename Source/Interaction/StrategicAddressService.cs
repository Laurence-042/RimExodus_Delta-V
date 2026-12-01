using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 世界地块占位与战略出发地址之间的唯一桥。真实地图以 Map.Tile 为地址；移动口袋图
    /// 保持 Invalid tile，并从承载它的 SpaceObject 位姿解析当前星区。世界选点会话只在
    /// 闭包中保存来源，确认目标后冻结地址；延迟离图只用短期运输组缓存交接同一值，
    /// 不创建额外世界占位，也不改写 Map/Thing.Tile。
    /// </summary>
    internal sealed class StrategicAddressService
    {
        private const int DepartureAddressLifetimeTicks = 2500;
        private readonly UniverseManager universe;
        private readonly Dictionary<long, PendingDepartureAddress> pendingDepartures = new();

        [ThreadStatic] private static StrategicTravelSession executing;

        private readonly struct PendingDepartureAddress
        {
            internal readonly PlanetTile tile;
            internal readonly int registeredTick;

            internal PendingDepartureAddress(PlanetTile tile, int registeredTick)
            {
                this.tile = tile;
                this.registeredTick = registeredTick;
            }
        }

        internal StrategicAddressService(UniverseManager universe)
        {
            this.universe = universe;
        }

        internal PlanetTile Resolve(Map map)
        {
            if (map != null && map.Tile.Valid) return map.Tile;
            if (map == null || map.Disposed || !OrbitSphere.Valid) return PlanetTile.Invalid;
            SpaceObject owner = universe?.SpaceObjectOnMap(map);
            return owner == null ? PlanetTile.Invalid : OrbitSphere.TileFromDirection(owner.pose.position);
        }

        /// <summary>
        /// 世界星区只提供战略地址；具体降落目标始终保留飞船身份。此查询不依赖
        /// WorldObject 占位，因此同一星区内的多个 Delta-V 口袋图都能成为候选。
        /// </summary>
        internal List<ShipBase> PlayerShipsInSector(PlanetTile tile, Map excludedMap = null)
        {
            if (universe == null || !tile.Valid || !OrbitSphere.Valid
                || tile.Layer != OrbitSphere.Layer)
            {
                return new List<ShipBase>();
            }

            return universe.PlayerWorldSectorShips()
                .Where(ship => ship.IsValid && ship.Map != excludedMap
                    && ship.Map?.Disposed == false && Resolve(ship.Map) == tile)
                .OrderBy(ship => ship.Label)
                .ThenBy(ship => ship.Identity.key)
                .ThenBy(ship => ship.Identity.kind)
                .ToList();
        }

        /// <summary>
        /// 在原版唯一的运输目标选项流上追加逐舰降落。只要星区内存在可用飞船，
        /// 原版空 tile 的“内容会丢失”哨兵就不再是合法选项；POI、商队等原选项保留。
        /// </summary>
        internal IEnumerable<FloatMenuOption> AddShipLandingOptions(
            IEnumerable<FloatMenuOption> original, PlanetTile tile,
            Action<PlanetTile, TransportersArrivalAction> launchAction,
            CompLaunchable launchable, bool isShuttle)
        {
            List<ShipBase> ships = isShuttle
                ? PlayerShipsInSector(tile, launchable?.parent?.Map)
                : new List<ShipBase>();
            string lostLabel = "TransportPodsContentsWillBeLost".Translate();
            foreach (FloatMenuOption option in original ?? Enumerable.Empty<FloatMenuOption>())
            {
                if (ships.Count > 0 && option.Label == lostLabel) continue;
                yield return option;
            }
            if (ships.Count == 0) yield break;

            for (int i = 0; i < ships.Count; i++)
            {
                ShipBase ship = ships[i];
                DriveSubject identity = ship.Identity;
                yield return new FloatMenuOption(
                    "DeltaV_LandShuttleOnShip".Translate(ship.Label),
                    () => BeginShipLandingTarget(tile, identity, launchAction, launchable));
            }
        }

        private void BeginShipLandingTarget(PlanetTile destinationTile, DriveSubject identity,
            Action<PlanetTile, TransportersArrivalAction> launchAction, CompLaunchable launchable)
        {
            ShipBase target = ShipRegistry.ShipByIdentity(identity);
            Map map = target?.Map;
            if (!target.IsValid || target.PlayerAccessLevel != PlayerAccessLevel.Player
                || map == null || map.Disposed || Resolve(map) != destinationTile)
            {
                Messages.Message("DeltaV_ShuttleDestinationShipUnavailable".Translate(),
                    MessageTypeDefOf.RejectInput, false);
                return;
            }

            SpaceObject frame = universe.FrameOf(map);
            if (frame == null)
            {
                Messages.Message("DeltaV_ShuttleDestinationShipUnavailable".Translate(),
                    MessageTypeDefOf.RejectInput, false);
                return;
            }

            Current.Game.CurrentMap = map;
            CameraJumper.TryHideWorld();
            ThingDef shuttleDef = launchable?.parent?.def ?? ThingDefOf.Shuttle;
            Rot4 rotation = shuttleDef.defaultPlacingRot;
            Find.Targeter.BeginTargeting(TargetingParameters.ForCell(), targetInfo =>
            {
                ShipBase current = ShipRegistry.ShipByIdentity(identity);
                if (!current.IsValid || current.PlayerAccessLevel != PlayerAccessLevel.Player
                    || current.Map != map || map.Disposed || Resolve(map) != destinationTile)
                {
                    Messages.Message("DeltaV_ShuttleDestinationShipUnavailable".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                    return;
                }
                launchAction(destinationTile, new TransportersArrivalAction_LandOnShip(
                    identity, frame.objectId, targetInfo.Cell, rotation));
            }, targetInfo =>
            {
                RoyalTitlePermitWorker_CallShuttle.DrawShuttleGhost(
                    targetInfo, map, shuttleDef, rotation);
            }, targetInfo =>
            {
                AcceptanceReport report = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(
                    targetInfo, map, shuttleDef, rotation);
                if (!report.Accepted)
                {
                    Messages.Message(report.Reason, new LookTargets(map.Parent),
                        MessageTypeDefOf.RejectInput, false);
                }
                return report.Accepted;
            }, null, null, CompLaunchable.TargeterMouseAttachment, true, null, _ =>
            {
                if (!shuttleDef.rotatable) return;
                if (KeyBindingDefOf.Designator_RotateRight.KeyDownEvent)
                    rotation = rotation.Rotated(RotationDirection.Clockwise);
                if (KeyBindingDefOf.Designator_RotateLeft.KeyDownEvent)
                    rotation = rotation.Rotated(RotationDirection.Counterclockwise);
            });
        }

        /// <summary>限定 transpiler 使用的静态入口；不得拿它替换全局 Map.Tile。</summary>
        internal static PlanetTile SelectionTile(Map map)
        {
            if (map == null || map.Tile.Valid) return map?.Tile ?? PlanetTile.Invalid;
            return Current.Game?.GetComponent<UniverseManager>()?.StrategicAddresses.Resolve(map)
                ?? PlanetTile.Invalid;
        }

        /// <summary>原版发射提交读取源地址时优先使用本次已确认会话。</summary>
        internal static PlanetTile LaunchTile(Map map)
        {
            StrategicTravelSession session = executing;
            if (session != null && session.SourceMap == map && session.FrozenTile.Valid)
                return session.FrozenTile;
            return SelectionTile(map);
        }

        internal static PlanetTile LaunchTile(Thing thing) => LaunchTile(thing?.Map);

        /// <summary>
        /// 原版 TryLaunch 只生成离图 Skyfaller；TravellingTransporters 在稍后的 LeaveMap
        /// 才创建。按原版运输组身份短暂保留确认时的来源地址，避免第二阶段重新读取
        /// 口袋图的 Invalid Map.Tile。缓存不轮询，注册和消费时顺手清理超时项。
        /// </summary>
        internal void RegisterDeparture(Map map, int groupId, PlanetTile tile)
        {
            int tick = Current.Game?.tickManager?.TicksGame ?? 0;
            PruneDepartures(tick);
            if (map == null || map.Disposed || groupId < 0 || !tile.Valid) return;
            pendingDepartures[DepartureKey(map.uniqueID, groupId)] =
                new PendingDepartureAddress(tile, tick);
        }

        internal bool TryTakeDeparture(Map map, int groupId, out PlanetTile tile)
        {
            tile = PlanetTile.Invalid;
            int tick = Current.Game?.tickManager?.TicksGame ?? 0;
            PruneDepartures(tick);
            if (map == null || groupId < 0
                || !pendingDepartures.Remove(DepartureKey(map.uniqueID, groupId), out PendingDepartureAddress pending))
                return false;
            tile = pending.tile;
            return tile.Valid;
        }

        /// <summary>FlyShipLeaving.LeaveMap 的限定入口；无缓存时仍从中央服务解析。</summary>
        internal static PlanetTile DepartureTile(FlyShipLeaving leaving)
        {
            Map map = leaving?.Map;
            StrategicAddressService addresses = Current.Game?.GetComponent<UniverseManager>()?.StrategicAddresses;
            return addresses != null && addresses.TryTakeDeparture(map, leaving.groupID, out PlanetTile frozen)
                ? frozen : SelectionTile(map);
        }

        private static long DepartureKey(int mapId, int groupId) =>
            ((long)(uint)mapId << 32) | (uint)groupId;

        private void PruneDepartures(int tick)
        {
            if (pendingDepartures.Count == 0) return;
            List<long> expired = null;
            foreach (KeyValuePair<long, PendingDepartureAddress> pair in pendingDepartures)
            {
                if (tick - pair.Value.registeredTick <= DepartureAddressLifetimeTicks) continue;
                (expired ??= new List<long>()).Add(pair.Key);
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++) pendingDepartures.Remove(expired[i]);
        }

        private void RegisterDepartureIfSpawned(Map map, int groupId, PlanetTile tile)
        {
            if (map?.Disposed != false || groupId < 0 || !tile.Valid) return;
            List<Thing> active = map.listerThings?.ThingsInGroup(ThingRequestGroup.ActiveTransporter);
            if (active == null || !active.Any(thing =>
                    thing is FlyShipLeaving leaving && leaving.groupID == groupId)) return;
            RegisterDeparture(map, groupId, tile);
        }

        internal void OpenDestinationPicker(Map map)
        {
            if (map == null || map.Tile.Valid) return;
            PlanetTile address = Resolve(map);
            if (address.Valid) CameraJumper.TryJump(address);
        }

        internal void Rewrite(Map map, ref PlanetTile address)
        {
            if (address.Valid) return;
            PlanetTile resolved = Resolve(map);
            if (resolved.Valid) address = resolved;
        }

        /// <summary>
        /// 只接管无 world tile 的 Delta-V 口袋图。原版选项生成、到达动作和 TryLaunch
        /// 保持原实现；本适配器只提供来源地址并把同一冻结值带入最终提交。
        /// </summary>
        internal bool TryOpenLaunchablePicker(CompLaunchable launchable,
            Action<PlanetTile, TransportersArrivalAction> launchAction, float? overrideFuelLevel)
        {
            ThingWithComps parent = launchable?.parent;
            Map map = parent?.Map;
            if (map == null || map.Tile.Valid || universe?.SpaceObjectOnMap(map) == null) return false;

            var session = new StrategicTravelSession(this, map, parent);
            PlanetTile initial = session.PreviewTile;
            if (!initial.Valid) return false;

            CompTransporter transporter = parent.TryGetComp<CompTransporter>();
            List<CompTransporter> group = transporter?.TransportersInGroup(map);
            if (transporter == null || group == null) return false;

            CameraJumper.TryJump(initial);
            Find.WorldSelector.ClearSelection();
            Find.WorldTargeter.BeginTargeting(
                target => ChooseLaunchTarget(session, target, launchable,
                    launchAction, overrideFuelLevel),
                canTargetTiles: true,
                CompLaunchable.TargeterMouseAttachment,
                !CaravanShuttleUtility.IsCaravanShuttle(transporter),
                () => DrawLaunchRange(session, launchable),
                target => LaunchTargetLabel(session, target, launchable,
                    launchAction, overrideFuelLevel),
                null, initial, showCancelButton: true);
            return true;
        }

        private static bool ChooseLaunchTarget(StrategicTravelSession session, GlobalTargetInfo target,
            CompLaunchable launchable, Action<PlanetTile, TransportersArrivalAction> launchAction,
            float? overrideFuelLevel)
        {
            List<IThingHolder> holders = CurrentHolders(launchable);
            if (!target.IsValid)
                return CompLaunchable.ChoseWorldTarget(target, session.PreviewTile, holders, 0,
                    launchAction, launchable, overrideFuelLevel);
            if (!session.TryFreeze())
            {
                Messages.Message("MessageTransportPodsDestinationIsInvalid".Translate(),
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }
            PlanetTile source = session.FrozenTile;
            int range = launchable.MaxLaunchDistanceEver(target.Tile.Layer);
            Action<PlanetTile, TransportersArrivalAction> wrapped = (tile, action) =>
                session.Execute(() => launchAction(tile, action));
            return CompLaunchable.ChoseWorldTarget(target, source, holders, range,
                wrapped, launchable, overrideFuelLevel);
        }

        private static void DrawLaunchRange(StrategicTravelSession session, CompLaunchable launchable)
        {
            PlanetTile source = session.PreviewTile;
            if (!source.Valid || Find.WorldSelector.SelectedLayer == null) return;
            PlanetTile center = Find.WorldSelector.SelectedLayer.GetClosestTile_NewTemp(source);
            int maximum = launchable.MaxLaunchDistanceEver(center.Layer);
            GenDraw.DrawWorldRadiusRing(center, maximum, CompPilotConsole.GetThrusterRadiusMat(center));
            if (launchable.Refuelable == null) return;
            int fueled = launchable.MaxLaunchDistanceAtFuelLevel(
                launchable.FuelLevel, Find.WorldSelector.SelectedLayer);
            if (fueled < maximum)
                GenDraw.DrawWorldRadiusRing(center, fueled, CompPilotConsole.GetFuelRadiusMat(center));
        }

        private static TaggedString LaunchTargetLabel(StrategicTravelSession session,
            GlobalTargetInfo target, CompLaunchable launchable,
            Action<PlanetTile, TransportersArrivalAction> launchAction, float? overrideFuelLevel)
        {
            PlanetTile source = session.PreviewTile;
            int range = target.Tile.Valid ? launchable.MaxLaunchDistanceEver(target.Tile.Layer) : 0;
            return CompLaunchable.TargetingLabelGetter(target, source, range, CurrentHolders(launchable),
                launchAction, launchable, overrideFuelLevel);
        }

        private static List<IThingHolder> CurrentHolders(CompLaunchable launchable)
        {
            ThingWithComps parent = launchable?.parent;
            List<CompTransporter> group = parent?.TryGetComp<CompTransporter>()
                ?.TransportersInGroup(parent.Map);
            return group?.Cast<IThingHolder>().ToList() ?? new List<IThingHolder>();
        }

        internal sealed class StrategicTravelSession
        {
            private readonly StrategicAddressService service;
            private readonly SpaceObject source;
            private readonly int representationVersion;
            private readonly Thing parent;
            internal Map SourceMap { get; }
            internal PlanetTile FrozenTile { get; private set; } = PlanetTile.Invalid;

            internal StrategicTravelSession(StrategicAddressService service, Map map, Thing parent)
            {
                this.service = service;
                SourceMap = map;
                this.parent = parent;
                source = service.universe?.SpaceObjectOnMap(map);
                representationVersion = source?.RepresentationVersion ?? -1;
            }

            internal PlanetTile PreviewTile => FrozenTile.Valid ? FrozenTile : service.Resolve(SourceMap);

            internal bool TryFreeze()
            {
                if (!StillValid()) return false;
                if (!FrozenTile.Valid) FrozenTile = service.Resolve(SourceMap);
                return FrozenTile.Valid;
            }

            internal void Execute(Action action)
            {
                if (!TryFreeze())
                {
                    Messages.Message("MessageTransportPodsDestinationIsInvalid".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                    return;
                }
                int groupId = parent?.TryGetComp<CompTransporter>()?.groupID ?? -1;
                StrategicTravelSession previous = executing;
                executing = this;
                try
                {
                    action?.Invoke();
                    service.RegisterDepartureIfSpawned(SourceMap, groupId, FrozenTile);
                }
                finally { executing = previous; }
            }

            private bool StillValid() => SourceMap != null && !SourceMap.Disposed
                && parent?.Spawned == true && parent.Map == SourceMap
                && service.universe?.SpaceObjectOnMap(SourceMap) == source
                && source?.RepresentationVersion == representationVersion;
        }
    }
}
