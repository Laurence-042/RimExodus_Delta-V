using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;
using RimWorld;

namespace DeltaV
{
    public sealed partial class PlayerShipController
    {
        private ShipControlState Control => Runtime.Vessel.Control;
        private PlayerAutoTaskKind autoTask => Control.task;
        private PlayerNavigationTarget navigationTarget => Control.navigationTarget;
        private int taskRevision;
        internal PlayerAutoTaskKind AutoTask => autoTask;
        internal bool HasActiveAutoTask => autoTask != PlayerAutoTaskKind.Drift
            || universe.Autopilot.IsActive(OwnerId);
        internal bool ManualControl => Control.controlMode == ShipControlMode.Manual;
        internal string AutoTaskLabel => TaskName(autoTask);

        private static string TaskName(PlayerAutoTaskKind task) => task switch
        {
            PlayerAutoTaskKind.Sync => "DeltaV_AutoSync".Translate(),
            PlayerAutoTaskKind.Combat => "DeltaV_AutoCombat".Translate(),
            PlayerAutoTaskKind.Navigate => "DeltaV_AutoNavigate".Translate(),
            PlayerAutoTaskKind.SoftDock => "DeltaV_AutoSoftDock".Translate(),
            PlayerAutoTaskKind.Fleet => "DeltaV_AutoFleet".Translate(),
            _ => "DeltaV_AutoDrift".Translate()
        };

        internal string FlightStatusLabel
        {
            get
            {
                string mode = (ManualControl ? "DeltaV_ControlManual" : "DeltaV_ControlAutopilot").Translate();
                if (autoTask == PlayerAutoTaskKind.Drift)
                    return ManualControl ? mode : mode + " · " + AutoTaskLabel;
                string progress = AutoTaskProgress();
                return mode + " · " + AutoTaskLabel + " · " + progress;
            }
        }

        private string AutoTaskProgress()
        {
            if (ManualControl) return "DeltaV_AutoPaused".Translate();
            if (autoTask == PlayerAutoTaskKind.Sync)
            {
                var plan = universe.Approach.PlanFor(OwnerId);
                if (plan?.Target.Identity == OwnerId)
                    return LandingApproachController.Ready(plan) ? "DeltaV_AutoReady".Translate()
                        : "DeltaV_AutoStabilizing".Translate(plan.holdTicks,
                            Mathf.Max(1, DeltaVMod.CurrentSettings.dockingHoldTicks));
            }
            if (autoTask == PlayerAutoTaskKind.Combat
                && !universe.Autopilot.IsCombatOrbit(OwnerId))
                return "DeltaV_AutoSearching".Translate();
            if (autoTask == PlayerAutoTaskKind.SoftDock)
                return universe.SoftDock.SteeringStatus(OwnerId);
            if (autoTask == PlayerAutoTaskKind.Navigate && (navigationTarget?.Valid(universe, OwnerId) == true))
            {
                ShipBase ship = ShipRegistry.ShipByIdentity(OwnerId);
                SpaceObject own = ship.IsValid ? universe.FrameOf(ship.Map) : null;
                if (own != null)
                    return "DeltaV_AutoDistance".Translate(
                        OrbitSphere.ArcCells(own.pose.position,
                            navigationTarget.Reference(universe).position).ToString("F1"));
            }
            return "DeltaV_AutoRunning".Translate();
        }

        internal void ShowAutoTaskMenu(PilotTarget panelTarget)
        {
            var options = new List<FloatMenuOption>
            {
                new FloatMenuOption(TaskName(PlayerAutoTaskKind.Drift),
                    () => universe.Controls.SelectPlayerAutoTask(panelTarget.Vessel,
                        PlayerAutoTaskKind.Drift)),
                new FloatMenuOption(TaskName(PlayerAutoTaskKind.Combat),
                    () => universe.Controls.SelectPlayerAutoTask(panelTarget.Vessel,
                        PlayerAutoTaskKind.Combat)),
                new FloatMenuOption(TaskName(PlayerAutoTaskKind.Navigate),
                    () => universe.Pilot.BeginNavigationTargeting(panelTarget))
            };
            bool hasFleetLeader = universe.Fleets.TryGetParent(OwnerId, out _);
            if (hasFleetLeader)
                options.Insert(1, new FloatMenuOption(TaskName(PlayerAutoTaskKind.Fleet),
                    () => universe.Controls.SelectPlayerAutoTask(panelTarget.Vessel,
                        PlayerAutoTaskKind.Fleet)));
            if (panelTarget.Vessel.State == ShipDerivedState.FreeFlight)
            {
                options.Insert(1, new FloatMenuOption(TaskName(PlayerAutoTaskKind.Sync),
                    () => universe.Worksites.SelectSyncTarget(panelTarget)));
                if (panelTarget.Vessel is FoundationShip)
                    options.Insert(2, new FloatMenuOption(TaskName(PlayerAutoTaskKind.SoftDock),
                        () => universe.SoftDock.SelectTarget(panelTarget)));
            }
            Find.WindowStack.Add(new FloatMenu(options));
        }

