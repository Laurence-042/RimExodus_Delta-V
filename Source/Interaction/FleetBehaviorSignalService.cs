using System;
using System.Collections.Generic;
using System.Linq;

namespace DeltaV
{
    /// <summary>
    /// The hub commits every affected cursor before executing node triggers.
    /// </summary>
    internal sealed class FleetBehaviorSignalService : IDisposable
    {
        private readonly FleetEventHub hub;
        private readonly UniverseManager universe;
        private readonly DriveSubject subject;
        private readonly Func<DriveSubject> leader;
        private readonly Action<FleetBehaviorState, FleetBehaviorState, FleetEventEnvelope> transitioned;
        private readonly Action<FleetEventEnvelope> leaderAction;
        private readonly Func<FleetBehaviorCondition, bool> currentFact;
        private readonly List<IDisposable> subscriptions = new();
        private FleetCommandState command;
        private long lastEventId;
        private readonly Dictionary<FleetBehaviorTransition, FleetEventEnvelope> touched = new();
        private readonly List<FleetEventEnvelope> leaderSignals = new();
        private readonly List<FleetBehaviorCondition> weaponConditions = new();
        private int lastWeaponEventTick = int.MinValue;
        private bool weaponEntryPending;
        private readonly HashSet<FleetBehaviorCondition> satisfied = new();

        internal FleetBehaviorSignalService(UniverseManager universe, FleetEventHub hub, DriveSubject subject,
            Func<DriveSubject> leader,
            Func<FleetBehaviorCondition, bool> currentFact,
            Action<FleetBehaviorState, FleetBehaviorState, FleetEventEnvelope> transitioned,
            Action<FleetEventEnvelope> leaderAction = null)
        {
            this.universe = universe;
            this.hub = hub;
            this.subject = subject;
            this.leader = leader;
            this.currentFact = currentFact;
            this.transitioned = transitioned;
            this.leaderAction = leaderAction;
        }

        internal void Bind(FleetCommandState command)
        {
            Unbind();
            touched.Clear();
            satisfied.Clear();
            weaponConditions.Clear();
            leaderSignals.Clear();
            this.command = command;
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            if (state == null) return;
            var registrations = new HashSet<(FleetEventKind kind, DriveSubject source, int objectId)>();
            DriveSubject parent = leader();
            if (parent.key > 0 && leaderAction != null)
            {
                registrations.Add((FleetEventKind.LaunchRequested, parent, 0));
                registrations.Add((FleetEventKind.DockingCompleted, parent, 0));
            }
            foreach (FleetBehaviorTransition edge in state.transitions)
                foreach (FleetBehaviorCondition leaf in edge.condition.Traverse())
                {
                    if (leaf.EventKind is not FleetEventKind kind) continue;
                    if (!leaf.Pulse && currentFact?.Invoke(leaf) == true) satisfied.Add(leaf);
                    if (leaf.kind == FleetConditionKind.WeaponStatus)
                    {
                        weaponConditions.Add(leaf);
                        registrations.Add((kind, subject, 0));
                    }
                    else if (leaf.target?.kind == FleetTargetSelectorKind.SpecificSpaceObject
                        && universe.ObjectById(leaf.target.objectId) != null)
                        registrations.Add((kind, default, leaf.target.objectId));
                    else
                    {
                        DriveSubject source = Resolve(leaf.target);
                        if (source.key > 0) registrations.Add((kind, source, 0));
                    }
                }
            foreach (var registration in registrations)
                subscriptions.Add(registration.objectId > 0
                    ? hub.SubscribeObject(registration.kind, registration.objectId, Receive)
                    : hub.Subscribe(registration.kind, registration.source, Receive));
            weaponEntryPending = weaponConditions.Exists(satisfied.Contains);
            if (weaponEntryPending)
                PublishWeaponStatus();
        }

        internal void RefreshWeaponStatus()
        {
            foreach (var condition in weaponConditions)
                if (weaponEntryPending || currentFact(condition) != satisfied.Contains(condition))
                {
                    PublishWeaponStatus();
                    return;
                }
        }

