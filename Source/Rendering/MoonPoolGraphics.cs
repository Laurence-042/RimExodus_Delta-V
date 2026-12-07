using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    // The original atlas supplies the opaque rim and translucent inner bands.
    // The blue base remains an ordinary terrain material; do not tint the atlas again.
    [StaticConstructorOnStartup]
    public static class MoonPoolGraphics
    {
        private static Material rimAtlasMaterial;
        private static readonly Material[] SubMaterials = new Material[16];

        internal static int LinksAt(Map map, IntVec3 cell)
        {
            int mask = 0;
            for (int i = 0; i < 4; i++)
            {
                IntVec3 neighbor = cell + GenAdj.CardinalDirections[i];
                if (neighbor.InBounds(map)
                    && MoonPoolUtility.IsMoonPoolAt(map, neighbor))
                    mask |= 1 << i;
            }
            return mask;
        }

        public static Material RimMaterialFor(Map map, IntVec3 cell)
        {
            if (map == null) return null;
            if (rimAtlasMaterial == null)
            {
                Texture2D atlas = ContentFinder<Texture2D>.Get("Terrain/MoonPoolAtlas", false);
                if (atlas == null) return null;
                rimAtlasMaterial = MaterialPool.MatFrom(atlas, ShaderDatabase.Transparent, Color.white);
            }
            int mask = LinksAt(map, cell);
            return SubMaterials[mask] ??= MaterialAtlasPool.SubMaterialFromAtlas(
                rimAtlasMaterial, (LinkDirections)mask);
        }
    }

    public sealed class SectionLayer_MoonPool : SectionLayer
    {
        public SectionLayer_MoonPool(Section section) : base(section)
        {
            relevantChangeTypes = MapMeshFlagDefOf.Terrain;
        }

        public override bool Visible => ModsConfig.OdysseyActive;

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
            Map map = Map;
            float altitude = AltitudeLayer.Terrain.AltitudeFor() + 2f * Altitudes.AltInc;
            foreach (IntVec3 cell in section.CellRect)
            {
                if (map.terrainGrid.TerrainAt(cell) != MoonPoolUtility.MoonPoolTerrain) continue;
                Material material = MoonPoolGraphics.RimMaterialFor(map, cell);
                if (material == null || material == BaseContent.BadMat) continue;
                Printer_Plane.PrintPlane(this,
                    new Vector3(cell.x + 0.5f, altitude, cell.z + 0.5f),
                    Vector2.one, material, topVerticesAltitudeBias: 0f);
            }
            FinalizeMesh(MeshParts.All);
        }
    }
}
