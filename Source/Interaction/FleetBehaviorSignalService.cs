using System;
using System.Collections.Generic;
using System.Linq;

namespace DeltaV
{
    /// <summary>
    /// Adapts the current state's condition leaves to FleetEventHub. One event updates every
    /// matching leaf first, then evaluates each ordered transition root at most once.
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
            this.command = command;
            FleetBehaviorState state = command?.behavior?.State(command.activeStateId);
            if (state == null) return;
            var registrations = new HashSet<(FleetEventKind kind, DriveSubject source, int objectId)>();
            DriveSubject parent = leader();
            if (parent.key > 0 && leaderAction != null)
            {
                if (state.config.launch == FleetLaunchMode.FollowLeaderLaunch)
                    registrations.Add((FleetEventKind.LaunchRequested, parent, 0));
                if (state.config.docking == FleetDockingMode.FollowLeaderDocking)
                    registrations.Add((FleetEventKind.DockingCompleted, parent, 0));
            }
            foreach (FleetBehaviorTransition edge in state.transitions)
                foreach (FleetBehaviorCondition leaf in edge.condition.Traverse())
                {
                    if (leaf.EventKind is not FleetEventKind kind) continue;
                    leaf.Bind(currentFact);
                    if (leaf.target?.kind == FleetTargetSelectorKind.SpecificSpaceObject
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
        }

        private void Receive(FleetEventEnvelope evt)
        {
            FleetBehaviorState current = command?.behavior?.State(command.activeStateId);
            if (current == null || lastEventId == evt.eventId) return;
            lastEventId = evt.eventId;
            var touched = new HashSet<FleetBehaviorTransition>();
            foreach (FleetBehaviorTransition edge in current.transitions)
                foreach (FleetBehaviorCondition leaf in edge.condition.Traverse())
                {
                    if (!MatchesSource(leaf.target, evt) || !leaf.Receive(evt, currentFact)) continue;
                    touched.Add(edge);
                    if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                        DeltaVLog.Message(DeltaVLogModule.Fleet,
                            $"condition trace={evt.traceId} subject={subject} state={current.id} leaf={leaf.kind} value={leaf.Current}");
                }
            FleetBehaviorTransition winner = null;
            foreach (FleetBehaviorTransition edge in current.transitions)
            {
                if (!touched.Contains(edge)) continue;
                bool accepted = edge.condition.Evaluate();
                if (DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"transition-check trace={evt.traceId} subject={subject} from={current.id} to={edge.targetStateId} accepted={accepted}");
                if (accepted) { winner = edge; break; }
            }
            foreach (FleetBehaviorTransition edge in current.transitions) edge.condition.FinishSignal(evt.eventId);
            if (winner == null)
            {
                if (evt.subject == leader() && (evt.kind == FleetEventKind.LaunchRequested
                    && current.config.launch == FleetLaunchMode.FollowLeaderLaunch
                    || evt.kind == FleetEventKind.DockingCompleted
                    && current.config.docking == FleetDockingMode.FollowLeaderDocking))
                    leaderAction?.Invoke(evt);
                return;
            }
            FleetBehaviorState next = command.behavior.State(winner.targetStateId);
            if (next == null || next == current) return;
            command.activeStateId = next.id;
            command.Touch();
            transitioned?.Invoke(current, next, evt);
            Bind(command);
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
