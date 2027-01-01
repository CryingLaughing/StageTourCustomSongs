using System;
using System.Collections.Generic;
using RebirthClient.Common;
using RebirthClient.Common.Playlists;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using SourceFilter = StageTourCustomSongs.QuickplayCatalog.SourceFilter;

namespace StageTourCustomSongs;

internal static partial class NativeCustomSetlists
{
    private static Il2CppSystem.Collections.Generic.List<SongAttribute> stockOptions, localOptions;

    private static RebirthClient.Common.Menu.Settings.CarouselField localCarousel;
    private static Il2CppSystem.Collections.Generic.IReadOnlyList<string> stockLabels, localLabels;

    // Offline profiles may omit Playlist. Find otherwise tries to select
    // index -1 when opened from a playlist. Only extend the local menu.
    private static void PrepareSortOptions(MusicLibrary __0)
    {
        RestoreSortOptions();
        if (!ready || !QuickplayCatalog.IsLocalQuickplay(__0) ||
            (SongList.Sort != SongAttribute.Playlist && Selected == null &&
             QuickplayCatalog.CurrentSourceFilter != SourceFilter.Custom)) return;
        var options = SortingAndFilteringMenu._sortOptions;
        if (options == null || options.Count == 0 || options.Contains(SongAttribute.Playlist)) return;
        var copy = new Il2CppSystem.Collections.Generic.List<SongAttribute>();
        for (int i = 0; i < options.Count; i++) copy.Add(options[i]);
        copy.Add(SongAttribute.Playlist);
        var carousel = __0._sortingAndFilteringMenu._sortCarouselField;
        var labels = carousel.ValueKeys;
        if (labels == null || labels.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<string>>().Count != options.Count) return;
        var extended = new Il2CppSystem.Collections.Generic.List<string>();
        for (int i = 0; i < options.Count; i++) extended.Add(labels[i]);
        extended.Add(nameof(SongAttribute.Playlist));
        localCarousel = carousel;
        stockLabels = labels;
        carousel._valueKeys = localLabels = extended.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<string>>();
        stockOptions = options;
        SortingAndFilteringMenu._sortOptions = localOptions = copy;
    }

    private static void FindVisibility(MusicLibrary __instance, bool __0)
    {
        if (!__0 && __instance == library) RestoreSortOptions();
    }

    private static void RestoreSortOptions()
    {
        if (localOptions != null && SortingAndFilteringMenu._sortOptions?.Pointer == localOptions.Pointer)
            SortingAndFilteringMenu._sortOptions = stockOptions;
        if (localCarousel && localLabels != null && localCarousel._valueKeys?.Pointer == localLabels.Pointer)
            localCarousel._valueKeys = stockLabels;
        localCarousel = null;
        localLabels = stockLabels = null;
        localOptions = stockOptions = null;
    }

    // Never add temporary groups to GlobalVariables.Playlists or saved lists.
    private static PlaylistContainer filteredPlaylists;
    private static IntPtr filteredStock;
    private static readonly Dictionary<IntPtr, SavedPlaylist> filteredGroups = new();
    private static SavedPlaylist[] filteredImports;
    private static HashSet<IntPtr> filteredSelection, filteredNative, filteredPlayable;
    private static SourceFilter filteredSource;
    private static readonly List<string> filteredRows = new();

    private static bool FilteredSort => ready && !browsing && SongList.Sort == SongAttribute.Playlist
        && QuickplayCatalog.IsLocalQuickplay(library) && !QuickplaySearch.HasQuery(library)
        && (Selected != null || QuickplayCatalog.CurrentSourceFilter is SourceFilter.Custom or SourceFilter.None
            || GlobalVariables.Playlists?.Count == 0);

    internal static int VisibleCustomCount => pointers.Count;
    internal static int? FilteredSongCount => IsBrowsing ? imported?.Songs.Length : ShowingFilteredPlaylists
        ? Math.Max(0, filteredRows.Count - filteredGroups.Count - 1) : null;

    private static bool ShowingFilteredPlaylists => filteredPlaylists != null && FilteredSort;

