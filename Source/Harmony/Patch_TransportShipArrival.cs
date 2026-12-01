using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 原版 PocketMapParent 是短暂事件空间，TransportShip 到达时会主动改投 sourceMap；
    /// Delta-V 口袋图本身就是持久飞船地图，因此只在 TryStart 同步调用栈内暂时屏蔽
    /// sourceMap。Finalizer 无论成功或异常都恢复字段，不改变存档事实。
    /// </summary>
    [HarmonyPatch(typeof(ShipJob_Arrive), nameof(ShipJob_Arrive.TryStart))]
    internal static class Patch_ShipJob_Arrive_DeltaVPocketDestination
    {
        internal readonly struct ArrivalState
        {
            internal readonly ShipPocketParent_DeltaV parent;
            internal readonly Map sourceMap;

            internal ArrivalState(ShipPocketParent_DeltaV parent, Map sourceMap)
            {
                this.parent = parent;
                this.sourceMap = sourceMap;
            }
        }

        internal static void Prefix(ShipJob_Arrive __instance, out ArrivalState __state)
        {
            if (__instance?.mapParent is not ShipPocketParent_DeltaV parent
                || parent.sourceMap == null)
            {
                __state = default;
                return;
            }
            __state = new ArrivalState(parent, parent.sourceMap);
            parent.sourceMap = null;
        }

        internal static Exception Finalizer(Exception __exception, ArrivalState __state)
        {
            if (__state.parent != null) __state.parent.sourceMap = __state.sourceMap;
            return __exception;
        }
    }
}
