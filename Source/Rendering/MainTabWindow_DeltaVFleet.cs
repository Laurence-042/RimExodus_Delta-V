using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class MainTabWindow_DeltaVFleet : MainTabWindow
    {
        private enum FleetViewFilter : byte { Vessels, All, Aboard }

        private DriveSubject selectedSubject;
        private DriveSubject aboardHost;
        private FleetViewFilter filter = FleetViewFilter.Vessels;
        private readonly DraggableTreeView<DriveSubject> tree = new();
        private Vector2 detailScroll;
        private string followSpacingBuffer;

        public override Vector2 RequestedTabSize => new Vector2(1120f, 720f);

        internal static void OpenFor(DriveSubject subject)
        {
            MainButtonDef def = DefDatabase<MainButtonDef>.GetNamedSilentFail("DeltaV_Fleets");
            if (def == null) return;
            Find.MainTabsRoot.SetCurrentTab(def);
            if (def.TabWindow is MainTabWindow_DeltaVFleet window) window.Select(subject);
        }

        private void Select(DriveSubject subject)
        {
            if (selectedSubject != subject) followSpacingBuffer = null;
            selectedSubject = subject;
        }

        public override void PreOpen()
        {
            base.PreOpen();
            Current.Game?.GetComponent<UniverseManager>()?.Fleets.RefreshManagementSubjects();
        }

        public override void DoWindowContents(Rect rect)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            if (universe == null)
            {
                Widgets.Label(rect, "DeltaV_FleetUnavailable".Translate());
                return;
            }
            FleetCommandService service = universe.Fleets;
            List<FleetNodeView> all = service.All
                .Where(node => node.Facts.Faction == Faction.OfPlayer || DebugSettings.godMode)
                .ToList();
            List<FleetNodeView> vessels = all.Where(node => node.Subject.kind != DriveSubjectKind.Personnel
                && node.Facts.Representation == FleetSubjectRepresentation.Live).ToList();
            if (filter == FleetViewFilter.Aboard
                && vessels.All(node => node.Subject != aboardHost))
                aboardHost = vessels.FirstOrDefault(node => node.Subject == selectedSubject).Subject.key > 0
                    ? selectedSubject : vessels.FirstOrDefault().Subject;
            List<FleetNodeView> nodes = filter switch
            {
                FleetViewFilter.All => all,
                FleetViewFilter.Aboard => all.Where(node =>
                    service.IsPhysicallyAboard(aboardHost, node.Subject)).ToList(),
                _ => all.Where(node => node.Subject.kind != DriveSubjectKind.Personnel).ToList(),
            };
            if (selectedSubject.key <= 0 || nodes.All(node => node.Subject != selectedSubject))
                Select(nodes.FirstOrDefault(node => node.IsRoot).Subject);

            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(rect.x, rect.y, rect.width, 34f), "DeltaV_FleetWindowTitle".Translate());
            Text.Font = GameFont.Small;
            float top = rect.y + 40f;
            float treeWidth = Mathf.Max(360f, rect.width * .42f);
            Rect treeRect = new Rect(rect.x, top, treeWidth, rect.yMax - top);
            Rect detailRect = new Rect(treeRect.xMax + 8f, top, rect.xMax - treeRect.xMax - 8f,
                treeRect.height);
            DrawTree(treeRect, service, nodes, vessels);
            DrawDetails(detailRect, universe, service, nodes);
        }

        private void DrawTree(Rect rect, FleetCommandService service, List<FleetNodeView> nodes,
            List<FleetNodeView> vessels)
        {
            Widgets.DrawMenuSection(rect);
            Rect inner = rect.ContractedBy(8f);
            Widgets.Label(new Rect(inner.x, inner.y, inner.width, 28f), "DeltaV_FleetTree".Translate());
            float half = (inner.width - 8f) / 2f;
            if (Widgets.ButtonText(new Rect(inner.x, inner.y + 28f, half, 30f), FilterLabel()))
                Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption>
                {
                    FilterOption(FleetViewFilter.Vessels, "DeltaV_FleetFilterVessels"),
                    FilterOption(FleetViewFilter.All, "DeltaV_FleetFilterAll"),
                    FilterOption(FleetViewFilter.Aboard, "DeltaV_FleetFilterAboard"),
                }));
            if (filter == FleetViewFilter.Aboard
                && Widgets.ButtonText(new Rect(inner.x + half + 8f, inner.y + 28f, half, 30f),
                    vessels.FirstOrDefault(node => node.Subject == aboardHost).Facts.Label
                        ?? "DeltaV_FleetChooseHost".Translate()))
            {
                List<FloatMenuOption> options = vessels.Select(node => new FloatMenuOption(node.Facts.Label,
                    () => aboardHost = node.Subject)).ToList();
                if (options.Count == 0)
                    options.Add(new FloatMenuOption("DeltaV_FleetNoHost".Translate(), null));
                Find.WindowStack.Add(new FloatMenu(options));
            }
            var byParent = nodes.GroupBy(node => node.Parent)
                .ToDictionary(group => group.Key, group => service.InDisplayOrder(group).ToList());
            var rows = new List<(DriveSubject id, int depth)>();
            var subjects = nodes.ToDictionary(node => node.Subject);
            var seen = new HashSet<DriveSubject>();
            foreach (var group in byParent.Where(group => !subjects.ContainsKey(group.Key))
                .OrderBy(group => group.Key.kind).ThenBy(group => group.Key.key))
                foreach (var root in group.Value) AddRows(root, byParent, rows, seen);
            Rect viewport = new Rect(inner.x, inner.y + 66f, inner.width, inner.height - 66f);
            tree.Draw(viewport, rows, "DeltaV_FleetDropRoot".Translate(), (row, id) =>
            {
                if (id == selectedSubject) Widgets.DrawHighlightSelected(row);
                else if (Mouse.IsOver(row)) Widgets.DrawHighlight(row);
                Widgets.Label(row, subjects[id].Facts.Label);
            }, Select, (id, target, placement) =>
            {
                var valid = service.CheckDrop(Faction.OfPlayer, id, target, placement, out var parent);
                if (!valid.Accepted) return (false, valid.Reason);
                string group = parent.key > 0 ? service.Facts(parent).Label : "DeltaV_FleetRootNode".Translate().ToString();
                if (placement == TreePlacement.RootEnd || placement == TreePlacement.Inside)
                    return (true, "DeltaV_FleetDropEnd".Translate(group).ToString());
                string key = placement == TreePlacement.Before ? "DeltaV_FleetDropBefore" : "DeltaV_FleetDropAfter";
                return (true, key.Translate(group, subjects[target].Facts.Label).ToString());
            }, (id, target, placement) => Report(service.Drop(Faction.OfPlayer, id, target, placement)));
        }

        private string FilterLabel() => (filter switch
        {
            FleetViewFilter.All => "DeltaV_FleetFilterAll",
            FleetViewFilter.Aboard => "DeltaV_FleetFilterAboard",
            _ => "DeltaV_FleetFilterVessels",
        }).Translate();

        private FloatMenuOption FilterOption(FleetViewFilter value, string key) =>
            new FloatMenuOption(key.Translate(), () => filter = value);

        private static void AddRows(FleetNodeView root,
            Dictionary<DriveSubject, List<FleetNodeView>> byParent,
            List<(DriveSubject id, int depth)> rows, HashSet<DriveSubject> seen)
        {
            var pending = new Stack<(FleetNodeView node, int depth)>();
            pending.Push((root, 0));
            while (pending.Count > 0)
            {
                (FleetNodeView node, int depth) = pending.Pop();
                if (!seen.Add(node.Subject)) continue;
                rows.Add((node.Subject, depth));
                if (!byParent.TryGetValue(node.Subject, out List<FleetNodeView> children)) continue;
                for (int i = children.Count - 1; i >= 0; i--)
                    pending.Push((children[i], depth + 1));
            }
        }

        private void DrawDetails(Rect rect, UniverseManager universe, FleetCommandService service,
            List<FleetNodeView> visibleNodes)
        {
            Widgets.DrawMenuSection(rect);
            Rect inner = rect.ContractedBy(8f);
            FleetNodeView node = service.Node(selectedSubject);
            if (node.Subject.key <= 0)
            {
                Widgets.Label(inner, "DeltaV_FleetNoSubjects".Translate());
                return;
            }
            if (node.Command == null)
            {
                Text.Font = GameFont.Medium;
                Widgets.Label(new Rect(inner.x, inner.y, inner.width, 32f), node.Facts.Label);
                Text.Font = GameFont.Small;
                Widgets.Label(new Rect(inner.x, inner.y + 40f, inner.width, 28f),
                    "DeltaV_FleetArchivedReadonly".Translate());
                if (!node.IsRoot)
                    Widgets.Label(new Rect(inner.x, inner.y + 72f, inner.width, 28f),
                        "DeltaV_FleetParentLine".Translate(service.Facts(node.Parent).Label));
                return;
            }
            bool editable = node.Facts.Faction == Faction.OfPlayer;
            Rect viewport = new Rect(inner.x, inner.y, inner.width, inner.height);
            var hangars = universe.FleetDrones.HangarsOf(node.Subject).OrderBy(h => h.parent.thingIDNumber).ToList();
            float width = viewport.width - 16f;
            var hangarLabels = hangars.Select(h => h.parent.LabelCap + " " + h.parent.Position + "\n" + h.CompInspectStringExtra()).ToList();
            Rect view = new Rect(0f, 0f, width, 780f + hangarLabels.Sum(label => Text.CalcHeight(label, width) + 8f));
            Widgets.BeginScrollView(viewport, ref detailScroll, view);
            float y = 0f;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, y, view.width, 32f), node.Facts.Label);
            Text.Font = GameFont.Small;
            y += 38f;
            Widgets.Label(new Rect(0f, y, view.width, 24f), node.IsRoot
                ? "DeltaV_FleetRootNode".Translate()
                : "DeltaV_FleetParentLine".Translate(service.Facts(node.Parent).Label));
            y += 30f;
            bool promote = node.Command.promoteFirstChild;
            Widgets.CheckboxLabeled(new Rect(0f, y, view.width, 28f),
                "DeltaV_FleetPromoteChild".Translate(), ref promote, disabled: !editable);
            if (promote != node.Command.promoteFirstChild)
            {
                node.Command.promoteFirstChild = promote;
                node.Command.Touch();
            }
            y += 30f;
            if (promote)
            {
                var first = service.InDisplayOrder(service.Children(node.Subject).Select(service.Node)).FirstOrDefault();
                Widgets.Label(new Rect(0f, y, view.width, 26f),
                    "DeltaV_FleetSuccessor".Translate(first.Facts.Label ?? "—"));
                y += 30f;
            }
            DrawEnumRow(ref y, view.width, "DeltaV_FleetFollowLayout".Translate(),
                node.Command.followLayout, editable, value =>
                {
                    node.Command.followLayout = value;
                    node.Command.Touch();
                    universe.FleetFormation.Reset();
                    foreach (DriveSubject child in service.Children(node.Subject))
                        universe.Controls.ReconcileOwner(child);
                });
            float labelWidth = Mathf.Min(220f, view.width * .45f);
            Widgets.Label(new Rect(0f, y + 4f, labelWidth, 28f),
                "DeltaV_FleetFollowSpacing".Translate());
            followSpacingBuffer ??= node.Command.followSpacing.ToString("0.##");
            if (editable)
            {
                float spacing = node.Command.followSpacing;
                Widgets.TextFieldNumeric(new Rect(labelWidth + 8f, y,
                    view.width - labelWidth - 8f, 30f), ref spacing, ref followSpacingBuffer,
                    0f, float.MaxValue);
                if (spacing != node.Command.followSpacing)
                {
                    node.Command.followSpacing = spacing;
                    node.Command.Touch();
                    universe.FleetFormation.Reset();
                    foreach (DriveSubject child in service.Children(node.Subject))
                        universe.Controls.ReconcileOwner(child);
                }
            }
            else Widgets.Label(new Rect(labelWidth + 8f, y + 4f,
                view.width - labelWidth - 8f, 28f), node.Command.followSpacing.ToString("0.##"));
            y += 36f;
            if (!node.IsRoot)
                DrawEnumRow(ref y, view.width, "DeltaV_FleetRankPreference".Translate(),
                    node.Command.followRankPreference, editable, value =>
                    {
                        node.Command.followRankPreference = value;
                        node.Command.Touch();
                        universe.FleetFormation.Reset();
                        universe.Controls.ReconcileOwner(node.Subject);
                    });
            FleetBehaviorState state = node.Command.behavior?.State(node.Command.activeStateId);
            Widgets.Label(new Rect(0f, y, view.width, 26f), "DeltaV_FleetActiveState".Translate(
                state?.DisplayName ?? "-"));
            y += 32f;
            if (ShipRegistry.ShipByIdentity(node.Subject) is not ShuttleShip { Hull: CompEscortDrone })
            {
                if (Widgets.ButtonText(new Rect(0f, y, view.width, 32f),
                    "DeltaV_FleetEditBehavior".Translate(), active: editable))
                    Find.WindowStack.Add(new Dialog_FleetBehaviorGraph(node.Subject));
                y += 42f;
            }
            float half = (view.width - 8f) / 2f;
            if (Widgets.ButtonText(new Rect(0f, y, half, 32f), "DeltaV_FleetAddMember".Translate(), active: editable))
                ShowAttachMenu(service, node, visibleNodes);
            if (Widgets.ButtonText(new Rect(half + 8f, y, half, 32f), "DeltaV_FleetReparent".Translate(), active: editable))
                ShowParentMenu(service, node, visibleNodes);
            y += 40f;
            if (!node.IsRoot && Widgets.ButtonText(new Rect(0f, y, view.width, 32f),
                "DeltaV_FleetDetach".Translate(), active: editable))
                Report(service.Detach(node.Facts.Faction, node.Subject));
            y += 42f;
            foreach (var label in hangarLabels)
            {
                float height = Text.CalcHeight(label, width);
                Widgets.Label(new Rect(0f, y, width, height), label);
                y += height + 8f;
            }
            Widgets.EndScrollView();
        }

        private static void DrawEnumRow<T>(ref float y, float width, string label, T current,
            bool editable, Action<T> select) where T : Enum
        {
            float labelWidth = Mathf.Min(220f, width * .45f);
            Widgets.Label(new Rect(0f, y + 4f, labelWidth, 28f), label);
            if (Widgets.ButtonText(new Rect(labelWidth + 8f, y, width - labelWidth - 8f, 30f),
                EnumLabel(current), active: editable))
            {
                Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(T)).Cast<T>()
                    .Select(value => new FloatMenuOption(EnumLabel(value), () => select(value))).ToList()));
            }
            y += 36f;
        }

        private static string EnumLabel<T>(T value) where T : Enum
        {
            string key = "DeltaV_FleetEnum_" + value;
            return key.CanTranslate() ? key.Translate().ToString() : value.ToString();
        }

        private static void ShowAttachMenu(FleetCommandService service, FleetNodeView parent,
            IEnumerable<FleetNodeView> visibleNodes)
        {
            List<FloatMenuOption> options = visibleNodes
                .Where(node => node.Subject != parent.Subject && node.Facts.Faction == parent.Facts.Faction)
                .Select(node => new FloatMenuOption(node.Facts.Label,
                    () => Report(service.Reparent(parent.Facts.Faction, node.Subject, parent.Subject))))
                .ToList();
            if (options.Count == 0) options.Add(new FloatMenuOption("DeltaV_FleetNoAvailableMember".Translate(), null));
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void ShowParentMenu(FleetCommandService service, FleetNodeView child,
            IEnumerable<FleetNodeView> visibleNodes)
        {
            List<FloatMenuOption> options = visibleNodes
                .Where(node => node.Subject != child.Subject && node.Facts.Faction == child.Facts.Faction)
                .Select(node => new FloatMenuOption(node.Facts.Label,
                    () => Report(service.Reparent(child.Facts.Faction, child.Subject, node.Subject))))
                .ToList();
            if (options.Count == 0) options.Add(new FloatMenuOption("DeltaV_FleetNoAvailableMember".Translate(), null));
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void Report(AcceptanceReport report)
        {
            if (!report.Accepted && !report.Reason.NullOrEmpty())
                Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
        }
    }
}
