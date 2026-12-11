using BepInEx.Logging;
using HarmonyLib;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.MusicLibrary;
using UnityEngine;

namespace StageTourCustomSongs;

internal static class QuickplayPointerSelection
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Quickplay Input");
    private static Click pending;

    private sealed record Click(DynamicNavGroup Group, string SongId, float ViewportY, float ExpiresAt);

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(Navigatable), nameof(Navigatable.Select)),
            prefix: Hook(nameof(CaptureMouseSelection)), postfix: Hook(nameof(KeepMouseSelection)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NavScroller), "LateUpdate"),
            postfix: Hook(nameof(KeepClickedSongVisible)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(QuickplayPointerSelection), name);

    private static void CaptureMouseSelection(Navigatable __instance, SelectionOrigin __1, out Click __state)
    {
        __state = null;
        // The native list's first click selects with MouseHover. A selected row's click submits,
        // and a wheel, scrollbar, or controller movement uses a different selection origin.
        if (!QuickplayCatalog.Ready || __1 != SelectionOrigin.MouseHover || __instance.Selected
            || __instance.TryCast<SongListItem>() is not { } row
            || row._entry?.Id is not { } songId || !CustomSongs.IsOnSoloQuickplayLibrary)
            return;

        var group = row._musicLibrary?._songList?.NavGroup;
        if (!group || row.NavGroup?.Pointer != group.Pointer || group.NavScroller?._viewport is not { } viewport
            || !viewport || row.transform.TryCast<RectTransform>() is not { } item)
            return;
        var bounds = viewport.rect;
        var viewportY = Mathf.Clamp(RowPosition(viewport, item).y, bounds.yMin + 1, bounds.yMax - 1);
        __state = new Click(group, songId, viewportY, Time.unscaledTime + 0.35f);
    }

    private static void KeepMouseSelection(Click __state)
    {
        if (__state is not null)
            pending = __state;
    }

    private static void KeepClickedSongVisible(NavScroller __instance)
    {
        var click = pending;
        if (click is null)
            return;
        if (Time.unscaledTime > click.ExpiresAt || !click.Group)
        {
            pending = null;
            return;
        }
        if (__instance.NavGroup?.Pointer != click.Group.Pointer)
            return;

        // The native click selects the song and still owns submit. A wheel animation or the
        // list's pooled rows may settle later, so check the actual row after native scrolling.
        var row = click.Group.SelectedNavigatable?.TryCast<SongListItem>();
        if (!QuickplayCatalog.Ready || !CustomSongs.IsOnSoloQuickplayLibrary
            || (row && (!row.Selected || row._entry?.Id != click.SongId)))
        {
            pending = null;
            return;
        }

        var viewport = __instance._viewport;
        if (!viewport || !row || row.transform.TryCast<RectTransform>() is not { } item)
            return;
        var bounds = viewport.rect;
        var selectedY = RowPosition(viewport, item).y;
        if (selectedY >= bounds.yMin && selectedY <= bounds.yMax)
            return;

        try
        {
            __instance.SnapContentTo(row);
            var position = RowPosition(viewport, item);
            if ((position.y < bounds.yMin || position.y > bounds.yMax)
                && __instance._content is { } content && content && content.parent is { } parent && parent)
            {
                // A recycled list may temporarily use content bounds from before the click.
                // Restore the visible anchor when the native snap still leaves the row clipped.
                var worldDelta = viewport.TransformVector(Vector3.up * (click.ViewportY - position.y));
                var localDelta = parent.InverseTransformVector(worldDelta);
                content.anchoredPosition += new Vector2(0, localDelta.y);
            }
        }
        catch (System.Exception error)
        {
            pending = null;
            Log.LogWarning($"Could not keep the clicked Quickplay row visible: {error.Message}");
        }
    }

    private static Vector3 RowPosition(RectTransform viewport, RectTransform item)
        => viewport.InverseTransformPoint(item.TransformPoint(item.rect.center));
}
