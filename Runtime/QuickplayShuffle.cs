using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using RebirthClient.Common.Input;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.MusicLibrary;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace StageTourCustomSongs;

internal static class QuickplayShuffle
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Shuffle");
    private static MusicLibrary library;
    private static GameObject row;
    private static float shuffleAfterFindUntil;

    internal static void Attach(MusicLibrary page)
    {
        if (page == library) return;
        library = page;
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
        shuffleAfterFindUntil = 0;
    }

    private static void FromFind()
    {
        if (!library || !library._sortingAndFilteringMenu.isActiveAndEnabled) return;
        library.ShowSortingAndFiltering(false);
        shuffleAfterFindUntil = Time.unscaledTime + 2;
    }

    internal static bool HandleInput(IntPtr page, IntPtr input)
    {
        if (!library || library._page.Pointer != page
            || (MenuAction)Marshal.ReadByte(input, 0x10) != MenuAction.Right || !CanShuffle())
            return false;

        if ((MenuInputState)Marshal.ReadInt32(input, 0x14) == MenuInputState.Press)
            Shuffle();
        return true;
    }

    private static bool CanShuffle() => library && library._page.IsCurrentPage
        && !library._pageManager.Transitioning && !library._dialogManager.IsDialogOpen
        && QuickplayCatalog.Ready && QuickplayCatalog.IsPlayableLibrary(library)
        && !library._sortingAndFilteringMenu.isActiveAndEnabled
        && library._moreInfoPanel?.isActiveAndEnabled != true
        && library._songList.NavGroup.Focused && !QuickplaySearch.HasEditorFocus(library);

    internal static void Update()
    {
        if (Time.unscaledTime >= shuffleAfterFindUntil && Keyboard.current?.f8Key.wasPressedThisFrame != true) return;
        if (CanShuffle()) Shuffle();
    }

    private static void Shuffle()
    {
        shuffleAfterFindUntil = 0;
        try
        {
            var list = library._songList;
            var nav = list.NavGroup;
            var current = nav.SelectedElement;
            var count = Math.Min(nav.ElementCount, list.RebirthClient_Common_Menu_IDynamicNavProvider_GetItemCount());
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
