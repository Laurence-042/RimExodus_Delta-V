using System;
using System.Collections.Generic;
using System.Linq;
using Verse;

namespace DeltaV
{
    public enum FleetConditionKind : byte
    {
        Never,
        All,
        Any,
        TargetReleased,
        TargetRecalled,
        TargetHostileDetected,
        TargetDangerCleared,
        CargoAbove,
        CargoBelow,
        TargetLaunchRequested,
        TargetDocked
    }

    /// <summary>
    /// A condition owns its notification state. Composite nodes have no business-event
    /// subscription; signal consumers update all matching leaves before evaluating the root.
    /// </summary>
    public sealed class FleetBehaviorCondition : IExposable
    {
        public FleetConditionKind kind;
        public FleetTargetSelector target = new FleetTargetSelector();
        public FleetCargoMetric cargoMetric = FleetCargoMetric.CapacityRatio;
        public SpaceCargoFilter cargoFilter = new SpaceCargoFilter();
        public float threshold;
        public List<FleetBehaviorCondition> children = new List<FleetBehaviorCondition>();

        [NonSerialized] private bool current;
        [NonSerialized] private long pulseEventId;

        internal bool Composite => kind == FleetConditionKind.All || kind == FleetConditionKind.Any;
        internal bool Pulse => EventKind.HasValue && EventKind != FleetEventKind.CargoChanged;

        internal IEnumerable<FleetBehaviorCondition> Traverse()
        {
            var stack = new Stack<FleetBehaviorCondition>();
            var seen = new HashSet<FleetBehaviorCondition>();
            stack.Push(this);
            while (stack.Count > 0)
            {
                FleetBehaviorCondition next = stack.Pop();
                if (next == null || !seen.Add(next)) continue;
                yield return next;
                if (next.children == null) continue;
                for (int i = next.children.Count - 1; i >= 0; i--) stack.Push(next.children[i]);
            }
        }

        public AcceptanceReport Validate()
        {
            var visiting = new HashSet<FleetBehaviorCondition>();
            var completed = new HashSet<FleetBehaviorCondition>();
            var stack = new Stack<(FleetBehaviorCondition node, bool exit)>();
            stack.Push((this, false));
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                if (entry.node == null) return "DeltaV_FleetConditionMissing".Translate();
                if (entry.exit)
                {
                    visiting.Remove(entry.node); completed.Add(entry.node); continue;
                }
                if (completed.Contains(entry.node)) continue;
                if (!visiting.Add(entry.node)) return "DeltaV_FleetConditionReferenceCycle".Translate();
                stack.Push((entry.node, true));
                if (!entry.node.Composite) continue;
                if (entry.node.children == null || entry.node.children.Count == 0)
                    return "DeltaV_FleetConditionCompositeEmpty".Translate();
                for (int i = entry.node.children.Count - 1; i >= 0; i--)
                    stack.Push((entry.node.children[i], false));
            }
            return true;
        }

        internal FleetEventKind? EventKind => kind switch
        {
            FleetConditionKind.TargetReleased => FleetEventKind.ReleaseRequested,
            FleetConditionKind.TargetRecalled => FleetEventKind.RecallRequested,
            FleetConditionKind.TargetHostileDetected => FleetEventKind.HostileDetected,
            FleetConditionKind.TargetDangerCleared => FleetEventKind.DangerCleared,
            FleetConditionKind.TargetLaunchRequested => FleetEventKind.LaunchRequested,
            FleetConditionKind.TargetDocked => FleetEventKind.DockingCompleted,
            FleetConditionKind.CargoAbove or FleetConditionKind.CargoBelow => FleetEventKind.CargoChanged,
            _ => null
        };

