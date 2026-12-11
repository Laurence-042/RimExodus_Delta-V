using System;
using System.Collections.Generic;
using System.Linq;
using Verse;

namespace DeltaV
{
    public enum FleetTargetSelectorKind : byte { Leader, Self, SpecificSpaceObject }
    public enum FleetMovementMode : byte { Stay, FollowTarget, SeekNearestMatchingTarget }
    public enum FleetCollectionMode : byte { None, CollectMatchingCargo }
    public enum FleetHostileResponse : byte
    { CoordinateWithLeader = 1, Ignore, Flee, DockToTarget }
    public enum FleetDockingMode : byte { None, DockImmediately, FollowLeaderDocking }
    public enum FleetLaunchMode : byte { None, LaunchImmediately, FollowLeaderLaunch }
    public enum FleetCargoMetric : byte { StackCount, Mass, CapacityRatio }

    public sealed class FleetTargetSelector : IExposable
    {
        public FleetTargetSelectorKind kind = FleetTargetSelectorKind.Leader;
        public int objectId;

        public void ExposeData()
        {
            Scribe_Values.Look(ref kind, "kind", FleetTargetSelectorKind.Leader);
            Scribe_Values.Look(ref objectId, "objectId");
        }

        internal bool NormalizeMissing(UniverseManager universe)
        {
            if (kind != FleetTargetSelectorKind.SpecificSpaceObject
                || objectId > 0 && universe?.ObjectById(objectId) != null) return false;
            kind = FleetTargetSelectorKind.Leader;
            objectId = 0;
            return true;
        }

        internal SpaceObject ResolveObject(UniverseManager universe, DriveSubject self,
            DriveSubject leader)
        {
            if (universe == null) return null;
            if (kind == FleetTargetSelectorKind.SpecificSpaceObject)
                return universe.ObjectById(objectId) ?? universe.Fleets.ContainerFor(leader);
            return universe.Fleets.ContainerFor(kind == FleetTargetSelectorKind.Self ? self : leader);
        }
    }

