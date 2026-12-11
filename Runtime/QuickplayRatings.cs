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
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Song;
using UnityEngine;
using CompiledChart = RebirthCommon.Parsing.Chart;
using InstrumentSet = Il2CppSystem.Collections.Generic.HashSet<RebirthCommon.Info.Instrument>;

namespace StageTourCustomSongs;

internal static class QuickplayRatings
{
    internal enum RatingState { Unsupported, Pending, Calculated, Unavailable }

    internal sealed record Source(string Id, string ChartPath, long Length, long Modified, string ManifestHash, byte Lead, byte Groove)
    {
        internal bool HasParts => (Lead | Groove) != 0;

        internal byte Mask(Instrument instrument) => instrument switch
        {
            Instrument.FiveFretGuitar => Lead,
            Instrument.FiveFretRhythm => Groove,
            _ => 0
        };
    }

    private const int CacheVersion = 2;
    private const int DifficultyCount = 4;
    private const int RatingFields = 6;
    private const int CacheFileLimit = 16_384;
    private const float SelectionDebounce = 0.18f;
    private const float BackgroundIdleDelay = 0.4f;
    private static readonly Difficulty[] Difficulties = { Difficulty.Expert, Difficulty.Hard, Difficulty.Medium, Difficulty.Easy };
    private static readonly string[] Fields = { "Rating", "Density", "Peak", "Strumming", "Tapping", "Chording" };
    private static readonly ConcurrentDictionary<string, CompletedRating> Completed = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Source> Failed = new(StringComparer.Ordinal);
    private static readonly Queue<Source> CatchUp = new();

