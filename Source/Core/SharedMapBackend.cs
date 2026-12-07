using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using RimExodus.Maps;
using RimWorld;
using Verse;
using CommonDocument = RimExodus.Maps.MapPrefabDocument;

namespace DeltaV
{
    /// <summary>Delta-V policies around REF capture and placement; serialization belongs to REF.</summary>
    internal static class SharedMapBackend
    {
        internal const string Owner = "RimExodus.DeltaV";

        internal static MapPrefabDocument Export(Map map, string name, IEnumerable<IntVec3> cells, out string path,
            IReadOnlyList<Pawn> crew = null)
        {
            var selected = new HashSet<IntVec3>(cells);
            var growerCells = new HashSet<IntVec3>();
            foreach (Building_PlantGrower grower in map.listerThings.AllThings.OfType<Building_PlantGrower>())
            {
                if (!selected.Contains(grower.Position)) continue;
                foreach (IntVec3 cell in grower.OccupiedRect())
                    if (selected.Contains(cell)) growerCells.Add(cell);
            }

            var plants = map.listerThings.AllThings.OfType<Plant>()
                .Where(plant => growerCells.Contains(plant.Position)).Cast<Thing>().ToHashSet();
            var plantCells = plants.Select(plant => plant.Position).ToHashSet();
            var blights = map.listerThings.AllThings.OfType<Blight>()
                .Where(blight => plantCells.Contains(blight.Position)).Cast<Thing>().ToHashSet();

            string target = crew == null ? new DeltaVResourceCatalog("Map prefab", "Prefabs", "Prefabs").ExportPath(name)
                : MapPrefab.UserExportPath(name);
            CommonDocument shared = MapPrefabs.Capture(map, new CellSelection(selected),
                crew == null ? name : Path.GetFileNameWithoutExtension(target),
                include: thing => ShouldExportThing(thing, plants, blights),
                order: OrderExportThings);
            foreach (MapPrefabThingEntry entry in shared.thingEntries)
                OmitInstanceOrders(entry);
            if (crew?.Count > 0)
                AddCrewEntries(shared, crew, Current.Game.GetComponent<UniverseManager>().Fleets);
            if (crew != null) TrimCrewLinks(shared);
            path = ExportFileService.Write("map prefab", target, destination =>
            {
                string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    shared.Save(temporary);
                    if (File.Exists(destination)) File.Replace(temporary, destination, null);
                    else File.Move(temporary, destination);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }, UniverseManager.MapTag(map));
            return shared;
        }

        private static void AddCrewEntries(MapPrefabDocument doc, IReadOnlyList<Pawn> crew, FleetCommandService fleets)
        {
            ThingDef markerDef = DefDatabase<ThingDef>.GetNamed("DeltaV_PrefabPawnMarker");
            List<int> Children(DriveSubject leader) => fleets.InDisplayOrder(fleets.Children(leader).Select(fleets.Node))
                .Select(n => ShipRegistry.ShipByIdentity(n.Subject).Anchor?.thingIDNumber ?? 0).Where(k => k > 0).ToList();
            foreach (Pawn pawn in crew)
            {
                // A detached marker has the source pawn's file-local identity. REF allocates a
                // fresh Thing ID for every clone before we remap these edges.
                Thing marker = ThingMaker.MakeThing(markerDef);
                marker.thingIDNumber = pawn.thingIDNumber;
                marker.Position = pawn.Position;
                var comp = marker.TryGetComp<CompPrefabPawnSpawner>();
                comp.CopyPawn(pawn);
                if (pawn.TryGetComp<CompPawnFleetCommand>() is { } command)
                {
                    var id = command.Vessel.Identity;
                    comp.childThingIds = Children(id);
                    if (fleets.TryGetParent(id, out var leader))
                    {
                        comp.leaderThingId = ShipRegistry.ShipByIdentity(leader).Anchor?.thingIDNumber ?? 0;
                        comp.peerThingIds = Children(leader);
                    }
                }
                doc.thingEntries.Add(new MapPrefabThingEntry { def = markerDef, pos = pawn.Position - doc.sourceOrigin,
                    hitPoints = marker.HitPoints, rotation = marker.Rotation, stateXml = MapPrefabThingState.Capture(marker) });
            }
        }

