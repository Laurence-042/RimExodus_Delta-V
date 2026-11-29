using HarmonyLib;
using RimWorld;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// 太空降落只建立作业地点，不自动建立玩家主基地。Delta-V 只覆盖口袋图、
    /// 逆重降落图和玩家显式建立／取消的定居点；预设开局等未接管轨道图保留原版
    /// MapParent 家园语义。
    ///
    /// 原版支持"玩家暂无主基地"的形态（gravship 航行途中），但原版+模组生态普遍
    /// 假设主基地图持有有效世界 tile（DateNotifier 季节检查的其中两个助手对
    /// map.Tile 无有效守卫、Ideo 仪式历法读 AnyPlayerHomeMap.Tile、
    /// TileTemperaturesComp 按层缓存数组按 tileId 索引等；AnyPlayerHomeMap 仅
    /// 原版就有 94 处调用，另有 VEF 等模组）。飞船口袋图无 tile，若经
    /// GravshipUtility.PlayerHasGravEngine 回退被判为 home，这些路径会每 tick
    /// 越界红字/异常（2026-09-14 实测，两条独立调用栈）。
    ///
    /// 处理：Delta-V 口袋图（船/POI）一律返回 false——飞行中与原版 gravship
    /// 航行同形态（无 home）；Game.AnyPlayerHomeMap 的 Odyssey 引擎二次回退另由
    /// Patch_Game_AnyPlayerHomeMap_ValidTile 排除无 tile 图。
    /// 逆重降落产生或接管的真实轨道 world-tile 图不能因 landing 标记、玩家 parent
    /// 或逆重引擎回退自动成为 home；原版 GravshipUtility.SettleTile 的父级替换由
    /// 降落补丁阻止。玩家用逆重锚建立后，地图持有真实原版 Settlement，重新完全
    /// 交给原版 home、图标和事件判定；未经过该流程的预设／第三方轨道家园同样保留
    /// 原版语义。
    /// 地图目标事件同理闭环：口袋图 def 无 IncidentTargetTags，TargetAllowed 的
    /// 标签交集恒为空，storyteller 不会把口袋图选为事件目标。这不覆盖目标为 World
    /// 的事件（如太阳耀斑）：其条件注册在世界级管理器并作用于全部地图，口袋图的
    /// 星球层豁免由 Patch_SpaceEnvironment 的游戏条件过滤补上。
    /// </summary>
    [HarmonyPatch(typeof(Map), nameof(Map.IsPlayerHome), MethodType.Getter)]
    public static class Patch_Map_IsPlayerHome_DeltaVPocket
    {
        public static bool Prefix(Map __instance, ref bool __result)
        {
            if (OrbitalHomePolicy.TryOverrideIsPlayerHome(__instance, out bool result))
            {
                __result = result;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Odyssey 的 Game.AnyPlayerHomeMap 在 IsPlayerHome 扫描之后还会直接按
    /// PlayerHasGravEngine 再扫一次；因此仅覆写 IsPlayerHome 不足以排除带引擎的
    /// 无 tile 移动船。只在原结果确认为 Delta-V 口袋图时介入；原版已经
    /// 走到 Odyssey 的引擎回退，因此只需在有效 tile 图中重做这一轮。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.AnyPlayerHomeMap), MethodType.Getter)]
    public static class Patch_Game_AnyPlayerHomeMap_ValidTile
    {
        public static void Postfix(ref Map __result)
        {
            if (__result == null || !OrbitalHomePolicy.SuppressesHome(__result))
            {
                return;
            }
            __result = null;
            if (Faction.OfPlayerSilentFail == null)
            {
                return;
            }
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                Map map = Find.Maps[i];
                if (map.IsPlayerHome)
                {
                    __result = map;
                    return;
                }
            }
            if (!ModsConfig.OdysseyActive) return;
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                Map map = Find.Maps[i];
                if (!OrbitalHomePolicy.SuppressesHome(map) && GravshipUtility.PlayerHasGravEngine(map))
                {
                    __result = map;
                    return;
                }
            }
        }
    }
}
