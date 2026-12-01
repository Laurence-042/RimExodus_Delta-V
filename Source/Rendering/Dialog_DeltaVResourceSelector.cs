using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal sealed class DeltaVResourceTreeNode : TreeNode
    {
        internal readonly string label;
        internal readonly string path;
        internal readonly bool isFile;
        internal readonly bool available;

        internal DeltaVResourceTreeNode(string label, string path, bool isFile, bool available = true)
        {
            this.label = label;
            this.path = path;
            this.isFile = isFile;
            this.available = available;
            children = new List<TreeNode>();
        }

        public override bool Openable => !isFile && children.Count > 0;

        internal IEnumerable<DeltaVResourceTreeNode> DescendantFiles()
        {
            if (isFile) { yield return this; yield break; }
            foreach (DeltaVResourceTreeNode child in children.Cast<DeltaVResourceTreeNode>())
            foreach (DeltaVResourceTreeNode file in child.DescendantFiles()) yield return file;
        }

        internal static DeltaVResourceTreeNode Build(IEnumerable<string> paths,
            IEnumerable<string> availablePaths, int openMask)
        {
            var available = new HashSet<string>(availablePaths.Select(Normalize),
                StringComparer.OrdinalIgnoreCase);
            var root = new DeltaVResourceTreeNode(string.Empty, string.Empty, false);
            foreach (string normalized in paths.Where(path => !path.NullOrEmpty()).Select(Normalize)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string[] parts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                DeltaVResourceTreeNode parent = root;
                string directoryPath = string.Empty;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    directoryPath = directoryPath.Length == 0 ? parts[i] : directoryPath + "/" + parts[i];
                    DeltaVResourceTreeNode directory = parent.children.Cast<DeltaVResourceTreeNode>()
                        .FirstOrDefault(node => !node.isFile
                            && string.Equals(node.label, parts[i], StringComparison.OrdinalIgnoreCase));
                    if (directory == null)
                    {
                        directory = new DeltaVResourceTreeNode(parts[i], directoryPath, false)
                            { parentNode = parent };
                        parent.children.Add(directory);
                    }
                    parent = directory;
                }
                parent.children.Add(new DeltaVResourceTreeNode(parts[^1], normalized, true,
                    available.Contains(normalized)) { parentNode = parent });
            }
            Sort(root);
            root.SetOpen(openMask, true);
            foreach (DeltaVResourceTreeNode first in root.children.Cast<DeltaVResourceTreeNode>()
                         .Where(node => !node.isFile)) first.SetOpen(openMask, true);
            return root;
        }

        internal static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

        private static void Sort(DeltaVResourceTreeNode node)
        {
            node.children = node.children.Cast<DeltaVResourceTreeNode>()
                .OrderBy(child => child.isFile ? 1 : 0)
                .ThenBy(child => child.label, StringComparer.OrdinalIgnoreCase)
                .Cast<TreeNode>().ToList();
            foreach (DeltaVResourceTreeNode child in node.children.Cast<DeltaVResourceTreeNode>()) Sort(child);
        }
    }

    internal sealed class Listing_DeltaVResourceTree : Listing_Tree
    {
        private readonly HashSet<string> selected;
        private readonly bool single;
        private Rect visibleRect;

        internal Listing_DeltaVResourceTree(HashSet<string> selected, bool single)
        { this.selected = selected; this.single = single; }

        internal void DrawChildren(DeltaVResourceTreeNode root, int openMask, Rect visible)
        {
            visibleRect = visible;
            foreach (DeltaVResourceTreeNode child in root.children.Cast<DeltaVResourceTreeNode>())
                DrawNode(child, 0, openMask);
        }

        private void DrawNode(DeltaVResourceTreeNode node, int indent, int openMask)
        {
            if (visibleRect.Overlaps(new Rect(0f, curY, ColumnWidth, lineHeight)))
            {
                if (!node.isFile) OpenCloseWidget(node, indent, openMask);
                string label = node.isFile && !node.available
                    ? "DeltaV_ResourceTreeMissingPath".Translate(node.label) : node.label;
                LabelLeft(label, node.path, indent, textColor: node.available ? (Color?)null : Color.gray);
                if (single)
                {
                    if (node.isFile && Widgets.RadioButton(LabelWidth, curY,
                            selected.Contains(node.path), disabled: !node.available))
                    { selected.Clear(); selected.Add(node.path); }
                }
                else if (node.isFile)
                {
                    bool value = selected.Contains(node.path);
                    bool before = value;
                    Widgets.Checkbox(new Vector2(LabelWidth, curY), ref value, lineHeight,
                        disabled: false, paintable: true);
                    if (value != before) SetSelected(node, value);
                }
                else
                {
                    MultiCheckboxState before = SelectionState(node);
                    MultiCheckboxState value = Widgets.CheckboxMulti(
                        new Rect(LabelWidth, curY, lineHeight, lineHeight), before, paintable: true);
                    if (value != before) SetSelected(node, value == MultiCheckboxState.On);
                }
            }
            EndLine();
            if (!node.isFile && IsOpen(node, openMask))
                foreach (DeltaVResourceTreeNode child in node.children.Cast<DeltaVResourceTreeNode>())
                    DrawNode(child, indent + 1, openMask);
        }

        private MultiCheckboxState SelectionState(DeltaVResourceTreeNode node)
        {
            List<DeltaVResourceTreeNode> files = node.DescendantFiles().ToList();
            int count = files.Count(file => selected.Contains(file.path));
            if (count == 0) return MultiCheckboxState.Off;
            return count == files.Count ? MultiCheckboxState.On : MultiCheckboxState.Partial;
        }

        private void SetSelected(DeltaVResourceTreeNode node, bool value)
        {
            foreach (DeltaVResourceTreeNode file in node.DescendantFiles())
                if (value) selected.Add(file.path); else selected.Remove(file.path);
        }
    }

    internal sealed class Dialog_DeltaVResourceSelector : Window
    {
        private const int OpenMask = TreeOpenMasks.Default;
        private readonly Action<List<string>> apply;
        private readonly HashSet<string> selected;
        private readonly List<string> available;
        private readonly DeltaVResourceTreeNode root;
        private readonly string title;
        private readonly bool single;
        private readonly string automaticLabel;
        private Vector2 scrollPosition;
        private float viewHeight = 100f;
        private string scanError;

        public override Vector2 InitialSize => new Vector2(720f, 720f);

        internal static void OpenSingle(string title, string current, Func<List<string>> scan,
            Action<string> apply, string automaticLabel = null, string logName = "resource")
        {
            Find.WindowStack.Add(new Dialog_DeltaVResourceSelector(title, new[] { current }, scan,
                paths => apply(paths.SingleOrDefault() ?? string.Empty), true, automaticLabel, logName));
        }

        internal static void OpenMultiple(string title, IEnumerable<string> current,
            Func<List<string>> scan, Action<List<string>> apply, string logName = "resource")
        {
            Find.WindowStack.Add(new Dialog_DeltaVResourceSelector(title, current, scan, apply,
                false, null, logName));
        }

        private Dialog_DeltaVResourceSelector(string title, IEnumerable<string> current,
            Func<List<string>> scan, Action<List<string>> apply, bool single,
            string automaticLabel, string logName)
        {
            this.title = title;
            this.apply = apply;
            this.single = single;
            this.automaticLabel = automaticLabel;
            selected = new HashSet<string>(current.Where(path => !path.NullOrEmpty())
                .Select(DeltaVResourceTreeNode.Normalize), StringComparer.OrdinalIgnoreCase);
            try { available = scan?.Invoke() ?? new List<string>(); }
            catch (Exception ex)
            {
                available = new List<string>();
                scanError = ex.Message;
                Log.Warning($"[DeltaV] {logName} directory scan failed: {ex.Message}");
            }
            root = DeltaVResourceTreeNode.Build(available.Concat(selected), available, OpenMask);
            doCloseX = true;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 52f), title);
            Text.Font = GameFont.Small;
            Rect tools = new Rect(0f, 54f, inRect.width, 30f);
            if (single)
            {
                if (automaticLabel != null && Widgets.RadioButtonLabeled(tools,
                        automaticLabel, selected.Count == 0)) selected.Clear();
            }
            else if (scanError == null)
            {
                Widgets.Label(tools.LeftPart(.48f),
                    "DeltaV_ResourceTreeCurrentCount".Translate(selected.Count));
                if (Widgets.ButtonText(new Rect(inRect.width - 250f, tools.y, 120f, tools.height),
                        "ClearAll".Translate())) selected.Clear();
                if (Widgets.ButtonText(new Rect(inRect.width - 120f, tools.y, 120f, tools.height),
                        "AllowAll".Translate()))
                { selected.Clear(); selected.UnionWith(available); }
            }

            float treeTop = !single || automaticLabel != null ? 92f : 54f;
            Rect treeRect = new Rect(0f, treeTop, inRect.width, inRect.height - treeTop - 50f);
            Widgets.DrawMenuSection(treeRect);
            Rect inner = treeRect.ContractedBy(6f);
            if (scanError != null)
            {
                GUI.color = ColorLibrary.RedReadable;
                Widgets.Label(inner, "DeltaV_ResourceTreeScanFailed".Translate(scanError));
                GUI.color = Color.white;
            }
            else if (available.Count == 0 && selected.Count == 0)
                Widgets.Label(inner, "DeltaV_ResourceTreeNoFiles".Translate());
            else
            {
                Rect view = new Rect(0f, 0f, inner.width - 16f, Math.Max(inner.height, viewHeight));
                Rect visible = new Rect(0f, scrollPosition.y, view.width, inner.height);
                Widgets.BeginScrollView(inner, ref scrollPosition, view);
                var listing = new Listing_DeltaVResourceTree(selected, single);
                listing.Begin(view);
                listing.DrawChildren(root, OpenMask, visible);
                listing.End();
                if (Event.current.type == EventType.Layout) viewHeight = listing.CurHeight + 12f;
                Widgets.EndScrollView();
            }

            float buttonY = inRect.height - 38f;
            if (Widgets.ButtonText(new Rect(0f, buttonY, 120f, 32f), "CancelButton".Translate())) Close();
            bool canApply = single
                ? selected.Count == 0 ? automaticLabel != null : available.Any(selected.Contains)
                : scanError == null;
            if (Widgets.ButtonText(new Rect(inRect.width - 120f, buttonY, 120f, 32f),
                    "OK".Translate(), active: canApply))
            {
                Close();
                apply(selected.OrderBy(path => path, StringComparer.Ordinal).ToList());
            }
        }
    }
}
