using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace DeltaV
{
    public readonly struct SpaceProjectileLaunchSpec
    {
        public readonly float speed;
        public readonly int coldLaunchTicks;
        public readonly float coldLaunchSpeed;
        public readonly float damageScale;
        public readonly float armorPenetrationScale;
        public readonly float mass, beamEnergyScale;
        public readonly DriveSubject selfFire;
        public readonly float timedFuseDistance;
        public readonly SpaceDamageSource damageSource;

        public SpaceProjectileLaunchSpec(float speed, int coldLaunchTicks, float coldLaunchSpeed,
            float damageScale = 1f, float armorPenetrationScale = 1f, float mass = 1f, float beamEnergyScale = 1f,
            DriveSubject selfFire = default, float timedFuseDistance = -1f,
            SpaceDamageSource damageSource = default)
        {
            this.speed = speed;
            this.coldLaunchTicks = coldLaunchTicks;
            this.coldLaunchSpeed = coldLaunchSpeed;
            this.damageScale = damageScale;
            this.armorPenetrationScale = armorPenetrationScale;
            this.mass = mass; this.beamEnergyScale = beamEnergyScale; this.selfFire = selfFire;
            this.timedFuseDistance = timedFuseDistance;
            this.damageSource = damageSource;
        }

        public static SpaceProjectileLaunchSpec FromDef(CompProperties_SpaceProjectile props,
            float damageScale = 1f)
        {
            return new SpaceProjectileLaunchSpec(props.speed, props.coldLaunchTicks,
                props.speed * props.coldLaunchSpeedFactor, damageScale, 1f, props.mass);
        }
    }

    /// <summary>
    /// 弹体服务（太空战架构 §4.1；取代 BoardingPods 槽位，段7 完成接管）：弹体
    /// 创建/注册（图池借出）、制导（导弹有限加速度/直射弹漂移）、超时自毁、碰撞调度
    /// 对接（SpaceCollision 的主动方来源）、渲染（弹体 def 图形投影 + 激光线段）、
    /// 图池管理与读档孤儿图回收、ResetFlow。
    ///
    /// 实例服务（UniverseManager.Projectiles）：不序列化、读档归零（弹体是瞬态成员，
    /// 写档按基础类型剔除，UniverseManager.ExposeData）；普通弹体由主循环漂移积分，
    /// 侵入 shuttle 由共同自动驾驶推进，本服务为两者记录位移段并结算碰撞。
    ///
    /// 图池纪律（§3.2）：借出 = 注册弹体容器（图归其持有，map 单一持有不变量照常）；
    /// 归还 = 注销容器 + 清内容入池（帧边界）。池内空闲图**无承载容器**——生命周期
    /// 扫描按对象迭代天然不触及，HandleDepartedSourceMap 只处理「有 owner 且空白」
    /// 的图，池图两道闸都不命中，无需豁免清单；读档后残留的弹体小图（写档剔除了
    /// 容器、图随档落盘）由 SweepOrphanProjectileMaps 按内容回收。
    ///
    /// 一切模拟 tick 驱动（不变量 #20：暂停冻结、倍速加速）；销毁/注销/图归池一律
    /// 经 QueueFrameAction 帧边界（禁止在扫掠 foreach 内执行）。
    /// </summary>
    [StaticConstructorOnStartup]
    public sealed partial class SpaceProjectileService
    {
        private const float Dt = 1f / 60f;
        private const float GuidanceVelocityTolerance = 0.25f;

        /// <summary>激光线段视觉存留（tick）。</summary>
        private const int BeamLifetimeTicks = 15;
        private const int MaxTrailPuffs = 480;

        private readonly UniverseManager universe;

        private enum FlightPhase { ColdLaunch, InitialTurn, PoweredFlight }

        private sealed class CannonShotTrace
        {
            public CombatTarget target;
            public Vector3 targetAtLaunch;
            public Vector2 targetVelocityAtLaunch;
            public Vector2 launchDirection;
            public float targetRadius;
            public float closestCenter = float.PositiveInfinity;
            public float targetDrift, lateralDrift;
            public bool hullContact, shieldContact, reported;
            public System.Action<SpaceCollision.VisualContact> onContact;
        }

        private sealed class Projectile
        {
            public int containerId;
            public SpaceObject container { get => Current.Game?.GetComponent<UniverseManager>()?.ObjectById(containerId); set => containerId = value?.objectId ?? 0; }
            public ThingDef def;
            public CompProperties_SpaceProjectile props;
            public Building building;
            public Verse.Projectile nativeProjectile;
            public int timeoutTicks;
            public Thing launcher;
            public CompSpaceWeapon weapon;
            private int sourceContainerId;
            public DriveSubject selfFire;
            public DriveSubject fleetRoot;
            public SpaceObject sourceContainer { get => Current.Game?.GetComponent<UniverseManager>()?.ObjectById(sourceContainerId); set => sourceContainerId = value?.objectId ?? 0; }
            public bool reflectedByShield;
            public CombatTarget target;
            public int targetSampleTick = -1;
            public int targetContainerId;
            public SpacePose targetPose;
            public IHardDockingExecutor hardDockingExecutor;
            // A mapped spaceflight Pawn owns one runtime collision proxy for the whole
            // representation lifetime. Hard docking only arms that existing proxy.
            public bool personnelProxy;
            public bool hardDockingActive;
            // Compatibility/runtime cache: true for every adopted hard docker.
            // The executor remains the behavior authority. Personnel proxies do not use it.
            public bool adoptedShuttle;
            public DriveSubject boardingDriver;
            public System.Func<SpacePose, SpacePose> boardingReference;
            public int spawnedAtTick;
            public bool dead;
            public GlobeDisplayEntry globeEntry;
            internal OrbitSphere.Direction prevPositionDirection;
            public Vector3 prevPosition { get => prevPositionDirection.Vector; set => prevPositionDirection = new OrbitSphere.Direction(value).Normalized; }
            internal OrbitSphere.Direction? launchSweepStart;
            public bool laser;
            public float cruiseSpeed;
            public int coldLaunchEndsTick;
            public FlightPhase phase;
            public int motorStartedTick;
            public float motorDeltaVelocityPerTick;
            public bool motorThrusting;
            public float rcsTurnSign;
            internal OrbitSphere.Direction laserFromDirection;
            public Vector2 continuousFromLocal, continuousToLocal;
            internal OrbitSphere.Direction laserToDirection;
            public VisualAnchor? beamStart;
            public int beamSegment;
            /// <summary>发射伤害倍率和跨 tick 保留的有效动能比例。</summary>
            public float damageScale = 1f, energyFraction = 1f;
            public float armorPenetrationScale = 1f;
            public float mass = 1f, beamEnergyScale = 1f;
            public float timedFuseRemaining = -1f;
            public SpaceDamageSource damageSource;
            public CannonShotTrace cannonTrace;
            // Non-persistent certificate that the projectile cannot reach any legal target
            // before this conservative clearance has been consumed by relative motion.
            public float collisionClearance;
            public int collisionTargetEpoch;
            public Faction collisionFaction;
            public bool collisionIgnoreNonHostile;
            public bool collisionCheckedThisTick;
            public int collisionSkipStreak;
            /// <summary>复用的扫掠查询（每 tick 重填字段，热路径零分配）。</summary>
            public readonly SpaceCollision.SweptBody body = new SpaceCollision.SweptBody();
        }

        private sealed class Beam
        {
            public Vector3 from;
            public Vector3 to;
            public int bornTick;
            public float width;
            public int lifetimeTicks = BeamLifetimeTicks;
            public CombatVisualStyle style = CombatVisualStyle.Energy;
            public Thing continuousLauncher;
            public long weaponIdentity;
            public CompSpaceWeapon continuousWeapon;
            public int sourceObjectId, sourceMapId;
            public VisualAnchor? fromAnchor, toAnchor;
            public int segment, holdTicks;
            public bool followsMuzzle;

            public float FadeAge(int tick) => continuousLauncher != null ? 0f
                : Mathf.Clamp01(Mathf.Max(tick - bornTick - holdTicks,
                    holdTicks > 0 ? tick - (continuousWeapon?.lastBeamTriggerTick ?? bornTick) : 0)
                    / (float)(lifetimeTicks - holdTicks));

            public bool VisibleAt(int tick) => (continuousWeapon == null
                || continuousWeapon.parent.Spawned && !continuousWeapon.parent.Destroyed
                    && continuousWeapon.parent.Map.uniqueID == sourceMapId
                    && continuousWeapon.OwnerShip.EffectiveFireControlMode != ShipFireControlMode.Disabled)
                && (continuousLauncher == null
                ? tick >= bornTick && tick - bornTick < lifetimeTicks
                : tick == bornTick && continuousLauncher.Spawned && !continuousLauncher.Destroyed
                    && continuousLauncher.Map.uniqueID == sourceMapId
                    && continuousWeapon?.OwnerShip.EffectiveFireControlMode != ShipFireControlMode.Disabled);
        }

        private sealed class TrailPuff
        {
            public Vector3 pos;
            public int bornTick;
            public int lifetimeTicks;
            public float size;
        }

        /// <summary>壳路径音效的近/远衰减界（格；镜像 ThrusterAudio 的 30/120）。</summary>
        private const float ImpactHearNear = 30f;
        private const float ImpactHearFar = 120f;

        /// <summary>闷响起效/到底距离（格）：约 20 格出现明显后处理，100 格到达最沉闷底线。</summary>
        private const float ImpactMuffleNear = 20f;
        private const float ImpactMuffleFar = 100f;

        private readonly List<Projectile> projectiles = new List<Projectile>();
        private static bool IsHardDocker(Projectile p) => p?.hardDockingExecutor != null
            || p?.adoptedShuttle == true;
        private readonly Dictionary<ThingDef, GlobeProjectileVisual> globeVisuals = new Dictionary<ThingDef, GlobeProjectileVisual>();

        internal void CollectGlobeEntries(List<GlobeDisplayEntry> entries)
        {
            foreach (Projectile p in projectiles)
            {
                if (p.dead || p.laser || IsHardDocker(p) || p.container == null) continue;
                if (p.globeEntry == null)
                {
                    ThingDef visualDef = p.nativeProjectile?.def ?? p.def;
                    if (!globeVisuals.TryGetValue(visualDef, out var visual))
                        globeVisuals[visualDef] = visual = new GlobeProjectileVisual(visualDef);
                    p.globeEntry = new GlobeDisplayEntry { owner = p.container, projectile = visual,
                        area = visual.Size.x * visual.Size.y, armament = GlobeArmament.Unknown };
                }
                entries.Add(p.globeEntry);
            }
        }
        internal int ActiveCount => projectiles.Count;
        // 只复用短命的弹道工作对象；SpaceObject 身份和 Map 分别由注册表、现有图池管理。
        private const int MaxPooledProjectiles = 256;
        private readonly Stack<Projectile> projectilePool = new Stack<Projectile>();
        private readonly List<Beam> beams = new List<Beam>();
        private readonly List<TrailPuff> trailPuffs = new List<TrailPuff>();
        private readonly Stack<TrailPuff> trailPuffPool = new Stack<TrailPuff>();
        private readonly List<MuzzleFlash> muzzleFlashes = new List<MuzzleFlash>();
        private readonly List<ImpactFx> impacts = new List<ImpactFx>();
        private readonly List<Projectile> sweepScratch = new List<Projectile>();
        private readonly List<SpaceCollision.SweptBody> bodyScratch = new List<SpaceCollision.SweptBody>();
        private readonly List<SpaceCollision.ShieldVisualSegment> shieldVisualScratch =
            new List<SpaceCollision.ShieldVisualSegment>();

        public void ForgetMap(Map map) => ForgetMap(map, projectileTargetsAlreadyReviewed: false);

        internal void ForgetMap(Map map, bool projectileTargetsAlreadyReviewed)
        {
            if (map == null) return;
            ForgetHullFrame(null, map);
            if (!projectileTargetsAlreadyReviewed) ReviewTargetsLeavingMap(map);
            ForgetCombatVisuals(map);
            ForgetMotionFeedback(map);
        }

        internal void OnRepresentationChanged(SpaceObject previous, SpaceObject current)
        {
            ForgetHullFrame(previous, removeSource: false);
            bool previousPersonnel = previous is MapSpaceObject { PersonnelPawn: not null };
            if (previousPersonnel)
                RetirePersonnelProxy(previous.objectId);
            if (current is MapSpaceObject { PersonnelShip: not null } personnel)
                EnsurePersonnelProxy(personnel);
            if (current.IsArchived && previous.map is Map unloaded)
                ReviewTargetsLeavingMap(unloaded, current.objectId);
        }

        private void ReviewTargetsLeavingMap(Map map, int archivedObjectId = 0)
        {
            foreach (Projectile p in projectiles)
            {
                if (!p.target.HasLock) continue;
                if (archivedObjectId != 0 && p.target.Kind == CombatTargetKind.Container
                    && p.target.ObjectId == archivedObjectId
                    || !p.target.TryResolve(universe, out var resolved)
                    || resolved.Container == null || resolved.Container.map == map)
                    ForgetTarget(p);
            }
        }

        // 盾线材质（静态渲染缓存，ClearRuntimeCaches 换档销毁）。
        private static Material kineticShieldLineMaterial;
        private static Material electromagneticShieldLineMaterial;

        // 壳上命中特效材质（静态渲染缓存；种类 × 渐隐档。贴图复用原版 mote 素材，
        // 克隆材质自持以设 renderQueue，ClearRuntimeCaches 只销毁克隆不动共享贴图）。
        private static Material[] impactFlashMaterials;   // 爆炸闪光（BrightFlash 橙）
        private static Material[] impactSmokeMaterials;   // 爆炸烟（Smoke 灰）
        private static Material[] impactEnergyMaterials;  // 激光熔蚀（BrightFlash 红）
        private static Material[] exhaustFlashMaterials;
        private static Material[] exhaustSmokeMaterials;
        public SpaceProjectileService(UniverseManager universe)
        {
            this.universe = universe;
        }

        /// <summary>在飞弹体数（诊断/图池状态用）。</summary>
        public int InFlightCount => ActiveCount;

        // ---- 创建 ----

        /// <summary>
        /// 发射一枚弹体。muzzle = 炮口 universe 位置；directionWorld = 炮口处切空间
        /// 单位方向（3D）。初速 = 方向 × 离架速度 ⊕ 发射瞬间发射容器速度（弹道继承炮口
        /// 运动；相对速度结算因此对头/追尾天然成立）。导弹传 missileTarget。
        /// damageScale = 轨道炮等的伤害/穿深倍率（随弹体携带到命中结算）。
        /// </summary>
        public bool Launch(ThingDef def, SpaceObject source, Vector3 muzzle, Vector3 directionWorld,
            Faction faction, Thing launcher = null, CombatTarget missileTarget = default, float damageScale = 1f)
        {
            CompProperties_SpaceProjectile props = def?.GetCompProperties<CompProperties_SpaceProjectile>();
            if (props == null)
            {
                Log.Error($"[DeltaV] Launch: {def?.defName ?? "null"} has no CompProperties_SpaceProjectile.");
                return false;
            }
            return Launch(def, source, muzzle, directionWorld, faction, launcher, missileTarget,
                SpaceProjectileLaunchSpec.FromDef(props, damageScale));
        }

        internal void LaunchShieldFragment(ThingDef def, SpaceObject source, SpaceObject defender,
            Thing launcher, Vector3 hit, Vector2 relativeVelocity, Vector2 outwardNormal, float mass,
            float armorPenetrationScale, bool reflectedByShield, float damageScale = 1f, int remainingLifetimeTicks = -1)
        {
            float speed = relativeVelocity.magnitude;
            Vector2 travel = speed > .0001f ? relativeVelocity / speed : outwardNormal;
            var hitDirection = new OrbitSphere.Direction(hit);
            var muzzle = OrbitSphere.Move(hitDirection, travel * 0.06f);
            Vector2 muzzleDirection = SpaceTransform.TransportTangent(travel, hitDirection, muzzle);
            if (!LaunchTangent(def, null, muzzle, muzzleDirection, source?.faction, launcher, default,
                new SpaceProjectileLaunchSpec(speed, 0, speed, damageScale, armorPenetrationScale, mass))) return;
            Projectile fragment = projectiles[projectiles.Count - 1];
            if (remainingLifetimeTicks >= 0)
                fragment.spawnedAtTick = Find.TickManager.TicksGame
                    + Mathf.Min(fragment.timeoutTicks, remainingLifetimeTicks) - fragment.timeoutTicks;
            fragment.sourceContainer = source;
            fragment.reflectedByShield = reflectedByShield || Vector2.Dot(relativeVelocity, outwardNormal) > 0f;
            fragment.container.pose.velocity = SpaceTransform.TransportTangent(
                relativeVelocity + SpaceTransform.VelocityAtUniversePoint(defender.pose, hitDirection), hitDirection, muzzle);
            fragment.container.pose.angle = Mathf.Atan2(muzzleDirection.y, muzzleDirection.x);
            fragment.cruiseSpeed = speed;
        }

        public bool Launch(ThingDef def, SpaceObject source, Vector3 muzzle, Vector3 directionWorld,
            Faction faction, Thing launcher, CombatTarget missileTarget, SpaceProjectileLaunchSpec launchSpec,
            Vector3? diagnosticAim = null, float barrelErrorDeg = 0f, float spreadDeg = 0f, CompSpaceWeapon weapon = null, Vector2? muzzleMap = null)
        {
            var muzzleDirection = muzzleMap.HasValue && source != null && launcher?.Map != null
                ? SpaceTransform.MapPointDirection(source, launcher.Map, muzzleMap.Value)
                : new OrbitSphere.Direction(muzzle).Normalized;
            var tangent = OrbitSphere.Components(muzzleDirection, new OrbitSphere.Direction(directionWorld));
            return LaunchTangent(def, source, muzzleDirection, tangent, faction, launcher, missileTarget,
                launchSpec, diagnosticAim, barrelErrorDeg, spreadDeg, weapon, muzzleMap);
        }

        internal bool LaunchTangent(ThingDef def, SpaceObject source, OrbitSphere.Direction muzzleDirection, Vector2 dirTangent,
            Faction faction, Thing launcher, CombatTarget missileTarget, SpaceProjectileLaunchSpec launchSpec,
            Vector3? diagnosticAim = null, float barrelErrorDeg = 0f, float spreadDeg = 0f, CompSpaceWeapon weapon = null, Vector2? muzzleMap = null)
        {
            var props = def?.GetCompProperties<CompProperties_SpaceProjectile>();
            if (props == null)
            {
                Log.Error($"[DeltaV] Launch: {def?.defName ?? "null"} has no CompProperties_SpaceProjectile.");
                return false;
            }
            if (dirTangent.sqrMagnitude < 1e-8f) dirTangent = Vector2.right;
            dirTangent.Normalize();
            Vector2 launcherVelocity = source != null
                ? SpaceTransform.VelocityAtUniversePoint(source.pose, muzzleDirection)
                : Vector2.zero;

            Projectile projectile = projectilePool.Count > 0 ? projectilePool.Pop() : new Projectile();
            projectile.def = def;
            projectile.props = props;
            projectile.nativeProjectile = null;
            projectile.timeoutTicks = props.timeoutTicks;
            projectile.launcher = launcher;
            projectile.weapon = weapon;
            projectile.sourceContainer = source;
            projectile.selfFire = launchSpec.selfFire;
            projectile.fleetRoot = universe.Fleets.RootOf(launchSpec.damageSource.Attacker);
            projectile.launchSweepStart = null;
            projectile.reflectedByShield = false;
            projectile.target = missileTarget;
            projectile.cannonTrace = null;
            projectile.targetSampleTick = -1;
            projectile.spawnedAtTick = Find.TickManager.TicksGame;
            projectile.laser = props.laserRange > 0f;
            projectile.cruiseSpeed = launchSpec.speed;
            projectile.coldLaunchEndsTick = Find.TickManager.TicksGame + Mathf.Max(0, launchSpec.coldLaunchTicks);
            projectile.phase = launchSpec.coldLaunchTicks > 0 || props.initialTurnTicks > 0
                ? FlightPhase.ColdLaunch : FlightPhase.PoweredFlight;
            projectile.motorStartedTick = projectile.spawnedAtTick - Mathf.Max(0, props.accelerationTicks) - 1;
            float launchSpeed = launchSpec.coldLaunchTicks > 0
                ? launchSpec.coldLaunchSpeed : launchSpec.speed;
            projectile.motorDeltaVelocityPerTick = Mathf.Max(0f,
                launchSpec.speed - launchSpeed) / Mathf.Max(1, props.accelerationTicks);
            if (props.guided && projectile.motorDeltaVelocityPerTick <= 0f)
                projectile.motorDeltaVelocityPerTick = launchSpec.speed / Mathf.Max(1, props.accelerationTicks);

            SpaceObject created;
            if (projectile.laser)
            {
                // 激光：即时链——无图、不积分；容器只为「同一注册表结算链」存在，
                // 速度取发射瞬间双方速度的攻方位（相对速度语义，§4.3）。
                projectile.laserFromDirection = muzzleDirection;
                projectile.laserToDirection = OrbitSphere.Move(muzzleDirection, dirTangent * props.laserRange);
                if (props.continuousBeam && source?.map != null)
                {
                    projectile.continuousFromLocal = muzzleMap ?? SpaceTransform.UniverseToMapPoint(source, source.map, muzzleDirection);
                    projectile.continuousToLocal = SpaceTransform.UniverseToMapPoint(source, source.map, projectile.laserToDirection);
                }
                created = new SpaceObject(universe.AllocateOwnerId(),
                    new SpacePose(muzzleDirection, Mathf.Atan2(dirTangent.y, dirTangent.x)))
                {
                    baseTag = SpaceObjectTag.Projectile,
                    faction = faction,
                };
                created.pose.velocity = launcherVelocity;
                projectile.prevPositionDirection = muzzleDirection;
            }
            else if (props.guided && typeof(Building).IsAssignableFrom(def.thingClass))
            {
                Building missile = (Building)ThingMaker.MakeThing(def);
                var pose = new SpacePose(muzzleDirection, Mathf.Atan2(dirTangent.y, dirTangent.x))
                {
                    velocity = dirTangent * launchSpeed + launcherVelocity
                };
                created = universe.CapturePayload(missile, pose, faction);
                if (created == null)
                {
                    missile.Destroy(DestroyMode.Vanish);
                    RecycleProjectile(projectile);
                    return false;
                }
                projectile.prevPositionDirection = muzzleDirection;
            }
            else
            {
                created = new SpaceObject(universe.AllocateOwnerId(),
                    new SpacePose(muzzleDirection, Mathf.Atan2(dirTangent.y, dirTangent.x)))
                {
                    baseTag = SpaceObjectTag.Projectile,
                    faction = faction,
                };
                created.pose.velocity = dirTangent * launchSpeed + launcherVelocity;
                projectile.prevPositionDirection = muzzleDirection;
            }
            if (created.Payload == null) universe.RegisterObject(created);
            projectile.container = created;
            projectile.damageScale = launchSpec.damageScale;
            projectile.energyFraction = 1f;
            projectile.armorPenetrationScale = launchSpec.armorPenetrationScale;
            projectile.mass = launchSpec.mass; projectile.beamEnergyScale = launchSpec.beamEnergyScale;
            projectile.timedFuseRemaining = launchSpec.timedFuseDistance;
            projectile.damageSource = launchSpec.damageSource;
            if (props.hostileTargetsOnly && missileTarget.HasLock) ResolveTarget(projectile);
            projectiles.Add(projectile);
            if (diagnosticAim.HasValue && missileTarget.Kind == CombatTargetKind.Ship
                && CombatTarget.ForShip(missileTarget.Ship).TryResolve(universe, out var aimed)
                && aimed.Ship?.IsValid == true)
            {
                var trace = new CannonShotTrace
                {
                    target = CombatTarget.ForShip(missileTarget.Ship),
                    targetAtLaunch = aimed.Pose.position,
                    targetVelocityAtLaunch = aimed.Pose.velocity,
                    launchDirection = dirTangent,
                    targetRadius = ShipFireControl.HullRadius(aimed.Ship)
                };
                trace.onContact = contact =>
                {
                    if (contact.defenderSubject == trace.target.Ship
                        && !contact.shieldMode.HasValue) trace.hullContact = true;
                    if (contact.shieldMode.HasValue && trace.target.TryResolve(universe, out var current)
                        && contact.defender == current.Container) trace.shieldContact = true;
                    QueueVisualContact(contact);
                };
                projectile.cannonTrace = trace;
                float launchRange = OrbitSphere.ArcCells(muzzleDirection, aimed.Pose.direction);
                float aimLead = OrbitSphere.ArcCells(aimed.Pose.position, diagnosticAim.Value);
                DeltaVLog.Message(DeltaVLogModule.Development,
                    $"cannon-shot launch id={projectile.containerId} weapon={launcher?.def?.defName} "
                    + $"source={UniverseManager.MapTag(source?.map)} target={missileTarget.Ship} "
                    + $"targetMap={UniverseManager.MapTag(aimed.Ship.Map)} range={launchRange:F1} "
                    + $"radius={trace.targetRadius:F1} speed={launchSpec.speed:F1} "
                    + $"targetVel={trace.targetVelocityAtLaunch} lead={aimLead:F1} "
                    + $"barrel={barrelErrorDeg:F2}deg spread={spreadDeg:F2}deg");
            }
            if (!props.continuousBeam && DeltaVLog.Enabled(DeltaVLogModule.Combat)) DeltaVLog.Message(DeltaVLogModule.Combat,
                $"{def.defName} launched from '{source?.label ?? "nowhere"}' " +
                $"(speed {launchSpec.speed:F0}, {(created.map != null ? "mapped" : "mapless")}" +
                $"{(projectile.laser ? ", laser" : "")})");
            return true;
        }

        /// <summary>
        /// Bind one non-persistent collision work item to a mapped spaceflight Pawn. It shares
        /// the personnel SpaceObject pose and never creates another universe object or motion state.
        /// </summary>
        internal bool EnsurePersonnelProxy(MapSpaceObject source)
        {
            PawnSpaceflightShip vessel = source?.PersonnelShip;
            IHardDockingExecutor executor = vessel?.HardDockingExecutor;
            Thing body = executor?.Body;
            ThingDef collisionDef = executor?.CollisionDef;
            CompProperties_SpaceProjectile props = collisionDef?.GetCompProperties<CompProperties_SpaceProjectile>();
            if (props?.hasMap != true) return false;
            Projectile existing = projectiles.FirstOrDefault(p => !p.dead && p.personnelProxy
                && p.containerId == source.objectId);
            if (existing != null)
                return existing.launcher == body && existing.def == collisionDef;
            if (projectiles.Any(p => !p.dead && p.containerId == source.objectId)) return false;
            Projectile proxy = projectilePool.Count > 0 ? projectilePool.Pop() : new Projectile();
            InitializeAttachedProjectile(proxy, source, executor, body, collisionDef, props);
            proxy.personnelProxy = true;
            proxy.adoptedShuttle = false;
            projectiles.Add(proxy);
            return true;
        }

        internal bool HasPersonnelProxy(SpaceObject source, Thing pawn = null)
        {
            if (source == null) return false;
            // TargetView.Valid is a collision hot path; avoid LINQ/delegate allocation here.
            for (int i = 0; i < projectiles.Count; i++)
            {
                Projectile p = projectiles[i];
                if (!p.dead && p.personnelProxy && p.containerId == source.objectId
                    && (pawn == null || p.launcher == pawn)) return true;
            }
            return false;
        }

        internal void RebuildPersonnelProxies()
        {
            foreach (Projectile stale in projectiles.Where(p => p.personnelProxy
                && (p.container is not MapSpaceObject personnel
                    || personnel.PersonnelShip?.Anchor != p.launcher)).ToArray())
                QueueProjectileCleanup(stale, destroyContainer: false);
            foreach (MapSpaceObject personnel in universe.objects
                .OfType<MapSpaceObject>().Where(obj => obj.PersonnelShip != null))
                if (!EnsurePersonnelProxy(personnel))
                    Log.Error($"[DeltaV] Could not rebuild personnel collision proxy for object #{personnel.objectId}.");
        }

        private void RetirePersonnelProxy(int objectId)
        {
            Projectile proxy = projectiles.FirstOrDefault(p => p.personnelProxy
                && p.containerId == objectId);
            if (proxy != null) QueueProjectileCleanup(proxy, destroyContainer: false);
        }

        private static void InitializeAttachedProjectile(Projectile p, SpaceObject source,
            IHardDockingExecutor executor, Thing body, ThingDef collisionDef,
            CompProperties_SpaceProjectile props)
        {
            p.container = source;
            p.building = body as Building;
            p.def = collisionDef;
            p.props = props;
            p.nativeProjectile = null;
            p.timeoutTicks = props.timeoutTicks;
            p.launcher = body;
            p.sourceContainer = null;
            p.selfFire = default;
            p.fleetRoot = default;
            p.launchSweepStart = null;
            p.reflectedByShield = false;
            p.target = default;
            p.targetSampleTick = -1;
            p.targetContainerId = 0;
            p.targetPose = default;
            p.hardDockingExecutor = executor;
            p.hardDockingActive = false;
            p.spawnedAtTick = Find.TickManager.TicksGame;
            p.dead = false;
            p.laser = false;
            p.prevPositionDirection = source.pose.direction;
            p.energyFraction = p.damageScale = p.armorPenetrationScale = p.mass = p.beamEnergyScale = 1f;
            p.boardingDriver = default;
            p.boardingReference = null;
        }

        /// <summary>Register or arm an existing vessel as a collision-completed hard docker.</summary>
        internal bool AdoptHardDocker(SpaceObject source, IHardDockingExecutor executor,
            CombatTarget target)
        {
            Thing body = executor?.Body;
            ThingDef collisionDef = executor?.CollisionDef;
            CompProperties_SpaceProjectile props = collisionDef?.GetCompProperties<CompProperties_SpaceProjectile>();
            if (props == null || !props.hasMap || source?.map != body?.Map
                || !executor.ValidFor(source) || !target.TryResolve(universe, out var resolved)
                || resolved.Container == null) return false;
            Projectile p = projectiles.FirstOrDefault(item => !item.dead
                && item.containerId == source.objectId);
            if (p != null)
            {
                if (!p.personnelProxy || p.hardDockingActive) return false;
                p.hardDockingExecutor = executor;
                return ArmHardDocker(p, source, executor, target, resolved.Container);
            }
            p = projectilePool.Count > 0 ? projectilePool.Pop() : new Projectile();
            InitializeAttachedProjectile(p, source, executor, body, collisionDef, props);
            p.personnelProxy = false;
            p.adoptedShuttle = true;
            projectiles.Add(p);
            if (executor.UsesProjectileRole) source.projectileRoleOverride = true;
            if (ArmHardDocker(p, source, executor, target, resolved.Container)) return true;
            QueueProjectileCleanup(p, destroyContainer: false);
            return false;
        }

        private bool ArmHardDocker(Projectile p, SpaceObject source, IHardDockingExecutor executor,
            CombatTarget target, SpaceObject resolvedTarget)
        {
            ShipBase vessel = executor.Vessel;
            if (p.dead || p.hardDockingActive || vessel?.IsValid != true) return false;
            p.target = target;
            p.targetSampleTick = -1;
            p.hardDockingActive = true;
            p.prevPositionDirection = source.pose.direction;
            p.body.dead = false;
            executor.NotifyHardDockingActive(true);
            p.boardingDriver = DriveSubject.Of(vessel);
            p.boardingReference = pose =>
            {
                SpacePose reference = p.targetPose;
                Vector2 offset = OrbitSphere.Offset(pose.position, reference.position);
                Vector2 relative = SpaceTransform.TransportVelocity(reference, pose.position) - pose.velocity;
                reference.angle = SpaceTransform.WrapAngle(Mathf.Atan2(offset.y, offset.x) - vessel.FrameAngle);
                reference.angularVelocity = offset.sqrMagnitude > 0.01f
                    ? (offset.x * relative.y - offset.y * relative.x) / offset.sqrMagnitude : 0f;
                return reference;
            };
            ResolveTarget(p);
            universe.Autopilot.Intercept(p.boardingDriver, p.boardingReference,
                () => !p.dead && p.hardDockingActive && ResolveTarget(p),
                () => ReleaseHardDocker(source));
            if (DeltaVLog.Enabled(DeltaVLogModule.Combat))
                DeltaVLog.Message(DeltaVLogModule.Combat,
                    $"hard-docking intercept armed object #{source.objectId} target #{resolvedTarget.objectId}");
            return true;
        }

        internal bool ReleaseHardDocker(SpaceObject source)
        {
            if (source == null) return false;
            Projectile p = projectiles.FirstOrDefault(item => IsHardDocker(item)
                && item.hardDockingActive && item.containerId == source.objectId);
            if (p == null) return false;
            if (p.personnelProxy)
            {
                DisarmHardDocker(p);
                return true;
            }
            QueueProjectileCleanup(p, destroyContainer: false);
            return true;
        }

        private void DisarmHardDocker(Projectile p)
        {
            if (p?.hardDockingActive != true) return;
            int sourceId = p.containerId;
            IHardDockingExecutor executor = p.hardDockingExecutor;
            universe.Autopilot.DetachReference(p.boardingDriver, p.boardingReference);
            p.hardDockingActive = false;
            p.target = default;
            p.targetSampleTick = -1;
            p.targetContainerId = 0;
            p.targetPose = default;
            p.boardingDriver = default;
            p.boardingReference = null;
            p.body.dead = true;
            universe.HardDocking.NotifyReleased(sourceId, executor);
        }

        // Kept as a narrow compatibility seam for the existing shuttle regression fixture.
        internal bool AdoptShuttle(SpaceObject shuttle, Building hull, CombatTarget target)
            => AdoptHardDocker(shuttle, hull?.TryGetComp<CompSpaceShuttle>(), target);

        internal bool ReleaseShuttle(SpaceObject shuttle) => ReleaseHardDocker(shuttle);

        internal void NotifyContainerRemoving(SpaceObject container)
        {
            if (container == null) return;
            ForgetHullFrame(container);
            engineGroups.Remove(container.objectId);
            if (pendingHullSound.objectId == container.objectId) pendingHullSound = default;
            muzzleFlashes.RemoveAll(f => f.anchor.objectId == container.objectId);
            impacts.RemoveAll(f => f.anchor.objectId == container.objectId);
            beams.RemoveAll(b => b.sourceObjectId == container.objectId
                || b.fromAnchor?.objectId == container.objectId || b.toAnchor?.objectId == container.objectId);
            foreach (Projectile flight in projectiles)
                if (flight.target.Kind == CombatTargetKind.Container && flight.target.ObjectId == container.objectId
                    || flight.target.Kind == CombatTargetKind.Ship
                        && flight.target.TryResolve(universe, out var resolved) && resolved.Container == container)
                    ForgetTarget(flight);
            Projectile p = projectiles.FirstOrDefault(item => item.containerId == container.objectId);
            if (p != null) QueueProjectileCleanup(p, destroyContainer: !IsHardDocker(p));
        }

        // ---- tick（制导/超时；容器积分之前）----

        /// <summary>
        /// 弹体制导与超时（GameComponentTick 内、容器积分之前调用：本 tick 施加
        /// 有限加速度、积分随即位移，SpaceCollision 在积分后扫掠——先动后撞，§3.3）。
        /// prevPosition 在此记录（扫掠段起点 = 积分前位姿）。
        /// </summary>
        private readonly Queue<(int tick, SpaceObject target, int version, DamageInfo damage,
            Vector2 local, SpaceDamageSource source)> delayedMissileDamage
            = new Queue<(int, SpaceObject, int, DamageInfo, Vector2, SpaceDamageSource)>();

        internal void QueueMissileDamage(SpaceObject target, DamageInfo damage, Vector2 local,
            SpaceDamageSource source) => delayedMissileDamage.Enqueue((Find.TickManager.TicksGame + 1,
                target, target.RepresentationVersion, damage, local, source));

        public void Tick()
        {
            PrepareHullContacts();
            int nowTick = Find.TickManager.TicksGame;
            while (delayedMissileDamage.Count != 0 && delayedMissileDamage.Peek().tick <= nowTick)
            {
                var hit = delayedMissileDamage.Dequeue();
                if (universe.ObjectById(hit.target.objectId) != hit.target
                    || hit.target.RepresentationVersion != hit.version) continue;
                var target = SpaceCollision.TargetView.Of(hit.target);
                if (!target.Valid) continue;
                using (universe.DamageSources.Enter(hit.source))
                    target.ApplyResolvedDamage(null, hit.damage);
                if (!target.Valid)
                    RegisterImpactFx(new SpaceCollision.VisualContact
                    {
                        defender = hit.target, projectileDef = hit.damage.Weapon,
                        localPoint = hit.local,
                        position = target.ToUniverse(hit.local),
                        missileDestroyed = true, destroyed = true
                    });
            }
            if (projectiles.Count > 0)
            {
                int now = Find.TickManager.TicksGame;
                for (int i = projectiles.Count - 1; i >= 0; i--)
                {
                    Projectile p = projectiles[i];
                    if (p.dead) continue;
                    if (p.container == null) { QueueProjectileCleanup(p, !IsHardDocker(p)); continue; }
                    // 有图弹体被图内结算摧毁（PD/毁伤链经 TakeDamage）→ 销毁收尾。
                    if (p.building?.Destroyed == true || p.container?.Payload is AbstractMissile { InterceptionBody: null })
                    {
                        if (IsHardDocker(p)) ReleaseHardDocker(p.container);
                        else DestroyProjectile(p, "intercepted");
                        continue;
                    }
                    // 超时自毁（无后效；激光同 tick 结算不超时）。
                    if (!p.laser && !IsHardDocker(p)
                        && now - p.spawnedAtTick > p.timeoutTicks)
                    {
                        if (IsHardDocker(p)) ReleaseHardDocker(p.container);
                        else DestroyProjectile(p, "timeout");
                        continue;
                    }
                    // 人员受击代理是被动的：不转向、不持有目标。其余飞行体都在这里解析目标，
                    // 因为转向在下面的 AdvanceFlight；普通制导导弹不经过硬对接接管。
                    bool passiveProxy = p.personnelProxy && !p.hardDockingActive;
                    bool hasTarget = !passiveProxy && ResolveTarget(p);
                    if (p.hardDockingActive && (!p.hardDockingExecutor.ValidFor(p.container)
                        || !hasTarget || !universe.Autopilot.IsFollowing(p.boardingDriver, p.boardingReference)))
                    {
                        ReleaseHardDocker(p.container);
                        continue;
                    }
                    p.prevPositionDirection = p.container.pose.direction;
                    if (!p.laser && !IsHardDocker(p) && !passiveProxy) AdvanceFlight(p, hasTarget, now);
                    if (p.props.exhaustTrail && now % 3 == 0
                        && (p.phase != FlightPhase.PoweredFlight || p.motorThrusting))
                        EmitTrail(p, now);
                }
            }
            // 激光线段视觉寿命（纯表现）。
            for (int i = beams.Count - 1; i >= 0; i--)
            {
                if (Find.TickManager.TicksGame - beams[i].bornTick >= beams[i].lifetimeTicks) beams.RemoveAt(i);
            }
            int tick = Find.TickManager.TicksGame;
            for (int i = trailPuffs.Count - 1; i >= 0; i--)
                if (tick - trailPuffs[i].bornTick >= trailPuffs[i].lifetimeTicks)
                {
                    if (trailPuffPool.Count < MaxTrailPuffs) trailPuffPool.Push(trailPuffs[i]);
                    trailPuffs.RemoveAt(i);
                }
            TickCombatVisuals(tick);
        }

        /// <summary>制导只施加有限速度增量；位移仍由容器物理积分，不调用飞船 MPC。</summary>
        private static void AdvanceFlight(Projectile p, bool hasTarget, int now)
        {
            p.rcsTurnSign = 0f;
            p.motorThrusting = false;
            if (p.phase == FlightPhase.ColdLaunch)
            {
                if (now < p.coldLaunchEndsTick) return;
                p.phase = p.props.guided && hasTarget && p.props.initialTurnTicks > 0
                    ? FlightPhase.InitialTurn : FlightPhase.PoweredFlight;
                p.motorStartedTick = now;
            }
            if (p.phase == FlightPhase.InitialTurn)
            {
                bool aligned = !hasTarget || TurnTowards(p,
                    OrbitSphere.Offset(p.container.pose.position, p.targetPose.position),
                    Mathf.Max(p.props.turnRateDegPerSec, p.props.initialTurnRateDegPerSec));
                if (!aligned && now - p.coldLaunchEndsTick + 1 < p.props.initialTurnTicks) return;
                p.phase = FlightPhase.PoweredFlight;
                p.motorStartedTick = now;
            }
            if (p.props.guided && hasTarget)
            {
                Vector2 toTarget = OrbitSphere.Offset(p.container.pose.position, p.targetPose.position);
                if (toTarget.sqrMagnitude < 1e-8f) return;
                Vector2 lineOfSight = toTarget.normalized;
                Vector2 targetVelocity = SpaceTransform.TransportVelocity(p.targetPose,
                    p.container.pose.position);
                Vector2 relativeVelocity = p.container.pose.velocity - targetVelocity;
                Vector2 lateralVelocity = relativeVelocity
                    - lineOfSight * Vector2.Dot(relativeVelocity, lineOfSight);
                // 始终以视线为朝向基准，只用横向漂移修正偏角；微小速度残差不能让弹头反向翻转。
                TurnTowards(p, lineOfSight * p.cruiseSpeed - lateralVelocity,
                    p.props.turnRateDegPerSec);
                Vector2 desiredVelocity = targetVelocity + lineOfSight * p.cruiseSpeed;
                Vector2 correction = desiredVelocity - p.container.pose.velocity;
                if (correction.sqrMagnitude <= GuidanceVelocityTolerance * GuidanceVelocityTolerance)
                    return;
                Vector2 forward = SpaceTransform.Rotate(Vector2.right, p.container.pose.angle);
                float projectedCorrection = Vector2.Dot(correction, forward);
                if (projectedCorrection > 0f)
                {
                    float deltaVelocity = Mathf.Min(p.motorDeltaVelocityPerTick, projectedCorrection);
                    p.container.pose.velocity += forward * deltaVelocity;
                    p.motorThrusting = deltaVelocity > 0f;
                }
            }
            else if (now - p.motorStartedTick < p.props.accelerationTicks)
            {
                // 失锁后仅完成已开始的点火段；随后保持当前宇宙速度漂移。
                p.container.pose.velocity += SpaceTransform.Rotate(Vector2.right, p.container.pose.angle)
                    * p.motorDeltaVelocityPerTick;
                p.motorThrusting = p.motorDeltaVelocityPerTick > 0f;
            }
        }

        private static float MotorProgress(Projectile p, int now) => p.props.accelerationTicks > 0
            ? Mathf.Clamp01((float)(now - p.motorStartedTick + 1) / p.props.accelerationTicks) : 1f;

        /// <summary>只转弹体朝向；转向本身不改变平移速度。</summary>
        private static bool TurnTowards(Projectile p, Vector2 desired, float turnRate)
        {
            if (desired.sqrMagnitude < 1e-8f) return true;
            desired.Normalize();
            Vector2 current = SpaceTransform.Rotate(Vector2.right, p.container.pose.angle);
            float error = Mathf.Atan2(current.x * desired.y - current.y * desired.x,
                Vector2.Dot(current, desired));
            float maxTurn = Mathf.Max(0f, turnRate) * Mathf.Deg2Rad * Dt;
            float turn = Mathf.Clamp(error, -maxTurn, maxTurn);
            Vector2 newDir = SpaceTransform.Rotate(current, turn);
            if (p.phase == FlightPhase.InitialTurn && Mathf.Abs(turn) > 0.001f) p.rcsTurnSign = Mathf.Sign(turn);
            p.container.pose.angle = Mathf.Atan2(newDir.y, newDir.x);
            return Mathf.Abs(error) <= maxTurn + 0.0001f;
        }
        private static SpacePose ExhaustPose(Projectile p)
            => SpaceTransform.RigidPointPose(p.container.pose, p.props.exhaustOffset, 0f);

        private void EmitTrail(Projectile p, int now)
        {
            if (IsHardDocker(p)) return; // Hard dockers use their real thruster visuals.
            bool powered = p.phase == FlightPhase.PoweredFlight;
            SpacePose nozzle = ExhaustPose(p);
            TrailPuff puff = trailPuffPool.Count > 0 ? trailPuffPool.Pop() : new TrailPuff();
            puff.pos = nozzle.position;
            puff.bornTick = now;
            puff.lifetimeTicks = powered ? Mathf.Max(1, p.props.smokeLifetimeTicks) : 24;
            puff.size = Mathf.Max(0.1f, p.props.exhaustSize * (powered ? 1f : 0.22f));
            trailPuffs.Add(puff);
            if (trailPuffs.Count > MaxTrailPuffs)
            {
                if (trailPuffPool.Count < MaxTrailPuffs) trailPuffPool.Push(trailPuffs[0]);
                trailPuffs.RemoveAt(0);
            }
        }

        // 同 tick 的制导与限定命中对象消费同一次身份解析；不在碰撞阶段重新选船。
        private bool ResolveTarget(Projectile p)
        {
            int tick = Find.TickManager.TicksGame;
            if (p.targetSampleTick != tick)
            {
                p.targetSampleTick = tick;
                p.targetContainerId = 0;
                if (p.target.TryResolve(universe, out var resolved)
                    && (p.props?.hostileTargetsOnly != true || HostileLock(p, resolved)))
                { p.targetContainerId = resolved.Container?.objectId ?? 0; p.targetPose = resolved.Pose; }
                else ForgetTarget(p); // 身份消失后永久停止制导，不等待另一个同号对象。
            }
            return p.targetContainerId != 0 && universe.ObjectById(p.targetContainerId) != null;
        }

        private static bool HostileLock(Projectile p, ResolvedCombatTarget target)
        {
            Faction firingFaction = p.container.faction;
            if (target.Ship != null) return target.Ship.Faction.HostileTo(firingFaction);
            if (target.Container == null) return false;
            if (p.target.MapPoint is Vector2 point)
            {
                var view = SpaceCollision.TargetView.Of(target.Container);
                var cell = new IntVec3(Mathf.FloorToInt(point.x), 0, Mathf.FloorToInt(point.y));
                if (!cell.InBounds(view.map)) return false;
                view.TryStructure(cell, out _, out Thing thing);
                return view.FactionAt(thing, cell).HostileTo(firingFaction);
            }
            // An unqualified lock on a mixed map cannot identify a particular enemy.
            return target.Container.Factions.All(faction => faction.HostileTo(firingFaction));
        }

        private static void ForgetTarget(Projectile p)
        {
            p.target = default;
            p.targetContainerId = 0;
            p.targetPose = default;
            p.targetSampleTick = Find.TickManager.TicksGame;
            p.body.requiredDefender = null;
            // 若失效发生在同一批碰撞后效中，不能把已提交的侵入扫掠变成不限定守方。
            if (p.hardDockingActive) p.body.dead = true;
        }

        // ---- 碰撞调度（容器积分之后）----

        /// <summary>
        /// 组装在飞弹体的扫掠查询并结算（GameComponentTick 容器积分之后调用）。
        /// 激光在此完成全射程即时扫掠并随即销毁。
        /// </summary>
        public void ResolveCollisions()
        {
            collisionBodies.Clear();
            try
            {
                ResolveCollisionWork();
                collisionBodies.Clear();
                ResolveHullContacts();
                foreach (var contact in visualContacts) RegisterImpactFx(contact);
            }
            finally
            {
                visualContacts.Clear();
                collisionBodies.Clear();
                FinishHullContacts();
            }
        }

        private void ResolveCollisionWork()
        {
            sweepScratch.Clear();
            bodyScratch.Clear();
            visualContacts.Clear();
            long schedulingStart = universe.Performance.Start();
            int targetCount = RefreshCollisionSchedulingTargets(out bool targetSetChanged);
            int exactChecks = 0, skippedChecks = 0, invalidations = 0, maxSkipStreak = 0;
            bool traceCannons = false;
            for (int i = 0; i < projectiles.Count; i++)
            {
                Projectile p = projectiles[i];
                if (p.dead) continue;
                if (p.personnelProxy && !p.hardDockingActive) continue;
                if (p.props.continuousBeam)
                {
                    if (p.launcher?.Spawned != true || p.sourceContainer?.map != p.launcher.Map)
                    { DestroyProjectile(p, "emitter removed"); continue; }
                    // 连续束使用积分后的炮口与安装方向，避免快船拖出一 tick 的旧起点。
                    p.laserFromDirection = SpaceTransform.MapPointDirection(p.sourceContainer, p.launcher.Map, p.continuousFromLocal);
                    p.laserToDirection = SpaceTransform.MapPointDirection(p.sourceContainer, p.launcher.Map, p.continuousToLocal);
                }
                bool hasTarget = ResolveTarget(p);
                SpaceObject targetContainer = hasTarget ? universe.ObjectById(p.targetContainerId) : null;
                // 解除接管会立即移出工作表；保留其余弹体的处理顺序，容器已消失也能收尾。
                if (p.hardDockingActive && !hasTarget)
                {
                    bool remainsAttached = p.personnelProxy;
                    ReleaseHardDocker(p.container);
                    if (!remainsAttached) i--;
                    continue;
                }
                bool forceExact = p.laser || p.hardDockingActive || p.launchSweepStart.HasValue
                    || FuseCrossesSweep(p)
                    || p.cannonTrace is { reported: false };
                AddProjectileSweep(p, targetContainer);
                p.collisionCheckedThisTick = RequiresExactCollision(p, forceExact, ref invalidations);
                if (p.collisionCheckedThisTick)
                {
                    AttachSweepCallbacks(p);
                    p.collisionSkipStreak = 0;
                    bodyScratch.Add(p.body);
                    exactChecks++;
                }
                else
                {
                    if (p.timedFuseRemaining >= 0f)
                    {
                        p.timedFuseRemaining -= OrbitSphere.ArcCells(p.body.fromDirection, p.body.toDirection);
                        p.body.timedFuseRemaining = p.timedFuseRemaining;
                    }
                    p.collisionSkipStreak++;
                    if (p.collisionSkipStreak > maxSkipStreak) maxSkipStreak = p.collisionSkipStreak;
                    skippedChecks++;
                }
                if (p.cannonTrace is { reported: false }) traceCannons = true;
            }
            universe.Performance.RecordCollisionScheduling(targetCount, exactChecks, skippedChecks,
                invalidations, targetSetChanged, maxSkipStreak);
            universe.Performance.Record(PerformanceStage.CollisionSchedule, schedulingStart);
            if (traceCannons)
                foreach (Projectile p in sweepScratch) SampleCannonTrace(p);
            SpaceCollision.SweepAndResolve(universe, bodyScratch,
                SchedulingTargets, SchedulingTargetMotion, SchedulingBuckets);
            foreach (Projectile p in sweepScratch)
                if (p.collisionCheckedThisTick) StoreCollisionCertificate(p);
            if (traceCannons)
                foreach (Projectile p in sweepScratch) ResolveCannonTrace(p);
            foreach (SpaceCollision.VisualContact contact in visualContacts) RegisterImpactFx(contact);
            visualContacts.Clear();
            foreach (Projectile p in sweepScratch)
            {
                if (p.container?.Payload is AbstractMissile { InterceptionBody: null })
                    DestroyProjectile(p, "intercepted");
                if (p.dead || p.laser || !p.body.didRedirect) continue;
                p.container.pose.velocity = SpaceTransform.TransportTangent(p.container.pose.velocity,
                    p.container.pose.position, p.body.to);
                p.container.pose.MoveTo(p.body.toDirection);
                Vector2 direction = p.container.pose.velocity.normalized;
                p.container.pose.angle = Mathf.Atan2(direction.y, direction.x);
                p.reflectedByShield |= p.body.reflectedByShield;
            }
            foreach (Projectile p in sweepScratch)
            {
                if (p.dead) continue;
                // 碰撞链已经扣过一次冲击预算；速度与弹药穿甲系数不再重复衰减。
                p.energyFraction = p.body.energyFraction;
                p.timedFuseRemaining = p.body.timedFuseActive ? p.body.timedFuseRemaining : -1f;
                if (p.body.didContinue) p.container.pose.MoveTo(p.body.toDirection);
            }
            // 激光当 tick 消费完毕：视觉线段（命中点或全射程）+ 销毁。
            foreach (Projectile p in sweepScratch)
            {
                if (!p.laser) continue;
                Vector3 end = p.body.resolvedHit ? p.body.resolvedHitUniverse : p.body.to;
                RecordBeamSegment(p, p.body.from, end, p.beamStart,
                    BeamAnchor(p.body.resolvedHit ? p.body.resolvedHitDefender : p.sourceContainer, end), p.beamSegment);
                beams.RemoveAll(b => b.weaponIdentity == (p.weapon?.Identity ?? 0)
                    && b.sourceObjectId == (p.sourceContainer?.objectId ?? 0) && b.segment > p.beamSegment);
                if (!p.dead) DestroyProjectile(p, "laser spent");
            }
        }

        // Current sweep only: identifies the actual outcome owner without another projectile registry.
        private readonly Dictionary<SpaceObject, SpaceCollision.SweptBody> collisionBodies =
            new Dictionary<SpaceObject, SpaceCollision.SweptBody>();
        internal SpaceCollision.SweptBody CollisionBodyOf(SpaceObject owner) =>
            owner != null && collisionBodies.TryGetValue(owner, out var body) ? body : null;
        internal bool CollisionRetired(SpaceObject owner) => CollisionBodyOf(owner)?.dead == true;
        private System.Func<SpaceObject, float, SpacePose?> contactPose;
        private SpacePose? ContactPoseOf(SpaceObject owner, float fraction)
        {
            if (owner.map != null) return MapContactPoseOf(owner, fraction);
            var body = CollisionBodyOf(owner);
            if (body == null) return null;
            SpacePose start = owner.pose;
            start.MoveTo(body.fromDirection);
            SpacePose contact = SpaceTransform.LerpPose(start, owner.pose, body.sweepStartFraction >= 1f ? 0f
                : Mathf.Clamp01((fraction - body.sweepStartFraction) / (1f - body.sweepStartFraction)));
            contact.velocity = SpaceTransform.TransportVelocity(owner.pose, contact.position);
            return contact;
        }
        private void AddProjectileSweep(Projectile p, SpaceObject targetContainer = null)
        {
            SpaceCollision.SweptBody body = p.body;
            body.attacker = p.container;
            body.projectileDef = p.def;
            body.laser = p.laser;
            body.attackerBuilding = p.building;
            body.excludeContainer = p.reflectedByShield ? null : p.sourceContainer;
            body.selfFire = p.selfFire;
            body.fleetRoot = p.fleetRoot;
            body.requiredDefender = p.hardDockingActive ? targetContainer : null;
            body.ignoreNonHostileProjectiles = !p.reflectedByShield;
            body.launcher = p.launcher;
            body.weapon = p.weapon;
            body.damageSource = p.damageSource;
            body.timedFuseActive = p.timedFuseRemaining >= 0f;
            body.timedFuseRemaining = p.timedFuseRemaining;
            body.dead = false;
            body.resolvedHit = false;
            body.onVisualContact = p.cannonTrace is { reported: false } trace
                ? trace.onContact : QueueVisualContact;
            body.didRedirect = false;
            body.reflectedByShield = false;
            body.continued = body.didContinue = false;
            body.sweepRadius = FootprintRadius(p.def);
            body.noseHalfWidth = p.hardDockingExecutor?.NoseHalfWidth
                ?? (p.adoptedShuttle ? p.def.Size.x * 0.5f : 0f);
            body.noseForwardOffset = p.hardDockingExecutor?.NoseForwardOffset
                ?? (p.adoptedShuttle ? (p.def.Size.z - 1) * 0.5f : 0f);
            body.damageScale = p.damageScale;
            body.energyFraction = p.energyFraction;
            body.armorPenetrationScale = p.armorPenetrationScale;
            body.mass = p.mass; body.beamEnergyScale = p.beamEnergyScale;
            body.hullSource = null;
            body.hullSourceMap = null;
            body.defenderStart = contactPose ??= ContactPoseOf;
            body.sweepStartFraction = 0f;
            if (p.laser)
            {
                // 专用点防束在结算 tick 追踪导弹现位，避免一 tick 位移把必中特性变成擦边。
                if (SpaceImpactEffects.GuaranteedMissileHit(p.def, targetContainer?.InterceptionBody?.def))
                    p.laserToDirection = targetContainer.pose.direction;
                body.fromDirection = p.laserFromDirection;
                body.toDirection = p.laserToDirection;
            }
            else
            {
                body.fromDirection = p.launchSweepStart ?? p.prevPositionDirection;
                p.launchSweepStart = null;
                body.toDirection = p.container.pose.direction;
            }
            p.beamSegment = 0;
            p.beamStart = p.laser ? BeamAnchor(p.sourceContainer, body.from) : null;
            sweepScratch.Add(p);
            if (body.attacker != null) collisionBodies[body.attacker] = body;
        }

        private void AttachSweepCallbacks(Projectile p)
        {
            Projectile captured = p;
            SpaceCollision.SweptBody body = p.body;
            body.onSelfDestruct = delegate
            {
                if (IsHardDocker(captured)) ReleaseHardDocker(captured.container);
                else
                {
                    DestroyProjectile(captured, "impact");
                }
            };
            body.onStructureImpact = p.nativeProjectile != null
                ? (defender, hitThing, hitCell, hit, localDirection) => QueueNativeImpact(
                    captured, defender, hitThing, hitCell, hit, localDirection)
                : null;
            body.onPlace = p.hardDockingActive && p.hardDockingExecutor != null
                ? (System.Action<SpaceObject, Vector3, Vector2>)((defender, hit, _) =>
                {
                    universe.HardDocking.NotifyContact(captured.hardDockingExecutor,
                        captured.container, defender, hit, captured.body.resolvedHitLocal,
                        captured.body.resolvedHitCell);
                }) : null;
            body.onShieldRedirect = delegate (Vector3 from, Vector3 hit, SpaceObject defender)
            {
                if (captured.laser)
                {
                    VisualAnchor? shield = BeamAnchor(defender, hit);
                    RecordBeamSegment(captured, from, hit, captured.beamStart, shield, captured.beamSegment++);
                    captured.beamStart = shield;
                }
            };
            body.onShieldShatter = delegate (Vector3 hit, SpaceObject defender,
                Vector2 relativeVelocity, Vector2 outwardNormal, float impulse, int fragmentCount)
            {
                SpaceShieldProjectileBehavior.SpawnFragments(this, captured.def,
                    captured.sourceContainer, defender, captured.launcher, hit,
                    relativeVelocity, outwardNormal, impulse, captured.mass,
                    captured.armorPenetrationScale, captured.reflectedByShield, captured.body.damageScale * captured.body.energyFraction,
                    fragmentCount, Mathf.Max(0, captured.timeoutTicks
                        - (Find.TickManager.TicksGame - captured.spawnedAtTick)));
            };
        }

        private static bool FuseCrossesSweep(Projectile projectile)
        {
            if (projectile.timedFuseRemaining < 0f || projectile.container == null) return false;
            var from = projectile.laser ? projectile.laserFromDirection
                : projectile.launchSweepStart ?? projectile.prevPositionDirection;
            var to = projectile.laser ? projectile.laserToDirection : projectile.container.pose.direction;
            return projectile.timedFuseRemaining <= OrbitSphere.ArcCells(from, to) + 1e-4f;
        }

        private void SampleCannonTrace(Projectile p)
        {
            CannonShotTrace trace = p.cannonTrace;
            if (trace == null || trace.reported || p.container == null
                || !trace.target.TryResolve(universe, out var current)) return;
            Vector2 end = OrbitSphere.Offset(current.Pose.position, p.body.to);
            Vector2 start = OrbitSphere.Offset(current.Pose.position, p.body.from)
                + current.Pose.velocity * Dt;
            Vector2 sweep = end - start;
            float fraction = sweep.sqrMagnitude < 1e-8f ? 0f
                : Mathf.Clamp01(-Vector2.Dot(start, sweep) / sweep.sqrMagnitude);
            trace.closestCenter = Mathf.Min(trace.closestCenter,
                (start + fraction * sweep).magnitude);
            float elapsed = (Find.TickManager.TicksGame - p.spawnedAtTick) * Dt;
            Vector3 expected = OrbitSphere.Move(trace.targetAtLaunch,
                trace.targetVelocityAtLaunch * elapsed);
            Vector2 drift = OrbitSphere.Offset(expected, current.Pose.position);
            trace.targetDrift = drift.magnitude;
            trace.lateralDrift = Mathf.Abs(Vector2.Dot(drift,
                new Vector2(-trace.launchDirection.y, trace.launchDirection.x)));
        }

        private void ResolveCannonTrace(Projectile p)
        {
            CannonShotTrace trace = p.cannonTrace;
            if (trace == null || trace.reported) return;
            if (trace.hullContact) { ReportCannonTrace(p, "hull-hit"); return; }
            if (p.dead)
            {
                ReportCannonTrace(p, trace.shieldContact ? "shield-intercept"
                    : p.body.resolvedHit ? "other-impact" : "removed");
                return;
            }
            if (!trace.target.TryResolve(universe, out var current) || p.container == null)
                return;
            Vector2 relativeVelocity = SpaceTransform.TransportVelocity(
                p.container.pose, current.Pose.position) - current.Pose.velocity;
            if (relativeVelocity.sqrMagnitude < 1e-8f) return;
            Vector2 relativePosition = OrbitSphere.Offset(current.Pose.position,
                p.container.pose.position);
            if (Vector2.Dot(relativePosition, relativeVelocity.normalized)
                > trace.targetRadius + 2f)
                ReportCannonTrace(p, "miss");
        }

        private void ReportCannonTrace(Projectile p, string outcome)
        {
            CannonShotTrace trace = p.cannonTrace;
            if (trace == null || trace.reported) return;
            trace.reported = true;
            if (!DeltaVLog.Enabled(DeltaVLogModule.Development)) return;
            string closest = float.IsInfinity(trace.closestCenter) ? "n/a"
                : trace.closestCenter.ToString("F1");
            string clearance = float.IsInfinity(trace.closestCenter) ? "n/a"
                : (trace.closestCenter - trace.targetRadius).ToString("F1");
            DeltaVLog.Message(DeltaVLogModule.Development,
                $"cannon-shot result id={p.containerId} target={trace.target.Ship} "
                + $"outcome={outcome} flight={(Find.TickManager.TicksGame - p.spawnedAtTick) * Dt:F2}s "
                + $"closestCenter={closest} circleClearance={clearance} "
                + $"targetDrift={trace.targetDrift:F1} lateralDrift={trace.lateralDrift:F1}");
        }

        internal void RecordTractorBeam(CompSpaceWeapon weapon, SpaceObject receiver, SpaceObject target,
            Vector3? targetPoint = null)
        {
            Thing launcher = weapon.parent;
            Beam beam = beams.Find(b => b.weaponIdentity == weapon.Identity && b.sourceObjectId == receiver.objectId);
            if (beam == null) { beam = new Beam(); AddBounded(beams, beam, 256); }
            beam.weaponIdentity = weapon.Identity;
            beam.continuousWeapon = weapon;
            beam.from = SpaceTransform.MapPointToUniverse(receiver, launcher.Map, SpaceWeaponGeometry.MuzzleMapPoint(weapon));
            beam.to = targetPoint ?? target.pose.position;
            beam.fromAnchor = BeamAnchor(receiver, beam.from);
            beam.toAnchor = BeamAnchor(target, beam.to);
            beam.followsMuzzle = true;
            beam.segment = beam.holdTicks = 0;
            beam.bornTick = Find.TickManager.TicksGame;
            beam.width = weapon.WeaponProps.projectileDef?.GetCompProperties<CompProperties_SpaceProjectile>()?.laserBeamWidth ?? .18f;
            beam.style = CombatVisualStyle.Tractor;
            beam.continuousLauncher = launcher;
            beam.sourceObjectId = receiver.objectId;
            beam.sourceMapId = receiver.map.uniqueID;
            beam.lifetimeTicks = 2;
        }

        private VisualAnchor? BeamAnchor(SpaceObject obj, Vector3 position)
        {
            if (obj?.map != null && !obj.map.Disposed)
                return Anchor(obj, SpaceTransform.UniverseToMapPoint(obj, obj.map, position), position);
            if (obj?.Payload?.Recoverable == true || obj?.Payload?.InterceptionBody != null)
                return Anchor(obj, SpaceTransform.UniverseToShipLocal(obj.pose, position), position);
            return null;
        }

        private void RecordBeamSegment(Projectile p, Vector3 from, Vector3 end,
            VisualAnchor? startAnchor, VisualAnchor? endAnchor, int segment)
        {
            Beam beam = p.weapon != null || p.props.continuousBeam
                ? beams.Find(b => b.weaponIdentity == (p.weapon?.Identity ?? 0)
                    && b.sourceObjectId == p.sourceContainer.objectId && b.segment == segment
                    && (p.weapon != null || b.continuousLauncher == p.launcher))
                : null;
            if (beam == null)
            {
                beam = new Beam();
                AddBounded(beams, beam, 256);
            }
            beam.weaponIdentity = p.weapon?.Identity ?? 0;
            beam.continuousWeapon = p.weapon;
            if (p.weapon != null) p.weapon.lastBeamTriggerTick = Find.TickManager.TicksGame;
            beam.from = from;
            beam.to = end;
            beam.fromAnchor = startAnchor;
            beam.toAnchor = endAnchor;
            beam.segment = segment;
            beam.followsMuzzle = segment == 0;
            beam.bornTick = Find.TickManager.TicksGame;
            beam.width = p.props.laserBeamWidth;
            beam.style = p.props.visualStyle;
            beam.continuousLauncher = p.props.continuousBeam ? p.launcher : null;
            beam.sourceObjectId = p.sourceContainer?.objectId ?? 0;
            beam.sourceMapId = p.sourceContainer?.map?.uniqueID ?? -1;
            // 留到下一 tick 供同一设备复用；VisibleAt 只允许本 tick 的连续束显示。
            beam.holdTicks = !p.props.continuousBeam && !p.props.guaranteedHitMissiles
                ? Mathf.Max(0, p.weapon?.ShotInterval ?? 0) : 0;
            beam.lifetimeTicks = p.props.continuousBeam ? 2 : p.props.guaranteedHitMissiles ? 7 : beam.holdTicks + BeamLifetimeTicks;
        }

        /// <summary>弹体脚印等效半径（1×1 ≈ 0.71、2×1 ≈ 1.12）。</summary>
        internal static float FootprintRadius(ThingDef def)
        {
            float radius = def.GetCompProperties<CompProperties_SpaceProjectile>()?.collisionRadius ?? -1f;
            return radius >= 0f ? radius : Mathf.Sqrt(def.Size.x * def.Size.x + def.Size.z * def.Size.z) * 0.5f;
        }

        // ---- 销毁与图池 ----

        /// <summary>
        /// 销毁一枚弹体（帧边界）：注销容器、有图清内容归池。dead 立即置位（本 tick
        /// 后续事件跳过），实际收尾经 QueueFrameAction。
        /// </summary>
        private void DestroyProjectile(Projectile p, string reason)
        {
            if (p.dead) return;
            if (reason != "impact") ReportCannonTrace(p, reason);
            if (!p.props.continuousBeam && DeltaVLog.Enabled(DeltaVLogModule.Combat))
                DeltaVLog.Message(DeltaVLogModule.Combat,
                    $"{p.def?.defName} #{p.containerId} destroyed ({reason})");
            QueueProjectileCleanup(p, destroyContainer: true);
        }

        // Ordinary destruction, reset and external removal share one retirement path.
        // Unregister owns the payload and must never touch a replacement representation.
        private void QueueProjectileCleanup(Projectile p, bool destroyContainer)
        {
            if (p.dead) return;
            p.dead = true;
            p.body.dead = true;
            int expectedId = p.containerId;
            SpaceObject original = p.container;
            int expectedVersion = original?.RepresentationVersion ?? 0;
            if (!destroyContainer)
            {
                bool wasHardDocking = p.hardDockingActive;
                if (wasHardDocking)
                {
                    universe.Autopilot.DetachReference(p.boardingDriver, p.boardingReference);
                }
                projectiles.Remove(p);
                if (original != null && (p.hardDockingExecutor?.UsesProjectileRole == true
                    || p.hardDockingExecutor == null && p.adoptedShuttle))
                    original.projectileRoleOverride = false;
                if (wasHardDocking)
                    universe.HardDocking.NotifyReleased(expectedId, p.hardDockingExecutor);
            }
            universe.QueueFrameAction(delegate
            {
                // A stale callback must not recycle a pooled record's next occupant.
                if (!p.dead || p.containerId != expectedId) return;
                projectiles.Remove(p);
                SpaceObject container = p.container;
                if (destroyContainer && container != null && container.RepresentationVersion == expectedVersion)
                    universe.UnregisterObject(container);
                RecycleProjectile(p);
            });
        }

        private void RecycleProjectile(Projectile p)
        {
            ReportCannonTrace(p, "removed");
            p.container = null;
            p.def = null;
            p.props = null;
            p.building = null;
            p.nativeProjectile = null;
            p.timeoutTicks = 0;
            p.globeEntry = null;
            p.launcher = null;
            p.weapon = null;
            p.sourceContainer = null;
            p.reflectedByShield = false;
            p.target = default;
            p.targetSampleTick = -1;
            p.targetContainerId = 0;
            p.targetPose = default;
            p.hardDockingExecutor = null;
            p.personnelProxy = false;
            p.hardDockingActive = false;
            p.adoptedShuttle = false;
            p.boardingDriver = default;
            p.boardingReference = null;
            p.dead = false;
            p.laser = false;
            p.continuousFromLocal = p.continuousToLocal = default;
            p.beamStart = null;
            p.beamSegment = 0;
            p.phase = FlightPhase.ColdLaunch;
            p.coldLaunchEndsTick = p.motorStartedTick = 0;
            p.motorDeltaVelocityPerTick = p.cruiseSpeed = p.rcsTurnSign = 0f;
            p.motorThrusting = false;
            p.damageScale = p.energyFraction = 1f;
            p.armorPenetrationScale = p.mass = p.beamEnergyScale = 1f;
            p.timedFuseRemaining = -1f;
            p.damageSource = default;
            p.cannonTrace = null;
            p.collisionClearance = 0f;
            p.collisionTargetEpoch = 0;
            p.collisionFaction = null;
            p.collisionIgnoreNonHostile = false;
            p.collisionCheckedThisTick = false;
            p.collisionSkipStreak = 0;
            p.body.attacker = null;
            p.body.projectileDef = null;
            p.body.attackerBuilding = null;
            p.body.excludeContainer = null;
            p.body.selfFire = default;
            p.body.fleets = null;
            p.fleetRoot = p.body.fleetRoot = default;
            p.body.hullSource = null;
            p.body.hullSourceMap = null;
            p.body.defenderStart = null;
            p.body.requiredDefender = null;
            p.body.noseHalfWidth = 0f;
            p.body.noseForwardOffset = 0f;
            p.body.launcher = null;
            p.body.weapon = null;
            p.body.damageSource = default;
            p.body.timedFuseActive = false;
            p.body.timedFuseRemaining = -1f;
            p.body.onSelfDestruct = null;
            p.body.onStructureImpact = null;
            p.body.onVisualContact = null;
            p.body.onPlace = null;
            p.body.resolvedHitDefender = null;
            p.body.resolvedHitCell = IntVec3.Invalid;
            p.body.dead = false;
            p.body.resolvedHit = false;
            p.body.continued = p.body.didContinue = false;
            p.body.schedulingClearance = 0f;
            if (projectilePool.Count < MaxPooledProjectiles) projectilePool.Push(p);
        }

        public string PoolStatus() => $"in-flight={projectiles.Count} beams={beams.Count}";

        public void ResetFlow()
        {
            ResetNativeProjectileFlow();
            ResetCollisionScheduling();
            collisionBodies.Clear();
            globeVisuals.Clear();
            for (int i = projectiles.Count - 1; i >= 0; i--)
            {
                QueueProjectileCleanup(projectiles[i], !IsHardDocker(projectiles[i]));
            }
            FinishHullContacts();
            hullSources.Clear();
            hullSourcesByOwner.Clear();
            hullSourceBuffer.Clear();
            hullSourcesDirty = false;
            HullRequests = 0;
            beams.Clear();
            trailPuffs.Clear();
            trailPuffPool.Clear();
            muzzleFlashes.Clear();
            impacts.Clear();
            particles.Clear();
            ResetMotionFeedback();
            soundTicks.Clear();
            visualSequence = 0;
            visualContacts.Clear();
            delayedMissileDamage.Clear();
        }

        // ---- 渲染（ShellRenderer 前台层；有图/无图弹体同一路径，图形取自 def）----

        /// <summary>
        /// 弹体与激光线段渲染（前景效果管线，聚焦帧投影）。返回消耗后
        /// 的下一槽位号。弹体贴图和在飞曳光共用弹体姿态。
        /// </summary>
        internal int TryEmitProjectiles(SpaceObject frame, Map frameMap, ShellLayer layer, int baseSlot)
        {
            int slot = baseSlot;
            shieldVisualScratch.Clear();
            foreach (SpaceObject obj in universe.objects)
                SpaceCollision.CollectVisibleShieldSegments(obj, shieldVisualScratch);
            if (shieldVisualScratch.Count > 0)
            {
                float altitude = AltitudeLayer.Terrain.AltitudeFor() + Altitudes.AltInc * 11f;
                foreach (SpaceCollision.ShieldVisualSegment segment in shieldVisualScratch)
                {
                    Vector3 a = SpaceTransform.FocusedDrawPosition(frame, frameMap,
                        segment.from, altitude);
                    Vector3 b = SpaceTransform.FocusedDrawPosition(frame, frameMap,
                        segment.to, altitude);
                    Vector3 delta = b - a;
                    float span = new Vector2(delta.x, delta.z).magnitude;
                    if (span < 0.1f) continue;
                    float angle = Mathf.Atan2(delta.z, delta.x) + frame.pose.angle;
                    Quaternion rotation = SpaceTransform.FocusedMeshRotation(frame, angle);
                    MapOverlayRenderer.CollectSingleQuad(MeshPool.plane10,
                        Matrix4x4.TRS((a + b) * 0.5f, rotation,
                            new Vector3(span, 1f, 0.8f)), ShieldLineMaterial(segment.mode));
                    ShellLayer.Slot shieldSlot = layer.At(slot++);
                    shieldSlot.layer.Emit(shieldSlot);
                }
            }
            if (trailPuffs.Count > 0)
            {
                EnsureImpactMaterials();
                Quaternion level = SpaceTransform.FocusedMeshRotation(frame, frame.pose.angle);
                float altitude = AltitudeLayer.Terrain.AltitudeFor() + Altitudes.AltInc * 9f;
                int now = Find.TickManager.TicksGame;
                MapOverlayRenderer.BeginQuadBatch();
                foreach (TrailPuff puff in trailPuffs)
                {
                    float age = Mathf.Clamp01((float)(now - puff.bornTick) / puff.lifetimeTicks);
                    Vector3 pos = SpaceTransform.FocusedDrawPosition(frame, frameMap, puff.pos, altitude);
                    float size = puff.size * (0.65f + age * 1.55f);
                    Material material = exhaustSmokeMaterials[Mathf.Clamp(
                        Mathf.FloorToInt(age * exhaustSmokeMaterials.Length),
                        0, exhaustSmokeMaterials.Length - 1)];
                    MapOverlayRenderer.AddQuadToBatch(MeshPool.plane10,
                        Matrix4x4.TRS(pos, level, new Vector3(size, 1f, size)), material);
                }
                ShellLayer.Slot smokeSlot = layer.At(slot++);
                smokeSlot.layer.Emit(smokeSlot);
            }
            if (projectiles.Count > 0)
            {
                float altitude = AltitudeLayer.Terrain.AltitudeFor() + Altitudes.AltInc * 10f;
                foreach (Projectile p in projectiles)
                {
                    if (p.dead) continue;
                    // 接管的跳帮艇继续由真实 Map 的船壳代理绘制，弹体层只添尾焰。
                    if (!p.laser && !IsHardDocker(p))
                    {
                        Vector3 pos = SpaceTransform.FocusedDrawPosition(frame, frameMap,
                            p.container.pose, Vector2.zero, altitude);
                        Quaternion rot = SpaceTransform.FocusedSpriteRotation(frame, p.container.pose);
                        EmitTracer(p, frame, pos, rot, layer, ref slot);
                        if (p.container.Payload == null)
                        {
                            Graphic graphic = p.def.graphicData?.Graphic;
                            Material material = graphic?.MatAt(Rot4.North);
                            if (material != null)
                            {
                                MapOverlayRenderer.CollectSingleQuad(graphic.MeshAt(Rot4.North),
                                    Matrix4x4.TRS(pos, rot, Vector3.one), material);
                                var slotForRound = layer.At(slot++);
                                slotForRound.layer.Emit(slotForRound);
                            }
                        }
                        else if (p.container.DrawPayload(frame, frameMap, foreground: true))
                        {
                            var slotForMissile = layer.At(slot++);
                            slotForMissile.layer.Emit(slotForMissile);
                        }
                    }
                    if (!IsHardDocker(p) && p.props.exhaustTrail && p.motorThrusting)
                    {
                        EnsureImpactMaterials();
                        float ramp = MotorProgress(p, Find.TickManager.TicksGame);
                        float size = p.props.exhaustSize * Mathf.Lerp(0.4f, 1f, ramp);
                        EmitEngineFlame(ExhaustPose(p), size, frame, frameMap,
                            altitude, layer, ref slot);
                    }
                    if (!IsHardDocker(p) && p.props.exhaustTrail && p.rcsTurnSign != 0f)
                    {
                        EnsureImpactMaterials();
                        // 向左折转时朝右喷气；喷口位于弹体前半段的外侧。
                        SpacePose nozzle = SpaceTransform.RigidPointPose(p.container.pose,
                            new Vector2(0.22f, p.props.exhaustOffset.y - p.rcsTurnSign * 0.075f),
                            p.rcsTurnSign * Mathf.PI * 0.5f);
                        EmitEngineFlame(nozzle, p.props.exhaustSize * 0.38f,
                            frame, frameMap, altitude, layer, ref slot);
                    }
                }
            }
            EmitCombatVisuals(frame, frameMap, layer, ref slot);
            return slot;
        }

        private static void EmitEngineFlame(SpacePose nozzle, float size, SpaceObject frame,
            Map frameMap, float altitude, ShellLayer layer, ref int slot)
        {
            float length = size * 2.2f;
            Vector3 flame = SpaceTransform.FocusedDrawPosition(frame, frameMap, nozzle, new Vector2(-length * 0.5f, 0f),
                altitude + Altitudes.AltInc);
            Quaternion rotation = SpaceTransform.FocusedMeshRotation(frame, nozzle);
            EmitStretchQuad(exhaustFlashMaterials[0], flame, rotation, length, size * 0.85f, layer, ref slot);
            // 白芯也从喷口起始，不能与外焰共用中心而漂在焰尾。
            flame = SpaceTransform.FocusedDrawPosition(frame, frameMap, nozzle, new Vector2(-size * 0.625f, 0f),
                altitude + Altitudes.AltInc * 2f);
            EmitStretchQuad(impactFlashMaterials[0], flame, rotation, size * 1.25f, size * 0.42f, layer, ref slot);
        }

        private static void EmitStretchQuad(Material material, Vector3 pos, Quaternion rot,
            float length, float width, ShellLayer layer, ref int slot)
        {
            Matrix4x4 matrix = Matrix4x4.TRS(pos, rot, new Vector3(length, 1f, width));
            MapOverlayRenderer.CollectSingleQuad(MeshPool.plane10, matrix, material);
            ShellLayer.Slot s = layer.At(slot++);
            s.layer.Emit(s);
        }

        /// <summary>
        /// 命中特效材质（种类 × 透明度档）。贴图与 shader 均按原版 mote def 同款
        /// 配置（发光贴图配 MoteGlow 加法混合——黑底在加法下不可见，配 Transparent 会
        /// 画出黑框；带真实 alpha 的贴图配 MoteBase 默认的 Mote shader）。材质经
        /// MaterialPool.MatFrom（原版材质构造函数）克隆自持以设 renderQueue 3202
        ///（与其余战斗前台效果共用队列）。
        /// </summary>
        private static void EnsureImpactMaterials()
        {
            if (impactFlashMaterials != null) return;
            impactFlashMaterials = BuildImpactTiers("Things/Mote/BrightFlash",
                ShaderDatabase.MoteGlow, new Color(1f, 0.62f, 0.3f));
            impactSmokeMaterials = BuildImpactTiers("Things/Mote/Smoke",
                ShaderDatabase.Mote, new Color(0.35f, 0.35f, 0.38f));
            impactEnergyMaterials = BuildImpactTiers("Things/Mote/BrightFlash",
                ShaderDatabase.MoteGlow, new Color(1f, 0.23f, 0.18f));
            exhaustFlashMaterials = BuildImpactTiers("Things/Mote/BrightFlash",
                ShaderDatabase.MoteGlow, new Color(1f, 0.35f, 0.08f), 3);
            exhaustSmokeMaterials = BuildImpactTiers("Things/Mote/Smoke",
                ShaderDatabase.Mote, new Color(0.47f, 0.46f, 0.45f), 3);
        }

        private static Material[] BuildImpactTiers(string texturePath, Shader shader, Color color, int count = 12)
        {
            var tiers = new Material[count];
            for (int i = 0; i < tiers.Length; i++)
            {
                float alpha = 0.85f * (1f - (float)i / tiers.Length);
                tiers[i] = new Material(MaterialPool.MatFrom(texturePath, shader,
                    new Color(color.r, color.g, color.b, alpha)))
                {
                    name = $"DeltaV_Impact_{texturePath.Substring(texturePath.Length - 10)}_{i}",
                    renderQueue = 3202,
                };
            }
            return tiers;
        }

        private static Material ShieldLineMaterial(SpaceShieldMode mode)
        {
            // Keep separate immutable materials: queued draws retain their references.
            ref Material material = ref (mode == SpaceShieldMode.Electromagnetic
                ? ref electromagneticShieldLineMaterial : ref kineticShieldLineMaterial);
            return material ??= new Material(MaterialPool.MatFrom(
                "Things/Building/SpaceWeapons/ShieldField", ShaderDatabase.Transparent))
            {
                name = $"DeltaV_ShieldLine_{mode}",
                color = mode == SpaceShieldMode.Electromagnetic
                    ? new Color(1f, 0.25f, 0.85f, 0.85f)
                    : new Color(1f, 0.55f, 1f, 0.72f),
                renderQueue = 3201,
            };
        }

        /// <summary>换档清理静态渲染缓存（UniverseManager.ResetRuntimeServices）。</summary>
        public static void ClearRuntimeCaches()
        {
            if (kineticShieldLineMaterial != null)
            {
                Object.Destroy(kineticShieldLineMaterial);
                kineticShieldLineMaterial = null;
            }
            if (electromagneticShieldLineMaterial != null)
            {
                Object.Destroy(electromagneticShieldLineMaterial);
                electromagneticShieldLineMaterial = null;
            }
            DestroyCombatMaterials();
            MotionParticleRenderer.ClearRuntimeCaches();
            DestroyImpactTiers(ref impactFlashMaterials);
            DestroyImpactTiers(ref impactSmokeMaterials);
            DestroyImpactTiers(ref impactEnergyMaterials);
            DestroyImpactTiers(ref exhaustFlashMaterials);
            DestroyImpactTiers(ref exhaustSmokeMaterials);
        }

        /// <summary>销毁一组特效克隆材质（贴图来自 MaterialPool 共享缓存，不销毁）。</summary>
        private static void DestroyImpactTiers(ref Material[] tiers)
        {
            if (tiers == null) return;
            foreach (Material material in tiers)
            {
                if (material != null) Object.Destroy(material);
            }
            tiers = null;
        }
    }
}
