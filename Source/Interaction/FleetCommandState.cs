using System;
using System.Collections.Generic;
using Verse;

namespace DeltaV
{
    public sealed class FleetMemberLink : IExposable
    {
        public int subjectKey;
        public DriveSubjectKind subjectKind;
        public int revision;

        public DriveSubject Subject => new DriveSubject(0, subjectKey, subjectKind);

        public FleetMemberLink() { }
        public FleetMemberLink(DriveSubject subject, int revision = 1)
        {
            subjectKey = subject.key;
            subjectKind = subject.kind;
            this.revision = revision;
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref subjectKey, "subjectKey");
            Scribe_Values.Look(ref subjectKind, "subjectKind", DriveSubjectKind.Foundation);
            Scribe_Values.Look(ref revision, "revision", 1);
        }
    }

    public enum FleetTacticalRole : byte { Automatic, Escort, Flanker, RearGuard, Reserve }
    public enum FleetSidePreference : byte { Automatic, Left, Right, Center }
    public enum FleetFollowLayout : byte { Wedge, LineAbreast, Column, Ring }
    public enum FleetFollowRankPreference : byte { Automatic, PreferFront, PreferRear }

    internal sealed class FleetNodeFacts : IExposable
    {
        internal string stateId;
        internal bool hasHoldPose;
        internal SpacePose holdPose;
        internal int dockObjectId;
        internal IntVec3 dockCell;
        internal Rot4 dockRotation = Rot4.Invalid;
        internal IntVec3 sourceRoot;

        public void ExposeData()
        {
            Scribe_Values.Look(ref stateId, "state");
            Scribe_Values.Look(ref hasHoldPose, "hasHoldPose");
            if (hasHoldPose) Scribe_Deep.Look(ref holdPose, "holdPose");
            Scribe_Values.Look(ref dockObjectId, "dockObject");
            if (dockObjectId <= 0) return;
            Scribe_Values.Look(ref dockCell, "dockCell");
            Scribe_Values.Look(ref dockRotation, "dockRotation", Rot4.Invalid);
            if (dockRotation.IsValid) Scribe_Values.Look(ref sourceRoot, "sourceRoot");
        }
    }

    /// <summary>
    /// Persistent fleet facts owned by one stable identity anchor. Parentage is derived from
    /// another anchor's direct link; this state never embeds a child's graph or runtime cursor.
    /// </summary>
    public sealed class FleetCommandState : IExposable
    {
        public bool enabled = true;
        public int revision = 1;
        public FleetBehaviorGraph behavior;
        public string activeStateId;
        internal FleetNodeFacts nodeFacts;
        internal FleetNodeFacts FactsForCurrentNode()
        {
            if (nodeFacts == null || nodeFacts.stateId != activeStateId)
                nodeFacts = new FleetNodeFacts { stateId = activeStateId };
            return nodeFacts;
        }
        public FleetTacticalRole tacticalRole;
        public FleetSidePreference sidePreference;
        public FleetFollowLayout followLayout;
        public float followSpacing = 8f;
        public FleetFollowRankPreference followRankPreference;
        public List<FleetMemberLink> members;

        public void Touch() => revision = revision == int.MaxValue ? 1 : revision + 1;

        public void ExposeData()
        {
            Scribe_Values.Look(ref enabled, "enabled", true);
            Scribe_Values.Look(ref revision, "revision", 1);
            Scribe_Deep.Look(ref behavior, "behavior");
            Scribe_Values.Look(ref activeStateId, "activeStateId");
            Scribe_Deep.Look(ref nodeFacts, "nodeFacts");
            Scribe_Values.Look(ref tacticalRole, "tacticalRole", FleetTacticalRole.Automatic);
            Scribe_Values.Look(ref sidePreference, "sidePreference", FleetSidePreference.Automatic);
            Scribe_Values.Look(ref followLayout, "followLayout", FleetFollowLayout.Wedge);
            Scribe_Values.Look(ref followSpacing, "followSpacing", 8f);
            Scribe_Values.Look(ref followRankPreference, "followRankPreference",
                FleetFollowRankPreference.Automatic);
            Scribe_Collections.Look(ref members, "members", LookMode.Deep);
            if (revision < 1) revision = 1;
            if (float.IsNaN(followSpacing) || float.IsInfinity(followSpacing)) followSpacing = 8f;
            else followSpacing = Math.Max(0f, followSpacing);
            if (behavior != null && (activeStateId.NullOrEmpty()
                || behavior.State(activeStateId) == null))
                activeStateId = behavior.InitialStateId;
        }

        internal void EnsureBehavior()
        {
            behavior ??= FleetBehaviorGraph.SingleFollowLeader();
            if (behavior.State(activeStateId) == null) activeStateId = behavior.InitialStateId;
        }
    }
}
