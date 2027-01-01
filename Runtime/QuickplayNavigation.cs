using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common;
using RebirthClient.Common.Input;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.NavIcons;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Song;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplayNavigation
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Navigation");
    private const float TapSeconds = 0.35f;
    private static InputDevice orange;
    private static float pressedAt;
    private static bool used;
    private static bool setlistHold;
    private static NavbarEntry orangeEntry;
    private static string originalOrange;
    private static NavbarEntry section, navigate;
    private static IntPtr pad;
    private static Il2CppReferenceArray<InputActionReference> horizontal;
    private static bool picking;
    private static float pickDeadline;

    private static bool HasSections(MusicLibrary library) =>
        SongList.Sort != SongAttribute.Playlist && !QuickplaySearch.OwnsSearch
        && QuickplayCatalog.IsLocalQuickplay(library) && !NativeCustomSetlists.IsBrowsing;

    private static bool Focused(MusicLibrary library) => HasSections(library)
        && library._page.IsCurrentPage && !library._pageManager.Transitioning
        && !library._dialogManager.IsDialogOpen && !library._sortingAndFilteringMenu.isActiveAndEnabled
        && !library._moreInfoPanel.isActiveAndEnabled && library._songList.NavGroup.Focused;

    // The native list includes both headings and playable items, plus a possible leading header.
    // Resolve the current filtered indices only on input. Ratings and filters can rebuild them.
    private static int Destination(MusicLibrary library, int direction)
    {
        var nav = library._songList.NavGroup;
        var catalog = CustomSongs.LocalQuickplayCatalog ?? GlobalVariables.Songs.Cache;
        var indices = catalog._sectionIndices;
        var count = indices.Count;
        var offset = nav.ElementCount - count;
        if (count == 0 || offset is < 0 or > 1) return -1;
        var current = nav.SelectedElement - offset;
        var sort = SongList.Sort;
        if (direction == 0)
        {
            // Reservoir sampling gives each other visible song one chance, without a second list.
            int chosen = -1, matches = 0;
            // Genre can list one chart under multiple headings.
            var seen = sort == SongAttribute.Genre ? new HashSet<string>(StringComparer.Ordinal) : null;
            if (seen != null && library._selectedEntry != null) seen.Add(library._selectedEntry.Id);
            for (int i = 0; i < count; i++)
            {
                if (i == current || catalog.GetItemType(sort, i) != SongContainer.ItemType.Song) continue;
                if (seen != null)
                {
                    catalog.GetItem(sort, i, out _, out _, out var song);
                    if (song == null || !seen.Add(song.Id)) continue;
                }
                if (System.Random.Shared.Next(++matches) == 0) chosen = i + offset;
            }
            return chosen;
        }
        if (current < 0 || current >= count) return -1;
        var origin = indices[current].Section;
        for (int i = current + direction; i >= 0 && i < count; i += direction)
        {
            if (indices[i].Section == origin || catalog.GetItemType(sort, i) != SongContainer.ItemType.Song) continue;
            var target = indices[i].Section;
            while (i > 0 && indices[i - 1].Section == target
                && catalog.GetItemType(sort, i - 1) == SongContainer.ItemType.Song) i--;
            return i + offset;
        }
        return -1;
    }

    internal static bool CanPick(MusicLibrary library) => HasSections(library)
        && library._songList?.NavGroup is { ElementCount: > 1 };

    internal static void Pick(MusicLibrary library)
    {
        if (!CanPick(library) || !library._sortingAndFilteringMenu.isActiveAndEnabled
            || library._dialogManager.IsDialogOpen) return;
        // Find restores its previous selection while closing. Choose after that restoration.
        picking = true;
        pickDeadline = Time.unscaledTime + 2f;
        library.ShowSortingAndFiltering(false);
    }

    internal static bool Handle(MusicLibrary library, MenuAction action, IntPtr input)
    {
        if (action is not (MenuAction.Left or MenuAction.Right or MenuAction.Orange)
            && !(orange != null && action is MenuAction.Up or MenuAction.Down)) return false;
        var pointer = Marshal.ReadIntPtr(input);
        if (pointer == IntPtr.Zero || !Focused(library) || library._selectedEntry == null) return false;
        var control = new InputControl(pointer);
        var device = control.device;
        if (device == null) return false;
        var state = (MenuInputState)Marshal.ReadInt32(input, 0x14);
        if (action == MenuAction.Orange)
        {
            if (!InputSystem.IsFirstLayoutBasedOnSecond(device.layout, "FiveFretGuitar")) return false;
            if (state == MenuInputState.Press)
            {
                if (orange != null) return true;
                orange = device;
                pressedAt = Time.unscaledTime;
                used = false;
                setlistHold = false;
                return true;
            }
            if (orange?.Pointer != device.Pointer) return false;
            // Enhancement registers its setlist action on the native Orange hold.
            // Wait for release so a late strum can still turn the hold into a section jump.
            if (state == MenuInputState.Hold && CustomSongs.EnhancementLoaded)
                setlistHold = true;
            if (state == MenuInputState.Release)
            {
                var toggle = !used && setlistHold;
                var tap = !used && !toggle && Time.unscaledTime - pressedAt < TapSeconds;
                EndHold();
                if (tap) library.CycleViewedInstrument();
                else if (toggle) library._songList.NavGroup._onOrangeHold?.Invoke();
            }
            return true;
        }

        int direction;
        if (action is MenuAction.Left or MenuAction.Right)
        {
            var controller = device.TryCast<Gamepad>();
            if (controller == null || control.parent?.Pointer != controller.dpad.Pointer) return false;
            direction = action == MenuAction.Left ? -1 : 1;
        }
        else
        {
            if (orange?.Pointer != device.Pointer || control.parent?.name != "dpad") return false;
            direction = action == MenuAction.Up ? -1 : 1;
            if (state == MenuInputState.Press) used = true;
        }
        if (state == MenuInputState.Press)
        {
            int index = Destination(library, direction);
            if (index >= 0) library._songList.NavGroup.SelectElement(index, true, SelectionOrigin.Navigation);
        }
        return true;
    }

    private static void EndHold()
    {
        orange = null;
        setlistHold = false;
        if (orangeEntry && orangeEntry._text && orangeEntry._text.text == "Strum to Jump Section")
            QuickplaySearch.SetPromptText(orangeEntry._text, originalOrange);
        orangeEntry = null;
    }

    internal static void Reset()
    {
        picking = false;
        EndHold();
        ReleaseSection();
    }

    private static void ReleaseSection()
    {
        if (section) Object.Destroy(section.gameObject);
        if (horizontal != null)
            foreach (var action in horizontal) if (action) Object.Destroy(action);
        horizontal = null;
        section = navigate = null;
        pad = IntPtr.Zero;
    }

    internal static void Update(MusicLibrary library)
    {
        try
        {
            if (picking && Time.unscaledTime > pickDeadline) picking = false;
            if (!Focused(library) || (!picking && library._selectedEntry == null))
            {
                if (orange != null) EndHold();
                if (section && section.gameObject.activeSelf) section.gameObject.SetActive(false);
                return;
            }
            if (picking)
            {
                picking = false;
                int index = Destination(library, 0);
                if (index >= 0) library._songList.NavGroup.SelectElement(index, true, SelectionOrigin.Navigation);
            }
            var manager = library._pageManager.NavbarManager;
            if (orange != null)
            {
                if (!orange.added || !Application.isFocused) EndHold();
                else if (!orangeEntry && (used || Time.unscaledTime - pressedAt >= TapSeconds))
                {
                    var entries = manager._spawnedEntries;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        var e = entries[i];
                        if (!e || !e.isActiveAndEnabled || e._actions is not { Length: 1 } a
                            || a[0].action.name != nameof(MenuAction.Orange)) continue;
                        orangeEntry = e;
                        originalOrange = e._text.text;
                        QuickplaySearch.SetPromptText(e._text, "Strum to Jump Section");
                        break;
                    }
                }
            }
            var source = manager._glyphSource;
            var device = source.Device;
            if (device == null && source.Player != null)
                device = GlobalVariables.Input.GetPlayerMainDevice(GlobalVariables.Players.GetPlayerIndex(source.Player));
            UpdateSection(manager, device?.TryCast<Gamepad>());
        }
        catch (Exception error)
        {
            Reset();
            Log.LogWarning($"Could not update Quickplay controls. {error.Message}");
        }
    }

    private static void UpdateSection(NavbarManager manager, Gamepad controller)
    {
        if (controller == null || !manager.Visible)
        {
            if (section && section.gameObject.activeSelf) section.gameObject.SetActive(false);
            return;
        }
        if (section && navigate && navigate.isActiveAndEnabled && navigate._manager == manager)
        {
            if (!section.gameObject.activeSelf) section.gameObject.SetActive(true);
            if (pad == controller.Pointer) return;
        }
        else
        {
            ReleaseSection();
            var entries = manager._spawnedEntries;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!e || !e.isActiveAndEnabled || e._actions is not { Length: 2 } a
                    || a[0].action.name != nameof(MenuAction.Up)) continue;
                var map = a[0].action.actionMap;
                horizontal = new Il2CppReferenceArray<InputActionReference>(2);
                horizontal[0] = InputActionReference.Create(map.FindAction("Left", true));
                horizontal[1] = InputActionReference.Create(map.FindAction("Right", true));
                navigate = e;
                section = Object.Instantiate(e, e.transform.parent, false);
                section._actions = horizontal;
                section.transform.SetSiblingIndex(e.transform.GetSiblingIndex() + 1);
                section.gameObject.AddComponent<CanvasGroup>().blocksRaycasts = false;
                QuickplaySearch.SetPromptText(section._text, "Section");
                break;
            }
        }
        if (!section) return;
        section.SetGlyphsForDevice(controller);
        pad = controller.Pointer;
    }
}
