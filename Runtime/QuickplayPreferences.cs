using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BepInEx.Configuration;
using RebirthClient;
using RebirthClient.Common;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Song;
using UnityEngine;

namespace StageTourCustomSongs;

internal static unsafe partial class QuickplayCatalog
{
    private static ConfigEntry<bool> rememberFilters, hideUnplayable;
    private static MusicLibrary preferencePage;
    private static IntPtr preferenceCatalog;
    private static float saveAt, checkPartsAt;
    private static string savedFilters;
    private static string FiltersPath => Path.Combine(CustomSongs.DataRoot, "Quickplay Filters.json");
    private sealed record FilterState(SourceFilter Source, string Game, string[] Folder,
        Dictionary<string, HashSet<string>> Groups);

    internal static void BindPreferences(ConfigFile config)
    {
        rememberFilters = config.Bind("Quickplay", "RememberFilters", true,
            "Restore Quickplay filters across restarts. Search text is not saved.");
        hideUnplayable = config.Bind("Quickplay", "HideUnplayableSongs", true,
            "Filter custom songs by all players’ instruments in standard Quickplay. Arcade players can browse Lead or Groove.");
    }

    internal static bool RememberFilters
    {
        get => rememberFilters.Value;
        set
        {
            rememberFilters.Value = value;
            if (!value) ForgetFilters();
        }
    }

    // A player can clear Find while the source drive is disconnected, or
    // leave the page before background metadata is ready. Honour it now.
    internal static void FiltersCleared(MusicLibrary page)
    {
        if (RememberFilters && IsLocalQuickplay(page) && !NativeCustomSetlists.IsBrowsing)
            ForgetFilters();
    }

    private static void ForgetFilters()
    {
        saveAt = 0;
        try
        {
            File.Delete(FiltersPath);
            savedFilters = null;
        }
        catch (Exception error) { Log.LogWarning($"Could not clear Quickplay filters: {error.Message}"); }
    }

    internal static bool HideUnplayable
    {
        get => hideUnplayable.Value;
        set => hideUnplayable.Value = value;
    }

    private static void ResetPreferences()
    {
        preferencePage = null;
        preferenceCatalog = IntPtr.Zero;
        saveAt = checkPartsAt = 0;
        playableEntries = null;
        playerParts = -1;
    }

    // Only the first scope for a page restores the snapshot. Rebuilding an
    // intensity catalog already copies the current native filter selections.
    private static void OpenPreferences(MusicLibrary page, SongContainer catalog)
    {
        if (catalog == null) return;
        var opening = preferencePage != page;
        preferencePage = page;
        preferenceCatalog = catalog.Pointer;
        CheckInstruments(page);
        if (!opening || !RememberFilters) return;
        try
        {
            savedFilters = File.Exists(FiltersPath) ? File.ReadAllText(FiltersPath) : null;
            if (savedFilters == null) return;
            var state = JsonSerializer.Deserialize<FilterState>(savedFilters);
            if (state?.Groups == null) return;
            sourceFilter = state.Source is SourceFilter.Official or SourceFilter.Custom ? state.Source : SourceFilter.All;
            NativeCustomSetlists.RestoreSelectors(state.Game, state.Folder);
            foreach (var type in FilterGroups)
            {
                var group = catalog.GetFilterGroup(type);
                state.Groups.TryGetValue(type.ToString(), out var selected);
                if (group == null || (selected == null && group.ToggleCount == 0)) continue;
                var options = group._filters;
                for (int i = 0, count = options.Count; i < count; i++)
                {
                    var option = options[i];
                    bool active = selected?.Contains(option.Name) == true;
                    if (option.Toggle != active) option.Toggle = active;
                }
            }
        }
        catch (Exception error) { Log.LogWarning($"Could not restore Quickplay filters: {error.Message}"); }
    }

    internal static void ScheduleSave(MusicLibrary page)
    {
        if (preferencePage && preferencePage == page && RememberFilters && IsLocalQuickplay(page)
            && !NativeCustomSetlists.IsBrowsing)
            saveAt = Time.unscaledTime + .35f;
    }

    internal static void ClosePreferences(MusicLibrary page)
    {
        if (page != preferencePage) return;
        if (saveAt != 0) SavePreferences();
        ResetPreferences();
    }

