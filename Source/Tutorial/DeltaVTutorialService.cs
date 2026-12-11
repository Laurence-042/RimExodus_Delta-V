using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    internal sealed partial class DeltaVTutorialService
    {
        private readonly UniverseManager universe;
        private bool resumeQueued;
        private bool subscribed;
        // Only spans native new-game preparation and initial casket placement.
        internal List<Pawn> UnselectedCrew { get; } = new List<Pawn>();
        internal DeltaVTutorialService(UniverseManager universe)
        {
            this.universe = universe;
            if (Run?.quest != null && !Run.quest.Historical && Run.stage != TutorialStage.Ended) Subscribe();
        }
        private void Subscribe()
        {
            if (subscribed) return;
            subscribed = true;
            universe.Missions.FlightObserved += ObserveFlight;
            universe.Missions.DockPreparing += PrepareDockWitness;
        }
        internal Action PrepareDockWitness(DriveSubject subject, Map map)
        {
            var expected = Run;
            if (!Active || map == null || RecoveryTarget?.map != map
                || subject != new DriveSubject(0, expected.trainingShipId)) return null;
            // Both transfer paths invoke this only once their placement has committed.
            return () =>
            {
                if (Run == expected && Active)
                    expected.recoveryDocked = true;
            };
        }
        internal TutorialRunState Run => universe.tutorialRun;
        internal bool Active => Current.Game?.GetComponent<UniverseManager>() == universe
            && Run != null && Run.stage != TutorialStage.Ended && Run.quest != null && !Run.quest.Historical;
        internal static string Signal(Quest quest, string suffix) => $"Quest{quest.id}.DeltaVTutorial.{suffix}";

        internal void RegisterQuest(Quest quest)
        {
            if (Run == null || Run.quest != null) throw new InvalidOperationException("Tutorial quest requires one initialized arrival and cannot be duplicated.");
            Run.quest = quest;
            Subscribe();
        }

        internal void Resume()
        {
            if (Run == null || resumeQueued) return;
            var expected = Run;
            resumeQueued = true;
            void Continue()
            {
                resumeQueued = false;
                if (Current.Game?.GetComponent<UniverseManager>() != universe || Run != expected || !Active) return;
                if (Run.stage == TutorialStage.PreparingFlight) { CreateFlightCourse(); return; }
                if (Run.stage != TutorialStage.AwaitingWake) return;
                if (Run.station == null || Run.station.Disposed || Run.caskets == null || Run.colonists == null)
                { Fail("DeltaV_Tutorial_MissingArrival"); return; }
                if (Run.trainingConsole?.Spawned != true)
                { Fail("DeltaV_Tutorial_BerthUnavailable"); return; }
                if (!BerthConnected(Run.trainingPort, Run.berthDoor))
                { Fail("DeltaV_Tutorial_BerthUnavailable"); return; }
                // The arrival owns these exact pawns. Never create replacement colonists on reload.
                foreach (var casket in Run.caskets)
                    if (casket?.Spawned == true && casket.GetDirectlyHeldThings().Any(t => Run.colonists.Contains(t as Pawn))) casket.Open();
                if (Run.colonists.Any(p => p == null || p.Dead || !p.Spawned || p.Map != Run.station))
                { Fail("DeltaV_Tutorial_WakeFailed"); return; }
                Run.caskets.Clear();
                Run.stage = TutorialStage.Welcome;
                ShowBriefing();
            }
            if (Run.stage == TutorialStage.PreparingFlight) universe.QueueMapTransition(Continue);
            else universe.QueueFrameAction(Continue);
        }

        internal string Description => Run == null ? null : ("DeltaV_Tutorial_Stage_" + Run.stage).Translate();

        private SpaceObject RecoveryTarget => Run?.salvageObjectId > 0 ? universe.ObjectById(Run.salvageObjectId) : null;

        // 星象仪通用目标列表读取此属性；教程不再提供额外的“设定航线”Gizmo。
        internal GlobeTarget NavigationTarget
        {
            get
            {
                if (!Active || (Run.stage != TutorialStage.Salvage && Run.stage != TutorialStage.Range
                    && Run.stage != TutorialStage.Visit)) return null;
                if (Run.stage == TutorialStage.Salvage && !Run.recoveryDocked)
                    return RecoveryTarget is SpaceObject target ? new GlobeTarget { objectId = target.objectId } : null;
                Thing role = Run.stage switch
                {
                    TutorialStage.Salvage => Run.trainingConsole,
                    TutorialStage.Visit => Run.yardPort,
                    _ => Run.rangePort
                };
                return role?.Spawned == true ? MissionTarget.Of(universe, role).Navigation : null;
            }
        }

        internal IEnumerable<GlobalTargetInfo> Targets
        {
            get
            {
                if (!Active) yield break;
                if (Run.comms?.Spawned == true) yield return Run.comms;
                foreach (Thing role in FlightRoles())
                    if (role?.Spawned == true) yield return role;
                if (!Run.recoveryDocked && RecoveryTarget?.map is Map recoveryMap && !recoveryMap.Disposed)
                    yield return new GlobalTargetInfo(recoveryMap.Center, recoveryMap);
                foreach (Pawn pawn in Run.colonists ?? Enumerable.Empty<Pawn>())
                    if (pawn?.Spawned == true) yield return pawn;
                foreach (var casket in Run.caskets ?? Enumerable.Empty<Building_CryptosleepCasket>())
                    if (casket?.Spawned == true) yield return casket;
            }
        }

        internal bool CanShowOpeningNote(ISelectable target) => Active && Run.stage == TutorialStage.Welcome
            && Run.colonists?.Count > 0 && ReferenceEquals(target, Run.colonists[0]);

        internal void ShowBriefing()
        {
            if (!Active || Run.stage == TutorialStage.AwaitingWake) return;
            if ((Run.stage == TutorialStage.Welcome || Run.stage == TutorialStage.Inquiry) && Run.comms?.Spawned != true)
            { Fail("DeltaV_Tutorial_CommsLost"); return; }
            if (!CheckFlightAssets()) return;
            // Vanilla Dialog closes and emits a fresh signal; phase-specific replies reject stale windows.
            if (Find.WindowStack.IsOpen<Dialog_NodeTree>()) return;
            Find.SignalManager.SendSignal(new Signal(Signal(Run.quest, "Show" + Run.stage)));
        }

        internal void Receive(Quest quest, string tag)
        {
            if (!Active || Run.quest != quest) return;
            if (Run.stage == TutorialStage.Inquiry && (tag == Signal(quest, "AskPurpose")
                || tag == Signal(quest, "DeferInquiry"))) GrantPortableCommunicator();
            // Acknowledgement leaves the captain free to act; only real communication advances arrival.
            if (tag == Signal(quest, "Defer" + Run.stage)) return;
            if (tag == Signal(quest, "AcceptWelcome") && Run.stage == TutorialStage.Welcome)
            {
                return;
            }
            else if (Run.stage == TutorialStage.Inquiry && tag == Signal(quest, "AskPurpose"))
            {
                Run.stage = TutorialStage.Briefing;
                universe.QueueFrameAction(ShowBriefing);
            }
            else if (ReceiveFlight(tag)) { }
        }

        internal bool ReceiveComms(Faction faction, Pawn negotiator, DeltaVCommsSource source, Thing sourceThing)
        {
            if (!Active || faction != Run.mentors || !HasCommsDialogue(Run.stage)
                || (negotiator?.IsColonistPlayerControlled != true
                    && !Run.colonists.Any(p => ReferenceEquals(p, negotiator)))
                || !ValidCommsSource(negotiator, source, sourceThing)) return false;
            if (Run.stage == TutorialStage.Welcome) Run.stage = TutorialStage.Inquiry;
            ShowBriefing();
            return true;
        }

        private static bool HasCommsDialogue(TutorialStage stage) => stage == TutorialStage.Welcome
            || stage == TutorialStage.Inquiry || stage == TutorialStage.Briefing || stage == TutorialStage.Design
            || stage == TutorialStage.Flight || stage == TutorialStage.Salvage || stage == TutorialStage.Range
            || stage == TutorialStage.Visit;

        private static bool ValidCommsSource(Pawn negotiator, DeltaVCommsSource source, Thing sourceThing)
        {
            if (source == DeltaVCommsSource.InternalCommunicator)
                return sourceThing?.def == DeltaVDefOf.DeltaV_PortableCommunicator
                    && sourceThing.ParentHolder is Pawn_ApparelTracker apparel && apparel.pawn == negotiator;
            if (sourceThing is not Building_CommsConsole console) return false;
            return negotiator.CurJobDef == JobDefOf.UseCommsConsole && negotiator.CurJob.targetA.Thing == console
                && console.Spawned && console.CanUseCommsNow && negotiator.Position == console.InteractionCell;
        }

        private void GrantPortableCommunicator()
        {
            if (Run.portableCommunicatorGranted) return;
            if (Run.comms?.Spawned != true)
            {
                Fail("DeltaV_Tutorial_CommsLost");
                return;
            }
            Thing communicator = ThingMaker.MakeThing(DeltaVDefOf.DeltaV_PortableCommunicator);
            if (!GenPlace.TryPlaceThing(communicator, Run.comms.InteractionCell, Run.comms.Map, ThingPlaceMode.Near))
            {
                communicator.Destroy();
                Messages.Message("DeltaV_Tutorial_CommunicatorDropFailed".Translate(), Run.comms,
                    MessageTypeDefOf.RejectInput, false);
                return;
            }
            Run.portableCommunicatorGranted = true;
            Messages.Message("DeltaV_Tutorial_CommunicatorDropped".Translate(), communicator,
                MessageTypeDefOf.PositiveEvent, false);
        }

        private Faction MentorFaction => Run?.mentors ?? Find.FactionManager?.AllFactions
            .FirstOrDefault(f => f.def == DeltaVDefOf.DeltaV_OrbitalPioneers);

        internal bool CanContactMentors => MentorFaction != null;

        internal void ContactMentors(Pawn negotiator, Thing communicator)
        {
            Faction faction = MentorFaction;
            if (faction == null)
            {
                Messages.Message("DeltaV_PortableCommunicator_NoContact".Translate(), communicator,
                    MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (!ReceiveComms(faction, negotiator, DeltaVCommsSource.InternalCommunicator, communicator))
                faction.TryOpenComms(negotiator);
        }

        internal void Ended(Quest quest)
        {
            if (Run?.quest != quest) return;
            universe.Missions.FlightObserved -= ObserveFlight;
            universe.Missions.DockPreparing -= PrepareDockWitness;
            subscribed = false;
            Run.stage = TutorialStage.Ended;
            Run.caskets?.Clear();
            Run.colonists?.Clear();
            Run.station = null;
            Run.comms = null;
            Run.mentors = null;
            Run.berthDoor = null;
            Run.trainingConsole = Run.giftConsole = null;
            Run.rangeConsole = Run.rangeTarget = null;
            Run.cargoShelf = null;
            Run.salvageObjectId = 0;
            Run.trainingPort = Run.yardPort = Run.rangePort = null;
            Run.giftEngine = null;
        }

        internal void EndForSceneReset()
        {
            if (!Active) return;
            Quest quest = Run.quest;
            quest.End(QuestEndOutcome.Unknown, sendLetter: false, playSound: false);
            Ended(quest);
        }

        private void Fail(string key)
        {
            Messages.Message(key.Translate(), MessageTypeDefOf.NegativeEvent, false);
            Find.SignalManager.SendSignal(new Signal(Signal(Run.quest, "Failed")));
        }
    }
}