    public sealed class FleetBehaviorConfig : IExposable
    {
        private const float DefaultHostileTargetDistance = 200f;
        public FleetMovementMode movement = FleetMovementMode.FollowTarget;
        public FleetTargetSelector movementTarget = new FleetTargetSelector();
        public float movementTargetDistance = 20f;
        public FleetCollectionMode collection;
        public FleetTargetSelector collectionTarget = new FleetTargetSelector();
        public float collectionTargetDistance = 20f;
        public FleetHostileResponse hostileResponse = FleetHostileResponse.Ignore;
        public FleetTargetSelector hostileTarget = new FleetTargetSelector();
        public float hostileTargetDistance = DefaultHostileTargetDistance;
        /// <summary>Flee 的撤离触发距离；0 表示自动（POI 加载距离 + 100）。</summary>
        public float fleeTriggerDistance;
        public FleetDockingMode docking;
        public FleetTargetSelector dockingTarget = new FleetTargetSelector();
        public FleetLaunchMode launch;
        public SpaceObjectFilter objectFilter = new SpaceObjectFilter();
        public SpaceCargoFilter cargoFilter = new SpaceCargoFilter();
        /// <summary>读档时 XML 是否作者设置了 hostileResponse；缺失时归一化补为追击。</summary>
        [Unsaved] internal bool authoredHostileResponse;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent != null)
                authoredHostileResponse = Scribe.loader.curXmlParent["hostileResponse"] != null;
            Scribe_Values.Look(ref movement, "movement", FleetMovementMode.FollowTarget);
            Scribe_Deep.Look(ref movementTarget, "movementTarget");
            Scribe_Values.Look(ref movementTargetDistance, "movementTargetDistance", 20f);
            Scribe_Values.Look(ref collection, "collection", FleetCollectionMode.None);
            Scribe_Deep.Look(ref collectionTarget, "collectionTarget");
            Scribe_Values.Look(ref collectionTargetDistance, "collectionTargetDistance", 20f);
            Scribe_Values.Look(ref hostileResponse, "hostileResponse", FleetHostileResponse.Ignore);
            Scribe_Deep.Look(ref hostileTarget, "hostileTarget");
            Scribe_Values.Look(ref hostileTargetDistance, "hostileTargetDistance", DefaultHostileTargetDistance);
            Scribe_Values.Look(ref fleeTriggerDistance, "fleeTriggerDistance", 0f);
            Scribe_Values.Look(ref docking, "docking", FleetDockingMode.None);
            Scribe_Deep.Look(ref dockingTarget, "dockingTarget");
            Scribe_Values.Look(ref launch, "launch", FleetLaunchMode.None);
            Scribe_Deep.Look(ref objectFilter, "objectFilter");
            Scribe_Deep.Look(ref cargoFilter, "cargoFilter");
            movementTarget ??= new FleetTargetSelector();
            collectionTarget ??= new FleetTargetSelector();
            hostileTarget ??= new FleetTargetSelector();
            dockingTarget ??= new FleetTargetSelector();
            objectFilter ??= new SpaceObjectFilter();
            cargoFilter ??= new SpaceCargoFilter();
            movementTargetDistance = Math.Max(0f, movementTargetDistance);
            collectionTargetDistance = Math.Max(0f, collectionTargetDistance);
            hostileTargetDistance = Math.Max(0f, hostileTargetDistance);
            fleeTriggerDistance = Math.Max(0f, fleeTriggerDistance);
        }

        internal IEnumerable<FleetTargetSelector> Targets()
        {
            yield return movementTarget;
            yield return collectionTarget;
            yield return hostileTarget;
            yield return dockingTarget;
        }
    }

    public sealed class FleetBehaviorTransition : IExposable
    {
        public string targetStateId;
        public FleetBehaviorCondition condition = FleetBehaviorCondition.AlwaysFalse();
        public void ExposeData()
        {
            Scribe_Values.Look(ref targetStateId, "targetStateId");
            Scribe_Deep.Look(ref condition, "condition");
            condition ??= FleetBehaviorCondition.AlwaysFalse();
        }
    }

    public sealed class FleetBehaviorState : IExposable
    {
        public string id;
        public string label;
        public FleetBehaviorConfig config = new FleetBehaviorConfig();
        public List<FleetBehaviorTransition> transitions = new List<FleetBehaviorTransition>();

        public string DisplayName
        {
            get
            {
                string value = label.NullOrEmpty() ? id : label;
                return value.NullOrEmpty() ? "-"
                    : LanguageDatabase.activeLanguage != null && value.CanTranslate()
                        ? value.Translate().ToString()
                        : value;
            }
        }

        internal void MaterializeDisplayName() => label = DisplayName;

        public void ExposeData()
        {
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref label, "label");
            Scribe_Deep.Look(ref config, "config");
            Scribe_Collections.Look(ref transitions, "transitions", LookMode.Deep);
            config ??= new FleetBehaviorConfig();
            transitions ??= new List<FleetBehaviorTransition>();
        }
    }

    public sealed class FleetBehaviorGraph : IExposable
    {
        public string initialStateId;
        public List<FleetBehaviorState> states = new List<FleetBehaviorState>();
        public string InitialStateId => State(initialStateId) != null ? initialStateId : states.FirstOrDefault()?.id;
        public FleetBehaviorState State(string id) => id.NullOrEmpty() ? null : states.FirstOrDefault(s => s?.id == id);

        public AcceptanceReport Validate()
        {
            if (states == null || states.Count == 0) return "DeltaV_FleetGraphNeedsState".Translate();
            var ids = new HashSet<string>();
            foreach (FleetBehaviorState state in states)
            {
                if (state == null || state.id.NullOrEmpty()) return "DeltaV_FleetGraphStateNeedsId".Translate();
                if (!ids.Add(state.id)) return "DeltaV_FleetGraphDuplicateState".Translate(state.id);
                if (state.config == null || InvalidDistance(state.config.movementTargetDistance)
                    || InvalidDistance(state.config.collectionTargetDistance)
                    || InvalidDistance(state.config.hostileTargetDistance)
                    || InvalidDistance(state.config.fleeTriggerDistance))
                    return "DeltaV_FleetGraphNumberInvalid".Translate(state.id);
            }
            if (initialStateId.NullOrEmpty() || !ids.Contains(initialStateId))
                return "DeltaV_FleetGraphInitialMissing".Translate();
            foreach (FleetBehaviorState state in states)
                foreach (FleetBehaviorTransition edge in state.transitions ?? Enumerable.Empty<FleetBehaviorTransition>())
                {
                    if (edge == null || !ids.Contains(edge.targetStateId))
                        return "DeltaV_FleetGraphTargetMissing".Translate(state.id);
                    AcceptanceReport condition = edge.condition?.Validate() ?? (AcceptanceReport)false;
                    if (!condition.Accepted) return condition;
                    foreach (FleetBehaviorCondition node in edge.condition.Traverse())
                        if (float.IsNaN(node.threshold) || float.IsInfinity(node.threshold)
                            || node.threshold < 0f)
                            return "DeltaV_FleetGraphNumberInvalid".Translate(state.DisplayName);
                }
            var reachable = new HashSet<string> { initialStateId };
            var pending = new Queue<string>();
            pending.Enqueue(initialStateId);
            while (pending.Count > 0)
            {
                FleetBehaviorState state = State(pending.Dequeue());
                foreach (FleetBehaviorTransition edge in state.transitions ?? Enumerable.Empty<FleetBehaviorTransition>())
                    if (reachable.Add(edge.targetStateId)) pending.Enqueue(edge.targetStateId);
            }
            if (reachable.Count != states.Count)
                return "DeltaV_FleetGraphUnreachableState".Translate();
            return true;

            static bool InvalidDistance(float value) => float.IsNaN(value)
                || float.IsInfinity(value) || value < 0f;
        }

        internal static bool Supports(DriveSubjectKind kind, Enum option) => option switch
        {
            FleetLaunchMode launch => kind != DriveSubjectKind.Foundation || launch == FleetLaunchMode.None,
            FleetDockingMode dock => kind != DriveSubjectKind.Foundation || dock == FleetDockingMode.None,
            FleetHostileResponse.DockToTarget => kind != DriveSubjectKind.Foundation,
            FleetCollectionMode collection => kind != DriveSubjectKind.Personnel || collection == FleetCollectionMode.None,
            _ => true
        };

        public AcceptanceReport ValidateFor(DriveSubjectKind subjectKind)
        {
            AcceptanceReport report = Validate();
            if (!report.Accepted) return report;
            foreach (FleetBehaviorState state in states)
            {
                FleetBehaviorConfig config = state.config;
                if (!Supports(subjectKind, config.launch) || !Supports(subjectKind, config.docking)
                    || !Supports(subjectKind, config.hostileResponse) || !Supports(subjectKind, config.collection))
                    return "DeltaV_FleetGraphTypeUnsupported".Translate(state.DisplayName);
            }
            return true;
        }

        internal IEnumerable<FleetTargetSelector> Targets()
        {
            foreach (var state in states ?? Enumerable.Empty<FleetBehaviorState>())
            {
                foreach (var target in state?.config?.Targets() ?? Enumerable.Empty<FleetTargetSelector>())
                    if (target != null) yield return target;
                foreach (var edge in state?.transitions ?? Enumerable.Empty<FleetBehaviorTransition>())
                    foreach (var condition in edge?.condition?.Traverse() ?? Enumerable.Empty<FleetBehaviorCondition>())
                        if (condition?.target != null) yield return condition.target;
            }
        }

        internal int NormalizeMissingReferences(UniverseManager universe) =>
            Targets().Count(target => target.NormalizeMissing(universe));

        public FleetBehaviorGraph Clone()
        {
            var clone = new FleetBehaviorGraph { initialStateId = initialStateId };
            clone.states = states.Select(s => new FleetBehaviorState
            {
                id = s.id,
                label = s.label,
                config = FleetBehaviorCopies.Config(s.config),
                transitions = s.transitions.Select(t => new FleetBehaviorTransition
                { targetStateId = t.targetStateId, condition = t.condition?.Clone() }).ToList()
            }).ToList();
            return clone;
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref initialStateId, "initialStateId");
            Scribe_Collections.Look(ref states, "states", LookMode.Deep);
            states ??= new List<FleetBehaviorState>();
            initialStateId = InitialStateId;
        }

        public static FleetBehaviorGraph SingleFollowLeader()
        {
            var state = new FleetBehaviorState { id = "follow", label = "DeltaV_FleetPresetFollow" };
            state.MaterializeDisplayName();
            return new FleetBehaviorGraph { initialStateId = state.id, states = new List<FleetBehaviorState> { state } };
        }
    }

    internal static class FleetBehaviorCopies
    {
        internal static FleetBehaviorConfig Config(FleetBehaviorConfig source)
        {
            source ??= new FleetBehaviorConfig();
            return new FleetBehaviorConfig
            {
                movement = source.movement, collection = source.collection,
                hostileResponse = source.hostileResponse, docking = source.docking, launch = source.launch,
                movementTargetDistance = source.movementTargetDistance,
                collectionTargetDistance = source.collectionTargetDistance,
                hostileTargetDistance = source.hostileTargetDistance,
                fleeTriggerDistance = source.fleeTriggerDistance,
                movementTarget = Selector(source.movementTarget),
                collectionTarget = Selector(source.collectionTarget),
                hostileTarget = Selector(source.hostileTarget),
                dockingTarget = Selector(source.dockingTarget),
                objectFilter = source.objectFilter?.Clone() ?? new SpaceObjectFilter(),
                cargoFilter = source.cargoFilter?.Clone() ?? new SpaceCargoFilter(),
                authoredHostileResponse = source.authoredHostileResponse
            };
        }

        private static FleetTargetSelector Selector(FleetTargetSelector source)
        {
            source ??= new FleetTargetSelector();
            return new FleetTargetSelector { kind = source.kind, objectId = source.objectId };
        }
    }

}