        // Kept authoring markers may have been exported with a smaller selection this time.
        private static void TrimCrewLinks(MapPrefabDocument doc)
        {
            var markers = new List<(MapPrefabThingEntry entry, XmlDocument xml)>();
            var included = new HashSet<int>();
            foreach (var entry in doc.thingEntries)
            {
                var xml = new XmlDocument();
                xml.LoadXml(entry.stateXml);
                foreach (XmlElement id in xml.SelectNodes("//*[def and id]/id"))
                    included.Add(Thing.IDNumberFromThingID(id.InnerText));
                if (entry.def.GetCompProperties<CompProperties_PrefabPawnSpawner>() != null) markers.Add((entry, xml));
            }
            foreach (var (entry, xml) in markers)
            {
                foreach (XmlElement id in xml.SelectNodes("/*/crewLeader|/*/crewChildren/li|/*/crewPeers/li|/*/crewFollowingAnchors/li"))
                    if (!int.TryParse(id.InnerText, out int value) || !included.Contains(value))
                        id.ParentNode.RemoveChild(id);
                entry.stateXml = xml.DocumentElement.OuterXml;
            }
        }

        internal static void OmitInstanceOrders(MapPrefabThingEntry entry)
        {
            var document = new XmlDocument();
            document.LoadXml(entry.stateXml);
            // Container inventories can include further Thing anchors with their own comps.
            foreach (XmlElement thing in document.SelectNodes("//*[def and (control or combat or fleetCommand)]"))
            {
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(thing["def"].InnerText);
                if (def?.comps?.Any(c => typeof(CompSpaceShuttle).IsAssignableFrom(c.compClass)
                    || typeof(CompDeltaVPilotConsole).IsAssignableFrom(c.compClass)
                    || c.compClass == typeof(CompPawnFleetCommand)) != true) continue;
                foreach (XmlNode node in thing.SelectNodes(
                    "control/task[. != 'Fleet']|control/navigationTarget|control/syncTarget|control/softDockTarget"
                    + "|combat/orderedTarget|combat/orderedParts|fleetCommand/activeStateId|fleetCommand/nodeFacts"))
                    node.ParentNode.RemoveChild(node);
            }
            entry.stateXml = document.DocumentElement.OuterXml;
        }

        internal static bool ShouldExportThing(Thing thing, ISet<Thing> plants, ISet<Thing> blights)
        {
            return !CompShipPlanner.IsAuthoringMarker(thing)
                && (thing.def.category == ThingCategory.Building || thing.def.category == ThingCategory.Item
                    || plants.Contains(thing) || blights.Contains(thing));
        }

        internal static IOrderedEnumerable<Thing> OrderExportThings(IEnumerable<Thing> things)
        {
            return things.OrderBy(thing => thing.def.building?.isAttachment == true
                    || thing.TryGetComp<CompSpaceWeaponAttachment>() != null ? 1 : 0)
                .ThenBy(thing => thing is Blight ? 2 : thing is Plant ? 1 : 0)
                .ThenByDescending(thing => thing.def.category == ThingCategory.Building)
                .ThenByDescending(thing => thing.TryGetComp<CompDeltaVPilotConsole>()?.isMain == true)
                .ThenByDescending(thing => thing.def.shortHash);
        }

        internal static List<Thing> Spawn(MapPrefabDocument doc, Map map, IntVec3 position, Faction faction,
            int ownerId, Rot4 rot, UniverseManager universe, bool blankSpace, bool expandMarkers)
        {
            PrefabPlacementResult result = Place(doc, map, position, faction, ownerId, rot, universe, blankSpace, expandMarkers);
            if (!result.Success) throw new InvalidDataException(string.Join("\n", result.Errors));
            return result.Things;
        }