        internal void ReplaceAutoTask(PlayerAutoTaskKind next, PlayerNavigationTarget navigation = default,
            bool activate = true, SyncTarget sync = null, SoftDockTarget dock = null)
        {
            universe.Pilot.EndNavigationTargeting();
            ShipBase ship = ShipRegistry.ShipByIdentity(OwnerId);
            if (autoTask == PlayerAutoTaskKind.Sync)
                universe.Approach.Release(universe, OwnerId);
            if (autoTask == PlayerAutoTaskKind.SoftDock)
                universe.SoftDock.StopSteeringFor(OwnerId);
            if (autoTask == PlayerAutoTaskKind.Combat) AutoManeuver.Clear(ship);
            universe.Autopilot.Detach(OwnerId, "player auto task replaced");
            Control.Select(next, navigation, sync, dock);
            taskRevision++;
            universe.Controls.ReconcileOwner(OwnerId);
            if (activate) ResumeAutoTask();
        }

        internal void ClearAutoTask(PlayerAutoTaskKind expected)
        {
            if (autoTask != expected) return;
            Control.Select(PlayerAutoTaskKind.Drift);
            taskRevision++;
            universe.Autopilot.Detach(OwnerId, "player auto task ended");
        }

        private SpaceObject restoredFrame;
        private int restoredVersion = -1;

        internal void RestoreForRepresentation(SpaceObject frame)
        {
            if (frame == restoredFrame && frame.RepresentationVersion == restoredVersion) return;
            if (!Runtime.Vessel.CanDriveIn(frame)) return;
            restoredFrame = frame;
            restoredVersion = frame.RepresentationVersion;
            ResumeAutoTask();
        }

        internal void ResumeAutoTask()
        {
            ShipBase ship = ShipRegistry.ShipByIdentity(OwnerId);
            if (!ship.IsValid || !ship.HasActiveRepresentation || !CanEnter(PilotTarget.Of(ship))) return;
            if (ManualControl && autoTask is not (PlayerAutoTaskKind.Sync or PlayerAutoTaskKind.SoftDock or PlayerAutoTaskKind.Navigate)) return;
            switch (autoTask)
            {
                case PlayerAutoTaskKind.Sync:
                    if (!universe.Approach.Restore(universe, ship)) FailAutoTask(PlayerAutoTaskKind.Sync);
                    break;
                case PlayerAutoTaskKind.Combat:
                    DecideAutoCombat(ship);
                    break;
                case PlayerAutoTaskKind.Navigate:
                    if (!(navigationTarget?.Valid(universe, OwnerId) == true))
                    {
                        FailAutoTask(PlayerAutoTaskKind.Navigate, "DeltaV_NavigationTargetLost");
                        break;
                    }
                    if (ManualControl) break;
                    int revision = taskRevision;
                    PlayerNavigationTarget goal = navigationTarget;
                    universe.Autopilot.NavigateToReference(OwnerId,
                        _ => goal.Reference(universe), () => goal.Valid(universe, OwnerId),
                        () =>
                        {
                            if (taskRevision != revision) return;
                            ClearAutoTask(PlayerAutoTaskKind.Navigate);
                            Messages.Message("DeltaV_NavigationArrived".Translate(),
                                MessageTypeDefOf.PositiveEvent, false);
                        },
                        reason =>
                        {
                            if (taskRevision == revision)
                                FailAutoTask(PlayerAutoTaskKind.Navigate, reason);
                        }, goal.LongRange);
                    break;
                case PlayerAutoTaskKind.SoftDock:
                    if (!universe.SoftDock.ResumeSteeringFor(ship)) FailAutoTask(PlayerAutoTaskKind.SoftDock);
                    break;
                case PlayerAutoTaskKind.Fleet:
                    universe.Controls.ReconcileOwner(OwnerId);
                    break;
            }
        }

        private void FailAutoTask(PlayerAutoTaskKind expected, string reason = null)
        {
            if (autoTask != expected) return;
            ReplaceAutoTask(PlayerAutoTaskKind.Drift, activate: false);
            Messages.Message((reason ?? "DeltaV_AutoTaskLost").Translate(),
                MessageTypeDefOf.NeutralEvent, false);
        }
    }
}
