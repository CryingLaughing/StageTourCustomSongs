using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using Gilzoide.FlexUi;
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

internal static class NativeCustomSetlists
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Playlists");
    private static readonly List<INativeDetour> Hooks = new();
    private static readonly List<string> Queue = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static MusicLibrary library;
    private static GameObject command;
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
            Patch(harmony, typeof(PlaylistListItem), "OnSubmit", nameof(SubmitPlaylist), prefix: true);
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
        for (var index = Hooks.Count - 1; index >= 0; index--)
        {
            try { Hooks[index].Dispose(); }
            catch (Exception error) { Log.LogWarning($"Could not remove a playlist hook: {error.Message}"); }
        }
        Hooks.Clear();
        if (command)
            UnityObject.Destroy(command);
        command = null;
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
            command = null;
            selectedSong = null;
        }
        SetCommandVisibility();
    }

    private static void PageClosed(MusicLibrary __instance)
    {
        if (!library || library.Pointer != __instance.Pointer)
            return;
        EndBrowse(refresh: false);
        if (command)
            command.SetActive(false);
    }

    private static void PlayersChanged(MusicLibrary __instance)
    {
        if (library && library.Pointer == __instance.Pointer)
        {
            if (!QuickplayCatalog.IsLocalQuickplay(library))
                EndBrowse(refresh: true);
            SetCommandVisibility();
        }
    }

    private static void SongSelected(MusicLibrary __instance, SongEntry __0)
    {
        if (library && library.Pointer == __instance.Pointer && __0 is not null)
            selectedSong = __0;
    }

    private static void SetCommandVisibility()
    {
        var visible = QuickplayCatalog.IsLocalQuickplay(library);
        if (visible && !command)
        {
            try { CreateCommand(); }
            catch (Exception error) { Log.LogWarning($"Could not add the native playlist action: {error.Message}"); }
        }
        if (command && command.activeSelf != visible)
        {
            command.SetActive(visible);
            var parent = command.transform.parent;
            parent.GetComponent<HierarchicalNavGroup>()?.SetHierarchyDirty();
            if (parent.gameObject.activeInHierarchy)
                parent.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
        }
    }

    private static void CreateCommand()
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
            clone.name = "Local Playlists and Setlists";
            var control = clone.GetComponent<ButtonNavigatable>();
            control._onSubmit = new Button.ButtonClickedEvent();
            control._onPlayerSubmit = new UnityEvent<Player>();
            control._onHoldSubmit = new UnityEvent<Player>();
            control._onSelected = new UnityEvent();
            control.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Run(ShowLibrary))));
            var label = clone.transform.Find("Text");
            var localize = label.GetComponent<LocalizeText>();
            if (localize)
                localize.enabled = false;
            label.GetComponent<TMP_Text>().text = "Playlists";
            clone.transform.SetParent(parent, false);
            command = clone;
        }
        finally { UnityObject.Destroy(staging); }
    }

    private static void ShowLibrary()
    {
        if (!IsLocalQuickplayPage())
            return;
        var playlists = ReadSaved();
        ShowDialog("Playlists", "", dialog =>
        {
            AddButton(dialog, "Current setlist", ShowQueue);
            if (CurrentSongId() is not null)
                AddButton(dialog, "Add selected song to setlist", () => AppendSelected(Queue, ShowQueue));
            AddButton(dialog, "New playlist", () => NamePlaylist("New playlist", "", name =>
            {
                WriteSaved(playlists.Append(new SavedPlaylist(name, Array.Empty<string>())).ToArray());
                ShowSaved(name);
            }));
            if (playlists.Length > 0 || GlobalVariables.Playlists.Count > 0)
                AddButton(dialog, "Browse playlists in Quickplay", BrowsePlaylists);
            foreach (var playlist in playlists)
                AddButton(dialog, playlist.Name, () => ShowSaved(playlist.Name));
        });
    }

    private static void ShowQueue()
        => ShowSongList("Current setlist", Queue.ToArray(), songs =>
        {
            Queue.Clear();
            Queue.AddRange(songs);
        }, ShowQueue, dialog =>
        {
            if (Queue.Count > 0)
                AddButton(dialog, "Save as playlist", () => NamePlaylist("Save setlist", "", name =>
                {
                    WriteSaved(ReadSaved().Append(new SavedPlaylist(name, Queue.ToArray())).ToArray());
                    ShowSaved(name);
                }));
        });

    private static void ShowSaved(string name)
    {
        var current = ReadSaved().FirstOrDefault(playlist => playlist.Name == name);
        if (current is null)
        {
            ShowLibrary();
            return;
        }
        ShowSongList(current.Name, current.Songs, songs => Replace(current, current with { Songs = songs }),
            () => ShowSaved(current.Name), dialog =>
        {
            AddButton(dialog, "Rename playlist", () => NamePlaylist("Rename playlist", current.Name, title =>
            {
                Replace(current, current with { Name = title });
                ShowSaved(title);
            }));
            AddButton(dialog, "Delete playlist", () => ConfirmDelete(current));
        });
    }

    private static void ShowSongList(string name, string[] songs, Action<string[]> edit, Action refresh, Action<ListDialog> controls)
        => ShowDialog(name, songs.Length == 0 ? "Add a song from Quickplay to get started." : "", dialog =>
        {
            if (songs.Length > 0)
                AddButton(dialog, "Play", () => StartPlaylist(name, songs));
            var selected = CurrentSongId();
            if (selected is not null)
                AddButton(dialog, "Add selected song", () =>
                {
                    edit(songs.Append(selected).ToArray());
                    refresh();
                });
            controls(dialog);
            for (var index = 0; index < songs.Length; index++)
            {
                var selectedIndex = index;
                var song = Resolve(songs[index]);
                var title = song is null ? $"Unavailable song ({songs[index]})" : SongTitle(song);
                AddButton(dialog, title, () => ShowEntryActions(title, songs, selectedIndex, edit, refresh));
            }
            dialog.SpawnActionButton("Playlists", Callback(dialog, ShowLibrary));
        });

    private static void ShowEntryActions(string title, string[] songs, int index, Action<string[]> edit, Action refresh)
        => ShowDialog(title, "", dialog =>
        {
            if (index > 0)
                AddButton(dialog, "Move up", () => MoveSong(songs, index, index - 1, edit, refresh));
            if (index + 1 < songs.Length)
                AddButton(dialog, "Move down", () => MoveSong(songs, index, index + 1, edit, refresh));
            AddButton(dialog, "Remove song", () =>
            {
                edit(songs.Where((_, position) => position != index).ToArray());
                refresh();
            });
            dialog.SpawnActionButton("Back to songs", Callback(dialog, refresh));
        });

    private static void MoveSong(string[] songs, int first, int second, Action<string[]> edit, Action refresh)
    {
        var reordered = (string[])songs.Clone();
        (reordered[first], reordered[second]) = (reordered[second], reordered[first]);
        edit(reordered);
        refresh();
    }

    private static void AppendSelected(List<string> songs, Action refresh)
    {
        if (CurrentSongId() is { } id)
            songs.Add(id);
        refresh();
    }

    private static string CurrentSongId()
    {
        var info = library?._moreInfoPanel;
        var entry = info && info.isActiveAndEnabled ? info._songEntry : library?._selectedEntry ?? selectedSong;
        return entry?.Id is { } id && Resolve(id) is not null ? id : null;
    }

    private static SongEntry Resolve(string id)
    {
        if (QuickplayCatalog.IsKnownCustom(id) || id.StartsWith("custom_", StringComparison.Ordinal))
            return CustomSongs.IsCustomSong(id) ? CustomSongs.LocalQuickplayCatalog?[id] : null;
        return GlobalVariables.Songs?.Cache?[id];
    }

    private static string SongTitle(SongEntry song) => CustomSongText.Clean(song.Song.Name.Original, song.Id);

    private static void StartPlaylist(string name, IReadOnlyList<string> songs)
    {
        if (!IsLocalQuickplayPage())
            return;
        var playlist = new Playlist(name);
        foreach (var id in songs)
        {
            var entry = Resolve(id) ?? throw new InvalidOperationException($"A song in this playlist is unavailable ({id}). Restore it or remove it from the playlist.");
            playlist.Add(entry);
        }
        if (playlist.Count > 0)
            StartNativePlaylist(playlist);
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

    private static void ShowDialog(string title, string description, Action<ListDialog> build)
    {
        if (!IsLocalQuickplayPage())
            return;
        var manager = library._dialogManager;
        if (!manager || manager.IsDialogOpen)
            return;
        var options = new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Object>();
        var actionInitializers = new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Action<ListDialog>>();
        var dialog = manager.SpawnListDialog<Il2CppSystem.Object>(title, description,
            options.Cast<Il2CppSystem.Collections.Generic.IEnumerable<Il2CppSystem.Object>>(), null,
            actionInitializers.Cast<Il2CppSystem.Collections.Generic.IEnumerable<Il2CppSystem.Action<ListDialog>>>(),
            "Back", null);
        build(dialog);
        dialog._mainNavGroup?.TryCast<HierarchicalNavGroup>()?.SetHierarchyDirty();
    }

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
        var input = manager.SpawnTextEntryDialog(title, "", "Playlist name", "Save", confirm, "Cancel", null);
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
        library._dialogManager.SpawnTwoButtonDialog("Delete playlist", $"Delete {playlist.Name}?", "Delete", delete, "Cancel", null);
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
        if (browsing)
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

    private static void BrowsePlaylists()
    {
        if (!IsLocalQuickplayPage())
            return;
        CloseMoreInfo();
        BuildProjection();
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
        if (!string.IsNullOrEmpty(library._songList?._searching?.Argument))
            library.Search(string.Empty);
        library.RefreshSongList();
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
        projected = null;
        stockContainer = IntPtr.Zero;
        displayed.Clear();
        if (refresh && library)
        {
            if (!string.IsNullOrEmpty(priorSearch))
                library.Search(priorSearch);
            library.RefreshSongList();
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

    private static void SortChanged(SortingAndFilteringMenu __instance)
    {
        if (browsing && library && __instance._musicLibrary?.Pointer == library.Pointer)
            EndBrowse(refresh: false);
    }

    private static bool SubmitPlaylist(PlaylistListItem __instance, ref bool __result)
    {
        if (!IsBrowsing || !IsLocalQuickplayPage() || __instance._playlist is not { } playlist
            || !displayed.TryGetValue(playlist.Pointer, out var entry))
            return true;
        Run(() => ShowDialog(entry.Name, "", dialog =>
        {
            if (entry.Songs.Length > 0)
                AddButton(dialog, "Play playlist", () => StartPlaylist(entry.Name, entry.Songs));
            if (playlist.Count > 0)
                AddButton(dialog, playlist.Expanded ? "Collapse songs" : "Expand songs", () =>
                {
                    playlist.Expanded = !playlist.Expanded;
                    library.RefreshSongList();
                });
            AddButton(dialog, "Manage playlist", () => ShowSaved(entry.Name));
        }));
        __result = true;
        return false;
    }

    private static IntPtr DisplayContainer(IntPtr stock)
        => IsBrowsing && projected is not null && stockContainer == stock ? projected.Pointer : stock;

    private static int ResetPlaylistIndices(IntPtr container, IntPtr method) => originalReset(DisplayContainer(container), method);
    private static byte PlaylistItemIsSong(IntPtr container, int index, IntPtr method)
        => originalIsSong(DisplayContainer(container), index, method);
    private static void GetPlaylistItem(IntPtr container, int index, IntPtr playlist, IntPtr song, IntPtr method)
        => originalGetItem(DisplayContainer(container), index, playlist, song, method);
}