    private static void ClearFilteredPlaylists()
    {
        filteredStock = IntPtr.Zero;
        filteredPlaylists = null;
        filteredImports = null;
        filteredSelection = filteredNative = filteredPlayable = null;
        filteredGroups.Clear();
        filteredRows.Clear();
    }

    private static void PrepareFilteredPlaylists(IntPtr stock)
    {
        var source = QuickplayCatalog.CurrentSourceFilter;
        var groups = ImportedLists();
        var playable = QuickplayCatalog.EligibleEntries(library);
        var enabled = source is SourceFilter.All or SourceFilter.Custom;
        HashSet<IntPtr> native = null;
        if (enabled && QuickplayCatalog.HasNativeFilters)
        {
            native = new HashSet<IntPtr>();
            foreach (var pointer in pointers.Values)
                if ((Selected == null || Selected.Contains(pointer)) && QuickplayCatalog.PassesNativeFilters(pointer))
                    native.Add(pointer);
        }
        if (stock == filteredStock && filteredImports == groups && filteredSelection == Selected && filteredSource == source
            && filteredPlayable == playable
            && (filteredNative == null ? native == null : native != null && native.SetEquals(filteredNative)))
            return;

        ClearFilteredPlaylists();
        var container = new PlaylistContainer();
        if (enabled)
        {
            var catalog = CustomSongs.LocalQuickplayCatalog;
            foreach (var group in groups)
            {
                Playlist list = null;
                List<string> ids = null;
                foreach (var id in group.Songs)
                {
                    if (!pointers.TryGetValue(id, out var pointer) || Selected?.Contains(pointer) == false
                        || playable?.Contains(pointer) == false
                        || native?.Contains(pointer) == false || catalog?[id] is not { } song || song.Pointer != pointer)
                        continue;
                    list ??= new Playlist(group.Name) { Expanded = false };
                    list.Add(song);
                    (ids ??= new List<string>()).Add(id);
                }
                if (list == null) continue;
                container._playlists.Add(list);
                filteredGroups.Add(list.Pointer, group with { Songs = ids.ToArray() });
            }
            if (container.Count == 1) container[0].Expanded = true;
        }
        filteredStock = stock;
        filteredImports = groups;
        filteredSource = source;
        filteredSelection = Selected;
        filteredPlayable = playable;
        filteredNative = native;
        filteredPlaylists = container;
        Log.LogInfo($"Filtered Playlist sort: {container.Count} groups");
    }

    private static int ResetPlaylistIndices(IntPtr container, IntPtr method)
    {
        try
        {
            if (container == GlobalVariables.Playlists?.Pointer)
            {
                if (FilteredSort) PrepareFilteredPlaylists(container);
                else if (filteredPlaylists != null) ClearFilteredPlaylists();
            }
            var display = DisplayContainer(container);
            var count = originalReset(display, method);
            if (display == filteredPlaylists?.Pointer)
            {
                // Index 0 is the library header. The native navigation model
                // reserves every track index even when a group is collapsed.
                filteredRows.Clear();
                filteredRows.Add(null);
                for (int i = 0; i < filteredPlaylists.Count; i++)
                {
                    var playlist = filteredPlaylists[i];
                    filteredRows.Add(null);
                    filteredRows.AddRange(filteredGroups[playlist.Pointer].Songs);
                }
            }
            return count;
        }
        catch (Exception error)
        {
            // Never fall back to unfiltered official songs after a failed projection.
            ClearFilteredPlaylists();
            Log.LogWarning($"Could not prepare filtered playlists: {error.Message}");
            return 0;
        }
    }

    internal static bool SelectFilteredSong(IntPtr list, int index)
    {
        if (!ShowingFilteredPlaylists || library._songList.Pointer != list || index <= 0) return false;
        // Never resolve a projected track against an unrelated stock row.
        if ((uint)index >= (uint)filteredRows.Count || library._songList.NavGroup.ElementCount != filteredRows.Count)
            return true;
        if (filteredRows[index] is not { } id) return false;
        if (Resolve(id) is { } song) library.SongEntrySelected(song, true);
        return true;
    }
}
