using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class Dialog_FleetBehaviorGraph : Window
    {
        private readonly DriveSubject subject;
        private readonly CompDroneHangar hangar;
        private readonly DriveSubjectKind kind;
        private FleetBehaviorGraph draft;
        private string draftName;
        private string selectedStateId;
        private Vector2 stateScroll, editorScroll;

        private sealed class ConditionRow
        {
            internal FleetBehaviorCondition Node;
            internal FleetBehaviorCondition Parent;
            internal int Depth;
        }

        public override Vector2 InitialSize => new Vector2(1100f, 760f);

        public Dialog_FleetBehaviorGraph(DriveSubject subject)
            : this(subject.kind, Current.Game?.GetComponent<UniverseManager>()?.Fleets.StateFor(subject)?.behavior)
        {
            this.subject = subject;
        }

        internal Dialog_FleetBehaviorGraph(CompDroneHangar hangar)
            : this(DriveSubjectKind.Shuttle, hangar.Policy.Graph) => this.hangar = hangar;

        private Dialog_FleetBehaviorGraph(DriveSubjectKind kind, FleetBehaviorGraph graph)
        {
            this.kind = kind;
            draft = graph?.Clone() ?? FleetBehaviorGraph.SingleFollowLeader();
            draftName = draft.State(draft.InitialStateId)?.DisplayName ?? "FleetBehavior";
            selectedStateId = draft.InitialStateId;
            forcePause = true;
            absorbInputAroundWindow = true;
            doCloseX = true;
            closeOnAccept = false;
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, rect.width, 34f), "DeltaV_FleetBehaviorEditorTitle".Translate());
            Text.Font = GameFont.Small;
            float top = 40f;
            float leftWidth = 280f;
            DrawStates(new Rect(0f, top, leftWidth, rect.height - top - 44f));
            DrawEditor(new Rect(leftWidth + 8f, top, rect.width - leftWidth - 8f, rect.height - top - 44f));
            if (Widgets.ButtonText(new Rect(rect.width - 200f, rect.height - 36f, 96f, 32f),
                "CancelButton".Translate())) Close();
            if (Widgets.ButtonText(new Rect(rect.width - 98f, rect.height - 36f, 96f, 32f),
                "DeltaV_FleetApply".Translate())) Apply();
        }

        private void DrawStates(Rect rect)
        {
            Widgets.DrawMenuSection(rect);
            Rect inner = rect.ContractedBy(8f);
            float half = (inner.width - 6f) / 2f;
            if (Widgets.ButtonText(new Rect(inner.x, inner.y, half, 30f),
                "DeltaV_FleetGraphLoad".Translate())) ShowGraphs();
            if (Widgets.ButtonText(new Rect(inner.x + half + 6f, inner.y, half, 30f),
                "DeltaV_FleetGraphExport".Translate())) ExportGraph();
            if (Widgets.ButtonText(new Rect(inner.x, inner.y + 34f, half, 30f),
                "DeltaV_FleetGraphCopy".Translate())) CopyGraph();
            if (Widgets.ButtonText(new Rect(inner.x + half + 6f, inner.y + 34f, half, 30f),
                "DeltaV_FleetGraphPaste".Translate())) PasteGraph();
            Rect viewport = new Rect(inner.x, inner.y + 72f, inner.width, inner.height - 116f);
            Rect view = new Rect(0f, 0f, viewport.width - 16f,
                Mathf.Max(viewport.height, draft.states.Count * 38f));
            Widgets.BeginScrollView(viewport, ref stateScroll, view);
            for (int i = 0; i < draft.states.Count; i++)
            {
                FleetBehaviorState state = draft.states[i];
                Rect row = new Rect(0f, i * 38f, view.width, 34f);
                if (state.id == selectedStateId) Widgets.DrawHighlightSelected(row);
                else if (Mouse.IsOver(row)) Widgets.DrawHighlight(row);
                if (Widgets.ButtonInvisible(row)) selectedStateId = state.id;
                string initial = draft.initialStateId == state.id ? "★ " : string.Empty;
                Widgets.Label(row.ContractedBy(5f), initial + StateLabel(state));
            }
            Widgets.EndScrollView();
            if (Widgets.ButtonText(new Rect(inner.x, inner.yMax - 36f, half, 32f),
                "DeltaV_FleetAddState".Translate())) AddState();
            if (Widgets.ButtonText(new Rect(inner.x + half + 6f, inner.yMax - 36f, half, 32f),
                "DeltaV_FleetRemoveState".Translate(), active: draft.states.Count > 1)) RemoveState();
        }

        private void DrawEditor(Rect rect)
        {
            Widgets.DrawMenuSection(rect);
            FleetBehaviorState state = draft.State(selectedStateId) ?? draft.states.FirstOrDefault();
            if (state == null) return;
            Rect viewport = rect.ContractedBy(8f);
            float contentHeight = 620f;
            foreach (FleetBehaviorTransition transition in state.transitions)
                contentHeight += 84f + ConditionRows(transition.condition).Sum(ConditionRowHeight);
            Rect view = new Rect(0f, 0f, viewport.width - 16f,
                Mathf.Max(viewport.height, contentHeight));
            Widgets.BeginScrollView(viewport, ref editorScroll, view);
            float y = 0f;
            Widgets.Label(new Rect(0f, y, 90f, 28f), "DeltaV_FleetStateName".Translate());
            state.label = Widgets.TextField(new Rect(96f, y, view.width - 96f, 28f), state.DisplayName);
            y += 36f;
            if (Widgets.ButtonText(new Rect(0f, y, 180f, 30f), "DeltaV_FleetSetInitial".Translate()))
                draft.initialStateId = state.id;
            y += 40f;
            DrawBehaviorEnum(ref y, view.width, "DeltaV_FleetMovement".Translate(),
                state.config.movement, value => state.config.movement = value,
                state.config.movementTarget, state.config.movement is FleetMovementMode.FollowTarget
                    or FleetMovementMode.SeekNearestMatchingTarget);
            if (state.config.movement == FleetMovementMode.SeekNearestMatchingTarget)
                DrawDistance(ref y, view.width, "DeltaV_FleetMovementDistance".Translate(),
                    ref state.config.movementTargetDistance);
            DrawBehaviorEnum(ref y, view.width, "DeltaV_FleetCollection".Translate(),
                state.config.collection, value => state.config.collection = value,
                state.config.collectionTarget,
                state.config.collection == FleetCollectionMode.CollectMatchingCargo);
            if (state.config.collection == FleetCollectionMode.CollectMatchingCargo)
                DrawDistance(ref y, view.width, "DeltaV_FleetCollectionDistance".Translate(),
                    ref state.config.collectionTargetDistance);
            DrawBehaviorEnum(ref y, view.width, "DeltaV_FleetHostileResponse".Translate(),
                state.config.hostileResponse, value => state.config.hostileResponse = value,
                state.config.hostileTarget, state.config.hostileResponse
                    is FleetHostileResponse.CoordinateWithLeader or FleetHostileResponse.DockToTarget);
            if (state.config.hostileResponse == FleetHostileResponse.CoordinateWithLeader)
                DrawDistance(ref y, view.width, "DeltaV_FleetHostileDistance".Translate(),
                    ref state.config.hostileTargetDistance);            if (state.config.hostileResponse == FleetHostileResponse.Flee)
            {
                float autoFlee = (DeltaVMod.CurrentSettings?.poiActiveRadius ?? 300f) + 100f;
                DrawDistance(ref y, view.width, "DeltaV_FleetFleeDistance".Translate(),
                    ref state.config.fleeTriggerDistance,
                    "DeltaV_FleetFleeDistanceTip".Translate(autoFlee.ToString("0.##")));
            }
            DrawBehaviorEnum(ref y, view.width, "DeltaV_FleetDocking".Translate(),
                state.config.docking, value => state.config.docking = value,
                state.config.dockingTarget,
                state.config.docking == FleetDockingMode.DockImmediately);
            DrawEnum(ref y, view.width, "DeltaV_FleetLaunch".Translate(), state.config.launch,
                value => state.config.launch = value);
            if (state.config.movement == FleetMovementMode.SeekNearestMatchingTarget)
            {
                if (Widgets.ButtonText(new Rect(0f, y, view.width, 30f),
                    "DeltaV_FleetEditObjectFilter".Translate()))
                    Find.WindowStack.Add(new Dialog_FleetObjectFilter(state.config.objectFilter));
                y += 36f;
            }
            if (state.config.collection == FleetCollectionMode.CollectMatchingCargo)
            {
                if (Widgets.ButtonText(new Rect(0f, y, view.width, 30f),
                    "DeltaV_FleetEditCargoFilter".Translate()))
                    Find.WindowStack.Add(new Dialog_FleetCargoFilter(state.config.cargoFilter));
                y += 36f;
            }
            Widgets.Label(new Rect(0f, y, view.width, 28f), "DeltaV_FleetTransitions".Translate());
            y += 30f;
            for (int i = 0; i < state.transitions.Count; i++)
                DrawTransition(state, state.transitions[i], i, ref y, view.width);
            if (Widgets.ButtonText(new Rect(0f, y, 190f, 30f), "DeltaV_FleetAddTransition".Translate()))
                state.transitions.Add(new FleetBehaviorTransition
                {
                    targetStateId = draft.states.FirstOrDefault(candidate => candidate != state)?.id ?? state.id,
                    condition = new FleetBehaviorCondition { kind = FleetConditionKind.TargetReleased }
                });
            y += 38f;
            AcceptanceReport validation = ValidateDraft();
            if (!validation.Accepted)
            {
                GUI.color = Color.red;
                Widgets.Label(new Rect(0f, y, view.width, 52f), validation.Reason);
                GUI.color = Color.white;
            }
            Widgets.EndScrollView();
        }

        private void DrawTransition(FleetBehaviorState state, FleetBehaviorTransition transition,
            int index, ref float y, float width)
        {
            transition.condition ??= FleetBehaviorCondition.AlwaysFalse();
            List<ConditionRow> rows = ConditionRows(transition.condition);
            float height = 76f + rows.Sum(ConditionRowHeight);
            Rect box = new Rect(0f, y, width, height);
            Widgets.DrawBoxSolid(box, new Color(.15f, .15f, .15f, .5f));
            Widgets.Label(new Rect(8f, y + 6f, 40f, 26f), $"#{index + 1}");
            Widgets.Label(new Rect(50f, y + 6f, width - 252f, 26f),
                "DeltaV_FleetTransitionIf".Translate());
            if (Widgets.ButtonText(new Rect(width - 194f, y + 4f, 50f, 28f), "↑",
                active: index > 0))
            {
                state.transitions.RemoveAt(index);
                state.transitions.Insert(index - 1, transition);
                return;
            }
            if (Widgets.ButtonText(new Rect(width - 140f, y + 4f, 50f, 28f), "↓",
                active: index < state.transitions.Count - 1))
            {
                state.transitions.RemoveAt(index);
                state.transitions.Insert(index + 1, transition);
                return;
            }
            if (Widgets.ButtonText(new Rect(width - 86f, y + 4f, 78f, 28f),
                "Delete".Translate()))
            {
                state.transitions.RemoveAt(index);
                return;
            }
            float conditionY = y + 38f;
            DrawConditionTree(transition, rows, ref conditionY, width);
            Widgets.Label(new Rect(14f, conditionY + 3f, 180f, 28f),
                "DeltaV_FleetTransitionThen".Translate());
            string target = StateLabel(draft.State(transition.targetStateId));
            if (Widgets.ButtonText(new Rect(200f, conditionY + 3f, width - 214f, 28f), target))
                Find.WindowStack.Add(new FloatMenu(draft.states.Select(candidate =>
                    new FloatMenuOption(StateLabel(candidate),
                        () => transition.targetStateId = candidate.id)).ToList()));
            y += height + 8f;
        }

        private void DrawConditionTree(FleetBehaviorTransition transition, List<ConditionRow> rows,
            ref float y, float width)
        {
            foreach (ConditionRow row in rows)
            {
                FleetBehaviorCondition condition = row.Node;
                float height = ConditionRowHeight(row);
                Rect background = new Rect(8f, y, width - 16f, height - 4f);
                Widgets.DrawBoxSolid(background, row.Depth % 2 == 0
                    ? new Color(.09f, .09f, .09f, .7f) : new Color(.12f, .12f, .12f, .7f));
                float indent = Mathf.Min(row.Depth * 18f, 180f);
                float x = 14f + indent;
                float available = width - x - 14f;
                if (Widgets.ButtonText(new Rect(x, y + 3f, 160f, 28f), EnumLabel(condition.kind)))
                    ShowConditionKindMenu(condition);
                if (condition.Composite)
                {
                    if (Widgets.ButtonText(new Rect(x + 166f, y + 3f, 150f, 28f),
                        "DeltaV_FleetConditionAddChild".Translate()))
                        condition.children.Add(new FleetBehaviorCondition
                            { kind = FleetConditionKind.TargetReleased });
                }
                else if (condition.kind == FleetConditionKind.WeaponStatus)
                    DrawWeaponStatus(x, y, condition);
                else if (condition.kind != FleetConditionKind.Never)
                {
                    DrawTargetSelector(new Rect(x + 166f, y + 3f, 166f, 28f), condition.target);
                    if (condition.target.kind == FleetTargetSelectorKind.SpecificSpaceObject)
                    {
                        Rect targetRect = new Rect(x + 338f, y + 3f,
                            Mathf.Max(80f, available - 426f), 28f);
                        DrawSpecificObject(targetRect, condition.target);
                    }
                }
                if (row.Parent != null && Widgets.ButtonText(
                    new Rect(width - 82f, y + 3f, 68f, 28f), "Delete".Translate()))
                {
                    row.Parent.children.Remove(condition);
                    y += height;
                    continue;
                }
                if (condition.kind is FleetConditionKind.CargoAbove or FleetConditionKind.CargoBelow)
                {
                    float second = y + 37f;
                    DrawEnumButton(new Rect(x, second, 150f, 28f), condition.cargoMetric,
                        value => condition.cargoMetric = value);
                    string threshold = condition.threshold.ToString("0.##");
                    Widgets.TextFieldNumeric(new Rect(x + 156f, second, 110f, 28f),
                        ref condition.threshold, ref threshold, 0f, 100000000f);
                    if (Widgets.ButtonText(new Rect(x + 272f, second,
                        Mathf.Max(120f, available - 272f), 28f),
                        "DeltaV_FleetEditCargoFilter".Translate()))
                        Find.WindowStack.Add(new Dialog_FleetCargoFilter(condition.cargoFilter));
                }
                y += height;
            }
        }

        private static List<ConditionRow> ConditionRows(FleetBehaviorCondition root)
        {
            root ??= FleetBehaviorCondition.AlwaysFalse();
            var result = new List<ConditionRow>();
            var seen = new HashSet<FleetBehaviorCondition>();
            var stack = new Stack<ConditionRow>();
            stack.Push(new ConditionRow { Node = root });
            while (stack.Count > 0)
            {
                ConditionRow row = stack.Pop();
                if (row.Node == null || !seen.Add(row.Node)) continue;
                result.Add(row);
                if (!row.Node.Composite || row.Node.children == null) continue;
                for (int i = row.Node.children.Count - 1; i >= 0; i--)
                    stack.Push(new ConditionRow { Node = row.Node.children[i], Parent = row.Node,
                        Depth = row.Depth + 1 });
            }
            return result;
        }

        private static float ConditionRowHeight(ConditionRow row) =>
            row.Node?.kind == FleetConditionKind.WeaponStatus ? 108f :
            row.Node?.kind is FleetConditionKind.CargoAbove or FleetConditionKind.CargoBelow ? 72f : 36f;

        private void DrawWeaponStatus(float x, float y, FleetBehaviorCondition condition)
        {
            string GroupLabel(SpaceWeaponSalvoSet set, int group) =>
                "DeltaV_WeaponGroupEntry".Translate(("DeltaV_WeaponSet" + set).Translate(), group.ToString());
            if (Widgets.ButtonText(new Rect(x + 166f, y + 3f, 150f, 28f),
                GroupLabel(condition.weaponSet, condition.weaponGroup)))
            {
                var options = new List<FloatMenuOption>();
                foreach (SpaceWeaponSalvoSet set in Enum.GetValues(typeof(SpaceWeaponSalvoSet)))
                    for (int i = 1; i <= 6; i++)
                    {
                        int group = i;
                        options.Add(new FloatMenuOption(GroupLabel(set, group), () =>
                        {
                            condition.weaponSet = set;
                            condition.weaponGroup = group;
                        }));
                    }
                Find.WindowStack.Add(new FloatMenu(options));
            }
            float row = y + 37f;
            Widgets.Label(new Rect(x, row, 110f, 28f), "DeltaV_FleetReservePrefix".Translate());
            DrawInteger(new Rect(x + 110f, row, 54f, 28f), ref condition.rounds, 1, int.MaxValue);
            Widgets.Label(new Rect(x + 170f, row, 115f, 28f), "DeltaV_FleetReserveSuffix".Translate());
            DrawRatio(x + 288f, row, condition.reserveRule, rule => condition.reserveRule = rule,
                ref condition.reservePercent);
            row += 34f;
            string ready = "DeltaV_FleetCanShoot", unable = "DeltaV_FleetCannotShoot";
            if (Widgets.ButtonText(new Rect(x, row, 282f, 28f), (condition.countUnable ? unable : ready).Translate()))
                Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption>
                {
                    new FloatMenuOption(ready.Translate(), () => condition.countUnable = false),
                    new FloatMenuOption(unable.Translate(), () => condition.countUnable = true)
                }));
            DrawRatio(x + 288f, row, condition.readyRule, rule => condition.readyRule = rule,
                ref condition.readyPercent);
        }

        private void DrawRatio(float x, float y, FleetRatioRule rule, Action<FleetRatioRule> set, ref int percent)
        {
            DrawEnumButton(new Rect(x, y, 112f, 28f), rule, set);
            if (rule == FleetRatioRule.Unrestricted) return;
            DrawInteger(new Rect(x + 118f, y, 54f, 28f), ref percent, 0, 100);
            Widgets.Label(new Rect(x + 176f, y, 24f, 28f), "%");
        }

        private static void DrawInteger(Rect rect, ref int value, int min, int max)
        {
            string buffer = value.ToString();
            Widgets.TextFieldNumeric(rect, ref value, ref buffer, min, max);
        }

        private static void ShowConditionKindMenu(FleetBehaviorCondition condition)
        {
            Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(FleetConditionKind))
                .Cast<FleetConditionKind>().Select(value => new FloatMenuOption(EnumLabel(value), () =>
                {
                    condition.kind = value;
                    if (condition.Composite)
                    {
                        condition.children ??= new List<FleetBehaviorCondition>();
                        if (condition.children.Count == 0)
                            condition.children.Add(new FleetBehaviorCondition
                                { kind = FleetConditionKind.TargetReleased });
                    }
                    else condition.children?.Clear();
                })).ToList()));
        }

        private void DrawEnum<T>(ref float y, float width, string label, T current, Action<T> set)
            where T : Enum
        {
            Widgets.Label(new Rect(0f, y, 220f, 28f), label);
            DrawEnumButton(new Rect(226f, y, width - 226f, 28f), current, set);
            y += 34f;
        }

        private void DrawBehaviorEnum<T>(ref float y, float width, string label, T current,
            Action<T> set, FleetTargetSelector target, bool usesTarget) where T : Enum
        {
            Widgets.Label(new Rect(0f, y, 220f, 28f), label);
            Rect value = new Rect(226f, y, width - 226f, 28f);
            if (!usesTarget)
            {
                DrawEnumButton(value, current, set);
                y += 34f;
                return;
            }
            float behaviorWidth = Mathf.Max(150f, (value.width - 6f) * .52f);
            DrawEnumButton(new Rect(value.x, value.y, behaviorWidth, value.height), current, set);
            Rect targetRect = new Rect(value.x + behaviorWidth + 6f, value.y,
                value.width - behaviorWidth - 6f, value.height);
            if (target.kind == FleetTargetSelectorKind.SpecificSpaceObject)
            {
                float selectorWidth = Mathf.Min(165f, targetRect.width * .43f);
                DrawTargetSelector(new Rect(targetRect.x, targetRect.y, selectorWidth,
                    targetRect.height), target);
                DrawSpecificObject(new Rect(targetRect.x + selectorWidth + 6f, targetRect.y,
                    targetRect.width - selectorWidth - 6f, targetRect.height), target);
            }
            else DrawTargetSelector(targetRect, target);
            y += 34f;
        }

        private static void DrawDistance(ref float y, float width, string label, ref float value,
            string tip = null)
        {
            Rect labelRect = new Rect(0f, y, 220f, 28f);
            Widgets.Label(labelRect, label);
            string buffer = value.ToString("0.##");
            Rect fieldRect = new Rect(226f, y, 120f, 28f);
            Widgets.TextFieldNumeric(fieldRect, ref value, ref buffer, 0f, float.MaxValue);
            if (!tip.NullOrEmpty())
            {
                TooltipHandler.TipRegion(labelRect, tip);
                TooltipHandler.TipRegion(fieldRect, tip);
            }
            y += 34f;
        }

        private void DrawTargetRow(ref float y, float width, string label,
            FleetTargetSelector target)
        {
            target ??= new FleetTargetSelector();
            Widgets.Label(new Rect(0f, y, 220f, 28f), label);
            Rect value = new Rect(226f, y, width - 226f, 28f);
            if (target.kind == FleetTargetSelectorKind.SpecificSpaceObject)
            {
                float selectorWidth = Mathf.Min(210f, value.width * .42f);
                DrawTargetSelector(new Rect(value.x, value.y, selectorWidth, value.height), target);
                DrawSpecificObject(new Rect(value.x + selectorWidth + 6f, value.y,
                    value.width - selectorWidth - 6f, value.height), target);
            }
            else DrawTargetSelector(value, target);
            y += 34f;
        }

        private void DrawEnumButton<T>(Rect rect, T current, Action<T> set) where T : Enum
        {
            if (!Widgets.ButtonText(rect, EnumLabel(current))) return;
            Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(T)).Cast<T>()
                .Where(value => FleetBehaviorGraph.Supports(kind, value))
                .Select(value => new FloatMenuOption(EnumLabel(value), () => set(value))).ToList()));
        }

        private static string EnumLabel<T>(T value) where T : Enum
        {
            string key = "DeltaV_FleetEnum_" + value;
            return key.CanTranslate() ? key.Translate().ToString() : value.ToString();
        }

        private void DrawTargetSelector(Rect rect, FleetTargetSelector target)
        {
            target ??= new FleetTargetSelector();
            DrawEnumButton(rect, target.kind, value => target.kind = value);
        }

        private static void DrawSpecificObject(Rect rect, FleetTargetSelector target)
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            SpaceObject selected = universe?.ObjectById(target.objectId);
            if (!Widgets.ButtonText(rect, selected?.label ?? "DeltaV_FleetSpecificTargetMissing".Translate()))
                return;
            List<FloatMenuOption> options = universe?.objects
                .Where(candidate => candidate != null && !candidate.IsTransient)
                .OrderBy(candidate => candidate.label)
                .Select(candidate => new FloatMenuOption(candidate.label,
                    () => target.objectId = candidate.objectId)).ToList() ?? new List<FloatMenuOption>();
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static string StateLabel(FleetBehaviorState state)
            => state?.DisplayName ?? "-";

        private void AddState()
        {
            string id = "state_" + Guid.NewGuid().ToString("N");
            draft.states.Add(new FleetBehaviorState
                { id = id, label = "DeltaV_FleetNewState".Translate() });
            selectedStateId = id;
        }

        private void RemoveState()
        {
            FleetBehaviorState state = draft.State(selectedStateId);
            if (state == null || draft.states.Count <= 1) return;
            draft.states.Remove(state);
            foreach (FleetBehaviorState other in draft.states)
                other.transitions.RemoveAll(edge => edge.targetStateId == state.id);
            if (draft.initialStateId == state.id) draft.initialStateId = draft.states[0].id;
            selectedStateId = draft.states[0].id;
        }

        private void ShowGraphs()
        {
            Dialog_DeltaVResourceSelector.OpenSingle("DeltaV_FleetGraphLoadTitle".Translate(),
                string.Empty, FleetBehaviorGraphFile.ListFiles, LoadGraph,
                logName: "fleet behavior graph");
        }

        private void LoadGraph(string relativePath)
        {
            try { AdoptDocument(FleetBehaviorGraphFile.LoadRelative(relativePath)); }
            catch (Exception ex)
            {
                Log.Warning($"[DeltaV] Failed to load fleet behavior graph '{relativePath}': {ex}");
                Messages.Message("DeltaV_FleetGraphLoadFailed".Translate(ex.Message),
                    MessageTypeDefOf.RejectInput, false);
            }
        }

        private void ExportGraph()
        {
            AcceptanceReport validation = ValidateDraft();
            if (!validation.Accepted)
            {
                Messages.Message(validation.Reason, MessageTypeDefOf.RejectInput, false);
                return;
            }
            try
            {
                string path = FleetBehaviorGraphFile.Export(draft, draftName);
                Messages.Message("DeltaV_FleetGraphExported".Translate(path),
                    MessageTypeDefOf.PositiveEvent, false);
            }
            catch (Exception ex)
            {
                Log.Warning($"[DeltaV] Failed to export fleet behavior graph: {ex}");
                Messages.Message("DeltaV_FleetGraphExportFailed".Translate(ex.Message),
                    MessageTypeDefOf.RejectInput, false);
            }
        }

        private void CopyGraph()
        {
            AcceptanceReport validation = ValidateDraft();
            if (!validation.Accepted)
            {
                Messages.Message(validation.Reason, MessageTypeDefOf.RejectInput, false);
                return;
            }
            try
            {
                GUIUtility.systemCopyBuffer = FleetBehaviorGraphFile.Copy(draft, draftName);
                Messages.Message("DeltaV_FleetGraphCopied".Translate(),
                    MessageTypeDefOf.PositiveEvent, false);
            }
            catch (Exception ex)
            {
                Log.Warning($"[DeltaV] Failed to copy fleet behavior graph: {ex}");
                Messages.Message("DeltaV_FleetGraphCopyFailed".Translate(ex.Message),
                    MessageTypeDefOf.RejectInput, false);
            }
        }

        private void PasteGraph()
        {
            try { AdoptDocument(FleetBehaviorGraphFile.Paste(GUIUtility.systemCopyBuffer)); }
            catch (Exception ex)
            {
                Log.Warning($"[DeltaV] Failed to paste fleet behavior graph: {ex}");
                Messages.Message("DeltaV_FleetGraphPasteFailed".Translate(ex.Message),
                    MessageTypeDefOf.RejectInput, false);
            }
        }

        private void AdoptDocument(FleetBehaviorGraphDocument document)
        {
            FleetBehaviorGraph candidate = document.graph.Clone();
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            int repaired = candidate.NormalizeMissingReferences(universe);
            AcceptanceReport validation = candidate.ValidateFor(kind);
            if (!validation.Accepted) throw new InvalidDataException(validation.Reason);
            draft = candidate;
            draftName = document.DisplayName;
            selectedStateId = draft.InitialStateId;
            if (repaired > 0)
                Messages.Message("DeltaV_FleetGraphReferencesRepaired".Translate(repaired),
                    MessageTypeDefOf.NeutralEvent, false);
        }

        private void Apply()
        {
            AcceptanceReport validation = ValidateDraft();
            if (!validation.Accepted)
            {
                Messages.Message(validation.Reason, MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (hangar != null)
            {
                if (hangar.parent.Destroyed || hangar.parent.Faction != Faction.OfPlayer) return;
                hangar.ApplyBehavior(draft);
            }
            else
            {
                UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
                FleetCommandState command = universe?.Fleets.StateFor(subject);
                if (command == null) return;
                FleetCommandService.InstallPolicy(command, draft);
                universe.Controls.ReconcileOwner(subject);
            }
            Close();
        }

        private AcceptanceReport ValidateDraft()
        {
            UniverseManager universe = Current.Game?.GetComponent<UniverseManager>();
            draft.NormalizeMissingReferences(universe);
            return draft.ValidateFor(kind);
        }
    }

    internal sealed class Dialog_FleetObjectFilter : Window
    {
        private readonly SpaceObjectFilter filter;
        private Vector2 scroll;
        private static readonly string[] Types =
        { "FoundationShip", "IntegratedShip", "Natural", "Wreck", "POI", "Scattered", "Other" };

        internal Dialog_FleetObjectFilter(SpaceObjectFilter filter)
        {
            this.filter = filter ?? throw new ArgumentNullException(nameof(filter));
            optionalTitle = "DeltaV_FleetObjectFilterTitle".Translate();
            doCloseX = true;
            closeOnClickedOutside = true;
            absorbInputAroundWindow = true;
        }

        public override Vector2 InitialSize => new Vector2(680f, 650f);

        public override void DoWindowContents(Rect rect)
        {
            Rect viewport = new Rect(0f, 0f, rect.width, rect.height);
            Rect view = new Rect(0f, 0f, rect.width - 18f, 680f);
            Widgets.BeginScrollView(viewport, ref scroll, view);
            float y = 0f;
            Header(ref y, view.width, "DeltaV_FleetObjectTypes");
            foreach (string type in Types)
            {
                bool enabled = filter.types == null || filter.types.Count == 0 || filter.types.Contains(type);
                bool previous = enabled;
                string typeKey = "DeltaV_NavType" + type;
                Widgets.CheckboxLabeled(new Rect(0f, y, view.width, 28f),
                    typeKey.CanTranslate() ? typeKey.Translate() : ("DeltaV_FleetObjectType" + type).Translate(),
                    ref enabled);
                if (enabled != previous)
                {
                    filter.types ??= new List<string>();
                    if (previous && filter.types.Count == 0) filter.types.AddRange(Types);
                    if (enabled) { if (!filter.types.Contains(type)) filter.types.Add(type); }
                    else filter.types.Remove(type);
                    if (filter.types.Count == Types.Length) filter.types.Clear();
                }
                y += 30f;
            }
            Header(ref y, view.width, "DeltaV_NavFilterRelations");
            filter.relations = (GlobeRelation)DrawFlags(ref y, view.width,
                typeof(GlobeRelation), (int)filter.relations);
            Header(ref y, view.width, "DeltaV_NavFilterArmament");
            filter.armament = (GlobeArmament)DrawFlags(ref y, view.width,
                typeof(GlobeArmament), (int)filter.armament);
            y += 6f;
            Widgets.CheckboxLabeled(new Rect(0f, y, view.width, 28f),
                "DeltaV_FleetObjectAllowSelf".Translate(), ref filter.allowSelf);
            Widgets.EndScrollView();
        }

        private static void Header(ref float y, float width, string key)
        {
            y += 8f;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, y, width, 30f), key.Translate());
            Text.Font = GameFont.Small;
            y += 34f;
        }

        private static int DrawFlags(ref float y, float width, Type type, int mask)
        {
            foreach (object value in Enum.GetValues(type))
            {
                string name = value.ToString();
                if (name == "All") continue;
                int flag = Convert.ToInt32(value);
                bool enabled = (mask & flag) != 0;
                Widgets.CheckboxLabeled(new Rect(0f, y, width, 28f),
                    ("DeltaV_Nav" + type.Name + name).Translate(), ref enabled);
                mask = enabled ? mask | flag : mask & ~flag;
                y += 30f;
            }
            return mask;
        }
    }

    internal sealed class Dialog_FleetCargoFilter : Window
    {
        private readonly SpaceCargoFilter filter;
        private readonly ThingFilterUI.UIState filterState = new ThingFilterUI.UIState();

        internal Dialog_FleetCargoFilter(SpaceCargoFilter filter)
        {
            this.filter = filter ?? throw new ArgumentNullException(nameof(filter));
            optionalTitle = "DeltaV_FleetCargoFilterTitle".Translate();
            doCloseX = true;
            absorbInputAroundWindow = true;
        }

        public override Vector2 InitialSize => new Vector2(720f, 780f);

        public override void DoWindowContents(Rect rect)
        {
            bool living = filter.collectLiving;
            Widgets.CheckboxLabeled(new Rect(0f, 0f, rect.width, 28f),
                "DeltaV_TractorLiving".Translate(), ref living);
            filter.collectLiving = living;
            for (int kind = 0; kind < 3; kind++)
                Widgets.Label(new Rect(165f + kind * 130f, 34f, 125f, 26f),
                    ("DeltaV_TractorKind" + kind).Translate());
            for (int relation = 0; relation < 4; relation++)
            {
                float y = 64f + relation * 34f;
                Widgets.Label(new Rect(0f, y, 155f, 28f),
                    ("DeltaV_TractorRelation" + relation).Translate());
                for (int kind = 0; kind < 3; kind++)
                {
                    int bit = 1 << (relation * 3 + kind);
                    bool enabled = (filter.pawnMask & bit) != 0;
                    bool previous = enabled;
                    Widgets.Checkbox(new Vector2(188f + kind * 130f, y), ref enabled);
                    if (enabled != previous)
                        filter.pawnMask = enabled ? filter.pawnMask | bit : filter.pawnMask & ~bit;
                }
            }
            float top = 208f;
            Widgets.Label(new Rect(0f, top, rect.width, 28f),
                "DeltaV_FleetCargoItems".Translate());
            ThingFilterUI.DoThingFilterConfigWindow(
                new Rect(0f, top + 30f, rect.width, rect.height - top - 30f),
                filterState, filter.GetStoreSettings().filter,
                filter.GetParentStoreSettings().filter, 8);
        }
    }
}
