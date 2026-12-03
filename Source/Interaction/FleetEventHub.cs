using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public enum FleetEventKind : byte
    {
        RelationChanged,
        RepresentationChanged,
        SubjectDestroyed,
        ReleaseRequested,
        RecallRequested,
        HostileDetected,
        DangerCleared,
        CargoChanged,
        LaunchRequested,
        DockingCompleted,
        ExecutionBlocked,
        ExecutionCompleted,
        WeaponStatusChanged
    }

    public readonly struct FleetEventEnvelope
    {
        public readonly long eventId, traceId, causeEventId;
        public readonly int tick, sequence, representationVersion;
        public readonly int sourceObjectId, targetObjectId;
        public readonly FleetEventKind kind;
        public readonly DriveSubject subject, target;
        public readonly float value;
        public readonly string detail;
        public readonly Vector2 point;
        public readonly bool hasPoint;

        internal FleetEventEnvelope(long eventId, long traceId, long causeEventId,
            int tick, int sequence, int representationVersion, int sourceObjectId,
            int targetObjectId, FleetEventKind kind,
            DriveSubject subject, DriveSubject target, float value, string detail,
            Vector2 point, bool hasPoint)
        {
            this.eventId = eventId; this.traceId = traceId; this.causeEventId = causeEventId;
            this.tick = tick; this.sequence = sequence;
            this.representationVersion = representationVersion;
            this.sourceObjectId = sourceObjectId;
            this.targetObjectId = targetObjectId;
            this.kind = kind; this.subject = subject; this.target = target;
            this.value = value; this.detail = detail;
            this.point = point; this.hasPoint = hasPoint;
        }
    }

    public sealed class FleetEventHub : IDisposable
    {
        private readonly struct SubscriptionKey : IEquatable<SubscriptionKey>
        {
            internal readonly FleetEventKind Kind;
            internal readonly DriveSubject Subject;
            internal readonly int ObjectId;
            internal SubscriptionKey(FleetEventKind kind, DriveSubject subject, int objectId)
            { Kind = kind; Subject = subject; ObjectId = objectId; }
            public bool Equals(SubscriptionKey other) => Kind == other.Kind
                && Subject == other.Subject && ObjectId == other.ObjectId;
            public override bool Equals(object obj) => obj is SubscriptionKey other && Equals(other);
            public override int GetHashCode() => ((int)Kind * 397 ^ Subject.GetHashCode()) * 397 ^ ObjectId;
        }

        private sealed class Subscription : IDisposable
        {
            internal FleetEventHub owner;
            internal SubscriptionKey key;
            internal Action<FleetEventEnvelope> listener;
            public void Dispose()
            {
                FleetEventHub hub = owner; owner = null;
                hub?.Remove(this);
            }
        }

        private readonly UniverseManager universe;
        private readonly Dictionary<SubscriptionKey, List<Subscription>> subscriptions = new();
        private readonly Queue<FleetEventEnvelope> pending = new Queue<FleetEventEnvelope>();
        private long nextEventId = 1, nextTraceId = 1;
        private int sequenceTick = int.MinValue, nextSequence;
        private bool dispatching;

        private int batchDepth;
        private bool collecting;
        private readonly List<Action> transitions = new();
        private readonly HashSet<Action> scheduledTransitions = new();
        private readonly List<Action> nodeActions = new();
        private readonly HashSet<Action> scheduledNodes = new();

        internal readonly struct Batch : IDisposable
        {
            private readonly FleetEventHub hub;
            internal Batch(FleetEventHub hub) { this.hub = hub; hub.batchDepth++; }
            public void Dispose()
            {
                if (--hub.batchDepth == 0 && !hub.dispatching) hub.Dispatch();
            }
        }

        internal Batch BeginBatch() => new Batch(this);

        internal void ScheduleTransition(Action action)
        {
            if (scheduledTransitions.Add(action)) transitions.Add(action);
        }

        internal void RunAfterTransitions(Action action)
        {
            if (collecting || batchDepth > 0)
            {
                if (scheduledNodes.Add(action)) nodeActions.Add(action);
            }
            else action();
        }

        internal FleetEventHub(UniverseManager universe = null) { this.universe = universe; }

        public IDisposable Subscribe(FleetEventKind kind, Action<FleetEventEnvelope> listener) =>
            Subscribe(new SubscriptionKey(kind, default, 0), listener);

        public IDisposable Subscribe(FleetEventKind kind, DriveSubject source,
            Action<FleetEventEnvelope> listener) => Subscribe(
                new SubscriptionKey(kind, source, 0), listener);

        public IDisposable SubscribeObject(FleetEventKind kind, int sourceObjectId,
            Action<FleetEventEnvelope> listener) => Subscribe(
                new SubscriptionKey(kind, default, sourceObjectId), listener);

        private IDisposable Subscribe(SubscriptionKey key, Action<FleetEventEnvelope> listener)
        {
            if (listener == null) throw new ArgumentNullException(nameof(listener));
            if (!subscriptions.TryGetValue(key, out List<Subscription> list))
                subscriptions[key] = list = new List<Subscription>();
            var subscription = new Subscription { owner = this, key = key, listener = listener };
            list.Add(subscription);
            return subscription;
        }

        public FleetEventEnvelope Publish(FleetEventKind kind, DriveSubject subject = default,
            DriveSubject target = default, float value = 0f, string detail = null,
            long traceId = 0, long causeEventId = 0, int representationVersion = 0)
            => Publish(kind, subject, target, value, detail, traceId, causeEventId,
                representationVersion, default, false, 0);

        public FleetEventEnvelope Publish(FleetEventKind kind, DriveSubject subject,
            DriveSubject target, int representationVersion, Vector2 point, bool hasPoint,
            int targetObjectId = 0) => Publish(kind, subject, target, 0f, null, 0, 0,
                representationVersion, point, hasPoint, targetObjectId);

        public FleetEventEnvelope Publish(FleetEventKind kind, DriveSubject subject,
            DriveSubject target, float value, string detail, long traceId, long causeEventId,
            int representationVersion, Vector2 point, bool hasPoint, int targetObjectId = 0)
        {
            if (nextEventId <= 0) nextEventId = 1;
            if (nextTraceId <= 0) nextTraceId = 1;
            long eventId = nextEventId++;
            if (traceId <= 0) traceId = nextTraceId++;
            int tick = Find.TickManager?.TicksGame ?? -1;
            if (tick != sequenceTick) { sequenceTick = tick; nextSequence = 0; }
            int sourceObjectId = ObjectIdOf(subject);
            if (targetObjectId <= 0)
                targetObjectId = ObjectIdOf(target);
            var evt = new FleetEventEnvelope(eventId, traceId, causeEventId,
                tick, nextSequence++, representationVersion, sourceObjectId, targetObjectId,
                kind, subject, target, value, detail,
                point, hasPoint);
            pending.Enqueue(evt);
            if (!dispatching && batchDepth == 0) Dispatch();
            return evt;
        }

        private int ObjectIdOf(DriveSubject identity)
        {
            return universe?.Fleets.ContainerFor(identity)?.objectId ?? identity.objectId;
        }

        private void Dispatch()
        {
            dispatching = true;
            try
            {
                while (pending.Count > 0 || nodeActions.Count > 0)
                {
                    collecting = true;
                    int count = pending.Count;
                    for (int i = 0; i < count; i++) DispatchEnvelope(pending.Dequeue());
                    foreach (Action transition in transitions) Invoke(transition);
                    transitions.Clear();
                    scheduledTransitions.Clear();
                    collecting = false;
                    var ready = nodeActions.ToArray();
                    nodeActions.Clear();
                    scheduledNodes.Clear();
                    foreach (Action action in ready) Invoke(action);
                }
            }
            finally { collecting = false; dispatching = false; }
        }

        private static void Invoke(Action callback)
        {
            try { callback(); }
            catch (Exception ex) { Log.Error($"[DeltaV] Fleet batch callback failed: {ex}"); }
        }

        private void DispatchEnvelope(FleetEventEnvelope evt)
        {
            if (DeltaVLog.Enabled(DeltaVLogModule.EventHub))
                DeltaVLog.Message(DeltaVLogModule.EventHub,
                    $"event id={evt.eventId} trace={evt.traceId} cause={evt.causeEventId} tick={evt.tick}:{evt.sequence} rep={evt.representationVersion} "
                    + $"kind={evt.kind} subject={evt.subject}@{evt.sourceObjectId} "
                    + $"target={evt.target}@{evt.targetObjectId} value={evt.value:G4} detail='{evt.detail}'");
            DispatchTo(new SubscriptionKey(evt.kind, default, 0), evt);
            if (evt.subject.key > 0)
                DispatchTo(new SubscriptionKey(evt.kind, evt.subject, 0), evt);
            if (evt.sourceObjectId > 0)
                DispatchTo(new SubscriptionKey(evt.kind, default, evt.sourceObjectId), evt);
        }

        private void DispatchTo(SubscriptionKey key, FleetEventEnvelope evt)
        {
            if (!subscriptions.TryGetValue(key, out List<Subscription> list)) return;
            foreach (Subscription subscription in list.ToArray())
            {
                if (subscription.owner != this) continue;
                try { subscription.listener(evt); }
                catch (Exception ex) { Log.Error($"[DeltaV] Fleet event {evt.eventId} listener failed: {ex}"); }
            }
        }

        private void Remove(Subscription subscription)
        {
            if (!subscriptions.TryGetValue(subscription.key, out var list)) return;
            list.Remove(subscription);
            if (list.Count == 0) subscriptions.Remove(subscription.key);
        }

        public void Dispose()
        {
            foreach (List<Subscription> list in subscriptions.Values)
                foreach (Subscription subscription in list) subscription.owner = null;
            subscriptions.Clear();
            pending.Clear();
            transitions.Clear();
            scheduledTransitions.Clear();
            nodeActions.Clear();
            scheduledNodes.Clear();
            collecting = dispatching = false;
            nextEventId = 1; nextTraceId = 1; sequenceTick = int.MinValue; nextSequence = 0;
        }
    }
}
