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
        internal readonly DriveSubject Subject;
        internal readonly DriveSubject Parent;
        internal readonly FleetCommandState Command;
        internal readonly FleetSubjectFacts Facts;
        internal bool IsRoot => Parent.key <= 0;

        internal FleetNodeView(DriveSubject subject, DriveSubject parent,
            FleetCommandState command, FleetSubjectFacts facts)
        {
            Subject = subject;
            Parent = parent;
            Command = command;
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
        private readonly Dictionary<DriveSubject, FleetCommandState> commands = new();
        private readonly Dictionary<DriveSubject, DriveSubject> parents = new();
        private readonly Dictionary<DriveSubject, FleetSubjectFacts> facts = new();
        private int nextRecoveryId = 1;
        private int observedShipRevision = -1;
        private bool rebuilding;

        internal FleetCommandService(UniverseManager universe)
        {
            this.universe = universe ?? throw new ArgumentNullException(nameof(universe));
        }

        internal bool Any => commands.Values.Any(command => command?.members?.Count > 0);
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

        internal FleetNodeView Node(DriveSubject subject)
        {
            EnsureLiveShipsCurrent();
            commands.TryGetValue(subject, out FleetCommandState command);
            parents.TryGetValue(subject, out DriveSubject parent);
            FleetSubjectFacts subjectFacts = Facts(subject);
            if (command == null && subjectFacts.Editable) command = subjectFacts.Command;
            return new FleetNodeView(subject, parent, command, subjectFacts);
        }

        internal bool TryGetParent(DriveSubject subject, out DriveSubject parent) =>
            parents.TryGetValue(subject, out parent);

        internal IReadOnlyList<DriveSubject> Children(DriveSubject subject) =>
            commands.TryGetValue(subject, out FleetCommandState command)
                ? (command.members ?? new List<FleetMemberLink>()).Select(link => link.Subject).ToList()
                : parents.Where(pair => pair.Value == subject).Select(pair => pair.Key).ToList();

        internal bool IsPhysicallyAboard(DriveSubject hostSubject, DriveSubject subject)
        {
            ShipBase host = ShipRegistry.ShipByIdentity(hostSubject);
            if (!host.IsValid) return false;
            if (subject == hostSubject) return true;
            ShipBase vessel = ShipRegistry.ShipByIdentity(subject);
            Thing thing = vessel.IsValid ? vessel.Anchor
                : subject.kind == DriveSubjectKind.Personnel ? ResolvePersonnel(subject.key) : null;
            return ShipRegistry.IsPhysicallyAboard(host, thing);
        }

        internal FleetCommandState StateFor(DriveSubject subject) =>
            commands.TryGetValue(subject, out FleetCommandState command) ? command : ResolveLive(subject).Command;

        /// <summary>Fleet target semantics use the subject's real current container even while it is parked.</summary>
        internal SpaceObject ContainerFor(DriveSubject subject)
        {
            if (subject.key <= 0) return universe.ObjectById(subject.objectId);
            SpaceObject active = subject.Resolve(universe);
            if (active != null) return active;
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (ship?.IsValid == true) return universe.FrameOf(ship.Map);
            if (subject.kind == DriveSubjectKind.Personnel)
            {
                Pawn pawn = ResolvePersonnel(subject.key);
                if (pawn?.MapHeld != null) return universe.FrameOf(pawn.MapHeld);
            }
            return universe.ObjectById(subject.objectId);
        }

        internal FleetSubjectFacts Facts(DriveSubject subject)
        {
            EnsureLiveShipsCurrent();
            if (facts.TryGetValue(subject, out FleetSubjectFacts cached)) return cached;
            FleetSubjectFacts live = ResolveLive(subject);
            if (live.Exists) return live;
            foreach (ArchivedSpaceObject archive in universe.objects.OfType<ArchivedSpaceObject>())
            {
                GlobeShipSummary summary = archive.globe?.ships?
                    .FirstOrDefault(ship => ship.Identity == subject);
                if (summary != null)
                    return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Archived,
                        summary.faction, summary.label.NullOrEmpty() ? subject.ToString() : summary.label);
                if (archive.PrimaryDriver == subject)
                    return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Archived,
                        archive.faction, archive.label.NullOrEmpty() ? subject.ToString() : archive.label);
            }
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
            for (DriveSubject ancestor = parent; ancestor.key > 0;)
            {
                if (ancestor == child) return "DeltaV_FleetErrorCycle".Translate();
                if (!parents.TryGetValue(ancestor, out ancestor)) break;
            }
            parentFacts.Command.members ??= new List<FleetMemberLink>();
            parentFacts.Command.members.Add(new FleetMemberLink(child, parentFacts.Command.revision + 1));
            parentFacts.Command.Touch();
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
            RemoveDirectLink(parentFacts.Command, child);
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RelationChanged, parent, child, detail: "detach");
            universe.Controls.ReconcileOwner(child);
            return true;
        }

        internal AcceptanceReport Reparent(Faction authority, DriveSubject child, DriveSubject nextParent)
        {
            parents.TryGetValue(child, out DriveSubject previous);
            if (previous == nextParent) return true;
            FleetSubjectFacts nextFacts = Facts(nextParent);
            FleetSubjectFacts childFacts = Facts(child);
            if (!nextFacts.Editable || !childFacts.Exists)
                return "DeltaV_FleetErrorSubjectMissing".Translate();
            if (!Compatible(nextParent, child)) return "DeltaV_FleetErrorType".Translate();
            if (authority == null || nextFacts.Faction != authority || childFacts.Faction != authority)
                return "DeltaV_FleetErrorFaction".Translate();
            for (DriveSubject ancestor = nextParent; ancestor.key > 0;)
            {
                if (ancestor == child) return "DeltaV_FleetErrorCycle".Translate();
                if (!parents.TryGetValue(ancestor, out ancestor)) break;
            }
            if (previous.key > 0)
            {
                FleetSubjectFacts oldFacts = Facts(previous);
                if (!oldFacts.Editable || oldFacts.Faction != authority)
                    return "DeltaV_FleetErrorUnauthorized".Translate();
                RemoveDirectLink(oldFacts.Command, child);
            }
            nextFacts.Command.members ??= new List<FleetMemberLink>();
            nextFacts.Command.members.Add(new FleetMemberLink(child, nextFacts.Command.revision + 1));
            nextFacts.Command.Touch();
            RebuildAndValidate();
            universe.FleetEvents.Publish(FleetEventKind.RelationChanged, nextParent, child,
                detail: previous.key > 0 ? $"reparent:{previous}" : "attach");
            universe.Controls.ReconcileOwner(child);
            return true;
        }

        internal void NotifyPermanentlyDestroyed(DriveSubject subject, FleetCommandState lostState)
        {
            if (subject.key <= 0) return;
            parents.TryGetValue(subject, out DriveSubject formerParent);
            FleetSubjectFacts lostFacts = Facts(subject);
            string label = lostFacts.Label;
            if (formerParent.key > 0 && commands.TryGetValue(formerParent, out FleetCommandState parentState))
                RemoveDirectLink(parentState, subject);
            List<DriveSubject> children = (lostState?.members ?? new List<FleetMemberLink>())
                .Where(link => link?.Subject.key > 0).Select(link => link.Subject).Distinct().ToList();
            RebuildAndValidate(subject);
            FleetEventEnvelope destroyed = universe.FleetEvents.Publish(FleetEventKind.SubjectDestroyed,
                subject, formerParent, value: children.Count, detail: label);
            if (formerParent.key > 0 && children.Count > 0
                && lostFacts.Faction?.def?.isPlayer == true)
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

        internal AcceptanceReport ResolveRecovery(FleetRecoveryProposal proposal, bool reconnect)
        {
            if (proposal == null || !universe.FleetRecoveries.Contains(proposal)) return false;
            AcceptanceReport result = true;
            if (reconnect)
            {
                FleetSubjectFacts parentFacts = Facts(proposal.FormerParent);
                if (!parentFacts.Editable) result = "DeltaV_FleetRecoveryParentMissing".Translate();
                else result = SpliceChildren(parentFacts.Faction, proposal.FormerParent,
                    proposal.Children.ToList());
            }
            universe.FleetRecoveries.Remove(proposal);
            return result;
        }

        private AcceptanceReport SpliceChildren(Faction authority, DriveSubject parent,
            IEnumerable<DriveSubject> source, long traceId = 0, long causeEventId = 0)
        {
            List<DriveSubject> children = source?.Where(child => child.key > 0).Distinct().ToList()
                ?? new List<DriveSubject>();
            FleetSubjectFacts parentFacts = Facts(parent);
            if (!parentFacts.Editable || authority == null || parentFacts.Faction != authority)
                return "DeltaV_FleetRecoveryParentMissing".Translate();
            foreach (DriveSubject child in children)
            {
                FleetSubjectFacts childFacts = Facts(child);
                if (!childFacts.Exists || childFacts.Faction != authority)
                    return "DeltaV_FleetErrorFaction".Translate();
                if (!Compatible(parent, child)) return "DeltaV_FleetErrorType".Translate();
                if (parents.ContainsKey(child)) return "DeltaV_FleetErrorAlreadyAssigned".Translate();
                for (DriveSubject ancestor = parent; ancestor.key > 0;)
                {
                    if (ancestor == child) return "DeltaV_FleetErrorCycle".Translate();
                    if (!parents.TryGetValue(ancestor, out ancestor)) break;
                }
            }
            if (children.Count == 0) return true;
            parentFacts.Command.members ??= new List<FleetMemberLink>();
            foreach (DriveSubject child in children)
                parentFacts.Command.members.Add(new FleetMemberLink(child,
                    parentFacts.Command.revision + 1));
            parentFacts.Command.Touch();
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
        { if (Relevant(obj)) RebuildAndValidate(); }

        internal void RefreshManagementSubjects() => RebuildAndValidate();

        private void EnsureLiveShipsCurrent()
        {
            if (!rebuilding && observedShipRevision != ShipRegistry.LiveShipRevision)
                RebuildAndValidate();
        }

        private static bool Relevant(SpaceObject obj) => obj != null
            && (obj.HasTag(SpaceObjectTag.Ship)
                || obj is ArchivedSpaceObject archive && archive.globe?.ships?.Count > 0);

        internal void RebuildAndValidate(DriveSubject omit = default)
        {
            if (rebuilding) return;
            rebuilding = true;
            try
            {
            commands.Clear();
            parents.Clear();
            facts.Clear();
            var archivedParents = new List<KeyValuePair<DriveSubject, DriveSubject>>();
            foreach (FleetSubjectFacts candidate in EnumerateLiveSubjects())
            {
                if (candidate.Subject == omit || !candidate.Exists || candidate.Command == null) continue;
                commands[candidate.Subject] = candidate.Command;
                facts[candidate.Subject] = candidate;
                ValidateStateShape(candidate.Command);
            }
            foreach (ArchivedSpaceObject archive in universe.objects.OfType<ArchivedSpaceObject>())
                foreach (GlobeShipSummary summary in archive.globe?.ships ?? Enumerable.Empty<GlobeShipSummary>())
                {
                    DriveSubject archived = summary.Identity;
                    if (archived == omit || facts.ContainsKey(archived)) continue;
                    facts[archived] = new FleetSubjectFacts(archived,
                        FleetSubjectRepresentation.Archived, summary.faction,
                        summary.label.NullOrEmpty() ? archived.ToString() : summary.label);
                    if (summary.fleetParentKey > 0)
                        archivedParents.Add(new KeyValuePair<DriveSubject, DriveSubject>(archived,
                            new DriveSubject(0, summary.fleetParentKey, summary.fleetParentKind)));
                }

            foreach (KeyValuePair<DriveSubject, FleetCommandState> pair in commands
                .OrderBy(item => item.Key.kind).ThenBy(item => item.Key.key))
            {
                DriveSubject parent = pair.Key;
                FleetCommandState command = pair.Value;
                var valid = new List<FleetMemberLink>();
                var direct = new HashSet<DriveSubject>();
                foreach (FleetMemberLink link in command.members ?? new List<FleetMemberLink>())
                {
                    DriveSubject child = link?.Subject ?? default;
                    if (child.key <= 0 || child == parent || !direct.Add(child) || child == omit) continue;
                    FleetSubjectFacts childFacts = Facts(child);
                    if (!childFacts.Exists || childFacts.Faction != facts[parent].Faction
                        || !Compatible(parent, child) || parents.ContainsKey(child)
                        || WouldCycle(parent, child)) continue;
                    parents[child] = parent;
                    valid.Add(link);
                }
                if (valid.Count != (command.members?.Count ?? 0))
                {
                    command.members = valid;
                    command.Touch();
                }
            }
            foreach (KeyValuePair<DriveSubject, DriveSubject> archived in archivedParents)
                if (!parents.ContainsKey(archived.Key)) parents[archived.Key] = archived.Value;
            foreach (KeyValuePair<DriveSubject, FleetCommandState> pair in commands)
                if ((pair.Value.members?.Count ?? 0) > 0 || parents.ContainsKey(pair.Key)
                    || pair.Value.behavior != null)
                    pair.Value.EnsureBehavior();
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
            command.behavior?.NormalizeMissingReferences(universe);
            if (command.behavior != null && command.behavior.State(command.activeStateId) == null)
                command.activeStateId = command.behavior.InitialStateId;
            if (command.revision < 1) command.revision = 1;
        }

        private static void RemoveDirectLink(FleetCommandState command, DriveSubject child)
        {
            if (command?.members == null) return;
            if (command.members.RemoveAll(link => link?.Subject == child) > 0) command.Touch();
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
            foreach (Pawn pawn in LivePersonnel())
            {
                DriveSubject subject = new DriveSubject(0, pawn.thingIDNumber, DriveSubjectKind.Personnel);
                if (!seen.Add(subject)) continue;
                CompPawnFleetCommand comp = pawn.TryGetComp<CompPawnFleetCommand>();
                if (comp == null) continue;
                yield return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Live,
                    pawn.Faction, pawn.LabelCap, comp.command);
            }
        }

        private FleetSubjectFacts ResolveLive(DriveSubject subject)
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(subject);
            if (ship.IsValid && ship.Identity == subject)
                return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Live,
                    ship.Faction, ship.Label, ship.FleetCommand);
            if (subject.kind == DriveSubjectKind.Personnel)
            {
                Pawn pawn = ResolvePersonnel(subject.key);
                if (pawn != null)
                    return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Live,
                        pawn.Faction, pawn.LabelCap, pawn.TryGetComp<CompPawnFleetCommand>()?.command);
            }
            return new FleetSubjectFacts(subject, FleetSubjectRepresentation.Missing, null, subject.ToString());
        }

        private static IEnumerable<Pawn> LivePersonnel()
        {
            var seen = new HashSet<int>();
            foreach (Pawn pawn in PawnsFinder.AllMaps)
                if (pawn != null && pawn.thingIDNumber > 0 && !pawn.Dead && !pawn.Destroyed
                    && pawn.MapHeld != null && seen.Add(pawn.thingIDNumber))
                    yield return pawn;
            if (Find.CurrentGravship == null) yield break;
            foreach (Pawn pawn in Find.CurrentGravship.Pawns)
                if (pawn != null && pawn.thingIDNumber > 0 && !pawn.Dead && !pawn.Destroyed
                    && seen.Add(pawn.thingIDNumber))
                    yield return pawn;
        }

        private static Pawn ResolvePersonnel(int thingId) =>
            thingId > 0 ? LivePersonnel().FirstOrDefault(pawn => pawn.thingIDNumber == thingId) : null;
    }
}
