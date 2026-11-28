using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// shuttle 船体帧中的一台虚拟推进器。position/force 都以舱体中心为原点，
    /// +X = 舱头（建筑朝向），+Y = 舱体左侧；force 的方向与长度分别是推力方向与
    /// 最大推力。注入 Map 时统一按舱体 Rot4 旋转，调用方不得再组合角点/方向。
    /// </summary>
    public class ShuttleThrusterConfig
    {
        public Vector2 position;
        public Vector2 force;
        public ThrusterVisualProfile visuals;
    }

    /// <summary>
    /// 跳帮 shuttle 的数值档位（modExtension，2026-09-27）：canBoard 与推进器布局放
    /// modExtensions 而非 comps——comps li 追加会与原版 PassengerShuttle patch 的
    /// CompSpaceShuttle 实例重复（TryGetComp 取首个），modExtensions 是允许追加的
    /// 字段族且原版无此项。读取唯一入口 = CompSpaceShuttle.CanBoard/ThrusterLayout。
    /// </summary>
    public class DefModExtension_BoardingProfile : DefModExtension
    {
        /// <summary>具备侵入式对接能力（跳帮特化）。</summary>
        public bool canBoard;
        public float boostMultiplier = 1.5f;

        /// <summary>
        /// 可选的完整虚拟推进器布局；非空时替换 CompProperties_SpaceShuttle 的默认表。
        /// 每项显式给出船体帧位置与推力矢量，数量和方向均不受限制。
        /// </summary>
        public List<ShuttleThrusterConfig> virtualThrusters;
    }

    /// <summary>
    /// 自动接入 shuttle 的生成布局：按空载与满载主轴加速度下限求最小主推，
    /// 再以旧通用表的比例同步缩放侧推与姿控。未声明 Mass 的 Def 使用脚印每格
    /// DefaultMassPerCell 的保守空载质量；已声明者仍使用 Def 基值。
    /// </summary>
    public static class ShuttleThrusterLayouts
    {
        private const float EdgeInset = 0.25f;
        public const float DefaultMassPerCell = 20f;
        private const float EmptyMainAccel = 12f;
        private const float LoadedMainAccel = 3f;
        private const float LegacyMainAccel = 2f;
        private const float LegacyLateralAccel = 0.5f;
        private const float YawAccel = 144f / (125f * 34f / 12f);

        public static float DefaultHullMass(IntVec2 size) =>
            Mathf.Max(1, size.x * size.z) * DefaultMassPerCell;

        public static float RequiredMainThrust(float hullMass, float payloadCapacity) =>
            Mathf.Max(hullMass * EmptyMainAccel,
                (hullMass + Mathf.Max(0f, payloadCapacity)) * LoadedMainAccel);

        public static List<ShuttleThrusterConfig> DeriveDefault(IntVec2 size, float hullMass,
            float payloadCapacity)
        {
            float mass = Mathf.Max(hullMass, 0.01f);
            // 船体帧 +X = 舱头（建筑 depth 轴），+Y = 舱体左侧（width 轴）。
            float halfLength = Mathf.Max(size.z * 0.5f - EdgeInset, 0.05f);
            float halfWidth = Mathf.Max(size.x * 0.5f - EdgeInset, 0.05f);
            float main = RequiredMainThrust(mass, payloadCapacity);
            float scale = main / (mass * LegacyMainAccel);
            float lateral = mass * LegacyLateralAccel * scale;
            // 船首右舷与船尾左舷两台成对出力，力偶 2×halfLength×attitude；
            // 矩形本征惯量与 ShipPhysics.MassIndex.AddBuilding 同式。
            float inertia = mass * (size.x * size.x + (float)size.z * size.z) / 12f;
            float attitude = YawAccel * inertia / (2f * halfLength) * scale;
            return new List<ShuttleThrusterConfig>
            {
                new ShuttleThrusterConfig { position = new Vector2(-halfLength, 0f), force = new Vector2(main, 0f) },
                new ShuttleThrusterConfig { position = new Vector2(halfLength, 0f), force = new Vector2(-main, 0f) },
                new ShuttleThrusterConfig { position = new Vector2(0f, -halfWidth), force = new Vector2(0f, lateral) },
                new ShuttleThrusterConfig { position = new Vector2(0f, halfWidth), force = new Vector2(0f, -lateral) },
                new ShuttleThrusterConfig { position = new Vector2(halfLength, -halfWidth), force = new Vector2(0f, attitude) },
                new ShuttleThrusterConfig { position = new Vector2(-halfLength, halfWidth), force = new Vector2(0f, -attitude) },
                new ShuttleThrusterConfig { position = new Vector2(halfLength, halfWidth), force = new Vector2(0f, -attitude) },
                new ShuttleThrusterConfig { position = new Vector2(-halfLength, -halfWidth), force = new Vector2(0f, attitude) },
            };
        }
    }
}
