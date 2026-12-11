using System;
using System.Linq;
using System.Reflection;
using DeltaV;
using HarmonyLib;
using Verse;

internal static partial class Program
{
    static void CheckMapTransitionBoundary()
    {
        Type coordinator = typeof(UniverseManager).Assembly.GetType("DeltaV.MapTransitionCoordinator");
        MethodInfo queue = AccessTools.Method(coordinator, "Queue");
        MethodInfo require = AccessTools.Method(coordinator, "RequireActive");
        MethodInfo applyCamera = AccessTools.Method(coordinator, "ApplyCamera");
        MethodInfo setFocused = AccessTools.Method(typeof(UniverseManager), nameof(UniverseManager.SetFocused));
        MethodInfo setFocusedWithCamera = AccessTools.Method(typeof(UniverseManager),
            nameof(UniverseManager.SetFocusedWithCamera));
        MethodInfo queueTransition = AccessTools.Method(typeof(UniverseManager), "QueueMapTransition");

        Check(coordinator != null && queue != null && require != null
            && CollisionCalls(queueTransition).Any(call => call == queue)
            && CollisionCalls(setFocused).Any(call => call.Name == "RequestFocus"
                && call.DeclaringType == coordinator)
            && CollisionCalls(setFocusedWithCamera).Any(call => call.Name == "RequestExplicitFocus"
                && call.DeclaringType == coordinator),
            "map topology and focus requests share the per-game transition coordinator");

        Check(CollisionCalls(applyCamera).Any(call => call.DeclaringType == typeof(CameraDriver)
                    && call.Name == nameof(CameraDriver.SetRootPosAndSize))
                && !CollisionCalls(applyCamera).Any(call => call.DeclaringType == typeof(CameraJumper)),
            "camera handoff keeps continuous root coordinates without integer CameraJumper clamping");

        Type focusPatch = typeof(UniverseManager).Assembly.GetType("DeltaV.Patch_Game_CurrentMapFocus");
        MethodInfo prefix = AccessTools.Method(focusPatch, "Prefix");
        MethodInfo postfix = AccessTools.Method(focusPatch, "Postfix");
        Check(CollisionCalls(prefix).Any(call => call.DeclaringType == coordinator
                    && call.Name == "BeginExternalSwitch")
                && CollisionCalls(postfix).Any(call => call.DeclaringType == coordinator
                    && call.Name == "CompleteExternalSwitch"),
            "transaction-external CurrentMap switches use the same camera handoff boundary");

        Type transitions = typeof(ShipFlightTransitionService);
        string[] guardedTransfers = { "TransferDomainToNewPocket", "CompleteTransferIntoHost",
            "TransferPersonnelIntoHost" };
        Check(guardedTransfers.All(name => transitions.GetMethods(Private)
                .Where(method => method.Name == name)
                .Any(method => CollisionCalls(method).Any(call => call == require))),
            "all shared cross-map transfer primitives reject calls outside a map transaction");

        Type launchHandoff = transitions.GetNestedType("LaunchFocusHandoff",
            BindingFlags.NonPublic);
        MethodInfo applyLaunch = AccessTools.Method(launchHandoff, "Apply");
        Type dockingHandoff = transitions.GetNestedType("DockingFocusHandoff",
            BindingFlags.NonPublic);
        MethodInfo applyDocking = AccessTools.Method(transitions, "ApplyDockingFocusHandoff");
        Check(CollisionCalls(applyLaunch).Any(call => call.Name == nameof(UniverseManager.SetFocused))
                && !CollisionCalls(applyLaunch).Any(call => call.Name == nameof(UniverseManager.SetFocusedWithCamera))
                && CollisionCalls(applyDocking).Any(call => call.Name == nameof(UniverseManager.SetFocused))
                && !CollisionCalls(applyDocking).Any(call => call.Name == nameof(UniverseManager.SetFocusedWithCamera)),
            "business handoffs retain selection intent but no longer own camera snapshots");

        MethodInfo applyView = AccessTools.Method(coordinator, "ApplyView");
        MethodInfo focusCrossed = AccessTools.Method(coordinator, "FocusCrossedLayer");
        MethodInfo focusNow = AccessTools.Method(coordinator, "FocusNow");
        MethodInfo applySwitch = AccessTools.Method(coordinator, "CompleteExternalSwitch");
        MethodInfo setHullView = AccessTools.Method(typeof(UniverseManager), "SetHullView");
        MethodInfo hullFor = AccessTools.Method(coordinator, "HullFor");
        MethodInfo setCurrentMap = AccessTools.PropertySetter(typeof(Game), nameof(Game.CurrentMap));
        bool CallsShowLayer(MethodBase method) => CollisionCalls(method)
            .Any(call => call.Name == "ShowLayer" && call.DeclaringType == coordinator);
        Check(applyView != null && focusCrossed != null && hullFor != null && setHullView != null
                && CollisionCalls(applyView).Contains(setHullView)
                && CollisionCalls(applyView).Contains(setCurrentMap)
                && coordinator.GetMethods(Private).Where(method => method != applyView)
                    .All(method => !CollisionCalls(method).Contains(setHullView)
                        && !CollisionCalls(method).Contains(setCurrentMap))
                && CollisionCalls(focusNow).Contains(applyView)
                && CollisionCalls(applySwitch).Contains(applyView) && CollisionCalls(applySwitch).Contains(hullFor)
                && CallsShowLayer(focusCrossed) && CollisionCalls(focusCrossed).Contains(hullFor),
            "one rule and one writer serve focusing, layer requests, arrivals and external switches");
        Check(CallsShowLayer(AccessTools.Method(transitions, "TransferPersonnelIntoHost"))
                && CallsShowLayer(AccessTools.Method(transitions, "ApplyDockingFocusHandoff")),
            "personnel landings and docking completions pass their arrival layer to the same entry");
        Check(CallsShowLayer(AccessTools.Method(typeof(Patch_CameraJumpPawnFocus), "Prefix"))
                && CollisionCalls(AccessTools.Method(typeof(Building_MaintenanceHatch), "OnEntered")).Contains(focusCrossed)
                && CollisionCalls(AccessTools.Method(typeof(UniverseManager), "ActivateLoadedFocus")).Contains(applyView),
            "pawn jumps, hatch crossings and load restore reuse the same policy");
        Check(AccessTools.Method(coordinator, "RequestLayer") == null
                && AccessTools.Method(coordinator, "FocusArrival") == null
                && AccessTools.Method(coordinator, "FocusPawn") == null
                && AccessTools.Method(coordinator, "RoofContentChanged") == null
                && AccessTools.Method(coordinator, "DisplayedLayerReleased") == null
                && AccessTools.Method(launchHandoff, "AfterLayerRelease") == null
                && AccessTools.Method(typeof(PawnSpaceflightService), "SourceLayerReleased") == null,
            "per-event focus wrappers and the released-layer bookkeeping stay removed");

        Type nativeFrames = typeof(UniverseManager).Assembly.GetType("DeltaV.NativeMapShellRenderer");
        MethodInfo configureFrames = AccessTools.Method(nativeFrames, "Configure");
        MethodInfo collectFrames = AccessTools.Method(nativeFrames, "CollectViews");
        Type customShells = typeof(UniverseManager).Assembly.GetType("DeltaV.MapOverlayRenderer");
        MethodInfo collectShell = AccessTools.Method(customShells, "CollectShellCommands");
        MethodInfo drawShell = AccessTools.Method(typeof(ShellRenderer), "DrawObjectShell");
        MethodInfo wholeShell = AccessTools.Method(typeof(ShellRenderer), "DrawMapShell");
        MethodInfo buildOrder = AccessTools.Method(typeof(ShellRenderer.FrameOrder), "Build");
        MethodInfo drawNativeExtras = AccessTools.Method(typeof(ShellRenderer), "DrawNativeMapExtras");
        MethodInfo drawNonFocused = AccessTools.Method(typeof(ShellRenderer),
            nameof(ShellRenderer.DrawNonFocusedShells));
        Check(configureFrames != null && collectFrames != null
                && CollisionCalls(configureFrames).Any(call => call.Name == "SetProvider")
                && CollisionCalls(collectFrames).Any(call => call.DeclaringType == typeof(UnityEngine.Matrix4x4)
                    && call.Name == "get_identity")
                && CollisionCalls(collectFrames).Any(call => call.Name == "Add"
                    && call.DeclaringType?.IsGenericType == true
                    && call.DeclaringType.GetGenericArguments().Any(type => type.Name == "MapRenderPlan")),
            "REF original-map provider always contributes the identity frame-host plan");
        Check(typeof(UniverseManager).GetField("ShowShipHulls", Private) != null
                && CollisionCalls(collectFrames).Any(call => call.Name == "TryGetMapDisplayTransform")
                && CollisionCalls(collectFrames).Contains(buildOrder)
                && CollisionCalls(collectFrames).Contains(AccessTools.Method(nativeFrames, "AddShipViews"))
                && CollisionCalls(buildOrder).Any(call => call.Name == nameof(ShellRenderer.OrderShellsById))
                && CollisionCalls(collectFrames).Any(call => call.Name == "get_BackgroundCount")
                && CollisionCalls(drawNonFocused).Any(call => call.Name == "get_BackgroundCount")
                && CollisionCalls(drawNonFocused).Any(call => call.Name == "get_FrameHost"),
            "the saved display-mode switch adds nonfocused source maps without gating the host frame");
        Check(customShells != null && collectShell != null && drawShell != null
                && drawNativeExtras != null && drawNonFocused != null
                && CollisionCalls(drawShell).Contains(wholeShell)
                && CollisionCalls(drawNonFocused).Contains(wholeShell)
                && CollisionCalls(wholeShell).Contains(collectShell)
                && CollisionCalls(wholeShell).Any(call => call.Name == "CollectShellFlames")
                && CollisionCalls(drawNonFocused).Any(call => call == drawShell)
                && CollisionCalls(drawNonFocused).Any(call => call == drawNativeExtras),
            "ordinary ships add the shell to native map rendering and retain their engine effects");
        Check(CollisionCalls(drawNonFocused).Any(call => call.Name == "get_RoofMap")
                && CollisionCalls(drawNonFocused).Any(call => call.Name == "get_map")
                && CollisionCalls(drawNonFocused).Any(call => call.Name == "get_identity" && call.DeclaringType == typeof(UnityEngine.Matrix4x4))
                && CollisionCalls(AccessTools.Method(typeof(ThrusterEffects), "Draw")).Any(call => call.Name == "get_RoofMap"),
            "the focused roof draws the main hull at identity and suppresses its separate interior flame path");
        var refAssembly = typeof(RimExodus.Maps.MapRenderPlan).Assembly;
        var buffers = refAssembly.GetType("RimExodus.Maps.OrderedMapBuffers", throwOnError: true);
        foreach (var (patchName, entry) in new[] { ("SubmissionPatch", "DrawMesh"), ("InstancedSubmissionPatch", "DrawMeshInstanced") })
        {
            var patch = refAssembly.GetType("RimExodus.Maps.MapShaderState+" + patchName, throwOnError: true);
            var calls = CollisionCalls(AccessTools.Method(patch, "Prefix"));
            Check(calls.Any(call => call.Name == "ObjectGroup")
                && calls.Any(call => call.DeclaringType == buffers && call.Name == "Get")
                && calls.Any(call => call.DeclaringType == buffers && call.Name == "DrawsOnMapCamera")
                && calls.Any(call => call.DeclaringType == typeof(UnityEngine.Rendering.CommandBuffer) && call.Name == entry),
                "1.6 " + entry + " submits to the culled map camera in its assigned object group");
        }
    }
}
