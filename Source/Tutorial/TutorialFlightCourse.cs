using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace DeltaV
{
    internal sealed partial class DeltaVTutorialService
    {
        private const int FlightTicks = 30;
        private const int SalvageSteel = 75;
        private ShipBase TrainingShip => ShipRegistry.ShipByIdentity(new DriveSubject(0, Run.trainingShipId));

        private IEnumerable<Thing> FlightRoles()
        {
            if (Run == null) yield break;
            yield return Run.trainingConsole;
            yield return Run.cargoShelf;
            yield return Run.trainingPort;
            yield return Run.yardPort;
            yield return Run.giftConsole;
            yield return Run.giftEngine;
            yield return Run.rangeConsole;
            yield return Run.rangeTarget;
            yield return Run.rangePort;
        }

        private bool CheckFlightAssets()
        {
            if (Run.stage < TutorialStage.Design || Run.stage >= TutorialStage.Visit) return true;
            if (Run.trainingConsole?.Spawned != true || Run.cargoShelf?.Spawned != true
                || Run.trainingPort?.Spawned != true || Run.yardPort?.Spawned != true
                || Run.giftConsole?.Spawned != true || Run.giftEngine?.Spawned != true
                || (!Run.recoveryDocked && RecoveryTarget == null))
            { Fail("DeltaV_Tutorial_FlightAssetLost"); return false; }
            if (!TrainingShip.PlayerMayOperate)
            { Fail("DeltaV_Tutorial_TrainingAccessLost"); return false; }
            return true;
        }

        private void AdvanceFlight(TutorialStage stage)
        {
            Run.stage = stage;
            universe.QueueFrameAction(ShowBriefing);
        }

        private bool ReceiveFlight(string tag)
        {
            if (Run.stage == TutorialStage.Briefing && tag == Signal(Run.quest, "StartFlight"))
            {
                Run.stage = TutorialStage.PreparingFlight;
                Resume();
                return true;
            }
            if (Run.stage < TutorialStage.Design || Run.stage > TutorialStage.Visit) return false;
            if (!CheckFlightAssets()) return true;
            if (Run.stage == TutorialStage.Design && tag == Signal(Run.quest, "StartPractice"))
            {
                AdvanceFlight(TutorialStage.Flight);
                return true;
            }
            if (Run.stage == TutorialStage.Flight && tag == Signal(Run.quest, "CheckFlight"))
            {
                ShipBase ship = TrainingShip;
                SpaceObject frame = ship.IsValid ? universe.FrameOf(ship.Map) : null;
                if (Run.forwardTicks < FlightTicks || Run.lateralTicks < FlightTicks || Run.turnTicks < FlightTicks
                    || frame == null || frame.pose.velocity.magnitude > .15f || Mathf.Abs(frame.pose.angularVelocity) > .01f
                    || !ColonistAboard(ship))
                    Messages.Message("DeltaV_Tutorial_FlightProgress".Translate(Run.forwardTicks, Run.lateralTicks, Run.turnTicks),
                        Run.trainingConsole, MessageTypeDefOf.RejectInput, false);
                else AdvanceFlight(TutorialStage.Salvage);
                return true;
            }
            if (Run.stage == TutorialStage.Range && tag == Signal(Run.quest, "GoToShipyard"))
            {
                AdvanceFlight(TutorialStage.Visit);
                return true;
            }
            if (Run.stage == TutorialStage.Salvage && tag == Signal(Run.quest, "CheckSalvage"))
            {
                ShipBase ship = TrainingShip;
                bool shelfAboard = ship.IsValid && ShipRegistry.ShipOf(Run.cargoShelf).Identity == ship.Identity;
                int steel = shelfAboard ? Run.cargoShelf.AllSlotCells()
                    .SelectMany(c => c.GetThingList(Run.cargoShelf.Map)).Where(t => t.def == ThingDefOf.Steel).Sum(t => t.stackCount) : 0;
                if (!Run.recoveryDocked || steel < SalvageSteel || !ColonistAboard(ship))
                    Messages.Message("DeltaV_Tutorial_SalvageProgress".Translate(steel), Run.cargoShelf, MessageTypeDefOf.RejectInput, false);
                else AdvanceFlight(TutorialStage.Range);
                return true;
            }
            if (Run.stage == TutorialStage.Visit && tag == Signal(Run.quest, "AcceptShip"))
            {
                if (Find.ResearchManager.gravEngineInspected)
                    Find.SignalManager.SendSignal(new Signal(Signal(Run.quest, "Completed")));
                else Messages.Message("DeltaV_Tutorial_NeedVisit".Translate(), MessageTypeDefOf.RejectInput, false);
                return true;
            }
            return false;
        }

        private bool ColonistAboard(ShipBase ship) => ship?.IsValid == true && Run.colonists.Any(p =>
            p?.Spawned == true && !p.Dead && !p.Downed && p.Map == ship.Map && ship.HullCells.Contains(p.Position));

        // Called only after real player-controlled propulsion and integration, once per game tick.
        internal void ObserveFlight(DriveSubject subject, ShipPhysics.Command command, Vector2 force, float torque,
            float frameAngle, bool assistForward, bool assistLateral, bool assistTurn)
        {
            if (!Active || Run.stage != TutorialStage.Flight || subject != new DriveSubject(0, Run.trainingShipId)) return;
            ShipBase ship = TrainingShip;
            if (!ColonistAboard(ship) || ship.State != ShipDerivedState.FreeFlight) return;
            Vector2 input = SpaceTransform.RotateInverse(new Vector2(command.fx, command.fz), frameAngle);
            RecordFlightInput(Run, new ShipPhysics.Command { fx = assistForward ? 0f : input.x,
                fz = assistLateral ? 0f : input.y, torque = assistTurn ? 0f : command.torque },
                SpaceTransform.RotateInverse(force, frameAngle), torque);
        }

        internal static void RecordFlightInput(TutorialRunState run, ShipPhysics.Command command, Vector2 force, float torque)
        {
            if (Mathf.Abs(command.fx) > .1f && command.fx * force.x > .01f) run.forwardTicks = Math.Min(FlightTicks, run.forwardTicks + 1);
            if (Mathf.Abs(command.fz) > .1f && command.fz * force.y > .01f) run.lateralTicks = Math.Min(FlightTicks, run.lateralTicks + 1);
            if (Mathf.Abs(command.torque) > .1f && command.torque * torque > .01f) run.turnTicks = Math.Min(FlightTicks, run.turnTicks + 1);
        }

        internal void BindTrainingBerth(List<Thing> things)
        {
            Run.trainingConsole = things.Single(t => t.TryGetComp<CompDeltaVPilotConsole>() != null);
            var console = Run.trainingConsole.TryGetComp<CompDeltaVPilotConsole>();
            console.isPublicFacility = true;
            Run.trainingShipId = console.shipId;
            var ship = ShipRegistry.ShipOf(Run.trainingConsole);
            BindSceneShip(things, ship, Run.mentors, "DeltaV_Tutorial_TrainingShip");
            var trainThings = things.Where(t => ship.HullCells.Contains(t.Position)).ToList();
            Run.trainingPort = trainThings.OfType<Building_DockingPort>().Single(p => p.Rotation == Rot4.West);
            Run.berthDoor = things.OfType<Building_Door>().Single(d =>
                d.Position == Run.trainingPort.Position + Rot4.West.FacingCell * (BerthGap + 1));
            Run.cargoShelf = trainThings.OfType<Building_Storage>().Single();
            Run.cargoShelf.label = "DeltaV_Tutorial_CargoShelf".Translate();
            ConfigureCargo(Run.cargoShelf, StoragePriority.Critical);
            Run.comms = trainThings.OfType<Building_CommsConsole>().Single();
            if (!BerthConnected(Run.trainingPort, Run.berthDoor))
                throw new InvalidOperationException("Tutorial prefab has no usable training berth.");
        }

        private void BindSceneShip(List<Thing> things, ShipBase ship, Faction faction, string label)
        {
            if (!ship.IsValid) throw new InvalidOperationException("Tutorial prefab has no independent ship: " + label);
            var cells = ship.HullCells;
            foreach (Thing thing in things)
            {
                bool aboard = cells.Contains(thing.Position)
                    || thing is Building_DockingChannel channel && channel.port != null && cells.Contains(channel.port.Position);
                if (aboard && thing.def.CanHaveFaction) thing.SetFaction(faction);
            }
            foreach (IntVec3 cell in cells) ship.Map.areaManager.Home[cell] = faction == Faction.OfPlayer;
            universe.NoteStructureName(ship.Identity.key, label.Translate());
            universe.Controls.ReconcileOwner(ship.Identity.key);
        }

        private void CreateFlightCourse()
        {
            if (!Active || Run.stage != TutorialStage.PreparingFlight) return;
            universe.MapTransitions.RequireActive(nameof(CreateFlightCourse));
            try
            {
                // Resolve every required document before mutating the player's station.
                var salvage = MapPrefab.LoadRelative("Tutorial/Salvage.xml");
                var yard = MapPrefab.LoadRelative("Tutorial/ShipyardWithPrototypeShip.xml");
                SpaceObject station = universe.FrameOf(Run.station);
                Map salvageMap = CreateRemoteCourseMap(ShipPocketMapFactory.CompactSize(salvage.size), station, 0f);
                SpawnCoursePrefab(salvage, salvageMap, new IntVec3(12, 0, 12), "DeltaV_Tutorial_SalvageTarget");
                Run.salvageObjectId = universe.FrameOf(salvageMap).objectId;
                Map yardMap = CreateRemoteCourseMap(ShipPocketMapFactory.CompactSize(yard.size), station, 180f);
                universe.FrameOf(yardMap).sourcePrefabPath = "Tutorial/ShipyardWithPrototypeShip.xml";
                var yardThings = SpawnCoursePrefab(yard, yardMap, CoursePrefabOrigin, "DeltaV_Tutorial_Shipyard", Run.mentors, multipleShips: true);
                var crew = yardMap.mapPawns.SpawnedPawnsInFaction(Run.mentors).ToList();
                int expectedCrew = yard.thingEntries.Count(e => e.def.HasComp(typeof(CompPrefabPawnSpawner)));
                if (crew.Count != expectedCrew || expectedCrew == 0)
                    throw new InvalidOperationException($"Tutorial shipyard crew incomplete: {crew.Count}/{expectedCrew}.");
                Run.giftEngine = yardThings.OfType<Building_GravEngine>().Single();
                ShipBase giftShip = ShipRegistry.ShipOf(Run.giftEngine);
                Run.giftConsole = yardThings.Single(t => t.TryGetComp<CompDeltaVPilotConsole>() != null
                    && giftShip.HullCells.Contains(t.Position));
                var yardConsole = yardThings.Single(t => t.TryGetComp<CompDeltaVPilotConsole>() != null && t != Run.giftConsole);
                ShipBase yardShip = ShipRegistry.ShipOf(yardConsole);
                // The prototype extends the prefab canvas, but not the station crew's duty area.
                LordMaker.MakeNewLord(Run.mentors, new LordJob_DefendPoint(CellRect.FromCellList(yardShip.HullCells.ToList()).CenterCell,
                    wanderRadius: 50f, defendRadius: 60f, addFleeToil: false), yardMap, crew);
                BindSceneShip(yardThings, giftShip, Faction.OfPlayer, "DeltaV_Tutorial_PrototypeShip");
                BindSceneShip(yardThings, yardShip, Run.mentors, "DeltaV_Tutorial_Shipyard");
                Run.yardPort = yardThings.OfType<Building_DockingPort>().Single(p => p.Rotation == Rot4.West && yardShip.HullCells.Contains(p.Position));
                Building_DockingPort giftBerth = yardThings.OfType<Building_DockingPort>().Single(p => p.Rotation == Rot4.East && yardShip.HullCells.Contains(p.Position));
                Building_DockingPort giftPort = yardThings.OfType<Building_DockingPort>().Single(p => p.Rotation == Rot4.West && giftShip.HullCells.Contains(p.Position));
                CreateCombatRange(station);
                // Vanilla GravEngine has no power switch: no launch is ordered; normal player control remains available.
                if (Run.trainingShipId <= 0 || !giftShip.IsValid || !yardShip.IsValid || giftShip.Identity == yardShip.Identity)
                    throw new InvalidOperationException("Tutorial ships did not retain independent structure identities.");
                if (!BerthConnected(giftPort, giftBerth))
                    throw new InvalidOperationException("Tutorial prefab has no usable gift berth.");
                AdvanceFlight(TutorialStage.Design);
            }
            catch (Exception ex)
            {
                Log.Error("[DeltaV] Tutorial flight setup failed: " + ex);
                Fail("DeltaV_Tutorial_FlightSetupFailed");
            }
        }

        internal const int BerthGap = 3;
        private static readonly IntVec3 CoursePrefabOrigin =
            new IntVec3(ShipPocketMapFactory.StructureMargin, 0, ShipPocketMapFactory.StructureMargin);

        internal static IntVec3 BerthPortCell(IntVec3 hostPort, Rot4 hostFacing)
            => hostPort + hostFacing.FacingCell * (BerthGap + 1);

        internal static bool BerthConnected(Building_DockingPort shipPort, Building_Door hostDoor) =>
            shipPort?.Spawned == true && hostDoor?.Spawned == true && shipPort.Map == hostDoor.Map
            && (shipPort.ChannelExtended || (hostDoor is Building_DockingPort hostPort && hostPort.ChannelExtended))
            && hostDoor.Position == shipPort.Position + shipPort.Rotation.FacingCell * (BerthGap + 1);

        private Map CreateRemoteCourseMap(IntVec3 size, SpaceObject home, float lateralOffset)
        {
            Map map = CreateCourseMap(size, home.pose);
            SpaceObject frame = universe.FrameOf(map);
            int clearance = Mathf.CeilToInt(DeltaVMod.CurrentSettings.dockingCancelDistance)
                + DeltaVMod.CurrentSettings.worksiteMargin + ShipPocketMapFactory.StructureMargin;
            var footprint = CellRect.WholeMap(map).ExpandedBy(clearance);
            float archiveRadius = Mathf.Max(DeltaVMod.CurrentSettings.poiDeleteRadius,
                DeltaVMod.CurrentSettings.poiActiveRadius + 1f);
            // Reserve parking around home, then a full archive radius outside both map footprints.
            for (int attempt = 0; attempt < 128; attempt++)
            {
                frame.pose = CoursePose(home.pose, home.map.Size, size, clearance, archiveRadius, lateralOffset, attempt);
                if (!universe.objects.Any(g => g != frame && g.HasGravityRegion
                    && OrbitalWorkService.IntersectsGravity(frame, footprint, g))) return map;
            }
            throw new InvalidOperationException("No tutorial course location outside existing gravity regions.");
        }

        internal static SpacePose CoursePose(SpacePose home, IntVec3 homeSize, IntVec3 size,
            int clearance, float archiveRadius, float lateralOffset, int attempt)
        {
            float homeRadius = new Vector2(homeSize.x, homeSize.z).magnitude * .5f;
            float courseRadius = new Vector2(size.x, size.z).magnitude * .5f;
            var pose = SpaceTransform.RigidPointPose(home,
                new Vector2(homeRadius + clearance + archiveRadius + courseRadius + 64f + attempt * 128f, lateralOffset), 0f);
            pose.velocity = Vector2.zero;
            pose.angularVelocity = 0f;
            return pose;
        }

        private Map CreateCourseMap(IntVec3 size, SpacePose pose) => CreateCourseMap(size, _ => pose);

        private Map CreateCourseMap(IntVec3 size, Func<Map, SpacePose> pose)
        {
            Map map = ShipPocketMapFactory.Generate(size, universe)
                ?? throw new InvalidOperationException("Could not generate tutorial map.");
            universe.RegisterObject(new MapSpaceObject(universe.AllocateOwnerId(), map, pose(map)));
            return map;
        }

        private List<Thing> SpawnCoursePrefab(MapPrefabDocument doc, Map map, IntVec3 root, string label, Faction faction = null, bool multipleShips = false)
        {
            int ownerId = universe.AllocateOwnerId();
            var things = MapPrefab.Spawn(doc, map, root - PrefabUtility.GetRoot(IntVec3.Zero, doc.size, Rot4.North),
                faction ?? Faction.OfPlayer, ownerId, Rot4.North, universe);
            // Successful markers replace themselves with pawns outside the returned Thing list.
            int persistentCount = doc.thingEntries.Count(e => !e.def.comps.Any(c => typeof(CompPrefabMarker).IsAssignableFrom(c.compClass)));
            if (things.Count != persistentCount || things.Any(t => t.TryGetComp<CompPrefabMarker>() != null))
                throw new InvalidOperationException("Incomplete tutorial prefab: " + doc.name);
            foreach (Thing thing in things)
                if (thing.TryGetComp<CompDeltaVPilotConsole>() is CompDeltaVPilotConsole console
                    && ((!multipleShips && console.shipId != ownerId) || console.shipId <= 0 || !console.isMain))
                    throw new InvalidOperationException($"Tutorial prefab {doc.name}: expected primary owner {ownerId}, got {console.shipId}, main={console.isMain}.");
            foreach (Room room in things.Where(t => t.def.defName == "OxygenPump").Select(t => t.GetRoom()).Distinct())
            {
                if (room == null || room.ExposedToSpace || room.OpenRoofCount != 0)
                    throw new InvalidOperationException("Unsealed tutorial cabin: " + doc.name);
            }
            foreach (var foundation in doc.foundations)
            {
                IntVec3 cell = root + foundation.pos;
                if ((faction ?? Faction.OfPlayer) == Faction.OfPlayer) map.areaManager.Home[cell] = true;
                map.fogGrid.Unfog(cell);
            }
            // Owner names also identify unpiloted salvage after a shared-work merge.
            universe.NoteStructureName(ownerId, label.Translate());
            if (!things.Any(t => t.TryGetComp<CompDeltaVPilotConsole>() != null))
                universe.FrameOf(map).ambientLabel = label.Translate();
            return things;
        }

        private static void ConfigureCargo(Building_Storage shelf, StoragePriority priority)
        {
            StorageSettings settings = shelf.GetStoreSettings();
            settings.filter.SetDisallowAll();
            settings.filter.SetAllow(ThingDefOf.Steel, true);
            settings.Priority = priority;
        }
    }
}
