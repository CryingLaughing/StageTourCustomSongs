using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using Gilzoide.FlexUi;
using Gilzoide.FlexUi.Yoga;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.Dialogs;
using RebirthClient.Common.Players;
using RebirthClient.Common.Playlists;
using RebirthClient.Common.Song;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using UnityObject = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static partial class NativeCustomSetlists
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Playlists");
    private static readonly List<INativeDetour> Hooks = new();
    private static readonly List<string> Queue = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static MusicLibrary library;
    private static GameObject browseCommand;
    private static GameObject addCommand;
    private static SongEntry selectedSong;
    private static SavedPlaylist[] saved;
    private static PlaylistContainer projected;
    private static IntPtr stockContainer;
    private static Dictionary<IntPtr, SavedPlaylist> displayed = new();
    private static bool ready;
    private static bool browsing;
    private static SongAttribute priorSort;
    private static string priorSearch;
    private static string priorSortKey;
    private static string priorSortText;
    private static ResetIndices originalReset;
    private static IsSong originalIsSong;
    private static GetItem originalGetItem;
    private static readonly ResetIndices Reset = ResetPlaylistIndices;
    private static readonly IsSong ItemIsSong = PlaylistItemIsSong;
    private static readonly GetItem Item = GetPlaylistItem;

    private sealed record SavedPlaylist(string Name, string[] Songs);
    private sealed record PlaylistFile(int Version, SavedPlaylist[] Playlists);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResetIndices(IntPtr container, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IsSong(IntPtr container, int index, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetItem(IntPtr container, int index, IntPtr playlist, IntPtr song, IntPtr method);

    internal static void Install(Harmony harmony)
    {
        try
        {
            var owner = Il2CppClassPointerStore<PlaylistContainer>.NativeClassPtr;
            Detour(owner, nameof(PlaylistContainer.ResetSectionIndices), 0, Reset, out originalReset);
            Detour(owner, nameof(PlaylistContainer.IsMenuIndexSong), 1, ItemIsSong, out originalIsSong);
            Detour(owner, nameof(PlaylistContainer.GetItem), 3, Item, out originalGetItem);
            Patch(harmony, typeof(MusicLibrary), "OnEnable", nameof(PageOpened));
            Patch(harmony, typeof(MusicLibrary), "OnDisable", nameof(PageClosed));
            Patch(harmony, typeof(MusicLibrary), "OnPlayerAddedOrRemoved", nameof(PlayersChanged));
            Patch(harmony, typeof(MusicLibrary), nameof(MusicLibrary.SongEntrySelected), nameof(SongSelected));
            Patch(harmony, typeof(MusicLibrary), nameof(MusicLibrary.OnBackButton), nameof(Back), prefix: true);
            Patch(harmony, typeof(FilterButton), nameof(FilterButton.ShowFilters), nameof(OpenArtists), prefix: true);
            Patch(harmony, typeof(PlaylistListItem), "OnSubmit", nameof(SubmitPlaylist), prefix: true);
            Patch(harmony, typeof(SortingAndFilteringMenu), nameof(SortingAndFilteringMenu.Initialize), nameof(PrepareSortOptions), prefix: true);
            Patch(harmony, typeof(MusicLibrary), nameof(MusicLibrary.ShowSortingAndFiltering), nameof(FindVisibility));
            Patch(harmony, typeof(SortingAndFilteringMenu), nameof(SortingAndFilteringMenu.OnSortingChanged), nameof(SortChanged), prefix: true);
            ready = true;
        }
        catch
        {
            Uninstall();
            throw;
        }
    }

    internal static void Uninstall()
    {
        ready = false;
        EndBrowse(refresh: false);
        RestoreSortOptions();
        ClearFilteredPlaylists();
        for (var index = Hooks.Count - 1; index >= 0; index--)
        {
            try { Hooks[index].Dispose(); }
            catch (Exception error) { Log.LogWarning($"Could not remove a playlist hook: {error.Message}"); }
        }
        Hooks.Clear();
        if (browseCommand)
            UnityObject.Destroy(browseCommand);
        if (addCommand)
            UnityObject.Destroy(addCommand);
        browseCommand = addCommand = null;
        library = null;
        selectedSong = null;
        saved = null;
        Queue.Clear();
    }

    private static void Patch(Harmony harmony, Type owner, string method, string patch, bool prefix = false)
    {
        var target = AccessTools.DeclaredMethod(owner, method) ?? throw new MissingMethodException(owner.FullName, method);
        var hook = new HarmonyMethod(typeof(NativeCustomSetlists), patch);
        harmony.Patch(target, prefix: prefix ? hook : null, postfix: prefix ? null : hook);
    }

    private static void Detour<T>(IntPtr owner, string name, int arguments, T callback, out T original) where T : Delegate
    {
        var method = IL2CPP.il2cpp_class_get_method_from_name(owner, name, arguments);
        if (method == IntPtr.Zero || Marshal.ReadIntPtr(method) == IntPtr.Zero)
            throw new MissingMethodException(typeof(PlaylistContainer).FullName, name);
        Hooks.Add(INativeDetour.CreateAndApply(Marshal.ReadIntPtr(method), callback, out original));
    }

    internal static bool IsBrowsing => browsing && SongList.Sort == SongAttribute.Playlist
        && QuickplayCatalog.IsLocalQuickplay(library);

    private static bool IsLocalQuickplayPage() => QuickplayCatalog.IsLocalQuickplay(library)
        && library._page && library._page.IsCurrentPage;

    private static void PageOpened(MusicLibrary __instance)
    {
        if (!ready)
            return;
        if (!library || library.Pointer != __instance.Pointer)
        {
            EndBrowse(refresh: false);
            library = __instance;
            browseCommand = addCommand = null;
            selectedSong = null;
        }
        SetCommandVisibility();
    }

    private static void PageClosed(MusicLibrary __instance)
    {
        if (!library || library.Pointer != __instance.Pointer)
            return;
        EndBrowse(refresh: false);
        RestoreSortOptions();
        ClearFilteredPlaylists();
        if (browseCommand)
            browseCommand.SetActive(false);
        if (addCommand)
            addCommand.SetActive(false);
    }

    private static void PlayersChanged(MusicLibrary __instance)
    {
        if (library && library.Pointer == __instance.Pointer)
        {
            if (!QuickplayCatalog.IsLocalQuickplay(library))
            {
                RestoreSortOptions();
                EndBrowse(refresh: true);
                ClearFilteredPlaylists();
            }
            SetCommandVisibility();
        }
    }

    private static void SongSelected(MusicLibrary __instance, SongEntry __0)
    {
        if (library && library.Pointer == __instance.Pointer)
            { selectedSong = __0; LabelGame(__0?.Id); }
    }

    private static void SetCommandVisibility()
    {
        var visible = QuickplayCatalog.IsLocalQuickplay(library);
        if (visible && (!browseCommand || !addCommand))
        {
            try
            {
                if (!addCommand)
                    addCommand = CreateCommand("Add to Playlist", "Add to playlist", ShowAddToPlaylist);
                if (!browseCommand)
                    browseCommand = CreateCommand("Local Playlists and Setlists", "Playlists", ShowLibrary);
                SetCommandIcons();
            }
            catch (Exception error) { Log.LogWarning($"Could not add the native playlist action: {error.Message}"); }
        }
        if ((browseCommand && browseCommand.activeSelf != visible) || (addCommand && addCommand.activeSelf != visible))
        {
            if (browseCommand)
                browseCommand.SetActive(visible);
            if (addCommand)
                addCommand.SetActive(visible);
            var parent = (browseCommand ? browseCommand : addCommand).transform.parent;
            parent.GetComponent<HierarchicalNavGroup>()?.SetHierarchyDirty();
            if (parent.gameObject.activeInHierarchy)
                parent.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
        }
    }

    private static void SetCommandIcons()
    {
        // Resolve the game's own artwork once when creating the More Info controls.
        // Leave the template icon in place if a game update renames a sprite.
        var add = addCommand.transform.Find("Icon")?.GetComponent<Image>();
        var browse = browseCommand.transform.Find("Icon")?.GetComponent<Image>();
        if (!add || !browse)
            return;
        foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
        {
            switch (sprite.name)
            {
                case "PlusIcon" when add: add.sprite = sprite; add = null; break;
                case "music icon" when browse: browse.sprite = sprite; browse = null; break;
            }
            if (!add && !browse)
                break;
        }
    }

    private static GameObject CreateCommand(string name, string text, Action action)
    {
        var info = library._moreInfoPanel;
        var parent = info ? info.TabSelectionNavGroup?.transform : null;
        var template = parent ? parent.Find("Intensities") : null;
        if (!template || !template.GetComponent<ButtonNavigatable>())
            throw new InvalidOperationException("The Quickplay More Info action template is unavailable.");
        var staging = new GameObject("Setlist action staging");
        staging.SetActive(false);
        try
        {
            var clone = UnityObject.Instantiate(template.gameObject, staging.transform, false);
            clone.SetActive(false);
            clone.name = name;
            var control = clone.GetComponent<ButtonNavigatable>();
            control._onSubmit = new Button.ButtonClickedEvent();
            control._onPlayerSubmit = new UnityEvent<Player>();
            control._onHoldSubmit = new UnityEvent<Player>();
            control._onSelected = new UnityEvent();
            control.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Run(action))));
            var label = clone.transform.Find("Text");
            var localize = label.GetComponent<LocalizeText>();
            if (localize)
                localize.enabled = false;
            label.GetComponent<TMP_Text>().text = text;
            clone.transform.SetParent(parent, false);
            return clone;
        }
        finally { UnityObject.Destroy(staging); }
    }

    private static void ShowLibrary() => ShowPlaylists(null);

    private static void ShowAddToPlaylist()
    {
        var song = CurrentSong() ?? throw new InvalidOperationException("Select a song in Quickplay first.");
        ShowPlaylists(song);
    }

    // Browsing a playlist never changes it. Only the separate Add command carries a song.
    private static void ShowPlaylists(SongEntry song)
    {
        if (!IsLocalQuickplayPage())
            return;
        var playlists = ReadSaved();
        var adding = song is not null;
        var description = "Choose a list to play or edit.";
        if (adding)
        {
            var artist = SongArtist(song);
            description = SongTitle(song);
            if (artist.Length > 0)
                description += $"    <color=#8ED4FF>{artist}</color>";
        }
        ShowDialog(adding ? "Add to playlist" : "Playlists", description, dialog =>
        {
            AddPlaylist(dialog, "Current setlist", Queue.Count, () =>
            {
                if (adding)
                    Queue.Add(song.Id);
                ShowQueue();
            });
            if (!adding)
            {
                AddButton(dialog, "Browse song folders", () => PickFolder(Array.Empty<string>(), true));
                AddButton(dialog, "Imported playlists", () => Imports(""));
            }
            if (playlists.Length > 0)
            {
                AddSavedHeading(dialog);
                foreach (var playlist in playlists)
                    AddPlaylist(dialog, playlist.Name, playlist.Songs.Length, () =>
                    {
                        if (adding)
                            Replace(playlist, playlist with { Songs = playlist.Songs.Append(song.Id).ToArray() });
                        ShowSaved(playlist.Name, adding ? playlist.Songs.Length : -1);
                    });
            }

            AddAction(dialog, "New playlist", () => NamePlaylist("New playlist", "", name =>
            {
                var songs = adding ? new[] { song.Id } : Array.Empty<string>();
                WriteSaved(playlists.Append(new SavedPlaylist(name, songs)).ToArray());
                ShowSaved(name);
            }));
            if (!adding && (playlists.Length > 0 || GlobalVariables.Playlists.Count > 0))
                AddAction(dialog, "Browse playlists in Quickplay", BrowsePlaylists);
        });
    }

    private static void ShowQueue(int focus = -1)
        => ShowSongList("Current setlist", Queue.ToArray(), songs =>
        {
            Queue.Clear();
            Queue.AddRange(songs);
        }, ShowQueue, focus, dialog =>
        {
            if (Queue.Count > 0)
                AddAction(dialog, "Save as playlist", () => NamePlaylist("Save setlist", "", name =>
                {
                    WriteSaved(ReadSaved().Append(new SavedPlaylist(name, Queue.ToArray())).ToArray());
                    ShowSaved(name);
                }));
        });

    private static void ShowSaved(string name, int focus = -1)
    {
        var current = ReadSaved().FirstOrDefault(playlist => playlist.Name == name);
        if (current is null)
        {
            ShowLibrary();
            return;
        }
        ShowSongList(current.Name, current.Songs, songs => Replace(current, current with { Songs = songs }),
            index => ShowSaved(current.Name, index), focus, dialog =>
                AddAction(dialog, "Playlist options", () => ShowOptions(current)));
    }

    private static void ShowOptions(SavedPlaylist current)
    {
        ShowDialog("Playlist options", current.Name, dialog =>
        {
            dialog._descriptionText.richText = false;
            AddButton(dialog, "Rename playlist", () => NamePlaylist("Rename playlist", current.Name, title =>
            {
                Replace(current, current with { Name = title });
                ShowSaved(title);
            }));
            AddButton(dialog, "Delete playlist", () => ConfirmDelete(current));
        }, onBack: () => ShowSaved(current.Name));
    }

    private static void ShowSongList(string name, string[] songs, Action<string[]> edit, Action<int> refresh,
        int focus, Action<ListDialog> controls)
        => ShowPlaylistActions(name, songs, (dialog, entries) =>
        {
            for (var index = 0; index < songs.Length; index++)
            {
                var selectedIndex = index;
                var song = entries[index];
                var title = song is null ? "Unavailable song" : SongTitle(song);
                var detail = song is null ? CustomSongText.Clean(songs[index]) : SongArtist(song);
                AddTrack(dialog, index + 1, title, detail, () =>
                    ShowEntryActions(title, detail, songs, selectedIndex, edit, refresh));
            }
            controls(dialog);
        }, focus: focus);

    private static string SongArtist(SongEntry song) => song.Song.Artist is { Length: > 0 } artists
        ? CustomSongText.Clean(artists[0]?.Original) : "";

    private static string SongCount(int count) => count == 1 ? "1 song" : $"{count} songs";

    // Keep each row a single native navigation target. Its labels never intercept a click.
    private static TMP_Text AddRow(ListDialog dialog, string text, Action select, out Transform item)
    {
        AddButton(dialog, text, select);
        var list = dialog._listContainer;
        item = list.GetChild(list.childCount - 1);
        return StyleListRow(item);
    }

    private static TMP_Text StyleListRow(Transform item)
    {
        var title = item.GetComponentInChildren<TMP_Text>();
        title.richText = false;
        title.enableAutoSizing = false;
        title.enableWordWrapping = false;
        title.overflowMode = TextOverflowModes.Ellipsis;
        title.alignment = TextAlignmentOptions.MidlineLeft;
        title.fontSize = 22;
        var rect = title.rectTransform;
        rect.offsetMin = new Vector2(0, -24);
        rect.offsetMax = new Vector2(-30, 24);
        return title;
    }

    private static void AddTrack(ListDialog dialog, int number, string title, string artist, Action select)
    {
        var label = AddRow(dialog, title, select, out var item);
        var row = label.transform.parent;
        var layout = item.GetComponent<FlexLayout>();
        if (layout)
            layout.Height = new YGValue(57, Unit.Point);
        const float inset = 62;
        var split = artist.Length > 0 && layout;
        label.margin = new Vector4(inset, split ? -11 : 0, 0, split ? 11 : 0);
        var index = AddLabel(label, row, "Track number", number.ToString("00"), 21, TextAlignmentOptions.Center);
        index.anchorMax = index.anchorMin;
        index.offsetMin = new Vector2(4, -22);
        index.offsetMax = new Vector2(inset - 3, 22);
        var counter = index.GetComponent<TMP_Text>();
        counter.fontSizeMin = 11;
        counter.fontSizeMax = 21;
        counter.enableAutoSizing = true;
        if (split)
        {
            var line = AddLabel(label, row, "Artist", artist, 18, TextAlignmentOptions.MidlineLeft);
            line.offsetMin = new Vector2(inset, -32);
            line.offsetMax = new Vector2(-28, 8);
        }
    }

    private static void AddPlaylist(ListDialog dialog, string name, int count, Action select, bool folderRow = false)
    {
        var label = AddRow(dialog, name, select, out var item);
        if (folderRow) FitFolderRow(item, label, true);
        label.margin = new Vector4(14, 0, 124, 0);
        var right = AddLabel(label, label.transform.parent, "Song count", SongCount(count), 19, TextAlignmentOptions.MidlineRight);
        right.anchorMin = right.anchorMax;
        right.offsetMin = new Vector2(-151, -21);
        right.offsetMax = new Vector2(-25, 21);
    }

    private static void AddSavedHeading(ListDialog dialog)
    {
        var parent = dialog._listContainer;
        var section = new GameObject("Saved playlists", Il2CppType.Of<RectTransform>(), Il2CppType.Of<FlexLayout>());
        section.transform.SetParent(parent, false);
        var layout = section.GetComponent<FlexLayout>();
        layout.Configuration = parent.GetComponent<FlexLayout>()?.Configuration;
        layout.Height = new YGValue(36, Unit.Point);
        var text = AddLabel(dialog._descriptionText, section.transform, "Heading", "SAVED PLAYLISTS", 17,
            TextAlignmentOptions.MidlineLeft);
        text.offsetMin = new Vector2(14, -23);
        text.offsetMax = new Vector2(-14, 17);
    }

    private static RectTransform AddLabel(TMP_Text template, Transform parent, string name, string value,
        float size, TextAlignmentOptions alignment)
    {
        var label = new GameObject(name, Il2CppType.Of<RectTransform>(), Il2CppType.Of<TextMeshProUGUI>())
            .GetComponent<TextMeshProUGUI>();
        var rect = label.rectTransform;
        rect.SetParent(parent, false);
        rect.anchorMin = new Vector2(0, 0.5f);
        rect.anchorMax = new Vector2(1, 0.5f);
        label.font = template.font;
        label.fontSharedMaterial = template.fontSharedMaterial;
        label.color = new Color32(142, 212, 255, 255);
        label.fontSize = size;
        label.raycastTarget = false;
        label.richText = false;
        label.enableWordWrapping = false;
        label.alignment = alignment;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.text = value;
        return rect;
    }

    private static void ShowEntryActions(string title, string detail, string[] songs, int index,
        Action<string[]> edit, Action<int> refresh)
    {
        void Move(int destination)
        {
            var next = (string[])songs.Clone();
            (next[index], next[destination]) = (next[destination], next[index]);
            edit(next);
            refresh(destination);
        }

        ShowDialog(title, detail, dialog =>
        {
            if (index > 0)
                AddButton(dialog, "Move up", () => Move(index - 1));
            if (index + 1 < songs.Length)
                AddButton(dialog, "Move down", () => Move(index + 1));
            AddButton(dialog, "Remove song", () =>
            {
                edit(songs.Where((_, position) => position != index).ToArray());
                refresh(Math.Min(index, songs.Length - 2));
            });
        }, onBack: () => refresh(index));
    }

    private static SongEntry CurrentSong()
    {
        var info = library?._moreInfoPanel;
        var entry = info && info.isActiveAndEnabled ? info._songEntry : library?._selectedEntry ?? selectedSong;
        return entry?.Id is { } id ? Resolve(id) : null;
    }

    private static SongEntry Resolve(string id)
    {
        if (QuickplayCatalog.IsKnownCustom(id) || id.StartsWith("custom_", StringComparison.Ordinal))
            return CustomSongs.IsCustomSong(id) ? CustomSongs.LocalQuickplayCatalog?[id] : null;
        return GlobalVariables.Songs?.Cache?[id];
    }

    private static string SongTitle(SongEntry song) => CustomSongText.Clean(song.Song.Name.Original, song.Id);

    // Only the player can remove a missing song. A disconnected drive should
    // not change the saved list, its order or repeated entries.
    private static void ShowPlaylistActions(string name, string[] songs,
        Action<ListDialog, SongEntry[]> controls, bool fromBrowser = false, int focus = -1)
    {
        var entries = songs.Select(Resolve).ToArray();
        var available = entries.Count(entry => entry is not null);
        var description = entries.Length == 0 ? "Choose Add to playlist in More Info to add a song."
            : available == 0 ? "No songs available. Restore the files and scan again."
            : available < entries.Length ? "Unavailable songs will stay in the list."
            : PlaylistSummary(entries);

        void Play()
        {
            var playlist = new Playlist(name);
            foreach (var song in entries)
                if (song is not null)
                    playlist.Add(song);
            StartNativePlaylist(playlist);
        }

        ShowDialog(name, description, dialog =>
        {
            if (available > 0)
            {
                var label = available < entries.Length ? $"Play available songs ({available} of {entries.Length})"
                    : fromBrowser ? "Play playlist" : "Play";
                // The Quickplay browser has its own track rows. Its popup contains only commands.
                if (fromBrowser)
                    AddButton(dialog, label, Play);
                else
                    AddAction(dialog, label, Play);
            }
            controls(dialog, entries);
        }, footerFirst: !fromBrowser, focus: focus);
    }

    private static string PlaylistSummary(SongEntry[] entries)
    {
        var count = SongCount(entries.Length);
        double seconds = 0;
        foreach (var entry in entries)
        {
            var length = entry.Song.SongLengthSeconds;
            if (!double.IsFinite(length) || length <= 0)
                return count;
            seconds += length;
        }
        var total = (long)Math.Round(seconds);
        var time = total >= 3600 ? $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}"
            : $"{total / 60}:{total % 60:00}";
        return $"{count}    ·    {time}";
    }

    internal static void StartNativePlaylist(Playlist playlist)
    {
        if (!IsLocalQuickplayPage() || playlist is null || playlist.Count == 0)
            return;
        CloseMoreInfo();
        CustomSongs.OpenLocalSongSelection(library, new SongSelection(playlist, 0));
    }

    private static void CloseMoreInfo()
    {
        var info = library._moreInfoPanel;
        if (info && info.isActiveAndEnabled)
            info.ToggleMoreInfoPanel();
    }

    private static ListDialog picker;

    internal static bool CancelSearchPicker(MusicLibrary page)
    {
        if (!picker || !picker.isActiveAndEnabled || !page || !page._dialogManager.IsDialogOpen ||
            page._dialogManager._dialogsOpen.Count != 1 || page._dialogManager._dialogsOpen[0].Pointer != picker.Pointer) return false;
        picker.OnRed();
        return true;
    }

    internal static void ShowSearchFields(MusicLibrary page, SearchField current, Action<SearchField> select, Action cancel)
    {
        if (!QuickplayCatalog.IsPlayableLibrary(page) || !page._page.IsCurrentPage) return;
        var filters = QuickplayCatalog.ActiveFilters(page, fullFolderPath: true);
        void Details()
        {
            void Return() => ShowSearchFields(page, current, select, cancel);
            ShowDialog("Active filters", "", panel =>
            {
                picker = panel;
                // The native highlight is amber. Change the action on selection, including
                // when focus moves to Back, without adding any extra navigation targets.
                TMP_Text highlighted = null;
                void Highlight(TMP_Text next)
                {
                    if (highlighted) highlighted.color = Color.white;
                    highlighted = next;
                    if (next) next.color = new Color32(10, 15, 24, 255);
                }
                void Track(Transform row, TMP_Text action)
                {
                    var button = row.GetComponentInChildren<ButtonComponent>(true)?.Navigatable?.TryCast<ButtonNavigatable>();
                    if (button)
                        button.AddOnSelectedListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Highlight(action))));
                }
                Track(panel._actionContainer, null);
                foreach (var filter in filters)
                {
                    var label = AddRow(panel, filter.Label, () => QuickplaySearch.RemoveFilter(page, filter), out var item);
                    FitFolderRow(item, label, true);
                    label.margin = new Vector4(14, 0, 124, 0);
                    var remove = AddLabel(label, label.transform.parent, "Remove filter", "Remove", 19,
                        TextAlignmentOptions.MidlineRight);
                    remove.anchorMin = remove.anchorMax;
                    remove.offsetMin = new Vector2(-140, -21);
                    remove.offsetMax = new Vector2(-25, 21);
                    var action = remove.GetComponent<TMP_Text>();
                    action.fontStyle |= FontStyles.Bold;
                    action.color = Color.white;
                    Track(item, action);
                    if (!highlighted) Highlight(action);
                }
            }, focus: 0, onBack: Return, searchPage: page);
        }
        ShowDialog("Search by", "", dialog =>
        {
            picker = dialog;
            foreach (var field in Enum.GetValues<SearchField>())
            {
                AddButton(dialog, QuickplaySearch.FieldName(field), () => select(field));
                CompactRow(dialog);
            }
            if (filters.Count > 0) AddAction(dialog, "View active filters", Details);
        }, focus: (int)current, onBack: cancel, searchPage: page);
    }

    private static void CompactRow(ListDialog dialog)
    {
        var row = dialog._listContainer.GetChild(dialog._listContainer.childCount - 1);
        if (row.GetComponent<FlexLayout>() is { } layout)
            layout.MinHeight = layout.MaxHeight = layout.Height = new YGValue(40, Unit.Point);
    }

    private static void ShowDialog(string title, string description, Action<ListDialog> build,
        bool footerFirst = false, int focus = -1, Action onBack = null, MusicLibrary searchPage = null,
        string[] folderPath = null)
    {
        if (!searchPage && !IsLocalQuickplayPage())
            return;
        var manager = (searchPage ?? library)._dialogManager;
        if (!manager || manager.IsDialogOpen)
            return;
        var options = new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Object>();
        var actionInitializers = new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Action<ListDialog>>();
        var dialog = manager.SpawnListDialog<Il2CppSystem.Object>(title, description,
            options.Cast<Il2CppSystem.Collections.Generic.IEnumerable<Il2CppSystem.Object>>(), null,
            actionInitializers.Cast<Il2CppSystem.Collections.Generic.IEnumerable<Il2CppSystem.Action<ListDialog>>>(),
            "Back", DismissAction<Dialog>(onBack));
        try
        {
            var footer = dialog._actionContainer;
            var back = footer.childCount > 0 ? footer.GetChild(0) : null;
            build(dialog);
            if (back)
                back.SetAsLastSibling();
            FitPlaylistPanel(dialog, searchPage != null, folderPath is { Length: > 0 });
            if (folderPath is { Length: > 0 }) FitFolderPath(dialog._descriptionText, folderPath);

            // Stage Tour chains the scrolling list to the fixed actions. Start on Play
            // even on a long list, but keep the song selected after an edit.
            var list = dialog._mainNavGroup?.TryCast<HierarchicalNavGroup>();
            var actions = footer.GetComponent<HierarchicalNavGroup>();
            list?.SetHierarchyDirty();
            actions?.SetHierarchyDirty();
            if (focus >= 0 && list)
            {
                list.UpdateHierarchy();
                if (focus < list.ElementCount)
                {
                    list.SelectElement(focus, true, SelectionOrigin.Programmatically);
                    return;
                }
            }
            if (footerFirst && actions)
                dialog._mainNavGroup = actions;
        }
        catch
        {
            dialog.Dismiss();
            throw;
        }
    }

    private static void FitPlaylistPanel(ListDialog dialog, bool search, bool hasPath)
    {
        // Use the unused sides of this dialog and reserve one line for the summary.
        // All distances are in the game's reference canvas, independent of screen size.
        var panel = dialog._actionContainer.parent.GetComponent<RectTransform>();
        var heading = dialog._headerText.transform.parent.GetComponent<RectTransform>();
        if (!panel || !heading)
            return;
        if (search)
            panel.parent.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 862);
        panel.offsetMax += new Vector2(40, search ? 90 : hasPath ? 39 : 55);
        panel.offsetMin -= new Vector2(40, 0);
        heading.offsetMin -= new Vector2(40, 0);
        heading.offsetMax += new Vector2(40, 0);
        var header = dialog._headerText;
        header.richText = false;
        header.enableWordWrapping = false;
        header.overflowMode = TextOverflowModes.Ellipsis;
        header.fontSizeMax = header.fontSize;
        header.fontSizeMin = 20;
        header.enableAutoSizing = true;
        var description = dialog._descriptionText;
        if(search) description.gameObject.SetActive(false);
        description.rectTransform.anchoredPosition += new Vector2(0, 27);
        description.enableWordWrapping = false;
        description.overflowMode = TextOverflowModes.Ellipsis;
        description.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, 564);
        panel.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
    }

    // Stage Tour invokes the cancel callback without closing these dialogs first.
    private static Il2CppSystem.Action<T> DismissAction<T>(Action onBack = null) where T : Dialog
        => DelegateSupport.ConvertDelegate<Il2CppSystem.Action<T>>((Action<T>)(dialog =>
        {
            dialog.Dismiss();
            if (onBack is not null)
                Run(onBack);
        }));

    private static void AddAction(ListDialog dialog, string title, Action action)
        => dialog.SpawnActionButton(title, Callback(dialog, action));

    private static void AddButton(ListDialog dialog, string title, Action action)
        => dialog.SpawnListButton(title, Callback(dialog, action));

    private static UnityAction Callback(Dialog dialog, Action action)
        => DelegateSupport.ConvertDelegate<UnityAction>((Action)(() =>
        {
            dialog.Dismiss();
            Run(action);
        }));

    private static void NamePlaylist(string title, string existing, Action<string> save)
    {
        if (!IsLocalQuickplayPage())
            return;
        var manager = library._dialogManager;
        var confirm = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<TextEntryDialog>>((Action<TextEntryDialog>)(dialog =>
        {
            var name = CustomSongText.Clean(dialog.InputField.text).Trim();
            dialog.Dismiss();
            Run(() =>
            {
                if (name.Length == 0)
                    throw new InvalidOperationException("Enter a name for the playlist.");
                if (ReadSaved().Any(playlist => !string.Equals(playlist.Name, existing, StringComparison.Ordinal)
                        && string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("A playlist with that name already exists.");
                save(name);
            });
        }));
        var input = manager.SpawnTextEntryDialog(title, "", "Playlist name", "Save", confirm, "Cancel", DismissAction<TextEntryDialog>());
        input.InputField.characterLimit = 80;
        input.InputField.text = existing;
    }

    private static void ConfirmDelete(SavedPlaylist playlist)
    {
        var delete = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<Dialog>>((Action<Dialog>)(dialog =>
        {
            dialog.Dismiss();
            Run(() =>
            {
                WriteSaved(ReadSaved().Where(item => item.Name != playlist.Name).ToArray());
                ShowLibrary();
            });
        }));
        library._dialogManager.SpawnTwoButtonDialog("Delete playlist", $"Delete {playlist.Name}?", "Delete", delete, "Cancel", DismissAction<Dialog>());
    }

    private static void Run(Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            Log.LogWarning($"Could not complete the Quickplay playlist action: {error.Message}");
            var manager = library?._dialogManager;
            if (manager && !manager.IsDialogOpen)
                manager.SpawnSimpleDialog("Playlists", error is InvalidOperationException ? error.Message
                    : "The playlist could not be loaded or saved.");
        }
    }

    private static string SavedPath => Path.Combine(CustomSongs.DataRoot, "Local Playlists.json");

    internal static HashSet<string> SongsInMatchingPlaylists(string query)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var stock = GlobalVariables.Playlists;
        for (var i = 0; stock != null && i < stock.Count; i++)
        {
            var playlist = stock[i];
            if (!SearchMetadata.Contains(playlist.Name, query)) continue;
            for (var j = 0; j < playlist.Count; j++)
                if (playlist[j]?.Id is { } id) ids.Add(id);
        }
        foreach (var playlist in ReadSaved())
            if (SearchMetadata.Contains(playlist.Name, query)) ids.UnionWith(playlist.Songs);
        foreach (var playlist in ImportedLists())
            if (SearchMetadata.Contains(playlist.Name, query)) ids.UnionWith(playlist.Songs);
        return ids;
    }

    private static SavedPlaylist[] ReadSaved()
    {
        if (saved is not null)
            return saved;
        try
        {
            using var file = File.OpenRead(SavedPath);
            var content = JsonSerializer.Deserialize<PlaylistFile>(file, Json);
            if (content?.Version != 1 || content.Playlists is null || content.Playlists.Any(playlist => playlist is null
                    || string.IsNullOrWhiteSpace(playlist.Name) || playlist.Songs is null
                    || playlist.Songs.Any(string.IsNullOrWhiteSpace))
                || content.Playlists.Select(playlist => playlist.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != content.Playlists.Length)
                throw new InvalidDataException("The local playlist file has an unsupported format.");
            return saved = content.Playlists;
        }
        catch (FileNotFoundException) { return saved = Array.Empty<SavedPlaylist>(); }
        catch (DirectoryNotFoundException) { return saved = Array.Empty<SavedPlaylist>(); }
    }

    private static void Replace(SavedPlaylist old, SavedPlaylist next)
        => WriteSaved(ReadSaved().Select(playlist => playlist.Name == old.Name ? next : playlist).ToArray());

    private static void WriteSaved(SavedPlaylist[] next)
    {
        var path = SavedPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new PlaylistFile(1, next), Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            saved = next;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (browsing && imported == null)
        {
            BuildProjection();
            library.RefreshSongList();
        }
    }

    private static void BuildProjection()
    {
        var existing = displayed
            .ToDictionary(pair => pair.Value.Name, pair => new Playlist(pair.Key).Expanded, StringComparer.Ordinal);
        var container = new PlaylistContainer();
        var stock = GlobalVariables.Playlists;
        stockContainer = stock.Pointer;
        for (var index = 0; index < stock.Count; index++)
            container._playlists.Add(stock[index]);
        var mapping = new Dictionary<IntPtr, SavedPlaylist>();
        foreach (var savedPlaylist in ReadSaved())
        {
            var playlist = new Playlist(savedPlaylist.Name) { Expanded = existing.TryGetValue(savedPlaylist.Name, out var open) && open };
            foreach (var id in savedPlaylist.Songs)
                if (Resolve(id) is { } song)
                    playlist.Add(song);
            container._playlists.Add(playlist);
            mapping.Add(playlist.Pointer, savedPlaylist);
        }
        projected = container;
        displayed = mapping;
    }

    private static void BrowsePlaylists() => Browse(null);
    private static void Browse(SavedPlaylist import)
    {
        if (!IsLocalQuickplayPage())
            return;
        CloseMoreInfo();
        imported = import;
        if (import is null) BuildProjection();
        else
        {
            projected = new PlaylistContainer();
            stockContainer = GlobalVariables.Playlists.Pointer;
            var list = new Playlist(import.Name) { Expanded = true };
            var resolved = new List<string>(import.Songs.Length);
            foreach (var id in import.Songs)
            {
                if (Resolve(id) is not { } entry) continue;
                resolved.Add(id);
                list.Add(entry);
            }
            imported = import with { Songs = resolved.ToArray() };
            projected._playlists.Add(list);
            displayed.Clear();
        }
        if (!browsing)
        {
            priorSort = SongList.Sort;
            priorSearch = library._songList?._searching?.Argument;
            var label = library._sortingAndFilteringMenu?._sortTypeText;
            if (label)
            {
                priorSortKey = label._localizationKey;
                priorSortText = label.GetComponent<TMP_Text>()?.text;
                label.SetTextDirectly("Playlists");
            }
        }
        browsing = true;
        SongList.Sort = SongAttribute.Playlist;
        QuickplaySearch.PlaylistVisibility();
        if (!string.IsNullOrEmpty(library._songList?._searching?.Argument))
            library.Search(string.Empty);
        library.RefreshSongList();
        if(import != null) SelectTrack();
    }

    private static void EndBrowse(bool refresh)
    {
        if (!browsing)
            return;
        if (SongList.Sort == SongAttribute.Playlist)
            SongList.Sort = priorSort;
        var label = library?._sortingAndFilteringMenu?._sortTypeText;
        if (label)
        {
            if (!string.IsNullOrEmpty(priorSortKey))
                label.SetLocalizationKey(priorSortKey);
            else if (priorSortText is not null)
                label.SetTextDirectly(priorSortText);
        }
        browsing = false;
        imported = null;
        projected = null;
        stockContainer = IntPtr.Zero;
        displayed.Clear();
        if (refresh && library)
        {
            if (!string.IsNullOrEmpty(priorSearch))
                library.Search(priorSearch);
            library.RefreshSongList();
            QuickplaySearch.PlaylistVisibility();
        }
        priorSearch = null;
        priorSortKey = null;
        priorSortText = null;
    }

    private static bool Back(MusicLibrary __instance)
    {
        if (!IsBrowsing || !library || library.Pointer != __instance.Pointer || __instance._dialogManager?.IsDialogOpen == true)
            return true;
        EndBrowse(refresh: true);
        return false;
    }

    private static void SortChanged(SortingAndFilteringMenu __instance, int __0)
    {
        // Opening Find sets the carousel to the current value. Only an
        // actual change away from Playlist should leave the open list.
        var options = SortingAndFilteringMenu._sortOptions;
        if (browsing && library && __instance._musicLibrary?.Pointer == library.Pointer
            && (uint)__0 < (uint)options.Count && options[__0] != SongAttribute.Playlist)
            EndBrowse(refresh: false);
    }

    private static bool SubmitPlaylist(PlaylistListItem __instance, ref bool __result)
    {
        if (__instance._playlist is { } group && filteredGroups.ContainsKey(group.Pointer))
        {
            if (ShowingFilteredPlaylists && IsLocalQuickplayPage())
            {
                group.Expanded = !group.Expanded;
                library.RefreshSongList();
            }
            __result = true;
            return false;
        }
        if (!IsBrowsing || !IsLocalQuickplayPage() || __instance._playlist is not { } playlist
            || !displayed.TryGetValue(playlist.Pointer, out var entry))
            return true;
        Run(() => ShowPlaylistActions(entry.Name, entry.Songs, (dialog, _) =>
        {
            if (playlist.Count > 0)
                AddButton(dialog, playlist.Expanded ? "Collapse songs" : "Expand songs", () =>
                {
                    playlist.Expanded = !playlist.Expanded;
                    library.RefreshSongList();
                });
            AddButton(dialog, "Manage playlist", () => ShowSaved(entry.Name));
        }, fromBrowser: true));
        __result = true;
        return false;
    }

    private static IntPtr DisplayContainer(IntPtr stock)
        => IsBrowsing && projected is not null && stockContainer == stock ? projected.Pointer
            : stock == filteredStock && ShowingFilteredPlaylists ? filteredPlaylists.Pointer : stock;

    internal static Func<int, bool> PlaylistShuffleFilter(SongList list, int count, int currentRow)
    {
        if (SongList.Sort != SongAttribute.Playlist || !string.IsNullOrEmpty(list._searching?.Argument))
            return null;
        if (GlobalVariables.Playlists is not { } stock) return static _ => false;

        var pointer = DisplayContainer(stock.Pointer);
        var playlists = pointer == stock.Pointer ? stock : new PlaylistContainer(pointer);
        var expanded = new List<(int Start, int End, Playlist Playlist)>();
        var index = 1; // Row zero is the library header.
        for (var group = 0; group < playlists.Count; group++)
        {
            var playlist = playlists[group];
            index++; // The playlist header precedes its reserved song rows.
            var end = index + playlist.Count;
            if (end > count) return static _ => false;
            if (playlist.Expanded && end > index) expanded.Add((index, end, playlist));
            index = end;
        }
        if (index != count) return static _ => false;

        string SongIdAt(int row)
        {
            var low = 0;
            var high = expanded.Count - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                var group = expanded[middle];
                if (row < group.Start) high = middle - 1;
                else if (row >= group.End) low = middle + 1;
                else return group.Playlist[row - group.Start]?.Id;
            }
            return null;
        }

        var currentSong = SongIdAt(currentRow);
        return row => SongIdAt(row) is { } id && !string.Equals(currentSong, id, StringComparison.Ordinal);
    }

    private static byte PlaylistItemIsSong(IntPtr container, int index, IntPtr method)
        => originalIsSong(DisplayContainer(container), index, method);
    private static void GetPlaylistItem(IntPtr container, int index, IntPtr playlist, IntPtr song, IntPtr method)
        => originalGetItem(DisplayContainer(container), index, playlist, song, method);
}
