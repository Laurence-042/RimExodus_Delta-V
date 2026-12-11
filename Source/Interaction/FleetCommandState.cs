using System;
using System.Collections.Generic;
using System.Xml;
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

        internal FleetMemberLink(XmlNode node) => ExposeFields(source: node);
        internal void Write(XmlWriter writer) => ExposeFields(writer: writer);
        public void ExposeData() => ExposeFields();

        private void ExposeFields(XmlNode source = null, XmlWriter writer = null)
        {
            Field(nameof(subjectKey), ref subjectKey, 0);
            Field(nameof(subjectKind), ref subjectKind, DriveSubjectKind.Foundation);
            Field(nameof(revision), ref revision, 1);

            void Field<T>(string name, ref T value, T fallback)
            {
                if (source != null) value = source[name] is XmlNode node ? ParseHelper.FromString<T>(node.InnerText) : fallback;
                else if (writer == null) Scribe_Values.Look(ref value, name, fallback);
                else if (!EqualityComparer<T>.Default.Equals(value, fallback)) writer.WriteElementString(name, value.ToString());
            }
        }
    }

    public enum FleetTacticalRole : byte { Automatic, Escort, Flanker, RearGuard, Reserve }
    public enum FleetSidePreference : byte { Automatic, Left, Right, Center }
    public enum FleetFollowLayout : byte { Wedge, LineAbreast, Column, Ring }
    public enum FleetFollowRankPreference : byte { Automatic, PreferFront, PreferRear }

    internal sealed class FleetPolicy : IExposable
    {
        internal FleetBehaviorGraph Graph;
        internal event Action Resetting;
        internal event Action Changed;

        internal void Install(FleetBehaviorGraph graph)
        {
            Graph = graph;
            Resetting?.Invoke();
            Changed?.Invoke();
        }

        public void ExposeData() => Scribe_Deep.Look(ref Graph, "behavior");
    }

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
        public int revision = 1;
        private FleetPolicy policy;
        private bool externalPolicy;
        /// <summary>读档时 XML 是否作者提供了行为图；用于区分“未设置”与作者明确的 Ignore。</summary>
        [Unsaved] internal bool authoredBehavior;
        /// <summary>运行时由代码安装过策略（人员预设、无人机、玩家编辑），归一化不得覆盖。</summary>
        [Unsaved] internal bool behaviorInstalled;
        internal bool ExternalPolicy => externalPolicy;
        internal FleetPolicy Policy => policy;
        internal event Action PolicyChanged;
        public FleetBehaviorGraph behavior
        {
            get => policy?.Graph;
            set
            {
                if (externalPolicy) throw new InvalidOperationException("Edit the owning fleet policy.");
                BindPolicy(policy ?? new FleetPolicy(), false);
                policy.Install(value);
            }
        }

        internal void BindPolicy(FleetPolicy next, bool external)
        {
            if (policy == next && externalPolicy == external) return;
            if (policy != null)
            {
                policy.Resetting -= ResetExecution;
                policy.Changed -= NotifyPolicyChanged;
            }
            policy = next;
            externalPolicy = external;
            if (policy != null)
            {
                policy.Resetting += ResetExecution;
                policy.Changed += NotifyPolicyChanged;
            }
        }

        private void ResetExecution()
        {
            activeStateId = behavior?.InitialStateId;
            nodeFacts = null;
            Touch();
        }

        private void NotifyPolicyChanged() => PolicyChanged?.Invoke();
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
        public bool promoteFirstChild;
        public List<FleetMemberLink> members;

        public void Touch() => revision = revision == int.MaxValue ? 1 : revision + 1;

        internal void AddMembers(IEnumerable<DriveSubject> children)
        {
            Touch();
            members ??= new List<FleetMemberLink>();
            foreach (var child in children) members.Add(new FleetMemberLink(child, revision));
        }

        internal void RemoveMember(DriveSubject child)
        {
            if (members?.RemoveAll(link => link?.Subject == child) > 0) Touch();
        }

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent != null)
                authoredBehavior = Scribe.loader.curXmlParent["behavior"] != null;
            Scribe_Values.Look(ref revision, "revision", 1);
            Scribe_Values.Look(ref externalPolicy, "externalPolicy");
            if (!externalPolicy)
            {
                BindPolicy(policy ?? new FleetPolicy(), false);
                policy.ExposeData();
            }
            Scribe_Values.Look(ref activeStateId, "activeStateId");
            Scribe_Deep.Look(ref nodeFacts, "nodeFacts");
            Scribe_Values.Look(ref tacticalRole, "tacticalRole", FleetTacticalRole.Automatic);
            Scribe_Values.Look(ref sidePreference, "sidePreference", FleetSidePreference.Automatic);
            Scribe_Values.Look(ref followLayout, "followLayout", FleetFollowLayout.Wedge);
            Scribe_Values.Look(ref followSpacing, "followSpacing", 8f);
            Scribe_Values.Look(ref promoteFirstChild, "promoteFirstChild");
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