        internal static PrefabPlacementResult Place(MapPrefabDocument doc, Map map, IntVec3 position, Faction faction,
            int ownerId, Rot4 rot, UniverseManager universe, bool blankSpace, bool expandMarkers)
        {
            var runtime = universe ?? Current.Game?.GetComponent<UniverseManager>();
            var structure = runtime?.ShipStructure;
            var perf = runtime?.Performance;
            long start = perf?.Start() ?? 0;
            var workBefore = start != 0 ? structure.Topology.WorkOf(map) : default;
            long claimElapsed = 0;
            long foundationsElapsed = 0;
            long finalizeElapsed = 0;
            IDisposable changes = null;
            bool success = false;
            var fleet = new PrefabFleet();

            void FinishChanges()
            {
                var scope = changes;
                changes = null;
                scope?.Dispose();
            }

            var options = new PrefabPlacement
            {
                Faction = faction, OmitSpace = blankSpace,
                ThingReidentified = fleet.Capture,
                FoundationsPlaced = (target, first) =>
                {
                    FinishChanges();
                    if (start != 0) foundationsElapsed = perf.Elapsed(start);
                    if (ownerId > 0 && first.IsValid)
                    {
                        long claimStart = perf?.Start() ?? 0;
                        using (structure?.BeginChanges())
                            SubstructureOwnership.For(target).ClaimConnectedDomain(first, ownerId);
                        if (claimStart != 0) claimElapsed = perf.Elapsed(claimStart);
                    }
                    changes = structure?.BeginChanges();
                },
                BeforeSpawn = (thing, entry, root, rotation) =>
                {
                    if (thing.TryGetComp<CompDeltaVPilotConsole>() is { } console)
                    {
                        ClearPrefabOrders(console.AnchoredVessel);
                        console.shipId = -1;
                        console.isMain = false;
                    }
                    if (thing.TryGetComp<CompSpaceShuttle>() is { } shuttle)
                        ClearPrefabOrders(shuttle.Vessel);
                    foreach (CompSpaceWeapon weapon in CompSpaceWeapon.On(thing as ThingWithComps))
                    {
                        weapon.ResetPrefabIdentity();
                        weapon.Component<CompSpaceWeaponTraverse>()?.RotateForPrefab(rotation);
                    }
                    if (thing is Building_DockingPort port)
                        port.RebasePrefabLocalState(map, thing.Position - entry.pos, root, rotation);
                },
                PlaceThing = (thing, target, cell, facing) =>
                {
                    if (thing.def.GetModExtension<DefModExtension_SpaceMissileAmmo>() != null)
                    {
                        CompMissileMagazineFacility magazine = cell.GetThingList(target)
                            .Where(t => t.OccupiedRect().Contains(cell)).Select(t => t.TryGetComp<CompMissileMagazineFacility>())
                            .FirstOrDefault(c => c != null);
                        if (magazine != null)
                        {
                            while (thing.stackCount > 0 && magazine.TryStore(thing.def)) thing.stackCount--;
                            if (thing.stackCount == 0) { thing.Destroy(DestroyMode.Vanish); return null; }
                            return GenPlace.TryPlaceThing(thing, cell, target, ThingPlaceMode.Near, out Thing overflow) ? overflow : null;
                        }
                    }
                    return MapContentSpawner.SpawnExisting(thing, target, cell, facing, true);
                },
                Completed = (target, things, root, rotation) =>
                {
                    FinishChanges();
                    long finalizeStart = perf?.Start() ?? 0;
                    try
                    {
                        MapContentSpawner.RelinkGravshipComponents(target);
                        fleet.RebindCrewMarkers();
                        if (expandMarkers)
                        {
                            var context = new PrefabSpawnContext(target, faction, ownerId, root, rotation, runtime)
                                { PawnExpanded = fleet.PawnExpanded };
                            if (runtime != null) runtime.MapStates.ExpandPrefabMarkers(context, things);
                            else foreach (Thing thing in things.ToList())
                            {
                                CompPrefabMarker marker = thing.TryGetComp<CompPrefabMarker>();
                                if (marker?.IsExternalSpaceObjectMarker == false) marker.Expand(context);
                            }
                            things.RemoveAll(t => t.Destroyed);
                        }
                        if (runtime != null)
                        {
                            using var batch = runtime.FleetEvents.BeginBatch();
                            if (fleet.HasGeneratedCrew) runtime.Fleets.RebuildAndValidate();
                            bool Attach(ShipBase leader, ShipBase member) =>
                                leader.Map == target && member.Map == target
                                && (leader is not FoundationShip || leader.Anchor.TryGetComp<CompDeltaVPilotConsole>().isMain)
                                && (member is not FoundationShip || member.Anchor.TryGetComp<CompDeltaVPilotConsole>().isMain)
                                && runtime.Fleets.Attach(leader.Faction, leader.Identity, member.Identity).Accepted;
                            if (fleet.Restore(Attach)) runtime.Fleets.RebuildAndValidate();
                            fleet.RestoreCrew(Attach, (leader, child) =>
                            {
                                if (runtime.Fleets.TryGetParent(child.Identity, out var parent) && parent == leader.Identity)
                                    runtime.Fleets.Drop(leader.Faction, child.Identity, parent, TreePlacement.Inside);
                            });
                        }
                    }
                    finally
                    {
                        if (finalizeStart != 0) finalizeElapsed = perf.Elapsed(finalizeStart);
                    }
                }
            };
            try
            {
                changes = structure?.BeginChanges();
                var result = MapPrefabs.Rebuild(doc, map, position, rot, options);
                success = result.Success;
                return result;
            }
            finally
            {
                try { FinishChanges(); }
                finally
                {
                    if (start != 0)
                        perf.RecordPrefabPlacement(doc?.name, map, success, perf.Elapsed(start), foundationsElapsed, claimElapsed,
                            finalizeElapsed, workBefore, structure.Topology.WorkOf(map));
                }
            }
        }

