using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public static class AutoSpaceMechSettingsUI
    {
        private static readonly HashSet<string> collapsed = new HashSet<string>();
        private static Vector2 scroll;
        private static string search = "";
        private static bool groupByWeight;

        private static string PolicyLabel(AutoSpaceWeaponModPolicy value) =>
            ("DeltaV_AutoMechPolicy" + value).Translate();
        private static string OverrideLabel(AutoSpaceWeaponOverride value) =>
            ("DeltaV_AutoWeaponOverride" + value).Translate();

        public static void Draw(Rect rect, DeltaVSettings settings)
        {
            Widgets.Label(new Rect(rect.x, rect.y, rect.width, 66f), "DeltaV_AutoMechNotice".Translate());
            var toggle = new Rect(rect.x, rect.y + 70f, rect.width, 30f);
            if (Widgets.ButtonText(toggle, (groupByWeight ? "DeltaV_AutoMechGroupWeight" : "DeltaV_AutoMechGroupMod").Translate()))
            {
                groupByWeight = !groupByWeight;
                scroll = Vector2.zero;
            }
            Rect searchRect = AutoSpaceAdaptationSettingsUI.Search(rect, toggle.yMax + 4f, ref search);
            var groups = AutoSpaceMechDefGenerator.Candidates
                .Where(c => AutoSpaceAdaptationSettingsUI.Matches(search, c.modName, c.packageId,
                    c.mech.defName, c.mech.label, c.Weight, c.WeightLabel))
                .OrderBy(c => groupByWeight ? c.Weight : c.modName).ThenBy(c => c.mech.label)
                .GroupBy(c => groupByWeight ? c.Weight : c.packageId).ToList();
            string prefix = groupByWeight ? "weight:" : "mod:";
            float height = groups.Sum(g => 34f + (collapsed.Contains(prefix + g.Key) ? 0f : g.Count() * 62f));
            var outer = new Rect(rect.x, searchRect.yMax + 8f, rect.width, rect.yMax - searchRect.yMax - 8f);
            var view = new Rect(0f, 0f, outer.width - 16f, Math.Max(outer.height, height));
            Widgets.BeginScrollView(outer, ref scroll, view);
            float y = 0f;
            foreach (var group in groups)
            {
                string key = group.Key;
                var first = group.First();
                var policy = groupByWeight ? settings.GetAutoMechWeightPolicy(key) : settings.GetAutoMechModPolicy(key);
                AutoSpaceAdaptationSettingsUI.Group(new Rect(0f, y, view.width, 34f), prefix + key,
                    groupByWeight ? first.WeightLabel : first.modName, group.Count(), collapsed,
                    PolicyLabel(policy), () => OpenPolicy(key, settings));
                y += 34f;
                if (collapsed.Contains(prefix + key)) continue;
                foreach (var candidate in group)
                {
                    DrawCandidate(new Rect(0f, y, view.width, 62f), candidate, settings);
                    y += 62f;
                }
            }
            if (groups.Count == 0)
                Widgets.Label(new Rect(0f, 8f, view.width, 30f), "DeltaV_AutoMechEmpty".Translate());
            Widgets.EndScrollView();
        }

        private static void OpenPolicy(string key, DeltaVSettings settings)
        {
            bool weight = groupByWeight;
            AutoSpaceAdaptationSettingsUI.Menu<AutoSpaceWeaponModPolicy>(PolicyLabel, value => {
                if (weight) settings.SetAutoMechWeightPolicy(key, value);
                else settings.SetAutoMechModPolicy(key, value);
            });
        }

        private static void DrawCandidate(Rect rect, AutoSpaceMechCandidate candidate, DeltaVSettings settings)
        {
            Widgets.DrawHighlightIfMouseover(rect);
            Widgets.Label(new Rect(rect.x + 14f, rect.y + 2f, rect.width - 250f, 22f), candidate.mech.LabelCap);
            Text.Font = GameFont.Tiny;
            Widgets.Label(new Rect(rect.x + 14f, rect.y + 24f, rect.width - 250f, 18f),
                candidate.WeightLabel + " · " + candidate.modName);
            bool configured = AutoSpaceMechDefGenerator.Enabled(candidate.mech, settings);
            string Status(bool enabled) => (enabled ? "DeltaV_AutoWeaponEffectiveEnabled" : "DeltaV_AutoWeaponEffectiveDisabled").Translate();
            Widgets.Label(new Rect(rect.x + 14f, rect.y + 42f, rect.width - 20f, 18f),
                "DeltaV_AutoMechStatus".Translate(Status(configured), Status(candidate.enabled)));
            Text.Font = GameFont.Small;
            var value = settings.GetAutoMechOverride(candidate.packageId, candidate.mech.defName);
            if (Widgets.ButtonText(new Rect(rect.xMax - 230f, rect.y + 6f, 226f, 30f), OverrideLabel(value)))
                AutoSpaceAdaptationSettingsUI.Menu<AutoSpaceWeaponOverride>(OverrideLabel,
                    selected => settings.SetAutoMechOverride(candidate.packageId, candidate.mech.defName, selected));
            TooltipHandler.TipRegion(rect, candidate.mech.defName);
        }
    }
}
