using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 统一容器碰撞核心（太空战架构 §3.3，唯一碰撞实现——弹丸/激光/侵入/PD 四消费方
    /// 共用，不得出现第二份求交或第二份己方排除规则）：
    /// - 碰撞面缓存：每容器「建筑/基架占用格集」（SpaceStructureRules 分类）+ 包围域，
    ///   经地图结构版本失效，弹体小图租用时单独释放缓存，
    ///   容器注销/图销毁释放（Forget/ClearCaches）；
    /// - 参与判定（tag）：主动方 = projectile tag 容器（IsActiveCollider）；被动方 =
    ///   任何有碰撞面的容器（有图即可被撞——飞船被弹体命中、PD 弹打导弹都是此路径）；
    /// - 求交（守方局部坐标，全部经 SpaceTransform 现有坐标入口）：宽相位（扫掠段 ×
    ///   守方包围域圆）→ 盾面与占用格求交 → 按束段距离结算最先接触；
    /// - 命中事件附带几何事实（一次性计算，参与方只消费不重算，§3.3）：命中 universe
    ///   点、两侧 building、入射方向、相对速度标量/矢量、入射角；
    /// - 结算 = 联合效果注册表（SpaceImpactEffects）对称分发，每容器各自后效；
    ///   一切销毁经 SweptBody.onSelfDestruct 回调由服务在帧边界执行——本核心不在
    ///   扫掠循环内注销任何容器；
    /// - tick 驱动，命中事件实例复用；舰炮按发射舰身份过滤本舰接触。
    /// </summary>
    public static partial class SpaceCollision
    {
        /// <summary>扫掠采样步长（格）。</summary>
        private const float SampleStep = 0.5f;

        /// <summary>
        /// 一次扫掠查询（弹丸/激光/侵入共用）。from→to 是本 tick 的扫掠段（universe
        /// 坐标）：普通弹体 = 积分前后位姿差；激光 = 炮口 → 散布方向 × 最大射程。
        /// </summary>
        public sealed class SweptBody
        {
            public SpaceObject attacker;
            public ThingDef projectileDef;
            /// <summary>有图弹体的 building 实例（无图型为 null；注册表键一律用 def）。</summary>
            public Thing attackerBuilding;
            /// <summary>发射容器。舰炮在该容器内按实际归属区分本舰和同图其他船。</summary>
            public SpaceObject excludeContainer;
            internal DriveSubject selfFire;
            internal DriveSubject fleetRoot;
            internal FleetCommandService fleets;
            internal bool SameFleet(DriveSubject member) => member.key > 0 && fleetRoot.key > 0
                && fleets.RootOf(member) == fleetRoot;
            internal bool PassesFleetHull(TargetView target, RayContact hit) =>
                selfFire.key == 0 && fleetRoot.key > 0 && SameFleet(target.ContactOwner(hit));
            /// <summary>指定撞击对象；侵入式 shuttle 只与已选目标结算，其他弹体为 null。</summary>
            public SpaceObject requiredDefender;
            /// <summary>
            /// 非敌对弹体互相穿过。用于并列发射架齐射：冷发射后的转弯轨迹可以交叉，
            /// 但敌方点防射束与来袭弹仍按派系敌意正常碰撞。
            /// </summary>
            public bool ignoreNonHostileProjectiles;
            internal bool laser;
            internal OrbitSphere.Direction fromDirection;
            public Vector3 from { get => fromDirection.Vector; set => fromDirection = new OrbitSphere.Direction(value).Normalized; }
            internal OrbitSphere.Direction toDirection;
            public Vector3 to { get => toDirection.Vector; set => toDirection = new OrbitSphere.Direction(value).Normalized; }
            /// <summary>弹体脚印等效半径（1×1 ≈ 0.71、2×1 ≈ 1.12）。</summary>
            public float sweepRadius = 0.71f;
            /// <summary>侵入艇只以艇首一排触发破拆；0 表示普通圆形弹体。</summary>
            public float noseHalfWidth;
            public float noseForwardOffset;
            /// <summary>伤害归因（TakeDamage/GenExplosion 的 instigator；敌意与战斗日志走原版链路）。</summary>
            public Thing launcher;
            public CompSpaceWeapon weapon;
            public SpaceDamageSource damageSource;
            public bool timedFuseActive;
            public float timedFuseRemaining;
            /// <summary>「自毁」后效执行回调（弹体服务闭包：标记死亡 + 帧边界销毁/归池）。</summary>
            public System.Action onSelfDestruct;
            /// <summary>
            /// Native map-projectile handoff. A true result means the owner accepted this
            /// confirmed structure contact and will retire/replay the attacker itself.
            /// </summary>
            public System.Func<SpaceObject, Thing, IntVec3, Vector3, Vector2, bool> onStructureImpact;
            /// <summary>结算死亡标记：跳过本弹体的后续事件（§3.5）。</summary>
            public bool dead;
            /// <summary>本 tick 是否产生命中（激光线段视觉取命中点而非全射程）。</summary>
            public bool resolvedHit;
            internal OrbitSphere.Direction resolvedHitUniverseDirection;
            public Vector3 resolvedHitUniverse { get => resolvedHitUniverseDirection.Vector; set => resolvedHitUniverseDirection = new OrbitSphere.Direction(value).Normalized; }
            /// <summary>命中守方容器（壳上命中特效的归属与聚焦判定）。</summary>
            public SpaceObject resolvedHitDefender;
            /// <summary>命中点守方 Map 连续局部坐标（聚焦图 InMap 音效定位用）。</summary>
            public Vector2 resolvedHitLocal;
            public IntVec3 resolvedHitCell;
            /// <summary>守方后效为爆炸（爆炸半径见 resolvedHitRadius）。</summary>
            public bool resolvedHitExplosive;
            /// <summary>护盾弧拦截命中。</summary>
            public bool resolvedHitShield;
            /// <summary>守方爆炸后效半径（非爆炸 = 0；特效尺寸与音效选型）。</summary>
            public float resolvedHitRadius;
            /// <summary>发射伤害倍率和可用于本次命中的有效动能比例。</summary>
            public float damageScale = 1f, energyFraction = 1f;
            public float armorPenetrationScale = 1f;
            public float mass = 1f, beamEnergyScale = 1f;
            /// <summary>「放置」后效回调（侵入 shuttle §7.5）：shuttle 服务闭包——
            /// 舱体放置在撞击位内侧偏移 + 容器销毁（帧边界）。</summary>
            public System.Action<SpaceObject, Vector3, Vector2> onPlace;
            /// <summary>本段击破后的续飞；只消耗有效动能余量，不重复按速度或穿甲扣预算。</summary>
            public bool continued;
            public bool didContinue;
            internal OrbitSphere.Direction continuePointDirection;
            public bool redirected;
            public bool didRedirect;
            public bool reflectedByShield;
            // Post-sweep certificate for collision scheduling. This is the conservative
            // endpoint clearance to every defender that was legal for this body.
            internal float schedulingClearance;
            internal OrbitSphere.Direction redirectPointDirection;
            public Vector2 redirectDirection;
            public float redirectRemaining;
            public System.Action<Vector3, Vector3, SpaceObject> onShieldRedirect;
            public System.Action<Vector3, SpaceObject, Vector2, Vector2, float, int> onShieldShatter;
            // Consumed synchronously after each resolved contact, before the next sweep.
            public System.Action<VisualContact> onVisualContact;
            // 已确认舰体接触的来源结构，只供共同命中后效读取。
            internal SpaceObject hullSource;
            internal Map hullSourceMap;
            internal int hullSourceVersion;
            internal IntVec3 hullSourceCell;
            internal HullImpactBatch hullBatch;
            internal System.Func<SpaceObject, float, SpacePose?> defenderStart;
            internal float sweepStartFraction;
            // 当前脚印采样选出的表面法线，随 RayContact 交给后效，不跨查询累积。
        }

        /// <summary>Read-only presentation snapshot; geometry and outcomes come from the resolving contact.</summary>
        public struct VisualContact
        {
            internal bool hullContact, hullDamaged, hullImpulse;
            public SpaceObject defender;
            public DriveSubject defenderSubject;
            public ThingDef projectileDef;
            public Vector3 position, pathFrom;
            public Vector2 localPoint, localDirection, localNormal;
            public float damageScale, explosionRadius;
            public bool explosive, nativeExplosion, destroyed, penetrated, missileDestroyed, shieldBroken, shieldEmergency;
            public SpaceShieldMode? shieldMode;
            public Vector2 shieldCenter;
            public Vector2 lineStart, lineEnd;
            public float shieldRadius;
        }

        /// <summary>命中事件（几何事实一次性计算；池化复用，调用方不得持有引用）。</summary>
        public sealed class ImpactEvent
        {
            internal TargetView target;
            internal TargetView Target => target.owner == defender ? target : TargetView.Of(defender);
            internal Vector2 HitLocal => Target.ToLocal(hitDefenderLocal);
            public SpaceObject attacker;
            public ThingDef projectileDef;
            public Thing launcher;
            public CompSpaceWeapon weapon;
            public SpaceDamageSource damageSource;
            public SpaceObject defender;
            public Thing defenderBuilding;
            public bool defenderIsSubstructure;
            public Vector3 hitUniverse;
            public Vector2 hitDefenderLocal;
            /// <summary>碰撞占用集选中的实际格；扫掠采样点可能位于相邻格。</summary>
            public IntVec3 hitCell;
            public Vector2 incidentDir;
            public Vector2 relativeVelocity;
            public float relativeSpeed;
            internal Vector2 contactNormal, contactLocalNormal;
            internal float contactFraction;
            internal bool hullDamaged, hullImpulse;
            internal HullImpactBatch hullBatch;
            public float incidenceAngleRad;
            /// <summary>发射伤害倍率和连续命中后的有效动能比例。</summary>
            public float damageScale = 1f, energyFraction = 1f;
            public float armorPenetrationScale = 1f;
            public float mass = 1f, beamEnergyScale = 1f;
            internal SpaceObject hullSource;
            internal Map hullSourceMap;
            internal int hullSourceVersion;
            internal IntVec3 hullSourceCell;
        }

        private static readonly ImpactEvent SharedEvent = new ImpactEvent();

        internal readonly struct SchedulingTarget
        {
            internal readonly SpaceObject owner;
            internal readonly OrbitSphere.Direction position;
            internal readonly float radius;
            internal readonly Faction faction;
            internal readonly bool activeCollider;
            internal readonly int representation;

            internal SchedulingTarget(SpaceObject owner, OrbitSphere.Direction position, float radius,
                Faction faction, bool activeCollider, int representation)
            {
                this.owner = owner;
                this.position = position;
                this.radius = radius;
                this.faction = faction;
                this.activeCollider = activeCollider;
                this.representation = representation;
            }
        }

        // Contributor default: one-cell-thick target prisms and spherical guard shields.
        private const float TargetHalfThickness = 0.5f;

        // Normal offset (cells) of a universe point from the target's structure plane.
        private static float TargetNormalOffset(SpaceObject defender, OrbitSphere.Direction point)
            => TargetNormalOffset(defender.pose, point);

        private static float TargetNormalOffset(SpacePose plane, OrbitSphere.Direction point)
        {
            // For unit directions, 1-dot(u,v) = |u-v|²/2; avoid cancellation near the plane.
            var delta = point.Normalized - plane.direction.Normalized;
            return (float)(0.5d * delta.LengthSquared * OrbitSphere.CellsPerRadian);
        }

        // Clips the swept segment to the target's 1-cell-thick prism. tOrigin/tSpan are fractions
        // of the original segment; false means the ray never enters the prism.
        private static bool ClipToTargetPrism(SweptBody body, SpaceObject defender,
            out float tOrigin, out float tSpan, out OrbitSphere.Direction from, out OrbitSphere.Direction to)
        {
            tOrigin = 0f;
            tSpan = 1f;
            from = body.fromDirection;
            to = body.toDirection;
            float half = TargetHalfThickness + body.sweepRadius;
            float n0 = TargetNormalOffset(defender, from);
            float n1 = TargetNormalOffset(defender, to);
            if (Mathf.Abs(n0) <= half && Mathf.Abs(n1) <= half) return true;
            float delta = n1 - n0;
            if (Mathf.Abs(delta) < 1e-6f)
            {
                return false;
            }
            float a = (-half - n0) / delta;
            float b = (half - n0) / delta;
            tOrigin = Mathf.Max(0f, Mathf.Min(a, b));
            float end = Mathf.Min(1f, Mathf.Max(a, b));
            tSpan = end - tOrigin;
            if (tSpan <= 0f)
            {
                return false;
            }
            from = body.fromDirection + (body.toDirection - body.fromDirection) * tOrigin;
            to = body.fromDirection + (body.toDirection - body.fromDirection) * (tOrigin + tSpan);
            return true;
        }

        // ---- 碰撞面缓存 ----

        /// <summary>
        /// 一段护盾弧（地图帧几何 + 原版容量 comp 引用；段5）。Active/容量按使用时
        /// 实读（供电/EMP/击破走原版状态机）；几何随容器姿态旋转（地图帧即船体帧）。
        /// </summary>
        public sealed class ShieldArc
        {
            public Vector2 center;
            public float radius;
            public float facing;
            public float span;
            public Building building;
            public CompProjectileInterceptor interceptor;
        }

        internal sealed partial class Surface
        {
            public byte[] kinds;
            public Thing[] buildings;
            public bool[] foundations;
            public Vector2 boundsCenter;
            public float boundsRadius;
            public bool anySolid;
            internal System.IDisposable Changes;
            internal readonly HashSet<IntVec3> ChangedCells = new HashSet<IntVec3>();
            internal bool NeedsHullSnapshot;

            internal void Apply(ShipStructureBatch batch)
            {
                foreach (ShipStructureChange change in batch.Changes)
                {
                    if (change.Aspect == ShipStructureAspect.ShieldGeometry
                        || change.Thing is Building building && building.TryGetComp<CompProjectileInterceptor>() != null)
                        shieldsDirty = true;
                    if (change.Aspect == ShipStructureAspect.ShieldGeometry) continue;
                    bool localized = false;
                    if (change.Before is CellRect previous)
                    {
                        ChangedCells.UnionWith(previous);
                        localized = true;
                    }
                    if (change.After is CellRect current)
                    {
                        ChangedCells.UnionWith(current);
                        localized = true;
                    }
                    if (change.Cell is IntVec3 cell)
                    {
                        ChangedCells.Add(cell);
                        localized = true;
                    }
                    if (!localized) NeedsHullSnapshot = true;
                }
            }
            public float hullRadius;
            public SpaceObject owner;
            public bool incremental;
            public bool shieldsDirty;
            public readonly List<ShieldArc> arcs = new List<ShieldArc>();
            public readonly List<CompSpaceShield> lineShields = new List<CompSpaceShield>();
        }

        private static readonly Dictionary<Map, Surface> Caches = new Dictionary<Map, Surface>();

        /// <summary>读档 / 场景重置时清空（可重建缓存纪律，AGENTS §15）。</summary>
        public static void ClearCaches()
        {
            foreach (Surface surface in Caches.Values) surface.Changes?.Dispose();
            Caches.Clear();
        }

        /// <summary>图销毁时释放（SpaceLifecycle.Forget 调用）。</summary>
        public static void Forget(Map map)
        {
            if (map == null || !Caches.TryGetValue(map, out Surface surface)) return;
            surface.Changes?.Dispose();
            Caches.Remove(map);
        }

        /// <summary>容器的碰撞面（需要炮口外推起点的发射侧也可查询）。</summary>
        private static Surface SurfaceFor(SpaceObject obj)
        {
            Map map = obj.map;
            if (!Caches.TryGetValue(map, out Surface surface))
            {
                surface = new Surface();
                Caches[map] = surface;
            }
            if (surface.Changes == null)
            {
                var index = Current.Game?.GetComponent<UniverseManager>()?.ShipStructure;
                surface.Changes = index?.WatchMap(map, ShipStructureAspect.Foundation | ShipStructureAspect.Terrain
                    | ShipStructureAspect.Footprint | ShipStructureAspect.Membership | ShipStructureAspect.Representation
                    | ShipStructureAspect.ShieldGeometry, surface.Apply);
            }
            bool rebuild = surface.owner != obj || surface.kinds == null || surface.NeedsHullSnapshot;
            if (rebuild || surface.ChangedCells.Count != 0)
            {
                if (!rebuild && surface.incremental && !obj.IsScattered)
                    surface.RefreshBlocks(map, surface.ChangedCells);
                else
                    RebuildHull(obj, surface);
                surface.ChangedCells.Clear();
                surface.NeedsHullSnapshot = false;
                surface.UpdateHullBounds(map);
                if (surface.shieldsDirty) RebuildShields(map, surface);
                UpdateShieldBounds(surface);
            }
            else if (surface.shieldsDirty)
            {
                RebuildShields(map, surface);
                UpdateShieldBounds(surface);
            }
            return surface;
        }

        /// <summary>容器的等效碰撞半径（包围域；发射侧外推炮口起点用）。</summary>
        public static float BoundsRadiusOf(SpaceObject obj)
        {
            return TargetView.Of(obj).BoundsRadius;
        }

        /// <summary>Conservative origin-centred bounds used by the projectile scheduler.</summary>
        internal static bool TryGetSchedulingBounds(SpaceObject obj, out float radius)
        {
            radius = 0f;
            TargetView target = TargetView.Of(obj);
            if (!target.Valid) return false;
            radius = target.OriginBoundsRadius;
            return radius > 0f && !float.IsNaN(radius) && !float.IsInfinity(radius);
        }

        /// <summary>以容器原点为圆心的保守包围半径，复用同一碰撞面，供站位留空。</summary>
        internal static float OriginBoundsRadiusOf(SpaceObject obj)
            => TargetView.Of(obj).OriginBoundsRadius;

        /// <summary>
        /// 调试显示读取碰撞系统实际正在使用的缓存，而不是另算一份近似碰撞体。
        /// 输出格为对象 Map 坐标；调用方经 SpaceTransform 投影到当前聚焦参考系。
        /// </summary>
        public static bool CollectDebugSurface(SpaceObject obj, List<IntVec3> occupied,
            out Vector2 boundsCenter, out float boundsRadius)
        {
            occupied.Clear();
            boundsCenter = Vector2.zero;
            boundsRadius = 0f;
            if (obj?.map == null || obj.map.Disposed) return false;
            Surface surface = SurfaceFor(obj);
            boundsCenter = surface.boundsCenter;
            boundsRadius = surface.boundsRadius;
            if (surface.kinds == null) return false;
            occupied.AddRange(surface.OccupiedCells());
            return occupied.Count > 0;
        }

        public readonly struct ShieldVisualSegment
        {
            public readonly Vector3 from;
            public readonly Vector3 to;
            public readonly SpaceShieldMode mode;

            public ShieldVisualSegment(Vector3 from, Vector3 to, SpaceShieldMode mode)
            {
                this.from = from;
                this.to = to;
                this.mode = mode;
            }
        }

        /// <summary>显示直接读取碰撞缓存中的盾实例及同一 GetSegment 几何。</summary>
        public static void CollectVisibleShieldSegments(SpaceObject obj,
            List<ShieldVisualSegment> output)
        {
            if (obj?.map == null || obj.map.Disposed) return;
            Surface surface = SurfaceFor(obj);
            foreach (CompSpaceShield shield in surface.lineShields)
            {
                if (shield.State != SpaceShieldState.LineActive) continue;
                shield.GetSegment(out Vector2 a, out Vector2 b, out _);
                output.Add(new ShieldVisualSegment(
                    SpaceTransform.MapPointToUniverse(obj, obj.map, a),
                    SpaceTransform.MapPointToUniverse(obj, obj.map, b), shield.mode));
            }
        }

        private static void RebuildHull(SpaceObject obj, Surface surface)
        {
            Map map = obj.map;
            int cells = map.cellIndices.NumGridCells;
            if (surface.kinds == null || surface.kinds.Length != cells)
            {
                surface.kinds = new byte[cells];
                surface.buildings = new Thing[cells];
                surface.foundations = new bool[cells];
            }
            else
            {
                // 重建是完整快照；不清空会让已摧毁建筑永久残留在窄相位占用格中。
                System.Array.Clear(surface.kinds, 0, surface.kinds.Length);
                System.Array.Clear(surface.buildings, 0, surface.buildings.Length);
                System.Array.Clear(surface.foundations, 0, surface.foundations.Length);
            }
            surface.ClearOccupancy(map);
            foreach (SpaceCollisionCell geometry in obj.CollisionCells)
            {
                if (geometry.kind != SpaceCellKind.Empty)
                    surface.SetCell(map, geometry.cell, geometry.kind, geometry.building);
            }
            surface.RebuildBoundary(map);
            surface.owner = obj;
            // The default map provider classifies the entire map. Custom providers
            // may omit valid cells and must be re-enumerated on invalidation.
            surface.incremental = obj is MapSpaceObject
                && obj.GetType().GetProperty(nameof(SpaceObject.CollisionCells)).DeclaringType == typeof(MapSpaceObject);
            surface.shieldsDirty = true;
        }

        private static void RebuildShields(Map map, Surface surface)
        {
            // 自建发生器在太空模式使用线盾，在地面模式与原版发生器一样
            // 使用拦截器的逐实例半径和状态。两种形态共用此碰撞面。
            surface.arcs.Clear();
            surface.lineShields.Clear();
            var index = Current.Game?.GetComponent<UniverseManager>()?.ShipStructure.For(map);
            if (index == null) return;
            foreach (CompProjectileInterceptor interceptor in index.All.Interceptors)
            {
                if (interceptor.parent is not Building building || !building.Spawned || building.Destroyed) continue;
                CompSpaceShield shield = building.TryGetComp<CompSpaceShield>();
                if (shield != null && shield.mode != SpaceShieldMode.Guard)
                {
                    surface.lineShields.Add(shield);
                    continue;
                }
                var arc = new ShieldArc
                {
                    center = shield?.GuardCenter ?? new Vector2(building.Position.x + building.def.Size.x * 0.5f,
                        building.Position.z + building.def.Size.z * 0.5f),
                    radius = interceptor.Props.radius,
                    facing = 0f,
                    span = Mathf.PI * 2f,
                    building = building,
                    interceptor = interceptor,
                };
                surface.arcs.Add(arc);
            }
            surface.shieldsDirty = false;
        }

        private static void UpdateShieldBounds(Surface surface)
        {
            surface.boundsRadius = surface.hullRadius;
            float arcBoost = 0f;
            foreach (var shield in surface.lineShields)
            {
                shield.GetSegment(out Vector2 a, out Vector2 b, out _);
                arcBoost = Mathf.Max(arcBoost, (a - surface.boundsCenter).magnitude
                    - surface.boundsRadius, (b - surface.boundsCenter).magnitude - surface.boundsRadius);
            }
            foreach (var arc in surface.arcs)
                arcBoost = Mathf.Max(arcBoost,
                    (arc.center - surface.boundsCenter).magnitude + arc.radius - surface.boundsRadius);
            if (arcBoost > 0f) surface.boundsRadius += arcBoost;
        }

        // ---- 扫掠与结算 ----

        /// <summary>
        /// 对全部在册弹体扫掠段求交并结算（GameComponentTick 容器积分之后调用——
        /// 先动后撞，消除一拍滞后）。注销/销毁不在本循环内发生（回调经帧边界）。
        /// </summary>
        internal static void SweepAndResolve(UniverseManager universe, List<SweptBody> bodies,
            IReadOnlyList<SchedulingTarget> targets, float targetMotion, SchedulingBuckets buckets)
        {
            if (universe == null) return;
            if (bodies.Count == 0) return;
            List<SpaceObject> objects = universe.objects;
            for (int b = 0; b < bodies.Count; b++)
            {
                SweptBody body = bodies[b];
                body.fleets = body.fleetRoot.key > 0 ? universe.Fleets : null;
                body.schedulingClearance = float.PositiveInfinity;
                if (body.dead || body.attacker == null
                    || body.attacker.Payload is AbstractMissile { InterceptionBody: null }) continue;
                Dictionary<SpaceObject, PassedContacts> passed = null;
                SweepContact? sameCell = null;
                for (int bounce = 0; bounce < 128 && !body.dead; bounce++)
                {
                    var segmentFrom = body.fromDirection;
                    SweepContact contact;
                    if (sameCell.HasValue) contact = sameCell.Value;
                    else if (!FindFirstContact(universe, objects, targets, targetMotion, buckets, body, ref passed, out contact))
                    {
                        if (body.timedFuseActive)
                            body.timedFuseRemaining -= OrbitSphere.ArcCells(segmentFrom, body.toDirection);
                        break;
                    }

                    if (contact.timedFuse)
                    {
                        body.timedFuseActive = false;
                        body.timedFuseRemaining = -1f;
                    }
                    else if (body.timedFuseActive)
                        body.timedFuseRemaining -= OrbitSphere.ArcCells(segmentFrom, contact.universeDirection);

                    body.redirected = false;
                    body.continued = false;
                    ResolveContactLayer(body, contact, out sameCell);
                    if (body.dead) break;
                    body.sweepStartFraction = contact.fraction;
                    if (body.continued)
                    {
                        // 不向前跳过距离：同心盾、贴合盾面与紧邻建筑必须逐个结算。
                        body.fromDirection = body.continuePointDirection;
                        body.didContinue = true;
                    }
                    else if (body.redirected)
                    {
                        ApplyRedirect(body, contact.defender);
                        passed?.Clear();
                    }
                    else break;
                    if (bounce == 127) body.toDirection = body.fromDirection;
                }
            }
        }

        private static bool FindFirstContact(UniverseManager universe, List<SpaceObject> objects,
            IReadOnlyList<SchedulingTarget> targets, float targetMotion, SchedulingBuckets buckets,
            SweptBody body, ref Dictionary<SpaceObject, PassedContacts> passed, out SweepContact first)
        {
            if (body.dead) { first = default; return false; }
            DriveSubject firingShip = body.damageSource.Attacker;
            bool hostileOnly = body.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>()?.hostileTargetsOnly == true;
            SpaceObject source = body.weapon != null && firingShip.key > 0
                ? universe.ObjectById(firingShip.objectId) : null;
            bool hasTimedFuse = TryFindTimedFuseContact(universe, objects, body, out SweepContact timedFuse);
            float ownMotion = ChordCells(body.fromDirection, body.toDirection);
            var bodyTo = body.toDirection.Normalized;
            while (true)
            {
                first = default;
                float nearest = float.PositiveInfinity;
                if (source != null)
                    ConsiderContact(universe, body, bodyTo, source, true, hostileOnly, default, false,
                        ownMotion, targetMotion, ref nearest, ref first, passed);
                {
                    bool allActive = hostileOnly || !body.ignoreNonHostileProjectiles || body.didRedirect;
                    for (int i = 0; i < buckets.Passive.Count; i++)
                    {
                        SchedulingTarget state = targets[buckets.Passive[i]];
                        if (state.owner == source) continue;
                        ConsiderContact(universe, body, bodyTo, state.owner, false, hostileOnly, state, true,
                            ownMotion, targetMotion, ref nearest, ref first, passed);
                    }
                    if (allActive)
                    {
                        for (int i = 0; i < buckets.Active.Count; i++)
                        {
                            SchedulingTarget state = targets[buckets.Active[i]];
                            ConsiderContact(universe, body, bodyTo, state.owner, false, hostileOnly, state, true,
                                ownMotion, targetMotion, ref nearest, ref first, passed);
                        }
                    }
                    else
                    {
                        foreach (var pair in buckets.ActiveByFaction)
                        {
                            Faction faction = pair.Key;
                            if (faction == null || faction == body.attacker.faction
                                || !AreHostile(body.attacker.faction, faction)) continue;
                            List<int> list = pair.Value;
                            for (int i = 0; i < list.Count; i++)
                            {
                                SchedulingTarget state = targets[list[i]];
                                ConsiderContact(universe, body, bodyTo, state.owner, false, hostileOnly, state, true,
                                    ownMotion, targetMotion, ref nearest, ref first, passed);
                            }
                        }
                        // AreHostile(null, non-null) is true; a null-faction active target is
                        // legal for a non-null attacker, and illegal for a null attacker.
                        if (body.attacker.faction != null)
                        {
                            for (int i = 0; i < buckets.ActiveNoFaction.Count; i++)
                            {
                                SchedulingTarget state = targets[buckets.ActiveNoFaction[i]];
                                ConsiderContact(universe, body, bodyTo, state.owner, false, hostileOnly, state, true,
                                    ownMotion, targetMotion, ref nearest, ref first, passed);
                            }
                        }
                    }
                }
                if (first.defender == null)
                {
                    if (hasTimedFuse) { first = timedFuse; return true; }
                    return false;
                }

                // A real collider at the same distance wins. The fuse only replaces a contact
                // that would otherwise happen strictly farther along the path.
                if (hasTimedFuse && timedFuse.fraction < nearest)
                {
                    first = timedFuse;
                    return true;
                }

                RayContact ray = first.ray;
                bool structure = ray.line == null && ray.guard == null;
                bool skipOwn = hostileOnly && structure && !first.target.FactionAt(ray.building, ray.cell).HostileTo(body.attacker.faction);
                if (!skipOwn && structure && (first.defender == source || body.fleetRoot.key > 0 && body.selfFire.key == 0))
                {
                    DriveSubject member = first.target.ContactOwner(ray);
                    skipOwn = first.defender == source && firingShip.key > 0 && member == firingShip
                        && (body.selfFire.key == 0 || first.target.map != null
                            && (ray.building == body.launcher || ray.kind == SpaceCellKind.Substructure))
                        || body.selfFire.key == 0 && body.SameFleet(member);
                }
                if (!skipOwn && (first.timedFuse || ray.kind == SpaceCellKind.Empty
                    || SpaceImpactEffects.HitTest(body.projectileDef, ray.kind, ray.building, first.effect)))
                {
                    if (!first.timedFuse)
                    {
                        PassedContacts previous = null;
                        passed?.TryGetValue(first.defender, out previous);
                        var confirmed = ConfirmedStructureContact(first.target.map, ray, previous?.buildings);
                        if (confirmed.building != ray.building && (!hostileOnly
                            || first.target.FactionAt(confirmed.building, confirmed.cell).HostileTo(body.attacker.faction)))
                        {
                            first.ray = confirmed;
                            first.effect = SpaceImpactEffects.Resolve(body.projectileDef, confirmed.building.def);
                        }
                    }
                    return true;
                }

                if (!skipOwn && first.props?.continuousBeam != true && DeltaVLog.Enabled(DeltaVLogModule.Combat))
                    DeltaVLog.Message(DeltaVLogModule.Combat,
                        $"pass-through: {body.projectileDef?.defName} past " +
                        (ray.building?.def.defName ?? "substructure") + $" at {ray.cell} of '{first.defender.label}'");

                passed ??= new Dictionary<SpaceObject, PassedContacts>();
                if (!passed.TryGetValue(first.defender, out PassedContacts rejected))
                    passed.Add(first.defender, rejected = new PassedContacts());
                if (ray.building != null)
                    (rejected.buildings ??= new HashSet<Thing>()).Add(ray.building);
                else
                    (rejected.foundations ??= new HashSet<IntVec3>()).Add(ray.cell);
            }
        }

        internal static float ChordCells(OrbitSphere.Direction a, OrbitSphere.Direction b) =>
            ChordCellsFrom(a.Normalized, b);

        // a is normalized once per query; preserve contributor endpoint reuse in cell geometry.
        private static float ChordCellsFrom(OrbitSphere.Direction a, OrbitSphere.Direction b) =>
            (float)System.Math.Sqrt(OrbitSphere.ChordVectorNormalized(a, b.Normalized).LengthSquared);

        private static bool NearSegment(SweptBody body, OrbitSphere.Direction center, float margin)
        {
            var a = body.fromDirection.Normalized;
            var b = body.toDirection.Normalized;
            var c = center.Normalized;
            var ab = OrbitSphere.ChordVectorNormalized(a, b);
            var ac = OrbitSphere.ChordVectorNormalized(a, c);
            double length2 = ab.LengthSquared; // cells²
            // Only an exactly zero segment is a point; no scale-dependent length cutoff.
            double t = length2 == 0d ? 0d
                : System.Math.Max(0d, System.Math.Min(1d, OrbitSphere.Direction.Dot(ac, ab) / length2));
            return (ac - ab * t).LengthSquared <= (double)margin * margin;
        }

        private static void ConsiderContact(UniverseManager universe, SweptBody body, OrbitSphere.Direction bodyTo,
            SpaceObject defender, bool sourceStructure, bool hostileOnly, SchedulingTarget state, bool hasState,
            float ownMotion, float targetMotion, ref float nearest, ref SweepContact first,
            Dictionary<SpaceObject, PassedContacts> passed)
        {
            if (defender == null) return;
            if (defender == body.attacker) return;
            if (!sourceStructure && defender == body.excludeContainer) return;
            if (body.requiredDefender != null && defender != body.requiredDefender) return;
            if (defender.IsScattered) return;
            if (!hostileOnly && !sourceStructure && body.ignoreNonHostileProjectiles && !body.didRedirect
                && (hasState ? state.activeCollider : defender.IsActiveCollider)
                && !AreHostile(body.attacker.faction, hasState ? state.faction : defender.faction)) return;
            if (hasState)
            {
                if (defender.RepresentationVersion != state.representation) return;
                if (body.laser)
                {
                    // A laser's long segment makes the origin-centred clearance bound useless
                    // (it passes nearly every target). Use the point-to-segment distance
                    // instead; the certificate is skipped for lasers anyway.
                    float margin = state.radius + body.sweepRadius + 0.5f;
                    if (!NearSegment(body, state.position, margin)) return;
                }
                else
                {
                    // The 3D sweep is a straight chord between this tick's endpoints, so the
                    // certificate and prefilter use chord cells consistently.
                    float earlier = ChordCellsFrom(bodyTo, state.position)
                        - state.radius - body.sweepRadius - 0.5f;
                    if (earlier < body.schedulingClearance) body.schedulingClearance = earlier;
                    if (earlier > ownMotion + targetMotion + 0.5f) return;
                }
            }
            TargetView target = TargetView.Of(defender);
            if (!target.Valid || universe.Projectiles.CollisionRetired(defender)) return;
            if (!hasState)
            {
                float clearance = ChordCellsFrom(bodyTo, defender.pose.direction)
                    - target.OriginBoundsRadius - body.sweepRadius - 0.5f;
                if (clearance < body.schedulingClearance) body.schedulingClearance = clearance;
            }
            PassedContacts missed = null;
            passed?.TryGetValue(defender, out missed);
            SweepContact candidate;
            if (target.map != null && universe.Generation?.IsGenerating(target.map) == true
                || !target.TrySweep(body, sourceStructure, missed, out candidate)) return;
            float distance = candidate.fraction;
            if (first.defender != null && (distance > nearest
                || (distance == nearest && defender.objectId >= first.defender.objectId))) return;
            nearest = distance;
            first = candidate;
        }

        private static bool TryFindTimedFuseContact(UniverseManager universe, List<SpaceObject> objects,
            SweptBody body, out SweepContact contact)
        {
            contact = default;
            if (!body.timedFuseActive || body.timedFuseRemaining < 0f) return false;
            Vector2 segment = OrbitSphere.Offset(body.fromDirection, body.toDirection);
            float length = segment.magnitude;
            if (float.IsNaN(length) || float.IsInfinity(length))
            {
                segment = Vector2.zero;
                length = 0f;
            }
            if (body.timedFuseRemaining > length + 1e-4f) return false;
            Vector2 direction = length > 1e-6f ? segment / length
                : new Vector2(Mathf.Cos(body.attacker.pose.angle), Mathf.Sin(body.attacker.pose.angle));
            float along = Mathf.Clamp(body.timedFuseRemaining, 0f, length);
            var point = OrbitSphere.Move(body.fromDirection, direction * along);
            float fraction = Mathf.Lerp(body.sweepStartFraction, 1f,
                length > 1e-6f ? along / length : 0f);
            bool found = false;
            var props = body.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>();
            for (int i = 0; i < objects.Count; i++)
            {
                SpaceObject defender = objects[i];
                bool firingFrame = body.weapon != null && body.damageSource.IsValid
                    && defender?.objectId == body.damageSource.Attacker.objectId;
                if (defender == null || defender == body.attacker || !firingFrame && defender == body.excludeContainer
                    || defender.IsScattered || universe.Projectiles.CollisionRetired(defender)
                    || defender.map == null || universe.Generation?.IsGenerating(defender.map) == true) continue;
                TargetView target = TargetView.Of(defender);
                if (body.defenderStart?.Invoke(defender, fraction) is SpacePose pose)
                    target = target.AtPose(pose);
                float normal = TargetNormalOffset(target.pose, point);
                if (Mathf.Abs(normal) > TargetHalfThickness) continue;
                if (!target.TryTimedTerrain(point, direction, out RayContact ray,
                    out Vector2 localDirection)) continue;
                if (props?.hostileTargetsOnly == true && !target.FactionAt(ray.building, ray.cell).HostileTo(body.attacker.faction)) continue;
                if (firingFrame && target.BelongsTo(body.damageSource.Attacker, ray)
                    && (body.selfFire.key == 0 || ray.building == body.launcher)) continue;
                if (body.PassesFleetHull(target, ray)) continue;
                if (found && defender.objectId >= contact.defender.objectId) continue;
                found = true;
                contact = new SweepContact
                {
                    target = target,
                    defender = defender,
                    ray = ray,
                    universeDirection = point,
                    direction = localDirection,
                    fraction = fraction,
                    remainingLength = Mathf.Max(0f, length - along),
                    effect = SpaceImpactEffects.Resolve(body.projectileDef, ray.building?.def),
                    props = props,
                    timedFuse = true
                };
            }
            if (!found) body.timedFuseActive = false;
            return found;
        }

        private static bool AreHostile(Faction first, Faction second)
        {
            if (first == null || second == null) return first != second;
            return first.HostileTo(second) || second.HostileTo(first);
        }

        internal sealed class PassedContacts
        {
            internal HashSet<Thing> buildings;
            internal HashSet<IntVec3> foundations;
        }

        internal struct SweepContact
        {
            internal TargetView target;
            internal SpaceObject defender;
            internal RayContact ray;
            internal OrbitSphere.Direction universeDirection;
            internal Vector3 universePoint { get => universeDirection.Vector; set => universeDirection = new OrbitSphere.Direction(value).Normalized; }
            internal Vector2 direction, lineStart, lineEnd;
            internal float remainingLength;
            internal float fraction;
            internal SpaceImpactEffectDef effect;
            internal CompProperties_SpaceProjectile props;
            internal bool timedFuse;
        }

        private static bool TrySweepEntity(SweptBody body, TargetView target, HashSet<Thing> passed,
            out SweepContact contact)
        {
            contact = default;
            if (passed?.Contains(target.entity) == true) return false;
            float tOrigin = 0f, tSpan = 1f;
            var sweepFrom = body.fromDirection;
            var sweepTo = body.toDirection;
            if (!ClipToTargetPrism(body, target.owner,
                out tOrigin, out tSpan, out sweepFrom, out sweepTo)) return false;
            Vector2 from = target.FromUniverse(sweepFrom);
            if (body.defenderStart?.Invoke(target.owner, body.sweepStartFraction) is SpacePose start)
                from = SpaceTransform.UniverseToShipLocal(start, sweepFrom);
            Vector2 delta = target.FromUniverse(sweepTo) - from;
            float length = delta.magnitude;
            if (!float.IsFinite(length) || length < 1e-6f) return false;
            Vector2 direction = delta / length;
            if (!TryEntityFootprint(target.entity, from, direction, length, body.sweepRadius, out RayContact ray))
                return false;
            float alongLocal = Mathf.Clamp01(Vector2.Distance(from, ray.point) / length);
            float fraction = Mathf.Lerp(body.sweepStartFraction, 1f, tOrigin + alongLocal * tSpan);
            if (body.defenderStart?.Invoke(target.owner, fraction) is SpacePose impactPose)
                target = target.AtPose(impactPose);
            contact = new SweepContact
            {
                target = target,
                defender = target.owner, ray = ray, direction = direction,
                universeDirection = target.ToDirection(ray.point),
                fraction = fraction,
                remainingLength = Mathf.Max(0f, length - Vector2.Distance(from, ray.point)),
                effect = SpaceImpactEffects.Resolve(body.projectileDef, target.entity.def),
                props = body.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>()
            };
            return true;
        }

        private static bool TryEntityFootprint(Thing entity, Vector2 from, Vector2 direction,
            float length, float radius, out RayContact ray)
        {
            ray = default;
            if (entity == null || entity.Destroyed || length <= 0f || direction.sqrMagnitude < 1e-8f) return false;
            Vector2 half = entity.def.Size.ToVector2() * .5f;
            float near = 0f, far = length;
            Vector2 extent = half + new Vector2(radius, radius);
            if (!ClipAxis(from.x, direction.x, extent.x, ref near, ref far)
                || !ClipAxis(from.y, direction.y, extent.y, ref near, ref far)) return false;
            float along = radius > 0f ? Mathf.Floor(near / SampleStep) * SampleStep : near;
            float end = Mathf.Min(length, Mathf.Ceil(far / SampleStep) * SampleStep);
            for (;; along = Mathf.Min(along + SampleStep, end))
            {
                Vector2 point = from + direction * along;
                Vector2 nearest = new Vector2(Mathf.Clamp(point.x, -half.x, half.x),
                    Mathf.Clamp(point.y, -half.y, half.y));
                if (radius == 0f || (point - nearest).sqrMagnitude <= radius * radius)
                {
                    Vector2 normal = Mathf.Abs(direction.x) >= Mathf.Abs(direction.y)
                        ? new Vector2(-Mathf.Sign(direction.x), 0f) : new Vector2(0f, -Mathf.Sign(direction.y));
                    ray = new RayContact(point, normal, IntVec3.Invalid, SpaceCellKind.Building, entity);
                    return true;
                }
                if (along >= end) return false;
            }
        }

        private static bool ClipAxis(float origin, float direction, float extent, ref float near, ref float far)
        {
            if (Mathf.Abs(direction) < 1e-6f) return Mathf.Abs(origin) <= extent;
            float a = (-extent - origin) / direction;
            float b = (extent - origin) / direction;
            near = Mathf.Max(near, Mathf.Min(a, b));
            far = Mathf.Min(far, Mathf.Max(a, b));
            return near <= far;
        }

        private static bool TrySweepContact(SweptBody body, SpaceObject defender, Map defMap, bool sourceStructure,
            PassedContacts missed, out SweepContact contact)
        {
            contact = default;
            Surface surface = SurfaceFor(defender);
            if (!surface.anySolid) return false;
            float tOrigin = 0f, tSpan = 1f;
            var sweepFrom = body.fromDirection;
            var sweepTo = body.toDirection;
            if (!ClipToTargetPrism(body, defender,
                out tOrigin, out tSpan, out sweepFrom, out sweepTo)) return false;
            Vector2 fromLocal = SpaceTransform.UniverseToMapPoint(defender, defMap, sweepFrom);
            if (body.defenderStart?.Invoke(defender, body.sweepStartFraction) is SpacePose start)
                fromLocal = SpaceTransform.ShipLocalOrigin(defMap) + SpaceTransform.UniverseToShipLocal(start, sweepFrom);
            Vector2 toLocal = SpaceTransform.UniverseToMapPoint(defender, defMap, sweepTo);
            Vector2 delta = toLocal - fromLocal;
            float length = delta.magnitude;
            if (!float.IsFinite(length) || length < 1e-6f) return false;
            Vector2 dir = delta / length;

            Vector2 toCenter = surface.boundsCenter - fromLocal;
            float projection = Vector2.Dot(toCenter, dir);
            float distanceToCenter = (toCenter - dir * Mathf.Clamp(projection, 0f, length)).magnitude;
            if (distanceToCenter > surface.boundsRadius + body.sweepRadius + 0.5f) return false;

            float sampleLength = length;
            var projectileProps = body.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>();
            RayContact ray = default;
            Vector2 lineStart = default, lineEnd = default;
            float arcFraction = -1f;
            bool filterShields = sourceStructure || body.fleetRoot.key > 0 || projectileProps?.hostileTargetsOnly == true;
            if (projectileProps?.ignoresShields != true)
            {
                if (surface.lineShields.Count > 0 && TryFindLineHit(surface, fromLocal, dir, length, projectileProps,
                    out CompSpaceShield line, out Vector2 linePoint, out Vector2 lineNormal,
                    out float lineAlong, out lineStart, out lineEnd, filterShields
                        ? shield => shield.State == SpaceShieldState.LineActive
                            && !IgnoreShield(shield.parent) : null))
                {
                    sampleLength = lineAlong;
                    ray = new RayContact(linePoint, lineNormal, IntVec3.Invalid, SpaceCellKind.Empty, line.parent, line: line);
                }
                if (surface.arcs.Count > 0 && TryFindArcHit3D(body, defender, defMap, surface, fromLocal, dir, length,
                    out ShieldArc arc, out Vector2 point, out float arcAlong, out arcFraction,
                    filterShields ? shield => CompSpaceShield.CanAbsorbGuard(shield.interceptor) && shield.interceptor.Active
                        && !IgnoreShield(shield.building) : null)
                    && arcAlong < sampleLength)
                {
                    sampleLength = arcAlong;
                    ray = new RayContact(point, (point - arc.center).normalized, IntVec3.Invalid,
                        SpaceCellKind.Empty, arc.building, guard: arc);
                }
                else arcFraction = -1f;
            }

            Vector2 footprintDirection = dir;
            bool IgnoreShield(Thing shield)
            {
                if (projectileProps?.hostileTargetsOnly == true)
                    return !TargetView.Of(defender).FactionAt(shield, shield.Position).HostileTo(body.attacker.faction);
                DriveSubject member = ShipRegistry.ShipOf(shield).Identity;
                return sourceStructure && member == body.damageSource.Attacker || body.SameFleet(member);
            }
            if (body.noseHalfWidth > 0f && body.attackerBuilding != null)
            {
                Vector2 forward = SpaceTransform.Rotate(Vector2.right,
                    ShipOrientation.AngleFromRot4(body.attackerBuilding.Rotation));
                var nose = SpaceTransform.ShipLocalDirection(body.attacker.pose, forward);
                footprintDirection = (SpaceTransform.UniverseToMapPoint(defender, defMap, nose)
                    - SpaceTransform.UniverseToMapPoint(defender, defMap, body.attacker.pose.direction)).normalized;
            }
            float near = Mathf.Max(0f, projection - surface.boundsRadius - body.sweepRadius - SampleStep);
            if (TryFindHullContact(body, defMap, surface, fromLocal, dir, footprintDirection,
                near, sampleLength, missed?.buildings, missed?.foundations, null, false, out RayContact hull))
                ray = hull;
            if (ray.kind == SpaceCellKind.Empty && ray.line == null && ray.guard == null) return false;

            float fraction;
            if (arcFraction >= 0f && ray.guard != null)
                fraction = Mathf.Lerp(body.sweepStartFraction, 1f, Mathf.Clamp01(arcFraction));
            else
            {
                float alongLocal = length > 1e-6f
                    ? Mathf.Clamp01(Vector2.Distance(fromLocal, ray.point) / length) : 0f;
                fraction = Mathf.Lerp(body.sweepStartFraction, 1f, tOrigin + alongLocal * tSpan);
            }
            var target = TargetView.Of(defender);
            if (body.defenderStart?.Invoke(defender, fraction) is SpacePose impactPose)
                target = target.AtPose(impactPose);
            contact = new SweepContact
            {
                target = target,
                defender = defender,
                ray = ray,
                universeDirection = target.ToDirection(target.ToLocal(ray.point)),
                direction = dir,
                lineStart = lineStart,
                lineEnd = lineEnd,
                remainingLength = length - sampleLength,
                fraction = fraction,
                effect = ray.line == null ? SpaceImpactEffects.Resolve(body.projectileDef, ray.building?.def,
                    shieldSurface: ray.guard != null) : null,
                props = projectileProps
            };
            return true;
        }

        private static void ApplyRedirect(SweptBody body, SpaceObject defender)
        {
            body.onShieldRedirect?.Invoke(body.from, body.redirectPointDirection.Vector, defender);
            body.fromDirection = OrbitSphere.Move(body.redirectPointDirection, body.redirectDirection * 0.03f);
            body.toDirection = OrbitSphere.Move(body.fromDirection, body.redirectDirection * body.redirectRemaining);
            body.didRedirect = true;
            body.excludeContainer = null;
        }

        private static void ResolveContact(SweptBody body, SweepContact contact) =>
            ResolveContactLayer(body, contact, out _);

        private static void ResolveContactLayer(SweptBody body, SweepContact contact, out SweepContact? sameCell)
        {
            sameCell = null;
            SpaceObject defender = contact.defender;
            TargetView target = contact.target;
            if (!target.Valid) return;
            Map defMap = target.map;
            RayContact ray = contact.ray;
            Vector2 dir = contact.direction;
            Vector2 p = ray.point;
            var projectileProps = contact.props;
            if (ray.kind != SpaceCellKind.Empty)
            {
                IntVec3 bestCell = ray.cell;
                SpaceCellKind bestKind = ray.kind;
                Thing bestThing = ray.building;
                SpaceImpactEffectDef effect = contact.effect;
                ImpactEvent evt = SharedEvent;
                evt.attacker = body.attacker;
                evt.hullSource = body.hullSource;
                evt.hullSourceMap = body.hullSourceMap;
                evt.hullSourceVersion = body.hullSourceVersion;
                evt.hullSourceCell = body.hullSourceCell;
                evt.hullBatch = body.hullBatch;
                evt.hullDamaged = evt.hullImpulse = false;
                evt.projectileDef = body.projectileDef;
                evt.launcher = body.launcher;
                evt.weapon = body.weapon;
                evt.damageSource = body.damageSource;
                evt.defender = defender;
                evt.target = target;
                evt.defenderBuilding = bestThing;
                evt.defenderIsSubstructure = !contact.timedFuse && bestKind == SpaceCellKind.Substructure;
                evt.hitDefenderLocal = target.ToBackend(p);
                evt.hitCell = bestCell;
                evt.hitUniverse = contact.universePoint;
                evt.incidentDir = dir;
                evt.relativeVelocity = SpaceTransform.RelativeVelocityAtContact(body.attacker.pose, target.pose, evt.hitUniverse);
                evt.relativeSpeed = evt.relativeVelocity.magnitude;
                if (SpaceShieldProjectileBehavior.IsKinetic(projectileProps) && evt.relativeSpeed > .0001f)
                    evt.incidentDir = target.DirectionFromUniverse(evt.hitUniverse, evt.relativeVelocity);
                evt.damageScale = body.damageScale;
                evt.energyFraction = body.energyFraction;
                evt.armorPenetrationScale = body.armorPenetrationScale;
                evt.mass = body.mass; evt.beamEnergyScale = body.beamEnergyScale;

                // 入射角：按扫掠进入面推导法线（法线指向来侧；基架格同规则，不设第二套约定）。
                Vector2 normal = body.hullSource != null ? ray.normal : Mathf.Abs(evt.incidentDir.x) >= Mathf.Abs(evt.incidentDir.y)
                    ? new Vector2(-Mathf.Sign(evt.incidentDir.x), 0f)
                    : new Vector2(0f, -Mathf.Sign(evt.incidentDir.y));
                evt.incidenceAngleRad = SpaceTransform.IncidenceAngle(evt.incidentDir, normal);
                evt.contactFraction = contact.fraction;
                evt.contactLocalNormal = ray.normal;
                evt.contactNormal = body.hullSource != null
                    ? target.DirectionToUniverse(p, ray.normal) : Vector2.zero;

                // 对称结算（§3.5）：每个参与容器各自解析自己的后效。
                body.resolvedHit = true;
                body.resolvedHitUniverseDirection = contact.universeDirection;
                body.resolvedHitDefender = defender;
                body.resolvedHitLocal = target.ToBackend(p);
                body.resolvedHitCell = bestCell;
                var defenderPart = effect?.defenderEffect;
                float blastRadius = SpaceImpactEffects.ExplosionRadius(defenderPart, body.mass);
                body.resolvedHitExplosive = defenderPart != null
                    && defenderPart.kind == ImpactEffectKind.DamageMap
                    && (blastRadius > 0f
                        || defenderPart.penetrationLayers?.Count > 0
                        && defenderPart.penetrationLayers[0].halfWidth > 0);
                body.resolvedHitShield = false;
                body.resolvedHitRadius = body.resolvedHitExplosive
                    ? Mathf.Max(blastRadius,
                        defenderPart.penetrationLayers?.Count > 0
                            ? defenderPart.penetrationLayers[0].halfWidth : 0f) : 0f;
                if (body.onStructureImpact?.Invoke(defender, bestThing, bestCell,
                    evt.hitUniverse, evt.incidentDir) == true)
                {
                    body.resolvedHitExplosive = false;
                    body.resolvedHitShield = false;
                    body.resolvedHitRadius = 0f;
                    PublishVisualContact(body, target, new VisualContact
                    {
                        defender = defender, projectileDef = body.projectileDef,
                        position = evt.hitUniverse, pathFrom = body.from,
                        localPoint = p, localDirection = dir, localNormal = normal,
                        damageScale = 1f
                    });
                    body.dead = true;
                    return;
                }
                if (projectileProps?.continuousBeam != true && DeltaVLog.Enabled(DeltaVLogModule.Combat)) DeltaVLog.Message(DeltaVLogModule.Combat,
                    $"impact: {body.projectileDef?.defName} -> " +
                    (evt.defenderIsSubstructure
                        ? $"substructure {bestCell}"
                        : $"'{evt.defenderBuilding?.def.defName ?? "rock"}' @{bestCell}") +
                    $" on '{defender.label}' (v_rel {evt.relativeSpeed:F1}, incidence " +
                    $"{evt.incidenceAngleRad * Mathf.Rad2Deg:F0}°)");
                float durabilityScale = SpaceImpactEffects.DurabilityScale(effect, evt.defenderBuilding);
                // 毁伤会清掉基架归属，声音所需身份必须在结算前捕获。
                ShipBase struckShip = defMap != null && bestThing != null ? ShipRegistry.ShipOf(bestThing) : ShipBase.Invalid;
                DriveSubject struckSubject = struckShip.IsValid ? struckShip.Identity
                    : new DriveSubject(defender.objectId, defMap?.GetComponent<SubstructureOwnership>()?.OwnerAt(bestCell) ?? 0);
                float remaining = SpaceImpactEffects.ApplyToDefender(evt, effect?.defenderEffect, durabilityScale);
                body.resolvedHitUniverseDirection = contact.universeDirection;
                PublishVisualContact(body, target, new VisualContact
                {
                    hullContact = body.hullSource != null, hullDamaged = evt.hullDamaged, hullImpulse = evt.hullImpulse,
                    defender = defender, projectileDef = body.projectileDef,
                    defenderSubject = struckSubject,
                    position = evt.hitUniverse, pathFrom = body.from,
                    localPoint = p, localDirection = dir, localNormal = normal,
                    damageScale = body.damageScale * body.energyFraction, explosive = body.resolvedHitExplosive,
                    nativeExplosion = defMap != null && blastRadius > 0f
                        && !(defenderPart.penetrationLayers?.Count > 0),
                    explosionRadius = body.resolvedHitRadius, penetrated = remaining > 0f,
                    destroyed = bestThing?.Destroyed == true
                        || bestKind == SpaceCellKind.Substructure && !SubstructureOwnership.HasFoundation(defMap, bestCell),
                    missileDestroyed = bestThing?.Destroyed == true
                        && bestThing.def.GetCompProperties<CompProperties_SpaceProjectile>()?.guided == true
                });
                if (ContinueAfterImpact(body, remaining, contact.universeDirection))
                {
                    // The building and the deck below it share one confirmed contact.
                    if (defenderPart?.kind == ImpactEffectKind.DamageMap && defenderPart.penetrates
                        && TrySameCellContinuation(defMap, ray, out RayContact next)
                        && !(body.weapon != null && body.damageSource.IsValid && body.selfFire.key == 0
                            && target.BelongsTo(body.damageSource.Attacker, next))
                        && !body.PassesFleetHull(target, next))
                    {
                        contact.ray = next;
                        contact.effect = SpaceImpactEffects.Resolve(body.projectileDef, next.building?.def);
                        sameCell = contact;
                    }
                    return;
                }
                ApplyAttackerOutcome(body, effect, defender, evt.hitUniverse, evt.hitDefenderLocal);
                return;
            }

            if (ray.line is CompSpaceShield lineShield)
            {
                Vector3 hit = contact.universePoint;
                Vector2 linePoint = ray.point;
                Vector2 lineNormal = ray.normal;
                if (lineShield.mode == SpaceShieldMode.Kinetic)
                {
                    Vector2 relative = SpaceTransform.RelativeVelocityAtContact(body.attacker.pose, target.pose, hit);
                    Vector2 worldNormal = target.DirectionToUniverse(linePoint, lineNormal);
                    float impulse = lineShield.ConsumeKineticImpulse(body.mass, Vector2.Dot(relative, worldNormal),
                        SpaceKinetics.ShieldImpulse(lineShield.kineticStrengthPercent), projectileProps.shieldFragmentCost);
                    if (impulse <= 0f)
                    {
                        body.continued = true;
                        body.continuePointDirection = contact.universeDirection;
                        return;
                    }
                    body.resolvedHit = true;
                    body.resolvedHitShield = true;
                    body.resolvedHitUniverseDirection = contact.universeDirection;
                    body.resolvedHitDefender = defender;
                    body.resolvedHitLocal = target.ToBackend(linePoint);
                    PublishVisualContact(body, target, new VisualContact
                    {
                        defender = defender, projectileDef = body.projectileDef, position = hit, pathFrom = body.from,
                        localPoint = linePoint, localDirection = dir, localNormal = lineNormal,
                        damageScale = body.damageScale * body.energyFraction, shieldMode = SpaceShieldMode.Kinetic,
                        lineStart = contact.lineStart, lineEnd = contact.lineEnd
                    });
                    int fragmentCount = SpaceKinetics.ShieldFragmentCount(body.mass, relative, worldNormal, impulse, projectileProps);
                    if (fragmentCount > 0)
                    {
                        body.onShieldShatter?.Invoke(hit, defender, relative, worldNormal, impulse, fragmentCount);
                        body.dead = true;
                        body.onSelfDestruct?.Invoke();
                        return;
                    }
                    // Surviving rounds retain their identity, lifetime, mass and remaining damage scale.
                    Vector2 outgoingRelative = SpaceKinetics.ApplyShieldImpulse(body.mass, relative, worldNormal, impulse);
                    body.reflectedByShield |= Vector2.Dot(outgoingRelative, worldNormal) > 0f;
                    Vector2 outgoingWorld = outgoingRelative + SpaceTransform.VelocityAtUniversePoint(target.pose, hit);
                    float beforeSpeed = body.attacker.pose.velocity.magnitude;
                    body.attacker.pose.velocity = SpaceTransform.TransportTangent(outgoingWorld, hit, body.attacker.pose.position);
                    body.redirected = true;
                    body.redirectPointDirection = contact.universeDirection;
                    body.redirectDirection = outgoingWorld.sqrMagnitude > 1e-8f ? outgoingWorld.normalized : worldNormal;
                    body.redirectRemaining = beforeSpeed > .0001f ? contact.remainingLength * outgoingWorld.magnitude / beforeSpeed : 0f;
                    return;
                }
                int strength = lineShield.electromagneticStrengthPercent;
                SpaceShieldRefraction.Plan plan = SpaceShieldRefraction.Calculate(dir, lineNormal, strength);
                float cost = projectileProps.shieldLaserTurnEnergy * body.beamEnergyScale * plan.addedDeg / 180f;
                float funded = lineShield.ConsumePulseFraction(cost);
                Vector2 outgoing = plan.Direction(funded);
                PublishVisualContact(body, target, new VisualContact
                {
                    defender = defender, projectileDef = body.projectileDef, position = hit, pathFrom = body.from,
                    localPoint = linePoint, localDirection = dir, localNormal = lineNormal,
                    damageScale = body.damageScale * body.energyFraction, shieldMode = SpaceShieldMode.Electromagnetic,
                    lineStart = contact.lineStart, lineEnd = contact.lineEnd
                });
                body.redirected = true;
                body.redirectPointDirection = contact.universeDirection;
                body.redirectDirection = target.DirectionToUniverse(linePoint, outgoing);
                body.redirectRemaining = contact.remainingLength;
                return;
            }

            // 弧事件（格采样未先命中）：护盾吸收——守方容量消耗 + 攻方自毁。
            if (ray.guard is ShieldArc shieldArc)
            {
                ImpactEvent evt = SharedEvent;
                evt.attacker = body.attacker;
                evt.projectileDef = body.projectileDef;
                evt.launcher = body.launcher;
                evt.weapon = body.weapon;
                evt.damageSource = body.damageSource;
                evt.defender = defender;
                evt.target = target;
                evt.hullSource = null;
                evt.hullSourceMap = null;
                evt.hullDamaged = evt.hullImpulse = false;
                evt.defenderBuilding = shieldArc.building;
                evt.defenderIsSubstructure = false;
                Vector2 shieldPoint = ray.point;
                SpaceImpactEffectDef shieldEffect = contact.effect;
                evt.hitDefenderLocal = target.ToBackend(shieldPoint);
                evt.hitCell = IntVec3.Invalid;
                evt.hitUniverse = contact.universePoint;
                evt.incidentDir = dir;
                evt.relativeVelocity = SpaceTransform.RelativeVelocityAtContact(body.attacker.pose, target.pose, evt.hitUniverse);
                evt.relativeSpeed = evt.relativeVelocity.magnitude;
                if (SpaceShieldProjectileBehavior.IsKinetic(projectileProps) && evt.relativeSpeed > .0001f)
                    evt.incidentDir = target.DirectionFromUniverse(evt.hitUniverse, evt.relativeVelocity);
                evt.incidenceAngleRad = SpaceTransform.IncidenceAngle(evt.incidentDir, ray.normal);
                evt.damageScale = body.damageScale;
                evt.energyFraction = body.energyFraction;
                evt.armorPenetrationScale = body.armorPenetrationScale;
                evt.mass = body.mass; evt.beamEnergyScale = body.beamEnergyScale;
                body.resolvedHit = true;
                body.resolvedHitUniverseDirection = contact.universeDirection;
                body.resolvedHitDefender = defender;
                body.resolvedHitLocal = target.ToBackend(shieldPoint);
                body.resolvedHitCell = IntVec3.Invalid;
                body.resolvedHitExplosive = false;
                body.resolvedHitShield = true;
                body.resolvedHitRadius = 0f;
                float capacityBefore = CompSpaceShield.AvailableGuardCapacity(shieldArc.interceptor);
                var guardShield = shieldArc.building.TryGetComp<CompSpaceShield>();
                bool emergencyBefore = guardShield != null && !guardShield.UsesRegular;
                float residual = SpaceImpactEffects.ApplyToDefender(evt, shieldEffect?.defenderEffect);
                SpaceImpactEffects.ApplyToDefender(evt, shieldEffect?.shieldSurfaceEffect);
                if (shieldEffect?.shieldSurfaceEffect?.kind == ImpactEffectKind.DamageMap)
                {
                    body.resolvedHitExplosive = true;
                    body.resolvedHitRadius = shieldEffect.shieldSurfaceEffect.explosionRadius;
                }
                PublishVisualContact(body, target, new VisualContact
                {
                    defender = defender, projectileDef = body.projectileDef, position = evt.hitUniverse, pathFrom = body.from,
                    localPoint = shieldPoint, localDirection = dir,
                    localNormal = ray.normal,
                    damageScale = body.damageScale * body.energyFraction, explosive = body.resolvedHitExplosive,
                    nativeExplosion = body.resolvedHitExplosive,
                    explosionRadius = body.resolvedHitRadius, shieldMode = SpaceShieldMode.Guard,
                    shieldCenter = target.ToLocal(shieldArc.center), shieldRadius = shieldArc.radius,
                    shieldEmergency = emergencyBefore,
                    shieldBroken = capacityBefore > 0 && CompSpaceShield.AvailableGuardCapacity(shieldArc.interceptor) <= 0
                });
                if (DeltaVLog.Enabled(DeltaVLogModule.Combat))
                    DeltaVLog.Message(DeltaVLogModule.Combat,
                        $"shield intercept: {body.projectileDef?.defName} on '{defender.label}' " +
                        $"(hp {capacityBefore}→{CompSpaceShield.AvailableGuardCapacity(shieldArc.interceptor)}, " +
                        $"residual {residual:P0})");
                if (shieldEffect?.shieldSurfaceEffect != null
                    || shieldEffect?.attackerEffect?.kind == ImpactEffectKind.PlaceBody)
                {
                    ApplyAttackerOutcome(body, shieldEffect, defender, evt.hitUniverse, evt.hitDefenderLocal);
                }
                else if (!ContinueAfterImpact(body, residual, contact.universeDirection))
                {
                    ApplyAttackerOutcome(body, shieldEffect, defender, evt.hitUniverse, evt.hitDefenderLocal);
                }
            }
        }

        // The public presentation callback retains its existing backend coordinates.
        // Geometry and resolution above use only rigid-local contacts.
        private static void PublishVisualContact(SweptBody body, TargetView target, VisualContact contact)
        {
            contact.localPoint = target.ToBackend(contact.localPoint);
            if (contact.shieldMode == SpaceShieldMode.Guard)
                contact.shieldCenter = target.ToBackend(contact.shieldCenter);
            else if (contact.shieldMode.HasValue)
            {
                contact.lineStart = target.ToBackend(contact.lineStart);
                contact.lineEnd = target.ToBackend(contact.lineEnd);
            }
            body.onVisualContact?.Invoke(contact);
        }

        private static bool ContinueAfterImpact(SweptBody body, float remaining, OrbitSphere.Direction hit)
        {
            if (remaining <= 0f) return false;
            body.energyFraction *= remaining;
            body.continued = true;
            body.continuePointDirection = hit;
            return true;
        }

        /// <summary>攻方后效执行（DestroySelf 经服务回调帧边界销毁；PlaceBody 经放置回调）。</summary>
        private static void ApplyAttackerOutcome(SweptBody body, SpaceImpactEffectDef effect,
            SpaceObject defender, Vector3 hitUniverse, Vector2 hitLocal)
        {
            if (effect?.attackerEffect == null) return;
            switch (effect.attackerEffect.kind)
            {
                case ImpactEffectKind.DestroySelf:
                    body.dead = true;
                    body.onSelfDestruct?.Invoke();
                    break;
                case ImpactEffectKind.PlaceBody:
                    // 侵入 shuttle 的放置后效（§7.5）：执行服务回调（含容器销毁）。
                    if (DeltaVLog.Enabled(DeltaVLogModule.Combat))
                        DeltaVLog.Message(DeltaVLogModule.Combat,
                            $"boarding impact outcome tick={Find.TickManager.TicksGame} " +
                            $"shuttle=#{body.attacker?.objectId} defender=#{defender?.objectId} " +
                            $"effect={effect.defName} hitLocal={hitLocal} " +
                            $"defenderMap={UniverseManager.MapTag(defender?.map)}");
                    body.dead = true;
                    body.onPlace?.Invoke(defender, hitUniverse, hitLocal);
                    break;
                case ImpactEffectKind.None:
                    break;
                default:
                    // ShieldDrain（守方侧）不是攻方后效；收到未支持的攻方后效说明 def
                    // 配置超前于实现，显式报错不静默。
                    Log.ErrorOnce($"[DeltaV] Attacker effect {effect.attackerEffect.kind} for " +
                                  $"{body.projectileDef?.defName} is not implemented yet.", 0x51504154);
                    break;
            }
        }

        /// <summary>
        /// 扫掠段 × 弧环求交（GenGeo.IntersectLineCircleOutline 同款语义 + 弧角限制）：
        /// 取 from 起最近进入交点；命中点须落在弧跨内。段外/弧内出发不算。
        /// </summary>
        private static bool TryFindArcHit(Surface surface, Vector2 from, Vector2 dir, float length,
            out ShieldArc hitArc, out Vector2 hitPoint, out float along,
            System.Predicate<ShieldArc> include = null)
        {
            hitArc = null;
            hitPoint = default;
            along = float.MaxValue;
            for (int i = 0; i < surface.arcs.Count; i++)
            {
                ShieldArc arc = surface.arcs[i];
                if (include != null ? !include(arc)
                    : !CompSpaceShield.CanAbsorbGuard(arc.interceptor) || !arc.interceptor.Active) continue;
                Vector2 toCenter = arc.center - from;
                float proj = Vector2.Dot(toCenter, dir);
                float distSqr = toCenter.sqrMagnitude - proj * proj;
                if (distSqr > arc.radius * arc.radius) continue;
                float offset = Mathf.Sqrt(Mathf.Max(0f, arc.radius * arc.radius - distSqr));
                float t = proj - offset;
                if (t < -0.001f || t > length) continue;
                t = Mathf.Max(0f, t);
                Vector2 point = from + dir * t;
                float angle = Mathf.Atan2(point.y - arc.center.y, point.x - arc.center.x);
                if (Mathf.Abs(SpaceTransform.WrapAngle(angle - arc.facing)) > arc.span * 0.5f) continue;
                if (t < along)
                {
                    along = t;
                    hitArc = arc;
                    hitPoint = point;
                }
            }
            return hitArc != null;
        }

        private static bool TryFindArcHit3D(SweptBody body, SpaceObject defender, Map defMap,
            Surface surface, Vector2 fromLocal, Vector2 dir, float length,
            out ShieldArc hitArc, out Vector2 hitPoint, out float along, out float fraction,
            System.Predicate<ShieldArc> include = null)
        {
            hitArc = null;
            hitPoint = default;
            along = float.MaxValue;
            fraction = -1f;
            Vector2 from2 = SpaceTransform.UniverseToMapPoint(defender, defMap, body.fromDirection);
            Vector2 to2 = SpaceTransform.UniverseToMapPoint(defender, defMap, body.toDirection);
            float n0 = TargetNormalOffset(defender, body.fromDirection);
            float n1 = TargetNormalOffset(defender, body.toDirection);
            float dx = to2.x - from2.x, dy = n1 - n0, dz = to2.y - from2.y;
            float a = dx * dx + dy * dy + dz * dz;
            if (a < 1e-10f) return false;
            float bestT = float.MaxValue;
            for (int i = 0; i < surface.arcs.Count; i++)
            {
                ShieldArc arc = surface.arcs[i];
                if (include != null ? !include(arc)
                    : !CompSpaceShield.CanAbsorbGuard(arc.interceptor) || !arc.interceptor.Active) continue;
                float ox = from2.x - arc.center.x, oy = n0, oz = from2.y - arc.center.y;
                float halfB = ox * dx + oy * dy + oz * dz;
                float c = ox * ox + oy * oy + oz * oz - arc.radius * arc.radius;
                float disc = halfB * halfB - a * c;
                if (disc < 0f) continue;
                float t = (-halfB - Mathf.Sqrt(disc)) / a;
                if (t < -0.001f || t > 1f || t >= bestT) continue;
                bestT = Mathf.Max(0f, t);
                hitArc = arc;
                hitPoint = from2 + new Vector2(dx, dz) * bestT;
            }
            if (hitArc == null) return false;
            along = Mathf.Max(0f, Vector2.Dot(hitPoint - fromLocal, dir));
            fraction = bestT;
            return true;
        }

        private static bool TryFindLineHit(Surface surface, Vector2 from, Vector2 dir,
            float length, CompProperties_SpaceProjectile projectileProps,
            out CompSpaceShield hitShield, out Vector2 hitPoint,
            out Vector2 hitNormal, out float along, out Vector2 lineStart, out Vector2 lineEnd,
            System.Predicate<CompSpaceShield> include = null)
        {
            hitShield = null;
            hitPoint = default;
            hitNormal = default;
            lineStart = lineEnd = default;
            along = float.MaxValue;
            foreach (CompSpaceShield shield in surface.lineShields)
            {
                if (include != null ? !include(shield) : shield.State != SpaceShieldState.LineActive) continue;
                if (shield.mode == SpaceShieldMode.Kinetic
                    ? !SpaceShieldProjectileBehavior.IsKinetic(projectileProps)
                    : !SpaceShieldProjectileBehavior.IsLaser(projectileProps)) continue;
                shield.GetSegment(out Vector2 a, out Vector2 b, out Vector2 normal);
                if (Vector2.Dot(dir, normal) >= -0.0001f) continue;
                Vector2 edge = b - a;
                float cross = dir.x * edge.y - dir.y * edge.x;
                if (Mathf.Abs(cross) < 1e-6f) continue;
                Vector2 difference = a - from;
                float t = (difference.x * edge.y - difference.y * edge.x) / cross;
                float u = (difference.x * dir.y - difference.y * dir.x) / cross;
                if (t < 0.001f || t > length || u < 0f || u > 1f || t >= along) continue;
                along = t;
                hitShield = shield;
                hitPoint = from + dir * t;
                hitNormal = normal;
                lineStart = a;
                lineEnd = b;
            }
            return hitShield != null;
        }

        private static bool TryFindHullContact(SweptBody body, Map map, Surface surface, Vector2 from,
            Vector2 dir, Vector2 footprintDirection, float near, float end, HashSet<Thing> passedBuildings,
            HashSet<IntVec3> passedCells, System.Predicate<IntVec3> include, bool skipSubstructure,
            out RayContact contact, HashSet<Thing> coverBuildings = null, HashSet<IntVec3> coverCells = null,
            System.Func<IntVec3, Thing, bool> passBody = null)
        {
            contact = default;
            Vector2 normal = Mathf.Abs(dir.x) >= Mathf.Abs(dir.y)
                ? new Vector2(-Mathf.Sign(dir.x), 0f) : new Vector2(0f, -Mathf.Sign(dir.y));
            if (body.sweepRadius == 0f && body.noseHalfWidth == 0f)
                return TryFindGridContact(map, surface, from, dir, near, end, normal, out contact,
                    include, passedBuildings, passedCells, skipSubstructure, coverBuildings, coverCells, passBody);

            for (float start = near; start <= end;)
            {
                float stop = Mathf.Min(end, start + SampleStep);
                if (FindBestCell(body, map, surface, from, dir, footprintDirection, start, stop,
                    passedBuildings, passedCells, out IntVec3 cell, out SpaceCellKind kind, out Thing building,
                    out float along, include, skipSubstructure, coverBuildings, coverCells, passBody))
                {
                    contact = new RayContact(from + dir * along, normal, cell, kind, building);
                    return true;
                }
                if (stop >= end) break;
                start = stop;
            }
            return false;
        }

        private static bool TryFindGridContact(Map map, Surface surface, Vector2 from, Vector2 dir,
            float near, float end, Vector2 projectileNormal, out RayContact contact,
            System.Predicate<IntVec3> include = null, HashSet<Thing> passedBuildings = null,
            HashSet<IntVec3> passedCells = null, bool skipSubstructure = false,
            HashSet<Thing> coverBuildings = null, HashSet<IntVec3> coverCells = null,
            System.Func<IntVec3, Thing, bool> passBody = null)
        {
            contact = default;
            var ray = new GridRay(from, dir, near);
            for (; ray.Along <= end; ray.Advance())
            {
                IntVec3 cell = ray.Cell;
                Vector2 face = projectileNormal;
                if (!cell.InBounds(map) || include?.Invoke(cell) == false
                    || !TryGetHullCell(map, surface, cell, passedBuildings, passedCells, skipSubstructure,
                        out SpaceCellKind kind, out Thing building, coverBuildings, coverCells, passBody)) continue;
                contact = new RayContact(from + dir * ray.Along, face, cell, kind, building);
                return true;
            }
            return false;
        }

        private static bool TryGetHullCell(Map map, Surface surface, IntVec3 cell, HashSet<Thing> passedBuildings,
            HashSet<IntVec3> passedCells, bool skipSubstructure, out SpaceCellKind kind, out Thing building,
            HashSet<Thing> coverBuildings, HashSet<IntVec3> coverCells,
            System.Func<IntVec3, Thing, bool> passBody = null)
        {
            while (ReadHullCell(map, surface, cell, passedBuildings, passedCells, skipSubstructure,
                out kind, out building, coverBuildings, coverCells))
            {
                if (passBody == null || !passBody(cell, building)) return true;
                if (building == null) return false;
                // Resolve the same cell again: another ship's building or deck can overlap it.
                passedBuildings.Add(building);
            }
            return false;
        }

        private static bool ReadHullCell(Map map, Surface surface, IntVec3 cell, HashSet<Thing> passedBuildings,
            HashSet<IntVec3> passedCells, bool skipSubstructure, out SpaceCellKind kind, out Thing building,
            HashSet<Thing> coverBuildings, HashSet<IntVec3> coverCells)
        {
            int index = map.cellIndices.CellToIndex(cell);
            kind = (SpaceCellKind)surface.kinds[index];
            building = surface.buildings[index];
            if (building != null && !building.Destroyed && passedBuildings?.Contains(building) != true
                && coverBuildings?.Contains(building) != true) return true;
            if (building != null && (building.Destroyed || passedBuildings?.Contains(building) == true))
            {
                kind = SpaceStructureRules.ClassifyCell(map, cell, out building, passedBuildings);
                if (building != null && coverBuildings?.Contains(building) != true) return true;
            }
            kind = SpaceCellKind.Substructure;
            building = null;
            return !skipSubstructure && surface.foundations[index] && passedCells?.Contains(cell) != true
                && coverCells?.Contains(cell) != true;
        }

        /// <summary>
        /// 按本段扫掠进入格子的最早时刻排序；同格仍由建筑先受击。
        /// </summary>
        private static bool FindBestCell(SweptBody body, Map defMap, Surface surface, Vector2 fromLocal,
            Vector2 direction, Vector2 footprintDirection, float start, float end,
            HashSet<Thing> passedBuildings, HashSet<IntVec3> passedSubstructure,
            out IntVec3 bestCell, out SpaceCellKind bestKind, out Thing bestThing,
            out float bestAlong, System.Predicate<IntVec3> include, bool skipSubstructure,
            HashSet<Thing> coverBuildings, HashSet<IntVec3> coverCells,
            System.Func<IntVec3, Thing, bool> passBody = null)
        {
            bestCell = IntVec3.Invalid;
            bestKind = SpaceCellKind.Empty;
            bestThing = null;
            bestAlong = float.PositiveInfinity;
            Vector2 first = fromLocal + direction * start;
            Vector2 last = fromLocal + direction * end;
            float radius = body.sweepRadius;
            int minX = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(first.x, last.x) - radius) - 1);
            int minZ = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(first.y, last.y) - radius) - 1);
            int maxX = Mathf.Min(defMap.Size.x - 1, Mathf.FloorToInt(Mathf.Max(first.x, last.x) + radius));
            int maxZ = Mathf.Min(defMap.Size.z - 1, Mathf.FloorToInt(Mathf.Max(first.y, last.y) + radius));
            for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++)
            {
                var cell = new IntVec3(x, 0, z);
                if (include != null && !include(cell)) continue;
                if (!TryGetHullCell(defMap, surface, cell, passedBuildings, passedSubstructure, skipSubstructure,
                    out SpaceCellKind kind, out Thing thing, coverBuildings, coverCells, passBody)) continue;
                Vector2 offset = fromLocal - new Vector2(cell.x + .5f, cell.z + .5f);
                float along = CellEntry(body, offset, direction, footprintDirection, start, end);
                if (float.IsPositiveInfinity(along) || along > bestAlong
                    || (along == bestAlong && (!SpaceStructureRules.IsImpassableBuilding(thing)
                        || SpaceStructureRules.IsImpassableBuilding(bestThing)))) continue;
                bestAlong = along;
                bestCell = cell;
                bestKind = kind;
                bestThing = thing;
            }
            return bestKind != SpaceCellKind.Empty;
        }

        private static float CellEntry(SweptBody body, Vector2 origin, Vector2 direction,
            Vector2 forward, float near, float far)
        {
            float radius = body.sweepRadius;
            if (!ClipAxis(origin.x, direction.x, .5f + radius, ref near, ref far)
                || !ClipAxis(origin.y, direction.y, .5f + radius, ref near, ref far))
                return float.PositiveInfinity;
            if (body.noseHalfWidth > 0f)
            {
                // Clip the same front strip as the boarding footprint, including side-slip.
                Vector2 side = new Vector2(-forward.y, forward.x);
                Vector2 nose = origin + forward * body.noseForwardOffset;
                float diagonal = .5f * (Mathf.Abs(forward.x) + Mathf.Abs(forward.y));
                if (!ClipAxis(Vector2.Dot(nose, forward), Vector2.Dot(direction, forward), .5f + diagonal, ref near, ref far)
                    || !ClipAxis(Vector2.Dot(nose, side), Vector2.Dot(direction, side), body.noseHalfWidth + diagonal, ref near, ref far)
                    || !ClipAxis(nose.x, direction.x, .5f + .5f * Mathf.Abs(forward.x) + body.noseHalfWidth * Mathf.Abs(side.x), ref near, ref far)
                    || !ClipAxis(nose.y, direction.y, .5f + .5f * Mathf.Abs(forward.y) + body.noseHalfWidth * Mathf.Abs(side.y), ref near, ref far))
                    return float.PositiveInfinity;
            }
            if (radius == 0f) return near;
            // A swept disk enters a square through a face strip or a rounded corner.
            float first = Mathf.Min(Strip(.5f + radius, .5f), Strip(.5f, .5f + radius));
            for (int x = -1; x <= 1; x += 2)
            for (int y = -1; y <= 1; y += 2)
            {
                Vector2 offset = origin - new Vector2(x * .5f, y * .5f);
                float projection = Vector2.Dot(offset, direction);
                float discriminant = radius * radius - (offset - projection * direction).sqrMagnitude;
                if (discriminant < 0f) continue;
                float root = Mathf.Sqrt(discriminant);
                float entry = Mathf.Max(near, -projection - root);
                if (entry <= far && entry <= -projection + root) first = Mathf.Min(first, entry);
            }
            return first;

            float Strip(float x, float y)
            {
                float start = near, stop = far;
                return ClipAxis(origin.x, direction.x, x, ref start, ref stop)
                    && ClipAxis(origin.y, direction.y, y, ref start, ref stop) ? start : float.PositiveInfinity;
            }
        }
    }
}
