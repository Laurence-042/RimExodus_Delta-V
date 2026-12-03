using System;
using System.Collections.Generic;
using DeltaV;

internal static partial class Program
{
    static void CheckFleetEventHub()
    {
        var hub = new FleetEventHub();
        var group = new FleetBehaviorCondition
        {
            kind = FleetConditionKind.WeaponStatus, reserveRule = FleetRatioRule.AtLeast, reservePercent = 50,
            readyRule = FleetRatioRule.LessThan, readyPercent = 50, rounds = 3, countUnable = true
        }.Clone();
        Check(group.rounds == 3 && group.MatchesWeapons(4, 2, 3) && !group.MatchesWeapons(4, 2, 2)
            && !group.MatchesWeapons(4, 1, 4), "group reserve and unable-to-fire thresholds retain exact boundaries");
        var a = new DriveSubject(41, 101, DriveSubjectKind.Foundation);
        var b = new DriveSubject(42, 102, DriveSubjectKind.Shuttle);
        var seen = new List<string>();
        hub.Subscribe(FleetEventKind.ReleaseRequested, evt => seen.Add("all:" + evt.subject.key));
        hub.Subscribe(FleetEventKind.ReleaseRequested, a, evt =>
        {
            seen.Add("a:" + evt.subject.key);
            hub.Publish(FleetEventKind.RecallRequested, b, traceId: evt.traceId,
                causeEventId: evt.eventId);
        });
        hub.Subscribe(FleetEventKind.ReleaseRequested, b, _ => seen.Add("wrong"));
        hub.SubscribeObject(FleetEventKind.ReleaseRequested, 41, _ => seen.Add("object"));
        FleetEventEnvelope recall = default;
        hub.Subscribe(FleetEventKind.RecallRequested, b, evt =>
        {
            recall = evt;
            seen.Add("recall");
        });
        FleetEventEnvelope release = hub.Publish(FleetEventKind.ReleaseRequested, a);
        Check(string.Join(",", seen) == "all:101,a:101,object,recall",
            "fleet event hub dispatches global, exact-subject and exact-object subscribers only");
        Check(recall.traceId == release.traceId && recall.causeEventId == release.eventId
            && recall.eventId > release.eventId,
            "fleet event hub preserves queued causal ordering during reentrant publication");

        FleetEventEnvelope launch = default;
        int launchCount = 0;
        hub.Subscribe(FleetEventKind.LaunchRequested, b, evt =>
        {
            launch = evt;
            launchCount++;
        });
        hub.Publish(FleetEventKind.LaunchRequested, b, traceId: release.traceId,
            causeEventId: release.eventId);
        Check(launchCount == 1 && launch.subject == b && launch.traceId == release.traceId
            && launch.causeEventId == release.eventId,
            "launch request is one instantaneous causal event rather than transfer completion state");
        Check(Enum.IsDefined(typeof(DeltaVLogModule), nameof(DeltaVLogModule.EventHub))
            && typeof(DeltaVSettings).GetField(nameof(DeltaVSettings.logEventHub)) != null
            && System.IO.File.ReadAllText("Source/Interaction/FleetEventHub.cs")
                .Contains("DeltaVLogModule.EventHub"),
            "event envelopes use an independently configurable EventHub log category");

        var phases = new List<string>();
        hub.Subscribe(FleetEventKind.DangerCleared, _ =>
        {
            phases.Add("conditions");
            hub.ScheduleTransition(() =>
            {
                phases.Add("transition");
                hub.RunAfterTransitions(() =>
                {
                    phases.Add("node");
                    hub.Publish(FleetEventKind.ExecutionCompleted, b);
                    phases.Add("node done");
                });
            });
        });
        hub.Subscribe(FleetEventKind.ExecutionCompleted, _ => phases.Add("next batch"));
        hub.Publish(FleetEventKind.DangerCleared, a);
        Check(string.Join(",", phases) == "conditions,transition,node,node done,next batch",
            "nested node events enter a later batch after the publishing node completes");

        int afterDispose = seen.Count;
        hub.Dispose();
        hub.Publish(FleetEventKind.ReleaseRequested, a);
        Check(seen.Count == afterDispose,
            "fleet event hub disposal removes subscriptions and pending runtime history");
    }
}
