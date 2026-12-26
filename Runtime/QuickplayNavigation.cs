using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using RebirthClient.Common.Input;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace StageTourCustomSongs;

internal static class QuickplayNavigation
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Quickplay Navigation");
    private const float ShuffleHoldSeconds = .45f;
    private static readonly Dictionary<(int Player, IntPtr Control), float> OrangePresses = new();
    private static MusicLibrary library;
    private static GameObject row;
    private static float shuffleAfterFindUntil;

    internal static void Attach(MusicLibrary page)
    {
        if (page == library) return;
        library = page;
        OrangePresses.Clear();
        shuffleAfterFindUntil = 0;
    }

    internal static void AddRow(SortingAndFilteringMenu menu, Transform staging, Transform parent, int index)
    {
        try
        {
            row = QuickplayEntry.AddFindCommand(menu, staging, parent, index, "Shuffle", FromFind);
        }
        catch (Exception error)
        {
            Release();
            Log.LogWarning($"Could not add Shuffle to Find: {error.Message}");
        }
    }

    internal static void SetVisible(bool visible)
    {
        if (row) row.SetActive(visible);
        if (!visible) Attach(null);
    }

    internal static void Release()
    {
        if (row) Object.Destroy(row);
        row = null;
        OrangePresses.Clear();
        shuffleAfterFindUntil = 0;
    }

    private static void FromFind()
    {
        if (!library || !library._sortingAndFilteringMenu.isActiveAndEnabled) return;
        library.ShowSortingAndFiltering(false);
        shuffleAfterFindUntil = Time.unscaledTime + 2;
    }

    internal static bool HandleInput(IntPtr page, int player, IntPtr input, out bool replayOrangePress)
    {
        replayOrangePress = false;
        if (!library || library._page.Pointer != page) return false;
        var action = (MenuAction)Marshal.ReadByte(input, 0x10);
        var state = (MenuInputState)Marshal.ReadInt32(input, 0x14);
        if (action == MenuAction.Orange)
            return HandleOrange(player, Marshal.ReadIntPtr(input), state, out replayOrangePress);
        if (action is not (MenuAction.Left or MenuAction.Right) || !CanNavigate()
            || SongList.Sort == SongAttribute.Playlist || !string.IsNullOrEmpty(library._songList._searching?.Argument))
            return false;
        if (state is MenuInputState.Press or MenuInputState.Repeat)
            JumpSection(action == MenuAction.Right);
        return true;
    }

    private static bool HandleOrange(int player, IntPtr control, MenuInputState state, out bool replayPress)
    {
        replayPress = false;
        if (control == IntPtr.Zero) return false;
        var key = (player, control);
        if (state == MenuInputState.Press)
        {
            OrangePresses.Remove(key);
            if (!CanNavigate()) return false;
            OrangePresses[key] = Time.unscaledTime;
            return true;
        }
        if (!OrangePresses.TryGetValue(key, out var pressedAt)) return false;

        if (state == MenuInputState.Release)
        {
            OrangePresses.Remove(key);
            if (pressedAt < 0 || !CanNavigate()) return true;
            if (Time.unscaledTime - pressedAt >= ShuffleHoldSeconds) Shuffle();
            else replayPress = true;
            return !replayPress;
        }
        if (state is MenuInputState.Hold or MenuInputState.Repeat
            && pressedAt >= 0 && Time.unscaledTime - pressedAt >= ShuffleHoldSeconds)
        {
            // Consume the rest of this press even if focus changed while Orange was held.
            OrangePresses[key] = -1;
            if (CanNavigate()) Shuffle();
        }
        return true;
    }

    private static bool CanNavigate() => library && library._page.IsCurrentPage
        && !library._pageManager.Transitioning && !library._dialogManager.IsDialogOpen
        && QuickplayCatalog.Ready && QuickplayCatalog.IsPlayableLibrary(library)
        && !library._sortingAndFilteringMenu.isActiveAndEnabled
        && library._moreInfoPanel?.isActiveAndEnabled != true
        && library._songList.NavGroup.Focused && !QuickplaySearch.HasEditorFocus(library);

    internal static void Update()
    {
        if (Time.unscaledTime >= shuffleAfterFindUntil && Keyboard.current?.f8Key.wasPressedThisFrame != true) return;
        if (CanNavigate()) Shuffle();
    }

    private static void JumpSection(bool forward)
    {
        var list = library._songList;
        var nav = list.NavGroup;
        var count = RowCount(list);
        var section = list._sectionPrefab?.Pointer ?? IntPtr.Zero;
        var song = list._songPrefab?.Pointer ?? IntPtr.Zero;
        if (count <= 1 || section == IntPtr.Zero || song == IntPtr.Zero) return;

        var target = FindSectionSong(count, nav.SelectedElement, forward, section, song,
            index => list.RebirthClient_Common_Menu_IDynamicNavProvider_GetPrefabAt(index)?.Pointer ?? IntPtr.Zero);
        if (target >= 0) nav.SelectElement(target, true, SelectionOrigin.Programmatically);
    }

    private static int FindSectionSong(int count, int current, bool forward, IntPtr section, IntPtr song,
        Func<int, IntPtr> prefabAt)
    {
        var currentRow = Math.Clamp(current, 0, count - 1);
        if (forward)
        {
            var crossedSection = false;
            for (var index = currentRow + 1; index < count; index++)
            {
                var prefab = prefabAt(index);
                if (prefab == section) crossedSection = true;
                if (crossedSection && prefab == song) return index;
            }
            return -1;
        }

        // Skip the current section, then walk back to the first song of the preceding one.
        while (currentRow > 0 && prefabAt(currentRow) != section) currentRow--;
        var firstSong = -1;
        for (var index = currentRow - 1; index > 0; index--)
        {
            var prefab = prefabAt(index);
            if (prefab == song) firstSong = index;
            else if (prefab == section && firstSong >= 0) return firstSong;
        }
        return -1;
    }

    private static int RowCount(SongList list) => Math.Min(list.NavGroup.ElementCount,
        list.RebirthClient_Common_Menu_IDynamicNavProvider_GetItemCount());

    private static void Shuffle()
    {
        shuffleAfterFindUntil = 0;
        try
        {
            var list = library._songList;
            var nav = list.NavGroup;
            var current = nav.SelectedElement;
            var count = RowCount(list);
            if (count <= 1) return;
            var songPrefab = list._songPrefab.Pointer;
            var expanded = NativeCustomSetlists.ExpandedSongRows(list, count);
            var target = FindSong(count, current, index =>
                expanded?[index] != false
                && list.RebirthClient_Common_Menu_IDynamicNavProvider_GetPrefabAt(index)?.Pointer == songPrefab);
            if (target >= 0)
                nav.SelectElement(target, true, SelectionOrigin.Programmatically);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not shuffle the Quickplay song list: {error.Message}");
        }
    }

    private static int FindSong(int count, int current, Func<int, bool> isSong)
    {
        // Most rows are songs. Sample cheaply first, then scan sparse lists for an eligible row.
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var index = Random.Shared.Next(1, count);
            if (index != current && isSong(index)) return index;
        }

        var target = -1;
        var candidates = 0;
        for (var index = 1; index < count; index++)
        {
            if (index != current && isSong(index) && Random.Shared.Next(++candidates) == 0)
                target = index;
        }
        return target;
    }
}