    private static ManualLogSource log;
    private static string gameRoot;
    private static string cacheRoot;
    private static Task<string> buildKey;
    private static MusicLibrary view;
    private static Source priority;
    private static float priorityAt;
    private static IntPtr currentCatalog;
    private static Task<PreparedRating> pendingRead;
    private static Source reading;
    private static RatingJob activeJob;
    private static IntPtr compiledLoader;
    private static RatingLayout layout;
    private static bool sortDirty;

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
    }

    private static void Patch(Harmony patches, string target, string postfix)
        => patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), target)
                ?? throw new MissingMethodException(typeof(MusicLibrary).FullName, target),
            postfix: new HarmonyMethod(typeof(QuickplayRatings), postfix));

    internal static void Disable()
    {
        CloseActiveChart();
        view = null;
        priority = null;
        CatchUp.Clear();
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
            var slot = instrument == Instrument.FiveFretRhythm ? tier + DifficultyCount : tier;
            return complete.Values[slot] is null ? RatingState.Unavailable : RatingState.Calculated;
        }
        return layout is null || (Failed.TryGetValue(id, out var failed) && failed == source)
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
        rating = 0;
        var source = CustomSongs.GetRatingSource(id);
        var tier = Array.IndexOf(Difficulties, difficulty);
        if (source is null || tier < 0 || (source.Mask(instrument) & (1 << tier)) == 0
            || !Completed.TryGetValue(id, out var complete) || complete.Source != source)
            return false;
        var slot = instrument == Instrument.FiveFretRhythm ? tier + DifficultyCount : tier;
        if (complete.Values[slot] is not { } values)
            return false;
        rating = values[0];
        return true;
    }

    internal static void ApplyCachedManifest(Source source, JsonObject entry)
    {
        if (!Completed.TryGetValue(source.Id, out var complete) || complete.Source != source)
            return;
        for (var slot = 0; slot < complete.Values.Length; slot++)
        {
            if (complete.Values[slot] is not { } values)
                continue;
            var part = slot < DifficultyCount ? "LeadGuitar" : "RhythmGuitar";
            var difficulty = Difficulties[slot % DifficultyCount].ToString();
            if (entry["Difficulty"]?[part]?[difficulty] is not JsonObject target)
                continue;
            for (var index = 0; index < Fields.Length; index++)
                target[Fields[index]] = values[index];
        }
    }

    private static void ViewOpened(MusicLibrary __instance) => view = __instance;

    private static void ViewClosed(MusicLibrary __instance)
    {
        if (view != __instance)
            return;
        var interrupted = activeJob?.Prepared.Source;
        CloseActiveChart();
        if (NeedsRating(interrupted))
            CatchUp.Enqueue(interrupted);
        view = null;
        priority = null;
    }

    private static void SongSelected(MusicLibrary __instance, SongEntry __0)
    {
        if (view != __instance)
            return;
        priority = CustomSongs.GetRatingSource(__0?.Id);
        priorityAt = Time.realtimeSinceStartup + SelectionDebounce;
    }

    internal static void Update()
    {
        if (layout is null || !view || !view._page || !view._page.IsCurrentPage || !CustomSongs.IsOnSoloQuickplayLibrary)
            return;
        var catalog = CustomSongs.LocalQuickplayCatalog;
        if (catalog is null)
            return;
        if (currentCatalog != catalog.Pointer)
        {
            currentCatalog = catalog.Pointer;
            sortDirty = false;
            CatchUp.Clear();
            foreach (var source in CustomSongs.GetRatingSources())
                if (source.HasParts)
                    CatchUp.Enqueue(source);
        }

        try
        {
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

    private static void ProcessFrame()
    {
        if (activeJob is { } job)
        {
            if (CustomSongs.GetRatingSource(job.Prepared.Source.Id) != job.Prepared.Source)
            {
                CloseActiveChart();
                return;
            }
            if (job.Prepared.Source != priority && Time.realtimeSinceStartup < priorityAt + BackgroundIdleDelay)
                return;
            if (job.Chart is null)
            {
                job.Chart = LoadChart(job.Prepared);
                return;
            }
            if (job.ProcessOneDifficulty())
            {
                var source = job.Prepared.Source;
                var cachePath = job.Prepared.CachePath;
                var values = job.Values;
                CloseActiveChart();
                Publish(source, values);
                _ = Task.Run(() => Save(cachePath, values));
            }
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
            if (prepared.Values is not null)
                Publish(prepared.Source, prepared.Values);
            else
                activeJob = new RatingJob(prepared);
            return;
        }

        if (NeedsRating(priority) && Time.realtimeSinceStartup < priorityAt)
            return;

        var next = NeedsRating(priority) ? priority : null;
        if (next is null && Time.realtimeSinceStartup < priorityAt + BackgroundIdleDelay)
            return;
        while (next is null && CatchUp.TryDequeue(out var candidate))
            if (NeedsRating(candidate))
                next = candidate;
        if (next is null)
            return;

        buildKey ??= Task.Run(BuildKey);
        reading = next;
        pendingRead = PrepareAsync(next, buildKey);
    }

    private static bool NeedsRating(Source source) => source is { HasParts: true }
        && CustomSongs.GetRatingSource(source.Id) == source
        && (!Completed.TryGetValue(source.Id, out var complete) || complete.Source != source)
        && (!Failed.TryGetValue(source.Id, out var failed) || failed != source);

    private static void PrepareRatingSort(MusicLibrary __instance)
    {
        if (!sortDirty || !view || __instance != view || !CustomSongs.IsOnSoloQuickplayLibrary
            || CustomSongs.LocalQuickplayCatalog?.Pointer != currentCatalog
            || SongList.Sort is not (SongAttribute.FiveFretGuitar or SongAttribute.FiveFretRhythm)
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

    private static async Task<PreparedRating> PrepareAsync(Source source, Task<string> version)
    {
        var build = await version.ConfigureAwait(false);
        return await Task.Run(() => Prepare(source, build)).ConfigureAwait(false);
    }

    private static PreparedRating Prepare(Source source, string build)
    {
        var file = new FileInfo(source.ChartPath);
        if (file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.Modified)
            throw new InvalidDataException("The cached chart changed. Scan the song folders again.");
        var (bytes, chartOffset, chartLength) = CustomSongs.ReadRatingChart(source.ChartPath);
        file.Refresh();
        if (file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.Modified)
            throw new InvalidDataException("The cached chart changed while it was being read.");
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var directory = Path.Combine(cacheRoot, $"{CacheVersion}-{build}");
        var path = Path.Combine(directory, $"{digest}-{source.Lead:X2}{source.Groove:X2}.json");
        var values = ReadCache(path, source);
        return new PreparedRating(source, path, values is null ? bytes : null, chartOffset, chartLength, values);
    }

    private static float[][] ReadCache(string path, Source source)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > CacheFileLimit)
                return null;
            var values = JsonSerializer.Deserialize<float[][]>(File.ReadAllBytes(path));
            if (values?.Length != DifficultyCount * 2)
                return null;
            for (var slot = 0; slot < values.Length; slot++)
            {
                if (values[slot] is not null && (!HasSlot(source, slot) || !Valid(values[slot])))
                    return null;
            }
            return values;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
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
        => ((slot < DifficultyCount ? source.Lead : source.Groove) & (1 << (slot % DifficultyCount))) != 0;

    private static bool Valid(float[] values) => values?.Length == RatingFields
        && values[0] >= 0 && values.All(float.IsFinite);

    private static unsafe CompiledChart LoadChart(PreparedRating prepared)
    {
        var instruments = new InstrumentSet();
        if (prepared.Source.Lead != 0)
            instruments.Add(Instrument.FiveFretGuitar);
        if (prepared.Source.Groove != 0)
            instruments.Add(Instrument.FiveFretRhythm);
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
        var entry = CustomSongs.LocalQuickplayCatalog?[source.Id];
        if (entry is null || CustomSongs.GetRatingSource(source.Id) != source)
            return;
        layout.Write(entry, values);
        Completed[source.Id] = new CompletedRating(source, values);
        sortDirty |= values[0] is not null || values[DifficultyCount] is not null;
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
    private sealed record PreparedRating(Source Source, string CachePath, byte[] Bytes, int ChartOffset,
        int ChartLength, float[][] Values);

    private sealed class RatingJob
    {
        private int nextSlot;
        internal PreparedRating Prepared { get; }
        internal CompiledChart Chart { get; set; }
        internal float[][] Values { get; } = new float[DifficultyCount * 2][];

        internal RatingJob(PreparedRating prepared) => Prepared = prepared;

        internal bool ProcessOneDifficulty()
        {
            while (nextSlot < Values.Length && !HasSlot(Prepared.Source, nextSlot))
                nextSlot++;
            if (nextSlot >= Values.Length)
                return true;

            var slot = nextSlot++;
            var tier = Difficulties[slot % DifficultyCount];
            var track = slot < DifficultyCount ? Chart.FiveFretGuitar : Chart.FiveFretRhythm;
            var notes = track?[tier];
            if (notes?.Notes is { Length: > 0 })
            {
                var score = GuitarIntensityRadar.Process(notes);
                var values = new[] { score.Rating, score.Density, score.Peak, score.Strumming, score.Tapping, score.Chording };
                if (Valid(values))
                    Values[slot] = values;
            }
            return nextSlot == Values.Length;
        }
    }

    private sealed class RatingLayout
    {
        private readonly int[] starts = new int[DifficultyCount * 2];
        private readonly int present;
        private readonly int radar;

        internal RatingLayout()
        {
            var entry = FieldOffset<SongEntry>("_difficulties");
            var lead = ValueOffset<DifficultyInfo>(nameof(DifficultyInfo.LeadGuitar));
            var groove = ValueOffset<DifficultyInfo>(nameof(DifficultyInfo.RhythmGuitar));
            present = ValueOffset<Il2CppSystem.Nullable<GuitarIntensityRadar>>("hasValue");
            radar = ValueOffset<Il2CppSystem.Nullable<GuitarIntensityRadar>>("value");
            var nullableSize = ValueSize<Il2CppSystem.Nullable<GuitarIntensityRadar>>();
            var groupSize = ValueSize<RadarGroup<GuitarIntensityRadar>>();
            if (groupSize < nullableSize || radar < 0 || radar + RatingFields * sizeof(float) > nullableSize
                || present < 0 || present >= nullableSize || present >= radar
                || lead < 0 || groove - lead < groupSize || groove + groupSize > ValueSize<DifficultyInfo>())
                throw new InvalidOperationException("The game's chart rating layout is unsupported.");

            for (var index = 0; index < Fields.Length; index++)
                if (ValueOffset<GuitarIntensityRadar>(Fields[index]) != index * sizeof(float))
                    throw new InvalidOperationException("The game's chart rating fields are unsupported.");

            for (var tier = 0; tier < DifficultyCount; tier++)
            {
                var slot = ValueOffset<RadarGroup<GuitarIntensityRadar>>(Difficulties[tier].ToString());
                if (slot < 0 || slot + nullableSize > groupSize)
                    throw new InvalidOperationException("The game's rating difficulty layout is unsupported.");
                starts[tier] = entry + lead + slot;
                starts[tier + DifficultyCount] = entry + groove + slot;
            }
        }

        internal void Write(SongEntry entry, float[][] values)
        {
            for (var slot = 0; slot < values.Length; slot++)
                if (values[slot] is not null && Marshal.ReadByte(entry.Pointer, starts[slot] + present) == 0)
                    throw new InvalidDataException("A song rating does not match a published difficulty.");

            // These six float fields contain no managed references. Leave the nullable and the rest of SongEntry intact.
            for (var slot = 0; slot < values.Length; slot++)
                if (values[slot] is { } score)
                    Marshal.Copy(score, 0, entry.Pointer + starts[slot] + radar, score.Length);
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
}

public sealed class QuickplayRatingDriver : MonoBehaviour
{
    public QuickplayRatingDriver(IntPtr pointer) : base(pointer) { }

    private void Update() => QuickplayRatings.Update();

    private void OnApplicationQuit() => QuickplayRatings.Disable();
}
