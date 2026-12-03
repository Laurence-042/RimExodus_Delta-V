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
        TargetDocked,
        WeaponStatus
    }

    public enum FleetRatioRule : byte { Unrestricted, AtLeast, LessThan }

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
        public SpaceWeaponSalvoSet weaponSet;
        public int weaponGroup = 1, rounds = 1, reservePercent = 100, readyPercent = 100;
        public FleetRatioRule reserveRule, readyRule;
        public bool countUnable;

        internal bool MatchesWeapons(int total, int supplied, int ready) => total > 0
            && Matches(reserveRule, supplied, total, reservePercent)
            && Matches(readyRule, countUnable ? total - ready : ready, total, readyPercent);

        private static bool Matches(FleetRatioRule rule, int count, int total, int percent) =>
            rule == FleetRatioRule.Unrestricted || (rule == FleetRatioRule.AtLeast
                ? 100L * count >= (long)percent * total : 100L * count < (long)percent * total);
        public List<FleetBehaviorCondition> children = new List<FleetBehaviorCondition>();

        [NonSerialized] private bool current;

        internal bool Composite => kind == FleetConditionKind.All || kind == FleetConditionKind.Any;
        internal bool Pulse => EventKind.HasValue && EventKind != FleetEventKind.CargoChanged
            && kind != FleetConditionKind.WeaponStatus;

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
                var node = entry.node;
                if (node.kind == FleetConditionKind.WeaponStatus && (node.weaponGroup is < 1 or > 6
                    || node.rounds < 1 || node.reservePercent is < 0 or > 100 || node.readyPercent is < 0 or > 100
                    || !Enum.IsDefined(typeof(SpaceWeaponSalvoSet), node.weaponSet)
                    || !Enum.IsDefined(typeof(FleetRatioRule), node.reserveRule)
                    || !Enum.IsDefined(typeof(FleetRatioRule), node.readyRule)))
                    return "DeltaV_FleetInvalidWeaponStatus".Translate();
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
            FleetConditionKind.WeaponStatus => FleetEventKind.WeaponStatusChanged,
            FleetConditionKind.CargoAbove or FleetConditionKind.CargoBelow => FleetEventKind.CargoChanged,
            _ => null
        };

        internal void Bind(Func<FleetBehaviorCondition, bool> currentFact)
        {
            current = Pulse ? false : currentFact?.Invoke(this) == true;
        }
        internal bool Receive(in FleetEventEnvelope evt,
            Func<FleetBehaviorCondition, bool> currentFact)
        {
            if (EventKind != evt.kind) return false;
            bool value = Pulse || currentFact?.Invoke(this) == true;
            current = value;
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
        internal void FinishBatch()
        {
            foreach (FleetBehaviorCondition node in Traverse())
                if (node.Pulse) node.current = false;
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
                weaponSet = source.weaponSet, weaponGroup = source.weaponGroup, rounds = source.rounds,
                reserveRule = source.reserveRule, reservePercent = source.reservePercent,
                readyRule = source.readyRule, readyPercent = source.readyPercent, countUnable = source.countUnable,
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
            if (kind == FleetConditionKind.WeaponStatus)
            {
                Scribe_Values.Look(ref weaponSet, "weaponSet", SpaceWeaponSalvoSet.Main);
                Scribe_Values.Look(ref weaponGroup, "weaponGroup", 1);
                Scribe_Values.Look(ref rounds, "rounds", 1);
                Scribe_Values.Look(ref reserveRule, "reserveRule");
                Scribe_Values.Look(ref reservePercent, "reservePercent", 100);
                Scribe_Values.Look(ref readyRule, "readyRule");
                Scribe_Values.Look(ref readyPercent, "readyPercent", 100);
                Scribe_Values.Look(ref countUnable, "countUnable");
            }
            Scribe_Collections.Look(ref children, "children", LookMode.Deep);
            target ??= new FleetTargetSelector();
            cargoFilter ??= new SpaceCargoFilter();
            children ??= new List<FleetBehaviorCondition>();
        }

        public static FleetBehaviorCondition AlwaysFalse() => new FleetBehaviorCondition { kind = FleetConditionKind.Never };
    }
}
