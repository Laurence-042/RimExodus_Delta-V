using UnityEngine;

namespace DeltaV
{
    // Shared Cartesian influence templates, not damage or firing authorization.
    internal sealed class CombatThreatKernel
    {
        private const int Directions = 32, Side = 33, Plane = Side * Side;
        private readonly float[] values = new float[3 * 3 * Directions * Plane];
        internal long Bytes => values.LongLength * sizeof(float);
        private static float Rate(int bucket) => bucket == 0 ? .25f : bucket == 1 ? 1f : 4f;
        internal static int RateBucket(float rate) => rate < .5f ? 0 : rate < 2f ? 1 : 2;
        internal CombatThreatKernel()
        {
            for (int rate = 0; rate < 3; rate++)
            for (int cooldown = 0; cooldown < 3; cooldown++)
            for (int direction = 0; direction < Directions; direction++)
            for (int y = 0; y < Side; y++) for (int x = 0; x < Side; x++)
            {
                float dx = x / 16f - 1, dy = y / 16f - 1;
                float radial = Mathf.Max(0, 1 - dx * dx - dy * dy);
                float angle = SpaceTransform.WrapAngle(Mathf.Atan2(dy, dx) - direction * (2 * Mathf.PI / Directions));
                float delay = Mathf.Max(cooldown, Mathf.Abs(angle) / Rate(rate));
                values[((rate * 3 + cooldown) * Directions + direction) * Plane + y * Side + x] =
                    radial * radial * (.35f * Mathf.Max(0, 1 - delay / .5f) + .65f * Mathf.Max(0, 1 - delay / 3f));
            }
        }
        internal float Sample(Vector2 delta, float range, float direction, int rate, int cooldown)
        {
            if (range <= 0 || cooldown >= 3) return 0;
            float x = (delta.x / range + 1) * 16, y = (delta.y / range + 1) * 16;
            if (x < 0 || y < 0 || x >= Side - 1 || y >= Side - 1) return 0;
            float a = (direction / (2 * Mathf.PI) % 1 + 1) % 1 * Directions;
            int bin = Mathf.Min(Directions - 1, (int)a), pixel = (int)y * Side + (int)x;
            float t = a - bin;
            int offset = (rate * 3 + Mathf.Clamp(cooldown, 0, 2)) * Directions;
            return At((offset + bin) * Plane + pixel, x % 1, y % 1) * (1 - t)
                + At((offset + (bin + 1) % Directions) * Plane + pixel, x % 1, y % 1) * t;
        }
        private float At(int p, float x, float y) => (values[p] * (1 - x) + values[p + 1] * x) * (1 - y)
            + (values[p + Side] * (1 - x) + values[p + Side + 1] * x) * y;
    }
}
