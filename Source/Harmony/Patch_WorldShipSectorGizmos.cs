using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed class Command_WorldShipFocus : Command_Action
    {
        private readonly string identityLabel;
        public override string TopRightLabel => identityLabel;

        internal Command_WorldShipFocus(DriveSubject identity)
        {
            identityLabel = "#" + identity.key;
            groupable = false;
            alsoClickIfOtherInGroupClicked = false;
        }
    }

    internal static class WorldShipSectorGizmos
    {
        internal static IEnumerable<Gizmo> ForTile(PlanetTile tile)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe == null || !tile.Valid || !OrbitSphere.Valid
                || tile.Layer != OrbitSphere.Layer)
            {
                yield break;
            }

            foreach (ShipBase ship in WorldShipSectorOverlay.ShipsInSector(universe, tile))
            {
                DriveSubject identity = ship.Identity;
                Texture2D texture = WorldShipSectorOverlay.SilhouetteFor(ship);
                yield return new Command_WorldShipFocus(identity)
                {
                    defaultLabel = ship.Label,
                    defaultDesc = "DeltaV_WorldSectorShipGizmoDesc".Translate(ship.Label),
                    icon = texture,
                    defaultIconColor = Faction.OfPlayer?.Color ?? Color.white,
                    action = () => universe.FocusWorldSectorShip(identity)
                };
            }
        }
    }

    /// <summary>
    /// 选中真实 POI 后把同星区玩家舰船追加到原版世界 Gizmo 列表。MapParent.GetGizmos
    /// 是迭代器；惰性转发保证各派生 POI 的原有命令及其他 Mod 的 Postfix 继续组合。
    /// </summary>
    [HarmonyPatch(typeof(MapParent), nameof(MapParent.GetGizmos))]
    internal static class Patch_MapParent_GetGizmos_WorldSectorShips
    {
        internal static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result, MapParent __instance)
        {
            foreach (Gizmo gizmo in __result) yield return gizmo;
            if (Find.WorldSelector.SingleSelectedObject != __instance) yield break;
            foreach (Gizmo gizmo in WorldShipSectorGizmos.ForTile(__instance.Tile)) yield return gizmo;
        }
    }

    /// <summary>没有 POI 时，原版选中的空 worldtile 使用同一舰船 Gizmo 列表。</summary>
    [HarmonyPatch(typeof(Tile), nameof(Tile.GetGizmos))]
    internal static class Patch_Tile_GetGizmos_WorldSectorShips
    {
        internal static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result, Tile __instance)
        {
            foreach (Gizmo gizmo in __result) yield return gizmo;
            PlanetTile selected = Find.WorldSelector.SelectedTile;
            if (!selected.Valid || !ReferenceEquals(selected.Tile, __instance)) yield break;
            foreach (Gizmo gizmo in WorldShipSectorGizmos.ForTile(selected)) yield return gizmo;
        }
    }
}
