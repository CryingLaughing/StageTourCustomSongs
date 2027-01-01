using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient;
using RebirthClient.Common;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Song;
using RebirthCommon.Utils;
using UnityEngine;

namespace StageTourCustomSongs;

internal static unsafe partial class QuickplayCatalog
{
    internal enum SourceFilter { All, Custom, Official, None }

    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Catalog");
    private static readonly SongFilterType[] FilterGroups = Enum.GetValues<SongFilterType>();
    private static readonly List<INativeDetour> Detours = new();
    private static readonly List<Delegate> Callbacks = new();
    private static readonly HashSet<IntPtr> CustomEntries = new();
    private static readonly HashSet<IntPtr> HiddenCopies = new();
    private static readonly HashSet<IntPtr> KaraokeEntries = new();
    private static readonly HashSet<IntPtr> InstrumentalEntries = new();
    private static readonly ConcurrentDictionary<string, byte> PublishedIds = new(StringComparer.Ordinal);
    private static SongContainer indexedCatalog;
    // Keep the managed wrappers with their owning catalog. Rewrapping every IL2CPP
    // entry on each keystroke dominates search cost on large libraries.
    private static SongEntry[] searchEntries;
    private static SearchMetadata[] searchMetadata;
    private static SongContainer failedCatalog;
    private static SongContainer emptyCatalog;
    private static SourceFilter sourceFilter;
    private static volatile bool ready;
    [ThreadStatic] private static CatalogScope scope;

    private readonly record struct CatalogScope(SongContainer Local, IntPtr Stock, SourceFilter Filter,
        HashSet<IntPtr> Eligible = null, HashSet<IntPtr> Selection = null, int? FilteredCount = null);

