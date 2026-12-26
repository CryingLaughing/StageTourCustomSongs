using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using RebirthClient.Common.Input;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.NavIcons;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace StageTourCustomSongs;

internal static class QuickplayNavigation
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Quickplay Navigation");
    private const string ShuffleLabel = "Shuffle";
    private const string BluePromptLabel = "Shuffle / Hold for More Info";
    private const float BlueHoldSeconds = .45f;
    private static readonly Dictionary<IntPtr, BluePress> BluePresses = new();
    private static MusicLibrary library;
    private static GameObject row;
    private static float shuffleAfterFindUntil;
    private static TMP_Text shufflePrompt;
    private static string originalPrompt;

    private sealed class BluePress
    {
        internal readonly ButtonControl Button;
        internal readonly float StartedAt = Time.unscaledTime;
        internal bool Finished;
        internal bool IsHold => Time.unscaledTime - StartedAt >= BlueHoldSeconds;

        internal BluePress(ButtonControl button) => Button = button;
    }

    internal static void Attach(MusicLibrary page)
    {
        if (page == library) return;
        RestoreShufflePrompt();
        library = page;
        BluePresses.Clear();
        shuffleAfterFindUntil = 0;
    }

    internal static void AddRow(SortingAndFilteringMenu menu, Transform staging, Transform parent, int index)
    {
        try
        {
            row = QuickplayEntry.AddFindCommand(menu, staging, parent, index, ShuffleLabel, FromFind);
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
        RestoreShufflePrompt();
        BluePresses.Clear();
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
        if (!library || library._page.Pointer != page) return false;
        var action = (MenuAction)Marshal.ReadByte(input, 0x10);
        if (action == MenuAction.Blue)
        {
            var control = Marshal.ReadIntPtr(input);
            return HandleBlue(control == IntPtr.Zero ? null : new InputControl(control),
                (MenuInputState)Marshal.ReadInt32(input, 0x14));
        }
        if (action is not (MenuAction.Left or MenuAction.Right) || !CanNavigate()
            || SongList.Sort == SongAttribute.Playlist || !string.IsNullOrEmpty(library._songList._searching?.Argument))
            return false;
        var state = (MenuInputState)Marshal.ReadInt32(input, 0x14);
        if (state is MenuInputState.Press or MenuInputState.Repeat)
            JumpSection(action == MenuAction.Right);
        return true;
    }

    internal static bool HandleBlue(InputControl control, MenuInputState state)
    {
        var key = control?.Pointer ?? IntPtr.Zero;
        if (state == MenuInputState.Press)
        {
            BluePresses.Remove(key);
            if (!CanNavigate()) return false;
            if (key == IntPtr.Zero) Shuffle();
            else BluePresses[key] = new BluePress(control.TryCast<ButtonControl>());
            return true;
        }

        if (!BluePresses.TryGetValue(key, out var press)) return false;
        if (state == MenuInputState.Release) BluePresses.Remove(key);
        if (!CanNavigate()) press.Finished = true;
        if (!press.Finished && (state == MenuInputState.Release || press.IsHold)) FinishBlue(press);
        return true;
    }

    private static void FinishBlue(BluePress press)
    {
        press.Finished = true;
        if (!CanNavigate()) return;
        if (!press.IsHold) Shuffle();
        else if (library._selectedEntry != null && library._moreInfoPanel is { } panel && panel)
        {
            try { panel.ToggleMoreInfoPanel(); }
            catch (Exception error) { Log.LogWarning($"Could not open Quickplay More Info: {error.Message}"); }
        }
    }

    internal static bool ShuffleFromNavbar(NavbarManager navbar)
    {
        if (!CanNavigate() || navbar != library._pageManager.NavbarManager) return false;
        Shuffle();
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
        UpdateBlue();
        if (!CanNavigate())
        {
            RestoreShufflePrompt();
            return;
        }
        ShowShufflePrompt();
        if (Time.unscaledTime >= shuffleAfterFindUntil && Keyboard.current?.f8Key.wasPressedThisFrame != true) return;
        Shuffle();
    }

    private static void UpdateBlue()
    {
        if (BluePresses.Count == 0) return;
        if (!CanNavigate())
        {
            // Keep consuming the old gesture until release or the next press.
            foreach (var press in BluePresses.Values) press.Finished = true;
            return;
        }

        // Check the bound button even when the menu sends no hold or repeat event.
        foreach (var press in BluePresses.Values)
        {
            if (press.Finished || press.Button == null || (press.Button.isPressed && !press.IsHold)) continue;
            FinishBlue(press);
            break;
        }
    }

    private static void ShowShufflePrompt()
    {
        if (shufflePrompt && shufflePrompt.isActiveAndEnabled && shufflePrompt.text == BluePromptLabel) return;
        RestoreShufflePrompt();
        var entries = library._pageManager.NavbarManager._spawnedEntries;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (!entry || !entry.isActiveAndEnabled || !entry._text || entry._actions is not { Length: 1 } actions
                || actions[0]?.action?.name != nameof(MenuAction.Blue)) continue;
            shufflePrompt = entry._text;
            originalPrompt = shufflePrompt.text;
            QuickplaySearch.SetPromptText(shufflePrompt, BluePromptLabel);
            break;
        }
    }

    internal static void RestoreShufflePrompt()
    {
        if (shufflePrompt && shufflePrompt.text == BluePromptLabel)
            QuickplaySearch.SetPromptText(shufflePrompt, originalPrompt);
        shufflePrompt = null;
        originalPrompt = null;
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
            var playlistFilter = NativeCustomSetlists.PlaylistShuffleFilter(list, count, current);
            var target = FindSong(count, current, index =>
                playlistFilter?.Invoke(index) != false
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
