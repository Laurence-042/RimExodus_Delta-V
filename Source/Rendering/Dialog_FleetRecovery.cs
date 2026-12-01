using UnityEngine;
using RimWorld;
using Verse;

namespace DeltaV
{
    public sealed class Dialog_FleetRecovery : Window
    {
        private readonly UniverseManager universe;
        private readonly FleetRecoveryProposal proposal;

        public override Vector2 InitialSize => new Vector2(560f, 250f);

        private Dialog_FleetRecovery(UniverseManager universe, FleetRecoveryProposal proposal)
        {
            this.universe = universe;
            this.proposal = proposal;
            forcePause = true;
            absorbInputAroundWindow = true;
            closeOnAccept = false;
            closeOnCancel = false;
            doCloseX = false;
        }

        internal static void TryOpenNext(UniverseManager universe)
        {
            if (universe?.FleetRecoveries?.Count <= 0 || Find.WindowStack == null
                || Find.WindowStack.IsOpen<Dialog_FleetRecovery>()) return;
            Find.WindowStack.Add(new Dialog_FleetRecovery(universe, universe.FleetRecoveries[0]));
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, rect.width, 34f), "DeltaV_FleetRecoveryTitle".Translate());
            Text.Font = GameFont.Small;
            string formerParent = universe.Fleets.Facts(proposal.FormerParent).Label;
            string body = "DeltaV_FleetRecoveryBody".Translate(
                proposal.lostLabel ?? proposal.Lost.ToString(), formerParent,
                proposal.childKeys?.Count ?? 0);
            Widgets.Label(new Rect(0f, 42f, rect.width, rect.height - 98f), body);
            float width = (rect.width - 12f) / 2f;
            if (Widgets.ButtonText(new Rect(0f, rect.height - 42f, width, 36f),
                "DeltaV_FleetRecoveryReconnect".Translate())) Finish(true);
            if (Widgets.ButtonText(new Rect(width + 12f, rect.height - 42f, width, 36f),
                "DeltaV_FleetRecoveryIndependent".Translate())) Finish(false);
        }

        private void Finish(bool reconnect)
        {
            AcceptanceReport result = universe.Fleets.ResolveRecovery(proposal, reconnect);
            if (!result.Accepted && !result.Reason.NullOrEmpty())
                Messages.Message(result.Reason, MessageTypeDefOf.RejectInput, false);
            Close();
            universe.QueueFrameAction(() => TryOpenNext(universe));
        }
    }
}