        private sealed class PrefabFleet
        {
            private readonly Dictionary<DriveSubject, (ShipBase ship, List<FleetMemberLink> members, bool follow)> anchors = new();
            private readonly Dictionary<int, Thing> copies = new();
            private readonly Dictionary<int, ShipBase> byThing = new();
            private readonly List<CompPrefabPawnSpawner> markers = new();
            private readonly List<CompPrefabPawnSpawner> expanded = new();
            internal bool HasGeneratedCrew => expanded.Count > 0;

            internal void Capture(int sourceId, Thing clone)
            {
                if (clone.TryGetComp<CompPrefabPawnSpawner>() is { } marker)
                {
                    if (sourceId > 0) copies.Add(sourceId, clone);
                    markers.Add(marker);
                    return;
                }
                ShipBase ship;
                int oldThingId = sourceId;
                if (clone.TryGetComp<CompDeltaVPilotConsole>() is { isMain: true } console)
                {
                    ship = console.AnchoredVessel;
                    sourceId = console.shipId;
                }
                else if (clone.TryGetComp<CompSpaceShuttle>() is { } shuttle) ship = shuttle.Vessel;
                else if (clone.TryGetComp<CompPawnFleetCommand>() is { } pawn) ship = pawn.Vessel;
                else return;

                if (oldThingId > 0) copies.Add(oldThingId, clone);
                byThing[clone.thingIDNumber] = ship;

                var command = ship.FleetCommand;
                var members = command.members;
                command.members = null;
                bool follow = ship.Control.End(PlayerAutoTaskKind.Fleet);
                if (sourceId > 0)
                    anchors.Add(new DriveSubject(0, sourceId, ship.Identity.kind), (ship, members, follow));
            }

            internal void RebindCrewMarkers()
            {
                int Resolve(int id) => copies.TryGetValue(id, out var copy) ? copy.thingIDNumber : 0;
                var followingAnchors = anchors.Values.Where(a => a.follow).Select(a => a.ship).ToHashSet();
                foreach (var marker in markers)
                {
                    marker.leaderThingId = Resolve(marker.leaderThingId);
                    marker.childThingIds = marker.childThingIds?.Select(Resolve).Where(id => id > 0).ToList();
                    marker.peerThingIds = marker.peerThingIds?.Select(Resolve).Where(id => id > 0).ToList();
                    // While markers are kept, an ordinary child (e.g. a shuttle) cannot follow
                    // its placeholder parent. Carry its selected task through a second export.
                    var saved = marker.followingAnchorIds?.Select(Resolve).ToHashSet() ?? new HashSet<int>();
                    marker.followingAnchorIds = marker.childThingIds?.Where(id => byThing.TryGetValue(id, out var ship)
                        && (saved.Contains(id) || followingAnchors.Contains(ship))).ToList();
                }
            }

