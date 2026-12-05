using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>User-command orchestration. Discovery and content scans run only on Start/selection.</summary>
    public sealed class OrbitalWorkService
    {
        private readonly UniverseManager universe;
        // Retain captured objects if even rollback fails; transfer guards prevent saving a partial graph.
        private List<ContentMove> failedTransfers;
        private bool transitionPending;
        public OrbitalWorkService(UniverseManager universe) { this.universe = universe; }
        private static void Reject(string key) => Messages.Message(key.Translate(), MessageTypeDefOf.RejectInput, false);

        private bool CanStart(PilotTarget target) => failedTransfers == null && target.IsValid && target.Vessel.State == ShipDerivedState.FreeFlight
            && universe.FrameOf(target.Map) is SpaceObject own && !own.projectileRoleOverride && !own.IsWorksite
            && !universe.ShipTransitions.FreeFlightTransitionPending() && Current.Game.Gravship == null
            && Find.GravshipController?.IsGravshipTravelling != true;

        private List<SpaceObject> Nearby(PilotTarget target)
        {
            SpaceObject own = universe.FrameOf(target.Map);
            return universe.objects.Where(o => o != own && o.map != null && !o.map.Disposed && !o.IsScattered
                && !o.HasTag(SpaceObjectTag.Projectile)
                && OrbitSphere.ArcCells(own.pose.position, o.pose.position) <= DeltaVMod.CurrentSettings.dockingCancelDistance)
                .OrderBy(o => OrbitSphere.ArcCells(own.pose.position, o.pose.position)).ToList();
        }

        public void SelectSyncTarget(PilotTarget target)
        {
            if (!CanStart(target)) return;
            Choose(Nearby(target), host =>
            {
                if (CanStart(target) && Nearby(target).Contains(host)) universe.Approach.BeginSync(universe, target, host);
            });
        }

        private static void Choose(List<SpaceObject> candidates, Action<SpaceObject> action)
        {
            if (candidates.Count == 0) { Reject("DeltaV_DockFailNoTarget"); return; }
            if (candidates.Count == 1) { action(candidates[0]); return; }
            Find.WindowStack.Add(new FloatMenu(candidates.Select(o => new FloatMenuOption(o.label, () => action(o))).ToList()));
        }

        public void Start(PilotTarget target)
        {
            if (transitionPending || !CanStart(target)) return;
            var active = universe.Approach.PlanFor(target.Identity);
            if (active == null || active.Target.Identity != target.Identity)
            {
                QueueStart(target, null, null, dock: false, active);
                return;
            }
            if (!LandingApproachController.IsValid(universe, active))
            {
                universe.Approach.End(universe, target.Identity);
                Reject("DeltaV_EVASyncRequired");
                return;
            }
            if (!LandingApproachController.InSyncWindow(active))
                active.holdTicks = 0;
            if (!LandingApproachController.Ready(active))
            { Reject("DeltaV_EVANotSynchronized"); return; }
            SpaceObject host = active.host;
            // One command-time nearest-grid placement; no navigation or ghost phase.
            var placement = LandingApproachController.NearestPlacement(universe, target, host);
            if (placement == null) { Reject("DeltaV_EVANotSynchronized"); return; }
            if (LandingApproachController.LandingSiteStillValid(placement))
                QueueStart(target, host, placement, dock: true, active);
            else if (host.HasGravityRegion) Reject("DeltaV_EVAGravity");
            else if (host.CanRelocateMap) QueueStart(target, host, placement, dock: false, active);
        }

        private void QueueStart(PilotTarget target, SpaceObject host,
            LandingApproachController.DockingPlan placement, bool dock,
            LandingApproachController.DriftSyncPlan expectedPlan)
        {
            DriveSubject identity = target.Identity;
            Map sourceMap = target.Map;
            SpaceObject own = universe.FrameOf(sourceMap);
            int ownId = own.objectId;
            int ownVersion = own.RepresentationVersion;
            int hostId = host?.objectId ?? 0;
            int hostVersion = host?.RepresentationVersion ?? 0;
            transitionPending = true;
            universe.QueueMapTransition(() =>
            {
                try
                {
                    ShipBase vessel = target.Vessel;
                    PilotTarget current = PilotTarget.Of(vessel);
                    SpaceObject currentOwn = universe.ObjectById(ownId);
                    if (!CanStart(current) || current.Identity != identity || current.Map != sourceMap || currentOwn == null
                        || currentOwn.map != sourceMap || currentOwn.RepresentationVersion != ownVersion
                        || universe.FrameOf(sourceMap) != currentOwn) return;
                    if (!ReferenceEquals(universe.Approach.PlanFor(target.Identity), expectedPlan)) return;

                    SpaceObject currentHost = hostId == 0 ? null : universe.ObjectById(hostId);
                    if (hostId != 0 && (currentHost == null || currentHost.map == null
                        || currentHost.map.Disposed || currentHost.RepresentationVersion != hostVersion)) return;
                    if (expectedPlan != null && !LandingApproachController.IsValid(universe, expectedPlan)) return;

                    if (dock)
                    {
                        if (!LandingApproachController.LandingSiteStillValid(placement))
                        { Reject("DeltaV_EVANotSynchronized"); return; }
                        Dock(current, placement);
                    }
                    else CreateWorksite(current, currentHost, placement);
                }
                finally { transitionPending = false; }
            });
        }

        // Only loaded maps have a projection for generation clearance.
        internal static bool IntersectsGravity(SpaceObject own, CellRect footprint, SpaceObject gravity)
        {
            Map map = gravity.map;
            if (map == null || map.Disposed) return false;
            var rectangle = new List<Vector2> { Vector2.zero, new Vector2(map.Size.x, 0),
                new Vector2(map.Size.x, map.Size.z), new Vector2(0, map.Size.z) };
            var corners = new List<Vector2>(4);
            foreach (Vector2 corner in new[] { new Vector2(footprint.minX, footprint.minZ), new Vector2(footprint.maxX + 1, footprint.minZ),
                new Vector2(footprint.maxX + 1, footprint.maxZ + 1), new Vector2(footprint.minX, footprint.maxZ + 1) })
                corners.Add(SpaceTransform.UniverseToMapPoint(gravity, map,
                    SpaceTransform.MapPointToUniverse(own, own.map, corner)));
            return PlanarGeometry.HullDistance(PlanarGeometry.ConvexHull(corners), rectangle) <= 0.001f;
        }

        // The caller validates the frozen placement with LandingSiteStillValid before entering this transfer.
        internal bool Dock(PilotTarget target, LandingApproachController.DockingPlan placement)
        {
            Action dockCommitted = universe.Missions.BeginDock(target.Identity, placement.targetMap);
            var handoff = universe.ShipTransitions.CaptureDockingFocusHandoff(universe, target.Map, placement.targetMap);
            Gravship captured = universe.ShipTransitions.CaptureDockingLayers(target, placement.targetMap,
                out var cells, out bool terrain, out var roof);
            if (captured == null) return false;
            captured.Rotation = placement.landingRotation;
            SpaceObject origin = universe.FrameOf(target.Map);
            SpaceObject host = universe.FrameOf(placement.targetMap);
            ShipControlState control = target.Vessel.Control;
            universe.Controls.DeactivateRepresentation(target.Identity, target.Map);
            if (!universe.ShipTransitions.CompleteTransferIntoHost(universe, target, captured, cells, terrain,
                placement.targetMap, placement.landingCell, placement.landingRotation, placement.structureId, out Map source, roof))
            {
                universe.Controls.NotifyRepresentationReady(origin);
                return false;
            }
            if (host != null && control.syncTarget?.hostId == host.objectId)
                control.End(PlayerAutoTaskKind.Sync);
            universe.FleetEvents.Publish(FleetEventKind.DockingCompleted, target.Identity,
                host?.PrimaryDriver ?? default, representationVersion: host?.RepresentationVersion ?? 0,
                point: new Vector2(placement.landingCell.x + .5f, placement.landingCell.z + .5f),
                hasPoint: true, targetObjectId: host?.objectId ?? 0);
            var completion = new DockingCompletion(universe, target.Vessel, placement.targetMap, source, handoff);
            completion.OnTransferedIntoHost();
            completion.Finish();
            dockCommitted?.Invoke();
            return true;
        }

        private sealed class ContentMove
        {
            internal SpaceObject source;
            internal HashSet<IntVec3> cells;
            internal IntVec3 origin, root;
            internal Rot4 rotation;
            internal Dictionary<IntVec3, int> owners;
            internal Dictionary<IntVec3, int> sourceOwners;
            internal Gravship captured;
            internal ShipFlightTransitionService.RoofTransfer roof;
            internal List<ShipBase> ships;
        }

        // One explicit content snapshot per operation, including dock placeholder buildings.
        private static HashSet<IntVec3> ContentCells(Map map)
        {
            var cells = new HashSet<IntVec3>();
            foreach (IntVec3 cell in CellRect.WholeMap(map))
                if (map.terrainGrid.FoundationAt(cell) != null || map.roofGrid.RoofAt(cell) != null
                    || map.terrainGrid.TerrainAt(cell) != TerrainDefOf.Space) cells.Add(cell);
            foreach (Thing thing in ShipStructureIndex.Read(map).Things)
            {
                if (thing is Mote || thing is Gas || thing is Filth) continue;
                if (thing is Skyfaller || !thing.def.bringAlongOnGravship)
                    throw new InvalidOperationException($"Cannot transfer {thing.def.defName} with the Gravship chain.");
                foreach (IntVec3 cell in thing.OccupiedRect())
                    if (cell.InBounds(map)) cells.Add(cell);
            }
            return cells;
        }

        private void CreateWorksite(PilotTarget target, SpaceObject host, LandingApproachController.DockingPlan placement)
        {
            Action dockCommitted = universe.Missions.BeginDock(target.Identity, host?.map);
            SpaceObject own = universe.FrameOf(target.Map);
            SpaceObject basis = own;
            var moves = new List<ContentMove>();
            var occupied = new HashSet<IntVec3>();
            try
            {
                foreach (SpaceObject source in host == null ? new[] { own } : new[] { host, own })
                {
                    var cells = ContentCells(source.map);
                    if (cells.Count == 0) { Reject("DeltaV_DockFailNoTarget"); return; }
                    CellRect bounds = CellRect.FromCellList(cells.ToList());
                    var move = new ContentMove { source = source, cells = cells,
                        origin = new IntVec3(bounds.minX, 0, bounds.minZ),
                        rotation = source == basis ? Rot4.North : placement.InverseRotation,
                        ships = source.Ships.ToList(), owners = new Dictionary<IntVec3, int>(),
                        sourceOwners = cells.ToDictionary(c => c, c => SubstructureOwnership.TryGet(source.map)?.OwnerAt(c) ?? 0) };
                    move.root = source == basis ? move.origin : placement.InversePlacementRootFor(move.origin);
                    foreach (IntVec3 cell in cells)
                    {
                        IntVec3 placed = move.root + PrefabUtility.GetAdjustedLocalPosition(cell - move.origin, move.rotation);
                        if (!occupied.Add(placed)) { Reject("DeltaV_EVAOverlap"); return; }
                        move.owners[placed] = move.sourceOwners[cell];
                    }
                    moves.Add(move);
                }
            }
            catch (InvalidOperationException ex) { Log.Warning($"[DeltaV] EVA preflight: {ex.Message}"); Reject("DeltaV_EVAUnsupportedContent"); return; }
            CellRect union = host == null ? CellRect.WholeMap(own.map) : CellRect.FromCellList(occupied.ToList()).ExpandedBy(ShipPocketMapFactory.StructureMargin);
            int margin = Mathf.Max(1, DeltaVMod.CurrentSettings.worksiteMargin);
            IntVec3 shift = new IntVec3(margin - union.minX, 0, margin - union.minZ);
            Map workmap = ShipPocketMapFactory.Generate(new IntVec3(union.Width + margin * 2, 1, union.Height + margin * 2), universe);
            if (workmap == null) return;
            DeltaVPocketMapMetadata.MarkWorksite(workmap);
            Vector2 newOriginInBasis = SpaceTransform.ShipLocalOrigin(workmap) - new Vector2(shift.x, shift.z);
            SpacePose pose = SpaceTransform.RigidPointPose(basis.pose, SpaceTransform.MapToShipLocal(basis.map, newOriginInBasis), 0f);
            using ShipFlightTransitionService.RegisteredPocketDestination destination =
                universe.ShipTransitions.RegisterPocketDestination(workmap, pose, own.faction);
            if (destination == null) return;
            MapSpaceObject work = destination.container;
            var handoff = universe.ShipTransitions.CaptureDockingFocusHandoff(universe, Find.CurrentMap, workmap);
            using var structureChanges = universe.ShipStructure.BeginChanges();
            ShipControlState control = target.Vessel.Control;
            foreach (ContentMove move in moves)
                foreach (ShipBase ship in move.ships)
                    universe.Controls.DeactivateRepresentation(ship.Identity, move.source.map);
            universe.ShipTransitions.RegisterDockingCleanup(workmap);
            foreach (ContentMove move in moves) universe.ShipTransitions.RegisterDockingCleanup(move.source.map);
            try
            {
                foreach (ContentMove move in moves)
                {
                    move.roof = ShipFlightTransitionService.RoofTransfer.Prepare(universe, move.source.map, workmap, move.cells, true);
                    move.captured = GravshipInterop.CaptureDomain(move.source.map, move.cells, null, null);
                    if (move.captured == null) throw new InvalidOperationException("Whole-map capture returned null.");
                    move.captured.Rotation = move.rotation;
                    using (GravshipInterop.TravelScope.Begin(move.captured))
                    {
                        move.roof?.Capture();
                        GravshipInterop.StripDomain(move.captured, move.source.map, move.cells);
                        GravshipInterop.PlaceIntoMap(move.captured, move.root + shift, workmap, 0,
                            move.owners.ToDictionary(p => p.Key + shift, p => p.Value));
                        move.roof?.Place(move.root + shift, move.rotation);
                    }
                    foreach (ShipBase ship in move.ships) ShipRegistry.ShipByIdentity(ship.Identity).NotifyLanded();
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[DeltaV] EVA transfer interrupted; restoring captured domains: {ex}");
                failedTransfers = moves;
                try
                {
                    foreach (ContentMove move in moves.AsEnumerable().Reverse())
                    {
                        if (move.captured == null) continue;
                        var placedCells = new HashSet<IntVec3>(move.owners.Keys.Select(c => c + shift));
                        using (GravshipInterop.TravelScope.Begin(move.captured))
                        {
                            move.roof?.Restore();
                            GravshipInterop.StripDomain(move.captured, workmap, placedCells);
                            move.captured.Rotation = Rot4.North;
                            GravshipInterop.PlaceIntoMap(move.captured, move.origin, move.source.map, 0, move.sourceOwners);
                        }
                    }
                    failedTransfers = null;
                    foreach (ContentMove move in moves) universe.ShipTransitions.FinishDockingCleanup(move.source.map);
                    universe.ShipTransitions.FinishDockingCleanup(workmap);
                    foreach (ContentMove move in moves) universe.Controls.NotifyRepresentationReady(move.source);
                }
                catch (Exception restoreError)
                {
                    destination.Retain();
                    Log.Error($"[DeltaV] EVA rollback failed; captured objects retained and saving blocked. Reload the last save: {restoreError}");
                }
                Reject("DeltaV_EVATransferFailed");
                return;
            }
            destination.Commit();
            if (host != null && control.syncTarget?.hostId == host.objectId)
                control.End(PlayerAutoTaskKind.Sync);
            universe.ShipTransitions.FinishDockingCleanup(workmap);
            foreach (ContentMove move in moves) universe.ShipTransitions.FinishDockingCleanup(move.source.map);
            universe.ShipTransitions.ApplyDockingFocusHandoff(universe, handoff);
            foreach (ContentMove move in moves)
                universe.ShipTransitions.HandleDepartedSourceMap(universe, move.source.map);
            Building_DockingPort.NotifyLandingSettled(workmap);
            dockCommitted?.Invoke();
            HostColonistBarVisibility.NotifyDockingStateChanged();
            Messages.Message("DeltaV_EVAStarted".Translate(), MessageTypeDefOf.PositiveEvent, false);
        }
    }
}
