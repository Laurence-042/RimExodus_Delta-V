using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public static class AutoSpaceAdaptationSettingsUI
    {
        public static bool Matches(string search, params string[] values) => search.NullOrEmpty()
            || values.Any(value => value?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);

        public static Rect Search(Rect rect, float y, ref string search)
        {
            var label = new Rect(rect.x, y, 70f, 30f);
            Widgets.Label(label, "DeltaV_AutoWeaponSearch".Translate());
            var field = new Rect(label.xMax, y, rect.width - label.width, 30f);
            search = Widgets.TextField(field, search ?? "");
            return field;
        }

        public static void Group(Rect rect, string key, string label, int count,
            HashSet<string> collapsed, string policyLabel, Action openMenu)
        {
            Widgets.DrawHighlight(rect);
            var fold = new Rect(rect.x + 4f, rect.y + 2f, 28f, rect.height - 4f);
            if (Widgets.ButtonText(fold, collapsed.Contains(key) ? "+" : "−"))
                if (!collapsed.Add(key)) collapsed.Remove(key);
            Widgets.Label(new Rect(fold.xMax + 6f, rect.y, rect.width - 230f, rect.height),
                label + "  (" + count + ")");
            if (Widgets.ButtonText(new Rect(rect.xMax - 190f, rect.y + 3f, 186f, rect.height - 6f), policyLabel))
                openMenu();
        }

        public static void Menu<T>(Func<T, string> label, Action<T> select, Func<T, bool> allowed = null)
            where T : struct, Enum
        {
            var options = new List<FloatMenuOption>();
            foreach (T value in Enum.GetValues(typeof(T)))
            {
                if (allowed != null && !allowed(value)) continue;
                T captured = value;
                options.Add(new FloatMenuOption(label(captured), () => select(captured)));
            }
            Find.WindowStack.Add(new FloatMenu(options));
        }
    }
}
