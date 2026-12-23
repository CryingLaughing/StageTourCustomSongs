using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace StageTourCustomSongs;

internal static partial class QuickplayRatings
{
    // One index per game build. Bump this format for changed calculators, including vocals.
    private const int IndexVersion = 1;
    private const int MaxIndexBytes = 48 * 1024 * 1024;
    private static readonly object IndexWriter = new();
    private static readonly Queue<CompletedRating> PendingWrites = new();
    private static bool writing;
    private static Dictionary<string, CompletedRating> restored;

    internal static void BeginRestore(string installedGame, string dataRoot)
    {
        gameRoot = installedGame;
        cacheRoot = Path.Combine(dataRoot, "Quickplay Rating Cache");
        // Overlap the read with package discovery. The UI never waits for this task.
        if (Directory.Exists(cacheRoot))
            buildKey ??= Task.Run(OpenIndex);
    }

    private static string IndexPath(string build) => Path.Combine(cacheRoot, $"library-{IndexVersion}-{build}.jsonl");

    private static string OpenIndex()
    {
        var build = BuildKey();
        restored = ReadIndex(build);
        return build;
    }

    private static Dictionary<string, CompletedRating> ReadIndex(string build)
    {
        var path = IndexPath(build);
        var index = new Dictionary<string, CompletedRating>(StringComparer.Ordinal);
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length <= MaxIndexBytes)
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.Length is 0 or > CacheFileLimit)
                        continue;
                    try
                    {
                        var item = JsonSerializer.Deserialize<CompletedRating>(line);
                        if (item?.Source?.Id is { Length: > 0 } id && ValidSnapshot(item))
                            index[id] = item;
                    }
                    catch (JsonException) { } // An interrupted last write does not invalidate earlier rows.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.LogDebug($"Could not read saved chart ratings: {error.Message}");
        }
        return index;
    }

    private static bool ValidSnapshot(CompletedRating item)
    {
        var source = item.Source;
        if (string.IsNullOrEmpty(source.ManifestHash) || item.Values?.Length != SlotCount)
            return false;
        for (var slot = 0; slot < SlotCount; slot++)
        {
            var present = slot == VocalSlot ? source.EstimateVocals : HasSlot(source, slot);
            var score = item.Values[slot];
            if (present ? !Valid(score) : score is not null)
                return false;
        }
        return true;
    }

    private static bool Restore(Source source, out float[][] values)
    {
        values = null;
        if (buildKey?.IsCompletedSuccessfully != true || !restored.TryGetValue(source.Id, out var row)
            || row.Source != (source with { ChartPath = null }))
            return false;
        values = row.Values;
        return true;
    }

    private static void Remember(CompletedRating rating, bool force = false)
    {
        var version = buildKey;
        if (version is null || !ValidSnapshot(rating) || (!force && Restore(rating.Source, out _)))
            return;
        var row = rating with { Source = rating.Source with { ChartPath = null } };
        // The scan and the menu can complete several charts while the game
        // fingerprint is still loading. Preserve completion order, including
        // successive revisions of one song. Never take a file lock on the UI.
        lock (PendingWrites)
        {
            PendingWrites.Enqueue(row);
            if (writing) return;
            writing = true;
        }
        _ = Task.Run(() => WritePending(version));
    }

    private static async Task WritePending(Task<string> version)
    {
        try
        {
            var file = IndexPath(await version.ConfigureAwait(false));
            Directory.CreateDirectory(cacheRoot);
            while (true)
            {
                CompletedRating[] batch;
                lock (PendingWrites)
                {
                    if (PendingWrites.Count == 0)
                    {
                        writing = false;
                        return;
                    }
                    batch = PendingWrites.ToArray();
                    PendingWrites.Clear();
                }

                lock (IndexWriter)
                {
                    var info = new FileInfo(file);
                    // Bound growth when songs are repeatedly recharted.
                    var append = info.Exists && info.Length < MaxIndexBytes;
                    using var writer = new StreamWriter(file, append);
                    foreach (var item in batch)
                    {
                        // Start a new line even after an interrupted write.
                        if (append) writer.WriteLine();
                        writer.Write(JsonSerializer.Serialize(item));
                        append = true;
                    }
                }
            }
        }
        catch (Exception error)
        {
            // Ratings are derived data. A failed write must not strand the
            // queue, prevent play or invalidate the player's imported charts.
            lock (PendingWrites)
            {
                PendingWrites.Clear();
                writing = false;
            }
            log?.LogDebug($"Could not save chart ratings: {error.Message}");
        }
    }
}
