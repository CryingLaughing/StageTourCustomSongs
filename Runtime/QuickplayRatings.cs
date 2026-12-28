using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient;
using RebirthClient.Common;
using RebirthClient.Common.Loading;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Parsing.Drums;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Parsing.Vocals;
using RebirthCommon.Song;
using UnityEngine;
using UnityEngine.SceneManagement;
using RatingChart = StageTourCustomSongs.CustomSongs.RatingChart;
using CompiledChart = RebirthCommon.Parsing.Chart;
using InstrumentSet = Il2CppSystem.Collections.Generic.HashSet<RebirthCommon.Info.Instrument>;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace StageTourCustomSongs;

internal static partial class QuickplayRatings
{
    internal enum RatingState { Unsupported, Pending, Calculated, Unavailable }

    internal sealed record Source(string Id, string ChartPath, long Length, long Modified, string ManifestHash,
        byte Lead, byte Groove, byte Drums, byte ProDrums, bool EstimateVocals, int SongLengthMs)
    {
        internal bool HasGuitar => (Lead | Groove) != 0;
        internal byte DrumMask => (byte)(Drums | ProDrums);

        internal byte Mask(Instrument instrument) => instrument switch
        {
            Instrument.FiveFretGuitar => Lead,
            Instrument.FiveFretRhythm => Groove,
            Instrument.FourLaneDrums => Drums,
            Instrument.ProDrums => ProDrums,
            Instrument.Vocals when EstimateVocals => (1 << DifficultyCount) - 1,
            _ => 0
        };
    }

    private const int GuitarCacheVersion = 2;
    private const int DrumCacheVersion = 1;
    private const int DifficultyCount = 4;
    private const int GuitarSlotCount = DifficultyCount * 2;
    private const int NativeSlotCount = GuitarSlotCount + DifficultyCount;
    // One managed estimate is shared by all four vocal tiers.
    private const int VocalSlot = NativeSlotCount;
    private const int SlotCount = NativeSlotCount + 1;
    private const int RatingFields = 6;
    private const int CacheFileLimit = 16_384;
    private const float BackgroundIdleDelay = 0.4f;
    private static readonly long SelectionBudgetTicks = Stopwatch.Frequency / 2000; // 0.5 ms
    private static readonly Difficulty[] Difficulties = { Difficulty.Expert, Difficulty.Hard, Difficulty.Medium, Difficulty.Easy };
    private static readonly string[] GuitarFields = { "Rating", "Density", "Peak", "Strumming", "Tapping", "Chording" };
    private static readonly string[] DrumFields = { "Rating", "Density", "Peak", "Beat", "Fills", "Kicks" };
    private static readonly string[] VocalFields = { "Rating", "Density", "Peak", "Pitch", "Breath", "Talkie" };
    private static readonly ConcurrentDictionary<string, CompletedRating> Completed = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Source> Failed = new(StringComparer.Ordinal);
    private static readonly Queue<Source> CatchUp = new();
    private static volatile ConcurrentQueue<CompletedRating> tourCache;
    private static bool mixedTourQueue;
    private static bool initialLoad = true;

    private static ManualLogSource log;
    private static string gameRoot;
    private static string cacheRoot;
    private static Task<string> buildKey;
    private static MusicLibrary view;
    private static Source priority;
    private static int selectionFrame;
    private static float backgroundAt;
    private static IntPtr currentCatalog;
    private static Task<PreparedRating> pendingRead;
    private static Source reading;
    private static RatingJob activeJob;
    private static IntPtr compiledLoader;
    private static RatingLayout layout;
    private static bool sortDirty;
    private static INativeDetour sortDetour;
    private static INativeDetour drumDetailsDetour;
    private static NativeSongRating originalSongRating;
    private static NativeChartValues originalChartValues;
    private static readonly NativeSongRating SongSortCallback = ReadSortRating;
    private static readonly NativeChartValues DrumDetailsFallback = ReadDrumDetails;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NativeSongRating(IntPtr result, IntPtr entry, Instrument instrument, IntPtr method);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NativeChartValues(IntPtr result, IntPtr instance, IntPtr method);

