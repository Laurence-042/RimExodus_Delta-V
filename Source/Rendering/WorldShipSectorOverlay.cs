using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 原版星球视图只表达“哪些星区有玩家舰船”：按真实 worldtile 多边形绘制一圈边框，
    /// 不再把同星区的每艘船投影成可点击剪影。具体成员由选中 POI／空 tile 后的 Gizmo
    /// 列表表达。星区归组每次从真实位姿派生，不持久化；边框 Mesh 与 Gizmo 剪影均是
    /// 可丢弃运行时缓存。
    /// </summary>
    public static class WorldShipSectorOverlay
    {
        private const float OutlineInset = 0.12f;
        private const float AltitudeOffset = 0.045f;
        private const byte OutlineAlpha = 210;

        internal readonly struct SectorShipAddress
        {
            internal readonly DriveSubject Identity;
            internal readonly PlanetTile Tile;

            internal SectorShipAddress(DriveSubject identity, PlanetTile tile)
            {
                Identity = identity;
                Tile = tile;
            }
        }

        internal sealed class SectorShipGroup
        {
            internal readonly PlanetTile Tile;
            internal readonly List<DriveSubject> Members;

            internal SectorShipGroup(PlanetTile tile, List<DriveSubject> members)
            {
                Tile = tile;
                Members = members;
            }
        }

        private sealed class SilhouetteCache
        {
            internal Texture2D texture;
            internal bool initialized;
            internal System.IDisposable structureChanges;
            internal Map map;
            internal Rot4 rotation;
        }

        private static readonly Dictionary<PlanetTile, Mesh> SectorMeshes =
            new Dictionary<PlanetTile, Mesh>();
        private static readonly Dictionary<DriveSubject, PlanetTile> SectorHints =
            new Dictionary<DriveSubject, PlanetTile>();
        private static readonly Dictionary<DriveSubject, SilhouetteCache> Silhouettes =
            new Dictionary<DriveSubject, SilhouetteCache>();
        private static readonly List<Vector3> TileVertices = new List<Vector3>();
        private static Game cachedGame;

        public static void DrawPlayerShipSectors(UniverseManager universe)
        {
            if (universe == null || !WorldRendererUtility.WorldSelected
                || !DebugViewSettings.drawWorldObjects || !OrbitSphere.Valid
                || PlanetLayer.Selected != OrbitSphere.Layer)
            {
                return;
            }

            EnsureCurrentGame();
            foreach (SectorShipGroup group in SectorShipGroups(universe))
            {
                Mesh mesh = MeshFor(group.Tile);
                if (mesh != null)
                {
                    Graphics.DrawMesh(mesh, Vector3.zero, Quaternion.identity,
                        WorldMaterials.VertexColorTransparent, WorldCameraManager.WorldLayer);
                }
            }
        }

        internal static List<SectorShipGroup> SectorShipGroups(UniverseManager universe)
        {
            if (universe == null || !OrbitSphere.Valid) return new List<SectorShipGroup>();
            EnsureCurrentGame();
            DriveSubject approach = universe.Approach.FlowTarget.Identity;
            IEnumerable<SectorShipAddress> addresses = universe.PlayerWorldSectorShips()
                .Where(ship => ship.IsValid && ship.Identity != approach)
                .Select(ship => new SectorShipAddress(ship.Identity, SectorOf(ship)))
                .Where(address => address.Tile.Valid);
            return GroupSectorShips(addresses);
        }

        internal static List<SectorShipGroup> GroupSectorShips(IEnumerable<SectorShipAddress> source)
        {
            return source.Where(address => address.Tile.Valid)
                .GroupBy(address => address.Tile)
                .OrderBy(group => group.Key.tileId)
                .Select(group => new SectorShipGroup(group.Key, group
                    .Select(address => address.Identity)
                    .Distinct()
                    .OrderBy(identity => identity.key)
                    .ThenBy(identity => identity.shuttle)
                    .ToList()))
                .ToList();
        }

        internal static List<ShipBase> ShipsInSector(UniverseManager universe, PlanetTile tile)
        {
            if (universe == null || !tile.Valid || !OrbitSphere.Valid
                || tile.Layer != OrbitSphere.Layer)
            {
                return new List<ShipBase>();
            }

            EnsureCurrentGame();
            DriveSubject approach = universe.Approach.FlowTarget.Identity;
            return universe.PlayerWorldSectorShips()
                .Where(ship => ship.IsValid && ship.Identity != approach
                    && SectorOf(ship) == tile)
                .OrderByDescending(ship => ship.Map == Find.CurrentMap)
                .ThenBy(ship => ship.Label)
                .ThenBy(ship => ship.Identity.key)
                .ThenBy(ship => ship.Identity.shuttle)
                .ToList();
        }

        internal static Texture2D SilhouetteFor(ShipBase ship)
        {
            if (!ship.IsValid) return null;
            EnsureCurrentGame();
            if (!Silhouettes.TryGetValue(ship.Identity, out SilhouetteCache cached)
                || !cached.initialized || cached.map != ship.Map
                || cached.rotation != ship.Anchor.Rotation)
            {
                RebuildFor(ship);
                Silhouettes.TryGetValue(ship.Identity, out cached);
            }
            return cached?.texture;
        }

        public static void RebuildFor(ShipBase ship)
        {
            if (!ship.IsValid) return;
            EnsureCurrentGame();
            if (!Silhouettes.TryGetValue(ship.Identity, out SilhouetteCache cached))
            {
                cached = new SilhouetteCache();
                Silhouettes.Add(ship.Identity, cached);
            }
            Release(cached);
            cached.initialized = true;
            cached.structureChanges = ship.StructuralState?.Watch(
                ShipStructureAspect.Foundation | ShipStructureAspect.Ownership
                | ShipStructureAspect.Primary | ShipStructureAspect.Footprint
                | ShipStructureAspect.Membership | ShipStructureAspect.Representation,
                _ => cached.initialized = false);
            cached.map = ship.Map;
            cached.rotation = ship.Anchor.Rotation;

            Map map = ship.Map;
            if (map == null || map.Disposed) return;
            HashSet<IntVec3> cells = ship.GetType() == typeof(FoundationShip)
                ? ship.StructuralState?.Foundation : null;
            cells ??= new HashSet<IntVec3>(ship.HullCells);
            if (cells.Count == 0) return;
            cached.texture = ShipSilhouette.BuildTexture(cells,
                $"DeltaV_WorldSectorShipGizmo_{ship.Identity}");
        }

        internal static void ForgetShip(DriveSubject identity)
        {
            SectorHints.Remove(identity);
            if (!Silhouettes.TryGetValue(identity, out SilhouetteCache cached)) return;
            Release(cached);
            Silhouettes.Remove(identity);
        }

        public static void ClearRuntimeCaches()
        {
            foreach (Mesh mesh in SectorMeshes.Values)
            {
                if (mesh != null) Object.Destroy(mesh);
            }
            SectorMeshes.Clear();
            SectorHints.Clear();
            foreach (SilhouetteCache cached in Silhouettes.Values) Release(cached);
            Silhouettes.Clear();
            cachedGame = null;
        }

        private static PlanetTile SectorOf(ShipBase ship)
        {
            PlanetLayer layer = OrbitSphere.Layer;
            if (!ship.IsValid || !OrbitSphere.LayerUsable(layer)) return PlanetTile.Invalid;
            if (!SectorHints.TryGetValue(ship.Identity, out PlanetTile hint)) hint = PlanetTile.Invalid;
            PlanetTile tile = OrbitSphere.TileFromDirection(layer,
                ShipRegistry.ShipPose(ship).position, hint);
            if (tile.Valid) SectorHints[ship.Identity] = tile;
            else SectorHints.Remove(ship.Identity);
            return tile;
        }

        private static Mesh MeshFor(PlanetTile tile)
        {
            if (SectorMeshes.TryGetValue(tile, out Mesh mesh) && mesh != null) return mesh;
            mesh = BuildOutlineMesh(tile);
            if (mesh != null) SectorMeshes[tile] = mesh;
            return mesh;
        }

        private static Mesh BuildOutlineMesh(PlanetTile tile)
        {
            if (!tile.Valid) return null;
            TileVertices.Clear();
            Find.WorldGrid.GetTileVertices(tile, TileVertices);
            if (TileVertices.Count < 3) return null;

            Vector3 origin = tile.Layer.Origin;
            Vector3 centerDirection = Find.WorldGrid.GetTileCenter(tile).normalized;
            var vertices = new List<Vector3>(TileVertices.Count * 2);
            var colors = new List<Color32>(TileVertices.Count * 2);
            var triangles = new List<int>(TileVertices.Count * 6);
            Color color = Faction.OfPlayer?.Color ?? Color.white;
            var vertexColor = new Color32(
                (byte)Mathf.RoundToInt(color.r * 255f),
                (byte)Mathf.RoundToInt(color.g * 255f),
                (byte)Mathf.RoundToInt(color.b * 255f), OutlineAlpha);

            for (int i = 0; i < TileVertices.Count; i++)
            {
                Vector3 source = TileVertices[i];
                Vector3 outerDirection = source.normalized;
                Vector3 innerDirection = Vector3.Slerp(outerDirection, centerDirection, OutlineInset).normalized;
                float radius = source.magnitude;
                vertices.Add(origin + source + outerDirection * AltitudeOffset);
                vertices.Add(origin + innerDirection * radius + innerDirection * AltitudeOffset);
                colors.Add(vertexColor);
                colors.Add(vertexColor);
            }

            for (int i = 0; i < TileVertices.Count; i++)
            {
                int outer = i * 2;
                int inner = outer + 1;
                int nextOuter = ((i + 1) % TileVertices.Count) * 2;
                int nextInner = nextOuter + 1;
                triangles.Add(nextOuter);
                triangles.Add(outer);
                triangles.Add(inner);
                triangles.Add(nextInner);
                triangles.Add(nextOuter);
                triangles.Add(inner);
            }

            var mesh = new Mesh { name = $"DeltaV_PlayerShipSector_{tile}" };
            mesh.SetVertices(vertices);
            mesh.SetColors(colors);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void EnsureCurrentGame()
        {
            if (ReferenceEquals(cachedGame, Current.Game)) return;
            ClearRuntimeCaches();
            cachedGame = Current.Game;
        }

        private static void Release(SilhouetteCache cached)
        {
            cached.structureChanges?.Dispose();
            cached.structureChanges = null;
            if (cached.texture != null)
            {
                Object.Destroy(cached.texture);
                cached.texture = null;
            }
        }
    }
}
