using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Delta-V 对太空地图家园身份的唯一策略入口。Vanilla 不接管原版判定，
    /// Suppressed 强制非家园；Established 只记录玩家用原版 Settlement 建立的
    /// 可逆轨道定居点，不伪造 Map.IsPlayerHome。
    /// </summary>
    internal static class OrbitalHomePolicy
    {
        internal static bool IsSpaceMap(Map map) => map != null && !map.Disposed
            && (map.Parent is ShipPocketParent_DeltaV
                || map.Tile.Valid && map.Tile.LayerDef?.isSpace == true);

        internal static bool TryOverrideIsPlayerHome(Map map, out bool result)
        {
            result = false;
            if (!IsSpaceMap(map)) return false;

            OrbitalHomeState state = StateOf(map);
            // Established 的真实 player Settlement 直接交回原版；旧 landing 标记只
            // 描述地图来源，不能再次压掉玩家已明确建立的家园。
            if (state == OrbitalHomeState.Established && IsEstablished(map)) return false;
            if (map.Parent is ShipPocketParent_DeltaV
                || state == OrbitalHomeState.Suppressed
                || map.wasSpawnedViaGravShipLanding)
            {
                return true;
            }
            return false;
        }

        internal static bool SuppressesHome(Map map) =>
            TryOverrideIsPlayerHome(map, out bool result) && !result;

        internal static bool IsEstablished(Map map)
        {
            if (StateOf(map) != OrbitalHomeState.Established
                || map?.Parent is not Settlement settlement
                || !TryNativePoi(map, out PoiState poi))
                return false;
            return poi.nativeParent == settlement && poi.dormantNativeParent != null;
        }

        internal static bool IsWorldTileSettlementCandidate(Map map)
        {
            if (map == null || map.Disposed || map.Parent is ShipPocketParent_DeltaV
                || !map.Tile.Valid || map.Tile.LayerDef?.isSpace != true)
                return false;
            return TryNativePoi(map, out PoiState poi) && poi.nativeParent == map.Parent;
        }

        /// <summary>
        /// 降落／共同作业只写入同一份 Map metadata。已有显式定居点，或原本就由
        /// 原版认定为家园的预设轨道殖民地，不因另一艘飞船抵达而失去家园身份。
        /// </summary>
        internal static bool MarkWorksite(Map map)
        {
            if (!IsSpaceMap(map)) return false;
            DeltaVPocketMapMetadata metadata = DeltaVPocketMapMetadata.Ensure(map);
            if (metadata == null) return false;
            metadata.worksite = true;
            if (metadata.orbitalHomeState == OrbitalHomeState.Established)
                return true;

            bool inheritedHome = metadata.orbitalHomeState == OrbitalHomeState.Vanilla
                && !map.wasSpawnedViaGravShipLanding && HasVanillaParentHome(map);
            if (!inheritedHome) metadata.orbitalHomeState = OrbitalHomeState.Suppressed;
            return true;
        }

        internal static bool AllowVanillaSettleTile(Map map) => !IsSpaceMap(map);

        internal static bool TryEstablish(Map map, Thing anchor)
        {
            if (!IsWorldTileSettlementCandidate(map) || !TryNativePoi(map, out PoiState poi))
            {
                Messages.Message("DeltaV_OrbitalSettlementRequiresWorldTile".Translate(),
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }
            DeltaVPocketMapMetadata metadata = DeltaVPocketMapMetadata.Ensure(map);
            if (metadata == null || metadata.orbitalHomeState != OrbitalHomeState.Suppressed
                || poi.dormantNativeParent != null || poi.nativeParent is not MapParent nativeParent
                || !nativeParent.Spawned)
                return false;

            // 原版 SettleTile 的公开原语负责 Settlement 类型、命名、世界登记、
            // Tale 与 Ideology 记账。唯一差异是旧 parent 不能 Destroy，否则取消
            // 定居时无从恢复；Map 切换后用原版 holder 暂时 Remove 它。
            Settlement settlement = SettleUtility.AddNewHome(map.Tile, Faction.OfPlayer);
            map.info.parent = settlement;
            poi.dormantNativeParent = nativeParent;
            poi.nativeParent = settlement;
            settlement.questTags = nativeParent.questTags;
            nativeParent.Notify_MyMapSettled(map);
            Find.WorldObjects.Remove(nativeParent);
            settlement.Notify_MyMapSettled(map);
            if (nativeParent is Settlement attackedSettlement)
            {
                TaggedString letterText = "";
                SettlementUtility.AffectRelationsOnAttacked(attackedSettlement, ref letterText);
            }

            OrbitalPoiRegistry.EnsureForMap(Current.Game?.GetComponent<UniverseManager>(), map);
            metadata.orbitalHomeState = OrbitalHomeState.Established;
            Find.ColonistBar?.MarkColonistsDirty();
            Find.LetterStack.ReceiveLetter("DeltaV_OrbitalSettlementCompletedLabel".Translate(),
                "DeltaV_OrbitalSettlementCompletedText".Translate(settlement.LabelCap),
                LetterDefOf.NeutralEvent, anchor != null
                    ? new LookTargets(anchor) : new LookTargets(map.Parent));
            return true;
        }

        internal static void Unset(Map map)
        {
            DeltaVPocketMapMetadata metadata = map?.GetComponent<DeltaVPocketMapMetadata>();
            if (metadata?.orbitalHomeState != OrbitalHomeState.Established
                || map.Parent is not Settlement settlement
                || !TryNativePoi(map, out PoiState poi)
                || poi.nativeParent != settlement
                || poi.dormantNativeParent is not MapParent nativeParent
                || nativeParent.Destroyed || nativeParent.Spawned)
                return;

            string settlementLabel = settlement.LabelCap;
            map.info.parent = nativeParent;
            poi.nativeParent = nativeParent;
            poi.dormantNativeParent = null;
            settlement.Destroy();
            Find.WorldObjects.Add(nativeParent);
            nativeParent.FinalizeLoading();
            OrbitalPoiRegistry.EnsureForMap(Current.Game?.GetComponent<UniverseManager>(), map);
            metadata.orbitalHomeState = OrbitalHomeState.Suppressed;
            Find.ColonistBar?.MarkColonistsDirty();
            Messages.Message("DeltaV_OrbitalSettlementUnsetDone".Translate(settlementLabel),
                MessageTypeDefOf.NeutralEvent, false);
        }

        /// <summary>当前地点永久消失时释放不在 WorldObjectsHolder 内的深存档 parent。</summary>
        internal static void ReleaseDormantParent(PoiState poi)
        {
            MapParent dormant = poi?.dormantNativeParent;
            if (dormant == null) return;
            poi.dormantNativeParent = null;
            if (!dormant.Destroyed) dormant.Destroy();
        }

        internal static void NotifyAnchorCountChanged(Map map, int before, int after)
        {
            // 初始化索引直接走 RegisterBuilding，不进入本通知；这里只处理真实运行时 1→0 边沿。
            if (before <= 0 || after != 0 || !IsEstablished(map)) return;
            Find.LetterStack.ReceiveLetter("DeltaV_OrbitalSettlementAnchorLostLabel".Translate(),
                "DeltaV_OrbitalSettlementAnchorLostText".Translate(map.Parent.LabelCap),
                LetterDefOf.NegativeEvent, new LookTargets(map.Parent));
        }

        private static OrbitalHomeState StateOf(Map map) =>
            map?.GetComponent<DeltaVPocketMapMetadata>()?.orbitalHomeState
                ?? OrbitalHomeState.Vanilla;

        private static bool TryNativePoi(Map map, out PoiState poi)
        {
            poi = Current.Game?.GetComponent<UniverseManager>()?.FrameOf(map) as PoiState;
            return poi is { kind: PoiKind.NativeParent };
        }

        private static bool HasVanillaParentHome(Map map)
        {
            MapParent parent = map?.Parent;
            Faction player = Faction.OfPlayerSilentFail;
            return parent != null && player != null && parent.Faction == player
                && parent.def?.canBePlayerHome == true;
        }
    }
}
