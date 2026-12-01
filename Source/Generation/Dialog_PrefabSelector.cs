using System;
using System.Collections.Generic;

namespace DeltaV
{
    internal static class Dialog_PrefabSelector
    {
        internal static void OpenSingle(string title, string current, Action<string> apply,
            string automaticLabel = null)
        {
            Dialog_DeltaVResourceSelector.OpenSingle(title, current, MapPrefab.ListPrefabFiles,
                apply, automaticLabel, "prefab");
        }

        internal static void OpenMultiple(string title, List<string> target)
        {
            Dialog_DeltaVResourceSelector.OpenMultiple(title, target, MapPrefab.ListPrefabFiles,
                paths =>
                {
                    target.Clear();
                    target.AddRange(paths);
                }, "prefab");
        }
    }
}
