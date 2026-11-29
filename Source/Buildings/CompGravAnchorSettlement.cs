using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class CompProperties_GravAnchorSettlement : CompProperties
    {
        public CompProperties_GravAnchorSettlement() => compClass = typeof(CompGravAnchorSettlement);
    }

    /// <summary>
    /// 逆重锚只提供玩家操作入口；定居事实属于 Map metadata，锚数量属于结构索引。
    /// </summary>
    public sealed class CompGravAnchorSettlement : ThingComp
    {
        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            Map map = parent.Map;
            if (map == null || parent.Faction != Faction.OfPlayerSilentFail
                || !OrbitalHomePolicy.IsSpaceMap(map))
            {
                yield break;
            }

            bool settled = OrbitalHomePolicy.IsEstablished(map);
            if (!settled && !OrbitalHomePolicy.SuppressesHome(map)) yield break;
            yield return new Command_Action
            {
                defaultLabel = (settled ? "DeltaV_OrbitalSettlementUnset" : "DeltaV_OrbitalSettlementSet").Translate(),
                defaultDesc = (settled ? "DeltaV_OrbitalSettlementUnsetDesc" : "DeltaV_OrbitalSettlementSetDesc").Translate(),
                icon = settled
                    ? ContentFinder<Texture2D>.Get("UI/Designators/Cancel")
                    : TexCommand.Install,
                action = settled ? ConfirmUnset : Settle
            };
        }

        private void Settle() => OrbitalHomePolicy.TryEstablish(parent.Map, parent);

        private void ConfirmUnset()
        {
            Map map = parent.Map;
            if (!OrbitalHomePolicy.IsEstablished(map)) return;
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                "DeltaV_OrbitalSettlementUnsetConfirm".Translate(),
                () => OrbitalHomePolicy.Unset(map)));
        }
    }
}