        internal void Bind(Func<FleetBehaviorCondition, bool> currentFact)
        {
            current = Pulse ? false : currentFact?.Invoke(this) == true;
            pulseEventId = 0;
        }
        internal bool Receive(in FleetEventEnvelope evt,
            Func<FleetBehaviorCondition, bool> currentFact)
        {
            if (EventKind != evt.kind) return false;
            bool value = Pulse || currentFact?.Invoke(this) == true;
            current = value;
            if (Pulse && value) pulseEventId = evt.eventId;
            return true;
        }
        internal bool Current => current;
        internal bool Evaluate()
        {
            var values = new Dictionary<FleetBehaviorCondition, bool>();
            var scheduled = new HashSet<FleetBehaviorCondition>();
            var stack = new Stack<(FleetBehaviorCondition node, bool exit)>();
            stack.Push((this, false));
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                FleetBehaviorCondition node = entry.node;
                if (node == null) return false;
                if (!entry.exit)
                {
                    if (values.ContainsKey(node)) continue;
                    if (!scheduled.Add(node)) continue;
                    stack.Push((node, true));
                    if (node.Composite && node.children != null)
                        for (int i = node.children.Count - 1; i >= 0; i--)
                            stack.Push((node.children[i], false));
                    continue;
                }
                if (node.kind == FleetConditionKind.Never) values[node] = false;
                else if (node.kind == FleetConditionKind.All)
                    values[node] = node.children != null && node.children.Count > 0
                        && node.children.All(child => child != null && values.TryGetValue(child, out bool value) && value);
                else if (node.kind == FleetConditionKind.Any)
                    values[node] = node.children != null
                        && node.children.Any(child => child != null && values.TryGetValue(child, out bool value) && value);
                else values[node] = node.current;
            }
            return values.TryGetValue(this, out bool result) && result;
        }
        internal void FinishSignal(long eventId)
        {
            foreach (FleetBehaviorCondition node in Traverse())
                if (node.Pulse && node.pulseEventId == eventId) { node.current = false; node.pulseEventId = 0; }
        }

        public FleetBehaviorCondition Clone()
        {
            FleetBehaviorCondition root = ShallowClone(this);
            var copies = new Dictionary<FleetBehaviorCondition, FleetBehaviorCondition> { [this] = root };
            var pending = new Stack<FleetBehaviorCondition>();
            pending.Push(this);
            while (pending.Count > 0)
            {
                FleetBehaviorCondition source = pending.Pop();
                FleetBehaviorCondition destination = copies[source];
                foreach (FleetBehaviorCondition child in source.children ?? new List<FleetBehaviorCondition>())
                {
                    if (child == null) { destination.children.Add(null); continue; }
                    if (!copies.TryGetValue(child, out FleetBehaviorCondition childCopy))
                    {
                        copies.Add(child, childCopy = ShallowClone(child));
                        pending.Push(child);
                    }
                    destination.children.Add(childCopy);
                }
            }
            return root;
        }

        private static FleetBehaviorCondition ShallowClone(FleetBehaviorCondition source) =>
            new FleetBehaviorCondition
            {
                kind = source.kind,
                cargoMetric = source.cargoMetric,
                threshold = source.threshold,
                target = new FleetTargetSelector
                    { kind = source.target?.kind ?? FleetTargetSelectorKind.Leader,
                        objectId = source.target?.objectId ?? 0 },
                cargoFilter = source.cargoFilter?.Clone() ?? new SpaceCargoFilter()
            };

        public void ExposeData()
        {
            Scribe_Values.Look(ref kind, "kind", FleetConditionKind.Never);
            Scribe_Deep.Look(ref target, "target");
            Scribe_Values.Look(ref cargoMetric, "cargoMetric", FleetCargoMetric.CapacityRatio);
            Scribe_Deep.Look(ref cargoFilter, "cargoFilter");
            Scribe_Values.Look(ref threshold, "threshold");
            Scribe_Collections.Look(ref children, "children", LookMode.Deep);
            target ??= new FleetTargetSelector();
            cargoFilter ??= new SpaceCargoFilter();
            children ??= new List<FleetBehaviorCondition>();
        }

        public static FleetBehaviorCondition AlwaysFalse() => new FleetBehaviorCondition { kind = FleetConditionKind.Never };
    }
}
