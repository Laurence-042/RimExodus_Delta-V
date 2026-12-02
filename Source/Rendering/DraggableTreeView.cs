using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace DeltaV
{
    internal enum TreePlacement { Before, Inside, After, RootEnd }

    internal sealed class DraggableTreeView<TId>
    {
        private const float RowHeight = 34f;
        private Vector2 scroll;
        private TId pressed;
        private bool armed;
        private bool pointerDown;

        internal static TreePlacement? HitTest(Rect root, Rect viewport, int count, float offset,
            Vector2 pointer, out int index)
        {
            index = -1;
            if (root.Contains(pointer)) return TreePlacement.RootEnd;
            if (!viewport.Contains(pointer)) return null;
            float y = pointer.y - viewport.y + offset;
            index = Mathf.FloorToInt(y / RowHeight);
            if (index < 0 || index >= count) return null;
            float within = y - index * RowHeight;
            if (within < 8f) return TreePlacement.Before;
            return within >= RowHeight - 8f ? TreePlacement.After : TreePlacement.Inside;
        }

        internal void Draw(Rect rect, IReadOnlyList<(TId id, int depth)> rows, string rootLabel,
            Action<Rect, TId> drawRow, Action<TId> select,
            Func<TId, TId, TreePlacement, (bool valid, string hint)> preview,
            Action<TId, TId, TreePlacement> drop)
        {
            Rect root = new Rect(rect.x, rect.y, rect.width, 28f);
            Rect viewport = new Rect(rect.x, root.yMax + 2f, rect.width, rect.height - root.height - 2f);
            Rect content = new Rect(0f, 0f, viewport.width - 16f, Mathf.Max(viewport.height, rows.Count * RowHeight));
            Rect body = new Rect(viewport.x, viewport.y, content.width, viewport.height);
            Vector2 pointer = Event.current.mousePosition;
            if (Event.current.type == EventType.MouseDown) armed = pointerDown = false;
            if (Event.current.rawType == EventType.MouseUp) pointerDown = false;
            if (Event.current.type == EventType.Repaint && pointerDown && DragAndDropWidget.Dragging && body.Contains(pointer))
            {
                float edge = pointer.y - body.y < 20f ? -1f : body.yMax - pointer.y < 20f ? 1f : 0f;
                scroll.y += edge * 8f;
            }
            scroll.y = Mathf.Clamp(scroll.y, 0f, content.height - viewport.height);
            int group = DragAndDropWidget.NewGroup();
            bool dragging = false;
            Widgets.BeginScrollView(viewport, ref scroll, content);
            for (int i = 0; i < rows.Count; i++)
            {
                var (id, depth) = rows[i];
                Rect row = new Rect(0f, i * RowHeight, content.width, RowHeight);
                float indent = Mathf.Min(depth * 14f, content.width / 2f);
                Rect handle = new Rect(indent, row.y, 24f, RowHeight);
                bool visible = row.yMax > scroll.y && row.y < scroll.y + body.height;
                if (visible)
                {
                    drawRow(new Rect(handle.xMax, row.y, row.width - handle.xMax, RowHeight), id);
                    Widgets.Label(handle, "≡");
                    if (body.Contains(pointer) && Event.current.type == EventType.MouseDown
                        && Event.current.button == 0 && Mouse.IsOver(handle))
                    {
                        pressed = id;
                        armed = pointerDown = true;
                    }
                    if (Widgets.ButtonInvisible(new Rect(handle.xMax, row.y, row.width - handle.xMax, RowHeight)))
                        select(id);
                }
                // Verse identifies the dragged row by registration index across repaints.
                if ((Event.current.type == EventType.Repaint || (visible && body.Contains(pointer)))
                    && DragAndDropWidget.Draggable(group, handle, id, () =>
                    {
                        if (armed && EqualityComparer<TId>.Default.Equals(id, pressed)) select(id);
                    }) && armed && EqualityComparer<TId>.Default.Equals(id, pressed))
                    dragging = true;
            }
            Widgets.EndScrollView();
            string hint = rootLabel;
            TreePlacement? hit = HitTest(root, body, rows.Count, scroll.y, pointer, out int index);
            if (dragging && hit is TreePlacement placement)
            {
                TId target = index < 0 ? default : rows[index].id;
                var result = preview(pressed, target, placement);
                if (!string.IsNullOrEmpty(result.hint)) hint = result.hint;
                if (result.valid)
                {
                    Rect area = root;
                    if (index >= 0)
                    {
                        float y = body.y + index * RowHeight - scroll.y;
                        float top = placement == TreePlacement.After ? y + RowHeight - 8f
                            : placement == TreePlacement.Inside ? y + 8f : y;
                        float bottom = placement == TreePlacement.Before ? y + 8f
                            : placement == TreePlacement.Inside ? y + RowHeight - 8f : y + RowHeight;
                        area = Rect.MinMaxRect(body.x, Mathf.Max(body.y, top), body.xMax, Mathf.Min(body.yMax, bottom));
                    }
                    DragAndDropWidget.DropArea(group, area, source =>
                    {
                        if (armed && source is TId id && EqualityComparer<TId>.Default.Equals(id, pressed))
                            drop(id, target, placement);
                        armed = false;
                    }, target);
                    if (placement == TreePlacement.Before || placement == TreePlacement.After)
                    {
                        float x = body.x + Mathf.Min(rows[index].depth * 14f, content.width / 2f);
                        float y = placement == TreePlacement.Before ? area.y : area.yMax - 2f;
                        Widgets.DrawBoxSolid(new Rect(x, y, body.xMax - x, 2f), Color.white);
                    }
                    else Widgets.DrawHighlight(area);
                }
            }
            Widgets.Label(root, hint);
        }
    }
}
