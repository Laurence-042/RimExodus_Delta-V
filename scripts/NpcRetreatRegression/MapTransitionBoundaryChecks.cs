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
    }
}
