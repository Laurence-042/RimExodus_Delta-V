using DeltaV;
using UnityEngine;

internal static partial class Program
{
    static void CheckDraggableTree()
    {
        var root = new Rect(10, 20, 200, 28);
        var body = new Rect(10, 50, 180, 68);
        string[] rows = { "first", "second", "third" };
        (TreePlacement? placement, string target) At(int x, int y, float scroll)
        {
            var hit = DraggableTreeView<string>.HitTest(root, body, rows.Length, scroll,
                new Vector2(x, y), out int index);
            return (hit, hit.HasValue && index >= 0 ? rows[index] : null);
        }
        Check(At(30, 50, 34) == (TreePlacement.Before, "second")
            && At(30, 67, 34) == (TreePlacement.Inside, "second")
            && At(30, 83, 34) == (TreePlacement.After, "second"),
            "a scrolled tree resolves all three row zones against the visible node");
        Check(At(30, 25, 34) == (TreePlacement.RootEnd, null)
            && At(200, 55, 34).placement == null && At(30, 119, 34).placement == null
            && At(30, 115, 102).placement == null,
            "fixed root, scrollbar, space outside the tree and empty rows have distinct drop semantics");
    }
}
