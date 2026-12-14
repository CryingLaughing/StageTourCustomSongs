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
using RebirthClient.Common.Loading;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Parsing.Drums;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Parsing.Vocals;
using RebirthCommon.Song;
using UnityEngine;
using UnityEngine.SceneManagement;
using CompiledChart = RebirthCommon.Parsing.Chart;
using InstrumentSet = Il2CppSystem.Collections.Generic.HashSet<RebirthCommon.Info.Instrument>;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace StageTourCustomSongs;

internal static class QuickplayRatings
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
    private static INativeDetour drumSortDetour;
    private static INativeDetour drumDetailsDetour;
    private static NativeSongRating originalSongRating;
    private static NativeChartValues originalChartValues;
    private static readonly NativeSongRating DrumSortFallback = ReadSortRating;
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

        gameRoot = installedGame;
        cacheRoot = Path.Combine(dataRoot, "Quickplay Rating Cache");
        Patch(patches, "OnEnable", nameof(ViewOpened));
        Patch(patches, "OnDisable", nameof(ViewClosed));
        Patch(patches, nameof(MusicLibrary.SongEntrySelected), nameof(SongSelected));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.RefreshSongList)),
            prefix: new HarmonyMethod(typeof(QuickplayRatings), nameof(PrepareRatingSort)) { priority = Priority.First });
        if (layout.SupportsDrums)
        {
            try
            {
                // The stock sorter requests Pro Drums. Its Nullable<double> result uses a Win64 return buffer.
                drumSortDetour = INativeDetour.CreateAndApply(NativeAddress<SongEntry>("get_Item", 1),
                    DrumSortFallback, out originalSongRating);
            }
            catch (Exception error)
            {
                log.LogWarning($"Regular drum ratings may be absent from the native intensity sort: {error.Message}");
            }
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
        if (instrument == Instrument.ProDrums && entry != IntPtr.Zero && CustomSongs.IsMergingRatingCatalog)
        {
            try
            {
                if (CustomSongs.UseRegularDrumSortRating(new SongEntry(entry).Id))
                    instrument = Instrument.FourLaneDrums;
            }
            catch (Exception error) { log.LogDebug($"Could not resolve the custom drum sort rating: {error.Message}"); }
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
        drumSortDetour?.Dispose();
        drumSortDetour = null;
        drumDetailsDetour?.Dispose();
        drumDetailsDetour = null;
        CloseActiveChart();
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

    internal static Difficulty? GetDisplayDifficulty(string id, Instrument instrument)
    {
        var mask = CustomSongs.GetRatingSource(id)?.Mask(instrument) ?? 0;
        for (var index = 0; index < Difficulties.Length; index++)
            if ((mask & (1 << index)) != 0)
                return Difficulties[index];
        return null;
    }

    internal static bool TryGetRating(string id, Instrument instrument, Difficulty difficulty, out float rating)
    {
        var values = FindRating(id, instrument, difficulty);
        rating = values is null ? 0 : values[0];
        return values is not null;
    }

    internal static bool RatedForTour(Source source, Instrument[] allowed, Difficulty difficulty)
    {
        // The native selector combines Expert ratings across the allowed
        // instruments, even when the actual Tour is on an easier tier.
        var tier = Array.IndexOf(Difficulties, difficulty);
        if (tier < 0 || !Completed.TryGetValue(source.Id, out var complete) || complete.Source != source)
            return false;
        var playable = false;
        foreach (var part in allowed)
        {
            var mask = source.Mask(part);
            if ((mask & 1) == 0)
                continue;
            if (complete.Values[RatingSlot(part, 0)] is null)
                return false;
            playable |= (mask & (1 << tier)) != 0 && complete.Values[RatingSlot(part, tier)] is not null;
        }
        return playable;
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
        if (layout is null)
            return;
        var tour = !view && TourSongs.PrepareRatings
            && SceneManager.GetSceneByBuildIndex((int)SceneIndex.Campaign).isLoaded
            && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Gameplay).isLoaded;
        if (!tour && !view)
        {
            tourCache = null;
            if (activeJob is not null)
                CloseActiveChart();
            return;
        }
        if (!tour && (!view._page || !view._page.IsCurrentPage || !CustomSongs.IsOnQuickplayLibrary))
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
            CatchUp.Clear();
            foreach (var source in CustomSongs.GetRatingSources())
                if (HasSupportedPart(source))
                    CatchUp.Enqueue(source);
        }

        try
        {
            if (tour)
                RestoreTourRatings();
            ProcessFrame();
        }
        catch (Exception error)
        {
            var failed = activeJob?.Prepared.Source ?? reading;
            CloseActiveChart();
            pendingRead = null;
            reading = null;
            if (failed is not null)
            {
                Failed[failed.Id] = failed;
                log.LogDebug($"Could not calculate a custom chart rating: {error.Message}");
            }
        }
    }

    // A direct launch into Tour has no selected Quickplay row to prioritise.
    // Restore existing ratings together, leaving new charts to the ordinary
    // frame-budgeted calculator. The worker never touches an IL2CPP object.
    private static void RestoreTourRatings()
    {
        // The first gig can be drawn before a large library finishes rating.
        // Spread that work across the library without consuming the Tour RNG.
        if (!mixedTourQueue)
        {
            var sources = CatchUp.ToArray();
            Shuffle(sources);
            CatchUp.Clear();
            foreach (var source in sources)
                CatchUp.Enqueue(source);
            mixedTourQueue = true;
        }
        if (tourCache is null)
        {
            var ready = tourCache = new ConcurrentQueue<CompletedRating>();
            var version = buildKey ??= Task.Run(BuildKey);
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
                if (source.HasGuitar && !File.Exists(GuitarPath(source, build, digest))
                    || drums && source.DrumMask != 0 && !File.Exists(DrumPath(source, build, digest)))
                    continue;
                try
                {
                    var prepared = Prepare(source, build, drums, vocals);
                    if (prepared.Bytes is null)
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

    private static void ProcessFrame()
    {
        // Skip rows crossed every frame without imposing a fixed delay on a selection.
        if (Time.frameCount - selectionFrame <= 1)
            return;

        if (activeJob is { } previous && previous.Prepared.Source != priority)
        {
            // Interrupted songs remain in the queue until they finish or fail.
            if (NeedsRating(priority))
                CloseActiveChart();
            else if (Time.realtimeSinceStartup < backgroundAt)
                return;
        }

        if (activeJob is { } job)
        {
            if (CustomSongs.GetRatingSource(job.Prepared.Source.Id) != job.Prepared.Source)
            {
                CloseActiveChart();
                return;
            }
            if (job.Chart is null)
            {
                job.Chart = LoadChart(job.Prepared);
                return;
            }
            // A full band can have twelve native difficulty calculations. Allow
            // short calls to share a frame while keeping idle work at one per frame.
            var start = Stopwatch.GetTimestamp();
            while (!job.ProcessOneDifficulty())
                if (job.Prepared.Source != priority || Stopwatch.GetTimestamp() - start >= SelectionBudgetTicks)
                    return;
            var prepared = job.Prepared;
            CloseActiveChart();
            Publish(prepared.Source, prepared.Values);
            _ = Task.Run(() => SaveMissingCaches(prepared));
            return;
        }

        if (pendingRead is { } reader)
        {
            if (!reader.IsCompleted)
                return;
            if (buildKey.IsFaulted)
            {
                var error = reader.Exception;
                pendingRead = null;
                reading = null;
                Disable();
                log.LogWarning($"Native custom chart ratings are unavailable: {error?.GetBaseException().Message}");
                return;
            }
            var prepared = reader.GetAwaiter().GetResult();
            pendingRead = null;
            reading = null;
            if (CustomSongs.GetRatingSource(prepared.Source.Id) != prepared.Source)
                return;
            if (prepared.Bytes is not null)
                activeJob = new RatingJob(prepared);
            else
                Publish(prepared.Source, prepared.Values);
            return;
        }

        var next = NeedsRating(priority) ? priority : null;
        if (next is null && Time.realtimeSinceStartup < backgroundAt)
            return;
        while (next is null && CatchUp.TryPeek(out var candidate))
        {
            if (NeedsRating(candidate))
                next = candidate;
            else
                CatchUp.Dequeue();
        }
        if (next is null)
            return;

        buildKey ??= Task.Run(BuildKey);
        reading = next;
        pendingRead = PrepareAsync(next, buildKey, layout.SupportsDrums, layout.SupportsVocals);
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
        if (!sortDirty || !view || __instance != view || !CustomSongs.IsOnQuickplayLibrary
            || CustomSongs.LocalQuickplayCatalog?.Pointer != currentCatalog
            || SongList.Sort is not (SongAttribute.FiveFretGuitar or SongAttribute.FiveFretRhythm or SongAttribute.Drums or SongAttribute.Vocals)
            || QuickplayCatalog.CurrentSourceFilter is QuickplayCatalog.SourceFilter.Official or QuickplayCatalog.SourceFilter.None)
            return;

        // The native sorter also populates filter memberships. Rebuild the private catalog from its
        // loaded package data so a repeated intensity sort cannot duplicate members or touch stock.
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
        var (bytes, chartOffset, chartLength) = CustomSongs.ReadRatingChart(source.ChartPath);
        file.Refresh();
        if (file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.Modified)
            throw new InvalidDataException("The cached chart changed while it was being read.");
        var digest = source.HasGuitar || (supportsDrums && source.DrumMask != 0)
            ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
        var values = new float[SlotCount][];
        if (supportsVocals && source.EstimateVocals)
        {
            // The rating worker already owns these chart bytes. Reusing them is cheaper
            // than a second disk lookup. Completed retains the result across menu visits.
            var vocals = VocalIntensity.Calculate(bytes.AsSpan(chartOffset, chartLength), source.SongLengthMs);
            if (Valid(vocals))
                values[VocalSlot] = vocals;
        }
        string missingGuitar = null;
        string missingDrums = null;
        if (source.HasGuitar)
        {
            // Keep the version-2 guitar filename and eight-entry format so existing ratings stay valid.
            var path = GuitarPath(source, build, digest);
            missingGuitar = ReadCacheInto(path, source, values, 0, GuitarSlotCount);
        }
        if (supportsDrums && source.DrumMask != 0)
        {
            var path = DrumPath(source, build, digest);
            missingDrums = ReadCacheInto(path, source, values, GuitarSlotCount, DifficultyCount);
        }
        return new PreparedRating(source, missingGuitar, missingDrums, missingGuitar is not null || missingDrums is not null ? bytes : null,
            chartOffset, chartLength, values);
    }

    private static string ReadCacheInto(string path, Source source, float[][] destination, int first, int count)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > CacheFileLimit)
                return path;
            var values = JsonSerializer.Deserialize<float[][]>(File.ReadAllBytes(path));
            if (values?.Length != count)
                return path;
            for (var slot = 0; slot < values.Length; slot++)
            {
                if (values[slot] is not null && (!HasSlot(source, first + slot) || !Valid(values[slot])))
                    return path;
            }
            Array.Copy(values, 0, destination, first, count);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return path;
        }
    }

    private static void SaveMissingCaches(PreparedRating prepared)
    {
        if (prepared.MissingGuitar is { } guitar)
            Save(guitar, prepared.Values[..GuitarSlotCount]);
        if (prepared.MissingDrums is { } drums)
            Save(drums, prepared.Values[GuitarSlotCount..NativeSlotCount]);
    }

    private static void Save(string path, float[][] values)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(values));
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.LogDebug($"Could not save a custom chart rating: {error.Message}");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
        if (prepared.MissingGuitar is not null && prepared.Source.Lead != 0)
            instruments.Add(Instrument.FiveFretGuitar);
        if (prepared.MissingGuitar is not null && prepared.Source.Groove != 0)
            instruments.Add(Instrument.FiveFretRhythm);
        if (prepared.MissingDrums is not null)
            instruments.Add(Instrument.FourLaneDrums);
        fixed (byte* bytes = prepared.Bytes)
        {
            // The native parser consumes the validated STct section inside the STSG song wrapper.
            var span = new ChartSpan { Pointer = (IntPtr)(bytes + prepared.ChartOffset), Length = prepared.ChartLength };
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
        var entry = CustomSongs.LocalQuickplayCatalog?[source.Id];
        if (entry is null || CustomSongs.GetRatingSource(source.Id) != source)
            return;
        layout.Write(entry, source, values);
        Completed[source.Id] = new CompletedRating(source, values);
        sortDirty |= values[0] is not null || values[DifficultyCount] is not null
            || values[GuitarSlotCount] is not null || values[VocalSlot] is not null;
        if (view && view._selectedEntry?.Pointer == entry.Pointer)
            QuickplayInstruments.RepaintRatings(view, entry);
    }

    private static void CloseActiveChart()
    {
        var job = activeJob;
        activeJob = null;
        if (job?.Chart is not { } chart)
            return;
        try { chart.Dispose(); }
        catch (Exception error) { log.LogDebug($"Could not dispose a rated chart: {error.Message}"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChartSpan
    {
        internal IntPtr Pointer;
        internal int Length;
    }

    private sealed record CompletedRating(Source Source, float[][] Values);
    private sealed record PreparedRating(Source Source, string MissingGuitar, string MissingDrums, byte[] Bytes, int ChartOffset,
        int ChartLength, float[][] Values);

    private sealed class RatingJob
    {
        private int nextSlot;
        internal PreparedRating Prepared { get; }
        internal CompiledChart Chart { get; set; }
        internal RatingJob(PreparedRating prepared) => Prepared = prepared;

        internal bool ProcessOneDifficulty()
        {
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
            && (slot < GuitarSlotCount ? Prepared.MissingGuitar is not null : Prepared.MissingDrums is not null);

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
                var score = DrumsIntensityRadar.Process(notes, measures);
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
