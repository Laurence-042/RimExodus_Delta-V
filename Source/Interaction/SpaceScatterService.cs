using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>Content handoff driven by destruction, transfer and despawn events; no scan schedule.</summary>
    public sealed class SpaceScatterService
    {
        private readonly UniverseManager universe;
        private readonly HashSet<SpaceObject> candidates = new HashSet<SpaceObject>();
        internal IEnumerable<SpaceObject> Candidates => candidates;
        internal bool HasCandidates => candidates.Count > 0;
        internal IEnumerable<Pawn> PlayerPawns => PlayerPawnObjects().Select(o => (Pawn)o.Payload.Entity);

        private IEnumerable<SpaceObject> PlayerPawnObjects() =>
            candidates.Where(o => o.Payload.Entity is Pawn { Dead: false, Destroyed: false } pawn
                && pawn.Faction == Faction.OfPlayer);

        internal void ShowPlayerPawns(Map map)
        {
            var options = PlayerPawnObjects().OrderBy(o => o.label)
                .Select(o => new FloatMenuOption(o.label, () => TargetCameraFocus.QueueStart(universe, map, o))).ToList();
            if (options.Count > 0) Find.WindowStack.Add(new FloatMenu(options));
        }
        private readonly Dictionary<Map, HashSet<IntVec3>> damaged = new Dictionary<Map, HashSet<IntVec3>>();
        private sealed class PullRequest
        {
            internal SpaceObject target, receiver;
            internal CompSpaceWeapon weapon;
            internal Thing launcher => weapon.parent;
            internal Map destination;
            internal int targetVersion, receiverVersion, tick, paidTick = -1;
            internal IntVec3 cell;
            internal Vector2 local;
            internal bool started;
            internal float angle;
        }
        private readonly List<PullRequest> pulls = new List<PullRequest>();
        internal const float PullFraction = 0.025f;
        private readonly HashSet<PullRequest> collecting = new HashSet<PullRequest>();
        private readonly HashSet<SpaceObject> retiring = new HashSet<SpaceObject>();
        public SpaceScatterService(UniverseManager universe)
        {
            this.universe = universe;
            foreach (SpaceObject obj in universe.objects) Register(obj);
        }
        internal void Register(SpaceObject obj) { if (obj.IsScattered && obj.Payload?.Recoverable == true) candidates.Add(obj); }
        internal void Remove(SpaceObject obj)
        {
            candidates.Remove(obj);
            retiring.Remove(obj);
            pulls.RemoveAll(p => p.target == obj || p.receiver == obj);
        }

        internal void Forget(Map map)
        {
            damaged.Remove(map);
            collecting.RemoveWhere(p => p.destination == map);
            pulls.RemoveAll(p => p.destination == map);
        }

        internal void RetireLost(SpaceObject owner, bool departing = false)
        {
            if (owner?.IsScattered != true || !retiring.Add(owner)) return;
            int version = owner.RepresentationVersion;
            universe.QueueFrameAction(() =>
            {
                if (!retiring.Remove(owner) || universe.ObjectById(owner.objectId) != owner
                    || owner.RepresentationVersion != version) return;
                float distance = universe.MapStates.MinPlayerDistance(owner);
                float limit = Mathf.Max(DeltaVMod.CurrentSettings.poiDeleteRadius,
                    DeltaVMod.CurrentSettings.poiActiveRadius + 1f);
                if (departing || !float.IsPositiveInfinity(distance) && distance > limit)
                    universe.UnregisterObject(owner);
            });
        }

        internal static bool IsCargo(Thing thing) => thing is Pawn || thing.def.category == ThingCategory.Item;
        internal static bool Supported(Map map, IntVec3 cell) => SubstructureOwnership.SupportsAt(map, cell);

        internal static void ClearPawnTransferJob(Thing thing)
        {
            if (thing is not Pawn pawn) return;
            if (pawn.mindState != null) pawn.mindState.knownExploder = null;
            pawn.jobs?.StopAll();
        }

        internal IEnumerable<Thing> LooseCargo(Map map) =>
            universe.ShipStructure.For(map)?.LooseCargo ?? (IReadOnlyCollection<Thing>)Array.Empty<Thing>();

        internal int LooseCargoCount(Map map) => universe.ShipStructure.For(map)?.LooseCargo.Count ?? 0;

        internal void NotifyCargoRegistered(Map map, Thing thing, IntVec3 cell) => universe.ShipStructure.NotifyItem(map, thing, added: true);
        internal void NotifyCargoDeregistered(Map map, Thing thing, IntVec3 cell) => universe.ShipStructure.NotifyItem(map, thing, added: false);
        internal void NotifySupportChanged(Map map, IntVec3 cell) => universe.ShipStructure.NotifySupport(map, cell);

        internal void NotifyDestroyedCell(Map map, IntVec3 cell)
        {
            if (universe.FrameOf(map) == null || universe.IsResettingScene) return;
            if (!damaged.TryGetValue(map, out HashSet<IntVec3> cells))
            {
                cells = new HashSet<IntVec3>();
                damaged.Add(map, cells);
                universe.QueueFrameAction(() =>
                {
                    if (!damaged.TryGetValue(map, out HashSet<IntVec3> current)) return;
                    damaged.Remove(map);
                    if (map.Disposed || universe.FrameOf(map) == null) return;
                    foreach (IntVec3 lost in current)
                    {
                        SubstructureDamageUtility.CleanInvalidFilth(map, lost);
                        if (!Supported(map, lost))
                            foreach (Thing thing in lost.GetThingList(map).Where(IsCargo).ToList())
                            {
                                if (!TryScatter(thing) && thing.Spawned && thing.Map == map)
                                    ClearPawnTransferJob(thing);
                            }
                    }
                });
            }
            cells.Add(cell);
        }

        internal bool ScatterLoose(Map map)
        {
            foreach (Thing thing in LooseCargo(map).ToList())
                if (!TryScatter(thing)) return false;
            return LooseCargoCount(map) == 0;
        }

        internal static SpaceScatterService ForCargoMap(Map map)
        {
            if (map == null || map.Disposed) return null;
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            return universe != null && !universe.IsResettingScene
                && universe.SpaceObjectOnMap(map) is SpaceObject owner && !owner.IsScattered
                ? universe.Scatter
                : null;
        }

        internal void PlaceCargoOverflow(Thing item, Map map, IntVec3 cell, bool fromDestruction = false)
        {
            if (fromDestruction && universe.FrameOf(map) is SpaceObject owner)
            {
                Vector2 direction = SpaceTransform.Rotate(Vector2.up, Rand.Range(0f, Mathf.PI * 2f));
                SpacePose pose = EjectionPose(owner, map, cell, direction * 1.5f, direction * Rand.Range(0f, 4f));
                if (universe.CapturePayload(item, pose, item.Faction, holder: item.holdingOwner,
                    publishAtFrame: true) != null) return;
            }
            // GenSpawn displaces existing items at capacity. Keep this stack on the source
            // map until the frame handoff so the stack always has an owner.
            item.holdingOwner?.Remove(item);
            SpawnItemAt(item, map, cell);
            QueueCargoScatter(item, map, cell);
        }

        internal void QueueDestroyedStorageItem(Thing item, Map source)
        {
            SpaceObject owner = universe.SpaceObjectOnMap(source);
            IntVec3 origin = item.Position;
            Vector2 launchVelocity = SpaceTransform.Rotate(Vector2.up, Rand.Range(0f, Mathf.PI * 2f))
                * Rand.Range(0f, 4f);
            SpacePose pose = EjectionPose(owner, source, origin, default, launchVelocity);

            // Building.DeSpawn redistributes surplus stacks when the storage capacity disappears.
            if (universe.CapturePayload(item, pose, item.Faction, source, origin, publishAtFrame: true) == null)
                throw new InvalidOperationException("Could not capture the surviving storage item.");
        }

        internal bool TryEjectCombatLeavings(ThingOwner holder, Thing item, Map map, IntVec3 cell)
        {
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            if (owner == null || map.Disposed || !cell.InBounds(map)) return false;
            int seed = item.thingIDNumber;
            Vector2 direction = SpaceTransform.Rotate(Vector2.up, Rand.RangeSeeded(0f, Mathf.PI * 2f, seed));
            float speed = Rand.RangeSeeded(0f, 4f, Gen.HashCombineInt(seed, map.cellIndices.CellToIndex(cell)));
            SpacePose pose = EjectionPose(owner, map, cell, default, direction * speed);
            return universe.CapturePayload(item, pose, item.Faction, holder: holder, publishAtFrame: true) != null;
        }

        internal void QueueMiningEjection(Thing item, SpaceObject source, Vector2 hitPoint, Vector2 outward,
            bool cutReturn = false)
        {
            Map map = source.map;
            Vector2 localPoint = SpaceTransform.MapToShipLocal(map, hitPoint) + outward * 0.5f;
            SpacePose pose = SpaceTransform.RigidPointPose(source.pose, localPoint, 0f);
            int seed = item.thingIDNumber;
            float angle = Rand.RangeSeeded(-40f, 40f, Gen.HashCombineInt(seed, cutReturn ? 1 : 2))
                * Mathf.Deg2Rad;
            Vector2 direction = SpaceTransform.Rotate(outward, angle);
            float speed = cutReturn
                ? Rand.RangeSeeded(0.4f, 1.8f, seed)
                : Rand.RangeSeeded(2f, 4f, Gen.HashCombineInt(seed, 3));
            pose.velocity = SpaceTransform.VelocityAtMovingLocalPoint(source.pose, localPoint, direction * speed, pose.position);
            if (universe.CapturePayload(item, pose, item.Faction, publishAtFrame: true) == null)
                throw new InvalidOperationException("Could not capture the mining output.");
        }

        private void QueueCargoScatter(Thing item, Map map, IntVec3 cell)
        {
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            if (owner == null) return;
            int version = owner.RepresentationVersion;
            universe.QueueFrameAction(() =>
            {
                if (!map.Disposed && item.Spawned && item.Map == map && item.Position == cell
                    && universe.SpaceObjectOnMap(map) == owner && owner.RepresentationVersion == version)
                    TryScatter(item, map, cell, null);
            });
        }

        internal void QueueCrateEjection(Building_SealedSpaceCargoContainer crate)
        {
            Map map = crate.Map;
            IntVec3 cell = crate.Position;
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            int version = owner.RepresentationVersion;
            IReadOnlyList<Thing> goods = crate.Contents;
            universe.QueueFrameAction(() =>
            {
                if (map.Disposed || !crate.Spawned || crate.Map != map || crate.Position != cell || !crate.CanOpen
                    || universe.SpaceObjectOnMap(map) != owner || owner.RepresentationVersion != version) return;
                ThingOwner holder = crate.GetDirectlyHeldThings();
                bool released = false;
                foreach (Thing item in goods)
                    if (item.holdingOwner == holder && TryScatter(item, map, cell, holder))
                        released = true;
                if (released) crate.BroadcastCompSignal(Building_Crate.CrateContentsChanged);
            });
        }

        internal bool TryQueueTransporterEjection(CompTransporter transporter, Thing item, int count,
            IntVec3 dropOffset, bool confirm)
        {
            Thing parent = transporter?.parent;
            Map map = parent?.Map;
            if (parent?.Spawned != true || map.Disposed || item == null || !IsCargo(item)) return false;

            IntVec3 position = parent.Position;
            Rot4 rotation = parent.Rotation;
            IntVec3 origin = position + dropOffset;
            if (origin.InBounds(map)) return false;
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            if (owner == null || owner.IsScattered) return false;

            ThingOwner holder = transporter.innerContainer;
            int stackCount = item.stackCount;
            bool CargoStillHeld() => !item.Destroyed && count > 0 && count <= stackCount
                && item.stackCount == stackCount
                && item.holdingOwner == holder && holder?.Contains(item) == true;

            if (universe.IsResettingScene || !CargoStillHeld()) return true;

            int version = owner.RepresentationVersion;
            bool queued = false;
            void QueueRelease()
            {
                if (queued) return;
                queued = true;
                universe.QueueFrameAction(() =>
                {
                    if (universe.IsResettingScene || !parent.Spawned || parent.Map != map || map.Disposed
                        || parent.Position != position || parent.Rotation != rotation
                        || universe.SpaceObjectOnMap(map) != owner || owner.RepresentationVersion != version
                        || transporter.innerContainer != holder || !CargoStillHeld()) return;

                    // The original stack count also invalidates duplicate partial-stack requests.
                    if (!ReleaseTransporterCargo(item, count, holder,
                        EjectionPose(owner, map, origin, default, default))) return;

                    TransporterDropService.NotifyRemoved(transporter, item);
                });
            }

            if (confirm)
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    "DeltaV_EjectPassengerConfirm".Translate(item.LabelShortCap), QueueRelease, destructive: true));
            else QueueRelease();
            return true;
        }

        internal bool TryQueueTransporterEjection(CompTransporter transporter,
            IReadOnlyList<Pawn> passengers, IntVec3 dropOffset, bool confirm)
        {
            Thing parent = transporter?.parent;
            Map map = parent?.Map;
            if (parent?.Spawned != true || map.Disposed || passengers == null) return false;

            List<Pawn> snapshot = passengers.Where(pawn => pawn != null).Distinct().ToList();
            if (snapshot.Count == 0 || snapshot.Any(pawn => !ShuttleOccupantExitService.CanExitFrom(transporter, pawn)))
                return false;

            IntVec3 position = parent.Position;
            Rot4 rotation = parent.Rotation;
            IntVec3 origin = position + dropOffset;
            if (origin.InBounds(map)) return false;
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            if (owner == null || owner.IsScattered) return false;

            ThingOwner holder = transporter.innerContainer;
            bool PassengersStillHeld() => transporter.innerContainer == holder
                && snapshot.All(pawn => ShuttleOccupantExitService.CanExitFrom(transporter, pawn));
            if (universe.IsResettingScene || !PassengersStillHeld()) return true;

            int version = owner.RepresentationVersion;
            bool queued = false;
            void QueueRelease()
            {
                if (queued) return;
                queued = true;
                universe.QueueFrameAction(() =>
                {
                    if (universe.IsResettingScene || !parent.Spawned || parent.Map != map || map.Disposed
                        || parent.Position != position || parent.Rotation != rotation
                        || universe.SpaceObjectOnMap(map) != owner || owner.RepresentationVersion != version
                        || !PassengersStillHeld()) return;

                    SpacePose pose = EjectionPose(owner, map, origin, default, default);
                    foreach (Pawn pawn in snapshot)
                    {
                        if (!ReleaseTransporterCargo(pawn, 1, holder, pose)) continue;
                        TransporterDropService.NotifyRemoved(transporter, pawn);
                    }
                });
            }

            if (confirm)
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    "DeltaV_EjectOwnPersonnelConfirm".Translate(snapshot.Count), QueueRelease, destructive: true));
            else QueueRelease();
            return true;
        }

        internal bool TryQueueTransporterUnload(CompTransporter transporter,
            IReadOnlyList<Thing> cargo, IntVec3 dropOffset)
        {
            Thing parent = transporter?.parent;
            Map map = parent?.Map;
            ThingOwner holder = transporter?.innerContainer;
            if (parent?.Spawned != true || map?.Disposed != false || holder == null || cargo == null)
                return false;

            List<Thing> snapshot = cargo.Where(thing => thing != null).ToList();
            if (snapshot.Count == 0 || snapshot.Count != holder.Count
                || snapshot.Any(thing => !IsCargo(thing) || thing.holdingOwner != holder || !holder.Contains(thing)))
                return false;

            IntVec3 position = parent.Position;
            Rot4 rotation = parent.Rotation;
            IntVec3 origin = position + dropOffset;
            if (origin.InBounds(map)) return false;
            SpaceObject owner = universe.SpaceObjectOnMap(map);
            if (owner == null || owner.IsScattered) return false;

            List<(Thing thing, int stackCount)> expected = snapshot
                .Select(thing => (thing, thing.stackCount)).ToList();
            bool CargoStillHeld() => transporter.innerContainer == holder && expected.All(entry =>
                !entry.thing.Destroyed && entry.thing.stackCount == entry.stackCount
                && entry.thing.holdingOwner == holder && holder.Contains(entry.thing));
            if (universe.IsResettingScene || !CargoStillHeld()) return true;

            int version = owner.RepresentationVersion;
            bool queued = false;
            void QueueRelease()
            {
                if (queued) return;
                queued = true;
                universe.QueueFrameAction(() =>
                {
                    if (universe.IsResettingScene || !parent.Spawned || parent.Map != map || map.Disposed
                        || parent.Position != position || parent.Rotation != rotation
                        || universe.SpaceObjectOnMap(map) != owner || owner.RepresentationVersion != version
                        || !CargoStillHeld()) return;

                    SpacePose pose = EjectionPose(owner, map, origin, default, default);
                    bool complete = true;
                    foreach ((Thing thing, int stackCount) in expected)
                    {
                        if (!ReleaseTransporterCargo(thing, stackCount, holder, pose))
                        {
                            complete = false;
                            break;
                        }
                        TransporterDropService.NotifyRemoved(transporter, thing);
                    }
                    if (complete && holder.Count == 0)
                        TransporterDropService.CompleteUnload(transporter, map);
                });
            }

            int livingPawns = snapshot.Count(thing => thing is Pawn pawn && !pawn.Dead);
            if (livingPawns > 0)
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    "DeltaV_EjectOwnPersonnelConfirm".Translate(livingPawns), QueueRelease, destructive: true));
            else QueueRelease();
            return true;
        }

        private bool ReleaseTransporterCargo(Thing item, int count, ThingOwner holder, SpacePose pose)
        {
            if (item.def.destroyOnDrop)
            {
                item.SplitOff(count).Destroy();
                return true;
            }

            return CaptureReleasedCargo(item, count, pose, holder: holder) != null;
        }

        private SpaceObject CaptureReleasedCargo(Thing item, int count, SpacePose pose,
            Map source = null, IntVec3 origin = default, ThingOwner holder = null)
        {
            if (count == item.stackCount)
                return universe.CapturePayload(item, pose, item.Faction, source, origin, holder);
            if (holder == null || count <= 0 || count > item.stackCount) return null;

            Thing part = item.SplitOff(count);
            try
            {
                return universe.CapturePayload(part, pose, part.Faction);
            }
            finally
            {
                if (!part.Destroyed && part.holdingOwner == null
                    && !item.TryAbsorbStack(part, respectStackLimit: false)
                    && !holder.TryAdd(part, canMergeWithExistingStacks: false))
                    throw new InvalidOperationException("Could not restore the unejected part to the transporter.");
            }
        }

        private static void SpawnItemAt(Thing item, Map map, IntVec3 cell)
        {
            item.Position = cell;
            item.SpawnSetup(map, respawningAfterLoad: false);
        }

        internal bool TryScatter(Thing thing) => thing?.Spawned == true
            && TryScatter(thing, thing.Map, thing.Position, null);

        internal bool TryQueuePersonnelRelease(Pawn pawn, bool automatic = false,
            ShipFlightTransitionService.LaunchFocusHandoff launchFocus = default, FleetEventEnvelope cause = default)
        {
            Map source = pawn?.Map;
            SpaceObject owner = universe.FrameOf(source);
            if (pawn?.Spawned != true || pawn.Dead || source?.Disposed != false || owner == null
                || owner.IsScattered || owner.HasTag(SpaceObjectTag.Personnel)
                || pawn.carryTracker?.CarriedThing != null) return false;
            if (!PersonnelAccess.TryResolveExit(pawn, out PersonnelExitSite exit))
            {
                Messages.Message("DeltaV_PawnSpaceflightNoOpenEdge".Translate(), pawn,
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }
            IntVec3 origin = exit.cell;
            int version = owner.RepresentationVersion;
            ShipBase vessel = pawn.TryGetComp<CompPawnFleetCommand>()?.Vessel;
            if (pawn.IsColonyMech && !universe.Pilot.CanPlayerControl(vessel)) return false;
            int taskRevision = vessel?.Control.Revision ?? 0;
            var launchOrder = (vessel as PawnSpaceflightShip)?.holder.boarding;
            bool RequestValid() => (!pawn.IsColonyMech || universe.Pilot.CanPlayerControl(vessel))
                && (!automatic || vessel != null && vessel.Control.Revision == taskRevision
                && (launchOrder == null ? ShipControlService.FleetSelected(vessel)
                    : ((PawnSpaceflightShip)vessel).holder.boarding == launchOrder && launchOrder.phase == BoardingPhase.Launch));
            void QueueRelease()
            {
                DriveSubject subject = new DriveSubject(0, pawn.thingIDNumber,
                    DriveSubjectKind.Personnel);
                if (!RequestValid()) return;
                var focus = automatic ? launchFocus
                    : ShipFlightTransitionService.LaunchFocusHandoff.CapturePersonnel(universe, pawn);
                universe.Controls.PrepareNonFoundationLaunch(vessel, automatic);
                universe.QueueMapTransition(() =>
                {
                    bool sourceValid = !source.Disposed && universe.FrameOf(source) == owner;
                    bool representationValid = owner.RepresentationVersion == version;
                    bool exitValid = PersonnelAccess.StillValid(pawn, exit);
                    if (!sourceValid || !representationValid || !exitValid || !RequestValid()) return;
                    var launch = exit.Vertical ? Vector2.zero : new Vector2(exit.outward.x, exit.outward.z);
                    SpaceObject released = CaptureReleasedCargo(pawn, 1,
                        EjectionPose(owner, source, origin, launch * 0.75f, launch), source, origin);
                    if (released != null)
                    {
                        if (focus.Valid) universe.Personnel.RequestLaunchFocus(released, focus);
                        universe.FleetEvents.Publish(FleetEventKind.LaunchRequested, subject,
                            traceId: cause.traceId, causeEventId: cause.eventId);
                    }
                });
            }
            string warning = PersonnelReleaseWarning(pawn);
            if (!warning.NullOrEmpty())
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(warning,
                    QueueRelease, destructive: true));
            else QueueRelease();
            return true;
        }

        private static string PersonnelReleaseWarning(Pawn pawn)
        {
            bool canMove = PawnSpaceflightSnapshot.HasMobility(pawn);
            bool vacuumRisk = pawn?.HarmedByVacuum == true;
            if (canMove && !vacuumRisk) return null;
            var warnings = new List<string>(2);
            if (!canMove)
                warnings.Add("DeltaV_PawnSpaceflightNoMobilityWarning".Translate(pawn.LabelShortCap));
            if (vacuumRisk)
                warnings.Add((canMove
                    ? "DeltaV_PawnSpaceflightVacuumWarningMobile"
                    : "DeltaV_PawnSpaceflightVacuumWarningDrifting").Translate(pawn.LabelShortCap));
            return "DeltaV_PawnSpaceflightExitRiskConfirm".Translate(
                string.Join("\n\n", warnings), pawn.LabelShortCap);
        }

        internal bool TryDropPawnInventory(Pawn pawn, Thing item)
        {
            if (!universe.Personnel.IsActive(pawn) || item == null
                || pawn.inventory?.innerContainer == null
                || item.holdingOwner != pawn.inventory.innerContainer) return false;
            if (item.def.destroyOnDrop)
            {
                pawn.inventory.innerContainer.Remove(item);
                item.Destroy();
                return true;
            }
            SpaceObject source = universe.FrameOf(pawn.Map);
            if (source == null) return false;
            Vector2 outward = SpaceTransform.Rotate(Vector2.right,
                ShipOrientation.AngleFromRot4(pawn.Rotation)) * .75f;
            SpacePose pose = SpaceTransform.RigidPointPose(source.pose, outward, 0f);
            return CaptureReleasedCargo(item, item.stackCount, pose,
                holder: pawn.inventory.innerContainer) != null;
        }

        private bool TryScatter(Thing thing, Map source, IntVec3 origin, ThingOwner holder)
        {
            SpaceObject owner = universe.FrameOf(source);
            if (owner == null || owner.IsScattered) return false;
            return CaptureReleasedCargo(thing, thing.stackCount,
                EjectionPose(owner, source, origin, default, default), source, origin, holder) != null;
        }

        private static SpacePose EjectionPose(SpaceObject owner, Map source, IntVec3 origin,
            Vector2 launchOffset, Vector2 launchVelocity)
        {
            Vector2 localPoint = SpaceTransform.MapToShipLocal(source, new Vector2(origin.x + .5f, origin.z + .5f))
                + launchOffset;
            SpacePose pose = SpaceTransform.RigidPointPose(owner.pose, localPoint, 0f);
            if (launchVelocity != Vector2.zero)
                pose.velocity = SpaceTransform.VelocityAtMovingLocalPoint(owner.pose, localPoint, launchVelocity, pose.position);
            return pose;
        }

        internal void ReleaseAutomatic(Thing launcher) => pulls.RemoveAll(p => p.launcher == launcher);
        internal void ReleaseAutomatic(CompSpaceWeapon weapon) => pulls.RemoveAll(p => p.weapon == weapon);

        internal void ReleaseManual(DriveSubject owner, bool main, bool secondary)
            => pulls.RemoveAll(p => p.weapon.Component<CompSpaceTractor>()?.ManualCargo == true
                && p.weapon.OwnerShip.Identity == owner
                && !(p.weapon.salvoSet == SpaceWeaponSalvoSet.Main ? main : secondary));

        private bool AllowedCargo(SpaceObject target, CompSpaceWeapon weapon)
        {
            return target?.IsScattered == true && target.Payload?.Recoverable == true
                && weapon.Component<CompSpaceTractor>()?.Allows(target.Payload.Entity) == true
                && universe.FleetMining.AllowsCollection(weapon.OwnerShip.Identity, target);
        }

        internal bool AutoAvailable(SpaceObject target, CompSpaceWeapon weapon)
        {
            if (!AllowedCargo(target, weapon)) return false;
            int now = Find.TickManager.TicksGame;
            return !pulls.Exists(p => p.target == target && p.weapon != weapon
                && p.tick >= now - 1 && Valid(p));
        }

        internal bool ClaimAutomatic(SpaceObject target, CompSpaceWeapon weapon)
            => weapon.aimMode == SpaceWeaponAimMode.PointDefense && Claim(target, weapon);

        private bool Claim(SpaceObject target, CompSpaceWeapon weapon)
        {
            if (!SpaceTractor.CanOperate(weapon)
                || !weapon.GroupActive || !AutoAvailable(target, weapon)) return false;
            Thing launcher = weapon.parent;
            SpaceObject receiver = universe.FrameOf(launcher.Map);
            if (receiver == null) return false;
            int now = Find.TickManager.TicksGame;
            PullRequest request = pulls.Find(p => p.target == target && p.weapon == weapon
                && p.tick >= now - 1 && Valid(p));
            if (request == null)
            {
                pulls.RemoveAll(p => p.target == target || p.weapon == weapon);
                request = new PullRequest
                {
                    target = target, receiver = receiver, weapon = weapon,
                    destination = launcher.Map, cell = launcher.Position,
                    targetVersion = target.RepresentationVersion, receiverVersion = receiver.RepresentationVersion
                };
                pulls.Add(request);
            }
            request.tick = now;
            return true;
        }

        internal bool Pull(SpaceObject target, CompSpaceWeapon weapon)
        {
            Thing launcher = weapon?.parent;
            SpaceObject receiver = universe.FrameOf(launcher?.Map);
            if (target?.IsScattered != true || target.Payload?.Recoverable != true
                || receiver == null || !SpaceTractor.CanOperate(weapon)) return false;
            Vector2 receiverLocal = SpaceTransform.MapToShipLocal(receiver.map,
                SpaceWeaponGeometry.MuzzleMapPoint(weapon));
            SpacePose emitter = SpaceTransform.RigidPointPose(receiver.pose, receiverLocal, 0f);
            if (OrbitSphere.ArcCells(emitter.direction, target.pose.direction) > weapon.WeaponProps.range) return false;
            int now = Find.TickManager.TicksGame;
            if (!Claim(target, weapon)) return false;
            PullRequest request = pulls.Find(p => p.target == target && p.weapon == weapon);
            if (!request.started)
            {
                request.local = SpaceTransform.UniverseToShipLocal(receiver.pose, target.pose.direction);
                request.angle = SpaceTransform.WrapAngle(target.pose.angle - receiver.pose.angle);
                request.started = true;
            }
            request.tick = now;
            request.paidTick = now;
            return true;
        }

        private bool Valid(PullRequest p) => universe.ObjectById(p.target.objectId) == p.target && p.target.RepresentationVersion == p.targetVersion
            && p.receiver.map == p.destination && universe.FrameOf(p.destination) == p.receiver
            && p.receiver.RepresentationVersion == p.receiverVersion && p.launcher.Map == p.destination
            && p.launcher.Position == p.cell && SpaceTractor.CanOperate(p.weapon)
            && p.weapon.GroupActive
            && AllowedCargo(p.target, p.weapon)
            && (p.weapon.aimMode == SpaceWeaponAimMode.PointDefense || p.weapon.Component<CompSpaceTractor>().ManualCargo);

        // Run after every receiver has drifted. Only refreshed, paid requests move; no candidate scan.
        internal void Tick()
        {
            int now = Find.TickManager.TicksGame;
            for (int i = pulls.Count - 1; i >= 0; i--)
            {
                PullRequest p = pulls[i];
                if (p.tick != now || !Valid(p)) { pulls.RemoveAt(i); continue; }
                if (p.paidTick != now) continue; // Aiming claims exclude competitors but never move unpaid cargo.
                Vector2 destination = SpaceTransform.MapToShipLocal(p.destination,
                    SpaceWeaponGeometry.MuzzleMapPoint(p.weapon));
                p.local = Vector2.Lerp(p.local, destination, PullFraction);
                // Release inherits the receiver's rigid-point motion, never the old runaway velocity.
                p.target.pose = SpaceTransform.RigidPointPose(p.receiver.pose, p.local, p.angle);
                universe.Projectiles.RecordTractorBeam(p.weapon, p.receiver, p.target);
                QueueCollection(p);
            }
        }

        private void QueueCollection(PullRequest request)
        {
            CompSpaceTractor tractor = request.weapon.Component<CompSpaceTractor>();
            var context = new TractorReceiveContext(universe, request.weapon, request.target, request.receiver);
            if (!tractor.HasReachedReceiver(context) || !collecting.Add(request)) return;
            universe.QueueFrameAction(() =>
            {
                collecting.Remove(request);
                if (!pulls.Contains(request) || !Valid(request)
                    || request.paidTick != Find.TickManager.TicksGame || !tractor.HasReachedReceiver(context)) return;
                TractorReceiveResult result = tractor.TryReceive(context);
                if (result == TractorReceiveResult.Complete)
                {
                    pulls.Remove(request);
                    universe.UnregisterObject(request.target);
                }
                else if (result == TractorReceiveResult.Rejected) tractor.NotifyBlocked();
            });
        }

        internal SpaceObject ManualTarget(SpaceWeaponShot shot)
        {
            SpaceObject best = null;
            float nearest = float.MaxValue;
            Vector2 ray = SpaceTransform.Rotate(Vector2.right, shot.launchMapAngle);
            foreach (SpaceObject candidate in candidates)
            {
                if (!AutoAvailable(candidate, shot.weapon)) continue;
                Vector2 point = SpaceTransform.UniverseToMapPoint(shot.container, shot.weapon.parent.Map, candidate.pose.position);
                Vector2 offset = point - shot.muzzleMap;
                float along = Vector2.Dot(offset, ray);
                if (along < 0f || along > shot.weapon.EffectiveRange || along >= nearest
                    || (offset - ray * along).sqrMagnitude > .5f) continue;
                nearest = along; best = candidate;
            }
            return best;
        }
    }
}
