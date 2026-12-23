using System;
using Gilzoide.FlexUi;
using Gilzoide.FlexUi.Yoga;
using TMPro;
using UnityEngine;

namespace StageTourCustomSongs;

internal static partial class NativeCustomSetlists
{
    // Include a parent only where the same name exists under another path.
    // Compare every folder level, since an intermediate folder is selectable too.
    private static string FolderSelectionLabel()
    {
        if (folder.Length == 0) return null;
        if (folder.Length == 1) return folder[0];
        var first = folder.Length - 1;
        foreach (var id in pointers.Keys)
        {
            var other = charts[id].Folder;
            for (var end = 0; end < other.Length; end++)
            {
                if (other[end] != folder[^1]) continue;
                var i = folder.Length - 1;
                var j = end;
                while (i >= 0 && j >= 0 && other[j] == folder[i]) { i--; j--; }
                if (i < 0 && j < 0) continue;
                first = Math.Min(first, Math.Max(0, i));
                if (first == 0) return SelectedFolderPath;
            }
        }
        return string.Join(" / ", folder, first, folder.Length - first);
    }

    // Find has room for one line. Keep both ends of long names so that
    // collections with a common prefix retain the part that differs.
    private static string FitFolderValue(TMP_Text label, string name)
    {
        // The side label sizes itself to its previous value. Measuring that
        // rectangle would let the width of "All" decide every later selection.
        const float width = 306;
        if (label.GetPreferredValues(name).x <= width) return name;
        string Shorten(int count)
        {
            var head = (count + 1) / 2;
            var tail = name.Length - count / 2;
            if (head > 0 && char.IsHighSurrogate(name[head - 1])) head--;
            if (tail < name.Length && char.IsLowSurrogate(name[tail])) tail++;
            return name[..head] + "…" + name[tail..];
        }
        int low = 0, high = name.Length - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (label.GetPreferredValues(Shorten(mid)).x <= width) low = mid;
            else high = mid - 1;
        }
        return Shorten(low);
    }

    private static void FitFolderRow(Transform item, TMP_Text label, bool withCount)
    {
        // Keep one native navigation target and leave the song count at its
        // normal width. Only long rows need extra vertical space.
        var width = withCount ? 388 : 510;
        var lines = Math.Clamp((int)Math.Ceiling(label.GetPreferredValues(label.text).x / width), 1, 4);
        if (lines == 1 || item.GetComponent<FlexLayout>() is not { } layout) return;
        // The native 22-point face needs 34.63 canvas units per line.
        var height = 8 + 35 * lines;
        layout.MinHeight = layout.MaxHeight = layout.Height = new YGValue(height, Unit.Point);
        label.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height - 4);
        label.enableWordWrapping = true;
        label.fontSizeMin = 18;
        label.fontSizeMax = 22;
        label.enableAutoSizing = true;
    }

    private static void FitFolderPath(TMP_Text label, string[] path)
    {
        // The native dialog has a two-line slot between the title and list.
        // Drop whole ancestors from the left before sacrificing the current folder.
        label.richText = false;
        label.enableWordWrapping = true;
        label.enableAutoSizing = false;
        label.fontSize = 18;
        label.alignment = TextAlignmentOptions.Center;
        label.rectTransform.anchoredPosition -= new Vector2(0, 24);
        label.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 60);
        for (var first = 0; first < path.Length; first++)
        {
            var value = (first == 0 ? "" : "… / ") + string.Join(" / ", path, first, path.Length - first);
            if (first + 1 < path.Length && label.GetPreferredValues(value, 550, float.PositiveInfinity).y > 60)
                continue;
            label.text = value;
            break;
        }
    }
}
