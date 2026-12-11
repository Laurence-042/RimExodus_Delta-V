using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace DeltaV
{
    internal enum PawnSpaceflightEligibility : byte
    {
        Eligible,
        MissingPawn,
        CannotAct,
        NoApparelTracker,
        NoTorsoVacuumApparel
    }

    public sealed class DefModExtension_PawnSpaceflight : DefModExtension
    {
        public float thrust = 800f;
        public bool canDrill;
    }

    public sealed class PawnSpaceflightSource : IExposable
    {
        public int thingId;
        public float thrust;
        public bool required;

        public void ExposeData()
        {
            Scribe_Values.Look(ref thingId, "thingId");
            Scribe_Values.Look(ref thrust, "thrust");
            Scribe_Values.Look(ref required, "required");
        }
    }

    /// <summary>一次有图飞行表示的能力快照；新增装备不会进入该列表。</summary>
    public sealed class PawnSpaceflightSnapshot : IExposable
    {
        internal const float BaseFlightThrust = 800f;
        public List<PawnSpaceflightSource> sources = new List<PawnSpaceflightSource>();
        public int grappleCooldownUntilTick;
        [Unsaved] private PawnWeaponMount grappleMount;

        internal static PawnSpaceflightEligibility Eligibility(Pawn pawn)
        {
            if (pawn == null || pawn.Destroyed || pawn.Dead) return PawnSpaceflightEligibility.MissingPawn;
            if (!CanAct(pawn)) return PawnSpaceflightEligibility.CannotAct;
            if (HasMobility(pawn)) return PawnSpaceflightEligibility.Eligible;
            return pawn.apparel == null ? PawnSpaceflightEligibility.NoApparelTracker
                : PawnSpaceflightEligibility.NoTorsoVacuumApparel;
        }

        internal static bool HasMobility(Pawn pawn) => pawn?.def?.GetModExtension<DefModExtension_PawnSpaceflight>()?.thrust > 0f
            || pawn?.apparel?.WornApparel
            .Any(IsMobilityApparel) == true;

        private static bool IsMobilityApparel(Apparel apparel) => apparel?.def?.apparel?.bodyPartGroups
            ?.Contains(BodyPartGroupDefOf.Torso) == true
            && VacuumUtility.IsProtectiveApparel(apparel.def);

        internal static bool TryCreate(Pawn pawn, out PawnSpaceflightSnapshot snapshot,
            out PawnSpaceflightEligibility eligibility)
        {
            snapshot = null;
            eligibility = Eligibility(pawn);
            if (eligibility != PawnSpaceflightEligibility.Eligible) return false;
            snapshot = FromEquipment(pawn);
            return true;
        }

        internal static PawnSpaceflightSnapshot FromEquipment(Pawn pawn)
        {
            var result = new PawnSpaceflightSnapshot();
            var body = pawn.def?.GetModExtension<DefModExtension_PawnSpaceflight>();
            if (body?.thrust > 0f)
                result.sources.Add(new PawnSpaceflightSource { thingId = pawn.thingIDNumber,
                    thrust = body.thrust, required = true });
            if (pawn.apparel == null) return result;
            foreach (Apparel apparel in pawn.apparel.WornApparel)
            {
                if (IsMobilityApparel(apparel))
                    result.sources.Add(new PawnSpaceflightSource
                    {
                        thingId = apparel.thingIDNumber,
                        thrust = BaseFlightThrust,
                        required = true
                    });
                DefModExtension_PawnSpaceflight extension = apparel.def.GetModExtension<DefModExtension_PawnSpaceflight>();
                if (extension == null || extension.thrust <= 0f) continue;
                result.sources.Add(new PawnSpaceflightSource
                {
                    thingId = apparel.thingIDNumber,
                    thrust = extension.thrust,
                    required = false
                });
            }
            return result;
        }

        internal static bool CanAct(Pawn pawn)
        {
            if (pawn == null || pawn.Destroyed || pawn.Dead || pawn.Downed
                || pawn.health?.capacities == null || PawnCapacityDefOf.Moving == null
                || DefDatabase<PawnCapacityDef>.AllDefsListForReading.Count == 0) return false;
            return pawn.health.capacities.CapableOf(PawnCapacityDefOf.Moving);
        }

        internal bool CanMove(Pawn pawn) => CanAct(pawn)
            && sources.Any(source => source.required && SourcePresent(pawn, source.thingId));

        private static Thing ResolveSource(Pawn pawn, int thingId) =>
            pawn?.thingIDNumber == thingId && pawn.def?.GetModExtension<DefModExtension_PawnSpaceflight>()?.thrust > 0f
                ? pawn : pawn?.apparel?.WornApparel.FirstOrDefault(item => item.thingIDNumber == thingId && !item.Destroyed);

        internal bool SourcePresent(Pawn pawn, int thingId) => ResolveSource(pawn, thingId) != null;

        internal static bool ThrustAvailable(Pawn pawn, Thing source) => CanAct(pawn)
            && source?.Destroyed == false && ResolveSource(pawn, source.thingIDNumber) == source;

        internal IEnumerable<ShipPhysics.Thruster> CreateThrusters(Pawn pawn)
        {
            PawnSpaceflightSource baseSource = sources
                .Where(source => source.required && SourcePresent(pawn, source.thingId))
                .OrderBy(source => source.thingId)
                .FirstOrDefault();
            if (baseSource != null)
                foreach (ShipPhysics.Thruster thruster in CreateThrusters(pawn, baseSource))
                    yield return thruster;
            foreach (PawnSpaceflightSource source in sources.Where(source => !source.required))
                foreach (ShipPhysics.Thruster thruster in CreateThrusters(pawn, source))
                    yield return thruster;
        }

        private static IEnumerable<ShipPhysics.Thruster> CreateThrusters(Pawn pawn,
            PawnSpaceflightSource source)
        {
            Thing origin = ResolveSource(pawn, source.thingId);
            if (origin == null) yield break;
            float diagonalThrust = source.thrust / Mathf.Sqrt(2f);
            foreach ((Vector2 position, Vector2 direction) in DiagonalThrusters)
            {
                yield return new ShipPhysics.Thruster
                {
                    localPos = position,
                    dir = direction,
                    thrust = diagonalThrust,
                    baseThrust = diagonalThrust,
                    operational = CanAct(pawn),
                    personnel = pawn,
                    personnelSource = origin
                };
            }
        }

        internal CompSpaceWeapon GrappleFor(Pawn pawn)
        {
            VirtualWeaponDef definition = DefDatabase<VirtualWeaponDef>.GetNamed(
                "DeltaV_PawnGrapple", false);
            if (pawn == null || definition == null) return null;
            grappleMount ??= new PawnWeaponMount(pawn, uint.MaxValue, definition,
                grappleCooldownUntilTick);
            return grappleMount.Weapon;
        }

        internal void CaptureWeaponRuntime()
        {
            if (grappleMount != null) grappleCooldownUntilTick = grappleMount.Weapon.cooldownUntilTick;
        }

        private static readonly (Vector2 position, Vector2 direction)[] DiagonalThrusters =
        {
            (new Vector2(-.3f, -.3f), new Vector2(1f, 1f).normalized),
            (new Vector2(-.3f, .3f), new Vector2(1f, -1f).normalized),
            (new Vector2(.3f, -.3f), new Vector2(-1f, 1f).normalized),
            (new Vector2(.3f, .3f), new Vector2(-1f, -1f).normalized)
        };

        public void ExposeData()
        {
            Scribe_Collections.Look(ref sources, "sources", LookMode.Deep);
            Scribe_Values.Look(ref grappleCooldownUntilTick, "grappleCooldownUntilTick");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                sources ??= new List<PawnSpaceflightSource>();
                grappleMount = null;
            }
        }
    }

    /// <summary>由 Pawn 的身份组件持有，跨越出舱和返舰的船体。</summary>
    public sealed class PawnSpaceflightShip : ShipBase, IHardDockingExecutor
    {
        internal const float BoardingArrivalVelocityTolerance =
            HardDockingService.LightArrivalVelocityTolerance;
        internal const float BoardingApproachSpeed = HardDockingService.LightApproachSpeed;

        internal readonly CompPawnFleetCommand holder;
        internal Pawn pawn => holder?.Pawn;
        internal MapSpaceObject ActiveFrame => IsValid && pawn.Spawned && pawn.Map?.Disposed == false
            && Current.Game?.GetComponent<UniverseManager>()?.FrameOf(pawn.Map) is MapSpaceObject frame
            && frame.PersonnelPawn == pawn ? frame : null;
        internal PawnSpaceflightSnapshot snapshot => ActiveFrame?.PersonnelSnapshot;
        private Vector2 weaponAimDirection = Vector2.right;
        private int automaticAimFacingTick = int.MinValue;

        internal PawnSpaceflightShip(CompPawnFleetCommand holder) { this.holder = holder; }

        internal override IShipControlPanel CreateControlPanel() => new PersonnelShipControlPanel(this);
        public override bool IsValid => pawn != null && holder?.parent == pawn
            && !pawn.Destroyed && !pawn.Dead;
        public override bool HasActiveRepresentation => ActiveFrame != null;
        public override Map Map => pawn?.MapHeld;
        public override DriveSubject Identity => new DriveSubject(0, pawn?.thingIDNumber ?? 0,
            DriveSubjectKind.Personnel);
        public override Thing Anchor => pawn;
        public override float FrameAngle => pawn == null ? 0f : ShipOrientation.AngleFromRot4(pawn.Rotation);
        public override Vector2 HullCenter => !HasActiveRepresentation ? Vector2.zero
            : new Vector2(pawn.Position.x + 0.5f, pawn.Position.z + 0.5f);
        public override IEnumerable<IntVec3> HullCells => HasActiveRepresentation
            ? new[] { pawn.Position } : System.Array.Empty<IntVec3>();
        public override Faction Faction => pawn?.Faction;
        public override string Label => pawn?.LabelCap ?? string.Empty;
        public override ShipDerivedState State => HasActiveRepresentation
            ? ShipDerivedState.FreeFlight : ShipDerivedState.Docked;
        public override bool CanDriveIn(SpaceObject container) => container != null && ActiveFrame == container;
        public override bool Contains(Thing thing) => IsValid && (thing == pawn
            || thing?.ParentHolder == pawn.inventory || thing?.ParentHolder == pawn.carryTracker);
        public override IEnumerable<ShipPhysics.Thruster> BuildThrusters()
        {
            if (!HasActiveRepresentation) yield break;
            foreach (ShipPhysics.Thruster thruster in StructuralState?.VirtualThrusters
                ?? System.Array.Empty<ShipPhysics.Thruster>())
                yield return thruster.NominalSnapshot();
        }
        internal override IEnumerable<ShipPhysics.Thruster> CreateVirtualThrusters() =>
            HasActiveRepresentation ? snapshot?.CreateThrusters(pawn)
                ?? System.Array.Empty<ShipPhysics.Thruster>() : System.Array.Empty<ShipPhysics.Thruster>();
        protected override IEnumerable<CompSpaceWeapon> CollectWeapons()
        {
            if (!HasActiveRepresentation) return System.Array.Empty<CompSpaceWeapon>();
            CompSpaceWeapon grapple = snapshot?.GrappleFor(pawn);
            return grapple == null ? System.Array.Empty<CompSpaceWeapon>() : new[] { grapple };
        }
        public override IEnumerable<SpaceCollisionCell> CollisionCells
        {
            get
            {
                if (HasActiveRepresentation)
                    yield return new SpaceCollisionCell(pawn.Position, SpaceCellKind.Building, pawn);
            }
        }
        public override SpaceObjectTag RolesIn(SpaceObject container) => SpaceObjectTag.Ship | SpaceObjectTag.Personnel;
        internal override bool HasCombatWeapon =>
            PawnSpaceWeaponBridge.SupportsCapturedProjectile(PawnSpaceWeaponBridge.PersonalVerb(pawn));
        private const SpaceObjectTag PersonalTargets =
            SpaceObjectTag.Personnel | SpaceObjectTag.Projectile | SpaceObjectTag.Shuttle;
        internal override bool CanAutoAttack(ShipBase target) => (PersonalTargets & target.AutoTargetRole) != 0;

        /// <summary>
        /// 人员执行器：声明可登舰的机械体优先对敌对基架舰登舰，否则回到个人火控
        /// （人员、弹体与穿梭机）。普通人员没有登舰能力，只走个人火控。
        /// </summary>
        internal override bool TryEngage(UniverseManager universe, ShipController controller,
            SpaceObject own, bool pursue, in EngageRequest request)
        {
            if (!pursue || !IsValid || universe == null || controller == null || own == null) return false;
            EngageRequest search = request;
            if (request.assigned.HasLock)
            {
                if (request.assigned.Ship.kind != DriveSubjectKind.Foundation)
                    return base.TryEngage(universe, controller, own, pursue, request);
                // 指派的是基架舰：能登舰就登舰，否则改按最近合法目标重选。
                if (request.allowBoarding && holder.CanBoard
                    && universe.Boarders.Decide(controller, this, own, request.assigned.Ship))
                    return true;
                search = new EngageRequest(allowBoarding: request.allowBoarding,
                    allowManeuver: request.allowManeuver, playerInitiated: request.playerInitiated,
                    preferredRange: request.preferredRange, fleetAttack: request.fleetAttack);
            }
            ShipBase nearestShip = null, nearestFire = null;
            float shipDistance = float.PositiveInfinity, fireDistance = float.PositiveInfinity;
            void ConsiderShip(ShipBase candidate)
            {
                if (candidate?.IsValid != true || candidate.Identity == Identity) return;
                SpaceObject frame = universe.FrameForShip(candidate);
                if (frame == null) return;
                float distance = OrbitSphere.ArcCells(own.pose.position, frame.pose.position);
                if (distance > shipDistance || distance == shipDistance && !Precedes(candidate, nearestShip)) return;
                shipDistance = distance; nearestShip = candidate;
            }
            void ConsiderFire(ShipBase candidate)
            {
                if (candidate?.IsValid != true || candidate.Identity == Identity) return;
                SpaceObject frame = universe.FrameForShip(candidate);
                if (frame == null) return;
                float distance = OrbitSphere.ArcCells(own.pose.position, frame.pose.position);
                if (distance > fireDistance || distance == fireDistance && !Precedes(candidate, nearestFire)) return;
                fireDistance = distance; nearestFire = candidate;
            }
            if (request.allowBoarding && holder.CanBoard)
                foreach (ShipBase candidate in universe.Boarders.PossibleTargets(holder, own))
                    ConsiderShip(candidate);
            foreach (SpaceObject container in universe.objects)
                foreach (ShipBase candidate in ShipFireControl.Candidates(this, own, container))
                    if (CanAutoAttack(candidate) && controller.FireControl.CanSelectTarget(this, own, candidate))
                        ConsiderFire(candidate);
            if (nearestShip != null && shipDistance <= fireDistance
                && request.allowBoarding && holder.CanBoard && nearestShip is FoundationShip
                && universe.Boarders.Decide(controller, this, own, nearestShip.Identity))
                return true;
            if (nearestFire != null)
                return base.TryEngage(universe, controller, own, pursue,
                    new EngageRequest(CombatTarget.ForShip(nearestFire.Identity), request.allowBoarding,
                        request.allowManeuver, request.playerInitiated, request.preferredRange,
                        request.fleetAttack));
            return base.TryEngage(universe, controller, own, pursue, search);
        }

        private static bool Precedes(ShipBase candidate, ShipBase current) => current == null
            || candidate.Identity.kind < current.Identity.kind
            || candidate.Identity.kind == current.Identity.kind && candidate.Identity.key < current.Identity.key;

        internal bool TryInterceptMissile(UniverseManager universe, SpaceObject own)
        {
            var verb = PawnSpaceWeaponBridge.PersonalVerb(pawn);
            if (!PawnSpaceWeaponBridge.SupportsCapturedProjectile(verb)
                || pawn.stances?.curStance is Stance_Busy || universe.MapStates.IsFrozen(Map)) return false;
            var speed = AutoSpaceWeaponTurretBridge.SpeedCellsPerSecond(verb.verbProps.defaultProjectile);
            if (!(speed > 0f)) return false;
            var muzzle = SpaceTransform.MapPointDirection(own, Map, HullCenter);
            float best = float.PositiveInfinity;
            OrbitSphere.Direction aim = default;
            foreach (var candidate in universe.objects)
            {
                if (candidate == own || candidate.InterceptionTargetTag != SpaceObjectTag.Projectile
                    || !candidate.InterceptionEligible || !candidate.HostileTo(Faction)
                    || !SpaceWeaponBallistics.TrySolveIntercept(muzzle, own.pose, candidate.pose, speed.Value, out var lead)) continue;
                float distance = OrbitSphere.ArcCells(muzzle, lead);
                if (distance > verb.EffectiveRange || distance >= best) continue;
                best = distance;
                aim = lead;
            }
            if (float.IsPositiveInfinity(best)) return false;
            Vector2 point = SpaceTransform.UniverseToMapPoint(own, Map, aim);
            AimAutomaticBody(point);
            return PawnSpaceWeaponBridge.TryFire(universe, this, own, point, true);
        }
        public override ShipTransferSpec Transfer => new ShipTransferSpec(null, null, 0, false, pawn);
        public override bool MoveColocatedItems => false;
        internal override void RequestFleetLaunch(UniverseManager universe, FleetEventEnvelope cause)
        {
            if (HasActiveRepresentation || pawn?.CurJob?.def == DeltaVDefOf.DeltaV_FleetPersonnelExit
                || pawn?.jobs?.jobQueue.Any(q => q.job.def == DeltaVDefOf.DeltaV_FleetPersonnelExit) == true) return;
            if (pawn?.Spawned != true || pawn.Dead || pawn.Downed || pawn.HarmedByVacuum
                || pawn.carryTracker?.CarriedThing != null || pawn.CurJob?.playerForced == true
                || pawn.jobs.jobQueue.AnyPlayerForced || !PawnSpaceflightSnapshot.HasMobility(pawn))
            {
                FleetLaunchBlocked(universe, cause, "personnel unavailable for launch");
                return;
            }
            if (!PersonnelAccess.TryFindReachableExit(pawn, out PersonnelExitSite exit))
            {
                FleetLaunchBlocked(universe, cause, "no reachable personnel exit");
                return;
            }
            Job job = JobMaker.MakeJob(DeltaVDefOf.DeltaV_FleetPersonnelExit, exit.cell);
            JobDriver_FleetPersonnelExit.CaptureLaunchRequest(job, pawn, universe, cause);
            if (holder.boarding?.phase == BoardingPhase.Launch || holder.sortieDeadline > 0)
            {
                pawn.jobs.StartJob(job, JobCondition.InterruptForced);
                return;
            }
            if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
                FleetLaunchBlocked(universe, cause, "personnel job refused");
        }

        internal override void CancelFleetLaunch(UniverseManager universe)
        {
            var jobs = pawn?.jobs;
            if (jobs == null || DeltaVDefOf.DeltaV_FleetPersonnelExit == null) return;
            foreach (QueuedJob pending in jobs.jobQueue.Where(q => q.job.def == DeltaVDefOf.DeltaV_FleetPersonnelExit).ToList())
                jobs.jobQueue.Extract(pending.job)?.Cleanup(pawn, false);
            if (pawn.CurJob?.def == DeltaVDefOf.DeltaV_FleetPersonnelExit)
                jobs.EndCurrentJob(JobCondition.InterruptForced);
        }
        public override bool IsPersonnel => true;
        internal override IHardDockingExecutor HardDockingExecutor => this;
        public override bool RequiresHeadingAlignment => false;
        public override bool RequiresAngularVelocityMatch => false;
        public override bool MatchDockingPointVelocity => true;
        public override bool AllowsAngularMotion => false;
        public override bool UsesCameraInput => true;
        public override bool CanDisableCollisionAvoidance => false;
        public override int FlightMapMargin => 0;
        public override bool HasGunnerStations => false;
        public override ShipFireControlMode DefaultFireControlMode => ShipFireControlMode.Manual;
        public override ShipAimHandler CreateAimHandler(UniverseManager universe) =>
            new ArcadeShipAimHandler(universe, this);
        internal Vector2 WeaponAimDirection => weaponAimDirection;
        internal bool AutomaticAimControlsFacing => Find.TickManager != null
            && automaticAimFacingTick == Find.TickManager.TicksGame;
        internal override void NotifyManualAim(Vector2 mapPoint) => AimPersonalWeapon(mapPoint);
        internal void AimPersonalWeapon(Vector2 mapPoint)
        {
            Vector2 direction = mapPoint - HullCenter;
            if (direction.sqrMagnitude < .0001f)
                direction = SpaceTransform.Rotate(Vector2.right, FrameAngle);
            if (direction.sqrMagnitude < .0001f) direction = Vector2.right;
            weaponAimDirection = direction.normalized;
        }
        internal void AimAutomaticBody(Vector2 mapPoint)
        {
            Vector2 direction = mapPoint - HullCenter;
            Rot4 facing = ArcadeShipAimHandler.SelectMapFacing(pawn.Rotation, direction);
            ArcadeShipAimHandler.ApplyFacing(pawn, facing);
            automaticAimFacingTick = Find.TickManager?.TicksGame ?? int.MinValue;
        }
        internal override void HandleVolley(UniverseManager universe, SpaceObject container,
            ShipVolleyIntent intent)
        {
            Vector2 aimPoint;
            if (intent.localPoint.HasValue)
                aimPoint = intent.localPoint.Value;
            else if (intent.target.TryResolve(universe, out ResolvedCombatTarget resolved))
                aimPoint = SpaceTransform.UniverseToMapPoint(
                    container, Map, resolved.Pose.position);
            else
                return;
            AimAutomaticBody(aimPoint);
            AimPersonalWeapon(aimPoint);
            if (!intent.main && !intent.fireAll) return;
            PawnSpaceWeaponBridge.TryFire(universe, this, container, aimPoint, intent.automatic);
        }
        internal void NotifySpaceflightEntered()
        {
            if (pawn?.Spawned == true && pawn.drafter != null && !pawn.Drafted
                && (!holder.CanBoard || pawn.Faction == Faction.OfPlayer))
                pawn.drafter.Drafted = true;
        }

        public override void NotifyManualControlEntered()
        {
            if (holder.boarding != null) Current.Game?.GetComponent<UniverseManager>()?.Boarders.Cancel(holder);
            NotifySpaceflightEntered();
        }
        public override void NotifyLanded()
        {
            if (!HasActiveRepresentation)
                Current.Game?.GetComponent<UniverseManager>()?.Controls.DeactivateRepresentation(Identity, Map);
        }

        ShipBase IHardDockingExecutor.Vessel => this;
        Thing IHardDockingExecutor.Body => pawn;
        ThingDef IHardDockingExecutor.CollisionDef =>
            DefDatabase<ThingDef>.GetNamed("DeltaV_PawnSpaceflightProxy", false);
        HardDockingCompletion IHardDockingExecutor.Completion => HardDockingCompletion.Arrival;
        bool IHardDockingExecutor.RequiresAvoidanceDisabled => false;
        bool IHardDockingExecutor.UsesProjectileRole => false;
        float IHardDockingExecutor.ArrivalVelocityTolerance => BoardingArrivalVelocityTolerance;
        float IHardDockingExecutor.ArrivalApproachSpeed => BoardingApproachSpeed;
        CompSpaceWeapon IHardDockingExecutor.CaptureTether => snapshot?.GrappleFor(pawn);
        float IHardDockingExecutor.NoseHalfWidth => 0f;
        float IHardDockingExecutor.NoseForwardOffset => 0f;
        string IHardDockingExecutor.StartLabelKey => "DeltaV_PersonnelLanding";
        string IHardDockingExecutor.StartTipKey => "DeltaV_PersonnelLandingDesc";
        string IHardDockingExecutor.CancelLabelKey => "DeltaV_PersonnelLandingCancel";
        string IHardDockingExecutor.CancelTipKey => "DeltaV_PersonnelLandingCancelDesc";
        string IHardDockingExecutor.BlockReasonKey(UniverseManager universe, SpaceObject source,
            bool playerInitiated) => snapshot?.CanMove(pawn) == true
                ? null : "DeltaV_PersonnelLandingFailed";
        bool IHardDockingExecutor.ValidFor(SpaceObject source) => IsValid && CanDriveIn(source)
            && snapshot?.CanMove(pawn) == true;
        bool IHardDockingExecutor.TryResolveTarget(SpaceObject target, Vector2 targetMapPoint,
            out HardDockingDestination destination)
        {
            IntVec3 targetCell = new IntVec3(Mathf.FloorToInt(targetMapPoint.x), 0,
                Mathf.FloorToInt(targetMapPoint.y));
            bool found = PersonnelAccess.TryResolveLanding(target?.map, targetCell, out var site);
            destination = new HardDockingDestination(targetCell, found ? site : (object)null);
            return found;
        }
        bool IHardDockingExecutor.TargetStillValid(SpaceObject target,
            HardDockingDestination destination)
            => holder.boarding?.phase == BoardingPhase.Approach
                ? MechBoardingController.ValidLanding(holder, target?.map, destination.cell)
                : destination.state is PersonnelLandingSite site
                ? site.map == target?.map && PersonnelAccess.StillValid(site)
                : PersonnelAccess.TryResolveLanding(target?.map, destination.cell, out _);
        void IHardDockingExecutor.NotifyHardDockingActive(bool active) { }
        void IHardDockingExecutor.CompleteHardDocking(UniverseManager universe,
            HardDockingContact contact)
        {
            universe.Personnel.CompleteHardDocking(contact);
        }
    }
}