        private void PublishWeaponStatus()
        {
            // A cycle of already satisfied state-entry conditions can advance again next tick.
            int tick = Verse.Find.TickManager?.TicksGame ?? -1;
            if (lastWeaponEventTick == tick) return;
            weaponEntryPending = false;
            lastWeaponEventTick = tick;
            hub.Publish(FleetEventKind.WeaponStatusChanged, subject);
        }

        private void Receive(FleetEventEnvelope evt)
        {
            if (evt.kind is FleetEventKind.ReleaseRequested or FleetEventKind.RecallRequested
                && evt.target.key > 0 && evt.target != subject) return;
            FleetBehaviorState current = command?.behavior?.State(command.activeStateId);
            if (current == null || lastEventId == evt.eventId) return;
            lastEventId = evt.eventId;
            if (evt.subject == leader() && evt.kind is FleetEventKind.LaunchRequested or FleetEventKind.DockingCompleted)
                leaderSignals.Add(evt);
            hub.ScheduleTransition(CommitTransition);
            foreach (FleetBehaviorTransition edge in current.transitions)
                foreach (FleetBehaviorCondition leaf in edge.condition.Traverse())
                {
                    if (leaf.kind == FleetConditionKind.WeaponStatus ? evt.subject != subject
                        : !MatchesSource(leaf.target, evt)) continue;
                    if (leaf.EventKind != evt.kind) continue;
                    if (leaf.Pulse || currentFact?.Invoke(leaf) == true) satisfied.Add(leaf);
                    else satisfied.Remove(leaf);
                    touched[edge] = evt;
                    if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                        DeltaVLog.Message(DeltaVLogModule.Fleet,
                            $"condition trace={evt.traceId} subject={subject} state={current.id} leaf={leaf.kind} value={satisfied.Contains(leaf)}");
                }
        }

        private void CommitTransition()
        {
            FleetBehaviorState current = command?.behavior?.State(command.activeStateId);
            if (current == null) return;
            var triggers = leaderSignals.ToArray();
            leaderSignals.Clear();
            FleetEventEnvelope evt = default;
            FleetBehaviorTransition winner = null;
            foreach (FleetBehaviorTransition edge in current.transitions)
            {
                if (!touched.TryGetValue(edge, out evt)) continue;
                bool accepted = edge.condition.Evaluate(satisfied);
                if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"transition-check trace={evt.traceId} subject={subject} from={current.id} to={edge.targetStateId} accepted={accepted}");
                if (accepted) { winner = edge; break; }
            }
            touched.Clear();
            satisfied.RemoveWhere(condition => condition.Pulse);
            FleetBehaviorState next = winner == null ? null : command.behavior.State(winner.targetStateId);
            if (next != null && next != current)
            {
                command.activeStateId = next.id;
                command.Touch();
                Bind(command);
                transitioned?.Invoke(current, next, evt);
            }
            if (triggers.Length > 0) hub.RunAfterTransitions(() => TriggerLeaderActions(triggers));
        }

        private void TriggerLeaderActions(FleetEventEnvelope[] triggers)
        {
            foreach (var evt in triggers)
            {
                var config = command?.behavior?.State(command.activeStateId)?.config;
                if (config == null || evt.subject != leader()) continue;
                if (evt.kind == FleetEventKind.LaunchRequested && config.launch == FleetLaunchMode.FollowLeaderLaunch
                    || evt.kind == FleetEventKind.DockingCompleted && config.docking == FleetDockingMode.FollowLeaderDocking)
                    leaderAction?.Invoke(evt);
            }
        }

        private DriveSubject Resolve(FleetTargetSelector selector) =>
            selector?.kind == FleetTargetSelectorKind.Self ? subject : leader();

        private bool MatchesSource(FleetTargetSelector selector, FleetEventEnvelope evt) =>
            selector?.kind == FleetTargetSelectorKind.SpecificSpaceObject
                && universe.ObjectById(selector.objectId) != null
                ? selector.objectId == evt.sourceObjectId : Resolve(selector) == evt.subject;

        private void Unbind()
        {
            foreach (IDisposable subscription in subscriptions) subscription.Dispose();
            subscriptions.Clear();
        }

        public void Dispose()
        {
            Unbind();
            command = null;
        }
    }
}
