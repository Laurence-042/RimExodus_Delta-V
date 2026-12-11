using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace DeltaV
{
    internal enum FleetSubjectRepresentation : byte { Missing, Live, Archived }

    internal readonly struct FleetSubjectFacts
    {
        internal readonly DriveSubject Subject;
        internal readonly FleetSubjectRepresentation Representation;
        internal readonly Faction Faction;
        internal readonly string Label;
        internal readonly FleetCommandState Command;
        internal bool Exists => Representation != FleetSubjectRepresentation.Missing;
        internal bool Editable => Representation == FleetSubjectRepresentation.Live && Command != null;

        internal FleetSubjectFacts(DriveSubject subject, FleetSubjectRepresentation representation,
            Faction faction, string label, FleetCommandState command = null)
        {
            Subject = subject;
            Representation = representation;
            Faction = faction;
            Label = label;
            Command = command;
        }
    }

    internal readonly struct FleetNodeView
    {
        internal DriveSubject Subject => Facts.Subject;
        internal readonly DriveSubject Parent;
        internal FleetCommandState Command => Facts.Command;
        internal readonly FleetSubjectFacts Facts;
        internal bool IsRoot => Parent.key <= 0;

        internal FleetNodeView(DriveSubject parent, FleetSubjectFacts facts)
        {
            Parent = parent;
            Facts = facts;
        }
    }

    public sealed class FleetRecoveryProposal : IExposable
    {
        public int id;
        public int lostKey, formerParentKey;
        public DriveSubjectKind lostKind, formerParentKind;
        public string lostLabel;
        public List<int> childKeys = new List<int>();
        public List<DriveSubjectKind> childKinds = new List<DriveSubjectKind>();

        public DriveSubject Lost => new DriveSubject(0, lostKey, lostKind);
        public DriveSubject FormerParent => new DriveSubject(0, formerParentKey, formerParentKind);
        public IEnumerable<DriveSubject> Children
        {
            get
            {
                int count = Math.Min(childKeys?.Count ?? 0, childKinds?.Count ?? 0);
                for (int i = 0; i < count; i++)
                    yield return new DriveSubject(0, childKeys[i], childKinds[i]);
            }
        }

        internal FleetRecoveryProposal() { }
        internal FleetRecoveryProposal(int id, DriveSubject lost, DriveSubject formerParent,
            string lostLabel, IEnumerable<DriveSubject> children)
        {
            this.id = id;
            lostKey = lost.key;
            lostKind = lost.kind;
            formerParentKey = formerParent.key;
            formerParentKind = formerParent.kind;
            this.lostLabel = lostLabel;
            foreach (DriveSubject child in children)
            {
                childKeys.Add(child.key);
                childKinds.Add(child.kind);
            }
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref lostKey, "lostKey");
            Scribe_Values.Look(ref lostKind, "lostKind", DriveSubjectKind.Foundation);
            Scribe_Values.Look(ref formerParentKey, "formerParentKey");
            Scribe_Values.Look(ref formerParentKind, "formerParentKind", DriveSubjectKind.Foundation);
            Scribe_Values.Look(ref lostLabel, "lostLabel");
            Scribe_Collections.Look(ref childKeys, "childKeys", LookMode.Value);
            Scribe_Collections.Look(ref childKinds, "childKinds", LookMode.Value);
            childKeys ??= new List<int>();
            childKinds ??= new List<DriveSubjectKind>();
        }
    }

    /// <summary>
    /// Per-game derived index over direct links stored by identity anchors. It never owns a
    /// second fleet record: editing a relationship mutates only the parent's direct-link list.
    /// </summary>
    internal sealed class FleetCommandService
    {
        private readonly UniverseManager universe;
        private readonly Dictionary<DriveSubject, DriveSubject> parents = new();
        private readonly Dictionary<DriveSubject, DriveSubject> roots = new();
        internal DriveSubject RootOf(DriveSubject member) =>
            roots.TryGetValue(member, out var root) ? root : member;
        private readonly Dictionary<DriveSubject, List<DriveSubject>> children = new();
        private readonly Dictionary<DriveSubject, ArchivedSpaceObject> archivedOwners = new();
        private readonly HashSet<int> targetObjects = new();
        private readonly Dictionary<DriveSubject, FleetSubjectFacts> facts = new();
        private readonly Dictionary<DriveSubject, FleetBehaviorRuntime> behaviors = new();
        internal FleetBehaviorRuntime BehaviorFor(DriveSubject subject) =>
            behaviors.TryGetValue(subject, out var behavior) ? behavior : null;

        internal void NotifyThreat(DriveSubject subject, DriveSubject target) =>
            BehaviorFor(subject)?.NotifyThreat(target);

        private void RefreshBehaviors()
        {
            bool Live(DriveSubject id) => facts.TryGetValue(id, out var node) && node.Editable;
            // 每艘有行为图的活体船都运行状态机；不再只为舰队关系和人员建立 runtime。
            var subjects = new HashSet<DriveSubject>(facts.Values
                .Where(node => node.Editable && node.Command?.behavior != null)
                .Select(node => node.Subject));
            foreach (DriveSubject id in parents.Keys.Where(Live)) subjects.Add(id);
            foreach (DriveSubject id in behaviors.Keys.Where(id => !subjects.Contains(id)).ToList())
            {
                if (!parents.ContainsKey(id) && Live(id)
                    && !universe.MapTransitions.IsActive)
                    behaviors[id].SetActive(ShipRegistry.ShipByIdentity(id), false);
                behaviors[id].Dispose();
                behaviors.Remove(id);
            }
            foreach (DriveSubject id in subjects)
            {
                ShipBase ship = ShipRegistry.ShipByIdentity(id);
                if (!ship.IsValid) continue;
                if (!behaviors.TryGetValue(id, out var runtime))
                    behaviors[id] = runtime = new FleetBehaviorRuntime(universe, id);
                runtime.Bind(ship);
                if (ship.HasActiveRepresentation) universe.Controls.For(ship);
                runtime.SetActive(ship, ShipControlService.FleetSelected(ship));
            }
        }

        internal void Dispose()
        {
            foreach (var behavior in behaviors.Values) behavior.Dispose();
            behaviors.Clear();
        }

        private int nextRecoveryId = 1;
        private int observedShipRevision = -1;
        private bool rebuilding;

        internal FleetCommandService(UniverseManager universe)
        {
            this.universe = universe ?? throw new ArgumentNullException(nameof(universe));
            universe.FleetEvents.Subscribe(FleetEventKind.ReleaseRequested, evt =>
            {
                if (evt.target.key > 0) return;
                foreach (var hangar in universe.FleetDrones.HangarsOf(evt.subject)) hangar.Release();
            });
            universe.FleetEvents.Subscribe(FleetEventKind.RecallRequested, evt =>
            {
                if (evt.target.key > 0) return;
                foreach (var hangar in universe.FleetDrones.HangarsOf(evt.subject)) hangar.Recall();
            });
        }

        internal bool Any => parents.Count > 0;
        internal IReadOnlyCollection<FleetNodeView> All
        {
            get
            {
                EnsureLiveShipsCurrent();
                return facts.Keys.OrderBy(subject => subject.kind).ThenBy(subject => subject.key)
                    .Select(Node).ToList();
            }
        }
        internal IReadOnlyList<FleetRecoveryProposal> Recoveries => universe.FleetRecoveries;

        private static long DisplayKey(DriveSubject id) => ((long)id.kind << 32) | (uint)id.key;

        internal IEnumerable<FleetNodeView> InDisplayOrder(IEnumerable<FleetNodeView> nodes) =>
            nodes.OrderBy(node => universe.fleetDisplayRanks.TryGetValue(DisplayKey(node.Subject), out int rank)
                    ? rank : int.MaxValue)
                .ThenBy(node => node.Facts.Label).ThenBy(node => node.Subject.kind).ThenBy(node => node.Subject.key);

        internal AcceptanceReport CheckDrop(Faction authority, DriveSubject child, DriveSubject target,
            TreePlacement placement, out DriveSubject parent)
        {
            parent = default;
            var source = Facts(child);
            if (!source.Editable || authority == null || source.Faction != authority)
                return "DeltaV_FleetErrorUnauthorized".Translate();
            if (placement != TreePlacement.RootEnd)
            {
                var anchor = Facts(target);
                if (!anchor.Exists || anchor.Faction != authority)
                    return "DeltaV_FleetErrorSubjectMissing".Translate();
                if (target == child) return "DeltaV_FleetErrorSelfLink".Translate();
                if (placement == TreePlacement.Inside) parent = target;
                else parents.TryGetValue(target, out parent);
            }
            parents.TryGetValue(child, out DriveSubject previous);
            return CheckMove(authority, child, previous, parent);
        }

        internal AcceptanceReport Drop(Faction authority, DriveSubject child, DriveSubject target, TreePlacement placement)
        {
            AcceptanceReport valid = CheckDrop(authority, child, target, placement, out DriveSubject parent);
            if (!valid.Accepted) return valid;
            var siblings = InDisplayOrder(All.Where(node => node.Parent == parent && node.Subject != child
                && node.Facts.Faction == authority)).Select(node => node.Subject).ToList();
            int index = siblings.Count;
            if (placement == TreePlacement.Before || placement == TreePlacement.After)
            {
                index = siblings.IndexOf(target);
                if (index < 0) return "DeltaV_FleetErrorSubjectMissing".Translate();
                if (placement == TreePlacement.After) index++;
            }
            using var batch = universe.FleetEvents.BeginBatch();
            parents.TryGetValue(child, out var previous);
            if (previous != parent)
            {
                var result = parent.key > 0 ? Reparent(authority, child, parent) : Detach(authority, child);
                if (!result.Accepted) return result;
            }
            siblings.Insert(index, child);
            for (int i = 0; i < siblings.Count; i++) universe.fleetDisplayRanks[DisplayKey(siblings[i])] = i;
            return true;
        }

        internal FleetNodeView Node(DriveSubject subject)
        {
            EnsureLiveShipsCurrent();
            parents.TryGetValue(subject, out DriveSubject parent);
            return new FleetNodeView(parent, Facts(subject));
        }

        internal bool TryGetParent(DriveSubject subject, out DriveSubject parent) =>
            parents.TryGetValue(subject, out parent);

        internal IReadOnlyList<DriveSubject> Children(DriveSubject subject) =>
            children.TryGetValue(subject, out var direct) ? direct : Array.Empty<DriveSubject>();

        internal bool IsPhysicallyAboard(DriveSubject hostSubject, DriveSubject subject)
        {
            ShipBase host = ShipRegistry.ShipByIdentity(hostSubject);
            if (!host.IsValid) return false;
            if (subject == hostSubject) return true;
            ShipBase vessel = ShipRegistry.ShipByIdentity(subject);
            return vessel.IsValid && ShipRegistry.IsPhysicallyAboard(host, vessel.Anchor);
        }

        internal FleetCommandState StateFor(DriveSubject subject) =>
            facts.TryGetValue(subject, out var node) && node.Editable ? node.Command : ResolveLive(subject).Command;

        internal static void InstallPolicy(FleetCommandState command, FleetBehaviorGraph graph)
        {
            command.behaviorInstalled = true;
            command.behavior = graph;
        }

        /// <summary>
        /// 非玩家船缺少作者行为时安装默认追击图（prefab、事件生成与运行时表示都走这里）；
        /// 作者行为图里缺少 hostileResponse 的节点补为追击。只补缺失，不覆盖作者明确的 Ignore。
        /// </summary>
        internal void NormalizeBehavior(SpaceObject container)
        {
            if (container?.map == null || container.map.Disposed) return;
            bool changed = false;
            foreach (ShipBase ship in ShipRegistry.AllShipsOnMap(container.map))
                changed |= NormalizeBehavior(ship);
            if (changed) RebuildAndValidate();
        }

        internal bool NormalizeBehavior(ShipBase ship)
        {
            if (ship?.IsValid != true || ship.Faction == null || ship.Faction == Faction.OfPlayer
                || ship.PlayerMayOperate) return false;
            FleetCommandState command = ship.FleetCommand;
            if (command == null || command.ExternalPolicy) return false;
            bool changed = false;
            if (!command.authoredBehavior && !command.behaviorInstalled)
            {
                FleetBehaviorGraph pursuit = ShipPursuitPreset.CreateGraph();
                if (pursuit != null) { InstallPolicy(command, pursuit); changed = true; }
            }
            changed |= command.behavior == null;
            command.EnsureBehavior();
            changed |= NormalizeHostileResponse(command.behavior);
            // NPC 船的默认控制任务就是自动舰队行为；图决定行为，撤退/守厂另行覆盖。
            if (ship.Control.task != PlayerAutoTaskKind.Fleet)
            {
                ship.Control.Select(PlayerAutoTaskKind.Fleet);
                changed = true;
            }
            return changed;
        }

        private static bool NormalizeHostileResponse(FleetBehaviorGraph graph)
        {
            bool changed = false;
            foreach (FleetBehaviorState state in graph?.states ?? Enumerable.Empty<FleetBehaviorState>())
                if (state?.config != null && !state.config.authoredHostileResponse
                    && state.config.hostileResponse == FleetHostileResponse.Ignore)
                {
                    state.config.hostileResponse = FleetHostileResponse.CoordinateWithLeader;
                    changed = true;
                }
            return changed;
        }

        /// <summary>Fleet target semantics use the subject's real current container even while it is parked.</summary>
        internal SpaceObject ContainerFor(DriveSubject subject)
        {
            if (subject.key <= 0) return universe.ObjectById(subject.objectId);
            SpaceObject active = subject.Resolve(universe);
            if (active != null) return active;
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (ship?.IsValid == true) return universe.FrameOf(ship.Map);
            return universe.ObjectById(subject.objectId);
        }

        internal FleetSubjectFacts Facts(DriveSubject subject)
        {
            EnsureLiveShipsCurrent();
            if (facts.TryGetValue(subject, out FleetSubjectFacts cached)) return cached;
            FleetSubjectFacts live = ResolveLive(subject);
            if (live.Exists) return live;
            return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Missing, null, subject.ToString());
        }

        internal AcceptanceReport Attach(Faction authority, DriveSubject parent, DriveSubject child)
        {
            if (parent == child || parent.key <= 0 || child.key <= 0)
                return "DeltaV_FleetErrorSelfLink".Translate();
            FleetSubjectFacts parentFacts = Facts(parent);
            FleetSubjectFacts childFacts = Facts(child);
            if (!parentFacts.Editable || !childFacts.Exists)
                return "DeltaV_FleetErrorSubjectMissing".Translate();
            if (!Compatible(parent, child)) return "DeltaV_FleetErrorType".Translate();
            if (authority == null || parentFacts.Faction != authority || childFacts.Faction != authority)
                return "DeltaV_FleetErrorFaction".Translate();
            if (parents.TryGetValue(child, out DriveSubject existing))
                return existing == parent ? (AcceptanceReport)true
                    : "DeltaV_FleetErrorAlreadyAssigned".Translate();
            if (WouldCycle(parent, child)) return "DeltaV_FleetErrorCycle".Translate();
            using var batch = universe.FleetEvents.BeginBatch();
            parentFacts.Command.AddMembers(new[] { child });
            universe.fleetDisplayRanks.Remove(DisplayKey(child));
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RelationChanged, parent, child, detail: "attach");
            universe.Controls.ReconcileOwner(child);
            return true;
        }

        internal AcceptanceReport Detach(Faction authority, DriveSubject child)
        {
            if (!parents.TryGetValue(child, out DriveSubject parent))
                return "DeltaV_FleetErrorNotMember".Translate();
            FleetSubjectFacts parentFacts = Facts(parent);
            if (!parentFacts.Editable || authority == null || parentFacts.Faction != authority)
                return "DeltaV_FleetErrorUnauthorized".Translate();
            using var batch = universe.FleetEvents.BeginBatch();
            parentFacts.Command.RemoveMember(child);
            universe.fleetDisplayRanks.Remove(DisplayKey(child));
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RelationChanged, parent, child, detail: "detach");
            universe.Controls.ReconcileOwner(child);
            return true;
        }

        internal AcceptanceReport Reparent(Faction authority, DriveSubject child, DriveSubject nextParent)
        {
            parents.TryGetValue(child, out DriveSubject previous);
            if (previous == nextParent) return true;
            if (nextParent.key <= 0) return "DeltaV_FleetErrorSubjectMissing".Translate();
            var valid = CheckMove(authority, child, previous, nextParent);
            if (!valid.Accepted) return valid;
            using var batch = universe.FleetEvents.BeginBatch();
            if (previous.key > 0) Facts(previous).Command.RemoveMember(child);
            Facts(nextParent).Command.AddMembers(new[] { child });
            universe.fleetDisplayRanks.Remove(DisplayKey(child));
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RelationChanged, nextParent, child,
                detail: previous.key > 0 ? $"reparent:{previous}" : "attach");
            universe.Controls.ReconcileOwner(child);
            return true;
        }

        private AcceptanceReport CheckMove(Faction authority, DriveSubject child, DriveSubject previous, DriveSubject nextParent)
        {
            if (previous.key > 0)
            {
                var oldFacts = Facts(previous);
                if (!oldFacts.Editable || oldFacts.Faction != authority)
                    return "DeltaV_FleetErrorUnauthorized".Translate();
            }
            if (nextParent.key <= 0) return true;
            FleetSubjectFacts nextFacts = Facts(nextParent);
            FleetSubjectFacts childFacts = Facts(child);
            if (!nextFacts.Editable || !childFacts.Exists)
                return "DeltaV_FleetErrorSubjectMissing".Translate();
            if (!Compatible(nextParent, child)) return "DeltaV_FleetErrorType".Translate();
            if (authority == null || nextFacts.Faction != authority || childFacts.Faction != authority)
                return "DeltaV_FleetErrorFaction".Translate();
            if (WouldCycle(nextParent, child)) return "DeltaV_FleetErrorCycle".Translate();
            return true;
        }

        internal void NotifyPermanentlyDestroyed(DriveSubject subject, FleetCommandState lostState)
        {
            if (subject.key <= 0) return;
            CaptureLoss(subject, lostState)?.Invoke();
        }

        internal Action CaptureLoss(DriveSubject subject, FleetCommandState lostState)
        {
            parents.TryGetValue(subject, out var formerParent);
            var lost = facts.TryGetValue(subject, out var indexed) ? indexed : Facts(subject);
            var survivors = lostState?.members?.Where(link => link?.Subject.key > 0)
                .Select(link => link.Subject).Distinct().ToList() ?? new List<DriveSubject>();
            var succession = lostState?.promoteFirstChild == true;
            var peers = succession ? InDisplayOrder(All.Where(n => n.Parent == formerParent
                && n.Facts.Faction == lost.Faction)).Select(n => n.Subject).ToList() : null;
            if (succession)
                survivors = InDisplayOrder(survivors.Select(Node)).Select(n => n.Subject).ToList();
            bool consumed = false;
            return () =>
            {
                if (consumed) return;
                consumed = true;
                CompleteLoss(subject, formerParent, lost.Label, lost.Faction, lostState, survivors, peers);
            };
        }

        private void CompleteLoss(DriveSubject subject, DriveSubject formerParent, string label,
            Faction faction, FleetCommandState lostState, List<DriveSubject> children, List<DriveSubject> peers)
        {
            using var batch = universe.FleetEvents.BeginBatch();
            if (peers != null && TryPromote(subject, formerParent, faction, label, lostState, children, peers))
                return;
            if (facts.TryGetValue(formerParent, out var parent)
                && !EditMembers(parent, command => command.RemoveMember(subject))) return;
            if (children.Count > 0)
            {
                foreach (var child in children) universe.fleetDisplayRanks.Remove(DisplayKey(child));
                lostState.members?.Clear();
                lostState.Touch();
            }
            universe.fleetDisplayRanks.Remove(DisplayKey(subject));
            RebuildAndValidate(subject);
            FleetEventEnvelope destroyed = universe.FleetEvents.Publish(FleetEventKind.SubjectDestroyed,
                subject, formerParent, value: children.Count, detail: label);
            if (formerParent.key > 0 && children.Count > 0
                && faction?.def?.isPlayer == true)
            {
                var proposal = new FleetRecoveryProposal(nextRecoveryId++, subject, formerParent, label, children);
                universe.FleetRecoveries.Add(proposal);
                universe.QueueFrameAction(() => Dialog_FleetRecovery.TryOpenNext(universe));
            }
            else if (formerParent.key > 0 && children.Count > 0)
            {
                FleetSubjectFacts parentFacts = Facts(formerParent);
                AcceptanceReport splice = SpliceChildren(parentFacts.Faction, formerParent, children,
                    destroyed.traceId, destroyed.eventId);
                if (!splice.Accepted && DeltaVLog.Enabled(DeltaVLogModule.Fleet))
                    DeltaVLog.Message(DeltaVLogModule.Fleet,
                        $"NPC fleet splice rejected after {subject}: {splice.Reason}");
            }
        }

        private bool TryPromote(DriveSubject lost, DriveSubject parent, Faction faction, string label,
            FleetCommandState lostState, List<DriveSubject> childrenInOrder, List<DriveSubject> peers)
        {
            if (faction == null) return false;
            var survivors = childrenInOrder.Where(id => Facts(id) is var f && f.Exists && f.Faction == faction
                && (f.Representation == FleetSubjectRepresentation.Archived || ResolveLive(id).Exists)
                && (!parents.TryGetValue(id, out var current) || current == lost)).ToList();
            if (survivors.Count == 0) return false;
            DriveSubject successor = survivors[0];
            FleetSubjectFacts next = Facts(successor);
            FleetSubjectFacts grandparent = Facts(parent);
            if (parent.key > 0 && (!grandparent.Exists || grandparent.Faction != faction
                || WouldCycle(parent, successor))) return false;
            var transferred = survivors.Skip(1).ToList();
            var ordered = InDisplayOrder(Children(successor).Select(Node)).Select(n => n.Subject)
                .Concat(transferred).ToList();
            // Stage the successor first. A second archived anchor can fail to write.
            archivedOwners.TryGetValue(successor, out var archive);
            string previousPayload = archive?.mapData;
            var oldLinks = next.Command?.members?.ToList();
            int oldRevision = next.Command?.revision ?? 0;
            bool oldOption = next.Command?.promoteFirstChild == true;
            if (!EditMembers(next, command =>
            {
                command.promoteFirstChild = true;
                command.AddMembers(transferred);
            })) return false;
            if (parent.key > 0 && !EditMembers(grandparent, command =>
            {
                command.RemoveMember(lost);
                command.AddMembers(new[] { successor });
            }))
            {
                if (archive != null)
                {
                    archive.mapData = previousPayload;
                    archive.fleetAnchors = null;
                }
                else
                {
                    next.Command.members = oldLinks;
                    next.Command.promoteFirstChild = oldOption;
                    next.Command.revision = oldRevision;
                }
                return false;
            }
            lostState.members?.Clear();
            lostState.Touch();
            universe.fleetDisplayRanks.Remove(DisplayKey(lost));
            for (int i = 0; i < peers.Count; i++)
                universe.fleetDisplayRanks[DisplayKey(peers[i] == lost ? successor : peers[i])] = i;
            for (int i = 0; i < ordered.Count; i++)
                universe.fleetDisplayRanks[DisplayKey(ordered[i])] = i;
            RebuildAndValidate(lost);
            var death = universe.FleetEvents.Publish(FleetEventKind.SubjectDestroyed, lost, parent,
                value: survivors.Count, detail: label);
            foreach (var child in survivors)
            {
                universe.FleetEvents.Publish(FleetEventKind.RelationChanged, child == successor ? parent : successor,
                    child, detail: "succession", traceId: death.traceId, causeEventId: death.eventId);
                universe.Controls.ReconcileOwner(child);
            }
            return true;
        }

        internal AcceptanceReport ResolveRecovery(FleetRecoveryProposal proposal, bool reconnect)
        {
            if (proposal == null || !universe.FleetRecoveries.Contains(proposal)) return false;
            AcceptanceReport result = true;
            if (reconnect)
            {
                FleetSubjectFacts parentFacts = Facts(proposal.FormerParent);
                if (!parentFacts.Exists) result = "DeltaV_FleetRecoveryParentMissing".Translate();
                else result = SpliceChildren(parentFacts.Faction, proposal.FormerParent,
                    proposal.Children.ToList());
            }
            if (result.Accepted || !archivedOwners.ContainsKey(proposal.FormerParent)) universe.FleetRecoveries.Remove(proposal);
            return result;
        }

        private AcceptanceReport SpliceChildren(Faction authority, DriveSubject parent,
            IEnumerable<DriveSubject> source, long traceId = 0, long causeEventId = 0)
        {
            List<DriveSubject> children = source?.Where(child => child.key > 0).Distinct().ToList()
                ?? new List<DriveSubject>();
            FleetSubjectFacts parentFacts = Facts(parent);
            if (!parentFacts.Exists || authority == null || parentFacts.Faction != authority)
                return "DeltaV_FleetRecoveryParentMissing".Translate();
            foreach (DriveSubject child in children)
            {
                FleetSubjectFacts childFacts = Facts(child);
                if (!childFacts.Exists || childFacts.Faction != authority)
                    return "DeltaV_FleetErrorFaction".Translate();
                if (!Compatible(parent, child)) return "DeltaV_FleetErrorType".Translate();
                if (parents.ContainsKey(child)) return "DeltaV_FleetErrorAlreadyAssigned".Translate();
                if (WouldCycle(parent, child)) return "DeltaV_FleetErrorCycle".Translate();
            }
            if (children.Count == 0) return true;
            using var batch = universe.FleetEvents.BeginBatch();
            if (!EditMembers(parentFacts, command => command.AddMembers(children))) return false;
            foreach (var child in children) universe.fleetDisplayRanks.Remove(DisplayKey(child));
            RebuildAndValidate();
            foreach (DriveSubject child in children)
            {
                universe.FleetEvents.Publish(FleetEventKind.RelationChanged, parent, child,
                    detail: "splice", traceId: traceId, causeEventId: causeEventId);
                universe.Controls.ReconcileOwner(child);
            }
            return true;
        }

        internal void NotifySubjectChanged(DriveSubject subject) => RebuildAndValidate();
        internal void NotifyRepresentationChanged(SpaceObject previous, SpaceObject current)
        {
            if (!Relevant(previous) && !Relevant(current)) return;
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RepresentationChanged,
                current?.PrimaryDriver ?? default, previous?.PrimaryDriver ?? default);
        }
        internal void NotifyObjectRegistered(SpaceObject obj)
        { if (Relevant(obj)) RebuildAndValidate(); }
        internal void NotifyObjectUnregistered(SpaceObject obj)
        { if (Relevant(obj) || obj != null && targetObjects.Contains(obj.objectId)) RebuildAndValidate(); }

        internal void RefreshManagementSubjects() => RebuildAndValidate();

        private void EnsureLiveShipsCurrent()
        {
            if (!rebuilding && observedShipRevision != ShipRegistry.LiveShipRevision)
                RebuildAndValidate();
        }

        private static bool Relevant(SpaceObject obj) => obj != null
            && (obj is MapSpaceObject { PersonnelPawn: not null } || obj.HasTag(SpaceObjectTag.Ship)
                || obj is ArchivedSpaceObject);

        internal void RebuildAndValidate(DriveSubject omit = default)
        {
            if (rebuilding) return;
            rebuilding = true;
            try
            {
                var archives = universe.objects.OfType<ArchivedSpaceObject>().ToList();
                // Resolve every archive before replacing the index or pruning any live link.
                foreach (var archive in archives)
                {
                    if (archive.mapData.NullOrEmpty()) continue;
                    try { _ = archive.FleetAnchors; }
                    catch (Exception ex)
                    {
                        Log.ErrorOnce($"[DeltaV] Cannot read fleet anchors from archive #{archive.objectId}: {ex}",
                            Gen.HashCombineInt(0x4f21ad, archive.objectId));
                        return;
                    }
                }
                parents.Clear();
                children.Clear();
                facts.Clear();
                archivedOwners.Clear();
                targetObjects.Clear();
                foreach (var candidate in EnumerateLiveSubjects())
                {
                    if (candidate.Subject == omit || !candidate.Exists || candidate.Command == null) continue;
                    facts[candidate.Subject] = candidate;
                    ValidateStateShape(candidate.Command);
                }
                foreach (var archive in archives)
                {
                    if (archive.mapData.NullOrEmpty()) continue;
                    foreach (var entry in archive.FleetAnchors.Values)
                    {
                        var id = entry.facts.Subject;
                        if (id == omit || facts.ContainsKey(id)) continue;
                        facts[id] = entry.facts;
                        archivedOwners[id] = archive;
                    }
                }
                foreach (var parent in facts.Keys.OrderBy(id => id.kind).ThenBy(id => id.key))
                {
                    var command = facts[parent].Command;
                    var members = command?.members;
                    if (command == null) members = archivedOwners[parent].FleetAnchors[parent].members;
                    if (members == null || members.Count == 0) continue;
                    var valid = new List<FleetMemberLink>();
                    foreach (var link in members)
                    {
                        var child = link?.Subject ?? default;
                        if (child.key <= 0 || child == omit || child == parent) continue;
                        if (!facts.TryGetValue(child, out var childFacts))
                        {
                            if (universe.MapTransitions.IsActive || Scribe.mode != LoadSaveMode.Inactive)
                                valid.Add(link);
                            continue;
                        }
                        if (childFacts.Faction != facts[parent].Faction || parents.ContainsKey(child)
                            || WouldCycle(parent, child)) continue;
                        parents.Add(child, parent);
                        if (!children.TryGetValue(parent, out var direct))
                            children[parent] = direct = new List<DriveSubject>();
                        direct.Add(child);
                        valid.Add(link);
                    }
                    if (command != null && valid.Count != members.Count)
                    {
                        command.members = valid;
                        command.Touch();
                    }
                }
                roots.Clear();
                var pending = new Stack<DriveSubject>();
                foreach (var root in children.Keys)
                {
                    if (parents.ContainsKey(root)) continue;
                    pending.Push(root);
                    while (pending.Count > 0)
                    {
                        var member = pending.Pop();
                        roots[member] = root;
                        if (children.TryGetValue(member, out var members))
                            foreach (var child in members) pending.Push(child);
                    }
                }
                foreach (var node in facts.Values)
                    if (node.Editable && (node.Command.members?.Count > 0 || parents.ContainsKey(node.Subject)
                        || node.Command.behavior != null))
                        node.Command.EnsureBehavior();
                RefreshBehaviors();
                universe.FleetRecoveries.RemoveAll(proposal => proposal == null || proposal.id <= 0
                    || proposal.FormerParent.key <= 0 || !Facts(proposal.FormerParent).Exists);
                if (universe.FleetRecoveries.Count > 0)
                    nextRecoveryId = Math.Max(nextRecoveryId, universe.FleetRecoveries.Max(item => item.id) + 1);
            }
            finally
            {
                observedShipRevision = ShipRegistry.LiveShipRevision;
                rebuilding = false;
            }
        }

        private bool WouldCycle(DriveSubject parent, DriveSubject child)
        {
            for (DriveSubject ancestor = parent; ancestor.key > 0;)
            {
                if (ancestor == child) return true;
                if (!parents.TryGetValue(ancestor, out ancestor)) return false;
            }
            return false;
        }

        // Every command anchor participates in the same tree. Representation-specific behavior
        // belongs to execution adapters, not to the relationship model.
        private static bool Compatible(DriveSubject parent, DriveSubject child) =>
            parent.key > 0 && child.key > 0;

        private void ValidateStateShape(FleetCommandState command)
        {
            if (command.behavior != null)
            {
                if (Scribe.mode == LoadSaveMode.Inactive && command.behavior.NormalizeMissingReferences(universe) > 0)
                    command.Policy.Install(command.behavior);
                foreach (var target in command.behavior.Targets())
                    if (target.kind == FleetTargetSelectorKind.SpecificSpaceObject) targetObjects.Add(target.objectId);
            }
            if (command.behavior != null && command.behavior.State(command.activeStateId) == null)
                command.activeStateId = command.behavior.InitialStateId;
            if (command.revision < 1) command.revision = 1;
        }

        private bool EditMembers(FleetSubjectFacts parent, Action<FleetCommandState> edit)
        {
            if (!parent.Editable)
                return archivedOwners.TryGetValue(parent.Subject, out var archive)
                    && ArchivedMapStore.EditMembers(archive, parent.Subject, edit);
            edit(parent.Command);
            return true;
        }

        private IEnumerable<FleetSubjectFacts> EnumerateLiveSubjects()
        {
            var seen = new HashSet<DriveSubject>();
            foreach (ShipBase ship in ShipRegistry.AllLiveShips)
            {
                if (!ship.IsValid || !seen.Add(ship.Identity)) continue;
                yield return new FleetSubjectFacts(ship.Identity, FleetSubjectRepresentation.Live,
                    ship.Faction, ship.Label, ship.FleetCommand);
            }
        }

        private FleetSubjectFacts ResolveLive(DriveSubject subject)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (ship.IsValid && ship.Identity == subject)
                return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Live,
                    ship.Faction, ship.Label, ship.FleetCommand);
            return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Missing, null, subject.ToString());
        }
    }

    /// <summary>非玩家船未提供行为图时的默认追击策略；缺少内容包或文件时只报错并保持无策略。</summary>
    internal static class ShipPursuitPreset
    {
        private static FleetBehaviorGraph template;
        private static bool failed;

        internal static FleetBehaviorGraph CreateGraph()
        {
            if (template == null && !failed)
            {
                try
                {
                    template = FleetBehaviorGraphFile.Load(System.IO.Path.Combine(
                        DeltaVResourceCatalog.ModRootDirectory, "Common", "FleetBehaviors", "Basic",
                        "Pursuit.xml")).graph;
                }
                catch (Exception ex)
                {
                    failed = true;
                    Log.Warning("[DeltaV] Default pursuit behavior is unavailable: " + ex.Message);
                }
            }
            return template?.Clone();
        }
    }
}
