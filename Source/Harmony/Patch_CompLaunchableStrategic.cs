using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>CompLaunchable 系统一次接入战略地址；不按穿梭机 Def 或来源 Mod 分支。</summary>
    [HarmonyPatch(typeof(CompLaunchable), nameof(CompLaunchable.StartChoosingDestination))]
    internal static class Patch_CompLaunchable_StartChoosingDestination_StrategicAddress
    {
        internal static bool Prefix(CompLaunchable __instance,
            Action<PlanetTile, TransportersArrivalAction> launchAction, float? overrideFuelLevel)
        {
            StrategicAddressService addresses = Current.Game?.GetComponent<UniverseManager>()?.StrategicAddresses;
            return addresses?.TryOpenLaunchablePicker(__instance, launchAction, overrideFuelLevel) != true;
        }
    }

    /// <summary>
    /// 原版所有 CompLaunchable 共用的目标选项入口。Postfix 保留原选项，只给包含
    /// Delta-V 玩家飞船的星区追加逐舰落图，并移除空 tile 的丢失哨兵。
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_CompLaunchable_GetTransportersFloatMenuOptionsAt_ShipDestinations
    {
        internal static MethodBase TargetMethod() => AccessTools.Method(typeof(CompLaunchable),
            "GetTransportersFloatMenuOptionsAt", new[]
            {
                typeof(PlanetTile),
                typeof(Action<PlanetTile, TransportersArrivalAction>),
                typeof(bool)
            });

        internal static IEnumerable<FloatMenuOption> Postfix(
            IEnumerable<FloatMenuOption> __result, CompLaunchable __instance,
            PlanetTile tile, Action<PlanetTile, TransportersArrivalAction> launchAction,
            bool isShuttle)
        {
            StrategicAddressService addresses =
                Current.Game?.GetComponent<UniverseManager>()?.StrategicAddresses;
            if (addresses == null)
            {
                foreach (FloatMenuOption option in __result) yield return option;
                yield break;
            }
            foreach (FloatMenuOption option in addresses.AddShipLandingOptions(
                         __result, tile, launchAction, __instance, isShuttle))
            {
                yield return option;
            }
        }
    }

    [HarmonyPatch(typeof(CompLaunchable), nameof(CompLaunchable.TryLaunch))]
    internal static class Patch_CompLaunchable_TryLaunch_StrategicAddress
    {
        private static readonly MethodInfo MapTileGetter =
            AccessTools.PropertyGetter(typeof(Map), nameof(Map.Tile));
        private static readonly MethodInfo LaunchTile =
            AccessTools.Method(typeof(StrategicAddressService),
                nameof(StrategicAddressService.LaunchTile), new[] { typeof(Map) });

        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => ReplaceSingle(instructions, __originalMethod, MapTileGetter, LaunchTile,
                "CompLaunchable launch source");

        internal static IEnumerable<CodeInstruction> ReplaceSingle(
            IEnumerable<CodeInstruction> instructions, MethodBase original,
            MethodInfo from, MethodInfo to, string label)
        {
            var list = new List<CodeInstruction>(instructions);
            var matches = new List<int>();
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction instruction = list[i];
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)
                    || !Equals(instruction.operand, from)) continue;
                matches.Add(i);
            }
            if (matches.Count != 1)
            {
                Log.Warning($"[DeltaV] {label} patch signature drift in "
                    + $"{original.DeclaringType?.FullName}.{original.Name}: found {matches.Count} "
                    + "source tile call(s), expected 1; leaving the method unchanged.");
                return list;
            }
            CodeInstruction replacement = list[matches[0]];
            replacement.opcode = OpCodes.Call;
            replacement.operand = to;
            return list;
        }
    }

    [HarmonyPatch(typeof(CompLaunchable), nameof(CompLaunchable.MaxLaunchDistanceAtFuelLevel),
        new Type[] { typeof(float) })]
    internal static class Patch_CompLaunchable_DefaultRange_StrategicAddress
    {
        private static readonly MethodInfo ThingTileGetter =
            AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Tile));
        private static readonly MethodInfo LaunchTile =
            AccessTools.Method(typeof(StrategicAddressService),
                nameof(StrategicAddressService.LaunchTile), new[] { typeof(Thing) });

        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => Patch_CompLaunchable_TryLaunch_StrategicAddress.ReplaceSingle(
                instructions, __originalMethod, ThingTileGetter, LaunchTile,
                "CompLaunchable default range");
    }

    [HarmonyPatch(typeof(FlyShipLeaving), "LeaveMap")]
    internal static class Patch_FlyShipLeaving_LeaveMap_StrategicAddress
    {
        private static readonly MethodInfo ThingMapGetter =
            AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
        private static readonly MethodInfo MapTileGetter =
            AccessTools.PropertyGetter(typeof(Map), nameof(Map.Tile));
        private static readonly MethodInfo DepartureTile =
            AccessTools.Method(typeof(StrategicAddressService),
                nameof(StrategicAddressService.DepartureTile));

        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var list = new List<CodeInstruction>(instructions);
            var matches = new List<int>();
            for (int i = 1; i < list.Count; i++)
            {
                if (!IsCall(list[i], MapTileGetter) || !IsCall(list[i - 1], ThingMapGetter)) continue;
                matches.Add(i);
            }
            if (matches.Count != 1)
            {
                Log.Warning("[DeltaV] FlyShipLeaving departure source patch signature drift in "
                    + $"{__originalMethod.DeclaringType?.FullName}.{__originalMethod.Name}: found "
                    + $"{matches.Count} Map.Tile receiver chain(s), expected 1; leaving the method unchanged.");
                return list;
            }

            int tileIndex = matches[0];
            CodeInstruction map = list[tileIndex - 1];
            map.opcode = OpCodes.Call;
            map.operand = DepartureTile;
            CodeInstruction tile = list[tileIndex];
            tile.opcode = OpCodes.Nop;
            tile.operand = null;
            return list;
        }

        private static bool IsCall(CodeInstruction instruction, MethodInfo method) =>
            (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
            && Equals(instruction.operand, method);
    }
}