    // SearchNode is an unboxed native value. Keep its full layout so the game can rank matches.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct SearchMatch
    {
        [FieldOffset(0)] internal int Rank;
        [FieldOffset(4)] internal int NameIndex;
        [FieldOffset(8)] internal int ArtistIndex;
        [FieldOffset(16)] internal IntPtr Entry;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResetSections(IntPtr container, SongAttribute sort, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetItemType(IntPtr container, SongAttribute sort, int index, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetItem(IntPtr container, SongAttribute sort, int index, IntPtr section, IntPtr subSection, IntPtr song, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CountFiltered(IntPtr container, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte SatisfiesFilters(IntPtr entry, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr PlaySong(IntPtr result, IntPtr library, IntPtr song, IntPtr player, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PreviewStep(IntPtr state, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SelectSongListItem(IntPtr list, int index, ulong selectionOrigin, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte QueryMatch(IntPtr entry, IntPtr argument, SearchMatch* match, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CompareMatch(SearchMatch* left, SearchMatch* right, IntPtr method);

    private static ResetSections originalResetSections;
    private static GetItemType originalGetItemType;
    private static GetItem originalGetItem;
    private static CountFiltered originalCountFiltered;
    private static SatisfiesFilters originalSatisfiesFilters;
    private static SatisfiesFilters sharedSatisfiesFilters;
    [ThreadStatic] private static IntPtr nativeFilterEntry;
    private static IntPtr satisfiesMethod;
    private static PlaySong originalPlaySong;
    private static PreviewStep originalPreviewStep;
    private static SelectSongListItem originalSelectSongListItem;
    private static IntPtr queryMatchMethod;
    private static IntPtr compareMatchMethod;
    private static QueryMatch queryMatch;
    private static CompareMatch compareMatch;

    internal static bool Ready => ready;
    internal static SourceFilter CurrentSourceFilter => sourceFilter;
    internal static int ScopedCustomCount => scope.Local is not null && scope.Local.Pointer == indexedCatalog?.Pointer
        ? scope.Eligible?.Count ?? (CustomEntries.Count - HiddenCopies.Count) : 0;

    internal static void SetSourceFilter(SourceFilter filter)
    {
        if (!Ready || !CustomSongs.IsOnLocalSongLibrary || filter == sourceFilter)
            return;
        // Menu.Refresh can clear the native toggles while changing sources.
        // Preserve the user's selections, including a moment with both sources off.
        var selected = new List<Action>();
        if (FilterCatalog is { } catalog)
        {
            foreach (var type in FilterGroups)
            {
                var group = catalog.GetFilterGroup(type);
                if (group == null || group.ToggleCount == 0) continue;
                var options = group._filters;
                for (int i = 0; i < options.Count; i++)
                {
                    var option = options[i];
                    if (option.Toggle) selected.Add(() => { if (!option.Toggle) option.Toggle = true; });
                }
            }
        }
        sourceFilter = filter;
        if (ExcludesOfficial(filter) && !NativeCustomSetlists.IsBrowsing && SongList.Sort == SongAttribute.Playlist
            && !IsLocalQuickplay(UnityEngine.Object.FindObjectOfType<MusicLibrary>()))
        {
            SongList.Sort = SongAttribute.Name;
            var music = UnityEngine.Object.FindObjectOfType<MusicLibrary>();
            var sorting = music?._sortingAndFilteringMenu;
            var nameIndex = SortIndex(SongAttribute.Name);
            if (sorting && sorting.isActiveAndEnabled && nameIndex >= 0)
            {
                sorting._sortCarouselField.SetValueWithoutNotify(nameIndex);
                sorting.OnSortingChanged(nameIndex);
            }
        }
        var menu = UnityEngine.Object.FindObjectOfType<MusicLibrary>()?._sortingAndFilteringMenu;
        if (menu && menu.isActiveAndEnabled)
        {
            menu.Refresh();
            foreach (var restore in selected) restore();
            QuickplaySearch.RefreshMatches();
        }
        else
        {
            Refresh();
            foreach (var restore in selected) restore();
        }
    }

    internal static void Refresh()
    {
        if (!Ready)
            return;
        var music = UnityEngine.Object.FindObjectOfType<MusicLibrary>();
        if (!IsPlayableLibrary(music) || !music._page || !music._page.IsCurrentPage)
            return;
        try
        {
            var search = music._songList?._searching?.Argument;
            if (!string.IsNullOrWhiteSpace(search))
                music.Search(search);
            music.RefreshSongList();
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not refresh the native Quickplay song list: {error.Message}");
        }
    }

    internal static void Install(Harmony patches)
    {
        ready = false;
        try
        {
            var container = Il2CppClassPointerStore<SongContainer>.NativeClassPtr;
            var entry = Il2CppClassPointerStore<SongEntry>.NativeClassPtr;
            var library = Il2CppClassPointerStore<MusicLibrary>.NativeClassPtr;
            var searchNode = Il2CppClassPointerStore<SearchNode>.NativeClassPtr;
            queryMatchMethod = FindNativeMethod(searchNode, nameof(SearchNode.Query), 3);
            compareMatchMethod = FindNativeMethod(searchNode, nameof(SearchNode.CompareTo), 1);
            queryMatch = Marshal.GetDelegateForFunctionPointer<QueryMatch>(Marshal.ReadIntPtr(queryMatchMethod));
            compareMatch = Marshal.GetDelegateForFunctionPointer<CompareMatch>(Marshal.ReadIntPtr(compareMatchMethod));
            Detour<ResetSections>(container, nameof(SongContainer.ResetSectionIndices), 1,
                (self, sort, method) => originalResetSections(UseLocal(self), sort, method), out originalResetSections);
            Detour<GetItemType>(container, nameof(SongContainer.GetItemType), 2,
                (self, sort, index, method) => originalGetItemType(UseLocal(self), sort, index, method), out originalGetItemType);
            Detour<GetItem>(container, nameof(SongContainer.GetItem), 5,
                (self, sort, index, section, subSection, song, method) => originalGetItem(UseLocal(self), sort, index, section, subSection, song, method),
                out originalGetItem);
            Detour<CountFiltered>(container, nameof(SongContainer.GetNumFilteredSongs), 0,
                CountScopedSongs, out originalCountFiltered);
            satisfiesMethod = FindNativeMethod(entry, "SatisfiesFilters", 0);
            if (UseSharedSongFilter())
            {
                // Enhancement Mod already patches this method. A second native detour
                // on its Harmony trampoline can crash even an official-only library.
                Prefix(patches, typeof(SongEntry), "SatisfiesFilters", nameof(SharedFilter));
                sharedSatisfiesFilters = Marshal.GetDelegateForFunctionPointer<SatisfiesFilters>(Marshal.ReadIntPtr(satisfiesMethod));
                Log.LogInfo("Sharing the Quickplay song filter with Stage Tour Enhancement Mod through Harmony.");
            }
            else
                Detour<SatisfiesFilters>(entry, "SatisfiesFilters", 0, FilterEntry, out originalSatisfiesFilters);
            Detour<PlaySong>(library, nameof(MusicLibrary.PlayOrAddSong), 2, PlayLocalSong, out originalPlaySong);
            Detour<PreviewStep>(FindNestedClass(library, "<StartAudioPreview>"), "MoveNext", 0, StartPreview, out originalPreviewStep);

            // IL2CPP passes Nullable<SelectionOrigin> as a packed eight-byte value on Windows x64.
            // The generated Harmony trampoline treats that argument as an address.
            var songList = Il2CppClassPointerStore<SongList>.NativeClassPtr;
            Detour<SelectSongListItem>(songList, "RebirthClient.Common.Menu.IDynamicNavProvider.OnSelectedAt", 2,
                OnSongListSelected, out originalSelectSongListItem);
            const string provider = "RebirthClient_Common_Menu_IDynamicNavProvider_";
            ScopePatch(patches, typeof(SongList), provider + "GetItemCount", nameof(CountSongListItems));
            foreach (var name in new[] { "GetPrefabAt", "InitializeListItemAt" })
                ScopePatch(patches, typeof(SongList), provider + name, nameof(EnterSongList));
            ScopePatch(patches, typeof(SongList), "GetSongIndex", nameof(EnterSongList));
            ScopePatch(patches, typeof(SongList), nameof(SongList.SetList), nameof(EnterSongList));
            ScopePatch(patches, typeof(SongList), nameof(SongList.Search), nameof(EnterSongListSearch));
            ScopePatch(patches, typeof(MusicLibrary), nameof(MusicLibrary.RefreshSongList), nameof(EnterMusicLibrary));
            foreach (var name in new[] { nameof(SortingAndFilteringMenu.Refresh), nameof(SortingAndFilteringMenu.ShowFilters),
                nameof(SortingAndFilteringMenu.ClearAllFilters) })
                ScopePatch(patches, typeof(SortingAndFilteringMenu), name, nameof(EnterFilterMenu));
            Prefix(patches, typeof(SearchContext), "set_Argument", nameof(SearchLocalCatalog));

            Prefix(patches, typeof(TopTenLeaderboard), "PopulateTopTenLeaderboard", nameof(PopulateTopTen));
            Prefix(patches, typeof(Leaderboard), "PopulateLeaderboard", nameof(PopulateFullLeaderboard));
            Prefix(patches, typeof(SortingAndFilteringMenu), nameof(SortingAndFilteringMenu.OnSortingChanged), nameof(SkipPlaylistSort));
            QuickplayPointerSelection.Install(patches);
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
        for (var index = Detours.Count - 1; index >= 0; index--)
        {
            try { Detours[index].Dispose(); }
            catch (Exception error) { Log.LogWarning($"Could not remove a Quickplay hook: {error.Message}"); }
        }
        Detours.Clear();
        Callbacks.Clear();
        sharedSatisfiesFilters = null;
        nativeFilterEntry = IntPtr.Zero;
        scope = default;
        ResetPreferences();
        sourceFilter = SourceFilter.All;
        indexedCatalog = null;
        searchEntries = null;
        searchMetadata = null;
        failedCatalog = null;
        emptyCatalog = null;
        CustomEntries.Clear();
        HiddenCopies.Clear();
        KaraokeEntries.Clear();
        InstrumentalEntries.Clear();
        PublishedIds.Clear();
    }

    private static void ScopePatch(Harmony patches, Type type, string target, string enter)
    {
        patches.Patch(FindMethod(type, target), prefix: new HarmonyMethod(typeof(QuickplayCatalog), enter),
            finalizer: new HarmonyMethod(typeof(QuickplayCatalog), nameof(ExitScope)));
    }

    private static void Prefix(Harmony patches, Type type, string target, string replacement)
        => patches.Patch(FindMethod(type, target), prefix: new HarmonyMethod(typeof(QuickplayCatalog), replacement));

    private static System.Reflection.MethodInfo FindMethod(Type type, string name)
        => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

    private static void Detour<T>(IntPtr type, string name, int arguments, T callback, out T original) where T : Delegate
    {
        var method = FindNativeMethod(type, name, arguments);
        Detours.Add(INativeDetour.CreateAndApply(Marshal.ReadIntPtr(method), callback, out original));
        Callbacks.Add(callback);
    }

    private static IntPtr FindNativeMethod(IntPtr type, string name, int arguments)
    {
        var method = IL2CPP.il2cpp_class_get_method_from_name(type, name, arguments);
        if (method == IntPtr.Zero || Marshal.ReadIntPtr(method) == IntPtr.Zero)
            throw new MissingMethodException(name);
        return method;
    }

    private static IntPtr FindNestedClass(IntPtr type, string prefix)
    {
        var iterator = IntPtr.Zero;
        IntPtr child;
        while ((child = IL2CPP.il2cpp_class_get_nested_types(type, ref iterator)) != IntPtr.Zero)
            if (Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(child))?.StartsWith(prefix, StringComparison.Ordinal) == true)
                return child;
        throw new TypeLoadException(prefix);
    }

    internal static bool IsPlayableLibrary(MusicLibrary library) => library && library.isActiveAndEnabled
        && library.MenuState is { } menu && CustomSongs.SupportsLocalSongMode(menu.GameplayParameters);

    internal static bool IsLocalQuickplay(MusicLibrary library)
        => TryGetLocalQuickplayMode(library, out var mode) && mode == GameplayMode.Standard;

    internal static bool TryGetLocalQuickplayMode(MusicLibrary library, out GameplayMode mode)
    {
        mode = default;
        if (!IsPlayableLibrary(library) || library.MenuState.GameplayParameters is not { Type: GameplayType.Quickplay } parameters)
            return false;
        mode = parameters.Mode;
        return true;
    }

    private static bool ExcludesOfficial(SourceFilter filter) => filter is SourceFilter.Custom or SourceFilter.None;

    private static int SortIndex(SongAttribute sort)
    {
        var options = SortingAndFilteringMenu._sortOptions;
        for (var index = 0; index < options.Count; index++)
            if (options[index] == sort)
                return index;
        return -1;
    }

    private static void SkipPlaylistSort(SortingAndFilteringMenu __instance, ref int __0)
    {
        if (!Ready || !ExcludesOfficial(sourceFilter) || NativeCustomSetlists.IsBrowsing
            || !IsPlayableLibrary(__instance._musicLibrary) || IsLocalQuickplay(__instance._musicLibrary))
            return;
        var options = SortingAndFilteringMenu._sortOptions;
        if ((uint)__0 >= (uint)options.Count || options[__0] != SongAttribute.Playlist)
            return;
        var previous = SortIndex(SongList.Sort);
        var direction = previous == (__0 + 1) % options.Count ? -1 : 1;
        __0 = (__0 + direction + options.Count) % options.Count;
        __instance._sortCarouselField.SetValueWithoutNotify(__0);
    }

    private static void EnterSongList(SongList __instance, out CatalogScope __state)
        => EnterScope(__instance._musicLibrary, out __state);

    private static bool CountSongListItems(SongList __instance, out CatalogScope __state, ref int __result)
    {
        EnterScope(__instance._musicLibrary, out __state);
        if (scope.Filter != SourceFilter.None)
            return true;
        __result = 0;
        return false;
    }

    private static void OnSongListSelected(IntPtr list, int index, ulong selectionOrigin, IntPtr method)
    {
        var previous = scope;
        try
        {
            try
            {
                if (NativeCustomSetlists.SelectImported(list,index) || NativeCustomSetlists.SelectFilteredSong(list,index)) return;
                EnterScope(new SongList(list)._musicLibrary, out _);
            }
            catch (Exception error)
            {
                scope = default;
                Log.LogWarning($"Could not scope the Quickplay selection: {error.Message}");
            }
            originalSelectSongListItem(list, index, selectionOrigin, method);
        }
        finally
        {
            scope = previous;
        }
    }

    private static void EnterSongListSearch(SongList __instance, out CatalogScope __state)
        => EnterScope(__instance._musicLibrary, out __state, searching: true);

    private static void EnterMusicLibrary(MusicLibrary __instance, out CatalogScope __state)
        => EnterScope(__instance, out __state);

    private static void EnterFilterMenu(SortingAndFilteringMenu __instance, out CatalogScope __state)
    {
        EnterScope(__instance._musicLibrary, out __state, searching: true);
        var stock = GlobalVariables.Songs?.Cache;
        if (stock is null)
            return;
        var catalog = Ready && IsPlayableLibrary(__instance._musicLibrary) ? GetMergedCatalog(stock) ?? stock : stock;
        BindFilter(__instance._artistFilterButton, catalog, SongFilterType.Artist);
        BindFilter(__instance._genreFilterButton, catalog, SongFilterType.Genre);
        BindFilter(__instance._yearFilterButton, catalog, SongFilterType.Year);
        BindFilter(__instance._songLengthFilterButton, catalog, SongFilterType.SongLength);
        BindFilter(__instance._fiveFretGuitarFilterButton, catalog, SongFilterType.FiveFretGuitar);
        BindFilter(__instance._fiveFretRhythmFilterButton, catalog, SongFilterType.FiveFretRhythm);
        BindFilter(__instance._drumsFilterButton, catalog, SongFilterType.Drums);
        BindFilter(__instance._fourLanePadFilterButton, catalog, SongFilterType.FourLanePad);
        BindFilter(__instance._fiveLanePadFilterButton, catalog, SongFilterType.FiveLanePad);
        BindFilter(__instance._vocalsFilterButton, catalog, SongFilterType.Vocals);
    }

    private static void BindFilter(FilterButton button, SongContainer catalog, SongFilterType type)
    {
        if (button && catalog.GetFilterGroup(type) is { } group && button.Group?.Pointer != group.Pointer)
            button.Group = group;
    }

    private static void EnterScope(MusicLibrary library, out CatalogScope previous, bool searching = false)
    {
        previous = scope;
        scope = default;
        if (!Ready || !IsPlayableLibrary(library) || NativeCustomSetlists.IsBrowsing)
            return;
        var stock = GlobalVariables.Songs?.Cache;
        if (stock is null)
            return;
        var inSearch = QuickplaySearch.HasQuery(library);
        if ((preferencePage != library || preferenceCatalog != CustomSongs.LocalQuickplayCatalog?.Pointer) && IsLocalQuickplay(library))
            OpenPreferences(library, GetMergedCatalog(stock));
        var filter = sourceFilter;
        // Keep the same catalog and native filter groups when all sources are off.
        // CountSongListItems and IncludesSource already suppress every row.

        if (!searching && SongList.Sort == SongAttribute.Playlist && !inSearch)
        {
            // Stock playlists use a separate container. Index local songs first
            // even if the player opens directly into a filtered Playlist sort.
            if (IsLocalQuickplay(library) && (filter != SourceFilter.All || NativeCustomSetlists.Selected != null))
                GetMergedCatalog(stock);
            return;
        }

        var local = GetMergedCatalog(stock);
        if (local is null)
        {
            if (ExcludesOfficial(filter))
                scope = new CatalogScope(emptyCatalog ??= new SongContainer(), stock.Pointer, filter);
            else if (searching && QuickplaySearch.OwnsSearch)
                scope = new CatalogScope(stock, stock.Pointer, filter);
            return;
        }
        var eligible = EligibleEntries(library);
        scope = new CatalogScope(local, stock.Pointer, filter, eligible, IsLocalQuickplay(library) ? NativeCustomSetlists.Selected : null);
    }

    private static SongContainer GetMergedCatalog(SongContainer stock)
    {
        var local = CustomSongs.LocalQuickplayCatalog;
        if (local is null || local.Pointer == failedCatalog?.Pointer || local.Pointer == stock.Pointer)
            return null;
        if (indexedCatalog?.Pointer == local.Pointer)
            return local;
        try
        {
            CopyFilterSelections(indexedCatalog ?? stock, local);
            CustomEntries.Clear();
            HiddenCopies.Clear();
            KaraokeEntries.Clear();
            InstrumentalEntries.Clear();
            // One pass in native search order supplies both the filter index and
            // the cached song wrappers. Avoid resolving every custom ID twice
            // and allocating another set of wrappers on the first keystroke.
            var entries = new SongEntry[local.Count];
            var visible = new Dictionary<string, IntPtr>(entries.Length, StringComparer.Ordinal);
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = local[i];
                entries[i] = entry;
                if (entry == null) continue;
                var id = entry.Id;
                if (!CustomSongs.IsCustomSong(id)) continue;
                PublishedIds.TryAdd(id, 0);
                CustomEntries.Add(entry.Pointer);
                // Existing setlists still resolve every ID in the full catalog.
                // Only filter the copies out of browsing and search.
                if (CustomSongs.IsHiddenCopy(id))
                {
                    HiddenCopies.Add(entry.Pointer);
                    continue;
                }
                visible[id] = entry.Pointer;
                if (CustomSongs.SupportsKaraoke(id))
                    KaraokeEntries.Add(entry.Pointer);
                if (CustomSongs.HasInstrumentalPart(id))
                    InstrumentalEntries.Add(entry.Pointer);
            }
            NativeCustomSetlists.IndexLibrary(local, visible);
            playableEntries = null;
            playerParts = -1;
            searchEntries = entries;
            searchMetadata = null;
            return indexedCatalog = local;
        }
        catch (Exception error)
        {
            failedCatalog = local;
            Log.LogWarning($"Could not prepare the native Quickplay song list: {error.Message}");
            return null;
        }
    }

    private static Exception ExitScope(CatalogScope __state, Exception __exception)
    {
        scope = __state;
        return __exception;
    }

    private static IntPtr UseLocal(IntPtr container)
        => scope.Local is not null && container == scope.Stock ? scope.Local.Pointer : container;

    private static int CountScopedSongs(IntPtr container, IntPtr method)
    {
        var count = originalCountFiltered(UseLocal(container), method);
        if (scope.Local is not null && container == scope.Stock)
            scope = scope with { FilteredCount = count };
        return count;
    }

    // Reuse the game's count only in this RefreshSongList postfix. Nested
    // scopes save and restore their own count, and each refresh starts empty.
    internal static int RefreshedSongCount(SongContainer stock)
        => scope.Stock == stock.Pointer && scope.FilteredCount is { } count ? count : stock.GetNumFilteredSongs();

    private static bool UseSharedSongFilter() => CustomSongs.EnhancementLoaded;

    private static bool SharedFilter(SongEntry __instance, ref bool __result)
    {
        if (scope.Local is null || nativeFilterEntry == __instance.Pointer || IncludesSource(__instance.Pointer))
            return true;
        __result = false;
        return false;
    }

    private static byte FilterEntry(IntPtr entry, IntPtr method)
    {
        if (scope.Local is not null && !IncludesSource(entry))
            return 0;
        return originalSatisfiesFilters(entry, method);
    }

    internal static HashSet<IntPtr> EligibleEntries(MusicLibrary library)
    {
        var parameters = library.MenuState.GameplayParameters;
        return parameters.Type == GameplayType.Karaoke ? KaraokeEntries
            : parameters.Type == GameplayType.Practice || parameters.Mode == GameplayMode.Judgements ? InstrumentalEntries
            : parameters.Type == GameplayType.Quickplay && parameters.Mode == GameplayMode.Standard ? playableEntries : null;
    }

    private static bool IncludesSource(IntPtr entry)
    {
        if (scope.Filter == SourceFilter.None || scope.Selection is {} set && !set.Contains(entry))
            return false;
        // Hidden copies are always custom. All other songs pass this source check.
        if (scope.Filter == SourceFilter.All && scope.Eligible == null)
            return !HiddenCopies.Contains(entry);
        if (!CustomEntries.Contains(entry))
            return scope.Filter != SourceFilter.Custom;
        return scope.Filter != SourceFilter.Official
            && (scope.Eligible?.Contains(entry) ?? !HiddenCopies.Contains(entry));
    }

    private static SearchMetadata Describe(SongEntry entry)
    {
        if (entry == null) return default;
        var id = entry.Id;
        if (CustomSongs.SearchDetails(id) is { } custom) return custom;
        var song = entry.Song;
        return new SearchMetadata(id, song.Name?.Original,
            song.Artist == null ? null : string.Join("\n", song.Artist.Select(a => a?.Original)),
            song.Album?.Original, entry.Chart.Author == null ? null : string.Join("\n", entry.Chart.Author),
            song.Genre == null ? null : string.Join("\n", song.Genre), false);
    }

    // Before the first import, Find binds its buttons directly to the stock catalog.
    private static SongContainer FilterCatalog => indexedCatalog ?? GlobalVariables.Songs?.Cache;

    internal static bool HasNativeFilters
    {
        get
        {
            if (FilterCatalog is { } catalog)
                foreach (var type in FilterGroups)
                    if (catalog.GetFilterGroup(type)?.ToggleCount > 0) return true;
            return false;
        }
    }

    internal static bool PassesNativeFilters(IntPtr entry)
    {
        if (sharedSatisfiesFilters is null)
            return originalSatisfiesFilters(entry, satisfiesMethod) != 0;

        // Picker and search counts apply their own selection. The shared call
        // re-enters our prefix, so bypass only our source check for this entry.
        var previous = nativeFilterEntry;
        nativeFilterEntry = entry;
        try { return sharedSatisfiesFilters(entry, satisfiesMethod) != 0; }
        finally { nativeFilterEntry = previous; }
    }

    // Bind a row to the actual choice, never to its translated or shortened text.
    internal readonly record struct ActiveFilter(string Label, Action Remove);

    internal static string[] SearchScope(MusicLibrary page)
        => ActiveFilters(page, false).Select(filter => filter.Label).ToArray();

    internal static List<ActiveFilter> ActiveFilters(MusicLibrary page, bool fullFolderPath)
    {
        var filters = new List<ActiveFilter>();
        if (IsLocalQuickplay(page))
        {
            if (NativeCustomSetlists.SelectedGame is { } game)
                filters.Add(new($"Game  {game}", NativeCustomSetlists.ClearGameFilter));
            var folder = fullFolderPath ? NativeCustomSetlists.SelectedFolderPath : NativeCustomSetlists.SelectedFolder;
            if (!string.IsNullOrEmpty(folder))
                filters.Add(new($"Folder  {folder}", NativeCustomSetlists.ClearFolderFilter));
        }
        if (sourceFilter != SourceFilter.All)
            filters.Add(new(sourceFilter == SourceFilter.None ? "No sources" : $"{sourceFilter} songs",
                QuickplayEntry.RestoreAllSources));
        if (FilterCatalog is { } catalog)
        {
            foreach (var type in FilterGroups)
            {
                var group = catalog.GetFilterGroup(type);
                if (group == null || group.ToggleCount == 0) continue;
                var category = type switch
                {
                    SongFilterType.FiveFretGuitar => "Lead",
                    SongFilterType.FiveFretRhythm => "Groove",
                    SongFilterType.FourLanePad => "4-lane pad",
                    SongFilterType.FiveLanePad => "5-lane pad",
                    SongFilterType.SongLength => "Length",
                    _ => type.ToString()
                };
                var options = group._filters;
                for (int i = 0; i < options.Count; i++)
                {
                    var option = options[i];
                    if (!option.Toggle) continue;
                    filters.Add(new($"{category}  {option.Name}", () =>
                    {
                        // A completed scan or intensity refresh may have replaced this group.
                        if (FilterCatalog?.GetFilterGroup(type)?.Pointer == group.Pointer && option.Toggle)
                            option.Toggle = false;
                    }));
                }
            }
        }
        return filters;
    }

    internal static bool HiddenMatches { get; private set; }

    private static bool SearchLocalCatalog(SearchContext __instance, string __0)
    {
        var local = scope.Local;
        if (local is null)
            return true;
        HiddenMatches = false;
        var results = __instance._searchResults;
        results.Clear();
        __instance._searchNodeBuffer.Clear();
        __instance._argument = string.IsNullOrWhiteSpace(__0) ? string.Empty
            : StringTransformations.RemoveDiacritics(StringTransformations.RemoveUnwantedWhitespace(__0).ToLowerInvariant());
        var query = __instance._argument;
        if (query.Length == 0 || scope.Filter == SourceFilter.None)
            return false;

        var field = QuickplaySearch.OwnsSearch ? QuickplaySearch.Field : SearchField.Any;
        var search = QuickplaySearch.OwnsSearch && field == SearchField.Any ? SongQuery.Parse(query) : new SongQuery(query, null);
        var argument = new Il2CppSystem.String(IL2CPP.ManagedStringToIl2Cpp(search.Text));
        try
        {
            var nativeFilters = HasNativeFilters;
            bool MatchesFilters(IntPtr ptr) => IncludesSource(ptr) && (!nativeFilters || PassesNativeFilters(ptr));
            var matches = new List<SearchMatch>();
            var indexed = local.Pointer == indexedCatalog?.Pointer;
            var entries = indexed ? searchEntries : null;
            if (entries is null || entries.Length != local.Count)
            {
                entries = new SongEntry[local.Count];
                for (var index = 0; index < entries.Length; index++)
                    entries[index] = local[index];
                if (indexed)
                {
                    searchEntries = entries;
                    searchMetadata = null;
                }
            }
            SearchMetadata[] metadata = null;
            if (field != SearchField.Any)
                metadata = indexed ? searchMetadata ??= Array.ConvertAll(entries, Describe) : Array.ConvertAll(entries, Describe);
            var playlist = field == SearchField.Playlist ? NativeCustomSetlists.SongsInMatchingPlaylists(query) : null;
            // Only check outside the selection after an empty search. Stop at the first
            // actual match and never expose hidden copies or mode-ineligible songs.
            bool Scan(bool outside)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    if (entry == null) continue;
                    var ptr = entry.Pointer;
                    if (outside)
                    {
                        if (CustomEntries.Contains(ptr) && !(scope.Eligible?.Contains(ptr) ?? !HiddenCopies.Contains(ptr))) continue;
                    }
                    else if (!MatchesFilters(ptr)) continue;
                    if (metadata != null)
                    {
                        var item = metadata[i];
                        if (!(playlist?.Contains(item.Id) ?? item.Matches(field, query))) continue;
                    }
                    else
                    {
                        if (search.CustomOnly is bool custom && CustomEntries.Contains(ptr) != custom) continue;
                        if (search.Text.Length > 0)
                        {
                            SearchMatch match = default;
                            if (queryMatch(ptr, argument.Pointer, &match, queryMatchMethod) == 0) continue;
                            if (outside) return true;
                            matches.Add(match);
                            continue;
                        }
                    }
                    if (outside) return true;
                    results.Add(entry);
                }
                return false;
            }
            Scan(false);
            if (matches.Count == 0 && results.Count == 0 &&
                (nativeFilters || scope.Filter != SourceFilter.All || scope.Selection != null))
                HiddenMatches = Scan(true);
            matches.Sort(CompareMatches);
            foreach (var match in matches)
                results.Add(new SongEntry(match.Entry));
        }
        catch (Exception error)
        {
            results.Clear();
            Log.LogWarning($"Could not search the native Quickplay song list: {error.Message}");
        }
        GC.KeepAlive(argument);
        return false;
    }

    private static int CompareMatches(SearchMatch left, SearchMatch right)
        => compareMatch(&left, &right, compareMatchMethod);

    internal static void RefreshInstrumentIndex(SongContainer local)
    {
        // Sort fresh instrument groups over the existing entries. Re-sorting into
        // populated groups appends duplicate members, and loading the whole library
        // would rebuild every unrelated section and invalidate the selected entry.
        var refreshed = new SongContainer { _songList = local._songList };
        SongContainer.SortByInstruments(refreshed);
        CopyFilterSelections(local, refreshed);
        local._instrumentSections = refreshed._instrumentSections;
        local._fiveFretGuitarSections = refreshed._fiveFretGuitarSections;
        local._fiveFretRhythmSections = refreshed._fiveFretRhythmSections;
        local._drumsSections = refreshed._drumsSections;
        local._fourLanePadSections = refreshed._fourLanePadSections;
        local._fiveLanePadSections = refreshed._fiveLanePadSections;
        local._vocalsSections = refreshed._vocalsSections;
        local._harmonySections = refreshed._harmonySections;
        local._FiveFretGuitarFilters_k__BackingField = refreshed.FiveFretGuitarFilters;
        local._FiveFretRhythmFilters_k__BackingField = refreshed.FiveFretRhythmFilters;
        local._DrumsFilters_k__BackingField = refreshed.DrumsFilters;
        local._FourLanePadFilters_k__BackingField = refreshed.FourLanePadFilters;
        local._FiveLanePadFilters_k__BackingField = refreshed.FiveLanePadFilters;
        local._VocalsFilters_k__BackingField = refreshed.VocalsFilters;
        local._HarmonyFilters_k__BackingField = refreshed.HarmonyFilters;
    }

    private static void CopyFilterSelections(SongContainer previous, SongContainer local)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in FilterGroups)
        {
            active.Clear();
            var source = previous.GetFilterGroup(type);
            var target = local.GetFilterGroup(type);
            if (source is null || target is null || (source.ToggleCount == 0 && target.ToggleCount == 0))
                continue;
            var stockFilters = source._filters;
            var localFilters = target._filters;
            for (var index = 0; index < stockFilters.Count; index++)
            {
                var filter = stockFilters[index];
                if (filter.Toggle)
                    active.Add(filter.Name);
            }
            for (var index = 0; index < localFilters.Count; index++)
            {
                var filter = localFilters[index];
                var toggled = active.Contains(filter.Name);
                if (filter.Toggle != toggled)
                    filter.Toggle = toggled;
            }
        }
    }

    private static IntPtr PlayLocalSong(IntPtr result, IntPtr library, IntPtr song, IntPtr player, IntPtr method)
    {
        string id;
        try
        {
            id = song == IntPtr.Zero ? null : new SongEntry(song).Id;
            // Scene teardown may clear the native list before OnDisable.
            QuickplaySearch.RememberResult(library, id);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not read the selected song: {error.Message}");
            return CompletePlayRequest(result);
        }
        if (id is null)
            return CompletePlayRequest(result);
        if (!IsKnownCustom(id))
            return originalPlaySong(result, library, song, player, method);

        try
        {
            var view = library == IntPtr.Zero ? null : new MusicLibrary(library);
            if (!Ready || !IsPlayableLibrary(view))
                throw new InvalidOperationException("Choose local Quickplay, solo Karaoke, Judgements or Practice.");
            CustomSongs.PlayLocalSong(id, view);
        }
        catch (Exception error)
        {
            var message = error is InvalidOperationException ? error.Message : "The song could not start. Check its source files and scan again.";
            Log.LogWarning($"Could not start custom song '{id}': {error.Message}");
            ShowPlayError(library, message);
        }
        return CompletePlayRequest(result);
    }

    internal static bool IsKnownCustom(string id)
        => id is not null && (PublishedIds.ContainsKey(id) || CustomSongs.IsCustomSong(id));

    private static IntPtr CompletePlayRequest(IntPtr result)
    {
        // Native Win64 passes a caller-owned 16-byte UniTask return buffer.
        if (result != IntPtr.Zero)
        {
            Marshal.WriteInt64(result, 0, 0);
            Marshal.WriteInt64(result, 8, 0);
        }
        return result;
    }

    private static void ShowPlayError(IntPtr library, string message)
    {
        try
        {
            if (library == IntPtr.Zero)
                return;
            var dialog = new MusicLibrary(library)._dialogManager;
            if (dialog && !dialog.IsDialogOpen)
                dialog.SpawnSimpleDialog("Custom Songs", message);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not show the Quickplay message: {error.Message}");
        }
    }

    private static void StartPreview(IntPtr state, IntPtr method)
    {
        if (state == IntPtr.Zero)
            return;
        if (Marshal.ReadInt32(state) == -1)
        {
            // The first MoveNext receives the unboxed state machine, including its song and cancellation source.
            var entry = Marshal.ReadIntPtr(state, 0x10);
            try
            {
                var id = entry == IntPtr.Zero ? null : new SongEntry(entry).Id;
                if (!CustomSongs.PrepareQuickplayPreview(id, Marshal.ReadIntPtr(state, 0x20)))
                {
                    Marshal.WriteInt32(state, -2);
                    return;
                }
            }
            catch (Exception error)
            {
                Log.LogWarning($"Could not read the song preview: {error.Message}");
                Marshal.WriteInt32(state, -2);
                return;
            }
        }
        originalPreviewStep(state, method);
    }

    private static bool PopulateTopTen(TopTenLeaderboard __instance)
    {
        if (!IsKnownCustom(__instance._songEntry?.Id))
            return true;
        __instance._topTenCancellationTokenSource?.Cancel();
        __instance.ResetLeaderboardToEmpty();
        // Reset can leave the sign-in prompt visible when browsing offline.
        __instance._playerNotLoggedInText?.SetActive(false);
        __instance._failedText?.SetActive(false);
        __instance._noEntriesText?.SetActive(false);
        __instance._playerNoEntryText?.SetActive(false);
        __instance._spinner?.SetActive(false);
        __instance._noLeaderboardText?.SetActive(true);
        return false;
    }

    private static bool PopulateFullLeaderboard(Leaderboard __instance)
    {
        if (!IsKnownCustom(__instance._songEntry?.Id))
            return true;
        __instance._cancellationTokenSource?.Cancel();
        __instance._leaderboardEntries.Clear();
        __instance._spinner?.SetActive(false);
        __instance._noEntriesText?.SetActive(false);
        __instance._playerNotLoggedInText?.SetActive(false);
        __instance._failedText?.SetActive(false);
        __instance._playerNoEntryText?.SetActive(false);
        __instance._playerLeaderboardEntry?.HideData();
        __instance._noLeaderboardText?.SetActive(true);
        if (__instance.NavGroup && __instance.NavGroup.isActiveAndEnabled)
            __instance.NavGroup.Refresh();
        return false;
    }
}