            internal void PawnExpanded(CompPrefabPawnSpawner marker, PawnSpaceflightShip ship)
            {
                byThing[marker.parent.thingIDNumber] = ship;
                expanded.Add(marker);
            }

            internal void RestoreCrew(Func<ShipBase, ShipBase, bool> attach, Action<ShipBase, ShipBase> order)
            {
                if (!HasGeneratedCrew) return;
                var edges = new HashSet<(ShipBase parent, ShipBase child)>();
                var orders = new Dictionary<ShipBase, List<int>>();
                var follow = new HashSet<ShipBase>();
                foreach (var marker in expanded)
                {
                    var pawn = byThing[marker.parent.thingIDNumber];
                    if (marker.follow) follow.Add(pawn);
                    if (marker.followingAnchorIds != null)
                        foreach (int id in marker.followingAnchorIds) follow.Add(byThing[id]);
                    if (byThing.TryGetValue(marker.leaderThingId, out var parent))
                    {
                        edges.Add((parent, pawn));
                        if (marker.peerThingIds != null) orders[parent] = marker.peerThingIds;
                    }
                    if (marker.childThingIds == null) continue;
                    orders[pawn] = marker.childThingIds;
                    foreach (int id in marker.childThingIds)
                        if (byThing.TryGetValue(id, out var child)) edges.Add((pawn, child));
                }
                foreach (var (parent, child) in edges)
                    if (attach(parent, child) && follow.Contains(child)) child.Control.Select(PlayerAutoTaskKind.Fleet);
                foreach (var group in orders)
                    foreach (int id in group.Value)
                        if (byThing.TryGetValue(id, out var child)) order(group.Key, child);
            }

            internal bool Restore(Func<ShipBase, ShipBase, bool> attach)
            {
                var followers = new List<ShipBase>();
                foreach (var leader in anchors.Values)
                {
                    if (leader.members == null) continue;
                    foreach (var link in leader.members)
                    {
                        if (link != null && anchors.TryGetValue(link.Subject, out var member)
                            && attach(leader.ship, member.ship) && member.follow)
                            followers.Add(member.ship);
                    }
                }
                foreach (var follower in followers)
                    follower.Control.Select(PlayerAutoTaskKind.Fleet);
                return followers.Count > 0;
            }
        }

        private static void ClearPrefabOrders(ShipBase ship)
        {
            var control = ship.Control;
            if (control.task is PlayerAutoTaskKind.Sync or PlayerAutoTaskKind.SoftDock
                || control.task == PlayerAutoTaskKind.Navigate && control.navigationTarget?.Moving == true)
                control.Select(PlayerAutoTaskKind.Drift);
            ship.Combat.orderedTarget = null;
            ship.Combat.orderedParts.Clear();
            var command = ship.FleetCommand;
            if (command == null) return;
            foreach (FleetBehaviorState state in command.behavior?.states
                ?? Enumerable.Empty<FleetBehaviorState>())
            {
                foreach (FleetTargetSelector target in state.config?.Targets()
                    ?? Enumerable.Empty<FleetTargetSelector>())
                    ClearSpecificTarget(target);
                foreach (FleetBehaviorTransition edge in state.transitions
                    ?? Enumerable.Empty<FleetBehaviorTransition>())
                    foreach (FleetBehaviorCondition condition in edge.condition?.Traverse()
                        ?? Enumerable.Empty<FleetBehaviorCondition>())
                        ClearSpecificTarget(condition.target);
            }
            command.Touch();
        }

        private static void ClearSpecificTarget(FleetTargetSelector target)
        {
            if (target?.kind != FleetTargetSelectorKind.SpecificSpaceObject) return;
            target.kind = FleetTargetSelectorKind.Leader;
            target.objectId = 0;
        }

    }
}