    internal static void Install(Harmony patches, string installedGame, string dataRoot, ManualLogSource logger)
    {
        log = logger;
        layout = new RatingLayout();
        compiledLoader = IL2CPP.il2cpp_class_get_method_from_name(Il2CppClassPointerStore<CompiledChart>.NativeClassPtr,
            nameof(CompiledChart.LoadCompiled), 3);
        if (compiledLoader == IntPtr.Zero || Marshal.ReadIntPtr(compiledLoader) == IntPtr.Zero)
            throw new MissingMethodException(nameof(CompiledChart.LoadCompiled));

        BeginRestore(installedGame, dataRoot);
        Patch(patches, "OnEnable", nameof(ViewOpened));
        Patch(patches, "OnDisable", nameof(ViewClosed));
        Patch(patches, nameof(MusicLibrary.SongEntrySelected), nameof(SongSelected));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.RefreshSongList)),
            prefix: new HarmonyMethod(typeof(QuickplayRatings), nameof(PrepareRatingSort)) { priority = Priority.First });
        patches.Patch(AccessTools.DeclaredMethod(typeof(SortingAndFilteringMenu), nameof(SortingAndFilteringMenu.ShowFilters)),
            prefix: new HarmonyMethod(typeof(QuickplayRatings), nameof(PrepareRatingFilter)) { priority = Priority.First });
        try
        {
            if (ValueSize<Il2CppSystem.Nullable<double>>() != 16
                || ValueOffset<Il2CppSystem.Nullable<double>>("hasValue") != 0
                || ValueOffset<Il2CppSystem.Nullable<double>>("value") != 8)
                throw new InvalidOperationException("The game's sort rating layout is unsupported.");
            sortDetour = INativeDetour.CreateAndApply(NativeAddress<SongEntry>("get_Item", 1),
                SongSortCallback, out originalSongRating);
        }
        catch (Exception error)
        {
            log.LogWarning($"Custom intensity sorting may be incomplete: {error.Message}");
        }
        if (layout.SupportsDrums)
        {
            try
            {
                if (ValueSize<ChartValues>() != RatingFields * sizeof(float))
                    throw new InvalidOperationException("The game's detailed rating layout is unsupported.");
                drumDetailsDetour = INativeDetour.CreateAndApply(NativeAddress<IntensitiesExpandedDisplay>("GetDifficultyChartValues", 0),
                    DrumDetailsFallback, out originalChartValues);
            }
            catch (Exception error)
            {
                log.LogWarning($"The shared intensity panel cannot show regular drum ratings: {error.Message}");
            }
        }
    }

    private static IntPtr NativeAddress<T>(string name, int count)
    {
        var type = Il2CppClassPointerStore<T>.NativeClassPtr;
        var method = type == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_method_from_name(type, name, count);
        var address = method == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(method);
        return address != IntPtr.Zero ? address : throw new MissingMethodException(typeof(T).FullName, name);
    }

    private static IntPtr ReadSortRating(IntPtr result, IntPtr entry, Instrument instrument, IntPtr method)
    {
        if (result != IntPtr.Zero && entry != IntPtr.Zero && CustomSongs.IsMergingRatingCatalog
            && instrument is Instrument.FiveFretGuitar or Instrument.FiveFretRhythm or Instrument.FourLaneDrums or Instrument.ProDrums or Instrument.Vocals)
        {
            try
            {
                if (CustomSongs.GetSortingSource(entry) is { } source)
                {
                    if (instrument == Instrument.ProDrums && source.ProDrums == 0)
                        instrument = Instrument.FourLaneDrums;
                    var tier = HighestTier(source.Mask(instrument));
                    if (tier >= 0)
                    {
                        // Nullable<double> is returned through a 16-byte Win64 buffer.
                        // A pending or unavailable score has no numeric filter membership.
                        Marshal.WriteInt64(result, 0);
                        Marshal.WriteInt64(result, 8, 0);
                        if (Completed.TryGetValue(source.Id, out var rating) && rating.Source == source
                            && rating.Values[RatingSlot(instrument, tier)] is { } score)
                        {
                            Marshal.WriteInt64(result, 8, BitConverter.DoubleToInt64Bits(score[0]));
                            Marshal.WriteByte(result, 1);
                        }
                        return result;
                    }
                }
            }
            catch (Exception error) { log.LogDebug($"Could not resolve the custom sort rating: {error.Message}"); }
        }
        return originalSongRating(result, entry, instrument, method);
    }

    private static IntPtr ReadDrumDetails(IntPtr result, IntPtr instance, IntPtr method)
    {
        if (result != IntPtr.Zero && instance != IntPtr.Zero)
        {
            try
            {
                var panel = new IntensitiesExpandedDisplay(instance);
                var instrument = panel._currentInstrument;
                if (IsDrum(instrument) && panel._cachedEntry?.Id is { } id
                    && QuickplayInstruments.ResolveDisplayedDrums(id, instrument) == Instrument.FourLaneDrums
                    && FindRating(id, Instrument.FourLaneDrums, panel._currentDifficulty) is { } values)
                {
                    // The shared native details tab is Pro-only internally. Supply the regular chart's
                    // real metrics to its display buffer while leaving instrument availability intact.
                    Marshal.Copy(values, 0, result, values.Length);
                    return result;
                }
            }
            catch (Exception error) { log.LogDebug($"Could not show a regular drum rating: {error.Message}"); }
        }
        return originalChartValues(result, instance, method);
    }

    private static void Patch(Harmony patches, string target, string postfix)
        => patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), target)
                ?? throw new MissingMethodException(typeof(MusicLibrary).FullName, target),
            postfix: new HarmonyMethod(typeof(QuickplayRatings), postfix));

    internal static void Disable()
    {
        sortDetour?.Dispose();
        sortDetour = null;
        drumDetailsDetour?.Dispose();
        drumDetailsDetour = null;
        CloseActiveChart();
        DropPendingRead();
        view = null;
        priority = null;
        CatchUp.Clear();
        tourCache = null;
        layout = null;
    }

    internal static byte AuthoredMask(JsonObject entry, string part)
    {
        if (entry["Difficulty"]?[part] is not JsonObject tiers)
            return 0;
        byte mask = 0;
        for (var index = 0; index < Difficulties.Length; index++)
            if (tiers[Difficulties[index].ToString()] is JsonObject)
                mask |= (byte)(1 << index);
        return mask;
    }

    internal static RatingState GetState(string id, Instrument instrument, Difficulty difficulty)
    {
        var source = CustomSongs.GetRatingSource(id);
        var tier = Array.IndexOf(Difficulties, difficulty);
        if (source is null || tier < 0 || (source.Mask(instrument) & (1 << tier)) == 0)
            return RatingState.Unsupported;
        if (Completed.TryGetValue(id, out var complete) && complete.Source == source)
        {
            var slot = RatingSlot(instrument, tier);
            return complete.Values[slot] is null ? RatingState.Unavailable : RatingState.Calculated;
        }
        return layout is null || (IsDrum(instrument) && !layout.SupportsDrums)
            || (instrument == Instrument.Vocals && !layout.SupportsVocals)
            || (Failed.TryGetValue(id, out var failed) && failed == source)
            ? RatingState.Unavailable : RatingState.Pending;
    }

    private static int HighestTier(byte mask)
    {
        for (var index = 0; index < Difficulties.Length; index++)
            if ((mask & (1 << index)) != 0)
                return index;
        return -1;
    }

    internal static Difficulty? GetDisplayDifficulty(string id, Instrument instrument)
    {
        var tier = HighestTier(CustomSongs.GetRatingSource(id)?.Mask(instrument) ?? 0);
        return tier < 0 ? null : Difficulties[tier];
    }

    internal static bool TryGetRating(string id, Instrument instrument, Difficulty difficulty, out float rating)
    {
        var values = FindRating(id, instrument, difficulty);
        rating = values is null ? 0 : values[0];
        return values is not null;
    }

    internal static bool PlayableInTour(Source source, Instrument[] allowed, Difficulty difficulty)
    {
        var tier = Array.IndexOf(Difficulties, difficulty);
        if (tier < 0) return false;
        foreach (var part in allowed)
            if ((source.Mask(part) & (1 << tier)) != 0)
                return true;
        return false;
    }

    private static float[] FindRating(string id, Instrument instrument, Difficulty difficulty)
    {
        var source = CustomSongs.GetRatingSource(id);
        var tier = Array.IndexOf(Difficulties, difficulty);
        if (source is null || tier < 0 || (source.Mask(instrument) & (1 << tier)) == 0
            || !Completed.TryGetValue(id, out var complete) || complete.Source != source)
            return null;
        return complete.Values[RatingSlot(instrument, tier)];
    }

    internal static void ApplyCachedManifest(Source source, JsonObject entry)
    {
        if (!Completed.TryGetValue(source.Id, out var complete) || complete.Source != source)
        {
            if (layout is null || !Restore(source, out var values))
                return;
            complete = new CompletedRating(source, values);
            Completed[source.Id] = complete;
        }
        // The sorter can read our values directly. Avoid serializing hundreds of
        // thousands of floats only to have the game immediately parse them.
        if (sortDetour is not null)
            return;
        ApplyPart(entry, "LeadGuitar", complete.Values, 0, GuitarFields);
        ApplyPart(entry, "RhythmGuitar", complete.Values, DifficultyCount, GuitarFields);
        ApplyPart(entry, "Drums", complete.Values, GuitarSlotCount, DrumFields);
        ApplyPart(entry, "ProDrums", complete.Values, GuitarSlotCount, DrumFields);
        if (source.EstimateVocals && complete.Values[VocalSlot] is { } score
            && entry["Difficulty"]?["Vocals"] is JsonObject vocals)
            for (var field = 0; field < VocalFields.Length; field++)
                vocals[VocalFields[field]] = score[field];
    }

    internal static void ApplyRestoredRatings(SongContainer catalog, IEnumerable<Source> sources)
    {
        if (layout is null || sortDetour is null || Completed.IsEmpty)
            return;
        foreach (var source in sources)
        {
            if (!Completed.TryGetValue(source.Id, out var rating) || rating.Source != source)
                continue;
            try
            {
                if (catalog[source.Id] is { } entry)
                    layout.Write(entry, source, rating.Values);
            }
            catch (Exception error)
            {
                Completed.TryRemove(source.Id, out _);
                log.LogDebug($"Could not apply a saved song rating: {error.Message}");
            }
        }
    }

    private static void ApplyPart(JsonObject entry, string part, float[][] values, int first, string[] fields)
    {
        if (entry["Difficulty"]?[part] is not JsonObject tiers)
            return;
        for (var index = 0; index < DifficultyCount; index++)
        {
            var score = values[first + index];
            if (score is null || tiers[Difficulties[index].ToString()] is not JsonObject target)
                continue;
            for (var field = 0; field < fields.Length; field++)
                target[fields[field]] = score[field];
        }
    }

    private static bool IsDrum(Instrument instrument) => instrument is Instrument.FourLaneDrums or Instrument.ProDrums;

    private static int RatingSlot(Instrument instrument, int tier) => instrument switch
    {
        Instrument.FiveFretRhythm => DifficultyCount + tier,
        Instrument.FourLaneDrums or Instrument.ProDrums => GuitarSlotCount + tier,
        Instrument.Vocals => VocalSlot,
        _ => tier,
    };

    private static void ViewOpened(MusicLibrary __instance) => view = __instance;

    private static void ViewClosed(MusicLibrary __instance)
    {
        if (view != __instance)
            return;
        CloseActiveChart();
        view = null;
        priority = null;
    }

    private static void SongSelected(MusicLibrary __instance, SongEntry __0)
    {
        if (view != __instance)
            return;
        priority = CustomSongs.GetRatingSource(__0?.Id);
        selectionFrame = Time.frameCount;
        backgroundAt = Time.realtimeSinceStartup + BackgroundIdleDelay;
    }

    internal static void Update()
    {
        var start = Stopwatch.GetTimestamp();
        try { UpdateQueue(); }
        finally { lastWorkTicks = Stopwatch.GetTimestamp() - start; }
    }

    private static void UpdateQueue()
    {
        if (layout is null)
            return;
        if (LibraryMenu.IsScanBlockingSettings)
        {
            // Settings advances committed packages using the same calculators.
            // Keep the old catalog alone while files may be replaced.
            CloseActiveChart();
            DropPendingRead();
            tourCache = null;
            return;
        }
        var tour = !view && TourSongs.PrepareRatings
            && SceneManager.GetSceneByBuildIndex((int)SceneIndex.Campaign).isLoaded
            && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Gameplay).isLoaded;
        // Initialise the game's chart reader and calculators during the initial
        // loading screen. Never run this work in gameplay or a later venue load.
        var warm = initialLoad && !tour && !view && CustomSongs.LocalQuickplayCatalog is not null
            && GlobalVariables.LoadingManager is { IsLoading: true }
            && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Gameplay).isLoaded;
        if (initialLoad && (view || tour || (currentCatalog != IntPtr.Zero && !warm)))
            initialLoad = false;
        // Existing installations can catch up at the menu without another scan.
        var idle = !view && !warm && !tour && CustomSongs.LocalQuickplayCatalog is { } previous
            && (currentCatalog != previous.Pointer || !auditFinished || CatchUp.Count != 0 || activeJob is not null || pendingRead is not null)
            && LibraryMenu.IsMenuScene();
        if (!tour && !warm && !idle && !view)
        {
            tourCache = null;
            if (activeJob is not null)
                CloseActiveChart();
            return;
        }
        if (!tour && !warm && !idle && (!view._page || !view._page.IsCurrentPage || !CustomSongs.IsOnLocalSongLibrary))
            return;
        var catalog = CustomSongs.LocalQuickplayCatalog;
        if (catalog is null)
            return;
        if (currentCatalog != catalog.Pointer)
        {
            currentCatalog = catalog.Pointer;
            sortDirty = false;
            mixedTourQueue = false;
            tourCache = null;
            BeginAudit();
            // Avoid favouring the start of the alphabet when the first draw
            // arrives before the calculator has finished the library.
            if (warm || idle)
                MixQueue(warm);
        }

        try
        {
            // Never read through a string of rows crossed during a fast scroll.
            if (view && Time.frameCount - selectionFrame <= 1)
                return;
            var start = Stopwatch.GetTimestamp();
            if (tour)
                RestoreTourRatings();
            var quiet = view && Time.realtimeSinceStartup >= backgroundAt
                && view._sortingAndFilteringMenu?._filterListMenu?.activeInHierarchy != true;
            var budget = MenuBudget(idle ? 6 : quiet ? 3 : 1);
            while (Stopwatch.GetTimestamp() - start < budget && ProcessStep(tour || warm || idle || quiet)) { }
            if (!auditFinished && CatchUp.Count == 0 && activeJob is null && pendingRead is null)
                CheckAudit();
        }
        catch (Exception error)
        {
            var failed = activeJob?.Prepared.Source ?? reading;
            CloseActiveChart();
            DropPendingRead();
            if (failed is not null)
                Defer(failed, error.Message);
            else
                log.LogWarning($"Intensity rating update failed: {error.Message}");
        }
    }

    private static void MixQueue(bool loading = false)
    {
        // The first gig can be drawn before a large library finishes rating.
        // Spread that work across the library without consuming the Tour RNG.
        if (!mixedTourQueue)
        {
            var sources = CatchUp.ToArray();
            Shuffle(sources);
            CatchUp.Clear();
            // One native call on a long medley can exceed a frame. Give the
            // largest imports first use of the opening load, without waiting
            // for them or changing the order of ordinary Tour catch-up.
            const int largeChart = 256 * 1024;
            if (loading)
                foreach (var source in sources)
                    if (source.Length >= largeChart)
                        CatchUp.Enqueue(source);
            foreach (var source in sources)
                if (!loading || source.Length < largeChart)
                    CatchUp.Enqueue(source);
            mixedTourQueue = true;
        }
    }

    // A direct launch into Tour has no selected Quickplay row to prioritise.
    // Restore existing ratings together, leaving new charts to the ordinary
    // frame-budgeted calculator. The worker never touches an IL2CPP object.
    private static void RestoreTourRatings()
    {
        MixQueue();
        if (CatchUp.Count == 0)
            return;
        if (tourCache is null)
        {
            var ready = tourCache = new ConcurrentQueue<CompletedRating>();
            var version = buildKey ??= Task.Run(OpenIndex);
            var drums = layout.SupportsDrums;
            var vocals = layout.SupportsVocals;
            _ = Task.Run(() => ReadTourCache(ready, version, drums, vocals));
        }

        var start = Stopwatch.GetTimestamp();
        while (tourCache.TryDequeue(out var result))
        {
            try
            {
                if (NeedsRating(result.Source))
                    Publish(result.Source, result.Values);
            }
            catch (Exception error)
            {
                log.LogDebug($"Could not restore a cached Tour rating: {error.Message}");
            }
            if (Stopwatch.GetTimestamp() - start >= SelectionBudgetTicks)
                break;
        }
    }

    private static void Shuffle<T>(T[] items)
    {
        for (var i = items.Length - 1; i > 0; --i)
        {
            var j = System.Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static async Task ReadTourCache(ConcurrentQueue<CompletedRating> ready, Task<string> version, bool drums, bool vocals)
    {
        try
        {
            var build = await version.ConfigureAwait(false);
            using var file = File.OpenRead(Path.Combine(CustomSongs.DataRoot, "Song Import Cache.json"));
            using var index = JsonDocument.Parse(file);
            var records = index.RootElement.GetProperty("sources").EnumerateObject().ToArray();
            Shuffle(records);
            foreach (var item in records)
            {
                if (ready != tourCache)
                    return;
                if (!item.Value.TryGetProperty("id", out var id)
                    || !item.Value.TryGetProperty("hashes", out var hashes)
                    || !hashes.TryGetProperty("chart.stsg", out var hash)
                    || hash.GetString() is not { Length: 64 } digest
                    || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                    continue;
                var source = CustomSongs.GetRatingSource(id.GetString());
                if (source is null || !NeedsRating(source) || CustomSongs.IsHiddenCopy(source.Id)
                    || (!source.HasGuitar && (!drums || source.DrumMask == 0)))
                    continue;
                // The index is only a hint. Prepare validates the actual
                // chart digest and cache contents exactly as Quickplay does.
                digest = digest.ToUpperInvariant();
                if (Restore(source, out var restoredValues))
                {
                    ready.Enqueue(new CompletedRating(source, restoredValues));
                    continue;
                }
                if (source.HasGuitar && !File.Exists(GuitarPath(source, build, digest))
                    || drums && source.DrumMask != 0 && !File.Exists(DrumPath(source, build, digest)))
                    continue;
                try
                {
                    var prepared = Prepare(source, build, drums, vocals);
                    using var chart = prepared.Chart;
                    if (chart is null)
                        ready.Enqueue(new CompletedRating(source, prepared.Values));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // A stale hint must not stop the remaining cache reads.
                }
            }
        }
        catch (Exception error)
        {
            log.LogDebug($"Could not pre-load cached Tour ratings: {error.Message}");
        }
    }

    // Advance one step at a time. A pending read, a new selection or an empty
    // queue immediately yields the frame. Unity work stays on the main thread.
    private static bool ProcessStep(bool tour)
    {
        if (activeJob is { } previous && previous.Prepared.Source != priority)
        {
            // Interrupted songs remain in the queue until they finish or fail.
            if (NeedsRating(priority))
                CloseActiveChart();
            else if (!tour && Time.realtimeSinceStartup < backgroundAt)
                return false;
        }

        if (activeJob is { } job)
        {
            if (CustomSongs.GetRatingSource(job.Prepared.Source.Id) != job.Prepared.Source)
            {
                CloseActiveChart();
                return false;
            }
            if (!job.Step())
                return tour || job.Prepared.Source == priority;
            var prepared = job.Prepared;
            CloseActiveChart();
            Publish(prepared.Source, prepared.Values);
            return tour;
        }

        if (pendingRead is { } reader)
        {
            if (!reader.IsCompleted)
                return false;
            if (buildKey.IsFaulted)
            {
                var error = reader.Exception;
                Disable();
                log.LogWarning($"Native custom chart ratings are unavailable: {error?.GetBaseException().Message}");
                return false;
            }
            var prepared = reader.GetAwaiter().GetResult();
            // Until the job takes ownership, DropPendingRead handles errors and stale sources.
            if (CustomSongs.GetRatingSource(prepared.Source.Id) != prepared.Source)
            {
                DropPendingRead();
                return false;
            }
            if (prepared.Chart is not null)
                activeJob = new RatingJob(prepared);
            pendingRead = null;
            reading = null;
            if (prepared.Chart is null)
                Publish(prepared.Source, prepared.Values);
            return tour || prepared.Source == priority;
        }

        var next = NeedsRating(priority) ? priority : null;
        if (next is null && !tour && Time.realtimeSinceStartup < backgroundAt)
            return false;
        while (next is null && CatchUp.TryPeek(out var candidate))
        {
            if (NeedsRating(candidate))
                next = candidate;
            else
                CatchUp.Dequeue();
        }
        if (next is null)
            return false;

        buildKey ??= Task.Run(OpenIndex);
        reading = next;
        pendingRead = PrepareAsync(next, buildKey, layout.SupportsDrums, layout.SupportsVocals);
        return false;
    }

    private static bool HasSupportedPart(Source source) => source is not null
        && (source.HasGuitar || (source.DrumMask != 0 && layout is { SupportsDrums: true })
            || (source.EstimateVocals && layout is { SupportsVocals: true }));

    private static bool NeedsRating(Source source) => HasSupportedPart(source)
        && CustomSongs.GetRatingSource(source.Id) == source
        && (!Completed.TryGetValue(source.Id, out var complete) || complete.Source != source)
        && (!Failed.TryGetValue(source.Id, out var failed) || failed != source);

    private static void PrepareRatingSort(MusicLibrary __instance)
    {
        if (SongList.Sort is SongAttribute.FiveFretGuitar or SongAttribute.FiveFretRhythm or SongAttribute.Drums or SongAttribute.Vocals
            && __instance._sortingAndFilteringMenu?._filterListMenu?.activeInHierarchy != true)
            RefreshIndex(__instance);
    }

    private static void PrepareRatingFilter(SortingAndFilteringMenu __instance, FilterButton __0)
    {
        if (__0 && __0.FilterType is SongFilterType.FiveFretGuitar or SongFilterType.FiveFretRhythm or SongFilterType.Drums or SongFilterType.Vocals)
            RefreshIndex(__instance._musicLibrary);
    }

    private static void RefreshIndex(MusicLibrary library)
    {
        if (!sortDirty || !view || library != view || !CustomSongs.IsOnLocalSongLibrary
            || CustomSongs.LocalQuickplayCatalog?.Pointer != currentCatalog
            || QuickplayCatalog.CurrentSourceFilter is QuickplayCatalog.SourceFilter.Official or QuickplayCatalog.SourceFilter.None)
            return;

        // Refresh only at an explicit sort/filter boundary. A new rating must
        // never move the selected row or change the options under the cursor.
        sortDirty = false;
        try
        {
            CustomSongs.RebuildRatingCatalog();
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not refresh the custom intensity order: {error.Message}");
        }
    }

    private static string BuildKey()
    {
        var assembly = Path.Combine(gameRoot, "GameAssembly.dll");
        var metadata = Path.Combine(gameRoot, "StageTour_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        using var sha = SHA256.Create();
        using var game = File.OpenRead(assembly);
        using var symbols = File.OpenRead(metadata);
        return Convert.ToHexString(SHA256.HashData(sha.ComputeHash(game).Concat(sha.ComputeHash(symbols)).ToArray()));
    }

    private static async Task<PreparedRating> PrepareAsync(Source source, Task<string> version, bool supportsDrums, bool supportsVocals)
    {
        var build = await version.ConfigureAwait(false);
        return await Task.Run(() => Prepare(source, build, supportsDrums, supportsVocals)).ConfigureAwait(false);
    }

    private static string GuitarPath(Source source, string build, string digest)
        => Path.Combine(cacheRoot, $"{GuitarCacheVersion}-{build}", $"{digest}-{source.Lead:X2}{source.Groove:X2}.json");

    private static string DrumPath(Source source, string build, string digest)
        => Path.Combine(cacheRoot, $"drums-{DrumCacheVersion}-{build}", $"{digest}-{source.DrumMask:X2}.json");

    private static PreparedRating Prepare(Source source, string build, bool supportsDrums, bool supportsVocals)
    {
        var file = new FileInfo(source.ChartPath);
        if (file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.Modified)
            throw new InvalidDataException("The cached chart changed. Scan the song folders again.");
        if (Restore(source, out var snapshot))
            return new PreparedRating(source, false, false, null, snapshot);
        var chart = RatingChart.Read(source.ChartPath, source.Length);
        try
        {
            file.Refresh();
            if (file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.Modified)
                throw new InvalidDataException("The cached chart changed while it was being read.");
            var prepared = PrepareBytes(source, build, supportsDrums, supportsVocals, chart);
            if (prepared.Chart is not null)
                chart = null; // The pending result now owns the chart.
            return prepared;
        }
        finally { chart?.Dispose(); }
    }

    private static PreparedRating PrepareBytes(Source source, string build, bool supportsDrums, bool supportsVocals,
        RatingChart chart)
    {
        // A newly committed package is already in memory. Only older installations
        // need to look for the legacy per-chart guitar and drum caches.
        var digest = build is not null && (source.HasGuitar || (supportsDrums && source.DrumMask != 0))
            ? Convert.ToHexString(SHA256.HashData(chart.Data)) : null;
        var values = new float[SlotCount][];
        if (supportsVocals && source.EstimateVocals)
        {
            // The rating worker already owns these chart bytes. Reusing them is cheaper
            // than a second disk lookup. Completed retains the result across menu visits.
            var vocals = VocalIntensity.Calculate(chart.Payload, source.SongLengthMs);
            if (Valid(vocals))
                values[VocalSlot] = vocals;
        }
        var guitar = source.HasGuitar && (digest is null
            || !ReadCacheInto(GuitarPath(source, build, digest), source, values, 0, GuitarSlotCount));
        var drums = supportsDrums && source.DrumMask != 0 && (digest is null
            || !ReadCacheInto(DrumPath(source, build, digest), source, values, GuitarSlotCount, DifficultyCount));
        return new PreparedRating(source, guitar, drums, guitar || drums ? chart : null, values);
    }

    private static bool ReadCacheInto(string path, Source source, float[][] destination, int first, int count)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > CacheFileLimit)
                return false;
            var values = JsonSerializer.Deserialize<float[][]>(File.ReadAllBytes(path));
            if (values?.Length != count)
                return false;
            for (var slot = 0; slot < values.Length; slot++)
            {
                if (HasSlot(source, first + slot) ? !Valid(values[slot]) : values[slot] is not null)
                    return false;
            }
            Array.Copy(values, 0, destination, first, count);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool HasSlot(Source source, int slot)
    {
        var mask = slot < DifficultyCount ? source.Lead : slot < GuitarSlotCount ? source.Groove : source.DrumMask;
        return (mask & (1 << (slot % DifficultyCount))) != 0;
    }

    private static bool Valid(float[] values) => values?.Length == RatingFields
        && values[0] >= 0 && values.All(float.IsFinite);

    private static unsafe CompiledChart LoadChart(PreparedRating prepared)
    {
        var instruments = new InstrumentSet();
        if (prepared.MissingGuitar && prepared.Source.Lead != 0)
            instruments.Add(Instrument.FiveFretGuitar);
        if (prepared.MissingGuitar && prepared.Source.Groove != 0)
            instruments.Add(Instrument.FiveFretRhythm);
        if (prepared.MissingDrums)
            instruments.Add(Instrument.FourLaneDrums);
        var payload = prepared.Chart.Payload;
        fixed (byte* bytes = payload)
        {
            // The native parser consumes the validated STct section inside the STSG song wrapper.
            var span = new ChartSpan { Pointer = (IntPtr)bytes, Length = payload.Length };
            void** arguments = stackalloc void*[3] { &span, instruments.Pointer.ToPointer(), null };
            var exception = IntPtr.Zero;
            var chart = IL2CPP.il2cpp_runtime_invoke(compiledLoader, IntPtr.Zero, arguments, ref exception);
            GC.KeepAlive(instruments);
            Il2CppException.RaiseExceptionIfNecessary(exception);
            if (chart == IntPtr.Zero)
                throw new InvalidDataException("The game could not read the cached chart.");
            return new CompiledChart(chart);
        }
    }

    private static void Publish(Source source, float[][] values)
    {
        if (CatchUp.TryPeek(out var candidate) && candidate == source)
            CatchUp.Dequeue();
        if (!NeedsRating(source)) return;
        var entry = CustomSongs.LocalQuickplayCatalog?[source.Id];
        var result = new CompletedRating(source, values);
        if (!ValidSnapshot(result))
        {
            Defer(source, "Incomplete or invalid instrument ratings");
            return;
        }
        if (entry is null && !CustomSongs.IsHiddenCopy(source.Id))
        {
            Defer(source, "Missing local catalog entry");
            return;
        }
        try
        {
            if (entry is not null) layout.Write(entry, source, values);
        }
        catch (Exception error)
        {
            Defer(source, error.Message);
            return;
        }
        Completed[source.Id] = result;
        if (!Restore(source, out _))
        {
            auditCalculated++;
            Remember(result);
        }
        auditDone++;
        if (entry is null) return;
        sortDirty |= values.Any(score => score is not null);
        if (view && view._selectedEntry?.Pointer == entry.Pointer)
            QuickplayInstruments.RepaintRatings(view, entry);
    }

    private static void DropPendingRead()
    {
        var reader = pendingRead;
        pendingRead = null;
        reading = null;
        if (reader is not null)
            _ = ReleaseWhenReady(reader);
    }

    // A scan or shutdown may interrupt a worker before it hands its chart to the main thread.
    private static async Task ReleaseWhenReady(Task<PreparedRating> reader)
    {
        PreparedRating prepared;
        try { prepared = await reader.ConfigureAwait(false); }
        catch { return; } // A failed read already released its rental.
        prepared.Chart?.Dispose();
    }

    private static void CloseActiveChart()
    {
        var job = activeJob;
        activeJob = null;
        job?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChartSpan
    {
        internal IntPtr Pointer;
        internal int Length;
    }

    private sealed record CompletedRating(Source Source, float[][] Values);
    private sealed record PreparedRating(Source Source, bool MissingGuitar, bool MissingDrums, RatingChart Chart,
        float[][] Values);

    private sealed class RatingJob : IDisposable
    {
        private int nextSlot;
        internal PreparedRating Prepared { get; }
        internal CompiledChart Chart { get; set; }
        internal RatingJob(PreparedRating prepared) => Prepared = prepared;

        public void Dispose()
        {
            var chart = Chart;
            Chart = null;
            try { chart?.Dispose(); }
            catch (Exception error) { log.LogDebug($"Could not dispose a rated chart: {error.Message}"); }
            finally { Prepared.Chart?.Dispose(); }
        }

        internal bool Step()
        {
            if (Prepared.Chart is null)
                return true;
            if (Chart is null)
            {
                Chart = LoadChart(Prepared);
                return false;
            }
            while (nextSlot < NativeSlotCount && !NeedsSlot(nextSlot))
                nextSlot++;
            if (nextSlot >= NativeSlotCount)
                return true;

            var slot = nextSlot++;
            var tier = Difficulties[slot % DifficultyCount];
            var values = slot < GuitarSlotCount ? RateGuitar(slot, tier) : RateDrums(tier);
            if (Valid(values))
                Prepared.Values[slot] = values;
            return nextSlot == NativeSlotCount;
        }

        private bool NeedsSlot(int slot) => HasSlot(Prepared.Source, slot)
            && (slot < GuitarSlotCount ? Prepared.MissingGuitar : Prepared.MissingDrums);

        private float[] RateGuitar(int slot, Difficulty tier)
        {
            var track = slot < DifficultyCount ? Chart.FiveFretGuitar : Chart.FiveFretRhythm;
            var notes = track?[tier];
            if (notes?.Notes is not { Length: > 0 })
                return null;
            var score = GuitarIntensityRadar.Process(notes);
            return new[] { score.Rating, score.Density, score.Peak, score.Strumming, score.Tapping, score.Chording };
        }

        private float[] RateDrums(Difficulty tier)
        {
            try
            {
                var notes = Chart.FourLaneDrums?[tier];
                var measures = Chart.BeatMap?.Measure;
                if (notes is not { Count: > 0 } || measures is not { Count: > 0 })
                    return null;
                // Match the inputs the native gameplay engine uses for its intensity calculation.
                DrumsIntensityRadar score;
                try
                {
                    score = DrumsIntensityRadar.Process(notes, measures);
                }
                catch (Il2CppException error) when (error.Message.Contains("ArgumentOutOfRangeException", StringComparison.Ordinal))
                {
                    // When hits fall inside the last unfinished bar the native
                    // calculator may ask for one more measure boundary. Only retry
                    // that calculation, on a temporary map ending with this chart.
                    var map = new RebirthCommon.Parsing.BeatMap();
                    try
                    {
                        map.AllBeats.CopyFrom(Chart.BeatMap.AllBeats);
                        var end = Chart._endTime;
                        var line = RebirthCommon.Parsing.BeatlineType.Measure;
                        map.Add(ref end, ref line);
                        map.RefreshCaches();
                        if (map.Measure.Count != measures.Count + 1)
                            throw;
                        score = DrumsIntensityRadar.Process(notes, map.Measure);
                    }
                    finally { map.Dispose(); }
                }
                return new[] { score.Rating, score.Density, score.Peak, score.Beat, score.Fills, score.Kicks };
            }
            catch (Exception error)
            {
                log.LogDebug($"Could not calculate a custom drum rating for {tier}: {error.Message}");
                return null;
            }
        }
    }

    private sealed class RatingLayout
    {
        private readonly PartLayout<GuitarIntensityRadar> guitar;
        private readonly PartLayout<DrumsIntensityRadar> drums;
        private readonly int vocalPresent;
        private readonly int vocalRadar;

        internal bool SupportsDrums => drums is not null;
        internal bool SupportsVocals => vocalRadar != 0;

        internal RatingLayout()
        {
            var entry = FieldOffset<SongEntry>("_difficulties");
            guitar = new PartLayout<GuitarIntensityRadar>(entry, nameof(DifficultyInfo.LeadGuitar),
                nameof(DifficultyInfo.RhythmGuitar), GuitarFields);
            try
            {
                drums = new PartLayout<DrumsIntensityRadar>(entry, nameof(DifficultyInfo.Drums),
                    nameof(DifficultyInfo.ProDrums), DrumFields);
            }
            catch (Exception error)
            {
                log.LogWarning($"Native custom drum ratings are unavailable: {error.Message}");
            }
            try
            {
                // Vocals are a single nullable radar, not a per-difficulty RadarGroup.
                var slot = ValueOffset<DifficultyInfo>(nameof(DifficultyInfo.Vocals));
                var size = ValidateRadar<VocalsIntensityRadar>(VocalFields, out var present, out var radar);
                if (slot < 0 || slot + size > ValueSize<DifficultyInfo>())
                    throw new InvalidOperationException("The game's vocal rating layout is unsupported.");
                vocalPresent = entry + slot + present;
                vocalRadar = entry + slot + radar;
            }
            catch (Exception error)
            {
                log.LogWarning($"Custom vocal intensity estimates are unavailable: {error.Message}");
            }
        }

        internal void Write(SongEntry entry, Source source, float[][] values)
        {
            var pointer = entry.Pointer;
            guitar.Validate(pointer, values, 0, false, source.Lead);
            guitar.Validate(pointer, values, DifficultyCount, true, source.Groove);
            drums?.Validate(pointer, values, GuitarSlotCount, false, source.Drums);
            drums?.Validate(pointer, values, GuitarSlotCount, true, source.ProDrums);
            guitar.Write(pointer, values, 0, false, source.Lead);
            guitar.Write(pointer, values, DifficultyCount, true, source.Groove);
            drums?.Write(pointer, values, GuitarSlotCount, false, source.Drums);
            drums?.Write(pointer, values, GuitarSlotCount, true, source.ProDrums);
            if (values[VocalSlot] is { } vocals)
            {
                if (SupportsVocals && source.EstimateVocals && Marshal.ReadByte(pointer, vocalPresent) != 0)
                    Marshal.Copy(vocals, 0, pointer + vocalRadar, RatingFields);
                else
                    values[VocalSlot] = null;
            }
        }
    }

    private static int ValidateRadar<TRadar>(string[] fields, out int present, out int radar) where TRadar : new()
    {
        present = ValueOffset<Il2CppSystem.Nullable<TRadar>>("hasValue");
        radar = ValueOffset<Il2CppSystem.Nullable<TRadar>>("value");
        var size = ValueSize<Il2CppSystem.Nullable<TRadar>>();
        if (fields.Length != RatingFields || present < 0 || present >= radar || radar + RatingFields * sizeof(float) > size)
            throw new InvalidOperationException("The game's nullable rating layout is unsupported.");
        for (var index = 0; index < fields.Length; index++)
            if (ValueOffset<TRadar>(fields[index]) != index * sizeof(float))
                throw new InvalidOperationException("The game's chart rating fields are unsupported.");
        return size;
    }

    private sealed class PartLayout<TRadar> where TRadar : new()
    {
        private readonly int[] slots = new int[DifficultyCount];
        private readonly int firstPart;
        private readonly int secondPart;
        private readonly int present;
        private readonly int radar;

        internal PartLayout(int entry, string firstName, string secondName, string[] fields)
        {
            var first = ValueOffset<DifficultyInfo>(firstName);
            var second = ValueOffset<DifficultyInfo>(secondName);
            firstPart = entry + first;
            secondPart = entry + second;
            var nullableSize = ValidateRadar<TRadar>(fields, out present, out radar);
            var groupSize = ValueSize<RadarGroup<TRadar>>();
            if (groupSize < nullableSize || first < 0 || second - first < groupSize || second + groupSize > ValueSize<DifficultyInfo>())
                throw new InvalidOperationException("The game's chart rating layout is unsupported.");

            for (var tier = 0; tier < DifficultyCount; tier++)
            {
                var slot = ValueOffset<RadarGroup<TRadar>>(Difficulties[tier].ToString());
                if (slot < 0 || slot + nullableSize > groupSize)
                    throw new InvalidOperationException("The game's rating difficulty layout is unsupported.");
                slots[tier] = slot;
            }
        }

        internal void Validate(IntPtr entry, float[][] values, int firstValue, bool second, byte mask)
        {
            var part = second ? secondPart : firstPart;
            for (var tier = 0; tier < DifficultyCount; tier++)
                if ((mask & (1 << tier)) != 0 && values[firstValue + tier] is not null
                    && Marshal.ReadByte(entry, part + slots[tier] + present) == 0)
                    throw new InvalidDataException("A song rating does not match a published difficulty.");
        }

        internal void Write(IntPtr entry, float[][] values, int firstValue, bool second, byte mask)
        {
            // These six float fields contain no managed references. Leave the nullable and the rest of SongEntry intact.
            var part = second ? secondPart : firstPart;
            for (var tier = 0; tier < DifficultyCount; tier++)
                if ((mask & (1 << tier)) != 0 && values[firstValue + tier] is { } score)
                    Marshal.Copy(score, 0, entry + part + slots[tier] + radar, score.Length);
        }
    }

    private static int ValueSize<T>()
    {
        uint alignment = 0;
        return IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<T>.NativeClassPtr, ref alignment);
    }

    private static int ValueOffset<T>(string name) => FieldOffset<T>(name) - IntPtr.Size * 2;

    private static int FieldOffset<T>(string name)
    {
        var type = Il2CppClassPointerStore<T>.NativeClassPtr;
        var field = type == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_field_from_name(type, name);
        if (field == IntPtr.Zero)
            throw new MissingFieldException(typeof(T).FullName, name);
        return checked((int)IL2CPP.il2cpp_field_get_offset(field));
    }
}

public sealed class QuickplayRatingDriver : MonoBehaviour
{
    public QuickplayRatingDriver(IntPtr pointer) : base(pointer) { }

    private void Update() => QuickplayRatings.Update();

    private void OnApplicationQuit() => QuickplayRatings.Disable();
}
