using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed partial class ShipFlightTransitionService
    {
        /// <summary>本次拆分的选择交接；只保存事务输入，不建立第二套观察身份。</summary>
        internal sealed class SplitSelection
        {
            internal readonly Map source;
            internal readonly DriveSubject identity;
            private readonly HashSet<IntVec3> remaining;
            private readonly IntVec3 mainCell;
            private readonly List<(Map map, DriveSubject identity, int count, bool main)> moved =
                new List<(Map, DriveSubject, int, bool)>();
            private bool mainRemaining;

            internal SplitSelection(Map source, DriveSubject identity)
            {
                this.source = source;
                this.identity = identity;
                remaining = new HashSet<IntVec3>(ShipRegistry.StructureCells(source, identity));
                ShipBase ship = ShipRegistry.ShipByIdentity(identity);
                mainRemaining = ship.IsValid && ship.Map == source && remaining.Contains(ship.Anchor.Position);
                mainCell = mainRemaining ? ship.Anchor.Position : IntVec3.Invalid;
            }

            internal void Transferred(HashSet<IntVec3> cells, Map destination, int ownerId, HashSet<Building> buildings)
            {
                if (identity.shuttle)
                {
                    if (buildings.Any(b => b.Map == destination && b.thingIDNumber == identity.key))
                    {
                        moved.Add((destination, identity, remaining.Count, true));
                        remaining.Clear();
                        mainRemaining = false;
                    }
                    return;
                }
                int count = cells.Count(remaining.Contains);
                if (count == 0) return;
                bool main = mainRemaining && cells.Contains(mainCell);
                mainRemaining &= !main;
                remaining.ExceptWith(cells);
                // 单建筑船的身份不随宿主基架重新盖章；普通残片使用本次搬运产生的归属。
                DriveSubject next = identity.shuttle ? identity : new DriveSubject(0, ownerId);
                moved.Add((destination, next, count, main));
            }

            internal (Map map, DriveSubject identity) Winner()
            {
                var best = (map: source, identity, count: remaining.Count, main: mainRemaining);
                foreach (var candidate in moved)
                    if (candidate.main && !best.main
                        || candidate.main == best.main && candidate.count > best.count)
                        best = candidate;
                return (best.map, best.identity);
            }
        }

        internal readonly struct LaunchFocusHandoff
        {
            private readonly Map source;
            private readonly Map displayed;
            private readonly DriveSubject selected;
            internal bool Valid => source != null && selected.key > 0;

            // Only an automatic empty-layer fallback updates the expected display.
            // A later player map switch still invalidates the normal Apply check.
            internal LaunchFocusHandoff AfterLayerRelease(Map released, Map fallback)
                => source == released && displayed == released && selected.kind == DriveSubjectKind.Personnel
                    ? new LaunchFocusHandoff(fallback, selected) : this;

            private LaunchFocusHandoff(Map map, DriveSubject identity)
            {
                source = map;
                displayed = Find.CurrentMap;
                selected = identity;
            }

            internal static LaunchFocusHandoff Capture(UniverseManager universe, Map map, DriveSubject identity)
                => map != null && universe.Displays(Find.CurrentMap, map) && universe.FrameOf(map) != null
                    ? new LaunchFocusHandoff(map, identity) : default;

            internal static LaunchFocusHandoff CaptureStructure(UniverseManager universe, Map source)
            {
                if (!universe.Displays(Find.CurrentMap, source)) return default;
                PilotTarget pilot = universe.Pilot.PilotedTarget(universe);
                if (pilot.IsValid && pilot.Map == source) return Capture(universe, source, pilot.Identity);
                return ShipStatusPanel.TryGetSelectedStructure(source, out var identity)
                    ? Capture(universe, source, identity) : default;
            }

            internal static LaunchFocusHandoff CapturePersonnel(UniverseManager universe, Pawn pawn)
                => pawn?.Map != null && Find.Selector?.IsSelected(pawn) == true
                    ? Capture(universe, pawn.Map, new DriveSubject(0, pawn.thingIDNumber, DriveSubjectKind.Personnel))
                    : default;

            internal SplitSelection SelectionFor(Map map) =>
                Valid && source == map ? new SplitSelection(map, selected) : null;

            internal void Apply(UniverseManager universe, SpaceObject destination, DriveSubject identity)
            {
                if (!Valid || Find.CurrentMap != displayed || destination?.map == null
                    || selected.kind == DriveSubjectKind.Personnel && selected != identity) return;
                if (source == destination.map && identity == selected) return;
                ShipStatusPanel.SelectStructure(destination.map, identity);
                if (source == destination.map) return;
                if (source != displayed && destination is MapSpaceObject owner)
                    universe.MapTransitions.RequestLayer(owner, true);
                else universe.SetFocused(destination);
            }
        }

        private sealed class SplitFocus
        {
            internal readonly SplitSelection selection;

            private readonly LaunchFocusHandoff handoff;
            internal SplitFocus(Map source, LaunchFocusHandoff handoff)
            {
                this.handoff = handoff;
                selection = handoff.SelectionFor(source);
            }

            internal static SplitFocus Capture(UniverseManager universe, Map map)
            {
                return new SplitFocus(map, LaunchFocusHandoff.CaptureStructure(universe, map));
            }

            internal void Complete(UniverseManager universe)
            {
                if (selection == null) return;
                var winner = selection.Winner();
                handoff.Apply(universe, universe.FrameOf(winner.map), winner.identity);
            }
        }
    }
}
