using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Campaign.TourTimeline.SongSelection;
using RebirthClient.Common;
using RebirthClient.Common.Campaign;
using RebirthClient.Common.Campaign.Definitions;
using RebirthClient.Common.Localization;
using RebirthCommon.Info;
using RebirthCommon.Parsing;
using RebirthCommon.Song;

namespace StageTourCustomSongs;

internal static class TourCandidates
{
    private static readonly ManualLogSource Log = Logger.CreateLogSource("Custom Songs Tour Selection");
    private static readonly Dictionary<IntPtr, string> CustomCards = new();
    private sealed record Selection(IntPtr Stock, SongContainer Songs,
        Dictionary<(IntPtr, Instrument), Difficulty?> RatingOverrides);
    // On Win64 the game returns Nullable<float> in one register. Preserve its
    // bits verbatim instead of marshalling it as an IL2CPP object.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ReadIntensity(IntPtr song, Instrument part, Difficulty tier, IntPtr method);
    private static readonly ReadIntensity ReadCallback = UseChartedIntensity;
    private static ReadIntensity originalRead;
    private static INativeDetour intensityHook;
    private sealed record Instruments(CampaignDefinitionsConfig Config, Il2CppStructArray<Instrument> Allowed);
    [ThreadStatic] private static Selection selection;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.ShowSongsList)),
            prefix: Hook(nameof(BeginList)), finalizer: Hook(nameof(EndList)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongContainer), nameof(SongContainer.GetEnumerator)),
            prefix: Hook(nameof(Enumerate)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.ShowInstrumentList)),
            prefix: Hook(nameof(BeginInstruments)), finalizer: Hook(nameof(EndInstruments)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.OnInstrumentClicked)),
            prefix: Hook(nameof(CanChoose)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongSelectionItemView), nameof(SongSelectionItemView.Initialize)),
            postfix: Hook(nameof(BindCard)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongSelectionItemView), nameof(SongSelectionItemView.UpdateNotesCount)),
            prefix: Hook(nameof(ShowPartCounts)));
        var read = AccessTools.DeclaredMethod(typeof(TourSongSelector), nameof(TourSongSelector.GetIntensity),
            new[] { typeof(SongEntry), typeof(Instrument), typeof(Difficulty) });
        if (read is null || !read.IsStatic || read.ReturnType != typeof(Il2CppSystem.Nullable<float>))
            throw new MissingMethodException("The game's Tour intensity reader has changed.");
        var type = Il2CppClassPointerStore.GetNativeClassPointer(typeof(TourSongSelector));
        var method = type == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_method_from_name(type, read.Name, 3);
        if (method == IntPtr.Zero || Marshal.ReadIntPtr(method) == IntPtr.Zero)
            throw new MissingMethodException("The game's Tour intensity reader is unavailable.");
        intensityHook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr(method), ReadCallback, out originalRead);
    }

    internal static void Uninstall()
    {
        intensityHook?.Dispose();
        intensityHook = null;
    }

    private static HarmonyMethod Hook(string name) => new(typeof(TourCandidates), name);

    // The menu enumerates the stock container for both fresh draws and saved
    // offers. Keep its targeting, boss rules, rerolls and history in one place.
    private static void BeginList(out Selection __state)
    {
        __state = selection;
        selection = null;
        CustomCards.Clear();
        var tour = GlobalVariables.Tour;
        if (!TourSongs.Allows(tour) || GlobalVariables.Songs?.Cache is not { } stock)
            return;

        var offers = tour.OfferedSongsId;
        try
        {
            var catalog = CustomSongs.LocalQuickplayCatalog;
            var difficulty = tour.Difficulty;
            var allowed = GlobalVariables.Campaign.Config._allowedInstruments.ToArray();
            // A rescan can remove a saved offer. Let the game redraw only when
            // the old choice is no longer playable, never just for a cold cache.
            var customs = new List<SongEntry>();
            var ratings = new Dictionary<(IntPtr, Instrument), Difficulty?>();
            void Include(SongEntry entry, string id)
            {
                customs.Add(entry);
                foreach (var part in allowed)
                {
                    if (QuickplayRatings.GetDisplayDifficulty(id, part) is not { } tier)
                        continue;
                    // The importer's placeholder and a genuine easy 1.0 are indistinguishable
                    // in the native entry. Only the calculator knows which is ready.
                    if (!QuickplayRatings.TryGetRating(id, part, tier, out _))
                        ratings[(entry.Pointer, part)] = null;
                    else if (tier != Difficulty.Expert)
                        ratings[(entry.Pointer, part)] = tier;
                }
            }
            for (var i = 0; i < offers.Count; i++)
            {
                var id = offers[i];
                if (!id.StartsWith("custom_", StringComparison.Ordinal) && !CustomSongs.IsCustomSong(id))
                    continue;
                if (catalog is not null && !CustomSongs.IsHiddenCopy(id)
                    && allowed.Any(part => CustomSongs.HasCustomDifficulty(id, part, difficulty))
                    && catalog[id] is { } saved)
                    Include(saved, id);
                else
                {
                    offers.Clear();
                    customs.Clear();
                    ratings.Clear();
                    break;
                }
            }
            if (offers.Count == 0 && catalog is not null)
            {
                foreach (var source in CustomSongs.GetRatingSources())
                {
                    if (source is null || !QuickplayRatings.PlayableInTour(source, allowed, difficulty)
                        || CustomSongs.IsHiddenCopy(source.Id))
                        continue;
                    if (catalog[source.Id] is { } song)
                        Include(song, source.Id);
                }
            }
            if (customs.Count == 0)
                return;
            var entries = stock._songList.Concat(customs).ToArray();
            var pool = new SongContainer { _songList = new Il2CppReferenceArray<SongEntry>(entries) };
            selection = new Selection(stock.Pointer, pool, ratings);
            Log.LogDebug($"Included {customs.Count} custom songs in the {difficulty} Tour selection.");
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not include custom Tour songs: {error.Message}");
        }
    }

    // Tour asks for Expert to weight each part, even on Easy. Read the same
    // highest authored tier as Quickplay without changing the playable chart.
    private static ulong UseChartedIntensity(IntPtr song, Instrument part, Difficulty tier, IntPtr method)
    {
        if (tier == Difficulty.Expert && selection is { } current
            && current.RatingOverrides.TryGetValue((song, part), out var fallback))
        {
            if (!fallback.HasValue)
                return 0;
            tier = fallback.Value;
        }
        return originalRead(song, part, tier, method);
    }

    private static bool Enumerate(SongContainer __instance,
        ref Il2CppSystem.Collections.Generic.IEnumerator<SongEntry> __result)
    {
        if (selection is not { } current || current.Stock != __instance.Pointer)
            return true;
        __result = current.Songs.GetEnumerator();
        return false;
    }

    private static Exception EndList(Selection __state, Exception __exception)
    {
        selection = __state;
        return __exception;
    }

    // The chart arrives asynchronously after Initialize. Both the selected
    // and unselected views receive it, and neither keeps its own song ID.
    private static void BindCard(SongSelectionItemView __instance, SongEntry __0)
    {
        CustomCards.Remove(__instance.Pointer);
        if (TourSongs.Allows(GlobalVariables.Tour) && __0?.Id is { } id && CustomSongs.IsCustomSong(id))
            CustomCards[__instance.Pointer] = id;
    }

    private static bool ShowPartCounts(SongSelectionItemView __instance, Chart __0)
    {
        // A fast choice can destroy all three cards while a chart is loading.
        // Neither the stock layout nor the custom labels can update a dead view.
        if (!__instance || !__instance._flexLayout)
            return false;
        if (__0 is null || !CustomCards.TryGetValue(__instance.Pointer, out var id)
            || !TourSongs.Allows(GlobalVariables.Tour))
            return true;
        var difficulty = GlobalVariables.Tour.Difficulty;
        var parts = GlobalVariables.Campaign.Config._allowedInstruments;
        if (parts.All(part => CustomSongs.HasCustomDifficulty(id, part, difficulty)))
            return true;

        // Stock assumes every configured track exists. Use the same note
        // groups, localisation and layout, leaving absent tracks unqueried.
        var titles = __instance._notesTitles;
        var values = __instance._notesValues;
        for (var i = 0; i < parts.Length && i < titles.Length && i < values.Length; i++)
        {
            var part = parts[i];
            var name = new Il2CppSystem.ValueTuple<string, Il2CppSystem.Object>("instrument", Localize.ToLocalizedName(part));
            titles[i].text = Localize.KeyTemplate("Campaign.TimelineMenu.SongSelection.Notes", name);
            var count = !CustomSongs.HasCustomDifficulty(id, part, difficulty) ? null : part switch
            {
                Instrument.FiveFretGuitar => __0.FiveFretGuitar?[difficulty]?.Notes?.Length,
                Instrument.FiveFretRhythm => __0.FiveFretRhythm?[difficulty]?.Notes?.Length,
                Instrument.FourLaneDrums or Instrument.ProDrums => __0.FourLaneDrums?[difficulty]?.Count,
                _ => null
            };
            values[i].text = count is { } notes ? Localize.Number(notes, 0, true) : "—";
        }
        __instance._flexLayout.RefreshRootLayoutImmediate();
        return false;
    }

    // The stock menu creates one button per configured instrument without
    // checking the song. Filter only while it constructs this song's buttons.
    private static void BeginInstruments(SongEntry __0, out Instruments __state)
    {
        __state = null;
        var tour = GlobalVariables.Tour;
        var id = __0?.Id;
        if (!TourSongs.Allows(tour) || !CustomSongs.IsCustomSong(id))
            return;
        var config = GlobalVariables.Campaign.Config;
        var allowed = config._allowedInstruments;
        var playable = allowed.Where(part => CustomSongs.HasCustomDifficulty(id, part, tour.Difficulty)).ToArray();
        if (playable.Length == allowed.Length)
            return;
        __state = new Instruments(config, allowed);
        config._allowedInstruments = new Il2CppStructArray<Instrument>(playable);
    }

    private static Exception EndInstruments(Instruments __state, Exception __exception)
    {
        if (__state is not null)
            __state.Config._allowedInstruments = __state.Allowed;
        return __exception;
    }

    private static bool CanChoose(SongSelectionSubMenu __instance, Instrument __0)
    {
        var id = __instance._selectedSong?.Id;
        if (!CustomSongs.IsCustomSong(id))
            return true;
        var tour = GlobalVariables.Tour;
        return TourSongs.Allows(tour) && CustomSongs.HasCustomDifficulty(id, __0, tour.Difficulty);
    }
}