    private static void SavePreferences()
    {
        saveAt = 0;
        if (!RememberFilters || indexedCatalog == null || indexedCatalog.Pointer != preferenceCatalog
            || NativeCustomSetlists.PendingSelectors) return;
        try
        {
            var groups = new Dictionary<string, HashSet<string>>();
            foreach (var type in FilterGroups)
            {
                var group = indexedCatalog.GetFilterGroup(type);
                if (group == null || group.ToggleCount == 0) continue;
                var values = new HashSet<string>(StringComparer.Ordinal);
                var options = group._filters;
                for (int i = 0, count = options.Count; i < count; i++)
                {
                    var option = options[i];
                    if (option.Toggle) values.Add(option.Name);
                }
                if (values.Count != 0) groups.Add(type.ToString(), values);
            }
            // Both sources unchecked is a transient step when switching sources.
            var source = sourceFilter == SourceFilter.None ? SourceFilter.All : sourceFilter;
            var state = new FilterState(source, NativeCustomSetlists.SelectedGame, NativeCustomSetlists.FolderSegments, groups);
            if (source == SourceFilter.All && state.Game == null && state.Folder.Length == 0 && groups.Count == 0)
            {
                if (savedFilters != null) File.Delete(FiltersPath);
                savedFilters = null;
                return;
            }
            var json = JsonSerializer.Serialize(state);
            if (json == savedFilters) return;
            LibraryMenu.SaveJson(FiltersPath, state);
            savedFilters = json;
        }
        catch (Exception error) { Log.LogWarning($"Could not save Quickplay filters: {error.Message}"); }
    }

    private static readonly Instrument[] Parts =
    {
        Instrument.FiveFretGuitar, Instrument.FiveFretRhythm, Instrument.FourLaneDrums,
        Instrument.ProDrums, Instrument.FourLanePad, Instrument.FiveLanePad, Instrument.Vocals, Instrument.Harmony
    };
    private static int playerParts = -1;
    private static HashSet<IntPtr> playableEntries;
    internal static bool NoPlayableCustomSongs => playableEntries is { Count: 0 };

    // Arcade has no custom charts. Let pad players browse either guitar part
    // without substituting an instrument for difficulty selection or gameplay.
    private static bool MatchesBrowsePart(string id, Instrument part) => part switch
    {
        Instrument.FourLanePad or Instrument.FiveLanePad =>
            CustomSongs.HasCustomPart(id, Instrument.FiveFretGuitar)
            || CustomSongs.HasCustomPart(id, Instrument.FiveFretRhythm),
        Instrument.Harmony => false,
        _ => CustomSongs.HasCustomPart(id, part)
    };

    // The card's displayed instrument can be cycled independently. Only a
    // player's actual part constrains the list. Difficulty is chosen later.
    private static bool CheckInstruments(MusicLibrary page)
    {
        int mask = 0;
        if (HideUnplayable)
        {
            var modifiers = page.MenuState.GameplayParameters.GlobalModifiers;
            var players = GlobalVariables.Players.ActivePlayers;
            while (players.MoveNext())
            {
                if (players.Current.Item1?.Profile is not { } profile) continue;
                int index = Array.IndexOf(Parts, profile.GetInstrumentSelection(modifiers).Instrument);
                if (index >= 0) mask |= 1 << index;
            }
        }
        if (mask == playerParts) return false;
        HashSet<IntPtr> next = null;
        if (mask != 0)
        {
            var charts = NativeCustomSetlists.VisibleCharts;
            next = new HashSet<IntPtr>(charts.Count);
            foreach (var (id, pointer) in charts)
            {
                bool playable = true;
                for (int i = 0; i < Parts.Length; i++)
                {
                    if ((mask & (1 << i)) == 0) continue;
                    if (MatchesBrowsePart(id, Parts[i])) continue;
                    playable = false;
                    break;
                }
                if (playable) next.Add(pointer);
            }
            if (next.Count == charts.Count) next = null;
        }
        playableEntries = next;
        playerParts = mask;
        return true;
    }

    internal static void UpdatePreferences()
    {
        var page = preferencePage;
        if (!page) return;
        var now = Time.unscaledTime;
        if (now < checkPartsAt) return;
        checkPartsAt = now + .25f;
        if (!IsLocalQuickplay(page) || !page._page || !page._page.IsCurrentPage || NativeCustomSetlists.IsBrowsing
            || page._pageManager.Transitioning || page._dialogManager.IsDialogOpen) return;
        if (saveAt != 0 && now >= saveAt && !NativeCustomSetlists.PendingSelectors) SavePreferences();
        if (!CheckInstruments(page)) return;
        if (QuickplaySearch.OwnsSearch) QuickplaySearch.RefreshMatches();
        else Refresh();
    }
}
